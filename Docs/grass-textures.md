# Custom grass and plant textures

OCB Custom Textures lets content packs add entries to the game’s shared grass
and plant texture atlases. It does not include a pack of custom plants itself.
See
[OcbCustomTexturesPlants](https://github.com/OCB7D2D/OcbCustomTexturesPlants)
for working examples, like these flowers and crops:

![Custom flowers, cabbages, tomatoes and wheat](../Screens/grass-plants.jpg)

## Add an atlas entry

Add a `<grass>` entry to `Config/painting.xml`. Give it a unique, stable named
`id`; grass and block-paint IDs share a namespace, so do not reuse another
pack’s ID. Each entry must provide exactly one image for each of the three
channels: Albedo, Normal, and AOST. Grass entries do not accept
comma-separated image lists.

```xml
<configs>
	<append xpath="/paints">
		<grass id="my_pack_poppy">
			<property name="Albedo" value="#@modfolder(MyPlantPack):Resources/Plants.unity3d?assets/poppy_albedo.png"/>
			<property name="Normal" value="#@modfolder(MyPlantPack):Resources/Plants.unity3d?assets/poppy_normal.png"/>
			<property name="AOST" value="#@modfolder(MyPlantPack):Resources/Plants.unity3d?assets/poppy_aost.png"/>
		</grass>
	</append>
</configs>
```

Replace `MyPlantPack` and the asset paths with the actual mod folder and bundle
assets in your pack. `Albedo` is required for every texture configuration;
`Normal` and `AOST` are also required for grass. The old property names `Diffuse`
and `Specular` are still accepted, but `Albedo` and `AOST` are preferred and take
precedence if both are present. Versions before 1.1.0 only know `Specular` and
reject grass entries that only have `AOST`. Property names are case-sensitive.

## Prepare the three source images

![Albedo, Normal and AOST map of a flower, and the three channels of the AOST
map](../Screens/grass-source-textures.png)

Each source image must be exactly 512 × 512 pixels. Export one Albedo, one
Normal, and one AOST image per grass ID. The mod combines your entries with
the game’s existing atlas tiles and supplies the atlas padding and mipmaps; do
not put multiple tiles into a single grass image or list several assets in one
property. Adding many entries increases atlas dimensions and memory use;
loading fails with a diagnostic if the atlas exceeds the graphics device’s
texture-size limit.

The Albedo needs an alpha channel, which cuts out the shape of the plant.

Import the Normal map as a Unity Normal Map asset. The game’s own grass atlas
stores Y gamma-encoded, so flat areas have a Y of about 0.75 instead of 0.5,
while X stays at 0.5. Bundled textures are copied unchanged, so encode Y the
same way to match them. The [live
helper](console-commands.md#live-grass-texture-helper-mod-development) does
this for its PNG file, which must be a regular Normal map.

The AOST map packs the material into its RGB channels. Import it as linear,
with sRGB disabled:

| Channel | Data |
| --- | --- |
| Red | Specular |
| Green | Ambient occlusion |
| Blue | Translucency and smoothness |

The game does not document this layout. It is based on the name of its shader
property (`_Gloss_AO_SSS`) and the shader recreated for
[OcbPrettyGrass](https://github.com/OCB7D2D/OcbPrettyGrass). The [plants sample
pack](https://github.com/OCB7D2D/OcbCustomTexturesPlants) includes a Unity script
that creates all three maps from a single image.

Unlike block-paint textures, grass sources are copied into the grass atlases
and do not use the block-paint [MOER
packing](paint-texture-preparation.md#pack-the-moer-map) or [BC5
processing](paint-normals.md).

## Use the texture in a block

Reference the named ID in the block’s `Texture` property. The core mod resolves
named texture references before the game loads the block XML:

```xml
<block name="my_pack_poppy_block">
	<property name="Texture" value="my_pack_poppy"/>
</block>
```

Keep the ID consistent in your pack and in any block definitions that use it.
If two packs register the same ID, the duplicate is rejected; choose a
distinctive prefix for IDs intended for release.

## Test and troubleshoot

In a client world, use `ct dump grass` to export the current atlas and check
that your entry appears in the expected grid cell. `ct uvs grass` lists the
current UV mappings. See the [console command guide](console-commands.md) for
details and for a live-development helper that watches replacement images.

If loading reports a missing bundled grass source texture, check the mod's
`Resources/Grass.unity3d` installation and reload the world. The previous atlas
mappings are retained rather than pairing the old atlas with newly packed UVs.

The grass atlas is patched on clients, not on dedicated servers. Install the
same content pack on the server and on every client so block definitions
resolve to the same texture names. For an end-to-end example, compare the
[plants sample pack](https://github.com/OCB7D2D/OcbCustomTexturesPlants).

## Atlas cache

The built grass atlases are cached in `OcbCache/GrassAtlas` inside the
game’s user data folder (`%APPDATA%/7DaysToDie` by default on Windows), so
later world loads and texture quality changes are faster. Changed textures or a
new version of the mod build them again. The three most recently used sets are
kept, LZ4 compressed; a set for an 8192 × 4096 atlas takes about 20 MB, depending
on its content. The folder can be deleted at any time.
