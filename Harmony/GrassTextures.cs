using HarmonyLib;
using System;
using System.Collections.Generic;
using System.Xml.Linq;
using UnityEngine;
using static OcbTextureUtils;

/// <summary>
/// Validates custom grass definitions, preserves their UV mappings, and packs
/// their channel images into the game's grass atlas.
/// </summary>
public static class GrassTextures
{

    internal const int GrassTextureSize = 512;
    internal const int GrassTileStride = 580;
    internal const int GrassTileInset = 34;

    // ####################################################################
    // ####################################################################

    // Holding the parsed configurations
    static readonly List<TextureConfig>
        CustomGrass = new List<TextureConfig>();

    static readonly Dictionary<string, int>
        CustomGrassUvMappings = new Dictionary<string, int>();

    static readonly Dictionary<string, UVRectTiling>
        CustomGrassTilings = new Dictionary<string, UVRectTiling>();

    static TextureAtlas pendingGrassAtlas, lastGrassAtlas;
    static UVRectTiling[] pendingGrassMappings, lastGrassMappings;
    static Texture lastGrassAlbedo, lastGrassNormal, lastGrassSpecular;
    // Mipmap limit the installed atlases were uploaded with
    public static int AtlasMipLimit;

    // Helper for tile distribution
    static readonly TilingArea
        Tilings = new TilingArea();

    // Map for texture name lookups
    static Dictionary<string, int> UvMap
        => OcbCustomTextures.UvMap;

    // ####################################################################
    // Parse grass texture configs to be used later
    // ####################################################################

    static void ParseGrassConfig(XElement root)
    {
        Tilings.Clear();
        CustomGrass.Clear();
        foreach (XElement el in root.Elements())
        {
            if (el.Name != "grass") continue;
            var props = OcbCustomTextures.GetDynamicProperties(el);
            var texture = new TextureConfig(el, props);
            if (texture.Length != 1)
                throw new InvalidOperationException(
                    $"Grass texture '{texture.ID}' must specify exactly one texture per channel.");
            if (texture.Normal == null || texture.Specular == null)
                throw new InvalidOperationException(
                    $"Grass texture '{texture.ID}' requires Normal and Specular maps.");
            CustomGrass.Add(texture);
        }
        // Init config right away
        InitGrassConfig();
    }

    static bool HasRetainedGrassTextures(MeshDescription grass)
        => grass != null && lastGrassMappings != null &&
            ReferenceEquals(grass.TexDiffuse, lastGrassAlbedo) &&
            ReferenceEquals(grass.TexNormal, lastGrassNormal) &&
            ReferenceEquals(grass.TexSpecular, lastGrassSpecular);

    internal static void ResetMappings()
    {
        MeshDescription[] meshes = MeshDescription.meshes;
        MeshDescription grass = meshes != null && meshes.Length > MeshDescription.MESH_GRASS
            ? meshes[MeshDescription.MESH_GRASS] : null;
        if (HasRetainedGrassTextures(grass) || GameManager.IsDedicatedServer &&
            grass?.textureAtlas != null && ReferenceEquals(grass.textureAtlas, lastGrassAtlas)) return;
        CustomGrassUvMappings.Clear();
        CustomGrassTilings.Clear();
    }

    // Not really necessary to do this in two steps
    // Nice to have in case we need to move the call
    /// <summary>Rebuilds grass UV layouts and stages the atlas mappings for installation after XML loading.</summary>
    public static void InitGrassConfig()
    {
        Tilings.Clear();
        pendingGrassAtlas = null;
        pendingGrassMappings = null;
        MeshDescription grass = MeshDescription.meshes[MeshDescription.MESH_GRASS];
        if (grass?.textureAtlas?.uvMapping == null)
        {
            if (CustomGrass.Count == 0) return;
            throw new InvalidOperationException("Grass texture atlas has no UV mapping.");
        }
        if (HasRetainedGrassTextures(grass))
            grass.textureAtlas.uvMapping = (UVRectTiling[])lastGrassMappings.Clone();
        if (CustomGrass.Count == 0) return;
        UVRectTiling[] mappings = (UVRectTiling[])grass.textureAtlas.uvMapping.Clone();
        var xmlcfg = new XmlFile(grass.MetaData);
        var xmldoc = xmlcfg.XmlDoc.Root;
        foreach (XElement xml in xmldoc.Elements())
        {
            if (xml.Name != "uv") continue;
            // if (!xmlElement.HasAttribute("id")) continue;
            if (!int.TryParse(xml.GetAttribute("id"), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out int id) ||
                id < 0 || id >= mappings.Length)
                throw new InvalidOperationException("Invalid grass UV mapping ID: " + xml.GetAttribute("id"));
            mappings[id].FromXML(xml);
            var mapping = mappings[id];
            mapping.index = id; // Update reference index
            mappings[id] = mapping;
            Tilings.Add(new TilingAtlas(mapping));
        }

        int mappingLength = mappings.Length;
        foreach (int index in CustomGrassUvMappings.Values)
        {
            if (index < 0)
                throw new InvalidOperationException("Invalid retained grass UV mapping: " + index);
            mappingLength = Math.Max(mappingLength, checked(index + 1));
        }
        if (mappingLength != mappings.Length)
            Array.Resize(ref mappings, mappingLength);

        var currentGrassIds = new HashSet<string>();
        foreach (TextureConfig custom in CustomGrass)
        {
            if (!currentGrassIds.Add(custom.ID))
                throw new InvalidOperationException(string.Format(
                    "Grass texture ID '{0}' is assigned to multiple textures.", custom.ID));

            bool known = CustomGrassUvMappings.TryGetValue(custom.ID, out int index);
            if (UvMap.TryGetValue(custom.ID, out int existing))
            {
                if (!known || index != existing)
                    throw new InvalidOperationException(string.Format(
                        "Grass texture ID '{0}' is already assigned to another texture.", custom.ID));
            }
            else
            {
                if (!known)
                {
                    index = GetNextFreeUV(ref mappings);
                    CustomGrassUvMappings.Add(custom.ID, index);
                }
                UvMap.Add(custom.ID, index);
            }
            UVRectTiling current = mappings[index];
            if (!current.Equals(default(UVRectTiling)) &&
                (!CustomGrassTilings.TryGetValue(custom.ID, out UVRectTiling previous) ||
                 !current.Equals(previous)))
                throw new InvalidOperationException(string.Format(
                    "Grass texture ID '{0}' cannot reuse UV mapping {1}: the slot is occupied.",
                    custom.ID, index));

            UVRectTiling tile = new UVRectTiling();
            tile.uv = new Rect(); // Create objects on struct
            tile.index = index;
            tile.textureName = custom.Albedo.Assets[0];
            Tilings.Add(new TilingTexture(custom, tile));
        }

        var atlasWidth = Tilings.Width;
        var atlasHeight = Tilings.Height;

        foreach (var entry in Tilings.List)
        {
            var tiling = entry.Tiling;
            tiling.bGlobalUV = false;
            tiling.blockW = tiling.blockH = 1;
            tiling.uv.Set(
                (entry.Dst.x * GrassTileStride + (float)GrassTileInset) / atlasWidth,
                (entry.Dst.y * GrassTileStride + (float)GrassTileInset) / atlasHeight,
                (float)GrassTextureSize / atlasWidth,
                (float)GrassTextureSize / atlasHeight);
            mappings[tiling.index] = tiling;
        }
        pendingGrassAtlas = grass.textureAtlas;
        pendingGrassMappings = mappings;
        if (GameManager.IsDedicatedServer) CommitGrassMappings(grass);
    }

    static void CommitGrassMappings(MeshDescription grass)
    {
        if (!ReferenceEquals(grass.textureAtlas, pendingGrassAtlas) || pendingGrassMappings == null)
            throw new InvalidOperationException("Grass texture atlas changed before its UV mappings were installed.");
        grass.textureAtlas.uvMapping = pendingGrassMappings;
        foreach (var entry in Tilings.List)
            if (entry is TilingTexture custom)
                CustomGrassTilings[custom.Cfg.ID] = pendingGrassMappings[entry.Tiling.index];
        if (GameManager.IsDedicatedServer) lastGrassAtlas = grass.textureAtlas;
        pendingGrassAtlas = null;
        pendingGrassMappings = null;
    }

    // ####################################################################
    // ####################################################################

    static int GetNextFreeUV(ref UVRectTiling[] mappings)
    {
        int id = mappings.Length;
        Array.Resize(ref mappings, id + 1);
        return id;
    }

    // ####################################################################
    // ####################################################################

    // Extra tiles for `ct grasshelper`, set while it is running
    public static Action<Texture2D, Texture2D, Texture2D> HelperPatch;

    public static bool HasCustomAtlas(MeshDescription grass)
        => !GameManager.IsDedicatedServer && HasRetainedGrassTextures(grass);

    // Create the installed atlases again from their source files. Keeps the UV
    // mappings, which loaded blocks already refer to.
    public static void Rebuild()
    {
        MeshDescription[] meshes = MeshDescription.meshes;
        MeshDescription grass = meshes != null && meshes.Length > MeshDescription.MESH_GRASS
            ? meshes[MeshDescription.MESH_GRASS] : null;
        if (!HasCustomAtlas(grass) || CustomGrass.Count == 0) return;
        try
        {
            pendingGrassAtlas = grass.textureAtlas;
            pendingGrassMappings = grass.textureAtlas.uvMapping;
            ExecuteGrassPatching(grass);
        }
        catch (Exception ex)
        {
            pendingGrassAtlas = null;
            pendingGrassMappings = null;
            Log.Error("[OcbCustomTextures] Could not rebuild the grass atlases: {0}", ex);
        }
    }

    /// <summary>
    /// Rebuilds the grass atlases after the texture quality changed, as they have
    /// no CPU copy to load other mips from. The game does not reload its texture
    /// arrays for every change, so this can't depend on that.
    /// </summary>
    [HarmonyPatch(typeof(GameOptionsManager), "ApplyTextureQuality")]
    public static class ApplyTextureQualityPatch
    {
        public static void Postfix()
        {
            // Also called when other video options are applied. Outside a world,
            // the next world load builds the atlases anyway.
            GameManager game = GameManager.Instance;
            if (game != null && game.World != null &&
                AtlasMipLimit != QualitySettings.globalTextureMipmapLimit) Rebuild();
        }
    }

    /// <summary>Creates and installs the packed grass channel textures on clients once the game's atlas is ready.</summary>
    public static void ExecuteGrassPatching(MeshDescription grass)
    {
        if (GameManager.IsDedicatedServer || CustomGrass.Count == 0) return;
        if (pendingGrassMappings == null) InitGrassConfig();

        var timer = System.Diagnostics.Stopwatch.StartNew();
        // The helper's images are work in progress, so they are never cached
        string key = HelperPatch == null ? CacheKey() : null;
        Texture2D[] cached = key == null ? null : GrassAtlasCache.Load(key, new[] { false, true, false });
        if (cached != null)
        {
            bool used = false;
            try
            {
                NameAtlases(grass, cached[0], cached[1], cached[2]);
                InstallAtlases(grass, cached[0], cached[1], cached[2], ref used);
            }
            finally
            {
                if (!used)
                    foreach (Texture2D atlas in cached) UnityEngine.Object.Destroy(atlas);
            }
            Log.Out("[OcbCustomTextures] Loaded grass atlases from cache in {0} ms.", timer.ElapsedMilliseconds);
            return;
        }

        var dw = Tilings.Width;
        var dh = Tilings.Height;
        int maxSize = SystemInfo.maxTextureSize;
        if (maxSize <= 0 || dw > maxSize || dh > maxSize)
            throw new InvalidOperationException(string.Format(
                "Grass atlas requires {0}x{1} pixels, but the graphics device limit is {2}.",
                dw, dh, maxSize));
        Texture2D albedo = null;
        Texture2D normal = null;
        Texture2D aost = null;
        bool installed = false;
        try
        {
            albedo = new Texture2D(dw, dh, TextureFormat.RGBA32, true, false);
            normal = new Texture2D(dw, dh, TextureFormat.RGBA32, true, true);
            aost = new Texture2D(dw, dh, TextureFormat.RGBA32, true, false);
            PatchGrassTextures(grass, albedo, normal, aost, key, ref installed);
            Log.Out("[OcbCustomTextures] Built grass atlases in {0} ms.", timer.ElapsedMilliseconds);
        }
        finally
        {
            if (!installed)
            {
                if (albedo != null) UnityEngine.Object.Destroy(albedo);
                if (normal != null) UnityEngine.Object.Destroy(normal);
                if (aost != null) UnityEngine.Object.Destroy(aost);
            }
        }
    }

    // Hash of everything the atlases are made of, or null if unknown
    public static string CacheKey()
    {
        var parts = new List<string> {
            // Changes with every change to the code
            typeof(GrassTextures).Module.ModuleVersionId.ToString(),
            Application.unityVersion, SystemInfo.graphicsDeviceType.ToString(),
            Tilings.Width + "x" + Tilings.Height,
            GrassAtlasCache.Stamp(OcbCustomTextures.GrassBundle)
        };
        foreach (TilingSource tile in Tilings.List)
        {
            parts.Add(tile.Dst.x + "," + tile.Dst.y);
            if (tile is TilingAtlas atlas)
                parts.Add(atlas.Tiling.uv.x.ToString("R") + "," + atlas.Tiling.uv.y.ToString("R"));
            else if (tile is TilingTexture texture)
                foreach (TextureAssetUrl url in new[] {
                    texture.Cfg.Albedo, texture.Cfg.Normal, texture.Cfg.Specular })
                {
                    string file = url.Path.IsBundle ? url.Path.BundlePath : url.Assets[0];
                    string stamp = GrassAtlasCache.Stamp(file);
                    parts.Add(stamp == null ? null : stamp + "|" + url.Assets[0]);
                }
        }
        return parts.Contains(null) ? null : GrassAtlasCache.Hash(string.Join("\n", parts));
    }

    // Mark the name to indicate CPU texture for unload
    public static void NameAtlases(MeshDescription grass, Texture2D albedo,
        Texture2D normal, Texture2D aost)
    {
        albedo.name = grass.TexDiffuse.name.StartsWith("extended_") ?
            grass.TexDiffuse.name : "extended_" + grass.TexDiffuse.name;
        normal.name = grass.TexNormal.name.StartsWith("extended_") ?
            grass.TexNormal.name : "extended_" + grass.TexNormal.name;
        aost.name = grass.TexSpecular.name.StartsWith("extended_") ?
            grass.TexSpecular.name : "extended_" + grass.TexSpecular.name;
    }

    public static void PatchGrassTextures(MeshDescription grass, Texture2D albedo,
        Texture2D normal, Texture2D aost, string key, ref bool installed)
    {
        NameAtlases(grass, albedo, normal, aost);

        // Do all the manipulation on the CPU as that seems to be the easiest was
        // to get this all working. I tried hard to all this on the GPU, as that should
        // be possible in technical terms; but unity API in that regard is too complicated
        // to wrap my head around. To have it GPU based we^d need a way to copy all MipMaps!
        // I've come up with way to do this to some satisfaction, but never 100%!
        // So doing it all on the CPU side seems fair ênough for what it does!

        // Initialize pixel data on CPU
        var px = albedo.GetPixels();
        for (int p = 0; p < px.Length; p++)
            px[p] = Color.clear;
        albedo.SetPixels(px);
        normal.SetPixels(px);
        aost.SetPixels(px);

        // Load original atlas from our own resource, as it was impossible to get the original
        // mip (best quality) reliably. It works when the game loads first, but when another
        // game is started from the main menu, the resulting textures are always blurry. Tried
        // really hard to avoid to embed to original textures, but that was the easiest fix.
        // Alternative was to hold on to initial textures, but that would waste 50MB of RAM.
        Texture2D AlbedoAtlas = null;
        Texture2D NormalAtlas = null;
        Texture2D AostAtlas = null;
        try
        {
            AlbedoAtlas = LoadTexture(OcbCustomTextures.GrassBundle,
                "ta_grass", out int _) as Texture2D;
            NormalAtlas = LoadTexture(OcbCustomTextures.GrassBundle,
                "ta_grass_n", out int _) as Texture2D;
            AostAtlas = LoadTexture(OcbCustomTextures.GrassBundle,
                "ta_grass_s", out int _) as Texture2D;
            PatchGrassTexturesFromSources(grass, albedo, normal, aost,
                AlbedoAtlas, NormalAtlas, AostAtlas, key, ref installed);
        }
        finally
        {
            OcbCustomTextures.ReleaseTexture(AlbedoAtlas, null, false);
            OcbCustomTextures.ReleaseTexture(NormalAtlas, null, false);
            OcbCustomTextures.ReleaseTexture(AostAtlas, null, false);
        }
    }

    static void PatchGrassTexturesFromSources(MeshDescription grass,
        Texture2D albedo, Texture2D normal, Texture2D aost,
        Texture2D AlbedoAtlas, Texture2D NormalAtlas, Texture2D AostAtlas,
        string key, ref bool installed)
    {
        if (AlbedoAtlas == null || NormalAtlas == null || AostAtlas == null)
            throw new InvalidOperationException("[OcbCustomTextures] Can't patch grass atlas: bundled source texture is missing.");
        if (!ReferenceEquals(grass.textureAtlas, pendingGrassAtlas) || pendingGrassMappings == null)
            throw new InvalidOperationException("Grass texture atlas changed before its textures were installed.");

        // OcbTextureDumper.DumpTexure("exports/ta_grass.png", AlbedoAtlas);
        // OcbTextureDumper.DumpTexure("exports/ta_grass_n.png", NormalAtlas);
        // OcbTextureDumper.DumpTexure("exports/ta_grass_s.png", AostAtlas);

        // We assume here that UVs are in the same direct order as sprites are distributed.
        // This saves us from mapping the UV coordinates back to tile position to copy from.
        // Hard coding all this also makes it more resilitent to potential rounding errors.
        var size = new Vector2i(576, 576);
        for (int i = 0; i < Tilings.List.Count; i++)
        {
            TilingSource tile = Tilings.List[i];
            if (tile is TilingAtlas tilings)
            {
                var to = new Vector2i(tile.Dst.x * GrassTileStride, tile.Dst.y * GrassTileStride);
                var from = new Vector2i((int)(tilings.Tiling.uv.x * 4096 - 34.5), (int)(tilings.Tiling.uv.y * 4096 - 34.5));
                albedo.SetPixels(to.x, to.y, size.x, size.y, AlbedoAtlas.GetPixels(from.x, from.y, size.x, size.y));
                normal.SetPixels(to.x, to.y, size.x, size.y, NormalAtlas.GetPixels(from.x, from.y, size.x, size.y));
                aost.SetPixels(to.x, to.y, size.x, size.y, AostAtlas.GetPixels(from.x, from.y, size.x, size.y));
            }
            else if (tile is TilingTexture texture)
            {
                var to = new Vector2i(tile.Dst.x * GrassTileStride + GrassTileInset,
                    tile.Dst.y * GrassTileStride + GrassTileInset);
                texture.Cfg.Albedo.CopyTo(albedo, to.x, to.y, GrassTextureSize);
                texture.Cfg.Normal.CopyTo(normal, to.x, to.y, GrassTextureSize);
                texture.Cfg.Specular.CopyTo(aost, to.x, to.y, GrassTextureSize);
            }
        }

        HelperPatch?.Invoke(albedo, normal, aost);

        // Apply CPU changes
        // Generate MipMaps
        albedo.Apply(true);
        normal.Apply(true);
        aost.Apply(true);

        // Compress to save VRAM
        albedo.Compress(true);
        normal.Compress(true);
        aost.Compress(true);

        if (key != null) GrassAtlasCache.Store(key, albedo, normal, aost);

        // Upload and free the CPU side memory. The atlases follow the texture
        // quality, so `Rebuild` creates them again when that changes.
        albedo.Apply(false, true);
        normal.Apply(false, true);
        aost.Apply(false, true);

        // OcbTextureDumper.DumpTexure("exports/patched_grass.png", albedo);
        // OcbTextureDumper.DumpTexure("exports/patched_grass_n.png", normal);
        // OcbTextureDumper.DumpTexure("exports/patched_grass_s.png", aost);

        Log.Out("[OcbCustomTextures] Releasing temporary grass source atlases.");

        InstallAtlases(grass, albedo, normal, aost, ref installed);
    }

    public static void InstallAtlases(MeshDescription grass, Texture2D albedo,
        Texture2D normal, Texture2D aost, ref bool installed)
    {
        if (!ReferenceEquals(grass.textureAtlas, pendingGrassAtlas) || pendingGrassMappings == null)
            throw new InvalidOperationException("Grass texture atlas changed before its textures were installed.");

        OcbCustomTextures.ReleaseTexture(grass.TexDiffuse, albedo, false);
        OcbCustomTextures.ReleaseTexture(grass.TexNormal, normal, false);
        OcbCustomTextures.ReleaseTexture(grass.TexSpecular, aost, false);

        grass.TexDiffuse = grass.textureAtlas.diffuseTexture = albedo;
        grass.TexNormal = grass.textureAtlas.normalTexture = normal;
        grass.TexSpecular = grass.textureAtlas.specularTexture = aost;
        CommitGrassMappings(grass);
        lastGrassAlbedo = albedo;
        lastGrassNormal = normal;
        lastGrassSpecular = aost;
        lastGrassMappings = (UVRectTiling[])grass.textureAtlas.uvMapping.Clone();
        AtlasMipLimit = QualitySettings.globalTextureMipmapLimit;
        installed = true;

        grass.material.SetTexture("_Albedo", albedo);
        grass.material.SetTexture("_Normal", normal);
        grass.material.SetTexture("_Gloss_AO_SSS", aost);

        Log.Out("[OcbCustomTextures] Replaced grass atlas ({0}x{1}) with {2} custom textures.",
            albedo.width, albedo.height, Tilings.List.FindAll(tile => tile is TilingTexture).Count);
    }

    // ####################################################################
    // ####################################################################

    // Hook into xml reader for paintings, but will need to wait
    // until the original coroutine is finished (see hook below)
    /// <summary>Parses grass definitions after block-texture XML loading so atlas UV data is available for packing.</summary>
    [HarmonyPatch(typeof(BlockTexturesFromXML), "CreateBlockTextures")]
    public class BlockTexturesFromXMLCreateBlockTexturesPostfix
    {
        public static void Postfix(XmlFile _xmlFile)
            => ParseGrassConfig(_xmlFile.XmlDoc.Root);
    }

    // ####################################################################
    // ####################################################################

}

