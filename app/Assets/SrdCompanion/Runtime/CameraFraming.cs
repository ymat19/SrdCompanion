using UnityEngine;

namespace SrdCompanion
{
    // 縦持ちの画面に、頭の上から腰までが収まるように正面から撮る。
    [RequireComponent(typeof(Camera))]
    public sealed class CameraFraming : MonoBehaviour
    {
        const float FieldOfView = 30f;

        // 頭の上から腰までの範囲の中心と高さ。ELF-MN1 の表示の体積も、同じ範囲に合わせる（SrdDisplaySwitch）。
        public static (Vector3 center, float height) FrameBounds(Animator avatar)
        {
            var head = avatar.GetBoneTransform(HumanBodyBones.Head).position;
            var hips = avatar.GetBoneTransform(HumanBodyBones.Hips).position;
            var top = head.y + 0.15f;
            var bottom = hips.y - 0.05f;
            return (new Vector3(head.x, (top + bottom) / 2f, head.z), top - bottom);
        }

        public void Frame(Animator avatar)
        {
            var (center, height) = FrameBounds(avatar);

            var camera = GetComponent<Camera>();
            camera.fieldOfView = FieldOfView;
            var distance = height / 2f / Mathf.Tan(FieldOfView / 2f * Mathf.Deg2Rad) * 1.1f;
            // UniVRM 0.x で読み込んだモデルは +Z を向くので、+Z 側から -Z を向いて撮る。
            transform.SetPositionAndRotation(center + Vector3.forward * distance, Quaternion.Euler(0f, 180f, 0f));
            camera.nearClipPlane = 0.05f;
        }
    }
}
