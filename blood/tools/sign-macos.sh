#!/bin/sh
# Signs the packed macOS app and has Apple check it, so that it opens like any other: tools/sign-macos.sh adm-player-macos.zip
# Needs in the environment:
#   MACOS_DEVELOPER_ID_CERTIFICATE_BASE64     the Developer ID Application certificate and its key, a .p12 file in base64
#   MACOS_DEVELOPER_ID_CERTIFICATE_PASSWORD   the password of that file
#   APPLE_ID, APPLE_APP_SPECIFIC_PASSWORD     the Apple account that asks for the check
set -eu
: "${MACOS_DEVELOPER_ID_CERTIFICATE_BASE64:?}" "${MACOS_DEVELOPER_ID_CERTIFICATE_PASSWORD:?}" "${APPLE_ID:?}" "${APPLE_APP_SPECIFIC_PASSWORD:?}"
zip="$(cd "$(dirname "$1")" && pwd)/$(basename "$1")"
work="$(mktemp -d)"
keychain="$work/signing.keychain-db"
trap 'security delete-keychain "$keychain" 2>/dev/null || true; rm -rf "$work"' EXIT

# A keychain of its own, which is gone afterwards
password="$(uuidgen)"
printf %s "$MACOS_DEVELOPER_ID_CERTIFICATE_BASE64" | base64 -D > "$work/certificate.p12"
security create-keychain -p "$password" "$keychain"
security set-keychain-settings -lut 21600 "$keychain"
security unlock-keychain -p "$password" "$keychain"
security import "$work/certificate.p12" -f pkcs12 -P "$MACOS_DEVELOPER_ID_CERTIFICATE_PASSWORD" -k "$keychain" -T /usr/bin/codesign
security set-key-partition-list -S apple-tool:,apple:,codesign: -s -k "$password" "$keychain" > /dev/null
security list-keychains -d user | tr -d '"' | sed 's/^ *//' | tr '\n' '\0' | xargs -0 security list-keychains -d user -s "$keychain"
identity="$(security find-identity -v -p codesigning "$keychain" | sed -nE 's/^ *1\) ([0-9A-F]{40}) "Developer ID Application: .*/\1/p')"
if [ -z "$identity" ]; then echo "The certificate is not a valid Developer ID Application certificate with its key." >&2; exit 1; fi

ditto -x -k "$zip" "$work/app"
app="$(echo "$work"/app/*.app)"
codesign --force --options runtime --timestamp --sign "$identity" "$app"
codesign --verify --strict "$app"
team="$(codesign -dv "$app" 2>&1 | sed -n 's/^TeamIdentifier=//p')"

ditto -c -k --keepParent "$app" "$work/check.zip"
xcrun notarytool submit "$work/check.zip" --apple-id "$APPLE_ID" --password "$APPLE_APP_SPECIFIC_PASSWORD" --team-id "$team" --wait
# Apple's answer goes into the app, for computers that are offline. There is none when the check failed
xcrun stapler staple "$app"
spctl --assess --type execute --verbose "$app"
ditto -c -k --keepParent "$app" "$zip"
