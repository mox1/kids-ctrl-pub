#!/usr/bin/env python3
# Appends the client to KidsCtrl-Setup.exe: a zip, then the zip's length and a magic (client/KidsCtrl.Setup/Payload.cs).
# Run it from the repository's root:  python3 client/scripts/append-payload.py dist/client
# Sign kidsctrl-agent.exe and kidsctrl-tray.exe before, and KidsCtrl-Setup.exe after: its signature must come last.
import io, os, struct, sys, zipfile

client = sys.argv[1]
with zipfile.ZipFile(f"{client}/ytguard-unsigned.xpi", "w", zipfile.ZIP_DEFLATED) as z:   # the Firefox extension
    for f in os.listdir("extension/ytguard"):
        z.write(f"extension/ytguard/{f}", f)
payload = io.BytesIO()
with zipfile.ZipFile(payload, "w", zipfile.ZIP_DEFLATED) as z:
    for f in ["kidsctrl-agent.exe", "kidsctrl-tray.exe", "e_sqlite3.dll", "ytguard-unsigned.xpi"]:
        z.write(f"{client}/{f}", f)
data = payload.getvalue()
with open(f"{client}/KidsCtrl-Setup.exe", "ab") as exe:
    exe.write(data + struct.pack("<q", len(data)) + b"KCPAYLD1")
