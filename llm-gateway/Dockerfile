# claude（Node）とプラグイン（Python 3.10+）を同じイメージに入れる
ARG NODE_IMAGE=node:22-bookworm-slim
FROM ${NODE_IMAGE}

ARG CLAUDE_CODE_VERSION=2.1.341
RUN apt-get update \
 && apt-get install -y --no-install-recommends python3 git ca-certificates \
 && rm -rf /var/lib/apt/lists/* \
 && npm install -g "@anthropic-ai/claude-code@${CLAUDE_CODE_VERSION}" \
 && npm cache clean --force

WORKDIR /app
COPY llm-gateway/fetch-plugin.sh ./
RUN ./fetch-plugin.sh /app/vendor/claude-subscription-directsdk
COPY llm-gateway/server.py ./

USER node
ENV PORT=8000 PYTHONUNBUFFERED=1 HOME=/home/node
EXPOSE 8000
HEALTHCHECK --interval=30s --timeout=3s CMD python3 -c "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://127.0.0.1:8000/healthz').status==200 else 1)"
CMD ["python3", "server.py"]
