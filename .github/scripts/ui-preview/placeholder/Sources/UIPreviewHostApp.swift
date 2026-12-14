import SwiftUI

@main
struct UIPreviewHostApp: App {
    var body: some Scene {
        WindowGroup {
            // 場面の名前は、起動の引数 -scene <名前> で届く（UserDefaults の引数のドメイン）。
            Text(UserDefaults.standard.string(forKey: "scene") ?? "default")
        }
    }
}
