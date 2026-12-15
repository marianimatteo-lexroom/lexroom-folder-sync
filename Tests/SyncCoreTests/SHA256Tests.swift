import XCTest
@testable import SyncCore

final class SHA256Tests: XCTestCase {
    func testKnownVectors() {
        XCTAssertEqual(SHA256Hasher.hex(of: []), "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855")
        XCTAssertEqual(SHA256Hasher.hex(of: Array("abc".utf8)), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")
        XCTAssertEqual(SHA256Hasher.hex(of: Array("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq".utf8)),
                       "248d6a61d20638b8e5c026930c3e6039a33ce45964ff2167f6ecedd419db06c1")
    }

    func testPureImplementationMatchesAcrossChunking() {
        let data = (0..<10_000).map { UInt8($0 % 251) }
        var whole = PureSHA256(); whole.update(data)
        var pieces = PureSHA256()
        var i = 0
        for size in [1, 63, 64, 65, 500, 1000] where i < data.count {
            pieces.update(Array(data[i..<min(i + size, data.count)])); i += size
        }
        pieces.update(Array(data[i...]))
        XCTAssertEqual(whole.finalize(), pieces.finalize())
    }

    func testMillionAs() {
        var h = PureSHA256()
        h.update([UInt8](repeating: 0x61, count: 1_000_000))
        XCTAssertEqual(h.finalize().map { String(format: "%02x", $0) }.joined(),
                       "cdc76e5c9914fb9281a1c7e284d73e67f1809a48a497200e046d39ccc7112cd0")
    }
}
