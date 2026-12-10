#!/usr/bin/env bash
# Builds KidsCtrl into dist/. Needs the .NET 10 SDK and python3. No trimming, no Native AOT and no code signing.
#   dist/server/kidsctrl-server                            the server for Linux x64. Start it with: kidsctrl-server run
#   dist/server/downloads/KidsCtrl-Setup-<version>.exe     the client for a child's Windows PC (the server offers it at /download)
set -euo pipefail
cd "$(dirname "$0")"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)"
rm -rf dist
# One build date for every program: the About boxes and the Windows Product version show it (Directory.Build.props).
BUILD_DATE="$(date -u '+%Y-%m-%d %H:%M:%SZ')"

dotnet publish server/KidsCtrl.Server -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -p:BuildDate="$BUILD_DATE" -o dist/server
for project in Agent Tray Setup; do
  dotnet publish "client/KidsCtrl.$project" -c Release -p:PublishTrimmed=false -p:BuildDate="$BUILD_DATE" -o dist/client
done

# The setup carries the client at its end (client/KidsCtrl.Setup/Payload.cs). .github/workflows/release.yml signs too.
python3 client/scripts/append-payload.py dist/client
mkdir -p dist/server/downloads
mv dist/client/KidsCtrl-Setup.exe "dist/server/downloads/KidsCtrl-Setup-$VERSION.exe"
echo "KidsCtrl $VERSION: the server is in dist/server, the client is dist/server/downloads/KidsCtrl-Setup-$VERSION.exe"
