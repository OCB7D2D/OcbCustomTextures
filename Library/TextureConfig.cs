using System;
using System.Globalization;
using System.Xml.Linq;
using UnityEngine;


// ####################################################################
// A structure holding all the info for custom block textures
// ####################################################################

public class TextureConfig
{

    // ####################################################################
    // ####################################################################

    // Identifier name or integer
    // To create new or overwrite
    public string ID;

    // Name to be shown in the UI
    // Key into the translation CSV
    public string Name;

    // Paint cost only usefull for block paints
    // Just ignored for any other mesh type
    public int PaintCost = 1;

    // Define a sort order (unused by vanilla)
    // You can basically only prepend or append
    // Initialization copied from vanilla
    public int SortIndex = byte.MaxValue;

    // Hide paint option for user painting
    // Does nothing in editor or CM mode
    public bool Hidden = false;

    // Same applies to paint groups
    // Default by us, vanilla is null
    public string Group;

    // The accociated propertes
    // Not really used I believe
    public DynamicProperties Props;

    // Hold the atlas UV mapping info
    public UVRectTiling tiling;

    // Hold custom texture configs
    public TextureAssetUrl Albedo;
    public TextureAssetUrl Normal;
    // Packed material maps, `Specular` is the legacy name for both
    public TextureAssetUrl MOER; // Only for block paints
    public TextureAssetUrl AOST; // Only for grass

    // Number of texture slots (for block paints)
    // Some mesh atlases support texture tiling
    // Can be used to basically get 1k textures
    public int Length;

    // Replaces a game texture, and keeps the channels it does not specify
    public readonly bool IsOverride;

    // Whether `w` or `h` are given
    public readonly bool HasSize;

    // ####################################################################
    // ####################################################################

    // Only the size of an existing texture
    public TextureConfig(UVRectTiling texture) => tiling = texture;

    public TextureConfig(XElement xml, DynamicProperties props, bool grass = false)
    {

        Props = props;

        tiling = new UVRectTiling();

        if (!xml.HasAttribute("id") || string.IsNullOrWhiteSpace(xml.GetAttribute("id")))
            throw new ArgumentException("Mandatory attribute `id` must not be empty.", nameof(xml));
        // Numeric block paint IDs can replace single channels of a game texture
        IsOverride = !grass && long.TryParse(xml.GetAttribute("id"), NumberStyles.Integer, CultureInfo.InvariantCulture, out long _);
        bool albedo = props.Contains("Albedo") || props.Contains("Diffuse");
        if (IsOverride && !albedo && !props.Contains("Normal") && !props.Contains("MOER") && !props.Contains("Specular"))
            throw new Exception("Block paint '" + xml.GetAttribute("id") + "' needs an `Albedo`, `Normal` or `MOER` property");
        if (!IsOverride && !albedo) throw new Exception("Mandatory property `Albedo` missing");
        // if (!props.Contains("Normal")) throw new Exception("Mandatory property `Normal` missing");
        // if (!props.Contains("Material")) throw new Exception("Mandatory property `Material` missing");

        // Our ID as string or numeric
        // String means add new textures
        // Numeric means overwrite existing
        ID = xml.GetAttribute("id");
        Name = xml.GetAttribute("name");
        if (string.IsNullOrWhiteSpace(Name)) Name = ID;

        // Copied from `CreateBlockTextures`
        props.ParseString("Group", ref Group);
        props.ParseInt("PaintCost", ref PaintCost);
        props.ParseBool("Hidden", ref Hidden);
        props.ParseInt("SortIndex", ref SortIndex);

        if (!TryParseFiniteFloat(xml, "x", 0f, out float uvX) ||
            !TryParseFiniteFloat(xml, "y", 0f, out float uvY) ||
            !TryParseFiniteFloat(xml, "w", 1f, out float uvWidth) ||
            !TryParseFiniteFloat(xml, "h", 1f, out float uvHeight))
            throw new ArgumentException("Block paint texture UV coordinates must be finite numbers.", ID);
        if (uvWidth <= 0f || uvHeight <= 0f)
            throw new ArgumentException("Block paint texture UV width and height must be greater than zero.", ID);
        if (!TryParsePositiveInt(xml, "blockw", 1, out int blockW) ||
            !TryParsePositiveInt(xml, "blockh", 1, out int blockH))
            throw new ArgumentException("Block paint texture blockw and blockh must be positive integers.", ID);
        HasSize = xml.HasAttribute("w") || xml.HasAttribute("h");
        tiling.uv = new Rect(uvX, uvY, uvWidth, uvHeight);
        tiling.blockW = blockW;
        tiling.blockH = blockH;

        tiling.material = !props.Contains("Material") ? null :
            MaterialBlock.fromString(props.GetString("Material"));
        tiling.bSwitchUV = props.Contains("SwitchUV") ?
            props.GetBool("SwitchUV") : false;
        tiling.bGlobalUV = props.Contains("GlobalUV") ?
            props.GetBool("GlobalUV") : false;

        tiling.textureName = Name;

        tiling.color = !props.Contains("Color") ? Color.white :
             StringParsers.ParseColor(props.GetString("Color"));
        
        string Albedo = props.Contains("Albedo") ?
            props.GetString("Albedo") : props.GetString("Diffuse");
        if (albedo) this.Albedo = new TextureAssetUrl(Albedo);

        string Normal = props.Contains("Normal") ?
            props.GetString("Normal") : null;
        if (Normal == null) this.Normal = null;
        else this.Normal = new TextureAssetUrl(Normal);

        string packedName = grass ? "AOST" : "MOER";
        string packed = props.Contains(packedName) ? props.GetString(packedName) :
            props.Contains("Specular") ? props.GetString("Specular") : null;
        TextureAssetUrl packedUrl = packed == null ? null : new TextureAssetUrl(packed);
        if (grass) AOST = packedUrl;
        else MOER = packedUrl;

        // The size of a game texture is only known once its atlas is
        if (!IsOverride) SetTiles(!grass && TryGetMosaicSize(out int columns, out int rows)
            ? new Vector2Int(columns, rows) : Vector2Int.zero);

        tiling.index = -1;
    }

    /// <summary>Lets single entries stand for all tiles, and checks that all channels have the same amount.</summary>
    /// <param name="size">The columns and rows of the paint, or zero if they are not known.</param>
    public void SetTiles(Vector2Int size)
    {
        TextureAssetUrl[] sources = { Albedo, Normal, MOER ?? AOST };
        Length = 0;
        foreach (TextureAssetUrl source in sources)
        {
            if (source == null) continue;
            source.ExpandTiles(size.x, size.y);
            Length = Math.Max(Length, source.Assets.Length);
        }
        string[] names = { "albedo", "normal", AOST != null ? "AOST" : "MOER" };
        for (int i = 0; i < sources.Length; i++)
            if (sources[i] != null && sources[i].Assets.Length != Length)
                throw new InvalidOperationException(string.Format("Texture '{0}' has {1} {2} maps, but {3} in another channel.",
                    ID, sources[i].Assets.Length, names[i], Length));
    }

    // Texture arrays can't have more slices than this
    public const int MaxMosaicTiles = 2048;

    /// <summary>Gets the tiles of the mosaic, unless its size is not a whole number of tiles.</summary>
    public bool TryGetMosaicSize(out int columns, out int rows)
    {
        columns = rows = 0;
        double width = Math.Round(tiling.uv.width), height = Math.Round(tiling.uv.height);
        if (width < 1 || height < 1 || width * height > MaxMosaicTiles ||
            Math.Abs(tiling.uv.width - width) > 0.001 ||
            Math.Abs(tiling.uv.height - height) > 0.001) return false;
        columns = (int)width;
        rows = (int)height;
        return true;
    }

    private static bool TryParseFiniteFloat(XElement xml, string attribute,
        float fallback, out float value)
    {
        if (!xml.HasAttribute(attribute))
        {
            value = fallback;
            return true;
        }
        return float.TryParse(xml.GetAttribute(attribute), NumberStyles.Float,
            CultureInfo.InvariantCulture, out value) &&
            !float.IsNaN(value) && !float.IsInfinity(value);
    }

    private static bool TryParsePositiveInt(XElement xml, string attribute,
        int fallback, out int value)
    {
        if (!xml.HasAttribute(attribute))
        {
            value = fallback;
            return true;
        }
        return int.TryParse(xml.GetAttribute(attribute), NumberStyles.Integer,
            CultureInfo.InvariantCulture, out value) && value > 0;
    }

    // ####################################################################
    // ####################################################################

}

