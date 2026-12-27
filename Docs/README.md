# Documentation

Use these guides to install and use OCB Custom Textures or to build a content
pack for it.

- [Custom block-paint textures](paint-textures.md): texture requirements,
  `painting.xml`, shader options, and normal-map processing.
- [Custom grass and plant textures](grass-textures.md): atlas entries,
  texture requirements, and a working XML example.
- [Console commands](console-commands.md): atlas dumps, UV lookup, runtime
  reloads, shader controls, and the grass development helper.

Sample packs:

- [OcbCustomTexturesPaints](https://github.com/OCB7D2D/OcbCustomTexturesPaints)
- [OcbCustomTexturesPlants](https://github.com/OCB7D2D/OcbCustomTexturesPlants)

## Testing texture changes

Test changes to texture code at quarter texture quality too, including
switching the quality in game. The game then loads only the smaller mips of 2D
textures, and copy errors only show in `output.log` as lines without timestamp
starting with `Graphics.`.
