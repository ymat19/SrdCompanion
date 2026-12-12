# 会話バックエンド（AIAvatarKit）。docker build backend
FROM python:3.12-slim
# uv 公式の入れ方（https://docs.astral.sh/uv/guides/integration/docker/）
COPY --from=ghcr.io/astral-sh/uv:0.11.32 /uv /bin/uv
WORKDIR /app
COPY requirements.in ./
# torch は PyPI の Linux 版だと CUDA 込みで数 GB になる。uv の --torch-backend=cpu で PyTorch 公式の CPU 版を使う
# （https://docs.astral.sh/uv/guides/integration/pytorch/）
RUN uv pip install --system --no-cache --torch-backend=cpu -r requirements.in
COPY app.py system_prompt.md ./
RUN useradd --system --uid 10001 app && mkdir -p /data && chown app /data
USER app
ENV DATA_DIR=/data PYTHONUNBUFFERED=1
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s --start-period=60s --start-interval=2s CMD python -c "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://127.0.0.1:8080/healthz').status==200 else 1)"
CMD ["uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8080"]
