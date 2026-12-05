import AppKit
import WebKit

@MainActor
final class GridDragWindow: NSWindow {
    var observeMouse: ((NSEvent) -> Void)?

    override func sendEvent(_ event: NSEvent) {
        observeMouse?(event)
        super.sendEvent(event)
    }
}

@MainActor
final class GridFileDrag: NSObject, WKScriptMessageHandler, NSDraggingSource {
    static let messageName = "kokomiGridDrag"

    private weak var transfers: WebTransfers?
    private let cache: URL
    private var pressedInPage = false
    private var dragEvent: NSEvent?
    private var preparation: Task<Void, Never>?
    private var activePayload: URL?
#if KOKOMI_HOST_TESTING
    var observeSession: ((NSPasteboard) -> Void)?
#endif

    init(transfers: WebTransfers, data: URL) {
        self.transfers = transfers
        cache = data.appendingPathComponent("drag-cache", isDirectory: true)
        super.init()
        // A receiver may open a dragged file asynchronously, even after our window closes.
        let files = FileManager.default
        let keys: Set<URLResourceKey> = [.creationDateKey, .isDirectoryKey]
        let cutoff = Date().addingTimeInterval(-24 * 60 * 60)
        for entry in (try? files.contentsOfDirectory(at: cache, includingPropertiesForKeys: Array(keys))) ?? [] {
            guard UUID(uuidString: entry.lastPathComponent) != nil,
                  let values = try? entry.resourceValues(forKeys: keys), values.isDirectory == true,
                  let created = values.creationDate, created < cutoff else { continue }
            try? files.removeItem(at: entry)
        }
    }

    func observeMouse(_ event: NSEvent) {
        switch event.type {
        case .leftMouseDown, .leftMouseUp:
            preparation?.cancel()
            preparation = nil
            dragEvent = nil
            pressedInPage = false
            if event.type == .leftMouseDown, let view = transfers?.view {
                pressedInPage = view.bounds.contains(view.convert(event.locationInWindow, from: nil))
            }
        case .leftMouseDragged:
            if pressedInPage { dragEvent = event }
        default: break
        }
    }

    func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
        guard message.name == Self.messageName, let transfers, message.webView === transfers.view,
              transfers.isTrusted(message.frameInfo), message.frameInfo.request.url?.path == "/",
              let id = message.body as? NSNumber, CFGetTypeID(id) != CFBooleanGetTypeID(),
              (1...Int32.max).contains(id.int32Value), id.doubleValue == Double(id.int32Value),
              let origin = transfers.origin, let url = URL(string: "/api/img?id=\(id.int32Value)&dl=1", relativeTo: origin),
              dragEvent != nil, activePayload == nil, preparation == nil, mouseIsHeld else { return }

        preparation = Task { [weak self] in
            guard let self else { return }
            do {
                let payload = try await fetchPayload(url.absoluteURL)
                guard !Task.isCancelled, mouseIsHeld, let event = dragEvent, let view = transfers.view,
                      event.window === view.window, transfers.isLocal(view.url) else {
                    removePayload(payload)
                    if !Task.isCancelled { preparation = nil }
                    return
                }
                preparation = nil
                dragEvent = nil
                beginDrag(payload, event: event, view: view)
            } catch {
                guard !Task.isCancelled else { return }
                preparation = nil
                transfers.showToast("拖出失败：无法读取这张图。", kind: "err")
            }
        }
    }

    private var mouseIsHeld: Bool {
#if KOKOMI_HOST_TESTING
        if observeSession != nil { return NSEvent.pressedMouseButtons == 0 }
#endif
        return (NSEvent.pressedMouseButtons & 1) != 0
    }

    private static let loopbackSession: URLSession = {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.connectionProxyDictionary = [:]
        configuration.requestCachePolicy = .reloadIgnoringLocalCacheData
        return URLSession(configuration: configuration)
    }()

    private func fetchPayload(_ url: URL) async throws -> URL {
        let request = URLRequest(url: url, cachePolicy: .reloadIgnoringLocalCacheData, timeoutInterval: 20)
        let (temp, response) = try await Self.loopbackSession.download(for: request)
        let files = FileManager.default
        defer { try? files.removeItem(at: temp) }
        try Task.checkCancellation()
        guard let http = response as? HTTPURLResponse, http.statusCode == 200, http.url == url,
              http.mimeType?.hasPrefix("image/") == true,
              let disposition = http.value(forHTTPHeaderField: "Content-Disposition"),
              let field = disposition.range(of: "; filename*=UTF-8''", options: [.caseInsensitive, .backwards]),
              let name = disposition[field.upperBound...].removingPercentEncoding else { throw URLError(.badServerResponse) }

        let directory = cache.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try files.createDirectory(at: directory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let file = directory.appendingPathComponent(WebTransfers.safeFilename(name))
        do { try files.moveItem(at: temp, to: file) }
        catch { try? files.removeItem(at: directory); throw error }
        return file
    }

    private func beginDrag(_ payload: URL, event: NSEvent, view: WKWebView) {
        activePayload = payload
        let item = NSDraggingItem(pasteboardWriter: payload as NSURL)
        let point = view.convert(event.locationInWindow, from: nil)
        item.setDraggingFrame(NSRect(x: point.x - 24, y: point.y - 24, width: 48, height: 48),
                              contents: NSWorkspace.shared.icon(forFile: payload.path))
        let session = view.beginDraggingSession(with: [item], event: event, source: self)
        let sessionStarted = session.draggingPasteboard.types != nil
#if KOKOMI_HOST_TESTING
        if let observeSession {
            if sessionStarted {
                session.animatesToStartingPositionsOnCancelOrFail = false
                observeSession(session.draggingPasteboard)
            } else if let writer = item.item as? NSPasteboardWriting {
                // CoreDrag keeps the first synthetic session open without a WindowServer mouseUp, so
                // subsequent in-process beginDraggingSession calls return ObjC nil (bridged non-optional
                // in AppKit headers, detectable via nullable draggingPasteboard.types).
                let fallback = NSPasteboard.withUniqueName()
                fallback.writeObjects([writer])
                observeSession(fallback)
                fallback.releaseGlobally()
            }
            activePayload = nil
            return
        }
#endif
        if !sessionStarted {
            removePayload(payload)
            activePayload = nil
        }
    }

    func draggingSession(_ session: NSDraggingSession, sourceOperationMaskFor context: NSDraggingContext) -> NSDragOperation {
#if KOKOMI_HOST_TESTING
        if observeSession != nil { return [] }
#endif
        return context == .outsideApplication ? .copy : []
    }

    func draggingSession(_ session: NSDraggingSession, endedAt screenPoint: NSPoint, operation: NSDragOperation) {
#if KOKOMI_HOST_TESTING
        if observeSession != nil { activePayload = nil; return }
#endif
        if let activePayload, operation.isEmpty { removePayload(activePayload) }
        activePayload = nil
    }

    private func removePayload(_ file: URL) {
        try? FileManager.default.removeItem(at: file.deletingLastPathComponent())
    }
}
