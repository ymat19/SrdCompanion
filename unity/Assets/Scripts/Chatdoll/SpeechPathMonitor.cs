// 声の経路（マイク → ChatdollKit の VAD と録音 → 端末の文字起こし）の状態を、毎フレームの観測から記録にする。
// 振る舞いは変えない（止めない、やり直さない）。記録するだけ。
// - 状態の移り変わりは info（AppleSpeechListener が Debug.Log と Sentry のブレッドクラムにする）
// - ChatdollKit とネイティブのマイクが何も出さずに止まる・捨てる箇所は error（Debug.LogError。Sentry がイベントにし、直前のブレッドクラムが付く）。
//   黙って止まる箇所（vendored の ChatdollKit v0.8.16 のコードで確認したもの）:
//   - RecordingSession.ProcessSamples: 録音が MaxRecordingDuration を超えると StopRecording(invokeCallback: false) で、文字にせずに捨てる
//   - IOSNativeMicrophone.IsRecording: ネイティブのマイクが止まると false を返すだけ。MicrophoneManager は GetPosition が 0 のまま、空の音を渡し続ける
//   - SpeechListenerBase.HandleRecordingCompleteAsync: 文字起こしが返るまで次の録音を始めない（返らなければ以後の声を一切聞かない）
//   - AIAvatar.OnSpeechListenerRecognized: 空の文字列は何も出さずに捨てる
// 発話の本文は記録しない（文字数だけ）。
using System;

namespace SrdCompanion.Chatdoll
{
    public class SpeechPathMonitor
    {
        /// <summary>マイクを開いてから、録れていないとみなすまでの秒数</summary>
        public const float MicStartGraceSeconds = 5f;
        /// <summary>マイクが録っているのに音が届かないとみなすまでの秒数</summary>
        public const float NoSamplesSeconds = 3f;
        /// <summary>音量の範囲を記録する、最初の音が届いてからの秒数</summary>
        public const float LevelSurveySeconds = 10f;
        /// <summary>文字起こしが返らないとみなす秒数（止めはしない。記録するだけ）</summary>
        public const float TranscriptionStallSeconds = 30f;
        /// <summary>上限で捨てたかの判定の幅。ChatdollKit の録音の開始と、ここでの観測は最大 1 フレームずれる</summary>
        public const float MaxDurationToleranceSeconds = 1f;

        readonly Action<string> _info;
        readonly Action<string> _error;
        readonly bool _checkMicrophone;

        float _startedAt = float.NaN;
        bool _micRecording, _micEverRecorded, _micStartReported;
        float _micSince;
        bool _samplesSeen, _noSamplesReported;
        float _firstSampleAt;
        bool _surveyDone;
        float _surveyMin = float.PositiveInfinity, _surveyMax = float.NegativeInfinity;

        bool _vadRecording;
        float _vadSince;
        float _vadMinDb;
        bool _transcriptionStartedInSegment;

        bool _transcribing, _stallReported;
        float _transcribeSince;

        /// <param name="checkMicrophone">マイクが始まらない・音が届かないをエラーにするか。エディタでは false
        /// （エディタのマイクは開発機のもので、アプリの経路ではない。unity-pr の Linux のエディタには入力デバイスが無く、
        /// MicrophoneManager.StartMicrophone は録音を始めないまま返る: job 150886940712 のログ）</param>
        public SpeechPathMonitor(Action<string> info, Action<string> error, bool checkMicrophone = true)
        {
            _info = info;
            _error = error;
            _checkMicrophone = checkMicrophone;
        }

        /// <summary>毎フレームの観測。</summary>
        /// <param name="now">経過秒</param>
        /// <param name="micRecording">MicrophoneManager.IsRecording</param>
        /// <param name="samples">このフレームにマイクから届いたサンプル数（MicrophoneManager.CurrentSamples）</param>
        /// <param name="levelDb">このフレームの音量（MicrophoneManager.CurrentVolumeDb。届いていなければ -∞）</param>
        /// <param name="vadRecording">VAD が声ありとみて録音中か（SpeechListenerBase.IsRecording）</param>
        /// <param name="thresholdDb">VAD の声のしきい値（MicrophoneManager.NoiseGateThresholdDb）</param>
        /// <param name="minRecordingSeconds">今の SpeechListenerBase.MinRecordingDuration</param>
        /// <param name="maxRecordingSeconds">今の SpeechListenerBase.MaxRecordingDuration</param>
        public void Tick(float now, bool micRecording, int samples, float levelDb, bool vadRecording,
            float thresholdDb, float minRecordingSeconds, float maxRecordingSeconds)
        {
            if (float.IsNaN(_startedAt)) _startedAt = now;

            // マイク
            if (micRecording && !_micRecording)
            {
                _micSince = now;
                _micEverRecorded = true;
                _noSamplesReported = false;
                _micStartReported = true;
                _info($"マイク開始（声のしきい値 {thresholdDb:0.#} dB）");
            }
            else if (!micRecording && _micRecording)
            {
                _error("マイクが止まった（ネイティブのマイクが録音をやめた。ChatdollKit は再開しないので、以後の声は届かない）");
            }
            _micRecording = micRecording;
            if (_checkMicrophone && !_micEverRecorded && !_micStartReported && now - _startedAt >= MicStartGraceSeconds)
            {
                _micStartReported = true;
                _error($"マイクが {MicStartGraceSeconds:0} 秒たっても録音を始めていない");
            }

            // 届いた音
            if (micRecording && samples > 0)
            {
                if (!_samplesSeen)
                {
                    _samplesSeen = true;
                    _firstSampleAt = now;
                    _info($"マイクの音が届いた（{Db(levelDb)}）");
                }
                if (!_surveyDone)
                {
                    if (!float.IsNegativeInfinity(levelDb) && !float.IsNaN(levelDb))
                    {
                        _surveyMin = Math.Min(_surveyMin, levelDb);
                        _surveyMax = Math.Max(_surveyMax, levelDb);
                    }
                    if (now - _firstSampleAt >= LevelSurveySeconds)
                    {
                        _surveyDone = true;
                        _info($"最初の {LevelSurveySeconds:0} 秒の音量 {Db(_surveyMin)}〜{Db(_surveyMax)}（声のしきい値 {thresholdDb:0.#} dB）");
                    }
                }
            }
            else if (_checkMicrophone && micRecording && !_samplesSeen && !_noSamplesReported && now - _micSince >= NoSamplesSeconds)
            {
                _noSamplesReported = true;
                _error($"マイクは録音中なのに {NoSamplesSeconds:0} 秒たっても音が届かない");
            }

            // VAD（ChatdollKit の RecordingSession）
            if (vadRecording && !_vadRecording)
            {
                _vadSince = now;
                _vadMinDb = float.PositiveInfinity;
                _transcriptionStartedInSegment = false;
                _info($"声を検出、録音開始（{Db(levelDb)}、しきい値 {thresholdDb:0.#} dB）");
            }
            if (vadRecording && !float.IsNegativeInfinity(levelDb) && !float.IsNaN(levelDb)) _vadMinDb = Math.Min(_vadMinDb, levelDb);
            if (!vadRecording && _vadRecording)
            {
                float seconds = now - _vadSince;
                if (_transcriptionStartedInSegment)
                    _info($"録音終了 {seconds:0.0} 秒、文字起こしへ");
                else if (seconds >= maxRecordingSeconds - MaxDurationToleranceSeconds)
                    _error($"録音が上限 {maxRecordingSeconds:0.#} 秒を超え、ChatdollKit が文字にせずに捨てた（無音にならなかった。録音中の最小の音量 {Db(_vadMinDb)}、しきい値 {thresholdDb:0.#} dB）");
                else
                    _info($"録音を文字にせずに終えた {seconds:0.0} 秒（最短 {minRecordingSeconds:0.#} 秒より短い、または聞き取りの設定が替わった）");
            }
            _vadRecording = vadRecording;

            // 文字起こし
            if (_transcribing && !_stallReported && now - _transcribeSince >= TranscriptionStallSeconds)
            {
                _stallReported = true;
                _error($"文字起こしが {TranscriptionStallSeconds:0} 秒たっても返らない（返るまで ChatdollKit は次の録音を始めない）");
            }
        }

        public void TranscriptionStarted(float now, float audioSeconds)
        {
            _transcriptionStartedInSegment = true;
            _transcribing = true;
            _stallReported = false;
            _transcribeSince = now;
            _info($"文字起こし開始（音声 {audioSeconds:0.0} 秒）");
        }

        public void TranscriptionFinished(float now, int characters)
        {
            _transcribing = false;
            float seconds = now - _transcribeSince;
            if (characters == 0)
                _error($"文字起こしの結果が空（{seconds:0.0} 秒。ChatdollKit の AIAvatar は空の結果を何も出さずに捨てる）");
            else
                _info($"文字起こし完了 {characters} 文字（{seconds:0.0} 秒）");
        }

        /// <summary>失敗とキャンセル。失敗のエラーは ChatdollKit（SpeechListenerBase）が LogError に書くので、ここは状態だけ</summary>
        public void TranscriptionEnded(float now, string outcome)
        {
            _transcribing = false;
            _info($"文字起こし終了: {outcome}（{now - _transcribeSince:0.0} 秒）");
        }

        static string Db(float db) =>
            float.IsNegativeInfinity(db) || float.IsPositiveInfinity(db) || float.IsNaN(db) ? "無音" : $"{db:0.#} dB";
    }
}
