# ウェイクワード

利用者は、メニューの「聞き取り方」で、いつも聞き取るモードと、ウェイクワードを言ったら聞き取るモードを切り替える。既定は、いつも聞き取るモードである。この文書には、ウェイクワードのモードの動作、検出エンジンの選定、モデルの学習手順を書く。

## 動作

```mermaid
stateDiagram-v2
  [*] --> 待機: ウェイクワードのモードを選ぶ
  待機 --> 聞き取り: LiveKit WakeWord が検出<br/>（直前の 1.7 秒から SpeechAnalyzer に渡す）
  聞き取り --> 会話: 文が確定し、AIAvatar が返答を始める
  会話 --> 会話: 返答のあと 10 秒以内に話す
  聞き取り --> 待機: 10 秒話さない
  会話 --> 待機: 返答のあと 10 秒話さない
```

| 項目 | 動作 | 実装 |
|---|---|---|
| 待機中の音声 | エコーを消したあとの 16000 Hz の音声を、端末上の LiveKit WakeWord にだけ渡す。SpeechAnalyzer には渡さないので、文字にも要求にもならない | SrdSpeech.swift の feed、SrdWakeWord.swift |
| 検出したとき | 直前の 1.7 秒（ウェイクワード約 1.2 秒 + その前の 0.5 秒）から、SpeechAnalyzer に渡す。「イメリス、明日の天気は？」と続けて話せる | SrdSpeech.swift の wake |
| 呼びかけだけを言ったとき | 返答を作らず、うなずき（睡眠中はうなずかない）と「聞いています…」で示し、用件を 10 秒待つ。10 秒話さなければ、待機に戻る。用件を待つ間は、自発的な発話とリマインダーを始めない（リマインダーが待つのは最長 30 秒）。次の 3 つをすべて満たす文を、呼びかけだけとみなす。検出した位置よりあとに始まる語が無い。文字数が「イメリス」より 2 文字多いまで（「イメリス」と認識されなかった文では、4 文字まで）である。「イメリス」の後ろに文字が無い。句読点と、語尾の「ー」「っ」は数えない。待つ間に、もう一度「イメリス」とだけ言ったときは、その文に返答する | SpeechAnalyzerListener.cs の IsWakeOnly |
| 返答の再生中 | 待機中に検出したら、返答を止めて聞き取る | SpeechAnalyzerListener.cs の OnWake |
| 会話の継続 | ChatdollKit の AIAvatar の Mode が Conversation の間（返答のあと 10 秒。conversationTimeout の既定値）は、もう一度呼ばなくてよい。時間切れの直前に話し始めた発話は、最後まで聞き取る | SpeechAnalyzerListener.cs の WatchWakeWord |
| アプリから話す発話 | 自発的な発話とリマインダーは、待機中も行うが、待機を解除しない。返事をするには、ウェイクワードを言う。利用者が話している間は、待機中も、自発的な発話を始めない。リマインダーは、話し終わるまで、最長 30 秒待ってから始める | SpeechAnalyzerListener.cs の WatchWakeWord、ProactiveSpeech.cs の Update、ReminderClock.cs の HoldForUser |
| 合図 | アバターがうなずき、状態の文字が「「イメリス」と呼んでください」から「聞いています…」に変わり、待機中は隠していた波形を出す。音は鳴らさない | ListeningReactions.cs、CompanionScreen.cs |
| ミュート | ミュート中は、ウェイクワードも検出しない | SrdSpeech.swift の setListening |
| 検出器が動かないとき | モデルの読み込みか推論に失敗したら、いつも聞き取るモードに戻し、利用者に知らせる。次の起動で、もう一度読み込む | SpeechAnalyzerListener.cs の wakeFailed |

動作を決めるときに参照した、主要な製品の仕様を次に示す。

| 製品 | 仕様 | 採用した点 |
|---|---|---|
| [Google Home の Continued Conversation、Gemini Live](https://support.google.com/googlenest/answer/7685981) | 返答のあと、約 10 秒（Gemini Live は最大 15 秒）は、もう一度呼ばずに話せる | 返答のあとの 10 秒 |
| [Alexa Voice Service の Cloud-Based Wake Word Verification](https://developer.amazon.com/docs/alexa-voice-service/enable-cloud-based-wake-word-verification.html) | ウェイクワードの前の 500 ミリ秒の音声を含めて渡す | さかのぼる 0.5 秒 |
| [Alexa Voice Service の UX Attention System](https://developer.amazon.com/docs/alexa-voice-service/ux-design-attention.html) | 聞き取りの状態を必ず示す。視覚の手がかりが強い製品では、音の合図の既定をオフにしてよい | うなずきと状態の文字で示し、音は鳴らさない |
| [同上の Start Listening](https://developer.amazon.com/docs/alexa-voice-service/ux-design-attention.html) | ウェイクワードのあとは、利用者の要求を待つ。時間切れのときは、応答せずに待機に戻る | 呼びかけだけなら、返答を作らずに用件を待つ |
| [Apple の Hey Siri](https://machinelearning.apple.com/research/hey-siri) | 省電力のプロセッサの小さい検出器と、メインのプロセッサの大きい検出器の 2 段で検出する | 採用できない。省電力のプロセッサは、サードパーティのアプリから使えない |

## 検出エンジンの選定

音声認識の文字列をウェイクワードと照合する方式（ChatdollKit の AIAvatar の WakeWords など）は使わない。待機中もすべての発話を認識し続けることになり、音声からウェイクワードを検出するように学習したモデルでもないためである。2026-12 から 2027-01 に、次の候補を調べた。

| 候補 | 日本語 | iOS | 精度、料金、ライセンス | 結論 |
|---|---|---|---|---|
| [LiveKit WakeWord](https://github.com/livekit/livekit-wakeword) v2.2.0 | 学習できる | Swift のクライアントがある | 0.5 回/時の誤起動で検出率 89%（英語の「hey livekit」、LiveKit の測定）。Apache-2.0。使用料は無い | 採用 |
| [Porcupine](https://github.com/Picovoice/porcupine) | ある | ある | 無料枠の AccessKey は 2026-06-30 に無効になった（[issue 1574](https://github.com/Picovoice/porcupine/issues/1574)）。有料契約が要る | 不採用 |
| [openWakeWord](https://github.com/dscripka/openWakeWord) | 無い（英語だけ） | 公式のクライアントが無い | 同じ測定で 46% | 不採用 |
| [sherpa-onnx の Keyword Spotting](https://github.com/k2-fsa/sherpa-onnx) | モデルが無い（[issue 1250](https://github.com/k2-fsa/sherpa-onnx/issues/1250)） | ある | 無料 | 不採用 |
| [microWakeWord](https://github.com/OHF-Voice/micro-wake-word) | 学習が要る | ESP32 向け | 同じ測定で 0% | 不採用 |

Apple が、サードパーティのアプリに、任意のウェイクワードを検出する API を提供しているという記載は、Apple のドキュメントの検索では見つからなかった。

LiveKit WakeWord の数値は、LiveKit が英語で測った値である。日本語の精度は公表されていないので、学習したモデルごとに測る（「モデルの学習と測定」）。

### 電池と発熱

LiveKit の測定では、音声 1 秒あたりの CPU 時間は 16.5 ミリ秒である。CPU の 1 コアの約 2% に当たる。待機中は SpeechAnalyzer に音声を渡さないので、音声認識の処理は減る。VAD とエコーキャンセルは、どちらのモードでも動く。Apple の Hey Siri と違い、アプリが前面にある間だけ検出し、省電力のプロセッサは使わない。

iPhone での電池と発熱は測っていない。SrdWakeWord.swift は、推論の時間を 60 秒ごとに obsWake の行に出力するので、実機のログで確認する。

### 音楽、テレビ、アバターの声

- アバターの声と、アプリの音楽: 検出器には、SrdEcho.swift がエコーを消したあとの音声を渡す。[Amazon の研究](https://arxiv.org/abs/1808.00563)によると、エコーキャンセルのあとに残る音も、検出漏れを増やす。音楽とテレビの音を混ぜて学習すると、再生中の検出漏れが 30〜45% 減った。LiveKit WakeWord の学習も、雑音、残響、ほかの人の声を混ぜる。
- テレビの声: 待機中は、ウェイクワードに似た音でだけ誤起動する。ただし、返答のあとの 10 秒は、いつも聞き取るモードと同じく、テレビの声も発話とみなす。

## ONNX Runtime

LiveKit WakeWord と sherpa-onnx（VAD）は、どちらも ONNX Runtime を静的ライブラリの onnxruntime.framework で使う。同じ名前のフレームワークは、1 つのアプリに 2 つリンクできない。[wake-word.sh](../.github/scripts/ios/wake-word.sh) が、LiveKit WakeWord の依存先を、sherpa-onnx と同じ ONNX Runtime に替えた Swift Package を作る。[link-check.sh](../.github/scripts/ios/link-check.sh) は、両方を最小のアプリにリンクし、シミュレーターで両方のモデルを動かす（ios-plugins の link ジョブ）。

sherpa-onnx を更新するときは、[wake-word.env](../.github/scripts/ios/wake-word.env) の ORT_LIBS_VERSION も、sherpa-onnx が指定するバージョンに合わせる。

## モデルの学習と測定

学習には、LiveKit Cloud のアカウント（音声合成に使う）と、CUDA の GPU か Apple シリコンの Mac が要る。[LiveKit の README](https://github.com/livekit/livekit-wakeword) によると、音声合成の費用は、評価用の音声を含めて 1 語あたり約 2.75 ドルである。コード、学習の元になるエンコーダー、重みは Apache-2.0 で、学習したモデルは学習した人のものになる（[LiveKit の記事](https://livekit.com/blog/livekit-wakeword-2)）。

ウェイクワードは「イメリス」とする（オーナーの指定）。日本語では、似た言葉が自動では追加されないので、`--hard-negative` で指定する。

```sh
lk cloud auth      # ブラウザでログインする
lk app env -w      # LIVEKIT_URL、LIVEKIT_API_KEY、LIVEKIT_API_SECRET を .env.local に書く。コミットしない
set -a && source .env.local && set +a
uv venv --python 3.12 && source .venv/bin/activate && uv pip install "livekit-wakeword[train]==2.2.0"
python lkw.py setup --yes --wakeword "イメリス" --language ja --eval \
  --hard-negative "イギリス" --hard-negative "アイリス" --hard-negative "アマリリス" --hard-negative "クラリス" \
  --hard-negative "イメージ" --hard-negative "エリス" --hard-negative "メリット" --hard-negative "メリークリスマス"
python lkw.py train --wakeword "イメリス" --type standard   # この行だけは、下の「テレビの声の重ね方」を足して実行する
python lkw.py eval --wakeword "イメリス" --json
```

lkw.py は、livekit-wakeword の CLI に、使う音声合成のモデルの指定だけを足す。既定の 3 つのうち cartesia/sonic-3 は、30 声の大半が「イメリス」を別の読みで話したので外す。livekit-wakeword 2.2.0 の CLI と設定には、音声合成のモデルを選ぶ項目が無いため、非公開の関数を置き換えている。

```python
import json
from livekit.wakeword_train import cli, pipeline
original = pipeline._knobs
pipeline._knobs = lambda *a, **k: {**original(*a, **k), "tts__models": json.dumps(["inworld/inworld-tts-2", "xai/tts-1"])}
if __name__ == "__main__":
    cli.app()
```

#### テレビの声の重ね方

いまのモデル imeris_2.onnx は、train のときだけ、ほかの人の声を重ねる設定を、次の値に替えて学習した。既定の設定では、1 人の声が大きく重なる例が少なく、近くのテレビの声が大きいときに、約半分を検出しなかったためである。

| livekit-wakeword の設定 | 既定 | imeris_2.onnx |
|---|---|---|
| p_babble（雑音の代わりに、別の人の声を重ねる割合） | 0.15 | 0.5 |
| p_party（同時に話す人の声を重ねる割合） | 0.3 | 0.5 |
| party_talkers（同時に話す人数） | 2〜4 | 1〜3 |
| party_sir_db（同時に話す人の声が、ウェイクワードの声より何 dB 小さいか） | 5〜15 | 0〜15 |

livekit-wakeword 2.2.0 の CLI と設定のファイルには、この 4 つを替える項目が無いため、上の lkw.py の `if __name__` の前に、次の処理を足す。校正の設定は替えない。

```python
from dataclasses import replace
from livekit.wakeword_train import loop
train = loop.train
loop.train = lambda det, dataset, cfg, **k: train(det, dataset, replace(
    cfg, workers=3, aug=replace(cfg.aug, p_babble=0.5, p_party=0.5, party_talkers=(1, 3), party_sir_db=(0.0, 15.0))), **k)
```

workers を 6 から 3 に減らすのは、メモリを節約するためである。

モデルは、2027-01-02 に、音声合成の 1,650 件（36 声）で学習した。学習は GTX 1660 SUPER で約 14 分、使うメモリは最大約 6.6 GB である。音声合成の費用の見積もりは、評価用の 1,150 件を含めて約 0.72 ドルである。重ね方だけを替えて学習し直すときは、合成済みの音声を使うので、費用はかからない。

出力のファイル名は、ウェイクワードの文字列になる。アプリに入れるときは、ASCII の名前（imeris_2.onnx）にする。スコアのキーは、読み込んだファイルの名前から決まる。モデルを替えるときは、ファイルの名前も替える。スコアの範囲はモデルごとに違うので、前の閾値のまま新しいモデルを読み込むと、検出しないことがある。

学習したモデルは、素材リポジトリの wake-word/ に置き、[assets.txt](../.github/scripts/ios/assets.txt) と、アバターの設定（IMERIS.json の wakeWord の phrase、model、threshold）に書く。model が空のアバターでは、メニューに「聞き取り方」を出さない。

### 測定の結果

モデルは imeris_2.onnx、閾値は 0.57 とする。前のモデル（imeris.onnx、閾値 0.75）と比べた結果を示す。

次の表は、新しいモデルの選択に使っていない音声での比較である。条件は、測定の前に決めた。検出率の 2 つの条件（生活音、静か）は、VOICEVOX の 432 件にも当てはめた。この 432 件は、モデルの選択にも使った音声である。生活音は 96.3% から 94.7%（1.6 ポイントの低下）、静かは 99.1% から 99.5% で、どちらも条件を満たした。

| 項目 | 合格の条件 | imeris.onnx（0.75） | imeris_2.onnx（0.57） |
|---|---|---|---|
| 誤起動: 自然な声 2.25 時間 | 増えない | 1 回 | 0 回 |
| 誤起動: テレビに近い音声 1.66 時間 | 増えない | 1 回 | 1 回 |
| 似た言葉 100 件の誤検出 | 増えない | 7 件 | 4 件 |
| 検出率: テレビの声 5 dB（81 件） | 5 ポイント以上高い | 79.0% | 86.4% |
| 検出率: 生活音 10 dB と 5 dB（162 件） | 低下が 2 ポイント以内 | 99.4% | 98.1% |
| 検出率: 静か（162 件） | 低下が 2 ポイント以内 | 100% | 100% |

- 検出率は、LiveKit で合成した、学習に使っていない声で測った。dB は、声と、混ぜた音の大きさの差（SNR）である。
- 自然な声は、Wikimedia Commons の会見、会議、番組（CC BY）と、LibriVox の朗読（パブリックドメイン）である。テレビに近い音声は、ナレーションと音楽が重なった録音と、2 人の声と音楽を重ねた音声である。
- 似た言葉は、学習に入れていない 25 語を、VOICEVOX の 4 話者が言ったものである。「意味です」は、どちらのモデルも 4 件のうち 3 件を誤って検出した。
- テレビの声 5 dB の差は、81 件のうち 6 件である。この 81 件は、前のモデルを学習したときの評価にも使った。
- 誤起動の回数は少ないので、減ったとは言えない。

次の表は、モデルと閾値を選ぶときに使った音声での値である。選ぶときに使ったので、実際よりよい可能性がある。

| 項目 | imeris.onnx（0.75） | imeris_2.onnx（0.57） |
|---|---|---|
| 放送の声 6.52 時間の誤起動 | 3 回 | 0 回 |
| 静か | 99.1% | 99.5% |
| 生活音 10 dB | 95.4% | 92.6% |
| 生活音 5 dB | 97.2% | 96.8% |
| テレビの声 10 dB | 80.1% | 80.6% |
| テレビの声 5 dB | 52.3% | 60.2% |

- 検出率は、VOICEVOX の 24 話者の 216 件（「イメリス」とだけ言った 72 件と、「イメリス、明日の天気は？」のように続けて話した 144 件）の値である。「静か」は、普通の声と小さい声の 2 条件を合わせた値である。
- 放送の声は、ReazonSpeech の test の短い録音を、0.5 秒の無音でつないだものである。スコアの最大は 0.561 で、閾値との差は 0.01 しかない。
- 生活音は、学習の雑音と同じデータセット（DEMAND）なので、実際より高い可能性がある。10 dB での検出率は、前のモデルより 2.8 ポイント低い。
- 学習に入れた似た言葉を、別の声で言った 500 件では、「イメージ」2 件と「クラリス」1 件を誤って検出した。
- 検出したあとの 10 秒は、次の検出を数えない。

imeris_2.onnx のスコアは、前のモデルより低い。ウェイクワードを言った音声での最大は、前のモデルが 0.874、imeris_2.onnx が 0.720 である。閾値を 0.72 より高くすると、検出しない。

音声合成だけで測った検出率は、実際の利用者の検出率を保証しない（wakeword-bench の README）。実機での検出漏れと誤起動は、オーナーの利用時のログで確認する。
