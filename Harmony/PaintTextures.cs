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

    // ####################################################################
    // Track block paint atlas state and texture banks
    // ####################################################################

    static readonly Dictionary<int, UVRectTiling> PaintUvMappings
        = new Dictionary<int, UVRectTiling>();
    static TextureAtlasBlocks paintMappingAtlas;

    // Need to count this seperately, as we may add multiple
    // texture tiles for one given block paint texture.
    static int PaintsAdded = 0;

    internal const int MaxBanks = 4;
    static readonly Texture2DArray[][] ExtraBanks =
    {
        new Texture2DArray[MaxBanks], new Texture2DArray[MaxBanks],
        new Texture2DArray[MaxBanks]
    };
    static readonly List<Texture2DArray> RetiredBanks = new List<Texture2DArray>();

    internal static int BankSize { get; private set; }
    internal static int SliceCount => Math.Max(0, builtinPaints + PaintsAdded);
    internal static int BankCount => BankSize > 0
        ? Math.Max(1, (int)(((long)SliceCount + BankSize - 1) / BankSize)) : 1;

    /// <summary>Uses float vertex colors above 2048 slices because compressed color attributes cannot represent every virtual slice.</summary>
    [HarmonyPatch(typeof(GameUtils), "ApplyCompressedVertexAttributes")]
    private static class PreserveSlicePrecision
    {
        private static void Postfix(Span<VertexAttributeDescriptor> attributes)
        {
            if (GameManager.IsDedicatedServer || SliceCount <= 2048) return;
            for (int i = 0; i < attributes.Length; i++)
                if (attributes[i].attribute == VertexAttribute.Color)
                {
                    VertexAttributeDescriptor attribute = attributes[i];
                    attribute.format = VertexAttributeFormat.Float32;
                    attributes[i] = attribute;
                }
        }
    }

    // Collect the allocated texture-array banks for one atlas channel.
    internal static Texture2DArray[] GetChannelBanks(Texture2DArray bankZero, int channel)
    {
        if (channel < 0 || channel >= ExtraBanks.Length)
            throw new ArgumentOutOfRangeException(nameof(channel));
        if (bankZero == null) throw new InvalidOperationException("Block paint texture bank 0 is unavailable.");
        var banks = new Texture2DArray[BankCount];
        banks[0] = bankZero;
        for (int i = 1; i < banks.Length; i++)
        {
            banks[i] = ExtraBanks[channel][i];
            if (banks[i] == null)
                throw new InvalidOperationException("Block paint texture bank " + i + " is unavailable for channel " + channel + ".");
        }
        return banks;
    }

    // Map a virtual paint slice to its channel bank and bank-local slice index.
    internal static Texture2DArray GetSlice(TextureAtlas atlas, int channel, int virtualSlice, out int localSlice)
    {
        if (atlas == null || BankSize <= 0 || virtualSlice < 0 || virtualSlice >= SliceCount)
            throw new ArgumentOutOfRangeException(nameof(virtualSlice), virtualSlice, "Invalid block paint texture slice.");
        Texture texture = channel == 0 ? atlas.diffuseTexture : channel == 1 ? atlas.normalTexture :
            channel == 2 ? atlas.specularTexture : throw new ArgumentOutOfRangeException(nameof(channel));
        if (!(texture is Texture2DArray bankZero) || bankZero == null)
            throw new InvalidOperationException("Block paint texture bank 0 is unavailable.");
        int bank = virtualSlice / BankSize;
        localSlice = virtualSlice % BankSize;
        Texture2DArray selected = bank < BankCount && bank < MaxBanks
            ? bank == 0 ? bankZero : ExtraBanks[channel][bank] : null;
        if (selected == null || localSlice >= selected.depth)
            throw new InvalidOperationException("Block paint texture slice is not allocated: " + virtualSlice);
        return selected;
    }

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
        PaintNormalSmoothing.Cancel();
        Ready = false;
        PaintShader.InvalidateMosaicLookup();
        PaintMosaicOverrides.Reset();
        PaintUvMappings.Clear();
        paintMappingAtlas = null;
        UvMap.Clear();
        PaintsAdded = 0;
        PaintConfigs.Clear();
        PaintNormalPipeline.Mode = PaintNormalPipeline.SmoothingMode.Deferred;
        PaintNormalPipeline.Filter = PaintNormalPipeline.SmoothingFilter.Gaussian;
        PaintNormalTreatment.Parse(root);
        foreach (XElement el in root.Elements())
        {
            if (el.Name == "normal-smoothing")
            {
                string value = (string)el.Attribute("value");
                if (!Enum.TryParse(value, true, out PaintNormalPipeline.SmoothingMode mode) ||
                    !Enum.IsDefined(typeof(PaintNormalPipeline.SmoothingMode), mode))
                    throw new InvalidOperationException("Invalid block paint normal smoothing mode: " + value + ". Use off, immediate, or deferred.");
                string filterValue = (string)el.Attribute("filter");
                if (filterValue != null)
                {
                    if (!Enum.TryParse(filterValue, true, out PaintNormalPipeline.SmoothingFilter filter) ||
                        !Enum.IsDefined(typeof(PaintNormalPipeline.SmoothingFilter), filter))
                        throw new InvalidOperationException("Invalid block paint normal smoothing filter: " + filterValue + ". Use gaussian or bilateral.");
                    PaintNormalPipeline.Filter = filter;
                }
                PaintNormalPipeline.Mode = mode;
                continue;
            }
            if (el.Name != "opaque") continue;
            var props = OcbCustomTextures.GetDynamicProperties(el);
            PaintNormalTreatment.ParseOpaque(el, props);
            if (PaintNormalTreatment.IsTreatmentOnly(el, props)) continue;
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
        if ((long)builtinPaints + PaintsAdded >= (long)BankSize * MaxBanks)
        {
            MissingPaintTexture.ClearRequirement();
            Log.Error("[OcbCustomTextures] No texture atlas capacity remains for the missing-paint fallback; {0} removed custom paint IDs will stay unmapped.",
                missingPaintIds.Count);
            return;
        }

        if (builtinPaints + PaintsAdded >= BankSize)
            PaintShader.RequireBankSupport();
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
        if (UvMap.TryGetValue(tex.ID, out int existing))
            throw new InvalidOperationException(string.Format(
                "Texture name '{0}' is already assigned to UV mapping {1}; grass and block paint IDs must be distinct.",
                tex.ID, existing));
        UvMap.Add(tex.ID, textureID);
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
            BankSize = SystemInfo.maxTextureArraySlices;
            if (BankSize <= 0)
                throw new InvalidOperationException("The graphics device reported an invalid texture array slice limit.");
            if (builtinPaints == -1)
            {
                if (paintAtlas.diffuseTexture is Texture2DArray albedo)
                    builtinPaints = albedo.depth;
                else
                    throw new Exception("Albedo not a texture2Darray!");
            }
            if (builtinPaints > BankSize)
                throw new InvalidOperationException("The vanilla block paint atlas exceeds the device texture array slice limit.");
        }
        // ToDo: Resize UvMapping in once go here!?
        if (BlockTextureData.list.Length < ExtendedPaintIds.PaintIdCapacity)
            Array.Resize(ref BlockTextureData.list, ExtendedPaintIds.PaintIdCapacity);
        var activePaintIds = new HashSet<int>();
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
                if (!isDedicatedServer && (long)builtinPaints + PaintsAdded + cfg.Length > (long)BankSize * MaxBanks)
                    throw new InvalidOperationException(string.Format(
                        "Block paint texture '{0}' needs {1} slices, exceeding the device's four-bank capacity ({2}/{3}).",
                        cfg.ID, cfg.Length, builtinPaints + PaintsAdded, (long)BankSize * MaxBanks));
                if (!isDedicatedServer && (long)builtinPaints + PaintsAdded + cfg.Length > BankSize)
                    PaintShader.RequireBankSupport();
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
        int totalPaints = 0;
        for (int paintId = 1; paintId < BlockTextureData.list.Length; paintId++)
            if (BlockTextureData.list[paintId] != null) totalPaints++;
        if (!isDedicatedServer)
        {
            AddMissingPaints(paintAtlas, activePaintIds);
            PaintNormalTreatment.Resolve(paint);
        }
        PaintIdMappings.Save();
        // Patch textures right away
        // Re-Do when options change
        PaintNormalSmoothing.Plan smoothing = PatchCustomPaints(activePaintIds.Count, totalPaints);
        try
        {
            paintMappingAtlas = paintAtlas;
            Ready = !isDedicatedServer;
            PaintMosaicOverrides.ApplyIfReady();
            PaintShader.ApplyIfReady();
            if (smoothing != null)
            {
                PaintNormalSmoothing.StartDeferred(smoothing, paint);
                smoothing = null;
            }
        }
        finally { smoothing?.Dispose(); }
    }

    /// <summary>Suspends asynchronous normal work and clears world-scoped atlas state before teardown.</summary>
    [HarmonyPatch(typeof(GameManager), "SaveAndCleanupWorld")]
    private static class SaveAndCleanupWorld
    {
        private static void Prefix()
        {
            PaintNormalSmoothing.Cancel();
            Ready = false;
            PaintNormalRanges.Clear();
            PaintMosaicOverrides.Reset();
            PaintNormalTreatment.Reset();
            PaintUvMappings.Clear();
            paintMappingAtlas = null;
            ClearExtraBanks();
            TextureAssetUrl.ClearDiskCache();
            PaintNormalPipeline.ClearKernelCache();
            OcbCustomTextures.ClearTexturePropertyCache();
            OcbTextureUtils.ResetBundleCache();
            BankSize = 0;
            PaintsAdded = 0;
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
            PaintShader.InvalidateMosaicLookup();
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

    private static PaintNormalSmoothing.Plan PatchCustomPaints(int addedPaints, int totalPaints)
    {
        if (GameManager.IsDedicatedServer) return null;
        PaintNormalSmoothing.Cancel();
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
        var normalOwned = new List<Texture>();
        Texture2DArray[] albedoBanks = null, normalBanks = null, specularBanks = null;
        PaintNormalSmoothing.Plan smoothing = null;
        bool installed = false, completed = false;
        try
        {
            albedoBanks = ApplyAlbedoTextures(albedo2Darr, cmds, temporaryTextures);
            using (ResetQualitySettings reset = new ResetQualitySettings())
            {
                bool convertNormals = norm2Darr.format == TextureFormat.DXT5 && PaintNormalBC5.IsAvailable();
                if (PaintNormalTreatment.Configured && (!convertNormals || !PaintNormalBC5.RangeAvailable))
                    throw new InvalidOperationException("Block paint normal treatment requires range-remapped BC5 and an updated converter bundle.");
                if (convertNormals)
                {
                    var sources = LoadNormalSources(norm2Darr, normalOwned);
                    normalBanks = PaintNormalPipeline.Convert(norm2Darr, sources, BankSize);
                    smoothing = new PaintNormalSmoothing.Plan(sources, normalBanks, norm2Darr, normalOwned);
                    if (PaintNormalPipeline.Mode == PaintNormalPipeline.SmoothingMode.Immediate)
                        PaintNormalSmoothing.RunImmediate(smoothing, paint);
                }
                else normalBanks = ApplyNormalTextures(norm2Darr, cmds, temporaryTextures);
                specularBanks = ApplySpecularTexture(spec2Darr, cmds, temporaryTextures);
                Graphics.ExecuteCommandBuffer(cmds);
            }

            long albedoBytes = 0, normalBytes = 0, moerBytes = 0;
            long albedoAddedBytes = 0, normalAddedBytes = 0, moerAddedBytes = 0;
            bool estimated = TryGetTextureArrayUsageBytes(
                albedo2Darr, albedoBanks, out albedoBytes, out albedoAddedBytes) &&
                TryGetTextureArrayUsageBytes(
                    norm2Darr, normalBanks, out normalBytes, out normalAddedBytes) &&
                TryGetTextureArrayUsageBytes(
                    spec2Darr, specularBanks, out moerBytes, out moerAddedBytes);

            RetireExtraBanks(ReplaceExtraBanks(0, albedoBanks));
            RetireExtraBanks(ReplaceExtraBanks(1, normalBanks));
            RetireExtraBanks(ReplaceExtraBanks(2, specularBanks));
            paint.TexDiffuse = atlas.diffuseTexture = albedoBanks[0];
            paint.TexNormal = atlas.normalTexture = normalBanks[0];
            paint.TexSpecular = atlas.specularTexture = specularBanks[0];
            installed = true;
            if (estimated)
            {
                long totalBytes = albedoBytes + normalBytes + moerBytes;
                long totalAddedBytes = albedoAddedBytes + normalAddedBytes + moerAddedBytes;
                Log.Out("[OcbCustomTextures] Added {0} ({2} VRAM) custom paints ({1} total, {3} VRAM)",
                    addedPaints, totalPaints, toReadableSize(totalAddedBytes), toReadableSize(totalBytes));
                #if DEBUG
                Log.Out("[OcbCustomTextures]   albedo {0}/{1} (format: {2})",
                    toReadableSize(albedoAddedBytes), toReadableSize(albedoBytes),
                    albedoBanks[0].format);
                Log.Out("[OcbCustomTextures]   normal {0}/{1} (format: {2})",
                    toReadableSize(normalAddedBytes), toReadableSize(normalBytes),
                    normalBanks[0].format);
                Log.Out("[OcbCustomTextures]   MOER {0}/{1} (format: {2})",
                    toReadableSize(moerAddedBytes), toReadableSize(moerBytes),
                    specularBanks[0].format);
                #endif
            }
            else
                Log.Warning("[OcbCustomTextures] Could not estimate GPU texture storage for custom paints.");

            // Post patch, since our xml config is loaded too late
            OcbCustomTextures.ReleaseTexture(albedo2Darr, albedoBanks[0]);
            #if DEBUG
            Log.Out("[OcbCustomTextures] Set albedo: {0}", paint.TexDiffuse);
            #endif
            if (smoothing == null) OcbCustomTextures.ReleaseTexture(norm2Darr, normalBanks[0]);
            else smoothing.ReleaseOriginal = true;
            #if DEBUG
            Log.Out("[OcbCustomTextures] Set normal: {0}", paint.TexNormal);
            #endif
            OcbCustomTextures.ReleaseTexture(spec2Darr, specularBanks[0]);
            #if DEBUG
            Log.Out("[OcbCustomTextures] Set MOER: {0}", paint.TexSpecular);
            #endif
            paint.ReloadTextureArrays(false);
            if (smoothing != null && PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Deferred &&
                (PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Off || smoothing.Ranges == null))
            {
                smoothing.Dispose();
                smoothing = null;
            }
            completed = true;
            return smoothing;
        }
        finally
        {
            cmds.Release();
            foreach (Texture texture in temporaryTextures)
                UnityEngine.Object.Destroy(texture);
            if (!installed)
            {
                if (smoothing != null) smoothing.Dispose();
                else foreach (Texture texture in normalOwned) UnityEngine.Object.Destroy(texture);
                DestroyBanks(albedo2Darr, albedoBanks);
                DestroyBanks(norm2Darr, normalBanks);
                DestroyBanks(spec2Darr, specularBanks);
            }
            else
            {
                if (!completed) smoothing?.Dispose();
                MissingPaintTexture.Release();
            }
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
        => PatchTextureAtlas(texture, ApplyAlbedoTextures, "albedo", 0);

    static Texture2DArray PatchNormal(Texture2DArray texture)
        => PatchTextureAtlas(texture, ApplyNormalTextures, "normal", 1);

    static Texture2DArray PatchSpecular(Texture2DArray texture)
        => PatchTextureAtlas(texture, ApplySpecularTexture, "specular", 2);

    // ####################################################################
    // ####################################################################

    static void DestroyBank(Texture2DArray bank)
    {
        if (bank == null) return;
        PaintNormalRanges.Release(bank);
        UnityEngine.Object.Destroy(bank);
    }

    static void DestroyBanks(Texture2DArray original, Texture2DArray[] banks)
    {
        if (banks == null) return;
        foreach (Texture2DArray bank in banks)
            if (bank != null && bank != original) DestroyBank(bank);
    }

    static Texture2DArray[] ReplaceExtraBanks(int channel, Texture2DArray[] banks)
    {
        var previous = (Texture2DArray[])ExtraBanks[channel].Clone();
        for (int i = 1; i < MaxBanks; i++)
            ExtraBanks[channel][i] = i < banks.Length ? banks[i] : null;
        return previous;
    }

    static void RetireExtraBanks(Texture2DArray[] banks)
    {
        for (int i = 1; i < banks.Length; i++)
            if (banks[i] != null) RetiredBanks.Add(banks[i]);
    }

    internal static void ReleaseRetiredBanks(MeshDescription mesh)
    {
        if (mesh?.textureAtlas == null || mesh.textureAtlas.diffuseTexture != mesh.TexDiffuse ||
            mesh.textureAtlas.normalTexture != mesh.TexNormal || mesh.textureAtlas.specularTexture != mesh.TexSpecular)
            return;
        foreach (Texture2DArray bank in RetiredBanks) DestroyBank(bank);
        RetiredBanks.Clear();
    }

    static void ClearExtraBanks()
    {
        for (int channel = 0; channel < ExtraBanks.Length; channel++)
            for (int i = 1; i < MaxBanks; i++)
            {
                DestroyBank(ExtraBanks[channel][i]);
                ExtraBanks[channel][i] = null;
            }
        foreach (Texture2DArray bank in RetiredBanks) DestroyBank(bank);
        RetiredBanks.Clear();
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

    static bool TryGetTextureArrayUsageBytes(Texture2DArray original,
        Texture2DArray[] banks, out long totalBytes, out long addedBytes)
    {
        totalBytes = 0;
        addedBytes = 0;
        if (!TryGetTextureArrayStorageBytes(original, out long originalBytes)) return false;
        foreach (Texture2DArray bank in banks)
        {
            if (!TryGetTextureArrayStorageBytes(bank, out long bankBytes)) return false;
            totalBytes += bankBytes;
        }
        addedBytes = Math.Max(0L, totalBytes - originalBytes);
        return true;
    }

    static string toReadableSize(long bytes)
    {
        const double KiB = 1024.0;
        const double MiB = KiB * 1024;
        const double GiB = MiB * 1024;
        if (bytes >= 500 * MiB) return string.Format("{0:F1} GB", bytes / GiB);
        if (bytes >= 500 * KiB) return string.Format("{0:F1} MB", bytes / MiB);
        return string.Format("{0:F1} KB", bytes / KiB);
    }

    static Texture2DArray PatchTextureAtlas(Texture2DArray texture,
        Func<Texture2DArray, CommandBuffer, List<Texture>, Texture2DArray[]> apply,
        string channel, int channelIndex)
    {
        if (!Ready || GameManager.IsDedicatedServer) return texture;
        if (channelIndex != 1 && PaintConfigs.Count == 0 && !MissingPaintTexture.IsRequired && !PaintMosaicOverrides.HasOverrides)
            return texture;
        if (!texture.name.StartsWith("ta_opaque")) return texture;
        using (ResetQualitySettings reset = new ResetQualitySettings())
        {
            var cmds = new CommandBuffer();
            var temporaryTextures = new List<Texture>();
            var normalOwned = new List<Texture>();
            Texture2DArray[] banks = null, previous = null;
            PaintNormalSmoothing.Plan smoothing = null;
            bool installed = false;
            try
            {
                if (channelIndex == 1) PaintNormalSmoothing.Cancel();
                bool convertNormals = channelIndex == 1 && texture.format == TextureFormat.DXT5 && PaintNormalBC5.IsAvailable();
                if (channelIndex == 1 && PaintNormalTreatment.Configured && (!convertNormals || !PaintNormalBC5.RangeAvailable))
                    throw new InvalidOperationException("Block paint normal treatment requires range-remapped BC5 and an updated converter bundle.");
                if (convertNormals)
                {
                    var sources = LoadNormalSources(texture, normalOwned);
                    banks = PaintNormalPipeline.Convert(texture, sources, BankSize);
                    smoothing = new PaintNormalSmoothing.Plan(sources, banks, texture, normalOwned);
                    if (PaintNormalPipeline.Mode == PaintNormalPipeline.SmoothingMode.Immediate)
                        PaintNormalSmoothing.RunImmediate(smoothing, MeshDescription.meshes[MeshDescription.MESH_OPAQUE]);
                }
                else banks = apply(texture, cmds, temporaryTextures);
                Graphics.ExecuteCommandBuffer(cmds);
                bool estimated = TryGetTextureArrayUsageBytes(
                    texture, banks, out long totalBytes, out long addedBytes);
                previous = ReplaceExtraBanks(channelIndex, banks);
                PaintMosaicOverrides.ApplyChannel(banks[0], channel);
                if (smoothing == null) OcbCustomTextures.ReleaseTexture(texture, banks[0]);
                else smoothing.ReleaseOriginal = true;
                RetireExtraBanks(previous);
                installed = true;
                if (!estimated)
                    Log.Warning("[OcbCustomTextures] Could not estimate GPU texture storage for custom block paint {0} atlas.",
                        channel);
                else
                {
                    if (addedBytes > 0)
                        Log.Out("[OcbCustomTextures] Custom block paint {0} atlas adds an estimated {1} of GPU texture storage.",
                            channel, toReadableSize(addedBytes));
                    Log.Out("[OcbCustomTextures] Block paint {0} texture arrays use an estimated {1} of GPU texture storage in total.",
                        channel, toReadableSize(totalBytes));
                }
                Log.Out("[OcbCustomTextures] Patched: {0} ({1} banks)", banks[0], banks.Length);
                if (smoothing != null)
                {
                    if (PaintNormalPipeline.Mode == PaintNormalPipeline.SmoothingMode.Deferred ||
                        PaintNormalPipeline.Mode == PaintNormalPipeline.SmoothingMode.Off && smoothing.Ranges != null)
                        PaintNormalSmoothing.StartDeferred(smoothing, MeshDescription.meshes[MeshDescription.MESH_OPAQUE]);
                    else smoothing.Dispose();
                    smoothing = null;
                }
                return banks[0];
            }
            finally
            {
                cmds.Release();
                foreach (Texture temporaryTexture in temporaryTextures)
                    UnityEngine.Object.Destroy(temporaryTexture);
                if (smoothing != null) smoothing.Dispose();
                else if (!installed) foreach (Texture owned in normalOwned) UnityEngine.Object.Destroy(owned);
                if (!installed)
                {
                    if (previous != null) ReplaceExtraBanks(channelIndex, previous);
                    DestroyBanks(texture, banks);
                }
                else if (channel == "albedo")
                    MissingPaintTexture.Release();
            }
        }
    }

    // ####################################################################
    // ####################################################################

    static Texture2DArray[] ApplyAlbedoTextures(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures)
        => ApplyTextures(texture, cmds, temporaryTextures, x => x.Albedo,
            "assets/defaultdiffuse.png", true, false);

    static Texture2DArray[] ApplyNormalTextures(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures)
        => ApplyTextures(texture, cmds, temporaryTextures, x => x.Normal,
            "assets/defaultnormal.png", false, true);

    static PaintNormalPipeline.Source[] LoadNormalSources(Texture2DArray original, List<Texture> owned)
    {
        if (BankSize <= 0 || original.depth != builtinPaints || SliceCount > (long)BankSize * MaxBanks)
            throw new InvalidOperationException("Block paint normal array depth or device bank capacity is invalid.");
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var sources = new PaintNormalPipeline.Source[SliceCount];
        for (int i = 0; i < original.depth; i++)
            sources[i] = new PaintNormalPipeline.Source { Texture = original, Slice = i };
        int offset = GetMipMapOffset();
        foreach (TextureConfig config in PaintConfigs.Values)
            for (int i = 0; i < config.Length; i++)
                SetNormalSource(sources, owned, original, config.tiling.index + i, config.Normal, i, offset);
        if (MissingPaintTexture.IsRequired)
            SetNormalSource(sources, owned, original, builtinPaints + PaintsAdded - 1, null, 0, offset);
        timer.Stop();
        Log.Out("[OcbCustomTextures] Loaded block paint normal sources: {0} slices, {1} ms.", sources.Length, timer.ElapsedMilliseconds);
        return sources;
    }

    static void SetNormalSource(PaintNormalPipeline.Source[] sources, List<Texture> owned,
        Texture2DArray original, int slice, TextureAssetUrl source, int index, int mipOffset)
    {
        Texture texture = source != null ? OcbTextureUtils.LoadTextureSource(source, index, true, out int sourceSlice)
            : LoadTexture(OcbCustomTextures.CommonBundle, "assets/defaultnormal.png", out sourceSlice);
        if (texture != null && source != null && !source.Path.IsBundle) owned.Add(texture);
        if (slice < 0 || slice >= sources.Length || texture == null)
            throw new InvalidOperationException("Missing or invalid block paint normal source for slice " + slice + ".");
        if (source != null && !source.Path.IsBundle &&
            (mipOffset >= texture.mipmapCount || texture.mipmapCount - mipOffset < original.mipmapCount ||
             Math.Max(1, texture.width >> mipOffset) != original.width ||
             Math.Max(1, texture.height >> mipOffset) != original.height))
        {
            texture = OcbTextureUtils.ConvertStandaloneSource(texture, original, true, true);
            owned.Add(texture);
            sourceSlice = 0;
            mipOffset = 0;
        }
        sources[slice] = new PaintNormalPipeline.Source { Texture = texture, Slice = sourceSlice, MipOffset = mipOffset };
    }

    static Texture2DArray[] ApplySpecularTexture(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures)
        => ApplyTextures(texture, cmds, temporaryTextures, x => x.Specular,
            "assets/defaultspecular.png", false, false);

    // ####################################################################
    // ####################################################################

    static Texture2DArray[] ApplyTextures(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures,
        Func<TextureConfig, TextureAssetUrl> lookup, string fallback,
        bool albedo, bool linear)
    {
        if (PaintConfigs.Count == 0 && !MissingPaintTexture.IsRequired)
            return new[] { texture };
        if (BankSize <= 0 || texture.depth != builtinPaints || SliceCount > (long)BankSize * MaxBanks)
            throw new InvalidOperationException("Block paint texture array depth or device bank capacity is invalid.");
        var banks = new Texture2DArray[BankCount];
        try
        {
            banks[0] = ResizeTextureArray(cmds, texture, Math.Min(SliceCount, BankSize), true, true);
            for (int bank = 1; bank < banks.Length; bank++)
            {
                int depth = Math.Min(BankSize, SliceCount - bank * BankSize);
                var array = new Texture2DArray(texture.width, texture.height, depth,
                    texture.graphicsFormat, TextureCreationFlags.MipChain, texture.mipmapCount);
                banks[bank] = array;
                array.name = "extended_" + texture.name + "_bank" + bank;
                array.filterMode = banks[0].filterMode;
                array.wrapModeU = banks[0].wrapModeU;
                array.wrapModeV = banks[0].wrapModeV;
                array.wrapModeW = banks[0].wrapModeW;
                array.anisoLevel = banks[0].anisoLevel;
                array.mipMapBias = banks[0].mipMapBias;
                if (!texture.isReadable) array.Apply(false, true);
            }
            foreach (TextureConfig cfg in PaintConfigs.Values)
                for (int i = 0; i < cfg.Length; i++)
                    PatchTextures(cmds, banks, temporaryTextures, lookup(cfg),
                        cfg.tiling, i, fallback, linear, linear);
            if (MissingPaintTexture.IsRequired)
            {
                int slice = builtinPaints + PaintsAdded - 1;
                if (albedo)
                    PatchMissingAlbedo(cmds, banks[slice / BankSize], slice % BankSize, temporaryTextures);
                else
                    PatchTextures(cmds, banks, temporaryTextures, null,
                        new UVRectTiling { index = slice }, 0, fallback, linear, linear);
            }
            return banks;
        }
        catch
        {
            DestroyBanks(texture, banks);
            throw;
        }
    }

    // ####################################################################
    // ####################################################################

    static void PatchMissingAlbedo(CommandBuffer cmds, Texture2DArray destination,
        int slice, List<Texture> temporaryTextures)
    {
        Texture2D source = MissingPaintTexture.GetTexture();
        int offset = GetMipMapOffset();
        if (offset < 0)
            throw new InvalidOperationException("Invalid block paint texture quality mip offset.");
        if (offset >= source.mipmapCount || source.mipmapCount - offset < destination.mipmapCount ||
            source.format != destination.format ||
            Math.Max(1, source.width >> offset) != destination.width ||
            Math.Max(1, source.height >> offset) != destination.height)
        {
            source = OcbTextureUtils.ConvertStandaloneSource(source, destination, false);
            temporaryTextures.Add(source);
            offset = 0;
        }
        ValidatePatchTextureSource(destination, slice, source, 0, "generated missing paint", false, offset);
        PatchTexture(cmds, destination, slice, source, 0, offset);
    }

    static void PatchTextures(CommandBuffer cmds, Texture2DArray[] banks,
        List<Texture> temporaryTextures, TextureAssetUrl src,
        UVRectTiling tiling, int i, string fallback, bool linear, bool convertNormal)
    {
        if (src == null && string.IsNullOrEmpty(fallback)) return;
        var tex = src != null ? OcbTextureUtils.LoadTextureSource(src, i, linear, out int srcidx)
            : LoadTexture(OcbCustomTextures.CommonBundle, fallback, out srcidx);
        if (tex != null && src != null && !src.Path.IsBundle)
            temporaryTextures.Add(tex);
        int virtualSlice = tiling.index + i;
        Texture2DArray destination = banks[virtualSlice / BankSize];
        int slice = virtualSlice % BankSize;
        bool destinationMatched = tex is Texture2D exact &&
            exact.format == destination.format && exact.width == destination.width &&
            exact.height == destination.height && exact.mipmapCount == destination.mipmapCount;
        if (tex != null && src != null && !src.Path.IsBundle)
        {
            if (convertNormal && !destinationMatched && destination.format == TextureFormat.BC5)
            {
                Texture sourceForConversion = tex;
                if (tex is Texture2D standaloneNormal)
                {
                    Texture2D resized = OcbTextureUtils.ConvertStandaloneSource(standaloneNormal,
                        destination, true);
                    temporaryTextures.Add(resized);
                    sourceForConversion = resized;
                }
                Texture2D converted = PaintNormalBC5.ConvertPatch(sourceForConversion, 0,
                    destination.width, destination.height, destination.mipmapCount, 0);
                temporaryTextures.Add(converted);
                tex = converted;
                srcidx = 0;
                destinationMatched = true;
            }
            else if (tex is Texture2D standalone &&
                (standalone.format != destination.format || standalone.width != destination.width ||
                 standalone.height != destination.height || standalone.mipmapCount != destination.mipmapCount))
            {
                Texture2D converted = OcbTextureUtils.ConvertStandaloneSource(tex, destination, linear);
                temporaryTextures.Add(converted);
                tex = converted;
                srcidx = 0;
                destinationMatched = true;
            }
        }
        if (convertNormal && !destinationMatched && destination.format == TextureFormat.BC5 && tex != null)
        {
            int mipOffset = OcbTextureUtils.GetMipMapOffset();
            if (tex.width == destination.width && tex.height == destination.height)
                mipOffset = 0;
            OcbTextureUtils.ValidatePatchTextureSource(destination, slice, tex, srcidx,
                src != null ? src.Assets[i] : fallback, true, mipOffset);
            Texture2D converted = PaintNormalBC5.ConvertPatch(tex, srcidx,
                destination.width, destination.height, destination.mipmapCount, mipOffset);
            temporaryTextures.Add(converted);
            tex = converted;
            srcidx = 0;
            destinationMatched = true;
        }
        ValidatePatchTextureSource(destination, slice, tex, srcidx,
            src != null ? src.Assets[i] : fallback, false, destinationMatched ? 0 : -1);
        PatchTexture(cmds, destination, slice, tex, srcidx, destinationMatched ? 0 : -1);
    }

    // ####################################################################
    // ####################################################################

}
