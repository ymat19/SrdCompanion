// ChatdollKit の IBlink を VRM 1.0 で実装する。ChatdollKit 同梱の Extension/VRM/VRMBlink（VRM 0.x 用）と同じ間隔・速さ。
using System;
using System.Threading;
using ChatdollKit.Model;
using Cysharp.Threading.Tasks;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion.Chatdoll
{
    public class Vrm10Blink : MonoBehaviour, IBlink
    {
        [SerializeField] float minBlinkIntervalToClose = 3.0f;
        [SerializeField] float maxBlinkIntervalToClose = 5.0f;
        [SerializeField] float minBlinkIntervalToOpen = 0.05f;
        [SerializeField] float maxBlinkIntervalToOpen = 0.1f;
        [SerializeField] float blinkTransitionToClose = 0.01f;
        [SerializeField] float blinkTransitionToOpen = 0.02f;

        Vrm10Instance _vrm;
        float _weight, _velocity;
        Action _onLateUpdate;
        CancellationTokenSource _cts;
        bool _loopStarted;
        public bool IsBlinkEnabled { get; private set; }

        public void Setup(GameObject avatarObject)
        {
            _vrm = avatarObject.GetComponent<Vrm10Instance>();
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            _loopStarted = false;
        }

        void LateUpdate() => _onLateUpdate?.Invoke();

        void OnDestroy() => _cts?.Cancel();

        public async UniTask StartBlinkAsync()
        {
            if (IsBlinkEnabled && _loopStarted) return;
            _weight = 0f;
            _velocity = 0f;
            _onLateUpdate = null;
            Set(0f);
            IsBlinkEnabled = true;
            if (_loopStarted || _cts == null) return;

            _loopStarted = true;
            var token = _cts.Token;
            while (!token.IsCancellationRequested)
            {
                if (await UniTask.Delay((int)(UnityEngine.Random.Range(minBlinkIntervalToClose, maxBlinkIntervalToClose) * 1000), cancellationToken: token).SuppressCancellationThrow()) break;
                _onLateUpdate = () => Step(1f, blinkTransitionToClose);
                if (await UniTask.Delay((int)(UnityEngine.Random.Range(minBlinkIntervalToOpen, maxBlinkIntervalToOpen) * 1000), cancellationToken: token).SuppressCancellationThrow()) break;
                _onLateUpdate = () => Step(0f, blinkTransitionToOpen);
            }
        }

        public void StopBlink()
        {
            IsBlinkEnabled = false;
            Set(0f);
        }

        void Step(float target, float smoothTime)
        {
            if (!IsBlinkEnabled) return;
            _weight = Mathf.SmoothDamp(_weight, target, ref _velocity, smoothTime);
            Set(_weight);
        }

        void Set(float w)
        {
            if (_vrm != null && _vrm.Runtime != null) _vrm.Runtime.Expression.SetWeight(ExpressionKey.Blink, w);
        }
    }
}
