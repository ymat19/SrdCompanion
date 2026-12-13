// SpokenReply（返事のうち読み上げ終えた文。遮ったときにバックエンドの /interrupted に渡す）の振る舞い
using ChatdollKit.Model;
using NUnit.Framework;
using SrdCompanion.Chatdoll;

namespace SrdCompanion.Tests
{
    public class SpokenReplyTests
    {
        static Voice V(string text) => new Voice(text, 0f, 0f, null, true, string.Empty);

        [Test]
        public void NothingSpokenBeforePlayback()
        {
            var reply = new SpokenReply();
            var a = V("こんにちは。");
            reply.AddSentence("こんにちは。", new[] { a });
            reply.OnSayStart(a);
            reply.Observe(false); // 合成を待っている
            Assert.That(reply.Text(), Is.EqualTo(""));
        }

        [Test]
        public void SentenceCountsAfterItsVoiceHasPlayed()
        {
            var reply = new SpokenReply();
            var a = V("こんにちは。");
            var b = V("元気？");
            reply.AddSentence("[face:Joy]こんにちは。", new[] { a });
            reply.AddSentence("元気？", new[] { b });
            reply.OnSayStart(a);
            reply.Observe(true);
            reply.Observe(false);
            reply.OnSayStart(b);
            reply.Observe(true); // 2文目は鳴っている途中
            Assert.That(reply.Text(), Is.EqualTo("[face:Joy]こんにちは。"));
        }

        [Test]
        public void SentenceNeedsAllItsVoices()
        {
            var reply = new SpokenReply();
            var a1 = V("前半、");
            var a2 = V("後半。");
            reply.AddSentence("前半、[face:Joy]後半。", new[] { a1, a2 });
            reply.OnSayStart(a1);
            reply.Observe(true);
            reply.Observe(false);
            Assert.That(reply.Text(), Is.EqualTo(""));
            reply.OnSayStart(a2);
            reply.Observe(true);
            reply.Observe(false);
            Assert.That(reply.Text(), Is.EqualTo("前半、[face:Joy]後半。"));
        }

        [Test]
        public void EmptyVoicesAreNotWaitedFor()
        {
            var reply = new SpokenReply();
            reply.AddSentence("[face:Joy]", new[] { V("") });
            Assert.That(reply.Text(), Is.EqualTo("[face:Joy]"));
        }

        [Test]
        public void ResetForgetsThePreviousReply()
        {
            var reply = new SpokenReply();
            var a = V("こんにちは。");
            reply.AddSentence("こんにちは。", new[] { a });
            reply.OnSayStart(a);
            reply.Observe(true);
            reply.Observe(false);
            reply.Reset();
            Assert.That(reply.Text(), Is.EqualTo(""));
        }
    }
}
