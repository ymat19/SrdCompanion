// 色を描かずに、デプスだけを先に書く（Unity のマニュアルの「Transparent shader with depth writes」と同じ方法）。半透明の服のメッシュが自分に
// 重なると、下の布が肌を隠して、そこだけ暗くなる（正座の膝。ふくらはぎの靴下が、太ももの靴下の下に入る）。先にデプスを書くと、いちばん手前の
// 1 枚だけが肌に重なる。MToon の設定では直らない。TransparentWithZWrite は、色とデプスを同じパスで書き、描く順はメッシュの三角形の順になる。
Shader "SrdCompanion/NearestLayer"
{
    SubShader
    {
        // スカイボックス（2500 のあと）より後に描く。先に描くと、デプスを書いた部分に空が描かれず、布の縁に空が透けない。MToon の
        // TransparentWithZWrite の服と髪は、これより後に描くよう、IMERIS.json の renderQueueOffset を 1（2502）にしている。
        Tags { "Queue" = "Transparent-499" "IgnoreProjector" = "True" }
        Pass
        {
            ColorMask 0
            ZWrite On
            Cull Off
            // Offset でデプスを奥にずらさない。ずらすと、ふくらはぎと太ももの布が交わる線の近くで、2 枚とも描かれて暗い線になる。同じ位置へ
            // 描く布は、MToon と同じ UnityObjectToClipPos で計算したデプスが一致するので、ずらさなくても欠けない。
            CGPROGRAM
            #pragma vertex Vertex
            #pragma fragment Fragment
            #include "UnityCG.cginc"

            float4 Vertex(float4 position : POSITION) : SV_POSITION { return UnityObjectToClipPos(position); }

            fixed4 Fragment() : SV_Target { return 0; }
            ENDCG
        }
    }
}
