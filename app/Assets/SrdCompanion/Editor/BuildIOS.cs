using System;
using System.IO;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEngine;

namespace SrdCompanion.Editor
{
    // CI から -executeMethod SrdCompanion.Editor.BuildIOS.Build で呼ぶ。
    public static class BuildIOS
    {
        public static void Build()
        {
            var buildNumber = Require("BUILD_NUMBER");
            var avatar = Require("AVATAR_NAME");
            var commit = Environment.GetEnvironmentVariable("GITHUB_SHA") ?? "local";

            ProjectConfig.Apply(buildNumber, Require("BUNDLE_ID"), Require("TEAM_ID"));

            // CI が素材リポジトリから写した VRM。
            var vrmPath = $"Assets/StreamingAssets/Avatars/{avatar}.vrm";
            if (!File.Exists(vrmPath))
            {
                throw new InvalidOperationException($"{vrmPath} がない");
            }
            var profilePath = $"Assets/SrdCompanion/Avatars/{avatar}.json";
            var profile = AssetDatabase.LoadAssetAtPath<TextAsset>(profilePath)
                ?? throw new InvalidOperationException($"アバターの設定 {profilePath} がない");

            SentryConfig.Apply(RequireSentryDsn(), $"srdcompanion@{PlayerSettings.bundleVersion}+{buildNumber}", "testflight");

            var controller = AnimatorBuilder.Build(AvatarProfile.Parse(profile.text), avatar);
            var label = $"{PlayerSettings.productName}  Version {PlayerSettings.bundleVersion} ({buildNumber}) {avatar}  {(commit.Length > 7 ? commit.Substring(0, 7) : commit)}";
            var scene = SceneBuilder.Build(new SceneBuilder.Settings
            {
                AvatarName = avatar,
                Profile = profile,
                Controller = controller,
                BuildInfo = label,
                BackendUrl = RequireBackendUrl(),
                AppToken = Require("APP_TOKEN"),
            });
            AssetDatabase.SaveAssets();

            var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
            {
                scenes = new[] { scene },
                locationPathName = Require("XCODE_PROJECT_DIR"),
                target = BuildTarget.iOS,
                options = BuildOptions.None,
            });
            Debug.Log($"[BuildIOS] result={report.summary.result} size={report.summary.totalSize} errors={report.summary.totalErrors}");
            if (report.summary.result != BuildResult.Succeeded)
            {
                throw new InvalidOperationException($"エクスポートが {report.summary.result} で終わった");
            }
        }

        // DSN はシークレットではないが 1Password から渡されるので、例外の文にもログにも値を出さない。
        static string RequireSentryDsn()
        {
            var value = Require("SENTRY_DSN_APP");
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || string.IsNullOrEmpty(uri.UserInfo) || uri.AbsolutePath.Trim('/').Length == 0)
            {
                throw new InvalidOperationException("環境変数 SENTRY_DSN_APP が Sentry の DSN の形（https://<鍵>@<ホスト>/<プロジェクト>）でない");
            }
            return value;
        }

        // 値はシークレットではないが、自宅のホスト名を公開リポジトリのログに残さないため、例外の文にもログにも出さない。
        static string RequireBackendUrl()
        {
            var value = Require("BACKEND_URL").TrimEnd('/');
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != "http" && uri.Scheme != "https"))
            {
                throw new InvalidOperationException("環境変数 BACKEND_URL が http または https の URL でない");
            }
            return value;
        }

        static string Require(string name)
        {
            var value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(value) ? throw new InvalidOperationException($"環境変数 {name} が空") : value;
        }
    }
}
