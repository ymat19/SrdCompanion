# 会話バックエンド（AIAvatarKit）。docker build -f backend/Dockerfile backend
FROM python:3.12-slim
# AIAvatarKit の必須依存 silero-vad が torch を要る。PyPI の Linux 版は CUDA 込みで数 GB になるので、PyTorch 公式の CPU 版を入れる
ARG TORCH_VERSION=2.15.0
RUN pip install --no-cache-dir --index-url https://download.pytorch.org/whl/cpu "torch==${TORCH_VERSION}"
WORKDIR /app
COPY requirements.txt ./
RUN pip install --no-cache-dir -r requirements.txt
COPY app.py system_prompt.md ./
RUN useradd --system --uid 10001 app && mkdir -p /data && chown app /data
USER app
ENV DATA_DIR=/data PYTHONUNBUFFERED=1
EXPOSE 8080
HEALTHCHECK --interval=30s --timeout=3s --start-period=60s --start-interval=2s CMD python -c "import urllib.request,sys; sys.exit(0 if urllib.request.urlopen('http://127.0.0.1:8080/healthz').status==200 else 1)"
CMD ["uvicorn", "app:app", "--host", "0.0.0.0", "--port", "8080"]
