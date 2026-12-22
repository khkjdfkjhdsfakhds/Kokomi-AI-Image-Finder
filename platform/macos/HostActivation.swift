import CoreFoundation
import Darwin
import Foundation

/// A local Mach message port for the one desktop host using a Data Directory.
/// The disk identity keeps symlink and case aliases in the same instance.
@MainActor
final class HostActivation {
    enum Action {
        case reopen
        case pairAsk
    }

    private let onAction: (Action) -> Void
    private var port: CFMessagePort?

    private init(onAction: @escaping (Action) -> Void) {
        self.onAction = onAction
    }

    deinit {
        if let port { CFMessagePortInvalidate(port) }
    }

    static func claim(directory: URL, onAction: @escaping (Action) -> Void) throws -> HostActivation? {
        let attributes = try FileManager.default.attributesOfItem(atPath: directory.path)
        guard attributes[.type] as? FileAttributeType == .typeDirectory,
              let device = attributes[.systemNumber] as? NSNumber,
              let inode = attributes[.systemFileNumber] as? NSNumber else {
            throw CocoaError(.fileReadUnknown)
        }
        let name = "io.kokomi.host.\(getuid()).\(device).\(inode)" as CFString
        let instance = HostActivation(onAction: onAction)
        var context = CFMessagePortContext(version: 0, info: Unmanaged.passUnretained(instance).toOpaque(),
                                           retain: nil, release: nil, copyDescription: nil)
        if let local = CFMessagePortCreateLocal(nil, name, { _, message, _, info in
            if let info {
                if message == 1 {
                    MainActor.assumeIsolated {
                        Unmanaged<HostActivation>.fromOpaque(info).takeUnretainedValue().onAction(.reopen)
                    }
                } else if message == 2 {
                    MainActor.assumeIsolated {
                        Unmanaged<HostActivation>.fromOpaque(info).takeUnretainedValue().onAction(.pairAsk)
                    }
                }
            }
            return nil
        }, &context, nil) {
            instance.port = local
            guard let source = CFMessagePortCreateRunLoopSource(nil, local, 0) else {
                throw CocoaError(.featureUnsupported)
            }
            CFRunLoopAddSource(CFRunLoopGetMain(), source, .commonModes)
            return instance
        }

        if let existing = CFMessagePortCreateRemote(nil, name),
           CFMessagePortSendRequest(existing, 1, nil, 2, 0, nil, nil) == kCFMessagePortSuccess {
            return nil
        }
        throw CocoaError(.fileLocking)
    }
}
