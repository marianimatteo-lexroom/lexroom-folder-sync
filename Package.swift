// swift-tools-version:5.9
import PackageDescription

let package = Package(
    name: "LexroomFolderSync",
    platforms: [.macOS(.v13)],
    products: [
        .library(name: "SyncCore", targets: ["SyncCore"]),
        .executable(name: "synccli", targets: ["synccli"]),
        .executable(name: "LexroomFolderSync", targets: ["LexroomFolderSync"]),
    ],
    targets: [
        .systemLibrary(
            name: "CSQLite",
            pkgConfig: "sqlite3",
            providers: [.apt(["libsqlite3-dev"]), .brew(["sqlite3"])]
        ),
        .target(
            name: "SyncCore",
            dependencies: [.target(name: "CSQLite", condition: .when(platforms: [.linux]))]
        ),
        .executableTarget(name: "synccli", dependencies: ["SyncCore"]),
        // SwiftUI menu bar app. All code is guarded with #if os(macOS); on other
        // platforms the target compiles to a stub so `swift build` still succeeds.
        .executableTarget(name: "LexroomFolderSync", dependencies: ["SyncCore"]),
        .testTarget(name: "SyncCoreTests", dependencies: ["SyncCore"]),
    ]
)
