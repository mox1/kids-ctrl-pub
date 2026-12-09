# KidsCtrl

> Want to skip all the setup and just go? Try our hosted version at [https://www.kidsctrl.com/](https://www.kidsctrl.com/)

KidsCtrl is a parental control system for Windows 11 PCs. It is a simple client-server app that allows for for a set of "Screen Time" like fetures. The server is a .net binary that can run on Windows or Linux. You can host it in the cloud or run it locally on any PC. The clients are installed on any Windows 11 PC you wish to montitor and enforce rules for.  The client applies the rules on the PC and sends the activity back to the server.

The client also installs Firefox and the KidsCtrl YouTube Guard extension. The extension applies the website and YouTube rules in the browser. When the server is not available, the client continues to apply the rules.

## Who KidsCtrl is for

KidsCtrl is for parents who want a lightweight way to monitor and control the Windows 11 PCs of their children. This includes web browsing and YouTube. If you host the server yourself, the data of your family stays on your server.

## Top 5 features

1. Screen time: set daily time limits and downtime schedules for each child. During downtime, the PC shows a downtime screen (and optionally goes to sleep!)
2. Websites: block single sites or whole categories in Firefox. KidsCtrl can block the other browsers, so the child cannot go around the rules.
3. YouTube: approve or block videos or entire channels, turn off Shorts, and turn on Restricted Mode. You see the videos and songs that each child plays.
4. Programs: allow or block each program on the PC. A rule can match a path, a folder, or the publisher that signed the program.
5. A notification and reply system. Kids can ask for more time, to unblock an app, or to watch a YouTube video. In realtime, the server can then ask for your approval on your desktop, laptop, or phone.
6. Activity and requests: see screen time per program, the sites, the searches, and the videos. 

## Quickstart

You need these items:

- A Linux x86-64 or Windows 11 machine for the server. The children's PCs must be able to connect to it on TCP port 8443.
- A Separate Windows 11 PC for each child.

1. On the server machine, download the server package for [Windows](https://github.com/mox1/kids-ctrl-pub/releases/latest/download/kidsctrl-server-latest-win-x64.zip) or [Linux](https://github.com/mox1/kids-ctrl-pub/releases/latest/download/kidsctrl-server-latest-linux-x64.tar.gz) and unpack it. Older versions are on the [release page](https://github.com/mox1/kids-ctrl-pub/releases).
2. Start the server. On Windows, double-click `kidsctrl-server.exe` in the unpacked folder. On Linux, run `./kidsctrl-server`. The window shows the address of the parent page, for example `https://myserver:8443/`. Keep the window open. When you close it, the server stops.
3. Open the firewall to allow connections to port 8443 on this machine.
4. Open the parent page in your browser.  *WARNING* The first visitor becomes the administrator. The browser warns about the certificate because the server makes its own.
5. Follow the steps in the browser to perform a quick setup. 
6. On the parent page, click Add a PC. Write down the pairing code. The code works one time, for one hour.
7. On the child's PC, open `https://<server>:8443/download` and download the client and run it. Follow the prompts to set the server url and pairing code. If Windows warns about the file, choose Keep, then More info › Run anyway. If the child's PC cannot open that page, download [KidsCtrl-Setup-latest.exe](https://github.com/mox1/kids-ctrl-pub/releases/latest/download/KidsCtrl-Setup-latest.exe) instead. Then enter the address of the server in the setup window.

The client now reports to the server. The PC shows as Online on the parent page. 


## Install the server as a service

The server from the quickstart runs only while its window is open. A service starts with the machine and runs without a window. The install script copies the server, starts the service, and prints the address of the parent page.

- On Windows, right-click `install.bat` in the unpacked folder and choose Run as administrator. The script also opens the port in Windows Defender Firewall.
- On Linux, run `sudo ./install.sh` in the unpacked folder.

The service uses its own data folder. The family, the PCs, and the rules of the quickstart server do not move to it. If you want the service, install it before you pair the PCs.

`server/deploy/README.md` also explains how to run the server in Docker behind a Cloudflare Tunnel. To build KidsCtrl from source on Linux, run `./build.sh`. It needs the .NET 10 SDK and `python3`.

## Server options

The server reads its options from the command line or from environment variables. For each option, the environment variable is `KIDSCTRL_` and the option name in capitals. For example, `KIDSCTRL_PORT=9443` is the same as `--port 9443`. If both have a value, the environment variable wins. An empty variable has no effect.

| Option | Default | What it does |
|---|---|---|
| `--port <n>` | `8443` | The HTTPS port of the server. |
| `--data <dir>` | Windows: `%LOCALAPPDATA%\kidsctrl`. Linux: `/var/lib/kidsctrl` as root, else `~/.local/share/kidsctrl`. | The data folder. It holds the database, the keys, and the certificate. |
| `--cert <file>` and `--key <file>` | none | A PEM certificate chain and its private key, for example from Let's Encrypt. Without them, the server makes its own certificate. |
| `--proxy <address or network>` | none | A reverse proxy in front of the server, for example `cloudflared`. The server then logs the real visitor and limits sign-in attempts for each visitor. Repeat the option for more proxies. |
| `--log <file>` | none | Also write the log to this file. Near 4 MB, the file becomes `<file>.1`. |
| `--downloads <dir>` | the `downloads` folder next to the server | The folder with the client setup that `/download` offers. |
| `--code-lab <url>` | off | The Code Lab server that runs the Python programs of the children from AI-Chat. See `codelab-server/README.md`. |

### Change the options of the installed service

On Windows, the service is `KidsCtrlServer`. To change its port, run `install.bat <port>` from an administrator terminal. To set other options, give the service environment variables in an administrator terminal, then restart it:

```
reg add HKLM\SYSTEM\CurrentControlSet\Services\KidsCtrlServer /v Environment /t REG_MULTI_SZ /d "KIDSCTRL_PROXY=<address>" /f
net stop KidsCtrlServer
net start KidsCtrlServer
```

The `reg add` command replaces all environment variables of the service. To set more than one, put `\0` between them.

On Linux, the service is `kidsctrl-server`. It reads its options from the `ExecStart=` line in `/etc/systemd/system/kidsctrl-server.service`. After you change the line, restart the service:

```bash
sudo systemctl daemon-reload && sudo systemctl restart kidsctrl-server
```

Back up the data folder. The service keeps it in `C:\ProgramData\KidsCtrl Server` on Windows and in `/var/lib/kidsctrl` on Linux. A server that you start yourself uses the `--data` default above. If you lose `policy-key.pem`, you must pair every PC again. Do not run two servers on one data folder.

### Other commands

If you forget your password, set a new one on the server. On Windows, run this command in an administrator terminal:

```
"C:\Program Files\KidsCtrl Server\kidsctrl-server.exe" set-password --data "C:\ProgramData\KidsCtrl Server"
```

On Linux, run this command:

```bash
sudo KIDSCTRL_DATA=/var/lib/kidsctrl /opt/kidsctrl/kidsctrl-server set-password
```

To show the fingerprint of the HTTPS key, run `kidsctrl-server fingerprint`. To show the version, run `kidsctrl-server --version`. To see all options, run `kidsctrl-server --help`.

### Optional AI features
There are a host of completely optional AI features, which are all disabled by default. They require you to obtain an OpenRouter API key. 

1. A kids safe simple LLM conversation feature is available (system prompt is configurable, in the server settings).
2. A background service that categorizes the applications on the kids PC. AI that sorts programs into categories 

## License

KidsCtrl is under the Elastic License 2.0. See `LICENSE`.
