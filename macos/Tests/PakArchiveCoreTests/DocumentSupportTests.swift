import AppKit
import XCTest
@testable import PakArchiveCore

final class DocumentSupportTests: XCTestCase {
    private let manager = FileManager.default

    private func scratchDirectory() throws -> URL {
        let base = manager.temporaryDirectory.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try manager.createDirectory(at: base, withIntermediateDirectories: false)
        addTeardownBlock { try FileManager.default.removeItem(at: base) }
        return base
    }

    func testBackupsSeparateFormatsAndPreservePreviousCopyOnFailure() throws {
        let base = try scratchDirectory()
        let pak = base.appendingPathComponent("mod.pak")
        let pk3 = base.appendingPathComponent("mod.pk3")
        let kpf = base.appendingPathComponent("mod.kpf")
        let backup = PakBackup.destination(for: pak)
        XCTAssertEqual(Set([pak, pk3, kpf].map(PakBackup.destination)).count, 3)
        try Data([1]).write(to: pak)
        try PakBackup.write(from: pak, to: backup)
        try Data([2]).write(to: pak)
        try PakBackup.write(from: pak, to: backup)
        XCTAssertThrowsError(try PakBackup.write(from: pk3, to: backup))
        XCTAssertEqual(try Data(contentsOf: backup), Data([2]))
    }

    func testBackupRefusesDirectoryAndSymlink() throws {
        let base = try scratchDirectory()
        let pak = base.appendingPathComponent("mod.pak")
        try Data([1]).write(to: pak)
        let backup = PakBackup.destination(for: pak)
        try manager.createDirectory(at: backup, withIntermediateDirectories: false)
        let keep = backup.appendingPathComponent("keep")
        try Data([2]).write(to: keep)
        XCTAssertThrowsError(try PakBackup.write(from: pak, to: backup))
        XCTAssertEqual(try Data(contentsOf: keep), Data([2]))
        let link = base.appendingPathComponent("link")
        try manager.createSymbolicLink(at: link, withDestinationURL: pak)
        XCTAssertThrowsError(try PakBackup.write(from: pak, to: link))
        XCTAssertEqual(try manager.destinationOfSymbolicLink(atPath: link.path), pak.path)
        let dangling = base.appendingPathComponent("dangling")
        try manager.createSymbolicLink(at: dangling, withDestinationURL: base.appendingPathComponent("missing"))
        XCTAssertThrowsError(try PakBackup.write(from: pak, to: dangling))
    }

    func testTemporaryExportCleanupProtectsRecentClipboardAndUnrelatedFiles() async throws {
        let base = try scratchDirectory()
        let stale = try PakTemporaryExports.create(in: base)
        let live = try PakTemporaryExports.create(in: base)
        let nested = try PakTemporaryExports.create(in: base)
        let unrelated = base.appendingPathComponent(UUID().uuidString)
        try manager.createDirectory(at: unrelated, withIntermediateDirectories: false)
        let recent = try PakTemporaryExports.create(in: base)
        for directory in [stale, live, nested, unrelated] {
            try manager.setAttributes([.modificationDate: Date(timeIntervalSinceNow: -172_800)], ofItemAtPath: directory.path)
        }
        await PakTemporaryExports.clean(in: base) {
            [live.appendingPathComponent("copied.txt"), nested.appendingPathComponent("maps/start.bsp")]
        }
        XCTAssertFalse(manager.fileExists(atPath: stale.path))
        for directory in [recent, live, nested, unrelated] {
            XCTAssertTrue(manager.fileExists(atPath: directory.path))
        }
    }

    @MainActor
    func testEditingCommandsTargetTheActiveFieldEditor() {
        _ = NSApplication.shared
        let editor = NSTextView()
        editor.isFieldEditor = true
        editor.string = "abc"
        editor.setSelectedRange(NSRange(location: 3, length: 0))
        XCTAssertTrue(PakTextEditing.perform("a", in: editor))
        XCTAssertEqual(editor.selectedRange(), NSRange(location: 0, length: 3))
        editor.setSelectedRange(NSRange(location: 2, length: 0))
        XCTAssertTrue(PakTextEditing.perform("\u{7f}", in: editor))
        XCTAssertEqual(editor.string, "c")
        XCTAssertFalse(PakTextEditing.perform("s", in: editor))
        XCTAssertFalse(PakTextEditing.perform("a", in: nil))
    }
}
