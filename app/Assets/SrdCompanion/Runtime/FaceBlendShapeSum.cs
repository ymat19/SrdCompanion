using System.Linq;
using ChatdollKit.Model;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // ChatdollKit の VRMFaceExpressionProxy は、表情を替える間、クリップごとに UniVRM の ImmediatelySetValue で書く。
    // ImmediatelySetValue はクリップのモーフをその場で上書きして足し合わせないので、モーフを共有する 2 つのクリップでは
    // GetValues の並びで後ろのクリップの値（消える側の 0 など）が残り、替えた先の表情が描かれなかった（Smile → Joy の eye_joy）。
    // ChatdollKit の平滑とまばたきの制御はそのまま使い、フレームの終わりに、全クリップのいまの値を UniVRM の
    // AccumulateValue と Apply（足し合わせて書く公式の口）で当て直す。
    // uLipSyncBlendShape は LateUpdate（既定の順 0）で口の母音のモーフをメッシュに直接書くので、それより前に動かし、
    // 口の動きの値が残るようにする。
    [DefaultExecutionOrder(-100)]
    public sealed class FaceBlendShapeSum : MonoBehaviour
    {
        ModelController modelController;
        VRMBlendShapeProxy proxy;
        BlendShapeKey[] keys;

        void Awake()
        {
            modelController = GetComponent<ModelController>();
        }

        void LateUpdate()
        {
            var avatar = modelController.AvatarModel;
            if (avatar == null) return;
            if (proxy == null || proxy.gameObject != avatar)
            {
                proxy = avatar.GetComponent<VRMBlendShapeProxy>();
                keys = null;
            }
            if (proxy == null || proxy.BlendShapeAvatar == null) return;
            // AvatarProfile.AddFaces がクリップを足したあとに取り直す。
            if (keys == null || keys.Length != proxy.BlendShapeAvatar.Clips.Count)
            {
                keys = proxy.BlendShapeAvatar.Clips.Select(BlendShapeKey.CreateFromClip).ToArray();
            }
            foreach (var key in keys)
            {
                proxy.AccumulateValue(key, proxy.GetValue(key));
            }
            proxy.Apply();
        }
    }
}
