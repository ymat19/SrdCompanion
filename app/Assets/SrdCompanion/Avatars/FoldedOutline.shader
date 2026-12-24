// 膝を深く曲げたときに、膝の裏の布の上に出る輪郭線を隠す（FoldedOutline.cs）。輪郭線は、MToon の輪郭線のパスをそのまま描く。
// その前に、膝の裏の布だけを、デプスの中で _Pull（m）だけカメラに寄せる。画面での位置は変わらないので、布の外側に出る脚の外形の線は残る。
// MToon の設定では直らない。_OutlineWidthTexture で膝の裏の輪郭線を消すと、膝の裏が脚の外形になる向きで、外形の線も消える。
Shader "SrdCompanion/FoldedOutline"
{
    // UsePass のパスは、このシェーダーの Properties から値を読む。MToon.shader の Properties と同じにする。
    Properties
    {
        _Cutoff ("Alpha Cutoff", Range(0, 1)) = 0.5
        _Color ("Lit Color + Alpha", Color) = (1,1,1,1)
        _ShadeColor ("Shade Color", Color) = (0.97, 0.81, 0.86, 1)
        [NoScaleOffset] _MainTex ("Lit Texture + Alpha", 2D) = "white" {}
        [NoScaleOffset] _ShadeTexture ("Shade Texture", 2D) = "white" {}
        _BumpScale ("Normal Scale", Float) = 1.0
        [Normal] _BumpMap ("Normal Texture", 2D) = "bump" {}
        _ReceiveShadowRate ("Receive Shadow", Range(0, 1)) = 1
        [NoScaleOffset] _ReceiveShadowTexture ("Receive Shadow Texture", 2D) = "white" {}
        _ShadingGradeRate ("Shading Grade", Range(0, 1)) = 1
        [NoScaleOffset] _ShadingGradeTexture ("Shading Grade Texture", 2D) = "white" {}
        _ShadeShift ("Shade Shift", Range(-1, 1)) = 0
        _ShadeToony ("Shade Toony", Range(0, 1)) = 0.9
        _LightColorAttenuation ("Light Color Attenuation", Range(0, 1)) = 0
        _IndirectLightIntensity ("Indirect Light Intensity", Range(0, 1)) = 0.1
        [HDR] _RimColor ("Rim Color", Color) = (0,0,0)
        [NoScaleOffset] _RimTexture ("Rim Texture", 2D) = "white" {}
        _RimLightingMix ("Rim Lighting Mix", Range(0, 1)) = 0
        [PowerSlider(4.0)] _RimFresnelPower ("Rim Fresnel Power", Range(0, 100)) = 1
        _RimLift ("Rim Lift", Range(0, 1)) = 0
        [NoScaleOffset] _SphereAdd ("Sphere Texture(Add)", 2D) = "black" {}
        [HDR] _EmissionColor ("Color", Color) = (0,0,0)
        [NoScaleOffset] _EmissionMap ("Emission", 2D) = "white" {}
        [NoScaleOffset] _OutlineWidthTexture ("Outline Width Tex", 2D) = "white" {}
        _OutlineWidth ("Outline Width", Range(0.01, 1)) = 0.5
        _OutlineScaledMaxDistance ("Outline Scaled Max Distance", Range(1, 10)) = 1
        _OutlineColor ("Outline Color", Color) = (0,0,0,1)
        _OutlineLightingMix ("Outline Lighting Mix", Range(0, 1)) = 1
        [NoScaleOffset] _UvAnimMaskTexture ("UV Animation Mask", 2D) = "white" {}
        _UvAnimScrollX ("UV Animation Scroll X", Float) = 0
        _UvAnimScrollY ("UV Animation Scroll Y", Float) = 0
        _UvAnimRotation ("UV Animation Rotation", Float) = 0

        [HideInInspector] _MToonVersion ("_MToonVersion", Float) = 39
        [HideInInspector] _DebugMode ("_DebugMode", Float) = 0.0
        [HideInInspector] _BlendMode ("_BlendMode", Float) = 0.0
        [HideInInspector] _OutlineWidthMode ("_OutlineWidthMode", Float) = 0.0
        [HideInInspector] _OutlineColorMode ("_OutlineColorMode", Float) = 0.0
        [HideInInspector] _CullMode ("_CullMode", Float) = 2.0
        [HideInInspector] _OutlineCullMode ("_OutlineCullMode", Float) = 1.0
        [HideInInspector] _SrcBlend ("_SrcBlend", Float) = 1.0
        [HideInInspector] _DstBlend ("_DstBlend", Float) = 0.0
        [HideInInspector] _ZWrite ("_ZWrite", Float) = 1.0
        [HideInInspector] _AlphaToMask ("_AlphaToMask", Float) = 0.0
    }
    SubShader
    {
        Pass
        {
            ColorMask 0
            ZWrite On
            Cull Off
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            #include "UnityCG.cginc"

            #define MAX_AREAS 8
            float _Pull;
            int _AreaCount;
            // UV の矩形（xMin、yMin、xMax、yMax）。
            float4 _Areas[MAX_AREAS];

            float4 Vertex(float4 position : POSITION, float2 uv : TEXCOORD0) : SV_POSITION
            {
                float inside = 0;
                for (int i = 0; i < _AreaCount; i++)
                    inside = max(inside, step(_Areas[i].x, uv.x) * step(_Areas[i].y, uv.y) * step(uv.x, _Areas[i].z) * step(uv.y, _Areas[i].w));
                // 範囲の外は、MToon と同じ計算のデプスのままにする。
                if (inside == 0) return UnityObjectToClipPos(position);
                float3 view = UnityObjectToViewPos(position);
                return UnityViewToClipPos(view - normalize(view) * _Pull);
            }

            fixed4 Fragment() : SV_Target { return 0; }
            ENDCG
        }

        UsePass "VRM/MToon/FORWARD_BASE_ONLY_OUTLINE"
    }
}
