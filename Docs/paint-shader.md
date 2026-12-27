# Block-paint shader options

Part of the guide to [custom block-paint textures](paint-textures.md).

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
