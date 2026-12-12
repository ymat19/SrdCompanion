// アバターの頭と手が ELF-MN1 の表示空間の前の面（Sony プラグインの空間クリッピングの面）を越えないようにする。
// 毎フレーム、体の動き（アイドル・身振り・視線 IK）のあと、揺れもの（Vrm10Instance、実行順 11000）の前に、
// 頭と両手の指先をアバターの root から見た位置で取り、配置したときの root の位置と向き（固定）に当てはめて表示空間の z を出す。
// 押し戻し量はそのポーズだけから決める（今の root の位置は使わないので、押した結果が次の測定に戻らない）。上限は奥の壁までの余裕。
using UnityEngine;

namespace SrdCompanion
{
    [DefaultExecutionOrder(10500)]
    public class FrontPlaneGuard : MonoBehaviour
    {
        // 押し戻しを解くときの速さ（奥行きに対する割合/秒）
        const float ReleasePerSecond = 0.3f;

        Transform _origin;
        float _frontZ, _maxPush, _depth;
        Vector3 _basePosition;
        Quaternion _baseRotation;
        float _push;
        bool _engaged, _capped;
        (Transform bone, float pad)[] _points;

        /// <summary>
        /// 配置の直後に呼ぶ。origin: 表示空間（SRD マネージャー）、frontZ: 前の面の z、maxPush: 奥へ押せる上限、depth: 奥行き（すべて表示空間の座標、奥が +z）
        /// </summary>
        public void Init(Transform origin, float frontZ, float maxPush, float depth)
        {
            _origin = origin;
            _frontZ = frontZ;
            _maxPush = Mathf.Max(0f, maxPush);
            _depth = depth;
            _basePosition = transform.position;
            _baseRotation = transform.rotation;
            var a = GetComponent<Animator>();
            if (a == null || !a.isHuman) { enabled = false; return; }
            var head = a.GetBoneTransform(HumanBodyBones.Head);
            var neck = a.GetBoneTransform(HumanBodyBones.Neck);
            _points = new[]
            {
                // 頭のボーンは首寄りにあるので、首から頭までの長さを足して顔の前までとする
                (head, head != null && neck != null ? Vector3.Distance(head.position, neck.position) : 0f),
                Tip(a, HumanBodyBones.LeftMiddleDistal, HumanBodyBones.LeftMiddleIntermediate, HumanBodyBones.LeftHand),
                Tip(a, HumanBodyBones.RightMiddleDistal, HumanBodyBones.RightMiddleIntermediate, HumanBodyBones.RightHand),
            };
        }

        /// <summary>指先: 中指の末節に、その手前の節の長さを足す。指のボーンが無ければ手首</summary>
        static (Transform, float) Tip(Animator a, HumanBodyBones distal, HumanBodyBones intermediate, HumanBodyBones hand)
        {
            var d = a.GetBoneTransform(distal);
            var i = a.GetBoneTransform(intermediate);
            if (d != null && i != null) return (d, Vector3.Distance(d.position, i.position));
            return (a.GetBoneTransform(hand), 0f);
        }

        void LateUpdate()
        {
            if (_origin == null || _points == null) return;
            float scale = Mathf.Max(1e-6f, _origin.lossyScale.z);
            float nearest = float.MaxValue;
            foreach (var (bone, pad) in _points)
            {
                if (bone == null) continue;
                // root から見た位置を、配置したときの root（固定）に置いて測る
                var atBase = _basePosition + _baseRotation * transform.InverseTransformPoint(bone.position);
                nearest = Mathf.Min(nearest, _origin.InverseTransformPoint(atBase).z - pad / scale);
            }
            if (nearest == float.MaxValue) return;

            float need = Mathf.Clamp(_frontZ - nearest, 0f, _maxPush);
            if (need >= _push)
            {
                if (need > 0f && !_engaged) Debug.Log($"[front-guard] engaged: {need / _depth:P0} of depth");
                if (need >= _maxPush && _maxPush > 0f && !_capped) Debug.Log("[front-guard] capped at the back wall");
                _engaged |= need > 0f;
                _capped = need >= _maxPush && _maxPush > 0f;
                _push = need;
            }
            else
            {
                _push = Mathf.MoveTowards(_push, need, ReleasePerSecond * _depth * Time.deltaTime);
                _capped = false;
                if (_engaged && _push <= 0f)
                {
                    _engaged = false;
                    Debug.Log("[front-guard] released");
                }
            }
            transform.position = _basePosition + _origin.TransformVector(new Vector3(0, 0, _push));
        }
    }
}
