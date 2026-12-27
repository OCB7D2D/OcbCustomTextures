# Custom block-paint textures

This guide is for modders who want to add or replace block-paint textures with
OCB Custom Textures. The core mod is a framework; install it alongside the
paint pack that uses it. For a complete sample pack, see
[OcbCustomTexturesPaints](https://github.com/OCB7D2D/OcbCustomTexturesPaints).

New to texture modding? [How block paints work](block-paint-basics.md) explains the
terms used here.

- [Add a paint](#add-a-paint)
- [Multi-tile paints](#multi-tile-paints)
- [Other paint options](#other-paint-options)
- [Replace a game texture](#replace-a-game-texture)

More about block paints:

- [Preparing block-paint textures](paint-texture-preparation.md): import
  settings, bundle export, checking textures, and packing MOER maps.
- [Normal conversion and smoothing](paint-normals.md): smoother reflections, and
  how to tune them for all or single paints.
- [Block-paint shader options](paint-shader.md): material properties, texture
  banks, and memory use.
- [Paint IDs, worlds and prefabs](paint-ids-and-prefabs.md): how paints are
  saved, and what to do about problems with prefabs.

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

Replace `MyPaintPack` with the `Name` in the `ModInfo.xml` of your mod, which can
differ from its folder, and use the exact asset paths in your bundle. `Albedo` is
required. `Normal` and `MOER` are recommended; if omitted, the game uses the core
mod’s fallback textures. You can also [use image
files](paint-texture-preparation.md#use-image-files) without a bundle. The old property names
`Diffuse` and `Specular` are still accepted, but `Albedo` and `MOER` are
preferred and take precedence if both are present. Versions before 1.1.0 only
know `Specular` and ignore `MOER`. Property names are case-sensitive.

A block can refer to the named paint in `Config/blocks.xml`:

```xml
<block name="my_pack_cedar_block">
	<property name="Texture" value="my_pack_cedar"/>
</block>
```

### Multi-tile paints

At full quality, each tile is 512 × 512 pixels. A paint can span a rectangular
grid of tiles for a larger, higher-resolution surface. Set the size of the grid
with `w` and `h`. You can then give each channel in one of these ways, and use
a different one for each channel:

| Source | Example | Best for |
| --- | --- | --- |
| One large image | `assets/lava.png` | The least work. |
| Texture array | `assets/lava.png` or `assets/lava.png[4]` | Several paints in one image, or grids like 3 × 2. |
| One image per tile | `assets/a.png,assets/b.png,…` | Existing tiles, or tiles in another order. |
| One color | `512:512:0.1:1:0:0.85` | Flat maps, see [uniform maps](paint-texture-preparation.md#generate-a-uniform-map-experimental). |

In a bundle, all of them look the same. They also use the same video memory once
the world is loaded, but differ in loading time. This is the time to prepare 2 × 2
tiles with all three channels, measured on a fast PC:

| Source | One paint | 100 paints (estimated) | When to use |
| --- | --- | --- | --- |
| Texture array in a bundle | 1 ms | 0.1 s | **Preferred for final paint packs**, above all with many paints. |
| One image per tile in a bundle | 2 ms | 0.2 s | Fine for final packs, if you already have single tiles. |
| One large image in a bundle | 4 ms | 0.4 s | Easiest to set up, fine for small packs and while you still change the textures. |
| PNG files, large or one per tile | 160 ms | 16 s | Only for quick tests without Unity, not for final packs. |

Arrays and single tiles are copied directly, while a large image has to be cut
first, which also needs some video memory during loading. [Image
files](paint-texture-preparation.md#use-image-files) have to be decoded and
compressed on every world load.

The large image and the forms with a single entry need version 1.1.0 of this mod.
Older versions need a list with one entry per tile.

#### One large image

For 2 × 2 tiles, use images with 1024 × 1024 pixels:

```xml
<opaque id="my_pack_lava" w="2" h="2">
	<property name="Albedo" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/lava.png"/>
	<property name="Normal" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/lava_n.png"/>
	<property name="MOER" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/lava_m.png"/>
</opaque>
```

Only `w` and `h` decide if an image is cut, not its size. Import it like a [single
texture](paint-texture-preparation.md), but set **Max Size** to the size of the
whole image. The tiles are copied as they are, without compressing them again.

Each side must be 512, 1024, 2048 or 4096 pixels long, as Unity can't compress
other sizes with mips. Use a texture array for a grid like 3 × 2.

#### One image per tile

List the images in top-to-bottom, left-to-right order, separated by commas. The
number of images must equal `w` × `h`:

```xml
<opaque id="my_pack_large_stone" w="2" h="2">
	<property name="Albedo" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/stone_00.png,assets/stone_01.png,assets/stone_10.png,assets/stone_11.png"/>
	<property name="Normal" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/stone_n00.png,assets/stone_n01.png,assets/stone_n10.png,assets/stone_n11.png"/>
	<property name="MOER" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/stone_m00.png,assets/stone_m01.png,assets/stone_m10.png,assets/stone_m11.png"/>
</opaque>
```

![Splitting a surface into four tiles, numbered in the order they are
listed](../Screens/paint-tile-order.png)

#### Texture array

Unity can also split a large image. Change its import settings:

- Set **Texture Shape** to **2D Array**, with 2 **Columns** and 2 **Rows**.
- Set **Max Size** to 512 or more. It applies to each tile, not to the whole
  image, so 512 does not scale down a 1024 × 1024 image with four tiles.
- Use the same formats as for [single textures](paint-texture-preparation.md).

These are the settings for Albedo (left), Normal (middle) and MOER maps (right).
The Normal map uses the platform override to select BC5. The preview shows the
size of each tile, the number of slices and the format:

![Texture array settings for Albedo, Normal and MOER
maps](../Screens/unity-texture-array-settings.png)

The image becomes a texture array, which you use like a [large
image](#one-large-image). Unity counts its tiles from 0 in the same
top-to-bottom, left-to-right order.

One texture array can hold the tiles of several paints. Add the number of the
first tile in brackets: if it has eight tiles, a second 2 × 2 paint can use
`assets/lava.png[4]` for tiles 4 to 7. To use tiles in another order, list each
one, like `assets/lava.png[2],assets/lava.png[0],…`.

#### Grid size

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
- `GlobalUV`: line up the texture with the world instead of the block; defaults
  to `false`. See [below](#align-textures-with-the-world).
- `SwitchUV`: accepted, but has no effect in the current game version.

The paint menu shows the name, group and cost of the selected paint:

![Paint menu with a custom paint selected](../Screens/paint-menu.jpg)

### Align textures with the world

By default, a texture uses the UVs of the block shape and turns with the block.
That suits textures that should follow the block, like planks or trims. Set
`GlobalUV` to `true` for textures that should look like one surface, like
concrete, plaster or rock:

```xml
<property name="GlobalUV" value="true"/>
```

The texture then depends on the position in the world, and continues across
blocks however they are rotated. Both walls here use the same rotated blocks,
with `GlobalUV` off (left) and on (right):

![Lava paint on rotated blocks with GlobalUV off and
on](../Screens/paint-global-uv.jpg)

- The texture is projected along the main axis closest to each surface, so it can
  look stretched on slopes.
- Multi-tile paints work with both settings. With `GlobalUV` off, their tiles only
  line up between blocks with the same rotation.
- A block can overrule the paint with its `UseGlobalUV` property in `blocks.xml`,
  set to `Local` or `Global`.
- The debug panel “Focused Block” shows `G` or `L` for the block you look at.

## Replace a game texture

To replace a texture of the game instead of adding a paint, use its numeric
texture ID as the `<opaque id>`. `ct uvs opaque` lists all IDs, see the [console
command guide](console-commands.md). This replaces the plywood texture:

```xml
<opaque id="525">
	<property name="Albedo" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/plywood.png"/>
	<property name="Normal" value="#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/plywood_n.png"/>
</opaque>
```

- Channels you leave out keep the texture of the game, so you can also replace
  only the `Normal` or `MOER` map. Before version 1.1.0, `Albedo` was required and
  other missing channels got a flat default.
- The number of tiles is fixed, so you don't need `w` and `h`. `ct uvs opaque`
  shows it as `w` and `h`: `525` is a single tile, but many game textures use
  2 × 2 tiles. You can give them in [the same ways](#multi-tile-paints) as for
  your own paints, for example as one image with 1024 × 1024 pixels.
- With an unknown ID, a wrong size or too many tiles, the log shows an error and
  the original texture stays.

Version 1.1.0 removed the `<opaque-texture>` element in `Config/worldglobal.xml`.
Move its images to an `<opaque>` element with the same `id`. If it used `slice`,
look up the ID with `ct uvs opaque`, which shows the slice as `index`. Bundle
images now need the [formats](paint-texture-preparation.md) of other paints.

## Further reading

- [Console commands](console-commands.md) for UV lookup, shader controls, and
  runtime texture reloads.
- [Custom grass and plant textures](grass-textures.md) for adding grass or
  plant atlas entries.
