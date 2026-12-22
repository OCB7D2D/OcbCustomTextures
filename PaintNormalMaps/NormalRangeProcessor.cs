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
    private static bool Invalid(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group, bool allowOverride = false)
    {
        if (!allowOverride && PaintMosaicOverrides.HasNormalOverride(group.First)) return true;
        for (int i = 0; i < group.Count; i++)
            if (plan.Invalidated[group.First + i]) return true;
        return false;
    }

    /// <summary>Processes each valid mosaic, waits for GPU range reduction, and records completed work for cancellation-safe resumption.</summary>
    internal static IEnumerator Run(PaintNormalSmoothing.Plan plan, MeshDescription mesh, bool deferred)
    {
        var timer = Stopwatch.StartNew();
        int completed = 0, skipped = 0;
        if (deferred)
        {
            yield return null;
            while (mesh != null && mesh.textureAtlas != null &&
                (!ReferenceEquals(mesh.TexNormal, plan.Banks[0]) ||
                 !ReferenceEquals(mesh.textureAtlas.normalTexture, plan.Banks[0])))
                yield return null;
        }
        List<CustomTexturesReload.Mosaic> groups = PaintNormalSmoothing.GetGroups(mesh, plan.Sources.Length);
        long nextProgress = PaintNormalSmoothing.ProgressIntervalMilliseconds;
        foreach (var group in groups)
        {
            if (plan.IsCompleted(group.First, group.Count) || Invalid(plan, group)) { skipped++; continue; }
            IEnumerator work = Encode(plan, group, deferred);
            try
            {
                while (work.MoveNext()) yield return work.Current;
            }
            finally { (work as IDisposable)?.Dispose(); }
            if (Invalid(plan, group)) skipped++;
            else
            {
                plan.Complete(group.First, group.Count);
                completed++;
            }
            if (deferred)
            {
                if (timer.ElapsedMilliseconds >= nextProgress)
                {
                    Log.Out("[OcbCustomTextures] Range-remapped BC5 normals: {0}/{1} mosaics processed ({2} skipped), {3:F1} s elapsed.",
                        completed + skipped, groups.Count, skipped, timer.Elapsed.TotalSeconds);
                    nextProgress = timer.ElapsedMilliseconds + PaintNormalSmoothing.ProgressIntervalMilliseconds;
                }
                yield return null;
            }
        }
        Log.Out("[OcbCustomTextures] Range-remapped BC5 normals: {0} mosaics updated, {1} skipped in {2} ms.",
            completed, skipped, timer.ElapsedMilliseconds);
    }

    /// <summary>Completes one range-remapped mosaic synchronously for a transaction that cannot defer its texture update.</summary>
    internal static void EncodeImmediate(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group)
    {
        IEnumerator work = Encode(plan, group, false, true);
        try { while (work.MoveNext()) { } }
        finally { (work as IDisposable)?.Dispose(); }
    }

    private static IEnumerator Encode(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group, bool deferred,
        bool allowOverride = false)
    {
        var prepared = new List<ComputeBuffer>();
        var raw = new List<ComputeBuffer>();
        ComputeBuffer pixels = null;
        var stages = new List<Texture2D>();
        var outputs = new Texture2D[group.Count];
        PaintNormalTreatment.Settings treatment = PaintNormalTreatment.GetTreatment(group.First);
        using (var bounds = new ComputeBuffer(4, 4))
        {
            bounds.SetData(new uint[] { 0x3f800000, 0x3f800000, 0, 0 });
            try
            {
                ComputeShader shader = PaintNormalBC5.Converter;
                for (int mip = 0; mip < plan.Original.mipmapCount; mip++)
                {
                    int width = Math.Max(1, plan.Original.width >> mip);
                    int height = Math.Max(1, plan.Original.height >> mip);
                    int count = checked(width * height * group.Count);
                    var filtered = new ComputeBuffer(count, 8);
                    prepared.Add(filtered);
                    using (new OcbTextureUtils.ResetQualitySettings())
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
                            if (pixels == null)
                            {
                                pixels = new ComputeBuffer(count, 8);
                                raw.Add(pixels);
                            }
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
                            shader.SetFloat("Smoothing", 0.5f);
                            for (int i = 0; i < group.Count; i++)
                            {
                                bool smooth = PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Off &&
                                    plan.Sources[group.First + i].IsBC3;
                                int filter = !smooth ? 0 : PaintNormalPipeline.Filter == PaintNormalPipeline.SmoothingFilter.Bilateral ? 2 : 1;
                                shader.SetInt("FilterMode", filter);
                                shader.SetInt("TileIndex", i);
                                shader.Dispatch(prepare, (width + 7) / 8, (height + 7) / 8, 1);
                            }
                        }
                    }
                    if (treatment != null && mip == 0)
                    {
                        IEnumerator work = ApplyTreatment(plan, group, shader, filtered, treatment, raw, deferred);
                        try { while (work.MoveNext()) yield return work.Current; }
                        finally { (work as IDisposable)?.Dispose(); }
                        if (Invalid(plan, group, allowOverride)) yield break;
                    }
                    using (new OcbTextureUtils.ResetQualitySettings())
                    {
                        int reduce = PaintNormalPipeline.GetKernel(shader, "ReduceRange");
                        shader.SetBuffer(reduce, "PreparedPixels", filtered);
                        shader.SetBuffer(reduce, "RangeBounds", bounds);
                        shader.SetInt("PixelCount", count);
                        int groups = (count + 63) / 64;
                        int groupsX = Math.Min(groups, 65535);
                        int groupsY = Math.Min((groups + groupsX - 1) / groupsX, 65535);
                        shader.SetInt("ReductionWidth", groupsX * 64);
                        shader.Dispatch(reduce, groupsX, groupsY, 1);
                    }
                }
                AsyncGPUReadbackRequest rangeRequest = AsyncGPUReadback.Request(bounds);
                plan.Pending = rangeRequest;
                plan.HasPending = true;
                if (!deferred) rangeRequest.WaitForCompletion();
                else while (!rangeRequest.done) yield return null;
                plan.HasPending = false;
                if (rangeRequest.hasError) throw new InvalidOperationException("BC5 normal range readback failed.");
                var values = rangeRequest.GetData<float>();
                if (values.Length != 4)
                    throw new InvalidOperationException("BC5 normal range readback returned an invalid data size.");
                if (!(values[0] >= 0 && values[0] <= values[2] && values[2] <= 1 &&
                      values[1] >= 0 && values[1] <= values[3] && values[3] <= 1))
                    throw new InvalidOperationException(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                        "Invalid BC5 normal range for mosaic {0}: min ({1:R}, {2:R}), max ({3:R}, {4:R}).",
                        group.First, values[0], values[1], values[2], values[3]));
                var range = new Vector4(values[0], values[1], values[2] - values[0], values[3] - values[1]);
                if (Invalid(plan, group, allowOverride)) yield break;
                for (int i = 0; i < outputs.Length; i++)
                    outputs[i] = new Texture2D(plan.Original.width, plan.Original.height,
                        TextureFormat.BC5, plan.Original.mipmapCount > 1, true);
                for (int mip = 0; mip < plan.Original.mipmapCount; mip++)
                {
                    int width = Math.Max(1, plan.Original.width >> mip);
                    int height = Math.Max(1, plan.Original.height >> mip);
                    int bx = (width + 3) / 4, by = (height + 3) / 4;
                    int blocks = checked(bx * by);
                    using (var encoded = new ComputeBuffer(checked(blocks * group.Count), 16))
                    {
                        using (new OcbTextureUtils.ResetQualitySettings())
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
                        plan.Pending = request;
                        plan.HasPending = true;
                        try
                        {
                            if (!deferred) request.WaitForCompletion();
                            else while (!request.done) yield return null;
                            if (request.hasError) throw new InvalidOperationException("Range-remapped BC5 readback failed.");
                            var data = request.GetData<byte>();
                            int bytes = checked(blocks * 16);
                            if (data.Length != checked(bytes * group.Count))
                                throw new InvalidOperationException("Range-remapped BC5 readback returned an invalid data size.");
                            for (int i = 0; i < group.Count; i++) outputs[i].SetPixelData(data.GetSubArray(i * bytes, bytes), mip);
                        }
                        finally
                        {
                            if (!request.done) request.WaitForCompletion();
                            plan.HasPending = false;
                        }
                    }
                    if (Invalid(plan, group, allowOverride)) yield break;
                }
                if (Invalid(plan, group, allowOverride)) yield break;
                CustomTexturesCmd.NotifyAtlasChanged("opaque");
                using (new OcbTextureUtils.ResetQualitySettings())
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
                if (treatment != null)
                    Log.Out("[OcbCustomTextures] Treated block paint mosaic {0} ({1}): blur {2}, strength {3}.",
                        group.First, treatment.Id, treatment.Blur, treatment.Strength);
                if (deferred) PaintTexturePreviews.Refresh(group.First, group.Count);
            }
            finally
            {
                if (plan.HasPending && !plan.Pending.done)
                    plan.Pending.WaitForCompletion();
                plan.Pending = default(AsyncGPUReadbackRequest);
                plan.HasPending = false;
                foreach (Texture2D stage in stages) UnityEngine.Object.Destroy(stage);
                foreach (ComputeBuffer buffer in raw) buffer.Dispose();
                foreach (ComputeBuffer buffer in prepared) buffer.Dispose();
                foreach (Texture2D output in outputs) if (output != null) UnityEngine.Object.Destroy(output);
            }
        }
    }

    private static IEnumerator ApplyTreatment(PaintNormalSmoothing.Plan plan, CustomTexturesReload.Mosaic group,
        ComputeShader shader, ComputeBuffer pixels, PaintNormalTreatment.Settings treatment,
        List<ComputeBuffer> temporary, bool deferred)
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
            using (new OcbTextureUtils.ResetQualitySettings())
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
        if (treatment.Strength >= 1) yield break;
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
        plan.Pending = request;
        plan.HasPending = true;
        if (!deferred) request.WaitForCompletion();
        else while (!request.done) yield return null;
        plan.HasPending = false;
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
