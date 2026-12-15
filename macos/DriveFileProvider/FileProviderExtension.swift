import FileProvider
import Foundation
import os
import UniformTypeIdentifiers

/// Thin shim: each callback becomes one request to the daemon and the reply is mapped back.
/// There is no sync logic here by design, so the same daemon can later serve other platforms.
final class FileProviderExtension: NSObject, NSFileProviderReplicatedExtension {
    private let domain: NSFileProviderDomain
    private let manager: NSFileProviderManager?
    private static let log = Logger(subsystem: "dev.drivesync.Drive.FileProvider", category: "extension")
    private static let queue = DispatchQueue(label: "dev.drivesync.fileprovider", qos: .userInitiated, attributes: .concurrent)

    required init(domain: NSFileProviderDomain) {
        self.domain = domain
        self.manager = NSFileProviderManager(for: domain)
        super.init()
        Self.log.notice("init domain=\(domain.identifier.rawValue, privacy: .public)")
    }

    func invalidate() {
        Self.log.notice("invalidate domain=\(self.domain.identifier.rawValue, privacy: .public)")
    }

    // MARK: Helpers

    /// Runs blocking daemon work off the callback thread and funnels any failure through the
    /// error mapper, so no callback can leave its completion handler uncalled.
    ///
    /// Every callback logs one line when it starts and one when it ends, at a level that survives in the unified log, so
    /// a callback that never completes shows as a start with no end. `item` is an item identifier, never a path or content.
    private func run(_ name: String, item: String, _ progress: Progress, fail: @escaping (Error) -> Void,
                     _ work: @escaping () throws -> Void) {
        Self.log.notice("\(name, privacy: .public) begin item=\(item, privacy: .public)")
        Self.queue.async {
            if progress.isCancelled {
                Self.log.notice("\(name, privacy: .public) cancelled item=\(item, privacy: .public)")
                fail(NSError(domain: NSCocoaErrorDomain, code: NSUserCancelledError))
                return
            }
            do {
                try work()
                Self.log.notice("\(name, privacy: .public) done item=\(item, privacy: .public)")
            } catch {
                Self.log.error("\(name, privacy: .public) failed item=\(item, privacy: .public): \(String(describing: error), privacy: .public)")
                fail(fileProviderError(from: error))
            }
            progress.completedUnitCount = progress.totalUnitCount
        }
    }

    /// A fetch waits while the daemon downloads the file, and an upload waits while it stages the bytes,
    /// so transfers get far longer than the 30 s the small requests use.
    private static let transferTimeout: TimeInterval = 1800

    private func client(ioTimeout: TimeInterval = 30) throws -> DaemonClient {
        try DaemonClient.fromAppGroup(domain: domain.identifier.rawValue, ioTimeout: ioTimeout)
    }

    private func scratchURL() throws -> URL {
        let directory = (try? manager?.temporaryDirectoryURL()) ?? FileManager.default.temporaryDirectory
        return directory.appendingPathComponent(UUID().uuidString)
    }

    private static func string(_ data: Data) -> String {
        String(decoding: data, as: UTF8.self)
    }

    // MARK: Item

    func item(for identifier: NSFileProviderItemIdentifier,
              request: NSFileProviderRequest,
              completionHandler: @escaping (NSFileProviderItem?, Error?) -> Void) -> Progress {
        let progress = Progress(totalUnitCount: 1)
        if identifier == .trashContainer {
            // The trash is not synced, so the daemon has no such item to look up.
            completionHandler(nil, CocoaError(.featureUnsupported))
            progress.completedUnitCount = 1
            return progress
        }
        run("item", item: identifier.rawValue, progress, fail: { completionHandler(nil, $0) }) {
            var wire = DaemonClient.makeRequest(.stat)
            wire.item = DriveItem.wireID(for: identifier)
            let reply = try self.client().send(wire)
            guard let item = reply.item else { throw DaemonClientError.mismatchedReply }
            completionHandler(DriveItem(item), nil)
        }
        return progress
    }

    func enumerator(for containerItemIdentifier: NSFileProviderItemIdentifier,
                    request: NSFileProviderRequest) throws -> NSFileProviderEnumerator {
        if containerItemIdentifier == .trashContainer {
            throw CocoaError(.featureUnsupported)
        }
        return DriveEnumerator(container: containerItemIdentifier, domain: domain.identifier.rawValue)
    }

    // MARK: Content

    func fetchContents(for itemIdentifier: NSFileProviderItemIdentifier,
                       version requestedVersion: NSFileProviderItemVersion?,
                       request: NSFileProviderRequest,
                       completionHandler: @escaping (URL?, NSFileProviderItem?, Error?) -> Void) -> Progress {
        let progress = Progress(totalUnitCount: 1)
        run("fetchContents", item: itemIdentifier.rawValue, progress, fail: { completionHandler(nil, nil, $0) }) {
            let destination = try self.scratchURL()
            var wire = DaemonClient.makeRequest(.fetch)
            wire.item = DriveItem.wireID(for: itemIdentifier)
            if let requestedVersion {
                wire.baseContentVersion = Self.string(requestedVersion.contentVersion)
            }
            do {
                let reply = try self.client(ioTimeout: Self.transferTimeout).send(wire, download: destination)
                guard let item = reply.item else { throw DaemonClientError.mismatchedReply }
                completionHandler(destination, DriveItem(item), nil)
            } catch {
                try? FileManager.default.removeItem(at: destination)
                throw error
            }
        }
        return progress
    }

    // MARK: Writes

    func createItem(basedOn itemTemplate: NSFileProviderItem,
                    fields: NSFileProviderItemFields,
                    contents url: URL?,
                    options: NSFileProviderCreateItemOptions = [],
                    request: NSFileProviderRequest,
                    completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void) -> Progress {
        let progress = Progress(totalUnitCount: 1)
        run("createItem", item: "parent:" + itemTemplate.parentItemIdentifier.rawValue, progress, fail: { completionHandler(nil, [], false, $0) }) {
            var wire = DaemonClient.makeRequest(.create)
            wire.parent = DriveItem.wireID(for: itemTemplate.parentItemIdentifier)
            wire.name = itemTemplate.filename
            wire.mtime = (itemTemplate.contentModificationDate ?? nil)?.timeIntervalSince1970
            wire.mayExist = options.contains(.mayAlreadyExist)
            if itemTemplate.contentType == .folder {
                wire.kind = .dir
            } else if itemTemplate.contentType == .symbolicLink {
                // Symlinks inside a domain are not modelled yet; refusing is safer than storing
                // a regular file with the link target as its content.
                throw DaemonClientError.remote(WireError(code: .invalid, message: "symlinks are not supported"))
            } else {
                wire.kind = .file
                wire.hasContents = url != nil
            }
            let reply: WireReply
            do {
                reply = try self.client(ioTimeout: Self.transferTimeout).send(wire, upload: wire.kind == .file ? url : nil)
            } catch DaemonClientError.remote(let remote)
                where remote.code == .invalid && wire.kind == .file && url == nil && options.contains(.mayAlreadyExist) {
                // A dataless placeholder the system is re-importing and the daemon has no item for: there is nothing to
                // keep, and answering with no item and no error makes the system remove the placeholder, where an error
                // would leave it failing again at every retry.
                completionHandler(nil, [], false, nil)
                return
            }
            guard let item = reply.item else { throw DaemonClientError.mismatchedReply }
            completionHandler(DriveItem(item), [], false, nil)
        }
        return progress
    }

    func modifyItem(_ item: NSFileProviderItem,
                    baseVersion version: NSFileProviderItemVersion,
                    changedFields: NSFileProviderItemFields,
                    contents newContents: URL?,
                    options: NSFileProviderModifyItemOptions = [],
                    request: NSFileProviderRequest,
                    completionHandler: @escaping (NSFileProviderItem?, NSFileProviderItemFields, Bool, Error?) -> Void) -> Progress {
        let progress = Progress(totalUnitCount: 1)
        run("modifyItem", item: item.itemIdentifier.rawValue, progress, fail: { completionHandler(nil, [], false, $0) }) {
            var wire = DaemonClient.makeRequest(.modify)
            wire.item = DriveItem.wireID(for: item.itemIdentifier)
            wire.baseContentVersion = Self.string(version.contentVersion)
            wire.baseMetaVersion = Self.string(version.metadataVersion)
            wire.contentMtime = (item.contentModificationDate ?? nil)?.timeIntervalSince1970
            var names: [String] = []
            // Where the item is as the system sees it, always sent: when the daemon has dropped the item (another device
            // deleted it) a save for it cannot be answered with "no such item", which makes the system delete the file with
            // the save in it, so the daemon keeps the save as a new file there. "fields" still says what changed.
            wire.name = item.filename
            wire.parent = DriveItem.wireID(for: item.parentItemIdentifier)
            if changedFields.contains(.contents) { names.append("contents") }
            if changedFields.contains(.filename) { names.append("name") }
            if changedFields.contains(.parentItemIdentifier) { names.append("parent") }
            if changedFields.contains(.contentModificationDate) {
                names.append("mtime")
                wire.mtime = (item.contentModificationDate ?? nil)?.timeIntervalSince1970
            }
            if changedFields.contains(.lastUsedDate) {
                names.append("lastUsed")
                wire.lastUsed = (item.lastUsedDate ?? nil)?.timeIntervalSince1970
            }
            wire.fields = names
            let upload = changedFields.contains(.contents) ? newContents : nil
            if changedFields.contains(.contents) && upload == nil {
                // A content change with nothing to read: sending the request would replace the file with an empty one.
                throw DaemonClientError.remote(WireError(code: .invalid, message: "the system gave no content for a content change"))
            }
            let reply = try self.client(ioTimeout: Self.transferTimeout).send(wire, upload: upload)
            guard let updated = reply.item else { throw DaemonClientError.mismatchedReply }
            completionHandler(DriveItem(updated), [], false, nil)
        }
        return progress
    }

    func deleteItem(identifier: NSFileProviderItemIdentifier,
                    baseVersion version: NSFileProviderItemVersion,
                    options: NSFileProviderDeleteItemOptions = [],
                    request: NSFileProviderRequest,
                    completionHandler: @escaping (Error?) -> Void) -> Progress {
        let progress = Progress(totalUnitCount: 1)
        run("deleteItem", item: identifier.rawValue, progress, fail: { completionHandler($0) }) {
            var wire = DaemonClient.makeRequest(.delete)
            wire.item = DriveItem.wireID(for: identifier)
            wire.baseContentVersion = Self.string(version.contentVersion)
            wire.baseMetaVersion = Self.string(version.metadataVersion)
            wire.recursive = options.contains(.recursive)
            do {
                _ = try self.client().send(wire)
            } catch DaemonClientError.remote(let remote) where remote.code == .notFound {
                // Deleting something already gone is success; the system may replay a delete.
            } catch DaemonClientError.remote(let remote) where remote.code == .versionConflict {
                // The delete was for a version the daemon no longer has. Rejecting it makes the system put the item
                // back from the extension's latest metadata instead of deleting content it never saw.
                throw NSFileProviderError(.deletionRejected, userInfo: [NSLocalizedDescriptionKey: remote.message])
            }
            completionHandler(nil)
        }
        return progress
    }
}
