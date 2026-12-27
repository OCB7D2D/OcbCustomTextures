using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

/// <summary>
/// Checks the configured paint textures before they are copied, so one unusable
/// texture only affects its own paint instead of aborting the world load. It can
/// also report textures that work, but waste memory, loading time or quality.
/// </summary>
public static class PaintSourceCheck
{
    public static readonly string[] Channels = { "albedo", "normal", "specular" };
    public const int MaxErrors = 20;
    public const int MaxExamples = 5;

    // Enabled by `<trace-textures value="true"/>` in painting.xml
    public static bool Trace;

    // Channels that can't be used at the current texture quality
    public static readonly HashSet<(TextureConfig, int)> Unusable = new HashSet<(TextureConfig, int)>();

    // Whether the last check expects normals to be converted to BC5
    static bool convertsNormals;

    public static bool IsUnusable(TextureConfig config, int channel)
        => Unusable.Contains((config, channel));

    public static TextureAssetUrl GetSource(TextureConfig config, int channel)
        => channel == 0 ? config.Albedo : channel == 1 ? config.Normal : config.Specular;

    /// <summary>Finds unusable sources and logs an error for each affected paint channel.</summary>
    /// <returns>Whether all sources can be used.</returns>
    /// <param name="atlas">One atlas array per channel, or null to skip it.</param>
    public static bool Run(IEnumerable<TextureConfig> configs, params Texture2DArray[] atlas)
    {
        int errors = 0;
        for (int channel = 0; channel < atlas.Length; channel++)
        {
            if (atlas[channel] == null) continue;
            foreach (TextureConfig config in configs) Unusable.Remove((config, channel));
            bool converted = channel == 1 && (convertsNormals = atlas[channel].format == TextureFormat.BC5 ||
                atlas[channel].format == TextureFormat.DXT5 && PaintNormalBC5.IsAvailable());
            foreach (TextureConfig config in configs)
            {
                TextureAssetUrl source = GetSource(config, channel);
                if (source == null) continue;
                for (int i = 0; i < source.Assets.Length; i++)
                {
                    string problem = FindProblem(source, i, channel, atlas[channel], converted);
                    if (problem == null) continue;
                    Unusable.Add((config, channel));
                    if (++errors <= MaxErrors)
                        Log.Error("[OcbCustomTextures] Block paint '{0}' can't use its {1} texture '{2}': {3}",
                            config.ID, Channels[channel], ShortPath(source.Assets[i]), problem);
                    break;
                }
            }
        }
        if (errors > MaxErrors)
            Log.Error("[OcbCustomTextures] {0} more block paint textures can't be used.", errors - MaxErrors);
        return errors == 0;
    }

    public static bool IsGenerated(string asset) => Regex.IsMatch(asset, @"^[0-9.:]+$");

    public static string FindProblem(TextureAssetUrl source, int index, int channel,
        Texture2DArray atlas, bool converted)
    {
        string asset = source.Assets[index];
        // Images are converted to whatever the atlas needs
        if (!source.Path.IsBundle && IsGenerated(asset))
            return OcbTextureUtils.ParseOnDemandTexture(asset, out int _, out int _, out Color _, out bool _);
        if (!source.Path.IsBundle)
            return File.Exists(asset) ? null : asset.StartsWith("#")
                ? "only bundle paths start with '#', and they need '.unity3d?' before the texture name."
                : "the file does not exist.";
        Texture texture;
        int slice;
        try { texture = OcbTextureUtils.LoadTextureSource(source, index, channel == 1, out slice); }
        catch (Exception ex) { return ex.Message; }
        if (texture == null) return "it was not found in " + ShortPath(source.Path.BundlePath) + ".";
        if (texture is Texture2DArray array ? slice >= array.depth : !(texture is Texture2D) || slice != 0)
            return "it is not a 2D texture or has no slice " + slice + ".";

        int quality = OcbTextureUtils.GetMipMapOffset();
        int offset = OcbTextureUtils.GetMipMapOffset(texture, atlas);
        if (texture.width >> offset != atlas.width || texture.height >> offset != atlas.height)
            return string.Format("it is {0}x{1}, but must be {2}x{3}.", texture.width, texture.height,
                atlas.width << quality, atlas.height << quality);
        if (texture.mipmapCount - offset < atlas.mipmapCount)
            return string.Format("it has {0} mip levels, but needs {1}.",
                texture.mipmapCount, atlas.mipmapCount + offset);
        GraphicsFormat format = GraphicsFormatUtility.GetLinearFormat(texture.graphicsFormat);
        if (converted ? !SystemInfo.IsFormatSupported(format, FormatUsage.Sample)
            : format != GraphicsFormatUtility.GetLinearFormat(atlas.graphicsFormat))
            return string.Format("its format is {0}, but must be {1}.", FormatName(texture), FormatName(atlas));
        return null;
    }

    // Starts at the mods folder, if the path is inside of one
    public static string ShortPath(string path)
    {
        path = path.Replace('\\', '/');
        int index = path.LastIndexOf("/Mods/", StringComparison.OrdinalIgnoreCase);
        return index < 0 ? path : path.Substring(index + 1);
    }

    public static string FormatName(Texture texture)
    {
        TextureFormat format = texture is Texture2D tex ? tex.format : ((Texture2DArray)texture).format;
        return format == TextureFormat.DXT1 ? "DXT1/BC1" : format == TextureFormat.DXT5 ? "DXT5/BC3" : format.ToString();
    }

    // ####################################################################
    // Optional report for modders
    // ####################################################################

    /// <summary>Reports usable textures that could be better, grouped by problem and bundle.</summary>
    public static void Report(IEnumerable<TextureConfig> configs, params Texture2DArray[] atlas)
    {
        if (!Trace) return;
        var found = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        for (int channel = 0; channel < atlas.Length; channel++)
        {
            bool converted = channel == 1 && convertsNormals;
            foreach (TextureConfig config in configs)
            {
                TextureAssetUrl source = GetSource(config, channel);
                if (source == null || IsUnusable(config, channel)) continue;
                for (int i = 0; i < source.Assets.Length; i++)
                    foreach (string hint in FindHints(source, i, channel, atlas[channel], converted))
                    {
                        string key = (source.Path.IsBundle ? ShortPath(source.Path.BundlePath) : "Image files") +
                            ": " + Channels[channel] + " " + hint;
                        if (!found.TryGetValue(key, out SortedSet<string> assets))
                            found.Add(key, assets = new SortedSet<string>(StringComparer.OrdinalIgnoreCase));
                        assets.Add(ShortPath(source.Assets[i]));
                    }
            }
        }
        foreach (var entry in found)
        {
            var examples = new List<string>();
            foreach (string asset in entry.Value)
                if (examples.Count < MaxExamples) examples.Add(asset);
            Log.Warning("[OcbCustomTextures] {0} ({1} texture{2}: {3}{4})", entry.Key, entry.Value.Count,
                entry.Value.Count == 1 ? "" : "s",
                string.Join(", ", examples), entry.Value.Count > examples.Count ? ", ..." : "");
        }
        Log.Out("[OcbCustomTextures] Block paint texture check found {0} kinds of problems.", found.Count);
    }

    public static IEnumerable<string> FindHints(TextureAssetUrl source, int index, int channel,
        Texture2DArray atlas, bool converted)
    {
        int quality = OcbTextureUtils.GetMipMapOffset();
        int width = atlas.width << quality, height = atlas.height << quality;
        if (!source.Path.IsBundle)
        {
            string asset = source.Assets[index];
            if (IsGenerated(asset)) yield break;
            yield return "is an image file, which loads slower than a bundle";
            if (TextureAssetUrl.TryReadImageDimensions(asset, out int w, out int h) && (w != width || h != height))
                yield return string.Format("is {0}x{1} and gets resized, use {2}x{3}", w, h, width, height);
            yield break;
        }
        Texture texture = OcbTextureUtils.LoadTextureSource(source, index, channel == 1, out int _);
        if (texture.width != width || texture.height != height)
            yield return string.Format("is {0}x{1} and only works at the current texture quality, use {2}x{3}",
                texture.width, texture.height, width, height);
        if (texture.isReadable)
            yield return "has Read/Write enabled, which wastes memory";
        // The data is copied as it is, so this does not change how it looks
        bool srgb = GraphicsFormatUtility.IsSRGBFormat(texture.graphicsFormat);
        if (channel == 1 && srgb) yield return "is imported as sRGB, should be linear";
        else if (channel != 1 && !srgb) yield return "is imported as linear, should be sRGB";
        if (!converted) yield break;
        string format = FormatName(texture);
        if (texture is Texture2D normal && normal.format == TextureFormat.DXT1)
            yield return "is " + format + ", which is too coarse for normals, use BC5";
        else if (texture is Texture2D packed && packed.format == TextureFormat.DXT5)
            yield return "is " + format + ", BC5 keeps more detail at the same size";
    }
}
