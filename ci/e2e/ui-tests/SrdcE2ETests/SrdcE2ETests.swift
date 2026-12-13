// e2e（XCUITest）。シミュレータに入れた SrdCompanion を起動し、ホストのマイク（仮想オーディオデバイス BlackHole）から声で話しかけ、
// 返事が画面の吹き出し（SwiftUI）に出るまでを確かめる。声は ci/e2e/run.sh が出す: テストが WireMock の /e2e/speak に合図を送ると、
// run.sh が say で BlackHole に日本語を流す（シミュレータの入力はホストの既定の入力。BlackHole にしてある）。
// アプリはマイク → VAD → 端末内の音声認識（AppleSpeechListener）→ /chat の、利用者と同じ経路で受ける。
// ただしシミュレータ版のマイクは Unity 標準のもの（実機のエコー除去つきネイティブマイクは arm64 の実機専用のライブラリで、外している）。
// バックエンドは本物（backend/）で、その上流の LLM と TTS だけが WireMock（ci/e2e/wiremock）。
// /chat と /synthesize に届いたかは、テストの後に ci/e2e/run.sh が WireMock の記録で確かめる。
// 口の動きと声の聞こえ方は、ここでは確かめられない（XCUITest からは見えない）。
import XCTest

final class SrdcE2ETests: XCTestCase {
    static let bundleId = "com.ymat19.srdcompanion"
    // ci/e2e/wiremock/mappings/llm.json の返事（タグを除いたもの）
    static let expectedReply = "こんにちは、テストの返事だよ。"
    // SrdcUI.swift の SrdcConnection.online の読み上げ（マイクボタンの accessibilityValue）
    static let online = "つながっています"

    func testConversation() throws {
        let env = ProcessInfo.processInfo.environment
        let backend = try XCTUnwrap(env["SRDC_E2E_BACKEND_URL"], "SRDC_E2E_BACKEND_URL（TEST_RUNNER_ 付きで渡す）が無い")

        let app = XCUIApplication(bundleIdentifier: Self.bundleId)
        app.launchEnvironment["SRDC_E2E_BACKEND_URL"] = backend
        // アプリのエラーと例外（Sentry Unity SDK が送る）の送り先。ci/e2e/run.sh が WireMock の記録で 0 件かを見る
        app.launchEnvironment["SRDC_E2E_SENTRY_DSN"] = try XCTUnwrap(env["SRDC_E2E_SENTRY_DSN"], "SRDC_E2E_SENTRY_DSN（TEST_RUNNER_ 付きで渡す）が無い")
        app.launch()

        // 起動して、SwiftUI の画面（マイクボタン）が出る
        let mic = app.buttons["srdc.mic"]
        XCTAssertTrue(mic.waitForExistence(timeout: 90), "マイクボタンが出ない（起動していない）")
        attachScreenshot(app, "launched")
        // アバターが画面に描かれている（以前の e2e の check.py と同じ判定）
        assertAvatarDrawn(app.screenshot())

        // バックエンドにつながってから、声で話しかける（run.sh が合図を受けて BlackHole に声を流す）
        let connected = XCTNSPredicateExpectation(predicate: NSPredicate(format: "value == %@", Self.online), object: mic)
        XCTAssertEqual(XCTWaiter().wait(for: [connected], timeout: 60), .completed, "バックエンドにつながらない: \(String(describing: mic.value))")
        try speak(URL(string: try XCTUnwrap(env["SRDC_E2E_SPEAK_URL"], "SRDC_E2E_SPEAK_URL（TEST_RUNNER_ 付きで渡す）が無い"))!)

        // 声が文字になり、利用者の吹き出しに出る（ここで落ちれば、マイクか音声認識で止まっている）
        let heard = app.staticTexts["srdc.userBubble"]
        XCTAssertTrue(heard.waitForExistence(timeout: 60), "話しかけた声が文字にならない（利用者の吹き出しが出ない）")
        attachScreenshot(app, "heard")

        // 返事の吹き出しに WireMock の返事が出る
        let reply = app.staticTexts["srdc.replyBubble"]
        XCTAssertTrue(reply.waitForExistence(timeout: 90), "返事の吹き出しが出ない")
        let shown = NSPredicate(format: "label CONTAINS %@", Self.expectedReply)
        let ok = XCTNSPredicateExpectation(predicate: shown, object: reply)
        XCTAssertEqual(XCTWaiter().wait(for: [ok], timeout: 30), .completed, "返事の吹き出しの文が違う: \(reply.label)")
        // 声のためのタグは吹き出しに出ない
        XCTAssertFalse(reply.label.contains("[face:"), "吹き出しにタグが出ている: \(reply.label)")
        attachScreenshot(app, "replied")

        // 失敗の表示（つながらないアイコン）が出ていない
        XCTAssertFalse(app.buttons["srdc.offline"].exists, "サーバーにつながっていない表示が出ている")
    }

    /// run.sh に声を出す合図を送る（WireMock の /e2e/speak。run.sh は WireMock の記録でこれを待つ）
    private func speak(_ url: URL) throws {
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.timeoutInterval = 10
        let done = expectation(description: "speak")
        var status = 0
        URLSession.shared.dataTask(with: request) { _, response, _ in
            status = (response as? HTTPURLResponse)?.statusCode ?? 0
            done.fulfill()
        }.resume()
        wait(for: [done], timeout: 15)
        XCTAssertEqual(status, 200, "声を出す合図を送れない")
    }

    /// アバターが描かれているか。画面の左右の端（アバターのいない帯）の平均を背景とし、中央（上下 1/4 はマイク・吹き出しの UI なので除く）の
    /// 画素の背景との差が、平均 12 を超え、差 25 を超える画素が 1 割を超えれば描かれているとする（以前の ci/e2e/check.py の check_screenshot と同じ）
    private func assertAvatarDrawn(_ screenshot: XCUIScreenshot) {
        guard let cg = screenshot.image.cgImage else { return XCTFail("スクリーンショットを読めない") }
        let w = cg.width, h = cg.height
        var px = [UInt8](repeating: 0, count: w * h * 4)
        let drawn = px.withUnsafeMutableBytes { buffer -> Bool in
            guard let ctx = CGContext(data: buffer.baseAddress, width: w, height: h, bitsPerComponent: 8, bytesPerRow: w * 4,
                                      space: CGColorSpaceCreateDeviceRGB(), bitmapInfo: CGImageAlphaInfo.noneSkipLast.rawValue)
            else { return false }
            ctx.draw(cg, in: CGRect(x: 0, y: 0, width: w, height: h))
            return true
        }
        guard drawn else { return XCTFail("スクリーンショットを読めない") }
        func rgb(_ x: Int, _ y: Int) -> (Double, Double, Double) {
            let i = (y * w + x) * 4
            return (Double(px[i]), Double(px[i + 1]), Double(px[i + 2]))
        }
        var edge: [(Double, Double, Double)] = []
        for y in stride(from: h / 4, to: h * 3 / 4, by: 4) {
            for x in Array(stride(from: 0, to: w / 20, by: 2)) + Array(stride(from: w - w / 20, to: w, by: 2)) { edge.append(rgb(x, y)) }
        }
        let n = Double(edge.count)
        let bg = (edge.map { $0.0 }.reduce(0, +) / n, edge.map { $0.1 }.reduce(0, +) / n, edge.map { $0.2 }.reduce(0, +) / n)
        var diffs: [Double] = []
        for y in stride(from: h / 4, to: h * 3 / 4, by: 3) {
            for x in stride(from: w / 5, to: w * 4 / 5, by: 3) {
                let c = rgb(x, y)
                diffs.append((abs(c.0 - bg.0) + abs(c.1 - bg.1) + abs(c.2 - bg.2)) / 3)
            }
        }
        let mean = diffs.reduce(0, +) / Double(diffs.count)
        let share = Double(diffs.filter { $0 > 25 }.count) / Double(diffs.count)
        print("アバターの描画: 中央の平均の差 \(mean)、背景と違う画素 \(share)、画面 \(w)x\(h)")
        XCTAssertTrue(mean > 12 && share > 0.10, "アバターが画面に描かれていない（平均の差 \(mean)、背景と違う画素 \(share)）")
    }

    // スクリーンショットは xcresult の中にだけ残る（アバターは再配布できないので、外には出さない。ワークフローも上げない）
    private func attachScreenshot(_ app: XCUIApplication, _ name: String) {
        let shot = XCTAttachment(screenshot: app.screenshot())
        shot.name = name
        shot.lifetime = .keepAlways
        add(shot)
    }
}
