using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Coordinates mosaic-aware BC3 normal smoothing in immediate or deferred jobs.
/// Deferred work can be cancelled, suspended across atlas reloads, and resumed
/// without applying stale results to a changed world.
/// </summary>
internal static class PaintNormalSmoothing
{
    internal const int ProgressIntervalMilliseconds = 5000;

    /// <summary>Owns source, output, and completion state for one batch of mosaic normal processing.</summary>
    internal sealed class Plan : IDisposable
    {
        internal readonly PaintNormalPipeline.Source[] Sources;
        internal readonly Texture2DArray[] Banks;
        internal readonly Texture2DArray Original;
        internal readonly List<Texture> Owned;
        internal readonly bool[] Invalidated;
        private readonly bool[] completed;
        internal readonly PaintNormalRanges Ranges;
        internal AsyncGPUReadbackRequest Pending;
        internal bool HasPending;
        internal bool ReleaseOriginal;
        private bool disposed;

        internal Plan(PaintNormalPipeline.Source[] sources, Texture2DArray[] banks,
            Texture2DArray original, List<Texture> owned)
        {
            Sources = sources;
            Banks = banks;
            Original = original;
            Owned = owned;
            Invalidated = new bool[sources.Length];
            completed = new bool[sources.Length];
            Ranges = PaintNormalRanges.Get(banks[0]);
            if (Ranges == null && !ReferenceEquals(original, banks[0]) && PaintNormalBC5.RangeAvailable)
                Ranges = PaintNormalRanges.Create(banks[0], sources.Length);
        }

        internal bool IsCompleted(int first, int count)
        {
            for (int i = first; i < first + count; i++)
                if (!completed[i]) return false;
            return true;
        }

        internal void Complete(int first, int count)
        {
            for (int i = first; i < first + count; i++) completed[i] = true;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            foreach (Texture texture in Owned) if (texture != null) UnityEngine.Object.Destroy(texture);
            if (ReleaseOriginal) OcbCustomTextures.ReleaseTexture(Original, Banks[0]);
        }
    }

    /// <summary>Tracks a deferred smoothing coroutine and whether its plan is suspended for an atlas reload.</summary>
    private sealed class Job
    {
        internal Plan Plan;
        internal GameManager Owner;
        internal IEnumerator Work;
        internal Coroutine Coroutine;
        internal bool Suspended;
    }

    private static readonly object Sync = new object();
    private static readonly List<Job> jobs = new List<Job>();
    private static readonly List<Plan> suspended = new List<Plan>();

    internal static void Cancel()
    {
        lock (Sync)
        {
        bool hadWork = jobs.Count != 0 || suspended.Count != 0;
        StopJobs(null);
        foreach (Plan plan in suspended) plan.Dispose();
        suspended.Clear();
        if (hadWork) Log.Out("[OcbCustomTextures] Deferred block paint normal smoothing cancelled.");
        }
    }

    internal static void Suspend(Texture2DArray retainedBank)
    {
        lock (Sync)
        {
        int previous = suspended.Count;
        StopJobs(retainedBank);
        if (suspended.Count > previous)
            Log.Out("[OcbCustomTextures] Suspended {0} deferred block paint normal job(s) for atlas reload.", suspended.Count - previous);
        }
    }

    private static void StopJobs(Texture2DArray retainedBank)
    {
        while (jobs.Count != 0)
        {
            Job job = jobs[jobs.Count - 1];
            jobs.RemoveAt(jobs.Count - 1);
            job.Suspended = retainedBank != null && ReferenceEquals(job.Plan.Banks[0], retainedBank);
            if (job.Suspended) suspended.Add(job.Plan);
            if (job.Owner != null && job.Coroutine != null) job.Owner.StopCoroutine(job.Coroutine);
            (job.Work as IDisposable)?.Dispose();
            if (!job.Suspended) job.Plan.Dispose();
        }
    }

    internal static void Resume(MeshDescription mesh)
    {
        lock (Sync)
        {
        int resumed = 0;
        while (suspended.Count != 0)
        {
            Plan plan = suspended[0];
            suspended.RemoveAt(0);
            if (mesh == null || mesh.textureAtlas == null ||
                !ReferenceEquals(mesh.textureAtlas.normalTexture, plan.Banks[0]))
            {
                Log.Warning("[OcbCustomTextures] Discarding suspended block paint normal processing for a replaced atlas.");
                plan.Dispose();
                continue;
            }
            try { StartDeferred(plan, mesh); }
            catch { plan.Dispose(); throw; }
            resumed++;
        }
        if (resumed != 0)
            Log.Out("[OcbCustomTextures] Resumed {0} deferred block paint normal job(s) after atlas reload.", resumed);
        }
    }

    internal static Dictionary<Plan, bool[]> CaptureInvalidation()
    {
        lock (Sync)
        {
            var snapshot = new Dictionary<Plan, bool[]>();
            foreach (Job job in jobs)
                snapshot[job.Plan] = (bool[])job.Plan.Invalidated.Clone();
            foreach (Plan plan in suspended)
                snapshot[plan] = (bool[])plan.Invalidated.Clone();
            return snapshot;
        }
    }

    internal static void RestoreInvalidation(Dictionary<Plan, bool[]> snapshot)
    {
        lock (Sync)
            foreach (var entry in snapshot)
                Array.Copy(entry.Value, entry.Key.Invalidated, entry.Value.Length);
    }

    internal static void Invalidate(int first, int count)
    {
        lock (Sync)
        {
        foreach (Job job in jobs) Invalidate(job.Plan, first, count);
        foreach (Plan plan in suspended) Invalidate(plan, first, count);
        }
    }

    private static void Invalidate(Plan plan, int first, int count)
    {
        for (int i = Math.Max(0, first); i < Math.Min(plan.Invalidated.Length, first + count); i++)
            plan.Invalidated[i] = true;
    }

    /// <summary>Runs the smoothing iterator to completion before returning, for reloads that require immediate results.</summary>
    internal static void RunImmediate(Plan plan, MeshDescription mesh)
    {
        IEnumerator work = Run(plan, mesh, false);
        try { while (work.MoveNext()) { } }
        finally { (work as IDisposable)?.Dispose(); }
    }

    internal static void StartDeferred(Plan plan, MeshDescription mesh)
    {
        lock (Sync)
        {
        if (GameManager.Instance == null)
            throw new InvalidOperationException("Cannot schedule block paint normal smoothing without a game manager.");
        var job = new Job { Plan = plan, Owner = GameManager.Instance, Work = Run(plan, mesh, true) };
        jobs.Add(job);
        try { job.Coroutine = job.Owner.StartCoroutine(RunDeferred(job)); }
        catch { jobs.Remove(job); (job.Work as IDisposable)?.Dispose(); throw; }
        }
    }

    private static IEnumerator RunDeferred(Job job)
    {
        try
        {
            while (true)
            {
                bool moved;
                try { moved = job.Work.MoveNext(); }
                catch (Exception ex)
                {
                    Log.Error("[OcbCustomTextures] Deferred block paint normal smoothing failed: {0}", ex);
                    yield break;
                }
                if (!moved) yield break;
                yield return job.Work.Current;
            }
        }
        finally
        {
            (job.Work as IDisposable)?.Dispose();
            if (!job.Suspended) job.Plan.Dispose();
            jobs.Remove(job);
        }
    }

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

    private static void ReportProgress(Stopwatch timer, ref long nextProgress,
        int total, int mosaics, int skipped, int slices)
    {
        long elapsed = timer.ElapsedMilliseconds;
        if (elapsed < nextProgress) return;
        nextProgress = elapsed + ProgressIntervalMilliseconds;
        if (total == 0)
            Log.Out("[OcbCustomTextures] Deferred block paint normal smoothing: waiting for the atlas ({0:F1} s elapsed).", elapsed / 1000.0);
        else
            Log.Out("[OcbCustomTextures] Deferred block paint normal smoothing: {0}/{1} mosaics processed ({2} smoothed, {3} skipped), {4} slices updated; {5:F1} s elapsed.",
                mosaics + skipped, total, mosaics, skipped, slices, elapsed / 1000.0);
    }

    private static IEnumerator Run(Plan plan, MeshDescription mesh, bool deferred)
    {
        if (plan.Ranges != null)
        {
            IEnumerator ranges = PaintNormalRangeProcessor.Run(plan, mesh, deferred);
            try { while (ranges.MoveNext()) yield return ranges.Current; }
            finally { (ranges as IDisposable)?.Dispose(); }
            yield break;
        }
        var timer = Stopwatch.StartNew();
        long activeTicks = 0, nextProgress = ProgressIntervalMilliseconds;
        int slices = 0, mosaics = 0, skipped = 0;
        try
        {
            if (deferred)
            {
                yield return null;
                while (mesh != null && mesh.textureAtlas != null &&
                    (!ReferenceEquals(mesh.TexNormal, plan.Banks[0]) ||
                     !ReferenceEquals(mesh.textureAtlas.normalTexture, plan.Banks[0])))
                {
                    ReportProgress(timer, ref nextProgress, 0, mosaics, skipped, slices);
                    yield return null;
                }
            }
            var groups = GetGroups(mesh, plan.Sources.Length);
            foreach (var group in groups)
            {
                if (plan.IsCompleted(group.First, group.Count)) { skipped++; continue; }
                bool invalid = PaintMosaicOverrides.HasNormalOverride(group.First);
                int smoothCount = 0;
                for (int i = 0; i < group.Count; i++)
                {
                    invalid |= plan.Invalidated[group.First + i];
                    if (plan.Sources[group.First + i].IsBC3) smoothCount++;
                }
                if (invalid || smoothCount == 0)
                {
                    skipped++;
                    if (deferred) ReportProgress(timer, ref nextProgress, groups.Count, mosaics, skipped, slices);
                    continue;
                }
                long start = Stopwatch.GetTimestamp();
                var outputs = new Texture2D[group.Count];
                try
                {
                    for (int i = 0; i < group.Count; i++)
                        if (plan.Sources[group.First + i].IsBC3)
                            outputs[i] = new Texture2D(plan.Original.width, plan.Original.height,
                                TextureFormat.BC5, plan.Original.mipmapCount > 1, true);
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
                                using (new OcbTextureUtils.ResetQualitySettings())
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
                                    shader.SetFloat("Smoothing", 0.5f);
                                    for (int i = 0; i < group.Count; i++)
                                        if (outputs[i] != null)
                                        {
                                            shader.SetInt("TileIndex", i);
                                            shader.SetInt("OutputOffset", output++ * blocks);
                                            shader.Dispatch(encode, (bx + 7) / 8, (by + 7) / 8, 1);
                                        }
                                    request = AsyncGPUReadback.Request(encoded);
                                }
                                plan.Pending = request;
                                plan.HasPending = true;
                                try
                                {
                                    if (!deferred) request.WaitForCompletion();
                                    else
                                    {
                                        activeTicks += Stopwatch.GetTimestamp() - start;
                                        while (!request.done)
                                        {
                                            ReportProgress(timer, ref nextProgress, groups.Count, mosaics, skipped, slices);
                                            yield return null;
                                        }
                                        start = Stopwatch.GetTimestamp();
                                    }
                                    if (request.hasError)
                                    {
                                        if (!deferred) throw new InvalidOperationException("BC5 normal smoothing GPU readback failed.");
                                        Log.Error("[OcbCustomTextures] BC5 normal smoothing readback failed for mosaic {0} mip {1}.", group.First, mip);
                                        yield break;
                                    }
                                    var data = request.GetData<byte>();
                                    int bytes = checked(blocks * 16);
                                    if (data.Length != checked(bytes * smoothCount))
                                        throw new InvalidOperationException("BC5 normal smoothing readback returned an invalid data size.");
                                    output = 0;
                                    for (int i = 0; i < group.Count; i++)
                                        if (outputs[i] != null)
                                            outputs[i].SetPixelData(data.GetSubArray(output++ * bytes, bytes), mip);
                                }
                                finally
                                {
                                    if (!request.done) request.WaitForCompletion();
                                    plan.HasPending = false;
                                }
                            }
                        }
                        finally { foreach (Texture2D stage in stages) UnityEngine.Object.Destroy(stage); }
                    }
                    for (int i = 0; i < group.Count; i++) invalid |= plan.Invalidated[group.First + i];
                    if (!invalid)
                    {
                        CustomTexturesCmd.NotifyAtlasChanged("opaque");
                        using (new OcbTextureUtils.ResetQualitySettings())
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
                        plan.Complete(group.First, group.Count);
                        if (deferred) PaintTexturePreviews.Refresh(group.First, group.Count);
                        slices += smoothCount;
                        mosaics++;
                    }
                    else skipped++;
                }
                finally
                {
                    foreach (Texture2D output in outputs) if (output != null) UnityEngine.Object.Destroy(output);
                    activeTicks += Stopwatch.GetTimestamp() - start;
                }
                if (deferred)
                {
                    ReportProgress(timer, ref nextProgress, groups.Count, mosaics, skipped, slices);
                    yield return null;
                }
            }
            timer.Stop();
            string mode = deferred ? "deferred" : "immediate";
            if (PaintNormalPipeline.Filter == PaintNormalPipeline.SmoothingFilter.Bilateral) mode += ", bilateral";
            Log.Out("[OcbCustomTextures] BC3 normal smoothing ({0}): {1} slices in {2} mosaics, {3} skipped; {4} ms elapsed, {5:F1} ms main-thread time.",
                mode, slices, mosaics, skipped,
                timer.ElapsedMilliseconds, activeTicks * 1000.0 / Stopwatch.Frequency);
        }
        finally
        {
            if (plan.HasPending && !plan.Pending.done) plan.Pending.WaitForCompletion();
            plan.HasPending = false;
        }
    }
}
