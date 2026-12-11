// Humanoid のアニメーションクリップの一覧（アイドル、うなずき等）。
// 中身は Asset Store の Anime Girl Idle Animations で、再配布できないのでリポジトリには入れない。
// CI でパッケージを展開したあと、ビルド前処理（Editor/MotionLibraryBuildStep.cs）が Resources に作る。
using System;
using UnityEngine;

namespace SrdCompanion.Motion
{
    public class MotionLibrary : ScriptableObject
    {
        public const string ResourceName = "SrdcMotionLibrary";

        [Serializable]
        public struct Entry
        {
            public string key;      // FBX のファイル名（拡張子なし）
            public AnimationClip clip;
        }

        public Entry[] entries = Array.Empty<Entry>();

        /// <summary>key を含む最初のクリップ（大文字小文字は区別しない）</summary>
        public AnimationClip Find(string key)
        {
            if (string.IsNullOrEmpty(key) || entries == null) return null;
            foreach (var e in entries)
                if (e.clip != null && e.key != null && e.key.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                    return e.clip;
            return null;
        }

        public static MotionLibrary Load() => Resources.Load<MotionLibrary>(ResourceName);
    }
}
