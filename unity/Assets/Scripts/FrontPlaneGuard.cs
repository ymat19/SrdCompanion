// アバターの頭と手が ELF-MN1 の表示空間の前の面（Sony プラグインの空間クリッピングの面）を越えないようにする保険。
// 毎フレーム、体の動き（アイドル・身振り・視線 IK）のあと、揺れもの（Vrm10Instance、実行順 11000）の前に、
// 頭と両手の指先の位置を表示空間の座標で測り、越えていればその分だけアバターの root を奥へずらす。戻すときはゆっくり戻す。
using UnityEngine;

namespace SrdCompanion
{
    [DefaultExecutionOrder(10500)]
    public class FrontPlaneGuard : MonoBehaviour
    {
        // 押し戻しを解くときの速さ（表示空間の座標で、奥行きに対する割合/秒）
        const float ReleasePerSecond = 0.3f;

        Transform _origin;
        float _frontZ;
        float _depth;
        Vector3 _baseLocal;
        float _offset;
        bool _engaged;
        (Transform bone, float pad)[] _points;

        /// <summary>origin: 表示空間（SRD マネージャー）、frontZ: 越えてはいけない前の面の z（表示空間の座標、奥が +z）、depth: 表示空間の奥行き</summary>
        public void Init(Transform origin, float frontZ, float depth)
        {
            _origin = origin;
            _frontZ = frontZ;
            _depth = depth;
            _baseLocal = origin.InverseTransformPoint(transform.position);
            var a = GetComponent<Animator>();
            if (a == null || !a.isHuman) { enabled = false; return; }
            var head = a.GetBoneTransform(HumanBodyBones.Head);
            var neck = a.GetBoneTransform(HumanBodyBones.Neck);
            _points = new[]
            {
                // 頭のボーンは首の付け根寄りにあるので、顔の前まで首から頭までの長さを足す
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
            // 一番手前の点（表示空間の座標）
            float nearest = float.MaxValue;
            foreach (var (bone, pad) in _points)
            {
                if (bone == null) continue;
                nearest = Mathf.Min(nearest, _origin.InverseTransformPoint(bone.position).z - pad / scale);
            }
            if (nearest == float.MaxValue) return;
            float over = _frontZ - nearest; // 正なら前の面を越えている
            float target = Mathf.Max(0f, _offset + over);
            if (target > _offset)
            {
                if (!_engaged) Debug.Log($"[front-guard] engaged: {over / _depth:P0} of depth over the front plane");
                _engaged = true;
                _offset = target;
            }
            else
            {
                _offset = Mathf.MoveTowards(_offset, target, ReleasePerSecond * _depth * Time.deltaTime);
                if (_engaged && _offset <= 0f)
                {
                    _engaged = false;
                    Debug.Log("[front-guard] released");
                }
            }
            transform.position = _origin.TransformPoint(_baseLocal + new Vector3(0, 0, _offset));
        }
    }
}
