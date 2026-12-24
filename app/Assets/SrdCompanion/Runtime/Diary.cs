using System;
using System.Collections.Generic;
using System.Threading;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine.Networking;

namespace SrdCompanion
{
    // キャラの日記。会話をした日の翌日に、バックエンドが 1 日 1 件を書く。端末には保存しない。
    public static class Diary
    {
        const int TimeoutSeconds = 10;

        public sealed class Entry
        {
            [JsonProperty("date")] public DateTime Date;
            [JsonProperty("title")] public string Title;
            [JsonProperty("body")] public string Body;
        }

        // 新しい順に返す。
        public static async UniTask<List<Entry>> FetchAsync(string baseUrl, string apiKey, CancellationToken token)
        {
            using var request = UnityWebRequest.Get(baseUrl.TrimEnd('/') + "/diary");
            request.SetRequestHeader("Authorization", $"Bearer {apiKey}");
            request.timeout = TimeoutSeconds;
            await request.SendWebRequest().WithCancellation(token);
            return JsonConvert.DeserializeObject<List<Entry>>(request.downloadHandler.text) ?? new List<Entry>();
        }
    }
}
