# KidsCtrl server @VERSION@

The family's server: the parents' page and the rules for the children's PCs. This folder is the whole package.

| File | What it is |
|---|---|
| `kidsctrl-server`, `libe_sqlite3.so` | The server for Linux (x86-64). Needs no .NET: only glibc, OpenSSL 3 and tzdata. |
| `kidsctrl-server.exe`, `e_sqlite3.dll` | The server for Windows 11 (x64). Needs nothing installed. |
| `downloads/` | What the server hands out at `https://<server>/download`: `KidsCtrl-Setup-<version>.exe` for the children's PCs and the Firefox extension (`kidsctrl-ytguard-<version>.xpi`). Keep it next to the server. |
| `Dockerfile`, `docker-compose.yml`, `.env.example` | The server in a container, behind a Cloudflare Tunnel. |
| `install.sh`, `kidsctrl-server.service` | The server as a systemd service on Linux. |
| `install.bat`, `uninstall.bat` | The server as a Windows service. |

Pick **one** of the three ways below. On every one of them:

- **The first visitor to a new server becomes its administrator.** Open the page yourself right after the first
  start, before the address is reachable from outside. A welcome wizard then asks the family's time zone, the server's
  name and whether the PCs share one set of settings (that choice is final).
- **Back up the data folder.** It holds the database and the keys. Without `policy-key.pem`, you must pair every PC
  again. Never run two servers on one data folder, and keep it on a local disk (not a network share).
- The children's PCs get KidsCtrl from `https://<server>/download` and are paired with a code from the parent page.

## 1. In a container (Docker), behind a Cloudflare Tunnel

Needs Docker 23 or later with the Compose plugin, on an x86-64 Linux host. The Code Lab needs a Code Lab server (below).

```bash
cp .env.example .env && chmod 600 .env     # put the tunnel's token (and KIDSCTRL_CODE_LAB) in it
docker compose up -d --build
docker compose logs kidsctrl               # "KidsCtrl server @VERSION@", the certificate, "Proxies : 172.30.0.0/24"
```

- Data: the volume `kidsctrl_kidsctrl-data` (`/var/lib/kidsctrl` in the container). The name does not depend on this
  folder's name, so a later package unpacked elsewhere finds the same data.
- Update: unpack the new package, copy your `.env` (and `certs/`) into it, `docker compose up -d --build`. When the server starts,
  it brings the database up to date. The PCs continue to enforce their rules meanwhile.
- A forgotten password: Reset password on the sign-in page (with email, below), or
  `docker exec -it kidsctrl /opt/kidsctrl/kidsctrl-server set-password --email <your email>`
- An empty server again (every PC must then be paired again): `docker compose down -v`
- Without a tunnel (home network only): see the comments in `docker-compose.yml`.
- Only the files: copy `kidsctrl-server`, `libe_sqlite3.so` and `downloads/` into any `runtime-deps:10.0` container and
  run `./kidsctrl-server run --port 8443` (data in `/var/lib/kidsctrl` as root, else `~/.local/share/kidsctrl`).

The Cloudflare side (tunnel route, Origin certificate, cache and bot settings, the rule that guards the first-run form)
is DEPLOY.md in the repository.

## 2. On Linux, as a systemd service

```bash
sudo ./install.sh                # or: sudo ./install.sh --port 443
```

It copies the server to `/opt/kidsctrl`, and starts the service `kidsctrl-server` under an unprivileged account of
its own. Then it prints the page's address (`https://<this machine>:8443/`).

- Data: `/var/lib/kidsctrl`. Log: `journalctl -u kidsctrl-server -f`.
- Options (`--cert`, `--key`, `--proxy`, the port): the `ExecStart=` line in
  `/etc/systemd/system/kidsctrl-server.service`, then `sudo systemctl daemon-reload && sudo systemctl restart kidsctrl-server`.
- Update: run `sudo ./install.sh` from the new package. Your service file stays.
- A forgotten password: `sudo KIDSCTRL_DATA=/var/lib/kidsctrl /opt/kidsctrl/kidsctrl-server set-password --email <your email>`
- Remove: `sudo /opt/kidsctrl/install.sh --uninstall` (the data stays).

## 3. On Windows 11, as a Windows service

Right-click `install.bat` › **Run as administrator** (or `install.bat 443` from an administrator terminal for
another port).

It copies the server to `C:\Program Files\KidsCtrl Server`, and registers the service **KidsCtrlServer**. The
service starts with Windows, under its own low-privilege account. The script also opens the port in Windows Defender
Firewall, and prints the page's address (`https://<this computer>:8443/`).

- Data: `C:\ProgramData\KidsCtrl Server`. Log: `logs\server.log` in there.
- Update: run `install.bat` from the new package.
- A forgotten password, from an administrator terminal:
  `"C:\Program Files\KidsCtrl Server\kidsctrl-server.exe" set-password --email <your email> --data "C:\ProgramData\KidsCtrl Server"`
- Remove: `uninstall.bat` (the data stays).
- The programs have no code signature yet. If **Smart App Control** is on, Windows refuses to run them.
- Just to try it, without installing: `kidsctrl-server.exe run` in a terminal (data in `%LOCALAPPDATA%\kidsctrl`).

## The server's own certificate

Without `--cert`, the server makes its own certificate authority and HTTPS certificate on first start. A browser
that reaches the server directly warns until the device trusts that authority (Settings › Notifications tells
how). Pairing a PC does not depend on it. Behind a Cloudflare Tunnel, browsers see Cloudflare's certificate instead.
For a certificate of your own, use `--cert <fullchain.pem> --key <privkey.pem>`, or paste one on the page
(Settings › HTTPS certificate). When the file changes, the server loads it again.

## The Code Lab

The Code Lab in AI-Chat runs each child's Python program on a separate Code Lab server, in a new gVisor sandbox. The
KidsCtrl server never runs the programs on its own host. The folder `codelab-server/` in the KidsCtrl repository has
the Code Lab server and its README.md. It needs a Debian machine, for example a small VPS without KVM, and a private tunnel
to it.

1. Install the Code Lab server as its README.md says. Its `install.sh` ends with a `KIDSCTRL_CODE_LAB=` line.
2. Give that value to this server, with the Code Lab server's address on the tunnel:
   - In a container (1): set `KIDSCTRL_CODE_LAB` in `.env`.
   - As a systemd service (2): put `KIDSCTRL_CODE_LAB=...` in `/etc/kidsctrl-server.env` (`chmod 600`), and uncomment
     `EnvironmentFile=` in `/etc/systemd/system/kidsctrl-server.service`.
   - As a Windows service (3): in an administrator terminal, run this command:
     ```
     reg add HKLM\SYSTEM\CurrentControlSet\Services\KidsCtrlServer /v Environment /t REG_MULTI_SZ /d "KIDSCTRL_CODE_LAB=<value>" /f
     ```
3. Start the server again. Make sure that its log shows
   `Code Lab  : http://<address>:8000/, runsc version <version>, <n> programs at once`.

Without the setting, the log shows `Code Lab  : off`, and Run tells the child to ask a parent. The server checks the
Code Lab server every 5 minutes. Settings › AI on the parent page shows Code Lab server Online or Offline. The log says why it is Offline.

## Command line

```
kidsctrl-server [run] [--data <dir>] [--port <n>] [--cert <file> --key <file>] [--proxy <network>]
                [--downloads <dir>] [--log <file>] [--code-lab <url>]
                [--use-hash-to-enrich-pgrm-data <true|false>] [--diag-api-key <key>]
                [--zoho-api-key <token>] [--public-url <url>]
kidsctrl-server set-password --email <address> [--password <password>] [--data <dir>]
kidsctrl-server mfa-off --email <address> [--data <dir>]
kidsctrl-server fingerprint [--data <dir>]
kidsctrl-server --version | --help
```

You can also set each option with an environment variable: `KIDSCTRL_` and the option name in capitals. For example,
`KIDSCTRL_PORT=9443` is the same as `--port 9443`. If the variable and the option both have a value, the variable
wins. An empty variable has no effect. `KIDSCTRL_PROXY` takes one or more proxies, with commas or spaces between them.

```yaml
environment:
  KIDSCTRL_PORT: "8443"
  KIDSCTRL_PROXY: "172.30.0.0/24"
  KIDSCTRL_CERT: /certs/origin.pem
  KIDSCTRL_KEY: /certs/origin-key.pem
```

The variables are `KIDSCTRL_DATA`, `KIDSCTRL_PORT`, `KIDSCTRL_CERT`, `KIDSCTRL_KEY`, `KIDSCTRL_DOWNLOADS`,
`KIDSCTRL_PROXY`, `KIDSCTRL_LOG`, `KIDSCTRL_CODE_LAB`, `KIDSCTRL_USE_HASH_TO_ENRICH_PGRM_DATA`,
`KIDSCTRL_DIAG_API_KEY`, `KIDSCTRL_ZOHO_API_KEY` and `KIDSCTRL_PUBLIC_URL`. The `set-password` options `--email` and
`--password` have no variable.

`set-password` sets the password of the parent with that email, and signs that parent out everywhere. If no parent
has the email, it creates one. A new server then skips its first-run page. Without `--password`, it asks for the
password twice, or reads it from a pipe. If the server can send email, it emails the parent a link to choose a
password instead. Other accounts on the host can see `--password` while the command runs.

## Email

With `--zoho-api-key` (a ZeptoMail Send Mail token) and `--public-url` (the address that parents open), the server
emails parents through ZeptoMail: Reset password links from the sign-in page (valid 1 hour), invitations from
Settings › Parents (valid 7 days), and a note after each password change. It sends from `noreply@kidsctrl.com` with
KidsCtrl's own templates, so the ZeptoMail account must have that domain and the templates `password-reset`,
`parent-invite` and `password-changed`. Without both options, the log shows `Email     : off`, and a parent sets a
forgotten password with `set-password`.

`--use-hash-to-enrich-pgrm-data true` makes the PCs read each program file to send its SHA-1 hash to the server. This
happens only while "Use AI to categorize programs" is on, and the AI then gets the hash too. The default is `false`:
no PC hashes anything.
