#!/usr/bin/env python3
"""LSP integration test: speaks the protocol over stdio against the AOT
binary. Invoked by ci/e2e.sh; exits nonzero with a reason on failure."""
import json, os, pathlib, subprocess, sys, tempfile, threading

BIN = os.environ.get("WEIR_BIN", os.path.expanduser("~/.local/bin/weir"))
# a known config home so the init.weir case can address the REPL's own
# init path (<configHome>/weir/init.weir) — the LSP only init-treats that
# exact file, not a stray init.weir elsewhere. Set before the LSP launches
# so its configDir() sees it. POSIX only: on Windows configDir() reads
# SpecialFolder.ApplicationData, which %APPDATA% does not override, so the
# init.weir probes below are skipped there (see the guard near their site).
_CFG = os.path.realpath(tempfile.mkdtemp())  # long form: Windows 8.3, macOS /tmp symlink
os.environ["XDG_CONFIG_HOME"] = _CFG
import sys as _sys
_sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "lib"))
from harness import assert_fresh
assert_fresh(BIN, os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
proc = subprocess.Popen([BIN, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)

def send(obj):
    body = json.dumps(obj).encode()
    proc.stdin.write(f"Content-Length: {len(body)}\r\n\r\n".encode() + body)
    proc.stdin.flush()

RAW_FRAMES = []
PROCS = [proc]

# a REAL file's URI, portably: "file://" + path is fine on POSIX and
# garbage on Windows (backslashes, bare drive colon) — as_uri() yields
# the well-formed spelling on both
def furi(p):
    q = pathlib.Path(p)
    # Windows only: expand 8.3 short names — the runner's TEMP is
    # RUNNER~1 while the server answers with the long form (resolve()
    # walks the real filesystem); POSIX stays byte-untouched (resolve()
    # would rewrite macOS's /tmp symlink out from under the server)
    if os.name == "nt":
        q = q.resolve()
    return q.as_uri()

# compare against a SERVER-derived URI: the wire form lowercases the
# drive (the VS Code convention) where as_uri uppercases it
def nuri(u):
    return u.lower() if os.name == "nt" else u

# a response that never arrives must FAIL loudly, not sit until the job
# timeout — every read loop here blocks on readline with no deadline
def _deadline():
    sys.stderr.write("LSP FAIL: harness deadline (180s) — a response never arrived\n")
    for p in PROCS:
        try:
            p.kill()
        except Exception:
            pass
    os._exit(1)

_wd = threading.Timer(180, _deadline)
_wd.daemon = True
_wd.start()

def read_msg():
    length = None
    while True:
        line = proc.stdout.readline()
        if not line:
            sys.exit("server closed stream")
        line = line.strip()
        if line.startswith(b"Content-Length:"):
            length = int(line.split(b":")[1])
        elif line == b"":
            break
    body = proc.stdout.read(length)
    RAW_FRAMES.append(body)
    return json.loads(body)

def expect(cond, why):
    if not cond:
        proc.kill()
        sys.exit(f"LSP FAIL: {why}")

URI = "file:///t.weir"

send({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}})
init = read_msg()
expect(init["result"]["capabilities"]["hoverProvider"], "capabilities missing")

# serverInfo.version reads the SAME source as `--version` — an editor and
# the CLI must report one stamp [D:masking-mechanized]. Pinned by equality,
# so the two cannot silently diverge.
srv = init["result"].get("serverInfo", {})
expect(srv.get("name") == "weir", f"serverInfo.name: {srv}")
cli_version = subprocess.check_output([BIN, "--version"]).decode().strip()
expect(srv.get("version") == cli_version,
       f"serverInfo.version {srv.get('version')!r} != --version {cli_version!r}")

# open a doc with an error -> diagnostic with code
send({"jsonrpc": "2.0", "method": "textDocument/didOpen",
      "params": {"textDocument": {"uri": URI, "text": "let Foo = 1\n"}}})
diag = read_msg()
expect(diag["method"] == "textDocument/publishDiagnostics", "expected diagnostics")
ds = diag["params"]["diagnostics"]
expect(len(ds) == 1 and ds[0]["code"] == "lowercase-binding", f"bad diags: {ds}")

# fix it -> diagnostics clear
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let files = [1; 2]\n\nprint $"{files |> Seq.length}"\n'}]}})
diag = read_msg()
expect(diag["params"]["diagnostics"] == [], "diagnostics should clear")

# quick fixes [D:structured-fixes]: the code action reads the published
# set, carries its diagnostic, and applying its edit clears the publish;
# the edit is the one `check --json` prints as `fix` (parity)
QF_TEXT = 'let count = 1\nprint $"{cont}"\n'
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI}, "contentChanges": [{"text": QF_TEXT}]}})
diag = read_msg()
expect([d["code"] for d in diag["params"]["diagnostics"]] == ["unbound"], f"the typo diag: {diag}")
send({"jsonrpc": "2.0", "id": 90, "method": "textDocument/codeAction",
      "params": {"textDocument": {"uri": URI},
                 "range": {"start": {"line": 1, "character": 0}, "end": {"line": 1, "character": 5}},
                 "context": {"diagnostics": []}}})
acts = read_msg()["result"]
expect([a["title"] for a in acts] == ["Replace with 'count'"], f"quick fix titles: {acts}")
expect(acts[0]["kind"] == "quickfix" and [d["code"] for d in acts[0]["diagnostics"]] == ["unbound"],
       f"the action carries its diagnostic: {acts[0]}")
qf_edits = acts[0]["edit"]["changes"][URI]

def apply_edits(text, edits):
    lines = text.split("\n")
    def off(pos):
        return sum(len(l) + 1 for l in lines[:pos["line"]]) + pos["character"]
    for e in sorted(edits, key=lambda e: (e["range"]["start"]["line"], e["range"]["start"]["character"]), reverse=True):
        text = text[:off(e["range"]["start"])] + e["newText"] + text[off(e["range"]["end"]):]
    return text

fixed = apply_edits(QF_TEXT, qf_edits)
expect(fixed == 'let count = 1\nprint $"{count}"\n', f"applied edit: {fixed!r}")
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI}, "contentChanges": [{"text": fixed}]}})
diag = read_msg()
expect(diag["params"]["diagnostics"] == [], f"the fix clears the publish: {diag}")
_qf = tempfile.mkdtemp()
_qfp = os.path.join(_qf, "qf.weir")
with open(_qfp, "w") as fh:
    fh.write(QF_TEXT)
_qfj = json.loads(subprocess.run([BIN, "check", "--json", _qfp], capture_output=True, text=True).stdout)
expect(len(_qfj) == 1 and "fix" in _qfj[0], f"check --json carries the fix: {_qfj}")
_qfe = [{"range": {"start": {"line": e["line"] - 1, "character": e["col"] - 1},
                   "end": {"line": e["endLine"] - 1, "character": e["endCol"] - 1}}, "newText": e["newText"]}
        for e in _qfj[0]["fix"]["edits"]]
expect(_qfe == qf_edits and _qfj[0]["fix"]["title"] == acts[0]["title"],
       f"check --json's fix is the LSP's edit: {_qfj[0]['fix']} vs {qf_edits}")
# the qualify family keeps its two actions (quickfix + source.fixAll)
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let xs = [1; 2]\nlet ys = xs |> where (fun x -> x > 1)\nprint $"{ys |> Seq.length}"\n'}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 91, "method": "textDocument/codeAction",
      "params": {"textDocument": {"uri": URI},
                 "range": {"start": {"line": 0, "character": 0}, "end": {"line": 3, "character": 0}},
                 "context": {"diagnostics": []}}})
acts = read_msg()["result"]
expect([(a["title"], a["kind"]) for a in acts] == [("Qualify: Seq.where", "quickfix"), ("Qualify all bare names in file", "source.fixAll")],
       f"the qualify actions: {acts}")
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let files = [1; 2]\n\nprint $"{files |> Seq.length}"\n'}]}})
expect(read_msg()["params"]["diagnostics"] == [], "back to the clean doc")

# init.weir carries init-only directives (#session/#alias) the script
# checker does not know — the LSP must not flag them (the col-0 #session
# was reported as "expecting identifier"). A real declaration error still
# shows, so the suppression is surgical, not a blanket mute.
# hover the binding RHS -> a type string
send({"jsonrpc": "2.0", "id": 2, "method": "textDocument/hover",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 5}}})
hover = read_msg()
expect(hover["result"] and "seq<int>" in hover["result"]["contents"]["value"],
       f"hover should show seq<int>: {hover}")

# a command-backed seq pulled twice -> the re-enumeration warning
# arrives as a squiggle-grade diagnostic (severity 2, on the second
# pull, naming the command) [D:reenum-warning]
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let pods = git ls-files\nprint $"{pods |> Seq.length}"\npods |> Seq.iter print\n'}]}})
diag = read_msg()
rds = [d for d in diag["params"]["diagnostics"] if d.get("code") == "re-enumeration"]
expect(len(rds) == 1 and rds[0]["severity"] == 2,
       f"expected one warning-severity re-enumeration diagnostic: {diag}")
expect(rds[0]["range"]["start"]["line"] == 2 and "re-runs 'git ls-files'" in rds[0]["message"],
       f"the squiggle lands on the second pull, naming the command: {rds[0]}")

# hover an INNER-let binder -> the bound VALUE's type, not the
# enclosing let-in's body type [PLAN-diagnostics-arc A2]
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": "let f n =\n    let xs = [\"a\"; \"b\"]\n    xs |> Seq.iter print\nf 1\n"}]}})
read_msg()  # diagnostics
send({"jsonrpc": "2.0", "id": 22, "method": "textDocument/hover",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 1, "character": 8}}})
hover2 = read_msg()
expect(hover2["result"] and "seq<string>" in hover2["result"]["contents"]["value"],
       f"inner binder should hover its value type: {hover2}")

# completion after Seq. -> members
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": "let n = [1] |> Seq.\n"}]}})
read_msg()  # diagnostics (an error — incomplete; fine)
send({"jsonrpc": "2.0", "id": 3, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 19}}})
comp = read_msg()
labels = [c["label"] for c in comp["result"]]
expect("Seq.map" in labels and "Seq.sortBy" in labels, f"Seq members missing: {labels[:10]}")

# signature help [D:signature-help]: both triggers declared; a space
# after `Seq.fold f` in a pipe stage answers one signature naming the
# head, the second parameter active (f supplied) and the last one marked
# as the piped value; a space inside a string answers null (the chatty
# trigger's null path)
shp = init["result"]["capabilities"]["signatureHelpProvider"]
expect(shp["triggerCharacters"] == ["(", " "] and shp["retriggerCharacters"] == [" "],
       f"signatureHelp triggers: {shp}")
SIG_LINE = "let r = [1] |> Seq.fold f "
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": SIG_LINE + "\n"}]}})
read_msg()  # diagnostics (f unbound; fine)
send({"jsonrpc": "2.0", "id": 30, "method": "textDocument/signatureHelp",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": len(SIG_LINE)}}})
sh = read_msg()["result"]
expect(sh and len(sh["signatures"]) == 1 and "Seq.fold" in sh["signatures"][0]["label"],
       f"one signature naming the head: {sh}")
expect(sh["activeSignature"] == 0 and sh["activeParameter"] == 1, f"f supplied, init active: {sh}")
params = sh["signatures"][0]["parameters"]
expect(len(params) == 3 and all(isinstance(p["label"], list) for p in params),
       f"three parameters with [start, end] labels: {params}")
expect("filled by the piped value" in params[2].get("documentation", ""),
       f"the pipe rule marks the last parameter: {params[2]}")
send({"jsonrpc": "2.0", "id": 31, "method": "textDocument/signatureHelp",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": len(SIG_LINE) - 1}}})
expect(read_msg()["result"]["activeParameter"] == 0, "the cursor inside the first argument")
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'print "Seq.fold "\n'}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 32, "method": "textDocument/signatureHelp",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": len('print "Seq.fold ')}}})
expect(read_msg()["result"] is None, "a space inside a string pops nothing")

# completion after a dot on a record type (ls row field)
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": "let f = ls |> Seq.head\n\nlet n = f.\n"}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 4, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 2, "character": 10}}})
comp = read_msg()
labels = [c["label"] for c in comp["result"]]
expect(any("name" in l for l in labels), f"record fields missing: {labels[:10]}")

# anonymous LITERAL [D:anon-literals]: hover shows the canonical name;
# dot completion on the binding offers the minted def's fields
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let anon = {| ip = "z"; n = 1 |}\n\nlet y = anon.\n'}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 45, "method": "textDocument/hover",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 5}}})
hov = read_msg()
expect(hov["result"] and "{| ip: string; n: int |}" in hov["result"]["contents"]["value"],
       f"anon literal binding should hover the canonical name: {hov}")
send({"jsonrpc": "2.0", "id": 46, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 2, "character": 13}}})
comp = read_msg()
labels = [c["label"] for c in comp["result"]]
expect("anon.ip" in labels and "anon.n" in labels, f"anon literal fields missing: {labels[:10]}")

# a `$` splice completes what the checker admits there
# [D:argv-splice-complete]: inside a yaml block the yaml splice law (seq,
# float, Yaml, Option — never a record); in argv nothing inside "…" or
# glued after `--x=`, never a bare record (its fields instead), the same
# filter inside $(…) and if/for bodies
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let xs = ["a"]\nlet fl = 1.5\nlet m = {| k = 1 |}\nlet d = yaml\n    a: $\n    b: $x\n'}]}})
read_msg()
yl = {}
for i, (ln, ch) in enumerate([(4, 8), (5, 9)]):
    send({"jsonrpc": "2.0", "id": 610 + i, "method": "textDocument/completion",
          "params": {"textDocument": {"uri": URI}, "position": {"line": ln, "character": ch}}})
    yl[i] = [c["label"] for c in read_msg()["result"]]
expect("xs" in yl[0] and "fl" in yl[0] and "m" not in yl[0], f"a yaml block's $ offers the yaml splices, not a record: {yl[0]}")
expect(yl[1] == ["xs"], f"a yaml block's $x offers xs: {yl[1]}")
# where the `$` is literal text, nothing: a text-block body, a yaml quoted
# scalar, a yaml comment, a yaml | block scalar, a // comment
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let xs = "a"\nlet t = <<<\n    echo $x\nlet d = yaml\n    a: "$x"\n    b: 1 # $x\n    c: |\n      $x\necho a // $x\n'}]}})
read_msg()
ll = {}
for i, (ln, ch) in enumerate([(2, 11), (4, 10), (5, 12), (7, 8), (8, 12)]):
    send({"jsonrpc": "2.0", "id": 615 + i, "method": "textDocument/completion",
          "params": {"textDocument": {"uri": URI}, "position": {"line": ln, "character": ch}}})
    ll[i] = [c["label"] for c in read_msg()["result"]]
expect(all(v == [] for v in ll.values()), f"a literal $ offers nothing (<<< body, yaml \"…\", yaml #, yaml |, //): {ll}")
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let qs = "s"\nlet qt = 1\ntype R = { name: string; tags: seq<string>; n: int; f: float }\nlet vr = { name = "a"; tags = ["t"]; n = 1; f = 1.0 }\necho "$q\necho --x=$q\necho $v\nlet z = $(echo $q\nif true then echo $q\nfor f in ["a"] do echo $q\necho $vr.\necho $@vr.\n'}]}})
read_msg()
sl = {}
for i, (ln, ch) in enumerate([(4, 8), (5, 11), (6, 7), (7, 17), (8, 20), (9, 25), (10, 9), (11, 10)]):
    send({"jsonrpc": "2.0", "id": 620 + i, "method": "textDocument/completion",
          "params": {"textDocument": {"uri": URI}, "position": {"line": ln, "character": ch}}})
    sl[i] = sorted(c["label"] for c in read_msg()["result"])
expect(sl[0] == [] and sl[1] == [], f"no splice pool inside a string or glued after --x=: {sl[0]} {sl[1]}")
expect("vr" not in sl[2], f"a bare record never completes after $: {sl[2]}")
expect(sl[3] == ["qs", "qt"] and sl[4] == ["qs", "qt"] and sl[5] == ["qs", "qt"], f"$(…)/if/for bodies filter as argv does: {sl[3]} {sl[4]} {sl[5]}")
expect(sl[6] == ["vr.n", "vr.name"], f"$vr. offers the fields $ admits: {sl[6]}")
expect(sl[7] == ["vr.tags"], f"$@vr. offers the seq<string> fields: {sl[7]}")

# the to-adapter slot [D:to-jsonl]: completion after `to ` offers
# jsonl (derived from builtinDocs), and the word hovers its own doc
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": "let out = [1] |> to \n"}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 47, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 20}}})
comp = read_msg()
labels = [c["label"] for c in comp["result"]]
expect(labels == ["csv", "json", "jsonl", "yaml"], f"to-adapter slot must offer exactly the writers: {labels[:10]}")
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": "let out = [1] |> to jsonl\nout |> Seq.iter print\n"}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 48, "method": "textDocument/hover",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 21}}})
hov = read_msg()
expect(hov["result"] and "one document per element" in hov["result"]["contents"]["value"],
       f"to jsonl should hover its own doc: {hov}")

# textEdit ranges: dot completion replaces the WHOLE dotted word (the
# Env.Env.fromFile doubling), and paren-nested completion still offers
# (micro's label-prefix filter needs textEdit to engage)
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI}, "contentChanges": [{"text": "let e = Env.\n"}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 41, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 12}}})
comp = read_msg()
item = comp["result"][0]
expect(item["textEdit"]["range"]["start"]["character"] == 8
       and item["textEdit"]["range"]["end"]["character"] == 12
       and item["textEdit"]["newText"] == item["label"],
       f"dot textEdit must span the dotted word: {item}")

send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI}, "contentChanges": [{"text": "print (Se\n"}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 42, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 9}}})
comp = read_msg()
expect(any(c["label"] == "Seq" and "textEdit" in c for c in comp["result"]),
       f"paren-nested completion with textEdit: {comp['result'][:3]}")

# param-dot fallback: lambda/function params are not in the env and
# mid-edit statements have no typed tree — declared-record fields are
# offered instead (t. inside a broken function body)
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": "type Target = { Stack: string; Env: string }\n\nlet quality t =\n    bicep lint (t.\n"}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 43, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 3, "character": 18}}})
labels = [c["label"] for c in read_msg()["result"]]
expect("t.Stack" in labels and "t.Env" in labels, f"param-dot fallback fields missing: {labels[:8]}")

# holes: a known function applied to an out-of-scope param still
# types the pipeline element exactly (targetEnv t |> ... -> EnvVar)
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let f t =\n    Env.fromFile t |> Seq.where (fun e -> e.\n'}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 44, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 1, "character": 44}}})
labels = [c["label"] for c in read_msg()["result"]]
expect(labels == ["e.name", "e.value"], f"hole inference should give exactly EnvVar fields: {labels}")

# error-recovery completion: a BROKEN statement's other lines type the
# param ("in let quality t we know what t is") — exact row fields, not
# the fallback; works through interp holes and dangling parens
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": "let quality t =\n    printerr t.Stack\n    printerr (t.\n"}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 45, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 2, "character": 16}}})
labels = [c["label"] for c in read_msg()["result"]]
expect(labels == ["t.Stack"], f"repair completion must give the body-inferred row exactly: {labels}")

send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let quality t =\n    printerr t.Stack\n    printerr $"q: {t.\n'}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 46, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 2, "character": 21}}})
labels = [c["label"] for c in read_msg()["result"]]
expect(labels == ["t.Stack"], f"repair completion through an interp hole: {labels}")

# open-row record compatibility: editing the very line that demanded
# Name still offers Name (the row fits inside declared Target); and
# mid-statement edits repair with cursor-local closers
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'type Target = { Name: string; Stack: string }\n\nlet quality t =\n    printerr $"q: {t.\n    printerr t.Stack\n'}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 47, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 3, "character": 21}}})
labels = [c["label"] for c in read_msg()["result"]]
expect(labels == ["t.Name", "t.Stack"], f"row-compat must restore the edited field: {labels}")

# the REPL's entry shapes in a document [D:entry-complete]: a for binder
# on the line above types the head inside a hole (its only occurrence is
# the cursor's), and the `_.` shorthand as a stage's argument after a for
# header's pipe completes the element's fields, while a bare `|> _.`
# stage over a seq offers nothing — the REPL and the LSP agree (a script
# spells `Seq.where`: bare members are the REPL session's)
FILEROW = ["bytes", "hidden", "kind", "modified", "name", "path", "target"]
for rid, text, pos, want in [
    (73, 'for p in ls |> Seq.where (fun f -> f.kind == Directory) do\n    print $"THIS: {p.}"\n',
     {"line": 1, "character": 21}, ["p." + f for f in FILEROW]),
    (74, 'for p in ls do\n    print $"THIS: {p.na}"\n', {"line": 1, "character": 23}, ["p.name"]),
    (75, "for p in ls |> _.\n", {"line": 0, "character": 17}, []),
    (78, "for p in ls |> Seq.map _.\n", {"line": 0, "character": 25}, ["_." + f for f in FILEROW]),
    (76, "let rows = ls\nrows |> Seq.map _.\n", {"line": 1, "character": 18}, ["_." + f for f in FILEROW]),
    (77, "ls |> Seq.map (fun x ->\n    x.\n", {"line": 1, "character": 6}, ["x." + f for f in FILEROW]),
]:
    send({"jsonrpc": "2.0", "method": "textDocument/didChange",
          "params": {"textDocument": {"uri": URI}, "contentChanges": [{"text": text}]}})
    read_msg()
    send({"jsonrpc": "2.0", "id": rid, "method": "textDocument/completion",
          "params": {"textDocument": {"uri": URI}, "position": pos}})
    labels = sorted(c["label"] for c in read_msg()["result"])
    expect(labels == want, f"entry-context completion {text!r}: {labels}")

# completion at line head -> a PATH command appears
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI}, "contentChanges": [{"text": "gi\n"}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 5, "method": "textDocument/completion",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 2}}})
comp = read_msg()
labels = [c["label"] for c in comp["result"]]
expect("git" in labels, f"PATH command missing at line head: {labels[:10]}")

# unicode round-trip: emoji + CJK in document text must survive the
# JSON reader (surrogate pairs — the hand-rolled reader's failure mode)
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let s = "\U0001F600 \u4e2d\u6587"\n\nprint s\n'}]}})
diag = read_msg()
expect(diag["params"]["diagnostics"] == [], f"unicode text must check clean: {diag}")

# relaxed escaping: quotes in messages are \" — never \u0022 (the
# default encoder's HTML-tuned escaping mangled in micro; user report)
expect(all(b"\\u0022" not in f for f in RAW_FRAMES), "u0022 escapes present in frames")

# a MALFORMED document URI must not kill the server [D:windows-s3] —
# the Windows hand-run watched a bare C:\ path crash it 5x. The bad
# open logs-and-skips (per-doc guard in refreshAll + the request-level
# backstop); the NEXT request still answers. Runs LAST in this section:
# the bad doc stays open and adds a publish per refresh, so the id-keyed
# drain below is the read discipline for everything after it.
send({"jsonrpc": "2.0", "method": "textDocument/didOpen",
      "params": {"textDocument": {"uri": "file://%%%bad%%%uri", "text": "1\n"}}})
send({"jsonrpc": "2.0", "id": 60, "method": "textDocument/hover",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 5}}})
badok = read_msg()
while badok.get("id") != 60:
    badok = read_msg()
expect("result" in badok, f"the server must survive a malformed URI: {badok}")

# close the bad doc and FENCE on one more id-keyed request so the
# message queue is positional again for the sections below
send({"jsonrpc": "2.0", "method": "textDocument/didClose",
      "params": {"textDocument": {"uri": "file://%%%bad%%%uri"}}})
send({"jsonrpc": "2.0", "id": 61, "method": "textDocument/hover",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 5}}})
fence = read_msg()
while fence.get("id") != 61:
    fence = read_msg()

# publishes ride the CLIENT's OWN URI spelling [D:lsp-uri-spelling]: a
# percent-encoded spelling must get its diagnostics under that exact
# string, with NO second publish under a re-derived spelling — the
# split is the Windows squiggle-blink (diag on ours, empty on theirs)
SPELL = "file:///tmp/%77eirspell-pin.weir"
send({"jsonrpc": "2.0", "method": "textDocument/didOpen",
      "params": {"textDocument": {"uri": SPELL, "text": "let Foo = 1\n"}}})
send({"jsonrpc": "2.0", "id": 62, "method": "textDocument/hover",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 5}}})
spell_pubs = {}
m = read_msg()
while m.get("id") != 62:
    if m.get("method") == "textDocument/publishDiagnostics":
        u = m["params"]["uri"]
        if "eirspell-pin" in u:
            spell_pubs[u] = len(m["params"]["diagnostics"])
    m = read_msg()
expect(spell_pubs.get(SPELL) == 1,
       f"diagnostics must land under the client's spelling: {spell_pubs}")
expect(list(spell_pubs) == [SPELL],
       f"no second publish under a re-derived spelling: {spell_pubs}")
send({"jsonrpc": "2.0", "method": "textDocument/didClose",
      "params": {"textDocument": {"uri": SPELL}}})
send({"jsonrpc": "2.0", "id": 63, "method": "textDocument/hover",
      "params": {"textDocument": {"uri": URI}, "position": {"line": 0, "character": 5}}})
fence = read_msg()
while fence.get("id") != 63:
    fence = read_msg()

# ---- semantic tokens [D:semantic-tokens] ----------------------------
expect(init["result"]["capabilities"]["semanticTokensProvider"]["legend"]["tokenTypes"]
       == ["weirCommandHead", "weirArgv", "weirSplice"], "token legend missing")

def decode(data):
    """the five-int delta scheme back to (line, char, len, type)."""
    out, line, char = [], 0, 0
    for i in range(0, len(data), 5):
        dl, dc, ln, ty, _mods = data[i:i + 5]
        line += dl
        char = char + dc if dl == 0 else dc
        out.append((line, char, ln, ty))
    return out

# the minimal two-line two-token case first (the encoding's off-by-one nest)
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": "echo one\necho two\n"}]}})
read_msg()  # diagnostics
send({"jsonrpc": "2.0", "id": 7, "method": "textDocument/semanticTokens/full",
      "params": {"textDocument": {"uri": URI}}})
toks = read_msg()
expect(decode(toks["result"]["data"])
       == [(0, 0, 4, 0), (0, 5, 3, 1), (1, 0, 4, 0), (1, 5, 3, 1)],
       f"two-token delta encoding: {toks}")

# value-headed pipeline [D:value-headed-pipe]: the command head colors in
# EXPRESSION position too (the walk recurses childExprs — it was always
# general; session 1's "empty" was a bare-statement discard error, not a
# walk gap). A library-headed pipe emits nothing.
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI},
                 "contentChanges": [{"text": 'let h = ["hi"] | cat\nlet n = [1] |> Seq.length\n'}]}})
read_msg()
send({"jsonrpc": "2.0", "id": 71, "method": "textDocument/semanticTokens/full",
      "params": {"textDocument": {"uri": URI}}})
toks = read_msg()
vh = decode(toks["result"]["data"])
expect((0, 17, 3, 0) in vh, f"value-headed head 'cat' must color: {vh}")
expect(not any(t[0] == 1 for t in vh), f"a library-headed pipe emits nothing: {vh}")

# the position-matrix fixture: statement cmd, block-let RHS, district,
# splices, shadowing, an expression stage
FIXTURE = """let path = "/etc"
let f r =
    let g = echo tag $r
    g |> Seq.length
if 1 > 0 then
    echo m one
let echo x = x
let y = echo 5
git status --porcelain |> Seq.map Str.trim
"""
send({"jsonrpc": "2.0", "method": "textDocument/didChange",
      "params": {"textDocument": {"uri": URI}, "contentChanges": [{"text": FIXTURE}]}})
read_msg()
import time
t0 = time.monotonic()
send({"jsonrpc": "2.0", "id": 8, "method": "textDocument/semanticTokens/full",
      "params": {"textDocument": {"uri": URI}}})
toks = read_msg()
elapsed = (time.monotonic() - t0) * 1000
got = decode(toks["result"]["data"])
expect((2, 12, 4, 0) in got and (2, 17, 3, 1) in got and (2, 21, 2, 2) in got,
       f"block-let RHS command must token: {got}")
expect((5, 4, 4, 0) in got and (5, 9, 1, 1) in got, f"command-group body must token: {got}")
expect((8, 0, 3, 0) in got and (8, 4, 6, 1) in got, f"statement command must token: {got}")
expect(not any(t[0] == 7 for t in got), f"the shadowed echo must emit nothing: {got}")
expect(not any(t[0] == 8 and t[1] > 23 for t in got),
       f"the expression stage after | must emit nothing: {got}")
expect(elapsed < 500, f"tokens latency {elapsed:.0f}ms exceeds the bound")

send({"jsonrpc": "2.0", "id": 6, "method": "shutdown", "params": {}})
read_msg()
send({"jsonrpc": "2.0", "method": "exit", "params": {}})
proc.wait(timeout=5)

# rootUri sets the resolution base, NOT the server's launch cwd: a
# relative-path command head must resolve the SAME regardless of where
# the editor launched the server (the Zed-vs-VSCode discrepancy).
repo = os.path.abspath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
import tempfile
p2 = subprocess.Popen([BIN, "lsp"], cwd=tempfile.gettempdir(),  # deliberately the WRONG cwd
                      stdin=subprocess.PIPE, stdout=subprocess.PIPE)
PROCS.append(p2)
def send2(obj):
    b = json.dumps(obj).encode()
    p2.stdin.write(f"Content-Length: {len(b)}\r\n\r\n".encode() + b); p2.stdin.flush()
def read2():
    length = None
    while True:
        line = p2.stdout.readline().strip()
        if line.startswith(b"Content-Length:"): length = int(line.split(b":")[1])
        elif line == b"": break
    return json.loads(p2.stdout.read(length))
send2({"jsonrpc": "2.0", "id": 1, "method": "initialize",
       "params": {"rootUri": furi(repo)}})
read2()
send2({"jsonrpc": "2.0", "method": "initialized", "params": {}})
# a script referencing a repo-relative command that EXISTS at the root
send2({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": furi(repo) + "/tools/fuzz.weir",
                                    "text": open(os.path.join(repo, "tools/fuzz.weir")).read()}}})
for _ in range(5):
    m = read2()
    if m.get("method") == "textDocument/publishDiagnostics":
        rds = m["params"]["diagnostics"]
        expect(len(rds) == 0, f"rootUri base must resolve ci/deep-lock.sh (wrong-cwd server): {rds}")
        break
send2({"jsonrpc": "2.0", "id": 2, "method": "shutdown", "params": {}}); read2()
send2({"jsonrpc": "2.0", "method": "exit", "params": {}}); p2.wait(timeout=5)

# init.weir carries init-only directives (#session/#alias) the script
# checker does not know [D:repl-init] — the LSP must not flag them (the
# col-0 #session was reported as "expecting identifier"), but ONLY for
# the REPL's own <configHome>/weir/init.weir, and a real declaration
# error must still surface. Isolated process (re-publishes desync a
# shared stream). The setup redirects the config home via
# XDG_CONFIG_HOME, which is POSIX-only: on Windows configDir() resolves
# through SpecialFolder.ApplicationData (the
# real roaming AppData) — %APPDATA% does not override it — so the test
# cannot plant init.weir where the LSP looks. The only Windows-specific
# code path is the case-insensitive path compare in isReplInitPath; the
# behavior it guards (directive suppression, field validation, value/key
# completion) is platform-agnostic and exercised here on POSIX.
if os.name == "nt":
    print("ok: init.weir LSP probes skipped on Windows (configDir uses SpecialFolder, not %APPDATA%)")
else:
    pI = subprocess.Popen([BIN, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
    PROCS.append(pI)
    def sendI(obj):
        b = json.dumps(obj).encode()
        pI.stdin.write(f"Content-Length: {len(b)}\r\n\r\n".encode() + b); pI.stdin.flush()
    def readI():
        length = None
        while True:
            line = pI.stdout.readline().strip()
            if line.startswith(b"Content-Length:"): length = int(line.split(b":")[1])
            elif line == b"": break
        return json.loads(pI.stdout.read(length))
    def init_diags():
        for _ in range(6):
            m = readI()
            if m.get("method") == "textDocument/publishDiagnostics" and nuri(m["params"]["uri"]) == nuri(INIT_URI):
                return m["params"]["diagnostics"]
        expect(False, "no diagnostics for the init uri")
    def init_change(text):
        sendI({"jsonrpc": "2.0", "method": "textDocument/didChange",
               "params": {"textDocument": {"uri": INIT_URI},
                          "contentChanges": [{"text": text}]}})
    sendI({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"rootUri": furi(repo)}}); readI()
    sendI({"jsonrpc": "2.0", "method": "initialized", "params": {}})
    INIT_URI = furi(os.path.join(_CFG, "weir", "init.weir"))
    sendI({"jsonrpc": "2.0", "method": "textDocument/didOpen",
           "params": {"textDocument": {"uri": INIT_URI,
                      "text": '#init\nlet prompt () = "> "\n\n#session {\n    prompt = prompt\n}\n'}}})
    expect(init_diags() == [], "#session/#alias must not be flagged in init.weir")
    # the marker is required: the canonical file without #init flags it
    init_change('let prompt () = "> "\n\n#session {\n    prompt = prompt\n}\n')
    expect("init-marker" in [d["code"] for d in init_diags()], "the canonical init without #init must flag init-marker")
    # a MARKED file anywhere is init-kind: no script-law noise
    STRAY_MARKED = furi(os.path.join(tempfile.mkdtemp(), "init.weir"))
    sendI({"jsonrpc": "2.0", "method": "textDocument/didOpen",
           "params": {"textDocument": {"uri": STRAY_MARKED,
                      "text": '#init\nlet helper () = "h"\n\n#session {\n    echoCap = 9\n}\n'}}})
    for _ in range(6):
        m = readI()
        if m.get("method") == "textDocument/publishDiagnostics" and nuri(m["params"]["uri"]) == nuri(STRAY_MARKED):
            expect(m["params"]["diagnostics"] == [], f"a #init-marked file is init-kind anywhere: {m['params']['diagnostics']}")
            break
    # init declarations are session exports: top-level names exist to be
    # used LATER, by the session — the loader never judges unused-ness,
    # so neither does the editor (the script law stays for ordinary files)
    init_change('#init\nlet prompt () = "> "\nlet helper () = "h"\n\n#session {\n    prompt = prompt\n}\n')
    expect(init_diags() == [], "a declaration unused in-file is not flagged — the session is the importer")
    # a genuine declaration error still surfaces (suppression is surgical) —
    # prompt stays defined so the field is clean; Bad is the error
    sendI({"jsonrpc": "2.0", "method": "textDocument/didChange",
           "params": {"textDocument": {"uri": INIT_URI},
                      "contentChanges": [{"text": '#init\nlet prompt () = "> "\nlet Bad = 1\n\n#session {\n    prompt = prompt\n}\n'}]}})
    expect("lowercase-binding" in [d["code"] for d in init_diags()], "a real init declaration error still shows")
    # a stray init.weir NOT under the config dir stays a normal script — its
    # #session is flagged (proving the path check, not the basename)
    STRAY = furi(os.path.join(tempfile.mkdtemp(), "init.weir"))
    sendI({"jsonrpc": "2.0", "method": "textDocument/didOpen",
           "params": {"textDocument": {"uri": STRAY, "text": "#session {\n    x = 1\n}\n"}}})
    for _ in range(6):
        m = readI()
        if m.get("method") == "textDocument/publishDiagnostics" and nuri(m["params"]["uri"]) == nuri(STRAY):
            expect(len(m["params"]["diagnostics"]) > 0, "a stray init.weir is a normal script — #session flagged")
            break
    # completion INSIDE a #session field value: a declared name completes (the
    # field is rewritten to its let-RHS, column-preserving) [D:session-prompt]
    def complete_at(uri, l, c, rid):
        sendI({"jsonrpc": "2.0", "id": rid, "method": "textDocument/completion",
               "params": {"textDocument": {"uri": uri}, "position": {"line": l, "character": c}}})
        m = readI()
        while m.get("id") != rid:
            m = readI()
        res = m["result"]
        return [i["label"] for i in (res["items"] if isinstance(res, dict) else res)]
    def hover_at(uri, l, c, rid):
        sendI({"jsonrpc": "2.0", "id": rid, "method": "textDocument/hover",
               "params": {"textDocument": {"uri": uri}, "position": {"line": l, "character": c}}})
        m = readI()
        while m.get("id") != rid:
            m = readI()
        r = m["result"]
        return r["contents"]["value"] if r else None
    # a #session field key hovers as the KEY + its schema type, never the
    # rewritten binder (`_nv`/`_rompt`) [D:init-marker]
    sendI({"jsonrpc": "2.0", "method": "textDocument/didChange",
           "params": {"textDocument": {"uri": INIT_URI},
                      "contentChanges": [{"text": '#init\nlet prompt st = "> "\n\n#session {\n    env = [("A", "B")]\n    prompt = prompt\n}\n'}]}})
    init_diags()
    envh = hover_at(INIT_URI, 4, 5, 30)  # on 'env'
    expect(envh == "env : seq<string * string>", f"env key hovers its schema type, not _nv: {envh!r}")
    ph = hover_at(INIT_URI, 5, 5, 31)  # on the 'prompt' key
    expect(ph and ph.startswith("prompt : string"), f"prompt key hovers its schema forms, not _rompt: {ph!r}")
    # inlay hints anchor on the RAW lines [D:inlay-hints]: a #session field
    # is rewritten to `let _nv = v` for the checker, and that binder is
    # nobody's — no hint lands on a field line
    sendI({"jsonrpc": "2.0", "id": 32, "method": "textDocument/inlayHint",
           "params": {"textDocument": {"uri": INIT_URI},
                      "range": {"start": {"line": 0, "character": 0}, "end": {"line": 7, "character": 0}}}})
    m = readI()
    while m.get("id") != 32:
        m = readI()
    field_hints = [h for h in (m["result"] or []) if h["position"]["line"] in (4, 5)]
    expect(field_hints == [], f"no inlay hint on a #session field line: {field_hints}")
    sendI({"jsonrpc": "2.0", "method": "textDocument/didChange",
           "params": {"textDocument": {"uri": INIT_URI},
                      "contentChanges": [{"text": '#init\nlet greeter () = "> "\n\n#session {\n    prompt = gr\n}\n'}]}})
    init_diags()
    labels = complete_at(INIT_URI, 4, 14, 10)  # after 'gr' in the value (#init shifts +1)
    expect("greeter" in labels, f"a declared name completes in a #session field value: {labels[:8]}")
    # completion at a field-NAME position offers the #session keys (closed set)
    sendI({"jsonrpc": "2.0", "method": "textDocument/didChange",
           "params": {"textDocument": {"uri": INIT_URI},
                      "contentChanges": [{"text": '#init\nlet greeter () = "> "\n\n#session {\n    e\n}\n'}]}})
    init_diags()
    klabels = complete_at(INIT_URI, 4, 5, 11)  # after 'e' at a field-name slot (#init shifts +1)
    expect(set(klabels) == {"echoCap", "env"}, f"a field-name slot offers the #session keys, closed: {klabels}")
    # #session field validation: an unknown key, and a value of the wrong
    # type for its key, are errors (the value-as-expression check alone would
    # miss both) [D:session-prompt]
    init_change('#init\n#session {\n    echoCpa = 5\n}\n')
    expect("session-key" in [d["code"] for d in init_diags()], "an unknown #session key is flagged")
    init_change('#init\n#session {\n    cwd = 42\n}\n')
    tdiags = init_diags()
    expect(any(d["code"] == "session-type" and "expects a string" in d["message"] for d in tdiags),
           f"a wrong-typed #session value is flagged: {[d['code'] for d in tdiags]}")
    # a #alias command completes against PATH (git is present in a git CI)
    init_change('#init\n#alias g = gi\n')
    init_diags()
    acmd = complete_at(INIT_URI, 1, 13, 12)  # after 'gi' in the alias command (#init shifts +1)
    expect(any(l.startswith("git") for l in acmd), f"a #alias command completes against PATH: {acmd[:6]}")
    sendI({"jsonrpc": "2.0", "id": 2, "method": "shutdown", "params": {}}); readI()
    sendI({"jsonrpc": "2.0", "method": "exit", "params": {}}); pI.wait(timeout=5)

# ---- modules: per-URI diagnostics + buffer-over-disk (session 4) ----
# A module's error lands on the module's OWN uri (even when only the entry is
# open), and an OPEN dependency's unsaved buffer wins over disk (decision 14).
import tempfile
td = tempfile.mkdtemp()
modp = os.path.join(td, "mod.weir"); entryp = os.path.join(td, "main.weir")
open(modp, "w").write("module Mod\nlet base : int\nlet base = 10\n")  # clean on disk, signed = exported
open(entryp, "w").write('import "./mod.weir"\nprint (show Mod.base)\n')
p3 = subprocess.Popen([BIN, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
PROCS.append(p3)
def send3(o):
    b = json.dumps(o).encode()
    p3.stdin.write(f"Content-Length: {len(b)}\r\n\r\n".encode() + b); p3.stdin.flush()
def read3():
    length = None
    while True:
        line = p3.stdout.readline().strip()
        if line.startswith(b"Content-Length:"): length = int(line.split(b":")[1])
        elif line == b"": break
    return json.loads(p3.stdout.read(length))
send3({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}}); read3()
entry_uri = furi(entryp); mod_uri = furi(modp)
send3({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": entry_uri, "text": open(entryp).read()}}})
got = {}
for _ in range(3):
    m = read3()
    if m.get("method") == "textDocument/publishDiagnostics":
        got[m["params"]["uri"]] = m["params"]["diagnostics"]; break
expect(got.get(entry_uri) == [], f"a clean entry importing a clean module publishes empty: {got}")
# open the module with a BROKEN buffer (disk stays clean)
send3({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": mod_uri, "text": "module Mod\nlet base : int\nlet base = Str.trim 5\n"}}})
seen = {}
for _ in range(5):
    m = read3()
    if m.get("method") == "textDocument/publishDiagnostics":
        seen[m["params"]["uri"]] = m["params"]["diagnostics"]
        if seen.get(mod_uri): break
expect(mod_uri in seen and any("expected string" in d["message"] for d in seen[mod_uri]),
       f"a module error publishes on its OWN uri, buffer over disk: {seen}")
send3({"jsonrpc": "2.0", "id": 9, "method": "shutdown", "params": {}}); read3()
send3({"jsonrpc": "2.0", "method": "exit", "params": {}}); p3.wait(timeout=5)

# ---- cross-file navigation [D:lsp-cross-file] -----------------------
# hover and definition cross the file boundary: module members, the
# import path, and signed commands — Locations carry the CLIENT's URI
# for open targets, pathToUri only for files the client never named.
td2 = tempfile.mkdtemp()
os.makedirs(os.path.join(td2, ".weir", "sigs"))
libp = os.path.join(td2, "lib.weir")
open(libp, "w").write("module Lib\n\n/// doubles a number\nlet double : int -> int\n\nlet double n = n * 2\n")
open(os.path.join(td2, ".weir", "sigs", "mytool.weir"), "w").write(
    'module Mytool\nlet version = "mytool 1.0"\ntype Cmd = {\n    /// run without side effects\n    dryRun: bool\n}\n')
entp = os.path.join(td2, "main.weir")
ENTRY = '#sig mytool\nimport "./lib.weir" as Lib\n\nlet x = Lib.double 21\nlet st = mytool --dry-run\nprint (show x)\n'
open(entp, "w").write(ENTRY)
p4 = subprocess.Popen([BIN, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
PROCS.append(p4)
def send4(o):
    b = json.dumps(o).encode()
    p4.stdin.write(f"Content-Length: {len(b)}\r\n\r\n".encode() + b); p4.stdin.flush()
def read4():
    length = None
    while True:
        line = p4.stdout.readline().strip()
        if line.startswith(b"Content-Length:"): length = int(line.split(b":")[1])
        elif line == b"": break
    return json.loads(p4.stdout.read(length))
def req4(i, method, uri, line, char):
    send4({"jsonrpc": "2.0", "id": i, "method": method,
           "params": {"textDocument": {"uri": uri}, "position": {"line": line, "character": char}}})
    m = read4()
    while m.get("id") != i:
        m = read4()
    return m
send4({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}}); read4()
ent_uri = furi(entp)
send4({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": ent_uri, "text": ENTRY}}})

# a module member hovers its annotated signature + the /// doc read from
# the MODULE file, in the local format (type, blank line, doc); each line
# ends in a space for clients that drop newlines [D:hover-reflow]
v = req4(2, "textDocument/hover", ent_uri, 3, 13)["result"]["contents"]["value"]
expect(v == "Lib.double (n: int) : int \n \ndoubles a number",
       f"module member hover must read the module's doc: {v!r}")

# definition crosses to the UNOPENED module file — pathToUri spelling
d = req4(3, "textDocument/definition", ent_uri, 3, 13)["result"]
expect(d and nuri(d["uri"]) == nuri(furi(libp))
       and d["range"]["start"] == {"line": 3, "character": 4},
       f"cross-file definition to the unopened module: {d}")

# definition on the import path opens the module file at 0:0
d = req4(4, "textDocument/definition", ent_uri, 1, 12)["result"]
expect(d and nuri(d["uri"]) == nuri(furi(libp)) and d["range"]["start"]["line"] == 0,
       f"import-path definition: {d}")

# a signed head hovers identity + the RECORDED version (mytool is NOT on
# PATH — nothing spawns), and definition opens the sig file
v = req4(5, "textDocument/hover", ent_uri, 4, 10)["result"]["contents"]["value"]
expect("signed command" in v and "partial signature" in v and "version: mytool 1.0" in v,
       f"signed head hover: {v!r}")
d = req4(6, "textDocument/definition", ent_uri, 4, 10)["result"]
expect(d and d["uri"].endswith("/.weir/sigs/mytool.weir"), f"head definition: {d}")

# a flag hovers its field's type + /// doc from the sig file, and jumps
# to the field declaration
v = req4(7, "textDocument/hover", ent_uri, 4, 19)["result"]["contents"]["value"]
expect(v == "bool \n \nrun without side effects", f"flag hover: {v!r}")
d = req4(8, "textDocument/definition", ent_uri, 4, 19)["result"]
expect(d and d["uri"].endswith("/mytool.weir") and d["range"]["start"] == {"line": 4, "character": 4},
       f"flag definition: {d}")

# command-position signature help off the sig file alone [D:signature-help]:
# the typed line with one parameter per flag, its /// doc — mytool is NOT
# on PATH (no spawn)
sh = req4(12, "textDocument/signatureHelp", ent_uri, 4, len("let st = mytool --dry-run"))["result"]
expect(sh and sh["signatures"][0]["label"] == "mytool --dry-run"
       and sh["signatures"][0]["parameters"][0]["documentation"] == "run without side effects"
       and sh["activeParameter"] == 0,
       f"signed command signature help: {sh}")

# once the target is OPEN under the client's own spelling, Locations ride
# THAT string [D:lsp-uri-spelling] — never a re-derived one
lib_spelled = furi(os.path.dirname(libp)) + "/%6Cib.weir"
send4({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": lib_spelled, "text": open(libp).read()}}})
d = req4(9, "textDocument/definition", ent_uri, 3, 13)["result"]
expect(d and d["uri"] == lib_spelled, f"open target must use the client's spelling: {d}")

# invalidation: editing the module BUFFER (spelled URI, unsaved) refreshes
# the importer's hover — buffer over disk through the decoded-path match
send4({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": lib_spelled},
                  "contentChanges": [{"text": "module Lib\n\n/// TRIPLES a number\nlet double : int -> int\n\nlet double n = n * 3\n"}]}})
v = req4(10, "textDocument/hover", ent_uri, 3, 13)["result"]["contents"]["value"]
expect("TRIPLES a number" in v, f"module edit must refresh the importer's hover: {v!r}")

send4({"jsonrpc": "2.0", "id": 11, "method": "shutdown", "params": {}})
m = read4()
while m.get("id") != 11:
    m = read4()
send4({"jsonrpc": "2.0", "method": "exit", "params": {}}); p4.wait(timeout=5)

# ---- one pipeline, three consumers [D:walk-findings] ----------------
# the same two-error script through `check --json`, the runner, and an
# LSP didOpen: one diagnostics pipeline means identical code/line/col
# everywhere (LSP 0-based by protocol; the runner stops at the FIRST
# error by design, so it vouches for that one)
import re as _re, tempfile as _tf, time as _time
_pd = _tf.mkdtemp()
_pf = os.path.join(_pd, "parity.weir")
_ptext = 'let x = 1 + "a"\nlet Foo = 2\nprint "hi"\n'
open(_pf, "w").write(_ptext)

cj = json.loads(subprocess.run([BIN, "check", "--json", _pf],
                               capture_output=True, text=True).stdout)
expect(len(cj) == 2, f"check --json must report both errors: {cj}")
cj_rows = [(d["code"], d["line"], d["col"]) for d in cj]

rout = subprocess.run([BIN, _pf], capture_output=True, text=True).stderr
mr = _re.match(r"^" + _re.escape(_pf) + r":(\d+):(\d+): ", rout)
expect(mr, f"runner diagnostic must carry file:line:col: {rout!r}")
expect((int(mr.group(1)), int(mr.group(2))) == cj_rows[0][1:],
       f"runner and check --json must agree on the first error: {rout!r} vs {cj_rows}")

p5 = subprocess.Popen([BIN, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
PROCS.append(p5)

def send5(obj):
    body = json.dumps(obj).encode()
    p5.stdin.write(f"Content-Length: {len(body)}\r\n\r\n".encode() + body)
    p5.stdin.flush()

def read5():
    length = None
    while True:
        line = p5.stdout.readline()
        if not line:
            sys.exit("parity server closed stream")
        line = line.strip()
        if line.startswith(b"Content-Length:"):
            length = int(line.split(b":")[1])
        elif line == b"":
            break
    return json.loads(p5.stdout.read(length))

send5({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}})
read5()
p5uri = furi(_pf)
send5({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": p5uri, "text": _ptext}}})
m = read5()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read5()
lsp_rows = sorted((d["code"], d["range"]["start"]["line"] + 1,
                   d["range"]["start"]["character"] + 1)
                  for d in m["params"]["diagnostics"])
expect(lsp_rows == sorted(cj_rows),
       f"LSP and check --json must agree code/line/col: {lsp_rows} vs {sorted(cj_rows)}")

# recheck latency: a didChange republishes within 500ms — the editor's
# keystroke-to-squiggle budget, lenient over a 3-line file on AOT
send5({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": p5uri},
                  "contentChanges": [{"text": 'let x = 1\nprint (show x)\n'}]}})
_t0 = _time.monotonic()
m = read5()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read5()
_dt = _time.monotonic() - _t0
expect(m["params"]["diagnostics"] == [], f"the fix must clear: {m['params']}")
expect(_dt < 0.5, f"recheck must republish within 500ms, took {_dt:.3f}s")

# ---- block-level recovery [D:block-recovery] -------------------------
# the receipt: a multi-line let with one bad inner line, then statements
# using it. The three consumers still agree on the ONE error (the
# recovery pass reports nothing of its own); hover above and below the
# bad line both answer, definition inside jumps, a position in the hole
# is null, and the open publishes exactly once (the squiggle-blink pin's
# shape)
_rf = os.path.join(_pd, "receipt.weir")
_rtext = ("let sub a b =\n"
          "    let total = a * b\n"
          "    let bad = total + \"x\"\n"
          "    let doubled = total * 2\n"
          "    print (show doubled)\n"
          "    doubled\n"
          "\n"
          "let r = sub 1 2\n"
          "print (show r)\n")
open(_rf, "w").write(_rtext)
rj = json.loads(subprocess.run([BIN, "check", "--json", _rf],
                               capture_output=True, text=True).stdout)
expect(len(rj) == 1 and rj[0]["line"] == 3,
       f"check --json must report the one inner error: {rj}")
rj_rows = [(d["code"], d["line"], d["col"]) for d in rj]
rout = subprocess.run([BIN, _rf], capture_output=True, text=True).stderr
mr = _re.match(r"^" + _re.escape(_rf) + r":(\d+):(\d+): ", rout)
expect(mr and (int(mr.group(1)), int(mr.group(2))) == rj_rows[0][1:],
       f"runner and check --json must agree on the receipt's error: {rout!r} vs {rj_rows}")

r5uri = furi(_rf)
_t0 = _time.monotonic()
send5({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": r5uri, "text": _rtext}}})
send5({"jsonrpc": "2.0", "id": 81, "method": "textDocument/hover",
       "params": {"textDocument": {"uri": r5uri}, "position": {"line": 1, "character": 8}}})
r_pubs = []
m = read5()
while m.get("id") != 81:
    if m.get("method") == "textDocument/publishDiagnostics" and nuri(m["params"]["uri"]) == nuri(r5uri):
        if not r_pubs:
            _dt = _time.monotonic() - _t0
        r_pubs.append(m["params"]["diagnostics"])
    m = read5()
expect(len(r_pubs) == 1, f"the open must publish exactly once: {len(r_pubs)}")
expect(sorted((d["code"], d["range"]["start"]["line"] + 1, d["range"]["start"]["character"] + 1)
              for d in r_pubs[0]) == sorted(rj_rows),
       f"LSP and check --json must agree on the receipt's error: {r_pubs[0]} vs {rj_rows}")
expect(_dt < 0.5, f"the recovery pass must stay inside the recheck budget, took {_dt:.3f}s")
expect(m["result"] and "total : int" in m["result"]["contents"]["value"],
       f"hover above the bad line must answer: {m}")
send5({"jsonrpc": "2.0", "id": 82, "method": "textDocument/hover",
       "params": {"textDocument": {"uri": r5uri}, "position": {"line": 3, "character": 18}}})
m = read5()
while m.get("id") != 82:
    m = read5()
expect(m["result"] and "int" in m["result"]["contents"]["value"],
       f"hover below the bad line must answer: {m}")
send5({"jsonrpc": "2.0", "id": 83, "method": "textDocument/hover",
       "params": {"textDocument": {"uri": r5uri}, "position": {"line": 2, "character": 14}}})
m = read5()
while m.get("id") != 83:
    m = read5()
expect(m.get("result") is None, f"a position inside the hole must answer null: {m}")
send5({"jsonrpc": "2.0", "id": 84, "method": "textDocument/definition",
       "params": {"textDocument": {"uri": r5uri}, "position": {"line": 3, "character": 18}}})
m = read5()
while m.get("id") != 84:
    m = read5()
loc = m.get("result")
expect(loc and loc["range"]["start"] == {"line": 1, "character": 8},
       f"definition inside the broken statement must jump to the binder above the bad line: {m}")
send5({"jsonrpc": "2.0", "method": "textDocument/didClose",
       "params": {"textDocument": {"uri": r5uri}}})
sys.stderr.write(f"lsp-e2e: receipt open->publish {_dt*1000:.0f}ms (recovery pass included)\n")

# ---- formatting: wired and answering [D:testing-residue] -------------
# a misformatted doc gets ONE whole-document TextEdit whose newText is
# fmt's output; a canonical doc gets an empty edit list
send5({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": "file:///fmt.weir",
                                   "text": "let deep =\n    match 1 with\n        | 1 -> 1\n        | _ -> 0\n"}}})
send5({"jsonrpc": "2.0", "id": 71, "method": "textDocument/formatting",
       "params": {"textDocument": {"uri": "file:///fmt.weir"},
                  "options": {"tabSize": 4, "insertSpaces": True}}})
m = read5()
while m.get("id") != 71:
    m = read5()
edits = m.get("result")
expect(isinstance(edits, list) and len(edits) == 1,
       f"formatting must answer one whole-doc edit: {m}")
expect("    | 1 -> 1" in edits[0]["newText"],
       f"the edit carries fmt's arm re-alignment: {edits[0]['newText']!r}")

send5({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": "file:///fmt.weir"},
                  "contentChanges": [{"text": edits[0]["newText"]}]}})
send5({"jsonrpc": "2.0", "id": 72, "method": "textDocument/formatting",
       "params": {"textDocument": {"uri": "file:///fmt.weir"},
                  "options": {"tabSize": 4, "insertSpaces": True}}})
m = read5()
while m.get("id") != 72:
    m = read5()
expect(m.get("result") == [] or m.get("result") is None,
       f"a canonical doc needs no edits: {m}")

# formatting is `weir fmt`'s own entry point [D:fmt-v1]: the shebang
# rides verbatim, the text ends in one newline, and where the CLI refuses
# (an indented first statement under a shebang) there are no edits
def format5(rid, text):
    uri = f"file:///fmt{rid}.weir"
    send5({"jsonrpc": "2.0", "method": "textDocument/didOpen",
           "params": {"textDocument": {"uri": uri, "text": text}}})
    send5({"jsonrpc": "2.0", "id": rid, "method": "textDocument/formatting",
           "params": {"textDocument": {"uri": uri},
                      "options": {"tabSize": 4, "insertSpaces": True}}})
    m = read5()
    while m.get("id") != rid:
        m = read5()
    return m.get("result")

r = format5(73, "#!/usr/bin/env weir  \nlet x=1\nprint (show x)\n")
expect(isinstance(r, list) and len(r) == 1
       and r[0]["newText"] == "#!/usr/bin/env weir  \nlet x = 1\nprint (show x)\n",
       f"the shebang rides verbatim: {r}")
r = format5(74, "let x=1\nprint (show x)")
expect(isinstance(r, list) and len(r) == 1 and r[0]["newText"].endswith("print (show x)\n"),
       f"the formatted text ends in a newline: {r}")
r = format5(75, "#!/usr/bin/env weir\n  print \"a\"\n")
expect(r == [] or r is None, f"where the CLI refuses, no edits: {r}")
# a doc check cannot parse is refused too [D:fmt-parse-gate]
r = format5(76, "let x = (1 +\nprint  x\n")
expect(r == [] or r is None, f"an unparseable doc gets no edits: {r}")

send5({"jsonrpc": "2.0", "id": 2, "method": "shutdown", "params": {}})
m = read5()
while m.get("id") != 2:
    m = read5()
send5({"jsonrpc": "2.0", "method": "exit", "params": {}}); p5.wait(timeout=5)

# ---- sig flag completion [D:sig-flag-completion] --------------------
# a `-`-word after a sig'd tool completes the sig's LONGS in kebab
# spelling — without this, editors word-complete the sig file's
# camelCase field names and comment words, which the checker rejects
td6 = tempfile.mkdtemp()
os.makedirs(os.path.join(td6, ".weir", "sigs"), exist_ok=True)
open(os.path.join(td6, ".weir", "sigs", "comptool.weir"), "w").write(
    "module Comptool\n"
    "let version = \"1.0\"\n"
    "type PsFlags = {\n"
    "    /// sandboxes separated scraped server words never complete\n"
    "    scope: bool\n"
    "    sessionId: bool\n"
    "    settings: bool\n"
    "}\n"
    "type Level = | Low | High\n"
    "type RunFlags = {\n"
    "    slow: bool\n"
    "    verbose: bool\n"
    "    /// read settings from file\n"
    "    config: string\n"
    "    level: Level\n"
    "    note: string\n"
    "}\n"
    "type PsDeepFlags = {\n"
    "    depth: bool\n"
    "}\n"
    "type Cmd =\n"
    "    | Ps of PsFlags\n"
    "    | Run of RunFlags\n"
    "    | PsDeep of PsDeepFlags\n")
docp6 = os.path.join(td6, "use.weir")
doc6 = "#sig comptool\ncomptool ps --s"
open(docp6, "w").write(doc6 + "\n")
p6 = subprocess.Popen([BIN, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE, cwd=td6)
PROCS.append(p6)
def send6(o):
    b = json.dumps(o).encode()
    p6.stdin.write(f"Content-Length: {len(b)}\r\n\r\n".encode() + b); p6.stdin.flush()
def read6():
    length = None
    while True:
        line = p6.stdout.readline().strip()
        if line.startswith(b"Content-Length:"): length = int(line.split(b":")[1])
        elif line == b"": break
    return json.loads(p6.stdout.read(length))
send6({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}}); read6()
uri6 = furi(docp6)
send6({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": uri6, "text": doc6 + "\n"}}})
m = read6()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read6()
send6({"jsonrpc": "2.0", "id": 61, "method": "textDocument/completion",
       "params": {"textDocument": {"uri": uri6}, "position": {"line": 1, "character": len("comptool ps --s")}}})
m = read6()
while m.get("id") != 61:
    m = read6()
labels6 = [c["label"] for c in m["result"]]
expect("--scope" in labels6 and "--session-id" in labels6 and "--settings" in labels6,
       f"sig flags must complete in kebab spelling: {labels6[:12]}")
expect(all(l.startswith("--") for l in labels6),
       f"a -word position offers flags ONLY, never buffer words: {labels6[:12]}")
expect(not any("sandbox" in l for l in labels6), f"comment words must not complete: {labels6[:12]}")
expect("--slow" not in labels6, f"a SCOPED sig completes only the matched case: {labels6[:12]}")
# bare `--` and `-` answer too — `-` is a declared trigger character,
# and a single dash offers the shorts beside the longs
send6({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": uri6}, "contentChanges": [{"text": "#sig comptool\ncomptool ps --\n"}]}})
m = read6()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read6()
send6({"jsonrpc": "2.0", "id": 64, "method": "textDocument/completion",
       "params": {"textDocument": {"uri": uri6}, "position": {"line": 1, "character": len("comptool ps --")}}})
m = read6()
while m.get("id") != 64:
    m = read6()
labels64 = [c["label"] for c in m["result"]]
expect("--scope" in labels64, f"bare -- must offer the longs: {labels64[:8]}")
# SUB TOKENS complete at every depth [D:scoped-sigs]: `comptool p` offers
# the token `ps` (never a record/case name), and after `ps ` the next
# segment `deep` un-glues from the ps-deep key
send6({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": uri6}, "contentChanges": [{"text": "#sig comptool\ncomptool p\n"}]}})
m = read6()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read6()
send6({"jsonrpc": "2.0", "id": 65, "method": "textDocument/completion",
       "params": {"textDocument": {"uri": uri6}, "position": {"line": 1, "character": len("comptool p")}}})
m = read6()
while m.get("id") != 65:
    m = read6()
labels65 = [c["label"] for c in m["result"]]
expect("ps" in labels65, f"the sub token completes: {labels65[:8]}")
expect("Ps" not in labels65 and "PsFlags" not in labels65, f"never the case/record spelling: {labels65[:8]}")
send6({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": uri6}, "contentChanges": [{"text": "#sig comptool\ncomptool ps d\n"}]}})
m = read6()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read6()
send6({"jsonrpc": "2.0", "id": 66, "method": "textDocument/completion",
       "params": {"textDocument": {"uri": uri6}, "position": {"line": 1, "character": len("comptool ps d")}}})
m = read6()
while m.get("id") != 66:
    m = read6()
labels66 = [c["label"] for c in m["result"]]
expect("deep" in labels66, f"the NESTED segment un-glues: {labels66[:8]}")
# the shared completer [D:sig-arg-complete] — what the REPL's Tab offers:
# a flag's value by arity (a file flag defers to paths, an enumerated one
# offers its choices — after `--flag=` too —, a plain one nothing)
def labels_at6(doc, rid, trigger=None):
    send6({"jsonrpc": "2.0", "method": "textDocument/didChange",
           "params": {"textDocument": {"uri": uri6}, "contentChanges": [{"text": "#sig comptool\n" + doc + "\n"}]}})
    m = read6()
    while m.get("method") != "textDocument/publishDiagnostics":
        m = read6()
    params = {"textDocument": {"uri": uri6}, "position": {"line": 1, "character": len(doc)}}
    if trigger is not None:
        params["context"] = {"triggerKind": 2, "triggerCharacter": trigger}
    send6({"jsonrpc": "2.0", "id": rid, "method": "textDocument/completion", "params": params})
    m = read6()
    while m.get("id") != rid:
        m = read6()
    return [c["label"] for c in m["result"]]
l67 = labels_at6("comptool run --config ", 67)
expect("use.weir" in l67, f"a file flag's value completes as a path: {l67[:8]}")
l68 = labels_at6("comptool run --level=", 68)
expect(sorted(l68) == ["high", "low"], f"--flag= offers the enumerated value part: {l68[:8]}")
l69 = labels_at6("comptool run --level h", 69)
expect(l69 == ["high"], f"the next word after an enumerated flag: {l69[:8]}")
l70 = labels_at6("comptool run --note ", 70)
expect(l70 == [], f"a plain value offers nothing: {l70[:8]}")
l71 = labels_at6("comptool ", 71)
expect(sorted(l71) == ["ps", "run"], f"the subcommand words after the tool: {l71[:8]}")
# a space opens the list by itself only in a closed slot
# [D:lsp-space-trigger]: after a sig'd tool, never in ordinary code
l72 = labels_at6("comptool ", 72, " ")
expect(sorted(l72) == ["ps", "run"], f"a space after a sig'd tool offers its subcommands: {l72[:8]}")
l73 = labels_at6("let x = ", 73, " ")
expect(l73 == [], f"a space in ordinary code offers nothing: {l73[:8]}")
l74 = labels_at6("    ", 74, " ")
expect(l74 == [], f"an indent's space offers nothing: {l74[:8]}")
l75 = labels_at6("pri", 75)
expect("print" in l75, f"an asked-for completion is unchanged: {l75[:8]}")
# go-to-definition into the sig [D:scoped-sigs]: a flag lands on its
# FIELD, a sub token on its case's RECORD declaration
sig6 = furi(os.path.join(td6, ".weir", "sigs", "comptool.weir"))
doc6b = "#sig comptool\ncomptool ps --scope x"
send6({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": uri6}, "contentChanges": [{"text": doc6b + "\n"}]}})
m = read6()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read6()
send6({"jsonrpc": "2.0", "id": 62, "method": "textDocument/definition",
       "params": {"textDocument": {"uri": uri6}, "position": {"line": 1, "character": len("comptool ps --sc")}}})
m = read6()
while m.get("id") != 62:
    m = read6()
loc = m["result"]
expect(loc and nuri(loc["uri"]) == nuri(sig6), f"a flag must define into the sig file: {loc}")
expect(loc["range"]["start"]["line"] == 4, f"…on the scope field's line: {loc}")
send6({"jsonrpc": "2.0", "id": 63, "method": "textDocument/definition",
       "params": {"textDocument": {"uri": uri6}, "position": {"line": 1, "character": len("comptool p")}}})
m = read6()
while m.get("id") != 63:
    m = read6()
loc = m["result"]
expect(loc and nuri(loc["uri"]) == nuri(sig6), f"a sub token must define into the sig file: {loc}")
expect(loc["range"]["start"]["line"] == 2, f"…on the PsFlags record line: {loc}")
send6({"jsonrpc": "2.0", "id": 2, "method": "shutdown", "params": {}})
m = read6()
while m.get("id") != 2:
    m = read6()
send6({"jsonrpc": "2.0", "method": "exit", "params": {}}); p6.wait(timeout=5)

# ---- references, highlight, rename [D:lsp-rename] -------------------
# one server, the request shapes VS Code sends (F2 / Shift+F12); no
# headless editor rig here — nvim is not a CI dependency, so the e2e
# speaks the shapes and the unit pins hold the resolution
p7 = subprocess.Popen([BIN, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
PROCS.append(p7)

def send7(o):
    b = json.dumps(o).encode()
    p7.stdin.write(f"Content-Length: {len(b)}\r\n\r\n".encode() + b); p7.stdin.flush()

def read7():
    length = None
    while True:
        line = p7.stdout.readline()
        if not line:
            sys.exit("rename server closed stream")
        line = line.strip()
        if line.startswith(b"Content-Length:"): length = int(line.split(b":")[1])
        elif line == b"": break
    return json.loads(p7.stdout.read(length))

def req7(i, method, uri, line, char, extra=None):
    params = {"textDocument": {"uri": uri}, "position": {"line": line, "character": char}}
    if extra:
        params.update(extra)
    send7({"jsonrpc": "2.0", "id": i, "method": method, "params": params})
    m = read7()
    while m.get("id") != i:
        m = read7()
    return m

send7({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}})
caps7 = read7()["result"]["capabilities"]
expect(caps7.get("referencesProvider") is True, f"referencesProvider: {caps7}")
expect(caps7.get("documentHighlightProvider") is True, f"documentHighlightProvider: {caps7}")
expect(caps7.get("renameProvider") == {"prepareProvider": True}, f"renameProvider: {caps7}")

# the client's OWN URI spelling comes back on every Location and on the
# WorkspaceEdit key [D:lsp-uri-spelling]
uri7 = "file:///t%2Ddir/rename.weir"
doc7 = 'let name = "n"\nprint name\necho $name // name here\nlet shout x = x + name\nprint (shout "!")\n'
send7({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": uri7, "text": doc7}}})
m = read7()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read7()
expect(m["params"]["diagnostics"] == [], f"the fixture is clean: {m['params']}")

refs = req7(2, "textDocument/references", uri7, 0, 5, {"context": {"includeDeclaration": True}})["result"]
rows = sorted((r["range"]["start"]["line"], r["range"]["start"]["character"], r["range"]["end"]["character"]) for r in refs)
expect(rows == [(0, 4, 8), (1, 6, 10), (2, 6, 10), (3, 18, 22)], f"references: {rows}")
expect(all(r["uri"] == uri7 for r in refs), f"Location uri must be the client's spelling: {refs}")

refs = req7(3, "textDocument/references", uri7, 0, 5, {"context": {"includeDeclaration": False}})["result"]
rows = sorted((r["range"]["start"]["line"], r["range"]["start"]["character"]) for r in refs)
expect(rows == [(1, 6), (2, 6), (3, 18)], f"includeDeclaration=false drops the binder: {rows}")

hl = req7(4, "textDocument/documentHighlight", uri7, 1, 7)["result"]
kinds = sorted((h["range"]["start"]["line"], h["kind"]) for h in hl)
expect(kinds == [(0, 3), (1, 2), (2, 2), (3, 2)], f"highlight kinds (3 at the binder, 2 at uses): {kinds}")

# prepareRename answers the use's own range and the name as placeholder
pr = req7(5, "textDocument/prepareRename", uri7, 2, 7)["result"]
expect(pr == {"range": {"start": {"line": 2, "character": 6}, "end": {"line": 2, "character": 10}},
              "placeholder": "name"}, f"prepareRename: {pr}")

# rename: a WorkspaceEdit keyed by the document's own URI, every
# occurrence edited (the splice keeps its sigil), the comment untouched
re7 = req7(6, "textDocument/rename", uri7, 2, 7, {"newName": "label"})["result"]
edits = re7["changes"][uri7]
expect(sorted((e["range"]["start"]["line"], e["range"]["start"]["character"], e["newText"]) for e in edits)
       == [(0, 4, "label"), (1, 6, "label"), (2, 6, "label"), (3, 18, "label")], f"rename edits: {edits}")
expect(list(re7["changes"].keys()) == [uri7], f"WorkspaceEdit key is the client's spelling: {re7}")

# a refused prepare is a JSON-RPC error (RequestFailed) whose message is
# the reason; rename after it errors the same way (clients may skip prepare)
err = req7(7, "textDocument/prepareRename", uri7, 1, 1)
expect("error" in err and err["error"]["code"] == -32803, f"a builtin refuses as an error: {err}")
expect("'print' is not bound in this file" in err["error"]["message"], f"the reason: {err}")
err = req7(8, "textDocument/rename", uri7, 1, 1, {"newName": "say"})
expect("error" in err and err["error"]["code"] == -32803 and "'print' is not bound" in err["error"]["message"],
       f"rename after a refused prepare errors too: {err}")
err = req7(9, "textDocument/rename", uri7, 0, 5, {"newName": "shout"})
expect("error" in err and "'shout' is already used at line 4" in err["error"]["message"],
       f"a collision names its site: {err}")

# members [D:lsp-rename-members]: a field renames its declaration word,
# the literal key and the access; prepareRename answers the field's own
# range; references lists the same sites; a row-typed access refuses
uri8 = "file:///t%2Ddir/members.weir"
doc8 = 'type Pkg = { id: string }\nlet p = { id = "a" }\nprint p.id\n'
send7({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": uri8, "text": doc8}}})
m = read7()
while m.get("method") != "textDocument/publishDiagnostics" or m["params"]["uri"] != uri8:
    m = read7()
expect(m["params"]["diagnostics"] == [], f"the member fixture is clean: {m['params']}")
pr = req7(20, "textDocument/prepareRename", uri8, 2, 9)["result"]
expect(pr == {"range": {"start": {"line": 2, "character": 8}, "end": {"line": 2, "character": 10}},
              "placeholder": "id"}, f"prepareRename on a field access: {pr}")
re8 = req7(21, "textDocument/rename", uri8, 2, 9, {"newName": "key"})["result"]
edits = re8["changes"][uri8]
expect(sorted((e["range"]["start"]["line"], e["range"]["start"]["character"], e["newText"]) for e in edits)
       == [(0, 13, "key"), (1, 10, "key"), (2, 8, "key")], f"a field renames its three sites: {edits}")
refs = req7(22, "textDocument/references", uri8, 0, 13, {"context": {"includeDeclaration": False}})["result"]
rows = sorted((r["range"]["start"]["line"], r["range"]["start"]["character"]) for r in refs)
expect(rows == [(1, 10), (2, 8)], f"references on a field drop the declaration when asked: {rows}")
err = req7(23, "textDocument/rename", uri8, 0, 13, {"newName": "Id"})
expect("error" not in err and len(err["result"]["changes"][uri8]) == 3, f"a field takes either case: {err}")
send7({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": uri8}, "contentChanges": [{"text": doc8 + "let label r = r.id\nprint (label p)\n"}]}})
m = read7()
while m.get("method") != "textDocument/publishDiagnostics" or m["params"]["uri"] != uri8:
    m = read7()
err = req7(24, "textDocument/prepareRename", uri8, 0, 13)
expect("error" in err and err["error"]["code"] == -32803 and "`r.id` at line 4 is row-typed" in err["error"]["message"],
       f"a row-typed access refuses the field rename, naming the site: {err}")

# the 20k-line tripwire (the recheck-latency style): references is one
# cache hit plus one occurrences walk over every statement — generous
# bound on AOT, a regression to per-statement re-analysis would blow it
big = "let a = 1\n" + "".join(f"print (show (a + {i}))\n" for i in range(19999))
send7({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": uri7}, "contentChanges": [{"text": big}]}})
m = read7()
while m.get("method") != "textDocument/publishDiagnostics":
    m = read7()
_t0 = time.monotonic()
refs = req7(10, "textDocument/references", uri7, 0, 4, {"context": {"includeDeclaration": True}})["result"]
_dt = time.monotonic() - _t0
expect(len(refs) == 20000, f"every statement's use listed: {len(refs)}")
expect(_dt < 2.0, f"references on 20k lines must answer within 2s, took {_dt:.3f}s")
print(f"lsp-e2e: references on 20k lines in {_dt:.3f}s")

send7({"jsonrpc": "2.0", "id": 11, "method": "shutdown", "params": {}})
m = read7()
while m.get("id") != 11:
    m = read7()
send7({"jsonrpc": "2.0", "method": "exit", "params": {}}); p7.wait(timeout=5)

# ---- editor polish [PLAN-lsp-editor-polish] -------------------------
# folding, symbols, links, inlay hints, diagnostic tags + related — each
# gated on what the client DECLARED at initialize, so this session
# declares the lot (VS Code's shape) and sends initializationOptions
td8 = tempfile.mkdtemp()
os.makedirs(os.path.join(td8, ".weir", "sigs"))
lib8 = os.path.join(td8, "lib.weir")
LIB8_GOOD = "module Lib\n\nlet double : int -> int\n\nlet double n = n * 2\n"
LIB8_BAD = "module Lib\n\nlet double : int -> int\n\nlet double n = show n\n"
open(lib8, "w").write(LIB8_GOOD)
open(os.path.join(td8, ".weir", "sigs", "mytool.weir"), "w").write(
    'module Mytool\nlet version = "mytool 1.0"\ntype Cmd = {\n    dryRun: bool\n}\n')
ent8 = os.path.join(td8, "main.weir")
ENTRY8 = ('#sig mytool\nimport "./lib.weir" as Lib\n\ntype Cfg = { Host: string; Port: int }\n'
          'let f x y = Str.length x + y\nlet st = mytool --dry-run\n'
          'print (show (f "a" 2, st))\n')
open(ent8, "w").write(ENTRY8)
p8 = subprocess.Popen([BIN, "lsp"], stdin=subprocess.PIPE, stdout=subprocess.PIPE)
PROCS.append(p8)
def send8(o):
    b = json.dumps(o).encode()
    p8.stdin.write(f"Content-Length: {len(b)}\r\n\r\n".encode() + b); p8.stdin.flush()
def read8():
    length = None
    while True:
        line = p8.stdout.readline().strip()
        if line.startswith(b"Content-Length:"): length = int(line.split(b":")[1])
        elif line == b"": break
    return json.loads(p8.stdout.read(length))
def req8(i, method, params):
    send8({"jsonrpc": "2.0", "id": i, "method": method, "params": params})
    m = read8()
    while m.get("id") != i:
        m = read8()
    return m["result"]
def publishes8(uri):
    for _ in range(8):
        m = read8()
        if m.get("method") == "textDocument/publishDiagnostics" and nuri(m["params"]["uri"]) == nuri(uri):
            return m["params"]["diagnostics"]
    expect(False, f"no diagnostics published for {uri}")
send8({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {
    "capabilities": {"textDocument": {
        "publishDiagnostics": {"tagSupport": {"valueSet": [1, 2]}, "relatedInformation": True},
        "documentSymbol": {"hierarchicalDocumentSymbolSupport": True}}},
    "initializationOptions": {"inlayHints": {"bindingTypes": False}}}})
init8 = read8()
caps8 = init8["result"]["capabilities"]
expect(caps8.get("foldingRangeProvider") is True and caps8.get("documentSymbolProvider") is True
       and caps8.get("documentLinkProvider") == {"resolveProvider": False}
       and caps8.get("inlayHintProvider") == {"resolveProvider": False},
       f"polish capabilities: {caps8}")
# tags [D:diagnostic-tags]: the unread binder is Unnecessary (1) — in a
# clean file (any errored statement silences the unused check)
tags_uri = furi(os.path.join(td8, "tags.weir"))
send8({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": tags_uri, "text": 'let unused = 1\nprint "x"\n'}}})
ub = [d for d in publishes8(tags_uri) if d["code"] == "unused-binding"]
expect(ub and ub[0].get("tags") == [1], f"unused-binding carries tags [1]: {ub}")
ent8_uri = furi(ent8)
lib8_uri = furi(lib8)
send8({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": ent8_uri, "text": ENTRY8}}})
publishes8(ent8_uri)
def collect8(uris):
    got = {}
    for _ in range(12):
        m = read8()
        if m.get("method") == "textDocument/publishDiagnostics":
            got[nuri(m["params"]["uri"])] = m["params"]["diagnostics"]
        if all(nuri(u) in got for u in uris):
            return got
    expect(False, f"publishes missing for {uris}: {list(got)}")
# the module is OPEN too, under the client's spelling (Windows: as_uri's
# drive case, not the server's) — the links probe below asserts exactly
# that an open target answers with it [D:lsp-uri-spelling]
send8({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": lib8_uri, "text": LIB8_GOOD}}})
collect8([lib8_uri, ent8_uri])
# folding on the tokens FIXTURE, under the latency bound [D:folding-ranges]
fold_uri = furi(os.path.join(td8, "fold.weir"))
send8({"jsonrpc": "2.0", "method": "textDocument/didOpen",
       "params": {"textDocument": {"uri": fold_uri, "text": FIXTURE}}})
publishes8(fold_uri)
t0 = time.monotonic()
folds = req8(2, "textDocument/foldingRange", {"textDocument": {"uri": fold_uri}})
elapsed = (time.monotonic() - t0) * 1000
triples = {(f["startLine"], f["endLine"], f.get("kind")) for f in folds}
expect((1, 3, None) in triples and (4, 5, None) in triples, f"the let body and the if body fold: {sorted(triples)}")
expect(elapsed < 500, f"folding latency {elapsed:.0f}ms exceeds the bound")
# symbols: names + kinds, hierarchical (the record's fields are children)
syms = req8(3, "textDocument/documentSymbol", {"textDocument": {"uri": ent8_uri}})
expect([(sy["name"], sy["kind"]) for sy in syms] ==
       [("mytool", 11), ("Lib", 2), ("Cfg", 23), ("f", 12), ("st", 13)],
       f"outline names and kinds: {[(sy['name'], sy['kind']) for sy in syms]}")
cfg = [sy for sy in syms if sy["name"] == "Cfg"][0]
expect([c["name"] for c in cfg.get("children", [])] == ["Host", "Port"], f"hierarchical children: {cfg}")
expect(cfg["selectionRange"]["start"] == {"line": 3, "character": 5}, f"selection on the type name: {cfg}")
# links: the import path to lib.weir, the #sig tool to its sig file
links = req8(4, "textDocument/documentLink", {"textDocument": {"uri": ent8_uri}})
targets = [l["target"] for l in links]
expect(any(t.endswith("/lib.weir") for t in targets) and any(t.endswith("/mytool.weir") for t in targets),
       f"links resolve to the module and the sig file: {links}")
expect(any(l["target"] == lib8_uri for l in links), f"an open target rides the client's spelling: {links}")
# inlay hints: initializationOptions turned binder hints OFF — only the
# parameter hints (Kind 2) remain; a didChangeConfiguration turns them on
rng = {"start": {"line": 0, "character": 0}, "end": {"line": 8, "character": 0}}
hs = req8(5, "textDocument/inlayHint", {"textDocument": {"uri": ent8_uri}, "range": rng})
expect(hs and all(h["kind"] == 2 for h in hs) and [h["label"] for h in hs] == [": string", ": int"],
       f"param hints only, with bindingTypes off: {hs}")
expect(hs[0]["position"] == {"line": 4, "character": 7}, f"0-based position after the param: {hs[0]}")
send8({"jsonrpc": "2.0", "method": "workspace/didChangeConfiguration",
       "params": {"settings": {"weir": {"inlayHints": {"bindingTypes": True}}}}})
hs = req8(6, "textDocument/inlayHint", {"textDocument": {"uri": ent8_uri}, "range": rng})
labels = [(h["position"]["line"], h["label"], h["kind"]) for h in hs]
expect((4, ": int", 1) in labels and any(l == 5 and k == 1 for l, _, k in labels),
       f"return + binder hints after the configuration change: {labels}")
# the range filter: lines 4..4 only
hs = req8(7, "textDocument/inlayHint", {"textDocument": {"uri": ent8_uri},
                                         "range": {"start": {"line": 4, "character": 0}, "end": {"line": 4, "character": 0}}})
expect(hs and {h["position"]["line"] for h in hs} == {4}, f"hints honour the range: {hs}")
# related [R13]: the module OPEN with a sig mismatch — its direct analysis
# relates the error to the signature line; the entry's imported-here
# note (still published) relates to the module's error site
open(lib8, "w").write(LIB8_BAD)
send8({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": lib8_uri, "version": 2}, "contentChanges": [{"text": LIB8_BAD}]}})
got = collect8([lib8_uri, ent8_uri])
mm = [d for d in got[nuri(lib8_uri)] if "does not match its signature" in d["message"]]
expect(mm and any(r["message"].startswith("the signature declares") and r["location"]["range"]["start"]["line"] == 2
                  for r in mm[0].get("relatedInformation", [])),
       f"a sig mismatch relates to its signature line: {mm}")
note = [d for d in got[nuri(ent8_uri)] if d["code"] == "imported-here"]
expect(note and note[0].get("relatedInformation")
       and nuri(note[0]["relatedInformation"][0]["location"]["uri"]) == nuri(lib8_uri),
       f"the imported-here note relates to the module site: {note}")
# a module's parse error arrives from its own analysis AND (relabelled
# `check`) through the open importer: published once, under its own
# code [D:module-error-once]
LIB8_PARSE = 'module Mytool\nlet version = "mytool 1.0"\ntype Cmd = { dryRun: bool; }\n'
open(lib8, "w").write(LIB8_PARSE)
send8({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": lib8_uri, "version": 3}, "contentChanges": [{"text": LIB8_PARSE}]}})
got = collect8([lib8_uri, ent8_uri])
at3 = [(d["code"], d["message"]) for d in got[nuri(lib8_uri)] if d["range"]["start"]["line"] == 2]
expect(len(at3) == 1 and at3[0][0] == "parse", f"the module's parse error is published once, as parse: {at3}")
open(lib8, "w").write(LIB8_BAD)
send8({"jsonrpc": "2.0", "method": "textDocument/didChange",
       "params": {"textDocument": {"uri": lib8_uri, "version": 4}, "contentChanges": [{"text": LIB8_BAD}]}})
collect8([lib8_uri, ent8_uri])
# the module CLOSED (the bad file stays on disk): its error now comes
# through the import channel, published on its own uri, related to the
# entry's import line
send8({"jsonrpc": "2.0", "method": "textDocument/didClose", "params": {"textDocument": {"uri": lib8_uri}}})
got = collect8([lib8_uri, ent8_uri])
mm = [d for d in got[nuri(lib8_uri)] if "does not match its signature" in d["message"]]
expect(mm and any(nuri(r["location"]["uri"]) == nuri(ent8_uri) and r["message"] == "imported here"
                  for r in mm[0].get("relatedInformation", [])),
       f"the module error relates to the import line: {mm}")
send8({"jsonrpc": "2.0", "id": 9, "method": "shutdown", "params": {}})
m = read8()
while m.get("id") != 9:
    m = read8()
send8({"jsonrpc": "2.0", "method": "exit", "params": {}}); p8.wait(timeout=5)

print("lsp-e2e: all probes green")
