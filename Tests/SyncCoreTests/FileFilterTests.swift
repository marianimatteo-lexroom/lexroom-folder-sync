import XCTest
@testable import SyncCore

final class FileFilterTests: XCTestCase {
    let f = FileFilter()

    func testIncludesSupportedTypes() {
        for name in ["a.pdf", "A.PDF", "b.docx", "c.doc", "d.eml", "e.msg", "f.jpg", "g.JPEG", "h.png", "i.tiff", "j.heic"] {
            XCTAssertTrue(f.shouldInclude(fileName: name), name)
        }
    }

    func testSkipsHiddenTempAndSystemFiles() {
        let skipped = [".DS_Store", "~$contratto.docx", "x.tmp", "._scan.pdf", ".~lock.atto.docx#", "Thumbs.db", "thumbs.db",
                       "big.pdf.crdownload", "f.pdf.part", "~WRL0001.tmp", ".hidden.pdf", "desktop.ini", "notes.txt", "noextension", "archive.zip"]
        for name in skipped { XCTAssertFalse(f.shouldInclude(fileName: name), name) }
    }

    func testRelativePathChecksEveryComponent() {
        XCTAssertTrue(f.shouldInclude(relativePath: "Rossi vs Bianchi/atto.pdf"))
        XCTAssertFalse(f.shouldInclude(relativePath: "Rossi/.git/x.pdf"))
        XCTAssertFalse(f.shouldInclude(relativePath: "Rossi/@eaDir/x.pdf"))
        XCTAssertFalse(f.shouldInclude(relativePath: "Rossi/~$x.docx"))
    }

    func testClientOrMatter() {
        XCTAssertEqual(clientOrMatter(forRelativePath: "Rossi vs Bianchi/Atti/citazione.pdf"), "Rossi vs Bianchi")
        XCTAssertNil(clientOrMatter(forRelativePath: "loose.pdf"))
    }
}
