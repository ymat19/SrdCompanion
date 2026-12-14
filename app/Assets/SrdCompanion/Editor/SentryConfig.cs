using System;
using System.IO;
using Sentry.Unity;
using UnityEditor;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // Sentry の Unity SDK の設定。普段はエディタの Tools > Sentry の画面で作る資産を、画面を使わずにここで作る。
    // 資産は Resources に置かれ、Sentry が起動時（シーンを読む前）に読んで初期化する。
    // sentry-cli の設定の資産（SentryCliOptions）は作らない。作ると、シンボルを送るビルドフェーズと、認証トークンを
    // 平文で書いた sentry.properties が Xcode プロジェクトに足される。私たちは dSYM を作らず、シンボルも送らない。
    public static class SentryConfig
    {
        public static void Apply(string dsn, string release, string environment)
        {
            var path = ScriptableSentryUnityOptions.GetConfigPath();
            AssetDatabase.DeleteAsset(path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);

            var options = ScriptableObject.CreateInstance<ScriptableSentryUnityOptions>();
            options.Dsn = dsn;
            options.ReleaseOverride = release;
            options.EnvironmentOverride = environment;
            // 例外と Debug.LogError はイベントで、Debug.Log と警告は構造化ログで送る。Debug.Log は既定では送らない。
            options.EnableStructuredLogging = true;
            options.StructuredLogOnDebugLog = true;
            // シンボルを送らないので、IL2CPP の行番号の対応は使えない。
            options.Il2CppLineNumberSupportEnabled = false;
            // 通信の失敗には URL（自宅のバックエンドのホスト名）が乗るので送らない。
            options.CaptureFailedRequests = false;
            // 同じエラーを毎フレーム出すような不具合があっても、Sentry の無料の枠を使い切らないよう、同じエラーの
            // イベントは間を置いて送る。構造化ログはこの設定では抑えられない。
            options.EnableErrorEventThrottling = true;
            // 送る前のフィルタ（SentryFilter）。設定の資産と同じ Resources の下に置き、設定から参照させる。
            var filterPath = Path.Combine(Path.GetDirectoryName(path)!, "SentryFilter.asset");
            AssetDatabase.DeleteAsset(filterPath);
            var filter = ScriptableObject.CreateInstance<SentryFilter>();
            AssetDatabase.CreateAsset(filter, filterPath);
            options.OptionsConfiguration = filter;
            AssetDatabase.CreateAsset(options, path);
            AssetDatabase.SaveAssets();
            // DSN の鍵は出さず、どのプロジェクトに送るかだけを出す。
            Debug.Log($"[SentryConfig] {path} を作った（project={new Uri(dsn).AbsolutePath.Trim('/')} release={release} environment={environment}）");
        }
    }
}
