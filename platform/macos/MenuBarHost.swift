import AppKit
import Darwin
import WebKit

@MainActor
final class MenuBarHost: NSObject, NSApplicationDelegate, NSWindowDelegate, NSMenuDelegate {
    private let backend = Process()
    private let stdout = Pipe()
    private let statusMenu = NSMenu()
    private var statusItem: NSStatusItem?
    private var webItem: NSMenuItem?
    private var autoStartItem: NSMenuItem?
    private var autoStartBusy = false
    private lazy var loopbackSession: URLSession = {
        let config = URLSessionConfiguration.ephemeral
        config.connectionProxyDictionary = [:]
        config.timeoutIntervalForRequest = 5
        config.timeoutIntervalForResource = 5
        return URLSession(configuration: config)
    }()
    private var signals: [DispatchSourceSignal] = []
    private var output = ""
    private var webURL: URL?
    private var dataFolder: URL?
    private var activation: HostActivation?
    private var window: NSWindow?
    private var webView: WKWebView?
    private var transfers: WebTransfers?
    private weak var gridDrag: GridFileDrag?
    private var openOnReady = true
    private var pendingPairAsk = false
    private var terminationPending = false
    private let background = ProcessInfo.processInfo.environment["KOKOMI_DESKTOP_BACKGROUND"] == "1"
#if KOKOMI_HOST_TESTING
    private var testDriver: HostTestDriver?
#endif

    func applicationDidFinishLaunching(_ notification: Notification) {
        let arguments = CommandLine.arguments.dropFirst().map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
        openOnReady = !arguments.contains {
            let arg = $0.lowercased()
            return arg == "--no-browser" || arg == "--autostart"
        }
        let override = arguments.last { $0.lowercased().hasPrefix("--data-dir=") && $0.count > 11 }
            .map { String($0.dropFirst(11)) }
        let home = ProcessInfo.processInfo.environment["HOME"].map { URL(fileURLWithPath: $0, isDirectory: true) }
            ?? FileManager.default.homeDirectoryForCurrentUser
        let requestedFolder = override.map { URL(fileURLWithPath: $0, isDirectory: true).standardizedFileURL }
            ?? home.appendingPathComponent("Library/Application Support/Kokomi-AI-Image-Finder", isDirectory: true)
        let folder: URL
        do {
            folder = try prepareDataFolder(requestedFolder)
            activation = try HostActivation.claim(directory: folder) { [weak self] action in
                switch action {
                case .reopen: self?.showWindow()
                case .pairAsk: self?.showPairAskWindow()
                }
            }
            guard activation != nil else { NSApp.terminate(nil); return }
        } catch {
            stopWithAlert("无法打开数据目录", detail: "请检查目录和权限，或等待现有的检索器退出后重试。")
            return
        }
        dataFolder = folder

        installMenus()
#if KOKOMI_HOST_TESTING
        testDriver = HostTestDriver(arguments: arguments, home: home, data: folder, statusMenu: statusMenu)
        if arguments.contains("--host-test") && testDriver == nil { NSApp.terminate(nil); return }
#endif
        if openOnReady { showWindow() }
        for number in [SIGTERM, SIGINT] {
            signal(number, SIG_IGN)
            let source = DispatchSource.makeSignalSource(signal: number, queue: .main)
            source.setEventHandler { [weak self] in self?.quit() }
            source.resume()
            signals.append(source)
        }

        guard let resources = Bundle.main.resourceURL else { NSApp.terminate(nil); return }
        backend.executableURL = resources.appendingPathComponent("Backend/Kokomi.Backend")
        backend.arguments = arguments + ["--no-browser", "--desktop-host"]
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
            stopWithAlert("检索器后台无法启动", detail: "请重新解压应用后再试。")
        }
    }

    private func prepareDataFolder(_ requested: URL) throws -> URL {
        let files = FileManager.default
        var ancestor = requested
        while !files.fileExists(atPath: ancestor.path) {
            ancestor.deleteLastPathComponent()
        }
        var folder = ancestor.resolvingSymlinksInPath()
        for component in requested.pathComponents.dropFirst(ancestor.pathComponents.count) {
            folder.appendPathComponent(component, isDirectory: true)
        }
        guard !folder.pathComponents.contains(where: { $0.lowercased().hasSuffix(".app") }) else {
            throw CocoaError(.fileWriteInvalidFileName)
        }
        try files.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        return folder
    }

    private func installMenus() {
        let mainMenu = NSMenu()
        func menu(_ title: String) -> NSMenu {
            let root = NSMenuItem()
            let submenu = NSMenu(title: title)
            root.submenu = submenu
            mainMenu.addItem(root)
            return submenu
        }

        let appMenu = menu("扣扣米原图检索器")
        appMenu.addItem(withTitle: "隐藏扣扣米原图检索器", action: #selector(NSApplication.hide(_:)), keyEquivalent: "h")
        appMenu.addItem(.separator())
        appMenu.addItem(withTitle: "退出扣扣米原图检索器", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")

        let edit = menu("编辑")
        edit.addItem(withTitle: "撤销", action: Selector(("undo:")), keyEquivalent: "z")
        let redo = edit.addItem(withTitle: "重做", action: Selector(("redo:")), keyEquivalent: "z")
        redo.keyEquivalentModifierMask = [.command, .shift]
        edit.addItem(.separator())
        edit.addItem(withTitle: "剪切", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        edit.addItem(withTitle: "复制", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        edit.addItem(withTitle: "粘贴", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        edit.addItem(withTitle: "全选", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a")

        let view = menu("显示")
        addMenuItem("重新载入", action: #selector(reload), to: view, key: "r")
        view.addItem(withTitle: "进入全屏", action: #selector(NSWindow.toggleFullScreen(_:)), keyEquivalent: "f")
            .keyEquivalentModifierMask = [.command, .control]

        let windows = menu("窗口")
        windows.addItem(withTitle: "关闭窗口", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        windows.addItem(withTitle: "最小化", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        windows.addItem(withTitle: "缩放", action: #selector(NSWindow.performZoom(_:)), keyEquivalent: "")
        NSApp.mainMenu = mainMenu
        NSApp.windowsMenu = windows

        let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.squareLength)
        item.button?.image = NSImage(systemSymbolName: "photo.on.rectangle", accessibilityDescription: "扣扣米原图检索器")
        item.button?.toolTip = "扣扣米原图检索器 · 正在启动"
        statusMenu.autoenablesItems = false
        statusMenu.delegate = self
        item.menu = statusMenu
        statusItem = item
        addMenuItem("显示主窗口 / Show Main Window", action: #selector(showWindow), to: statusMenu)
        webItem = addMenuItem("在浏览器中打开 / Open in Browser", action: #selector(openWeb), to: statusMenu)
        webItem?.isEnabled = false
        addMenuItem("打开数据目录 / Open Data Folder", action: #selector(openData), to: statusMenu)
        statusMenu.addItem(.separator())
        autoStartItem = addMenuItem("开机自动启动 / Launch at Login", action: #selector(toggleAutoStart), to: statusMenu)
        autoStartItem?.isEnabled = false
        statusMenu.addItem(.separator())
        addMenuItem("退出程序 / Quit", action: #selector(quit), to: statusMenu)
    }

    @discardableResult
    private func addMenuItem(_ title: String, action: Selector, to menu: NSMenu, key: String = "") -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: key)
        item.target = self
        menu.addItem(item)
        return item
    }

    private var frameFile: URL? { dataFolder?.appendingPathComponent("window-frame") }

    private func makeWindow() -> NSWindow {
        let configuration = WKWebViewConfiguration()
#if KOKOMI_HOST_TESTING
        if testDriver != nil { configuration.websiteDataStore = .nonPersistent() }
#endif
        configuration.preferences.javaScriptCanOpenWindowsAutomatically = true
        let transfers = WebTransfers(openInBrowser: { [weak self] in self?.openInBrowser($0) }) { [weak self] in
#if KOKOMI_HOST_TESTING
            if let testDriver = self?.testDriver { return testDriver.downloadsFolder }
#endif
            return try FileManager.default.url(for: .downloadsDirectory, in: .userDomainMask,
                                               appropriateFor: nil, create: true)
        }
        configuration.userContentController.addUserScript(WKUserScript(
            source: "window.kokomiDesktop = true;", injectionTime: .atDocumentStart, forMainFrameOnly: true))
        let page = WKWebView(frame: .zero, configuration: configuration)
        transfers.origin = webURL
        transfers.view = page
        page.navigationDelegate = transfers
        page.uiDelegate = transfers
        self.transfers = transfers
        let themeColor = NSColor(srgbRed: 19 / 255, green: 21 / 255, blue: 44 / 255, alpha: 1)
        page.underPageBackgroundColor = themeColor
        let window = GridDragWindow(contentRect: NSRect(x: 0, y: 0, width: 1150, height: 760),
                                   styleMask: [.titled, .closable, .miniaturizable, .resizable],
                                   backing: .buffered, defer: false)
        if let dataFolder {
            let gridDrag = GridFileDrag(transfers: transfers, data: dataFolder)
            self.gridDrag = gridDrag
            transfers.onMainFrameCommit = { [weak gridDrag] in gridDrag?.resetPageSession() }
            configuration.userContentController.add(gridDrag, name: GridFileDrag.messageName)
            configuration.userContentController.add(gridDrag, name: GridFileDrag.cancelMessageName)
            window.observeMouse = { [weak gridDrag] event in gridDrag?.observeMouse(event) }
#if KOKOMI_HOST_TESTING
            if let testDriver {
                testDriver.observeMouse = window.observeMouse
                testDriver.gridDrag = gridDrag
                gridDrag.observeSession = { [weak testDriver] pasteboard in testDriver?.recordDrag(pasteboard) }
            }
#endif
        }
        window.title = Bundle.main.object(forInfoDictionaryKey: "CFBundleDisplayName") as? String ?? "Kokomi AI Image Finder"
        window.identifier = NSUserInterfaceItemIdentifier("KokomiMainWindow")
        window.isReleasedWhenClosed = false
        window.isRestorable = false
        window.contentMinSize = NSSize(width: 480, height: 320)
        window.backgroundColor = themeColor
        window.contentView = page
        window.initialFirstResponder = page
        window.delegate = self
        window.center()
        if let frameFile, let text = try? String(contentsOf: frameFile, encoding: .utf8) {
            let frame = NSRectFromString(text)
            if [frame.minX, frame.minY, frame.width, frame.height].allSatisfy({ $0.isFinite }),
               frame.width >= window.minSize.width, frame.height >= window.minSize.height,
               let screen = NSScreen.screens.first(where: { $0.visibleFrame.intersects(frame) }) {
                window.setFrame(window.constrainFrameRect(frame, to: screen), display: false)
            }
        }
        if let webURL {
            let initialURL = pendingPairAsk ? pairAskURL(from: webURL) : webURL
            pendingPairAsk = false
            page.load(URLRequest(url: initialURL))
        }
        webView = page
#if KOKOMI_HOST_TESTING
        testDriver?.window = window
        testDriver?.webView = page
#endif
        return window
    }

    private func saveWindowFrame() {
        guard let window, let frameFile, !window.styleMask.contains(.fullScreen) else { return }
        try? NSStringFromRect(window.frame).write(to: frameFile, atomically: true, encoding: .utf8)
    }

    private func pairAskURL(from base: URL) -> URL {
        var comps = URLComponents(url: base, resolvingAgainstBaseURL: false)
        comps?.path = "/"
        comps?.queryItems = [URLQueryItem(name: "lan", value: "ask")]
        return comps?.url ?? base
    }

    @objc private func showPairAskWindow() {
        guard !terminationPending else { return }
#if KOKOMI_HOST_TESTING
        testDriver?.recordPairAskActivation()
#endif
        let wasCold = (window == nil)
        if wasCold {
            pendingPairAsk = true
        }
        showWindow()
        guard !wasCold else { return }
        if let webView {
            if let base = webURL {
                let curPath = webView.url?.path ?? ""
                if webView.url == nil || (curPath != "/" && !curPath.isEmpty) {
                    webView.load(URLRequest(url: pairAskURL(from: base)))
                } else {
                    webView.evaluateJavaScript(
                        "if (typeof window.openPairAskIfRecent === 'function') { window.openPairAskIfRecent(); } else { window.dispatchEvent(new CustomEvent('kokomi:pair-ask')); }",
                        completionHandler: nil)
                }
            } else {
                pendingPairAsk = true
            }
        }
    }

    @objc private func showWindow() {
        guard !terminationPending else { return }
        let mainWindow = window ?? makeWindow()
        window = mainWindow
        if mainWindow.isMiniaturized { mainWindow.deminiaturize(nil) }
        NSApp.unhideWithoutActivation()
        if background {
            mainWindow.orderFrontRegardless()
        } else {
            mainWindow.makeKeyAndOrderFront(nil)
            NSApp.activate()
        }
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        saveWindowFrame()
        sender.orderOut(nil)
        return false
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
            transfers?.origin = url
            webItem?.isEnabled = true
            autoStartItem?.isEnabled = true
            refreshAutoStartState()
            statusItem?.button?.toolTip = "扣扣米原图检索器 · 运行中"
            if let webView {
                let targetURL = pendingPairAsk ? pairAskURL(from: url) : url
                pendingPairAsk = false
                webView.load(URLRequest(url: targetURL))
            }
            return
        }
    }

    @objc private func reload() {
        gridDrag?.resetPageSession()
        webView?.reload()
    }

    @objc private func openWeb() {
        if let url = webURL { openInBrowser(url) }
    }

    private func openInBrowser(_ url: URL) {
#if KOKOMI_HOST_TESTING
        if let testDriver { testDriver.interceptBrowser(url); return }
#endif
        openInWorkspace(url)
    }

    @objc private func openData() {
        guard let folder = dataFolder, FileManager.default.fileExists(atPath: folder.path) else { return }
        openInWorkspace(folder)
    }

    func menuWillOpen(_ menu: NSMenu) {
        if menu === statusMenu { refreshAutoStartState() }
    }

    private func refreshAutoStartState() {
        guard let base = webURL else { return }
        let endpoint = base.appendingPathComponent("api/autostart")
        let task = loopbackSession.dataTask(with: endpoint) { [weak self] data, _, _ in
            guard let data,
                  let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any],
                  let enabled = obj["enabled"] as? Bool else { return }
            DispatchQueue.main.async {
                self?.autoStartItem?.state = enabled ? .on : .off
            }
        }
        task.resume()
    }

    @objc private func toggleAutoStart() {
        guard let base = webURL, !autoStartBusy else { return }
        let want = autoStartItem?.state != .on
        autoStartBusy = true
        autoStartItem?.isEnabled = false
        var req = URLRequest(url: base.appendingPathComponent("api/autostart"))
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.httpBody = try? JSONSerialization.data(withJSONObject: ["enabled": want])
        let task = loopbackSession.dataTask(with: req) { [weak self] data, _, error in
            DispatchQueue.main.async {
                guard let self else { return }
                self.autoStartBusy = false
                self.autoStartItem?.isEnabled = true
                if let error {
                    NSLog("Kokomi 开机自动启动切换失败: %@", error.localizedDescription)
                    return
                }
                guard let data,
                      let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
                if let enabled = obj["enabled"] as? Bool {
                    self.autoStartItem?.state = enabled ? .on : .off
                }
                if let errMsg = obj["error"] as? String, !errMsg.isEmpty {
                    NSLog("Kokomi 开机自动启动提示: %@", errMsg)
                    if !self.background {
                        let alert = NSAlert()
                        alert.messageText = "无法修改开机自动启动"
                        alert.informativeText = errMsg
                        alert.runModal()
                    }
                }
            }
        }
        task.resume()
    }

    private func openInWorkspace(_ url: URL) {
        let config = NSWorkspace.OpenConfiguration()
        config.activates = !background
        NSWorkspace.shared.open(url, configuration: config)
    }

    @objc private func quit() { NSApp.terminate(nil) }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        showWindow()
        return false
    }

    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { false }

    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        saveWindowFrame()
        if !backend.isRunning { return .terminateNow }
        if terminationPending { return .terminateCancel }
        terminationPending = true
        backend.terminate()
        DispatchQueue.main.asyncAfter(deadline: .now() + 12) { [weak self] in
            if let self, self.backend.isRunning { kill(self.backend.processIdentifier, SIGKILL) }
        }
        return .terminateCancel
    }

    func applicationWillTerminate(_ notification: Notification) {
        transfers?.discardPartialDownloads()
    }

    private func backendDidExit(status: Int32) {
        stdout.fileHandleForReading.readabilityHandler = nil
        if terminationPending || status == 0 {
            NSApp.terminate(nil)
        } else {
            NSLog("Kokomi 后端退出（%d）", status)
            stopWithAlert("检索器后台已退出", detail: "可以在数据目录中查看运行日志。")
        }
    }

    private func stopWithAlert(_ message: String, detail: String) {
        if openOnReady && !background {
            let alert = NSAlert()
            alert.messageText = message
            alert.informativeText = detail
            alert.runModal()
        }
        NSApp.terminate(nil)
    }
}

@main
struct KokomiMenu {
    @MainActor
    static func main() {
        let app = NSApplication.shared
        app.setActivationPolicy(.regular)
        let host = MenuBarHost()
        app.delegate = host
        withExtendedLifetime(host) { app.run() }
    }
}
