// ChatdollKit の IFaceExpressionProxy を VRM 1.0（UniVRM の Vrm10Instance）で実装する。
// ChatdollKit 同梱の Extension/VRM/VRMFaceExpressionProxy（VRM 0.x の VRMBlendShapeProxy 用）と同じ動き:
// 指定の表情を smoothTime かけて上げ、ほかの表情を下げる。"Neutral" のときだけまばたきを動かす。
// 表情名は VRM 1.0 の標準の表情（happy, angry, sad, relaxed, surprised, neutral。大文字小文字は問わない）か、モデル独自の表情の名前。
// 口（aa ih ou ee oh）、まばたき、視線の表情は扱わない（口は uLipSync、まばたきは IBlink、視線は VRM の LookAt）。
using System;
using System.Collections.Generic;
using System.Linq;
using ChatdollKit.Model;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion.Chatdoll
{
    public class Vrm10FaceExpressionProxy : MonoBehaviour, IFaceExpressionProxy
    {
        [SerializeField] float smoothTime = 0.2f;
        [Tooltip("LLM に [face:名前] で使わせる表情（アバター設定の faces。BuildIOS が入れる）。空なら使える表情すべて")]
        public List<string> llmFaces = new();

        static readonly HashSet<ExpressionPreset> NotFaces = new()
        {
            ExpressionPreset.aa, ExpressionPreset.ih, ExpressionPreset.ou, ExpressionPreset.ee, ExpressionPreset.oh,
            ExpressionPreset.blink, ExpressionPreset.blinkLeft, ExpressionPreset.blinkRight,
            ExpressionPreset.lookUp, ExpressionPreset.lookDown, ExpressionPreset.lookLeft, ExpressionPreset.lookRight,
        };

        Vrm10Instance _vrm;
        IBlink _blinker;
        readonly List<ExpressionKey> _faces = new();
        readonly Dictionary<ExpressionKey, float> _weights = new();
        float _changeStartAt;
        ExpressionKey? _current;
        string _currentName;
        float _valueToApply, _velocityAtStart;

        /// <summary>LLM に [face:名前] で使わせる名前。アバター設定の faces（組み合わせの表情）があればそれ、無ければ使える表情すべて。
        /// faces の名前は BuildIOS が VRM の表情と照らしてあり（無い名前はビルドが止まる）、Setup でも確かめる</summary>
        public IEnumerable<string> FaceNames => llmFaces.Count > 0 ? llmFaces : _faces.Select(NameOf);

        /// <summary>この部品が扱う表情の名前（VRM 1.0 の表情のうち、口・まばたき・視線を除くもの）。BuildIOS もこれで名前を照らす</summary>
        public static IEnumerable<string> ExpressionNames(VRM10Object vrm) => Keys(vrm).Select(NameOf);

        static IEnumerable<ExpressionKey> Keys(VRM10Object vrm)
        {
            foreach (var (preset, clip) in vrm.Expression.Clips)
            {
                if (clip == null || NotFaces.Contains(preset)) continue;
                yield return preset == ExpressionPreset.custom ? ExpressionKey.CreateCustom(clip.name) : ExpressionKey.CreateFromPreset(preset);
            }
        }

        static string NameOf(ExpressionKey k) => k.Preset == ExpressionPreset.custom ? k.Name : k.Preset.ToString();

        public void Setup(GameObject avatarObject)
        {
            _vrm = avatarObject.GetComponent<Vrm10Instance>();
            if (_vrm == null || _vrm.Vrm == null) throw new InvalidOperationException($"{avatarObject.name} に VRM 1.0 の Vrm10Instance が無い");
            _blinker = GetComponent<IBlink>() ?? throw new InvalidOperationException("IBlink（Vrm10Blink）が無い");
            _faces.Clear();
            _weights.Clear();
            foreach (var key in Keys(_vrm.Vrm))
            {
                _faces.Add(key);
                _weights[key] = 0f;
            }
            foreach (var n in llmFaces.Where(n => !TryResolve(n, out _)))
                throw new InvalidOperationException($"アバター設定の faces「{n}」が VRM の表情に無い");
        }

        void Update()
        {
            if (_vrm == null || _changeStartAt <= 0f) return;

            if (string.Equals(_currentName, "Neutral", StringComparison.OrdinalIgnoreCase)) _ = _blinker.StartBlinkAsync();
            else _blinker.StopBlink();

            float velocity = (Time.realtimeSinceStartup - _changeStartAt) / smoothTime + _velocityAtStart;
            if (velocity > 1f)
            {
                velocity = 1f;
                _changeStartAt = 0f;
            }

            var expr = _vrm.Runtime.Expression;
            foreach (var key in _faces)
            {
                float w = _weights[key];
                if (_current.HasValue && key.Equals(_current.Value)) w = velocity * _valueToApply;
                else if (w > 0f) w *= 1f - velocity;
                else continue;
                _weights[key] = w;
                expr.SetWeight(key, w);
            }
        }

        public void SetExpression(string name = "Neutral", float value = 1f)
        {
            if (!TryResolve(name, out var key))
            {
                // LLM が一覧に無い [face:] を書いたとき（設定の名前は BuildIOS と Setup で確かめてある）
                Debug.LogWarning($"face「{name}」は VRM の表情に無い");
                return;
            }
            _weights[key] = value;
            _vrm.Runtime.Expression.SetWeight(key, value);
        }

        public void SetExpressionSmoothly(string name = "Neutral", float value = 1f)
        {
            _changeStartAt = Time.realtimeSinceStartup;
            _currentName = name;
            _current = TryResolve(name, out var key) ? key : null;
            if (_current == null) Debug.LogWarning($"face「{name}」は VRM の表情に無い"); // LLM が一覧に無い [face:] を書いたとき
            _valueToApply = value;
            _velocityAtStart = _current.HasValue ? _weights[_current.Value] : 0f;
        }

        bool TryResolve(string name, out ExpressionKey key)
        {
            foreach (var k in _faces)
            {
                if (string.Equals(NameOf(k), name, StringComparison.OrdinalIgnoreCase))
                {
                    key = k;
                    return true;
                }
            }
            key = default;
            return false;
        }
    }
}
