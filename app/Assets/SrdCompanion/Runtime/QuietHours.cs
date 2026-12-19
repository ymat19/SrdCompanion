using System;
using UnityEngine;

namespace SrdCompanion
{
    // 話さない時間帯（astrbot_proactive_reply の sleep_hours の既定値 22:00-8:00）。ProactiveSpeech の自発的な発話と、
    // AvatarRoutine の昼と夜の重み（Item 82）が、同じ計算を使う。境目は、オーナーの指示で、開始と終了のそれぞれに
    // ±MarginMinutes 分の幅を持たせる（調べた実装は、どれも固定の時刻で、幅の手本が無い）。幅は引き直すと境目が動いて、時間帯の
    // 途中で外れるので、時間帯を出るたびに引き直す。
    public static class QuietHours
    {
        public const int StartHour = 22;
        public const int EndHour = 8;
        public const float MarginMinutes = 30f;

        public static float DrawOffset(float marginMinutes) => UnityEngine.Random.Range(-marginMinutes, marginMinutes);

        public static bool Contains(DateTime now, int startHour, int endHour, float startOffset, float endOffset)
        {
            var minutes = now.TimeOfDay.TotalMinutes;
            var start = startHour * 60 + startOffset;
            var end = endHour * 60 + endOffset;
            return start > end ? minutes >= start || minutes < end : minutes >= start && minutes < end;
        }
    }
}
