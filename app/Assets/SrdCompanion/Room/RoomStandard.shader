// Unity の Standard シェーダーと同じ描き方で、箱の手前の面より手前だけを描かない（SceneBuilder.ClipAtFront）。Standard のプロパティと
// パスの設定は変えず、フラグメントの関数の前に clip を足す。踊る間の舞台が覆う家具は、端末の画面の部屋でも、StageDither のために使う。Standard には任意の平面で切る設定が無く、SRD プラグインの Spatial Clipping は、
// カメラの射影で切るので、アバターも切れる。
Shader "SrdCompanion/RoomStandard"
{
    Properties
    {
        _Color("Color", Color) = (1,1,1,1)
        _MainTex("Albedo", 2D) = "white" {}
        _Cutoff("Alpha Cutoff", Range(0.0, 1.0)) = 0.5
        _Glossiness("Smoothness", Range(0.0, 1.0)) = 0.5
        _GlossMapScale("Smoothness Scale", Range(0.0, 1.0)) = 1.0
        [Enum(Metallic Alpha,0,Albedo Alpha,1)] _SmoothnessTextureChannel("Smoothness texture channel", Float) = 0
        [Gamma] _Metallic("Metallic", Range(0.0, 1.0)) = 0.0
        _MetallicGlossMap("Metallic", 2D) = "white" {}
        [ToggleOff] _SpecularHighlights("Specular Highlights", Float) = 1.0
        [ToggleOff] _GlossyReflections("Glossy Reflections", Float) = 1.0
        _BumpScale("Scale", Float) = 1.0
        [Normal] _BumpMap("Normal Map", 2D) = "bump" {}
        _Parallax("Height Scale", Range(0.005, 0.08)) = 0.02
        _ParallaxMap("Height Map", 2D) = "black" {}
        _OcclusionStrength("Strength", Range(0.0, 1.0)) = 1.0
        _OcclusionMap("Occlusion", 2D) = "white" {}
        _EmissionColor("Color", Color) = (0,0,0)
        _EmissionMap("Emission", 2D) = "white" {}
        _DetailMask("Detail Mask", 2D) = "white" {}
        _DetailAlbedoMap("Detail Albedo x2", 2D) = "grey" {}
        _DetailNormalMapScale("Scale", Float) = 1.0
        [Normal] _DetailNormalMap("Normal Map", 2D) = "bump" {}
        [Enum(UV0,0,UV1,1)] _UVSec("UV Set for secondary textures", Float) = 0
        [HideInInspector] _Mode("__mode", Float) = 0.0
        [HideInInspector] _SrcBlend("__src", Float) = 1.0
        [HideInInspector] _DstBlend("__dst", Float) = 0.0
        [HideInInspector] _ZWrite("__zw", Float) = 1.0
        [HideInInspector] _StageKept("__kept", Float) = 1.0
        [HideInInspector] _ShadowKept("__shadowKept", Float) = 1.0
    }

    // UnityStandardCoreForward.cginc を使わないのは、Graphics Tier の Tier 1 で定義される UNITY_NO_FULL_STANDARD_SHADER のときに、
    // 世界の座標を渡さない簡易な関数に替わるため。
    CGINCLUDE
    #define UNITY_SETUP_BRDF_INPUT MetallicSetup
    ENDCG

    SubShader
    {
        Tags { "RenderType" = "Opaque" "PerformanceChecks" = "False" }
        LOD 300

        Pass
        {
            Name "FORWARD"
            Tags { "LightMode" = "ForwardBase" }
            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]

            CGPROGRAM
            #pragma target 3.0
            #pragma shader_feature_local _NORMALMAP
            #pragma shader_feature_local _ _ALPHATEST_ON _ALPHABLEND_ON _ALPHAPREMULTIPLY_ON
            #pragma shader_feature _EMISSION
            #pragma shader_feature_local _METALLICGLOSSMAP
            #pragma shader_feature_local _DETAIL_MULX2
            #pragma shader_feature_local _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma shader_feature_local _SPECULARHIGHLIGHTS_OFF
            #pragma shader_feature_local _GLOSSYREFLECTIONS_OFF
            #pragma shader_feature_local _PARALLAXMAP
            #pragma multi_compile_fwdbase
            #pragma multi_compile_fog
            #pragma multi_compile_instancing
            #pragma vertex vertForwardBase
            #pragma fragment Fragment
            #include "UnityStandardCore.cginc"
            #include "RoomFront.cginc"
            #include "StageDither.cginc"

            half4 Fragment(VertexOutputForwardBase i) : SV_Target
            {
                ClipAtRoomFront(IN_WORLDPOS(i));
                ClipStageKept(i.pos.xy);
                return fragForwardBaseInternal(i);
            }
            ENDCG
        }

        Pass
        {
            Name "FORWARD_DELTA"
            Tags { "LightMode" = "ForwardAdd" }
            Blend [_SrcBlend] One
            Fog { Color (0,0,0,0) }
            ZWrite Off
            ZTest LEqual

            CGPROGRAM
            #pragma target 3.0
            #pragma shader_feature_local _NORMALMAP
            #pragma shader_feature_local _ _ALPHATEST_ON _ALPHABLEND_ON _ALPHAPREMULTIPLY_ON
            #pragma shader_feature_local _METALLICGLOSSMAP
            #pragma shader_feature_local _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma shader_feature_local _SPECULARHIGHLIGHTS_OFF
            #pragma shader_feature_local _DETAIL_MULX2
            #pragma shader_feature_local _PARALLAXMAP
            #pragma multi_compile_fwdadd_fullshadows
            #pragma multi_compile_fog
            #pragma vertex vertForwardAdd
            #pragma fragment Fragment
            #include "UnityStandardCore.cginc"
            #include "RoomFront.cginc"
            #include "StageDither.cginc"

            half4 Fragment(VertexOutputForwardAdd i) : SV_Target
            {
                ClipAtRoomFront(IN_WORLDPOS_FWDADD(i));
                ClipStageKept(i.pos.xy);
                return fragForwardAddInternal(i);
            }
            ENDCG
        }

        // アバターを遮る家具を間引いた分だけ、影も薄くする。Standard の同じ名前のパスに、clip だけを足す。
        Pass
        {
            Name "ShadowCaster"
            Tags { "LightMode" = "ShadowCaster" }
            ZWrite On
            ZTest LEqual

            CGPROGRAM
            #pragma target 3.0
            #pragma shader_feature_local _ _ALPHATEST_ON _ALPHABLEND_ON _ALPHAPREMULTIPLY_ON
            #pragma shader_feature_local _METALLICGLOSSMAP
            #pragma shader_feature_local _SMOOTHNESS_TEXTURE_ALBEDO_CHANNEL_A
            #pragma shader_feature_local _PARALLAXMAP
            #pragma multi_compile_shadowcaster
            #pragma multi_compile_instancing
            #pragma vertex vertShadowCaster
            #pragma fragment Fragment
            // Standard は、半透明の材質の影を、Graphics Tier の Semitransparent Shadows が無効だと、不透明度が _Cutoff を下回ったときに一度に消す。
            // 家具の影が急に消えないように、設定に関わらず、不透明度の分だけ画素を間引く。
            #ifdef _ALPHABLEND_ON
            #undef _ALPHABLEND_ON
            #define ROOM_FADE
            #endif
            #include "UnityStandardShadow.cginc"
            #include "StageDither.cginc"

            half4 Fragment(VertexOutput input
            #ifdef UNITY_STANDARD_USE_SHADOW_OUTPUT_STRUCT
                , VertexOutputShadowCaster i
            #endif
            ) : SV_Target
            {
                #ifdef ROOM_FADE
                ClipShadowKept(input.pos.xy, _Color.a);
                #else
                ClipShadowKept(input.pos.xy, 1);
                #endif
                #ifdef UNITY_STANDARD_USE_SHADOW_OUTPUT_STRUCT
                return fragShadowCaster(input, i);
                #else
                return fragShadowCaster(input);
                #endif
            }
            ENDCG
        }
    }
}
