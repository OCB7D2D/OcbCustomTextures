# Preparing block-paint textures

Part of the guide to [custom block-paint textures](paint-textures.md).

- [Export the bundle](#export-the-bundle)
- [Use image files](#use-image-files)
- [Check your textures](#check-your-textures)
- [Pack the MOER map](#pack-the-moer-map)
- [Generate a uniform map (experimental)](#generate-a-uniform-map-experimental)

The game copies textures into block-paint `Texture2DArray` banks. Each source
tile must match the corresponding vanilla array’s dimensions and mip levels at
full quality (normally 512 × 512). Match filtering, wrapping, anisotropy, and
mip bias as well. The in-game texture-quality setting selects existing mip
levels; it does not create new source files.

| Channel | Recommended format | Important details |
| --- | --- | --- |
| Albedo | DXT1 / BC1 | Opaque RGB; no alpha channel. |
| Normal | BC5 | X in red and Y in green, imported as linear. Needs the BC5 conversion of this mod, see [normal maps](paint-normals.md); without it only BC3 works. The vanilla DXTnm / BC3 format (Y in green, X in alpha) always works, but stores Y less precisely at the same size. Other sampleable formats can be used when X is red multiplied by alpha and Y is green. |
| MOER | DXT5 / BC3 | Four channels; see the [packing guide](#pack-the-moer-map). |

Unity may choose DXT1 for a MOER image with fully opaque alpha, but the
game expects DXT5/BC3. Set the compression format explicitly or use a nearly
opaque roughness value such as 254. With **Compression** set to **High
Quality**, Unity chooses BC7, which can't be used either; keep **Normal
Quality**. Disable albedo transparency when the
texture has no alpha. Use [AssetStudio](https://github.com/Perfare/AssetStudio)
to inspect the formats in the exported bundle; textures with a wrong format are
not used, see [Check your textures](#check-your-textures).

Use these import settings for Albedo (left) and Normal maps (right). Leave
**Read/Write** disabled, as it only wastes memory. MOER maps use the settings of
the Albedo, but set **Alpha Source** to **Input Texture Alpha**, as the alpha
channel stores the roughness:

![Unity texture settings](../Screens/unity-paint-texture-settings.png)

Unity imports normal maps as DXTnm by default, so select BC5 in the platform
override. The override has its own **Max Size**, which must be 512 too; the one
on the **Default** tab is ignored then. If Unity does not pick DXT5/BC3 for a
MOER map, select it in the same place:

![Platform override with BC5 for normal
maps](../Screens/unity-export-overrule-moer.png)

## Export the bundle

Use the Unity version of the game to build the bundle; for V3.4 this is
2022.3.62f2. The [Unity Asset
Exporter](https://github.com/OCB7D2D/UnityAssetExporter) builds it with one
click:

1. Open **Window > Package Manager**, choose **Add package from git URL** and
   enter `https://github.com/OCB7D2D/UnityAssetExporter.git#upm@master`.
2. Create the bundle settings with **Assets > Create > Unity3D Bundle**.
3. Add your textures to **Objects**. To export whole folders, add the folders and
   enable **Include assets from folders**.
4. Select the `.unity3d` file in the `Resources` folder of your mod with **Set
   unity3d resource path**.
5. Press **Export unity3d resource**, and again after each change to a texture or
   its import settings.

The target platforms and shader stripping only matter for bundles with shaders:

![Unity Asset Exporter with the textures of the demo
pack](../Screens/unity-bundle-exporter.png)

The part after the `?` in the configuration is the path of the texture in the
Unity project, in lower case and with its file extension: `Assets/Cedar_MOER.png`
becomes `assets/cedar_moer.png`.

AssetStudio shows the size and format of each texture in the bundle. The Albedo
should be 512 × 512 and DXT1:

![AssetStudio with an Albedo in DXT1](../Screens/asset-studio-paint-albedo.png)

The Normal map should be BC5. It looks red and green, as BC5 only stores X and Y:

![AssetStudio with a Normal map in
BC5](../Screens/asset-studio-paint-normal.png)

The MOER map should be DXT5. It is mostly green for materials that are neither
metallic nor emissive; the blue cracks are the glowing parts of this lava:

![AssetStudio with a MOER map in DXT5](../Screens/asset-studio-paint-moer.png)

## Use image files

You can also use PNG and JPG files without a bundle, for example to try out a
texture. Write the path without the leading `#`:

```xml
<property name="Albedo" value="@modfolder(MyPaintPack):Resources/cedar_albedo.png"/>
```

The mod scales and compresses the files on every world load, so prefer a bundle
for a pack you release. A bundle loads faster and usually looks better.

- [Multi-tile paints](paint-textures.md#multi-tile-paints) work with one large
  image or a list of files. In a list, files without `@modfolder` are looked up in
  the mod of the first one that has it.
- The images can have any size. The log shows a warning if one has to be enlarged,
  which makes it blurry, or stretched because it is not square.
- A large image is only cut if its tiles are square: 1024 × 512 pixels fit
  2 × 1 tiles, but not 2 × 2.
- `ct load texture <id>` loads changed files again while the game is running.

## Check your textures

A texture that can't be used does not stop the world from loading. The log names
the paint, the texture and the reason, for example a wrong size or format. The
paint then shows the missing-paint symbol for its Albedo, or a default Normal or
MOER map. Replaced game textures keep their original instead.

![Two working paints and the missing-paint symbol between
them](../Screens/paint-missing-symbol.jpg)

For example, the log shows:

```text
[OcbCustomTextures] Block paint 'lava_006' can't use its normal texture 'assets/lava_006_normal.jpg': it is 256x256, but must be 512x512.
```

You can fix and reload textures without restarting: run `ct load texture <id>
unload` before replacing a bundle, and `ct load texture <id>` afterwards, see
the [console command guide](console-commands.md).

To also report textures that work, but could be better, add this while you are
developing a pack:

```xml
<configs>
	<append xpath="/paints">
		<trace-textures value="true"/>
	</append>
</configs>
```

Each world load then logs one warning per problem and bundle, with the number of
affected textures and some examples. It reports image files and their size,
textures that are larger than needed or only fit the current texture quality, Read/Write enabled, a wrong
color space, normal maps in a less precise format than BC5, and tiles of a texture
array that no paint uses. Remove the element again before you release the pack.

## Pack the MOER map

The `MOER` property (formerly `Specular`) takes a packed material map, named
after the values in its RGBA channels:

| Channel | Data |
| --- | --- |
| Red | Metallic |
| Green | Ambient occlusion |
| Blue | Emission |
| Alpha | Roughness |

![Albedo of a lava texture and the four channels of its MOER
map](../Screens/paint-moer-channels.png)

Use DXT5/BC3 and sRGB. The blue channel modulates the Albedo for emission;
there is no separate emission texture, so combine any emissive color with the
Albedo, like the orange cracks of the lava above. A missing MOER map uses the
default fallback. In the game, only the cracks glow in the dark:

![The lava paint by day and at night](../Screens/paint-lava-day-night.jpg)

Bright green means that the surface receives the full ambient light; black
means none. Do not leave the green channel black: surfaces without direct
sunlight then turn completely dark, as in the lower half of this comparison:

![The same block with an occlusion of 1.0 above and 0.0
below](../Screens/ao-example.jpg)

You can create the packed map in an image editor or use the [Unity Texture
Channel Packer](https://github.com/OCB7D2D/UnityTextureChannelPacker). Each
channel can use an image or a fixed value. This lava uses a fixed low value for
metallic, and one grayscale image each for occlusion, emission and roughness:

![Texture Channel Packer options](../Screens/unity-channel-packer-01.png)

## Generate a uniform map (experimental)

For quick testing, a texture property can use
`width:height:red:green:blue:alpha` instead of an image path, with colors from 0
to 1 and an optional alpha. For example, `512:512:0.05:0.8:0:0.975` creates a
MOER map for a dull surface.
This is a runtime convenience, not recommended for production packs; generate
and bundle the map instead. Generated normal maps use linear color space, while
Albedo and MOER maps use sRGB.
