# 会話バックエンド（AIAvatarKit）。docker build backend
FROM python:3.12-slim
# uv 公式の入れ方（https://docs.astral.sh/uv/guides/integration/docker/）
COPY --from=ghcr.io/astral-sh/uv:0.11.32 /uv /bin/uv
WORKDIR /app
ENV UV_COMPILE_BYTECODE=1 UV_LINK_MODE=copy UV_PYTHON_DOWNLOADS=never
COPY pyproject.toml uv.lock ./
RUN uv sync --locked --no-dev --no-cache
COPY app.py system_prompt.md logging.json ./
# 本番の backend-data ボリュームは旧イメージの node（uid/gid 1000）が作った。同じ uid で動かして既存の /data に書けるようにする
RUN groupadd --gid 1000 app && useradd --uid 1000 --gid 1000 --no-create-home app && mkdir -p /data && chown app:app /data
USER app
ENV PATH=/app/.venv/bin:$PATH DATA_DIR=/data PYTHONUNBUFFERED=1
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s --start-period=60s --start-interval=2s CMD python -c "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://127.0.0.1:8080/healthz').status==200 else 1)"
CMD ["uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8080", "--log-config", "logging.json"]
