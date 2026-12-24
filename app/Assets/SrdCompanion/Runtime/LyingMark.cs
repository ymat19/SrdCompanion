using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 横になるアクティビティ（Activity.lying）の間、頭の横に出る記号（AvatarProfile.lyingMark。寝顔の emotion_zzZ）を、頭の上になる側に出す。
    // IMERIS の記号は、顔のメッシュの頂点を BlendShape が頭の左へ出す実装で、頭の骨だけに付く。横を向いて寝ると、左が真下になり、
    // 記号はマットレスの中に入って、画面に出ない。UniVRM の BlendShape の適用と ChatdollKit の FaceController に、位置を変える設定は無い。
    // 記号の頂点を、頭の子に足した骨に付け替えて、その骨だけを動かす。BlendShape の値は読むだけで、書き換えない。
    // 頭の周りに回して上へ出さないのは、横になると頭が画面の端に寄るので、記号が画面の外に出るためである。
    [DefaultExecutionOrder(26000)]
    public sealed class LyingMark : MonoBehaviour
    {
        [SerializeField] TextAsset profile;
        [SerializeField] AvatarActivity activity;

        SkinnedMeshRenderer face;
        Transform head;
        Transform bone;
        int shape;
        float fullWeight;
        // 頭の座標での、記号の中心。BlendShape が 0 のときは顔の中にあり、fullWeight のときに頭の横へ出る。
        Vector3 hidden;
        Vector3 shown;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            var mark = AvatarProfile.Parse(profile.text).lyingMark;
            if (string.IsNullOrEmpty(mark)) return;
            head = avatar.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Head);
            face = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.sharedMesh != null && r.sharedMesh.GetBlendShapeIndex(mark) >= 0);
            var headIndex = face == null ? -1 : System.Array.IndexOf(face.bones, head);
            if (headIndex < 0)
            {
                Debug.LogWarning($"[LyingMark] 頭の骨に付く BlendShape {mark} が見つからない");
                return;
            }
            var mesh = face.sharedMesh;
            shape = mesh.GetBlendShapeIndex(mark);
            var frame = mesh.GetBlendShapeFrameCount(shape) - 1;
            fullWeight = mesh.GetBlendShapeFrameWeight(shape, frame);
            var deltas = new Vector3[mesh.vertexCount];
            mesh.GetBlendShapeFrameVertices(shape, frame, deltas, null, null);
            var marked = Enumerable.Range(0, deltas.Length).Where(i => deltas[i] != Vector3.zero).ToArray();
            var vertices = mesh.vertices;
            var bind = mesh.bindposes[headIndex];
            Vector3 Center(System.Func<int, Vector3> at) => bind.MultiplyPoint3x4(marked.Aggregate(Vector3.zero, (sum, i) => sum + at(i)) / marked.Length);
            (hidden, shown) = (Center(i => vertices[i]), Center(i => vertices[i] + deltas[i]));

            bone = new GameObject(nameof(LyingMark)).transform;
            bone.SetParent(head, false);
            var weights = mesh.boneWeights;
            foreach (var i in marked) weights[i] = new BoneWeight { boneIndex0 = face.bones.Length, weight0 = 1f };
            mesh.bindposes = mesh.bindposes.Append(bind).ToArray();
            mesh.boneWeights = weights;
            face.bones = face.bones.Append(bone).ToArray();
            Debug.Log($"[LyingMark] {face.name} の {mark}（{marked.Length} 頂点）を、頭の子の骨に付け替えた");
        }

        void LateUpdate()
        {
            if (bone == null) return;
            if (!activity.Current.lying)
            {
                bone.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                return;
            }
            // 記号の向きは、頭が立っているときと同じく、文字の上を世界の上に合わせる。
            var up = head.InverseTransformDirection(Vector3.up);
            var rotation = Quaternion.AngleAxis(Vector2.SignedAngle(Vector2.up, up), Vector3.forward);
            // 出始めと消え際に、縮んだ記号が顔の外に見えないよう、顔の中から出す。
            var center = Vector3.LerpUnclamped(hidden, shown, face.GetBlendShapeWeight(shape) / fullWeight);
            bone.SetLocalPositionAndRotation(Vector3.Scale(center, new Vector3(-1f, 1f, 1f)) - rotation * center, rotation);
        }
    }
}
