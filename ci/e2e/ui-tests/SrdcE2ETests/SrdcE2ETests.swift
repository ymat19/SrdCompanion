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
    // ci/e2e/wiremock/mappings/chat.json の返事（タグを除いたもの）
    static let expectedReply = "こんにちは、テストの返事だよ。"

    func testConversation() throws {
        let env = ProcessInfo.processInfo.environment
        let backend = try XCTUnwrap(env["SRDC_E2E_BACKEND_URL"], "SRDC_E2E_BACKEND_URL（TEST_RUNNER_ 付きで渡す）が無い")

        let app = XCUIApplication(bundleIdentifier: Self.bundleId)
        app.launchEnvironment["SRDC_E2E_BACKEND_URL"] = backend
        app.launch()

        // 起動して、SwiftUI の画面（マイクボタン）が出る
        let mic = app.buttons["srdc.mic"]
        XCTAssertTrue(mic.waitForExistence(timeout: 90), "マイクボタンが出ない（起動していない）")
        attachScreenshot(app, "launched")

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

    // スクリーンショットは xcresult の中にだけ残る（アバターは再配布できないので、外には出さない。ワークフローも上げない）
    private func attachScreenshot(_ app: XCUIApplication, _ name: String) {
        let shot = XCTAttachment(screenshot: app.screenshot())
        shot.name = name
        shot.lifetime = .keepAlways
        add(shot)
    }
}
