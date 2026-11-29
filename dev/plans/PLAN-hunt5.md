# PLAN — the fifth bug hunt (H5-*)

Status: ROUND 1 REPORTED (2026-11-29); rulings taken; ROUND 1 FIXED (2026-11-29) on fix/hunt5 — PLAN-hunt5-fixes.md, harness tools/hunt5-repro.weir 19/19. Round 1 found highs, so a round 2 (same areas, plus regressions from these fixes) is owed. Black-box against the AOT binary
built from main @ bf88699e (`0.0.0-dev+bf88699e`, the v0.0.104 tree).
3 high, 21 medium, 39 low; one agent finding withdrawn as a harness
error (D2 below). No fixes here: fixes come after rulings, in
PLAN-hunt5-fixes.md, the hunt-4 pattern. Lows are in BACKLOG ('From
hunt 5').

Scope: the surface landed since hunt 4's baseline (v0.0.91): `| into`
and `| bytes`, `File.readBytesAt`/`readFrom`, the `$NAME` env sigil and
env-prefix scope, `{| r with |}`, operator sections, `Seq.sum`/`average`
generalisation, `Result.bind`, loop state `from`, the 181d44ff
teachings, `from csv`/`to csv`, `ServerBind`, `Reply.events`, the
stream cut and the v0.0.104 slot/thread claim, `Http.header` on
requests, `Debug.peek`/`Debug.break`/`--trace`/`weir dap`, `weir add
sig` aliases, the REPL's new gestures. The method is PLAN-hunt3.md's
(severity, two reproductions, docs as the yardstick).

Repro files: `/work/tmp/h5-<area>/` (cmd, chk, csv, serve, dbg), each
named by its id or as cited below; python helpers beside them where
bytes on a socket or a pty were needed (`raw.py`, `echo_srv.py`,
`subs.py`, `pty-run.py`, `dap-t*.py`).

## High

- **H5-B1** `Seq.sum`/`Seq.average` over float, Duration or Size under
  `|> try` / `|> try result` dies with `error: unreachable: the checker
  rejects summing 1s` — an internal error `try` does not catch; `weir
  check` passes the file. Ints are fine; the same sum outside `try` or
  wrapped in a function then tried works. Overflow under try shows the
  same text instead of `Error "sum: overflow"`. Regression of the
  v0.0.104 generalisation. `h5-chk/sum31.weir`, `sum45`, `sum48`,
  `sum61`.
- **H5-D1** a `within serve` handler cut by a signal (INT or TERM
  during the block; the second INT under `until stopped`) answers its
  client `HTTP/1.1 200 OK` + `Content-Length: 0` — a synthetic success
  for work that never happened. Docs: a cut handler's response "is
  discarded", the connection "closes unanswered" ([D:serve-cut]); the
  drain path does reset the connection. Queued clients get the reset
  correctly; only the in-flight handler's client gets the 200.
  `h5-serve/sig1.weir` + `raw.py`, `cut2.weir`. 4/4 runs.
- **H5-E7** `Debug.break ()` in a child weir run with `| complete` from
  a terminal parent hangs silently: the child inherits the tty stdin
  and opens a prompt whose banner lands in the parent's captured
  stderr, so nothing is on screen. The tty check reads stdin only; the
  docs promise a forgotten break "cannot hang". With `</dev/null` the
  skip note appears (control holds). `h5-dbg/brk-child.weir` +
  `pty-run.py`. (A debugging aid, so arguably medium; filed high by
  the hang rule.)

## Medium

Commands and bytes (A):

- **H5-A1** `weir check --can` does not report the file a `| into
  path`/`| into append path` writes, even for a literal path; only the
  `runs:` line appears. `h5-cmd/into-can.weir`.
- **H5-A2** `--can` reports `File.readBytesAt 0B 1B "/etc/hostname"` and
  `File.readFrom 0B "<literal>"` as `(path not statically known)` —
  the extractor still reads the first argument after the v0.0.101
  path-last move. `h5-cmd/can-rba-literal.weir`.
- **H5-A3** `File.readFrom 0B "/proc/self/status"` returns zero lines
  and `next=0 B` silently (st_size is 0); `File.read` gives 61 lines
  and `File.readBytesAt` honours the offset (the v0.0.102 fix was not
  applied to `readFrom`). `h5-cmd/rf-proc.weir`.
- **H5-A4** the `| into` misuse hint shows an invalid program: `xs |
  into "f"`, `ls | into "f"`, `pwd | into "f"`, and a spliced path
  inside ANY block (`printf "x" | into $p`) all get "'into' is a
  reifier … as in `let r = <command> | into`" — `into` is unit and
  needs a path; at top level the splice gets the right "path as one
  expression" message. `h5-cmd/into-value.weir`, `into-block-splice2`.

Checker and types (B):

- **H5-B2** a compound value in a loop head (`from count = 1 + 1`,
  `delay=1ms * 2`) is refused with "'repeat' needs a body — the
  indented lines below it" although the body is there; the fix is
  parentheses, which the message never names. Pre-existing for
  `delay=`; `from` doubles the places it lands. `h5-chk/fr18.weir`,
  `fr25`, `fr26`, `fr28`.

CSV (C):

- **H5-C1** `to csv` on an empty seq yields nothing, not the header, so
  `rows |> Seq.where … |> to csv |> File.write p` writes a 0-byte file
  that `from csv T` then refuses ("empty input"). The type is static.
  `h5-csv/f04-emptyseq.weir`.
- **H5-C2** whitespace-only lines are dropped as "blank": a one-column
  file loses rows (`"s"; "   "; "x"; "\t"; " "` → 1 row) with no error;
  RFC 4180 and Python keep them. `h5-csv/f03-wsrows.weir`.
- **H5-C3** an empty header cell (`,a,b` — what pandas writes for its
  index column) refuses the whole file although no field reads that
  column; docs: "A column no field names is ignored".
  `h5-csv/f01-emptyheader.weir`.
- **H5-C4** a duplicated header that no field reads (`a,x,x`) refuses
  the whole file; same claim. `h5-csv/f02-dupignored.weir`.
- **H5-C5** `from csv Row<string>` is refused "'from csv' needs a
  monomorphic record; 'Row' is generic" while `from json Row<string>`
  reads; the message asks for what was given. `h5-csv/f05-generic.weir`.
- **H5-C6** validated types (and `Secret`) are refused as csv cells at
  check while adapters.md and SKILL say a validated type "crosses every
  boundary"; a doc gap or a code gap — ruling owed.
  `h5-csv/f08-validated.weir`, `t09-secret.weir`.
- **H5-C7** a 1 MiB bad cell is echoed whole in the error (`expected
  int, got 'xxx…'`, 1,048,658 bytes of stderr); json/yaml cap theirs.
  `h5-csv/p03b-bigcell.weir`.

Serve and HTTP (D):

- **H5-D3** an open stream holds a thread while its producer waits:
  100 `Duration.sleep` streams take the process from 10 to 124 threads,
  50 command-waiting streams to 175. CHANGELOG v0.0.104: "a producer
  waiting in Duration.sleep or on a command holds no thread". The slot
  claim holds (a plain GET is served under maxConcurrent=2 with 205
  streams open). `h5-serve/subs2.weir` + `subs.py`/`subs_cmd.py`.
- **H5-D4** `rq.path` arrives percent-ENCODED (`/caf%C3%A9`, `/a%20b`)
  so `| Get, "/café"` arms never match a browser's request, yet
  dot-segments including `%2e%2e` ARE decoded and normalised
  (`/%2e%2e/%2e%2e/etc` → `/etc`). Undocumented either way.
  `h5-serve/path2.weir`.

Debugging and CLI (E):

- **H5-E1** `--trace`/`WEIR_TRACE=1` never shows the `| exec` command —
  the one that replaces the process. `h5-dbg/tr-exec.weir`.
- **H5-E2** in an indented block, `let _y = echo in-scope | line` is a
  parse error "Expecting: 'in', '|' or '|>'" (the `in` keyword followed
  by `-` or `.`: `in-place.txt`, `in.txt`); the same line parses at top
  level; `fmt --check` exits 3. `h5-dbg/in2.weir`, `inb11`–`inb16`.
- **H5-E3** DAP: breakpoints on a comment line, a blank line, line 0 and
  a line past EOF are all `verified: true` and never hit (no `line`
  move, no `message`). `h5-dbg/dap-s2.weir` + `dap-t5.py`.
- **H5-E4** DAP: a breakpoint on a function's last line is never hit
  when that line is a bare name (`    t`); `    t + 0` at the same place
  hits. `h5-dbg/dap-s6.weir`, `dapmod/m.weir`.
- **H5-E5** DAP: `setBreakpoints` sent after `configurationDone` (the
  script running) is `verified: true` but never stops; `pause` is
  unsupported, so a running script cannot be stopped from the editor.
  `h5-dbg/dap-sleep.weir` + `dap-t6.py`.
- **H5-E6** `Debug.break ()` in parallel `pmap` arms opens concurrent
  prompts on one tty: typed lines are distributed between arms by
  race, one empty line resumed both, nothing names the arm reading.
  `h5-dbg/brk-pmap3.weir` + `pty-run.py`.

Found on the way, outside the briefs:

- **H5-X1** a bare `cd /work/tmp` statement in a SCRIPT writes
  `/work/tmp` to stdout, the data channel (`weir script | next` gets
  the path). SKILL says `cd dir` "returns the absolute directory it
  moved to" and that a discarded value is a check error; neither says a
  bare `cd` prints. Ruling owed: a REPL-echo convenience, or a leak.
  `/work/tmp/h5-cd.weir`.

## Withdrawn

- D2 "`exit n` in a handler under the no-block `until stopped` form
  exits 0" — the agent's harness read a bare `wait`'s status (always 0).
  Re-run with the pid: `handler2.weir` exits 3 and `handler4.weir` 7,
  twice each. Not a finding.

## Questions for rulings

- B: `print $"{Ok 2}"` and `Ok 2 |> Result.map f` in a hole refuse
  ("a rendering requirement on a type nothing determines") because the
  other side of the Result is open; nothing documents it, and the
  `#help Result.bind` example works only because `try result` pins
  `string`.
- B: `{| r with exitCode = 0 |}` on a `Completed` receipt is accepted
  (anonymous result) and yields `ok = false; exitCode = 0`; the
  plain-brace form is refused as read-only ([D:receipts-read-only]).
- B: after a stop request a `repeat … from … until` that never passed
  binds the state in hand; the docs say nothing about the stopped case.
- C: the whitespace-row skip (C2) and the header rules (C3/C4): design
  or defect? The docs' "a column no field names is ignored" reads as a
  promise.
- D: an HTTP/1.0 request with no `Host` passes the loopback allowlist;
  `Transfer-Encoding: chunked` + `Content-Length` together is accepted
  (chunked wins) — a smuggling surface behind the recommended reverse
  proxy; invalid UTF-8 under `charset=utf-8` decodes to U+FFFD silently.
- D: the 500 body for a failed handler is literally `internal error`,
  the words weir reserves for its own crash class.
- D: scope close with nothing in flight still takes ~1.2 s — is the 2 s
  drain timer always armed?
- E: `WEIR_TRACE=0|yes|garbage` silently ignored while `WEIR_LOG` errors
  on invalid values; `weir fmt -` (stdin) and `weir -- script` are not
  accepted; `weir check` reads sigs through a symlinked `.weir` that
  `verify`/`add sig` refuse; `#find csv`/`#find toml` find nothing
  (adapter forms are not indexed); DAP `launch` of a missing program
  answers `success: true`; DAP `terminate` ends the script with 137 and
  closes the stream before the client's `disconnect`; `^D` at the break
  prompt continues rather than quitting.
- A: should `--trace` show the env prefix and the `| into` target?
  `cat f | into f` empties the file (bash parity) — worth a check
  warning when both ends name one literal?

## Probed and held (coverage, by brief)

- **A** `| into`: NUL/no-LF/CRLF/invalid UTF-8/BOM byte-exact; append;
  200 MiB in 0.5 s; FIFO; every path atom incl. a field; nested
  `within cd`; `^$tool`; value head (300k lines); env prefix per stage,
  `$e()`, `within env`; `pfor`/`pmap` arms, 8 concurrent appenders land
  every line; nonzero exit raises with the partial file kept; directory,
  missing dir, unwritable, symlink (through) located; refused in `plan`,
  `readonly`, `pure`; `-e`; `fmt`; no-path/two-path/trailing-word
  refused; downstream early close no failure. `| bytes`: BOM kept,
  trailing blanks kept, 1 GiB ok, 2.3 GiB cap error located, 64-arm
  pmap, `print`/`to json`/argv refusals with hints. `readBytesAt`:
  short/empty past end, length 0, negative, directory, `/proc` offset
  honoured, 8 GiB clamp; `pure` refuses, `readonly` admits. `readFrom`:
  `end` == `next`, partial line held, `\r\n` and lone `\r`, BOM at 0,
  mid-line/past-end/negative/directory/FIFO located, growing file via
  `repeat … from`. Env sigil: all four positions, unset located,
  empty var one word, spaced value one word, `$Seq`/`$Self`/`$Env` are
  lookups, `$$<<<`/yaml keep bindings, `pure` refuses, `--can` names
  it. Prefix: own words, `A=1 B=$A` outer, per stage, prefix beats
  `$e`/`within env`, `NAME=`, dup last wins, `=`/NUL keys refused,
  `PATH=` resolves `^$TOOL`. `--trace`: stderr only, quoting, Secret
  masked, chains, arms, `$e`, splat, tilde. Regressions: `line`,
  `text`, `complete.elapsed`, `exitCode` teachings, `orFail`, `exec`
  refusals, `and`/`or` mix, empty splat, tilde, `Path.which`, Secret
  masked in failures.
- **B** `{| r with |}` every documented shape and refusal; operator
  sections incl. the two-directions and short-circuit refusals;
  `Seq.sum`/`average` outside try for all four types, typed zero on
  empty, empty average raises (and IS caught by try), overflow raises,
  six retired names teach; `Result.*`; loop `from` on all three loops,
  wrong/unit body typed, record/seq/bool state, shadowing, reserved
  names, `plan`/`pure` refusals, stop request; 181d44ff: self-reference
  wrappers, unit scaling both orders, scalar-name declarations,
  repeated binders in every position, every reifier teaching's fix
  works; unused-binding law on new binders; `check --json` schema;
  `fmt --check` 0/1/3; perf: 1e6 sums 33–119 ms, 10k-arm match 0.2 s.
- **C** quoting corners, CRLF, no trailing LF, trailing comma, BOM
  (plain, quoted, Wire, double refused), empty/header-only, blank lines,
  cell-count errors with physical line numbers, Unicode headers,
  100k columns 0.08 s, one-string input (0.0.102 fix holds), heredoc,
  `|` vs `|>` teaching; header normalisation and exact-wins, two loose
  refused; every cell type and codec, bare Instant/Duration/Size check
  error, record/seq/Map/Yaml/Bytes/union fields refused at check,
  `[<Ord>]` sorts, anonymous rows alphabetical; writer quoting exactly
  when needed, float round-trips, one-field `""` vs None (0.0.102
  holds), lazy on `initInfinite`; `pure`/`readonly`/`plan`/`pmap`/all
  adapters/`Reply.json`; 200k rows read 0.78 s, write byte-identical to
  the Python fixture; piped-REPL `#infer`.
- **D** loopback Host matrix (11 spellings), `Server.any` dual-stack,
  v4-only/v6-only binds; `ServerBind.create` refusals (8) and bind
  errors named; port/maxConcurrent/maxQueued/bodyTimeout refusals;
  `ServerBind` through `Env.load`/`Args.load`/`from json`; `show`/`==`;
  `plan`/`pure`/`readonly` refusals; port reuse, nested rebind, kernel
  pick, escaped handle, three servers in a pmap; `until stopped` drain
  (1.5 s completes, 10 s cut at 2 s), TERM, second INT 130, announce
  text; events: `id:`/`data:` framing, multi-line, empty, bad id →
  truncated + streamErrors, `Content-Type`, chunked end, `Last-Event-ID`
  via `Http.header`/`headerAll`, 204/304/HEAD; cut on leave kills the
  child in ~2 s, frees the slot, 205 streams never block a GET, close
  resets all; 503 + `Retry-After`, 408 at `bodyTimeout`, 413 in 1 ms
  without the body, 415 names the charsets, 400/431/505 matrix, HTTP/1.0
  keep-alive, pipelining, `Expect: 100-continue`; handler raise/99/1000/
  bad header → 500 + streamErrors text, hop-by-hop dropped, `exit n`
  with a block (3), handler `cd`/`tmp`/`env` worker-local; every
  `Reply.*`; client: default UA, explicit UA/Content-Type win once,
  body defaults byte-exact, `Form` encoding, QUERY/PURGE verbs,
  `withQuery` before `#`, URL creds → Basic and masked, `Basic` with
  `:` in the user, `secretHeaders` masked, same-origin keeps/cross-origin
  drops auth+Cookie+secretHeaders, 307 keeps POST, 303 → GET, chunked/
  latin-1/binary/bare-LF responses, `Http.expect` capped snippet,
  50-hop loop named, every refused header, `timeout = 500ms` enforced,
  `plan` captures `Other "PURGE"`; proxy: dead/407/403/502/close named
  with host:port, lowercase wins, `NO_PROXY` matrix, malformed proxy
  raises, HTTPS_PROXY not applied to http.
- **E** CLI help == tooling.md, exit 2 matrix, `-e` refusals and echoes,
  script-file edge cases (missing/dir/perm/invalid UTF-8/CRLF/BOM/
  shebang+#sig), args pass-through; `check --json` codes and `fix`
  edits; `--can`/`--strict` incl. imports; `fmt` exit codes; `Debug.peek`
  stderr/location/cache-once/Bytes/Secret/cap/unit/point-free/pmap/
  plan, refused by `pure`/`readonly`; `Debug.break` non-tty note and
  exit code kept, value form inert, pty prompt names/let/command/#vars/
  continue/#quit/^C/cleanups, in `always`/serve handler; `--trace`
  proc/always-on-INT/pfirst loser/no Http; DAP full round trip, lazy
  `let` shown unrun, Secret masked, big payload cut, `evaluate`
  read-only, arm/module bps, args+cwd, check-error and missing-program
  reporting, proc child reaped on disconnect, stdout frames only, bad
  JSON survives; project: clap/cobra sigs check clean, warnings vs
  `exhaustive`, `verify` states, `restore`, path-named sigs,
  `--probe-paths`, lock NUL/escape/bad JSON/schemaVersion refused,
  `.weir` symlink refused, `add module semver` lock/verify/restore/
  import/`--can`, refused sources named; REPL piped: directives,
  `#infer` csv, `#save` checks clean, lazy let unrun, tuple table,
  alias desugar, init `#alias`/`#session`, failing init located; REPL
  pty: custom prompt + continuation, wide record one field per line,
  ^C after long echo keeps value, Alt+Enter, match arm by arm,
  bracketed paste, `repeat` ^C stop request.
