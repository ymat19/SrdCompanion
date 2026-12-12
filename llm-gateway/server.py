"""llm-gateway: OpenAI 互換の /v1/chat/completions を、Hermes の claude-subscription-directsdk の Client で受ける。

1リクエストごとに `claude -p` を新しく起動する（プラグインの動き）。ここは HTTP と SSE の変換だけを受け持つ。
認証は CLAUDE_CODE_OAUTH_TOKEN（`claude setup-token` で発行）を claude に渡す。
compose の内部ネットワークだけに開き、ホストにポートを出さない。
"""

from __future__ import annotations

import hmac
import json
import logging
import os
import sys
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

PLUGIN_DIR = os.environ.get("DIRECTSDK_DIR", os.path.join(os.path.dirname(os.path.abspath(__file__)), "vendor", "claude-subscription-directsdk"))
sys.path.insert(0, PLUGIN_DIR)

import directsdk  # noqa: E402  (プラグインのフラットな読み込み。Hermes 本体なしで動く)

log = logging.getLogger("llm-gateway")

# プラグインが受け付けるキーだけを渡す。それ以外はプラグインが拒否するので、ここで落とす。
ALLOWED_KEYS = ("model", "messages", "stream", "stream_options", "max_tokens", "temperature", "top_p", "stop")
MODELS = ("haiku", "sonnet", "opus")


def filter_request(body: dict) -> dict:
    out = {k: body[k] for k in ALLOWED_KEYS if k in body and body[k] is not None}
    if "max_tokens" not in out and isinstance(body.get("max_completion_tokens"), int):
        out["max_tokens"] = body["max_completion_tokens"]
    if out.get("stream_options") not in (None, {}, {"include_usage": True}, {"include_usage": False}):
        out.pop("stream_options")
    return out


def dump(obj) -> dict:
    if hasattr(obj, "model_dump"):
        return obj.model_dump()
    if isinstance(obj, dict):
        return obj
    return json.loads(json.dumps(obj, default=lambda o: getattr(o, "__dict__", str(o))))


def _has_text(chunk) -> bool:
    try:
        return any((c.get("delta") or {}).get("content") for c in dump(chunk).get("choices") or [])
    except Exception:  # noqa: BLE001
        return False


def error_status(exc: BaseException) -> int:
    if isinstance(exc, directsdk.RequestRejected):
        return 404 if isinstance(exc, directsdk.ClaudeModelNotFound) else 400
    status = getattr(exc, "status_code", None)
    if isinstance(status, int) and 400 <= status < 600:
        return status
    if isinstance(exc, directsdk.ClaudeCodeMissing):
        return 503
    return 502


class Gateway:
    def __init__(self, client=None, api_key: str | None = None):
        self.client = client or directsdk.Client(timeout=float(os.environ.get("LLM_GATEWAY_TIMEOUT", "180")))
        self.api_key = api_key if api_key is not None else os.environ.get("LLM_GATEWAY_API_KEY", "")

    def authorized(self, header: str | None) -> bool:
        if not self.api_key:
            return True
        given = (header or "").removeprefix("Bearer ").strip()
        return hmac.compare_digest(given.encode(), self.api_key.encode())


def make_handler(gw: Gateway):
    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"
        server_version = "llm-gateway"

        def log_message(self, fmt, *args):  # 本文や認証情報は出さない
            log.info("%s %s", self.command, self.path.split("?")[0])

        def _json(self, status: int, payload: dict):
            data = json.dumps(payload, ensure_ascii=False).encode()
            self.send_response(status)
            self.send_header("content-type", "application/json")
            self.send_header("content-length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def _error(self, status: int, message: str, kind: str = "invalid_request_error"):
            self._json(status, {"error": {"message": message, "type": kind, "code": status}})

        def do_GET(self):
            if self.path == "/healthz":
                return self._json(200, {"ok": True})
            if self.path == "/v1/models":
                if not gw.authorized(self.headers.get("authorization")):
                    return self._error(401, "unauthorized", "authentication_error")
                return self._json(200, {"object": "list", "data": [{"id": m, "object": "model", "owned_by": "anthropic"} for m in MODELS]})
            self._error(404, "not found")

        def do_POST(self):
            if self.path != "/v1/chat/completions":
                return self._error(404, "not found")
            if not gw.authorized(self.headers.get("authorization")):
                return self._error(401, "unauthorized", "authentication_error")
            try:
                length = int(self.headers.get("content-length") or 0)
                body = json.loads(self.rfile.read(length) or b"{}")
                if not isinstance(body, dict):
                    raise ValueError("body must be an object")
            except (ValueError, json.JSONDecodeError) as exc:
                return self._error(400, f"bad json: {exc}")
            kwargs = filter_request(body)
            started = time.monotonic()
            if kwargs.get("stream"):
                return self._stream(kwargs, started)
            try:
                result = gw.client.chat.completions.create(**kwargs)
            except Exception as exc:  # noqa: BLE001
                log.warning("request failed: %s", type(exc).__name__)
                return self._error(error_status(exc), str(exc), "upstream_error")
            log.info("completed in %.2fs", time.monotonic() - started)
            self._json(200, dump(result))

        def _stream(self, kwargs: dict, started: float):
            try:
                stream = gw.client.chat.completions.create(**kwargs)
            except Exception as exc:  # noqa: BLE001
                log.warning("request failed: %s", type(exc).__name__)
                return self._error(error_status(exc), str(exc), "upstream_error")
            self.send_response(200)
            self.send_header("content-type", "text/event-stream")
            self.send_header("cache-control", "no-cache")
            self.send_header("connection", "close")
            self.end_headers()
            self.close_connection = True
            first = True
            first_text = True
            try:
                for chunk in stream:
                    if first:
                        first = False
                        log.info("first chunk in %.2fs", time.monotonic() - started)
                    if first_text and _has_text(chunk):
                        # 遅れの切り分け用: 最初のチャンクまでが枠待ちと claude の起動、ここまでが API の応答
                        first_text = False
                        log.info("first text in %.2fs", time.monotonic() - started)
                    self.wfile.write(b"data: " + json.dumps(dump(chunk), ensure_ascii=False).encode() + b"\n\n")
                    self.wfile.flush()
                self.wfile.write(b"data: [DONE]\n\n")
                self.wfile.flush()
                log.info("stream done in %.2fs", time.monotonic() - started)
            except (BrokenPipeError, ConnectionResetError):
                log.info("client went away; cancelling")
            except Exception as exc:  # noqa: BLE001
                # ヘッダーは送り済みなので、SSE のエラーイベントで伝える
                log.warning("stream failed: %s", type(exc).__name__)
                try:
                    payload = {"error": {"message": str(exc), "type": "upstream_error", "code": error_status(exc)}}
                    self.wfile.write(b"data: " + json.dumps(payload, ensure_ascii=False).encode() + b"\n\n")
                    self.wfile.flush()
                except OSError:
                    pass
            finally:
                close = getattr(stream, "close", None)
                if close:
                    close()  # 途中で切られたら claude のプロセスを止める

    return Handler


def serve(host: str = "0.0.0.0", port: int = 8000, gw: Gateway | None = None) -> ThreadingHTTPServer:
    server = ThreadingHTTPServer((host, port), make_handler(gw or Gateway()))
    server.daemon_threads = True
    return server


def main():
    logging.basicConfig(level=os.environ.get("LOG_LEVEL", "INFO"), format="%(asctime)s %(name)s %(levelname)s %(message)s")
    if not os.environ.get("CLAUDE_CODE_OAUTH_TOKEN"):
        log.warning("CLAUDE_CODE_OAUTH_TOKEN が未設定。`claude setup-token` で発行したトークンを渡す")
    server = serve(port=int(os.environ.get("PORT", "8000")))
    log.info("listening on :%s", server.server_address[1])
    threading.Thread(target=server.serve_forever, daemon=True).start()
    try:
        threading.Event().wait()
    except KeyboardInterrupt:
        pass
    finally:
        server.shutdown()


if __name__ == "__main__":
    main()
