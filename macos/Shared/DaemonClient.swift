import Foundation
import os

public enum DriveConfig {
    /// The app group id is injected into Info.plist from the signing team's prefix, so no team
    /// id is hard-coded in source.
    public static var appGroupIdentifier: String? {
        Bundle.main.object(forInfoDictionaryKey: "DriveAppGroup") as? String
    }

    /// Short on purpose: sockaddr_un.sun_path holds 104 bytes and the group container path
    /// is already about 70 of them.
    public static let socketFileName = "d.sock"

    public static func socketPath() throws -> String {
        guard let group = appGroupIdentifier,
              let container = FileManager.default.containerURL(forSecurityApplicationGroupIdentifier: group)
        else {
            throw DaemonClientError.noContainer
        }
        return container.appendingPathComponent(socketFileName).path
    }
}

public enum DaemonClientError: Error, CustomStringConvertible {
    case noContainer
    case unreachable(TransportError)
    case transport(TransportError)
    case remote(WireError)
    case mismatchedReply

    public var description: String {
        switch self {
        case .noContainer: return "app group container is not available"
        case .unreachable(let e): return "daemon unreachable: \(e)"
        case .transport(let e): return "transport error: \(e)"
        case .remote(let e): return "daemon refused: \(e.code.rawValue): \(e.message)"
        case .mismatchedReply: return "reply did not match the request"
        }
    }
}

/// One request per connection. A connection per call keeps the extension stateless across
/// daemon restarts and avoids a pool whose half-dead sockets would have to be detected.
public struct DaemonClient: Sendable {
    public let socketPath: String
    public let domain: String?
    public let connectTimeout: TimeInterval
    public let ioTimeout: TimeInterval

    private static let log = Logger(subsystem: "dev.drivesync.Drive", category: "daemon-client")

    public init(socketPath: String, domain: String? = nil, connectTimeout: TimeInterval = 2, ioTimeout: TimeInterval = 30) {
        self.socketPath = socketPath
        self.domain = domain
        self.connectTimeout = connectTimeout
        self.ioTimeout = ioTimeout
    }

    public static func fromAppGroup(domain: String? = nil, ioTimeout: TimeInterval = 30) throws -> DaemonClient {
        DaemonClient(socketPath: try DriveConfig.socketPath(), domain: domain, ioTimeout: ioTimeout)
    }

    private static let nextID = OSAllocatedUnfairLock<UInt64>(initialState: 0)

    public static func makeRequest(_ op: WireOp) -> WireRequest {
        let id = nextID.withLock { value -> UInt64 in
            value += 1
            return value
        }
        return WireRequest(id: id, op: op)
    }

    /// Sends `request`, streaming `upload` as the payload when given, and returns the reply.
    /// A reply payload is written to `download` (created or truncated) when given.
    public func send(_ request: WireRequest,
                     upload: URL? = nil,
                     download: URL? = nil) throws -> WireReply {
        var request = request
        request.domain = domain
        let socket: FramedSocket
        do {
            socket = try FramedSocket.connect(path: socketPath, connectTimeout: connectTimeout, ioTimeout: ioTimeout)
        } catch let error as TransportError {
            Self.log.error("connect failed: \(String(describing: error), privacy: .public)")
            throw DaemonClientError.unreachable(error)
        }

        do {
            var uploadHandle: FileHandle?
            defer { try? uploadHandle?.close() }
            if let upload {
                let handle = try FileHandle(forReadingFrom: upload)
                uploadHandle = handle
                let size = try handle.seekToEnd()
                try handle.seek(toOffset: 0)
                request.payload = size
            }
            try socket.writeHeader(request)
            if let uploadHandle {
                try socket.writePayload(from: uploadHandle, count: request.payload)
            }

            let reply = try socket.readHeader(WireReply.self)
            guard reply.id == request.id else { throw DaemonClientError.mismatchedReply }

            // The destination exists after every successful download, an empty file included: File Provider is handed
            // the URL and a missing file at it is an error, not an empty item.
            if let download, reply.ok {
                FileManager.default.createFile(atPath: download.path, contents: nil)
                if reply.payload > 0 {
                    let out = try FileHandle(forWritingTo: download)
                    defer { try? out.close() }
                    try socket.readPayload(count: reply.payload) { try out.write(contentsOf: $0) }
                }
            } else if reply.payload > 0 {
                // Drain so the daemon's write does not fail; the bytes are not wanted.
                try socket.readPayload(count: reply.payload) { _ in }
            }
            if !reply.ok {
                throw DaemonClientError.remote(reply.error ?? WireError(code: .internalError, message: "no error body"))
            }
            return reply
        } catch let error as TransportError {
            Self.log.error("transport failed: \(String(describing: error), privacy: .public)")
            throw DaemonClientError.transport(error)
        }
    }
}
