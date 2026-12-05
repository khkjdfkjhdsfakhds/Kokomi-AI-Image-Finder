import AppKit
import Foundation
import WebKit

@MainActor
func waitFor(_ view: WKWebView, _ condition: String, _ label: String) async throws {
    let deadline = Date().addingTimeInterval(12)
    repeat {
        if (try? await view.evaluateJavaScript(condition)) as? Bool == true { return }
        try await Task.sleep(for: .milliseconds(75))
    } while Date() < deadline
    throw NSError(domain: "QCE WebKit verification", code: 1, userInfo: [NSLocalizedDescriptionKey: label])
}

@main
struct QceBrowserTest {
    @MainActor
    static func main() async {
        guard CommandLine.arguments.count == 2,
              let origin = URL(string: CommandLine.arguments[1]),
              origin.scheme == "http", origin.host == "127.0.0.1", origin.port != nil else { exit(2) }
        NSApplication.shared.setActivationPolicy(.prohibited)
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        let view = WKWebView(frame: NSRect(x: 0, y: 0, width: 1150, height: 800), configuration: config)
        view.load(URLRequest(url: origin))
        do {
            try await waitFor(view, ##"document.body?.dataset.platform === "macos""##, "macOS UI")
            try await waitFor(view, ##"document.querySelector("#qceTriggerText")?.textContent.includes("运行中")"##, "QCE running status")
            try await waitFor(view, ##"document.querySelector("#btnQceSemiSync")?.offsetWidth > 0 && document.querySelector("#qceSemiSyncText")?.textContent.includes("待补来源: 2 张")"##, "semi-auto incremental sync pill")
            _ = try await view.evaluateJavaScript(##"document.querySelector("#qceTrigger").click()"##)
            try await waitFor(view, ##"document.querySelector("#qcePop").offsetWidth > 0"##, "QCE menu")
            try await waitFor(view, ##"document.querySelector("#btnQceUpdate").offsetWidth > 0 && document.querySelector("#btnQceBackfill").offsetWidth > 0 && document.querySelector("#btnQcePower").offsetWidth === 0"##, "update and backfill available with auto-control off")
            _ = try await view.evaluateJavaScript(##"document.querySelector('#qcePop button[onclick*="openQceSettings"]').click()"##)
            try await waitFor(view, ##"document.querySelector("#qceModal").offsetWidth > 0 && document.querySelector("#qceDirInput").offsetWidth > 0 && document.querySelector("#qceDetect").textContent.includes("launcher-user.sh") && document.querySelector("#grpList").textContent.includes("Synthetic online group") && document.querySelector("#qceIncludeFriends").checked === false"##, "QCE settings and online group")
            _ = try await view.evaluateJavaScript(##"document.querySelector("#qceIncludeFriends").click()"##)
            try await waitFor(view, ##"document.querySelector("#qceFriendsWrap").offsetWidth > 0 && document.querySelector("#friendList").textContent.includes("Synthetic friend") && document.querySelector("#friendList").textContent.includes("覆盖") && document.querySelector("#friendList").textContent.includes("未完整")"##, "opt-in friend list loaded")
            _ = try await view.evaluateJavaScript(##"document.querySelector("#qceModal .modal-foot button").click(); document.querySelector("#btnQceSemiSync").click()"##)
            try await waitFor(view, ##"document.querySelector("#qceTriggerText").textContent.includes("更新中")"##, "QCE export started from semi-auto pill")
            _ = try await view.evaluateJavaScript(##"document.querySelector("#qceTrigger").click()"##)
            try await waitFor(view, ##"document.querySelector("#qceJob").textContent.includes("37%") && document.querySelector("#btnQceCancel").offsetWidth > 0"##, "QCE shows live progress and cancel")
            _ = try await view.evaluateJavaScript(##"document.querySelector("#btnQceCancel").click()"##)
            try await waitFor(view, ##"document.querySelector("#syncHint").textContent.includes("已取消")"##, "QCE cancel feedback")
            print("PASS WebKit QCE status, semi-auto pill, settings, friend opt-in, online update, live progress, and cancellation")
        } catch {
            FileHandle.standardError.write(Data("QCE UI failed: \(error.localizedDescription)\n".utf8))
            exit(1)
        }
    }
}
