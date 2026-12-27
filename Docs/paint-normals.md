# Normal conversion and smoothing

Part of the guide to [custom block-paint textures](paint-textures.md).

BC3 compression leaves blocky steps in shallow normals, which show up in
reflections on glossy paints. This is the edge of a sun reflection on polished
marble with smoothing off (left) and with the settings of the mod (right):

![Reflection on marble without and with
smoothing](../Screens/paint-normal-smoothing.png)

## How normals are processed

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

## Configure the smoothing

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
like brick joints too. To smooth only a few paints more strongly, [treat them
individually](#treat-single-paints) instead.

The reflection from the top of this page with other filters, strengths and radii:

![Reflection on marble with eleven smoothing
settings](../Screens/paint-normal-smoothing-options.png)

The world loading screen shows normal preparation and mosaic processing
progress. In-game texture quality changes repeat the processing before the reload
returns, and a final log message reports the overall duration after all texture
arrays have reloaded. If required hardware or shader support is unavailable, the original
format is kept and a warning is logged.

## Treat single paints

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
