// 画面の表示（CompanionHud）が端末で本当に出ているかを Bugsink で確かめるための記録。
// 本文は送らない。送るのは出来事の種類、文字数、吹き出しの配置（見えているか・大きさ・画面内か）、パネルの出力先と表示モードだけ。
// ブレッドクラムはイベントが送られたときにしか届かないので、最初の吹き出しを出した直後に一度だけ info のイベントを送る。
using System.Collections.Generic;
using Sentry;
using UnityEngine;
// Unity では Sentry.Unity.SentrySdk を使う（Sentry.SentrySdk は SDK の内部用で見えない）
using SentrySdk = Sentry.Unity.SentrySdk;

namespace SrdCompanion
{
    public static class HudDiagnostics
    {
        static readonly HashSet<string> Reported = new HashSet<string>();
        static bool _eventSent;

        /// <summary>HUD が発話・返事を受け取った（kind: user_interim / user_final / reply_partial / reply_final）</summary>
        public static void Transcript(string kind, int chars)
        {
            if (!SentrySdk.IsEnabled) return;
            SentrySdk.AddBreadcrumb($"hud {kind}", "hud", data: new Dictionary<string, string> { ["chars"] = chars.ToString() });
        }

        /// <summary>吹き出しを出したときの配置。吹き出しごとに最初の 1 回だけ記録し、最初の 1 件で info イベントを送る</summary>
        public static void BubbleLayout(string bubble, bool visible, Rect rect, bool onScreen, Vector2 panelSize, int targetDisplay, string displayMode)
        {
            if (!SentrySdk.IsEnabled || !Reported.Add(bubble)) return;
            var data = new Dictionary<string, string>
            {
                ["bubble"] = bubble,
                ["visible"] = visible.ToString(),
                ["rect"] = $"{rect.x:0},{rect.y:0} {rect.width:0}x{rect.height:0}",
                ["on_screen"] = onScreen.ToString(),
                ["panel"] = $"{panelSize.x:0}x{panelSize.y:0}",
                ["target_display"] = targetDisplay.ToString(),
                ["display_mode"] = displayMode,
                ["displays"] = Display.displays.Length.ToString(),
            };
            SentrySdk.AddBreadcrumb($"hud layout {bubble}", "hud", data: data);
            if (_eventSent) return;
            _eventSent = true;
            SentrySdk.CaptureMessage("hud_layout", scope =>
            {
                scope.SetTag("kind", "hud_layout");
                foreach (var kv in data) scope.SetTag($"hud_{kv.Key}", kv.Value);
                scope.SetFingerprint(new[] { "hud_layout", visible && onScreen ? "ok" : "hidden" });
            }, SentryLevel.Info);
        }
    }
}
