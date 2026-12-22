import AppKit
import Combine
import SwiftUI
import UniformTypeIdentifiers

extension UTType {
    static let pakArchive = UTType(importedAs: "com.timbergeron.PakScape.pak")
    static let pk3Archive = UTType(importedAs: "com.timbergeron.PakScape.pk3")
    static let kpfArchive = UTType(importedAs: "com.timbergeron.PakScape.kpf")
}

final class PakDocument: ReferenceFileDocument, @unchecked Sendable {
    struct Snapshot: @unchecked Sendable {
        let pakFile: PakFile
    }

    @Published var pakFile: PakFile
    var fileURL: URL?
    private var hasReportedBackupFailure = false

    static var readableContentTypes: [UTType] {
        [UTType.pakArchive, UTType.pk3Archive, UTType.kpfArchive]
    }

    static var writableContentTypes: [UTType] {
        readableContentTypes
    }

    init(pakFile: PakFile? = nil) {
        self.pakFile = pakFile ?? PakFile.empty(name: "Untitled.pak")
    }

    init(configuration: ReadConfiguration) throws {
        guard let data = configuration.file.regularFileContents else {
            throw CocoaError(.fileReadCorruptFile)
        }
        let filename = configuration.file.filename ?? "Untitled.pak"
        let preferredExt = configuration.contentType.preferredFilenameExtension?.lowercased()
        let ext = preferredExt ?? ((filename as NSString).pathExtension.lowercased())
        if ext == "pk3" || ext == "kpf" {
            self.pakFile = try PakLoader.loadZip(data: data, name: filename)
        } else {
            self.pakFile = try PakLoader.load(data: data, name: filename)
        }
    }

    func snapshot(contentType: UTType) throws -> Snapshot {
        Snapshot(pakFile: pakFile.documentSnapshot())
    }

    func fileWrapper(snapshot: Snapshot, configuration: WriteConfiguration) throws -> FileWrapper {
        let pakFile = snapshot.pakFile
        let root = pakFile.root
        let ext = configuration.contentType.preferredFilenameExtension?.lowercased() ?? "pak"
        let data: Data
        if ext == "pk3" || ext == "kpf" {
            data = try PakZipWriter.write(root: root, originalData: pakFile.data)
        } else {
            data = try PakWriter.write(root: root, originalData: pakFile.data).data
        }
        createBackupIfNeeded()
        return FileWrapper(regularFileWithContents: data)
    }

    // Coordinate the related item to request its App Sandbox extension.
    private func createBackupIfNeeded() {
        let shouldBackUp = UserDefaults.standard.object(
            forKey: PakScapePreferencesKey.backupBeforeSave
        ) as? Bool ?? false
        guard shouldBackUp,
              let fileURL,
              FileManager.default.fileExists(atPath: fileURL.path) else { return }

        let backupURL = PakBackup.destination(for: fileURL)
        var coordinationError: NSError?
        var copyError: Error?
        NSFileCoordinator(filePresenter: nil).coordinate(
            readingItemAt: fileURL,
            options: [.withoutChanges],
            writingItemAt: backupURL,
            options: [.forReplacing],
            error: &coordinationError
        ) { readURL, writeURL in
            do {
                try PakBackup.write(from: readURL, to: writeURL)
            } catch {
                copyError = error
            }
        }

        if let failure = coordinationError ?? copyError {
            reportBackupFailure(failure, at: backupURL)
        }
    }

    /*
     * A backup that cannot be written has to say so. The save the user asked for
     * still goes through, but the preference must not quietly do nothing. One
     * notice is enough: the cause will not change from one save to the next.
     */
    private func reportBackupFailure(_ error: Error, at backupURL: URL) {
        guard !hasReportedBackupFailure else { return }
        hasReportedBackupFailure = true
        let name = backupURL.lastPathComponent
        let reason = error.localizedDescription
        DispatchQueue.main.async {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "PakScape could not write the backup \u{201C}\(name)\u{201D}."
            alert.informativeText = reason + "\n\n"
                + "A backup is written beside the "
                + "archive, so this can happen when the folder it sits in is "
                + "read-only. Turn the backup off in Settings, or move the archive "
                + "somewhere writable."
            alert.addButton(withTitle: "OK")
            alert.runModal()
        }
    }
}

extension PakFile {
    func documentSnapshot() -> PakFile {
        func copyNode(_ node: PakNode) -> PakNode {
            let copy = PakNode(name: node.name, entry: node.entry, id: node.id)
            copy.localData = node.localData
            if let children = node.children {
                copy.children = children.map(copyNode)
            } else {
                copy.children = nil
            }
            return copy
        }

        let copy = PakFile(
            name: name,
            data: data,
            entries: entries,
            root: copyNode(root)
        )
        copy.version = version
        return copy
    }
}
