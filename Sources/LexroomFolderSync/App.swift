#if os(macOS)
import SwiftUI

final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        // Menu bar only: no Dock icon, also when started with `swift run` (no Info.plist).
        NSApp.setActivationPolicy(.accessory)
    }
}

@main
@MainActor
struct LexroomFolderSyncApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    @StateObject private var model = AppModel()

    var body: some Scene {
        MenuBarExtra {
            MenuContent(model: model)
        } label: {
            Image(systemName: model.statusSymbol)
        }
        .menuBarExtraStyle(.menu)

        Window("Lexroom Folder Sync Settings", id: "settings") {
            SettingsView(model: model)
        }

        Window("Recent errors", id: "errors") {
            ErrorsView(model: model)
        }
    }
}
#else
@main
struct LexroomFolderSyncStub {
    static func main() {
        print("LexroomFolderSync is a macOS menu bar app. Use `synccli` on this platform.")
    }
}
#endif
