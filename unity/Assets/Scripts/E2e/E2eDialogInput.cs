// e2e 用のシミュレータ版のシーン（BuildIOS.BuildSimulator が作る E2e.unity）にだけ付く。配信する版のシーンには無い。シミュレータには声を入れられないので、
// ChatdollKit 標準の外部入力（SocketServer、1行1件の ExternalInboundMessage の JSON）で届いた文を会話に渡す。
// 渡し方は ChatdollKit のデモ（AITuberMessageHandler）の dialog/process と同じ（DialogPriorityManager.SetRequest）。
using ChatdollKit.Dialog;
using ChatdollKit.IO;
using ChatdollKit.Network;
using Cysharp.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    [RequireComponent(typeof(SocketServer), typeof(DialogPriorityManager))]
    public class E2eDialogInput : MonoBehaviour
    {
        DialogPriorityManager _dialog;

        void Awake()
        {
            _dialog = GetComponent<DialogPriorityManager>();
            GetComponent<SocketServer>().OnDataReceived += OnMessage;
        }

        UniTask OnMessage(ExternalInboundMessage message)
        {
            if (message.Endpoint == "dialog" && message.Operation == "process")
            {
                Debug.Log($"[e2e] dialog/process ({message.Text?.Length ?? 0} chars)");
                _dialog.SetRequest(message.Text, message.Payloads, message.Priority);
            }
            return UniTask.CompletedTask;
        }
    }
}
