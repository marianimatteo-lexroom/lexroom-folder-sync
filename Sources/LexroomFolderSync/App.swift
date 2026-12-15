#if os(macOS)
import SwiftUI

final class AppDelegate: NSObject, NSApplicationDelegate {
    func applicationDidFinishLaunching(_ notification: Notification) {
        // Menu bar only: no Dock icon, also when started with `swift run` (no Info.plist).
        NSApp.setActivationPolicy(.accessory)
    }
}

/// One model for the whole process (created lazily on first use, on the main actor).
@MainActor private let sharedModel = AppModel()

@main
@MainActor
struct LexroomFolderSyncApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var delegate
    private let model = sharedModel

    var body: some Scene {
        MenuBarExtra {
            MenuContent(model: model)
        } label: {
            Image(systemName: model.statusSymbol)
        }
        .menuBarExtraStyle(.menu)

        Window("Lexroom Folder Sync Settings", id: "settings") {
            SettingsView(model: model, form: model.form)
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
