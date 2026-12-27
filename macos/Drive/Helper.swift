import FileProvider
import Foundation
import os

// The helper is Drive.app run as `Drive helper --socket <path>`. The daemon starts it and
// keeps it running. It exists because only a process with the app's identity can manage File
// Provider domains and ask the system to download, evict or re-enumerate items. The daemon
// sends commands over a long-lived socket; the helper executes them and answers. The
// protocol is documented in macos/PROTOCOL.md.

struct HelperRequest: Codable {
    var v: Int = 1
    var id: UInt64
    var op: String
    var domain: String?
    var displayName: String?
    var items: [String]?
    var target: String?
}

struct HelperFailure: Codable {
    var item: String
    var message: String
}

struct HelperReply: Codable {
    var v: Int = 1
    var id: UInt64
    var ok: Bool = true
    var error: String?
    var path: String?
    var failed: [HelperFailure]?
}

struct HelperError: Error, CustomStringConvertible {
    let description: String
}

/// Writes are serialised because replies are produced by concurrent tasks; reads happen on one thread.
final class HelperConnection: @unchecked Sendable {
    private let socket: FramedSocket
    private let writeLock = NSLock()

    init(socket: FramedSocket) {
        self.socket = socket
    }

    func read() throws -> HelperRequest {
        try socket.readHeader(HelperRequest.self)
    }

    func write<T: Encodable>(_ value: T) throws {
        writeLock.lock()
        defer { writeLock.unlock() }
        try socket.writeHeader(value)
    }
}

enum Helper {
    private static let log = Logger(subsystem: "dev.drivesync.Drive", category: "helper")

    /// Most requests the system is asked for at once; a project pull is thousands of items.
    private static let parallelism = 16

    /// A request about an item the system has not heard of yet can wait for it to appear. The daemon retries
    /// the ones that time out, so waiting longer here would only hold up the rest of the batch.
    private static let itemTimeout: TimeInterval = 30

    static func run(socketPath: String) async throws -> Never {
        let socket = try FramedSocket.connect(path: socketPath, connectTimeout: 5, ioTimeout: 0)
        let connection = HelperConnection(socket: socket)
        try connection.write(HelperRequest(id: 0, op: "hello"))
        let greeting = try socket.readHeader(HelperReply.self)
        guard greeting.ok else { throw HelperError(description: "the daemon refused the helper: \(greeting.error ?? "no reason")") }
        log.info("helper connected to \(socketPath, privacy: .public)")

        let reader = Thread {
            // A caller can stop waiting while macOS is still removing a domain. Chain domain
            // mutations in socket order, without delaying other domains or ordinary file requests.
            var lastMutation: [String: Task<Void, Never>] = [:]
            while true {
                let request: HelperRequest
                do {
                    request = try connection.read()
                } catch {
                    // The daemon went away (or stopped); a helper without a daemon has nothing to do.
                    log.info("helper exiting: \(String(describing: error), privacy: .public)")
                    exit(0)
                }
                let domain = request.op == "add-domain" || request.op == "remove-domain" ? request.domain : nil
                let previous = domain.flatMap { lastMutation[$0] }
                let task = Task<Void, Never> {
                    await previous?.value
                    let reply = await handle(request)
                    do {
                        try connection.write(reply)
                    } catch {
                        log.error("could not answer \(request.op, privacy: .public): \(String(describing: error), privacy: .public)")
                        exit(1)
                    }
                }
                if let domain {
                    lastMutation[domain] = task
                }
            }
        }
        reader.name = "dev.drivesync.helper.reader"
        reader.start()
        // The reader thread ends the process when the daemon goes away; until then this task just stays alive.
        while true {
            try await Task.sleep(nanoseconds: 3_600_000_000_000)
        }
    }

    // MARK: Dispatch

    static func handle(_ request: HelperRequest) async -> HelperReply {
        var reply = HelperReply(id: request.id)
        do {
            switch request.op {
            case "add-domain":
                reply.path = try await addDomain(try required(request.domain, "domain"), displayName: request.displayName)
            case "remove-domain":
                reply.path = try await removeDomain(try required(request.domain, "domain"))
            case "domain-path":
                reply.path = try await existingDomainPath(try required(request.domain, "domain"))
            case "download":
                reply.failed = try await perItem(request) { manager, identifier in
                    try await withTimeout(seconds: itemTimeout) { done in
                        manager.requestDownloadForItem(withIdentifier: identifier, requestedRange: NSRange(location: 0, length: 0), completionHandler: done)
                    }
                }
            case "evict":
                reply.failed = try await perItem(request) { manager, identifier in
                    try await withTimeout(seconds: itemTimeout) { done in
                        manager.evictItem(identifier: identifier, completionHandler: done)
                    }
                }
            case "request-modification":
                reply.failed = try await perItem(request) { manager, identifier in
                    try await withTimeout(seconds: itemTimeout) { done in
                        manager.requestModification(of: [.contents], forItemWithIdentifier: identifier, completionHandler: done)
                    }
                }
            case "signal":
                try await signal(request)
            case "resolve-errors":
                try await resolveErrors(request)
            default:
                throw HelperError(description: "unknown operation \(request.op)")
            }
        } catch {
            reply.ok = false
            reply.error = String(describing: error)
            log.error("\(request.op, privacy: .public) failed: \(String(describing: error), privacy: .public)")
        }
        return reply
    }

    private static func required(_ value: String?, _ name: String) throws -> String {
        guard let value, !value.isEmpty else { throw HelperError(description: "missing \(name)") }
        return value
    }

    // MARK: Domains

    private static func domain(for identifier: String) async throws -> NSFileProviderDomain? {
        try await NSFileProviderManager.domains().first { $0.identifier.rawValue == identifier }
    }

    private static func manager(for identifier: String) async throws -> NSFileProviderManager {
        guard let found = try await domain(for: identifier) else {
            throw HelperError(description: "no domain \(identifier)")
        }
        guard let manager = NSFileProviderManager(for: found) else {
            throw HelperError(description: "no manager for domain \(identifier)")
        }
        return manager
    }

    private static func userVisiblePath(of manager: NSFileProviderManager) async throws -> String {
        try await manager.getUserVisibleURL(for: .rootContainer).path
    }

    /// Adds the domain when it is not there and waits until the system has made its folder.
    private static func addDomain(_ identifier: String, displayName: String?) async throws -> String {
        if try await domain(for: identifier) == nil {
            // The folder under ~/Library/CloudStorage is named after the display name, so a second domain with the
            // same display name would be indistinguishable from the first.
            let wanted = displayName ?? identifier
            let taken = try await NSFileProviderManager.domains().contains { $0.displayName == wanted }
            let shown = taken ? "\(wanted) (\(identifier.prefix(8)))" : wanted
            let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(identifier), displayName: shown)
            // The extension has no trash to enumerate, so the system must not be told it can sync one. The setting is read
            // when the domain is registered; a domain registered without it keeps the old one until it is added again.
            domain.supportsSyncingTrash = false
            try await NSFileProviderManager.add(domain)
        }
        let manager = try await manager(for: identifier)
        var lastError: Error?
        for _ in 0..<60 {
            do {
                let path = try await userVisiblePath(of: manager)
                if FileManager.default.fileExists(atPath: path) { return path }
            } catch {
                lastError = error
            }
            try await Task.sleep(nanoseconds: 500_000_000)
        }
        throw HelperError(description: "the folder of domain \(identifier) did not appear: \(lastError.map(String.init(describing:)) ?? "not created")")
    }

    /// Removes the domain but keeps what the user changed and the system had not uploaded, and returns where it was put.
    private static func removeDomain(_ identifier: String) async throws -> String? {
        guard let found = try await domain(for: identifier) else { return nil }
        return try await NSFileProviderManager.remove(found, mode: .preserveDirtyUserData)?.path
    }

    private static func existingDomainPath(_ identifier: String) async throws -> String? {
        guard try await domain(for: identifier) != nil else { return nil }
        return try await userVisiblePath(of: try await manager(for: identifier))
    }

    // MARK: Items

    /// Runs one system call per item, a bounded number at a time, and reports the ones that failed.
    private static func perItem(
        _ request: HelperRequest,
        _ call: @escaping @Sendable (NSFileProviderManager, NSFileProviderItemIdentifier) async throws -> Void
    ) async throws -> [HelperFailure] {
        let manager = try await manager(for: try required(request.domain, "domain"))
        let items = request.items ?? []
        var failures: [HelperFailure] = []
        try await withThrowingTaskGroup(of: HelperFailure?.self) { group in
            var next = 0
            func launch() {
                guard next < items.count else { return }
                let item = items[next]
                next += 1
                group.addTask {
                    do {
                        try await call(manager, fileProviderIdentifier(forWire: item))
                        return nil
                    } catch {
                        return HelperFailure(item: item, message: String(describing: error))
                    }
                }
            }
            for _ in 0..<min(parallelism, items.count) { launch() }
            while let finished = try await group.next() {
                if let finished { failures.append(finished) }
                launch()
            }
        }
        return failures
    }

    /// The errors the extension returns while the daemon is unreachable are the kind the system retries only
    /// after being told the problem is gone (or after a backoff that grows to minutes). It does not signal
    /// the working set as well: the system answers signals at a limited rate and this one would use it up.
    private static func resolveErrors(_ request: HelperRequest) async throws {
        let manager = try await manager(for: try required(request.domain, "domain"))
        let codes: [NSFileProviderError.Code] = [.serverUnreachable, .cannotSynchronize, .notAuthenticated, .insufficientQuota]
        for code in codes {
            try await manager.signalErrorResolved(NSFileProviderError(code))
        }
    }

    /// Runs a system call that reports through a completion handler and gives up waiting after `seconds`. The call
    /// itself cannot be cancelled, so a late answer is ignored.
    private static func withTimeout(seconds: TimeInterval, _ start: (@escaping @Sendable (Error?) -> Void) -> Void) async throws {
        let finished = OSAllocatedUnfairLock<Bool>(initialState: false)
        try await withCheckedThrowingContinuation { (continuation: CheckedContinuation<Void, Error>) in
            @Sendable func finish(_ error: Error?) {
                let first = finished.withLock { done -> Bool in
                    if done { return false }
                    done = true
                    return true
                }
                guard first else { return }
                if let error { continuation.resume(throwing: error) } else { continuation.resume() }
            }
            DispatchQueue.global().asyncAfter(deadline: .now() + seconds) {
                finish(HelperError(description: "no answer from the system after \(Int(seconds)) s"))
            }
            start(finish)
        }
    }

    private static func signal(_ request: HelperRequest) async throws {
        let manager = try await manager(for: try required(request.domain, "domain"))
        let target: NSFileProviderItemIdentifier
        switch request.target ?? "working-set" {
        case "working-set": target = .workingSet
        case "root": target = .rootContainer
        case let id: target = fileProviderIdentifier(forWire: id)
        }
        try await manager.signalEnumerator(for: target)
    }
}
