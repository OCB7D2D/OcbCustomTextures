# OCB Core Mod for Custom Texture Atlas  - 7 Days to Die (V3.4) Addon

This mod doesn't do much on it's own, but it allows other mods to
add custom block paints and grass/plant textures.

See demo mods some sample configs and resources!

- https://github.com/OCB7D2D/OcbCustomTexturesPaints
- https://github.com/OCB7D2D/OcbCustomTexturesPlants

[![GitHub CI Compile Status][10]][9]

### Download and Install

End-Users are encouraged to download my mods from [NexusMods][11].  
Every download there helps me to buy stuff for mod development.

Otherwise please use one of the [official releases][12] here.  
Only clone or download the repo if you know what you do!

## Custom Block Paints

Paint IDs from 1 to 1023 are supported; ID 0 remains reserved for unpainted
faces. Existing world paint data keeps its original encoding until changed.
High IDs are also supported for `ImposterExchange` texture overrides in prefab
and runtime imposter generation.

Custom paint IDs are persisted per world in `paintmappings.nim` and synchronized
with joining clients. Keep each non-numeric `id` stable to preserve its paint
identity. Removed paints keep their ID reserved and render with a generated red
prohibition symbol instead of being reassigned. Vanilla's `missingBlock` is a
replacement model, not an atlas tile, so it cannot directly serve as a paint
fallback.

Prefab files store numeric paint IDs without the world mapping. When sharing a
prefab between worlds, verify that custom paint IDs match or repaint affected
faces in the destination world.

Worlds without a mapping file are seeded from the currently loaded paint
definitions; previous assignments cannot be recovered if definitions were
already changed before this migration. If a chunk reports missing or invalid
extended-paint segments, restore its data from a backup; missing paint bits cannot
be recovered from the remaining segments. An interrupted mapping save can leave a
`paintmappings.nim.tmp` file; preserve it and the `.bak` file while recovering the
mapping, then remove the `.tmp` file before retrying.

Block paints are internally handled by up to four banks of [`Texture2DArray`][1]
textures. Each bank holds albedo, normal, and specular arrays, with a slice limit
reported by the graphics device at runtime (typically 2,048). Extra banks are
allocated only as needed. Slices must have the same dimensions (512x512 at full
quality) and mipmap levels as their corresponding vanilla array. Albedo and
specular formats must match the vanilla arrays; normal sources can also use other
GPU-sampleable formats when BC5 conversion is available. You achieve the required
settings in Unity. On supported graphics APIs, block paint arrays must use
matching filtering, wrapping, anisotropy, and mip bias.

Multiple banks require the custom block paint shader. They increase GPU memory use;
the mod logs estimates of total block paint texture-array storage and the additional
storage over vanilla, based on the actual texture formats and mip levels. Log
sizes use binary units labeled KB, MB, and GB, switching units at 500. These
estimates exclude other textures and temporary allocations. For example, a full
2,048-slice bank at 512x512 using BC1 albedo and BC3 normal and specular maps
with full mipmaps uses about 1.67 GiB of VRAM. Two, three, or four full banks use
about 3.33, 5.00, or 6.67 GiB respectively. Partially filled banks use less memory.
Using more than 2,048 slices also increases vertex memory for other generated meshes.

![Unity texture settings](Screens/unity-paint-texture-settings.png)

Make sure exported textures are in the following texture formats (512x512):

- Albedo in DXT1 (BC1) => RBG 565 format (no alpha channel)
- Normals in DXTnm => using green (6 bit) and alpha (8 bit) channel
- "Specular" (MOER) in DXT5 (BC3) => RGBA 5658 format (4 channel texture)

With BC5 conversion enabled, normal sources may instead use formats such as BC7,
provided their sampled normal X is red multiplied by alpha and Y is green. If BC5
conversion is unavailable, normals must match the vanilla BC3 array format.

Note: In case you are supplying a texture for "specular" with a fully
opaque alpha channel, unity may decide to use DXT1 (BC1) as the proper
export texture format. This will not be compatible with the expected
texture format of DXT5 (BC3) and will result in `CopyTexture` errors.
You can either use a nearly opaque alpha/roughness channel (254), or
alternatively force the export format via:

![Overrule specular export settings](Screens/unity-export-overrule-specular.png)

For the albedo to automatically take the right export format, it should
be enough to disable the transparency via "Alpha Source None" (as shown).

You can use [AssetStudio][3] to check the exported `unity3d`
resource to see the format of your textures. If the formats
are not correct, the code will either outright reject your
new texture or you can expect to see weird visual glitches!

![AssetStudio paint albedo](Screens/asset-studio-paint-albedo.png)
![AssetStudio paint normal](Screens/asset-studio-paint-normal.png)

At lower texture quality settings, the game uses existing mip levels to display
smaller textures rather than creating resized texture files.

### XML Config For Custom Paints

The albedo property also accepts the legacy name `Diffuse`. If both are
present, `Albedo` takes precedence.

`Config/painting.xml`:

```xml
<configs><append xpath="/paints">
  <!-- id: stable name for your custom paint; keep it unchanged to retain its world ID -->
  <!-- name: localization key for the paint name; defaults to id -->
  <!-- x/y: offset for the UVs to offset the texture start -->
  <!-- w/h: width and height for how to paint the given textures, must not be zero! -->
  <!-- blockw/blockh: width and height to influence paint preview?, must not be zero! -->
  <opaque id="bark_pine_all_faces" name="txName_bark_pine_all_faces" x="0" y="0" w="2" h="2" blockw="2" blockh="2">
    <!-- Albedo texture is absolutely necessary, how else would you want to paint a block? -->
    <property name="Albedo" value="#@modfolder:Resources/Atlas.unity3d?assets/bark_pine_002_diffuse.jpg,assets/bark_pine_001_diffuse.jpg,assets/bark_pine_002_diffuse.jpg,assets/bark_pine_003_diffuse.jpg"/>
    <!-- Normal texture is also a must, although you may provide a fully neutral one [rgb => 0.5, 0.5, 1] (translating to normal vector [0, 0, 1]) -->
    <property name="Normal" value="#@modfolder:Resources/Atlas.unity3d?assets/bark_pine_002_normal.jpg,assets/bark_pine_001_normal.jpg,assets/bark_pine_002_normal.jpg,assets/bark_pine_003_normal.jpg"/>
    <!-- Optional "Specular" texture is a packed textures, containing four different parameters for the shader, see explanation further below -->
    <property name="Specular" value="#@modfolder:Resources/Atlas.unity3d?assets/bark_pine_002_pbr.png,assets/bark_pine_001_pbr.png,assets/bark_pine_002_pbr.png,assets/bark_pine_003_pbr.png"/>
    <!-- How much paint it will cost users -->
    <property name="PaintCost" value="1" />
    <!-- Hide paint from options for users to choose -->
    <!-- This flag does nothing in editor/creative mode -->
    <property name="Hidden" value="false"/>
    <!-- Disable for textures to rotate with block -->
    <property name="GlobalUV" value="False"/>
    <!-- Group for sorting paints in UI -->
    <property name="Group" value="txGroupCustom"/>
    <!-- Fine tune sorting within groups -->
    <property name="SortIndex" value="255"/>
  </opaque>
</append></configs>
```

#### High resolution block paint textures

Block paints can span multiple blocks for higher-resolution textures. Split the
texture into 512x512 tiles and set `w` and `h` to match the tile layout. For
example, four tiles can use `w="2" h="2"` or `w="4" h="1"`.

#### Reference custom textures in new/existing blocks

To use custom textures in predefined blocks, use this syntax:

`Config/blocks.xml`

```xml
<block name="demo_block">
  <property name="Texture" value="demo_terrain"/>
</block>
```

These blocks can then be used in your prefabs or to be built by users directly.
This is much more efficient than creating new block meshes for your overhauls.

#### Overwrite existing block paint textures

To overwrite any existing texture in the atlas, you just need to
define the id as the number of the texture ID you want overwritten:
E.g. `<opaque id="65" ... >` to overwrite `Plywood` textures.

Alternatively, configure whole-mosaic images in `Config/worldglobal.xml`:

```xml
<configs><append xpath="/worldglobal">
	<opaque-texture id="65"
		albedo="#@modfolder(MyMod):Resources/Textures.unity3d?assets/plywood_diffuse.png"
		normal="#@modfolder(MyMod):Resources/Textures.unity3d?assets/plywood_normal.png"
		specular="#@modfolder(MyMod):Resources/Textures.unity3d?assets/plywood_specular.png"/>
</append></configs>
```

The albedo attribute also accepts the legacy name `diffuse`.

`id` is the texture ID shown by `ct uvs opaque`, not the paint ID. Alternatively,
use `slice` instead of `id` to select the mosaic's first array slice. Each optional
channel is one complete image, supplied as a bundled Texture2D or a standalone image
path. It must contain a grid of square tiles matching the mosaic; tiles are read
from top left, row by row, and resampled to the active array size. Import bundled
normal maps as linear default textures with X in red and Y in green, not as Unity
normal-map assets. Albedo and specular sources should be sRGB. The specular image
uses the MOER packing described below. Height overrides are not supported.

Whole-mosaic overrides take precedence over `<opaque>` sources for specified
channels; unspecified channels keep their existing sources. Duplicate definitions
for a channel are errors. Overrides apply whether the custom shader is enabled or
not, and are reapplied when texture quality changes. Image conversion and
compression happen on the main thread and can delay loading. Reload the world
after changing their XML definitions.

### Optional PBR Standard shader packing format

The shader for the painted blocks additionally can use another optional
texture named "Specular". Unfortunately that name was inherited from vanilla
7D2D, as it seems to actually be a PBR (metallic/roughness/AO) setup instead.

This (DXT5 sRGB) texture uses all four channels to cary material parameters:

> R: Metallic, G: Ambient Occlusion, B: Emission, A: Roughness

You can pack the source textures for these parameters via an image processor
of your choice, or (recommended) via a channel packer script, e.g.:
https://github.com/OCB7D2D/UnityTextureChannelPacker

![Texture Channel Packer options](Screens/unity-channel-packer-01.png)

This will create a "specular" texture that is a little bit metallic (R),
receives most of the ambient light (G), is non-emissive (B) and is only
a tiny bit smooth/nearly fully rough (A).

#### Note on the emission parameter (blue channel)

While most regular shaders accept a dedicated RGB texture for the emission,
this shader only accepts a single channel (blue). It acts as a factor to
included the regular albedo texture regardless of lighting. If your
source material has a distinct emission texture, you will need to mangle it
with your albedo texture and mark the emissive parts in the blue channel.

### Generate "specular" texture (Metallic/AO/Emission/Roughness)

It's recommended to provide all three textures for a block paint.
This is most important for albedo and for the normal texture, although you
may also use a uniform color texture for Albedo. Most material textures you
find on the net will provide at least those two, but sometimes they're missing
the Metallic, Roughness/Smoothness and/or Ambient Occlusion texture.

Although you can use any image editor to create the combined channel texture,
I highly recommend to use something like my [Texture Channel Packer][8] to
ensure that the resulting image really contains the raw data in all channels.

If you e.g. leave the "specular" texture blank, it will fallback to a 
uniform black texture (0,0,0,1). This means the material rendering will
be non-metallic, receives no ambient light, is non-emissive with maximum
roughness. Although this still works, the value for AO is certainly too
low, as most materials want to recieve at least some ambient lighting.

![Ambient Occlusion Explained](Screens/ao-example.jpg)

That's also the reason why most dumped "speculars" have a green tint.

### Generate uniform textures on the fly in xml config

As an experimental feature you can use a specific syntax to define uniform
textures on the fly in your xml config. I don't really recommend doing it
for production stuff, as you can easily create those textures also in unity
and export them properly, to avoid any runtime overhead. But for experimenting
it can be usefull if you want to play around with various material parameters.
Generated normal textures use linear color space; albedo and specular use sRGB.

The following will produce a uniform opaque black texture:

```xml
<property name="Specular" value="512:512:0:0:0:1"/>
```

Example setting for a "specular" texture for a dull material:

```xml
<property name="Specular" value="512:512:0.05:0.8:0:0.975"/>
```


## Custom grass/plant textures

Grass textures are stored in an "old-school" image atlas, aka sprite atlas.
Meaning that all textures are merged into one big texture and models/meshes
just reference the partial square via UV coordinates. In order to patch such
an existing atlas, we first and foremost need to know what parts are already
used and which parts are free to re-use. In the end I implemented a pretty
sophisticated workflow to enable patching of such atlases.

- Reading existing sub-textures from old atlas
- Done by evaluating the existing XML UV mappings
- All sub-textures are cut out from the existing atlas
- Then we add the newly added sub-textures to that array
- Once done, we create a new atlas and update all UV configs

Each custom grass entry must provide Albedo, Normal, and Specular maps.

See https://github.com/OCB7D2D/OcbCustomTexturesPlants for more info

## Custom Terrain Textures

Custom terrain textures are provided by the [OcbMicroSplat core mod][7].

## Texture atlas dumps

Albedo exports use `.albedo.png` filenames.

Use `ct dump <mesh>` (for example, `ct dump opaque`) to export atlas images to
`export/<mesh>` under the game directory, overwriting matching files. The dump
runs incrementally while the game continues, but may cause brief frame drops.
Progress and completion are logged; block paint dumps include the image total
and percentage. Only one dump can run at a time; `ct dump stop` cancels it,
leaving already exported files in place.

## Block paint shader

`Config/worldglobal.xml` enables the custom surface shader and selects the
Metal-specific bundle on macOS. Set its `Enabled` property to `false` to keep the
game's current block paint shader by default. In-game, `ct shader status` reports the
selection, while `ct shader on`, `ct shader off`, and `ct shader toggle` switch it
until the next world-global XML reload. The shader cannot be disabled while multiple
banks or BC5 normals are active. To replace a loaded bundle in that case, first
select another compatible shader bundle; otherwise, run `ct shader off` followed
by `ct load shader` to release the cached bundle.
Use `ct load shader [bundle?asset]` to reload the configured shader or temporarily
select another shader asset for the current graphics API. Any replacement shader
must support the bank properties and variants when multiple banks are in use and
`_OcbNormalBC5` when BC5 normals are active. When range-remapped BC5 normals are
active, it must also support `_OcbNormalRange` and `_OcbNormalRangeWidth`.
The existing `ct shader reload` and `ct shader load` commands remain available.

Numeric shader properties can be configured globally on `opaque-texture-shader`:

```xml
<configs>
	<append xpath="/worldglobal/opaque-texture-shader">
		<property name="_Metallic" value="0.5"/>
		<property name="_Glossiness" value="0.8"/>
	</append>
</configs>
```

Use the shader's exact underscore-prefixed property names and finite numbers with
`.` as the decimal separator. Only float and range properties are supported; unknown
or incompatible properties are logged. These settings apply to both near and distant
block paint materials, not individual paints. Removing an override or disabling the custom
shader restores the previous material values. Without overrides, existing values are
unchanged.

The custom shader preserves the game's block damage, lighting, and texture
projection behavior. Paint mosaics also filter across tile boundaries instead
of wrapping each tile independently.

BC3 and BC5 both occupy 16 bytes per 4×4 block (8 bits per pixel), so converting
an array at the same dimensions and mip levels does not increase VRAM use. BC5
compresses the two normal-map components in separate channels, preserving finer
normal detail for lighting than BC3's color-oriented encoding. Conversion cannot
recover detail already lost by a BC3 source.

When supported, block paint normal sources are converted directly to BC5; BC3 sources
are lightly smoothed across whole mosaics, while other source formats are not
smoothed. Configure `normal-smoothing` in `Config/painting.xml` as
`deferred` (the default), `immediate`, or `off`. The built-in filter default is
`gaussian`, but this mod's configuration selects the edge-preserving `bilateral`
filter:

```xml
<configs><prepend xpath="/paints">
	<normal-smoothing value="deferred" filter="bilateral"/>
</prepend></configs>
```

A later `normal-smoothing` entry can override the mode and, if specified, the filter.
Set `filter="gaussian"` to use the faster original filter instead.

The bilateral filter compares normal directions across a 7×7 neighborhood and
renormalizes the result before BC5 encoding. It uses floating-point intermediate
values, but cannot recover detail already lost to BC3; BC5 output is still
quantized. It requires the updated shader bundle and more GPU work than Gaussian.
If bilateral smoothing is enabled with an outdated bundle, the original normal
format is retained and a warning is logged.

With a compatible shader and converter bundle, BC5 normal maps use improved
precision across each mosaic. This reduces compression artifacts but cannot
restore lost source detail. Older bundles fall back to ordinary BC5 with a warning.

A stronger treatment can be enabled on an individual custom block paint:

```xml
<configs><append xpath="/paints/opaque[@id='CK_Metal_62']">
	<property name="NormalBlur" value="15.14"/>
	<property name="NormalStrength" value="0.25"/>
</append></configs>
```

The example requires the named custom paint to be installed. For an existing
texture, add a numeric texture ID from `ct uvs opaque` without replacing its images:

```xml
<configs><append xpath="/paints">
	<opaque id="65">
		<property name="NormalBlur" value="15.14"/>
		<property name="NormalStrength" value="0.25"/>
	</opaque>
</append></configs>
```

The properties can also be added to an `<opaque>` entry that replaces a texture.
Each mosaic may have only one treatment. `NormalBlur` is the Gaussian standard
deviation in pixels at 512 pixels per tile, from 0 to 32; it scales with texture
quality. `NormalStrength` is from 0 to 1 and scales normal variation around the
whole mosaic's average direction. Zero makes the mosaic flat, while one retains
all variation. Either property may be omitted; their defaults are 0 and 1,
respectively. No treatments are enabled by default. Existing
`<opaque-normal-treatment>` entries remain supported.

A normal mip floor can be configured independently for a mosaic:

```xml
<configs><append xpath="/paints">
	<opaque id="65"><property name="NormalMipFloor" value="2"/></opaque>
</append></configs>
```

`NormalMipFloor` ranges from 0 to 32; zero preserves the original mip selection,
and larger values soften that mosaic's normal detail. The shader clamps it to the
mips available for the texture. It can also be set with `mip-floor` on an existing
`<opaque-normal-treatment>` entry. The glossy-metal shader floor remains an
independent additional control. A mip floor changes shader filtering only and
does not trigger BC5 processing.

Blur/strength treatment runs after the configured BC3 smoothing and filters across
mosaic boundaries, then regenerates all mip levels before range-remapped BC5
compression.
It also applies to whole-mosaic normal overrides. It is independent of the global
smoothing mode and can visibly remove intended surface detail. A current shader
bundle with the treatment kernels is required; configured blur/strength treatments
fail explicitly when range-remapped BC5 or the updated converter is unavailable.

Immediate processing adds to loading time. Deferred processing first displays
ordinary unsmoothed BC5 textures and updates complete mosaics incrementally; it
adds GPU work, may cause frame-time spikes, and can visibly change reflections.
With smoothing `off`, range remapping still runs incrementally without smoothing.
Reload the world after changing the mode. Deferred processing logs progress
approximately every five seconds.
If BC5, compute shaders, GPU readback, or the current converter bundle are
unavailable, the original format is retained and a warning is logged.

For near-mirror metals, shader-side mip smoothing is disabled by default. Set
`_OcbGlossyNormalMipFloor` to `2` to soften reflections. Its initial value of `0`
preserves the original normal-map sharpness.

## Block paint texture reloads

In an active client world, `ct load texture <id>` reloads configured custom and
whole-mosaic sources for the block paint texture ID's entire mosaic. Before replacing
source bundles, use `ct load texture <id> unload`; this releases cached bundles
without destroying live assets. Run the reload command after replacing them. IDs
refer to texture IDs from `ct uvs opaque`, not paint IDs; vanilla textures without
configured custom sources cannot be restored this way.

`ct load texture <id> <albedo|normal|specular> <png>` temporarily replaces one
channel with a PNG of the entire mosaic (aliases `diffuse` and `moer` are accepted).
The image must be a grid of square tiles matching the mosaic's layout. Normal PNGs
use RGB normal-map encoding; X is packed into alpha before conversion for the
block paint array. DXT1, DXT5, RGB24 and RGBA32 arrays are also supported.
Height and MicroSplat reloads are not available without the conversion path.
Changes last until the texture arrays or configured sources are reloaded, or
the world is reloaded.

## Changelog

### Unreleased

- Persist paint IDs through 1023 while preserving existing worlds.
- Keep extended paint on items and across block, selection, prefab edits.
- Prevent block-paint textures from exceeding graphics-device atlas limits.
- Add a texture-array surface shader for block-paint textures.
- Spread texture-atlas exports across frames to keep large dumps responsive.
- Add commands to reload shader bundles and block-paint mosaics.
- Persist block-paint mosaic texture overrides across atlas reloads.
- Allow numeric block-paint shader properties to be configured in XML.
- Support multiple block-paint texture banks (support up to 4096 slices).
- Improve filtering across block-paint mosaic boundaries.
- Improve block-paint normal-map detail with BC5 at the same VRAM cost.
- Smooth BC3 normal sources during BC5 conversion when supported.
- Improve normal-map detail with mosaic-specific range remapping.
- Smooth reflections on near-mirror metallic surfaces.
- Add optional per-mosaic normal blur and strength controls.
- Add per-mosaic normal mip-floor controls.
- Support standalone PNG files as block-paint texture sources.
- Match the missing-paint fallback to the albedo atlas format and dimensions.

### Version 0.9.0

- Reject grass atlases exceeding the graphics device texture-size limit.
- Restore compatibility with 7 Days to Die V3.4.
- Improve custom-texture loading and patching, including grass assets.
- Validate texture sources and report missing files and atlas-memory estimates.

### Version 0.8.0

- Update for 7D2D V2.0 exp (b285)

### Version 0.7.2

- Recompile for 7D2D V1.2 stable

### Version 0.7.1

- Recompile for 7D2D V1.1 stable

### Version 0.7.0

- Update compatibility for 7D2D V1.0 (exp)
- Verified compatibility with V1 stable (b333)

### Version 0.6.0

- Update compatibility for 7D2D A21.1(b6)

### Version 0.5.0

- Allow to overwrite existing MicroSplat textures

### Version 0.4.2

- Fix dedicated server issue with custom grass textures

### Version 0.4.1

- Remove verbose debug log spam

### Version 0.4.0

- Implement custom MicroSplat terrain blends

### Version 0.3.1

- Allow to overwrite existing paint textures

### Version 0.3.0

- Add experimental grass atlas patching
- "live" helper functions via CMD options
- Fix UV ID assignment

### Version 0.2.1

- Fix for dedicated servers

### Version 0.2.0

- Major code refactoring
- Loading speed improvements

### Version 0.1.0

- Initial version

[1]: https://docs.unity3d.com/ScriptReference/Texture2DArray.html
[2]: https://www.khronos.org/opengl/wiki/Array_Texture
[3]: https://github.com/Perfare/AssetStudio
[4]: https://github.com/OCB7D2D/OcbCustomTexturesPaints
[5]: https://gitlab.com/sphereii/SphereII-Mods/-/archive/master/SphereII-Mods-master.zip?path=SphereII%20Legacy%20Distant%20Terrain
[6]: https://assetstore.unity.com/packages/tools/terrain/microsplat-96478
[7]: https://github.com/OCB7D2D/OcbMicroSplat
[8]: https://github.com/OCB7D2D/UnityTextureChannelPacker
[9]: https://github.com/OCB7D2D/OcbCustomTextures/actions/workflows/ci.yml
[10]: https://github.com/OCB7D2D/OcbCustomTextures/actions/workflows/ci.yml/badge.svg
[11]: https://www.nexusmods.com/7daystodie/mods/2788
[12]: https://github.com/OCB7D2D/OcbCustomTextures/releases
