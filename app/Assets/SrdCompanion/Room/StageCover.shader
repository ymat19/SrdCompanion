// 家具の、いま画面に映っている範囲のデプスだけを、最も遠い値の近くへ戻す（DanceStage）。あとに描く半透明の舞台（LED パネルの壁と床）が、手前にある
// 家具にも重なり、舞台の不透明度だけで、家具から舞台へ徐々に替わる。手前のアバターのデプスは残す。
// CabinFade で家具を半透明にしないのは、家具がデプスを書いて舞台の壁が家具の形に欠け、半透明の材質が影を受けず、明るさが急に変わるためである。
// DepthReset を使わないのは、手前のアバターのデプスも戻すためである。最も遠い値を書くパスは、元の位置のデプスと比べられないので、
// 映っている範囲を先にステンシルに書く。
Shader "SrdCompanion/StageCover"
{
    Properties
    {
        [HideInInspector] _StageKept("__kept", Float) = 1
        [HideInInspector] _StageCovered("__covered", Float) = 1
    }

    SubShader
    {
        Tags { "Queue" = "Transparent" "IgnoreProjector" = "True" "DisableBatching" = "True" }
        ColorMask 0

        CGINCLUDE
        #include "UnityCG.cginc"
        #include "RoomFront.cginc"
        #include "StageDither.cginc"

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
            return o;
        }

        Varyings FarVertex(float4 position : POSITION)
        {
            Varyings o = Vertex(position);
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
            // 家具を間引いた画素では、家具越しに映るアバターのデプスを残す。
            ClipStageKept(i.position.xy);
            ClipStageCovered(i.position.xy);
            return 0;
        }
        ENDCG

        Pass
        {
            ZWrite Off
            ZTest LEqual
            // 家具を描いたシェーダーと計算の誤差が違っても、同じ面で比較に通るように、少し手前へ寄せる。
            Offset -1, -1
            Stencil
            {
                Ref 128
                ReadMask 128
                WriteMask 128
                Comp Always
                Pass Replace
            }
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            ENDCG
        }

        Pass
        {
            ZWrite On
            ZTest Always
            Cull Off
            Stencil
            {
                Ref 128
                ReadMask 128
                WriteMask 128
                Comp Equal
                Pass Zero
            }
            CGPROGRAM
            #pragma vertex FarVertex
            #pragma fragment Fragment
            ENDCG
        }
    }
}
