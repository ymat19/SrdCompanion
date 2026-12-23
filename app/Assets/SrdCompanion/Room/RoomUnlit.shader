// Unity の Unlit/Texture と Sprites/Default と同じ色で、箱の手前の面より手前だけを描かない（SceneBuilder.ClipAtFront）。
// 2 つの違いは、材質の設定（色を掛けるか、重ね方、デプス、裏面）で表す。
Shader "SrdCompanion/RoomUnlit"
{
    Properties
    {
        _MainTex("Texture", 2D) = "white" {}
        _Color("Tint", Color) = (1,1,1,1)
        [Toggle] _Tinted("Tinted", Float) = 0
        _SrcBlend("Source", Float) = 1
        _DstBlend("Destination", Float) = 0
        _ZWrite("ZWrite", Float) = 1
        _Cull("Cull", Float) = 2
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

            sampler2D _MainTex;
            float4 _MainTex_ST;
            fixed4 _Color;
            fixed _Tinted;

            struct Varyings
            {
                float4 position : SV_POSITION;
                float2 uv : TEXCOORD0;
                float3 world : TEXCOORD1;
                fixed4 color : COLOR;
            };

            Varyings Vertex(appdata_full v)
            {
                Varyings o;
                o.position = UnityObjectToClipPos(v.vertex);
                o.uv = TRANSFORM_TEX(v.texcoord, _MainTex);
                o.world = mul(unity_ObjectToWorld, v.vertex).xyz;
                o.color = v.color * _Color;
                return o;
            }

            fixed4 Fragment(Varyings i) : SV_Target
            {
                ClipAtRoomFront(i.world);
                fixed4 color = tex2D(_MainTex, i.uv);
                if (_Tinted == 0) return fixed4(color.rgb, 1);
                color *= i.color;
                color.rgb *= color.a;
                return color;
            }
            ENDCG
        }
    }
}
