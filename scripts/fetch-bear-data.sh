#!/bin/sh
# Downloads the impulse responses the binaural render uses, published with the BEAR
# (https://github.com/ebu/bear), into build/bear, where the player looks for them.
#   scripts/fetch-bear-data.sh         1.3 MB: one head orientation
#   scripts/fetch-bear-data.sh full    235 MB: 180 head orientations, so the room stays put with head tracking
set -eu

root="$(cd "$(dirname "$0")/.." && pwd)"
release="https://github.com/ebu/bear/releases/download/v0.0.1-pre"

case "${1:-small}" in
    small)
        name=default_small.tf
        url="$release/default_small_v1.1.tf"
        sha256=2afd36456dd45c1fc5f2abf94a19e945fbf40595d2a331669934e94c46cd1101
        ;;
    full)
        name=default.tf
        url="$release/default_v1.1.tf"
        sha256=171acae2159e60ffe9d705abc16a79be129ecd06d37186fae413a265b6ed71e8
        ;;
    *)
        echo "usage: $0 [small|full]" >&2
        exit 2
        ;;
esac

checksum() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | cut -d ' ' -f 1
    else
        shasum -a 256 "$1" | cut -d ' ' -f 1
    fi
}

target="$root/build/bear/$name"
if [ -f "$target" ] && [ "$(checksum "$target")" = "$sha256" ]; then
    echo "Already there: $target"
    exit 0
fi

mkdir -p "$root/build/bear"
curl -fL -o "$target.part" "$url"
if [ "$(checksum "$target.part")" != "$sha256" ]; then
    rm -f "$target.part"
    echo "The download does not match the expected checksum." >&2
    exit 1
fi
mv "$target.part" "$target"
echo "Downloaded $target"
