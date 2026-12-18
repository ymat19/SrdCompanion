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
    // 視線、ELF-MN1 の View Space）に通知する。
    // ChatdollKit の VRMLoader を使わないのは、LoadCharacterAsync が UniVRM の RuntimeOnlyAwaitCaller を既定のまま
    // （1 フレームに 1 ms だけ処理し、残りは次のフレームで処理する）VRMImporterContext.LoadAsync に渡し、IAwaitCaller を指定する
    // 引数もフィールドも無いため。IMERIS（78 MB）では約 500 フレームに
    // 分かれ、起動からアバターが出るまで実機で約 19 秒かかっていた（ビルド 317〜339）。
    public sealed class AvatarBootstrap : MonoBehaviour
    {
        // VRM はライセンス素材なので、シーンに置かずに CI が StreamingAssets/Avatars/ へコピーし、実行時に読む。
        [SerializeField] string avatarName;
        [SerializeField] TextAsset profile;
        [SerializeField] ModelController modelController;
        [SerializeField] RuntimeAnimatorController animatorController;
        [SerializeField] CompanionScreen screen;
        // 寝るモードの抱き枕（VRSuya の Sleeping。Item 69）。SceneBuilder が置く。無いビルドもある。
        [SerializeField] Transform sleepProp;
        // 作業のモードの机、椅子、ノートパソコン（VRSuya の Working。Item 64）。SceneBuilder が置く。無いビルドもある。
        [SerializeField] Transform workProp;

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
                // 抱き枕と作業の家具は、コントローラーを設定する前にアバターのルートの直下に置く。Animator は、コントローラーを
                // 設定したときに、同期レイヤーが動かすパス（Sleeping、Working）を結び付ける。あとから置くと Animator.Rebind が要り、ModelController が
                // 動かし始めた状態とパラメーターが既定に戻る。
                if (sleepProp != null) sleepProp.SetParent(instance.transform, false);
                if (workProp != null) workProp.SetParent(instance.transform, false);
                instance.GetComponent<Animator>().runtimeAnimatorController = animatorController;
                modelController.ActivateAvatar(instance.gameObject, configureViseme: true);
                instance.ShowMeshes();
                var avatarProfile = AvatarProfile.Parse(profile.text);
                avatarProfile.Apply(instance.gameObject);
                // 表示と同じフレームで服を選ぶので、選ばない服が一瞬でも重なって描画されることはない。
                screen.SetOutfits(instance.gameObject, avatarProfile);
                AvatarReady.Invoke(instance.gameObject);
            }
            catch (Exception e)
            {
                Debug.LogError($"[AvatarBootstrap] VRM を読み込めなかった: {e}");
                screen.ShowLoadError(e.Message);
            }
        }
    }
}
