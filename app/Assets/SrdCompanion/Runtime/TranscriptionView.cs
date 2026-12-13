using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;

namespace SrdCompanion
{
    // 段 2-1: 端末上の SpeechAnalyzer（Plugins/iOS/SrdSpeech.swift）で文字にした結果と、そこまでの各段の状態を
    // 画面に大きく出す。うまくいかないとき、画面の文だけでどこで止まったかが分かるようにする。
    public sealed class TranscriptionView : MonoBehaviour
    {
        const int FinalsShown = 3;
        // 画面の枠と同じ状態を、Sentry でも読めるよう、この間隔で 1 行にまとめてログに出す。
        const float SummaryInterval = 5f;

        // 同梱した日本語のフォント（Fonts/NotoSansJP-Regular.otf）。SceneBuilder が入れる。
        [SerializeField] Font font;

        delegate void NativeEvent(IntPtr kind, IntPtr text);
        static readonly ConcurrentQueue<(string kind, string text)> events = new();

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

        void Start()
        {
#if UNITY_IOS && !UNITY_EDITOR
            SrdSpeech_Start(OnNativeEvent, "ja-JP");
#else
            error = "speech recognition runs only on an iOS device (no Swift plugin in this build)";
#endif
        }

        void Update()
        {
            if (Time.realtimeSinceStartup >= nextSummaryAt)
            {
                nextSummaryAt = Time.realtimeSinceStartup + SummaryInterval;
                Debug.Log($"[SpeechAnalyzer] summary: mic {microphone}  {level}  results {resultCount}  {SinceResult()}");
            }
            while (events.TryDequeue(out var e))
            {
                if (e.kind == "partial" || e.kind == "final")
                {
                    // 認識した文字は話した内容そのものなので、ログには長さだけを出す。
                    Debug.Log($"[SpeechAnalyzer] {e.kind}: {e.text.Length} chars");
                }
                else if (e.kind != "level" && e.kind != "error")
                {
                    Debug.Log($"[SpeechAnalyzer] {e.kind}: {e.text}");
                }
                switch (e.kind)
                {
                    case "session":
                        session = e.text;
                        break;
                    case "permission":
                        permission = e.text;
                        break;
                    case "model":
                        model = e.text;
                        break;
                    case "format":
                        format = e.text;
                        break;
                    case "listening":
                        microphone = e.text;
                        break;
                    case "level":
                        var parts = e.text.Split('|');
                        level = $"level {parts[0]} dB  fed {parts[1]} s  taps {parts[2]}  inputs {parts[3]}  engine {parts[4]}";
                        break;
                    case "delay":
                        delay = e.text;
                        break;
                    case "partial":
                        partial = e.text;
                        CountResult();
                        break;
                    case "final":
                        finals.Add(e.text);
                        if (finals.Count > FinalsShown) finals.RemoveAt(0);
                        partial = "";
                        CountResult();
                        break;
                    case "error":
                        error = e.text;
                        Debug.LogError($"[SpeechAnalyzer] {e.text}");
                        break;
                }
            }
        }

        string SinceResult()
        {
            return lastResultAt.HasValue ? $"last {Time.realtimeSinceStartup - lastResultAt.Value:F0} s ago" : "none yet";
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
                $"mic permission: {permission}",
                $"speech model: {model}",
                $"mic: {microphone}  {level}",
                $"results: {resultCount}  {SinceResult()}",
            };
            if (!string.IsNullOrEmpty(delay)) lines.Add($"delay: {delay}");
            if (!string.IsNullOrEmpty(session)) lines.Add($"audio session: {session}");
            if (!string.IsNullOrEmpty(format)) lines.Add(format);
            if (error != null) lines.Add($"ERROR: {error}");
            if (finals.Count > 0 || !string.IsNullOrEmpty(partial)) lines.Add("");
            lines.AddRange(finals);
            if (!string.IsNullOrEmpty(partial)) lines.Add($"... {partial}");
            var margin = unit / 30f;
            var content = new GUIContent(string.Join("\n", lines));
            var width = Screen.width - margin * 2;
            GUI.Box(new Rect(margin, margin * 2, width, style.CalcHeight(content, width)), content, style);
        }

        // Swift はどのスレッドからでも呼ぶので、受け取ったら積むだけにし、Update で処理する。
        [AOT.MonoPInvokeCallback(typeof(NativeEvent))]
        static void OnNativeEvent(IntPtr kind, IntPtr text)
        {
            events.Enqueue((Marshal.PtrToStringUTF8(kind), Marshal.PtrToStringUTF8(text)));
        }

#if UNITY_IOS && !UNITY_EDITOR
        [DllImport("__Internal")]
        static extern void SrdSpeech_Start(NativeEvent callback, string locale);
#endif
    }
}
