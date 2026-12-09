#!/usr/bin/env bash
# Builds KidsCtrl into dist/. Needs the .NET 10 SDK and python3. No trimming, no Native AOT and no code signing.
#   dist/server/kidsctrl-server                            the server for Linux x64. Start it with: kidsctrl-server run
#   dist/server/downloads/KidsCtrl-Setup-<version>.exe     the client for a child's Windows PC (the server offers it at /download)
set -euo pipefail
cd "$(dirname "$0")"
VERSION="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props)"
rm -rf dist

dotnet publish server/KidsCtrl.Server -c Release -r linux-x64 --self-contained -p:PublishSingleFile=true -o dist/server
for project in Agent Tray Setup; do
  dotnet publish "client/KidsCtrl.$project" -c Release -p:PublishTrimmed=false -o dist/client
done

# The setup carries the client as a zip at its end, then the zip's length and a magic (client/KidsCtrl.Setup/Payload.cs).
python3 - <<'PY'
import io, os, struct, zipfile
with zipfile.ZipFile("dist/client/ytguard-unsigned.xpi", "w", zipfile.ZIP_DEFLATED) as z:   # the Firefox extension
    for f in os.listdir("extension/ytguard"):
        z.write(f"extension/ytguard/{f}", f)
payload = io.BytesIO()
with zipfile.ZipFile(payload, "w", zipfile.ZIP_DEFLATED) as z:
    for f in ["kidsctrl-agent.exe", "kidsctrl-tray.exe", "e_sqlite3.dll", "ytguard-unsigned.xpi"]:
        z.write(f"dist/client/{f}", f)
data = payload.getvalue()
with open("dist/client/KidsCtrl-Setup.exe", "ab") as exe:
    exe.write(data + struct.pack("<q", len(data)) + b"KCPAYLD1")
PY
mkdir -p dist/server/downloads
mv dist/client/KidsCtrl-Setup.exe "dist/server/downloads/KidsCtrl-Setup-$VERSION.exe"
echo "KidsCtrl $VERSION: the server is in dist/server, the client is dist/server/downloads/KidsCtrl-Setup-$VERSION.exe"
