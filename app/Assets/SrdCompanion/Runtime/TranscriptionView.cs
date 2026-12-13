using System.Collections.Generic;
using UnityEngine;

namespace SrdCompanion
{
    // 端末上の SpeechAnalyzer で文字にした結果と、そこまでの各段の状態を画面に大きく出す。うまくいかないとき、
    // 画面の文だけでどこで止まったかが分かるようにする。出来事は SpeechAnalyzerListener から受け取る。
    public sealed class TranscriptionView : MonoBehaviour
    {
        const int FinalsShown = 3;
        // 画面の枠と同じ状態を、Sentry でも読めるよう、この間隔で 1 行にまとめてログに出す。
        const float SummaryInterval = 5f;

        // 同梱した日本語のフォント（Fonts/NotoSansJP-Regular.otf）。SceneBuilder が入れる。
        [SerializeField] Font font;
        [SerializeField] SpeechAnalyzerListener listener;

        string permission = "-";
        string model = "-";
        string microphone = "-";
        string format = "";
        string session = "";
        string error;
        string level = "";
        string delay = "";
        string partial = "";
        readonly List<string> finals = new();
        int resultCount;
        float? lastResultAt;
        float nextSummaryAt;
        GUIStyle style;

        void OnEnable()
        {
            listener.NativeEventReceived += Receive;
        }

        void OnDisable()
        {
            listener.NativeEventReceived -= Receive;
        }

        void Update()
        {
            if (Time.realtimeSinceStartup >= nextSummaryAt)
            {
                nextSummaryAt = Time.realtimeSinceStartup + SummaryInterval;
                Debug.Log($"[SpeechAnalyzer] summary: マイク {microphone}  {level}  結果 {resultCount} 件  {SinceResult()}");
            }
        }

        void Receive(string kind, string text)
        {
            switch (kind)
            {
                case "session":
                    session = text;
                    break;
                case "permission":
                    permission = text;
                    break;
                case "model":
                    model = text;
                    break;
                case "format":
                    format = text;
                    break;
                case "listening":
                    microphone = text;
                    break;
                case "level":
                    // "音量 dB|渡した秒数|タップの回数|AnalyzerInput の回数|エンジンの状態"（SrdSpeech.swift）。
                    var parts = text.Split('|');
                    level = parts.Length == 5
                        ? $"音量 {parts[0]} dB  渡した音声 {parts[1]} 秒  タップ {parts[2]} 回  入力 {parts[3]} 回  エンジン {parts[4]}"
                        : $"level の形が違う: {text}";
                    break;
                case "delay":
                    delay = text;
                    break;
                case "partial":
                    partial = text;
                    CountResult();
                    break;
                case "final":
                    finals.Add(text);
                    if (finals.Count > FinalsShown) finals.RemoveAt(0);
                    partial = "";
                    CountResult();
                    break;
                case "error":
                    error = text;
                    break;
            }
        }

        string SinceResult()
        {
            return lastResultAt.HasValue ? $"最後の結果は {Time.realtimeSinceStartup - lastResultAt.Value:F0} 秒前" : "まだ結果なし";
        }

        void CountResult()
        {
            resultCount++;
            lastResultAt = Time.realtimeSinceStartup;
        }

        void OnGUI()
        {
            var unit = Mathf.Min(Screen.width, Screen.height);
            var fontSize = Mathf.Max(24, unit / 26);
            style ??= new GUIStyle(GUI.skin.box)
            {
                // 組み込みのフォントには日本語の字形がない。OS のフォントを名前で引く形は、iOS では引けずに
                // 文字が出ず（ビルド 317）、引き直しの警告を毎フレーム出したので、同梱したフォントを使う。
                font = font,
                alignment = TextAnchor.UpperLeft,
                fontSize = fontSize,
                wordWrap = true,
                normal = { textColor = Color.white },
            };
            var lines = new List<string>
            {
                $"マイクの許可: {permission}",
                $"認識モデル: {model}",
                $"マイク: {microphone}  {level}",
                $"結果: {resultCount} 件  {SinceResult()}",
            };
            if (!string.IsNullOrEmpty(delay)) lines.Add($"遅れ: {delay}");
            if (!string.IsNullOrEmpty(session)) lines.Add($"音声のセッション: {session}");
            if (!string.IsNullOrEmpty(format)) lines.Add(format);
            if (error != null) lines.Add($"エラー: {error}");
            if (finals.Count > 0 || !string.IsNullOrEmpty(partial)) lines.Add("");
            lines.AddRange(finals);
            if (!string.IsNullOrEmpty(partial)) lines.Add($"… {partial}");
            var margin = unit / 30f;
            var content = new GUIContent(string.Join("\n", lines));
            var width = Screen.width - margin * 2;
            GUI.Box(new Rect(margin, margin * 2, width, style.CalcHeight(content, width)), content, style);
        }
    }
}
