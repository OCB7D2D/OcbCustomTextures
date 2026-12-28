using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Linq;

/// <summary>
/// Parses and resolves per-paint normal blur, strength, and mip-floor settings
/// against the atlas mosaic layout used by conversion and shader sampling.
/// </summary>
internal static class PaintNormalTreatment
{
    /// <summary>Normalized treatment parameters resolved for one paint mosaic.</summary>
    internal sealed class Settings
    {
        internal string Id;
        internal float Blur;
        internal float Strength;
        internal float MipFloor;
        internal bool ApplyTreatment;
        internal bool FromOpaque;
    }

    private static readonly List<Settings> definitions = new List<Settings>();
    private static readonly Dictionary<int, Settings> mosaics = new Dictionary<int, Settings>();
    internal static bool Configured => definitions.Exists(settings => settings.ApplyTreatment);

    internal static void Reset()
    {
        definitions.Clear();
        mosaics.Clear();
    }

    internal static void Parse(XElement root)
    {
        Reset();
        foreach (XElement element in root.Elements("opaque-normal-treatment"))
        {
            string id = (string)element.Attribute("id");
            string blur = (string)element.Attribute("blur");
            string strength = (string)element.Attribute("strength");
            string mipFloor = (string)element.Attribute("mip-floor");
            float parsedMipFloor = 0f;
            if (string.IsNullOrWhiteSpace(id) ||
                !float.TryParse(blur, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedBlur) ||
                float.IsNaN(parsedBlur) || float.IsInfinity(parsedBlur) || parsedBlur < 0 || parsedBlur > 32 ||
                !float.TryParse(strength, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsedStrength) ||
                float.IsNaN(parsedStrength) || float.IsInfinity(parsedStrength) || parsedStrength < 0 || parsedStrength > 1 ||
                (mipFloor != null && (!float.TryParse(mipFloor, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedMipFloor) ||
                    float.IsNaN(parsedMipFloor) || float.IsInfinity(parsedMipFloor) || parsedMipFloor < 0 || parsedMipFloor > 32)))
                throw new InvalidOperationException("Block paint normal treatment requires an id, blur from 0 to 32, strength from 0 to 1, and mip-floor from 0 to 32.");
            definitions.Add(new Settings { Id = id, Blur = parsedBlur, Strength = parsedStrength, MipFloor = parsedMipFloor, ApplyTreatment = true });
        }
    }

    internal static void ParseOpaque(XElement element, DynamicProperties props)
    {
        string id = (string)element.Attribute("id");
        definitions.RemoveAll(settings => settings.FromOpaque &&
            string.Equals(settings.Id, id, StringComparison.Ordinal));
        bool hasBlur = props.Values.TryGetValue("NormalBlur", out string blur);
        bool hasStrength = props.Values.TryGetValue("NormalStrength", out string strength);
        bool hasMipFloor = props.Values.TryGetValue("NormalMipFloor", out string mipFloor);
        if (!hasBlur && !hasStrength && !hasMipFloor) return;

        float parsedBlur = 0f, parsedStrength = 1f, parsedMipFloor = 0f;
        if (string.IsNullOrWhiteSpace(id) ||
            (hasBlur && (!float.TryParse(blur, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedBlur) ||
                float.IsNaN(parsedBlur) || float.IsInfinity(parsedBlur) || parsedBlur < 0 || parsedBlur > 32)) ||
            (hasStrength && (!float.TryParse(strength, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedStrength) ||
                float.IsNaN(parsedStrength) || float.IsInfinity(parsedStrength) || parsedStrength < 0 || parsedStrength > 1)) ||
            (hasMipFloor && (!float.TryParse(mipFloor, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedMipFloor) ||
                float.IsNaN(parsedMipFloor) || float.IsInfinity(parsedMipFloor) || parsedMipFloor < 0 || parsedMipFloor > 32)))
            throw new InvalidOperationException("Block paint normal treatment requires an id, NormalBlur from 0 to 32, NormalStrength from 0 to 1, and NormalMipFloor from 0 to 32.");
        definitions.Add(new Settings
        {
            Id = id,
            Blur = parsedBlur,
            Strength = parsedStrength,
            MipFloor = parsedMipFloor,
            ApplyTreatment = hasBlur || hasStrength,
            FromOpaque = true
        });
    }

    internal static bool IsTreatmentOnly(XElement element, DynamicProperties props)
    {
        if (props.Contains("Albedo") || props.Contains("Diffuse") || props.Contains("Normal") ||
            props.Contains("MOER") || props.Contains("Specular") ||
            (!props.Contains("NormalBlur") && !props.Contains("NormalStrength") && !props.Contains("NormalMipFloor")) ||
            !int.TryParse((string)element.Attribute("id"), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            return false;

        foreach (var property in props.Values)
            if (property.Key != "NormalBlur" && property.Key != "NormalStrength" && property.Key != "NormalMipFloor")
                throw new InvalidOperationException("Treatment-only block paint entries cannot specify property " + property.Key + ".");
        foreach (XAttribute attribute in element.Attributes())
            if (attribute.Name != "id")
                throw new InvalidOperationException("Treatment-only block paint entries cannot specify attribute " + attribute.Name + ".");
        return true;
    }

    /// <summary>Resolves configured paint IDs to their atlas mosaic layouts.</summary>
    /// <param name="mesh">The loaded mesh and its texture atlas.</param>
    internal static void Resolve(MeshDescription mesh)
    {
        mosaics.Clear();
        foreach (Settings settings in definitions)
        {
            int index;
            if (!int.TryParse(settings.Id, NumberStyles.None, CultureInfo.InvariantCulture, out index))
            {
                index = -1;
                foreach (TextureConfig config in PaintTextures.ConfiguredTextures)
                    if (string.Equals(config.ID, settings.Id, StringComparison.Ordinal))
                    {
                        index = config.tiling.index;
                        break;
                    }
                if (index < 0)
                    throw new InvalidOperationException("Unknown block paint normal treatment paint: " + settings.Id);
                CustomTexturesReload.Mosaic bySlice = CustomTexturesReload.GetMosaic(mesh, index, false);
                Add(bySlice, settings);
            }
            else Add(CustomTexturesReload.GetMosaic(mesh, index), settings);
        }
    }

    private static void Add(CustomTexturesReload.Mosaic mosaic, Settings settings)
    {
        if (mosaics.TryGetValue(mosaic.First, out Settings previous))
        {
            if (!string.Equals(previous.Id, settings.Id, StringComparison.Ordinal))
                throw new InvalidOperationException("Duplicate block paint normal treatment for mosaic " + mosaic.First + ".");
            mosaics[mosaic.First] = settings;
            return;
        }
        mosaics.Add(mosaic.First, settings);
    }

    internal static Settings Get(int first)
        => mosaics.TryGetValue(first, out Settings settings) ? settings : null;

    internal static Settings GetTreatment(int first)
    {
        Settings settings = Get(first);
        return settings != null && settings.ApplyTreatment ? settings : null;
    }
}
