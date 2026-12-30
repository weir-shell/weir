#!/usr/bin/env python3
# Multiline REPL editing pins [D:repl-multiline]: Enter-completeness (grow
# when incomplete, submit when the parser says complete), Up/Down within the
# buffer (history only from the first line), Ctrl+J force-newline, multiline
# history entries (encoded storage, whole-entry recall), the fzf display
# form (one line per entry, ⏎-joined) mapped back to the full entry, Esc
# abandon, and wrap math at two terminal widths. Assertions ride evaluated
# output, never cursor positions (the driver lesson — drivers lie about
# cursors; values do not).
import os, pty, signal, sys, time, select, re, tempfile, fcntl, struct, termios

WEIR = sys.argv[1] if len(sys.argv) > 1 else os.path.expanduser("~/.local/bin/weir")
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "lib"))
from harness import assert_fresh
assert_fresh(WEIR, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))

failures = []

def run(keys, cols=80, seed=None, path=None, until=None, deadline=20.0):
    d = tempfile.mkdtemp()
    if seed is not None:
        os.makedirs(d + "/state/weir", exist_ok=True)
        open(d + "/state/weir/history", "w").write(seed)
    env = dict(os.environ)
    env.update({"XDG_STATE_HOME": d + "/state", "XDG_CONFIG_HOME": d + "/cfg",
                "PATH": path or "/usr/bin:/bin"})
    pid, fd = pty.fork()
    if pid == 0:
        os.execve(WEIR, ["weir"], env)
    fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", 24, cols, 0, 0))
    # SIGWINCH after the ioctl: .NET may have cached the width at console
    # init (a per-run race — macOS lost it where Linux never did); the
    # signal invalidates the cache so the pty size always wins
    os.kill(pid, signal.SIGWINCH)
    time.sleep(0.8)
    out = b""
    # drain while settling: an unread pty fills and blocks the editor's
    # repaint, so later keys queue up behind it and read as a paste (no
    # auto-indent [D:repl-autoindent]) instead of typing
    for s, dl in keys:
        os.write(fd, s.encode())
        end = time.time() + dl
        while time.time() < end:
            r, _, _ = select.select([fd], [], [], max(0, end - time.time()))
            if r:
                try:
                    out += os.read(fd, 4096)
                except OSError:
                    break

    if until is None:
        for _ in range(50):
            r, _, _ = select.select([fd], [], [], 0.1)
            if r:
                try:
                    out += os.read(fd, 4096)
                except OSError:
                    break
    else:
        # marker-driven drain: fixed settles keep losing to loaded
        # runners — read until the marker appears (plus a short quiet
        # tail) or the deadline names the failure
        want = until.encode()
        end = time.time() + deadline
        seen_at = None
        while time.time() < end:
            r, _, _ = select.select([fd], [], [], 0.1)
            if r:
                try:
                    out += os.read(fd, 4096)
                except OSError:
                    break
            if seen_at is None and want in out:
                seen_at = time.time()
            if seen_at is not None and time.time() - seen_at > 0.5:
                break
    return re.sub(r"\x1b\[[0-9;?]*[a-zA-Z]", "", out.decode(errors="replace")), d

# --- 1. Enter grows on incomplete, submits on complete (the parser's answer)
t, _ = run([("match 1 with\r", 0.4), ("| _ -> 9\r", 0.6), ("#quit\r", 0.3)])
if "\n9\r\n" not in t:
    failures.append(f"Enter-incomplete must grow, then submit when complete: {t[-300:]!r}")

# --- 2. Ctrl+J forces newlines even when complete; Up moves within the
# buffer; a line above the cursor edits; Alt+Enter submits the composed
# entry from any line [D:repl-compose]
keys = [("match 1 with", 0.3), ("\n", 0.2),
        ('| 2 -> "two"', 0.3), ("\n", 0.2),
        ('| _ -> "no"', 0.3),
        ("\x1b[A", 0.2), ("\x1b[A", 0.2),   # Up x2 -> first line
        ("\x1b[F", 0.2),                     # End
        ("\x1b[D" * 5, 0.3),                 # Left x5 -> after the scrutinee
        ("\x7f", 0.2), ("2", 0.2),           # 1 -> 2
        ("\x1b\r", 0.6), ("#quit\r", 0.3)]
t, _ = run(keys)
if '\n"two"\r\n' not in t:
    failures.append(f"Up-within-buffer edit of the scrutinee must change the result: {t[-300:]!r}")

# --- 3. both ways, identical meaning: the same lines as a script
d3 = tempfile.mkdtemp()
open(d3 + "/m.weir", "w").write('print (match 2 with\n| 2 -> "two"\n| _ -> "no")\n')
import subprocess
sc = subprocess.run([WEIR, d3 + "/m.weir"], capture_output=True, text=True)
if sc.stdout.strip() != "two":
    failures.append(f"script twin must print two: {sc.stdout!r} {sc.stderr!r}")
# (the REPL evaluated "two" in pin 2 — same statement text, same value)

# --- 4. a multiline history entry recalls whole via Up at the first line
t, _ = run([("\x1b[A", 0.4), ("\r", 0.6), ("mm + 1\r", 0.5), ("#quit\r", 0.3)],
           seed="let mm =\\n    41\n")
if "mm = 41" not in t or "\n42\r\n" not in t:
    failures.append(f"multiline recall must return the whole block-let: {t[-300:]!r}")

# --- 5. the fzf feed is the one-line display form, mapped back to the entry
d5 = tempfile.mkdtemp()
os.makedirs(d5 + "/bin")
with open(d5 + "/bin/fzf", "w") as f:
    f.write('#!/bin/sh\ntee "$(dirname "$0")/fed.txt" | head -1\n')
os.chmod(d5 + "/bin/fzf", 0o755)
t, _ = run([("\x12", 0.6), ("\r", 0.6), ("#quit\r", 0.3)],
           seed="let zz =\\n    7\n",
           path=d5 + "/bin:/usr/bin:/bin")
fed = open(d5 + "/bin/fed.txt").read() if os.path.exists(d5 + "/bin/fed.txt") else ""
if "let zz = ⏎     7" not in fed:
    failures.append(f"fzf must be fed the one-line display form: {fed!r}")
if "zz = 7" not in t:
    failures.append(f"the display selection must map back to the FULL entry: {t[-300:]!r}")

# --- 6. Esc abandons the whole buffer
t, _ = run([("let broken = (", 0.3), ("\x1b", 0.5), ("5 + 5\r", 0.5), ("#quit\r", 0.3)])
if "\n10\r\n" not in t or "error" in t:
    failures.append(f"Esc must abandon the buffer cleanly: {t[-300:]!r}")

# --- 7. wrap math at two widths (the resize class made cheap): a line
# longer than the narrow terminal edits and evaluates identically
for cols in (30, 80):
    t, _ = run([("1 + 2 + 3 + 4 + 5 + 6 + 7 + 8 + 9 + 10", 0.4),
                ("\x1b[D" * 4, 0.3),        # Left through the wrap boundary
                ("\x1b[F", 0.2),            # End again
                ("\r", 0.6), ("#quit\r", 0.3)], cols=cols)
    if "\n55\r\n" not in t:
        failures.append(f"wrapped line at width {cols} must edit and evaluate: {t[-300:]!r}")

# --- 7b. cursor column at a wrap boundary [D:windows-findings] — the
# column-N ambiguity: at width W, logical column W has two screen
# positions; mid-line the true one is the start of the next row,
# end-of-line the wrap-pending last column. These assertions parse our
# own emitted positioning escapes (deterministic — the "drivers lie about
# cursors" law bans querying the driver, not replaying what weir wrote): the tail
# after the final \r is the last redraw's column move.
def runraw(keys, cols=80):
    d = tempfile.mkdtemp()
    env = dict(os.environ)
    env.update({"XDG_STATE_HOME": d + "/state", "XDG_CONFIG_HOME": d + "/cfg",
                "PATH": "/usr/bin:/bin"})
    pid, fd = pty.fork()
    if pid == 0:
        os.execve(WEIR, ["weir"], env)
    fcntl.ioctl(fd, termios.TIOCSWINSZ, struct.pack("HHHH", 24, cols, 0, 0))
    # SIGWINCH after the ioctl: .NET may have cached the width at console
    # init (a per-run race — macOS lost it where Linux never did); the
    # signal invalidates the cache so the pty size always wins
    os.kill(pid, signal.SIGWINCH)
    time.sleep(0.8)
    for s, dl in keys:
        os.write(fd, s.encode()); time.sleep(dl)
    # quiescence-driven drain: the old 50-iteration budget counted reads,
    # so a loaded runner's steady repaint stream exhausted it with keys
    # still queued (the raw tail showed the 32nd of 35 repaints). Read
    # until 1.5s of silence — the editor idle means every repaint flushed.
    out = b""
    end = time.time() + 25
    last = time.time()
    while time.time() < end:
        r, _, _ = select.select([fd], [], [], 0.1)
        if r:
            try:
                out += os.read(fd, 4096)
                last = time.time()
            except OSError:
                break
        elif time.time() - last > 1.5:
            break
    os.write(fd, b"\x03"); os.write(fd, b"#quit\r"); time.sleep(0.2)
    return out

def last_col_move(raw):
    tail = raw.rsplit(b"\r", 1)[-1]
    m = re.fullmatch(rb"\x1b\[(\d+)C", tail)
    return int(m.group(1)) if m else (0 if tail == b"" else tail)

# each probe sends dozens of separate ESC[C sequences; .NET's ReadKey
# decodes escapes under an inter-byte timeout, and a loaded runner
# (macOS) can split one — a lone ESC decodes wrong and the cursor
# drifts by a few columns (cols that fit neither width's math were the
# tell). 0.15s pacing triples the margin, and one retry re-runs the
# whole probe: the pin is weir's column math, which is deterministic —
# only the byte-delivery timing is not. Assertions stay exact; the raw
# tail rides the failure so a split escape is visible in the report.
def colpin(desc, keys, want, cols):
    raw = b""
    for _attempt in (1, 2):
        raw = runraw(keys, cols=cols)
        got = last_col_move(raw)
        if got == want:
            return
    failures.append(f"w={cols}: {desc} col {want}, got {got!r} (raw tail: {raw[-120:]!r})")

for cols, boundary in ((30, 24), (40, 34)):  # (6+col) % cols == 0
    body = [("x" * (boundary + 16), 0.5), ("\x01", 0.3)]
    # mid-line boundary: Right onto it must paint the start of the next row (col 0)
    colpin("mid-line wrap boundary must paint (next row)",
           body + [("\x1b[C", 0.15)] * boundary, 0, cols)
    # one more Right: column 1 (adjacent positions differ by exactly one)
    colpin("one past the boundary must paint",
           body + [("\x1b[C", 0.15)] * (boundary + 1), 1, cols)
    # Left back across: the mirror returns to col 0
    colpin("Left across the boundary must mirror to",
           body + [("\x1b[C", 0.15)] * (boundary + 1) + [("\x1b[D", 0.3)], 0, cols)
    # end of line exactly at the boundary: wrap-pending — the last column,
    # named explicitly (cols-1), never an off-screen col the terminal clamps
    colpin("exact-fill end-of-line must paint the pending",
           [("x" * boundary, 0.5)], cols - 1, cols)

# --- 7c. completion keeps the tracked cursor [D:windows-findings]: Tab
# with text after the cursor shows the list, then typing continues at the
# cursor, not end-of-line (value-asserted: the tail lands inside the parens)
t, _ = run([('print ("a" |> Str.t)', 0.4), ("\x1b[D", 0.2),   # before the )
            ("\t", 0.5),                                       # list (no insert)
            ("oUpper", 0.3), ("\r", 0.6), ("#quit\r", 0.3)])
if "\nA" not in t and "A\r" not in t:
    failures.append(f"completion display must keep the cursor before the ): {t[-300:]!r}")

# the common-prefix arm with trailing text: Str.sta -> inserts rtsWith,
# cursor lands after the insertion, still inside the parens
t, _ = run([('print (show ("ab" |> Str.sta))', 0.4), ("\x1b[D", 0.1), ("\x1b[D", 0.2),
            ("\t", 0.5),                                       # completes startsWith
            (' "a"', 0.3), ("\r", 0.6), ("#quit\r", 0.3)])
if "true" not in t:
    failures.append(f"common-prefix completion must leave the cursor after the insertion: {t[-300:]!r}")

# --- 8. an unclosed string submits (weir strings are single-line — more
# input can never fix it; growing would trap the user)
t, _ = run([('let s = @"raw\r', 0.5), ("7 * 7\r", 0.5), ("#quit\r", 0.3)])
if "\n49\r\n" not in t:
    failures.append(f"an unclosed string must submit (error) and free the prompt: {t[-300:]!r}")

# --- 9a. a leading-space first line has no statement above to continue —
# it dedents and executes (a Linux regression from the multiline
# session's adoption of the script assembler) [D:windows-s2]
t, _ = run([("  1 + 1\r", 0.5), ("#quit\r", 0.3)])
if "\n2\r\n" not in t:
    failures.append(f"a leading-space first line must execute: {t[-300:]!r}")

# --- 9b. the other half: an indented buffer dedents whole (relative
# structure preserved), and an indented line inside the open buffer
# still continues it (one write, a paste: a typed Enter would carry the
# indent [D:repl-autoindent])
t, _ = run([("  match 1 with\r  | _ -> 8\r", 0.6), ("#quit\r", 0.3)])
if "\n8\r\n" not in t:
    failures.append(f"an indented entry must dedent whole and still assemble: {t[-300:]!r}")

# --- 9c. blank-line escape: Enter on an empty final line closes a
# pending buffer (the error shows, the prompt frees) — the general
# protection against every uncompletable state [D:windows-s2]
t, _ = run([("match 1 with\r", 0.4), ("\r", 0.5), ("5 + 5\r", 0.5), ("#quit\r", 0.3)])
if "\n10\r\n" not in t:
    failures.append(f"a blank Enter must close a pending buffer: {t[-300:]!r}")
# the keeps-the-input half [D:windows-s3]: the buffer was submitted (its
# parse error shows), not discarded the way Ctrl+C discards.
# Asserts the label, not the bare word: this pin once passed on FParsec's
# "Note: The error occurred..." noise rather than on weir saying anything,
# and only failed once that noise was removed [D:not-weir-shape].
# "parse error" can only come from weir.
if "match" not in t or "parse error" not in t:
    failures.append(f"the escaped buffer must submit and show its error: {t[-300:]!r}")

# --- 9d. ...but Ctrl+J's deliberate blank line stays composing
t, _ = run([("match 1 with", 0.3), ("\n", 0.2), ("\n", 0.2), ("| _ -> 6", 0.2), ("\x1b\r", 0.6), ("#quit\r", 0.3)])
if "\n6\r\n" not in t:
    failures.append(f"a Ctrl+J blank inside composition must not submit: {t[-300:]!r}")

# --- 9e. auto-indent [D:repl-autoindent]: a typed newline (Enter on an
# incomplete statement, Alt+Enter, Ctrl+J) starts at the previous line's
# indent, one level (4) deeper after a body opener (smart indent);
# Backspace in an all-space prefix dedents one level (to the previous
# multiple of 4). Each key goes in its own write (typed, nothing queued).
# No manual spaces at all: the order IN-A IN-B CL-C OUT-D FIN-E only
# comes out of this exact nesting
def hist(d):
    p = d + "/state/weir/history"
    return open(p).read().splitlines() if os.path.exists(p) else []
nested = [("within", 0.2), ("\r", 0.3),                       # Enter-incomplete, opener: 4
          ("within", 0.2), ("\r", 0.3),                       # opener: 8
          ("print (Str.toUpper \"in-a\")", 0.2), ("\x1b\r", 0.3),  # Alt+Enter, carries 8
          ("print (Str.toUpper \"in-b\")", 0.2), ("\n", 0.3),   # Ctrl+J, carries 8
          ("\x7f", 0.2), ("always", 0.2), ("\n", 0.3),         # 8 -> 4; opener: 8
          ("print (Str.toUpper \"cl-c\")", 0.2), ("\n", 0.3),
          ("\x7f", 0.2), ("print (Str.toUpper \"out-d\")", 0.2), ("\n", 0.3),
          ("\x7f", 0.2), ("always", 0.2), ("\n", 0.3),         # 4 -> 0; opener: 4
          ("print (Str.toUpper \"fin-e\")", 0.2),
          ("\x1b\r", 0.8), ("#quit\r", 0.3)]
want = ('within\\n    within\\n        print (Str.toUpper "in-a")\\n        print (Str.toUpper "in-b")'
        '\\n    always\\n        print (Str.toUpper "cl-c")\\n    print (Str.toUpper "out-d")'
        '\\nalways\\n    print (Str.toUpper "fin-e")')
t, d = run(nested)
if want not in hist(d):
    t, d = run(nested)
order = [t.find(m) for m in ("\nIN-A", "\nIN-B", "\nCL-C", "\nOUT-D", "\nFIN-E")]
if want not in hist(d):
    failures.append(f"typed newlines must carry the indent (+1 level after an opener), Backspace dedent one level: {hist(d)!r}")
if -1 in order or order != sorted(order):
    failures.append(f"the auto-indented nested within must run in order IN-A IN-B CL-C OUT-D FIN-E: {t[-400:]!r}")

# a `let x =` continuation, no manual spaces: the `=` opens a level, the
# pipeline line keeps it
t, d = run([("let total =", 0.2), ("\r", 0.3), ("[1; 2; 3]", 0.2), ("\x1b\r", 0.3), ("|> Seq.sum", 0.2), ("\x1b\r", 0.6),
            ("total * 7\r", 0.6), ("#quit\r", 0.3)])
if "let total =\\n    [1; 2; 3]\\n    |> Seq.sum" not in hist(d) or "\n42\r\n" not in t:
    failures.append(f"a typed let continuation must indent itself and run: {hist(d)!r} {t[-300:]!r}")

# no extra level where `=` is not an opener: a comparison, a record
# field, inside a string, behind a comment; a trailing comment does not
# hide one. Alt+Enter, then Enter on the (indent-only) last line submits
# the buffer as it stands
t, d = run([("let c = 1 ==", 0.2), ("\x1b\r", 0.3), ("\r", 0.5),
            ("let r = { a =", 0.2), ("\x1b\r", 0.3), ("\r", 0.5),
            ("let s = \"x =", 0.2), ("\x1b\r", 0.3), ("\r", 0.5),
            ("let y = 1 // then", 0.2), ("\x1b\r", 0.3), ("\r", 0.5),
            ("let z = // a comment", 0.2), ("\x1b\r", 0.3), ("\r", 0.5), ("#quit\r", 0.3)])
for e in ("let c = 1 ==\\n", "let r = { a =\\n", 'let s = "x =\\n', "let y = 1 // then\\n", "let z = // a comment\\n    "):
    if e not in hist(d):
        failures.append(f"smart indent must open a level only after a real opener ({e!r}): {hist(d)!r}")

# a non-multiple prefix dedents to the previous multiple of 4; a prefix
# with a non-space keeps the one-char Backspace
t, d = run([("let a =", 0.2), ("\r", 0.3), ("  ", 0.2), ("\x7f", 0.2), ("1", 0.2), ("\r", 0.6),
            ("let b =", 0.2), ("\r", 0.3), ("x", 0.2), ("\x7f", 0.2), ("2", 0.2), ("\r", 0.6), ("#quit\r", 0.3)])
if "let a =\\n    1" not in hist(d) or "let b =\\n    2" not in hist(d):
    failures.append(f"Backspace must dedent an all-space prefix to the previous multiple of 4, only there: {hist(d)!r}")

# a district marker opens a level [D:repl-tab-indent]: the block's lines
# sit deeper than the line its marker ends, so no manual spaces
t, d = run([("let h = <<<", 0.2), ("\r", 0.3), ("d-a", 0.2), ("\x1b\r", 0.3), ("d-b", 0.2), ("\r", 0.3),
            ("\x7f", 0.2), ("print (h |> Seq.map Str.toUpper |> Str.join \"+\")", 0.2), ("\x1b\r", 0.8), ("#quit\r", 0.3)])
if 'let h = <<<\\n    d-a\\n    d-b\\nprint' not in "".join(hist(d)) or "D-A+D-B" not in t:
    failures.append(f"Enter after a district marker must open a level: {hist(d)!r} {t[-300:]!r}")

# Tab in a continuation line's leading blanks is the indent key, to the
# next multiple of 4 [D:repl-tab-indent]; after text it still completes
t, d = run([("let total =", 0.2), ("\x1b\r", 0.3), ("\x7f", 0.2), ("\t", 0.3), ("\t", 0.3), ("\x7f", 0.2),
            ("[1; 2; 3] |> Seq.su", 0.2), ("\t", 0.6), ("\x1b\r", 0.6), ("total * 7\r", 0.6), ("#quit\r", 0.3)])
if "let total =\\n    [1; 2; 3] |> Seq.sum" not in "".join(hist(d)) or "\n42\r\n" not in t:
    failures.append(f"Tab must indent in a continuation line's leading blanks and complete after text: {hist(d)!r} {t[-300:]!r}")

# a lambda argument that ends its line opens a level [D:block-lambda]:
# its body goes below, and a pipe back at the first line's column follows it
t, d = run([("[1; 2] |> Seq.map fun x ->", 0.2), ("\r", 0.3), ("x * 10", 0.2), ("\x1b\r", 0.3),
            ("\x7f", 0.2), ("|> Seq.sum", 0.2), ("\x1b\r", 0.8), ("#quit\r", 0.3)])
if '[1; 2] |> Seq.map fun x ->\\n    x * 10\\n|> Seq.sum' not in "".join(hist(d)) or "\n30\r\n" not in t:
    failures.append(f"a paren-free lambda must open a level and end at the dedent: {hist(d)!r} {t[-300:]!r}")

# a paste (one write) keeps its own indentation: the newline has input
# queued behind it, so it carries nothing
t, d = run([("within tmp d\n    print (Str.toUpper \"p-a\")\n    print (Str.toUpper \"p-b\")\x1b\r", 0.8), ("#quit\r", 0.3)])
pasted = 'within tmp d\\n    print (Str.toUpper "p-a")\\n    print (Str.toUpper "p-b")'
if pasted not in hist(d) or "\nP-B" not in t:
    failures.append(f"a pasted indented block must keep exactly its own indentation: {hist(d)!r} {t[-300:]!r}")

# the blank-line escape still fires on a final line holding only the
# carried indent
t, _ = run([("  match 1 with", 0.2), ("\r", 0.3), ("\r", 0.5), ("5 + 6\r", 0.5), ("#quit\r", 0.3)])
if "\n11\r\n" not in t or "parse error" not in t:
    failures.append(f"Enter on an indent-only final line must close the pending buffer: {t[-300:]!r}")

# a match typed arm by arm, no manual spaces [D:repl-match-arms]: the arms
# start at the match's own column, and Enter after an arm that leaves
# cases unhandled takes the next arm instead of submitting
t, d = run([("let y = Some 10\r", 0.5), ("match y with", 0.2), ("\r", 0.3), ("| None -> 0", 0.2), ("\r", 0.4),
            ("| Some n -> n + 1", 0.2), ("\r", 0.6), ("#quit\r", 0.3)])
if "match y with\\n| None -> 0\\n| Some n -> n + 1" not in hist(d) or "\n11\r\n" not in t or "not exhaustive" in t:
    failures.append(f"a match must take its arms one Enter each, at its own column: {hist(d)!r} {t[-300:]!r}")

# nested under a binder the arms carry the match's indent
t, d = run([("let y = Some 10\r", 0.5), ("let r =", 0.2), ("\r", 0.3), ("match y with", 0.2), ("\r", 0.3),
            ("| None -> 0", 0.2), ("\r", 0.4), ("| Some n -> n", 0.2), ("\r", 0.6), ("#quit\r", 0.3)])
if "let r =\\n    match y with\\n    | None -> 0\\n    | Some n -> n" not in hist(d):
    failures.append(f"a nested match's arms must sit at its column: {hist(d)!r}")

# the empty last line still submits a match short of arms: the error shows
t, _ = run([("let y = Some 10\r", 0.5), ("match y with", 0.2), ("\r", 0.3), ("| None -> 0", 0.2), ("\r", 0.4),
            ("\r", 0.6), ("#quit\r", 0.3)])
if "not exhaustive; missing: Some" not in t:
    failures.append(f"an empty line must submit a match short of arms: {t[-300:]!r}")

# --- composing [D:repl-compose]: Alt+Enter opens a multi-line entry on a
# complete statement; Enter then adds lines, statements included, and
# Alt+Enter runs the lot
t, d = run([("let ca = 1", 0.2), ("\x1b\r", 0.3), ("let cb = ca + 1", 0.2), ("\r", 0.3), ("cb * 10", 0.2),
            ("\x1b\r", 0.6), ("#quit\r", 0.3)])
if "let ca = 1\\nlet cb = ca + 1\\ncb * 10" not in hist(d) or "\n20\r\n" not in t:
    failures.append(f"Alt+Enter must open a composed entry, Enter add its lines, Alt+Enter run it: {hist(d)!r} {t[-300:]!r}")

# Enter on an empty last line runs a composed entry too
t, _ = run([("let cc = 2", 0.2), ("\x1b\r", 0.3), ("cc + 40", 0.2), ("\r", 0.3), ("\r", 0.6), ("#quit\r", 0.3)])
if "\n42\r\n" not in t:
    failures.append(f"Enter on an empty last line must run a composed entry: {t[-300:]!r}")

# a recalled multi-line entry is not composing: one Enter runs it again
t, _ = run([("let cx = 5", 0.2), ("\x1b\r", 0.3), ("print (Str.toUpper $\"r-{cx}\")", 0.2), ("\x1b\r", 0.6),
            ("\x1b[A", 0.3), ("\r", 0.6), ("#quit\r", 0.3)])
if t.count("\nR-5") != 2:
    failures.append(f"a recalled multi-line entry must run on one Enter: {t[-300:]!r}")

# --- dup-type in the REPL: redeclaration replaces with the note; earlier
# values keep the old shape [D:dup-type-decl]
# marker-driven, no #quit: macOS discards an exited child's unread pty
# output, so a slow note was lost behind the quit; one retry as below
keys = [("type T = { a: int }\r", 0.4),
        ("let v = [\"{\\\"a\\\":1}\"] |> from json T\r", 0.6),
        ("type T = { b: string }\r", 0.4)]
note = "type T redeclared; earlier values keep the old shape"
t, _ = run(keys, until=note)
if note not in t:
    t, _ = run(keys, until=note)
if note not in t:
    failures.append(f"the REPL redeclare note must state the replace semantics: {t[-300:]!r}")

# --- the table echo [D:repl-table]: a seq of same-shaped records
# tabulates under a tty; piped output keeps the line rendering (the
# pinned surface) — the gate is per-stream, so both halves assert
d = tempfile.mkdtemp()
open(d + "/a.txt", "w").write("x" * 70000)
open(d + "/b.txt", "w").write("y")
# marker-driven: drain until the table rule (U+2500) arrives or a 20s
# deadline — fixed settles lost to loaded runners twice; one
# whole-probe retry stays (tabulation is deterministic, timing is not)
keys = [("cd \"%s\"\r" % d, 0.8), ("ls |> Seq.sortByDescending _.bytes\r", 0.3)]
t, _ = run(keys, until="\u2500")
if "\u2500" not in t or "bytes" not in t:
    t, _ = run(keys, until="\u2500")
if "\u2500" not in t or "bytes" not in t:
    failures.append(f"a record seq must tabulate under a tty: {t[-300:]!r}")
if "[{" in t:
    failures.append(f"the tty echo must not fall back to the line rendering: {t[-300:]!r}")

p = subprocess.run([WEIR], input='ls |> Seq.take 1\n#quit\n', capture_output=True, text=True, cwd=d)
if "\u2500" in p.stdout:
    failures.append(f"piped output must keep the line rendering: {p.stdout!r}")
if "bytes =" not in p.stdout:
    failures.append(f"piped output must render records inline: {p.stdout!r}")

# --- the echo rule [D:echo-rule]: forced tables render every row on a
# tty; the unforced hint names Seq.toList (never a rendering-changing
# pipe) — the pty half of the rule's pins
keys = [("cd \"%s\"\r" % d, 0.5), ("ls |> Seq.toList\r", 0.9)]
t2, _ = run(keys)
if "unforced" in t2:
    failures.append(f"a forced table must not carry the unforced hint: {t2[-300:]!r}")
if "pipe to" in t2:
    failures.append(f"the retired pipe-to hint resurfaced: {t2[-300:]!r}")

# --- the lines form [D:echo-lines]: seq<string> presents as its lines
# at a tty (footer keeps the unforced sentence; the type with #types on
# [D:repl-types]); other seq
# types keep the literal; the piped surface keeps the literal exactly
t3, _ = run([("[\"lineA\"; \"lineB\"] |> Seq.toList\r", 0.9)])
if "\nlineA" not in t3 or "\nlineB" not in t3:
    failures.append(f"a string seq must echo as LINES at a tty: {t3[-300:]!r}")
if '"lineB"] : list' in t3:  # the RESULT literal (typed-line echoes contain the input text)
    failures.append(f"the tty echo must not show the literal for seq<string>: {t3[-300:]!r}")
t4, _ = run([("[7; 8]\r", 0.9)])
if "\n[7; 8]\r\n" not in t4:
    failures.append(f"other seq types keep the literal: {t4[-300:]!r}")
p3 = subprocess.run([WEIR], input='["lineA"; "lineB"] |> Seq.toList\n#quit\n', capture_output=True, text=True)
if '["lineA"; "lineB"] : list<string>' not in p3.stdout:
    failures.append(f"the piped surface keeps the literal byte-form: {p3.stdout!r}")

# --- 9. piped input never enters the editor (untouched)
p = subprocess.run([WEIR], input="1 + 1\n#quit\n", capture_output=True, text=True)
if "2 : int" not in p.stdout:
    failures.append(f"piped input must behave as before: {p.stdout!r}")

if failures:
    for f in failures:
        print("repl-multiline FAIL:", f)
    sys.exit(1)
print("repl-multiline: 2D buffer, Enter-completeness, whole-entry history, fzf display form, wrap at two widths hold")
