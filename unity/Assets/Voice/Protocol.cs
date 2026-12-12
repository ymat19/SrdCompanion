// バックエンドとの WebSocket メッセージ（v: 1）。backend/src/protocol.ts と揃える。
using System;
using UnityEngine;

namespace SrdCompanion
{
    public static class Protocol
    {
        public const int Version = 1;
        public const int AudioSampleRate = 48000;
        public const int AudioHeaderBytes = 4;
    }

    [Serializable]
    public class Cue
    {
        public float atMs;
        public string kind;
        public string name;
        public float durationMs;
        public float intensity;
        /// <summary>emotion / sound: VRM の表情プリセット名（無ければ空）</summary>
        public string expression;
        /// <summary>gesture: .vrma のクリップ名（クリップなしの身振りは空）</summary>
        public string clip;
        /// <summary>tone: 姿勢の名前（無ければ空）</summary>
        public string pose;
    }

    [Serializable]
    public class TransportInfo
    {
        public string kind; // native | livekit
        public string url;
        public string token;
    }

    /// <summary>受け取った JSON の全項目。type で使う項目が変わる。</summary>
    [Serializable]
    public class ServerMessage
    {
        public int v;
        public string type;
        // ready
        public int vocabularyVersion;
        // session
        public TransportInfo transport;
        // reply_start / cues / reply_end
        public int replyId;
        public Cue[] cues;
        public bool final;
        public bool interrupted;
        // transcript
        public string role;
        public string text;
        // session_end / error
        public string reason;
        public string code;
        public string message;

        public static ServerMessage Parse(string json) => JsonUtility.FromJson<ServerMessage>(json);
    }

    /// <summary>アバターが着替えられる服（hello で送る。id は Cue の outfit の name）</summary>
    [Serializable] public class OutfitInfo { public string id; public string label; }

    [Serializable] class HelloMessage { public int v = 1; public string type = "hello"; public string token; public string endUserId; public string appVersion; public OutfitInfo[] outfits; }
    [Serializable] class SimpleMessage { public int v = 1; public string type; }
    [Serializable] class UserTextMessage { public int v = 1; public string type = "user_text"; public string utteranceId; public string text; public bool final; }
    [Serializable] class PlayedMessage { public int v = 1; public string type = "played"; public int replyId; public float ms; public bool interrupted; }

    public static class ClientMessages
    {
        public static string Hello(string token, string endUserId, OutfitInfo[] outfits) =>
            JsonUtility.ToJson(new HelloMessage { token = token, endUserId = endUserId, appVersion = Application.version, outfits = outfits ?? Array.Empty<OutfitInfo>() });
        public static string Start() => JsonUtility.ToJson(new SimpleMessage { type = "start" });
        public static string Stop() => JsonUtility.ToJson(new SimpleMessage { type = "stop" });
        public static string UserSpeechStart() => JsonUtility.ToJson(new SimpleMessage { type = "user_speech_start" });
        public static string UserText(string utteranceId, string text, bool final) =>
            JsonUtility.ToJson(new UserTextMessage { utteranceId = utteranceId, text = text, final = final });
        public static string Played(int replyId, float ms, bool interrupted) =>
            JsonUtility.ToJson(new PlayedMessage { replyId = replyId, ms = ms, interrupted = interrupted });
    }
}
