using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // アクティビティの Loop の間だけ、アバターのルートを、IMERIS.json の placement（x、z、yaw、lift）の姿勢に動かす（Item 86）。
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
        // 姿勢の変わり方の時定数（秒）。座る、横になる動きと同じ長さで、立つ姿勢から滑らかに移る。
        [SerializeField] float smoothTime = 0.8f;
        // 高さ（lift）だけは速く動かす。ベッドは Intro の始まりに出るので、ゆっくり上げると、体がベッドの中に沈んだまま
        // 立つ姿勢から膝をつく姿勢へ移り、足がマットレスに埋まった（ローカルの再生モードの連続スクリーンショットで確認した）。
        [SerializeField] float liftSmoothTime = 0.25f;
        // ベッドを出すアクティビティ（寝る）の id と、Loop の間の体の中心（アバターのルートを立っていた姿勢に置いたときの、ルートの座標）、
        // ベッドの頭の側の向き（ルートの座標の Y 軸まわりの角度。ベッドの頭の端は、モデルの -Z）。
        [SerializeField] string bedActivityId;
        [SerializeField] Vector3 bedCenter;
        [SerializeField] float bedYaw;

        Transform root;
        Quaternion baseRotation;
        Vector4 applied;
        Vector4 velocity;
        bool bedShown;
        BedPose shownPose;
        RoomFaces[] rooms;

        // AvatarBootstrap.AvatarReady から受ける。
        public void Setup(GameObject avatar)
        {
            root = avatar.transform;
            baseRotation = root.rotation;
            rooms = FindObjectsByType<RoomFaces>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            Debug.Log($"[AvatarPlacement] 姿勢を持つアクティビティ: {string.Join("、", AvatarProfile.Parse(profile.text).Sequences.Where(a => a.placement != null && (a.placement.x != 0f || a.placement.z != 0f || a.placement.yaw != 0f || a.placement.lift != 0f)).Select(a => a.id))}");
        }

        // 立っていた姿勢（SrdViewSpaceFit が、つなぐたびに、立った範囲と家具の位置をここから求める）。
        public (Vector3 position, Quaternion rotation) StandingPose()
        {
            var yaw = Quaternion.AngleAxis(-applied.w, Vector3.up);
            return (root.position - baseRotation * new Vector3(applied.x, 0f, applied.z) - Vector3.up * applied.y, yaw * root.rotation);
        }

        // いまルートに足している高さ（m。負なら下げている）。AvatarGrounding が、床の高さを決めるのに使う。
        public float AppliedLift => applied.y;

        // 確認用に、現在のアクティビティの姿勢を差し替える。
        public AvatarProfile.Placement Override { get; set; }

        void LateUpdate()
        {
            if (root == null || !activity.Ready) return;
            var placement = Override ?? (activity.Current.seated ? null : activity.Current.placement);
            var want = placement != null && !activity.Leaving;
            var target = want ? new Vector4(placement.x, placement.lift, placement.z, placement.yaw) : Vector4.zero;
            var current = new Vector4(applied.x, applied.y, applied.z, applied.w);
            // applied は (x, lift, z, yaw) の並びで持つ。
            var next = new Vector4(
                Mathf.SmoothDamp(applied.x, target.x, ref velocity.x, smoothTime),
                Mathf.SmoothDamp(applied.y, target.y, ref velocity.y, liftSmoothTime),
                Mathf.SmoothDamp(applied.z, target.z, ref velocity.z, smoothTime),
                Mathf.SmoothDamp(applied.w, target.w, ref velocity.w, smoothTime));
            var delta = next - current;
            if (delta != Vector4.zero)
            {
                root.position += baseRotation * new Vector3(delta.x, 0f, delta.z) + Vector3.up * delta.y;
                root.rotation = Quaternion.AngleAxis(delta.w, Vector3.up) * root.rotation;
                applied = next;
            }
            // 降りる（Leaving）間は、高さが戻りきるまでベッドを残す。先に消すと、体が床から 0.37 m の宙に浮いたまま降りた
            // （ローカルの再生モードの連続スクリーンショットで確認した）。
            UpdateBed(want ? placement : null);
        }

        // ベッドの中心（アバターのルートを立っていた姿勢に置いたときの、ルートの座標）と向き。
        struct BedPose
        {
            public Vector3 Center;
            public float Yaw;
        }

        // ベッドを出すのは、寝るアクティビティ（bedActivityId。SceneBuilder が測った値）と、placement.bed を持つアクティビティの
        // Loop の間（Item 86。読書の座り読みが、ベッドの縁に座る）。降りる間は、高さが戻りきるまで、出していたベッドを残す。
        void UpdateBed(AvatarProfile.Placement placement)
        {
            BedPose? pose = null;
            if (placement != null && placement.bed != null && placement.bed.enabled) pose = new BedPose { Center = new Vector3(placement.bed.x, 0f, placement.bed.z), Yaw = placement.bed.yaw };
            else if (!string.IsNullOrEmpty(bedActivityId) && activity.Current.id == bedActivityId && placement != null) pose = new BedPose { Center = bedCenter, Yaw = bedYaw };
            else if (bedShown && Mathf.Abs(applied.y) > 0.02f) pose = shownPose;
            ShowBed(pose);
        }

        // 部屋は 2 つ（端末の画面と ELF-MN1）あるので、両方に渡す。ベッドは、床のアバターの真下に出す。
        void ShowBed(BedPose? pose)
        {
            if (pose.HasValue == bedShown && (!pose.HasValue || (pose.Value.Center == shownPose.Center && pose.Value.Yaw == shownPose.Yaw))) return;
            bedShown = pose.HasValue;
            if (pose.HasValue) shownPose = pose.Value;
            var (position, _) = StandingPose();
            var rotation = baseRotation * Quaternion.Euler(0f, shownPose.Yaw, 0f);
            var center = position + baseRotation * new Vector3(shownPose.Center.x, 0f, shownPose.Center.z);
            foreach (var room in rooms) room.ShowBed(bedShown, center, rotation);
        }
    }
}
