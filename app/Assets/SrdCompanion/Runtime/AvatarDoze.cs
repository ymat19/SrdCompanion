using System;
using UnityEngine;
using UnityEngine.Events;

namespace SrdCompanion
{
    // 座っているアクティビティ（phone と work）の Loop の途中で、うとうとする（Item 82）。VRSuya の「すやすや〜アニメーション〜」は、
    // 時間が経つと、アバターが姿勢を保ったまま、すっと眠る。その表情のクリップ（Sleeping_Animation の 50 と 100、WakeUp の 50 と 100）を、
    // Animator の Doze のレイヤー（AnimatorBuilder.AddDozeLayer。BlendShape だけを動かす）で再生する。VRChat のメニューの設定
    // （時間、強さ、起きる条件）は、アプリにある状態（アクティビティの長さ、話しかけられたこと）に置き換える。
    // 時間は、オーナーの「時間周りはランダム性を持たせろ」により、一様乱数で引く。
    public sealed class AvatarDoze : MonoBehaviour
    {
        public enum State { Awake, Light, Deep, Waking }

        [SerializeField] TextAsset profile;

        // 状態が替わったフレームで 1 回呼ぶ。AvatarRoutine が表情（emotion_zzZ）を出し入れする。
        public UnityEvent Changed = new();
        // Deep に入ったとき（Tick の atDeepNotify が true だったとき）に 1 回呼ぶ。AvatarRoutine が、sleep へ移るか、目を覚ますかを決める。
        public UnityEvent DeepEntered = new();

        public State Current { get; private set; } = State.Awake;
        public bool Dozing => Current == State.Light || Current == State.Deep;
        // zzZ は、Deep で目を閉じきってから出す。Light の Doze レイヤーのクリップは、ウィンク２などを 25 までしか閉じない（Item 88）。
        public string Face => Current == State.Deep && deepFaceShown ? settings.face : null;

        AvatarProfile.Doze settings;
        Animator animator;
        int layer = -1;
        // うとうとし始めるまでの秒（アクティビティの Loop が続いた秒の合計で数える）。負なら、この回はうとうとしない。
        float startAt = -1f;
        float elapsed;
        float deepAt;
        float stateTime;
        bool deepFaceShown;
        float blendOut = 0.15f;
        // CrossFade の長さ。VRSuya の Animator Controller の表情の遷移（0.5 秒前後）に合わせる。
        const float FadeSeconds = 0.5f;
        // WakeUp の長さ（VRSuya_Suyasuya_Animation_*_WakeUp.anim は 3.1 秒）。
        const float WakeSeconds = 3.1f;

        public void Setup(GameObject avatar)
        {
            settings = AvatarProfile.Parse(profile.text).doze;
            animator = avatar.GetComponent<Animator>();
            layer = settings.Has ? animator.GetLayerIndex(AnimatorBuilderNames.DozeLayerName) : -1;
            if (layer >= 0) animator.SetLayerWeight(layer, 0f);
            Debug.Log($"[AvatarDoze] レイヤー {layer}（確率 {settings.chance:P0}、開始 {settings.startMin}〜{settings.startMax} 倍、目を閉じるまで {settings.deepMinMinutes}〜{settings.deepMaxMinutes} 分）");
        }

        // アクティビティに入ったとき（引き直したとき）に呼ぶ。durationSeconds はそのアクティビティの長さ。
        public void Plan(bool allowed, float durationSeconds)
        {
            Wake();
            elapsed = 0f;
            startAt = layer >= 0 && allowed && UnityEngine.Random.value < settings.chance ? durationSeconds * UnityEngine.Random.Range(settings.startMin, settings.startMax) : -1f;
            if (startAt >= 0f) Debug.Log($"[AvatarDoze] この回は {startAt:F0} 秒（長さ {durationSeconds:F0} 秒の {startAt / durationSeconds:P0}）でうとうとする");
        }

        // 会話の無い間（Sleep のモード）に毎フレーム呼ぶ。loop は、座っているアクティビティの Loop の間か。
        // atDeepNotify が true なら、Deep に入ったときに DeepEntered を呼ぶ（phone と work。AvatarRoutine がその先を決める）。
        public void Tick(float deltaTime, bool loop, bool allowed, bool atDeepNotify)
        {
            if (layer < 0) return;
            switch (Current)
            {
                case State.Awake:
                    if (startAt < 0f || !loop) return;
                    elapsed += deltaTime;
                    if (elapsed >= startAt && allowed) Enter(State.Light);
                    break;
                case State.Light:
                    stateTime += deltaTime;
                    if (stateTime < deepAt) break;
                    Enter(State.Deep);
                    if (atDeepNotify) DeepEntered.Invoke();
                    break;
            }
        }

        // Waking は Tick ではなくここで進める。会話で Sleep のモードを出ると AvatarRoutine.Update が Tick を呼ばなくなり、WakeUp が最後まで進まないため。
        // Doze レイヤーの weight は、起きている間は 0 にしておき、WakeUp が終わってから 0.15 秒で 0 に下げる（VRSuya の FX レイヤーの
        // WakeUp → Idle の遷移と同じ長さ）。WakeUp の最後のキーは、ウィンク２などが目を閉じた値（100）で、Write Defaults がオフの
        // Empty はその値を書き続ける（目が閉じたままになる）。VRSuya は Write Defaults がオンの Idle で既定値に戻しているが、
        // このプロジェクトでは AFK Facial レイヤー（phone の表情のクリップ）も同じ BlendShape を動かすので、Write Defaults がオンの
        // Empty を置くと、その値を既定値で上書きしかねない。そのため Empty は変えず、weight で Doze レイヤーの影響を消す。
        const float BlendOutSeconds = 0.15f;
        void Update()
        {
            if (layer < 0) return;
            // Deep の CrossFade（FadeSeconds）が終わってから zzZ を出す。測定では、Deep に入ってからウィンク２が 99 になるまで 0.47 秒
            // かかる。先に出すと、VRMFaceExpressionProxy の smoothTime（0.2 秒）で zzZ だけが先に出きる。
            if (Current == State.Deep && !deepFaceShown)
            {
                stateTime += Time.deltaTime;
                if (stateTime < FadeSeconds) return;
                deepFaceShown = true;
                Changed.Invoke();
                return;
            }
            if (Current != State.Waking) return;
            stateTime += Time.deltaTime;
            if (stateTime < WakeSeconds) return;
            var w = 1f - (stateTime - WakeSeconds) / blendOut;
            animator.SetLayerWeight(layer, Mathf.Max(0f, w));
            if (w > 0f) return;
            animator.Play("Empty", layer);
            Current = State.Awake;
            Debug.Log("[AvatarDoze] 起きた");
        }

        // 話しかけられたとき、アクティビティが終わるとき、集中に入るときに呼ぶ。強さに合わせた WakeUp を再生してから、表情を戻す。
        // gentle が true なら、WakeUp のクリップを再生せず、Doze レイヤーの weight を FadeSeconds で 0 に下げる。会話の応答や、
        // sleep への移行を、WakeUp の 3.1 秒（目を閉じたまま立ち上がる）で遅らせないため。
        public void Wake(bool gentle = false)
        {
            // 予定だけがある（うとうとが始まる前の）ときも、話しかけられたら予定を消す。残すと、会話のあとにうとうとが始まる。
            startAt = -1f;
            if (!Dozing) return;
            var deep = Current == State.Deep;
            // zzZ が消えるまでは、目を閉じておく（SleepMark）。
            var hold = deepFaceShown ? SleepMark.FadeSeconds : 0f;
            deepFaceShown = false;
            Current = State.Waking;
            stateTime = gentle ? WakeSeconds - hold : 0f;
            blendOut = gentle ? FadeSeconds : BlendOutSeconds;
            if (!gentle) animator.CrossFadeInFixedTime(deep ? AnimatorBuilderNames.WakeDeep : AnimatorBuilderNames.WakeLight, FadeSeconds, layer);
            Debug.Log($"[AvatarDoze] 起こす（{(deep ? "100" : "50")}{(gentle ? "、WakeUp を使わず weight を下げる" : "")}）");
            Changed.Invoke();
        }

        void Enter(State next)
        {
            Current = next;
            stateTime = 0f;
            if (next == State.Light)
            {
                deepAt = UnityEngine.Random.Range(settings.deepMinMinutes, Mathf.Max(settings.deepMinMinutes, settings.deepMaxMinutes)) * 60f;
                animator.SetLayerWeight(layer, 1f);
                animator.CrossFadeInFixedTime(AnimatorBuilderNames.DozeLight, FadeSeconds, layer);
                Debug.Log($"[AvatarDoze] うとうとし始めた（50）。{deepAt:F0} 秒後に目を閉じる");
            }
            else
            {
                animator.CrossFadeInFixedTime(AnimatorBuilderNames.DozeDeep, FadeSeconds, layer);
                Debug.Log("[AvatarDoze] 目を閉じた（100）");
                return;
            }
            Changed.Invoke();
        }
    }
}
