// バックエンドへの WebSocket 接続。受信はメインスレッドで Update から配る。
using System;
using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace SrdCompanion
{
    public class BackendClient : IDisposable
    {
        public event Action<ServerMessage> OnMessage;
        /// <summary>TTS 音声（replyId, 48 kHz モノラル 16bit PCM）</summary>
        public event Action<int, byte[]> OnAudio;
        public event Action<string> OnClosed;

        readonly ConcurrentQueue<Action> _inbox = new ConcurrentQueue<Action>();
        readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        ClientWebSocket _ws;
        CancellationTokenSource _cts;

        public bool IsOpen => _ws != null && _ws.State == WebSocketState.Open;

        public async Task ConnectAsync(Uri wsUri, string token, string endUserId)
        {
            Dispose();
            _cts = new CancellationTokenSource();
            _ws = new ClientWebSocket();
            await _ws.ConnectAsync(wsUri, _cts.Token);
            _ = ReceiveLoop(_ws, _cts.Token);
            await SendAsync(ClientMessages.Hello(token, endUserId));
        }

        public async Task SendAsync(string json)
        {
            if (!IsOpen) return;
            await _sendLock.WaitAsync();
            try
            {
                await _ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, _cts.Token);
            }
            finally
            {
                _sendLock.Release();
            }
        }

        /// <summary>メインスレッドの Update から呼ぶ</summary>
        public void Pump()
        {
            while (_inbox.TryDequeue(out var action)) action();
        }

        async Task ReceiveLoop(ClientWebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[64 * 1024];
            var message = new System.IO.MemoryStream();
            string closeReason = "closed";
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeReason = result.CloseStatusDescription ?? "closed";
                        break;
                    }
                    message.Write(buffer, 0, result.Count);
                    if (!result.EndOfMessage) continue;
                    var bytes = message.ToArray();
                    message.SetLength(0);
                    if (result.MessageType == WebSocketMessageType.Binary)
                    {
                        if (bytes.Length <= Protocol.AudioHeaderBytes) continue;
                        int replyId = BitConverter.ToInt32(bytes, 0); // little-endian（iOS も LE）
                        var pcm = new byte[bytes.Length - Protocol.AudioHeaderBytes];
                        Buffer.BlockCopy(bytes, Protocol.AudioHeaderBytes, pcm, 0, pcm.Length);
                        _inbox.Enqueue(() => OnAudio?.Invoke(replyId, pcm));
                    }
                    else
                    {
                        var msg = ServerMessage.Parse(Encoding.UTF8.GetString(bytes));
                        _inbox.Enqueue(() => OnMessage?.Invoke(msg));
                    }
                }
            }
            catch (Exception e) when (!(e is OperationCanceledException))
            {
                closeReason = e.Message;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            _inbox.Enqueue(() => OnClosed?.Invoke(closeReason));
        }

        public void Dispose()
        {
            _cts?.Cancel();
            try { _ws?.Abort(); } catch { }
            _ws?.Dispose();
            _ws = null;
        }
    }
}
