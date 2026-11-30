#!/usr/bin/env python3
# Debug.break () [D:debug-aids]: at a terminal the script stops at a
# prompt that sees the scope the break is written in — a parameter's
# value, a pattern's binds — echoes an expression with its type, keeps a
# `let` for the prompt's life, names a mistake without ending the
# script, and goes on at an empty line; #quit ends the script. Without
# a terminal on both stdin and stderr the break is skipped with a note
# [D:debug-break-terminals]: a child run under `| complete` from a
# terminal, and `weir -e` with no terminal at all.
import os
import pty
import select
import subprocess
import sys
import tempfile
import time

WEIR = sys.argv[1] if len(sys.argv) > 1 else os.path.expanduser("~/.local/bin/weir")
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "lib"))
from harness import assert_fresh
assert_fresh(WEIR, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))

SCRIPT = """type Shape = Sq of int | Rect of int * int
let area s =
    match s with
    | Sq n -> n * n
    | Rect (a, b) ->
        Debug.break ()
        a * b
let total = [Sq 2; Rect (3, 4)] |> Seq.map area |> Seq.sum
print $"total {total}"
"""

failures = []


def session(lines, script=SCRIPT, files={}, env=None):
    d = tempfile.mkdtemp()
    path = os.path.join(d, "b.weir")
    with open(path, "w") as f:
        f.write(script)
    for name, text in files.items():
        with open(os.path.join(d, name), "w") as f:
            f.write(text)
    pid, fd = pty.fork()
    if pid == 0:
        os.chdir(d)
        if env is None:
            os.execv(WEIR, [WEIR, "b.weir"])
        else:
            os.execve(WEIR, [WEIR, "b.weir"], env)
    out = b""

    def pump(done, limit=30):
        nonlocal out
        end = time.time() + limit
        while not done() and time.time() < end:
            r, _, _ = select.select([fd], [], [], 0.2)
            if r:
                try:
                    chunk = os.read(fd, 4096)
                except OSError:
                    return
                if not chunk:
                    return
                out += chunk

    for line in lines:
        seen = out.count(b"break> ")
        pump(lambda: out.count(b"break> ") > 0 if seen == 0 else out.count(b"break> ") >= seen)
        os.write(fd, line.encode() + b"\n")
        pump(lambda: out.count(b"break> ") > seen, limit=15)
    pump(lambda: False, limit=3)
    _, status = os.waitpid(pid, 0)
    return out.decode(errors="replace").replace("\r\n", "\n"), os.waitstatus_to_exitcode(status)


text, code = session(["a + b", "let k = a * 10", "k + b", "#vars", "nope + 1", ""])
for needle, what in [
    ("break at b.weir:6", "the prompt names where the script stopped"),
    ("7 : int", "an expression over a pattern's binds echoes with its type"),
    ("34 : int", "a let lasts for the prompt"),
    ("a : int", "#vars lists a bind with its type"),
    ("s : Shape", "#vars lists the parameter"),
    ("unbound variable 'nope'", "a mistake is named"),
    ("total 16", "an empty line goes on and the script finishes"),
]:
    if needle not in text:
        failures.append(f"{what}: expected {needle!r} in {text[-600:]!r}")
if code != 0:
    failures.append(f"the resumed script must exit 0, got {code}")

text, code = session(["#quit"])
if "total" in text or code != 1:
    failures.append(f"#quit ends the script with exit 1: exit {code}, {text[-300:]!r}")

# two parallel arms reach a break together: the prompts open one at a
# time, each banner naming its arm, and each goes on at its own empty
# line [D:debug-aids]
text, code = session(
    ["n", "", "n", ""],
    script='let work n =\n    Debug.break ()\n    n * 10\nlet rs = [1; 2] |> Seq.pmap work |> Seq.sum\nprint $"{rs}"\n',
)
banners = [l for l in text.splitlines() if l.startswith("break at b.weir:2 (arm ")]
if sorted(banners) != ["break at b.weir:2 (arm 1 of 2) — an empty line or #continue goes on, #vars lists the names, #quit ends the script", "break at b.weir:2 (arm 2 of 2) — an empty line or #continue goes on, #vars lists the names, #quit ends the script"]:
    failures.append(f"each arm's prompt names the arm: {banners} in {text[-800:]!r}")
if text.count("break> ") != 4 or "1 : int" not in text or "2 : int" not in text:
    failures.append(f"the prompts open one after the other, each over its arm's names: {text[-800:]!r}")
if "\n30\n" not in text.replace("\r", "") or code != 0:
    failures.append(f"both arms go on and the script finishes: exit {code}, {text[-300:]!r}")

# #quit at one arm's prompt ends the script: the arms that were waiting
# for the prompt never open their own
text, code = session(
    ["#quit"],
    script='let work n =\n    Debug.break ()\n    n * 10\nlet rs = [1; 2; 3] |> Seq.pmap work |> Seq.sum\nprint $"{rs}"\n',
)
if text.count("break> ") != 1 or code != 1:
    failures.append(f"#quit in one arm ends every arm's break: exit {code}, {text.count('break> ')} prompt(s) in {text[-600:]!r}")

# a child weir under `| complete` inherits the terminal's stdin but its
# stderr is the parent's capture: the break is skipped, not opened with
# its banner captured [D:debug-break-terminals]
bindir = tempfile.mkdtemp()
os.symlink(WEIR, os.path.join(bindir, "weir"))
child_env = dict(os.environ, PATH=bindir + os.pathsep + os.environ.get("PATH", ""))
text, code = session(
    [],
    script='let c = weir child.weir | complete\nprint $"child exit {c.exitCode}"\nc.stderr |> Seq.iter print\n',
    files={"child.weir": 'let x = 41\nDebug.break ()\nprint $"after {x + 1}"\nexit 3\n'},
    env=child_env,
)
for needle, what in [
    ("child exit 3", "the child finishes with its own exit code"),
    ("Debug.break at child.weir:2: skipped — stderr is not a terminal", "the note names the captured stream"),
]:
    if needle not in text:
        failures.append(f"{what}: expected {needle!r} in {text[-600:]!r}")
if "break> " in text:
    failures.append(f"a child whose stderr is captured must not open the prompt: {text[-600:]!r}")

# -e with no terminal: the note, not silence
r = subprocess.run([WEIR, "-e", "Debug.break ()"], stdin=subprocess.DEVNULL, capture_output=True, text=True, timeout=30)
if "Debug.break at -e: skipped — stdin is not a terminal" not in r.stderr or r.returncode != 0:
    failures.append(f"-e without a terminal must say the break was skipped: exit {r.returncode}, {r.stderr!r}")

if failures:
    for f in failures:
        print("FAIL:", f)
    sys.exit(1)
print("debug-break: ok")
