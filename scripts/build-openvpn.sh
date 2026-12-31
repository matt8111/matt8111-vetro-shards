#!/bin/sh
# Builds the VPN program (openvpn-client/) and stores it in the openvpn Shard as text, because a Shard bundle holds text only:
# program.b64, program.sha256 (checked by the Shard before it installs the program on the TV) and the runtimeconfig.
# Needs the .NET SDK (8 or later builds netcoreapp3.1). Then run: node scripts/pack.cjs
set -e
cd "$(dirname "$0")/.."
DOTNET="${DOTNET:-dotnet}"; dst=plugins/openvpn; out=openvpn-client/bin/shard
"$DOTNET" build -c Release -o "$out" openvpn-client/vetro-ovpn.csproj
base64 -w 120 "$out/vetro-ovpn.dll" > "$dst/program.b64"
sha256sum "$out/vetro-ovpn.dll" | cut -c1-64 > "$dst/program.sha256"
cp "$out/vetro-ovpn.runtimeconfig.json" "$dst/"
echo "program: $(wc -c < "$out/vetro-ovpn.dll") bytes, sha256 $(cat "$dst/program.sha256")"
