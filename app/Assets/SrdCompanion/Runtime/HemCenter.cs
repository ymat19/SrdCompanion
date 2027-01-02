using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 上着の裾の揺れ骨が、前の位置を持つ座標（UniVRM の VRMSpringBone の m_center）。腰が速く動く間だけ、腰と一緒に動かす。
    // アバターのルートのままだと（AvatarSeat）、ビーズクッションに倒れ込むときなどに、裾が速い腰に置いていかれ、とがって跳ね上がる。腰の骨にすると、
    // 跳ねないが、裾が腰に固定された板のように動き、待機でも揺れない。VRMSpringBone には、動きの一部だけに付いていく設定が無い。
    // 踊る間は動かさない。踊りの裾は、AvatarDance と DanceCloth がルートの座標の揺れに合わせて調整する。
    // 腰の位置を決める処理のあと、揺れ骨（11000）の前に動く。
    [DefaultExecutionOrder(10999)]
    public sealed class HemCenter : MonoBehaviour
    {
        // 腰の動きの速さ（m/s）。SlowSpeed までは付いていかず、FastSpeed からは全部付いていく。
        const float SlowSpeed = 0.15f, FastSpeed = 0.5f;
        // 腰の回転の速さを、この半径（m。腰の中心から裾の先まで）の点の速さに直して比べる。
        const float HemReach = 0.3f;

        Transform root;
        Transform pelvis;
        AvatarDance dance;
        Vector3 lastPosition;
        Quaternion lastRotation;

        // アバターのルートの子に置く。ルートの動き（部屋の移動など）には、いつも付いていく。
        public static void Create(GameObject avatar, Transform pelvis, VRMSpringBone[] springs)
        {
            var center = new GameObject("HemCenter").AddComponent<HemCenter>();
            center.transform.SetParent(avatar.transform, false);
            (center.root, center.pelvis, center.dance) = (avatar.transform, pelvis, FindFirstObjectByType<AvatarDance>());
            (center.lastPosition, center.lastRotation) = center.Pelvis();
            foreach (var spring in springs)
            {
                spring.m_center = center.transform;
                spring.Setup();
            }
        }

        (Vector3, Quaternion) Pelvis() => (root.InverseTransformPoint(pelvis.position), Quaternion.Inverse(root.rotation) * pelvis.rotation);

        void LateUpdate()
        {
            if (Time.deltaTime <= 0f) return;
            var (position, rotation) = Pelvis();
            var move = position - lastPosition;
            var turn = rotation * Quaternion.Inverse(lastRotation);
            var speed = (move.magnitude + Quaternion.Angle(Quaternion.identity, turn) * Mathf.Deg2Rad * HemReach) / Time.deltaTime;
            var share = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(SlowSpeed, FastSpeed, speed)) * (1f - dance.Share);
            if (share > 0f)
            {
                var part = Quaternion.Slerp(Quaternion.identity, turn, share);
                transform.localPosition = lastPosition + move * share + part * (transform.localPosition - lastPosition);
                transform.localRotation = part * transform.localRotation;
            }
            (lastPosition, lastRotation) = (position, rotation);
        }
    }
}
