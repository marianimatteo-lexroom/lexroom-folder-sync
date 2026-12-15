#if os(macOS)
import AppKit
import SwiftUI
import SyncCore

struct StoredFolder: Codable, Identifiable, Equatable {
    var id: String
    var name: String
    /// Security-scoped, read-only bookmark.
    var bookmark: Data
}

/// Settings form fields. Owned by AppModel so typed text survives view re-renders and window re-opens.
@MainActor
final class SettingsForm: ObservableObject {
    @Published var endpointInput: String
    @Published var tokenInput = ""

    init(endpoint: String) {
        endpointInput = endpoint
    }
}

@MainActor
final class AppModel: ObservableObject {
    @Published private(set) var stats = SyncStats()
    @Published private(set) var folders: [StoredFolder] = []
    @Published private(set) var unavailableFolderIDs: Set<String> = []
    @Published private(set) var hasToken = KeychainTokenStore.read() != nil
    @Published var message: String?

    @Published private(set) var endpoint: String
    let form: SettingsForm

    private enum Keys {
        static let endpoint = "endpoint"
        static let folders = "folders"
    }

    private let engine: SyncEngine
    private var watchers: [String: FSEventsWatcher] = [:]
    private var scopedURLs: [String: URL] = [:]

    init() {
        let defaults = UserDefaults.standard
        let savedEndpoint = defaults.string(forKey: Keys.endpoint) ?? ""
        endpoint = savedEndpoint
        form = SettingsForm(endpoint: savedEndpoint)

        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
            .appendingPathComponent("LexroomFolderSync", isDirectory: true)
        let store = (try? StateStore(path: support.appendingPathComponent("state.sqlite").path)) ?? (try! StateStore(path: ":memory:"))
        // Endpoint and token are looked up per upload, so Settings changes apply immediately.
        let uploader = HTTPUploader(
            endpoint: { UserDefaults.standard.string(forKey: "endpoint") },
            token: { KeychainTokenStore.read() },
            tempDirectory: support.appendingPathComponent("tmp", isDirectory: true))
        engine = SyncEngine(store: store, uploader: uploader)

        if let data = defaults.data(forKey: Keys.folders), let saved = try? JSONDecoder().decode([StoredFolder].self, from: data) {
            folders = saved
        }
        Task { [self] in
            await engine.setOnUpdate { [weak self] in Task { @MainActor in await self?.refresh() } }
            await engine.start()
            activateFolders()
            while true {
                try? await Task.sleep(nanoseconds: 30_000_000_000)
                // Mounted shares can appear later: try folders that were unavailable.
                if !unavailableFolderIDs.isEmpty { activateFolders() }
            }
        }
    }

    var statusSymbol: String {
        if stats.paused { return "pause.circle" }
        if stats.errored > 0 || stats.globalError != nil { return "exclamationmark.triangle" }
        return "arrow.triangle.2.circlepath"
    }

    // MARK: - Actions

    func togglePause() {
        Task { [self] in
            if stats.paused { await engine.resume() } else { await engine.pause() }
            await refresh()
        }
    }

    func rescanNow() {
        Task { [self] in await engine.rescanNow(); await refresh() }
    }

    func refresh() async {
        stats = await engine.stats()
    }

    /// A different endpoint means a different server: everything is uploaded again.
    func saveEndpoint(_ value: String) {
        let trimmed = value.trimmingCharacters(in: .whitespacesAndNewlines)
        guard trimmed != endpoint else { return }
        endpoint = trimmed
        UserDefaults.standard.set(trimmed, forKey: Keys.endpoint)
        message = "Endpoint saved. Everything will be uploaded again."
        credentialsChanged()
    }

    private func credentialsChanged() {
        Task { [self] in await engine.credentialsChanged(); await refresh() }
    }

    func saveToken(_ token: String) {
        let trimmed = token.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        do {
            try KeychainTokenStore.save(trimmed)
            hasToken = true
            message = "Token saved to the Keychain. Everything will be uploaded again."
            credentialsChanged()
        } catch {
            message = "Could not save token: \(error.localizedDescription)"
        }
    }

    func removeToken() {
        KeychainTokenStore.delete()
        hasToken = false
        message = "Token removed."
        credentialsChanged()
    }

    func chooseFolders() {
        NSApp.activate(ignoringOtherApps: true)
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.allowsMultipleSelection = true
        panel.prompt = "Watch"
        panel.message = "Choose client folders to sync. Network shares mounted under /Volumes work too. Folders are only read, never changed."
        panel.directoryURL = URL(fileURLWithPath: "/Volumes")
        guard panel.runModal() == .OK else { return }
        for url in panel.urls { addFolder(url) }
    }

    func removeFolder(_ folder: StoredFolder) {
        watchers[folder.id]?.stop()
        watchers[folder.id] = nil
        scopedURLs[folder.id]?.stopAccessingSecurityScopedResource()
        scopedURLs[folder.id] = nil
        folders.removeAll { $0.id == folder.id }
        unavailableFolderIDs.remove(folder.id)
        saveFolders()
        Task { [self] in await engine.removeRoot(folder.id); await refresh() }
    }

    // MARK: - Folders

    private func addFolder(_ url: URL) {
        guard !folders.contains(where: { resolvedURL(for: $0)?.path == url.path }) else { return }
        do {
            let bookmark = try url.bookmarkData(
                options: [.withSecurityScope, .securityScopeAllowOnlyReadAccess], includingResourceValuesForKeys: nil, relativeTo: nil)
            folders.append(StoredFolder(id: UUID().uuidString, name: url.lastPathComponent, bookmark: bookmark))
            saveFolders()
            activateFolders()
        } catch {
            message = "Could not remember \(url.lastPathComponent): \(error.localizedDescription)"
        }
    }

    private func resolvedURL(for folder: StoredFolder) -> URL? {
        scopedURLs[folder.id]
    }

    private func saveFolders() {
        if let data = try? JSONEncoder().encode(folders) { UserDefaults.standard.set(data, forKey: Keys.folders) }
    }

    /// Resolves bookmarks, starts security-scoped access, starts FSEvents, and hands the roots to the engine.
    private func activateFolders() {
        var roots: [WatchedRoot] = []
        var unavailable: Set<String> = []
        for index in folders.indices {
            let folder = folders[index]
            var url = scopedURLs[folder.id]
            if url == nil {
                var stale = false
                guard let resolved = try? URL(resolvingBookmarkData: folder.bookmark, options: [.withSecurityScope], relativeTo: nil, bookmarkDataIsStale: &stale),
                      resolved.startAccessingSecurityScopedResource() else {
                    unavailable.insert(folder.id)
                    continue
                }
                if stale, let fresh = try? resolved.bookmarkData(
                    options: [.withSecurityScope, .securityScopeAllowOnlyReadAccess], includingResourceValuesForKeys: nil, relativeTo: nil) {
                    folders[index].bookmark = fresh
                }
                scopedURLs[folder.id] = resolved
                url = resolved
            }
            guard let url else { continue }
            roots.append(WatchedRoot(id: folder.id, name: url.lastPathComponent, path: url.path))
            if watchers[folder.id] == nil {
                let id = folder.id
                let engine = self.engine
                watchers[folder.id] = FSEventsWatcher(path: url.path) { paths in
                    Task { await engine.handleChanges(rootID: id, paths: paths) }
                }
            }
        }
        unavailableFolderIDs = unavailable
        saveFolders()
        Task { [self] in await engine.setRoots(roots); await refresh() }
    }
}
#endif
