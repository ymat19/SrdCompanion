// バックエンドへの WebSocket 接続。受信はメインスレッドで Update から配る。
// ただし TTS 音声は再生が Unity のフレームに左右されないよう、AudioSink へ受信スレッドから直接渡す。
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
        /// <summary>閉じた（理由, サーバーが止まるための正常な切断＝1001 Going Away か）</summary>
        public event Action<string, bool> OnClosed;
        /// <summary>TTS 音声を受信スレッドで直接受け取る先（再生用）。OnAudio より先に呼ぶ</summary>
        public Action<int, byte[]> AudioSink;

        readonly ConcurrentQueue<Action> _inbox = new ConcurrentQueue<Action>();
        readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);
        ClientWebSocket _ws;
        CancellationTokenSource _cts;

        public bool IsOpen => _ws != null && _ws.State == WebSocketState.Open;

        /// <param name="outfits">hello を送るときに読む（接続を待つ間にアバターが置かれるため）</param>
        public async Task ConnectAsync(Uri wsUri, string token, string endUserId, Func<OutfitInfo[]> outfits = null)
        {
            Dispose();
            var cts = new CancellationTokenSource();
            var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            _cts = cts;
            _ws = ws;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await ws.ConnectAsync(wsUri, timeout.Token);
            }
            if (_ws != ws) return; // 待つ間に閉じられた
            _ = ReceiveLoop(ws, cts.Token);
            await SendAsync(ClientMessages.Hello(token, endUserId, outfits?.Invoke()));
        }

        /// <summary>JSON を1件送る。閉じていれば何もしない（例外は投げない）</summary>
        public async Task SendAsync(string json)
        {
            var ws = _ws;
            var cts = _cts;
            if (ws == null || cts == null || ws.State != WebSocketState.Open) return;
            await _sendLock.WaitAsync();
            try
            {
                if (ws.State == WebSocketState.Open)
                    await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(json)), WebSocketMessageType.Text, true, cts.Token);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"送信できない: {e.Message}");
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
            bool goingAway = false;
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        closeReason = result.CloseStatusDescription ?? "closed";
                        goingAway = result.CloseStatus == WebSocketCloseStatus.EndpointUnavailable; // 1001 Going Away
                        // RFC 6455 5.5.1: Close を受けたら Close を返して閉じる（返さないと相手は handshake 未完了で切る）
                        try
                        {
                            using var timeout = new CancellationTokenSource(1000);
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token);
                        }
                        catch (Exception e) when (!ct.IsCancellationRequested)
                        {
                            Debug.LogWarning($"Close を返せない: {e.Message}");
                        }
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
                        try { AudioSink?.Invoke(replyId, pcm); }
                        catch (Exception e) { Debug.LogException(e); }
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
                if (ct.IsCancellationRequested) return;
                closeReason = e.Message;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            _inbox.Enqueue(() => OnClosed?.Invoke(closeReason, goingAway));
        }

        /// <summary>最後のメッセージ（stop）を送ってから閉じる。待たない</summary>
        public void Close(string lastMessage)
        {
            var ws = _ws;
            var cts = _cts;
            _ws = null;
            _cts = null;
            if (ws == null) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    if (ws.State == WebSocketState.Open)
                    {
                        using var timeout = new CancellationTokenSource(1000);
                        await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(lastMessage)), WebSocketMessageType.Text, true, timeout.Token);
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token);
                    }
                }
                catch { }
                finally
                {
                    cts?.Cancel();
                    try { ws.Abort(); } catch { }
                    ws.Dispose();
                }
            });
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
