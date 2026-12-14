FROM python:3.12.16-slim-trixie

WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
COPY server.py relay.py sentry_setup.py character.md logging.json ./
# アバターの設定は、アプリの側に正がある。backend/ の外なので、名前つきのビルドコンテキスト avatars から入れる
# （compose.yaml の additional_contexts と、backend-image.yml の build-contexts が指す）。
COPY --from=avatars IMERIS.json ./
# 会話履歴の置き場。名前つきボリュームは最初にこの所有者を写すので、nobody のまま書ける。
RUN mkdir /data && chown nobody /data

ARG REVISION=unknown
ENV REVISION=$REVISION
# Claude Code は ~/.claude に設定を書くが、nobody には書ける家がない。
ENV HOME=/tmp

USER nobody
EXPOSE 8000
CMD ["uvicorn", "server:app", "--host", "0.0.0.0", "--port", "8000", "--log-config", "logging.json"]
