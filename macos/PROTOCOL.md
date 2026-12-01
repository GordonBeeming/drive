# Extension to daemon socket protocol

The File Provider extension (sandboxed, Swift) is a thin shim. Each File Provider callback becomes
one request to the daemon (non-sandboxed, .NET), and the reply is mapped back. All sync logic lives
in the daemon. The Swift types are in `macos/Shared/Wire.swift` and `macos/Shared/Framing.swift`;
this document is what a .NET implementation follows.

Status: version 1, exercised end to end by the proof against the stub daemon in
`spikes/fileprovider` (list, fetch, create, changes and the replayed-create case; see the spike report for what was not reached).

## Transport

- Unix domain socket, `SOCK_STREAM`, at `<app group container>/d.sock`. The container is
  `~/Library/Group Containers/<TEAMID>.dev.drivesync/`. A sandboxed process finds it with
  `containerURL(forSecurityApplicationGroupIdentifier:)`; the daemon uses the literal path.
- `sockaddr_un.sun_path` holds 103 usable bytes. The container path is about 70 bytes (77 with the
  team id of the spike), so the socket file name stays short (`d.sock`) and nothing is nested under
  the container. A longer home directory name eats into the same budget; the daemon must refuse to
  start when the path is 104 bytes or more rather than truncate.
- The daemon creates the socket (unlink stale file, bind, listen). It cannot create
  the container directory itself on a fresh machine: macOS only creates it when a process holding
  the group entitlement first asks for it, so the host app (or any process signed with the group)
  runs first and the daemon waits for the directory.
- One request per connection from the extension: connect, send one request, read one reply, close.
  The daemon must also accept several sequential requests on one connection, because other
  clients (the CLI) may reuse them.
- The extension bounds connect at 2 s and every read and write at 30 s. A daemon that accepts and
  stalls therefore fails the callback with `serverUnreachable` instead of hanging Finder.

## Framing

```
frame   := header-length  header-json  payload
header-length := 4 bytes, unsigned, big-endian, 1 .. 1048576
header-json   := UTF-8 JSON object, exactly header-length bytes
payload       := raw bytes, exactly header-json.payload bytes (0 when absent)
```

A request frame goes extension to daemon, then exactly one reply frame comes back. Unknown JSON
fields are ignored on both sides, so fields can be added without bumping `v`.

### Why raw bytes on the socket and not file paths

File content crosses the socket as the frame payload, streamed in 1 MiB chunks. Passing paths in
the app group container was considered and rejected for version 1:

- It works inside the sandbox only for files under the group container; File Provider hands the
  extension content URLs elsewhere (its own temporary directory), so a copy into the container
  would be needed anyway.
- It leaves cleanup of the shared files undefined if either side dies.
- A TCP-style stream gives the daemon the byte count up front and lets it verify and hash while
  receiving, which the delta-sync design wants.

Path passing stays available as an optimisation for very large files later; it would be a new
optional field, not a change to the framing.

## Common fields

Request header:

| field | type | notes |
|---|---|---|
| `v` | int | protocol version, `1` |
| `id` | uint64 | chosen by the extension, echoed in the reply |
| `op` | string | `hello`, `stat`, `list`, `fetch`, `create`, `modify`, `delete`, `changes` |
| `payload` | uint64 | bytes following the header, default 0 |

Reply header:

| field | type | notes |
|---|---|---|
| `v` | int | `1` |
| `id` | uint64 | the request's id |
| `ok` | bool | false means `error` is present |
| `error` | `{code, message}` | see error codes |
| `payload` | uint64 | bytes following the header, default 0 |

Item (`WireItem`), used wherever a reply carries an item:

| field | type | notes |
|---|---|---|
| `id` | string | opaque, stable for the life of the item; `root` is the root folder |
| `parent` | string | id of the containing folder; the root's parent is `root` |
| `name` | string | file name, verbatim from the server (no normalisation by the daemon) |
| `kind` | `file` or `dir` | |
| `size` | uint64 | bytes; 0 for folders |
| `mtime` | double | seconds since the Unix epoch |
| `contentVersion` | string | opaque; changes whenever content changes |
| `metaVersion` | string | opaque; changes on rename, move, or other metadata change |

The two versions map to `NSFileProviderItemVersion.contentVersion` and `.metadataVersion`.

Error codes: `not_found`, `exists`, `version_conflict`, `invalid`, `unavailable`, `internal`.
The extension maps them to `NSFileProviderError`: `not_found` to `.noSuchItem`, `exists` to
`.filenameCollision`, `version_conflict` and `internal` to `.cannotSynchronize`, `unavailable`
and any socket failure to `.serverUnreachable`. `invalid` on `changes` becomes `.syncAnchorExpired`.

## Operations

### `hello`

Health check and current anchor. Request: no fields. Reply: `anchor`.

### `stat`

Request: `item`. Reply: `item`. Errors: `not_found`.
Backs `item(for:)`.

### `list`

Request: `parent`, optional `cursor`, optional `limit` (default 500, daemon caps at 5000).
Reply: `items` (a page), `cursor` present only when more pages remain. The cursor is opaque to the
extension, which hands it back as the `NSFileProviderPage`. Order must be stable across pages of one
enumeration. Errors: `not_found` (no such folder).
Backs `enumerateItems`.

### `fetch`

Request: `item`, optional `baseContentVersion` (the version the system asked for).
Reply: `item` and `payload` = file size, followed by that many content bytes.
Errors: `not_found`. A directory is `not_found`.
The extension writes the bytes to a file in the provider's temporary directory and returns it.
Backs `fetchContents`.

### `create`

Request: `parent`, `name`, `kind`, optional `mtime`, optional `mayExist`. For `kind` `file`, `payload` = size followed
by the content bytes (an empty file has payload 0). Reply: `item` (with the daemon's id and
versions). Errors: `not_found` (parent), `exists`.
`mayExist` is set when the system is replaying a create (it passes `.mayAlreadyExist` after a
domain reset or an interrupted upload). The daemon then returns the existing item with the same
parent, name and kind instead of `exists`, and must not overwrite its content; the system compares
versions and follows up with a `modify` if its copy differs.
Symlinks are not representable in version 1; the extension refuses to create one.
Backs `createItem`.

### `modify`

Request: `item`, `fields`, plus the new values for the fields listed.
`fields` is any of `contents`, `name`, `parent`, `mtime`. `contents` means `payload` = size and the
new content follows; the others use `name`, `parent` and `mtime`. `baseContentVersion` and
`baseMetaVersion` carry the versions the edit started from. If `contents` is listed and
`baseContentVersion` no longer matches, reply `version_conflict` and change nothing.
Reply: `item`. Errors: `not_found`, `version_conflict`, `exists` (rename onto an existing name).
Backs `modifyItem`.

### `delete`

Request: `item`, optional `baseContentVersion` and `baseMetaVersion`. Reply: ok. Deleting a folder
deletes everything below it. `not_found` is reported as an error; the extension treats it as success
because the system may replay a delete.
Backs `deleteItem`.

### `changes`

Request: optional `since` (an anchor from a previous reply).
Without `since`, the reply carries only `anchor`, the current position (backs `currentSyncAnchor`).
With `since`, the reply carries `anchor` (the new position), `items` (created or updated since),
and `deleted` (ids removed since). Anchors are opaque strings; the daemon replies `invalid` for one
it no longer knows, which makes the system re-enumerate. Backs `enumerateChanges`.

The host app asks the system to call `enumerateChanges` with `signalEnumerator(for: .workingSet)`
after the daemon has recorded remote changes.

## Not in version 1

- Streaming progress for large transfers (the extension reports 0 then 1 on its `Progress`).
- Pinning, trash, versions, and extended attributes. Extended attributes on files inside the domain
  are kept by the system on its own copy only.
- Authentication on the socket: the group container directory (mode 0700, owner only) is the whole access control.
