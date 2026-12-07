import AppKit
import Darwin
import WebKit

@MainActor
final class WebTransfers: NSObject, WKNavigationDelegate, WKUIDelegate, WKDownloadDelegate {
    var origin: URL?
    weak var view: WKWebView?
    var onMainFrameCommit: (() -> Void)?
    private let openInBrowser: (URL) -> Void
    private let downloadsFolder: () throws -> URL
    private struct PendingDownload {
        let directory: URL
        let staging: URL
        let name: String
    }
    private var downloads: [WKDownload: PendingDownload] = [:]

    init(openInBrowser: @escaping (URL) -> Void, downloadsFolder: @escaping () throws -> URL) {
        self.openInBrowser = openInBrowser
        self.downloadsFolder = downloadsFolder
    }

    func isLocal(_ url: URL?) -> Bool {
        guard let origin, let url else { return false }
        return url.scheme == origin.scheme && url.host == origin.host && url.port == origin.port &&
            url.user == nil && url.password == nil
    }

    func isTrusted(_ frame: WKFrameInfo) -> Bool {
        guard let origin else { return false }
        let security = frame.securityOrigin
        return frame.isMainFrame && security.protocol == origin.scheme &&
            security.host == origin.host && security.port == origin.port && isLocal(frame.request.url)
    }

    private func isDownloadURL(_ url: URL?) -> Bool {
        guard let url else { return false }
        if url.scheme == "blob" { return isLocal(URL(string: String(url.absoluteString.dropFirst(5)))) }
        return isLocal(url) && ["/api/comfy_workflow", "/api/export_meta_png", "/api/img"].contains(url.path)
    }

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction,
                 decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        if action.shouldPerformDownload {
            decisionHandler(isTrusted(action.sourceFrame) && isDownloadURL(action.request.url) ? .download : .cancel)
        } else if action.targetFrame == nil {
            decisionHandler(browserURL(for: action) != nil ? .allow : .cancel)
        } else if isLocal(action.request.url) ||
                    (action.targetFrame?.isMainFrame == false &&
                     ["about:blank", "about:srcdoc"].contains(action.request.url?.absoluteString ?? "")) {
            decisionHandler(.allow)
        } else {
            if action.navigationType == .linkActivated, action.targetFrame?.isMainFrame == true,
               let url = browserURL(for: action) {
                openInBrowser(url)
            }
            decisionHandler(.cancel)
        }
    }

    private func browserURL(for action: WKNavigationAction) -> URL? {
        guard isTrusted(action.sourceFrame), action.request.httpMethod == "GET",
              let url = action.request.url, let scheme = url.scheme, ["http", "https"].contains(scheme),
              url.host != nil, url.user == nil, url.password == nil else { return nil }
        return url
    }

    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for action: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? {
        if let url = browserURL(for: action) { openInBrowser(url) }
        return nil
    }

    func webView(_ webView: WKWebView, didCommit navigation: WKNavigation!) {
        if webView === view { onMainFrameCommit?() }
    }

    func webView(_ webView: WKWebView, decidePolicyFor response: WKNavigationResponse,
                 decisionHandler: @escaping (WKNavigationResponsePolicy) -> Void) {
        if response.isForMainFrame, let http = response.response as? HTTPURLResponse,
           (http.value(forHTTPHeaderField: "Content-Disposition") ?? "").lowercased().hasPrefix("attachment") {
            decisionHandler(isDownloadURL(http.url) ? .download : .cancel)
        } else {
            decisionHandler(!response.isForMainFrame || isLocal(response.response.url) ? .allow : .cancel)
        }
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) {
        download.delegate = self
    }

    func webView(_ webView: WKWebView, navigationResponse: WKNavigationResponse, didBecome download: WKDownload) {
        download.delegate = self
    }

    func download(_ download: WKDownload, willPerformHTTPRedirection response: HTTPURLResponse,
                  newRequest request: URLRequest, decisionHandler: @escaping (WKDownload.RedirectPolicy) -> Void) {
        decisionHandler(isDownloadURL(request.url) ? .allow : .cancel)
    }

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse,
                  suggestedFilename: String, completionHandler: @escaping (URL?) -> Void) {
        let successful = (response as? HTTPURLResponse).map { (200..<300).contains($0.statusCode) } ?? true
        guard isDownloadURL(response.url), successful else {
            showToast("下载失败：文件无法读取。", kind: "err")
            completionHandler(nil)
            return
        }
        do {
            let folder = try downloadsFolder()
            let directory = folder.appendingPathComponent(".kokomi-download-" + UUID().uuidString, isDirectory: true)
            try FileManager.default.createDirectory(at: directory, withIntermediateDirectories: false,
                                                    attributes: [.posixPermissions: 0o700])
            let staging = directory.appendingPathComponent("transfer")
            downloads[download] = PendingDownload(directory: directory, staging: staging,
                                                  name: Self.safeFilename(suggestedFilename))
            completionHandler(staging)
        } catch {
            showToast("下载失败：无法写入下载目录。", kind: "err")
            completionHandler(nil)
        }
    }

    static func safeFilename(_ suggested: String) -> String {
        let forbidden = CharacterSet.controlCharacters.union(CharacterSet(charactersIn: "/\\:"))
        let name = suggested.components(separatedBy: forbidden).joined(separator: "_")
            .trimmingCharacters(in: .whitespacesAndNewlines.union(CharacterSet(charactersIn: ".")))
        let ext = (name as NSString).pathExtension
        let suffix = ext.isEmpty ? "" : "." + String(ext.prefix(16))
        var stem = ext.isEmpty ? name : (name as NSString).deletingPathExtension
        while stem.utf8.count + suffix.utf8.count > 230 { stem.removeLast() }
        return (stem.isEmpty ? "download" : stem) + suffix
    }

    func downloadDidFinish(_ download: WKDownload) {
        guard let pending = downloads.removeValue(forKey: download) else { return }
        defer { try? FileManager.default.removeItem(at: pending.directory) }
        let folder = pending.directory.deletingLastPathComponent()
        let stem = (pending.name as NSString).deletingPathExtension
        let ext = (pending.name as NSString).pathExtension
        for index in 0..<10000 {
            let name = index == 0 ? pending.name : stem + " (\(index))" + (ext.isEmpty ? "" : "." + ext)
            let destination = folder.appendingPathComponent(name)
            if renamex_np(pending.staging.path, destination.path, UInt32(RENAME_EXCL)) == 0 {
                showToast("已保存到下载目录：\(name)", kind: "ok")
                return
            }
            if errno != EEXIST { break }
        }
        showToast("下载失败：无法保存文件。", kind: "err")
    }

    func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
        if let pending = downloads.removeValue(forKey: download) {
            try? FileManager.default.removeItem(at: pending.directory)
        }
        showToast("下载失败：文件传输未完成。", kind: "err")
    }

    func discardPartialDownloads() {
        for (download, pending) in downloads {
            download.delegate = nil
            download.cancel()
            try? FileManager.default.removeItem(at: pending.directory)
        }
        downloads.removeAll()
    }

    func showToast(_ message: String, kind: String) {
        guard let view, isLocal(view.url) else { return }
        view.callAsyncJavaScript("if (typeof toast === 'function') toast(message, kind);",
                                 arguments: ["message": message, "kind": kind], in: nil, in: .page) { _ in }
    }
}
