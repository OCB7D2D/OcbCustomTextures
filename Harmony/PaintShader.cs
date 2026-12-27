using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;

/// <summary>
/// Selects and binds the custom block-paint shader, validating support for banks
/// and BC5 normals while restoring original material state during world cleanup.
/// </summary>
internal static class PaintShader
{
    private const string DefaultShaderPath =
        "#@modfolder(OcbCustomTextures):Resources/CustomTexturesShader.unity3d?assets/Shader/OpaqueTextureArray";
    private const string DefaultMetalShaderPath =
        "#@modfolder(OcbCustomTextures):Resources/CustomTexturesShader.metal.unity3d?assets/Shader/OpaqueTextureArray";

    /// <summary>Remembers original shader properties so custom bindings can be reversed without leaving world materials altered.</summary>
    private sealed class MaterialState
    {
        public Material Material;
        public Shader OriginalShader;
        public Shader CustomShader;
        public readonly Dictionary<string, float> OriginalFloats = new Dictionary<string, float>();
    }

    private static readonly List<MaterialState> MaterialStates
        = new List<MaterialState>();
    private static readonly Dictionary<string, float> MaterialFloats
        = new Dictionary<string, float>();

    private static DataLoader.DataPathIdentifier ShaderPath
        = DataLoader.ParseDataPathIdentifier(DefaultShaderPath);
    private static DataLoader.DataPathIdentifier MetalShaderPath
        = DataLoader.ParseDataPathIdentifier(DefaultMetalShaderPath);
    private static Shader LoadedShader;
    private static string LoadedBundlePath;
    private static string LoadedAssetName;
    private static bool Enabled = true;
    private static Texture2D MosaicLookup;
    private static UVRectTiling[] MosaicMapping;
    private static int MosaicSliceCount;
    private static XElement WorldConfiguration;

    /// <summary>Parses shader selection, enablement, and material overrides.</summary>
    /// <param name="root">The configuration root containing shader settings.</param>
    public static void ParseConfiguration(XElement root)
    {
        Enabled = true;
        MaterialFloats.Clear();
        ShaderPath = DataLoader.ParseDataPathIdentifier(DefaultShaderPath);
        MetalShaderPath = DataLoader.ParseDataPathIdentifier(DefaultMetalShaderPath);

        if (root == null) return;
        foreach (XElement element in root.Elements("opaque-texture-shader"))
        {
            DynamicProperties props = OcbCustomTextures.GetDynamicProperties(element);
            if (props.Values.TryGetValue("Enabled", out string enabled))
            {
                if (!bool.TryParse(enabled, out bool parsed))
                    Log.Error("[OcbCustomTextures] Invalid block paint shader Enabled value: {0}", enabled);
                else if (!parsed && PaintTextures.Ready && (PaintTextures.BankCount > 1 || UsesBC5Normals()))
                    Log.Error("[OcbCustomTextures] Cannot disable the block paint shader while multiple banks or BC5 normals are active.");
                else Enabled = parsed;
            }
            ShaderPath = GetPath(props, "Shader", ShaderPath);
            MetalShaderPath = GetPath(props, "MetalShader", MetalShaderPath);
            foreach (var property in props.Values)
            {
                if (!property.Key.StartsWith("_", System.StringComparison.Ordinal)) continue;
                if (property.Key == "_OcbBankSize" || property.Key == "_OcbMosaicLookupSize" ||
                    property.Key == "_OcbNormalBC5" || property.Key == "_OcbNormalRangeWidth")
                {
                    Log.Error("[OcbCustomTextures] Shader property {0} is managed by the block paint texture atlas.", property.Key);
                    continue;
                }
                if (!float.TryParse(property.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ||
                    float.IsNaN(value) || float.IsInfinity(value))
                    Log.Error("[OcbCustomTextures] Invalid shader float {0}: {1}", property.Key, property.Value);
                else
                    MaterialFloats[property.Key] = value;
            }
        }
    }

    private static DataLoader.DataPathIdentifier GetPath(
        DynamicProperties props, string name, DataLoader.DataPathIdentifier fallback)
    {
        if (!props.Values.TryGetValue(name, out string value)) return fallback;
        if (string.IsNullOrWhiteSpace(value))
        {
            Log.Error("[OcbCustomTextures] Empty {0} shader path in XML", name);
            return fallback;
        }
        return DataLoader.ParseDataPathIdentifier(value);
    }

    private static MeshDescription GetPaintMesh()
    {
        if (MeshDescription.meshes == null ||
            MeshDescription.meshes.Length <= MeshDescription.MESH_OPAQUE)
            return null;
        return MeshDescription.meshes[MeshDescription.MESH_OPAQUE];
    }

    private static Shader LoadConfiguredShader()
    {
        bool isMetal = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Metal;
        DataLoader.DataPathIdentifier path = isMetal ? MetalShaderPath : ShaderPath;
        if (string.IsNullOrEmpty(path.BundlePath) || string.IsNullOrEmpty(path.AssetName))
        {
            Log.Error("[OcbCustomTextures] Missing {0} block paint shader bundle or asset path",
                isMetal ? "Metal" : "non-Metal");
            return null;
        }
        if (LoadedShader != null && LoadedBundlePath == path.BundlePath &&
            LoadedAssetName == path.AssetName)
            return LoadedShader;
        if (AssetBundleManager.Instance == null)
        {
            Log.Error("[OcbCustomTextures] AssetBundleManager is unavailable; cannot load block paint shader");
            return null;
        }

        AssetBundleManager.Instance.LoadAssetBundle(path.BundlePath);
        Shader shader = AssetBundleManager.Instance.Get<Shader>(
            path.BundlePath, path.AssetName);
        if (shader == null)
        {
            Log.Error("[OcbCustomTextures] Could not load block paint shader {0}?{1}",
                path.BundlePath, path.AssetName);
            return null;
        }
        if (!shader.isSupported)
        {
            Log.Error("[OcbCustomTextures] Block paint shader is unsupported on {0}: {1}",
                SystemInfo.graphicsDeviceType, shader.name);
            return null;
        }

        LoadedShader = shader;
        LoadedBundlePath = path.BundlePath;
        LoadedAssetName = path.AssetName;
        Log.Out("[OcbCustomTextures] Loaded block paint shader {0} ({1})",
            path.AssetName, isMetal ? "Metal" : "non-Metal");
        return shader;
    }

    internal static ComputeShader LoadNormalConverter()
    {
        Shader shader = Enabled ? LoadConfiguredShader() : null;
        if (shader == null || shader.FindPropertyIndex("_OcbNormalBC5") < 0) return null;
        return AssetBundleManager.Instance.Get<ComputeShader>(LoadedBundlePath, "assets/Shader/OpaqueNormalToBC5");
    }

    private static bool UsesBC5Normals()
    {
        MeshDescription mesh = GetPaintMesh();
        return mesh?.textureAtlas?.normalTexture is Texture2DArray array && array.format == TextureFormat.BC5;
    }

    internal static bool SupportsNormalRanges()
    {
        Shader shader = Enabled ? LoadConfiguredShader() : null;
        return shader != null && shader.FindPropertyIndex("_OcbNormalRange") >= 0 &&
            shader.FindPropertyIndex("_OcbNormalRangeWidth") >= 0;
    }

    internal static void RequireBankSupport()
    {
        if (!Enabled)
            throw new System.InvalidOperationException("Multiple block paint texture banks require the custom block paint shader to be enabled.");
        Shader shader = LoadConfiguredShader();
        if (shader == null || shader.FindPropertyIndex("_OcbBankSize") < 0)
            throw new System.InvalidOperationException("The configured block paint shader does not support texture banks; rebuild or select a compatible shader bundle.");
        string[] names = { "_MainTex", "_BumpMap", "_MetallicGlossMap" };
        for (int bank = 1; bank < 4; bank++)
        {
            if (!shader.keywordSpace.FindKeyword("OCB_BANKS_" + (bank + 1)).isValid)
                throw new System.InvalidOperationException("The configured block paint shader is missing a texture bank variant.");
            foreach (string name in names)
                if (shader.FindPropertyIndex(name + bank) < 0)
                    throw new System.InvalidOperationException("The configured block paint shader is missing texture bank property " + name + bank + ".");
        }
    }

    private static MaterialState GetMaterialState(Material material)
    {
        foreach (MaterialState state in MaterialStates)
            if (ReferenceEquals(state.Material, material)) return state;

        var created = new MaterialState
        {
            Material = material,
            OriginalShader = material.shader
        };
        MaterialStates.Add(created);
        return created;
    }

    private static void SetMaterialShader(
        MeshDescription mesh, Material material, Shader shader)
    {
        if (material == null) return;
        MaterialState state = GetMaterialState(material);
        RestoreMaterialFloats(state);
        if (shader == null)
        {
            if (state.CustomShader != null && material.shader == state.CustomShader &&
                state.OriginalShader != null)
                material.shader = state.OriginalShader;
            return;
        }

        if (material.shader != shader)
        {
            if (state.CustomShader == null || material.shader != state.CustomShader)
                state.OriginalShader = material.shader;
            material.shader = shader;
        }
        state.CustomShader = shader;
        BindPaintTextureArrays(mesh, material);
        foreach (var property in MaterialFloats)
        {
            int index = shader.FindPropertyIndex(property.Key);
            if (index < 0)
            {
                Log.Warning("[OcbCustomTextures] Shader {0} has no property {1}", shader.name, property.Key);
                continue;
            }
            ShaderPropertyType type = shader.GetPropertyType(index);
            if (type != ShaderPropertyType.Float && type != ShaderPropertyType.Range)
            {
                Log.Error("[OcbCustomTextures] Shader property {0} on {1} is not a float or range.", property.Key, shader.name);
                continue;
            }
            state.OriginalFloats[property.Key] = material.GetFloat(property.Key);
            material.SetFloat(property.Key, property.Value);
        }
    }

    private static void RestoreMaterialFloats(MaterialState state)
    {
        if (state.Material != null && state.CustomShader != null && state.Material.shader == state.CustomShader)
            foreach (var property in state.OriginalFloats)
                state.Material.SetFloat(property.Key, property.Value);
        state.OriginalFloats.Clear();
    }

    internal static void InvalidateMosaicLookup() => MosaicMapping = null;

    private static Texture2D GetMosaicLookup(MeshDescription mesh)
    {
        UVRectTiling[] mapping = mesh.textureAtlas.uvMapping;
        int count = PaintTextures.SliceCount;
        if (MosaicLookup != null && ReferenceEquals(MosaicMapping, mapping) && MosaicSliceCount == count)
            return MosaicLookup;
        if (mapping == null || count <= 0 || SystemInfo.maxTextureSize <= 0 ||
            !SystemInfo.SupportsTextureFormat(TextureFormat.RGBAFloat))
            throw new System.InvalidOperationException("Cannot create the block paint mosaic lookup texture.");

        int width = System.Math.Min(count, SystemInfo.maxTextureSize);
        int height = (count + width - 1) / width;
        if (height > SystemInfo.maxTextureSize)
            throw new System.InvalidOperationException("Block paint mosaic lookup exceeds the maximum texture size.");
        var pixels = new Color[width * height];
        for (int i = 0; i < count; i++)
        {
            PaintNormalTreatment.Settings treatment = PaintNormalTreatment.Get(i);
            pixels[i] = new Color(i, 1, 1, treatment != null ? treatment.MipFloor : 0f);
        }
        foreach (CustomTexturesReload.Mosaic mosaic in CustomTexturesReload.GetMosaics(mesh))
        {
            PaintNormalTreatment.Settings treatment = PaintNormalTreatment.Get(mosaic.First);
            float mipFloor = treatment != null ? treatment.MipFloor : 0f;
            for (int i = 0; i < mosaic.Count; i++)
                pixels[mosaic.First + i] = new Color(mosaic.First, mosaic.Width, mosaic.Height, mipFloor);
        }

        var lookup = new Texture2D(width, height, TextureFormat.RGBAFloat, false, true);
        try
        {
            lookup.name = "ocb_paint_mosaics";
            lookup.filterMode = FilterMode.Point;
            lookup.wrapMode = TextureWrapMode.Clamp;
            lookup.SetPixels(pixels);
            lookup.Apply(false, true);
        }
        catch
        {
            UnityEngine.Object.Destroy(lookup);
            throw;
        }
        if (MosaicLookup != null) UnityEngine.Object.Destroy(MosaicLookup);
        MosaicLookup = lookup;
        MosaicMapping = mapping;
        MosaicSliceCount = count;
        return lookup;
    }

    private static void BindPaintTextureArrays(
        MeshDescription mesh, Material material)
    {
        if (mesh.textureAtlas == null) return;
        material.SetTexture("_MainTex", mesh.textureAtlas.diffuseTexture);
        material.SetTexture("_BumpMap", mesh.textureAtlas.normalTexture);
        material.SetTexture("_MetallicGlossMap", mesh.textureAtlas.specularTexture);
        if (material.HasProperty("_OcbNormalBC5"))
            material.SetFloat("_OcbNormalBC5", UsesBC5Normals() ? 1 : 0);
        if (material.HasProperty("_OcbNormalRangeWidth"))
        {
            PaintNormalRanges ranges = PaintNormalRanges.Get(mesh.textureAtlas.normalTexture);
            material.SetFloat("_OcbNormalRangeWidth", ranges != null ? ranges.Texture.width : 0);
            if (ranges != null) material.SetTexture("_OcbNormalRange", ranges.Texture);
        }
        if (material.HasProperty("_OcbMosaicLookupSize"))
        {
            Texture2D lookup = PaintTextures.Ready ? GetMosaicLookup(mesh) : null;
            material.SetFloat("_OcbMosaicLookupSize", lookup != null ? lookup.width : 0);
            if (lookup != null) material.SetTexture("_OcbMosaicLookup", lookup);
        }
        int count = PaintTextures.BankCount;
        if (material.HasProperty("_OcbBankSize"))
            material.SetFloat("_OcbBankSize", PaintTextures.BankSize > 0 ? PaintTextures.BankSize : 1);
        for (int i = 2; i <= 4; i++)
            material.DisableKeyword("OCB_BANKS_" + i);
        if (count > 1)
        {
            string[] names = { "_MainTex", "_BumpMap", "_MetallicGlossMap" };
            Texture[] first = { mesh.textureAtlas.diffuseTexture, mesh.textureAtlas.normalTexture, mesh.textureAtlas.specularTexture };
            for (int channel = 0; channel < names.Length; channel++)
            {
                Texture2DArray[] banks = PaintTextures.GetChannelBanks(first[channel] as Texture2DArray, channel);
                for (int bank = 1; bank < banks.Length; bank++)
                    material.SetTexture(names[channel] + bank, banks[bank]);
            }
            material.EnableKeyword("OCB_BANKS_" + count);
        }
        if (material.HasProperty("_MaskTex"))
            material.SetTexture("_MaskTex", mesh.textureAtlas.maskTexture);
        if (material.HasProperty("_MaskBumpMapTex"))
            material.SetTexture("_MaskBumpMapTex", mesh.textureAtlas.maskNormalTexture);
    }

    private static bool TryApply(MeshDescription mesh, out bool ready)
    {
        ready = false;
        if (GameManager.IsDedicatedServer) return true;
        if (mesh == null) mesh = GetPaintMesh();
        if (mesh == null || !ReferenceEquals(mesh, GetPaintMesh())) return true;
        if (mesh.material == null && mesh.materialDistant == null) return true;
        if (Enabled && mesh.textureAtlas == null) return true;

        ready = true;
        Shader shader = Enabled ? LoadConfiguredShader() : null;
        if (Enabled && shader == null) return false;
        if (UsesBC5Normals() && (shader == null || shader.FindPropertyIndex("_OcbNormalBC5") < 0))
        {
            Log.Error("[OcbCustomTextures] The selected block paint shader does not support active BC5 normals.");
            return false;
        }
        if (PaintNormalRanges.Get(mesh.textureAtlas?.normalTexture) != null &&
            (shader == null || shader.FindPropertyIndex("_OcbNormalRange") < 0 ||
             shader.FindPropertyIndex("_OcbNormalRangeWidth") < 0))
        {
            Log.Error("[OcbCustomTextures] The selected block paint shader does not support active range-remapped BC5 normals.");
            return false;
        }
        if (PaintTextures.BankCount > 1) RequireBankSupport();
        SetMaterialShader(mesh, mesh.material, shader);
        SetMaterialShader(mesh, mesh.materialDistant, shader);
        PaintTextures.ReleaseRetiredBanks(mesh);
        return true;
    }

    public static void ApplyIfReady()
    {
        TryApply(GetPaintMesh(), out _);
    }

    public static void ApplyToMesh(MeshDescription mesh)
    {
        if (!ReferenceEquals(mesh, GetPaintMesh())) return;
        TryApply(mesh, out _);
    }

    private static void SetEnabled(bool enabled)
    {
        if (!enabled && PaintTextures.Ready && (PaintTextures.BankCount > 1 || UsesBC5Normals()))
        {
            Log.Error("[OcbCustomTextures] Cannot disable the block paint shader while multiple banks or BC5 normals are active.");
            return;
        }
        bool previous = Enabled;
        Enabled = enabled;
        if (!TryApply(GetPaintMesh(), out bool ready))
        {
            Enabled = previous;
            return;
        }

        Log.Out("[OcbCustomTextures] Block paint shader {0}{1}",
            enabled ? "enabled" : "disabled",
            ready ? string.Empty : "; selection will apply when the block paint material loads");
    }

    internal static bool IsEnabled => Enabled;
    internal static bool IsActiveShader(string name)
        => Enabled && LoadedShader != null && LoadedShader.name == name;
    internal static string LoadedBundle => LoadedBundlePath;
    internal static bool HasWorldConfiguration { get; private set; }
    internal static string TextureConfiguration
    {
        get
        {
            if (!Enabled) return null;
            DataLoader.DataPathIdentifier path = SystemInfo.graphicsDeviceType == GraphicsDeviceType.Metal
                ? MetalShaderPath : ShaderPath;
            return path.BundlePath + "\0" + path.AssetName;
        }
    }

    internal static bool ApplyReload(out bool ready)
        => TryApply(GetPaintMesh(), out ready);

    /// <summary>Snapshots shader selection and loaded-bundle state for rollback when a reload fails.</summary>
    internal sealed class ReloadState
    {
        internal DataLoader.DataPathIdentifier ShaderPath, MetalShaderPath;
        internal Shader Shader;
        internal string Bundle, Asset;
        internal bool Enabled;
    }

    internal static ReloadState CaptureReload() => new ReloadState
    {
        ShaderPath = ShaderPath,
        MetalShaderPath = MetalShaderPath,
        Shader = LoadedShader,
        Bundle = LoadedBundlePath,
        Asset = LoadedAssetName,
        Enabled = Enabled
    };

    internal static void RestoreReload(ReloadState state)
    {
        ShaderPath = state.ShaderPath;
        MetalShaderPath = state.MetalShaderPath;
        LoadedShader = state.Shader;
        LoadedBundlePath = state.Bundle;
        LoadedAssetName = state.Asset;
        Enabled = state.Enabled;
    }

    internal static void PrepareReload()
    {
        LoadedShader = null;
        LoadedBundlePath = null;
        LoadedAssetName = null;
    }

    internal static void SelectShader(DataLoader.DataPathIdentifier path)
    {
        if (SystemInfo.graphicsDeviceType == GraphicsDeviceType.Metal)
            MetalShaderPath = path;
        else
            ShaderPath = path;
        Enabled = true;
    }

    private static string DescribeTexture(Texture texture)
    {
        if (texture == null) return "missing";
        if (texture is Texture2DArray array)
            return string.Format("{0} ({1} slices)", texture.name, array.depth);
        return string.Format("{0} ({1})", texture.name, texture.GetType().Name);
    }

    private static void ReportStatus()
    {
        MeshDescription mesh = GetPaintMesh();
        Material material = mesh != null ? mesh.material : null;
        string name = material != null && material.shader != null
            ? material.shader.name : "unavailable";
        bool customActive = material != null && MaterialStates.Exists(state =>
            ReferenceEquals(state.Material, material) && state.CustomShader != null &&
            material.shader == state.CustomShader);
        Log.Out("[OcbCustomTextures] Block paint shader setting: {0}; active shader: {1} ({2})",
            Enabled ? "custom" : "game", name,
            customActive ? "custom" : "not custom");
        if (material == null) return;

        Texture albedo = mesh.textureAtlas != null
            ? mesh.textureAtlas.diffuseTexture : null;
        Texture normal = mesh.textureAtlas != null
            ? mesh.textureAtlas.normalTexture : null;
        Texture specular = mesh.textureAtlas != null
            ? mesh.textureAtlas.specularTexture : null;
        Log.Out("[OcbCustomTextures] Block paint textures: material _MainTex={0}, _BumpMap={1}, _MetallicGlossMap={2}; atlas={3}, {4}, {5}",
            DescribeTexture(material.GetTexture("_MainTex")),
            DescribeTexture(material.GetTexture("_BumpMap")),
            DescribeTexture(material.GetTexture("_MetallicGlossMap")),
            DescribeTexture(albedo), DescribeTexture(normal), DescribeTexture(specular));
    }

    public static void ExecuteCommand(string command, string argument = null)
    {
        switch ((command ?? string.Empty).ToLowerInvariant())
        {
            case "status":
                ReportStatus();
                break;
            case "on":
                SetEnabled(true);
                break;
            case "off":
                SetEnabled(false);
                break;
            case "toggle":
                SetEnabled(!Enabled);
                break;
            case "reload":
                CustomTexturesReload.ExecuteShader(null);
                break;
            case "load":
                if (string.IsNullOrWhiteSpace(argument))
                    Log.Warning("[OcbCustomTextures] Usage: ct shader load <bundle?asset>");
                else
                    CustomTexturesReload.ExecuteShader(argument);
                break;
            default:
                Log.Warning("[OcbCustomTextures] Usage: ct shader [status|on|off|toggle|reload|load <bundle?asset>]");
                break;
        }
    }

    private static void RestoreAndClearMaterialStates()
    {
        foreach (MaterialState state in MaterialStates)
        {
            RestoreMaterialFloats(state);
            if (state.Material != null && state.CustomShader != null &&
                state.Material.shader == state.CustomShader && state.OriginalShader != null)
                state.Material.shader = state.OriginalShader;
        }
        MaterialStates.Clear();
        if (MosaicLookup != null) UnityEngine.Object.Destroy(MosaicLookup);
        MosaicLookup = null;
        MosaicMapping = null;
        MosaicSliceCount = 0;
    }

    /// <summary>Reapplies cached world mosaic overrides after shader configuration is restored.</summary>
    internal static void RestoreMosaicConfiguration()
        => PaintMosaicOverrides.Configure(WorldConfiguration);

    /// <summary>Loads world shader and mosaic settings before paint-atlas initialization, then applies them when assets are ready.</summary>
    [HarmonyPatch(typeof(WorldGlobalFromXml), "Load")]
    private static class WorldGlobalFromXmlLoad
    {
        public static void Prefix(XmlFile _xmlFile, out XUiV_Label __state)
        {
            XElement root = _xmlFile != null && _xmlFile.XmlDoc != null
                ? _xmlFile.XmlDoc.Root : null;
            ParseConfiguration(root);
            WorldConfiguration = root == null ? null : new XElement(root);
            HasWorldConfiguration = true;
            PaintMosaicOverrides.Configure(root);
            __state = null;
            LocalPlayerUI ui = LocalPlayerUI.primaryUI;
            if (PaintTextures.InitializationPending &&
                !ThreadManager.IsInSyncCoroutine && ui != null && ui.xui != null &&
                ui.windowManager != null && ui.windowManager.IsWindowOpen(XUiC_ProgressWindow.ID))
            {
                var window = ui.xui.FindWindowGroupByName(XUiC_ProgressWindow.ID);
                var progress = window?.GetChildByType<XUiC_ProgressWindow>();
                __state = progress?.GetChildById("lblProgress")?.ViewComponent as XUiV_Label;
                if (__state != null) return;
                Log.Warning("[OcbCustomTextures] Unable to display block paint normal loading status.");
            }
            PaintTextures.CompletePendingInitialization();
        }

        public static void Postfix(ref IEnumerator __result, XUiV_Label __state)
        {
            if (__state == null) ApplyIfReady();
            else __result = WithLoadingStatus(__result, __state);
        }

        public static IEnumerator WithLoadingStatus(IEnumerator original, XUiV_Label label)
        {
            string previous = label.Text;
            int lineEnd = previous.IndexOf('\n');
            // Animated ellipses rewrite label.Text and would defeat the ownership check.
            string heading = (lineEnd >= 0 ? previous.Substring(0, lineEnd) : previous)
                .Replace("...", "").Replace("\u2026", "");
            string status = heading + "\nPreparing paint normals";
            label.Text = status;
            try
            {
                yield return null;
                yield return null;
                IEnumerator work = PaintTextures.CompletePendingInitialization((completed, total) =>
                {
                    if (label.Text != status) return;
                    int percent = total == 0 ? 100 : (int)((long)completed * 100 / total);
                    status = heading + "\nProcessing normals " + percent + "%";
                    label.Text = status;
                });
                try { while (work.MoveNext()) yield return work.Current; }
                finally { (work as System.IDisposable)?.Dispose(); }
                ApplyIfReady();
            }
            finally
            {
                if (label.Text == status) label.Text = previous;
            }
            try
            {
                while (original.MoveNext()) yield return original.Current;
            }
            finally { (original as System.IDisposable)?.Dispose(); }
        }
    }

    /// <summary>Rebinds the custom shader after atlas arrays reload and releases arrays no longer referenced.</summary>
    [HarmonyPatch(typeof(MeshDescription), "ReloadTextureArrays")]
    private static class ReloadTextureArrays
    {
        private static void Postfix(MeshDescription __instance)
        {
            if (!PaintTextures.InitializationPending) ApplyToMesh(__instance);
            OcbCustomTextures.ReleaseRetiredTextures();
        }
    }

    /// <summary>Restores original material shaders and properties and releases world-scoped shader lookup resources.</summary>
    [HarmonyPatch(typeof(GameManager), "SaveAndCleanupWorld")]
    private static class SaveAndCleanupWorld
    {
        private static void Postfix()
        {
            HasWorldConfiguration = false;
            WorldConfiguration = null;
            RestoreAndClearMaterialStates();
            OcbCustomTextures.ReleaseRetiredTextures(force: true);
        }
    }
}
