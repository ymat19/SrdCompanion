"""e2e の合否判定。
  report <e2e.json> [--quiet]: アプリの状態（E2eProbe が書く）
  screenshot <png>: 画面にアバターが描かれているか（背景との平均の差）
"""
import json
import sys

def check_report(path, quiet):
    try:
        r = json.load(open(path))
    except Exception as e:  # まだ書かれていない・書きかけ
        if not quiet:
            print(f"report: 読めない ({e})")
        return False
    # 実際の使い方だけを見る（アバターが画面に描かれているかはスクリーンショットで見る）: 話しかけた文と返事が字幕に出て、返事が最後まで届き、声が鳴り始める
    checks = {
        "話しかけた文が利用者の吹き出しに出た": r.get("hudUserBubble"),
        "返事が最後まで届いた": r.get("replies", 0) >= 1,
        "返事の声が鳴り始めた": r.get("speechStarts", 0) >= 1,
        "返事がアバターの吹き出しに出た": r.get("hudReplyBubble"),
    }
    ok = all(checks.values())
    if not quiet:
        for k, v in checks.items():
            print(f"  {'OK ' if v else 'NG '} {k}")
        print(f"  state={r.get('state')} status={r.get('status')} sent={r.get('sent')} replies={r.get('replies')} speechStarts={r.get('speechStarts')}")
        if r.get("problems"):
            print(f"  problems: {r.get('problems')}")
    return ok


def check_screenshot(path):
    from PIL import Image  # pip install pillow

    img = Image.open(path).convert("RGB")
    w, h = img.size
    px = img.load()
    # 背景色: 画面の左右の端（アバターがいない帯）の平均
    edge = [px[x, y] for y in range(h // 4, h * 3 // 4, 4) for x in list(range(0, w // 20, 2)) + list(range(w - w // 20, w, 2))]
    bg = tuple(sum(c[i] for c in edge) / len(edge) for i in range(3))
    # 中央の、背景との差。上 1/4 と下 1/4（マイク・吹き出し）はアプリの UI が出るので見ない
    diffs = []
    for y in range(h // 4, h * 3 // 4, 3):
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
