// Humanoid クリップを Playables でアバターの Animator（Humanoid）に流す。
// 層 0: 全身（アイドルのクロスフェード、一回だけの身振り）
// 層 1: 頭だけ（うなずき、首かしげ）
// 層 2: 脚だけ（座ったときの脚。重みで立つ・座るを切り替える）
using System;
using UnityEngine;
using UnityEngine.Animations;
using UnityEngine.Playables;

namespace SrdCompanion.Motion
{
    sealed class BodyAnimator : IDisposable
    {
        const float HeadFadeIn = 0.12f;
        const float HeadFadeOut = 0.25f;

        PlayableGraph _graph;
        AnimationLayerMixerPlayable _layers;
        AnimationMixerPlayable _base;
        readonly AnimationClip[] _baseClips = new AnimationClip[2];
        int _current;           // 今の主入力（0 か 1）
        float _fade = 1f;       // 主入力の重み
        float _fadeSpeed;
        AnimationClip _oneShot;
        float _oneShotEnd;
        AnimationClip _resume;   // 一回だけの身振りのあとに戻るクリップ
        AnimationClip _headClip;
        float _headStart, _headEnd;

        public bool IsValid => _graph.IsValid();
        public AnimationClip CurrentLoop => _oneShot != null ? _resume : _baseClips[_current];
        public bool HeadBusy => _headClip != null;

        public BodyAnimator(Animator animator)
        {
            animator.applyRootMotion = false;
            animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
            animator.runtimeAnimatorController = null;

            _graph = PlayableGraph.Create("SrdcBody");
            _graph.SetTimeUpdateMode(DirectorUpdateMode.GameTime);
            var output = AnimationPlayableOutput.Create(_graph, "Body", animator);
            _layers = AnimationLayerMixerPlayable.Create(_graph, 3);
            output.SetSourcePlayable(_layers);
            _base = AnimationMixerPlayable.Create(_graph, 2);
            _graph.Connect(_base, 0, _layers, 0);
            _layers.SetInputWeight(0, 1f);
            _layers.SetInputWeight(1, 0f);
            _layers.SetLayerMaskFromAvatarMask(1, HeadMask());
            _layers.SetInputWeight(2, 0f);
            _layers.SetLayerMaskFromAvatarMask(2, LegsMask());
            _graph.Play();
        }

        static AvatarMask HeadMask()
        {
            var m = new AvatarMask();
            for (var p = AvatarMaskBodyPart.Root; p < AvatarMaskBodyPart.LastBodyPart; p++)
                m.SetHumanoidBodyPartActive(p, p == AvatarMaskBodyPart.Head);
            return m;
        }

        static AvatarMask LegsMask()
        {
            var m = new AvatarMask();
            for (var p = AvatarMaskBodyPart.Root; p < AvatarMaskBodyPart.LastBodyPart; p++)
                m.SetHumanoidBodyPartActive(p, p == AvatarMaskBodyPart.LeftLeg || p == AvatarMaskBodyPart.RightLeg);
            return m;
        }

        /// <summary>脚の層に流すクリップ（座った脚。ループ）</summary>
        public void SetLegs(AnimationClip clip)
        {
            if (clip == null) return;
            ReplaceInput(_layers, 2, clip, loop: true);
        }

        /// <summary>脚の層の重み（0: 立つ、1: 座る）</summary>
        public void SetLegsWeight(float weight) => _layers.SetInputWeight(2, Mathf.Clamp01(weight));

        /// <summary>ループするクリップへクロスフェードする</summary>
        public void CrossFade(AnimationClip clip, float seconds)
        {
            if (clip == null) return;
            if (_oneShot != null) { _resume = clip; return; }
            FadeTo(clip, seconds);
        }

        /// <summary>一回だけ全身で再生し、終わったら元のループに戻る</summary>
        public void PlayOnce(AnimationClip clip, float seconds)
        {
            if (clip == null) return;
            _resume = _oneShot != null ? _resume : _baseClips[_current];
            _oneShot = clip;
            _oneShotEnd = Time.time + Mathf.Max(0.1f, clip.length - seconds);
            FadeTo(clip, seconds, loop: false);
        }

        /// <summary>頭だけのクリップを一回再生する</summary>
        public void PlayHead(AnimationClip clip)
        {
            if (clip == null) return;
            ReplaceInput(_layers, 1, clip, loop: false);
            _headClip = clip;
            _headStart = Time.time;
            _headEnd = Time.time + clip.length;
        }

        void FadeTo(AnimationClip clip, float seconds, bool loop = true)
        {
            if (_baseClips[_current] == clip && loop) return;
            int next = _baseClips[_current] == null ? _current : 1 - _current;
            ReplaceInput(_base, next, clip, loop);
            _baseClips[next] = clip;
            if (next == _current)
            {
                _fade = 1f;
                _fadeSpeed = 0f;
            }
            else
            {
                _current = next;
                _fade = 1f - _fade; // 途中から反転してもはねないように
                _fadeSpeed = 1f / Mathf.Max(0.01f, seconds);
            }
            ApplyBaseWeights();
        }

        void ReplaceInput(Playable mixer, int port, AnimationClip clip, bool loop)
        {
            var old = mixer.GetInput(port);
            if (old.IsValid())
            {
                _graph.Disconnect(mixer, port);
                old.Destroy();
            }
            var p = AnimationClipPlayable.Create(_graph, clip);
            p.SetApplyFootIK(false);
            p.SetTime(0);
            if (!loop) p.SetDuration(clip.length);
            _graph.Connect(p, 0, mixer, port);
        }

        void ApplyBaseWeights()
        {
            _base.SetInputWeight(_current, _fade);
            _base.SetInputWeight(1 - _current, _baseClips[1 - _current] != null ? 1f - _fade : 0f);
        }

        public void Tick(float dt)
        {
            if (!IsValid) return;
            if (_fade < 1f)
            {
                _fade = Mathf.Min(1f, _fade + _fadeSpeed * dt);
                ApplyBaseWeights();
            }
            if (_oneShot != null && Time.time >= _oneShotEnd)
            {
                var back = _resume;
                _oneShot = null;
                _resume = null;
                if (back != null) FadeTo(back, 0.4f);
            }
            if (_headClip != null)
            {
                float t = Time.time;
                float w = Mathf.Min(Mathf.Clamp01((t - _headStart) / HeadFadeIn), Mathf.Clamp01((_headEnd - t) / HeadFadeOut));
                _layers.SetInputWeight(1, w);
                if (t >= _headEnd)
                {
                    _layers.SetInputWeight(1, 0f);
                    _headClip = null;
                }
            }
        }

        public void Dispose()
        {
            if (_graph.IsValid()) _graph.Destroy();
        }
    }
}
