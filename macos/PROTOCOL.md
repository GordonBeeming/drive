# Extension and helper protocols

Two sockets, both Unix domain sockets in the app group container, both served by the sync daemon
(`src/Drive.Sync.FileProvider`):

| socket | client | purpose |
|---|---|---|
| `d.sock` | the File Provider extension (sandboxed Swift shim) | one request per File Provider callback |
| `h.sock` | the host app's helper mode (`Drive helper --socket <path>`) | what only a process with the app's identity can do: domains, download, evict, signal |

The Swift on both sides is a thin shim with no sync logic. Swift types are in `macos/Shared/Wire.swift`,
`macos/Shared/Framing.swift` and `macos/Drive/Helper.swift`; the daemon's are in
`src/Drive.Sync.FileProvider/Wire` and `src/Drive.Sync.FileProvider/Host`.

## Transport

- `SOCK_STREAM` at `<app group container>/d.sock` and `h.sock`. The container is
  `~/Library/Group Containers/<TEAMID>.dev.drivesync/`. A sandboxed process finds it with
  `containerURL(forSecurityApplicationGroupIdentifier:)`. The daemon learns the path by running
  `Drive socket-path` from the host app (`DRIVE_HOST_APP`, default `/Applications/Drive.app`), or from
  `DRIVE_GROUP_CONTAINER` when set; no team id is written in any committed file.
- `sockaddr_un.sun_path` holds 103 usable bytes and the container path is already about 70, so the socket file
  names stay short and nothing is nested under the container. The daemon refuses to start when the path is too long.
- The daemon creates both sockets (unlinking a stale file) with mode 0600. The container directory only exists after a
  process holding the group entitlement has asked for it; running `Drive socket-path` is that process.
- `d.sock`: one request per connection from the extension (connect, send, read the reply, close). The daemon also
  accepts several in a row on one connection. The extension bounds connect at 2 s and reads and writes at 30 s, except
  for `fetch`, `create` and `modify`, which move content and get 1800 s: a fetch waits while the daemon downloads.
- `h.sock`: one long-lived connection, opened by the helper and kept for as long as the daemon runs.

## Framing (both sockets)

```
frame         := header-length  header-json  payload
header-length := 4 bytes, unsigned, big-endian, 1 .. 1048576
header-json   := UTF-8 JSON object, exactly header-length bytes
payload       := raw bytes, exactly header-json.payload bytes (0 when absent)
```

Unknown JSON fields are ignored on both sides. File content crosses the socket as the payload, in 1 MiB pieces.

## Extension protocol (`d.sock`), version 2

Request header:

| field | type | notes |
|---|---|---|
| `v` | int | `2`. Anything else is refused with `invalid`. |
| `id` | uint64 | chosen by the extension, echoed in the reply |
| `op` | string | `hello`, `stat`, `list`, `fetch`, `create`, `modify`, `delete`, `changes` |
| `domain` | string | the File Provider domain identifier, which is the mount's id (two mounts can share a name, and a name as identifier would make them one domain). The name is only the domain's display name, with the first 8 characters of the id appended when another domain already has that display name, so the folders under `~/Library/CloudStorage` stay distinguishable. `DRIVE_FILEPROVIDER_DOMAIN_IDS=name` identifies domains by mount name instead, for development machines where macOS already holds consent for that name. One daemon serves every attached mount and routes on this. A domain with no attached mount gets `unavailable`. |
| `payload` | uint64 | bytes following the header, default 0 |

Reply header: `v`, `id`, `ok`, `error` (`{code, message}`), `payload`, plus the fields each operation lists.

Item (`WireItem`):

| field | notes |
|---|---|
| `id` | opaque, stable for the life of the item; `root` is the domain's root folder. For an item the engine knows it is the engine's node id; an item made on this Mac before the engine knew it has a `p...` id (or `w...` when the daemon found it in the folder first). |
| `parent` | id of the containing folder; the root's parent is `root` |
| `name` | verbatim from the server; the root's name is empty (the extension substitutes a display name, because the system aborts on an empty file name) |
| `kind` | `file` or `dir` |
| `size`, `mtime` | bytes (0 for a folder); seconds since the Unix epoch |
| `contentVersion` | `s<server version number>` while the content is the server's, `h<16 hex of the content hash>` for content made on this Mac. The system compares it to tell whether content changed. |
| `metaVersion` | `m<sequence>`; changes on rename or move |

Error codes: `not_found`, `exists`, `pending_upload`, `version_conflict`, `not_empty`, `invalid`, `unavailable`, `internal`. The extension maps them:
`version_conflict` to `.localVersionConflictingWithServer` (`.unsyncedEdits` before macOS 26), `not_found` to `.noSuchItem`, `exists` to `.filenameCollision`, `pending_upload` to `.unsyncedEdits` with the message as the
localized description, `unavailable` and any socket failure to `.serverUnreachable`, `internal` and `invalid` to
`.cannotSynchronize`; `invalid` on `changes` becomes `.syncAnchorExpired`. `.serverUnreachable` and `.cannotSynchronize`
are the kind the system parks until told they are resolved, which is why the daemon asks the helper to resolve them each
time a mount starts. `pending_upload` uses a code outside that list so the next open after the other device's upload
commits needs nothing more. On this macOS the process that opened the file sees `ETIMEDOUT` ("Operation timed out") for
every code tried (`.cannotSynchronize`, `.serverUnreachable`, `.unsyncedEdits`,
`.providerDomainTemporarilyUnavailable`, `EBUSY`, `NSFileLockingError`), so the message reaches logs and Finder's
sync status, not the failing `open`.

### `hello`

Reply: `anchor`.

### `stat`

Request: `item`. Reply: `item`. Errors: `not_found`. Backs `item(for:)`.

### `list`

Request: `parent`, optional `cursor`, optional `limit` (default 500, capped at 1000). Reply: `items` ordered by name and
`cursor` (the last name) only when more remain. Errors: `not_found`. Backs `enumerateItems`.

### `fetch`

Request: `item`. Reply: `item` and `payload` = size followed by that many content bytes. The daemon reports the open to the
engine, waits for it to download the file, and streams the bytes. Errors: `not_found` (also a folder), `pending_upload`
(another device has declared an upload of this file and has not committed it; the message says so), `unavailable` (the
download failed, usually offline). Backs `fetchContents`.

### `create`

Request: `parent`, `name`, `kind`, optional `mtime`, optional `mayExist`; for a file `payload` = size followed by the
content. Reply: `item`. Errors: `not_found` (parent), `exists`.

- `mayExist` is set when the system replays a create (after a domain reset or an interrupted upload). An item with that
  parent and name is returned as it is and its content is not overwritten; the system compares versions and follows up
  with a `modify`.
- The daemon may already have found the file in the domain folder itself (see "Local changes"). The system's report then
  adopts that item, keeping its id; if the content differs it is uploaded again.

Symlinks are not representable; the extension refuses to create one. Backs `createItem`.

### `modify`

Request: `item`, `fields` (any of `contents`, `name`, `parent`, `mtime`) and the values for the fields listed; `contents`
means `payload` = size and the new content. Reply: `item`. Errors: `not_found`, `exists` (rename onto an existing name),
`invalid` (a folder into itself).

A modify whose `baseContentVersion` is not the item's current `contentVersion` is based on content the file has moved past. While
newer content of this device's own is waiting for upload it is a replay of an earlier save and is ignored (the reply carries the
current item). Otherwise a remote version arrived under the edit, and the reply is `version_conflict`: uploading it as the next
version would silently replace that version, so the system keeps the edit itself. `contentMtime` (the delivered content's
modification time) lets the daemon tell a delivery older than a save already in the folder from a newer one. Content equal to what the daemon already has (the folder
poll saw the edit first, or the system replays a modify) changes nothing, so it is not uploaded twice. Backs `modifyItem`.

Every modify also carries `name` and `parent`, the item's name and folder as the system sees them, whether or not they are listed in
`fields` (they only rename or move when listed). When the item is gone from the daemon (another device deleted it) and the modify
carries `contents`, the daemon answers `ok` with the item re-made under the same id as a new file with those contents, never `not_found`:
the system deletes the local file on `noSuchItem`, and the bytes in this request are not among the changes it protects.

### `delete`

Request: `item`, `baseContentVersion`, `baseMetaVersion`, `recursive` (the system's own option). The delete is refused with `version_conflict` when either base version is not the item's current one (the extension answers `.deletionRejected`, so the system puts the item back), and a folder that has children is refused with `not_empty` unless `recursive` is true (`.directoryNotEmpty`), so a child the system has not listed yet is not deleted with its parent. `not_found` is an error, which the extension treats as
success because the system may replay a delete. Backs `deleteItem`.

### Working set

`list` with `parent` `working-set` returns every item, in id order, paged with `cursor`, for `enumerateItems(for: .workingSet)`.
Apple's documentation says a replicated provider's working set must include the materialised items, or every item when they are
not tracked; every item is a superset that needs no bookkeeping.

### `changes`

Without `since`: reply `anchor`, the current position (backs `currentSyncAnchor`). With `since`: reply `items` (created
or updated), `deleted` (ids removed), `anchor` (the position the reply reaches) and `more` (true when the page was cut at
1000 items and another request with the new `anchor` continues; the extension passes it as `moreComing`).

`workingSet` (bool, optional) is true when the working-set enumerator is asking. The daemon notes the folders such a reply
carries and the anchor it ends at, and takes the next working-set request as the answer: `since` at or past that anchor means
the reply arrived and those folders are delivered; an earlier `since` is a retry of a lost reply and they are not. A delivered
folder is moved after any child added to it later, so the next working-set request reports its new version; a folder not
delivered keeps its place ahead of its children. Container enumerators filter this same feed to their folder, so they leave
`workingSet` out, and an extension that never sends it is treated as never delivering folders.

An anchor is `<catalog epoch>.<sequence>`. An anchor from another epoch (the catalog was recreated), from the future, or
older than the pruned history is refused with `invalid`, which becomes `.syncAnchorExpired` and makes the system
re-enumerate. The feed is driven by what the engine does: placeholders it materialises, versions it downloads, files it
removes or moves. Items the system itself created, modified or deleted are not echoed back. Backs `enumerateChanges`;
after the daemon changes the catalog it asks the helper to signal the working set so the system calls it.

## Local changes

The system reports edits, creates, renames and deletes to the extension on its own schedule. Measured here, edits of
files the system holds arrive within seconds, but a new file can take many minutes to be noticed (see the notes at the end
of this file). So the daemon, which is not sandboxed, looks at the domain folder itself:

- Every file the system holds content for is polled by size and modification time (default every second, less often for a
  very large tree). A change is reported to the engine at once; a hash comparison with the content the engine last saw
  decides whether it really changed. Afterwards the system's own `modify` for the same bytes is a no-op.
- A folder whose modification time changed is read, and a file in it that the catalog does not know and that stays the
  same for a second is registered and reported to the engine as created. An editor's temporary file is gone before then.
  The system's later `create` adopts the item. If the file vanishes before the system ever reports it, it is forgotten.
- Deletes and renames are taken from the extension only.

## Detach and attach

Detach stops the engine, removes the link and the domain, deletes the attachment row, and only then discards the adapter's
catalog, so a kill in between leaves state nobody owns (removed at the next start and before the next attach) and never an
attachment whose local side is empty. A catalog created at open sets `StateWasReset` on the adapter, which the engine can use to
tell "this adapter has nothing yet" from "the user deleted everything".

## Helper protocol (`h.sock`), version 1

The daemon starts the helper (`<host app>/Contents/MacOS/Drive helper --socket <h.sock>`), restarts it with a backoff when
it exits, and kills it when the daemon stops. The helper dials the daemon; when the connection ends the helper exits.

The helper sends one `hello` request. After the daemon's reply the daemon sends requests and the helper answers each with
a reply carrying the same `id`. Requests are handled concurrently and answered in any order.

Request: `v`, `id`, `op`, and as the operation needs `domain`, `displayName`, `items` (item ids, as on the wire above) and
`target`. Reply: `v`, `id`, `ok`, `error`, `path`, `failed` (`[{item, message}]`).

| op | request | reply |
|---|---|---|
| `add-domain` | `domain`, `displayName` | `path`: the user-visible folder. Idempotent. Waits until the folder exists. |
| `remove-domain` | `domain` | ok. A missing domain is ok. |
| `domain-path` | `domain` | `path`, or none when there is no such domain |
| `download` | `domain`, `items` | `failed`: items the system could not download or did not answer for within 30 s (an item it has not heard of yet). Up to 16 requests run at once; a project pull sends batches of 200. |
| `evict` | `domain`, `items` | `failed`: items that could not be evicted (the system refuses an item with unsynced changes) |
| `signal` | `domain`, `target` (`working-set`, `root` or an item id) | ok |
| `resolve-errors` | `domain` | ok. Tells the system the problems behind its backoff are over. |
| `request-modification` | `domain`, `items` | `failed`. Asks the system to call `modifyItem` for edited files, so its idea of the file catches up with the daemon's. |

## Behaviour of the system that shaped this

- A new domain's first read from any app is gated by a macOS consent prompt (`kTCCServiceFileProviderDomain`, per client
  app and per domain identifier). The read blocks until it is answered. Unattended runs must use a domain that was approved
  before; `scripts/macos-fileprovider-smoke.sh` defaults to the mount name `DriveTest`.
- The extension must be registered (`pluginkit -a <appex>`) before a domain is added, and the user must have enabled it
  under System Settings, General, Login Items & Extensions, File Providers.
- The daemon registers the domain's request handler before it adds the domain, because the system asks the extension
  about the new domain at once and an `unavailable` answer starts a backoff that lasts minutes.
- Opening a placeholder from a process whose tree has dataless materialisation switched off fails with `EDEADLK`.
  `scripts/macos-materialize-exec.py` turns it back on for a command.
- `NSFileProviderItem.contentPolicy` is `.downloadEagerlyAndKeepDownloaded` for files with `keepDownloaded: true`.
  The daemon sets this optional flag on local saves and downloads, then clears it before eviction.
  Folders and items without the flag use `.downloadLazily` to avoid fetching whole trees on upgrade.
- Notifications about file system changes in the domain folder (FSEvents) are delayed by seconds and sometimes coalesced
  or dropped, which is why edits are found by polling and the events are only hints.

## Not in version 2

- Progress for large transfers (the extension reports 0 then 1 on its `Progress`).
- Pinning, trash, versions and extended attributes.
- Importing an existing folder into a domain (`drive mount attach --at <path>` refuses a path that exists and is not the
  link it would make).
- Authentication on the sockets: the group container directory and the socket mode (owner only) are the access control.
