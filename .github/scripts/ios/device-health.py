#!/usr/bin/env python3
"""実機でしか動作が分からないコードと、それが動いている信号（DeviceHealth.cs の [Health] の行）を対応させる。

  device-health.py check
      CI で使う。実機でしか動作が分からないファイルが FILES に無ければ失敗する。
  device-health.py report [--json]
      ローカルマシンで使う。オーナーの実機での信号と、実機でまだ動いていない変更を Sentry のログから出す。
      終了コードは、0 = 問題なし、1 = 動いていない信号がある、2 = 実機で未確認の変更か結果がある、3 = 集計できなかった。
  device-health.py wake <状態のファイル>
      オートメーションの precheck で使う。知らせる問題があるときだけ、内容を出して 0 で終わる。解決していない問題は、
      REMIND の間隔で繰り返し知らせる。
"""
import argparse, concurrent.futures, datetime, fnmatch, json, pathlib, re, subprocess, sys

ROOT = pathlib.Path(__file__).resolve().parents[3]
SELF = ".github/scripts/ios/device-health.py"
APP = "app/Assets/SrdCompanion/"
HEALTH = APP + "Runtime/DeviceHealth.cs"
SCENE = APP + "Editor/SceneBuilder.cs"

# 信号の名前と、オーナーに見せる名前。
SIGNALS = {
    "microphone": "マイク",
    "voiceDetection": "発話の検出",
    "speechRecognition": "音声認識",
    "turnEnd": "発話の区切り",
    "reply": "返答",
    "voiceOutput": "声の再生",
    "speaker": "スピーカーの音",
    "stereoDisplay": "立体表示",
}
# 専用の信号が無いファイルに書く。信号を付けない理由を書く欄は設けない。理由だけで確認の対象から外せてしまうためで、
# 代わりに、変えたら全部の信号を未確認とみなす。
ANY = list(SIGNALS)
HEARING = ["voiceDetection", "speechRecognition", "turnEnd"]

# 実機でしか動作が分からないファイルと、動いていれば来る信号。
FILES = {
    APP + "Plugins/iOS/SrdInputUnit.swift": ["microphone"],
    APP + "Plugins/iOS/SrdSpeech.swift": ["microphone", "speaker", *HEARING],
    APP + "Plugins/iOS/SrdInputObserver.swift": ["microphone"],
    APP + "Plugins/iOS/SrdMicProbe.swift": ANY,
    APP + "Plugins/iOS/SpeechPipeline.swift": ["speechRecognition", "turnEnd"],
    APP + "Plugins/iOS/SrdEcho.swift": HEARING,
    APP + "Plugins/iOS/SrdApm.mm": HEARING,
    APP + "Plugins/iOS/SrdEchoJudge.mm": HEARING,
    APP + "Plugins/iOS/SrdScreenDisplay.mm": ["stereoDisplay"],
    APP + "Plugins/iOS/SrdAlert.mm": ANY,
    APP + "Plugins/iOS/SrdBackchannel.mm": ANY,
    APP + "Plugins/iOS/SrdLaunchReason.mm": ANY,
    APP + "Plugins/iOS/SrdNativeLog.mm": ANY,
    APP + "Plugins/iOS/SrdScreenLog.mm": ANY,
    APP + "Plugins/iOS/SrdSentryFlush.mm": ANY,
    APP + "Plugins/iOS/SrdSound.swift": ANY,
    APP + "Runtime/SpeechAnalyzerListener.cs": ["microphone", "reply", "voiceOutput", "speaker", *HEARING],
    APP + "Runtime/ReplyEchoReference.cs": HEARING,
    APP + "Runtime/ReplyEchoMatcher.cs": HEARING,
    APP + "Runtime/SrdDisplaySwitch.cs": ["stereoDisplay"],
    APP + "Runtime/SrdViewSpaceFit.cs": ["stereoDisplay"],
    APP + "Runtime/AvatarLookAt.cs": ["stereoDisplay"],
    APP + "Runtime/ProactiveSpeech.cs": ["reply", "stereoDisplay"],
    APP + "Runtime/ReportingSpeechSynthesizer.cs": ["voiceOutput", "speaker"],
    APP + "Runtime/CompanionScreen.cs": ["reply", "voiceOutput"],
    APP + "Runtime/ReminderNotifications.cs": ANY,
    APP + "Runtime/SentryFlushOnBackground.cs": ANY,
    APP + "Runtime/StartupLog.cs": ANY,
    HEALTH: ANY,
    "app/Assets/ChatdollKit/*": ANY,
    "app/Packages/manifest.json": ANY,
    APP + "Editor/XcodePostprocess.cs": ANY,
    APP + "Editor/ProjectConfig.cs": ANY,
    "app/ProjectSettings/*": ANY,
}
NATIVE = (".swift", ".mm", ".m", ".c", ".cpp", ".h", ".a")
DEVICE_API = re.compile(r"DllImport\(|using SRD\.|UnityEngine\.iOS|using Unity\.Notifications|AudioSettings\.Mobile|\bUNITY_IOS\b|Display\.displays|\bMicrophone\.(Start|devices)")

WORKFLOW = "ios-testflight.yml"
# asc.py の RUN_NUMBER_OFFSET と同じ。
RUN_NUMBER_OFFSET = 283
# ELF-MN1 をつなぐ端末。ほかの端末の結果を、この端末の確認とみなさない。
TARGET = "iPad"
EXPECTED_METHOD = "RemoteIO"

START = re.compile(r"^\[App\] start .*\((\d+)\) \S+\s+([0-9a-f]{7,}) / .* / (\S+)$")
TAIL = r" / (\S+) / .*\((\d+)\) \S+\s+([0-9a-f]{7,})"
LINE = re.compile(r"^\[Health\] (\w+)=(ok|ng) \[(.*?)\] .*?" + TAIL)
ALIVE = re.compile(r"^\[Health\] alive 前面 (\d+) 秒 .*?" + TAIL)
# DeviceHealth を含まないビルド（684 まで）で、マイクの音が入ったかを読む行。SrdSpeech.swift の reportInputCheck が出す。
CHECK = re.compile(r"inputCheck: .*方式 (\w+)、受け取った音声 ([0-9.]+) 秒、.*最初の音まで (なし|[0-9.]+)")
# 最初の alive の行（前面 15 秒）と、Sentry の SDK がログを送るまでの 5 秒に、余裕を足した値。
SETTLE = datetime.timedelta(minutes=3)
REMIND = {"broken": datetime.timedelta(hours=3), "missing": datetime.timedelta(hours=3), "pending": datetime.timedelta(hours=12)}
FAILURES_BEFORE_WAKE = 3
FAILURES_BETWEEN_WAKES = 36


def run(*command, timeout=20):
    return subprocess.run(command, cwd=ROOT, check=True, capture_output=True, text=True, timeout=timeout).stdout


def git(*args):
    return run("git", *args)


def device_only():
    """実機の機能を呼ぶファイルを、コードから探す。表への書き忘れを見つけるため、表は使わない。"""
    for path in git("ls-files", "app").splitlines():
        if path.endswith(NATIVE):
            yield path
        elif path.endswith(".cs") and "/Editor/" not in path and DEVICE_API.search((ROOT / path).read_text(encoding="utf-8-sig")):
            yield path


def check():
    problems = []
    found = sorted(set(device_only()))
    names = set(re.findall(r'Name = "(\w+)"', (ROOT / HEALTH).read_text()))
    if names != set(SIGNALS):
        problems.append(f"{HEALTH} の信号 {sorted(names)} と、SIGNALS {sorted(SIGNALS)} が違う")
    if "AddComponent<DeviceHealth>()" not in (ROOT / SCENE).read_text():
        problems.append(f"{SCENE} が DeviceHealth をシーンに置いていない")
    for path in found:
        if not any(fnmatch.fnmatch(path, p) for p in FILES):
            problems.append(f"{path} は実機でしか動作が分からないが、動いていることを示す信号が FILES に無い。信号を選ぶか、DeviceHealth.cs に足す")
    for path, signals in FILES.items():
        for name in set(signals) - set(SIGNALS):
            problems.append(f"{path} の信号 {name} が SIGNALS に無い")
        if "*" not in path and not (ROOT / path).exists():
            print(f"::warning::FILES の {path} が無い。削除したなら、FILES からも消す")
    for p in problems:
        print(f"::error::{p}")
    if not problems:
        print(f"実機でしか動作が分からない {len(found)} ファイルに、信号がある")
    return 1 if problems else 0


def logs(text):
    rows = json.loads(run("mise", "exec", "--", "sentry", "log", "list", "tmp-on/srdcompanion-app", "--fresh", "--json",
                          "--fields", "timestamp,message,trace", "--period", "14d", "--limit", "1000", "--query", f'message:"{text}"', timeout=25))
    rows = rows["data"] if isinstance(rows, dict) else rows
    return sorted((datetime.datetime.fromisoformat(r["timestamp"]), r["message"] or "", r["trace"]) for r in rows)


def available_builds():
    """TestFlight で使えるようになったビルド（番号, SHA）。main へのプッシュではなく、アップロードの完了を基準にする。"""
    runs = json.loads(run("gh", "run", "list", "--workflow", WORKFLOW, "--branch", "main", "--status", "success", "--limit", "50",
                          "--json", "number,headSha,displayTitle"))
    return sorted((r["number"] + RUN_NUMBER_OFFSET, r["headSha"]) for r in runs if "アップロードなし" not in r["displayTitle"])


def changes(name, since, until):
    paths = [p for p, s in FILES.items() if name in s]
    return git("log", "--format=%h %s", f"{since}..{until}", "--", *paths).splitlines()


def known(sha):
    return subprocess.run(["git", "cat-file", "-e", f"{sha}^{{commit}}"], cwd=ROOT, capture_output=True).returncode == 0


def collect():
    git("fetch", "-q", "origin", "main")
    if git("diff", "--name-only", "HEAD", "origin/main", "--", SELF):
        raise RuntimeError(f"{SELF} が origin/main と違う。origin/main に更新してから実行する")
    with concurrent.futures.ThreadPoolExecutor() as pool:
        jobs = [pool.submit(logs, q) for q in ("[App] start*", "[Health]*", "*inputCheck: *")]
        builds = pool.submit(available_builds)
        start_rows, health_rows, check_rows = (j.result() for j in jobs)
        builds = builds.result()
    starts, by_trace = [], {}
    for at, text, trace in start_rows:
        if m := START.match(text):
            start = {"at": at, "build": int(m[1]), "sha": m[2], "device": m[3], "trace": trace}
            starts.append(start)
            by_trace[trace] = start
    target_starts = [s for s in starts if s["device"].startswith(TARGET)]
    if not target_starts:
        raise RuntimeError(f"{TARGET} の起動の行が、14 日の間に 1 行も無い")
    rows = []
    for at, text, _ in health_rows:
        if m := LINE.match(text):
            rows.append({"at": at, "name": m[1], "ok": m[2] == "ok", "detail": m[3], "device": m[4], "build": int(m[5]), "sha": m[6]})
    measured = {(r["build"], r["device"]) for r in rows}
    for at, text, trace in check_rows:
        start = by_trace.get(trace)
        if (m := CHECK.search(text)) and start and (start["build"], start["device"]) not in measured:
            detail = f"{m[1]}{'' if m[3] != 'なし' else ' 0 のサンプルだけ' if float(m[2]) > 0 else ' 音声が来ない'}"
            rows.append({"at": at, "name": "microphone", "ok": m[3] != "なし", "detail": detail, **{k: start[k] for k in ("device", "build", "sha")}})
    rows.sort(key=lambda r: r["at"])
    alive = [{"at": at, "seconds": int(m[1]), "device": m[2], "build": int(m[3])} for at, text, _ in health_rows if (m := ALIVE.match(text))]
    return judge(target_starts, starts, rows, alive, builds)


def judge(target_starts, starts, rows, alive, builds):
    opened = target_starts[-1]
    device = opened["device"]
    until = builds[-1] if builds else (opened["build"], opened["sha"])
    # 使えるようになったビルドより新しいビルドを、もう開いていることがある（ワークフローの確認だけが失敗したとき）。
    if opened["build"] > until[0]:
        until = (opened["build"], opened["sha"])
    unopened = [b for b, _ in builds if b > opened["build"]]
    out = [f"{device} で最後に開いたビルド: {opened['build']}（{opened['sha']}、{opened['at'].astimezone():%m-%d %H:%M}）",
           f"TestFlight で使えるビルド: {until[0]}（{until[1][:7]}）" + (f"。まだ開いていないビルドが {len(unopened)} つある" if unopened else "")]
    broken, pending, missing = [], [], []
    seconds = [a["seconds"] for a in alive if a["device"] == device and a["build"] == opened["build"]]
    has_health = known(opened["sha"]) and subprocess.run(["git", "cat-file", "-e", f"{opened['sha']}:{HEALTH}"], cwd=ROOT, capture_output=True).returncode == 0
    if seconds:
        out.append(f"前面にいた時間: 1 回の起動で最長 {max(seconds)} 秒以上")
    elif has_health and datetime.datetime.now(datetime.timezone.utc) - opened["at"] > SETTLE:
        missing.append(opened["build"])
        out.append("DeviceHealth の行が無い。開いてすぐ終了したか、DeviceHealth かログの送信が動いていない。機能が動いていないとは限らないので、変更は戻さない")
    for name, label in SIGNALS.items():
        # 内蔵マイクの経路の結果は、ELF-MN1 の経路の確認にならない。
        mine = [r for r in rows if r["name"] == name and r["device"].startswith(TARGET) and "内蔵" not in r["detail"]]
        good = [r for r in mine if r["ok"] and (name != "microphone" or r["detail"].startswith(EXPECTED_METHOD))]
        last = mine[-1] if mine else None
        # 起動をまたいで、最後の結果を使う。開き直しただけで、動いていない結果が消えないようにする。
        if last and last not in good:
            what = "動いていない" if not last["ok"] else "新しい方式が動かず、前の方式で動いている"
            text = f"{what}（ビルド {last['build']}、{last['detail'] or '詳細なし'}、{last['at'].astimezone():%m-%d %H:%M}）"
            broken.append({"name": name, "label": label, "build": last["build"], "fallback": last["ok"],
                           "fixes": changes(name, last["sha"], until[1]) if known(last["sha"]) else []})
        elif last:
            stops = sum(1 for r in mine if not r["ok"] and r["build"] == last["build"])
            text = f"動いた（ビルド {last['build']}）" + (f"。その前に {stops} 回、動いていない" if stops else "")
        else:
            text = "結果がまだ無い"
        out.append(f"- {name}（{label}）: {text}")
        base = good[-1] if good else None
        if base is None or not known(base["sha"]):
            # 動いたビルドが無いときも、戻す候補を出す。
            older = [s for s in target_starts if s["build"] < (last["build"] if last else opened["build"] + 1) and known(s["sha"])]
            base = older[-1] if older else None
            out.append(f"  動いたことを確認できたビルドが無い。下は、{'前に開いたビルド ' + str(base['build']) + ' からの変更' if base else '出せない'}")
            pending.append(label)
            commits = changes(name, base["sha"], until[1]) if base else []
        else:
            commits = changes(name, base["sha"], until[1])
            if commits:
                pending.append(label)
        out += [f"  未確認の変更 {c}" for c in commits[:15]] + ([f"  ほか {len(commits) - 15} 件"] if len(commits) > 15 else [])
    for other in sorted({s["device"] for s in starts if not s["device"].startswith(TARGET)}):
        for name, label in SIGNALS.items():
            mine = [r for r in rows if r["name"] == name and r["device"] == other]
            if mine and not mine[-1]["ok"]:
                last = mine[-1]
                out.append(f"- {other} の {name}（{label}）: 動いていない（ビルド {last['build']}、{last['detail'] or '詳細なし'}）")
                broken.append({"name": f"{other} {name}", "label": f"{other} の{label}", "build": last["build"], "fallback": False,
                               "fixes": changes(name, last["sha"], until[1]) if known(last["sha"]) else []})
    return {"opened": opened["build"], "available": until[0], "broken": broken, "pending": pending, "missing": missing,
            "notice": notice(broken, pending), "text": "\n".join(out)}


def notice(broken, pending):
    """オーナーにビルドを案内するとき、そのまま書く文。"""
    lines = []
    for b in broken:
        what = "前の方式で動いていた" if b["fallback"] else "動いていなかった"
        lines.append(f"ビルド {b['build']} では{b['label']}が{what}。" + ("そのあとコードを変えたが、直ったかは実機で未確認。" if b["fixes"] else "そのあと、関係するコードは変わっていない。"))
    unverified = [p for p in pending if p not in {b["label"] for b in broken}]
    if unverified:
        lines.append(f"実機で未確認: {'、'.join(unverified)}。")
    return lines


def report(as_json):
    try:
        result = collect()
    except Exception as e:
        print(f"集計できなかった: {type(e).__name__}: {e}", file=sys.stderr if as_json else sys.stdout)
        return 3
    if as_json:
        print(json.dumps(result, ensure_ascii=False))
    else:
        print("\n".join([result["text"], *(["オーナーに案内するときに書く文:"] if result["notice"] else []), *result["notice"]]))
    return 1 if result["broken"] or result["missing"] else 2 if result["pending"] else 0


def wake(path):
    path = pathlib.Path(path)
    state = json.loads(path.read_text()) if path.exists() else {}
    now = datetime.datetime.now(datetime.timezone.utc)
    told = state.get("told", {})
    # 先に失敗を数えて保存する。precheck の制限時間で止められると、あとの処理が実行されないため。
    failures = state.get("failures", 0) + 1
    path.write_text(json.dumps({"told": told, "failures": failures, "last": now.isoformat()}))
    if failures > FAILURES_BEFORE_WAKE and (failures - FAILURES_BEFORE_WAKE - 1) % FAILURES_BETWEEN_WAKES == 0:
        print(f"集計が {failures - 1} 回続けて失敗した。実機の結果を見張れていない。report を実行して原因を直す")
        return 0
    try:
        result = collect()
    except Exception as e:
        print(f"集計できなかった（続けて {failures} 回目）: {type(e).__name__}: {e}")
        return 1
    current = [f"broken {b['name']} {b['build']}" for b in result["broken"]] + [f"missing {b}" for b in result["missing"]]
    # 使えるビルドごとに 1 つにする。コミットごとにすると、頼むビルドがまだ無い時点で知らせてしまう。
    if result["pending"]:
        current.append(f"pending {result['available']}")
    due = [k for k in current if k not in told or now - datetime.datetime.fromisoformat(told[k]) >= REMIND[k.split()[0]]]
    path.write_text(json.dumps({"told": {k: now.isoformat() if k in due else told[k] for k in current}, "failures": 0, "last": now.isoformat()}))
    print("\n".join([result["text"], *result["notice"]]))
    return 0 if due else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("check")
    sub.add_parser("report").add_argument("--json", action="store_true")
    sub.add_parser("wake").add_argument("state")
    args = parser.parse_args()
    return check() if args.command == "check" else report(args.json) if args.command == "report" else wake(args.state)


if __name__ == "__main__":
    sys.exit(main())
