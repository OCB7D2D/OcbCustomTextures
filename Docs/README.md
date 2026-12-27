# Documentation

Use these guides to install and use OCB Custom Textures or to build a content
pack for it.

- [How block paints work](block-paint-basics.md): an introduction for modders to
  paints in the game, texture formats, and asset bundles.
- [Custom block-paint textures](paint-textures.md): `painting.xml`, multi-tile
  paints, paint options, and replacing game textures.
  - [Preparing block-paint textures](paint-texture-preparation.md): texture
    requirements, bundle export, and MOER maps.
  - [Normal conversion and smoothing](paint-normals.md): smoother reflections
    and normal-map processing.
  - [Block-paint shader options](paint-shader.md): material properties and
    memory use.
  - [Paint IDs, worlds and prefabs](paint-ids-and-prefabs.md): saved paints
    and prefab problems.
- [Custom grass and plant textures](grass-textures.md): atlas entries,
  texture requirements, AOST maps, and a working XML example.
- [Console commands](console-commands.md): atlas dumps, UV lookup, runtime
  reloads, shader controls, and the grass development helper.

Sample packs:

- [OcbCustomTexturesPaints](https://github.com/OCB7D2D/OcbCustomTexturesPaints)
- [OcbCustomTexturesPlants](https://github.com/OCB7D2D/OcbCustomTexturesPlants)

## Testing texture changes

Test changes to texture code at quarter and eighth texture quality too,
including switching the quality in game. The game then loads only the smaller
mips of 2D textures. Eighth loads one mip less than quarter, while the texture
arrays keep the same size, so it can fail on its own. Copy errors only show in
`output.log` as lines without timestamp starting with `Graphics.`.
