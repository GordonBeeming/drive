# Architecture

`drive` is a .NET 11 solution. It keeps a large folder tree in Azure Blob Storage and only the hot part on disk. Files are
placeholders until something opens them; opening one pulls its whole project down; new and changed
files upload on their own.

## Components

```
 Mac                                             Azure (one VNet, nothing public)
 ┌────────────────────────────┐                 ┌──────────────────────────────────────┐
 │ Finder / any app           │                 │ Container Apps (internal)            │
 │   │ open, save             │                 │   cloudflared ──► api  (+ migrate job)│
 │ Drive.app                  │   Cloudflare    │ Azure SQL        (private endpoint)  │
 │  └ File Provider extension │◄── Tunnel ─────►│ Blob Storage     (private endpoint)  │
 │   │ unix socket            │   HTTPS + JWT   │ Key Vault        (private endpoint)  │
 │ drive service (.NET, AOT)  │                 └──────────────────────────────────────┘
 │ drive (CLI)                │
 └────────────────────────────┘
```

| Project | Role |
| --- | --- |
| `Drive.Contracts` | Every DTO, error code, route and limit of the `/v1` API, the chunk pack wire format, the typed client interface `IDriveApi`, and the JSON source-generation context. Shared by the API, the CLI and the daemon. Trim and AOT compatible. |
| `Drive.Api` | ASP.NET Core API: Identity and JWT, EF Core on Azure SQL, Blob Storage. |
| `Drive.Api.Migrator` | Applies EF migrations; shipped as the Container Apps job that runs before the API rolls. |
| `Drive.Sync` | The sync engine: state store (SQLite), change feed consumer, leases, transfers, rules. |
| `Drive.Sync.Folder` | Plain-folder adapter (stub files and a file watcher) for tests, Aspire and headless use. |
| `Drive.Sync.FileProvider` | Socket server the macOS File Provider extension talks to. |
| `Drive.Cli` | The `drive` binary, published with Native AOT. It is the CLI and, through `drive service run`, the daemon. |
| `Drive.AppHost`, `Drive.ServiceDefaults` | Local orchestration with Aspire: SQL Server, Azurite, the API, the migrator and two daemons. |

The `drive` binary is built with globalisation support, not invariant globalisation: file name keys fold Unicode
normalisation the way macOS and the API do, which invariant mode silently turns off. It uses the system's ICU (part of
macOS; the `libicu` package on Linux), and the daemon refuses to start where normalisation does not work.

All sync logic lives in the .NET daemon so Windows and Linux adapters are later additions, not
rewrites. The Swift extension only translates File Provider callbacks into requests on a Unix socket. The domain does
not advertise Trash syncing (`supportsSyncingTrash = false`), and the extension answers the trash container with
"feature unsupported" without asking the daemon; a domain registered before that setting keeps the old one until it is
removed and added again.

## Vocabulary

These words mean one thing each, in code, docs and the API.

- **mount**: a named tree of nodes that can be shared with other users. A new mount is visible to its creator only.
- **node**: a file or a folder in a mount. Its id is minted by the client that creates it.
- **version**: one committed content state of a file node, numbered 1, 2, 3 and so on. It is an ordered list of chunks.
- **chunk**: a piece of a file, 256 KB to 4 MB, named by its SHA-256 and stored once per mount.
- **lease**: the right of one device to write a file. Everyone else holds a placeholder.
- **intent**: a device's declaration that it is about to upload a change, made against a base version.
- **device**: one registered machine acting for a user. Tokens carry the user and the device.
- **rule**: per-device settings for pull scope, ignore patterns, eviction and optional cleanup. The server never sees rules.

## The `/v1` API

Routes live in `Drive.Contracts/Routes.cs`. Every route except login and refresh needs a JWT. Errors are
RFC 9457 problem details with a stable `code` (`Drive.Contracts/Errors/ErrorCodes.cs`). A mount or node the
caller cannot see is `404`, never `403`. Clients send `Drive-Client-Version`; the API answers `426
client_too_old` below its minimum.

Limits (`DriveLimits`): pages of 500, chunks 256 KB minimum, 1 MB average, 4 MB maximum, requests at most
8 MB, at most 50,000 chunks per version (about 50 GB a file at the average chunk size), at most 1,000 nodes per batch lease, long-poll 25 seconds. A breach
is `400 limit_exceeded`.

## Leases

- A file is materialised and writable only on the device holding its lease.
- Opening a cold file requests the lease. If it is free, or held by a device with no declared intent, it is granted, and the previous holder receives a `LeaseRevoked` change on its feed and evicts its copy.
- Before uploading, the holder declares an intent with its base version. From then until the upload commits or the intent expires, other devices asking for the lease get `409 pending_upload` and their placeholder stays cold.
- An intent expires after 24 hours without upload progress. An owner can also unlock the file.
- A file with no committed version is leased only to the device that made it (recorded on the node). Any other device
  gets `409 pending_upload`, whether the maker's intent is live, its session was aborted, its intent lapsed, an owner
  unlocked the file or the sweep removed the lease, so no device is handed an empty file where content is on its way.
  A reader, which takes no lease, is told the same. If the maker never comes back, any writer can delete the file (it
  was seen at version 0), which frees the name. A file whose maker could not be recorded (made by an older API revision
  still serving during a deploy, with no feed entry or upload session left to name it) goes to the first device that
  declares an upload for it while nobody holds a live lease: it brings the content, so nothing empty is handed out. The
  cutover step records makers again on every deploy, after the older revision has stopped.
- A file appears on another device when its first version commits, never before. Until then the node is recorded but
  not put on disk (it is stored as not shown, which survives a restart), so nothing opens it as an empty file; a rename,
  move or delete of the node in that time is applied to the record alone. A committed empty file is shown like any other.
  Folders appear at once. A refusal by the platform to let a local file be read (a new File Provider domain can refuse the
  daemon its folder for minutes) is not an edit and not a deletion: the file is looked at again with backoff, nothing is
  evicted or kept as a conflict copy because of it, and it is warned about once per path while it lasts.
- A device that edited without the lease keeps its copy beside the file as `<name> (conflict <device> <date>)` and uploads it as a new file. The only copy of an edit is never destroyed.
- A lease is never trusted from local state: a write always asks the server first. A declare whose answer shows that
  the lease passed through another device since this device's last grant (the answer names the previous holder, or
  carries a generation other than the one this device still believed it held) gives up the edit as a conflict copy.
- A hot file's lease is renewed before it lapses, and only as the grant this device holds (`POST .../leases/renew` with
  the recorded generation): a renewal never takes the lease from another device. A refusal is settled against the
  local copy: a clean copy goes back to a placeholder, an edit becomes a conflict copy. Only a file whose lease this
  device never recorded asks the ordinary grant route, and a grant that turns out to have taken the lease from another
  device is judged the same way before it is owned.
- Opening a file that is already hot reads the local copy without asking the server while the lease is believed
  good (its recorded expiry is beyond the renewal window); the feed says when it is not. Otherwise the open renews the
  lease as above, and a refusal or an unreachable server still leaves the local copy usable for this open. Opens and their lease requests have their own
  download slots and go ahead of queued batches at the write gate, so a bulk download never makes an open wait.
- Bytes on disk that match the server's version (a folder attached with copies already in it, a file written back to
  what the server has) are adopted as the clean copy without a download, but their lease is marked unknown and asked
  for at once: the copy stays only if the lease is granted.
- A download carries the generation of the lease it was granted under. When the feed says this device lost that
  generation, the download installs nothing, even if the file was still a placeholder when the notice arrived.
- Evicting a file releases only the lease it held: a pull or download of the same file granted since the eviction
  began keeps its lease.
- What the feed says about a file while its upload is in flight (the lease taken at the upload's generation, a newer
  version committed elsewhere) is stored apart from the file's state and applied once the upload's answer is recorded,
  so a late answer cannot leave a writable copy behind.

## Delta sync

- The daemon splits each file into content-defined chunks (FastCDC, 256 KB / 1 MB / 4 MB), so an insert near the start moves one or two boundaries instead of all of them. Files under the minimum are one chunk.
- **Upload.** `POST /nodes/{id}/intent` carries the file hash and chunk list. The server answers with the chunks it lacks for that mount. The daemon sends only those with `PUT /uploads/{id}/chunks`, packed together up to 8 MB a request (see the chunk pack format in `ChunkPack.cs`). `POST /uploads/{id}/commit` verifies every chunk, then writes the version, its chunk list and the change in one transaction. It is safe to repeat.
- **Download.** `GET /versions/{id}/chunks` returns the chunk list; the daemon fetches chunks by hash, verifies each, reuses any it can copy from a version still on disk, and assembles the file.
- Chunks are deduplicated per mount, not across mounts, so membership checks stay simple.

## Change feed

Each device keeps a cursor per mount and long-polls `GET /mounts/{id}/changes?since={seq}`. Tree changes and
lease revocations both arrive this way. To start, read the mount (`headSeq`), list the tree, then follow the
feed from `headSeq`; every change is safe to apply twice. A cursor older than the pruned range gets `410
cursor_too_old`: list the tree again and restart from the new `headSeq`.

## Local safety

The engine only turns what it sees on disk into a server change when it can trust what it sees. Four rules carry
that, and every adapter takes part through the `IPlatformAdapter` seam.

**A missing path is a deletion only when the root vouches for it.** Before a mount reads its local tree, the
adapter's `CheckRootAsync` says whether the root is there and is this mount's. The folder adapter writes
`.drive-mount-id` at the root when a mount is attached (`EstablishRootAsync`) and refuses a root without it: an
unmounted volume, a moved folder or one restored from elsewhere puts the mount in the error state, nothing is
scanned or deleted, and the mount looks again every `RootRecheckInterval` until the root is back. An unmarked root
needs `drive reset`. When the adapter's own records are lost but the root is still marked (`LocalRootStatus.Reset`),
the engine re-reads the server and puts missing paths back as placeholders instead of deleting them. The File
Provider adapter has no root to lose; it reports `Reset` when its catalog was created afresh.

**Mass deletions wait for confirmation.** Local deletions are collected until none have turned up for
`DeleteSettlePeriod` and every path already reported has been looked at (for a bounded time), then judged together,
and the root is checked again first: if it is no longer this mount's,
everything is held, however little. A path under a folder that cannot be read right now (permissions, an I/O error)
is unknown, not missing, and is never deleted. The deletions are held when they cover at least `BulkDeleteMinimum`
nodes (100) and half of the mount, or at least three nodes and nearly all (90%) of it: status shows the mount as
`paused` with the count and a token naming the held set, nothing reaches the server, and
`drive confirm-deletes <mount> <token>` applies exactly that set: every node it showed and no other (a folder that
gained a file since stays held, and nothing else missing is deleted by the confirmation). A token for a set that has
since changed is refused, and confirmations queue, so two callers both get an answer. Every server delete carries
what this device saw (a file's version, or the count and digest of the nodes beneath a folder); the server refuses a
delete of anything else, nothing is deleted, and the engine lists the tree again so the user sees what is there. The dispatcher checks the root once more just before each
delete is sent. A held deletion clears by itself if the files come back. An ordinary
`rm -rf some-folder` stays under the limit and syncs. Only deletions inferred from the local disk are held; a
deletion that arrives from the server is always applied.

**Bytes only become a new version of a file when this device held its content.** Content found in a placeholder
(written into it, copied over it, or a hydrate that finished just before a crash) is adopted if it is the server's
version and otherwise kept beside the file as a conflict copy and uploaded as a new file. The engine checks the disk
before it applies a remote version or delete to a placeholder, and the adapter never empties a placeholder that has
content: it fails with `ConcurrentEditException` instead.

**Every multi-step change is ordered so a crash reads correctly.** The folder adapter records what a file is about
to become before the file changes (a new placeholder's stamp, a hydrated file's clean size and time, an evicted file's
placeholder mark) and then brings the change in with one atomic rename from a staging name beside it; the swap first
moves whatever is at the path aside (journalled, so a crash puts it back), checks that it is exactly the clean copy or
placeholder it expected, and only then renames the new file in; a save that replaced the file at any moment goes back
where it was and the operation fails with `ConcurrentEditException`. "Exactly the clean copy" means the same file
object (inode) with the same length and time, and bytes that hash to what was recorded; length and time alone are
never taken as proof, since a save can put both back. A file reads as clean only while it is the recorded file object
with its recorded change time. Every name a file of the user's is moved to for a moment, including the middle step of
a case-only rename, is journalled first; recovery runs once, before the adapter starts, and a moved-aside file that is
not in the journal is kept under a visible name, never deleted. After an upload the engine marks a file clean
through `MarkCleanAsync(path, committedHash, observedGeneration)`, which records nothing if the file is no longer the
content (`LocalState.Generation`) that was hashed, so a save landing as an upload completes is uploaded in its turn. A placeholder's marks
never move on their own: when a file is found under a new name by its stamp or its clean size and time, the adapter
reports the move but re-keys nothing until the engine has renamed the node and calls `MoveAsync`, so a restart in
between still sees a move, not a deletion. A new version for a placeholder only updates one that is still there
(`UpdatePlaceholderAsync` never creates one), so a placeholder the user moved or deleted is not brought back. The same
holds for a download and an eviction that finish after the user deleted the file: neither puts it back, and the
deletion is applied. A conflict copy keeps its row in the `Conflict` state, with the conflict
name stored, until the placeholder is back at the original path; on start these are finished before anything reads
a missing path. A crash at any step leaves the old clean file or the new placeholder, never a missing path and never
a file that looks edited.

Two more guards sit beside these. The folder adapter never follows a symbolic link: on Linux and macOS each
operation walks from the root with `openat(O_NOFOLLOW)` and acts on the last folder's descriptor, so a folder swapped
for a link, even mid-operation, cannot lead it outside the mount. Where those calls do not exist (Windows) it refuses
to change anything rather than act by path. A rename that must not replace anything uses the file system's exclusive
rename, and where that is missing a hard link (which also refuses a taken name atomically); a file on a file system with
neither is refused rather than renamed over a name that was checked a moment before. A rename that only changes case or normalisation is allowed only when the
destination is the source itself, never over a different file on a case-sensitive file system. And a server name that this file system treats as
the same file as a sibling's (case or Unicode normalisation only, as on macOS) is recorded as `Collided` and not
shown until the clash goes away; status lists it.

## Pull scope

A rule belongs to a mount attachment. Opening a cold file walks up to the nearest root marker and queues that
tree for download with batch lease requests. A folder that holds a no-pull marker is never a project root, whatever else it
holds: a file opened in it comes down alone, and a walk from further down stops there and takes only the files beside
the opened file.

## Project retention

A pull uses the nearest marker. The maintenance pass groups overlapping marked trees together, so a write
inside one package keeps its enclosing repository local. A no-pull marker stops activity crossing that
folder. A project inside it can have its own markers.

Drive records local activity in its state database. Opening a cold file and completing its download both
count, without changing the file's modification date. The sweep uses the latest activity in a project when
checking the mount's cold age. Where the adapter reports reliable reads, a recent read also protects the
project. File Provider can miss reads of local files, so it relies on the activity Drive can observe. Loose
files outside projects still require reliable read times for automatic eviction.

Eviction only turns clean, uploaded files into placeholders. Permanent removal of ignored items has a
separate age and defaults to off. When enabled, it checks both project activity and the ignored tree's own
timestamps. A package manifest inside an ignored dependency tree doesn't start another project.

## Failed changes

A change that fails for good (refused for the device's role, a request the server will never accept) stays on the
failed list with its reason. Another look at the same content (the adapter's content generation it failed with) does
not try it again; changing the file, deleting it, `drive retry`, or the device becoming a writer again does.

Renames reach the server in the order they were made. A rename whose name is still taken after waiting once for a
queued rename or delete that should free it moves its node to a stand-in name on the server first, which breaks a
cycle such as a swap of two names through a third. Until a rename made on this device has reached the server (or failed
for good), what the server says about that node's name (a creation change read late, a listing of the tree, another
device's move) does not undo it: the file keeps the user's name and follows the server's folder, unless the user's own
change moved it to another folder, which then wins when it is sent. A listing never removes a node it returned under
another folder along with the folder the user had put it in.

## Known behaviours

- **Safe save by rename.** An editor that saves by renaming the old file away (`doc` to `doc.bak`) and then renaming a new file into place (`doc.tmp` to `doc`) leaves the original node under the name `doc` with the new content as its next version, and a new node named `doc.bak` holding the old content. No data is lost, but the history of the old content is attached to `doc.bak`, not to `doc`.
- **A lease taken during an edit.** If another device takes a file's lease while this device has an edit that was not yet declared, the edit is kept as a conflict copy and the original returns to a placeholder, the same as when the revocation arrives on the feed first.

## Local development

`aspire run` from the repository root starts SQL Server and Azurite (both persistent containers), runs the
migrator, starts the API, then starts two daemons named `device-a` and `device-b`, each with its own state
directory and sync folder under the git-ignored `.dev/` folder. Ports and environment variable names are in
`src/Drive.AppHost/AppHost.cs` and `src/Drive.Contracts/DriveEnvironment.cs`.
