# Console commands

Open the 7 Days to Die console with **F1** and enter commands while the mod is
loaded. Commands are available as either `ct` or `CustomTextures`; examples
below use the shorter `ct` alias.

## Dump a texture atlas

```text
ct dump <mesh> [id] [albedo|normal|moer|aost]
ct dump stop
```

Supported mesh names are `opaque`, `terrain`, `grass`, `models`, `transparent`,
`water`, and `decals`. A dump writes PNGs under `export/<mesh>` in the game
directory; block-paint output includes albedo, normal, and MOER slices, with
albedo files using the `.albedo.png` suffix. Grass output includes the albedo,
normal, and AOST atlases.

Add `albedo`, `normal`, or `moer` (`aost` for grass) to dump only that channel;
`diffuse` and `specular` are accepted as aliases. For `opaque`, add a numeric
texture ID from `ct uvs opaque` to dump only the tiles of that mosaic:

```text
ct dump opaque normal
ct dump opaque 811
ct dump opaque 811 normal
```

Dumps run in the background: textures are read back from the GPU without
stalling the game, and PNG files are encoded and written on worker threads.
Only one dump can run at a time. Use `ct dump stop` to cancel it; files already
written remain. A dump also stops if its atlas changes, for example during
texture reload; wait for the reload to finish and run it again. Progress is
reported in the log every two seconds, followed by a message on completion.

Block paints and other texture arrays are dumped at the size of the current
texture quality; select full texture quality to get them at full size. Single 2D
textures, such as the grass atlases, are always dumped at full size.

## Inspect UV mappings

```text
ct uvs <mesh>
```

Use a supported mesh name from the list above. The command logs each mapped
index, texture name, and UV rectangle, followed by the mapping capacity. For
block-paint overrides and reloads, use the numeric atlas texture ID shown by
`ct uvs opaque`—not the named ID from a pack’s XML.

## Inspect or change the block-paint shader

```text
ct shader
ct shader status
ct shader on
ct shader off
ct shader toggle
ct shader reload
ct shader load <bundle?asset>
ct load shader [bundle?asset]
```

`ct shader` and `ct shader status` report whether the custom shader is selected
and active. `on`, `off`, and `toggle` change the in-memory selection; the
configured selection is restored when world-global settings are loaded again.
`reload` reloads the configured or currently selected shader. `load` selects
and loads a shader from a bundle asset path. The equivalent `ct load shader`
command reloads the current selection, and its optional argument selects
another `bundle?asset` path for the current graphics API.

The custom shader cannot be disabled while multiple texture banks or BC5
block-paint normals are active. A replacement bundle must support the
texture-bank properties and variants in use, plus the required BC5 and
normal-range properties when those features are enabled. See the [shader
guide](paint-shader.md) before substituting a shader bundle.

## Reload a block-paint texture mosaic

```text
ct load texture <id>
ct load texture <id> unload
ct load texture <id> <albedo|normal|moer> <image.png>
```

These commands require an active client world with the block-paint arrays
loaded. `<id>` is a mapped numeric texture ID from `ct uvs opaque`; the command
reloads or replaces the entire tile mosaic containing that ID.

- `ct load texture <id>` reloads configured paint sources for that mosaic,
  including changed standalone files. It
  checks the sources first and logs why one can't be used. If loading fails, it
  attempts to restore the previous mosaic and reports any restoration failure.
- `ct load texture <id> unload` releases the source bundles from the game’s
  cache without destroying textures already in use. Replace the bundle files,
  then run the first command to load them again.
- The channel form temporarily replaces one mosaic channel from a standalone
  PNG file. `diffuse` aliases `albedo`, and `specular` aliases `moer`. The
  PNG must be a grid of square tiles matching the mosaic, in top-to-bottom,
  left-to-right order. Normal PNGs use RGB normal encoding; the loader moves
  X into alpha for the block-paint conversion path. If loading fails, it
  attempts to restore the previous mosaic and reports any restoration
  failure.

PNG patching supports BC1/DXT1, BC3/DXT5, BC5, RGB24, and RGBA32 destination
arrays (normal images require an alpha channel for X when the destination is
BC3). Height and MicroSplat reloads are not available. Temporary replacements
last until the texture arrays or configured sources are reloaded, or the world
is reloaded.

## Live grass texture helper (mod development)

```text
ct grasshelper <image-base-path> <column> <row>
```

This development helper watches three 512 × 512 files named
`<image-base-path>.albedo.png`, `<image-base-path>.normal.png`, and
`<image-base-path>.aost.png`, then rebuilds the grass atlases with them when
one changes, which takes a few seconds. It needs a world with custom grass
textures. The column and row are zero-based atlas grid coordinates, counted
from the bottom left; use `ct dump grass` to inspect the atlas. Run the command
again to stop the watcher; it also stops when you leave the world. If a rebuild
fails, the reason is logged and the helper waits until one of its three images
changes. This changes only the running game’s atlas and is intended for
iteration, not as a substitute for shipping a configured texture pack.

## Related guides

- [Custom block-paint textures](paint-textures.md)
- [Custom grass and plant textures](grass-textures.md)
