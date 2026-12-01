import CryptoKit
import Foundation

// Stand-in for the .NET daemon: an in-memory tree behind the socket protocol in macos/PROTOCOL.md.
// It logs every request and records every byte it receives, so a test can compare what the
// extension delivered with what the user wrote.

struct Options {
    var socket: String
    var recordDir: String
    var bulk = 0
}

func parseOptions() -> Options {
    var socket = ""
    var recordDir = "recorded"
    var bulk = 0
    var args = CommandLine.arguments.dropFirst()[...]
    while let arg = args.popFirst() {
        switch arg {
        case "--socket": socket = args.popFirst() ?? ""
        case "--record-dir": recordDir = args.popFirst() ?? recordDir
        case "--bulk": bulk = Int(args.popFirst() ?? "") ?? 0
        default:
            FileHandle.standardError.write(Data("usage: drive-stub-daemon --socket <path> [--record-dir <dir>] [--bulk <n>]\n".utf8))
            exit(64)
        }
    }
    guard !socket.isEmpty else {
        FileHandle.standardError.write(Data("--socket is required\n".utf8))
        exit(64)
    }
    return Options(socket: socket, recordDir: recordDir, bulk: bulk)
}

let logLock = NSLock()
func log(_ line: String) {
    logLock.lock()
    defer { logLock.unlock() }
    let stamp = ISO8601DateFormatter().string(from: Date())
    FileHandle.standardOutput.write(Data("\(stamp) \(line)\n".utf8))
}

func sha(_ data: Data) -> String {
    SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined()
}

struct Node {
    var id: String
    var parent: String
    var name: String
    var kind: WireItem.Kind
    var content: Data
    var mtime: Double
    var contentVersion: Int
    var metaVersion: Int

    var wire: WireItem {
        WireItem(id: id, parent: parent, name: name, kind: kind, size: UInt64(content.count), mtime: mtime,
                 contentVersion: "c\(contentVersion)", metaVersion: "m\(metaVersion)")
    }
}

final class Store {
    private let lock = NSLock()
    private var nodes: [String: Node] = [:]
    private var children: [String: [String]] = [:]
    private var seq = 0
    private var touched: [String: Int] = [:]
    private var removed: [(seq: Int, id: String)] = []
    private var nextID = 1

    init() {
        nodes[wireRootIdentifier] = Node(id: wireRootIdentifier, parent: wireRootIdentifier, name: "", kind: .dir,
                                         content: Data(), mtime: Date().timeIntervalSince1970, contentVersion: 1, metaVersion: 1)
    }

    func withLock<T>(_ body: (Store) throws -> T) rethrows -> T {
        lock.lock()
        defer { lock.unlock() }
        return try body(self)
    }

    var anchor: String { "\(seq)" }

    @discardableResult
    func add(parent: String, name: String, kind: WireItem.Kind, content: Data = Data(), mtime: Double? = nil) -> Node {
        let id = "n\(nextID)"
        nextID += 1
        seq += 1
        let node = Node(id: id, parent: parent, name: name, kind: kind, content: content,
                        mtime: mtime ?? Date().timeIntervalSince1970, contentVersion: 1, metaVersion: 1)
        nodes[id] = node
        children[parent, default: []].append(id)
        touched[id] = seq
        return node
    }

    func node(_ id: String) -> Node? { nodes[id] }

    func child(of parent: String, named name: String) -> Node? {
        children[parent, default: []].compactMap { nodes[$0] }.first { $0.name == name }
    }

    func list(parent: String) -> [Node] {
        children[parent, default: []].compactMap { nodes[$0] }.sorted { $0.id.count == $1.id.count ? $0.id < $1.id : $0.id.count < $1.id.count }
    }

    func update(_ id: String, _ mutate: (inout Node) -> Void) -> Node? {
        guard var node = nodes[id] else { return nil }
        let oldParent = node.parent
        mutate(&node)
        seq += 1
        nodes[id] = node
        if oldParent != node.parent {
            children[oldParent]?.removeAll { $0 == id }
            children[node.parent, default: []].append(id)
        }
        touched[id] = seq
        return node
    }

    func remove(_ id: String) {
        guard let node = nodes[id] else { return }
        for child in children[id] ?? [] { remove(child) }
        children[node.parent]?.removeAll { $0 == id }
        children[id] = nil
        nodes[id] = nil
        touched[id] = nil
        seq += 1
        removed.append((seq, id))
    }

    func changes(since: Int) -> (updated: [Node], deleted: [String]) {
        let updated = touched.filter { $0.value > since }.sorted { $0.value < $1.value }.compactMap { nodes[$0.key] }
        let deleted = removed.filter { $0.seq > since }.map(\.id)
        return (updated, deleted)
    }
}

func seed(_ store: Store, bulk: Int) {
    store.withLock { s in
        s.add(parent: wireRootIdentifier, name: "hello.txt", kind: .file, content: Data("hello from the daemon\n".utf8))
        let docs = s.add(parent: wireRootIdentifier, name: "docs", kind: .dir)
        s.add(parent: docs.id, name: "readme.txt", kind: .file, content: Data("docs readme, served by the stub\n".utf8))
        s.add(parent: docs.id, name: "notes.md", kind: .file, content: Data("# notes\n\nsome content\n".utf8))

        let repo = s.add(parent: wireRootIdentifier, name: "repo-a", kind: .dir)
        s.add(parent: repo.id, name: ".gitignore", kind: .file, content: Data("build/\n".utf8))
        let src = s.add(parent: repo.id, name: "src", kind: .dir)
        s.add(parent: src.id, name: "main.c", kind: .file, content: Data("int main(void) { return 0; }\n".utf8))
        let git = s.add(parent: repo.id, name: ".git", kind: .dir)
        s.add(parent: git.id, name: "HEAD", kind: .file, content: Data("ref: refs/heads/main\n".utf8))
        s.add(parent: git.id, name: "config", kind: .file, content: Data("[core]\n\trepositoryformatversion = 0\n".utf8))
        let objects = s.add(parent: git.id, name: "objects", kind: .dir)
        let ab = s.add(parent: objects.id, name: "ab", kind: .dir)
        s.add(parent: ab.id, name: "cdef0123456789", kind: .file, content: Data([0x78, 0x01, 0x4b, 0xca, 0xc9, 0x4f, 0x52, 0x00, 0x00, 0x08, 0xd7, 0x02, 0x1b]))

        // Names that exercise File Provider's rejection and normalisation rules.
        let names = s.add(parent: wireRootIdentifier, name: "names", kind: .dir)
        for name in ["colon:name.txt", "trailing space ", "unicode-\u{00FC}\u{00F1}\u{00ED}.txt", "e\u{0301}-decomposed.txt",
                     ".DS_Store", "Icon\r", "CON", String(repeating: "x", count: 255)] {
            s.add(parent: names.id, name: name, kind: .file, content: Data("name test: \(name.count) chars\n".utf8))
        }

        // 20 MB, to see streaming and progress rather than one buffer.
        var big = Data(count: 20 << 20)
        big.withUnsafeMutableBytes { raw in
            for i in 0..<raw.count { raw[i] = UInt8(truncatingIfNeeded: i &* 31 &+ (i >> 8)) }
        }
        s.add(parent: wireRootIdentifier, name: "big.bin", kind: .file, content: big)

        if bulk > 0 {
            let dir = s.add(parent: wireRootIdentifier, name: "bulk", kind: .dir)
            for i in 0..<bulk {
                s.add(parent: dir.id, name: String(format: "file-%05d.txt", i), kind: .file, content: Data("bulk file \(i)\n".utf8))
            }
        }
    }
}

final class Server {
    let store: Store
    let recordDir: URL

    init(store: Store, recordDir: URL) {
        self.store = store
        self.recordDir = recordDir
    }

    func serve(path: String) throws -> Never {
        unlink(path)
        var addr = sockaddr_un()
        addr.sun_family = sa_family_t(AF_UNIX)
        let bytes = Array(path.utf8)
        guard bytes.count < MemoryLayout.size(ofValue: addr.sun_path) else { throw TransportError.pathTooLong(bytes.count) }
        let fd = socket(AF_UNIX, SOCK_STREAM, 0)
        guard fd >= 0 else { throw TransportError.io(op: "socket", errno: errno) }
        withUnsafeMutableBytes(of: &addr.sun_path) { raw in
            raw.copyBytes(from: bytes)
            raw[bytes.count] = 0
        }
        let rc = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { bind(fd, $0, socklen_t(MemoryLayout<sockaddr_un>.size)) }
        }
        guard rc == 0 else { throw TransportError.io(op: "bind", errno: errno) }
        guard listen(fd, 64) == 0 else { throw TransportError.io(op: "listen", errno: errno) }
        log("listening on \(path) (\(bytes.count) bytes)")
        while true {
            let client = accept(fd, nil, nil)
            if client < 0 {
                if errno == EINTR { continue }
                log("accept failed errno=\(errno)")
                continue
            }
            Thread.detachNewThread { [self] in
                let sock = FramedSocket(fd: client)
                var tv = timeval(tv_sec: 60, tv_usec: 0)
                setsockopt(client, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
                setsockopt(client, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))
                var noSigPipe: Int32 = 1
                setsockopt(client, SOL_SOCKET, SO_NOSIGPIPE, &noSigPipe, socklen_t(MemoryLayout<Int32>.size))
                handleConnection(sock)
            }
        }
    }

    func handleConnection(_ sock: FramedSocket) {
        do {
            while true {
                let request: WireRequest
                do {
                    request = try sock.readHeader(WireRequest.self)
                } catch TransportError.closed {
                    return
                }
                try handle(request, on: sock)
            }
        } catch {
            log("connection error: \(error)")
        }
    }

    func fail(_ request: WireRequest, _ code: WireError.Code, _ message: String, on sock: FramedSocket) throws {
        log("  -> error \(code.rawValue): \(message)")
        try sock.writeHeader(WireReply.failure(id: request.id, WireError(code: code, message: message)))
    }

    func record(_ data: Data, label: String, name: String) {
        let safe = name.unicodeScalars.map { $0.isASCII && ($0.properties.isAlphabetic || $0.properties.numericType != nil || $0 == "." || $0 == "-") ? String($0) : "_" }.joined()
        let file = recordDir.appendingPathComponent("\(label)-\(Int(Date().timeIntervalSince1970 * 1000))-\(safe.prefix(60))")
        do {
            try FileManager.default.createDirectory(at: recordDir, withIntermediateDirectories: true)
            try data.write(to: file)
        } catch {
            log("  !! could not record content: \(error)")
        }
    }

    func handle(_ request: WireRequest, on sock: FramedSocket) throws {
        var body = Data()
        if request.payload > 0 {
            try sock.readPayload(count: request.payload) { body.append($0) }
        }
        log("<- id=\(request.id) op=\(request.op.rawValue) item=\(request.item ?? "-") parent=\(request.parent ?? "-") name=\(request.name ?? "-") fields=\(request.fields ?? []) cursor=\(request.cursor ?? "-") since=\(request.since ?? "-") baseC=\(request.baseContentVersion ?? "-") payload=\(request.payload)")

        switch request.op {
        case .hello:
            var reply = WireReply(id: request.id, ok: true)
            reply.anchor = store.withLock { $0.anchor }
            try sock.writeHeader(reply)

        case .stat:
            guard let id = request.item, let node = store.withLock({ $0.node(id) }) else {
                return try fail(request, .notFound, "no such item", on: sock)
            }
            var reply = WireReply(id: request.id, ok: true)
            reply.item = node.wire
            try sock.writeHeader(reply)

        case .list:
            guard let parent = request.parent, store.withLock({ $0.node(parent) }) != nil else {
                return try fail(request, .notFound, "no such folder", on: sock)
            }
            let all = store.withLock { $0.list(parent: parent) }
            let offset = request.cursor.flatMap(Int.init) ?? 0
            let limit = max(1, min(request.limit ?? 500, 5000))
            let page = all.dropFirst(offset).prefix(limit)
            var reply = WireReply(id: request.id, ok: true)
            reply.items = page.map(\.wire)
            if offset + page.count < all.count { reply.cursor = "\(offset + page.count)" }
            log("  -> \(page.count) items of \(all.count)")
            try sock.writeHeader(reply)

        case .fetch:
            guard let id = request.item, let node = store.withLock({ $0.node(id) }), node.kind == .file else {
                return try fail(request, .notFound, "no such file", on: sock)
            }
            var reply = WireReply(id: request.id, ok: true)
            reply.item = node.wire
            reply.payload = UInt64(node.content.count)
            log("  -> serving \(node.content.count) bytes sha256=\(sha(node.content).prefix(16))")
            try sock.writeHeader(reply)
            try sock.writeAll(node.content)

        case .create:
            guard let parent = request.parent, let name = request.name, let kind = request.kind else {
                return try fail(request, .invalid, "parent, name and kind are required", on: sock)
            }
            let result: Result<Node, WireError> = store.withLock { s in
                guard s.node(parent)?.kind == .dir else { return .failure(WireError(code: .notFound, message: "no such parent")) }
                if let existing = s.child(of: parent, named: name) {
                    if request.mayExist == true && existing.kind == kind { return .success(existing) }
                    return .failure(WireError(code: .exists, message: "name taken"))
                }
                return .success(s.add(parent: parent, name: name, kind: kind, content: body, mtime: request.mtime))
            }
            switch result {
            case .failure(let error):
                return try fail(request, error.code, error.message, on: sock)
            case .success(let node):
                if kind == .file { record(body, label: "create", name: name) }
                log("  -> created \(node.id) \(kind.rawValue) '\(name)' \(body.count) bytes sha256=\(sha(body).prefix(16))")
                var reply = WireReply(id: request.id, ok: true)
                reply.item = node.wire
                try sock.writeHeader(reply)
            }

        case .modify:
            guard let id = request.item else { return try fail(request, .invalid, "item is required", on: sock) }
            let fields = Set(request.fields ?? [])
            let result: Result<Node, WireError> = store.withLock { s in
                guard let current = s.node(id) else { return .failure(WireError(code: .notFound, message: "no such item")) }
                if fields.contains("contents"), let base = request.baseContentVersion, !base.isEmpty, base != "c\(current.contentVersion)" {
                    return .failure(WireError(code: .versionConflict, message: "content is at c\(current.contentVersion), base was \(base)"))
                }
                guard let updated = s.update(id, { node in
                    if fields.contains("contents") { node.content = body; node.contentVersion += 1 }
                    if fields.contains("name"), let name = request.name { node.name = name; node.metaVersion += 1 }
                    if fields.contains("parent"), let parent = request.parent { node.parent = parent; node.metaVersion += 1 }
                    if fields.contains("mtime"), let mtime = request.mtime { node.mtime = mtime }
                    if fields.contains("contents") { node.mtime = request.mtime ?? Date().timeIntervalSince1970 }
                }) else { return .failure(WireError(code: .internalError, message: "update failed")) }
                return .success(updated)
            }
            switch result {
            case .failure(let error):
                return try fail(request, error.code, error.message, on: sock)
            case .success(let node):
                if fields.contains("contents") { record(body, label: "modify", name: node.name) }
                log("  -> modified \(node.id) '\(node.name)' fields=\(fields.sorted()) \(fields.contains("contents") ? "\(body.count) bytes sha256=\(sha(body).prefix(16))" : "")")
                var reply = WireReply(id: request.id, ok: true)
                reply.item = node.wire
                try sock.writeHeader(reply)
            }

        case .delete:
            guard let id = request.item else { return try fail(request, .invalid, "item is required", on: sock) }
            let existed = store.withLock { s -> Bool in
                guard s.node(id) != nil else { return false }
                s.remove(id)
                return true
            }
            guard existed else { return try fail(request, .notFound, "no such item", on: sock) }
            log("  -> deleted \(id)")
            try sock.writeHeader(WireReply(id: request.id, ok: true))

        case .changes:
            var reply = WireReply(id: request.id, ok: true)
            let result: (anchor: String, updated: [Node], deleted: [String])? = store.withLock { s in
                guard let since = request.since else { return (s.anchor, [], []) }
                guard let n = Int(since), n >= 0, n <= Int(s.anchor) ?? 0 else { return nil }
                let c = s.changes(since: n)
                return (s.anchor, c.updated, c.deleted)
            }
            guard let result else { return try fail(request, .invalid, "unknown anchor", on: sock) }
            reply.anchor = result.anchor
            reply.items = result.updated.map(\.wire)
            reply.deleted = result.deleted
            log("  -> anchor \(result.anchor), \(result.updated.count) updated, \(result.deleted.count) deleted")
            try sock.writeHeader(reply)
        }
    }
}

let options = parseOptions()
let store = Store()
seed(store, bulk: options.bulk)
let server = Server(store: store, recordDir: URL(fileURLWithPath: options.recordDir))

// SIGUSR1 simulates a change made elsewhere (another machine): a new file appears at the root.
signal(SIGUSR1, SIG_IGN)
let usr1 = DispatchSource.makeSignalSource(signal: SIGUSR1, queue: .global())
var remoteCounter = 0
usr1.setEventHandler {
    store.withLock { s in
        remoteCounter += 1
        let node = s.add(parent: wireRootIdentifier, name: "remote-\(remoteCounter).txt", kind: .file,
                         content: Data("created remotely #\(remoteCounter)\n".utf8))
        log("SIGUSR1: added \(node.id) remote-\(remoteCounter).txt, anchor \(s.anchor)")
    }
}
usr1.resume()

do {
    try server.serve(path: options.socket)
} catch {
    log("fatal: \(error)")
    exit(1)
}
