using System;
using System.Diagnostics;
using System.IO;
using ChatdollKit.Model;
using Cysharp.Threading.Tasks;
using UniGLTF;
using UnityEngine;
using UnityEngine.Events;
using VRM;
using Debug = UnityEngine.Debug;

namespace SrdCompanion
{
    // 起動時に StreamingAssets の VRM を UniVRM の VrmUtility で読み、ChatdollKit の ModelController に渡して表示する。
    // 表示したら、アバターごとの設定（ツノと羽を隠すなど）を当て、AvatarReady で、アバターを待つ側（カメラの構図、
    // 視線、ELF-MN1 の View Space）に配る。
    // ChatdollKit の VRMLoader を使わないのは、中で UniVRM の RuntimeOnlyAwaitCaller を既定のまま（1 フレームに
    // 1 ms だけ処理して次のフレームに回す）使い、待ち方を渡す口がないため。IMERIS（78 MB）では約 500 フレームに
    // 分かれ、起動からアバターが出るまで実機で約 19 秒かかっていた（ビルド 317〜339）。
    public sealed class AvatarBootstrap : MonoBehaviour
    {
        // VRM はライセンス素材なので、シーンに置かずに CI が StreamingAssets/Avatars/ へ写し、実行時に読む。
        [SerializeField] string avatarName;
        [SerializeField] TextAsset profile;
        [SerializeField] ModelController modelController;
        [SerializeField] RuntimeAnimatorController animatorController;
        [SerializeField] BuildInfoLabel buildInfo;

        public UnityEvent<GameObject> AvatarReady = new();

        async void Start()
        {
            try
            {
                var path = Path.Combine(Application.streamingAssetsPath, "Avatars", avatarName + ".vrm");
                var bytes = await UniTask.RunOnThreadPool(() => File.ReadAllBytes(path));
                // ImmediateCaller は待たずに一度に読むので、その間メインスレッドが止まる。起動直後で、アバターが
                // まだ出ていない間なので許す。
                var watch = Stopwatch.StartNew();
                var instance = await VrmUtility.LoadBytesAsync(path, bytes, new ImmediateCaller());
                Debug.Log($"[Avatar] VRM を読み込んだ（{watch.ElapsedMilliseconds} ms、{bytes.Length} bytes）");
                // 見た目を VRMLoader で読んでいたときと変えないよう、VRMLoader と同じく影を受けない。
                foreach (var renderer in instance.GetComponentsInChildren<SkinnedMeshRenderer>())
                {
                    renderer.receiveShadows = false;
                }
                instance.GetComponent<Animator>().runtimeAnimatorController = animatorController;
                modelController.ActivateAvatar(instance.gameObject, configureViseme: true);
                instance.ShowMeshes();
                AvatarProfile.Parse(profile.text).Apply(instance.gameObject);
                AvatarReady.Invoke(instance.gameObject);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AvatarBootstrap] VRM を読み込めなかった: {e}");
                buildInfo.ShowError(e.Message);
            }
        }
    }
}
