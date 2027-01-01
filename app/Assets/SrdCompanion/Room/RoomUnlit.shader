// Unity の Unlit/Texture と Sprites/Default と同じ色で、箱の手前の面より手前だけを描かない（SceneBuilder.ClipAtFront）。
// 2 つの違いは、材質の設定（色を掛けるか、重ね方、デプス、裏面）で表す。窓の外の空は、端末の画面の部屋でも、次の空（_NextTex）と混ぜるために使う。
Shader "SrdCompanion/RoomUnlit"
{
    Properties
    {
        _MainTex("Texture", 2D) = "white" {}
        _Color("Tint", Color) = (1,1,1,1)
        _NextTex("Next Texture", 2D) = "black" {}
        _Blend("Blend", Range(0, 1)) = 0
        [Toggle] _Tinted("Tinted", Float) = 0
        _SrcBlend("Source", Float) = 1
        _DstBlend("Destination", Float) = 0
        _ZWrite("ZWrite", Float) = 1
        _Cull("Cull", Float) = 2
        [HideInInspector] _StageKept("__kept", Float) = 1
    }

    SubShader
    {
        Pass
        {
            Blend [_SrcBlend] [_DstBlend]
            ZWrite [_ZWrite]
            Cull [_Cull]

            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            #include "UnityCG.cginc"
            #include "RoomFront.cginc"
            #include "StageDither.cginc"

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            sampler2D _NextTex;
            float4 _NextTex_ST;
            fixed _Blend;
            fixed _Tinted;

            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 world : TEXCOORD1;
                float2 next : TEXCOORD2;
                fixed4 color : COLOR;
            };

            Varyings Vertex(appdata_full v)
            {
                Varyings o;
                o.position = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.texcoord, _MainTex);
                o.next = TRANSFORM_TEX(v.texcoord, _NextTex);
                o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.color = v.color * _Color;
                return o;
            }

            fixed4 Fragment(Varyings i) : SV_Target
            {
                ClipAtRoomFront(i.world);
                ClipStageKept(i.position.xy);
                fixed4 color = tex2D(_MainTex, i.uv);
                if (_Tinted == 0) return fixed4(lerp(color.rgb, tex2D(_NextTex, i.next).rgb, _Blend), 1);
                color *= i.color;
                color.rgb *= color.a;
                return color;
            }
            ENDCG
        }
    }
}
