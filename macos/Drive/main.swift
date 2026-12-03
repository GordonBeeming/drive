import AppKit
import FileProvider
import Foundation

// Drive.app has no window. With no arguments it idles as an accessory app (the future home of
// the service lifecycle); with arguments it is the command-line entry the proof is driven by:
//   Drive.app/Contents/MacOS/Drive <command> [args]

struct UsageError: Error, CustomStringConvertible {
    let description: String
}

func domain(for identifier: String) async throws -> NSFileProviderDomain {
    let domains = try await NSFileProviderManager.domains()
    guard let found = domains.first(where: { $0.identifier.rawValue == identifier }) else {
        throw UsageError(description: "no domain with identifier \(identifier)")
    }
    return found
}

func manager(forPath path: String) async throws -> (NSFileProviderManager, NSFileProviderItemIdentifier) {
    let url = URL(fileURLWithPath: path)
    let (itemIdentifier, domainIdentifier) = try await NSFileProviderManager.identifierForUserVisibleFile(at: url)
    let target = try await domain(for: domainIdentifier.rawValue)
    guard let manager = NSFileProviderManager(for: target) else {
        throw UsageError(description: "no manager for domain \(domainIdentifier.rawValue)")
    }
    return (manager, itemIdentifier)
}

func run(_ arguments: [String]) async throws {
    guard let command = arguments.first else { throw UsageError(description: "missing command") }
    let rest = Array(arguments.dropFirst())
    switch command {
    case "add-domain":
        guard rest.count >= 2 else { throw UsageError(description: "add-domain <id> <display name>") }
        let domain = NSFileProviderDomain(identifier: NSFileProviderDomainIdentifier(rest[0]), displayName: rest[1])
        try await NSFileProviderManager.add(domain)
        print("added domain \(rest[0])")

    case "remove-domain":
        guard let id = rest.first else { throw UsageError(description: "remove-domain <id>") }
        // Keeps what the user changed and the system had not uploaded, as the daemon's removal does, instead of discarding it.
        let preserved = try await NSFileProviderManager.remove(try await domain(for: id), mode: .preserveDirtyUserData)
        print("removed domain \(id)" + (preserved.map { "; unsynced changes kept at \($0.path)" } ?? ""))

    case "list-domains":
        for d in try await NSFileProviderManager.domains() {
            var path = "-"
            if let manager = NSFileProviderManager(for: d),
               let url = try? await manager.getUserVisibleURL(for: .rootContainer) {
                path = url.path
            }
            print("\(d.identifier.rawValue)\t\(d.displayName)\tdisconnected=\(d.isDisconnected)\tuserEnabled=\(d.userEnabled)\t\(path)")
        }

    case "signal":
        // signal <domain> [working-set|root]
        guard let id = rest.first else { throw UsageError(description: "signal <domain> [working-set|root]") }
        let target = rest.count > 1 && rest[1] == "root" ? NSFileProviderItemIdentifier.rootContainer : .workingSet
        guard let manager = NSFileProviderManager(for: try await domain(for: id)) else {
            throw UsageError(description: "no manager for \(id)")
        }
        try await manager.signalEnumerator(for: target)
        print("signalled \(target.rawValue) in \(id)")

    case "download":
        // Hydrate without opening: this is how "pull the whole project" will work.
        guard let path = rest.first else { throw UsageError(description: "download <path>") }
        let (manager, identifier) = try await manager(forPath: path)
        try await manager.requestDownloadForItem(withIdentifier: identifier, requestedRange: NSRange(location: 0, length: 0))
        print("download requested for \(path) (item \(identifier.rawValue))")

    case "evict":
        // Return to placeholder: this is how "go cold" will work.
        guard let path = rest.first else { throw UsageError(description: "evict <path>") }
        let (manager, identifier) = try await manager(forPath: path)
        try await manager.evictItem(identifier: identifier)
        print("evicted \(path) (item \(identifier.rawValue))")

    case "reimport":
        guard let id = rest.first else { throw UsageError(description: "reimport <domain>") }
        guard let manager = NSFileProviderManager(for: try await domain(for: id)) else {
            throw UsageError(description: "no manager for \(id)")
        }
        try await manager.reimportItems(below: .rootContainer)
        print("reimport requested for \(id)")

    case "ping":
        let client = try DaemonClient.fromAppGroup(domain: rest.first)
        let reply = try client.send(DaemonClient.makeRequest(.hello))
        print("daemon ok anchor=\(reply.anchor ?? "-") socket=\(client.socketPath) bytes=\(client.socketPath.utf8.count)")

    case "socket-path":
        try DriveConfig.verifyAppGroup()
        print(try DriveConfig.socketPath())

    case "helper":
        // helper --socket <path>: the long-lived mode the daemon starts and supervises.
        guard rest.count == 2, rest[0] == "--socket" else { throw UsageError(description: "helper --socket <path>") }
        try await Helper.run(socketPath: rest[1])

    default:
        throw UsageError(description: "unknown command \(command)")
    }
}

let arguments = Array(CommandLine.arguments.dropFirst())
if arguments.isEmpty {
    let app = NSApplication.shared
    app.setActivationPolicy(.accessory)
    app.run()
} else {
    Task {
        do {
            try await run(arguments)
            exit(0)
        } catch {
            FileHandle.standardError.write(Data("error: \(error)\n".utf8))
            exit(1)
        }
    }
    RunLoop.main.run()
}
