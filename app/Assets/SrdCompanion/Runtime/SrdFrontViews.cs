using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SrdCompanion
{
    // 手前の面を越えた物を選び、SrdFrontView に描かせる。面は SrdViewSpaceFit が決める。
    // SrdViewSpaceFit の LateUpdate で選ばないのは、そのあとに、揺れ物（VRMSpringBone の 11000）と手や頭の補正（SnackMouthful の 26000 まで）が
    // 骨を動かすため。目のカメラは面より前を描かないので、越えた物を選び損ねると、その部分が欠ける。
    [DefaultExecutionOrder(30000)]
    public sealed class SrdFrontViews : MonoBehaviour
    {
        // 越えなくなってから、描き続ける秒数。足を揺らす間は 1 秒に 3 回ほど越えたり戻ったりし、そのたびに描画の負荷が変わる。
        const float HoldSeconds = 1f;

        readonly Dictionary<Renderer, float> crossedAt = new();
        readonly HashSet<Renderer> shown = new();
        SrdFrontView[] views = System.Array.Empty<SrdFrontView>();
        Renderer[] scene = System.Array.Empty<Renderer>();
        FrontReach reach;
        Plane front;
        bool placed, clipped;

        public ElfInfo Info { private get; set; }

        // 面を越えた物を描いている。
        public bool Showing => shown.Count > 0;

        // 服を替えたときに呼び直さないのは、頂点の読み直しで画面が止まるため。服が変える表示とシェイプの重みは、FrontReach が毎フレーム読む。
        public void Fit(GameObject avatar) => reach = new FrontReach(avatar);

        public void Arrange(Camera left, Camera right)
        {
            if (views.Length == 0) views = new[] { SrdFrontView.Create(left, right), SrdFrontView.Create(right, left) };
            scene = FindObjectsByType<Renderer>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            crossedAt.Clear();
        }

        // 毎フレーム受ける。clip は、面より前を、描かずに切る間（座るアクティビティ）。
        public void Place(Plane plane, bool clip) => (front, clipped, placed) = (plane, clip, true);

        void LateUpdate()
        {
            shown.Clear();
            // 接続していない間は、受けない。
            if (!placed) return;
            placed = false;
            if (clipped) crossedAt.Clear();
            else reach.Crossing(front, crossedAt);
            foreach (var (renderer, time) in crossedAt)
                if (Time.time - time < HoldSeconds && renderer != null) shown.Add(renderer);
            // 目のカメラは面より前を切り、SrdFrontView はそのあとに描く。字幕も描かないと、面を越えた足の下に隠れる。
            if (shown.Count > 0 && Info != null) foreach (var renderer in Info.CaptionRenderers) shown.Add(renderer);
            foreach (var view in views) view.Show(front, shown, scene);
        }
    }
}
