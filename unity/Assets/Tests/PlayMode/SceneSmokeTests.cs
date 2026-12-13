// PlayMode のスモークテスト（PR の unity-pr で、書き出しの後に走る）。Build Settings にあるすべてのシーンを読み込み、数秒回す。
// 判定は Unity Test Framework の既定のまま: テスト中にログに出たエラーと例外は、すべてテストを落とす
// （https://docs.unity.com/en-us/engine/6000.7/manual/programming-environment/test-framework-introduction/overview/general-introduction/asserting-logs ）。
// 特定の不具合は狙わない。シーンの一覧はコードに書かず Build Settings から取る（BuildIOS.Configure が設定する）。
// エディタの PlayMode なので、iOS のネイティブ部分（Sony のプラグイン、SwiftUI、音声認識）は動かない。そこは e2e が受け持つ。
using System.Collections;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;

namespace SrdCompanion.Tests
{
    public class SceneSmokeTests
    {
        const float RunSeconds = 5f;

        // Unity Test Framework は PlayMode の実行中、自分の起動用シーン（Assets/InitTestScene<GUID>.unity）を Build Settings に足す
        // （unity-pr の実行で観測）。これはアプリのシーンではないので数えない
        const string TestRunnerInitScenePrefix = "InitTestScene";

        static IEnumerable<string> BuildScenes()
        {
            for (int i = 0; i < SceneManager.sceneCountInBuildSettings; i++)
            {
                var path = SceneUtility.GetScenePathByBuildIndex(i);
                if (!System.IO.Path.GetFileName(path).StartsWith(TestRunnerInitScenePrefix)) yield return path;
            }
        }

        [Test]
        public void BuildSettingsHaveScenes() =>
            Assert.That(BuildScenes(), Is.Not.Empty, "Build Settings にシーンが無い（BuildIOS.Configure を先に走らせる）");

        [UnityTest]
        public IEnumerator SceneStartsWithoutErrors([ValueSource(nameof(BuildScenes))] string scenePath)
        {
            yield return SceneManager.LoadSceneAsync(scenePath, LoadSceneMode.Single);
            float end = Time.realtimeSinceStartup + RunSeconds;
            while (Time.realtimeSinceStartup < end) yield return null;
            Assert.That(SceneManager.GetActiveScene().path, Is.EqualTo(scenePath));
        }
    }
}
