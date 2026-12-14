using UnityEngine;

namespace SrdCompanion
{
    // 縦持ちの画面に、頭の上に余白を取って腰の下までを、水平の目線で正面から撮る。構図は Replika のチャットの画面
    // （ui-survey/products/ の replika-1 と replika-ipad-1）の、頭の上に余白があり、顔が画面の上から 2〜3 割に来る形。
    // 下の 3 割ほどには字幕と状態と操作が重なるので（CompanionScreen）、そこは腰のあたりになる。
    [RequireComponent(typeof(Camera))]
    public sealed class CameraFraming : MonoBehaviour
    {
        const float FieldOfView = 30f;
        // 頭の上の余白（撮る範囲の高さに対する割合）と、腰の骨から下に足す長さ（m）。
        const float TopMargin = 0.12f;
        const float BelowHips = 0.15f;

        // 撮る範囲の上端と下端。頭の上は、骨ではなく、見えているメッシュの上端（髪や帽子を含む）を使う。
        static (float top, float bottom, Vector3 head) FrameBounds(GameObject avatar)
        {
            var animator = avatar.GetComponent<Animator>();
            var head = animator.GetBoneTransform(HumanBodyBones.Head).position;
            var hips = animator.GetBoneTransform(HumanBodyBones.Hips).position;
            var headTop = head.y;
            foreach (var renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                if (renderer.enabled && renderer.gameObject.activeInHierarchy) headTop = Mathf.Max(headTop, renderer.bounds.max.y);
            }
            var bottom = hips.y - BelowHips;
            return (headTop + (headTop - bottom) * TopMargin, bottom, head);
        }

        public void Frame(GameObject avatar)
        {
            var (top, bottom, head) = FrameBounds(avatar);

            var camera = GetComponent<Camera>();
            camera.fieldOfView = FieldOfView;
            var distance = (top - bottom) / 2f / Mathf.Tan(FieldOfView / 2f * Mathf.Deg2Rad);
            // UniVRM 0.x で読み込んだモデルは +Z を向くので、+Z 側から -Z を向いて撮る。
            var center = new Vector3(head.x, (top + bottom) / 2f, head.z);
            transform.SetPositionAndRotation(center + Vector3.forward * distance, Quaternion.Euler(0f, 180f, 0f));
            camera.nearClipPlane = 0.05f;
        }
    }
}
