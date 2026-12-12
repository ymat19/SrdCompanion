// 端末の画面の UI（iOS 26 以降、SwiftUI）。Unity は 3D だけを描き、操作部品・吹き出し・設定はここが iOS の標準部品で描く。
// Unity のビューの上に透明な UIHostingController を重ねる。Unity とは C 関数（srdc_ui_*）でやり取りする（Unity のメインスレッド = iOS のメインスレッドから呼ばれる）。
//
// 画面（Apple HIG、ChatGPT Voice / Gemini Live の作りに合わせる）
// ・操作は 2 つだけ: 下中央のマイクボタン（タップで消音。声の大きさで光る）と、右上の歯車（標準のシートで設定を開く）
// ・文字の状態表示は画面に置かない。つながらないときは左上に警告アイコンだけを出し、詳しくは設定シートに出す
// ・吹き出し: イメリスの返事は頭の横（ELF-MN1 に出しているときは中央の光の下）、利用者の声は右下。考え中は「…」の記号が動く
// ・ELF-MN1 に出しているとき: 端末には 3D を描かず、イメリスの声に合わせて脈打つ光を中央に出す
// 話した内容・返事はログに出さない。

import os
import SwiftUI
import UIKit

// MARK: 状態

enum SrdcConnection: Int32 { case connecting = 0, online = 1, offline = 2 }
enum SrdcCompanionState: Int32 { case idle = 0, listening = 1, thinking = 2, speaking = 3 }

@MainActor
@Observable
final class SrdcUIModel {
    static let shared = SrdcUIModel()

    var connection = SrdcConnection.connecting
    var companionState = SrdcCompanionState.idle
    var onElf = false
    /// 設定シートに出す接続の詳しい状態（画面には出さない）
    var statusDetail = ""

    var userText = ""
    var userFinal = false
    var userVisible = false

    var replyText = ""
    var replyThinking = false
    var replyVisible = false

    /// イメリスの頭の位置（画面全体に対する 0〜1、左上が原点）。端末の画面に描いていないときは nil
    var headAnchor: CGPoint?

    var inputLevel: Float = 0
    var outputLevel: Float = 0

    /// 利用者がマイクを切った（画面のマイクボタン）。Unity が毎フレーム srdc_ui_muted で読み、ChatdollKit のマイクを止める
    var muted = false

    var credits = ""
    var showSettings = false

    // 吹き出しが実際に描かれた位置（画面座標）。描かれていなければ .zero。e2e と診断が読む
    var userBubbleFrame = CGRect.zero
    var replyBubbleFrame = CGRect.zero

    var hearing: Bool { !muted && connection == .online && (companionState == .listening || inputLevel > 0.12) }
}

// MARK: 画面

struct SrdcRootView: View {
    @Bindable var model: SrdcUIModel
    @AppStorage("srdc.showBubbles") private var showBubbles = true
    @Environment(\.colorScheme) private var systemScheme

    var body: some View {
        GeometryReader { full in
            let size = full.size
            let safe = full.safeAreaInsets
            ZStack(alignment: .topLeading) {
                if model.onElf {
                    SrdcElfBackdrop(model: model, size: size)
                        .transition(.opacity)
                }

                if showBubbles && model.replyVisible {
                    SrdcReplyBubble(model: model, screen: size, safe: safe)
                        .transition(.opacity.combined(with: .scale(scale: 0.9, anchor: .topLeading)))
                }

                VStack(spacing: 0) {
                    topBar
                    Spacer(minLength: 0)
                    if showBubbles && model.userVisible && !model.userText.isEmpty {
                        SrdcUserBubble(model: model)
                            .frame(maxWidth: .infinity, alignment: .trailing)
                            .padding(.horizontal, 16)
                            .padding(.bottom, 12)
                            .transition(.opacity.combined(with: .move(edge: .bottom)))
                    }
                    SrdcMicButton(model: model)
                        .padding(.bottom, 12)
                }
                .padding(.top, safe.top)
                .padding(.bottom, safe.bottom)
                .padding(.leading, safe.leading)
                .padding(.trailing, safe.trailing)
                .frame(width: size.width, height: size.height)
            }
            // ELF-MN1 のときは背景が暗いので、部品も暗い見た目にそろえる
            .environment(\.colorScheme, model.onElf ? .dark : systemScheme)
            .frame(width: size.width, height: size.height)
            .animation(.smooth(duration: 0.25), value: model.replyVisible)
            .animation(.smooth(duration: 0.25), value: model.userVisible)
            .animation(.smooth(duration: 0.4), value: model.onElf)
        }
        .ignoresSafeArea()
        .sheet(isPresented: $model.showSettings) {
            SrdcSettingsView(model: model, showBubbles: $showBubbles)
                .presentationDetents([.medium, .large])
        }
        .onChange(of: showBubbles) { _, on in
            if !on {
                model.userBubbleFrame = .zero
                model.replyBubbleFrame = .zero
            }
        }
    }

    private var topBar: some View {
        HStack(spacing: 12) {
            if model.connection == .offline {
                Button { model.showSettings = true } label: {
                    Image(systemName: "wifi.exclamationmark")
                        .font(.system(size: 17, weight: .semibold))
                        .foregroundStyle(.orange)
                        .symbolEffect(.pulse, options: .repeating)
                        .frame(width: 44, height: 44)
                }
                .buttonStyle(.glass)
                .buttonBorderShape(.circle)
                .accessibilityLabel("サーバーにつながっていません")
                .accessibilityIdentifier("srdc.offline")
                .transition(.opacity)
            } else if model.onElf {
                Label("ELF-MN1", systemImage: "cube.transparent")
                    .font(.subheadline.weight(.semibold))
                    .padding(.horizontal, 14)
                    .frame(height: 36)
                    .glassEffect(.regular, in: .capsule)
                    .accessibilityLabel("ELF-MN1 に表示中")
                    .transition(.opacity)
            }
            Spacer()
            Button { model.showSettings = true } label: {
                Image(systemName: "gearshape.fill")
                    .font(.system(size: 18, weight: .semibold))
                    .frame(width: 44, height: 44)
            }
            .buttonStyle(.glass)
                .buttonBorderShape(.circle)
            .accessibilityLabel("設定")
        }
        .foregroundStyle(.primary)
        .padding(.horizontal, 16)
        .padding(.top, 8)
        .animation(.smooth, value: model.connection)
    }
}

/// マイク: タップで消音・解除。声を拾っている間は輪が声の大きさで光る。接続待ちの間は薄くする
struct SrdcMicButton: View {
    @Bindable var model: SrdcUIModel

    var body: some View {
        let level = CGFloat(model.muted ? 0 : min(1, model.inputLevel))
        let ready = model.connection == .online
        Button { model.muted.toggle() } label: {
            Image(systemName: model.muted ? "mic.slash.fill" : "mic.fill")
                .contentTransition(.symbolEffect(.replace))
                .font(.system(size: 26, weight: .semibold))
                .foregroundStyle(model.muted ? Color.red : (model.hearing ? Color.cyan : Color.primary))
                .frame(width: 72, height: 72)
        }
        .buttonStyle(.glass)
                .buttonBorderShape(.circle)
        .background {
            Circle()
                .stroke(Color.cyan.opacity(model.hearing ? 0.35 + 0.65 * Double(level) : 0), lineWidth: 4)
                .scaleEffect(1.1 + 0.18 * level)
                .blur(radius: 1 + 3 * level)
                .animation(.easeOut(duration: 0.12), value: level)
        }
        .opacity(ready || model.muted ? 1 : 0.55)
        .sensoryFeedback(.selection, trigger: model.muted)
        .accessibilityLabel(model.muted ? "マイクをオンにする" : "マイクをオフにする")
        .accessibilityIdentifier("srdc.mic")
    }
}

/// 利用者の吹き出し（右下）。認識の途中は薄く、確定で濃く
struct SrdcUserBubble: View {
    @Bindable var model: SrdcUIModel

    var body: some View {
        Text(model.userText)
            .font(.body)
            .foregroundStyle(.white)
            .lineLimit(4)
            .truncationMode(.head)
            .padding(.horizontal, 14)
            .padding(.vertical, 10)
            .background(Color.accentColor.opacity(model.userFinal ? 1 : 0.6),
                        in: UnevenRoundedRectangle(topLeadingRadius: 20, bottomLeadingRadius: 20, bottomTrailingRadius: 6, topTrailingRadius: 20))
            .frame(maxWidth: 300, alignment: .trailing)
            .onGeometryChange(for: CGRect.self) { $0.frame(in: .global) } action: { model.userBubbleFrame = $0 }
            .onDisappear { model.userBubbleFrame = .zero }
            .accessibilityLabel("あなた: \(model.userText)")
            .accessibilityIdentifier("srdc.userBubble")
    }
}

/// イメリスの吹き出し。端末に描いているときは頭の右横、ELF-MN1 のときは中央の光の下に置く。考え中は「…」の記号が動く
struct SrdcReplyBubble: View {
    @Bindable var model: SrdcUIModel
    let screen: CGSize
    let safe: EdgeInsets
    @State private var bubbleSize = CGSize.zero

    var body: some View {
        content
            .onGeometryChange(for: CGSize.self) { $0.size } action: { bubbleSize = $0 }
            .onGeometryChange(for: CGRect.self) { $0.frame(in: .global) } action: { model.replyBubbleFrame = $0 }
            .onDisappear { model.replyBubbleFrame = .zero }
            .offset(placement)
    }

    private var content: some View {
        Group {
            if model.replyText.isEmpty {
                Image(systemName: "ellipsis")
                    .font(.system(size: 22, weight: .bold))
                    .symbolEffect(.variableColor.iterative, options: .repeating, isActive: model.replyThinking)
                    .frame(height: 22)
                    .accessibilityLabel("考え中")
                    .accessibilityIdentifier("srdc.thinking")
            } else {
                Text(model.replyText)
                    .font(.body)
                    .lineLimit(6)
                    .truncationMode(.head)
                    .accessibilityLabel("イメリス: \(model.replyText)")
                    .accessibilityIdentifier("srdc.replyBubble")
            }
        }
        .foregroundStyle(Color(white: 0.1))
        .padding(.horizontal, 14)
        .padding(.vertical, 10)
        .background(Color.white.opacity(0.96), in: shape)
        .shadow(color: .black.opacity(0.15), radius: 8, y: 3)
        .frame(maxWidth: maxWidth, alignment: .leading)
        .fixedSize(horizontal: false, vertical: true)
    }

    private var maxWidth: CGFloat { model.onElf ? min(screen.width * 0.8, 420) : min(screen.width * 0.6, 360) }

    private var shape: UnevenRoundedRectangle {
        model.onElf
            ? UnevenRoundedRectangle(topLeadingRadius: 20, bottomLeadingRadius: 20, bottomTrailingRadius: 20, topTrailingRadius: 20)
            : UnevenRoundedRectangle(topLeadingRadius: 6, bottomLeadingRadius: 20, bottomTrailingRadius: 20, topTrailingRadius: 20)
    }

    private var placement: CGSize {
        let w = bubbleSize.width, h = bubbleSize.height
        let minX = safe.leading + 16, maxX = max(minX, screen.width - safe.trailing - 16 - w)
        let minY = safe.top + 64
        if model.onElf {
            // 中央の光（画面の高さの 34% の位置）の下
            let y = screen.height * 0.34 + SrdcElfBackdrop.orbSize(screen) * 0.5 + 28
            return CGSize(width: (screen.width - w) / 2, height: max(minY, y))
        }
        guard let head = model.headAnchor else { return CGSize(width: minX, height: minY) }
        // 顔にかからないよう、頭の中心から右へずらし、少し上に
        let x = head.x * screen.width + screen.width * 0.12
        let y = head.y * screen.height - h * 0.5 - 24
        let maxY = max(minY, screen.height * 0.5 - h)
        return CGSize(width: min(max(x, minX), maxX), height: min(max(y, minY), maxY))
    }
}

/// ELF-MN1 に出している間の端末の画面: 暗い背景と、イメリスの声に合わせて脈打つ光（考え中はゆっくり息をする）
struct SrdcElfBackdrop: View {
    @Bindable var model: SrdcUIModel
    let size: CGSize

    static func orbSize(_ screen: CGSize) -> CGFloat { min(screen.width, screen.height) * 0.42 }

    var body: some View {
        let orb = Self.orbSize(size)
        let level = CGFloat(min(1, model.outputLevel))
        let listening = model.hearing
        ZStack {
            RadialGradient(colors: [Color(red: 0.17, green: 0.14, blue: 0.31), Color(red: 0.07, green: 0.07, blue: 0.09)],
                           center: UnitPoint(x: 0.5, y: 0.34), startRadius: 0, endRadius: max(size.width, size.height) * 0.7)
            Circle()
                .fill(RadialGradient(colors: listening
                                        ? [Color(red: 0.75, green: 0.95, blue: 1), .cyan, Color(red: 0.03, green: 0.35, blue: 0.5)]
                                        : [Color(red: 0.77, green: 0.71, blue: 0.99), Color(red: 0.49, green: 0.23, blue: 0.93), Color(red: 0.3, green: 0.11, blue: 0.58)],
                                     center: UnitPoint(x: 0.4, y: 0.35), startRadius: 0, endRadius: orb * 0.6))
                .frame(width: orb, height: orb)
                .shadow(color: (listening ? Color.cyan : Color.purple).opacity(0.5 + 0.4 * Double(level)), radius: 30 + 30 * level)
                .scaleEffect(1 + 0.18 * level)
                .phaseAnimator([1.0, 1.06]) { view, phase in
                    view.scaleEffect(model.companionState == .thinking ? phase : 1)
                } animation: { _ in .easeInOut(duration: 0.9) }
                .animation(.easeOut(duration: 0.1), value: level)
                .animation(.smooth(duration: 0.3), value: listening)
                .position(x: size.width / 2, y: size.height * 0.34)
                .accessibilityHidden(true)
        }
        .frame(width: size.width, height: size.height)
        .ignoresSafeArea()
    }
}

// MARK: 設定シート

struct SrdcSettingsView: View {
    @Bindable var model: SrdcUIModel
    @Binding var showBubbles: Bool
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        NavigationStack {
            Form {
                Section("会話") {
                    Toggle(isOn: $showBubbles) { Label("吹き出しを表示", systemImage: "bubble.left.and.bubble.right") }
                    Toggle(isOn: Binding(get: { !model.muted }, set: { model.muted = !$0 })) { Label("マイク", systemImage: "mic") }
                }
                Section {
                    LabeledContent {
                        Text(connectionText).foregroundStyle(model.connection == .offline ? Color.orange : Color.secondary)
                    } label: { Label("サーバー", systemImage: "server.rack") }
                    LabeledContent {
                        Text(model.onElf ? "ELF-MN1" : "この端末")
                    } label: { Label("表示先", systemImage: model.onElf ? "cube.transparent" : "iphone") }
                } header: { Text("状態") } footer: {
                    if model.connection != .online && !model.statusDetail.isEmpty { Text(model.statusDetail) }
                }
                Section("このアプリについて") {
                    NavigationLink {
                        ScrollView {
                            Text(model.credits)
                                .font(.callout)
                                .frame(maxWidth: .infinity, alignment: .leading)
                                .padding()
                        }
                        .navigationTitle("クレジット")
                    } label: { Label("クレジット", systemImage: "info.circle") }
                    LabeledContent { Text(version) } label: { Label("バージョン", systemImage: "number") }
                }
            }
            .navigationTitle("設定")
            .navigationBarTitleDisplayMode(.inline)
            .toolbar {
                ToolbarItem(placement: .confirmationAction) {
                    Button("完了") { dismiss() }
                }
            }
        }
    }

    private var connectionText: String {
        switch model.connection {
        case .connecting: return "接続中"
        case .online: return "接続済み"
        case .offline: return "つながっていません"
        }
    }

    private var version: String {
        let info = Bundle.main.infoDictionary
        let short = info?["CFBundleShortVersionString"] as? String ?? "?"
        let build = info?["CFBundleVersion"] as? String ?? "?"
        return "\(short) (\(build))"
    }
}

// MARK: Unity のビューに重ねる

@MainActor
enum SrdcUIHost {
    static var controller: UIHostingController<SrdcRootView>?
    private static let log = Logger(subsystem: "com.ymat19.srdcompanion", category: "ui")

    /// 端末の画面（外部画面ではない方）の Unity のビューコントローラーに、透明な SwiftUI のビューを子として重ねる
    static func attach() {
        guard controller == nil else { return }
        let scenes = UIApplication.shared.connectedScenes.compactMap { $0 as? UIWindowScene }
        let appScene = scenes.first { $0.session.role == .windowApplication }
        guard let window = appScene?.windows.first(where: { $0.isKeyWindow }) ?? appScene?.windows.first,
              let root = window.rootViewController else {
            // Unity のウインドウがまだ無い: 少し待って試し直す
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.2) { attach() }
            return
        }
        let host = UIHostingController(rootView: SrdcRootView(model: .shared))
        host.view.backgroundColor = .clear
        host.view.frame = root.view.bounds
        host.view.autoresizingMask = [.flexibleWidth, .flexibleHeight]
        root.addChild(host)
        root.view.addSubview(host.view)
        host.didMove(toParent: root)
        controller = host
        log.info("ui attached")
    }
}

// MARK: Unity から呼ぶ C 関数（Unity のメインスレッド = iOS のメインスレッド）

private func onMain(_ body: @escaping @MainActor () -> Void) {
    if Thread.isMainThread {
        MainActor.assumeIsolated { body() }
    } else {
        Task { @MainActor in body() }
    }
}

private func utf8(_ bytes: UnsafePointer<UInt8>?, _ length: Int32) -> String {
    guard let bytes, length > 0 else { return "" }
    return String(decoding: UnsafeBufferPointer(start: bytes, count: Int(length)), as: UTF8.self)
}

@_cdecl("srdc_ui_attach")
public func srdc_ui_attach(_ credits: UnsafePointer<UInt8>?, _ length: Int32) {
    let text = utf8(credits, length)
    onMain {
        SrdcUIModel.shared.credits = text
        SrdcUIHost.attach()
    }
}

/// connection: SrdcConnection、state: SrdcCompanionState、onElf: 0/1
@_cdecl("srdc_ui_set_status")
public func srdc_ui_set_status(_ connection: Int32, _ state: Int32, _ onElf: Int32, _ detail: UnsafePointer<UInt8>?, _ length: Int32) {
    let text = utf8(detail, length)
    onMain {
        let m = SrdcUIModel.shared
        let c = SrdcConnection(rawValue: connection) ?? .connecting
        let s = SrdcCompanionState(rawValue: state) ?? .idle
        if m.connection != c { m.connection = c }
        if m.companionState != s { m.companionState = s }
        if m.onElf != (onElf != 0) { m.onElf = onElf != 0 }
        if m.statusDetail != text { m.statusDetail = text }
    }
}

/// 入力（マイク）と出力（イメリスの声）の大きさ 0〜1。毎フレーム呼ばれるので、見た目が変わらない小さな変化は捨てる
/// マイクボタンで切られているか（1/0）。Unity のメインスレッド（= iOS のメインスレッド）から呼ばれる
@_cdecl("srdc_ui_muted")
public func srdc_ui_muted() -> Int32 {
    MainActor.assumeIsolated { SrdcUIModel.shared.muted ? 1 : 0 }
}

@_cdecl("srdc_ui_set_levels")
public func srdc_ui_set_levels(_ input: Float, _ output: Float) {
    onMain {
        let m = SrdcUIModel.shared
        if abs(m.inputLevel - input) > 0.01 { m.inputLevel = input }
        if abs(m.outputLevel - output) > 0.01 { m.outputLevel = output }
    }
}

@_cdecl("srdc_ui_set_user")
public func srdc_ui_set_user(_ text: UnsafePointer<UInt8>?, _ length: Int32, _ final: Int32, _ visible: Int32) {
    let value = utf8(text, length)
    onMain {
        let m = SrdcUIModel.shared
        m.userText = value
        m.userFinal = final != 0
        m.userVisible = visible != 0
    }
}

@_cdecl("srdc_ui_set_reply")
public func srdc_ui_set_reply(_ text: UnsafePointer<UInt8>?, _ length: Int32, _ thinking: Int32, _ visible: Int32) {
    let value = utf8(text, length)
    onMain {
        let m = SrdcUIModel.shared
        m.replyText = value
        m.replyThinking = thinking != 0
        m.replyVisible = visible != 0
    }
}

/// 頭の位置（画面全体に対する 0〜1、左上が原点）。valid が 0 なら端末の画面に頭が無い
@_cdecl("srdc_ui_set_anchor")
public func srdc_ui_set_anchor(_ x: Float, _ y: Float, _ valid: Int32) {
    onMain {
        let m = SrdcUIModel.shared
        guard valid != 0 else {
            if m.headAnchor != nil { m.headAnchor = nil }
            return
        }
        let p = CGPoint(x: CGFloat(x), y: CGFloat(y))
        if let old = m.headAnchor, abs(old.x - p.x) < 0.002, abs(old.y - p.y) < 0.002 { return }
        m.headAnchor = p
    }
}

/// 吹き出しが画面に描かれているか（which: 0=利用者 1=イメリス）。描かれていれば 1 と画面上の位置（ポイント）と画面の大きさを返す
@_cdecl("srdc_ui_bubble_frame")
public func srdc_ui_bubble_frame(_ which: Int32, _ out: UnsafeMutablePointer<Float>?) -> Int32 {
    guard Thread.isMainThread, let out else { return 0 }
    return MainActor.assumeIsolated {
        let m = SrdcUIModel.shared
        let frame = which == 0 ? m.userBubbleFrame : m.replyBubbleFrame
        let screen = SrdcUIHost.controller?.view.bounds ?? .zero
        out[0] = Float(frame.minX); out[1] = Float(frame.minY)
        out[2] = Float(frame.width); out[3] = Float(frame.height)
        out[4] = Float(screen.width); out[5] = Float(screen.height)
        let visible = which == 0 ? m.userVisible : m.replyVisible
        let onScreen = frame.width > 1 && frame.height > 1 && frame.minX >= -1 && frame.minY >= -1
            && frame.maxX <= screen.width + 1 && frame.maxY <= screen.height + 1
        return visible && onScreen && SrdcUIHost.controller?.view.window != nil ? 1 : 0
    }
}
