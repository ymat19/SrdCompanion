using System;
using UnityEngine;

namespace SrdCompanion
{
    // アバターごとの設定。Assets/SrdCompanion/Avatars/<VRM のファイル名>.json に置く。
    // VRM そのものはライセンス素材で改変できないので、見せ方の違いはここに書く。
    [Serializable]
    public sealed class AvatarProfile
    {
        // 待機アニメのクリップ（プロジェクトからのパス）。ビルド時に AnimatorController へ組み込む。
        public string idleClip;

        // 普段の待機に混ぜるクリップ（idleClip のほかに）。ModelController.AddIdleAnimation で順に回す。
        public Motion[] idleMixes = Array.Empty<Motion>();

        // 返答のタグ [anim:名前] で動かす身振り。layer が true のものは、待機に重ねる加算のレイヤーに置く
        // （Anime Girl Idle Animations の Readme の「Animation Layers in additive mode」の使い方）。
        public Motion[] gestures = Array.Empty<Motion>();

        [Serializable]
        public sealed class Motion
        {
            // [anim:名前] の名前で、Animator のステートの名前にもする。
            public string name;
            // クリップ（プロジェクトからのパス）。
            public string clip;
            public bool layer;
            // true なら、この身振りの間だけ、見る人の方を向く LookAtIK の重みを 0 に下げる（AvatarLookAt）。頭の向きを
            // 変える身振り（うなずき、首振り）は、LookAtIK がアニメーションのあとで頭を見る人の方へ向け直すと見えなくなる。
            public bool releaseLookAt;
        }

        // 待機（idleClip）、待機に混ぜるクリップ、身振りの順の一覧。待機は名前 idle の Motion にする。
        // Parse のたびに作り直すので、同じ AvatarProfile のインスタンスの中で比べる。
        public Motion[] Motions()
        {
            idle ??= new Motion { name = "idle", clip = idleClip };
            var all = new Motion[1 + idleMixes.Length + gestures.Length];
            all[0] = idle;
            idleMixes.CopyTo(all, 1);
            gestures.CopyTo(all, 1 + idleMixes.Length);
            return all;
        }

        [NonSerialized] Motion idle;

        // ベースのレイヤーの BaseParam の値。0 が idleClip、続いて idleMixes、加算でない gestures の順。
        // AnimatorBuilder（ビルド時）と AvatarGestures（実行時）が、同じ値を使う。
        public int BaseParamOf(Motion motion)
        {
            var index = Array.IndexOf(idleMixes, motion);
            if (index >= 0) return 1 + index;
            var value = 1 + idleMixes.Length;
            foreach (var gesture in gestures)
            {
                if (gesture.layer) continue;
                if (gesture == motion) return value;
                value++;
            }
            throw new ArgumentException($"{motion.name} はベースのレイヤーに無い");
        }

        // 描画しないノード（glTF のノード名。UniVRM は同じ名前の GameObject を作る）。
        public HiddenNode[] hiddenNodes = Array.Empty<HiddenNode>();

        [Serializable]
        public sealed class HiddenNode
        {
            public string name;
            // 何を、なぜ隠すか。読む人のためだけの欄で、コードは使わない。
            public string reason;
        }

        public static AvatarProfile Parse(string json)
        {
            return JsonUtility.FromJson<AvatarProfile>(json);
        }

        public void Apply(GameObject avatar)
        {
            foreach (var hidden in hiddenNodes)
            {
                var node = Find(avatar.transform, hidden.name);
                if (node == null)
                {
                    Debug.LogWarning($"[AvatarProfile] 隠すノード {hidden.name} が見つからない");
                    continue;
                }
                foreach (var renderer in node.GetComponentsInChildren<Renderer>(true))
                {
                    renderer.enabled = false;
                }
            }
        }

        static Transform Find(Transform root, string name)
        {
            if (root.name == name)
            {
                return root;
            }
            foreach (Transform child in root)
            {
                var found = Find(child, name);
                if (found != null)
                {
                    return found;
                }
            }
            return null;
        }
    }
}
