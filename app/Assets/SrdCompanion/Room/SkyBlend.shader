// 6 面の空から、別の 6 面の空へ、徐々に替える（TimeOfDayLight）。Skybox/6 Sided と同じ色、向き、パスの順で、2 つの空を混ぜる。Unity のスカイボックスの
// シェーダーには、2 つの空を混ぜるものが無い。
Shader "SrdCompanion/SkyBlend"
{
    Properties
    {
        _Tint("Tint", Color) = (.5, .5, .5, .5)
        _Exposure("Exposure", Float) = 1
        _Rotation("Rotation", Float) = 0
        _NextTint("Next Tint", Color) = (.5, .5, .5, .5)
        _NextExposure("Next Exposure", Float) = 1
        _Blend("Blend", Range(0, 1)) = 0
        [NoScaleOffset] _FrontTex("Front", 2D) = "grey" {}
        [NoScaleOffset] _BackTex("Back", 2D) = "grey" {}
        [NoScaleOffset] _LeftTex("Left", 2D) = "grey" {}
        [NoScaleOffset] _RightTex("Right", 2D) = "grey" {}
        [NoScaleOffset] _UpTex("Up", 2D) = "grey" {}
        [NoScaleOffset] _DownTex("Down", 2D) = "grey" {}
        [NoScaleOffset] _NextFrontTex("Next Front", 2D) = "grey" {}
        [NoScaleOffset] _NextBackTex("Next Back", 2D) = "grey" {}
        [NoScaleOffset] _NextLeftTex("Next Left", 2D) = "grey" {}
        [NoScaleOffset] _NextRightTex("Next Right", 2D) = "grey" {}
        [NoScaleOffset] _NextUpTex("Next Up", 2D) = "grey" {}
        [NoScaleOffset] _NextDownTex("Next Down", 2D) = "grey" {}
    }

    SubShader
    {
        Tags { "Queue" = "Background" "RenderType" = "Background" "PreviewType" = "Skybox" }
        Cull Off
        ZWrite Off

        CGINCLUDE
        #include "UnityCG.cginc"

        half4 _Tint, _NextTint;
        half _Exposure, _NextExposure;
        float _Rotation;
        half _Blend;

        struct Varyings
        {
            float4 position : SV_POSITION;
            float2 uv : TEXCOORD0;
        };

        Varyings Vertex(float4 position : POSITION, float2 uv : TEXCOORD0)
        {
            float s, c;
            sincos(_Rotation * UNITY_PI / 180.0, s, c);
            Varyings o;
            o.position = UnityObjectToClipPos(float3(mul(float2x2(c, -s, s, c), position.xz), position.y).xzy);
            o.uv = uv;
            return o;
        }

        half4 Mixed(half4 from, half4 fromDecode, half4 to, half4 toDecode)
        {
            half3 a = DecodeHDR(from, fromDecode) * _Tint.rgb * unity_ColorSpaceDouble.rgb * _Exposure;
            half3 b = DecodeHDR(to, toDecode) * _NextTint.rgb * unity_ColorSpaceDouble.rgb * _NextExposure;
            return half4(lerp(a, b, _Blend), 1);
        }
        ENDCG

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _FrontTex, _NextFrontTex;
            half4 _FrontTex_HDR, _NextFrontTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_FrontTex, i.uv), _FrontTex_HDR, tex2D(_NextFrontTex, i.uv), _NextFrontTex_HDR); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _BackTex, _NextBackTex;
            half4 _BackTex_HDR, _NextBackTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_BackTex, i.uv), _BackTex_HDR, tex2D(_NextBackTex, i.uv), _NextBackTex_HDR); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _LeftTex, _NextLeftTex;
            half4 _LeftTex_HDR, _NextLeftTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_LeftTex, i.uv), _LeftTex_HDR, tex2D(_NextLeftTex, i.uv), _NextLeftTex_HDR); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _RightTex, _NextRightTex;
            half4 _RightTex_HDR, _NextRightTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_RightTex, i.uv), _RightTex_HDR, tex2D(_NextRightTex, i.uv), _NextRightTex_HDR); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _UpTex, _NextUpTex;
            half4 _UpTex_HDR, _NextUpTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_UpTex, i.uv), _UpTex_HDR, tex2D(_NextUpTex, i.uv), _NextUpTex_HDR); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _DownTex, _NextDownTex;
            half4 _DownTex_HDR, _NextDownTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_DownTex, i.uv), _DownTex_HDR, tex2D(_NextDownTex, i.uv), _NextDownTex_HDR); }
            ENDCG
        }
    }
}
