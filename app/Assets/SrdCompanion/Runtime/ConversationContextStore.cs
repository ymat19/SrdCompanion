using System.Collections.Generic;
using ChatdollKit;
using ChatdollKit.Dialog;
using ChatdollKit.LLM.AIAvatarKit;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    // アプリを開き直しても前の会話の続きになるよう、バックエンド（AIAvatarKit）の会話の context_id を PlayerPrefs に残し、
    // 次の起動の最初の要求に付ける。ChatdollKit の AIAvatarKitService は context_id をメモリにしか持たない。
    // 付けるのは、ChatdollKit 自身が context_id を持っていない間（起動してから、最初に返事を受け取るまで）だけにする。
    // 要求の customParameters は、ChatdollKit が付ける context_id を上書きするので、毎回付けると、ChatdollKit の context_id と
    // contextTimeout（話さない間に会話を区切る）が効かなくなる。
    // 残す値は、成功した返事のたびに、そのときの context_id で書き直す。バックエンドが知らない context_id を送ったときは、
    // バックエンドが新しい context_id を返すので、それで書き直されて、新しい会話になる。
    public sealed class ConversationContextStore : MonoBehaviour
    {
        const string Key = "SrdCompanion.ContextId";

        AIAvatarKitService service;
        // この起動で、返事の context_id を一度でも受け取ったか。受け取ったあとは ChatdollKit の context_id に任せる。
        bool received;

        void Start()
        {
            service = GetComponent<AIAvatarKitService>();
            var aiAvatar = GetComponent<AIAvatar>();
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

        Dictionary<string, object> Attach(Dictionary<string, object> payloads)
        {
            if (received || !string.IsNullOrEmpty(service.GetContextId())) return payloads;
            var saved = PlayerPrefs.GetString(Key, string.Empty);
            if (string.IsNullOrEmpty(saved)) return payloads;
            payloads ??= new Dictionary<string, object>();
            var parameters = payloads.TryGetValue(service.CustomParameterKey, out var existing) && existing is Dictionary<string, string> d ? d : new Dictionary<string, string>();
            parameters["context_id"] = saved;
            payloads[service.CustomParameterKey] = parameters;
            // context_id は会話の鍵なので、ログには有無と長さだけを出す。
            Debug.Log($"[ConversationContextStore] 前の起動の context_id（{saved.Length} 文字）を要求に付けた");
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
