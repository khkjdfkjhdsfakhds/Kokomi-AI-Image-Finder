import AppKit
import Darwin

@MainActor
final class MenuBarHost: NSObject, NSApplicationDelegate {
    private let backend = Process()
    private let stdout = Pipe()
    private let statusMenu = NSMenu()
    private var statusItem: NSStatusItem?
    private var webItem: NSMenuItem?
    private var quitItem: NSMenuItem?
    private var signals: [DispatchSourceSignal] = []
    private var output = ""
    private var webURL: URL?
    private var dataFolder: URL?
    private var openOnReady = true
    private var terminationPending = false

    func applicationDidFinishLaunching(_ notification: Notification) {
        let arguments = Array(CommandLine.arguments.dropFirst())
        openOnReady = !arguments.contains("--no-browser")
        let override = arguments.last { $0.hasPrefix("--data-dir=") }.map { String($0.dropFirst(11)) }
        let home = ProcessInfo.processInfo.environment["HOME"].map { URL(fileURLWithPath: $0, isDirectory: true) }
            ?? FileManager.default.homeDirectoryForCurrentUser
        dataFolder = override.map { URL(fileURLWithPath: $0, isDirectory: true).standardizedFileURL }
            ?? home.appendingPathComponent("Library/Application Support/Kokomi-AI-Image-Finder", isDirectory: true)

        installMenu()
        for number in [SIGTERM, SIGINT] {
            signal(number, SIG_IGN)
            let source = DispatchSource.makeSignalSource(signal: number, queue: .main)
            source.setEventHandler { [weak self] in
                guard let self, let quitItem = self.quitItem else { return }
                self.statusMenu.performActionForItem(at: self.statusMenu.index(of: quitItem))
            }
            source.resume()
            signals.append(source)
        }

        guard let resources = Bundle.main.resourceURL else { NSApp.terminate(nil); return }
        backend.executableURL = resources.appendingPathComponent("Backend/Kokomi.Backend")
        backend.arguments = arguments + ["--no-browser"]
        backend.standardOutput = stdout
        backend.standardError = FileHandle.standardError
        stdout.fileHandleForReading.readabilityHandler = { [weak self] handle in
            let chunk = handle.availableData
            if chunk.isEmpty { handle.readabilityHandler = nil; return }
            DispatchQueue.main.async { self?.receivedOutput(chunk) }
        }
        backend.terminationHandler = { [weak self] exited in
            DispatchQueue.main.async { self?.backendDidExit(status: exited.terminationStatus) }
        }
        do { try backend.run() }
        catch {
            NSLog("Kokomi 后端启动失败 (%@)", String(describing: type(of: error)))
            if openOnReady {
                let alert = NSAlert()
                alert.messageText = "检索器后台无法启动"
                alert.informativeText = "请重新解压应用后再试。"
                alert.runModal()
            }
            NSApp.terminate(nil)
        }
    }

    private func installMenu() {
        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.button?.image = NSImage(systemSymbolName: "photo.on.rectangle", accessibilityDescription: "扣扣米原图检索器")
        item.button?.toolTip = "扣扣米原图检索器 · 正在启动"
        item.menu = statusMenu
        statusItem = item
        webItem = addMenuItem("打开网页界面 / Open Web UI", action: #selector(openWeb))
        webItem?.isEnabled = false
        addMenuItem("打开数据目录 / Open Data Folder", action: #selector(openData))
        statusMenu.addItem(.separator())
        quitItem = addMenuItem("退出程序 / Quit", action: #selector(quit))
    }

    @discardableResult
    private func addMenuItem(_ title: String, action: Selector) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: "")
        item.target = self
        statusMenu.addItem(item)
        return item
    }

    private func receivedOutput(_ chunk: Data) {
        guard webURL == nil else { return }
        output += String(decoding: chunk, as: UTF8.self)
        while let end = output.firstIndex(of: "\n") {
            let line = output[..<end].trimmingCharacters(in: .whitespacesAndNewlines)
            output.removeSubrange(...end)
            guard let url = URL(string: line), url.scheme == "http", url.host == "127.0.0.1",
                  let port = url.port, (1...65535).contains(port) else { continue }
            webURL = url
            webItem?.isEnabled = true
            statusItem?.button?.toolTip = "扣扣米原图检索器 · 运行中"
            if openOnReady { openWeb() }
            return
        }
    }

    @objc private func openWeb() {
        if let url = webURL { NSWorkspace.shared.open(url) }
    }

    @objc private func openData() {
        guard let folder = dataFolder, FileManager.default.fileExists(atPath: folder.path) else { return }
        NSWorkspace.shared.open(folder)
    }

    @objc private func quit() { NSApp.terminate(nil) }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        openWeb()
        return false
    }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        if !backend.isRunning { return .terminateNow }
        if terminationPending { return .terminateCancel }
        terminationPending = true
        backend.terminate()
        DispatchQueue.main.asyncAfter(deadline: .now() + 12) { [weak self] in
            if let self, self.backend.isRunning { kill(self.backend.processIdentifier, SIGKILL) }
        }
        return .terminateCancel
    }

    private func backendDidExit(status: Int32) {
        stdout.fileHandleForReading.readabilityHandler = nil
        let remaining = stdout.fileHandleForReading.readDataToEndOfFile()
        if !remaining.isEmpty { receivedOutput(remaining) }
        if terminationPending || status == 0 {
            // A healthy existing instance serves the URL when this launch is a duplicate.
            DispatchQueue.main.async { NSApp.terminate(nil) }
        } else {
            NSLog("Kokomi 后端退出（%d）", status)
            if openOnReady {
                let alert = NSAlert()
                alert.messageText = "检索器后台已退出"
                alert.informativeText = "可以在数据目录中查看运行日志。"
                alert.runModal()
            }
            NSApp.terminate(nil)
        }
    }
}

@main
struct KokomiMenu {
    @MainActor
    static func main() {
        let app = NSApplication.shared
        app.setActivationPolicy(.accessory)
        let host = MenuBarHost()
        app.delegate = host
        withExtendedLifetime(host) { app.run() }
    }
}
