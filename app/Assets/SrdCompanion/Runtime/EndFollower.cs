using UnityEngine;
using UnityEngine.UIElements;

namespace SrdCompanion
{
    // 会話の一覧を、最下部（最新の会話）に合わせ続ける。利用者が上へ読み返している間は動かさず、最下部へ戻したら、また合わせる。
    // UI Toolkit の ScrollView には、末尾に追従する設定が無い（ScrollView の文書の ScrollTo、scrollOffset、elasticity、
    // touchScrollBehavior を見た）。
    sealed class EndFollower
    {
        readonly ScrollView list;
        // 利用者がスクロールを終えたときだけ変える（iOS のメッセージ系のアプリや SwiftUI の defaultScrollAnchor(.bottom) と同じ）。吹き出しの
        // 高さは、足したあとにも変わる（FitToText、折り返し）ので、足した時点の位置では判断しない（Item 84）。
        bool following = true;
        // 指が触れている間は、following が true でも動かさない。読み返すために動かしている途中で、増えた会話に引き戻される。
        // 一覧を動かすのは、最初に置いた指だけなので、その指の番号を持つ。
        int? finger;
        // 指を置いたときのスクロール位置。動かさずに離したら、触れている間に会話が増えていても、追従を続ける。
        float pressedAt;
        IVisualElementScheduledItem watch;

        public EndFollower(ScrollView list)
        {
            this.list = list;
            // 内容か、見える範囲の大きさが変わるたびに、追従中なら最下部へ戻す。verticalScroller.valueChanged では following を更新しない。
            // 内容が伸びたときにも呼ばれ、追従中なのに false になるため。
            list.contentContainer.RegisterCallback<GeometryChangedEvent>(_ => Follow());
            list.contentViewport.RegisterCallback<GeometryChangedEvent>(_ => Follow());
            list.RegisterCallback<PointerDownEvent>(e =>
            {
                // スクロールの要らない一覧では、App UI の Tray がポインターを確保し（CompanionScreen.ShowInTray）、離したことが届かない。
                if (list.verticalScroller.highValue <= 0f) return;
                if (finger == null || finger == e.pointerId) (finger, pressedAt) = (e.pointerId, list.verticalScroller.value);
            }, TrickleDown.TrickleDown);
            list.RegisterCallback<PointerUpEvent>(e => Release(e.pointerId), TrickleDown.TrickleDown);
            list.RegisterCallback<PointerCancelEvent>(e => Release(e.pointerId), TrickleDown.TrickleDown);
            // スクロールが始まると、contentContainer がポインターを確保し、指を離したことは list に届かない。確保が外れたときに、離したとみなす。
            list.contentContainer.RegisterCallback<PointerCaptureOutEvent>(e => Release(e.pointerId));
            list.RegisterCallback<WheelEvent>(_ =>
            {
                pressedAt = float.NaN;
                WatchScroll();
            }, TrickleDown.TrickleDown);
        }

        // 一覧を出し直したとき。隠れている間は、吹き出しの位置で最下部を見ているかを判断できない。
        public void Restart()
        {
            (following, finger) = (true, null);
            list.schedule.Execute(Follow);
        }

        void Release(int pointer)
        {
            if (finger != pointer) return;
            finger = null;
            WatchScroll();
        }

        // ScrollTo は、最後の吹き出しの下端で止まり、その下の余白が画面の外に残る。「これまでの会話」では、吹き出しがホームインジケーターに重なる。
        // highValue は、全部が見えているときは負になり、そのまま送ると、中身が下へずれる。
        void Follow()
        {
            if (following && finger == null) list.verticalScroller.value = Mathf.Max(0f, list.verticalScroller.highValue);
        }

        // 指を離した瞬間はまだ最下部にいて、フリックの慣性で上へ動くのは、そのあとである。following を離した瞬間の位置だけで
        // 決めると true のままになり、次の吹き出しで最下部へ戻される。そのため、スクロール位置が止まるまで、位置を見続ける。
        // verticalScroller.valueChanged は、吹き出しの再生成で値が丸められる分でも呼ばれるので、利用者の操作と区別できない。
        void WatchScroll()
        {
            watch?.Pause();
            var last = float.NaN;
            var still = 0;
            watch = list.schedule.Execute(() =>
            {
                var value = list.verticalScroller.value;
                if (Mathf.Approximately(value, pressedAt)) Follow();
                else following = IsAtEnd();
                still = Mathf.Approximately(value, last) ? still + 1 : 0;
                last = value;
            }).Every(50).Until(() => still >= 3);
        }

        // 最後の吹き出しの下端が見えていれば、最下部とみなす。下の余白（ホームインジケーターの分）まで送っていなくてもよい。1 画素の許容は、
        // UI Toolkit が位置を画素の格子に丸める分（FitToText と同じ）。
        bool IsAtEnd()
        {
            var column = list.contentContainer;
            if (column.childCount == 0) return true;
            var last = column[column.childCount - 1];
            return last.worldBound.yMax <= list.contentViewport.worldBound.yMax + 1f / list.scaledPixelsPerPoint;
        }
    }
}
