using UnityEngine;

namespace SrdCompanion
{
    // ダブルタップして、そのまま 1 本指を縦に動かすズーム（Google マップなどの 1 本指のズームと同じ操作。オーナーの指示は、上へ動かすとズームイン、
    // 下へ動かすとズームアウト）。しきい値は、Android の ViewConfiguration の値に合わせる（Google マップが使う GestureDetector と同じ）。
    // iOS の UIKit には、ダブルタップの間隔と距離を決める定数が無い。
    // 位置は Panel の座標（pt。原点は左上、下が正）。
    public class DoubleTapZoomGesture
    {
        // ViewConfiguration.getDoubleTapTimeout()（300 ms）、DOUBLE_TAP_MIN_TIME（40 ms）、DOUBLE_TAP_SLOP（100 dp）、TOUCH_SLOP（8 dp）。
        public const float DoubleTapTimeout = 0.3f;
        public const float DoubleTapMinTime = 0.04f;
        public const float DoubleTapSlop = 100f;
        public const float TouchSlop = 8f;
        // 領域の高さ 1 つ分を動かすと、ズームの範囲（0.5〜3 倍の 6 倍）を端から端まで動く。Android の ScaleGestureDetector の値は、
        // 動いた距離でなく、指の位置の変化の比なので、そのままは使えない。
        public const float RangeRatio = 6f;

        public enum Phase { Idle, TapPending, SecondDown, Zooming }

        public Phase Current { get; private set; }
        public bool Active => Current == Phase.SecondDown || Current == Phase.Zooming;
        public Vector2 PendingTapPosition { get; private set; }
        float tapUpTime;
        Vector2 anchor;

        // 1 回目のタップの確定を、いつまで待つか。0 以下なら待っていない。
        public float PendingDeadline => Current == Phase.TapPending ? tapUpTime + DoubleTapTimeout : -1f;

        public enum DownResult { Normal, DoubleTapDown }

        // 指が触れた。1 回目のタップの確定待ちで、ダブルタップの時間と距離に収まっていれば DoubleTapDown。
        // 収まらなければ Normal を返す。このとき、確定待ちのタップは、呼んだ側が Flush で確定させる。
        public DownResult Down(Vector2 position, float time)
        {
            if (Current == Phase.TapPending
                && time - tapUpTime <= DoubleTapTimeout && time - tapUpTime >= DoubleTapMinTime
                && Vector2.Distance(position, PendingTapPosition) <= DoubleTapSlop)
            {
                (Current, anchor) = (Phase.SecondDown, position);
                return DownResult.DoubleTapDown;
            }
            return DownResult.Normal;
        }

        // 指が動いた。ズームに入っていれば、領域の高さ height に対する、始めのズームからの倍率を返す。入っていなければ 1。
        public float Move(Vector2 position, float height)
        {
            if (!Active || height <= 0f) return 1f;
            var up = anchor.y - position.y;
            if (Current == Phase.SecondDown && Mathf.Abs(up) > TouchSlop) Current = Phase.Zooming;
            if (Current != Phase.Zooming) return 1f;
            var offset = up - Mathf.Sign(up) * TouchSlop;
            return Mathf.Exp(Mathf.Log(RangeRatio) * offset / height);
        }

        public enum UpResult { None, Tapped, DoubleTapWithoutDrag, ZoomEnded }

        // 指が離れた。動かさずに離したタップは Tapped（確定待ちに入る）。
        public UpResult Up(Vector2 position, float time, bool moved)
        {
            switch (Current)
            {
                case Phase.SecondDown:
                    Current = Phase.Idle;
                    return UpResult.DoubleTapWithoutDrag;
                case Phase.Zooming:
                    Current = Phase.Idle;
                    return UpResult.ZoomEnded;
                default:
                    if (moved) { Current = Phase.Idle; return UpResult.None; }
                    (Current, PendingTapPosition, tapUpTime) = (Phase.TapPending, position, time);
                    return UpResult.Tapped;
            }
        }

        // 確定待ちのタップを確定する。待ち時間が過ぎていなければ（force でなければ）false。
        public bool Flush(float time, bool force, out Vector2 position)
        {
            position = PendingTapPosition;
            if (Current != Phase.TapPending || !force && time - tapUpTime < DoubleTapTimeout) return false;
            Current = Phase.Idle;
            return true;
        }

        // 指が 2 本になったときなど、操作を取り消す。
        public void Cancel() => Current = Phase.Idle;
    }
}
