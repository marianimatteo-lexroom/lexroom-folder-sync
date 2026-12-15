#if os(macOS)
import AppKit
import SwiftUI
import SyncCore

struct MenuContent: View {
    @ObservedObject var model: AppModel
    @Environment(\.openWindow) private var openWindow

    var body: some View {
        let s = model.stats
        Text("Indexed: \(s.indexed)")
        Text("Pending: \(s.pending)")
        Text("Uploaded: \(s.uploaded)")
        Text("Errors: \(s.errored)")
        Text(lastSyncText(s.lastSync))
        if s.paused { Text("Paused") }
        if let problem = s.globalError { Text("Blocked: \(problem)") }
        if !s.unreachableRoots.isEmpty { Text("Folder unavailable: \(s.unreachableRoots.joined(separator: ", "))") }
        Divider()
        Button(s.paused ? "Resume" : "Pause") { model.togglePause() }
        Button("Rescan now") { model.rescanNow() }
        Divider()
        Button("Open settings…") { show("settings") }
        Divider()
        Button("Quit") { NSApplication.shared.terminate(nil) }
    }

    private func show(_ id: String) {
        NSApp.activate(ignoringOtherApps: true)
        openWindow(id: id)
    }

    private func lastSyncText(_ date: Date?) -> String {
        guard let date else { return "Last sync: never" }
        let f = RelativeDateTimeFormatter()
        f.unitsStyle = .short
        return "Last sync: \(f.localizedString(for: date, relativeTo: Date()))"
    }
}

struct SettingsView: View {
    @ObservedObject var model: AppModel
    @State private var tokenInput = ""
    @State private var endpointInput: String

    init(model: AppModel) {
        self.model = model
        _endpointInput = State(initialValue: model.endpoint)
    }

    var body: some View {
        Form {
            Section("Lexroom") {
                TextField("Endpoint URL", text: $endpointInput, prompt: Text("https://api.example.com"))
                    .onSubmit { model.saveEndpoint(endpointInput) }
                SecureField("API token", text: $tokenInput, prompt: Text(model.hasToken ? "Saved in Keychain (enter a new one to replace)" : "Paste token"))
                HStack {
                    Button("Save endpoint") { model.saveEndpoint(endpointInput) }
                        .disabled(endpointInput.trimmingCharacters(in: .whitespaces) == model.endpoint)
                    Button("Save token") { model.saveToken(tokenInput); tokenInput = "" }
                        .disabled(tokenInput.trimmingCharacters(in: .whitespaces).isEmpty)
                    Button("Remove token") { model.removeToken() }.disabled(!model.hasToken)
                }
                if let message = model.message { Text(message).font(.caption).foregroundStyle(.secondary) }
            }
            Section("Watched folders (read-only)") {
                ForEach(model.folders) { folder in
                    HStack {
                        VStack(alignment: .leading) {
                            Text(folder.name)
                            if model.unavailableFolderIDs.contains(folder.id) {
                                Text("Unavailable (share not mounted?)").font(.caption).foregroundStyle(.orange)
                            }
                        }
                        Spacer()
                        Button("Remove") { model.removeFolder(folder) }
                    }
                }
                Button("Add folder…") { model.chooseFolders() }
            }
        }
        .formStyle(.grouped)
        .frame(width: 520, height: 420)
    }
}
#endif
