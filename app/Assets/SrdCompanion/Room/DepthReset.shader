// 色を描かずに、メッシュの範囲のデプスを、奥の壁のすぐ奥まで戻す（RoomFaces.SetBedPresence）。Hidden/Internal-Colored を使わないのは、
// メッシュの位置のデプスしか書けないため。最も遠い値にしないのは、壁の奥にあって後から描かれる雨と霧（WindowRain）が、メッシュの範囲を塗るため。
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
                // 既定の補間では、メッシュの縁の画素で座標が面の外へ外れ、壁に当たらない画素が残る。
                centroid float3 world : TEXCOORD0;
            };

            Varyings Vertex(float4 position : POSITION)
            {
                Varyings o;
                o.world = mul(unity_ObjectToWorld, position).xyz;
                o.position = UnityObjectToClipPos(position);
                return o;
            }

            // 奥の壁のすぐ奥の面（世界の座標の平面。RoomFaces.SetBedPresence が設定する）。
            float4 _SrdBackWall;

            float Fragment(Varyings i) : SV_Depth
            {
                ClipAtRoomFront(i.world);
                // ちょうど最も遠い値だと、不透明の物のあとに描かれるスカイボックスが、メッシュの範囲を塗る。
                float depth = 1e-4;
                float3 ray = i.world - _WorldSpaceCameraPos;
                float slope = dot(_SrdBackWall.xyz, ray);
                float height = dot(_SrdBackWall.xyz, _WorldSpaceCameraPos) + _SrdBackWall.w;
                // カメラが壁の裏にあるときは、最も遠い値のままにする。壁の面にすると、アバターが隠れる。
                if (height > 0 && slope < 0)
                {
                    float4 wall = UnityWorldToClipPos(_WorldSpaceCameraPos - ray * (height / slope));
                    #if defined(UNITY_REVERSED_Z)
                    depth = max(depth, wall.z / wall.w);
                    #else
                    depth = max(depth, 0.5 - 0.5 * wall.z / wall.w);
                    #endif
                }
                #if defined(UNITY_REVERSED_Z)
                return depth;
                #else
                return 1 - depth;
                #endif
            }
            ENDCG
        }
    }
}
