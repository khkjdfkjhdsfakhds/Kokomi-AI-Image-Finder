import CoreGraphics
import Foundation

guard CommandLine.arguments.count >= 2,
      let targetPid = Int32(CommandLine.arguments[1]) else {
    fputs("Usage: WindowCheck <pid> [minWidth] [minHeight]\n", stderr)
    exit(EXIT_FAILURE)
}
let minWidth = CommandLine.arguments.count >= 3 ? (Double(CommandLine.arguments[2]) ?? 400) : 400
let minHeight = CommandLine.arguments.count >= 4 ? (Double(CommandLine.arguments[3]) ?? 300) : 300

let options: CGWindowListOption = [.optionOnScreenOnly, .excludeDesktopElements]
guard let list = CGWindowListCopyWindowInfo(options, kCGNullWindowID) as? [[String: Any]] else {
    fputs("CGWindowListCopyWindowInfo returned nil\n", stderr)
    exit(EXIT_FAILURE)
}

var matches: [[String: Any]] = []
for win in list {
    guard let pid = (win[kCGWindowOwnerPID as String] as? NSNumber)?.int32Value, pid == targetPid else { continue }
    let layer = (win[kCGWindowLayer as String] as? NSNumber)?.intValue ?? -1
    guard layer == 0,
          let bounds = win[kCGWindowBounds as String] as? [String: Any],
          let width = (bounds["Width"] as? NSNumber)?.doubleValue,
          let height = (bounds["Height"] as? NSNumber)?.doubleValue else { continue }
    if width >= minWidth && height >= minHeight {
        matches.append([
            "layer": layer,
            "width": width,
            "height": height,
            "name": win[kCGWindowName as String] as? String ?? "",
        ])
    }
}

guard !matches.isEmpty else {
    exit(EXIT_FAILURE)
}
let data = try JSONSerialization.data(withJSONObject: matches)
FileHandle.standardOutput.write(data)
