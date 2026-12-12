// .vrma（VRoid の VRMA_MotionPack など、ビルド時に取り込んだもの）の再生と、今のポーズへのフェード付き重ね合わせ。
// Vrm10Runtime.VrmAnimation は使わない（表情を毎フレーム上書きするため）。
// .vrma の再生結果を Humanoid のポーズ（筋肉の値）として取り、アバターの今のポーズに重みで混ぜる（Unity の Humanoid のリターゲット）。
using System;
using System.Collections.Generic;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion.Motion
{
    sealed class VrmaGestures : IDisposable
    {
        const float FadeIn = 0.3f;
        const float FadeOut = 0.45f;

        sealed class Clip
        {
            public GameObject Instance;
            public Animation Animation;
            public HumanPoseHandler Pose;
            public float Length;
        }

        sealed class Active
        {
            public Clip Clip;
            public float Start, End, MaxWeight;
            // 身振りの最初のフレームの腰の位置（取れるまでは null）
            public Vector3? BodyOrigin;
            public float Weight(float t) =>
                MaxWeight * Mathf.Min(Mathf.Clamp01((t - Start) / FadeIn), Mathf.Clamp01((End - t) / FadeOut));
        }

        readonly Dictionary<string, Clip> _clips = new(StringComparer.OrdinalIgnoreCase);
        readonly List<Active> _active = new();
        readonly Transform _parent;

        public VrmaGestures(Transform parent) => _parent = parent;

        public bool Has(string name) => !string.IsNullOrEmpty(name) && _clips.ContainsKey(name);
        public IEnumerable<string> Names => _clips.Keys;

        /// <summary>今いちばん強く効いている身振りの重み（0..1）</summary>
        public float Weight { get; private set; }

        /// <summary>ビルド時に取り込んだ .vrma（UniVRM のインポーターが作るプレハブ）を名前で登録する</summary>
        public void Add(string name, GameObject vrma)
        {
            if (string.IsNullOrEmpty(name) || vrma == null || _clips.ContainsKey(name)) return;
            var instance = UnityEngine.Object.Instantiate(vrma, _parent, false);
            instance.name = $"VRMA {name}";
            var anim = instance.GetComponent<Vrm10AnimationInstance>();
            if (anim != null) anim.ShowBoxMan(false);
            var animation = instance.GetComponent<Animation>();
            var animator = instance.GetComponent<Animator>();
            if (animation == null || animator == null || animator.avatar == null || !animator.avatar.isHuman)
            {
                Debug.LogWarning($"VrmaGestures: {name}.vrma に Animation か Humanoid が無い");
                UnityEngine.Object.Destroy(instance);
                return;
            }
            animation.playAutomatically = false;
            animation.Stop();
            float length = animation.clip != null ? animation.clip.length : 0f;
            if (animation.clip != null) animation[animation.clip.name].wrapMode = WrapMode.ClampForever;
            var pose = new HumanPoseHandler(animator.avatar, instance.transform);
            _clips[name] = new Clip { Instance = instance, Animation = animation, Length = length, Pose = pose };
        }

        public bool Play(string name, float intensity)
        {
            if (!_clips.TryGetValue(name, out var clip) || clip.Length <= 0f) return false;
            float now = Time.time;
            // 鳴っている身振りはフェードアウトさせて重ねる。同じクリップは頭から
            foreach (var a in _active) a.End = Mathf.Min(a.End, now + FadeOut);
            _active.RemoveAll(a => a.Clip == clip);
            clip.Animation.Stop();
            clip.Animation.Play();
            _active.Add(new Active
            {
                Clip = clip,
                Start = now,
                End = now + clip.Length,
                MaxWeight = intensity > 0f ? Mathf.Clamp01(intensity) : 1f,
            });
            return true;
        }

        public void StopAll()
        {
            float now = Time.time;
            foreach (var a in _active) a.End = Mathf.Min(a.End, now + FadeOut);
        }

        HumanPose _current, _gesture;

        /// <summary>座っている割合（0..1）。座っている間は身振りで脚と腰の位置を動かさない</summary>
        public float Seated { get; set; }

        /// <summary>アバターの今のポーズ（sink）に、再生中の身振りを重みで重ねる</summary>
        public void Apply(HumanPoseHandler sink)
        {
            float now = Time.time;
            _active.RemoveAll(a =>
            {
                if (now < a.End) return false;
                a.Clip.Animation.Stop();
                return true;
            });
            Weight = 0f;
            if (_active.Count == 0 || sink == null) return;

            sink.GetHumanPose(ref _current);
            foreach (var a in _active)
            {
                float w = a.Weight(now);
                if (w <= 0f) continue;
                Weight = Mathf.Max(Weight, w);
                a.Clip.Pose.GetHumanPose(ref _gesture);
                a.BodyOrigin ??= _gesture.bodyPosition;
                GesturePose.Blend(ref _current, ref _gesture, a.BodyOrigin.Value, w, Seated);
            }
            sink.SetHumanPose(ref _current);
        }

        public void Dispose()
        {
            foreach (var c in _clips.Values)
            {
                c.Pose?.Dispose();
                if (c.Instance != null) UnityEngine.Object.Destroy(c.Instance);
            }
            _clips.Clear();
            _active.Clear();
        }
    }

    /// <summary>身振りのポーズを今のポーズに重ねる計算。実行時（VrmaGestures）とビルド時の前方の届く範囲の測定（MotionAssetsBuildStep）で同じものを使う</summary>
    public static class GesturePose
    {
        static bool[] _isLeg;

        /// <summary>Humanoid の脚の筋肉か（脚・足・つま先）</summary>
        public static bool IsLegMuscle(int i)
        {
            if (_isLeg == null)
            {
                _isLeg = new bool[HumanTrait.MuscleCount];
                for (int m = 0; m < _isLeg.Length; m++)
                {
                    var n = HumanTrait.MuscleName[m];
                    _isLeg[m] = n.Contains("Leg") || n.Contains("Foot") || n.Contains("Toes");
                }
            }
            return _isLeg[i];
        }

        /// <summary>
        /// current に gesture を重み w で重ねる。座っている割合 seated（0..1）の分だけ、脚の筋肉と腰の移動は使わない。
        /// 腰の位置は、身振りの最初のフレームの位置 bodyOrigin からの変化分だけを足す。.vrma の腰の位置は収録したリグの root から測った絶対値なので、
        /// そのまま入れると身振りが始まるたびに体ごと前後左右にずれる（屈伸や前傾のような腰の動きは残る）
        /// </summary>
        public static void Blend(ref HumanPose current, ref HumanPose gesture, Vector3 bodyOrigin, float w, float seated)
        {
            float stand = 1f - Mathf.Clamp01(seated);
            for (int i = 0; i < current.muscles.Length; i++)
                current.muscles[i] = Mathf.Lerp(current.muscles[i], gesture.muscles[i], IsLegMuscle(i) ? w * stand : w);
            current.bodyRotation = Quaternion.Slerp(current.bodyRotation, gesture.bodyRotation, w);
            current.bodyPosition += (gesture.bodyPosition - bodyOrigin) * w * stand;
        }
    }
}
