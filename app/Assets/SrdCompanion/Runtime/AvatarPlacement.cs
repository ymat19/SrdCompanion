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
        [SerializeField] PropGrounding propGrounding;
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
        // 前のフレームで部屋に渡した値。center はベッドの中心（アバターのルートを立っていた姿勢に置いたときの、ルートの座標）。
        // drop は、ベッドを床から下へずらす量（m）。寝る遷移の間、ベッドを床の下から、体と同じ割合で上げる。
        (bool inUse, float presence, (Vector3 center, float yaw, float drop) pose) shownBed;
        RoomFaces[] rooms;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            animator = avatar.GetComponent<Animator>();
            hasBedRise = animator.parameters.Any(p => p.name == AnimatorBuilderNames.BedRiseParameter);
            baseRotation = root.rotation;
            rooms = FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            foreach (var room in rooms) room.SetAvatar(root);
            Debug.Log($"[AvatarPlacement] 姿勢を持つアクティビティ: {string.Join("、", AvatarProfile.Parse(profile.text).Sequences.Where(a => a.placement != null && (a.placement.x != 0f || a.placement.z != 0f || a.placement.yaw != 0f || a.placement.lift != 0f)).Select(a => a.id))}");
        }

        // 立っていた姿勢（SrdViewSpaceFit が、つなぐたびに、立った範囲と家具の位置をここから求める）。
        public (Vector3 position, Quaternion rotation) StandingPose() => StandingPoseOf(root.position, root.rotation);

        // 与えられたルートの姿勢（補正を足したあと）から、placement の分と、PropGrounding が下げている分を除いた、立っていた姿勢。AvatarSeat が、座り始めるときに、
        // ParentConstraint の At Rest（立っていた姿勢）を決めるのに使う。
        public (Vector3 position, Quaternion rotation) StandingPoseOf(Vector3 position, Quaternion rotation)
        {
            var yaw = Quaternion.AngleAxis(-applied.w, Vector3.up);
            return (position - baseRotation * new Vector3(applied.x, 0f, applied.z) + Vector3.up * ((propGrounding != null ? propGrounding.Lowered : 0f) - applied.y), yaw * rotation);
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
            var bedPresence = 0f;
            foreach (var (a, weight) in activity.Weights)
            {
                var placement = a == activity.Current && Override != null ? Override : a.seated ? null : a.placement;
                if (placement == null) continue;
                // 重みが 0 でも見る。ベッドのアクティビティどうしの遷移の最初のフレームは、入るほうの重みが 0 である。
                var hasBed = placement.bed != null && placement.bed.enabled || !string.IsNullOrEmpty(bedActivityId) && a.id == bedActivityId;
                if (hasBed) bedPresence += weight * Mathf.InverseLerp(BedHiddenRise, BedVisibleRise, BedRise(a));
                if (hasBed && a == activity.Current) bedPlacement = placement;
                target += new Vector4(placement.x, placement.lift * BedRise(a), placement.z, placement.yaw) * weight;
            }
            var delta = target - applied;
            if (delta != Vector4.zero)
            {
                root.position += baseRotation * new Vector3(delta.x, 0f, delta.z) + Vector3.up * delta.y;
                root.rotation = Quaternion.AngleAxis(delta.w, Vector3.up) * root.rotation;
                applied = target;
            }
            UpdateBed(bedPlacement, activity.Current, activity.Weight, Mathf.Clamp01(bedPresence));
        }

        // ベッドの不透明度は、ベッドを使うアクティビティの重みの合計にし、体の遷移と同じ割合で出し入れする。決まった秒数でフェードすると、
        // 体の遷移とずれて、ベッドが出る前に腰が下り切り、立ち切る前に消えた（Item 95）。
        // 寝る遷移で立っている間、布団の盛り上がりが靴の先を隠さないよう、ベッドをさらに下げる量（m）。
        const float BedStandClearance = 0.08f;
        // 布団の折り返しは、それでも床の上に出る。全部が隠れるまで下げると、膝をつくときに体がベッドから浮くので、ベッドが
        // BedHiddenRise から BedVisibleRise の割合まで上がる間に、不透明度の目標を 0 から 1 にする。表示は、RoomFaces.UpdateYields が目標を追うので、
        // 最大 0.35 秒遅れる。割合 0 から上げ始めると、消えるときに、まだ薄く見える布団のへこんだ部分がラグの下に沈み、床に四角い斑点が出る。
        const float BedHiddenRise = 0.15f, BedVisibleRise = 0.4f;

        // ベッドの面を、床の高さから寝る高さまで上げた割合（0〜1）。
        public float BedRaised { get; private set; }

        public bool BedShown => shownBed.inUse || shownBed.presence > 0f;

        // 部屋は 2 つあるので、表示中の部屋のうち、高いほうを使う。
        public bool TryGetBlanketHeight(Vector3 point, out float height)
        {
            height = float.NegativeInfinity;
            if (!BedShown) return false;
            foreach (var room in rooms)
                if (room.TryGetBlanketHeight(point, out var y)) height = Mathf.Max(height, y);
            return !float.IsInfinity(height);
        }

        // bones の手か足（皮膚の最低点の高さ lowest。ルートの座標）を、掛け布団の表面まで上げる量（ルートの座標）。AvatarGrounding.Floor を
        // 使わないのは、寝る間の Floor が布団の表面より 5〜6.5 cm 低く、手が布団に隠れるため。布団は枕の側が高いので、最も高い面に手の最低点を
        // そろえると、手が 2 cm 浮いた。骨ごとに表面との差を求め、骨から皮膚までの厚みは、最も低い骨の値を使う。
        public float AboveBlanket(Transform[] bones, float lowest)
        {
            var (sunk, lowestBone) = (float.NegativeInfinity, float.PositiveInfinity);
            foreach (var bone in bones)
            {
                var position = bone.position;
                lowestBone = Mathf.Min(lowestBone, position.y);
                if (TryGetBlanketHeight(position, out var height)) sunk = Mathf.Max(sunk, height - position.y);
            }
            return float.IsInfinity(sunk) ? 0f : Mathf.Max(0f, (sunk + lowestBone - root.position.y) / root.lossyScale.y - lowest);
        }

        // ベッドを出すのは、寝るアクティビティ（bedActivityId。SceneBuilder が測った値）と、placement.bed を持つアクティビティ（Item 86。
        // 読書の座り読みが、ベッドの縁に座る）の間。
        // 寝る（lift が正）遷移の間は、ベッドの面を、体の足と同じ高さまで下げておき、重みに比例して上げる。ベッドを最初から全部の高さで出すと、
        // 体は Animator が混ぜた立つ姿勢のままで、lift だけが重みに比例して上がるので、足がマットレスの中に入った（Item 87 のレビュー。
        // 遷移の 0.3 秒の間）。ベッドの下の部分は、寝室の床に隠れる。
        void UpdateBed(AvatarProfile.Placement placement, AvatarProfile.Activity owner, float weight, float presence)
        {
            (Vector3, float, float)? pose = null;
            BedRaised = placement != null && placement.lift > 0f ? weight * BedRise(owner) : 0f;
            var drop = placement != null && placement.lift > 0f ? (placement.lift + BedStandClearance) * (1f - BedRaised) : 0f;
            if (placement != null && placement.bed != null && placement.bed.enabled) pose = (new Vector3(placement.bed.x, 0f, placement.bed.z), placement.bed.yaw, drop);
            else if (placement != null && !string.IsNullOrEmpty(bedActivityId) && owner.id == bedActivityId) pose = (bedCenter, bedYaw, drop);
            ShowBed(pose ?? shownBed.pose, pose.HasValue && !activity.Leaving && weight > 0f, presence);
        }

        // inUse は、ベッドを使うアクティビティに入る遷移から、離れる遷移が始まるまで。
        // 部屋は 2 つ（端末の画面と ELF-MN1）あるので、両方に渡す。ベッドは、床のアバターの真下に出す。
        void ShowBed((Vector3 center, float yaw, float drop) pose, bool inUse, float presence)
        {
            if ((inUse, presence, pose).Equals(shownBed)) return;
            shownBed = (inUse, presence, pose);
            var position = seat != null && seat.TryGetStandingPose(out var seated, out _) ? seated : StandingPose().position;
            var rotation = baseRotation * Quaternion.Euler(0f, pose.yaw, 0f);
            var center = position + baseRotation * new Vector3(pose.center.x, 0f, pose.center.z) - Vector3.up * pose.drop;
            foreach (var room in rooms) room.ShowBed(inUse, presence, center, rotation);
        }
    }
}
