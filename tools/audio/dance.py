# /// script
# requires-python = ">=3.11"
# dependencies = ["numpy", "scipy", "soundfile", "pyloudnorm"]
# ///
"""ダンスのモーションと曲を unitychan-crs（ユニティちゃんライセンス）からダウンロードし、素材リポジトリの dance/ に書く。

  uv run tools/audio/dance.py <素材リポジトリの clone>
すでにあるファイルは作り直さない。
"""
import hashlib
import sys
import tempfile
import urllib.parse
from pathlib import Path

import soundfile

from prepare import META, RATE, download, level_out, read_mono

SOURCE = "https://raw.githubusercontent.com/unity3d-jp/unitychan-crs/149acd484bae86c706da05d758a4d64bf817bb34/Assets/"
SONGS = {
    "unite_in_the_sky": "UniteInTheSky/Unite In The Sky (full).mp3",
    "unite_in_the_sky_short": "UniteInTheSky/Unite In The Sky (short).mp3",
}
MODELS = {
    # 3 人分のモーションのうち、部屋の中を移動する距離がいちばん短いもの。
    "dance": "UnityChan/Animations/C86unitychan_001_SAK01_Final.fbx",
    "lipsync": "UniteInTheSky/Animation/LipSync.FBX",
}


def url(path: str) -> str:
    return SOURCE + urllib.parse.quote(path)


def main() -> None:
    target = Path(sys.argv[1]) / "dance"
    target.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory() as folder:
        cache = Path(folder)
        for name, path in SONGS.items():
            out = target / f"{name}.ogg"
            if out.exists():
                continue
            # 始まりと終わりの無音は切らない。切ると、モーションと口の動きが曲とずれる。
            samples = level_out(read_mono(download(url(path), cache)))
            with soundfile.SoundFile(out, "w", RATE, 1, format="OGG", subtype="VORBIS", compression_level=0.4) as file:
                for i in range(0, len(samples), 65536):
                    file.write(samples[i:i + 65536])
            guid = hashlib.md5(f"SrdCompanion/{out.name}".encode()).hexdigest()
            out.with_name(out.name + ".meta").write_text(META.format(guid=guid))
            print(f"{out.name}: {len(samples) / RATE:.2f} 秒")
        for name, path in MODELS.items():
            out = target / f"{name}.fbx"
            if out.exists():
                continue
            out.write_bytes(download(url(path), cache).read_bytes())
            meta = download(url(path + ".meta"), cache).read_text()
            # アプリはルートモーションを使わないので、体の移動を、クリップの姿勢に含める。
            out.with_name(out.name + ".meta").write_text(meta.replace("loopBlendPositionXZ: 0", "loopBlendPositionXZ: 1"))
            print(out.name)


if __name__ == "__main__":
    main()
