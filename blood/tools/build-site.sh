#!/bin/sh
# Builds the page into a folder: tools/build-site.sh folder
# Needs what tools/build-wasm.sh needs, and the impulse responses scripts/fetch-bear-data.sh downloads.
set -e
mkdir -p "$1/data"
site="$(cd "$1" && pwd)"
cd "$(dirname "$0")/.."
tools/build-wasm.sh "$site"
cp -R web/. "$site/"
rm -f "$site/blood-ui/README.md"
resources=../src/AdmBw64Player.Core/Ear/Resources
cp $resources/2094_common_definitions.xml $resources/Design_5200_100_random.dat ../build/bear/default_small.tf "$site/data/"
