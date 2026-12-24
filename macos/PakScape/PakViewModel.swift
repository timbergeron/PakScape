import SwiftUI
import AppKit
import Combine
import ImageIO
import QuickLookThumbnailing
import UniformTypeIdentifiers

private enum QuickLookPreparationError: LocalizedError {
    case tooManyItems(maximum: Int)
    case fileTooLarge(name: String, maximumSize: Int)
    case selectionTooLarge(maximumSize: Int)

    var errorDescription: String? {
        switch self {
        case .tooManyItems(let maximum):
            return "Quick Look supports up to \(maximum) selected items at a time."
        case .fileTooLarge(let name, let maximumSize):
            return "“\(name)” is larger than the \(formattedSize(maximumSize)) preview limit."
        case .selectionTooLarge(let maximumSize):
            return "The selection is larger than the \(formattedSize(maximumSize)) combined preview limit."
        }
    }

    private func formattedSize(_ bytes: Int) -> String {
        ByteCountFormatter.string(fromByteCount: Int64(bytes), countStyle: .file)
    }
}

private actor ThumbnailWorkLimiter {
    private let maximumConcurrentWork: Int
    private var activeWork = 0
    private var waiters: [CheckedContinuation<Void, Never>] = []

    init(maximumConcurrentWork: Int) {
        self.maximumConcurrentWork = maximumConcurrentWork
    }

    func acquire() async {
        if activeWork < maximumConcurrentWork {
            activeWork += 1
            return
        }

        await withCheckedContinuation { continuation in
            waiters.append(continuation)
        }
    }

    func release() {
        if waiters.isEmpty {
            activeWork = max(0, activeWork - 1)
        } else {
            waiters.removeFirst().resume()
        }
    }
}

final class PakViewModel: NSObject, ObservableObject {
    @Published var pakFile: PakFile?
    @Published var currentFolder: PakNode? { // Directory shown in right pane
        didSet {
            handleNavigationChange(from: oldValue, to: currentFolder)
        }
    }
    @Published var selectedFile: PakNode?  // File selected in right pane (first of selection for backward compatibility)
    @Published var selectedNodes: [PakNode] = [] // Multi-selection support
    @Published private(set) var selectionResetVersion = UUID()
    @Published private var backStack: [PakNode] = []
    @Published private var forwardStack: [PakNode] = []
    private(set) var isEditable: Bool
    private static var sharedClipboard: ClipboardPayload?
    private var clipboard: ClipboardPayload? {
        get {
            guard let payload = Self.sharedClipboard else { return nil }
            if NSPasteboard.general.changeCount != payload.pasteboardChangeCount {
                Self.sharedClipboard = nil
                return nil
            }
            return payload
        }
        set { Self.sharedClipboard = newValue }
    }
    static let archiveDragType = NSPasteboard.PasteboardType("com.timbergeron.pakscape.archive-item-drag")
    private var draggedArchiveItemIDs: Set<PakNode.ID> = []
    private var archiveDropTarget: (id: PakNode.ID, version: UUID, move: PakTreeMove?)?
    private static let previewableAudioExtensions: Set<String> = [
        "wav", "mp3", "flac", "ogg", "opus", "it", "s3m", "xm", "mod", "umx",
    ]
    private static let renderedQuickLookExtensions: Set<String> = ["bsp", "lmp", "mdl", "pcx", "spr", "spr32", "tga", "wad"]
    private static let companionThumbnailExtensions: Set<String> = [
        "md5mesh", "md5anim", "mesh", "anim",
    ]
    private static let textQuickLookExtensions: Set<String> = [
        "arena", "cfg", "csv", "def", "ent", "fgd", "ini", "json", "loc", "log",
        "lst", "map", "md", "menu", "pts", "qc", "rc", "rtlights", "scr", "shader",
        "skin", "src", "txt", "xml", "yaml", "yml",
    ]
    private static let maximumPreviewFileSize = 128 * 1_024 * 1_024
    private static let maximumNativeThumbnailFileSize = 32 * 1_024 * 1_024
    private static let maximumTextThumbnailBytes = 2 * 1_024 * 1_024
    private static let nativeThumbnailWorkLimiter = ThumbnailWorkLimiter(maximumConcurrentWork: 4)
    private static let maximumPendingNativeThumbnailRequests = 32
    private static let maximumQuickLookSelectionSize = 256 * 1_024 * 1_024
    private static let maximumQuickLookItemCount = 1_000
    private static let maximumUndoLevels = 50
    private weak var undoManager: UndoManager?
    private var documentDidChange: ((PakFile) -> Void)?
    private var isNavigatingHistory = false
    private var audioPreviewPlayer: NativeAudioPlayer?
    private var audioPreviewTimer: Timer?
    private var audioPreviewNodeID: PakNode.ID?
    private var audioPreviewProgress: Double = 0
    private var previewImageCacheVersion: UUID?
    private var previewImageCacheUsesDarkAppearance: Bool?
    private let previewImageCache = PakThumbnailCache<NSImage>()
    private var previewImageMisses: Set<PakNode.ID> = []
    private var previewImageRequests: [PakNode.ID: Task<Void, Never>] = [:]
    private var detailsTextCacheVersion: UUID?
    private var detailsTextCache: [PakNode.ID: String] = [:]
    private let archiveSearchCache = PakArchiveSearchCache()

    var canNavigateBack: Bool {
        !backStack.isEmpty
    }

    var canNavigateForward: Bool {
        !forwardStack.isEmpty
    }

    var canNavigateToParent: Bool {
        guard let current = currentFolder, let root = pakFile?.root else { return false }
        return current !== root
    }

    var canOpenSelectedFolder: Bool {
        guard let selected = selectedFile else { return false }
        return selected.isFolder
    }

    var canCut: Bool {
        isEditable && !selectedNodes.isEmpty
    }

    var canCopy: Bool {
        !selectedNodes.isEmpty
    }

    /* Reads the watcher's cached answer rather than the pasteboard: SwiftUI
     * evaluates this for every Edit menu and context menu pass, and the watcher is
     * also what makes those passes happen after the clipboard changes. */
    var canPaste: Bool {
        guard isEditable, currentFolder != nil else { return false }
        if clipboard != nil { return true }
        return PasteboardWatcher.shared.containsFileURLs
    }

    init(pakFile: PakFile?, isEditable: Bool = true) {
        self.pakFile = pakFile
        self.isEditable = isEditable
        super.init()
        resetNavigation(to: pakFile?.root)
    }

    deinit {
        previewImageRequests.values.forEach { $0.cancel() }
        stopAudioPreview()
    }

    func connectDocument(
        undoManager: UndoManager?,
        onChange: @escaping (PakFile) -> Void
    ) {
        self.undoManager = undoManager
        if let undoManager, undoManager.levelsOfUndo == 0 {
            undoManager.levelsOfUndo = Self.maximumUndoLevels
        }
        documentDidChange = onChange
    }

    func updateEditableState(_ isEditable: Bool) {
        self.isEditable = isEditable
        objectWillChange.send()
    }

    struct AudioPreviewVisualState {
        let isCurrent: Bool
        let isPlaying: Bool
        let progress: Double

        static let inactive = AudioPreviewVisualState(isCurrent: false, isPlaying: false, progress: 0)
    }

    private final class ClipboardPayload {
        let nodes: [PakNode]       // Deep copies used as templates for pasting
        let isCut: Bool
        let originalIDs: [PakNode.ID]
        let exportedURLs: [URL]    // Temp file URLs for Finder paste
        let pasteboardChangeCount: Int
        weak var sourceModel: PakViewModel?

        init(
            nodes: [PakNode],
            isCut: Bool,
            originalIDs: [PakNode.ID],
            exportedURLs: [URL],
            pasteboardChangeCount: Int,
            sourceModel: PakViewModel?
        ) {
            self.nodes = nodes
            self.isCut = isCut
            self.originalIDs = originalIDs
            self.exportedURLs = exportedURLs
            self.pasteboardChangeCount = pasteboardChangeCount
            self.sourceModel = sourceModel
        }
    }

    func exportToTemporaryLocation(node: PakNode) throws -> URL {
        try exportSelectionToTemporaryLocation(nodes: [node])
    }

    func toggleQuickLook(for nodes: [PakNode]) {
        if SkyboxPreviewPresenter.shared.isVisible {
            SkyboxPreviewPresenter.shared.hide()
            return
        }

        if ModelPreviewPresenter.shared.isVisible {
            ModelPreviewPresenter.shared.hide()
            return
        }

        if PakQuickLook.shared.isVisible {
            PakQuickLook.shared.hide()
            return
        }

        guard !nodes.isEmpty else { return }

        /* Models get a live viewer; everything else stays with Quick Look. */
        if showModelPreview(for: nodes) {
            return
        }

        do {
            let items = try prepareQuickLookItems(for: nodes)
            PakQuickLook.shared.show(items: items)
        } catch {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "Unable to Preview Selection"
            alert.informativeText = error.localizedDescription
            alert.runModal()
        }
    }

    func canPreviewSkybox(_ node: PakNode) -> Bool {
        skyboxFaceSet(for: node) != nil
    }

    func showSkyboxPreview(for node: PakNode) {
        guard let faceSet = skyboxFaceSet(for: node) else { return }

        do {
            let images = try faceSet.sceneKitFaceNodes.map { faceNode -> NSImage in
                let data = try PakNodeData.data(for: faceNode, originalData: pakFile?.data)
                guard let image = renderPreviewImage(fileName: faceNode.name, data: data) else {
                    throw PakImageConversionError.invalidImage
                }
                return image
            }

            let imageSizes = images.compactMap { image -> NSSize? in
                guard let cgImage = image.cgImage(forProposedRect: nil, context: nil, hints: nil) else {
                    return nil
                }
                return NSSize(width: cgImage.width, height: cgImage.height)
            }
            guard images.count == PakSkyboxFaceSet.Face.allCases.count,
                  imageSizes.count == images.count,
                  let firstSize = imageSizes.first,
                  firstSize.width == firstSize.height,
                  imageSizes.allSatisfy({ $0 == firstSize }) else {
                throw PakError.unknown("Skybox faces must be square images with matching dimensions.")
            }

            PakQuickLook.shared.hide()
            ModelPreviewPresenter.shared.hide()
            SkyboxPreviewPresenter.shared.show(
                item: SkyboxPreviewItem(
                    name: faceSet.name,
                    images: images,
                    returnToImage: { [weak self] in
                        self?.showImagePreview(for: node)
                    }
                )
            )
        } catch {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "Unable to Preview Skybox"
            alert.informativeText = error.localizedDescription
            alert.runModal()
        }
    }

    private func showImagePreview(for node: PakNode) {
        do {
            let items = try prepareQuickLookItems(for: [node])
            SkyboxPreviewPresenter.shared.hide()
            ModelPreviewPresenter.shared.hide()
            PakQuickLook.shared.show(items: items)
        } catch {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "Unable to Preview Image"
            alert.informativeText = error.localizedDescription
            alert.runModal()
        }
    }

    private func skyboxFaceSet(for node: PakNode) -> PakSkyboxFaceSet? {
        guard let root = pakFile?.root,
              let folder = parentNode(of: node, in: root) else {
            return nil
        }
        guard let faceSet = PakSkyboxFaceSet(selected: node, siblings: folder.children ?? []) else {
            return nil
        }
        let sizes = faceSet.faces.values.map(\.fileSize)
        guard sizes.allSatisfy({ $0 <= Self.maximumPreviewFileSize }),
              sizes.reduce(0, +) <= Self.maximumQuickLookSelectionSize else {
            return nil
        }
        return faceSet
    }

    /// Handles opening formats PakScape has a better destination for than whichever
    /// application happens to claim the extension. Models use the interactive viewer, LMP
    /// images use the rendered Quick Look path, and demos go to the web player. Returns
    /// false when the caller should fall back to the default application.
    @discardableResult
    func handleOpen(for node: PakNode) -> Bool {
        if showModelPreview(for: [node]) {
            return true
        }

        if canPlayDemoInBrowser(node) {
            playDemoInBrowser(node)
            return true
        }

        let fileExtension = (node.name as NSString).pathExtension.lowercased()
        guard !node.isFolder,
              node.fileSize <= Self.maximumPreviewFileSize,
              fileExtension == "lmp" else {
            return false
        }

        do {
            let items = try prepareQuickLookItems(for: [node])
            ModelPreviewPresenter.shared.hide()
            SkyboxPreviewPresenter.shared.hide()
            PakQuickLook.shared.show(items: items)
        } catch {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "Unable to Preview Selection"
            alert.informativeText = error.localizedDescription
            alert.runModal()
        }
        return true
    }

    /// Opens the interactive viewer when every selected file is a model, which is
    /// also what double-clicking a model does. Returns false for anything else.
    @discardableResult
    func showModelPreview(for nodes: [PakNode]) -> Bool {
        guard let items = modelPreviewItems(for: nodes) else { return false }

        if PakQuickLook.shared.isVisible {
            PakQuickLook.shared.hide()
        }
        SkyboxPreviewPresenter.shared.hide()
        ModelPreviewPresenter.shared.show(items: items)
        return true
    }

    /// Returns items only when every selected file is a model, so a mixed
    /// selection keeps Quick Look's own navigation instead of being split up.
    private func modelPreviewItems(for nodes: [PakNode]) -> [ModelPreviewItem]? {
        let files = nodes.filter { !$0.isFolder }
        guard !files.isEmpty, files.count == nodes.count else { return nil }

        let extensions = files.map { ($0.name as NSString).pathExtension.lowercased() }
        guard extensions.allSatisfy({ QuakeModelFormats.supports(fileExtension: $0) }),
              files.allSatisfy({ $0.fileSize <= Self.maximumPreviewFileSize }) else {
            return nil
        }

        let archiveFiles = pakFile.map { QuakeModelTextureResolver.archiveFiles(root: $0.root) } ?? [:]
        var items: [ModelPreviewItem] = []
        items.reserveCapacity(files.count)

        for (node, fileExtension) in zip(files, extensions) {
            guard let data = extractData(for: node) else { return nil }

            /* Only a BSP brush model belongs here; a level keeps its flat overview. */
            if fileExtension == "bsp", !QuakeModelFormats.isBrushModel(data: data) {
                return nil
            }

            let path = pakFile.flatMap { archivePath(for: node, in: $0.root) } ?? node.entry?.name ?? node.name
            let resolver = QuakeModelTextureResolver(
                files: archiveFiles,
                folderPath: (path as NSString).deletingLastPathComponent,
                baseName: (node.name as NSString).deletingPathExtension,
                loadData: { [weak self] textureNode in self?.extractData(for: textureNode) },
                decodeImage: { [weak self] name, textureData in
                    self?.modelTextureImage(fileName: name, data: textureData)
                }
            )

            items.append(
                ModelPreviewItem(
                    name: node.name,
                    data: data,
                    fileExtension: fileExtension,
                    resolver: resolver,
                    fallbackImage: { [weak self] in
                        self?.renderPreviewImage(fileName: node.name, data: data)
                    }
                )
            )
        }

        return items
    }

    private func archivePath(for target: PakNode, in node: PakNode, prefix: String = "") -> String? {
        for child in node.children ?? [] {
            let childPath = prefix.isEmpty ? child.name : "\(prefix)/\(child.name)"
            if child === target {
                return childPath
            }
            if child.isFolder, let found = archivePath(for: target, in: child, prefix: childPath) {
                return found
            }
        }
        return nil
    }

    /// Skins can be Quake images or ordinary ones, so both decoders are tried.
    private func modelTextureImage(fileName: String, data: Data) -> NSImage? {
        renderPreviewImage(fileName: fileName, data: data)
            ?? NativeImagePreviewRenderer.renderImage(data: data)
    }

    private func prepareQuickLookItems(for nodes: [PakNode]) throws -> [PakQuickLookItem] {
        guard nodes.count <= Self.maximumQuickLookItemCount else {
            throw QuickLookPreparationError.tooManyItems(maximum: Self.maximumQuickLookItemCount)
        }

        var totalSize = 0
        for node in nodes where !node.isFolder {
            guard node.fileSize <= Self.maximumPreviewFileSize else {
                throw QuickLookPreparationError.fileTooLarge(
                    name: node.name,
                    maximumSize: Self.maximumPreviewFileSize
                )
            }

            let newTotal = totalSize.addingReportingOverflow(node.fileSize)
            guard !newTotal.overflow, newTotal.partialValue <= Self.maximumQuickLookSelectionSize else {
                throw QuickLookPreparationError.selectionTooLarge(
                    maximumSize: Self.maximumQuickLookSelectionSize
                )
            }
            totalSize = newTotal.partialValue
        }

        var items: [PakQuickLookItem] = []
        items.reserveCapacity(nodes.count)

        do {
            for node in nodes {
                items.append(try prepareQuickLookItem(for: node))
            }
            return items
        } catch {
            let cleanupURLs = Set(items.map(\.cleanupURL))
            for url in cleanupURLs {
                try? FileManager.default.removeItem(at: url)
            }
            throw error
        }
    }

    private func prepareQuickLookItem(for node: PakNode) throws -> PakQuickLookItem {
        try PakPathValidator.validateNodeName(node.name)

        let fileManager = FileManager.default
        let base = fileManager.temporaryDirectory
            .appendingPathComponent("PakScape-QuickLook-" + UUID().uuidString, isDirectory: true)
        try fileManager.createDirectory(
            at: base,
            withIntermediateDirectories: false,
            attributes: [.posixPermissions: 0o700]
        )

        do {
            if node.isFolder {
                let destination = base.appendingPathComponent(node.name, isDirectory: true)
                try fileManager.createDirectory(at: destination, withIntermediateDirectories: false)
                return PakQuickLookItem(url: destination, title: node.name, cleanupURL: base)
            }

            let data = try PakNodeData.data(for: node, originalData: pakFile?.data)
            let ext = (node.name as NSString).pathExtension.lowercased()
            let viewSkybox = quickLookSkyboxAction(for: node)

            if Self.textQuickLookExtensions.contains(ext) {
                let destination = base.appendingPathComponent("preview.txt")
                try data.write(to: destination, options: .atomic)
                return PakQuickLookItem(url: destination, title: node.name, cleanupURL: base)
            }

            if Self.renderedQuickLookExtensions.contains(ext),
               let pngData = quickLookPNGData(fileName: node.name, data: data) {
                let destination = base.appendingPathComponent("preview.png")
                try pngData.write(to: destination, options: .atomic)
                let bspLevelData = ext == "bsp" && !QuakeModelFormats.isBrushModel(data: data)
                    ? data
                    : nil
                return PakQuickLookItem(
                    url: destination,
                    title: node.name,
                    cleanupURL: base,
                    bspLevelData: bspLevelData,
                    viewSkybox: viewSkybox
                )
            }

            let destination = base.appendingPathComponent(node.name)
            try data.write(to: destination, options: .atomic)
            return PakQuickLookItem(
                url: destination,
                title: node.name,
                cleanupURL: base,
                viewSkybox: viewSkybox
            )
        } catch {
            try? fileManager.removeItem(at: base)
            throw error
        }
    }

    private func pngData(for image: NSImage) -> Data? {
        guard let cgImage = image.cgImage(forProposedRect: nil, context: nil, hints: nil) else {
            return nil
        }
        let output = NSMutableData()
        guard let destination = CGImageDestinationCreateWithData(
            output,
            UTType.png.identifier as CFString,
            1,
            nil
        ) else {
            return nil
        }
        CGImageDestinationAddImage(destination, cgImage, nil)
        guard CGImageDestinationFinalize(destination) else { return nil }
        return output as Data
    }

    private func quickLookPNGData(fileName: String, data: Data) -> Data? {
        autoreleasepool {
            /* Quick Look lists every WAD entry by name; list thumbnails keep the compact sheet. */
            let isWad = (fileName as NSString).pathExtension.lowercased() == "wad"
            let gallery = isWad
                ? WadPreviewRenderer.galleryImage(data: data, appearance: pakScapePreviewAppearance())
                : nil
            guard let image = gallery ?? renderPreviewImage(fileName: fileName, data: data) else {
                return nil
            }
            return pngData(for: image)
        }
    }

    private func quickLookSkyboxAction(for node: PakNode) -> (() -> Void)? {
        guard canPreviewSkybox(node) else { return nil }
        return { [weak self] in
            self?.showSkyboxPreview(for: node)
        }
    }

    func openInDefaultApp(node: PakNode) {
        guard !node.isFolder else { return }

        do {
            let url = try exportToTemporaryLocation(node: node)
            if !NSWorkspace.shared.open(url) {
                try? FileManager.default.removeItem(at: url.deletingLastPathComponent())
                throw PakError.unknown("No application could open this file.")
            }
        } catch {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "Unable to open \(node.name)"
            alert.informativeText = error.localizedDescription
            alert.runModal()
        }
    }

    func canPlayDemoInBrowser(_ node: PakNode) -> Bool {
        guard !node.isFolder,
              node.fileSize <= DemoPlaybackHandoff.maximumSessionBytes else { return false }
        return (node.name as NSString).pathExtension.lowercased() == "dem"
    }

    /// Publishes the demo on a loopback socket and opens the web player on it. The demo is
    /// never uploaded: the browser fetches it back from this machine.
    func playDemoInBrowser(_ node: PakNode) {
        guard canPlayDemoInBrowser(node) else { return }

        if UserDefaults.standard.bool(forKey: PakScapePreferencesKey.useQuakeEngineForDemos),
           let enginePath = UserDefaults.standard.string(forKey: PakScapePreferencesKey.quakeEnginePath),
           !enginePath.isEmpty {
            do {
                try playDemoInEngine(node, enginePath: enginePath)
            } catch {
                let alert = NSAlert(error: error)
                alert.alertStyle = .warning
                alert.messageText = "Unable to Launch Quake Engine"
                alert.runModal()
            }
            return
        }

        do {
            let data = try PakNodeData.data(for: node, originalData: pakFile?.data)
            let summary = QuakeDemoInspector.inspect(data)
            let url = try DemoPlaybackHandoff.launchURL(
                demo: DemoPlaybackAsset(fileName: node.name, data: data),
                packages: DemoPlaybackHandoff.archivePackages(
                    pakFile: pakFile,
                    maps: summary?.segments.map { $0.map } ?? [],
                    maximumBytes: DemoPlaybackHandoff.maximumSessionBytes - data.count
                ),
                summary: summary
            )
            NSWorkspace.shared.open(url)
        } catch {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = "Unable to Play \(node.name)"
            alert.informativeText = error.localizedDescription
            alert.runModal()
        }
    }

    private func playDemoInEngine(_ node: PakNode, enginePath: String) throws {
        guard FileManager.default.isExecutableFile(atPath: enginePath) else {
            throw PakError.unknown("The selected Quake engine is not executable.")
        }
        guard let root = pakFile?.root else {
            throw PakError.unknown("The archive is no longer available.")
        }

        let fileManager = FileManager.default
        let temporaryRoot = fileManager.temporaryDirectory
            .appendingPathComponent("PakScape-EngineDemo-\(UUID().uuidString)", isDirectory: true)
        try fileManager.createDirectory(at: temporaryRoot, withIntermediateDirectories: false)
        do {
            try PakFilesystemExporter.export(
                root: root,
                originalData: pakFile?.data,
                to: temporaryRoot
            )
            let relativeDemoPath = node.entry?.name ?? node.name
            let demoURL = temporaryRoot.appendingPathComponent(relativeDemoPath)
            guard fileManager.fileExists(atPath: demoURL.path) else {
                throw PakError.unknown("The selected demo could not be staged for the engine.")
            }

            let process = Process()
            process.executableURL = URL(fileURLWithPath: enginePath)
            process.currentDirectoryURL = temporaryRoot
            process.arguments = ["+playdemo", demoURL.path]
            process.terminationHandler = { _ in
                try? fileManager.removeItem(at: temporaryRoot)
            }
            try process.run()
        } catch {
            try? fileManager.removeItem(at: temporaryRoot)
            throw error
        }
    }

    func canPreviewAudio(_ node: PakNode) -> Bool {
        guard !node.isFolder, node.fileSize <= Self.maximumPreviewFileSize else { return false }

        let ext = (node.name as NSString).pathExtension.lowercased()
        guard !ext.isEmpty else { return false }

        return Self.previewableAudioExtensions.contains(ext)
    }

    func audioPreviewState(for node: PakNode) -> AudioPreviewVisualState {
        guard canPreviewAudio(node), audioPreviewNodeID == node.id else {
            return .inactive
        }

        return AudioPreviewVisualState(
            isCurrent: true,
            isPlaying: audioPreviewPlayer?.isPlaying == true,
            progress: audioPreviewProgress
        )
    }

    func toggleAudioPreview(for node: PakNode) {
        guard canPreviewAudio(node), !node.isFolder else { return }

        if audioPreviewNodeID == node.id, audioPreviewPlayer?.isPlaying == true {
            stopAudioPreview()
            return
        }

        guard let data = extractData(for: node) else { return }

        stopAudioPreview()

        do {
            let fileExtension = (node.name as NSString).pathExtension.lowercased()
            let player = try NativeAudioPlayer(data: data, fileExtension: fileExtension)

            audioPreviewPlayer = player
            audioPreviewNodeID = node.id
            audioPreviewProgress = 0

            try player.play()
            startAudioPreviewTimer()
            postAudioPreviewStateDidChange()
        } catch {
            stopAudioPreview()
        }
    }

    func stopAudioPreview() {
        audioPreviewTimer?.invalidate()
        audioPreviewTimer = nil

        audioPreviewPlayer?.pause()
        audioPreviewPlayer = nil

        let hadState = audioPreviewNodeID != nil || audioPreviewProgress > 0
        audioPreviewNodeID = nil
        audioPreviewProgress = 0

        if hadState {
            postAudioPreviewStateDidChange()
        }
    }

    @discardableResult
    func rename(node: PakNode, to newName: String) -> Bool {
        guard isEditable else { return false }
        let trimmed = newName.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else {
            presentWarning(title: "Invalid Name", message: "Names cannot be empty.")
            return false
        }

        guard trimmed != node.name else { return true }

        guard PakPathValidator.isSafeNodeName(trimmed) else {
            presentWarning(
                title: "Invalid Name",
                message: "Names cannot be '.', '..', or contain slashes or control characters."
            )
            return false
        }

        if let root = pakFile?.root,
           let parent = parentNode(of: node, in: root),
           parent.children?.contains(where: {
               $0 !== node && $0.name.caseInsensitiveCompare(trimmed) == .orderedSame
           }) == true {
            presentWarning(
                title: "Name Already in Use",
                message: "An item named '\(trimmed)' already exists in this folder."
            )
            return false
        }

        applyRename(node: node, name: trimmed, actionName: "Rename")
        return true
    }

    private func presentWarning(title: String, message: String) {
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = title
        alert.informativeText = message
        alert.runModal()
    }

    func exportSelectionToTemporaryLocation(nodes: [PakNode]) throws -> URL {
        guard !nodes.isEmpty else {
            throw PakError.unknown("No items were selected for export.")
        }
        let base = try PakTemporaryExports.create()
        do {
            for node in nodes {
                try PakPathValidator.validateNodeName(node.name)
                let destination = base.appendingPathComponent(node.name, isDirectory: node.isFolder)
                try PakFilesystemExporter.export(node: node, originalData: pakFile?.data, to: destination)
            }
            if nodes.count == 1, let first = nodes.first {
                return base.appendingPathComponent(first.name, isDirectory: first.isFolder)
            }
            return base
        } catch {
            try? FileManager.default.removeItem(at: base)
            throw error
        }
    }

    func copySelection() {
        createClipboard(isCut: false)
    }

    func cutSelection() {
        guard isEditable else { return }
        createClipboard(isCut: true)
    }

    @discardableResult
    func pasteIntoCurrentFolder() -> [PakNode] {
        guard isEditable, let destination = currentFolder,
              let root = pakFile?.root,
              let destinationDepth = PakTreeMutation.depth(of: destination, in: root) else { return [] }

        if let payload = clipboard {
            let isSameDocumentMove = payload.isCut && payload.sourceModel === self
            let removedPlacements: [PakNodePlacement]
            let templates: [PakNode]
            let residents: [PakNode]
            do {
                if isSameDocumentMove {
                    let placements = try PakTreeMutation.validatedMovePlacements(
                        for: Set(payload.originalIDs), in: root, to: destination
                    )
                    removedPlacements = placements.filter { $0.parent !== destination }
                    residents = placements.filter { $0.parent === destination }.map { $0.node }
                    // Read the live nodes so renames and changes made after Cut survive.
                    templates = removedPlacements.map { $0.node }
                } else {
                    var budget = try PakImportBudget(existingRoot: root)
                    for template in payload.nodes {
                        try budget.registerTree(template, depth: destinationDepth + 1)
                    }
                    removedPlacements = []
                    residents = []
                    templates = payload.nodes
                }
            } catch {
                presentWarning(title: "Couldn’t Paste Items", message: error.localizedDescription)
                return []
            }

            if isSameDocumentMove, templates.isEmpty {
                consumeCutPayload(payload)
                selectedNodes = residents
                selectedFile = residents.first
                return residents
            }
            PakTreeMutation.apply(removing: removedPlacements, inserting: [])

            var inserted: [PakNode] = []
            for template in templates {
                let clone = cloneNode(template)
                clone.name = availableName(for: clone.name, in: destination)
                insert(node: clone, into: destination)
                inserted.append(clone)
            }

            sortFolder(destination)
            let insertedPlacements = PakTreeMutation.placements(for: inserted, in: destination)
            registerTreeUndo(
                removing: insertedPlacements,
                inserting: removedPlacements,
                actionName: removedPlacements.isEmpty ? "Paste" : "Move"
            )
            notifyDocumentChanged()

            if payload.isCut {
                consumeCutPayload(payload)
            }

            selectedNodes = residents + inserted
            selectedFile = selectedNodes.first
            return selectedNodes
        }

        let urls = pasteboardFileURLs()
        guard !urls.isEmpty else { return [] }
        let inserted = pasteFileURLs(urls, into: destination)
        return inserted
    }

    /* A cut is used up by its paste, as in Finder. The pasteboard still holds the
     * copies exported for Finder, though, and while it does Paste stays enabled and
     * a second paste imports those copies as duplicates. Clear it as well, unless
     * something else has written to it since the cut. */
    private func consumeCutPayload(_ payload: ClipboardPayload) {
        clipboard = nil
        let pasteboard = NSPasteboard.general
        if pasteboard.changeCount == payload.pasteboardChangeCount {
            pasteboard.clearContents()
        }
        PasteboardWatcher.shared.refresh()
    }

    private func createClipboard(isCut: Bool) {
        guard !selectedNodes.isEmpty, let root = pakFile?.root else { return }
        let nodes = PakTreeMutation.placements(for: Set(selectedNodes.map { $0.id }), in: root).map { $0.node }
        guard !nodes.isEmpty else { return }

        do {
            let snapshots = try nodes.map { try PakTreeMutation.clipboardSnapshot(of: $0, originalData: pakFile?.data) }
            let exportedURLs = try exportSelectionForPasteboard(nodes: nodes)
            let ids = isCut ? nodes.map { $0.id } : []
            prepareFinderPasteboard(with: exportedURLs)
            clipboard = ClipboardPayload(
                nodes: snapshots,
                isCut: isCut,
                originalIDs: ids,
                exportedURLs: exportedURLs,
                pasteboardChangeCount: NSPasteboard.general.changeCount,
                sourceModel: isCut ? self : nil
            )
            // This app just wrote the pasteboard, so take the new count now.
            PasteboardWatcher.shared.refresh()
        } catch {
            let alert = NSAlert(error: error)
            alert.alertStyle = .warning
            alert.messageText = "Copy failed"
            alert.informativeText = error.localizedDescription
            alert.runModal()
        }
    }

    private func cloneNode(_ node: PakNode) -> PakNode {
        let copy = PakNode(name: node.name)
        if node.isFolder {
            copy.children = node.children?.map { cloneNode($0) }
        } else {
            copy.localData = node.localData
            copy.entry = node.entry
        }
        return copy
    }

    private func availableName(for originalName: String, in folder: PakNode) -> String {
        let names = Set((folder.children ?? []).map { $0.name.lowercased() })
        return PakTreeMutation.availableName(for: originalName, reservedNames: names)
    }

    private func insert(node: PakNode, into folder: PakNode) {
        if folder.children == nil { folder.children = [] }
        folder.children?.append(node)
    }

    private func findNode(with id: PakNode.ID, in root: PakNode?) -> PakNode? {
        guard let root else { return nil }
        if root.id == id { return root }
        for child in root.children ?? [] {
            if child.id == id {
                return child
            }
            if let found = findNode(with: id, in: child) {
                return found
            }
        }
        return nil
    }

    private func parentNode(of node: PakNode, in root: PakNode) -> PakNode? {
        if root.children?.contains(where: { $0 === node }) == true {
            return root
        }

        for child in root.children ?? [] where child.isFolder {
            if let parent = parentNode(of: node, in: child) {
                return parent
            }
        }

        return nil
    }

    private func pasteboardFileURLs() -> [URL] {
        Self.droppedFileURLs(from: .general)
    }

    private func pasteFileURLs(_ urls: [URL], into folder: PakNode) -> [PakNode] {
        guard isEditable else { return [] }
        var inserted: [PakNode] = []
        let originalPlacements = PakTreeMutation.placements(for: folder.children ?? [], in: folder)
        var replaced: [PakNodePlacement] = []
        var failures: [String] = []
        var budget: PakImportBudget
        do {
            budget = try PakImportBudget(existingRoot: pakFile?.root)
        } catch {
            presentImportFailures([error.localizedDescription])
            return []
        }

        for url in urls {
            let existing = folder.children?.first {
                $0.name.caseInsensitiveCompare(url.lastPathComponent) == .orderedSame
            }
            var replace = false
            if let existing {
                let alert = NSAlert()
                alert.alertStyle = .warning
                alert.messageText = "An item named “\(existing.name)” already exists."
                alert.informativeText = existing.isFolder
                    ? "Do you want to replace the existing folder and all its contents, or keep both items? Stop ends this import; items already added are kept."
                    : "Do you want to replace the existing item, or keep both items? Stop ends this import; items already added are kept."
                alert.addButton(withTitle: "Keep Both")
                alert.addButton(withTitle: "Stop").keyEquivalent = "\u{1b}"
                alert.addButton(withTitle: "Replace")
                let response = alert.runModal()
                if response == .alertThirdButtonReturn {
                    replace = true
                } else if response != .alertFirstButtonReturn {
                    break
                }
            }
            do {
                var candidateBudget = budget
                if replace, let existing {
                    try candidateBudget.unregisterTree(existing)
                }
                let node = try createNodeFromFileURL(url, in: folder, budget: &candidateBudget)
                if replace, let existing {
                    node.name = existing.name
                    if let placement = originalPlacements.first(where: { $0.node.id == existing.id }) {
                        replaced.append(placement)
                    }
                    folder.children?.removeAll { $0.id == existing.id }
                    inserted.removeAll { $0.id == existing.id }
                }
                budget = candidateBudget
                insert(node: node, into: folder)
                inserted.append(node)
            } catch {
                failures.append("\(url.lastPathComponent): \(error.localizedDescription)")
            }
        }

        if !inserted.isEmpty {
            sortFolder(folder)
            let insertedPlacements = PakTreeMutation.placements(for: inserted, in: folder)
            registerTreeUndo(
                removing: insertedPlacements,
                inserting: replaced,
                actionName: "Import"
            )
            notifyDocumentChanged()
        }

        if !failures.isEmpty {
            presentImportFailures(failures)
        }

        selectedNodes = inserted
        selectedFile = inserted.first
        return inserted
    }

    private func createNodeFromFileURL(
        _ url: URL,
        in folder: PakNode,
        budget: inout PakImportBudget
    ) throws -> PakNode {
        let accessedSecurityScope = url.startAccessingSecurityScopedResource()
        defer {
            if accessedSecurityScope {
                url.stopAccessingSecurityScopedResource()
            }
        }

        let resourceKeys: Set<URLResourceKey> = [.isDirectoryKey, .isSymbolicLinkKey]
        let values = try url.resourceValues(forKeys: resourceKeys)
        guard values.isSymbolicLink != true else {
            throw PakError.unsafePath(url.lastPathComponent)
        }
        guard let root = pakFile?.root,
              let destinationDepth = PakTreeMutation.depth(of: folder, in: root),
              destinationDepth + 1 <= PakSafetyLimits.maximumPathDepth else {
            throw PakError.unsafePath(url.lastPathComponent)
        }
        try budget.registerEntry()

        let name = availableName(for: url.lastPathComponent, in: folder)
        try PakPathValidator.validateNodeName(name)

        if values.isDirectory == true {
            let node = PakNode(name: name)
            try PakLoader.buildTree(from: url, into: node, budget: &budget, depth: destinationDepth + 2)
            PakLoader.sortNodeRecursively(node)
            return node
        }

        let data = try PakLoader.readFile(at: url, budget: &budget)
        let node = PakNode(name: name)
        node.localData = data
        return node
    }

    private func presentImportFailures(_ failures: [String]) {
        let shownFailures = failures.prefix(4).joined(separator: "\n")
        let remainingCount = failures.count - min(failures.count, 4)
        let suffix = remainingCount > 0 ? "\n…and \(remainingCount) more." : ""
        presentWarning(
            title: failures.count == 1 ? "Couldn’t Import Item" : "Some Items Weren’t Imported",
            message: shownFailures + suffix
        )
    }

    private func exportSelectionForPasteboard(nodes: [PakNode]) throws -> [URL] {
        guard !nodes.isEmpty else { return [] }

        if nodes.count == 1, let first = nodes.first {
            let url = try exportToTemporaryLocation(node: first)
            return [url]
        }

        let base = try exportSelectionToTemporaryLocation(nodes: nodes)
        return nodes.map { node in
            base.appendingPathComponent(node.name, isDirectory: node.isFolder)
        }
    }

    private func prepareFinderPasteboard(with urls: [URL]) {
        guard !urls.isEmpty else { return }
        let pasteboard = NSPasteboard.general
        pasteboard.clearContents()
        pasteboard.writeObjects(urls as [NSURL])
    }

    func canSaveImageAs(_ node: PakNode) -> Bool {
        guard !node.isFolder else { return false }
        let sourceExtension = (node.name as NSString).pathExtension.lowercased()
        return PakImageConverter.supportedSourceExtensions.contains(sourceExtension)
    }

    func canSaveModelSkinAs(_ node: PakNode) -> Bool {
        !node.isFolder && (node.name as NSString).pathExtension.lowercased() == "mdl"
    }

    func canSaveBspTexturesAs(_ node: PakNode) -> Bool {
        !node.isFolder && (node.name as NSString).pathExtension.lowercased() == "bsp"
    }

    func canSaveWadTexturesAs(_ node: PakNode) -> Bool {
        !node.isFolder && (node.name as NSString).pathExtension.lowercased() == "wad"
    }

    func saveImageAs(_ node: PakNode, format: PakImageFormat) {
        do {
            let sourceData = try PakNodeData.data(for: node, originalData: pakFile?.data)
            let convertedData = try PakImageConverter.convert(
                fileName: node.name,
                data: sourceData,
                to: format
            )

            let sourceName = node.name as NSString
            let outputName = sourceName.deletingPathExtension + "." + format.pathExtension
            let save = NSSavePanel()
            save.nameFieldStringValue = outputName
            if let contentType = UTType(filenameExtension: format.pathExtension) {
                save.allowedContentTypes = [contentType]
            }
            save.canCreateDirectories = true

            save.begin { response in
                guard response == .OK, let outputURL = save.url else { return }
                guard pakScapeConfirmOverwriteIfNeeded(at: outputURL) else { return }
                do {
                    try convertedData.write(to: outputURL, options: .atomic)
                } catch {
                    NSAlert(error: error).runModal()
                }
            }
        } catch {
            NSAlert(error: error).runModal()
        }
    }

    func saveModelSkinsAs(_ node: PakNode, format: PakImageFormat) {
        do {
            let sourceData = try PakNodeData.data(for: node, originalData: pakFile?.data)
            let viewer = try QuakeModelViewer(
                data: sourceData,
                fileExtension: "mdl",
                resolver: nil
            )
            guard viewer.skinCount > 0 else {
                throw PakImageConversionError.invalidImage
            }
            var convertedSkins: [Data] = []
            for skinIndex in 0 ..< viewer.skinCount {
                if skinIndex > 0 {
                    _ = viewer.selectSkin(skinIndex)
                }
                guard let image = viewer.selectedSkinImage() else {
                    throw PakImageConversionError.invalidImage
                }
                convertedSkins.append(try PakImageConverter.convert(image: image, to: format))
            }

            let sourceName = node.name as NSString
            if convertedSkins.count == 1 {
                let outputName = sourceName.deletingPathExtension + "_skin." + format.pathExtension
                let save = NSSavePanel()
                save.title = "Save Model Skin As"
                save.nameFieldStringValue = outputName
                if let contentType = UTType(filenameExtension: format.pathExtension) {
                    save.allowedContentTypes = [contentType]
                }
                save.canCreateDirectories = true
                save.begin { response in
                    guard response == .OK, let outputURL = save.url else { return }
                    do {
                        try convertedSkins[0].write(to: outputURL, options: .atomic)
                    } catch {
                        NSAlert(error: error).runModal()
                    }
                }
            } else {
                // Multi-file exports need a sandbox-approved directory rather than a single-file NSSavePanel.
                let panel = NSOpenPanel()
                panel.title = "Save Model Skins As"
                panel.prompt = "Save"
                panel.canChooseFiles = false
                panel.canChooseDirectories = true
                panel.canCreateDirectories = true
                panel.allowsMultipleSelection = false
                let baseName = Self.safeTextureFileName(sourceName.deletingPathExtension, fallbackIndex: 0)
                panel.begin { response in
                    guard response == .OK, let folder = panel.url else { return }
                    do {
                        let outputURLs = convertedSkins.indices.map { skinIndex in
                            folder.appendingPathComponent(
                                "\(baseName)_skin_\(skinIndex + 1).\(format.pathExtension)"
                            )
                        }
                        for outputURL in outputURLs {
                            guard pakScapeConfirmOverwriteIfNeeded(at: outputURL) else { return }
                        }
                        for (skinIndex, data) in convertedSkins.enumerated() {
                            try data.write(to: outputURLs[skinIndex], options: .atomic)
                        }
                    } catch {
                        NSAlert(error: error).runModal()
                    }
                }
            }
        } catch {
            NSAlert(error: error).runModal()
        }
    }

    func saveBspTexturesAs(_ node: PakNode, format: PakImageFormat) {
        do {
            let sourceData = try PakNodeData.data(for: node, originalData: pakFile?.data)
            let viewer = try QuakeModelViewer(
                data: sourceData,
                fileExtension: "bsp",
                resolver: nil
            )
            let textures = viewer.embeddedTextures()
            guard !textures.isEmpty else {
                throw PakImageConversionError.invalidImage
            }
            let converted = try textures.map {
                (name: $0.name, data: try PakImageConverter.convert(image: $0.image, to: format))
            }

            let panel = NSOpenPanel()
            panel.title = "Save BSP Textures As"
            panel.prompt = "Save"
            panel.canChooseFiles = false
            panel.canChooseDirectories = true
            panel.canCreateDirectories = true
            panel.allowsMultipleSelection = false
            panel.begin { response in
                guard response == .OK, let folder = panel.url else { return }
                do {
                    var usedNames: Set<String> = []
                    let outputs = converted.enumerated().map { index, texture in
                        var baseName = Self.safeTextureFileName(texture.name, fallbackIndex: index)
                        var candidate = baseName
                        var duplicate = 2
                        while usedNames.contains(candidate.lowercased()) {
                            candidate = "\(baseName)_\(duplicate)"
                            duplicate += 1
                        }
                        usedNames.insert(candidate.lowercased())
                        baseName = candidate
                        return folder.appendingPathComponent(
                            "\(baseName).\(format.pathExtension)"
                        )
                    }
                    for outputURL in outputs {
                        guard pakScapeConfirmOverwriteIfNeeded(at: outputURL) else { return }
                    }
                    for (index, texture) in converted.enumerated() {
                        try texture.data.write(to: outputs[index], options: .atomic)
                    }
                } catch {
                    NSAlert(error: error).runModal()
                }
            }
        } catch {
            NSAlert(error: error).runModal()
        }
    }

    func saveWadTexturesAs(_ node: PakNode, format: PakImageFormat) {
        do {
            let sourceData = try PakNodeData.data(for: node, originalData: pakFile?.data)
            let textures = WadPreviewRenderer.textureImages(data: sourceData)
            guard !textures.isEmpty else {
                throw PakError.unknown("The WAD does not contain readable mip textures.")
            }
            let converted = try textures.map {
                (name: $0.name, data: try PakImageConverter.convert(image: $0.image, to: format))
            }

            let panel = NSOpenPanel()
            panel.title = "Save WAD Textures As"
            panel.prompt = "Save"
            panel.canChooseFiles = false
            panel.canChooseDirectories = true
            panel.canCreateDirectories = true
            panel.allowsMultipleSelection = false
            panel.begin { response in
                guard response == .OK, let folder = panel.url else { return }
                do {
                    var usedNames: Set<String> = []
                    let outputs = converted.enumerated().map { index, texture in
                        let baseName = Self.safeTextureFileName(
                            texture.name, fallbackIndex: index)
                        var candidate = baseName
                        var duplicate = 2
                        while usedNames.contains(candidate.lowercased()) {
                            candidate = "\(baseName)_\(duplicate)"
                            duplicate += 1
                        }
                        usedNames.insert(candidate.lowercased())
                        return folder.appendingPathComponent(
                            "\(candidate).\(format.pathExtension)"
                        )
                    }
                    for outputURL in outputs {
                        guard pakScapeConfirmOverwriteIfNeeded(at: outputURL) else { return }
                    }
                    for (index, texture) in converted.enumerated() {
                        try texture.data.write(to: outputs[index], options: .atomic)
                    }
                } catch {
                    NSAlert(error: error).runModal()
                }
            }
        } catch {
            NSAlert(error: error).runModal()
        }
    }

    private static func safeTextureFileName(_ name: String, fallbackIndex: Int) -> String {
        let invalid = CharacterSet(charactersIn: "<>:\"/\\|?*").union(.controlCharacters)
        let pieces = name.components(separatedBy: invalid)
        let cleaned = pieces.joined(separator: "_")
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return cleaned.isEmpty ? "texture\(fallbackIndex + 1)" : cleaned
    }
    
    func extractData(for node: PakNode) -> Data? {
        try? PakNodeData.data(for: node, originalData: pakFile?.data)
    }

    func detailsText(for node: PakNode) -> String {
        guard !node.isFolder else { return "" }

        invalidateDetailsCacheIfNeeded()
        if let cached = detailsTextCache[node.id] {
            return cached
        }

        let data = try? PakNodeData.boundedSource(
            for: node,
            originalData: pakFile?.data,
            maximumLength: PakFormatInspector.inspectionByteLimit(for: node.name)
        ).materialize()
        let summary = PakFormatInspector.detailsColumnSummary(
            fileName: node.name,
            data: data,
            fileSize: node.fileSize
        )
        detailsTextCache[node.id] = summary
        return summary
    }

    /// Searches the whole archive. Repeating a query is free until the archive changes.
    func searchArchive(query: String) -> [PakSearchResult]? {
        guard let pakFile else { return nil }
        return archiveSearchCache.results(
            in: pakFile,
            query: query,
            metadataText: { searchableMetadata(for: $0, in: pakFile) }
        )
    }

    private func searchableMetadata(for node: PakNode, in pakFile: PakFile) -> String {
        guard !node.isFolder else { return "" }

        let data = try? PakNodeData.boundedSource(
            for: node,
            originalData: pakFile.data,
            maximumLength: PakFormatInspector.inspectionByteLimit(for: node.name)
        ).materialize()
        return PakFormatInspector.searchableText(
            fileName: node.name,
            data: data,
            fileSize: node.fileSize
        )
    }

    private func invalidateDetailsCacheIfNeeded() {
        let currentVersion = pakFile?.version
        guard detailsTextCacheVersion != currentVersion else { return }

        detailsTextCacheVersion = currentVersion
        detailsTextCache.removeAll(keepingCapacity: true)
    }

    func previewImage(for node: PakNode) -> NSImage? {
        let previewAppearance = pakScapePreviewAppearance()
        refreshPreviewImageCacheIfNeeded(appearance: previewAppearance)

        let version = pakFile?.version
        if let cachedImage = previewImageCache.image(for: node, version: version, source: {
            thumbnailSource(for: node)
        }) {
            return cachedImage
        }
        if previewImageMisses.contains(node.id) {
            return nil
        }
        if previewImageRequests[node.id] != nil {
            return nil
        }

        guard !node.isFolder, node.fileSize <= Self.maximumPreviewFileSize else {
            previewImageMisses.insert(node.id)
            return nil
        }

        let ext = (node.name as NSString).pathExtension.lowercased()
        let companion = companionThumbnailNode(for: node)
        let source = PakThumbnailSource(node: node, companion: companion)
        if let companion,
           let data = extractData(for: companion),
           let preview = renderCompanionThumbnail(fileName: companion.name, data: data) {
            previewImageCache.store(preview, for: node, version: version, source: source)
            return preview
        }

        let hasCustomRenderer = Self.renderedQuickLookExtensions.contains(ext) ||
            Self.previewableAudioExtensions.contains(ext)
        let nativeContentType = nativeThumbnailContentType(forExtension: ext)
        guard hasCustomRenderer || nativeContentType != nil else {
            previewImageMisses.insert(node.id)
            return nil
        }
        if !hasCustomRenderer,
           let nativeContentType,
           !nativeContentType.conforms(to: .text),
           node.fileSize > Self.maximumNativeThumbnailFileSize {
            previewImageMisses.insert(node.id)
            return nil
        }
        if hasCustomRenderer {
            guard let data = extractData(for: node) else {
                previewImageMisses.insert(node.id)
                return nil
            }
            if let preview = renderPreviewImage(
                fileName: node.name,
                data: data,
                appearance: previewAppearance
            ) {
                previewImageCache.store(preview, for: node, version: version, source: source)
                return preview
            }
        }

        if let nativeContentType {
            requestNativeThumbnail(
                for: node,
                contentType: nativeContentType,
                fileExtension: ext,
                source: source
            )
            return nil
        }

        previewImageMisses.insert(node.id)
        return nil
    }

    private func thumbnailSource(for node: PakNode) -> PakThumbnailSource {
        PakThumbnailSource(node: node, companion: companionThumbnailNode(for: node))
    }

    /// The neighbouring image that stands in for a mesh or animation, which has none of its own.
    private func companionThumbnailNode(for node: PakNode) -> PakNode? {
        let ext = (node.name as NSString).pathExtension.lowercased()
        guard Self.companionThumbnailExtensions.contains(ext),
              let root = pakFile?.root,
              let folder = parentNode(of: node, in: root) else {
            return nil
        }

        let baseName = (node.name as NSString).deletingPathExtension
        let names = [
            "\(baseName)_00_00.png",
            "\(baseName).png",
            "\(baseName)_00_00.lmp",
            "\(baseName).lmp",
        ]
        for name in names {
            if let sibling = folder.children?.first(where: {
                !$0.isFolder && $0.name.caseInsensitiveCompare(name) == .orderedSame
            }) {
                return sibling
            }
        }
        return nil
    }

    private func renderCompanionThumbnail(fileName: String, data: Data) -> NSImage? {
        if (fileName as NSString).pathExtension.caseInsensitiveCompare("lmp") == .orderedSame {
            return LmpPreviewRenderer.renderImage(fileName: fileName, data: data)
        }
        return NativeImagePreviewRenderer.renderImage(data: data)
    }

    func systemIcon(for node: PakNode) -> NSImage {
        if node.isFolder {
            return NSWorkspace.shared.icon(for: .folder)
        }

        let ext = (node.name as NSString).pathExtension.lowercased()
        let contentType = nativeThumbnailContentType(forExtension: ext)
            ?? UTType(filenameExtension: ext)
            ?? .data
        return NSWorkspace.shared.icon(for: contentType)
    }

    private func nativeThumbnailContentType(forExtension ext: String) -> UTType? {
        guard !ext.isEmpty else { return nil }
        if Self.textQuickLookExtensions.contains(ext) {
            return .plainText
        }
        if let contentType = UTType(filenameExtension: ext) {
            if contentType.conforms(to: .image) ||
                contentType.conforms(to: .text) ||
                contentType.conforms(to: .pdf) ||
                contentType.conforms(to: .audiovisualContent) ||
                contentType.conforms(to: .compositeContent) ||
                contentType.conforms(to: .spreadsheet) ||
                contentType.conforms(to: .presentation) ||
                contentType.conforms(to: .threeDContent) {
                return contentType
            }
        }
        return nil
    }

    private func requestNativeThumbnail(
        for node: PakNode,
        contentType: UTType,
        fileExtension: String,
        source thumbnailSource: PakThumbnailSource
    ) {
        guard previewImageRequests.count < Self.maximumPendingNativeThumbnailRequests else { return }
        let isText = contentType.conforms(to: .text)
        let thumbnailFileExtension = isText ? "txt" : fileExtension
        guard isText || node.fileSize <= Self.maximumNativeThumbnailFileSize else {
            previewImageMisses.insert(node.id)
            return
        }

        let byteLimit = isText
            ? Self.maximumTextThumbnailBytes
            : Self.maximumNativeThumbnailFileSize
        guard let source = try? PakNodeData.boundedSource(
            for: node,
            originalData: pakFile?.data,
            maximumLength: byteLimit
        ) else {
            previewImageMisses.insert(node.id)
            return
        }

        let nodeID = node.id
        let version = pakFile?.version

        previewImageRequests[nodeID] = Task { @MainActor [weak self] in
            await Self.nativeThumbnailWorkLimiter.acquire()

            do {
                try Task.checkCancellation()
                guard self != nil else {
                    await Self.nativeThumbnailWorkLimiter.release()
                    return
                }
                let stagedURLs = try await Task.detached(priority: .utility) {
                    let fileManager = FileManager.default
                    let base = fileManager.temporaryDirectory
                        .appendingPathComponent("PakScape-Thumbnail-" + UUID().uuidString, isDirectory: true)
                    try fileManager.createDirectory(
                        at: base,
                        withIntermediateDirectories: false,
                        attributes: [.posixPermissions: 0o700]
                    )

                    do {
                        // Use a canonical text extension so Quick Look does not
                        // reinterpret formats such as .cfg as opaque data.
                        let sourceURL = base.appendingPathComponent("preview.\(thumbnailFileExtension)")
                        let thumbnailData = source.materialize()
                        try thumbnailData.write(to: sourceURL, options: .atomic)
                        return (base: base, source: sourceURL)
                    } catch {
                        try? fileManager.removeItem(at: base)
                        throw error
                    }
                }.value
                defer { try? FileManager.default.removeItem(at: stagedURLs.base) }

                try Task.checkCancellation()

                let request = QLThumbnailGenerator.Request(
                    fileAt: stagedURLs.source,
                    size: CGSize(width: 128, height: 128),
                    scale: NSScreen.main?.backingScaleFactor ?? 2,
                    representationTypes: .thumbnail
                )
                request.contentType = contentType
                request.iconMode = true

                let representation = try await QLThumbnailGenerator.shared
                    .generateBestRepresentation(for: request)

                await Self.nativeThumbnailWorkLimiter.release()
                guard !Task.isCancelled, let self else { return }
                /* An edit may have landed meanwhile. Storing the version and source this
                 * was drawn from lets the next lookup decide whether it still fits. */
                self.previewImageCache.store(
                    representation.nsImage,
                    for: node,
                    version: version,
                    source: thumbnailSource
                )
                self.previewImageRequests[nodeID] = nil
                self.objectWillChange.send()
            } catch {
                await Self.nativeThumbnailWorkLimiter.release()
                guard !Task.isCancelled, let self else { return }
                self.previewImageRequests[nodeID] = nil
                if self.thumbnailSource(for: node) == thumbnailSource {
                    self.previewImageMisses.insert(nodeID)
                }
                self.objectWillChange.send()
            }
        }
    }

    private func renderPreviewImage(
        fileName: String,
        data: Data,
        appearance: NSAppearance? = nil
    ) -> NSImage? {
        let drawingAppearance = appearance ?? pakScapePreviewAppearance()
        let ext = (fileName as NSString).pathExtension.lowercased()
        if Self.previewableAudioExtensions.contains(ext) {
            return renderAudioThumbnail(data: data, appearance: drawingAppearance)
        } else if ext == "lmp" {
            return LmpPreviewRenderer.renderImage(fileName: fileName, data: data)
        } else if ext == "pcx" {
            return PcxPreviewRenderer.renderImage(data: data) ?? NativeImagePreviewRenderer.renderImage(data: data)
        } else if ext == "tga" {
            return TgaPreviewRenderer.renderImage(data: data)
        } else if ext == "mdl" {
            return renderModelThumbnail(
                fileName: fileName,
                data: data,
                appearance: drawingAppearance
            )
                ?? MdlPreviewRenderer.renderImage(data: data)
        } else if ext == "spr" || ext == "spr32" {
            return renderModelThumbnail(
                fileName: fileName,
                data: data,
                appearance: drawingAppearance
            )
                ?? SprPreviewRenderer.renderImage(data: data)
        } else if ext == "bsp" {
            return renderModelThumbnail(
                fileName: fileName,
                data: data,
                appearance: drawingAppearance
            )
                ?? BspPreviewRenderer.renderImage(fileName: fileName, data: data)
                ?? BspLevelPreviewRenderer.renderImage(
                    data: data,
                    appearance: drawingAppearance,
                    options: .geometryOnly
                )
        } else if ext == "wad" {
            return WadPreviewRenderer.renderImage(fileName: fileName, data: data)
        }
        return nil
    }

    private func renderModelThumbnail(
        fileName: String,
        data: Data,
        appearance: NSAppearance
    ) -> NSImage? {
        let ext = (fileName as NSString).pathExtension.lowercased()
        guard ext == "mdl" || ext == "spr" || ext == "spr32" ||
                (ext == "bsp" && QuakeModelFormats.isBrushModel(data: data)) else {
            return nil
        }

        do {
            let viewer = try QuakeModelViewer(
                data: data,
                fileExtension: ext,
                resolver: nil
            )
            viewer.setDarkBackground(
                appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua
            )
            viewer.setAutoRotate(false)
            viewer.setAnimationEnabled(false)
            return viewer.renderThumbnail(width: 192, height: 192)
        } catch {
            /* Keep the existing flat preview when the native model backend rejects it. */
            return nil
        }
    }

    private func renderAudioThumbnail(
        data: Data,
        appearance: NSAppearance
    ) -> NSImage {
        let imageSize = NSSize(width: 192, height: 192)
        let image = NSImage(size: imageSize)
        let levels = audioThumbnailLevels(data: data, count: 48)

        image.lockFocus()
        defer { image.unlockFocus() }
        appearance.performAsCurrentDrawingAppearance {
            let isDark = appearance.bestMatch(from: [.darkAqua, .aqua]) == .darkAqua
            let background = isDark
                ? NSColor(calibratedRed: 0.08, green: 0.10, blue: 0.13, alpha: 1)
                : NSColor(calibratedRed: 0.93, green: 0.96, blue: 0.98, alpha: 1)
            let panel = isDark
                ? NSColor(calibratedRed: 0.15, green: 0.21, blue: 0.28, alpha: 1)
                : NSColor(calibratedRed: 0.84, green: 0.91, blue: 0.96, alpha: 1)

            background.setFill()
            NSBezierPath(roundedRect: NSRect(origin: .zero, size: imageSize), xRadius: 12, yRadius: 12).fill()

            /* Keep the disc centred so it lines up with the play overlay drawn at the icon centre. */
            let center = NSPoint(x: imageSize.width / 2, y: imageSize.height / 2)
            let panelRect = NSRect(x: center.x - 70, y: center.y - 70, width: 140, height: 140)
            panel.setFill()
            NSBezierPath(ovalIn: panelRect).fill()

            for (index, level) in levels.enumerated() {
                let angle = -CGFloat.pi / 2 + CGFloat(index) * (CGFloat.pi * 2 / CGFloat(levels.count))
                let innerRadius: CGFloat = 38
                let outerRadius = innerRadius + 10 + level * 27
                let start = NSPoint(
                    x: center.x + cos(angle) * innerRadius,
                    y: center.y + sin(angle) * innerRadius
                )
                let end = NSPoint(
                    x: center.x + cos(angle) * outerRadius,
                    y: center.y + sin(angle) * outerRadius
                )
                let bar = NSBezierPath()
                bar.move(to: start)
                bar.line(to: end)
                bar.lineWidth = 3
                bar.lineCapStyle = .round
                audioThumbnailColor(position: (cos(angle) + 1) / 2).setStroke()
                bar.stroke()
            }

            background.setFill()
            NSBezierPath(ovalIn: NSRect(x: center.x - 34, y: center.y - 34, width: 68, height: 68)).fill()
        }

        return image
    }

    private static let audioThumbnailGradientStops: [(red: CGFloat, green: CGFloat, blue: CGFloat)] = [
        (red: 140.0 / 255, green: 80.0 / 255, blue: 60.0 / 255),
        (red: 124.0 / 255, green: 100.0 / 255, blue: 56.0 / 255),
        (red: 145.0 / 255, green: 145.0 / 255, blue: 145.0 / 255),
    ]

    private func audioThumbnailColor(position: CGFloat) -> NSColor {
        let stops = Self.audioThumbnailGradientStops
        let clamped = min(max(position, 0), 1)
        let scaled = clamped * CGFloat(stops.count - 1)
        let index = min(Int(scaled), stops.count - 2)
        let amount = scaled - CGFloat(index)
        let first = stops[index]
        let second = stops[index + 1]
        return NSColor(
            calibratedRed: first.red + (second.red - first.red) * amount,
            green: first.green + (second.green - first.green) * amount,
            blue: first.blue + (second.blue - first.blue) * amount,
            alpha: 1
        )
    }

    private func audioThumbnailLevels(data: Data, count: Int) -> [CGFloat] {
        guard count > 0 else { return [] }
        guard !data.isEmpty else { return Array(repeating: 0.2, count: count) }

        return data.withUnsafeBytes { rawBuffer -> [CGFloat] in
            guard let bytes = rawBuffer.bindMemory(to: UInt8.self).baseAddress else {
                return Array(repeating: 0.2, count: count)
            }
            let totalBytes = data.count
            let offset = totalBytes >= 12 &&
                bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46 &&
                bytes[8] == 0x57 && bytes[9] == 0x41 && bytes[10] == 0x56 && bytes[11] == 0x45 ? 44 : 0
            let length = max(1, totalBytes - offset)

            return (0..<count).map { index in
                let start = offset + index * length / count
                let end = min(totalBytes, max(start + 1, offset + (index + 1) * length / count))
                let bucketLength = max(1, end - start)
                let step = max(1, bucketLength / 256)
                var total: CGFloat = 0
                var sampleCount = 0
                var position = start
                while position < end {
                    total += abs(CGFloat(bytes[position]) - 128) / 128
                    sampleCount += 1
                    position += step
                }
                let amplitude = sampleCount == 0 ? 0.2 : total / CGFloat(sampleCount)
                return min(1, max(0.16, 0.16 + amplitude * 0.94))
            }
        }
    }
    
    func archiveDragWriter(for node: PakNode) -> NSPasteboardWriting? {
        let url = try? exportToTemporaryLocation(node: node)
        guard isEditable else { return url.map { $0 as NSURL } }

        let item = NSPasteboardItem()
        item.setData(Data([1]), forType: Self.archiveDragType)
        if let url {
            item.setString(url.absoluteString, forType: .fileURL)
        }
        return item
    }

    func beginArchiveDrag(ids: Set<PakNode.ID>) {
        draggedArchiveItemIDs = isEditable ? ids : []
        archiveDropTarget = nil
    }

    func endArchiveDrag() {
        draggedArchiveItemIDs.removeAll()
        archiveDropTarget = nil
    }

    var isDraggingArchiveItems: Bool { !draggedArchiveItemIDs.isEmpty }

    /// Whether files dragged in from Finder can be imported into `folder`.
    /// Our own archive drags also carry file URLs, so those always move instead.
    func canImportDroppedFiles(into folder: PakNode) -> Bool {
        guard isEditable, !isDraggingArchiveItems, folder.isFolder, let root = pakFile?.root else {
            return false
        }
        return PakTreeMutation.depth(of: folder, in: root) != nil
    }

    static func droppedFileURLs(from pasteboard: NSPasteboard) -> [URL] {
        let options: [NSPasteboard.ReadingOptionKey: Any] = [.urlReadingFileURLsOnly: true]
        return pasteboard.readObjects(forClasses: [NSURL.self], options: options) as? [URL] ?? []
    }

    func canDropArchiveItems(into destination: PakNode) -> Bool {
        archiveMove(into: destination) != nil
    }

    func dropArchiveItems(into destination: PakNode) -> Bool {
        guard let move = archiveMove(into: destination) else { return false }
        endArchiveDrag()
        applyArchiveMove(move)
        return true
    }

    private func archiveMove(into destination: PakNode) -> PakTreeMove? {
        guard isEditable, destination.isFolder, !draggedArchiveItemIDs.isEmpty, let pakFile else {
            return nil
        }
        if let target = archiveDropTarget, target.id == destination.id, target.version == pakFile.version {
            return target.move
        }

        let move = try? PakTreeMutation.planMove(
            for: draggedArchiveItemIDs, in: pakFile.root, to: destination
        )
        archiveDropTarget = (destination.id, pakFile.version, move)
        return move
    }

    private func applyArchiveMove(_ move: PakTreeMove, undo: Bool = false) {
        registerUndo(actionName: "Move") { target in
            target.applyArchiveMove(move, undo: !undo)
        }
        move.apply(undo: undo)
        var affectedParents: [ObjectIdentifier: PakNode] = [:]
        for placement in move.sources + move.destinations {
            affectedParents[ObjectIdentifier(placement.parent)] = placement.parent
        }
        for parent in affectedParents.values {
            sortFolder(parent)
        }
        stopAudioPreview()
        selectedNodes = []
        selectedFile = nil
        selectionResetVersion = UUID()
        notifyDocumentChanged()
    }

    func importFiles(urls: [URL], to folder: PakNode) {
        guard isEditable else { return }
        _ = pasteFileURLs(urls, into: folder)
    }
    func deleteSelectedFile() {
        guard isEditable, currentFolder != nil, let root = pakFile?.root else { return }

        let idsToDelete: Set<PakNode.ID>
        if !selectedNodes.isEmpty {
            idsToDelete = Set(selectedNodes.map { $0.id })
        } else if let single = selectedFile {
            idsToDelete = [single.id]
        } else {
            return
        }

        let selectedCount = idsToDelete.count
        let shouldConfirm = UserDefaults.standard.object(
            forKey: PakScapePreferencesKey.confirmDeletion
        ) as? Bool ?? true
        if shouldConfirm {
            let alert = NSAlert()
            alert.alertStyle = .warning
            alert.messageText = selectedCount == 1 ? "Delete This Item?" : "Delete \(selectedCount) Items?"
            alert.informativeText = "This removes the selection from the archive. You can undo this operation."
            alert.addButton(withTitle: "Delete")
            alert.addButton(withTitle: "Cancel")
            guard alert.runModal() == .alertFirstButtonReturn else { return }
        }

        let removedPlacements = PakTreeMutation.placements(for: idsToDelete, in: root)
        guard !removedPlacements.isEmpty else { return }
        applyTreeChange(
            removing: removedPlacements,
            inserting: [],
            actionName: "Delete"
        )
    }
    
    var canCreateFolder: Bool {
        isEditable && pakFile != nil
    }
    
    var canAddFiles: Bool {
        isEditable && pakFile != nil
    }

    var canDeleteFile: Bool {
        isEditable && (!selectedNodes.isEmpty || selectedFile != nil)
    }

    @discardableResult
    func addFolder(in folder: PakNode?) -> PakNode? {
        guard isEditable,
              let root = pakFile?.root,
              let target = folder ?? currentFolder ?? pakFile?.root,
              let targetDepth = PakTreeMutation.depth(of: target, in: root) else { return nil }
        do {
            var budget = try PakImportBudget(existingRoot: root)
            try budget.registerTree(PakNode(name: "New Folder"), depth: targetDepth + 1)
        } catch {
            presentWarning(title: "Couldn’t Create Folder", message: error.localizedDescription)
            return nil
        }
        target.children = target.children ?? []

        let baseName = "New Folder"
        var candidate = baseName
        var suffix = 1
        while target.children?.contains(where: {
            $0.name.caseInsensitiveCompare(candidate) == .orderedSame
        }) == true {
            suffix += 1
            candidate = "\(baseName) \(suffix)"
        }

        let newNode = PakNode(name: candidate)
        target.children?.append(newNode)
        sortFolder(target)
        let insertedPlacements = PakTreeMutation.placements(for: [newNode], in: target)
        registerTreeUndo(
            removing: insertedPlacements,
            inserting: [],
            actionName: "New Folder"
        )
        notifyDocumentChanged()
        return newNode
    }

    private func notifyDocumentChanged() {
        pakFile?.version = UUID()
        objectWillChange.send()
        if let pakFile {
            documentDidChange?(pakFile)
        }
    }

    private func registerUndo(
        actionName: String,
        handler: @escaping (PakViewModel) -> Void
    ) {
        guard let undoManager else { return }
        undoManager.registerUndo(withTarget: self) { target in
            handler(target)
        }
        undoManager.setActionName(actionName)
    }

    private func applyRename(node: PakNode, name: String, actionName: String) {
        let previousName = node.name
        registerUndo(actionName: actionName) { target in
            target.applyRename(node: node, name: previousName, actionName: actionName)
        }
        node.name = name
        if let root = pakFile?.root, let parent = parentNode(of: node, in: root) {
            sortFolder(parent)
        }
        notifyDocumentChanged()
    }

    private func registerTreeUndo(
        removing: [PakNodePlacement],
        inserting: [PakNodePlacement],
        actionName: String
    ) {
        registerUndo(actionName: actionName) { target in
            target.applyTreeChange(
                removing: removing,
                inserting: inserting,
                actionName: actionName
            )
        }
    }

    private func applyTreeChange(
        removing: [PakNodePlacement],
        inserting: [PakNodePlacement],
        actionName: String
    ) {
        let fallbackFolder = currentFolder.flatMap { currentFolder in
            removing.first(where: {
                findNode(with: currentFolder.id, in: $0.node) != nil
            })?.parent
        }

        registerTreeUndo(
            removing: inserting,
            inserting: removing,
            actionName: actionName
        )

        PakTreeMutation.apply(removing: removing, inserting: inserting)
        pruneNavigationHistory()

        stopAudioPreview()
        if let fallbackFolder {
            isNavigatingHistory = true
            currentFolder = fallbackFolder
            isNavigatingHistory = false
        }
        selectedNodes = []
        selectedFile = nil
        selectionResetVersion = UUID()
        notifyDocumentChanged()
    }

    private func pruneNavigationHistory() {
        guard let root = pakFile?.root else {
            backStack.removeAll()
            forwardStack.removeAll()
            return
        }
        backStack.removeAll { PakTreeMutation.depth(of: $0, in: root) == nil }
        forwardStack.removeAll { PakTreeMutation.depth(of: $0, in: root) == nil }
    }
    
    private func sortFolder(_ folder: PakNode) {
        folder.children?.sort {
            if $0.isFolder != $1.isFolder {
                return $0.isFolder && !$1.isFolder
            }
            return $0.name.lowercased() < $1.name.lowercased()
        }
    }

    private func refreshPreviewImageCacheIfNeeded(appearance: NSAppearance) {
        let currentVersion = pakFile?.version
        let usesDarkAppearance =
            appearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua
        if previewImageCacheUsesDarkAppearance != usesDarkAppearance {
            previewImageCacheUsesDarkAppearance = usesDarkAppearance
            previewImageRequests.values.forEach { $0.cancel() }
            previewImageRequests.removeAll(keepingCapacity: true)
            previewImageCache.removeAll()
            previewImageMisses.removeAll(keepingCapacity: true)
        }
        if previewImageCacheVersion != currentVersion {
            previewImageCacheVersion = currentVersion
            previewImageCache.removeReleasedNodes()
            /* A miss can be a passing failure, so an edit gives those files another try. */
            previewImageMisses.removeAll(keepingCapacity: true)
        }
    }

    func navigate(to folder: PakNode?) {
        guard currentFolder !== folder else { return }
        currentFolder = folder
    }

    func navigateBack() {
        pruneNavigationHistory()
        guard let previous = backStack.popLast() else { return }
        if let current = currentFolder, let root = pakFile?.root, PakTreeMutation.depth(of: current, in: root) != nil {
            forwardStack.append(current)
        }
        isNavigatingHistory = true
        currentFolder = previous
        isNavigatingHistory = false
    }

    func navigateForward() {
        pruneNavigationHistory()
        guard let next = forwardStack.popLast() else { return }
        if let current = currentFolder, let root = pakFile?.root, PakTreeMutation.depth(of: current, in: root) != nil {
            backStack.append(current)
        }
        isNavigatingHistory = true
        currentFolder = next
        isNavigatingHistory = false
    }

    func navigateToParent() {
        guard let current = currentFolder, let root = pakFile?.root, current !== root else { return }
        if let parent = parentNode(of: current, in: root) {
            navigate(to: parent)
        }
    }

    func openSelectedFolder() {
        guard let selected = selectedFile, selected.isFolder else { return }
        navigate(to: selected)
    }

    func resetNavigation(to folder: PakNode?) {
        isNavigatingHistory = true
        backStack.removeAll()
        forwardStack.removeAll()
        currentFolder = folder
        isNavigatingHistory = false
    }

    private func handleNavigationChange(from oldValue: PakNode?, to newValue: PakNode?) {
        if oldValue !== newValue {
            stopAudioPreview()
        }

        if newValue == nil {
            backStack.removeAll()
            forwardStack.removeAll()
            return
        }
        guard !isNavigatingHistory else { return }
        guard let previous = oldValue,
              let destination = newValue,
              previous != destination else { return }

        backStack.append(previous)
        forwardStack.removeAll()
    }

    private func startAudioPreviewTimer() {
        audioPreviewTimer?.invalidate()

        let timer = Timer(timeInterval: 0.1, repeats: true) { [weak self] _ in
            self?.updateAudioPreviewProgress()
        }
        audioPreviewTimer = timer
        RunLoop.main.add(timer, forMode: .common)
    }

    private func updateAudioPreviewProgress() {
        guard let player = audioPreviewPlayer else {
            stopAudioPreview()
            return
        }

        if player.isFinished {
            stopAudioPreview()
            return
        }

        guard player.duration > 0 else {
            audioPreviewProgress = 0
            postAudioPreviewStateDidChange()
            return
        }

        audioPreviewProgress = min(max(player.currentTime / player.duration, 0), 1)
        postAudioPreviewStateDidChange()
    }

    private func postAudioPreviewStateDidChange() {
        NotificationCenter.default.post(name: .pakAudioPreviewStateDidChange, object: self)
    }

}

extension Notification.Name {
    static let pakAudioPreviewStateDidChange = Notification.Name("PakAudioPreviewStateDidChange")
}

enum NativeImagePreviewRenderer {
    static func renderImage(data: Data) -> NSImage? {
        guard let source = CGImageSourceCreateWithData(data as CFData, nil),
              let properties = CGImageSourceCopyPropertiesAtIndex(source, 0, nil) as? [CFString: Any],
              let width = (properties[kCGImagePropertyPixelWidth] as? NSNumber)?.intValue,
              let height = (properties[kCGImagePropertyPixelHeight] as? NSNumber)?.intValue,
              PakPreviewLimits.isSafe(width: width, height: height) else {
            return nil
        }

        let options: [CFString: Any] = [
            kCGImageSourceCreateThumbnailFromImageAlways: true,
            kCGImageSourceCreateThumbnailWithTransform: true,
            kCGImageSourceThumbnailMaxPixelSize: 2_048,
            kCGImageSourceShouldCacheImmediately: true
        ]
        guard let image = CGImageSourceCreateThumbnailAtIndex(source, 0, options as CFDictionary) else {
            return nil
        }
        return NSImage(
            cgImage: image,
            size: NSSize(width: CGFloat(image.width), height: CGFloat(image.height))
        )
    }
}

private enum MdlPreviewRenderer {
    private static let headerSize = 84

    static func renderImage(data: Data) -> NSImage? {
        guard data.count >= headerSize else { return nil }

        let reportedSkins = readInt32LE(data, offset: 48) ?? 0
        guard reportedSkins > 0,
              let skinWidth = readInt32LE(data, offset: 52), skinWidth > 0,
              let skinHeight = readInt32LE(data, offset: 56), skinHeight > 0 else {
            return nil
        }

        let width = skinWidth
        let height = skinHeight
        guard PakPreviewLimits.isSafe(width: width, height: height) else { return nil }

        guard let skinData = firstSkinBytes(in: data, width: width, height: height) else {
            return nil
        }

        return image(from: skinData, width: width, height: height)
    }

    private static func firstSkinBytes(in data: Data, width: Int, height: Int) -> Data? {
        let skinSizeResult = width.multipliedReportingOverflow(by: height)
        guard !skinSizeResult.overflow else { return nil }
        let skinByteCount = skinSizeResult.partialValue
        guard skinByteCount > 0 else { return nil }

        var cursor = headerSize
        guard cursor + 4 <= data.count else { return nil }

        var groupIndicator = readInt32LE(data, offset: cursor) ?? 0
        cursor += 4

        // Some legacy or malformed files might omit/garble the group flag.
        if groupIndicator != 0 && groupIndicator != 1 {
            cursor -= 4
            groupIndicator = 0
        }

        if groupIndicator == 0 {
            guard cursor + skinByteCount <= data.count else { return nil }
            return data.subdata(in: cursor ..< cursor + skinByteCount)
        }

        guard cursor + 4 <= data.count else { return nil }
        let groupCount = readInt32LE(data, offset: cursor) ?? 0
        cursor += 4
        guard groupCount > 0 else { return nil }

        let timeBytesResult = groupCount.multipliedReportingOverflow(by: MemoryLayout<Float32>.size)
        guard !timeBytesResult.overflow else { return nil }
        let timeBytes = timeBytesResult.partialValue
        guard cursor + timeBytes <= data.count else { return nil }
        cursor += timeBytes

        guard cursor + skinByteCount <= data.count else { return nil }
        return data.subdata(in: cursor ..< cursor + skinByteCount)
    }

    private static func image(from skin: Data, width: Int, height: Int) -> NSImage? {
        let palette = QuakePalette.bytes
        guard palette.count >= 768,
              PakPreviewLimits.isSafe(width: width, height: height) else { return nil }

        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue
        guard skin.count >= pixelCount else { return nil }

        let rgbaBytesResult = pixelCount.multipliedReportingOverflow(by: 4)
        guard !rgbaBytesResult.overflow else { return nil }
        var rgba = Data(count: rgbaBytesResult.partialValue)

        var conversionSucceeded = true
        rgba.withUnsafeMutableBytes { destBuffer in
            guard let dest = destBuffer.bindMemory(to: UInt8.self).baseAddress else {
                conversionSucceeded = false
                return
            }

            skin.withUnsafeBytes { srcBuffer in
                guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                    conversionSucceeded = false
                    return
                }

                for i in 0..<pixelCount {
                    let paletteIndex = Int(src[i])
                    if paletteIndex == 255 {
                        let destIndex = i * 4
                        dest[destIndex] = 0
                        dest[destIndex + 1] = 0
                        dest[destIndex + 2] = 0
                        dest[destIndex + 3] = 0
                        continue
                    }
                    let paletteOffset = paletteIndex * 3
                    guard paletteOffset + 2 < palette.count else {
                        conversionSucceeded = false
                        return
                    }
                    let destIndex = i * 4
                    dest[destIndex] = palette[paletteOffset]
                    dest[destIndex + 1] = palette[paletteOffset + 1]
                    dest[destIndex + 2] = palette[paletteOffset + 2]
                    dest[destIndex + 3] = 255
                }
            }
        }

        guard conversionSucceeded else { return nil }

        guard let provider = CGDataProvider(data: rgba as CFData) else { return nil }
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue)
        guard let cgImage = CGImage(
            width: width,
            height: height,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: width * 4,
            space: colorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: true,
            intent: .defaultIntent
        ) else {
            return nil
        }

        return NSImage(cgImage: cgImage, size: NSSize(width: width, height: height))
    }

    @inline(__always)
    private static func readInt32LE(_ data: Data, offset: Int) -> Int? {
        guard offset >= 0, offset + 4 <= data.count else { return nil }
        return data.subdata(in: offset ..< offset + 4).withUnsafeBytes {
            Int(Int32(littleEndian: $0.load(as: Int32.self)))
        }
    }
}

private enum SprPreviewRenderer {
    private static let headerSize = 36
    private static let spriteSingle = 0
    private static let spriteGroup = 1

    static func renderImage(data: Data) -> NSImage? {
        guard data.count >= headerSize else { return nil }

        // Magic ("IDSP") and version (expect 1) are advisory; be lenient.
        let width = readInt32LE(data, offset: 16) ?? 0
        let height = readInt32LE(data, offset: 20) ?? 0
        let frames = readInt32LE(data, offset: 24) ?? 0
        guard PakPreviewLimits.isSafe(width: width, height: height), frames > 0 else { return nil }

        guard let frame = firstFrame(in: data, defaultWidth: width, defaultHeight: height) else {
            return nil
        }
        return image(from: frame.pixels, width: frame.width, height: frame.height)
    }

    private struct SpriteFrame {
        let pixels: Data
        let width: Int
        let height: Int
    }

    private static func firstFrame(in data: Data, defaultWidth: Int, defaultHeight: Int) -> SpriteFrame? {
        var cursor = headerSize
        guard cursor + 4 <= data.count else { return nil }

        var type = readInt32LE(data, offset: cursor) ?? spriteSingle
        cursor += 4
        if type != spriteSingle && type != spriteGroup {
            type = spriteSingle
            cursor -= 4
        }

        if type == spriteSingle {
            return readFrame(data: data, cursor: &cursor, defaultWidth: defaultWidth, defaultHeight: defaultHeight)
        }

        guard cursor + 4 <= data.count else { return nil }
        let groupCount = readInt32LE(data, offset: cursor) ?? 0
        cursor += 4
        guard groupCount > 0 else { return nil }

        let intervalBytesResult = groupCount.multipliedReportingOverflow(by: MemoryLayout<Float32>.size)
        guard !intervalBytesResult.overflow else { return nil }
        let intervalBytes = intervalBytesResult.partialValue
        guard cursor + intervalBytes <= data.count else { return nil }
        cursor += intervalBytes

        return readFrame(data: data, cursor: &cursor, defaultWidth: defaultWidth, defaultHeight: defaultHeight)
    }

    private static func readFrame(data: Data, cursor: inout Int, defaultWidth: Int, defaultHeight: Int) -> SpriteFrame? {
        guard cursor + 16 <= data.count else { return nil }
        // originX/originY are ignored for preview
        let frameWidth = readInt32LE(data, offset: cursor + 8) ?? defaultWidth
        let frameHeight = readInt32LE(data, offset: cursor + 12) ?? defaultHeight
        cursor += 16
        guard PakPreviewLimits.isSafe(width: frameWidth, height: frameHeight) else { return nil }

        let pixelCountResult = frameWidth.multipliedReportingOverflow(by: frameHeight)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue
        guard pixelCount > 0 else { return nil }

        guard cursor + pixelCount <= data.count else { return nil }
        let pixels = data.subdata(in: cursor ..< cursor + pixelCount)
        cursor += pixelCount
        return SpriteFrame(pixels: pixels, width: frameWidth, height: frameHeight)
    }

    private static func image(from skin: Data, width: Int, height: Int) -> NSImage? {
        let palette = QuakePalette.bytes
        guard palette.count >= 768,
              PakPreviewLimits.isSafe(width: width, height: height) else { return nil }

        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue
        guard skin.count >= pixelCount else { return nil }

        let rgbaBytesResult = pixelCount.multipliedReportingOverflow(by: 4)
        guard !rgbaBytesResult.overflow else { return nil }
        var rgba = Data(count: rgbaBytesResult.partialValue)

        var conversionSucceeded = true
        rgba.withUnsafeMutableBytes { destBuffer in
            guard let dest = destBuffer.bindMemory(to: UInt8.self).baseAddress else {
                conversionSucceeded = false
                return
            }

            skin.withUnsafeBytes { srcBuffer in
                guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                    conversionSucceeded = false
                    return
                }

                for i in 0..<pixelCount {
                    let paletteIndex = Int(src[i])
                    let paletteOffset = paletteIndex * 3
                    guard paletteOffset + 2 < palette.count else {
                        conversionSucceeded = false
                        return
                    }
                    let destIndex = i * 4
                    dest[destIndex] = palette[paletteOffset]
                    dest[destIndex + 1] = palette[paletteOffset + 1]
                    dest[destIndex + 2] = palette[paletteOffset + 2]
                    dest[destIndex + 3] = 255
                }
            }
        }

        guard conversionSucceeded else { return nil }

        guard let provider = CGDataProvider(data: rgba as CFData) else { return nil }
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue)
        guard let cgImage = CGImage(
            width: width,
            height: height,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: width * 4,
            space: colorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: true,
            intent: .defaultIntent
        ) else {
            return nil
        }

        return NSImage(cgImage: cgImage, size: NSSize(width: width, height: height))
    }

    @inline(__always)
    private static func readInt32LE(_ data: Data, offset: Int) -> Int? {
        guard offset >= 0, offset + 4 <= data.count else { return nil }
        return data.subdata(in: offset ..< offset + 4).withUnsafeBytes {
            Int(Int32(littleEndian: $0.load(as: Int32.self)))
        }
    }
}

private enum BspPreviewRenderer {
    private static let interestedNames: Set<String> = [
        "b_rock0.bsp", "b_rock1.bsp",
        "b_shell0.bsp", "b_shell1.bsp",
        "b_nail0.bsp", "b_nail1.bsp",
        "b_explob.bsp",
        "b_bh100.bsp", "b_bh25.bsp", "b_bh10.bsp",
        "b_batt0.bsp", "b_batt1.bsp"
    ]

    private static let texturesLumpIndex = 2
    private static let lumpCountBsp29 = 15
    private static let lumpCountBsp23 = 14

    static func renderImage(fileName: String, data: Data) -> NSImage? {
        let lower = fileName.lowercased()
        guard interestedNames.contains(lower) else { return nil }
        guard data.count >= 4 else { return nil }

        let version = readInt32LE(data, offset: 0) ?? 0
        let lumpCount = version == 23 ? lumpCountBsp23 : lumpCountBsp29
        guard lumpCount > texturesLumpIndex else { return nil }

        let minHeaderBytes = 4 + lumpCount * 8
        guard data.count >= minHeaderBytes else { return nil }

        let textureLump = readLump(index: texturesLumpIndex, lumpCount: lumpCount, in: data)
        guard let lump = textureLump,
              lump.offset >= 0,
              lump.length > 4,
              lump.offset + lump.length <= data.count else {
            return nil
        }

        let lumpStart = lump.offset
        guard let textureCount = readInt32LE(data, offset: lumpStart), textureCount > 0 else {
            return nil
        }

        let offsetsBytesResult = textureCount.multipliedReportingOverflow(by: 4)
        guard !offsetsBytesResult.overflow else { return nil }
        let offsetsBytes = offsetsBytesResult.partialValue
        let offsetsTableEndResult = (lumpStart + 4).addingReportingOverflow(offsetsBytes)
        guard !offsetsTableEndResult.overflow else { return nil }
        let offsetsTableEnd = offsetsTableEndResult.partialValue
        guard offsetsTableEnd <= lump.offset + lump.length, offsetsTableEnd <= data.count else {
            return nil
        }

        guard let firstOffset = readInt32LE(data, offset: lumpStart + 4) else { return nil }
        let mipBaseResult = lumpStart.addingReportingOverflow(firstOffset)
        guard !mipBaseResult.overflow else { return nil }
        let mipBase = mipBaseResult.partialValue
        guard mipBase + 40 <= data.count,
              mipBase + 40 <= lump.offset + lump.length else { return nil } // name + w/h + offsets

        guard let width = readInt32LE(data, offset: mipBase + 16),
              let height = readInt32LE(data, offset: mipBase + 20),
              PakPreviewLimits.isSafe(width: width, height: height) else {
            return nil
        }

        guard let mipOffset = readInt32LE(data, offset: mipBase + 24), mipOffset >= 0 else {
            return nil
        }

        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue
        guard pixelCount > 0 else { return nil }

        let pixelStartResult = mipBase.addingReportingOverflow(mipOffset)
        guard !pixelStartResult.overflow else { return nil }
        let pixelStart = pixelStartResult.partialValue
        guard pixelStart >= 0,
              pixelStart + pixelCount <= data.count,
              pixelStart + pixelCount <= lump.offset + lump.length else { return nil }

        let pixels = data.subdata(in: pixelStart ..< pixelStart + pixelCount)
        return image(from: pixels, width: width, height: height)
    }

    private static func readLump(index: Int, lumpCount: Int, in data: Data) -> (offset: Int, length: Int)? {
        guard index >= 0, index < lumpCount else { return nil }
        let lumpOffset = 4 + index * 8
        guard lumpOffset + 8 <= data.count else { return nil }
        guard let offset = readInt32LE(data, offset: lumpOffset),
              let length = readInt32LE(data, offset: lumpOffset + 4) else {
            return nil
        }
        return (offset, length)
    }

    private static func image(from pixels: Data, width: Int, height: Int) -> NSImage? {
        let palette = QuakePalette.bytes
        guard palette.count >= 768,
              PakPreviewLimits.isSafe(width: width, height: height) else { return nil }

        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue
        guard pixels.count >= pixelCount else { return nil }

        let rgbaBytesResult = pixelCount.multipliedReportingOverflow(by: 4)
        guard !rgbaBytesResult.overflow else { return nil }
        var rgba = Data(count: rgbaBytesResult.partialValue)

        var conversionSucceeded = true
        rgba.withUnsafeMutableBytes { destBuffer in
            guard let dest = destBuffer.bindMemory(to: UInt8.self).baseAddress else {
                conversionSucceeded = false
                return
            }

            pixels.withUnsafeBytes { srcBuffer in
                guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                    conversionSucceeded = false
                    return
                }

                for i in 0..<pixelCount {
                    let paletteIndex = Int(src[i])
                    if paletteIndex == 255 {
                        let destIndex = i * 4
                        dest[destIndex] = 0
                        dest[destIndex + 1] = 0
                        dest[destIndex + 2] = 0
                        dest[destIndex + 3] = 0
                        continue
                    }

                    let paletteOffset = paletteIndex * 3
                    guard paletteOffset + 2 < palette.count else {
                        conversionSucceeded = false
                        return
                    }
                    let destIndex = i * 4
                    dest[destIndex] = palette[paletteOffset]
                    dest[destIndex + 1] = palette[paletteOffset + 1]
                    dest[destIndex + 2] = palette[paletteOffset + 2]
                    dest[destIndex + 3] = 255
                }
            }
        }

        guard conversionSucceeded else { return nil }

        guard let provider = CGDataProvider(data: rgba as CFData) else { return nil }
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue)
        guard let cgImage = CGImage(
            width: width,
            height: height,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: width * 4,
            space: colorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: true,
            intent: .defaultIntent
        ) else {
            return nil
        }

        return NSImage(cgImage: cgImage, size: NSSize(width: width, height: height))
    }

    @inline(__always)
    static func readInt32LE(_ data: Data, offset: Int) -> Int? {
        guard offset >= 0, offset + 4 <= data.count else { return nil }
        return data.subdata(in: offset ..< offset + 4).withUnsafeBytes {
            Int(Int32(littleEndian: $0.load(as: Int32.self)))
        }
    }
}

private enum WadPreviewRenderer {
    private struct Entry {
        let offset: Int
        let dsize: Int
        let size: Int
        let type: UInt8
        let compression: UInt8
        let name: String
    }

    static func renderImage(fileName: String, data: Data) -> NSImage? {
        guard fileName.lowercased() == "gfx.wad" else { return nil }
        guard let entries = entries(in: data) else { return nil }
        let images = entries.prefix(64).compactMap { decodeImage(entry: $0, data: data) }
        guard !images.isEmpty else { return nil }
        return contactSheet(from: images)
    }

    private struct GalleryItem {
        let name: String
        let detail: String
        let image: NSImage?
    }

    private static let galleryColumns = 8
    private static let galleryTileWidth: CGFloat = 136
    private static let galleryArtworkSize: CGFloat = 112
    private static let galleryLabelHeight: CGFloat = 36
    private static let galleryPadding: CGFloat = 12
    private static var galleryTileHeight: CGFloat { galleryArtworkSize + galleryLabelHeight + 12 }

    /// Draws every WAD entry as a named tile. The sheet stays within the safe preview
    /// size, so a very large WAD ends with a tile counting the entries left out.
    static func galleryImage(data: Data, appearance: NSAppearance) -> NSImage? {
        guard let entries = entries(in: data), !entries.isEmpty else { return nil }
        let isWad3 = String(data: data.prefix(4), encoding: .ascii) == "WAD3"

        let usableHeight = CGFloat(PakPreviewLimits.maximumDimension) - galleryPadding * 2
        let maximumRows = max(1, Int(usableHeight / galleryTileHeight))
        let capacity = maximumRows * galleryColumns
        let shownCount = entries.count <= capacity ? entries.count : capacity - 1
        let hiddenCount = entries.count - shownCount
        let items = entries.prefix(shownCount).map {
            galleryItem(entry: $0, data: data, isWad3: isWad3)
        }

        let tileCount = items.count + (hiddenCount > 0 ? 1 : 0)
        let columns = min(galleryColumns, tileCount)
        let rows = (tileCount + galleryColumns - 1) / galleryColumns
        let width = Int(galleryPadding * 2 + CGFloat(columns) * galleryTileWidth)
        let height = Int(galleryPadding * 2 + CGFloat(rows) * galleryTileHeight)
        guard PakPreviewLimits.isSafe(width: width, height: height),
              let representation = NSBitmapImageRep(
                  bitmapDataPlanes: nil,
                  pixelsWide: width,
                  pixelsHigh: height,
                  bitsPerSample: 8,
                  samplesPerPixel: 4,
                  hasAlpha: true,
                  isPlanar: false,
                  colorSpaceName: .deviceRGB,
                  bytesPerRow: 0,
                  bitsPerPixel: 0
              ),
              let graphicsContext = NSGraphicsContext(bitmapImageRep: representation) else {
            return nil
        }

        let size = NSSize(width: width, height: height)
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = graphicsContext
        appearance.performAsCurrentDrawingAppearance {
            NSColor.windowBackgroundColor.setFill()
            NSRect(origin: .zero, size: size).fill()

            for index in 0..<tileCount {
                let column = index % galleryColumns
                let row = index / galleryColumns
                let tile = NSRect(
                    x: galleryPadding + CGFloat(column) * galleryTileWidth + 4,
                    y: size.height - galleryPadding - CGFloat(row + 1) * galleryTileHeight + 4,
                    width: galleryTileWidth - 8,
                    height: galleryTileHeight - 8
                )
                if index < items.count {
                    drawGalleryTile(items[index], in: tile)
                } else {
                    drawGalleryOverflowTile(hiddenCount: hiddenCount, in: tile)
                }
            }
        }
        NSGraphicsContext.restoreGraphicsState()

        let image = NSImage(size: size)
        image.addRepresentation(representation)
        return image
    }

    private static func galleryItem(entry: Entry, data: Data, isWad3: Bool) -> GalleryItem {
        let image = entry.compression == 0
            ? galleryArtwork(entry: entry, data: data, isWad3: isWad3)
            : nil
        var detail = typeDescription(entry.type)
        if entry.compression != 0 {
            detail += " (compressed)"
        }
        if let image {
            detail += " • \(Int(image.size.width))×\(Int(image.size.height))"
        }
        return GalleryItem(
            name: entry.name.isEmpty ? "(unnamed)" : entry.name,
            detail: detail,
            image: image
        )
    }

    private static func galleryArtwork(entry: Entry, data: Data, isWad3: Bool) -> NSImage? {
        let name = entry.name.lowercased()
        let isConsolePicture = entry.type == UInt8(ascii: "E")

        /* Quake's gfx.wad stores conchars and conback as raw pixels regardless of type. */
        if !isWad3 {
            if name == "conchars" || (isConsolePicture && entry.dsize == 128 * 128) {
                return entry.dsize >= 128 * 128
                    ? rawImage(entry: entry, data: data, width: 128, height: 128, transparentIndex: 0)
                    : nil
            }
            if name == "conback" || (isConsolePicture && entry.dsize == 320 * 200) {
                return entry.dsize >= 320 * 200
                    ? rawImage(entry: entry, data: data, width: 320, height: 200, transparentIndex: nil)
                    : nil
            }
        }

        switch entry.type {
        case UInt8(ascii: "@"):
            guard entry.dsize >= 768 else { return nil }
            let palette = Array(data[entry.offset ..< entry.offset + 768])
            let swatch = Data((0...255).map { UInt8($0) })
            return image(from: swatch, width: 16, height: 16, palette: palette, transparentIndex: nil)
        case UInt8(ascii: "B"):
            guard entry.dsize >= 8,
                  let width = BspPreviewRenderer.readInt32LE(data, offset: entry.offset),
                  let height = BspPreviewRenderer.readInt32LE(data, offset: entry.offset + 4) else {
                return nil
            }
            return lumpImage(
                entry: entry,
                data: data,
                pixelStart: entry.offset + 8,
                width: width,
                height: height,
                isWad3: isWad3,
                transparentIndex: 255
            )
        case UInt8(ascii: "C"), UInt8(ascii: "D"):
            /* Half-Life's '{' textures are alpha-tested on the last palette entry. */
            let transparentIndex: Int? = isWad3 && entry.name.hasPrefix("{") ? 255 : nil
            return decodeMiptex(
                entry: entry,
                data: data,
                isWad3: isWad3,
                transparentIndex: transparentIndex
            )
        case UInt8(ascii: "F") where isWad3:
            /* Half-Life font: width, height, row count, row height, then 256 char infos. */
            let headerSize = 16 + 256 * 4
            guard entry.dsize >= headerSize,
                  let width = BspPreviewRenderer.readInt32LE(data, offset: entry.offset),
                  let height = BspPreviewRenderer.readInt32LE(data, offset: entry.offset + 4) else {
                return nil
            }
            return lumpImage(
                entry: entry,
                data: data,
                pixelStart: entry.offset + headerSize,
                width: width,
                height: height,
                isWad3: true,
                transparentIndex: 255
            )
        default:
            return nil
        }
    }

    private static func rawImage(
        entry: Entry,
        data: Data,
        width: Int,
        height: Int,
        transparentIndex: Int?
    ) -> NSImage? {
        let pixels = data.subdata(in: entry.offset ..< entry.offset + width * height)
        return image(from: pixels, width: width, height: height, transparentIndex: transparentIndex)
    }

    /// Decodes paletted pixels inside a lump. WAD3 images carry their own palette after the pixels.
    private static func lumpImage(
        entry: Entry,
        data: Data,
        pixelStart: Int,
        width: Int,
        height: Int,
        isWad3: Bool,
        transparentIndex: Int?
    ) -> NSImage? {
        guard PakPreviewLimits.isSafe(width: width, height: height) else { return nil }
        let pixelEnd = pixelStart + width * height
        let lumpEnd = entry.offset + entry.dsize
        guard pixelStart >= entry.offset, pixelEnd <= lumpEnd, lumpEnd <= data.count else {
            return nil
        }

        let palette: [UInt8]
        if isWad3 {
            guard pixelEnd + 770 <= lumpEnd,
                  (Int(data[pixelEnd]) | (Int(data[pixelEnd + 1]) << 8)) == 256 else {
                return nil
            }
            palette = Array(data[pixelEnd + 2 ..< pixelEnd + 770])
        } else {
            palette = QuakePalette.bytes
        }
        return image(
            from: data.subdata(in: pixelStart ..< pixelEnd),
            width: width,
            height: height,
            palette: palette,
            transparentIndex: transparentIndex
        )
    }

    private static func typeDescription(_ type: UInt8) -> String {
        switch type {
        case UInt8(ascii: "@"): return "Palette"
        case UInt8(ascii: "B"): return "Picture"
        case UInt8(ascii: "C"), UInt8(ascii: "D"): return "Mip texture"
        case UInt8(ascii: "E"): return "Console picture"
        case UInt8(ascii: "F"): return "Font"
        default: return String(format: "Type 0x%02X", type)
        }
    }

    private static func drawGalleryTileBackground(in tile: NSRect) {
        let path = NSBezierPath(roundedRect: tile.insetBy(dx: 0.5, dy: 0.5), xRadius: 6, yRadius: 6)
        NSColor.controlBackgroundColor.setFill()
        path.fill()
        NSColor.separatorColor.setStroke()
        path.lineWidth = 1
        path.stroke()
    }

    private static func drawGalleryTile(_ item: GalleryItem, in tile: NSRect) {
        drawGalleryTileBackground(in: tile)

        let artworkFrame = NSRect(
            x: tile.midX - galleryArtworkSize / 2,
            y: tile.maxY - 6 - galleryArtworkSize,
            width: galleryArtworkSize,
            height: galleryArtworkSize
        )
        if let image = item.image, image.size.width > 0, image.size.height > 0 {
            let scale = min(
                artworkFrame.width / image.size.width,
                artworkFrame.height / image.size.height
            )
            let drawSize = NSSize(width: image.size.width * scale, height: image.size.height * scale)
            let drawRect = NSRect(
                x: artworkFrame.midX - drawSize.width / 2,
                y: artworkFrame.midY - drawSize.height / 2,
                width: drawSize.width,
                height: drawSize.height
            )
            NSGraphicsContext.current?.imageInterpolation = .none
            image.draw(in: drawRect, from: .zero, operation: .sourceOver, fraction: 1)
        } else {
            drawGalleryText(
                "?",
                in: NSRect(x: artworkFrame.minX, y: artworkFrame.midY - 20, width: artworkFrame.width, height: 40),
                font: .systemFont(ofSize: 32, weight: .light),
                color: .tertiaryLabelColor
            )
        }

        drawGalleryText(
            item.name,
            in: NSRect(x: tile.minX + 6, y: tile.minY + 18, width: tile.width - 12, height: 16),
            font: .systemFont(ofSize: 12, weight: .semibold),
            color: .labelColor
        )
        drawGalleryText(
            item.detail,
            in: NSRect(x: tile.minX + 6, y: tile.minY + 3, width: tile.width - 12, height: 14),
            font: .systemFont(ofSize: 10),
            color: .secondaryLabelColor
        )
    }

    private static func drawGalleryOverflowTile(hiddenCount: Int, in tile: NSRect) {
        drawGalleryTileBackground(in: tile)
        drawGalleryText(
            "+\(hiddenCount) more",
            in: NSRect(x: tile.minX + 6, y: tile.midY - 10, width: tile.width - 12, height: 20),
            font: .systemFont(ofSize: 13, weight: .semibold),
            color: .secondaryLabelColor
        )
    }

    private static func drawGalleryText(_ text: String, in rect: NSRect, font: NSFont, color: NSColor) {
        let paragraph = NSMutableParagraphStyle()
        paragraph.alignment = .center
        paragraph.lineBreakMode = .byTruncatingTail
        (text as NSString).draw(
            with: rect,
            options: [.usesLineFragmentOrigin, .truncatesLastVisibleLine],
            attributes: [
                .font: font,
                .foregroundColor: color,
                .paragraphStyle: paragraph,
            ],
            context: nil
        )
    }

    static func textureImages(data: Data) -> [(name: String, image: NSImage)] {
        guard let entries = entries(in: data) else { return [] }
        let isWad3 = String(data: data.prefix(4), encoding: .ascii) == "WAD3"
        return entries.compactMap { entry in
            guard entry.type == Character("D").asciiValue,
                  entry.compression == 0,
                  let image = decodeMiptex(entry: entry, data: data, isWad3: isWad3) else {
                return nil
            }
            return (entry.name, image)
        }
    }

    private static func entries(in data: Data) -> [Entry]? {
        guard data.count >= 12 else { return nil }
        let magic = String(data: data.prefix(4), encoding: .ascii)
        guard magic == "WAD2" || magic == "WAD3" else { return nil }

        guard let dirEntries = BspPreviewRenderer.readInt32LE(data, offset: 4),
              let dirOffset = BspPreviewRenderer.readInt32LE(data, offset: 8),
              dirEntries > 0, dirEntries <= 4_096, dirOffset >= 0 else {
            return nil
        }

        let entrySize = 32
        let directorySizeResult = dirEntries.multipliedReportingOverflow(by: entrySize)
        guard !directorySizeResult.overflow else { return nil }
        let directoryEndResult = dirOffset.addingReportingOverflow(directorySizeResult.partialValue)
        guard !directoryEndResult.overflow else { return nil }
        let directoryEnd = directoryEndResult.partialValue
        guard directoryEnd <= data.count else { return nil }

        var entries: [Entry] = []
        entries.reserveCapacity(dirEntries)

        for i in 0..<dirEntries {
            let base = dirOffset + i * entrySize
            guard base + entrySize <= data.count else { continue }
            guard let offset = BspPreviewRenderer.readInt32LE(data, offset: base),
                  let dsize = BspPreviewRenderer.readInt32LE(data, offset: base + 4),
                  let size = BspPreviewRenderer.readInt32LE(data, offset: base + 8) else {
                continue
            }
            let type = data[base + 12]
            let compression = data[base + 13]
            let nameData = data.subdata(in: base + 16 ..< base + 32)
            let name = asciiStringFromNullTerminated(nameData)

            let lumpEnd = offset.addingReportingOverflow(dsize)
            guard offset >= 0, dsize > 0, !lumpEnd.overflow,
                  lumpEnd.partialValue <= data.count else { continue }
            entries.append(Entry(
                offset: offset,
                dsize: dsize,
                size: size,
                type: type,
                compression: compression,
                name: name
            ))
        }
        return entries
    }

    private static func decodeImage(entry: Entry, data: Data) -> NSImage? {
        // Palette entries are not images.
        if entry.type == Character("@").asciiValue { return nil }

        if entry.type == Character("D").asciiValue {
            return decodeMiptex(entry: entry, data: data, isWad3: false)
        }

        // Treat others as simple header (width, height, then palettized pixels).
        guard entry.offset + 8 <= data.count else { return nil }
        guard let width = BspPreviewRenderer.readInt32LE(data, offset: entry.offset),
              let height = BspPreviewRenderer.readInt32LE(data, offset: entry.offset + 4),
              PakPreviewLimits.isSafe(width: width, height: height) else { return nil }

        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue
        guard pixelCount > 0 else { return nil }

        let pixelStart = entry.offset + 8
        let pixelEnd = pixelStart.addingReportingOverflow(pixelCount)
        let lumpEnd = entry.offset.addingReportingOverflow(entry.dsize)
        guard !pixelEnd.overflow, !lumpEnd.overflow,
              pixelEnd.partialValue <= lumpEnd.partialValue,
              pixelEnd.partialValue <= data.count else { return nil }

        let pixels = data.subdata(in: pixelStart ..< pixelStart + pixelCount)
        return image(from: pixels, width: width, height: height)
    }

    private static func decodeMiptex(
        entry: Entry,
        data: Data,
        isWad3: Bool,
        transparentIndex: Int? = nil
    ) -> NSImage? {
        let base = entry.offset
        guard base + 40 <= data.count else { return nil }

        guard let width = BspPreviewRenderer.readInt32LE(data, offset: base + 16),
              let height = BspPreviewRenderer.readInt32LE(data, offset: base + 20),
              let ofs1 = BspPreviewRenderer.readInt32LE(data, offset: base + 24),
              PakPreviewLimits.isSafe(width: width, height: height), ofs1 >= 0 else {
            return nil
        }

        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue
        guard pixelCount > 0 else { return nil }

        let pixelStartResult = base.addingReportingOverflow(ofs1)
        guard !pixelStartResult.overflow else { return nil }
        let pixelStart = pixelStartResult.partialValue
        let pixelEnd = pixelStart.addingReportingOverflow(pixelCount)
        let lumpEnd = base.addingReportingOverflow(entry.dsize)
        guard !pixelEnd.overflow, !lumpEnd.overflow,
              pixelEnd.partialValue <= lumpEnd.partialValue,
              pixelEnd.partialValue <= data.count else { return nil }

        let pixels = data.subdata(in: pixelStart ..< pixelStart + pixelCount)
        let palette: [UInt8]
        if isWad3,
           let ofs4 = BspPreviewRenderer.readInt32LE(data, offset: base + 36) {
            let paletteBase = base.addingReportingOverflow(ofs4)
            let paletteCount = paletteBase.partialValue.addingReportingOverflow(pixelCount / 64)
            let paletteEnd = paletteCount.partialValue.addingReportingOverflow(770)
            if !paletteBase.overflow, !paletteCount.overflow, !paletteEnd.overflow,
               paletteCount.partialValue >= base,
               paletteEnd.partialValue <= lumpEnd.partialValue,
               paletteEnd.partialValue <= data.count,
               (Int(data[paletteCount.partialValue]) |
                (Int(data[paletteCount.partialValue + 1]) << 8)) == 256 {
                palette = Array(
                    data[paletteCount.partialValue + 2 ..< paletteEnd.partialValue])
            } else {
                return nil
            }
        } else {
            palette = QuakePalette.bytes
        }
        return image(
            from: pixels,
            width: width,
            height: height,
            palette: palette,
            transparentIndex: transparentIndex
        )
    }

    private static func image(
        from pixels: Data,
        width: Int,
        height: Int,
        palette: [UInt8] = QuakePalette.bytes,
        transparentIndex: Int? = 255
    ) -> NSImage? {
        guard palette.count >= 768,
              PakPreviewLimits.isSafe(width: width, height: height) else { return nil }

        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue
        guard pixels.count >= pixelCount else { return nil }

        let rgbaBytesResult = pixelCount.multipliedReportingOverflow(by: 4)
        guard !rgbaBytesResult.overflow else { return nil }
        var rgba = Data(count: rgbaBytesResult.partialValue)

        var conversionSucceeded = true
        rgba.withUnsafeMutableBytes { destBuffer in
            guard let dest = destBuffer.bindMemory(to: UInt8.self).baseAddress else {
                conversionSucceeded = false
                return
            }

            pixels.withUnsafeBytes { srcBuffer in
                guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                    conversionSucceeded = false
                    return
                }

                for i in 0..<pixelCount {
                    let paletteIndex = Int(src[i])
                    if paletteIndex == transparentIndex {
                        let destIndex = i * 4
                        dest[destIndex] = 0
                        dest[destIndex + 1] = 0
                        dest[destIndex + 2] = 0
                        dest[destIndex + 3] = 0
                        continue
                    }
                    let paletteOffset = paletteIndex * 3
                    guard paletteOffset + 2 < palette.count else {
                        conversionSucceeded = false
                        return
                    }
                    let destIndex = i * 4
                    dest[destIndex] = palette[paletteOffset]
                    dest[destIndex + 1] = palette[paletteOffset + 1]
                    dest[destIndex + 2] = palette[paletteOffset + 2]
                    dest[destIndex + 3] = 255
                }
            }
        }

        guard conversionSucceeded else { return nil }

        guard let provider = CGDataProvider(data: rgba as CFData) else { return nil }
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue)
        guard let cgImage = CGImage(
            width: width,
            height: height,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: width * 4,
            space: colorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: true,
            intent: .defaultIntent
        ) else {
            return nil
        }

        return NSImage(cgImage: cgImage, size: NSSize(width: width, height: height))
    }

    private static func contactSheet(from images: [NSImage]) -> NSImage? {
        let tileSize: CGFloat = 64
        let columns = 4
        let rows = Int(ceil(Double(images.count) / Double(columns)))
        let sheetSize = NSSize(width: CGFloat(columns) * tileSize, height: CGFloat(rows) * tileSize)
        guard sheetSize.width > 0, sheetSize.height > 0 else { return nil }

        let sheet = NSImage(size: sheetSize)
        sheet.lockFocus()
        NSColor.clear.setFill()
        NSRect(origin: .zero, size: sheetSize).fill()

        for (index, image) in images.enumerated() {
            let col = index % columns
            let row = index / columns
            let tileOrigin = NSPoint(x: CGFloat(col) * tileSize, y: sheetSize.height - CGFloat(row + 1) * tileSize)
            let targetRect = NSRect(origin: tileOrigin, size: NSSize(width: tileSize, height: tileSize))

            let rep = image.bestRepresentation(for: NSRect(origin: .zero, size: image.size), context: nil, hints: nil)
            NSGraphicsContext.current?.imageInterpolation = .high
            rep?.draw(in: targetRect)
        }

        sheet.unlockFocus()
        return sheet
    }

    private static func asciiStringFromNullTerminated(_ data: Data) -> String {
        let trimmed = data.prefix { $0 != 0 }
        return String(bytes: trimmed, encoding: .ascii) ?? ""
    }
}

private enum PcxPreviewRenderer {
    static func renderImage(data: Data) -> NSImage? {
        guard data.count >= 128, data[0] == 0x0A else { return nil }

        let encoding = data[2]
        guard encoding == 0 || encoding == 1 else { return nil }

        let bitsPerPixel = Int(data[3])
        let xMin = readUInt16LE(data, offset: 4) ?? 0
        let yMin = readUInt16LE(data, offset: 6) ?? 0
        let xMax = readUInt16LE(data, offset: 8) ?? 0
        let yMax = readUInt16LE(data, offset: 10) ?? 0
        let width = xMax - xMin + 1
        let height = yMax - yMin + 1

        guard PakPreviewLimits.isSafe(width: width, height: height) else { return nil }

        let colorPlanes = Int(data[65])
        let bytesPerLine = readUInt16LE(data, offset: 66) ?? 0
        guard colorPlanes > 0, bytesPerLine >= width else { return nil }

        let rowStrideResult = colorPlanes.multipliedReportingOverflow(by: bytesPerLine)
        guard !rowStrideResult.overflow else { return nil }
        let rowStride = rowStrideResult.partialValue

        let decodedByteCountResult = rowStride.multipliedReportingOverflow(by: height)
        guard !decodedByteCountResult.overflow else { return nil }
        let decodedByteCount = decodedByteCountResult.partialValue
        guard decodedByteCount <= PakPreviewLimits.maximumPixelCount * 4 else { return nil }

        let sourceLimit: Int
        let paletteOffset: Int?
        if bitsPerPixel == 8, colorPlanes == 1, data.count >= 897 {
            let candidate = data.count - 769
            if candidate >= 128, data[candidate] == 0x0C {
                sourceLimit = candidate
                paletteOffset = candidate + 1
            } else {
                sourceLimit = data.count
                paletteOffset = nil
            }
        } else {
            sourceLimit = data.count
            paletteOffset = nil
        }

        guard let decoded = decodeImageData(
            data,
            start: 128,
            limit: sourceLimit,
            expectedByteCount: decodedByteCount,
            isRLE: encoding == 1
        ) else {
            return nil
        }

        let rgbaByteCountResult = width.multipliedReportingOverflow(by: height)
        guard !rgbaByteCountResult.overflow else { return nil }
        let pixelCount = rgbaByteCountResult.partialValue

        let rgbaStorageResult = pixelCount.multipliedReportingOverflow(by: 4)
        guard !rgbaStorageResult.overflow else { return nil }
        var rgba = Data(count: rgbaStorageResult.partialValue)

        var conversionSucceeded = true
        rgba.withUnsafeMutableBytes { destBuffer in
            guard let dest = destBuffer.bindMemory(to: UInt8.self).baseAddress else {
                conversionSucceeded = false
                return
            }

            decoded.withUnsafeBytes { srcBuffer in
                guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                    conversionSucceeded = false
                    return
                }

                if bitsPerPixel == 8, colorPlanes == 1 {
                    guard let paletteOffset, paletteOffset + 768 <= data.count else {
                        conversionSucceeded = false
                        return
                    }

                    for y in 0..<height {
                        let rowBase = y * rowStride
                        for x in 0..<width {
                            let paletteIndex = Int(src[rowBase + x])
                            let colorBase = paletteOffset + paletteIndex * 3
                            guard colorBase + 2 < data.count else {
                                conversionSucceeded = false
                                return
                            }

                            let destIndex = (y * width + x) * 4
                            dest[destIndex] = data[colorBase]
                            dest[destIndex + 1] = data[colorBase + 1]
                            dest[destIndex + 2] = data[colorBase + 2]
                            dest[destIndex + 3] = 255
                        }
                    }
                    return
                }

                guard bitsPerPixel == 8, colorPlanes == 3 || colorPlanes == 4 else {
                    conversionSucceeded = false
                    return
                }

                for y in 0..<height {
                    let rowBase = y * rowStride
                    let redBase = rowBase
                    let greenBase = rowBase + bytesPerLine
                    let blueBase = rowBase + bytesPerLine * 2
                    let alphaBase = colorPlanes == 4 ? rowBase + bytesPerLine * 3 : -1

                    for x in 0..<width {
                        let destIndex = (y * width + x) * 4
                        dest[destIndex] = src[redBase + x]
                        dest[destIndex + 1] = src[greenBase + x]
                        dest[destIndex + 2] = src[blueBase + x]
                        dest[destIndex + 3] = colorPlanes == 4 ? src[alphaBase + x] : 255
                    }
                }
            }
        }

        guard conversionSucceeded else { return nil }
        return image(fromRGBA: rgba, width: width, height: height)
    }

    private static func decodeImageData(
        _ data: Data,
        start: Int,
        limit: Int,
        expectedByteCount: Int,
        isRLE: Bool
    ) -> Data? {
        guard start >= 0, limit >= start, limit <= data.count, expectedByteCount >= 0 else {
            return nil
        }

        if !isRLE {
            guard limit - start >= expectedByteCount else { return nil }
            return data.subdata(in: start ..< start + expectedByteCount)
        }

        var output = Data(count: expectedByteCount)
        var sourceIndex = start
        var success = true

        output.withUnsafeMutableBytes { destBuffer in
            guard let dest = destBuffer.bindMemory(to: UInt8.self).baseAddress else {
                success = false
                return
            }

            data.withUnsafeBytes { srcBuffer in
                guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                    success = false
                    return
                }

                var destIndex = 0
                while destIndex < expectedByteCount {
                    guard sourceIndex < limit else {
                        success = false
                        break
                    }

                    let value = src[sourceIndex]
                    sourceIndex += 1

                    if (value & 0xC0) == 0xC0 {
                        let runLength = Int(value & 0x3F)
                        guard runLength > 0, sourceIndex < limit else {
                            success = false
                            break
                        }

                        let repeatedValue = src[sourceIndex]
                        sourceIndex += 1

                        guard destIndex + runLength <= expectedByteCount else {
                            success = false
                            break
                        }

                        for _ in 0..<runLength {
                            dest[destIndex] = repeatedValue
                            destIndex += 1
                        }
                    } else {
                        dest[destIndex] = value
                        destIndex += 1
                    }
                }
            }
        }

        return success ? output : nil
    }

    private static func image(fromRGBA rgba: Data, width: Int, height: Int) -> NSImage? {
        guard PakPreviewLimits.isSafe(width: width, height: height) else { return nil }
        guard let provider = CGDataProvider(data: rgba as CFData) else { return nil }
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGBitmapInfo(rawValue: CGImageAlphaInfo.last.rawValue)
        guard let cgImage = CGImage(
            width: width,
            height: height,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: width * 4,
            space: colorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: true,
            intent: .defaultIntent
        ) else {
            return nil
        }

        return NSImage(cgImage: cgImage, size: NSSize(width: width, height: height))
    }

    private static func readUInt16LE(_ data: Data, offset: Int) -> Int? {
        guard offset + 2 <= data.count else { return nil }
        let low = Int(data[offset])
        let high = Int(data[offset + 1]) << 8
        return low | high
    }
}

enum TgaPreviewRenderer {
    static func renderImage(data: Data) -> NSImage? {
        guard data.count >= 18 else { return nil }

        let idLength = Int(data[0])
        let colorMapType = data[1]
        let imageType = data[2]
        guard colorMapType == 0 else { return nil }

        let colorMapLength = readUInt16LE(data, offset: 5) ?? 0
        let colorMapEntrySize = Int(data[7])
        let colorMapBytesResult = colorMapLength.multipliedReportingOverflow(by: (colorMapEntrySize + 7) / 8)
        guard !colorMapBytesResult.overflow else { return nil }
        let baseOffset = 18 + idLength
        let pixelDataOffsetResult = baseOffset.addingReportingOverflow(colorMapBytesResult.partialValue)
        guard !pixelDataOffsetResult.overflow else { return nil }
        let pixelDataOffset = pixelDataOffsetResult.partialValue
        guard pixelDataOffset <= data.count else { return nil }

        guard let width = readUInt16LE(data, offset: 12),
              let height = readUInt16LE(data, offset: 14),
              PakPreviewLimits.isSafe(width: width, height: height) else { return nil }

        let pixelDepth = data[16]
        let descriptor = data[17]
        let originTop = (descriptor & 0x20) != 0
        let originLeft = (descriptor & 0x10) == 0

        let supportedType = imageType == 2 || imageType == 3 || imageType == 10 || imageType == 11
        guard supportedType else { return nil }
        let isGrayscale = imageType == 3 || imageType == 11
        let isRle = imageType == 10 || imageType == 11

        let bytesPerPixel: Int
        switch (isGrayscale, pixelDepth) {
        case (true, 8):
            bytesPerPixel = 1
        case (true, 16):
            bytesPerPixel = 2
        case (false, 24):
            bytesPerPixel = 3
        case (false, 32):
            bytesPerPixel = 4
        case (false, 16):
            bytesPerPixel = 2
        default:
            return nil
        }

        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue

        let rgbaBytesResult = pixelCount.multipliedReportingOverflow(by: 4)
        guard !rgbaBytesResult.overflow else { return nil }
        var rgba = Data(count: rgbaBytesResult.partialValue)

        var conversionSucceeded = true
        rgba.withUnsafeMutableBytes { destBuffer in
            guard let dest = destBuffer.bindMemory(to: UInt8.self).baseAddress else {
                conversionSucceeded = false
                return
            }

            data.withUnsafeBytes { srcBuffer in
                guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                    conversionSucceeded = false
                    return
                }

                func pixel(from offset: Int) -> (UInt8, UInt8, UInt8, UInt8)? {
                    guard offset >= 0, offset + bytesPerPixel <= data.count else { return nil }
                    let base = src + offset

                    if isGrayscale {
                        let value = base[0]
                        let alpha: UInt8 = bytesPerPixel == 2 ? base[1] : 255
                        return (value, value, value, alpha)
                    }

                    switch bytesPerPixel {
                    case 2:
                        let raw = UInt16(base[0]) | (UInt16(base[1]) << 8)
                        let b5 = raw & 0x1F
                        let g5 = (raw >> 5) & 0x1F
                        let r5 = (raw >> 10) & 0x1F
                        let alphaBit = (descriptor & 0x0F) > 0 ? ((raw & 0x8000) != 0) : true
                        let r = UInt8((r5 << 3) | (r5 >> 2))
                        let g = UInt8((g5 << 3) | (g5 >> 2))
                        let b = UInt8((b5 << 3) | (b5 >> 2))
                        let a: UInt8 = alphaBit ? 255 : 0
                        return (r, g, b, a)
                    case 3:
                        return (base[2], base[1], base[0], 255)
                    case 4:
                        return (base[2], base[1], base[0], base[3])
                    default:
                        return nil
                    }
                }

                func write(_ pixel: (UInt8, UInt8, UInt8, UInt8), at index: Int) -> Bool {
                    guard index >= 0, index < pixelCount else { return false }
                    let x = index % width
                    let y = index / width
                    let targetX = originLeft ? x : (width - 1 - x)
                    let targetY = originTop ? y : (height - 1 - y)
                    let destIndex = (targetY * width + targetX) * 4
                    dest[destIndex] = pixel.0
                    dest[destIndex + 1] = pixel.1
                    dest[destIndex + 2] = pixel.2
                    dest[destIndex + 3] = pixel.3
                    return true
                }

                var sourceIndex = pixelDataOffset
                var pixelIndex = 0

                func decodeRawPixels(count: Int) -> Bool {
                    for _ in 0..<count {
                        guard let rgbaPixel = pixel(from: sourceIndex) else { return false }
                        guard write(rgbaPixel, at: pixelIndex) else { return false }
                        pixelIndex += 1
                        sourceIndex += bytesPerPixel
                    }
                    return true
                }

                if isRle {
                    while pixelIndex < pixelCount {
                        guard sourceIndex < data.count else {
                            conversionSucceeded = false
                            break
                        }
                        let packetHeader = src[sourceIndex]
                        sourceIndex += 1
                        let packetCount = Int(packetHeader & 0x7F) + 1

                        if (packetHeader & 0x80) != 0 {
                            guard let rgbaPixel = pixel(from: sourceIndex) else {
                                conversionSucceeded = false
                                break
                            }
                            sourceIndex += bytesPerPixel
                            for _ in 0..<packetCount {
                                if pixelIndex >= pixelCount { break }
                                guard write(rgbaPixel, at: pixelIndex) else {
                                    conversionSucceeded = false
                                    break
                                }
                                pixelIndex += 1
                            }
                            if !conversionSucceeded { break }
                        } else {
                            if !decodeRawPixels(count: packetCount) {
                                conversionSucceeded = false
                                break
                            }
                        }
                    }
                } else {
                    let expectedBytesResult = pixelCount.multipliedReportingOverflow(by: bytesPerPixel)
                    guard !expectedBytesResult.overflow else {
                        conversionSucceeded = false
                        return
                    }
                    let expectedBytes = expectedBytesResult.partialValue
                    let neededBytes = pixelDataOffset.addingReportingOverflow(expectedBytes)
                    guard !neededBytes.overflow, neededBytes.partialValue <= data.count else {
                        conversionSucceeded = false
                        return
                    }
                    conversionSucceeded = decodeRawPixels(count: pixelCount)
                }

                if conversionSucceeded && pixelIndex != pixelCount {
                    conversionSucceeded = false
                }
            }
        }

        guard conversionSucceeded else { return nil }

        guard let provider = CGDataProvider(data: rgba as CFData) else { return nil }
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGBitmapInfo(rawValue: CGImageAlphaInfo.last.rawValue)
        guard let cgImage = CGImage(
            width: width,
            height: height,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: width * 4,
            space: colorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: true,
            intent: .defaultIntent
        ) else {
            return nil
        }

        return NSImage(cgImage: cgImage, size: NSSize(width: width, height: height))
    }

    private static func readUInt16LE(_ data: Data, offset: Int) -> Int? {
        guard offset + 2 <= data.count else { return nil }
        let low = UInt16(data[offset])
        let high = UInt16(data[offset + 1]) << 8
        return Int(low | high)
    }
}

enum LmpPreviewRenderer {
    private enum HeaderType {
        case none
        case simple
    }

    private enum PixelType {
        case palettized
        case rgb

        var bytesPerPixel: Int {
            switch self {
            case .palettized:
                return 1
            case .rgb:
                return 3
            }
        }
    }

    private struct SpecialCase {
        let width: Int
        let height: Int
        let header: HeaderType
        let pixelType: PixelType
        let transparentIndex: Int?
    }

    private static let specialCases: [String: SpecialCase] = [
        "conchars": SpecialCase(width: 128, height: 128, header: .none, pixelType: .palettized, transparentIndex: 0),
        "conchars.lmp": SpecialCase(width: 128, height: 128, header: .none, pixelType: .palettized, transparentIndex: 0),
        "pop.lmp": SpecialCase(width: 16, height: 16, header: .none, pixelType: .palettized, transparentIndex: 255),
        "colormap.lmp": SpecialCase(width: 256, height: 64, header: .none, pixelType: .palettized, transparentIndex: 255)
    ]

    static func renderImage(fileName: String, data: Data) -> NSImage? {
        let normalizedName = fileName.lowercased()
        let baseName = normalizedName.split(separator: "/").last.map(String.init) ?? normalizedName
        let rootName = baseName.split(separator: ".").first.map(String.init) ?? baseName
        let matchedSpecial = specialCases[baseName] ?? specialCases[rootName]

        var header: HeaderType = matchedSpecial?.header ?? .simple
        var pixelType: PixelType = matchedSpecial?.pixelType ?? .palettized
        var width = matchedSpecial?.width ?? 0
        var height = matchedSpecial?.height ?? 0
        var offset = header == .simple ? 8 : 0

        let transparencyIndex: Int?
        if pixelType == .palettized {
            transparencyIndex = matchedSpecial?.transparentIndex ?? 255
        } else {
            transparencyIndex = nil
        }

        if matchedSpecial == nil && data.count == 768 {
            // Palette files do not carry a header; treat as a 16x16 RGB swatch.
            header = .none
            pixelType = .rgb
            width = 16
            height = 16
            offset = 0
        }

        if header == .simple {
            guard let parsedWidth = readInt32LE(data, offset: 0),
                  let parsedHeight = readInt32LE(data, offset: 4) else {
                return nil
            }
            width = parsedWidth
            height = parsedHeight
        }

        guard PakPreviewLimits.isSafe(width: width, height: height) else { return nil }
        let pixelCountResult = width.multipliedReportingOverflow(by: height)
        guard !pixelCountResult.overflow else { return nil }
        let pixelCount = pixelCountResult.partialValue

        let bytesPerPixel = pixelType.bytesPerPixel
        let expectedBytesResult = pixelCount.multipliedReportingOverflow(by: bytesPerPixel)
        guard !expectedBytesResult.overflow else { return nil }
        let expectedBytes = expectedBytesResult.partialValue

        guard data.count >= offset + expectedBytes else { return nil }
        let pixelData = data.subdata(in: offset ..< offset + expectedBytes)

        let rgbaBytesResult = pixelCount.multipliedReportingOverflow(by: 4)
        guard !rgbaBytesResult.overflow else { return nil }
        var rgba = Data(count: rgbaBytesResult.partialValue)

        var conversionSucceeded = true
        rgba.withUnsafeMutableBytes { destBuffer in
            guard let dest = destBuffer.bindMemory(to: UInt8.self).baseAddress else {
                conversionSucceeded = false
                return
            }

            switch pixelType {
            case .rgb:
                pixelData.withUnsafeBytes { srcBuffer in
                    guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                        conversionSucceeded = false
                        return
                    }
                    for i in 0..<pixelCount {
                        let srcIndex = i * 3
                        let destIndex = i * 4
                        dest[destIndex] = src[srcIndex]
                        dest[destIndex + 1] = src[srcIndex + 1]
                        dest[destIndex + 2] = src[srcIndex + 2]
                        dest[destIndex + 3] = 255
                    }
                }
            case .palettized:
                let palette = QuakePalette.bytes
                guard palette.count >= 768 else {
                    conversionSucceeded = false
                    return
                }

                pixelData.withUnsafeBytes { srcBuffer in
                    guard let src = srcBuffer.bindMemory(to: UInt8.self).baseAddress else {
                        conversionSucceeded = false
                        return
                    }

                    for i in 0..<pixelCount {
                        let paletteIndex = Int(src[i])
                        let destIndex = i * 4

                        if let transparencyIndex, paletteIndex == transparencyIndex {
                            dest[destIndex] = 0
                            dest[destIndex + 1] = 0
                            dest[destIndex + 2] = 0
                            dest[destIndex + 3] = 0
                            continue
                        }

                        let paletteOffset = paletteIndex * 3
                        guard paletteOffset + 2 < palette.count else {
                            conversionSucceeded = false
                            return
                        }

                        dest[destIndex] = palette[paletteOffset]
                        dest[destIndex + 1] = palette[paletteOffset + 1]
                        dest[destIndex + 2] = palette[paletteOffset + 2]
                        dest[destIndex + 3] = 255
                    }
                }
            }
        }

        guard conversionSucceeded else { return nil }

        guard let provider = CGDataProvider(data: rgba as CFData) else { return nil }
        let colorSpace = CGColorSpaceCreateDeviceRGB()
        let bitmapInfo = CGBitmapInfo(rawValue: CGImageAlphaInfo.premultipliedLast.rawValue)
        guard let cgImage = CGImage(
            width: width,
            height: height,
            bitsPerComponent: 8,
            bitsPerPixel: 32,
            bytesPerRow: width * 4,
            space: colorSpace,
            bitmapInfo: bitmapInfo,
            provider: provider,
            decode: nil,
            shouldInterpolate: true,
            intent: .defaultIntent
        ) else {
            return nil
        }

        return NSImage(cgImage: cgImage, size: NSSize(width: width, height: height))
    }

    private static func readInt32LE(_ data: Data, offset: Int) -> Int? {
        guard offset >= 0, offset + 4 <= data.count else { return nil }
        let b0 = UInt32(data[data.startIndex + offset])
        let b1 = UInt32(data[data.startIndex + offset + 1]) << 8
        let b2 = UInt32(data[data.startIndex + offset + 2]) << 16
        let b3 = UInt32(data[data.startIndex + offset + 3]) << 24
        return Int(Int32(bitPattern: b0 | b1 | b2 | b3))
    }
}

enum QuakePalette {
    static let bytes: [UInt8] = {
        guard let data = Data(base64Encoded: """
AAAADw8PHx8fLy8vPz8/S0tLW1tba2tre3t7i4uLm5ubq6uru7u7y8vL29vb6+vrDwsHFw8LHxcLJxsPLyMTNysXPy8XSzcbUzsbW0MfY0sfa1Mfc1cfe18jg2cjj28jCwsPExMbGxsnJyczLy8/NzdLPz9XR0dnT09zW1t/Y2OLa2uXc3Oje3uvg4O7i4vLAAAABwcACwsAExMAGxsAIyMAKysHLy8HNzcHPz8HR0cHS0sLU1MLW1sLY2MLa2sPBwAADwAAFwAAHwAAJwAALwAANwAAPwAARwAATwAAVwAAXwAAZwAAbwAAdwAAfwAAExMAGxsAIyMALysANy8AQzcASzsHV0MHX0cHa0sLd1MPg1cTi1sTl18bo2Mfr2cjIxMHLxcLOx8PSyMTVysXYy8fczcjfzsrj0Mzn08zr2Mvv3cvz48r36sn78sf//MbCwcAGxMAKyMPNysTRzMbUzcjYz8rb0czf1M/i19Hm2tTp3tft4drw5N706OL47OXq4ujn3+Xk3OHi2d7f1tvd1Nja0tXXz9LVzdDSy83QycvNx8jKxcbIxMTFwsLDwcHu3Ofr2uPo1+Dl1d3i09rf0tfc0NTaztLXzM/Uys3RyMrOx8jLxcbIxMTFwsLDwcH28O7y7Onv6Obr5eLo4d7l3tvh29fe2NTa1dHX0s7Uz8zQzMnNysfJx8XGxMPDwsHb4N7Z3tvX3NnV2tfT2NXR1tPP1NHN0s/L0M3KzsvIzMnHysfFyMXDxsTCxMLBwsH//Mb798X28sTy7cPu6cPq5cLm4MHi3MHe2MHa1MAW0cASzcAOysAKx8AGw8ACwcAAAD/CwvvExPfGxvPIyO/KyuvLy+fLy+PLy9/Ly9vLy9fKytPIyM/GxsvExMfCwsPKwAAOwAASwcAXwcAbw8AfxcHkx8HoycLtzMPw0sbz2Mr238745dP56tf779399OLp3s7t5s3x8M35+NXf7//q+f/1///ZwAAiwAAswAA1wAA/wAA//OT//fH////n1tT
""") else {
            return []
        }
        return Array(data)
    }()
}
