using uLipSync;
using UnityEngine;

namespace SrdCompanion
{
    // uLipSync 3.1.0 の uLipSyncBlendShape.OnApplyBlendShapes は、口の形に対応付けた BlendShape（IMERIS では mouth_a、mouth_i、
    // mouth_u、mouth_e、mouth_o）を、まず全部 0 にしてから口の動きの値を足す。FaceBlendShapeSum（実行順 -100）が先に書いた表情の
    // 母音の値（Niko の mouth_o、Wink と Tear の mouth_u、Doya の mouth_i、Sleep の mouth_u）が、毎フレーム 0 に戻っていた（Item 88）。
    // OnApplyBlendShapes は protected virtual（uLipSync が上書きを想定して公開している）なので、0 に戻す処理を外し、同じフレームに
    // FaceBlendShapeSum が VRMBlendShapeProxy.Apply で書いた表情の値に、口の動きの値を足して、100 で頭打ちにする。
    // 前のフレームの値は積み上がらない。FaceBlendShapeSum が、母音の BlendShape も毎フレーム全クリップの合計で書き直すため。
    public sealed class SrdLipSyncBlendShape : uLipSyncBlendShape
    {
        static readonly string[] vowels = { "A", "I", "U", "E", "O" };
        float[] song;

        // 歌の口の形（A、I、U、E、O の重み。0〜1）。返答の口の形に足す。歌っていなければ null。
        public void SetSong(float[] weights) => song = weights;

        protected override void OnApplyBlendShapes()
        {
            if (!skinnedMeshRenderer) return;
            foreach (var bs in blendShapes)
            {
                if (bs.index < 0) continue;
                var weight = skinnedMeshRenderer.GetBlendShapeWeight(bs.index) + bs.weight * bs.maxWeight * volume * 100f;
                var vowel = song == null ? -1 : System.Array.IndexOf(vowels, bs.phoneme);
                if (vowel >= 0) weight += song[vowel] * 100f;
                skinnedMeshRenderer.SetBlendShapeWeight(bs.index, Mathf.Min(weight, 100f));
            }
        }
    }
}
