#if KOKOMI_HOST_TESTING
import AppKit
import Darwin
import WebKit

/// Local file protocol for tests of the real signed host. See docs/macos.md.
@MainActor
final class HostTestDriver {
    private let directory: URL
    let downloadsFolder: URL
    private let statusMenu: NSMenu
    private var timer: Timer?
    private let pid = ProcessInfo.processInfo.processIdentifier
    private var busy = false
    private var browserURLs: [String] = []
    private let home: URL

    func interceptBrowser(_ url: URL) {
        browserURLs.append(url.absoluteString)
    }

    init?(arguments: [String], home: URL, data: URL, statusMenu: NSMenu) {
        let home = home.resolvingSymlinksInPath()
        let data = data.resolvingSymlinksInPath()
        let explicitData = arguments.filter { $0.lowercased().hasPrefix("--data-dir=") }
        let explicitPort = arguments.filter { $0.lowercased().hasPrefix("--port=") }
        guard arguments.contains("--host-test"), arguments.contains("--dev"),
              explicitPort == ["--port=0"], explicitData.count == 1,
              home.deletingLastPathComponent().path == URL(fileURLWithPath: "/tmp").resolvingSymlinksInPath().path,
              home.lastPathComponent.hasPrefix("kokomi-app-"),
              data.deletingLastPathComponent().path == home.path,
              let attributes = try? FileManager.default.attributesOfItem(atPath: home.path),
              (attributes[.ownerAccountID] as? NSNumber)?.uint32Value == getuid(),
              (attributes[.posixPermissions] as? NSNumber)?.intValue == 0o700 else { return nil }

        self.home = home
        downloadsFolder = home.appendingPathComponent("Downloads", isDirectory: true)
        self.statusMenu = statusMenu
        directory = data.appendingPathComponent("host-test")
        do {
            let files = FileManager.default
            try files.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
            let attributes = try files.attributesOfItem(atPath: directory.path)
            guard attributes[.type] as? FileAttributeType == .typeDirectory,
                  (attributes[.ownerAccountID] as? NSNumber)?.uint32Value == getuid(),
                  (attributes[.posixPermissions] as? NSNumber)?.intValue == 0o700 else { return nil }
        } catch { return nil }

        let timer = Timer(timeInterval: 0.05, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.poll() }
        }
        self.timer = timer
        RunLoop.main.add(timer, forMode: .common)
    }

    deinit { timer?.invalidate() }

    var observeMouse: ((NSEvent) -> Void)?
    weak var gridDrag: GridFileDrag?
    private var draggedFiles: [String] = []
    private var activeDrop: FixtureFileDrop?
    private var pairAskCount = 0

    func recordPairAskActivation() {
        pairAskCount += 1
    }

    func recordDrag(_ pasteboard: NSPasteboard) {
        let urls = pasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true])
        draggedFiles = (urls as? [URL] ?? []).map(\.path)
    }

    weak var window: NSWindow?
    weak var webView: WKWebView?

    private func poll() {
        let inbox = directory.appendingPathComponent("request.json")
        guard !busy, let input = try? Data(contentsOf: inbox),
              let request = (try? JSONSerialization.jsonObject(with: input)) as? [String: Any],
              let id = request["id"] as? String, let op = request["op"] as? String else { return }
        try? FileManager.default.removeItem(at: inbox)
        guard (request["pid"] as? Int32) == pid else { return }
        busy = true
        switch op {
        case "state":
            let frame = window?.frame ?? .zero
            reply(id, [
                "pid": pid,
                "regular": NSApp.activationPolicy() == .regular,
                "active": NSApp.isActive,
                "visible": window?.isVisible ?? false,
                "hasWindow": window != nil,
                "hasWebView": webView != nil,
                "pairAskCount": pairAskCount,
                "resizable": window?.styleMask.contains(.resizable) ?? false,
                "frame": [frame.origin.x, frame.origin.y, frame.width, frame.height],
                "url": webView?.url?.absoluteString ?? "",
                "statusMenu": statusMenu.items.filter { !$0.isSeparatorItem }.map(\.title),
                "mainMenu": NSApp.mainMenu?.items.compactMap { item in
                    item.submenu.map { menu in
                        ["title": menu.title, "shortcuts": menu.items.compactMap { item -> [String: String]? in
                            guard !item.keyEquivalent.isEmpty, let action = item.action,
                                  item.keyEquivalentModifierMask == .command else { return nil }
                            return ["key": item.keyEquivalent, "action": NSStringFromSelector(action)]
                        }]
                    }
                } ?? []
            ])
        case "draggedFiles":
            reply(id, draggedFiles)
        case "dragDelay":
            gridDrag?.testFetchDelayMs = max(0, (request["ms"] as? Int) ?? 0)
            reply(id, true)
        case "dragGrace":
            gridDrag?.testGraceInterval = max(0.05, (request["seconds"] as? Double) ?? 120)
            reply(id, true)
        case "dragStatus":
            reply(id, [
                "preparing": gridDrag?.isPreparingDrag ?? false,
                "seq": gridDrag?.currentClientSeq as Any? ?? NSNull(),
                "cacheCount": gridDrag?.dragCacheEntryCount ?? 0
            ])
        case "dragGesture":
            guard let window, let view = webView, let point = request["point"] as? [Double], point.count == 2,
                  window.contentView === view else {
                reply(id, error: "Fixture drag requires an idle pointer and local WebKit window"); return
            }
            draggedFiles = []
            let start = view.convert(NSPoint(x: point[0], y: view.isFlipped ? point[1] : view.bounds.height - point[1]), to: nil)
            for (type, delta) in [(NSEvent.EventType.leftMouseDown, 0.0), (.leftMouseDragged, 12.0)] {
                let location = NSPoint(x: start.x + delta, y: start.y)
                guard let event = NSEvent.mouseEvent(with: type, location: location, modifierFlags: [],
                                                     timestamp: ProcessInfo.processInfo.systemUptime,
                                                     windowNumber: window.windowNumber, context: nil,
                                                     eventNumber: 0, clickCount: 1, pressure: 1) else {
                    reply(id, error: "Could not create an app-local mouse event"); return
                }
                observeMouse?(event)
            }
            reply(id, true)
        case "dropFiles":
            guard let view = webView, let window, let names = request["names"] as? [String],
                  !names.isEmpty, names.allSatisfy({ URL(fileURLWithPath: $0).lastPathComponent == $0 }) else {
                reply(id, error: "Invalid fixture drop"); return
            }
            let urls = names.map { home.appendingPathComponent($0).resolvingSymlinksInPath() }
            guard urls.allSatisfy({ $0.deletingLastPathComponent().path == home.path &&
                                     (try? $0.resourceValues(forKeys: [.isRegularFileKey]).isRegularFile) == true }),
                  let drop = FixtureFileDrop(urls: urls, view: view, window: window) else {
                reply(id, error: "Fixture files must be regular files in isolated HOME"); return
            }
            activeDrop = drop
            let receiver: NSDraggingDestination = view
            _ = receiver.draggingEntered?(drop)
            _ = receiver.draggingUpdated?(drop)
            let accepted = receiver.performDragOperation?(drop) ?? false
            receiver.concludeDragOperation?(drop)
            reply(id, accepted)
        case "browser":
            reply(id, browserURLs)
        case "javascript":
            guard let view = webView, let body = request["body"] as? String else {
                reply(id, error: "No WebKit window"); return
            }
            view.callAsyncJavaScript(body, arguments: [:], in: nil, in: .page) { [weak self] result in
                switch result {
                case .success(let value): self?.reply(id, value)
                case .failure(let error): self?.reply(id, error: error.localizedDescription)
                }
            }
        case "frame":
            guard let window, let frame = request["frame"] as? [Double], frame.count == 4 else {
                reply(id, error: "No window or invalid frame"); return
            }
            window.setFrame(NSRect(x: frame[0], y: frame[1], width: frame[2], height: frame[3]), display: true)
            reply(id)
        case "close":
            window?.performClose(nil)
            reply(id)
        case "focus":
            NSRunningApplication.current.activate(options: [.activateAllWindows])
            window?.orderFrontRegardless()
            window?.makeKeyAndOrderFront(nil)
            reply(id)
        case "status":
            guard let selector = request["action"] as? String,
                  let index = statusMenu.items.firstIndex(where: { $0.action.map(NSStringFromSelector) == selector }) else {
                reply(id, error: "Unknown status menu action"); return
            }
            reply(id)
            statusMenu.performActionForItem(at: index)
        case "key":
            let keyCodes: [String: UInt16] = ["a": 0, "z": 6, "q": 12, "w": 13, "r": 15]
            guard let window, let key = request["key"] as? String, let code = keyCodes[key],
                  let event = NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: .command,
                                               timestamp: ProcessInfo.processInfo.systemUptime, windowNumber: window.windowNumber,
                                               context: nil, characters: key, charactersIgnoringModifiers: key,
                                               isARepeat: false, keyCode: code) else {
                reply(id, error: "Unsupported test key"); return
            }
            // Set the app-local key window without making this fixture the frontmost application.
            window.makeKey()
            reply(id, NSApp.mainMenu?.performKeyEquivalent(with: event) ?? false)
        default:
            reply(id, error: "Unknown host test operation")
        }
    }

    private func reply(_ id: String, _ value: Any? = nil, error: String? = nil) {
        defer { busy = false }
        let response: [String: Any] = ["id": id, "value": value ?? NSNull(), "error": error as Any? ?? NSNull()]
        if let output = try? JSONSerialization.data(withJSONObject: response, options: []) {
            try? output.write(to: directory.appendingPathComponent("response.json"), options: .atomic)
        }
    }
}

/// Calls the WebKit view's AppKit drop callbacks with a private pasteboard.
@MainActor
private final class FixtureFileDrop: NSObject, NSDraggingInfo {
    let draggingDestinationWindow: NSWindow?
    let draggingSourceOperationMask: NSDragOperation = .copy
    let draggingLocation: NSPoint
    let draggingPasteboard = NSPasteboard.withUniqueName()
    let draggingSequenceNumber = 1
    let draggingSource: Any? = nil
    let draggedImage: NSImage? = nil
    var draggedImageLocation: NSPoint { draggingLocation }
    var draggingFormation: NSDraggingFormation = .none
    var animatesToDestination = false
    var numberOfValidItemsForDrop = 0
    let springLoadingHighlight: NSSpringLoadingHighlight = .none

    init?(urls: [URL], view: WKWebView, window: NSWindow) {
        draggingDestinationWindow = window
        draggingLocation = view.convert(NSPoint(x: view.bounds.midX, y: view.bounds.midY), to: nil)
        super.init()
        guard draggingPasteboard.writeObjects(urls as [NSURL]) else { return nil }
    }

    deinit { draggingPasteboard.releaseGlobally() }

    func slideDraggedImage(to screenPoint: NSPoint) {}
    nonisolated override func namesOfPromisedFilesDropped(atDestination dropDestination: URL) -> [String]? { nil }
    func resetSpringLoading() {}

    func enumerateDraggingItems(options: NSDraggingItemEnumerationOptions, for view: NSView?,
                                classes: [AnyClass], searchOptions: [NSPasteboard.ReadingOptionKey: Any],
                                using block: @escaping (NSDraggingItem, Int, UnsafeMutablePointer<ObjCBool>) -> Void) {
        let writers = draggingPasteboard.readObjects(forClasses: classes, options: searchOptions) ?? []
        var stop = ObjCBool(false)
        for (index, writer) in writers.enumerated() {
            guard let writer = writer as? NSPasteboardWriting else { continue }
            block(NSDraggingItem(pasteboardWriter: writer), index, &stop)
            if stop.boolValue { break }
        }
    }
}
#endif
