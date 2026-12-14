import SwiftUI

@main
struct UIPreviewHostApp: App {
    var body: some Scene {
        WindowGroup {
            // 場面の名前は、起動の引数 -scene <名前> で届く（UserDefaults の引数のドメイン）。
            Text(UserDefaults.standard.string(forKey: "scene") ?? "default")
                // 撮影のスクリプト（shoot.sh）は、描き始めたときに置くこの印を待ってから撮る。
                .task {
                    try? Data().write(to: URL.documentsDirectory.appending(path: "ui-preview-ready"))
                }
        }
    }
}
