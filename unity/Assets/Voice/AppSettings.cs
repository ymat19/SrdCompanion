// 接続先と共有トークン。CI がビルドに入れた値（Resources/SrdcDefaults.json、リポジトリには入れない）だけを使う。
// 利用者は何も設定しない。URL は候補を順に試し、つながった先を覚える。
using System;
using UnityEngine;

namespace SrdCompanion
{
    public static class AppSettings
    {
        const string KeyUser = "endUserId";
        const string KeyLastGood = "lastGoodUrl";

        [Serializable]
        class Defaults
        {
            public string[] backendUrls;
            public string sharedToken;
        }

        static Defaults _defaults;
        static Defaults BuiltIn
        {
            get
            {
                if (_defaults != null) return _defaults;
                var asset = Resources.Load<TextAsset>("SrdcDefaults");
                _defaults = asset != null ? JsonUtility.FromJson<Defaults>(asset.text) : new Defaults();
                _defaults.backendUrls ??= new string[0];
                return _defaults;
            }
        }

        static int _candidate;

        /// <summary>例: http://192.168.1.10:8080</summary>
        public static string BackendUrl
        {
            get
            {
#if SRDC_E2E
                // シミュレータでの e2e テスト専用ビルドだけ: 接続先を環境変数で差し替える（トークンは焼き込んだ既定値のまま）
                var e2e = Environment.GetEnvironmentVariable("SRDC_E2E_BACKEND_URL");
                if (!string.IsNullOrEmpty(e2e)) return e2e.Trim().TrimEnd('/');
#endif
                var c = Candidates;
                return c.Length == 0 ? "" : c[_candidate % c.Length];
            }
        }

        /// <summary>既定の候補（前回つながった先を先頭に）</summary>
        static string[] Candidates
        {
            get
            {
                var list = new System.Collections.Generic.List<string>();
                var last = PlayerPrefs.GetString(KeyLastGood, "");
                if (!string.IsNullOrEmpty(last)) list.Add(last);
                foreach (var u in BuiltIn.backendUrls)
                {
                    var t = u?.Trim().TrimEnd('/');
                    if (!string.IsNullOrEmpty(t) && !list.Contains(t)) list.Add(t);
                }
                return list.ToArray();
            }
        }

        /// <summary>つながらなかったので次の候補へ</summary>
        public static void NextCandidate() => _candidate++;

        /// <summary>つながった先を覚える</summary>
        public static void MarkConnected()
        {
            PlayerPrefs.SetString(KeyLastGood, BackendUrl);
            PlayerPrefs.Save();
            _candidate = 0;
        }

        public static string SharedToken => BuiltIn.sharedToken ?? "";

        /// <summary>利用者ごとに固定の UUID（初回に作る）</summary>
        public static string EndUserId
        {
            get
            {
                var id = PlayerPrefs.GetString(KeyUser, "");
                if (string.IsNullOrEmpty(id))
                {
                    id = Guid.NewGuid().ToString();
                    PlayerPrefs.SetString(KeyUser, id);
                    PlayerPrefs.Save();
                }
                return id;
            }
        }

        public static bool IsConfigured => !string.IsNullOrEmpty(BackendUrl) && !string.IsNullOrEmpty(SharedToken);

        public static Uri WebSocketUri => new Uri(BackendUrl.Replace("https://", "wss://").Replace("http://", "ws://") + "/ws");
        public static Uri HttpUri(string path) => new Uri(BackendUrl + path);
    }
}
