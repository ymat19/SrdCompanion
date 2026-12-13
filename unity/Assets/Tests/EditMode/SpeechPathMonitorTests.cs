// SpeechPathMonitor（声の経路の観測を記録にする）の振る舞い
using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;
using SrdCompanion.Chatdoll;

namespace SrdCompanion.Tests
{
    public class SpeechPathMonitorTests
    {
        const float Threshold = -50f, Min = 0.3f, Max = 20f, Frame = 1f / 60f;

        readonly List<string> _info = new();
        readonly List<string> _errors = new();
        SpeechPathMonitor _m;
        float _t;

        [SetUp]
        public void SetUp()
        {
            _info.Clear();
            _errors.Clear();
            _m = new SpeechPathMonitor(_info.Add, _errors.Add);
            _t = 0f;
        }

        // seconds 秒のあいだ、同じ観測を毎フレーム渡す
        void Run(float seconds, bool mic, int samples, float db, bool vad)
        {
            float end = _t + seconds;
            for (; _t < end; _t += Frame) _m.Tick(_t, mic, samples, db, vad, Threshold, Min, Max);
        }

        [Test]
        public void HealthyMicrophoneReportsStartAndFirstSoundWithoutErrors()
        {
            Run(12f, true, 735, -60f, false);
            Assert.That(_errors, Is.Empty);
            Assert.That(_info.Count(m => m.StartsWith("マイク開始")), Is.EqualTo(1));
            Assert.That(_info.Count(m => m.StartsWith("マイクの音が届いた")), Is.EqualTo(1));
            Assert.That(_info.Count(m => m.Contains("秒の音量")), Is.EqualTo(1));
        }

        [Test]
        public void MicrophoneThatNeverStartsIsAnErrorOnce()
        {
            Run(SpeechPathMonitor.MicStartGraceSeconds + 5f, false, 0, float.NegativeInfinity, false);
            Assert.That(_errors.Count, Is.EqualTo(1));
            Assert.That(_errors[0], Does.Contain("録音を始めていない"));
        }

        [Test]
        public void MicrophoneWithoutSamplesIsAnErrorOnce()
        {
            Run(SpeechPathMonitor.NoSamplesSeconds + 5f, true, 0, float.NegativeInfinity, false);
            Assert.That(_errors.Count, Is.EqualTo(1));
            Assert.That(_errors[0], Does.Contain("音が届かない"));
        }

        [Test]
        public void MicrophoneThatStopsIsAnError()
        {
            Run(1f, true, 735, -60f, false);
            Run(1f, false, 0, float.NegativeInfinity, false);
            Assert.That(_errors.Count, Is.EqualTo(1));
            Assert.That(_errors[0], Does.Contain("マイクが止まった"));
        }

        [Test]
        public void RecordingThatReachesTheMaximumIsAnError()
        {
            Run(1f, true, 735, -60f, false);
            Run(Max, true, 735, -45f, true); // 環境音がしきい値を超えたまま、ChatdollKit が上限で捨てる
            Run(1f, true, 735, -45f, false);
            Assert.That(_errors.Count, Is.EqualTo(1));
            Assert.That(_errors[0], Does.Contain("上限").And.Contain("-45"));
        }

        [Test]
        public void ShortRecordingWithoutTranscriptionIsInfo()
        {
            Run(1f, true, 735, -60f, false);
            Run(0.2f, true, 735, -30f, true);
            Run(1f, true, 735, -60f, false);
            Assert.That(_errors, Is.Empty);
            Assert.That(_info.Any(m => m.StartsWith("録音を文字にせずに終えた")));
        }

        [Test]
        public void RecordingThatIsTranscribedIsInfo()
        {
            Run(1f, true, 735, -60f, false);
            Run(2f, true, 735, -30f, true);
            _m.TranscriptionStarted(_t, 2f);
            Run(1f, true, 735, -60f, false);
            _m.TranscriptionFinished(_t, 5);
            Assert.That(_errors, Is.Empty);
            Assert.That(_info.Any(m => m.StartsWith("録音終了")));
            Assert.That(_info.Any(m => m.StartsWith("文字起こし完了 5 文字")));
        }

        [Test]
        public void EmptyTranscriptionIsAnError()
        {
            _m.TranscriptionStarted(0f, 1f);
            _m.TranscriptionFinished(1f, 0);
            Assert.That(_errors.Count, Is.EqualTo(1));
            Assert.That(_errors[0], Does.Contain("空"));
        }

        [Test]
        public void TranscriptionThatNeverReturnsIsAnErrorOnce()
        {
            Run(1f, true, 735, -60f, false);
            _m.TranscriptionStarted(_t, 1f);
            Run(SpeechPathMonitor.TranscriptionStallSeconds + 5f, true, 735, -60f, false);
            Assert.That(_errors.Count, Is.EqualTo(1));
            Assert.That(_errors[0], Does.Contain("返らない"));
        }

        [Test]
        public void FailedTranscriptionLeavesTheErrorToChatdollKit()
        {
            _m.TranscriptionStarted(0f, 1f);
            _m.TranscriptionEnded(1f, "失敗");
            Run(SpeechPathMonitor.TranscriptionStallSeconds + 5f, true, 735, -60f, false);
            Assert.That(_errors, Is.Empty);
        }
    
        [Test]
        public void MicrophoneChecksCanBeOff()
        {
            var errors = new List<string>();
            var m = new SpeechPathMonitor(_ => { }, errors.Add, checkMicrophone: false);
            for (float t = 0f; t < 10f; t += Frame) m.Tick(t, false, 0, float.NegativeInfinity, false, Threshold, Min, Max);
            Assert.That(errors, Is.Empty);
        }
    }
}
