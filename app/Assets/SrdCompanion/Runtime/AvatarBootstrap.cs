using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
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
        // アクティビティの家具の木（VRSuya の Working、Sleeping など。Item 64、Item 69、Item 74）。SceneBuilder が置く。
        [SerializeField] Transform[] props = System.Array.Empty<Transform>();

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
                // 家具の木は、コントローラーを設定する前にアバターのルートの直下に置く。Animator は、コントローラーを
                // 設定したときに、同期レイヤーが動かすパス（Working、Sleeping など）を結び付ける。あとから置くと Animator.Rebind が要り、
                // ModelController が動かし始めた状態とパラメーターが既定に戻る。
                foreach (var prop in props) prop.SetParent(instance.transform, false);
                var avatarProfile = AvatarProfile.Parse(profile.text);
                AddPropConstraints(instance.transform, avatarProfile);
                instance.GetComponent<Animator>().runtimeAnimatorController = animatorController;
                modelController.ActivateAvatar(instance.gameObject, configureViseme: true);
                instance.ShowMeshes();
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

        // VRChat の Parent Constraint が付いていた家具のノード（AvatarProfile.Activity.constraints）に、Unity の ParentConstraint を
        // 同じ source0 の Offset と Locked で付ける。VRChat の Constraint から Unity の Constraint へ移すライブラリやツールは無い
        // （Modular Avatar の Convert Constraints と、VRChat SDK の自動変換は、どちらも Unity から VRChat への向き）。有効かどうかは、
        // 家具のクリップの曲線（AnimatorBuilder が m_Active に結び付け直す）が決める。
        static void AddPropConstraints(Transform root, AvatarProfile profile)
        {
            var animator = root.GetComponent<Animator>();
            // 読書の 6 つのアクティビティは同じ本のノードを使い、同じ Constraint を持つので、ノードごとに 1 つだけ付ける。
            foreach (var c in profile.Sequences.SelectMany(a => a.constraints).GroupBy(c => c.path).Select(g => g.First()))
            {
                var node = root.Find(c.path);
                var bone = animator.GetBoneTransform((HumanBodyBones)Enum.Parse(typeof(HumanBodyBones), c.bone));
                if (node == null || bone == null)
                {
                    Debug.LogWarning($"[AvatarBootstrap] Constraint を付けるノード {c.path} か骨 {c.bone} が無い");
                    continue;
                }
                if (c.scale > 0f) node.localScale = Vector3.one * c.scale;
                if (!string.IsNullOrEmpty(c.otherBone))
                {
                    node.gameObject.AddComponent<TwoHandProp>().Setup(root, animator, c);
                    continue;
                }
                var constraint = node.gameObject.AddComponent<UnityEngine.Animations.ParentConstraint>();
                constraint.AddSource(new UnityEngine.Animations.ConstraintSource { sourceTransform = bone, weight = 1f });
                constraint.SetTranslationOffset(0, c.positionOffset);
                constraint.SetRotationOffset(0, c.rotationOffset);
                constraint.weight = 1f;
                constraint.locked = true;
                constraint.constraintActive = c.active;
            }
        }
    }
}
