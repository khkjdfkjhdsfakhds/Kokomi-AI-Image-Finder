import AppKit

let arguments = CommandLine.arguments
let pasteboard = NSPasteboard(name: .init(arguments[1]))
if arguments.count == 3 && arguments[2] == "--release" {
    pasteboard.releaseGlobally()
    exit(EXIT_SUCCESS)
}
guard let item = pasteboard.pasteboardItems?.first,
      item.types.contains(.fileURL),
      let data = item.data(forType: .png),
      let bitmap = NSBitmapImageRep(data: data),
      let urls = pasteboard.readObjects(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]),
      let url = urls.first as? URL else {
    fputs("The macOS pasteboard item did not return a Finder-compatible URL and decodable public.png\n", stderr)
    exit(EXIT_FAILURE)
}
try data.write(to: URL(fileURLWithPath: arguments[2]))
let info = ["path": url.path, "width": String(bitmap.pixelsWide), "height": String(bitmap.pixelsHigh),
            "types": item.types.map(\.rawValue).joined(separator: ",")]
FileHandle.standardOutput.write(try JSONSerialization.data(withJSONObject: info))
