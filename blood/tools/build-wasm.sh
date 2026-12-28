#!/bin/sh
# Builds the WebAssembly modules into a folder: tools/build-wasm.sh folder
# Needs a Clang with the wasm32 target and wasm-ld; BLOOD_CC and BLOOD_WASM_LD name them when they are not in the path.
set -e
cd "$(dirname "$0")/.."
blood build web_engine --target wasm32-unknown-unknown --emit cdylib --release -o "$1/engine.wasm"
blood build web_ui --target wasm32-unknown-unknown --emit cdylib --release -o "$1/ui.wasm"
