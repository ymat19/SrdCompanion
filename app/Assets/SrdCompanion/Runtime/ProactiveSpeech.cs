using ChatdollKit;
using ChatdollKit.Dialog;
using UnityEngine;

namespace SrdCompanion
{
    // 利用者の発話が無い間に、キャラが自分から話す（Item 79）。Open-LLM-VTuber の Proactive Speak（AI の状態が IDLE になってから
    // 一定の秒数が経つと合図を送り、返答が終わるたびに数え直す）と、Amica の Amica Life の sleep（最後の入力から一定の秒数が
    // 経つと自発的な動作を止める）に倣う。合図は AIAvatar.Chat("$proactive") で送る。"$" で始まる要求は、ChatdollKit の
    // BackgroundRequestPrefix により、利用者の吹き出しが出ない。バックエンド（server.py の replace_proactive_signal）が、
    // この合図を proactive.md の本文に置き換えて LLM に渡す。
    // 既製品の AIAvatar には、利用者の発話が無い間に話しかける機能が無い（調べた範囲では、Mode の Sleep は動作の切り替えだけ）ので、
    // 数える処理だけを自前にする。
    public sealed class ProactiveSpeech : MonoBehaviour
    {
        // 合図の文字列。server.py の PROACTIVE_SIGNAL と同じ値にする。
        const string Signal = "$proactive";

        [SerializeField] AIAvatar aiAvatar;
        [SerializeField] DialogProcessor dialogProcessor;
        [SerializeField] SpeechAnalyzerListener listener;
        // Idling が続いてから合図を送るまでの秒。伺か（sanajk）の既定値 120 秒。部屋に置くデスクトップマスコットと同じ使い方のため、
        // 配信向けの Open-LLM-VTuber（5 秒）と AITuberKit（30 秒）の値は使わない。
        [SerializeField] float interval = 120f;
        // 最後の利用者の発話からこの秒が経ったら、合図を送らない。ChatdollKit の LLMServiceBase.contextTimeout（600 秒）。
        [SerializeField] float sleepAfter = 600f;

        // Idling になった時刻（Idling でない間は、毎フレーム現在の時刻に更新して、Idling になった時点から数える）。
        float idleSince;
        float lastUserSpeech;

        void Start()
        {
            idleSince = lastUserSpeech = Time.unscaledTime;
            listener.NativeEventReceived += OnNativeEvent;
            Debug.Log($"[ProactiveSpeech] {interval:F0} 秒の無音で話す。最後の発話から {sleepAfter:F0} 秒で止める");
        }

        void OnDestroy()
        {
            if (listener != null) listener.NativeEventReceived -= OnNativeEvent;
        }

        // 利用者の発話は、SpeechAnalyzer の途中結果（partial）と、話し終えたとみなした文（turn）で見る。空の partial は区切りの合図。
        void OnNativeEvent(SrdSpeechEvent e)
        {
            if ((e.kind != "partial" && e.kind != "turn") || string.IsNullOrEmpty(e.text)) return;
            var wasSleeping = Time.unscaledTime - lastUserSpeech >= sleepAfter;
            lastUserSpeech = idleSince = Time.unscaledTime;
            if (wasSleeping) Debug.Log("[ProactiveSpeech] 利用者が話したので、自発的な発話を再開する");
        }

        void Update()
        {
            var now = Time.unscaledTime;
            if (dialogProcessor.Status != DialogProcessor.DialogStatus.Idling)
            {
                idleSince = now;
                return;
            }
            if (now - idleSince < interval) return;
            idleSince = now;
            if (now - lastUserSpeech >= sleepAfter) return;
            Debug.Log($"[ProactiveSpeech] {interval:F0} 秒の無音が続いたので、合図を送る（最後の発話から {now - lastUserSpeech:F0} 秒）");
            aiAvatar.Chat(Signal);
        }
    }
}
