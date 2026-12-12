// しっぽを手続きで動かす（左右の振りと持ち上げ）。会話の状態と、感情・音の Cue で振り方を変える。
// ビルド時に BuildIOS がアバター設定の tail から節と振り方を入れて、アバターの Prefab Variant に付ける。
// 揺れもの（SpringBone）は節の回転を根元から書くので、しっぽの揺れものはビルド時に外してある。
// 体のアニメーション（Humanoid）はしっぽを書かないので、LateUpdate で毎フレーム決めた回転を入れる。
using System;
using System.Collections.Generic;
using UnityEngine;

namespace SrdCompanion.Motion
{
    public class TailMotion : MonoBehaviour
    {
        [Serializable]
        public class Pose
        {
            [Tooltip("idle、listening、thinking、speaking か、感情・音の名前（happy、laughing など）")] public string key;
            [Tooltip("先端での左右の振れ幅（度）")] public float amplitude = 10f;
            [Tooltip("振る速さ（Hz）")] public float frequency = 0.5f;
            [Tooltip("先端での持ち上げ（度、負で垂れる）")] public float lift;
        }

        [Tooltip("根元から先へ")] public Transform[] bones = Array.Empty<Transform>();
        public List<Pose> poses = new List<Pose>();
        [Tooltip("節ごとの位相の遅れ（ラジアン）。先ほど遅れてしなる")] public float phaseLag = 0.6f;
        [Tooltip("振り方の切り替えにかける時間（秒）")] public float blendSeconds = 0.6f;

        Quaternion[] _rest;
        Vector3[] _swayAxis, _liftAxis;
        string _state = "idle";
        string _mood;
        float _moodUntil;
        float _amp, _freq, _lift, _phase;

        void Start()
        {
            int n = bones.Length;
            _rest = new Quaternion[n];
            _swayAxis = new Vector3[n];
            _liftAxis = new Vector3[n];
            var up = transform.up;
            var right = transform.right;
            for (int i = 0; i < n; i++)
            {
                var b = bones[i];
                _rest[i] = b.localRotation;
                // 先へ向かう向きを持ち上げる回転の向きを、右軸の正負で決める
                var next = i + 1 < n ? bones[i + 1].position : b.position + (b.position - (i > 0 ? bones[i - 1].position : transform.position));
                var dir = next - b.position;
                var lifted = Quaternion.AngleAxis(10f, right) * dir;
                var liftAxis = lifted.y >= dir.y ? right : -right;
                var inv = Quaternion.Inverse(b.rotation);
                _swayAxis[i] = inv * up;
                _liftAxis[i] = inv * liftAxis;
            }
            var p = Find(_state) ?? new Pose { amplitude = 0, frequency = 0, lift = 0 };
            _amp = p.amplitude; _freq = p.frequency; _lift = p.lift;
        }

        /// <summary>会話の状態（idle、listening、thinking、speaking）</summary>
        public void SetState(string state) => _state = state;

        /// <summary>感情・音の名前。その振り方が無ければ無視する</summary>
        public void SetMood(string name, float seconds)
        {
            if (Find(name) == null) return;
            _mood = name;
            _moodUntil = Time.time + Mathf.Max(0.5f, seconds);
        }

        Pose Find(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            foreach (var p in poses) if (p.key == key) return p;
            return null;
        }

        void LateUpdate()
        {
            int n = bones.Length;
            if (n == 0 || _rest == null) return;
            if (_mood != null && Time.time >= _moodUntil) _mood = null;
            var target = (_mood != null ? Find(_mood) : null) ?? Find(_state) ?? Find("idle");
            float k = 1f - Mathf.Exp(-Time.deltaTime / Mathf.Max(0.01f, blendSeconds));
            if (target != null)
            {
                _amp = Mathf.Lerp(_amp, target.amplitude, k);
                _freq = Mathf.Lerp(_freq, target.frequency, k);
                _lift = Mathf.Lerp(_lift, target.lift, k);
            }
            _phase = Mathf.Repeat(_phase + Time.deltaTime * _freq * Mathf.PI * 2f, Mathf.PI * 2f);
            // 先端での角度を節に配る
            float swayPer = _amp / n, liftPer = _lift / n;
            for (int i = 0; i < n; i++)
            {
                float sway = swayPer * Mathf.Sin(_phase - i * phaseLag);
                bones[i].localRotation = _rest[i]
                    * Quaternion.AngleAxis(sway, _swayAxis[i])
                    * Quaternion.AngleAxis(liftPer, _liftAxis[i]);
            }
        }
    }
}
