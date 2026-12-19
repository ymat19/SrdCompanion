using System.Linq;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 床を、VRM の SpringBone のコライダーにする（Item 82。寝る前後に、カーディガンの揺れ骨とエプロンのリボンが最大 0.07 m 床へ入った）。
    // 揺れ骨（VRMSpringBone）は、アニメーションと Hips の補正のあとに、重力で垂れる。アバターの体は床の上にあっても、裾の揺れ骨は
    // 床を知らないので、床の下へ垂れた。UniVRM の VRMSpringBoneColliderGroup は球だけなので、アバターの真下に、半径 50 m の球を置き、
    // 上面を床にする（VRM の「VRMSpringBoneColliderGroup」で床や机を作る、VRChat の PhysBone Collider の Plane と同じ使い方）。
    // 球は半径が大きいので、アバターから 1.5 m 離れても、面は 2 cm しか下がらない。アバターのルートの子にして、ルートに追従させる。
    // phone の間にルートを下げた分は、球を上げて打ち消し、床は動かさない。
    [DefaultExecutionOrder(-4)]
    public sealed class FloorSpringCollider : MonoBehaviour
    {
        const float Radius = 50f;
        // 床の面を、この高さ（m）だけ上げる。揺れ骨は、骨の位置を床の上に押し出すが、裾のメッシュは骨の周りに広がるので、骨が床の面に
        // 載ると、メッシュが 4 cm まで床へ入った（ローカルの計測）。骨の半径（0.02 m）に、この分を足して、メッシュを床の上に載せる。
        const float Margin = 0.03f;

        [SerializeField] PropGrounding propGrounding;

        Transform root;
        Transform floor;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            var go = new GameObject("FloorSpringCollider");
            floor = go.transform;
            floor.SetParent(root, false);
            var group = go.AddComponent<VRMSpringBoneColliderGroup>();
            group.Colliders = new[] { new VRMSpringBoneColliderGroup.SphereCollider { Offset = new Vector3(0f, -Radius, 0f), Radius = Radius } };
            var springs = avatar.GetComponentsInChildren<VRMSpringBone>(true);
            foreach (var spring in springs) spring.ColliderGroups = (spring.ColliderGroups ?? new VRMSpringBoneColliderGroup[0]).Append(group).ToArray();
            Debug.Log($"[FloorSpringCollider] 床の球を、揺れ骨 {springs.Length} 個のコライダーに足した");
        }

        void LateUpdate()
        {
            if (floor == null) return;
            floor.localPosition = new Vector3(0f, ((propGrounding != null ? propGrounding.Lowered : 0f) + Margin) / root.lossyScale.y, 0f);
        }
    }
}
