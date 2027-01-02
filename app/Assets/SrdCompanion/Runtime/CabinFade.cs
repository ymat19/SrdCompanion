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
        // 半透明の間に、ほかの半透明の物より後ろへずらす描画の順。
        [SerializeField] int queueOffset;
        // 半透明の間に、デプスを書くか。材質アセットの _ZWrite に頼らないのは、エディターが Standard シェーダーの材質を読み込むときに、Fade モードの既定（0）へ戻すため。
        [SerializeField] bool writeDepth;

        const int StageQueueOffset = 100;
        static readonly int ZWrite = Shader.PropertyToID("_ZWrite");

        Material[] instances;
        float alpha = 1f;
        float presence = 1f;
        float stageLevel;
        float shown = 1f;
        bool solid = true;
        // 踊る間の視点の向きと、家具を最後に薄くしたときの向き。
        Vector3 view, occludedView;
        // 同じく、ズームと移動（SrdViewSpaceFit.OrbitFraming）。
        Vector3 framing, occludedFraming;
        const float SameFraming = 0.03f;
        bool ViewMoved => Vector3.Angle(view, occludedView) > SameViewDegrees || Vector3.Distance(framing, occludedFraming) > SameFraming;
        bool rising;
        float settledAlpha = -1f;
        // 元の材質で間引いた家具を、半透明の材質に移す途中の、間引きの割合（1 から 0 へ）。
        float grain;
        const float GrainSeconds = 0.25f;
        // 壁と壁に掛けた物を、アバターの後ろに描くか。
        bool behindAvatar;
        const float SameViewDegrees = 3f;

        // 出し入れの間、アバターより先に描くか（RoomFaces.SetBedPresence）。カメラを遮るときは、アバターの手前に重ねるので使わない。
        bool beforeAvatar;

        public bool IsWall => isWall;
        public float Alpha => alpha;
        // いま、半透明の材質に替えているか、描いていない。
        public bool Translucent => shown < 1f;
        // 半透明から、元の濃さへ戻る途中か。
        public bool Returning => rising && Translucent;
        // 元の材質のまま薄くする間の、描く画素の割合（StageDither.cginc）。
        public float Kept { get; private set; } = 1f;
        // 舞台が消えたあとも、画素を間引いているか。消えるときに不透明度が途中の値なら、材質を替えると急に変わるので、0 か 1 に着くまで間引く。
        public bool Settling { get; private set; }
        public Bounds Bounds => target.bounds;

        public void Setup(Renderer renderer, Material[] original, Material[] fade, bool wall, int offset, bool depth)
        {
            (target, originals, fades, isWall, queueOffset, writeDepth) = (renderer, original, fade, wall, offset, depth);
        }

        // 壁と壁に掛けた物が、アバターより奥にあるか。奥にあるときは、舞台のために家具のデプスを戻す前（StageCover.shader）に描く。あとに描くと、半透明の
        // 壁が、手前の家具を塗りつぶす。描く順は、不透明度を変えるときに反映する。
        public void SetBehindAvatar(bool value) => behindAvatar = value;

        // カメラを遮るときの不透明度。
        public void SetAlpha(float value)
        {
            rising = value > alpha;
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

        // 踊る間の舞台の不透明度（DanceStage）。舞台は、元の材質の家具には上から重なる（StageCover.shader）が、半透明に替えた家具は舞台のあとに描くので、
        // 半透明の間だけ、舞台が現れるにつれて薄くする。
        public void SetStageLevel(float value, Vector3 viewDirection, Vector3 viewFraming, bool inBedroom)
        {
            // 向きは踊る間だけ分かる。視点を回した直後で、元の濃さへ戻る途中に踊り始めたら、遮る向きは分からないので、いまの向きではないことにする。
            if (stageLevel <= 0f && value > 0f && rising) occludedView = -viewDirection;
            (stageLevel, view, framing) = (Mathf.Clamp01(value), viewDirection, viewFraming);
            // 途中で ELF-MN1 をつなぐか外すと、映らなくなった部屋の不透明度は、途中の値で止まる。
            Settling = inBedroom && target.gameObject.activeInHierarchy && (Settling || stageLevel > 0f);
            // 家具がアバターを遮って薄いまま止まったら、網目が残らないように、半透明の材質へ徐々に移す。
            var resting = alpha * presence;
            if (stageLevel > 0f || !Settling) grain = 0f;
            else if (grain > 0f) grain = Mathf.MoveTowards(grain, 0f, Time.deltaTime / GrainSeconds);
            else if (solid && !isWall && resting > 0f && resting < 1f && resting == settledAlpha) (solid, grain) = (false, 1f);
            settledAlpha = resting;
            Show();
            if (stageLevel <= 0f && !(solid && Kept < 1f) && grain <= 0f) Settling = false;
        }

        // 1 で元の（不透明の）材質。1 より小さいとき、Fade モードの複製に替えて、色の不透明度を a にする。0 で描かない。
        void Show()
        {
            var a = alpha * presence;
            // 舞台が現れる間と消える間は、材質を替えない。替えると、そのフレームで、画素を間引いた家具と半透明の家具が入れ替わる。
            // 家具がアバターを遮る視点でも、踊って動いている間は、遮らなくなって不透明度が 1 に戻る。踊り終えると、また薄くなるので、視点が変わるまで、
            // 半透明の材質で消える。
            // 元の濃さへ戻る途中は、もう遮っていないので、向きを覚えない。
            if (a < 1f && !rising) (occludedView, occludedFraming) = (view, framing);
            // 描いていない間に元の材質へ戻すのは、半透明の材質で再び現れると、影を受けず、ランプの光で白く見えるためである。
            if (stageLevel <= 0f) solid = a >= 1f || (Settling && solid && a > 0f);
            // 壁に掛けた物の不透明度は、視点だけで決まるので、踊りの間に元の材質へ戻してよい。
            else if (a <= 0f || (isWall && stageLevel >= 1f)) solid = true;
            else if (stageLevel >= 1f) solid = a >= 1f && (solid || ViewMoved);
            // 舞台が現れるか消える間に視点を回して、遮らなくなったら、家具がまだ薄いうちに元の材質へ戻す。濃くなってから戻すと、影が急に現れる。
            else if (rising && ViewMoved) solid = true;
            Kept = solid ? a : 1f;
            if (!solid && grain > 0f && a > 0f)
            {
                // 描く画素を増やしながら、その分だけ画素を薄くする。平均の濃さは変わらない。
                Kept = Mathf.Lerp(1f, a, grain);
                a /= Kept;
            }
            else if (!solid) a *= 1f - stageLevel;
            else if (a > 0f) a = 1f;
            if (Mathf.Approximately(a, shown) && target.enabled == (a > 0f)) return;
            shown = a;
            target.enabled = a > 0f;
            // 舞台の StageCover（-2）より先。
            if (isWall) target.sortingOrder = behindAvatar && a < 1f ? -3 : 0;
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
            // 家具はデプスを書くので、舞台の光の筋より先に描くと、光の筋が家具の形に欠けて、家具が薄くなったあとも暗い破片が残る。舞台が出ている間は、
            // ほかの半透明の物のあとに描く。
            var transparent = (int)UnityEngine.Rendering.RenderQueue.Transparent + (stageLevel > 0f ? StageQueueOffset : 0) + queueOffset;
            foreach (var material in instances)
            {
                // 壁の裏から見る間、窓枠はアバターの手前にある。デプスを書くと、あとに描くアバターの半透明の服が、窓枠の形に欠ける。
                material.SetFloat(ZWrite, writeDepth && (!isWall || behindAvatar) ? 1f : 0f);
                var color = material.color;
                color.a = a;
                material.color = color;
                material.renderQueue = beforeAvatar ? (int)UnityEngine.Rendering.RenderQueue.AlphaTest : transparent;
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
