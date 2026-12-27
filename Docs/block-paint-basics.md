# How block paints work

An introduction for modders: how the game draws its blocks, and what you need to
know about textures in Unity. To get started right away, go to [custom block-paint
textures](paint-textures.md) and come back when a term is unclear.

- [How the game does it](#how-the-game-does-it)
- [What this mod adds](#what-this-mod-adds)
- [The three textures of a paint](#the-three-textures-of-a-paint)
- [Texture formats](#texture-formats)
- [Color space](#color-space)
- [Mips and texture quality](#mips-and-texture-quality)
- [Asset bundles](#asset-bundles)

## How the game does it

The game draws nearly all building blocks with a single material. This is fast,
but that material needs all block textures at once. They are stored in a
**texture array**: a stack of images, called **slices**, that must all have the
same size, format and number of mips. The shader picks one slice for each face of
a block.

Three things describe what you see on a block:

| Term | Defined in | Meaning |
| --- | --- | --- |
| **Slice** | Texture array | One tile of 512 × 512 pixels, which covers one block. |
| **Texture ID** | Texture atlas of the game | Points to the first slice of a texture and knows its size. `ct uvs opaque` lists them. |
| **Paint ID** | `painting.xml` | An entry in the paint menu, with a name, group and cost. It points to a texture ID. |

The numbers are not related: a paint, its texture and its first slice usually
have three different numbers.

- **Large textures** use several slices. About half of the game's textures have
  2 × 2 tiles, so they only repeat every two blocks. This guide calls such a group
  of tiles a **mosaic**. The position of the block decides which tile it shows.
- **Unpainted blocks** use the `Texture` property in `blocks.xml`. It takes one
  texture ID, or six separated by commas for the faces top, bottom, north, west,
  south and east.
- **Painted faces** are saved in the world as paint IDs, one for each face. The
  game only has room for the IDs 0 to 255 and uses more than half of them.

Terrain, grass, water, and models like furniture or vehicles use other materials
and textures. Paints don't affect them. This mod can also add [grass and
plants](grass-textures.md).

## What this mod adds

The texture array is part of the game files, and XML can't add slices to it. While
a world loads, this mod creates a larger array, copies the game's slices and yours
into it, and registers your paints.

- **Names instead of numbers:** you give a paint a name, and the mod assigns the
  IDs. Each world remembers them, see [paint IDs, worlds and
  prefabs](paint-ids-and-prefabs.md).
- **More paints:** paint IDs up to 1023 work.
- **Same rules for your textures:** they become slices of the array, so they need
  its size, format and mips. This is the reason for most errors about textures.

## The three textures of a paint

Each paint has up to three textures, called **channels** in these guides. Every
channel has its own texture array:

| Channel | Contains |
| --- | --- |
| **Albedo** | The plain color, without light or shadows. Also called diffuse. |
| **Normal** | The direction each pixel faces. It makes a flat surface look bumpy. |
| **MOER** | Four grayscale maps in one image: **M**etallic in red, **O**cclusion in green, **E**mission in blue and **R**oughness in alpha. |

Metallic tells metal from other materials, occlusion darkens gaps, emission makes
a surface glow, and roughness decides between matt and glossy. Texture sites
usually offer them as separate images, so you have to [pack
them](paint-texture-preparation.md#pack-the-moer-map). Some maps come with
**smoothness** or **gloss** instead, which is inverted roughness.

Normal maps come in two styles: **OpenGL** and **DirectX**. Unity expects OpenGL.
If bumps look like dents, invert the green channel.

## Texture formats

PNG and JPG are only used to store images. A graphics card can't read them, so
Unity converts them to a **compressed format** when it imports them. These formats
store blocks of 4 × 4 pixels and lose some detail. Most have two names, an older
one starting with DXT and a newer one starting with BC:

| Format | Stores | Size of a tile | Used for |
| --- | --- | --- | --- |
| DXT1 / BC1 | Color | 171 KiB | Albedo |
| DXT5 / BC3 | Color and alpha | 341 KiB | MOER, and the normal maps of the game |
| BC5 | Two separate channels | 341 KiB | Normal maps |
| BC7 | Color and alpha, in better quality | 341 KiB | Not used by the game's block textures |
| RGBA32 | Uncompressed | 1365 KiB | Not used by the game's block textures |

A tile in all three channels therefore needs about 0.8 MiB of video memory, and a
paint with 2 × 2 tiles about 3.3 MiB.

- **The original file format does not matter.** A PNG file does not use more video
  memory than a JPG file, but keeps more detail for the conversion.
- **Normal maps need precision.** Small errors show up as blocky reflections. BC5
  stores both directions separately and avoids most of it, so this mod converts all
  normal maps to it. See [normal conversion and smoothing](paint-normals.md).
- **Unity chooses a format for you** if you don't set one, and it is not always the
  right one. The [preparation guide](paint-texture-preparation.md) lists what to
  select.

## Color space

Images of colors are stored as **sRGB**, which has more steps for dark colors. For
data, like directions, the values must stay as they are, which is called
**linear**. In the import settings this is the option **sRGB (Color Texture)**.
Enable it for Albedo and disable it for normal maps.

MOER is an exception: it contains data, but the game stores it as sRGB, so leave the
option enabled.

## Mips and texture quality

**Mips** are smaller copies of a texture, each half the size of the one before:
512, 256, 128, down to a single pixel. The graphics card uses them for distant
surfaces, which would flicker otherwise. They add a third to the size. Keep
**Generate Mipmaps** enabled in Unity.

The texture quality in the video options also uses them. At half quality the game
skips the largest mip, so tiles have 256 × 256 pixels, and at quarter quality
128 × 128. Eighth does not make block textures smaller than quarter. You only
provide full-size textures; the mod copies the mips that fit.

## Asset bundles

The game can't open Unity projects. An **asset bundle**, a file ending with
`.unity3d`, contains the converted textures of a project, ready for the graphics
card. You refer to a texture in it like this:

```text
#@modfolder(MyPaintPack):Resources/PaintTextures.unity3d?assets/cedar_albedo.png
```

- `#` marks a path to a bundle.
- `@modfolder(MyPaintPack):` is the folder of the mod with this `Name` in its
  `ModInfo.xml`.
- `Resources/PaintTextures.unity3d` is the bundle in that folder.
- `assets/cedar_albedo.png`, after the `?`, is the texture in the Unity project.

The import settings are part of the bundle, so export it again after you change
them. [Export the bundle](paint-texture-preparation.md#export-the-bundle) shows
how, and [use image files](paint-texture-preparation.md#use-image-files) how to try
textures without one.

Next: [add a paint](paint-textures.md#add-a-paint).
