import logging
import os

import sentry_sdk
from sentry_sdk.integrations.logging import LoggingIntegration, ignore_logger, ignore_logger_for_events
from sentry_sdk.utils import BadDsn


# uvicorn は、WebSocket の接続の行（[accepted]、403 など）を、uvicorn.access ではなく uvicorn.error に出力する。
# この行は、本文と引数（Sentry のログの sentry.message.parameter.0）に、要求元の IP を含む。
# uvicorn.error を ignore_logger にすると、relay のログと起動時のログも送信されなくなるので、この書式の行だけを破棄する。
WEBSOCKET_ACCESS = '%s - "WebSocket %s"'


def drop_websocket_access_log(log: dict, hint: dict) -> dict | None:
    template = log.get("attributes", {}).get("sentry.message.template")
    return None if isinstance(template, str) and template.startswith(WEBSOCKET_ACCESS) else log


def drop_websocket_access_breadcrumb(crumb: dict, hint: dict) -> dict | None:
    record = hint.get("log_record")
    return None if record and isinstance(record.msg, str) and record.msg.startswith(WEBSOCKET_ACCESS) else crumb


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
            before_send_log=drop_websocket_access_log,
            before_breadcrumb=drop_websocket_access_breadcrumb,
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
