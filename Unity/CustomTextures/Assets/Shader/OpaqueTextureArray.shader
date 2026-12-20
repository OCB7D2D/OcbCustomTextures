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

		fixed4 OcbSampleNormal(float3 coord, float bank, float2 dx, float2 dy)
		{
			fixed4 result = 0;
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
			#if defined(OCB_BANKS_2) || defined(OCB_BANKS_3) || defined(OCB_BANKS_4)
				float virtualIndex = round(IN.color.g);
				float bank = floor(virtualIndex / _OcbBankSize);
				float localIndex = virtualIndex - bank * _OcbBankSize;
				float3 sampleCoord = float3(IN.uv_MainTex, localIndex);
				float2 sampleDx = ddx(IN.uv_MainTex), sampleDy = ddy(IN.uv_MainTex);
				fixed4 albedo = OcbSampleAlbedo(sampleCoord, bank, sampleDx, sampleDy);
				float3 normal = UnpackNormal(OcbSampleNormal(sampleCoord, bank, sampleDx, sampleDy));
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
				float3 normal = UnpackNormal(OCB_SAMPLE_BASE(_BumpMap, sampleCoord));
				fixed4 moer = OCB_SAMPLE_BASE(_MetallicGlossMap, sampleCoord);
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
					float3 normalX = UnpackNormal(OcbSampleNormal(coordX, bank, coordXDx, coordXDy));
					float3 normalY = UnpackNormal(OcbSampleNormal(coordY, bank, coordYDx, coordYDy));
					float3 normalZ = UnpackNormal(OcbSampleNormal(coordZ, bank, coordZDx, coordZDy));
				#else
					float3 coordX = float3(IN.worldPos.zy / IN.uv_MainTex * float2(axisSign.x, 1), IN.color.g);
					float3 coordY = float3(IN.worldPos.xz / IN.uv_MainTex * float2(axisSign.y, 1), IN.color.g);
					float3 coordZ = float3(IN.worldPos.xy / IN.uv_MainTex * float2(-axisSign.z, 1), IN.color.g);

					albedo = UNITY_SAMPLE_TEX2DARRAY(_MainTex, coordX) * weights.x
						+ UNITY_SAMPLE_TEX2DARRAY(_MainTex, coordY) * weights.y
						+ UNITY_SAMPLE_TEX2DARRAY(_MainTex, coordZ) * weights.z;
					moer = OCB_SAMPLE_BASE(_MetallicGlossMap, coordX) * weights.x
						+ OCB_SAMPLE_BASE(_MetallicGlossMap, coordY) * weights.y
						+ OCB_SAMPLE_BASE(_MetallicGlossMap, coordZ) * weights.z;

					float3 normalX = UnpackNormal(OCB_SAMPLE_BASE(_BumpMap, coordX));
					float3 normalY = UnpackNormal(OCB_SAMPLE_BASE(_BumpMap, coordY));
					float3 normalZ = UnpackNormal(OCB_SAMPLE_BASE(_BumpMap, coordZ));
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
