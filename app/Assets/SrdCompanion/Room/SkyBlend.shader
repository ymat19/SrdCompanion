// 6 面の空から、別の 6 面の空へ、徐々に替える（TimeOfDayLight）。Skybox/6 Sided と同じ色、向き、パスの順で、2 つの空を混ぜる。Unity のスカイボックスの
// シェーダーには、2 つの空を混ぜるものが無い。空ごとに _Rotation が違うので、次の空は、面の同じ位置ではなく、視線の向きから面と位置を求めて読む。
Shader "SrdCompanion/SkyBlend"
{
    Properties
    {
        _Tint("Tint", Color) = (.5, .5, .5, .5)
        _Exposure("Exposure", Float) = 1
        _Rotation("Rotation", Float) = 0
        _NextTint("Next Tint", Color) = (.5, .5, .5, .5)
        _NextExposure("Next Exposure", Float) = 1
        _NextRotation("Next Rotation", Float) = 0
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
        // tex2Dgrad を使う。
        #pragma target 3.0
        #include "UnityCG.cginc"

        half4 _Tint, _NextTint;
        half _Exposure, _NextExposure;
        float _Rotation, _NextRotation;
        half _Blend;

        struct Varyings
        {
            float4 position : SV_POSITION;
            float2 uv : TEXCOORD0;
            // 次の空の、回す前の向き。
            float3 next : TEXCOORD1;
        };

        float3 Rotated(float3 position, float degrees)
        {
            float s, c;
            sincos(degrees * UNITY_PI / 180.0, s, c);
            return float3(mul(float2x2(c, -s, s, c), position.xz), position.y).xzy;
        }

        Varyings Vertex(float4 position : POSITION, float2 uv : TEXCOORD0)
        {
            Varyings o;
            o.position = UnityObjectToClipPos(Rotated(position.xyz, _Rotation));
            o.uv = uv;
            o.next = Rotated(position.xyz, _Rotation - _NextRotation);
            return o;
        }

        sampler2D _NextFrontTex, _NextBackTex, _NextLeftTex, _NextRightTex, _NextUpTex, _NextDownTex;
        half4 _NextFrontTex_HDR, _NextBackTex_HDR, _NextLeftTex_HDR, _NextRightTex_HDR, _NextUpTex_HDR, _NextDownTex_HDR;

        // d を、面の横、縦、奥の成分に直す。Left の面が +X にあるのは、Skybox/6 Sided の並び（SkyBeforeBed.Sides）と同じ。
        float3 FrontSide(float3 d) { return float3(d.x, d.y, d.z); }
        float3 BackSide(float3 d) { return float3(-d.x, d.y, -d.z); }
        float3 LeftSide(float3 d) { return float3(-d.z, d.y, d.x); }
        float3 RightSide(float3 d) { return float3(d.z, d.y, -d.x); }
        float3 UpSide(float3 d) { return float3(d.x, -d.z, d.y); }
        float3 DownSide(float3 d) { return float3(d.x, d.z, -d.y); }

        // 面の境目で mip が飛んで線が出ないように、uv の変化の量を、向きの変化の量から求める。
        #define SAMPLE_SIDE(side) { float3 p = side##Side(d), px = side##Side(dx), py = side##Side(dy); float2 at = p.xy / p.z; \
            color = DecodeHDR(tex2Dgrad(_Next##side##Tex, at * 0.5 + 0.5, (px.xy - at * px.z) / p.z * 0.5, (py.xy - at * py.z) / p.z * 0.5), _Next##side##Tex_HDR); }

        half3 NextSky(float3 d)
        {
            float3 dx = ddx(d), dy = ddy(d), size = abs(d);
            half3 color = 0;
            UNITY_BRANCH
            if (size.y >= size.x && size.y >= size.z)
            {
                if (d.y > 0) SAMPLE_SIDE(Up) else SAMPLE_SIDE(Down)
            }
            else if (size.z >= size.x)
            {
                if (d.z > 0) SAMPLE_SIDE(Front) else SAMPLE_SIDE(Back)
            }
            else
            {
                if (d.x > 0) SAMPLE_SIDE(Left) else SAMPLE_SIDE(Right)
            }
            return color;
        }

        half4 Mixed(half4 from, half4 fromDecode, float3 next)
        {
            half3 a = DecodeHDR(from, fromDecode) * _Tint.rgb * unity_ColorSpaceDouble.rgb * _Exposure;
            half3 b = NextSky(next) * _NextTint.rgb * unity_ColorSpaceDouble.rgb * _NextExposure;
            return half4(lerp(a, b, _Blend), 1);
        }
        ENDCG

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _FrontTex;
            half4 _FrontTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_FrontTex, i.uv), _FrontTex_HDR, i.next); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _BackTex;
            half4 _BackTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_BackTex, i.uv), _BackTex_HDR, i.next); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _LeftTex;
            half4 _LeftTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_LeftTex, i.uv), _LeftTex_HDR, i.next); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _RightTex;
            half4 _RightTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_RightTex, i.uv), _RightTex_HDR, i.next); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _UpTex;
            half4 _UpTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_UpTex, i.uv), _UpTex_HDR, i.next); }
            ENDCG
        }

        Pass
        {
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            sampler2D _DownTex;
            half4 _DownTex_HDR;
            half4 Fragment(Varyings i) : SV_Target { return Mixed(tex2D(_DownTex, i.uv), _DownTex_HDR, i.next); }
            ENDCG
        }
    }
}
