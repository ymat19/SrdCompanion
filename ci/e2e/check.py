"""e2e の合否判定。
  report <e2e.json> [--quiet]: アプリの状態（E2eProbe が書く）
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
    # 実際の使い方だけを見る: アバターが出て、話しかけた文と返事が字幕に出て、返事が最後まで届き、声が鳴り始める
    checks = {
        "アバターが置かれた": r.get("avatar"),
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


if __name__ == "__main__":
    sys.exit(0 if check_report(sys.argv[2], "--quiet" in sys.argv) else 1)
