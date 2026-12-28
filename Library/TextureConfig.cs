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
    public readonly int Length;

    // ####################################################################
    // ####################################################################

    public TextureConfig(XElement xml, DynamicProperties props, bool grass = false)
    {

        Props = props;

        tiling = new UVRectTiling();

        if (!xml.HasAttribute("id") || string.IsNullOrWhiteSpace(xml.GetAttribute("id")))
            throw new ArgumentException("Mandatory attribute `id` must not be empty.", nameof(xml));
        if (!props.Contains("Albedo") && !props.Contains("Diffuse")) throw new Exception("Mandatory property `Albedo` missing");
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
        this.Albedo = new TextureAssetUrl(Albedo);
        this.Length = this.Albedo.Assets.Length;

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

        if (this.Normal != null && this.Normal.Assets.Length != this.Length)
            throw new Exception("Amount of normal maps different than albedo maps!");
        if (packedUrl != null && packedUrl.Assets.Length != this.Length)
            throw new Exception("Amount of " + packedName + " maps different than albedo maps!");

        tiling.index = -1;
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

