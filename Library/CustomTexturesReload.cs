using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;

/// <summary>
/// Reloads shader and texture sources for complete paint mosaics. Atlas updates
/// snapshot their original slices and metadata so failed replacements can roll
/// back without leaving previews, ranges, or smoothing state out of sync.
/// </summary>
internal static class CustomTexturesReload
{
    // ####################################################################
    // Dispatch reload commands and manage shader state
    // ####################################################################

    /// <summary>Describes contiguous atlas slices arranged as a row-major tile grid.</summary>
    internal sealed class Mosaic
    {
        internal int First;
        internal int Width;
        internal int Height;
        internal int Count => Width * Height;
    }

    /// <summary>Describes one validated source-to-bank copy queued for a mosaic update.</summary>
    private sealed class TextureCopy
    {
        internal Texture2DArray Destination;
        internal int Slice;
        internal Texture Source;
        internal int SourceSlice;
        internal bool QualityMatched;
    }

    /// <summary>Owns a backup of a contiguous range of original slices in one atlas bank.</summary>
    private sealed class OriginalSlices
    {
        internal Texture2DArray Bank;
        internal Texture2DArray Copy;
        internal int First;
        internal int Count;
    }

    private static readonly Texture2DArray[] ModifiedBanks = new Texture2DArray[3];
    private static readonly List<OriginalSlices> OriginalBackups = new List<OriginalSlices>();

    /// <summary>Captures texture slices, normal ranges, and smoothing state to restore after a failed mosaic update.</summary>
    private sealed class MosaicSnapshot : IDisposable
    {
        private readonly Mosaic mosaic;
        private readonly List<OriginalSlices> slices = new List<OriginalSlices>();
        private readonly Texture2DArray[] modified = (Texture2DArray[])ModifiedBanks.Clone();
        private readonly int backupCount = OriginalBackups.Count;
        private readonly Dictionary<PaintNormalSmoothing.Plan, bool[]> invalidation =
            PaintNormalSmoothing.CaptureInvalidation();
        private readonly PaintNormalRanges ranges;
        private readonly Vector4[] rangeValues;

        internal MosaicSnapshot(TextureAtlas atlas, Mosaic mosaic)
        {
            this.mosaic = mosaic;
            ranges = PaintNormalRanges.Get(atlas.normalTexture);
            if (ranges != null)
            {
                rangeValues = new Vector4[mosaic.Count];
                for (int i = 0; i < rangeValues.Length; i++)
                    rangeValues[i] = ranges.Get(mosaic.First + i);
            }
            try
            {
                using (new OcbTextureUtils.ResetQualitySettings())
                    for (int channel = 0; channel < 3; channel++)
                    {
                        Texture2DArray source = (channel == 0 ? atlas.diffuseTexture :
                            channel == 1 ? atlas.normalTexture : atlas.specularTexture) as Texture2DArray;
                        Texture2DArray[] banks = GetMosaicBanks(source, mosaic, channel);
                        int firstBank = mosaic.First / PaintTextures.BankSize;
                        int lastBank = (mosaic.First + mosaic.Count - 1) / PaintTextures.BankSize;
                        for (int index = firstBank; index <= lastBank; index++)
                        {
                            Texture2DArray bank = banks[index];
                            int first = Math.Max(mosaic.First - index * PaintTextures.BankSize, 0);
                            int count = Math.Min(mosaic.First + mosaic.Count - index * PaintTextures.BankSize, bank.depth) - first;
                            var copy = new Texture2DArray(bank.width, bank.height, count,
                                bank.graphicsFormat, TextureCreationFlags.MipChain, bank.mipmapCount);
                            slices.Add(new OriginalSlices { Bank = bank, Copy = copy, First = first, Count = count });
                            copy.Apply(false, true);
                            for (int i = 0; i < count; i++)
                                for (int mip = 0; mip < bank.mipmapCount; mip++)
                                    Graphics.CopyTexture(bank, first + i, mip, copy, i, mip);
                        }
                    }
            }
            catch { Dispose(); throw; }
        }

        internal void Restore()
        {
            using (new OcbTextureUtils.ResetQualitySettings())
                foreach (OriginalSlices item in slices)
                    for (int i = 0; i < item.Count; i++)
                        for (int mip = 0; mip < item.Bank.mipmapCount; mip++)
                            Graphics.CopyTexture(item.Copy, i, mip, item.Bank, item.First + i, mip);
            if (ranges != null) ranges.Restore(mosaic.First, rangeValues);
            PaintNormalSmoothing.RestoreInvalidation(invalidation);
            for (int i = OriginalBackups.Count - 1; i >= backupCount; i--)
            {
                UnityEngine.Object.Destroy(OriginalBackups[i].Copy);
                OriginalBackups.RemoveAt(i);
            }
            Array.Copy(modified, ModifiedBanks, modified.Length);
            PaintTexturePreviews.Refresh(mosaic.First, mosaic.Count);
        }

        public void Dispose()
        {
            foreach (OriginalSlices item in slices)
                if (item.Copy != null) UnityEngine.Object.Destroy(item.Copy);
            slices.Clear();
        }
    }

    /// <summary>Runs an atlas update with snapshots for every affected mosaic and restores them if the update throws.</summary>
    internal static void RunMosaicTransaction(TextureAtlas atlas, IEnumerable<Mosaic> mosaics, Action update)
    {
        var snapshots = new List<MosaicSnapshot>();
        try
        {
            foreach (Mosaic mosaic in mosaics) snapshots.Add(new MosaicSnapshot(atlas, mosaic));
            CustomTexturesCmd.NotifyAtlasChanged("opaque");
            try { update(); }
            catch (Exception error)
            {
                var failures = new List<Exception>();
                for (int i = snapshots.Count - 1; i >= 0; i--)
                    try { snapshots[i].Restore(); }
                    catch (Exception restoreError) { failures.Add(restoreError); }
                if (failures.Count != 0)
                {
                    failures.Insert(0, error);
                    throw new InvalidOperationException("Mosaic update failed: " + error.Message +
                        "; restoring its previous state also failed: " + failures[1].Message,
                        new AggregateException(failures));
                }
                throw;
            }
        }
        finally
        {
            foreach (MosaicSnapshot snapshot in snapshots) snapshot.Dispose();
        }
    }

    internal static bool HasModifiedBanks(TextureAtlas atlas)
        => atlas != null &&
            (ModifiedBanks[0] != null && ReferenceEquals(ModifiedBanks[0], atlas.diffuseTexture) ||
             ModifiedBanks[1] != null && ReferenceEquals(ModifiedBanks[1], atlas.normalTexture) ||
             ModifiedBanks[2] != null && ReferenceEquals(ModifiedBanks[2], atlas.specularTexture));

    internal static void ClearModifiedBanks()
    {
        if (OriginalBackups.Count != 0)
            throw new InvalidOperationException("Original block paint atlas slices have not been restored.");
        Array.Clear(ModifiedBanks, 0, ModifiedBanks.Length);
    }

    private static void MarkModified(Texture2DArray[] banks, Mosaic mosaic, int channel)
    {
        int bankSize = PaintTextures.BankSize;
        int firstBank = mosaic.First / bankSize;
        int lastBank = (mosaic.First + mosaic.Count - 1) / bankSize;
        for (int index = firstBank; index <= lastBank; index++)
        {
            Texture2DArray bank = banks[index];
            if (bank.name.StartsWith("extended_", StringComparison.Ordinal)) continue;
            int first = Math.Max(mosaic.First - index * bankSize, 0);
            int count = Math.Min(mosaic.First + mosaic.Count - index * bankSize, bank.depth) - first;
            if (OriginalBackups.Exists(entry => ReferenceEquals(entry.Bank, bank) &&
                entry.First == first && entry.Count == count)) continue;
            var copy = new Texture2DArray(bank.width, bank.height, count,
                bank.graphicsFormat, TextureCreationFlags.MipChain, bank.mipmapCount);
            try
            {
                copy.Apply(false, true);
                using (new OcbTextureUtils.ResetQualitySettings())
                    for (int i = 0; i < count; i++)
                        for (int mip = 0; mip < bank.mipmapCount; mip++)
                            Graphics.CopyTexture(bank, first + i, mip, copy, i, mip);
                OriginalBackups.Add(new OriginalSlices { Bank = bank, Copy = copy, First = first, Count = count });
            }
            catch { UnityEngine.Object.Destroy(copy); throw; }
        }
        ModifiedBanks[channel] = banks[0];
    }

    internal static void RestoreOriginalSlices()
    {
        if (OriginalBackups.Count == 0) return;
        CustomTexturesCmd.NotifyAtlasChanged("opaque");
        using (new OcbTextureUtils.ResetQualitySettings())
            foreach (OriginalSlices backup in OriginalBackups)
            {
                if (backup.Bank == null)
                {
                    Log.Warning("[OcbCustomTextures] An original block paint atlas was destroyed before its temporary changes could be restored.");
                    continue;
                }
                for (int i = 0; i < backup.Count; i++)
                    for (int mip = 0; mip < backup.Bank.mipmapCount; mip++)
                        Graphics.CopyTexture(backup.Copy, i, mip, backup.Bank, backup.First + i, mip);
            }
        foreach (OriginalSlices backup in OriginalBackups) UnityEngine.Object.Destroy(backup.Copy);
        OriginalBackups.Clear();
    }

    /// <summary>Dispatches a custom texture or shader reload command.</summary>
    /// <param name="args">Command tokens, including the command name and arguments.</param>
    internal static void Execute(List<string> args)
    {
        if (args.Count >= 2 && args[1] == "shader" && args.Count <= 3)
        {
            ExecuteShader(args.Count == 3 ? args[2] : null);
            return;
        }
        if (args.Count >= 3 && args[1] == "texture")
        {
            if (!int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out int id))
            {
                Log.Error("[OcbCustomTextures] Invalid block paint texture ID: {0}", args[2]);
                return;
            }
            try
            {
                if (args.Count == 3) ReloadSources(id, false);
                else if (args.Count == 4 && args[3] == "unload") ReloadSources(id, true);
                else if (args.Count == 5) LoadPng(id, args[3], args[4]);
                else Log.Warning("[OcbCustomTextures] Usage: ct load texture <id> [unload|<albedo|normal|specular> <png>]");
            }
            catch (Exception ex) when (IsExpectedError(ex))
            {
                Log.Error("[OcbCustomTextures] Texture load failed: {0}", ex.Message);
            }
            return;
        }
        Log.Warning("[OcbCustomTextures] Usage: ct load shader [bundle?asset] | ct load texture <id> [unload|<albedo|normal|specular> <png>]");
    }

    /// <summary>Reloads the paint shader and optionally selects a bundle asset.</summary>
    /// <param name="value">Optional bundle-and-asset identifier, or
    /// <see langword="null"/> to reload the current selection.</param>
    internal static void ExecuteShader(string value)
    {
        PaintShader.ReloadState previous = PaintShader.CaptureReload();
        try
        {
            DataLoader.DataPathIdentifier path = default;
            if (value != null)
            {
                path = DataLoader.ParseDataPathIdentifier(value);
                if (!path.IsBundle || string.IsNullOrWhiteSpace(path.BundlePath) ||
                    string.IsNullOrWhiteSpace(path.AssetName))
                    throw new ArgumentException("Invalid block paint shader bundle or asset path: " + value);
            }
            if (!string.IsNullOrEmpty(PaintShader.LoadedBundle))
                ReleaseBundles(new[] { PaintShader.LoadedBundle });
            PaintShader.PrepareReload();
            if (value != null) PaintShader.SelectShader(path);
            if (!PaintShader.IsEnabled)
            {
                Log.Out("[OcbCustomTextures] Block paint shader bundle unloaded; shader remains disabled");
                return;
            }
            if (!PaintShader.ApplyReload(out bool ready))
            {
                PaintShader.RestoreReload(previous);
                return;
            }
            Log.Out("[OcbCustomTextures] Block paint shader reload {0}",
                ready ? "completed" : "deferred until the block paint material loads");
        }
        catch (Exception ex) when (IsExpectedError(ex))
        {
            PaintShader.RestoreReload(previous);
            Log.Error("[OcbCustomTextures] Shader load failed: {0}", ex.Message);
        }
    }

    private static bool IsExpectedError(Exception ex)
        => ex is ArgumentException || ex is InvalidOperationException ||
            ex is NotSupportedException || ex is IOException ||
            ex is UnauthorizedAccessException || ex is FormatException || ex is OverflowException;

    private static void ReleaseBundles(IEnumerable<string> paths)
    {
        FieldInfo cacheField = AccessTools.Field(typeof(AssetBundleManager), "dictAssetBundleRefs");
        if (cacheField == null || !(cacheField.GetValue(AssetBundleManager.Instance) is IDictionary cache))
            throw new InvalidOperationException("Cannot access the game asset bundle cache.");

        var loaded = new List<KeyValuePair<string, AssetBundle>>();
        foreach (string path in paths)
        {
            // The game keys its bundle cache by path followed by version 1.
            string key = path + "1";
            if (!cache.Contains(key)) continue;
            object entry = cache[key];
            FieldInfo bundleField = entry == null ? null : AccessTools.Field(entry.GetType(), "assetBundle");
            AssetBundle bundle = bundleField?.GetValue(entry) as AssetBundle;
            if (bundle == null)
                throw new InvalidOperationException("Cannot access loaded asset bundle: " + path);
            loaded.Add(new KeyValuePair<string, AssetBundle>(key, bundle));
        }
        foreach (var pair in loaded)
        {
            pair.Value.Unload(false);
            cache.Remove(pair.Key);
        }
        Log.Out("[OcbCustomTextures] Released {0} cached bundle(s) without destroying loaded assets.", loaded.Count);
    }

    // ####################################################################
    // Discover the mosaic associated with a paint ID or atlas slice
    // ####################################################################

    private static MeshDescription GetReadyMesh()
    {
        if (GameManager.IsDedicatedServer || GameManager.Instance == null ||
            GameManager.Instance.World == null || !PaintTextures.Ready)
            throw new InvalidOperationException("Block paint textures are not ready in an active client world.");
        MeshDescription mesh = CustomTexturesCmd.GetMesh("opaque");
        if (mesh == null) throw new InvalidOperationException("Block paint texture atlas is unavailable.");
        return mesh;
    }

    /// <summary>Finds the mosaic containing a mapped paint ID or atlas slice.</summary>
    /// <param name="mesh">The ready opaque mesh with its texture atlas.</param>
    /// <param name="index">The paint ID, or an atlas slice when <paramref name="byId"/> is false.</param>
    /// <param name="byId">Whether <paramref name="index"/> is a paint ID.</param>
    /// <returns>The mosaic layout containing the mapped paint slice.</returns>
    /// <exception cref="ArgumentException">The ID or slice is invalid.</exception>
    /// <exception cref="InvalidOperationException">The texture atlas is unavailable.</exception>
    internal static Mosaic GetMosaic(MeshDescription mesh, int index, bool byId = true)
    {
        UVRectTiling[] mapping = mesh.textureAtlas.uvMapping;
        if (!(mesh.textureAtlas.diffuseTexture is Texture2DArray) || mapping == null || PaintTextures.SliceCount <= 0)
            throw new InvalidOperationException("Block paint texture atlas is unavailable.");
        if (byId && (index < 0 || index >= mapping.Length || string.IsNullOrEmpty(mapping[index].textureName)))
            throw new ArgumentException("Block paint texture ID is not mapped: " + index);
        int slice = byId ? mapping[index].index : index;
        if (slice < 0 || slice >= PaintTextures.SliceCount)
            throw new ArgumentException("Block paint texture slice is out of range: " + slice);

        foreach (Mosaic candidate in GetMosaics(mesh))
        {
            if (slice < candidate.First || slice >= candidate.First + candidate.Count) continue;
            if (!byId && candidate.First != slice)
                throw new ArgumentException("Block paint slice must identify the first slice of a mosaic: " + slice);
            return candidate;
        }
        return new Mosaic { First = slice, Width = 1, Height = 1 };
    }

    /// <summary>Finds non-overlapping multi-tile layouts in the atlas UV mappings.</summary>
    /// <param name="mesh">The mesh whose atlas mappings describe the tiles.</param>
    /// <returns>Mosaics ordered by descending slice count.</returns>
    internal static List<Mosaic> GetMosaics(MeshDescription mesh)
    {
        if (mesh == null || mesh.textureAtlas == null)
            throw new InvalidOperationException("Block paint texture atlas is unavailable.");
        UVRectTiling[] mapping = mesh.textureAtlas.uvMapping;
        if (mapping == null)
            throw new InvalidOperationException("Block paint UV mappings are unavailable.");
        var candidates = new List<Mosaic>();
        foreach (UVRectTiling uv in mapping)
        {
            if (string.IsNullOrEmpty(uv.textureName)) continue;
            int width = Mathf.RoundToInt(uv.uv.width), height = Mathf.RoundToInt(uv.uv.height);
            if (width < 1 || height < 1 || Math.Abs(uv.uv.width - width) > 0.001f ||
                Math.Abs(uv.uv.height - height) > 0.001f || (long)width * height > PaintTextures.SliceCount ||
                uv.index < 0 || uv.index + (long)width * height > PaintTextures.SliceCount) continue;
            if (width * height > 1)
                candidates.Add(new Mosaic { First = uv.index, Width = width, Height = height });
        }
        candidates.Sort((a, b) => b.Count.CompareTo(a.Count));
        var occupied = new bool[PaintTextures.SliceCount];
        var mosaics = new List<Mosaic>();
        foreach (Mosaic candidate in candidates)
        {
            bool overlap = false;
            for (int i = 0; i < candidate.Count; i++) overlap |= occupied[candidate.First + i];
            if (overlap) continue;
            for (int i = 0; i < candidate.Count; i++) occupied[candidate.First + i] = true;
            mosaics.Add(candidate);
        }
        return mosaics;
    }

    // ####################################################################
    // Release and reload configured sources for a mosaic
    // ####################################################################

    /// <summary>Releases configured bundles and reloads the mosaic unless unload-only.</summary>
    /// <param name="id">A block paint texture ID within the mosaic.</param>
    /// <param name="unloadOnly">Whether to stop after releasing the bundles.</param>
    private static void ReloadSources(int id, bool unloadOnly)
    {
        MeshDescription mesh = GetReadyMesh();
        Mosaic mosaic = GetMosaic(mesh, id);
        var configs = new List<TextureConfig>();
        var bundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (TextureConfig config in PaintTextures.ConfiguredTextures)
        {
            if (config.tiling.index >= mosaic.First + mosaic.Count ||
                config.tiling.index + config.Length <= mosaic.First) continue;
            configs.Add(config);
            foreach (TextureAssetUrl source in new[] { config.Albedo, config.Normal, config.Specular })
                if (source != null && source.Path.IsBundle && !string.IsNullOrEmpty(source.Path.BundlePath))
                    bundles.Add(source.Path.BundlePath);
        }
        bool hasMosaic = PaintMosaicOverrides.AddBundles(mosaic, bundles);
        if (configs.Count == 0 && !hasMosaic)
            throw new InvalidOperationException("No custom block paint texture source is configured for ID " + id + ".");
        ReleaseBundles(bundles);
        if (unloadOnly)
        {
            Log.Out("[OcbCustomTextures] Replace the released bundles, then run ct load texture {0}.", id);
            return;
        }
        TextureAssetUrl.ClearDiskCache();
        RunMosaicTransaction(mesh.textureAtlas, new[] { mosaic }, () =>
        {
            PaintNormalSmoothing.Plan smoothing = null;
            try
            {
                smoothing = ReloadMosaic(mesh, mosaic, configs);
                PaintMosaicOverrides.ApplyMosaic(mesh, mosaic);
                if (smoothing != null && PaintNormalPipeline.Mode == PaintNormalPipeline.SmoothingMode.Immediate)
                    PaintNormalSmoothing.RunImmediate(smoothing, mesh);
                PaintTexturePreviews.Refresh(mosaic.First, mosaic.Count);
                if (smoothing != null && PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Immediate)
                {
                    PaintNormalSmoothing.StartDeferred(smoothing, mesh);
                    smoothing = null;
                }
            }
            finally { smoothing?.Dispose(); }
        });
        Log.Out("[OcbCustomTextures] Reloaded block paint texture ID {0} ({1} slices).", id, mosaic.Count);
    }

    private static Texture2DArray[] GetMosaicBanks(Texture2DArray array, Mosaic mosaic, int channel)
    {
        int bankSize = PaintTextures.BankSize;
        if (array == null || mosaic == null || mosaic.First < 0 || mosaic.Width < 1 || mosaic.Height < 1 ||
            (long)mosaic.First + (long)mosaic.Width * mosaic.Height > PaintTextures.SliceCount || bankSize <= 0)
            throw new InvalidOperationException("Block paint texture array is not ready for the selected mosaic.");
        Texture2DArray[] banks = PaintTextures.GetChannelBanks(array, channel);
        int first = mosaic.First / bankSize;
        int last = (mosaic.First + mosaic.Count - 1) / bankSize;
        if (banks == null || banks.Length <= last || !ReferenceEquals(banks[0], array) || array.width != array.height)
            throw new InvalidOperationException("Block paint texture banks are not ready for the selected mosaic.");
        for (int i = first; i <= last; i++)
        {
            Texture2DArray bank = banks[i];
            int lastLocal = Math.Min(bankSize - 1, mosaic.First + mosaic.Count - 1 - i * bankSize);
            if (bank == null || bank.depth <= lastLocal || bank.width != array.width || bank.height != array.height ||
                bank.format != array.format || bank.graphicsFormat != array.graphicsFormat ||
                bank.mipmapCount != array.mipmapCount)
                throw new InvalidOperationException("Block paint texture banks have inconsistent dimensions or formats.");
        }
        return banks;
    }

    private static PaintNormalSmoothing.Plan ReloadMosaic(MeshDescription mesh, Mosaic mosaic, List<TextureConfig> configs)
    {
        TextureAtlas atlas = mesh.textureAtlas;
        var albedoBanks = GetMosaicBanks(atlas.diffuseTexture as Texture2DArray, mosaic, 0);
        var normalBanks = GetMosaicBanks(atlas.normalTexture as Texture2DArray, mosaic, 1);
        var specularBanks = GetMosaicBanks(atlas.specularTexture as Texture2DArray, mosaic, 2);
        if (configs.Count == 0) return null;
        PaintNormalPipeline.Source[] normalSources = null;
        if (normalBanks[0].format == TextureFormat.BC5 &&
            (PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Off || PaintNormalRanges.Get(normalBanks[0]) != null) &&
            !PaintMosaicOverrides.HasNormalOverride(mosaic.First))
        {
            normalSources = new PaintNormalPipeline.Source[PaintTextures.SliceCount];
            for (int i = 0; i < normalSources.Length; i++)
                normalSources[i] = new PaintNormalPipeline.Source
                    { Texture = normalBanks[i / PaintTextures.BankSize], Slice = i % PaintTextures.BankSize };
        }
        var copies = new List<TextureCopy>();
        var temporary = new List<Texture>();
        var commands = new CommandBuffer();
        try
        {
            foreach (TextureConfig config in configs)
                for (int i = 0; i < config.Length; i++)
                {
                    int slice = config.tiling.index + i;
                    if (slice < mosaic.First || slice >= mosaic.First + mosaic.Count) continue;
                    AddCopy(copies, temporary, atlas, 0, slice, config.Albedo, i, "assets/defaultdiffuse.png", null);
                    AddCopy(copies, temporary, atlas, 1, slice, config.Normal, i, "assets/defaultnormal.png", normalSources);
                    AddCopy(copies, temporary, atlas, 2, slice, config.Specular, i, "assets/defaultspecular.png", null);
                }
            MarkModified(albedoBanks, mosaic, 0);
            MarkModified(normalBanks, mosaic, 1);
            MarkModified(specularBanks, mosaic, 2);
            PaintNormalSmoothing.Invalidate(mosaic.First, mosaic.Count);
            PaintNormalRanges ranges = PaintNormalRanges.Get(normalBanks[0]);
            if (ranges != null) ranges.RestoreIdentity(normalBanks, mosaic.First, mosaic.Count, PaintTextures.BankSize);
            using (new OcbTextureUtils.ResetQualitySettings())
            {
                foreach (TextureCopy copy in copies)
                {
                    if (copy.QualityMatched)
                        for (int mip = 0; mip < copy.Destination.mipmapCount; mip++)
                            commands.CopyTexture(copy.Source, copy.SourceSlice, mip, copy.Destination, copy.Slice, mip);
                    else OcbTextureUtils.PatchTexture(commands, copy.Destination, copy.Slice, copy.Source, copy.SourceSlice);
                }
                Graphics.ExecuteCommandBuffer(commands);
            }
            if (normalSources == null) return null;
            var owned = new List<Texture>();
            foreach (var source in normalSources)
                if (temporary.Remove(source.Texture)) owned.Add(source.Texture);
            var plan = new PaintNormalSmoothing.Plan(normalSources, normalBanks, normalBanks[0], owned);
            if (plan.Ranges != null)
                for (int i = 0; i < plan.Invalidated.Length; i++)
                    plan.Invalidated[i] = i < mosaic.First || i >= mosaic.First + mosaic.Count;
            return plan;
        }
        finally
        {
            commands.Release();
            foreach (Texture texture in temporary) UnityEngine.Object.Destroy(texture);
        }
    }

    private static void AddCopy(List<TextureCopy> copies, List<Texture> temporary,
        TextureAtlas atlas, int channel, int virtualSlice, TextureAssetUrl source, int index, string fallback,
        PaintNormalPipeline.Source[] normalSources)
    {
        Texture2DArray destination = PaintTextures.GetSlice(atlas, channel, virtualSlice, out int slice);
        Texture texture = source != null
            ? OcbTextureUtils.LoadTextureSource(source, index, channel == 1, out int sourceSlice)
            : OcbTextureUtils.LoadTexture(OcbCustomTextures.CommonBundle, fallback, out sourceSlice);
        if (texture != null && source != null && !source.Path.IsBundle) temporary.Add(texture);
        bool destinationMatched = texture is Texture2D exact &&
            exact.format == destination.format && exact.width == destination.width &&
            exact.height == destination.height && exact.mipmapCount == destination.mipmapCount;
        if (texture is Texture2D standalone && source != null && !source.Path.IsBundle)
        {
            if (channel == 1 && destination.format == TextureFormat.BC5 && !destinationMatched)
            {
                Texture2D resized = OcbTextureUtils.ConvertStandaloneSource(standalone,
                    destination, true);
                temporary.Add(resized);
                texture = PaintNormalBC5.ConvertPatch(resized, 0,
                    destination.width, destination.height, destination.mipmapCount, 0);
                temporary.Add(texture);
                sourceSlice = 0;
            }
            else if (standalone.format != destination.format || standalone.width != destination.width ||
                standalone.height != destination.height || standalone.mipmapCount != destination.mipmapCount)
            {
                texture = OcbTextureUtils.ConvertStandaloneSource(standalone, destination, channel == 1);
                temporary.Add(texture);
                sourceSlice = 0;
            }
            destinationMatched = texture is Texture2D converted &&
                converted.format == destination.format && converted.width == destination.width &&
                converted.height == destination.height && converted.mipmapCount == destination.mipmapCount;
        }
        bool convertNormal = !destinationMatched && channel == 1 && destination.format == TextureFormat.BC5 && texture != null &&
            GraphicsFormatUtility.GetLinearFormat(texture.graphicsFormat) != GraphicsFormatUtility.GetLinearFormat(destination.graphicsFormat);
        OcbTextureUtils.ValidatePatchTextureSource(destination, slice, texture, sourceSlice,
            source != null ? source.Assets[index] : fallback, convertNormal,
            destinationMatched ? 0 : -1);
        if (normalSources != null)
            normalSources[virtualSlice] = new PaintNormalPipeline.Source
                { Texture = texture, Slice = sourceSlice, MipOffset = destinationMatched ? 0 : OcbTextureUtils.GetMipMapOffset() };
        if (convertNormal)
        {
            using (new OcbTextureUtils.ResetQualitySettings())
                texture = PaintNormalBC5.ConvertPatch(texture, sourceSlice, destination.width,
                    destination.height, destination.mipmapCount, OcbTextureUtils.GetMipMapOffset());
            temporary.Add(texture);
            sourceSlice = 0;
            destinationMatched = true;
        }
        copies.Add(new TextureCopy { Destination = destination, Slice = slice, Source = texture,
            SourceSlice = sourceSlice, QualityMatched = destinationMatched });
    }

    // ####################################################################
    // Import tiled PNG images into atlas slices
    // ####################################################################

    /// <summary>Loads a standalone PNG into the atlas mosaic for one texture channel.</summary>
    /// <remarks>
    /// The image must form a grid of square tiles matching the mosaic dimensions.
    /// </remarks>
    /// <param name="id">A block paint texture ID within the mosaic.</param>
    /// <param name="type">The channel to replace: albedo, normal, or specular.</param>
    /// <param name="filename">The path to the standalone PNG file.</param>
    private static void LoadPng(int id, string type, string filename)
    {
        MeshDescription mesh = GetReadyMesh();
        int channel;
        switch (type.ToLowerInvariant())
        {
            case "diffuse": case "albedo": channel = 0; break;
            case "normal": channel = 1; break;
            case "specular": case "moer": channel = 2; break;
            default: throw new ArgumentException("Texture channel must be albedo, normal or specular.");
        }
        string path = Path.GetFullPath(filename);
        if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Texture image must be a PNG file: " + path);
        if (!File.Exists(path)) throw new FileNotFoundException("Texture PNG not found.", path);
        Mosaic mosaic = GetMosaic(mesh, id);
        Texture target = channel == 0 ? mesh.textureAtlas.diffuseTexture : channel == 1
            ? mesh.textureAtlas.normalTexture : mesh.textureAtlas.specularTexture;
        var asset = new TextureAssetUrl(path);
        if (asset.Path.IsBundle) throw new ArgumentException("Texture image must be a standalone PNG file.");
        asset.Assets = new[] { asset.Path.AssetName };
        RunMosaicTransaction(mesh.textureAtlas, new[] { mosaic }, () =>
        {
            ApplyMosaicImage(target as Texture2DArray, mosaic, channel, asset);
            PaintTexturePreviews.Refresh(mosaic.First, mosaic.Count);
        });
        Log.Out("[OcbCustomTextures] Loaded {0} PNG for block paint texture ID {1}.",
            channel == 0 ? "albedo" : type, id);
    }

    // Encode the image into the mosaic's tiles, including slices in additional banks.
    /// <summary>Splits a complete mosaic image into square tiles and writes them to the proper channel banks.</summary>
    internal static void ApplyMosaicImage(Texture2DArray array, Mosaic mosaic, int channel, TextureAssetUrl asset)
    {
        Texture2DArray[] banks = GetMosaicBanks(array, mosaic, channel);
        int bankSize = PaintTextures.BankSize;
        bool bc1 = array.format == TextureFormat.DXT1, bc3 = array.format == TextureFormat.DXT5;
        bool bc5 = channel == 1 && array.format == TextureFormat.BC5;
        if (!bc1 && !bc3 && !bc5 && array.format != TextureFormat.RGBA32 && array.format != TextureFormat.RGB24)
            throw new NotSupportedException("Cannot encode an image for block paint texture format " + array.format + ".");
        if (channel == 1 && (bc1 || array.format == TextureFormat.RGB24))
            throw new NotSupportedException("Block paint normal textures require an alpha channel for the X component.");

        bool linear = !GraphicsFormatUtility.IsSRGBFormat(array.graphicsFormat);
        Texture2D image = null;
        RenderTexture tile = null;
        RenderTexture previous = RenderTexture.active;
        var slices = new List<Texture2D>();
        var normalInputs = new List<Texture2D>();
        PaintNormalRanges normalRanges = bc5 ? PaintNormalRanges.Get(banks[0]) : null;
        try
        {
            if (asset.Path.IsBundle)
            {
                Texture source = OcbTextureUtils.LoadTexture(asset.Path.BundlePath, asset.Assets[0], out int sourceSlice);
                image = source as Texture2D;
                if (image == null || sourceSlice != 0)
                    throw new InvalidOperationException("Block paint mosaic source must be a single Texture2D: " + asset.Assets[0]);
                if (channel == 1 && GraphicsFormatUtility.IsSRGBFormat(image.graphicsFormat))
                    throw new InvalidOperationException("Block paint mosaic normal source must be imported as linear: " + asset.Assets[0]);
            }
            else image = asset.LoadTexture2D(channel == 1);
            if (image.width % mosaic.Width != 0 || image.height % mosaic.Height != 0 ||
                image.width / mosaic.Width != image.height / mosaic.Height)
                throw new ArgumentException(string.Format("Block paint mosaic image must contain a {0}x{1} grid of square tiles.", mosaic.Width, mosaic.Height));
            GraphicsFormat format = linear ? GraphicsFormat.R8G8B8A8_UNorm : GraphicsFormat.R8G8B8A8_SRGB;
            tile = RenderTexture.GetTemporary(array.width, array.height, 0, format);
            using (new OcbTextureUtils.ResetQualitySettings())
            {
                for (int i = 0; i < mosaic.Count; i++)
                {
                    var scale = new Vector2(1f / mosaic.Width, 1f / mosaic.Height);
                    var offset = new Vector2((i % mosaic.Width) * scale.x, (mosaic.Height - 1 - i / mosaic.Width) * scale.y);
                    Graphics.Blit(image, tile, scale, offset);
                    RenderTexture.active = tile;
                    TextureFormat sourceFormat = bc1 || array.format == TextureFormat.RGB24 ? TextureFormat.RGB24 : TextureFormat.RGBA32;
                    var slice = new Texture2D(array.width, array.height, sourceFormat, array.mipmapCount > 1, linear);
                    slices.Add(slice);
                    slice.ReadPixels(new Rect(0, 0, array.width, array.height), 0, 0, false);
                    if (channel == 1)
                    {
                        Color[] pixels = slice.GetPixels();
                        for (int p = 0; p < pixels.Length; p++) pixels[p] = new Color(1f, pixels[p].g, 1f, pixels[p].r);
                        slice.SetPixels(pixels);
                    }
                    slice.Apply(true, false);
                    if (bc1 || bc3) slice.Compress(true);
                    if (slice.mipmapCount < array.mipmapCount || (bc5 ? slice.format != TextureFormat.RGBA32 :
                        slice.format != array.format || slice.graphicsFormat != array.graphicsFormat))
                        throw new NotSupportedException("Image conversion did not produce block paint atlas format " + array.graphicsFormat + ".");
                    slice.Apply(false, bc5 || !array.isReadable);
                    if (bc5 && normalRanges != null)
                    {
                        normalInputs.Add(slice);
                        slices[i] = null;
                    }
                    else if (bc5)
                    {
                        slices[i] = PaintNormalBC5.ConvertSlice(slice, 0, array.width, array.height, array.mipmapCount, 0);
                        UnityEngine.Object.Destroy(slice);
                    }
                }
                MarkModified(banks, mosaic, channel);
                if (channel == 1) PaintNormalSmoothing.Invalidate(mosaic.First, mosaic.Count);
                if (normalRanges != null)
                {
                    var sources = new PaintNormalPipeline.Source[PaintTextures.SliceCount];
                    for (int i = 0; i < mosaic.Count; i++)
                        sources[mosaic.First + i] = new PaintNormalPipeline.Source { Texture = normalInputs[i], Slice = 0 };
                    using (var plan = new PaintNormalSmoothing.Plan(sources, banks, banks[0], new List<Texture>()))
                        PaintNormalRangeProcessor.EncodeImmediate(plan, mosaic);
                }
                else
                {
                    for (int i = 0; i < slices.Count; i++)
                    {
                        int virtualSlice = mosaic.First + i;
                        Texture2DArray bank = banks[virtualSlice / bankSize];
                        for (int mip = 0; mip < bank.mipmapCount; mip++)
                            Graphics.CopyTexture(slices[i], 0, mip, bank, virtualSlice % bankSize, mip);
                    }
                }
            }
        }
        finally
        {
            RenderTexture.active = previous;
            if (tile != null) RenderTexture.ReleaseTemporary(tile);
            if (image != null && !asset.Path.IsBundle) UnityEngine.Object.Destroy(image);
            foreach (Texture2D slice in slices) UnityEngine.Object.Destroy(slice);
            foreach (Texture2D input in normalInputs) UnityEngine.Object.Destroy(input);
        }
    }
}
