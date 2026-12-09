import AppKit
import Combine

/*
 * AppKit posts no notification when the general pasteboard changes, so a paste
 * command whose enabled state is read while a SwiftUI body runs keeps that state
 * until something else in the window publishes a change. Copying a file in Finder
 * touches nothing inside this app, which left Edit > Paste — and with it
 * Command-V, whose key equivalent the menu item owns — disabled for a clipboard
 * that did hold files.
 *
 * Watching the change count fixes that: the count moves on every pasteboard
 * write, so checking it whenever the app is activated, a window becomes key, a
 * menu is built, or a short poll fires while the app is frontmost catches every
 * write. Only a change in whether the clipboard holds files is published, since
 * that is all the paste commands depend on: copying text elsewhere must not
 * re-render, and so reload, every open archive window. Each command evaluation
 * then reads the stored flag instead of the pasteboard itself.
 */
final class PasteboardWatcher: NSObject, ObservableObject {
    static let shared = PasteboardWatcher()

    /// True when the general pasteboard holds at least one file URL.
    @Published private(set) var containsFileURLs = PasteboardWatcher.holdsFileURLs(NSPasteboard.general)

    /// The pasteboard change count `containsFileURLs` was last computed for.
    private var changeCount = NSPasteboard.general.changeCount

    private static let pollInterval: TimeInterval = 1
    private var pollTimer: Timer?

    private override init() {
        super.init()

        let center = NotificationCenter.default
        center.addObserver(
            self,
            selector: #selector(applicationDidBecomeActive),
            name: NSApplication.didBecomeActiveNotification,
            object: nil
        )
        center.addObserver(
            self,
            selector: #selector(applicationDidResignActive),
            name: NSApplication.didResignActiveNotification,
            object: nil
        )
        center.addObserver(
            self,
            selector: #selector(windowDidBecomeKey),
            name: NSWindow.didBecomeKeyNotification,
            object: nil
        )

        if NSApp?.isActive == true {
            startPolling()
        }
    }

    /// Re-reads the pasteboard if it has been written to since the last look, and
    /// publishes when that changes whether it holds files. Call it after this app
    /// writes the pasteboard itself, and before building a menu from `canPaste`.
    func refresh() {
        let pasteboard = NSPasteboard.general
        let latest = pasteboard.changeCount
        guard latest != changeCount else { return }
        changeCount = latest
        let holdsFiles = Self.holdsFileURLs(pasteboard)
        if holdsFiles != containsFileURLs {
            containsFileURLs = holdsFiles
        }
    }

    /* The declared types come from the pasteboard server without touching any
     * item's data, so they are checked first. Only when a file URL is declared is
     * one resolved, which keeps the poll from pulling a large Universal Clipboard
     * or promised item across on the main thread just to learn it is not a file. */
    private static func holdsFileURLs(_ pasteboard: NSPasteboard) -> Bool {
        guard pasteboard.types?.contains(.fileURL) == true else { return false }
        return pasteboard.canReadObject(
            forClasses: [NSURL.self],
            options: [.urlReadingFileURLsOnly: true]
        )
    }

    @objc private func applicationDidBecomeActive() {
        refresh()
        startPolling()
    }

    @objc private func applicationDidResignActive() {
        stopPolling()
    }

    @objc private func windowDidBecomeKey() {
        refresh()
    }

    /* Only while the app is frontmost: the clipboard cannot change under the user
     * without some other app being in front, and returning here refreshes anyway. */
    private func startPolling() {
        guard pollTimer == nil else { return }
        let timer = Timer(
            timeInterval: Self.pollInterval,
            target: self,
            selector: #selector(pollTimerFired),
            userInfo: nil,
            repeats: true
        )
        timer.tolerance = Self.pollInterval / 2
        RunLoop.main.add(timer, forMode: .common)
        pollTimer = timer
    }

    private func stopPolling() {
        pollTimer?.invalidate()
        pollTimer = nil
    }

    @objc private func pollTimerFired() {
        refresh()
    }
}
