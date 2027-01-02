// 法線マップは Fragment で読み、結果を v2f の法線に入れて渡す。_NORMALMAP のままだと、frag_forward がもう一度読む。
#ifdef _NORMALMAP
    #define USE_NORMALMAP
    #undef _NORMALMAP
#endif
#include "Packages/com.vrmc.univrm/MToon/Shaders/MToonSM3.cginc"

// テクスチャに描かれた濃い陰を、薄くする設定。_LiftBelow より暗い差を、_LiftKeep 倍にする。_LiftBelow が 0 なら、何もしない。
float _LiftBelow, _LiftKeep;

// 陰を薄くする倍率。amount は効かせる割合（0〜1）、blur はぼかした色を使う割合。編み目としわの濃淡を残すよう、編み目より大きくぼかした色（8 画素の平均）から倍率を求める。
// 赤、緑、青を別々に求めるのは、陰の青みを残さないためである。
float3 Lift(float2 uv, float amount, float blur)
{
    float3 sharp = tex2D(_MainTex, uv).rgb;
    float3 soft = tex2Dlod(_MainTex, float4(uv, 0, 3)).rgb;
    if (_LiftBelow <= 0 || amount <= 0) return float3(1, 1, 1);
    // テクスチャの端では、ぼかした色に外の白が混ざり、陰が明るく見積もられる。もとの明るさの 1.2 倍までに抑える。
    float3 shadow = max(lerp(sharp, soft * min(1, 1.2 * dot(sharp, 1) / max(dot(soft, 1), 0.01)), blur), 0.02);
    float3 lifted = _LiftBelow - (_LiftBelow - shadow) * _LiftKeep;
    return lerp(float3(1, 1, 1), max(1, lifted / shadow), amount * step(shadow, _LiftBelow));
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
    // 割合は、AvatarProfile.cs の LiftShade が頂点カラーの赤に入れる（1 から引いた値）。頂点カラーの無いメッシュは白なので、0 になる。
    // 緑は、テクスチャの継ぎ目で 0、ほかで 1。継ぎ目でもぼかした色を使うと、外の白が混ざって陰が薄くならず、袖の下に細い暗い線が残る。
    // MToonCore.cginc は、頂点カラーを使わない。
    float3 lift = Lift(uv, 1 - i.color.r, 0.7 * i.color.g);
    if (side >= 0)
    {
        // リムに掛かる分を減らす。掛けると、腕の縁の光が強くなり、黄みに寄る。MToonCore.cginc（ForwardBase）は、リムの前の色の上限を、_Color と
        // テクスチャの積にする。上限を超えた分は、リムである。影の側では、色が上限より暗く、その差の分だけ、リムにも掛かる。
        float3 base = min(color.rgb, _Color.rgb * tex2D(_MainTex, uv).rgb);
        return float4(base * lift + color.rgb - base, color.a);
    }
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
