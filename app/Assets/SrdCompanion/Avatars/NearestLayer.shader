// 色を描かずに、デプスだけを先に書く（Unity のマニュアルの「Transparent shader with depth writes」と同じ方法）。半透明の服のメッシュが自分に
// 重なると、下の布が肌を隠して、そこだけ暗くなる（正座の膝。ふくらはぎの靴下が、太ももの靴下の下に入る）。先にデプスを書くと、いちばん手前の
// 1 枚だけが肌に重なる。MToon の設定では直らない。TransparentWithZWrite は、色とデプスを同じパスで書き、描く順はメッシュの三角形の順になる。
Shader "SrdCompanion/NearestLayer"
{
    SubShader
    {
        // 不透明の肌（2000）のあと、MToon の TransparentWithZWrite（2501〜2550）の前に描く。
        Tags { "Queue" = "Transparent-500" "IgnoreProjector" = "True" }
        Pass
        {
            ColorMask 0
            ZWrite On
            Cull Off
            // このあとに同じ位置へ描く布が、計算の誤差で欠けないようにする。
            Offset 1, 1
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
