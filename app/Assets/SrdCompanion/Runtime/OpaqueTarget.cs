using UnityEngine;

namespace SrdCompanion
{
    // 端末の画面のカメラが描き終えたら、描画先（RenderTexture）の不透明度を 1 に戻す。CabinFade が半透明の家具を描くと、不透明度が
    // 1 より下がり、UI の Image を通して、パネルの明るい地の色が家具に足される。不透明度の無い形式の RenderTexture を使わないのは、
    // iOS で描ける形式（B10G11R11 など）だと、明るい色の階調が 8 ビットより粗くなるため。
    public sealed class OpaqueTarget : MonoBehaviour
    {
        // 色を変えずに、不透明度だけに 1 を足す（SceneBuilder.AddOpaqueTarget）。
        [SerializeField] Material material;

        void OnPostRender()
        {
            GL.PushMatrix();
            GL.LoadOrtho();
            material.SetPass(0);
            GL.Begin(GL.QUADS);
            GL.Color(new Color(0f, 0f, 0f, 1f));
            GL.Vertex3(0f, 0f, 0f);
            GL.Vertex3(0f, 1f, 0f);
            GL.Vertex3(1f, 1f, 0f);
            GL.Vertex3(1f, 0f, 0f);
            GL.End();
            GL.PopMatrix();
        }
    }
}
