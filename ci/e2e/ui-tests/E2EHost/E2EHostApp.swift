// UI テストのバンドルに要る空のアプリ（テストの対象は、シミュレータに入れた SrdCompanion）
import SwiftUI

@main
struct E2EHostApp: App {
    var body: some Scene {
        WindowGroup { Text("SrdCompanion e2e") }
    }
}
