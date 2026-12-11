// 表情: Cue（emotion / sound）の VRM 表情を滑らかに出し入れし、まばたきを足す。
// Vrm10Instance は LateUpdate で表情を反映するので、ここは Update で重みを書く。
// 身振り（VrmAnimation）は ExpressionMap を空にしてあるので、ここで書いた重みは上書きされない。
using System;
using System.Collections.Generic;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion
{
    public class AvatarExpression : MonoBehaviour
    {
        [Tooltip("表情の立ち上がり（秒）")] public float attack = 0.15f;
        [Tooltip("表情の戻り（秒）")] public float release = 0.4f;
        [Tooltip("Cue の長さに足す余韻（秒）。短い囲みでも表情が見えるように")] public float hold = 0.5f;
        [Tooltip("表情の強さの上限。口パクと重ねても崩れない程度に抑える")] [Range(0, 1)] public float maxWeight = 0.85f;
        [Tooltip("まばたきの間隔（秒）")] public Vector2 blinkInterval = new Vector2(2f, 6f);
        [Tooltip("まばたき1回の長さ（秒）")] public float blinkDuration = 0.14f;

        Vrm10Instance _vrm;
        CueScheduler _scheduler;
        readonly Dictionary<ExpressionKey, float> _current = new Dictionary<ExpressionKey, float>();
        readonly Dictionary<ExpressionKey, float> _target = new Dictionary<ExpressionKey, float>();
        readonly List<Active> _active = new List<Active>();
        readonly HashSet<ExpressionKey> _available = new HashSet<ExpressionKey>();
        float _nextBlink, _blinkStart = -1;
        bool _doubleBlink;

        struct Active
        {
            public ExpressionKey key;
            public float weight;
            public float until;
            public int priority; // sound は emotion より上
            public float startedAt;
        }

        static readonly ExpressionKey[] Emotions =
        {
            ExpressionKey.Happy, ExpressionKey.Angry, ExpressionKey.Sad, ExpressionKey.Relaxed, ExpressionKey.Surprised,
        };

        public void Bind(Vrm10Instance vrm, CueScheduler scheduler)
        {
            Unbind();
            _vrm = vrm;
            _scheduler = scheduler;
            _available.Clear();
            foreach (var k in vrm.Runtime.Expression.ExpressionKeys) _available.Add(k);
            if (_scheduler != null)
            {
                _scheduler.CueStarted += OnCue;
                _scheduler.SpeechEnded += OnSpeechEnded;
            }
            ScheduleBlink();
        }

        void Unbind()
        {
            if (_scheduler != null)
            {
                _scheduler.CueStarted -= OnCue;
                _scheduler.SpeechEnded -= OnSpeechEnded;
            }
            _scheduler = null;
            _vrm = null;
            _active.Clear();
            _current.Clear();
        }

        void OnDestroy() => Unbind();

        /// <summary>Cue の名前（VRM プリセット名か、モデル独自の表情名）を表情キーにする</summary>
        public bool TryResolve(string name, out ExpressionKey key)
        {
            key = default;
            if (string.IsNullOrEmpty(name)) return false;
            if (Enum.TryParse<ExpressionPreset>(name, true, out var preset) && preset != ExpressionPreset.custom)
                key = ExpressionKey.CreateFromPreset(preset);
            else
                key = ExpressionKey.CreateCustom(name);
            return _available.Count == 0 || _available.Contains(key);
        }

        /// <summary>外から表情を出す（デバッグや状態表示用）</summary>
        public void Show(string expression, float weight, float seconds, int priority = 0)
        {
            if (!TryResolve(expression, out var key)) return;
            float now = Time.time;
            _active.RemoveAll(a => a.priority == priority);
            _active.Add(new Active { key = key, weight = Mathf.Clamp01(weight), until = now + seconds, priority = priority, startedAt = now });
        }

        void OnCue(Cue c)
        {
            if (c.kind != "emotion" && c.kind != "sound") return;
            // 古いバックエンドは expression を付けないので、名前がそのまま VRM の表情ならそれを使う
            var name = string.IsNullOrEmpty(c.expression) ? c.name : c.expression;
            Show(name, c.intensity <= 0 ? 1f : c.intensity, c.durationMs / 1000f + hold, c.kind == "sound" ? 1 : 0);
        }

        void OnSpeechEnded(int replyId, bool interrupted)
        {
            // 割り込まれたら表情をすぐ戻し始める。普通に終わったら余韻のぶんだけ残す
            float now = Time.time;
            for (int i = 0; i < _active.Count; i++)
            {
                var a = _active[i];
                a.until = interrupted ? now : Mathf.Min(a.until, now + hold);
                _active[i] = a;
            }
        }

        void Update()
        {
            if (_vrm == null || _vrm.Runtime == null) return;
            var expr = _vrm.Runtime.Expression;
            float now = Time.time;
            _active.RemoveAll(a => a.until <= now);

            // 一番上の優先度で、後から始まったものを1つだけ出す（感情の重ね合わせは崩れやすい）
            _target.Clear();
            Active? top = null;
            foreach (var a in _active)
                if (top == null || a.priority > top.Value.priority || (a.priority == top.Value.priority && a.startedAt >= top.Value.startedAt))
                    top = a;
            if (top != null) _target[top.Value.key] = Mathf.Min(maxWeight, top.Value.weight);

            float dt = Time.deltaTime;
            foreach (var k in Emotions) Step(expr, k, dt);
            if (top != null && Array.IndexOf(Emotions, top.Value.key) < 0) Step(expr, top.Value.key, dt);
            // 表情を外した独自キーも 0 まで戻す
            foreach (var k in new List<ExpressionKey>(_current.Keys))
                if (Array.IndexOf(Emotions, k) < 0 && (top == null || !top.Value.key.Equals(k))) Step(expr, k, dt);

            Blink(expr, now);
        }

        void Step(Vrm10RuntimeExpression expr, ExpressionKey key, float dt)
        {
            if (_available.Count > 0 && !_available.Contains(key)) return;
            _target.TryGetValue(key, out var target);
            _current.TryGetValue(key, out var cur);
            float tau = target > cur ? attack : release;
            cur = Mathf.MoveTowards(cur, target, dt / Mathf.Max(0.01f, tau));
            if (cur <= 0f && target <= 0f) _current.Remove(key);
            else _current[key] = cur;
            expr.SetWeight(key, cur);
        }

        void ScheduleBlink()
        {
            _nextBlink = Time.time + UnityEngine.Random.Range(blinkInterval.x, blinkInterval.y);
        }

        void Blink(Vrm10RuntimeExpression expr, float now)
        {
            float w = 0;
            if (_blinkStart < 0 && now >= _nextBlink)
            {
                _blinkStart = now;
                _doubleBlink = UnityEngine.Random.value < 0.15f;
            }
            if (_blinkStart >= 0)
            {
                float t = (now - _blinkStart) / blinkDuration;
                if (t >= 1f)
                {
                    if (_doubleBlink) { _doubleBlink = false; _blinkStart = now + 0.08f; }
                    else { _blinkStart = -1; ScheduleBlink(); }
                }
                else if (t >= 0f)
                {
                    // 閉じるのは速く、開くのはゆっくり
                    w = t < 0.4f ? t / 0.4f : 1f - (t - 0.4f) / 0.6f;
                }
            }
            // 驚きなど目を見開く表情の最中はモデル側の overrideBlink が抑える
            expr.SetWeight(ExpressionKey.Blink, Mathf.Clamp01(w));
        }
    }
}
