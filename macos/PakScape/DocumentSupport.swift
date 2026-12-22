import AppKit
import Darwin

enum PakBackup {
    // Sandboxed related items must share the document's stem. Each format
    // gets its own declared extension so mod.pak and mod.pk3 never collide.
    static func destination(for source: URL) -> URL {
        source.deletingPathExtension().appendingPathExtension(source.pathExtension.lowercased() + "bak")
    }

    static func write(from source: URL, to destination: URL) throws {
        let manager = FileManager.default
        let sourceValues = try source.resourceValues(forKeys: [.isRegularFileKey, .isSymbolicLinkKey])
        guard sourceValues.isRegularFile == true, sourceValues.isSymbolicLink != true else {
            throw CocoaError(.fileReadUnknown)
        }
        // fileExists follows symlinks and misses a dangling one.
        do {
            let attributes = try manager.attributesOfItem(atPath: destination.path)
            guard attributes[.type] as? FileAttributeType == .typeRegular else {
                throw CocoaError(.fileWriteFileExists)
            }
        } catch CocoaError.fileReadNoSuchFile {
            // First backup of this archive.
        }

        // The coordinator grants access to the exact sibling only. Stage on
        // the same volume and commit in one rename, which cannot replace a folder.
        let staging = try manager.url(for: .itemReplacementDirectory, in: .userDomainMask,
                                      appropriateFor: destination, create: true)
        defer { try? manager.removeItem(at: staging) }
        let copy = staging.appendingPathComponent("backup")
        try manager.copyItem(at: source, to: copy)
        guard rename(copy.path, destination.path) == 0 else {
            throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
        }
    }
}

enum PakTemporaryExports {
    nonisolated private static let prefix = "PakScape-Transfer-"

    static func create(in base: URL = FileManager.default.temporaryDirectory) throws -> URL {
        let directory = base.appendingPathComponent(prefix + UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false,
                                                attributes: [.posixPermissions: 0o700])
        return directory
    }

    // Finder and external editors can consume URLs after the window closes.
    // Retire only our own expired transfers on a later launch.
    nonisolated static func clean(
        in base: URL = FileManager.default.temporaryDirectory,
        preserving clipboardURLs: @MainActor @Sendable () -> [URL]
    ) async {
        let manager = FileManager.default
        let keys: Set<URLResourceKey> = [.isDirectoryKey, .isSymbolicLinkKey, .contentModificationDateKey]
        guard let entries = try? manager.contentsOfDirectory(at: base, includingPropertiesForKeys: Array(keys)) else {
            return
        }
        var protected: Set<String>?
        let cutoff = Date(timeIntervalSinceNow: -86_400)
        for entry in entries {
            let name = entry.lastPathComponent
            guard name.hasPrefix(prefix),
                  UUID(uuidString: String(name.dropFirst(prefix.count))) != nil,
                  let values = try? entry.resourceValues(forKeys: keys),
                  values.isDirectory == true, values.isSymbolicLink != true,
                  let modified = values.contentModificationDate, modified < cutoff else { continue }
            // Only consult the clipboard if something is actually due for removal.
            if protected == nil {
                let urls = await clipboardURLs()
                protected = Set(urls.flatMap(\.pathComponents).filter { $0.hasPrefix(prefix) })
            }
            guard protected?.contains(name) == false else { continue }
            try? manager.removeItem(at: entry)
        }
    }
}

@MainActor
enum PakTextEditing {
    static func perform(_ key: String, in responder: NSResponder?) -> Bool {
        guard let editor = responder as? NSTextView, editor.isEditable else { return false }
        switch key {
        case "a": editor.selectAll(nil)
        case "x": editor.cut(nil)
        case "c": editor.copy(nil)
        case "v": editor.paste(nil)
        case "\u{7f}": editor.deleteToBeginningOfLine(nil)
        default: return false
        }
        return true
    }
}
