Shader "Ocb/Custom Textures/Opaque Standard"
{
	Properties
	{
		[NoScaleOffset] _MainTex ("Albedo Texture Array", 2DArray) = "white" {}
		[NoScaleOffset] _BumpMap ("Normal Texture Array", 2DArray) = "bump" {}
		[NoScaleOffset] _MetallicGlossMap ("MOER Texture Array", 2DArray) = "black" {}
		[NoScaleOffset] _MainTex1 ("Albedo Texture Array 1", 2DArray) = "white" {}
		[NoScaleOffset] _BumpMap1 ("Normal Texture Array 1", 2DArray) = "bump" {}
		[NoScaleOffset] _MetallicGlossMap1 ("MOER Texture Array 1", 2DArray) = "black" {}
		[NoScaleOffset] _MainTex2 ("Albedo Texture Array 2", 2DArray) = "white" {}
		[NoScaleOffset] _BumpMap2 ("Normal Texture Array 2", 2DArray) = "bump" {}
		[NoScaleOffset] _MetallicGlossMap2 ("MOER Texture Array 2", 2DArray) = "black" {}
		[NoScaleOffset] _MainTex3 ("Albedo Texture Array 3", 2DArray) = "white" {}
		[NoScaleOffset] _BumpMap3 ("Normal Texture Array 3", 2DArray) = "bump" {}
		[NoScaleOffset] _MetallicGlossMap3 ("MOER Texture Array 3", 2DArray) = "black" {}
		[HideInInspector] _OcbBankSize ("Block Paint Texture Bank Size", Float) = 1
		[HideInInspector] [NoScaleOffset] _OcbMosaicLookup ("Mosaic Slice Lookup", 2D) = "black" {}
		[HideInInspector] _OcbMosaicLookupSize ("Mosaic Lookup Width", Float) = 0
		[HideInInspector] _OcbNormalBC5 ("BC5 Block Paint Normals", Float) = 0
		[HideInInspector] [NoScaleOffset] _OcbNormalRange ("Normal Range Lookup", 2D) = "black" {}
		[HideInInspector] _OcbNormalRangeWidth ("Normal Range Lookup Width", Float) = 0
		_OcbGlossyNormalMipFloor ("Glossy Metal Normal Minimum Mip", Float) = 0
		_MaskTex ("Damage Overlay", 2D) = "white" {}
		[NoScaleOffset] _MaskBumpMapTex ("Damage Normal", 2D) = "bump" {}
		_Color ("Color", Color) = (1, 1, 1, 1)
		_Metallic ("Metallic Multiplier", Range(0, 1)) = 1
		_Glossiness ("Smoothness Multiplier", Range(0, 1)) = 1
	}

	SubShader
	{
		Tags { "RenderType"="Opaque" "Queue"="Geometry" }
		LOD 300

		CGPROGRAM
		#pragma target 3.5
		#pragma surface surf Standard fullforwardshadows addshadow vertex:vert
		#pragma multi_compile __ OCB_BANKS_2 OCB_BANKS_3 OCB_BANKS_4

		#include "UnityCG.cginc"

		UNITY_DECLARE_TEX2DARRAY(_MainTex);
		#if defined(UNITY_DECLARE_TEX2DARRAY_NOSAMPLER)
			#define OCB_DECLARE_ARRAY(tex) UNITY_DECLARE_TEX2DARRAY_NOSAMPLER(tex)
			#define OCB_ARRAY_SAMPLER(tex) sampler_MainTex
			#define OCB_SAMPLE_BASE(tex, coord) UNITY_SAMPLE_TEX2DARRAY_SAMPLER(tex, _MainTex, coord)
		#else
			#define OCB_DECLARE_ARRAY(tex) UNITY_DECLARE_TEX2DARRAY(tex)
			#define OCB_ARRAY_SAMPLER(tex) sampler##tex
			#define OCB_SAMPLE_BASE(tex, coord) UNITY_SAMPLE_TEX2DARRAY(tex, coord)
		#endif
		OCB_DECLARE_ARRAY(_BumpMap);
		OCB_DECLARE_ARRAY(_MetallicGlossMap);
		#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
			OCB_DECLARE_ARRAY(_MainTex1);
			OCB_DECLARE_ARRAY(_BumpMap1);
			OCB_DECLARE_ARRAY(_MetallicGlossMap1);
			#if defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
				OCB_DECLARE_ARRAY(_MainTex2);
				OCB_DECLARE_ARRAY(_BumpMap2);
				OCB_DECLARE_ARRAY(_MetallicGlossMap2);
			#endif
			#if defined(OCB_BANKS_4)
				OCB_DECLARE_ARRAY(_MainTex3);
				OCB_DECLARE_ARRAY(_BumpMap3);
				OCB_DECLARE_ARRAY(_MetallicGlossMap3);
			#endif
			#if defined(SHADER_TARGET_SURFACE_ANALYSIS) && !defined(UNITY_SEPARATE_TEXTURE_SAMPLER)
				#define OCB_SAMPLE_ARRAY(tex, samplerState, coord, dx, dy) UNITY_SAMPLE_TEX2DARRAY(tex, coord)
			#else
				#define OCB_SAMPLE_ARRAY(tex, samplerState, coord, dx, dy) tex.SampleGrad(samplerState, coord, dx, dy)
			#endif
		#endif
		sampler2D _MaskTex;
		sampler2D _MaskBumpMapTex;

		fixed4 _Color;
		half _Metallic;
		half _Glossiness;
		float _OcbBankSize;
		sampler2D _OcbMosaicLookup;
		float4 _OcbMosaicLookup_TexelSize;
		float _OcbMosaicLookupSize;
		float _OcbNormalBC5;
		sampler2D _OcbNormalRange;
		float4 _OcbNormalRange_TexelSize;
		float _OcbNormalRangeWidth;
		float _OcbGlossyNormalMipFloor;
		float4 _MainTex_TexelSize;
		float4 _BumpMap_TexelSize;
		float4 _MetallicGlossMap_TexelSize;

		#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
		fixed4 OcbSampleAlbedo(float3 coord, float bank, float2 dx, float2 dy)
		{
			fixed4 result = 0;
			#if defined(OCB_BANKS_4)
				if (bank >= 3.0) result = OCB_SAMPLE_ARRAY(_MainTex3, OCB_ARRAY_SAMPLER(_MainTex3), coord, dx, dy);
				else
			#endif
			#if defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
				if (bank >= 2.0) result = OCB_SAMPLE_ARRAY(_MainTex2, OCB_ARRAY_SAMPLER(_MainTex2), coord, dx, dy);
				else
			#endif
			if (bank >= 1.0) result = OCB_SAMPLE_ARRAY(_MainTex1, OCB_ARRAY_SAMPLER(_MainTex1), coord, dx, dy);
			else result = OCB_SAMPLE_ARRAY(_MainTex, OCB_ARRAY_SAMPLER(_MainTex), coord, dx, dy);
			return result;
		}

		fixed4 OcbSampleMoer(float3 coord, float bank, float2 dx, float2 dy)
		{
			fixed4 result = 0;
			#if defined(OCB_BANKS_4)
				if (bank >= 3.0) result = OCB_SAMPLE_ARRAY(_MetallicGlossMap3, OCB_ARRAY_SAMPLER(_MetallicGlossMap3), coord, dx, dy);
				else
			#endif
			#if defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
				if (bank >= 2.0) result = OCB_SAMPLE_ARRAY(_MetallicGlossMap2, OCB_ARRAY_SAMPLER(_MetallicGlossMap2), coord, dx, dy);
				else
			#endif
			if (bank >= 1.0) result = OCB_SAMPLE_ARRAY(_MetallicGlossMap1, OCB_ARRAY_SAMPLER(_MetallicGlossMap1), coord, dx, dy);
			else result = OCB_SAMPLE_ARRAY(_MetallicGlossMap, OCB_ARRAY_SAMPLER(_MetallicGlossMap), coord, dx, dy);
			return result;
		}

		float4 OcbSampleNormal(float3 coord, float bank, float2 dx, float2 dy)
		{
			float4 result = 0;
			#if defined(OCB_BANKS_4)
				if (bank >= 3.0) result = OCB_SAMPLE_ARRAY(_BumpMap3, OCB_ARRAY_SAMPLER(_BumpMap3), coord, dx, dy);
				else
			#endif
			#if defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
				if (bank >= 2.0) result = OCB_SAMPLE_ARRAY(_BumpMap2, OCB_ARRAY_SAMPLER(_BumpMap2), coord, dx, dy);
				else
			#endif
			if (bank >= 1.0) result = OCB_SAMPLE_ARRAY(_BumpMap1, OCB_ARRAY_SAMPLER(_BumpMap1), coord, dx, dy);
			else result = OCB_SAMPLE_ARRAY(_BumpMap, OCB_ARRAY_SAMPLER(_BumpMap), coord, dx, dy);
			return result;
		}
		#endif

		float3 OcbUnpackNormal(float4 packed, float slice)
		{
			float3 normal = float3(0, 0, 1);
			if (_OcbNormalBC5 > 0.5)
			{
				float4 range = float4(0, 0, 1, 1);
				#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
					if (_OcbNormalRangeWidth >= 1.0 && _OcbNormalRange_TexelSize.y != 0.0)
					{
						float width = floor(_OcbNormalRangeWidth);
						float height = floor(1.0 / abs(_OcbNormalRange_TexelSize.y) + 0.5);
						float2 uv = float2((slice - floor(slice / width) * width + 0.5) / width,
							(floor(slice / width) + 0.5) / height);
						range = tex2Dlod(_OcbNormalRange, float4(uv, 0, 0));
					}
				#endif
				float2 xy = (range.xy + packed.rg * range.zw) * 2.0 - 1.0;
				normal = float3(xy, sqrt(1.0 - saturate(dot(xy, xy))));
			}
			else
			{
				normal = UnpackNormal(packed);
			}
			return normal;
		}

		// Surface analysis does not support the explicit array sampling operations below.
		#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
		float OcbWrap(float value, float period)
		{
			return value - floor(value / period) * period;
		}

		float4 OcbMosaicInfo(float slice)
		{
			float4 result = 0;
			if (_OcbMosaicLookupSize >= 1.0 && _OcbMosaicLookup_TexelSize.y != 0.0)
			{
				float width = floor(_OcbMosaicLookupSize);
				float height = floor(1.0 / abs(_OcbMosaicLookup_TexelSize.y) + 0.5);
				if (slice >= 0.0 && slice < width * height)
				{
					float2 lookupUv = float2((OcbWrap(slice, width) + 0.5) / width,
						(floor(slice / width) + 0.5) / height);
					float4 lookup = tex2Dlod(_OcbMosaicLookup, float4(lookupUv, 0, 0));
					float4 info = float4(floor(lookup.xyz + 0.5), lookup.w);
					if (info.x >= 0.0 && info.y >= 1.0 && info.z >= 1.0 && info.w >= 0.0 &&
						info.x + info.y * info.z <= width * height &&
						slice >= info.x && slice < info.x + info.y * info.z)
						result = info;
				}
			}
			return result;
		}

		float OcbLod(float2 dx, float2 dy, float2 size)
		{
			float2 gx = dx * size, gy = dy * size;
			float footprint = max(dot(gx, gx), dot(gy, gy));
			return clamp(0.5 * log2(max(footprint, 1.0)), 0.0,
				floor(log2(max(size.x, size.y))));
		}

		float OcbAnisoMinLod(float2 dx, float2 dy, float2 size)
		{
			float2 gx = dx * size, gy = dy * size;
			float determinant = abs(gx.x * gy.y - gx.y * gy.x);
			float upperMajor = sqrt(dot(gx, gx) + dot(gy, gy));
			return log2(max(determinant / max(upperMajor, 0.000001), 1.0));
		}

		// Explicit levels make filtering cross slices rather than wrapping each slice.
		float4 OcbLevelSample(float3 coord, float bank, float mip, int channel)
		{
			float4 result = 0;
			if (channel == 0)
			{
				#if defined(OCB_BANKS_4)
					if (bank >= 3.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_MainTex3, _MainTex, coord, mip);
					else
				#endif
				#if defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
					if (bank >= 2.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_MainTex2, _MainTex, coord, mip);
					else
				#endif
				#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
					if (bank >= 1.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_MainTex1, _MainTex, coord, mip);
					else
				#endif
				result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_MainTex, _MainTex, coord, mip);
			}
			else if (channel == 1)
			{
				#if defined(OCB_BANKS_4)
					if (bank >= 3.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_BumpMap3, _MainTex, coord, mip);
					else
				#endif
				#if defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
					if (bank >= 2.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_BumpMap2, _MainTex, coord, mip);
					else
				#endif
				#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
					if (bank >= 1.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_BumpMap1, _MainTex, coord, mip);
					else
				#endif
				result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_BumpMap, _MainTex, coord, mip);
			}
			else
			{
				#if defined(OCB_BANKS_4)
					if (bank >= 3.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_MetallicGlossMap3, _MainTex, coord, mip);
					else
				#endif
				#if defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
					if (bank >= 2.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_MetallicGlossMap2, _MainTex, coord, mip);
					else
				#endif
				#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
					if (bank >= 1.0) result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_MetallicGlossMap1, _MainTex, coord, mip);
					else
				#endif
				result = UNITY_SAMPLE_TEX2DARRAY_SAMPLER_LOD(_MetallicGlossMap, _MainTex, coord, mip);
			}
			return result;
		}

		float4 OcbGradSample(float3 coord, float bank, float2 dx, float2 dy, int channel)
		{
			float4 result = 0;
			#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
				if (channel == 0) result = OcbSampleAlbedo(coord, bank, dx, dy);
				else if (channel == 1) result = OcbSampleNormal(coord, bank, dx, dy);
				else result = OcbSampleMoer(coord, bank, dx, dy);
			#else
				if (channel == 0) result = _MainTex.SampleGrad(OCB_ARRAY_SAMPLER(_MainTex), coord, dx, dy);
				else if (channel == 1) result = _BumpMap.SampleGrad(OCB_ARRAY_SAMPLER(_BumpMap), coord, dx, dy);
				else result = _MetallicGlossMap.SampleGrad(OCB_ARRAY_SAMPLER(_MetallicGlossMap), coord, dx, dy);
			#endif
			return result;
		}

		float4 OcbMosaicTexel(float2 pixel, float2 size, float mip, float4 info, float slice, int channel, float rowDirection, float columnDirection)
		{
			float2 tile = floor(pixel / size);
			float offset = slice - info.x;
			float column = OcbWrap(OcbWrap(offset, info.y) + columnDirection * tile.x, info.y);
			// Local UVs advance rows with v; global projection advances them against v.
			float row = OcbWrap(floor(offset / info.y) + rowDirection * tile.y, info.z);
			float sampleSlice = info.x + row * info.y + column;
			float bank = floor(sampleSlice / _OcbBankSize);
			float localSlice = sampleSlice - bank * _OcbBankSize;
			float2 localPixel = pixel - tile * size;
			return OcbLevelSample(float3((localPixel + 0.5) / size, localSlice), bank, mip, channel);
		}

		float4 OcbMosaicLevel(float2 uv, float2 baseSize, float mip, float4 info, float slice, int channel, float rowDirection, float columnDirection)
		{
			float2 size = max(floor(baseSize / exp2(mip)), 1.0);
			float2 pixel = uv * size - 0.5;
			float2 origin = floor(pixel), weight = frac(pixel);
			float4 bottom = lerp(OcbMosaicTexel(origin, size, mip, info, slice, channel, rowDirection, columnDirection),
				OcbMosaicTexel(origin + float2(1, 0), size, mip, info, slice, channel, rowDirection, columnDirection), weight.x);
			float4 top = lerp(OcbMosaicTexel(origin + float2(0, 1), size, mip, info, slice, channel, rowDirection, columnDirection),
				OcbMosaicTexel(origin + float2(1, 1), size, mip, info, slice, channel, rowDirection, columnDirection), weight.x);
			return lerp(bottom, top, weight.y);
		}

		float4 OcbMosaicSample(float2 uv, float2 dx, float2 dy, float2 size,
			float4 info, float slice, int channel, float mipFloor, float rowDirection, float columnDirection)
		{
			size = max(size, 1.0);
			float maxMip = floor(log2(max(size.x, size.y)));
			float gradientLod = OcbLod(dx, dy, size);
			float lod = min(max(gradientLod, mipFloor), maxMip);
			float2 localUv = frac(uv);
			// Include the coarser trilinear level and the anisotropic footprint.
			float2 mipSize = max(floor(size / exp2(ceil(lod))), 1.0);
			float2 radius = 0.5 / mipSize + 0.5 * (abs(dx) + abs(dy));
			float4 result = 0;
			if (all(localUv > radius) && all(localUv < 1.0 - radius))
			{
				float2 tile = floor(uv);
				float offset = slice - info.x;
				float column = OcbWrap(OcbWrap(offset, info.y) + columnDirection * tile.x, info.y);
				float row = OcbWrap(floor(offset / info.y) + rowDirection * tile.y, info.z);
				float sampleSlice = info.x + row * info.y + column;
				float bank = floor(sampleSlice / _OcbBankSize);
				float3 coord = float3(localUv, sampleSlice - bank * _OcbBankSize);
				if (channel == 1 && mipFloor > 0.0 && mipFloor > OcbAnisoMinLod(dx, dy, size))
					result = OcbLevelSample(coord, bank, lod, channel);
				else result = OcbGradSample(coord, bank, dx, dy, channel);
			}
			else
			{
				float lower = floor(lod), upper = min(lower + 1.0, maxMip);
				result = OcbMosaicLevel(uv, size, lower, info, slice, channel, rowDirection, columnDirection);
				if (upper != lower && lod != lower)
					result = lerp(result, OcbMosaicLevel(uv, size, upper, info, slice, channel, rowDirection, columnDirection), frac(lod));
			}
			return result;
		}

		void OcbApplyMosaic(float2 uv, float2 dx, float2 dy, float slice, float4 info, float rowDirection, float columnDirection,
			inout fixed4 albedo, inout float3 normal, inout fixed4 moer)
		{
			bool mosaic = info.y * info.z > 1.0 && _OcbBankSize > 0.0;
			if (mosaic)
			{
				albedo = OcbMosaicSample(uv, dx, dy, _MainTex_TexelSize.zw, info, slice, 0, 0, rowDirection, columnDirection);
				moer = OcbMosaicSample(uv, dx, dy, _MetallicGlossMap_TexelSize.zw, info, slice, 2, 0, rowDirection, columnDirection);
			}
			float metallic = saturate(moer.r * _Metallic);
			float smoothness = saturate((1.0 - GammaToLinearSpace(moer.aaa).r) * _Glossiness);
			float glossy = smoothstep(0.8, 0.9, metallic) * smoothstep(0.99, 0.998, smoothness);
			float mipFloor = max(info.w, max(_OcbGlossyNormalMipFloor, 0.0) * glossy);
			if (mosaic)
				normal = OcbUnpackNormal(OcbMosaicSample(uv, dx, dy, _BumpMap_TexelSize.zw, info, slice, 1, mipFloor, rowDirection, columnDirection), slice);
			else if (mipFloor > 0.0 && _OcbBankSize > 0.0)
			{
				float2 size = max(_BumpMap_TexelSize.zw, 1.0);
				float gradientLod = OcbLod(dx, dy, size);
				if (mipFloor > OcbAnisoMinLod(dx, dy, size))
				{
					float mip = min(max(gradientLod, mipFloor), floor(log2(max(size.x, size.y))));
					float bank = floor(slice / _OcbBankSize);
					normal = OcbUnpackNormal(OcbLevelSample(float3(uv, slice - bank * _OcbBankSize), bank, mip, 1), slice);
				}
			}
		}
		#endif

		struct OcbAppData
		{
			float4 vertex : POSITION;
			float4 tangent : TANGENT;
			float3 normal : NORMAL;
			float4 texcoord : TEXCOORD0;
			float4 texcoord1 : TEXCOORD1;
			float4 texcoord2 : TEXCOORD2;
			float4 texcoord3 : TEXCOORD3;
			float4 color : COLOR;
			UNITY_VERTEX_INPUT_INSTANCE_ID
		};

		struct Input
		{
			float2 uv_MainTex;
			float2 uv2_MaskTex;
			float4 color : COLOR;
			float3 worldPos;
			float3 geometricNormal;
			float3 meshTangent;
			float3 meshBitangent;
		};

		void vert(inout OcbAppData v, out Input o)
		{
			UNITY_INITIALIZE_OUTPUT(Input, o);
			o.geometricNormal = UnityObjectToWorldNormal(v.normal);
			o.meshTangent = UnityObjectToWorldDir(v.tangent.xyz);
			o.meshBitangent = cross(o.geometricNormal, o.meshTangent)
				* v.tangent.w * unity_WorldTransformParams.w;
		}

		float3 ReorientNormal(float3 baseNormal, float3 detailNormal)
		{
			float3 t = baseNormal + float3(0, 0, 1);
			float3 u = detailNormal * float3(-1, -1, 1);
			return t * dot(t, u) / t.z - u;
		}

		void surf(Input IN, inout SurfaceOutputStandard o)
		{
			#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
				float mosaicSlice = round(IN.color.g);
				float4 mosaicInfo = OcbMosaicInfo(mosaicSlice);
				float2 mosaicDx = ddx(IN.uv_MainTex), mosaicDy = ddy(IN.uv_MainTex);
				float2 mosaicScale = float2(IN.uv_MainTex.x == 0.0 ? 1.0 : IN.uv_MainTex.x,
					IN.uv_MainTex.y == 0.0 ? 1.0 : IN.uv_MainTex.y);
				float3 mosaicSign = float3(IN.geometricNormal.x < 0 ? -1 : 1,
					IN.geometricNormal.y < 0 ? -1 : 1, IN.geometricNormal.z < 0 ? -1 : 1);
				float2 mosaicX = IN.worldPos.zy / mosaicScale * float2(mosaicSign.x, 1);
				float2 mosaicY = IN.worldPos.xz / mosaicScale * float2(mosaicSign.y, 1);
				float2 mosaicZ = IN.worldPos.xy / mosaicScale * float2(-mosaicSign.z, 1);
				float2 mosaicXDx = ddx(mosaicX), mosaicXDy = ddy(mosaicX);
				float2 mosaicYDx = ddx(mosaicY), mosaicYDy = ddy(mosaicY);
				float2 mosaicZDx = ddx(mosaicZ), mosaicZDy = ddy(mosaicZ);
			#endif
			#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
				float virtualIndex = round(IN.color.g);
				float bank = floor(virtualIndex / _OcbBankSize);
				float localIndex = virtualIndex - bank * _OcbBankSize;
				float3 sampleCoord = float3(IN.uv_MainTex, localIndex);
				float2 sampleDx = ddx(IN.uv_MainTex), sampleDy = ddy(IN.uv_MainTex);
				fixed4 albedo = OcbSampleAlbedo(sampleCoord, bank, sampleDx, sampleDy);
				float3 normal = OcbUnpackNormal(OcbSampleNormal(sampleCoord, bank, sampleDx, sampleDy), virtualIndex);
				fixed4 moer = OcbSampleMoer(sampleCoord, bank, sampleDx, sampleDy);
				float2 projectionUv = float2(IN.uv_MainTex.x == 0.0 ? 1.0 : IN.uv_MainTex.x,
					IN.uv_MainTex.y == 0.0 ? 1.0 : IN.uv_MainTex.y);
				float3 gradNormal = IN.geometricNormal;
				float3 gradAxisSign = float3(gradNormal.x < 0 ? -1 : 1, gradNormal.y < 0 ? -1 : 1, gradNormal.z < 0 ? -1 : 1);
				float3 gradCoordX = float3(IN.worldPos.zy / projectionUv * float2(gradAxisSign.x, 1), localIndex);
				float3 gradCoordY = float3(IN.worldPos.xz / projectionUv * float2(gradAxisSign.y, 1), localIndex);
				float3 gradCoordZ = float3(IN.worldPos.xy / projectionUv * float2(-gradAxisSign.z, 1), localIndex);
				float2 coordXDx = ddx(gradCoordX.xy), coordXDy = ddy(gradCoordX.xy);
				float2 coordYDx = ddx(gradCoordY.xy), coordYDy = ddy(gradCoordY.xy);
				float2 coordZDx = ddx(gradCoordZ.xy), coordZDy = ddy(gradCoordZ.xy);
			#else
				float3 sampleCoord = float3(IN.uv_MainTex, IN.color.g);
				fixed4 albedo = UNITY_SAMPLE_TEX2DARRAY(_MainTex, sampleCoord);
				float3 normal = OcbUnpackNormal(OCB_SAMPLE_BASE(_BumpMap, sampleCoord), round(IN.color.g));
				fixed4 moer = OCB_SAMPLE_BASE(_MetallicGlossMap, sampleCoord);
			#endif
			#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
				if (IN.color.a < 0.5)
					OcbApplyMosaic(IN.uv_MainTex, mosaicDx, mosaicDy, mosaicSlice, mosaicInfo, 1.0, 1.0, albedo, normal, moer);
			#endif
			fixed4 damage = tex2D(_MaskTex, IN.uv2_MaskTex);
			float3 damageNormal = UnpackNormal(tex2D(_MaskBumpMapTex, IN.uv2_MaskTex));

			if (IN.color.a >= 0.5)
			{
				float3 n = IN.geometricNormal;
				float3 magnitude = abs(n);
				float3 axisSign = float3(n.x < 0 ? -1 : 1,
					n.y < 0 ? -1 : 1, n.z < 0 ? -1 : 1);
				// The game selects one projection; blending would change texture seams.
				float3 weights = magnitude.x > 0.25 && magnitude.x > magnitude.z + 0.001
					? float3(1, 0, 0) : magnitude.z > 0.25
					? float3(0, 0, 1) : float3(0, 1, 0);
				#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
					float3 coordX = float3(IN.worldPos.zy / projectionUv * float2(axisSign.x, 1), localIndex);
					float3 coordY = float3(IN.worldPos.xz / projectionUv * float2(axisSign.y, 1), localIndex);
					float3 coordZ = float3(IN.worldPos.xy / projectionUv * float2(-axisSign.z, 1), localIndex);
					albedo = OcbSampleAlbedo(coordX, bank, coordXDx, coordXDy) * weights.x
						+ OcbSampleAlbedo(coordY, bank, coordYDx, coordYDy) * weights.y
						+ OcbSampleAlbedo(coordZ, bank, coordZDx, coordZDy) * weights.z;
					moer = OcbSampleMoer(coordX, bank, coordXDx, coordXDy) * weights.x
						+ OcbSampleMoer(coordY, bank, coordYDx, coordYDy) * weights.y
						+ OcbSampleMoer(coordZ, bank, coordZDx, coordZDy) * weights.z;
					float3 normalX = OcbUnpackNormal(OcbSampleNormal(coordX, bank, coordXDx, coordXDy), virtualIndex);
					float3 normalY = OcbUnpackNormal(OcbSampleNormal(coordY, bank, coordYDx, coordYDy), virtualIndex);
					float3 normalZ = OcbUnpackNormal(OcbSampleNormal(coordZ, bank, coordZDx, coordZDy), virtualIndex);
				#else
					float2 singleProjectionScale = IN.uv_MainTex;
					#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
						if (mosaicInfo.y * mosaicInfo.z > 1.0 || mosaicInfo.w > 0.0 || _OcbGlossyNormalMipFloor > 0.0)
							singleProjectionScale = mosaicScale;
					#endif
					float3 coordX = float3(IN.worldPos.zy / singleProjectionScale * float2(axisSign.x, 1), IN.color.g);
					float3 coordY = float3(IN.worldPos.xz / singleProjectionScale * float2(axisSign.y, 1), IN.color.g);
					float3 coordZ = float3(IN.worldPos.xy / singleProjectionScale * float2(-axisSign.z, 1), IN.color.g);

					albedo = UNITY_SAMPLE_TEX2DARRAY(_MainTex, coordX) * weights.x
						+ UNITY_SAMPLE_TEX2DARRAY(_MainTex, coordY) * weights.y
						+ UNITY_SAMPLE_TEX2DARRAY(_MainTex, coordZ) * weights.z;
					moer = OCB_SAMPLE_BASE(_MetallicGlossMap, coordX) * weights.x
						+ OCB_SAMPLE_BASE(_MetallicGlossMap, coordY) * weights.y
						+ OCB_SAMPLE_BASE(_MetallicGlossMap, coordZ) * weights.z;

					float3 normalX = OcbUnpackNormal(OCB_SAMPLE_BASE(_BumpMap, coordX), round(IN.color.g));
					float3 normalY = OcbUnpackNormal(OCB_SAMPLE_BASE(_BumpMap, coordY), round(IN.color.g));
					float3 normalZ = OcbUnpackNormal(OCB_SAMPLE_BASE(_BumpMap, coordZ), round(IN.color.g));
				#endif
				#if !defined(SHADER_TARGET_SURFACE_ANALYSIS)
					float2 selectedUv = weights.x > 0.5 ? mosaicX : weights.y > 0.5 ? mosaicY : mosaicZ;
					float2 selectedDx = weights.x > 0.5 ? mosaicXDx : weights.y > 0.5 ? mosaicYDx : mosaicZDx;
					float2 selectedDy = weights.x > 0.5 ? mosaicXDy : weights.y > 0.5 ? mosaicYDy : mosaicZDy;
					float3 selectedNormal = weights.x > 0.5 ? normalX : weights.y > 0.5 ? normalY : normalZ;
					// The mesh has already selected the world-space mosaic tile.
					float2 mosaicProjectionUv = mosaicInfo.y * mosaicInfo.z > 1.0 ? frac(selectedUv) : selectedUv;
					// Y-negative projection reverses sampled U but not the mesh's column selection.
					float columnDirection = weights.y > 0.5 ? axisSign.y : 1.0;
					OcbApplyMosaic(mosaicProjectionUv, selectedDx, selectedDy, mosaicSlice, mosaicInfo, -1.0, columnDirection, albedo, selectedNormal, moer);
					if (weights.x > 0.5) normalX = selectedNormal;
					else if (weights.y > 0.5) normalY = selectedNormal;
					else normalZ = selectedNormal;
				#endif
				normalX.x *= axisSign.x;
				normalY.x *= axisSign.y;
				normalZ.x *= -axisSign.z;
				normalX = ReorientNormal(float3(n.zy, magnitude.x), normalX);
				normalY = ReorientNormal(float3(n.xz, magnitude.y), normalY);
				normalZ = ReorientNormal(float3(n.xy, magnitude.z), normalZ);
				normalX.z *= axisSign.x;
				normalY.z *= axisSign.y;
				normalZ.z *= axisSign.z;
				float3 worldNormal = normalize(normalX.zyx * weights.x
					+ normalY.xzy * weights.y + normalZ * weights.z);
				normal = float3(dot(worldNormal, IN.meshTangent),
					dot(worldNormal, IN.meshBitangent), dot(worldNormal, n));

				float2 uvDx = ddx(IN.uv2_MaskTex), uvDy = ddy(IN.uv2_MaskTex);
				float3 posDx = ddx(IN.worldPos), posDy = ddy(IN.worldPos);
				float3 damageTangent = posDx * uvDy.y - posDy * uvDx.y;
				float3 damageBitangent = posDy * uvDx.x - posDx * uvDy.x;
				float tangentLength = dot(damageTangent, damageTangent);
				float bitangentLength = dot(damageBitangent, damageBitangent);
				damageTangent = tangentLength > 0.00000001 ? damageTangent * rsqrt(tangentLength) : IN.meshTangent;
				damageBitangent = bitangentLength > 0.00000001 ? damageBitangent * rsqrt(bitangentLength) : IN.meshBitangent;
				float3 damageWorldNormal = normalize(damageTangent * damageNormal.x
					+ damageBitangent * damageNormal.y + worldNormal * damageNormal.z);
				damageNormal = float3(dot(damageWorldNormal, IN.meshTangent),
					dot(damageWorldNormal, IN.meshBitangent), dot(damageWorldNormal, n));
			}

			albedo.rgb = lerp(albedo.rgb, saturate(albedo.rgb * damage.rgb), damage.a);
			o.Albedo = albedo.rgb * _Color.rgb;
			o.Normal = lerp(normal, damageNormal, damage.a);
			o.Metallic = saturate(moer.r * _Metallic);
			o.Occlusion = moer.g * lerp(0.15, 1.0, saturate(IN.color.r));
			o.Emission = albedo.rgb * moer.b;
			o.Smoothness = saturate((1.0 - GammaToLinearSpace(moer.aaa).r) * _Glossiness);
			o.Alpha = albedo.a * _Color.a;
		}
		ENDCG
	}

	FallBack Off
}
