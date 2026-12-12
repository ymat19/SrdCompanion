// シミュレータでの e2e テスト専用ビルド（スクリプト定義 SRDC_E2E、BuildIOS.BuildSimulator）だけに入る。配布するビルドには入らない。
// アプリの状態とエラー・切断の回数を Documents/e2e.json に 0.5 秒ごとに書き、セッションが始まったら文字で話しかける（シミュレータに声は入れられないため）。
// CI（ci/e2e/run-simulator.sh）がこれを読んで合否を決める。
#if SRDC_E2E
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace SrdCompanion
{
    public class E2eProbe : MonoBehaviour
    {
        [Serializable]
        class Report
        {
            public float t;
            public bool avatar;
            public string avatarName;
            public bool connected;
            public string state;
            public string status;
            public List<string> statuses = new List<string>();
            public int voiceErrors;
            public int serverErrors;
            public int disconnects;
            public List<string> problems = new List<string>();
            public int sent;
            public int replies;
            public int speechStarts;
            public int audioBytes;
            public float maxOpenness;
            // 画面の表示（CompanionHud）。一度でも見えたか
            public bool hud;
            public bool hudUserBubble;
            public bool hudThinking;
            public bool hudReplyBubble;
            public List<string> micStates = new List<string>();
            // 吹き出しに文字が入っていた最後の時点の配置（文字は含まない）。見えない原因の切り分け用
            public string hudUserDetail;
            public string hudReplyDetail;
        }

        const string Greeting = "こんにちは";
        CompanionHud _hud;

        CompanionApp _app;
        readonly Report _r = new Report();
        string _path;
        float _sentAt = -1, _next;

        void Start()
        {
            _app = GetComponent<CompanionApp>();
            _hud = GetComponent<CompanionHud>();
            _path = Path.Combine(Application.persistentDataPath, "e2e.json");
            var v = _app.voice;
            v.AudioReceived += (id, pcm) => _r.audioBytes += pcm.Length;
            v.ReplyEnded += (id, interrupted) => _r.replies++;
            v.SpeechStarted += id => _r.speechStarts++;
            v.VoiceError += msg => { _r.voiceErrors++; Note($"voice: {msg}"); };
            v.ServerError += (code, msg) => { _r.serverErrors++; Note($"server {code}: {msg}"); };
            v.Disconnected += reason => { _r.disconnects++; Note($"disconnected: {reason}"); };
        }

        void Note(string s)
        {
            if (_r.problems.Count < 20) _r.problems.Add(s);
        }

        void Update()
        {
            var v = _app.voice;
            float now = Time.realtimeSinceStartup;
            var lip = _app.rig != null ? _app.rig.LipSync : null;
            if (lip != null) _r.maxOpenness = Mathf.Max(_r.maxOpenness, lip.Openness);

            // セッションが始まったら話しかける。返事が無ければ 20 秒ごとに送り直す
            if (_app.Avatar != null && v.InSession && _r.replies == 0
                && (_sentAt < 0 || now - _sentAt > 20f))
            {
                v.SendText(Greeting);
                _sentAt = now;
                _r.sent++;
            }

            if (_hud != null)
            {
                _r.hud = true;
                _r.hudUserBubble |= _hud.UserBubbleShown && _hud.UserBubbleText == Greeting;
                _r.hudThinking |= _hud.ThinkingShown;
                _r.hudReplyBubble |= _hud.ReplyBubbleShown;
                if (!string.IsNullOrEmpty(_hud.UserBubbleText)) _r.hudUserDetail = _hud.LayoutDetail(false);
                if (_hud.ReplyBubbleShown || _hud.ThinkingShown || !string.IsNullOrEmpty(_hud.ReplyText)) _r.hudReplyDetail = _hud.LayoutDetail(true);
                if (_hud.MicState.Length > 0 && !_r.micStates.Contains(_hud.MicState)) _r.micStates.Add(_hud.MicState);
            }

            var status = _app.StatusText ?? "";
            if (status.Length > 0 && !_r.statuses.Contains(status) && _r.statuses.Count < 50) _r.statuses.Add(status);
            if (now >= _next)
            {
                _next = now + 0.5f;
                _r.t = now;
                _r.avatar = _app.Avatar != null;
                _r.avatarName = _app.Avatar != null ? _app.Avatar.name : "";
                _r.connected = v.IsConnected;
                _r.state = _app.State.ToString();
                _r.status = status;
                File.WriteAllText(_path + ".tmp", JsonUtility.ToJson(_r));
                File.Copy(_path + ".tmp", _path, true);
            }
        }
    }
}
#endif
