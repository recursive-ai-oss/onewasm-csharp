#!/usr/bin/env bash
# Fetches the web-platform-tests files that WptTests runs (3-Clause BSD, nothing is committed).
# Usage: fetch-wpt.sh <folder>; then run the tests with ONEWASM_WPT=<folder>.
set -euo pipefail
revision=ffc4686d117de150daf1287809302e3edea82dc6
dest=${1:?usage: fetch-wpt.sh <folder>}
git init -q "$dest"
git -C "$dest" sparse-checkout set wasm/jsapi wasm/resources resources interfaces
git -C "$dest" fetch -q --depth 1 --filter=blob:none https://github.com/web-platform-tests/wpt "$revision"
git -C "$dest" checkout -q FETCH_HEAD
echo "$dest"
