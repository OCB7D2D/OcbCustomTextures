using System;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

/// <summary>
/// Converts block-paint normal sources into BC5 texture-array banks in bounded
/// GPU batches, preserving source mip alignment and avoiding oversized readbacks.
/// </summary>
internal static class PaintNormalPipeline
{
    // ####################################################################
    // Describe source slices and conversion policy
    // ####################################################################

    // Gpu leaves the encoded data on the GPU; Cpu reads it back through the CPU.
    public enum SmoothingMode { Off, Gpu, Cpu }
    internal enum SmoothingFilter { Gaussian, Bilateral }
    public static SmoothingMode Mode { get; set; } = SmoothingMode.Gpu;
    internal static SmoothingFilter Filter { get; set; } = SmoothingFilter.Gaussian;

    // How much of the filtered normal is mixed in, and how many pixels the filter
    // reads in each direction. Zero selects the default radius of the filter.
    internal const float DefaultStrength = 0.5f;
    internal const int MaxRadius = 8;
    internal static float Strength { get; set; } = DefaultStrength;
    internal static int Radius { get; set; }

    internal static void SetSmoothing(ComputeShader shader)
    {
        shader.SetFloat("Smoothing", Strength);
        shader.SetInt("SmoothingRadius", Radius > 0 ? Radius : Filter == SmoothingFilter.Bilateral ? 3 : 1);
    }

    private static readonly Dictionary<ComputeShader, Dictionary<string, int>> Kernels
        = new Dictionary<ComputeShader, Dictionary<string, int>>();

    internal static void ClearKernelCache()
    {
        Kernels.Clear();
    }

    internal static int GetKernel(ComputeShader shader, string name)
    {
        if (shader == null) throw new ArgumentNullException(nameof(shader));
        if (!Kernels.TryGetValue(shader, out var shaderKernels))
        {
            shaderKernels = new Dictionary<string, int>(StringComparer.Ordinal);
            Kernels[shader] = shaderKernels;
        }
        if (!shaderKernels.TryGetValue(name, out int kernel))
        {
            if (!shader.HasKernel(name)) throw new InvalidOperationException("Missing compute shader kernel: " + name);
            kernel = shader.FindKernel(name);
            shaderKernels[name] = kernel;
        }
        return kernel;
    }

    /// <summary>
    /// Describes a normal texture slice and its source-mip alignment.
    /// </summary>
    internal sealed class Source
    {
        internal Texture Texture;
        internal int Slice;
        internal int MipOffset;
        internal bool IsBC3 => Texture != null &&
            GraphicsFormatUtility.GetLinearFormat(Texture.graphicsFormat) == GraphicsFormat.RGBA_DXT5_UNorm;

        /// <summary>Whether the source stores normals more precisely than BC3 or BC5.</summary>
        public bool IsHighPrecision
        {
            get
            {
                TextureFormat format;
                if (Texture is Texture2D texture) format = texture.format;
                else if (Texture is Texture2DArray array) format = array.format;
                else return false;
                switch (format)
                {
                    case TextureFormat.RGB24:
                    case TextureFormat.RGBA32:
                    case TextureFormat.ARGB32:
                    case TextureFormat.BGRA32:
                    case TextureFormat.BC7:
                    case TextureFormat.BC6H:
                    case TextureFormat.RG16:
                    case TextureFormat.RG32:
                    case TextureFormat.RGB48:
                    case TextureFormat.RGBA64:
                    case TextureFormat.RGHalf:
                    case TextureFormat.RGBAHalf:
                    case TextureFormat.RGFloat:
                    case TextureFormat.RGBAFloat:
                        return true;
                    default:
                        return false;
                }
            }
        }
    }

    /// <summary>Whether smoothing applies to a mosaic, which any BC3 tile decides for all of them.</summary>
    public static bool NeedsSmoothing(Source[] sources, int first, int count)
    {
        if (Mode == SmoothingMode.Off) return false;
        for (int i = first; i < first + count; i++)
            if (sources[i].IsBC3) return true;
        return false;
    }

    /// <summary>Whether any tile of a mosaic has more precision than BC3 or BC5.</summary>
    public static bool HasHighPrecision(Source[] sources, int first, int count)
    {
        for (int i = first; i < first + count; i++)
            if (sources[i].IsHighPrecision) return true;
        return false;
    }

    // ####################################################################
    // Convert sources into BC5 texture banks
    // ####################################################################

    private static int GetBatchSize(int width, int height)
    {
        long blocksX = (Math.Max(1L, width) + 3) / 4;
        long blocksY = (Math.Max(1L, height) + 3) / 4;
        long bytesPerSlice = blocksX * blocksY * 16;
        return (int)Math.Max(1, Math.Min(256, (32L * 1024 * 1024) / bytesPerSlice));
    }

    /// <summary>
    /// Converts normal sources into BC5 banks while preserving the atlas mip layout.
    /// </summary>
    /// <param name="original">The source atlas providing dimensions and texture settings.</param>
    /// <param name="sources">The ordered source texture slices to convert.</param>
    /// <param name="bankSize">The maximum number of slices in each output bank.</param>
    /// <param name="overwritten">Slices a following synchronous pass writes, left unconverted here.</param>
    /// <returns>The converted BC5 texture-array banks.</returns>
    public static Texture2DArray[] Convert(Texture2DArray original, Source[] sources, int bankSize,
        bool[] overwritten = null)
    {
        if (original == null) throw new ArgumentNullException(nameof(original));
        if (sources == null || sources.Length == 0)
            throw new ArgumentException("At least one block paint normal source is required.", nameof(sources));
        if (bankSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(bankSize), "Block paint normal bank size must be positive.");
        if (sources.Length > int.MaxValue - (bankSize - 1) ||
            (sources.Length + bankSize - 1) / bankSize > PaintTextures.MaxBanks)
            throw new InvalidOperationException("Block paint normal source count exceeds the maximum texture bank count.");
        var timer = Stopwatch.StartNew();
        var banks = new Texture2DArray[(sources.Length + bankSize - 1) / bankSize];
        try
        {
            for (int i = 0; i < banks.Length; i++)
            {
                int depth = Math.Min(bankSize, sources.Length - i * bankSize);
                var bank = new Texture2DArray(original.width, original.height, depth,
                    TextureFormat.BC5, original.mipmapCount > 1, true);
                banks[i] = bank;
                bank.name = "extended_bc5_" + original.name + "_bank" + i;
                bank.filterMode = original.filterMode;
                bank.wrapModeU = original.wrapModeU;
                bank.wrapModeV = original.wrapModeV;
                bank.wrapModeW = original.wrapModeW;
                bank.anisoLevel = original.anisoLevel;
                bank.mipMapBias = original.mipMapBias;
                if (bank.mipmapCount != original.mipmapCount)
                    throw new InvalidOperationException("BC5 normal mip count does not match the source atlas.");
            }
            var slices = new List<int>(sources.Length);
            for (int i = 0; i < sources.Length; i++)
                if (overwritten == null || !overwritten[i]) slices.Add(i);
            for (int mip = 0; mip < original.mipmapCount; mip++)
            {
                int width = Math.Max(1, original.width >> mip);
                int height = Math.Max(1, original.height >> mip);
                int blocksX = (width + 3) / 4, blocksY = (height + 3) / 4;
                int blocksPerSlice = checked(blocksX * blocksY);
                int batchSize = GetBatchSize(width, height);
                for (int first = 0; first < slices.Count; first += batchSize)
                {
                    int count = Math.Min(batchSize, slices.Count - first);
                    var stages = new List<Texture2D>();
                    try
                    {
                        using (var buffer = new ComputeBuffer(checked(blocksPerSlice * count), 16))
                        {
                            for (int i = 0; i < count; i++)
                            {
                                Source source = sources[slices[first + i]];
                                Texture texture = PrepareMip(source, mip, width, height,
                                    stages, out int sourceSlice, out int sourceMip);
                                ComputeShader shader = PaintNormalBC5.Converter;
                                int kernel = GetKernel(shader, texture is Texture2DArray ? "EncodeArray" : "Encode2D");
                                shader.SetTexture(kernel, "Source", texture);
                                shader.SetBuffer(kernel, "Blocks", buffer);
                                shader.SetInt("Width", width);
                                shader.SetInt("Height", height);
                                shader.SetInt("Mip", sourceMip);
                                shader.SetInt("FirstSlice", sourceSlice);
                                shader.SetInt("BlocksX", blocksX);
                                shader.SetInt("BlocksY", blocksY);
                                shader.SetInt("OutputOffset", i * blocksPerSlice);
                                shader.Dispatch(kernel, (blocksX + 7) / 8, (blocksY + 7) / 8, 1);
                            }
                            AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(buffer);
                            request.WaitForCompletion();
                            if (request.hasError) throw new InvalidOperationException("BC5 normal conversion GPU readback failed.");
                            var data = request.GetData<byte>();
                            int bytesPerSlice = checked(blocksPerSlice * 16);
                            if (data.Length != checked(bytesPerSlice * count))
                                throw new InvalidOperationException("BC5 normal conversion readback returned an invalid data size.");
                            for (int i = 0; i < count; i++)
                            {
                                int slice = slices[first + i];
                                banks[slice / bankSize].SetPixelData(data.GetSubArray(i * bytesPerSlice, bytesPerSlice),
                                    mip, slice % bankSize);
                            }
                        }
                    }
                    finally
                    {
                        foreach (Texture2D stage in stages) UnityEngine.Object.Destroy(stage);
                    }
                }
            }
            foreach (Texture2DArray bank in banks) bank.Apply(false, true);
            timer.Stop();
            Log.Out("[OcbCustomTextures] BC5 initial conversion: {0} slices, {1} mips, {2} ms.",
                slices.Count, original.mipmapCount, timer.ElapsedMilliseconds);
            return banks;
        }
        catch
        {
            foreach (Texture2DArray bank in banks)
                if (bank != null) UnityEngine.Object.Destroy(bank);
            throw;
        }
    }

    // ####################################################################
    // Select and stage a source mip for GPU sampling
    // ####################################################################

    /// <summary>Selects a source mip, staging sRGB textures for linear sampling.</summary>
    /// <param name="source">The source texture and slice descriptor.</param>
    /// <param name="mip">The destination mip index.</param>
    /// <param name="width">The required source mip width.</param>
    /// <param name="height">The required source mip height.</param>
    /// <param name="stages">Temporary textures to be released by the caller.</param>
    /// <param name="slice">Receives the array slice to sample.</param>
    /// <param name="sourceMip">Receives the mip level to sample.</param>
    /// <returns>The source texture or a temporary staged texture.</returns>
    internal static Texture PrepareMip(Source source, int mip, int width, int height,
        List<Texture2D> stages, out int slice, out int sourceMip)
    {
        if (source == null || source.Texture == null)
            throw new InvalidOperationException("Block paint normal source is unavailable.");
        Texture texture = source.Texture;
        sourceMip = Math.Min(source.MipOffset + mip, texture.mipmapCount - 1);
        slice = source.Slice;
        if (!(texture is Texture2D) && !(texture is Texture2DArray) ||
            texture is Texture2D && slice != 0 || texture is Texture2DArray array && (slice < 0 || slice >= array.depth) ||
            sourceMip < 0 || Math.Max(1, texture.width >> sourceMip) != width ||
            Math.Max(1, texture.height >> sourceMip) != height)
            throw new InvalidOperationException("Block paint normal source slice or mip dimensions do not match the atlas.");
        GraphicsFormat format = GraphicsFormatUtility.GetLinearFormat(texture.graphicsFormat);
        if (!SystemInfo.IsFormatSupported(format, FormatUsage.Sample))
            throw new NotSupportedException("Cannot sample block paint normal source format " + format + ".");
        if (!GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat))
        {
            // Shaders number only the loaded levels
            sourceMip -= OcbTextureUtils.MipLimit(texture);
            return texture;
        }
        int stageMip = 0, stageWidth = width, stageHeight = height;
        int blockWidth = (int)GraphicsFormatUtility.GetBlockWidth(format);
        int blockHeight = (int)GraphicsFormatUtility.GetBlockHeight(format);
        while (stageWidth < blockWidth || stageHeight < blockHeight)
        {
            stageWidth = checked(stageWidth * 2);
            stageHeight = checked(stageHeight * 2);
            stageMip++;
        }
        var stage = new Texture2D(stageWidth, stageHeight, format, stageMip + 1,
            TextureCreationFlags.IgnoreMipmapLimit |
            (stageMip > 0 ? TextureCreationFlags.MipChain : TextureCreationFlags.None));
        stages.Add(stage);
        stage.Apply(false, true);
        OcbTextureUtils.CopyMip(null, texture, slice, sourceMip, stage, 0, stageMip);
        slice = 0;
        sourceMip = stageMip;
        return stage;
    }
}
