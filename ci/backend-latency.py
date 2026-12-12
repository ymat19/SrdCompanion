"""初音声までの時間を計測する（backend.yml の latency ジョブ）。アプリ（ChatdollKit）と同じ順に呼ぶ:
POST /chat（SSE）で最初に声になる文が届いたら、その文を POST /synthesize に送り、WAV を受け取るまで。
使い方: APP_TOKEN=... python ci/backend-latency.py <回数> [backend の URL]。結果は JSON で標準出力に出す。
Aniwaffle の呼び出しは1回につき最初の1文だけ。
"""
import json
import os
import sys
import time
import uuid

import httpx

runs = int(sys.argv[1]) if len(sys.argv) > 1 else 3
base = sys.argv[2] if len(sys.argv) > 2 else "http://127.0.0.1:8080"
headers = {"Authorization": f"Bearer {os.environ['APP_TOKEN']}"}
prompts = ["こんにちは！", "今日はちょっと疲れちゃった。", "好きな食べ物はなに？", "さっきの話の続きをしよう。", "おやすみ！"]
params = {"faces": "Joy,Angry,Sorrow,Fun,Surprised", "animations": "wave,nod", "outfits": "default: いつもの服"}

samples = []
context_id = None
with httpx.Client(timeout=120) as client:
    for i in range(runs):
        sample = {}
        t0 = time.perf_counter()
        first_voice = None
        body = {"type": "start", "session_id": f"latency-{uuid.uuid4()}", "user_id": "latency",
                "text": prompts[i % len(prompts)], "system_prompt_params": params, "context_id": context_id}
        try:
            with client.stream("POST", f"{base}/chat", json=body, headers=headers) as r:
                r.raise_for_status()
                for line in r.iter_lines():
                    if not line.startswith("data:"):
                        continue
                    ev = json.loads(line[5:])
                    context_id = ev.get("context_id") or context_id
                    if ev["type"] == "error":
                        raise RuntimeError(json.dumps(ev.get("metadata"), ensure_ascii=False))
                    if ev["type"] == "chunk" and (ev.get("voice_text") or "").strip() and first_voice is None:
                        first_voice = ev["voice_text"]
                        sample["firstSentenceMs"] = round((time.perf_counter() - t0) * 1000)
            sample["replyMs"] = round((time.perf_counter() - t0) * 1000)
            if first_voice is None:
                raise RuntimeError("声になる文が無い")
            t1 = time.perf_counter()
            r = client.post(f"{base}/synthesize", json={"text": first_voice, "language": "ja-JP"}, headers=headers)
            r.raise_for_status()
            if not r.content.startswith(b"RIFF"):
                raise RuntimeError("WAV ではない")
            sample["ttsMs"] = round((time.perf_counter() - t1) * 1000)
            sample["firstAudioMs"] = sample["firstSentenceMs"] + sample["ttsMs"]
        except Exception as e:
            sample["error"] = str(e)
        samples.append(sample)
        print(f"run {i + 1}/{runs}: {json.dumps(sample, ensure_ascii=False)}", file=sys.stderr)

ok = sorted(s["firstAudioMs"] for s in samples if "firstAudioMs" in s)
print(json.dumps({"runs": runs, "firstAudioMedianMs": ok[len(ok) // 2] if ok else None, "samples": samples}, ensure_ascii=False, indent=2))
sys.exit(0 if ok else 1)
