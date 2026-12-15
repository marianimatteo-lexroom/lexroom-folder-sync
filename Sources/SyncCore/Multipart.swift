import Foundation

/// Builds a multipart/form-data body in a temp file so large documents are
/// streamed from disk in chunks instead of being held in memory.
public enum Multipart {
    public static func mimeType(forFileName name: String) -> String {
        switch (name as NSString).pathExtension.lowercased() {
        case "pdf": return "application/pdf"
        case "docx": return "application/vnd.openxmlformats-officedocument.wordprocessingml.document"
        case "doc": return "application/msword"
        case "eml": return "message/rfc822"
        case "msg": return "application/vnd.ms-outlook"
        case "jpg", "jpeg": return "image/jpeg"
        case "png": return "image/png"
        case "tif", "tiff": return "image/tiff"
        case "heic": return "image/heic"
        default: return "application/octet-stream"
        }
    }

    static func sanitize(_ s: String) -> String {
        s.replacingOccurrences(of: "\"", with: "%22").replacingOccurrences(of: "\r", with: "").replacingOccurrences(of: "\n", with: "")
    }

    /// Writes the body to `bodyURL` (a temp file we own) and returns the boundary.
    public static func writeBody(
        fields: [(String, String)], fileField: String, fileName: String, sourcePath: String, to bodyURL: URL
    ) throws -> String {
        let boundary = "lexroom-" + UUID().uuidString
        _ = FileManager.default.createFile(atPath: bodyURL.path, contents: nil)
        let out = try FileHandle(forWritingTo: bodyURL)
        defer { try? out.close() }
        func put(_ data: Data) throws {
            do { try out.write(contentsOf: data) } catch { throw UploadError.transient("Cannot stage upload (disk full?): \(error.localizedDescription)") }
        }
        for (name, value) in fields {
            try put(Data("--\(boundary)\r\nContent-Disposition: form-data; name=\"\(sanitize(name))\"\r\n\r\n\(value)\r\n".utf8))
        }
        try put(Data(("--\(boundary)\r\nContent-Disposition: form-data; name=\"\(fileField)\"; filename=\"\(sanitize(fileName))\"\r\n"
            + "Content-Type: \(mimeType(forFileName: fileName))\r\n\r\n").utf8))
        let source = try ReadOnlyFile(path: sourcePath)
        while true {
            let chunk = try source.read(upTo: 1 << 20)
            if chunk.isEmpty { break }
            try put(Data(chunk))
        }
        try put(Data("\r\n--\(boundary)--\r\n".utf8))
        return boundary
    }
}
