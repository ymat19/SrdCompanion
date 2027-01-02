#!/usr/bin/env bash
# 同じ run の別ジョブが上げる成果物を待って受け取り、受け取ったらすぐ消す。
# 使い方: receive-artifact.sh <成果物名> <上げるジョブ名> <展開先>
# actions/download-artifact は上がっていない成果物を待てないので、API で待つ。上げるジョブが失敗したら止まる。
set -euo pipefail
artifact=$1 producer=$2 dest=$3
api="repos/$GITHUB_REPOSITORY/actions/runs/$GITHUB_RUN_ID"
# 止まったときに、どの手順で止まったかをログで確定するため、各手順の開始と終了の時刻を出す（動作は変えない）。
# run 50535553206 では、この手順が成果物のアップロードの 25 分後も戻らず、ログが残らなかった。
log() { echo "$(date -u +%H:%M:%S) receive-artifact: $*"; }
# GitHub の API は、HTTP 5xx（今日は 502 と 503）や接続の失敗を一時的に返す。1 回で失敗にすると、数十分かかる待ちが
# 無駄になる。一時的なエラーはその回の失敗として数え、連続して ${max_fails} 回に達したら失敗にする。4xx など、待っても
# 変わらないエラーはすぐ失敗にする。待ち全体の上限は、ジョブの timeout-minutes のまま変えない。
max_fails=24
# gh <引数> の標準出力を $1 に書く。戻り値: 0 成功、2 一時的なエラー、1 待っても変わらないエラー。
# エラーの 1 行目は、どちらもログに出す。
gh_try() {
  local out=$1 err="$RUNNER_TEMP/gh-err.$$"
  shift
  if gh "$@" > "$out" 2> "$err"; then rm -f "$err"; return 0; fi
  local line
  line=$(head -n 1 "$err" | tr -d '\r')
  # 判定は、gh が出す「HTTP 5xx」「HTTP 429」と、接続の失敗の文言で行う。呼び出し側が also_retry に書いた番号も、一時的なエラーとして数える。
  if grep -Eqi "HTTP (5[0-9]{2}|429${also_retry:+|$also_retry})|server is currently available|connection|timed out|timeout|EOF|TLS|no such host|could not resolve" "$err"; then
    log "gh $1 が一時的なエラー: ${line}"
    rm -f "$err"; return 2
  fi
  echo "gh $1 が失敗: ${line}" >&2
  rm -f "$err"; return 1
}
# 一時的なエラーは、連続 ${max_fails} 回まで間を空けてやり直す。ダウンロードと削除に使う。
gh_retry() {
  local fails=0 rc
  while :; do
    rc=0; gh_try "$@" || rc=$?
    [ "$rc" -eq 0 ] && return 0
    [ "$rc" -eq 1 ] && return 1
    fails=$((fails + 1))
    [ "$fails" -ge "$max_fails" ] && { echo "一時的なエラーが連続 ${fails} 回続いた" >&2; return 1; }
    sleep 5
  done
}
log "待ちを始める（成果物 ${artifact}、上げるジョブ ${producer}）"
polls=0 fails=0
poll_out="$RUNNER_TEMP/receive-poll.$$"
# 上げるジョブの成功より前にアップロードは終わっているので、conclusion を先に読む。成果物を読んだあとに
# conclusion を読むと、その間に成功した場合に、成果物があるのに無いと判断する。
while :; do
  polls=$((polls + 1))
  # 1 回の呼び出しが 30 秒より長くかかったら、その呼び出しの所要を出す。
  started=$SECONDS
  rc=0
  gh_try "$poll_out.state" api "$api/jobs" -q ".jobs[] | select(.name == \"$producer\") | .conclusion" || rc=$?
  if [ "$rc" -eq 0 ]; then
    gh_try "$poll_out.id" api "$api/artifacts" -q ".artifacts[] | select(.name == \"$artifact\") | .id" || rc=$?
  fi
  if [ "$rc" -eq 1 ]; then exit 1; fi
  if [ "$rc" -eq 2 ]; then
    fails=$((fails + 1))
    if [ "$fails" -ge "$max_fails" ]; then echo "一時的なエラーが連続 ${fails} 回続いた（${polls} 回目）" >&2; exit 1; fi
    sleep 5
    continue
  fi
  fails=0
  state=$(cat "$poll_out.state") id=$(cat "$poll_out.id")
  [ $((SECONDS - started)) -ge 30 ] && log "gh api（jobs と artifacts）に $((SECONDS - started)) 秒かかった（$polls 回目）"
  # 1 分ごとに、待っていることを出す。
  [ -z "$id" ] && [ $((polls % 12)) -eq 0 ] && log "成果物を待っている（$polls 回目、$producer の conclusion は「${state}」）"
  [ -n "$id" ] && break
  case "$state" in
    failure|cancelled|timed_out) echo "$producer ジョブが $state" >&2; exit 1;;
    # 前の試行がダウンロードして削除したので、--failed の再実行では成果物がもう出てこない。
    success|skipped)
      echo "$producer は $state で終わったが、成果物 $artifact が無い。前の試行がダウンロードして削除した。gh run rerun ${GITHUB_RUN_ID}（--failed を付けない）で、run 全体を再実行する" >&2
      exit 1;;
  esac
  sleep 5
done
log "成果物が見つかった（id ${id}、$polls 回目の確認）。ダウンロードを始める"
zip="$RUNNER_TEMP/$artifact.zip"
# 一覧に出た直後の成果物は、ダウンロードの要求に 404 が返ることがある（run 53268797188。一覧に出た 1 秒以内）。ここだけ 404 もやり直す。
also_retry=404 gh_retry "$zip" api "repos/$GITHUB_REPOSITORY/actions/artifacts/$id/zip" &
download=$!
# ダウンロードの間、10 秒ごとにファイルのサイズを出す。サイズが進まなければ、ダウンロードの途中で止まっている。
# stat は macOS（BSD）と Linux（GNU）で書式が違うので、wc で読む。
while kill -0 "$download" 2>/dev/null; do
  sleep 10
  kill -0 "$download" 2>/dev/null && log "ダウンロード中: $(wc -c < "$zip" | tr -d ' ') バイト"
done
# バックグラウンドで走らせても、失敗は set -e でそのまま終了にする（元の gh api ... > file と同じ）。
wait "$download"
log "ダウンロードが終わった（$(wc -c < "$zip" | tr -d ' ') バイト）"
# 暗号化してあっても、ライセンス素材を含む成果物は公開リポジトリに残さない。
gh_retry /dev/null api -X DELETE "repos/$GITHUB_REPOSITORY/actions/artifacts/$id"
log "成果物を削除した。展開を始める"
mkdir -p "$dest"
unzip -q -o "$zip" -d "$dest"
rm "$zip" "$poll_out.state" "$poll_out.id"
log "展開が終わった"
