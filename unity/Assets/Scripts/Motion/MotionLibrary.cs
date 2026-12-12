// 体の動きの素材の一覧。ビルド前処理（Editor/MotionAssetsBuildStep.cs）が Resources に作る。
// - entries: Humanoid のアニメーションクリップ（Asset Store の Anime Girl Idle Animations。アイドル、うなずき等）
// - gestures: 身振りの .vrma（VRoid の VRMA_MotionPack）を UniVRM のインポーターでビルド時に取り込んだもの
// - forwardFromHips: ビルド時にアイドルと身振りをアバターで再生して測った、腰から前へ届く最大の距離（表示空間の前の面に手や顔が出ないよう配置に使う）
// - sit: 座った脚の Humanoid クリップ（ループ）。Assets/Motions/Sit に買ったクリップがあればそれ、無ければビルド時にアバターの座りポーズから作る
// entries と gestures は再配布できないのでリポジトリには入れず、CI が非公開リポジトリから入れる。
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
            public float reach;     // このクリップで指先か顔が腰から前へ出る最大（m、ビルド時に測る）
        }

        [Serializable]
        public struct Gesture
        {
            public string name;     // .vrma のファイル名（拡張子なし、例 VRMA_02）。Cue の clip と同じ
            public GameObject vrma; // UniVRM の .vrma インポーターが作るプレハブ
            public float reach;     // この身振りで指先か顔が腰から前へ出る最大（m、ビルド時に測る）
        }

        public Entry[] entries = Array.Empty<Entry>();
        public Gesture[] gestures = Array.Empty<Gesture>();
        public AnimationClip sit;

        [Tooltip("アイドルと身振りを全部このアバターで再生したとき、指先か顔が腰（Hips）から前へ最も出た距離（m、アバターの前方向で測る）。0 は測っていない")]
        public float forwardFromHips;
        [Tooltip("アイドルのクリップだけでの forwardFromHips（立っていても必ず収める）")]
        public float idleForwardFromHips;
        [Tooltip("forwardFromHips が最大になったクリップと時刻")]
        public string forwardFromHipsSource;

        /// <summary>key を含む最初のクリップ（大文字小文字は区別しない）</summary>
        public AnimationClip Find(string key)
        {
            if (string.IsNullOrEmpty(key) || entries == null) return null;
            foreach (var e in entries)
                if (e.clip != null && e.key != null && e.key.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                    return e.clip;
            return null;
        }

        /// <summary>身振り（.vrma）の、腰から前へ出る最大（m）。分からなければ 0</summary>
        public float GestureReach(string name)
        {
            if (gestures != null)
                foreach (var g in gestures)
                    if (string.Equals(g.name, name, StringComparison.OrdinalIgnoreCase)) return g.reach;
            return 0f;
        }

        /// <summary>クリップの、腰から前へ出る最大（m）。分からなければ 0</summary>
        public float ClipReach(AnimationClip clip)
        {
            if (entries != null)
                foreach (var e in entries)
                    if (e.clip == clip) return e.reach;
            return 0f;
        }

        public static MotionLibrary Load() => Resources.Load<MotionLibrary>(ResourceName);
    }
}
