// ChatdollKit の AIAvatarKitService の派生（公式の差し込み口: virtual の UpdateContext / ClearContext と、SerializeField の contextTimeout）。
// - 会話の履歴（AIAvatarKit の context_id）を時間で切らず、アプリを再起動しても続ける（バックエンドも context_timeout=0。以前のバックエンドと同じ）
// - 利用者が返事を遮ったことをバックエンドの /interrupted に知らせる（バックエンドは AIAvatarKit の InterruptionContext で、
//   次の発話に「返事のどこまでが聞こえていたか」を添える）
// - /chat の応答が noDataResponseTimeoutSec の間なにも来ずに打ち切ったとき、ChatdollKit は例外にもエラーのログにもせず、
//   返事が空のまま終わる（利用者には何も見えない）。打ち切りを例外にして DialogProcessor の失敗の経路に乗せる
//   （Debug.LogError で Sentry に届き、OnErrorAsync で画面の状態の表示と失敗の顔が出る）。
//   取り消し（遮りなど）で止まったときは意図した終わり方なので、エラーにせず Info で残す
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using ChatdollKit.LLM;
using ChatdollKit.LLM.AIAvatarKit;
using Cysharp.Threading.Tasks;
using Newtonsoft.Json;
using UnityEngine;
using UnityEngine.Networking;

namespace SrdCompanion.Chatdoll
{
    public class CompanionAIAvatarKitService : AIAvatarKitService
    {
        const string ContextIdKey = "srdc.contextId";
        [Tooltip("/interrupted の応答を待つ上限（秒）。次の /chat はこの応答の後に送る")]
        public int interruptedTimeoutSeconds = 3;

        void Awake()
        {
            contextTimeout = int.MaxValue; // 時間では切らない
            contextId = PlayerPrefs.GetString(ContextIdKey, string.Empty);
        }

        public override async UniTask StartStreamingAsync(AIAvatarKitSession aakSession, Dictionary<string, string> customParameters, Dictionary<string, string> customHeaders, bool useFunctions = true, CancellationToken token = default)
        {
            try
            {
                await base.StartStreamingAsync(aakSession, customParameters, customHeaders, useFunctions, token);
            }
            catch (Exception ex) when (token.IsCancellationRequested)
            {
                Debug.Log($"[chat] 返事の受信を取り消した（遮りなど）: {ex.Message}");
                throw;
            }
            var error = NoResponseError(aakSession.ResponseType, noDataResponseTimeoutSec);
            if (error != null) throw error;
        }

        /// <summary>/chat の受信の結果が「応答なしで打ち切り」なら、その失敗を表す例外。それ以外は null</summary>
        public static Exception NoResponseError(ResponseType responseType, float timeoutSeconds) =>
            responseType == ResponseType.Timeout
                ? new TimeoutException($"返事のサーバーから {timeoutSeconds:0} 秒応答が無い")
                : null;

        protected override void UpdateContext(ChatdollKit.LLM.LLMSession llmSession)
        {
            base.UpdateContext(llmSession);
            Save();
        }

        public override void ClearContext()
        {
            base.ClearContext();
            Save();
        }

        void Save()
        {
            PlayerPrefs.SetString(ContextIdKey, contextId ?? string.Empty);
            PlayerPrefs.Save();
        }

        /// <summary>
        /// 返事が遮られたことを知らせる。requestText は遮られた返事への利用者の発話、spokenText はその返事のうち読み上げ終えた文（タグを含む元の文字列。
        /// 何も話す前なら空）。失敗しても会話は続ける（Debug.LogError で Sentry に届く。本文は書かない）
        /// </summary>
        public async UniTask NotifyInterruptedAsync(string requestText, string spokenText, CancellationToken token = default)
        {
            var id = GetContextId();
            if (string.IsNullOrEmpty(id))
            {
                // 最初の返事の context_id を受け取る前に遮った。バックエンドに履歴が無いので知らせる先が無い
                Debug.LogWarning("/interrupted: context_id が無いので送らない");
                return;
            }
            var body = JsonConvert.SerializeObject(new { context_id = id, request_text = requestText, spoken_text = spokenText });
            using var request = new UnityWebRequest(BaseUrl + "/interrupted", "POST")
            {
                uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(body)),
                downloadHandler = new DownloadHandlerBuffer(),
                timeout = interruptedTimeoutSeconds,
            };
            request.SetRequestHeader("Content-Type", "application/json");
            request.SetRequestHeader("Authorization", "Bearer " + ApiKey);
            try
            {
                await request.SendWebRequest().ToUniTask(cancellationToken: token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { } // UniTask は HTTP の失敗を例外にする。結果は下で request.result から出す
            if (request.result != UnityWebRequest.Result.Success)
                Debug.LogError($"/interrupted failed: {request.result} {request.responseCode} {request.error}");
        }
    }
}
