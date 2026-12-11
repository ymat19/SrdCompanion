// VRM の入手先。起動時は端末に保存した前回の VRM（無ければアプリ同梱の StreamingAssets/avatar.vrm）をすぐ出し、
// バックエンドにつながったら ETag で確かめて、変わっていたときだけ取り直す。
// VRM は再配布できないので公開リポジトリには入れない。同梱は CI が非公開リポジトリから入れる。
using System;
using System.IO;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Networking;

namespace SrdCompanion
{
    public static class AvatarSource
    {
        static string CachePath => Path.Combine(Application.persistentDataPath, "avatar.vrm");
        static string EtagPath => Path.Combine(Application.persistentDataPath, "avatar.etag");
        public static string BundledPath => Path.Combine(Application.streamingAssetsPath, "avatar.vrm");

        /// <summary>端末に保存した VRM か同梱の VRM。どちらも無ければ null</summary>
        public static byte[] LoadLocal(out string from)
        {
            from = null;
            foreach (var (path, label) in new[] { (CachePath, "保存済み"), (BundledPath, "同梱") })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    from = label;
                    return File.ReadAllBytes(path);
                }
                catch (Exception e)
                {
                    Debug.LogWarning($"VRM を読めない ({path}): {e.Message}");
                }
            }
            return null;
        }

        public struct FetchResult
        {
            /// <summary>新しい VRM。変わっていなければ null</summary>
            public byte[] bytes;
            public bool notModified;
            public string error;
        }

        /// <summary>バックエンドから VRM を取る。前回と同じなら notModified（304）</summary>
        public static async Task<FetchResult> FetchAsync(Uri uri, string token)
        {
            using var req = UnityWebRequest.Get(uri);
            req.SetRequestHeader("Authorization", "Bearer " + token);
            // 端末に保存したものがあるときだけ ETag を付ける（同梱だけなら必ず取る）
            if (File.Exists(CachePath) && File.Exists(EtagPath))
            {
                try { req.SetRequestHeader("If-None-Match", File.ReadAllText(EtagPath).Trim()); }
                catch (Exception) { }
            }
            var op = req.SendWebRequest();
            while (!op.isDone) await Task.Yield();
            if (req.responseCode == 304) return new FetchResult { notModified = true };
            if (req.result != UnityWebRequest.Result.Success)
                return new FetchResult { error = $"{req.responseCode} {req.error}" };
            var bytes = req.downloadHandler.data;
            Save(bytes, req.GetResponseHeader("ETag"));
            return new FetchResult { bytes = bytes };
        }

        static void Save(byte[] bytes, string etag)
        {
            try
            {
                var tmp = CachePath + ".tmp";
                File.WriteAllBytes(tmp, bytes);
                if (File.Exists(CachePath)) File.Delete(CachePath);
                File.Move(tmp, CachePath);
                if (!string.IsNullOrEmpty(etag)) File.WriteAllText(EtagPath, etag);
                else if (File.Exists(EtagPath)) File.Delete(EtagPath);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"VRM を保存できない: {e.Message}");
            }
        }
    }
}
