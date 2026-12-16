FROM python:3.12.16-slim-trixie

WORKDIR /app
COPY requirements.txt .
RUN pip install --no-cache-dir -r requirements.txt
# /ws/stt が使うモデル。起動時に取得すると、torch.hub は入力を待って止まり、Hugging Face に届かなければ起動しない。
# バージョンは、タグとリビジョンで固定する。Silero は、requirements.txt の silero-vad==6.3 と同じタグの、torch.hub 用のリポジトリ（hubconf.py）。
RUN mkdir -p /models/silero-vad \
 && python -c "import urllib.request; urllib.request.urlretrieve('https://github.com/snakers4/silero-vad/archive/refs/tags/v6.3.tar.gz', '/tmp/silero.tar.gz')" \
 && tar xzf /tmp/silero.tar.gz -C /models/silero-vad --strip-components=1 && rm /tmp/silero.tar.gz \
 && hf download reazon-research/reazonspeech-k2-v2 --revision 291488c8151be24d7da4bf7af26e533fad96e407 --local-dir /models/reazonspeech \
      encoder-epoch-99-avg-1.int8.onnx decoder-epoch-99-avg-1.onnx joiner-epoch-99-avg-1.int8.onnx tokens.txt \
 && hf download videosdk-live/Namo-Turn-Detector-v1-Japanese --revision 4094c3c41e812c0ef49876ff981ba60d8e7edcc3 --local-dir /models/namo \
      model.onnx config.json tokenizer.json tokenizer_config.json special_tokens_map.json vocab.txt \
 && rm -rf /root/.cache /models/*/.cache
COPY server.py relay.py sentry_setup.py character.md face_emotions.json logging.json ./
# 会話履歴の置き場。名前つきボリュームは最初にこの所有者を写すので、nobody のまま書ける。
RUN mkdir /data && chown nobody /data

ARG REVISION=unknown
ENV REVISION=$REVISION
# Claude Code は ~/.claude に設定を書くが、nobody には書ける家がない。
ENV HOME=/tmp

USER nobody
EXPOSE 8000
CMD ["uvicorn", "server:app", "--host", "0.0.0.0", "--port", "8000", "--log-config", "logging.json"]
