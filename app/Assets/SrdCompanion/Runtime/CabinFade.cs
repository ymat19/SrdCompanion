using UnityEngine;

namespace SrdCompanion
{
    // 寝室の壁と家具の Renderer を、半透明にしてフェードさせる。カメラが奥の壁の裏へ動いたとき、壁を一度に消さずにフェードし、
    // カメラとアバターの間に家具が入ったとき、家具を半透明にする（RoomFaces.UpdateCutaway と UpdateOcclusion）。
    // 実在のゲームのやり方: 遮るものを半透明にするのは、Unity のゲームで広く使われる（Asset Store の Fade Obstructions、See-through など）。
    // Cinemachine の Deoccluder は、障害物があればカメラを寄せる（Pull Camera Forward）が、このアプリのカメラは ELF-MN1 の箱で、
    // 寄せると部屋の構図が崩れるため採らない。
    // 材質の Standard シェーダーの Fade モードの複製は、SceneBuilder が材質アセットとして作り、このコンポーネントが参照する。
    // 実行時に Fade のキーワードを付けた材質を作ると、プレイヤーのビルドで、そのシェーダーの種類（variant）が含まれない。
    public sealed class CabinFade : MonoBehaviour
    {
        [SerializeField] Renderer target;
        [SerializeField] Material[] originals;
        [SerializeField] Material[] fades;
        [SerializeField] bool isWall;

        Material[] instances;
        float alpha = 1f;
        float presence = 1f;
        float uncovered = 1f;
        float shown = 1f;

        // 出し入れの間、アバターより先に描くか（RoomFaces.SetBedPresence）。カメラを遮るときは、アバターの手前に重ねるので使わない。
        bool beforeAvatar;

        public bool IsWall => isWall;
        public float Alpha => alpha;
        public float Uncovered => uncovered;
        public Bounds Bounds => target.bounds;

        public void Setup(Renderer renderer, Material[] original, Material[] fade, bool wall)
        {
            (target, originals, fades, isWall) = (renderer, original, fade, wall);
        }

        // カメラを遮るときの不透明度。
        public void SetAlpha(float value)
        {
            alpha = Mathf.Clamp01(value);
            Show();
        }

        // 出し入れする家具の不透明度（RoomFaces.UpdateYields）。遮るときの不透明度に掛ける。
        public void SetPresence(float value, bool drawBeforeAvatar = false)
        {
            beforeAvatar = drawBeforeAvatar;
            presence = Mathf.Clamp01(value);
            Show();
        }

        // 踊る間に、舞台の壁が覆う物の不透明度（DanceStage）。遮るときと出し入れの不透明度は、踊る間も RoomFaces が変えるので、別に持って掛ける。
        public void SetUncovered(float value)
        {
            uncovered = Mathf.Clamp01(value);
            Show();
        }

        // 1 で元の（不透明の）材質。1 より小さいとき、Fade モードの複製に替えて、色の不透明度を a にする。0 で描かない。
        void Show()
        {
            var a = alpha * presence * uncovered;
            if (Mathf.Approximately(a, shown) && target.enabled == (a > 0f)) return;
            shown = a;
            target.enabled = a > 0f;
            if (a >= 1f)
            {
                target.sharedMaterials = originals;
                return;
            }
            if (instances == null)
            {
                instances = new Material[fades.Length];
                for (var i = 0; i < fades.Length; i++) instances[i] = new Material(fades[i]);
            }
            foreach (var material in instances)
            {
                var color = material.color;
                color.a = a;
                material.color = color;
                material.renderQueue = (int)(beforeAvatar ? UnityEngine.Rendering.RenderQueue.AlphaTest : UnityEngine.Rendering.RenderQueue.Transparent);
            }
            target.sharedMaterials = instances;
        }

        void OnDestroy()
        {
            if (instances == null) return;
            foreach (var material in instances) if (material != null) Destroy(material);
        }
    }
}
