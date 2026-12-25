# /// script
# requires-python = ">=3.11"
# dependencies = ["numpy", "scipy", "soundfile", "pyloudnorm", "pillow"]
# ///
"""ダンスのモーション、曲、舞台の素材を unitychan-crs（ユニティちゃんライセンス）と OpenGameArt（CC0）からダウンロードし、素材リポジトリの
dance/ に書く。

  uv run tools/audio/dance.py <素材リポジトリの clone>
すでにあるファイルは作り直さない。
"""
import hashlib
import sys
import tempfile
import urllib.parse
from pathlib import Path

import soundfile
from PIL import Image, ImageChops, ImageFilter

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
# 踊る間の紙吹雪。互いに .meta の GUID で参照するので、.meta も一緒に置く。
STAGE = {
    "confetti.fbx": "UnityChanStage/Effects/Confetti/Confetti.fbx",
    "confetti.mat": "UnityChanStage/Effects/Confetti/Confetti.mat",
    "confetti.shader": "UnityChanStage/Effects/Shaders/Confetti.shader",
    "confetti.prefab": "UnityChanStage/Prefabs/Confetti.prefab",
}
# 床の光の円。Luke.RUSTLTD の「4 Summoning Circles」（https://opengameart.org/content/4-summoning-circles、CC0）。
CIRCLE = "https://opengameart.org/sites/default/files/circle6.png"
LOGO = "WebPlayerTemplates/Temp4/license_logo.png"
TEXTURE_META = """fileFormatVersion: 2
guid: {guid}
TextureImporter:
  serializedVersion: 13
  mipmaps:
    enableMipMap: 0
  alphaIsTransparency: 1
  nPOTScale: 0
  textureType: 0
  textureShape: 1
  maxTextureSize: 2048
"""


def url(path: str) -> str:
    return SOURCE + urllib.parse.quote(path)


def glow(source: Path) -> Image.Image:
    """白地に黒い線の円を、白い線とにじんだ光にする。色はマテリアルで付ける。"""
    drawing = Image.open(source).convert("RGBA")
    paper = Image.new("RGBA", drawing.size, "white")
    paper.alpha_composite(drawing)
    line = Image.new("L", (1024, 1024))
    line.paste(ImageChops.invert(paper.convert("L")).resize((900, 900), Image.Resampling.LANCZOS), (62, 62))
    line = line.filter(ImageFilter.MaxFilter(3))
    near = line.filter(ImageFilter.GaussianBlur(5)).point(lambda v: min(255, int(v * 1.3)))
    far = line.filter(ImageFilter.GaussianBlur(22)).point(lambda v: min(255, int(v * 0.9)))
    light = Image.new("RGBA", line.size, "white")
    light.putalpha(ImageChops.lighter(line, ImageChops.add(near, far)))
    return light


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
        for name, path in STAGE.items():
            out = target / name
            if out.exists():
                continue
            out.write_bytes(download(url(path), cache).read_bytes())
            out.with_name(out.name + ".meta").write_bytes(download(url(path + ".meta"), cache).read_bytes())
            print(out.name)
        circle = target / "circle.png"
        if not circle.exists():
            glow(download(CIRCLE, cache)).save(circle, optimize=True)
            guid = hashlib.md5(b"SrdCompanion/circle.png").hexdigest()
            # 床を斜めから見るので、線が途切れないようにミップマップと異方性フィルターを使う。
            circle.with_name(circle.name + ".meta").write_text(
                TEXTURE_META.format(guid=guid).replace("enableMipMap: 0", "enableMipMap: 1").replace("  alphaIsTransparency", "  textureSettings:\n    serializedVersion: 2\n    aniso: 8\n    wrapU: 1\n    wrapV: 1\n  alphaIsTransparency"))
            print(circle.name)
        logo = target / "license_logo.png"
        if not logo.exists():
            logo.write_bytes(download(url(LOGO), cache).read_bytes())
            guid = hashlib.md5(b"SrdCompanion/license_logo.png").hexdigest()
            logo.with_name(logo.name + ".meta").write_text(TEXTURE_META.format(guid=guid))
            print(logo.name)


if __name__ == "__main__":
    main()
