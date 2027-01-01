#ifndef SRDCOMPANION_STAGE_DITHER_INCLUDED
#define SRDCOMPANION_STAGE_DITHER_INCLUDED

// 舞台が現れる間と消える間に、家具を画素ごとに間引いて薄くする（DanceStage）。半透明の材質で薄くすると、家具が影を受けなくなり、替えた
// フレームで明るさが変わる。Unity の UNITY_APPLY_DITHER_CROSSFADE を使わないのは、unity_LODFade を LODGroup が決めるので、スクリプトから不透明度を
// 渡せず、段階も 16 しか無いためである。模様は Jorge Jimenez の Interleaved Gradient Noise（SIGGRAPH 2014）。

// 家具を描く画素の割合（0〜1）と、舞台を重ねる画素の割合（0〜_StageKept）。同じ模様で決めるので、舞台を重ねる画素には、必ず家具がある。
float _StageKept;
// 影の割合。舞台のために間引く間は、影を薄くしない。影は舞台の床が覆うので、間引いて、まだらの影を見せる必要が無い。
float _ShadowKept;
float _StageCovered;

float StageNoise(float2 pixel)
{
    return frac(52.9829189 * frac(dot(floor(pixel), float2(0.06711056, 0.00583715)))) * 0.998 + 0.001;
}

void ClipStageKept(float2 pixel)
{
    clip(_StageKept - StageNoise(pixel));
}

void ClipShadowKept(float2 pixel, float alpha)
{
    // アバターを遮る家具は、不透明度 0.2（RoomFaces.OccludedAlpha）で止まる。そこで影が 0 になるようにし、点々の影を残さない。
    clip((_ShadowKept * alpha - 0.2) / 0.8 - StageNoise(pixel));
}

void ClipStageCovered(float2 pixel)
{
    clip(_StageCovered - StageNoise(pixel));
}

#endif
