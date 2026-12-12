"""e2e の合否判定。
  report <e2e.json> [--quiet]: アプリの状態（E2eProbe が書く）
  screenshot <png>: 画面にアバターが描かれているか（背景との平均の差）
"""
import json
import sys

# 画面に出たら失敗とみなす状態表示（アプリ・接続・音声の問題）
ERROR_MARKS = ("読めない", "ビルドに入っていない", "VRM ではない", "エラー", "接続できない", "切断", "失敗", "未対応", "音声:")


def check_report(path, quiet):
    try:
        r = json.load(open(path))
    except Exception as e:  # まだ書かれていない・書きかけ
        if not quiet:
            print(f"report: 読めない ({e})")
        return False
    errors = [s for s in r.get("statuses", []) if any(m in s for m in ERROR_MARKS)]
    checks = {
        "アバターが置かれた": r.get("avatar"),
        "バックエンドにつながった": r.get("connected") or r.get("replies", 0) > 0,
        "返事が最後まで届いた": r.get("replies", 0) >= 1,
        "返事の音声が届いた": r.get("audioBytes", 0) > 48000,
        "返事の声が鳴り始めた": r.get("speechStarts", 0) >= 1,
        "口が動いた": r.get("maxOpenness", 0) > 0.1,
        "エラー表示が無い": not errors,
    }
    ok = all(checks.values())
    if not quiet:
        for k, v in checks.items():
            print(f"  {'OK ' if v else 'NG '} {k}")
        print(f"  avatar={r.get('avatarName')} state={r.get('state')} sent={r.get('sent')} replies={r.get('replies')} "
              f"audioBytes={r.get('audioBytes')} speechStarts={r.get('speechStarts')} maxOpenness={r.get('maxOpenness', 0):.2f}")
        print(f"  statuses: {r.get('statuses')}")
    return ok


def check_screenshot(path):
    from PIL import Image  # pip install pillow

    img = Image.open(path).convert("RGB")
    w, h = img.size
    px = img.load()
    # 背景色: 画面の左右の端（アバターがいない帯）の平均
    edge = [px[x, y] for y in range(h // 4, h * 3 // 4, 4) for x in list(range(0, w // 20, 2)) + list(range(w - w // 20, w, 2))]
    bg = tuple(sum(c[i] for c in edge) / len(edge) for i in range(3))
    # 中央（状態表示の文字が出る上部を除く）の、背景との差
    diffs = []
    for y in range(h // 4, h * 19 // 20, 3):
        for x in range(w // 5, w * 4 // 5, 3):
            c = px[x, y]
            diffs.append(sum(abs(c[i] - bg[i]) for i in range(3)) / 3)
    mean = sum(diffs) / len(diffs)
    share = sum(1 for d in diffs if d > 25) / len(diffs)
    ok = mean > 12 and share > 0.10
    print(f"  {'OK ' if ok else 'NG '} アバターが画面に描かれている（背景 {tuple(round(v) for v in bg)}、中央の平均の差 {mean:.1f}、"
          f"背景と違う画素 {share:.0%}、画面 {w}x{h}）")
    return ok


if __name__ == "__main__":
    kind, path = sys.argv[1], sys.argv[2]
    ok = check_report(path, "--quiet" in sys.argv) if kind == "report" else check_screenshot(path)
    sys.exit(0 if ok else 1)
