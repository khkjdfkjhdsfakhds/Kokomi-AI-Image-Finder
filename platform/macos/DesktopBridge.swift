import AppKit
import ApplicationServices
import UniformTypeIdentifiers

struct BridgeError: LocalizedError {
    let errorDescription: String?
    init(_ text: String) { errorDescription = text }
}

func writeJSON(_ value: Any) throws {
    FileHandle.standardOutput.write(try JSONSerialization.data(withJSONObject: value))
}

@MainActor
func pick(_ mode: String, initialDirectory: String, title: String) throws {
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    let panel = NSOpenPanel()
    panel.title = title
    panel.message = title
    panel.prompt = "选择"
    panel.canChooseDirectories = mode == "directory"
    panel.canChooseFiles = !panel.canChooseDirectories
    panel.treatsFilePackagesAsDirectories = false
    panel.allowsMultipleSelection = mode == "exports"
    panel.canCreateDirectories = mode == "directory"
    panel.resolvesAliases = true
    switch mode {
    case "app":
        panel.allowedContentTypes = [.applicationBundle]
    case "json":
        panel.allowedContentTypes = [.json]
    case "exports":
        panel.allowedContentTypes = [.json, .html, .plainText, .commaSeparatedText] +
            ["jsonl", "htm", "csv"].compactMap { UTType(filenameExtension: $0) }
    default:
        break
    }
    let environment = ProcessInfo.processInfo.environment
    let defaultDirectory = mode == "app" ? "/Applications" : environment["HOME"] ?? NSHomeDirectory()
    panel.directoryURL = URL(fileURLWithPath: initialDirectory.isEmpty ? defaultDirectory : initialDirectory, isDirectory: true)

    // The integration suite opens the actual panel and cancels from its AppKit run loop.
    let verifyCancellation = environment["KOKOMI_VERIFY_PICKER_CANCEL"] == "1"
    if verifyCancellation {
        let timer = Timer(timeInterval: 0.25, repeats: false) { _ in
            MainActor.assumeIsolated {
                guard panel.isVisible else { exit(EXIT_FAILURE) }
                panel.cancel(nil)
            }
        }
        RunLoop.main.add(timer, forMode: .modalPanel)
    } else {
        NSRunningApplication.current.activate(options: [.activateAllWindows])
        panel.orderFrontRegardless()
    }
    let response = panel.runModal()
    try writeJSON(["paths": response == .OK ? panel.urls.map(\.path) : [],
                   "verifiedCancelled": verifyCancellation && response == .cancel])
}

func resolvePasteboard() -> NSPasteboard {
    let env = ProcessInfo.processInfo.environment
    let name = (env["KOKOMI_TEST_PASTEBOARD"]?.isEmpty == false ? env["KOKOMI_TEST_PASTEBOARD"] : nil)
        ?? (env["KOKOMI_PASTEBOARD_NAME"]?.isEmpty == false ? env["KOKOMI_PASTEBOARD_NAME"] : nil)
    return name.map { NSPasteboard(name: .init($0)) } ?? .general
}

func copyFile(_ original: String, png: String) throws {
    let url = URL(fileURLWithPath: original)
    let data = try Data(contentsOf: URL(fileURLWithPath: png))
    let item = NSPasteboardItem()
    guard item.setString(url.absoluteString, forType: .fileURL),
          item.setData(data, forType: .png) else {
        throw BridgeError("无法准备文件和 PNG 剪贴板数据")
    }
    let pasteboard = resolvePasteboard()
    pasteboard.clearContents()
    guard pasteboard.writeObjects([item]) else { throw BridgeError("macOS 剪贴板写入失败") }
    try writeJSON(["ok": true, "changeCount": pasteboard.changeCount])
}

func pasteboardState() throws {
    let pasteboard = resolvePasteboard()
    let item = pasteboard.pasteboardItems?.first
    let pngData = item?.data(forType: .png)
    let urls = pasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) as? [URL]
    let filePath = urls?.first?.path ?? ""
    try writeJSON([
        "changeCount": pasteboard.changeCount,
        "hasPng": pngData != nil && !(pngData?.isEmpty ?? true),
        "pngSize": pngData?.count ?? 0,
        "filePath": filePath
    ] as [String: Any])
}


@MainActor
func discoverViewers() throws {
    let known: [(String, String)] = [
        ("Preview", "com.apple.Preview"), ("Pixea", "imagetasks.Pixea"),
        ("XnView MP", "com.xnview.XnViewMP"), ("XnViewMP", "com.xnview.XnViewMP"),
        ("LilyView", "com.softorino.LilyView"), ("Phoenix Slides", "com.blyt.phoenixslides"),
        ("qView", "com.intermezzOS.qView")
    ]
    let home = ProcessInfo.processInfo.environment["HOME"] ?? NSHomeDirectory()
    let roots = ["/System/Applications", "/Applications", home + "/Applications"]
    var seen = Set<String>()
    var results = [[String: String]]()
    for (name, id) in known {
        var urls = roots.map { URL(fileURLWithPath: $0).appendingPathComponent(name + ".app") }
        if let installed = NSWorkspace.shared.urlForApplication(withBundleIdentifier: id) { urls.insert(installed, at: 0) }
        for url in urls {
            let path = url.resolvingSymlinksInPath().path
            guard let bundle = Bundle(url: URL(fileURLWithPath: path)), bundle.executableURL != nil,
                  seen.insert(path).inserted else { continue }
            results.append(["path": path, "how": "macOS 应用",
                            "version": bundle.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? ""])
        }
    }
    try writeJSON(results)
}

@MainActor
func writeViewerIcon(_ path: String) throws {
    let icon = NSWorkspace.shared.icon(forFile: path)
    guard let buffer = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 64, pixelsHigh: 64,
        bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB,
        bytesPerRow: 0, bitsPerPixel: 0), let context = NSGraphicsContext(bitmapImageRep: buffer) else {
        throw BridgeError("无法创建看图应用图标")
    }
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = context
    context.imageInterpolation = .high
    icon.draw(in: NSRect(x: 0, y: 0, width: 64, height: 64))
    NSGraphicsContext.restoreGraphicsState()
    guard let data = buffer.representation(using: .png, properties: [:]) else {
        throw BridgeError("无法编码看图应用图标")
    }
    FileHandle.standardOutput.write(data.base64EncodedData())
}

@MainActor
func revealFile(_ path: String) throws {
    let url = URL(fileURLWithPath: path)
    NSWorkspace.shared.activateFileViewerSelecting([url])
    try writeJSON(["ok": true, "front": true])
}

@MainActor
func openViewerGroup(_ app: String, manifest: String) async throws {
    let data = try Data(contentsOf: URL(fileURLWithPath: manifest))
    let paths = try JSONDecoder().decode([String].self, from: data)
    let configuration = NSWorkspace.OpenConfiguration()
    configuration.activates = ProcessInfo.processInfo.environment["KOKOMI_DESKTOP_BACKGROUND"] != "1"
    let running = try await NSWorkspace.shared.open(paths.map { URL(fileURLWithPath: $0) },
        withApplicationAt: URL(fileURLWithPath: app), configuration: configuration)
    try writeJSON(["pid": running.processIdentifier, "bundle": running.bundleIdentifier ?? ""] as [String: Any])
}

func accessibilityStatus() throws {
    try writeJSON(["trusted": AXIsProcessTrusted()])
}

func clipboardMatchesExpected(_ expectedChangeCount: Int) -> Bool {
    guard expectedChangeCount >= 0 else { return true }
    return resolvePasteboard().changeCount == expectedChangeCount
}

func matchesFrontmostTarget(_ app: NSRunningApplication?, kind: String, match: String) -> Bool {
    guard let app, let bundleURL = app.bundleURL else { return false }
    let path = bundleURL.resolvingSymlinksInPath().path
    switch kind {
    case "pwa":
        let resolvedMatch = URL(fileURLWithPath: match).resolvingSymlinksInPath().path
        if path.caseInsensitiveCompare(match) == .orderedSame ||
            path.caseInsensitiveCompare(resolvedMatch) == .orderedSame {
            return true
        }
        if let targetId = Bundle(url: URL(fileURLWithPath: resolvedMatch))?.bundleIdentifier,
           !targetId.isEmpty, app.bundleIdentifier == targetId {
            return true
        }
        return false
    case "browser":
        guard !match.isEmpty else { return false }
        return (path + "/").range(of: match, options: .caseInsensitive) != nil
    case "any_browser":
        let markers = [
            "/Google Chrome.app/", "/Google Chrome Beta.app/", "/Google Chrome Canary.app/",
            "/Chromium.app/", "/Microsoft Edge.app/", "/Microsoft Edge Beta.app/",
            "/Safari.app/", "/Arc.app/", "/Brave Browser.app/", "/Vivaldi.app/"
        ]
        let padded = path + "/"
        return markers.contains { padded.range(of: $0, options: .caseInsensitive) != nil }
    default:
        return false
    }
}

func frontWindowTitleForPid(_ pid: pid_t) -> String {
    let appEl = AXUIElementCreateApplication(pid)
    var winRef: CFTypeRef?
    var err = AXUIElementCopyAttributeValue(appEl, kAXFocusedWindowAttribute as CFString, &winRef)
    if err != .success || winRef == nil {
        err = AXUIElementCopyAttributeValue(appEl, kAXMainWindowAttribute as CFString, &winRef)
    }
    guard err == .success, let win = winRef, CFGetTypeID(win) == AXUIElementGetTypeID() else {
        return ""
    }
    let winEl = win as! AXUIElement
    var titleRef: CFTypeRef?
    guard AXUIElementCopyAttributeValue(winEl, kAXTitleAttribute as CFString, &titleRef) == .success,
          let title = titleRef as? String else {
        return ""
    }
    return title
}

func liveFrontmostApplication() -> NSRunningApplication? {
    let systemWide = AXUIElementCreateSystemWide()
    var focusedRef: CFTypeRef?
    if AXUIElementCopyAttributeValue(systemWide, kAXFocusedApplicationAttribute as CFString, &focusedRef) == .success,
       let focused = focusedRef, CFGetTypeID(focused) == AXUIElementGetTypeID() {
        var pid: pid_t = 0
        if AXUIElementGetPid(focused as! AXUIElement, &pid) == .success, pid > 0,
           let running = NSRunningApplication(processIdentifier: pid) {
            return running
        }
    }
    return NSWorkspace.shared.frontmostApplication
}

@MainActor
func waitStep(_ seconds: TimeInterval) {
    RunLoop.main.run(mode: .default, before: Date().addingTimeInterval(seconds))
}

@MainActor
func pasteToApp(targetKind: String, targetMatch: String, freshOpen: Bool, expectedChangeCount: Int, promptTrust: Bool) throws {
    if !AXIsProcessTrusted() {
        if promptTrust {
            let options = [kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary
            _ = AXIsProcessTrustedWithOptions(options)
        }
        try writeJSON([
            "ok": true,
            "trusted": false,
            "pasted": false,
            "clipboard_intact": clipboardMatchesExpected(expectedChangeCount),
            "reason": "accessibility_denied"
        ] as [String: Any])
        return
    }

    let focusDeadline = Date().addingTimeInterval(freshOpen ? 6.0 : 2.0)
    var matchedApp: NSRunningApplication?
    while Date() < focusDeadline {
        if let front = liveFrontmostApplication(),
           matchesFrontmostTarget(front, kind: targetKind, match: targetMatch) {
            matchedApp = front
            break
        }
        waitStep(0.05)
    }

    guard matchedApp != nil else {
        try writeJSON([
            "ok": true,
            "trusted": true,
            "pasted": false,
            "clipboard_intact": clipboardMatchesExpected(expectedChangeCount),
            "reason": "not_frontmost"
        ] as [String: Any])
        return
    }

    if freshOpen {
        let readyDeadline = Date().addingTimeInterval(7.0)
        var pageReady = false
        while Date() < readyDeadline {
            guard let front = liveFrontmostApplication(),
                  matchesFrontmostTarget(front, kind: targetKind, match: targetMatch) else {
                try writeJSON([
                    "ok": true,
                    "trusted": true,
                    "pasted": false,
                    "clipboard_intact": clipboardMatchesExpected(expectedChangeCount),
                    "reason": "focus_lost"
                ] as [String: Any])
                return
            }
            let title = frontWindowTitleForPid(front.processIdentifier)
            if title.range(of: "Takoma", options: .caseInsensitive) != nil ||
                title.range(of: "Image Generation", options: .caseInsensitive) != nil {
                for _ in 0..<10 {
                    waitStep(0.10)
                    guard let current = liveFrontmostApplication(),
                          matchesFrontmostTarget(current, kind: targetKind, match: targetMatch) else {
                        try writeJSON([
                            "ok": true,
                            "trusted": true,
                            "pasted": false,
                            "clipboard_intact": clipboardMatchesExpected(expectedChangeCount),
                            "reason": "focus_lost"
                        ] as [String: Any])
                        return
                    }
                }
                pageReady = true
                break
            }
            waitStep(0.15)
        }
        if !pageReady {
            try writeJSON([
                "ok": true,
                "trusted": true,
                "pasted": false,
                "clipboard_intact": clipboardMatchesExpected(expectedChangeCount),
                "reason": "page_not_ready"
            ] as [String: Any])
            return
        }
    } else {
        for _ in 0..<2 {
            waitStep(0.10)
            guard let front = liveFrontmostApplication(),
                  matchesFrontmostTarget(front, kind: targetKind, match: targetMatch) else {
                try writeJSON([
                    "ok": true,
                    "trusted": true,
                    "pasted": false,
                    "clipboard_intact": clipboardMatchesExpected(expectedChangeCount),
                    "reason": "focus_lost"
                ] as [String: Any])
                return
            }
        }
    }

    guard let finalFront = liveFrontmostApplication(),
          matchesFrontmostTarget(finalFront, kind: targetKind, match: targetMatch) else {
        try writeJSON([
            "ok": true,
            "trusted": true,
            "pasted": false,
            "clipboard_intact": clipboardMatchesExpected(expectedChangeCount),
            "reason": "focus_lost"
        ] as [String: Any])
        return
    }

    guard clipboardMatchesExpected(expectedChangeCount) else {
        try writeJSON([
            "ok": true,
            "trusted": true,
            "pasted": false,
            "clipboard_intact": false,
            "reason": "clipboard_changed"
        ] as [String: Any])
        return
    }

    let source = CGEventSource(stateID: .privateState)
    guard let vDown = CGEvent(keyboardEventSource: source, virtualKey: 0x09, keyDown: true),
          let vUp = CGEvent(keyboardEventSource: source, virtualKey: 0x09, keyDown: false) else {
        throw BridgeError("无法创建粘贴按键事件")
    }
    vDown.flags = .maskCommand
    vUp.flags = .maskCommand
    vDown.post(tap: .cghidEventTap)
    usleep(35_000)
    vUp.post(tap: .cghidEventTap)

    try writeJSON([
        "ok": true,
        "trusted": true,
        "pasted": true,
        "clipboard_intact": true,
        "reason": ""
    ] as [String: Any])
}

@MainActor
func showHud(_ message: String) {
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)

    let label = NSTextField(labelWithString: message)
    label.font = NSFont.systemFont(ofSize: 13.5, weight: .medium)
    label.textColor = .white
    label.lineBreakMode = .byTruncatingTail
    label.maximumNumberOfLines = 2
    label.alignment = .center

    let fit = label.sizeThatFits(NSSize(width: 560, height: 80))
    let width = max(260, min(620, ceil(fit.width) + 40))
    let height = max(40, ceil(fit.height) + 22)

    let frame = NSScreen.main?.visibleFrame ?? NSScreen.screens.first?.visibleFrame ?? NSRect(x: 0, y: 0, width: 1280, height: 800)
    let panelRect = NSRect(
        x: frame.midX - width / 2,
        y: frame.maxY - height - 48,
        width: width,
        height: height
    )

    let panel = NSPanel(
        contentRect: panelRect,
        styleMask: [.borderless, .nonactivatingPanel],
        backing: .buffered,
        defer: false
    )
    panel.level = .statusBar
    panel.ignoresMouseEvents = true
    panel.isOpaque = false
    panel.backgroundColor = .clear
    panel.hasShadow = true
    panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .transient]

    let box = NSView(frame: NSRect(x: 0, y: 0, width: width, height: height))
    box.wantsLayer = true
    box.layer?.backgroundColor = NSColor(calibratedWhite: 0.10, alpha: 0.90).cgColor
    box.layer?.cornerRadius = 12
    box.layer?.borderWidth = 1
    box.layer?.borderColor = NSColor(calibratedWhite: 1.0, alpha: 0.14).cgColor

    label.frame = NSRect(x: 20, y: (height - ceil(fit.height)) / 2, width: width - 40, height: ceil(fit.height))
    box.addSubview(label)
    panel.contentView = box
    panel.orderFrontRegardless()

    let holdUntil = Date().addingTimeInterval(2.9)
    while Date() < holdUntil {
        RunLoop.main.run(mode: .default, before: Date().addingTimeInterval(0.05))
    }
    for step in 1...5 {
        panel.alphaValue = CGFloat(5 - step) / 5.0
        RunLoop.main.run(mode: .default, before: Date().addingTimeInterval(0.05))
    }
    panel.close()
}

@main
enum DesktopBridge {
    @MainActor
    static func main() async {
        do {
            let args = CommandLine.arguments
            switch args.dropFirst().first {
            case "pick" where args.count == 5:
                try pick(args[2], initialDirectory: args[3], title: args[4])
            case "copy" where args.count == 4:
                try copyFile(args[2], png: args[3])
            case "pasteboard-state":
                try pasteboardState()
            case "viewers":
                try discoverViewers()
            case "icon" where args.count == 3:
                try writeViewerIcon(args[2])
            case "reveal" where args.count == 3:
                try revealFile(args[2])
            case "open-group" where args.count == 4:
                try await openViewerGroup(args[2], manifest: args[3])
            case "accessibility-status" where args.count == 2:
                try accessibilityStatus()
            case "paste-to-app" where args.count == 7:
                try pasteToApp(
                    targetKind: args[2],
                    targetMatch: args[3],
                    freshOpen: args[4] == "1",
                    expectedChangeCount: Int(args[5]) ?? -1,
                    promptTrust: args[6] == "1"
                )
            case "hud" where args.count == 3:
                showHud(args[2])
            default:
                throw BridgeError("未知的 macOS 集成命令")
            }
        } catch {
            fputs(error.localizedDescription + "\n", stderr)
            exit(EXIT_FAILURE)
        }
    }
}
