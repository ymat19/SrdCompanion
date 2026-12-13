// CompanionAIAvatarKitService.NoResponseError（/chat の応答なしの打ち切りを失敗として扱う）の単体テスト
using System;
using ChatdollKit.LLM;
using NUnit.Framework;
using SrdCompanion.Chatdoll;

namespace SrdCompanion.Tests
{
    public class CompanionAIAvatarKitServiceTests
    {
        [Test]
        public void TimeoutBecomesAnError()
        {
            var error = CompanionAIAvatarKitService.NoResponseError(ResponseType.Timeout, 10f);
            Assert.That(error, Is.InstanceOf<TimeoutException>());
            Assert.That(error.Message, Does.Contain("10 秒"));
        }

        [TestCase(ResponseType.None)]
        [TestCase(ResponseType.Content)]
        [TestCase(ResponseType.FunctionCalling)]
        public void OtherResultsAreNotErrors(ResponseType responseType) =>
            Assert.That(CompanionAIAvatarKitService.NoResponseError(responseType, 10f), Is.Null);

        // Error は ChatdollKit が自分で LogError して例外を投げるので、ここでは足さない（二重に数えない）
        [Test]
        public void ErrorIsLeftToChatdollKit() =>
            Assert.That(CompanionAIAvatarKitService.NoResponseError(ResponseType.Error, 10f), Is.Null);
    }
}
