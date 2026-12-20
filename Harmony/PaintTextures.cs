using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using System.Xml.Linq;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using static OcbTextureUtils;

/// <summary>
/// Parses custom paint definitions and patches their UVs and channel textures
/// into the game atlas. It also manages stable IDs, extra texture banks, and
/// normal-map conversion so content packs can exceed vanilla atlas limits.
/// </summary>
public static class PaintTextures
{

    // ####################################################################
    // ####################################################################

    // Store configs after initial parsing for later use
    // We parse once and use it when texture quality changes
    static readonly Dictionary<string, TextureConfig> PaintConfigs
        = new Dictionary<string, TextureConfig>();

    internal static IEnumerable<TextureConfig> ConfiguredTextures => PaintConfigs.Values;
    internal static bool Ready { get; private set; }
    static readonly Dictionary<int, UVRectTiling> PaintUvMappings
        = new Dictionary<int, UVRectTiling>();
    static TextureAtlasBlocks paintMappingAtlas;

    // Need to count this seperately, as we may add multiple
    // texture tiles for one given block paint texture.
    static int PaintsAdded = 0;

    static int MaxTextureArrayDepth => SystemInfo.maxTextureArraySlices;

    // UvMap to resolve any block texture reference
    // Used to replace texture string ids in xml config
    static Dictionary<string, int> UvMap
        => OcbCustomTextures.UvMap;

    // ####################################################################
    // Parse the block paint/texture configs
    // ####################################################################

    static void ValidatePaintMosaic(TextureConfig texture)
    {
        double width = Math.Round(texture.tiling.uv.width);
        double height = Math.Round(texture.tiling.uv.height);
        if (width >= 1 && height >= 1 &&
            Math.Abs(texture.tiling.uv.width - width) <= 0.001 &&
            Math.Abs(texture.tiling.uv.height - height) <= 0.001 &&
            width * height != texture.Length)
            throw new InvalidOperationException(string.Format(
                "Block paint '{0}' has a {1}x{2} mosaic but supplies {3} tiles.",
                texture.ID, width, height, texture.Length));
    }

    static void ParsePaintConfig(XElement root)
    {
        Ready = false;
        PaintMosaicOverrides.Reset();
        PaintUvMappings.Clear();
        paintMappingAtlas = null;
        UvMap.Clear();
        PaintsAdded = 0;
        PaintConfigs.Clear();
        foreach (XElement el in root.Elements())
        {
            if (el.Name != "opaque") continue;
            var props = OcbCustomTextures.GetDynamicProperties(el);
            var texture = new TextureConfig(el, props);
            if (!long.TryParse(texture.ID, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long _))
                ValidatePaintMosaic(texture);
            PaintConfigs[texture.ID] = texture;
        }
        PaintIdMappings.PrepareForLoad();
    }

    // ####################################################################
    // ####################################################################

    // Hook into xml reader for paintings, but will need to wait
    // until the original coroutine is finished (see hook below)
    /// <summary>Parses and validates custom paint definitions before vanilla allocates block texture IDs and atlas slices.</summary>
    [HarmonyPatch(typeof(BlockTexturesFromXML), "CreateBlockTextures")]
    public class BlockTexturesFromXMLCreateBlockTexturesPrefix
    {
        public static void Prefix(XmlFile _xmlFile)
            => ParsePaintConfig(_xmlFile.XmlDoc.Root);
    }

    // ####################################################################
    // ####################################################################

    static int GetFreePaintID()
    {
        int limit = Math.Min(BlockTextureData.list.Length,
            ExtendedPaintIds.PaintIdCapacity);
        for (var i = 1; i < limit; i++)
            if (BlockTextureData.list[i] == null && !PaintIdMappings.IsReserved(i))
                return i;
        throw new Exception("No more free Paint IDs");
    }

    static TextureAtlasBlocks missingPaintAtlas;
    static ushort missingPaintTextureID;

    static ushort GetMissingPaintTextureID(TextureAtlasBlocks atlas)
    {
        int textureID;
        if (missingPaintAtlas == atlas &&
            missingPaintTextureID < atlas.uvMapping.Length)
            textureID = missingPaintTextureID;
        else
        {
            if (atlas.uvMapping.Length > ushort.MaxValue)
                throw new Exception("No free UV mapping ID for missing paints");
            textureID = atlas.uvMapping.Length;
            Array.Resize(ref atlas.uvMapping, textureID + 1);
            missingPaintAtlas = atlas;
            missingPaintTextureID = (ushort)textureID;
        }

        atlas.uvMapping[textureID] = new UVRectTiling
        {
            uv = new Rect(0f, 0f, 1f, 1f),
            blockW = 1,
            blockH = 1,
            color = Color.white,
            index = builtinPaints + PaintsAdded,
            textureName = "missing_paint"
        };
        PaintUvMappings[textureID] = atlas.uvMapping[textureID];
        return (ushort)textureID;
    }

    static void AddMissingPaints(TextureAtlasBlocks atlas,
        HashSet<int> activePaintIds)
    {
        var missingPaintIds = new List<int>();
        for (int paintId = 1; paintId < ExtendedPaintIds.PaintIdCapacity; paintId++)
        {
            string name = PaintIdMappings.GetNameForId(paintId);
            if (PaintIdMappings.IsCustomPaintName(name) &&
                !activePaintIds.Contains(paintId))
            {
                if (BlockTextureData.list[paintId] != null)
                    throw new InvalidOperationException(string.Format(
                        "Removed custom paint ID {0} collides with an existing paint.", paintId));
                missingPaintIds.Add(paintId);
            }
        }
        if (missingPaintIds.Count == 0)
        {
            MissingPaintTexture.ClearRequirement();
            return;
        }
        if (builtinPaints + PaintsAdded >= MaxTextureArrayDepth)
        {
            MissingPaintTexture.ClearRequirement();
            Log.Error("[OcbCustomTextures] No texture atlas capacity remains for the missing-paint fallback; {0} removed custom paint IDs will stay unmapped.",
                missingPaintIds.Count);
            return;
        }

        MissingPaintTexture.Require();
        ushort textureID = GetMissingPaintTextureID(atlas);
        PaintsAdded++;
        foreach (int paintId in missingPaintIds)
        {
            new BlockTextureData
            {
                Name = "OcbCustomTextures_MissingPaint",
                LocalizedName = "Missing custom paint",
                Group = "OcbCustomTextures",
                Hidden = true,
                PaintCost = 1,
                TextureID = textureID,
                ID = paintId
            }.Init();
        }
        Log.Warning("[OcbCustomTextures] Reserved {0} removed custom paint IDs with a missing-paint fallback.",
            missingPaintIds.Count);
    }

    private static ushort PatchAtlasBlocks(MeshDescription mesh, TextureConfig tex)
    {
        if (mesh == null) throw new Exception("MESH MISSING");
        var atlas = mesh.textureAtlas as TextureAtlasBlocks;
        if (atlas == null) throw new Exception("INVALID ATLAS TYPE");
        if (atlas.uvMapping.Length > ushort.MaxValue)
            throw new Exception("INVALID ATLAS SIZE");
        ushort textureID = (ushort)atlas.uvMapping.Length;
        if (!UvMap.ContainsKey(tex.ID)) UvMap[tex.ID] = textureID;
        else if (UvMap[tex.ID] != textureID) Log.Warning(
                 "[OcbCustomTextures] Overwriting texture key {0}", tex.ID);
        if (atlas.uvMapping.Length < textureID + 1)
            Array.Resize(ref atlas.uvMapping, textureID + 1);
        atlas.uvMapping[textureID] = tex.tiling;
        PaintUvMappings[textureID] = tex.tiling;
        return textureID;
    }

    // ####################################################################
    // ####################################################################

    // Only get this number once, before we applied any patches
    // Later on we can't get this again as we free original array
    static int builtinPaints = -1;

    // Hooked via `BlockTexturesFromXML.CreateBlockTextures`
    static void InitPaintConfig()
    {
        var paint = MeshDescription.meshes[MeshDescription.MESH_OPAQUE];
        if (paint == null) throw new Exception("MESH MISSING");
        var atlas = paint.textureAtlas as TextureAtlasBlocks;
        if (atlas == null) throw new Exception("INVALID ATLAS TYPE");
        var paintAtlas = atlas;
        bool isDedicatedServer = GameManager.IsDedicatedServer;
        if (!isDedicatedServer)
        {
            int limit = MaxTextureArrayDepth;
            if (limit <= 0)
                throw new InvalidOperationException("The graphics device reported an invalid texture array slice limit.");
            if (builtinPaints == -1)
            {
                if (paintAtlas.diffuseTexture is Texture2DArray albedo)
                    builtinPaints = albedo.depth;
                else
                    throw new Exception("Albedo not a texture2Darray!");
            }
            if (builtinPaints > limit)
                throw new InvalidOperationException("The vanilla block paint atlas exceeds the device texture array slice limit.");
        }
        // ToDo: Resize UvMapping in once go here!?
        if (BlockTextureData.list.Length < ExtendedPaintIds.PaintIdCapacity)
            Array.Resize(ref BlockTextureData.list, ExtendedPaintIds.PaintIdCapacity);
        var activePaintIds = new HashSet<int>();
        var excludedConfigs = new List<TextureConfig>();
        foreach (TextureConfig cfg in PaintConfigs.Values)
        {
            if (long.TryParse(cfg.ID, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long idx))
            {
                if ((ulong)idx >= (ulong)atlas.uvMapping.Length)
                    throw new ArgumentOutOfRangeException(nameof(cfg.ID), idx,
                        "Overwrite texture ID is outside the atlas mapping range.");

                // overwrite existing texture with new patch
                cfg.tiling.index = atlas.uvMapping[(int)idx].index;
                // ToDo: allow to overwrite any other data?
                // Can already be done with xml patching!
            }
            else
            {
                if (!isDedicatedServer && (long)builtinPaints + PaintsAdded + cfg.Length > MaxTextureArrayDepth)
                {
                    excludedConfigs.Add(cfg);
                    Log.Error("Block paint texture '{0}' needs {1} slices, but the texture atlas capacity is exhausted ({2}/{3}).",
                        cfg.ID, cfg.Length, builtinPaints + PaintsAdded, MaxTextureArrayDepth);
                    continue;
                }
                if (cfg.SortIndex < byte.MinValue || cfg.SortIndex > byte.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(cfg.SortIndex),
                        cfg.SortIndex, "SortIndex must be between 0 and 255.");
                if (cfg.PaintCost < ushort.MinValue ||
                    cfg.PaintCost > ushort.MaxValue)
                    throw new ArgumentOutOfRangeException(nameof(cfg.PaintCost),
                        cfg.PaintCost, "PaintCost must be between 0 and 65535.");

                // Dedicated servers need paint IDs, but do not render atlas slices.
                cfg.tiling.index = isDedicatedServer ? 0 : builtinPaints + PaintsAdded;
                var data = new BlockTextureData
                {
                    Name = cfg.Name,
                    Group = cfg.Group,
                    Hidden = cfg.Hidden,
                    SortIndex = (byte)cfg.SortIndex,
                    PaintCost = (ushort)cfg.PaintCost,
                    TextureID = PatchAtlasBlocks(paint, cfg),
                    LocalizedName = Localization.Get(cfg.Name),
                    ID = PaintIdMappings.GetOrAllocatePaintId(cfg.ID, GetFreePaintID)
                };
                if (BlockTextureData.list[data.ID] != null)
                    throw new InvalidOperationException(string.Format(
                        "Custom paint '{0}' maps to occupied paint ID {1}.", cfg.ID, data.ID));
                PaintsAdded += cfg.Length;
                // Assign to static BlockTextureData.list
                // BlockTextureData.list[data.ID] = data;
                data.Init(); // does exactly the same
                activePaintIds.Add(data.ID);
            }
        }
        foreach (TextureConfig cfg in excludedConfigs)
            PaintConfigs.Remove(cfg.ID);
        if (!isDedicatedServer)
            AddMissingPaints(paintAtlas, activePaintIds);
        PaintIdMappings.Save();
        // Patch textures right away
        // Re-Do when options change
        PatchCustomPaints();
        paintMappingAtlas = paintAtlas;
        Ready = !isDedicatedServer;
        PaintMosaicOverrides.ApplyIfReady();
        PaintShader.ApplyIfReady();
    }

    /// <summary>Suspends asynchronous normal work and clears world-scoped atlas state before teardown.</summary>
    [HarmonyPatch(typeof(GameManager), "SaveAndCleanupWorld")]
    private static class SaveAndCleanupWorld
    {
        private static void Prefix()
        {
            Ready = false;
            PaintMosaicOverrides.Reset();
            PaintUvMappings.Clear();
            paintMappingAtlas = null;
        }
    }

    /// <summary>Restores custom UV entries after vanilla reloads the block paint atlas, preserving mapped IDs.</summary>
    [HarmonyPatch(typeof(TextureAtlasBlocks), "LoadTextureAtlas")]
    private static class TextureAtlasBlocksLoadTextureAtlas
    {
        private static void Postfix(TextureAtlasBlocks __instance, bool __result)
        {
            if (!__result || !Ready || !ReferenceEquals(__instance, paintMappingAtlas) ||
                PaintUvMappings.Count == 0) return;
            if (__instance.uvMapping == null)
                throw new InvalidOperationException("Block paint texture atlas has no UV mapping after reload.");

            int length = __instance.uvMapping.Length;
            foreach (int index in PaintUvMappings.Keys)
                length = Math.Max(length, index + 1);
            if (length != __instance.uvMapping.Length)
                Array.Resize(ref __instance.uvMapping, length);

            foreach (var mapping in PaintUvMappings)
            {
                UVRectTiling existing = __instance.uvMapping[mapping.Key];
                if (!existing.Equals(default(UVRectTiling)) && !existing.Equals(mapping.Value))
                {
                    Log.Error("[OcbCustomTextures] Cannot restore block paint UV mapping {0} ('{1}'): the slot is occupied by '{2}'.",
                        mapping.Key, mapping.Value.textureName, existing.textureName);
                    continue;
                }
                __instance.uvMapping[mapping.Key] = mapping.Value;
            }
        }
    }

    // ####################################################################
    // ####################################################################

    /// <summary>Hooks the generated XML-loading coroutine so paint initialization runs after vanilla creates its atlas.</summary>
    [HarmonyPatch] static class BlockTexturesFromXMLCreateBlockTexturesHook
    {

        // Select the target dynamically to patch `MoveNext`
        // Coroutine/Enumerator is compiled to a hidden class
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.EnumeratorMoveNext(AccessTools.
                Method(typeof(BlockTexturesFromXML), "CreateBlockTextures"));
        }

        // Main function handling the IL patching
        static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            // Execute our static function to do our thing
            codes.Insert(codes.Count - 1, CodeInstruction.Call(
                typeof(PaintTextures), "InitPaintConfig"));
            // Return new IL codes
            return codes;
        }
    }

    // ####################################################################
    // Patch all block paint textures after everything was loaded.
    // Unfortunately this may mean it needs to be sent "twice"
    // to the GPU, although overhead for it should be minimal.
    // ####################################################################

    private static void PatchCustomPaints()
    {
        if (PaintConfigs.Count == 0 && !MissingPaintTexture.IsRequired) return;
        if (GameManager.IsDedicatedServer) return;
        var paint = MeshDescription.meshes[MeshDescription.MESH_OPAQUE];
        // ToDo: Resize UvMapping in once go here!?
        if (paint == null) throw new Exception("MESH MISSING");
        var atlas = paint.textureAtlas as TextureAtlasBlocks;
        if (atlas == null) throw new Exception("INVALID ATLAS TYPE");
        if (!(atlas.diffuseTexture is Texture2DArray albedo2Darr))
            throw new Exception("Albedo not a texture2Darray!");
        if (!(atlas.normalTexture is Texture2DArray norm2Darr))
            throw new Exception("Normal not a texture2Darray!");
        if (!(atlas.specularTexture is Texture2DArray spec2Darr))
            throw new Exception("Specular not a texture2Darray!");
        var cmds = new CommandBuffer();
        var temporaryTextures = new List<Texture>();
        Texture2DArray albedo2Dcpy = albedo2Darr;
        Texture2DArray norm2Dcpy = norm2Darr;
        Texture2DArray spec2Dcpy = spec2Darr;
        bool installed = false;
        try
        {
            albedo2Dcpy = ApplyAlbedoTextures(albedo2Darr, cmds, temporaryTextures);
            norm2Dcpy = ApplyNormalTextures(norm2Darr, cmds, temporaryTextures);
            spec2Dcpy = ApplySpecularTexture(spec2Darr, cmds, temporaryTextures);
            using (ResetQualitySettings reset = new ResetQualitySettings())
            {
                Graphics.ExecuteCommandBuffer(cmds);
            }

            long albedoAddedBytes = 0;
            long normalAddedBytes = 0;
            long specularAddedBytes = 0;
            bool estimated = TryGetAdditionalTextureArrayBytes(
                albedo2Darr, albedo2Dcpy, out albedoAddedBytes) &&
                TryGetAdditionalTextureArrayBytes(
                    norm2Darr, norm2Dcpy, out normalAddedBytes) &&
                TryGetAdditionalTextureArrayBytes(
                    spec2Darr, spec2Dcpy, out specularAddedBytes);

            paint.TexDiffuse = atlas.diffuseTexture = albedo2Dcpy;
            paint.TexNormal = atlas.normalTexture = norm2Dcpy;
            paint.TexSpecular = atlas.specularTexture = spec2Dcpy;
            installed = true;
            if (estimated)
            {
                long totalAddedBytes = albedoAddedBytes + normalAddedBytes +
                    specularAddedBytes;
                Log.Out("Custom block paint textures add an estimated {0:F2} MiB of GPU texture storage (albedo {1:F2}, normal {2:F2}, specular {3:F2} MiB).",
                    ToMiB(totalAddedBytes), ToMiB(albedoAddedBytes),
                    ToMiB(normalAddedBytes), ToMiB(specularAddedBytes));
            }
            else
                Log.Warning("Could not estimate GPU texture storage for custom block paint textures.");

            // Post patch, since our xml config is loaded too late
            OcbCustomTextures.ReleaseTexture(albedo2Darr, albedo2Dcpy);
            #if DEBUG
            Log.Out("[OcbCustomTextures] Set albedo: {0}", paint.TexDiffuse);
            #endif
            OcbCustomTextures.ReleaseTexture(norm2Darr, norm2Dcpy);
            #if DEBUG
            Log.Out("[OcbCustomTextures] Set normal: {0}", paint.TexNormal);
            #endif
            OcbCustomTextures.ReleaseTexture(spec2Darr, spec2Dcpy);
            #if DEBUG
            Log.Out("[OcbCustomTextures] Set MOER: {0}", paint.TexSpecular);
            #endif
            paint.ReloadTextureArrays(false);
        }
        finally
        {
            cmds.Release();
            foreach (Texture texture in temporaryTextures)
                UnityEngine.Object.Destroy(texture);
            if (!installed)
            {
                DestroyTextureCopy(albedo2Darr, albedo2Dcpy);
                DestroyTextureCopy(norm2Darr, norm2Dcpy);
                DestroyTextureCopy(spec2Darr, spec2Dcpy);
            }
            else
                MissingPaintTexture.Release();
        }
    }

    // ####################################################################
    // Hook directly into `MeshDescription.loadSingleArray` to patch
    // right after the original textures are loaded. Unfortunately
    // this only works for "in-game" changes, as regular game-startup
    // will load these before loading any of the game xml, which are
    // needed to decide first which textures are to be added or not.
    // ####################################################################

    /// <summary>Applies custom channel textures after each atlas array reload, including in-game quality changes.</summary>
    [HarmonyPatch]
    static class MeshDescriptionLoadSingleArray
    {

        // Select the target dynamically to patch `MoveNext`
        // Coroutine/Enumerator is compiled to a hidden class
        static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.EnumeratorMoveNext(AccessTools.
                Method(typeof(MeshDescription), "loadSingleArray"));
        }

        // Main function handling the IL patching
        static IEnumerable<CodeInstruction> Transpiler(
            IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            for (int i = 0; i < codes.Count; i++)
            {
                if (codes[i].opcode != OpCodes.Stfld) continue;
                if (!(codes[i].operand is FieldInfo field)) continue;
                if (field.Name == "TexDiffuse")
                    codes.Insert(i++, CodeInstruction.Call(
                        typeof(PaintTextures), "PatchAlbedo"));
                else if (field.Name == "TexNormal")
                    codes.Insert(i++, CodeInstruction.Call(
                        typeof(PaintTextures), "PatchNormal"));
                else if (field.Name == "TexSpecular")
                    codes.Insert(i++, CodeInstruction.Call(
                        typeof(PaintTextures), "PatchSpecular"));
            }
            return codes;
        }
    }

    // ####################################################################
    // ####################################################################

    static Texture2DArray PatchAlbedo(Texture2DArray texture)
        => PatchTextureAtlas(texture, ApplyAlbedoTextures, "albedo");

    static Texture2DArray PatchNormal(Texture2DArray texture)
        => PatchTextureAtlas(texture, ApplyNormalTextures, "normal");

    static Texture2DArray PatchSpecular(Texture2DArray texture)
        => PatchTextureAtlas(texture, ApplySpecularTexture, "specular");

    // ####################################################################
    // ####################################################################

    static void DestroyTextureCopy(Texture2DArray original,
        Texture2DArray copy)
    {
        if (copy != null && copy != original)
            UnityEngine.Object.Destroy(copy);
    }

    static bool TryGetTextureArrayStorageBytes(Texture2DArray texture,
        out long bytes)
    {
        bytes = 0;
        GraphicsFormat format = texture.graphicsFormat;
        int blockWidth = (int)GraphicsFormatUtility.GetBlockWidth(format);
        int blockHeight = (int)GraphicsFormatUtility.GetBlockHeight(format);
        long blockSize = GraphicsFormatUtility.GetBlockSize(format);
        if (blockWidth < 1 || blockHeight < 1 || blockSize < 1)
            return false;

        int width = texture.width;
        int height = texture.height;
        for (int mip = 0; mip < texture.mipmapCount; mip++)
        {
            long blocksWide = (width + blockWidth - 1) / blockWidth;
            long blocksHigh = (height + blockHeight - 1) / blockHeight;
            bytes += blocksWide * blocksHigh * blockSize * texture.depth;
            width = Math.Max(1, width / 2);
            height = Math.Max(1, height / 2);
        }
        return true;
    }

    static bool TryGetAdditionalTextureArrayBytes(Texture2DArray original,
        Texture2DArray patched, out long bytes)
    {
        bytes = 0;
        if (!TryGetTextureArrayStorageBytes(original, out long originalBytes) ||
            !TryGetTextureArrayStorageBytes(patched, out long patchedBytes))
            return false;
        bytes = Math.Max(0L, patchedBytes - originalBytes);
        return true;
    }

    static double ToMiB(long bytes) => bytes / (1024.0 * 1024.0);

    static Texture2DArray PatchTextureAtlas(Texture2DArray texture,
        Func<Texture2DArray, CommandBuffer, List<Texture>, Texture2DArray> apply,
        string channel)
    {
        if (PaintConfigs.Count == 0 && !MissingPaintTexture.IsRequired && !PaintMosaicOverrides.HasOverrides)
            return texture;
        if (GameManager.IsDedicatedServer) return texture;
        if (!texture.name.StartsWith("ta_opaque")) return texture;
        using (ResetQualitySettings reset = new ResetQualitySettings())
        {
            var cmds = new CommandBuffer();
            var temporaryTextures = new List<Texture>();
            Texture2DArray patched = texture;
            bool installed = false;
            try
            {
                patched = apply(texture, cmds, temporaryTextures);
                bool estimated = TryGetAdditionalTextureArrayBytes(
                    texture, patched, out long addedBytes);
                Graphics.ExecuteCommandBuffer(cmds);
                PaintMosaicOverrides.ApplyChannel(patched, channel);
                OcbCustomTextures.ReleaseTexture(texture, patched);
                installed = true;
                if (!estimated)
                    Log.Warning("Could not estimate GPU texture storage for custom block paint {0} atlas.",
                        channel);
                else if (addedBytes > 0)
                    Log.Out("Custom block paint {0} atlas adds an estimated {1:F2} MiB of GPU texture storage.",
                        channel, ToMiB(addedBytes));
                Log.Out("[OcbCustomTextures] Patched: {0}", patched);
                return patched;
            }
            finally
            {
                cmds.Release();
                foreach (Texture temporaryTexture in temporaryTextures)
                    UnityEngine.Object.Destroy(temporaryTexture);
                if (!installed)
                    DestroyTextureCopy(texture, patched);
                else if (channel == "albedo")
                    MissingPaintTexture.Release();
            }
        }
    }

    // ####################################################################
    // ####################################################################

    static Texture2DArray ApplyAlbedoTextures(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures)
        => ApplyTextures(texture, cmds, temporaryTextures, x => x.Albedo,
            "assets/defaultdiffuse.png", true);

    static Texture2DArray ApplyNormalTextures(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures)
        => ApplyTextures(texture, cmds, temporaryTextures, x => x.Normal,
            "assets/defaultnormal.png", false);

    static Texture2DArray ApplySpecularTexture(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures)
        => ApplyTextures(texture, cmds, temporaryTextures, x => x.Specular,
            "assets/defaultspecular.png", false);

    // ####################################################################
    // ####################################################################

    static Texture2DArray ApplyTextures(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures,
        Func<TextureConfig, TextureAssetUrl> lookup, string fallback,
        bool albedo)
    {
        if (PaintConfigs.Count == 0 && !MissingPaintTexture.IsRequired)
            return texture;
        if (GameManager.IsDedicatedServer) return texture;
        if (!texture.name.StartsWith("ta_opaque")) return texture;
        long requestedDepth = (long)texture.depth + PaintsAdded;
        if (requestedDepth > MaxTextureArrayDepth)
        {
            Log.Error("[OcbCustomTextures] Cannot expand block paint texture atlas from {0} to {1} slices: device limit is {2}.",
                texture.depth, requestedDepth, MaxTextureArrayDepth);
            return texture;
        }
        var copy = ResizeTextureArray(cmds, texture,
            (int)requestedDepth, true, true);
        try
        {
            foreach (TextureConfig cfg in PaintConfigs.Values)
                for (int i = 0; i < cfg.Length; i += 1)
                    PatchTextures(cmds, copy, temporaryTextures, lookup(cfg),
                        cfg.tiling, i, fallback);
            if (MissingPaintTexture.IsRequired)
            {
                int missingPaintSlice = builtinPaints + PaintsAdded - 1;
                if (albedo)
                    PatchTexture(cmds, copy, missingPaintSlice,
                        MissingPaintTexture.GetTexture());
                else
                    PatchTextures(cmds, copy, temporaryTextures, null,
                        new UVRectTiling { index = missingPaintSlice }, 0, fallback);
            }
            return copy;
        }
        catch
        {
            DestroyTextureCopy(texture, copy);
            throw;
        }
    }

    // ####################################################################
    // ####################################################################

    static void PatchTextures(CommandBuffer cmds, Texture2DArray copy,
        List<Texture> temporaryTextures, TextureAssetUrl src,
        UVRectTiling tiling, int i, string fallback)
    {
        if (src == null && string.IsNullOrEmpty(fallback)) return;
        var tex = src != null ? LoadTexture(src.Path.BundlePath, src.Assets[i], out int srcidx)
            : LoadTexture(OcbCustomTextures.CommonBundle, fallback, out srcidx);
        if (tex != null && src != null && !src.Path.IsBundle)
            temporaryTextures.Add(tex);
        ValidatePatchTextureSource(copy, tiling.index + i, tex, srcidx,
            src != null ? src.Assets[i] : fallback);
        PatchTexture(cmds, copy, tiling.index + i, tex, srcidx);
    }

    // ####################################################################
    // ####################################################################

}
