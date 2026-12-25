// 内装を替える間の暗転（RoomChange）。どのカメラの画面も、全体を _Level 倍に暗くする。板の位置とカメラの向きは使わない。
Shader "SrdCompanion/RoomFade"
{
    SubShader
    {
        Tags { "Queue" = "Overlay" "RenderType" = "Overlay" "IgnoreProjector" = "True" }
        Pass
        {
            ZTest Always
            ZWrite Off
            Cull Off
            // 描画先の不透明度は変えない（OpaqueTarget のコメント）。
            Blend Zero SrcAlpha, Zero One
            CGPROGRAM
            #pragma vertex vert
            #pragma fragment frag
            #include "UnityCG.cginc"
            float _Level;
            float4 vert(float4 vertex : POSITION) : SV_POSITION { return float4(vertex.xy * 2, UNITY_NEAR_CLIP_VALUE, 1); }
            fixed4 frag() : SV_Target { return fixed4(0, 0, 0, _Level); }
            ENDCG
        }
    }
}
