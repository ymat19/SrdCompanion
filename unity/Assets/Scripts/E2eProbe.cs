// シミュレータでの e2e テスト専用ビルド（スクリプト定義 SRDC_E2E、BuildIOS.BuildSimulator）だけに入る。配布するビルドには入らない。
// 実際の使い方（アバターが出る、話しかける、返事の声と字幕が出る）が通ったかを Documents/e2e.json に 0.5 秒ごとに書き、セッションが始まったら文字で話しかける（シミュレータに声は入れられないため）。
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
            public string state;
            public string status;
            public int sent;
            public int replies;
            public int speechStarts;
            // 利用者が見る字幕（吹き出し）。一度でも見えたか
            public bool hudUserBubble;
            public bool hudReplyBubble;
            // 失敗したときの手がかり（合否には使わない）
            public List<string> problems = new List<string>();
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
            v.ReplyEnded += (id, interrupted) => _r.replies++;
            v.SpeechStarted += id => _r.speechStarts++;
            v.VoiceError += msg => Note($"voice: {msg}");
            v.ServerError += (code, msg) => Note($"server {code}: {msg}");
            v.Disconnected += reason => Note($"disconnected: {reason}");
        }

        void Note(string s)
        {
            if (_r.problems.Count < 20) _r.problems.Add(s);
        }

        void Update()
        {
            var v = _app.voice;
            float now = Time.realtimeSinceStartup;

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
                _r.hudUserBubble |= _hud.UserBubbleShown && _hud.UserBubbleText == Greeting;
                _r.hudReplyBubble |= _hud.ReplyBubbleShown;
            }

            if (now >= _next)
            {
                _next = now + 0.5f;
                _r.t = now;
                _r.avatar = _app.Avatar != null;
                _r.state = _app.State.ToString();
                _r.status = _app.StatusText ?? "";
                File.WriteAllText(_path + ".tmp", JsonUtility.ToJson(_r));
                File.Copy(_path + ".tmp", _path, true);
            }
        }
    }
}
#endif
