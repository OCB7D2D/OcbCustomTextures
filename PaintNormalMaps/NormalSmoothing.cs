using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Runs mosaic-aware normal processing on freshly converted or restored banks,
/// before the caller continues.
/// </summary>
internal static class PaintNormalSmoothing
{
    public sealed class LoadingProgress
    {
        public readonly Action<int, int> report;
        public readonly Stopwatch timer = Stopwatch.StartNew();

        public LoadingProgress(Action<int, int> report) { this.report = report; }

        public bool Update(int completed, int total, bool force = false)
        {
            if (!force && timer.ElapsedMilliseconds < 100) return false;
            report(completed, total);
            timer.Restart();
            return true;
        }
    }

    /// <summary>Owns the sources and target banks for one pass of mosaic normal processing.</summary>
    internal sealed class Plan : IDisposable
    {
        internal readonly PaintNormalPipeline.Source[] Sources;
        internal readonly Texture2DArray[] Banks;
        internal readonly Texture2DArray Original;
        internal readonly List<Texture> Owned;
        /// <summary>Slices this pass must leave untouched.</summary>
        public readonly bool[] Excluded;
        internal readonly PaintNormalRanges Ranges;

        internal Plan(PaintNormalPipeline.Source[] sources, Texture2DArray[] banks,
            Texture2DArray original, List<Texture> owned)
        {
            Sources = sources;
            Banks = banks;
            Original = original;
            Owned = owned;
            Excluded = new bool[sources.Length];
            Ranges = PaintNormalRanges.Get(banks[0]);
            if (Ranges == null && !ReferenceEquals(original, banks[0]) && PaintNormalBC5.RangeAvailable)
                Ranges = PaintNormalRanges.Create(banks[0], sources.Length);
        }

        public void Dispose()
        {
            foreach (Texture texture in Owned) if (texture != null) UnityEngine.Object.Destroy(texture);
            Owned.Clear();
        }
    }

    /// <summary>Runs a plan to completion before returning.</summary>
    public static void RunNow(Plan plan, MeshDescription mesh)
    {
        IEnumerator work = Run(plan, mesh, null);
        try
        {
            using (new OcbTextureUtils.ResetQualitySettings())
                while (work.MoveNext()) { }
        }
        finally { (work as IDisposable)?.Dispose(); }
    }

    /// <summary>Runs a plan, yielding only to let the loading screen show progress.</summary>
    public static IEnumerator Run(Plan plan, MeshDescription mesh, Action<int, int> progress)
        => Process(plan, mesh, progress == null ? null : new LoadingProgress(progress));

    internal static List<CustomTexturesReload.Mosaic> GetGroups(MeshDescription mesh, int count)
    {
        List<CustomTexturesReload.Mosaic> groups = CustomTexturesReload.GetMosaics(mesh);
        var occupied = new bool[count];
        foreach (var group in groups)
            for (int i = 0; i < group.Count; i++) occupied[group.First + i] = true;
        for (int i = 0; i < count; i++)
            if (!occupied[i]) groups.Add(new CustomTexturesReload.Mosaic { First = i, Width = 1, Height = 1 });
        groups.Sort((a, b) => a.First.CompareTo(b.First));
        return groups;
    }

    public static IEnumerator Process(Plan plan, MeshDescription mesh, LoadingProgress progress)
    {
        if (plan.Ranges != null)
        {
            IEnumerator ranges = PaintNormalRangeProcessor.Run(plan, mesh, progress);
            try { while (ranges.MoveNext()) yield return ranges.Current; }
            finally { (ranges as IDisposable)?.Dispose(); }
            yield break;
        }
        var timer = Stopwatch.StartNew();
        int slices = 0, mosaics = 0, skipped = 0;
        var groups = GetGroups(mesh, plan.Sources.Length);
        progress?.Update(0, groups.Count, true);
        foreach (var group in groups)
        {
            bool invalid = PaintMosaicOverrides.HasNormalOverride(group.First);
            for (int i = 0; i < group.Count; i++)
                invalid |= plan.Excluded[group.First + i];
            // Tiles read back from the banks were already processed.
            var filtered = new bool[group.Count];
            int smoothCount = 0;
            if (!invalid && PaintNormalPipeline.NeedsSmoothing(plan.Sources, group.First, group.Count))
                for (int i = 0; i < group.Count; i++)
                {
                    filtered[i] = Array.IndexOf(plan.Banks, plan.Sources[group.First + i].Texture) < 0;
                    if (filtered[i]) smoothCount++;
                }
            if (invalid || smoothCount == 0)
            {
                skipped++;
                if (progress != null && progress.Update(mosaics + skipped, groups.Count)) yield return null;
                continue;
            }
            var outputs = new Texture2D[group.Count];
            try
            {
                for (int i = 0; i < group.Count; i++)
                    if (filtered[i])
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
                    var stages = new List<Texture2D>();
                    try
                    {
                        using (var pixels = new ComputeBuffer(checked(width * height * group.Count), 8))
                        using (var encoded = new ComputeBuffer(checked(blocks * smoothCount), 16))
                        {
                            AsyncGPUReadbackRequest request;
                            int output = 0;
                            {
                                ComputeShader shader = PaintNormalBC5.Converter;
                                shader.SetInt("Width", width);
                                shader.SetInt("Height", height);
                                shader.SetInt("MosaicColumns", group.Width);
                                shader.SetInt("MosaicRows", group.Height);
                                for (int i = 0; i < group.Count; i++)
                                {
                                    Texture texture = PaintNormalPipeline.PrepareMip(plan.Sources[group.First + i], mip,
                                        width, height, stages, out int sourceSlice, out int sourceMip);
                                    int kernel = PaintNormalPipeline.GetKernel(shader, texture is Texture2DArray ? "DecodeMosaicArray" : "DecodeMosaic2D");
                                    shader.SetTexture(kernel, "Source", texture);
                                    shader.SetBuffer(kernel, "MosaicPixels", pixels);
                                    shader.SetInt("Mip", sourceMip);
                                    shader.SetInt("FirstSlice", sourceSlice);
                                    shader.SetInt("TileIndex", i);
                                    shader.Dispatch(kernel, (width + 7) / 8, (height + 7) / 8, 1);
                                }
                                string filter = PaintNormalPipeline.Filter == PaintNormalPipeline.SmoothingFilter.Bilateral
                                    ? "EncodeMosaicBilateral" : "EncodeMosaicTile";
                                int encode = PaintNormalPipeline.GetKernel(shader, filter);
                                shader.SetBuffer(encode, "MosaicPixels", pixels);
                                shader.SetBuffer(encode, "Blocks", encoded);
                                shader.SetInt("BlocksX", bx);
                                shader.SetInt("BlocksY", by);
                                PaintNormalPipeline.SetSmoothing(shader);
                                for (int i = 0; i < group.Count; i++)
                                    if (outputs[i] != null)
                                    {
                                        shader.SetInt("TileIndex", i);
                                        shader.SetInt("OutputOffset", output++ * blocks);
                                        shader.Dispatch(encode, (bx + 7) / 8, (by + 7) / 8, 1);
                                    }
                                request = AsyncGPUReadback.Request(encoded);
                            }
                            request.WaitForCompletion();
                            if (request.hasError)
                                throw new InvalidOperationException("BC5 normal smoothing GPU readback failed.");
                            var data = request.GetData<byte>();
                            int bytes = checked(blocks * 16);
                            if (data.Length != checked(bytes * smoothCount))
                                throw new InvalidOperationException("BC5 normal smoothing readback returned an invalid data size.");
                            output = 0;
                            for (int i = 0; i < group.Count; i++)
                                if (outputs[i] != null)
                                    outputs[i].SetPixelData(data.GetSubArray(output++ * bytes, bytes), mip);
                        }
                    }
                    finally { foreach (Texture2D stage in stages) UnityEngine.Object.Destroy(stage); }
                }
                if (!invalid)
                {
                    CustomTexturesCmd.NotifyAtlasChanged("opaque");
                    using (var commands = new CommandBuffer())
                    {
                        for (int i = 0; i < group.Count; i++)
                            if (outputs[i] != null)
                            {
                                outputs[i].Apply(false, true);
                                int slice = group.First + i;
                                Texture2DArray bank = plan.Banks[slice / PaintTextures.BankSize];
                                for (int mip = 0; mip < bank.mipmapCount; mip++)
                                    commands.CopyTexture(outputs[i], 0, mip, bank, slice % PaintTextures.BankSize, mip);
                            }
                        Graphics.ExecuteCommandBuffer(commands);
                    }
                    slices += smoothCount;
                    mosaics++;
                }
                else skipped++;
            }
            finally
            {
                foreach (Texture2D output in outputs) if (output != null) UnityEngine.Object.Destroy(output);
            }
            if (progress != null && progress.Update(mosaics + skipped, groups.Count)) yield return null;
        }
        if (progress != null)
        {
            progress.Update(groups.Count, groups.Count, true);
            yield return null;
        }
        timer.Stop();
        Log.Out("[OcbCustomTextures] Block paint normal smoothing: {0} slices in {1} mosaics, {2} skipped in {3} ms.",
            slices, mosaics, skipped, timer.ElapsedMilliseconds);
    }
}
