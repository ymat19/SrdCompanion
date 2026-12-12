// ChatdollKit の ILipSyncHelper を VRM 1.0 で実装する（同梱の VRMuLipSyncHelper は VRM 0.x 用）。
// ChatdollKit の uLipSyncHelper と同じく、このオブジェクト（AudioSource と uLipSync がある）に口の形を書く部品を付け、
// uLipSync の結果（A I U E O）を VRM 1.0 の口の表情 aa ih ou ee oh に書く。uLipSync の VRM 1.0 サンプル（uLipSyncExpressionVRM）と同じやり方。
using ChatdollKit.Model;
using uLipSync;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion.Chatdoll
{
    public class Vrm10uLipSyncHelper : MonoBehaviour, ILipSyncHelper
    {
        public void ResetViseme()
        {
            var bs = GetComponent<Vrm10LipSyncExpression>();
            if (bs != null) bs.Clear();
        }

        public void ConfigureViseme(GameObject avatarObject)
        {
            var bs = GetComponent<Vrm10LipSyncExpression>();
            if (bs == null) bs = gameObject.AddComponent<Vrm10LipSyncExpression>();
            bs.vrm = avatarObject.GetComponent<Vrm10Instance>();
            var lipSync = GetComponent<uLipSync.uLipSync>();
            if (lipSync != null)
            {
                lipSync.onLipSyncUpdate.RemoveListener(bs.OnLipSyncUpdate);
                lipSync.onLipSyncUpdate.AddListener(bs.OnLipSyncUpdate);
            }
        }
    }

    /// <summary>uLipSync の音素の重みを VRM 1.0 の口の表情に書く</summary>
    public class Vrm10LipSyncExpression : uLipSyncBlendShape
    {
        public Vrm10Instance vrm;

        static readonly (string phoneme, ExpressionKey key)[] Map =
        {
            ("A", ExpressionKey.Aa), ("I", ExpressionKey.Ih), ("U", ExpressionKey.Ou), ("E", ExpressionKey.Ee), ("O", ExpressionKey.Oh),
        };

        void Awake()
        {
            blendShapes.Clear();
            foreach (var (phoneme, _) in Map) blendShapes.Add(new BlendShapeInfo { phoneme = phoneme, index = 0, maxWeight = 1f });
            blendShapes.Add(new BlendShapeInfo { phoneme = "N", index = -1 });
            blendShapes.Add(new BlendShapeInfo { phoneme = "-", index = -1 });
        }

        public void Clear()
        {
            if (vrm == null || vrm.Runtime == null) return;
            foreach (var (_, key) in Map) vrm.Runtime.Expression.SetWeight(key, 0f);
        }

        protected override void OnApplyBlendShapes()
        {
            if (vrm == null || vrm.Runtime == null) return;
            foreach (var bs in blendShapes)
            {
                foreach (var (phoneme, key) in Map)
                {
                    if (bs.phoneme != phoneme) continue;
                    vrm.Runtime.Expression.SetWeight(key, bs.weight * bs.maxWeight * volume);
                }
            }
        }
    }
}
