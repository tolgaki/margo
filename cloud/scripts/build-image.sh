#!/bin/sh
# Build the Margo Cloud image (cloud/Dockerfile) in Azure Container Registry from the repository root. Tags are immutable
# (version + commit + time), so an agent version always names exactly what it runs.
#
# What is uploaded is a snapshot of what git holds, never the working tree. A file git ignores (trace logs such as
# calls.jsonl, events.jsonl and host.log, local configuration) is not in the snapshot, and neither is an edit git has
# been told to hide (skip-worktree or assume-unchanged, as a --link install's filled-in preferences may be): the
# snapshot carries the committed version of those files. .dockerignore is a second line, for a hand-run build.
. "$(dirname -- "$0")/lib.sh"
need AZURE_CONTAINER_REGISTRY_ENDPOINT

git -C "$REPO" rev-parse --verify -q HEAD >/dev/null || die "not a git checkout; the image is built from a git snapshot"

registry=$(printf '%s' "$AZURE_CONTAINER_REGISTRY_ENDPOINT" | cut -d. -f1)
version=$(cat "$REPO/VERSION" 2>/dev/null || echo 0.0.0)
commit=$(git -C "$REPO" rev-parse --short HEAD)
source=HEAD

if [ -n "$(git -C "$REPO" status --porcelain)" ]; then
  [ "${ALLOW_DIRTY:-false}" = "true" ] || die "the checkout has uncommitted changes; commit them or set ALLOW_DIRTY=true for a test build"
  # A commit of the tracked files as they are now, without touching the index or the working tree. Untracked files
  # are not in it, and hidden (skip-worktree) edits still are not.
  source=$(git -C "$REPO" stash create)
  [ -n "$source" ] || source=HEAD
  [ "$source" = HEAD ] || commit="${commit}-dirty"
  say "test build: tracked changes included, untracked files left out"
fi

hidden=$(git -C "$REPO" ls-files -v | grep -c '^[a-zS] ' || true)
[ "$hidden" = 0 ] || say "$hidden file(s) are marked skip-worktree or assume-unchanged; the image gets their committed version"

[ -x "$REPO/tools/check-clean.sh" ] && { say "privacy check"; "$REPO/tools/check-clean.sh" >/dev/null || die "check-clean failed; not uploading this tree"; }

snapshot=$(mktemp -d)
trap 'rm -rf "$snapshot"' EXIT
git -C "$REPO" archive --format=tar -o "$snapshot/source.tar" "$source"
mkdir "$snapshot/context"
tar -xf "$snapshot/source.tar" -C "$snapshot/context"
rm -f "$snapshot/source.tar"

tag="${version}-${commit}-$(date -u +%Y%m%d%H%M%S)"
say "building margo-cloud:$tag in $registry from a snapshot of $source"
az acr build --registry "$registry" --image "margo-cloud:$tag" --file "$snapshot/context/cloud/Dockerfile" "$snapshot/context"
azd env set MARGO_IMAGE "$AZURE_CONTAINER_REGISTRY_ENDPOINT/margo-cloud:$tag" >/dev/null
say "image: $AZURE_CONTAINER_REGISTRY_ENDPOINT/margo-cloud:$tag"
