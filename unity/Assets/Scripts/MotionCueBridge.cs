// 体の動き（SrdCompanion.Motion の MotionDirector）をアプリにつなぐ。
// - アバターを読み込んだら Attach
// - ready の motions（.vrma）をバックエンドから取って登録
// - 会話の状態 → アイドルの切り替え、Cue の gesture / tone / emotion → 身振り・姿勢
// - クレジット表示
// シーンには置かず、起動時に CompanionApp と同じオブジェクトへ自動で付く。
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SrdCompanion.Motion;
using UniVRM10;
using UnityEngine;
using UnityEngine.Networking;

namespace SrdCompanion
{
    public class MotionCueBridge : MonoBehaviour
    {
        public const string Credits =
            "アバター「イメリス」 ©ジンゴ\n" +
            "キャラクターアニメーション: ピクシブ株式会社 VRoidプロジェクト\n" +
            "Final IK: RootMotion\n" +
            "Anime Girl Idle Animations: Clean Curve Studio";

        CompanionApp _app;
        VoiceSession _voice;
        CueScheduler _scheduler;
        MotionDirector _director;
        readonly HashSet<string> _requested = new();
        bool _showCredits;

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
                _voice.Ready += OnReady;
                _voice.StateChanged += OnStateChanged;
                _director.SetState((MotionState)(int)_voice.State);
            }
            if (_scheduler != null) _scheduler.CueStarted += OnCue;
        }

        void OnDestroy()
        {
            if (_app != null) _app.AvatarLoaded -= OnAvatarLoaded;
            if (_voice != null)
            {
                _voice.Ready -= OnReady;
                _voice.StateChanged -= OnStateChanged;
            }
            if (_scheduler != null) _scheduler.CueStarted -= OnCue;
        }

        void OnAvatarLoaded(Vrm10Instance avatar) => _director.Attach(avatar);

        void OnStateChanged(CompanionState state)
        {
            _director.SetState((MotionState)(int)state);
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
                    break;
            }
        }

        async void OnReady(ServerMessage ready)
        {
            if (ready.motions == null) return;
            foreach (var name in ready.motions)
            {
                if (string.IsNullOrEmpty(name) || _director.HasGestureClip(name) || !_requested.Add(name)) continue;
                var bytes = await DownloadAsync($"/assets/motions/{Uri.EscapeDataString(name)}.vrma");
                if (bytes == null)
                {
                    _requested.Remove(name); // 次の ready でもう一度
                    continue;
                }
                await _director.LoadGestureAsync(name, bytes);
            }
        }

        static async Task<byte[]> DownloadAsync(string path)
        {
            try
            {
                using var req = UnityWebRequest.Get(AppSettings.HttpUri(path));
                req.SetRequestHeader("Authorization", "Bearer " + AppSettings.SharedToken);
                var op = req.SendWebRequest();
                while (!op.isDone) await Task.Yield();
                if (req.result == UnityWebRequest.Result.Success) return req.downloadHandler.data;
                Debug.LogWarning($"MotionCueBridge: {path} を取得できない: {req.error}");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"MotionCueBridge: {path}: {e.Message}");
            }
            return null;
        }

        void OnGUI()
        {
            var s = Mathf.Max(1, Screen.dpi / 160f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(s, s, 1));
            float w = Screen.width / s, h = Screen.height / s;
            if (_showCredits)
            {
                GUILayout.BeginArea(new Rect(10, h - 170, w - 20, 160), GUI.skin.box);
                GUILayout.Label(Credits);
                if (GUILayout.Button("閉じる", GUILayout.Width(80))) _showCredits = false;
                GUILayout.EndArea();
            }
            else if (GUI.Button(new Rect(w - 100, h - 40, 90, 30), "クレジット"))
            {
                _showCredits = true;
            }
        }
    }
}
