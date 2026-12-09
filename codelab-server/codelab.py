#!/usr/bin/env python3
# KidsCtrl Code Lab server (README.md in this folder). It runs each child's Python program in a new gVisor sandbox
# (runsc run, on gVisor's systrap platform, which needs no KVM) and streams the program's output back. Its one client
# is the KidsCtrl server (kidsctrl-server --code-lab <url>). Python's standard library only. It runs as root, because
# runsc does: gVisor, not this server's user, keeps the program away from the host.
#
# API. Every call needs HTTP Basic auth whose password is CODELAB_TOKEN (the user name is ignored).
#   GET  /health               200 {"runtime": "runsc version release-20251110.0", "maxRuns": 2, "memoryMb": 256}
#   POST /runs/<id>?mode=<m>   <id>: 32 hex digits that the client picks. m: run, install or run-anyway (kc-run.py's
#                              modes). The body is the program (UTF-8). 200 when the sandbox starts, then a stream of
#                              frames until it ends: 8 bytes (kind, 0, 0, 0, the size as a big-endian uint32), then the
#                              bytes. Kind 1: output, 2: errors, 3: the exit code as text (the last frame; empty when
#                              the sandbox ended without one). 503 when CODELAB_MAX_RUNS programs already run. Closing
#                              the connection stops the sandbox. These are the frames of Docker's attach.
#   POST /runs/<id>/input      The body goes to the program's input (a typed line, with its \n). 204, or 404.
#
# Environment: CODELAB_TOKEN (required), CODELAB_LISTEN (127.0.0.1:8000), CODELAB_MAX_RUNS (2: programs at once),
# CODELAB_MEMORY_MB (256: the memory of each sandbox), CODELAB_HOME (/var/lib/kidsctrl-codelab) and CODELAB_RUNSC
# (/usr/bin/runsc). install.sh writes the first four to /etc/kidsctrl-codelab.env.
import base64, hmac, json, os, re, shutil, struct, subprocess, sys, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit


def setting(name, default):
    return os.environ.get("CODELAB_" + name) or default


TOKEN = setting("TOKEN", "")
# shortcut: IPv4 addresses only; add an AF_INET6 server class when a tunnel needs IPv6.
HOST, _, PORT = setting("LISTEN", "127.0.0.1:8000").rpartition(":")
MAX_RUNS = int(setting("MAX_RUNS", "2"))
MEMORY_MB = int(setting("MEMORY_MB", "256"))
HOME = Path(setting("HOME", "/var/lib/kidsctrl-codelab"))
RUNSC = setting("RUNSC", "/usr/bin/runsc")
# The sandboxes' root (install.sh: Debian with Python and kc-run.py), the installed packages, the bundles of the running
# sandboxes, and runsc's own state.
ROOTFS, PACKAGES, RUNS, STATE = HOME / "rootfs", HOME / "packages", HOME / "runs", HOME / "runsc"
# The install sandbox's network: a new namespace for each install, because runsc takes its addresses for itself.
# host-setup.sh's firewall rules name VETH.
NETNS, VETH = "kclab", "kcveth0"
MODES = ("run", "install", "run-anyway")
# The processor seconds of a program (the kernel's SIGXCPU then gives exit 152): a backstop for a long calculation that
# kc-run.py's own 10 s clock cannot interrupt.
CPU_SECONDS = 20
# A backstop only: KidsCtrl stops a Run after 10 minutes (an install after 6), and kc-run.py a program after 10 s.
MAX_SECONDS = 15 * 60
MAX_PROGRAM, MAX_INPUT = 256 * 1024, 4 * 1024
# At most 1 MB of output per Run reaches KidsCtrl, which shows less.
MAX_OUTPUT = 1 << 20
HEAD = struct.Struct(">B3xI")
OUT, ERR, EXIT = 1, 2, 3

slots = threading.BoundedSemaphore(MAX_RUNS)
installing = threading.Lock()   # one network namespace, and one writer of the packages
live = {}                       # run id: Sandbox
VERSION = ""


def log(text):
    print(text, file=sys.stderr, flush=True)


def frame(kind, data):
    return HEAD.pack(kind, len(data)) + data


def runsc(*args):
    """A runsc command with this server's state folder."""
    return [RUNSC, "--root", str(STATE), *args]


def network(up):
    """The install sandbox's network namespace, new each time: a veth pair with NAT to the internet (host-setup.sh)."""
    subprocess.run(["ip", "netns", "del", NETNS], capture_output=True)
    if not up:
        return
    for command in (["ip", "netns", "add", NETNS],
                    ["ip", "link", "add", VETH, "type", "veth", "peer", "name", "eth0", "netns", NETNS],
                    ["ip", "addr", "add", "172.16.0.1/30", "dev", VETH],
                    ["ip", "link", "set", VETH, "up"],
                    ["ip", "-n", NETNS, "addr", "add", "172.16.0.2/30", "dev", "eth0"],
                    ["ip", "-n", NETNS, "link", "set", "eth0", "up"],
                    ["ip", "-n", NETNS, "link", "set", "lo", "up"],
                    ["ip", "-n", NETNS, "route", "add", "default", "via", "172.16.0.1"]):
        subprocess.run(command, check=True, capture_output=True)


class Sandbox:
    """One gVisor sandbox, from its start to its end. Its bundle (config.json) is in runs/<id>, which goes with it."""

    def __init__(self, run_id, mode, program):
        self.mode, self.install, self.name = mode, mode == "install", "kc-" + run_id
        self.dir = RUNS / run_id
        self.dir.mkdir()   # FileExistsError: the id is in use
        self.proc = None
        self.closed = False
        self.close_lock, self.input_lock = threading.Lock(), threading.Lock()
        try:
            if self.install:
                network(True)
            (self.dir / "config.json").write_text(json.dumps(self.spec(program)))
            # --network none: only loopback. sandbox: gVisor's own network stack on the namespace's veth.
            self.proc = subprocess.Popen(
                runsc("--network", "sandbox" if self.install else "none", "--overlay2", "root:memory",
                      "run", "--bundle", str(self.dir), self.name),
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        except BaseException:
            self.close()
            raise

    def spec(self, program):
        """The OCI configuration: kc-run.py as user nobody on a read-only root, or as root with the network for install."""
        uid = 0 if self.install else 65534
        env = ["PATH=/usr/local/bin:/usr/bin:/bin", "HOME=/tmp", "LANG=C.UTF-8", "KC_PROGRAM=" + program]
        if self.install:
            env.append("TMPDIR=/packages/.tmp")   # pip unpacks there: a big wheel does not fit in /tmp, which is memory
        none = {k: [] for k in ("bounding", "effective", "inheritable", "permitted", "ambient")}
        return {
            "ociVersion": "1.0.2",
            "process": {
                "user": {"uid": uid, "gid": uid},
                "args": ["python3", "-I", "-u", "/kc/kc-run.py", self.mode],
                "env": env,
                "cwd": "/tmp",
                "capabilities": none,
                "rlimits": [] if self.install else [{"type": "RLIMIT_CPU", "soft": CPU_SECONDS, "hard": CPU_SECONDS + 1}],
                "noNewPrivileges": True,
            },
            "root": {"path": str(ROOTFS), "readonly": True},
            "hostname": "codelab",
            "mounts": [
                {"destination": "/proc", "type": "proc", "source": "proc"},
                {"destination": "/dev", "type": "tmpfs", "source": "tmpfs"},
                {"destination": "/sys", "type": "sysfs", "source": "sysfs", "options": ["nosuid", "noexec", "nodev", "ro"]},
                {"destination": "/tmp", "type": "tmpfs", "source": "tmpfs",
                 "options": ["nosuid", "nodev", "mode=1777", "size=64m"]},
                {"destination": "/packages", "type": "bind", "source": str(PACKAGES),
                 "options": ["rbind", "rw" if self.install else "ro"]},
            ],
            "linux": {
                # host-setup.sh turns on these controllers for /kidsctrl-codelab.
                "cgroupsPath": f"/kidsctrl-codelab/{self.name}",
                "resources": {
                    "memory": {"limit": MEMORY_MB << 20, "swap": MEMORY_MB << 20},
                    "cpu": {"quota": 100000, "period": 100000},
                    "pids": {"limit": 128},
                },
                "namespaces": [{"type": t} for t in ("pid", "ipc", "uts", "mount")]
                              + [{"type": "network", "path": f"/run/netns/{NETNS}"} if self.install else {"type": "network"}],
            },
        }

    def type(self, data):
        with self.input_lock:
            self.proc.stdin.write(data)
            self.proc.stdin.flush()

    def close(self):
        """Stops the sandbox and deletes its bundle."""
        with self.close_lock:
            if self.closed:
                return
            self.closed = True
        if self.proc:
            # runsc run removes the sandbox when the program ends; delete --force stops one that still runs.
            subprocess.run(runsc("delete", "--force", self.name), capture_output=True)
            self.proc.kill()
            self.proc.wait()
        if self.install:
            network(False)
        shutil.rmtree(self.dir, ignore_errors=True)


class Handler(BaseHTTPRequestHandler):
    server_version = "KidsCtrlCodeLab"

    def answer(self, status, text="", kind="text/plain; charset=utf-8"):
        body = text.encode()
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def allowed(self):
        auth = self.headers.get("Authorization", "")
        if not auth.startswith("Basic "):
            return False
        try:
            password = base64.b64decode(auth[6:], validate=True).partition(b":")[2]
        except ValueError:
            return False
        return hmac.compare_digest(password, TOKEN.encode())

    def do_GET(self):
        if not self.allowed():
            return self.answer(401, "Wrong token.")
        if self.path != "/health":
            return self.answer(404, "No such page.")
        self.answer(200, json.dumps({"runtime": VERSION, "maxRuns": MAX_RUNS, "memoryMb": MEMORY_MB}), "application/json")

    def do_POST(self):
        if not self.allowed():
            return self.answer(401, "Wrong token.")
        url = urlsplit(self.path)
        m = re.fullmatch(r"/runs/([0-9a-f]{32})(/input)?", url.path)
        try:
            size = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            size = -1
        if not m or not 0 <= size <= (MAX_INPUT if m[2] else MAX_PROGRAM):
            return self.answer(400, "Bad request.")
        body = self.rfile.read(size)
        if m[2]:
            return self.type(m[1], body)
        mode = parse_qs(url.query).get("mode", [""])[0]
        try:
            program = body.decode()
        except UnicodeDecodeError:
            program = None
        if mode not in MODES or program is None:
            return self.answer(400, "Bad mode or program.")
        if not slots.acquire(blocking=False):
            return self.answer(503, "The Code Lab server runs as many programs as it can.")
        try:
            if mode != "install":
                return self.run(m[1], mode, program)
            if not installing.acquire(blocking=False):
                return self.answer(503, "Another install is running.")
            try:
                self.run(m[1], mode, program)
            finally:
                installing.release()
        finally:
            slots.release()

    def type(self, run_id, text):
        box = live.get(run_id)
        try:
            box.type(text)
        except (AttributeError, OSError, ValueError):
            return self.answer(404, "No such run.")
        self.answer(204)

    def run(self, run_id, mode, program):
        started = time.monotonic()
        try:
            box = Sandbox(run_id, mode, program)
        except FileExistsError:
            return self.answer(409, "That run id is in use.")
        except (OSError, subprocess.CalledProcessError) as e:
            log(f"{mode} {run_id[:8]}: the sandbox did not start: {e} {getattr(e, 'stderr', b'') or b''!r}")
            return self.answer(500, "The sandbox did not start. The Code Lab server's log says why.")
        live[run_id] = box
        timer = threading.Timer(MAX_SECONDS, box.close)
        timer.start()
        sent, lock, errors = [0], threading.Lock(), bytearray()

        def relay(stream, kind):
            """The program's output or errors to KidsCtrl as they come. The errors' end also goes to the log."""
            try:
                while data := stream.read1(16384):
                    if kind == ERR:
                        errors[:] = (errors + data)[-1500:]
                    with lock:
                        if sent[0] < MAX_OUTPUT:
                            sent[0] += len(data)
                            self.wfile.write(frame(kind, data))
            except OSError:
                pass   # KidsCtrl closed the connection

        code = None
        try:
            self.send_response(200)
            self.send_header("Content-Type", "application/octet-stream")
            self.end_headers()
            threading.Thread(target=self.watch, args=(box,), daemon=True).start()
            relays = [threading.Thread(target=relay, args=(box.proc.stdout, OUT)),
                      threading.Thread(target=relay, args=(box.proc.stderr, ERR))]
            for t in relays:
                t.start()
            code = box.proc.wait()
            for t in relays:
                t.join()
            if box.closed:
                code = None   # stopped from here: no exit code
            elif code < 0:
                code = 128 - code
            with lock:
                self.wfile.write(frame(EXIT, b"" if code is None else str(code).encode()))
        except OSError:
            pass   # KidsCtrl closed the connection
        finally:
            timer.cancel()
            live.pop(run_id, None)
            box.close()
            # 0-5: kc-run.py's own codes. 137: out of memory, 152: out of processor time. Else runsc may have failed.
            if code is not None and code not in (0, 1, 2, 3, 4, 5, 137, 152):
                log(f"{mode} {run_id[:8]}: the end of the errors: {errors.decode(errors='replace').strip()}")
            log(f"{mode} {run_id[:8]}: exit {'none' if code is None else code} after {time.monotonic() - started:.1f} s")

    def watch(self, box):
        """KidsCtrl stops a Run (Stop, or its time limit) by closing the connection, which ends this read."""
        try:
            self.connection.recv(1)
        except OSError:
            pass
        box.close()


def main():
    global VERSION
    if len(TOKEN) < 16:
        sys.exit("Set CODELAB_TOKEN to a secret of at least 16 characters (install.sh writes one).")
    missing = [str(p) for p in (ROOTFS / "kc" / "kc-run.py", PACKAGES, Path(RUNSC)) if not p.exists()]
    if missing:
        sys.exit(f"Missing {', '.join(missing)}. Run install.sh.")
    VERSION = subprocess.run([RUNSC, "--version"], capture_output=True, text=True, check=True).stdout.split("\n")[0]
    # What a crash or restart left behind: sandboxes, bundles and the install's network.
    for name in subprocess.run(runsc("list", "--quiet"), capture_output=True, text=True).stdout.split():
        subprocess.run(runsc("delete", "--force", name), capture_output=True)
    shutil.rmtree(RUNS, ignore_errors=True)
    RUNS.mkdir()
    network(False)
    server = ThreadingHTTPServer((HOST, int(PORT)), Handler)
    log(f"KidsCtrl Code Lab on {HOST}:{PORT}: {VERSION}, {MAX_RUNS} programs of {MEMORY_MB} MB at once")
    server.serve_forever()


if __name__ == "__main__":
    main()
