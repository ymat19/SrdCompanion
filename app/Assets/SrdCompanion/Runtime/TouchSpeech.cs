using ChatdollKit;
using ChatdollKit.Dialog;
using UnityEngine;

namespace SrdCompanion
{
    // アバターの頭か体に触れたとき、身振りと表情のあとに、Claude の短い一言も返す（Item 89）。伺か（SSP）と VPet-Simulator が、触れた部位
    // ごとに違う反応を返すのに倣う。台詞は、固定の文の一覧ではなく、ProactiveSpeech と同じ合図（AIAvatar.Chat("$touch_head")）で
    // 送り、server.py の replace_proactive_signal が touch.md の本文に置き換えて、通常の返答と同じ経路で話させる。
    public sealed class TouchSpeech : MonoBehaviour
    {
        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] CompanionScreen screen;
        [SerializeField] AvatarRoutine routine;
        [SerializeField] AvatarTouch touch;
        [SerializeField] ProactiveSpeech proactive;
        [SerializeField] SpeechAnalyzerListener listener;

        void OnEnable()
        {
            touch.Touched += OnTouched;
            listener.NativeEventReceived += OnNativeEvent;
        }

        // 利用者が声で話したら、タッチの返答のために続けていたアクティビティを、いままでどおり出る（ProactiveSpeech が利用者の発話とみなす turn と同じ条件）。
        void OnNativeEvent(SrdSpeechEvent e)
        {
            if (e.kind == "turn" && listener.WordLength(e.text) > 0) routine.ReleaseKeptActivity();
        }

        void OnDisable()
        {
            if (touch != null) touch.Touched -= OnTouched;
            if (listener != null) listener.NativeEventReceived -= OnNativeEvent;
        }

        void OnTouched(bool head, string state)
        {
            // Tap を呼べる状態（Listening、認識中の文なし）と同じだが、送る直前にもう一度見る。
            if (dialogProcessor.Status != DialogProcessor.DialogStatus.Idling) return;
            var signal = (head ? "$touch_head" : "$touch_body") + (state.Length > 0 ? " " + state : "") + (routine != null && routine.Focusing ? " focus=1" : "");
            proactive.NoteUserTouch();
            screen.BeginAvatarMessage();
            routine.KeepActivityForTouchReply();
            aiAvatar.GetComponent<ConversationContextStore>().SendSignal(signal);
            Debug.Log($"[TouchSpeech] 合図を送った: {signal}");
        }
    }
}
