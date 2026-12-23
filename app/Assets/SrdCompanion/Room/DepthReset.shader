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

            float4 Vertex(float4 position : POSITION) : SV_POSITION
            {
                float4 clip = UnityObjectToClipPos(position);
                // ちょうど最も遠い値だと、不透明の物のあとに描かれるスカイボックスが、メッシュの範囲を塗る。
                #if defined(UNITY_REVERSED_Z)
                clip.z = clip.w * 1e-4;
                #else
                clip.z = clip.w * (1 - 1e-4);
                #endif
                return clip;
            }

            fixed4 Fragment() : SV_Target { return 0; }
            ENDCG
        }
    }
}
