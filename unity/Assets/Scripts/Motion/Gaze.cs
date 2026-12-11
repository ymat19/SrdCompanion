// 視線と頭の向き。目は VRM の LookAt（Vrm10Instance.LookAtTarget）、首と背骨は IGazeSolver が回す。
// Final IK があれば FinalIKGazeSolver（Assets/MotionFinalIK）、無ければ SimpleGazeSolver を使う。
using System;
using UnityEngine;

namespace SrdCompanion.Motion
{
    /// <summary>ControlRig のボーン（正規化済み、T ポーズで回転 0）に対して視線の IK を解く</summary>
    public interface IGazeSolver
    {
        /// <param name="root">モデルのルート（forward が正面）</param>
        /// <param name="spine">腰から首まで（下から順、null は除く）</param>
        void Initiate(Transform root, Transform[] spine, Transform head);
        /// <param name="bodyWeight">背骨の寄与（0..1）</param>
        void Solve(Vector3 target, float weight, float bodyWeight);
    }

    public static class GazeSolvers
    {
        /// <summary>Final IK のアダプタが起動時に差し替える</summary>
        public static Func<IGazeSolver> Factory = () => new SimpleGazeSolver();
    }

    /// <summary>Final IK が無いときの代わり。首と頭を目標へ回す（角度制限つき）</summary>
    public sealed class SimpleGazeSolver : IGazeSolver
    {
        const float MaxYaw = 60f, MaxPitch = 35f;
        Transform _root, _head;
        Transform[] _spine;

        public void Initiate(Transform root, Transform[] spine, Transform head)
        {
            _root = root;
            _spine = spine;
            _head = head;
        }

        public void Solve(Vector3 target, float weight, float bodyWeight)
        {
            if (_head == null || weight <= 0f) return;
            // 首（背骨の最後）に 3 割、頭に 7 割。背骨には bodyWeight ぶん少しだけ
            int n = _spine.Length;
            for (int i = 0; i < n; i++)
            {
                bool neck = i == n - 1;
                float share = neck ? 0.3f : bodyWeight * 0.1f;
                Turn(_spine[i], target, weight * share);
            }
            Turn(_head, target, weight);
        }

        void Turn(Transform bone, Vector3 target, float amount)
        {
            if (bone == null || amount <= 0f) return;
            // 正規化ボーンなので、骨の「正面」は rotation * root 基準の forward
            var rootRot = _root.rotation;
            var forward = bone.rotation * Quaternion.Inverse(rootRot) * _root.forward;
            var dir = target - _head.position;
            if (dir.sqrMagnitude < 1e-6f) return;
            // 角度をモデルの正面基準で制限する
            var local = Quaternion.Inverse(rootRot) * dir.normalized;
            float yaw = Mathf.Clamp(Mathf.Atan2(local.x, local.z) * Mathf.Rad2Deg, -MaxYaw, MaxYaw);
            float pitch = Mathf.Clamp(-Mathf.Asin(Mathf.Clamp(local.y, -1f, 1f)) * Mathf.Rad2Deg, -MaxPitch, MaxPitch);
            var clamped = rootRot * (Quaternion.Euler(pitch, yaw, 0) * Vector3.forward);
            var delta = Quaternion.FromToRotation(forward, clamped);
            bone.rotation = Quaternion.Slerp(Quaternion.identity, delta, Mathf.Clamp01(amount)) * bone.rotation;
        }
    }

    /// <summary>どこを見るかを決める。相手（カメラ）を見つつ、ときどき目をそらす</summary>
    sealed class GazeTargeting
    {
        readonly System.Random _rng = new();
        float _nextGlance, _glanceEnd;
        Vector3 _glanceOffset;
        Vector3 _smoothed;
        bool _hasSmoothed;
        float _weight;

        public Vector3 Point => _smoothed;
        public float Weight => _weight;

        float Range(float a, float b) => a + (float)_rng.NextDouble() * (b - a);

        public void Tick(Vector3 viewer, Vector3 headPos, Transform root, MotionState state, float gestureWeight, float dt)
        {
            float now = Time.time;
            float desiredWeight;
            Vector3 offset = Vector3.zero;
            float dist = Vector3.Distance(viewer, headPos);
            switch (state)
            {
                case MotionState.Listening:
                    desiredWeight = 1f;
                    break;
                case MotionState.Thinking:
                    // 考えるときは斜め上を見る
                    desiredWeight = 0.7f;
                    offset = (root.up * 0.35f + root.right * 0.25f) * dist;
                    break;
                case MotionState.Speaking:
                    desiredWeight = 0.9f;
                    break;
                default:
                    desiredWeight = 0.85f;
                    break;
            }
            // ときどき目をそらす（聞いているときは控えめ）
            if (now >= _nextGlance && state != MotionState.Listening && state != MotionState.Thinking)
            {
                _glanceEnd = now + Range(0.5f, 1.4f);
                _nextGlance = _glanceEnd + Range(3.5f, 9f);
                _glanceOffset = (root.right * Range(-0.35f, 0.35f) + root.up * Range(-0.2f, 0.1f)) * dist;
            }
            if (now < _glanceEnd) offset += _glanceOffset;
            // 全身の身振り中は IK を弱める
            desiredWeight *= 1f - 0.7f * Mathf.Clamp01(gestureWeight);

            var goal = viewer + offset;
            float k = 1f - Mathf.Exp(-dt * 8f);
            _smoothed = _hasSmoothed ? Vector3.Lerp(_smoothed, goal, k) : goal;
            _hasSmoothed = true;
            _weight = Mathf.MoveTowards(_weight, desiredWeight, dt * 1.5f);
        }
    }
}
