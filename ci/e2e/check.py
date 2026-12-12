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
    checks = {
        "アバターが置かれた": r.get("avatar"),
        "バックエンドにつながった": r.get("connected") or r.get("replies", 0) > 0,
        "返事が最後まで届いた": r.get("replies", 0) >= 1,
        "返事の音声が届いた": r.get("audioBytes", 0) > 48000,
        "返事の声が鳴り始めた": r.get("speechStarts", 0) >= 1,
        "口が動いた": r.get("maxOpenness", 0) > 0.1,
        "音声経路のエラーが無い": r.get("voiceErrors", 0) == 0,
        "サーバーの error が無い": r.get("serverErrors", 0) == 0,
        "切断が無い": r.get("disconnects", 0) == 0,
        "話しかけた文が利用者の吹き出しに出た": r.get("hudUserBubble"),
        "考え中の吹き出しが出た": r.get("hudThinking"),
        "返事がイメリスの吹き出しに出た": r.get("hudReplyBubble"),
        "マイクが待ち受けの表示になった": "mic--idle" in r.get("micStates", []) or "mic--hearing" in r.get("micStates", []),
    }
    ok = all(checks.values())
    if not quiet:
        for k, v in checks.items():
            print(f"  {'OK ' if v else 'NG '} {k}")
        print(f"  avatar={r.get('avatarName')} state={r.get('state')} sent={r.get('sent')} replies={r.get('replies')} "
              f"audioBytes={r.get('audioBytes')} speechStarts={r.get('speechStarts')} maxOpenness={r.get('maxOpenness', 0):.2f}")
        print(f"  statuses: {r.get('statuses')} micStates: {r.get('micStates')}")
        if not (r.get("hudUserBubble") and r.get("hudReplyBubble")):
            print(f"  user bubble: {r.get('hudUserDetail')}")
            print(f"  reply bubble: {r.get('hudReplyDetail')}")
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
