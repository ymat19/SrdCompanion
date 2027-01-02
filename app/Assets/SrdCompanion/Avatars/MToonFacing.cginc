// 法線マップは Fragment で読み、結果を v2f の法線に入れて渡す。_NORMALMAP のままだと、frag_forward がもう一度読む。
#ifdef _NORMALMAP
    #define USE_NORMALMAP
    #undef _NORMALMAP
#endif
#include "Packages/com.vrmc.univrm/MToon/Shaders/MToonSM3.cginc"

// 明るくする範囲（UV の最小と最大）、明るくする上限の明るさ、上限より暗い差を残す割合、範囲の U の最小の側で効き始めをなだらかにする幅。
// _LiftBelow が 0 なら、何もしない。
float4 _LiftArea;
float _LiftBelow, _LiftKeep, _LiftFade;

// テクスチャに描かれた濃い陰を、_LiftArea の中だけ、薄くする倍率。色みは変えない。
float Lift(float2 uv)
{
    float light = dot(tex2D(_MainTex, uv).rgb, 1.0 / 3.0);
    if (any(uv < _LiftArea.xy) || any(uv > _LiftArea.zw)) return 1;
    if (light >= _LiftBelow) return 1;
    float lifted = (_LiftBelow - (_LiftBelow - light) * _LiftKeep) / max(light, 0.02);
    return lerp(1, lifted, smoothstep(0, max(_LiftFade, 0.0001), uv.x - _LiftArea.x));
}

float4 Fragment(v2f i, float side : VFACE) : SV_Target
{
    float3 view = normalize(lerp(_WorldSpaceCameraPos.xyz - i.posWorld.xyz, UNITY_MATRIX_V[2].xyz, unity_OrthoParams.w));
    float3 vertexNormal = float3(i.tspace0.z, i.tspace1.z, i.tspace2.z);
    float3 normal = vertexNormal;
#ifdef USE_NORMALMAP
    half3 tangentNormal = UnpackScaleNormal(tex2D(_BumpMap, TRANSFORM_TEX(i.uv0, _MainTex)), _BumpScale);
    normal = float3(dot(i.tspace0, tangentNormal), dot(i.tspace1, tangentNormal), dot(i.tspace2, tangentNormal));
#endif
    // 裏の面でも、頂点の法線が視線の側を向いていれば反転しない。深く折れた布では、頂点の法線が面の向きから 90 度以上ずれ、
    // 面の表裏だけで反転すると、折れ目の中に、光の当たった明るい面が出る。
    normal = normalize(normal) * (side < 0 && dot(vertexNormal, view) < 0 ? -1 : 1);
    // 視線と逆を向いた法線は、視線に垂直な面で折り返す。逆を向いたままだと、frag_forward が反転する。視線と垂直になるまで起こすだけでは、
    // 縁の光（リム）が最大になり、布の折れ目に白い線が出る。
    normal -= view * min(0, 2 * dot(normal, view) - 0.0001);
    i.tspace0.z = normal.x;
    i.tspace1.z = normal.y;
    i.tspace2.z = normal.z;
    float4 color = frag_forward(i);
    float2 uv = TRANSFORM_TEX(i.uv0, _MainTex);
    float lift = Lift(uv);
    if (side >= 0) return float4(color.rgb * lift, color.a);
    // 裏の面は、影の色で描く。法線を視線の側へ向けるので、そのままだと、胸の下や谷間のすき間に見える布の裏が、光の当たった白い小片になる。
    // MToon（UniVRM 0.127.2 の Properties と MToonCore.cginc）に、裏の面だけの色や影の設定は無い。裏の面を描かない（_CullMode 2）と、襟と脇から後ろが透けて見える。明るい側の色より明るくしないのは、MToonCore.cginc と同じ。
    float3 lit = _Color.rgb * tex2D(_MainTex, uv).rgb * lift;
    float3 shade = _ShadeColor.rgb * tex2D(_ShadeTexture, uv).rgb * lift;
#ifdef MTOON_FORWARD_ADD
    return float4(color.rgb * lift * saturate(shade / max(lit, 0.001)), color.a);
#else
    float3 ambient = 0.5 * (ShadeSH9(half4(0, 1, 0, 1)) + ShadeSH9(half4(0, -1, 0, 1)));
    return float4(min(shade * _LightColor0.rgb + ambient * lit, lit), color.a);
#endif
}
