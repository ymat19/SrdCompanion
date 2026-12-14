using System;
using System.IO;
using ChatdollKit.Extension.VRM;
using Cysharp.Threading.Tasks;
using UnityEngine;
using UnityEngine.Events;

namespace SrdCompanion
{
    // 起動時に StreamingAssets の VRM を読み、ChatdollKit の VRMLoader に渡す。表示されたら、アバターごとの設定
    // （ツノと羽を隠すなど）を当て、AvatarReady で、アバターを待つ側（カメラの構図、視線、ELF-MN1 の View Space）に配る。
    public sealed class AvatarBootstrap : MonoBehaviour
    {
        // VRM はライセンス素材なので、シーンに置かずに CI が StreamingAssets/Avatars/ へ写し、実行時に読む。
        [SerializeField] string avatarName;
        [SerializeField] TextAsset profile;
        [SerializeField] VRMLoader loader;
        [SerializeField] BuildInfoLabel buildInfo;

        // VRMLoader.OnCharacterReady は Action<GameObject> の欄 1 つなので、複数の受け手が直接入れると上書きし合う。
        // ここだけが受けて、配る。
        public UnityEvent<GameObject> AvatarReady = new();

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
            AvatarProfile.Parse(profile.text).Apply(avatar);
            AvatarReady.Invoke(avatar);
        }
    }
}
