using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Computes per-mosaic normal ranges and re-encodes BC5 tiles to use their full
/// channel precision, optionally applying configured blur and strength treatment.
/// </summary>
internal static class PaintNormalRangeProcessor
{
    /// <summary>Collects the ranges of a synchronous pass so that the CPU reads them back only once.</summary>
    public sealed class GpuRanges : IDisposable
    {
        public readonly List<CustomTexturesReload.Mosaic> pending = new List<CustomTexturesReload.Mosaic>();
        public readonly ComputeBuffer Bounds;

        public GpuRanges(int mosaics) { Bounds = new ComputeBuffer(Math.Max(1, mosaics) * 4, 4); }

        public int NextOffset => pending.Count * 4;

        public void Add(CustomTexturesReload.Mosaic group) => pending.Add(group);

        public void Resolve(PaintNormalSmoothing.Plan plan)
        {
            if (pending.Count == 0) return;
            var values = new float[pending.Count * 4];
            Bounds.GetData(values);
            for (int i = 0; i < pending.Count; i++)
                plan.Ranges.Set(pending[i].First, pending[i].Count, ToRange(values, i * 4, pending[i]));
            pending.Clear();
        }

        public void Dispose() => Bounds.Dispose();
    }

    public static Vector4 ToRange(float[] values, int offset, CustomTexturesReload.Mosaic group)
    {
        float minX = values[offset], minY = values[offset + 1];
        float maxX = values[offset + 2], maxY = values[offset + 3];
        if (!(minX >= 0 && minX <= maxX && maxX <= 1 && minY >= 0 && minY <= maxY && maxY <= 1))
            throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                "Invalid BC5 normal range for mosaic {0}: min ({1:R}, {2:R}), max ({3:R}, {4:R}).",
                group.First, minX, minY, maxX, maxY));
        return new Vector4(minX, minY, maxX - minX, maxY - minY);
    }

    public static bool Excluded(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group)
    {
        if (PaintMosaicOverrides.HasNormalOverride(group.First)) return true;
        for (int i = 0; i < group.Count; i++)
            if (plan.Excluded[group.First + i]) return true;
        return false;
    }

    // With smoothing off, only remap where there is precision or a treatment to apply.
    public static bool NeedsRange(PaintNormalPipeline.Source[] sources, CustomTexturesReload.Mosaic group)
        => PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Off ||
           PaintNormalTreatment.GetTreatment(group.First) != null ||
           PaintNormalPipeline.HasHighPrecision(sources, group.First, group.Count);

    /// <summary>Marks the slices the following range pass will write, which need no initial conversion.</summary>
    public static bool[] GetOverwritten(MeshDescription mesh, PaintNormalPipeline.Source[] sources)
    {
        var overwritten = new bool[sources.Length];
        foreach (var group in PaintNormalSmoothing.GetGroups(mesh, sources.Length))
            if (!PaintMosaicOverrides.HasNormalOverride(group.First) && NeedsRange(sources, group))
                for (int i = 0; i < group.Count; i++) overwritten[group.First + i] = true;
        return overwritten;
    }

    /// <summary>Processes every mosaic that needs it, yielding only to show loading progress.</summary>
    public static IEnumerator Run(PaintNormalSmoothing.Plan plan, MeshDescription mesh,
        PaintNormalSmoothing.LoadingProgress progress = null)
    {
        var timer = Stopwatch.StartNew();
        int completed = 0, skipped = 0;
        List<CustomTexturesReload.Mosaic> groups = PaintNormalSmoothing.GetGroups(mesh, plan.Sources.Length);
        progress?.Update(0, groups.Count, true);
        ComputeShader converter = PaintNormalBC5.Converter;
        bool direct = PaintNormalBlockCopy.IsAvailable(converter);
        GpuRanges gpu = direct && converter.HasKernel(PaintNormalBlockCopy.GpuRangeKernel)
            ? new GpuRanges(groups.Count) : null;
        using (gpu)
        using (var pool = new PaintNormalBufferPool())
        {
            foreach (var group in groups)
            {
                if (Excluded(plan, group) || !NeedsRange(plan.Sources, group)) skipped++;
                else
                {
                    Encode(plan, group, pool, gpu);
                    completed++;
                }
                if (progress != null && progress.Update(completed + skipped, groups.Count)) yield return null;
            }
            gpu?.Resolve(plan);
        }
        if (progress != null)
        {
            progress.Update(groups.Count, groups.Count, true);
            yield return null;
        }
        Log.Out("[OcbCustomTextures] Range-remapped BC5 normals ({0}): {1} mosaics updated, {2} skipped in {3} ms.",
            direct ? "GPU" : "CPU readback", completed, skipped, timer.ElapsedMilliseconds);
    }

    /// <summary>Re-encodes one mosaic for a console image replacement.</summary>
    public static void EncodeMosaic(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group)
    {
        using (var pool = new PaintNormalBufferPool())
        using (new OcbTextureUtils.ResetQualitySettings())
            Encode(plan, group, pool, null);
    }

    public static void Encode(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group,
        PaintNormalBufferPool pool, GpuRanges gpu)
    {
        var prepared = new List<ComputeBuffer>();
        var raw = new List<ComputeBuffer>();
        ComputeBuffer pixels = null;
        var stages = new List<Texture2D>();
        var outputs = new Texture2D[group.Count];
        PaintNormalTreatment.Settings treatment = PaintNormalTreatment.GetTreatment(group.First);
        using (var ownBounds = gpu == null ? new ComputeBuffer(4, 4) : null)
        {
            ComputeBuffer bounds = gpu != null ? gpu.Bounds : ownBounds;
            int offset = gpu != null ? gpu.NextOffset : 0;
            bounds.SetData(new uint[] { 0x3f800000, 0x3f800000, 0, 0 }, 0, offset, 4);
            try
            {
                ComputeShader shader = PaintNormalBC5.Converter;
                bool smooth = PaintNormalPipeline.NeedsSmoothing(plan.Sources, group.First, group.Count);
                for (int mip = 0; mip < plan.Original.mipmapCount; mip++)
                {
                    int width = Math.Max(1, plan.Original.width >> mip);
                    int height = Math.Max(1, plan.Original.height >> mip);
                    int count = checked(width * height * group.Count);
                    ComputeBuffer filtered = pool.Get(1 + mip, count);
                    prepared.Add(filtered);
                    {
                        shader.SetInt("Width", width);
                        shader.SetInt("Height", height);
                        shader.SetInt("MosaicColumns", group.Width);
                        shader.SetInt("MosaicRows", group.Height);
                        if (treatment != null && mip > 0)
                        {
                            int downsample = PaintNormalPipeline.GetKernel(shader, "DownsampleNormal");
                            shader.SetBuffer(downsample, "PreviousPixels", prepared[mip - 1]);
                            shader.SetBuffer(downsample, "PreparedPixels", filtered);
                            shader.SetInt("InputWidth", Math.Max(1, plan.Original.width >> (mip - 1)));
                            shader.SetInt("InputHeight", Math.Max(1, plan.Original.height >> (mip - 1)));
                            for (int i = 0; i < group.Count; i++)
                            {
                                shader.SetInt("TileIndex", i);
                                shader.Dispatch(downsample, (width + 7) / 8, (height + 7) / 8, 1);
                            }
                        }
                        else
                        {
                            if (pixels == null) pixels = pool.Get(0, count);
                            for (int i = 0; i < group.Count; i++)
                            {
                                Texture texture = PaintNormalPipeline.PrepareMip(plan.Sources[group.First + i], mip,
                                    width, height, stages, out int sourceSlice, out int sourceMip);
                                int decode = PaintNormalPipeline.GetKernel(shader, texture is Texture2DArray ? "DecodeMosaicArray" : "DecodeMosaic2D");
                                shader.SetTexture(decode, "Source", texture);
                                shader.SetBuffer(decode, "MosaicPixels", pixels);
                                shader.SetInt("Mip", sourceMip);
                                shader.SetInt("FirstSlice", sourceSlice);
                                shader.SetInt("TileIndex", i);
                                shader.Dispatch(decode, (width + 7) / 8, (height + 7) / 8, 1);
                            }
                            int prepare = PaintNormalPipeline.GetKernel(shader, "PrepareRangeTile");
                            shader.SetBuffer(prepare, "MosaicPixels", pixels);
                            shader.SetBuffer(prepare, "PreparedPixels", filtered);
                            PaintNormalPipeline.SetSmoothing(shader);
                            for (int i = 0; i < group.Count; i++)
                            {
                                // Tiles read back from the banks were already processed.
                                bool processed = Array.IndexOf(plan.Banks, plan.Sources[group.First + i].Texture) >= 0;
                                int filter = !smooth || processed ? 0 : PaintNormalPipeline.Filter == PaintNormalPipeline.SmoothingFilter.Bilateral ? 2 : 1;
                                shader.SetInt("FilterMode", filter);
                                shader.SetInt("TileIndex", i);
                                shader.Dispatch(prepare, (width + 7) / 8, (height + 7) / 8, 1);
                            }
                        }
                    }
                    if (treatment != null && mip == 0)
                    {
                        ApplyTreatment(plan, group, shader, filtered, treatment, raw);
                    }
                    {
                        int reduce = PaintNormalPipeline.GetKernel(shader, "ReduceRange");
                        shader.SetBuffer(reduce, "PreparedPixels", filtered);
                        shader.SetBuffer(reduce, "RangeBounds", bounds);
                        shader.SetInt("RangeOffset", offset);
                        shader.SetInt("PixelCount", count);
                        int groups = (count + 63) / 64;
                        int groupsX = Math.Min(groups, 65535);
                        int groupsY = Math.Min((groups + groupsX - 1) / groupsX, 65535);
                        shader.SetInt("ReductionWidth", groupsX * 64);
                        shader.Dispatch(reduce, groupsX, groupsY, 1);
                    }
                }
                if (gpu != null)
                {
                    CustomTexturesCmd.NotifyAtlasChanged("opaque");
                    EncodeDirect(plan, group, shader, prepared, bounds, Vector4.zero);
                    gpu.Add(group);
                    LogTreatment(group, treatment);
                    return;
                }
                AsyncGPUReadbackRequest rangeRequest = AsyncGPUReadback.Request(bounds);
                rangeRequest.WaitForCompletion();
                if (rangeRequest.hasError) throw new InvalidOperationException("BC5 normal range readback failed.");
                var values = rangeRequest.GetData<float>();
                if (values.Length != 4)
                    throw new InvalidOperationException("BC5 normal range readback returned an invalid data size.");
                Vector4 range = ToRange(values.ToArray(), 0, group);
                if (PaintNormalBlockCopy.IsAvailable(shader))
                {
                    CustomTexturesCmd.NotifyAtlasChanged("opaque");
                    EncodeDirect(plan, group, shader, prepared, null, range);
                    plan.Ranges.Set(group.First, group.Count, range);
                    LogTreatment(group, treatment);
                    return;
                }
                for (int i = 0; i < outputs.Length; i++)
                {
                    outputs[i] = new Texture2D(plan.Original.width, plan.Original.height,
                        TextureFormat.BC5, plan.Original.mipmapCount > 1, true);
                    outputs[i].ignoreMipmapLimit = true;
                }
                for (int mip = 0; mip < plan.Original.mipmapCount; mip++)
                {
                    int width = Math.Max(1, plan.Original.width >> mip);
                    int height = Math.Max(1, plan.Original.height >> mip);
                    int bx = (width + 3) / 4, by = (height + 3) / 4;
                    int blocks = checked(bx * by);
                    using (var encoded = new ComputeBuffer(checked(blocks * group.Count), 16))
                    {
                        {
                            int kernel = PaintNormalPipeline.GetKernel(shader, "EncodeRangeTile");
                            shader.SetBuffer(kernel, "PreparedPixels", prepared[mip]);
                            shader.SetBuffer(kernel, "Blocks", encoded);
                            shader.SetInt("Width", width);
                            shader.SetInt("Height", height);
                            shader.SetInt("MosaicColumns", group.Width);
                            shader.SetInt("MosaicRows", group.Height);
                            shader.SetInt("BlocksX", bx);
                            shader.SetInt("BlocksY", by);
                            shader.SetVector("NormalRange", range);
                            for (int i = 0; i < group.Count; i++)
                            {
                                shader.SetInt("TileIndex", i);
                                shader.SetInt("OutputOffset", i * blocks);
                                shader.Dispatch(kernel, (bx + 7) / 8, (by + 7) / 8, 1);
                            }
                        }
                        AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(encoded);
                        request.WaitForCompletion();
                        if (request.hasError) throw new InvalidOperationException("Range-remapped BC5 readback failed.");
                        var data = request.GetData<byte>();
                        int bytes = checked(blocks * 16);
                        if (data.Length != checked(bytes * group.Count))
                            throw new InvalidOperationException("Range-remapped BC5 readback returned an invalid data size.");
                        for (int i = 0; i < group.Count; i++) outputs[i].SetPixelData(data.GetSubArray(i * bytes, bytes), mip);
                    }
                }
                CustomTexturesCmd.NotifyAtlasChanged("opaque");
                using (var commands = new CommandBuffer())
                {
                    for (int i = 0; i < group.Count; i++)
                    {
                        outputs[i].Apply(false, true);
                        int slice = group.First + i;
                        Texture2DArray bank = plan.Banks[slice / PaintTextures.BankSize];
                        for (int mip = 0; mip < bank.mipmapCount; mip++)
                            commands.CopyTexture(outputs[i], 0, mip, bank, slice % PaintTextures.BankSize, mip);
                    }
                    Graphics.ExecuteCommandBuffer(commands);
                    plan.Ranges.Set(group.First, group.Count, range);
                }
                LogTreatment(group, treatment);
            }
            finally
            {
                foreach (Texture2D stage in stages) UnityEngine.Object.Destroy(stage);
                foreach (ComputeBuffer buffer in raw) buffer.Dispose();
                foreach (Texture2D output in outputs) if (output != null) UnityEngine.Object.Destroy(output);
            }
        }
    }

    public static void EncodeDirect(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group,
        ComputeShader shader, List<ComputeBuffer> prepared, ComputeBuffer bounds, Vector4 range)
    {
        // With a bounds buffer the shader reads the range itself, at the current RangeOffset.
        int kernel = PaintNormalPipeline.GetKernel(shader,
            bounds != null ? PaintNormalBlockCopy.GpuRangeKernel : PaintNormalBlockCopy.Kernel);
        if (bounds != null) shader.SetBuffer(kernel, "RangeBounds", bounds);
        shader.SetInt("MosaicColumns", group.Width);
        shader.SetInt("MosaicRows", group.Height);
        shader.SetVector("NormalRange", range);
        for (int mip = 0; mip < plan.Original.mipmapCount; mip++)
        {
            int width = Math.Max(1, plan.Original.width >> mip);
            int height = Math.Max(1, plan.Original.height >> mip);
            int bx = (width + 3) / 4, by = (height + 3) / 4;
            RenderTexture blocks = PaintNormalBlockCopy.GetTarget(bx, by);
            shader.SetBuffer(kernel, "PreparedPixels", prepared[mip]);
            shader.SetTexture(kernel, "BlockTexture", blocks);
            shader.SetInt("Width", width);
            shader.SetInt("Height", height);
            shader.SetInt("BlocksX", bx);
            shader.SetInt("BlocksY", by);
            for (int i = 0; i < group.Count; i++)
            {
                int slice = group.First + i;
                shader.SetInt("TileIndex", i);
                shader.Dispatch(kernel, (bx + 7) / 8, (by + 7) / 8, 1);
                Graphics.CopyTexture(blocks, 0, 0, plan.Banks[slice / PaintTextures.BankSize],
                    slice % PaintTextures.BankSize, mip);
            }
        }
    }

    public static void LogTreatment(CustomTexturesReload.Mosaic group, PaintNormalTreatment.Settings treatment)
    {
        if (treatment != null)
            Log.Out("[OcbCustomTextures] Treated block paint mosaic {0} ({1}): blur {2}, strength {3}.",
                group.First, treatment.Id, treatment.Blur, treatment.Strength);
    }

    public static void ApplyTreatment(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group,
        ComputeShader shader, ComputeBuffer pixels, PaintNormalTreatment.Settings treatment,
        List<ComputeBuffer> temporary)
    {
        int width = plan.Original.width, height = plan.Original.height;
        int count = checked(width * height * group.Count);
        float sigma = treatment.Blur * width / 512f;
        if (sigma > 0)
        {
            int radius = Math.Min(256, (int)Math.Ceiling(sigma * 4));
            var weights = new float[radius + 1];
            double sum = 0;
            for (int i = 0; i <= radius; i++)
            {
                weights[i] = (float)Math.Exp(-0.5 * i * i / ((double)sigma * sigma));
                sum += weights[i] * (i == 0 ? 1 : 2);
            }
            for (int i = 0; i < weights.Length; i++) weights[i] /= (float)sum;
            var kernelWeights = new ComputeBuffer(weights.Length, 4);
            temporary.Add(kernelWeights);
            kernelWeights.SetData(weights);
            var vectors = new ComputeBuffer(count, 16);
            temporary.Add(vectors);
            {
                shader.SetInt("Width", width);
                shader.SetInt("Height", height);
                shader.SetInt("MosaicColumns", group.Width);
                shader.SetInt("MosaicRows", group.Height);
                shader.SetInt("BlurRadius", radius);
                foreach (string name in new[] { "BlurNormalHorizontal", "BlurNormalVertical" })
                {
                    int kernel = PaintNormalPipeline.GetKernel(shader, name);
                    shader.SetBuffer(kernel, "PreparedPixels", pixels);
                    shader.SetBuffer(kernel, "BlurVectors", vectors);
                    shader.SetBuffer(kernel, "BlurWeights", kernelWeights);
                    shader.Dispatch(kernel, (width * group.Width + 7) / 8, (height * group.Height + 7) / 8, 1);
                }
            }
        }
        if (treatment.Strength >= 1) return;
        int groups = (count + 63) / 64;
        int groupsX = Math.Min(groups, 65535);
        int groupsY = Math.Min((groups + groupsX - 1) / groupsX, 65535);
        var partials = new ComputeBuffer(checked(groupsX * groupsY), 8);
        temporary.Add(partials);
        int reduce = PaintNormalPipeline.GetKernel(shader, "ReduceNormalMean");
        shader.SetBuffer(reduce, "PreparedPixels", pixels);
        shader.SetBuffer(reduce, "MeanPartials", partials);
        shader.SetInt("PixelCount", count);
        shader.SetInt("ReductionWidth", groupsX * 64);
        shader.Dispatch(reduce, groupsX, groupsY, 1);
        AsyncGPUReadbackRequest request = AsyncGPUReadback.Request(partials);
        request.WaitForCompletion();
        if (request.hasError) throw new InvalidOperationException("Block paint normal mean readback failed.");
        var data = request.GetData<Vector2>();
        if (data.Length != groupsX * groupsY)
            throw new InvalidOperationException("Block paint normal mean readback returned an invalid data size.");
        double x = 0, y = 0;
        for (int i = 0; i < data.Length; i++) { x += data[i].x; y += data[i].y; }
        int apply = PaintNormalPipeline.GetKernel(shader, "ApplyNormalStrength");
        shader.SetBuffer(apply, "PreparedPixels", pixels);
        shader.SetInt("PixelCount", count);
        shader.SetInt("ReductionWidth", groupsX * 64);
        shader.SetVector("NormalMean", new Vector4((float)(x / count), (float)(y / count), 0, 0));
        shader.SetFloat("NormalStrength", treatment.Strength);
        shader.Dispatch(apply, groupsX, groupsY, 1);
    }
}
