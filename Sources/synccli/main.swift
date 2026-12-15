import Foundation
import SyncCore

// synccli: runs SyncCore against folders (scan once, then poll). For Linux e2e tests and debugging.
// The token is read from an environment variable, never from argv, and is never printed.

setvbuf(stdout, nil, _IOLBF, 0)

func usage() -> Never {
    print("""
    usage: synccli --root PATH [--root PATH ...] --endpoint URL [options]
      --token-env VAR    env var holding the API token (default LEXROOM_API_TOKEN)
      --state PATH       SQLite state file (default ./synccli-state.sqlite)
      --poll SECONDS     rescan interval in watch mode (default 300)
      --stability SEC    seconds a file must be unchanged before upload (default 5)
      --once             scan, upload until settled, print stats, exit
    """)
    exit(2)
}

var roots: [String] = []
var endpoint = ""
var tokenEnv = "LEXROOM_API_TOKEN"
var statePath = "./synccli-state.sqlite"
var poll: Double = 300
var stability: Double = 5
var once = false

var args = CommandLine.arguments.dropFirst().makeIterator()
while let a = args.next() {
    switch a {
    case "--root": guard let v = args.next() else { usage() }; roots.append(v)
    case "--endpoint": guard let v = args.next() else { usage() }; endpoint = v
    case "--token-env": guard let v = args.next() else { usage() }; tokenEnv = v
    case "--state": guard let v = args.next() else { usage() }; statePath = v
    case "--poll": guard let v = args.next(), let d = Double(v) else { usage() }; poll = d
    case "--stability": guard let v = args.next(), let d = Double(v) else { usage() }; stability = d
    case "--once": once = true
    default: usage()
    }
}
guard !roots.isEmpty, !endpoint.isEmpty else { usage() }
guard let token = ProcessInfo.processInfo.environment[tokenEnv], !token.isEmpty else {
    FileHandle.standardError.write(Data("error: environment variable \(tokenEnv) is not set\n".utf8))
    exit(2)
}

@Sendable func stamp() -> String { ISO8601DateFormatter().string(from: Date()) }
func describe(_ s: SyncStats) -> String {
    "indexed=\(s.indexed) pending=\(s.pending) uploaded=\(s.uploaded) errored=\(s.errored)"
        + (s.globalError.map { " blocked=\"\($0)\"" } ?? "")
}

do {
    let store = try StateStore(path: statePath)
    let tmp = FileManager.default.temporaryDirectory.appendingPathComponent("synccli-upload")
    let endpointValue = endpoint, tokenValue = token
    let uploader = HTTPUploader(endpoint: { endpointValue }, token: { tokenValue }, tempDirectory: tmp)
    var config = SyncConfig()
    config.stabilityWindow = stability
    config.rescanInterval = poll
    config.retry = RetryPolicy(maxAttempts: 4, baseDelay: 0.5, maxDelay: 5)
    let engine = SyncEngine(config: config, store: store, uploader: uploader, log: { print("[\(stamp())] \($0)") })

    let watched = roots.map { path -> WatchedRoot in
        let abs = URL(fileURLWithPath: path).standardizedFileURL.path
        return WatchedRoot(id: String(SHA256Hasher.hex(of: Array(abs.utf8)).prefix(12)), name: (abs as NSString).lastPathComponent, path: abs)
    }
    await engine.setRoots(watched)

    if once {
        let stats = await engine.runUntilSettled()
        print("[\(stamp())] settled: \(describe(stats))")
        for e in await engine.recentErrors(limit: 10) { print("  error: \(e.relPath): \(e.lastError ?? "")") }
        exit(stats.errored == 0 && stats.globalError == nil ? 0 : 1)
    }

    print("[\(stamp())] watching \(watched.count) folder(s), rescan every \(Int(poll))s. Ctrl-C to stop.")
    await engine.start()
    var last = ""
    while true {
        try await Task.sleep(nanoseconds: 1_000_000_000)
        let line = describe(await engine.stats())
        if line != last { print("[\(stamp())] \(line)"); last = line }
    }
} catch {
    FileHandle.standardError.write(Data("error: \(error)\n".utf8))
    exit(1)
}
