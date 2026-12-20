using System.Collections.Generic;
using UnityEngine;

namespace SrdCompanion
{
    // 指 2 本のタッチ位置から、ズームと移動を分ける（Item 89 の設計書 3.7）。分ける条件は、App UI 2.3.3 の PinchGestureRecognizer の
    // 定数（指の間隔が始めから 20 px 変わった、かつ片方の指が止まっているか、指 2 本の動きの内積が -0.2 未満）と同じにする。
    // App UI の PinchGestureEvent は、ビルド 627 の実機で一度も来なかった（Sentry のログ）ので、Input.touches から直接求める。
    public class TwoFingerViewGesture
    {
        const float StartDistance = 20f;
        const float DotThreshold = -0.2f;
        const float StationarySqr = 1e-6f;

        public enum Mode { Undecided, Pinch, Pan }

        public Mode CurrentMode { get; private set; }
        public bool HasTwoFingers { get; private set; }
        // 指が 2 本になった時点の間隔と、いまの間隔（画面のピクセル）。
        public float StartDistanceValue { get; private set; }
        public float Distance { get; private set; }
        public int Frames { get; private set; }
        // ピンチのとき、始めの間隔に対する、いまの間隔の比。
        public float Ratio => StartDistanceValue > 0f ? Distance / StartDistanceValue : 1f;
        // 移動のとき、前のフレームからの中ほどの動き（画面のピクセル、原点は左下）。移動に決まったフレームは、始めからの動き。
        public Vector2 PanDelta { get; private set; }
        Vector2 prevA, prevB, startCenter;

        // 指の位置の列を渡す。指が 2 本でなければ、操作を終える。戻り値は、このフレームで指が 2 本揃っていたか。
        public bool Update(IReadOnlyList<Vector2> fingers)
        {
            PanDelta = Vector2.zero;
            if (fingers == null || fingers.Count != 2)
            {
                HasTwoFingers = false;
                return false;
            }
            var a = fingers[0];
            var b = fingers[1];
            Distance = Vector2.Distance(a, b);
            var center = (a + b) / 2f;
            if (!HasTwoFingers)
            {
                (HasTwoFingers, CurrentMode, Frames) = (true, Mode.Undecided, 0);
                (prevA, prevB, startCenter, StartDistanceValue) = (a, b, center, Distance);
                return true;
            }
            Frames++;
            var deltaA = a - prevA;
            var deltaB = b - prevB;
            var pinchLike = deltaA.sqrMagnitude < StationarySqr || deltaB.sqrMagnitude < StationarySqr
                || Vector2.Dot(deltaA.normalized, deltaB.normalized) < DotThreshold;
            if (CurrentMode == Mode.Undecided)
            {
                if (pinchLike && Mathf.Abs(Distance - StartDistanceValue) > StartDistance) CurrentMode = Mode.Pinch;
                else if (!pinchLike && (center - startCenter).magnitude > StartDistance)
                {
                    CurrentMode = Mode.Pan;
                    PanDelta = center - startCenter;
                }
            }
            else if (CurrentMode == Mode.Pan) PanDelta = center - (prevA + prevB) / 2f;
            (prevA, prevB) = (a, b);
            return true;
        }
    }
}
