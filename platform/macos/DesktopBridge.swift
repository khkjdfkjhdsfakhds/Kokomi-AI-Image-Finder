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
        app.activate()
    }
    let response = panel.runModal()
    try writeJSON(["paths": response == .OK ? panel.urls.map(\.path) : [],
                   "verifiedCancelled": verifyCancellation && response == .cancel])
}

func copyFile(_ original: String, png: String) throws {
    let url = URL(fileURLWithPath: original)
    let data = try Data(contentsOf: URL(fileURLWithPath: png))
    let item = NSPasteboardItem()
    guard item.setString(url.absoluteString, forType: .fileURL),
          item.setData(data, forType: .png) else {
        throw BridgeError("无法准备文件和 PNG 剪贴板数据")
    }
    let name = ProcessInfo.processInfo.environment["KOKOMI_PASTEBOARD_NAME"]
    let pasteboard = name.map { NSPasteboard(name: .init($0)) } ?? .general
    pasteboard.clearContents()
    guard pasteboard.writeObjects([item]) else { throw BridgeError("macOS 剪贴板写入失败") }
}


@main
enum DesktopBridge {
    @MainActor
    static func main() {
        do {
            let args = CommandLine.arguments
            switch args.dropFirst().first {
            case "pick" where args.count == 5:
                try pick(args[2], initialDirectory: args[3], title: args[4])
            case "copy" where args.count == 4:
                try copyFile(args[2], png: args[3])
            default:
                throw BridgeError("未知的 macOS 集成命令")
            }
        } catch {
            fputs(error.localizedDescription + "\n", stderr)
            exit(EXIT_FAILURE)
        }
    }
}
