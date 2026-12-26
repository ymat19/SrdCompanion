// 法線マップは Fragment で読み、結果を v2f の法線に入れて渡す。_NORMALMAP のままだと、frag_forward がもう一度読む。
#ifdef _NORMALMAP
    #define USE_NORMALMAP
    #undef _NORMALMAP
#endif
#include "Packages/com.vrmc.univrm/MToon/Shaders/MToonSM3.cginc"

float4 Fragment(v2f i) : SV_Target
{
    float3 view = normalize(lerp(_WorldSpaceCameraPos.xyz - i.posWorld.xyz, UNITY_MATRIX_V[2].xyz, unity_OrthoParams.w));
    float3 vertexNormal = float3(i.tspace0.z, i.tspace1.z, i.tspace2.z);
    // 視線の側を向いた、ポリゴンの面の法線。VFACE を使わないのは、射影行列が左右反転していると、表裏が入れ替わるため。
    float3 face = cross(ddx(i.posWorld.xyz), ddy(i.posWorld.xyz));
    face *= dot(face, view) < 0 ? -1 : 1;
    float3 normal = vertexNormal;
#ifdef USE_NORMALMAP
    half3 tangentNormal = UnpackScaleNormal(tex2D(_BumpMap, TRANSFORM_TEX(i.uv0, _MainTex)), _BumpScale);
    normal = float3(dot(i.tspace0, tangentNormal), dot(i.tspace1, tangentNormal), dot(i.tspace2, tangentNormal));
#endif
    normal = normalize(normal) * (dot(vertexNormal, face) < 0 ? -1 : 1);
    // 視線と逆を向いた法線は、視線に垂直な面で折り返す。逆を向いたままだと、frag_forward が反転する。視線と垂直になるまで起こすだけでは、
    // 縁の光（リム）が最大になり、布の折れ目に白い線が出る。
    normal -= view * min(0, 2 * dot(normal, view) - 0.0001);
    i.tspace0.z = normal.x;
    i.tspace1.z = normal.y;
    i.tspace2.z = normal.z;
    return frag_forward(i);
}
