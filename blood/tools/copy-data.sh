#!/bin/sh
# Copies the files the player reads into a folder: tools/copy-data.sh folder
# Needs the impulse responses scripts/fetch-bear-data.sh downloads.
set -eu
mkdir -p "$1"
to="$(cd "$1" && pwd)"
cd "$(dirname "$0")/.."
cp -R data/* ../build/bear/default_small.tf "$to/"
