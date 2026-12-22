import AppKit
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
            default:
                throw BridgeError("未知的 macOS 集成命令")
            }
        } catch {
            fputs(error.localizedDescription + "\n", stderr)
            exit(EXIT_FAILURE)
        }
    }
}
