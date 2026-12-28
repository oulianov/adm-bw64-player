#!/bin/sh
# Builds the mpv-cavern submodule as the player's headless audio engine.
# The binary lands in legacy/build/mpv/mpv, where the player looks for it.
set -eu

root="$(cd "$(dirname "$0")/.." && pwd)"
source_dir="$root/mpv-cavern"
build_dir="$root/build/mpv"

if [ ! -f "$build_dir/build.ninja" ]; then
    meson setup "$build_dir" "$source_dir" \
        --buildtype=release \
        -Dlibmpv=false \
        -Dcplayer=true \
        -Dlua=disabled \
        -Djavascript=disabled \
        -Dmanpage-build=disabled \
        -Dhtml-build=disabled
fi

meson compile -C "$build_dir"
echo "Built $build_dir/mpv"
