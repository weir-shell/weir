# Agent dogfooding telemetry (append-only)

Protocol: skills/weir/SKILL.md + CLAUDE.md scripting policy. Graded
weekly: self-correction rate (stranded = failures), fallback ranking
(replaces the hatch-grep as roadmap input), prior-bleed catalog (feeds
skill lines and targeted hints).

## fallbacks
- 2026-12-05 | ci/fresh-grammar.py -> python3 | the TextMate-to-Sublime grammar translator walks an untyped, recursive JSON tree whose rules have a dozen optional shapes; it sits beside ci/grammar-manifest.py and runs in the same python e2e gate.
- 2026-11-13 | tests/async/run.sh -> bash | the async-flow fixtures' normalizer is called from ci/e2e.sh, which is bash, per fixture; it must not depend on the weir binary whose transcript it is normalizing.
- 2026-10-28 | /output/tmp/gcm/bench.py -> python3 | GC-config benchmark: needs each child's peak RSS (os.wait4 rusage); weir exposes no rusage and the container has no /usr/bin/time.
- 2026-10-19 | ci/storm/repl.py -> python3 | storm.py's sibling for the tty REPL: a pty master typing entries and ^C at timed offsets, closing the master for a hangup, termios reads after exit, and storm.py's judge and /proc scans reused.
- 2026-10-18 | ci/storm/storm.py, fuzz.py -> python3 | a pty session leader typing ^C, signals at sub-ms offsets to a pid, /proc session scans and a thread pool of timed runs; the job's glue stays in the workflow's run lines.
- 2026-10-18 | signature gate samples (tests/sigs/replay.sh) ->
  POSIX sh | each sample tool is an executable the generator spawns by
  PATH: a replayer per probe must start in milliseconds and must not need
  weir on PATH inside the run it is scoring; the scorer itself is weir.
- 2026-10-16 | ci/e2e-timing.py -> python3 | the e2e cost report must not depend on the weir binary it is timing (a broken build would lose its own timings).
- 2026-10-16 | binary-size study (PLAN-binary-size.md, scratch scripts
  outside the repo) -> F# script + python3 | the ILC mstat is a
  metadata/IL blob needing System.Reflection.Metadata, and the startup
  medians need sub-millisecond timing (weir's Duration is integer ms).
- 2026-10-16 | hunt3 repro gate (tools/hunt3-repro.weir) -> python3 helpers,
  `sh -c` once | a pseudo-terminal (H3-E1 escapes at a tty, H3-C6 REPL ^C),
  raw request bytes and a socket client weir's own client cannot be (the
  serve probes, an IPv6 `[::1]` client), servers that record what weir sent
  or answer from `[::1]`/as a proxy (H3-B1, H3-A1), a static schema host
  (H3-B5..B8), and a directory watcher fast enough to catch
  File.writeAtomic's temp file (H3-E10); H3-C3 needs `ulimit -c 0`
  (`sh -c`) so the crash leaves no core.
- 2026-10-16 | hunt3 cross-platform kit (tools/hunt3-xplat.weir) -> a
  pwsh helper (Add-Type C#) on Windows only | Ctrl+C/Ctrl+Break and typed
  REPL keys need GenerateConsoleCtrlEvent/WriteConsoleInput against the
  child's own console, and the locked-file probe needs a FileShare.None
  holder; weir has no console-event, console-input or share-mode surface.
  The serve wire probes (X54, X57-X59) use a python3 raw-socket client on
  every OS: pipelined requests, repeated request headers, a foreign
  Host/absolute-form/HTTP/9.9 request line and an IPv6-loopback bind check
  are bytes weir's Http client cannot send.
- 2026-10-14 | hunt2 repro gate (tools/hunt2-repro.weir) -> python3 via
  value-headed pipes, `sh -c` once | the REPL line editor needs a
  pseudo-terminal (H24/H25/H27/H34), the LSP items need raw JSON-RPC
  framing incl. a lowercase header and a non-JSON body (H28/H29), and the
  HTTP items need bytes on a socket weir's own client/server cannot
  produce or observe (duplicate response headers, an unknown charset, a
  header echo, pipelined requests: H14-H18/H55); H2's 1 MB stack needs
  `ulimit -s` (`sh -c`).
- 2026-10-13 | sweep repro gate (tools/sweep-repro.weir) -> `sh -c` for
  two probes | B4 needs the exit code of weir's left side behind
  `| head -1` (a weir chain counts an early-closing downstream as
  success [D:pipe-early-exit], so the code is unobservable), and B13
  needs a regular-file stdin (`<`), which weir has no spelling for.
- 2026-09-20 | multi-area review referees (tools/multi-repro.weir writes
  them and drives them through `sh -c`) -> python | three of the
  review's properties are about BYTES ON A SOCKET, which weir cannot
  observe: a hand-built request line (an unrepresentable verb, duplicate
  headers), a raw response read (is a chunked body properly TERMINATED
  after a mid-stream raise), and a logging HTTP server that records what
  weir's own client actually sent. `Http.serve`/`Http.send` can only
  show weir's view of the wire, which is the thing under test. The pty
  face (F13) used the repo's existing tests/pty/pty-run.py.
- 2026-09-13 | commit-staging file-state slicing (one-off, not kept) ->
  python | splitting one 870KB Tests.fs working state into per-commit
  intermediate states by byte index is heavy text processing; nothing
  landed in the repo.
- 2026-09-13 | search postbuild guard (site/scripts/check-search.mjs) ->
  node | runs inside the site's npm postbuild in the deploy job, which
  has no weir binary at build time (same forcing gap as the 2026-08-20
  entry); node is already the toolchain running the build.
- 2026-08-20 | site deploy verification (site.yml) -> inline workflow
  bash | the deploy job has no weir binary (building the AOT compiler to
  run three curl/grep checks would add minutes and a failure mode to the
  most load-bearing deploy); the STANDING staleness check is weir
  (ci/site-staleness.weir) in ci.yml, where the binary already exists.
- 2026-07-29 | dedupe detector (maintenance sweep M2) -> awk | the
  token-window hash needs a 6-line sliding window with cross-file
  grouping; weir has no `Seq.windowed` (index-into-seq is the gap), so
  the normalized-line-window hash ran as awk over the 6 large src files.

## stranded

## owed (cross-repo)
- 2026-12-11 | typed Regex groups -> weir-shell/tree-sitter-weir |
  [D:regex-typed-groups]: a `Regex` binder name may carry a type,
  `(n: int, wait: Duration)`. The external tree-sitter grammar's
  pattern rule owes the `name: type` leaf.
- 2026-12-11 | `pub` before `type` -> weir-shell/tree-sitter-weir |
  [D:pub-types]: the in-repo grammars paint `pub` as a keyword when it
  stands directly before `type` (rule `pub-type`). The external
  tree-sitter grammar owes the same highlight.
- 2026-12-10 | glued single quote -> weir-shell/tree-sitter-weir |
  [D:glued-single-quote] lets a `'…'` literal end a plain argv word
  (`--format='a b'`). The in-repo grammars open a quote after `=`; the
  external tree-sitter grammar still starts a raw string only at a word
  start, so the joined form needs a rule there.
- 2026-11-13 | two F# compiler bugs -> dotnet/fsharp | runtime async
  [D:runtime-async]: FS1118 + fsc hang on a small recursive runtime-async
  function in Release; FS0971 on an inlined lambda holding an `Await`
  applied to its own result. Minimal repros and observed output in
  dev/repros/fsharp-runtime-async. Both are worked around in Eval.fs;
  filing is the maintainer's (no remote access here).
- 2026-09-15 | `readonly` keyword -> weir-shell/tree-sitter-weir |
  Stage 2 [D:pure-stage2] added the read-only block keyword (grammar-
  manifest + lexical.md updated in-repo). It was originally named
  `deterministic`; the pre-release rename (see the rename note below)
  freed that word and made the keyword `readonly`. The external
  tree-sitter-weir grammar owes `readonly`, so `grammar-currency` goes
  RED until the maintainer's cross-repo push adds it — the KNOWN,
  ACCEPTED state, the same posture `xml` and `pure` took. No ssh here;
  do not chase it.
- 2026-09-15 | `plan` keyword -> weir-shell/tree-sitter-weir |
  [D:plan-apply] added the `plan` keyword (grammar-manifest + gen-lexical
  + lexical.md + in-repo tmLanguage/micro updated). The external tree-
  sitter-weir grammar now owes BOTH `readonly` AND `plan`, so
  `grammar-currency` stays RED (`[readonly, plan]`) until the
  maintainer's cross-repo push — the SAME accepted posture. Do not chase
  it; do not push the external grammar repo.

## renames (pre-release)
- 2026-09-15 | keyword `deterministic` -> `readonly` | The Stage 2
  block keyword was renamed BEFORE any release. WHY it was a misnomer:
  the block permits ambient READS — the clock (`Instant.now`), stdin
  (`Self.stdin`), file/env reads, query HTTP — so it never guaranteed
  determinism. What it actually enforces is "no external mutation" =
  read-only, which `readonly` names honestly. Pre-release, so no
  migration/teaching: the old word `deterministic` is a free identifier
  again (`let deterministic = 1` checks). Internal identifiers moved for
  hygiene: `WithinDeterministic`->`WithinReadonly`, `deterministicExpr`->
  `readonlyExpr`, fuzz `SDeterministic`->`SReadonly`.

## friction
- 2026-10-26 | PLAN-semver | a `function | Regex @"…" n -> n | x -> x`
  lambda inside a `let pure` body is refused as "this 'pure' block
  forbids effects, but this runs a command" (caret on `function`); the
  same lambda spelled `fun x -> match x with …` passes. The purity walk
  reads the implicit-match form as a command head. Workaround used in
  the module: the `fun`/`match` spelling. Repro: `weir -e 'let pure f k
  = k |> Seq.map (function | Regex @"^#(a)$" n -> n | x -> x) |>
  Str.join "."'` + `print (f ["#a"; "b"])`.
- 2026-10-03 | init.weir load errors attribute to the wrong physical
  line: a `+`-led continuation parse error inside a prompt function
  (the `+` lines were block siblings by the layout law) reported at
  4:31 — the first let-command line — not at the offending line ~36.
  The flattened-declaration attribution limit is known and parked
  (NOTES: "parse errors attribute to the head line"), but in the init
  loader the miss sent a session's worth of bisecting at the wrong
  statement. The Http UA entry below CLOSED by [D:http-ua].
- 2026-08-20 | Http sends NO default User-Agent, and github.com's API
  403s such requests — a status that reads as an auth failure, not a
  missing header. Every mainstream client sends a default UA (curl,
  requests, Go). Worth considering a `weir/<version>` default (override
  via headers) — until then every GitHub-API script needs the explicit
  pair, and nothing teaches that.
- 2026-07-24 | fuzz.sh -> fuzz.weir | stream-AND-reify has no
  spelling: `| orFail msg` swallows the chain's output (probed —
  the predicate-silence family), `| complete` captures it, so a
  long-running child whose LIVE output matters can only run bare
  (raise carries a generic located error; the reproduce-hint moved
  BEFORE the run). Also: no `$0` — the repo root rides
  `git rev-parse --show-toplevel` instead of dirname-$0.
  CLOSED same day [D:exit-reifiers]: orFail streams now, and
  `| exitCode` streams-and-binds; fuzz.weir carries the reproduce
  message in the orFail. The `$0` half CLOSED by [D:script-path]:
  `scriptPath` answers it; fuzz.weir keeps git-toplevel
  DELIBERATELY (it wants the repo root, not the script dir).

- 2026-07-23 | git-subrepo example | two reflex-errors while writing:
  `then`/`else` on their own lines at the `if`'s indent are SIBLINGS
  (offside law — correct, surprising mid-write); command lines inside
  function bodies need `run`/`cmd` — RETIRED same week for the
  param-ful-let half (PLAN-paramful-rhs); block lets inside bodies
  remain the receipt collector for the parked half. New: mid-word
  splices (`--file=$f`) pass literally — whole-argv law; caught by
  the flagship smoke during the rewrite.

- 2026-07-22 | git-subrepo translation exercise | no `Seq.fold` (now
  LANDED on this receipt), no multi-param lambdas (now LANDED), and
  ctor-pattern-scrutinee's first live receipt (a standalone result
  dispatcher; match moved to call sites — row tagged).

- 2026-07-21 | loc report | no `elif`: wrote it reflexively in a
  cascade; `else if`/match-with-guards cover it, but the parse error
  points at `then` rather than naming `elif`. Also no `Seq.last` —
  spelled `Seq.skip (n - 1) |> Seq.head` for the extension split.

- 2026-07-18 | skill-file authoring | let-RHS command mode: wrote
  `let files = git ls-files` reflexively; the doc-test rejected it on
  first run. The parked let-RHS extension now has agent evidence.
- 2026-07-18 | test-count report | no Seq.pairwise (or indexing): could
  not compute deltas between adjacent commits in-pipeline; printed
  absolute counts instead.
- 2026-07-18 | test-count report | blank line inside a lambda block
  ended the statement; the "this let needs a body" error is accurate
  but does not name the blank line as the cause. Self-corrected in one
  iteration; a "(a blank line ends the statement)" suffix would have
  made it zero.
- 2026-07-18 | test-count deltas rewrite | record literals need a
  declared nominal type; wrote `{ Label = ...; Count = ... }` expecting
  F#-anonymous-record inference. Error was exact ("no declared record
  has exactly the fields"); self-corrected in one iteration.
- 2026-07-18 | FIXES SHIPPED for the day-zero entries: let-RHS command
  mode (with an `in`-bareword stop closing the silent-argv cliff),
  Seq.pairwise (Pair<'a> record, Group precedent; tuples deferred to an
  evidenced plan — see NOTES.md), blank-line error now names its cause.
- 2026-07-18 | FIXES SHIPPED round 2: `fail "reason"` (located error,
  exit 1), `printerr` (stderr twin), and the |>-vs-operator precedence
  trap is now a targeted check error naming the parenthesize fix.
- 2026-07-20 | nu-script translation (jira-branch) | three frictions:
  (1) no Seq.contains/exists — flag check spelled where+isEmpty+not;
  (2) no Seq.nth/skip — second tab field extracted via
  Seq.pairwise |> Seq.head |> .Snd, cute but obscure;
  (3) conditional multi-effect block — no ESeq, so effects sequence as
  named let-bound `completed` calls with a summed ExitCode check.
  Workable idiom, but this script is direct evidence for backlog #0.
  Untested here: fzf interactivity (draws on /dev/tty with piped
  stdio — expected to work in command mode; no fzf in container).
- 2026-07-20 | jira-branch acceptance rewrite | multi-line record
  literals lose field separators in assembly (F# separates by newline;
  weir joins with a space) — trailing `;` on each field line is the
  spelling. Candidate: record-field `;`-insertion, same technique as
  Session 2's sibling rule but a distinct context. Logged, not
  improvised.
- 2026-07-20 | jira-branch, real terminal | fzf interactivity VERIFIED
  (parked item discharged): ran, drew UI, returned cancel. Weir raised
  at the cancel (exit 130) before any git mutation; the nu original
  marched past it into `git switch -c ''` — error-at-a-distance, the
  exact failure class weir's raise-at-force kills. Verdict: weir more
  correct. NEW friction: graceful-cancel has no spelling — `| complete`
  is single-segment, so the exit of a chain's LAST stage cannot be
  reified (want: tolerate cancel, exit 0 silently). Candidate shapes:
  chain-level complete, or completed-with-stdin. Logged, not
  improvised.
  PARTIALLY CLOSED [D:exit-reifiers]: the code-as-data half is
  `| exitCode` + match (`| 130 -> ...`); the selection-AND-code half
  stays `| complete` (both are data there — the captured cell).
- 2026-07-20 | nuget http-get translation | TWO receipts in one line:
  (1) env-var access — the launch-day predicted gap arrived as a user
  task; Env.get shipped same session (Option<string>, no $NAME
  expansion — interpolation is the spelling). (2) the comment stripper
  ATE a bareword URL at `//` — fixed to whitespace-boundary comments
  (F# divergence row comment-boundary, oracle-pinned). Translation
  verdict: weir's header spelling (interpolated argv strings) beats
  nu's bracket-list header syntax; curl replaces the http builtin.
- 2026-07-20 | F# bicep-script translation (deploy/snapshot/quality)
  | The dbt plan{} discovery half was NOT translated (user waiver:
  "do not rewrite dbt"); everything else runs, verified with stubbed
  az/bicep/curl including the OIDC login path (curl | from json Oidc
  typed the token fetch cleanly). Receipts, strongest first:
  (1) shEnv — per-target env files around child processes had to be
  spelled `sh -c "set -a; . file.env; cmd"`. The typed boundary drops
  to bash EXACTLY where the F# original had `shEnv (p.LoadEnv())`.
  This is the arrived receipt for parked Env.set — but the shape the
  script wants is child-env injection (`Env.with`?), not session
  mutation. Plan-worthy.
  (2) use!-disposal (azure logout) — no try/finally means
  cleanup-on-error has no spelling; logout runs on the success path
  only. Second entry in the error-handling ledger after chain-tail
  exit reification.
  (3) `exit code` — fail is exit-1 only; the original propagated
  specific codes from Errors.
  (4) `App of stack * env` (two-value CLI option) — reshaped to
  --stack/--env flags; Args has no multi-value options (and no
  subcommand notion; args[0] matching was fine).
  (5) multi-line record separators struck AGAIN (double-`;` when the
  sibling rule joins field lines that already end in `;`) — candidate
  count now 2. Workaround: one logical line via continuation indent.
  (6) greedy-`;` pulled a record sibling into `if ... then fail`
  inside a block let — the named divergence's first real bite;
  restructured to top-level statements. FIX SHIPPED this session for
  the blocker found first: function bodies of effect lines
  (`let quality t =` + sibling commands) failed to parse — seqExpr
  was missing from the let-RHS and let-in value positions (3 pins).
  (7) weir fmt refuses the translated script: minimal repro is a
  multi-line if/else INSIDE a function body (`let f t =` over an
  indented if-block) — the reformat changes the parse and the safety
  check correctly leaves the file unchanged (exit 3). Formatter bug,
  new since function bodies can sequence; needs a fix session.
- 2026-07-20 | FIXES SHIPPED for the bicep receipts (grammar
  consolidation session): the offside close (kills receipt 6 AND the
  silent conditional-swallow found during review), multi-line record
  continuations (receipt 5, both spellings), Exit.code (receipt 3),
  fmt if/else roundtrip (receipt 7, general indent-level model), and
  the cleanup idiom documented in GUIDE (receipt 2's answer — a
  finally-shaped feature stays parked pending repeat receipts against
  the idiom). Still open: shEnv/child-env (receipt 1, own plan),
  two-value CLI options (receipt 4, unranked).
- 2026-07-20 | FIX SHIPPED for the strongest bicep receipt: child-env
  injection (cmdEnv/runEnv + Env.fromFile, overlay semantics). The
  sh -c "set -a; . file" spelling survives only as the ESCAPE for
  lines that genuinely need shell evaluation — the boundary error
  names it. Two-value options formally parked (idiom documented in
  GUIDE). All bicep receipts now dispositioned: 1 shipped, 2 GUIDE
  idiom, 3 shipped (Exit.code), 4 parked-with-idiom, 5-7 shipped in
  the consolidation session.
- 2026-08-15 | adversarial-repro.weir | writing the review's repro
  harness hit F6 (PLAN-adversarial-review): a block `let` with a
  command RHS keeps command mode OFF the topLet spine, but the
  reifier marker does not survive there — `let r = sh -c "…" |
  complete` inside an if-body, a within-body, or a lambda body
  re-reads `complete` as a PATH program, runs whatever has that name,
  and pipes the command's stdout into it. The harness is shaped
  around it (every command-running helper hoisted to a top-level
  function). The diagnostic when nothing is on PATH — "install the
  tool" — is what sent the first attempt looking for a missing
  binary rather than at the position.
- 2026-08-15 | adversarial-repro.weir | the interop half of the yaml
  findings cannot be refereed from inside weir (the question is what a
  DIFFERENT reader makes of weir's bytes), so the harness shells to
  PyYAML via sh -c — the stated escape, logged here as the forcing
  gap rather than left implicit. Absence of PyYAML prints a named SKIP
  and keeps the finding open; a missing oracle must never read as a
  pass.
- 2026-08-16 | dx-repro.weir + dx-message-census.weir | writing the DX
  review's instruments found three defects in the instruments before
  they found anything about weir: a probe named loose-bare-where that
  used a QUALIFIED name (tested nothing), a classifier that folded
  "correct but teaches nothing" into "teaches" (inflated 19), and a
  classifier that read the whole output so a cascading second error's
  "Did you mean" rescued a case whose real message was a dump
  (inflated 14). The honest number is 11. Recorded because the
  correction direction was the same all three times: every fix to the
  instrument made the score WORSE, which is the expected sign when an
  instrument starts out lenient.
- 2026-08-16 | ci/concurrency-flake.sh | FALLBACK (bash, not weir): the
  orphan ledger must run AFTER weir exits, and a process that outlives
  the script is by definition invisible to the script — weir cannot
  referee its own orphans. Same forcing shape as the yaml interop
  oracle. The forcing gap is structural, not a missing member.
- 2026-08-16 | ci/concurrency-flake.sh | friction: three self-match
  failures in one session, all the genus PROCESS.md documents.
  `pgrep -fc` counted its own shell (baseline 1); `ps -eo args= -C sleep`
  silently ignored -C and matched the harness argv for two distinct
  markers; `pkill -f` KILLED THE HARNESS SHELL, which read as two silent
  no-output runs plus a phantom orphan count. Filtering on comm via awk
  fixes all three structurally. The rule exists and is written down —
  what was missing was a control that fires, since all three failed
  toward a pass.
