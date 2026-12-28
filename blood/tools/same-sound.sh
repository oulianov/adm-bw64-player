#!/bin/sh
# Checks that this system renders the same samples as every other: 10 seconds of the demo, down to the last bit.
# Needs the impulse responses scripts/fetch-bear-data.sh downloads.
set -eu
cd "$(dirname "$0")/.."
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
resources=../src/AdmBw64Player.Core/Ear/Resources
cp $resources/2094_common_definitions.xml $resources/Design_5200_100_random.dat ../build/bear/default_small.tf "$work/"
if command -v cygpath >/dev/null; then work="$(cygpath -m "$work")"; fi
export ADM_PLAYER_DATA="$work"
blood build cli --release -o "$work/render.exe"
checksum() { if command -v sha256sum >/dev/null; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d ' ' -f 1; }
result=0
while read -r output expected; do
    "$work/render.exe" demo "$work/out.raw" --to "$output" --as raw --start 20 --length 10 </dev/null
    if [ "$(checksum "$work/out.raw")" = "$expected" ]; then echo "$output: same samples"; else echo "$output: other samples"; result=1; fi
done <<END
Binaural babdd093f55e9dd2def44cd8bd3c411245eb178790fbd3196fb65397994073cb
5.1 92d142ee89b620d42c76faa1e76b7d478d98245447112e31c4b65e44e494ac88
7.1.4 9a5fae3521aeb09e43b8c1176d924c6d983bd6c8f70a8428d122bb48a4cda9d6
22.2 d4ec23ec385f0676f41d760f7227594a2b589efe8acfba2c6788494d1b385c55
END
exit $result
