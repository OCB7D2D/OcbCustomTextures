using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;
using UnityEngine;

/// <summary>
/// Parses world-global per-mosaic channel overrides and applies them as one
/// rollback-capable update, so failed image loads do not leave a mixed atlas.
/// </summary>
internal static class PaintMosaicOverrides
{
    /// <summary>Associates one resolved atlas mosaic with its optional albedo, normal, and MOER sources.</summary>
    private sealed class Override
    {
        internal CustomTexturesReload.Mosaic Mosaic;
        internal readonly TextureAssetUrl[] Sources = new TextureAssetUrl[3];
    }

    private static readonly string[] Channels = { "albedo", "normal", "moer" };
    // Legacy attribute names, still accepted
    private static readonly string[] LegacyChannels = { "diffuse", null, "specular" };
    private static List<XElement> definitions = new List<XElement>();
    private static List<Override> overrides = new List<Override>();
    private static readonly Dictionary<int, Override> OverridesByFirst = new Dictionary<int, Override>();
    private static string configuration;
    private static bool configured;
    private static bool resolved;

    internal static bool HasOverrides => overrides.Count != 0;

    internal static bool HasNormalOverride(int first)
    {
        return OverridesByFirst.TryGetValue(first, out Override entry) && entry.Sources[1] != null;
    }

    internal static void Reset()
    {
        definitions.Clear();
        overrides.Clear();
        OverridesByFirst.Clear();
        configuration = null;
        configured = false;
        resolved = false;
    }

    internal static void Configure(XElement root)
    {
        var next = new List<XElement>();
        var serialized = new List<string>();
        if (root != null)
            foreach (XElement element in root.Elements())
            {
                if (element.Name != "opaque-texture" && element.Name != "opaque-texture-height") continue;
                next.Add(new XElement(element));
                serialized.Add(element.ToString(SaveOptions.DisableFormatting));
            }
        string signature = string.Join("\n", serialized);
        if (configured)
        {
            if (signature != configuration)
                Log.Warning("[OcbCustomTextures] Changing block paint mosaic overrides requires reloading the world.");
            else ApplyIfReady();
            return;
        }
        definitions = next;
        configuration = signature;
        configured = true;
        ApplyIfReady();
    }

    internal static void ApplyIfReady()
    {
        if (!configured || resolved || !PaintTextures.Ready || GameManager.IsDedicatedServer) return;
        MeshDescription mesh = CustomTexturesCmd.GetMesh("opaque");
        if (mesh == null) throw new InvalidOperationException("Block paint texture atlas is unavailable for mosaic overrides.");
        var selected = new Dictionary<int, Override>();
        foreach (XElement definition in definitions)
        {
            if (definition.Name == "opaque-texture-height" || definition.Attribute("height") != null)
                throw new NotSupportedException("Block paint height overrides require MicroSplat conversion.");
            string id = (string)definition.Attribute("id");
            string slice = (string)definition.Attribute("slice");
            if ((id == null) == (slice == null))
                throw new InvalidOperationException("A block paint mosaic override requires exactly one id or slice.");
            if (!int.TryParse(id ?? slice, NumberStyles.None, CultureInfo.InvariantCulture, out int index))
                throw new InvalidOperationException("Invalid block paint mosaic " + (id != null ? "id: " + id : "slice: " + slice));
            CustomTexturesReload.Mosaic mosaic = CustomTexturesReload.GetMosaic(mesh, index, id != null);
            if (!selected.TryGetValue(mosaic.First, out Override entry))
            {
                entry = new Override { Mosaic = mosaic };
                selected.Add(mosaic.First, entry);
            }
            bool any = false;
            for (int channel = 0; channel < Channels.Length; channel++)
            {
                XAttribute attribute = definition.Attribute(Channels[channel]);
                if (LegacyChannels[channel] != null)
                {
                    XAttribute legacy = definition.Attribute(LegacyChannels[channel]);
                    if (attribute != null && legacy != null)
                        throw new InvalidOperationException("Duplicate " + Channels[channel] + " source for block paint mosaic " + mosaic.First + ".");
                    attribute = attribute ?? legacy;
                }
                if (attribute == null) continue;
                any = true;
                if (string.IsNullOrWhiteSpace(attribute.Value))
                    throw new InvalidOperationException("Empty " + Channels[channel] + " source for block paint mosaic " + mosaic.First + ".");
                if (entry.Sources[channel] != null)
                    throw new InvalidOperationException("Duplicate " + Channels[channel] + " source for block paint mosaic " + mosaic.First + ".");
                var source = new TextureAssetUrl(attribute.Value);
                if (source.Assets.Length != 1 || string.IsNullOrWhiteSpace(source.Assets[0]))
                    throw new InvalidOperationException("Block paint mosaic " + Channels[channel] + " requires one complete image.");
                entry.Sources[channel] = source;
            }
            if (!any) throw new InvalidOperationException("Block paint mosaic override has no image sources.");
        }
        var nextOverrides = new List<Override>(selected.Values);
        var mosaics = new List<CustomTexturesReload.Mosaic>();
        foreach (Override entry in nextOverrides) mosaics.Add(entry.Mosaic);
        CustomTexturesReload.RunMosaicTransaction(mesh.textureAtlas, mosaics, () =>
        {
            using (LoadSourceMips(nextOverrides, mesh.textureAtlas.diffuseTexture,
                mesh.textureAtlas.normalTexture, mesh.textureAtlas.specularTexture))
                foreach (Override entry in nextOverrides) Apply(mesh, entry);
        });
        overrides = nextOverrides;
        OverridesByFirst.Clear();
        foreach (Override entry in overrides) OverridesByFirst.Add(entry.Mosaic.First, entry);
        resolved = true;
    }

    internal static bool AddBundles(CustomTexturesReload.Mosaic mosaic, HashSet<string> bundles)
    {
        if (!OverridesByFirst.TryGetValue(mosaic.First, out Override entry)) return false;
        foreach (TextureAssetUrl source in entry.Sources)
            if (source != null && source.Path.IsBundle && !string.IsNullOrEmpty(source.Path.BundlePath))
                bundles.Add(source.Path.BundlePath);
        return true;
    }

    internal static void ApplyMosaic(MeshDescription mesh, CustomTexturesReload.Mosaic mosaic)
    {
        OverridesByFirst.TryGetValue(mosaic.First, out Override entry);
        if (entry == null) return;
        using (LoadSourceMips(new[] { entry }, mesh.textureAtlas.diffuseTexture,
            mesh.textureAtlas.normalTexture, mesh.textureAtlas.specularTexture))
            Apply(mesh, entry);
    }

    // Bundle images follow the texture quality, so tiles that are smaller than at
    // full quality can miss the mip that matches the atlas. Loads those once for
    // all entries; `atlas` has one texture per channel, or null to skip it.
    private static OcbTextureUtils.FullTextureQuality LoadSourceMips(
        IEnumerable<Override> entries, params Texture[] atlas)
    {
        var required = new OcbTextureUtils.RequiredMips();
        foreach (Override entry in entries)
            for (int channel = 0; channel < atlas.Length; channel++)
            {
                TextureAssetUrl source = entry.Sources[channel];
                if (atlas[channel] == null || source == null || !source.Path.IsBundle) continue;
                Texture image = OcbTextureUtils.LoadTexture(source.Path.BundlePath, source.Assets[0], out int _);
                if (image == null) continue; // Reported when it is applied
                int tile = image.width / entry.Mosaic.Width, mip = 0;
                while (mip + 1 < image.mipmapCount && tile >> (mip + 1) >= atlas[channel].width) mip++;
                required.Add(image, mip);
            }
        return required.Load();
    }

    private static void Apply(MeshDescription mesh, Override entry)
    {
        ApplyChannel(mesh.textureAtlas.diffuseTexture as Texture2DArray, entry, 0);
        ApplyChannel(mesh.textureAtlas.normalTexture as Texture2DArray, entry, 1);
        ApplyChannel(mesh.textureAtlas.specularTexture as Texture2DArray, entry, 2);
        PaintTexturePreviews.Refresh(entry.Mosaic.First, entry.Mosaic.Count);
    }

    internal static void ApplyChannel(Texture2DArray array, string channel)
    {
        int index = Array.IndexOf(Channels, channel);
        if (index < 0) throw new ArgumentException("Unknown block paint texture channel: " + channel);
        var atlas = new Texture[Channels.Length];
        atlas[index] = array;
        using (LoadSourceMips(overrides, atlas))
            foreach (Override entry in overrides) ApplyChannel(array, entry, index);
    }

    private static void ApplyChannel(Texture2DArray array, Override entry, int channel)
    {
        TextureAssetUrl source = entry.Sources[channel];
        if (source == null) return;
        CustomTexturesCmd.NotifyAtlasChanged("opaque");
        CustomTexturesReload.ApplyMosaicImage(array, entry.Mosaic, channel, source);
        Log.Out("[OcbCustomTextures] Applied {0} override for block paint mosaic {1} ({2} slices).",
            Channels[channel], entry.Mosaic.First, entry.Mosaic.Count);
    }
}
