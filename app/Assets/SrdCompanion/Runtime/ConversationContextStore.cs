using System.Collections.Generic;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.LLM.AIAvatarKit;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    // アプリを開き直しても前の会話の続きになるよう、バックエンド（AIAvatarKit）の会話の context_id を PlayerPrefs に残し、
    // ChatdollKit の AIAvatarKitService が context_id を保持していない間の要求に付ける。AIAvatarKitService は context_id を
    // メモリにしか持たず、contextTimeout（600 秒）で破棄し、返答を取り消した要求（ResponseType が Error）の context_id を残さない。
    // 起動後の最初の要求だけに付けていたときは、10 分以上話さなかったあとに割り込みで返答を取り消し続けると、要求のたびに
    // 新しい会話になり、取り消した発話が AI の会話に入らなかった（ビルド 503、Item 36）。aiavatar は、chat_histories に行の無い
    // context_id を破棄して新しい会話を作るので、取り消した要求の context_id を残しても同じ会話にならない。
    // ChatdollKit が context_id を保持している間は付けない。customParameters は、ChatdollKit が付ける context_id を上書きする。
    // 残す値は、成功した返事のたびに、そのときの context_id で書き直す。バックエンドが知らない context_id を送ったときは、
    // バックエンドが新しい context_id を返すので、それで書き直されて、新しい会話になる。
    public sealed class ConversationContextStore : MonoBehaviour
    {
        const string Key = "SrdCompanion.ContextId";

        AIAvatar aiAvatar;
        AIAvatarKitService service;
        // この起動で、返事の context_id を一度でも受信したか。付けた理由をログに出すためだけに使う。
        bool received;

        void Start()
        {
            service = GetComponent<AIAvatarKitService>();
            aiAvatar = GetComponent<AIAvatar>();
            var dialog = GetComponent<DialogProcessor>();
            // どちらも、前に入っていた処理を残したまま重ねる。OnStreamingEnd は、要求のたびに LLMServiceExtensions から
            // LLM のサービスに入れ直されるので、LLMServiceExtensions の側に入れる。
            var previousPayloads = aiAvatar.GetPayloads;
            aiAvatar.GetPayloads = () => Attach(previousPayloads?.Invoke());
            var previousEnd = dialog.LLMServiceExtensions.OnStreamingEnd;
            dialog.LLMServiceExtensions.OnStreamingEnd = async (text, payloads, llmSession, token) =>
            {
                Save(llmSession.ContextId);
                if (previousEnd != null) await previousEnd(text, payloads, llmSession, token);
            };
        }

        // アプリの合図（"$" で始まる要求）を、利用者の発話と同じ会話の続きとして送る。AIAvatar.Chat は GetPayloads を呼ばないので、
        // context_id を付けずに送ると、contextTimeout のあとは合図のたびに新しい会話になり、Save がその context_id で上書きして、
        // 利用者との会話も続かなくなる。GetPayloads を渡さないのは、利用者の発話にだけ付ける値（TakeRequestMetadata）も入るため。
        public void SendSignal(string signal) => aiAvatar.Chat(signal, Attach(null));

        Dictionary<string, object> Attach(Dictionary<string, object> payloads)
        {
            if (!string.IsNullOrEmpty(service.GetContextId())) return payloads;
            var saved = PlayerPrefs.GetString(Key, string.Empty);
            if (string.IsNullOrEmpty(saved)) return payloads;
            payloads ??= new Dictionary<string, object>();
            var parameters = payloads.TryGetValue(service.CustomParameterKey, out var existing) && existing is Dictionary<string, string> d ? d : new Dictionary<string, string>();
            parameters["context_id"] = saved;
            payloads[service.CustomParameterKey] = parameters;
            // context_id は会話の鍵なので、ログには有無と長さだけを出す。
            Debug.Log($"[ConversationContextStore] 保存した context_id（{saved.Length} 文字）を要求に付けた（{(received ? "ChatdollKit の context_id が空になったあと" : "起動してから、返事を受信する前")}）");
            return payloads;
        }

        void Save(string contextId)
        {
            if (string.IsNullOrEmpty(contextId)) return;
            received = true;
            var same = PlayerPrefs.GetString(Key, string.Empty) == contextId;
            if (same) return;
            PlayerPrefs.SetString(Key, contextId);
            PlayerPrefs.Save();
            Debug.Log($"[ConversationContextStore] 返事の context_id（{contextId.Length} 文字）を残した（前の値と違う）");
        }
    }
}
