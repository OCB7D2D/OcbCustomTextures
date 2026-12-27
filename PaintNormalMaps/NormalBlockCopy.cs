using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

/// <summary>
/// Moves GPU-encoded BC5 blocks into texture arrays without a CPU readback, by
/// copying a texture with one 128-bit texel per block. Unity does not guarantee
/// that copy, so it is verified once and the readback path remains the fallback.
/// </summary>
public static class PaintNormalBlockCopy
{
    public const string Kernel = "EncodeRangeTileDirect";
    public const string GpuRangeKernel = "EncodeRangeTileGpuRange";
    public const GraphicsFormat BlockFormat = GraphicsFormat.R32G32B32A32_UInt;
    public static readonly Dictionary<Vector2Int, RenderTexture> Targets = new Dictionary<Vector2Int, RenderTexture>();
    public static bool? verified;

    public static bool IsAvailable(ComputeShader converter)
    {
        // "cpu" asks for the encoded data to come back through the CPU.
        if (PaintNormalPipeline.Mode == PaintNormalPipeline.SmoothingMode.Cpu) return false;
        if (converter == null || !converter.HasKernel(Kernel)) return false;
        if (!verified.HasValue)
        {
            try { verified = Verify(); }
            catch (Exception ex)
            {
                Log.Warning("[OcbCustomTextures] BC5 block copy check failed: {0}", ex.Message);
                verified = false;
            }
            Log.Out(verified.Value
                ? "[OcbCustomTextures] Encoding BC5 normals directly on the GPU."
                : "[OcbCustomTextures] Direct BC5 block copy is unavailable; reading encoded normals back instead.");
        }
        return verified.Value;
    }

    /// <summary>Returns a reusable render texture holding one texel per block.</summary>
    public static RenderTexture GetTarget(int blocksX, int blocksY)
    {
        var size = new Vector2Int(blocksX, blocksY);
        if (Targets.TryGetValue(size, out RenderTexture target) && target != null && target.IsCreated())
            return target;
        if (target != null) UnityEngine.Object.Destroy(target);
        target = new RenderTexture(new RenderTextureDescriptor(blocksX, blocksY)
            { graphicsFormat = BlockFormat, depthBufferBits = 0, enableRandomWrite = true, msaaSamples = 1 });
        if (!target.Create())
        {
            UnityEngine.Object.Destroy(target);
            throw new InvalidOperationException("Cannot create the BC5 block render texture.");
        }
        Targets[size] = target;
        return target;
    }

    // Round trips known blocks through every mip of a small BC5 array. Neither
    // UInt nor BC5 textures can be read back, so the result goes through floats.
    public static bool Verify()
    {
        CopyTextureSupport required = CopyTextureSupport.DifferentTypes |
            CopyTextureSupport.RTToTexture | CopyTextureSupport.TextureToRT;
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Metal ||
            (SystemInfo.copyTextureSupport & required) != required ||
            !SystemInfo.IsFormatSupported(BlockFormat, FormatUsage.LoadStore) ||
            !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat))
            return false;

        const int size = 16;
        var array = new Texture2DArray(size, size, 2, TextureFormat.BC5, true, true);
        try
        {
            array.Apply(false, true);
            for (int mip = 0; mip < array.mipmapCount; mip++)
            {
                int blocks = (Math.Max(1, size >> mip) + 3) / 4;
                var expected = new byte[blocks * blocks * 16];
                new System.Random(100 + mip).NextBytes(expected);
                var source = new Texture2D(blocks, blocks, TextureFormat.RGBAFloat, false, true);
                var blank = new Texture2D(blocks, blocks, TextureFormat.RGBAFloat, false, true);
                var result = new RenderTexture(blocks, blocks, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear);
                try
                {
                    source.SetPixelData(expected, 0);
                    source.Apply(false, false);
                    blank.SetPixelData(new byte[expected.Length], 0);
                    blank.Apply(false, false);
                    result.Create();
                    Graphics.CopyTexture(source, 0, 0, GetTarget(blocks, blocks), 0, 0);
                    Graphics.CopyTexture(GetTarget(blocks, blocks), 0, 0, array, 1, mip);
                    // Clear the staging texture so a skipped copy cannot pass.
                    Graphics.CopyTexture(blank, 0, 0, GetTarget(blocks, blocks), 0, 0);
                    Graphics.CopyTexture(array, 1, mip, GetTarget(blocks, blocks), 0, 0);
                    Graphics.CopyTexture(GetTarget(blocks, blocks), 0, 0, result, 0, 0);
                    var request = AsyncGPUReadback.Request(result);
                    request.WaitForCompletion();
                    if (request.hasError) return false;
                    var actual = request.GetData<byte>();
                    if (actual.Length != expected.Length) return false;
                    for (int i = 0; i < expected.Length; i++)
                        if (actual[i] != expected[i]) return false;
                }
                finally
                {
                    UnityEngine.Object.Destroy(source);
                    UnityEngine.Object.Destroy(blank);
                    UnityEngine.Object.Destroy(result);
                }
            }
            return true;
        }
        finally { UnityEngine.Object.Destroy(array); }
    }
}
