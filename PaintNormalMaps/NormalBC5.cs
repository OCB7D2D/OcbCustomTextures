using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

/// <summary>
/// Converts DXT5/BC3 paint normals to BC5 with the bundled compute shader,
/// retaining the source format when the device or shader lacks required support.
/// </summary>
internal static class PaintNormalBC5
{
    private const int BatchSize = 64;
    private static ComputeShader converter;
    internal static ComputeShader Converter => converter;
    internal static bool RangeAvailable { get; private set; }

    internal static bool IsAvailable()
    {
        RangeAvailable = false;
        if (!PaintShader.IsEnabled || !SystemInfo.supportsComputeShaders ||
            !SystemInfo.supportsAsyncGPUReadback || !SystemInfo.SupportsTextureFormat(TextureFormat.BC5))
        {
            Log.Warning("[OcbCustomTextures] BC5 block paint normals are unavailable; keeping the original normal format.");
            return false;
        }
        converter = PaintShader.LoadNormalConverter();
        bool bilateral = PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Off &&
            PaintNormalPipeline.Filter == PaintNormalPipeline.SmoothingFilter.Bilateral;
        if (converter != null && converter.HasKernel("Encode2D") && converter.HasKernel("EncodeArray") &&
            converter.HasKernel("DecodeMosaic2D") && converter.HasKernel("DecodeMosaicArray") &&
            converter.HasKernel("EncodeMosaicTile") &&
            (!bilateral || converter.HasKernel("EncodeMosaicBilateral")))
        {
            RangeAvailable = SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat) &&
                PaintShader.SupportsNormalRanges() && converter.HasKernel("PrepareRangeTile") &&
                converter.HasKernel("ReduceRange") && converter.HasKernel("EncodeRangeTile") &&
                converter.HasKernel("EncodeRangeArray");
            if (PaintNormalTreatment.Configured && RangeAvailable)
                RangeAvailable = converter.HasKernel("BlurNormalHorizontal") && converter.HasKernel("BlurNormalVertical") &&
                    converter.HasKernel("ReduceNormalMean") && converter.HasKernel("ApplyNormalStrength") &&
                    converter.HasKernel("DownsampleNormal");
            if (!RangeAvailable && !PaintNormalTreatment.Configured)
                Log.Warning("[OcbCustomTextures] Range-remapped BC5 normals are unavailable; using ordinary BC5 normals.");
            return true;
        }
        Log.Warning("[OcbCustomTextures] BC5 normal converter is unavailable or outdated; rebuild the block paint shader bundle. Keeping the original normal format.");
        return false;
    }

    private static void EnsureConverter(string kernelName)
    {
        if (!SystemInfo.supportsComputeShaders || !SystemInfo.supportsAsyncGPUReadback ||
            !SystemInfo.SupportsTextureFormat(TextureFormat.BC5))
            throw new NotSupportedException("BC5 normal conversion is unavailable on this device.");
        if (converter == null) converter = PaintShader.LoadNormalConverter();
        if (converter == null || !converter.HasKernel(kernelName))
            throw new NotSupportedException("The configured block paint shader bundle does not provide BC5 normal conversion kernel " + kernelName + ".");
    }

    /// <summary>Converts every DXT5 source bank to BC5 while preserving texture settings, mip counts, and slice order.</summary>
    internal static Texture2DArray[] ConvertBanks(Texture2DArray[] source)
    {
        var result = new Texture2DArray[source.Length];
        try
        {
            for (int bank = 0; bank < source.Length; bank++)
            {
                Texture2DArray input = source[bank];
                if (input.format != TextureFormat.DXT5)
                    throw new NotSupportedException("Cannot convert block paint normals from " + input.format + " to BC5.");
                var output = new Texture2DArray(input.width, input.height, input.depth,
                    TextureFormat.BC5, input.mipmapCount > 1, true);
                result[bank] = output;
                output.name = "extended_bc5_" + input.name;
                output.filterMode = input.filterMode;
                output.wrapModeU = input.wrapModeU;
                output.wrapModeV = input.wrapModeV;
                output.wrapModeW = input.wrapModeW;
                output.anisoLevel = input.anisoLevel;
                output.mipMapBias = input.mipMapBias;
                if (output.mipmapCount != input.mipmapCount)
                    throw new InvalidOperationException("BC5 normal mip count does not match the source atlas.");
                for (int mip = 0; mip < input.mipmapCount; mip++)
                    for (int first = 0; first < input.depth; first += BatchSize)
                        Encode(input, first, Math.Min(BatchSize, input.depth - first), mip, output, first, mip);
                output.Apply(false, !input.isReadable);
            }
            return result;
        }
        catch
        {
            foreach (Texture2DArray texture in result)
                if (texture != null) UnityEngine.Object.Destroy(texture);
            throw;
        }
    }

    internal static Texture2D ConvertPatch(Texture source, int sourceSlice,
        int width, int height, int mipCount, int sourceMipOffset)
    {
        GraphicsFormat format = GraphicsFormatUtility.GetLinearFormat(source.graphicsFormat);
        var staging = new Texture2D(width, height, format, mipCount,
            TextureCreationFlags.IgnoreMipmapLimit |
            (mipCount > 1 ? TextureCreationFlags.MipChain : TextureCreationFlags.None));
        try
        {
            if (staging.mipmapCount < mipCount)
                throw new InvalidOperationException("Normal staging texture has too few mip levels.");
            staging.Apply(false, true);
            for (int mip = 0; mip < mipCount; mip++)
                OcbTextureUtils.CopyMip(null, source, sourceSlice, Math.Min(sourceMipOffset + mip, source.mipmapCount - 1), staging, 0, mip);
            return ConvertSlice(staging, 0, width, height, mipCount, 0);
        }
        finally { UnityEngine.Object.Destroy(staging); }
    }

    internal static Texture2D ConvertSlice(Texture source, int sourceSlice,
        int width, int height, int mipCount, int sourceMipOffset)
    {
        if (!(source is Texture2D) && !(source is Texture2DArray))
            throw new NotSupportedException("Unsupported normal source texture type.");
        if (source is Texture2D && sourceSlice != 0 || source is Texture2DArray array &&
            (sourceSlice < 0 || sourceSlice >= array.depth))
            throw new ArgumentOutOfRangeException(nameof(sourceSlice));
        var result = new Texture2D(width, height, TextureFormat.BC5, mipCount > 1, true);
        try
        {
            result.ignoreMipmapLimit = true;
            if (result.mipmapCount < mipCount)
                throw new InvalidOperationException("BC5 normal texture has too few mip levels.");
            for (int mip = 0; mip < mipCount; mip++)
            {
                int sourceMip = Math.Min(sourceMipOffset + mip, source.mipmapCount - 1);
                if (Math.Max(1, source.width >> sourceMip) != Math.Max(1, width >> mip) ||
                    Math.Max(1, source.height >> sourceMip) != Math.Max(1, height >> mip))
                    throw new InvalidOperationException("Normal source mip dimensions do not match the destination.");
                Encode(source, sourceSlice, 1, sourceMip, result, 0, mip);
            }
            result.Apply(false, true);
            return result;
        }
        catch
        {
            UnityEngine.Object.Destroy(result);
            throw;
        }
    }

    // Re-encode the remapped BC5 slice using its original mosaic range across every mip.
    internal static Texture2D ConvertRangeSlice(Texture2DArray source, int slice, Vector4 range)
    {
        if (source == null || source.format != TextureFormat.BC5 || slice < 0 || slice >= source.depth)
            throw new ArgumentException("Invalid remapped BC5 normal slice.");
        var result = new Texture2D(source.width, source.height, TextureFormat.BC5, source.mipmapCount > 1, true);
        try
        {
            result.ignoreMipmapLimit = true;
            for (int mip = 0; mip < source.mipmapCount; mip++)
                Encode(source, slice, 1, mip, result, 0, mip, range);
            result.Apply(false, true);
            return result;
        }
        catch
        {
            UnityEngine.Object.Destroy(result);
            throw;
        }
    }

    private static void Encode(Texture source, int firstSlice, int count, int sourceMip,
        Texture target, int targetSlice, int targetMip, Vector4? range = null)
    {
        string kernelName = range.HasValue ? "EncodeRangeArray" :
            source is Texture2DArray ? "EncodeArray" : "Encode2D";
        EnsureConverter(kernelName);
        int width = Math.Max(1, source.width >> sourceMip);
        int height = Math.Max(1, source.height >> sourceMip);
        int blocksX = (width + 3) / 4, blocksY = (height + 3) / 4;
        int blockCount = checked(blocksX * blocksY * count);
        using (var buffer = new ComputeBuffer(blockCount, 16))
        {
            int kernel = converter.FindKernel(kernelName);
            converter.SetTexture(kernel, "Source", source);
            converter.SetBuffer(kernel, "Blocks", buffer);
            if (range.HasValue) converter.SetVector("NormalRange", range.Value);
            converter.SetInt("Width", width);
            converter.SetInt("Height", height);
            converter.SetInt("Mip", sourceMip - OcbTextureUtils.MipLimit(source));
            converter.SetInt("FirstSlice", firstSlice);
            converter.SetInt("BlocksX", blocksX);
            converter.SetInt("BlocksY", blocksY);
            converter.SetInt("OutputOffset", 0);
            converter.Dispatch(kernel, (blocksX + 7) / 8, (blocksY + 7) / 8, count);
            AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(buffer);
            request.WaitForCompletion();
            if (request.hasError) throw new InvalidOperationException("BC5 normal conversion GPU readback failed.");
            var data = request.GetData<byte>();
            int bytesPerSlice = checked(blocksX * blocksY * 16);
            if (data.Length != checked(bytesPerSlice * count))
                throw new InvalidOperationException("BC5 normal conversion readback returned an invalid data size.");
            for (int i = 0; i < count; i++)
            {
                var pixels = data.GetSubArray(i * bytesPerSlice, bytesPerSlice);
                if (target is Texture2DArray array) array.SetPixelData(pixels, targetMip, targetSlice + i);
                else ((Texture2D)target).SetPixelData(pixels, targetMip);
            }
        }
    }
}
