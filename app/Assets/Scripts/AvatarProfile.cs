using System;
using UnityEngine;

namespace SrdCompanion
{
    // アバターごとの設定。Resources/Avatars/<VRM のファイル名>.json に置く。
    // VRM そのものはライセンス素材で改変できないので、見せ方の違いはここに書く。
    [Serializable]
    public sealed class AvatarProfile
    {
        // 描画しないノード（glTF のノード名。UniVRM は同じ名前の GameObject を作る）。
        public HiddenNode[] hiddenNodes = Array.Empty<HiddenNode>();

        [Serializable]
        public sealed class HiddenNode
        {
            public string name;
            // 何を、なぜ隠すか。読む人のためだけの欄で、コードは使わない。
            public string reason;
        }

        public static AvatarProfile Load(string avatarName)
        {
            var asset = Resources.Load<TextAsset>($"Avatars/{avatarName}");
            return asset != null ? JsonUtility.FromJson<AvatarProfile>(asset.text) : new AvatarProfile();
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
