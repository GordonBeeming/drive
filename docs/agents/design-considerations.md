# Design considerations for this repo

Answer these on top of the shared lists whenever a plan, spec or change touches the area.

## Authorisation

- Every route resolves ids through the mount-membership check. A handler never loads a node, version, upload session or lease by id and uses it before the check has tied it to a mount the caller belongs to.
- A mount or node the caller cannot see returns `404`, never `403`. A change that lets the two be told apart is a leak.
- Every new route gets a crossing test: a second user asks for the first user's id and gets `404`.

## Leases and uploads

- A lease is never trusted from local state. Any write, and any decision to keep a file writable, asks the server.
- Commit and intent are idempotent, keyed by the upload session id. Re-sending a chunk the server has is a no-op.
- A commit compares the base version and returns `409 version_conflict` instead of overwriting.
- The only copy of an edit is never deleted. Losing a lease with undeclared local edits produces a conflict copy.

## Limits and failure shape

- Request bodies stay under 8 MB, chunks under 4 MB, chunk lists under 100,000 entries, lease batches under 1,000 nodes. New routes state their bound and answer a breach with `400 limit_exceeded`.
- Errors are problem details with a stable `code` from `ErrorCodes`. New codes are added; existing ones never change meaning. Nothing internal appears in a message.
- Listings and feeds page at 500 with a cursor.

## Background work

- Everything a daemon loop or server sweep does can run twice, and can be interrupted and resumed.
- Server sweeps delete only what a fresh query still finds expired, and skip chunks younger than 48 hours.

## Client code

- `Drive.Contracts`, `Drive.Sync` and its adapters stay trim and AOT compatible: no reflection-driven serialisation, no EF Core on the client.
- JSON goes through `DriveJsonContext`. A new DTO is added to it in the same change.

## Public repository

- Nothing client-identifying and nothing secret is committed: no customer names, tenant ids, subscription ids, tokens, keys or real addresses. Use placeholders.
- Development passwords in the AppHost are for local containers only.
