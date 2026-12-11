"""llm-gateway のテスト。

本物のプラグイン（vendor/）の Client を、偽の claude（native）と偽の上流（Anthropic Messages SSE）で動かし、
Hermes 本体なしでリクエストが OpenAI 互換で通ることを確かめる。外部には繋がない。
"""

import json
import os
import sys
import threading
import urllib.request
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import pytest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import server  # noqa: E402

# プラグインのテストと同じ形の偽 native: 中継（ANTHROPIC_BASE_URL）に Messages 要求を1回送り、stream-json を返す
NATIVE = r'''
import json, os, sys, urllib.request, urllib.error
for line in sys.stdin:
    frame = json.loads(line)
    if frame.get('shouldQuery') is False:
        print(json.dumps({'type': 'result', 'num_turns': 0}), flush=True)
        continue
    break
url = os.environ['ANTHROPIC_BASE_URL'] + '/v1/messages'
try:
    urllib.request.urlopen(urllib.request.Request(url, data=b'{}', headers={'Content-Type': 'application/json'}), timeout=5).read()
except urllib.error.HTTPError:
    pass
print(json.dumps({'type': 'assistant', 'message': {'id': 'first', 'role': 'assistant', 'content': [{'type': 'text', 'text': 'x'}]}}))
print(json.dumps({'type': 'stream_event', 'event': {'type': 'message_stop'}}))
print(json.dumps({'type': 'result', 'subtype': 'success', 'usage': {'input_tokens': 0, 'output_tokens': 0}}))
'''

USAGE = {'input_tokens': 3, 'output_tokens': 5, 'cache_read_input_tokens': 0, 'cache_creation_input_tokens': 0}


class Upstream(BaseHTTPRequestHandler):
    texts = ['<happy>こんにちは', '！</happy>', 'げんき？']

    def log_message(self, *args):
        pass

    def do_POST(self):
        self.rfile.read(int(self.headers['Content-Length']))
        self.send_response(200)
        self.send_header('Content-Type', 'text/event-stream')
        self.end_headers()
        events = [
            {'type': 'message_start', 'message': {'id': 'm1', 'role': 'assistant', 'model': 'haiku', 'content': [], 'usage': USAGE}},
            {'type': 'content_block_start', 'index': 0, 'content_block': {'type': 'text', 'text': ''}},
            *({'type': 'content_block_delta', 'index': 0, 'delta': {'type': 'text_delta', 'text': t}} for t in self.texts),
            {'type': 'content_block_stop', 'index': 0},
            {'type': 'message_delta', 'delta': {'stop_reason': 'end_turn'}, 'usage': USAGE},
            {'type': 'message_stop'},
        ]
        for e in events:
            self.wfile.write(('data: ' + json.dumps(e) + '\n\n').encode())
            self.wfile.flush()


def run(srv):
    t = threading.Thread(target=srv.serve_forever, daemon=True)
    t.start()
    return t


@pytest.fixture
def gateway(tmp_path):
    upstream = ThreadingHTTPServer(('127.0.0.1', 0), Upstream)
    run(upstream)
    native = tmp_path / 'native.py'
    native.write_text(NATIVE)
    client = server.directsdk.Client(
        command=[sys.executable, str(native)],
        env={'PATH': os.defpath, 'HOME': str(tmp_path), 'ANTHROPIC_BASE_URL': f'http://127.0.0.1:{upstream.server_port}'},
    )
    gw = server.serve('127.0.0.1', 0, server.Gateway(client=client, api_key='secret'))
    run(gw)
    yield f'http://127.0.0.1:{gw.server_address[1]}'
    gw.shutdown()
    upstream.shutdown()


def post(url, body, key='secret'):
    req = urllib.request.Request(url + '/v1/chat/completions', data=json.dumps(body).encode(),
                                 headers={'Content-Type': 'application/json', 'Authorization': f'Bearer {key}'})
    return urllib.request.urlopen(req, timeout=30)


MESSAGES = [{'role': 'system', 'content': 'あなたはテスト'}, {'role': 'user', 'content': 'やあ'}]


def test_stream_returns_openai_chunks(gateway):
    # バックエンドの OpenAI クライアントが送る形（プラグインが受け付けないキーは落とす）
    with post(gateway, {'model': 'haiku', 'messages': MESSAGES, 'stream': True, 'max_tokens': 100,
                        'user': 'x', 'presence_penalty': 0}) as r:
        assert r.headers['content-type'] == 'text/event-stream'
        lines = [l for l in r.read().decode().split('\n\n') if l]
    assert lines[-1] == 'data: [DONE]'
    chunks = [json.loads(l.removeprefix('data: ')) for l in lines[:-1]]
    assert all(c['object'] == 'chat.completion.chunk' for c in chunks)
    text = ''.join(c['choices'][0]['delta'].get('content') or '' for c in chunks if c['choices'])
    assert text == '<happy>こんにちは！</happy>げんき？'
    assert any(c['choices'] and c['choices'][0]['finish_reason'] == 'stop' for c in chunks)


def test_non_stream(gateway):
    with post(gateway, {'model': 'haiku', 'messages': MESSAGES}) as r:
        body = json.loads(r.read())
    assert body['choices'][0]['message']['content'] == '<happy>こんにちは！</happy>げんき？'


def test_wrong_key_is_401(gateway):
    with pytest.raises(urllib.error.HTTPError) as e:
        post(gateway, {'model': 'haiku', 'messages': MESSAGES}, key='wrong')
    assert e.value.code == 401


def test_foreign_model_is_rejected(gateway):
    with pytest.raises(urllib.error.HTTPError) as e:
        post(gateway, {'model': 'gpt-4o', 'messages': MESSAGES})
    assert e.value.code in (400, 404)


def test_models_and_health(gateway):
    req = urllib.request.Request(gateway + '/v1/models', headers={'Authorization': 'Bearer secret'})
    assert [m['id'] for m in json.loads(urllib.request.urlopen(req).read())['data']] == ['haiku', 'sonnet', 'opus']
    assert json.loads(urllib.request.urlopen(gateway + '/healthz').read()) == {'ok': True}


def test_filter_request():
    assert server.filter_request({'model': 'm', 'messages': [], 'max_completion_tokens': 9, 'tools': [], 'n': 1}) == \
        {'model': 'm', 'messages': [], 'max_tokens': 9}
