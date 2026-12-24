#!/usr/bin/env bash
# Fetches the official WebAssembly test suite (github.com/WebAssembly/spec, Apache-2.0) into
# $ONEWASM_SPEC_SUITE, one folder per pinned release, and the threads proposal's tests. Only the tests and licence files are checked out:
# the blob filter and sparse checkout keep the rest of that repository from being downloaded.
set -euo pipefail

: "${ONEWASM_SPEC_SUITE:?set ONEWASM_SPEC_SUITE to a folder outside this checkout}"
repo_root=$(cd "$(dirname "$0")/../.." && pwd -P)
mkdir -p "$ONEWASM_SPEC_SUITE"
dest=$(cd "$ONEWASM_SPEC_SUITE" && pwd -P)
case "$dest/" in
  "$repo_root"/*) echo "ONEWASM_SPEC_SUITE must be outside the checkout" >&2; exit 1 ;;
esac

fetch() { # folder commit [repository]
  local dir="$dest/$1"
  if [ -f "$dir/.complete" ] && [ "$(cat "$dir/.complete")" = "$2 core legacy" ]; then
    echo "$1: present"
    return
  fi
  git init -q "$dir"
  git -C "$dir" config core.autocrlf false
  git -C "$dir" remote remove origin 2>/dev/null || true
  git -C "$dir" remote add origin "https://github.com/WebAssembly/${3:-spec}"
  # On standard input: Git Bash on Windows rewrites arguments that start with a slash into Windows paths.
  printf '%s\n' '/test/core/' '/test/legacy/' '/LICENSE' '/test/LICENSE' | git -C "$dir" sparse-checkout set --no-cone --stdin
  git -C "$dir" fetch -q --depth 1 --filter=blob:none origin "$2"
  git -C "$dir" checkout -q --detach "$2"
  local count
  count=$(find "$dir/test/core" -name '*.wast' | wc -l)
  [ "$count" -gt 0 ] || { echo "$1: no test scripts were checked out" >&2; exit 1; }
  echo "$2 core legacy" > "$dir/.complete"
  echo "$1: $((count)) test scripts"
}

fetch wg-1.0 977f97014c962f7bd1291fcc6d28b41a924882bf
fetch wg-3.0 9d36019973201a19f9c9ebb0f10828b2fe2374aa
# The threads proposal (same licence), for shared memories and atomics.
fetch threads cc535ada1aa21cfaa3cabf3ac73b89acef78a0a0 threads
