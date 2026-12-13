// WaffleSpanTags（Aniwaffle の囲みタグを、ChatdollKit が切った文ごとに閉じる）の振る舞い
using NUnit.Framework;
using SrdCompanion.Chatdoll;

namespace SrdCompanion.Tests
{
    public class WaffleSpanTagsTests
    {
        [Test]
        public void BalancedSentenceIsUnchanged()
        {
            var tags = new WaffleSpanTags();
            Assert.That(tags.Balance("<happy>こんにちは。</happy>"), Is.EqualTo("<happy>こんにちは。</happy>"));
        }

        [Test]
        public void SpanAcrossSentencesIsClosedAndReopened()
        {
            var tags = new WaffleSpanTags();
            Assert.That(tags.Balance("<happy>やった。"), Is.EqualTo("<happy>やった。</happy>"));
            Assert.That(tags.Balance("うれしい。</happy>"), Is.EqualTo("<happy>うれしい。</happy>"));
            Assert.That(tags.Balance("次の文。"), Is.EqualTo("次の文。"));
        }

        [Test]
        public void UnmatchedCloseTagIsDropped()
        {
            var tags = new WaffleSpanTags();
            Assert.That(tags.Balance("こんにちは。</sad>"), Is.EqualTo("こんにちは。"));
        }

        [Test]
        public void InnerSpanIsClosedBeforeOuter()
        {
            var tags = new WaffleSpanTags();
            Assert.That(tags.Balance("<happy>a<whisper>b</happy>"), Is.EqualTo("<happy>a<whisper>b</whisper></happy>"));
        }

        [Test]
        public void ResetDropsCarriedSpans()
        {
            var tags = new WaffleSpanTags();
            tags.Balance("<happy>やった。");
            tags.Reset();
            Assert.That(tags.Balance("次の返事。"), Is.EqualTo("次の返事。"));
        }

        [Test]
        public void EmptySpanIsRemoved()
        {
            var tags = new WaffleSpanTags();
            tags.Balance("<happy>やった。");
            Assert.That(tags.Balance("</happy>"), Is.EqualTo(""));
        }
    }
}
