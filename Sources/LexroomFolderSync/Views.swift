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
        Button("View recent errors…") { show("errors") }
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

    var body: some View {
        Form {
            Section("Lexroom") {
                TextField("Endpoint URL", text: $model.endpoint, prompt: Text("https://api.example.com"))
                SecureField("API token", text: $tokenInput, prompt: Text(model.hasToken ? "Saved in Keychain (enter a new one to replace)" : "Paste token"))
                HStack {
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
            Section("Rescan") {
                Stepper("Full rescan every \(model.rescanMinutes) min", value: $model.rescanMinutes, in: 1...240)
                Text("Network shares often miss file events, so a periodic rescan is the safety net.")
                    .font(.caption).foregroundStyle(.secondary)
            }
        }
        .formStyle(.grouped)
        .frame(width: 520, height: 520)
    }
}

struct ErrorsView: View {
    @ObservedObject var model: AppModel

    var body: some View {
        VStack(alignment: .leading) {
            if model.recentErrors.isEmpty {
                Text("No errors.").foregroundStyle(.secondary).frame(maxWidth: .infinity, maxHeight: .infinity)
            } else {
                List(Array(model.recentErrors.enumerated()), id: \.offset) { item in
                    let rec = item.element
                    VStack(alignment: .leading, spacing: 2) {
                        Text(rec.relPath).font(.headline)
                        Text(rec.lastError ?? "Unknown error").font(.caption)
                        Text("Attempts: \(rec.attempts)").font(.caption2).foregroundStyle(.secondary)
                    }
                }
            }
            HStack {
                Spacer()
                Button("Retry all") { model.rescanNow() }
            }
            .padding([.horizontal, .bottom])
        }
        .frame(width: 560, height: 380)
        .task { await model.refresh() }
    }
}
#endif
