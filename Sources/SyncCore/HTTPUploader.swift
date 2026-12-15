import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

public enum Endpoint {
    /// Builds `{endpoint}/v1/ingest`. HTTPS is required; plain HTTP is only
    /// accepted for loopback hosts (the local mock server).
    public static func ingestURL(from raw: String) throws -> URL {
        var text = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        while text.hasSuffix("/") { text.removeLast() }
        guard !text.isEmpty, let url = URL(string: text + "/v1/ingest"), let scheme = url.scheme?.lowercased(), let host = url.host else {
            throw UploadError.notConfigured("Endpoint URL is missing or invalid")
        }
        let loopback = ["localhost", "127.0.0.1", "::1"].contains(host.lowercased())
        guard scheme == "https" || (scheme == "http" && loopback) else {
            throw UploadError.notConfigured("Endpoint must use https (http is allowed only for localhost)")
        }
        return url
    }
}

/// Multipart HTTPS uploader. The bearer token is only ever placed in the
/// Authorization header and is never logged or included in error messages.
public final class HTTPUploader: Uploading, @unchecked Sendable {
    private let endpoint: @Sendable () -> String?
    private let token: @Sendable () -> String?
    private let session: URLSession
    private let tempDirectory: URL

    public init(endpoint: @escaping @Sendable () -> String?, token: @escaping @Sendable () -> String?, tempDirectory: URL) {
        self.endpoint = endpoint
        self.token = token
        self.tempDirectory = tempDirectory
        let config = URLSessionConfiguration.ephemeral
        config.timeoutIntervalForRequest = 60
        config.timeoutIntervalForResource = 3600
        session = URLSession(configuration: config)
        try? FileManager.default.createDirectory(at: tempDirectory, withIntermediateDirectories: true)
        Self.purgeStagedBodies(in: tempDirectory)
    }

    /// Staged multipart copies are normally removed after each upload; this clears leftovers from a quit or crash.
    static func purgeStagedBodies(in directory: URL) {
        let fm = FileManager.default
        for url in (try? fm.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil)) ?? [] where url.pathExtension == "multipart" {
            try? fm.removeItem(at: url)
        }
    }

    public func upload(_ r: UploadRequest) async throws -> UploadOutcome {
        guard let raw = endpoint() else { throw UploadError.notConfigured("Endpoint URL is not set. Open Settings.") }
        let url = try Endpoint.ingestURL(from: raw)
        guard let token = token(), !token.isEmpty else { throw UploadError.notConfigured("API token is not set. Open Settings.") }

        var fields: [(String, String)] = [
            ("relative_path", r.relPath), ("root_folder", r.rootName), ("sha256", r.sha256),
            ("size", String(r.size)), ("mtime", Self.iso8601(r.mtime)), ("original_filename", r.filename),
        ]
        if let matter = r.clientOrMatter { fields.append(("client_or_matter", matter)) }

        let bodyURL = tempDirectory.appendingPathComponent(UUID().uuidString + ".multipart")
        defer { try? FileManager.default.removeItem(at: bodyURL) }
        let boundary: String
        do {
            boundary = try Multipart.writeBody(fields: fields, fileField: "file", fileName: r.filename, sourcePath: r.absolutePath, to: bodyURL)
        } catch let e as UploadError {
            throw e
        } catch {
            throw UploadError.permanent("Cannot read file: \(error.localizedDescription)")
        }

        var req = URLRequest(url: url)
        req.httpMethod = "POST"
        req.setValue("multipart/form-data; boundary=\(boundary)", forHTTPHeaderField: "Content-Type")
        req.setValue("Bearer \(token)", forHTTPHeaderField: "Authorization")
        req.setValue(r.sha256, forHTTPHeaderField: "Idempotency-Key")

        let (data, response) = try await send(req, bodyFile: bodyURL)
        return try Self.interpret(status: response.statusCode, body: data)
    }

    private func send(_ req: URLRequest, bodyFile: URL) async throws -> (Data, HTTPURLResponse) {
        try await withCheckedThrowingContinuation { cont in
            let task = session.uploadTask(with: req, fromFile: bodyFile) { data, response, error in
                if let error {
                    cont.resume(throwing: UploadError.transient("Network error: \(error.localizedDescription)"))
                } else if let http = response as? HTTPURLResponse {
                    cont.resume(returning: (data ?? Data(), http))
                } else {
                    cont.resume(throwing: UploadError.transient("Invalid response"))
                }
            }
            task.resume()
        }
    }

    static func interpret(status: Int, body: Data) throws -> UploadOutcome {
        let snippet = String(decoding: body.prefix(200), as: UTF8.self)
        switch status {
        case 200, 201, 202, 204:
            let isDuplicate = (try? JSONSerialization.jsonObject(with: body) as? [String: Any])?["status"] as? String == "duplicate"
            return isDuplicate ? .duplicate : .created
        case 401, 403: throw UploadError.unauthorized("Server rejected the API token (HTTP \(status))")
        case 408, 425, 429, 500...599: throw UploadError.transient("Server error HTTP \(status) \(snippet)")
        default: throw UploadError.permanent("Rejected by server: HTTP \(status) \(snippet)")
        }
    }

    static func iso8601(_ epoch: Double) -> String {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f.string(from: Date(timeIntervalSince1970: epoch))
    }
}
