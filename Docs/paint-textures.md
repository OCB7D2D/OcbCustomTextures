# Custom block-paint textures

This guide is for modders who want to add or replace block-paint textures with
OCB Custom Textures. The core mod is a framework; install it alongside the
paint pack that uses it. For a complete sample pack, see
[OcbCustomTexturesPaints](https://github.com/OCB7D2D/OcbCustomTexturesPaints).

## Add a paint

Add an `<opaque>` entry to `Config/painting.xml` in your pack. Use a stable,
named `id` for a new paint. The name is saved in each world’s paint mapping, so
keep it unchanged between pack updates and do not reuse an ID for a different
paint. Later `<opaque>` definitions with the same exact ID replace earlier
settings. Different numeric spellings that resolve to one ID remain invalid;
named IDs should use a distinctive prefix.

```xml
<configs>
	<append xpath="/paints">
		<opaque id="my_pack_cedar" name="txName_my_pack_cedar">
			<property name="Albedo" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/cedar_albedo.png"/>
			<property name="Normal" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/cedar_normal.png"/>
			<property name="MOER" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/cedar_moer.png"/>
			<property name="PaintCost" value="1"/>
		</opaque>
	</append>
</configs>
```

Replace `MyPaintPack` with your mod folder name and use the exact asset paths
in your bundle. `Albedo` is required. `Normal` and `MOER` are recommended;
if omitted, the game uses the core mod’s fallback textures. Standalone PNG file
paths are also supported for paint channels, but bundling images is recommended
for a distributable pack. The old property names `Diffuse` and `Specular` are
still accepted, but `Albedo` and `MOER` are preferred and take precedence if
both are present. Versions before 1.1.0 only know `Specular` and ignore `MOER`.

A block can refer to the named paint in `Config/blocks.xml`:

```xml
<block name="my_pack_cedar_block">
	<property name="Texture" value="my_pack_cedar"/>
</block>
```

To replace an existing atlas texture instead of adding a named paint, use its
numeric texture ID as the `<opaque id>` (for example, `65` for the Plywood
texture). Use `ct uvs opaque` to inspect atlas IDs; see the [console command
guide](console-commands.md).

### Multi-tile paints

At full quality, each tile is 512 × 512 pixels. A paint can span a rectangular
grid of tiles for a larger, higher-resolution surface. Split each channel into
one image per tile and list the assets in top-to-bottom, left-to-right order,
separated by commas. Keep the number and order of entries the same in every
channel. For a named paint with integer grid dimensions, the number of images
must equal `w` × `h`. For four tiles, set `w="2" h="2"` and provide four
Albedo, Normal, and MOER images:

```xml
<opaque id="my_pack_large_stone" w="2" h="2">
	<property name="Albedo" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/stone_00.png,assets/stone_01.png,assets/stone_10.png,assets/stone_11.png"/>
	<property name="Normal" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/stone_n00.png,assets/stone_n01.png,assets/stone_n10.png,assets/stone_n11.png"/>
	<property name="MOER" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/stone_m00.png,assets/stone_m01.png,assets/stone_m10.png,assets/stone_m11.png"/>
</opaque>
```

`x` and `y` offset the UV rectangle; `w` and `h` set its width and height. They
default to `0`, `0`, `1`, and `1`. `blockw` and `blockh` are positive integer
block dimensions and default to `1`. Omit these attributes for a single-tile
paint unless your block layout needs different UV dimensions.

### Other paint options

These optional `<opaque>` attributes and properties control the paint’s display
and placement:

- `name`: localization key for the paint name; defaults to `id`.
- `PaintCost`: crafting cost; defaults to `1`.
- `Hidden`: hide the paint from normal selection; this does not hide it in
  the editor or Creative Mode.
- `Group` and `SortIndex`: organize and order the paint in the UI.
- `GlobalUV`: control whether the texture follows the block’s local UV
  orientation.
- `SwitchUV`: swap the U and V axes when the game maps the texture.

The framework supports block-paint IDs from 1 through 1023; ID 0 remains
reserved for unpainted faces. Named custom paint IDs are persisted per world
and synchronized with joining clients, so keep each name stable. Prefab exports
also contain a `.paints.nim` sidecar that maps numeric paint IDs to those stable
names; loading the prefab re-maps custom paints to the destination world or
prefab-editor mapping. If no ID is left for a paint, the log names it, its faces
are unpainted, and the prefab can't be saved, so the paint isn't lost. The prefab
editor also refuses to load a prefab with a damaged sidecar. The prefab editor
and prefab playtesting share their own persistent mapping in `Saves/Empty/PrefabEditor/paintmappings.nim`. Removed
paints keep their ID reserved and render with a generated red prohibition symbol
rather than having
that ID silently reassigned. High IDs also work with `ImposterExchange` texture
overrides in prefab and runtime imposter generation. Prefab files store numeric
paint IDs without the world mapping, so verify IDs or repaint affected faces
when moving prefabs between worlds. Existing world paint data retains its
original encoding until changed. If a world or editor has no
`paintmappings.nim` mapping file, current paint definitions seed it;
assignments that were already lost before migration cannot be reconstructed.
Local mapping files are replaced atomically; managed save storage uses a staged
copy because it does not expose atomic replacement. An interrupted mapping save
may leave `paintmappings.nim.tmp`; preserve it and any `.bak` file during
recovery, then remove the `.tmp` file before retrying. Back up the world before
changing old paint definitions. If a save reports missing extended-paint data,
restore the affected chunk from a backup.

Prefab-editor saves and browser property saves are staged before replacing
files. Recovery directories named `.ocb-prefab-save-*` are excluded from prefab
searches. An unfinished transaction blocks loading or saving its prefab; the
log identifies the directory. Preserve that directory and the prefab files
before recovery. If `.ocb-status` contains `committed`, the new files were
installed; if it contains `rolled-back`, the originals were restored. Without
either status, a complete `.ocb-manifest` (or `manifest.xml` in older journals)
lists each destination and whether it `existed` before the save. A journal
manifest has a `prefab-save` root and a `target` matching the prefab name; do
not mistake the prefab's own XML for a manifest. Restore each existing file
from its matching `.ocb-backup`, and remove each listed destination that did
not previously exist; then move the recovery directory out of the prefab tree
before retrying. If the manifest is missing or incomplete, promotion had not
started for journaled saves; verify the originals before moving the directory.
Older recovery directories without an `.ocb-intent` marker have no reliable
transaction state and require manual inspection. Keep separate backups:
recovery files do not guarantee protection against storage failure or power
loss. Commands that replace or clear the current prefab refuse to discard
unsaved edits; save them first or use the editor's save/discard prompt.
Imposter generation requires the current prefab to be saved or its edits
discarded first; selecting “Don't Save” in the imposter prompt does not discard
them. Interrupted generation and console conversion or simplification may leave
simplified blocks in the editor; these are marked unsaved and should be
reviewed before saving. Reloading discards unsaved edits. External XML changes
to the loaded prefab are not applied while it has unsaved edits; save or
discard those edits before changing its XML externally.

## Texture preparation

The game copies textures into block-paint `Texture2DArray` banks. Each source
tile must match the corresponding vanilla array’s dimensions and mip levels at
full quality (normally 512 × 512). Match filtering, wrapping, anisotropy, and
mip bias as well. The in-game texture-quality setting selects existing mip
levels; it does not create new source files.

| Channel | Recommended format | Important details |
| --- | --- | --- |
| Albedo | DXT1 / BC1 | Opaque RGB; no alpha channel. |
| Normal | BC5 | X in red and Y in green, imported as linear. Needs the BC5 conversion of this mod, see [below](#normal-conversion-and-smoothing); without it only BC3 works. The vanilla DXTnm / BC3 format (Y in green, X in alpha) always works, but stores Y less precisely at the same size. Other sampleable formats can be used when X is red multiplied by alpha and Y is green. |
| MOER | DXT5 / BC3 | Four channels; see the packing guide below. |

Unity may choose DXT1 for a MOER image with fully opaque alpha, but the
game expects DXT5/BC3. Set the compression format explicitly or use a nearly
opaque roughness value such as 254. Disable albedo transparency when the
texture has no alpha. Use [AssetStudio](https://github.com/Perfare/AssetStudio)
to inspect the formats in the exported bundle; incorrect formats can cause copy
errors or visual artifacts.

![Unity texture settings](../Screens/unity-paint-texture-settings.png)

![Overrule MOER export
settings](../Screens/unity-export-overrule-moer.png)

![AssetStudio paint albedo](../Screens/asset-studio-paint-albedo.png)

![AssetStudio paint normal](../Screens/asset-studio-paint-normal.png)

### Check your textures

A texture that can't be used does not stop the world from loading. The log names
the paint, the texture and the reason, for example a wrong size or format. The
paint then shows the missing-paint symbol for its Albedo, or a default Normal or
MOER map. Replaced game textures keep their original instead. Only damaged
image files still stop the world from loading.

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
textures that only fit the current texture quality, Read/Write enabled, a wrong
color space, and normal maps in a less precise format than BC5.

### Pack the MOER map

The `MOER` property (formerly `Specular`) takes a packed material map, named
after the values in its RGBA channels:

| Channel | Data |
| --- | --- |
| Red | Metallic |
| Green | Ambient occlusion |
| Blue | Emission |
| Alpha | Roughness |

Use DXT5/BC3 and sRGB. The blue channel modulates the Albedo for emission;
there is no separate emission texture, so combine any emissive color with the
Albedo. A missing MOER map uses the default fallback. Most materials need
some ambient occlusion; an all-black map may look too dark.

![Texture Channel Packer options](../Screens/unity-channel-packer-01.png)

You can create the packed map in an image editor or use the [Unity Texture
Channel Packer](https://github.com/OCB7D2D/UnityTextureChannelPacker).

### Generate a uniform map (experimental)

For quick testing, a texture property can use
`width:height:red:green:blue:alpha` instead of an image path. For example,
`512:512:0:0:0:1` creates an opaque black MOER map, while
`512:512:0.05:0.8:0:0.975` creates a dull surface. This is a runtime
convenience, not recommended for production packs; generate and bundle the map
instead. Generated normal maps use linear color space, while Albedo and
MOER maps use sRGB.

## Override an existing paint mosaic

To replace one or more channels of an existing block-paint texture, add an
`<opaque-texture>` entry to `Config/worldglobal.xml`. Its `id` is the atlas
texture ID shown by `ct uvs opaque`; use `slice` instead to select the mosaic’s
first array slice. Each supplied channel is one complete image containing the
mosaic’s square tiles in row-major order. Unspecified channels keep their
current textures, and duplicate definitions for one channel are errors.

```xml
<configs>
	<append xpath="/worldglobal">
		<opaque-texture id="65"
			albedo="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/plywood_albedo.png"
			normal="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/plywood_normal.png"
			moer="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/plywood_moer.png"/>
	</append>
</configs>
```

The legacy attributes `diffuse` and `specular` are also accepted. Bundle
textures and standalone images can be used. For normal overrides, import the
image as a linear default texture with X in red and Y in green (not as a Unity
Normal Map asset). Albedo and MOER sources should be sRGB. Height overrides are
not supported. Reload the world after changing override XML; image conversion
and compression happen on the main thread and can delay loading. Overrides are
reapplied when texture quality changes and take precedence over configured
`<opaque>` sources for channels they specify.

## Advanced shader and normal options

The custom block-paint shader preserves the game’s damage overlay, lighting,
and texture projection, and filters across mosaic tile boundaries. It is
enabled by default. Configure numeric float or range properties on
`<opaque-texture-shader>` in `Config/worldglobal.xml`:

```xml
<configs>
	<append xpath="/worldglobal/opaque-texture-shader">
		<property name="_Metallic" value="0.5"/>
		<property name="_Glossiness" value="0.8"/>
	</append>
</configs>
```

Use exact, underscore-prefixed shader property names and finite numbers with
`.` as the decimal separator. Only float and range properties are supported.
These values affect near and distant block-paint materials, not individual
paints. Removing an override or disabling the custom shader restores the
previous material values.

The custom shader is required when the mod allocates multiple texture banks or
converts normals to BC5. The mod can allocate up to four banks when the
graphics device’s slice limit is reached (often 2,048 slices per bank).
Additional banks and larger paint IDs consume more GPU memory; the mod logs
estimated array memory at load time. For scale, one full 2,048-slice bank at
512 × 512 with BC1 Albedo and BC3 Normal and MOER maps uses about 1.67 GiB.
Four full banks use about 6.67 GiB. These estimates exclude temporary
allocations and other textures. The shader cannot be disabled while multiple
banks or BC5 normals are active.

Shader settings from world-global configuration are applied before paint banks
are built. Disabling the shader there prevents BC5 conversion, but loading
fails if multiple banks are required.

### Normal conversion and smoothing

BC3 compression leaves blocky steps in shallow normals, which show up in
reflections on glossy paints. This is the edge of a sun reflection on polished
marble with smoothing off (left) and with the settings of the mod (right):

![Reflection on marble without and with
smoothing](../Screens/paint-normal-smoothing.png)

When supported by the graphics API and shader bundle, normal maps are converted
to BC5. BC5 uses the same 16 bytes per 4 × 4 block as BC3, but preserves the
two normal components separately. Conversion cannot recover details already
lost in a BC3 source. With smoothing enabled, a mosaic containing at least
one BC3 source is smoothed as a whole, including its tiles in other formats.
Mosaics without BC3 sources are not smoothed.

Range remapping stretches each mosaic's normal values over the full BC5
range. With smoothing enabled it applies to every mosaic. With smoothing off
it applies only to mosaics that have `NormalBlur` or `NormalStrength`, or a
source more precise than BC3 and BC5, such as a PNG file or an uncompressed
or BC7 bundle texture.

Configure the global conversion/smoothing behavior in `Config/painting.xml`. The
mod comes with these settings:

```xml
<configs>
	<prepend xpath="/paints">
		<normal-smoothing value="gpu" filter="bilateral" strength="0.8" radius="5"/>
	</prepend>
</configs>
```

`value` selects whether normals are smoothed and how the data is processed:

| Value | Smoothing | Processing |
| --- | --- | --- |
| `gpu` (default) | On | Encoded on the GPU and copied there directly |
| `cpu` | On | Encoded on the GPU and read back through the CPU |
| `off` | Off | Same path as `gpu` |

All three finish before loading continues. Use `cpu` to rule out the
direct GPU copy when troubleshooting. `gpu` falls back to it where the
graphics device cannot copy the blocks directly, including on Metal.

Without a `filter`, `gaussian` is used; `bilateral` preserves edges better but
uses more GPU work and requires the updated shader bundle. Two optional
attributes tune the filter:

| Attribute | Values | Meaning |
| --- | --- | --- |
| `strength` | `0` to `1`, `0.5` if omitted | How much of the smoothed normal is mixed in. The rest stays unfiltered, so low values leave the blocks visible. |
| `radius` | `1` to `8`; if omitted, `1` for `gaussian` and `3` for `bilateral` | Pixels read in each direction: `1` covers 3 × 3 pixels, `3` covers 7 × 7 and `8` covers 17 × 17. |

High values also remove very fine relief, such as the grain of plaster; lower
them to keep it. Prefer `bilateral` for high values, as `gaussian` blurs edges
like brick joints too. To smooth only a few paints more strongly, use
`NormalBlur` instead, see below.

The same reflection with other filters, strengths and radii:

![Reflection on marble with eleven smoothing
settings](../Screens/paint-normal-smoothing-options.png)

The world loading screen shows normal preparation and mosaic processing
progress. In-game texture quality changes repeat the processing before the reload
returns, and a final log message reports the overall duration after all texture
arrays have reloaded. If required hardware or shader support is unavailable, the original
format is kept and a warning is logged.

A custom paint can request additional normal treatment:

```xml
<configs>
	<append xpath="/paints/opaque[@id='my_pack_cedar']">
		<property name="NormalBlur" value="4"/>
		<property name="NormalStrength" value="0.75"/>
		<property name="NormalMipFloor" value="2"/>
	</append>
</configs>
```

`NormalBlur` is the Gaussian standard deviation in pixels at 512-pixel quality,
from 0 to 32 (default 0); it scales with texture quality. `NormalStrength`
ranges from 0 to 1 (default 1) and scales normal variation around the mosaic’s
average direction: zero flattens the mosaic, while one preserves its full
variation. `NormalMipFloor` ranges from 0 to 32 (default 0); it softens normal
detail by clamping the minimum mip level and is limited to available mips. A
mip floor changes shader filtering but does not run BC5 processing. Treatments
are optional, operate on a whole mosaic, and require the current
shader/converter bundle. A missing required converter is reported rather than
silently applying a partial treatment.

You can also configure `NormalBlur` and `NormalStrength` on an existing numeric
`<opaque id="65">` entry, or use the supported `<opaque-normal-treatment>`
form. Each mosaic may have only one treatment. Glossy-metal reflections have an
independent shader control: set `_OcbGlossyNormalMipFloor` to `2` to soften
near-mirror reflections; `0` keeps their original sharpness.

## Further reading

- [Console commands](console-commands.md) for UV lookup, shader controls, and
  runtime texture reloads.
- [Custom grass and plant textures](grass-textures.md) for adding grass or
  plant atlas entries.
