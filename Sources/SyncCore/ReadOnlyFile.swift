import Foundation
#if canImport(Darwin)
import Darwin
#elseif canImport(Glibc)
import Glibc
#endif

/// The only code in SyncCore that opens a watched file. It uses open(2) with
/// O_RDONLY, so the process cannot write to, truncate or create anything in the
/// watched folders through it. `ReadOnlyGuardTests` also fails the build if other
/// source files use mutating file APIs.
public final class ReadOnlyFile {
    private let fd: Int32

    public init(path: String) throws {
        let descriptor = open(path, O_RDONLY | O_CLOEXEC)
        guard descriptor >= 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        var st = stat()
        // Only read regular files: avoids blocking on FIFOs or devices.
        guard fstat(descriptor, &st) == 0, (st.st_mode & S_IFMT) == S_IFREG else {
            close(descriptor)
            throw POSIXError(.EINVAL)
        }
        fd = descriptor
    }

    deinit { close(fd) }

    /// Reads up to `count` bytes; an empty array means end of file.
    public func read(upTo count: Int) throws -> [UInt8] {
        var buffer = [UInt8](repeating: 0, count: count)
        while true {
            let n = buffer.withUnsafeMutableBytes { Foundation.read(fd, $0.baseAddress, count) }
            if n >= 0 { return Array(buffer.prefix(n)) }
            if errno == EINTR { continue }
            throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
        }
    }
}

public struct FileMeta: Equatable, Sendable {
    public enum Kind: Sendable { case file, directory, symlink, other }
    public var kind: Kind
    public var size: Int64
    public var mtime: Double

    /// lstat(2): never follows symlinks, never touches file contents.
    public static func lstat(path: String) -> FileMeta? {
        var st = stat()
        guard Foundation.lstat(path, &st) == 0 else { return nil }
        let kind: Kind
        switch st.st_mode & S_IFMT {
        case S_IFREG: kind = .file
        case S_IFDIR: kind = .directory
        case S_IFLNK: kind = .symlink
        default: kind = .other
        }
        #if canImport(Darwin)
        let ts = st.st_mtimespec
        #else
        let ts = st.st_mtim
        #endif
        return FileMeta(kind: kind, size: Int64(st.st_size), mtime: Double(ts.tv_sec) + Double(ts.tv_nsec) / 1e9)
    }
}
