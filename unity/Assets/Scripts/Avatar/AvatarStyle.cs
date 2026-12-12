// アバターごとの表現の対応表。ビルド時に BuildIOS がアバター設定（unity/Avatars/<id>/profile.json）の intents から作り、
// アバターの Prefab Variant に付ける（アバター固有のものはプレハブと一緒に動く）。AvatarExpression が読む。
// 表情名は VRM 標準の表情名（happy など）か、ビルド時に足したカスタム表情の名前。
using System;
using System.Collections.Generic;
using UnityEngine;

namespace SrdCompanion
{
    public class AvatarStyle : MonoBehaviour
    {
        [Serializable]
        public class Intent
        {
            [Tooltip("emotion.happy、sound.laughing、gesture.hello、state.thinking、state.dozing など")] public string key;
            public string face;
            [Tooltip("話していない間だけ出す口")] public string silentMouth;
            [Tooltip("漫符など。face とは別の層で effectSeconds だけ出す")] public string effect;
            public float effectSeconds = 2f;
            [Tooltip("face を出す秒数。0 なら Cue の長さ（状態はその状態の間）")] public float seconds;
            public float weight = 1f;
        }

        public List<Intent> intents = new List<Intent>();
        [Tooltip("会話が無いまま待機がこれだけ続いたら state.dozing（秒。0 で使わない）")]
        public float dozeAfterSeconds;

        public bool TryGet(string key, out Intent intent)
        {
            foreach (var i in intents)
                if (i.key == key) { intent = i; return true; }
            intent = null;
            return false;
        }
    }
}
