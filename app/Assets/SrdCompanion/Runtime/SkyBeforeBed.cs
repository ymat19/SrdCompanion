using System.Linq;
using UnityEngine;
using UnityEngine.Rendering;

namespace SrdCompanion
{
    // ベッドがフェードする間、カメラのスカイボックスを、不透明の物より先にも描く。フェード中のベッドは、後ろの絵に重ねて描かれ、
    // デプスも書くので、あとから描かれるスカイボックスは、ベッドの範囲に入らず、前のフレームの絵が残る。
    // Unity の設定で済ませないのは、ビルトインのレンダーパイプラインが、スカイボックスを必ず不透明の物のあとに描き、マテリアルの
    // renderQueue でも順を変えられないため（マニュアル「Rendering order in the Built-In Render Pipeline」）。スカイボックスを描く
    // CreateSkyboxRendererList は、スクリプタブルレンダーパイプラインにしか無い。空だけを描くカメラを足さないのは、
    // ELF-MN1 の両目の射影を、Spatial Reality Display のプラグインが毎フレーム決めるため。
    // 不透明の物のあとのスカイボックスを止めないのは、フェードの始まりと終わりで、描き方を切り替えずに済ませるため。
    [RequireComponent(typeof(Camera), typeof(Skybox))]
    public sealed class SkyBeforeBed : MonoBehaviour
    {
        const CameraEvent Before = CameraEvent.BeforeForwardOpaque;

        // Skybox/6 Sided のパスの順（Front、Back、Left、Right、Up、Down）に並べた、面の向きと、絵の上の向き。
        static readonly (Vector3 face, Vector3 up)[] Sides =
        {
            (Vector3.forward, Vector3.up), (Vector3.back, Vector3.up), (Vector3.right, Vector3.up),
            (Vector3.left, Vector3.up), (Vector3.up, Vector3.back), (Vector3.down, Vector3.forward),
        };

        [SerializeField] RoomFaces[] rooms;

        Camera view;
        Skybox skybox;
        Mesh box;
        CommandBuffer commands;

        void Awake()
        {
            (view, skybox) = (GetComponent<Camera>(), GetComponent<Skybox>());
            commands = new CommandBuffer { name = "SkyBeforeBed" };
            box = new Mesh { name = "SkyBeforeBed", subMeshCount = Sides.Length };
            box.SetVertices(Sides.SelectMany(s =>
            {
                var right = Vector3.Cross(s.up, s.face);
                return new[] { s.face - right - s.up, s.face - right + s.up, s.face + right + s.up, s.face + right - s.up };
            }).ToArray());
            box.SetUVs(0, Sides.SelectMany(_ => new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right }).ToArray());
            for (var i = 0; i < Sides.Length; i++) box.SetIndices(new[] { i * 4, i * 4 + 1, i * 4 + 2, i * 4 + 3 }, MeshTopology.Quads, i);
        }

        void OnEnable() => view.AddCommandBuffer(Before, commands);

        void OnDisable() => view.RemoveCommandBuffer(Before, commands);

        void OnPreRender()
        {
            commands.Clear();
            if (skybox.material == null || !rooms.Any(r => r.BedFading)) return;
            // 立方体の角も、ファークリップ面より手前に収める。
            var matrix = Matrix4x4.TRS(view.cameraToWorldMatrix.GetColumn(3), Quaternion.identity, Vector3.one * (view.farClipPlane / 2f));
            for (var i = 0; i < Sides.Length; i++) commands.DrawMesh(box, matrix, skybox.material, i, i);
        }

        void OnDestroy()
        {
            commands.Release();
            Destroy(box);
        }
    }
}
