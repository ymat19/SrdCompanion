using System;
using UnityEngine;
using UnityEngine.Events;

namespace SrdCompanion
{
    // 座っているアクティビティ（work。phone は、スマホを見ている間に目を閉じないよう、うとうとしない）の Loop の途中で、うとうとする（Item 82）。VRSuya の「すやすや〜アニメーション〜」は、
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

        public State Current { get; private set; } = State.Awake;
        public bool Dozing => Current == State.Light || Current == State.Deep;
        public string Face => Dozing ? settings.face : null;

        AvatarProfile.Doze settings;
        Animator animator;
        int layer = -1;
        // うとうとし始めるまでの秒（アクティビティの Loop が続いた秒の合計で数える）。負なら、この回はうとうとしない。
        float startAt = -1f;
        float elapsed;
        float deepAt;
        float stateTime;
        // CrossFade の長さ。VRSuya の Animator Controller の表情の遷移（0.5 秒前後）に合わせる。
        const float FadeSeconds = 0.5f;
        // WakeUp の長さ（VRSuya_Suyasuya_Animation_*_WakeUp.anim は 3.1 秒）。
        const float WakeSeconds = 3.1f;

        public void Setup(GameObject avatar)
        {
            settings = AvatarProfile.Parse(profile.text).doze;
            animator = avatar.GetComponent<Animator>();
            layer = settings.Has ? animator.GetLayerIndex(AnimatorBuilderNames.DozeLayerName) : -1;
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
        public void Tick(float deltaTime, bool loop, bool allowed)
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
                    if (stateTime >= deepAt) Enter(State.Deep);
                    break;
                case State.Waking:
                    stateTime += deltaTime;
                    if (stateTime >= WakeSeconds)
                    {
                        animator.CrossFadeInFixedTime("Empty", FadeSeconds, layer);
                        Current = State.Awake;
                        Debug.Log("[AvatarDoze] 起きた");
                    }
                    break;
            }
        }

        // 話しかけられたとき、アクティビティが終わるとき、集中に入るときに呼ぶ。強さに合わせた WakeUp を再生してから、表情を戻す。
        public void Wake()
        {
            if (!Dozing) return;
            var deep = Current == State.Deep;
            startAt = -1f;
            Current = State.Waking;
            stateTime = 0f;
            animator.CrossFadeInFixedTime(deep ? AnimatorBuilderNames.WakeDeep : AnimatorBuilderNames.WakeLight, FadeSeconds, layer);
            Debug.Log($"[AvatarDoze] 起こす（{(deep ? "100" : "50")}）");
            Changed.Invoke();
        }

        void Enter(State next)
        {
            Current = next;
            stateTime = 0f;
            if (next == State.Light)
            {
                deepAt = UnityEngine.Random.Range(settings.deepMinMinutes, Mathf.Max(settings.deepMinMinutes, settings.deepMaxMinutes)) * 60f;
                animator.CrossFadeInFixedTime(AnimatorBuilderNames.DozeLight, FadeSeconds, layer);
                Debug.Log($"[AvatarDoze] うとうとし始めた（50）。{deepAt:F0} 秒後に目を閉じる");
            }
            else
            {
                animator.CrossFadeInFixedTime(AnimatorBuilderNames.DozeDeep, FadeSeconds, layer);
                Debug.Log("[AvatarDoze] 目を閉じた（100）");
            }
            Changed.Invoke();
        }
    }
}
