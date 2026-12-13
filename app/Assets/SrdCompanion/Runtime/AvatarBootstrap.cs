using System;
using System.IO;
using ChatdollKit.Model;
using Cysharp.Threading.Tasks;
using UniGLTF;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 起動時に StreamingAssets の VRM を読み込み、ChatdollKit の ModelController に渡す。
    // ChatdollKit の VRMLoader を使わないのは、読み込みの例外を握りつぶして理由を画面に出せず、
    // 表示の前に 1 秒待つから。
    public sealed class AvatarBootstrap : MonoBehaviour
    {
        // VRM はライセンス素材なので、シーンに置かずに CI が StreamingAssets/Avatars/ へ写し、実行時に読む。
        [SerializeField] string avatarName;
        [SerializeField] TextAsset profile;
        [SerializeField] RuntimeAnimatorController animatorController;
        [SerializeField] ModelController modelController;
        [SerializeField] CameraFraming framing;
        [SerializeField] BuildInfoLabel buildInfo;

        async void Start()
        {
            try
            {
                await LoadAsync();
            }
            catch (Exception e)
            {
                Debug.LogError($"[AvatarBootstrap] {e}");
                buildInfo.ShowError(e.Message);
            }
        }

        async UniTask LoadAsync()
        {
            var path = Path.Combine(Application.streamingAssetsPath, "Avatars", avatarName + ".vrm");
            var bytes = await UniTask.RunOnThreadPool(() => File.ReadAllBytes(path));

            var gltfData = new GlbBinaryParser(bytes, avatarName).Parse();
            using var context = new VRMImporterContext(new VRMData(gltfData));
            var instance = await context.LoadAsync(new RuntimeOnlyAwaitCaller());
            var avatar = instance.gameObject;

            var animator = avatar.GetComponent<Animator>();
            animator.runtimeAnimatorController = animatorController;
            modelController.ActivateAvatar(avatar, configureViseme: true);

            framing.Frame(animator);
            avatar.GetComponent<VRMLookAtHead>().Target = framing.transform;

            instance.ShowMeshes();
            // ShowMeshes はすべてのレンダラーを有効にするので、アバターごとの設定はその後に当てる。
            AvatarProfile.Parse(profile.text).Apply(avatar);
        }
    }
}
