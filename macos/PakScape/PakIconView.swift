import SwiftUI
import AppKit
import QuartzCore

private final class PakIconCollectionView: NSCollectionView {
    var onHandledKeyDown: ((NSEvent) -> Bool)?
    var contextMenuProvider: ((IndexPath) -> NSMenu?)?
    var renameHandler: (() -> Void)?
    var onRenameClick: ((IndexPath) -> Void)?
    var getInfoHandler: (() -> Bool)?

    private var lastMouseDownIndexPath: IndexPath?
    private var lastMouseDownWasOnAlreadySelectedItem = false
    private var lastMouseDownWasOnNameText = false

    override func keyDown(with event: NSEvent) {
        if let onHandledKeyDown, onHandledKeyDown(event) {
            return
        }
        super.keyDown(with: event)
    }

    override func performKeyEquivalent(with event: NSEvent) -> Bool {
        let modifiers = event.modifierFlags.intersection([.command, .option, .control, .shift])
        if modifiers == [.command],
           event.charactersIgnoringModifiers?.lowercased() == "i",
           getInfoHandler?() == true {
            return true
        }
        return super.performKeyEquivalent(with: event)
    }

    override func mouseDown(with event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        let indexPath = indexPathForItem(at: point)

        lastMouseDownIndexPath = indexPath
        lastMouseDownWasOnAlreadySelectedItem = false
        lastMouseDownWasOnNameText = false

        if let indexPath {
            lastMouseDownWasOnAlreadySelectedItem = selectionIndexPaths.contains(indexPath)
            if let item = item(at: indexPath) as? PakIconItem {
                let pointInItem = item.view.convert(point, from: self)
                let pointInNameField = item.nameField.convert(pointInItem, from: item.view)
                lastMouseDownWasOnNameText = isPointInRenderedText(pointInNameField, textField: item.nameField)
            }
        }

        super.mouseDown(with: event)
    }

    override func mouseUp(with event: NSEvent) {
        super.mouseUp(with: event)

        guard event.type == .leftMouseUp, event.clickCount == 1 else { return }
        guard lastMouseDownWasOnAlreadySelectedItem,
              lastMouseDownWasOnNameText,
              let indexPath = lastMouseDownIndexPath else { return }

        onRenameClick?(indexPath)
    }

    private func isPointInRenderedText(_ point: NSPoint, textField: NSTextField) -> Bool {
        guard textField.bounds.contains(point) else { return false }

        let drawingRect: NSRect
        if let cell = textField.cell {
            drawingRect = cell.drawingRect(forBounds: textField.bounds)
        } else {
            drawingRect = textField.bounds
        }

        let attributedString = textField.attributedStringValue
        guard attributedString.length > 0 else { return false }

        let textStorage = NSTextStorage(attributedString: attributedString)
        let layoutManager = NSLayoutManager()
        let textContainer = NSTextContainer(size: drawingRect.size)
        textContainer.lineFragmentPadding = 0

        layoutManager.addTextContainer(textContainer)
        textStorage.addLayoutManager(layoutManager)
        layoutManager.ensureLayout(for: textContainer)

        let usedRect = layoutManager.usedRect(for: textContainer)
        let renderedRect = NSRect(
            x: drawingRect.minX + usedRect.minX,
            y: drawingRect.minY + usedRect.minY,
            width: usedRect.width,
            height: usedRect.height
        )

        return renderedRect.contains(point)
    }

    override func menu(for event: NSEvent) -> NSMenu? {
        let point = convert(event.locationInWindow, from: nil)
        if let indexPath = indexPathForItem(at: point) {
            if !selectionIndexPaths.contains(indexPath) {
                deselectAll(nil)
                selectItems(at: [indexPath], scrollPosition: [])
                delegate?.collectionView?(self, didSelectItemsAt: [indexPath])
            }
            if let menu = contextMenuProvider?(indexPath) {
                return menu
            }
        }
        return super.menu(for: event)
    }

    @objc func renameSelectedItem(_ sender: Any?) {
        renameHandler?()
    }

    @objc func showPakItemInfo(_ sender: Any?) {
        _ = getInfoHandler?()
    }
}

fileprivate enum IconZoomLevel: Int {
    case small = 0
    case medium = 1
    case large = 2

    var itemSize: NSSize {
        switch self {
        case .small:
            return NSSize(width: 120, height: 125)
        case .medium:
            return NSSize(width: 150, height: 160)
        case .large:
            return NSSize(width: 190, height: 200)
        }
    }

    var iconDimension: CGFloat {
        switch self {
        case .small:
            return 64
        case .medium:
            return 96
        case .large:
            return 128
        }
    }

    var audioOverlayDimension: CGFloat {
        switch self {
        case .small:
            return 30
        case .medium:
            return 36
        case .large:
            return 42
        }
    }

    var audioOverlaySymbolPointSize: CGFloat {
        switch self {
        case .small:
            return 13
        case .medium:
            return 16
        case .large:
            return 18
        }
    }
}

struct PakIconView: NSViewRepresentable {
    var nodes: [PakNode]
    var searchPaths: [PakNode.ID: String]
    @Binding var selection: Set<PakNode.ID>
    var zoomLevel: Int
    var viewModel: PakViewModel
    var onOpenFolder: (PakNode) -> Void
    var onGetInfo: (PakNode) -> Void
    var onNewFolder: () -> Void
    var onAddFiles: () -> Void
    var onCut: () -> Void
    var onCopy: () -> Void
    var onPaste: () -> [PakNode]

    func makeCoordinator() -> Coordinator {
        Coordinator(parent: self)
    }

    func makeNSView(context: Context) -> NSScrollView {
        let layout = NSCollectionViewFlowLayout()
        let zoom = IconZoomLevel(rawValue: zoomLevel) ?? .medium
        layout.itemSize = zoom.itemSize
        layout.sectionInset = NSEdgeInsets(top: 8, left: 8, bottom: 8, right: 8)
        layout.minimumInteritemSpacing = 8
        layout.minimumLineSpacing = 12

        let collectionView = PakIconCollectionView()
        collectionView.collectionViewLayout = layout
        collectionView.isSelectable = true
        collectionView.allowsMultipleSelection = true
        collectionView.delegate = context.coordinator
        collectionView.dataSource = context.coordinator
        collectionView.register(PakIconItem.self, forItemWithIdentifier: PakIconItem.reuseIdentifier)
        collectionView.setDraggingSourceOperationMask(.copy, forLocal: false)
        collectionView.setDraggingSourceOperationMask([.copy, .move], forLocal: true)
        collectionView.registerForDraggedTypes([PakViewModel.archiveDragType])
        collectionView.onHandledKeyDown = { [weak coordinator = context.coordinator] event in
            coordinator?.handleKeyDown(event) ?? false
        }
        collectionView.contextMenuProvider = { [weak coordinator = context.coordinator] indexPath in
            coordinator?.contextMenu(for: indexPath)
        }
        collectionView.renameHandler = { [weak coordinator = context.coordinator] in
            coordinator?.renameFromEditCommand()
        }
        collectionView.getInfoHandler = { [weak coordinator = context.coordinator] in
            coordinator?.getInfoForSelection() ?? false
        }
        collectionView.onRenameClick = { [weak coordinator = context.coordinator] indexPath in
            coordinator?.renameFromSecondClick(at: indexPath)
        }

        let doubleClickRecognizer = NSClickGestureRecognizer(target: context.coordinator, action: #selector(Coordinator.handleDoubleClick(_:)))
        doubleClickRecognizer.numberOfClicksRequired = 2
        // Avoid delaying single-click selection while AppKit waits to see if this becomes a double-click.
        doubleClickRecognizer.delaysPrimaryMouseButtonEvents = false
        collectionView.addGestureRecognizer(doubleClickRecognizer)

        let scrollView = NSScrollView()
        scrollView.hasVerticalScroller = true
        scrollView.documentView = collectionView

        context.coordinator.collectionView = collectionView
        return scrollView
    }

    func updateNSView(_ nsView: NSScrollView, context: Context) {
        context.coordinator.parent = self
        context.coordinator.bindAudioPreviewStateIfNeeded()
        guard let collectionView = context.coordinator.collectionView else { return }

        if let layout = collectionView.collectionViewLayout as? NSCollectionViewFlowLayout {
            let zoom = IconZoomLevel(rawValue: zoomLevel) ?? .medium
            layout.itemSize = zoom.itemSize
        }

        // A toolbar search field also installs an NSTextView as the window's
        // first responder. Check the collection's own name fields so searching
        // can reload and actually remove non-matching icons.
        let isEditing = collectionView.indexPathsForVisibleItems().contains { indexPath in
            guard let item = collectionView.item(at: indexPath) as? PakIconItem else { return false }
            return item.nameField.currentEditor() != nil
        }
        if !isEditing {
            collectionView.reloadData()

            // Apply selection from SwiftUI to NSCollectionView when not editing.
            let ids = selection
            let indexPaths: Set<IndexPath> = Set(
                nodes.enumerated().compactMap { index, node in
                    ids.contains(node.id) ? IndexPath(item: index, section: 0) : nil
                }
            )
            collectionView.selectItems(at: indexPaths, scrollPosition: [])
        }
    }

    final class Coordinator: NSObject, NSCollectionViewDataSource, NSCollectionViewDelegate, NSTextFieldDelegate {
        var parent: PakIconView
        weak var collectionView: NSCollectionView?
        private let typeSelectionResetInterval: TimeInterval = 1.0
        private var typeSelectionBuffer = ""
        private var lastTypeSelectionDate = Date.distantPast
        private var renameWorkItem: DispatchWorkItem?
        private weak var observedViewModel: PakViewModel?
        private var audioPreviewObserver: NSObjectProtocol?

        init(parent: PakIconView) {
            self.parent = parent
            super.init()
            bindAudioPreviewStateIfNeeded()
        }

        deinit {
            if let audioPreviewObserver {
                NotificationCenter.default.removeObserver(audioPreviewObserver)
            }
        }

        func numberOfSections(in collectionView: NSCollectionView) -> Int {
            1
        }

        func collectionView(_ collectionView: NSCollectionView, numberOfItemsInSection section: Int) -> Int {
            parent.nodes.count
        }

        func collectionView(_ collectionView: NSCollectionView, itemForRepresentedObjectAt indexPath: IndexPath) -> NSCollectionViewItem {
            let item = collectionView.makeItem(withIdentifier: PakIconItem.reuseIdentifier, for: indexPath)
            guard let iconItem = item as? PakIconItem else { return item }
            let node = parent.nodes[indexPath.item]
            let preview = previewImage(for: node)
            iconItem.configure(
                with: node,
                zoomLevel: parent.zoomLevel,
                previewImage: preview,
                fallbackImage: parent.viewModel.systemIcon(for: node),
                canPreviewAudio: parent.viewModel.canPreviewAudio(node),
                audioPreviewState: parent.viewModel.audioPreviewState(for: node)
            )
            iconItem.onAudioPreviewToggle = { [weak self] in
                self?.parent.viewModel.toggleAudioPreview(for: node)
            }
            iconItem.view.toolTip = parent.searchPaths[node.id]
            iconItem.nameField.tag = indexPath.item
            return iconItem
        }

        func collectionView(
            _ collectionView: NSCollectionView, pasteboardWriterForItemAt indexPath: IndexPath
        ) -> NSPasteboardWriting? {
            guard parent.nodes.indices.contains(indexPath.item) else { return nil }
            return parent.viewModel.archiveDragWriter(for: parent.nodes[indexPath.item])
        }

        func collectionView(
            _ collectionView: NSCollectionView, draggingSession session: NSDraggingSession,
            willBeginAt screenPoint: NSPoint, forItemsAt indexPaths: Set<IndexPath>
        ) {
            cancelPendingRename()
            parent.viewModel.beginArchiveDrag(ids: Set(indexPaths.compactMap { indexPath in
                parent.nodes.indices.contains(indexPath.item) ? parent.nodes[indexPath.item].id : nil
            }))
        }

        func collectionView(
            _ collectionView: NSCollectionView, draggingSession session: NSDraggingSession,
            endedAt screenPoint: NSPoint, dragOperation operation: NSDragOperation
        ) {
            parent.viewModel.endArchiveDrag()
        }

        func collectionView(
            _ collectionView: NSCollectionView, validateDrop info: NSDraggingInfo,
            proposedIndexPath: AutoreleasingUnsafeMutablePointer<NSIndexPath>,
            dropOperation: UnsafeMutablePointer<NSCollectionView.DropOperation>
        ) -> NSDragOperation {
            let location = collectionView.convert(info.draggingLocation, from: nil)
            guard let indexPath = collectionView.indexPathForItem(at: location),
                  parent.nodes.indices.contains(indexPath.item),
                  parent.viewModel.canDropArchiveItems(into: parent.nodes[indexPath.item]) else { return [] }
            proposedIndexPath.pointee = indexPath as NSIndexPath
            dropOperation.pointee = .on
            return .move
        }

        func collectionView(
            _ collectionView: NSCollectionView, acceptDrop info: NSDraggingInfo,
            indexPath: IndexPath, dropOperation: NSCollectionView.DropOperation
        ) -> Bool {
            guard dropOperation == .on, parent.nodes.indices.contains(indexPath.item) else { return false }
            return parent.viewModel.dropArchiveItems(into: parent.nodes[indexPath.item])
        }

        func collectionView(_ collectionView: NSCollectionView, didSelectItemsAt indexPaths: Set<IndexPath>) {
            cancelPendingRename()
            updateSelection(from: collectionView)
        }

        func collectionView(_ collectionView: NSCollectionView, didDeselectItemsAt indexPaths: Set<IndexPath>) {
            cancelPendingRename()
            updateSelection(from: collectionView)
        }

        private func updateSelection(from collectionView: NSCollectionView) {
            var ids = Set<PakNode.ID>()
            for indexPath in collectionView.selectionIndexPaths {
                let item = indexPath.item
                if item >= 0 && item < parent.nodes.count {
                    ids.insert(parent.nodes[item].id)
                }
            }
            parent.selection = ids
        }

        private func previewImage(for node: PakNode) -> NSImage? {
            parent.viewModel.previewImage(for: node)
        }

        func bindAudioPreviewStateIfNeeded() {
            guard observedViewModel !== parent.viewModel else { return }

            if let audioPreviewObserver {
                NotificationCenter.default.removeObserver(audioPreviewObserver)
            }

            observedViewModel = parent.viewModel
            audioPreviewObserver = NotificationCenter.default.addObserver(
                forName: .pakAudioPreviewStateDidChange,
                object: parent.viewModel,
                queue: .main
            ) { [weak self] _ in
                self?.updateVisibleAudioPreviewStates()
            }
        }

        private func updateVisibleAudioPreviewStates() {
            guard let collectionView else { return }

            for indexPath in collectionView.indexPathsForVisibleItems() {
                guard indexPath.item >= 0,
                      indexPath.item < parent.nodes.count,
                      let item = collectionView.item(at: indexPath) as? PakIconItem else { continue }

                let node = parent.nodes[indexPath.item]
                item.updateAudioPreview(
                    canPreviewAudio: parent.viewModel.canPreviewAudio(node),
                    state: parent.viewModel.audioPreviewState(for: node)
                )
            }
        }

        func renameFromSecondClick(at indexPath: IndexPath) {
            guard parent.viewModel.isEditable else { return }
            cancelPendingRename()
            guard let collectionView = collectionView else { return }

            guard indexPath.item >= 0, indexPath.item < parent.nodes.count else { return }

            let selection = collectionView.selectionIndexPaths
            guard selection.count == 1, selection.contains(indexPath) else { return }

            let workItem = DispatchWorkItem { [weak self] in
                guard let self,
                      let collectionView = self.collectionView else { return }

                let currentSelection = collectionView.selectionIndexPaths
                guard currentSelection.count == 1, currentSelection.contains(indexPath) else { return }

                if let item = collectionView.item(at: indexPath) as? PakIconItem {
                    item.beginRenaming(delegate: self)
                }
                self.renameWorkItem = nil
            }

            renameWorkItem = workItem
            DispatchQueue.main.asyncAfter(deadline: .now() + NSEvent.doubleClickInterval, execute: workItem)
        }

        func renameFromEditCommand() {
            guard parent.viewModel.isEditable else { return }
            cancelPendingRename()
            guard let collectionView = collectionView else { return }

            let selection = collectionView.selectionIndexPaths
            guard selection.count == 1, let indexPath = selection.first else { return }
            guard indexPath.item >= 0, indexPath.item < parent.nodes.count else { return }

            let menuItem = NSMenuItem()
            menuItem.representedObject = indexPath
            renameItem(menuItem)
        }

        func getInfoForSelection() -> Bool {
            guard let collectionView else { return false }

            let node: PakNode?
            if collectionView.selectionIndexPaths.count == 1,
               let indexPath = collectionView.selectionIndexPaths.first,
               indexPath.item >= 0,
               indexPath.item < parent.nodes.count {
                node = parent.nodes[indexPath.item]
            } else if collectionView.selectionIndexPaths.isEmpty {
                node = parent.viewModel.currentFolder
            } else {
                node = nil
            }

            guard let node else { return false }
            parent.onGetInfo(node)
            return true
        }

        func handleKeyDown(_ event: NSEvent) -> Bool {
            guard let collectionView = collectionView else { return false }
            let modifiers = event.modifierFlags.intersection([.command, .option, .control, .shift])
            guard modifiers.isEmpty else { return false }
            guard let characters = event.charactersIgnoringModifiers, !characters.isEmpty else { return false }

            // Finder uses Space for Quick Look.
            if characters == " " {
                quickLookSelection()
                return true
            }

            let scalars = characters.unicodeScalars.filter { scalar in
                // Ignore control characters and space (space is reserved for Quick Look-like actions).
                guard scalar.isASCII, scalar.value >= 0x21 else { return false }
                return !CharacterSet.controlCharacters.contains(scalar)
            }

            guard !scalars.isEmpty else { return false }

            let input = String(String.UnicodeScalarView(scalars))
            updateTypeSelectionBuffer(with: input)

            guard let match = findMatch(for: typeSelectionBuffer, in: collectionView) else {
                // No match, just ignore without beeping.
                return true
            }

            let indexPath = IndexPath(item: match, section: 0)
            let set = Set([indexPath])
            collectionView.deselectAll(nil)
            collectionView.selectItems(at: set, scrollPosition: .centeredVertically)
            collectionView.scrollToItems(at: set, scrollPosition: .centeredVertically)
            updateSelection(from: collectionView)
            return true
        }

        private func quickLookSelection() {
            guard let collectionView else { return }
            let selection = collectionView.selectionIndexPaths.sorted { $0.item < $1.item }
            guard !selection.isEmpty else { return }

            let selectedNodes: [PakNode] = selection.compactMap { indexPath in
                let index = indexPath.item
                guard index >= 0, index < parent.nodes.count else { return nil }
                return parent.nodes[index]
            }
            guard !selectedNodes.isEmpty else { return }
            parent.viewModel.toggleQuickLook(for: selectedNodes)
        }

        private func updateTypeSelectionBuffer(with input: String) {
            let now = Date()
            if now.timeIntervalSince(lastTypeSelectionDate) > typeSelectionResetInterval {
                typeSelectionBuffer = ""
            } else if typeSelectionBuffer.count == 1, typeSelectionBuffer == input.lowercased() {
                // Repeatedly pressing the same key cycles through matches like Finder.
                typeSelectionBuffer = ""
            }

            typeSelectionBuffer += input.lowercased()
            lastTypeSelectionDate = now
        }

        private func findMatch(for prefix: String, in collectionView: NSCollectionView) -> Int? {
            guard !prefix.isEmpty, !parent.nodes.isEmpty else { return nil }
            let lowerPrefix = prefix.lowercased()

            let currentSelection = collectionView.selectionIndexPaths.sorted { $0.item < $1.item }.first?.item ?? -1
            let start = currentSelection + 1

            if let result = search(prefix: lowerPrefix, range: start ..< parent.nodes.count) {
                return result
            }
            if start > 0, let wrapResult = search(prefix: lowerPrefix, range: 0 ..< start) {
                return wrapResult
            }
            return nil
        }

        private func search(prefix: String, range: Range<Int>) -> Int? {
            for index in range {
                if parent.nodes[index].name.lowercased().hasPrefix(prefix) {
                    return index
                }
            }
            return nil
        }

        @objc func handleDoubleClick(_ recognizer: NSClickGestureRecognizer) {
            cancelPendingRename()
            guard recognizer.state == .ended,
                  let collectionView = collectionView else { return }

            let location = recognizer.location(in: collectionView)
            guard let indexPath = collectionView.indexPathForItem(at: location),
                  indexPath.item >= 0,
                  indexPath.item < parent.nodes.count else { return }

            let node = parent.nodes[indexPath.item]
            open(node: node)
        }

        private func cancelPendingRename() {
            renameWorkItem?.cancel()
            renameWorkItem = nil
        }

        func contextMenu(for indexPath: IndexPath) -> NSMenu? {
            guard indexPath.item >= 0, indexPath.item < parent.nodes.count else { return nil }
            let node = parent.nodes[indexPath.item]

            // The menu reads canPaste, so bring the clipboard state up to date first.
            PasteboardWatcher.shared.refresh()
            let menu = NSMenu()
            let openItem = NSMenuItem(title: "Open", action: #selector(openFromMenu(_:)), keyEquivalent: "")
            openItem.target = self
            openItem.representedObject = node
            menu.addItem(openItem)

            let quickPreviewItem = NSMenuItem(
                title: "Quick Preview",
                action: #selector(quickPreview(_:)),
                keyEquivalent: ""
            )
            quickPreviewItem.target = self
            menu.addItem(quickPreviewItem)

            if parent.viewModel.canPreviewSkybox(node) {
                let skyboxItem = NSMenuItem(
                    title: "View Skybox",
                    action: #selector(viewSkybox(_:)),
                    keyEquivalent: ""
                )
                skyboxItem.target = self
                skyboxItem.representedObject = node
                menu.addItem(skyboxItem)
            }

            let infoItem = NSMenuItem(title: "Get Info", action: #selector(getInfo(_:)), keyEquivalent: "")
            infoItem.target = self
            infoItem.representedObject = node
            menu.addItem(infoItem)

            if parent.viewModel.canPlayDemoInBrowser(node) {
                let playItem = NSMenuItem(
                    title: "Play Demo in Browser…",
                    action: #selector(playDemoInBrowser(_:)),
                    keyEquivalent: ""
                )
                playItem.target = self
                playItem.representedObject = node
                menu.addItem(playItem)
            }

            if parent.viewModel.canSaveImageAs(node) {
                let saveAsItem = NSMenuItem(title: "Save As", action: nil, keyEquivalent: "")
                let saveAsMenu = NSMenu(title: "Save As")
                for format in PakImageFormat.allCases {
                    let formatItem = NSMenuItem(
                        title: format.menuTitle,
                        action: #selector(saveImageAs(_:)),
                        keyEquivalent: ""
                    )
                    formatItem.target = self
                    formatItem.representedObject = PakImageSaveRequest(node: node, format: format)
                    saveAsMenu.addItem(formatItem)
                }
                saveAsItem.submenu = saveAsMenu
                menu.addItem(saveAsItem)
            }
            if parent.viewModel.canSaveModelSkinAs(node) {
                let saveAsItem = NSMenuItem(title: "Save Model Skins As", action: nil, keyEquivalent: "")
                let saveAsMenu = NSMenu(title: "Save Model Skins As")
                for format in PakImageFormat.allCases {
                    let formatItem = NSMenuItem(
                        title: format.menuTitle,
                        action: #selector(saveModelSkinsAs(_:)),
                        keyEquivalent: ""
                    )
                    formatItem.target = self
                    formatItem.representedObject = PakModelSkinSaveRequest(node: node, format: format)
                    saveAsMenu.addItem(formatItem)
                }
                saveAsItem.submenu = saveAsMenu
                menu.addItem(saveAsItem)
            }
            if parent.viewModel.canSaveBspTexturesAs(node) {
                let saveAsItem = NSMenuItem(title: "Save BSP Textures As", action: nil, keyEquivalent: "")
                let saveAsMenu = NSMenu(title: "Save BSP Textures As")
                for format in PakImageFormat.allCases {
                    let formatItem = NSMenuItem(
                        title: format.menuTitle,
                        action: #selector(saveBspTexturesAs(_:)),
                        keyEquivalent: ""
                    )
                    formatItem.target = self
                    formatItem.representedObject = PakBspTextureSaveRequest(node: node, format: format)
                    saveAsMenu.addItem(formatItem)
                }
                saveAsItem.submenu = saveAsMenu
                menu.addItem(saveAsItem)
            }
            if parent.viewModel.canSaveWadTexturesAs(node) {
                let saveAsItem = NSMenuItem(title: "Save WAD Textures As", action: nil, keyEquivalent: "")
                let saveAsMenu = NSMenu(title: "Save WAD Textures As")
                for format in PakImageFormat.allCases {
                    let formatItem = NSMenuItem(
                        title: format.menuTitle,
                        action: #selector(saveWadTexturesAs(_:)),
                        keyEquivalent: ""
                    )
                    formatItem.target = self
                    formatItem.representedObject = PakWadTextureSaveRequest(node: node, format: format)
                    saveAsMenu.addItem(formatItem)
                }
                saveAsItem.submenu = saveAsMenu
                menu.addItem(saveAsItem)
            }

            menu.addItem(.separator())

            let cutItem = NSMenuItem(title: "Cut", action: #selector(cutSelection(_:)), keyEquivalent: "")
            cutItem.target = self
            cutItem.isEnabled = parent.viewModel.canCut
            menu.addItem(cutItem)

            let copyItem = NSMenuItem(title: "Copy", action: #selector(copySelection(_:)), keyEquivalent: "")
            copyItem.target = self
            copyItem.isEnabled = parent.viewModel.canCopy
            menu.addItem(copyItem)

            let pasteItem = NSMenuItem(title: "Paste", action: #selector(pasteIntoCurrentFolder(_:)), keyEquivalent: "")
            pasteItem.target = self
            pasteItem.isEnabled = parent.viewModel.canPaste
            menu.addItem(pasteItem)

            menu.addItem(.separator())

            let addFilesItem = NSMenuItem(title: "Add File(s)…", action: #selector(addFiles(_:)), keyEquivalent: "")
            addFilesItem.target = self
            addFilesItem.isEnabled = parent.viewModel.canAddFiles
            menu.addItem(addFilesItem)

            let newFolderItem = NSMenuItem(title: "New Folder", action: #selector(newFolder(_:)), keyEquivalent: "")
            newFolderItem.target = self
            newFolderItem.isEnabled = parent.viewModel.canCreateFolder
            menu.addItem(newFolderItem)

            menu.addItem(.separator())

            let renameItem = NSMenuItem(title: "Rename", action: #selector(renameItem(_:)), keyEquivalent: "")
            renameItem.target = self
            renameItem.representedObject = indexPath
            renameItem.isEnabled = parent.viewModel.isEditable
            menu.addItem(renameItem)

            let deleteItem = NSMenuItem(title: "Delete", action: #selector(deleteSelection(_:)), keyEquivalent: "")
            deleteItem.target = self
            deleteItem.isEnabled = parent.viewModel.canDeleteFile
            menu.addItem(deleteItem)
            return menu
        }

        @objc private func openFromMenu(_ sender: NSMenuItem) {
            guard let node = sender.representedObject as? PakNode else { return }
            open(node: node)
        }

        @objc private func quickPreview(_ sender: NSMenuItem) {
            quickLookSelection()
        }

        @objc private func viewSkybox(_ sender: NSMenuItem) {
            guard let node = sender.representedObject as? PakNode else { return }
            parent.viewModel.showSkyboxPreview(for: node)
        }

        @objc private func getInfo(_ sender: NSMenuItem) {
            guard let node = sender.representedObject as? PakNode else { return }
            parent.onGetInfo(node)
        }

        @objc private func playDemoInBrowser(_ sender: NSMenuItem) {
            guard let node = sender.representedObject as? PakNode else { return }
            parent.viewModel.playDemoInBrowser(node)
        }

        @objc private func saveImageAs(_ sender: NSMenuItem) {
            guard let request = sender.representedObject as? PakImageSaveRequest else { return }
            parent.viewModel.saveImageAs(request.node, format: request.format)
        }

        @objc private func saveModelSkinsAs(_ sender: NSMenuItem) {
            guard let request = sender.representedObject as? PakModelSkinSaveRequest else { return }
            parent.viewModel.saveModelSkinsAs(request.node, format: request.format)
        }

        @objc private func saveBspTexturesAs(_ sender: NSMenuItem) {
            guard let request = sender.representedObject as? PakBspTextureSaveRequest else { return }
            parent.viewModel.saveBspTexturesAs(request.node, format: request.format)
        }

        @objc private func saveWadTexturesAs(_ sender: NSMenuItem) {
            guard let request = sender.representedObject as? PakWadTextureSaveRequest else { return }
            parent.viewModel.saveWadTexturesAs(request.node, format: request.format)
        }

        @objc private func cutSelection(_ sender: NSMenuItem) {
            parent.onCut()
        }

        @objc private func copySelection(_ sender: NSMenuItem) {
            parent.onCopy()
        }

        @objc private func pasteIntoCurrentFolder(_ sender: NSMenuItem) {
            let newNodes = parent.onPaste()
            if !newNodes.isEmpty {
                parent.selection = Set(newNodes.map { $0.id })
                collectionView?.reloadData()
            }
        }

        @objc private func addFiles(_ sender: NSMenuItem) {
            parent.onAddFiles()
        }

        @objc private func newFolder(_ sender: NSMenuItem) {
            parent.onNewFolder()
        }

        @objc private func renameItem(_ sender: NSMenuItem) {
            guard parent.viewModel.isEditable else { return }
            guard let indexPath = sender.representedObject as? IndexPath,
                  let collectionView = collectionView,
                  let item = collectionView.item(at: indexPath) as? PakIconItem else { return }

            collectionView.deselectAll(nil)
            collectionView.selectItems(at: [indexPath], scrollPosition: [])
            updateSelection(from: collectionView)
            
            // Use a work item to be consistent with other rename paths
            let workItem = DispatchWorkItem { [weak self] in
                guard let self else { return }
                item.beginRenaming(delegate: self)
                self.renameWorkItem = nil
            }
            renameWorkItem = workItem
            DispatchQueue.main.async(execute: workItem)
        }

        @objc private func deleteSelection(_ sender: NSMenuItem) {
            parent.viewModel.deleteSelectedFile()
        }

        private func open(node: PakNode) {
            if node.isFolder {
                parent.onOpenFolder(node)
            } else if !parent.viewModel.handleOpen(for: node) {
                /* Assets PakScape has its own destination for stay here; the rest go to
                   whichever application claims them. */
                parent.viewModel.openInDefaultApp(node: node)
            }
        }

        func controlTextDidEndEditing(_ obj: Notification) {
            guard let collectionView = collectionView else { return }

            let textField: NSTextField
            if let tf = obj.object as? NSTextField {
                textField = tf
            } else if let tv = obj.object as? NSTextView,
                      let tf = tv.delegate as? NSTextField {
                textField = tf
            } else {
                return
            }

            let index = textField.tag
            guard index >= 0, index < parent.nodes.count else { return }

            let node = parent.nodes[index]
            let indexPath = IndexPath(item: index, section: 0)
            defer {
                if let item = collectionView.item(at: indexPath) as? PakIconItem {
                    item.endRenaming()
                }
            }

            if let movement = obj.userInfo?[NSText.movementUserInfoKey] as? Int,
               movement == NSCancelTextMovement {
                textField.stringValue = node.name
                return
            }

            let newName = textField.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !newName.isEmpty else {
                textField.stringValue = node.name
                return
            }

            guard newName != node.name else { return }

            if !parent.viewModel.rename(node: node, to: newName) {
                textField.stringValue = node.name
            }
        }
    }
}

private final class AudioPreviewButton: NSButton {
    private let trackLayer = CAShapeLayer()
    private let progressLayer = CAShapeLayer()

    var progress: Double = 0 {
        didSet {
            updateProgressRing()
        }
    }

    var showsProgressRing: Bool = false {
        didSet {
            updateProgressRing()
        }
    }

    override init(frame frameRect: NSRect) {
        super.init(frame: frameRect)
        commonInit()
    }

    required init?(coder: NSCoder) {
        super.init(coder: coder)
        commonInit()
    }

    private func commonInit() {
        wantsLayer = true
        isBordered = false
        imagePosition = .imageOnly
        focusRingType = .none
        bezelStyle = .regularSquare
        setButtonType(.momentaryChange)
        contentTintColor = .white
        layer?.backgroundColor = NSColor.black.withAlphaComponent(0.48).cgColor
        layer?.masksToBounds = true

        trackLayer.fillColor = NSColor.clear.cgColor
        trackLayer.strokeColor = NSColor.white.withAlphaComponent(0.18).cgColor
        trackLayer.lineWidth = 2.5

        progressLayer.fillColor = NSColor.clear.cgColor
        progressLayer.strokeColor = NSColor.controlAccentColor.cgColor
        progressLayer.lineWidth = 2.5
        progressLayer.lineCap = .round

        layer?.addSublayer(trackLayer)
        layer?.addSublayer(progressLayer)
        updateProgressRing()
    }

    override func layout() {
        super.layout()

        layer?.cornerRadius = bounds.width / 2

        let ringRect = bounds.insetBy(dx: 2, dy: 2)
        let ringPath = CGPath(ellipseIn: ringRect, transform: nil)

        trackLayer.frame = bounds
        trackLayer.path = ringPath

        progressLayer.frame = bounds
        progressLayer.path = ringPath

        updateProgressRing()
    }

    func setSymbol(_ systemName: String, pointSize: CGFloat) {
        guard let baseImage = NSImage(systemSymbolName: systemName, accessibilityDescription: nil) else {
            image = nil
            return
        }

        let config = NSImage.SymbolConfiguration(pointSize: pointSize, weight: .semibold)
        image = baseImage.withSymbolConfiguration(config)
    }

    private func updateProgressRing() {
        let clampedProgress = CGFloat(min(max(progress, 0), 1))
        trackLayer.isHidden = !showsProgressRing
        progressLayer.isHidden = !showsProgressRing
        progressLayer.strokeEnd = clampedProgress
    }
}

final class PakIconItem: NSCollectionViewItem {
    static let reuseIdentifier = NSUserInterfaceItemIdentifier("PakIconItem")

    private let iconContainerView = NSView()
    private let iconView = NSImageView()
    private let audioPreviewButton = AudioPreviewButton()
    let nameField = NSTextField(string: "")
    private var iconWidthConstraint: NSLayoutConstraint!
    private var iconHeightConstraint: NSLayoutConstraint!
    private var audioPreviewButtonWidthConstraint: NSLayoutConstraint!
    private var audioPreviewButtonHeightConstraint: NSLayoutConstraint!
    private var isHovered = false
    private var canPreviewAudio = false
    private var audioPreviewState = PakViewModel.AudioPreviewVisualState.inactive
    private var currentZoomLevel: IconZoomLevel = .medium
    var onAudioPreviewToggle: (() -> Void)?

    override func loadView() {
        view = NSView()
        view.wantsLayer = true

        iconContainerView.translatesAutoresizingMaskIntoConstraints = false
        iconContainerView.wantsLayer = true

        iconView.translatesAutoresizingMaskIntoConstraints = false
        iconView.imageScaling = .scaleProportionallyUpOrDown
        iconView.wantsLayer = true

        audioPreviewButton.translatesAutoresizingMaskIntoConstraints = false
        audioPreviewButton.target = self
        audioPreviewButton.action = #selector(handleAudioPreviewButton)
        audioPreviewButton.isHidden = true

        nameField.translatesAutoresizingMaskIntoConstraints = false
        nameField.isBordered = false
        nameField.isBezeled = false
        nameField.drawsBackground = false
        nameField.isEditable = false
        nameField.isSelectable = false
        nameField.alignment = .center
        nameField.lineBreakMode = .byCharWrapping
        nameField.maximumNumberOfLines = 2
        nameField.cell?.wraps = true
        nameField.cell?.isScrollable = false
        nameField.font = NSFont.systemFont(ofSize: NSFont.smallSystemFontSize)
        nameField.wantsLayer = true

        view.addSubview(iconContainerView)
        iconContainerView.addSubview(iconView)
        iconContainerView.addSubview(audioPreviewButton)
        view.addSubview(nameField)

        iconWidthConstraint = iconContainerView.widthAnchor.constraint(equalToConstant: 96)
        iconHeightConstraint = iconContainerView.heightAnchor.constraint(equalToConstant: 96)
        audioPreviewButtonWidthConstraint = audioPreviewButton.widthAnchor.constraint(equalToConstant: 36)
        audioPreviewButtonHeightConstraint = audioPreviewButton.heightAnchor.constraint(equalToConstant: 36)

        NSLayoutConstraint.activate([
            iconContainerView.topAnchor.constraint(equalTo: view.topAnchor, constant: 4),
            iconContainerView.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            iconWidthConstraint,
            iconHeightConstraint,

            // Inset iconView within the container to create padding for the selection background
            iconView.topAnchor.constraint(equalTo: iconContainerView.topAnchor, constant: 6),
            iconView.leadingAnchor.constraint(equalTo: iconContainerView.leadingAnchor, constant: 6),
            iconView.trailingAnchor.constraint(equalTo: iconContainerView.trailingAnchor, constant: -6),
            iconView.bottomAnchor.constraint(equalTo: iconContainerView.bottomAnchor, constant: -6),

            audioPreviewButton.centerXAnchor.constraint(equalTo: iconContainerView.centerXAnchor),
            audioPreviewButton.centerYAnchor.constraint(equalTo: iconContainerView.centerYAnchor),
            audioPreviewButtonWidthConstraint,
            audioPreviewButtonHeightConstraint,

            nameField.topAnchor.constraint(equalTo: iconContainerView.bottomAnchor, constant: 4),
            nameField.centerXAnchor.constraint(equalTo: view.centerXAnchor),
            nameField.widthAnchor.constraint(lessThanOrEqualTo: view.widthAnchor, constant: -8),
            nameField.bottomAnchor.constraint(lessThanOrEqualTo: view.bottomAnchor, constant: -4)
        ])

        let trackingArea = NSTrackingArea(
            rect: .zero,
            options: [.mouseEnteredAndExited, .activeInKeyWindow, .inVisibleRect],
            owner: self,
            userInfo: nil
        )
        view.addTrackingArea(trackingArea)
    }

    override func prepareForReuse() {
        super.prepareForReuse()
        onAudioPreviewToggle = nil
        isHovered = false
        updateAudioPreview(canPreviewAudio: false, state: .inactive)
        endRenaming()
    }

    override func mouseEntered(with event: NSEvent) {
        super.mouseEntered(with: event)
        isHovered = true
        updateAudioOverlay()
    }

    override func mouseExited(with event: NSEvent) {
        super.mouseExited(with: event)
        isHovered = false
        updateAudioOverlay()
    }

    func configure(
        with node: PakNode,
        zoomLevel: Int,
        previewImage: NSImage?,
        fallbackImage: NSImage,
        canPreviewAudio: Bool,
        audioPreviewState: PakViewModel.AudioPreviewVisualState
    ) {
        let level = IconZoomLevel(rawValue: zoomLevel) ?? .medium
        currentZoomLevel = level

        iconWidthConstraint.constant = level.iconDimension
        iconHeightConstraint.constant = level.iconDimension
        audioPreviewButtonWidthConstraint.constant = level.audioOverlayDimension
        audioPreviewButtonHeightConstraint.constant = level.audioOverlayDimension

        if let previewImage {
            iconView.image = previewImage
        } else {
            iconView.image = fallbackImage
        }
        nameField.stringValue = node.name
        nameField.toolTip = node.name
        updateAudioPreview(canPreviewAudio: canPreviewAudio, state: audioPreviewState)

        updateSelectionState()
    }

    func updateAudioPreview(canPreviewAudio: Bool, state: PakViewModel.AudioPreviewVisualState) {
        self.canPreviewAudio = canPreviewAudio
        audioPreviewState = state
        updateAudioOverlay()
    }

    func beginRenaming(delegate: NSTextFieldDelegate) {
        nameField.isEditable = true
        nameField.isSelectable = true
        nameField.delegate = delegate
        view.window?.makeFirstResponder(nameField)
        nameField.selectText(nil)

        DispatchQueue.main.async { [weak self] in
            guard let self else { return }
            guard let editor = self.nameField.currentEditor() as? NSTextView else { return }
            editor.selectedRange = self.filenameBaseRange(for: self.nameField.stringValue)
        }
    }

    private func filenameBaseRange(for name: String) -> NSRange {
        let ns = name as NSString
        let length = ns.length
        guard length > 0 else { return NSRange(location: 0, length: 0) }

        let lastDot = ns.range(of: ".", options: .backwards)
        if lastDot.location != NSNotFound, lastDot.location > 0, lastDot.location < length - 1 {
            return NSRange(location: 0, length: lastDot.location)
        }
        return NSRange(location: 0, length: length)
    }

    func endRenaming() {
        nameField.isEditable = false
        nameField.isSelectable = false
        nameField.delegate = nil
    }

    override var isSelected: Bool {
        didSet {
            updateSelectionState()
        }
    }

    // The collection view marks the folder under an archive drag as the drop target.
    override var highlightState: NSCollectionViewItem.HighlightState {
        didSet {
            updateSelectionState()
        }
    }

    @objc private func handleAudioPreviewButton() {
        onAudioPreviewToggle?()
    }

    private func updateSelectionState() {
        if isSelected {
            // Icon background (applied to container)
            iconContainerView.layer?.backgroundColor = NSColor.selectedContentBackgroundColor.cgColor
            iconContainerView.layer?.cornerRadius = 8

            // Text background
            nameField.drawsBackground = true
            nameField.backgroundColor = NSColor.selectedContentBackgroundColor
            nameField.textColor = NSColor.selectedControlTextColor
            nameField.layer?.cornerRadius = 6
            nameField.layer?.masksToBounds = true

            // Clear main view background
            view.layer?.backgroundColor = NSColor.clear.cgColor
        } else if highlightState == .asDropTarget {
            iconContainerView.layer?.backgroundColor =
                NSColor.controlAccentColor.withAlphaComponent(0.25).cgColor
            iconContainerView.layer?.cornerRadius = 8

            nameField.drawsBackground = false
            nameField.backgroundColor = .clear
            nameField.textColor = NSColor.labelColor
            nameField.layer?.cornerRadius = 0

            view.layer?.backgroundColor = NSColor.clear.cgColor
        } else {
            iconContainerView.layer?.backgroundColor = NSColor.clear.cgColor

            nameField.drawsBackground = false
            nameField.backgroundColor = .clear
            nameField.textColor = NSColor.labelColor
            nameField.layer?.cornerRadius = 0

            view.layer?.backgroundColor = NSColor.clear.cgColor
        }
    }

    private func updateAudioOverlay() {
        let shouldShowOverlay = canPreviewAudio && (isHovered || audioPreviewState.isCurrent)
        audioPreviewButton.isHidden = !shouldShowOverlay

        guard shouldShowOverlay else { return }

        audioPreviewButton.showsProgressRing = audioPreviewState.isPlaying
        audioPreviewButton.progress = audioPreviewState.progress
        audioPreviewButton.setSymbol(
            audioPreviewState.isPlaying ? "pause.fill" : "play.fill",
            pointSize: currentZoomLevel.audioOverlaySymbolPointSize
        )
        audioPreviewButton.toolTip = audioPreviewState.isPlaying ? "Stop Audio Preview" : "Play Audio Preview"
    }
}
