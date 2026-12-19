using UnityEngine;

namespace SrdCompanion
{
    // アクティビティの Loop の間だけ、首と頭の骨を、アバターの左右の軸で固定の角度だけ起こす（AvatarProfile.Activity.headPitchUp）。
    // work の Loop（VRSuya のクリップ）は頭が前へ傾き、前髪が目を隠す。LookAtIK で見る人を追うと背骨まで回り、
    // タイピングの手がずれる（da51606 の確認）ので、手の親にならない首と頭の骨だけを、アニメーションのあとで固定の角度ぶん回す。
    // Animator の Humanoid の曲線ではなく LateUpdate で加えるのは、クリップの曲線と重なって、角度を 1 つの値で調整できなくなるため。
    // 実行順を遅くして、LookAtIK のあとに加える。
    [DefaultExecutionOrder(20000)]
    public sealed class AvatarHeadPitch : MonoBehaviour
    {
        [SerializeField] AvatarActivity activity;
        // 角度の変わり方（度/秒）。Intro から Loop に入るときと Outro に入るときの、頭の跳ねを防ぐ。
        [SerializeField] float degreesPerSecond = 20f;
        // 首と頭へ配る割合。背骨は回さない（手が胸の子なので、ずれる）。
        [SerializeField] float neckShare = 0.4f;

        Transform neck, head, root;
        float current;

        public void Setup(GameObject avatar)
        {
            var animator = avatar.GetComponent<Animator>();
            neck = animator.GetBoneTransform(HumanBodyBones.Neck);
            head = animator.GetBoneTransform(HumanBodyBones.Head);
            root = avatar.transform;
        }

        void LateUpdate()
        {
            if (head == null || !activity.Ready) return;
            var goal = activity.CurrentPhase == AvatarActivity.Phase.Loop && !activity.Leaving ? activity.Current.headPitchUp : 0f;
            current = Mathf.MoveTowards(current, goal, degreesPerSecond * Time.deltaTime);
            if (current == 0f) return;
            // 前へうつむく向きが、アバターの右（root.right）まわりの正の回転。起こすので負にする。
            var axis = root.right;
            if (neck != null) neck.rotation = Quaternion.AngleAxis(-current * neckShare, axis) * neck.rotation;
            head.rotation = Quaternion.AngleAxis(-current * (neck != null ? 1f - neckShare : 1f), axis) * head.rotation;
        }
    }
}
