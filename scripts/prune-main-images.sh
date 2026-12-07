#!/usr/bin/env bash
# Deletes the oldest `main-<sha>` versions of one container package so only the newest KEEP remain.
#
# Only a version whose every tag is `main-` plus a full commit sha is a candidate. A version that carries
# a release tag, `latest`, any other tag, or no tag at all is never touched, so a release can't lose its
# image to this script even when a tag was added to a main build later.
#
# A version that carries any tag in KEEP_TAGS is never deleted, however old it is. The workflow passes the
# build it just deployed, so a re-run of an old run that deploys an old commit can't delete what it deployed.
#
# usage: prune-main-images.sh <package name, like drive-api>
# Env:   OWNER (lowercase user or organization that owns the package), GH_TOKEN,
#        KEEP (how many main builds to keep, default 20),
#        KEEP_TAGS (space separated tags that are never deleted, default none)
# Exit:  0 pruned or nothing to prune, 1 on any failed call
set -euo pipefail

if [[ $# -ne 1 ]]; then
  echo "usage: $0 <package name>" >&2
  exit 64
fi
package="$1"
: "${OWNER:?OWNER is required}"
keep="${KEEP:-20}"
if [[ ! "$package" =~ ^[a-z0-9][a-z0-9._-]*$ ]]; then
  echo "prune-main-images: unexpected package name '${package}'" >&2
  exit 64
fi
if [[ ! "$OWNER" =~ ^[a-z0-9][a-z0-9-]*$ ]]; then
  echo "prune-main-images: OWNER must be lowercase, got '${OWNER}'" >&2
  exit 64
fi
if [[ ! "$keep" =~ ^[1-9][0-9]*$ ]]; then
  echo "prune-main-images: KEEP must be a positive number, got '${keep}'" >&2
  exit 64
fi

keep_tags=()
if [[ -n "${KEEP_TAGS:-}" ]]; then
  read -r -a keep_tags <<< "$KEEP_TAGS"
  for tag in "${keep_tags[@]}"; do
    if [[ ! "$tag" =~ ^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$ ]]; then
      echo "prune-main-images: KEEP_TAGS has an entry that is not a tag" >&2
      exit 64
    fi
  done
fi
keep_tags_json="$(jq -cn '$ARGS.positional' --args ${keep_tags[@]+"${keep_tags[@]}"})"

# The two owner kinds have different endpoints for the same package.
owner_type="$(gh api "users/${OWNER}" --jq .type)"
case "$owner_type" in
  User) base="users/${OWNER}/packages/container/${package}/versions" ;;
  Organization) base="orgs/${OWNER}/packages/container/${package}/versions" ;;
  *)
    echo "prune-main-images: unexpected owner type '${owner_type}' for ${OWNER}" >&2
    exit 1
    ;;
esac

# One JSON object per version, so paging needs no merging of arrays.
versions="$(gh api --paginate "$base" \
  --jq '.[] | {id: .id, created_at: .created_at, tags: (.metadata.container.tags // [])}')"

# Newest first; the first KEEP stay, the rest are deleted.
doomed="$(jq -rs --argjson keep "$keep" --argjson keep_tags "$keep_tags_json" '
  map(select((.tags | length) > 0 and all(.tags[]; test("^main-[0-9a-f]{40}$"))))
  | sort_by(.created_at) | reverse
  | .[$keep:][]
  | select(.tags | any(. as $t | $keep_tags | index($t)) | not)
  | "\(.id) \(.tags | join(","))"' <<< "$versions")"

if [[ -z "$doomed" ]]; then
  echo "prune-main-images: ${package} has no more than ${keep} main builds, nothing to delete"
  exit 0
fi

while read -r id tags; do
  if [[ ! "$id" =~ ^[0-9]+$ ]]; then
    echo "prune-main-images: unexpected version id '${id}'" >&2
    exit 1
  fi
  gh api -X DELETE "${base}/${id}"
  echo "prune-main-images: deleted ${package} version ${id} (${tags})"
done <<< "$doomed"
