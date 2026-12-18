Shader "Ocb/Custom Textures/Opaque Standard"
{
	Properties
	{
		[NoScaleOffset] _MainTex ("Albedo Texture Array", 2DArray) = "white" {}
		[NoScaleOffset] _BumpMap ("Normal Texture Array", 2DArray) = "bump" {}
		[NoScaleOffset] _MetallicGlossMap ("MOER Texture Array", 2DArray) = "black" {}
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

		#include "UnityCG.cginc"

		UNITY_DECLARE_TEX2DARRAY(_MainTex);
		#if defined(UNITY_DECLARE_TEX2DARRAY_NOSAMPLER)
			#define OCB_DECLARE_ARRAY(tex) UNITY_DECLARE_TEX2DARRAY_NOSAMPLER(tex)
			#define OCB_SAMPLE_BASE(tex, coord) UNITY_SAMPLE_TEX2DARRAY_SAMPLER(tex, _MainTex, coord)
		#else
			#define OCB_DECLARE_ARRAY(tex) UNITY_DECLARE_TEX2DARRAY(tex)
			#define OCB_SAMPLE_BASE(tex, coord) UNITY_SAMPLE_TEX2DARRAY(tex, coord)
		#endif
		OCB_DECLARE_ARRAY(_BumpMap);
		OCB_DECLARE_ARRAY(_MetallicGlossMap);
		sampler2D _MaskTex;
		sampler2D _MaskBumpMapTex;

		fixed4 _Color;
		half _Metallic;
		half _Glossiness;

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

		void vert(inout appdata_full v, out Input o)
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
			float3 sampleCoord = float3(IN.uv_MainTex, IN.color.g);
			fixed4 albedo = UNITY_SAMPLE_TEX2DARRAY(_MainTex, sampleCoord);
			float3 normal = UnpackNormal(OCB_SAMPLE_BASE(_BumpMap, sampleCoord));
			fixed4 moer = OCB_SAMPLE_BASE(_MetallicGlossMap, sampleCoord);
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
