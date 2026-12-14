using UnityEngine;

namespace SrdCompanion
{
    // 縦持ちの画面に、頭の上に余白を取って腰までを、水平の目線で正面から撮る。構図は Replika の通話の画面
    // （ui-survey/products/ の replika-2）の、顔を画面の上半分に大きく置き、胸から下に字幕と操作が重なる形。
    [RequireComponent(typeof(Camera))]
    public sealed class CameraFraming : MonoBehaviour
    {
        const float FieldOfView = 30f;
        // 頭の上の余白（撮る範囲の高さに対する割合）。
        const float TopMargin = 0.12f;

        // 撮る範囲の上端と下端。頭の上は、骨ではなく、見えているメッシュの上端（髪や帽子を含む）を使う。
        static (float top, float bottom, Vector3 head) FrameBounds(GameObject avatar)
        {
            var animator = avatar.GetComponent<Animator>();
            var head = animator.GetBoneTransform(HumanBodyBones.Head).position;
            // 下端は腰の骨（Hips）。胸の下の背骨（Spine）まで寄せると、字幕が顎にかかった。
            var hips = animator.GetBoneTransform(HumanBodyBones.Hips).position;
            var headTop = head.y;
            foreach (var renderer in avatar.GetComponentsInChildren<SkinnedMeshRenderer>())
            {
                if (renderer.enabled && renderer.gameObject.activeInHierarchy) headTop = Mathf.Max(headTop, renderer.bounds.max.y);
            }
            var bottom = hips.y;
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
