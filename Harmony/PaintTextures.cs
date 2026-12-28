using HarmonyLib;
using System;
using System.Collections;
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
    internal static bool InitializationPending { get; private set; }
    internal static bool InitializationRunning => runningGeneration == paintGeneration;

    // ####################################################################
    // Track block paint atlas state and texture banks
    // ####################################################################

    static readonly Dictionary<int, UVRectTiling> PaintUvMappings
        = new Dictionary<int, UVRectTiling>();
    static readonly Dictionary<string, int> PaintTextureUvMappings
        = new Dictionary<string, int>();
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
    static Texture2DArray lastAlbedoBank, lastNormalBank, lastSpecularBank;
    static string lastPaintConfig, pendingPaintConfig, lastShaderConfiguration;
    static int lastSliceCount, lastBankSize;
    static MeshDescription pendingPaintMesh;
    // A new config or world starts a new generation. Unity never disposes a
    // stopped coroutine, so an abandoned pass can't clear its own state.
    static int paintGeneration;
    // Set while a pass yields across frames, so no second pass starts meanwhile
    static int runningGeneration = -1;
    // Frees what the running pass holds, called by world cleanup if it is abandoned
    static Action releaseRunningPass;
    static int pendingAddedPaints, pendingTotalPaints;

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
        InitializationPending = true;
        Ready = false;
        pendingPaintMesh = null;
        paintGeneration++;
        string config = root.ToString(SaveOptions.DisableFormatting);
        MeshDescription[] meshes = MeshDescription.meshes;
        bool reuseAtlas = meshes != null &&
            IsRetainedPaintAtlas(meshes[MeshDescription.MESH_OPAQUE]?.textureAtlas as TextureAtlasBlocks);
        if (reuseAtlas && !string.Equals(lastPaintConfig, config, StringComparison.Ordinal))
            throw new InvalidOperationException("Block paint configuration changed while reloading an already-patched atlas; restart the game to apply changes.");

        PaintShader.InvalidateMosaicLookup();
        if (!reuseAtlas)
        {
            CustomTexturesReload.RestoreOriginalSlices();
            CustomTexturesReload.ClearModifiedBanks();
            PaintNormalRanges.Clear();
            ClearExtraBanks();
            lastAlbedoBank = lastNormalBank = lastSpecularBank = null;
            lastPaintConfig = null;
            lastSliceCount = lastBankSize = 0;
            PaintUvMappings.Clear();
            PaintTextureUvMappings.Clear();
            missingPaintTextureID = -1;
            paintMappingAtlas = null;
            UvMap.Clear();
            GrassTextures.ResetMappings();
        }
        pendingPaintConfig = config;
        PaintsAdded = 0;
        PaintConfigs.Clear();
        PaintNormalPipeline.Mode = PaintNormalPipeline.SmoothingMode.Gpu;
        PaintNormalPipeline.Filter = PaintNormalPipeline.SmoothingFilter.Gaussian;
        PaintNormalPipeline.Strength = PaintNormalPipeline.DefaultStrength;
        PaintNormalPipeline.Radius = 0;
        PaintSourceCheck.Trace = false;
        PaintSourceCheck.Unusable.Clear();
        PaintNormalTreatment.Parse(root);
        var numericPaintIds = new Dictionary<long, string>();
        foreach (XElement el in root.Elements())
        {
            if (el.Name == "normal-smoothing")
            {
                string value = (string)el.Attribute("value");
                if (string.Equals(value, "deferred", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(value, "immediate", StringComparison.OrdinalIgnoreCase))
                {
                    Log.Warning("[OcbCustomTextures] Block paint normal smoothing mode {0} was replaced, using gpu.", value);
                    value = "gpu";
                }
                if (!Enum.TryParse(value, true, out PaintNormalPipeline.SmoothingMode mode) ||
                    !Enum.IsDefined(typeof(PaintNormalPipeline.SmoothingMode), mode))
                    throw new InvalidOperationException("Invalid block paint normal smoothing mode: " + value + ". Use gpu, cpu, or off.");
                string filterValue = (string)el.Attribute("filter");
                if (filterValue != null)
                {
                    if (!Enum.TryParse(filterValue, true, out PaintNormalPipeline.SmoothingFilter filter) ||
                        !Enum.IsDefined(typeof(PaintNormalPipeline.SmoothingFilter), filter))
                        throw new InvalidOperationException("Invalid block paint normal smoothing filter: " + filterValue + ". Use gaussian or bilateral.");
                    PaintNormalPipeline.Filter = filter;
                }
                string strengthValue = (string)el.Attribute("strength");
                if (strengthValue != null)
                {
                    if (!float.TryParse(strengthValue, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out float strength) ||
                        !(strength >= 0f && strength <= 1f))
                        throw new InvalidOperationException("Invalid block paint normal smoothing strength: " + strengthValue + ". Use a number from 0 to 1.");
                    PaintNormalPipeline.Strength = strength;
                }
                string radiusValue = (string)el.Attribute("radius");
                if (radiusValue != null)
                {
                    if (!int.TryParse(radiusValue, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out int radius) ||
                        radius < 1 || radius > PaintNormalPipeline.MaxRadius)
                        throw new InvalidOperationException("Invalid block paint normal smoothing radius: " + radiusValue +
                            ". Use a whole number from 1 to " + PaintNormalPipeline.MaxRadius + ".");
                    PaintNormalPipeline.Radius = radius;
                }
                PaintNormalPipeline.Mode = mode;
                continue;
            }
            if (el.Name == "trace-textures")
            {
                string value = (string)el.Attribute("value");
                if (!bool.TryParse(value, out PaintSourceCheck.Trace))
                    throw new InvalidOperationException("Invalid block paint trace-textures value: " + value + ". Use true or false.");
                continue;
            }
            if (el.Name != "opaque") continue;
            var props = OcbCustomTextures.GetDynamicProperties(el);
            string id = (string)el.Attribute("id");
            bool numeric = long.TryParse(id, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long numericId);
            if (numeric)
            {
                if (numericPaintIds.TryGetValue(numericId, out string previousId) &&
                    !string.Equals(previousId, id, StringComparison.Ordinal))
                    throw new InvalidOperationException(string.Format(
                        "Block paint ID '{0}' is assigned to multiple textures.", id));
                numericPaintIds[numericId] = id;
            }
            PaintNormalTreatment.ParseOpaque(el, props);
            if (PaintNormalTreatment.IsTreatmentOnly(el, props)) continue;
            var texture = new TextureConfig(el, props);
            if (!texture.IsOverride) ValidatePaintMosaic(texture);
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

    // Game textures have a fixed number of tiles. Returns what is wrong, or null.
    static string SetOverrideTiles(TextureConfig cfg, UVRectTiling texture)
    {
        if (string.IsNullOrEmpty(texture.textureName)) return "this ID is not used by the game.";
        var original = new TextureConfig(texture);
        bool known = original.TryGetMosaicSize(out int columns, out int rows);
        bool single = Array.Exists(new[] { cfg.Albedo, cfg.Normal, cfg.MOER }, source => source != null && source.Assets.Length == 1);
        try { cfg.SetTiles(known ? new Vector2Int(columns, rows) : Vector2Int.zero); }
        catch (InvalidOperationException ex) { return ex.Message; }
        if (!known) return null;
        if (cfg.HasSize && (Math.Abs(cfg.tiling.uv.width - columns) > 0.001f || Math.Abs(cfg.tiling.uv.height - rows) > 0.001f))
        {
            string size = string.Format("it has {0}x{1} tiles, not {2}x{3}.", columns, rows, cfg.tiling.uv.width, cfg.tiling.uv.height);
            // Lists only depend on the number of tiles
            if (single) return size;
            Log.Warning("[OcbCustomTextures] Wrong size for block paint texture '{0}': {1}", cfg.ID, size);
        }
        if (cfg.Length > columns * rows)
            return string.Format("it has {0}x{1} tiles, but {2} are given.", columns, rows, cfg.Length);
        if (cfg.Length < columns * rows)
            Log.Warning("[OcbCustomTextures] Only replacing {0} of {1}x{2} tiles of block paint texture '{3}'.",
                cfg.Length, columns, rows, cfg.ID);
        return null;
    }

    static int GetFreePaintID()
    {
        int limit = Math.Min(BlockTextureData.list.Length,
            ExtendedPaintIds.PaintIdCapacity);
        for (var i = 1; i < limit; i++)
            if (BlockTextureData.list[i] == null && !PaintIdMappings.IsReserved(i))
                return i;
        throw new Exception("No more free Paint IDs");
    }

    static int missingPaintTextureID = -1;

    static ushort GetMissingPaintTextureID(TextureAtlasBlocks atlas)
    {
        int textureID;
        if (missingPaintTextureID >= 0 &&
            PaintUvMappings.TryGetValue(missingPaintTextureID, out UVRectTiling previous))
        {
            textureID = missingPaintTextureID;
            if (textureID >= atlas.uvMapping.Length)
                throw new InvalidOperationException("The retained missing-paint UV mapping is unavailable.");
            UVRectTiling current = atlas.uvMapping[textureID];
            if (!current.Equals(default(UVRectTiling)) && !current.Equals(previous))
                throw new InvalidOperationException("The retained missing-paint UV mapping is occupied: " + textureID);
        }
        else
        {
            if (atlas.uvMapping.Length > ushort.MaxValue)
                throw new Exception("No free UV mapping ID for missing paints");
            textureID = atlas.uvMapping.Length;
            Array.Resize(ref atlas.uvMapping, textureID + 1);
            missingPaintTextureID = textureID;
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

        MissingPaintTexture.Require();
        ushort textureID = GetMissingPaintTextureID(atlas);
        PaintsAdded++;
        foreach (int paintId in missingPaintIds)
            AddMissingPaint(paintId, textureID);
        Log.Warning("[OcbCustomTextures] Reserved {0} removed custom paint IDs with a missing-paint fallback.",
            missingPaintIds.Count);
    }

    static void AddMissingPaint(int paintId, ushort textureID)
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

    /// <summary>
    /// Registers custom paint IDs that were reserved after the paints were
    /// initialized, since the game expects every used ID to have an entry.
    /// </summary>
    public static void AddLateMissingPaints()
    {
        // Earlier reservations are handled by `AddMissingPaints`
        if (GameManager.IsDedicatedServer || BlockTextureData.list == null ||
            (!Ready && pendingPaintMesh == null)) return;
        // The atlas can't grow anymore. Without a fallback slice from loading the
        // world, texture 0 lets blocks show their unpainted texture for now.
        ushort textureID = MissingPaintTexture.IsRequired && missingPaintTextureID > 0
            ? (ushort)missingPaintTextureID : (ushort)0;
        int added = 0;
        int limit = Math.Min(BlockTextureData.list.Length, ExtendedPaintIds.PaintIdCapacity);
        for (int paintId = 1; paintId < limit; paintId++)
        {
            if (BlockTextureData.list[paintId] != null ||
                !PaintIdMappings.IsCustomPaintName(PaintIdMappings.GetNameForId(paintId))) continue;
            AddMissingPaint(paintId, textureID);
            added++;
        }
        if (added > 0)
            Log.Warning("[OcbCustomTextures] Reserved {0} custom paint IDs for paints that are not installed.", added);
    }

    private static void PrepareRetainedPaintMappings(TextureAtlasBlocks atlas)
    {
        if (atlas.uvMapping == null)
            throw new InvalidOperationException("Block paint texture atlas has no UV mapping.");
        int length = atlas.uvMapping.Length;
        foreach (int index in PaintUvMappings.Keys)
        {
            if (index < 0 || index > ushort.MaxValue)
                throw new InvalidOperationException("Invalid retained block paint UV mapping: " + index);
            length = Math.Max(length, index + 1);
        }
        if (length != atlas.uvMapping.Length)
            Array.Resize(ref atlas.uvMapping, length);
        foreach (var mapping in PaintUvMappings)
        {
            UVRectTiling current = atlas.uvMapping[mapping.Key];
            if (!current.Equals(default(UVRectTiling)) && !current.Equals(mapping.Value))
                throw new InvalidOperationException(string.Format(
                    "Cannot reuse block paint UV mapping {0} ('{1}'): the slot is occupied by '{2}'.",
                    mapping.Key, mapping.Value.textureName, current.textureName));
        }
    }

    private static ushort PatchAtlasBlocks(MeshDescription mesh, TextureConfig tex)
    {
        if (mesh == null) throw new Exception("MESH MISSING");
        var atlas = mesh.textureAtlas as TextureAtlasBlocks;
        if (atlas == null) throw new Exception("INVALID ATLAS TYPE");
        if (UvMap.TryGetValue(tex.ID, out int existing))
        {
            if (PaintTextureUvMappings.TryGetValue(tex.ID, out int known) &&
                known == existing && PaintUvMappings.ContainsKey(existing) &&
                existing >= 0 && existing < atlas.uvMapping.Length && existing <= ushort.MaxValue)
            {
                atlas.uvMapping[existing] = tex.tiling;
                PaintUvMappings[existing] = tex.tiling;
                return (ushort)existing;
            }
            throw new InvalidOperationException(string.Format(
                "Texture name '{0}' is already assigned to UV mapping {1}; grass and block paint IDs must be distinct.",
                tex.ID, existing));
        }
        if (PaintTextureUvMappings.ContainsKey(tex.ID))
            throw new InvalidOperationException("Block paint texture '" + tex.ID + "' has no matching UV mapping.");
        if (atlas.uvMapping.Length > ushort.MaxValue)
            throw new Exception("INVALID ATLAS SIZE");
        ushort textureID = (ushort)atlas.uvMapping.Length;
        UvMap.Add(tex.ID, textureID);
        PaintTextureUvMappings.Add(tex.ID, textureID);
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
        PrepareRetainedPaintMappings(atlas);
        if (BlockTextureData.list.Length < ExtendedPaintIds.PaintIdCapacity)
            Array.Resize(ref BlockTextureData.list, ExtendedPaintIds.PaintIdCapacity);
        var activePaintIds = new HashSet<int>();
        foreach (TextureConfig cfg in new List<TextureConfig>(PaintConfigs.Values))
        {
            if (long.TryParse(cfg.ID, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long idx))
            {
                bool exists = (ulong)idx < (ulong)atlas.uvMapping.Length;
                // overwrite existing texture with new patch
                if (exists) cfg.tiling.index = atlas.uvMapping[(int)idx].index;
                string problem = SetOverrideTiles(cfg, exists ? atlas.uvMapping[(int)idx] : default(UVRectTiling));
                if (problem != null)
                {
                    PaintConfigs.Remove(cfg.ID);
                    if (!isDedicatedServer)
                        Log.Error("[OcbCustomTextures] Can't replace block paint texture '{0}': {1}", cfg.ID, problem);
                }
                // ToDo: allow to overwrite any other data?
                // Can already be done with xml patching!
            }
            else
            {
                if (!isDedicatedServer && (long)builtinPaints + PaintsAdded + cfg.Length > (long)BankSize * MaxBanks)
                    throw new InvalidOperationException(string.Format(
                        "Block paint texture '{0}' needs {1} slices, exceeding the device's four-bank capacity ({2}/{3}).",
                        cfg.ID, cfg.Length, builtinPaints + PaintsAdded, (long)BankSize * MaxBanks));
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
        pendingPaintMesh = paint;
        pendingAddedPaints = activePaintIds.Count;
        pendingTotalPaints = totalPaints;
        if (isDedicatedServer) CompletePendingInitialization();
    }

    internal static void CompletePendingInitialization()
    {
        IEnumerator work = CompletePendingInitialization(null);
        try { while (work.MoveNext()) { } }
        finally { (work as IDisposable)?.Dispose(); }
    }

    public static IEnumerator CompletePendingInitialization(Action<int, int> progress)
    {
        MeshDescription paint = pendingPaintMesh;
        // The running pass completes the initialization
        if (paint == null || InitializationRunning) yield break;
        bool isDedicatedServer = GameManager.IsDedicatedServer;
        int generation = paintGeneration;
        runningGeneration = generation;
        try
        {
            if (!isDedicatedServer && BankCount > 1) PaintShader.RequireBankSupport();
            var result = new PaintPatchResult();
            IEnumerator patch = PatchCustomPaints(pendingAddedPaints, pendingTotalPaints, result, progress);
            try { while (patch.MoveNext()) yield return patch.Current; }
            finally { (patch as IDisposable)?.Dispose(); }
        }
        finally { if (runningGeneration == generation) runningGeneration = -1; }
        // The world was closed in the meantime
        if (pendingPaintMesh != paint || paintGeneration != generation) yield break;
        try
        {
            paintMappingAtlas = (TextureAtlasBlocks)paint.textureAtlas;
            Ready = !isDedicatedServer;
            PaintShader.ApplyIfReady();
        }
        catch
        {
            Ready = false;
            throw;
        }
        lastPaintConfig = pendingPaintConfig;
        lastShaderConfiguration = isDedicatedServer ? null : PaintShader.TextureConfiguration;
        lastSliceCount = SliceCount;
        lastBankSize = BankSize;
        pendingPaintMesh = null;
        InitializationPending = false;
    }

    private static void FinishConfigLoad(bool allowPreviousConfiguration)
    {
        // A running pass is not done yet, but will complete it
        if (!InitializationPending || InitializationRunning) return;
        if (allowPreviousConfiguration && PaintShader.HasWorldConfiguration)
        {
            CompletePendingInitialization();
            if (!InitializationPending) return;
        }
        throw new InvalidOperationException("[OcbCustomTextures] Block paint initialization did not complete; check the painting and world-global configuration errors above.");
    }

    private static IEnumerator FinishConfigLoad(IEnumerator original, bool allowPreviousConfiguration)
    {
        try
        {
            while (original.MoveNext()) yield return original.Current;
        }
        finally { (original as IDisposable)?.Dispose(); }
        // Loading is only complete once a running pass is
        while (InitializationRunning) yield return null;
        if (InitializationPending)
        {
            WorldStaticData.LoadAllXmlsCoComplete = false;
            FinishConfigLoad(allowPreviousConfiguration);
            WorldStaticData.LoadAllXmlsCoComplete = true;
        }
    }

    /// <summary>Finishes deferred paint initialization after the world's XML-loading coroutine has completed.</summary>
    [HarmonyPatch(typeof(WorldStaticData), "LoadAllXmlsCo")]
    private static class LoadAllXmlsCo
    {
        private static void Postfix(ref IEnumerator __result, string[] _onlyXmls)
        {
            bool partial = _onlyXmls != null && !Array.Exists(_onlyXmls,
                name => string.Equals(name, "worldglobal", StringComparison.OrdinalIgnoreCase));
            __result = FinishConfigLoad(__result, partial);
        }
    }

    /// <summary>Completes pending atlas setup when a world XML reset reloads the relevant definitions.</summary>
    [HarmonyPatch(typeof(WorldStaticData), "Reset")]
    private static class ResetXml
    {
        private static void Postfix(string _xmlNameContaining)
        {
            bool partial = !string.IsNullOrEmpty(_xmlNameContaining) &&
                "worldglobal".IndexOf(_xmlNameContaining, StringComparison.OrdinalIgnoreCase) < 0;
            FinishConfigLoad(partial);
        }
    }

    /// <summary>Waits for received client configuration XML before resolving paint IDs and applying atlas changes.</summary>
    [HarmonyPatch(typeof(WorldStaticData), "handleReceivedConfigs")]
    private static class HandleReceivedConfigs
    {
        private static void Postfix(ref IEnumerator __result)
            => __result = FinishReceivedConfigs(__result);

        private static IEnumerator FinishReceivedConfigs(IEnumerator original)
        {
            try
            {
                while (original.MoveNext()) yield return original.Current;
            }
            finally { (original as IDisposable)?.Dispose(); }
            if (SingletonMonoBehaviour<ConnectionManager>.Instance.IsConnected)
                FinishConfigLoad(false);
        }
    }

    /// <summary>Completes deferred paint setup once the game confirms every networked configuration has loaded.</summary>
    [HarmonyPatch(typeof(WorldStaticData), "AllConfigsReceivedAndLoaded")]
    private static class AllConfigsReceivedAndLoaded
    {
        private static void Postfix(bool __result)
        {
            if (__result && InitializationPending) FinishConfigLoad(false);
        }
    }

    /// <summary>Restores modified slices and clears world-scoped atlas state before teardown.</summary>
    [HarmonyPatch(typeof(GameManager), "SaveAndCleanupWorld")]
    private static class SaveAndCleanupWorld
    {
        private static void Prefix()
        {
            CustomTexturesReload.RestoreOriginalSlices();
            Ready = false;
            pendingPaintMesh = null;
            InitializationPending = false;
            paintGeneration++;
            releaseRunningPass?.Invoke();
            releaseRunningPass = null;
            PaintNormalTreatment.Reset();
            PaintNormalPipeline.ClearKernelCache();
            PaintNormalRanges.Clear(lastNormalBank);
            OcbCustomTextures.ClearTexturePropertyCache();
            OcbTextureUtils.ResetBundleCache();
            BankSize = 0;
            PaintsAdded = 0;
        }
    }

    /// <summary>Releases temporary atlas backups and normal-range resources when the application exits.</summary>
    [HarmonyPatch(typeof(GameManager), "OnApplicationQuit")]
    private static class OnApplicationQuit
    {
        private static void Postfix(bool __result)
        {
            if (!__result) return;
            CustomTexturesReload.RestoreOriginalSlices();
            CustomTexturesReload.ClearModifiedBanks();
            PaintNormalRanges.Clear();
        }
    }

    /// <summary>Restores temporarily patched opaque-atlas slices before vanilla unloads their texture arrays.</summary>
    [HarmonyPatch(typeof(MeshDescription), "UnloadTextureArrays")]
    private static class UnloadTextureArrays
    {
        private static void Prefix(int _index)
        {
            if (_index != MeshDescription.MESH_OPAQUE) return;
            CustomTexturesReload.RestoreOriginalSlices();
            CustomTexturesReload.ClearModifiedBanks();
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

    private static bool IsRetainedPaintAtlas(TextureAtlasBlocks atlas)
    {
        return atlas != null && lastAlbedoBank != null && lastNormalBank != null &&
            lastSpecularBank != null &&
            ReferenceEquals(atlas.diffuseTexture, lastAlbedoBank) &&
            ReferenceEquals(atlas.normalTexture, lastNormalBank) &&
            ReferenceEquals(atlas.specularTexture, lastSpecularBank);
    }

    public sealed class PaintPatchResult
    {
        public bool Installed;
    }

    public static IEnumerator PatchCustomPaints(int addedPaints, int totalPaints,
        PaintPatchResult result, Action<int, int> progress, bool forceRebuild = false)
    {
        if (GameManager.IsDedicatedServer) yield break;
        int generation = paintGeneration;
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
        if (!forceRebuild && IsRetainedPaintAtlas(atlas))
        {
            if (lastSliceCount != SliceCount || lastBankSize != BankSize ||
                !string.Equals(lastShaderConfiguration, PaintShader.TextureConfiguration, StringComparison.Ordinal) ||
                CustomTexturesReload.HasModifiedBanks(atlas))
            {
                IEnumerator rebuild = RebuildRetainedPaints(paint, atlas, addedPaints, totalPaints, result, progress);
                try { while (rebuild.MoveNext()) yield return rebuild.Current; }
                finally { (rebuild as IDisposable)?.Dispose(); }
                yield break;
            }
            for (int bank = 1; bank < BankCount; bank++)
                for (int channel = 0; channel < ExtraBanks.Length; channel++)
                    if (ExtraBanks[channel][bank] == null)
                        throw new InvalidOperationException("A retained block paint texture bank is missing during prefab-editor reload.");
            yield break;
        }
        var cmds = new CommandBuffer();
        var temporaryTextures = new List<Texture>();
        var normalOwned = new List<Texture>();
        Texture2DArray[] albedoBanks = null, normalBanks = null, specularBanks = null;
        PaintNormalSmoothing.Plan smoothing = null;
        FullTextureQuality sourceMips = null;
        bool released = false;
        void Release()
        {
            if (released) return;
            released = true;
            cmds.Release();
            foreach (Texture texture in temporaryTextures)
                UnityEngine.Object.Destroy(texture);
            if (!result.Installed)
            {
                if (smoothing != null) smoothing.Dispose();
                else foreach (Texture texture in normalOwned) UnityEngine.Object.Destroy(texture);
                DestroyBanks(albedo2Darr, albedoBanks);
                DestroyBanks(norm2Darr, normalBanks);
                DestroyBanks(spec2Darr, specularBanks);
            }
            else MissingPaintTexture.Release();
            sourceMips?.Dispose();
        }
        Action release = Release;
        releaseRunningPass = release;
        try
        {
            bool convertNormals = norm2Darr.format == TextureFormat.DXT5 && PaintNormalBC5.IsAvailable();
            PaintSourceCheck.Run(PaintConfigs.Values, new[] { temporaryTextures,
                convertNormals ? normalOwned : temporaryTextures, temporaryTextures }, albedo2Darr, norm2Darr, spec2Darr);
            PaintSourceCheck.Report(PaintConfigs.Values, albedo2Darr, norm2Darr, spec2Darr);
            sourceMips = LoadSourceMips(PaintConfigs.Values, MissingPaintTexture.IsRequired,
                albedo2Darr, norm2Darr, spec2Darr);
            albedoBanks = ApplyAlbedoTextures(albedo2Darr, cmds, temporaryTextures);
            using (ResetQualitySettings reset = new ResetQualitySettings())
            {
                if (PaintNormalTreatment.Configured && (!convertNormals || !PaintNormalBC5.RangeAvailable))
                    throw new InvalidOperationException("Block paint normal treatment requires range-remapped BC5 and an updated converter bundle.");
                if (convertNormals)
                {
                    var sources = LoadNormalSources(norm2Darr, normalOwned);
                    normalBanks = PaintNormalPipeline.Convert(norm2Darr, sources, BankSize,
                        PaintNormalBC5.RangeAvailable ? PaintNormalRangeProcessor.GetOverwritten(paint, sources) : null);
                    smoothing = new PaintNormalSmoothing.Plan(sources, normalBanks, norm2Darr, normalOwned);
                }
                else normalBanks = ApplyNormalTextures(norm2Darr, cmds, temporaryTextures);
            }
            if (smoothing != null &&
                (PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Off || smoothing.Ranges != null))
            {
                IEnumerator work = PaintNormalSmoothing.Run(smoothing, paint, progress);
                try
                {
                    while (true)
                    {
                        bool moved;
                        using (new ResetQualitySettings()) moved = work.MoveNext();
                        if (!moved) break;
                        yield return work.Current;
                        // The world was closed in the meantime, e.g. by a lost connection
                        if (pendingPaintMesh != paint || paintGeneration != generation) yield break;
                    }
                }
                finally { (work as IDisposable)?.Dispose(); }
            }
            // The converted sources are not needed once the banks are complete.
            smoothing?.Dispose();
            using (new ResetQualitySettings())
            {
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
            result.Installed = true;
            if (estimated)
            {
                long totalBytes = albedoBytes + normalBytes + moerBytes;
                long totalAddedBytes = albedoAddedBytes + normalAddedBytes + moerAddedBytes;
                Log.Out("[OcbCustomTextures] Added {0} ({2} VRAM) custom paints ({1} total, {3} VRAM)",
                    addedPaints, totalPaints, toReadableSize(totalAddedBytes), toReadableSize(totalBytes));
                #if DEBUG
                Log.Out("[OcbCustomTextures] albedo {0}/{1} (format: {2})",
                    toReadableSize(albedoAddedBytes), toReadableSize(albedoBytes),
                    albedoBanks[0].format);
                Log.Out("[OcbCustomTextures] normal {0}/{1} (format: {2})",
                    toReadableSize(normalAddedBytes), toReadableSize(normalBytes),
                    normalBanks[0].format);
                Log.Out("[OcbCustomTextures] MOER {0}/{1} (format: {2})",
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
            OcbCustomTextures.ReleaseTexture(norm2Darr, normalBanks[0]);
            #if DEBUG
            Log.Out("[OcbCustomTextures] Set normal: {0}", paint.TexNormal);
            #endif
            OcbCustomTextures.ReleaseTexture(spec2Darr, specularBanks[0]);
            #if DEBUG
            Log.Out("[OcbCustomTextures] Set MOER: {0}", paint.TexSpecular);
            #endif
            paint.ReloadTextureArrays(false);
            lastAlbedoBank = albedoBanks[0];
            lastNormalBank = normalBanks[0];
            lastSpecularBank = specularBanks[0];
        }
        finally
        {
            if (releaseRunningPass == release) releaseRunningPass = null;
            Release();
        }
    }

    public static IEnumerator RebuildRetainedPaints(MeshDescription paint,
        TextureAtlasBlocks atlas, int addedPaints, int totalPaints, PaintPatchResult result, Action<int, int> progress)
    {
        if (WorldStaticData.meshDescCol == null || !ReferenceEquals(paint.TexDiffuse, atlas.diffuseTexture) ||
            !ReferenceEquals(paint.TexNormal, atlas.normalTexture) || !ReferenceEquals(paint.TexSpecular, atlas.specularTexture))
            throw new InvalidOperationException("Cannot rebuild inconsistent retained block paint texture banks.");
        CustomTexturesReload.RestoreOriginalSlices();
        Texture[] previous = { paint.TexDiffuse, paint.TexNormal, paint.TexSpecular };
        Texture[] sources = new Texture[3];
        bool[] loaded = new bool[3];
        try
        {
            int quality = GetMipMapOffset();
            for (int channel = 0; channel < sources.Length; channel++)
            {
                ThreadManager.RunCoroutineSync(paint.loadSingleArray(quality, false, (MeshDescription.ETextureType)channel));
                loaded[channel] = true;
                sources[channel] = channel == 0 ? paint.TexDiffuse : channel == 1 ? paint.TexNormal : paint.TexSpecular;
                if (!(sources[channel] is Texture2DArray))
                    throw new InvalidOperationException("Could not reload an original block paint texture array.");
            }
            atlas.diffuseTexture = sources[0];
            atlas.normalTexture = sources[1];
            atlas.specularTexture = sources[2];
            Log.Out("[OcbCustomTextures] Rebuilding retained block paint texture banks for the new world.");
            IEnumerator patch = PatchCustomPaints(addedPaints, totalPaints, result, progress, true);
            try { while (patch.MoveNext()) yield return patch.Current; }
            finally { (patch as IDisposable)?.Dispose(); }
        }
        finally
        {
            if (!result.Installed)
            {
                paint.TexDiffuse = atlas.diffuseTexture = previous[0];
                paint.TexNormal = atlas.normalTexture = previous[1];
                paint.TexSpecular = atlas.specularTexture = previous[2];
                for (int i = 0; i < sources.Length; i++)
                    if (loaded[i]) OcbCustomTextures.ReleaseTexture(sources[i], null);
            }
            else
            {
                for (int i = 0; i < previous.Length; i++)
                    OcbCustomTextures.ReleaseTexture(previous[i], null);
                CustomTexturesReload.ClearModifiedBanks();
            }
        }
    }

    [HarmonyPatch(typeof(MeshDescriptionCollection), "LoadTextureArrays")]
    public static class TextureReloadCompletion
    {
        public static void Postfix(bool _isReload, ref IEnumerator __result)
        {
            if (_isReload && Ready && !GameManager.IsDedicatedServer)
                __result = ReportCompletion(__result);
        }

        public static IEnumerator ReportCompletion(IEnumerator original)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            try { while (original.MoveNext()) yield return original.Current; }
            finally { (original as IDisposable)?.Dispose(); }
            timer.Stop();
            Log.Out("[OcbCustomTextures] Texture reload finished in {0:F2} seconds overall.", timer.Elapsed.TotalSeconds);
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
        => PatchTextureAtlas(texture, ApplySpecularTexture, "moer", 2);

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
        if (!texture.name.StartsWith("ta_opaque")) return texture;
        if (channelIndex != 1 && PaintConfigs.Count == 0 && !MissingPaintTexture.IsRequired)
        {
            RememberPaintBank(channelIndex, texture);
            return texture;
        }
        using (ResetQualitySettings reset = new ResetQualitySettings())
        {
            var cmds = new CommandBuffer();
            var temporaryTextures = new List<Texture>();
            var normalOwned = new List<Texture>();
            Texture2DArray[] banks = null, previous = null;
            PaintNormalSmoothing.Plan smoothing = null;
            FullTextureQuality sourceMips = null;
            bool installed = false;
            try
            {
                var atlas = new Texture2DArray[ExtraBanks.Length];
                atlas[channelIndex] = texture;
                bool convertNormals = channelIndex == 1 && texture.format == TextureFormat.DXT5 && PaintNormalBC5.IsAvailable();
                List<Texture> created = convertNormals ? normalOwned : temporaryTextures;
                PaintSourceCheck.Run(PaintConfigs.Values, new[] { created, created, created }, atlas);
                sourceMips = LoadSourceMips(PaintConfigs.Values, MissingPaintTexture.IsRequired, atlas);
                if (channelIndex == 1 && PaintNormalTreatment.Configured && (!convertNormals || !PaintNormalBC5.RangeAvailable))
                    throw new InvalidOperationException("Block paint normal treatment requires range-remapped BC5 and an updated converter bundle.");
                if (convertNormals)
                {
                    var sources = LoadNormalSources(texture, normalOwned);
                    banks = PaintNormalPipeline.Convert(texture, sources, BankSize, PaintNormalBC5.RangeAvailable
                        ? PaintNormalRangeProcessor.GetOverwritten(MeshDescription.meshes[MeshDescription.MESH_OPAQUE], sources)
                        : null);
                    smoothing = new PaintNormalSmoothing.Plan(sources, banks, texture, normalOwned);
                    if (PaintNormalPipeline.Mode != PaintNormalPipeline.SmoothingMode.Off || smoothing.Ranges != null)
                        PaintNormalSmoothing.RunNow(smoothing, MeshDescription.meshes[MeshDescription.MESH_OPAQUE]);
                }
                else banks = apply(texture, cmds, temporaryTextures);
                Graphics.ExecuteCommandBuffer(cmds);
                bool estimated = TryGetTextureArrayUsageBytes(
                    texture, banks, out long totalBytes, out long addedBytes);
                previous = ReplaceExtraBanks(channelIndex, banks);
                OcbCustomTextures.ReleaseTexture(texture, banks[0]);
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
                RememberPaintBank(channelIndex, banks[0]);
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
                sourceMips?.Dispose();
            }
        }
    }

    private static void RememberPaintBank(int channel, Texture2DArray bank)
    {
        if (channel == 0) lastAlbedoBank = bank;
        else if (channel == 1) lastNormalBank = bank;
        else lastSpecularBank = bank;
    }

    // ####################################################################
    // ####################################################################

    static readonly string[] FallbackTextures = {
        "assets/defaultdiffuse.png", "assets/defaultnormal.png", "assets/defaultspecular.png" };

    // Loads the mips we copy from bundle textures, if the texture quality keeps
    // any of them off the GPU: always at Eighth, as the atlas stops at Quarter,
    // and for textures that already have the reduced size. Returns null if there
    // is nothing to do. `atlas` has one texture per channel, or null to skip it.
    public static FullTextureQuality LoadSourceMips(IEnumerable<TextureConfig> configs,
        bool fallbacks, params Texture[] atlas)
    {
        // Nothing is limited at full quality
        if (QualitySettings.globalTextureMipmapLimit <= 0) return null;
        var required = new RequiredMips();
        void Add(Texture texture, Texture destination, TextureAssetUrl source = null)
        {
            if (texture == null) return;
            int columns = 1, rows = 1;
            if (source != null) PaintSourceCheck.GetGrid(source, texture, out columns, out rows);
            required.Add(texture, OcbTextureUtils.GetMipMapOffset(texture.width / columns, texture.height / rows, destination));
        }
        for (int channel = 0; channel < atlas.Length; channel++)
        {
            if (atlas[channel] == null) continue;
            bool fallback = fallbacks;
            foreach (TextureConfig config in configs)
            {
                TextureAssetUrl source = PaintSourceCheck.GetSource(config, channel);
                if (source == null || PaintSourceCheck.IsUnusable(config, channel)) fallback |= !config.IsOverride;
                else if (source.Path.IsBundle)
                    for (int i = 0; i < source.Assets.Length; i++)
                        Add(OcbTextureUtils.LoadTextureSource(source, i, channel == 1, out int _), atlas[channel], source);
            }
            if (fallback)
                Add(LoadTexture(OcbCustomTextures.CommonBundle, FallbackTextures[channel], out int _), atlas[channel]);
        }
        return required.Load();
    }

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
        {
            bool unusable = PaintSourceCheck.IsUnusable(config, 1);
            // Overridden game paints then keep their original texture
            if ((unusable || config.Normal == null) && config.IsOverride) continue;
            for (int i = 0; i < config.Length; i++)
                SetNormalSource(sources, owned, original, config.tiling.index + i,
                    unusable ? null : config.Normal, i, offset);
        }
        if (MissingPaintTexture.IsRequired)
            SetNormalSource(sources, owned, original, builtinPaints + PaintsAdded - 1, null, 0, offset);
        timer.Stop();
        Log.Out("[OcbCustomTextures] Loaded block paint normal sources: {0} slices, {1} ms.", sources.Length, timer.ElapsedMilliseconds);
        return sources;
    }

    static void SetNormalSource(PaintNormalPipeline.Source[] sources, List<Texture> owned,
        Texture2DArray original, int slice, TextureAssetUrl source, int index, int mipOffset)
    {
        Texture texture = source != null ? OcbTextureUtils.LoadTile(source, index, true, original, owned, out int sourceSlice)
            : LoadTexture(OcbCustomTextures.CommonBundle, "assets/defaultnormal.png", out sourceSlice);
        if (slice < 0 || slice >= sources.Length || texture == null)
            throw new InvalidOperationException("Missing or invalid block paint normal source for slice " + slice + ".");
        if (source != null && !source.Path.IsBundle &&
            (mipOffset >= texture.mipmapCount || texture.mipmapCount - mipOffset < original.mipmapCount ||
             Math.Max(1, texture.width >> mipOffset) != original.width ||
             Math.Max(1, texture.height >> mipOffset) != original.height ||
             // Unity loads PNG files as ARGB32, which shaders may not be able to read
             !SystemInfo.IsFormatSupported(texture.graphicsFormat, UnityEngine.Experimental.Rendering.FormatUsage.Sample)))
        {
            texture = OcbTextureUtils.ConvertStandaloneSource(texture, original, true, true);
            owned.Add(texture);
            sourceSlice = 0;
            mipOffset = 0;
        }
        else if (source == null || source.Path.IsBundle)
            mipOffset = OcbTextureUtils.GetMipMapOffset(texture, original);
        sources[slice] = new PaintNormalPipeline.Source { Texture = texture, Slice = sourceSlice, MipOffset = mipOffset };
    }

    static Texture2DArray[] ApplySpecularTexture(Texture2DArray texture,
        CommandBuffer cmds, List<Texture> temporaryTextures)
        => ApplyTextures(texture, cmds, temporaryTextures, x => x.MOER,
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
                array.Apply(false, true);
            }
            foreach (TextureConfig cfg in PaintConfigs.Values)
            {
                bool unusable = PaintSourceCheck.IsUnusable(cfg, albedo ? 0 : linear ? 1 : 2);
                // Overridden game paints then keep their original texture
                if ((unusable || lookup(cfg) == null) && cfg.IsOverride) continue;
                for (int i = 0; i < cfg.Length; i++)
                {
                    int slice = cfg.tiling.index + i;
                    if (unusable && albedo)
                        PatchMissingAlbedo(cmds, banks[slice / BankSize], slice % BankSize, temporaryTextures);
                    else PatchTextures(cmds, banks, temporaryTextures, unusable ? null : lookup(cfg),
                        cfg.tiling, i, fallback, linear, linear);
                }
            }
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
        int virtualSlice = tiling.index + i;
        Texture2DArray destination = banks[virtualSlice / BankSize];
        var tex = src != null ? OcbTextureUtils.LoadTile(src, i, linear, destination, temporaryTextures, out int srcidx)
            : LoadTexture(OcbCustomTextures.CommonBundle, fallback, out srcidx);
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
            int mipOffset = OcbTextureUtils.GetMipMapOffset(tex, destination);
            OcbTextureUtils.ValidatePatchTextureSource(destination, slice, tex, srcidx,
                src != null ? src.Assets[i] : fallback, true, mipOffset);
            Texture2D converted = PaintNormalBC5.ConvertPatch(tex, srcidx,
                destination.width, destination.height, destination.mipmapCount, mipOffset);
            temporaryTextures.Add(converted);
            tex = converted;
            srcidx = 0;
            destinationMatched = true;
        }
        int offset = destinationMatched ? 0 : tex == null ? -1
            : OcbTextureUtils.GetMipMapOffset(tex, destination);
        ValidatePatchTextureSource(destination, slice, tex, srcidx,
            src != null ? src.Assets[i] : fallback, false, offset);
        PatchTexture(cmds, destination, slice, tex, srcidx, offset);
    }

    // ####################################################################
    // ####################################################################

}
