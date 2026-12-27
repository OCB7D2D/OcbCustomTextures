# OCB Custom Textures for 7 Days to Die

OCB Custom Textures is a framework mod that lets other mods add custom
block-paint and grass/plant textures. The core mod provides the runtime
support; content packs provide their own images and XML configuration.

![Custom lava paint by day and glowing at night](Screens/paint-lava-day-night.jpg)

![Custom flowers and crops](Screens/grass-plants.jpg)

It also removes blocky reflections on glossy paints, see [normal
smoothing](Docs/paint-normals.md):

![Reflection on marble without and with
smoothing](Screens/paint-normal-smoothing.png)

## Install

Download from [Nexus Mods](https://www.nexusmods.com/7daystodie/mods/2788) or
the [GitHub releases](https://github.com/OCB7D2D/OcbCustomTextures/releases).
Install this core mod together with any content pack you want to use. The
source repository is intended for modders.

## Documentation

- [Documentation index](Docs/README.md)
- [How block paints work](Docs/block-paint-basics.md)
- [Custom block-paint textures](Docs/paint-textures.md)
- [Custom grass and plant textures](Docs/grass-textures.md)
- [Console commands](Docs/console-commands.md)

## Sample content packs

- [OcbCustomTexturesPaints](https://github.com/OCB7D2D/OcbCustomTexturesPaints)
- [OcbCustomTexturesPlants](https://github.com/OCB7D2D/OcbCustomTexturesPlants)

Custom terrain textures are provided by the [OcbMicroSplat core
mod](https://github.com/OCB7D2D/OcbMicroSplat).

[![GitHub Actions build status](https://github.com/OCB7D2D/OcbCustomTextures/actions/workflows/ci.yml/badge.svg)](https://github.com/OCB7D2D/OcbCustomTextures/actions/workflows/ci.yml)
## Changelog

### Version 1.1.0

- Prepare paint normals on the GPU during loading, showing the progress
- Smooth whole paint mosaics when any of their normal sources is BC3
- Smooth normals more strongly to remove blocky reflections on glossy paints,
  `strength` and `radius` of `<normal-smoothing>` tune it
- Keep the custom paints of prefabs when loading them in another world
- Cache the grass atlases on disk for faster loading and quality changes
- Use less memory by keeping no CPU copy of textures only needed on the GPU
- Stop re-uploading game textures while loading at reduced texture quality,
  unless a bundled texture needs larger mips than that quality keeps loaded
- Dump textures much faster in the background, optionally a single channel or ID
- Load worlds despite unusable paint textures: log the reason and show the
  missing-paint symbol, or a default normal or MOER map
- For modders: name the packed material map `MOER` for block paints and `AOST`
  for grass, `Specular` is still accepted for both
- For modders: add `<trace-textures value="true"/>` to report paint textures that
  waste memory, loading time or quality
- For modders: use one large image, texture array or color for a multi-tile paint,
  instead of listing all tiles
- For modders: replace single channels of game textures with `<opaque>`, missing
  channels now keep the original instead of a flat default
- For modders: remove `<opaque-texture>`, use `<opaque>` with the same ID instead
- For modders: accept bundle textures that are 2, 4 or more times too large
- For modders: use `@modfolder` for every image file in a list
- Fix blurry image files at reduced quality and worlds not loading with some of them
- Prefix log messages with the mod name
- Replace the `deferred` and `immediate` smoothing settings with `gpu` and `cpu`,
  the old values select `gpu` and log a warning
- For modders: keep `ct grasshelper` running when an image cannot be decoded
- For modders: `ct grasshelper` rebuilds the grass atlases when an image changes
- For modders: `Utils/OcbTextureUtils.cs` can be copied into other mods
- For modders: `ResetQualitySettings` no longer changes the texture quality

### Version 1.0.0

- Let later block-paint definitions replace earlier settings for the same ID.
- Persist paint IDs through 1023 while preserving existing worlds.
- Keep extended paint on items and across block, selection, prefab edits.
- Stage and recover prefab saves; protect unsaved edits during bulk operations.
- Split guides covering block paints, grass/plants, and console commands.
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
