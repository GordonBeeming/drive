import FileProvider
import Foundation
import UniformTypeIdentifiers

/// Adapts a daemon item to what File Provider wants. No decisions live here: every value
/// is copied from the daemon's reply.
final class DriveItem: NSObject, NSFileProviderItem {
    private let wire: WireItem

    init(_ wire: WireItem) {
        self.wire = wire
    }

    static func identifier(forWire id: String) -> NSFileProviderItemIdentifier {
        fileProviderIdentifier(forWire: id)
    }

    static func wireID(for identifier: NSFileProviderItemIdentifier) -> String {
        wireIdentifier(for: identifier)
    }

    var itemIdentifier: NSFileProviderItemIdentifier { Self.identifier(forWire: wire.id) }
    var parentItemIdentifier: NSFileProviderItemIdentifier { Self.identifier(forWire: wire.parent) }
    // File Provider aborts the extension on an empty filename, and the root has none on the wire.
    var filename: String { wire.name.isEmpty ? "Drive" : wire.name }

    var contentType: UTType {
        switch wire.kind {
        case .dir: return .folder
        case .file:
            let ext = (wire.name as NSString).pathExtension
            return UTType(filenameExtension: ext) ?? .data
        }
    }

    var capabilities: NSFileProviderItemCapabilities {
        switch wire.kind {
        case .dir:
            return [.allowsReading, .allowsContentEnumerating, .allowsAddingSubItems,
                    .allowsRenaming, .allowsReparenting, .allowsDeleting]
        case .file:
            return [.allowsReading, .allowsWriting, .allowsRenaming, .allowsReparenting, .allowsDeleting]
        }
    }

    // The system only evicts an item that is uploaded, and an item with a save the daemon has not sent yet is not.
    var isUploaded: Bool { wire.uploaded ?? true }
    var isUploading: Bool { wire.uploaded == false }

    // Never apply this to folders. Doing so would fetch untouched placeholders below them.
    var contentPolicy: NSFileProviderContentPolicy {
        wire.kind == .file && wire.keepDownloaded == true ? .downloadEagerlyAndKeepDownloaded : .downloadLazily
    }

    var documentSize: NSNumber? {
        wire.kind == .file ? NSNumber(value: wire.size) : nil
    }

    var contentModificationDate: Date? { Date(timeIntervalSince1970: wire.mtime) }
    var creationDate: Date? { Date(timeIntervalSince1970: wire.mtime) }

    var itemVersion: NSFileProviderItemVersion {
        NSFileProviderItemVersion(contentVersion: Data(wire.contentVersion.utf8),
                                  metadataVersion: Data(wire.metaVersion.utf8))
    }
}
