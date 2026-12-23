# /// script
# requires-python = ">=3.11"
# dependencies = ["faster-whisper", "numpy", "scipy", "soundfile"]
# ///
"""相槌と、返答を待つ間の一言の音声（Item 94）を合成し、素材リポジトリの interjections/ に書く。

句は app/Assets/SrdCompanion/Interjections.json、声は Voices.json から読む。ANIWAFFLE_API_KEY を環境変数に入れて実行する。
  uv run tools/voice/interjections.py <素材リポジトリの clone> [声の番号 ...]
すでにある音声は作り直さない。作り直すときは、ファイルを消してから実行する。1 句を TAKES 回合成し、認識した文字が句と合うテイクのうち、長さが中央に最も近いものを選ぶ。
"""
import concurrent.futures
import io
import json
import os
import re
import sys
import urllib.request
import uuid
from pathlib import Path

import numpy as np
import soundfile
from faster_whisper import WhisperModel
from scipy.signal import resample_poly

APP = Path(__file__).resolve().parents[2] / "app/Assets/SrdCompanion"
TAKES = 5
# 認識は「んー」を「うーん」、「えーっと」を「えっと」のように書くので、句ごとに許す表記を書く。
ACCEPTED = {
    "un": "う*ん+|ふん|うんうん", "un2": "う*ん+|ふん|うんうん", "unun": "(うん)+|ん+|ううん|(ふん)+", "hee": "へ[えぇ]*", "sokka": "そっか",
    "naruhodo": "なるほど(ね[えぇ]?)?", "nn": "[うんぅ]+", "eeto": "え[えぇ]*っ?と[おぉ]*", "ettone": "え[えぇ]*っ?とね[えぇ]*",
    "soudana": "そうだな[あぁ]*", "etto": "え[えぇ]*っ?と[おぉ]*", "soudana2": "そうだな[あぁ]*", "uunto": "う*ん+っ?とね[えぇ]*", "matte": "ちょっと待ってね", "mousukoshi": "もうちょっと待ってね",
}
MARKS = re.compile(r"[\s。、,.!?！？…・~〜ー－-]")


def synthesize(voice: str, text: str) -> tuple[np.ndarray, int]:
    request = urllib.request.Request(
        "https://jp.aniwaffle.com/v1/audio/speech",
        data=json.dumps({"model": "waffle:0.1-preview", "voice": voice, "input": text, "response_format": "wav"}).encode(),
        headers={"Authorization": "Bearer " + os.environ["ANIWAFFLE_API_KEY"], "Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=30) as response:
        samples, rate = soundfile.read(io.BytesIO(response.read()), always_2d=True)
    return samples[:, 0], rate


def levels(samples: np.ndarray, rate: int) -> np.ndarray:
    """10 ms ごとの RMS（dBFS）。"""
    hop = rate // 100
    frames = samples[: len(samples) // hop * hop].reshape(-1, hop)
    return 20 * np.log10(np.sqrt((frames ** 2).mean(axis=1)) + 1e-6)


def voiced_rms(samples: np.ndarray, rate: int) -> float:
    level = levels(samples, rate)
    hop = rate // 100
    voiced = np.concatenate([samples[i * hop:(i + 1) * hop] for i in np.flatnonzero(level > level.max() - 20)])
    return float(np.sqrt((voiced ** 2).mean()))


def trim(samples: np.ndarray, rate: int) -> np.ndarray:
    """前後の無音を 30 ms だけ残して切り、両端を 10 ms でフェードする。"""
    level = levels(samples, rate)
    sounding = np.flatnonzero(level > level.max() - 40)
    hop = rate // 100
    cut = samples[max(0, (sounding[0] - 3) * hop):(sounding[-1] + 4) * hop].copy()
    ramp = np.linspace(0, 1, hop)
    cut[:hop] *= ramp
    cut[-hop:] *= ramp[::-1]
    return cut


def main() -> None:
    assets = Path(sys.argv[1])
    out = assets / "interjections"
    out.mkdir(exist_ok=True)
    model = WhisperModel("small", device="cpu", compute_type="int8", cpu_threads=4)

    def recognize(samples: np.ndarray, rate: int) -> str:
        silence = np.zeros(8000, "float32")
        audio = np.concatenate([silence, resample_poly(samples, 16000, rate).astype("float32"), silence])
        segments, _ = model.transcribe(audio, language="ja", beam_size=1, without_timestamps=True)
        return MARKS.sub("", "".join(s.text for s in segments))

    phrases = {p["id"]: p["text"] for p in json.loads((APP / "Interjections.json").read_text())["phrases"]}
    for voice in json.loads((APP / "Voices.json").read_text())["voices"]:
        number = voice["id"].rsplit("_", 1)[1]
        if sys.argv[2:] and number not in sys.argv[2:]:
            continue
        # 音量は、その声の試し聞きの音声にそろえる。
        reference = voiced_rms(*soundfile.read(assets / "voices" / voice["sample"]))
        for phrase, text in phrases.items():
            if (out / f"{number}_{phrase}.wav").exists():
                continue
            with concurrent.futures.ThreadPoolExecutor(TAKES) as pool:
                takes = [(trim(s, r), r) for s, r in pool.map(lambda _: synthesize(voice["id"], text), range(TAKES))]
            median = np.median([len(s) for s, _ in takes])
            takes.sort(key=lambda take: abs(len(take[0]) - median))
            chosen = next((t for t in takes if re.fullmatch(ACCEPTED[phrase], recognize(*t))), None)
            if chosen is None:
                raise SystemExit(f"{number}_{phrase}: 認識した文字が句と合うテイクが無い。もう一度実行する")
            write(out / f"{number}_{phrase}.wav", *chosen, reference)


def write(path: Path, samples: np.ndarray, rate: int, reference: float) -> None:
    gain = min(reference / voiced_rms(samples, rate), 0.89 / np.abs(samples).max())
    soundfile.write(path, samples * gain, rate, subtype="PCM_16")
    meta = path.with_name(path.name + ".meta")
    if not meta.exists():
        template = next((path.parent.parent / "voices").glob("*.wav.meta")).read_text()
        meta.write_text(re.sub(r"guid: \w+", "guid: " + uuid.uuid4().hex, template))
    print(f"{path.name} {len(samples) / rate:.2f} 秒", flush=True)


if __name__ == "__main__":
    main()
