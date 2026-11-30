# PLAN — fixing hunt 5 (H5-*)

Status: FIXED (2026-11-29) — every high and medium, 29 commits on
fix/hunt5; `tools/hunt5-repro.weir` 19/19 OK, tests/dap and tests/repl
probes ok, unit suite 3025 green, fantomas and decision-keys clean, every
doc fence holds, hunt-4 and hunt-3r7 harnesses unchanged. Not run here:
the full `ci/e2e.sh` (hours) — the user's push runs it.

Source: hunt 5 (2026-11-29), five briefs against main @ bf88699e:
commands and bytes, checker and types, csv, serve and http, debugging
and cli. 3 high, 21 medium, 39 low. Scope (user 2026-11-29): the highs
and mediums; lows stay in BACKLOG ('From hunt 5') unless a fix passes
through them. One branch, `fix/hunt5`, a commit per fix.

## Gates

The unit suite in Debug, `fantomas --check`, `ci/e2e.sh`,
`ci/skill-doc.sh`, `ci/decision-keys.weir`, the earlier hunts' repro
harnesses unchanged, and `tools/hunt5-repro.weir --bin <aot>`: every
probe OK, every control ok. The harness reproduces 19 of 19 on bf88699e
(the DAP items E3-E5 and the break-prompt items E6-E7 are python probes
under tests/dap and tests/pty, run by e2e).

## Rulings (user 2026-11-29)

- **R1** csv headers: a column no field reads is ignored even when its
  header is empty or duplicated; a field reading an ambiguous column
  still refuses. (C3, C4)
- **R2** csv blanks: a whitespace-only line is a record; only a truly
  empty line is blank. (C2)
- **R3** csv cells admit validated types and `Secret`, as json/yaml/toml
  do; validate runs per row, the error names line and column. (C6)
- **R4** `rq.path` is percent-decoded, `%2F` kept encoded; `query` stays
  raw. [D:serve-path-decoded] (D4)
- **R5** a bare `cd dir` statement in a script writes nothing to stdout;
  the REPL echo stays. (X1)
- **R6** `Debug.break ()` opens its prompt only when stdin AND stderr are
  terminals; otherwise it is skipped with the note.
  [D:debug-break-terminals] (E7)

## High

- **B1** `Seq.sum`/`Seq.average` of float/Duration/Size under `|> try`
  or `|> orFail` hit the int implementation: the finalize walk never
  entered the form bodies, so the typed rewrite never ran there.
- **D1** a handler cut by a signal answered a synthetic `200 OK`; the
  connection is aborted unanswered now.
- **E7** `Debug.break` under `| complete` from a terminal parent hung on
  an invisible prompt; R6.

## Medium

- **A1** `--can` reports the file `| into` writes.
- **A2** `--can` names a literal path wherever it stands in a member's
  argument list (`readBytesAt`, `readFrom` take it last).
- **A3** `File.readFrom` reads a `/proc` file whose size is 0.
- **A4** the `| into` hints never show `| into` with no path; the
  block-level splice message matches the top-level one.
- **B2** a compound loop-head value (`from n = 1 + 1`, `delay=1ms * 2`)
  is told to parenthesize.
- **C1** `to csv` of an empty seq writes the header. **C2** R2. **C3**,
  **C4** R1. **C5** `from csv Row<string>` is admitted. **C6** R3.
  **C7** a bad cell is excerpted in the error.
- **D3** an idle stream holds no thread. **D4** R4.
- **E1** `--trace` shows the exec'd command. **E2** an argv word
  starting with `in` (`in-place.txt`) parses in a block-level `let`.
- **E3** a breakpoint on a comment/blank/past-EOF line moves to the next
  statement or is unverified. **E4** a bare-name result line is a stop
  point. **E5** a breakpoint set while running takes effect.
- **E6** break prompts in parallel arms are serialised and name the arm.
- **X1** R5.
