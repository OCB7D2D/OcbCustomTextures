using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

// One PNG file to write, with an optional conversion of the source pixels
public struct TextureDumpOutput
{
    public string Path;
    public Func<Color[], Color[]> Converter;

    public TextureDumpOutput(string path, Func<Color[], Color[]> converter = null)
    {
        Path = path;
        Converter = converter;
    }
}

// One texture slice to read back, shared by all files made from it
public class TextureDumpItem
{
    public Texture Source;
    public int Slice;
    public bool Linear;
    public TextureDumpOutput[] Outputs;
}

// Reads textures back without waiting for the GPU. Only the readback runs
// on the main thread; conversion, PNG encoding and writing are queued to
// the thread pool.
public class TextureDumpPipeline
{

    // Main thread time spent per frame on issuing readbacks
    public const int FrameBudgetMilliseconds = 10;

    public struct Readback
    {
        public TextureDumpItem Item;
        public AsyncGPUReadbackRequest Request;
        public GraphicsFormat Format;
        public int Width;
        public int Height;
    }


    public readonly List<TextureDumpItem> items;
    public readonly List<Readback> readbacks = new List<Readback>();
    public readonly Stack<byte[]> buffers = new Stack<byte[]>();
    // Scratch space of the workers, only as long as the dump lives
    public readonly Stack<Color[]> colorBuffers = new Stack<Color[]>();
    // Readbacks wait for the GPU, so they are limited apart from the total,
    // which bounds the memory held until the workers have caught up
    public const int MaxReadbacks = 32;
    public const int MaxPending = 64;
    // Longest wait for the largest mip of all streamed sources
    public const float MaxStreamingSeconds = 10;
    public readonly HashSet<Texture2D> streamed = new HashSet<Texture2D>();
    public float streamingSince = -1;
    public bool mipsLoaded;
    public int next;
    public int encoding;
    public long written;
    public volatile bool stopped;
    public Exception error;

    public TextureDumpPipeline(List<TextureDumpItem> items)
    {
        this.items = items;
    }

    public long Written => Interlocked.Read(ref written);

    // First failure on any thread, if any
    public Exception Error => Volatile.Read(ref error);

    public bool Finished => next >= items.Count && readbacks.Count == 0 && Idle;

    // True once no worker is writing anymore
    public bool Idle => Volatile.Read(ref encoding) == 0;

    // Drop everything that has not been handed to a worker yet
    public void Stop()
    {
        stopped = true;
        next = items.Count;
        readbacks.Clear();
        foreach (Texture2D texture in streamed)
            if (texture != null) texture.ClearRequestedMipmapLevel();
        streamed.Clear();
    }

    // With mip streaming only the mips needed on screen are loaded, so ask for
    // the largest one of every source. Returns true once they are all loaded.
    public bool LoadStreamedMips()
    {
        if (streamingSince < 0)
        {
            streamingSince = Time.realtimeSinceStartup;
            foreach (TextureDumpItem item in items)
                if (item.Source is Texture2D texture && texture != null &&
                    texture.streamingMipmaps && streamed.Add(texture))
                    texture.requestedMipmapLevel = 0;
        }
        int missing = 0;
        foreach (Texture2D texture in streamed)
            if (texture != null && texture.loadedMipmapLevel > 0) missing++;
        if (missing == 0) return true;
        if (Time.realtimeSinceStartup - streamingSince < MaxStreamingSeconds) return false;
        Log.Warning("[OcbCustomTextures] {0} textures are still not loaded at full size, their images will be blurry.", missing);
        return true;
    }

    // Must be called once per frame, as readback data only lives that long.
    // The caller has to hold the quality settings while dumping.
    public void Update()
    {
        if (stopped) return;
        if (!mipsLoaded && !(mipsLoaded = LoadStreamedMips())) return;
        for (int i = readbacks.Count - 1; i >= 0; i--)
        {
            Readback readback = readbacks[i];
            if (!readback.Request.done) continue;
            readbacks.RemoveAt(i);
            byte[] buffer = Rent(readback.Width * readback.Height * 4);
            if (readback.Request.hasError) ReadSynchronously(readback.Item, buffer);
            else readback.Request.GetData<byte>().CopyTo(buffer);
            Encode(readback.Item, buffer, readback.Format, readback.Width, readback.Height);
        }
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (next < items.Count && readbacks.Count < MaxReadbacks &&
            readbacks.Count + Volatile.Read(ref encoding) < MaxPending &&
            watch.ElapsedMilliseconds < FrameBudgetMilliseconds) Request(items[next++]);
    }

    public static GraphicsFormat GetFormat(TextureDumpItem item)
        => item.Linear ? GraphicsFormat.R8G8B8A8_UNorm : GraphicsFormat.R8G8B8A8_SRGB;

    public void Request(TextureDumpItem item)
    {
        Texture src = item.Source;
        if (src == null) throw new InvalidOperationException(
            "Texture to dump is missing or destroyed: " + item.Outputs[0].Path);
        GraphicsFormat format = GetFormat(item);
        if (!SystemInfo.supportsAsyncGPUReadback)
        {
            byte[] buffer = Rent(src.width * src.height * 4);
            ReadSynchronously(item, buffer);
            Encode(item, buffer, format, src.width, src.height);
            return;
        }
        RenderTexture active = RenderTexture.active;
        RenderTexture rt = RenderTexture.GetTemporary(src.width, src.height, 0, format);
        try
        {
            Graphics.Blit(src, rt, item.Slice, 0);
            readbacks.Add(new Readback
            {
                Item = item,
                Request = AsyncGPUReadback.Request(rt, 0),
                Format = format,
                Width = src.width,
                Height = src.height,
            });
        }
        finally
        {
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(rt);
        }
    }

    public static void ReadSynchronously(TextureDumpItem item, byte[] buffer)
    {
        Texture2D tex = OcbTextureUtils.TextureFromGPU(item.Source, item.Slice, item.Linear);
        if (tex == null) throw new InvalidOperationException(
            "Texture readback failed: " + item.Outputs[0].Path);
        try
        {
            // The raw data starts with the top level mip map
            Unity.Collections.NativeArray<byte>.Copy(
                tex.GetRawTextureData<byte>(), 0, buffer, 0, buffer.Length);
        }
        finally
        {
            UnityEngine.Object.Destroy(tex);
        }
    }

    public byte[] Rent(int length)
    {
        lock (buffers)
        {
            while (buffers.Count > 0)
            {
                byte[] buffer = buffers.Pop();
                if (buffer.Length == length) return buffer;
            }
        }
        return new byte[length];
    }

    public void Encode(TextureDumpItem item, byte[] buffer,
        GraphicsFormat format, int width, int height)
    {
        Interlocked.Increment(ref encoding);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                byte[] converted = null;
                foreach (TextureDumpOutput output in item.Outputs)
                {
                    if (stopped) break;
                    byte[] pixels = buffer;
                    if (output.Converter != null)
                    {
                        if (converted == null) converted = Rent(buffer.Length);
                        int channel = GetChannel(output.Converter);
                        if (channel < 0) Convert(buffer, converted, output.Converter);
                        else SplitChannel(buffer, converted, channel);
                        pixels = converted;
                    }
                    File.WriteAllBytes(output.Path, ImageConversion.EncodeArrayToPNG(
                        pixels, format, (uint)width, (uint)height));
                    Interlocked.Increment(ref written);
                }
                lock (buffers)
                {
                    buffers.Push(buffer);
                    if (converted != null) buffers.Push(converted);
                }
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref error, ex, null);
            }
            finally
            {
                Interlocked.Decrement(ref encoding);
            }
        });
    }

    // The channel extracting converters only copy bytes around, which is
    // much faster to do directly than by going through `Color`
    public static int GetChannel(Func<Color[], Color[]> converter)
    {
        if (converter == OcbTextureDumper.ExtractRedChannel) return 0;
        if (converter == OcbTextureDumper.ExtractGreenChannel) return 1;
        if (converter == OcbTextureDumper.ExtractBlueChannel) return 2;
        if (converter == OcbTextureDumper.ExtractAlphaChannel) return 3;
        return -1;
    }

    public static void SplitChannel(byte[] source, byte[] target, int channel)
    {
        for (int o = 0; o < source.Length; o += 4)
        {
            byte value = source[o + channel];
            target[o] = value;
            target[o + 1] = value;
            target[o + 2] = value;
            target[o + 3] = 255;
        }
    }

    // Apply a `Color` based converter to RGBA32 data
    public void Convert(byte[] source, byte[] target, Func<Color[], Color[]> converter)
    {
        Color[] pixels = null;
        lock (colorBuffers)
            if (colorBuffers.Count > 0) pixels = colorBuffers.Pop();
        if (pixels == null || pixels.Length != source.Length / 4)
            pixels = new Color[source.Length / 4];
        Color[] buffer = pixels;
        // Multiply like `GetPixels` does, as dividing can differ in the last bit
        const float scale = 1f / 255f;
        for (int i = 0, o = 0; i < pixels.Length; i++, o += 4)
            pixels[i] = new Color((float)(source[o] * scale), (float)(source[o + 1] * scale),
                (float)(source[o + 2] * scale), (float)(source[o + 3] * scale));
        pixels = converter(pixels);
        for (int i = 0, o = 0; i < pixels.Length; i++, o += 4)
        {
            target[o] = ToByte(pixels[i].r);
            target[o + 1] = ToByte(pixels[i].g);
            target[o + 2] = ToByte(pixels[i].b);
            target[o + 3] = ToByte(pixels[i].a);
        }
        lock (colorBuffers) colorBuffers.Push(buffer);
    }

    // Round in single precision like `SetPixels` does; the casts stop
    // Mono from keeping higher precision between the two operations
    public static byte ToByte(float value)
        => (byte)(float)((float)(Mathf.Clamp01(value) * 255f) + 0.5f);

}
