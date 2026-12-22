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
    static let cancelMessageName = "kokomiGridDragCancel"
    private static let completedGraceSeconds: TimeInterval = 120
    private static let orphanDiskCutoffSeconds: TimeInterval = 3600
    private static let maxRetainedCompleted = 24

    private struct DragRequest {
        let id: Int32
        let clientSeq: Int64?
        let source: String
        let pageVersion: Int64?
        let pageSession: String?
        let expectedMtime: String?
    }

    private weak var transfers: WebTransfers?
    private let cache: URL
    private var pressedInPage = false
    private var dragEvent: NSEvent?
    private var preparation: Task<Void, Never>?
    private var preparationEpoch: UInt64 = 0
    private var activeClientSeq: Int64?
    private var lastCancelledSeq: Int64 = 0
    private var latestPageVersion: Int64 = 0
    private var activePageSession: String?
    private var activePayload: URL?
    private var retainedDirectories: [URL: Date] = [:]
    private var pruneTask: Task<Void, Never>?
    private var lastDiskSweep = Date.distantPast
#if KOKOMI_HOST_TESTING
    var observeSession: ((NSPasteboard) -> Void)?
    var testFetchDelayMs: Int = 0
    var testGraceInterval: TimeInterval = GridFileDrag.completedGraceSeconds
    var isPreparingDrag: Bool { preparation != nil }
    var currentClientSeq: Int64? { activeClientSeq }
    var dragCacheEntryCount: Int {
        ((try? FileManager.default.contentsOfDirectory(at: cache, includingPropertiesForKeys: nil)) ?? []).count
    }
#endif

    init(transfers: WebTransfers, data: URL) {
        self.transfers = transfers
        cache = data.appendingPathComponent("drag-cache", isDirectory: true)
        super.init()
        // A receiver may open a dragged file asynchronously, even after our window closes.
        pruneExpiredOnDisk(cutoff: 24 * 60 * 60)
    }

    func observeMouse(_ event: NSEvent) {
        switch event.type {
        case .leftMouseDown, .leftMouseUp:
            cancelActivePreparation()
            pressedInPage = false
            if event.type == .leftMouseDown, let view = transfers?.view {
                pressedInPage = view.bounds.contains(view.convert(event.locationInWindow, from: nil))
            }
        case .leftMouseDragged:
            if pressedInPage { dragEvent = event }
        default: break
        }
    }

    private func cancelActivePreparation() {
        preparationEpoch &+= 1
        preparation?.cancel()
        preparation = nil
        activeClientSeq = nil
        dragEvent = nil
    }

    func resetPageSession() {
        activePageSession = nil
        lastCancelledSeq = 0
        latestPageVersion = 0
        cancelActivePreparation()
    }

    private func adoptOrResetPageSession(_ session: String?) {
        guard let session, !session.isEmpty else { return }
        if activePageSession != session {
            if activePageSession != nil {
                lastCancelledSeq = 0
                latestPageVersion = 0
                cancelActivePreparation()
            }
            activePageSession = session
        }
    }

    private static func parseExactInt64(_ raw: Any?) -> Int64? {
        guard let num = raw as? NSNumber, CFGetTypeID(num) != CFBooleanGetTypeID() else { return nil }
        let val = num.int64Value
        return num.doubleValue == Double(val) ? val : nil
    }

    private static func parseDragRequest(_ body: Any) -> DragRequest? {
        if let id = body as? NSNumber, CFGetTypeID(id) != CFBooleanGetTypeID(),
           (1...Int32.max).contains(id.int32Value), id.doubleValue == Double(id.int32Value) {
            return DragRequest(id: id.int32Value, clientSeq: nil, source: "grid", pageVersion: nil, pageSession: nil, expectedMtime: nil)
        }
        guard let dict = body as? [String: Any],
              let idNum = dict["id"] as? NSNumber, CFGetTypeID(idNum) != CFBooleanGetTypeID(),
              (1...Int32.max).contains(idNum.int32Value), idNum.doubleValue == Double(idNum.int32Value),
              let seq = parseExactInt64(dict["dragSeq"]), seq >= 1,
              let source = dict["source"] as? String, source == "grid" || source == "side",
              let pageVersion = parseExactInt64(dict["pageVersion"]), pageVersion >= 0 else {
            return nil
        }
        var pageSession: String?
        if let rawSession = dict["pageSession"] {
            guard let s = rawSession as? String, !s.isEmpty, s.count <= 128 else { return nil }
            pageSession = s
        }
        var expectedMtime: String?
        if let rawMtime = dict["expectedMtime"] {
            if let m = rawMtime as? String {
                let trimmed = m.trimmingCharacters(in: .whitespacesAndNewlines)
                if !trimmed.isEmpty {
                    guard trimmed.allSatisfy({ $0.isASCII && $0.isNumber }), trimmed.count <= 24 else { return nil }
                    expectedMtime = trimmed
                }
            } else if let mNum = parseExactInt64(rawMtime), mNum >= 0 {
                if mNum > 0 { expectedMtime = String(mNum) }
            } else {
                return nil
            }
        }
        return DragRequest(id: idNum.int32Value, clientSeq: seq, source: source, pageVersion: pageVersion, pageSession: pageSession, expectedMtime: expectedMtime)
    }

    func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
        guard let transfers, message.webView === transfers.view,
              transfers.isTrusted(message.frameInfo), message.frameInfo.request.url?.path == "/" else { return }

        if message.name == Self.cancelMessageName {
            if let dict = message.body as? [String: Any] {
                if let s = dict["pageSession"] as? String, !s.isEmpty, s.count <= 128 {
                    adoptOrResetPageSession(s)
                }
                if let seq = Self.parseExactInt64(dict["dragSeq"]), seq > lastCancelledSeq {
                    lastCancelledSeq = seq
                }
                if dict["resetPageVersion"] as? Bool == true {
                    latestPageVersion = 0
                } else if let pv = Self.parseExactInt64(dict["pageVersion"]), pv > latestPageVersion {
                    latestPageVersion = pv
                }
            }
            cancelActivePreparation()
            return
        }

        guard message.name == Self.messageName,
              let request = Self.parseDragRequest(message.body),
              let origin = transfers.origin else { return }
        adoptOrResetPageSession(request.pageSession)
        var imgPath = "/api/img?id=\(request.id)&dl=1&par=1"
        if let expectedMtime = request.expectedMtime {
            imgPath += "&expected_mtime=\(expectedMtime)"
        }
        guard let url = URL(string: imgPath, relativeTo: origin),
              dragEvent != nil, activePayload == nil, preparation == nil, mouseIsHeld else { return }

        if let seq = request.clientSeq, seq <= lastCancelledSeq { return }
        if let pv = request.pageVersion {
            if pv < latestPageVersion { return }
            latestPageVersion = pv
        }

        pruneDragCache()
        preparationEpoch &+= 1
        let epoch = preparationEpoch
        activeClientSeq = request.clientSeq

        preparation = Task { [weak self] in
            guard let self else { return }
            do {
                let payload = try await fetchPayload(url.absoluteURL)
                guard !Task.isCancelled, epoch == preparationEpoch, mouseIsHeld,
                      let event = dragEvent, let view = transfers.view,
                      event.window === view.window, transfers.isLocal(view.url),
                      request.clientSeq.map({ $0 > self.lastCancelledSeq }) ?? true,
                      request.pageVersion.map({ $0 >= self.latestPageVersion }) ?? true else {
                    removePayload(payload)
                    if !Task.isCancelled && epoch == preparationEpoch {
                        preparation = nil
                        activeClientSeq = nil
                    }
                    return
                }
                preparation = nil
                activeClientSeq = nil
                dragEvent = nil
                beginDrag(payload, event: event, view: view)
            } catch {
                guard !Task.isCancelled && epoch == preparationEpoch else { return }
                preparation = nil
                activeClientSeq = nil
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

#if KOKOMI_HOST_TESTING
        if testFetchDelayMs > 0 {
            try await Task.sleep(nanoseconds: UInt64(testFetchDelayMs) * 1_000_000)
            try Task.checkCancellation()
        }
#endif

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
            retainedDirectories[payload.deletingLastPathComponent()] = Date()
            scheduleCachePrune()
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
        if observeSession != nil {
            if let activePayload {
                retainedDirectories[activePayload.deletingLastPathComponent()] = Date()
                scheduleCachePrune()
            }
            activePayload = nil
            return
        }
#endif
        if let activePayload {
            if operation.isEmpty {
                removePayload(activePayload)
            } else {
                retainedDirectories[activePayload.deletingLastPathComponent()] = Date()
                scheduleCachePrune()
            }
        }
        activePayload = nil
    }

    private var graceInterval: TimeInterval {
#if KOKOMI_HOST_TESTING
        return testGraceInterval
#else
        return Self.completedGraceSeconds
#endif
    }

    private func scheduleCachePrune() {
        pruneTask?.cancel()
        let delay = max(0.05, graceInterval + 0.05)
        pruneTask = Task { [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(delay * 1_000_000_000))
            guard !Task.isCancelled else { return }
            self?.pruneDragCache()
        }
    }

    func pruneDragCache(now: Date = Date()) {
        let files = FileManager.default
        let activeDir = activePayload?.deletingLastPathComponent().standardizedFileURL
        let grace = graceInterval
        for (dir, completedAt) in retainedDirectories {
            if dir.standardizedFileURL == activeDir { continue }
            if now.timeIntervalSince(completedAt) >= grace {
                try? files.removeItem(at: dir)
                retainedDirectories.removeValue(forKey: dir)
            }
        }
        if retainedDirectories.count > Self.maxRetainedCompleted {
            let overflow = retainedDirectories
                .filter { $0.key.standardizedFileURL != activeDir && now.timeIntervalSince($0.value) >= min(15.0, grace) }
                .sorted { $0.value < $1.value }
            for (dir, _) in overflow.prefix(retainedDirectories.count - Self.maxRetainedCompleted) {
                try? files.removeItem(at: dir)
                retainedDirectories.removeValue(forKey: dir)
            }
        }
        if now.timeIntervalSince(lastDiskSweep) >= 60 {
            lastDiskSweep = now
            pruneExpiredOnDisk(cutoff: Self.orphanDiskCutoffSeconds, now: now)
        }
    }

    private func pruneExpiredOnDisk(cutoff: TimeInterval, now: Date = Date()) {
        let files = FileManager.default
        let keys: Set<URLResourceKey> = [.creationDateKey, .isDirectoryKey]
        let limit = now.addingTimeInterval(-cutoff)
        let activeDir = activePayload?.deletingLastPathComponent().standardizedFileURL
        for entry in (try? files.contentsOfDirectory(at: cache, includingPropertiesForKeys: Array(keys))) ?? [] {
            let std = entry.standardizedFileURL
            if std == activeDir || retainedDirectories[entry] != nil || retainedDirectories[std] != nil { continue }
            guard UUID(uuidString: entry.lastPathComponent) != nil,
                  let values = try? entry.resourceValues(forKeys: keys), values.isDirectory == true,
                  let created = values.creationDate, created < limit else { continue }
            try? files.removeItem(at: entry)
        }
    }

    private func removePayload(_ file: URL) {
        let dir = file.deletingLastPathComponent()
        retainedDirectories.removeValue(forKey: dir)
        try? FileManager.default.removeItem(at: dir)
    }
}
