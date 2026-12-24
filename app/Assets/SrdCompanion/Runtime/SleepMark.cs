using System.Linq;
using ChatdollKit.Model;
using UnityEngine;

namespace SrdCompanion
{
    // 眠りの記号（AvatarProfile.sleepMark。IMERIS の emotion_zzZ）を、目を閉じている間だけ、頭の上になる側に出す。
    //
    // 目: ChatdollKit の VRMFaceExpressionProxy は、表情のモーフを全部同じ割合で動かすので、目が半分開いた顔に記号が出る。モーフごとに時間を
    // ずらす設定は、VRMFaceExpressionProxy と UniVRM の BlendShapeClip に無い。目を閉じきってから記号を出し、記号が消えてから次の表情を
    // VRMFaceExpressionProxy に渡す。AvatarRoutine ではなくここで受けるのは、返答の表情とタッチの反応も、寝顔から直接替わるためである。
    //
    // 位置: IMERIS の記号は、顔のメッシュの頂点を BlendShape が頭の左へ出す実装で、頭の骨だけに付く。横を向いて寝ると、左が真下になり、
    // 記号はマットレスの中に入って、画面に出ない。UniVRM と ChatdollKit に、位置を変える設定は無い。記号の頂点を、頭の子に足した骨に付け替えて、
    // 横になるアクティビティ（Activity.lying）の間だけ、その骨を動かす。
    [DefaultExecutionOrder(26000)]
    public sealed class SleepMark : MonoBehaviour, IFaceExpressionProxy
    {
        // VRMFaceExpressionProxy の smoothTime と同じ長さにする。
        public const float FadeSeconds = 0.2f;
        // 横になっている間の、頭の中心から記号の中心までの距離（m。頭の座標の大きさ）。頭の傾きにつれて動かすと、文字が髪に重なるので、
        // 傾きによらず、真上と、頭頂の側へ、この距離に置く。
        const float Above = 0.2f;
        const float Beside = 0.05f;

        [SerializeField] TextAsset profile;
        [SerializeField] AvatarActivity activity;

        // VRMFaceExpressionProxy。型が、このアセンブリから参照できないアセンブリにある。
        IFaceExpressionProxy expressions;
        SkinnedMeshRenderer face;
        Transform head;
        Transform bone;
        string[] markedFaces;
        int shape;
        float fullWeight;
        // 頭の座標での、記号の中心。BlendShape が 0 のときは顔の中にあり、fullWeight のときに頭の横へ出る。
        Vector3 hidden;
        Vector3 shown;
        // 記号を出している割合。
        float amount;
        // 記号が消えるのを待っている表情。
        (string name, float value)? next;

        // FaceController が、アバターを読み込んだときに呼ぶ。
        public void Setup(GameObject avatar)
        {
            expressions = GetComponents<IFaceExpressionProxy>().First(p => !ReferenceEquals(p, this));
            expressions.Setup(avatar);
            var settings = AvatarProfile.Parse(profile.text);
            var mark = settings.sleepMark;
            if (string.IsNullOrEmpty(mark)) return;
            head = avatar.GetComponent<Animator>().GetBoneTransform(HumanBodyBones.Head);
            face = avatar.GetComponentsInChildren<SkinnedMeshRenderer>(true).FirstOrDefault(r => r.sharedMesh != null && r.sharedMesh.GetBlendShapeIndex(mark) >= 0);
            var headIndex = face == null ? -1 : System.Array.IndexOf(face.bones, head);
            if (headIndex < 0)
            {
                Debug.LogWarning($"[SleepMark] 頭の骨に付く BlendShape {mark} が見つからない");
                return;
            }
            markedFaces = settings.faces.Where(f => f.morphs.Any(m => m.name == mark)).Select(f => f.name).ToArray();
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

            bone = new GameObject(nameof(SleepMark)).transform;
            bone.SetParent(head, false);
            var weights = mesh.boneWeights;
            foreach (var i in marked) weights[i] = new BoneWeight { boneIndex0 = face.bones.Length, weight0 = 1f };
            mesh.bindposes = mesh.bindposes.Append(bind).ToArray();
            mesh.boneWeights = weights;
            face.bones = face.bones.Append(bone).ToArray();
            Debug.Log($"[SleepMark] {face.name} の {mark}（{marked.Length} 頂点）を、頭の子の骨に付け替えた。出す表情: {string.Join("、", markedFaces)}");
        }

        public void SetExpression(string name = "Neutral", float value = 1.0f) => expressions.SetExpression(name, value);

        public void SetExpressionSmoothly(string name = "Neutral", float value = 1.0f)
        {
            if (amount > 0f && !markedFaces.Contains(name)) next = (name, value);
            else
            {
                next = null;
                expressions.SetExpressionSmoothly(name, value);
            }
        }

        void LateUpdate()
        {
            if (bone == null) return;
            // 記号のモーフは、同じ表情の目のモーフと同じ割合で動くので、fullWeight になったときに、目も閉じきっている。
            var closed = next == null && face.GetBlendShapeWeight(shape) >= 0.99f * fullWeight;
            amount = Mathf.MoveTowards(amount, closed ? 1f : 0f, Time.deltaTime / FadeSeconds);
            face.SetBlendShapeWeight(shape, amount * fullWeight);
            if (amount <= 0f && next is (var name, var value))
            {
                next = null;
                expressions.SetExpressionSmoothly(name, value);
            }
            Place();
        }

        void Place()
        {
            if (activity.Current?.lying != true)
            {
                bone.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                return;
            }
            // 記号の向きは、頭が立っているときと同じく、文字の上を世界の上に合わせる。
            var up = (Vector3)(Vector2)head.InverseTransformDirection(Vector3.up);
            var rotation = Quaternion.AngleAxis(Vector2.SignedAngle(Vector2.up, up), Vector3.forward);
            var target = new Vector3(0f, hidden.y, shown.z) + up.normalized * Above + rotation * Vector3.left * Beside;
            // 出始めと消え際に、縮んだ記号が顔の外に見えないよう、顔の中から出す。
            bone.SetLocalPositionAndRotation(Vector3.Lerp(hidden, target, amount) - rotation * Vector3.Lerp(hidden, shown, amount), rotation);
        }
    }
}
