// 接続先と共有トークン。ビルドには入れず、端末の PlayerPrefs に保存する。
using System;
using UnityEngine;

namespace SrdCompanion
{
    public static class AppSettings
    {
        const string KeyUrl = "backendUrl";
        const string KeyToken = "sharedToken";
        const string KeyUser = "endUserId";

        /// <summary>例: http://192.168.1.10:8080</summary>
        public static string BackendUrl
        {
            get => PlayerPrefs.GetString(KeyUrl, "");
            set { PlayerPrefs.SetString(KeyUrl, value.Trim().TrimEnd('/')); PlayerPrefs.Save(); }
        }

        public static string SharedToken
        {
            get => PlayerPrefs.GetString(KeyToken, "");
            set { PlayerPrefs.SetString(KeyToken, value.Trim()); PlayerPrefs.Save(); }
        }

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
