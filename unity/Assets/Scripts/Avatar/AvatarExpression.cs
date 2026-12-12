// 表情: Cue（emotion / sound / gesture）と会話の状態から VRM の表情を滑らかに出し入れし、まばたきを足す。
// アバターに AvatarStyle（ビルド時にアバター設定から作る）があれば、意図ごとにそのモデル独自の表情（顔・無音時の口・漫符）を出す。
// 対応が無い意図は Cue の expression（VRM 標準の表情）で出す。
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
        [Tooltip("VRM 標準の表情で出すときの強さの上限。口パクと重ねても崩れない程度に抑える")] [Range(0, 1)] public float maxWeight = 0.85f;
        [Tooltip("まばたきの間隔（秒）")] public Vector2 blinkInterval = new Vector2(2f, 6f);
        [Tooltip("まばたき1回の長さ（秒）")] public float blinkDuration = 0.14f;

        Vrm10Instance _vrm;
        CueScheduler _scheduler;
        AvatarStyle _style;
        readonly Dictionary<ExpressionKey, float> _current = new Dictionary<ExpressionKey, float>();
        readonly Dictionary<ExpressionKey, float> _target = new Dictionary<ExpressionKey, float>();
        readonly List<Active> _active = new List<Active>();
        readonly List<Overlay> _overlays = new List<Overlay>();
        readonly HashSet<ExpressionKey> _available = new HashSet<ExpressionKey>();
        readonly List<ExpressionKey> _keys = new List<ExpressionKey>();
        float _nextBlink, _blinkStart = -1;
        bool _doubleBlink;
        CompanionState _state = CompanionState.Idle;
        float _stateSince;
        string _stateIntent;
        ExpressionKey _stateOverlay;
        bool _hasStateOverlay;

        /// <summary>顔の表情（一番上の優先度のものを1つだけ出す）。mouth は話していない間だけ重ねる</summary>
        struct Active
        {
            public ExpressionKey key;
            public bool hasMouth;
            public ExpressionKey mouth;
            public float weight;
            public float until;
            public int priority; // 状態 < emotion < sound
            public float startedAt;
        }

        /// <summary>顔とは別に重ねる表情（漫符、ウインクなど）</summary>
        struct Overlay
        {
            public ExpressionKey key;
            public float weight;
            public float until;
        }

        const int StatePriority = -1;

        static readonly ExpressionKey[] Emotions =
        {
            ExpressionKey.Happy, ExpressionKey.Angry, ExpressionKey.Sad, ExpressionKey.Relaxed, ExpressionKey.Surprised,
        };

        public void Bind(Vrm10Instance vrm, CueScheduler scheduler)
        {
            Unbind();
            _vrm = vrm;
            _scheduler = scheduler;
            _style = vrm.GetComponent<AvatarStyle>();
            _available.Clear();
            foreach (var k in vrm.Runtime.Expression.ExpressionKeys) _available.Add(k);
            if (_scheduler != null)
            {
                _scheduler.CueStarted += OnCue;
                _scheduler.SpeechEnded += OnSpeechEnded;
            }
            _stateSince = Time.time;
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
            _style = null;
            _active.Clear();
            _overlays.Clear();
            _current.Clear();
        }

        void OnDestroy() => Unbind();

        /// <summary>表情名（VRM 標準の表情名か、モデル独自の表情名）を表情キーにする</summary>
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

        /// <summary>会話の状態。AvatarStyle に state.* があればその表情を出す（待機が長く続けば state.dozing）</summary>
        public void SetState(CompanionState state)
        {
            if (state == _state) return;
            _state = state;
            _stateSince = Time.time;
        }

        /// <summary>外から顔の表情を出す（デバッグや状態表示用）</summary>
        public void Show(string expression, float weight, float seconds, int priority = 0)
        {
            if (!TryResolve(expression, out var key)) return;
            Push(new Active { key = key, weight = Mathf.Clamp01(weight), until = Time.time + seconds, priority = priority });
        }

        void Push(Active a)
        {
            a.startedAt = Time.time;
            _active.RemoveAll(x => x.priority == a.priority);
            _active.Add(a);
        }

        void AddOverlay(string name, float weight, float seconds) => AddOverlay(name, weight, seconds, out _);

        bool AddOverlay(string name, float weight, float seconds, out ExpressionKey key)
        {
            if (!TryResolve(name, out key) || seconds <= 0) return false;
            var k = key;
            _overlays.RemoveAll(o => o.key.Equals(k));
            _overlays.Add(new Overlay { key = key, weight = Mathf.Clamp01(weight), until = Time.time + seconds });
            return true;
        }

        void OnCue(Cue c)
        {
            if (c.kind != "emotion" && c.kind != "sound" && c.kind != "gesture") return;
            float intensity = c.intensity <= 0 ? 1f : c.intensity;
            if (_style != null && _style.TryGet(c.kind + "." + c.name, out var intent))
            {
                float w = Mathf.Clamp01(intent.weight * intensity);
                if (c.kind == "gesture")
                {
                    // 身振りに添える表情（ウインクなど）は顔を置き換えずに重ねる
                    AddOverlay(intent.face, w, intent.seconds > 0 ? intent.seconds : c.durationMs / 1000f);
                }
                else if (TryResolve(intent.face, out var face))
                {
                    var a = new Active { key = face, weight = w, priority = c.kind == "sound" ? 1 : 0 };
                    a.until = Time.time + (intent.seconds > 0 ? intent.seconds : c.durationMs / 1000f + hold);
                    a.hasMouth = TryResolve(intent.silentMouth, out a.mouth);
                    Push(a);
                }
                AddOverlay(intent.effect, w, intent.effectSeconds);
                return;
            }
            if (c.kind == "gesture") return;
            // 古いバックエンドは expression を付けないので、名前がそのまま VRM の表情ならそれを使う
            var name = string.IsNullOrEmpty(c.expression) ? c.name : c.expression;
            if (!TryResolve(name, out var key)) return;
            Push(new Active { key = key, weight = Mathf.Min(maxWeight, intensity), until = Time.time + c.durationMs / 1000f + hold, priority = c.kind == "sound" ? 1 : 0 });
        }

        void OnSpeechEnded(int replyId, bool interrupted)
        {
            // 割り込まれたら表情をすぐ戻し始める。普通に終わったら余韻のぶんだけ残す
            float now = Time.time;
            for (int i = 0; i < _active.Count; i++)
            {
                var a = _active[i];
                if (a.priority == StatePriority) continue;
                a.until = interrupted ? now : Mathf.Min(a.until, now + hold);
                _active[i] = a;
            }
        }

        /// <summary>状態の表情（AvatarStyle の state.*）を、状態が変わるまで出す</summary>
        void UpdateStateIntent(float now)
        {
            string key = null;
            if (_style != null)
            {
                if (_state == CompanionState.Idle && _style.dozeAfterSeconds > 0 && now - _stateSince >= _style.dozeAfterSeconds) key = "state.dozing";
                else key = "state." + _state.ToString().ToLowerInvariant();
            }
            if (key == _stateIntent) return;
            _stateIntent = key;
            _active.RemoveAll(a => a.priority == StatePriority);
            if (_hasStateOverlay) _overlays.RemoveAll(o => o.key.Equals(_stateOverlay));
            _hasStateOverlay = false;
            if (key == null || !_style.TryGet(key, out var intent)) return;
            if (TryResolve(intent.face, out var face))
            {
                var a = new Active { key = face, weight = Mathf.Clamp01(intent.weight), until = float.PositiveInfinity, priority = StatePriority };
                a.hasMouth = TryResolve(intent.silentMouth, out a.mouth);
                Push(a);
            }
            // 状態の漫符は状態の間ずっと
            _hasStateOverlay = AddOverlay(intent.effect, intent.weight, float.PositiveInfinity, out _stateOverlay);
        }

        void Update()
        {
            if (_vrm == null || _vrm.Runtime == null) return;
            var expr = _vrm.Runtime.Expression;
            float now = Time.time;
            UpdateStateIntent(now);
            _active.RemoveAll(a => a.until <= now);
            _overlays.RemoveAll(o => o.until <= now);

            // 顔は一番上の優先度で、後から始まったものを1つだけ出す（感情の重ね合わせは崩れやすい）
            _target.Clear();
            Active? top = null;
            foreach (var a in _active)
                if (top == null || a.priority > top.Value.priority || (a.priority == top.Value.priority && a.startedAt >= top.Value.startedAt))
                    top = a;
            if (top != null)
            {
                SetTarget(top.Value.key, top.Value.weight);
                bool speaking = _scheduler != null && _scheduler.Speaking;
                if (top.Value.hasMouth && !speaking) SetTarget(top.Value.mouth, top.Value.weight);
            }
            foreach (var o in _overlays) SetTarget(o.key, o.weight);

            float dt = Time.deltaTime;
            _keys.Clear();
            _keys.AddRange(Emotions);
            foreach (var k in _target.Keys) if (!_keys.Contains(k)) _keys.Add(k);
            // 外した表情も 0 まで戻す
            foreach (var k in _current.Keys) if (!_keys.Contains(k)) _keys.Add(k);
            foreach (var k in _keys) Step(expr, k, dt);

            Blink(expr, now);
        }

        void SetTarget(ExpressionKey key, float weight)
        {
            _target.TryGetValue(key, out var w);
            _target[key] = Mathf.Max(w, weight);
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
