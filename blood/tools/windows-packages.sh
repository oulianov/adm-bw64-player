#!/bin/sh
# Puts the packages of package.lock into the workspace, in blood/pkg: tools/windows-packages.sh, once, from Git Bash.
# On Windows, Blood does not compile C from a fetched package when a system header brings inline assembly, and the ones of
# the window do that. It compiles them as a part of the workspace. This changes the package files here: leave them out of commits.
set -eu
cd "$(dirname "$0")/.."
commit="$(sed -n 's/.*commit: "\(.*\)"/\1/p' package.lock | sort -u)"
# Their own tests need `verify`
paths="$(sed -n 's/^ *path: "\(.*\)"/\1/p' package.lock) pkg/verify"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
git init -q "$work"
git -C "$work" fetch -q --depth 1 https://github.com/anomalyco/blood.git "$commit"
git -C "$work" archive FETCH_HEAD $paths | tar -x
members="$(for path in $paths; do printf '"%s", ' "$path"; done)"
edit() { sed "$1" "$2" > "$work/edited" && cp "$work/edited" "$2"; }
edit "s#members: \[#members: [$members#" workspace.blood
for file in desktop engine player web_ui; do edit 's/, source: \.Blood//; s/, allow_callbacks: \[[^]]*\]//' $file/package.blood; done
rm package.lock
