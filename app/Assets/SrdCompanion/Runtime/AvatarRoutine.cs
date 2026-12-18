using System;
using System.Collections.Generic;
using System.Linq;
using ChatdollKit;
using ChatdollKit.Model;
using UnityEngine;

namespace SrdCompanion
{
    // 会話の無い間（ChatdollKit の AIAvatar の Sleep のモード）に、IMERIS.json の routine のアクティビティを順に行う（Item 74）。
    // AIAvatar は、会話が終わって conversationTimeout と idleTimeout の秒数が経つと Sleep のモードになる（AIAvatar.UpdateMode）。
    // その間だけ、ステップのアクティビティを ModelController.ChangeIdlingModeAsync で待機のモードにし、出たら "normal" に戻す。
    // 待機のモードには、AvatarGestures がアクティビティを 1 件だけ登録しているので、ModelController が選び直しても Loop が続く。
    // ChatdollKit にも VRSuya にも、会話の無い間に何をするかの定義は無い（ChatdollKit は待機のモードの API だけ、VRSuya は
    // 利用者がメニューで選ぶモードだけを提供する）ので、ステップの番号と残りの時間はここで数える。
    public sealed class AvatarRoutine : MonoBehaviour
    {
        [Serializable]
        public struct Step
        {
            public string activity;
            public float minSeconds;
            public float maxSeconds;
            public bool finishOnWake;
        }

        const string StepKey = "AvatarRoutine.Step";
        const string RemainingKey = "AvatarRoutine.Remaining";

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] ModelController modelController;
        [SerializeField] AvatarActivity activity;
        // SceneBuilder が IMERIS.json の routine から書く（秒）。確認のときは RoutineCheck.Shorten が縮める。
        [SerializeField] Step[] steps = Array.Empty<Step>();

        int index;
        float remaining;
        bool running;
        bool ready;
        string face;

        // AvatarBootstrap.AvatarReady から受ける。待機のモードを登録し終えたあと（AvatarGestures.Register のあと）に呼ぶ。
        public void Setup(GameObject avatar)
        {
            if (steps.Length == 0) return;
            index = PlayerPrefs.GetInt(StepKey, 0);
            remaining = PlayerPrefs.GetFloat(RemainingKey, -1f);
            if (index < 0 || index >= steps.Length || remaining <= 0f || remaining > steps[index].maxSeconds) Enter(0);
            activity.Changed.AddListener(OnActivityChanged);
            ready = true;
            Debug.Log($"[AvatarRoutine] 日課 {steps.Length} ステップ（{string.Join("、", steps.Select(s => $"{s.activity} {s.minSeconds:F0}〜{s.maxSeconds:F0} 秒"))}）。ステップ {index + 1}、残り {remaining:F0} 秒から");
        }

        void Update()
        {
            if (!ready) return;
            var sleepMode = aiAvatar.Mode == AIAvatar.AvatarMode.Sleep;
            if (sleepMode && !running)
            {
                running = true;
                Debug.Log($"[AvatarRoutine] Sleep のモードになった。ステップ {index + 1}（{steps[index].activity}、残り {remaining:F0} 秒）");
                _ = modelController.ChangeIdlingModeAsync(steps[index].activity);
            }
            else if (!sleepMode && running)
            {
                running = false;
                // 横になっている間に話しかけられたら、そのステップを終える。会話が途切れるたびに横になるのを避けるためである
                // （オーナーの「70秒経つ度に問答無用で寝るのか?」）。作業と休憩は、残りの時間から続ける。
                if (steps[index].finishOnWake) Enter((index + 1) % steps.Length);
                Save();
                Debug.Log($"[AvatarRoutine] Sleep のモードを出た。次はステップ {index + 1}（{steps[index].activity}、残り {remaining:F0} 秒）");
                _ = modelController.ChangeIdlingModeAsync("normal");
            }
            if (!running) return;
            // Time.deltaTime は Time.maximumDeltaTime で頭打ちになるので、バックグラウンドと端末のロックの間の時間は数えない。
            remaining -= Time.deltaTime;
            if (remaining > 0f) return;
            Enter((index + 1) % steps.Length);
            Save();
            Debug.Log($"[AvatarRoutine] ステップ {index + 1}（{steps[index].activity}、{remaining:F0} 秒）");
            _ = modelController.ChangeIdlingModeAsync(steps[index].activity);
        }

        void Enter(int step)
        {
            index = step;
            remaining = UnityEngine.Random.Range(steps[step].minSeconds, Mathf.Max(steps[step].minSeconds, steps[step].maxSeconds));
        }

        void Save()
        {
            PlayerPrefs.SetInt(StepKey, index);
            PlayerPrefs.SetFloat(RemainingKey, remaining);
            PlayerPrefs.Save();
        }

        void OnApplicationPause(bool paused)
        {
            if (paused && ready) Save();
        }

        // Loop の間だけ、アクティビティの loopFace（寝顔。Item 74 の e2639 でオーナーが了承）を出す。Duration は、ChatdollKit の
        // ModelController.AddIdleFace と同じ float.MaxValue にする（既定の長さでは、FaceController が Neutral に戻す）。
        // AddIdleFace を使わないのは、ChangeIdlingModeAsync を呼んだフレームで表情が替わり、立った姿勢で Intro を始める前に
        // 目を閉じるためである。
        void OnActivityChanged()
        {
            var want = activity.CurrentPhase == AvatarActivity.Phase.Loop ? activity.Current.loopFace : null;
            if (string.IsNullOrEmpty(want)) want = null;
            if (want == face) return;
            face = want;
            modelController.FaceController.SetFace(new List<FaceExpression> { face == null ? new FaceExpression("Neutral", 0f, string.Empty) : new FaceExpression(face, float.MaxValue, string.Empty) });
            Debug.Log($"[AvatarRoutine] 表情: {face ?? "Neutral"}");
        }
    }
}
