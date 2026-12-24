# /// script
# requires-python = ">=3.11"
# dependencies = ["numpy", "scipy", "soundfile", "pyloudnorm"]
# ///
"""音楽と環境音（Ambience.json）を音源からダウンロードして変換し、素材リポジトリの ambience/ に書く。

  uv run tools/audio/prepare.py <素材リポジトリの clone> [ダウンロードの置き場]
すでにあるファイルは作り直さない。曲は Free Music Archive の HoliznaCC0（CC0）、環境音は Moodist（https://github.com/remvze/moodist）の音源。
"""
import hashlib
import json
import sys
import urllib.request
from concurrent.futures import ProcessPoolExecutor
from pathlib import Path

import numpy as np
import pyloudnorm
import soundfile
from scipy.ndimage import convolve1d, minimum_filter1d
from scipy.signal import resample_poly

LIST = Path(__file__).resolve().parents[2] / "app/Assets/SrdCompanion/Ambience.json"
MUSIC_URL = "https://files.freemusicarchive.org/storage-freemusicarchive-org/tracks/{}.mp3"
SOUND_URL = "https://raw.githubusercontent.com/remvze/moodist/11c0be2200116a3635880d600fd6953899cc51a3/public/sounds/{}.mp3"
RATE = 44100
# 曲と環境音の聞こえる大きさをそろえる値。アプリの音量は、この値を基準に決める（AmbientAudio）。
LOUDNESS = -23.0
PEAK = 0.9
META = """fileFormatVersion: 2
guid: {guid}
AudioImporter:
  externalObjects: {{}}
  serializedVersion: 8
  defaultSettings:
    serializedVersion: 2
    loadType: 2
    sampleRateSetting: 0
    sampleRateOverride: 44100
    compressionFormat: 1
    quality: 0.6
    conversionMode: 0
    preloadAudioData: 1
  platformSettingOverrides: {{}}
  forceToMono: 0
  normalize: 0
  loadInBackground: 0
  ambisonic: 0
  3D: 0
  userData: 
  assetBundleName: 
  assetBundleVariant: 
"""


def download(url: str, folder: Path) -> Path:
    path = folder / url.rsplit("/", 1)[1]
    if not path.exists():
        request = urllib.request.Request(url, headers={"User-Agent": "Mozilla/5.0"})
        with urllib.request.urlopen(request, timeout=60) as response:
            path.write_bytes(response.read())
    return path


def read_mono(path: Path) -> np.ndarray:
    # エコーキャンセルの参照信号が 1ch なので、左右で違う音を鳴らすと、その差を消せない。
    samples, rate = soundfile.read(path, always_2d=True)
    mono = samples.mean(axis=1)
    return resample_poly(mono, RATE // 100, rate // 100) if rate != RATE else mono


def trim_music(samples: np.ndarray) -> np.ndarray:
    heard = np.flatnonzero(np.abs(samples) > 1e-3)
    samples = samples[max(0, heard[0] - RATE // 100):heard[-1] + RATE // 10].copy()
    samples[:RATE // 100] *= np.linspace(0, 1, RATE // 100)
    samples[-RATE:] *= np.linspace(1, 0, RATE)
    return samples


def loop(samples: np.ndarray, seconds: float) -> np.ndarray:
    """終わりを始まりに重ねて、継ぎ目の無いループにする。"""
    count = int(seconds * RATE)
    angle = np.linspace(0, np.pi / 2, count)
    body = samples[:-count].copy()
    body[:count] = samples[:count] * np.sin(angle) + samples[-count:] * np.cos(angle)
    return body


def shuffle_typing(samples: np.ndarray, seconds: float = 75.0) -> np.ndarray:
    """12 秒の打鍵音を、打鍵の間で区切って並べ替える。そのまま繰り返すと、同じ並びが分かるため。"""
    hop = RATE // 100
    level = np.sqrt((samples[: len(samples) // hop * hop].reshape(-1, hop) ** 2).mean(axis=1))
    level = np.convolve(level, np.ones(6) / 6, "same")
    cuts = [0]
    at = 80
    while at < len(level) - 80:
        cuts.append(at + int(level[at:at + 60].argmin()))
        at = cuts[-1] + 80
    cuts.append(len(level))
    parts = [samples[a * hop:b * hop] for a, b in zip(cuts, cuts[1:])]
    random = np.random.default_rng(7)
    fade = np.linspace(0, 1, hop * 2)
    previous, out = 0, parts[0].copy()
    while len(out) < seconds * RATE:
        chosen = int(random.integers(len(parts)))
        if chosen == previous:
            continue
        previous, part = chosen, parts[chosen].copy()
        out[-len(fade):] = out[-len(fade):] * (1 - fade) + part[:len(fade)] * fade
        out = np.concatenate([out, part[len(fade):]])
    return out


def lengthen(samples: np.ndarray, seconds: float = 180.0) -> np.ndarray:
    """20〜30 秒の雨の音を、長さと位置を変えて区切り、つなぎ直す。そのまま繰り返すと、30 分に 60〜90 回、同じ音になるため。
    Freesound の CC0 の長い録音を使わないのは、音量の変化が大きく（中央値から 5〜19 dB）、流し続けると目立つためである。"""
    random = np.random.default_rng(7)
    fade = RATE
    angle = np.linspace(0, np.pi / 2, fade)
    start, out = 0, samples[:4 * RATE].copy()
    while len(out) < seconds * RATE:
        length = int(random.uniform(4, 8) * RATE)
        chosen = int(random.integers(len(samples) - length))
        if abs(chosen - start) < 3 * RATE:
            continue
        start, part = chosen, samples[chosen:chosen + length].copy()
        out[-fade:] = out[-fade:] * np.cos(angle) + part[:fade] * np.sin(angle)
        out = np.concatenate([out, part[fade:]])
    return out


def level_out(samples: np.ndarray) -> np.ndarray:
    """大きさを LOUDNESS にそろえ、薪のはぜる音などの短いピークを、波形を歪ませずに PEAK まで下げる。"""
    samples = samples - samples.mean()
    window = RATE // 100
    kernel = np.hanning(window + 2)[1:-1]
    for _ in range(3):
        samples = samples * 10 ** ((LOUDNESS - pyloudnorm.Meter(RATE).integrated_loudness(samples)) / 20)
        gain = np.minimum(1.0, PEAK / np.maximum(np.abs(samples), 1e-9))
        gain = convolve1d(minimum_filter1d(gain, 2 * window + 1, mode="wrap"), kernel / kernel.sum(), mode="wrap")
        samples = samples * gain
    return samples


def convert(job: tuple[str, dict, Path, Path]) -> str:
    kind, item, source, out = job
    samples = read_mono(source)
    if kind == "music":
        samples = trim_music(samples)
    elif item["id"] == "keyboard":
        samples = loop(shuffle_typing(samples), 0.02)
    else:
        samples = loop(lengthen(samples) if len(samples) < 60 * RATE else samples, 3.0)
    samples = level_out(samples)
    with soundfile.SoundFile(out, "w", RATE, 1, format="OGG", subtype="VORBIS", compression_level=0.4) as file:
        # libsndfile の Vorbis は、長い配列を 1 回で書くと落ちる。
        for i in range(0, len(samples), 65536):
            file.write(samples[i:i + 65536])
    guid = hashlib.md5(f"SrdCompanion/{out.name}".encode()).hexdigest()
    out.with_name(out.name + ".meta").write_text(META.format(guid=guid))
    return f"{out.name}: {len(samples) / RATE:.1f} 秒、{pyloudnorm.Meter(RATE).integrated_loudness(samples):.1f} LUFS、最大 {np.abs(samples).max():.2f}"


def main() -> None:
    target = Path(sys.argv[1]) / "ambience"
    cache = Path(sys.argv[2]) if len(sys.argv) > 2 else target.parent / ".ambience-source"
    target.mkdir(exist_ok=True)
    cache.mkdir(parents=True, exist_ok=True)
    listed = json.loads(LIST.read_text())
    jobs = []
    for kind, items, url in (("music", listed["music"], MUSIC_URL), ("sounds", listed["sounds"], SOUND_URL)):
        for item in items:
            out = target / f"{item['id']}.ogg"
            if not out.exists():
                jobs.append((kind, item, download(url.format(item["source"]), cache), out))
    with ProcessPoolExecutor(4) as pool:
        for line in pool.map(convert, jobs):
            print(line)


if __name__ == "__main__":
    main()
