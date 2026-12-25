# Writing weir scripts (weir is NOT F#, NOT bash, NOT Nushell)

Every fenced `weir` block below is executed against the AOT binary in CI
(`ci/skill-doc.sh`); `weir-error` blocks must FAIL. A line here that
stops being true fails the build.

## Files and running

- Shebang `#!/usr/bin/env weir`; extension `.weir`; run `weir file.weir [args]`.
- `weir -e '<program>'` evaluates a PROGRAM (newlines are statement
  boundaries, exactly as in a file) and echoes its LAST statement's
  value — so declarations may precede the expression, but a lone
  declaration is refused (`-e` shows you a result, by design — a
  deliberate divergence from `python -c`). `weir -e --raw '<program>'`
  prints the result as `print` would (a string bare, a seq of strings
  one per line) for `$(…)` capture in a shell; any other type refuses.
- `weir doc <name>` prints the docs for a builtin member (`Str.trim`),
  module (`Str`), type or form/keyword (`plan`, `from json`);
  `weir doc --find <text>` searches; `--json` gives it as data. Use it
  before guessing a member's name or argument order.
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
- Command signatures: `weir sig add <tool>` probes the installed
  binary and writes `.weir/sigs/<tool>.weir` (+ lock entry); a script
  opts in with a `#sig <tool>` line at its top, and `weir check` then
  checks that tool's flags (unknown flag = warning; `let exhaustive =
  true` in the sig file makes it an error). The sig file's own surface
  (a field's type is what the flag takes; `[<Positional>]`; `let
  convention`/`abbreviations`/`negatable`/`dashWords`/`stopAtOperand`/
  `unchecked`/`hyphenated`/`dynamic`) is in docs/tooling.md.
- Vendoring: `weir module add <src>//<file>@<ref> --as <name>` (then
  `import "weir:<name>" as M`; a file vendored twice is ONE module
  while its copies match, two when they differ;
  any other host: `weir module add <root
  url> --path <file> --as <name>`; an official library module by bare
  name: `weir module add semver`, `semver@v0.1.0` pins one — `--as`
  optional), `weir lock restore` re-materializes the lock's files, `weir lock
  verify` diffs them against the lock (exit 1 on drift), and each of
  `module`/`sig`/`schema` has `list`, `update` and `remove`. See
  docs/tooling.md.
- The whole file typechecks before ANY line runs. A check error = zero
  side effects. Iterate until it checks.
- Comments are `//`, full-line or TRAILING (`let x = 5 // note`) —
  a comment needs line start or preceding whitespace, so glued `//`
  in command argv (`http://a`, `--format=a//b`) stays data; a bare
  unquoted `//` argv word reads as a comment (quote it: `"//"`).
  `//` inside any string form is data; a comment inside a hole
  (`$"{1 // 2}"`) is a parse error. A `///` line is a DOC comment: it
  attaches to the declaration immediately below it (a blank line
  breaks the link; an attribute line is transparent) and shows on
  hover and in completion — at let bindings, `type` decls, record
  fields, and union cases. On an `Args.load` field the doc's FIRST
  line is also its `--help` text. Statements end at column 0 (the
  next col-0 line) — blank lines and comment lines are both
  transparent inside a statement, so blocks group freely with gaps.
- A top-level FUNCTION whose body can reach no effect hovers with a
  `(pure)` badge — conservative (a call through a
  function-typed param forfeits it, so it can be missing, never
  lying) and display only: nothing is gated on purity.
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
- The `Self` module groups a script's own facts; the facts are
  script-only (absent in the REPL and `-e`), while `Self.prompt` is
  available everywhere: `Self.args : seq<string>`,
  `Self.stdin : seq<string>` (the WHOLE input stream, ONE
  enumeration — it is live, a second enumeration raises with the
  repair), `Self.prompt "msg?"` (reads ONE line per call, message to
  stderr so piped stdout stays data, EOF refuses; it consumes nothing
  past its newline, so later children read the rest), `Self.pid :
  int`, `Self.scriptPath : string` (the FILE'S OWN absolute path,
  resolved at startup before any `cd`; symlinks unresolved like
  bash's `$0` — an imported module sees its own), and
  `Self.entryPath : string` (the INVOKED script's path, the same in
  every module). `Self.scriptPath |> Path.dir` is the dirname-$0 idiom.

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
- `print` takes string, int, float, bool, `Uuid`, or `seq<string>`. For records,
  unions, options: AN INTERPOLATION HOLE renders any Show value —
  `print $"{row}"` (only functions reject; a bare string hole stays
  raw/unquoted). `show x` produces the same text as a plain string;
  its niche is the places a hole cannot go — point-free positions
  (`Seq.map show`) and Secrets (`show` masks where interpolation
  refuses). A hole on a parameter or a row-typed field is GENERIC:
  `let addr s = $"{s.name}:{s.port}"` takes any
  record with those fields and any renderable field types (a Secret
  argument still refuses at the call); only a hole nothing generalizes
  defaults to string. Command-argument splices stay string/int/bool
  (plus `Uuid` and `Secret`). `show` is a lossy debug format (strings
  come quoted, long seqs truncate); `print` remains the raw data
  channel. The REPL's echo is a capped glance (`#echo` moves the
  cap): docs/repl.md.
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
  earlier binder, and a module's UNSIGNED member unread at home is
  dead private code — an error naming the signature repair. EXEMPT:
  function params, match-arm binders, `for`/`pfor`/`until`/`within`
  binders, and SIGNED module members.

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
  the word `not` — `!x` is a teaching error.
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
  `type Either<'a, 'e> = Left of 'a | Right of 'e`. Use sites never
  write the args — a literal or a constructor infers the instance
  (`{ items = [1] }` is `Page<int>`). Write the instance in a TYPE
  position: fields (`{ first: Page<int> }`), signatures, and the
  adapter slot — `from json Page<string>`, `seq<Page<int>>`,
  `Map<string, Page<int>>`, `from jsonl`/`from yaml` alike;
  the wire law runs on the instance's fields, and
  `to json`/`to yaml` take any concrete instance. REFUSED: a bare
  generic name in the slot (`from json Page` names the instance to
  write), `from toml`/`xml`/`table`, `Env.load`/`Args.load`, a
  generic TAGGED union, and a value whose instance is still open
  where it is written (`to json` in a helper over `'a` — write it at
  the call site).

```weir
type Page<'a> = { items: seq<'a>; next: Option<string> }
let p = { items = [1; 2]; next = None }
p |> to json |> Seq.iter print
let q = ["{\"items\": [\"a\"]}"] |> from json Page<string>
q.items |> Seq.iter print
```
```weir-error
type Page<'a> = { items: seq<'a> }
let q = ["{\"items\": []}"] |> from json Page // generic: name the instance, Page<int>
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
  lists, literal args only (string/int/bool). Attributes are
  check-time data, fully erased: an attributed record is the same
  type as a bare one. `[<Wire "…">]` names a field's ADAPTER key:
  reserved words (`type`, `to`, `from`) and illegal
  identifiers ride it; `from`/`to json`/`jsonl`/`yaml` all read and
  write the wire key, `Env.load` HONOURS it too (the env var's name),
  `Args.load` REJECTS it (flags DERIVE; `[<Short>]`/`[<NoShort>]` are
  the naming controls), and two fields resolving to one wire key
  refuse at the declaration. The name set is CLOSED — an unregistered
  name is a check error with a did-you-mean. `[<Positional>]` marks an
  operand: a foreign tool's in a command-signature file, the script's
  ONE own at `Args.load` (below). Attributes attach to record fields,
  union cases, and union type declarations (an attribute line above
  `type` binds to it); a registered name in the wrong position names
  its home. The table: docs/reference/lexical.md#attributes.
  `[<Ord n>]` on a record FIELD or a union CASE gives it a position in
  the type's ordering key: the type then sorts
  (`Seq.sort`, `sortBy` KEYS, `min`/`max`) and compares with
  `<`/`>`/`<=`/`>=` by its numbered members in ascending `n` (a union
  by case position, then payload; `None` before `Some`) — the
  numbers, never the declaration order. UNNUMBERED record fields take
  no part: two values equal on the key but different elsewhere are
  neither `<` nor `>` nor `==`, and `Seq.sort` keeps their input
  order. A union numbers every case or none; a position is held once
  (gaps are fine). Every numbered member must itself order (scalars,
  `Duration`/`Size`/`Instant`/`Uuid`, `Option` of those, other
  numbered types) or the DECLARATION refuses naming the member; seqs,
  Maps, Bytes, Secrets, functions and tuples cannot order.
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
// the partial key: `note` is unnumbered, so two rows equal on `key` keep their input order
type Row = { [<Ord 1>] key: int; note: string }
let rows = [{ key = 2; note = "b" }; { key = 1; note = "y" }; { key = 1; note = "x" }] |> Seq.sort
print (rows |> Seq.map (fun r -> r.note) |> Str.join ",")
```
```weir-error
// a numbered field must order: a seq has no order, so the DECLARATION refuses
type Run = { [<Ord 1>] name: string; [<Ord 2>] logs: seq<string> }
```
```weir-error
// one member per position: two fields on [<Ord 1>] refuse, naming both
type P = { [<Ord 1>] a: int; [<Ord 1>] b: int }
```
```weir-error
// a union numbers every case or none: an unplaced case would have no position
type U = [<Ord 1>] A | B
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

```weir-error
type T = { [<Shrot "c">] A: int } // unknown attribute: did you mean 'Short'?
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
- A VALIDATED TYPE is a single-case union with an
  indented `validate <binder> = <expr>` block: the binder takes the
  payload, the body returns UNIT — it only checks (`if … then fail …`,
  no else) and refuses by RAISING. It CANNOT change the value: the
  payload is stored exactly as given; normalising is the caller's
  job, `Email.create (Str.toLower input)`. The case then NEVER
  constructs (declaring module included): the one way in is the
  derived `T.create : payload -> T` — `Email.create "a@b"`,
  `Mail.Email.create` across a module (a validated `type Dir` owns
  `Dir.create` in its own file). A
  refusal makes `create` RAISE
  validate's message, located at the call: `Email.create s |> try
  result` is `Error "not an email: x"`. No `tryCreate`. Patterns READ
  it anywhere, bare or qualified (`let (Email raw) = e`). `validate`
  is PURE (the `pure` rules; `fail` is fine, `exit` refuses), may not
  call its own `create`, and belongs to single-case unions with a
  payload only. Every boundary runs it: `from
  json`/`jsonl`/`yaml`/`toml`/`csv` (the error names the path: `from json:
  users[0].email: not an email: x`), `Args.load`/`Env.load` (a usage
  error, exit 2; `--help` shows `--to <Email>`); `to json`/`to yaml`/
  `to csv` write the payload. `show`, interpolation and `==` see an ordinary
  single-case union. See docs/reference/types.md#validated-types.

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

```weir-error
// validate is pure: existence belongs where the value is used
type ExistingDir = ExistingDir of string
    validate p = if not (Dir.exists p) then fail $"no such directory: {p}"
```
- A FUNCTION TYPE is writable in any type position — a
  union payload (`Custom of (string -> bool)`), a record field
  (`{ matches: string -> bool }`), a generic arg. `->` is right-associative
  and looser than `*` and generics (`int * string -> bool` is
  `(int * string) -> bool`); parenthesise a function domain
  (`(unit -> int) -> string`). A function-bearing value CONSTRUCTS and its
  function CALLS (destructure-and-call too: `let run { matches = m } x = m x`),
  but the four data operations REFUSE it at check time, naming the field:
  `==` (functions never compare), `to json`/`to yaml` (the field is not
  admitted), and `show`/interpolation (functions never render). So whether a
  record is serialisable is a property of its fields — a scalar-only record
  still serialises, compares, and shows.

```weir-error
type Level = Warn
type Signal = Warn
let w = Warn
print $"{w}"
```
- `let f x y = ...` defines a curried function (desugars to nested
  `fun`). Params are idents, `()`, or PARENTHESIZED irrefutable
  patterns (`let dist (x, y) = ...`) — no type annotations. A
  param-ful let TAKES a command RHS
  (`let revParse r = git rev-parse $r |> Seq.exactlyOne`): params shadow
  PATH inside their own RHS (bindings-beat-PATH's scope; `^x` still
  forces the binary), and a spliced param defaults to string at the
  statement boundary. Splices are WHOLE argv entries — a mid-word
  splice like `--file=$f` is a hard error (the prefix can't glue to
  the value); spell `--file $f` or an interp arg `$"--file={f}"`. A
  PATH-shaped word (`./dir/$f`) leads you to interpolation or
  `Path.under` instead — a space there would split one path into two
  arguments. The SUFFIX side is equally fatal: argv pieces do not
  CONCATENATE, so `$root/*`, `--flag="v"`, `"x"y` and `pre(x)` all
  refuse ("argv words do not concatenate"). ONE piece joins:
  a `'…'` literal ENDING a plain word —
  `--format='a b'` is the one argument `--format=a b`.

```weir-error
let f = "x"
echo --file=$f // a splice cannot join a word under construction
```

```weir-error
let build = "b"
echo ./tt3/$build // a path: the hint leads with interpolation / Path.under
```

```weir-error
let root = "r"
echo $root/* // argv words do not concatenate — the tail would be its own argument
```

```weir-error
echo --flag="quoted v" // the quoted part would be its own argument; quote the whole word
```
- `+` on two unknowns waits for the rest of the statement:
  an anchor ANYWHERE decides it — either operand, the
  result's use, a later link (`a + b + 0` infers like `0 + a + b`).
  Nothing deciding it by the statement's end cannot infer
  (int-or-string): anchor one side (`x + 0`) or take data in. All single-typing operators
  (`- * / % > <`) default to int; anchored by an operand, `<`/`>`/
  `<=`/`>=` also order strings (ordinal by CODE POINT, as
  `LC_ALL=C sort`), bools and `Option`s —
  whatever `Seq.sort`/`min`/`max` order, the operators compare.
  `let rec` and `mutable` are reserved
  words with no meaning. `%` is integer remainder, TRUNCATED like
  F#/.NET (`-7 % 3` is `-1`, NOT Python's `2`); zero divisor raises
  ("modulo by zero"); floats are refused (finite-only floats cannot
  hold IEEE's NaN remainder) — `Float.toInt` one side. But `==`, `show`, and `Seq.sortBy` ARE
  generic (inferred constraints): `let same x y = x == y` works at any
  equatable type — rejected only at functions/seqs, at the USE site.

```weir
// the ordering operators follow Seq.sort: strings (ordinal), bools, Options
print ("a" < "b")
print (false < true)
print (None < Some 1)
```
- Literal patterns work (`| 0 ->`, `| "yes" ->`, `| () ->`, nested in
  constructors) but int/string literals NEVER complete a match alone —
  add a `_`/var arm or it is a hard error. Guards remain legal.
- Ordinary and `$"…"` strings escape `\"` `\\` `\n` `\t`, `\e` (ESC,
  for terminal sequences) and `\u{1F600}` (1–6 hex digits, one code
  point; a surrogate or a value past 10FFFF is a parse error);
  any other backslash is a parse error.
- Raw strings, F#'s two kinds, both SINGLE-LINE: `@"..."` verbatim
  (backslashes literal; `""` = one embedded quote) and `"""..."""`
  (no escapes at all; bare `"` fine inside), and the RAW INTERPOLATED
  `$"""…{hole}…"""` — escapes off AND holes on (no
  `$@"…"`; a literal brace has no raw spelling). The Regex position
  refuses the interpolated form; Secrets refuse the raw hole exactly
  as the ordinary one. Rawness belongs to the literal KIND, never to
  position: `"""…"""` is one argv word too. The one exception is
  `@"…"` in a command line, refused: `@` is argv text
  there (curl's `@file`) — quote the whole word (`"@my file"`), or
  bind the verbatim string and splice it.

```weir
let v = "1.2.3"
print $"""say "{v}" with a \ backslash"""
```

```weir-error
let s = Secret.of "x"
print $"""tok {s}"""
```

- The `Regex` pattern matches and extracts in one arm:
  `| Regex @"(\w+)=(\d+)" (k, v) ->`. The literal is RAW-ONLY
  (`@"..."` or `"""..."""` — an ordinary string there is a check
  error; the double-escape footgun is unrepresentable). Compiled at
  CHECK time (invalid regex = check error) and the binder arity must
  equal the capture count — `()` for 0, one name for 1, a tuple for n
  (non-capturing `(?:...)` does not count). NAMED groups `(?<x>...)`
  (and Python's `(?P<x>...)`) REJECT: weir names captures at the BINDER, not in the pattern
  (lookbehind `(?<=`/`(?<!` is fine). Groups bind as STRINGS — or a
  binder name carries a TYPE and the text is read as it:
  `| Regex @"(\d+) (\S+)" (n: int, wait: Duration) ->`; one typed
  group needs the parens, `(n: int)`. Readable: `string` `int` `float`
  `bool` `Duration` `Size` `Instant`, an enum (case name, any letter
  case), a validated type over one (runs `validate`). Text that
  MATCHED but cannot be read RAISES (`Regex group 1: not an int: 'x'`)
  — the arm is never skipped; write `Option<int>` for `None` or
  `Result<T, string>` for the reason when the text may be bad. The
  ONLY pattern position that takes a type (params stay inferred).
  Regex arms never complete a match. Computed
  hashing/encoding: `Str.sha256` (lowercase hex of UTF-8 bytes;
  `Str.sha1`/`Bytes.sha1`/`File.sha1` the same shape, for protocols
  that name SHA-1 — git ids, legacy checksums — never for security),
  `Str.urlEncode` (ONE path segment or query value, percent-encoded;
  `Str.urlDecode` raises on a malformed escape — a serve request's
  `query` is raw, its `path` already decoded),
  `Str.toBase64` (one unwrapped line), `Str.fromBase64` /
  `Str.tryFromBase64` (raise/None on malformed AND on non-text bytes —
  NUL included: a NUL-bearing decode is binary, and binary's home is
  `Bytes.fromBase64`).

```weir-error
let v = Str.fromBase64 "YQBi"
print v
```

- `Bytes` — the non-text value, an in-memory byte array,
  OPT-IN at both ends: nothing becomes byte-typed by default (commands
  still produce `seq<string>`, `File.read` still decodes). Sources:
  `File.readBytes` (no decode, no line split), `File.readBytesAt
  offset length path` (only that range, the PATH LAST so it pipes
  — `File.readBytesAt 0B 16B p` is a header,
  short or empty where the file ends first, never a raise),
  `Bytes.fromBase64`/`tryFromBase64` (malformed
  raises/None; NO text gate), `Str.toUtf8`. Sinks: `File.writeBytes`,
  `Bytes.toBase64`, `Str.fromUtf8`/`tryFromUtf8` (non-UTF-8 or
  NUL-bearing bytes raise/None). Operations: `Bytes.sha256`,
  `Bytes.length : Size`, `Bytes.fromHex`/`Bytes.toHex` (lowercase out,
  either case in; odd-length or non-hex raises), `Bytes.sub start len
  b` (Str.sub's shape; out of range raises), `Bytes.hmacSha256 key msg
  : Bytes` (key first; a Secret key exits via `Secret.reveal |>
  Str.toUtf8`), and `File.sha256 path` (streams — hash a file without
  loading it). Bounded and in-memory (~2 GiB cap, crossing it is a
  located error). Laws: `==` is byte equality; no ordering; `print`,
  `to json`/`to yaml`, argv splices and `Args.load`/`Env.load` REFUSE,
  naming `Bytes.toBase64` or `File.writeBytes` as the exit; a hole or
  `show` renders a SUMMARY (`<1.4 MiB>`), never content.

```weir
let b = Str.toUtf8 "hello"
print (Bytes.sha256 b)
print (Bytes.toBase64 b)
print $"{b}"
let png = Bytes.fromBase64 "iVBORw0KGgo="
print $"{Bytes.length png}"
print $"{Str.tryFromUtf8 png}"
print (Bytes.toHex (Bytes.sub 1 2 b))
print (Bytes.toHex (Bytes.hmacSha256 (Bytes.fromHex "0b0b") b))
```

```weir-error
print (Str.toUtf8 "x") // print refuses Bytes; Bytes.toBase64 is the exit
```
  patterns live on the expression side: `Str.isMatch pat s` (bool),
  `Str.rmatch pat s` (Option<seq<string>>) — any string, and raw
  literals read best: `Seq.where (Str.isMatch @"\.md$")`. Every
  match (these and `Regex` patterns) has a 5s timeout that raises
  `regex timeout: …`; on a huge input match line by
  line (`File.read p |> Seq.where (Str.isMatch pat)`), not one joined
  string.
  `Str.rmatchAll pat s : seq<seq<string>>` is the plural — EVERY
  match's GROUPS, lazily; no Option (absence is the empty seq). Groups
  ONLY: a pattern with no capturing group yields an EMPTY inner seq per
  match, so `|> Seq.map Seq.head` raises — wrap what you want to read.
  `(?s)`/`(?m)` inline flags cover DOTALL/MULTILINE. The scrape idiom
  is one pipeline: `Str.rmatchAll pat text |> Seq.map Seq.head |>
  Seq.distinct` (all matches → contents → dedup); pipe a match through
  a tool with `| sha256sum`.
- Field splitting: `Str.fields s : seq<string>` splits
  on whitespace RUNS and never yields an empty piece (leading/trailing
  whitespace produces nothing; a blank or empty string is the empty
  seq) — awk's default splitting, trim's whitespace class. The column
  idiom, replacing `Str.rmatchAll @"(\S+)" l |> Seq.map Seq.head`:

```weir
"weir-7d9f   1/1   Running   0   12m" |> Str.fields |> Seq.item 1 |> print
```

  `Str.rreplace pat rep s : string` rewrites every regex match
  — in `rep`, `$1`/`${1}` is a group, `$0` the whole
  match, `$$` a literal `$`; any other `$` and a group the pattern
  lacks raise (no `${name}` — no named groups). `Str.replace` is
  LITERAL text, never a regex.
  `Str.rsplit pat s : seq<string>` splits on every regex match —
  `Str.split`'s empties law (adjacent matches and edges yield `""`),
  capture groups never add pieces; a bad pattern raises like the
  rmatch family. `Str.rsplit @"\s*,\s*" "a , b,c"` is the
  trim-as-you-split spelling.
- Split at the FIRST separator, tail INTACT:
  `Str.splitOnce sep s : (string, string)` — Rust's split_once shape;
  raises when the separator is absent; `Str.trySplitOnce` is the
  Option twin (`Some (before, after)` / `None`). This is the
  KEY=VALUE / host:port spelling — `Str.split` + a `[k; v]` pattern
  silently MISSES when the value contains the separator; splitOnce
  keeps the tail whole. Empty separator refused on both. Destructures
  straight into names:

```weir
let (key, value) = Str.splitOnce "=" "PATH=/usr/bin:/bin"
print $"{key} -> {value}"
```

- Cardinality: `Seq.exactlyOne` asserts ONE element —
  raises on none AND on more, with distinct messages (a source that
  produced nothing and one that produced extra are different bugs);
  `Seq.tryExactlyOne` is the Option twin (None for both failure
  shapes; never hangs — it stops at the second element). THE SPELLING
  for command output expected to be one line
  (`git rev-parse HEAD |> Seq.exactlyOne`) — `Seq.head` takes the
  first and silently accepts more; save it for "the first of many".
  `Seq.first` is RETIRED: one name per operation —
  `Seq.take` (pairs with `skip`). Past the end the pair parts:
  `take n` TRUNCATES (the first n or fewer — F#'s `truncate`, so a
  bounded slice of a short source is no error) while `skip n` RAISES
  naming both counts. A negative count raises
  in both, Seq.replicate's rule.

```weir-error
// retired: one name per operation (take pairs with skip)
[1; 2; 3] |> Seq.first 2 |> Seq.iter print
```

```weir
// take past the end truncates; skip past the end raises
print $"{[1; 2] |> Seq.take 5 |> Seq.freeze}"
print $"{[1; 2] |> Seq.skip 5 |> Seq.freeze |> try result}"
```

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
  FileChunk` — `{ lines: seq<FileLine>; next: Size }`,
  a `FileLine` being `{ line: string; end: Size }`
  (`c.lines |> Seq.map _.line` for the text alone): the COMPLETE lines
  from byte `offset` up to the file's size when the read starts, and
  `next`, the offset to resume from. A last line whose `\n` has not
  landed is left for the next call, so with `File.append` every line
  arrives once and whole. An offset past the end (the file was
  truncated or replaced) raises; so does one that is not at a line
  start — pass `0B`, a `next`, or a line's `end`. A read: `readonly`
  admits it, `pure` refuses. See docs/GUIDE.md, "Following a growing
  file".

```weir
within tmp d
    let log = $"{d}/events.jsonl"
    ["a"; "b"] |> File.append log
    let c = File.readFrom 0B log
    c.lines |> Seq.iter (fun l -> print $"{l.line} ends at {l.end}")
    ["c"] |> File.append log
    let c2 = File.readFrom c.next log
    print $"{(Seq.head c2.lines).line} next={c2.next}"
```
- Time is `Duration` (integer ms inside): literals `500ms`/`30s`/`2m`/`1h`
  (single-unit, expression position; in command position `30s` is an
  ordinary argv word). `+`/`-` between durations, `*`/`/` by int;
  `Duration / Duration` is a check error naming `Duration.toMillis`.
  `show 90500ms` = `"1m30.5s"`; `Duration.parse`/`tryParse` read that
  shape (`"1h30m"`, `"2.5s"` — decimals exist only in TEXT; `2.5s` as
  a literal is a teaching error, so is `2d` and compound `1m30s`).
  `Duration.ms/s/m/h` construct; `Duration.sleep 500ms` blocks (bare
  `sleep` stays the coreutils command). `Args.load`/`Env.load` parse
  duration text into `Duration` fields and `[<Default 30s>]` works.
  No JSON/YAML on its own: a bare Duration field is a check error —
  declare its encoding (`[<Millis>]`, `[<Seconds>]`), or
  convert via `Duration.toMillis` into an int field. Interpolation holes
  render Durations directly (`$"took {elapsed}"`); command arguments
  do NOT — pass `Duration.toMillis d` or `show d` deliberately.
  TIMING: `Duration.measure : (unit -> 'a) -> 'a * Duration`
  runs the function and returns its result with the time it took
  (monotonic clock). A command capture is lazy, so `fun () ->
  $(make)` returns at once with nothing run — end it with `| text`,
  `| complete` or `|> Seq.freeze`. One command needs no wrapper: `|
  complete` carries `elapsed`. `pure` refuses `measure`.

```weir
let (out, took) = Duration.measure (fun () -> sh -c "echo built" | text)
print $"{out} measured={took >= 0ms}"
let r = sh -c "exit 3" | complete
print $"exit {r.exitCode} timed={r.elapsed >= 0ms}"
```
- Absolute time is `Instant` — a POINT on the UTC
  timeline: no local zones, no calendar arithmetic (a shift is exact
  physical time — `t + 24h` means exactly 24 hours). `Instant.now ()`;
  `Instant.parse` reads ISO 8601 (`Z` or numeric offsets, normalized
  to UTC; a bare date is midnight UTC, and a time with no offset is
  read as UTC; digits past MILLISECONDS are DROPPED, not rounded:
  `.123999Z` is `.123Z`); `Instant.parseWith`/`tryParseWith` read NAMED formats
  for log lines and cert dates — `%Y %m %d %e %b %H %M %S %f %z`,
  prefix semantics (the line's tail rides free), no `%z` means UTC; a
  defect in the FORMAT itself raises from `tryParseWith` too.
  `instant - instant` IS a `Duration` (`expiry - Instant.now () > 24h
  * 300`); `instant ± duration` shifts; two points never add. Ord/Eq
  admit — instants sort and compare. `Args.load`/`Env.load` parse ISO
  into `Instant` fields (`--since 2026-08-01`). No JSON/YAML on its
  own — declare the field's encoding: `[<Iso8601>] at:
  Instant` (text), `[<EpochMs>]`/`[<EpochSec>]` (integers). A codec
  that would drop precision (`EpochSec`, `Seconds`) RAISES on write
  rather than truncate. Codecs touch only the json/yaml boundaries;
  combine with a wire key as `[<EpochMs; Wire "ts">]`; they apply to
  `T`, `Option<T>` or `seq<T>` fields. Command argv stays deliberate.
  `show` renders ISO UTC.
- Identifiers are `Uuid` — its own type, not a string.
  `Uuid.v7 ()` is time-ordered and STRICTLY INCREASING within the
  process, so v7 ids sort by creation as uuids AND as text — the
  append-only log key. `Uuid.v4 ()` is random; `Uuid.v5 Uuid.ns.dns
  "name"` is name-based and deterministic (`Uuid.ns :
  UuidNamespaces`, a record of `dns`/`url`/`oid`/`x500`, or any uuid
  as your own namespace). `Uuid.v7At t` stamps a given `Instant`.
  `Uuid.parse` reads 8-4-4-4-12 or 32 bare hex, any case, optional
  `urn:uuid:` — never braces, never surrounding whitespace (`Str.trim`
  first); it RAISES on anything else, `Uuid.tryParse` returns `Option`.
  `Uuid.version id : int`, `Uuid.instant id : Option<Instant>` (`Some`
  for v7 only), `Uuid.toString` (lowercase canonical — what `show`,
  `print`, JSON and argv use), `Uuid.nil`/`Uuid.max`, `Uuid.toBytes`/
  `fromBytes` (16 bytes, big-endian). Eq/Show/Ord admit (sort/min/max)
  but there is no `<` — identifiers are not quantities.
  JSON and YAML fields CROSS (the
  canonical string); `$id` splices into argv as that text. `v4`/`v7`/
  `v7At` are ambient effects like `Instant.now` (`pure` refuses them,
  `readonly` admits); `v5` is pure.
- Secrets are `Secret` (a plain string inside — a RENDERING marker, not
  memory protection): `show` renders `***` (including a `Secret` field
  inside a shown record), interpolation REFUSES (`$"tok: {s}"` is a
  check error), `to json`/`to yaml` REFUSE, `print` refuses — each
  naming `Secret.reveal`, the one exit. It DOES splice into argv in the
  clear (`curl -H $auth`, reified too; and as an env value: `TOKEN=$s
  cmd`, `within env TOKEN=$s` — `ps`-visible, a stated non-claim) —
  while weir's own messages that show the command line mask the
  spliced word. `Eq` compares (`s1 == s2`), `Ord`
  refuses. Produced by `Env.load`/`Args.load` `Secret` fields (env is
  the CI secret channel), `File.readSecret p` (a mounted secret file),
  a `Secret` field READ by `from json`/`from yaml`/`from toml`,
  and `Secret.of` (assert secrecy, for computed
  secrets). `Secret.map (fun t -> "Bearer " + t) s` keeps a derived
  value secret (a raise inside it withholds its message);
  `[<Default>]` on a `Secret` field is rejected. Qualified-only (no
  bare `of`/`map`). Not memory-hardening (see SECURITY.md).
- HTTP is `Http.send : HttpRequest -> HttpResponse` (a record + one
  runner, no new grammar). The common case is a CONSTRUCTOR:
  `Http.send (Http.get u)`, `Http.send { Http.post u with auth = Bearer
  tok; body = Json payload }` — one per method
  (get/post/put/delete/patch/head/options/query), each equal to `{
  Http.defaults with method = M; url = u }` (`HttpMethod` =
  `Get`/`Post`/`Put`/`Delete`/`Patch`/`Head`/`Options`/`Query`/`Other of string`;
  `Http.defaults` is Get, a 30s `timeout`, secure). `Http.expect :
  HttpRequest -> seq<string>` is the raising read (`curl
  -sf`'s posture): body out, raises on non-2xx — `Http.get u |>
  Http.expect` is the bare GET read; when the error
  body is data to inspect, `Http.send` binds it instead. A body that
  may NEVER END (a subscription, a tail) is OPENED then READ:
  `Http.stream : HttpRequest -> HttpStream` returns once the headers
  are in (raises on non-2xx, so the open sits under `|> try result`),
  and `stream |> Http.lines : seq<string>` gives its text a line at a
  time, lazily, ONCE — `… |> Http.stream |> Http.lines |> from jsonl
  T`. There `timeout` bounds each wait for a line, not the whole
  exchange (silence past it raises; a handle left untaken past it
  is closed). Status is
  DATA (`if resp.status >= 400 then fail …`, a 404 binds); only
  TRANSPORT failure raises. `Http.query` is the QUERY method
  (idempotent, so `retry` around it is safe by definition).
  `url |> Http.withQuery [(k, v)]` percent-encodes a query string.
  `resp |> Http.header "etag" : Option<string>` reads a header
  case-insensitively, from ANYTHING with a `headers` field
  — a response, a `within serve` handler's
  request (`req |> Http.header "authorization"`); `Http.headerAll`
  gives every line of a repeating header (Set-Cookie). Headers stay
  PAIRS (`seq<string * string>`), never a map; `secretHeaders` is for
  credential headers. `auth` is a UNION, `Auth` (`NoAuth`/`Bearer of
  Secret`/`Basic of string * Secret` — Basic does the base64); a
  `Secret` carries WHOLE (interpolating a token is a check error), and
  `auth` plus an explicit `Authorization` header is refused. TLS
  verification is ON; `{ req with insecure = true }` disables it for
  ONE request. The body is `NoBody`/`RawJson of seq<string>`/`Text of
  string`/`Form of seq<string * string>` — `Json value`
  (or `value |> Json`) BUILDS a `RawJson` from the VALUE (any shape
  `to json` admits, checked at the call site); `Json` is never a
  function value or a pattern. Lines already rendered are `RawJson
  lines`, the case a `match` sees — `Json (x |> to json)` checks but
  sends the lines as an array of strings. `Form` percent-encodes its
  pairs at send — never hand-built `k=v&…`. `resp.body |> from json T`
  reads the response; for a plain GET, `curl url |> from json T` is
  still the spelling. A default `User-Agent` and the body kind's
  `Content-Type` are sent unless a header sets one (yours wins);
  `Content-Length`/`Transfer-Encoding` headers are refused. In a
  `plan` a mutating request is captured by `Http.send` (a mutating
  `Http.expect` there is an error — no response to return); an `Other`
  verb counts as mutating unless it is a safe one. Parallel fetches
  are `urls |> Seq.pmap (fun u -> Http.send { Http.defaults with url =
  u })`. Proxies (`HTTP_PROXY`/`HTTPS_PROXY`/`NO_PROXY`), redirects,
  header validation and URL credentials: docs/GUIDE.md, "`Http` on
  the wire".
- Params are idents, `()` (a unit param: `let cleanup () =`;
  `cleanup 5` is a type error), parenthesized irrefutable patterns
  (`let dist (x, y) =`), or bare record patterns.
  REFUTABLE patterns stay rejected ("this pattern can fail; use match").
- No async/task/await — processes and pipelines are the concurrency
  model. A task that truly needs async belongs in full F#, not weir.
  For fan-out over items: `xs |> Seq.pmap (fun x -> ...)` (parallel,
  ordered results) / `Seq.piter` for effects (`pfor x in xs do` is its
  loop spelling) — sized for I/O-BOUND arms. The DEFAULT ceiling is
  per fan-out and shrinks with nesting (64 at top level, 8 inside a
  worker, serial below that); `Seq.pmapWith n` / `piterWith n` /
  `pfirstWith n` set it explicitly and are NEVER reduced.
  Every arm runs even if one fails; the first error BY INPUT ORDER
  rethrows after the join. The exception is `exit n` in an arm: it
  stops the fan-out (arms in flight are cut and joined, their `always`
  cleanups whole) and the script exits n. Workers fork
  the session: `cd` inside a worker is worker-local and gone at the
  join — force worker output inside the worker
  (`Seq.head`/`Seq.freeze`) if its cd matters. The RACE is `xs |>
  Seq.pfirst (fun x -> ...)`: the first arm to SUCCEED wins, losers'
  spawned processes are tree-killed and their failures never surface
  (all-failed rethrows the first by input order; empty raises).
  `pfirst` waits for every loser before returning — AFTER `pfirst`
  RETURNS, NO LOSER EFFECT RUNS; a loser's `always`
  cleanup still runs whole. Where arms and losers are cut:
  docs/reference/loops.md.
- A SCOPED background process is `within proc srv = <command>` +
  an indented block: the scope IS the lifetime —
  at every exit (normal or raise) the process TREE is killed and
  reaped; there is no `&` — an unscoped BACKGROUND child is
  unrepresentable (a bare FOREGROUND command is synchronous: weir
  waits for it). The readiness wait is `poll timeout=10s watch=srv` +
  `Net.portOpen <port>` as the body — `watch=` fails at the next
  interval tick if the child dies (its last output rides the error).
  The handle is data: `Proc.pid`/`running`/`tail` (its last ~100
  lines of output); `Proc.wait` lets it finish naturally (exit code as
  data); `Proc.stop` tears down early. BOTH the child's streams spill
  to files — never the parent's terminal or its stdout DATA channel.
  THE SURFACING RULE: a scoped child's own exit is DATA, the one place
  raise-by-default does not apply — failure becomes visible through
  `watch=` or `Proc.wait`, nowhere else. Nested scopes release LIFO.
  The command position takes splices and env sigils like any command;
  pipelines and reifiers refuse (`| complete` WAITS — the opposite of
  backgrounding; compose inside `sh -c`); the block starts on the
  NEXT line (the command owns the rest of its own). `cmd | exec`
  inside any `within` is a check error. See
  docs/reference/scopes.md#proc.
- A SCOPED HTTP LISTENER is `within serve srv port=8080 handler=route`
  + an indented block: served until the scope exits
  (normal, raise, signal) and the socket CLOSED on every path, so the
  port frees. The head is the server's name, then `key=value` OPTIONS,
  each pair one field of `Server.defaults`: `bind`
  (a `ServerBind`: `Server.loopback` — the
  default, this machine only; `Server.any` — every interface; or
  `ServerBind.create "10.0.0.5"` for one address; a string in the slot
  is a check error), `port` (an `Option<int>`, default `None` = a free
  port the kernel picks, read back with `Server.port`),
  `maxConcurrent`, `maxQueued`, `bodyTimeout`
  (30s), `maxBody` (16MiB), `handler`. IN `key=value` OPTIONS A PLAIN
  VALUE FOR AN `Option` KEY MEANS `Some`: `port=8080` is `port=(Some
  8080)` (`port=None` still checks), and `retry timeout=2m` likewise —
  never in a record you write. The options are the record
  `ServerConfig`, so `within serve srv = cfg` takes one (`let cfg = {
  Server.defaults with port = Some 8080; handler = route }`) — ONE
  record, the handler its field. NO BLOCK: `until
  stopped` directly under the head (`within serve srv` / `until
  stopped`) serves until the stop signal, announcing the address on
  stderr. A head with neither a block nor `until stopped` is a parse
  error. The handler is a plain SYNCHRONOUS `HttpServerRequest ->
  HttpServerResponse` function. It ROUTES with an ordinary `match` on
  `rq.method, rq.path`: a string arm for a fixed path, a `Regex` arm
  to capture a segment (`| Post, Regex @"^/topic/([^/]+)$" topic ->
  …`). Anchor it with `^…$` so the regex matches the WHOLE path: the
  `Regex` pattern is a search. `HttpServerRequest` carries `method`
  (an `HttpMethod`; a verb the union does not name reads as `Other of
  string`)/`path` (percent-DECODED — a `%2F` stays, so a slash inside
  a segment never splits it; a malformed escape such as `%zz`, or a
  decoded control character (`%0a`), is 400 before any
  handler)/`query` (the raw string,
  no leading `?` —
  `Str.trySplitOnce "=" req.query`)/`headers` (pairs, one per value;
  compare names case-insensitively, or `req |> Http.header "name"`)/
  `body` (request text). The response `body` is an `HttpBody` — the
  SAME union the `Http` client uses (`NoBody`/`Text`/`RawJson`/
  `Form`), plus two LAZY bodies, each element flushed as produced:
  `Lines of seq<string>` (`xs |> Reply.lines 200` — PLAIN lines, one
  element one line: JSONL, a log; a line break in an element fails
  the stream) and `Events of seq<ServerEvent>` (`evs |> Reply.events
  200`, `type ServerEvent = { id: string; data: string }` —
  server-sent events; `id = ""` sends none; a reconnecting client
  sends the last id back as `Last-Event-ID`). An OPEN stream holds no
  handler slot and no thread while its producer
  waits. `Reply` builds the
  common responses (the inventory line below). A handler that RAISES
  answers 500; that failure, and a streamed reply whose producer raises
  mid-body (the client sees a truncated body), surface through
  `Server.streamErrors srv` (the most recent 1,000) — never raised out
  of the handler. The
  handle surface is `Server.port` (the port actually BOUND)/
  `Server.running`/`Server.streamErrors` — no `stop` (the scope IS the
  teardown). Refused inside `plan`. BOUNDED OUT v1: TLS (reverse-proxy
  posture), a routing DSL, WebSockets, request-body streaming, HTTP/2.
  Host checks, queue and body limits and their status codes, stream
  cuts and shutdown: docs/reference/scopes.md#serve.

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
  the indented body runs, then the `always` block
  runs on EVERY exit — normal, `fail`, `exit n`, a signal (not
  `kill -9`, the standing carve-out). `exit` inside `always` is a
  check error (teardown must finish); retry/poll inside are fine. A
  cleanup raise on a CLEAN exit propagates; when already unwinding,
  the ORIGINAL error wins and the cleanup's own failure goes to
  stderr. ANY kind takes a trailing `always` too
  (`within tmp d` + body + `always` + cleanup): the cleanup runs
  INSIDE the scope while the resource is held, the binder in scope,
  and the release follows. A kind's own release follows the same rule:
  `within tmp d` RAISES when its directory cannot be removed
  (`within tmp: permission denied: …`; a directory already gone is
  fine), and `within cd` refuses, before
  the block runs, a directory that is missing or cannot be entered.
- `until stopped` after ANY `within`'s block (bare included, where it
  replaces the required `always`) HOLDS the scope: the
  block runs, then the scope waits for the stop request — the first
  INT/TERM/HUP — then it closes by its NORMAL path
  and the statements after it run, exit 0. Order is block, `until
  stopped`, `always` (held, then cleaned up); `until stopped` after
  `always` is a parse error. `stopped` is a word after a within's
  `until`, not a value (any other word errors); the scope's value is
  the block's. Refused in `plan` and `pure`; `readonly` admits it. The
  server/sidecar spelling: `within serve srv handler=route` + body,
  then `until stopped` at the `within`'s column (or no body at all,
  for `serve`).
- `within lock "path"` holds an ADVISORY file lock for the block:
  created if missing, nothing bound. Blocking by
  default; `timeout=30s` bounds the wait and exhaustion raises,
  retry-style. Excludes across processes AND across `pmap` arms,
  interoperates with `flock(1)`, and the KERNEL releases it on any
  death, `kill -9` included. Re-acquiring a lock you already hold
  waits like any contender: give it a timeout. The block may read and
  write the locked file itself on Linux and macOS; on Windows lock a
  SIDECAR file (`within lock "state.json.lock"`), which works
  everywhere.
- SIGNALS: SIGINT, SIGTERM, SIGHUP and SIGQUIT close every open scope
  like a raise does (`always` runs, the tmp dir goes, scoped children
  are killed), then weir dies BY the signal (`$?` 130/143/129/131).
  A second signal hard-exits at once, no cleanup.
  While a `repeat` runs or a scope is held (`until
  stopped`) the first INT/TERM/HUP is only a stop REQUEST. `kill -9` of weir
  runs nothing (only a lock is released). The tree-kill lands as
  SIGKILL, so `within proc` does not run your child's own cleanup. A
  child that must OUTLIVE the script is a daemon — write a unit file;
  weir declines nohup. Terminal ^C against `kill`, fan-out arms,
  cleanups under a signal, background jobs:
  docs/reference/scopes.md#signals.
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

- `readonly` + an indented block is the READ-ONLY ASSERTION,
  ONE TIER UP from `pure`: the body must reach no
  EXTERNAL MUTATION — file writes/deletes, a command or a `Proc`
  member, `cd`, console writes (`Term.title` too), the mutating HTTP
  methods (POST/PUT/DELETE/PATCH and any `Other` verb), any `within`
  resource — but AMBIENT READS are fine: file reads, `Env`/`Args`,
  `pwd`, `Path.home`/`configHome`/`stateHome`/`cacheHome`,
  `Term.width`/`Color`, the clock (`Instant.now`), the `Uuid`
  generators, the query HTTP methods (`Http.query`, and
  `Http.send`/`Http.expect` of a GET/HEAD/OPTIONS/QUERY request), and
  `Self.stdin` — all refused by `pure`. A reachable mutation is a
  located check error naming the offender AND its class. `plan` draws
  the same line: reads run, mutations are captured. Opt-in ONLY, its
  own head — never `within readonly`.

```weir
// reads the world, changes nothing — the read-only island
let cfg =
    readonly
        let home = Env.get "HOME" |> Option.defaultValue "/"
        $"{home}/config"
print cfg
```

```weir-error
// a reachable external mutation refuses; an ambient read would pass
let x =
    readonly
        File.write "out" ["y"]
```

- `plan` + an indented block is the PLAN/APPLY CAPTURE
  — dry-run as a language primitive. The body runs, but its external
  MUTATIONS (`File`/`Dir`/mutating-`Http`) are CAPTURED as `Op` values
  instead of performed, while AMBIENT READS still run (a script reads
  to decide what to write). The block yields a `Plan` — an equatable,
  showable value: `Plan.preview` renders human lines (wrote nothing),
  `Plan.isEmpty`, `Plan.ops` the raw `seq<Op>`, and `Plan.apply`
  performs in capture order — NOT transactional: it stops at the
  first failing op, no rollback. Two plans compare directly, so `plan
  <actual> == plan <expected>` is the mock-free test; a per-op assert
  is `(pl |> Plan.ops |> Seq.exactlyOne) == WriteFile(p, c)` (the
  parens are needed, `==` binds tighter than `|>`; a recorded op holds
  the ABSOLUTE path; a bare `seq<Op>` is not equatable). The Op arms
  are the mutation surface: `WriteFile of string * seq<string>`,
  `WriteFileAtomic` (`File.writeAtomic`), `DeleteFile`,
  `Copy`/`Move`/`CopyDir`/`MoveDir of string * string`, `MakeDir`,
  `DeleteDir` (empty only), `DeleteTree` (`Dir.deleteAll`), `HttpSend
  of HttpRequest` (a mutating method only). Content is snapshotted at
  plan time and each op checks its preconditions at capture (raising
  the direct call's error), so `preview == apply`. REFUSED inside a
  plan: commands (a spawned binary is uncapturable), the parallel
  combinators and `pfor`, `within serve`,
  `repeat`, `until stopped`, `| into`, `Plan.apply` (apply OUTSIDE), a
  read of a path an earlier captured op changes (it would see stale
  state — a write in `d` makes `Dir.list d` and `Path.glob "d/*"`
  refuse), and a captured op under a `within tmp` dir opened inside
  the plan. `confirm` is your own branch on a Plan value, not a
  builtin. Opt-in, its own head — never `within plan`. See
  docs/GUIDE.md, "Dry-run as a primitive".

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

```weir-error
// a parallel combinator is refused inside a plan — its arms run
// outside the capture frame
let p =
    plan
        [1; 2] |> Seq.piter (fun i -> print (show i))
print (show (Plan.isEmpty p))
```

- `function | pat -> e | …` is the implicit-match lambda (`fun x ->
  match x with …` exactly; first `|` optional, guards work) — the
  usual spelling for `Seq.choose` over lines.
- No `while`. The loops: `for` over a seq (endless over
  `Seq.initInfinite`, which a signal TEARS DOWN mid-iteration),
  `retry` (attempts), `poll` (time), and `repeat` (until stopped,
  gracefully — below); a scope held with no loop is
  `within … until stopped` (the scopes section). For a long-running
  loop use `repeat`, not `for` over `Seq.initInfinite`. The bounded
  ones, `retry`/`poll`, are compound forms:
  `retry attempts=5 delay=30s` + an indented body block (optional
  total-time ceiling `timeout=2m` — an `Option<Duration>`, default
  `None`, a plain value in the head meaning `Some`;
  it cancels a pending delay), then
  optionally `until r` + an indented predicate block binding the
  body's value. A `bool` body IS the predicate (no `until`, yields
  unit); a value body REQUIRES `until` and yields the value.
  `poll timeout=5m interval=10s` is the time-bounded twin (its
  `timeout` and `interval` must be positive — no busy loop). The head
  desugars over a record (`Retry` = `{ attempts; delay; timeout }`,
  `Poll` = `{ timeout; interval }`) — `retry { Retry.defaults with attempts = 5 }`
  is the same form, so options can be computed and shared. Exhaustion
  RAISES; raises inside the body propagate (retry on the predicate,
  not on exceptions — use `| succeeds`/`| complete` to make failure
  data). Key values are atoms: parenthesize compounds
  (`delay=(d * 2)`).
- The loop a STOP SIGNAL ends is `repeat interval=1s` + a block
  — the watcher/publisher/subscriber loop: run the block,
  wait the interval, run it again. While a `repeat` (or a held scope,
  `within … until stopped`) runs, the FIRST SIGINT/SIGTERM/SIGHUP
  (Ctrl+C on Windows) is only a REQUEST: nothing is
  cut or killed, the iteration in hand finishes, `repeat` returns, the
  code after runs, and weir exits 0. A SECOND signal is the usual
  teardown. The request is process-wide and STICKY: a `repeat`
  starting afterwards returns without running its block. `interval=`
  is required and positive (a missing or literal-zero one is a check
  error). The rest mirrors `poll`: a bool block ends it when true,
  `until r` returns the value that passed, `timeout=5m` raises.
  Refused inside `plan`. A `for` over `Seq.initInfinite` also runs
  until a signal, but the signal TEARS IT DOWN mid-iteration —
  `repeat` is the graceful one. `repeat … until stopped` is a parse
  error (a repeat already ends when stopped); the loop-free hold is a
  within's `until stopped`. See docs/reference/loops.md#repeat.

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
```weir-error
// a retry that carries state must say when the state is its answer
let x = retry attempts=3 delay=1ms from n = 0
    n + 1
print $"{x}"
```
- No `let rec`, no mutation. Iteration: pipelines TRANSFORM
  (`|> Seq.map/where/fold`); `for x in xs do body` EFFECTS (it IS
  `Seq.iter` — desugared to the piped shape, eager, body must be
  unit; the binder TYPES from the source, so a
  `match x with | Case …` body dispatches). A bare command
  body is an ordinary statement: `for f in files do git add $f`
  streams and raises per iteration.
  `pfor x in xs do body` is the PARALLEL `for`: exactly
  `xs |> Seq.piter (fun x -> body)` — `for`'s binder and body rules,
  `piter`'s everything else (no ceiling syntax — `Seq.piterWith n`
  sets one; unit body; arms finish in any order and their output
  INTERLEAVES, so capture with `| complete` or collect via `Seq.pmap`
  for tidy output; refused inside `plan`). Effects only: `pfor x in
  xs -> e` and a `yield` body refuse, naming `Seq.pmap`.
  Comprehension: `[for x in xs -> e]` (eager). No guard clause —
  filter with `Seq.where` upstream.
  `[1..10] |> Seq.iter (fun i -> print $"{i}")` for counted repetition.
  Ranges are lazy; `[a; b; c]` lists are eager. Running totals are
  `Seq.fold`: `xs |> Seq.fold (fun state x -> ...) init` — STATE FIRST
  in the folder (bash/JS `reduce` priors put it second), STRICT
  (consumes the source; not for infinite seqs), and the piped
  spelling anchors the folder's types (prefer it). Multi-accumulator
  loops fold over a record: `Seq.fold (fun c x -> { c with ... }) c0`.

```weir
// pfor: Seq.piter spelled as a loop — arms run in parallel, any order
pfor (name, ms) in [("a", 30); ("b", 10)] do
    Duration.sleep (Duration.ms ms)
    print $"done {name}"
```

```weir-error
// effects only — collecting is Seq.pmap
let doubled = [pfor x in [1; 2] -> x * 2]
```

- Graph/tree walks need no recursion — the
  frontier/visited worklist is a builtin, bounded by construction (a
  100000-step budget turns a runaway into an error, never a hang).
  `Graph.reach keyOf neighbors start` = every node reachable from
  start, each ONCE, breadth-first (cycles and diamonds safe — the
  string key dedups); the neighbor function IS the graph. `Tree.walk
  step root` walks for EFFECTS, parent-first: the step runs each
  node's effect and returns its children (make the dir, then the
  files inside it). `Frontier.fold keyOf seed step frontier` is the
  power tool both derive from: the step folds an accumulator AND
  discovers children (`fun acc n -> (acc', children)`); a `""` key
  opts a node out of dedup. `Tree.fold children combine root` is the
  VALUE twin of `Tree.walk`, LEAVES-UP: `combine node
  results` receives a node and its children's results in order (a
  leaf gets `[]`) and returns the node's result; the answer is the
  root's — what a recursive function over a tree would be. No dedup,
  same budget.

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

```weir
let deps = Map.ofPairs [("app", ["core"; "util"]); ("util", ["core"])]
let neighbors p = Map.tryGet p deps |> Option.defaultValue []
Graph.reach (fun p -> p) neighbors "app" |> Seq.iter print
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
// a parameter needs no Seq op before a seq pattern matches it
let first xs = match xs with | [] -> 0 | x :: _ -> x
print (first [7; 8])
```

```weir
let first =
    match $(printf 'a\nb\nc') with
    | [] -> "none"
    | x :: rest -> $"{x}+{rest |> Seq.length}"

print first
```
- `Seq.last`/`Seq.tryLast` FORCE the whole source by necessity (an
  infinite source does not return); `Seq.rev`, `Seq.sort`/
  `Seq.sortDescending` (key-less, Ord on the elements — scalars,
  `Option`, `[<Ord n>]`-numbered types), `Seq.countBy` and
  `Seq.groupBy` join the forcing family.
  `Seq.windowed n` is lazy (short source = empty seq, no partial
  window; n <= 0 raises). `Option.iter` runs a Some-only effect;
  `Option.orElse fallback opt` stays in Option (`defaultValue` is the
  one that unwraps). `Option.bind f opt` chains an Option-returning
  step; `Option.flatten` collapses `Option<Option<T>>` to `Option<T>`.
  `Path.tempRoot ()` only READS where temp lives (`pure` still refuses
  it, as it refuses `Path.glob`); `Path.newTempDir ()` CREATES
  (owner-only, 0700; cleanup is yours — `within tmp`
  is the scoped-cleanup spelling, and deleting a `newTempDir` in the
  same scope is a checker WARNING pointing at it).

```weir
// bind chains an Option step; flatten collapses one nesting level
let step = fun x -> if x > 0 then Some (x + 1) else None
print (Some 5 |> Option.bind step |> Option.defaultValue 0)
print (Option.flatten (Some (Some 9)) |> Option.defaultValue 0)
print (Option.flatten (Some None) |> Option.defaultValue 0)
```
- Filesystem: `File.delete/copy/move/size` (copy/move
  = (src, dst), REFUSE existing destinations — delete first to
  overwrite), `File.exists` (a FILE at the path — false for a
  directory; `Dir.exists` is the directory question), `Dir.create`
  (idempotent, makes parents) /`exists`/
  `delete` (empty only)/`deleteAll` (RECURSIVE, destructive)/`list`
  (full paths, sorted, both kinds; `Path.glob "**"` recurses)/`move`
  (a rename; across filesystems it copies then deletes)/`copy`.
  Every failure names its path.

```weir
// File.exists asks for a file; a directory answers to Dir.exists
within tmp d
    print (File.exists d)
    print (Dir.exists d)
```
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
- The wider Seq surface, all lazy unless said otherwise:
  `collect` (map-and-flatten — F#'s name; there is no flatMap) and
  `concat`; `find` (raises; `tryFind` asks) and `pick`/`tryPick`
  (choose-then-head in one pass); `indexed` (position pairs — mapi is
  `indexed |> map`); `takeWhile`/`skipWhile`; `distinctBy`/`countBy`
  (Eq on the key); `reduce` (fold without a seed, raises on empty) and
  `scan` (fold with intermediates, seed first); `chunkBySize` (the
  batching member); `splitWhen pred` (blocks between marker elements,
  marker dropped, empty blocks skipped — blank-line-separated text); `except` (set difference, exclusions first);
  `replicate`; `initInfinite f` (F#'s: the endless `f 0, f 1, …`,
  lazy — the one infinite source; bound it with `take`/`takeWhile`/a
  slice before forcing); `max`/`min`/`maxBy`/`minBy` (Ord — scalars,
  `Option`, `[<Ord n>]`-numbered types; raise on empty; one pass, no sort); `take` (`first` is retired). Sums: `Seq.sum`
  and `Seq.average` take int, float, Duration or Size elements
  — the sum is the element type (empty: its zero);
  the mean of ints is a float, a Duration/Size mean keeps its type
  (truncated to whole ms/bytes), and an empty mean raises. Any other
  element type is a check error; an element type nothing determines is
  int (`let total xs = Seq.sum xs` is `seq<int> -> int`). There is no
  `Float.sum`/`Size.sum`/`Duration.sum`. `Seq.filter` teaches `where`.
  `Seq.groupBy` yields `(key, items)` PAIRS — F#'s own shape, the same
  tuples `countBy`/`zip`/`pairwise` speak; the pairs feed
  `Map.ofPairs` directly, any equatable key; it
  FORCES the source before the first pair, as `countBy` does:

```weir
["aa"; "ab"; "b"]
    |> Seq.groupBy (Str.sub 0 1)
    |> Seq.iter (fun (k, g) -> print $"{k}:{g |> Seq.length}")
```
  An OPERATOR can be a value, UNAPPLIED only:
  `Seq.reduce (+)`, `Seq.fold (+) 0` — exactly `fun a b -> a + b`, so
  context resolves the overload. Admitted: `+ - * / % > < >= <= ==
  <>`. Partial application REFUSES, piped too (`(>) 10` reads
  backwards) — EXCEPT `(==)` and `(<>)`, which read the same either
  way: `Seq.where ((==) "a")`, `Seq.where
  ((<>) 0)`; `(&&)`/`(||)`, the pipes and `>>` refuse.
- Match-or-skip over a stream is `Seq.choose` (lazy):
  the arm returns `Some out` or `None`, never a sentinel `""` to
  filter later. The natural pair with the `Regex` pattern:

```weir
let refs = ["sha1 refs/a"; "junk"; "sha2 refs/b"]
refs
    |> Seq.choose (function | Regex @"(\w+) refs" s -> Some s | _ -> None)
    |> Seq.iter print
```
- Lambdas take multiple params: `fun acc x -> ...` desugars to nested
  lambdas exactly like `let f a b =` sugar (same param set — idents,
  `()`, parenthesized irrefutable patterns; duplicates rejected).
- A `(fun ... ->` dangling at line end opens a BODY BLOCK closed by
  its own `)`: ordinary block rules inside (block lets, siblings,
  compounds, blocks, blanks), body lines at or right of the
  opener's indent, the `)` attached to the last body line or alone on
  its own line. The single-line `;`-joined spelling stays legal.
  Inside a record literal, list literal or anonymous record the same
  holds for a BARE lambda: a field or element
  whose `fun … ->` dangles at line end takes a statement body on the
  deeper lines below (block lets, siblings, match arms, nested
  literals), and the next entry at the entry column, or the closer,
  ends it. A `(fun … ->` entry wants its `)` before the next entry.

```weir
["r1"; "r2"]
    |> Seq.iter (fun r ->
        let tag = $"repo-{r}"
        echo fetching $tag
        print $"done {r}")
```

```weir
type Cursor = { read: unit -> int; write: int -> unit }
let cursor = {
    read = fun () -> 1
    write = fun n ->
        let doubled = n * 2
        print $"wrote {doubled}"
}
cursor.write (cursor.read ())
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
- Width and repetition are members, not hand-rolled loops:
  `Str.replicate n s` (n copies concatenated;
  0 → empty, negative raises — Seq.replicate's rule) and
  `Str.padLeft w s` / `Str.padRight w s` (spaces to a TOTAL width;
  an already-longer string is unchanged — .NET Pad semantics). The
  columnar-output idiom, printf's `%-15s` made a function:

```weir
[("name", "weir"); ("kind", "language")]
    |> Seq.iter (fun (k, v) -> print (Str.padRight 8 k + v))
print (Str.padLeft 5 "42")
print (Str.replicate 3 "-=")
```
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
// tuples
let p = (1, 2)

match p with
| (a, b) -> print $"{a + b}"
```

```weir
// literal patterns, a unit param
let v = match 1 with | 0 -> 0 | _ -> 1
let cleanup () = printerr "cleaning"
cleanup ()
print $"{v}"
```

```weir-error
// (the ! district retired: commands are ordinary statements)
if 1 > 0 then !
    let x = 1
```

```weir
// raw strings: @ verbatim ("" = one quote) and triple-quoted (bare ")
let path = @"a\raw\path"
let quoted = """say "hi" ok"""
print path
print quoted
```

```weir
// the Regex pattern: raw literal, arity-typed binder
let ver = match "v2 ready" with | Regex @"v(\d+)" v -> v | _ -> "0"
print ver
```

```weir-error
// the Regex literal is raw-only — an ordinary string is rejected
let x = match "a" with | Regex "(a)" v -> v | _ -> ""
print x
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

```weir-error
// a receipt is minted, never written: a Completed literal asserts a run
// that never happened — the error names '| complete' and the anonymous
// record a row-typed function takes instead
let r = { exitCode = 3; stdout = []; stderr = [] }
print (show r.exitCode)
```

```weir
// copy-and-update: derive, don't re-literal
type Cfg = { Host: string; Port: int }
let defaults = { Host = "h"; Port = 80 }
let tls = { defaults with Port = 443 }
print $"{tls.Host}:{tls.Port}"
```

```weir-error
// update never ADDS fields
type Cfg2 = { Host: string }
let c = { Host = "h" }
let bad = { c with Hosts = "x" }
print bad.Host
```

```weir-error
// binder arity must equal the group count — a CHECK error, not a
// silent runtime non-match
let x = match "a" with | Regex @"(\d+)-(\d+)" a -> a | _ -> ""
print x
```

## Commands and processes

- Interactive TTY tools (fzf-class) work in command pipelines — they
  draw on /dev/tty while stdio pipes; a user cancel (exit 130) RAISES
  like any nonzero exit, aborting the script at the fault.
- A command→command pipe hop is a RAW BYTE PIPE: no
  decode, no line split, no appended newline — `gzip -c f | sh -c
  "cat > out"` is byte-identical to bash. Only the chain's ENDS are
  text edges: a VALUE head feeds stdin as UTF-8 lines, and the tail's
  output becomes `seq<string>` under the usual line law when a value
  is made (`$()`, reifiers, `|>`) — decoded as UTF-8 with a BOM
  skipped, except that a UTF-16/32 byte-order mark at offset 0
  selects THAT decoding for the whole capture (a binary stream
  starting `FF FE` is not text to capture — keep it in the byte
  pipe). A failing stage raises at the
  LEFTMOST fault.
- A bare STATEMENT command at a tty INHERITS stdout:
  the child sees the terminal, so tools colour
  under weir, and editors and pagers work. So does a command in a
  `within`/`match`/function block body and a statement chain's TAIL
  (`git log | less` pages, `xs | fzf` picks). Every
  VALUE form keeps the pipe — `cmd |> print`, `$()`, `| complete`,
  reifiers; `let x = vi f` CAPTURES, so an editor goes in statement
  position. For colour in a CAPTURED form use the tool's own env
  convention: `let c = Env.ofPairs [("FORCE_COLOR", "1")]` then
  `$c(cmd | complete)`.
- At the REPL, `^C` stops what the evaluation is waiting on and the
  session returns to the prompt; a `repeat` or a held scope takes the
  first `^C` as its stop request. See docs/repl.md.
- Bareword heads run externals: `git status` works at a statement head.
  Builtins shadow PATH (`ls` is typed rows, `seq<FileRow>` — files AND
  subdirectories: `name`, `kind` (`FileKind` = `Regular | Directory |
  Symlink`; `where (fun f -> f.kind == Directory)`), `target` (`Some`
  for a symlink, `None` otherwise), `bytes` (`0 B` for a directory),
  `modified` (the last-write `Instant`: `where (fun f -> Instant.now
  () - f.modified < 1h)`), `hidden`, `path`). `name` is for MATCHING
  and display, `path` for handing to `File.*`. Rows come back SORTED
  by name — ordinal, like `Dir.list`/`Path.glob`/`Env.vars`
  (case-sensitive, uppercase first; never the locale). Narrow facts
  are QUERIES, not columns: `File.mode p` gives `Some "rw-r--r--"`
  (`None` on Windows), so the 0600 check that should precede
  `File.readSecret` is `File.mode p == Some "rw-------"`;
  `File.isExecutable p : bool` is the owner execute bit (never
  substring-match the mode text). Both follow symlinks and raise on a
  missing path. `^ls` forces the external — use `^` only at a REAL
  conflict (a binding/alias shadows the tool you mean); a head that
  checks bare has no conflict. Builtins WITHOUT a qualified spelling
  (`cd`, `pwd`, `print`, `printerr`, `show`, `exit`, `fail`, `not`,
  `fst`, `snd`) are RESERVED binder names — the
  checker refuses a binding; bare aliases (`max`, `find`, `item`…)
  stay bindable because the qualified member survives, and so do `id`
  and `ls` (`Dir.stat "."` is its escape).

```weir
// ls binds since Dir.stat exists — the qualified escape survives
let ls = "shadowed"
print ls
let n = Dir.stat "." |> Seq.length
print $"{n >= 0}"
```
```weir-error
// params reserve too
[1; 2] |> Seq.map (fun print -> print)
```

```weir
// range slicing: inclusive, clamping, on seqs and strings
let xs = [10; 20; 30; 40]
xs[1..2] |> Seq.iter print
print "abcdef"[1..3]
```

```weir-error
// weir indexes without the dot
let xs = [1; 2; 3]
print $"{xs.[0]}"
```

```weir-error
// a Map is not indexable — Map.get is the spelling
let m = Map.ofPairs [("a", 1)]
print $"{m["a"]}"
```

```weir-error
// isDirectory retired with the kind reshape — the error teaches
// the replacement, not "unknown field"
ls |> Seq.where _.isDirectory |> Seq.iter (fun f -> print f.name)
```
```weir
// a symlink carries its target; everything else says None. The link
// step's exit is DATA (ln cannot link everywhere), and relative
// paths keep the command line platform-clean
within tmp d
    within cd d
        File.write "plain.txt" ["x"]
        let _linked = sh -c "ln -s plain.txt link 2>/dev/null" | complete
        ls |> Seq.where (fun f -> f.kind == Symlink) |> Seq.iter (fun f -> print $"{f.name} -> {f.target |> Option.defaultValue "?"}")
        let plain = ls |> Seq.find (fun f -> f.name == "plain.txt")
        print $"{plain.target}"
```

```weir
["x"] |> File.write "lssort-B.txt"
["x"] |> File.write "lssort-a.txt"
ls |> Seq.where (fun f -> f.name |> Str.startsWith "lssort-") |> Seq.iter (fun f -> print f.name)
```

  (prints `lssort-B.txt` then `lssort-a.txt` — ordinal order, the
  uppercase name first.)
- Discovery: `ls` gives the cwd's rows, `Dir.stat p` a NAMED
  directory's rows (same rows, same order), `Dir.list p` its paths
  (`seq<string>` — what `File.*` and argv want), `Path.glob` pattern
  strings (a trailing `/` matches directories only, each shown with its
  slash: `Path.glob "*/"` is `a/`, as in bash). A glob's pattern is
  WRITTEN AT THE CALL — a literal or `$"{dir}/*.md"`; a hole's value
  matches as it is, never as a pattern, and `Path.glob p` is a check
  error (`Path.globPattern p` for a pattern that is data).
  `File.stat p` is the
  one-path bridge — `ls`'s OWN row, so `Path.glob ... |> Seq.map
  File.stat` filters a glob on any row field. It describes a symlink
  ITSELF (`kind == Symlink`, `target Some` — a dangling link is a row,
  not an absence), where `File.*` reads FOLLOW the link and `**` skips
  symlinked dirs. Raises when absent, naming the resolved path.

```weir
// the bridge: glob's strings become ls's rows — filter on any field
let d = Path.newTempDir ()
["x"] |> File.write $"{d}/a.md"
Path.glob $"{d}/*.md" |> Seq.map File.stat |> Seq.where (fun f -> Instant.now () - f.modified < 1h) |> Seq.iter (fun f -> print f.name)
Dir.deleteAll d
```

```weir-error
// 'File' alone is a module, not the row-maker — that is File.stat
Path.glob "*" |> Seq.map (File)
```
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
```weir-error
// the sink needs its file
echo hi | into
print "unreached"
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
- Nonzero exit RAISES when the stream is forced. A REIFIER is a `|`
  stage that turns a command's run (or a whole chain's) into a value;
  the output is captured when the value contains it, streams when you
  only get the exit status, and is discarded by succeeds: `cmd | succeeds` is a
  BOOL (silent — a predicate's output IS its result); `cmd | orFail
  "msg"` STREAMS and raises `msg (exit N)` on nonzero, unit on
  success — THE assert idiom, legal as a statement and in
  interior lines; `cmd | exitCode` STREAMS and gives the code as INT,
  never raises — bind it or match it (`| 130 ->` for cancels); a
  bare/`$()` position is a teaching error ($() captures — use
  `| complete` there). `cmd | exec` REPLACES the weir process with the
  command (execve — keeps weir's pid, the container
  entrypoint spelling); it NEVER returns, diverging like
  `fail`/`exit`, so it is a legal bare statement and cannot take a
  piped stdin. Inside ANY resource scope — `within
  tmp/proc/lock/serve/cd/env`, a bare `within … always` — it is a
  CHECK error (the replaced image would skip
  the teardown — close the scope first), through helper calls and
  fan-out arms too. `cmd | line` reifies a one-value CLI to its single trimmed
  line of stdout as a `string` — the
  `$(cmd) |> Seq.exactlyOne` idiom for `az … -o tsv`/`git rev-parse`;
  it raises on a nonzero exit or on 0-or-2+ lines, and composes with
  the env sigil (`$e(cmd | line)`) and a value head. `cmd | text` is
  the multi-line sibling: the whole stdout as one
  `string` (joined with newlines, trailing blank lines dropped, raises
  on nonzero) — for `Str.*` on command output, instead of
  `r.stdout |> Str.join "\n"`. `cmd | into path` is the FILE SINK,
  a shell's `>`: the file (created, or replaced) is the
  last program's own stdout, bytes exactly as produced, any size —
  `curl -s $url | into "a.bin"`, `tar c src | gzip | into "src.tgz"`.
  `| into append path` is `>>`. The path is ONE atom (a string, a
  `$"…"`, a name, a parenthesized expression). It is unit — a
  statement — raises on a nonzero exit, takes a value head's stdin and
  an env prefix like the others, and is refused inside `plan`. A weir
  VALUE goes to a file with `|> File.write` (lines) or
  `File.writeBytes`. `cmd | bytes` is the RAW CAPTURE:
  stdout as `Bytes`, exactly as written (`openssl
  rand 32 | bytes`, `curl -s $url | bytes |> Bytes.sha256`) — in
  memory, under the capture cap, so a large output belongs in a file
  (`| into`); raises on a nonzero exit.
  **`succeeds` is
  exitCode == 0, exactly** —
  for tools whose nonzero codes AND output are both data (grep,
  fzf), use `| complete` and read the record. An `if`/`elif`
  CONDITION takes the chain inline: `if test -f $p | succeeds then`
  (`then` ends the argv only there — quote `"then"` to pass the word;
  the checker demands bool, so a bare streaming chain errors naming
  it). Bind first when the verdict is used twice.

```weir-error
// exec inside a resource scope is a check error — the replaced image
// would skip the scope's teardown; close the scope, then exec
within tmp d
    sh -c "echo replaced" | exec
```
  Full inspection: `cmd | complete` gives a `Completed` record, `{ ok; exitCode;
  stdout; stderr; elapsed }` — `ok` is `exitCode == 0` (the `succeeds` law), so `if
  r.ok then …` reads; a tool whose nonzero codes mean something (grep's 1)
  reads the code. `elapsed` is the run's `Duration` (start to exit with the
  output captured, monotonic clock); `to json`/`to yaml` write it
  as integer milliseconds. RECEIPTS ARE READ-ONLY:
  `Completed`, `FileRow` (`ls`/`Dir.stat`/`File.stat`) and `HttpResponse`
  (`Http.send`) are minted by the runtime only — a record literal (bare or
  `Completed { … }`) or a `{ r with … }` is a check error naming where the
  value comes from; a function over their fields is row-typed, so a test
  passes an anonymous record (`{| exitCode = 3 |}`). A COMPUTED argv
  splats into the chain —
  `$author(git commit-tree $@argv | complete) |> _.stdout` (literal
  head, splatted argv, sigil env; works with every reifier,
  value-headed and interior lines too — except `exec`, which refuses a
  value head). `print ()` is silent (unit
  prints nothing — the rule that lets orFail sit in effect
  positions).
- Command chaining: `cmd | and <rest>` / `cmd | or
  <rest>` are bash's `&&`/`||`. `| and` runs the right only if the left
  SUCCEEDED (the left raises on failure, so the right is skipped); `| or`
  runs the right only if the left FAILED (its nonzero exit is the branch,
  no raise). Both STREAM and yield unit; the RHS is a full command line,
  so they chain (`a | and b | and c`) and a builtin like `cd` is a legal
  operand (`mkdir d | and cd d`). Right-associative. MIXING `and` and
  `or` in one chain is an ERROR — write the branch as
  `if a | succeeds then b else c`. `| or`'s left is an external
  command or a pipeline, never a builtin (it raises rather than
  exit-codes). A reifier can't end the chain (`| exec` is the
  exception), nor can `| and`/`| or` follow a reifier (use `if a |
  succeeds then`). A weir VALUE has no exit code, so `<value> | and
  …`/`| or …` (and `<value> | line` or any reifier) is a parse error;
  branch on a value with `if`.

```weir
sh -c "exit 1" | or echo "fell back"
echo built | and echo linked
```
- Capture is IN MEMORY: `| complete` holds the whole output as one
  byte buffer + line offsets (~2x the text in RSS; lines decode
  per pull). Unbounded output is still unbounded — for gigabyte or
  endless children STREAM it (`|> Seq.iter`, `| File.write`) instead
  of capturing; the ceiling is the box, and a single capture past
  ~2 GiB is a located error naming the command, never a truncation.
  `| succeeds` reads and discards the output, so
  it holds nothing and has no cap. `Seq.freeze` on decoded lines re-pays string overhead — force
  what you need, not the world.
- Typed output: `... |> from json T` needs
  `type T = { field: ty; ... }` declared first (exact field set) — OR
  the shape written inline: `from json {| ip: string |}` (and
  `seq<{| ... |}>` for a top-level array). Reach for the anonymous
  form to read a FOREIGN shape once; declare a type for your own data
  and anything reused. Same-shape anonymous types are one type; a
  declared record with the same fields stays a different (nominal)
  type. The shape NESTS — anywhere a type is written, including
  fields of `{| … |}` and of declared records
  (`{| a: {| b: int |} |}`, `{| rows: seq<{| id: string |}> |}`).
  The LITERAL writes the same shape: `{| key = k; n = 3 |}` builds a
  value (heterogeneous fields, unlike a `Map`) that unifies with the
  adapter shape of the same fields. Every field needs a CONCRETE type
  at the literal. No punning (`{| key |}`), no empty `{||}`.
  EXTENSION is `{| r with f = v; … |}`, F#'s form: a NEW
  anonymous record holding every field of `r` (a declared or an
  anonymous record) plus the named ones; naming a field `r` has
  replaces it, and may change its type. `r`'s type must be KNOWN
  there — a lambda's parameter is, where a typed seq flows in
  (`xs |> Seq.map (fun r -> {| r with n = 1 |})`); an untyped
  parameter (`let f r = {| r with n = 1 |}`) is refused. The
  plain-brace update keeps the shape and the type instead: `{ r with
  n = 4 }` never adds a field.

```weir
let x = ["{\"a\": {\"b\": 1}}"] |> from json {| a: {| b: int |} |}
print x.a.b
```

```weir
type Book = { title: string; year: int }
let books = [{ title = "Emma"; year = 1815 }; { title = "Ulysses"; year = 1922 }]
let rows = books |> Seq.map (fun b -> {| b with age = 2026 - b.year; title = Str.toUpper b.title |})
rows |> Seq.iter (fun r -> print $"{r.title} {r.year} {r.age}")
```

```weir-error
// the source's type is not known at the literal: nothing says what r holds
let widen r = {| r with n = 1 |}
print "unreached"
```

```weir
// the write-side mirror: a one-off object needs no declaration
let key = "xxxx-111"
{| key = key; n = 3 |} |> to json |> Seq.iter print
```
```weir-error
// no punning — a field is spelled out
let k = 1
let x = {| k |}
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
```weir-error
// bare, the keyword refuses — and the error names the attribute
type Bad = { type: string }
```
  `from json T` reads ONE DOCUMENT -> `T` (any number of lines — a
  pretty-printed body pipes straight in); `from json seq<T>` reads a
  top-level ARRAY document -> `seq<T>` (the list-endpoint shape);
  `from jsonl T` reads one document per element -> `seq<T>` (NDJSON).
  The DECLARED type decides what the top level must be — nothing
  sniffs the input. The write side mirrors it:
  `value |> to json` writes ONE minified document (a record is an
  object, a seq an ARRAY — building the one line forces the seq);
  `xs |> to jsonl` writes one document per element, lazily — the
  streaming form. Strings escape only what JSON requires — `<`, `&`,
  `'` and non-ASCII stay raw (astral chars as a `\u` pair). Every adapter pairs with its own name across the
  arrow: `to json |> from json T`, `xs |> to json |> from json
  seq<T>`, `xs |> to jsonl |> from jsonl T`.
  A TAGGED UNION crosses the wire: `[<Tag "kind">]`
  on a union declaration names its string discriminator field, and
  the union is then admitted at BOTH formats — top level, record
  field, seq element, `Map` value. Reading peeks the tag and picks
  the case (internal tagging — the tag sits AMONG the payload's
  fields, k8s's shape); each case carries a declared RECORD (or
  nothing — a tag-only document); `[<Wire "v">]` on a case overrides
  its tag value; ONE `[<Other>]` case (`of string` receives the raw
  tag, or nullary) makes the union OPEN-WORLD — unmatched kinds land
  there instead of erroring, and your match handles them visibly. No
  `[<Other>]` = closed: an unmatched tag errors naming the cases; a
  MISSING tag field always errors (malformed, not unknown). Writers
  reinsert the tag FIRST; an `[<Other>]` value refuses to write
  (nothing faithful). `from jsonl KDoc` therefore dispatches MIXED
  NDJSON, `from json seq<KDoc>` a mixed array. An untagged union
  stays refused, the error naming `[<Tag>]`.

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

```weir-error
// the payload law: a tagged case carries a declared record or nothing
[<Tag "kind">]
type Bad = C of int
```
  The field law is RECURSIVE: a field is a scalar (`int`, `float`,
  `string`, `bool`, `Uuid`), an `Option` of an admitted type, a record whose
  fields are all admitted, a `seq` of an admitted type, a
  `seq<string * T>` mapping (an object whose keys are DATA — k8s
  `data`/`labels`: reads as pairs in document order, writes back as
  ONE object, an empty one `{}`), a
  `Map<string, T>` of one, or an opaque `DNode` —
  any subtree read whole and written back as the JSON it denotes.
  AT THE WIRE a `Map`'s keys are strings ONLY (a
  `Map<int, …>` field, slot or `to json` teaches the conversion). The
  whole document can be the map: `from json Map<string, T>`
  (`jsonl` refuses — a map is ONE object; `yaml` takes
  no `Map` at all — use `seq<string * T>`). INSIDE a program `Map<K,
  V>` takes any key with equality — int, string, bool,
  Duration, Size, Instant, Uuid, Bytes, Secret, and unions, tuples
  and records of those; a `float`, seq, function or `Map` key
  refuses. Key order is deterministic — scalars as `Seq.sort` orders
  them, union cases by case NAME, not declaration order (`Error`
  sorts before `Ok`); see docs/reference/types.md#key-order.
  Duplicate keys last-win.
  `Map` surface: `ofPairs`
  (last-wins) / `pairs` / `keys` / `values` (key-sorted) / `get`
  (raises, naming the key) / `tryGet` / `has` / `add` / `remove` /
  `count`; no `m[k]` indexing — `Map.get` is the spelling; `==` is
  not defined for maps.

```weir
type Level = Error | Warn | Info
let hits = [Warn; Info; Warn; Error] |> Seq.countBy id |> Map.ofPairs
hits |> Map.pairs |> Seq.iter (fun (l, n) -> print $"{l}={n}")
print $"{Map.ofPairs [((2, "b"), 1); ((1, "z"), 2)] |> Map.keys}"
```

```weir-error
let m = Map.ofPairs [(0.5, "half")] // a Map key needs equality; floats have none
```

```weir-error
let m = Map.ofPairs [(1, "one")]
m |> to json |> Seq.iter print // JSON object keys are strings — show the key first
```

  A self-referential record
  refuses at check, naming its cycle. An `Option` field reads a
  missing key OR an explicit `null` as `None` — at EVERY depth (a
  `null` element under `seq<Option<int>>` is `None`); a required
  field that is missing or `null` errors, naming the fix — a missing
  ARRAY too: absence is `Option`'s job, `[]` is not guessed. `to json`
  OMITS a `None` field's key (matching `gh`/`kubectl`) but writes
  `null` for a `None` array ELEMENT (a slot cannot be omitted).
  `Args.load`/`Env.load` stay FLAT — a CLI flag or env var is a
  string; nesting has no spelling there.
- YAML is the TREE boundary: `from yaml T` reads ONE document (a
  mapping) -> `T`; `from yaml seq<T>` reads one top-level SEQUENCE
  document -> `seq<T>`; `from yaml stream T` reads a `---` STREAM — N
  documents, EACH as T -> `seq<T>` (a k8s apply file
  is `from yaml stream KDoc` over a tagged union); the one-document
  forms refuse a stream naming the stream spelling. The field law is
  JSON's, minus `Map` (use `seq<string * T>` for labels). The write
  side pairs the same way: `value |> to yaml` writes
  ONE document (a record is a mapping, a seq a SEQUENCE document, a
  pair-seq ONE mapping); `xs |> to yaml stream` writes one document
  per element. `None` fields omit. `DNode`
  (`DStr`/`DInt`/`DFloat`/`DBool`/`DNull`/`DSeq`/`DMap`; `DMap [("k",
  DStr "v")]`) render directly; record fields render in DECLARATION
  order. THE SUBSET: bool is EXACTLY true/false;
  `null`/`~`/an empty value is `None`, quoted `"null"` a string;
  numbers are YAML 1.2 core (a LEADING ZERO,
  `0644`, refuses into an `int` field — write `0o644`, `644`, or quote
  it; a `DNode` keeps such a number's text); indentation is SPACES
  only; literal block scalars `|`/`|-` and multi-line quoted scalars
  read; anchors, POPULATED flow collections (`{a: 1}`, `[1, 2]` —
  only the empty `{}`/`[]` read) and folded `>`/`|+` scalars reject.
  Number text, quoting on write and layout:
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
- `yaml patch` — edit YAML you did not fully declare:
  `Yaml.parse` reads ONE document into `DNode` (typeless —
  undeclared keys included, where `from yaml T` would drop them on a
  rewrite), and `Yaml.merge` applies a `yaml patch` block: the patch's
  STRUCTURE is the address (no path language). Maps upsert
  recursively; a seq appends-if-absent, or upserts by the marker
  line's `by=<key>`; scalars replace; the `$-` TOMBSTONE removes
  (value position = the key; `- $- <content>` = the matching item).
  A patch types as `YamlPatch` and does NOT render (`to yaml` refuses
  at check); `$-` is refused outside a patch block; `patch` ×
  `schema=` refuse. The file round-trip is composition:
  `File.read f |> Yaml.parse |> Yaml.merge p |> to yaml |> File.write f`.
  See docs/reference/adapters.md, "Editing YAML".
- The typed-boundary TIERING: `#infer`/`inferShape`
  SCAFFOLD from a sample (they see only what the sample had); a
  published JSON Schema is a CONTRACT — `weir schema types
  <name>` (CLI, after `weir schema add … --as <name>`) generates a
  user-owned decl-only module at `.weir/types/<name>.weir`; import it
  with `import "weir:<name>" as X` (the slot takes `X.Name`, or the
  bare name while no other import declares it). Where the schema
  cannot decide (a mixed-kind field drafts `DNode`; validation keywords
  are accepted but NOT enforced) the file carries a `// note:` line,
  never a silent guess — the mapping is in docs/tooling.md, "Types
  from a schema". `from table` stays the tier for tools with no schema
  at all.
- `Json.inferShape`/`Yaml.inferShape`/`Table.inferShape : seq<string>
  -> string` draft named `type` declarations from a SAMPLE
  and return the declaration TEXT (top record `Root`)
  — a draft you own and edit, NOT check-time inference (check never
  evaluates, `from json`/`from yaml`/`from table` never sniff). The
  REPL's `#infer <source> |> from <json|jsonl|yaml|table|csv> as
  <Name>` injects the drafted types into the session; `from … as
  <Name>` is a DIRECTIVE spelling only — in a script, declare the type
  and write `from <fmt> <Name>`.
- REPL-ONLY surface — never in a script or `-e`: the directives
  `#infer`, `#save <path>`, `#alias name = cmd [args...]`, `#help
  <Module>`, `#find [query]`, `#history [N]`, `#keys`, `#echo`,
  `#types`, `#quit`, and the init file (`weir/init.weir`: first line
  `#init`, then declarations, imports, `#alias` lines and one
  `#session { cwd; env; logLevel; echoCap; prompt; continuationPrompt
  }` block; `weir check init.weir` checks it). See docs/repl.md.

```weir
let sample = ["{\"id\": 1, \"tags\": [\"a\"]}"]
print (Json.inferShape sample)
```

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
  The older names still read: type `Yaml`, cases `YStr` … `YMap`.
- TOML is a READ-ONLY typed boundary: `from toml T` reads
  ONE document (TOML 1.1, so 1.0 too) into a record or tagged union —
  the YAML field law (records, seqs, `Option`, `[<Wire "key">]`,
  codecs); `seq`/`stream`/`Map` tops refuse (the document is a table).
  Arrays of tables (`[[bin]]`) are `seq<record>`. A `string` field
  takes a TOML STRING only: a number or boolean there refuses.
  A date/time reads as
  its TEXT (`[<Iso8601>]` takes an offset date-time into `Instant`; a
  local date-time, date or time has no offset and refuses there);
  `inf`/`nan` parse but refuse into a `float` field. Duplicate keys and
  re-defined tables are located errors. No `to toml`.
- XML is a READ-ONLY typed boundary: `from xml T` reads
  one document into `T` (point it at a `.csproj`/`.slnx`). The root
  element is the top record; a field name matches a CHILD ELEMENT by
  LOCAL name (a default `xmlns` — MSBuild's — is stripped, so field
  names stay plain); `[<Attr>]`/`[<Attr "Include">]` reads an
  ATTRIBUTE (the unprefixed one, else a lone prefixed one; never an
  `xmlns` declaration);
  `[<Elem "ProjectReference">]` names the REPEATED child a
  `seq< >` field reads (default: the element type's name for
  `seq<record>`, the field name for `seq<string>`); a nested record
  reads a child element. Every leaf is TEXT — a field is `string`,
  `Option<string>` (present-or-absent), a record, or a `seq` of a
  string-or-record; a numeric/bool field is declared `string` and
  converted (`Str.toInt`), the checker teaches it. `[<Attr>]` fits only
  `string`/`Option<string>`, `[<Elem>]` only a `seq`, the top level is
  one root (`from xml seq<T>` refuses — a repeat is a `seq< >` field),
  and there is NO `to xml`. `Bytes` read too (`File.readBytes p |>
  from xml T`, decoded by BOM, else the declared encoding, else
  UTF-8). REFUSED, never guessed: a DTD, an element
  that repeats under a non-`seq` field, a text field over MIXED
  content, an attribute under two prefixes.
  Encodings and limits:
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
- CSV is a typed boundary both ways: `from csv T`
  reads RFC 4180 comma-separated records into row records, yielding
  `seq<T>` (`File.read "orders.csv" |> from csv Order`); `to csv`
  writes a seq of records back (`rows |> to csv |> File.write p`),
  lazily. COMMA ONLY, and the first record is the HEADER, required. A
  field reads the column named for it — a table's rule: the normalized
  names match (`orderId` reads `Order ID`), `[<Wire "HEADER">]` matches
  verbatim; a column spelled exactly as the field wins, and two columns
  that only match it loosely refuse. An element holding line breaks is
  several lines. A cell may be QUOTED: inside, a comma is data, `""` is one
  quote, and a line break belongs to the cell (a record can span
  lines). Cells are `string`/`int`/`float`/`bool`/`Uuid`/`Secret`, or
  `Option` of one; an `Instant`/`Duration`/`Size` field needs the wire
  attribute it needs for json (`[<Iso8601>]`, `[<Millis>]`,
  `[<ByteCount>]`…); a validated type over one of those is its
  payload's cell (`validate` runs; the error names line and column);
  records, seqs and unions are refused at CHECK. An EMPTY cell is None
  for an Option, `""` for a string, an error elsewhere. An EMPTY LINE
  is skipped; a line of spaces is a record. A column no field names is
  ignored (an empty or repeated header too); a field with no column
  must be an Option. Nothing is guessed: a wrong cell count, an
  unparseable cell, a stray or unclosed quote raises naming line and
  column. `to csv` writes the header (an empty seq: the header alone)
  then a record per element, columns in the type's DECLARED field
  order (an anonymous record's: alphabetical), quoting a cell that
  needs it; None is an empty cell; a `Secret` field is refused at
  CHECK. No `seq`/`stream`/`Map` around the type; a generic record's
  instance (`from csv Row<string>`) is fine. `#infer <src> |> from csv
  as Row` drafts the record.

```weir
type Order = { orderId: int; customer: string; qty: int; note: Option<string> }
let orders = ["Order ID,customer,qty,note"; "1,\"Smith, J.\",3,rush"; "2,Lee,10,"] |> from csv Order
orders |> Seq.iter (fun o -> print $"{o.orderId} {o.customer} {o.qty} {o.note}")
orders |> Seq.where (fun o -> o.qty > 5) |> to csv |> Seq.iter print
```
```weir-error
// a row with the wrong number of cells is an error, never a guess
type P = { a: int; b: int }
["a,b"; "1,2,3"] |> from csv P |> Seq.iter (fun p -> print $"{p.a}")
```
- ALIGNED TABLES are a read-only typed boundary:
  `from table T` reads kubectl/docker-style output — one header row,
  aligned data rows — into row records, yielding `seq<T>`
  (`kubectl get po |> from table Pod`). Columns slice at HEADER
  OFFSETS, never whitespace runs, so a spaced value (`Up 2 hours`)
  survives; a header boundary is a run of 2+ SPACES (`CONTAINER ID`
  is ONE column). A row whose text RUNS ACROSS the start of a column a
  field reads (right-aligned `df`/`ps` output) is REFUSED, never cut
  in two. A field matches its header by normalized name,
  case-insensitively on the alphanumerics (`podTemplateHash` reads
  `POD-TEMPLATE-HASH`); `[<Wire "HEADER">]` matches a raw header
  verbatim. Cells trim and type by the field —
  `string`/`int`/`float`/`bool`, and an `Option` field reads an EMPTY
  cell or exactly `<none>` (the kubectl idiom) as None; a required
  field refuses an absent cell naming the Option repair. Extra columns
  are ignored, blank lines skip, a header-only table is the empty
  seq, an `az … -o table` dashes row is skipped, and every error is
  located. Rows are already plural — no `seq`/`stream`/`Map` wrap —
  and there is NO `to table`. `table` stays an ordinary identifier
  elsewhere. `#infer <src> |> from table as Pod` / `sample |>
  Table.inferShape` draft the row record from a live sample. See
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
- `<<<` / `$<<<` heredoc blocks: line-end `<<<` opens
  the PLAIN multiline literal — every byte below the marker is
  content (`$` and `{` included), interior blank lines and deeper
  indentation survive (relative to the first line; TRAILING blanks
  clip; indentation is SPACES ONLY in every block;
  a `//` line is content too), and the value
  is `seq<string>`, one element per line (compose with `File.write`,
  pipes, `Seq`). `$<<<` is the interpolated twin with EXACTLY the
  string forms' hole rules: `{expr}` substitutes, `{{`/`}}` are
  literal braces, `$` STILL stays a byte (shell `$VAR` text passes
  through untouched). `$$<<<` is the SPLICE twin for templating
  brace-heavy text (JSON/config): `$name` /
  `${expr}` substitute, `$$` is a literal `$`, and `{`/`}`/`"` are ALL
  literal. It substitutes raw like any template — reach for `to json`
  from a record/`{| … |}`/Map when a value is untrusted. Any line
  ENDING in the glyph arms a block (no indented block below is an
  error). Canonical: the marker on the head line — `let x = <<<`,
  `then <<<`, `else <<<`, `| pat -> <<<`. A block is
  never a trailing ARGUMENT (`File.write p <<<` is an error naming
  the repair): start with the block and pipe it on its closing line,
  `|> File.write p` — a `|>` on the line that closes the block (at or
  left of the marker) composes with the whole block. The `yaml` block
  behaves the same (its value is a `DNode`).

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

- Commands are ordinary statements inside any block:
  `if clean then` + indented `git checkout
  main` / `git pull` lines just works, and a match arm
  body takes them too. An `else`/`elif` ends a
  then-body's command — `if ok then git pull else
  git fetch` is two commands (one line or indented); quote it
  (`"else"`) to pass the word as argv there. A command line runs to
  its end — `;` is argv there — so a command shares its line with no
  other statement: one command per line.
- The glyph law: weir has no `!`-negation — negation is the word
  `not`. And no `\`-escape for commands — `^ls` forces the PATH
  binary.
- Modules & imports (share code between scripts): a file that starts
  with `module` (or `module Name`) is a MODULE — importable,
  declaration-only (`type`/`let` only, no commands or bare
  expressions), not runnable. A module `let` that RUNS a command at
  import is refused (a reifier, `$(… | line)`, `|> Seq.freeze` — wrap
  it in a function: `let v () = …`); a
  LAZY command `let` (`let gl = git log -n 10`) is a value — binding
  it spawns nothing, each use runs it — and is allowed.
  Import it with `import "./lib/x.weir"` (a
  literal path, relative to the importing file's REAL location;
  imports go first by convention, but a later `import` works — its
  alias is in scope from its line on) or `import
  "./lib/x.weir" as X`; the alias defaults to the module's declared
  name (or the capitalized filename). Access is ALWAYS qualified:
  `X.helper`, `X.Ctx` types cross the boundary; a member named like a
  builtin (`Doc.Text`, `M.id`) exports too, reached qualified.
  THE EXPORT RULE: a
  SIGNATURE line — `let helper : int -> int` with NO `=` — declares a
  member's type AND exports it; the signature IS the export. An
  unsigned member is module-PRIVATE (importing one errors with the
  exact signature to add, inferred type included). The implementation
  follows as its own plain `let helper n = …`, annotation-free: the
  signature's types flow INTO its checking, and a generic sig (`'a ->
  'a`) is honoured — an impl that pins `'a` refuses as less-general.
  The sig precedes its impl; a sig without an impl is a check error.
  `///` docs live ON the signature line. A type exports with `pub type
  T = …`; a plain `type` is module-PRIVATE (importers
  cannot name it, build it or match its cases). A signature naming a
  private type, or a `pub type` holding one, is a check error; `pub`
  outside a module refuses. A file named `*.test.weir` sees ALL of a
  module it imports by path — unsigned members, private types and
  their cases — so private code is tested without exporting it;
  a vendored `weir:` module shows it only its
  exports. SCRIPTS REFUSE the signature form. An imported type
  is `X.Ty` in ANY type position — signature,
  field, case payload, the adapter slot (`from json X.Cfg`,
  `seq<X.Cfg>`), `Env.load`/`Args.load`, the literal `X.Cfg { … }` —
  and its bare name works while ONE import declares it. Two imports
  declaring one name (`A.Cfg`, `B.Cfg`) are two types; the bare `Cfg`
  then refuses, naming both spellings. A local `type` keeps the bare
  name over an import below it. A bare `{ ... }` literal still works
  when exactly one record in scope has those fields. A type a module
  imports crosses to ITS importers with the signatures that mention
  it (fields, show, `==`, match all work), but no `B.Pt { … }` literal
  through the re-exporter. Imports are transitive; a shared module is
  checked once and its body RUNS once per program; an
  import cycle, running a module, importing a non-module, a
  self-import and a missing file are named check errors. Resolution
  is check-time — nothing loads at runtime. The REPL prompt and `-e`
  import too, relative to the session's cwd. See
  docs/reference/modules.md.

```weir
// a module: the signed member exports, the unsigned one is private
[
    "module Msig"
    "pub type Verdict = Good of int | Bad"
    ""
    "let raw n = n + 1"
    ""
    "/// grade a score"
    "let grade : int -> Verdict"
    ""
    "let grade n = if raw n > 61 then Good n else Bad"
] |> File.write "msig-lib.weir"
```

```weir
import "./msig-lib.weir" as M

match M.grade 90 with
| Good n -> print $"good {n}"
| Bad -> print "bad"
```

```weir-error
// unsigned = module-private; the error names the signature to add
import "./msig-lib.weir" as M
print (show (M.raw 1))
```

```weir
// two imports, one type name: each reached qualified
["module"; "pub type Cfg = { name: string }"] |> File.write "qtn-a.weir"
["module"; "pub type Cfg = { name: string; port: int }"] |> File.write "qtn-b.weir"
```

```weir
import "./qtn-a.weir" as A
import "./qtn-b.weir" as B
let a = A.Cfg { name = "x" }
let b = ["{\"name\": \"y\", \"port\": 1}"] |> from json B.Cfg
print $"{a.name} {b.port}"
```

```weir-error
// the bare name two imports declare refuses, naming A.Cfg and B.Cfg
import "./qtn-a.weir" as A
import "./qtn-b.weir" as B
let c = ["{}"] |> from json Cfg
```

```weir
// an imported case in patterns, bare or qualified
["module"; "pub type Ref = Ref of string"] |> File.write "qcp-a.weir"
["module"; "pub type Ref = Ref of int"] |> File.write "qcp-b.weir"
```

```weir
import "./qcp-a.weir" as A
import "./qcp-b.weir" as B
let (A.Ref name) = A.Ref "main"
let depth (B.Ref n) = n
let typed = match A.Ref "dev" with | Ref r -> r
print $"{name} {depth (B.Ref 2)} {typed}"
```

```weir
let clean = not (1 == 2)
if clean then sh -c "echo acting"
```

```weir-error
// no \-escape for commands; ^ls is the force spelling
\ls
```

- The capture sigil works ANYWHERE in expressions: `$(git branch)`
  captures output (`seq<string>`, pipes onward) where a bare command
  would run (an arm, a lambda body, a `for` source). On a `let` RHS
  prefer the bare chain (`let b = git branch |> Seq.head`); a command
  meant to RUN is just written as a statement — `if clean then` +
  indented bare command lines just works. Interiors are ordinary command chains (splices, pipes,
  `| complete`). `!` is NOT bash history/extglob and `;` still does
  not chain inside them.
- A `let` RHS takes command lines in every STATEMENT context
  — top level, param-ful included
  (`let f r = git rev-parse $r |> Seq.exactlyOne`), and any body where
  statements sequence: if/elif/else, `for`, match arms, every `within`
  kind and its `always` block, and lambda bodies.
  `let files = git ls-files` binds `seq<string>`;
  `let r = git status | complete` binds the record. Externals only —
  builtins stay functions there (`let w = cd target` applies the
  BINDING target). The carve-outs are EXPRESSION positions: paren
  interiors, where a command-shaped RHS teaches `$()`. The bare
  single-line `let ... in` is NOT one — `let n = echo a b in n` runs
  the command, the bareword `in` ending its argv;
  quote `"in"` to pass it. Only a `let` earlier
  on the SAME line takes the `in`: on any other command line, in any
  block, `in` is an argv word (`echo building in release mode`).

```weir
[1] |> Seq.iter (fun _ ->
    let r = sh -c "echo ok" | complete
    print r.exitCode)
```

```weir-error
// inside parentheses, a command needs $(…) on a 'let' RHS
print (show (let r = sh -c "echo x" | complete in r.exitCode))
```
- Tuples: `(a, b)` literals, `int * string` types, `| (x, y) ->`
  patterns (arity 2+). Coverage composes per component: arms covering
  every `(true, _)`/`(false, _)` or `Some`/`None` pair complete the
  match with no catch-all. `Seq.pairwise : seq<'a * 'a>`, `Seq.zip`.
  Destructure ANYWHERE irrefutable: `let x, y = pair`,
  `let (k, _) = pair`, `fun (k, v) -> ...` (parens required on
  params). A SINGLE-case union's constructor is irrefutable too
  (`type W = W of int` then `let un (W x) = x`), an imported one included
  (`let (X.W x) = w`, or bare). Refutable patterns in binders are errors —
  use match.
- Irrefutable RECORD patterns destructure at every
  binding position — `let { names = n } = c`, params (bare, no parens
  needed), lambdas, match arms (the `when` guard does the testing),
  `for` binders. The literal's spelling exactly; PARTIAL field mention
  is the point. A param destructuring types by ROW: it accepts ANY
  record carrying the fields. Match scrutinees do NOT need a known
  record type — `let h p = match p with | { name = n } -> n` types and
  generalises like `let g { name = n } = n`, and arms ACCUMULATE their
  fields. Anonymous shapes destructure with
  the same spelling — there is NO `{| |}` pattern form, and no
  punning. Field patterns may be REFUTABLE in a match (`{ state = "up"
  }`, `{ t = Some "x" }`, `{ items = h :: t }`) — the pattern is then
  refutable too and never completes the match, so a catch-all is
  owed; binder positions (`let`, params, `for`) still demand
  irrefutable children. Duplicate and unknown fields teach, `{ }`
  refuses (it binds nothing). `until`/`within` binders stay plain
  names.

```weir
// one destructuring serves ANY record carrying the field — the row
type Crew = { names: string; size: int }
type Fleet = { names: string; flag: bool }
let label { names = n } = n
let { names = c; size = k } = { names = "kestrel"; size = 3 }
print (label { names = c; size = k } + label { names = "gull"; flag = true })
for { names = n } in [{ names = "a"; size = 1 }] do print n
```

```weir
// a field pattern may be REFUTABLE — the docker-ps shape, which had no
// spelling before: filter and destructure in one arm
type Container = { State: string; Names: string }
let running =
    [{ State = "running"; Names = "api" }; { State = "exited"; Names = "old" }]
    |> Seq.choose (fun c ->
        match c with
        | { State = "running"; Names = n } -> Some n
        | _ -> None)
print (running |> Seq.freeze |> Seq.length)
```

```weir-error
// a refutable record pattern NEVER completes a match — the same rule a
// bare literal arm has; the catch-all is not optional
type St = { state: string }
match { state = "up" } with
| { state = "up" } -> print "x"
```

```weir-error
// no punning: fields keep their declared case, binders are lowercase
type Pn = { names: string }
let { names } = { names = "x" }
print "unreachable"
```

```weir-error
// no {| |} PATTERN form — a pattern matches a VALUE, and the shape is
// the same brace spelling whether the type was declared or anonymous
let f {| id = i |} = i
print (f 1)
```
  Bare `a, b` is a tuple at F#'s precedence (`f x, y` is `(f x), y`).
  `fst`/`snd` project PAIRS (wider tuples are a type error, as F#).
- Paths: `Path.extension` (keeps the dot; `""` when none),
  `Path.fileName`, `Path.stem`, `Path.dir` (`""` at the top),
  `Path.combine dir name` — System.IO semantics, with the two BCL
  gotchas that come with them: an ABSOLUTE second arg WINS
  (`Path.combine "/safe" "/etc/x"` = `/etc/x`, not nested), and `..`
  is NOT normalized — `Path.combine` does not confine.
  **`Path.under base name` is the confining join**: same shape, but it
  normalizes and then requires the result to be inside `base`, RAISING
  otherwise (an absolute or drive/UNC-shaped `name` never joins;
  interior `..` like `a/../b` is fine; the boundary is segment-wise,
  so `/safe/uploads-evil` is not under `/safe/uploads`). **combine for
  paths you control, under for paths you do not.** `under` is purely
  TEXTUAL — a symlink inside `base` pointing out is NOT confined.
  `Path.normalize` is the third spelling — a lexical `..`/`.` collapse
  (no filesystem touch, no cwd, symlinks never followed); a relative
  path keeps its leading `..`s, at an absolute root `..` swallows. And
  `File.*`/explicit paths FOLLOW symlinked dirs that `Path.glob`'s
  `**` deliberately skips.
- One file NAME: **isName to check one name; toName to
  make one; under to confine a join.** `Path.isName s` is true iff `s`
  is a single name valid on Linux, macOS AND Windows (no separator,
  control character or `< > : " | ? *`, no trailing space or dot, not
  `""`/`.`/`..`, not a Windows device name such as `CON`, at most 255
  UTF-8 bytes). `Path.toName s` makes one from any text: forbidden
  chars become `_`, a valid name comes back unchanged, so it is
  idempotent. Both are pure; the exact lists are in `#help
  Path.isName`.

```weir
print (Path.toName "Q3: draft/final?.txt")
let fixed = Path.toName "CON.txt"
print $"{fixed} {Path.isName fixed}"
```
- `Path.glob "src/**/*.fs" : seq<string>` — typed discovery
  (nothing expands in argv, ever): `*` within-segment, `**`
  cross-segment (never through symlinked dirs — bash globstar),
  `?`, `[abc]`/`[!abc]`/`[a-z]` (never regex). Bash's dotfile law:
  `*` skips dotfiles, a `.`-leading segment matches them. Sorted per
  level (a directory's matches, then its subdirectories' — not one
  global sort); relative patterns echo relative and resolve against
  the cwd AT ENUMERATION — `|> Seq.freeze` pins the answer before a
  `cd`. No matches = the empty seq (`match ... with | [] -> fail "no
  matches"`). Unreadable dirs skip (discovery, not assertion). On
  Windows `\` separates too and a drive or UNC prefix roots the
  pattern; matches are shown with `/`.
- Editor mode-coloring (LSP semantic tokens) is for humans — agents
  read `weir check`; colors carry no information the checker does
  not already report.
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
  uppercase is types/modules/constructors — `type cfg = …` is refused
  at the declaration ("type names must start with an uppercase
  letter"), as a lowercase case is. Record fields keep their
  names: `let level = cfg.LOG_LEVEL`.
  No tuple ordering (a tuple sort key refuses) — name the parts in a
  record and number them with `[<Ord n>]`. Records remain the spelling
  for anything with NAMES. Prefix minus
  follows F#'s adjacency rule: `-n`, `2 * -3`, and `f -1` (passes -1
  as the ARGUMENT) are prefix, and at the head of an application it
  negates the RESULT: `-f x` is `-(f x)`, `-Seq.head xs` works;
  `x-1` and `x - 1` are subtraction —
  with `x` bound, `x-1` is never the program named `x-1`, to check and
  run alike (`^x-1` forces it). `-x`
  negates in x's own type (float, Duration, Size too);
  a lambda parameter of not-yet-known type
  (`fun x -> -x`) still types as int.
```weir-error
// tuples have no order — name the parts in a record and number them with [<Ord n>]
[(1, "b"); (2, "a")] |> Seq.sort |> Seq.iter (fun p -> print (show p))
```
- Element access: `xs[0]` (raises; = `Seq.item 0 xs`; F# 6 whitespace
  rule — `f [0]` WITH a space is applying a list) / `Seq.tryItem`
  (Option) / `Seq.skip`; `_[0]` is shorthand for `fun x -> x[0]`.
  Slicing is `xs[a..b]`: INCLUSIVE both ends, CLAMPING
  (out-of-range and reversed give the empty result, never a raise), on
  strings, seqs, AND Bytes (`"abc"[0..1]` is `"ab"`, `xs[3..100]`
  truncates, `b[1..3]` slices Bytes to Bytes), with open ends
  `xs[..b]`/`xs[a..]`. `xs[i]` stays the single-element accessor (raises
  out of range; = `Seq.item i xs`) and `Str.sub start len` the
  offset-and-length string form; Bytes has no single `b[i]` (`Bytes.sub
  start len` takes one byte's window). String positions and widths —
  slices, `Str.length`/`sub`/`tryIndexOf`/`padLeft`/`padRight` — count
  Unicode code points (`Str.length "a😀b"` is 3;
  regex `.` matches a whole code point too).
  `Str.width s : int` is the TERMINAL COLUMNS instead
  (wide CJK/emoji 2, combining marks and escape sequences 0): align
  printed text with it (`Str.replicate (w - Str.width s) " "`), not
  `padLeft`. FROM-THE-END is `^n` (F#'s spelling, `^n` = length − n) —
  `xs[^1]` is the last element, and it works as a slice bound too:
  `xs[..^2]` is all-but-last, `xs[^2..]` the last two. A `^`-bound
  resolves against the length, so a from-end SEQ slice FORCES the
  sequence (like `Seq.last`); forward open-ended slices stay lazy.
  `xs.[i]` (F#'s dotted indexer) is refused naming the dotless
  spelling.
  Membership: `Seq.contains x xs` (equatable elements),
  `Seq.exists`/`Seq.forall` with predicates. Whole-seq comparison is
  `Seq.equal xs ys` — element-wise, length-sensitive,
  equatable elements; lockstep and short-circuiting (never pulls
  beyond need, so a finite seq compares against an infinite one).
  `==` stays undefined for seqs; `Seq.equal` is the spelling, and a
  join-then-compare is the lossy approximation it retires. Dedupe is
  `Seq.distinct` (lazy, first occurrence wins, equatable elements —
  functions/seqs rejected at the use site).
- Argv: `Args.load T` (script-only) — the typed front door. Three
  shapes: a RECORD of flags (`bool` = presence; `string`/`int` =
  required valued; `Option<string|int>` = optional valued;
  `Option<Enum>` = a flag taking a 0-arity case's name, any letter
  case; `Option<bool>` rejected); a UNION of record-payload cases =
  subcommands (first token matches the lowercased case name; bare
  cases take no flags); or a record CONTAINING exactly one
  union-typed field — shared flags by containment: the scalar
  siblings are global flags recognized ANYWHERE on the line, the union
  field is the subcommand slot (its name derives no flag), payload
  flags bind only after the case token. A flag name declared in both
  tiers is a check error. `--help` prints the two-tier usage; `tool
  <case> --help` scopes it. A case's `///` first line is its
  subcommand's description (else its payload record's doc); the
  `Args.load` type's own `///` first paragraph is the program's.
  Field names derive kebab flags (`dryRun` →
  `--dry-run`) and unambiguous first-letter shorts (contested letters
  derive for nobody, nor does a leading `_`; `[<Short "C">]`
  overrides — one letter or digit — `[<NoShort>]`
  suppresses, `-h` is help). `[<Default v>]` moves the resting point:
  the field stays non-Option, an absent flag fills the literal, help
  shows it; `[<Default true>]` on bool mints the `--no-x` twin.
  COMPUTED defaults keep Option + code — literals only in the
  attribute. Default on Option/false-on-bool/the subcommand slot are
  check errors. STRICT: unknown flags (did-you-mean), unexpected
  arguments, repeats, missing requireds — all collected into ONE
  boundary error. A value is the NEXT argument (`--out x`; `--out=x`
  is refused, teaching the spaced form). That error is the
  script USER's usage error: `tool.weir: <problem>`
  lines, the involved flags' help lines, `run 'tool.weir --help' for
  usage`, exit 2, no weir location (`try` still captures it); it never
  repeats the value of a `Secret` field or the text after an unknown
  flag. A file
  write, command or network call in a top-level statement above the
  first top-level `Args.load`/`Env.load` is a check warning
  — it would run on `--help` too; load first. `--help` prints derived usage (short truth +
  the `///` doc's first line), exit 0, even on invalid invocations; a
  field deriving `--help` is a check error (reserved). ONE OPERAND
  needs no name, two do: at most one field is `[<Positional>]`, and its
  TYPE is its arity — `T` exactly one, `Option<T>` zero or one,
  `seq<T>` zero or more (`T` a flag's scalar, a 0-arity enum written
  bare, a validated type; never `bool`). It derives no flag and no
  short (`[<Short>]`/`[<NoShort>]` on it refuse); `[<Default v>]`
  fills an absent scalar one. Flags are read before and after it; `--`
  is the only terminator (all after it is operand text, so `-1` or `-`
  as an operand is `tool -- -1`). With subcommands it lives in a
  case's payload record, never beside the slot. Help writes `<dir>`,
  `[<dir>]`, `[<dir>...]`; errors say `missing argument <dir>`. Two
  ordered operands (`cp src dst`) are flags (`--from`/`--to`). The untyped floor:
  `Args.flag "--clean" "-c"` (bool), `Args.value "--out"`
  (Option of the next token). For a small script the record can be
  INLINE: `Args.load {| verbose: bool; out:
  Option<string> |}` — the same rules as a named record, but an
  anonymous type takes NO attributes (`[<Short>]`, `[<Default>]`… need
  a declared `type`), and its fields sort by name, so `--help` lists
  flags alphabetically.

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

```weir-error
type Cli = { env: string }
let cli = Args.load Cli // no argv: "missing required flag '--env'" — collected, strict
print cli.env
```

```weir-error
// no argv here: "missing argument <dir>", exit 2
type Cli = { [<Positional>] dir: string; verbose: bool }
let cli = Args.load Cli
print $"{cli.dir} {cli.verbose}"
```

```weir
type Cli = { [<Positional>] files: seq<string>; verbose: bool }
let cli = Args.load Cli
print $"{cli.files |> Seq.length} {cli.verbose}"
```

```weir-error
// one operand per record: two would need an order to remember
type Cli = { [<Positional>] src: string; [<Positional>] dst: string }
let cli = Args.load Cli
print cli.src
```

```weir-error
type Cmd = Go of string | Stop // payload must be a record: check error
let c = Args.load Cmd
```

```weir-error
// argv is weir's OWN boundary — there is no wire to match, so a flag is
// DERIVED and [<Short>]/[<NoShort>] are the naming controls
type Cli = { [<Wire "MY_FLAG">] flag: string }
let c = Args.load Cli
print c.flag
```

- Environment: `Env.get "NAME"` (Option<string>) for one var;
  `Env.need "NAME"` (string — raises `Env.need: NAME is not set` at
  that line when unset) and `Env.getOr "NAME" "default"` (string — the
  default only when unset). All three read the same
  way: a set-but-EMPTY var is set and gives `""`, the `within env`
  overlay counts, and `--can` names a literal variable. They are
  string-only on purpose — anything typed goes through `Env.load`.
  `Env.load Config` for typed config — declare
  `type Config = { PORT: int; DEBUG: bool; TOKEN: Option<string> }`
  (field names = env-var names VERBATIM unless `[<Wire "NAME">]` says
  otherwise — weir never case-maps the name; scalars, 0-arity-case
  enum unions, + Option of these; bool is exactly true/false), load
  once, typed thereafter; every missing/garbage field reported in ONE
  error. An ENUM field (`type Lvl = Debug | Info` + `LOG_LEVEL:
  Lvl`) converts the var like int/bool does — matching is
  CASE-INSENSITIVE (`=DEBUG`, `=debug`, `=Debug` all select `Debug`),
  and a miss errors with the full case list. Payload-carrying cases
  reject at check time; an enum's resting point spells `Option<Lvl>` +
  `Option.defaultValue` (Default takes literals only). `[<Default
  v>]` fills an ABSENT var (the field stays non-Option; any set var
  wins); `[<Default false>]` is legal here, and no `--no-x` twin
  mints. `Env.vars` lists everything.
  The type may be written INLINE — `Env.load {|
  TOKEN: string; PORT: int; CI: Option<string> |}`, the `from json
  {| … |}` shape: same field law, same one-error report, same `--can`
  names. An anonymous type takes NO attributes, here or anywhere
  (F#'s rule): an optional var is `Option<T>` + `Option.defaultValue`
  at the use, and `[<Default>]`/`[<Wire>]` need a declared `type`.
  `$NAME` — the name's FIRST LETTER UPPERCASE — is `Env.need "NAME"`,
  in argv (`echo $HOME`, `FOO=$HOME cmd`, `^$EDITOR f`)
  and as an expression (`let h = $HOME`, `$"{$HOME}/bin"`): a string,
  raising `Env.need: NAME is not set` when unset — never an empty
  argument. It is one whole word like any splice (`$HOME/bin` refuses,
  naming the interpolated spelling), has no default form (`Env.getOr`),
  and a lowercase-named variable keeps `Env.need "http_proxy"`. Inside
  a `$$<<<` text block or a yaml block `$name` stays a weir binding only
  (the variable there is `${$HOME}`). With a member path the name is a
  binding or a module, never a variable (`$@Self.args`). An env prefix
  covers its command's OWN WORDS too: `FOO=1 echo
  $FOO` prints `1` (bash prints the outer `FOO`) — it is `within env
  FOO=1` around the one command, head and arguments included; the
  prefix's values are each read against what was there before
  (`A=1 B=$A cmd`: `B` does not see `A`).

```weir
let home = Env.need "HOME"
print $"{home == $HOME} {$"{$HOME}/bin" == $"{home}/bin"}"
echo $HOME |> Seq.length |> show |> print
let port = Env.getOr "WEIR_SKILL_PORT_ZZ" "8080"
let env = Env.load {| HOME: string; WEIR_SKILL_CI_ZZ: Option<string> |}
print $"{home == env.HOME} {port} {env.WEIR_SKILL_CI_ZZ}"
```

```weir-error
// attributes need a named type — declare `type Cfg = { … }`
let env = Env.load {| [<Default 8080>] PORT: int |}
```
- Every command head is a LITERAL program name resolved at check
  time, OR a `^$`-spliced VALUE head: `^$tool arg`
  (or a field, `^$cli.bin arg`) runs the program the string `tool`
  names, resolved at RUN on the PATH the command runs with (a `within
  env`/`PATH=` overlay's when one sets it; a missing
  program is a located run error naming the value). The value is ONE
  program, never re-lexed — a spaced head value is one program, argv
  stays typed argv. It must be a string: a seq capture refuses with
  the bind-and-pick teaching (`let tool = cmd | line`, then
  `^$tool`); a string-typed capture (`^$(… | line)`) heads directly;
  `^$@xs` and `^$"…"` refuse. Composes with pipes, `$()`, reifiers and
  env sigils exactly as a literal head (`^$tool build | complete`);
  `--can` reports it as not statically known.
  Command lines run from STATEMENT position; for a program in
  EXPRESSION position, capture with `$(git status)` or a reifier
  (`| complete` etc.). To swap between two known tools by a runtime
  condition, branch the whole command line — `if hot then rg pat
  else grep pat`.

```weir
let tool = "printf"
^$tool one-arg
let r = ^$tool reified | complete
print $"exit={r.exitCode}"
```

```weir-error
^$(git branch) status // one program? bind and pick the line first
```
- `xs | prog args` pipes a weir seq into an
  external command's STDIN (data-last; stdout streams back as
  `seq<string>`; input pulls lazily, stdin closes at exhaustion):
  `snips | sha256sum`. Resolution decides: an EXTERNAL head after `|`
  is the pipe; a binding/library head keeps the `|`-chains-commands
  teaching (spell `|>`). LHS must be `seq<string>`. Reifiers compose
  on the tail — `files | grep -c foo | complete` applies to the (single
  external) segment WITH the value as stdin (`| succeeds`/`| exitCode`/
  `| orFail` too). A reifier follows a whole chain too
  (`git log | head -1 | line`): the code is the LEFTMOST failing
  stage's, `complete.stderr` is every stage's in order; a stage killed
  by SIGPIPE because its downstream stopped reading first is not a
  failure — one that survives the broken pipe and
  exits nonzero is, as under `bash -o pipefail`;
  `exec` alone stays single-command.
- One-command env, bash-style: `EDITOR=nano git commit`
  — `NAME=value` words BEFORE the head (value = one word, quoted,
  `$x` or `$"…"`; `NAME=` is empty) join that stage's overlay; each
  pipeline stage takes its own; after the head `CC=gcc` is argv. A
  lone `FOO=1` is an error (no shell variables — `let` binds). No
  unset spelling: `env -u NAME cmd`. The same words scope a BLOCK:
  `within env A=1 B=$x` + an indented body (or
  `within env e` for a bound `seq<EnvVar>`). Inside the block weir's
  own reads see the overlay too — `Env.get`/`Env.vars`/`Env.load`,
  `Path.home` and its siblings and a typed `~`,
  and every command head resolves on the overlay's
  `PATH`; the process env itself is never written. A
  key that is empty or holds `=` or NUL is refused where it is built
  (`Env.pair`, `Env.ofPairs`, `within env`, `$e(…)`).
- The env capture sigil `$e(...)` (ident GLUED to glyph and paren)
  injects child-env into every spawn in the captured chain (overlay:
  set those names, inherit the rest; parent untouched). `Env.fromFile "x.env"`
  loads the dotenv SUBSET (KEY=VALUE, optional quotes, # comments — NO
  export/$VAR; those lines error, naming the `sh -c "set -a; . file;
  ..."` escape). It reads the file once, at the call — the value is a
  snapshot, and a bad line in the file is an error at the call.
  Bind once: `let e = Env.fromFile p`, then
  `within env e` around the commands that run, or `$e(az ...)` to
  capture.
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
  anything runs — capability, not behaviour (an untaken
  branch still counts): commands, filesystem reads/writes (`| into
  path` included), network
  members, environment reads/writes, Secret loads (and any Secret
  reaching a command's argv), scoped processes. `sh -c` and the other
  interpreters are OPAQUE sites — the header says "incomplete: N
  opaque site(s)" and `--strict` exits 2 on any. `--json` for
  machines. It covers what WEIR does; any external can itself do
  anything. See docs/GUIDE.md, "What a script can do, before it runs".
- A failure as a VALUE, for expressions: `e |> try` is
  `Option<'T>` (None if evaluating `e` raised), `e |> try result` is
  `Result<'T, string>` (`Ok v` / `Error msg`), `e |> try located` is
  `Result<'T, Raised>` — the message, `at` (file/line/col of the raise)
  and `callers`, innermost first. A FORM after `|>`, not a
  function: it captures EVERYTHING to its left (`|>` groups left to
  right) and forces the value inside (lazy seqs included, so an infinite
  one never finishes). `exit` passes through; earlier effects are not
  undone. `try` anywhere else is an error. A script's own `Ok`/`Error`
  cases shadow Result's for construction; patterns resolve by type (an
  untyped scrutinee by the union owning ALL the arms' cases). Commands
  keep their own spelling: `cmd | complete`.
- The inverse of try: `e |> orFail` turns a failed
  VALUE back into a raise — `Result<'T, string> |> orFail : 'T` and
  `Option<'T> |> orFail : 'T` (`Ok v`/`Some v` give `v`). The same FORM
  shape as `try` (after `|>`, captures everything to its left, `orFail`
  is reserved) with an optional message atom: `Error msg` raises
  `msg`, or `"<message>: msg"` with a message; `None` raises the
  message, or `orFail: no value (None)` without one. Anything else is
  a check error naming both shapes. The raise is an ordinary one,
  located at the `orFail` — `|> try` catches it, `pure` admits it.
  THE ERROR STYLE — RAISE INSIDE, DECIDE AT THE EDGE: a function that
  can fail RAISES (it does not return a `Result`); a call that hands
  you a `Result`/`Option` is absorbed with `|> orFail`; the ONE caller
  that handles the failure ends its call with `|> try result`. Do not
  thread steps through `Result.bind`/`Result.map` or nested matches.
  What sits under `try` must be FINITE — it forces every seq to its
  left, so an endless stream never returns: decide first, then build
  the stream (`f x |> try result |> Result.bind open`).
  A value in hand is for the two other cases: EVERY failure, not the
  first (`xs |> Seq.map (fun x -> f x |> try result)`, then split), and
  outcomes the caller tells apart (return a union, `Found | Missing`)
  — docs/reference/errors.md. After a COMMAND it is the
  reifier `cmd | orFail "msg"` (single pipe; `cmd |> orFail` teaches
  it).

```weir
let cfg = Map.ofPairs [("port", "8080")]
let port = Map.tryGet "port" cfg |> orFail "no port" |> Str.tryToInt |> orFail
let host = Map.tryGet "host" cfg |> orFail "no host" |> try result
print $"{port} {host}"
```

```weir-error
// orFail takes a Result<'T, string> or an Option<'T> — an int is neither
let n = 3 |> orFail
print (show n)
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
  there, data on stdout, so `weir script | next` stays clean. Like
  `print` and `Log.*`, at a tty it neutralizes terminal-driving
  escapes in the text (colour and a bare CR pass, so a progress line
  can rewrite itself); redirected, the bytes pass unchanged. A runtime
  error shows the data it quotes with CR, LF and escapes rendered as
  `\x0d`, `\x0a`, `\x1b`.
- DEBUGGING: `weir --trace f.weir`
  (or `WEIR_TRACE=1` for a shebang run) shows each command on stderr
  before it starts — `+ f.weir:12: git tag 'v 1' ***` (a Secret
  masked). `x |> Debug.peek` shows the value on stderr with its
  `file:line` and hands it on unchanged. `Debug.break ()` stops there
  and opens a prompt over the names in scope (an empty line or
  `#continue` goes on, `#vars` lists the names, `#quit` ends the
  script; skipped without a terminal on stdin AND stderr). Write it
  APPLIED — `Debug.break`
  passed as a value does nothing. `weir check` WARNS at each aid: they
  are not meant to stay. See docs/GUIDE.md, "Debugging".
- `Log.trace/debug/info/warn "msg"` — levelled diagnostics, ALWAYS to
  stderr (stdout is data; there is no stream knob). `WEIR_LOG=level`
  selects (`trace|debug|info|warn|off`; default `info`; invalid
  values error at startup); `Log.setLevel Debug` sets it for the
  rest of the run and `Log.level ()` reads it (a `LogLevel`: `Trace |
  Debug | Info | Warn | Off`). There is NO `Log.error` — an error
  silenced by `WEIR_LOG=off` is the message you needed; unconditional
  messages are `printerr`, stopping is `fail` (never filtered).
  Arguments are EAGER (weir has no lazy positions): in hot loops use
  the thunk twins — `Log.debugWith (fun () -> expensive)` — which
  run only when the level passes (the `Option.defaultWith` shape).
- Operators bind tighter than `|>`: `xs |> Seq.length == 2` is a
  targeted check error; write `(xs |> Seq.length) == 2`.

```weir
printerr "starting up"
print (if ([1; 2] |> Seq.length) == 2 then "ok" else "wrong")
```

```weir
type HomeCfg = { HOME: string; WEIR_ABSENT_ZZ: Option<string> }

let cfg = Env.load HomeCfg
print $"home={cfg.HOME} extra={cfg.WEIR_ABSENT_ZZ}"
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
  file; if absent here, assume absent, fall back, log. The full
  rejected-vs-pending border with F# is tests/fidelity/divergences.md.

## Surface inventory

The complete member table, kept honest by `ci/skill-surface.sh`: a
shipped member missing from this file fails CI, so "not in the skill
file" MEANS "does not exist". Semantics live in the sections above
and in `#help Module.member`; this list is the completeness contract,
not the teaching.

- `Args`: `flag` `load` `value`
- `Diff`: `of` — `Diff.of expected actual`: one `-`/`+` pair of lines per difference with its path, none when equal; compares seqs, which `==` refuses
- `Dir`: `copy` `create` `delete` `deleteAll` `exists` `list` `move` `stat`
- `Duration`: `h` `m` `measure` `ms` `parse` `s` `sleep` `toMillis` `toSeconds` `tryParse`
- `Env`: `fromFile` `get` `getOr` `load` `need` `ofPairs` `pair` `vars`
- `File`: `append` `copy` `delete` `exists` `isExecutable` `mode` `move` `read` `readBytes` `readBytesAt` `readFrom` `readSecret` `sha1` `sha256` `size` `stat` `write` `writeAtomic` `writeBytes` — `append` is kernel-atomic for CONCURRENT appenders (one write per call: calls land contiguous and intact); `write` is in-place (same inode; the file is untouched when its payload raises); `writeAtomic` is the whole-file swap (same-dir temp + fsync + rename): a reader sees complete old or complete new, but the INODE CHANGES (hardlinks split, held handles and `tail -f` keep the old file, a single-file bind mount breaks); details in `#help File.writeAtomic`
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
- `Reply`: `empty` `events` `header` `html` `json` `lines` `rawJson` `redirect` `text` — `xs |> Reply.lines 200` streams plain lines, `evs |> Reply.events 200` server-sent events; a handler's responses: `Reply.text 200 "ok"`, `Reply.json 200 {| ok = true |}` (the value, as `Json` takes it; rendered lines are `Reply.rawJson 200 lines`), `Reply.html 200 page`, `Reply.redirect 302 "/login"`; `resp |> Reply.header "k" "v"` adds a header; each an ordinary `HttpServerResponse`
- `Result`: `bind` `defaultValue` `isOk` `map` `mapError` `toOption` — what `e |> try result` gives (`Ok v` / `Error msg`)
- `Option`: `bind` `defaultValue` `defaultWith` `flatten` `isNone` `isSome` `iter` `map` `orElse` `orElseWith`
- `Path`: `cacheHome` `combine` `configHome` `dir` `extension` `fileName` `glob` `globPattern` `home` `isName` `newTempDir` `normalize` `relativeTo` `stateHome` `stem` `tempRoot` `toName` `under` `which` — `which name : Option<string>` is the full path of the program a command head would run, found as the spawn finds it (a `within env` PATH overlay included); `home`/`configHome`/`stateHome`/`cacheHome` (each `unit -> string`) are home in an EXPRESSION (`File.read $"{Path.home ()}/.bashrc"`); in a COMMAND LINE an unquoted word-leading `~`/`~/…` expands to home at run time (`cat ~/.bashrc`, `~/bin/tool`) — quoted `"~/x"`, `$"…"` and spliced values stay literal, `~user` too. The working directory is `pwd`, a `string` read where it is used; `cd dir` returns the absolute directory it moved to (a bare `cd` statement in a script prints nothing, at top level and in every block — an if/for/function/lambda/`within` body or a match arm; inside a block write its argument as an expression: `cd "/tmp"`, `cd dir`)
- `Poll`: `defaults`
- `Plan`: `apply` `isEmpty` `ops` `preview`
- `Proc`: `pid` `running` `stop` `tail` `wait`
- `Server`: `defaults` `loopback` `any` `port` `running` `streamErrors` — `loopback` and `any` are the two `ServerBind` words as values; `defaults` is the default `ServerConfig` (`{ Server.defaults with port = Some 8080 }`); `streamErrors` lists handler and `Stream` failures (never raised out of the handler)
- `Retry`: `defaults`
- `Secret`: `map` `of` `reveal`
- `Color`: `red` `green` `yellow` `blue` `magenta` `cyan` `gray` `bold` `dim` `underline` `sgr` — each `string -> string`, wrapping in a colour/attribute. Context-aware: emits the escape only at a terminal with colour on (no `NO_COLOR`) and returns the plain string when piped. Nest to combine (`Color.bold (Color.red "!")`); `Color.sgr "38;5;208" s` is the raw-code escape hatch for 256-colour/truecolor.
- `Term`: `width` `title` — `Term.width () : int`, the terminal columns queried live (80 when there is no terminal, never a raise); `Term.title : string -> unit` sets the window title (nothing with no terminal). A console write: `pure` and `readonly` refuse it.
- `Self`: `prompt`, everywhere — writes its message to stderr and reads one stdin line (raises at end of input); and `args` `entryPath` `pid` `scriptPath` `stdin` (script-only — absent in the REPL, so `#help` does not list it)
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
- type `Op`: `WriteFile` `WriteFileAtomic` `DeleteFile` `Copy` `Move` `CopyDir` `MoveDir` `MakeDir` `DeleteDir` `DeleteTree` `HttpSend`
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
