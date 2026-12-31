#!/usr/bin/env python3
# weir check at a terminal [D:check-rich]: under a diagnostic's line come
# the source line with the span marked, the related site and the fix.
# Piped, the output is the one line it always was.
import fcntl
import os
import pty
import re
import select
import struct
import subprocess
import sys
import tempfile
import termios
import time

WEIR = sys.argv[1] if len(sys.argv) > 1 else os.path.expanduser("~/.local/bin/weir")
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "lib"))
from harness import assert_fresh
assert_fresh(WEIR, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))

failures = []


def check(cond, what):
    if not cond:
        failures.append(what)


def at_terminal(d, args, cols=100):
    pid, fd = pty.fork()
    if pid == 0:
        os.chdir(d)
        os.environ["TERM"] = "xterm-256color"
        # the size is the child's to read before its first line: set it here
        fcntl.ioctl(1, termios.TIOCSWINSZ, struct.pack("HHHH", 40, cols, 0, 0))
        os.execv(WEIR, [WEIR] + args)
    out = b""
    end = time.time() + 30
    while time.time() < end:
        r, _, _ = select.select([fd], [], [], 0.2)
        if r:
            try:
                chunk = os.read(fd, 65536)
            except OSError:
                break
            if not chunk:
                break
            out += chunk
    _, status = os.waitpid(pid, 0)
    os.close(fd)
    text = re.sub(r"\x1b\[[0-9;?]*[A-Za-z]", "", out.decode(errors="replace")).replace("\r", "")
    return os.waitstatus_to_exitcode(status), text


d = tempfile.mkdtemp()
with open(os.path.join(d, "r.weir"), "w") as f:
    f.write("let x = 1\nlet x = 2\nprint (show x)\n")
with open(os.path.join(d, "w.weir"), "w") as f:
    f.write('let s = "\u65e5\u672c" + nope\nprint s\n')

FIRST = "r.weir:1:5: error [unused-binding]: 'x' is bound but never used before being rebound at line 2"

rc, out = at_terminal(d, ["check", "r.weir"])
check(rc == 1, f"an error still exits 1: {rc}")
check(FIRST in out, f"the diagnostic's own line is unchanged: {out!r}")
check("\n    let x = 1\n        ^\n" in out, f"the source line, and the mark under the binder: {out!r}")
check("\n  related: r.weir:2:5: 'x' is rebound here\n" in out, f"the related site: {out!r}")
check("\n  fix: Rename to '_x'\n" in out, f"the fix an editor would offer: {out!r}")

# the mark counts cells: two wide characters before the span are four cells
rc, out = at_terminal(d, ["check", "w.weir"])
check('\n    let s = "\u65e5\u672c" + nope\n' + " " * (4 + 17) + "^^^^\n" in out, f"the mark sits under the name past wide text: {out!r}")

# a line the terminal would wrap is left out; the rest stays
rc, out = at_terminal(d, ["check", "r.weir"], cols=12)
check("let x = 1\n" not in out.replace(FIRST, ""), f"no source line at 12 columns: {out!r}")
check("fix: Rename to '_x'" in out.replace("\n", ""), f"the fix is still named: {out!r}")

piped = subprocess.run([WEIR, "check", "r.weir"], cwd=d, capture_output=True, text=True)
check(piped.returncode == 1, "piped: exit 1")
check(piped.stdout.count("\n") == 1 and piped.stdout.startswith(FIRST), f"piped: the one line, nothing under it: {piped.stdout!r}")

if failures:
    for f in failures:
        print("FAIL:", f)
    sys.exit(1)
print("check-tty: ok")
