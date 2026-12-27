---
name: weir
description: Write, check and run weir (.weir) scripts. weir is its own typed shell language, not F#, bash or Nushell. Use for any .weir file, for `weir check`, `weir -e`, `weir test`, and for shell-style automation written in weir.
---

# Writing weir scripts (weir is NOT F#, NOT bash, NOT Nushell)

Every fenced `weir` block below is executed against the AOT binary in CI
(`ci/skill-doc.sh`); `weir-error` blocks must FAIL. A line here that
stops being true fails the build.

## Files and running

- Shebang `#!/usr/bin/env weir`; extension `.weir`; run `weir file.weir [args]`.
- `weir -e '<program>'` evaluates a PROGRAM (newlines are statement
  boundaries, exactly as in a file) and echoes its LAST statement's
  value — so declarations may precede the expression, but a lone
  declaration is refused. `-e --raw` prints
  the result as `print` would, for shell capture: a string, int,
  float, bool or Uuid bare (`weir -e --raw '1 + 1'` is `2`), a
  seq<string> one per line. A session piped into `weir` exits 1 if
  any line failed.
- `weir doc <name>` is the MEMBER MANUAL: the signature, edge cases
  and an example for a member (`weir doc Seq.fold`), a module's list
  (`weir doc Str`), a type or a form (`weir doc within`), an operator
  (`weir doc '&&'`, `weir doc operators`), an attribute (`weir doc
  Default`); `--find <text>` searches every name and summary,
  `--json` is data. This file states the rules and
  names every member (Surface inventory); read a member's doc before
  first use. Never guess a name.
- `weir check` and `weir fmt` take several files. `weir <command>
  --help` prints that command's usage.
- `weir fmt file.weir` canonicalizes indentation (4 per block depth);
  `--check` for CI (exit 1: would change; 3: does not parse). Silent
  when nothing changed. `weir lsp` is the language server (stdio), `weir
  dap` the debug adapter an editor's debugger starts.
- `weir test [paths]` runs every file named `*.test.weir` (a named
  file whatever its name), each as its OWN process (exit 0 = pass; output
  shown on failure; `--timeout`, `--jobs`, `--json`). Exit 1 = a failure,
  3 = no test files; the last line counts files and cases apart. A file may append
  one JSON line per case (`name`, `ok`, optional `message`/`file`/
  `line`/`col`/`ms`) to the file `WEIR_TEST_REPORT` names.
  See docs/tooling.md.
- `#weir 0.0.106` in a file's head (with the `#sig` lines) names the
  OLDEST weir release the file runs on; an older weir refuses it at
  that line — check, run and import alike.
- Command signatures: `weir sig add <tool>` writes
  `.weir/sigs/<tool>.weir`; a `#sig <tool>` line at a script's top
  opts in, and `weir check` then checks that tool's flags (unknown
  flag = warning). Vendoring: `weir module add <src>//<file>@<ref>
  --as <name>` (a library module by bare name: `weir module add
  semver`), then `import "weir:<name>" as M`; `weir lock restore` /
  `weir lock verify`; `module`/`sig`/`schema` each have `list`,
  `update`, `remove`. See docs/tooling.md.
- The whole file typechecks before ANY line runs. A check error = zero
  side effects. Iterate until it checks.
- Comments are `//`, full-line or TRAILING (`let x = 5 // note`) — a
  comment needs line start or preceding whitespace, so glued `//` in
  argv (`http://a`) stays data; a bare `//` argv word is a comment
  (quote it). `//` inside a string is data. A `///` line is a DOC
  comment on the declaration immediately below (let, `type`, field,
  case); on an `Args.load` field its first line is the `--help` text.
  Statements end at the next col-0 line — blank and comment lines are
  transparent inside a statement.
- Scripts and `-e` are STRICT: every module member is qualified —
  `Seq.map`, `Str.trim`, `Option.defaultValue`, `File.read` — including in
  command pipelines (`|> Seq.map Str.trim`). Bare names (`map`,
  `where`, `sortBy`) exist in the REPL session ONLY.
  A bare name in a file errors naming the
  qualified spelling, and the LSP offers the rewrite as a code action.

```weir-error
let xs = [1; 2; 3] |> map (fun n -> n * 2)
print (show (Seq.length xs))
```

```weir-error
#loose
print (show 1)
```
- `Self` holds the script's own facts (script-only — absent in the
  REPL and `-e`): `Self.args : seq<string>`, `Self.stdin :
  seq<string>` (the whole input, ONE enumeration), `Self.pid`,
  `Self.scriptPath` (this file's absolute path; an imported module
  sees its own — `Self.scriptPath |> Path.dir` is dirname-$0),
  `Self.entryPath` (the invoked script's). `Self.prompt "msg?"` reads
  one line (message to stderr; EOF raises) and works everywhere.

## The statement rule (most important)

- Command lines (`git add -A`, `tar xf x.tgz | ...`) stream their output.
- EVERY other statement must be unit: bind values (`let x = ...`) or
  print them (`expr |> print`). A discarded value is a check error.
- Effect blocks: same-indent lines sequence (each but the last must be
  unit) — `if clean then` + indented `run`/`print`/`fail` lines works.
  Explicit form: `e1 ; e2`. `;` binds INTO if/match bodies (block-
  shaped): to sequence AFTER an if, parenthesize it.
- `;` does NOT chain commands: in a command line it is a literal argv
  word (you get a warning). One command per line.
- `print` takes string, int, float, bool, `Uuid`, or `seq<string>`. For
  records, unions, options: AN INTERPOLATION HOLE renders any value
  but a function — `print $"{row}"` (a string hole stays unquoted).
  `show x` is the same text as a string, for point-free positions
  (`Seq.map show`) and Secrets (`show` masks where a hole refuses); it
  is a lossy debug format (strings quoted, long seqs truncated). A
  hole on a parameter is generic: `let addr s = $"{s.name}:{s.port}"`
  takes any record with those fields. Command-argument splices stay
  string/int/bool (plus `Uuid` and `Secret`). See
  docs/reference/interpolation.md.
- `xs |> Seq.map print` does nothing (lazy) and is a check error as a
  statement; use `xs |> Seq.iter print`.

```weir
let files = git ls-files
print $"tracked: {files |> Seq.length}"
["a"; "b"] |> Seq.iter print
git ls-files |> Seq.take 1
```

```weir-error
// the casing law: binders start lowercase
let Total = 1 + 2
print "unreached"
```

```weir-error
// a discarded value is a check error, before anything runs
"this string goes nowhere"
```

```weir
let ok = 1 > 0

if ok then
    sh -c "echo step-one"
    print "step-two"

let branches = $(git branch) |> Seq.length
print $"branches: {branches}"
```

- An unread `let` binder is a HARD CHECK ERROR —
  scripts and module bodies, top-level and block-local, destructured
  names each judged. Binding is exactly how weir silences
  raise-on-nonzero, so `let r = cmd | complete` never read is a
  SWALLOWED FAILURE. The escape is a `_`-prefixed NAME (`let _r = …` —
  deliberately unused, still readable); a BARE `_` binder refuses.
  Rebinding a name whose earlier binding went unread errors AT the
  earlier binder, and a module's member without `pub`, unread at
  home, is dead private code — an error naming the `pub let` repair.
  EXEMPT: function params, match-arm binders,
  `for`/`pfor`/`until`/`within` binders, and `pub let` members.

```weir-error
// the swallow: bound, never read — the exit code vanished silently
let r = sh -c "exit 3" | complete
print "done"
```

```weir
// the escape: a '_'-prefixed name is deliberately-unused (and stays
// readable); an unused PARAM is exempt without it — API shape, not a
// swallowed value
let _probe = sh -c "exit 3" | complete
let f x = 1
print (f 2)
```

## Syntax that differs from your priors

- Equality is `==` (never `=`); inequality is `<>` (never `!=`, which is
  a teaching error). `=` is for `let` and record fields only. Negation is
  the word `not` — `!x` is a teaching error. `&&` and `||` are the
  boolean operators in an EXPRESSION (`if a && not b then …`); only a
  command line has no `&&` (there: `cmd | and <rest>`).
- A bare record literal needs a declared type with the exact field set
  (no width subtyping): `{ Host = h; Port = p }` needs
  `type Endpoint = { Host: string; Port: int }`; an anonymous record
  `{| … |}` needs no declaration. For a transient
  pair with no names, use a tuple instead. Copy-and-update derives:
  `{ r with F = v }` (multi-field `;`-separated; nested `I.X` sugar;
  the source may be an expression — bare match/if need parens).
  Update never ADDS fields, and a row-typed updater
  (`let bump r = { r with N = r.N + 1 }`) generalizes to any record
  with the field. A comma between fields is refused (F#
  silently makes the field a TUPLE there; weir refuses the trap).
- User GENERICS, F#'s spelling: `type Page<'a> = { items: seq<'a> }`,
  `type Either<'a, 'e> = Left of 'a | Right of 'e`. Use sites infer
  the instance (`{ items = [1] }` is `Page<int>`); write it in a TYPE
  position: fields, signatures, annotations and the adapter slot (`from json
  Page<string>`, `seq<Page<int>>`). REFUSED: a bare generic name in
  the slot (`from json Page`), `from toml`/`xml`/`table`,
  `Env.load`/`Args.load`, a generic TAGGED union, and `to json` of a
  value whose instance is still open (write it at the call site).

```weir
type Page<'a> = { items: seq<'a>; next: Option<string> }
let p = { items = [1; 2]; next = None }
p |> to json |> Seq.iter print
let q = ["{\"items\": [\"a\"]}"] |> from json Page<string>
q.items |> Seq.iter print
```
- Type declarations and list literals continue across lines inside
  the open bracket (line break = separator; a dangling operator
  continues the same element; blank lines are transparent here as
  everywhere inside a statement). House style is Stroustrup: opener dangles at the
  head line's end, entries one level in, closer alone at the head's
  indent — `type Cli = {` / four-space fields / `}`. The aligned
  style (`{ x` with column-aligned fields) stays accepted.
  The opener may end any line, a `|>` stage, match arm or `else`
  included: `|> Seq.map (fun x -> {` / fields / `})`.
- Record fields take attributes, F#'s syntax: `[<Short "c">]`,
  `[<NoShort>]`, `[<Default v>]`, `[<Wire "type">]` — `;`-separated
  lists, literal args only. They are check-time data: an attributed
  record is the same type as a bare one. The name set is CLOSED (an
  unknown name is a check error with a did-you-mean); attributes
  attach to record fields, union cases and union declarations (a line
  above `type`). `[<Wire "…">]` names a field's ADAPTER key (reserved
  words such as `type` ride it): `from`/`to json`/`jsonl`/`yaml` and
  `Env.load` honour it, `Args.load` REJECTS it. `[<Positional>]`
  marks the one operand at `Args.load` (below). The table:
  docs/reference/lexical.md#attributes.
- `[<Ord n>]` on a record FIELD or union CASE gives the type an
  ORDER: it then sorts (`Seq.sort`, `sortBy` keys, `min`/`max`) and
  compares with `<`/`>` by its numbered members in ascending `n` (a
  union by case position, then payload). Unnumbered record fields
  take no part; a union numbers every case or none; a numbered member
  must itself order (scalars, `Duration`/`Size`/`Instant`/`Uuid`,
  `Option` of those, other numbered types) or the declaration
  refuses. Tuples never order. See docs/reference/types.md#ordering.
```weir
type Pre =
    | [<Ord 1>] Pre of string
    | [<Ord 2>] Release

type SemVer = {
    [<Ord 1>] major: int
    [<Ord 2>] minor: int
    [<Ord 3>] patch: int
    [<Ord 4>] pre: Pre
    build: Option<string>
}

let versions = [{ major = 1; minor = 0; patch = 0; pre = Release; build = Some "b" }; { major = 1; minor = 0; patch = 0; pre = Pre "alpha"; build = None }; { major = 0; minor = 9; patch = 2; pre = Release; build = None }]
let top = versions |> Seq.sort |> Seq.last
print $"{top.major}.{top.minor}.{top.patch}"
let older = top < { major = 2; minor = 0; patch = 0; pre = Release; build = None }
print $"{older}"
```

```weir
type Cli = {
    [<Short "C">]
    /// clean first
    Clean: bool
    Target: string
}
let args = { Clean = true; Target = "prod" }
print args.Target
```

- Union cases carry tuple payloads for multi-value: `Case of int * string`;
  match with `| Case (n, s) ->`. A case name declared by TWO in-scope unions
  is AMBIGUOUS at any bare use — a check error naming both types, never
  last-wins; rename one. PATTERNS are unaffected: a
  case in a pattern resolves against the scrutinee's type. Imported unions
  never collide — their cases are not in scope bare. A pattern names an
  imported case bare OR qualified —
  `| X.Case v ->`, `let (X.W w) = …`, `fun (X.W w) -> …`, nested too; the
  qualifier is the import's name and must match the value's type.
- A VALIDATED TYPE is a single-case union with an indented `validate
  <binder> = <expr>` block: the body returns UNIT, checks only (`if …
  then fail …`), refuses by RAISING and cannot change the value. The
  case then NEVER constructs: the one way in is the derived `T.create
  : payload -> T` (`Email.create "a@b"`, `Mail.Email.create` across a
  module), which raises validate's message — `|> try result` for a
  Result; no `tryCreate`. Patterns read it anywhere (`let (Email raw)
  = e`). `validate` is PURE (`fail` is fine). Every boundary runs it:
  the `from` adapters (the error names the path), `Args.load`/
  `Env.load` (a usage error); the `to` adapters write the payload.
  See docs/reference/types.md#validated-types.

```weir
type Email = Email of string
    /// must hold an @
    validate s = if not (Str.contains "@" s) then fail $"not an email: {s}"
type User = { name: string; email: Email }

let (Email raw) = Email.create "Ada@Example.org"
print raw
print $"{Email.create "nope" |> try result}"
let bad = ["{\"name\": \"b\", \"email\": \"x\"}"] |> from json User |> try result
print $"{bad}"
```

```weir-error
type Email = Email of string
    validate s = if not (Str.contains "@" s) then fail "no @"
let e = Email "x" // 'Email' is validated — build it with Email.create (it raises when validate refuses; `|> try result` for a Result)
```
- A FUNCTION TYPE is writable in any type position: a union payload
  (`Custom of (string -> bool)`), a record field (`{ matches: string
  -> bool }`), a generic arg. `->` is right-associative and looser
  than `*`; parenthesise a function domain. A function-bearing value
  constructs and calls, but `==`, `to json`/`to yaml` and
  `show`/interpolation refuse it at check, naming the field.

```weir-error
type Level = Warn
type Signal = Warn
let w = Warn
print $"{w}"
```
- `let f x y = ...` defines a curried function. Params are idents,
  `()` (a unit param: `let cleanup () =`), parenthesized irrefutable
  patterns (`let dist (x, y) = ...`) or bare record patterns; a
  refutable pattern is rejected ("use match"). Type annotations are
  optional, wherever a name is bound: `(x: int)`, `let n: int = …`,
  `let f x : int = …` — a hint to inference and a check. A param-ful
  let TAKES a command RHS (`let revParse r = git rev-parse $r |>
  Seq.exactlyOne`): params shadow PATH inside their own RHS (`^x`
  still forces the binary).
- Splices are WHOLE argv entries, and argv pieces do not CONCATENATE:
  `--file=$f`, `./dir/$f`, `$root/*`, `--flag="v"`, `"x"y` all
  refuse. Spell `--file $f`, an interp arg `$"--file={f}"`, or
  `Path.under` for a path. ONE piece joins: a `'…'` literal ENDING a
  plain word — `--format='a b'` is the one argument `--format=a b`.

```weir-error
let f = "x"
echo --file=$f // a splice cannot join a word under construction
```
- `+` on two unknowns waits for the rest of the statement: an anchor
  ANYWHERE decides it (an operand, the result's use, a later link).
  Nothing deciding it is a check error (int-or-string): annotate one —
  `(x: int)` on a parameter or `let f a b : int = …` on the result.
  The single-typing operators (`- * / % > <`) default to int;
  anchored by an operand, `<`/`>`/`<=`/`>=` also order strings
  (ordinal by code point), bools and `Option`s — whatever `Seq.sort`
  orders. `rec` and `mutable` are reserved words with no meaning. `%`
  is integer remainder, TRUNCATED like F# (`-7 % 3` is `-1`); a zero
  divisor raises; floats are refused. `==`, `show` and `Seq.sortBy`
  ARE generic: `let same x y = x == y` works at any equatable type
  (functions and seqs are rejected at the use site).
- Literal patterns work (`| 0 ->`, `| "yes" ->`, `| () ->`, nested in
  constructors) but int/string literals NEVER complete a match alone —
  add a `_`/var arm or it is a hard error. Guards remain legal.
- Ordinary and `$"…"` strings escape `\"` `\\` `\n` `\t`, `\e` (ESC)
  and `\u{1F600}`; any other backslash is a parse error.
- Raw strings, both SINGLE-LINE: `@"..."` verbatim (`""` = one
  quote) and `"""..."""` (no escapes; bare `"` fine), plus the raw
  INTERPOLATED `$"""…{hole}…"""` (no `$@"…"`). In a command line
  `@"…"` is refused (`@` is argv text there, curl's `@file`): quote
  the whole word or bind and splice.

```weir
let v = "1.2.3"
print $"""say "{v}" with a \ backslash"""
```

- The `Regex` pattern matches and extracts in one arm:
  `| Regex @"(\w+)=(\d+)" (k, v) ->`. The literal is RAW-ONLY
  (`@"..."` or `"""..."""`), compiled at CHECK time, and the binder
  arity must equal the capture count — `()` for 0, one name for 1, a
  tuple for n. NAMED groups `(?<x>...)` reject (the binder names
  them). It is a SEARCH: anchor with `^…$` for a whole match. Groups
  bind as STRINGS, or a binder carries a TYPE: `| Regex @"(\d+)
  (\S+)" (n: int, wait: Duration) ->` (`string` `int` `float` `bool`
  `Duration` `Size` `Instant`, an enum, a validated type); text that
  matched but cannot be read RAISES — write `Option<int>` for `None`.
  Regex arms never complete a match. See docs/reference/patterns.md.
- Regex on the expression side: `Str.isMatch pat s`, `Str.rmatch`
  (the first match's groups, an Option), `Str.rmatchAll` (every
  match's GROUPS — a pattern with no group yields empty inner seqs),
  `Str.rreplace` (`$1` groups; `Str.replace` is LITERAL text),
  `Str.rsplit`. Each match has a 5s timeout that raises; on a huge
  input match line by line. The scrape idiom: `Str.rmatchAll pat
  text |> Seq.map Seq.head |> Seq.distinct`.
- Splitting: `Str.fields s` splits on whitespace RUNS, never an empty
  piece (awk's columns: `l |> Str.fields |> Seq.item 1`);
  `Str.split` keeps empties; `Str.splitOnce sep s : (string,
  string)` splits at the FIRST separator, tail intact — the
  KEY=VALUE / host:port spelling (`let (k, v) = Str.splitOnce "="
  line`; raises when absent, `Str.trySplitOnce` is the Option twin).
- Hashing and encoding are members: `Str.sha256`, `Str.toBase64`/
  `fromBase64` (text only — binary is `Bytes.fromBase64`),
  `Str.urlEncode`/`urlDecode` (one path segment or query value).
- `Bytes` is the non-text value, OPT-IN at both ends (commands still
  produce `seq<string>`, `File.read` still decodes). In:
  `File.readBytes`, `File.readBytesAt offset length path`, `cmd |
  bytes`, `Bytes.fromBase64`/`fromHex`, `Str.toUtf8`. Out:
  `File.writeBytes`, `Bytes.toBase64`/`toHex`, `Str.fromUtf8`.
  `Bytes.length` is a `Size`; `File.sha256 path` hashes a file
  without loading it. `==` is byte equality; `print`, `to json`, argv
  splices and `Args.load`/`Env.load` REFUSE Bytes; a hole renders a
  summary (`<1.4 MiB>`), never content.
- Cardinality: `Seq.exactlyOne` asserts ONE element (raises on none
  and on more) — THE spelling for command output expected to be one
  line (`git rev-parse HEAD |> Seq.exactlyOne`, or `| line`);
  `Seq.head` silently accepts more. `Seq.take n` TRUNCATES past the
  end, `Seq.skip n` RAISES.

- Floats exist and are FINITE-only: `0.5`, `1e5`, `1.5e-3` (digits
  required on both sides of a point — `1.` and `.5` are errors).
  A non-finite result RAISES (`1.0 / 0.0`, overflow). No implicit
  widening: `3 / 2` is int division `1`, `3 / 2.0` is a type error —
  wrap with `Float.ofInt`. Floats do NOT join
  `==`/`Seq.distinct`/`Seq.contains` (check error naming `Float.near
  a b eps`); they DO sort, print, and interpolate. `show 1.0` =
  `"1.0"`; `Float.parse`/`tryParse` read what show writes. Module:
  `Float.ofInt/toInt/round/abs/near/parse/tryParse` (qualified only).
  `Duration.toSeconds` gives float seconds losslessly. Float fields
  work at every boundary: json (integer-shaped numbers widen;
  decimals into int fields error), yaml (unquoted `1.5` is the
  number, quoted `"1.5"` the string; `.nan`/`.inf` reject), Args/Env
  (`--rate 0.5`, `[<Default 0.5>]`).
- Bytes are `Size` (integer bytes inside): literals `512B`/`1KiB`/
  `2MiB`/`1GiB`/`1TiB` — binary units ONLY (`1MB` is a teaching
  error; `Size.parse "1MB"` reads it as 10^6 — parse reads foreign
  text). `show` = binary units, one truncated decimal (`1.5 MiB`) — a
  glance, lossy: there is NO show/parse round trip, and `Size.toBytes`
  is the exact exit. `+`/`-` between
  sizes, `*`/`/` by int; `Size / Size` errors naming both
  alternatives. `File.size p : Size` — compare directly (`File.size p
  > 10MiB`). Args/Env fields parse (`--max 1.5GiB`, `[<Default
  10MiB>]`); json/yaml REJECT on their own — declare `[<ByteCount>]
  sz: Size`, or convert via `Size.toBytes`. No `print`
  (holes render: `$"{sz}"`).
- Polling an append-only file is `File.readFrom offset path :
  FileChunk` — the COMPLETE lines from byte `offset`, and `next`, the
  offset to resume from (`c.lines |> Seq.map _.line`; start at `0B`).
  See docs/GUIDE.md, "Following a growing file".
- Time is `Duration` (integer ms inside): literals `500ms`/`30s`/`2m`/
  `1h` (single-unit, expression position; in command position `30s`
  is an argv word — `2.5s`, `2d` and `1m30s` are teaching errors).
  `+`/`-` between durations, `*`/`/` by int. `show 90500ms` =
  `"1m30.5s"`; `Duration.parse`/`tryParse` read that shape.
  `Duration.sleep 500ms` blocks (bare `sleep` stays the coreutils
  command). `Args.load`/`Env.load` parse Duration fields and
  `[<Default 30s>]` works; a bare Duration field is refused at
  json/yaml — declare `[<Millis>]`/`[<Seconds>]`. Holes render
  Durations; command arguments do NOT — pass `Duration.toMillis d` or
  `show d`. TIMING: `Duration.measure (fun () -> …)` returns `(result,
  took)` (end a command inside with `| text`/`| complete` — a capture
  is lazy); `| complete` carries `elapsed`.
- Absolute time is `Instant`, a POINT on the UTC timeline (no zones,
  no calendar arithmetic). `Instant.now ()`; `Instant.parse` reads
  ISO 8601 (to milliseconds), `Instant.parseWith` named formats (`%Y
  %m %d %H %M %S` …). `instant - instant` IS a `Duration`; `instant ±
  duration` shifts. Instants sort and compare. `Args.load`/`Env.load`
  parse ISO; json/yaml need the field's encoding: `[<Iso8601>] at:
  Instant`, `[<EpochMs>]`/`[<EpochSec>]` (combine with a wire key as
  `[<EpochMs; Wire "ts">]`; on `T`, `Option<T>` or `seq<T>` fields).
- Identifiers are `Uuid`, its own type: `Uuid.v7 ()` (time-ordered,
  strictly increasing in the process — the log key), `Uuid.v4 ()`,
  `Uuid.v5 Uuid.ns.dns "name"` (deterministic), `Uuid.parse`/
  `tryParse`. Eq/Show/Ord admit (sort, min, max) but there is no `<`.
  JSON and YAML fields cross as the canonical string; `$id` splices
  into argv; `print` takes one.
- Secrets are `Secret` (a RENDERING marker, not memory protection):
  `show` renders `***`, and interpolation, `print`, `to json`/`to
  yaml` REFUSE at check, each naming `Secret.reveal`, the one exit.
  It DOES splice into argv in the clear (`curl -H $auth`; as an env
  value too: `TOKEN=$s cmd`, `within env TOKEN=$s`) while weir's own
  messages mask the word. `==` compares; no ordering. Produced by
  `Env.load`/`Args.load` `Secret` fields, `File.readSecret p`, a
  `Secret` field read by `from json`/`yaml`/`toml`/`csv`, and
  `Secret.of`. `Secret.map (fun t -> "Bearer " + t) s` keeps a
  derived value secret. `[<Default>]` on a `Secret` field is
  rejected.
- HTTP is `Http.send : HttpRequest -> HttpResponse` — a record and
  one runner. Build the request with a constructor per method
  (`Http.get u`, `post`/`put`/`delete`/`patch`/`head`/`options`/
  `query`) and copy-and-update: `Http.send { Http.post u with auth =
  Bearer tok; body = Json payload }`. Status is DATA (`if resp.status
  >= 400 then fail …`); only TRANSPORT failure raises. `Http.expect :
  HttpRequest -> seq<string>` is the raising read (`curl -sf`): body
  out, raises on non-2xx — `Http.get u |> Http.expect |> from json T`.
  The body is `NoBody`/`Text of string`/`Form of seq<string *
  string>`/`RawJson of seq<string>`; `Json value` BUILDS a `RawJson`
  from any value `to json` admits (never `Json (x |> to json)`).
  `auth` is `NoAuth`/`Bearer of Secret`/`Basic of string * Secret`;
  headers are PAIRS (`seq<string * string>`), read with `resp |>
  Http.header "etag" : Option<string>`; `secretHeaders` for
  credential headers. `url |> Http.withQuery [(k, v)]` encodes a
  query string. `timeout` defaults to 30s; `{ req with insecure =
  true }` disables TLS verification for one request. A body that may
  never end is `req |> Http.stream |> Http.lines` (lazy lines, once).
  Parallel fetches are `urls |> Seq.pmap (fun u -> Http.send
  (Http.get u))`. See docs/reference/http.md and docs/GUIDE.md,
  "`Http` on the wire".
- No async/task/await — processes and pipelines are the concurrency
  model. Fan-out: `xs |> Seq.pmap (fun x -> ...)` (parallel, ordered
  results), `Seq.piter` for effects (`pfor x in xs do` is its loop
  spelling) — for I/O-BOUND arms. The default ceiling is 64 (8 inside
  a worker); `Seq.pmapWith n`/`piterWith n`/`pfirstWith n` set it.
  Every arm runs even if one fails; the first error BY INPUT ORDER
  rethrows after the join (`exit n` in an arm stops the fan-out).
  Workers fork the session: a `cd` inside one is worker-local. The
  RACE is `xs |> Seq.pfirst (fun x -> ...)`: the first arm to SUCCEED
  wins and the losers are killed. See docs/reference/loops.md.
- A SCOPED background process is `within proc srv = <command>` + an
  indented block (starting on the NEXT line): the scope IS the
  lifetime — at every exit the process TREE is killed and reaped.
  There is no `&`. Wait for readiness with `poll timeout=10s
  watch=srv` + `Net.portOpen <port>` as the body (`watch=` fails the
  poll if the child dies). The handle is data: `Proc.pid`/`running`/
  `tail` (its last output)/`wait` (let it finish; the exit code as
  data)/`stop`. The child's output spills to files, never the
  parent's stdout, and its own exit is DATA — visible through
  `watch=` or `Proc.wait` only. The command takes splices and env
  sigils; pipelines and reifiers refuse (compose inside `sh -c`). See
  docs/reference/scopes.md#proc.
- A SCOPED HTTP LISTENER is `within serve srv port=8080 handler=route`
  + an indented block: served until the scope exits, the socket
  closed on every path. The `key=value` options are the fields of
  `Server.defaults` (a `ServerConfig`): `bind` (`Server.loopback`,
  the default; `Server.any`; `ServerBind.create "10.0.0.5"`), `port`
  (an `Option<int>`; `None` = a free port, read back with
  `Server.port srv`), `maxConcurrent`, `maxQueued`, `bodyTimeout`,
  `maxBody`, `handler`; `within serve srv = cfg` takes the record
  whole. IN `key=value` OPTIONS A PLAIN VALUE FOR AN `Option` KEY
  MEANS `Some` (`port=8080`; `retry timeout=2m` likewise) — never in
  a record you write. With no block, `until stopped` directly under
  the head serves until the stop signal. The handler is a plain
  synchronous `HttpServerRequest -> HttpServerResponse` function that
  routes with a `match` on `rq.method, rq.path` (a string arm, or a
  `Regex` arm anchored `^…$` to capture a segment). The request
  carries `method`, `path` (percent-decoded), `query` (raw, no `?`),
  `headers` (pairs; `req |> Http.header "name"`), `body`. `Reply`
  builds responses (`Reply.text 200 "ok"`, `Reply.json 200 value`;
  streaming: `xs |> Reply.lines 200`, `evs |> Reply.events 200` with
  `ServerEvent = { id; data }`). A handler that raises answers 500,
  listed by `Server.streamErrors srv`. Refused inside `plan`. No TLS,
  WebSockets or HTTP/2. See docs/reference/scopes.md#serve.

```weir
// the scope opens the socket and frees it on exit — this block binds
// the handle, asks itself two routes, and exits (no outside client)
let route = fun rq ->
    match rq.method, rq.path with
    | Get, "/health" -> Reply.text 200 "ok"
    | Post, Regex @"^/topic/([^/]+)$" topic ->
        Reply.text 202 $"queued on {topic}"
    | Get, "/stream" -> HttpServerResponse { status = 200; headers = []; body = Lines ["a"; "b"; "c"] }
    | _ -> Reply.text 404 "not found"

within serve srv port=8410 handler=route
    print $"listening on {Server.port srv}, open={Server.running srv}"
    let posted = Http.send { Http.get "http://127.0.0.1:8410/topic/news" with method = Post }
    print $"{posted.status} {posted.body |> Seq.head}"
    let nested = Http.send { Http.get "http://127.0.0.1:8410/x/topic/a/b" with method = Post }
    print $"{nested.status}"
```

```weir-demo
// no block: serve until stopped, announced on stderr
within serve srv port=8080 handler=route
until stopped
```
- A bare `within` (no kind) + `always` is the exit discipline alone:
  the body runs, then the `always` block runs on EVERY exit — normal,
  `fail`, `exit n`, a signal (not `kill -9`). `exit` inside `always`
  is a check error. When already unwinding, the ORIGINAL error wins.
  ANY kind takes a trailing `always` too (`within tmp d` + body +
  `always` + cleanup): it runs inside the scope, the binder in scope.
- `until stopped` after ANY `within`'s block (it replaces a bare
  within's `always`) HOLDS the scope until the first INT/TERM/HUP,
  then the scope closes by its normal path, the statements after it
  run, and the exit is 0. Order: block, `until stopped`, `always`.
  Refused in `plan` and `pure`. The server/sidecar spelling: `within
  serve srv handler=route` + body, then `until stopped` at the
  `within`'s column.
- `within lock "path"` holds an ADVISORY file lock for the block
  (created if missing, nothing bound); `timeout=30s` bounds the wait
  and exhaustion raises. It excludes across processes and `pmap`
  arms, works with `flock(1)`, and the kernel releases it on any
  death. On Windows lock a SIDECAR file (`"state.json.lock"`).
- SIGNALS: SIGINT/TERM/HUP/QUIT close every open scope like a raise
  does (`always` runs, the tmp dir goes, scoped children are killed),
  then weir dies by the signal; a second signal hard-exits. A child
  that must OUTLIVE the script is a daemon — weir declines nohup. See
  docs/reference/scopes.md.
- `pure` + an indented block is the PURITY ASSERTION:
  the body must reach NO effect — filesystem,
  commands, network, environment, console, clock, `Self.stdin`, any
  `within` resource — or check refuses, naming the offender at its
  site. `let pure f x = …` is the binding spelling (weir's one
  post-let modifier; an impure body is a check error). Opt-in ONLY:
  nothing outside a `pure` region is ever gated. Conservative: an
  unknown callable (a function-typed param, an import's member)
  forfeits purity — it may refuse a truly-pure body, it never accepts
  an effectful one. `pure` is its own head, never `within pure`.

```weir
// carve out a verified pure island exactly where it pays
let pure slug s = s |> Str.toLower |> Str.replace " " "-"
let title =
    pure
        let t = slug "Release Notes"
        $"{t}.md"
print title
```

```weir-error
// a reachable effect refuses, located at the offender
let pure leak p = File.write p ["x"]
```

- `readonly` + an indented block is the READ-ONLY ASSERTION, one
  tier up from `pure`: the body must reach no EXTERNAL MUTATION —
  file writes/deletes, a command, `cd`, console writes, the mutating
  HTTP methods, any `within` resource — while AMBIENT READS are fine
  (files, `Env`/`Args`, `pwd`, the clock, the `Uuid` generators, GET/
  HEAD/OPTIONS/QUERY requests, `Self.stdin`). A reachable mutation is
  a located check error. Opt-in, its own head — never `within
  readonly`.

```weir
// reads the world, changes nothing — the read-only island
let cfg =
    readonly
        let home = Env.get "HOME" |> Option.defaultValue "/"
        $"{home}/config"
print cfg
```

- `plan` + an indented block is the PLAN/APPLY CAPTURE — dry-run as
  a primitive. The body runs, but its external MUTATIONS (`File`/
  `Dir`/mutating `Http.send`) are CAPTURED as `Op` values instead of
  performed, while reads still run. The block yields a `Plan`:
  `Plan.preview` renders lines, `Plan.isEmpty`, `Plan.ops` the
  `seq<Op>`, `Plan.apply` performs in order (not transactional: it
  stops at the first failing op). Two plans compare with `==` — the
  mock-free test; one op: `(pl |> Plan.ops |> Seq.exactlyOne) ==
  WriteFile(p, c)` (a recorded op holds the ABSOLUTE path). REFUSED
  inside a plan: commands, `cd`, the parallel combinators and `pfor`,
  `within serve`, `repeat`, `until stopped`, `| into`,
  `File.append`/`appendText`, `Plan.apply`, and a read of a path
  an earlier captured op changes. Its own head — never `within
  plan`. See docs/GUIDE.md, "Dry-run as a primitive".

```weir
// dry-run a config write: the plan captures it, the file is untouched
// (a captured write checks its directory exists, as the direct call does)
let demo = Path.combine (Path.tempRoot ()) "weir-plan-demo.json"
let changes =
    plan
        File.write demo ["{}"]
if changes |> Plan.isEmpty then print "nothing to do"
changes |> Plan.preview |> Seq.iter print   // render; wrote nothing
// the mock-free test: two plans compare, neither performs
let expected =
    plan
        File.write demo ["{}"]
print $"matches expected: {changes == expected}"
print $"one op: {(changes |> Plan.ops |> Seq.exactlyOne) == WriteFile(demo, ["{}"])}"
```

```weir-error
// proc is refused inside a plan — a spawned binary is uncapturable
let p =
    plan
        git status
```

- `function | pat -> e | …` is the implicit-match lambda (`fun x ->
  match x with …` exactly; first `|` optional, guards work) — the
  usual spelling for `Seq.choose` over lines.
- No `while`. The loops: `for` over a seq, `retry` (attempts), `poll`
  (time) and `repeat` (until stopped). `retry attempts=5 delay=30s` +
  an indented body block (optional ceiling `timeout=2m`), then
  optionally `until r` + an indented predicate block binding the
  body's value. A `bool` body IS the predicate (no `until`, yields
  unit); a value body REQUIRES `until` and yields the value. `poll
  timeout=5m interval=10s` is the time-bounded twin. The head is a
  record (`Retry` = `{ attempts; delay; timeout }`, `Poll` = `{
  timeout; interval }`): `retry { Retry.defaults with attempts = 5
  }` is the same form. Exhaustion RAISES; a raise inside the body
  propagates (retry is on the predicate — use `| succeeds`/`|
  complete` to make failure data). Key values are atoms:
  parenthesize compounds (`delay=(d * 2)`).
- The loop a STOP SIGNAL ends is `repeat interval=1s` + a block: run
  the block, wait the interval, run it again. The FIRST
  SIGINT/SIGTERM/SIGHUP is a REQUEST: the iteration in hand finishes,
  `repeat` returns, the code after runs, exit 0. `interval=` is
  required. The rest mirrors `poll`: a bool block ends it when true,
  `until r` returns the value that passed, `timeout=5m` raises.
  Refused inside `plan`. Use it, not `for` over `Seq.initInfinite`
  (which a signal tears down mid-iteration). See
  docs/reference/loops.md#repeat.

```weir
let n = repeat interval=10ms
    1 + 1
until r
    r == 2
repeat interval=10ms
    print $"got {n}"
    true
```
- A loop CARRIES STATE with `from` — weir has no
  assignment, so what a loop remembers between iterations rides its
  head: `repeat interval=1s from offset = 0` names the state and its
  first value (an atom — parenthesize a compound), the block reads
  `offset`, and the BLOCK'S VALUE is the next iteration's state (same
  type). `until s` then binds the new state and the loop returns the
  one that passed; a `repeat` with no `until` runs until stopped and is
  unit (a statement); a `retry`/`poll` carrying state REQUIRES `until`.
  A `bool` state is state, never the done-predicate. Several things
  ride as a tuple or a record (`from acc = (0, 0)`). `Seq.fold`/
  `Seq.scan` remain the way over a seq.

```weir
let n = repeat interval=10ms from count = 0
    count + 1
until c
    c >= 3
print $"counted to {n}"
let (twice, steps) = poll timeout=5s interval=10ms from acc = (1, 0)
    let (a, b) = acc
    (a * 2, b + 1)
until s
    let (_, k) = s
    k == 4
print $"{twice} after {steps}"
```
- No `let rec`, no mutation. Pipelines TRANSFORM (`|> Seq.map/where/
  fold`); `for x in xs do body` EFFECTS (it is `Seq.iter`: eager,
  unit body; a bare command body streams and raises per iteration:
  `for f in files do git add $f`). `pfor x in xs do body` is the
  PARALLEL `for`, exactly `Seq.piter` (arms finish in any order and
  their output interleaves; effects only — collect with `Seq.pmap`;
  refused inside `plan`). Comprehension: `[for x in xs -> e]` (eager,
  no guard clause — `Seq.where` upstream). `[1..10]` ranges are lazy;
  `[a; b; c]` lists are eager. Running totals are `xs |> Seq.fold
  (fun state x -> ...) init` — STATE FIRST in the folder, strict;
  several accumulators fold over a record or a tuple.

```weir
// pfor: Seq.piter spelled as a loop — arms run in parallel, any order
pfor (name, ms) in [("a", 30); ("b", 10)] do
    Duration.sleep (Duration.ms ms)
    print $"done {name}"
```

- Graph and tree walks need no recursion — the worklist is a
  builtin, bounded (a 100000-step budget turns a runaway into an
  error). `Graph.reach keyOf neighbors start` = every node reachable
  from start, each once, breadth-first (cycle-safe: the string key
  dedups). `Tree.walk step root` walks for EFFECTS, parent-first (the
  step returns the children). `Tree.fold children combine root` is
  the VALUE twin, leaves-up: `combine node results` gets a node and
  its children's results — what a recursive function over a tree
  would be. `Frontier.fold` is the fold both derive from. See
  docs/reference/loops.md, "Walking trees and graphs".

```weir
type Node =
    | Element of string * seq<Node>
    | Text of string
let kids n =
    match n with
    | Element (_, ks) -> ks
    | Text _ -> []
let one n rendered =
    match n with
    | Text t -> t
    | Element (tag, _) -> $"<{tag}>{rendered |> Str.join ""}</{tag}>"
print (Tree.fold kids one (Element ("p", [Text "a"; Element ("b", [Text "c"])])))
```
- Seq patterns, F#'s spelling on seqs: `[]`, `x :: rest` (right-assoc
  chains), `[a; b]` fixed arity; element positions nest full
  patterns. `[]` + an irrefutable cons is a COMPLETE match; fixed
  arity never completes alone (add `_`). The match probes a bounded
  prefix ONCE (memoized): effects run once total, `rest` continues
  the same enumeration, infinite seqs are safe. Refutable → match
  only, never `let`. A bare parameter is a fine scrutinee — the
  pattern types it as a seq.

```weir
let first =
    match $(printf 'a\nb\nc') with
    | [] -> "none"
    | x :: rest -> $"{x}+{rest |> Seq.length}"

print first
```
- `Seq.last`, `Seq.rev`, `Seq.sort`/`sortDescending`, `Seq.countBy`
  and `Seq.groupBy` FORCE the whole source. `Option.orElse fallback
  opt` stays in Option (`defaultValue` unwraps); `Option.bind f opt`
  chains an Option-returning step. `Path.newTempDir ()` creates a
  directory that is yours to remove — `within tmp d` is the scoped
  spelling.
- Filesystem: `File.copy`/`move` take (src, dst) and REFUSE an
  existing destination; `File.exists` is false for a directory
  (`Dir.exists`); `Dir.create` is idempotent and makes parents;
  `Dir.delete` is empty-only, `Dir.deleteAll` RECURSIVE; `Dir.list`
  gives full paths, sorted. `File.write p lines` writes lines (each
  newline-ended), `File.writeText p s` the exact string; `File.append`
  and `appendText` are the appending twins. Every failure names its
  path.
- `Seq.freeze` materializes (consume to completion, eager in-memory;
  STRICT — not for infinite seqs). When to force: REUSE (a
  command-backed seq re-runs its process per enumeration — force
  once, consume twice; `weir check` WARNS on the second pull of an
  unforced command-backed binding, indirect pulls included;
  the REPL echo of such a `let` never runs it)
  and TIMING (a lazy `ls`/`Path.glob`/command
  re-runs on each read, so files created after the `let` show up;
  only an enclosing `within cd`/`within env` is captured where it was
  WRITTEN — outside any `within` it runs in the cwd/env current at the
  read; force pins the data NOW). The
  non-customer: a SPLAT (`$@xs`) forces at spawn by necessity.
- Concatenation is `Seq.append` (lazy; piped spelling puts the TAIL
  in the pipe: `tail |> Seq.append head`).
- The wider Seq surface is in the inventory, lazy unless its doc
  says otherwise. Against priors: `collect` is flatMap, `where` is
  filter (`Seq.filter` teaches it), `indexed |> map` is mapi,
  `chunkBySize` batches, `splitWhen pred` cuts blocks at marker
  elements (blank-line-separated text), `except` takes the exclusions
  first, `initInfinite f` is the one infinite source. `Seq.groupBy`
  and `countBy` yield `(key, items)`/`(key, count)` PAIRS that feed
  `Map.ofPairs`. `Seq.sum`/`Seq.average` take int, float, Duration or
  Size elements (no `Float.sum`); `max`/`min`/`maxBy`/`minBy` raise
  on empty.
- An OPERATOR can be a value, UNAPPLIED only: `Seq.reduce (+)`,
  `Seq.fold (+) 0`. Admitted: `+ - * / % > < >= <= == <>`. Partial
  application refuses, except `(==)` and `(<>)`: `Seq.where ((<>)
  0)`.
- Match-or-skip over a stream is `Seq.choose` (lazy):
  the arm returns `Some out` or `None`, never a sentinel `""` to
  filter later. The natural pair with the `Regex` pattern:

```weir
let refs = ["sha1 refs/a"; "junk"; "sha2 refs/b"]
refs
    |> Seq.choose (function | Regex @"(\w+) refs" s -> Some s | _ -> None)
    |> Seq.iter print
```
- Lambdas take multiple params: `fun acc x -> ...` (the `let f a b`
  param set). A `(fun ... ->` dangling at line end opens a BODY BLOCK
  closed by its own `)`: ordinary block rules inside, the `)` attached
  to the last body line or alone on its own line. Inside a record or
  list literal a BARE `fun … ->` field dangling at line end takes a
  statement body on the deeper lines below.

```weir
["r1"; "r2"]
    |> Seq.iter (fun r ->
        let tag = $"repo-{r}"
        echo fetching $tag
        print $"done {r}")
```

- `if c then a else b` is an expression; `else` is mandatory unless the
  then-branch is unit (`if ok then print "yes"` is a valid statement).
  `elif` chains as in F# (`if / elif / elif / else`) — pure spelling
  for `else if`.
- `match` supports `| true ->` / `| false ->`, `when` guards,
  or-patterns `| "a" | "b" ->` / `| Debug | Info ->`
  (one arm per alternative sharing the guard and body; v1 alternatives
  bind no names — split a binding one into separate arms; at most 64
  alternatives per arm — past that, `| x when Seq.contains x values ->`), and
  constructor patterns. **A non-exhaustive match is a hard error**, and
  guarded arms don't count as coverage — always include an unguarded
  catch-all or cover every case. The dual is also a hard error: an
  unguarded catch-all with arms below it (a lowercase name like
  `| clean ->` BINDS — a typo'd constructor swallows the match).
  A constructor pattern TYPES an unresolved scrutinee from its union:
  `let f x = match x with | Some n -> …
  | None -> …` checks with no annotation, nested payloads included;
  a case name two unions share stays a check error.
  An arm body takes BARE COMMANDS — the
  case-runner idiom, no sigil: `| "build" -> sh -c "make"`. In
  statement position each arm streams; a value-position match (a `let`
  RHS) captures the last arm's chain as `seq<string>`. The chain ends
  at the next `| <pattern> ->`, so argv spelling `| x ->` needs
  quoting to stay an argument (a lone `x ->` is fine).
- `let x = e in body` inline; in multi-line scripts an indented `let`
  line closes at the next line of the same indent (F# light syntax).
- String/seq ops are data-last for piping: `Seq.where (Str.contains "err")`.
- Width and repetition are members: `Str.padLeft w s`/`Str.padRight w
  s` (to a total width, in code points; `Str.width` is terminal
  columns) and `Str.replicate n s`.
- `>>` composes functions, left to right (`Seq.map (Str.trim >> Str.toLower)`).
  There is no `<<` and no `<|`: both are teaching
  errors naming the forward spelling (`f << g` is `g >> f`; `f <| x` is
  `f (x)` or `x |> f`).
  `|>` and `>>` SHARE precedence (F#'s rule): `xs |> f >> g` is
  `(xs |> f) >> g` — parenthesize the composition, `xs |> (f >> g)`.
  A non-function left of `>>` is a type error with a File.append hint
  (bash-append muscle memory).
- Interpolation `$"text {expr}"`; `{{ }}` escape braces. No `printfn`,
  no `sprintf`, no `%d` (the checker will suggest `print`).

```weir
type Verdict =
    | Pass of int
    | Fail

let double n = n * 2

let grade =
    let doubled = [1; 2; 3] |> Seq.map double |> Seq.sum
    if doubled > 10 then Pass doubled else Fail

let label =
    match grade with
    | Pass n when n > 100 -> "outstanding"
    | Pass n -> $"pass ({n})"
    | Fail -> "fail"

print label
print (if 1 == 1 then "eq" else "ne")
```

```weir-error
// non-exhaustive: missing false — hard error, not a warning
let x = match 1 == 1 with | true -> 1
print $"{x}"
```

```weir
// the Regex pattern: raw literal, arity-typed binder
let ver = match "v2 ready" with | Regex @"v(\d+)" v -> v | _ -> "0"
print ver
```

```weir
// the exit-code idioms: succeeds is exitCode == 0 EXACTLY — grep's
// no-match (1) is FALSE here; reach for | complete when codes are data
let found = grep -c NOPE_XYZ /etc/hostname | succeeds
let detail = grep -c NOPE_XYZ /etc/hostname | complete
print (if found then "?" else $"no match is false; code {detail.exitCode}")
// r.ok is the same law as a field: exitCode == 0
let r = sh -c "exit 3" | complete
if r.ok then print "clean" else print $"failed with {r.exitCode}"
let codeOf { exitCode = c } = c
print (codeOf {| exitCode = 3 |})
```

## Commands and processes

- Interactive TTY tools (fzf-class) work in command pipelines; a user
  cancel (exit 130) RAISES like any nonzero exit.
- A command→command pipe hop is a RAW BYTE PIPE (`gzip -c f | sh -c
  "cat > out"` is byte-identical to bash). Only the chain's ENDS are
  text: a VALUE head feeds stdin as UTF-8 lines, and the tail's
  output becomes `seq<string>` when a value is made (`$()`, reifiers,
  `|>`). A failing stage raises at the LEFTMOST fault.
- A bare STATEMENT command at a tty INHERITS stdout (tools colour,
  editors and pagers work — also in block bodies and at a statement
  chain's tail: `git log | less`). Every VALUE form keeps the pipe:
  `let x = vi f` CAPTURES, so an editor goes in statement position.
- Bareword heads run externals: `git status` works at a statement
  head. Builtins shadow PATH: `ls` is typed rows, `seq<FileRow>` —
  `name`, `kind` (`Regular | Directory | Symlink`), `target`, `bytes`
  (a `Size`), `modified` (an `Instant`), `hidden`, `path` — sorted by
  name, ordinal (uppercase first, never the locale). `name` is for
  matching and display, `path` for handing to `File.*`. Permissions
  are queries: `File.mode p` (`Some "rw-r--r--"`; `None` on Windows),
  `File.isExecutable p`. `^ls` forces the external — use `^` only at
  a real conflict. The builtins with no qualified spelling (`cd`,
  `pwd`, `print`, `printerr`, `show`, `exit`, `fail`, `not`, `fst`,
  `snd`) are RESERVED binder names, params included.

```weir
// range slicing: inclusive, clamping, on seqs and strings
let xs = [10; 20; 30; 40]
xs[1..2] |> Seq.iter print
print "abcdef"[1..3]
```

- Discovery: `ls` gives the cwd's rows, `Dir.stat p` a named
  directory's rows, `Dir.list p` its paths (`seq<string>`), `File.stat
  p` one path's row (a symlink ITSELF; `Path.glob ... |> Seq.map
  File.stat` filters a glob on any row field). `Path.glob
  "src/**/*.fs" : seq<string>` is the typed glob — nothing expands in
  argv, ever: `*` within a segment, `**` across (never through
  symlinked dirs), `?`, `[abc]`; `*` skips dotfiles; a trailing `/`
  matches directories only; sorted per level; no match is the empty
  seq. The pattern is WRITTEN AT THE CALL — a literal or
  `$"{dir}/*.md"`, a hole's value matching as it is;
  `Path.globPattern p` takes a pattern that is data. Relative
  patterns resolve against the cwd at ENUMERATION (`|> Seq.freeze`
  pins the answer before a `cd`).
- Splice values into commands: `$x` is ONE word — a record field
  path too (`$cli.tag`, `$cli.out.dir`, `$@cli.files`, `^$cli.bin`);
  only an identifier extends the path, and bash's
  `$f.bak` on a string is a check error naming `$"{f}.bak"`. `$@xs` (and
  `$@(expr)`) is N words — the argv splat, each `seq<string>` element
  one word, never re-split, never re-joined (no injection either
  way). `$@xs` is to `$x` what `yield!` is to `yield`. `$*xs` (and
  `$*(expr)`) is ONE word: the `seq<string>` joined with `"\n"` (an
  empty seq is one empty word) — `--body $*i.todo`; any other
  separator is `(xs |> Str.join ", ")`. An empty seq
  contributes ZERO words (`git fetch $@qf origin` with `qf = []`
  drops nothing) — the typed replacement for bash's conditional-flag
  idiom. `$@` demands `seq<string>` exactly (a scalar or `seq<int>`
  is a check error naming the fix); it cannot head a command
  (the head is one program — `^$name` is the dynamic spelling)
  or join a word mid-construction
  (`--flag=$@xs` — map the prefix on, or separate args).
- No glob EXPANSION (`Path.glob` is the typed spelling — a
  function, not argv magic), no redirects, no `&&`. `$NAME` with an
  UPPERCASE first letter is the environment variable —
  `echo $HOME` is `echo (Env.need "HOME")`; lowercase is a weir
  splice, and no binder starts uppercase, so the two never meet — the other
  characters pass through as literal argv (`echo a && b` prints
  "a && b", warning with `| and`; `||` refuses, naming `| or`);
  `>`/`>>` WARN with the File spelling
  (redirection is the fenced block below / `File.append`).
  For bash semantics: `sh -c "the bash line"` (a command
  line; streams, completes, pipes like any command). Inside that
  quoted line `$w` is SH's variable, not weir's binding — silently
  empty, not an error; splice weir values by interpolating first
  (`sh -c $"echo got-{w}"`).

```weir
// the redirection idiom — the spelling that failed TWICE in prose
// a function on the right takes |>, never |
within tmp d
    echo redirected |> File.write $"{d}/out.txt"
    File.read $"{d}/out.txt" |> Seq.iter print
```
```weir
// the byte-exact redirect: the file is the last program's
// stdout — no decode, no line law, no added newline
within tmp d
    printf "a\\0b" | into $"{d}/raw.bin"
    printf "c" | into append $"{d}/raw.bin"
    print (File.readBytes $"{d}/raw.bin" |> Bytes.toHex)
    sh -c "printf 'x\ny\n'" | tr a-z A-Z | into $"{d}/up.txt"
    File.read $"{d}/up.txt" |> Seq.iter print
```
```weir
// the exit discipline alone, and a held lock — both release on every
// exit path (the lock even on kill -9: the kernel lets go)
within tmp d
    within lock $"{d}/demo.lock" timeout=10s
        within
            print "guarded work"
        always
            print "teardown, every path"
```
- Nonzero exit RAISES when the stream is forced. A REIFIER is a
  final `|` stage that turns a command's run (or a whole chain's)
  into a value:
  - `cmd | succeeds` — a BOOL, exitCode == 0 EXACTLY (grep's
    no-match is false); the output is discarded.
  - `cmd | complete` — a `Completed` record `{ ok; exitCode; stdout;
    stderr; elapsed }`, never raises: for tools whose nonzero codes
    and output are both data.
  - `cmd | exitCode` — STREAMS and gives the code as int, never
    raises; bind it or match it.
  - `cmd | orFail "msg"` — STREAMS and raises `msg (exit N)` on
    nonzero: the assert idiom, a legal statement.
  - `cmd | line` — the single trimmed line of stdout as a `string`
    (`git rev-parse HEAD | line`); raises on nonzero or on 0 or 2+
    lines. `cmd | text` — the whole stdout as ONE string.
  - `cmd | bytes` — stdout as `Bytes`, exactly as written.
  - `cmd | into path` — the FILE SINK, a shell's `>`: bytes exactly as
    produced, any size (`curl -s $url | into "a.bin"`); `| into append
    path` is `>>`. Unit; the path is one atom; refused in `plan`.
  - `cmd | exec` — REPLACES the weir process (execve; the container
    entrypoint spelling); never returns; a check error inside any
    `within` scope.

  All compose with a value head's stdin and the env sigil (`$e(cmd |
  line)`); a COMPUTED argv splats in (`git commit-tree $@argv |
  complete`). An `if`/`elif` CONDITION takes the chain inline: `if
  test -f $p | succeeds then` (`then` ends the argv only there). A
  weir VALUE goes to a file with `|> File.write` (lines),
  `File.writeText` (exact string) or `File.writeBytes`. RECEIPTS ARE
  READ-ONLY: `Completed`, `FileRow` and `HttpResponse` are minted by
  the runtime — a literal or `{ r with … }` is a check error; a
  function over their fields is row-typed, so a test passes an
  anonymous record (`{| exitCode = 3 |}`). `print ()` is silent. See
  docs/reference/commands.md.
- Command chaining: `cmd | and <rest>` / `cmd | or <rest>` are bash's
  `&&`/`||`. Both STREAM and yield unit; the RHS is a full command
  line, so they chain (`a | and b | and c`) and `cd` is a legal
  operand (`mkdir d | and cd d`). MIXING `and` and `or` in one chain
  is an error — write `if a | succeeds then b else c`. Neither
  follows a reifier or a weir value.

```weir
sh -c "exit 1" | or echo "fell back"
echo built | and echo linked
```
- Capture is IN MEMORY (`| complete`, `$()`, `Seq.freeze`): for
  gigabyte or endless output STREAM it (`|> Seq.iter`, `| into`); a
  single capture past ~2 GiB is a located error, never a truncation.
- Typed output: `... |> from json T` needs `type T = { field: ty; ...
  }` declared first — OR the shape written inline: `from json {| ip:
  string |}` (`seq<{| ... |}>` for a top-level array). Use the
  anonymous form to read a FOREIGN shape once; declare a type for
  your own data. The shape NESTS anywhere a type is written (`{| a:
  {| b: int |} |}`). The LITERAL writes the same shape: `{| key = k;
  n = 3 |}` (no punning `{| key |}`, no empty `{||}`). EXTENSION is
  `{| r with f = v |}`: a NEW anonymous record holding every field of
  `r` plus the named ones (`r`'s type must be known there — a typed
  lambda parameter is, an unpinned `let f r =` is not). The
  plain-brace `{ r with n = 4 }` never adds a field.

```weir
let x = ["{\"a\": {\"b\": 1}}"] |> from json {| a: {| b: int |} |}
print x.a.b
```


```weir
// the write-side mirror: a one-off object needs no declaration
let key = "xxxx-111"
{| key = key; n = 3 |} |> to json |> Seq.iter print
```

```weir
// a reserved word is an ordinary wire key — the field carries it
type Blob = {
    [<Wire "type">]
    kind: string
}
let b = ["{\"type\": \"user\"}"] |> from json Blob
print b.kind
b |> to json |> Seq.iter print
```
- `from json T` reads ONE DOCUMENT -> `T` (any number of lines);
  `from json seq<T>` a top-level ARRAY -> `seq<T>`; `from jsonl T` one
  document per element -> `seq<T>` (NDJSON). The DECLARED type
  decides — nothing sniffs the input. Writing mirrors it: `value |>
  to json` writes ONE minified document (a seq is an array); `xs |>
  to jsonl` one per element, lazily.
- A TAGGED UNION crosses the wire: `[<Tag "kind">]` on a union
  declaration names its string discriminator field. Reading peeks the
  tag and picks the case (the tag sits AMONG the payload's fields);
  each case carries a declared RECORD or nothing; `[<Wire "v">]` on a
  case overrides its tag value; ONE `[<Other>]` case (`of string`
  receives the raw tag) makes the union open-world — without it an
  unmatched tag errors. Writers put the tag first. `from jsonl KDoc`
  dispatches mixed NDJSON, `from yaml stream KDoc` a k8s file. An
  untagged union is refused.

```weir
type DeploySpec = { replicas: int }

[<Tag "kind">]
type KDoc =
    | Deploy of DeploySpec
    | Ping
    | [<Other>] Unknown of string

["{\"kind\":\"Deploy\",\"replicas\":3}"; "{\"kind\":\"Ping\"}"; "{\"kind\":\"CronJob\"}"]
    |> from jsonl KDoc
    |> Seq.iter (fun d ->
        match d with
        | Deploy s -> print $"deploy x{s.replicas}"
        | Ping -> print "ping"
        | Unknown k -> print $"skip {k}")

Deploy { replicas = 2 } |> to json |> Seq.iter print
```

- The field law is RECURSIVE: a field is a scalar (`int`, `float`,
  `string`, `bool`, `Uuid`), an `Option` of an admitted type, a
  record of admitted fields, a `seq` of one, a `seq<string * T>`
  mapping (an object whose keys are DATA — k8s `labels`; pairs in
  document order), a `Map<string, T>`, or an opaque `DNode` (any
  subtree, read whole and written back). An `Option` field reads a
  missing key OR `null` as `None`; a missing or `null` seq, mapping
  or Map reads EMPTY; any other required field that is missing or
  `null` errors. A refusal names the line and the field path
  (`from json: line 4: inner.n: …`). `to json` OMITS a `None`
  field. `Duration`/`Size`/`Instant` fields need their encoding
  attribute. A self-referential record is refused.
- `Map<K, V>` takes any key with equality (not float, seq, function
  or Map); at the WIRE keys are strings only (`from json Map<string,
  T>`; yaml takes no Map — use `seq<string * T>`). Surface:
  `Map.ofPairs` (last wins) / `pairs` / `keys` / `values`
  (key-sorted) / `get` (raises) / `tryGet` / `has` / `add` / `remove`
  / `count` — the KEY comes first (`Map.get k m`); no `m[k]`
  indexing; `==` is not defined for maps. See
  docs/reference/types.md#map.

```weir
type Level = Error | Warn | Info
let hits = [Warn; Info; Warn; Error] |> Seq.countBy id |> Map.ofPairs
hits |> Map.pairs |> Seq.iter (fun (l, n) -> print $"{l}={n}")
print $"{Map.ofPairs [((2, "b"), 1); ((1, "z"), 2)] |> Map.keys}"
```

- YAML: `from yaml T` reads ONE document -> `T`; `from yaml seq<T>`
  one top-level sequence; `from yaml stream T` a `---` STREAM, each
  document as T -> `seq<T>`. The field law is JSON's, minus `Map`.
  `value |> to yaml` writes one document, `xs |> to yaml stream` one
  per element; record fields render in declaration order; a `DNode`
  (`DMap [("k", DStr "v")]`) renders directly. THE SUBSET: bool is
  exactly true/false; `null`/`~`/empty is `None`; a leading-zero
  number (`0644`) refuses into an `int`; indentation is spaces;
  literal block scalars `|`/`|-` read; anchors, populated flow
  collections (`{a: 1}`, `[1, 2]`) and folded `>` scalars REJECT. See
  docs/reference/adapters.md#yaml.
- A `yaml` BLOCK is a checked template: `let d = yaml` + an indented
  YAML block (the marker on the binding line; `yaml` as a command
  ARGUMENT stays argv — `kubectl get po -o yaml`). `$name`/`$(expr)`
  splice VALUES (never text — no injection is possible); a QUOTED key
  or value is literal text (`"$x": …`, `v: '$x'` keep the `$`); a
  `None` splice omits its entry, and `for (k, v) in pairs` under a
  mapping yields dynamic keys (under a sequence, items). `yaml
  schema=<name>` on the marker line validates the block against
  `.weir/schemas/<name>.json` at CHECK time (add one with `weir schema
  add <url> --as <name>`; structural errors like a misspelled field
  are check errors with did-you-mean; splices check by TYPE). A `key:
  |` block scalar's content is LITERAL — `$VAR` and `for` lines inside
  it are bytes; templated content interpolates upstream and splices
  as a whole value. Paste a manifest, replace values with `$`.
- `yaml patch` edits YAML you did not fully declare: `Yaml.parse`
  reads ONE document into a `DNode` (undeclared keys kept), and
  `Yaml.merge` applies a `yaml patch` block whose STRUCTURE is the
  address: maps upsert recursively; a seq appends-if-absent, or
  upserts by the marker line's `by=<key>`; scalars replace; the `$-`
  TOMBSTONE removes. The file round-trip: `File.read f |> Yaml.parse
  |> Yaml.merge p |> to yaml |> File.write f`. See
  docs/reference/adapters.md, "Editing YAML".
- Drafting types: `Json.inferShape`/`Yaml.inferShape`/
  `Table.inferShape : seq<string> -> string` return declaration TEXT
  drafted from a sample (a draft you edit — check never infers from
  data). A published JSON Schema becomes types with `weir schema add
  <url> --as <name>` then `weir schema types <name>` (`import
  "weir:<name>" as X`); docs/tooling.md, "Types from a schema".
- REPL-ONLY surface — never in a script or `-e`: bare member names,
  the directives `#infer`, `#save`, `#alias`, `#help`, `#find`,
  `#history`, `#keys`, `#echo`, `#types`, `#quit`, and `from … as
  <Name>`. See docs/repl.md.

```weir
let doc = <<<
    replicas: 1
    labels:
        app: web
        tier: x
|> Yaml.parse
let p = yaml patch
    replicas: 3
    labels:
        tier: $-
doc |> Yaml.merge p |> to yaml |> Seq.iter print
```
- `node |> from node T` reads ONE `DNode` (built, or from
  `Yaml.parse`) into a record or tagged union by the YAML field law;
  errors name the field path. Many: `nodes |> Seq.map (from node T)`.
  A `DStr` never fits `int`/`bool`; `Yaml.plain "80"` is untyped text.
- TOML is a READ-ONLY typed boundary: `from toml T` reads one
  document into a record or tagged union by the YAML field law;
  arrays of tables (`[[bin]]`) are `seq<record>`; a `string` field
  takes a TOML string only; a date/time reads as text or `[<Iso8601>]
  Instant`. No `to toml`.
- XML is a READ-ONLY typed boundary: `from xml T` reads one document
  (a `.csproj`). The root element is the top record; a field matches
  a CHILD ELEMENT by local name (a default `xmlns` is stripped);
  `[<Attr>]`/`[<Attr "Include">]` reads an ATTRIBUTE; `[<Elem
  "ProjectReference">]` names the REPEATED child a `seq< >` field
  reads. Every leaf is TEXT — a field is `string`, `Option<string>`,
  a record, or a `seq` of those; convert numbers yourself
  (`Str.toInt`). `File.readBytes p |> from xml T` decodes by BOM or
  the declared encoding. No `to xml`. See
  docs/reference/adapters.md#xml.

```weir
type Ref  = { [<Attr>] Include: string }
type Proj = { [<Elem "ProjectReference">] refs: seq<Ref> }
let refs =
    ["<Project><ProjectReference Include=\"../Core/Core.csproj\" /></Project>"]
    |> from xml Proj
    |> _.refs
refs |> Seq.iter (fun r -> print r.Include)
```
- CSV is a typed boundary both ways: `File.read "orders.csv" |> from
  csv Order` reads RFC 4180 records into `seq<T>`; `rows |> to csv`
  writes them back, lazily. COMMA only; the first record is the
  HEADER, required. A field reads the column whose normalized name
  matches (`orderId` reads `Order ID`); `[<Wire "HEADER">]` matches
  verbatim. Cells are `string`/`int`/`float`/`bool`/`Uuid`/`Secret`,
  an `Option` of one (an EMPTY cell is None), or a validated type
  over one; `Instant`/`Duration`/`Size` need their wire attribute;
  records, seqs and unions are refused at check. A column no field
  names is ignored; a field with no column must be an Option. Nothing
  is guessed: a wrong cell count or an unparseable cell raises naming
  line and column. See docs/reference/adapters.md#csv.

```weir
type Order = { orderId: int; customer: string; qty: int; note: Option<string> }
let orders = ["Order ID,customer,qty,note"; "1,\"Smith, J.\",3,rush"; "2,Lee,10,"] |> from csv Order
orders |> Seq.iter (fun o -> print $"{o.orderId} {o.customer} {o.qty} {o.note}")
orders |> Seq.where (fun o -> o.qty > 5) |> to csv |> Seq.iter print
```
- ALIGNED TABLES are a read-only typed boundary: `kubectl get po |>
  from table Pod` reads one header row and aligned data rows into
  `seq<T>`. Columns slice at HEADER OFFSETS (a spaced value survives;
  a header boundary is 2+ spaces, so `CONTAINER ID` is one column); a
  row whose text runs across a column start (right-aligned `df`/`ps`)
  is REFUSED. A field matches its header by normalized name
  (`podTemplateHash` reads `POD-TEMPLATE-HASH`), or `[<Wire
  "HEADER">]`. Cells are `string`/`int`/`float`/`bool`; an `Option`
  field reads an empty cell or `<none>` as None. No `to table` for
  data (`Table.render` aligns records for display). See
  docs/reference/adapters.md#aligned-tables.

```weir
type Pod = { name: string; status: string; restarts: int; node: Option<string> }
let pods =
    [ "NAME    STATUS    RESTARTS   NODE"
      "web-1   Running   0          k3d-a"
      "db-0    Pending   3          <none>" ]
    |> from table Pod
pods |> Seq.where (fun p -> p.restarts > 0) |> Seq.iter (fun p -> print p.name)
print $"{pods |> Seq.head |> _.node}"
```
- `<<<` heredoc blocks: a line-end `<<<` opens the PLAIN multiline
  literal — every byte of the indented block below is content (`$`,
  `{` and `//` included; indentation relative to the first line,
  SPACES only), and the value is `seq<string>`, one element per line.
  `$<<<` is the interpolated twin (`{expr}` holes, `{{`/`}}` literal
  braces, `$` still a byte). `$$<<<` is the SPLICE twin for
  brace-heavy text: `$name`/`${expr}` substitute, `$$` is a literal
  `$`, braces are literal. The marker ends the head line — `let x =
  <<<`, `then <<<`, `| pat -> <<<`. A block is never a trailing
  ARGUMENT (`File.write p <<<` is an error): start with the block and
  pipe it on its closing line, `|> File.write p`, at or left of the
  head line's indent. The `yaml` block behaves the same.

```weir
["a"; "b"] |> Seq.iter print
let n = <<<
    one
    two
|> Seq.length
print $"{n}"
```

```weir
let region = "eu-1"
let conf = $<<<
    endpoint {region}.example.com
    retries {2 + 1}
    literal $HOME and {{braces}}

conf |> Seq.iter print
```

- Commands are ordinary statements inside any block (`if clean then`
  + indented `git checkout main` / `git pull` lines; a match arm
  body too), ONE command per line — `;` is argv there. An
  `else`/`elif` ends a then-body's command (`if ok then git pull
  else git fetch`); quote `"else"` to pass the word.
- Modules & imports: a file that starts with `module` (or `module
  Name`) is a MODULE — importable, declaration-only (`type`/`let`),
  not runnable; a `let` that RUNS a command at import is refused
  (wrap it in a function). Import with `import "./lib/x.weir"` (a
  literal path, relative to the importing file) or `import
  "./lib/x.weir" as X`; the alias defaults to the module's declared
  name. Access is ALWAYS qualified: `X.helper`, `X.Ctx`. THE EXPORT
  RULE: `pub let` exports a member, and it annotates EVERY parameter and
  its result: `pub let helper (n: int) : int = …` (a value: `pub let
  v : string = …`; a missing annotation is an error naming it; its `///`
  sits directly above it). A member without `pub` is module-PRIVATE
  (importing one errors, naming the `pub let` to write). There is NO
  signature line: `let helper : int -> int` with no `=` is an error.
  A type exports with `pub type T = …`; a plain `type` is private. A
  file named `*.test.weir` sees ALL of a module it imports by path.
  SCRIPTS refuse `pub`. An imported type is `X.Ty` in ANY type position —
  the adapter slot (`from json X.Cfg`), `Args.load`, the literal
  `X.Cfg { … }` — and its bare name works while ONE import declares
  it. Imported union cases match bare or qualified (`| X.Case v ->`).
  Imports are transitive; a shared module is checked once and its
  body runs once; resolution is check-time. See
  docs/reference/modules.md.

```weir
// a module: the pub let exports, the plain let is private
[
    "module Msig"
    "pub type Verdict = Good of int | Bad"
    ""
    "let raw n = n + 1"
    ""
    "/// grade a score"
    "pub let grade (n: int) : Verdict = if raw n > 61 then Good n else Bad"
] |> File.write "msig-lib.weir"
```

```weir
import "./msig-lib.weir" as M

match M.grade 90 with
| Good n -> print $"good {n}"
| Bad -> print "bad"
```

```weir-error
// no pub = module-private; the error names the pub let to write
import "./msig-lib.weir" as M
print (show (M.raw 1))
```

- The capture sigil works ANYWHERE in expressions: `$(git branch)`
  is the output (`seq<string>`) where a bare command would not parse
  — paren interiors, arguments, a `for` source. Its interior is an
  ordinary command chain (splices, pipes, reifiers).
- A `let` RHS takes a bare command line in every STATEMENT context
  (top level, function bodies, if/for/match/within/lambda blocks):
  `let files = git ls-files` binds `seq<string>`, `let r = git status
  | complete` the record. Externals only — a builtin stays a function
  there. On a single-line `let ... in` the bareword `in` ends the
  argv (quote `"in"` to pass it); on any other command line `in` is
  an argv word.
- Tuples: `(a, b)` literals, `int * string` types, `| (x, y) ->`
  patterns. Coverage composes per component (`(true, _)`/`(false,
  _)` complete a match). Destructure ANYWHERE irrefutable: `let x, y
  = pair`, `fun (k, v) -> ...` (parens required on params). A
  SINGLE-case union's constructor is irrefutable too (`let un (W x) =
  x`). `fst`/`snd` project PAIRS only. `Seq.pairwise`, `Seq.zip`.
- Irrefutable RECORD patterns destructure at every binding position
  — `let { names = n } = c`, params (bare), lambdas, match arms,
  `for` binders — with PARTIAL field mention. A param destructuring
  types by ROW: it accepts ANY record carrying the fields. No
  punning (`{ names }`), no `{| |}` pattern form (anonymous shapes
  use the same braces). In a `match`, field patterns may be REFUTABLE
  (`{ state = "up" }`, `{ items = h :: t }`) — such an arm never
  completes the match. See docs/reference/patterns.md.

```weir
// one destructuring serves ANY record carrying the field — the row
type Crew = { names: string; size: int }
type Fleet = { names: string; flag: bool }
let label { names = n } = n
let { names = c; size = k } = { names = "kestrel"; size = 3 }
print (label { names = c; size = k } + label { names = "gull"; flag = true })
for { names = n } in [{ names = "a"; size = 1 }] do print n
```

- Paths: `Path.extension` (keeps the dot), `Path.fileName`,
  `Path.stem`, `Path.dir`, `Path.combine dir name` — System.IO
  semantics: an ABSOLUTE second arg WINS and `..` is not normalized.
  **`Path.under base name` is the confining join**: it normalizes,
  then RAISES unless the result is inside `base` (textual — a symlink
  is not followed). **combine for paths you control, under for paths
  you do not.** `Path.normalize` collapses `..`/`.` lexically.
  `Path.isName s` checks one file NAME valid on Linux, macOS and
  Windows; `Path.toName s` makes one from any text.
- Iterate with `weir check file.weir` (all errors, located, coded) or
  `weir check --json file.weir` (structured: file/line/col/code/
  severity) BEFORE running — no evaluation happens, by construction.
  check WARNS on commands missing from PATH (cmd-not-found, exit 0)
  where run ERRORS — scripts for uninstalled tools stay editable. A head
  only a program can be named warns the same way whether or not it is
  installed (`python3.12 -V`, `g++ -c x.c`). A path
  head (`./gen.sh`) that does not exist yet warns the same way;
  to run a script the same run creates, bind the
  path (`let tool = "./gen.sh"` then `^$tool`).
  Stranded-script reports should cite the error codes.
- Casing law: binding names start LOWERCASE (`let foo`, `fun x ->`);
  uppercase is types/modules/constructors. Record fields keep their
  names: `let level = cfg.LOG_LEVEL`. No tuple ordering (a tuple sort
  key refuses) — a record with `[<Ord n>]`. Prefix minus follows F#'s
  adjacency rule: `f -1` passes -1 as the ARGUMENT, `x - 1` and
  `x-1` subtract (with `x` bound), `-f x` is `-(f x)`.
- Element access: `xs[0]` (raises out of range; = `Seq.item 0 xs`;
  `f [0]` WITH a space applies a list) / `Seq.tryItem`; `_[0]` is
  `fun x -> x[0]`; `xs.[i]` is refused. Slicing `xs[a..b]` is
  INCLUSIVE both ends and CLAMPING (never a raise), on strings, seqs
  and Bytes, with open ends `xs[..b]`/`xs[a..]`. From the end is
  `^n`: `xs[^1]` the last element, `xs[..^2]` all but the last (a
  from-end seq slice forces the sequence). String positions and
  widths count Unicode code points; `Str.sub start len` is the
  offset-and-length form.
- Membership: `Seq.contains x xs`, `Seq.exists`/`Seq.forall`.
  Whole-seq comparison is `Seq.equal xs ys` — `==` is undefined for
  seqs. Dedupe is `Seq.distinct` (first occurrence wins).
- Argv: `Args.load T` (script-only) — the typed front door. Three
  shapes: a RECORD of flags (`bool` = presence; `string`/`int` and
  the other scalars = required valued; `Option<T>` = optional valued;
  `Option<Enum>` = a 0-arity case's name, any letter case); a UNION
  of record-payload cases = subcommands (the first token matches the
  lowercased case name); or a record CONTAINING exactly one
  union-typed field — its scalar siblings are global flags recognized
  anywhere on the line, the union field is the subcommand slot.
  Field names derive kebab flags (`dryRun` → `--dry-run`) and
  unambiguous first-letter shorts (`[<Short "C">]` overrides,
  `[<NoShort>]` suppresses, `-h` is help); `--out x`, `--out=x` and
  bundles (`-vq`) all read. `[<Default v>]` (a literal) fills an
  absent flag and the field stays non-Option; `[<Default true>]` on a
  bool mints the `--no-x` twin; a computed default keeps Option +
  code. STRICT: unknown flags (did-you-mean), unexpected arguments,
  repeats and missing requireds are collected into ONE usage error
  for the script's USER (exit 2, no weir location). `--help` prints
  derived usage with each field's `///` first line (a case's `///` is
  its subcommand's description, the type's own the program's), exit
  0; `tool <case> --help` scopes it. Load FIRST: an effect above the
  first `Args.load`/`Env.load` would run on `--help` too (a check
  warning). ONE OPERAND: at most one field is `[<Positional>]`, and
  its TYPE is its arity — `T` exactly one, `Option<T>` zero or one,
  `seq<T>` zero or more; `--` ends the flags; with subcommands it
  lives in a case's payload record. Two ordered operands (`cp src
  dst`) are flags (`--from`/`--to`). A small script may write the
  record INLINE: `Args.load {| verbose: bool; out: Option<string>
  |}` (an anonymous type takes NO attributes). The untyped floor:
  `Args.flag "--clean" "-c"`, `Args.value "--out"`. See
  docs/reference/boundaries.md.

```weir
type Cli = {
    [<Short "C">]
    /// clean first
    clean: bool
    port: Option<int>
}
let cli = Args.load Cli
print $"{cli.clean} {cli.port}"
```

```weir
type Cli = { [<Positional>] files: seq<string>; verbose: bool }
let cli = Args.load Cli
print $"{cli.files |> Seq.length} {cli.verbose}"
```

- Environment: `Env.get "NAME"` (Option<string>), `Env.need "NAME"`
  (string — raises `Env.need: NAME is not set`), `Env.getOr "NAME"
  "default"`; a set-but-EMPTY var is set. Typed config is `Env.load
  Config` — `type Config = { PORT: int; DEBUG: bool; TOKEN:
  Option<string> }`: field names are the variable names VERBATIM
  (unless `[<Wire "NAME">]`), fields are scalars, 0-arity enums
  (matched case-insensitively) and Options of these, bool is exactly
  true/false, and every missing or bad field is reported in ONE
  error. `[<Default v>]` fills an absent var. The type may be INLINE:
  `Env.load {| TOKEN: string; CI: Option<string> |}` (no attributes
  on an anonymous type). `Env.vars` lists everything.
- `$NAME` — the name's FIRST LETTER UPPERCASE — is `Env.need "NAME"`,
  in argv (`echo $HOME`, `FOO=$HOME cmd`, `^$EDITOR f`) and as an
  expression (`let h = $HOME`, `$"{$HOME}/bin"`): unset RAISES, never
  an empty argument. One whole word like any splice (`$HOME/bin`
  refuses); no default form (`Env.getOr`); a lowercase-named variable
  is `Env.need "http_proxy"`. Inside a `$$<<<` or yaml block `$name`
  is a binding only (the variable there is `${$HOME}`).

```weir
let home = Env.need "HOME"
print $"{home == $HOME} {$"{$HOME}/bin" == $"{home}/bin"}"
echo $HOME |> Seq.length |> show |> print
let port = Env.getOr "WEIR_SKILL_PORT_ZZ" "8080"
let env = Env.load {| HOME: string; WEIR_SKILL_CI_ZZ: Option<string> |}
print $"{home == env.HOME} {port} {env.WEIR_SKILL_CI_ZZ}"
```

- Every command head is a LITERAL program name resolved at check
  time, OR a `^$`-spliced VALUE head: `^$tool arg` (or `^$cli.bin
  arg`) runs the program the string names, resolved at RUN; a missing
  program is a located run error. The value is ONE program, never
  re-lexed, and must be a string (`let tool = cmd | line`, then
  `^$tool`). It composes with pipes, `$()`, reifiers and env sigils
  like a literal head. For a program in EXPRESSION position, capture
  with `$(git status)` or a reifier. To swap between two known tools,
  branch the whole command line: `if hot then rg pat else grep pat`.

```weir
let tool = "printf"
^$tool one-arg
let r = ^$tool reified | complete
print $"exit={r.exitCode}"
```

- `xs | prog args` pipes a weir `seq<string>` into an external
  command's STDIN (stdout streams back as `seq<string>`): `snips |
  sha256sum`. An EXTERNAL head after `|` is the pipe; a function on
  the right takes `|>`. Reifiers compose on the tail (`files | grep
  -c foo | complete`), and after a whole chain (`git log | head -1 |
  line`): the code is the LEFTMOST failing stage's; a stage killed by
  SIGPIPE because its downstream stopped reading is not a failure.
- One-command env, bash-style: `EDITOR=nano git commit` — `NAME=value`
  words BEFORE the head (value = one word, quoted, `$x` or `$"…"`);
  each pipeline stage takes its own. Unlike bash the prefix covers
  its command's OWN WORDS: `FOO=1 echo $FOO` prints `1`. A lone
  `FOO=1` is an error (no shell variables — `let` binds). The same
  words scope a BLOCK: `within env A=1 B=$x` + an indented body (or
  `within env e` for a bound `seq<EnvVar>`); inside it weir's own
  reads (`Env.get`, `Env.load`, a typed `~`) see the overlay and
  command heads resolve on its `PATH`.
- The env capture sigil `$e(...)` (ident GLUED to the paren) injects
  the env `e` into every spawn in the captured chain. `Env.fromFile
  "x.env"` loads the dotenv SUBSET (KEY=VALUE, optional quotes, `#`
  comments — no `export`, no `$VAR`); `Env.ofPairs [("K", "v")]`
  builds one. Bind once (`let e = Env.fromFile p`), then `within env
  e` around the commands, or `$e(az ...)` to capture.
- Multi-line record literals separate fields by newline, F#-style
  (trailing `;` also fine); blank lines inside brackets are
  transparent. Sibling fields/elements align EXACTLY with the first
  one (`{ a = 1` then `  b = 2` under `a`); a copy-and-update aligns
  under its first FIELD, not the source:
  `{ d with host = "x"` then `port = 2 }` under `host`. The closer's
  indentation is free.
- Blocks are offside, F#-style: a line at an `if`/`match`'s OWN indent
  is a sibling (runs after, unconditionally); only deeper lines are
  the body. Guard lines before a block result work:
  `if x == "" then fail "usage"` then the result line at same indent.
- `weir check --can script.weir` reports what a script CAN do before
  anything runs (capability, not behaviour): commands, filesystem
  reads/writes, network, environment, Secret loads, scoped processes.
  `sh -c` and other interpreters are OPAQUE sites (`--strict` exits 2
  on any); `--json` for machines. See docs/GUIDE.md, "What a script
  can do, before it runs".
- A failure as a VALUE: `e |> try` is `Option<'T>` (None if
  evaluating `e` raised), `e |> try result` is `Result<'T, string>`
  (`Ok v` / `Error msg`), `e |> try located` is `Result<'T, Raised>`
  (the message, `at`, `callers`). A FORM after `|>`, not a function:
  it captures EVERYTHING to its left and forces the value inside
  (lazy seqs included — keep what sits under it FINITE). `exit`
  passes through; earlier effects are not undone. Commands keep
  their own spelling: `cmd | complete`.
- The inverse: `e |> orFail` turns a failed VALUE back into a raise
  — `Result<'T, string> |> orFail : 'T`, `Option<'T> |> orFail : 'T`,
  with an optional message atom (`|> orFail "no port"`). After a
  COMMAND it is the reifier `cmd | orFail "msg"` (single pipe).
- THE ERROR STYLE — RAISE INSIDE, DECIDE AT THE EDGE: a function that
  can fail RAISES (it does not return a `Result`); a call that hands
  you a `Result`/`Option` is absorbed with `|> orFail`; the ONE
  caller that handles the failure ends its call with `|> try
  result`. Do not thread steps through `Result.bind`/`Result.map` or
  nested matches. A value in hand is for two cases: EVERY failure,
  not the first (`xs |> Seq.map (fun x -> f x |> try result)`), and
  outcomes the caller tells apart (return a union, `Found |
  Missing`). See docs/reference/errors.md.

```weir
let cfg = Map.ofPairs [("port", "8080")]
let port = Map.tryGet "port" cfg |> orFail "no port" |> Str.tryToInt |> orFail
let host = Map.tryGet "host" cfg |> orFail "no host" |> try result
print $"{port} {host}"
```

- `exit n` exits with code n silently (propagation:
  `if r.exitCode <> 0 then exit (r.exitCode)`); n outside 0..255
  raises (a literal is a check error); `fail "msg"` is
  the message-carrying exit-1. No GENERAL try/finally — cleanup-always
  is SCOPED: resource kinds release on every exit
  (`within tmp/cd/env/proc/lock`, raise included), and a bare
  `within` + `always` carries the exit discipline with no resource
  (see the scopes section). For a fallible middle
  that is neither, make it data with `| complete`, clean up, then
  propagate.

```weir
let files = git ls-files
print $"tracked: {files |> Seq.length}"

let deltas =
    [10; 13; 11]
    |> Seq.pairwise
    |> Seq.map (fun p -> match p with | (a, b) -> $"{b - a}")

deltas |> print

let marker = "skill-doc"
echo tagged $marker (40 + 2)
sh -c "echo via-posix && echo second"

let r = sh -c "exit 3" | complete
print $"exit was {r.exitCode}"

git status --porcelain |> Seq.choose (function | Regex @"^.. (.*)$" path -> Some path | _ -> None)
```

## Diagnostics and exiting

- `fail "reason"` raises: the script stops with a located error and
  exit 1. `if bad then fail $"broken: {n}"` is the checking-script
  idiom. `fail` DIVERGES (`string -> 'a`), so a failing arm sits
  opposite a value arm and the whole takes the value's type; `exit n`
  types the same way.

```weir
let port = match Some 8080 with | Some p -> p | None -> fail "absent"
print port
```
- `printerr` is `print` to stderr (same argument rule) — diagnostics
  there, data on stdout, so `weir script | next` stays clean.
- DEBUGGING: `weir --trace f.weir` (or `WEIR_TRACE=1`) shows each
  command on stderr before it starts. `x |> Debug.peek` shows the
  value on stderr with its `file:line` and hands it on unchanged.
  `Debug.break ()` stops there and opens a prompt over the names in
  scope. `weir check` WARNS at each aid. See docs/GUIDE.md,
  "Debugging".
- `Log.trace/debug/info/warn "msg"` — levelled diagnostics, ALWAYS to
  stderr. `WEIR_LOG=level` selects (`trace|debug|info|warn|off`;
  default `info`); `Log.setLevel Debug` sets it, `Log.level ()` reads
  it. There is NO `Log.error`: unconditional messages are `printerr`,
  stopping is `fail`. Arguments are EAGER — in hot loops use the
  thunk twins, `Log.debugWith (fun () -> expensive)`.
- Operators bind tighter than `|>`: `xs |> Seq.length == 2` is a
  targeted check error; write `(xs |> Seq.length) == 2`.

```weir
printerr "starting up"
print (if ([1; 2] |> Seq.length) == 2 then "ok" else "wrong")
```

```weir-error
// fail halts with exit 1 before this script's later lines matter
fail "deliberate"
print "unreached"
```

## Errors and the fallback protocol

- Read the error: spans are `file:line:col`; hints name the fix
  ("Did you mean ...", module homes, `add an else`).
- If weir structurally cannot do the task (interactive tools, missing
  feature), write bash — and append one line to dev/NOTES-agent.md:
  date | task shape | the gap that forced bash.
- NEVER invent weir syntax. If unsure a feature exists, check this
  file and `weir doc <name>` / `weir doc --find <text>`; if absent
  from both, assume absent, fall back, log. The full
  rejected-vs-pending border with F# is tests/fidelity/divergences.md.

## Surface inventory

The complete member table, kept honest by `ci/skill-surface.sh`: a
shipped member missing from this file fails CI, so "not in the skill
file" MEANS "does not exist". This list is the completeness
contract, not the teaching: a member's signature, edges and example
are `weir doc Module.member`.

- `Args`: `flag` `load` `value`
- `Diff`: `of` — `Diff.of expected actual`: one `-`/`+` pair of lines per difference with its path, none when equal; compares seqs, which `==` refuses
- `Dir`: `copy` `create` `delete` `deleteAll` `exists` `list` `move` `stat`
- `Duration`: `h` `m` `measure` `ms` `parse` `s` `sleep` `toMillis` `toSeconds` `tryParse`
- `Env`: `fromFile` `get` `getOr` `load` `need` `ofPairs` `pair` `vars`
- `File`: `append` `appendText` `copy` `delete` `exists` `isExecutable` `mode` `move` `read` `readBytes` `readBytesAt` `readFrom` `readSecret` `sha1` `sha256` `size` `stat` `write` `writeAtomic` `writeBytes` `writeText` — `write` is in place; `writeAtomic` is the whole-file swap (a reader sees complete old or complete new; the inode changes); `append` is atomic for concurrent appenders
- `Float`: `abs` `near` `ofInt` `parse` `round` `toInt` `tryParse`
- `Instant`: `epochMs` `now` `ofEpochMs` `parse` `parseWith` `tryParse` `tryParseWith`
- `Uuid`: `fromBytes` `instant` `max` `nil` `ns` `parse` `toBytes` `toString` `tryParse` `v4` `v5` `v7` `v7At` `version`
- `Json`: `inferShape`
- `Table`: `inferShape` `render`
- `Yaml`: `parse` `plain` `merge` `inferShape`
- `Graph`: `reach`
- `Frontier`: `fold`
- `Tree`: `fold` `walk`
- `Http`: `defaults` `delete` `expect` `get` `head` `header` `headerAll` `lines` `options` `patch` `post` `put` `query` `send` `stream` `withQuery`
- `Debug`: `break` `peek`
- `Log`: `debug` `debugWith` `info` `infoWith` `level` `setLevel` `trace` `traceWith` `warn` `warnWith`
- `Map`: `add` `count` `get` `has` `keys` `ofPairs` `pairs` `remove` `tryGet` `values`
- `Net`: `portOpen`
- `Reply`: `empty` `events` `header` `html` `json` `lines` `rawJson` `redirect` `text` — a handler's responses, each an `HttpServerResponse`: `Reply.text 200 "ok"`, `Reply.json 200 {| ok = true |}`, `Reply.redirect 302 "/login"`, `resp |> Reply.header "k" "v"`
- `Result`: `bind` `defaultValue` `isOk` `map` `mapError` `toOption` — what `e |> try result` gives (`Ok v` / `Error msg`)
- `Option`: `bind` `defaultValue` `defaultWith` `flatten` `isNone` `isSome` `iter` `map` `orElse` `orElseWith`
- `Path`: `cacheHome` `combine` `configHome` `dir` `extension` `fileName` `glob` `globPattern` `home` `isName` `newTempDir` `normalize` `relativeTo` `stateHome` `stem` `tempRoot` `toName` `under` `which` — `which name : Option<string>` is the full path of the program a command head would run, found as the spawn finds it (a `within env` PATH overlay included); `home`/`configHome`/`stateHome`/`cacheHome` (each `unit -> string`) are home in an EXPRESSION (`File.read $"{Path.home ()}/.bashrc"`); in a COMMAND LINE an unquoted word-leading `~`/`~/…` expands to home at run time (`cat ~/.bashrc`, `~/bin/tool`) — quoted `"~/x"`, `$"…"` and spliced values stay literal, `~user` too. The working directory is `pwd`, a `string` read where it is used; `cd dir` returns the absolute directory it moved to (a bare `cd` statement in a script prints nothing, at top level and in every block — an if/for/function/lambda/`within` body or a match arm; inside a block write its argument as an expression: `cd "/tmp"`, `cd dir`)
- `Poll`: `defaults`
- `Plan`: `apply` `isEmpty` `ops` `preview`
- `Proc`: `pid` `running` `stop` `tail` `wait`
- `Server`: `defaults` `loopback` `any` `port` `running` `streamErrors` — `defaults` is the default `ServerConfig`; `loopback` and `any` are the `ServerBind` values
- `Retry`: `defaults`
- `Secret`: `map` `of` `reveal`
- `Color`: `red` `green` `yellow` `blue` `magenta` `cyan` `gray` `bold` `dim` `underline` `sgr` — each `string -> string`; the escape is emitted only at a terminal with colour on, so piped output stays plain. Nest to combine (`Color.bold (Color.red "!")`)
- `Term`: `width` `title` — `Term.width () : int` (80 when there is no terminal); `Term.title : string -> unit`
- `Self`: `args` `entryPath` `pid` `prompt` `scriptPath` `stdin` — `prompt` works everywhere: it writes its message to stderr and reads one stdin line (raises at end of input); the other five are script-only, absent in the REPL and `-e`
- `Seq`: `append` `average` `choose` `chunkBySize` `collect` `concat` `contains` `countBy` `distinct` `distinctBy` `equal` `except` `exactlyOne` `exists` `find` `fold` `forall` `freeze` `groupBy` `head` `indexed` `initInfinite` `isEmpty` `item` `iter` `last` `length` `map` `max` `maxBy` `min` `minBy` `pairwise` `pfirst` `pfirstWith` `pick` `piter` `piterWith` `pmap` `pmapWith` `range` `reduce` `replicate` `rev` `scan` `skip` `skipWhile` `sort` `sortBy` `sortByDescending` `sortDescending` `splitWhen` `sum` `take` `takeWhile` `tryExactlyOne` `tryFind` `tryHead` `tryItem` `tryLast` `tryPick` `tryReduce` `where` `windowed` `zip`
- `Bytes`: `fromBase64` `fromHex` `hmacSha256` `length` `sha1` `sha256` `sub` `toBase64` `toHex` `tryFromBase64`
- `Size`: `bytes` `parse` `toBytes` `tryParse`
- `Str`: `contains` `endsWith` `fields` `fromBase64` `isEmpty` `isMatch` `join` `length` `nonEmpty` `padLeft` `padRight` `replace` `replicate` `rmatch` `rmatchAll` `rreplace` `rsplit` `rsplitOnce` `sha1` `sha256` `split` `splitOnce` `startsWith` `sub` `toBase64` `toInt` `toLower` `toUpper` `toUtf8` `trim` `trimEnd` `trimStart` `tryFromBase64` `tryFromUtf8` `tryIndexOf` `tryRsplitOnce` `trySplitOnce` `tryToInt` `urlDecode` `urlEncode` `fromUtf8` `width`

Bare builtins and the prelude types (a union lists its cases, the
constructors; a record its fields), kept honest by a unit test against
the checker's own environment — same contract as above:

- bare builtins: `cd` `exit` `fail` `fst` `id` `ls` `not` `print` `printerr` `pwd` `show` `snd`
- type `Auth`: `NoAuth` `Bearer` `Basic`
- type `Completed`: { `ok` `exitCode` `stdout` `stderr` `elapsed` }
- type `EnvVar`: { `name` `value` }
- type `FileKind`: `Regular` `Directory` `Symlink`
- type `LogLevel`: `Trace` `Debug` `Info` `Warn` `Off`
- type `Raised`: { `message` `at` `callers` }
- type `RaisedAt`: { `file` `line` `col` }
- type `FileChunk`: { `lines` `next` }
- type `FileLine`: { `line` `end` }
- type `FileRow`: { `name` `kind` `target` `bytes` `modified` `hidden` `path` }
- type `HttpBody`: `NoBody` `RawJson` `Text` `Lines` `Events` `Form`
- type `HttpMethod`: `Get` `Post` `Put` `Delete` `Patch` `Head` `Options` `Query` `Other`
- type `HttpRequest`: { `method` `url` `auth` `headers` `secretHeaders` `body` `timeout` `insecure` }
- type `HttpResponse`: { `status` `headers` `body` }
- type `HttpStream`: { `status` `headers` `id` }
- type `HttpServerRequest`: { `method` `path` `query` `headers` `body` }
- type `HttpServerResponse`: { `status` `headers` `body` }
- type `Op`: `WriteFile` `WriteFileAtomic` `WriteText` `DeleteFile` `Copy` `Move` `CopyDir` `MoveDir` `MakeDir` `DeleteDir` `DeleteTree` `HttpSend`
- type `Option`: `Some` `None`
- type `Poll`: { `timeout` `interval` }
- type `Repeat`: { `interval` `timeout` }
- type `PromptStatus`: { `ok` `exit` `duration` }
- type `Result`: `Ok` `Error`
- type `Retry`: { `attempts` `delay` `timeout` }
- type `ServerBind`: `ServerBind`
- type `ServerEvent`: { `id` `data` }
- type `ServerConfig`: { `bind` `port` `maxConcurrent` `maxQueued` `bodyTimeout` `maxBody` `handler` }
- type `UuidNamespaces`: { `dns` `url` `oid` `x500` }
- type `DNode`: `DStr` `DInt` `DFloat` `DBool` `DNull` `DSeq` `DMap`
