import XCTest
@testable import SyncCore

final class UploaderTests: XCTestCase {
    func testEndpointValidation() throws {
        XCTAssertEqual(try Endpoint.ingestURL(from: "https://api.lexroom.ai/").absoluteString, "https://api.lexroom.ai/v1/ingest")
        XCTAssertEqual(try Endpoint.ingestURL(from: "http://localhost:8000").absoluteString, "http://localhost:8000/v1/ingest")
        XCTAssertEqual(try Endpoint.ingestURL(from: "http://127.0.0.1:8000/").absoluteString, "http://127.0.0.1:8000/v1/ingest")
        XCTAssertThrowsError(try Endpoint.ingestURL(from: "http://example.com"))
        XCTAssertThrowsError(try Endpoint.ingestURL(from: ""))
        XCTAssertThrowsError(try Endpoint.ingestURL(from: "ftp://x"))
    }

    func testStatusMapping() throws {
        XCTAssertEqual(try HTTPUploader.interpret(status: 201, body: Data(#"{"status":"created"}"#.utf8)), .created)
        XCTAssertEqual(try HTTPUploader.interpret(status: 200, body: Data(#"{"status":"duplicate"}"#.utf8)), .duplicate)
        func err(_ s: Int) -> UploadError? {
            do { _ = try HTTPUploader.interpret(status: s, body: Data()); return nil } catch { return error as? UploadError }
        }
        for s in [429, 500, 503, 408] { guard case .transient = err(s) else { return XCTFail("\(s)") } }
        for s in [401, 403] { guard case .unauthorized = err(s) else { return XCTFail("\(s)") } }
        for s in [400, 413, 422] { guard case .permanent = err(s) else { return XCTFail("\(s)") } }
    }

    func testMultipartBodyContainsMetadataAndFile() throws {
        let dir = try TestDir()
        let src = try dir.write("doc.pdf", "PDFDATA")
        let body = URL(fileURLWithPath: NSTemporaryDirectory() + UUID().uuidString)
        defer { try? FileManager.default.removeItem(at: body) }
        let boundary = try Multipart.writeBody(fields: [("sha256", "abc"), ("client_or_matter", "Rossi")], fileField: "file",
                                               fileName: "doc.pdf", sourcePath: src, to: body)
        let text = String(decoding: try Data(contentsOf: body), as: UTF8.self)
        XCTAssertTrue(text.contains("name=\"sha256\"\r\n\r\nabc"))
        XCTAssertTrue(text.contains("name=\"client_or_matter\"\r\n\r\nRossi"))
        XCTAssertTrue(text.contains("filename=\"doc.pdf\"\r\nContent-Type: application/pdf\r\n\r\nPDFDATA\r\n--\(boundary)--"))
    }

    func testInitPurgesOrphanedStagedBodies() throws {
        let tmp = URL(fileURLWithPath: NSTemporaryDirectory() + "stage-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: tmp, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: tmp) }
        let orphan = tmp.appendingPathComponent("A.multipart"), other = tmp.appendingPathComponent("keep.txt")
        try Data("x".utf8).write(to: orphan); try Data("x".utf8).write(to: other)
        _ = HTTPUploader(endpoint: { nil }, token: { nil }, tempDirectory: tmp)
        XCTAssertFalse(FileManager.default.fileExists(atPath: orphan.path))
        XCTAssertTrue(FileManager.default.fileExists(atPath: other.path))
    }

    func testMultipartWriteFailureIsATransientUploadErrorNotACrash() throws {
        #if os(Linux)
        try XCTSkipUnless(FileManager.default.fileExists(atPath: "/dev/full"))
        let dir = try TestDir()
        let src = try dir.write("doc.pdf", "PDFDATA")
        XCTAssertThrowsError(try Multipart.writeBody(fields: [("sha256", "abc")], fileField: "file", fileName: "doc.pdf",
                                                      sourcePath: src, to: URL(fileURLWithPath: "/dev/full"))) { error in
            guard case .transient = error as? UploadError else { return XCTFail("expected transient, got \(error)") }
        }
        #else
        throw XCTSkip("uses /dev/full")
        #endif
    }
}

