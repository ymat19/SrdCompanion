// e2e（XCUITest）。シミュレータに入れた SrdCompanion を起動し、話しかける言葉を ChatdollKit 標準の外部入力（SocketServer）で送り、
// 返事が画面の吹き出し（SwiftUI）に出るまでを確かめる。バックエンドは本物（backend/）で、その上流の LLM と TTS だけが WireMock（ci/e2e/wiremock）。
// /chat と /synthesize に届いたかは、テストの後に ci/e2e/run.sh が WireMock の記録で確かめる。
// 口の動きと声の聞こえ方は、ここでは確かめられない（XCUITest からは見えない）。
import Network
import XCTest

final class SrdcE2ETests: XCTestCase {
    static let bundleId = "com.ymat19.srdcompanion"
    // BuildIOS.E2eSocketPort と同じ
    static let socketPort: UInt16 = 18090
    // ci/e2e/wiremock/mappings/llm.json の返事（タグを除いたもの）
    static let expectedReply = "こんにちは、テストの返事だよ。"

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

        // 話しかける（SocketServer が待ち受けを始めるまで、つながるまで送り直す）
        try send("こんにちは", until: Date().addingTimeInterval(60))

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

    /// ExternalInboundMessage の JSON を1行で送る（ChatdollKit の SocketServer の形）
    private func send(_ text: String, until deadline: Date) throws {
        let message: [String: Any] = ["Endpoint": "dialog", "Operation": "process", "Text": text, "Priority": 0]
        var line = try JSONSerialization.data(withJSONObject: message)
        line.append(0x0A)
        var lastError: Error?
        while Date() < deadline {
            do {
                try sendOnce(line)
                return
            } catch {
                lastError = error
                Thread.sleep(forTimeInterval: 2)
            }
        }
        XCTFail("SocketServer に送れない: \(String(describing: lastError))")
    }

    private func sendOnce(_ data: Data) throws {
        let connection = NWConnection(host: "127.0.0.1", port: NWEndpoint.Port(rawValue: Self.socketPort)!, using: .tcp)
        let done = DispatchSemaphore(value: 0)
        var failure: Error?
        connection.stateUpdateHandler = { state in
            switch state {
            case .ready:
                connection.send(content: data, completion: .contentProcessed { error in
                    failure = error
                    connection.cancel()
                    done.signal()
                })
            case .failed(let error), .waiting(let error):
                failure = error
                connection.cancel()
                done.signal()
            default:
                break
            }
        }
        connection.start(queue: .global())
        if done.wait(timeout: .now() + 5) == .timedOut {
            connection.cancel()
            throw URLError(.timedOut)
        }
        if let failure { throw failure }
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
