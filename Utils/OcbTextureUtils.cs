/* MIT License

Copyright (c) 2022-2023 OCB7D2D

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.

*/

using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

// Texture helpers that only depend on Unity and the game, so this file can be
// copied unchanged into other mods. Keep code that needs other parts of a mod in
// another part of this `partial` class.
public static partial class OcbTextureUtils
{
    // Name of the mod this copy was compiled into
    public static string LogPrefix
    {
        get
        {
            var assembly = typeof(OcbTextureUtils).Assembly;
            return "[" + (ModManager.GetModForAssembly(assembly)?.Name ?? assembly.GetName().Name) + "]";
        }
    }

    // ####################################################################
    // ####################################################################

    // Mip streaming off while we build or read textures. This does not touch the
    // texture quality: temporary copy sources are exempt from it (`UploadSource`)
    // and `CopyMip` handles sources that are not.
    public class ResetQualitySettings : IDisposable
    {
        readonly int mipmapsReduction = 0;
        readonly bool streamingMips = false;
        readonly float mipSlope = 0.6776996f;
        public ResetQualitySettings()
        {
            streamingMips = QualitySettings.streamingMipmapsActive;
            mipmapsReduction = QualitySettings.streamingMipmapsMaxLevelReduction;
            mipSlope = Shader.GetGlobalFloat("_MipSlope");
            QualitySettings.streamingMipmapsActive = false;
            QualitySettings.streamingMipmapsMaxLevelReduction = 0;
            Shader.SetGlobalFloat("_MipSlope", 0.6776996f);
        }
        public void Dispose()
        {
            QualitySettings.streamingMipmapsActive = streamingMips;
            QualitySettings.streamingMipmapsMaxLevelReduction = mipmapsReduction;
            Shader.SetGlobalFloat("_MipSlope", mipSlope);
        }
    }

    // Loads more mips of the game's own 2D textures, by default all of them, to
    // read them back at full size. Takes about a second at reduced texture
    // quality, so only use it for dumps or through `RequiredMips`, and never once
    // per frame.
    public sealed class FullTextureQuality : IDisposable
    {
        public readonly int limit = QualitySettings.globalTextureMipmapLimit;
        public bool applied, disposed;

        public FullTextureQuality(int target = 0)
        {
            QualitySettings.globalTextureMipmapLimit = target;
            GameOptionsManager.TextureQualityChanged += OnQualityChanged;
        }

        public void OnQualityChanged(int quality) => applied = true;

        public void Dispose()
        {
            // World cleanup may release it before its owner does
            if (disposed) return;
            disposed = true;
            GameOptionsManager.TextureQualityChanged -= OnQualityChanged;
            // Settings applied by the game in the meantime are newer than ours
            if (!applied) QualitySettings.globalTextureMipmapLimit = limit;
        }
    }

    // Collects which mips of limited copy sources (bundle textures) are needed.
    // `Load` lowers the limit just enough to have them all on the GPU, or returns
    // null if they already are, which is the normal case. Dispose the result only
    // after the copies were executed: recorded copies number the mips by the limit
    // that was active when they were recorded.
    public sealed class RequiredMips
    {
        public int limit = int.MaxValue;

        public void Add(Texture texture, int mip)
        {
            int missing = MipLimit(texture) - mip;
            if (missing > 0) limit = Math.Min(limit,
                Math.Max(0, QualitySettings.globalTextureMipmapLimit - missing));
        }

        public FullTextureQuality Load()
            => limit == int.MaxValue ? null : new FullTextureQuality(limit);
    }

    // Upload a temporary texture that is only used as a copy source, with all
    // its mips at any texture quality, and free its CPU copy. `Compress` makes a
    // new texture without the exemption, so it can only be set afterwards, and
    // only while the texture is still readable.
    public static void UploadSource(Texture2D texture, bool compress)
    {
        if (compress) texture.Compress(true);
        texture.ignoreMipmapLimit = true;
        texture.Apply(false, true);
    }

    // ####################################################################
    // ####################################################################

    // Blit texture from GPU into RenderTexture and copy pixels back
    public static Texture2D TextureFromGPU(Texture src, int idx, bool linear)
    {
        if (src == null) return null;
        // Create render texture target
        var fmt = linear ? GraphicsFormat.R8G8B8A8_UNorm :
            GraphicsFormat.R8G8B8A8_SRGB;
        using (new ResetQualitySettings())
        using (new FullTextureQuality())
        {
            RenderTexture rt = RenderTexture.GetTemporary(
                src.width, src.height, 32, fmt);
            RenderTexture active = RenderTexture.active;
            Texture2D tex = null;
            bool completed = false;
            try
            {
                Graphics.Blit(src, rt, idx, 0);
                RenderTexture.active = rt;
                tex = new Texture2D(src.width, src.height,
                    fmt, src.mipmapCount, TextureCreationFlags.MipChain | TextureCreationFlags.IgnoreMipmapLimit);
                tex.ReadPixels(new Rect(0, 0, src.width, src.height), 0, 0,
                    false);
                tex.Apply(true, false);
                completed = true;
                return tex;
            }
            finally
            {
                RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(rt);
                if (!completed && tex != null)
                    UnityEngine.Object.Destroy(tex);
            }
        }
    }


    // ####################################################################
    public static Texture2D ConvertStandaloneSource(Texture source,
        Texture2DArray destination, bool linear, bool normalSource = false)
    {
        if (!(source is Texture2D texture) || destination == null)
            throw new InvalidOperationException("Standalone block paint source must be a single Texture2D.");
        if (!normalSource && destination.format != TextureFormat.DXT1 && destination.format != TextureFormat.DXT5 &&
            destination.format != TextureFormat.BC5 && destination.format != TextureFormat.RGB24 &&
            destination.format != TextureFormat.RGBA32)
            throw new NotSupportedException("Cannot convert a standalone block paint texture to " + destination.format + ".");
        GraphicsFormat format = linear ? GraphicsFormat.R8G8B8A8_UNorm : GraphicsFormat.R8G8B8A8_SRGB;
        RenderTexture active = RenderTexture.active;
        RenderTexture render = RenderTexture.GetTemporary(destination.width, destination.height, 0, format);
        Texture2D result = null;
        try
        {
            using (new ResetQualitySettings())
                Graphics.Blit(texture, render);
            RenderTexture.active = render;
            TextureFormat textureFormat = normalSource || destination.format == TextureFormat.DXT5 ||
                destination.format == TextureFormat.BC5 || destination.format == TextureFormat.RGBA32
                ? TextureFormat.RGBA32 : TextureFormat.RGB24;
            result = new Texture2D(destination.width, destination.height, textureFormat,
                destination.mipmapCount > 1, linear);
            result.ReadPixels(new Rect(0, 0, destination.width, destination.height), 0, 0, false);
            result.Apply(true, false);
            UploadSource(result, !normalSource &&
                (destination.format == TextureFormat.DXT1 || destination.format == TextureFormat.DXT5));
            if (result.mipmapCount < destination.mipmapCount ||
                (!normalSource && destination.format != TextureFormat.BC5 && result.format != destination.format))
                throw new NotSupportedException("Standalone block paint conversion did not produce atlas format " + destination.format + ".");
            return result;
        }
        catch
        {
            if (result != null) UnityEngine.Object.Destroy(result);
            throw;
        }
        finally
        {
            RenderTexture.active = active;
            RenderTexture.ReleaseTemporary(render);
        }
    }

    // ####################################################################

    public static Texture2DArray ResizeTextureArray(CommandBuffer cmd, Texture2DArray array,
        int size, bool mipChain = false, bool linear = true, bool destroy = false)
    {
        int limit = SystemInfo.maxTextureArraySlices;
        if (size < 1 || limit < 1 || size > limit)
            throw new ArgumentOutOfRangeException(nameof(size), size,
                "Texture2DArray depth exceeds the graphics device limit of " + limit + " slices.");
        if (array.depth >= size) return array;
        // Create a copy and add space for more textures
        var copy = new Texture2DArray(array.width, array.height,
            size, array.graphicsFormat, TextureCreationFlags.MipChain,
            array.mipmapCount);
        try
        {
            // Only the GPU copy is ever used
            copy.Apply(false, true);
            copy.filterMode = array.filterMode;
            copy.wrapModeU = array.wrapModeU;
            copy.wrapModeV = array.wrapModeV;
            copy.wrapModeW = array.wrapModeW;
            copy.anisoLevel = array.anisoLevel;
            copy.mipMapBias = array.mipMapBias;
            if (!copy.name.StartsWith("extended_", StringComparison.Ordinal))
                copy.name = "extended_" + array.name;
            for (int i = 0; i < array.depth; i++)
                cmd.CopyTexture(array, i, copy, i);
            // Optionally destroy the original object
            if (destroy) UnityEngine.Object.Destroy(array);
            // Return the copy
            return copy;
        }
        catch
        {
            UnityEngine.Object.Destroy(copy);
            throw;
        }
    }

    // ####################################################################
    // ####################################################################

    internal static int GetMipMapOffset()
    {
        int quality = GameOptionsManager.GetTextureQuality();
        return quality > 2 ? 2 : quality;
    }

    // Source mip for the largest destination mip. Larger sources have one with
    // the right size, if they are a power of two larger.
    public static int GetMipMapOffset(Texture source, Texture destination)
        => GetMipMapOffset(source.width, source.height, destination);

    public static int GetMipMapOffset(int width, int height, Texture destination)
    {
        for (int mip = 0; width >> mip >= destination.width && height >> mip >= destination.height; mip++)
            if (width >> mip == destination.width && height >> mip == destination.height) return mip;
        return GetMipMapOffset();
    }

    public static NativeArray<byte> GetPixelData(Texture src, int idx, int mip = 0)
    {
        if (src is Texture2DArray arr) return arr.GetPixelData<byte>(mip, idx);
        else if (src is Texture2D tex) return tex.GetPixelData<byte>(mip);
        else throw new Exception("Ivalid texture type to get pixel data");
    }

    public static void SetPixelData(NativeArray<byte> pixels, Texture src, int idx, int mip = 0)
    {
        if (src is Texture2DArray arr) arr.SetPixelData(pixels, mip, idx);
        else if (src is Texture2D tex) tex.SetPixelData(pixels, mip);
        else Log.Error(LogPrefix + " Invalid texture type to set pixels");
    }

    public static void ApplyPixelData(
        Texture src, bool updateMipmaps = true,
        bool makeNoLongerReadable = false)
    {
        if (src is Texture2DArray arr) arr.Apply(updateMipmaps, makeNoLongerReadable);
        else if (src is Texture2D tex) tex.Apply(updateMipmaps, makeNoLongerReadable);
        else Log.Error(LogPrefix + " Invalid texture type to apply pixels");
    }

    // Reject invalid source slices, formats, or mip dimensions before patching the atlas.
    internal static void ValidatePatchTextureSource(Texture2DArray destination, int slice,
        Texture texture, int sourceSlice, string sourceName = null, bool convertNormal = false,
        int mipOffset = -1)
    {
        string source = string.IsNullOrEmpty(sourceName) ? string.Empty : " '" + sourceName + "'";
        int offset = mipOffset >= 0 ? mipOffset : GetMipMapOffset();
        if (destination == null || slice < 0 || slice >= destination.depth)
            throw new InvalidOperationException("Invalid block paint destination slice " + slice + ".");
        if (texture == null)
            throw new InvalidOperationException("Missing block paint texture source" + source + " for slice " + slice + ".");
        GraphicsFormat sourceFormat = GraphicsFormatUtility.GetLinearFormat(texture.graphicsFormat);
        bool compatible = sourceFormat == GraphicsFormatUtility.GetLinearFormat(destination.graphicsFormat);
        if (convertNormal && destination.format == TextureFormat.BC5 &&
            SystemInfo.IsFormatSupported(sourceFormat, FormatUsage.Sample))
            compatible = true;
        if (offset < 0 || offset >= texture.mipmapCount ||
            (texture is Texture2DArray array && (sourceSlice < 0 || sourceSlice >= array.depth)) ||
            (!(texture is Texture2DArray) && (!(texture is Texture2D) || sourceSlice != 0)) || !compatible)
            throw new InvalidOperationException("Invalid or incompatible block paint texture source" + source + " for slice " + slice + ".");
        for (int mip = 0; mip < destination.mipmapCount; mip++)
        {
            int sourceMip = Math.Min(offset + mip, texture.mipmapCount - 1);
            if (Math.Max(1, texture.width >> sourceMip) != Math.Max(1, destination.width >> mip) ||
                Math.Max(1, texture.height >> sourceMip) != Math.Max(1, destination.height >> mip))
                throw new InvalidOperationException("Source dimensions do not match block paint texture slice " + slice + source + ".");
        }
    }

    // Mip levels the quality setting keeps off the GPU; arrays are never limited
    public static int MipLimit(Texture texture)
        => texture is Texture2D tex ? tex.activeMipmapLimit : 0;

    // Copy one mip, numbered as in the full chain. The GPU numbers only the
    // loaded levels, and textures with different limits need the region copy.
    public static void CopyMip(CommandBuffer cmds, Texture src, int srcElement, int srcMip,
        Texture dst, int dstElement, int dstMip)
    {
        int srcLimit = MipLimit(src), dstLimit = MipLimit(dst);
        int from = srcMip - srcLimit, to = dstMip - dstLimit;
        if (from < 0 || to < 0) throw new InvalidOperationException(
            "Mip " + srcMip + " of " + src.name + " is not loaded at this texture quality.");
        if (srcLimit == dstLimit)
        {
            if (cmds == null) Graphics.CopyTexture(src, srcElement, from, dst, dstElement, to);
            else cmds.CopyTexture(src, srcElement, from, dst, dstElement, to);
            return;
        }
        // The rectangle is given without the limit applied
        int width = Math.Max(1, src.width >> from), height = Math.Max(1, src.height >> from);
        if (cmds == null) Graphics.CopyTexture(src, srcElement, from, 0, 0, width, height, dst, dstElement, to, 0, 0);
        else cmds.CopyTexture(src, srcElement, from, 0, 0, width, height, dst, dstElement, to, 0, 0);
    }

    // Copy `src` into `dst[idx]`, assuming that
    // `src` is full 2k texture into array that is
    // quality constrained (e.g. 1024 for half).
    // Thus we copy the appropriate mipmaps only!
    // E.g. for 2k into 1k we skip one mipmap level
    public static void PatchTexture(
        CommandBuffer cmds,
        Texture dst, int dstidx,
        Texture src, int srcidx = 0, int mipOffset = -1)
    {
        if (dst == null || src == null)
        {
            Log.Error(LogPrefix + " Can't patch texture: destination or source is missing");
            return;
        }
        if (dstidx < 0)
        {
            Log.Error(LogPrefix + " Can't patch texture: invalid destination index {0}", dstidx);
            return;
        }
        if (src is Texture2DArray srcArray &&
            (srcidx < 0 || srcidx >= srcArray.depth))
        {
            Log.Error(LogPrefix + " Can't patch texture: invalid source array index {0}", srcidx);
            return;
        }
        var offset = mipOffset >= 0 ? mipOffset : GetMipMapOffset();
        // Copy all mips individually, could optimize ideal case
        // Given that we don't do this often, not much to gain
        if (offset >= src.mipmapCount)
        {
            Log.Error(LogPrefix + " Texture quality mipmap offset {0} exceeds source mipmaps {1}",
                offset, src.mipmapCount);
            return;
        }
        for (int m = 0; m < dst.mipmapCount; m++)
        {
            int sourceMip = Math.Min(offset + m, src.mipmapCount - 1);
            CopyMip(cmds, src, srcidx, sourceMip, dst, dstidx, m);
        }
    }

    // ####################################################################
    // ####################################################################

}
