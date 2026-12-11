// 口パク: 再生中の音量で口の開きを、TTS の PCM の解析（VowelAnalyzer）で口の形（あいうえお）を決める。
// 音量は Swift 側が実際に鳴らしている音から取るので時間がずれない。口の形は声の開始からの経過時間で PCM の解析結果を引く。
using System;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion
{
    public class LipSync : MonoBehaviour
    {
        [Tooltip("音量（0〜1）を口の開きにする倍率")] public float gain = 1.6f;
        [Tooltip("これ以下の音量は口を閉じる")] public float noiseFloor = 0.03f;
        [Tooltip("口の開きの上限")] [Range(0, 1)] public float maxOpen = 0.9f;
        [Tooltip("開くときの速さ（秒）")] public float openTime = 0.05f;
        [Tooltip("閉じるときの速さ（秒）")] public float closeTime = 0.09f;
        [Tooltip("音の出力遅延（ms）。解析結果を引く時刻をこれだけ遅らせる")] public float outputLatencyMs = 20f;

        static readonly ExpressionKey[] Visemes = { ExpressionKey.Aa, ExpressionKey.Ih, ExpressionKey.Ou, ExpressionKey.Ee, ExpressionKey.Oh };

        Vrm10Instance _vrm;
        CueScheduler _scheduler;
        Func<float> _level;
        readonly VowelAnalyzer _analyzer = new VowelAnalyzer();
        readonly float[] _current = new float[VowelAnalyzer.VowelCount];
        readonly float[] _target = new float[VowelAnalyzer.VowelCount];
        int _audioReply = -1;

        /// <summary>今の口の開き（0〜1）。身振りなどが参照できるように出す</summary>
        public float Openness { get; private set; }

        /// <param name="level">再生中の音量（0〜1）。null なら PCM の解析結果の音量を使う</param>
        public void Bind(Vrm10Instance vrm, CueScheduler scheduler, Func<float> level)
        {
            _vrm = vrm;
            _scheduler = scheduler;
            _level = level;
        }

        /// <summary>鳴らす TTS 音声（48 kHz モノラル 16bit）を、鳴らすのと同じ順に渡す</summary>
        public void AddAudio(int replyId, byte[] pcm)
        {
            if (replyId != _audioReply)
            {
                _analyzer.Clear();
                _audioReply = replyId;
            }
            _analyzer.AddPcm16(pcm);
        }

        void Update()
        {
            if (_vrm == null || _vrm.Runtime == null) return;
            Array.Clear(_target, 0, _target.Length);

            bool speaking = _scheduler == null || _scheduler.Speaking;
            if (speaking)
            {
                float level = _level != null ? _level() : 0f;
                var frame = default(VowelAnalyzer.Frame);
                bool haveFrame = _scheduler != null && _scheduler.ReplyId == _audioReply
                    && _analyzer.TryGetFrameAt(_scheduler.ElapsedMs - outputLatencyMs, out frame);
                // 端末の音量が取れない環境（エディタなど）では解析した音量で動かす
                if (_level == null || (level <= 0f && haveFrame)) level = frame.rms * 4f;

                float open = Mathf.Clamp01((level - noiseFloor) * gain) * maxOpen;
                if (open > 0f)
                {
                    if (haveFrame && frame.a + frame.i + frame.u + frame.e + frame.o > 0f)
                    {
                        _target[0] = frame.a * open;
                        _target[1] = frame.i * open;
                        _target[2] = frame.u * open;
                        _target[3] = frame.e * open;
                        _target[4] = frame.o * open;
                    }
                    else
                    {
                        _target[0] = open; // 形が分からなければ「あ」
                    }
                }
            }

            var expr = _vrm.Runtime.Expression;
            float dt = Time.deltaTime, sum = 0;
            for (int v = 0; v < Visemes.Length; v++)
            {
                float tau = _target[v] > _current[v] ? openTime : closeTime;
                _current[v] = Mathf.Lerp(_current[v], _target[v], 1f - Mathf.Exp(-dt / Mathf.Max(0.005f, tau)));
                if (_current[v] < 0.002f) _current[v] = 0f;
                expr.SetWeight(Visemes[v], _current[v]);
                sum += _current[v];
            }
            Openness = Mathf.Clamp01(sum);
        }
    }
}
