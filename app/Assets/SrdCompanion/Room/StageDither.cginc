#ifndef SRDCOMPANION_STAGE_DITHER_INCLUDED
#define SRDCOMPANION_STAGE_DITHER_INCLUDED

// 舞台が現れる間と消える間に、家具を画素ごとに間引いて薄くする（DanceStage）。半透明の材質で薄くすると、家具が影を受けなくなり、替えた
// フレームで明るさが変わる。Unity の UNITY_APPLY_DITHER_CROSSFADE を使わないのは、unity_LODFade を LODGroup が決めるので、スクリプトから不透明度を
// 渡せず、段階も 16 しか無いためである。窓の外の空の板（RoomInterior.SetSkyKept）も、同じ方法で薄くする。模様は Jorge Jimenez の Interleaved Gradient Noise（SIGGRAPH 2014）。

// 家具を描く画素の割合（0〜1）と、舞台を重ねる画素の割合（0〜_StageKept）。同じ模様で決めるので、舞台を重ねる画素には、必ず家具がある。
// _StageKept が 1 より大きいときは、残す画素を反転し、_StageKept - 1 の割合だけ描く。2 - k にすると、k で描く物が描かない画素だけを埋める。
float _StageKept;
float _StageCovered;

float StageNoise(float2 pixel)
{
    return frac(52.9829189 * frac(dot(floor(pixel), float2(0.06711056, 0.00583715)))) * 0.998 + 0.001;
}

void ClipStageKept(float2 pixel)
{
    float noise = StageNoise(pixel);
    clip(_StageKept > 1 ? noise - (2 - _StageKept) : _StageKept - noise);
}

void ClipStageCovered(float2 pixel)
{
    clip(_StageCovered - StageNoise(pixel));
}

#endif
