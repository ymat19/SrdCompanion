// 体の動き（SrdCompanion.Motion の MotionDirector）をアプリにつなぐ。
// - アバターを読み込んだら Attach
// - 会話の状態 → アイドルの切り替え、Cue の gesture / tone / emotion → 身振り・姿勢
// - アバターにしっぽ（TailMotion）があれば、状態と emotion / sound で振り方を変える
// シーンには置かず、起動時に CompanionApp と同じオブジェクトへ自動で付く。
using System;
using System.Collections.Generic;
using SrdCompanion.Motion;
using UniVRM10;
using UnityEngine;

namespace SrdCompanion
{
    public class MotionCueBridge : MonoBehaviour
    {
        CompanionApp _app;
        VoiceSession _voice;
        CueScheduler _scheduler;
        MotionDirector _director;
        TailMotion _tail;

        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void Install()
        {
            var app = FindFirstObjectByType<CompanionApp>();
            if (app != null && app.GetComponent<MotionCueBridge>() == null) app.gameObject.AddComponent<MotionCueBridge>();
        }

        void Awake()
        {
            _app = GetComponent<CompanionApp>();
            _voice = GetComponent<VoiceSession>();
            _scheduler = GetComponent<CueScheduler>();
            _director = GetComponent<MotionDirector>();
            if (_director == null) _director = gameObject.AddComponent<MotionDirector>();
        }

        void Start()
        {
            // AvatarRig は Awake で CueScheduler を付けるので、ここで取り直す
            if (_scheduler == null) _scheduler = GetComponent<CueScheduler>();
            if (_app != null)
            {
                _app.AvatarLoaded += OnAvatarLoaded;
                if (_app.Avatar != null) OnAvatarLoaded(_app.Avatar);
            }
            if (_voice != null)
            {
                _voice.StateChanged += OnStateChanged;
                _voice.UserTranscript += OnUserTranscript;
                _director.SetState((MotionState)(int)_voice.State);
            }
            if (_scheduler != null) _scheduler.CueStarted += OnCue;
        }

        void OnDestroy()
        {
            if (_app != null) _app.AvatarLoaded -= OnAvatarLoaded;
            if (_voice != null)
            {
                _voice.StateChanged -= OnStateChanged;
                _voice.UserTranscript -= OnUserTranscript;
            }
            if (_scheduler != null) _scheduler.CueStarted -= OnCue;
        }

        void OnAvatarLoaded(Vrm10Instance avatar)
        {
            _director.Attach(avatar);
            // しっぽはアバター固有（ビルド時にアバター設定から付く）
            _tail = avatar.GetComponent<TailMotion>();
            if (_tail != null && _voice != null) _tail.SetState(StateName(_voice.State));
        }

        static string StateName(CompanionState state) => state.ToString().ToLowerInvariant();

        // 聞き取れたら小さくうなずく（聞いていると体で返す。返事の身振りが来たらそちらが上書きする）
        void OnUserTranscript(string text, bool final)
        {
            if (final && !string.IsNullOrWhiteSpace(text)) _director.PlayGesture("nod", intensity: 0.6f);
        }

        void OnStateChanged(CompanionState state)
        {
            _director.SetState((MotionState)(int)state);
            if (_tail != null) _tail.SetState(StateName(state));
            if (state == CompanionState.Listening) _director.StopGestures();
        }

        void OnCue(Cue c)
        {
            switch (c.kind)
            {
                case "gesture":
                    _director.PlayGesture(c.name, c.clip, c.intensity);
                    break;
                case "tone":
                    _director.SetTone(c.pose, c.durationMs);
                    break;
                case "emotion":
                    _director.SetMood(c.name, c.durationMs);
                    if (_tail != null) _tail.SetMood(c.name, c.durationMs / 1000f);
                    break;
                case "sound":
                    if (_tail != null) _tail.SetMood(c.name, c.durationMs / 1000f);
                    break;
            }
        }
    }
}
