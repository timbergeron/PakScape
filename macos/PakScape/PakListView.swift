import SwiftUI
import AppKit
import Foundation

private let pakListNameColumnIdentifier = NSUserInterfaceItemIdentifier("name")

// Custom table view so we can intercept key events and implement our own
// Finder-style type-to-select behavior without triggering system beeps.
private final class PakListTableView: NSTableView {
    var onHandledKeyDown: ((NSEvent) -> Bool)?
    var contextMenuProvider: ((Int) -> NSMenu?)?
    var renameHandler: (() -> Void)?
    var getInfoHandler: (() -> Bool)?

    var lastMouseDownRow: Int = -1
    var lastMouseDownWasOnAlreadySelectedRow: Bool = false
    var lastMouseDownWasOnNameText: Bool = false

    override func mouseDown(with event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        let row = self.row(at: point)
        let column = self.column(at: point)

        lastMouseDownRow = row
        lastMouseDownWasOnAlreadySelectedRow = row >= 0 && selectedRowIndexes.contains(row)
        lastMouseDownWasOnNameText = false

        if row >= 0,
           column >= 0,
           column < tableColumns.count,
           tableColumns[column].identifier == pakListNameColumnIdentifier,
           let cell = view(atColumn: column, row: row, makeIfNecessary: false) as? NSTableCellView,
           let textField = cell.textField {
            let pointInCell = cell.convert(point, from: self)
            let pointInTextField = textField.convert(pointInCell, from: cell)
            lastMouseDownWasOnNameText = isPointInRenderedText(pointInTextField, textField: textField)
        }

        super.mouseDown(with: event)
    }

    private func isPointInRenderedText(_ point: NSPoint, textField: NSTextField) -> Bool {
        guard textField.bounds.contains(point) else { return false }

        let drawingRect: NSRect
        if let cell = textField.cell {
            drawingRect = cell.drawingRect(forBounds: textField.bounds)
        } else {
            drawingRect = textField.bounds
        }

        let font = textField.font ?? NSFont.systemFont(ofSize: NSFont.systemFontSize)
        let attributes: [NSAttributedString.Key: Any] = [.font: font]
        let measuredWidth = (textField.stringValue as NSString).size(withAttributes: attributes).width
        let displayedWidth = max(1, min(measuredWidth, drawingRect.width))

        let renderedTextRect = NSRect(
            x: drawingRect.minX,
            y: drawingRect.minY,
            width: displayedWidth,
            height: drawingRect.height
        )
        return renderedTextRect.contains(point)
    }

    override func keyDown(with event: NSEvent) {
        if let handler = onHandledKeyDown, handler(event) {
            // Event was handled (or intentionally consumed) by our coordinator.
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

    override func menu(for event: NSEvent) -> NSMenu? {
        let point = convert(event.locationInWindow, from: nil)
        let row = self.row(at: point)
        guard row >= 0, row < numberOfRows else {
            return super.menu(for: event)
        }

        if !selectedRowIndexes.contains(row) {
            selectRowIndexes(IndexSet(integer: row), byExtendingSelection: false)
        }

        if let menu = contextMenuProvider?(row) {
            return menu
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

struct PakListView: NSViewRepresentable {
    var nodes: [PakNode]
    var searchPaths: [PakNode.ID: String]
    @Binding var selection: Set<PakNode.ID>
    @Binding var sortOrder: [KeyPathComparator<PakNode>]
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
        let tableView = PakListTableView()
        tableView.usesAlternatingRowBackgroundColors = true
        tableView.allowsMultipleSelection = true
        tableView.rowSizeStyle = .medium
        tableView.delegate = context.coordinator
        tableView.dataSource = context.coordinator
        tableView.action = #selector(Coordinator.tableViewSingleClicked(_:))
        tableView.doubleAction = #selector(Coordinator.tableViewDoubleClicked(_:))
        tableView.target = context.coordinator
        tableView.setDraggingSourceOperationMask(.copy, forLocal: false)
        tableView.setDraggingSourceOperationMask([.copy, .move], forLocal: true)
        tableView.registerForDraggedTypes([PakViewModel.archiveDragType, .fileURL])

        let nameColumn = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("name"))
        nameColumn.title = "Name"
        nameColumn.minWidth = 200
        nameColumn.isEditable = true
        nameColumn.sortDescriptorPrototype = NSSortDescriptor(
            key: "name",
            ascending: true,
            selector: #selector(NSString.localizedStandardCompare(_:))
        )
        let sizeColumn = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("size"))
        sizeColumn.title = "Size"
        sizeColumn.minWidth = 80
        sizeColumn.sortDescriptorPrototype = NSSortDescriptor(key: "size", ascending: true)
        let typeColumn = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("type"))
        typeColumn.title = "Type"
        typeColumn.minWidth = 120
        typeColumn.sortDescriptorPrototype = NSSortDescriptor(
            key: "type",
            ascending: true,
            selector: #selector(NSString.localizedStandardCompare(_:))
        )
        let detailsColumn = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("details"))
        detailsColumn.title = "Details"
        detailsColumn.minWidth = 220
        detailsColumn.width = 280
        let pathColumn = NSTableColumn(identifier: NSUserInterfaceItemIdentifier("path"))
        pathColumn.title = "Path"
        pathColumn.minWidth = 220
        pathColumn.isHidden = searchPaths.isEmpty

        tableView.addTableColumn(nameColumn)
        tableView.addTableColumn(pathColumn)
        tableView.addTableColumn(sizeColumn)
        tableView.addTableColumn(typeColumn)
        tableView.addTableColumn(detailsColumn)
        tableView.sortDescriptors = sortDescriptors(from: sortOrder)
        tableView.headerView = NSTableHeaderView()
        tableView.onHandledKeyDown = { [weak coordinator = context.coordinator] event in
            coordinator?.handleKeyDown(event) ?? false
        }
        tableView.contextMenuProvider = { [weak coordinator = context.coordinator] row in
            coordinator?.contextMenu(forRow: row)
        }
        tableView.renameHandler = { [weak coordinator = context.coordinator] in
            coordinator?.renameFromEditCommand()
        }
        tableView.getInfoHandler = { [weak coordinator = context.coordinator] in
            coordinator?.getInfoForSelection() ?? false
        }

        let scrollView = NSScrollView()
        scrollView.hasVerticalScroller = true
        scrollView.hasHorizontalScroller = true
        scrollView.documentView = tableView

        context.coordinator.tableView = tableView
        return scrollView
    }

    private func sortDescriptors(from order: [KeyPathComparator<PakNode>]) -> [NSSortDescriptor] {
        guard let primary = order.first else { return [] }
        let ascending = primary.order == .forward
        switch primary.keyPath {
        case \PakNode.fileSize:
            return [NSSortDescriptor(key: "size", ascending: ascending)]
        case \PakNode.fileType:
            return [NSSortDescriptor(key: "type", ascending: ascending, selector: #selector(NSString.localizedStandardCompare(_:)))]
        default:
            return [NSSortDescriptor(key: "name", ascending: ascending, selector: #selector(NSString.localizedStandardCompare(_:)))]
        }
    }

    func updateNSView(_ nsView: NSScrollView, context: Context) {
        context.coordinator.parent = self
        guard let tableView = context.coordinator.tableView else { return }
        tableView.tableColumn(withIdentifier: NSUserInterfaceItemIdentifier("path"))?.isHidden = searchPaths.isEmpty
        // Only suppress reloads for an inline table rename. The window's first
        // responder is also an NSTextView while the toolbar search field is
        // active, and treating that as a rename leaves stale, unfiltered rows
        // on screen while the user types.
        let isEditing = tableView.currentEditor() != nil || tableView.editedRow != -1
        if isEditing || context.coordinator.isRenamePending {
            return
        }

        tableView.reloadData()

        // Apply selection from SwiftUI to NSTableView when not editing to avoid dropping focus.
        let ids = selection
        let indexes = IndexSet(nodes.enumerated().compactMap { index, node in
            ids.contains(node.id) ? index : nil
        })
        if tableView.selectedRowIndexes != indexes {
            context.coordinator.cancelPendingRename()
        }
        tableView.selectRowIndexes(indexes, byExtendingSelection: false)
    }

    final class Coordinator: NSObject, NSTableViewDataSource, NSTableViewDelegate, NSTextFieldDelegate {
        var parent: PakListView
        weak var tableView: NSTableView?
        private var renameWorkItem: DispatchWorkItem?
        var isRenamePending: Bool { renameWorkItem != nil }
        private let nameColumnIdentifier = pakListNameColumnIdentifier
        private let typeSelectionResetInterval: TimeInterval = 1.0
        private var typeSelectionBuffer = ""
        private var lastTypeSelectionDate = Date.distantPast

        init(parent: PakListView) {
            self.parent = parent
        }

        func numberOfRows(in tableView: NSTableView) -> Int {
            parent.nodes.count
        }

        func tableView(_ tableView: NSTableView, viewFor tableColumn: NSTableColumn?, row: Int) -> NSView? {
            guard row >= 0 && row < parent.nodes.count else { return nil }
            let node = parent.nodes[row]
            let identifier = tableColumn?.identifier.rawValue ?? ""

            let cellIdentifier = NSUserInterfaceItemIdentifier("\(identifier)Cell")
            let cell: NSTableCellView
            if let existing = tableView.makeView(withIdentifier: cellIdentifier, owner: self) as? NSTableCellView {
                cell = existing
            } else {
                cell = NSTableCellView()
                cell.identifier = cellIdentifier
                let textField: NSTextField
                if identifier == "name" {
                    textField = NSTextField(string: "")
                    textField.isBordered = false
                    textField.isBezeled = false
                    textField.drawsBackground = false
                    textField.isEditable = true
                    textField.isSelectable = true
                    textField.lineBreakMode = .byTruncatingMiddle
                    textField.delegate = self
                } else {
                    textField = NSTextField(labelWithString: "")
                }
                textField.translatesAutoresizingMaskIntoConstraints = false
                cell.textField = textField
                cell.addSubview(textField)

                if identifier == "name" {
                    let imageView = NSImageView()
                    imageView.translatesAutoresizingMaskIntoConstraints = false
                    cell.imageView = imageView
                    cell.addSubview(imageView)
                    NSLayoutConstraint.activate([
                        imageView.leadingAnchor.constraint(equalTo: cell.leadingAnchor, constant: 4),
                        imageView.centerYAnchor.constraint(equalTo: cell.centerYAnchor),
                        imageView.widthAnchor.constraint(equalToConstant: 16),
                        imageView.heightAnchor.constraint(equalToConstant: 16),

                        textField.leadingAnchor.constraint(equalTo: imageView.trailingAnchor, constant: 4),
                        textField.trailingAnchor.constraint(equalTo: cell.trailingAnchor, constant: -4),
                        textField.centerYAnchor.constraint(equalTo: cell.centerYAnchor)
                    ])
                } else {
                    NSLayoutConstraint.activate([
                        textField.leadingAnchor.constraint(equalTo: cell.leadingAnchor, constant: 4),
                        textField.trailingAnchor.constraint(equalTo: cell.trailingAnchor, constant: -4),
                        textField.centerYAnchor.constraint(equalTo: cell.centerYAnchor)
                    ])
                }
            }

            if identifier == "name" {
                cell.textField?.stringValue = node.name
                cell.imageView?.image = iconImage(for: node)
                cell.objectValue = node.id
            } else if identifier == "size" {
                cell.textField?.stringValue = node.formattedFileSize
            } else if identifier == "type" {
                cell.textField?.stringValue = node.fileType
            } else if identifier == "details" {
                let details = parent.viewModel.detailsText(for: node)
                cell.textField?.stringValue = details
                cell.textField?.lineBreakMode = .byTruncatingTail
                cell.textField?.toolTip = details.isEmpty ? nil : details
            } else if identifier == "path" {
                cell.textField?.stringValue = parent.searchPaths[node.id] ?? ""
                cell.textField?.lineBreakMode = .byTruncatingMiddle
            }

            return cell
        }

        private func iconImage(for node: PakNode) -> NSImage? {
            if let preview = parent.viewModel.previewImage(for: node) {
                return preview
            }
            return parent.viewModel.systemIcon(for: node)
        }

        private func commitRename(row: Int, newNameRaw: String, textField: NSTextField) {
            guard row >= 0, row < parent.nodes.count else { return }
            let node = parent.nodes[row]
            let newName = newNameRaw.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !newName.isEmpty else {
                textField.stringValue = node.name
                return
            }
            guard newName != node.name else { return }

            if !parent.viewModel.rename(node: node, to: newName) {
                textField.stringValue = node.name
            }
        }

        func controlTextDidBeginEditing(_ obj: Notification) {
            let applySelection = { [weak self] in
                guard let self else { return }
                let editor = (self.tableView?.currentEditor() as? NSTextView)
                    ?? (obj.object as? NSTextView)
                    ?? ((obj.object as? NSTextField)?.currentEditor() as? NSTextView)
                guard let editor else { return }
                let range = self.filenameBaseRange(for: editor.string)
                editor.selectedRange = range
            }

            // Apply after AppKit's initial selection, and re-apply once to win any late selection changes.
            DispatchQueue.main.async(execute: applySelection)
            DispatchQueue.main.asyncAfter(deadline: .now() + 0.01, execute: applySelection)
        }

        func controlTextDidEndEditing(_ obj: Notification) {
            guard let tableView = tableView else { return }

            if let movement = obj.userInfo?[NSText.movementUserInfoKey] as? Int,
               movement == NSCancelTextMovement {
                if let textField = obj.object as? NSTextField {
                    let row = tableView.row(for: textField)
                    if row >= 0, row < parent.nodes.count {
                        textField.stringValue = parent.nodes[row].name
                    }
                } else if let textView = obj.object as? NSTextView,
                          let textField = textView.delegate as? NSTextField {
                    let row = tableView.row(for: textField)
                    if row >= 0, row < parent.nodes.count {
                        textField.stringValue = parent.nodes[row].name
                    }
                }
                return
            }

            if let textField = obj.object as? NSTextField {
                let row = tableView.row(for: textField)
                commitRename(row: row, newNameRaw: textField.stringValue, textField: textField)
            } else if let textView = obj.object as? NSTextView,
                      let textField = textView.delegate as? NSTextField {
                let row = tableView.row(for: textField)
                commitRename(row: row, newNameRaw: textView.string, textField: textField)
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

        private func beginRenaming(row: Int) {
            guard parent.viewModel.isEditable else { return }
            guard let tableView else { return }
            let nameColumn = tableView.column(withIdentifier: nameColumnIdentifier)
            guard nameColumn != -1 else { return }

            // Avoid AppKit "select all"; we'll set Finder-style selection in controlTextDidBeginEditing.
            tableView.editColumn(nameColumn, row: row, with: nil, select: false)
        }

        func tableViewSelectionDidChange(_ notification: Notification) {
            // If we are currently editing, do NOT cancel or change selection logic
            // that might disrupt the editor.
            guard let tableView = tableView else { return }
            if tableView.editedRow != -1 || tableView.currentEditor() != nil {
                return
            }
            
            cancelPendingRename()
            
            let indexes = tableView.selectedRowIndexes
            var ids = Set<PakNode.ID>()
            for index in indexes {
                if index >= 0 && index < parent.nodes.count {
                    ids.insert(parent.nodes[index].id)
                }
            }
            parent.selection = ids
        }

        func tableView(_ tableView: NSTableView, shouldEdit tableColumn: NSTableColumn?, row: Int) -> Bool {
            parent.viewModel.isEditable && tableColumn?.identifier == nameColumnIdentifier
        }

        func tableView(_ tableView: NSTableView, pasteboardWriterForRow row: Int) -> NSPasteboardWriting? {
            guard parent.nodes.indices.contains(row) else { return nil }
            return parent.viewModel.archiveDragWriter(for: parent.nodes[row])
        }

        func tableView(
            _ tableView: NSTableView, draggingSession session: NSDraggingSession,
            willBeginAt screenPoint: NSPoint, forRowIndexes rowIndexes: IndexSet
        ) {
            cancelPendingRename()
            parent.viewModel.beginArchiveDrag(ids: Set(rowIndexes.compactMap { row in
                parent.nodes.indices.contains(row) ? parent.nodes[row].id : nil
            }))
        }

        func tableView(
            _ tableView: NSTableView, draggingSession session: NSDraggingSession,
            endedAt screenPoint: NSPoint, operation: NSDragOperation
        ) {
            parent.viewModel.endArchiveDrag()
        }

        func tableView(
            _ tableView: NSTableView, validateDrop info: NSDraggingInfo,
            proposedRow: Int, proposedDropOperation: NSTableView.DropOperation
        ) -> NSDragOperation {
            let row = tableView.row(at: tableView.convert(info.draggingLocation, from: nil))
            let folder = parent.nodes.indices.contains(row) && parent.nodes[row].isFolder
                ? parent.nodes[row] : nil
            let viewModel = parent.viewModel

            if viewModel.isDraggingArchiveItems {
                guard let folder, viewModel.canDropArchiveItems(into: folder) else { return [] }
                tableView.setDropRow(row, dropOperation: .on)
                return .move
            }

            // Files from Finder land in the folder under the pointer, or in the
            // current folder when dropped anywhere else (row -1 outlines the table).
            guard !PakViewModel.droppedFileURLs(from: info.draggingPasteboard).isEmpty,
                  let destination = folder ?? viewModel.currentFolder,
                  viewModel.canImportDroppedFiles(into: destination) else { return [] }
            tableView.setDropRow(folder == nil ? -1 : row, dropOperation: .on)
            return .copy
        }

        func tableView(
            _ tableView: NSTableView, acceptDrop info: NSDraggingInfo,
            row: Int, dropOperation: NSTableView.DropOperation
        ) -> Bool {
            guard dropOperation == .on else { return false }
            let viewModel = parent.viewModel
            let folder = parent.nodes.indices.contains(row) ? parent.nodes[row] : nil

            if viewModel.isDraggingArchiveItems {
                guard let folder else { return false }
                return viewModel.dropArchiveItems(into: folder)
            }

            let urls = PakViewModel.droppedFileURLs(from: info.draggingPasteboard)
            guard !urls.isEmpty,
                  let destination = folder ?? viewModel.currentFolder,
                  viewModel.canImportDroppedFiles(into: destination) else { return false }
            // Import after the drag session ends: duplicate-name prompts are modal.
            DispatchQueue.main.async {
                viewModel.importFiles(urls: urls, to: destination)
            }
            return true
        }

        func tableView(_ tableView: NSTableView, sortDescriptorsDidChange oldDescriptors: [NSSortDescriptor]) {
            guard let descriptor = tableView.sortDescriptors.first,
                  let key = descriptor.key else { return }

            let ascending = descriptor.ascending
            switch key {
            case "name":
                parent.sortOrder = [KeyPathComparator(\PakNode.name, order: ascending ? .forward : .reverse)]
            case "size":
                parent.sortOrder = [KeyPathComparator(\PakNode.fileSize, order: ascending ? .forward : .reverse)]
            case "type":
                parent.sortOrder = [KeyPathComparator(\PakNode.fileType, order: ascending ? .forward : .reverse)]
            default:
                break
            }
        }

        func renameFromEditCommand() {
            guard parent.viewModel.isEditable else { return }
            cancelPendingRename()
            guard let tableView = tableView else { return }

            let row = tableView.selectedRow
            guard row >= 0, row < parent.nodes.count else { return }

            let workItem = DispatchWorkItem { [weak self] in
                self?.beginRenaming(row: row)
                self?.renameWorkItem = nil
            }
            renameWorkItem = workItem
            DispatchQueue.main.async(execute: workItem)
        }

        func getInfoForSelection() -> Bool {
            guard let tableView else { return false }

            let node: PakNode?
            if tableView.selectedRowIndexes.count == 1,
               let row = tableView.selectedRowIndexes.first,
               row >= 0,
               row < parent.nodes.count {
                node = parent.nodes[row]
            } else if tableView.selectedRowIndexes.isEmpty {
                node = parent.viewModel.currentFolder
            } else {
                node = nil
            }

            guard let node else { return false }
            parent.onGetInfo(node)
            return true
        }

        // MARK: - Type-to-select handling

        func handleKeyDown(_ event: NSEvent) -> Bool {
            guard let tableView = tableView else { return false }

            // Ignore modified keys so shortcuts keep working.
            let modifiers = event.modifierFlags.intersection([.command, .option, .control, .shift])
            guard modifiers.isEmpty else { return false }

            guard let characters = event.charactersIgnoringModifiers, !characters.isEmpty else {
                return false
            }

            // Finder uses Space for Quick Look.
            if characters == " " {
                cancelPendingRename()
                quickLookSelection()
                return true
            }

            // Filter to printable ASCII characters; ignore control keys like arrows, etc.
            let scalars = characters.unicodeScalars.filter { scalar in
                guard scalar.isASCII else { return false }
                if CharacterSet.controlCharacters.contains(scalar) { return false }
                return scalar.value >= 0x20
            }
            guard !scalars.isEmpty else { return false }

            cancelPendingRename()

            let input = String(String.UnicodeScalarView(scalars)).lowercased()
            updateTypeSelectionBuffer(with: input)

            guard let match = findMatch(for: typeSelectionBuffer, in: tableView) else {
                // No match  consume the event so we don't get the system beep.
                return true
            }

            tableView.selectRowIndexes(IndexSet(integer: match), byExtendingSelection: false)
            tableView.scrollRowToVisible(match)
            return true
        }

        private func quickLookSelection() {
            guard let tableView else { return }
            let rows = tableView.selectedRowIndexes
            guard !rows.isEmpty else { return }

            let selectedNodes: [PakNode] = rows.compactMap { row in
                guard row >= 0, row < parent.nodes.count else { return nil }
                return parent.nodes[row]
            }
            guard !selectedNodes.isEmpty else { return }
            parent.viewModel.toggleQuickLook(for: selectedNodes)
        }

        private func updateTypeSelectionBuffer(with input: String) {
            let now = Date()
            if now.timeIntervalSince(lastTypeSelectionDate) > typeSelectionResetInterval {
                // Too much time has passed  start a new sequence.
                typeSelectionBuffer = ""
            } else if typeSelectionBuffer.count == 1, typeSelectionBuffer == input {
                // Repeatedly pressing the same key within the interval should
                // cycle through items starting with that letter, not build a
                // longer prefix like "aa".
                typeSelectionBuffer = ""
            }

            typeSelectionBuffer += input
            lastTypeSelectionDate = now
        }

        private func findMatch(for prefix: String, in tableView: NSTableView) -> Int? {
            guard !prefix.isEmpty, !parent.nodes.isEmpty else { return nil }
            let lowerPrefix = prefix.lowercased()

            let start = max(tableView.selectedRow + 1, 0)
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

        @objc func tableViewSingleClicked(_ sender: NSTableView) {
            cancelPendingRename()

            let event = NSApp.currentEvent
            let modifiers = event?.modifierFlags ?? []
            if modifiers.contains(.command) ||
                modifiers.contains(.shift) ||
                modifiers.contains(.option) ||
                modifiers.contains(.control) {
                return
            }
            guard (event?.clickCount ?? 1) == 1 else { return }
            guard let pakTableView = sender as? PakListTableView else { return }

            let row = sender.clickedRow
            let column = sender.clickedColumn
            let nameColumnIndex = sender.column(withIdentifier: nameColumnIdentifier)
            guard row >= 0,
                  row < parent.nodes.count,
                  nameColumnIndex != -1,
                  column == nameColumnIndex else { return }

            // Finder-like behavior: only begin renaming if the row was already selected
            // before the click, and the click was directly on the rendered filename text.
            guard pakTableView.lastMouseDownRow == row,
                  pakTableView.lastMouseDownWasOnAlreadySelectedRow,
                  pakTableView.lastMouseDownWasOnNameText else { return }
            
            let workItem = DispatchWorkItem { [weak self] in
                guard let self = self else { return }
                defer { self.renameWorkItem = nil }
                guard let tableView = self.tableView,
                      row >= 0,
                      row < self.parent.nodes.count else { return }

                // Verify it's still the only selected item.
                let selected = tableView.selectedRowIndexes
                guard selected.contains(row), selected.count == 1 else { return }

                let nameColumn = tableView.column(withIdentifier: self.nameColumnIdentifier)
                guard nameColumn != -1 else { return }

                self.beginRenaming(row: row)
            }
            renameWorkItem = workItem
            DispatchQueue.main.asyncAfter(deadline: .now() + NSEvent.doubleClickInterval, execute: workItem)
        }

        @objc func tableViewDoubleClicked(_ sender: Any?) {
            cancelPendingRename()
            guard let tableView = tableView else { return }
            let row = tableView.clickedRow
            guard row >= 0 && row < parent.nodes.count else { return }
            let node = parent.nodes[row]
            open(node: node)
        }

        func cancelPendingRename() {
            renameWorkItem?.cancel()
            renameWorkItem = nil
        }

        func contextMenu(forRow row: Int) -> NSMenu? {
            guard row >= 0, row < parent.nodes.count else { return nil }
            let node = parent.nodes[row]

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

            let renameItem = NSMenuItem(title: "Rename", action: #selector(renameFromMenu(_:)), keyEquivalent: "")
            renameItem.target = self
            renameItem.representedObject = row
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
                tableView?.reloadData()
            }
        }

        @objc private func addFiles(_ sender: NSMenuItem) {
            parent.onAddFiles()
        }

        @objc private func newFolder(_ sender: NSMenuItem) {
            parent.onNewFolder()
        }

        @objc private func deleteSelection(_ sender: NSMenuItem) {
            parent.viewModel.deleteSelectedFile()
        }

        @objc private func renameFromMenu(_ sender: NSMenuItem) {
            guard parent.viewModel.isEditable else { return }
            cancelPendingRename()
            guard let tableView = tableView else { return }
            
            let row: Int
            if let representedRow = sender.representedObject as? Int {
                row = representedRow
            } else {
                row = tableView.selectedRow
            }
            
            guard row >= 0, row < parent.nodes.count else { return }

            // Ensure selection is correct if we came from context menu
            if tableView.selectedRow != row {
                tableView.selectRowIndexes(IndexSet(integer: row), byExtendingSelection: false)
            }
            
            // Set pending flag so updateNSView doesn't kill the edit
            let workItem = DispatchWorkItem { [weak self] in
                self?.beginRenaming(row: row)
                self?.renameWorkItem = nil
            }
            renameWorkItem = workItem
            DispatchQueue.main.async(execute: workItem)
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
    }
}
