using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // アクティビティの重み（AvatarActivity.Weights）に比例して、アバターのルートを、IMERIS.json の placement（x、z、yaw、lift）の
    // 姿勢に動かす（Item 86、Item 87）。重みは、ベースのレイヤーの遷移の進みなので、姿勢（Animator の遷移）とルートの高さと向きは
    // 同じ割合で進む。自前の時定数で追うと、Animator の遷移とずれて、立つ姿勢から正座へ移る間に体がベッドに沈んだ。
    // 寝る間は、ベッドの高さ（lift）に上げ、ベッドを床のアバターの真下に出す。スマホは、顔がスマホに隠れない向き（yaw）に回す。
    // ベッドと家具の位置は世界に固定で、箱が窓として動く（SrdViewSpaceFit）ので、アバターのルートを動かす。SceneBuilder は、同じ姿勢で
    // 範囲を数え、SrdViewSpaceFit の構図はその範囲で決まる。
    // 動かす量は、PropGrounding と同じく、前のフレームとの差だけをルートに足す。座る（AvatarSeat の ParentConstraint）アクティビティには使わない。
    // PropGrounding（-6）と AvatarGrounding（-5）より先に動く。
    [DefaultExecutionOrder(-7)]
    public sealed class AvatarPlacement : MonoBehaviour
    {
        [SerializeField] TextAsset profile;
        [SerializeField] AvatarActivity activity;
        // 座るアクティビティとの遷移の間、立っていた姿勢を AvatarSeat から受ける（ベッドの位置に使う）。
        [SerializeField] AvatarSeat seat;
        // ベッドを出すアクティビティ（寝る）の id と、Loop の間の体の中心（アバターのルートを立っていた姿勢に置いたときの、ルートの座標）、
        // ベッドの頭の側の向き（ルートの座標の Y 軸まわりの角度。ベッドの頭の端は、モデルの -Z）。
        [SerializeField] string bedActivityId;
        [SerializeField] Vector3 bedCenter;
        [SerializeField] float bedYaw;

        Transform root;
        Animator animator;
        bool hasBedRise;
        Quaternion baseRotation;
        Vector4 applied;
        bool bedShown;
        BedPose shownPose;
        RoomFaces[] rooms;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            animator = avatar.GetComponent<Animator>();
            hasBedRise = animator.parameters.Any(p => p.name == AnimatorBuilderNames.BedRiseParameter);
            baseRotation = root.rotation;
            rooms = FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            Debug.Log($"[AvatarPlacement] 姿勢を持つアクティビティ: {string.Join("、", AvatarProfile.Parse(profile.text).Sequences.Where(a => a.placement != null && (a.placement.x != 0f || a.placement.z != 0f || a.placement.yaw != 0f || a.placement.lift != 0f)).Select(a => a.id))}");
        }

        // 立っていた姿勢（SrdViewSpaceFit が、つなぐたびに、立った範囲と家具の位置をここから求める）。
        public (Vector3 position, Quaternion rotation) StandingPose() => StandingPoseOf(root.position, root.rotation);

        // 与えられたルートの姿勢（placement を足したあと）から、placement の分を引いた、立っていた姿勢。AvatarSeat が、座り始めるときに、
        // ParentConstraint の At Rest（立っていた姿勢）を決めるのに使う。
        public (Vector3 position, Quaternion rotation) StandingPoseOf(Vector3 position, Quaternion rotation)
        {
            var yaw = Quaternion.AngleAxis(-applied.w, Vector3.up);
            return (position - baseRotation * new Vector3(applied.x, 0f, applied.z) - Vector3.up * applied.y, yaw * rotation);
        }

        static readonly int BedRiseHash = Animator.StringToHash(AnimatorBuilderNames.BedRiseParameter);

        // 横になるアクティビティ（lying）の lift とベッドの高さに掛ける割合。立っている間は 0、膝をつく間に 1 へ上がる（Item 88）。
        float BedRise(AvatarProfile.Activity a) => a.lying && hasBedRise ? animator.GetFloat(BedRiseHash) : 1f;

        // いまルートに足している高さ（m。負なら下げている）。AvatarGrounding が、床の高さを決めるのに使う。
        public float AppliedLift => applied.y;

        // いまルートに足している補正の合計（世界の座標の位置と、世界の上向きの軸まわりの角度）。AvatarSeat が、座るアクティビティとの
        // 遷移の間、ParentConstraint が毎フレーム書き直すルートの姿勢に足す。
        public (Vector3 position, float yaw) Offset => (baseRotation * new Vector3(applied.x, 0f, applied.z) + Vector3.up * applied.y, applied.w);

        // 確認用に、現在のアクティビティの姿勢を差し替える。
        public AvatarProfile.Placement Override { get; set; }

        void LateUpdate()
        {
            if (root == null || !activity.Ready) return;
            // applied は (x, lift, z, yaw) の並びで持つ。遷移の間は、出るアクティビティと入るアクティビティの姿勢を、重みで混ぜる。
            var target = Vector4.zero;
            AvatarProfile.Placement bedPlacement = null;
            foreach (var (a, weight) in activity.Weights)
            {
                var placement = a == activity.Current && Override != null ? Override : a.seated ? null : a.placement;
                if (placement == null) continue;
                // 重みが 0 でも見る。ベッドのアクティビティどうしの遷移の最初のフレームは、入るほうの重みが 0 である。
                var hasBed = placement.bed != null && placement.bed.enabled || !string.IsNullOrEmpty(bedActivityId) && a.id == bedActivityId;
                if (hasBed && a == activity.Current && !activity.Leaving && (bedShown || weight >= BedShowWeight)) bedPlacement = placement;
                target += new Vector4(placement.x, placement.lift * BedRise(a), placement.z, placement.yaw) * weight;
            }
            var delta = target - applied;
            if (delta != Vector4.zero)
            {
                root.position += baseRotation * new Vector3(delta.x, 0f, delta.z) + Vector3.up * delta.y;
                root.rotation = Quaternion.AngleAxis(delta.w, Vector3.up) * root.rotation;
                applied = target;
            }
            UpdateBed(bedPlacement, activity.Current, activity.Weight);
        }

        // ベッドの中心（アバターのルートを立っていた姿勢に置いたときの、ルートの座標）と向き。
        struct BedPose
        {
            public Vector3 Center;
            public float Yaw;
            // ベッドを、床から下へずらす量（m）。寝る遷移の間、ベッドを床の下から、体と同じ割合で上げる。
            public float Drop;
        }

        // 立っていた位置は、ベッドの範囲の中にある。遷移の間ずっとベッドを出しておくと、脚がベッドに埋まったり、透けたりするので、
        // 体が立っていた位置からこの割合まで離れたら出し、離れる遷移（Leaving）が始まったら消し始める。フェードは RoomFaces が行う。
        // 別のベッドのアクティビティから移るときは、待たずに位置を替える。
        const float BedShowWeight = 0.65f;

        // ベッドを出すのは、寝るアクティビティ（bedActivityId。SceneBuilder が測った値）と、placement.bed を持つアクティビティ（Item 86。
        // 読書の座り読みが、ベッドの縁に座る）の間。
        // 寝る（lift が正）遷移の間は、ベッドの面を、体の足と同じ高さまで下げておき、重みに比例して上げる。ベッドを最初から全部の高さで出すと、
        // 体は Animator が混ぜた立つ姿勢のままで、lift だけが重みに比例して上がるので、足がマットレスの中に入った（Item 87 のレビュー。
        // 遷移の 0.3 秒の間）。ベッドの下の部分は、寝室の床に隠れる。
        void UpdateBed(AvatarProfile.Placement placement, AvatarProfile.Activity owner, float weight)
        {
            BedPose? pose = null;
            var drop = placement != null && placement.lift > 0f ? placement.lift * (1f - weight * BedRise(owner)) : 0f;
            if (placement != null && placement.bed != null && placement.bed.enabled) pose = new BedPose { Center = new Vector3(placement.bed.x, 0f, placement.bed.z), Yaw = placement.bed.yaw, Drop = drop };
            else if (placement != null && !string.IsNullOrEmpty(bedActivityId) && owner.id == bedActivityId) pose = new BedPose { Center = bedCenter, Yaw = bedYaw, Drop = drop };
            ShowBed(pose);
        }

        // 部屋は 2 つ（端末の画面と ELF-MN1）あるので、両方に渡す。ベッドは、床のアバターの真下に出す。
        void ShowBed(BedPose? pose)
        {
            if (pose.HasValue == bedShown && (!pose.HasValue || (pose.Value.Center == shownPose.Center && pose.Value.Yaw == shownPose.Yaw && pose.Value.Drop == shownPose.Drop))) return;
            bedShown = pose.HasValue;
            if (pose.HasValue) shownPose = pose.Value;
            var position = seat != null && seat.TryGetStandingPose(out var seated, out _) ? seated : StandingPose().position;
            var rotation = baseRotation * Quaternion.Euler(0f, shownPose.Yaw, 0f);
            var center = position + baseRotation * new Vector3(shownPose.Center.x, 0f, shownPose.Center.z) - Vector3.up * shownPose.Drop;
            foreach (var room in rooms) room.ShowBed(bedShown, center, rotation);
        }
    }
}
