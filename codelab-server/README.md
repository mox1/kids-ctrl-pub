# KidsCtrl Code Lab server

The Code Lab server runs the children's Python programs from the Code Lab in AI-Chat. Each Run gets a new gVisor
sandbox. gVisor puts its own kernel between the program and the machine, so the program never talks to the real
Linux kernel. gVisor needs no KVM, so it works on a VPS that has no `/dev/kvm`, for example at Vultr. The KidsCtrl
server sends the program through a private tunnel and gets the output back as the program prints. The program never
runs on the KidsCtrl server's host.

## What you need

- A Linux machine with Debian 12 or later, or Ubuntu 24.04 or later. A VPS with 1 GB of memory runs 2 programs at once.
- A private tunnel between the KidsCtrl server and this machine, for example WireGuard, Tailscale or an SSH tunnel.

## Install

1. Copy this folder to the machine.
2. In the folder, run this command:
   ```bash
   sudo sh install.sh
   ```
   The script installs gVisor from gVisor's apt repository and the packages it needs. It builds the sandboxes' root
   file system (Debian 13 with Python 3.13), makes a token and starts the service `kidsctrl-codelab`. Then it runs
   Python programs in real sandboxes. The first install takes about 5 minutes.
3. Make sure that the output ends with `All checks passed.` and a `KIDSCTRL_CODE_LAB=` line.
4. If the tunnel is WireGuard or Tailscale, open `/etc/kidsctrl-codelab.env`. Set `CODELAB_LISTEN` to this machine's
   address on the tunnel, for example `100.101.102.103:8000`. Then run this command:
   ```bash
   sudo systemctl restart kidsctrl-codelab
   ```
   For a tunnel that ends on this machine (SSH, cloudflared), keep `127.0.0.1:8000`.
5. If ufw is on, let the tunnel reach the port. For example, for WireGuard on `wg0`, run
   `sudo ufw allow in on wg0 to any port 8000 proto tcp`.
6. On the KidsCtrl server, set `KIDSCTRL_CODE_LAB` to the value from step 3. Put this machine's address on the tunnel
   in place of `<this machine's address on the tunnel>`. In Docker, set it in `.env`. Restart the KidsCtrl server.
7. Make sure that the KidsCtrl server's log shows a line like this one:
   ```
   Code Lab  : http://100.101.102.103:8000/, runsc version release-20251110.0, 2 programs at once
   ```

Do not set `CODELAB_LISTEN` to a public address. The token and the programs cross the connection as plain HTTP, so
only the tunnel protects them.

## Settings

The settings are in `/etc/kidsctrl-codelab.env`. Only root can read the file. After a change, restart the service.

| Setting | Default | What it does |
|---|---|---|
| `CODELAB_TOKEN` | a new random token | The password of every call. The KidsCtrl server's `KIDSCTRL_CODE_LAB` holds it. |
| `CODELAB_LISTEN` | `127.0.0.1:8000` | The address and port that the server listens on. IPv4 only. |
| `CODELAB_MAX_RUNS` | from the memory | The number of programs that can run at once. A Run over the limit gets "busy". |
| `CODELAB_MEMORY_MB` | `256` | The memory of each sandbox in MB. |

## What a Run gets

- One sandbox for each Run, with 1 CPU, `CODELAB_MEMORY_MB` of memory and 128 processes. Its root file system is
  read-only, and `/tmp` is 64 MB of memory. The sandbox has no network, only its own loopback.
- The program runs as user nobody, with no capabilities and at most 20 s of processor time. kc-run.py stops it after
  10 s of running. The time that the program waits for typing does not count.
- A program with a missing import first gets an install sandbox. Only this sandbox has a network. It runs pip as root
  in the sandbox, never the program, and writes the packages to `/var/lib/kidsctrl-codelab/packages`. The firewall
  rules in `host-setup.sh` let it reach the internet, but no private address and not this machine.
- When the child presses Stop, the KidsCtrl server closes the connection, and the sandbox stops at once. No sandbox
  lives longer than 15 minutes.
- The service runs as root, because runsc does. gVisor keeps the program away from this machine.

## Updates and care

- After a change to this folder, copy the folder to the machine again and run `sudo sh install.sh`. The script keeps
  the token, the settings and the installed packages. It gets the newest gVisor, and it copies the new `kc-run.py`
  into the sandboxes' root file system.
- To get Debian's security fixes in the sandboxes, run `sudo rm -rf /var/lib/kidsctrl-codelab/rootfs`, then
  `install.sh`. If the Python version in the sandboxes changes, also delete the contents of
  `/var/lib/kidsctrl-codelab/packages`, because packages belong to one Python version.
- To free the space of the installed packages, delete the contents of `/var/lib/kidsctrl-codelab/packages`.
- Read the log with `journalctl -u kidsctrl-codelab`. When runsc fails, the log shows the end of its errors.
- Check the service at any time with `sudo python3 /opt/kidsctrl-codelab/test.py --live`.

## Files

| File | What it is |
|---|---|
| `codelab.py` | The API server on port 8000. Its first lines describe the API. |
| `kc-run.py` | The runner in each sandbox: it installs missing packages, or runs the child's program as `main.py`. |
| `host-setup.sh` | The sandboxes' cgroup, and the install sandboxes' firewall rules. |
| `kidsctrl-codelab.service` | The systemd service. It starts the server at boot. |
| `install.txt` | The commands that install, check and stop the service by hand. |
| `install.sh` | Installs or updates everything on the machine. |
| `test.py` | Checks. Without arguments, it uses a fake runsc and needs no gVisor. With `--live`, it uses the service. |
