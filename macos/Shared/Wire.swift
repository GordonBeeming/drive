import Foundation

// Wire types for the extension <-> daemon socket. The authoritative description
// is macos/PROTOCOL.md; the daemon's side is src/Drive.Sync.FileProvider/Wire.

public enum WireOp: String, Codable, Sendable {
    case hello
    case stat
    case list
    case fetch
    case create
    case modify
    case delete
    case changes
}

public struct WireItem: Codable, Sendable, Equatable {
    public var id: String
    public var parent: String
    public var name: String
    public var kind: Kind
    public var size: UInt64
    /// Seconds since the Unix epoch.
    public var mtime: Double
    /// Opaque; changes whenever content changes.
    public var contentVersion: String
    /// Opaque; changes whenever name, parent or other metadata changes.
    public var metaVersion: String
    /// False while the daemon holds content of this item that the server does not have yet. Absent means uploaded.
    public var uploaded: Bool?
    public var keepDownloaded: Bool?

    public enum Kind: String, Codable, Sendable {
        case file
        case dir
    }

    public init(id: String, parent: String, name: String, kind: Kind, size: UInt64, mtime: Double,
                contentVersion: String, metaVersion: String) {
        self.id = id
        self.parent = parent
        self.name = name
        self.kind = kind
        self.size = size
        self.mtime = mtime
        self.contentVersion = contentVersion
        self.metaVersion = metaVersion
    }
}

public struct WireRequest: Codable, Sendable {
    public var v: Int = wireProtocolVersion
    public var id: UInt64
    public var op: WireOp
    /// The File Provider domain this request is for; one daemon serves every attached mount.
    public var domain: String?
    public var item: String?
    public var parent: String?
    public var name: String?
    public var kind: WireItem.Kind?
    public var cursor: String?
    public var limit: Int?
    public var since: String?
    /// On changes: true from the working-set enumerator, whose reply the system ingests. Container enumerators filter the
    /// same feed down to their folder, so what they receive says nothing about what the system holds.
    public var workingSet: Bool?
    public var baseContentVersion: String?
    public var baseMetaVersion: String?
    public var mtime: Double?
    /// On modify: the modification time of the content being delivered, so an older delivery can be told from a newer save.
    public var contentMtime: Double?
    /// On create: the system may be replaying a create for something the daemon already has
    /// (domain reset, interrupted upload). When set, an existing item with the same parent and
    /// name is returned instead of failing with `exists`.
    public var mayExist: Bool?
    /// On delete: the system's own recursive option. Without it a folder that has children is refused, so a child the
    /// system has not listed yet is never deleted along with its parent.
    public var recursive: Bool?
    /// On create of a file: whether the system handed over content. It does not for a dataless re-import, and a new
    /// file made from no content would be uploaded as an empty one.
    public var hasContents: Bool?
    /// On modify with "lastUsed": when the user last used the item, seconds since the Unix epoch.
    public var lastUsed: Double?
    /// Names of the fields a modify changes: "contents", "name", "parent", "mtime".
    public var fields: [String]?
    /// Number of raw bytes that follow the header.
    public var payload: UInt64 = 0

    public init(id: UInt64, op: WireOp) {
        self.id = id
        self.op = op
    }
}

public struct WireError: Codable, Sendable, Error {
    public enum Code: String, Codable, Sendable {
        case notFound = "not_found"
        case exists
        case pendingUpload = "pending_upload"
        case versionConflict = "version_conflict"
        case notEmpty = "not_empty"
        case invalid
        case unavailable
        case internalError = "internal"
    }

    public var code: Code
    public var message: String

    public init(code: Code, message: String) {
        self.code = code
        self.message = message
    }
}

public struct WireReply: Codable, Sendable {
    public var v: Int = wireProtocolVersion
    public var id: UInt64
    public var ok: Bool
    public var error: WireError?
    public var item: WireItem?
    public var items: [WireItem]?
    /// Present on a list reply when more pages remain.
    public var cursor: String?
    public var deleted: [String]?
    public var anchor: String?
    /// On a `changes` reply: more changes follow the ones in this page.
    public var more: Bool?
    /// Number of raw bytes that follow the header.
    public var payload: UInt64 = 0

    public init(id: UInt64, ok: Bool) {
        self.id = id
        self.ok = ok
    }

    public static func failure(id: UInt64, _ error: WireError) -> WireReply {
        var reply = WireReply(id: id, ok: false)
        reply.error = error
        return reply
    }
}

public let wireProtocolVersion = 2
public let wireRootIdentifier = "root"
/// The parent a list request names to ask for the working set: every item, paged.
public let wireWorkingSetIdentifier = "working-set"
public let wireMaxHeaderBytes: UInt32 = 1 << 20
