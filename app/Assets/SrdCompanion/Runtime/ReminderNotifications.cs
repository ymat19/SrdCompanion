using System;
using System.Collections.Generic;
using System.Linq;
using Cysharp.Threading.Tasks;
using UnityEngine;
#if UNITY_IOS
using Unity.Notifications.iOS;
#endif

namespace SrdCompanion
{
    // リマインダー（Item 85）のローカル通知。アプリが閉じている間、バックグラウンドの間は、キャラが話せない（UIBackgroundModes に audio が無い）ので、
    // iOS の通知で知らせる。Unity の Mobile Notifications（com.unity.mobile.notifications。UNUserNotificationCenter のラッパー）を使う。
    // APNs のリモート通知は使わない。登録はアプリが前面にあるときの会話で行うので、登録の直後にローカル通知を予約できる。
    // 前面にいる間は、iOSNotification.ShowInForeground の既定値（false）のままにして、バナーと音を出さない（キャラが話すため）。
    public static class ReminderNotifications
    {
        const string Prefix = "reminder.";
        const string NowSuffix = ".now";

        public static bool Supported => Application.platform == RuntimePlatform.IPhonePlayer;

#if UNITY_IOS
        // Apple の Human Interface Guidelines の Privacy「Requesting permission」は、機能を使う時点で許可を求め、起動時は避けるよう書いている。
        // リマインダーが 1 件以上登録された時点（利用者が機能を使った直後）に、1 回だけ求める。許可を求めたあとの状態は、システムが覚える。
        public static async UniTask EnsureAuthorizationAsync()
        {
            if (!Supported) return;
            if (iOSNotificationCenter.GetNotificationSettings().AuthorizationStatus != AuthorizationStatus.NotDetermined) return;
            using var request = new AuthorizationRequest(AuthorizationOption.Alert | AuthorizationOption.Sound, false);
            await UniTask.WaitUntil(() => request.IsFinished);
            Debug.Log($"[ReminderNotifications] 通知の許可を求めた。結果 {(request.Granted ? "許可" : "拒否")}");
        }

        // 取得した一覧に合わせて、リマインダーのローカル通知を全部取り消してから予約し直す。NotifyNow の通知は、1 秒後に出るまでの間に
        // 取り消さないよう、残す。
        public static void Reschedule(IEnumerable<ReminderClock.Reminder> reminders, string title)
        {
            if (!Supported) return;
            foreach (var scheduled in iOSNotificationCenter.GetScheduledNotifications().Where(n => n.Identifier.StartsWith(Prefix) && !n.Identifier.EndsWith(NowSuffix)))
            {
                iOSNotificationCenter.RemoveScheduledNotification(scheduled.Identifier);
            }
            var count = 0;
            foreach (var reminder in reminders)
            {
                if (TryDaily(reminder, out var utc))
                {
                    // 毎日の登録は、繰り返しの通知 1 件にする。
                    Schedule($"{Prefix}{reminder.Id}", title, reminder.Text, new iOSNotificationCalendarTrigger { Hour = utc.Hour, Minute = utc.Minute, UtcTime = true, Repeats = true });
                    count++;
                    continue;
                }
                // それ以外は、サーバーが返した、これから先の回を、繰り返しなしの通知にする（Unity のトリガーに曜日が無い）。アプリを開くたびに予約し直す。
                foreach (var at in reminder.Upcoming)
                {
                    var utc2 = DateTimeOffset.FromUnixTimeSeconds(at).UtcDateTime;
                    Schedule($"{Prefix}{reminder.Id}.{at}", title, reminder.Text, new iOSNotificationCalendarTrigger { Year = utc2.Year, Month = utc2.Month, Day = utc2.Day, Hour = utc2.Hour, Minute = utc2.Minute, Second = utc2.Second, UtcTime = true, Repeats = false });
                    count++;
                }
            }
            Debug.Log($"[ReminderNotifications] ローカル通知を {count} 件予約した");
        }

        // 人が ELF-MN1 の前にいないときは、前面にいても通知を出す（通知センターに残す）。
        public static void NotifyNow(string id, string title, string body)
        {
            if (!Supported) return;
            Schedule($"{Prefix}{id}{NowSuffix}", title, body, new iOSNotificationTimeIntervalTrigger { TimeInterval = TimeSpan.FromSeconds(1), Repeats = false }, showInForeground: true);
        }

        // キャラが話したあと、通知センターに残った分を削除する。
        public static void RemoveDelivered(string id)
        {
            if (!Supported) return;
            foreach (var delivered in iOSNotificationCenter.GetDeliveredNotifications().Where(n => n.Identifier.StartsWith($"{Prefix}{id}")))
            {
                iOSNotificationCenter.RemoveDeliveredNotification(delivered.Identifier);
            }
        }

        static void Schedule(string identifier, string title, string body, iOSNotificationTrigger trigger, bool showInForeground = false)
        {
            iOSNotificationCenter.ScheduleNotification(new iOSNotification(identifier)
            {
                Title = title,
                Body = body,
                ShowInForeground = showInForeground,
                ForegroundPresentationOption = PresentationOption.Banner | PresentationOption.List | PresentationOption.Sound,
                SoundType = NotificationSoundType.Default,
                Trigger = trigger,
            });
        }
#else
        public static UniTask EnsureAuthorizationAsync() => UniTask.CompletedTask;
        public static void Reschedule(IEnumerable<ReminderClock.Reminder> reminders, string title) { }
        public static void NotifyNow(string id, string title, string body) { }
        public static void RemoveDelivered(string id) { }
#endif

        // FREQ=DAILY;BYHOUR=h;BYMINUTE=m（日本時間）を、UTC の時刻にする。それ以外の繰り返しは false。
        // 次の回が 24 時間より先の登録は、まだ始まっていない。毎日の通知にすると開始前から出るので、false を返す。
        static bool TryDaily(ReminderClock.Reminder reminder, out DateTime utc)
        {
            utc = default;
            if (string.IsNullOrEmpty(reminder.Rrule)) return false;
            var parts = reminder.Rrule.Split(';').Select(p => p.Split('=')).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
            if (parts.GetValueOrDefault("FREQ") != "DAILY" || parts.ContainsKey("BYDAY")) return false;
            if (!int.TryParse(parts.GetValueOrDefault("BYHOUR"), out var hour)) return false;
            if (!int.TryParse(parts.GetValueOrDefault("BYMINUTE"), out var minute)) return false;
            if (reminder.Upcoming.Count == 0 || reminder.Upcoming[0] - DateTimeOffset.UtcNow.ToUnixTimeSeconds() > 24 * 60 * 60) return false;
            utc = new DateTime(2000, 1, 1, hour, minute, 0, DateTimeKind.Utc).AddHours(-9);
            return true;
        }
    }
}
