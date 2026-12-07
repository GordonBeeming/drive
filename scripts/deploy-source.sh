#!/usr/bin/env bash
# Decides what a deployment may take and from where, and refuses every pairing that is not on the list.
#
#   source   what is deployed                 environment   image tag looked up   attestation signed by
#   release  a released version (1.2.3)       prod only     1.2.3                 release.yml
#   main     a commit of the default branch   dev only      main-<sha>            main.yml
#
# A release never goes to dev and a main build never goes to prod, so prod only ever runs what went through
# the release job's signing and review. The pairing is checked here, in one place, so the workflow steps
# after it can trust the outputs.
#
# usage: deploy-source.sh <environment> <release|main> <version or full commit sha>
# Env:   REPOSITORY (owner/name), DEFAULT_BRANCH, GITHUB_OUTPUT (default: stdout)
# Out:   image_tag, commit (the commit for `main`; empty for `release`, whose tag the caller resolves),
#        signer_workflow, source_refs (space separated: the refs the attestation may have been made on)
# Exit:  0 allowed, 1 refused, 64 usage
set -euo pipefail

if [[ $# -ne 3 ]]; then
  echo "usage: $0 <environment> <release|main> <version or commit>" >&2
  exit 64
fi
environment="$1"
source_kind="$2"
reference="$3"
: "${REPOSITORY:?REPOSITORY is required}"
: "${DEFAULT_BRANCH:?DEFAULT_BRANCH is required}"
out="${GITHUB_OUTPUT:-/dev/stdout}"

refuse() {
  echo "deploy-source: $1" >&2
  exit 1
}

case "$environment" in
  dev | prod) ;;
  *) refuse "unknown environment '${environment}'; the environments are dev and prod." ;;
esac

case "$source_kind" in
  release)
    [[ "$environment" == prod ]] || refuse "a release goes to prod only, not ${environment}."
    [[ "$reference" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || refuse "version must look like 1.2.3, got '${reference}'."
    image_tag="$reference"
    commit=""
    signer_workflow="${REPOSITORY}/.github/workflows/release.yml"
    # The release runs from its tag (pushed release) or from the default branch (dispatched release).
    source_refs="refs/tags/v${reference} refs/heads/${DEFAULT_BRANCH}"
    ;;
  main)
    [[ "$environment" == dev ]] || refuse "a build of ${DEFAULT_BRANCH} goes to dev only, not ${environment}."
    [[ "$reference" =~ ^[0-9a-f]{40}$ ]] || refuse "commit must be a full 40 character lowercase sha, got '${reference}'."
    image_tag="main-${reference}"
    commit="$reference"
    signer_workflow="${REPOSITORY}/.github/workflows/main.yml"
    source_refs="refs/heads/${DEFAULT_BRANCH}"
    ;;
  *) refuse "unknown source '${source_kind}'; the sources are release and main." ;;
esac

echo "deploy-source: ${source_kind} ${reference} to ${environment} (image tag ${image_tag})"
{
  echo "image_tag=${image_tag}"
  echo "commit=${commit}"
  echo "signer_workflow=${signer_workflow}"
  echo "source_refs=${source_refs}"
} >> "$out"
