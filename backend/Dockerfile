FROM python:3.12.16-slim-trixie

WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY server.py proactive.py relay.py claude_api.py limits.py healthcheck.py search.py jma.py diary.py reminders.py wishes.py work.py sentry_setup.py character.md character_aside.md proactive_long.md proactive_startup.md proactive_news.md proactive_day.md proactive_weather.md proactive_self_contained.md proactive_truth.md proactive_past.md proactive_recent.md proactive_doing.md proactive_talk.md proactive_reminder.md pomodoro_start.md pomodoro_break.md pomodoro_long_break.md pomodoro_focus.md pomodoro_stop.md todo_done.md reminder.md touch.md diary.md diary_check.md face_emotions.json logging.json ./
# 会話履歴の置き場。名前つきボリュームは最初にこの所有者を写すので、nobody のまま書ける。
RUN mkdir /data && chown nobody /data

ARG REVISION=unknown
ENV REVISION=$REVISION
# Claude Code は ~/.claude に設定を書くが、nobody には書ける家がない。
ENV HOME=/tmp

USER nobody
EXPOSE 8000
CMD ["uvicorn", "server:app", "--host", "0.0.0.0", "--port", "8000", "--log-config", "logging.json"]
