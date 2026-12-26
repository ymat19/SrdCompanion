import logging
import os

import sentry_sdk
from sentry_sdk.integrations.logging import LoggingIntegration, ignore_logger, ignore_logger_for_events
from sentry_sdk.utils import BadDsn


def init_sentry(service: str, propagate_to: list[str]) -> str:
    """SENTRY_DSN_BACKEND があれば Sentry を始め、/health に出す状態を返す。"""
    dsn = os.environ.get("SENTRY_DSN_BACKEND")
    if not dsn:
        return "disabled"
    # アクセスログの行には要求元の IP が入るので、Sentry のログにもイベントの履歴（breadcrumb）にも含めない。
    ignore_logger("uvicorn.access")
    ignore_logger_for_events("uvicorn.access")
    try:
        sentry_sdk.init(
            dsn=dsn,
            release=os.environ.get("REVISION"),
            environment="home",
            # 3.x では logging の連携が既定の一覧に入らないので、渡さないとログが送られない。
            integrations=[LoggingIntegration(level=logging.INFO)],
            # 既定ではトレースのヘッダを全ての外向きの要求に付け、Aniwaffle にも送ってしまう。
            trace_propagation_targets=propagate_to,
            # 既定（keep_alive なし）では、無通信が 360 秒以上続いた接続を再利用した送信が、応答の無いまま 30 秒でタイムアウトし、
            # envelope が network_error として破棄された（2026-12-17 に backend-api-1 の中で実験した。300 秒までは成功した）。
            # 秒数は SDK の KEEP_ALIVE_SOCKET_OPTIONS（45 秒ごと）のまま使い、socket_options で自分では決めない。
            keep_alive=True,
            # httpx の連携は、外向きの要求の URL を breadcrumb に残す。検索の文と、読んだページの URL が入るので、残さない。
            # 連携ごと外すと、api から relay へのトレースのヘッダも付かなくなる。
            before_breadcrumb=lambda crumb, hint: None if crumb.get("type") == "http" else crumb,
            # 既定は要求の本文、IP、例外の所のローカル変数、LLM の入出力まで送る。どれも会話の中身か個人の情報になる。
            data_collection={
                "user_info": False,
                "cookies": {"mode": "off"},
                "http_bodies": [],
                "gen_ai": {"inputs": False, "outputs": False},
                "stack_frame_variables": False,
            },
        )
    except BadDsn:
        return "invalid DSN"
    # 札（tag）はイベントにしか付かないので、ログにも付く属性（attribute）にも含める。api と relay のログはどちらも uvicorn.error から出て、名前では見分けられない。
    scope = sentry_sdk.get_global_scope()
    scope.set_tag("service", service)
    scope.set_attribute("service", service)
    return "ok"
