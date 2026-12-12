// ChatdollKit の ILipSyncHelper を VRM 1.0 で実装する（同梱の VRMuLipSyncHelper は VRM 0.x 用）。
// 口の形は uLipSync 公式の VRM 1.0 部品 uLipSyncExpressionVRM（Assets/uLipSync.Samples.VRM）が書く。ここはそれをアバターに付けて、
// uLipSync の音素（A I U E O）を VRM 1.0 の口の表情（aa ih ou ee oh）に対応させ、uLipSync の結果を流すだけ。
using System;
using System.Linq;
using ChatdollKit.Model;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion.Chatdoll
{
    public class Vrm10uLipSyncHelper : MonoBehaviour, ILipSyncHelper
    {
        static readonly (string phoneme, ExpressionPreset preset)[] Map =
        {
            ("A", ExpressionPreset.aa), ("I", ExpressionPreset.ih), ("U", ExpressionPreset.ou), ("E", ExpressionPreset.ee), ("O", ExpressionPreset.oh),
        };

        uLipSync.uLipSyncExpressionVRM _expression;

        public void ConfigureViseme(GameObject avatarObject)
        {
            var vrm = avatarObject.GetComponent<Vrm10Instance>();
            if (vrm == null || vrm.Vrm == null) throw new InvalidOperationException($"{avatarObject.name} に VRM 1.0 の Vrm10Instance が無い");
            _expression = avatarObject.GetComponent<uLipSync.uLipSyncExpressionVRM>();
            if (_expression == null) _expression = avatarObject.AddComponent<uLipSync.uLipSyncExpressionVRM>();
            _expression.blendShapes.Clear();
            var clips = vrm.Vrm.Expression.Clips.ToList();
            foreach (var (phoneme, preset) in Map)
            {
                // 口の表情（aa ih ou ee oh）が無い VRM は口が動かないので、黙って飛ばさず止める
                var clip = clips.FirstOrDefault(c => c.Preset == preset).Clip
                    ?? throw new InvalidOperationException($"{avatarObject.name} の VRM に口の表情 {preset} が無い");
                _expression.AddBlendShape(phoneme, clip.name);
            }
            var lipSync = GetComponent<uLipSync.uLipSync>();
            lipSync.onLipSyncUpdate.RemoveListener(_expression.OnLipSyncUpdate);
            lipSync.onLipSyncUpdate.AddListener(_expression.OnLipSyncUpdate);
        }

        public void ResetViseme()
        {
            if (_expression == null) return;
            var vrm = _expression.GetComponent<Vrm10Instance>();
            foreach (var (_, preset) in Map) vrm.Runtime.Expression.SetWeight(ExpressionKey.CreateFromPreset(preset), 0f);
        }
    }
}
