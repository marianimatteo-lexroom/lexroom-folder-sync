import XCTest
@testable import SyncCore

/// The app must never modify watched folders. These tests enforce that in two ways:
/// a full sync leaves a folder byte-for-byte and mtime-for-mtime identical, and the
/// SyncCore sources may only use mutating file APIs in the few files that touch our own state.
final class ReadOnlyGuardTests: XCTestCase {
    func testSyncLeavesWatchedFolderUntouched() async throws {
        let dir = try TestDir()
        try dir.write("Rossi/a.pdf", "a"); try dir.write("Rossi/sub/b.docx", "b"); try dir.write("Rossi/.DS_Store", "x"); try dir.write("c.eml", "c")
        let before = try dir.snapshot()
        let store = try StateStore(path: ":memory:")
        var config = SyncConfig(); config.stabilityWindow = 0
        let engine = SyncEngine(config: config, store: store, uploader: MockUploader(), sleep: { _ in })
        await engine.setRoots([WatchedRoot(id: "r", name: "C", path: dir.path)])
        _ = await engine.runUntilSettled(timeout: 5)
        await engine.handleChanges(rootID: "r", paths: [dir.path + "/Rossi/a.pdf"])
        XCTAssertEqual(try dir.snapshot(), before)
    }

    func testReadOnlyFileCannotWrite() throws {
        let dir = try TestDir()
        let path = try dir.write("a.pdf", "data")
        let file = try ReadOnlyFile(path: path)
        XCTAssertEqual(try file.read(upTo: 100), Array("data".utf8))
        XCTAssertEqual(try file.read(upTo: 100), [])
        XCTAssertThrowsError(try ReadOnlyFile(path: dir.path), "directories are not opened")
    }

    func testSourcesDoNotUseMutatingFileApisOutsideAllowlist() throws {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("Sources")
        let forbidden = ["removeItem", "moveItem", "copyItem", "createFile", "createDirectory", "createSymbolicLink", "setAttributes",
                         "FileHandle(forWriting", "FileHandle(forUpdating", "O_WRONLY", "O_RDWR", "O_CREAT", "O_TRUNC", "unlink(", "rename(", "ftruncate"]
        // Files that only touch our own state/temp locations (database, upload body temp files).
        let allowlist: Set<String> = ["StateStore.swift", "Multipart.swift", "HTTPUploader.swift"]
        var checked = 0
        for target in ["SyncCore", "synccli", "LexroomFolderSync"] {
            let dir = sources.appendingPathComponent(target)
            for name in try FileManager.default.contentsOfDirectory(atPath: dir.path) where name.hasSuffix(".swift") && !allowlist.contains(name) {
                let text = try String(contentsOf: dir.appendingPathComponent(name), encoding: .utf8)
                // Comments may mention these names.
                let code = text.split(separator: "\n").filter { !$0.trimmingCharacters(in: .whitespaces).hasPrefix("//") }.joined(separator: "\n")
                for word in forbidden { XCTAssertFalse(code.contains(word), "\(target)/\(name) uses \(word)") }
                checked += 1
            }
        }
        XCTAssertGreaterThan(checked, 5)
    }
}
