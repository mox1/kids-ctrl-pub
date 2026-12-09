#!/usr/bin/env python3
# Checks of the Code Lab server.
#   python3 test.py         Starts codelab.py on a free port with a fake runsc: this same file, which codelab.py then
#                           calls with run, list or delete. The fake "run" starts kc-run.py as an ordinary process with
#                           the sandbox's arguments, environment and processor limit. This checks the API, the token,
#                           the frames, the OCI configuration and kc-run.py, with no gVisor and no root.
#   sudo python3 test.py --live
#                           On the Code Lab server after install.sh: the running service and real gVisor sandboxes, and
#                           also gVisor's kernel, no network, user nobody, read-only packages and an install from PyPI.
import base64, http.client, json, os, resource, shutil, socket, struct, subprocess, sys, tempfile, time, uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
HEAD = struct.Struct(">B3xI")


def fake_runsc():
    if "--version" in sys.argv:
        print("runsc version fake")
    if "run" not in sys.argv:
        return   # list: none left behind; delete: codelab.py kills the process itself
    bundle = Path(sys.argv[sys.argv.index("--bundle") + 1])
    # For the test: the sandbox's configuration, named after its run.
    shutil.copy(bundle / "config.json", Path(os.environ["CODELAB_HOME"]) / f"{bundle.name}.json")
    process = json.loads((bundle / "config.json").read_text())["process"]
    args = [str(HERE / "kc-run.py") if a == "/kc/kc-run.py" else a for a in process["args"][1:]]
    env = dict(e.split("=", 1) for e in process["env"]) | {"PATH": os.environ["PATH"]}
    for limit in process["rlimits"]:
        resource.setrlimit(getattr(resource, limit["type"]), (limit["soft"], limit["hard"]))
    os.chdir(tempfile.gettempdir())   # the sandbox's /tmp
    os.execve(sys.executable, [sys.executable, *args], env)


class Lab:
    def __init__(self, listen, token):
        host, _, port = listen.rpartition(":")
        self.host, self.port = host, int(port)
        self.auth = {"Authorization": "Basic " + base64.b64encode(f"kidsctrl:{token}".encode()).decode()}

    def call(self, method, path, body=b"", auth=True):
        c = http.client.HTTPConnection(self.host, self.port, timeout=300)
        c.request(method, path, body, self.auth if auth else {})
        r = c.getresponse()
        return r.status, r.read()

    def start(self, program, mode="run"):
        """A Run's id, connection and response."""
        run_id = uuid.uuid4().hex
        c = http.client.HTTPConnection(self.host, self.port, timeout=300)
        c.request("POST", f"/runs/{run_id}?mode={mode}", program.encode(), self.auth)
        return run_id, c, c.getresponse()

    def run(self, program, mode="run", typed=()):
        """(output, errors, exit code) of one Run. Each typed line goes in when the program waits (\x05)."""
        # "Busy" is tried again for 10 s: a stopped sandbox frees its place when runsc delete has removed it.
        for _ in range(50):
            run_id, c, r = self.start(program, mode)
            if r.status != 503:
                break
            r.close()
            time.sleep(0.2)
        assert r.status == 200, (r.status, r.read())
        out, err, typed = b"", b"", list(typed)
        try:
            while len(head := r.read(HEAD.size)) == HEAD.size:
                kind, size = HEAD.unpack(head)
                data = r.read(size)
                if kind == 3:
                    return out.decode(), err.decode(), data.decode()
                if kind == 1:
                    out += data
                    if b"\x05" in data and typed:
                        assert self.call("POST", f"/runs/{run_id}/input", typed.pop(0).encode())[0] == 204
                else:
                    err += data
        finally:
            c.close()
        raise AssertionError(f"no exit code; output {out!r}, errors {err!r}")

    def hold(self):
        """A Run that waits for typing: its response, which holds the connection open until the caller closes it."""
        _, _, r = self.start("input()\n")
        assert r.status == 200 and r.read(HEAD.size + 1)[-1:] == b"\x05"
        return r


def check(lab, live):
    status, body = lab.call("GET", "/health")
    assert status == 200, status
    health = json.loads(body)
    print("health:", health)
    assert lab.call("GET", "/health", auth=False)[0] == 401
    assert Lab(f"{lab.host}:{lab.port}", "wrong" * 4).call("GET", "/health")[0] == 401
    assert lab.call("POST", f"/runs/{uuid.uuid4().hex}?mode=nope", b"print(1)")[0] == 400
    assert lab.call("POST", f"/runs/{uuid.uuid4().hex}/input", b"1\n")[0] == 404

    # Quotes, $, backslashes and é arrive as typed; an error names main.py and its line.
    out, err, code = lab.run("print(\"It's $5 \\\\o/ é\")\ntries = trys + 1\n")
    assert out == "It's $5 \\o/ é\n" and code == "1", (out, code)
    assert "File \"main.py\", line 2, in <module>\n    tries = trys + 1" in err and "NameError" in err, err

    # input() says that it waits, and gets the typed line. The program does not see KC_PROGRAM.
    out, err, code = lab.run("n = int(input('Number: '))\nprint(n * 2)\nimport os\nprint('KC_PROGRAM' in os.environ)\n",
                             typed=["21\n"])
    assert (out, err, code) == ("Number: \x0542\nFalse\n", "", "0"), (out, err, code)

    # A missing import: "run" exits 5 at once; "run-anyway" fails at its line.
    assert lab.run("x = 1\nimport kidsctrl_no_such_package\n") == ("", "", "5")
    out, err, code = lab.run("x = 1\nimport kidsctrl_no_such_package\n", "run-anyway")
    assert code == "1" and "File \"main.py\", line 2" in err and "ModuleNotFoundError" in err, err

    # As many Runs as the server runs at once: 503. Closing a Run's connection stops its sandbox, which frees its place.
    held = [lab.hold() for _ in range(health["maxRuns"])]
    _, _, r = lab.start("print(1)\n")
    assert r.status == 503, r.status
    r.close()
    held.pop().close()
    for _ in range(50):
        _, _, r = lab.start("print(1)\n")
        r.close()
        if r.status == 200:
            break
        time.sleep(0.1)
    assert r.status == 200, r.status
    for r in held:
        r.close()

    if live:
        # The sandbox: gVisor's kernel, user nobody, no network, the packages read-only.
        out, err, code = lab.run(
            "import os, platform, urllib.request\nprint('gvisor' in platform.release(), os.getuid())\n"
            "try:\n    urllib.request.urlopen('http://1.1.1.1', timeout=3)\n    print('network')\nexcept OSError:\n    print('no network')\n"
            "try:\n    open('/packages/x', 'w')\n    print('wrote')\nexcept OSError:\n    print('read-only')\n")
        assert (out, code) == ("True 65534\nno network\nread-only\n", "0"), (out, err, code)
        # A package from PyPI, which later sandboxes keep.
        program = "import pyjokes\nprint(pyjokes.get_joke())\n"
        out, err, code = lab.run(program)
        if code == "5":
            out, err, code = lab.run(program, "install")
            assert code == "0" and "Got pyjokes" in out, (out, err, code)
            out, err, code = lab.run(program, "run-anyway")
        assert code == "0" and out.strip(), (out, err, code)
    print("All checks passed.")


def main():
    if any(a in sys.argv for a in ("--version", "run", "list", "delete")):
        return fake_runsc()
    if "--live" in sys.argv:
        env = dict(line.strip().split("=", 1) for line in open("/etc/kidsctrl-codelab.env") if "=" in line)
        lab = Lab(env.get("CODELAB_LISTEN", "127.0.0.1:8000"), env["CODELAB_TOKEN"])
        for _ in range(50):
            try:
                lab.call("GET", "/health")
                break
            except OSError:
                time.sleep(0.2)
        return check(lab, live=True)
    home = Path(tempfile.mkdtemp())
    (home / "rootfs" / "kc").mkdir(parents=True)
    (home / "rootfs" / "kc" / "kc-run.py").write_bytes(b"")
    (home / "packages").mkdir()
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        port = s.getsockname()[1]
    token = uuid.uuid4().hex
    env = os.environ | {"CODELAB_TOKEN": token, "CODELAB_LISTEN": f"127.0.0.1:{port}", "CODELAB_MAX_RUNS": "2",
                        "CODELAB_HOME": str(home), "CODELAB_RUNSC": str(Path(__file__).resolve())}
    server = subprocess.Popen([sys.executable, "-I", str(HERE / "codelab.py")], env=env)
    try:
        lab = Lab(f"127.0.0.1:{port}", token)
        for _ in range(50):
            try:
                lab.call("GET", "/health")
                break
            except OSError:
                time.sleep(0.1)
        check(lab, live=False)
        # The sandbox of a program: user nobody, a read-only root and packages, an empty network namespace, limits.
        configs = [json.loads(p.read_text()) for p in home.glob("*.json")]
        assert configs
        for c in configs:
            assert c["process"]["user"] == {"uid": 65534, "gid": 65534} and c["root"]["readonly"], c
            assert c["process"]["rlimits"] == [{"type": "RLIMIT_CPU", "soft": 20, "hard": 21}], c
            assert {"type": "network"} in c["linux"]["namespaces"], c
            assert c["linux"]["resources"]["memory"]["limit"] == 256 << 20 and c["linux"]["resources"]["pids"]["limit"] == 128
            assert next(m for m in c["mounts"] if m["destination"] == "/packages")["options"] == ["rbind", "ro"], c
        for _ in range(50):
            if not list((home / "runs").iterdir()):
                break
            time.sleep(0.1)
        assert not list((home / "runs").iterdir()), "a sandbox's files were left behind"
    finally:
        server.terminate()
        server.wait()
        shutil.rmtree(home, ignore_errors=True)


if __name__ == "__main__":
    main()
