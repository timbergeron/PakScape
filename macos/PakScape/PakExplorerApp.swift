import SwiftUI
import AppKit

extension UserDefaults {
    /// UserDefaults only emits KVO for a property whose name is the defaults key,
    /// so this has to stay spelled exactly like `PakScapePreferencesKey.appearance`.
    @objc dynamic var appearance: String? {
        string(forKey: PakScapePreferencesKey.appearance)
    }
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    private static let closeAlwaysConfirmsChangesKey = "NSCloseAlwaysConfirmsChanges"
    private let maximumVisibleDockRecents = 5
    private var editingMonitor: Any?
    private var appearanceObservation: NSKeyValueObservation?

    /*
     * Left alone, macOS writes an edited document to disk when its window closes
     * and says nothing, unless "Ask to keep changes when closing documents" is on.
     * Saving an archive rewrites the whole file, so PakScape always asks first.
     * AppKit reads this key before it decides. A registered default would lose to
     * the false that System Settings stores once that option has been turned on
     * and off again, so the key goes in the argument domain, which is searched
     * first and is never written to disk.
     */
    func applicationWillFinishLaunching(_ notification: Notification) {
        let defaults = UserDefaults.standard
        let domain = UserDefaults.argumentDomain
        var arguments = defaults.volatileDomain(forName: domain)
        arguments[Self.closeAlwaysConfirmsChangesKey] = true
        defaults.removeVolatileDomain(forName: domain)
        defaults.setVolatileDomain(arguments, forName: domain)
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        // Watched here rather than from the Settings picker so the choice reaches
        // every window whether or not Settings is open — including the windows
        // opened long after the preference was last touched.
        appearanceObservation = UserDefaults.standard.observe(
            \.appearance,
            options: [.initial, .new]
        ) { _, _ in
            PakScapeAppearance.applyStoredSetting()
        }
        // Disabled SwiftUI menu commands can still consume key equivalents.
        // Let the actual field editor handle them before menu validation.
        editingMonitor = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { event in
            let modifiers = event.modifierFlags.intersection([.command, .control, .option, .shift])
            guard modifiers == .command, let key = event.charactersIgnoringModifiers,
                  PakTextEditing.perform(key.lowercased(), in: event.window?.firstResponder) else {
                return event
            }
            return nil
        }
        Task.detached(priority: .utility) {
            await PakTemporaryExports.clean {
                guard NSPasteboard.general.types?.contains(.fileURL) == true else { return [] }
                return PakViewModel.droppedFileURLs(from: .general)
            }
        }
        FinderServiceManager.shared.applyInitialSettings()
        removeBlankFileMenuItem()
    }

    func applicationWillTerminate(_ notification: Notification) {
        if let editingMonitor { NSEvent.removeMonitor(editingMonitor) }
        PakQuickLook.shared.hide()
        LoopbackAssetServer.shared.stop()
    }

    func applicationDockMenu(_ sender: NSApplication) -> NSMenu? {
        let recentURLs = NSDocumentController.shared.recentDocumentURLs
        guard !recentURLs.isEmpty else { return nil }
        let menu = NSMenu()
        menu.autoenablesItems = false

        let heading = NSMenuItem(title: "Recent", action: nil, keyEquivalent: "")
        heading.isEnabled = false
        menu.addItem(heading)

        for url in recentURLs.prefix(maximumVisibleDockRecents) {
            menu.addItem(recentMenuItem(for: url))
        }

        let remainingURLs = recentURLs.dropFirst(maximumVisibleDockRecents)
        if !remainingURLs.isEmpty {
            let moreMenu = NSMenu(title: "More")
            moreMenu.autoenablesItems = false
            for url in remainingURLs {
                moreMenu.addItem(recentMenuItem(for: url))
            }

            let moreItem = NSMenuItem(title: "More", action: nil, keyEquivalent: "")
            moreItem.submenu = moreMenu
            moreItem.isEnabled = true
            menu.addItem(moreItem)
        }

        return menu
    }

    private func recentMenuItem(for url: URL) -> NSMenuItem {
        let displayName = FileManager.default.displayName(atPath: url.path)
        let title = displayName.isEmpty ? url.lastPathComponent : displayName
        let item = NSMenuItem(
            title: title,
            action: #selector(openRecentDocument(_:)),
            keyEquivalent: ""
        )
        item.target = self
        item.representedObject = url
        item.toolTip = url.path
        item.isEnabled = true
        return item
    }

    @objc private func openRecentDocument(_ sender: NSMenuItem) {
        guard let url = sender.representedObject as? URL else { return }
        NSDocumentController.shared.openDocument(withContentsOf: url, display: true) { _, _, error in
            if let error {
                NSApp.presentError(error)
            }
        }
    }

    private func removeBlankFileMenuItem() {
        DispatchQueue.main.async {
            guard let fileMenu = NSApp.mainMenu?.item(withTitle: "File")?.submenu else { return }
            let blankItems = fileMenu.items.filter { item in
                guard !item.isSeparatorItem else { return false }
                let title = item.title.trimmingCharacters(in: .whitespacesAndNewlines)
                return title.isEmpty || title == "NSMenuItem"
            }
            for item in blankItems {
                fileMenu.removeItem(item)
            }
        }
    }
}

@main
struct PakScapeApp: App {
    @NSApplicationDelegateAdaptor(AppDelegate.self) private var appDelegate

    init() {
        NSWindow.allowsAutomaticWindowTabbing = false
    }
    
    var body: some Scene {
        DocumentGroup(newDocument: { PakDocument() }) { file in
            ContentView(
                document: file.document,
                fileURL: file.fileURL,
                isEditable: file.isEditable
            )
                .id(ObjectIdentifier(file.document))
        }
        .commands {
            PakAboutCommands()
            PakOpenCommands()
            PakNewCommands()
            PakEditCommands()
            PakGoCommands()
            PakViewCommands()
        }

        Settings {
            PreferencesView()
        }
        .windowResizability(.contentSize)
    }
}

struct PakEditCommands: Commands {
    @FocusedValue(\.pakCommands) private var pakCommands

    var body: some Commands {
        CommandGroup(replacing: .pasteboard) {
            Button("Cut") {
                pakCommands?.cut()
            }
            .keyboardShortcut("x")
            .disabled(!(pakCommands?.canCut ?? false))

            Button("Copy") {
                pakCommands?.copy()
            }
            .keyboardShortcut("c")
            .disabled(!(pakCommands?.canCopy ?? false))

            Button("Paste") {
                _ = pakCommands?.paste()
            }
            .keyboardShortcut("v")
            .disabled(!(pakCommands?.canPaste ?? false))

            Button("Select All") {
                pakCommands?.selectAll()
            }
            .keyboardShortcut("a")
            .disabled(!(pakCommands?.canSelectAll ?? false))

            Button("Rename…") {
                pakCommands?.rename()
            }
            .disabled(!(pakCommands?.canRename ?? false))

            Divider()

            Button(role: .destructive) {
                pakCommands?.deleteFile()
            } label: {
                Text("Delete")
            }
            .keyboardShortcut(.delete, modifiers: [.command])
            .disabled(!(pakCommands?.canDeleteFile ?? false))
        }
    }
}

struct PakOpenCommands: Commands {
    @FocusedValue(\.pakCommands) private var pakCommands

    var body: some Commands {
        CommandGroup(after: .newItem) {
            Button {
                NSApp.sendAction(#selector(NSDocumentController.openDocument(_:)), to: nil, from: nil)
            } label: {
                Label("Open…", systemImage: "folder")
            }
            .keyboardShortcut("o")

            Divider()

            Button("Get Info") {
                let handledByNativeView = NSApp.sendAction(
                    NSSelectorFromString("showPakItemInfo:"),
                    to: nil,
                    from: nil
                )
                if !handledByNativeView {
                    pakCommands?.getInfo()
                }
            }
            .keyboardShortcut("i", modifiers: [.command])
            .disabled(!(pakCommands?.canGetInfo ?? false))
        }

        CommandGroup(after: .saveItem) {
            Divider()

            Button {
                pakCommands?.openPakFolder()
            } label: {
                Label("Open PAK Folder", systemImage: "folder")
            }
            .disabled(!(pakCommands?.canOpenPakFolder ?? false))
        }
    }
}

struct PakNewCommands: Commands {
    @FocusedValue(\.pakCommands) private var pakCommands

    var body: some Commands {
        CommandGroup(replacing: .newItem) {
            Button {
                NSApp.sendAction(#selector(NSDocumentController.newDocument(_:)), to: nil, from: nil)
            } label: {
                Label("New Pak", systemImage: "doc")
            }
            .keyboardShortcut("n")

            Button {
                pakCommands?.newFolder()
            } label: {
                Label("New Folder", systemImage: "folder.badge.plus")
            }
            .disabled(!(pakCommands?.canNewFolder ?? false))

            Button {
                pakCommands?.addFiles()
            } label: {
                Label("Add File(s)…", systemImage: "doc.badge.plus")
            }
            .disabled(!(pakCommands?.canAddFiles ?? false))
        }
    }
}

struct PakAboutCommands: Commands {
    private let aboutPresenter = AboutWindowPresenter.shared

    var body: some Commands {
        CommandGroup(replacing: .appInfo) {
            Button("About PakScape") {
                aboutPresenter.show()
            }
        }
    }
}

struct PakGoCommands: Commands {
    @FocusedValue(\.pakCommands) private var pakCommands

    var body: some Commands {
        CommandMenu("Go") {
            Button("Enclosing Folder") {
                pakCommands?.enclosingFolder()
            }
            .keyboardShortcut(.upArrow, modifiers: [.command])
            .disabled(!(pakCommands?.canEnclosingFolder ?? false))

            Button("Open Selection") {
                pakCommands?.openSelection()
            }
            .keyboardShortcut(.downArrow, modifiers: [.command])
            .disabled(!(pakCommands?.canOpenSelection ?? false))
        }
    }
}

struct PakViewCommands: Commands {
    @FocusedValue(\.pakCommands) private var pakCommands

    var body: some Commands {
        CommandGroup(after: .sidebar) {
            Button(pakCommands?.isSidebarCollapsed == true ? "Show Sidebar" : "Hide Sidebar") {
                pakCommands?.toggleSidebar()
            }
            .keyboardShortcut("s", modifiers: [.command, .option])
            .disabled(pakCommands == nil)

            Divider()

            Button("Quick Look") {
                pakCommands?.quickLook()
            }
            .disabled(!(pakCommands?.canQuickLook ?? false))

            Divider()

            Button("Bigger Icons") {
                pakCommands?.zoomInIcons()
            }
            .keyboardShortcut("+", modifiers: [.command])
            .disabled(!(pakCommands?.canZoomInIcons ?? false))

            Button("Smaller Icons") {
                pakCommands?.zoomOutIcons()
            }
            .keyboardShortcut("-", modifiers: [.command])
            .disabled(!(pakCommands?.canZoomOutIcons ?? false))
        }
    }
}

private final class AboutWindowPresenter {
    static let shared = AboutWindowPresenter()
    private var window: NSWindow?

    func show() {
        let targetScreen = (NSApp.keyWindow ?? NSApp.mainWindow)?.screen ?? NSScreen.main

        if window == nil {
            window = makeWindow()
        }

        guard let window else { return }
        centerWindow(window, on: targetScreen)
        window.makeKeyAndOrderFront(nil)
        NSApp.activate(ignoringOtherApps: true)

        DispatchQueue.main.async { [weak self, weak window] in
            guard let self, let window else { return }
            self.centerWindow(window, on: targetScreen)
        }
    }

    private func makeWindow() -> NSWindow {
        let hostingController = NSHostingController(rootView: AboutView())
        let window = NSPanel(
            contentRect: NSRect(x: 0, y: 0, width: 440, height: 360),
            styleMask: [.titled, .closable, .fullSizeContentView],
            backing: .buffered,
            defer: false
        )

        window.title = "About PakScape"
        window.titleVisibility = .hidden
        window.titlebarAppearsTransparent = true
        window.standardWindowButton(.miniaturizeButton)?.isHidden = true
        window.standardWindowButton(.zoomButton)?.isHidden = true
        window.isReleasedWhenClosed = false
        window.contentViewController = hostingController

        return window
    }

    private func centerWindow(_ window: NSWindow, on screen: NSScreen?) {
        guard let screen else {
            window.center()
            return
        }

        let frame = window.frame
        let visibleFrame = screen.visibleFrame
        let origin = NSPoint(
            x: visibleFrame.midX - frame.size.width / 2,
            y: visibleFrame.midY - frame.size.height / 2
        )

        window.setFrame(NSRect(origin: origin, size: frame.size), display: true)
    }
}

private struct AboutView: View {
    private let projectURL = URL(string: "https://github.com/timbergeron/PakScape")
    private let displayString = "github.com/timbergeron/PakScape"
    private let privacyURL = URL(string: "https://github.com/timbergeron/PakScape/blob/main/docs/PRIVACY.md")
    private var versionText: String? {
        let bundle = Bundle.main
        guard let version = bundle.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String else {
            return nil
        }
        return "Version \(version)"
    }

    var body: some View {
        VStack(spacing: 12) {
            if let icon = NSApp.applicationIconImage {
                Image(nsImage: icon)
                    .resizable()
                    .frame(width: 120, height: 120)
                    .cornerRadius(18)
                    .shadow(radius: 2)
            }

            if let privacyURL {
                Link("Privacy Policy", destination: privacyURL)
            }

            Text("PakScape")
                .font(.title2.weight(.semibold))

            Text("Simple Quake `.pak`, `.pk3` & `.kpf` explorer inspired by PakScape and originally developed by Peter Engström.")
                .multilineTextAlignment(.center)
                .fixedSize(horizontal: false, vertical: true)
                .foregroundStyle(.secondary)
                .font(.body)
                .frame(maxWidth: 360)

            if let versionText {
                Text(versionText)
                    .font(.callout)
                    .foregroundStyle(.secondary)
            }

            if let projectURL {
                LinkButtonRepresentable(title: displayString, url: projectURL)
                    .fixedSize()
            }
        }
        .padding(.vertical, 24)
        .padding(.horizontal, 28)
        .frame(minWidth: 380, idealWidth: 420)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .center)
        .ignoresSafeArea(.container, edges: .top)
    }
}

private struct LinkButtonRepresentable: NSViewRepresentable {
    let title: String
    let url: URL

    func makeNSView(context: Context) -> NSButton {
        LinkButton(title: title, url: url)
    }

    func updateNSView(_ nsView: NSButton, context: Context) {}
}

private final class LinkButton: NSButton {
    private let url: URL

    init(title: String, url: URL) {
        self.url = url
        super.init(frame: .zero)
        isBordered = false
        bezelStyle = .inline
        font = NSFont.systemFont(ofSize: NSFont.systemFontSize)
        focusRingType = .none

        let color = NSColor(red: 54/255, green: 197/255, blue: 73/255, alpha: 1)
        contentTintColor = color
        let attributed = NSAttributedString(
            string: title,
            attributes: [
                .foregroundColor: color,
                .underlineStyle: NSUnderlineStyle.single.rawValue
            ]
        )
        attributedTitle = attributed
        target = self
        action = #selector(openLink)
        setButtonType(.momentaryChange)
        alignment = .center
    }

    @available(*, unavailable)
    required init?(coder: NSCoder) {
        fatalError("init(coder:) has not been implemented")
    }

    @objc private func openLink() {
        NSWorkspace.shared.open(url)
    }

    override func resetCursorRects() {
        discardCursorRects()
        addCursorRect(bounds, cursor: .pointingHand)
    }
}
