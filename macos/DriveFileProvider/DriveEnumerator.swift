import FileProvider
import Foundation
import os

/// Serves one container (the root, a folder, or the working set).
///
/// Folder enumeration pages through the daemon's `list`. Change tracking goes through
/// `changes`, keyed by an opaque anchor the daemon owns; the working set is the one place the
/// system relies on for changes to anything already materialised.
final class DriveEnumerator: NSObject, NSFileProviderEnumerator {
    private let container: NSFileProviderItemIdentifier
    private let domain: String
    private let pageSize = 500
    private static let log = Logger(subsystem: "dev.drivesync.Drive.FileProvider", category: "enumerator")
    private static let queue = DispatchQueue(label: "dev.drivesync.enumerator", qos: .userInitiated, attributes: .concurrent)

    init(container: NSFileProviderItemIdentifier, domain: String) {
        self.container = container
        self.domain = domain
    }

    func invalidate() {
        Self.log.notice("enumerator invalidate container=\(self.container.rawValue, privacy: .public)")
    }

    private var isWorkingSet: Bool { container == .workingSet }

    func enumerateItems(for observer: NSFileProviderEnumerationObserver, startingAt page: NSFileProviderPage) {
        let container = container
        let workingSet = isWorkingSet
        let pageSize = pageSize
        let domain = domain
        Self.log.notice("enumerateItems begin container=\(container.rawValue, privacy: .public)")
        Self.queue.async {
            do {
                var request = DaemonClient.makeRequest(.list)
                request.parent = workingSet ? wireWorkingSetIdentifier : DriveItem.wireID(for: container)
                request.limit = pageSize
                // The two sentinel initial pages are opaque constants; anything else is our cursor.
                let rawPage = page.rawValue
                if rawPage != NSFileProviderPage.initialPageSortedByDate as Data,
                   rawPage != NSFileProviderPage.initialPageSortedByName as Data,
                   let cursor = String(data: rawPage, encoding: .utf8) {
                    request.cursor = cursor
                }
                let reply = try DaemonClient.fromAppGroup(domain: domain).send(request)
                observer.didEnumerate((reply.items ?? []).map(DriveItem.init))
                if let next = reply.cursor {
                    observer.finishEnumerating(upTo: NSFileProviderPage(Data(next.utf8)))
                } else {
                    observer.finishEnumerating(upTo: nil)
                }
                Self.log.notice("enumerateItems done container=\(container.rawValue, privacy: .public) items=\((reply.items ?? []).count) more=\(reply.cursor != nil)")
            } catch {
                Self.log.error("enumerateItems failed container=\(container.rawValue, privacy: .public): \(String(describing: error), privacy: .public)")
                observer.finishEnumeratingWithError(fileProviderError(from: error))
            }
        }
    }

    func enumerateChanges(for observer: NSFileProviderChangeObserver, from anchor: NSFileProviderSyncAnchor) {
        let container = container
        let domain = domain
        let workingSet = isWorkingSet
        Self.log.notice("enumerateChanges begin container=\(container.rawValue, privacy: .public)")
        Self.queue.async {
            do {
                var request = DaemonClient.makeRequest(.changes)
                request.since = String(data: anchor.rawValue, encoding: .utf8)
                request.workingSet = workingSet
                let reply = try DaemonClient.fromAppGroup(domain: domain).send(request)
                let updated = (reply.items ?? []).filter { workingSet || DriveItem.identifier(forWire: $0.parent) == container }
                // Deletes first: an id that was removed and made again in the same page must end up present.
                let deleted = reply.deleted ?? []
                if !deleted.isEmpty {
                    observer.didDeleteItems(withIdentifiers: deleted.map { NSFileProviderItemIdentifier($0) })
                }
                if !updated.isEmpty { observer.didUpdate(updated.map(DriveItem.init)) }
                guard let next = reply.anchor else {
                    Self.log.error("enumerateChanges failed container=\(container.rawValue, privacy: .public): the daemon returned no anchor")
                    observer.finishEnumeratingWithError(NSFileProviderError(.cannotSynchronize))
                    return
                }
                observer.finishEnumeratingChanges(upTo: NSFileProviderSyncAnchor(Data(next.utf8)), moreComing: reply.more ?? false)
                Self.log.notice("enumerateChanges done container=\(container.rawValue, privacy: .public) updated=\(updated.count) deleted=\(deleted.count) more=\(reply.more ?? false)")
            } catch DaemonClientError.remote(let remote) where remote.code == .invalid {
                Self.log.notice("enumerateChanges anchor expired container=\(container.rawValue, privacy: .public)")
                // The daemon no longer knows this anchor (restart, pruned history): ask for a re-list.
                observer.finishEnumeratingWithError(NSFileProviderError(.syncAnchorExpired))
            } catch {
                Self.log.error("enumerateChanges failed container=\(container.rawValue, privacy: .public): \(String(describing: error), privacy: .public)")
                observer.finishEnumeratingWithError(fileProviderError(from: error))
            }
        }
    }

    func currentSyncAnchor(completionHandler: @escaping (NSFileProviderSyncAnchor?) -> Void) {
        let domain = domain
        Self.log.notice("currentSyncAnchor begin")
        Self.queue.async {
            do {
                let reply = try DaemonClient.fromAppGroup(domain: domain).send(DaemonClient.makeRequest(.changes))
                guard let anchor = reply.anchor else {
                    Self.log.notice("currentSyncAnchor done: no anchor yet")
                    completionHandler(nil)
                    return
                }
                completionHandler(NSFileProviderSyncAnchor(Data(anchor.utf8)))
                Self.log.notice("currentSyncAnchor done")
            } catch {
                // nil means "no anchor yet"; the system will ask again after the next signal.
                Self.log.error("currentSyncAnchor failed: \(String(describing: error), privacy: .public)")
                completionHandler(nil)
            }
        }
    }
}
