// .vrma（VRoid の VRMA_MotionPack など）の読み込みと、今のポーズへのフェード付き重ね合わせ。
// Vrm10Runtime.VrmAnimation は使わない（表情を毎フレーム上書きするため）。
// ControlRig のボーンに直接書き、そのあと Vrm10Instance（実行順 11000）が実ボーンへ写す。
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using UniGLTF;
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
            public RuntimeGltfInstance Instance;
            public Vrm10AnimationInstance Anim;
            public Animation Animation;
            public float Length;
        }

        sealed class Active
        {
            public Clip Clip;
            public float Start, End, MaxWeight;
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

        public async Task LoadAsync(string name, byte[] bytes)
        {
            if (_clips.ContainsKey(name)) return;
            using var data = new GlbBinaryParser(bytes, name).Parse();
            using var loader = new VrmAnimationImporter(new VrmAnimationData(data));
            var instance = await loader.LoadAsync(new ImmediateCaller());
            if (instance == null) return;
            instance.transform.SetParent(_parent, false);
            instance.name = $"VRMA {name}";
            var anim = instance.GetComponent<Vrm10AnimationInstance>();
            anim.ShowBoxMan(false);
            var animation = instance.GetComponent<Animation>();
            animation.playAutomatically = false;
            animation.Stop();
            float length = animation.clip != null ? animation.clip.length : 0f;
            if (animation.clip != null) animation[animation.clip.name].wrapMode = WrapMode.ClampForever;
            _clips[name] = new Clip { Instance = instance, Anim = anim, Animation = animation, Length = length };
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

        /// <summary>今の ControlRig のポーズに、再生中の身振りを重みで重ねる</summary>
        public void Apply(Vrm10RuntimeControlRig rig)
        {
            float now = Time.time;
            _active.RemoveAll(a =>
            {
                if (now < a.End) return false;
                a.Clip.Animation.Stop();
                return true;
            });
            Weight = 0f;
            if (_active.Count == 0 || rig == null) return;

            var sinkT = (ITPoseProvider)rig;
            var hips = rig.GetBoneTransform(HumanBodyBones.Hips);
            var rigRoot = hips.parent;
            var hipsRaw = rigRoot.InverseTransformPoint(hips.position);
            var sinkHipsT = sinkT.GetWorldTransform(HumanBodyBones.Hips).Value.Translation;

            foreach (var a in _active)
            {
                float w = a.Weight(now);
                if (w <= 0f) continue;
                Weight = Mathf.Max(Weight, w);
                var (pose, tpose) = a.Clip.Anim.ControlRig;
                foreach (var (bone, parent) in sinkT.EnumerateBoneParentPairs())
                {
                    var t = rig.GetBoneTransform(bone);
                    if (t == null) continue;
                    t.localRotation = Quaternion.Slerp(t.localRotation, pose.GetNormalizedLocalRotation(bone, parent), w);
                }
                // 腰の位置: Vrm10Retarget と同じく身長比で合わせる
                var srcHipsT = tpose.GetWorldTransform(HumanBodyBones.Hips).Value.Translation;
                float scale = srcHipsT.y != 0f ? sinkHipsT.y / srcHipsT.y : 1f;
                var target = sinkHipsT + (pose.GetRawHipsPosition() - srcHipsT) * scale;
                hipsRaw = Vector3.Lerp(hipsRaw, target, w);
            }
            hips.position = rigRoot.TransformPoint(hipsRaw);
        }

        public void Dispose()
        {
            foreach (var c in _clips.Values)
                if (c.Instance != null) c.Instance.Dispose();
            _clips.Clear();
            _active.Clear();
        }
    }
}
