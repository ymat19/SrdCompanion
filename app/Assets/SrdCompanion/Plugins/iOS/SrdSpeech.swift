import Accelerate
import AVFoundation
import CoreMedia
import Foundation
import os
import SherpaOnnx
import UIKit

@_silgen_name("SrdBackchannel_Create") private func srdBackchannelCreate() -> OpaquePointer
@_silgen_name("SrdBackchannel_Push") private func srdBackchannelPush(_ state: OpaquePointer, _ samples: UnsafePointer<Float>, _ count: Int32) -> Int32

// SpeechAnalyzerListener.cs から呼ぶ。マイクの音声を SpeechPipeline に流し、出来事を 1 件ずつ JSON（NativeEvent）で
// C# に返す。C# は JsonUtility で読む。
public typealias SrdSpeechCallback = @convention(c) (UnsafePointer<CChar>?) -> Void

// kind は permission、session、model、format、app、listening（listening に状態）、engine（engineRunning に状態）、
// level（levelDb と engineRunning）、partial（聞き取っている発話の、表示用の確定と volatile をつないだ文。区切ったら空）、
// turn（話し終えたとみなした発話の、確定だけの全文）、turnInfo（区切りの理由と数。文字は含めない）、pipeline（解析の
// セッションを新しく作ったこと）、voiceProcessing（エンジンを付け直すたびの voice processing の状態と、無効なら理由）、
// replyLevel（返答の再生中の入力の level の最大と再生の長さ）、
// display（待たせていた ELF-MN1 への接続を、始めてよい。Item 92）、
// audioOutput（listening が false なら Unity の出力を止め、true なら始める。Item 92）、
// inputCheck（入力を開いた直後と経路が変わった直後に、0 のサンプルが来た長さと、起動からの回数。Item 92）、
// zeroTrial（0 のサンプルが続くときに試した操作と、その結果）、inputState（入力の設定と ELF-MN1 の状態）、inputClock（実際の
// サンプルレートと、0 に変わった位置）、audioLog（0 に変わった前後と、音がある入力を開いた前後の、iOS の音声のログ）、
// inputOpen（入力を開いた時点の、画面の数、経路が変わってからの秒など）、
// echoCancelledInput、error、観測（Item 46）の obsLevel（512 サンプルごとの peak と RMS を約 1 秒ごとに 1 行）、
// obsResult（表示用と本文用の結果ごとの range、語ごとの始まりと終わり、文字数、isFinal、resultsFinalizationTime。
// 64 語を超えた分は obsWords に続ける）、obsCheck（発話の途中の 250ms ごとの区切りの判定の値）。どの出来事にも swiftMs と position を付ける。
// Item 47 の vadModel（VAD がモデルを読み込んだ結果と設定値）、obsVad（sherpa-onnx の VAD が確定した区間と、
// 発話区間の開始）、obsVadTime（約 1 秒ごとの推論時間）、vadReset（VAD のリセット）。VAD が返した発話区間の終わりでも区切る。
// backchannel（利用者が話している間に、うなずきと相槌を返してよい時点。SrdBackchannel.mm。text は、うなずく時点が cue、相槌を打つ時点が、
// 利用者の声が途切れていれば pause、話していれば speech）。
// vadStart と vadEnd（VAD が発話区間に入った、出た。C# が返答の再生中の割り込みに使う。text は空）。
// othersVoice（利用者が話し終えたあとも、ほかの声で発話区間が続いている間に入った、出た。text は start か end）。
// wake（ウェイクワードを検出した）、wakeModel（モデルを読み込んだ）、wakeFailed（検出器を使えない）、obsWake（60 秒ごとの推論時間とスコア。
// SrdWakeWord.swift）。
// Item 58 の soundModel、obsSound、obsSoundTime、soundError（SrdSound.swift。SoundAnalysis の speech の confidence）。
// text は人が読む説明か、認識した文字で、状態を見るのには使わない。final は C# に送らない。
// CompanionScreen が final で表示を消すので、partial に確定もつないで送る。
// C# の SrdSpeechEvent と同じ形。JsonUtility は欠けた欄を既定値にするので、使わない欄も常に入れる。
struct NativeEvent: Encodable {
    var kind: String
    var text = ""
    var listening = false
    var engineRunning = false
    var levelDb = 0.0
    // 観測（Item 46）: emit を呼んだ Swift の時刻（systemUptime、ミリ秒）と、そのときまでにマイクから受け取り、解析器の
    // 形式に変換し終えた音声の、時間軸の位置（秒）。聞き取りを止めている間と、区切りで解析器が替わる間の、解析器に
    // 渡していない音声も数える。C# のログの時刻は、メインスレッドに渡ってからの時刻なので、順序はこの 2 つで並べ直す。
    var swiftMs = 0.0
    var position = 0.0
    // echoDelay の出来事だけに入れる。SrdEcho が測った、返答の声がマイクに届くまでの遅れ（ミリ秒）。
    var echoDelayMs = 0.0
    // Item 36（設計書 4.2.1）。partial の出来事だけに入れる。表示用の最新の結果の Result.range の end（全体の時間軸の秒）。無ければ -1。
    var heardEnd = -1.0
    // turn の出来事だけに入れる。確定の語ごとの、text の中の文字の位置と start（秒）を「位置:start;位置:start」でつないだ文字列。
    var runs = ""
    // turn の出来事だけに入れる。物音から認識した疑いがある（isLikelyNoise）。
    var likelyNoise = false
    // level の出来事だけに入れる。DeviceHealth が、どの方式と経路で音が入ったかと、入らない理由を区別するために使う。
    var inputMethod = ""
    var inputRoute = ""
    // 解析器に渡す前の入力に音があるか。levelDb は、解析器の準備が終わるまで、音が来ていても -160 になる。
    var inputSound = false
    var inputZero = false
    // voice processing は、無音を 0 のサンプルで渡すことがある。
    var zeroIsNormal = false
    // zeroSteps をすべて試しても、0 のサンプルが続いているか。
    var zeroActionsDone = false
}

@_cdecl("SrdSpeech_Start")
public func SrdSpeech_Start(_ callback: SrdSpeechCallback, _ locale: UnsafePointer<CChar>) {
    SrdSpeech.shared.start(callback: callback, localeIdentifier: String(cString: locale))
}

// 話し終えたとみなす無音の秒と、送る発話の最短の秒。ChatdollKit の AIAvatar が会話の状態ごとに
// ISpeechListener.ChangeSessionConfig で渡す値を、SpeechAnalyzerListener がそのまま渡す。Start の前に呼ばれてもよい。
@_cdecl("SrdSpeech_SetTurnConfig")
public func SrdSpeech_SetTurnConfig(_ silenceSeconds: Double, _ minSpeechSeconds: Double) {
    SrdSpeech.shared.setTurnConfig(silenceSeconds: silenceSeconds, minSpeechSeconds: minSpeechSeconds)
}

// ミュートと試し聞きの間は false にする。その間の音声は解析器に渡さず、区切る前の発話も破棄する。
@_cdecl("SrdSpeech_SetListening")
public func SrdSpeech_SetListening(_ listening: Int32) {
    SrdSpeech.shared.setListening(listening != 0)
}

// 返答の音声を再生している間は 1、終わったら 0。SpeechAnalyzerListener が、ChatdollKit の SpeechController が待つ
// AudioSource.isPlaying の変化で呼ぶ。その間の音声は SpeechAnalyzer に渡さない（VAD には渡す）。その間の入力の音量の最大を、
// 終わったときにログに出す。
// 0 は再生していない、1 は返答の文、2 は返答を待つ間の一言（Item 94）。
@_cdecl("SrdSpeech_SetReplyPlaying")
public func SrdSpeech_SetReplyPlaying(_ playing: Int32) {
    SrdSpeech.shared.setReplyPlaying(playing != 0, interjection: playing == 2)
}

// 対話が続いている間（考えている間と、文と文の間を含む）と、AudioSource が鳴っている間は 1、どちらでもなければ 0。
// SpeechAnalyzerListener が、変わったときに呼ぶ。
@_cdecl("SrdSpeech_SetVoiceActive")
public func SrdSpeech_SetVoiceActive(_ active: Int32) {
    SrdSpeech.shared.setVoiceActive(active != 0)
}

// 音楽、踊りの曲、環境音が鳴っている間は 1。SpeechAnalyzerListener が、変わったときに呼ぶ。
@_cdecl("SrdSpeech_SetMusicPlaying")
public func SrdSpeech_SetMusicPlaying(_ playing: Int32) {
    SrdSpeech.shared.setMusicPlaying(playing != 0)
}

// Item 36。Unity の AudioListener の OnAudioFilterRead（オーディオスレッド）から、鳴らした音声の最終のミックスを渡す。
// data はインターリーブの float で、count はサンプルの数（フレーム数 × チャンネル数）。AEC の参照信号に使う。
@_cdecl("SrdSpeech_PushReference")
public func SrdSpeech_PushReference(_ data: UnsafePointer<Float>, _ count: Int32, _ channels: Int32, _ sampleRate: Int32) {
    SrdSpeech.shared.echo.pushReference(data, count: Int(count), channels: Int(channels), sampleRate: Double(sampleRate))
}

// SpeechAnalyzerListener が、返答の再生中に VAD の発話区間が BargeInMinDuration 続いたときに呼ぶ（Item 36）。返答は止めず、保持した
// 音声を SpeechAnalyzer に渡し始める。position は、発話区間を数え始めた位置（Swift の時間軸の秒）。
@_cdecl("SrdSpeech_BargeIn")
public func SrdSpeech_BargeIn(_ position: Double) {
    SrdSpeech.shared.bargeIn(from: position)
}

// Item 36。SpeechAnalyzerListener が、途中経過と返答の文を比べる前に、同じ読み（ひらがな）にそろえるために呼ぶ。SpeechAnalyzer の結果と
// 返答の文は、どちらも漢字かなまじりで、同じ語でも表記が揺れる。読みは、iOS 標準の CFStringTokenizer の
// kCFStringTokenizerAttributeLatinTranscription を、CFStringTransform の kCFStringTransformLatinHiragana でひらがなにして得る。
// out に UTF-8 で最大 capacity - 1 バイト書き、書いたバイト数を返す。足りなければ -1 を返す。
@_cdecl("SrdSpeech_Reading")
public func SrdSpeech_Reading(_ text: UnsafePointer<CChar>, _ out: UnsafeMutablePointer<CChar>, _ capacity: Int32) -> Int32 {
    let reading = SrdSpeech.reading(of: String(cString: text))
    let bytes = Array(reading.utf8)
    guard bytes.count < Int(capacity) else { return -1 }
    for (i, byte) in bytes.enumerated() {
        out[i] = CChar(bitPattern: byte)
    }
    out[bytes.count] = 0
    return Int32(bytes.count)
}

// ウェイクワードのモデル（StreamingAssets からのパス）と、検出とみなすスコアを渡す。モデルのファイルが無ければ 0 を返す。
@_cdecl("SrdSpeech_LoadWakeWord")
public func SrdSpeech_LoadWakeWord(_ path: UnsafePointer<CChar>, _ threshold: Float) -> Int32 {
    SrdSpeech.shared.loadWakeWord(path: String(cString: path), threshold: threshold) ? 1 : 0
}

// 1 なら、ウェイクワードを検出するまで、音声を SpeechAnalyzer に渡さない。検出したら、自分で解除して wake の出来事を送る。0 なら、
// 検出を待たずに渡す。
@_cdecl("SrdSpeech_WaitForWakeWord")
public func SrdSpeech_WaitForWakeWord(_ waiting: Int32) {
    SrdSpeech.shared.waitForWakeWord(waiting != 0)
}

// ChatdollKit の DialogProcessor.OnEndAsync（対話ごとに 1 回）で呼ぶ。SpeechAnalyzerListener が、聞き取っている間だけ呼ぶ。
@_cdecl("SrdSpeech_DialogEnded")
public func SrdSpeech_DialogEnded() {
    SrdSpeech.shared.dialogEnded()
}

// DeviceHealth が、マイクの音が入らないときに、メインスレッドで呼ぶ。AVAudioEngine に切り替えたら 1。
@_cdecl("SrdSpeech_UseProvenInput")
public func SrdSpeech_UseProvenInput() -> Int32 {
    SrdSpeech.shared.useProvenInput() ? 1 : 0
}

// SrdDisplaySwitch が、ELF-MN1 に接続する前にメインスレッドで呼ぶ。1 なら、接続を待つ。待つのをやめる時点は、event の display で知らせる。
@_cdecl("SrdSpeech_HoldsDisplay")
public func SrdSpeech_HoldsDisplay() -> Int32 {
    SrdSpeech.shared.holdsDisplay ? 1 : 0
}

final class SrdSpeech: @unchecked Sendable {
    static let shared = SrdSpeech()
    // 端末のシステムログ（Console や log stream）で、subsystem と category を絞って読めるようにする。
    private static let permissionLog = Logger(subsystem: "com.ymat19.srdcompanion", category: "permission")
    private static let audioLog = Logger(subsystem: "com.ymat19.srdcompanion", category: "audio")
    private static let speechLog = Logger(subsystem: "com.ymat19.srdcompanion", category: "speech")

    private var callback: SrdSpeechCallback?
    private let sound = SrdSound(report: { kind, text in SrdSpeech.shared.emit(kind, text) })
    // Item 36。返答の声を参照信号にした AEC（SrdEcho.swift）。返答の再生中も SpeechAnalyzer に渡してよいかが変わったら、
    // aec の出来事（listening にその値）で C# に知らせる。C# は、その間、途中経過の割り込みを返答の再生中も受ける。
    let echo = SrdEcho(report: { kind, text in SrdSpeech.shared.emit(kind, text) })

    // Item 36: SrdEcho の、返答の再生中も SpeechAnalyzer に渡してよいかが変わったことを、aec の出来事（listening にその値）で C# に知らせる。
    // Item 36: 返答の声がマイクに届くまでの遅れ。SpeechAnalyzerListener が、文のあとのエコーの残りを見る長さに使う。
    private func emitEchoDelay(_ milliseconds: Double) {
        emit(NativeEvent(kind: "echoDelay", text: "返答の声がマイクに届くまでの遅れ \(Self.seconds(milliseconds)) ms", echoDelayMs: milliseconds))
    }

    // Item 36。text のひらがなの読み。トークンごとに Latin transcription を得て、ひらがなに変換する。得られないトークンは元の文字のまま。
    static func reading(of text: String) -> String {
        // NSLocale と CFLocale は toll-free bridging なので、unsafeBitCast で渡す。CFLocaleCreate は、識別子の型が CFLocaleIdentifier で、
        // 文字列から作れなかった（ios-plugins のコンパイルエラー）。
        let source = text as NSString
        let tokenizer = CFStringTokenizerCreate(kCFAllocatorDefault, text as CFString, CFRangeMake(0, source.length),
                                                kCFStringTokenizerUnitWord, unsafeBitCast(NSLocale(localeIdentifier: "ja_JP"), to: CFLocale.self))
        var result = ""
        var type = CFStringTokenizerAdvanceToNextToken(tokenizer)
        var last = 0
        while !type.isEmpty {
            let range = CFStringTokenizerGetCurrentTokenRange(tokenizer)
            if range.location > last {
                result += source.substring(with: NSRange(location: last, length: range.location - last))
            }
            let original = source.substring(with: NSRange(location: range.location, length: range.length))
            if let latin = CFStringTokenizerCopyCurrentTokenAttribute(tokenizer, kCFStringTokenizerAttributeLatinTranscription) as? String {
                let mutable = NSMutableString(string: latin)
                if CFStringTransform(mutable as CFMutableString, nil, kCFStringTransformLatinHiragana, false) {
                    result += mutable as String
                } else {
                    result += original
                }
            } else {
                result += original
            }
            last = range.location + range.length
            type = CFStringTokenizerAdvanceToNextToken(tokenizer)
        }
        if last < source.length {
            result += source.substring(from: last)
        }
        return result
    }

    private func emitEchoPasses(_ passes: Bool) {
        emit(NativeEvent(kind: "aec", text: passes ? "返答の再生中も SpeechAnalyzer に渡す" : "返答の再生中は SpeechAnalyzer に渡さない", listening: passes))
    }
    // voice processing を外せなかったときに作り直すので var。メインスレッドだけが触る。
    private var engine = AVAudioEngine()
    // ELF-MN1 の経路の入力。この経路では、AVAudioEngine を開始しない（理由は SrdInputUnit）。メインスレッドだけが触る。
    private var inputUnit: SrdInputUnit?
    private var inputUnitStartedAt: TimeInterval = 0
    private var inputUnitSessionRate: Double = 0
    private var inputRunning: Bool { inputUnit?.isRunning ?? engine.isRunning }
    // 動いているはずの入力ユニットから、音声がこの秒数来なければ、開始し直す。
    private static let inputUnitStallSeconds: TimeInterval = 2
    // RemoteIO を使えないとき、聞き取りを失わないよう、AVAudioEngine で入力を開く（inputUnitGivenUp）。使えないとみなすのは、
    // 開始したのに音声が 1 度も来ないことが続いた回数か、開始の失敗が続いた秒数がここの値に達したとき。開始の失敗を回数で
    // 数えないのは、250 ms ごとにリトライするので、1 秒未満の一時的な失敗でも達するため。
    private var inputUnitGivenUp = false
    private var inputUnitSilentStarts = 0
    private static let inputUnitSilentStartLimit = 3
    private var inputUnitStartFailingSince: TimeInterval?
    private var inputUnitStartFailedAt: TimeInterval = 0
    private static let inputUnitStartFailingLimitSeconds: TimeInterval = 2
    // 起動してから、RemoteIO の音声が 1 度でも来たか。来ていなければ、動いているのに音声が来ない開始 1 回で AVAudioEngine に切り替える。
    private var inputUnitDelivered = false
    // RemoteIO は 0 のサンプルだけを返し、AVAudioEngine では音が入ったときに、AVAudioEngine で最後に音が入った時刻。値がある間は、
    // アプリに戻っても RemoteIO から試し直さない。保存しないのは、起動し直したときに、RemoteIO が直っているかを確認するため。
    private var preferredEngineSoundAt: TimeInterval?
    // AVAudioEngine で音が入らない状態がこの秒だけ続いたら、理由を問わず RemoteIO に戻す。接続した直後に、0 が約 1.7 秒続いてから
    // 音が入った回があるので、それより長くする。
    private static let preferredEngineLimitSeconds: TimeInterval = 3
    // waitForUSBInput が待ち始めた時刻と、USBAudio を入力に指定した回数と時刻。切り替わるまで、この秒数おきに指定する。
    private var usbWaitStartedAt: TimeInterval?
    private var usbRequests = 0
    private var usbRequestedAt: TimeInterval = 0
    private static let usbRequestIntervalSeconds: TimeInterval = 1
    // 入力から音が来ない状態の監視（superviseInput）。どの分岐で止まっても、ここで検出して回復させる。分岐ごとの上限だけに頼らないのは、
    // 上限の無い待ちが 1 つ残っていて、マイクが 1 度も開かなかったため（ビルド 683）。メインスレッドだけが触る。
    private var inputGapStartedAt: TimeInterval?
    private var inputGapReported = false
    private var inputRecoveries = 0
    private var nextRecoveryAfter: TimeInterval = 0
    // ログに ERROR を出し、最初の回復を始めるまでの秒。正常な起動でも、セッションを有効にするのに約 4 秒かかった（ビルド 683）。
    private static let inputGapLimitSeconds: TimeInterval = 10
    // 2 回目からの回復までの秒。最後の値を繰り返す。回復のたびに、アプリの音声を約 1.5 秒止めるため、間隔を延ばす。
    private static let recoveryIntervalSeconds: [TimeInterval] = [10, 20, 40, 60]
    // 対話の間は、声を止めないよう回復を待つ。対話が終わらない場合に備えて、待ち始めてからこの秒を過ぎたら回復させる。
    private var recoveryVoiceWaitStartedAt: TimeInterval?
    private static let recoveryVoiceWaitSeconds: TimeInterval = 180
    // 最後に入力を開いた時刻と、音が来なくなってから開いた回数。開いた直後だけ音が入ることがあるので、soundReturnedSeconds 続くまでは、
    // 戻ったとみなさない。この回数だけ開いても続かなければ、開いては止まることを繰り返しているとみなす。
    private var inputOpenedAt: TimeInterval = 0
    private var inputOpensInGap = 0
    private var inputOpenedWithUnit = false
    private static let inputOpensLimit = 5
    // USBAudio が使えるのに、経路の入力か出力が空のとき、経路が決まるのを待つ秒。過ぎたら、AVAudioEngine で開いてみる。
    private var routeWaitStartedAt: TimeInterval?
    private static let routeWaitSeconds: TimeInterval = 2
    // RemoteIO の音声がこの秒より短く途切れたら、音声が来なかった開始と同じに数える。
    private static let inputUnitStableSeconds: TimeInterval = 5
    // 0 のサンプルだけになる症状を防げたか、戻ったかを、ログの数字で比べるための集計（Item 92）。起動からの合計。
    // メインスレッドだけが触る。
    private var routeChangesWhileRunning = 0
    private var inputStopsBySystem = 0
    private var zeroInputCount = 0
    private var zeroInputRecoveries = 0
    // 0 のサンプルだけになってから、音が戻るまで true。フォアグラウンドへの復帰で zeroReopened を戻しても、同じ症状を
    // もう 1 回と数えない。
    private var zeroInputOngoing = false
    private struct InputCheck {
        let label: String
        let method: String
        let startedAt: TimeInterval
        var seconds = 0.0
        var zeroSeconds = 0.0
        var firstSoundAt: Double?
        var peak: Float = 0
    }
    // 入力を開いた直後か、経路が変わった直後の音声の集計。lock の中で触る。
    private var inputCheck: InputCheck?
    private static let inputCheckSeconds = 5.0
    // 音声が来ないときに、来た分だけで結果を出すまでの秒数。
    private static let inputCheckGiveUpSeconds: TimeInterval = 10
    private var configurationObserver: NSObjectProtocol?
    private var localeIdentifier = ""
    // 起動時の準備（モデルの取得など）に失敗したとき、やり直すまでの秒。こちらで決めた値で、Apple の文書に、
    // 準備の失敗からやり直すまでの値は無い。
    private static let pipelineRetrySeconds: TimeInterval = 5
    // 区切りを始めてから、解析器を終える処理（finish）が戻らないとき、その解析器を手放して新しい解析器で聞き取りを続ける
    // までの秒。こちらで決めた値で、Apple の文書に、finalizeAndFinishThroughEndOfInput() が戻るまでの時間の値は無い。
    // ビルド 414、422、448 で、区切りの API を呼んでから結果の列が終わるまでは 31 件で最大 0.16 秒だったので、その 12 倍強にする。
    // 待ち続けないのは、戻らない場合に、利用者が操作するまで聞き取りが止まるため（ビルド 448 で 447 秒以上止まった）。
    // 手放しても、本文用で確定していない音声は新しい解析器に渡し直すので、入力は破棄しない（abandonStalledFinish）。
    private static let finishAbandonSeconds: TimeInterval = 2.0
    // 解析器が無い状態（新しい解析器の準備か、前の解析器の cancelAndFinishNow を待つ間）がこの秒続いたら、待っている処理は
    // そのまま待ちながら、2 つ目の試行を並べて始める（superviseStart）。こちらで決めた値で、Apple の文書に、準備が戻るまでの
    // 時間の値は無い。ビルド 383〜448 の 88 件で、startPipeline は最大 0.45 秒（中央値 0.05 秒）だったので、その 4 倍強にする。
    // 待っている処理を手放さないのは、遅いだけの準備を手放し続けると、待てば再開する場合にも再開しなくなるため（Item 58）。
    private static let startStallSeconds: TimeInterval = 2.0
    // 2 つ目も戻らなければ、この秒から始めて、倍ずつ延ばしながら次の試行を並べる。並べる数に上限を付けないのは、上限に達したあと
    // すべての試行が戻らないと、マイクが開いているのに、アプリを起動し直すまで聞き取りが始まらないため。間隔を延ばすのは、同時に
    // 準備する SpeechAnalyzer を増やしすぎないため（文書の「The system normally limits simultaneous analyses」に数えられるかは
    // 文書に無い）。どちらも、こちらで決めた値。
    private static let startExtraSeconds: TimeInterval = 10
    private static let startExtraMaxSeconds: TimeInterval = 300
    // モデルのダウンロードの進み具合が、この秒の間変わらなければ、止まったとみなす。こちらで決めた値。
    private static let downloadStallSeconds: TimeInterval = 60
    // 区切りが早すぎた形の目印として、区切ったあと何秒以内に次の発話が始まったら間の秒をログに出すか（コーディネーターの指定）。
    private static let quickNextUtteranceSeconds: Double = 3
    // 語と語の間の無音を、この秒以上で数える（コーディネーターの指定）。
    private static let longGapSeconds: Double = 0.5

    // 以下はマイクのスレッド、結果のタスク、画面へ知らせるループが触るので、lock の中で触る。
    private let lock = NSLock()
    private var pipeline: SpeechPipeline?
    private var restarting = false
    // 解析器の時間軸（変換器と、変換後のフレームの位置）。解析器をまたいで続ける。
    private let timeline = AnalyzerTimeline()
    // 区切りで解析器を終えてから、次の解析器が音声を受けられるようになるまでの間か。
    private var switching = false
    // 解析器が無い間（区切りのあと、区切りのほかで終わったあと、新しい解析器のリトライの間）に聞き取った音声。変換後の
    // まま順にため、次の解析器に先に渡す。時間や量では破棄しない（破棄すると、次の発話の頭を失う）。破棄するのは、聞き取りを
    // 止めたとき（setListening(false)。ミュート、試し聞き）だけ。返答の音声が鳴っている間は、ためずに渡さない（feed）。
    private var pending: [(buffer: AVAudioPCMBuffer, startFrame: Int64)] = []
    // 解析器に渡した音声のうち、次の区切りで新しい解析器に渡し直すかもしれない分（変換後のまま、渡した順）。区切りの候補の
    // 時点で最後の語の終わりより後にある音声は、古い解析器にだけ渡している。次の発話がその間に始まっていると、古い解析器は
    // 語の途中で切れたその冒頭を認識せず、新しい解析器には渡らないので、冒頭を失っていた（ビルド 383 の Sentry のログで、
    // 区切りの直後の発話 5 回がすべて「区切ってから 0.00 秒で次の発話が始まった」）。破棄する位置は、確定の語の終わりと、
    // 語が無い間は、本文用の resultsFinalizationTime（文書:「The audio input time up to which results from this module have
    // been finalized」。その位置より前に、今後認識される語の終わりは来ない）で決める。語が無く VAD が発話を検出していない
    // 間は、渡した位置から vadMaxSpeechSeconds より古い分も破棄する（trimRetained）。
    private var retained: [(buffer: AVAudioPCMBuffer, startFrame: Int64)] = []
    // pending の先頭に置いた、retained から渡し直す分の件数。startPipeline が、ためた分と分けてログに出す。
    private var headCount = 0
    // メモリ不足の通知のうち、まだログに出していない件数と、破棄した音声の秒数（handleMemoryWarning）。
    @MainActor private var memoryWarnings = 0
    @MainActor private var memoryWarningDroppedSeconds: Double = 0
    @MainActor private var memoryWarningReporting = false
    private static let memoryWarningReportSeconds: Double = 60
    // いまの発話の、本文用の module の resultsFinalizationTime（全体の時間軸の秒）。
    private var bodyFinalizedThrough: Double?
    // いまの発話で、語が出る前に resultsFinalizationTime で retained を破棄した位置（秒）。発話ごとに最初の 1 回と、区切りの
    // 時点でログに出す（無音の間に resultsFinalizationTime が進むかは文書に無く、実機のログで確認するため）。
    private var finalizationTrimmedThrough: Double?
    private var finalizationTrimLogged = false
    // いまの発話で、語が無く VAD が発話を検出していないので vadMaxSpeechSeconds より古い保持を破棄したことを、ログに出したか。
    private var idleTrimLogged = false
    // 渡し直した区間（全体の時間軸の秒）と、その区間に前の解析器と新しい解析器が出した語と文字数。同じ音声を別の
    // SpeechAnalyzer に渡し直したときの扱いは、文書に書かれていない（AnalyzerInput の「must not overlap」は 1 つの入力の
    // 中の制約）ので、新しい解析器を終えたときにログで比べる。
    private var carried: (start: Double, end: Double, oldWords: [ClosedRange<Double>], oldChars: Int, newWords: [ClosedRange<Double>], newChars: Int)?
    // いまの発話で、本文用の module が出した確定の範囲と文字数（渡し直した区間に、前の解析器が出した文字数を数える）。
    private var bodyPieces: [(start: Double, end: Double, chars: Int)] = []
    // 区切りで finish を呼んでいる解析器と、区切りを始めた時刻（systemUptime）と generation。戻らない間のログと、
    // finishAbandonSeconds で手放す処理に使う。手放したら nil にする。
    private var finishingPipeline: SpeechPipeline?
    private var finishingSince: TimeInterval = 0
    private var finishingGeneration = 0
    // 区切りを始めたときに finishTurn に渡した、比べる無音、ChatdollKit の最短、VAD の区間の終わり。手放す処理
    // （abandonStalledFinish）が、受け取った確定を送る前の確認に使う。
    private var finishingCompared: Double = 0
    private var finishingMinSpeech: Double = 0
    private var finishingVadEnd: Double?
    // いまの発話で、解析器を失った区切り（finish の例外か、手放す処理）で「続ける」を選んだときの bodyWordEnd。外側の nil は
    // 選んでいないこと。次に解析器を失ったときに、この値から bodyWordEnd が進んでいなければ、受け取った確定を送って発話を
    // 終える。回数や秒で打ち切らないのは、どこで送るかの値が Apple の文書に無いため。確定が増えたかだけで判断する。
    private var lostBodyWordEnd: Double??
    // 手放したが、finish がまだ戻っていない解析器の数。戻らない解析器を解放する API は無いので、残った数をログで数える。
    private var abandonedOutstanding = 0
    private var lastStallLogSecond = 0
    // lastStallLogSecond を数えている、待っているものの名前。替わったら 0 から数え直す。
    private var lastStallWhat: String?
    // 区切りの finish を連続して手放した回数。finish が戻った区切りで 0 に戻す。
    private var finishAbandonCount = 0
    // 解析器を作る処理の監視（superviseStart）。startRound は準備の回の通し番号で、試行が成功して self.pipeline に入れるたびに
    // 1 進める。番号が違う試行は、あとで戻っても使わない（ほかの試行が先に使われた）。startWorkers は、いまの回で動いている
    // 試行の数。lateWorkers は、前の回の試行で、まだ戻っていない数（ログだけに使う）。
    private var startRound = 0
    private var startWorkers = 0
    private var lateWorkers = 0
    // いまの回で、最後に待ち始めた処理（start か stop）の開始の時刻。nil の間は監視しない（解析器があるときと、リトライの前に
    // pipelineRetrySeconds を待つ間）。
    private var startWaitSince: TimeInterval?
    // 最後に待ち始めた処理が start なら、その解析器。stop なら nil。
    private var startingPipeline: SpeechPipeline?
    // startingPipeline が nil の間に待っているもの（ログに使う）。
    private var startWaitWhat = ""
    private var lastStartStallLogSecond = 0
    // モデルをダウンロードしているのを監視が見た解析器と、初めて見た時刻、ダウンロードが終わったのを見たときの秒。
    // ダウンロードの秒を、2 つ目の試行を始めるまでの経過に含めないために使う（superviseStart）。監視の lock の中だけで書く。
    private var downloadSeenPipeline: SpeechPipeline?
    private var downloadSeenSince: TimeInterval?
    private var downloadSeconds: Double?
    // ダウンロードの進み具合と、それが最後に変わった時刻。
    private var downloadFraction: Double?
    private var downloadMovedAt: TimeInterval = 0
    private var peak: Float = 0
    private var feedError: String?
    // 観測（Item 46）: 解析器の形式に変換し終えた音声の位置（timeline.position。解析器に渡していない音声も数える）。
    // emit が行に付ける。lock を取らずに読めるよう、別の positionLock で守る（emit は lock の中から呼ばれないが、
    // 呼ばれても lock と順序が交わらない）。
    private let positionLock = NSLock()
    private var fedPosition: Double = 0
    // 観測（Item 46）: obsResult と、その続きの obsWords を結び付ける、結果ごとの通し番号。positionLock で守る。
    private var observeResultSeq = 0
    // obsResult と obsWords の 1 行に書く語の数の上限。1 語は「19.26-19.40」の 11 文字と区切りで、64 語で約 770 文字。
    // いまの turnInfo の長い行（900 文字前後）と同じ程度にする。超えた分は破棄せずに、次の obsWords の行に書く。
    private static let observeWordsPerLine = 64
    // 観測（Item 46）: 16000Hz に変換した音声の、512 サンプル（Silero VAD の 1 回の判定と同じ 32ms）ごとの peak と
    // RMS。31 区間（約 1 秒）で 1 行にする。feed の中だけで触る。
    private static let observeChunkFrames = 512
    private static let observeChunksPerLine = 31
    private var observeChunkPeak: Float = 0
    private var observeChunkSquares: Double = 0
    private var observeChunkFill = 0
    private var observeLineStart: Double?
    private var observeValues: [(peak: Int, rms: Int)] = []
    // 直近の区間ごとの音量。obsLevel は間引くので、区切った発話の音量を後から調べられるよう、間引かずに持つ。levelLock の中で触る。
    private let levelLock = NSLock()
    private var recentLevels: [(at: Double, peak: Int, rms: Int)] = []
    private static let recentLevelsKept = 1000
    // Item 47: sherpa-onnx の VAD。発話区間の終わりで区切る。VAD が発話を検出している間は、checkTurn で区切らない。sherpa-onnx に排他制御が無いので、
    // VAD に触る処理はすべて vadLock の中で行う。lock と分けるのは、推論の間、区切りの処理を待たせないため。
    private let vadLock = NSLock()
    // VAD を作る（モデルを読み込む）キュー。メインスレッドで読み込むと、その間 Unity のフレームが止まるため。シリアルなので、
    // ChatdollKit の値が続けて変わっても、最後の値の VAD が最後に入れ替わる。
    private let vadQueue = DispatchQueue(label: "com.ymat19.srdcompanion.vad")
    private var vad: SherpaOnnxVoiceActivityDetectorWrapper?
    // silero-vad v6.3。v6.2.1（vad）は、雑音を渡し続けたあとの短い声と小さい声を検出しにくいので、どちらかが検出すれば、
    // 利用者が話していると C# に知らせる（vadStart、vadEnd）。返答と一言のエコーが届く間は、v6.3 の開始が v6.2.1 の 5〜6 倍に増えるので、
    // vad だけを使う。
    // 発話を区切るときに、どちらかの区間の終わりで区切る方式にしないのは、話の途中の間で発話が分かれる回数が、v6.2.1 だけのときの 2 倍以上になるため
    // （シミュレーション）。v6.2.1 が検出した発話は、両方が無音になったら区切る（pendingEnd）。v6.3 だけが検出した発話は、認識結果でも無音のときに
    // 区切る（checkTurn）。
    private var fineVad: SrdFineVad?
    private var musicLevel = MusicLevel()
    // fineVad のいまの区間を、利用者の声とみなしている。
    private var fineAccepted = false
    // C# に知らせている状態。vadSpeaking は vad だけの状態で、割り込みと一言のエコーの判定が使う。
    private var userSpeaking = false
    // fineVad の区間を利用者の声とみなした位置（vadStarts と同じく、直近の分だけ）と、最後の区間の終わり。
    private var fineStarts: [Double] = []
    private var fineEnd: Double?
    // しきい値を下げた fineVad（SrdFineVad.Voice の maybe と faint）が、最後に声に反応していた位置。fineAccepted と違い、音楽や返答のエコーへの反応も含む。
    private var maybeVoiceEnd = -Double.infinity
    private var faintVoiceEnd = -Double.infinity
    // 最後に、音楽と環境音より大きい音があった位置（MusicLevel.exceededNow）。
    private var aboveMusicEnd = -Double.infinity
    // しきい値を下げた vad（SrdFineVad.Voice の hinted）が、最後に声に反応していた位置。
    private var hintedEnd = -Double.infinity
    // 無音の短い v6.3（SrdFineVad.Voice の steady）が、最後に声に反応していた位置。
    private var steadyEnd = -Double.infinity
    // 最後に、音楽と環境音より大きい音が 0.1 秒ほど続いた位置（MusicLevel.exceeded）。
    private var exceededEnd = -Double.infinity
    // いまの発話の、いちばん大きい音（voiceWindowSeconds の区間の loudness）と、それを測り始めた発話の turnStart、音がそれに近かった最後の位置。
    private var voicePeak = -99
    private var voicePeakTurnStart = -Double.infinity
    // 計測用。しきい値を下げた VAD の、直近 recentFineKept 回（約 1 分）の判定。vadLock で守る。
    private var recentFine: [(at: Double, voice: SrdFineVad.Voice)] = []
    private static let recentFineKept = 2000
    private var nearPeakEnd = Double.infinity
    // 発話の外の loudness（steadyOutsideTurn と同じ窓）。
    private var outsideLoudness: [Int] = []
    // 利用者の声が終わって区切ったあとも、ほかの声で vad の区間が続いている間の、区切った発話の voicePeak。
    private var endedVoicePeak: Int?
    // endedVoicePeak がある間に、othersLoudness より speakingAgainDb を超えて小さい音が、最後にあった位置。
    private var belowOthersEnd = 0.0
    // 利用者の発話でも返答の再生中でもない間に、steady が声に反応したか（窓ごと）。テレビの声などが続いているかを othersSpeaking で判断する。
    private var steadyOutsideTurn: [Bool] = []
    private static let outsideTurnKept = 312
    private static let outsideTurnNeeded = 62
    // これより大きくすると、小さいテレビの声を見落とし、区切りが遅れる（シミュレーション）。
    private static let othersSpeakingShare = 0.1
    // steadyOutsideTurn から、ほかの声が続いていると判断しているか。いちど判断したら、割合が othersGoneShare を下回るまで変えない。初めから小さい割合で
    // 判断しないのは、音楽だけのときに v6.3 が音楽に反応して、ほかの声と取り違えるため（シミュレーション）。
    private var othersHeard = false
    private static let othersGoneShare = 0.03
    // vad の区間の終わり。fineVad が発話区間の中なので、区切るのを待っている。
    private var pendingEnd: Double?
    // 待つ最長の秒（vad の区間の終わりから）。音楽を声と判定した v6.3 の区間が続いても、区切りが止まらないようにする。
    private static let pendingEndSeconds = 1.2
    // 音楽が鳴っていて、aboveMusicEnd から aboveMusicQuietSeconds がたっていない間は、pendingEndSeconds の代わりに使う。1.2 秒で区切った発話の
    // 95% が、まだ話している途中だったため（シミュレーション）。歌声を声と判定し続けても待たないよう、音楽より大きい音が続いているときに限る。
    private static let pendingEndInMusicSeconds = 2.4
    // ほかの声が続いている間（othersSpeaking）は、vad の区間の途中と pendingEnd の間も、最後の語から silenceWithoutVadSeconds がたち、音が
    // voicePeak より belowPeakDb を超えて小さい状態が belowPeakSeconds 続けば、checkTurn が区切る。vad と fineVad がほかの声を拾い続けて、
    // 話し終えても無音にならないため。
    private static let belowPeakDb = 3
    private static let belowPeakSeconds = 0.4
    // 最後の語から unheardSeconds がたっても voicePeak に近い音があり、いまの音も発話の外のほかの声（outsideLoudness の 90 パーセンタイル）より
    // belowOthersDb 以上小さくなければ、利用者の声が語として認識されていない可能性があるので、belowPeakSeconds の代わりに unheardQuietSeconds を使う。
    // 語の有無によらず長く待つと、語が届いている発話の区切りも遅れる（シミュレーション）。
    private static let unheardSeconds = 0.8
    private static let unheardQuietSeconds = 0.6
    private static let belowOthersDb = 2
    // ほかの声が語として認識され続けると、確定させるたびに続きの語が見つかり、carry が終わらない。音楽が鳴っている間は、1 つの発話の carry が
    // carriesInMusic に達したら、次は carry せずに区切る。利用者の声が小さくなったあとの carry は、carriesBelowPeak で終える。othersSpeaking の間に
    // 限らないのは、発話の途中で othersSpeaking が false になると、上限が働かず、10 秒を超えて待つため（シミュレーション）。
    private static let carriesInMusic = 5
    private static let carriesBelowPeak = 2
    // ほかの声が続いている間に carry するのは、voicePeak との差がこの dB 以内の語が続いているときだけにする。小さくすると、利用者の声が小さくなったときに
    // 発話が分かれ、大きくすると、ほかの声の語で carry が続く（シミュレーション）。区切ったあとに、利用者がまた話し始めたとみなす大きさ（endedVoicePeak）にも
    // 使う。belowPeakDb では、前より少し小さい声で話し始めたときに、UserSpeaking が最大 10 秒以上 false のままになるため（シミュレーション）。
    private static let userWordDb = 7
    // 前よりさらに小さい声で話し始めたときのために、othersLoudness との差がこの dB 以内か、それより大きい音が speakingAgainSeconds 続いた場合も、
    // 利用者がまた話し始めたとみなす。userWordDb を大きくしないのは、ほかの声でも UserSpeaking が true に戻り、話し終えてから false になるまでが
    // 延びるため。userWordDb を小さくして補うと、新しく 3 秒以上遅れる発話が出る（シミュレーション）。
    private static let speakingAgainDb = 3
    private static let speakingAgainSeconds = 0.3
    // ほかの声が続いている間は、vad と fineVad の両方が無音でも、音が続いていて利用者の声より maybeVoiceDb を超えて小さくなければ、
    // vad の区間の終わりからこの秒まで待つ。文が途中で分かれる回数を減らすため（シミュレーション）。
    private static let holdNearVoiceSeconds = 0.7
    private static let maybeVoiceDb = 6
    private static let voiceWindowSeconds = 0.3
    // 待っている間に、雑音より soundDb 以上大きい音がこの秒だけ無ければ、fineVad の無音を待たずに区切る。fineVad が、声の終わりより長く声と判定する
    // ことがあるため。soundDb を大きくすると、小さい声の途中で区切る回数が増える（シミュレーション）。音楽が鳴っている間は、音楽より大きい音も同じ秒だけ
    // 無いことを条件に加える。音楽を雑音に数えるので、この条件だけでは、音楽より小さい声を、音が無いとみなすため。
    private static let pendingQuietSeconds = 0.4
    private static let soundDb = 3
    // 音楽が鳴っている間は、音楽より大きい音も、無音の短い v6.3（Voice.steady）の反応も、この秒だけ無ければ、待つのをやめる。
    private static let pendingQuietInMusicSeconds = 0.1
    // pendingQuietInMusicSeconds で待つのをやめるには、hintedEnd からこの秒もたっている必要がある。音楽より大きい音だけで決めないのは、音楽に重なる
    // 声が文の途中で小さくなると、発話が分かれるため。0.05 では分かれる文が残り、0.1 では区切りが遅い発話が増える（シミュレーション）。
    private static let hintedQuietInMusicSeconds = 0.08
    // fineVad の最短の無音を、vad より短くする秒。同じ値では、v6.3 の区間のほうが少し遅く終わり、両方の無音を待つと区切りが 0.03 秒遅れる。
    private static let fineSilenceLeadSeconds = 0.05
    private var fineSilenceSeconds = 0.0
    // fineVad だけが検出した発話で、(b) に使う無音の最短。silenceWithoutVadSeconds より短くできるのは、fineVad も無音と判定しているため。
    private static let silenceWithFineSeconds = 0.4
    // silenceWithFineSeconds で区切るには maybeVoiceEnd から maybeQuietSeconds、carry のあとの待ちを短くするには faintVoiceEnd から
    // faintQuietSeconds がたっている必要がある。音楽が鳴っている間は、maybe が音楽にも反応するので、silenceWithFineSeconds で区切る条件に、
    // maybeVoiceEnd の代わりに aboveMusicEnd と aboveMusicQuietSeconds を使う。carry のあとの待ちも、faintVoiceEnd の代わりに、
    // aboveMusicEnd と isClearlyQuiet で決める。
    // 長くすると区切りが遅くなり、無くすと小さい声の文が途中で分かれやすくなる（シミュレーション）。
    private static let maybeQuietSeconds = 0.04
    private static let faintQuietSeconds = 0.3
    private static let aboveMusicQuietSeconds = 0.8
    // 音楽が鳴っている間に、声が終わったとみなす秒（isClearlyQuiet）。steadyEnd と、雑音より soundDb 以上大きい音の両方に使う。
    private static let clearlyQuietSeconds = 0.4
    // fineVad だけが検出した発話で、語が 1 つも届かないときに、結果を待たずに区切るまでの無音（区間の終わりから）。
    private static let silenceWithoutWordsSeconds = 1.2
    // 音楽が鳴っている間は、声が続いている可能性があれば silenceWithoutWordsInMusicSeconds まで待ち、isClearlyQuiet なら silenceWithoutVadSeconds で
    // 区切る。音楽より小さい声は、fineVad が検出しても fineAccepted にならないことがあるため。faint だけで待つかを決めないのは、faint が音楽にも反応し、
    // 話し終えた短い返事まで 2.4 秒待つため（シミュレーションで、平均が 1.30 秒から 1.52 秒に延びた）。
    private static let silenceWithoutWordsInMusicSeconds = 2.4
    // ほかの声が続いている間に、exceededEnd から aboveMusicQuietSeconds がたっていれば、silenceWithoutWordsInMusicSeconds の代わりに使う。
    // maybe はほかの声にも反応し続けるため。silenceWithoutWordsSeconds まで短くすると、文が途中で分かれる回数が増える（シミュレーション）。
    private static let silenceWithoutWordsAmongVoicesSeconds = 1.5
    // fineVad だけが検出した発話を早く区切るのは、声がこれだけ雑音より大きいときに限る。雑音に近い声では、fineVad の区間が声の途中で途切れ、
    // 発話が分かれる回数が増える（シミュレーションで、雑音より 8 dB 大きい声）。
    private static let clearVoiceDb = 10
    // Item 94: 相槌とうなずきの時点の検出。vadLock の中で使う。SrdSpeech は shared の 1 つだけなので、解放しない。
    private let backchannel = srdBackchannelCreate()
    // VAD の通し番号 0 に当たる timeline のフレームと、そこから渡したサンプル数。
    private var vadOriginFrame: Int64?
    private var vadPassed: Int64 = 0
    private var vadLastEnd: Double?
    private var vadSegmentSeq = 0
    private var vadSpeaking = false
    private var vadResetReason: String?
    private var vadTime = (calls: 0, samples: 0, totalMs: 0.0, maxMs: 0.0, fineMs: 0.0, fineMaxMs: 0.0)
    private var vadMaxSpeechReachedSeconds = 0.0
    // VAD が「開始」を返した位置（直近の分だけ）。発話ごとに、VAD が一度でも検出したかを見る。
    private var vadStarts: [Double] = []
    private static let vadStartsKept = 64
    // VAD を作ったときの ChatdollKit の値。メインスレッドだけが触る。
    private var vadConfig: (silence: Double, minSpeech: Double)?
    // 最長の発話は sherpa-onnx の C++ の既定値（silero-vad-model-config.h の max_speech_duration）。バッファの大きさは
    // VoiceActivityDetector の既定値。
    private static let vadMaxSpeechSeconds: Float = 20
    private static let vadBufferSeconds: Float = 60
    private static let vadSampleRate = 16000.0
    private static let vadChunk = 512
    private static let vadChunkSeconds = Double(vadChunk) / vadSampleRate
    // 区間の始まりより前にバッファに残る分のうち、2 窓（silero-vad v5 以降は 512 + 64 サンプル）の秒。区間の長さが
    // 「maxSpeechDuration − この秒 − minSpeechDuration」に達すると、sherpa-onnx は、しきい値と最短の無音を差し替えている可能性がある。
    private static let vadTwoWindowsSeconds = 2 * 576 / 16000.0
    // 話し終えたかの判定。秒は解析器の時間軸の上の位置。
    private var listening = true
    // ウェイクワードを待っている間は true。その間の音声は、SpeechAnalyzer ではなく wakeWord に渡し、直近の wakeKeepSeconds だけを
    // wakeAudio に残す。
    private var waitingForWakeWord = false
    private var wakeWord: SrdWakeWord?
    private var wakeAudio: [(buffer: AVAudioPCMBuffer, startFrame: Int64)] = []
    // 検出したときに、さかのぼって SpeechAnalyzer に渡す秒。「イメリス、明日の天気は？」と続けて話したときに、用件の頭を失わない
    // ためと、呼びかけだけのときにも発話として返答するためである。0.5 秒は、Alexa Voice Service が要求するウェイクワードの前の音声の長さ
    // （Enable Cloud-Based Wake Word Verification の「500 milliseconds of pre-roll」）。1.2 秒は、ウェイクワードを言う長さの見積もり
    // （自前で決めた値）。
    private static let wakeKeepSeconds = 0.5 + 1.2
    // ChatdollKit の値（SrdSpeech_SetTurnConfig）。受け取るまでは区切らない（こちらで既定の値を持たない）。
    private var silenceSeconds: Double?
    private var minSpeechSeconds: Double = 0
    // これより前に終わる範囲の結果は、いまの発話に使わない（前に区切った範囲か、聞き取りを止める前の音声）。
    private var boundary: Double = 0
    // 聞き取りの切り替えと、区切りのほかで解析器が終わったときに 1 つ進める。区切りの途中に聞き取りを切り替えたかを
    // 見るのに使う。
    private var generation = 0
    // いまの発話。表示用（volatile と確定）と、本文用（確定だけ）。
    private var displayFinal = ""
    private var displayVolatile = ""
    private var shownText = ""
    private var bodyTexts: [String] = []
    private var bodyWords: [ClosedRange<Double>] = []
    private var bodyConfidences: [Double] = []
    // Item 36（設計書 4.2.1）。bodyWords の各要素の、bodyTexts.joined() の中の文字の位置。
    private var bodyWordOffsets: [Int] = []
    // 表示用の最新の結果の range の end。partial に付ける。resetUtterance で -1 に戻す。lock の中で触る。
    private var displayRangeEnd = -1.0
    // 最後の語の終わり（秒）。表示用の確定、表示用のいまの volatile、本文用の確定で分けて持つ。volatile は、次の
    // volatile か確定で置き換わる（取り消された語の終わりを残さない）。
    private var displayFinalWordEnd: Double?
    private var volatileWordEnd: Double?
    private var bodyWordEnd: Double?
    // 語の終わりを、audioTimeRange の run から取った結果と、Result.range.end から取った結果の件数。
    private var wordEndFromAttribute = 0
    private var wordEndFromRange = 0
    // いまの発話で、finalize のあとに語が見つかって区切らなかった（carry した）位置。
    private var carriedTargets: [Double] = []
    // いまの発話を、VAD の区間の終わりで区切らずに carry した。
    private var carriedByVad = false
    // 前の区切りより前の範囲で、区切ったあとに結果ストリームに出て破棄した結果の件数。
    private var lateResults = 0
    // 直前の区切りの位置と、そのときの最後の語の終わり。次の発話の始まりまでの間をログに出すのに使う。
    private var lastTurnAt: Double?
    // 最後に区切りを始めた位置（そのときの pipelineFedEnd）。VAD が、これより前に終わった区間を返しても区切らない。
    private var lastFinishTarget: Double = 0
    private var finishTargetBefore = 0.0
    private var lastTurnWordEnd: Double = 0
    // いまの発話の、本文用の確定の最初の語の始まり（最短と比べるのに使う）。bodyWordEnd と同時に値を持ち、同時に nil になる。
    // 表示用の結果を使わないのは、volatile の結果の audioTimeRange が、解析器に渡した音声の先頭からいまの位置までの 1 語に
    // なり、始まりが前の区切りの位置に戻るため（ビルド 463 で、0.30 秒の発話を 11516.34 秒と数えた）。
    private var utteranceStart: Double?
    // いまの発話が始まった位置（resetUtterance の boundary）。carry では進めない。VAD がこの発話を検出したかを、ここより後の
    // 「開始」で見る。
    private var turnStart: Double = 0
    // carry で新しく作った解析器が、まだ語のある結果を出していなければ、その carry の位置。新しい解析器が最初の結果を出す前の
    // 時間を「語の無い長さ」に数えると、話している途中で (b) が成り立つ（ビルド 414 の 14.50 秒）。
    private var carriedAt: Double?
    // carry のあと (b) を判断しない上限。carry を始めた位置（target）から、carry で作った解析器が最初の結果を出すまでは、
    // ビルド 383、392、399 の 15 件で最大 1.63 秒だった（ビルド 399 は 1.04 秒と 1.10 秒）。その最大を覆う値にする。
    // 秒数に頼らずに無音と判断する方法は採らない。setVolatileRangeChangedHandler の range は、無音の間は始まりが進まず
    // （ビルド 414 で 81.70 秒のまま 75 秒）、終わりは「analysis of that time has started」で、結果が出たことを示さない。
    // 結果を待たずに解析器を終えて確定させる方法も採らない。ビルド 414 では、話している途中の 0.50 秒分を確定させても、
    // 語は 0 件だった。上限を過ぎたら、いつもの (b) の判断（解析器を終える処理と carry）に戻す。
    // VAD が検出しない発話で、話し終えてから送信までの最悪の待ちは、carry した時点で次のように変わる。
    //   話し終えてから 0.8 秒たつ直前に (b) が成り立って carry した場合（確定で話し終えた位置までの語が出て、無音が 0.8 秒に
    //   足りない場合）: 約 3.0 秒。内訳は、(b) が成り立つまで 0.8 秒（silenceWithoutVadSeconds）、この上限の 1.7 秒、
    //   checkTurn の間隔 0.25 秒、解析器を終える API を呼んでから結果の列の終わりまで最大 0.16 秒（ビルド 399）、タップのバッファー
    //   最大約 0.09 秒。
    //   carry したあとに話し終えた場合: 約 2.2 秒。0.8 秒は、上限の 1.7 秒に含まれる。
    // fineVad だけが検出した発話では、fineVad の区間の終わりと最後の語の終わりの両方から silenceWithoutVadSeconds の無音が続き、しきい値を下げた fineVad も
    // 反応していなければ、上限を待たずに (b) を判断する（音楽が鳴っている間を除く）。この発話は 0.4 秒の無音で確定させるので、carry が増える。
    // carry のたびに上限まで待つと、0.8 秒の無音を待つ場合より遅くなる。
    private static let firstResultAfterCarrySeconds = 1.7
    // 音楽だけが鳴っている間に VAD の区切りで carry したあと、exceededEnd からこの秒がたっていれば、最初の結果を待つのをやめる。aboveMusicEnd を使うと、
    // 小さい音にも反応して待ちが延び、長くすると、話し終えた発話の区切りが遅れる（シミュレーション）。
    // carry のあとに音楽が終わったか、carry のときに鳴っていたのが返答や一言の音声なら、musicLevel.audible は約 1 秒で false になる。参照信号が無い間は、
    // exceededEnd が進み続けて無音にならないので、代わりに faintVoiceEnd から faintQuietSeconds がたっているかで判断する。
    private static let endedAfterVadSeconds = 0.4
    // VAD がその発話を一度も検出していないときに (b) で使う無音時間。VAD を追加する前の main（SceneBuilder）の値。VAD が
    // 検出しない発話では、(b) は認識結果の遅れだけで成り立つ（ビルド 414 で、声が続いている間に 0.40 秒と 0.50 秒で成立した）。
    private static let silenceWithoutVadSeconds = 0.8
    // 区切ってから quickNextUtteranceSeconds 以内に次の発話が始まった回数（起動してからの累計）。
    private var quickNextUtterances = 0
    // 返答の音声の再生が始まった時刻（SrdSpeech_SetReplyPlaying）と、それから入力の peak の最大。lock の中で触る。
    private var replyPlayingSince: TimeInterval?
    private var replyPeak: Float = 0
    // Item 47: 返答の音声が鳴っている間に SpeechAnalyzer に渡さなかった音声の区間（全体の時間軸の秒）と、いまの再生の間の合計。
    // lock の中で触る。
    private var withheld: [(start: Double, end: Double)] = []
    // Item 36: 返答の音声が鳴っている間に SpeechAnalyzer に渡さなかった音声。返答を止める割り込み（bargeIn）で、割り込んだ発話を
    // SpeechAnalyzer に渡すために、最大 vadMaxSpeechSeconds 保持する。文を鳴らし始めるときと鳴らし終わるときに空にする
    // （ChatdollKit の SpeechController.Say は文ごとに鳴らす）。鳴らし終わるときに発話区間の途中なら、空にする前に渡す。
    // 割り込んだあとは、返答の再生が終わるまでも、新しい音声を SpeechAnalyzer に渡す（bargeInFeeding）。lock の中で触る。
    private var withheldAudio: [(buffer: AVAudioPCMBuffer, startFrame: Int64)] = []
    private var bargeInFeeding = false
    // Item 94: 返答を待つ間の一言が鳴り始めてから、そのエコーが届き終わるまでの状態。返答と違い、保持した音声は、利用者の声が
    // 入ったと SrdEcho が答えたときだけ渡す。一言は短く、エコーは鳴り終わったあとも VAD の発話区間の中にあるので、返答の文と同じ
    // 条件（鳴り終わったときに発話区間の途中なら渡す）では、AEC が適応する前は毎回エコーを渡す。lock の中で触る。
    private struct Interjection {
        var start: Double
        // エコーが届き終わる位置。鳴っている間は nil。
        var end: Double?
    }
    private var interjection: Interjection?
    // 返答か一言が鳴り終わったあと、エコーの影響が VAD に残る最後の位置。lock の中で触る。
    private var echoEndPosition = 0.0
    // 返答の最初の文が鳴り始めた位置。前の音声のエコーが届き終わってから始まった再生だけを最初の文とし、返答の文と文の間では進めない。文と文の間に
    // 届いた語は、エコーの可能性があるため。lock の中で触る。
    private var replyStartPosition = 0.0
    // 返答の再生の直前に話し終えた文を、再生中に送るまでの、最後の語の終わりからの秒。4.0 秒以下では、小さい声で話し続けている文を途中で区切る回数が
    // 増えた（シミュレーション）。再生中は音声を SpeechAnalyzer に渡さず、VAD も検出しない声なので、話し続けているかを判断できない。
    private static let silenceDuringReplySeconds = 4.5
    // いまの発話の最初の語が分からないときに、物音かを、最後の語の終わりからさかのぼって調べる秒。
    private static let heardBeforeReplySeconds = 1.0
    private var echoDelaySeconds = SrdSpeech.echoDelayDefaultSeconds
    // 遅れを測るまでの値。実機で測った遅れの最大。
    private static let echoDelayDefaultSeconds = 0.27
    // SpeechAnalyzerListener の EchoTailMarginSeconds と同じ値。
    private static let echoTailMarginSeconds = 0.5
    // 一言が鳴り終わってから、エコーが届き終わるまでの秒。実機で測った遅れの最大（0.27 秒）に、マイクの音声をまとめて受ける
    // 0.09 秒と、部屋の響きの分を足した値。
    private static let interjectionTailSeconds = 0.5
    // エコーが届き終わる位置を過ぎても、エコーか利用者の声かを決めずに待つ最長の秒。VAD の発話区間が続いている間だけ待つ。VAD は、
    // 声が終わってから無音（ChatdollKit の 0.4 秒）を待って区間を閉じるので、エコーだけなら、この秒の前に閉じる。
    private static let interjectionWaitSeconds = 0.8
    // エコーが届き終わる位置から、この秒より後に始まるか終わる発話区間を、利用者の声とみなす。
    private static let interjectionEchoMarginSeconds = 0.12
    // 参照信号と比べられない経路（voice processing）で、利用者の声とみなす発話区間の秒。SpeechAnalyzerListener.BargeInMinDuration と同じ値。
    private static let interjectionSpeechSeconds = 0.5
    // Item 36（4.4）。文の再生が終わってから、入力の peak が雑音の値に戻るまでの秒を測る。雑音の値は、返答が鳴っていない間（再生の前）の
    // 入力の peak（約 93 ms ごと）の直近 idlePeakCount 個の中央値。文が鳴り終わったら tailSince に時刻を置き、peak が雑音の値の
    // tailReturnRatio 倍（約 3.5 dB）以下になるか、tailGiveUpSeconds 経つか、次の文が始まったら、replyLevel の行で結果を出す。
    // C# の echoTailSeconds の値が足りているかを、ログで決めるため。lock の中で触る。
    private var idlePeaks: [Float] = []
    private var noisePeakBaseline: Float?
    private var tailSince: TimeInterval?
    private var tailBaseline: Float?
    private static let idlePeakCount = 20
    private static let tailReturnRatio: Float = 1.5
    private static let tailGiveUpSeconds = 3.0
    // ChatdollKit の SpeechListenerBase の MaxPrerollDuration の既定値。RecordingSession は、声を検出する前のこの秒も録音に含める。
    private static let chatdollKitPrerollSeconds = 0.2
    private var replyWithheldSeconds: Double = 0
    // いまの解析器に最後に渡した音声の終わり（timeline のフレーム）。新しい解析器にしたら、先に渡した音声の終わり（無ければ nil）にする。lock の中で触る。
    // 区切りの位置に使う。finalizeAndFinishThroughEndOfInput() が確定させる範囲（閉じた入力の終わり）と同じ位置になる。
    private var pipelineFedEnd: Int64?
    // 付け直せない理由が前と同じなら、250ms ごとに同じ出来事を送らない。メインスレッドだけが触る。
    private var lastRestartProblem: String?
    // 内蔵の経路で、voice processing を有効にしたまま入力の形式が 0 の状態が続いたら、外して始める。メインスレッドだけが触る。
    // 3 秒は、経路が変わった直後の一時的な 0 を待つ長さ。入れる前のビルドの Sentry のログ（2026-12-15 までの 30 日）では、
    // 前面への復帰や経路の変更から付け直しまでが 1 秒以内で、「入力の経路を待っている」は 1 件も出ていない。
    // ELF-MN1 の経路にも同じ値を使う（ELF-MN1 の経路の根拠は無い）。
    private static let voiceProcessingWaitSeconds: TimeInterval = 3
    private var voiceWaitStartedAt: TimeInterval?
    // voice processing をやめた理由。有効にできない、有効にすると始められない、形式が 0 のまま、試さない経路で外した、の
    // どれでも入れる。nil でなければ内蔵の経路で試さない。機器の抜き差しの通知で nil に戻す。
    private var voiceDropReason: String?
    // いま voice processing を有効にしている経路。有効にしたときに入れ、dropVoiceProcessing で nil に戻す。
    private var voiceEnabledFor: VoiceRoute?
    // 音声のセッションを有効にできているか（setCategory と setActive(true) が成功したか）。できていなければ、前面にいて
    // 割り込みの最中でない間、restartEngineIfStopped のたびに有効にし直す。回数や時間であきらめない。メインスレッドだけが触る。
    private var sessionActive = false
    // setCategory（applyCategory）が成功したか。失敗していれば、activateSession が setActive の前に設定し直す。
    private var categoryApplied = false
    // 操作で音が戻ったときの設定。次の操作を始めるか、USBAudio が無くなるまで使う。
    private var keptCategory: ZeroStep.Category?
    // 割り込みの状態。Apple の文書「Handling audio interruptions」の手順に合わせ、began では有効にし直さない。ended では、
    // shouldResume の有無にかかわらず有効にし直す。理由は、observe で ended を処理する箇所に書いた。ended が通知されなかった
    // 場合は、次の didBecomeActive で有効にし直す。メインスレッドだけが触る。
    private enum InterruptionState { case none, ongoing }
    private var interruption = InterruptionState.none
    // 入力の値がちょうど 0 のまま続いた秒数と、0 でない値が続いた秒数。以下の 4 つは lock の中で触る（Item 92）。
    private var zeroInputSeconds: Double = 0
    private var soundInputSeconds: Double = 0
    // 最後に音声を受け取った時刻（systemUptime）。
    private var lastInputAt: TimeInterval = 0
    // voice processing が有効な経路か。無音を 0 で渡すことがあるので、0 を故障とみなさない。
    private var voiceProcessingActive = false
    // 0 のサンプルが続くときに、最初の開き直し（1 秒閉じる）を行ったか。以下の 2 つは、メインスレッドだけが触る。
    private var zeroReopened = false
    private var zeroConnectionID: Int?
    // この時刻までは、止まっているエンジンを開始しない。
    private var engineHoldUntil: TimeInterval = 0
    // 正常な入力は、静かな部屋でも peak が -55 dBFS ほどある。ELF-MN1 を接続した直後は、0 が約 1.7 秒続いてから、開き直さずに
    // 音が入った回がある（ビルド 591）ので、それより長くする。
    private static let zeroInputLimitSeconds: Double = 2
    // 閉じていた USBAudio を開いた直後は、iOS がエンジンを止めるまでの 0.2〜1 秒だけ音が入り、開始し直すと 0 になる
    // （ビルド 591、646、648）ので、それより長く続いたら、音が戻ったとみなす。
    private static let soundReturnedSeconds: Double = 3
    // ELF-MN1 を挿し直した直後の 0 は、もう一度開き直すと戻った（4 回。最後は 648）。
    private static let zeroReopenName = "入力を 1 秒閉じて開き直す"
    private static let displayReopenName = "画面がつながったので、入力を開き直す"
    private static let zeroInputCloseSeconds: TimeInterval = 1
    // 0 になってから最後に行った操作。音が戻ったら nil にする。メインスレッドだけが触る。
    private var lastZeroAction: String?

    // 0 のサンプルが続くときに試す操作（Item 92）。音が戻ったのは 12-5 番だけ（ビルド 699）で、Apple と Sony の文書にも、この状態の
    // 回復の方法は無い。
    // どれで音が戻るかを、普段の使用のログだけで比べるため、1 回に 1 つだけ実行し、結果を「操作の結果」の行に出す。
    private struct ZeroStep {
        enum Close {
            case none, input, session
            // 入力を閉じずに setActive(false) を呼び、iOS に止めさせる。0 が続く時期に音が入った 3 回は、どれも前回、入力を動かしたまま
            // iPadOS に止められていた。0 だった 3 回は、アプリが先に入力を閉じていた。
            case sessionWhileRunning
        }
        typealias Category = (AVAudioSession.Category, AVAudioSession.Mode, AVAudioSession.CategoryOptions)
        // 設定を変えて、ログに出す文と、元に戻す処理を返す。
        typealias Apply = (AVAudioSession) throws -> (text: String, undo: (() -> Void)?)

        let number: String
        let name: String
        var close = Close.none
        var closedSeconds: TimeInterval = 1
        var waitsForQuiet = false
        var category: Category?
        var probe: SrdMicProbeKind?
        // 返答の声が出ないか、聞き取りに使えない方法。音が入っても、普段の開き方に戻す。
        var temporary = false
        var unavailable: ((AVAudioSession) -> String?)?
        var apply: Apply?
        // 1 秒後に、設定を元に戻す。
        var undoesSoon = false
        var usesEngine = false

        var title: String { "\(number)（\(name)）" }
    }

    // 4 番、5 番、18 番は、アプリに戻ったときにだけ行う（OpenMode）。
    private static let zeroSteps: [ZeroStep] = [
        // RemoteIO だけが 0 を返すなら、これで聞き取れるようになるので、毎回最初に試す（zeroStep(at:)）。
        ZeroStep(number: "0", name: "AVAudioEngine で開く", close: .input, usesEngine: true),
        ZeroStep(number: "1", name: "入力を動かしたまま setActive(false)、1 秒後に開く", close: .sessionWhileRunning),
        // 音が入った 3 回で、閉じていた時間が最も短かった回は 12 秒だった。
        ZeroStep(number: "1-2", name: "入力を動かしたまま setActive(false)、12 秒後に開く", close: .sessionWhileRunning, closedSeconds: 12),
        ZeroStep(number: "2", name: "画面の接続と経路の変更から 3 秒待って開く", close: .input, waitsForQuiet: true),
        ZeroStep(number: "3", name: "1 と 2 を続けて行う", close: .sessionWhileRunning, waitsForQuiet: true),
        ZeroStep(number: "6", name: "サンプルレートを切り替えて開く", close: .session, apply: { session in
            let before = session.preferredSampleRate
            let target: Double = session.sampleRate >= 48000 ? 44100 : 48000
            try session.setPreferredSampleRate(target)
            return ("\(Int(session.sampleRate)) Hz から \(Int(target)) Hz を要求", { try? session.setPreferredSampleRate(before) })
        }),
        ZeroStep(number: "7", name: "入力のチャンネル数を変えて開く", close: .session, unavailable: { session in
            session.maximumInputNumberOfChannels > 1 ? nil : "入力のチャンネル数の最大が \(session.maximumInputNumberOfChannels)"
        }, apply: { session in
            let before = session.preferredInputNumberOfChannels
            let target = session.inputNumberOfChannels == session.maximumInputNumberOfChannels ? 1 : session.maximumInputNumberOfChannels
            try session.setPreferredInputNumberOfChannels(target)
            return ("\(session.inputNumberOfChannels) から \(target) を要求", { try? session.setPreferredInputNumberOfChannels(before) })
        }),
        ZeroStep(number: "8-1", name: "バッファーの長さを 0.005 秒にして開く", close: .session, apply: { try requestBuffer(0.005, $0) }),
        ZeroStep(number: "8-2", name: "バッファーの長さを 0.093 秒にして開く", close: .session, apply: { try requestBuffer(0.093, $0) }),
        ZeroStep(number: "9", name: "入力の種類か指向性を選び直す", unavailable: { session in
            guard let port = session.currentRoute.inputs.first else { return "入力の経路が無い" }
            let sources = port.dataSources ?? []
            let patterns = port.selectedDataSource?.supportedPolarPatterns ?? []
            return sources.count > 1 || patterns.count > 1 ? nil : "選択肢が無い（種類 \(sources.count)、指向性 \(patterns.count)）"
        }, apply: { session in
            guard let port = session.currentRoute.inputs.first else { throw SrdMicProbeError("入力の経路が無い") }
            let selected = port.selectedDataSource
            if let other = port.dataSources?.first(where: { $0.dataSourceID != selected?.dataSourceID }) {
                try port.setPreferredDataSource(other)
                return ("種類を \(other.dataSourceName) に変更", { try? port.setPreferredDataSource(selected) })
            }
            guard let selected, let other = selected.supportedPolarPatterns?.first(where: { $0 != selected.selectedPolarPattern }) else {
                throw SrdMicProbeError("選択肢が無い")
            }
            let before = selected.preferredPolarPattern
            try selected.setPreferredPolarPattern(other)
            return ("指向性を \(other.rawValue) に変更", { try? selected.setPreferredPolarPattern(before) })
        }),
        ZeroStep(number: "10", name: "入力の音量を変えて戻す", unavailable: { $0.isInputGainSettable ? nil : "isInputGainSettable が false" }, apply: { session in
            let before = session.inputGain
            let target: Float = before > 0.5 ? before - 0.25 : before + 0.25
            try session.setInputGain(target)
            return ("inputGain を \(before) から \(target) に変更", { try? session.setInputGain(before) })
        }, undoesSoon: true),
        ZeroStep(number: "11", name: "入力のミュートを true にして false に戻す", apply: { _ in
            try AVAudioApplication.shared.setInputMuted(true)
            return ("setInputMuted(true)", { try? AVAudioApplication.shared.setInputMuted(false) })
        }, undoesSoon: true),
        ZeroStep(number: "12-1", name: "record と measurement で開く", close: .session, category: (.record, .measurement, []), temporary: true),
        ZeroStep(number: "12-2", name: "multiRoute で開く", close: .session, category: (.multiRoute, .default, []), temporary: true),
        ZeroStep(number: "12-3", name: "playAndRecord と measurement で開く", close: .session, category: (.playAndRecord, .measurement, [.defaultToSpeaker])),
        ZeroStep(number: "12-4", name: "playAndRecord と videoRecording で開く", close: .session, category: (.playAndRecord, .videoRecording, [.defaultToSpeaker])),
        // 音が戻ったあとも voiceChat のままにしないのは、出力が ELF-MN1 から iPad のスピーカーに変わるため。
        ZeroStep(number: "12-5", name: "playAndRecord と voiceChat で開く", close: .session, category: (.playAndRecord, .voiceChat, [.defaultToSpeaker]), temporary: true),
        ZeroStep(number: "13", name: "mixWithOthers を付けて開く", close: .session, category: (.playAndRecord, .spokenAudio, [.defaultToSpeaker, .mixWithOthers])),
        ZeroStep(number: "14", name: "AVCaptureSession で録音する", close: .session, probe: .capture, temporary: true),
        ZeroStep(number: "15-1", name: "AVAudioRecorder で録音する", close: .session, probe: .recorder, temporary: true),
        ZeroStep(number: "15-2", name: "Audio Queue で録音する", close: .session, probe: .queue, temporary: true),
        ZeroStep(number: "16-1", name: "入力と出力を 1 つの RemoteIO で開く", close: .session, probe: .remoteIO, temporary: true),
        ZeroStep(number: "16-2", name: "入力と出力を 1 つの VoiceProcessingIO で開く", close: .session, probe: .voiceProcessing, temporary: true),
        ZeroStep(number: "17", name: "ELF-MN1 の音量を同じ値で書く", unavailable: { _ in SrdElfDevice.isConnected ? nil : "SRD の接続が無い" }, apply: { _ in
            (SrdElfDevice.rewriteVolume(), nil)
        }),
    ]
    // 音が戻った実績のある操作（ビルド 699）。1 回閉じて開き直すより先に行う。効かなければ、ほかの操作を順に試す。
    private static let provenStep = zeroSteps.first { $0.number == "12-5" }!
    // 以下は、メインスレッドだけが触る。
    private var provenStepTried = false
    // 音が続かないまま provenStep を終えた回数。上限が無いと、この操作が USB をつなぎ直す端末と、音がすぐに消える端末で、
    // ほかの操作に進まない。
    private var provenStepRuns = 0
    private static let provenStepMaxRuns = 2
    // provenStep は、対話の間も行う。終わるのを待つと、起動直後の声が続いたときに、25 秒聞き取れなかった（ビルド 825）。止めた声は、出力を
    // 始めると続きから鳴る。音が voiceDelayListenSeconds 続いたら普段の開き方に戻し、対話の間は、入力を開くためにセッションを有効に
    // してから voiceDelayMaxSeconds で打ち切る。操作を始めた時点から数えると、セッションを有効にするのに時間がかかったとき（ビルド 683 では、起動時に約 4 秒）に、音を聞く前に
    // 打ち切る。
    // 1 秒で戻しても音が残るかは、実機で確認していない（699 と 825 は 5 秒）。戻したあとに 0 なら、2 回目からは 5 秒聞いてから戻す。
    private var voiceDelayListenSeconds: TimeInterval { provenStepRuns == 0 ? 1 : Self.trialListenSeconds }
    private var voiceDelayMaxSeconds: TimeInterval { provenStepRuns == 0 ? 6.5 : 8.5 }
    // 対話の間に、0 のサンプルがこれだけ続いたら、provenStep をやめる。0 が約 1.7 秒続いてから音が入った回がある（ビルド 591）。
    private static let voiceDelayZeroSeconds: TimeInterval = 3
    // provenStep で音が戻ったことがあるか。戻ってもすぐに 0 になる端末では、ほかの操作だけを順に試すと、その間ずっと聞き取れないので、
    // ほかの操作と交互に行う。
    private var provenStepWorked = false
    private var lastStepWasProven = false
    private var provenStepEndedAt: TimeInterval = 0
    // どれかの操作を最後に終えた時刻と、曲の再生中に、そこから次の操作まで空ける秒。provenStep で音が戻ったことがあるときは、
    // provenStepRetrySeconds にする。
    private var stepEndedAt: TimeInterval = 0
    private static let musicStepIntervalSeconds: TimeInterval = 300
    // すべて試し終えて zeroRoundIntervalSeconds を待つ間も、provenStep を行う。間隔は、この秒から始めて、行うたびに倍にし、
    // provenStepRetryMaxSeconds まで延ばす。対話が終わった直後は、話しかけられる見込みがあるので、この秒が過ぎていれば行う。
    private static let provenStepRetrySeconds: TimeInterval = 60
    private static let provenStepRetryMaxSeconds: TimeInterval = 300
    private var provenStepRetries = 0
    private var provenStepRetryInterval: TimeInterval { min(Self.provenStepRetrySeconds * pow(2, Double(provenStepRetries)), Self.provenStepRetryMaxSeconds) }
    // 対話が始まって、provenStep 以外の操作を続けてやめた回数。
    private var stepVoiceAborts = 0
    private static let stepMaxVoiceAborts = 2
    // 対話がこれだけ途切れずに続いたら、終わるのを待たない。対話の状態が戻らないと、どの操作も始まらないため。
    private static let zeroVoiceWaitSeconds: TimeInterval = 600
    // 挿し直した直後の 0 は、1 回閉じて開き直すと戻った（zeroReopenName）ので、声を止める provenStep より先に行う。
    private var reopensFirst = false
    // 挿し直しのあとの開き直しを、先に行ったか。ほかの操作を 1 つ終えるまで、もう一度先に行わない。開き直すたびに USB が
    // つなぎ直される端末で、開き直しだけを繰り返さないため。
    private var replugReopened = false
    // 音が戻っても、これだけ続くまでは、試した操作を忘れない。前回の続きが UserDefaults に残っていることがあるので、最初は true。
    private var zeroSettlePending = true
    private static let zeroSettledSeconds: TimeInterval = 60

    private func resetProvenStep() {
        provenStepTried = false
        provenStepRuns = 0
        provenStepRetries = 0
        provenStepWorked = false
        stepVoiceAborts = 0
        replugReopened = false
    }

    private func allowProvenStep() {
        if provenStepRuns < Self.provenStepMaxRuns { provenStepTried = false }
    }

    private func noteReplug() {
        allowProvenStep()
        guard !replugReopened else { return }
        replugReopened = true
        zeroReopened = false
        reopensFirst = true
    }

    // ELF-MN1 のマイクだと判断できない入力で、操作を始めるまでの、0 のサンプルが続いた秒。ほかの USB のマイクはミュートで 0 を返しうる
    // ので長く待つが、何もしないと、判断できない間はマイクが 0 のまま戻らない。
    private static let unknownInputZeroSeconds: Double = 30
    // 判断できない入力で、0 のサンプルが続いたか。音が戻ったかを、同じ条件で見るため。
    private var zeroOnUnknownInput = false

    // 経路の入力が空のまま、音声が来続けることもある。
    private static func mayUseElfInput(_ session: AVAudioSession) -> Bool {
        let inputs = session.currentRoute.inputs
        return inputs.isEmpty || inputs.contains { $0.portType == .usbAudio }
    }

    private func settleZero() {
        zeroSettlePending = false
        reopensFirst = false
        zeroReopened = false
        zeroRoundFinishedAt = nil
        resetProvenStep()
        var progress = ZeroProgress.load()
        if progress.tried > 0 || progress.opened > 0 {
            progress.start = (progress.start + 1) % (Self.zeroSteps.count - 1)
        }
        progress.engineTried = false
        progress.tried = 0
        progress.opened = 0
        progress.exited = false
        progress.save()
    }
    // 0 番のあとは、progress.start の操作から順に試す。
    private static func zeroStep(at progress: ZeroProgress) -> ZeroStep {
        progress.engineTried ? zeroSteps[1 + (progress.start + progress.tried) % (zeroSteps.count - 1)] : zeroSteps[0]
    }

    // 0 のまますべて試し終えたあと、最初から試し直すまでの秒。やめたままにすると、フォアグラウンドに戻すか挿し直すまで、何もしない。
    // 短くしないのは、操作のたびに入力を開き直し、ログを出すため。音が戻った実績のある provenStep は、待つ間も行う。
    private static let zeroRoundIntervalSeconds: TimeInterval = 3600
    private var zeroRoundFinishedAt: TimeInterval?

    private static func requestBuffer(_ seconds: TimeInterval, _ session: AVAudioSession) throws -> (text: String, undo: (() -> Void)?) {
        let before = session.preferredIOBufferDuration
        try session.setPreferredIOBufferDuration(seconds)
        return ("\(session.ioBufferDuration) 秒から \(seconds) 秒を要求", { try? session.setPreferredIOBufferDuration(before) })
    }

    // どこまで試したか。0 の状態はアプリを開き直しても残るので、UserDefaults に保存して続きから試す。前に試した操作の影響が残りうるので、
    // 音が戻るたびに、始める操作を 1 つずらす。
    private struct ZeroProgress {
        var start: Int
        // 0 番の操作を試したか。tried に含めないのは、0 番が無かったビルド（697）が保存した続きからでも、0 番を先に試すため。
        var engineTried: Bool
        var tried: Int
        // openModes のどこまで試したか。
        var opened: Int
        var exited: Bool
        // 最後に確認した入力が、0 のサンプルだけだったか。
        var zero: Bool

        var roundFinished: Bool { engineTried && tried >= SrdSpeech.zeroSteps.count - 1 }

        static func load() -> ZeroProgress {
            let defaults = UserDefaults.standard
            return ZeroProgress(start: defaults.integer(forKey: "SrdSpeech.zeroStart"), engineTried: defaults.bool(forKey: "SrdSpeech.zeroEngineTried"), tried: defaults.integer(forKey: "SrdSpeech.zeroTried"),
                                opened: defaults.integer(forKey: "SrdSpeech.zeroOpened"), exited: defaults.bool(forKey: "SrdSpeech.zeroExited"), zero: defaults.bool(forKey: "SrdSpeech.zeroOngoing"))
        }

        func save() {
            let defaults = UserDefaults.standard
            defaults.set(start, forKey: "SrdSpeech.zeroStart")
            defaults.set(engineTried, forKey: "SrdSpeech.zeroEngineTried")
            defaults.set(tried, forKey: "SrdSpeech.zeroTried")
            defaults.set(opened, forKey: "SrdSpeech.zeroOpened")
            defaults.set(exited, forKey: "SrdSpeech.zeroExited")
            defaults.set(zero, forKey: "SrdSpeech.zeroOngoing")
        }
    }

    private struct ZeroTrial {
        enum Phase {
            case deactivating(at: TimeInterval)
            case closed(until: TimeInterval)
            case listening
        }

        let step: ZeroStep
        let progress: ZeroProgress
        let startedAt: TimeInterval
        let connectionID: Int?
        let routeChanges: Int
        var phase: Phase
        var openedAt: TimeInterval = 0
        var outputStopped = false
        var applied = ""
        var undo: (() -> Void)?
        var undoAt: TimeInterval?
        var probe: SrdMicProbe?
        var voiceWaitStartedAt: TimeInterval?
        // この時刻までは、対話の間もやめない。
        var delaysVoiceUntil: TimeInterval?
    }
    private enum ZeroOutcome {
        case sound, zero
        case other(String)
        // 途中でやめた回は数えず、あとでやり直す。
        case aborted(String)
    }
    // 以下は、trialMeter を除いて、メインスレッドだけが触る。
    private var trial: ZeroTrial?
    private var routeChangeCount = 0
    private var soundStateLogged = false
    private var soundFrameworkLogged = false
    // 0 になったときの iOS の音声のログは、この間隔を空けて読む。音が戻ってはまた 0 になる状態が続くと、0 になるたびに、最大 60 行を出し続けるため。
    // アプリを開いた直後の 0 は、原因を比べるのに必要なので、前面に戻って入力を開くときに nil に戻す。
    private var zeroFrameworkLoggedAt: TimeInterval?
    private static let zeroFrameworkIntervalSeconds: TimeInterval = 600
    // 操作のあとに聞いた音声の集計。lock の中で触る。
    private struct TrialMeter {
        var seconds = 0.0
        var zeroRun = 0.0
        var soundRun = 0.0
        var longestSound = 0.0
        var firstSoundAt: Double?
        var peak: Float = 0

        mutating func add(_ peak: Float, _ duration: Double) {
            if peak == 0 {
                zeroRun += duration
                soundRun = 0
            } else {
                zeroRun = 0
                soundRun += duration
                longestSound = max(longestSound, soundRun)
                firstSoundAt = firstSoundAt ?? seconds
            }
            seconds += duration
            self.peak = max(self.peak, peak)
        }
    }
    private var trialMeter: TrialMeter?
    // 操作のあと、画面の接続も経路の変更も無い状態で聞く秒と、結果が出ないときに打ち切る秒。
    private static let trialListenSeconds: TimeInterval = 5
    private static let trialMaxListenSeconds: TimeInterval = 12
    private static let quietSeconds: TimeInterval = 3
    private static let quietMaxWaitSeconds: TimeInterval = 8
    private let observer = SrdInputObserver()
    // アプリを開いて最初に入力を開くときに、ELF-MN1 への SRD の接続を待たせるか。0 のサンプルが続いているときは、openModes を順に使う。
    // 画面の接続を待ってから開いても 0 になり（ビルド 825）、待つ間は聞き取れないので、待たせないときは、画面を待たずに開く。画面の接続の
    // 前に RemoteIO で開き、接続のあとに開き直した回は、結果の分かる 7 回（735〜821）のどれも音が入った。メインスレッドだけが触る。
    private enum OpenMode: String {
        case normal = "SRD の接続を待たせない"
        // 音が 0 に変わる時点が、SRD の接続の開始とほぼ同時だった。アプリに戻ったときは、SRD の接続がもう閉じているので、つなぎ直すのを
        // 入力の結果が出るまで待たせる。使用中に閉じないのは、つなぎ直しに失敗すると、USB を挿し直すかアプリを開き直すまで、立体の表示が
        // 戻らないことがあるため（ビルド 566、573、574、591）。
        case withoutConnection = "4（視線認識と SRD の接続を止めたまま開く）"
        // シーンを requestSceneSessionDestruction で閉じないのは、閉じた外部画面のシーンが必ず戻るとは、Apple の文書に書かれていないため。
        case withoutWindow = "5（SRD の接続を止め、外部画面のウィンドウを隠して開く）"
        // 利用者からは落ちたように見えるので、ほかをすべて試しても 0 のときに、1 回だけ行う。SRD の接続が閉じている間に終了するのは、
        // 開いたまま終了すると、次の起動で ELF-MN1 が応答しなくなるため（Item 68）。
        case exit = "18（入力を動かしたままアプリを終了する）"

        var holdsDisplay: Bool { self == .withoutConnection || self == .withoutWindow || self == .exit }
    }
    // normal を除かないのは、残りの 2 つが、立体の表示が始まるのを遅らせるため。
    private static let openModes: [OpenMode] = [.normal, .withoutConnection, .withoutWindow]
    // 次に入力を開くときの方法。アプリを離れるときと、起動したときに決める。C# が、アプリに戻った直後の接続の前に読むため。
    private var nextOpenMode: OpenMode?
    // ZeroProgress の zero と同じ値。250 ms ごとに UserDefaults を読まないため。
    private var zeroStateSaved = false
    // ELF-MN1 への接続を待たせ始めた時刻。バックグラウンドにいる間に決めた分は、戻ってから数える。
    private var displayHeldAt: TimeInterval?
    private(set) var holdsDisplay = false
    private var hiddenWindows: [UIWindow] = []
    private var exitAt: TimeInterval?
    // 待たせる最長の秒。SrdDisplaySwitch も、これより少し長い時間で待つのをやめる。
    private static let displayHoldMaxSeconds: TimeInterval = 12
    private static let exitDelaySeconds: TimeInterval = 3
    private static let exitPrefix = "18 番の操作で終了"
    private var firstOpen: (mode: OpenMode, previous: String)?
    private var firstOpenDone = false
    private var routeChangedAt: TimeInterval = 0
    // 以下の 2 つは、inputOpen の行に出すためだけに使う。connectionChangedAt は、画面の接続か経路が変わった通知の時刻で、routeChangedAt と
    // 違い、アプリを開いた時刻では更新しない。
    private var connectionChangedAt: TimeInterval = 0
    private var activeAt: TimeInterval = 0
    private static let lastExitKey = "SrdSpeech.lastExit"
    // SrdSpeech_SetVoiceActive の値。lock の中で触る。
    private var voiceActive = false
    private var voiceActiveSince: TimeInterval = 0
    private var voiceEndedAt: TimeInterval = 0
    // SrdSpeech_SetMusicPlaying の値。lock の中で触る。
    private var musicPlaying = false
    // superviseInput の回復で、アプリの音声をすべて止めている間は true。メインスレッドだけが触る。
    private var audioIdle = false
    private static let activationWaitSeconds: TimeInterval = 3
    // Unity が出力を止めるのを待ってから、セッションを無効にする時刻。
    private var sessionDeactivateAt: TimeInterval?
    // Unity が出力を止める、または始めるのを待つ秒。C# は次のフレームで処理する。
    private static let audioOutputSettleSeconds: TimeInterval = 0.5
    // iOS が RemoteIO を止めたあと、開き直すまでの秒。0 になった回（ビルド 644、646、658）は、止まってから約 10 ミリ秒で開始し直して
    // いた。Linux の snd-usb-audio も、USB のインターフェースを設定するたびに 50 ms 待つ設定（iface_delay）を持つ。
    private static let inputRestartDelaySeconds: TimeInterval = 0.5
    // 画面がつながる前に開いた入力の 0 で、アプリの声を止める操作を始めるまで、画面の接続を待つ秒。
    // マイクを開いてから画面がつながるまでの、起動直後の最長は 5.7 秒だった（ビルド 797）。
    private static let zeroDisplayWaitSeconds: TimeInterval = 8
    // その待ちを終える時刻。操作のたびに待ち直さないよう、音が戻るか、前面に戻るか、USB が無くなるまで残す。
    private var zeroDisplayWaitUntil: TimeInterval?
    // いまの入力を、ELF-MN1 の画面がつながる前に開いたか。メインスレッドだけが触る。
    private var inputOpenedBeforeDisplay = false
    // 有効にできなかった理由が前と同じなら、250ms ごとに同じ行を出さない。メインスレッドだけが触る。
    private var lastSessionProblem: String?
    // カテゴリを設定し直したときの、設定前のカテゴリと結果。前の行と同じなら、行を出さない。didBecomeActive で nil に戻す。
    // メインスレッドだけが触る。
    private var lastCategoryRepair: String?

    func setTurnConfig(silenceSeconds: Double, minSpeechSeconds: Double) {
        lock.lock()
        self.silenceSeconds = silenceSeconds
        self.minSpeechSeconds = minSpeechSeconds
        lock.unlock()
        emit("turnInfo", "区切りの値を受け取った: 無音 \(Self.seconds(silenceSeconds)) 秒、最短 \(Self.seconds(minSpeechSeconds)) 秒")
        startVad()
    }

    func start(callback: SrdSpeechCallback, localeIdentifier: String) {
        self.callback = callback
        self.localeIdentifier = localeIdentifier
        startVad()
        sound.start()
        Task {
            do {
                try await run(localeIdentifier: localeIdentifier)
            } catch {
                emit("error", "\(error)")
            }
        }
    }

    private func run(localeIdentifier: String) async throws {
        await MainActor.run { chooseOpenMode() }
        emit("session", "起動時: \(Self.describe(AVAudioSession.sharedInstance()))")
        emit("permission", "確認中")
        guard await AVAudioApplication.requestRecordPermission() else {
            emit("permission", "拒否された。設定 > SrdCompanion でマイクを許可する")
            emit("error", "入力が開かない: マイクの許可が無い")
            await MainActor.run { cancelHold("マイクの許可が無い") }
            return
        }
        emit("permission", "許可された")

        // 解析器の準備を待たずに、セッションを有効にして 250ms のループに入る。待つと、準備が戻らない場合にループに入らず、
        // 2 つ目の試行を並べる監視（abandonStalledFinish）も働かないため。区切りのたびに、セッションが有効な状態で解析器を
        // 作り直しているので、起動時も同じ順序になる。
        lock.lock()
        restarting = true
        startWorkers = 1
        let round = startRound
        lock.unlock()
        Task { await self.startPipeline(announce: true, round: round, worker: 1) }

        let session = AVAudioSession.sharedInstance()
        emit("session", "設定前: \(Self.describe(session))")
        // setCategory か setActive が失敗しても抜けずに、通知の登録と 250ms のループに進む。抜けると、起動し直すまで
        // 聞き取りが始まらない（Sentry の SRDCOMPANION-APP-7。起動の直後に setActive が 561015905 で失敗した）。
        // 有効にし直すのは、前面に戻ったとき（didBecomeActive）と、前面にいて割り込みの最中でない間の restartEngineIfStopped。
        let activated = await MainActor.run {
            let activated = activateSession(session, "起動")
            activeAt = activeAt > 0 || UIApplication.shared.applicationState != .active ? activeAt : ProcessInfo.processInfo.systemUptime
            beginFirstOpen("起動")
            return activated
        }
        emit("session", "\(activated ? "設定後" : "設定できなかった（前面に戻るか、前面にいる間にやり直す）"): \(Self.describe(session))")
        if #available(iOS 18.2, *) {
            emit("echoCancelledInput", "isEchoCancelledInputAvailable=\(session.isEchoCancelledInputAvailable)")
        }
        await MainActor.run {
            observe(session)
        }

        while true {
            // エンジンの付け直しの規則はここだけに置く。止まる理由（音声の構成の変更、経路の変更、割り込み、バックグラウンドから
            // の復帰）ごとに通知の来方と時点が違い、通知ごとに分岐して待つ形では取りこぼした（ビルド 336）。
            await MainActor.run {
                finishStalledInputCheck()
                superviseInput()
                leaveSilentEngine()
                reportFirstOpen()
                reopenInputIfZero()
                advanceTrial()
                advanceDisplayHold()
                logSoundState()
                advanceAudioIdle()
                restartEngineIfStopped("定期の確認")
            }
            try await Task.sleep(for: .milliseconds(250))
            checkTurn()
            reportFinishStall()
            abandonStalledFinish()
            lock.lock()
            let level = peak > 0 ? 20 * log10(peak) : -160
            let error = feedError
            peak = 0
            feedError = nil
            lock.unlock()
            let (running, method, route, actionsDone, temporary) = await MainActor.run {
                (self.inputRunning, self.inputUnit != nil ? "RemoteIO" : "AVAudioEngine", Self.voiceRoute(session).kind,
                 self.zeroRoundFinishedAt != nil, self.trial?.step.temporary ?? false)
            }
            lock.lock()
            let zero = zeroInputSeconds > 0
            let zeroIsNormal = voiceProcessingActive
            // 音が入っても元の開き方に戻す操作では、戻したあとに消えることがあるので、マイクが動いたとみなさない。
            let sound = !temporary && soundInputSeconds > (zeroIsNormal ? 0 : Self.soundReturnedSeconds) && ProcessInfo.processInfo.systemUptime - lastInputAt < 1
            let zeroActionsDone = actionsDone && zeroInputSeconds >= Self.zeroInputLimitSeconds
            lock.unlock()
            emit(NativeEvent(kind: "level", engineRunning: running, levelDb: Double(level), inputMethod: method,
                             inputRoute: route == .elf ? "ELF-MN1" : route == .builtIn ? "内蔵" : "ほか", inputSound: sound, inputZero: zero, zeroIsNormal: zeroIsNormal,
                             zeroActionsDone: zeroActionsDone))
            if let error {
                emit("error", error)
            }
        }
    }

    // 前面にあってエンジンが止まっていれば、マイクのタップを付け直してエンジンを起動する。メインスレッドで呼ぶ。
    // 付け直しは前面にあるときだけ行う。バックグラウンドでは入力の経路がなくなることがあり、前面に戻ったときに経路も形式も
    // 変わる（ビルド 317 では、バックグラウンドで 48000Hz・入力なし、戻ると 24000Hz・内蔵マイクだった）。
    // 入力のノードは形式を変換しないので、タップの形式は、いまの機器の形式（inputFormat）と同じでなければならず、
    // 違うと AVAudioEngine が NSException を投げて落ちる（Swift では捕まえられない）。経路が変わった直後は
    // outputFormat に前の形式が残りうるので、機器の形式を確認してから、それでタップを付ける。
    private func restartEngineIfStopped(_ reason: String) {
        guard UIApplication.shared.applicationState == .active else {
            // バックグラウンドにいた時間を、待った時間に数えない。
            voiceWaitStartedAt = nil
            return
        }
        let session = AVAudioSession.sharedInstance()
        guard !audioIdle, !trialHoldsInput else { return }
        // セッションを有効にできていなければ、フォアグラウンドにいる間、ここで有効にし直す。フォアグラウンドのまま
        // 失敗した場合は、didBecomeActive が来ないため。割り込み中は呼ばない（Apple の文書「Handling audio interruptions」:
        // began では「Update the UI as necessary」）。
        if !sessionActive {
            guard interruption == .none, activateSession(session, reason) else { return }
        }
        stopInputUnitIfNeeded(session, reason)
        guard !waitForUSBInput(session, reason) else { return }
        guard !inputRunning, ProcessInfo.processInfo.systemUptime >= engineHoldUntil else { return }
        repairCategoryIfChanged(session, reason)
        // 開始すると、すぐに音声が来て更新されることがあるので、先に読む。
        lock.lock()
        let previousInputAt = lastInputAt
        lock.unlock()
        // ELF-MN1 をつないでいない端末で SRD プラグインの関数を呼んだときの動作は分からないので、呼ばない。
        let deviceState = Self.elfInputAvailable(session) ? "\(SrdElfDevice.state)" : "ELF-MN1 の入力なし"
        var node = engine.inputNode
        node.removeTap(onBus: 0)
        vadLock.lock()
        vadResetReason = "エンジンの再起動"
        vadLock.unlock()
        sound.requestReset("エンジンの再起動")
        // voice processing を試すのは、内蔵の経路（VoiceRoute.builtIn）で、USBAudio が使えないときだけ。ほかの経路（ELF-MN1、
        // ELF-MN1 以外の USB と HDMI、イヤホン、Bluetooth）で使えるかは Apple の文書で確認できておらず、入れる前と同じ動きのままにする。
        // ELF-MN1 の経路（入力が USBAudio）と、USBAudio が使える間の内蔵の経路で試さないのは、VoiceProcessingIO が USBAudio を
        // 入力にした回が、ビルド 589 のログで 4 件あり、4 件とも 1〜4 秒後に入力が 0 のサンプルだけになったため（Item 36）。
        // 受話口（builtInReceiver）も試さない。defaultToSpeaker を付けているので、返答の声が受話口から出るのは意図した
        // 経路ではなく、そこで有効にしたままにすると、声が受話口から出る状態を保つことになる。
        // 経路の入力か出力が空のあいだ（バックグラウンドから戻った直後など）は、どの経路かをまだ言えないので、
        // 有効にも外しもしない。
        // やめる規則は 1 つ: うまくいかなければ外して始め（入れる前と同じ動き）、理由を覚えて試さない。覚えないと、外すことや
        // 設定を戻すこと自体が起こす経路の変更で、試すことを繰り返す。有効にした経路から変わったときも外す。
        let route = Self.voiceRoute(session)
        let usbAvailable = Self.usbAudioAvailable(session)
        if route.settled, node.isVoiceProcessingEnabled, route.kind != voiceEnabledFor {
            dropVoiceProcessing(session, reason, because: "内蔵の経路で有効にしたあと、経路が変わった（\(route.text)）")
            node = engine.inputNode
        } else if route.kind == .builtIn, !usbAvailable, voiceDropReason == nil, !node.isVoiceProcessingEnabled {
            do {
                // 有効にすると入力の形式が変わりうるので、機器の形式を読む前に行う。
                try node.setVoiceProcessingEnabled(true)
                voiceEnabledFor = .builtIn
            } catch {
                voiceDropReason = "有効にできなかった: \(error)"
            }
        }
        let current = Self.voiceRoute(session)
        // ELF-MN1 の経路の入力が一時的に空の間に、AVAudioEngine で開始しない。
        if usbAvailable, !current.settled {
            let now = ProcessInfo.processInfo.systemUptime
            let started = routeWaitStartedAt ?? now
            routeWaitStartedAt = started
            guard now - started >= Self.routeWaitSeconds else {
                reportRestartProblem("経路の入力か出力が空なので、決まるのを待っている: \(current.text)", reason)
                return
            }
        } else {
            routeWaitStartedAt = nil
        }
        if current.kind == .elf, !inputUnitGivenUp {
            voiceWaitStartedAt = nil
            guard startInputUnit(session, reason) else { return }
        } else {
            if !attachTap(node, session, reason) {
                // 3 秒を数えるのは、voice processing を有効にしているときだけ。それ以外は、入れる前と同じく、経路が使えるように
                // なるのを待つだけ。
                guard node.isVoiceProcessingEnabled else {
                    voiceWaitStartedAt = nil
                    return
                }
                let now = ProcessInfo.processInfo.systemUptime
                let started = voiceWaitStartedAt ?? now
                voiceWaitStartedAt = started
                guard now - started >= Self.voiceProcessingWaitSeconds else { return }
                dropVoiceProcessing(session, reason, because: "有効にすると入力の形式が \(Int(Self.voiceProcessingWaitSeconds)) 秒 0 のままだった")
                node = engine.inputNode
                guard attachTap(node, session, reason) else { return }
            }
            voiceWaitStartedAt = nil
            engine.prepare()
            do {
                try engine.start()
            } catch {
                guard node.isVoiceProcessingEnabled else {
                    reportRestartProblem("マイクを始められなかった: \(error)", reason)
                    return
                }
                node.removeTap(onBus: 0)
                dropVoiceProcessing(session, reason, because: "有効にするとエンジンを始められなかった: \(error)")
                node = engine.inputNode
                guard attachTap(node, session, reason) else { return }
                engine.prepare()
                do {
                    try engine.start()
                } catch {
                    reportRestartProblem("マイクを始められなかった: \(error)（voice processing は外した: \(voiceDropReason ?? "")）", reason)
                    return
                }
            }
        }
        // ログに出す、無効の理由。試す経路ならやめた理由、それ以外は、いまの経路で試していない理由。
        var voiceProblem: String?
        if !node.isVoiceProcessingEnabled {
            if route.kind == .elf {
                voiceProblem = "ELF-MN1 の経路（入力が USBAudio）では試さない（Item 36。VoiceProcessingIO が USBAudio を入力にすると 0 のサンプルだけになる）"
            } else if route.kind == .builtIn, usbAvailable {
                voiceProblem = voiceDropReason ?? "USBAudio が使える間は試さない（Item 36。VoiceProcessingIO が USBAudio を入力にすると 0 のサンプルだけになる）"
            } else if route.kind == .builtIn {
                voiceProblem = voiceDropReason
            } else {
                voiceProblem = route.settled ? "この経路では試さない（\(route.text)）" : "経路がまだ決まっていない（\(route.text)）"
            }
        }
        lastRestartProblem = nil
        inputOpenedAt = ProcessInfo.processInfo.systemUptime
        // 12-23 10:08 に始まり、アプリを開き直しても 0 が続いた状態は、画面がつながる 0.8 秒前に入力を開き、画面の接続から 9 ミリ秒後に開き直した
        // 直後に始まった（ビルド 658）。同じ状態が起きたときに、開いた時点の条件を比べる。
        // 時刻は systemUptime なので、iPad のスリープの間は進まない。
        func since(_ time: TimeInterval) -> String { time > 0 ? "\(String(format: "%.3f", inputOpenedAt - time)) 秒" : "通知なし" }
        emit("inputOpen", "方式 \(inputUnit != nil ? "RemoteIO" : "AVAudioEngine")、DeviceState \(deviceState)、画面 \(UIScreen.screens.count) 個、画面か経路が最後に変わってから \(since(connectionChangedAt))、前面に出てから \(since(activeAt))、最後に音声が来てから \(previousInputAt > 0 ? since(previousInputAt) : "まだ来ていない")、connectionID \(SrdElfDevice.compareConnectionID())、ほかのアプリの音 \(session.isOtherAudioPlaying)、前の入力が 0 \(zeroStateSaved)、時計 \(Date().formatted(.iso8601))（\(reason)）: \(Self.describe(session))")
        inputOpensInGap += 1
        inputOpenedWithUnit = inputUnit != nil
        inputOpenedBeforeDisplay = UIScreen.screens.count < 2 && Self.elfInputAvailable(session)
        firstOpenDone = true
        lock.lock()
        soundInputSeconds = 0
        lock.unlock()
        let reasonText = voiceProblem.map { " 理由: \($0)" } ?? ""
        let available = session.availableInputs?.map(\.portType.rawValue).joined(separator: ",") ?? "なし"
        emit("voiceProcessing", "enabled=\(node.isVoiceProcessingEnabled) bypassed=\(node.isVoiceProcessingBypassed)\(reasonText) \(Self.describe(session))（\(reason)）。availableInputs=[\(available)]")
        // Item 36: voice processing が有効な経路では、Apple の AEC がすでに効いているので、AEC3（SrdEcho）は通さない。
        // Item 36: AEC の出力は、SrdEcho が実行中に測った減衰が基準を満たす間だけ使う。満たさない間は、返答の再生中も渡さない。
        if let passes = echo.restart(voiceProcessingEnabled: node.isVoiceProcessingEnabled, reason: reason) {
            emitEchoPasses(passes)
        }
        lock.lock()
        let active = listening
        voiceProcessingActive = node.isVoiceProcessingEnabled
        lock.unlock()
        // 聞き取りを止めている間にエンジンを付け直しても（前面に戻ったときなど）、止めていることは変わらない。
        emit(NativeEvent(kind: "engine", text: "付け直した（\(reason)）", engineRunning: true))
        beginInputCheck(lastZeroAction.map { "操作 \($0) のあと" } ?? "入力を開いたあと（\(reason)）")
        emit(NativeEvent(kind: "listening", text: "エンジンを付け直した（\(reason)）", listening: active))
    }

    // USBAudio（ELF-MN1）が使えるのに、経路の入力が内蔵マイクのとき、内蔵マイクで開かずに、USBAudio に切り替わるのを待つ。
    // 待っている間は true。待つ時間に上限を付けて内蔵マイクで開かないのは、聞き取りを ELF-MN1 のマイクで行うため（オーナーの決定）。
    // ビルド 591 では、フォアグラウンドに戻ったときの override（経路の変更の理由 4）で内蔵マイクに変わり、アプリを起動し直すまで
    // 続いた。このアプリのコードは override を呼ばない（呼ぶのは Unity と推測）。Apple の文書によると、overrideOutputAudioPort の
    // .speaker は、ほかの設定に関係なく内蔵のスピーカーとマイクに切り替え、.none を呼ぶか経路が変わるまで続く。
    // setPreferredInput だけでは切り替わらない場合があるので、先に解除する。
    private func waitForUSBInput(_ session: AVAudioSession, _ reason: String) -> Bool {
        let inputs = session.currentRoute.inputs
        // 経路の入力が一時的に空の間は、判断しない。
        guard !inputs.isEmpty else { return false }
        guard !inputs.contains(where: { $0.portType == .usbAudio }),
              let port = session.availableInputs?.first(where: { $0.portType == .usbAudio }) else {
            finishUSBWait(session, reason)
            return false
        }
        if engine.isRunning {
            engine.inputNode.removeTap(onBus: 0)
            engine.stop()
            emit(NativeEvent(kind: "engine", text: "USBAudio が使えるので、内蔵マイクの入力を止めた（\(reason)）: \(Self.describe(session))", engineRunning: false))
        }
        // voice processing は mode を変えて、使える経路を絞るので、先に外す。
        if engine.inputNode.isVoiceProcessingEnabled {
            dropVoiceProcessing(session, reason, because: "USBAudio が使えるようになった")
        }
        let now = ProcessInfo.processInfo.systemUptime
        if usbWaitStartedAt == nil {
            usbWaitStartedAt = now
            usbRequests = 0
        }
        guard usbRequests == 0 || now - usbRequestedAt >= Self.usbRequestIntervalSeconds else { return true }
        usbRequestedAt = now
        usbRequests += 1
        do {
            try session.overrideOutputAudioPort(.none)
            try session.setPreferredInput(port)
        } catch {
            reportRestartProblem("USBAudio を入力に指定できなかった: \(error)", reason)
            return true
        }
        guard !session.currentRoute.inputs.contains(where: { $0.portType == .usbAudio }) else {
            finishUSBWait(session, reason)
            return false
        }
        reportRestartProblem("入力が USBAudio に切り替わるのを待っている: \(Self.voiceRoute(session).text)", reason)
        return true
    }

    private func finishUSBWait(_ session: AVAudioSession, _ reason: String) {
        guard let started = usbWaitStartedAt else { return }
        usbWaitStartedAt = nil
        emit("session", "USBAudio への切り替わりを待つのを終えた（\(Self.seconds(ProcessInfo.processInfo.systemUptime - started)) 秒、指定 \(usbRequests) 回、\(reason)）: \(Self.describe(session))")
    }

    // 前面にいるのに、入力から音が来ない時間を測る。長く続いたら ERROR を 1 行出し、音声が来ていなければ、セッションとエンジンを
    // 作り直す。内蔵マイクには切り替えない（オーナーの決定）。メインスレッドで呼ぶ。
    private func superviseInput() {
        guard UIApplication.shared.applicationState == .active else {
            finishInputGap(nil)
            return
        }
        let now = ProcessInfo.processInfo.systemUptime
        lock.lock()
        let arriving = now - lastInputAt < 1
        let zero = zeroInputSeconds > 0 && !voiceProcessingActive
        let voiceActive = self.voiceActive
        lock.unlock()
        let settling = arriving && !zero && now - inputOpenedAt < Self.soundReturnedSeconds
        if arriving, !zero, !settling {
            inputOpenedBeforeDisplay = false
            finishInputGap(now)
            return
        }
        let started = inputGapStartedAt ?? now
        inputGapStartedAt = started
        if settling, inputOpensInGap < Self.inputOpensLimit { return }
        let elapsed = now - started
        guard elapsed >= Self.inputGapLimitSeconds else { return }
        let session = AVAudioSession.sharedInstance()
        if !inputGapReported {
            inputGapReported = true
            // Sentry は ERROR を本文でまとめるので、変わる値は次の行に分ける。
            emit("error", "入力が開かない: \(inputGapCause(session, zero: arriving && zero, settling: settling))")
            emit("session", "入力が開かない状態が \(Self.seconds(elapsed)) 秒続いた: \(Self.describe(session))、\(lastRestartProblem ?? "開始のエラーなし")、\(lastSessionProblem ?? "セッションのエラーなし")")
        }
        // 0 のサンプルが来ている間と、開き直すために閉じている間は、reopenInputIfZero が扱う。ただし、割り込みの終わりが通知されない
        // まま 0 が来続けると、reopenInputIfZero は何もしないので、ここで回復する。
        guard trial == nil, !arriving || settling || interruption != .none || !sessionActive, now >= engineHoldUntil, elapsed >= nextRecoveryAfter else { return }
        if voiceActive {
            let waiting = recoveryVoiceWaitStartedAt ?? now
            recoveryVoiceWaitStartedAt = waiting
            guard now - waiting >= Self.recoveryVoiceWaitSeconds else { return }
        }
        recoveryVoiceWaitStartedAt = nil
        // RemoteIO で開いても音が続かなかったら、次は AVAudioEngine で開き、それでも続かなければ RemoteIO に戻す。毎回 RemoteIO から
        // 始めると、RemoteIO だけが動かないときに、回復を何度繰り返しても聞き取れない。
        let unitFailed = inputOpensInGap > 0 && inputOpenedWithUnit
        inputOpensInGap = 0
        nextRecoveryAfter = elapsed + Self.recoveryIntervalSeconds[min(inputRecoveries, Self.recoveryIntervalSeconds.count - 1)]
        inputRecoveries += 1
        recoverInput(session, "入力が開かない状態が続いた（回復 \(inputRecoveries) 回目）")
        if unitFailed {
            giveUpInputUnit("RemoteIO で開いても音が続かなかった")
        }
    }

    private func finishInputGap(_ now: TimeInterval?) {
        if let now, let started = inputGapStartedAt, inputGapReported {
            emit("session", "入力から音が来るようになった（\(Self.seconds(now - started)) 秒後、回復 \(inputRecoveries) 回）: \(Self.describe(AVAudioSession.sharedInstance()))")
        }
        inputGapStartedAt = nil
        inputGapReported = false
        inputRecoveries = 0
        nextRecoveryAfter = 0
        recoveryVoiceWaitStartedAt = nil
        inputOpensInGap = 0
    }

    private func inputGapCause(_ session: AVAudioSession, zero: Bool, settling: Bool) -> String {
        let route = Self.voiceRoute(session)
        if zero || trial != nil { return "0 のサンプルだけが来る" }
        if settling { return "開いては止まることを繰り返す" }
        if interruption != .none { return "割り込みが終わらない" }
        if audioIdle { return "アプリの音声を止めている" }
        if !sessionActive { return "音声のセッションを有効にできない" }
        if !route.settled { return "経路の入力か出力が空" }
        if usbWaitStartedAt != nil { return "経路が内蔵マイクから USBAudio に切り替わらない" }
        if inputRunning { return "開始したが、音声が来ない" }
        return route.kind == .elf && !inputUnitGivenUp ? "RemoteIO を開始できない" : "AVAudioEngine を開始できない"
    }

    // 音声のオブジェクトを破棄し、セッションを無効にしてから、カテゴリの設定からやり直す。ビルド 591 では、内蔵マイクのまま戻らなかった
    // 経路が、アプリを起動し直してカテゴリを設定し、セッションを有効にした時点で USBAudio に戻った。
    private func recoverInput(_ session: AVAudioSession, _ reason: String) {
        // 割り込みの終わりの通知は、届かないことがある（Apple の文書「Handling audio interruptions」）。前面にいるので、有効にしてみる。
        // 通話などの間は、有効にできずに失敗するだけで、割り込んだ側は止まらない。
        interruption = .none
        categoryApplied = false
        stopInputUnit()
        replaceEngine(session)
        resetInputUnitProblems()
        voiceDropReason = nil
        voiceEnabledFor = nil
        routeWaitStartedAt = nil
        emit(NativeEvent(kind: "engine", text: "セッションとエンジンを作り直す（\(reason)）: \(Self.describe(session))", engineRunning: false))
        // すでに止めている間は、advanceAudioIdle が有効にするのをリトライしている。
        guard !audioIdle else { return }
        audioIdle = true
        let now = ProcessInfo.processInfo.systemUptime
        sessionDeactivateAt = now + Self.audioOutputSettleSeconds
        engineHoldUntil = now + Self.audioOutputSettleSeconds * 2
        emit(NativeEvent(kind: "audioOutput", text: "Unity の出力を止める", listening: false))
    }

    private func replaceEngine(_ session: AVAudioSession) {
        if engine.inputNode.isVoiceProcessingEnabled {
            // 新しいエンジンにしても、mode は voiceChat のまま残り、dropVoiceProcessing も呼ばれない。ELF-MN1 をつないでも、声が iPad の
            // スピーカーから出続けるので、次に入力を開く前に、カテゴリを設定し直す。
            voiceEnabledFor = nil
            categoryApplied = false
            sessionActive = false
        }
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()
        engine = AVAudioEngine()
        observeConfigurationChange(session)
    }

    private func startInputUnit(_ session: AVAudioSession, _ reason: String) -> Bool {
        let attemptedAt = ProcessInfo.processInfo.systemUptime
        do {
            let unit = try SrdInputUnit(session: session) { [weak self] in self?.feed($0, $1) }
            emitClock(observer.restart(method: "RemoteIO", sampleRate: unit.sampleRate))
            do {
                try unit.start()
            } catch {
                unit.stop()
                throw error
            }
            inputUnit = unit
            inputUnitStartedAt = ProcessInfo.processInfo.systemUptime
            inputUnitSessionRate = session.sampleRate
            inputUnitStartFailingSince = nil
            emit("format", "マイク RemoteIO \(Int(unit.sampleRate))Hz 1ch（機器は \(unit.hardwareChannels)ch、\(reason)）")
            return true
        } catch {
            // エラーの種類で除外しない。ビルド 683 では、待てば直るとみなして数えなかったエラーが続き、AVAudioEngine に
            // 切り替わらず、マイクが 1 度も開かなかった。
            noteInputUnitStartFailure(error, attemptedAt: attemptedAt)
            reportRestartProblem("RemoteIO の入力を始められなかった: \(error)", reason)
            return false
        }
    }

    private func stopInputUnit() {
        inputUnit?.stop()
        inputUnit = nil
    }

    // iOS が止めた開始は、音声が 1 度も来ていなくても 1 回では断念しない。ELF-MN1 では、開始の約 0.3〜0.4 秒後に経路の変更（理由 8）で
    // 止められ、RemoteIO で音声が来るかを確認する前に AVAudioEngine に切り替わっていた（ビルド 684）。iOS が止めた
    // Audio Unit を開始し直す方法は、jitsi/webrtc の PR（未マージ。https://github.com/jitsi/webrtc/pull/12）と同じ。
    private func noteInputUnitSilentStart(stoppedBySystem: Bool) {
        inputUnitSilentStarts += 1
        guard !(inputUnitDelivered || stoppedBySystem) || inputUnitSilentStarts >= Self.inputUnitSilentStartLimit else { return }
        giveUpInputUnit("RemoteIO を開始しても音声が続かないことが \(inputUnitSilentStarts) 回続いた")
    }

    private func noteInputUnitStartFailure(_ error: Error, attemptedAt: TimeInterval) {
        let now = ProcessInfo.processInfo.systemUptime
        // 前の失敗から、この開始まで間が空いていれば、続いた失敗とみなさない。開始にかかった時間は、間に含めない。
        let since = attemptedAt - inputUnitStartFailedAt <= 1 ? inputUnitStartFailingSince ?? attemptedAt : attemptedAt
        inputUnitStartFailingSince = since
        inputUnitStartFailedAt = now
        guard now - since >= Self.inputUnitStartFailingLimitSeconds else { return }
        giveUpInputUnit("RemoteIO の開始の失敗が \(Self.seconds(now - since)) 秒続いた（\(error)）")
    }

    private func giveUpInputUnit(_ problem: String) {
        guard !inputUnitGivenUp else { return }
        inputUnitGivenUp = true
        emit("inputCheck", "\(problem)ので、AVAudioEngine で入力を開く")
    }

    // 切り替えるのは、0 のサンプルが来ているときだけ。開かないときと止まるときは、superviseInput と stopInputUnitIfNeeded が切り替える。
    // 0 のサンプルは、AVAudioEngine でも来る（ビルド 573〜684）ので、RemoteIO の不具合とは限らない。挿し直したあとは RemoteIO から試す。
    func useProvenInput() -> Bool {
        lock.lock()
        let zero = zeroInputOngoing || zeroInputSeconds > 0
        lock.unlock()
        // 操作を試している間は、入力を閉じたり、開く方法を変えたりしない。結果を比べられなくなるため。
        guard zero, !inputUnitGivenUp, trial == nil else { return false }
        lastZeroAction = "AVAudioEngine への切り替え"
        if inputUnit != nil {
            stopInputUnit()
            // 残すと、開き直した直後に、前の 0 の秒数で閉じる。
            lock.lock()
            zeroInputSeconds = 0
            lock.unlock()
            engineHoldUntil = max(engineHoldUntil, ProcessInfo.processInfo.systemUptime + Self.inputRestartDelaySeconds)
        }
        giveUpInputUnit("0 のサンプルだけが来て、DeviceHealth が切り替えを指示した")
        return true
    }

    private func resetInputUnitProblems() {
        inputUnitGivenUp = false
        preferredEngineSoundAt = nil
        inputUnitSilentStarts = 0
        inputUnitStartFailingSince = nil
    }

    // 250 ms ごとに、メインスレッドで呼ぶ。superviseInput の回復を待たないのは、始まるまで 10 秒かかるため。
    private func leaveSilentEngine() {
        guard let soundAt = preferredEngineSoundAt else { return }
        let session = AVAudioSession.sharedInstance()
        let now = ProcessInfo.processInfo.systemUptime
        lock.lock()
        let sounds = zeroInputSeconds == 0 && now - lastInputAt < 1
        lock.unlock()
        // 入力を開かないのが正しい間は、数えない。
        let waits = UIApplication.shared.applicationState != .active || interruption != .none || audioIdle || trial != nil
        if sounds || waits {
            preferredEngineSoundAt = now
            return
        }
        guard now - soundAt >= Self.preferredEngineLimitSeconds else { return }
        closeInput(session)
        resetInputUnitProblems()
        engineHoldUntil = now + Self.inputRestartDelaySeconds
        emit("inputCheck", "AVAudioEngine で音が \(Self.seconds(now - soundAt)) 秒入らないので、RemoteIO に戻す: \(Self.describe(session))")
    }

    private func beginInputCheck(_ label: String) {
        lock.lock()
        let previous = inputCheck
        inputCheck = InputCheck(label: label, method: inputUnit != nil ? "RemoteIO" : "AVAudioEngine", startedAt: ProcessInfo.processInfo.systemUptime)
        lock.unlock()
        if let previous {
            reportInputCheck(previous)
        }
    }

    // 音声が来ないまま時間が過ぎた集計も、結果を出す。
    private func finishStalledInputCheck() {
        lock.lock()
        var stalled: InputCheck?
        if let check = inputCheck, ProcessInfo.processInfo.systemUptime - check.startedAt >= Self.inputCheckGiveUpSeconds {
            stalled = check
            inputCheck = nil
        }
        lock.unlock()
        if let stalled {
            reportInputCheck(stalled)
        }
    }

    private func reportInputCheck(_ check: InputCheck) {
        let first = check.firstSoundAt.map { "\(Self.seconds($0)) 秒" } ?? "なし"
        emit("inputCheck", "\(check.label): 方式 \(check.method)、受け取った音声 \(Self.seconds(check.seconds)) 秒、うち 0 のサンプルだけ \(Self.seconds(check.zeroSeconds)) 秒、最初の音まで \(first)、peak \(Self.peakDb(check.peak)) dB。起動からの合計: USBAudio の入力が動いている間の経路の変更 \(routeChangesWhileRunning) 回、iOS が RemoteIO を止めた \(inputStopsBySystem) 回、0 のサンプルだけになった \(zeroInputCount) 回、そのうち音が戻った \(zeroInputRecoveries) 回")
    }

    // 経路の変更だけでは止めない。止めるのは、使い続けられないときだけ。経路の入力か出力が一時的に空の間は、経路とサンプルレートを
    // 判断しない。
    private func stopInputUnitIfNeeded(_ session: AVAudioSession, _ reason: String) {
        guard let unit = inputUnit else { return }
        lock.lock()
        let lastInputAt = self.lastInputAt
        lock.unlock()
        let route = Self.voiceRoute(session)
        let silent = ProcessInfo.processInfo.systemUptime - max(lastInputAt, inputUnitStartedAt)
        if lastInputAt > inputUnitStartedAt {
            inputUnitDelivered = true
        }
        let stoppedBySystem = !unit.isRunning
        let problem: String
        if stoppedBySystem {
            problem = "iOS が止めた"
            inputStopsBySystem += 1
            engineHoldUntil = max(engineHoldUntil, ProcessInfo.processInfo.systemUptime + Self.inputRestartDelaySeconds)
        } else if route.settled, route.kind != .elf {
            problem = "ELF-MN1 の経路ではなくなった"
        } else if route.settled, session.sampleRate != inputUnitSessionRate {
            problem = "サンプルレートが \(Int(inputUnitSessionRate))Hz から \(Int(session.sampleRate))Hz に変わった"
        } else if silent >= Self.inputUnitStallSeconds {
            problem = "音声が \(Self.seconds(silent)) 秒来ない"
        } else {
            return
        }
        if lastInputAt - inputUnitStartedAt >= Self.inputUnitStableSeconds {
            resetInputUnitProblems()
        } else if stoppedBySystem || route.settled && route.kind == .elf {
            // iOS が止めたときは、経路が空でも数える。経路は、iOS が止めた時点で一時的に空になることがあり、除外すると上限に達しない。
            noteInputUnitSilentStart(stoppedBySystem: stoppedBySystem)
        }
        stopInputUnit()
        emit(NativeEvent(kind: "engine", text: "RemoteIO の入力を止めた（\(problem)、\(reason)）: \(Self.describe(session))", engineRunning: false))
    }

    // エンジンは動いているのに、iOS が 0 のサンプルだけを渡し続けるとき、入力を閉じてから開き直す（Item 92）。ELF-MN1 の
    // USBAudio で、経路の変更（理由 8）の直後に開始し直したあと、この状態になる（ビルド 573、574、591、644、646、648）。エラーも
    // 通知も来ないので、値で判定する。Apple の文書に、この状態の検出や回復の方法は見つからなかった（Developer Forums の 836510 に
    // 同じ報告がある）。
    // 入力だけを 15〜60 秒閉じても（671）、入力を閉じてからセッションを 15 秒か 30 秒無効にしても（684）0 のままだったが、
    // voiceChat で開くと戻り、普段の設定に戻しても音が続いた（699）。戻らなければ、ほかの操作（zeroSteps）を 1 つずつ試す。
    // iPad の内蔵マイクに切り替えないのは、利用者が ELF-MN1 の中のキャラクターに向かって話すため（オーナーの決定）。
    private func reopenInputIfZero() {
        guard UIApplication.shared.applicationState == .active, sessionActive, interruption == .none, inputRunning, trial == nil else { return }
        lock.lock()
        let zeroSeconds = zeroInputSeconds
        let soundSeconds = soundInputSeconds
        let voiceActive = self.voiceActive
        let voiceEndedAt = self.voiceEndedAt
        let voiceActiveSince = self.voiceActiveSince
        let musicPlaying = self.musicPlaying
        lock.unlock()
        let session = AVAudioSession.sharedInstance()
        let now = ProcessInfo.processInfo.systemUptime
        // ELF-MN1 を外している間の、ほかのマイクの音は数えない。
        if lastZeroAction != nil || zeroStateSaved, soundSeconds >= Self.soundReturnedSeconds, Self.usesElfInput(session) || zeroOnUnknownInput && Self.mayUseElfInput(session) {
            let action = lastZeroAction ?? "アプリを開き直した"
            zeroStateSaved = false
            zeroOnUnknownInput = false
            zeroConnectionID = nil
            emit(NativeEvent(kind: "engine", text: "入力に音が戻った（最後の操作: \(action)、音が続いた \(Self.seconds(soundSeconds)) 秒）: \(Self.describe(session))", engineRunning: true))
            var progress = ZeroProgress.load()
            progress.zero = false
            progress.save()
            zeroSettlePending = true
            zeroDisplayWaitUntil = nil
            if lastStepWasProven { provenStepWorked = true }
            if provenStepWorked, progress.roundFinished {
                provenStepTried = false
            } else {
                allowProvenStep()
            }
            zeroInputOngoing = false
            soundStateLogged = false
            lastZeroAction = nil
            zeroInputRecoveries += 1
            return
        }
        if zeroSettlePending || reopensFirst, soundSeconds >= Self.zeroSettledSeconds, session.currentRoute.inputs.contains(where: { $0.portType == .usbAudio }) {
            settleZero()
        }
        guard zeroSeconds >= Self.zeroInputLimitSeconds, !audioIdle else { return }
        guard !engine.inputNode.isVoiceProcessingEnabled else {
            // voice processing は無音を 0 で渡すことがあるが、使うのは内蔵の経路だけである。ほかの経路に変わっても外せずに残っていたら、
            // 入力を作り直す。
            if zeroSeconds >= Self.unknownInputZeroSeconds, Self.mayUseElfInput(session) {
                emit("session", "voice processing が有効なまま、0 のサンプルが \(Self.seconds(zeroSeconds)) 秒続いたので、入力を作り直す: \(Self.describe(session))")
                closeInput(session)
            }
            return
        }
        if !Self.usesElfInput(session) {
            guard zeroSeconds >= Self.unknownInputZeroSeconds, Self.mayUseElfInput(session) else { return }
            if !zeroOnUnknownInput {
                zeroOnUnknownInput = true
                emit("session", "ELF-MN1 のマイクか判断できない入力で、0 のサンプルが \(Self.seconds(zeroSeconds)) 秒続いたので、音を戻す操作を行う: \(Self.describe(session))")
            }
        }
        if !zeroInputOngoing {
            zeroInputOngoing = true
            zeroInputCount += 1
            var progress = ZeroProgress.load()
            progress.zero = true
            progress.save()
            zeroStateSaved = true
            emit(NativeEvent(kind: "engine", text: "入力が 0 のサンプルだけになった（\(Self.seconds(zeroSeconds)) 秒）: \(Self.describe(session))", engineRunning: true))
            logInputState("0 を検出したとき", session)
            if zeroFrameworkLoggedAt.map({ now - $0 >= Self.zeroFrameworkIntervalSeconds }) ?? true {
                zeroFrameworkLoggedAt = now
                logAudioFramework("0 を検出したとき", changedAt: Date(timeIntervalSinceNow: -zeroSeconds))
            } else {
                emit("inputState", "0 を検出したとき: iOS の音声のログは読まない（前に読んでから \(Int(Self.zeroFrameworkIntervalSeconds)) 秒以内）")
            }
        }
        // 操作の途中で挿し直されると、経路の変更の通知では分からない。挿し直した直後の 0 は、1 秒閉じる開き直しで戻るので、先に行う。
        let connectionID = SrdElfDevice.connectionID
        if let connectionID, let zeroConnectionID, connectionID != zeroConnectionID {
            emit("session", "0 のサンプルが続いている間に、USB が挿し直された")
            noteReplug()
        }
        zeroConnectionID = connectionID ?? zeroConnectionID
        // 接続を待たせて開いた入力の結果が出るまで、ほかの操作をしない。
        guard !holdsDisplay else { return }
        // 画面がつながる前に開いた入力の 0 は、つながったあとに開き直すと戻った（ビルド 797、12-26 17:25）。アプリの声を止めずに済むので、
        // 声を止める操作より先に、対話の間も行う。
        if inputOpenedBeforeDisplay, !isQuiet(now, for: Self.inputRestartDelaySeconds) {
            let until = zeroDisplayWaitUntil ?? now + Self.zeroDisplayWaitSeconds
            zeroDisplayWaitUntil = until
            if now < until { return }
        }
        if inputOpenedBeforeDisplay, isQuiet(now, for: Self.inputRestartDelaySeconds) {
            inputOpenedBeforeDisplay = false
            lastStepWasProven = false
            lastZeroAction = Self.displayReopenName
            emit("zeroTrial", "最初の操作: \(Self.displayReopenName)")
            closeInput(session)
            engineHoldUntil = now + Self.inputRestartDelaySeconds
            postponeRecovery(until: engineHoldUntil)
            return
        }
        let voiceStuck = voiceActive && now - max(voiceActiveSince, provenStepEndedAt) >= Self.zeroVoiceWaitSeconds
        if voiceStuck { provenStepTried = false }
        // 曲の再生中は、操作のたびに曲が数秒途切れるので、間隔を空ける。止めないままにしないのは、環境音を流し続けると、音が戻らないため。
        let musicWait = provenStepWorked ? Self.provenStepRetrySeconds : Self.musicStepIntervalSeconds
        let canInterrupt = !voiceActive && (!musicPlaying || now - stepEndedAt >= musicWait)
        // 間隔を空けるとほかの操作を試し終えるまでに数時間かかるので、音が戻った実績のある provenStep と交互に行う。
        if musicPlaying, canInterrupt, !lastStepWasProven { provenStepTried = false }
        // 対話の間と曲の再生中も、provenStepMaxRuns 回までは待たずに行う。上限を付けるのは、効かない端末で、声と曲を止め続けないため。
        if !provenStepTried, canInterrupt || voiceStuck || provenStepRuns < Self.provenStepMaxRuns, zeroReopened || !reopensFirst {
            provenStepTried = true
            startTrial(Self.provenStep, ZeroProgress.load(), session, now)
            return
        }
        if !zeroReopened {
            zeroReopened = true
            lastStepWasProven = false
            lastZeroAction = Self.zeroReopenName
            emit("zeroTrial", "最初の操作: \(Self.zeroReopenName)")
            closeInput(session)
            engineHoldUntil = now + Self.zeroInputCloseSeconds
            postponeRecovery(until: engineHoldUntil)
            return
        }
        // 返答の声を途切れさせないよう、対話が終わるのを待つ。曲の再生中は、間隔が空くのを待つ。
        guard canInterrupt else { return }
        var progress = ZeroProgress.load()
        let before = progress
        guard !progress.roundFinished else {
            if zeroRoundFinishedAt == nil {
                emit("zeroTrial", "使用中に行う操作をすべて試しても、0 のサンプルだけが来る。\(Int(Self.zeroRoundIntervalSeconds)) 秒後に、最初から試す。それまでは、\(Int(Self.provenStepRetrySeconds)) 秒から \(Int(Self.provenStepRetryMaxSeconds)) 秒まで間隔を延ばしながら \(Self.provenStep.number) 番を行う")
            }
            let finishedAt = zeroRoundFinishedAt ?? now
            zeroRoundFinishedAt = finishedAt
            if now - finishedAt >= Self.zeroRoundIntervalSeconds {
                zeroRoundFinishedAt = nil
                resetProvenStep()
                progress.start = (progress.start + 1) % (Self.zeroSteps.count - 1)
                progress.engineTried = false
                progress.tried = 0
                progress.save()
            } else if now - provenStepEndedAt >= (voiceEndedAt > provenStepEndedAt ? Self.provenStepRetrySeconds : provenStepRetryInterval) {
                provenStepTried = false
                provenStepRetries += 1
            }
            return
        }
        let step = Self.zeroStep(at: progress)
        if progress.engineTried {
            progress.tried += 1
        } else {
            progress.engineTried = true
        }
        // 途中でアプリが終了しても、次の起動で同じ操作を繰り返さないよう、始める前に保存する。
        progress.save()
        startTrial(step, before, session, now)
    }

    private func closeInput(_ session: AVAudioSession) {
        stopInputUnit()
        replaceEngine(session)
        clearZeroInput()
    }

    private func clearZeroInput() {
        // 0 のサンプルになる前に開いた回数を、このあとの開き直しに足さない。足すと、開き直して音が戻った直後の入力を、superviseInput が
        // 「開いては止まる」とみなして閉じる。
        inputOpensInGap = 0
        lock.lock()
        zeroInputSeconds = 0
        soundInputSeconds = 0
        lock.unlock()
    }

    // 閉じ終わった時点で superviseInput の回復が同時に動くと、開き直した結果を見る前に、断念した方式に戻す。開き直してから待つ。
    private func postponeRecovery(until: TimeInterval) {
        if let started = inputGapStartedAt {
            nextRecoveryAfter = max(nextRecoveryAfter, until + Self.inputGapLimitSeconds - started)
        }
    }

    // 操作の途中で、普段の入力を開いてはいけない間は true。
    private var trialHoldsInput: Bool {
        guard let trial else { return false }
        if trial.step.probe != nil { return true }
        if case .listening = trial.phase { return false }
        return true
    }

    private func startTrial(_ step: ZeroStep, _ progress: ZeroProgress, _ session: AVAudioSession, _ now: TimeInterval) {
        if let reason = step.usesEngine && inputUnitGivenUp ? "すでに AVAudioEngine で開いている" : step.unavailable?(session) {
            emit("zeroTrial", "操作の結果: \(step.title): 実行できない（\(reason)）")
            return
        }
        var trial = ZeroTrial(step: step, progress: progress, startedAt: now, connectionID: SrdElfDevice.connectionID, routeChanges: routeChangeCount, phase: .listening, openedAt: now)
        lastStepWasProven = step.number == Self.provenStep.number
        if lastStepWasProven {
            provenStepWorked = false
            // 入力を開けないまま、声を止め続けないための上限。セッションを有効にできたら、openForTrial が数え直す。
            trial.delaysVoiceUntil = now + Self.audioOutputSettleSeconds + step.closedSeconds + voiceDelayMaxSeconds
        }
        keptCategory = nil
        lastZeroAction = step.title
        emit("zeroTrial", "操作を始める: \(step.title): \(Self.describe(session))")
        lock.lock()
        trialMeter = TrialMeter()
        lock.unlock()
        switch step.close {
        case .none:
            self.trial = trial
            applyTrial(session, now)
        case .input:
            closeInput(session)
            trial.phase = .closed(until: now + step.closedSeconds)
            self.trial = trial
        case .session, .sessionWhileRunning:
            if step.close == .session { closeInput(session) }
            trial.outputStopped = true
            trial.phase = .deactivating(at: now + Self.audioOutputSettleSeconds)
            self.trial = trial
            emit(NativeEvent(kind: "audioOutput", text: "Unity の出力を止める", listening: false))
        }
    }

    // 操作の設定を変える。変えられなければ、操作を終えて false を返す。
    @discardableResult
    private func applyTrial(_ session: AVAudioSession, _ now: TimeInterval) -> Bool {
        guard let step = trial?.step else { return false }
        do {
            if let (category, mode, options) = step.category {
                try session.setCategory(category, mode: mode, options: options)
                categoryApplied = true
            }
            if let result = try step.apply?(session) {
                trial?.applied = result.text
                trial?.undo = result.undo
                trial?.undoAt = step.undoesSoon ? now + 1 : nil
            }
            return true
        } catch {
            finishTrial(.other("実行できない（\(error)）"))
            return false
        }
    }

    // 250 ms ごとに、メインスレッドで呼ぶ。
    private func advanceTrial() {
        guard let trial, UIApplication.shared.applicationState == .active else { return }
        let session = AVAudioSession.sharedInstance()
        let now = ProcessInfo.processInfo.systemUptime
        lock.lock()
        let meter = trialMeter ?? TrialMeter()
        let voiceActive = self.voiceActive
        lock.unlock()
        // 経路が切り替わる途中の、内蔵マイクの音では、戻ったと判断しない。
        let provenSound = trial.delaysVoiceUntil != nil && meter.soundRun >= voiceDelayListenSeconds
            && session.currentRoute.inputs.contains { $0.portType == .usbAudio }
        // 声が鳴る前に、出力を戻す。
        if voiceActive, trial.outputStopped {
            guard let limit = trial.delaysVoiceUntil else {
                stepVoiceAborts += 1
                abortTrial("対話が始まった")
                return
            }
            if provenSound {
                finishTrial(.sound)
                return
            }
            if now >= limit || meter.zeroRun >= Self.voiceDelayZeroSeconds {
                finishTrial(.other("対話の間なので打ち切った"))
                return
            }
        }
        if let at = trial.undoAt, now >= at {
            trial.undo?()
            self.trial?.undo = nil
            self.trial?.undoAt = nil
        }
        switch trial.phase {
        case .deactivating(let at):
            guard now >= at else { return }
            deactivateSession(session)
            if trial.step.close == .sessionWhileRunning { closeInput(session) }
            guard applyTrial(session, now) else { return }
            self.trial?.phase = .closed(until: now + trial.step.closedSeconds)
        case .closed(let until):
            guard now >= until else { return }
            if trial.step.waitsForQuiet, now < until + Self.quietMaxWaitSeconds, !isQuiet(now, for: Self.quietSeconds) { return }
            openForTrial(session, now, until: until)
        case .listening:
            // 結果を出すと、設定を戻すために入力を閉じ、ELF-MN1 に命令を送る。声が途切れないよう、対話が終わるのを待つ。
            if voiceActive {
                let waiting = trial.voiceWaitStartedAt ?? now
                self.trial?.voiceWaitStartedAt = waiting
                guard now - waiting >= Self.recoveryVoiceWaitSeconds else { return }
            }
            let quiet = now - max(trial.openedAt, routeChangedAt) >= Self.trialListenSeconds
            if quiet && meter.soundRun >= Self.trialListenSeconds || provenSound {
                finishTrial(.sound)
            } else if quiet, meter.zeroRun >= Self.trialListenSeconds {
                finishTrial(.zero)
            } else if now - trial.openedAt >= Self.trialMaxListenSeconds {
                finishTrial(.other(meter.seconds > 0 ? "音か 0 のどちらも \(Int(Self.trialListenSeconds)) 秒続かない" : "音声が来ない（\(lastRestartProblem ?? "開始のエラーなし")）"))
            }
        }
    }

    private func openForTrial(_ session: AVAudioSession, _ now: TimeInterval, until: TimeInterval) {
        guard let step = trial?.step else { return }
        // AVCaptureSession は、アプリのセッションを使わずに録音するので、無効のままにする。
        if !sessionActive, step.probe != .capture {
            guard interruption == .none, activateSession(session, "操作 \(step.number)") else {
                if now >= until + Self.quietMaxWaitSeconds {
                    finishTrial(.other("セッションを有効にできない（\(lastSessionProblem ?? "割り込み中")）"))
                }
                return
            }
        }
        // setActive(true) は、戻るまでに数秒かかることがある。その時間を、聞いた時間に数えない。
        let openedAt = ProcessInfo.processInfo.systemUptime
        // 返答の声が出ない方法の間は、出力を止めたままにする。
        if trial?.outputStopped == true, !step.temporary {
            trial?.outputStopped = false
            emit(NativeEvent(kind: "audioOutput", text: "Unity の出力を始める", listening: true))
            engineHoldUntil = openedAt + Self.audioOutputSettleSeconds
        } else {
            engineHoldUntil = openedAt
        }
        lock.lock()
        trialMeter = TrialMeter()
        lock.unlock()
        if step.usesEngine { giveUpInputUnit("0 のサンプルが RemoteIO だけで来るかを確認する") }
        trial?.openedAt = openedAt
        if trial?.delaysVoiceUntil != nil { trial?.delaysVoiceUntil = openedAt + voiceDelayMaxSeconds }
        trial?.phase = .listening
        guard let kind = step.probe else { return }
        let probe = kind.make()
        trial?.probe = probe
        do {
            try probe.start { [weak self] peak, seconds in
                guard let self else { return }
                lock.lock()
                trialMeter?.add(peak, seconds)
                lock.unlock()
            }
        } catch {
            finishTrial(.other("実行できない（\(error)）"))
        }
    }

    private func abortTrial(_ reason: String) {
        guard trial != nil else { return }
        finishTrial(.aborted(reason))
    }

    // 結果を出し、普段の開き方に戻す。音が入り、そのまま聞き取りに使える操作だけは、開いた入力をそのまま使う。
    private func finishTrial(_ outcome: ZeroOutcome) {
        guard let trial else { return }
        self.trial = nil
        let session = AVAudioSession.sharedInstance()
        let now = ProcessInfo.processInfo.systemUptime
        lock.lock()
        let meter = trialMeter ?? TrialMeter()
        trialMeter = nil
        lock.unlock()
        let route = Self.describe(session)
        let usbInput = session.currentRoute.inputs.contains { $0.portType == .usbAudio }
        trial.probe?.stop()
        var result: String
        var keeps = false
        var finished = false
        switch outcome {
        case .sound:
            result = "音"
            // USBAudio 以外の入力の音で、開き方を選ばない。
            keeps = !trial.step.temporary && usbInput
            finished = true
        case .zero:
            result = "0 のサンプル"
            finished = true
        case .other(let text):
            result = text
        case .aborted(let reason):
            // やり直すだけだと、短い間隔の会話が続く間、同じ操作から先に進まない。
            if stepVoiceAborts >= Self.stepMaxVoiceAborts {
                stepVoiceAborts = 0
                result = "途中でやめた（\(reason)）。次の操作に進む"
            } else {
                result = "途中でやめた（\(reason)）。あとでやり直す"
                trial.progress.save()
            }
        }
        if case .aborted = outcome {
            if trial.step.number == Self.provenStep.number { provenStepTried = false }
        } else {
            replugReopened = false
            stepEndedAt = now
            if trial.step.number == Self.provenStep.number {
                provenStepRuns += 1
                provenStepEndedAt = now
                // 5 秒聞いても 0 だったときだけ、先にほかの操作を試す。
                if case .zero = outcome {} else { allowProvenStep() }
            } else {
                stepVoiceAborts = 0
                if provenStepWorked { provenStepTried = false }
            }
        }
        if finished, trial.step.probe != .capture, !usbInput {
            result += "（入力が USBAudio ではないので、比べられない）"
        }
        let connectionID = SrdElfDevice.connectionID
        var replugged = "読めない"
        if let before = trial.connectionID, let connectionID {
            replugged = before == connectionID ? "なし" : "あり"
            if before != connectionID { lastZeroAction = "USB の挿しなおし" }
        }
        let first = meter.firstSoundAt.map { "\(Self.seconds($0)) 秒" } ?? "なし"
        let method = trial.probe?.note ?? (inputUnit != nil ? "RemoteIO" : "AVAudioEngine")
        emit("zeroTrial", "操作の結果: \(trial.step.title): \(result)。最初の音まで \(first)、音が続いた長さ \(Self.seconds(meter.longestSound)) 秒、聞いた長さ \(Self.seconds(meter.seconds)) 秒、peak \(Self.peakDb(meter.peak)) dB、途中の画面と経路の変更 \(routeChangeCount - trial.routeChanges) 回、USB の再接続 \(replugged)、方式 \(method)\(trial.applied.isEmpty ? "" : "、\(trial.applied)"): \(route)")

        if keeps, let category = trial.step.category {
            keptCategory = category
        }
        if keeps, trial.step.usesEngine, replugged != "あり" {
            preferredEngineSoundAt = now
        }
        if !keeps {
            trial.undo?()
            // ほかの操作の結果を、同じ方式で比べるため、RemoteIO に戻す。
            if trial.step.usesEngine {
                closeInput(session)
                resetInputUnitProblems()
            }
            if trial.step.category != nil || trial.probe != nil || trial.undo != nil {
                closeInput(session)
                categoryApplied = false
                if trial.step.probe == .capture { interruption = .none }
                // 次の restartEngineIfStopped が、普段のカテゴリを設定して有効にする。
                sessionActive = false
            }
            if !inputRunning {
                engineHoldUntil = now + Self.zeroInputCloseSeconds
            }
        }
        if trial.outputStopped {
            emit(NativeEvent(kind: "audioOutput", text: "Unity の出力を始める", listening: true))
        }
        postponeRecovery(until: max(now, engineHoldUntil))
        if finished {
            logInputState("操作 \(trial.step.number) のあと", session)
        }
    }

    // 0 のときの値と比べるため、音があるときにも、アプリを開くたびに 1 回出す。
    private func logSoundState() {
        guard !soundStateLogged, trial == nil, inputRunning, UIApplication.shared.applicationState == .active else { return }
        lock.lock()
        let sounds = soundInputSeconds >= Self.inputUnitStableSeconds && !voiceProcessingActive
        let voiceActive = self.voiceActive
        lock.unlock()
        let session = AVAudioSession.sharedInstance()
        // 1 回しか出さないので、ELF-MN1 の状態を読めるようになるまで待つ。
        guard sounds, !voiceActive, Self.usbAudioAvailable(session) else { return }
        soundStateLogged = true
        // SRD の接続は入力を開いたあとに済むので、開いた時点ではなく、ここで覚える。
        Self.rememberElfInput(session)
        logInputState("音があるとき", session)
        // 0 のときの行と比べるため、起動ごとに 1 回だけ読む。
        if !soundFrameworkLogged {
            soundFrameworkLogged = true
            logAudioFramework("音があるとき", changedAt: Date(timeIntervalSinceNow: inputOpenedAt - ProcessInfo.processInfo.systemUptime))
        }
    }

    private func logInputState(_ label: String, _ session: AVAudioSession) {
        let port = session.currentRoute.inputs.first
        let sources = port?.dataSources?.map(\.dataSourceName).joined(separator: ",") ?? ""
        emit("inputState", "\(label): isInputMuted=\(AVAudioApplication.shared.isInputMuted)、inputGain \(session.inputGain)（設定\(session.isInputGainSettable ? "できる" : "できない")）、inputLatency \(String(format: "%.4f", session.inputLatency)) 秒、ioBufferDuration \(String(format: "%.4f", session.ioBufferDuration)) 秒、入力のチャンネル \(session.inputNumberOfChannels)/\(session.maximumInputNumberOfChannels)、入力の種類 [\(sources)]: \(Self.describe(session))")
        lock.lock()
        let voiceActive = self.voiceActive
        lock.unlock()
        // ELF-MN1 への命令は画面を止めうるので、対話の間は送らない。
        let device = voiceActive ? "対話中なので ELF-MN1 の状態は読まない" : SrdElfDevice.describe()
        emit("inputState", "\(label): \(device)、\(SrdElfDevice.describeConnection(session))")
    }

    private func logAudioFramework(_ label: String, changedAt: Date) {
        let to = changedAt.addingTimeInterval(3)
        // 統合ログに書き込まれるのを待ってから読む。
        DispatchQueue.main.asyncAfter(deadline: .now() + max(0, to.timeIntervalSinceNow) + 1) { [weak self] in
            SrdAudioLog.read(from: changedAt.addingTimeInterval(-3), to: to) { lines in
                for line in lines { self?.emit("audioLog", "\(label): \(line)") }
            }
        }
    }

    // アプリを開いて最初に入力を開く方法を決める。メインスレッドで呼ぶ。
    private func chooseOpenMode() {
        var progress = ZeroProgress.load()
        if !progress.zero || !provenStepTried {
            // ELF-MN1 への接続を待たせる開き方は、音が戻った実績のある操作が効かなかったときだけ使う。
            nextOpenMode = .normal
        } else if progress.opened >= Self.openModes.count, progress.roundFinished, !progress.exited {
            progress.exited = true
            nextOpenMode = .exit
        } else {
            nextOpenMode = Self.openModes[progress.opened % Self.openModes.count]
            progress.opened += 1
        }
        progress.save()
        zeroStateSaved = progress.zero
        holdsDisplay = nextOpenMode?.holdsDisplay ?? false
        displayHeldAt = nil
        // 視線認識を止める命令を、ここでは送らない。SRD プラグインの切断が送るうえに、応答を待つ間、切断の開始が遅れるため。
    }

    private func beginFirstOpen(_ trigger: String) {
        // 起動の直後にも didBecomeActive が来ることがある。まだ開いていなければ、開き方を切り替えない。
        guard firstOpen == nil || firstOpenDone else { return }
        zeroFrameworkLoggedAt = nil
        resetProvenStep()
        firstOpen = (nextOpenMode ?? .normal, "\(trigger)、前回離れたとき \(UserDefaults.standard.string(forKey: Self.lastExitKey) ?? "不明")")
        nextOpenMode = nil
        firstOpenDone = false
        routeChangedAt = ProcessInfo.processInfo.systemUptime
        clearZeroInput()
    }

    // USB の機器を短い間隔で止めて開き直すと無音になる、という報告がある（https://github.com/ilmimris/usb-audio-guard）。
    private func isQuiet(_ now: TimeInterval, for seconds: TimeInterval) -> Bool {
        UIScreen.screens.count >= 2 && now - routeChangedAt >= seconds
    }

    private func reportFirstOpen() {
        guard let firstOpen, firstOpenDone else { return }
        lock.lock()
        let zeroSeconds = zeroInputSeconds
        let soundSeconds = soundInputSeconds
        lock.unlock()
        let holds = firstOpen.mode.holdsDisplay
        let sounds = soundSeconds >= (holds ? Self.trialListenSeconds : Self.soundReturnedSeconds)
        guard sounds || zeroSeconds >= (holds ? Self.trialListenSeconds : Self.zeroInputLimitSeconds) else { return }
        finishFirstOpen(sounds ? "音あり" : "0 のサンプル", zero: !sounds)
    }

    private func finishFirstOpen(_ result: String, zero: Bool) {
        guard let firstOpen else { return }
        self.firstOpen = nil
        emit("inputCheck", "最初の入力の結果: \(result)。開き方: \(firstOpen.mode.rawValue)。\(firstOpen.previous): \(Self.describe(AVAudioSession.sharedInstance()))")
        if firstOpen.mode == .exit, zero, holdsDisplay, Self.usesElfInput(AVAudioSession.sharedInstance()) {
            exitAt = ProcessInfo.processInfo.systemUptime + Self.exitDelaySeconds
            UserDefaults.standard.set("\(Self.exitPrefix)（\(exitState())）", forKey: Self.lastExitKey)
            emit("zeroTrial", "操作を始める: \(firstOpen.mode.rawValue)。\(Int(Self.exitDelaySeconds)) 秒後に終了する。結果は、次の起動の「最初の入力の結果」に出す")
            return
        }
        if firstOpen.mode == .exit {
            // 終了しなかったので、次にアプリを開くときにやり直す。
            var progress = ZeroProgress.load()
            progress.exited = false
            progress.save()
        }
        releaseDisplay(result)
    }

    // ELF-MN1 への接続を待たせている間、250 ms ごとに呼ぶ。結果が出るか、時間が過ぎるか、対話が始まったら、接続を始めさせる。
    private func advanceDisplayHold() {
        guard holdsDisplay, UIApplication.shared.applicationState == .active else { return }
        let now = ProcessInfo.processInfo.systemUptime
        let heldAt = displayHeldAt ?? now
        if displayHeldAt == nil {
            displayHeldAt = now
            if firstOpen?.mode == .withoutWindow { hideExternalWindows() }
        }
        lock.lock()
        let voiceActive = self.voiceActive
        let zero = zeroInputSeconds > 0
        lock.unlock()
        if voiceActive {
            cancelHold("対話が始まった")
        } else if exitAt != nil, !zero {
            cancelHold("0 のサンプルが止まった")
        } else if exitAt != nil, Self.isEditingText() {
            cancelHold("文字を入力している")
        } else if let exitAt {
            // ログが Sentry に送られるのを待ってから終了する。待つ間に SRD がつながっていたら、終了しない。
            guard now >= exitAt else { return }
            guard !SrdElfDevice.isConnected else { return cancelHold("SRD がつながっている") }
            exit(0)
        } else if firstOpen == nil || now - heldAt >= Self.displayHoldMaxSeconds {
            cancelHold("結果が出ない")
        }
    }

    // キーボードの表示の通知で判断しないのは、外付けのキーボードでは来ないため。
    private static func isEditingText() -> Bool {
        func edits(_ view: UIView) -> Bool {
            view.isFirstResponder && (view is UITextField || view is UITextView) || view.subviews.contains(where: edits)
        }
        return UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.flatMap(\.windows).contains(where: edits)
    }

    private func cancelHold(_ reason: String) {
        guard holdsDisplay else { return }
        if exitAt != nil || firstOpen?.mode == .exit {
            UserDefaults.standard.set("18 番の操作を途中でやめた", forKey: Self.lastExitKey)
            var progress = ZeroProgress.load()
            progress.exited = false
            progress.save()
        }
        if firstOpen != nil {
            finishFirstOpen("不明（\(reason)）", zero: false)
        }
        releaseDisplay(reason)
    }

    private func releaseDisplay(_ reason: String) {
        exitAt = nil
        for window in hiddenWindows { window.isHidden = false }
        hiddenWindows = []
        displayHeldAt = nil
        guard holdsDisplay else { return }
        holdsDisplay = false
        emit("display", "ELF-MN1 への接続を始めてよい（\(reason)）")
    }

    private func hideExternalWindows() {
        let windows = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }.filter { $0.screen != UIScreen.main }.flatMap(\.windows).filter { !$0.isHidden }
        hiddenWindows = windows
        for window in hiddenWindows { window.isHidden = true }
        emit("session", "隠した外部画面のウィンドウ: \(hiddenWindows.count) 個")
        // 250 ms ごとの確認が止まっても、ウィンドウは必ず戻す。
        DispatchQueue.main.asyncAfter(deadline: .now() + Self.displayHoldMaxSeconds + 3) {
            for window in windows { window.isHidden = false }
        }
    }

    // アプリを離れる時点の入力の状態。次に開いたときの結果と比べる。
    private func exitState() -> String {
        guard inputRunning else { return "入力は閉じている" }
        lock.lock()
        defer { lock.unlock() }
        guard ProcessInfo.processInfo.systemUptime - lastInputAt < 1 else { return "入力は動作中、音声は来ない" }
        return "入力は動作中、\(zeroInputSeconds > 0 ? "0 のサンプル" : "音あり")"
    }

    // recoverInput が始めた、アプリの音声をすべて止める処理を進める。メインスレッドで呼ぶ。
    private func advanceAudioIdle() {
        guard audioIdle, UIApplication.shared.applicationState == .active else { return }
        let session = AVAudioSession.sharedInstance()
        let now = ProcessInfo.processInfo.systemUptime
        if let at = sessionDeactivateAt, now >= at {
            sessionDeactivateAt = nil
            deactivateSession(session)
        }
        // 出力を先に始める。入力を開いたあとに出力の経路が変わると、iOS が入力を止めうるため。
        // 有効にできなくても、出力は始める。待ち続けると、返答の声も鳴らないままになる。セッションは restartEngineIfStopped が、
        // 出力は SpeechAnalyzerListener が、始まるまでリトライする。
        guard now >= engineHoldUntil else { return }
        if interruption != .none || !activateSession(session, "音声を止めたあと"), now < engineHoldUntil + Self.activationWaitSeconds { return }
        endAudioIdle()
        engineHoldUntil = now + Self.audioOutputSettleSeconds
    }

    private func deactivateSession(_ session: AVAudioSession) {
        let wasRunning = inputRunning
        sessionActive = false
        var result = "セッションを無効にした"
        do {
            try session.setActive(false)
        } catch {
            // isBusy でも、動いていた音声は止まり、セッションは無効になる（Apple の文書の setActive(_:options:)）。
            result = "セッションを無効にした（\(error)）"
        }
        emit("session", "\(result)（入力 \(wasRunning ? "running" : "stopped") → \(inputRunning ? "running" : "stopped")）: \(Self.describe(session))")
    }

    private func endAudioIdle() {
        guard audioIdle else { return }
        audioIdle = false
        sessionDeactivateAt = nil
        emit(NativeEvent(kind: "audioOutput", text: "Unity の出力を始める", listening: true))
    }

    // エンジンが止まっているときに、カテゴリが playAndRecord でなければ、applyCategory で設定し直す。ビルド 460 では、
    // 前面に戻った時点でカテゴリが Ambient（入力なし）になっていて、engine.start() が 2003329396 で失敗した。変えたのは
    // このアプリのコードではなく、Unity か iOS かは分かっていない（Item 58）。activateSession は categoryApplied が
    // true なら setCategory を呼ばないので、カテゴリが戻らないと聞き取りが止まったままになる。
    // エンジンが動いている間は呼ばない（聞き取りの途中で setCategory を呼ばない）。mode は比べない。voice processing を
    // 有効にすると mode が VoiceChat になり、比べると voice processing と取り合いになる。回数や時間で打ち切らない。
    // メインスレッドで呼ぶ。
    private func repairCategoryIfChanged(_ session: AVAudioSession, _ reason: String) {
        guard session.category != .playAndRecord, trial?.step.category == nil else { return }
        let before = "\(session.category.rawValue) \(session.mode.rawValue)"
        let state = UIApplication.shared.applicationState.rawValue
        let started = ProcessInfo.processInfo.systemUptime
        let result: String
        do {
            try applyCategory(session)
            result = "設定し直した"
        } catch {
            result = "設定し直せなかった: \(error)"
        }
        let milliseconds = (ProcessInfo.processInfo.systemUptime - started) * 1000
        let key = "\(before) \(result)"
        guard key != lastCategoryRepair else { return }
        lastCategoryRepair = key
        emit("session", "カテゴリを\(result)（\(reason)）: 設定前 \(before)、applicationState \(state)、setCategory \(String(format: "%.1f", milliseconds)) ms、設定後 \(Self.describe(session))")
    }

    // 音声のセッションを有効にする。成功したら true。失敗の行は理由が変わったときだけ、有効にし直せたときは 1 行出す。
    // 前面に戻ったあとに呼び直せば成功することは、Apple の文書に書いていない（未確定）。文書が書くのは失敗の条件で、
    // setActive(_:options:) は優先度の高いセッション（通話など）があり、どちらも mix しないとき、ErrorCode の
    // cannotStartPlaying は「in the background and using a category that doesn't allow background audio」のとき。
    // このため、あきらめずに、前面にいる間は呼び直す。setCategory が失敗していれば、その前に設定し直す。メインスレッドで呼ぶ。
    private func activateSession(_ session: AVAudioSession, _ reason: String) -> Bool {
        do {
            if !categoryApplied {
                try applyCategory(session)
                categoryApplied = true
            }
            try session.setActive(true, options: .notifyOthersOnDeactivation)
            // セッションが無効な間に ELF-MN1 を外すと、経路の変更の通知では keptCategory を消せない。
            if keptCategory != nil, !Self.usbAudioAvailable(session) {
                keptCategory = nil
                categoryApplied = false
                try applyCategory(session)
                categoryApplied = true
            }
        } catch {
            sessionActive = false
            let problem = "\(error)"
            if problem != lastSessionProblem {
                lastSessionProblem = problem
                emit("error", "音声のセッションを有効にできなかった（\(reason)）: \(problem)")
            }
            return false
        }
        if lastSessionProblem != nil {
            emit("session", "音声のセッションを有効にし直せた（\(reason)）: \(Self.describe(session))")
        }
        lastSessionProblem = nil
        sessionActive = true
        return true
    }

    // いまの経路の分類。builtIn は入力が内蔵マイクだけで出力が内蔵スピーカーだけ（voice processing を試す）、elf は ELF-MN1 を
    // つないだ経路（入力が USBAudio だけで出力が HDMIOutput だけ。試さない）。
    enum VoiceRoute { case builtIn, elf }

    // USBAudio が入力に使える（つながっている）か。availableInputs は、経路の入力でなくても、使える入力を含む。
    private static func usbAudioAvailable(_ session: AVAudioSession) -> Bool {
        session.availableInputs?.contains { $0.portType == .usbAudio } ?? false
    }

    // VoiceRoute.elf で判断しないのは、ELF-MN1 のマイクと内蔵スピーカーの経路でも、0 のサンプルが来たため。外部の画面と、前に覚えた
    // 入力の uid でも判断するのは、connectionID を読めないことがあるため。
    private static func usesElfInput(_ session: AVAudioSession) -> Bool {
        rememberElfInput(session)
        guard let input = session.currentRoute.inputs.first(where: { $0.portType == .usbAudio }) else { return false }
        return SrdElfDevice.connectionID != nil || UIScreen.screens.count >= 2 || input.uid == UserDefaults.standard.string(forKey: elfInputKey)
    }

    // ELF-MN1 のマイクが使えるか。画面がつながっているかを調べる前に使うので、usesElfInput と違い、外部の画面では判断しない。
    private static func elfInputAvailable(_ session: AVAudioSession) -> Bool {
        guard let input = session.availableInputs?.first(where: { $0.portType == .usbAudio }) else { return false }
        return SrdElfDevice.connectionID != nil || input.uid == UserDefaults.standard.string(forKey: elfInputKey)
    }

    private static let elfInputKey = "SrdSpeech.elfInputUID"

    // 外部の画面だけでは覚えない。ELF-MN1 ではない画面と USB のマイクを、ELF-MN1 として覚えるため。uid はログに出さない。
    private static func rememberElfInput(_ session: AVAudioSession) {
        let inputs = session.availableInputs?.filter { $0.portType == .usbAudio } ?? []
        guard inputs.count == 1, SrdElfDevice.connectionID != nil || SrdElfDevice.isConnected else { return }
        UserDefaults.standard.set(inputs[0].uid, forKey: elfInputKey)
    }

    // いまの経路。settled は入力も出力も 1 つ以上あること。kind は試す経路のどれに当たるか（どれでもなければ nil）。
    private static func voiceRoute(_ session: AVAudioSession) -> (settled: Bool, kind: VoiceRoute?, text: String) {
        let inputs = session.currentRoute.inputs.map(\.portType)
        let outputs = session.currentRoute.outputs.map(\.portType)
        let settled = !inputs.isEmpty && !outputs.isEmpty
        var kind: VoiceRoute?
        if settled, inputs.allSatisfy({ $0 == .builtInMic }), outputs.allSatisfy({ $0 == .builtInSpeaker }) {
            kind = .builtIn
        } else if settled, inputs.allSatisfy({ $0 == .usbAudio }), outputs.allSatisfy({ $0 == .HDMI }) {
            kind = .elf
        }
        let text = "in=[\(inputs.map(\.rawValue).joined(separator: ","))] out=[\(outputs.map(\.rawValue).joined(separator: ","))]"
        return (settled, kind, text)
    }

    // voice processing を外し、有効にしたことで音声のセッションの mode が変わっていれば、入れる前の設定に戻す
    // （Apple の文書: Voice-Processing I/O を使うと、mode が暗黙に voiceChat になり、使える経路が絞られる）。
    // 外せなければ、エンジンを新しく作り直す。内蔵の経路で有効にしたあと ELF-MN1 をつないだときに通る道なので、
    // 外せないままマイクが始まらない、という終わり方を残さない。呼んだあとは engine.inputNode を取り直す。
    // やめた理由は voiceDropReason に入れる。
    // 経路の入力に USBAudio があるときは、setVoiceProcessingEnabled(false) で同じエンジンから外さず、エンジンを新しく生成する。
    // VoiceProcessingIO が USBAudio を 48000Hz で開いたあと、同じエンジンで外して 44100Hz で開き直した回は、ビルド 589 のログで 4 件とも
    // 1〜4 秒後に入力が 0 のサンプルだけになった。USBAudio を voice processing を通さずに開き直した回（アプリを開き直した 09:31:02 など）は
    // 戻ったので、VoiceProcessingIO のインスタンスを替えれば戻ると推測している（新しいエンジンで戻るかは、実機で確認していない）。
    // メインスレッドで呼ぶ。
    private func dropVoiceProcessing(_ session: AVAudioSession, _ reason: String, because problem: String) {
        voiceDropReason = problem
        voiceEnabledFor = nil
        let usbInput = session.currentRoute.inputs.contains { $0.portType == .usbAudio }
        do {
            if usbInput, engine.inputNode.isVoiceProcessingEnabled {
                engine.inputNode.removeTap(onBus: 0)
                engine.stop()
                engine = AVAudioEngine()
                observeConfigurationChange(session)
                emit(NativeEvent(kind: "engine", text: "USBAudio に voice processing が掛かったので、外さずにエンジンを新しく生成した（\(Self.voiceRoute(session).text)、\(problem)、\(reason)）", engineRunning: false))
            } else {
                try engine.inputNode.setVoiceProcessingEnabled(false)
            }
        } catch {
            engine.inputNode.removeTap(onBus: 0)
            engine.stop()
            engine = AVAudioEngine()
            observeConfigurationChange(session)
            emit(NativeEvent(kind: "engine", text: "voice processing を外せなかったので、エンジンを作り直した: \(error)（\(voiceDropReason ?? "")、\(reason)）", engineRunning: false))
        }
        if session.mode != .spokenAudio {
            do {
                try applyCategory(session)
                emit("session", "voice processing を外して設定を戻した: \(Self.describe(session))")
            } catch {
                emit("session", "voice processing を外したが設定を戻せなかった: \(error) \(Self.describe(session))")
            }
        }
    }

    // エンジンを作り直したら、新しいエンジンに登録し直す。メインスレッドで呼ぶ。
    private func observeConfigurationChange(_ session: AVAudioSession) {
        let center = NotificationCenter.default
        if let configurationObserver {
            center.removeObserver(configurationObserver)
        }
        configurationObserver = center.addObserver(forName: .AVAudioEngineConfigurationChange, object: engine, queue: .main) { [weak self] _ in
            guard let self else { return }
            emit("session", "音声の構成が変わった（エンジン \(inputRunning ? "running" : "stopped")）: \(Self.describe(session))")
            MainActor.assumeIsolated {
                self.restartEngineIfStopped("audio configuration changed")
            }
        }
    }

    // 音声のセッションはここだけで決める。playAndRecord の既定の出力は受話口なので、返答の声（Unity が鳴らす）が
    // 内蔵スピーカーから出るよう defaultToSpeaker を付ける。Unity の Player Settings の側も同じ向きにそろえてある
    // （ProjectConfig の Prepare IOS For Recording と Force IOS Speakers When Recording）。
    // 0 のサンプルが続いたときの操作で音が戻ったら、その設定を使う。
    private func applyCategory(_ session: AVAudioSession) throws {
        let (category, mode, options) = keptCategory ?? (.playAndRecord, .spokenAudio, [.defaultToSpeaker])
        try session.setCategory(category, mode: mode, options: options)
    }

    // 機器の形式を読み、それでマイクのタップを付ける。入力の経路がまだなければ、付けずに false を返す。
    private func attachTap(_ node: AVAudioInputNode, _ session: AVAudioSession, _ reason: String) -> Bool {
        let hardware = node.inputFormat(forBus: 0)
        guard session.isInputAvailable, hardware.sampleRate > 0, hardware.channelCount > 0 else {
            reportRestartProblem("入力の経路を待っている: \(SpeechPipeline.describe(hardware)) voiceProcessing=\(node.isVoiceProcessingEnabled) \(Self.describe(session))", reason)
            return false
        }
        emitClock(observer.restart(method: "AVAudioEngine", sampleRate: hardware.sampleRate))
        node.installTap(onBus: 0, bufferSize: 4096, format: hardware) { [weak self] buffer, time in
            let valid = time.isSampleTimeValid && time.isHostTimeValid
            self?.feed(buffer, valid ? InputTime(sampleTime: Double(time.sampleTime), hostSeconds: AVAudioTime.seconds(forHostTime: time.hostTime)) : nil)
        }
        lock.lock()
        let analyzerFormat = pipeline?.format
        lock.unlock()
        if let analyzerFormat {
            emit("format", "マイク \(SpeechPipeline.describe(hardware)) → 解析器 \(SpeechPipeline.describe(analyzerFormat))（\(reason)）")
        }
        return true
    }

    private func reportRestartProblem(_ problem: String, _ reason: String) {
        guard problem != lastRestartProblem else { return }
        lastRestartProblem = problem
        emit(NativeEvent(kind: "engine", text: "\(problem)（\(reason)）", engineRunning: false))
    }

    // retained は、無音の間は trimRetained が vadMaxSpeechSeconds までに抑える。発話の途中は抑えないので、iOS がメモリ不足を
    // 知らせたとき（UIApplication.didReceiveMemoryWarningNotification）に、vadMaxSpeechSeconds より古い分を破棄する。全部を破棄しないのは、
    // 20 秒分は約 0.64 MB で、破棄してもメモリはほとんど減らず、次の区切りで渡し直す発話の冒頭だけが欠けるためである。通知は、毎フレーム
    // 続くことがある（ビルド 825 で、約 2 分に 1,740 件）。retained は、マイクのスレッド（feed）と区切りの Task（finishTurn、startPipeline）
    // からも触るが、どれも lock の中だけで触るので、ここでも lock を取る。pending（解析器が無い間にためた音声）は破棄しない。
    @MainActor private func handleMemoryWarning() {
        lock.lock()
        let before = retainedSeconds
        let frame = timeline.frame(timeline.position - Double(Self.vadMaxSpeechSeconds))
        retained.removeFirst(retained.prefix(while: { $0.startFrame + Int64($0.buffer.frameLength) <= frame }).count)
        let dropped = before - retainedSeconds
        lock.unlock()
        memoryWarnings += 1
        memoryWarningDroppedSeconds += dropped
        guard !memoryWarningReporting else { return }
        memoryWarningReporting = true
        reportMemoryWarnings()
        // 1 件目はすぐにログに出し、続く通知は memoryWarningReportSeconds ごとに件数をまとめて 1 行にする。
        Task { @MainActor [weak self] in
            while true {
                try? await Task.sleep(for: .seconds(Self.memoryWarningReportSeconds))
                guard let self else { return }
                guard memoryWarnings > 0 else {
                    memoryWarningReporting = false
                    return
                }
                reportMemoryWarnings()
            }
        }
    }

    @MainActor private func reportMemoryWarnings() {
        emit("app", "メモリ不足の通知 \(memoryWarnings) 件。\(Self.deviceState())。保持していた音声のうち、\(Self.seconds(Double(Self.vadMaxSpeechSeconds))) 秒より古い \(Self.seconds(memoryWarningDroppedSeconds)) 秒を破棄した")
        memoryWarnings = 0
        memoryWarningDroppedSeconds = 0
    }

    // 通知はログに出し、付け直しの規則（restartEngineIfStopped）を次の確認を待たずに呼ぶだけにする。
    private func observe(_ session: AVAudioSession) {
        let center = NotificationCenter.default
        observeConfigurationChange(session)
        center.addObserver(forName: UIApplication.didBecomeActiveNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            emit("app", "前面に戻った（エンジン \(inputRunning ? "running" : "stopped")）: \(Self.describe(session))")
            MainActor.assumeIsolated {
                // ended が通知されなかった割り込みも、フォアグラウンドに戻ったら終わったとみなして有効にし直す。Apple の文書
                // 「Handling audio interruptions」は、legacy の通知について「the system can't deliver an end event」場合が
                // あると書いている。
                self.activeAt = ProcessInfo.processInfo.systemUptime
                self.abortTrial("アプリがフォアグラウンドに戻った")
                self.interruption = .none
                self.lastCategoryRepair = nil
                // バックグラウンドにいる間も入力は閉じているので、さらに待たない。
                self.engineHoldUntil = 0
                self.zeroDisplayWaitUntil = nil
                self.zeroReopened = false
                self.soundStateLogged = false
                if self.lastZeroAction != nil {
                    self.lastZeroAction = "フォアグラウンドへの復帰"
                }
                self.sessionDeactivateAt = nil
                // 止まった RemoteIO は、ここで破棄する。iPadOS がバックグラウンドで止めた分を、開始の失敗に数えないため。
                if self.inputUnit?.isRunning == false {
                    self.stopInputUnit()
                }
                // RemoteIO から試し直すのは、起動してから 1 度は音声が来ていて、いま AVAudioEngine が動いていないときだけ。毎回試すと、
                // RemoteIO が動かない端末で、フォアグラウンドに戻るたびに約 2 秒聞き取れない。
                if self.preferredEngineSoundAt != nil {
                    self.preferredEngineSoundAt = ProcessInfo.processInfo.systemUptime
                    self.emit("inputCheck", "RemoteIO は 0 のサンプルだけだったので、AVAudioEngine のまま開く")
                } else if self.inputUnitDelivered, !self.engine.isRunning {
                    self.resetInputUnitProblems()
                }
                // 有効にできなければ、restartEngineIfStopped がリトライする。
                _ = self.activateSession(session, "became active")
                self.endAudioIdle()
                if !self.inputRunning {
                    self.beginFirstOpen("フォアグラウンドへの復帰")
                }
                self.restartEngineIfStopped("became active")
            }
        }
        for name in [UIScreen.didConnectNotification, UIScreen.didDisconnectNotification] {
            center.addObserver(forName: name, object: nil, queue: .main) { [weak self] _ in
                self?.routeChangedAt = ProcessInfo.processInfo.systemUptime
                self?.connectionChangedAt = ProcessInfo.processInfo.systemUptime
                self?.routeChangeCount += 1
            }
        }
        center.addObserver(forName: UIApplication.willResignActiveNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            let exit = exitState()
            UserDefaults.standard.set(exit, forKey: Self.lastExitKey)
            emit("app", "前面から外れる（エンジン \(inputRunning ? "running" : "stopped")、\(exit)）: \(Self.describe(session))")
        }
        // Apple の文書: メディアサービスが再起動したら、音声のオブジェクトを作り直し、カテゴリを設定し直す。WebRTC（RTCAudioSession.mm）と
        // 同じく、利用者の操作を待たずに再開する。このアプリは、操作なしに聞き取りを続けるため。
        center.addObserver(forName: AVAudioSession.mediaServicesWereResetNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            MainActor.assumeIsolated {
                self.abortTrial("メディアサービスが再起動した")
                self.sessionActive = false
                self.recoverInput(session, "メディアサービスが再起動した")
            }
        }
        center.addObserver(forName: UIApplication.didEnterBackgroundNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            abortTrial("アプリがバックグラウンドに回った")
            cancelHold("アプリがバックグラウンドに回った")
            chooseOpenMode()
            // RemoteIO をここで止めない。0 が続く時期に音が入った回は、入力を動かしたまま iPadOS に止められたあとだった（Item 92）。
            // Item 58: 前面に戻ったときの Ambient が、どの時点で起きたかを読むため、セッションの状態も出す。
            emit("app", "バックグラウンドに回った: \(Self.describe(session))")
        }
        center.addObserver(forName: UIApplication.didReceiveMemoryWarningNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            MainActor.assumeIsolated { self.handleMemoryWarning() }
        }
        center.addObserver(forName: AVAudioSession.interruptionNotification, object: session, queue: .main) { [weak self] note in
            guard let self else { return }
            let info = note.userInfo
            let type = (info?[AVAudioSessionInterruptionTypeKey] as? UInt).flatMap(AVAudioSession.InterruptionType.init)
            let options = AVAudioSession.InterruptionOptions(rawValue: (info?[AVAudioSessionInterruptionOptionKey] as? UInt) ?? 0)
            let wasSuspended = (info?[AVAudioSessionInterruptionWasSuspendedKey] as? Bool) ?? false
            MainActor.assumeIsolated {
                switch type {
                case .began where self.trial?.step.probe == .capture:
                    // AVCaptureSession が別のセッションで録音するために起きる。録音を終えたら、finishTrial が有効にし直す。
                    self.sessionActive = false
                    self.emit("session", "14 番の操作の間に、割り込みが始まった")
                case .began:
                    self.abortTrial("割り込みが始まった")
                    // 文書（interruptionNotification）: began のとき「the system interrupted your app's audio session and
                    // it's no longer active」。
                    self.sessionActive = false
                    self.stopInputUnit()
                    if wasSuspended {
                        // プロセスの一時停止でセッションが外された知らせで、再開したあとに遅れて来る（文書の
                        // AVAudioSessionInterruptionWasSuspendedKey）。ほかのセッションの割り込みは続いていないので、前面に
                        // いれば有効にし直す。遅れて来るので、前面に戻った（didBecomeActive）あとに来ることがあり、割り込みの
                        // 最中として扱うと、次に前面に戻るまで聞き取りが止まる。この扱いは文書に書いていない（未確定）。
                        self.emit("session", "割り込みが始まった（一時停止で外された知らせ）")
                        self.restartEngineIfStopped("interruption began (was suspended)")
                    } else {
                        self.interruption = .ongoing
                        self.emit("session", "割り込みが始まった。終わるまで有効にし直さない")
                    }
                case .ended:
                    // shouldResume の有無にかかわらず、有効にし直す。このアプリは、利用者の操作なしに聞き取りを続ける。
                    // Apple の文書（https://developer.apple.com/documentation/avfaudio/avaudiosession/interruptionoptions/shouldresume）:
                    // 「Apps that don't require user input to begin audio playback (such as games) can ignore this flag and
                    // resume playback when an interruption ends.」。失敗したら、フォアグラウンドにいる間、250ms ごとの
                    // restartEngineIfStopped がリトライする。
                    self.interruption = .none
                    self.emit("session", "割り込みが終わった（shouldResume \(options.contains(.shouldResume) ? "あり" : "なし")）。有効にし直す")
                    self.restartEngineIfStopped("interruption ended")
                default:
                    self.emit("session", "割り込みの通知（種類が読めない）")
                }
            }
        }
        // AVAudioEngineConfigurationChange は、入出力の機器のチャンネル数かサンプルレートが変わったときにしか来ない
        // （Apple のドキュメント）。ELF-MN1 をつないだ iPad では、routeConfigurationChange（理由 8）の経路の変更で
        // サンプルレートが変わらないままエンジンが止まった（ビルド 336）。
        center.addObserver(forName: AVAudioSession.routeChangeNotification, object: session, queue: .main) { [weak self] note in
            guard let self else { return }
            routeChangedAt = ProcessInfo.processInfo.systemUptime
            connectionChangedAt = routeChangedAt
            routeChangeCount += 1
            let reason = (note.userInfo?[AVAudioSessionRouteChangeReasonKey] as? UInt) ?? 0
            let previous = (note.userInfo?[AVAudioSessionRouteChangePreviousRouteKey] as? AVAudioSessionRouteDescription).map { Self.describe($0) } ?? "不明"
            emit("session", "経路が変わった（理由 \(reason)、エンジン \(inputRunning ? "running" : "stopped")）: \(Self.describe(session))、前の経路 \(previous)")
            // 内蔵の経路で voice processing をもう一度試すのは、機器の抜き差し（newDeviceAvailable と oldDeviceUnavailable）の
            // ときだけ。voice processing を外すことや設定を戻すこと自体が経路の変更の通知（categoryChange など）を起こしうるので、
            // どの理由でも戻すと、外す → 通知 → 試す → 3 秒待つ、を繰り返す。
            let change = AVAudioSession.RouteChangeReason(rawValue: reason)
            if inputRunning, Self.usbAudioAvailable(session) {
                routeChangesWhileRunning += 1
                beginInputCheck("経路の変更（理由 \(reason)）を、入力を止めずに越えたあと")
            }
            if change == .newDeviceAvailable || change == .oldDeviceUnavailable {
                voiceDropReason = nil
                voiceWaitStartedAt = nil
            }
            // ELF-MN1 のマイクは、USB を挿し直したあとに音が戻った（読んだ 5 回）ので、1 回目の方法からやり直す。通知の理由で
            // 判断しないのは、セッションの無効と有効の切り替えでも、機器の着脱の通知が来うるため。
            // 操作を試している間は除く。回数を戻すと、同じ操作を繰り返す。挿し直したかは、操作の結果の行に出す。
            if sessionActive, !audioIdle, trial == nil, !Self.usbAudioAvailable(session) {
                // 回復の途中では戻さない。挿し直しではなく、iOS が止めるたびに USBAudio が一時的に消える場合に、断念する回数に達しない。
                // 0 のサンプルが来ていたときは戻す。入力は開いていたので、止まることの繰り返しではない。
                let resetsUnit = inputRecoveries == 0 || zeroInputOngoing
                noteReplug()
                zeroDisplayWaitUntil = nil
                zeroInputOngoing = false
                if lastZeroAction != nil {
                    lastZeroAction = "USB の挿しなおし"
                }
                engineHoldUntil = 0
                if resetsUnit {
                    resetInputUnitProblems()
                }
                if keptCategory != nil {
                    // 内蔵マイクを、ELF-MN1 のために選んだ設定で開かない。
                    keptCategory = nil
                    closeInput(session)
                    categoryApplied = false
                    sessionActive = false
                }
            }
            // 有効にした経路から変わっても、エンジンが動き続けることがある（止まるかは機器と形式による）。付け直しは
            // 止まっているエンジンにしか働かないので、止めて、外す道を通す。
            let route = Self.voiceRoute(session)
            if route.settled, engine.isRunning, engine.inputNode.isVoiceProcessingEnabled, route.kind != voiceEnabledFor {
                engine.stop()
            }
            MainActor.assumeIsolated {
                self.restartEngineIfStopped("route changed (reason \(reason))")
            }
        }
    }

    // 解析のセッションを作って始める（1 つの試行）。失敗したら pipelineRetrySeconds おきにリトライし、始められるまで戻らない。
    // 始めたら、区切りのあいだに溜めた音声を、溜めた順に先に渡してから、新しい音声を渡すようにする。
    // round は、呼び出し元が lock の中で読んだ startRound。ほかの試行が先に成功して startRound が進んだら、この試行は使わずに
    // 戻る。worker は、この回の何番目の試行か（ログだけに使う）。first は、呼び出し元が lock の中で startingPipeline に入れた
    // 解析器（通常の区切りの finishTurn だけが渡す。区切りのたびに lock を取る回数を増やさないため）。
    private func startPipeline(announce: Bool, round: Int, worker: Int, first: SpeechPipeline? = nil) async {
        var attempt = 0
        let started = ProcessInfo.processInfo.systemUptime
        var given = first
        while true {
            attempt += 1
            let pipeline: SpeechPipeline
            if let given {
                pipeline = given
            } else {
                pipeline = makePipeline()
                lock.lock()
                guard round == startRound else {
                    let late = leaveLateWorker()
                    lock.unlock()
                    emit("pipeline", "\(worker) つ目の試行は、リトライの前に、ほかの試行が先に使われたので終える（startRound \(round)）。\(late)")
                    return
                }
                _ = beginStartWait(pipeline: pipeline, what: "")
                lock.unlock()
            }
            given = nil
            let attemptStarted = ProcessInfo.processInfo.systemUptime
            do {
                try await pipeline.start(localeIdentifier: localeIdentifier, announce: announce && attempt == 1)
                guard let format = pipeline.format else {
                    throw PipelineError("SpeechAnalyzer の形式が決まらなかった")
                }
                lock.lock()
                guard round == startRound else {
                    let late = leaveLateWorker()
                    lock.unlock()
                    pipeline.abandon("ほかの試行が先に使われた startRound \(round)")
                    emit("pipeline", "\(worker) つ目の試行の準備が、\(Self.seconds(ProcessInfo.processInfo.systemUptime - attemptStarted)) 秒で戻ったが、ほかの試行が先に使われたので使わない（startRound \(round)）。\(late)")
                    return
                }
                // 結果の列が、始めた直後に終わっていれば、入れずにリトライする。lock の中で見るのは、見たあと入れる前に
                // 終わると、replacePipeline は pipeline が違うので何もせず、終わった解析器が残るため。
                if pipeline.hasEnded {
                    lock.unlock()
                    throw PipelineError("始めた直後に SpeechTranscriber の結果が終わった")
                }
                let formatBefore = timeline.format
                do {
                    try timeline.use(format, pending: &pending)
                } catch {
                    lock.unlock()
                    throw error
                }
                let queued = pending
                pending = []
                for item in queued {
                    pipeline.feed(item.buffer, startFrame: item.startFrame)
                }
                pipelineFedEnd = queued.last.map { $0.startFrame + Int64($0.buffer.frameLength) }
                let headSeconds = timeline.seconds(queued.prefix(headCount).reduce(0) { $0 + Int64($1.buffer.frameLength) })
                let queuedSeconds = timeline.seconds(queued.dropFirst(headCount).reduce(0) { $0 + Int64($1.buffer.frameLength) })
                // 形式が変わったら、retained に残る前の形式の音声は、新しい解析器にも次の解析器にも渡せない。変換済みの queued
                // だけを持つ。
                if let formatBefore, formatBefore != timeline.format {
                    retained = queued
                } else {
                    retained += queued.dropFirst(headCount)
                }
                headCount = 0
                let retainedNow = retainedSeconds
                self.pipeline = pipeline
                switching = false
                restarting = false
                // この回を終える。並べていたほかの試行は、戻ったときに startRound が違うので、使わずに終える。
                let others = startWorkers - 1
                startRound += 1
                lateWorkers += others
                startWorkers = 0
                startWaitSince = nil
                startingPipeline = nil
                lock.unlock()
                let waited = ProcessInfo.processInfo.systemUptime - started
                let workerNote = worker > 1 || others > 0 ? "\(worker) つ目の試行を使った。並べていたほかの試行 \(others) 個は、戻ったら終える。" : ""
                emit("pipeline", "解析器が音声を受けられるようになった（\(attempt) 回目、\(Self.seconds(waited)) 秒。\(workerNote)前の解析器から渡し直した音声 \(Self.seconds(headSeconds)) 秒と、その間にためた音声 \(Self.seconds(queuedSeconds)) 秒を先に渡した。保持している音声 \(Self.seconds(retainedNow)) 秒）")
                return
            } catch {
                lock.lock()
                guard round == startRound else {
                    let late = leaveLateWorker()
                    lock.unlock()
                    pipeline.abandon("ほかの試行が先に使われた startRound \(round)")
                    emit("error", "\(error)")
                    emit("pipeline", "\(worker) つ目の試行の準備が、\(Self.seconds(ProcessInfo.processInfo.systemUptime - attemptStarted)) 秒で失敗した。ほかの試行が先に使われたので、リトライしない（startRound \(round)）。\(late)")
                    return
                }
                _ = beginStartWait(pipeline: nil, what: "解析を始められなかった解析器の cancelAndFinishNow() が戻っていない")
                lock.unlock()
                await pipeline.stop()
                // ためた音声は破棄せず、リトライのあいだも持ち、作れた解析器に先に渡す。
                lock.lock()
                guard round == startRound else {
                    let late = leaveLateWorker()
                    lock.unlock()
                    emit("pipeline", "\(worker) つ目の試行の stop（解析を始められなかった解析器）が戻ったが、ほかの試行が先に使われたので、リトライしない（startRound \(round)）。\(late)")
                    return
                }
                // リトライの前に pipelineRetrySeconds を待つ間は、監視しない。
                startWaitSince = nil
                let queuedSeconds = timeline.seconds(pending.reduce(0) { $0 + Int64($1.buffer.frameLength) })
                lock.unlock()
                emit("error", "\(error)")
                emit("pipeline", "解析を始められなかった（\(worker) つ目の試行の \(attempt) 回目）。\(Int(Self.pipelineRetrySeconds)) 秒後にリトライする。ためている音声 \(Self.seconds(queuedSeconds)) 秒")
                try? await Task.sleep(for: .seconds(Self.pipelineRetrySeconds))
            }
        }
    }

    // lock の中で呼ぶ。前の回の試行が戻って終えるときに、数を減らし、ログの文を返す。
    private func leaveLateWorker() -> String {
        lateWorkers -= 1
        return "前の回の試行で、まだ戻っていないもの \(lateWorkers) 個"
    }

    private func makePipeline() -> SpeechPipeline {
        let pipeline = SpeechPipeline { [weak self] kind, text in self?.emit(kind, text) }
        pipeline.onDisplay = { [weak self, weak pipeline] in self?.receiveDisplay($0, from: pipeline) }
        pipeline.onBody = { [weak self, weak pipeline] in self?.receiveBody($0, from: pipeline) }
        pipeline.onEnded = { [weak self, weak pipeline] reason in
            guard let self, let pipeline else { return }
            Task { await self.replacePipeline(pipeline, reason) }
        }
        return pipeline
    }

    // lock の中で呼ぶ。解析器を作る処理（pipeline が nil でなければ、その start）か、その前の stop を待ち始めたことを、
    // 監視（superviseStart）に知らせる。いまの startRound を返す。
    private func beginStartWait(pipeline: SpeechPipeline?, what: String) -> Int {
        startWaitSince = ProcessInfo.processInfo.systemUptime
        startingPipeline = pipeline
        startWaitWhat = what
        lastStartStallLogSecond = 0
        return startRound
    }

    // lock の中で呼ぶ。解析器が無い状態が startStallSeconds 続いたら、待っている処理はそのまま待ちながら、2 つ目の試行を
    // 並べて始める。先に成功した試行を使う（startPipeline）。続いている間は 1 秒ごとに 1 行出す。lock の外で行う処理（ログと
    // Task）を返す。250ms ごとに、abandonStalledFinish がいま取っている lock の中から呼ぶ（区切りの finish を待っている間は
    // 呼ばない）。待っている処理を手放さないのは、main と同じ 1 つ目の試行を待ち続ければ、遅いだけの準備でも main と同じく
    // 再開するため。2 つ目も戻らなければ、間隔を延ばしながら 3 つ目からを並べる（startExtraSeconds）。
    private func superviseStart(now: TimeInterval) -> (() -> Void)? {
        guard pipeline == nil, var since = startWaitSince else { return nil }
        let starting = startingPipeline
        // ダウンロードの秒は、2 つ目を始めるまでの経過に含めない。含めると、ダウンロードが戻った直後の確認で、経過がすでに
        // startStallSeconds を超えていて、その後の正常な準備（prepareToAnalyze など）の途中で 2 つ目を始めるため。ダウンロードが
        // 終わったのを見たら、そこから数え直す。終わりは 250ms ごとの確認で見るので、数え直す起点は最大 0.25 秒遅れる。
        if downloadSeenPipeline !== starting {
            downloadSeenPipeline = nil
            downloadSeenSince = nil
            downloadSeconds = nil
        }
        let downloading = starting?.isDownloading == true
        if let starting, downloading {
            if downloadSeenPipeline == nil {
                downloadSeenPipeline = starting
                downloadSeenSince = now
                downloadFraction = nil
                downloadMovedAt = now
                lastStartStallLogSecond = 0
            }
            let fraction = starting.downloadFraction
            if fraction != downloadFraction {
                downloadFraction = fraction
                downloadMovedAt = now
            }
        } else if downloadSeenPipeline != nil, downloadSeconds == nil, let seenSince = downloadSeenSince {
            downloadSeconds = now - seenSince
            startWaitSince = now
            since = now
            lastStartStallLogSecond = 0
        }
        let elapsed = now - since
        let what = starting.map { "\($0.startStepName) が戻っていない" } ?? startWaitWhat
        // 次の試行を並べるまでは、1 秒ごとの行だけを出す。
        var limit = startWorkers < 2 ? Self.startStallSeconds : min(Self.startExtraSeconds * pow(2, Double(startWorkers - 2)), Self.startExtraMaxSeconds)
        if downloading {
            limit = max(limit, Self.downloadStallSeconds)
        }
        let stalled = downloading ? now - downloadMovedAt : elapsed
        if stalled < limit {
            let second = Int(downloading ? now - (downloadSeenSince ?? now) : elapsed)
            guard second > lastStartStallLogSecond else { return nil }
            lastStartStallLogSecond = second
            let fraction = starting?.downloadFraction
            let workers = startWorkers
            return { [self] in
                emit("pipeline", "解析器の準備: \(what)。\(second) 秒。並べている試行 \(workers) 個\(fraction.map { "（ダウンロード \(Int($0 * 100))%）" } ?? "")")
            }
        }
        let downloaded = downloadSeconds.map { "（その前のモデルのダウンロード \(Self.seconds($0)) 秒は含まない）" } ?? ""
        startWorkers += 1
        let worker = startWorkers
        let round = beginStartWait(pipeline: nil, what: "\(worker) つ目の試行の準備が始まっていない")
        let waited = downloading ? "モデルのダウンロードが進まなくなってから \(Self.seconds(stalled)) 秒" : "解析器の準備を待ち始めてから \(Self.seconds(elapsed)) 秒\(downloaded)"
        let note = "\(waited)たっても、\(what)ので、待ったまま \(worker) つ目の試行を始める。"
            + "startRound \(round)、前の回の試行で、まだ戻っていないもの \(lateWorkers) 個、手放したまま戻っていない区切りの finish \(abandonedOutstanding) 個、"
            + Self.deviceState()
        return { [self] in
            // Sentry は ERROR を本文でまとめるので、変わる値は次の行に分ける。
            if downloading || worker > 2 {
                emit("error", "聞き取りが始まらない: \(downloading ? "認識モデルのダウンロードが進まない" : "解析器の準備が戻らない")")
            }
            emit("pipeline", note)
            Task { await self.startPipeline(announce: false, round: round, worker: worker) }
        }
    }

    // 端末の状態（熱と、このアプリが使えるメモリ）。止まった原因を調べるために、異常な経路の行に付ける。
    private static func deviceState() -> String {
        let thermal: String
        switch ProcessInfo.processInfo.thermalState {
        case .nominal: thermal = "nominal"
        case .fair: thermal = "fair"
        case .serious: thermal = "serious"
        case .critical: thermal = "critical"
        @unknown default: thermal = "unknown"
        }
        return "thermalState \(thermal)、使えるメモリ \(os_proc_available_memory() / 1_048_576) MB"
    }

    // 区切りのほかで結果の列が終わった・失敗したセッションを破棄し、新しいセッションで続ける（文書の SpeechAnalyzer
    // 「Respond to errors」: you may wish to terminate the input sequence, or create a new analyzer to continue working
    // on the remaining input）。新しい解析器ができるまでの音声はため、できたら先に渡す。
    private func replacePipeline(_ ended: SpeechPipeline, _ reason: String) async {
        lock.lock()
        guard pipeline === ended, !restarting, !switching else {
            lock.unlock()
            return
        }
        pipeline = nil
        restarting = true
        startWorkers = 1
        let round = beginStartWait(pipeline: nil, what: "区切りのほかで終わった解析器の cancelAndFinishNow() が戻っていない")
        generation += 1
        // 区切る前だった発話の確定は、破棄せずに送る。
        let text = listening ? bodyTexts.joined().trimmingCharacters(in: .whitespacesAndNewlines) : ""
        let runs = listening ? bodyRuns() : ""
        let count = bodyTexts.count
        // 終わった解析器の音声は、新しい解析器に渡し直さない（区切る前だった発話は、確定を送って終える）。
        let droppedRetained = retainedSeconds
        retained = []
        headCount = 0
        let carriedNote = takeCarriedReport("新しい解析器が区切りのほかで終わった")
        resetUtterance(boundary: timeline.position)
        lock.unlock()
        if let carriedNote {
            emit("turnInfo", carriedNote)
        }
        emit("error", reason)
        emit("pipeline", "解析器を新しく作る。区切る前だった発話の確定 \(count) 件 \(text.count) 文字\(text.isEmpty ? "" : "を送る")。保持していた音声 \(Self.seconds(droppedRetained)) 秒を破棄した")
        if !text.isEmpty {
            emit("partial", "")
            emit(NativeEvent(kind: "turn", text: text, runs: runs))
        }
        await ended.stop()
        lock.lock()
        guard round == startRound else {
            let late = leaveLateWorker()
            lock.unlock()
            emit("pipeline", "区切りのほかで終わった解析器の stop が戻ったが、ほかの試行が先に使われたので、準備しない（startRound \(round)）。\(late)")
            return
        }
        startWaitWhat = "1 つ目の試行の準備が始まっていない"
        lock.unlock()
        await startPipeline(announce: false, round: round, worker: 1)
    }

    private func emitClock(_ lines: [String]) {
        for line in lines { emit("inputClock", line) }
    }

    private func feed(_ buffer: AVAudioPCMBuffer, _ time: InputTime?) {
        emitClock(observer.add(buffer, time))
        var bufferPeak: Float = 0
        if let samples = buffer.floatChannelData?[0] {
            for i in 0..<Int(buffer.frameLength) {
                bufferPeak = max(bufferPeak, abs(samples[i]))
            }
        }
        // trimRetained が見る VAD の状態。lock と vadLock を同時に取らないよう、先に読む。
        vadLock.lock()
        let vadSpeaking = vad != nil && self.vadSpeaking
        let vadStarts = self.vadStarts
        let vadLastEnd = self.vadLastEnd
        vadLock.unlock()
        // Item 36: AEC が適応したあとは、返答の再生中も SpeechAnalyzer に渡す。lock と同時に取らないよう、先に読む。
        let echoPassesReply = echo.passesReply
        // SrdEcho の process が返すログの行と、渡してよいかの変化。lock の外で知らせる。
        var echoNote: (line: String?, passes: Bool?, info: [String], delayMs: Double?, reference: SoundLevel?) = (nil, nil, [], nil, nil)
        // 変換と、渡すか溜めるかを lock の中でまとめて行う。区切りのあとに溜めた音声を新しい解析器に先に渡す処理
        // （startPipeline）と、順番が入れ替わらないようにするため。
        var tailNote: String?
        var interjectionNote: (user: Bool, text: String)?
        lock.lock()
        lastInputAt = ProcessInfo.processInfo.systemUptime
        let bufferSeconds = Double(buffer.frameLength) / buffer.format.sampleRate
        zeroInputSeconds = bufferPeak == 0 ? zeroInputSeconds + bufferSeconds : 0
        soundInputSeconds = bufferPeak == 0 ? 0 : soundInputSeconds + bufferSeconds
        let inputIsZero = bufferPeak == 0 && !voiceProcessingActive
        trialMeter?.add(bufferPeak, bufferSeconds)
        var finishedCheck: InputCheck?
        if var check = inputCheck {
            if bufferPeak == 0 {
                check.zeroSeconds += bufferSeconds
            } else if check.firstSoundAt == nil {
                check.firstSoundAt = check.seconds
            }
            check.seconds += bufferSeconds
            check.peak = max(check.peak, bufferPeak)
            let finished = check.seconds >= Self.inputCheckSeconds
            inputCheck = finished ? nil : check
            finishedCheck = finished ? check : nil
        }
        let replyPlaying = replyPlayingSince != nil
        if replyPlayingSince != nil {
            replyPeak = max(replyPeak, bufferPeak)
        } else if let since = tailSince, let baseline = tailBaseline {
            let elapsed = ProcessInfo.processInfo.systemUptime - since
            if bufferPeak <= baseline * Self.tailReturnRatio {
                tailNote = "文の再生が終わってから、入力の peak が雑音の値（\(Self.peakDb(baseline)) dB）に戻るまで \(Self.seconds(elapsed)) 秒（いまの peak \(Self.peakDb(bufferPeak)) dB）"
                tailSince = nil
            } else if elapsed >= Self.tailGiveUpSeconds {
                tailNote = "文の再生が終わってから \(Self.seconds(elapsed)) 秒経っても、入力の peak が雑音の値（\(Self.peakDb(baseline)) dB）に戻らない（いまの peak \(Self.peakDb(bufferPeak)) dB）"
                tailSince = nil
            }
        } else {
            idlePeaks.append(bufferPeak)
            if idlePeaks.count > Self.idlePeakCount {
                idlePeaks.removeFirst(idlePeaks.count - Self.idlePeakCount)
            }
        }
        var converted: (buffer: AVAudioPCMBuffer, startFrame: Int64)?
        // Item 58: 音の判定に渡す音声。ミュート中と試し聞き中は渡さない。返答の再生中も渡し、その結果は「返答の再生と重なる」を付けてログに出す（Item 36）。
        var soundItem: (buffer: AVAudioPCMBuffer, startFrame: Int64, outsideReply: Bool)?
        do {
            if let raw = try timeline.convert(buffer) {
                // Item 36: SpeechAnalyzer、VAD、SoundAnalysis には、AEC を通した音声を渡す。AEC を通さない間は raw のまま。
                let processed = echo.process(raw.buffer, talkingOverReply: vadSpeaking && replyPlayingSince != nil, position: timeline.position)
                echoNote = (processed.line, processed.passesChanged, processed.info, processed.delayMs, processed.reference)
                let item = (buffer: processed.buffer, startFrame: raw.startFrame)
                converted = item
                peak = max(peak, bufferPeak)
                if listening, waitingForWakeWord {
                    wakeWord?.feed(item.buffer)
                    keepWakeAudio(item)
                } else if listening {
                    soundItem = (item.buffer, item.startFrame, replyPlayingSince == nil)
                    if replyPlayingSince != nil || interjection != nil, !bargeInFeeding, !echoPassesReply {
                        // setListening(false) と違い、区切る前の発話は破棄しない。
                        noteWithheld(item)
                        keepWithheldAudio(item)
                    } else if inputIsZero {
                        // SpeechAnalyzer は、0 のサンプルだけの音声からも 1〜6 文字を認識し、話していないのに発話として送っていた
                        // （ビルド 646、648）。途中の発話があるときだけ、無音として渡して区切る。渡し直す音声（retained、pending）には残さない。
                        if let pipeline, lastWordEnd != nil {
                            pipeline.feed(item.buffer, startFrame: item.startFrame)
                            pipelineFedEnd = item.startFrame + Int64(item.buffer.frameLength)
                        }
                    } else if let pipeline {
                        pipeline.feed(item.buffer, startFrame: item.startFrame)
                        retained.append(item)
                        pipelineFedEnd = item.startFrame + Int64(item.buffer.frameLength)
                    } else {
                        pending.append(item)
                    }
                }
            }
        } catch {
            feedError = "\(error)"
        }
        if interjection != nil {
            interjectionNote = checkInterjection(vadSpeaking: vadSpeaking, vadStarts: vadStarts, vadLastEnd: vadLastEnd, closing: false)
        }
        let note = trimRetained(vadSpeaking: vadSpeaking)
        let retainedNow = retainedSeconds
        logThrottle.setActive(vadSpeaking || replyPlaying)
        let position = timeline.position
        if let delayMs = echoNote.delayMs {
            echoDelaySeconds = delayMs / 1000
        }
        let nearReply = replyPlaying || interjection != nil || position < echoEndPosition
        lock.unlock()
        positionLock.lock()
        fedPosition = position
        positionLock.unlock()
        if let note {
            emit("turnInfo", note)
        }
        if let interjectionNote {
            emitInterjection(interjectionNote)
        }
        if let line = echoNote.line {
            // 値のある行と返答の再生中の行は、いまの書式のまま毎秒出す。それ以外は 10 秒に 1 件にする。
            let keep = replyPlaying || !line.contains("エコーの成分の減衰 なし") || line.contains("返答の開始の直前")
            if logThrottle.allow("obsAec", force: keep, followsActivity: false) {
                emit("obsAec", line)
            }
        }
        for info in echoNote.info {
            emit("aecInfo", info)
        }
        if let passes = echoNote.passes {
            emitEchoPasses(passes)
        }
        if let delayMs = echoNote.delayMs {
            emitEchoDelay(delayMs)
        }
        if let tailNote {
            emit("replyLevel", tailNote)
        }
        if let finishedCheck {
            DispatchQueue.main.async { [weak self] in self?.reportInputCheck(finishedCheck) }
        }
        if let soundItem {
            sound.feed(soundItem.buffer, startFrame: soundItem.startFrame, outsideReply: soundItem.outsideReply)
        }
        // 観測の集計と行の文字列は、lock の外で作る（lock を待つ区切りの処理を遅らせない）。
        if let converted, let line = observeLevel(converted.buffer, startFrame: converted.startFrame) {
            emit("obsLevel", "\(line)。保持している音声 \(Self.seconds(retainedNow)) 秒")
        }
        if let converted {
            observeVad(converted.buffer, startFrame: converted.startFrame, userOnly: soundItem?.outsideReply == true && !inputIsZero, nearReply: nearReply, reference: echoNote.reference)
        }
    }

    // 観測（Item 46）。変換後の音声を 512 サンプルの区間に分け、区間ごとの peak と RMS（dBFS、整数）をためる。31 区間
    // たまったら 1 行の文字列を返す。聞き取りを止めている間も数える（区切りのあとも話していたかを見るため）。
    private func observeLevel(_ buffer: AVAudioPCMBuffer, startFrame: Int64) -> String? {
        let count = Int(buffer.frameLength)
        let rate = buffer.format.sampleRate
        guard count > 0, rate > 0 else { return nil }
        let floats = buffer.floatChannelData?[0]
        let ints = buffer.int16ChannelData?[0]
        guard floats != nil || ints != nil else { return nil }
        var line: String?
        for i in 0..<count {
            let sample = floats.map { $0[i] } ?? Float(ints![i]) / 32768
            if observeChunkFill == 0, observeValues.isEmpty {
                observeLineStart = Double(startFrame + Int64(i)) / rate
            }
            observeChunkPeak = max(observeChunkPeak, abs(sample))
            observeChunkSquares += Double(sample * sample)
            observeChunkFill += 1
            guard observeChunkFill == Self.observeChunkFrames else { continue }
            let rms = Float((observeChunkSquares / Double(Self.observeChunkFrames)).squareRoot())
            observeValues.append((Self.decibels(observeChunkPeak), Self.decibels(rms)))
            levelLock.lock()
            recentLevels.append((Double(startFrame + Int64(i)) / rate, Self.decibels(observeChunkPeak), Self.decibels(rms)))
            if recentLevels.count > 2 * Self.recentLevelsKept {
                recentLevels.removeFirst(recentLevels.count - Self.recentLevelsKept)
            }
            levelLock.unlock()
            observeChunkPeak = 0
            observeChunkSquares = 0
            observeChunkFill = 0
            guard observeValues.count == Self.observeChunksPerLine else { continue }
            let values = observeValues.map { "\($0.peak)/\($0.rms)" }.joined(separator: " ")
            line = "位置 \(Self.seconds(observeLineStart ?? 0)) 秒から \(observeValues.count) 区間（\(Self.observeChunkFrames) サンプル、\(Int(rate))Hz）の peak/RMS dBFS: \(values)"
            observeValues = []
        }
        return line
    }

    // メインスレッドから呼ぶ（start と setTurnConfig）。最短の無音と最短の発話は、ChatdollKit の値を使う。sherpa-onnx の
    // VAD には、作ったあとで設定を変える API が無いので、値が変わるたびに新しく作る。作り終えるまでは、前の VAD を使う。
    // SherpaOnnxVoiceActivityDetectorWrapper は、作れないと fatalError を呼ぶので、ファイルが無ければ作らない。callback が
    // 無い間は、vadModel の行を C# に渡せないので作らない。
    private func startVad() {
        lock.lock()
        let values = silenceSeconds.map { (silence: $0, minSpeech: minSpeechSeconds) }
        lock.unlock()
        guard callback != nil, let values, values.silence != vadConfig?.silence || values.minSpeech != vadConfig?.minSpeech else { return }
        vadConfig = values
        // 設定は、モデルのパスを C の文字列（toCPointer）で持つので、使うキューの中で作る。
        vadQueue.async { [weak self] in self?.createVad(values) }
    }

    private func createVad(_ values: (silence: Double, minSpeech: Double)) {
        guard let base = makeVad(values) else { return }
        let path = Bundle.main.bundleURL.appendingPathComponent("Data/Raw/Vad/silero_vad_v6.3.onnx").path
        // 読み込みを待たない。使えるようになるまでと、使えないときは、vad だけで検出する。
        let hintPath = Bundle.main.bundleURL.appendingPathComponent("Data/Raw/Vad/silero_vad.onnx").path
        let fineSilence = values.silence - Self.fineSilenceLeadSeconds
        let fine = SrdFineVad(path: path, hintPath: hintPath, silence: fineSilence, minSpeech: values.minSpeech, maxSpeech: Self.vadMaxSpeechSeconds,
                              bufferSeconds: Self.vadBufferSeconds) { [weak self] in self?.emit("vadFine", $0) }
        vadLock.lock()
        let wasSpeaking = userSpeaking
        vad = base
        fineVad = fine
        fineSilenceSeconds = fineSilence
        vadOriginFrame = nil
        vadPassed = 0
        vadLastEnd = nil
        clearVadSpeaking()
        vadResetReason = nil
        vadMaxSpeechReachedSeconds = Double(Self.vadMaxSpeechSeconds) - Self.vadTwoWindowsSeconds - values.minSpeech
        vadLock.unlock()
        if wasSpeaking {
            emit("vadEnd", "")
        }
    }

    // vadLock の中で呼ぶ。
    private func clearVadSpeaking() {
        vadSpeaking = false
        userSpeaking = false
        fineAccepted = false
        fineEnd = nil
        maybeVoiceEnd = -.infinity
        faintVoiceEnd = -.infinity
        aboveMusicEnd = -.infinity
        hintedEnd = -.infinity
        steadyEnd = -.infinity
        exceededEnd = -.infinity
        voicePeak = -99
        nearPeakEnd = .infinity
        endedVoicePeak = nil
        pendingEnd = nil
    }

    private func makeVad(_ values: (silence: Double, minSpeech: Double)) -> SherpaOnnxVoiceActivityDetectorWrapper? {
        let path = Bundle.main.bundleURL.appendingPathComponent("Data/Raw/Vad/silero_vad.onnx").path
        let silero = sherpaOnnxSileroVadModelConfig(model: path, minSilenceDuration: Float(values.silence),
                                                    minSpeechDuration: Float(values.minSpeech), maxSpeechDuration: Self.vadMaxSpeechSeconds)
        let settings = "threshold \(silero.threshold)、無音 \(silero.min_silence_duration) 秒、最短の発話 \(silero.min_speech_duration) 秒、"
            + "最長の発話 \(silero.max_speech_duration) 秒、窓 \(silero.window_size)、buffer_size_in_seconds \(Self.vadBufferSeconds)"
        guard let size = (try? FileManager.default.attributesOfItem(atPath: path))?[.size] as? Int else {
            emit("vadModel", "ファイルが無いので VAD を作らない: \(path)。\(settings)")
            return nil
        }
        var config = sherpaOnnxVadModelConfig(sileroVad: silero)
        let created = SherpaOnnxVoiceActivityDetectorWrapper(config: &config, buffer_size_in_seconds: Self.vadBufferSeconds)
        emit("vadModel", "VAD を作った: \(path)（\(size) バイト）。\(settings)")
        return created
    }

    // Item 47。変換後の音声を VAD に渡し、確定した区間をログに出して、区間の終わりで区切る（finishTurnByVad）。聞き取りを
    // 止めている間も渡す。512 サンプルずつ渡すのは、sherpa-onnx が、1 回の呼び出しに含まれる窓を OR でまとめ、区間の終わりを
    // 呼び出しの末尾から数えるため。
    // userOnly は、聞き取っていて、返答が鳴っていないか。nearReply は、返答か一言のエコーが届きうるか。
    private func observeVad(_ buffer: AVAudioPCMBuffer, startFrame: Int64, userOnly: Bool, nearReply: Bool, reference: SoundLevel?) {
        var lines: [(kind: String, text: String)] = []
        var ends: [Double] = []
        let count = Int(buffer.frameLength)
        var samples = [Float](repeating: 0, count: count)
        if let ints = buffer.int16ChannelData?[0] {
            vDSP.convertElements(of: UnsafeBufferPointer(start: ints, count: count), to: &samples)
            samples = vDSP.multiply(1 / 32768, samples)
        } else if let floats = buffer.floatChannelData?[0] {
            samples = Array(UnsafeBufferPointer(start: floats, count: count))
        } else {
            return
        }
        let chunks = stride(from: 0, to: count, by: Self.vadChunk).map { Array(samples[$0..<min($0 + Self.vadChunk, count)]) }
        vadLock.lock()
        let fineVad = self.fineVad
        let resetting = vadResetReason != nil
        vadLock.unlock()
        // vadLock の外で待つ。中で待つと、処理が戻らないときに、vadLock を使うメインスレッドも止まる。
        var fineResults: [SrdFineVad.Voice]?
        let fineStarted = ProcessInfo.processInfo.systemUptime
        if let fineVad, buffer.format.sampleRate == Self.vadSampleRate, buffer.format.channelCount == 1 {
            if resetting { fineVad.reset() }
            fineResults = fineVad.detect(chunks)
        }
        let fineMs = (ProcessInfo.processInfo.systemUptime - fineStarted) * 1000
        lock.lock()
        let turnStart = self.turnStart
        lock.unlock()
        vadLock.lock()
        guard let vad else {
            vadLock.unlock()
            return
        }
        guard buffer.format.sampleRate == Self.vadSampleRate, buffer.format.channelCount == 1 else {
            // VAD に渡さない間は、発話を検出していないものとする（checkTurn を止めたままにしない）。
            let wasSpeaking = userSpeaking
            clearVadSpeaking()
            if vadOriginFrame != nil, vadResetReason == nil {
                vadResetReason = "形式の変更（\(Int(buffer.format.sampleRate))Hz \(buffer.format.channelCount)ch）"
            }
            vadLock.unlock()
            if wasSpeaking {
                emit("vadEnd", "")
            }
            return
        }
        if userOnly {
            let timing = srdBackchannelPush(backchannel, samples, Int32(count))
            if timing & 1 != 0 { lines.append(("backchannel", "cue")) }
            if timing & 2 != 0 { lines.append(("backchannel", "pause")) }
            if timing & 4 != 0 { lines.append(("backchannel", "speech")) }
        }
        if let reason = vadResetReason {
            vadResetReason = nil
            vad.flush()
            let flushed = drainVad(vad, into: &lines).count
            vad.reset()
            vadOriginFrame = nil
            vadPassed = 0
            vadLastEnd = nil
            if userSpeaking {
                lines.append(("vadEnd", ""))
            }
            clearVadSpeaking()
            lines.append(("vadReset", "理由 \(reason)、flush で確定した区間 \(flushed) 件、新しい原点 \(Self.seconds(Double(startFrame) / Self.vadSampleRate)) 秒"))
        }
        if vadOriginFrame == nil {
            vadOriginFrame = startFrame
        }
        if let reference {
            musicLevel.addReference(reference, at: Double((vadOriginFrame ?? 0) + vadPassed) / Self.vadSampleRate)
        }
        for (index, chunk) in chunks.enumerated() {
            let started = ProcessInfo.processInfo.systemUptime
            vad.acceptWaveform(samples: chunk)
            let elapsedMs = (ProcessInfo.processInfo.systemUptime - started) * 1000
            vadTime.calls += 1
            vadTime.totalMs += elapsedMs
            vadTime.maxMs = max(vadTime.maxMs, elapsedMs)
            vadPassed += Int64(chunk.count)
            let position = Double((vadOriginFrame ?? 0) + vadPassed) / Self.vadSampleRate
            let base = vad.isSpeechDetected()
            let fine = fineResults?[index] ?? SrdFineVad.Voice()
            musicLevel.addMicrophone(SoundLevel(chunk), at: position)
            if base, !vadSpeaking {
                Self.keepStart(position, in: &vadStarts)
                pendingEnd = nil
                lines.append(("obsVad", "開始: 位置 \(Self.seconds(position)) 秒（v6.2.1）"))
                lines.append(("vadBase", "start"))
            } else if !base, vadSpeaking {
                lines.append(("vadBase", "end"))
            }
            let wasAccepted = fineAccepted
            let exceeded = musicLevel.exceeded
            fineAccepted = fine.speaking && !nearReply && (fineAccepted || fine.hinted || exceeded)
            if fineAccepted, !wasAccepted {
                Self.keepStart(position, in: &fineStarts)
                fineEnd = nil
                lines.append(("obsVad", "開始: 位置 \(Self.seconds(position)) 秒（v6.3）"))
            } else if wasAccepted, !fine.speaking {
                fineEnd = position - fineSilenceSeconds
            }
            if fineResults != nil {
                recentFine.append((position, fine))
                if recentFine.count > 2 * Self.recentFineKept { recentFine.removeFirst(recentFine.count - Self.recentFineKept) }
            }
            if fine.maybe { maybeVoiceEnd = position }
            if fine.faint { faintVoiceEnd = position }
            if musicLevel.exceededNow { aboveMusicEnd = position }
            if fine.hinted { hintedEnd = position }
            if fine.steady { steadyEnd = position }
            if exceeded { exceededEnd = position }
            if voicePeakTurnStart != turnStart, base || fineAccepted, othersSpeaking, position - nearPeakEnd >= Self.belowPeakSeconds {
                endedVoicePeak = voicePeak
                belowOthersEnd = position
                lines.append(("othersVoice", "start"))
            }
            // 返答のエコーを、利用者の声の大きさに数えない。
            if nearReply || voicePeakTurnStart != turnStart {
                voicePeak = -99
                voicePeakTurnStart = turnStart
            }
            let loudnessNow = loudness(from: position - Self.voiceWindowSeconds, to: position)
            voicePeak = max(voicePeak, loudnessNow)
            if voicePeak - loudnessNow <= Self.belowPeakDb { nearPeakEnd = position }
            if endedVoicePeak != nil, loudnessNow < othersLoudness - Self.speakingAgainDb { belowOthersEnd = position }
            if let peak = endedVoicePeak, !base && !fineAccepted || peak - loudnessNow <= Self.userWordDb
                || position - belowOthersEnd >= Self.speakingAgainSeconds {
                endedVoicePeak = nil
                lines.append(("othersVoice", "end"))
            }
            if !base, !nearReply, (vadStarts.last ?? -.infinity) <= turnStart, (fineStarts.last ?? -.infinity) <= turnStart {
                steadyOutsideTurn.append(fine.steady)
                if steadyOutsideTurn.count > Self.outsideTurnKept { steadyOutsideTurn.removeFirst() }
                othersHeard = steadyOutsideTurn.count >= Self.outsideTurnNeeded && Double(steadyOutsideTurn.filter { $0 }.count)
                    >= (othersHeard ? Self.othersGoneShare : Self.othersSpeakingShare) * Double(steadyOutsideTurn.count)
                outsideLoudness.append(loudnessNow)
                if outsideLoudness.count > Self.outsideTurnKept { outsideLoudness.removeFirst() }
            }
            vadSpeaking = base
            let speaking = base || fineAccepted
            if speaking != userSpeaking {
                lines.append(speaking ? ("vadStart", base ? "v6.2.1" : "v6.3") : ("vadEnd", ""))
            }
            userSpeaking = speaking
            if let end = drainVad(vad, into: &lines).last {
                pendingEnd = end
            }
            if let end = pendingEnd, !base,
               !fineAccepted && !voiceMayContinue(at: position, after: end) || position - end >= pendingLimit(at: position)
                || soundEnded(at: position) {
                ends.append(end)
                pendingEnd = nil
            }
        }
        let fedTo = Double((vadOriginFrame ?? 0) + vadPassed) / Self.vadSampleRate
        let wordless = silenceWithoutWords(at: fedTo)
        let quietSince = vadSpeaking || fineAccepted || pendingEnd != nil ? nil : fineEnd.flatMap { fedTo - $0 >= wordless ? $0 : nil }
        let startsNow = (base: vadStarts, fine: fineStarts)
        let userNow = userAmongVoices
        let musicNow = musicLevel.audible
        vadTime.samples += count
        vadTime.fineMs += fineMs
        vadTime.fineMaxMs = max(vadTime.fineMaxMs, fineMs)
        if Double(vadTime.samples) >= Self.vadSampleRate {
            lines.append(("obsVadTime", "acceptWaveform \(vadTime.calls) 回、音声 \(Self.seconds(Double(vadTime.samples) / Self.vadSampleRate)) 秒、"
                + "推論の合計 \(Self.seconds(vadTime.totalMs)) ms、最大 \(Self.seconds(vadTime.maxMs)) ms、"
                + "v6.3 の待ちの合計 \(Self.seconds(vadTime.fineMs)) ms、最大 \(Self.seconds(vadTime.fineMaxMs)) ms、"
                + "発話の外の声 \(steadyOutsideTurn.filter { $0 }.count) / \(steadyOutsideTurn.count) 窓、ほかの声が続いている \(othersSpeaking)"))
            vadTime = (0, 0, 0, 0, 0, 0)
        }
        vadLock.unlock()
        for line in lines {
            emit(line.kind, line.text)
        }
        if let end = ends.last {
            finishTurnByVad(segmentEnd: end, user: userNow, inMusic: musicNow)
        } else if let quietSince {
            finishTurnWithoutWords(segmentEnd: quietSince, vadStarts: startsNow.base, fineStarts: startsNow.fine, user: userNow, inMusic: musicNow)
        }
    }

    // fineVad だけが検出した発話で、語がまだ 1 つも無ければ区切る。語があれば checkTurn が区切る。
    private func finishTurnWithoutWords(segmentEnd: Double, vadStarts: [Double], fineStarts: [Double], user: UserVoice?, inMusic: Bool) {
        lock.lock()
        let ready = lastWordEnd == nil && carriedAt == nil && replyPlayingSince == nil && segmentEnd > max(turnStart, lastFinishTarget)
            && countDetections(vadStarts) == 0 && countDetections(fineStarts) > 0 && voiceIsClear()
        lock.unlock()
        if ready {
            finishTurnByVad(segmentEnd: segmentEnd, user: user, inMusic: inMusic)
        }
    }

    // lock の中で呼ぶ。いまの発話に、雑音より clearVoiceDb 以上大きい音があるか。雑音の音量は、直近の約 32 秒の 20 パーセンタイル。
    private func voiceIsClear() -> Bool {
        let (levels, noise) = levelsAndNoise()
        guard let noise, let loudest = levels.filter({ $0.at >= turnStart }).map(\.rms).max() else { return false }
        return loudest >= noise + Self.clearVoiceDb
    }

    // vadLock の中で呼ぶ。fineVad が声と判定し続けていても、声が終わったとみなせるか。
    private func soundEnded(at position: Double) -> Bool {
        guard musicLevel.audible else { return quietSeconds(until: position) >= Self.pendingQuietSeconds }
        let belowMusic = position - aboveMusicEnd
        return position - steadyEnd >= Self.pendingQuietInMusicSeconds && belowMusic >= Self.pendingQuietInMusicSeconds
            && position - hintedEnd >= Self.hintedQuietInMusicSeconds
            || belowMusic >= Self.pendingQuietSeconds && quietSeconds(until: position) >= Self.pendingQuietSeconds
    }

    // vadLock の中で呼ぶ。音楽が鳴っていて、テレビなど、利用者のほかの声も続いているか。
    private var othersSpeaking: Bool {
        musicLevel.audible && othersHeard
    }

    // ほかの声が続いている間の、利用者の声の大きさ（voicePeak）と、それに近い音があった最後の位置（nearPeakEnd）。
    private typealias UserVoice = (peak: Int, peakEnd: Double)

    // vadLock の中で呼ぶ。ほかの声が続いていなければ nil。
    private var userAmongVoices: UserVoice? {
        othersSpeaking ? (voicePeak, nearPeakEnd) : nil
    }

    // lock の中で呼ぶ。確定させて続きの語が見つかったときに、carry してよいか。
    private func mayCarry(_ user: UserVoice?, inMusic: Bool) -> Bool {
        if inMusic, carriedTargets.count >= Self.carriesInMusic { return false }
        guard let user else { return true }
        return carriedTargets.filter { $0 - user.peakEnd >= Self.belowPeakSeconds }.count < Self.carriesBelowPeak
    }

    // ほかの声が続いている間に認識した語を、利用者の声とみなせるか。
    private func isUserWord(_ word: ClosedRange<Double>, _ user: UserVoice) -> Bool {
        user.peak - loudness(from: word.lowerBound, to: word.upperBound) <= Self.userWordDb
    }

    // vadLock の中で呼ぶ。発話の外の音の大きさ（dBFS）。まだ無ければ、どの音も下回る値。
    private var othersLoudness: Int {
        let sorted = outsideLoudness.sorted()
        return sorted.isEmpty ? Int.max / 2 : sorted[sorted.count * 9 / 10]
    }

    // from から to までの音量（dBFS）。最大を使わないのは、1 窓だけの大きい音で変わるため。
    private func loudness(from: Double, to: Double) -> Int {
        levelLock.lock()
        let found = recentLevels.suffix(Self.recentLevelsKept).reversed().prefix { $0.at > from }.filter { $0.at <= to }.map(\.rms).sorted()
        levelLock.unlock()
        return found.isEmpty ? -99 : found[found.count * 9 / 10]
    }

    // vadLock の中で呼ぶ。vad の区間の終わりから、fineVad の無音を待つ最長の秒。
    private func pendingLimit(at position: Double) -> Double {
        musicLevel.audible && position - aboveMusicEnd < Self.aboveMusicQuietSeconds ? Self.pendingEndInMusicSeconds : Self.pendingEndSeconds
    }

    // vadLock の中で呼ぶ。両方が無音でも、利用者の声が続いている可能性があるか。
    private func voiceMayContinue(at position: Double, after end: Double) -> Bool {
        position - end < Self.holdNearVoiceSeconds && othersSpeaking && quietSeconds(until: position) < Self.pendingQuietInMusicSeconds
            && loudness(from: vadStarts.last ?? 0, to: end) - loudness(from: position - Self.voiceWindowSeconds, to: position) <= Self.maybeVoiceDb
    }

    // vadLock の中で呼ぶ。語がまだ 1 つも無い発話を、結果を待たずに区切るまでの無音。
    private func silenceWithoutWords(at position: Double) -> Double {
        guard musicLevel.audible else { return Self.silenceWithoutWordsSeconds }
        if position - faintVoiceEnd >= 0.1, isClearlyQuiet(at: position, steadyEnd: steadyEnd) { return Self.silenceWithoutVadSeconds }
        let maybeQuiet = position - maybeVoiceEnd
        let mayContinue = maybeQuiet < 0.3 || maybeQuiet < 0.6 && position - steadyEnd < 1.1 && quietSeconds(until: position) < 1
        guard mayContinue else { return Self.silenceWithoutWordsSeconds }
        return othersSpeaking && position - exceededEnd >= Self.aboveMusicQuietSeconds
            ? Self.silenceWithoutWordsAmongVoicesSeconds : Self.silenceWithoutWordsInMusicSeconds
    }

    private func isClearlyQuiet(at position: Double, steadyEnd: Double) -> Bool {
        position - steadyEnd >= Self.clearlyQuietSeconds && quietSeconds(until: position) >= Self.clearlyQuietSeconds
    }

    // 雑音より soundDb 以上大きい音が無い状態が、position までに続いた秒。
    private func quietSeconds(until position: Double) -> Double {
        let (levels, noise) = levelsAndNoise()
        guard let noise, let first = levels.first else { return 0 }
        return position - (levels.last { $0.rms >= noise + Self.soundDb } ?? first).at
    }

    private func levelsAndNoise() -> (levels: ArraySlice<(at: Double, peak: Int, rms: Int)>, noise: Int?) {
        levelLock.lock()
        let levels = recentLevels.suffix(Self.recentLevelsKept)
        levelLock.unlock()
        // 0 のサンプルだけの区間（-99）は、雑音の音量に数えない。
        let heard = levels.map(\.rms).filter { $0 > -99 }.sorted()
        return (levels, heard.isEmpty ? nil : heard[heard.count / 5])
    }

    private static func keepStart(_ position: Double, in starts: inout [Double]) {
        starts.append(position)
        if starts.count > vadStartsKept {
            starts.removeFirst(starts.count - vadStartsKept)
        }
    }

    // vadLock の中で呼ぶ。確定した区間を取り出し、obsVad の行を lines に足す。取り出した区間の終わり（秒）を返す。
    private func drainVad(_ vad: SherpaOnnxVoiceActivityDetectorWrapper, into lines: inout [(kind: String, text: String)]) -> [Double] {
        let origin = vadOriginFrame ?? 0
        var ends: [Double] = []
        while !vad.isEmpty() {
            let segment = vad.front()
            vad.pop()
            vadSegmentSeq += 1
            let start = Double(origin + Int64(segment.start)) / Self.vadSampleRate
            let end = Double(origin + Int64(segment.start + segment.n)) / Self.vadSampleRate
            let length = end - start
            let at = Double(origin + vadPassed) / Self.vadSampleRate
            let gap = vadLastEnd.map { Self.seconds(start - $0) + " 秒" } ?? "なし"
            lines.append(("obsVad", "#\(vadSegmentSeq) 区間 \(Self.seconds(start))〜\(Self.seconds(end)) 秒、長さ \(Self.seconds(length)) 秒、"
                + "直前の区間との間隔 \(gap)、確定した時点の位置 \(Self.seconds(at)) 秒（終わりから \(Self.seconds(at - end)) 秒）、"
                + "\(Self.seconds(vadMaxSpeechReachedSeconds)) 秒以上 \(length >= vadMaxSpeechReachedSeconds)、VAD の start \(segment.start) n \(segment.n)"))
            vadLastEnd = end
            ends.append(end)
        }
        return ends
    }

    // 語の区間の音量の最大。VAD が検出しなかった発話が、声だったか雑音だったかを、ログで分けるために使う。
    private func levelNote(_ words: [ClosedRange<Double>]) -> String {
        guard let start = words.first?.lowerBound, let end = words.map(\.upperBound).max() else { return "語の区間の音量 なし" }
        levelLock.lock()
        let levels = recentLevels.filter { $0.at >= start && $0.at <= end + Double(Self.observeChunkFrames) / Self.vadSampleRate }
        levelLock.unlock()
        guard let peak = levels.map(\.peak).max(), let rms = levels.map(\.rms).max() else { return "語の区間の音量 なし" }
        return "語の区間の音量の最大 peak \(peak) dBFS、RMS \(rms) dBFS"
    }

    // テレビの声が語として認識される割合を、実機のログで数えるための値。利用者の声が終わったあとに認識した語は、ほかの声の語とみなせる。
    private func othersNote(_ words: [ClosedRange<Double>], speaking: Bool, loudness outside: Int?, peak: Int, peakEnd: Double, target: Double) -> String {
        let quiet = words.filter { peak - loudness(from: $0.lowerBound, to: $0.upperBound) > Self.belowPeakDb }.count
        let after = words.filter { $0.lowerBound >= peakEnd }
        return "ほかの声が続いている \(speaking)、発話の外の音 \(outside.map { "\($0) dBFS" } ?? "なし")、発話の中でいちばん大きい音 \(peak) dBFS、"
            + "それより \(Self.belowPeakDb) dB を超えて小さい語 \(quiet) / \(words.count) 件、音が小さくなってから区切りまで \(Self.seconds(max(0, target - peakEnd))) 秒、"
            + "その間に始まった語 \(after.count) 件（合計 \(Self.seconds(after.reduce(0) { $0 + $1.upperBound - $1.lowerBound })) 秒）"
    }

    private static func decibels(_ value: Float) -> Int {
        value > 0 ? max(-99, Int((20 * log10(value)).rounded())) : -99
    }

    // lock の中で呼ぶ。retained のうち、次の区切りで渡し直さない前の分を破棄する。語の無い間に resultsFinalizationTime か
    // vadMaxSpeechSeconds で破棄したのが、その発話で初めてなら、ログの 1 行を返す。
    // vadMaxSpeechSeconds で破棄する対象は、語が 1 件も出ず、VAD も発話を検出していない状態で、渡した位置から 20 秒より古く
    // なった音声だけである。語が出ている発話の音声は対象にならない。20 秒は実測ではなく、sherpa-onnx の VAD の設定値
    // （maxSpeechDuration）で、VAD が検出した区間にしか掛からない。VAD が検出しない発話もある（ELF-MN1 の経路では、ビルド 414 の
    // 6 件中 3 件）。実測の根拠は、ビルド 383〜414 で区切った 30 件で、区切った位置から渡し直しの起点までが最大 6.68 秒だったこと。
    // この上限が無いと、無音の間は保持が増え続ける（ビルド 414 で、80 分の無音の間に 4,827.5 秒）。
    private func trimRetained(vadSpeaking: Bool) -> String? {
        enum Basis { case word, finalization, idle }
        let through: Double
        let basis: Basis
        // volatile の語の終わりは、次の volatile で前に戻ることがあるので使わない。確定の語の終わりは、発話の中で戻らない。
        // 表示用の確定から取った語の終わりを使わないのは、LLM に送る文を本文用の確定だけで作るため。表示用の確定が先に進んでいても、
        // 本文用で確定していない音声は、解析器を手放したとき（abandonStalledFinish）に渡し直すので、保持に残す。
        if let end = bodyWordEnd {
            through = end
            basis = .word
        } else if lastWordEnd == nil {
            let idle = vadSpeaking ? nil : timeline.position - Double(Self.vadMaxSpeechSeconds)
            if let idle, idle > (bodyFinalizedThrough ?? -Double.infinity) {
                through = idle
                basis = .idle
            } else if let finalized = bodyFinalizedThrough {
                through = finalized
                basis = .finalization
            } else {
                return nil
            }
        } else {
            return nil
        }
        let frame = timeline.frame(through)
        let count = retained.prefix(while: { $0.startFrame + Int64($0.buffer.frameLength) <= frame }).count
        guard count > 0 else { return nil }
        retained.removeFirst(count)
        switch basis {
        case .word:
            return nil
        case .finalization:
            finalizationTrimmedThrough = through
            guard !finalizationTrimLogged else { return nil }
            finalizationTrimLogged = true
            return "語が出る前に、本文用の resultsFinalizationTime（\(Self.seconds(through)) 秒）より前の保持を破棄した。保持している音声 \(Self.seconds(retainedSeconds)) 秒"
        case .idle:
            guard !idleTrimLogged else { return nil }
            idleTrimLogged = true
            return "語が無く VAD が発話を検出していないので、vadMaxSpeechSeconds（\(Self.seconds(Double(Self.vadMaxSpeechSeconds))) 秒）より古い保持（\(Self.seconds(through)) 秒より前）を破棄した。保持している音声 \(Self.seconds(retainedSeconds)) 秒"
        }
    }

    // lock の中で呼ぶ。
    private var retainedSeconds: Double {
        timeline.seconds(retained.reduce(0) { $0 + Int64($1.buffer.frameLength) })
    }

    // lock の中で呼ぶ。
    private func noteWithheld(_ item: (buffer: AVAudioPCMBuffer, startFrame: Int64)) {
        let start = timeline.seconds(item.startFrame)
        let end = timeline.seconds(item.startFrame + Int64(item.buffer.frameLength))
        replyWithheldSeconds += end - start
        if let last = withheld.last, abs(last.end - start) < 1e-6 {
            withheld[withheld.count - 1].end = end
        } else {
            withheld.append((start, end))
        }
    }

    // lock の中で呼ぶ。返答の再生中に渡さなかった音声を保持し、vadMaxSpeechSeconds より古い分を破棄する。
    private func keepWithheldAudio(_ item: (buffer: AVAudioPCMBuffer, startFrame: Int64)) {
        withheldAudio.append(item)
        let oldest = item.startFrame + Int64(item.buffer.frameLength) - timeline.frame(Double(Self.vadMaxSpeechSeconds))
        withheldAudio.removeAll { $0.startFrame + Int64($0.buffer.frameLength) <= oldest }
    }

    // Item 36。発話区間を数え始めた位置から遡る秒。sherpa-onnx が開始を返すのは、声の確率が最短の発話（ChatdollKit の最短の
    // 録音時間）続き、2 窓分を処理したあとなので、その秒を遡る（voice-activity-detector.cc の区間の開始と同じ）。さらに、
    // ChatdollKit の SpeechListenerBase が録音に含める MaxPrerollDuration の既定値を足す。lock の中で呼ぶ。
    private var replayLookback: Double {
        minSpeechSeconds + Self.vadTwoWindowsSeconds + Self.chatdollKitPrerollSeconds
    }

    // lock の中で呼ぶ。保持した音声のうち、position から replayLookback 秒遡った位置より後を、feed と同じく渡す（解析器があれば
    // 渡して retained に足し、無ければ pending に積む）。保持した音声は、文を鳴らし始めてから保持したものだけで、それより前の
    // 音声は feed がすでに渡しているので、順番は入れ替わらない。渡した区間は withheld から外す。外さないと、checkTurn がこの区間を
    // 無音に数えず、VAD の開始も数えない。外すのは渡した区間だけなので、それより前に返答の声で VAD が返した開始は、いままで
    // どおり数えない。保持は空にする。ログの説明を返す。
    private func replayWithheld(from position: Double) -> String {
        let fromFrame = timeline.frame(position - replayLookback)
        let selected = withheldAudio.filter { $0.startFrame + Int64($0.buffer.frameLength) > fromFrame }
        for item in selected {
            if let pipeline {
                pipeline.feed(item.buffer, startFrame: item.startFrame)
                retained.append(item)
                pipelineFedEnd = item.startFrame + Int64(item.buffer.frameLength)
            } else {
                pending.append(item)
            }
        }
        var note = "保持した音声 \(Self.seconds(timeline.seconds(withheldAudio.reduce(0) { $0 + Int64($1.buffer.frameLength) }))) 秒のうち、渡すものは無い"
        if let first = selected.first, let last = selected.last {
            let start = timeline.seconds(first.startFrame)
            let end = timeline.seconds(last.startFrame + Int64(last.buffer.frameLength))
            withheld = withheld.compactMap { range -> (start: Double, end: Double)? in
                range.start >= start ? nil : (start: range.start, end: min(range.end, start))
            }
            note = "\(Self.seconds(start))〜\(Self.seconds(end)) 秒（\(Self.seconds(end - start)) 秒）を\(pipeline == nil ? "、解析器の準備を待つ音声に足した" : " SpeechAnalyzer に渡した")"
        }
        withheldAudio = []
        return "\(note)。発話区間を数え始めた位置 \(Self.seconds(position)) 秒から \(Self.seconds(replayLookback)) 秒（最短の発話 \(Self.seconds(minSpeechSeconds)) 秒、"
            + "2 窓 \(Self.seconds(Self.vadTwoWindowsSeconds)) 秒、ChatdollKit の MaxPrerollDuration の既定値 \(Self.seconds(Self.chatdollKitPrerollSeconds)) 秒）遡った"
    }

    // Item 36。返答の再生中に VAD の条件で割り込み、AIAvatar が返答を止めるときに呼ぶ。ChatdollKit の SpeechListenerBase は、
    // 割り込んだ録音（RecordingSession）を破棄せず、最後まで認識に使う。それと同じく、割り込んだ発話を SpeechAnalyzer に渡す。
    // 渡したあとは、返答の再生が終わるまでも、新しい音声を渡す。
    func bargeIn(from position: Double) {
        lock.lock()
        guard listening, replyPlayingSince != nil, !bargeInFeeding else {
            let state = "聞き取り \(listening)、返答の再生中 \(replyPlayingSince != nil)、割り込んで渡している \(bargeInFeeding)"
            lock.unlock()
            emit("turnInfo", "返答を止める割り込みを受けたが、保持した音声を渡さない（\(state)）")
            return
        }
        let note = replayWithheld(from: position)
        bargeInFeeding = true
        lock.unlock()
        emit("turnInfo", "返答を止める割り込み: 返答の再生中に渡さなかった音声のうち、\(note)。返答の再生が終わるまでも、新しい音声を渡す")
    }

    // Item 94。lock の中で呼ぶ。一言が鳴っている間と、そのエコーが届き終わるまでに保持した音声を、渡すか破棄するかを決める。
    // 利用者の声が入っていれば、声の始まりから渡し、以降の音声も渡す。音で分けられない小さい声も、一言のエコーが届き終わったあとまで
    // 続いていれば、VAD の発話区間で利用者の声と分かる。closing は、続けて返答の文が鳴り始めるとき。
    private func checkInterjection(vadSpeaking: Bool, vadStarts: [Double], vadLastEnd: Double?, closing: Bool) -> (user: Bool, text: String)? {
        guard let current = interjection else { return nil }
        let position = timeline.position
        let ended = closing || current.end.map { position >= $0 } ?? false
        guard listening, !bargeInFeeding, !echo.passesReply else {
            if ended {
                interjection = nil
            }
            return nil
        }
        let started = vadStarts.first { $0 >= current.start } ?? (vadSpeaking ? vadStarts.last : nil)
        guard vadSpeaking || ended else { return nil }
        let judged = echo.userOverInterjection()
        var user = judged?.user ?? (vadSpeaking && started.map { position - $0 >= Self.interjectionSpeechSeconds } ?? false)
        var reason = judged?.note ?? "参照信号と比べられないので、VAD の発話区間の長さで決めた"
        // VAD の開始ではなく、音で分けた声の始まりを使う。VAD の区間はエコーで始まることも、声より遅れて始まることもある。
        var from = started ?? position
        if let judged, judged.user {
            from = position - judged.onset
        } else if !user, !closing, let end = current.end, position >= end {
            let limit = end + Self.interjectionEchoMarginSeconds
            if vadSpeaking, position < end + Self.interjectionWaitSeconds {
                return nil
            }
            if vadSpeaking || vadLastEnd.map({ $0 >= limit }) ?? false {
                user = true
                reason += "。一言のエコーが届き終わったあとも、VAD の発話区間が続いた"
            }
        }
        if user {
            let note = replayWithheld(from: from)
            // 続けて返答の文が鳴る場合は、その文のエコーを渡さないよう、割り込みの判定（bargeIn）からやり直す。
            bargeInFeeding = replyPlayingSince != nil && !closing
            interjection = nil
            return (true, "返答を待つ間の一言に、利用者の声が重なった（\(reason)）。\(note)")
        }
        guard ended else { return nil }
        interjection = nil
        // 続けて返答の文が鳴る場合は、保持した音声を残す。いま話し始めた声が、このあとの割り込みで渡る。
        if !closing {
            withheldAudio = []
        }
        return started == nil ? nil : (false, "返答を待つ間の一言のエコーだけだったので、保持した音声を渡さない（\(reason)）")
    }

    private func emitInterjection(_ note: (user: Bool, text: String)) {
        emit(note.user ? "interjectionUser" : "turnInfo", note.text)
    }

    // lock の中で呼ぶ。from から to までのうち、返答の音声が鳴っていて SpeechAnalyzer に渡さなかった秒。
    // AIAvatarKit の VAD は、cancel_echo で渡されなかった間の音声を無音に数えないので、checkTurn の無音もそれに合わせる。
    private func withheldSeconds(from: Double, to: Double) -> Double {
        withheld.reduce(0) { $0 + max(0, min($1.end, to) - max($1.start, from)) }
    }

    // lock の中で呼ぶ。いまの発話で VAD が開始を返した回数（(b) の無音を決める）。返答の音声が鳴っていて SpeechAnalyzer に
    // 渡さなかった区間の開始は数えない。AIAvatarKit の VAD には cancel_echo の間の音声が渡らず、その間に開始は生じないので、
    // それに合わせる。数えると、鳴っている間のエコーや物音の開始で、後続の発話が無くても次の発話の (b) が 0.8 秒から
    // ChatdollKit の無音に下がる。対話の終わりより前の開始は、dialogEnded が turnStart を進めて数えない。
    // VAD の開始の位置は、開始を検出した 512 サンプルの終わりなので、区間の始まりは含めず、終わりは含める。
    private func countDetections(_ vadStarts: [Double]) -> Int {
        vadStarts.filter { position in
            position >= turnStart && !withheld.contains { $0.start < position && position <= $0.end }
        }.count
    }

    func setVoiceActive(_ value: Bool) {
        lock.lock()
        if value, !voiceActive { voiceActiveSince = ProcessInfo.processInfo.systemUptime }
        if !value, voiceActive { voiceEndedAt = ProcessInfo.processInfo.systemUptime }
        voiceActive = value
        lock.unlock()
        // 声が鳴り始める前に、止めている出力を戻す。250 ms ごとの確認を待たない。
        if value {
            DispatchQueue.main.async { [weak self] in
                self?.advanceAudioIdle()
                self?.advanceTrial()
            }
        }
    }

    func setMusicPlaying(_ value: Bool) {
        lock.lock()
        musicPlaying = value
        lock.unlock()
    }

    // 返答の音声を再生している間を、入力の peak の最大を測る区間にする。終わったら、区間の最大と長さを 1 行で出す。
    // しきい値は置かず、値だけを出す。この間の音声を SpeechAnalyzer に渡さない処理は feed にある。
    func setReplyPlaying(_ value: Bool, interjection isInterjection: Bool) {
        let now = ProcessInfo.processInfo.systemUptime
        // Item 36: 文を鳴らし終わるときに、VAD が発話区間の中にあるか。lock と vadLock を同時に取らないよう、先に読む（feed と同じ）。
        vadLock.lock()
        let speakingStart = vad != nil && vadSpeaking ? vadStarts.last : nil
        let vadStarts = self.vadStarts
        vadLock.unlock()
        var interjectionNote: (user: Bool, text: String)?
        lock.lock()
        let since = replyPlayingSince
        let measured = replyPeak
        let withheldNow = replyWithheldSeconds
        var boundaryNote: String?
        var tailNote: String?
        if value, since == nil {
            // 一言のエコーが届き終わる前に、次の音声が鳴り始めた。
            let continued = interjection != nil
            interjectionNote = checkInterjection(vadSpeaking: speakingStart != nil, vadStarts: vadStarts, vadLastEnd: nil, closing: true)
            if let pending = tailSince {
                tailNote = "文の再生が終わってから \(Self.seconds(now - pending)) 秒で次の文が始まった。入力の peak は雑音の値に戻る前だった"
                tailSince = nil
            } else {
                noisePeakBaseline = idlePeaks.isEmpty ? nil : idlePeaks.sorted()[idlePeaks.count / 2]
            }
            replyPlayingSince = now
            if timeline.position >= echoEndPosition {
                replyStartPosition = timeline.position
            }
            replyPeak = 0
            replyWithheldSeconds = 0
            if !continued {
                withheldAudio = []
            }
            bargeInFeeding = false
            if isInterjection {
                interjection = Interjection(start: timeline.position)
                echo.beginInterjection()
            }
        } else if !value {
            // Item 36: ChatdollKit の SpeechController.Say は文ごとに鳴らすので、ここは文と文の境目でも呼ばれる。発話区間の途中なら、
            // 保持した音声を、文と文の間の音声より先に渡す。空にするだけだと、次の文の再生中に割り込んだとき、この文の再生中に
            // 話した声を渡せない（あとから渡すと、文と文の間の音声と順番が入れ替わる）。
            if since != nil, interjection == nil, listening, !bargeInFeeding, let speakingStart {
                boundaryNote = replayWithheld(from: speakingStart)
            }
            replyPlayingSince = nil
            if interjection != nil {
                interjection?.end = timeline.position + Self.interjectionTailSeconds
            } else {
                withheldAudio = []
            }
            bargeInFeeding = false
            if since != nil {
                // 最短の無音を足すのは、fineVad がエコーで検出した区間が、エコーが終わってからその秒だけ続くため。
                echoEndPosition = timeline.position + echoDelaySeconds + Self.echoTailMarginSeconds + (silenceSeconds ?? 0)
            }
            if since != nil, let baseline = noisePeakBaseline {
                tailSince = now
                tailBaseline = baseline
            }
        }
        lock.unlock()
        if let interjectionNote {
            emitInterjection(interjectionNote)
        }
        if value, since == nil {
            // Item 36（設計書 4.2.1）。返答の文の再生が始まった、Swift の時間軸の位置（position）を C# に渡す。
            emit("replyStart", "")
        }
        if let tailNote {
            emit("replyLevel", tailNote)
        }
        if let boundaryNote {
            emit("turnInfo", "文の境目に発話区間が続いていた: 文を鳴らしていた間に渡さなかった音声のうち、\(boundaryNote)")
        }
        guard !value, let since else { return }
        let level = measured > 0 ? 20 * log10(measured) : -160
        // inputNode はメインスレッドだけで触る。C# からの呼び出しが、どのスレッドから来るかに頼らない。
        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            MainActor.assumeIsolated {
                let node = self.engine.inputNode
                self.emit("replyLevel", "返答の再生中の入力: level の最大 \(Int(level.rounded())) dB、再生 \(Self.seconds(now - since)) 秒、SpeechAnalyzer に渡さなかった音声 \(Self.seconds(withheldNow)) 秒（voiceProcessing enabled=\(node.isVoiceProcessingEnabled) bypassed=\(node.isVoiceProcessingBypassed)、エンジン \(self.engine.isRunning ? "running" : "stopped")、\(Self.describe(AVAudioSession.sharedInstance()))）")
            }
        }
    }

    // abb1735 は MicrophoneMuteBy が StopListener で、対話の終わりの setListening(true) が resetUtterance で turnStart を
    // 進めていた。MicrophoneMuteBy を None にしてからは進まず、対話の前に VAD が返した開始を次の発話で数えて、(b) の無音が
    // 0.8 秒から ChatdollKit の無音（0.4 秒）に下がっていた。setListening(true) を呼ばないのは、resetUtterance が対話の終わりに
    // 話している発話の表示、確定、保持した音声を破棄するため（Item 47 で修正したバグ）。発話の途中（語がある、VAD が発話区間の
    // 中にある、区切りの途中）なら進めない。
    func dialogEnded() {
        vadLock.lock()
        let vadSpeaking = vad != nil && userSpeaking
        let vadStarts = self.vadStarts
        vadLock.unlock()
        lock.lock()
        let position = timeline.position
        let previous = turnStart
        let skipped: String?
        if !listening {
            skipped = "聞き取りを止めている"
        } else if switching {
            skipped = "区切りの途中（解析器を切り替えている）"
        } else if let wordEnd = lastWordEnd {
            skipped = "いまの発話に語がある（最後の語の終わり \(Self.seconds(wordEnd)) 秒）"
        } else if vadSpeaking {
            skipped = "VAD が発話を検出中"
        } else {
            skipped = nil
        }
        let before = countDetections(vadStarts)
        if skipped == nil {
            turnStart = max(turnStart, position)
        }
        let uncounted = before - countDetections(vadStarts)
        lock.unlock()
        if let skipped {
            emit("turnInfo", "対話の終わり: turnStart を進めなかった（\(skipped)）。位置 \(Self.seconds(position)) 秒、turnStart \(Self.seconds(previous)) 秒、この発話で VAD が開始を返した回数 \(before)")
        } else {
            emit("turnInfo", "対話の終わり: turnStart を \(Self.seconds(previous)) 秒から \(Self.seconds(max(previous, position))) 秒に進めた。数えなくなった VAD の開始 \(uncounted) 件（残り \(before - uncounted) 件）")
        }
    }

    func setListening(_ value: Bool) {
        lock.lock()
        let now = timeline.position
        let wasListening = listening
        var stoppedNote = ""
        if wasListening, !value {
            // 聞き取りを止めたので、解析器が無い間にためていた音声も、次の発話に混ぜない。
            pending = []
            // 止める前の音声は、次の発話に混ぜない（区切りで渡し直さない）。
            stoppedNote = "。保持していた音声 \(Self.seconds(retainedSeconds)) 秒を破棄した"
            retained = []
            headCount = 0
            // Item 36: 返答の再生中に保持していた音声も、止める前の音声なので、次の発話に混ぜない。
            withheldAudio = []
            bargeInFeeding = false
            interjection = nil
            wakeAudio = []
        }
        // 止めている間は検出器にも渡さないので、戻すときに、止める前の音声を忘れさせる。
        if !wasListening, value, waitingForWakeWord { wakeWord?.arm() }
        let carriedNote = wasListening && !value ? takeCarriedReport("新しい解析器の途中で聞き取りを止めた") : nil
        listening = value
        generation += 1
        // 止めている間の音声は解析器に渡さないので、戻したあとの結果は、戻した位置より後の音声のもの。止める前の発話は、
        // 聞き取りを止めたので次の発話に混ぜない。
        resetUtterance(boundary: now)
        lock.unlock()
        if let carriedNote {
            emit("turnInfo", carriedNote)
        }
        emit(NativeEvent(kind: "listening", text: "\(value ? "聞き取りに戻した" : "聞き取りを止めた"): \(Self.describe(AVAudioSession.sharedInstance()))\(stoppedNote)", listening: value))
    }

    func loadWakeWord(path: String, threshold: Float) -> Bool {
        let file = Bundle.main.bundleURL.appendingPathComponent("Data/Raw/\(path)").path
        guard FileManager.default.fileExists(atPath: file) else {
            emit("wakeFailed", "ファイルが無い: \(path)")
            return false
        }
        let detector = SrdWakeWord(path: file, threshold: threshold, detected: { [weak self] in self?.wake(score: $0) },
                                   report: { [weak self] in self?.emit($0, $1) })
        lock.lock()
        wakeWord = detector
        if waitingForWakeWord { detector.arm() }
        lock.unlock()
        return true
    }

    func waitForWakeWord(_ value: Bool) {
        lock.lock()
        guard value != waitingForWakeWord else {
            lock.unlock()
            return
        }
        waitingForWakeWord = value
        wakeAudio = []
        if value {
            // 待つ前の音声は、検出したあとの発話に混ぜない（setListening と同じ）。
            pending = []
            retained = []
            headCount = 0
            withheldAudio = []
            bargeInFeeding = false
            wakeWord?.arm()
        } else {
            wakeWord?.disarm()
        }
        let shown = !shownText.isEmpty
        generation += 1
        resetUtterance(boundary: timeline.position)
        lock.unlock()
        // 途中経過を出したままにしない。待っている間は、次の途中経過が届かない。
        if shown { emit("partial", "") }
        emit("turnInfo", value ? "ウェイクワードを待つ" : "ウェイクワードを待つのをやめた")
    }

    // SrdWakeWord が、検出したときに呼ぶ。
    private func wake(score: Float) {
        lock.lock()
        guard waitingForWakeWord, listening else {
            // 検出器は、検出すると止まる。聞き取りを止めている間に届いたら、待ち直す。
            if waitingForWakeWord { wakeWord?.arm() }
            lock.unlock()
            return
        }
        waitingForWakeWord = false
        let kept = wakeAudio
        wakeAudio = []
        generation += 1
        let start = kept.first.map { timeline.seconds($0.startFrame) } ?? timeline.position
        resetUtterance(boundary: start)
        for item in kept {
            if let pipeline {
                pipeline.feed(item.buffer, startFrame: item.startFrame)
                retained.append(item)
                pipelineFedEnd = item.startFrame + Int64(item.buffer.frameLength)
            } else {
                pending.append(item)
            }
        }
        // 返答の再生中に呼ばれたら、C# が返答を止める。止まるまでの間の音声も渡す。
        bargeInFeeding = replyPlayingSince != nil
        lock.unlock()
        emit("wake", String(format: "スコア %.3f、さかのぼって渡した位置 %.2f 秒から", score, start))
    }

    // lock の中で呼ぶ。
    private func keepWakeAudio(_ item: (buffer: AVAudioPCMBuffer, startFrame: Int64)) {
        // 解析器を作り直して形式が変わったら、前の形式の音声は新しい解析器に渡せない。
        if let last = wakeAudio.last, last.buffer.format != item.buffer.format { wakeAudio = [] }
        wakeAudio.append(item)
        let oldest = item.startFrame + Int64(item.buffer.frameLength) - timeline.frame(Self.wakeKeepSeconds)
        wakeAudio.removeAll { $0.startFrame + Int64($0.buffer.frameLength) <= oldest }
    }

    // lock の中で呼ぶ。
    private func resetUtterance(boundary: Double) {
        self.boundary = boundary
        withheld.removeAll { $0.end <= boundary }
        turnStart = boundary
        carriedAt = nil
        displayFinal = ""
        displayVolatile = ""
        shownText = ""
        bodyTexts = []
        bodyWords = []
        bodyConfidences = []
        bodyWordOffsets = []
        displayRangeEnd = -1
        displayFinalWordEnd = nil
        volatileWordEnd = nil
        bodyWordEnd = nil
        wordEndFromAttribute = 0
        wordEndFromRange = 0
        carriedTargets = []
        carriedByVad = false
        lateResults = 0
        utteranceStart = nil
        bodyFinalizedThrough = nil
        finalizationTrimmedThrough = nil
        finalizationTrimLogged = false
        idleTrimLogged = false
        bodyPieces = []
        lostBodyWordEnd = nil
    }

    // lock の中で呼ぶ。渡し直した区間について、新しい解析器を終えた（または止めた）時点の比較を返し、区間を消す。
    private func takeCarriedReport(_ when: String) -> String? {
        guard let carried else { return nil }
        self.carried = nil
        let overlapping = carried.newWords.filter { word in carried.oldWords.contains { $0.overlaps(word) } }.count
        return "渡し直した区間 \(Self.seconds(carried.start))〜\(Self.seconds(carried.end)) 秒（\(when)）: 新しい解析器 語 \(carried.newWords.count) 件・文字 \(carried.newChars)、前の解析器 語 \(carried.oldWords.count) 件・文字 \(carried.oldChars)、時刻の重なる語 \(overlapping) 件"
    }

    // lock の中で呼ぶ。いまの発話の長さ（本文用の確定の、最初の語の始まりから最後の語の終わりまで）。本文用の確定が無ければ nil。
    private var speechSeconds: Double? {
        guard let start = utteranceStart, let end = bodyWordEnd else { return nil }
        return end - start
    }

    private static func speechNote(_ speech: Double?) -> String {
        speech.map { "\(seconds($0)) 秒" } ?? "なし"
    }

    // lock の中で呼ぶ。いまの発話の最後の語の終わり。語がまだ無ければ nil。
    private var lastWordEnd: Double? {
        [displayFinalWordEnd, volatileWordEnd, bodyWordEnd].compactMap { $0 }.max()
    }

    // 結果の最後の語の終わりと、発話の始まりの候補。audioTimeRange の run があればその end の最大、無ければ
    // Result.range.end（文字が空でない結果だけ。文書の text: 空の文字列は「no recognizable speech」）。volatile の結果に
    // audioTimeRange が付くかは文書にもサンプルにも無い（サンプルが時刻を読むのは確定の文だけ）ので、両方を用意して、どちらを
    // 使ったかを数える。range.end が語のあとの無音まで含む場合は、無音を短く数えるので、外れる向きは区切りが遅れる側で、
    // 早く区切る側ではない（仮説。文書の range は「The audio input range that this result applies to」とだけ書く）。
    // lock の中で呼ぶ。
    private func wordSpan(_ piece: TranscriptPiece) -> (start: Double, end: Double)? {
        if let first = piece.words.map(\.lowerBound).min(), let last = piece.words.map(\.upperBound).max() {
            wordEndFromAttribute += 1
            return (first, last)
        }
        guard !piece.text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return nil }
        wordEndFromRange += 1
        return (piece.start, piece.end)
    }

    // 本文用の確定の最初の語なら、始まりを覚え、直前の区切りから quickNextUtteranceSeconds 以内なら、その間を返す（区切りが
    // 早すぎた形の目印）。lock の中で呼ぶ。
    private func noteUtteranceStart(_ start: Double) -> String? {
        guard utteranceStart == nil else { return nil }
        utteranceStart = start
        guard let turnAt = lastTurnAt else { return nil }
        lastTurnAt = nil
        let sinceTurn = start - turnAt
        guard sinceTurn <= Self.quickNextUtteranceSeconds else { return nil }
        quickNextUtterances += 1
        return "区切ってから \(Self.seconds(sinceTurn)) 秒で次の発話が始まった（前の発話の最後の語の終わりから \(Self.seconds(start - lastTurnWordEnd)) 秒。起動してから \(quickNextUtterances) 回目）"
    }

    // carry のあとの、最初の語のある結果なら、待った秒の行を返す。lock の中で呼ぶ。
    private func noteFirstResultAfterCarry() -> String? {
        guard let carriedAt else { return nil }
        self.carriedAt = nil
        return "carry のあと、新しい解析器が最初の結果を出した: carry の位置 \(Self.seconds(carriedAt)) 秒から \(Self.seconds(timeline.position - carriedAt)) 秒"
    }

    // 観測（Item 46）。結果を受け取るたびに、使うかどうかの判断の前に 1 行出す。文字は出さず、文字数だけにする。
    private func observeResult(_ piece: TranscriptPiece, module: String) {
        positionLock.lock()
        observeResultSeq += 1
        let seq = observeResultSeq
        positionLock.unlock()
        let first = piece.words.map(\.lowerBound).min()
        let last = piece.words.map(\.upperBound).max()
        let words = piece.words.map { "\(Self.seconds($0.lowerBound))-\(Self.seconds($0.upperBound))" }
        let size = Self.observeWordsPerLine
        let head = words.prefix(size).joined(separator: " ")
        let more = words.count > size ? "（\(size) 件まで。続きは obsWords #\(seq)）" : ""
        emit("obsResult", "#\(seq) \(module) isFinal=\(piece.isFinal) range \(Self.seconds(piece.start))〜\(Self.seconds(piece.end)) 秒、"
            + "語 \(piece.words.count) 件（最初の語の始まり \(first.map(Self.seconds) ?? "なし")、最後の語の終わり \(last.map(Self.seconds) ?? "なし")）、"
            + "\(piece.text.count) 文字、resultsFinalizationTime \(Self.seconds(piece.finalizedThrough)) 秒、語ごとの始まり-終わり: \(head.isEmpty ? "なし" : head)\(more)")
        var index = size
        while index < words.count {
            let end = min(index + size, words.count)
            emit("obsWords", "#\(seq) \(index + 1)〜\(end) 件目: \(words[index..<end].joined(separator: " "))")
            index = end
        }
    }

    // 表示用の module の結果。画面の途中経過と、割り込み（partial）にだけ使い、LLM に送る本文には入れない。
    private func receiveDisplay(_ piece: TranscriptPiece, from source: SpeechPipeline?) {
        observeResult(piece, module: "表示用")
        lock.lock()
        // 手放した解析器の遅れた結果を、いまの発話に混ぜない。
        guard let source, source === pipeline || source === finishingPipeline else {
            lock.unlock()
            return
        }
        guard listening else {
            lock.unlock()
            return
        }
        guard piece.end > boundary else {
            lateResults += 1
            lock.unlock()
            return
        }
        var carryNote: String?
        let span = wordSpan(piece)
        if span != nil {
            carryNote = noteFirstResultAfterCarry()
        }
        if piece.isFinal {
            displayFinal += piece.text
            displayVolatile = ""
            if let span {
                displayFinalWordEnd = max(displayFinalWordEnd ?? span.end, span.end)
            }
            volatileWordEnd = nil
        } else {
            displayVolatile = piece.text
            volatileWordEnd = span?.end
        }
        let shown = (displayFinal + displayVolatile).trimmingCharacters(in: .whitespacesAndNewlines)
        let changed = shown != shownText
        shownText = shown
        displayRangeEnd = piece.end
        let rangeEnd = displayRangeEnd
        lock.unlock()
        if let carryNote {
            emit("turnInfo", carryNote)
        }
        if changed {
            emit(NativeEvent(kind: "partial", text: shown, heardEnd: rangeEnd))
        }
    }

    // 本文用の module の結果（確定だけ）。区切ったときに、いまの発話の分をつないで 1 回送る。
    private func receiveBody(_ piece: TranscriptPiece, from source: SpeechPipeline?) {
        observeResult(piece, module: "本文用")
        lock.lock()
        // 無音の間に resultsFinalizationTime が進むか（文字数 0 の結果が届くか）は、文書に書かれていないので、本文用の結果を
        // 受け取るたびに 1 行出して、実機のログで確認する。文字は出さない。
        let received = "resultsFinalizationTime \(Self.seconds(piece.finalizedThrough)) 秒、range \(Self.seconds(piece.start))〜\(Self.seconds(piece.end)) 秒、\(piece.text.count) 文字、受け取った時点の位置 \(Self.seconds(timeline.position)) 秒"
        // 手放した解析器の遅れた結果を、いまの発話に混ぜない。
        guard let source, source === pipeline || source === finishingPipeline else {
            lock.unlock()
            emit("bodyResult", "\(received)（手放した解析器の結果なので使わない）")
            return
        }
        guard listening else {
            lock.unlock()
            emit("bodyResult", "\(received)（聞き取りを止めているので使わない）")
            return
        }
        guard piece.end > boundary else {
            lateResults += 1
            lock.unlock()
            emit("bodyResult", "\(received)（前に区切った範囲なので使わない）")
            return
        }
        // 文書（SpeechModuleResult.resultsFinalizationTime）の約束は、その結果を出した module だけに当てはまる。そのため、
        // 本文用の module が結果ストリームに出した値だけを使う（表示用の値や volatileRange では代えない）。
        bodyFinalizedThrough = max(bodyFinalizedThrough ?? piece.finalizedThrough, piece.finalizedThrough)
        var startNote: String?
        var carryNote: String?
        if let span = wordSpan(piece) {
            startNote = noteUtteranceStart(span.start)
            carryNote = noteFirstResultAfterCarry()
            let base = bodyTexts.joined().count
            bodyTexts.append(piece.text)
            bodyWords += piece.words
            bodyConfidences += piece.confidences
            bodyWordOffsets += piece.wordOffsets.map { $0 + base }
            bodyWordEnd = max(bodyWordEnd ?? span.end, span.end)
            bodyPieces.append((piece.start, piece.end, piece.text.count))
            if let interval = carried, piece.end > interval.start, piece.start < interval.end {
                let inside = piece.words.filter { $0.upperBound > interval.start && $0.lowerBound < interval.end }
                carried?.newWords += inside
                carried?.newChars += piece.text.count
            }
        }
        lock.unlock()
        emit("bodyResult", received)
        if let startNote {
            emit("turnInfo", startNote)
        }
        if let carryNote {
            emit("turnInfo", carryNote)
        }
    }

    // 話し終えたかの候補を見る。250ms ごとに呼ぶ。SpeechTranscriber も SpeechDetector も話し終えたことを知らせない
    // （文書の SpeechDetector.Result: 「currently only support error handling from the VAD model」、results: 「will otherwise
    // remain empty」）ので、解析器の時間軸の上で、最後の語の終わりから silenceSeconds の無音を候補にする。silenceSeconds は
    // ChatdollKit の AIAvatar が会話の状態ごとに渡す、録音を止める無音の秒（SrdSpeech_SetTurnConfig）。結果が届いた
    // 時刻で測らないのは、認識の遅れを無音と取り違えて、話の途中で区切るため（ビルド 348〜368 の Sentry のログで、
    // 区切り 43 回のうち確定が先に届いたのは 4 回）。候補になったら、その位置で解析器を終えて（finishTurn）、結果の列が
    // 終わるのを待つ。
    private func checkTurn() {
        // VAD が発話を検出している間（発話区間の途中と、最短の無音を数えている間）は、結果の遅れで無音に見えても区切らない。
        // VAD を作れなかった場合は false のままなので、VAD を追加する前と同じく区切る。lock と vadLock を同時に取らないよう、先に読む。
        vadLock.lock()
        let vadSpeaking = vad != nil && self.vadSpeaking
        let vadStarts = self.vadStarts
        let fineStarts = self.fineStarts
        let fineQuiet = !fineAccepted
        let fineEnd = self.fineEnd
        let maybeVoiceEnd = self.maybeVoiceEnd
        let faintVoiceEnd = self.faintVoiceEnd
        let aboveMusicEnd = self.aboveMusicEnd
        let steadyEnd = self.steadyEnd
        let exceededEnd = self.exceededEnd
        let othersSpeaking = self.othersSpeaking
        let user = userAmongVoices
        let outsideNow = othersLoudness
        let inMusic = musicLevel.audible
        let musicMeasured = musicLevel.measured
        // vad の区間の終わりで区切るのを待っている間は、observeVad が区切る。
        let pending = pendingEnd != nil
        vadLock.unlock()
        sendCarriedBeforeReply()
        let heardBeforeReply = wordEndBeforeReply(vadStarts: vadStarts, fineStarts: fineStarts)
        lock.lock()
        let duringReply = replyPlayingSince != nil
        // 返答の音声が鳴っている間は、SpeechAnalyzer に音声を渡していないので、再生の前に話し終えた文だけを判断する。
        guard let pipeline, listening, !switching, !restarting, let silence = silenceSeconds, let wordEnd = lastWordEnd,
              !duringReply || wordEnd == heardBeforeReply, let targetFrame = pipelineFedEnd else {
            lock.unlock()
            return
        }
        let fed = timeline.seconds(targetFrame)
        // 再生中は、渡し終えた位置が進まないので、受け取った位置までを無音とみなす。
        let target = duringReply ? timeline.position : fed
        let unfed = timeline.seconds(timeline.framePosition - targetFrame)
        let withheldGap = duringReply ? 0 : withheldSeconds(from: wordEnd, to: target)
        // 観測（Item 46）。判定に使った値を、lock の中では値だけ取り、文字列は lock の外で作る。
        let ends = (displayFinal: displayFinalWordEnd, volatile: volatileWordEnd, body: bodyWordEnd)
        let detections = countDetections(vadStarts)
        let fineDetections = countDetections(fineStarts)
        let onlyFine = detections == 0 && fineDetections > 0 && fineQuiet && voiceIsClear()
        // ほかの声が続いている間は、小さい音まで数える aboveMusicEnd では無音にならないので、exceededEnd でも判断する。carry のあとの待ちに
        // 使わないのは、carry から 1 秒ほどは語が届かず、話の途中で区切るため。
        let quietAmongVoices = othersSpeaking && target - exceededEnd >= Self.aboveMusicQuietSeconds
        // 音楽の音量を測り終えるまで待たせないのは、分かれる回数は減るが、返事が平均で約 0.06 秒遅くなるため（シミュレーション）。
        let voiceEnded = inMusic ? !musicMeasured || quietAmongVoices || target - aboveMusicEnd >= Self.aboveMusicQuietSeconds
            : target - maybeVoiceEnd >= Self.maybeQuietSeconds
        // ほかの声より大きかった利用者の声が、終わったとみなせるか。
        let unheard = user.map {
            $0.peakEnd - wordEnd >= Self.unheardSeconds && loudness(from: target - Self.belowPeakSeconds, to: target) > outsideNow - Self.belowOthersDb
        } ?? false
        let endedAmongVoices = target - (user?.peakEnd ?? .infinity) >= (unheard ? Self.unheardQuietSeconds : Self.belowPeakSeconds)
            && target - wordEnd - withheldGap >= Self.silenceWithoutVadSeconds
        // fineVad がまだ発話区間の中なら、小さい語も利用者の声の可能性があるので、carry するかを語の大きさで判断しない。
        let wordUser = endedAmongVoices || fineQuiet ? user : nil
        let threshold = endedAmongVoices ? Self.silenceWithoutVadSeconds : detections > 0 ? silence
            : max(silence, onlyFine && voiceEnded ? Self.silenceWithFineSeconds : Self.silenceWithoutVadSeconds)
        // fineEnd だけで無音とみなさないのは、小さい声を fineVad が検出しないことがあるため。返答のエコーが届く間は、検出しても fineAccepted にしない。
        // 音楽が鳴っている間に faintVoiceEnd を使わないのは、fineAccepted にならない小さい声と、音楽への反応を、分けられないため。
        // aboveMusicEnd だけで決めないのは、音楽より小さい声の文が途中で分かれる回数が増えるため（シミュレーション）。
        let quietAfterCarry = inMusic
            ? target - aboveMusicEnd >= Self.aboveMusicQuietSeconds && isClearlyQuiet(at: target, steadyEnd: steadyEnd)
            : target - faintVoiceEnd >= Self.faintQuietSeconds
        let quiet = onlyFine && quietAfterCarry
            ? fineEnd.map { min(target - $0, target - wordEnd - withheldGap) } ?? 0 : 0
        // VAD の区切りの carry は、話し終えていることのほうが多いので、音楽よりはっきり大きい音が無ければ、最初の結果を待たない。ほかの声が続いている間に
        // 使わないのは、ほかの声の語の carry が増え、話の途中でも区切るため。
        let endedAfterVad = carriedByVad && user == nil && fineQuiet
            && (inMusic ? target - exceededEnd >= Self.endedAfterVadSeconds : target - faintVoiceEnd >= Self.faintQuietSeconds)
        let awaiting = !endedAfterVad && quiet < Self.silenceWithoutVadSeconds && carriedAt.map { target - $0 < Self.firstResultAfterCarrySeconds } ?? false
        let values = (silence: silence, threshold: threshold, detections: detections, fine: fineDetections, awaiting: awaiting, withheld: withheldGap, ended: endedAmongVoices)
        guard target - wordEnd - withheldGap >= threshold, endedAmongVoices || !vadSpeaking && !pending, !awaiting, targetFrame > 0 else {
            lock.unlock()
            emit("obsCheck", Self.observeCheck(target: target, wordEnd: wordEnd, ends: ends, values: values, vadSpeaking: vadSpeaking, met: false))
            return
        }
        // 再生中に carry すると、再生が終わるまで送れない（finishTurnByVad と同じ）。
        let mayCarry = !duringReply && self.mayCarry(user, inMusic: inMusic)
        // finishTurn と chooseAfterLost は、無音を fed まで数える。数えない分を引かないと、解析器を失ったときに、送らずに作り直し続ける。
        let compared = max(0, threshold - (target - fed))
        let begun = beginFinishing(pipeline, target: fed, compared: compared, vadEnd: nil)
        let measured = target - wordEnd - withheldGap
        lock.unlock()
        emit("obsCheck", Self.observeCheck(target: target, wordEnd: wordEnd, ends: ends, values: values, vadSpeaking: vadSpeaking, met: true))
        // 区切りの位置を、変換し終えた位置（framePosition）ではなく、いまの解析器に渡し終えた位置にするのは、
        // finalizeAndFinishThroughEndOfInput() が確定させる範囲（閉じた入力の終わり）と一致させるため。
        emit("turnInfo", "checkTurn が成り立ったので、finalizeAndFinishThroughEndOfInput() を呼ぶ\(duringReply ? "（返答の再生の前に話し終えた文）" : ""): 区切りの位置 \(Self.seconds(fed)) 秒、最後の語の終わりから \(Self.seconds(measured)) 秒の無音、変換し終えた位置との差 \(Self.seconds(unfed)) 秒")
        Task { await finishTurn(pipeline, target: fed, silence: silence, compared: compared, minSpeech: begun.minSpeech, generation: begun.generation, vadEnd: nil, mayCarry: mayCarry, user: wordUser) }
    }

    // 返答の再生の直前に話し終え、VAD が 1 回も開始を返していない文なら、最後の語の終わりを返す。送らないと、再生が終わるまで待つため。
    // VAD が開始を返した文を含めないのは、finishTurnByVad が再生中も区切るため。fineVad の開始を再生の前だけ数えるのは、再生中は返答のエコーを
    // 検出するため。物音の文を送ると返答が止まるので、返答の再生の前に終わった speech の結果が無い文も送らない。SrdSound の lock と同時に取らないよう、checkTurn の lock の外で呼ぶ。
    private func wordEndBeforeReply(vadStarts: [Double], fineStarts: [Double]) -> Double? {
        lock.lock()
        guard replyPlayingSince != nil, interjection == nil, !bargeInFeeding, let wordEnd = lastWordEnd, wordEnd <= replyStartPosition,
              timeline.position - wordEnd >= Self.silenceDuringReplySeconds, countDetections(vadStarts) == 0,
              countDetections(fineStarts.filter { $0 < replyStartPosition }) == 0 else {
            lock.unlock()
            return nil
        }
        let start = utteranceStart ?? wordEnd - Self.heardBeforeReplySeconds
        let replyStart = replyStartPosition
        lock.unlock()
        // 声があったことを確かめる判断なので、文の全体の結果はそろわなくてよい。
        guard let speech = sound.maxSpeech(from: start, to: wordEnd, endedBy: replyStart), speech >= Self.noiseConfidence else { return nil }
        return wordEnd
    }

    // VAD の区間の終わりで carry したあとに返答の再生が始まったら、確定した文を送る。checkTurn は、VAD が検出した文を再生中に判断しないので、送らないと再生が終わるまで
    // 待つため。解析器は終えない。まだ確定していない音声の結果は、次の発話になる（carry せずに区切った場合と同じ）。
    // 返答を待つ間の一言では送らない。一言は短く、終われば checkTurn が判断するため。
    private func sendCarriedBeforeReply() {
        lock.lock()
        guard carriedByVad, listening, replyPlayingSince != nil, interjection == nil, !switching, !restarting, let target = carriedTargets.last, let wordEnd = bodyWordEnd else {
            lock.unlock()
            return
        }
        let text = bodyTexts.joined().trimmingCharacters(in: .whitespacesAndNewlines)
        let runs = bodyRuns()
        let speech = speechSeconds
        let sends = !text.isEmpty && (speech ?? 0) >= minSpeechSeconds
        let carries = carriedTargets.count
        if sends {
            lastTurnAt = target
            lastTurnWordEnd = wordEnd
        }
        lastFinishTarget = target
        // 新しい解析器で本文用の確定だけが先に届いていても、同じ範囲の表示用の確定を、次の発話の表示に入れない。
        let finalized = bodyPieces.map(\.end).filter { $0 > target }.max() ?? wordEnd
        resetUtterance(boundary: max(boundary, wordEnd, finalized))
        lock.unlock()
        emit("partial", "")
        emit("turnInfo", "carry したあとに返答の再生が始まったので、確定した文を\(sends ? "送る" : "送らない")。carry \(carries) 回、最後の carry の位置 \(Self.seconds(target)) 秒、"
            + "最後の語の終わり \(Self.seconds(wordEnd)) 秒、発話の長さ \(Self.speechNote(speech))、確定 \(text.count) 文字")
        if sends {
            emit(NativeEvent(kind: "turn", text: text, runs: runs))
        }
    }

    // lock の中で呼ぶ。ここから後の音声は、次の解析器に渡すまで pending にためる（feed）。
    private func beginFinishing(_ pipeline: SpeechPipeline, target: Double, compared: Double, vadEnd: Double?) -> (generation: Int, minSpeech: Double) {
        self.pipeline = nil
        switching = true
        finishingPipeline = pipeline
        finishingSince = ProcessInfo.processInfo.systemUptime
        finishingGeneration = generation
        lastStallLogSecond = 0
        lastStallWhat = nil
        finishTargetBefore = lastFinishTarget
        lastFinishTarget = target
        finishingCompared = compared
        finishingMinSpeech = minSpeechSeconds
        finishingVadEnd = vadEnd
        return (generation, minSpeechSeconds)
    }

    // VAD が発話区間の終わりを返したら、その時点まで渡した音声で解析器を終える。区切る位置と、次の
    // 解析器に渡し直す音声は、checkTurn で区切る場合と同じにする。前に区切りを始めた位置より前に終わった区間では区切らない
    // （同じ発話を、checkTurn と VAD で 2 回区切らないため）。
    // 音楽かほかの声が続いている間は、利用者が話していても VAD の区間が終わることがあるので、続きの語が見つかれば carry する。語の音量で
    // 利用者の語かを判断しない（finishTurn に user を渡さない）のは、利用者の声が小さくなったときに、VAD の区間が終わることが多いため（シミュレーション）。
    private func finishTurnByVad(segmentEnd: Double, user: UserVoice?, inMusic: Bool) {
        lock.lock()
        // 区切りの位置は、返答の音声が鳴っているかによらず、いまの解析器に渡し終えた位置にする。鳴っているかで位置を
        // 選ぶと、feed が lock を外してからここに来るまでに setReplyPlaying(false) が入った場合に、渡していない位置で区切る
        // （ビルド 448 で、区切りで終えた解析器が戻らなかった。これが原因という仮説）。
        guard let pipeline, listening, !waitingForWakeWord, !switching, !restarting, let silence = silenceSeconds, segmentEnd > lastFinishTarget,
              let targetFrame = pipelineFedEnd, targetFrame > 0 else {
            lock.unlock()
            return
        }
        let target = timeline.seconds(targetFrame)
        let unfed = timeline.seconds(timeline.framePosition - targetFrame)
        // 返答の再生中は checkTurn が判断しないので、carry すると、再生が終わるまで送れない。
        let mayCarry = inMusic && replyPlayingSince == nil && self.mayCarry(user, inMusic: true)
        let begun = beginFinishing(pipeline, target: target, compared: silence, vadEnd: segmentEnd)
        lock.unlock()
        emit("turnInfo", "VAD が発話区間の終わり（\(Self.seconds(segmentEnd)) 秒）を返したので、finalizeAndFinishThroughEndOfInput() を呼ぶ: 区切りの位置 \(Self.seconds(target)) 秒、変換し終えた位置との差 \(Self.seconds(unfed)) 秒")
        Task { await finishTurn(pipeline, target: target, silence: silence, compared: silence, minSpeech: begun.minSpeech, generation: begun.generation, vadEnd: segmentEnd, mayCarry: mayCarry, user: nil) }
    }

    private static func observeCheck(target: Double, wordEnd: Double, ends: (displayFinal: Double?, volatile: Double?, body: Double?),
                                     values: (silence: Double, threshold: Double, detections: Int, fine: Int, awaiting: Bool, withheld: Double, ended: Bool), vadSpeaking: Bool, met: Bool) -> String {
        "位置 \(seconds(target)) 秒、最後の語の終わり \(seconds(wordEnd)) 秒（表示用の確定 \(ends.displayFinal.map(seconds) ?? "なし")、"
            + "表示用の volatile \(ends.volatile.map(seconds) ?? "なし")、本文用 \(ends.body.map(seconds) ?? "なし")）、"
            + "語の無い長さ \(seconds(target - wordEnd)) 秒（うち返答の音声で SpeechAnalyzer に渡さなかった \(seconds(values.withheld)) 秒）、ChatdollKit の無音 \(seconds(values.silence)) 秒、VAD が発話を検出中 \(vadSpeaking)、成り立った \(met)。"
            + "(b) の無音 \(seconds(values.threshold)) 秒（この発話で VAD が開始を返した回数 \(values.detections)、v6.3 は \(values.fine)）、carry したあと最初の結果を待っている \(values.awaiting)、ほかの声の中で利用者の声が終わった \(values.ended)"
    }

    // finalizeAndFinishThroughEndOfInput() と、結果を読む Task が戻らない間、1 秒ごとに 1 行出す。止まったことを、ログで
    // 分かるようにする。finishAbandonSeconds を過ぎたら、abandonStalledFinish が解析器を手放す。
    private func reportFinishStall() {
        lock.lock()
        guard let waiting = finishingPipeline?.waiting else {
            lock.unlock()
            return
        }
        // 待つものが替わると（finalizeAndFinishThroughEndOfInput() の戻り → 結果を読む Task の抜け）、経過の秒は 0 から数え直しになるので、
        // 出した秒も 0 に戻す。
        if waiting.what != lastStallWhat {
            lastStallWhat = waiting.what
            lastStallLogSecond = 0
        }
        let second = Int(waiting.seconds)
        guard second > lastStallLogSecond else {
            lock.unlock()
            return
        }
        lastStallLogSecond = second
        lock.unlock()
        emit("turnInfo", "\(waiting.what)。\(second) 秒")
    }

    // 区切りを始めてから finishAbandonSeconds たっても finish が戻らなければ、その解析器を手放し、新しい解析器で聞き取りを
    // 続ける。250ms ごとに呼ぶ。手放すたびに受け取った確定だけを送る方式にしないのは、確定していない語を破棄するため。
    // 聞き取りを切り替えていなければ、chooseAfterLost で「続ける」か「送って終える」かを選ぶ。
    // 区切りの finish を待っていない間は、同じ lock の中で、解析器を作る処理を監視する（superviseStart）。監視のために
    // lock を取る回数を増やさないため。
    private func abandonStalledFinish() {
        lock.lock()
        let now = ProcessInfo.processInfo.systemUptime
        guard let stalled = finishingPipeline, now - finishingSince >= Self.finishAbandonSeconds else {
            let supervised = finishingPipeline == nil ? superviseStart(now: now) : nil
            lock.unlock()
            supervised?()
            return
        }
        lock.unlock()
        // checkTurn と同じく、lock と vadLock を同時に取らないよう、lock の外で読む。手放さない 250ms ごとの呼び出しでは
        // vadLock を取らないよう、手放すと決まってから読み、lock を取り直したあとに、手放す解析器が同じかを見直す。
        vadLock.lock()
        let vadSpeaking = vad != nil && self.vadSpeaking
        vadLock.unlock()
        lock.lock()
        guard finishingPipeline === stalled else {
            lock.unlock()
            return
        }
        let waiting = stalled.waiting?.what ?? "finish が戻っていない"
        let elapsed = ProcessInfo.processInfo.systemUptime - finishingSince
        finishingPipeline = nil
        abandonedOutstanding += 1
        finishAbandonCount += 1
        let outstanding = abandonedOutstanding
        let carriedNote = takeCarriedReport("解析器を手放した")
        let target = lastFinishTarget
        // 保持を渡し直す処理（keepAfterLost）が retained を変える前に作る。
        let inputNote = lostInputNote(target: target, firstFed: stalled.firstFedSeconds)
        enum Lost { case stale, keep(headSeconds: Double, shown: String?, reason: String?), end(text: String, notSent: String?) }
        let lost: Lost
        if generation != finishingGeneration || !listening {
            lost = .stale
        } else {
            switch chooseAfterLost(vadSpeaking: vadSpeaking, target: target, compared: finishingCompared, vadEnd: finishingVadEnd) {
            case .keep(let reason):
                let kept = keepAfterLost(target: target)
                lost = .keep(headSeconds: kept.headSeconds, shown: kept.shown, reason: reason)
            case .end:
                // finishTurn の .failed で送る場合と同じく、保持を空にして渡し直さない。区切りを始めたあとの pending は残し、
                // 新しい解析器に渡す。送るかは、正常な区切りの .empty と .short と同じ規則で決める。
                let text = bodyTexts.joined().trimmingCharacters(in: .whitespacesAndNewlines)
                let speech = speechSeconds
                let detail = "発話の長さ \(Self.speechNote(speech))（ChatdollKit の最短 \(Self.seconds(finishingMinSpeech)) 秒）。確定 \(bodyTexts.count) 件 \(text.count) 文字"
                let notSent: String?
                if text.isEmpty {
                    notSent = "区切ったが確定の文字が無いので送らない（表示していた文字 \(shownText.count)）。前に解析器を失ってから本文用の確定が増えていない。\(detail)"
                } else if (speech ?? 0) < finishingMinSpeech {
                    notSent = "区切ったが、発話が ChatdollKit の最短に満たないので送らない。前に解析器を失ってから本文用の確定が増えていない。\(detail)"
                } else {
                    notSent = nil
                }
                retained = []
                headCount = 0
                resetUtterance(boundary: target)
                lost = .end(text: text, notSent: notSent)
            }
        }
        // 下の startPipeline を、監視（superviseStart）の対象にする。
        startWorkers = 1
        let round = beginStartWait(pipeline: nil, what: "1 つ目の試行の準備が始まっていない")
        lock.unlock()
        if let carriedNote {
            emit("turnInfo", carriedNote)
        }
        let abandoned = "区切りを始めてから \(Self.seconds(elapsed)) 秒たっても、\(waiting)ので、解析器を手放した。\(inputNote)。"
        let outstandingNote = "手放したまま戻っていない解析器 \(outstanding) 個"
        switch lost {
        case .stale:
            emit("turnInfo", abandoned + "区切りの途中で聞き取りを切り替えたので、渡し直さない。\(outstandingNote)")
        case .keep(let headSeconds, let shown, let reason):
            emit("turnInfo", abandoned + "新しい解析器に渡し直す音声 \(Self.seconds(headSeconds)) 秒。\(reason.map { "\($0)。" } ?? "")\(outstandingNote)")
            if let shown {
                emit("partial", shown)
            }
        case .end(let text, let notSent):
            emit("turnInfo", abandoned + "前に解析器を失ってから本文用の確定が増えていないので、"
                + (notSent == nil ? "受け取っていた確定を送る。" : "この発話を終える。") + outstandingNote)
            emit("partial", "")
            if let notSent {
                emit("turnInfo", notSent)
            } else {
                emit("turn", text)
            }
        }
        stalled.abandon("区切りの finish を手放した")
        // run のループで待たないのは、startPipeline が、解析器を作れない間 pipelineRetrySeconds ごとのリトライで戻らず、
        // その間エンジンの付け直しも止まるため。switching は startPipeline が false に戻すまで true のままなので、
        // replacePipeline と、手放した解析器の finishTurn は、もう 1 つの startPipeline を呼ばない。
        Task { await startPipeline(announce: false, round: round, worker: 1) }
    }

    // lock の中で呼ぶ。区切りの finish を手放したときに、止まった原因を調べるための値を返す。区切りの位置の直前で、返答の再生で
    // 渡さなかった区間の終わりと、そこから区切りの位置までに渡した音声（保持に残っている分）の秒と個数（区間を飛ばしたあと
    // 少しだけ渡して区切ると戻らない、という仮説の確認に使う）、この解析器に最初に渡した位置、連続して手放した回数、端末の状態。
    private func lostInputNote(target: Double, firstFed: Double?) -> String {
        let skipEnd = withheld.last { $0.end <= target }?.end
        let fromFrame = skipEnd.map { timeline.frame($0) } ?? 0
        let targetFrame = timeline.frame(target)
        let fed = retained.filter { $0.startFrame >= fromFrame && $0.startFrame + Int64($0.buffer.frameLength) <= targetFrame }
        let fedSeconds = timeline.seconds(fed.reduce(0) { $0 + Int64($1.buffer.frameLength) })
        return "返答の再生で渡さなかった直前の区間の終わり \(skipEnd.map { "\(Self.seconds($0)) 秒" } ?? "なし")、"
            + "そこから区切りの位置までに渡した音声（保持に残っている分） \(Self.seconds(fedSeconds)) 秒 \(fed.count) 個、"
            + "この解析器に最初に渡した位置 \(firstFed.map { "\(Self.seconds($0)) 秒" } ?? "なし")、渡し終えた位置 \(Self.seconds(target)) 秒、"
            + "連続して手放した回数 \(finishAbandonCount)、\(Self.deviceState())"
    }

    private enum LostChoice { case keep(String?), end }

    // lock の中で呼ぶ。区切りで解析器を失った（finish が例外を投げたか、手放した）ときに、発話を続けるか、受け取った確定を
    // 送って終えるかを選ぶ。前に「続ける」を選んでから bodyWordEnd が進んでいなければ送って終える。ただし、正常な区切りなら
    // 送らない場合（VAD が発話を検出している、.carry と同じ規則で無音が足りない）は、続ける。続ける理由を返す。
    private func chooseAfterLost(vadSpeaking: Bool, target: Double, compared threshold: Double, vadEnd: Double?) -> LostChoice {
        guard let saved = lostBodyWordEnd, saved == bodyWordEnd else { return .keep(nil) }
        let stalled = "前に解析器を失ってから本文用の確定が増えていないが、"
        if vadSpeaking {
            return .keep(stalled + "VAD が発話を検出しているので、送らずに続ける")
        }
        if vadEnd == nil, let wordEnd = lastWordEnd {
            let silence = target - wordEnd - withheldSeconds(from: wordEnd, to: target)
            if silence < threshold {
                return .keep(stalled + "最後の語の終わりから \(Self.seconds(silence)) 秒で、比べた無音 \(Self.seconds(threshold)) 秒に足りないので、送らずに続ける")
            }
        }
        return .end
    }

    // Item 36（設計書 4.2.1）。turn の text（bodyTexts.joined() の前後の空白を除いた文字列）の中の、確定の語ごとの文字の位置と start（秒）。
    // lock の中で呼ぶ。
    private func bodyRuns() -> String {
        let leading = bodyTexts.joined().prefix { $0.isWhitespace }.count
        return zip(bodyWordOffsets, bodyWords)
            .map { "\(max(0, $0 - leading)):\(String(format: "%.3f", $1.lowerBound))" }
            .joined(separator: ";")
    }

    // lock の中で呼ぶ。解析器を失った区切りで、発話を続ける。本文用の確定は残し、本文用で確定した最後の語が終わる位置より後の
    // 音声を、新しい解析器に渡し直す。渡し直す音声の秒と、出し直す表示の文（変わらなければ nil）を返す。
    private func keepAfterLost(target: Double) -> (headSeconds: Double, shown: String?) {
        lostBodyWordEnd = .some(bodyWordEnd)
        // 表示用の確定は、本文用の確定と同じ文にする。表示用の確定と volatile のうち、本文用で確定していない部分は、
        // 新しい解析器が、渡し直した音声から出し直す。
        displayFinal = bodyTexts.joined()
        displayVolatile = ""
        displayFinalWordEnd = bodyWordEnd
        volatileWordEnd = nil
        var shown: String?
        let text = displayFinal.trimmingCharacters(in: .whitespacesAndNewlines)
        if text != shownText {
            shownText = text
            shown = text
        }
        let head = bodyWordEnd.map { retainedTail(after: $0) } ?? retained
        if let first = head.first {
            let start = timeline.seconds(first.startFrame)
            let oldWords = bodyWords.filter { $0.upperBound > start && $0.lowerBound < target }
            let oldChars = bodyPieces.filter { $0.end > start && $0.start < target }.reduce(0) { $0 + $1.chars }
            carried = (start, target, oldWords, oldChars, [], 0)
            boundary = start
        }
        retained = head
        headCount = head.count
        pending = head + pending
        return (timeline.seconds(head.reduce(0) { $0 + Int64($1.buffer.frameLength) }), shown)
    }

    // lock の中で呼ぶ。retained のうち、seconds より後の音声。seconds を含むバッファーは、その位置で分けて後ろだけにする。
    // 丸ごと渡すと、前半の語尾（最大で 1 バッファー分）が新しい解析器にも渡り、後半の先頭に重複しうる。
    private func retainedTail(after seconds: Double) -> [(buffer: AVAudioPCMBuffer, startFrame: Int64)] {
        let frame = timeline.frame(seconds)
        var head: [(buffer: AVAudioPCMBuffer, startFrame: Int64)] = []
        for item in retained where item.startFrame + Int64(item.buffer.frameLength) > frame {
            guard item.startFrame < frame else {
                head.append(item)
                continue
            }
            if let tail = AnalyzerTimeline.tail(of: item.buffer, from: AVAudioFrameCount(frame - item.startFrame)) {
                head.append((tail, frame))
            }
        }
        return head
    }

    // 区切りの候補の位置で解析器を終え、結果の列が終わるのを待ってから区切る。2 つの結果の列が終わったことが、
    // target までの確定を全部読んだ合図になる（文書の finish(after:): the modules' result streams will have ended … the
    // application can read any results the modules have already published）。finishAbandonSeconds までに戻らなければ、
    // abandonStalledFinish が解析器を手放し、そちらで新しい解析器を作る。その場合、あとで戻っても何もしない。
    // 終わったら、次の発話のために新しい解析器を作る。silence と minSpeech は、候補にした時点の ChatdollKit の値。
    // ending は finish の中で解析器と module を解放するので、そのあとに作る新しい解析器と同時には持たない（手放した場合は、
    // 戻らない解析器を解放できないので、同時に持つ）。
    // vadEnd は、VAD が返した発話区間の終わり（VAD で区切ったとき）。VAD が音声で無音を確認しているので、音楽かほかの声が続いている間のほかは、carry の判断をしない。
    // 語が 1 つも無い区間（咳、物音）では、渡し直す起点を、最後の語の終わりから vadEnd に替える。区間が終わったあとの
    // 音声を、終えた解析器にだけ渡して破棄しないため。
    // mayCarry が false なら、確定させて続きの語が見つかっても carry しない。user があれば、利用者の声とみなせる語が続いているときだけ carry する。
    private func finishTurn(_ ending: SpeechPipeline, target: Double, silence chatdollKitSilence: Double, compared threshold: Double, minSpeech: Double, generation started: Int,
                            vadEnd: Double?, mayCarry: Bool, user: UserVoice?) async {
        let finishStarted = ProcessInfo.processInfo.systemUptime
        var failure: String?
        do {
            try await ending.finish { [weak self] line in self?.emit("turnInfo", line) }
        } catch {
            failure = "\(error)"
        }
        let finishSeconds = ProcessInfo.processInfo.systemUptime - finishStarted

        vadLock.lock()
        let vadStarts = self.vadStarts
        let fineStarts = self.fineStarts
        let others = (speaking: othersSpeaking, loudness: outsideLoudness.isEmpty ? nil : othersLoudness, peak: voicePeak, peakEnd: nearPeakEnd)
        let vadRuns = vad != nil
        vadLock.unlock()
        // 解析器を失ったときだけ、受け取った確定を送る前の確認（chooseAfterLost）に使う。
        var vadSpeaking = false
        if failure != nil {
            vadLock.lock()
            vadSpeaking = vad != nil && self.vadSpeaking
            vadLock.unlock()
        }
        // 次の解析器は、lock を取る前に作る（lock を持つ時間を延ばさない）。startingPipeline に入れて、準備が戻らないときに
        // 監視（superviseStart）が、止まっている処理を見分けられるようにする。
        let next = makePipeline()
        lock.lock()
        guard finishingPipeline === ending else {
            abandonedOutstanding -= 1
            let outstanding = abandonedOutstanding
            lock.unlock()
            emit("turnInfo", "手放した解析器の finish が、\(Self.seconds(finishSeconds)) 秒で\(failure.map { "失敗した: \($0)" } ?? "戻った")。何もしない。手放したまま戻っていない解析器 \(outstanding) 個")
            return
        }
        finishingPipeline = nil
        finishAbandonCount = 0
        startWorkers = 1
        let round = beginStartWait(pipeline: next, what: "")
        // 区切りの途中で聞き取りを切り替えた（ミュート、試し聞き）ら、setListening がいまの発話を消している。
        let stale = generation != started || !listening
        let rawSilence = target - (lastWordEnd ?? -Double.infinity)
        let silence = rawSilence - (lastWordEnd.map { withheldSeconds(from: $0, to: target) } ?? 0)
        let text = bodyTexts.joined().trimmingCharacters(in: .whitespacesAndNewlines)
        let runs = bodyRuns()
        let count = bodyTexts.count
        let words = bodyWords.sorted { $0.lowerBound < $1.lowerBound }
        var maxGap: Double?
        var longGaps = 0
        for (previous, next) in zip(words, words.dropFirst()) {
            let gap = next.lowerBound - previous.upperBound
            maxGap = max(maxGap ?? gap, gap)
            if gap >= Self.longGapSeconds { longGaps += 1 }
        }
        // 語の時刻が無い結果だけなら、利用者の語かを判断できないので、最後の語の終わりだけで決める。
        let wordsContinue = if let user, !words.isEmpty {
            words.contains { target - $0.upperBound - withheldSeconds(from: $0.upperBound, to: target) < threshold && isUserWord($0, user) }
        } else {
            silence < threshold
        }
        // 発話の長さは、本文用の確定の最初の語の始まりから最後の語の終わりまで。ChatdollKit の RecordingSession が最短と比べる
        // 長さ（録音の始まりから止めるまでの長さから、最後の無音を引いたもの）に当たる。
        let speech = speechSeconds
        var info = "区切った条件 \(vadEnd == nil ? "checkTurn" : "VAD")。finalizeAndFinishThroughEndOfInput() から結果の列の終わりまで \(Self.seconds(finishSeconds)) 秒。"
            + "最後の語の終わりから \(Self.seconds(silence)) 秒の無音（ChatdollKit の無音 \(Self.seconds(chatdollKitSilence)) 秒）。"
            + "発話の長さ \(Self.speechNote(speech))（ChatdollKit の最短 \(Self.seconds(minSpeech)) 秒）。"
            + "確定 \(count) 件 \(text.count) 文字。語と語の間の無音の最大 \(maxGap.map(Self.seconds) ?? "なし") 秒、"
            + "\(Self.seconds(Self.longGapSeconds)) 秒以上の間 \(longGaps) 回。"
            + "語の終わりの取り方: audioTimeRange \(wordEndFromAttribute) 件、Result.range \(wordEndFromRange) 件。"
            + "確定させたら無音が足りず、次の解析器につないだ回数 \(carriedTargets.count)（次の carry を許す \(mayCarry)）。前の区切りより前の範囲で破棄した結果 \(lateResults) 件。"
            + "比べた無音 \(Self.seconds(threshold)) 秒、この発話で VAD が開始を返した回数 \(countDetections(vadStarts))"
            + "（v6.2.1。v6.3 は \(countDetections(fineStarts))）。\(levelNote(words))。"
            + othersNote(words, speaking: others.speaking, loudness: others.loudness, peak: others.peak, peakEnd: others.peakEnd, target: target)
        let shownChars = shownText.count
        let undetected = vadRuns && countDetections(vadStarts) == 0 && countDetections(fineStarts) == 0
        let spoken = (start: utteranceStart, end: bodyWordEnd)
        let confidences = bodyConfidences
        // 終えた解析器が、前の区切りで渡し直した区間を解析した解析器なので、その区間の結果はここで出そろっている。
        let carriedNote = takeCarriedReport(stale ? "区切りの途中で聞き取りを切り替えた" : "解析器を終えた")
        enum Outcome { case stale, lost, failed, carry, empty, short, send }
        let outcome: Outcome
        var heldReason: String?
        if stale {
            outcome = .stale
        } else if failure != nil {
            switch chooseAfterLost(vadSpeaking: vadSpeaking, target: target, compared: threshold, vadEnd: vadEnd) {
            case .keep(let reason):
                outcome = .lost
                heldReason = reason
            case .end:
                outcome = .failed
            }
        } else if mayCarry, wordsContinue {
            outcome = .carry
        } else if text.isEmpty {
            outcome = .empty
        } else if (speech ?? 0) < minSpeech {
            outcome = .short
        } else {
            outcome = .send
        }
        var kept: (headSeconds: Double, shown: String?) = (0, nil)
        switch outcome {
        case .stale:
            break
        case .lost:
            kept = keepAfterLost(target: target)
        case .carry:
            // 解析器を終えて確定させたら、候補にした位置の手前に語があった（認識の遅れで無音に見えていた）。発話は
            // 終わっていないので送らず、受け取った確定を、次の解析器の結果とつなぐ。
            carriedTargets.append(target)
            boundary = target
            carriedAt = target
            // VAD の区間は利用者の語の途中でも終わるので、最後の語のあとの音声を、区切って送る場合と同じく渡し直す。
            if vadEnd != nil, let wordEnd = lastWordEnd {
                carriedByVad = true
                let head = retainedTail(after: wordEnd)
                if let first = head.first {
                    let start = timeline.seconds(first.startFrame)
                    let oldWords = bodyWords.filter { $0.upperBound > start && $0.lowerBound < target }
                    let oldChars = bodyPieces.filter { $0.end > start && $0.start < target }.reduce(0) { $0 + $1.chars }
                    carried = (start, target, oldWords, oldChars, [], 0)
                    boundary = start
                }
                retained = head
                headCount = head.count
                pending = head + pending
            }
            // 発話は区切れていないので、vad の区間の終わりが carry より前でも、finishTurnByVad で区切れるようにする。
            lastFinishTarget = finishTargetBefore
            // 終えた解析器の volatile は、もう置き換わらないので、表示の確定側に移す（次の解析器の volatile で、
            // 表示している文が消えないようにする）。
            displayFinal += displayVolatile
            displayVolatile = ""
            if let end = volatileWordEnd {
                displayFinalWordEnd = max(displayFinalWordEnd ?? end, end)
            }
            volatileWordEnd = nil
            info += "。保持している音声 \(Self.seconds(retainedSeconds)) 秒（\(vadEnd == nil ? "渡し直さない" : "渡し直す")）"
        case .failed, .empty, .short, .send:
            if outcome == .send {
                lastTurnAt = target
                lastTurnWordEnd = target - rawSilence
            }
            // 最後の語が終わったあとの音声を、新しい解析器に pending より先に渡し直す。新しい解析器の時刻 0 は、最後の語が
            // 終わる位置になり、SpeechPipeline.feed が結果の時刻に足すので、全体の時間軸との対応は変わらない。boundary も
            // その位置にして、渡し直した範囲の結果を受ける。古い解析器の結果は finish で読み終えているので、boundary を戻しても
            // 古い結果は入らない。失敗のときは、古い解析器がどこまで解析したか分からないので、渡し直さない。
            let retainedBefore = retainedSeconds
            var head: [(buffer: AVAudioPCMBuffer, startFrame: Int64)] = []
            if outcome != .failed, let wordEnd = lastWordEnd ?? vadEnd {
                head = retainedTail(after: wordEnd)
            }
            let trimmed = finalizationTrimmedThrough
            if let first = head.first {
                let start = timeline.seconds(first.startFrame)
                let oldWords = bodyWords.filter { $0.upperBound > start && $0.lowerBound < target }
                let oldChars = bodyPieces.filter { $0.end > start && $0.start < target }.reduce(0) { $0 + $1.chars }
                carried = (start, target, oldWords, oldChars, [], 0)
            }
            retained = head
            headCount = head.count
            pending = head + pending
            let headStart = head.first.map { timeline.seconds($0.startFrame) }
            info += "。保持していた音声 \(Self.seconds(retainedBefore)) 秒のうち、新しい解析器に渡し直す音声 \(Self.seconds(timeline.seconds(head.reduce(0) { $0 + Int64($1.buffer.frameLength) }))) 秒"
                + "（\(headStart.map { "\(Self.seconds($0)) 秒から" } ?? "なし")）。語が出る前に resultsFinalizationTime で保持を破棄した位置 \(trimmed.map { "\(Self.seconds($0)) 秒" } ?? "なし")"
            resetUtterance(boundary: headStart ?? target)
        }
        lock.unlock()

        if let carriedNote {
            emit("turnInfo", carriedNote)
        }
        switch outcome {
        case .stale:
            emit("turnInfo", "区切りの途中で聞き取りを切り替えたので、送らない。\(info)")
        case .lost:
            emit("error", "SpeechAnalyzer の finalizeAndFinishThroughEndOfInput() が失敗した: \(failure ?? "")")
            emit("turnInfo", "解析器を終えるのに失敗したので、送らずに、新しい解析器に渡し直す音声 \(Self.seconds(kept.headSeconds)) 秒。\(heldReason.map { "\($0)。" } ?? "")\(info)")
            if let shown = kept.shown {
                emit("partial", shown)
            }
        case .failed:
            emit("error", "SpeechAnalyzer の finalizeAndFinishThroughEndOfInput() が失敗した: \(failure ?? "")")
            emit("partial", "")
            let ended = "解析器を終えるのに失敗し、前に解析器を失ってから本文用の確定が増えていない"
            if text.isEmpty {
                emit("turnInfo", "区切ったが確定の文字が無いので送らない（表示していた文字 \(shownChars)）。\(ended)。\(info)")
            } else if (speech ?? 0) < minSpeech {
                emit("turnInfo", "区切ったが、発話が ChatdollKit の最短に満たないので送らない。\(ended)。\(info)")
            } else {
                emit("turnInfo", "\(ended)ので、受け取っていた確定を送る。\(info)")
                emit(NativeEvent(kind: "turn", text: text, runs: runs))
            }
        case .carry:
            emit("turnInfo", "解析器を終えて確定させたら、無音が ChatdollKit の値に足りなかったので、送らずに次の解析器の結果とつなぐ。\(info)")
        case .empty:
            // その範囲に認識できる音声が無かった、という SpeechTranscriber の結果のとおり。
            emit("partial", "")
            emit("turnInfo", "区切ったが確定の文字が無いので送らない（表示していた文字 \(shownChars)）。\(info)")
        case .short:
            // ChatdollKit の RecordingSession.StopRecording と同じく、最短に満たない発話は認識の結果として渡さない。
            emit("partial", "")
            emit("turnInfo", "区切ったが、発話が ChatdollKit の最短に満たないので送らない。\(info)")
        case .send:
            emit("partial", "")
            // 1 回だけ読む。疑いの有無と、ログに出す値が食い違わないようにする。
            var heard: Double?
            if let start = spoken.start, let end = spoken.end { heard = sound.maxSpeech(from: start, to: end) }
            let noise = isLikelyNoise(undetected: undetected, speech: heard)
            emit("turnInfo", "区切った: \(info)。物音から認識した疑い \(noise)。\(noiseNote(confidences, speech: heard, start: spoken.start, end: spoken.end))")
            emit(NativeEvent(kind: "turn", text: text, runs: runs, likelyNoise: noise))
        }
        await startPipeline(announce: false, round: round, worker: 1, first: next)
    }

    // 物音から認識した疑いがある文か。VAD が 1 回も開始を返さず、文の全体で speech の confidence が低い。
    // この値で文を破棄しないのは、実機のログ（2026-12-19 から 2027-01-02、VAD が 0 回の文 135 件）で、0.1 未満の 107 件のうち 55 件の前後
    // 60 秒に別の文があり、言い直した利用者の声が VAD に届いていない場合と区別できなかったため。
    private static let noiseConfidence = 0.1 // DeviceHealth.cs の SpeechConfidence と同じ値

    private func isLikelyNoise(undetected: Bool, speech: Double?) -> Bool {
        guard undetected, let speech else { return false }
        return speech < Self.noiseConfidence
    }

    // 物音から認識した疑いがある文を、利用者の小さい声と見分けられるかを、実機のログで調べるための値。
    private func noiseNote(_ confidences: [Double], speech: Double?, start: Double?, end: Double?) -> String {
        let confidence = confidences.isEmpty ? "なし"
            : "平均 \(Self.seconds(confidences.reduce(0, +) / Double(confidences.count)))、最小 \(Self.seconds(confidences.min() ?? 0))（\(confidences.count) 件）"
        guard let start, let end else { return "認識の確からしさ \(confidence)" }
        vadLock.lock()
        let voices = recentFine.filter { $0.at >= start && $0.at <= end + Self.vadChunkSeconds }.map(\.voice)
        vadLock.unlock()
        let share = { (on: (SrdFineVad.Voice) -> Bool) in Self.seconds(Double(voices.filter(on).count) * Self.vadChunkSeconds) }
        return "認識の確からしさ \(confidence)、speech の最大 \(speech.map { String(format: "%.3f", $0) } ?? "なし")、語の区間 \(Self.seconds(end - start)) 秒のうち、しきい値を下げた VAD が反応した秒: "
            + "v6.3 の 0.4 は \(share(\.steady))、0.25 は \(share(\.maybe))、0.2 は \(share(\.faint))、v6.2.1 の 0.2 は \(share(\.hinted))（判定 \(voices.count) 回）"
    }

    private static func peakDb(_ peak: Float) -> Int {
        Int((peak > 0 ? 20 * log10(peak) : -160).rounded())
    }

    private static func seconds(_ value: Double) -> String {
        String(format: "%.2f", value)
    }

    private static func describe(_ route: AVAudioSessionRouteDescription) -> String {
        "in=[\(route.inputs.map(\.portType.rawValue).joined(separator: ","))] out=[\(route.outputs.map(\.portType.rawValue).joined(separator: ","))]"
    }

    private static func describe(_ session: AVAudioSession) -> String {
        let inputs = session.currentRoute.inputs.map(\.portType.rawValue).joined(separator: ",")
        let outputs = session.currentRoute.outputs.map(\.portType.rawValue).joined(separator: ",")
        return "\(session.category.rawValue) \(session.mode.rawValue) \(Int(session.sampleRate))Hz inputAvailable=\(session.isInputAvailable) in=[\(inputs)] out=[\(outputs)]"
    }

    // Sentry のログの量を減らす（約 1 秒ごとの観測の行）。発話区間と返答の再生中は毎秒、それ以外は 10 秒に 1 件にする。
    // obsAec は、呼び出し側が force で毎秒出す行を決める。
    private let logThrottle = ObsLogThrottle()

    private func emit(_ kind: String, _ text: String) {
        if kind != "obsAec", ObsLogThrottle.kinds.contains(kind), !logThrottle.allow(kind, force: false) { return }
        emit(NativeEvent(kind: kind, text: text))
    }

    private func emit(_ original: NativeEvent) {
        var event = original
        event.swiftMs = ProcessInfo.processInfo.systemUptime * 1000
        positionLock.lock()
        event.position = fedPosition
        positionLock.unlock()
        let kind = event.kind
        let text = event.text
        switch kind {
        case "permission":
            Self.permissionLog.notice("\(text, privacy: .public)")
        case "level":
            Self.audioLog.debug("level: \(event.levelDb, privacy: .public) dB engineRunning=\(event.engineRunning, privacy: .public)")
        case "listening":
            Self.audioLog.notice("listening=\(event.listening, privacy: .public): \(text, privacy: .public)")
        case "engine":
            Self.audioLog.notice("engineRunning=\(event.engineRunning, privacy: .public): \(text, privacy: .public)")
        case "session", "format":
            Self.audioLog.notice("\(kind, privacy: .public): \(text, privacy: .public)")
        case "partial", "final", "turn":
            // 認識した文字は話した内容そのものなので、中身は private にし、長さだけを出す。
            Self.speechLog.notice("\(kind, privacy: .public): \(text.count, privacy: .public) chars \(text, privacy: .private)")
        case "error":
            Self.speechLog.error("\(text, privacy: .public)")
        default:
            Self.speechLog.notice("\(kind, privacy: .public): \(text, privacy: .public)")
        }
        guard let callback else { return }
        // C# のコールバックは、Unity のプレイヤーループが回っているメインスレッドからだけ呼ぶ。Swift のタスクの
        // スレッドから直接呼んでいたビルド 314 は、その経路（タスクのスレッドから C の文字列を渡して UnityFramework に
        // 入る所）で番地 0 を踏んで落ちていた。Unity の文書は、ほかのスレッドからの呼び出しを保証していない。
        guard let data = try? JSONEncoder().encode(event), let json = String(data: data, encoding: .utf8) else {
            Self.speechLog.error("出来事を JSON にできなかった: \(kind, privacy: .public)")
            return
        }
        DispatchQueue.main.async {
            json.withCString { callback($0) }
        }
    }
}


// 約 1 秒ごとの観測の行（obsLevel、obsVadTime、obsSoundTime、obsAec）を、発話区間と返答の再生中以外では 10 秒に 1 件にする。
// 種類ごとに前回出した時刻を持つ。複数のスレッドから呼ばれるので、NSLock で守る。
final class ObsLogThrottle: @unchecked Sendable {
    static let kinds: Set<String> = ["obsLevel", "obsVadTime", "obsSoundTime"]
    static let idleInterval: TimeInterval = 10

    private let lock = NSLock()
    private var active = false
    private var last: [String: TimeInterval] = [:]

    func setActive(_ value: Bool) {
        lock.lock()
        active = value
        lock.unlock()
    }

    func allow(_ kind: String, force: Bool, followsActivity: Bool = true) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        let now = ProcessInfo.processInfo.systemUptime
        guard !((followsActivity && active) || force), let previous = last[kind], now - previous < Self.idleInterval else {
            last[kind] = now
            return true
        }
        return false
    }
}
