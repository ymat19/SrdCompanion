using System;
using UnityEngine;

namespace SrdCompanion
{
    // 仕事の机の目覚まし時計（WorkUnlocks）の針を、端末の時計に合わせる。針のメッシュは、どれも 12 時を指す向きに作ってある。
    public sealed class DeskClock : MonoBehaviour
    {
        [SerializeField] Transform hourHand;
        [SerializeField] Transform minuteHand;
        [SerializeField] Transform secondHand;

        int shown = -1;

        void Update()
        {
            var now = DateTime.Now;
            if (now.Second == shown) return;
            shown = now.Second;
            Turn(hourHand, (now.Hour % 12 + now.Minute / 60f) * 30f);
            Turn(minuteHand, (now.Minute + now.Second / 60f) * 6f);
            Turn(secondHand, now.Second * 6f);
        }

        static void Turn(Transform hand, float degrees) => hand.localRotation = Quaternion.Euler(0f, 0f, degrees);
    }
}
