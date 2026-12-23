#!/usr/bin/env python3
"""実機でしか動作が分からないコードと、それが動いている信号（DeviceHealth.cs の [Health] の行）を対応させる。

  device-health.py check
      CI で使う。実機でしか動作が分からないファイルに、対応する信号が無ければ失敗する。
  device-health.py report [--ref origin/main]
      ローカルマシンで使う。オーナーの実機で最後に開いたビルドの信号と、実機でまだ動いていない変更を Sentry のログから出す。
      終了コードは、0 = 問題なし、1 = 動いていない信号がある、2 = 実機で未確認の変更がある、3 = 集計できなかった。
  device-health.py wake <状態のファイル> [--ref origin/main]
      オートメーションの precheck で使う。report の結果に、まだ知らせていない問題があるときだけ、内容を出して 0 で終わる。
"""
import argparse, datetime, fnmatch, json, pathlib, re, subprocess, sys

ROOT = pathlib.Path(__file__).resolve().parents[3]
APP = "app/Assets/SrdCompanion/"
HEALTH = APP + "Runtime/DeviceHealth.cs"

# 信号の名前と、信号が来ないときに使えるまま残る経路（ファイルと、そこにある名前）。経路を消す変更は check で止まる。
# None は、代わりの経路が無いもの。
SIGNALS = {
    "microphone": (APP + "Plugins/iOS/SrdSpeech.swift", "func useProvenInput"),
    "speechRecognition": None,
    "voiceOutput": None,
    "stereoDisplay": (APP + "Runtime/SrdDisplaySwitch.cs", "void Release("),
}

# 実機でしか動作が分からないファイルと、動いていれば来る信号。文字列は、信号を付けない理由。
FILES = {
    APP + "Plugins/iOS/SrdInputUnit.swift": ["microphone"],
    APP + "Plugins/iOS/SrdSpeech.swift": ["microphone", "speechRecognition"],
    APP + "Plugins/iOS/SpeechPipeline.swift": ["speechRecognition"],
    APP + "Plugins/iOS/SrdEcho.swift": ["speechRecognition"],
    APP + "Plugins/iOS/SrdApm.mm": ["speechRecognition"],
    APP + "Plugins/iOS/SrdEchoJudge.mm": ["speechRecognition"],
    APP + "Plugins/iOS/SrdScreenDisplay.mm": ["stereoDisplay"],
    APP + "Plugins/iOS/SrdSound.swift": "観測のログだけに使う",
    APP + "Plugins/iOS/SrdBackchannel.mm": "相槌だけに使い、止まっても会話は続く",
    APP + "Plugins/iOS/SrdAlert.mm": "接続の失敗を知らせるときだけ使う",
    APP + "Plugins/iOS/SrdLaunchReason.mm": "ログだけに使う",
    APP + "Plugins/iOS/SrdNativeLog.mm": "ログだけに使う",
    APP + "Plugins/iOS/SrdScreenLog.mm": "ログだけに使う",
    APP + "Plugins/iOS/SrdSentryFlush.mm": "ログだけに使う。止まれば信号の行も届かず、report が「信号の行が無い」と出す",
    APP + "Runtime/SpeechAnalyzerListener.cs": ["microphone", "speechRecognition", "voiceOutput"],
    APP + "Runtime/ReplyEchoReference.cs": ["speechRecognition"],
    APP + "Runtime/ReplyEchoMatcher.cs": ["speechRecognition"],
    APP + "Runtime/SrdDisplaySwitch.cs": ["stereoDisplay"],
    APP + "Runtime/SrdViewSpaceFit.cs": ["stereoDisplay"],
    APP + "Runtime/AvatarLookAt.cs": ["stereoDisplay"],
    APP + "Runtime/CompanionScreen.cs": "ネイティブは、接続の失敗のアラートを出すときだけ呼ぶ",
    APP + "Runtime/ProactiveSpeech.cs": ["stereoDisplay"],
    APP + "Runtime/SentryFlushOnBackground.cs": "SrdSentryFlush.mm と同じ",
    APP + "Runtime/StartupLog.cs": "ログだけに使う",
    APP + "Runtime/DeviceHealth.cs": ["microphone", "speechRecognition", "voiceOutput", "stereoDisplay"],
}
# 上の表に加えて、どの信号にも影響する設定。
SHARED = ["app/Packages/manifest.json", APP + "Editor/XcodePostprocess.cs", APP + "Editor/ProjectConfig.cs", "app/ProjectSettings/*"]

START = re.compile(r"^\[App\] start .*\((\d+)\) \S+\s+([0-9a-f]{7})")
LINE = re.compile(r"^\[Health\] (\w+)=(ok|ng) .*\((\d+)\) \S+\s+([0-9a-f]{7})")
# DeviceHealth が microphone の結果を出すまでの 10 秒と、Sentry の SDK がログを送るまでの 5 秒に、余裕を足した値。
SETTLE = datetime.timedelta(minutes=3)


def git(*args):
    return subprocess.run(["git", "-C", str(ROOT), *args], check=True, capture_output=True, text=True).stdout


def device_only():
    """実機の機能を呼ぶファイルを、コードから探す。表への書き忘れを見つけるため、表は使わない。"""
    for path in git("ls-files", APP + "Plugins/iOS", APP + "Runtime").split("\n"):
        if path.endswith((".swift", ".mm", ".m", ".h")):
            yield path
        elif path.endswith(".cs") and re.search(r'DllImport\("__Internal"\)|using SRD\.', (ROOT / path).read_text()):
            yield path


def check():
    problems = []
    found = set(device_only())
    health = (ROOT / HEALTH).read_text()
    names = set(re.findall(r'Name = "(\w+)"', health))
    if names != set(SIGNALS):
        problems.append(f"{HEALTH} の信号 {sorted(names)} と、SIGNALS {sorted(SIGNALS)} が違う")
    for path in sorted(found - set(FILES)):
        problems.append(f"{path} は実機でしか動作が分からないが、動いていることを示す信号が FILES に無い。信号を選ぶか、DeviceHealth.cs に足す")
    for path, signals in FILES.items():
        if not (ROOT / path).exists():
            problems.append(f"FILES の {path} が無い")
        for name in signals if isinstance(signals, list) else []:
            if name not in SIGNALS:
                problems.append(f"{path} の信号 {name} が SIGNALS に無い")
    for name, fallback in SIGNALS.items():
        if fallback and fallback[1] not in (ROOT / fallback[0]).read_text():
            problems.append(f"{name} の信号が来ないときの経路 {fallback[1]} が {fallback[0]} に無い")
    for p in problems:
        print(f"::error::{p}")
    if not problems:
        print(f"実機でしか動作が分からない {len(found)} ファイルに、信号か、信号を付けない理由がある")
    return 1 if problems else 0


def logs(text):
    out = subprocess.run(
        ["mise", "exec", "--", "sentry", "log", "list", "tmp-on/srdcompanion-app", "--fresh", "--json",
         "--fields", "timestamp,message", "--period", "14d", "--limit", "1000", "--query", f'message:"{text}"'],
        cwd=ROOT, check=True, capture_output=True, text=True, timeout=25).stdout
    rows = json.loads(out)
    rows = rows["data"] if isinstance(rows, dict) else rows
    return sorted((datetime.datetime.fromisoformat(r["timestamp"]), r["message"] or "") for r in rows)


def unverified(name, since, ref):
    paths = [p for p, s in FILES.items() if isinstance(s, list) and name in s] + SHARED
    return git("log", "--format=%h %s", f"{since}..{ref}", "--", *paths).splitlines()


def collect(ref):
    """(動いていない信号, 未確認の変更, 表示する行) を返す。"""
    starts = [(at, m) for at, text in logs("[App] start*") if (m := START.match(text))]
    lines = [(at, m) for at, text in logs("[Health]*") if (m := LINE.match(text))]
    if not starts:
        raise RuntimeError("実機の起動の行が、14 日の間に 1 行も無い")
    at, last = starts[-1]
    build, sha = last.groups()
    out = [f"最後に実機で開いたビルド: {build}（{sha}、{at.astimezone():%m-%d %H:%M}）"]
    broken, pending = [], []
    has_health = subprocess.run(["git", "-C", str(ROOT), "cat-file", "-e", f"{sha}:{HEALTH}"], capture_output=True).returncode == 0
    settled = datetime.datetime.now(datetime.timezone.utc) - at > SETTLE
    for name in SIGNALS:
        mine = [(t, m) for t, m in lines if m[1] == name]
        # 前の起動の行を、この起動の結果とみなさない。
        current = [m[2] for t, m in mine if t >= at and m[3] == build]
        verified = [m[4] for t, m in mine if m[2] == "ok"]
        if current and current[-1] == "ng":
            state = "動いていない"
            broken.append(f"{name} {build}")
        elif current:
            state = "動いた"
        elif name == "microphone" and has_health and settled:
            # マイクは、前面にいれば 10 秒で必ず ok か ng が出る。どちらも無いのは、信号を出すコードか送信が動いていない。
            state = "信号の行が無い"
            broken.append(f"{name} {build}")
        else:
            state = "この起動では、使われていないか、まだ結果が無い"
        out.append(f"- {name}: {state}")
        if not verified:
            out.append("  実機で動いたことを確認できたビルドが、まだ無い")
            pending.append(f"{name} なし")
            continue
        commits = unverified(name, verified[-1], ref)
        out += [f"  未確認の変更 {c}" for c in commits]
        pending += [f"{name} {c.split()[0]}" for c in commits]
    return broken, pending, out


def report(ref):
    try:
        broken, pending, out = collect(ref)
    except Exception as e:
        print(f"集計できなかった: {type(e).__name__}: {e}")
        return 3
    print("\n".join(out))
    return 1 if broken else 2 if pending else 0


def wake(path, ref):
    path = pathlib.Path(path)
    state = json.loads(path.read_text()) if path.exists() else {"told": [], "failures": 0}
    try:
        broken, pending, out = collect(ref)
        state["failures"] = 0
    except Exception as e:
        # 一時的な失敗では起こさない。続けば、監視が止まっていることを 1 回知らせる。
        state["failures"] += 1
        path.write_text(json.dumps(state))
        print(f"集計が {state['failures']} 回続けて失敗した: {type(e).__name__}: {e}")
        return 0 if state["failures"] == 3 else 1
    now = [f"broken {b}" for b in broken] + [f"pending {p}" for p in pending]
    fresh = [n for n in now if n not in state["told"]]
    # 直ったあとに同じ問題が起きたら、また知らせるよう、いまある問題だけを残す。
    state["told"] = now
    path.write_text(json.dumps(state))
    print("\n".join(out))
    return 0 if fresh else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("check")
    sub.add_parser("report").add_argument("--ref", default="origin/main")
    w = sub.add_parser("wake")
    w.add_argument("state")
    w.add_argument("--ref", default="origin/main")
    args = parser.parse_args()
    if args.command == "check":
        return check()
    if args.command == "report":
        return report(args.ref)
    return wake(args.state, args.ref)


sys.exit(main())
