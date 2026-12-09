# KidsCtrl Code Lab runner (DESIGN.md, Code Lab). codelab.py starts it in a throwaway gVisor sandbox on the Code Lab
# server as   python3 -I -u /kc/kc-run.py run|install|run-anyway
# with the child's program in KC_PROGRAM. The sandbox's output goes to the page as it comes, and each line the child
# types (Enter) to the program's input, like a terminal.
#   run         Runs the program as main.py for at most LIMIT_SECONDS; the waits for the child's typing don't count. The
#               sandbox has no network. When an import is missing, it exits 5 at once, and the server runs "install".
#   install     Gets the missing imports from PyPI into /packages, the one folder that stays between Runs (wheels only:
#               installing runs none of their code). This sandbox has the network but never runs the program.
#   run-anyway  "run" without the check, after "install": a package it could not get fails at its import line.
# The page shows KidsCtrl's own lines (they start with \x1e) apart, and asks the child to type when input() prints \x05.
# Exit codes: 0 finished, 1 an error, 4 it ran too long, 5 packages are missing.
import ast, builtins, importlib, importlib.util, linecache, os, signal, subprocess, sys, time, traceback

MODE = sys.argv[1] if len(sys.argv) > 1 else "run"
PKG_DIR = "/packages"
LIMIT_SECONDS = 10
MAX_PACKAGES = 5
# Import names whose PyPI package has another name.
PYPI_NAMES = {"PIL": "pillow", "bs4": "beautifulsoup4", "yaml": "pyyaml", "cv2": "opencv-python-headless",
              "sklearn": "scikit-learn", "dateutil": "python-dateutil"}
MARK, ASK = "\x1e", "\x05"

# Taken out, so the program doesn't see it in os.environ.
CODE = os.environ.pop("KC_PROGRAM", "")
sys.path.append(PKG_DIR)


def say(text):
    print(MARK + text, flush=True)


def missing_imports(code):
    """{top-level module: its first line} for the imports Python cannot find. A syntax error: none (the run shows it)."""
    try:
        tree = ast.parse(code, "main.py")
    except SyntaxError:
        return {}
    found = {}
    for node in ast.walk(tree):
        if isinstance(node, ast.Import):
            names = [a.name for a in node.names]
        elif isinstance(node, ast.ImportFrom) and node.level == 0 and node.module:
            names = [node.module]
        else:
            continue
        for name in names:
            top = name.split(".")[0]
            if top not in found and importlib.util.find_spec(top) is None:
                found[top] = node.lineno
    return found


def install(missing):
    for module, line in list(missing.items())[:MAX_PACKAGES]:
        package = PYPI_NAMES.get(module, module)
        say(f"Getting the package {package}. This happens only once.")
        started = time.monotonic()
        try:
            r = subprocess.run([sys.executable, "-m", "pip", "install", "--quiet", "--disable-pip-version-check", "--no-input",
                                "--no-cache-dir", "--root-user-action=ignore", "--only-binary=:all:", "--target", PKG_DIR,
                                package], capture_output=True, text=True, timeout=60)
            ok = r.returncode == 0
        except subprocess.TimeoutExpired:
            ok = False
        if ok:
            say(f"Got {package} in {time.monotonic() - started:.0f} s.")
        else:
            say(f"Python could not get a package called {package} (line {line}). Check the spelling of the import.")


if MODE == "install":
    # The server points TMPDIR at the packages volume. Without the folder, pip would unpack in /tmp.
    os.makedirs(os.environ.get("TMPDIR", "/tmp"), exist_ok=True)
    install(missing_imports(CODE))
    sys.exit(0)
if MODE == "run" and missing_imports(CODE):
    sys.exit(5)

read_line = builtins.input


def kid_input(prompt=""):
    # The clock stops while the program waits for the child.
    left, _ = signal.setitimer(signal.ITIMER_REAL, 0)
    print(prompt, end=ASK, flush=True)
    try:
        return read_line()
    finally:
        signal.setitimer(signal.ITIMER_REAL, max(left, 0.01))


def too_long(signum, frame):
    print(flush=True)
    say(f"Your program ran for {LIMIT_SECONDS} seconds, so it was stopped. Is there a loop that never ends?")
    os._exit(4)


# The program runs as main.py: its errors name main.py and its own line numbers, with the lines shown.
linecache.cache["main.py"] = (len(CODE), None, CODE.splitlines(True), "main.py")
builtins.input = kid_input
sys.argv = ["main.py"]
signal.signal(signal.SIGALRM, too_long)
signal.setitimer(signal.ITIMER_REAL, LIMIT_SECONDS)
try:
    exec(compile(CODE, "main.py", "exec"), {"__name__": "__main__", "__file__": "main.py", "__builtins__": builtins})
except SystemExit:
    raise
except BaseException:
    kind, error, tb = sys.exc_info()
    sys.stdout.flush()
    traceback.print_exception(kind, error, tb.tb_next)  # leaves out this runner's own line
    sys.exit(1)
