// エラーを自宅 LXC の Bugsink（Sentry 互換）へ送る。Sentry の Node.js（ESM）の手順どおり、--import で本体より先に読む
// （https://docs.sentry.io/platforms/javascript/guides/node/install/esm/）。
// SENTRY_DSN が無ければ何もしない（テストやローカル）。発話や返答の本文は送らない（既定で個人情報も送らない）。
import * as Sentry from '@sentry/node'

const dsn = process.env.SENTRY_DSN?.trim()
if (dsn) {
  Sentry.init({
    dsn,
    tracesSampleRate: 0,
  })
}
