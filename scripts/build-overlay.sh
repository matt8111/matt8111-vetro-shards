#!/bin/sh
# Builds the doorbell popup program (overlay/) and stores it in the doorbell-pip Shard as text, because a Shard bundle
# holds text only: overlay.b64 (the DLL in base64), overlay.sha256 (checked by the Shard before it writes the DLL on the
# TV) and overlay.runtimeconfig.json. Needs the .NET SDK (8 or later builds netcoreapp3.1). Then run: node scripts/pack.cjs
set -e
cd "$(dirname "$0")/.."
DOTNET="${DOTNET:-dotnet}"
"$DOTNET" build -c Release overlay/DoorbellOverlay.csproj
out=overlay/bin/Release/netcoreapp3.1
dst=plugins/doorbell-pip
base64 -w 76 "$out/vetro-doorbell.dll" > "$dst/overlay.b64"
sha256sum "$out/vetro-doorbell.dll" | cut -c1-64 > "$dst/overlay.sha256"
cp "$out/vetro-doorbell.runtimeconfig.json" "$dst/overlay.runtimeconfig.json"
echo "overlay: $(wc -c < "$out/vetro-doorbell.dll") bytes, sha256 $(cat "$dst/overlay.sha256")"
