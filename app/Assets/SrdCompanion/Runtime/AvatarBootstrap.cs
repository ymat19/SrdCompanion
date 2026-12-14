using System;
using System.IO;
using ChatdollKit.Extension.VRM;
using Cysharp.Threading.Tasks;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 起動時に StreamingAssets の VRM を読み、ChatdollKit の VRMLoader に渡す。表示されたら、カメラの構図、視線、
    // アバターごとの設定（ツノと羽を隠すなど）を当てる。
    public sealed class AvatarBootstrap : MonoBehaviour
    {
        // VRM はライセンス素材なので、シーンに置かずに CI が StreamingAssets/Avatars/ へ写し、実行時に読む。
        [SerializeField] string avatarName;
        [SerializeField] TextAsset profile;
        [SerializeField] VRMLoader loader;
        [SerializeField] CameraFraming framing;
        [SerializeField] BuildInfoLabel buildInfo;

        async void Start()
        {
            loader.OnCharacterReady = OnCharacterReady;
            try
            {
                // VRMLoader.LoadCharacterAsync(string) はメインスレッドでファイルを読むので、読んでからバイト列で渡す。
                var path = Path.Combine(Application.streamingAssetsPath, "Avatars", avatarName + ".vrm");
                var bytes = await UniTask.RunOnThreadPool(() => File.ReadAllBytes(path));
                // 読み込みの失敗は、VRMLoader が "Error at LoadCharacterAsync" として LogError に出す。
                await loader.LoadCharacterAsync(bytes);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AvatarBootstrap] {e}");
                buildInfo.ShowError(e.Message);
            }
        }

        // VRMLoader が ShowMeshes で全部のレンダラーを有効にした後に呼ぶので、アバターごとの設定はここで当てる。
        void OnCharacterReady(GameObject avatar)
        {
            framing.Frame(avatar.GetComponent<Animator>());
            avatar.GetComponent<VRMLookAtHead>().Target = framing.transform;
            AvatarProfile.Parse(profile.text).Apply(avatar);
        }
    }
}
