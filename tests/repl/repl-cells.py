#!/usr/bin/env python3
# The editor's screen math counts terminal CELLS [D:repl-cell-math]: a wide
# character takes two columns and a combining mark none, so the cursor lands
# where the text ends. A buffer taller than the terminal paints the window
# around the cursor [D:repl-tall-buffer], and the built-in history search
# keeps to one row [D:repl-search-one-row].
import fcntl
import os
import pty
import re
import select
import signal
import struct
import sys
import termios
import time

WEIR = sys.argv[1] if len(sys.argv) > 1 else os.path.expanduser("~/.local/bin/weir")
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "lib"))
from harness import assert_fresh
assert_fresh(WEIR, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))

failures = []


def session(chunks, rows, cols, settle=0.5, path=None):
    pid, fd = pty.fork()
    if pid == 0:
        os.environ["TERM"] = "xterm-256color"
        if path is not None:
            os.environ["PATH"] = path
        os.execv(WEIR, [WEIR])
    fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", rows, cols, 0, 0))
    out = b""
    marks = []

    def pump(done, limit):
        nonlocal out
        end = time.time() + limit
        while not done() and time.time() < end:
            r, _, _ = select.select([fd], [], [], 0.05)
            if r:
                try:
                    chunk = os.read(fd, 65536)
                except OSError:
                    return
                if not chunk:
                    return
                out += chunk

    pump(lambda: b"weir> " in out, 20)
    for c in chunks:
        marks.append(len(out))
        os.write(fd, c.encode())
        pump(lambda: False, settle)
    try:
        os.kill(pid, signal.SIGKILL)
        os.waitpid(pid, 0)
    except (ProcessLookupError, ChildProcessError):
        pass
    os.close(fd)
    text = out.decode(errors="replace")
    return text, [len(out[:m].decode(errors="replace")) for m in marks]


def plain(s):
    return re.sub(r"\x1b\[[0-9;?]*[A-Za-z]", "", s)


def check(cond, what):
    if not cond:
        failures.append(what)


def last_col(text):
    # the column the last repaint leaves the cursor at: `\r` then `ESC[nC`
    m = re.findall(r"\r(?:\x1b\[(\d+)C)?(?=[^\r]*$)", text)
    cols = re.findall(r"\r\x1b\[(\d+)C", text)
    return int(cols[-1]) if cols else 0


# three wide characters between quotes: 6 (prompt) + 1 + 3*2 + 1 = column 14
out, _ = session(['"日本語"'], 12, 40)
check(last_col(out) == 14, f"three CJK characters are six cells: cursor at column {last_col(out)}, want 14")

# a combining mark takes no cell: 6 + 1 + 3 + 1 = column 11
out, _ = session(['"' + "é" * 3 + '"'], 12, 40)
check(last_col(out) == 11, f"a combining mark is no cell: cursor at column {last_col(out)}, want 11")

# a wide line that wraps: each repaint climbs exactly the rows it painted, so
# one more key paints the prompt once more, not once per stale row
line = '"' + "日" * 20 + '"'
out, marks = session([line, "a"], 12, 40)
tail = out[marks[1]:]
check(tail.count("weir> ") == 1, f"a wrapped wide line repaints in place: {tail.count('weir> ')} prompts for one key")
check("\x1b[1A" in tail, "the repaint climbs the one wrapped row a 42-cell line takes at width 40")

# a buffer taller than the terminal: the window around the cursor, not the lot
block = "\x1b[200~" + "\r".join(f"let v{i} = {i}" for i in range(12)) + "\x1b[201~"
out, marks = session([block, "x"], 8, 40)
frame = out[marks[1]:]
frame = frame[frame.rfind("\x1b[J"):]
shown = [l for l in plain(frame).split("\n") if "let v" in l]
check(len(shown) <= 7, f"at 8 rows a 12-line buffer shows a window: {len(shown)} lines painted")
check(any("let v11 = 11x" in l for l in shown), f"the cursor's line is in the window: {shown[-2:]}")
check(not any("let v0 = 0" in l for l in shown), "the first line is above the window")

# moving up scrolls the window back; the edit lands on the line shown
out, marks = session([block, "\x1b[A" * 11, "Q"], 8, 40)
frame = out[marks[2]:]
frame = frame[frame.rfind("\x1b[J"):]
check("weir> let v0 = 0Q" in plain(frame), f"the window follows the cursor to the first line: {plain(frame)[:60]!r}")

# leaving the entry paints all of it, so the terminal keeps the whole text
out, marks = session([block, "\x1b\r"], 8, 40, settle=1.5)
left = plain(out[marks[1]:])
check(all(f"let v{i} = {i}" in left for i in range(12)), "a submitted tall entry is painted whole")
check("v11 = 11" in left.split("let v11 = 11", 1)[1], "and runs")

# the built-in search keeps to one row however long the match (no fzf on PATH)
long = 'print "' + "a" * 70 + '"'
out, marks = session([long + "\r", "\x12", "p", "r", "\x1b"], 14, 80, path="/nonexistent")
search = out[marks[1]:marks[4]]
renders = [plain(r) for r in re.findall(r"\r(\(reverse-i-search\)[^\r]*)", search)]
check(len(renders) >= 3, f"the search renders per key: {len(renders)}")
check(all(len(r) < 80 for r in renders), f"each render fits one 80-column row: {[len(r) for r in renders]}")
check(all(r.endswith("…") for r in renders[1:]), "a cut match says so")
after = out[marks[4]:]
check("\x1b[1A" in after and "(reverse-i-search)" not in plain(after), "Esc gives the search row back")

# the buffer as shown (lines joined) finds the entry it came from
out, marks = session(["let q =\r", "[1; 2; 3]\r", "let q =\r", "[1; 2; 3]", "\x12"], 14, 80, path="/nonexistent")
row = plain(out[marks[4]:])
check(row.count("[1; 2; 3]") >= 2, f"a multi-line buffer finds its own history entry: {row[-90:]!r}")

if failures:
    for f in failures:
        print("FAIL:", f)
    sys.exit(1)
print("repl-cells: ok")
