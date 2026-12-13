using System;
using System.IO;
using ChatdollKit.Extension.VRM;
using Cysharp.Threading.Tasks;
using UniGLTF;
using UnityEngine;
using VRM;

namespace SrdCompanion
{
    // 段 1: ビルド時に StreamingAssets へ取り込んだ VRM を読み込み、待機・まばたき・視線を付けて立たせる。
    public sealed class AvatarStage : MonoBehaviour
    {
        // VRM はライセンス素材なのでリポジトリに置かず、CI が素材リポジトリから
        // StreamingAssets へ写す。シーンに置くと公開リポジトリに含まれてしまうため、実行時に読む。
        const string AvatarDirectory = "Avatars";
        const string IdleControllerResource = "Generated/AvatarIdle";
        const float FieldOfView = 30f;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Spawn()
        {
            var go = new GameObject(nameof(AvatarStage));
            DontDestroyOnLoad(go);
            go.AddComponent<AvatarStage>();
        }

        async void Start()
        {
            try
            {
                await LoadAsync();
            }
            catch (Exception e)
            {
                Debug.LogError($"[AvatarStage] {e}");
                BuildInfoLabel.ShowError(e.Message);
            }
        }

        async UniTask LoadAsync()
        {
            var dir = Path.Combine(Application.streamingAssetsPath, AvatarDirectory);
            var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.vrm") : Array.Empty<string>();
            if (files.Length == 0)
            {
                throw new FileNotFoundException($"{dir} に VRM がない");
            }
            var path = files[0];
            var bytes = await UniTask.RunOnThreadPool(() => File.ReadAllBytes(path));

            var gltfData = new GlbBinaryParser(bytes, Path.GetFileNameWithoutExtension(path)).Parse();
            var vrmData = new VRMData(gltfData);
            using var context = new VRMImporterContext(vrmData);
            var instance = await context.LoadAsync(new RuntimeOnlyAwaitCaller());
            var avatar = instance.gameObject;

            var animator = avatar.GetComponent<Animator>();
            animator.runtimeAnimatorController = Resources.Load<RuntimeAnimatorController>(IdleControllerResource);

            var camera = Camera.main;
            Frame(camera, animator);

            var lookAt = avatar.GetComponent<VRMLookAtHead>();
            if (lookAt != null)
            {
                lookAt.Target = camera.transform;
            }

            var blink = avatar.AddComponent<VRMBlink>();
            blink.Setup(avatar);
            blink.StartBlinkAsync().Forget();

            instance.ShowMeshes();
            // ShowMeshes はすべてのレンダラーを有効にするので、アバターごとの設定はその後に当てる。
            AvatarProfile.Load(Path.GetFileNameWithoutExtension(path)).Apply(avatar);
        }

        // 縦持ちの画面に、頭の上から腰までが収まるように正面から撮る。
        static void Frame(Camera camera, Animator animator)
        {
            var head = animator.GetBoneTransform(HumanBodyBones.Head).position;
            var hips = animator.GetBoneTransform(HumanBodyBones.Hips).position;
            var top = head.y + 0.15f;
            var bottom = hips.y - 0.05f;
            var height = top - bottom;
            var center = new Vector3(head.x, (top + bottom) / 2f, head.z);

            camera.fieldOfView = FieldOfView;
            var distance = height / 2f / Mathf.Tan(FieldOfView / 2f * Mathf.Deg2Rad) * 1.1f;
            // UniVRM 0.x で読み込んだモデルは +Z を向くので、+Z 側から -Z を向いて撮る。
            camera.transform.SetPositionAndRotation(center + Vector3.forward * distance, Quaternion.Euler(0f, 180f, 0f));
            camera.nearClipPlane = 0.05f;
        }
    }
}
