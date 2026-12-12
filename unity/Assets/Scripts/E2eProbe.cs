// シミュレータでの e2e テスト専用ビルド（スクリプト定義 SRDC_E2E、BuildIOS.BuildSimulator）だけに入る。配布するビルドには入らない。
// アプリの状態を Documents/e2e.json に 0.5 秒ごとに書き、つながったら文字で一度話しかける（シミュレータにはマイク入力が無いため）。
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
            public int sent;
            public int replies;
            public int speechStarts;
            public int audioBytes;
            public float maxOpenness;
        }

        CompanionApp _app;
        readonly Report _r = new Report();
        string _path;
        float _connectedAt = -1, _sentAt = -1, _next;

        void Start()
        {
            _app = GetComponent<CompanionApp>();
            _path = Path.Combine(Application.persistentDataPath, "e2e.json");
            var v = _app.voice;
            v.AudioReceived += (id, pcm) => _r.audioBytes += pcm.Length;
            v.ReplyEnded += (id, interrupted) => _r.replies++;
            v.SpeechStarted += id => _r.speechStarts++;
        }

        void Update()
        {
            var v = _app.voice;
            float now = Time.realtimeSinceStartup;
            var lip = _app.rig != null ? _app.rig.LipSync : null;
            if (lip != null) _r.maxOpenness = Mathf.Max(_r.maxOpenness, lip.Openness);

            if (v.IsConnected) { if (_connectedAt < 0) _connectedAt = now; }
            else _connectedAt = -1;
            // つながって少し待ってから（session が始まってから）話しかける。返事が無ければ 20 秒ごとに送り直す
            if (_app.Avatar != null && _connectedAt > 0 && now - _connectedAt > 2f && _r.replies == 0
                && (_sentAt < 0 || now - _sentAt > 20f))
            {
                v.SendText("こんにちは");
                _sentAt = now;
                _r.sent++;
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
