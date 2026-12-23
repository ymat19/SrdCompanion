// 色を描かずに、メッシュの範囲のデプスを、アバターより遠い値に戻す（RoomFaces.SetBedPresence）。Hidden/Internal-Colored を使わないのは、
// メッシュの位置のデプスしか書けないため。
Shader "SrdCompanion/DepthReset"
{
    SubShader
    {
        Tags { "Queue" = "AlphaTest" "IgnoreProjector" = "True" }
        Pass
        {
            ColorMask 0
            ZWrite On
            ZTest Always
            Cull Off
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            #include "UnityCG.cginc"
            #include "RoomFront.cginc"

            struct Varyings
            {
                float4 position : SV_POSITION;
                float3 world : TEXCOORD0;
            };

            Varyings Vertex(float4 position : POSITION)
            {
                Varyings o;
                o.world = mul(unity_ObjectToWorld, position).xyz;
                o.position = UnityObjectToClipPos(position);
                // ちょうど最も遠い値だと、不透明の物のあとに描かれるスカイボックスが、メッシュの範囲を塗る。
                #if defined(UNITY_REVERSED_Z)
                o.position.z = o.position.w * 1e-4;
                #else
                o.position.z = o.position.w * (1 - 1e-4);
                #endif
                return o;
            }

            fixed4 Fragment(Varyings i) : SV_Target
            {
                ClipAtRoomFront(i.world);
                return 0;
            }
            ENDCG
        }
    }
}
