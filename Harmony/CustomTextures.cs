using HarmonyLib;
using System.Collections.Generic;
using System.Reflection;
using System.Xml.Linq;
using UnityEngine;

/// <summary>
/// Initializes the mod's Harmony patches and shared texture resources, resolves
/// named paint references before vanilla parses block XML, and manages runtime
/// texture lifetime.
/// </summary>
public class OcbCustomTextures : IModApi
{

    // ####################################################################
    // ####################################################################

    public static string GrassBundle;
    public static string CommonBundle;

    // ####################################################################
    // ####################################################################

    public void InitMod(Mod mod)
    {
        Log.Out("[OcbCustomTextures] OCB Harmony Patch: " + GetType().ToString());
        Harmony harmony = new Harmony(GetType().ToString());
        harmony.PatchAll(Assembly.GetExecutingAssembly());
        GrassBundle = System.IO.Path.Combine(mod.Path, "Resources/Grass.unity3d");
        CommonBundle = System.IO.Path.Combine(mod.Path, "Resources/Common.unity3d");
    }

    // ####################################################################
    // ####################################################################

    static public DynamicProperties GetDynamicProperties(XElement xml)
    {
        DynamicProperties props = new DynamicProperties();
        foreach (XElement el in xml.Elements())
            if (el.Name == "property") props.Add(el);
        return props;
    }

    // ####################################################################
    // Additional texture and UV infos are stored in here
    // ####################################################################

    public static readonly Dictionary<string, int>
        UvMap = new Dictionary<string, int>();

    // ####################################################################
    // End-Users must use names instead of IDs for custom/new textures
    // Mainly because they can't know what ID we will assign to those
    // Therefore we hook before the actual parsing to patch the XML
    // ####################################################################

    /// <summary>Resolves named texture references before vanilla parses blocks, then applies grass after its XML is available.</summary>
    [HarmonyPatch(typeof(BlocksFromXml), "CreateBlocks")]
    static class BlocksFromXmlCreateBlocksPrefix
    {
        static void Prefix(XmlFile _xmlFile)
        {
            if (_xmlFile == null) return;
            XElement root = _xmlFile.XmlDoc.Root;
            if (!root.HasElements) return;
            foreach (XElement blk in root.Elements("block"))
                foreach (XElement prop in blk.Elements("property"))
                    ResolveTextureProperties(prop);
            // Execute the patching right away at this point
            // This seems to work ok in SP and on Dedi
            GrassTextures.ExecuteGrassPatching(MeshDescription.
                meshes[MeshDescription.MESH_GRASS]);
        }

    }

    // Resolve string texture references in various properties
    private static void ResolveTextureProperties(XElement prop)
    {
        ResolveTexture("Texture", prop);
        ResolveTexture("UiBackgroundTexture", prop);
    }

    // Resolve string texture reference in property by `name`
    private static void ResolveTexture(string name, XElement prop)
    {
        if (!prop.HasAttribute("name")) return;
        if (prop.Attribute("name").Value != name) return;
        if (!prop.HasAttribute("value")) return;
        var value = prop.Attribute("value").Value;
        if (IsNumericTextureList(value)) return;
        // Update the XML Attribute for vanilla to parse
        var resolved = ResolveTextureIDs(value);
        prop.SetAttributeValue("value", resolved);
        // Check that result is now in a valid format for vanilla
        // Otherwise this will error down the block loading chain
        if (!IsNumericTextureList(resolved))
            Log.Error("[OcbCustomTextures] Texture name(s) not resolved: {0}", resolved);
    }

    // Resolve list of named textures to list of numeric ids
    private static bool IsNumericTextureList(string value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (char ch in value)
            if (!((ch >= '0' && ch <= '9') || ch == ',')) return false;
        return true;
    }

    private static string ResolveTextureIDs(string value)
    {
        // Check if we have something to reslove in the value
        if (!IsNumericTextureList(value))
        {
            // Check if we should resolve a list
            if (value.Contains(","))
            {
                string[] ids = value.Split(new char[] { ',' });
                for (int i = 0; i < ids.Length; i += 1)
                    if (UvMap.TryGetValue(ids[i], out int idx))
                        ids[i] = idx.ToString();
                return string.Join(",", ids);
            }
            // Otherwise resolve the literal name
            else if (UvMap.TryGetValue(value, out int idx))
                return idx.ToString();
        }
        // Return what we got
        return value;
    }

    // ####################################################################
    // Only assets loaded from Bundles/Disk can be "Unloaded".
    // Runtime-created extended textures must instead be destroyed.
    // ####################################################################

    /// <summary>Retires generated extended textures instead of asking Unity's asset-unload path to unload runtime objects.</summary>
    [HarmonyPatch(typeof(MeshDescription), "Unload")]
    static class MeshDescriptionUnload
    {
        static bool Prefix(ref Texture tex)
        {
            if (tex == null || !tex.name.StartsWith("extended_")) return true;
            RetireTexture(tex);
            tex = null;
            return false;
        }
    }

    // ####################################################################
    // Provide internal function to help with releasing textures
    // when we copy/create runtime textures. Has a "bit unqiue"
    // API signature to support our regular workflow.
    // ####################################################################

    private static readonly Dictionary<int, Texture> RetiredTextures
        = new Dictionary<int, Texture>();

    private static void RetireTexture(Texture texture)
    {
        if (texture == null) return;
        RetiredTextures[texture.GetInstanceID()] = texture;
    }

    /// <summary>Destroys generated textures only after atlas and material references are gone, unless cleanup forces release.</summary>
    internal static void ReleaseRetiredTextures(bool force = false)
    {
        var expired = new List<int>();
        foreach (var entry in RetiredTextures)
        {
            Texture texture = entry.Value;
            if (texture != null && !force && IsTextureReferenced(texture)) continue;
            if (texture != null) ReleaseTexture(texture, null, false);
            expired.Add(entry.Key);
        }
        foreach (int instanceId in expired) RetiredTextures.Remove(instanceId);
    }

    private static bool IsTextureReferenced(Texture texture)
    {
        if (MeshDescription.meshes == null) return false;
        foreach (MeshDescription mesh in MeshDescription.meshes)
            if (mesh != null && IsTextureReferenced(mesh, texture)) return true;
        return false;
    }

    private static bool IsTextureReferenced(MeshDescription mesh, Texture texture)
    {
        if (ReferenceEquals(mesh.TexDiffuse, texture) || ReferenceEquals(mesh.TexNormal, texture) ||
            ReferenceEquals(mesh.TexSpecular, texture) || ReferenceEquals(mesh.textureAtlas?.diffuseTexture, texture) ||
            ReferenceEquals(mesh.textureAtlas?.normalTexture, texture) ||
            ReferenceEquals(mesh.textureAtlas?.specularTexture, texture)) return true;
        if (MaterialReferencesTexture(mesh.material, texture) ||
            MaterialReferencesTexture(mesh.materialDistant, texture) ||
            MaterialReferencesTexture(mesh.prefabTerrainMaterialDistant, texture)) return true;
        return MaterialsReferenceTexture(mesh.materials, texture) ||
            MaterialsReferenceTexture(mesh.prefabTerrainMaterials, texture);
    }

    private static bool MaterialsReferenceTexture(Material[] materials, Texture texture)
    {
        if (materials == null) return false;
        foreach (Material material in materials)
            if (MaterialReferencesTexture(material, texture)) return true;
        return false;
    }

    private static readonly Dictionary<Material, string[]> TexturePropertyCache
        = new Dictionary<Material, string[]>();

    internal static void ClearTexturePropertyCache()
    {
        TexturePropertyCache.Clear();
    }

    private static bool MaterialReferencesTexture(Material material, Texture texture)
    {
        if (material == null) return false;
        if (!TexturePropertyCache.TryGetValue(material, out string[] properties) || properties == null)
        {
            properties = material.GetTexturePropertyNames();
            TexturePropertyCache[material] = properties;
        }
        foreach (string property in properties)
            if (ReferenceEquals(material.GetTexture(property), texture)) return true;
        return false;
    }

    internal static void ReleaseTexture(Texture org, Texture cpy, bool addressable = true)
    {
        if (org == cpy) return;
        if (org == null) return;
        PaintNormalRanges.Release(org as Texture2DArray);
        if (org.name.StartsWith("extended_"))
        {
            UnityEngine.Object.Destroy(org);
            return;
        }
        if (addressable)
        {
            #if DEBUG
            Log.Out("[OcbCustomTextures] Release: {0}", org);
            #endif
            LoadManager.ReleaseAddressable(org);
        }
        else
        {
            #if DEBUG
            Log.Out("[OcbCustomTextures] Unload: {0}", org);
            #endif
            Resources.UnloadAsset(org);
        }
    }

    // ####################################################################
    // ####################################################################

}