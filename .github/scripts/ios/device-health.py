#!/usr/bin/env python3
"""実機でしか動作が分からないコードと、それが動いている信号（DeviceHealth.cs の [Health] の行）を対応させる。

  device-health.py check
      CI で使う。実機でしか動作が分からないファイルが FILES に無ければ失敗する。
  device-health.py report [--json] [--backend <URL>]
      ローカルマシンで使う。オーナーの実機での信号と、実機でまだ動いていない変更を Sentry のログから出す。
      終了コードは、0 = 問題なし、1 = 動いていない信号か、オーナーに渡っていないデプロイがある、2 = 実機で未確認の変更か結果がある、3 = 集計できなかった。
  device-health.py wake <状態のファイル> [--backend <URL>]
      オートメーションの precheck で使う。知らせる問題があるときだけ、内容を出して 0 で終わる。解決していない問題は、
      REMIND の間隔で繰り返し知らせる。

--backend には、アプリが接続するバックエンドの URL を渡す。オーナーが話す前に、応答しないことを検出する。
"""
import argparse, concurrent.futures, datetime, fnmatch, http.client, json, os, pathlib, re, shutil, socket, struct, subprocess, sys, tempfile, time, urllib.error, urllib.parse, urllib.request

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
    "turnDelivery": "発話の受け渡し",
    "reply": "返答",
    "voiceOutput": "声の再生",
    "speaker": "スピーカーの音",
    "stereoDisplay": "立体表示",
}
# 専用の信号が無いファイルに書く。信号を付けない理由を書く欄は設けない。理由だけで確認の対象から外せてしまうためで、
# 代わりに、変えたら全部の信号を未確認とみなす。
ANY = list(SIGNALS)
HEARING = ["voiceDetection", "speechRecognition", "turnEnd"]
# 音量が小さいときや周囲がうるさいときも ng になる信号（ELF-MN1 の過去のログで、7 回の起動のうち 1 回）。ng でも「動いていない」とせず、
# 未確認として扱う。アプリの音声が止まった故障は、voiceOutput が検出する。
WEAK = {"speaker"}
# 古いビルドが、動いていても ng にすることがある信号と、その理由。
MISCOUNTED = {"turnDelivery": "物音を発話として数えた", "voiceDetection": "物音か長い発話を数えた"}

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
    APP + "Runtime/SpeechAnalyzerListener.cs": ["microphone", "turnDelivery", "reply", "voiceOutput", "speaker", *HEARING],
    APP + "Runtime/ReplyEchoReference.cs": [*HEARING, "turnDelivery"],
    APP + "Runtime/ReplyEchoMatcher.cs": [*HEARING, "turnDelivery"],
    APP + "Runtime/InterjectionVoice.cs": ["turnDelivery", "voiceOutput", "speaker"],
    APP + "Runtime/WaitingVoice.cs": ["reply", "voiceOutput", "speaker"],
    APP + "Runtime/TouchSpeech.cs": ["reply", "voiceOutput"],
    APP + "Runtime/SrdDisplaySwitch.cs": ["stereoDisplay"],
    APP + "Runtime/SrdViewSpaceFit.cs": ["stereoDisplay"],
    APP + "Runtime/AvatarLookAt.cs": ["stereoDisplay"],
    APP + "Runtime/ProactiveSpeech.cs": ["reply", "stereoDisplay"],
    APP + "Runtime/ReportingSpeechSynthesizer.cs": ["voiceOutput", "speaker"],
    APP + "Runtime/CompanionScreen.cs": ["turnDelivery", "reply", "voiceOutput"],
    APP + "Runtime/ReminderNotifications.cs": ANY,
    APP + "Runtime/SentryFlushOnBackground.cs": ANY,
    APP + "Runtime/StartupLog.cs": ANY,
    HEALTH: ANY,
    "app/Assets/ChatdollKit/*": ANY,
    "app/Packages/manifest.json": ANY,
    SCENE: ANY,
    APP + "Editor/XcodePostprocess.cs": ANY,
    APP + "Editor/ProjectConfig.cs": ANY,
    "app/ProjectSettings/*": ANY,
}
NATIVE = (".swift", ".mm", ".m", ".c", ".cpp", ".h", ".a", ".dylib")
NATIVE_FOLDER = re.compile(r"\.(xcframework|framework|bundle)/")
DEVICE_API = re.compile(r"DllImport\(|using SRD\.|UnityEngine\.iOS|using Unity\.Notifications|AudioSettings\.Mobile|AudioListener\.(volume|pause)|\bUNITY_IOS\b|Display\.displays|\bMicrophone\.(Start|devices)")

WORKFLOW = "ios-testflight.yml"
# asc.py の RUN_NUMBER_OFFSET と同じ。
RUN_NUMBER_OFFSET = 283
# ELF-MN1 をつなぐ端末。ほかの端末の結果を、この端末の確認とみなさない。
TARGET = "iPad"
EXPECTED_METHOD = "RemoteIO"

START = re.compile(r"^\[App\] start .*\((\d+)\) \S+\s+([0-9a-f]{7,}) / .* / (\S+)$")
TAIL = r" / (\S+) / .*\((\d+)\) \S+\s+([0-9a-f]{7,})"
LINE = re.compile(r"^\[Health\] (\w+)=(ok|ng) \[(.*?)\] .*?" + TAIL)
FIRST_ALIVE_SECONDS = 15
ALIVE = re.compile(r"^\[Health\] alive (前面) (\d+) 秒 microphone=(\w+) .*?" + TAIL)
# DeviceHealth を含まないビルド（684 まで）で、マイクの音が入ったかを読む行。SrdSpeech.swift の reportInputCheck が出す。
CHECK = re.compile(r"inputCheck: .*方式 (\w+)、受け取った音声 ([0-9.]+) 秒、.*最初の音まで (なし|[0-9.]+)")
# 最初の alive の行（前面 15 秒）と、Sentry の SDK がログを送るまでの 5 秒に、余裕を足した値。
SETTLE = datetime.timedelta(minutes=3)
REMIND = {"broken": datetime.timedelta(hours=3), "missing": datetime.timedelta(hours=3), "deploy": datetime.timedelta(hours=3), "failed": datetime.timedelta(hours=3), "pending": datetime.timedelta(hours=12),
          # 直ったあとも残るので、1 件につき 1 回だけ知らせる。
          "unstable": datetime.timedelta.max, "startup": datetime.timedelta.max, "stopped": datetime.timedelta.max}
# SrdDev に渡せなかった知らせを、やり直す間隔。見張りのたびにやり直すと、利用の上限で止まっている間、同じ依頼がチャットにたまる。
RETRY = datetime.timedelta(minutes=15)
UNDELIVERED = {"dispatch_failed", "skipped_precheck", "skipped_missed", "skipped_unavailable", "skipped_needs_interactive_auth"}
# バックエンドのデプロイでは、コンテナを入れ替える約 7 秒の間だけ応答が無い。返答に行を付けるゲートも待つので、長くしない。
BACKEND_SECONDS = 9
# 2026-12-23 までに成功した 20 回のうち 19 回は、キューの待ちを含めて 77 分以内に終わった。
DEPLOY_WAIT = datetime.timedelta(minutes=90)
FAILURES_BEFORE_WAKE = 3
# 声の経路が、これだけの間 ELF-MN1 に戻らなければ、「ELF-MN1 から出ていない」とする。音を戻す操作の途中では、数秒だけ変わる（699 では 6 秒）。
ROUTE_SETTLE = datetime.timedelta(minutes=1)
PERIOD = datetime.timedelta(days=14)
# Sentry の検索が 1 回に返す行数の上限。
PAGE = 1000
READS = 3
# 普段の遅れは 60〜80 秒だった。これを超えると、開いたばかりのビルドを「まだ動かしていない」と集計しうる。
INGESTION_LIMIT_SECONDS = 600
MARK = "【実機の自動集計】"
UNREACHABLE = "バックエンドに、このマシンから接続できない: {}。アプリも、返答を受け取れない。ホスト、コンテナ、ネットワークを調べる"
UNABLE = "バックエンドに接続はできるが、返答を出せない: {}。ネットワークではなく、ホストで動くコンテナを調べる"
# App Store Connect の結果を使い回す時間と、読めないときに前の結果を使い続ける時間。
BUILDS_FRESH = datetime.timedelta(minutes=15)
BUILDS_LIMIT = datetime.timedelta(hours=1)
STARTUP = "バックエンドの起動時の確認が失敗した: {}。起動し直すまで残る結果なので、いま返答が動くかは、返答の結果とバックエンドのログで判断する"
# 返答の本文が「直った」と書いていても、読む人が、実機の結果と区別できるようにする。
CLOSE = "「直った」とあっても、実機の結果はこの行だけ。"
# Item の --note は 200 文字までで、SrdDev の書く文と、この行の両方を入れる。
LINE_LIMIT = 115
MIC_UNVERIFIED = "マイクも未確認。"


def run(*command, timeout=20, env=None):
    return subprocess.run(command, cwd=ROOT, check=True, capture_output=True, text=True, timeout=timeout, env=env).stdout


def git(*args):
    return run("git", *args)


def device_only():
    """実機の機能を呼ぶファイルを、コードから探す。表への書き忘れを見つけるため、表は使わない。"""
    for path in git("ls-files", "app").splitlines():
        if path.endswith(NATIVE) or NATIVE_FOLDER.search(path):
            yield path
        elif path.endswith(".cs") and "/Editor/" not in path and DEVICE_API.search((ROOT / path).read_text(encoding="utf-8-sig")):
            yield path


def check():
    problems = []
    found = sorted(set(device_only()))
    names = set(re.findall(r'Name = "(\w+)"', (ROOT / HEALTH).read_text()))
    if names != set(SIGNALS):
        problems.append(f"{HEALTH} の信号 {sorted(names)} と、SIGNALS {sorted(SIGNALS)} が違う")
    if not re.search(r"^(?!\s*//).*AddComponent<DeviceHealth>\(\)", (ROOT / SCENE).read_text(), re.M):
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


def fetch(text, since, until):
    """text に一致する行を、Sentry から全部読む。

    `sentry log list` を使わないのは、100 行ずつのページが欠けても、終了コード 0 で返し、全部を読んだかを出力しないため（2026-12-23 に
    45 回中 3 回欠けた）。期間を固定するのは、読んでいる間に新しい行が来ると、ページの境目がずれるため。"""
    fields = ("dataset=logs", "field=sentry.item_id", "field=timestamp", "field=timestamp_precise", "field=message", "field=trace", f"per_page={PAGE}",
              f"start={since:%Y-%m-%dT%H:%M:%S}", f"end={until:%Y-%m-%dT%H:%M:%S}", "utc=true", "sort=-timestamp",
              "sampling=HIGHEST_ACCURACY", f'query=project:srdcompanion-app message:"{text}"')
    command = ["mise", "exec", "--", "sentry", "api", "organizations/tmp-on/events/"] + [x for f in fields for x in ("-f", f)]
    rows, page = {}, None
    offset = 0
    while page is None or len(page) >= PAGE:
        answer = json.loads(run(*command, "-f", f"cursor=0:{offset}:0", timeout=12, env={**os.environ, "SENTRY_NO_CACHE": "1"}))
        meta, page = answer["meta"], answer["data"]
        if meta.get("dataScanned") != "full":
            raise RuntimeError(f"Sentry が、ログの一部しか読んでいない（dataScanned={meta.get('dataScanned')}）")
        delay = (meta.get("ingestion") or {}).get("delaySeconds")
        if delay is None or delay > INGESTION_LIMIT_SECONDS:
            raise RuntimeError(f"Sentry が、新しいログをまだ検索に出していない（遅れ {delay} 秒）")
        rows.update({r["sentry.item_id"]: [r["timestamp_precise"], r["message"] or "", r["trace"]] for r in page})
        offset += len(page)
    return rows


def read_rows(path, since, until):
    """前に読んだ行。壊れたファイルで集計が止まり続けないよう、読めなければ、まだ 1 行も読んでいないとみなす。"""
    try:
        return {k: v for k, v in json.loads(path.read_text()).items() if since.timestamp() * 1e9 < v[0] < until.timestamp() * 1e9}
    except (OSError, ValueError, AttributeError, TypeError, LookupError):
        return {}


def replace(path, value):
    """書き込みの途中で止められても、壊れたファイルを残さない。"""
    with tempfile.NamedTemporaryFile("w", dir=path.parent, delete=False) as f:
        json.dump(value, f, ensure_ascii=False)
    os.replace(f.name, path)


def logs(text, until=None):
    """同じ検索を 2 回行い、2 回の結果と、前に読んだ行が一致するまで繰り返す。欠けたまま集計すると、動いていない結果が消えるため。"""
    path = pathlib.Path(git("rev-parse", "--path-format=absolute", "--git-common-dir").strip()) / "device-health" / (re.sub(r"\W", "", text) + ".json")
    problem = None
    for _ in range(READS):
        # 検索の期間は秒までしか指定できないので、いまの秒の行も入るようにする。
        end = until or datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(seconds=1)
        since = datetime.datetime.now(datetime.timezone.utc) - PERIOD
        # 境目の行は、検索の期間から先に外れることがある。
        known_rows = read_rows(path, since + datetime.timedelta(days=1), end - datetime.timedelta(seconds=1))
        try:
            with concurrent.futures.ThreadPoolExecutor() as pool:
                first, second = pool.map(fetch, (text, text), (since, since), (end, end))
        except (RuntimeError, ValueError, KeyError, subprocess.SubprocessError) as e:
            problem = e
            continue
        if first.keys() == second.keys() and known_rows.keys() <= first.keys():
            path.parent.mkdir(exist_ok=True)
            replace(path, first)
            return [(datetime.datetime.fromtimestamp(at / 1e9, datetime.timezone.utc), message, trace) for at, message, trace in sorted(first.values())]
        problem = RuntimeError(f"{text} の検索の結果が欠けている（{len(first)} 行と {len(second)} 行、前に読んだ行のうち {len(known_rows.keys() - first.keys())} 行が無い）")
    raise problem


def deploys():
    """main の ios-testflight の run を、古い順に返す。"""
    runs = json.loads(run("gh", "run", "list", "--workflow", WORKFLOW, "--branch", "main", "--limit", "200",
                          "--json", "number,headSha,displayTitle,status,conclusion,createdAt"))
    return sorted((r for r in runs if "アップロードなし" not in r["displayTitle"]), key=lambda r: r["number"])


def finished_builds(runs):
    """デプロイが成功したビルド（番号, SHA）。main へのプッシュではなく、アップロードの完了を基準にする。"""
    return [(r["number"] + RUN_NUMBER_OFFSET, r["headSha"]) for r in runs if r["conclusion"] == "success"]


def print_usable_builds():
    """App Store Connect で、期限切れでないビルドの番号を出す。PyJWT とシークレットを付けて、usable_builds が別のプロセスで呼ぶ。"""
    import jwt
    now = int(time.time())
    token = jwt.encode({"iss": os.environ["ASC_ISSUER_ID"], "iat": now, "exp": now + 300, "aud": "appstoreconnect-v1"},
                       os.environ["ASC_KEY_P8"], algorithm="ES256", headers={"kid": os.environ["ASC_KEY_ID"], "typ": "JWT"})

    def get(path, **params):
        request = urllib.request.Request(f"https://api.appstoreconnect.apple.com/v1/{path}?{urllib.parse.urlencode(params)}", headers={"Authorization": f"Bearer {token}"})
        with urllib.request.urlopen(request, timeout=8) as response:
            return json.load(response)["data"]

    bundle = re.search(r"^BUNDLE_ID=(.+)$", (ROOT / ".github/scripts/ios/config.env").read_text(), re.M)[1]
    app = get("apps", **{"filter[bundleId]": bundle})[0]["id"]
    builds = [b["attributes"] for b in get("builds", **{"filter[app]": app, "sort": "-uploadedDate", "limit": 200, "fields[builds]": "version,expired,processingState"})]
    print(json.dumps([int(b["version"]) for b in builds if b["processingState"] == "VALID" and not b["expired"]]))
    return 0


def read_usable_builds():
    refs = dict(re.findall(r"^(ASC_\w+)=(op://\S+)$", (ROOT / "secrets.op.env").read_text(), re.M))
    token = (pathlib.Path.home() / ".config/op/srdcompanion-service-account-token").read_text().strip()
    # op run は、環境変数の op:// の参照を値に替えて、コマンドにだけ渡す。値は、このプロセスにもファイルにも残らない。
    return json.loads(run("mise", "exec", "--", "op", "run", "--", "uv", "run", "-q", "--no-project", "--no-python-downloads",
                          "--with-requirements", ".github/scripts/ios/asc-requirements.txt", "python", "-I", SELF, "usable-builds",
                          timeout=20, env={**os.environ, **refs, "OP_SERVICE_ACCOUNT_TOKEN": token}))


def usable_builds(newest):
    """TestFlight で使えるビルドの番号。成功した run だけで判断すると、不具合のために期限切れにしたビルドを、最新として案内する。

    毎回読まないのは、1Password の読み取りに 1 日 1,000 回の上限があり、見張りだけで 288 回動くため。新しいビルドが増えたら、すぐ読む。"""
    path = pathlib.Path(git("rev-parse", "--path-format=absolute", "--git-common-dir").strip()) / "device-health" / "builds.json"
    now = datetime.datetime.now(datetime.timezone.utc)
    try:
        saved = json.loads(path.read_text())
        age, builds = now - datetime.datetime.fromisoformat(saved["at"]), {int(b) for b in saved["usable"]}
        known_newest = saved["newest"] == newest
    except (OSError, ValueError, AttributeError, TypeError, LookupError):
        age, builds, known_newest = datetime.timedelta.max, set(), False
    if known_newest and age < BUILDS_FRESH:
        return builds
    try:
        builds = set(read_usable_builds())
    except (OSError, ValueError, subprocess.SubprocessError) as e:
        if known_newest and age < BUILDS_LIMIT:
            return builds
        raise RuntimeError(f"App Store Connect から、期限切れのビルドを読めない（{type(e).__name__}）") from None
    path.parent.mkdir(exist_ok=True)
    replace(path, {"at": now.isoformat(), "newest": newest, "usable": sorted(builds)})
    return builds


def stuck_deploys(runs):
    """最後に成功したあとの run。失敗があるか、最後の run が成功せずに終わったか、DEPLOY_WAIT たっても次の成功が無ければ、修正が
    オーナーに渡っていない。"""
    after = []
    for r in runs:
        after = [] if r["conclusion"] == "success" else [*after, r]
    ended = [r for r in after if r["status"] == "completed"]
    failed = [r for r in ended if r["conclusion"] != "cancelled"]
    late = after and datetime.datetime.now(datetime.timezone.utc) - datetime.datetime.fromisoformat(after[0]["createdAt"]) >= DEPLOY_WAIT
    return after if failed or late or (after and after[-1] in ended) else []


def changes(name, since, until):
    paths = [p for p, s in FILES.items() if name in s]
    return git("log", "--format=%h %s", f"{since}..{until}", "--", *paths).splitlines()


def without_signal(since, until):
    """アプリの変更のうち、どの信号でも動作を確認できないもの。"""
    everything = git("log", "--format=%h %s", f"{since}..{until}", "--", "app").splitlines()
    signalled = set(git("log", "--format=%h %s", f"{since}..{until}", "--", *FILES).splitlines())
    return [c for c in everything if c not in signalled]


def backend_changes(since):
    """バックエンドはアプリのビルドと別にデプロイされるので、返答が動いた時刻より後のコミットを未確認とする。"""
    return git("log", "origin/main", f"--since={since.isoformat()}", "--format=%h %s", "--", "backend").splitlines()


def last_address(host, port=None):
    """port があれば、host の IPv4 アドレスを引いて保存する。無ければ、前に保存したアドレスを返す。"""
    path = pathlib.Path(git("rev-parse", "--path-format=absolute", "--git-common-dir").strip()) / "device-health" / "backend.json"
    try:
        if port:
            path.parent.mkdir(exist_ok=True)
            replace(path, {host: socket.getaddrinfo(host, port, socket.AF_INET)[0][4][0]})
        return json.loads(path.read_text())[host]
    except (OSError, ValueError, LookupError, TypeError):
        return None


def keeps_name(host, address):
    """address のホストが、いまも host の名前に答えるか。mDNS の問い合わせを、そのホストに直接送る。

    getaddrinfo をやり直すだけにしないのは、avahi が、1 度失敗した名前をしばらく「無い」と返し続け、リトライがすべて失敗するため。"""
    query = struct.pack(">6H", 0, 0, 1, 0, 0, 0) + b"".join(bytes([len(x)]) + x.encode() for x in host.split(".")) + struct.pack(">B2H", 0, 1, 1)
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.settimeout(1)
        for _ in range(3):
            try:
                s.sendto(query, (address, 5353))
                answer, (sender, _) = s.recvfrom(9000)
            except OSError:
                continue
            if sender == address and len(answer) >= 12 and struct.unpack(">6H", answer[:12])[3]:
                return True
    return False


def backend_state(url):
    """バックエンドがいま返答できないことを示す文と、起動時の確認で失敗した項目を返す。どちらも、無ければ None。

    ホストの中から調べないのは、名前だけが消えた障害（2026-12-24）が見えないため。/health の status で判断しないのは、起動時の確認の
    結果が残り、そのあと返答が動いていても error のままになるため。いまの状態は、応答と、relay に接続できるかだけに出る。

    このマシンで名前が引けないだけなら障害としない。ホストが前と同じ名前に答えるかを直接確かめ、答えればアドレスで接続する。"""
    if not url:
        return None, None
    target, address = urllib.parse.urlsplit(url), None
    until = time.monotonic() + BACKEND_SECONDS
    while True:
        try:
            with urllib.request.urlopen(url.rstrip("/") + "/health", timeout=5) as response:
                answer = json.load(response)
            if not address:
                last_address(target.hostname, target.port or target.scheme)
            # 値には例外の内容が入ることがあるので、名前だけを出す。
            failed = [k for k, v in answer.items() if k not in ("status", "revision") and v not in ("ok", "disabled", "checking")]
            if answer["app_token"] != "ok":
                down = UNABLE.format("APP_TOKEN が無く、要求をすべて拒否する")
            elif answer["claude"].startswith("unreachable"):
                down = UNABLE.format("api が relay に接続できない")
            else:
                return None, f"{'、'.join(failed)} {str(answer.get('revision'))[:7]}" if failed else None
        except urllib.error.HTTPError as e:
            down = UNABLE.format(f"/health が HTTP {e.code} を返す")
        except (ValueError, LookupError, AttributeError, TypeError, http.client.HTTPException, ConnectionResetError) as e:
            down = UNABLE.format(f"/health の応答を読めない（{type(e).__name__}）")
        except OSError as e:
            cause = getattr(e, "reason", e)
            if isinstance(cause, socket.gaierror) and not address and (address := last_address(target.hostname)) and keeps_name(target.hostname, address):
                url = target._replace(netloc=f"{address}:{target.port}" if target.port else address).geturl()
                continue
            down = UNREACHABLE.format("ホストの名前が見つからない" if isinstance(cause, socket.gaierror) else type(cause).__name__)
        if time.monotonic() >= until:
            return down, None
        time.sleep(3)


def alive_limit(sha):
    """ビルドの DeviceHealth が、前面にいる間に alive を出す間隔の上限。この値が無いビルド（713 より前）は、間隔が延び続ける。"""
    if not known(sha):
        return None
    source = subprocess.run(["git", "show", f"{sha}:{HEALTH}"], cwd=ROOT, capture_output=True, text=True).stdout
    m = re.search(r"MaxAliveIntervalSeconds = (\d+)", source)
    return int(m[1]) if m else None


def cut_off(last, limit, now):
    """前面にいたまま、次の alive が来るはずの時刻を過ぎたか。アプリは、前面でなくなるときにも alive を出す。"""
    if last["closed"] is None:
        # どちらの alive かを書かないビルドでは、決まった秒数（15、30、60、…）の行を、前面にいる間の行とみなす。
        closed = not any(abs(last["seconds"] - FIRST_ALIVE_SECONDS * 2 ** k) <= 2 for k in range(20))
    else:
        closed = last["closed"]
    gap = max(FIRST_ALIVE_SECONDS, min(last["seconds"], limit or last["seconds"]))
    # アプリは、フレームが遅れた時間を、前面にいた時間に数えない。
    return not closed and now - last["at"] > datetime.timedelta(seconds=gap * 1.05) + SETTLE


def known(sha):
    return subprocess.run(["git", "cat-file", "-e", f"{sha}^{{commit}}"], cwd=ROOT, capture_output=True).returncode == 0


def collect(backend=None):
    git("fetch", "-q", "origin", "main")
    if git("diff", "--name-only", "HEAD", "origin/main", "--", SELF):
        raise RuntimeError(f"{SELF} が origin/main と違う。origin/main に更新してから実行する")
    with concurrent.futures.ThreadPoolExecutor() as pool:
        jobs = [pool.submit(logs, q) for q in ("[App] start*", "[Health]*")]
        runs, state = pool.submit(deploys), pool.submit(backend_state, backend)
        start_rows, health_rows = (j.result() for j in jobs)
        runs, (down, startup) = runs.result(), state.result()
    # inputCheck の行は、マイクが 0 のサンプルだけの間、1 時間に 200 行ほど増える。DeviceHealth を含むビルドを開いたあとは使わないので、読まない。
    measured_at = next((at for at, text, _ in health_rows if (m := LINE.match(text) or ALIVE.match(text)) and m[4].startswith(TARGET)), None)
    check_rows = logs("*inputCheck: *", measured_at)
    starts, by_trace = [], {}
    for at, text, trace in start_rows:
        if m := START.match(text):
            start = {"at": at, "build": int(m[1]), "sha": m[2], "device": m[3], "trace": trace}
            starts.append(start)
            by_trace[trace] = start
    # 起動の行が、同じ起動の [Health] の行より遅れて検索に出ることがある。その間に「まだ動かしていない」と集計しない。
    for at, text, trace in health_rows:
        m = LINE.match(text) or ALIVE.match(text)
        if m and not any(s["build"] == int(m[5]) and s["device"] == m[4] for s in starts):
            starts.append({"at": at, "build": int(m[5]), "sha": m[6], "device": m[4], "trace": trace})
    starts.sort(key=lambda s: s["at"])
    target_starts = [s for s in starts if s["device"].startswith(TARGET)]
    if not target_starts:
        raise RuntimeError(f"{TARGET} の起動の行が、14 日の間に 1 行も無い")
    # デプロイの確認が終わる前に開いたビルドを、期限切れとみなさないよう、開いたビルドも含めた最大の番号で読み直しを判断する。
    usable = usable_builds(max(b for b, _ in [*finished_builds(runs), (target_starts[-1]["build"], "")]))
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
    alive = [{"at": at, "seconds": int(m[2]), "microphone": m[3], "device": m[4], "build": int(m[5]),
              "closed": {"background": True, "foreground": False}.get((re.search(r" app=(\w+)", text) or [None, None])[1])} for at, text, _ in health_rows if (m := ALIVE.match(text))]
    for r in rows:
        r["place"] = place(r)
        # 文字数を出さない古いビルドの「発話の受け渡し」は、会話を始めないのが正しい発話も数える。「発話の検出」は、物音からの短い認識と、
        # 検出した長い発話も数える（どちらも 708 で確かめた）。
        r["weak"] = not r["ok"] and (r["name"] in WEAK or r["name"] in MISCOUNTED and not re.search("文字|モデル", r["detail"]))
    return judge(target_starts, starts, rows, alive, runs, usable, down, startup)


def place(row):
    """結果を分ける単位。iPad でも、内蔵マイクやイヤホンの経路の結果は、ELF-MN1 の結果と混ぜない。"""
    route = next((x for x in ("内蔵", "ほか") if x in row["detail"].split()), "")
    if not row["device"].startswith(TARGET) or not route or row["name"] == "stereoDisplay":
        return TARGET if row["device"].startswith(TARGET) else row["device"]
    return f"{row['device']}（{'内蔵マイク' if route == '内蔵' else 'ELF-MN1 以外の機器'}）"


def judge(target_starts, starts, rows, alive, runs, usable, down, startup):
    finished = finished_builds(runs)
    builds = [b for b in finished if b[0] in usable]
    opened = target_starts[-1]
    device = opened["device"]
    until = builds[-1] if builds else (opened["build"], opened["sha"])
    # 使えるようになったビルドより新しいビルドを、もう開いていることがある（ワークフローの確認だけが失敗したとき）。
    if opened["build"] > until[0]:
        until = (opened["build"], opened["sha"])
    unopened = [b for b, _ in builds if b > opened["build"]]
    withdrawn = [str(b) for b, _ in finished if b > until[0]]
    # 使えるビルドがどれも開いたビルドより古く、開いたビルドも期限切れなら、「TestFlight の最新」と書かない。
    expired = until[0] not in usable
    out = [f"{device} で最後に開いたビルド: {opened['build']}（{opened['sha']}、{opened['at'].astimezone():%m-%d %H:%M}）",
           (f"iPad にある {until[0]} は、期限切れになっている。TestFlight で使える最新のビルドは、{builds[-1][0] if builds else '無い'}" if expired else f"TestFlight で使えるビルド: {until[0]}（{until[1][:7]}）") + (f"。まだ開いていないビルドが {len(unopened)} つある" if unopened else "")]
    if withdrawn:
        out.append(f"{'、'.join(withdrawn)} は、期限切れにしたか処理中なので、TestFlight で使えない。そこで加わった変更も、オーナーは使えない")
    broken, pending, missing = [], [], []
    if down:
        out.append(down)
        broken.append({"name": "backend", "label": "バックエンド", "build": 0, "fallback": False, "fixes": []})
    if startup:
        out.append(STARTUP.format(startup))
    stuck = stuck_deploys(runs)
    if stuck:
        waiting = sum(1 for r in stuck if r["status"] != "completed")
        cancelled = sum(1 for r in stuck if r["conclusion"] == "cancelled")
        out.append(f"そのあとの {len(stuck)} 回のデプロイは、失敗 {len(stuck) - waiting - cancelled} 回、取り消し {cancelled} 回、待ちか実行中 {waiting} 回（最後は {stuck[-1]['headSha'][:7]}）。その修正は、オーナーが使えない")
    has_health = known(opened["sha"]) and subprocess.run(["git", "cat-file", "-e", f"{opened['sha']}:{HEALTH}"], cwd=ROOT, capture_output=True).returncode == 0
    # 最後に開いてからの行だけを見る。同じビルドを前に開いたときの行で判断すると、開き直して固まったことが分からない。
    since = [a for a in alive if a["device"] == device and a["build"] == opened["build"] and a["at"] >= opened["at"]]
    closed = since[-1] if since else None
    now_at = datetime.datetime.now(datetime.timezone.utc)
    latest = [r for r in rows if r["device"] == device and r["build"] == opened["build"] and r["at"] >= opened["at"]]
    limit, stopped_at = alive_limit(opened["sha"]), None
    silent = has_health and (not closed or closed["microphone"] != "ok")
    if not closed:
        if has_health and now_at - opened["at"] > SETTLE:
            missing.append(opened["build"])
            what = f"DeviceHealth の行が、{len(latest)} 行のあと途切れている" if latest else "DeviceHealth の行が無い"
            out.append(f"最後に開いてから、{what}。固まったか、すぐ終了したか、DeviceHealth かログの送信が動いていない。機能が動いていないとは限らないので、変更は戻さない")
    else:
        out.append(f"最後に開いてから、前面にいた時間: {closed['seconds']} 秒以上")
        if has_health and cut_off(closed, limit, now_at):
            stopped_at = closed["at"]
            out.append(f"前面にいたまま、{stopped_at.astimezone():%m-%d %H:%M} のあとの行が無い。アプリが落ちたか固まったか、iPad の電源かネットワークが切れた")
        if silent:
            out.append("最後に開いたときは、マイクに音が入っていることを確認する前に閉じたか、音が入っていない")
    # アプリは、経路が変わるたびにマイクの結果を出し直す。最後の経路が ELF-MN1 でなければ、声は ELF-MN1 から出ていない。
    # マイク以外の結果を ELF-MN1 に戻ったことにだけ使うのは、音を戻す操作の途中の数秒に返答が来ても、そのあとに出し直されないため。
    # ELF-MN1 をつながずに使っている間と、途中で外したあとは、故障としない。それを書かないビルドでは、立体表示の結果があり、
    # 内蔵の経路でないことで判断する。
    routed = [r for r in latest if r["name"] != "stereoDisplay" and ("ELF-MN1" in r["detail"].split() or r["name"] == "microphone" and {"内蔵", "ほか"} & set(r["detail"].split()))]
    away = next((r for i, r in enumerate(routed) if all(x["place"] != TARGET for x in routed[i:])), None)
    lost = bool(away and now_at - away["at"] >= ROUTE_SETTLE and "接続なし" not in routed[-1]["detail"].split()
                and (limit or "ほか" in routed[-1]["detail"].split()) and any(r["name"] == "stereoDisplay" for r in latest))
    if lost:
        out.append(f"声が ELF-MN1 から出ていない（{away['at'].astimezone():%H:%M:%S} から、{away['detail']}）。下の結果のうち、ELF-MN1 で動いたものは、その前のもの")
        broken.append({"name": "voiceRoute", "label": "声の経路", "build": opened["build"], "fallback": False, "fixes": changes("microphone", opened["sha"], until[1]) if known(opened["sha"]) else []})
    elif away:
        out.append(f"最後の音声の経路は、ELF-MN1 ではない（{away['at'].astimezone():%H:%M:%S} から、{routed[-1]['detail']}）")
    sounded = lost and any(r["name"] == "microphone" and r["ok"] for r in routed[routed.index(away):])
    results, unstable = {}, []
    for name, label in SIGNALS.items():
        mine = [r for r in rows if r["name"] == name and r["place"] == TARGET]
        good = [r for r in mine if r["ok"] and (name != "microphone" or r["detail"].startswith(EXPECTED_METHOD))]
        last = mine[-1] if mine else None
        # 起動をまたいで、最後の結果を使う。開き直しただけで、動いていない結果が消えないようにする。
        weak = last and last["weak"]
        now = last if last and last["build"] == until[0] and not weak and not (name == "microphone" and last["ok"] and silent) else None
        if name == "reply" and now and now["ok"] and (down or backend_changes(now["at"])):
            now = None
        # 別の経路で音が入ったなら、前の経路で 0 だった結果を、いまの故障として出さない。
        moved = name == "microphone" and sounded or lost and name in ("voiceOutput", "speaker")
        if moved and now and (now["ok"] or name == "microphone"):
            now = None
        stopped = sum(1 for r in mine if not r["ok"] and not r["weak"] and last and r["build"] == last["build"])
        earlier = [r for r in mine if r["build"] < until[0] and not r["weak"]]
        previous = [r for r in earlier if r["build"] == earlier[-1]["build"]]
        if last and last["ok"] and stopped:
            unstable.append(f"{name} {last['build']} {[r for r in mine if not r['ok'] and not r['weak']][-1]['at']:%Y-%m-%dT%H:%M:%S}")
        results[name] = {"state": "unverified" if not now else "ng" if not now["ok"] else "ok" if now in good else "fallback",
                         # 同じビルドで、動いたときと動かなかったときがある。
                         "unstable": bool(last and last["build"] == until[0] and last["ok"] and stopped),
                         "before": previous[-1]["build"] if any(not r["ok"] for r in previous) else None,
                         # 前のビルドで、いまも動いていないのか、動かないときがあっただけなのか。
                         "before_how": "動かなかった" if not any(r["ok"] for r in previous) else "動かないときがあった" if previous[-1]["ok"] else "途中から動いていない"}
        if weak:
            text = f"動いたと確認できない（ビルド {last['build']}、{last['at'].astimezone():%m-%d %H:%M}）。{'音量が小さいか、周囲がうるさい' if name in WEAK else MISCOUNTED[name]}可能性がある"
        elif last and moved and not last["ok"] and name == "microphone":
            text = f"ELF-MN1 では動いていない（ビルド {last['build']}、{last['detail']}、{last['at'].astimezone():%m-%d %H:%M}）。そのあと、{away['detail']} で音が入った"
        elif last and last not in good:
            what = "動いていない" if not last["ok"] else "新しい方式が動かず、前の方式で動いている"
            text = f"{what}（ビルド {last['build']}、{last['detail'] or '詳細なし'}、{last['at'].astimezone():%m-%d %H:%M}）"
            broken.append({"name": name, "label": label, "build": last["build"], "fallback": last["ok"],
                           "fixes": changes(name, last["sha"], until[1]) if known(last["sha"]) else []})
        elif last:
            text = f"動いた（ビルド {last['build']}）" + (f"。その前に {stopped} 回、動いていない" if stopped else "")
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
            commits = changes(name, base["sha"], until[1]) + (backend_changes(base["at"]) if name == "reply" else [])
            if commits or weak or moved or name == "microphone" and silent:
                pending.append(label)
        out += [f"  未確認の変更 {c}" for c in commits[:15]] + ([f"  ほか {len(commits) - 15} 件"] if len(commits) > 15 else [])
    for other in sorted({r["place"] for r in rows} - {TARGET}):
        for name, label in SIGNALS.items():
            mine = [r for r in rows if r["name"] == name and r["place"] == other]
            if mine and not mine[-1]["ok"] and not mine[-1]["weak"]:
                last = mine[-1]
                out.append(f"- {other} の {name}（{label}）: 動いていない（ビルド {last['build']}、{last['detail'] or '詳細なし'}）")
                broken.append({"name": f"{other} {name}", "label": f"{other}の{label}", "build": last["build"], "fallback": False,
                               "fixes": changes(name, last["sha"], until[1]) if known(last["sha"]) else []})
    # 前に開いたビルドからにする。最後に開いたビルドからにすると、開いただけで、確認した事実が無いまま一覧から消える。
    older = [s for s in target_starts if s["build"] < opened["build"] and known(s["sha"])]
    loose = without_signal(older[-1]["sha"], until[1]) if older else []
    if loose:
        out += [f"- 信号の無い変更（ビルド {older[-1]['build']} のあと）: 画面や動きを見て確認する", *(f"  {c}" for c in loose[:15])]
        out += [f"  ほか {len(loose) - 15} 件"] if len(loose) > 15 else []
    elsewhere = list(dict.fromkeys(SIGNALS[b["name"].split()[-1]] for b in broken if b["name"] not in (*SIGNALS, "voiceRoute", "backend") and b["build"] == until[0]))
    notes = [f"{until[0]} より後の変更は、まだ使えない。"] * bool(stuck or withdrawn) + [f"画面の変更 {len(loose)} 件は、見て確認する。"] * bool(loose)
    return {"opened": opened["build"], "available": until[0], "broken": broken, "pending": pending, "missing": missing, "stuck": len(stuck),
            "startup": startup, "unstable": unstable, "stopped": f"{opened['build']} {stopped_at:%Y-%m-%dT%H:%M:%S}" if stopped_at else None,
            "line": line(until[0], results, opened["build"] < until[0], has_health and not latest and not closed, lost and opened["build"] == until[0], bool(missing or stopped_at), elsewhere, notes, bool(down), expired),
            "short": short(until[0], results["microphone"], expired), "text": "\n".join(out)}


def line(latest, results, unopened, empty, lost, stopped, elsewhere, notes, down, expired=False):
    """SrdDev の返答の末尾に、そのまま付ける 1 行。結果は、TestFlight で使える最新のビルドのものだけを書き、前のビルドの失敗は、
    前のビルドの番号を付けて別の文にする。混ぜると、「前のビルドで失敗し、最新のビルドで直った」と読まれるため（review-3.md）。

    動いているときも出す。返答の内容で付けるかを選ぶと、選び間違えた返答が通るため。
    どの組み合わせでも、LINE_LIMIT 文字以内にし、SrdDev の chk.sh を通る語だけを使う。"""
    ng = [SIGNALS[n] for n, r in results.items() if r["state"] == "ng"]
    fallback = [SIGNALS[n] for n, r in results.items() if r["state"] == "fallback"]
    unverified = [n for n, r in results.items() if r["state"] == "unverified"]
    before = {n: results[n]["before"] for n in unverified if results[n]["before"]}
    old = max(before.values(), default=None)
    name = f"iPad にある期限切れの {latest}" if expired else f"TestFlight の最新 {latest}"
    if unopened:
        parts = [f"TestFlight の最新 {latest} は、まだ iPad で動かしていない。" + (MIC_UNVERIFIED if "microphone" in unverified else "")]
    elif empty:
        parts = [f"{name} は、最後に開いたとき、動作の結果が 1 件も無い。"]
    elif ng or fallback:
        parts = [f"{name} では、" + "、".join([f"{some(ng)}が動いていない"] * bool(ng) + [f"{some(fallback)}は前の方式で動いた"] * bool(fallback)) + "。"]
        verified = len(results) > len(ng) + len(fallback) + len(unverified)
        parts += [f"{some([SIGNALS[n] for n in unverified])}は未確認。" if verified else "ほかの機能は未確認。"] if unverified else []
    elif len(unverified) == len(results):
        parts = [f"{name} では、どの機能も未確認。"]
    elif unverified:
        parts = [f"{name} では、{some([SIGNALS[n] for n in unverified])}が未確認。"]
    else:
        parts = [f"{name} で、{len(results)} つの機能が動いた。"]
    rest = []
    if lost and not unopened:
        rest = [part.replace(f"{name} では、", "") for part in parts]
        parts = [f"{name} では、声が ELF-MN1 から出ていない。"]
    if down:
        # ほかの文で文字数が埋まっても、返答が出ないことは省かない。
        rest = parts[1:] + rest
        parts = [parts[0], "いま、バックエンドの障害で、返答が出ない。"]
    unstable = [SIGNALS[n] for n, r in results.items() if r["unstable"]]
    more = rest + ["最後に開いたときは、結果が途中で途切れた。"] * (stopped and not empty and not unopened)
    more += [f"{some(unstable)}は、動かないときがあった。"] * bool(unstable)
    how = {h: [SIGNALS[n] for n, b in before.items() if b == old and results[n]["before_how"] == h] for h in ("途中から動いていない", "動かなかった", "動かないときがあった")}
    more += [f"前の {old} では、{some(names)}が{h}。" for h, names in how.items() if names]
    more += [f"別の端末では、{some(elsewhere)}が動いていない。"] * bool(elsewhere)
    # 収まらない文は省く。report の出力には、すべて出る。
    fits = lambda *added: len(MARK) + sum(map(len, [*parts, *added, CLOSE])) <= LINE_LIMIT
    unsaid = "microphone" in unverified and not any("未確認" in part or "1 件も無い" in part for part in parts)
    for note in more + notes:
        if unsaid and "未確認" in note and fits(note):
            unsaid = False
        elif unsaid and not fits(note, MIC_UNVERIFIED):
            # 省いた文のせいで、マイクが動いたと読まれないようにする。
            continue
        if any(part.startswith(f"前の {old} では、") for part in parts):
            note = note.replace(f"前の {old} では、", f"同じ {old} で、")
        if fits(note):
            parts.append(note)
    if unsaid:
        parts.append(MIC_UNVERIFIED)
    return f"{MARK}{''.join(parts)}{CLOSE}"


def short(latest, microphone, expired=False):
    """--note のように、line が入らない場所に付ける。"""
    state = {"ok": "動いた", "fallback": "前の方式で動いた", "ng": "動いていない", "unverified": "未確認"}[microphone["state"]]
    return f"{MARK}{f'期限切れの {latest} では、マイクが' if expired else f'最新 {latest} のマイクは、'}実機で{'動かないときがあった' if microphone['unstable'] else state}。"


def some(labels):
    return "、".join(labels) if len(labels) <= 2 else f"{labels[0]}など {len(labels)} つ"


def report(as_json, backend):
    try:
        result = collect(backend)
    except Exception as e:
        print(f"集計できなかった: {type(e).__name__}: {e}", file=sys.stderr if as_json else sys.stdout)
        return 3
    if as_json:
        print(json.dumps(result, ensure_ascii=False))
    else:
        print(f"{result['text']}\n{result['line']}")
    return 1 if result["broken"] or result["missing"] or result["stuck"] or result["startup"] else 2 if result["pending"] else 0


def run_history(path):
    """この見張りのオートメーションの、最近の実行。Orca が SrdDev に渡せたかは、ここにだけ残る。"""
    orca = os.environ.get("ORCA_CLI_COMMAND") or shutil.which("orca-ide") or str(pathlib.Path.home() / ".config/orca/linux-orca-cli-shim/orca-ide")
    mine = [a["id"] for a in json.loads(run(orca, "automations", "list", "--json"))["result"]["automations"] if str(path) in ((a.get("precheck") or {}).get("command") or "")]
    runs = [r for i in mine for r in json.loads(run(orca, "automations", "runs", "--id", i, "--limit", "100", "--json"))["result"]["runs"]]
    return sorted(((r["precheckResult"] or r)["startedAt"] / 1000, r["status"]) for r in runs if (r["precheckResult"] or r)["startedAt"])


def delivery(at, runs):
    """at に出した知らせを、SrdDev に渡せたか。True は渡せた、False は渡せなかった、None は実行中。履歴に無ければ、渡せなかったとみなす。"""
    near = [status for begun, status in runs if 0 <= at.timestamp() - begun < 600]
    status = near[-1] if near else "skipped_missed"
    return status == "completed" or (False if status in UNDELIVERED else None)


def read_state(path):
    """知らせた問題（時刻と、SrdDev に渡せたか）と、続けて失敗した回数と、前の回でバックエンドに接続できなかったか。壊れたファイルで見張りが止まり続けないよう、読めなければ空とする。"""
    try:
        state = json.loads(path.read_text())
        return {k: (datetime.datetime.fromisoformat(at).astimezone(), delivered is True) for k, (at, delivered) in state["told"].items() if k.split()[0] in REMIND}, int(state["failures"]), state.get("unreachable") is True
    except (OSError, ValueError, AttributeError, TypeError, LookupError):
        return {}, 0, False


def wake(path, backend):
    path = pathlib.Path(path)
    now = datetime.datetime.now(datetime.timezone.utc)
    told, failures, unreachable = read_state(path)

    def save(failures):
        replace(path, {"told": {k: [at.isoformat(), delivered] for k, (at, delivered) in told.items()}, "failures": failures, "unreachable": unreachable, "last": now.isoformat()})

    # 先に失敗を数えて保存する。precheck の制限時間で止められると、あとの処理が実行されないため。
    failures += 1
    save(failures)
    waiting = {}
    if any(not delivered for _, delivered in told.values()):
        try:
            runs = run_history(path)
        except Exception as e:
            print(f"前の知らせを SrdDev に渡せたかを、Orca の履歴から読めない: {type(e).__name__}")
            runs = []
        waiting = {k: delivery(at, runs) for k, (at, delivered) in told.items() if not delivered}
        told.update({k: (told[k][0], True) for k, done in waiting.items() if done})
    current, lost_sight = [], failures > FAILURES_BEFORE_WAKE and "failed collect"

    def is_due(key):
        return key not in told or now - told[key][0] >= (RETRY if waiting.get(key) is False else REMIND[key.split()[0]])

    try:
        if lost_sight and is_due(lost_sight):
            # 集計が制限時間で止められ続けているときも知らせられるよう、集計しない。
            raise RuntimeError("続けて失敗しているので、この回は集計しない")
        result = collect(backend)
    except Exception as e:
        # Sentry か GitHub が使えない間も、バックエンドの障害は知らせる。
        down, startup = backend_state(backend)
        current = ["broken backend"] * bool(down) + [f"startup {startup}"] * bool(startup) + [lost_sight] * bool(lost_sight)
        text = f"集計できなかった（続けて {failures} 回目）: {type(e).__name__}: {e}"
        text += f"\n{down}" if down else ""
        text += "\n" + STARTUP.format(startup) if startup else ""
        text += "\n実機の結果を見張れていない。report を実行して原因を直す" if lost_sight else ""
    else:
        failures = 0
        current = [f"broken {b['name']} {b['build']}" if b["build"] else f"broken {b['name']}" for b in result["broken"]] + [f"missing {b}" for b in result["missing"]]
        current += [f"startup {result['startup']}"] * bool(result["startup"])
        current += [f"stopped {result['stopped']}"] * bool(result["stopped"])
        # 見張りの間隔より短い間に動かなくなって直ると、broken には 1 度も出ない。
        current += [f"unstable {u}" for u in result["unstable"]]
        # 使えるビルドごとに 1 つにする。コミットごとにすると、頼むビルドがまだ無い時点で知らせてしまう。
        current += [f"pending {result['available']}"] * bool(result["pending"]) + [f"deploy {result['available']}"] * bool(result["stuck"])
        text = f"{result['text']}\n{result['line']}"
        told = {k: v for k, v in told.items() if k in current}
    # このマシンのネットワークが数十秒だけ切れることがある（2026-12-24）ので、次の回でも接続できないときに知らせる。
    before, unreachable = unreachable, UNREACHABLE.split("{}")[0] in text
    if unreachable and not before:
        current = [k for k in current if k != "broken backend"]
        text += "\n接続できないのは、この回が最初。次の回でも接続できなければ知らせる"
    # 渡せなかった知らせは、1 回の依頼にまとめる。
    due = [k for k in current if is_due(k)]
    due += [k for k in current if due and k not in due and waiting.get(k) is False]
    told.update({k: (now, False) for k in due})
    save(failures)
    print(f"{text}\n知らせる問題: {'、'.join(due) or 'なし'}")
    return 0 if due else 1


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = parser.add_subparsers(dest="command", required=True)
    sub.add_parser("check")
    sub.add_parser("usable-builds", help="report と wake が内部で使う")
    reporter, waker = sub.add_parser("report"), sub.add_parser("wake")
    reporter.add_argument("--json", action="store_true")
    waker.add_argument("state")
    for p in (reporter, waker):
        p.add_argument("--backend")
    args = parser.parse_args()
    if args.command == "usable-builds":
        return print_usable_builds()
    return check() if args.command == "check" else report(args.json, args.backend) if args.command == "report" else wake(args.state, args.backend)


if __name__ == "__main__":
    sys.exit(main())
