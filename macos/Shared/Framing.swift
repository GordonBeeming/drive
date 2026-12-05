import Foundation

public enum TransportError: Error, CustomStringConvertible {
    case pathTooLong(Int)
    case connectFailed(errno: Int32, path: String)
    case io(op: String, errno: Int32)
    case closed
    case malformed(String)

    public var description: String {
        switch self {
        case .pathTooLong(let n): return "socket path is \(n) bytes, limit is 103"
        case .connectFailed(let e, let p): return "connect(\(p)) failed: \(String(cString: strerror(e))) (\(e))"
        case .io(let op, let e): return "\(op) failed: \(String(cString: strerror(e))) (\(e))"
        case .closed: return "peer closed the connection"
        case .malformed(let why): return "malformed frame: \(why)"
        }
    }
}

/// One connected stream socket with blocking, timeout-bounded reads and writes.
/// Not thread safe: one owner at a time.
public final class FramedSocket {
    public let fd: Int32

    public init(fd: Int32) {
        self.fd = fd
    }

    deinit {
        close(fd)
    }

    /// Connects to a Unix socket path. `ioTimeout` bounds every later read and write, so a daemon
    /// that accepts and then stalls cannot hang the extension; 0 means never time out, which the
    /// host helper's long-lived connection uses. A local connect completes or fails at once, so
    /// `connectTimeout` is only kept so callers state their intent.
    public static func connect(path: String, connectTimeout: TimeInterval = 2, ioTimeout: TimeInterval) throws -> FramedSocket {
        let timeout = ioTimeout
        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let capacity = MemoryLayout.size(ofValue: addr.sun_path)
        let bytes = Array(path.utf8)
        guard bytes.count < capacity else { throw TransportError.pathTooLong(bytes.count) }

        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { throw TransportError.io(op: "socket", errno: errno) }
        var noSigPipe: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))
        var tv = timeval(tv_sec: Int(timeout), tv_usec: Int32((timeout - floor(timeout)) * 1_000_000))
        setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        withUnsafeMutableBytes(of: &addr.sun_path) { raw in
            raw.copyBytes(from: bytes)
            raw[bytes.count] = 0
        }
        let rc = withUnsafePointer(to: &addr) { ptr -> Int32 in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size))
            }
        }
        guard rc == 0 else {
            let e = errno
            close(fd)
            throw TransportError.connectFailed(errno: e, path: path)
        }
        return FramedSocket(fd: fd)
    }

    public func writeAll(_ buffer: UnsafeRawBufferPointer) throws {
        var offset = 0
        while offset < buffer.count {
            let n = send(fd, buffer.baseAddress.map { $0 + offset }, buffer.count - offset, 0)
            if n < 0 {
                if errno == EINTR { continue }
                throw TransportError.io(op: "send", errno: errno)
            }
            offset += n
        }
    }

    public func writeAll(_ data: Data) throws {
        try data.withUnsafeBytes { try writeAll($0) }
    }

    /// Fills `buffer` completely or throws.
    public func readExact(into buffer: UnsafeMutableRawBufferPointer) throws {
        var offset = 0
        while offset < buffer.count {
            let n = recv(fd, buffer.baseAddress.map { $0 + offset }, buffer.count - offset, 0)
            if n == 0 { throw TransportError.closed }
            if n < 0 {
                if errno == EINTR { continue }
                throw TransportError.io(op: "recv", errno: errno)
            }
            offset += n
        }
    }

    public func readExact(_ count: Int) throws -> Data {
        var data = Data(count: count)
        try data.withUnsafeMutableBytes { try readExact(into: $0) }
        return data
    }

    // MARK: Header frames

    /// Header frame: 4-byte big-endian length, then that many bytes of JSON.
    public func writeHeader<T: Encodable>(_ value: T) throws {
        let json = try JSONEncoder().encode(value)
        guard json.count <= Int(wireMaxHeaderBytes) else { throw TransportError.malformed("header too large") }
        var length = UInt32(json.count).bigEndian
        var frame = Data(bytes: &length, count: 4)
        frame.append(json)
        try writeAll(frame)
    }

    public func readHeader<T: Decodable>(_ type: T.Type) throws -> T {
        let prefix = try readExact(4)
        let length = prefix.withUnsafeBytes { UInt32(bigEndian: $0.loadUnaligned(as: UInt32.self)) }
        guard length > 0, length <= wireMaxHeaderBytes else {
            throw TransportError.malformed("header length \(length)")
        }
        let json = try readExact(Int(length))
        do {
            return try JSONDecoder().decode(T.self, from: json)
        } catch {
            throw TransportError.malformed("header JSON: \(error)")
        }
    }

    /// Copies `count` raw payload bytes from the socket to `sink`, in chunks.
    public func readPayload(count: UInt64, chunk: Int = 1 << 20, into sink: (Data) throws -> Void) throws {
        var remaining = count
        var buffer = Data(count: chunk)
        while remaining > 0 {
            let want = Int(min(UInt64(chunk), remaining))
            try buffer.withUnsafeMutableBytes { raw in
                try readExact(into: UnsafeMutableRawBufferPointer(rebasing: raw[0..<want]))
            }
            try sink(buffer.prefix(want))
            remaining -= UInt64(want)
        }
    }

    /// Streams the whole of `handle` (exactly `count` bytes) to the socket.
    public func writePayload(from handle: FileHandle, count: UInt64, chunk: Int = 1 << 20) throws {
        var remaining = count
        while remaining > 0 {
            let want = Int(min(UInt64(chunk), remaining))
            guard let data = try handle.read(upToCount: want), !data.isEmpty else {
                throw TransportError.malformed("file ended \(remaining) bytes early")
            }
            try writeAll(data)
            remaining -= UInt64(data.count)
        }
    }
}
