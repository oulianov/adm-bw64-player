#!/bin/sh
# Builds the page into a folder: tools/build-site.sh folder
# Needs what tools/build-wasm.sh needs, and the impulse responses scripts/fetch-bear-data.sh downloads.
set -e
mkdir -p "$1"
site="$(cd "$1" && pwd)"
cd "$(dirname "$0")/.."
tools/build-wasm.sh "$site"
cp -R web/. "$site/"
rm -f "$site/blood-ui/README.md"
tools/copy-data.sh "$site/data"
