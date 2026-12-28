#!/bin/sh
# Builds the player for the system this runs on and packs it into a folder: tools/build-desktop.sh folder [version]
#   macOS    adm-player-macos.zip, an app for Apple Silicon and Intel
#   Linux    adm-player-linux-x64.tar.gz or adm-player-linux-arm64.tar.gz
#   Windows  adm-player-windows-x64.zip, from Git Bash
# Needs the impulse responses scripts/fetch-bear-data.sh downloads. On Linux also what Blood's ui package needs, and patchelf.
set -eu
mkdir -p "$1"
out="$(cd "$1" && pwd)"
version="${2:-0.0.0}"
cd "$(dirname "$0")/.."
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

copy_data() {
    mkdir -p "$1"
    resources=data
    cp $resources/2094_common_definitions.xml $resources/Design_5200_100_random.dat ../build/bear/default_small.tf "$1/"
}

case "$(uname -s)" in
    Darwin)
        app="$work/ADM BW64 Player.app/Contents"
        mkdir -p "$app/MacOS"
        for cpu in arm64 x64; do blood build desktop --target macos-$cpu --release -o "$work/$cpu"; done
        lipo -create "$work/arm64" "$work/x64" -output "$app/MacOS/adm-player"
        copy_data "$app/Resources/data"
        sed "s/VERSION/$version/" desktop/Info.plist > "$app/Info.plist"
        codesign --force --sign - "$work/ADM BW64 Player.app"
        ditto -c -k --keepParent "$work/ADM BW64 Player.app" "$out/adm-player-macos.zip"
        ;;
    Linux)
        case "$(uname -m)" in aarch64) cpu=arm64 ;; *) cpu=x64 ;; esac
        folder="$work/adm-player-linux-$cpu"
        mkdir -p "$folder/lib"
        blood build desktop --release -o "$folder/adm-player"
        # The renderer of the window comes along; everything else is part of a desktop
        cp /usr/local/lib/libwgpu_native.so "$folder/lib/"
        patchelf --set-rpath '$ORIGIN/lib' "$folder/adm-player"
        copy_data "$folder/data"
        tar -czf "$out/adm-player-linux-$cpu.tar.gz" -C "$work" "adm-player-linux-$cpu"
        ;;
    *)
        folder="$work/adm-player-windows-x64"
        mkdir -p "$folder"
        blood build desktop --release -o "$(cygpath -m "$folder/adm-player.exe")"
        # A fresh Windows does not have the C runtime
        cp "$(cygpath "$SYSTEMROOT")/System32/vcruntime140.dll" "$folder/"
        copy_data "$folder/data"
        rm -f "$out/adm-player-windows-x64.zip"
        (cd "$work" && 7z a -bso0 "$(cygpath -m "$out/adm-player-windows-x64.zip")" adm-player-windows-x64)
        ;;
esac
