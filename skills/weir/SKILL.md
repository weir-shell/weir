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
  deliberate divergence from `python -c`).
- `weir fmt file.weir` canonicalizes indentation (4 per block depth);
  `--check` for CI. `weir lsp` is the language server (stdio), `weir
  dap` the debug adapter an editor's debugger starts [D:step-debugger].
- Command signatures: `weir add sig <tool>` probes the installed
  binary and writes `.weir/sigs/<tool>.weir` (+ lock entry); a script
  opts in with a `#sig <tool>` line at its top, and `weir check` then
  checks that tool's flags (unknown flag = warning; `let exhaustive =
  true` in the sig file makes it an error). In a sig file a field's
  type is what the flag takes (`bool` nothing, `string` one value,
  `Option<string>` an attached one, `seq<string>` its value and then
  the tool's options end), and `let convention`/`abbreviations`/
  `negatable`/`dashWords`/`stopAtOperand`/`unchecked` describe the tool — see
  docs/tooling.md. A sig also drives the REPL's Tab; `let dynamic =
  "git"` (any sig) or `"cobra"` (a `weir add sig --global` sig only)
  lets Tab ask for values (branches, pods). Vendoring: `weir add
  module <src>//<file>@<ref> --as <name>` (then `import "weir:<name>"
  as M`; a module's relative imports vendor with it, at the same
  commit, into `.weir/modules/<name>/`; any other host: `weir add
  module <root url> --path <file> --as <name>` — a raw URL without
  `--path` is one file, fetched verbatim; an official library module
  by bare name: `weir add module semver` (its latest release, the
  per-module tag `semver/v0.1.0`; `semver@v0.1.0` pins one) —
  github.com/weir-shell/lib, `--as` optional), `weir restore` re-materializes the lock's files, `weir
  verify` diffs them against the lock (exit 1 on drift). See
  docs/tooling.md.
- The whole file typechecks before ANY line runs. A check error = zero
  side effects. Iterate until it checks.
- Comments are `//`, full-line or TRAILING (`let x = 5 // note`) —
  a comment needs line start or preceding whitespace, so glued `//`
  in command argv (`http://a`, `--format=a//b`) stays data; a bare
  unquoted `//` argv word reads as a comment (quote it: `"//"`).
  `//` inside any string form is data; `$"{1 // 2}"` (a comment
  inside a hole) is a parse error — write it outside the string. A `///` line is a DOC comment: it attaches to the
  declaration immediately below it (a blank line breaks the link; an
  attribute line is transparent — `///` above or below `[<...>]` both
  attach to the field) and
  shows on hover and in completion — at let bindings, `type` decls,
  record fields, and union cases; a doc must align with what it
  describes. On an `Args.load` field the doc's FIRST line is also its
  `--help` text (hover shows the whole doc) — one source, so help and
  hover can't drift. Statements end at column 0 (the next col-0
  line) — blank lines and comment lines are both transparent inside
  a statement, so blocks group freely with gaps.
- A top-level FUNCTION whose body can reach no effect hovers with a
  `(pure)` badge [D:pure] — no file/dir/env/process/network/console
  touch, no command, no clock, transitively through earlier bindings.
  The display is ASYMMETRIC on purpose: weir is effect-normal, so the
  RARE pure function is surfaced and effectful code stays unbadged
  (effect detail lives in `weir check --can`, on demand). The badge is
  conservative — a call through a function-typed param or any unknown
  callable forfeits it — so it can be missing, never lying. Display
  only: nothing is gated on purity.
- Scripts and `-e` are STRICT: every module member is qualified —
  `Seq.map`, `Str.trim`, `Option.defaultValue`, `File.read` — including in
  command pipelines (`|> Seq.map Str.trim`). Bare names (`map`,
  `where`, `sortBy`) exist in the REPL session ONLY, and the REPL's
  set is DERIVED [D:bare-partition]: every single-home member of
  `Seq`/`Str` is bare there; a name with two homes is qualified-only
  everywhere — `contains`, `isEmpty`, `length` and `replicate`, the whole list. The qualified
  spelling always works. A bare name in a file errors naming the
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
  repair; `Self.prompt "msg?"` reads a line per interaction instead, message
  to stderr so piped stdout stays data, EOF refuses; it consumes nothing
  past its newline, so later children read the rest; a read cut short —
  a `pfirst` loser, a REPL `^C` — takes no line, the next read gets it
  [D:stdin-reader], and never splits one: a line it had begun is
  finished from the bytes already waiting and stays for the next weir
  read [D:prompt-cut-whole-line] — before a child that reads stdin
  starts, weir finishes a line it began, so no reader ever sees half a
  line; a `Self.stdin` cut before its first read leaves the stream
  unread; at a terminal the line is cooked and
  arrow/Home/Delete keys are dropped from the answer
  [D:prompt-tty-keys]), `Self.pid : int` (the process id),
  `Self.scriptPath : string` (the FILE'S OWN absolute path, resolved
  at startup before any `cd`; symlinks unresolved like bash's `$0` —
  an imported module sees its own), and `Self.entryPath : string`
  (the INVOKED script's path — a process fact like args/stdin, the
  same in every module). `Self.scriptPath |> Path.dir` is the
  dirname-$0 idiom.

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
  refuses). A hole on a parameter or a row-typed field is GENERIC
  [D:hole-generic]: `let addr s = $"{s.name}:{s.port}"` takes any
  record with those fields and any renderable field types (a Secret
  argument still refuses at the call); only a hole nothing generalizes
  defaults to string. Command-argument splices stay string/int/bool
  (plus `Uuid` and `Secret`). Lossy debug format (strings come quoted, long
  seqs truncate); `print` remains the raw data channel. The REPL's
  echo is tighter still (100 unforced elements at a tty, piped and in
  `-e` alike [D:echo-cap-100] — `#echo` moves it,
  forced seqs echo whole; clipped strings, a hint naming the way
  out): echo = glance, `|> print` = read. BINARY output (a NUL in
  the prefix) refuses the tty echo with a redirect hint — a compressed
  stream never wrecks the terminal; `print` remains deliberate.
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

- An unread `let` binder is a HARD CHECK ERROR [D:unused-bindings] —
  scripts and module bodies, top-level and block-local, destructured
  names each judged. Binding is exactly how weir silences
  raise-on-nonzero, so `let r = cmd | complete` never read is a
  SWALLOWED FAILURE — the discard family one binder away. The escape
  is a `_`-prefixed NAME (`let _r = …` — deliberately unused, never
  errors, still readable); a BARE `_` binder refuses (name the
  discard so it survives a grep). Rebinding a name whose earlier
  binding went unread errors AT the earlier binder (the copy-paste
  bug), and a module's UNSIGNED member unread at home is dead private
  code — an error naming the signature repair. EXEMPT: function
  params, match-arm binders, `for`/`pfor`/`until`/`within` binders, and
  SIGNED module members (the signature is the use). The law judges
  the WHOLE file after every statement checks; an errored file
  reports only its real error, never unused echoes.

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
  `Map<string, Page<int>>`, `from jsonl`/`from yaml` alike
  [D:wire-generics]; the wire law runs on the instance's fields, and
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
- Record fields take attributes, F#'s syntax: `[<Short "c">]`,
  `[<NoShort>]`, `[<Default v>]`, `[<Wire "type">]` — `;`-separated
  lists, literal args only (string/int/bool). Attributes are
  check-time data, fully erased: an attributed record is the same
  type as a bare one. `[<Wire "…">]` names a field's ADAPTER key
  [D:wire-keys]: reserved words (`type`, `to`, `from` — ordinary
  JSON/YAML keys) and future illegal identifiers ride it; `from`/`to
  json`/`jsonl`/`yaml` all read and write the wire key (the roundtrip
  holds), `Env.load` HONOURS it too (an env var name is no more the
  author's to choose than a JSON key — a leading digit, a dash or a
  reserved word are all legal there), `Args.load` REJECTS it (argv is
  weir's own boundary, so there is no wire to match — flags DERIVE, and
  `[<Short>]`/`[<NoShort>]` are the naming controls), and
  two fields resolving to one wire key refuse at the declaration. The name set is CLOSED — an unregistered name is a
  check error with a did-you-mean. `[<Positional>]` belongs to
  command-signature files (a foreign tool's operands); on
  an `Args.load` field it is a check error — scripts take flags. Attributes attach to record
  fields, union cases, and union type declarations (an attribute
  line above `type` binds to it), and the registry is
  POSITION-SCOPED — a registered name in the wrong position names
  its home (`'Tag' attaches to a union declaration`).
  `[<Ord n>]` on a record FIELD or a union CASE gives it a position in
  the type's ordering key [D:derived-ord]: the type then sorts
  (`Seq.sort`, `sortBy` KEYS, `min`/`max`) and compares with
  `<`/`>`/`<=`/`>=` by its numbered members in ascending `n` (a union
  by case position, then payload; `None` before `Some`). The key is
  the numbers, never the declaration order — reordering fields changes
  nothing. UNNUMBERED record fields take no part: two values equal on
  the key but different elsewhere are neither `<` nor `>` nor `==`,
  `Seq.sort` keeps their input order and `min`/`max` return the first.
  A union numbers every case or none; a position is held once (gaps
  are fine). Every numbered member must itself order (scalars,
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
  last-wins [D:ambiguous-ctor]; rename one. Arity does not disambiguate
  (applying it does not pick an overload), and PATTERNS are unaffected: a
  case in a pattern resolves against the scrutinee's type. Imported unions
  never collide — their cases are not in scope bare. A pattern names an
  imported case bare OR qualified [D:qualified-case-patterns] —
  `| X.Case v ->`, `let (X.W w) = …`, `fun (X.W w) -> …`, nested too; the
  qualifier is the import's name (the one you construct with) and must
  match the value's type (a mismatch is a type error naming both). A bare
  case two imports declare, with nothing typing the value, refuses naming
  both qualified spellings; a local union's cases stay bare.
- A VALIDATED TYPE [D:validated-types] is a single-case union with an
  indented `validate <binder> = <expr>` block: the binder takes the
  payload, the body returns UNIT — it only checks (`if … then fail …`,
  no else) and refuses by RAISING: `fail "msg"` (the user-facing
  message), or any raise — a failing `Str.toInt`, an `|> orFail`. It
  CANNOT change the value: the payload is stored exactly as given
  (exact wire round trips, honest `==`); normalising is the caller's
  job, `Email.create (Str.toLower input)`. The case then NEVER constructs (declaring module
  included): the one way in is the derived `T.create : payload -> T` —
  `Email.create "a@b"`, `Mail.Email.create` across a module, bare while
  one import declares it. A refusal makes `create` RAISE validate's
  message, located at the call — an ordinary raise like `Uuid.parse`'s:
  `Email.create s |> try result` is `Error "not an email: x"`. No
  `tryCreate`.
  Patterns READ it anywhere, bare or qualified (`let (Email raw) = e`).
  `validate` is PURE (the `pure` rules; a path's existence is checked
  where it is used; `fail` is fine, `exit` refuses), may not call its own `create`, and belongs to
  single-case unions with a payload only — records and multi-case
  unions compose validated values instead. A validated payload is
  already valid: `type Work = Work of Email`'s `create` takes an
  `Email`. Every boundary runs it: `from json`/`jsonl`/`yaml`/`toml`
  (the error names the path: `from json: users[0].email: not an
  email: x`), `Args.load`/`Env.load` (the payload parses as usual, then
  validates — `Args.load`'s usage error `mail.weir: --to: not an email: x`, exit 2; `--help` shows
  `--to <Email>`); `to json`/`to yaml` write the payload. `show`,
  interpolation and `==` see an ordinary single-case union.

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
- A FUNCTION TYPE is writable [D:function-types] in any type position — a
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
  refuse ("argv words do not concatenate") — adjacent pieces would
  each become their own argument, never one glued word.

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
- `+` on two unknowns waits for the rest of the statement
  [D:plus-defer]: an anchor ANYWHERE decides it — either operand, the
  result's use, a later link (`a + b + 0` infers like `0 + a + b`).
  Nothing deciding it by the statement's end cannot infer
  (int-or-string): anchor one side (`x + 0`) or take data in. All single-typing operators
  (`- * / % > <`) default to int; anchored by an operand, `<`/`>`/
  `<=`/`>=` also order strings (ordinal), bools and `Option`s —
  whatever `Seq.sort`/`min`/`max` order, the operators compare
  [D:ord-scalar-operators]. `let rec` and `mutable` are reserved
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
  point; a surrogate or a value past 10FFFF is a parse error)
  [D:string-escapes]; any other backslash is a parse error.
- Raw strings, F#'s two kinds, both SINGLE-LINE: `@"..."` verbatim
  (backslashes literal; `""` = one embedded quote) and `"""..."""`
  (no escapes at all; bare `"` fine inside), and the RAW INTERPOLATED
  `$"""…{hole}…"""` [D:interp-raw] — escapes off AND holes on, the
  generating-weir-from-weir spelling (a backslash, a quote, and a
  splice in one literal; no `$@"…"` — one spelling, and the attempt
  teaches). A literal brace has no raw spelling ({{ teaches the
  ordinary form); the Regex position refuses it (patterns are
  check-time literals); Secrets refuse the raw hole exactly as the
  ordinary one. An unterminated string of ANY kind now names its
  opener. Rawness belongs to the
  literal KIND, never to position — a string means the same thing
  everywhere: `"""…"""` is one argv word too. The one exception is
  `@"…"` in a command line, refused [D:argv-at-raw]: `@` is argv text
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
  (lookbehind `(?<=`/`(?<!` is fine). Groups bind as STRINGS;
  convert in the arm. Regex arms never complete a match. Computed
  hashing/encoding: `Str.sha256` (lowercase hex of UTF-8 bytes;
  `Str.sha1`/`Bytes.sha1`/`File.sha1` the same shape, for protocols
  that name SHA-1 — git ids, legacy checksums — never for security
  [D:sha1]),
  `Str.toBase64` (one unwrapped line), `Str.fromBase64` /
  `Str.tryFromBase64` (raise/None on malformed AND on non-text bytes —
  NUL included: a NUL-bearing decode is binary, and binary's home is
  `Bytes.fromBase64`).

```weir-error
let v = Str.fromBase64 "YQBi"
print v
```

- `Bytes` — the non-text value [D:bytes], an in-memory byte array,
  OPT-IN at both ends: nothing becomes byte-typed by default (commands
  still produce `seq<string>`, `File.read` still decodes). Sources:
  `File.readBytes` (no decode, no line split — the byte-faithful
  read; `File.readBytesAt offset length path` reads only that range —
  the PATH LAST, so it pipes (`p |> File.readBytesAt 0B 16B`)
  [D:file-reader-order] — `File.readBytesAt 0B 16B p` is a header, short or empty where the
  file ends first, never a raise [D:file-readbytesat]), `Bytes.fromBase64`/`tryFromBase64` (malformed raises/None; NO
  text gate — that is the point), `Str.toUtf8`. Sinks:
  `File.writeBytes`, `Bytes.toBase64`, `Str.fromUtf8`/`tryFromUtf8`
  (the encoding law's gate: non-UTF-8 or NUL-bearing bytes raise/None).
  Operations: `Bytes.sha256`, `Bytes.length : Size`,
  `Bytes.fromHex`/`Bytes.toHex` (lowercase out, either case in;
  odd-length or non-hex raises — hex is the crypto boundary's other
  text form), `Bytes.sub start len b` (Str.sub's exact shape on
  bytes; out of range raises), `Bytes.hmacSha256 key msg : Bytes`
  (key first, then message; a Secret key exits via
  `Secret.reveal |> Str.toUtf8`, deliberately), and
  `File.sha256 path` (streams internally — hash a file without loading
  it). The capture law scopes the type: bounded and in-memory (~2 GiB
  cap, crossing it is a located error); a gigabyte artifact is not a value. Laws: `==` is byte
  equality; no ordering; `print`, `to json`/`to yaml` and argv splices
  REFUSE, each naming `Bytes.toBase64` or `File.writeBytes` as the
  exit (`Args.load`/`Env.load` refuse too, listing the field types
  they take); a hole or `show` renders a SUMMARY
  (`<1.4 MiB>`), never content — raw bytes wreck terminals.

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
  `regex timeout: …` [D:regex-timeout] — catastrophic backtracking
  (`^(a+)+$` on a long near-miss) fails loudly instead of hanging. On
  an input of 1M+ chars the message names the size instead: a linear
  scan of ~80M chars takes the 5s by itself, so match line by line
  (`File.read p |> Seq.where (Str.isMatch pat)`), not one joined string.
  `Str.rmatchAll pat s : seq<seq<string>>` is the plural — EVERY
  match's GROUPS, lazily; no Option (absence is the empty seq). Groups
  ONLY: a pattern with no capturing group yields an EMPTY inner seq per
  match, so `|> Seq.map Seq.head` raises — wrap what you want to read.
  `(?s)`/`(?m)` inline flags cover DOTALL/MULTILINE. The scrape idiom
  is one pipeline: `Str.rmatchAll pat text |> Seq.map Seq.head |>
  Seq.distinct` (all matches → contents → dedup); pipe a match through
  a tool with `| sha256sum`.
- Field splitting [D:str-fields]: `Str.fields s : seq<string>` splits
  on whitespace RUNS and never yields an empty piece (leading/trailing
  whitespace produces nothing; a blank or empty string is the empty
  seq) — awk's default splitting, trim's whitespace class. The column
  idiom, replacing `Str.rmatchAll @"(\S+)" l |> Seq.map Seq.head`:

```weir
"weir-7d9f   1/1   Running   0   12m" |> Str.fields |> Seq.item 1 |> print
```

  `Str.rreplace pat rep s : string` rewrites every regex match
  [D:str-rreplace] — in `rep`, `$1`/`${1}` is a group, `$0` the whole
  match, `$$` a literal `$`; any other `$` and a group the pattern
  lacks raise (no `${name}` — no named groups). `Str.replace` is
  LITERAL text, never a regex.
  `Str.rsplit pat s : seq<string>` splits on every regex match —
  `Str.split`'s empties law (adjacent matches and edges yield `""`),
  capture groups never add pieces; a bad pattern raises like the
  rmatch family. `Str.rsplit @"\s*,\s*" "a , b,c"` is the
  trim-as-you-split spelling.
- Split at the FIRST separator, tail INTACT [D:split-once]:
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

- Cardinality [D:exactly-one]: `Seq.exactlyOne` asserts ONE element —
  raises on none AND on more, with distinct messages (a source that
  produced nothing and one that produced extra are different bugs);
  `Seq.tryExactlyOne` is the Option twin (None for both failure
  shapes; never hangs — it stops at the second element). THE SPELLING
  for command output expected to be one line
  (`git rev-parse HEAD |> Seq.exactlyOne`) — `Seq.head` takes the
  first and silently accepts more; save it for "the first of many".
  `Seq.first` is RETIRED [D:first-retired]: one name per operation —
  `Seq.take` (pairs with `skip`). Past the end the pair parts:
  `take n` TRUNCATES (the first n or fewer — F#'s `truncate`, so a
  bounded slice of a short source is no error) while `skip n` RAISES
  naming both counts [D:seq-take-truncates]. A negative count raises
  in both, Seq.replicate's rule [D:seq-gaps].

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
  A non-finite result RAISES (`1.0 / 0.0`, overflow); NaN/Infinity
  cannot exist. No implicit widening: `3 / 2` is int division `1`,
  `3 / 2.0` is a type error — wrap with `Float.ofInt`. Floats do
  NOT join `==`/`Seq.distinct`/`Seq.contains` (check error naming
  `Float.near a b eps`); they DO sort (`Seq.sortBy`), print, and
  interpolate. `show 1.0` = `"1.0"` (integral floats keep the
  decimal); `Float.parse`/`tryParse` read what show writes.
  Module: `Float.ofInt/toInt/round/abs/near/parse/tryParse`
  (qualified only). `Duration.toSeconds` gives float seconds losslessly.
  Float fields work at every boundary: json (integer-shaped numbers
  widen — a wire format with one number type; decimals into int
  fields error naming float), yaml (unquoted `1.5` is the number,
  quoted `"1.5"` the string; `.nan`/`.inf` reject — finite-only),
  Args/Env (`--rate 0.5`, `[<Default 0.5>]`).
- Bytes are `Size` (integer bytes inside): literals `512B`/`1KiB`/
  `2MiB`/`1GiB`/`1TiB` — binary units ONLY (`1MB` is a teaching
  error: SI is ambiguous in the wild; `Size.parse "1MB"` reads it as
  10^6 — parse reads foreign text). `show` = binary units, one
  truncated decimal (`1.5 MiB`), bytes plain (`847 B`) — a glance,
  lossy by design: there is NO show/parse round trip (`Size.parse
  "1.9 KiB"` refuses — sub-byte text names no byte count), and
  `Size.toBytes` is the exact exit [D:size-show-no-roundtrip]. `+`/`-` between sizes, `*`/`/`
  by int; `Size / Size` errors naming both alternatives.
  `File.size p : Size` — compare directly (`File.size p > 10MiB`).
  Args/Env fields parse (`--max 1.5GiB`, `[<Default 10MiB>]`);
  json/yaml REJECT on their own — declare `[<ByteCount>] sz: Size`
  [D:wire-codecs], or convert via `Size.toBytes`. No `print` (holes
  render: `$"{sz}"`).
- Polling an append-only file is `File.readFrom offset path :
  FileChunk` [D:file-readfrom] — `{ lines: seq<FileLine>; next: Size }`,
  a `FileLine` being `{ line: string; end: Size }` [D:readfrom-line-ends]
  (`c.lines |> Seq.map _.line` for the text alone; `end` is the offset
  just past that line, itself a valid offset to resume from):
  the COMPLETE lines from byte `offset` up to the file's size when the
  read starts (a snapshot — bytes appended during the read wait), and
  `next`, the offset just past the last returned line's `\n` (the
  same offset when there are none). A last line whose `\n` has not
  landed is left for the next call, so with `File.append`'s whole-call
  writes [D:append-oappend] every line arrives once and whole. Only
  that byte range is read — a record still missing its `\n` has no line
  to stop at, so each call re-examines it until the newline lands (gate
  a poll on `File.size` growth); the lines are read at the call, like
  `File.read`, and decode as its lines do (a UTF-8 BOM is skipped at
  offset 0 only; `\r\n` counts two bytes). An offset past the end (the
  file was truncated or replaced) raises naming both numbers; one that
  is not at a line start (the byte before it is not `\n`, nor a lone
  `\r`) raises — pass `0B`, a `next`, or a line's `end`. A read: `readonly` admits it, `pure` refuses.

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
  declare its encoding (`[<Millis>]`, `[<Seconds>]`) [D:wire-codecs], or
  convert via `Duration.toMillis` into an int field. Interpolation holes
  render Durations directly (`$"took {elapsed}"`); command arguments
  do NOT — pass `Duration.toMillis d` or `show d` deliberately.
  TIMING [D:measure]: `Duration.measure : (unit -> 'a) -> 'a * Duration`
  runs the function and returns its result with the time it took — whole
  ms on a MONOTONIC clock, where `Instant.now () - t` is wall time and a
  clock step skews it. It times what the function DOES: a command capture
  is lazy, so `fun () -> $(make)` returns at once with nothing run — end
  it with `| text`, `| complete` or `|> Seq.freeze`. One command needs no
  wrapper: `| complete` carries `elapsed`. `pure` refuses `measure` (it
  reads the clock).

```weir
let (out, took) = Duration.measure (fun () -> sh -c "echo built" | text)
print $"{out} measured={took >= 0ms}"
let r = sh -c "exit 3" | complete
print $"exit {r.exitCode} timed={r.elapsed >= 0ms}"
```
- Absolute time is `Instant` [D:instant] — a POINT on the UTC
  timeline, the boring subset: no local zones, no calendar arithmetic
  (`t + 1d`-style "next day same wall time" does not exist; a shift is
  exact physical time — `t + 24h` means exactly 24 hours). `Instant.now ()`;
  `Instant.parse` reads ISO 8601 (`Z` or numeric offsets, normalized
  to UTC; a bare date is midnight UTC, and a time with no offset is
  read as UTC — the json/yaml `[<Iso8601>]` codec too; RFC 3339's space separator, lowercase
  `t`/`z`, a seconds-less `HH:MM` (as :00) and fractions past 7 digits read, truncated); `Instant.parseWith`/`tryParseWith`
  read NAMED formats for log lines and cert dates — `%Y %m %d %e %b
  %H %M %S %f %z`, prefix semantics (the line's tail rides free), no
  `%z` means UTC. A defect in the FORMAT (an unknown directive; a lone
  trailing `%`, where `%%` is the literal; no full date) raises from `tryParseWith`
  too, whatever the input. `instant - instant` IS a `Duration`
  (`expiry - Instant.now () > 24h * 300`); `instant ± duration`
  shifts; two points never add (teaching error); in `Instant.now () + d`
  an unknown `d` infers as a Duration (`let at d = Instant.now () + d`
  then `at 5m`). Ord/Eq admit —
  instants sort and compare. `Args.load`/`Env.load` parse ISO into
  `Instant` fields (`--since 2026-08-01`). No JSON/YAML on its own —
  declare the field's encoding [D:wire-codecs]: `[<Iso8601>] at:
  Instant` (text), `[<EpochMs>]`/`[<EpochSec>]` (integers); one
  declaration both directions read, so the round trip cannot drift.
  A codec that would drop precision (`EpochSec`, `Seconds`) RAISES on
  write rather than truncate. Codecs touch only the json/yaml
  boundaries — never `show` or `==`; combine with a wire key as
  `[<EpochMs; Wire "ts">]`; they apply to `T`, `Option<T>` or
  `seq<T>` fields. Command argv stays deliberate.
  `show` renders ISO UTC.
- Identifiers are `Uuid` [D:uuid] — its own type, not a string.
  `Uuid.v7 ()` is time-ordered and STRICTLY INCREASING within the
  process (a counter in `rand_a`), so v7 ids sort by creation as
  uuids AND as text — the append-only log key. `Uuid.v4 ()` is
  random; `Uuid.v5 Uuid.ns.dns "name"` is name-based and
  deterministic (`Uuid.ns : UuidNamespaces`, a record of
  `dns`/`url`/`oid`/`x500`, or any uuid as your
  own namespace). `Uuid.v7At t` stamps a given `Instant` (ms-truncated;
  orders with v7 only when `t` lies between the last id and now;
  raises before 1970). `Uuid.parse` reads 8-4-4-4-12 or 32 bare hex,
  any case, optional `urn:uuid:` — never braces, never surrounding
  whitespace (`Str.trim` first); it RAISES on anything else,
  `Uuid.tryParse` returns `Option`.
  `Uuid.version id : int`, `Uuid.instant id : Option<Instant>` (`Some`
  for v7 only), `Uuid.toString` (lowercase canonical — what `show`,
  JSON and argv use), `Uuid.nil`/`Uuid.max`, `Uuid.toBytes`/
  `fromBytes` (16 bytes, big-endian). Eq/Show/Ord admit (sort/min/max)
  but there is no `<` — identifiers are not quantities, as strings —
  and that holds through a generic function (`let before a b = Some a <
  Some b` called with Uuids is a check error) [D:uuid-unordered-generic].
  JSON and YAML fields CROSS (the canonical string); `$id` splices into argv as
  that text; `print id` prints it [D:print-canonical]. `v4`/`v7`/`v7At`
  are ambient effects like `Instant.now` (`pure` refuses them,
  `readonly` admits); `v5` is pure.
- Secrets are `Secret` (a plain string inside — a RENDERING marker, not
  memory protection): `show` renders `***` (including a `Secret` field
  inside a shown record), interpolation REFUSES (`$"tok: {s}"` is a
  check error), `to json`/`to yaml` REFUSE, `print` refuses — each
  naming `Secret.reveal`, the one exit. It DOES splice into argv in the
  clear (`curl -H $auth`, reified too: `… | complete`/`line`/`$e(…)`;
  and as an env value: `TOKEN=$s cmd`, `within env TOKEN=$s` —
  `ps`-visible, a stated non-claim) — while weir's own messages that
  show the command line ("command failed …: curl -H ***") mask the
  spliced word [D:secret-argv-mask]. `Eq`
  compares (`s1 == s2`), `Ord` refuses. Produced by `Env.load`/`Args.load`
  `Secret` fields (env is the CI secret channel), `File.readSecret p`
  (a mounted secret file), a `Secret` field READ by `from json`/`from
  yaml`/`from toml` (a vault/API token — wrapping on the way in is the
  safe direction [D:secret-read]; when the type holds a `Secret`
  anywhere, a read error cites `<excerpt withheld: the type holds a
  Secret>` instead of the document), and `Secret.of` (assert secrecy, for
  computed secrets — the safe direction). `Secret.map (fun t -> "Bearer " + t) s`
  keeps a derived value secret; a raise inside it keeps its kind and
  the builtin's name but withholds the message (`fromBase64: failed
  inside Secret.map — the message is withheld …`); `[<Default>]` on a `Secret` field is
  rejected. Qualified-only (no bare `of`/`map`). Not memory-hardening:
  the value is an un-zeroed managed string (see SECURITY.md).
- HTTP is `Http.send : HttpRequest -> HttpResponse` (a record + one
  runner, no new grammar). The common case is a CONSTRUCTOR:
  `Http.send (Http.get u)`, `Http.send { Http.post u with auth = Bearer
  tok; body = Json payload }` — one per method
  (get/post/put/delete/patch/head/options/query), each equal to `{
  Http.defaults with method = M; url = u }` (`HttpMethod` =
  `Get`/`Post`/`Put`/`Delete`/`Patch`/`Head`/`Options`/`Query`/`Other of string`). `Http.expect : HttpRequest
  -> seq<string>` [D:http-dx] is the raising read (`curl -sf`'s
  posture): body out, raises on non-2xx naming method, redacted url,
  status and a capped body snippet — `Http.get u |> Http.expect` is the
  bare GET read [D:fetch-retired]; when the error body is data to
  inspect, `Http.send` binds it instead. A mutating-method
  `Http.expect` inside a `plan` is a check error (no response to
  return; `Http.send` captures the Op) when check can tell the method
  (`Http.post u`, a literal request; `Http.defaults` and copies of it
  are GET); a request whose method it cannot tell (held in a variable,
  a helper's parameter) is refused at run if it mutates. An `Other` verb counts as mutating
  unless it is GET/HEAD/OPTIONS/QUERY/TRACE (any casing), so
  `Other "PURGE"` is captured by `plan` (`readonly` refuses every
  `Other`: the verb is not known at check).
  `url |> Http.withQuery [(k, v)]` percent-encodes
  a query string (appended to an existing one with `&`, placed BEFORE
  a `#fragment` — a parameter inside the fragment is never sent). `resp |> Http.header "etag" : Option<string>` reads a
  header case-insensitively, from ANYTHING with a `headers` field
  [D:header-any-record] — a response, a `within serve` handler's
  request (`req |> Http.header "authorization"`), a response being
  built — (HTTP's own law — a hand-rolled
  pairs filter misses ETag vs etag) — the first line's value;
  `Http.headerAll` is the multiplicity read for repeating headers
  (Set-Cookie): one entry per received header line, wire order kept,
  values verbatim (never split or comma-joined). `Http.query` is the QUERY method (idempotent, so
  `retry` around it is safe by definition). TLS verification is ON;
  `{ req with insecure = true }` disables it for ONE request (a loud
  per-call field for self-signed clusters). `Http.defaults` is the
  template (Get, 30s timeout, secure); any positive Duration is an
  enforced `timeout`, however long [D:long-waits]. Every request sends
  `User-Agent: weir/<stamp>` (the `--version` string) unless the
  caller sets one — an explicit `User-Agent` WINS (via `headers` or
  `secretHeaders`, any casing) and exactly one is ever sent. The same
  law for `Content-Type`: the body kind sets its default (`text/plain`
  for `Text`, `application/json` for `Json`,
  `application/x-www-form-urlencoded` for `Form`), an explicit header
  (any casing) WINS, and exactly one is ever sent — never a
  comma-joined pair [D:http-content-type-override]. The framing
  headers `Content-Length` and `Transfer-Encoding` are refused before
  send — the transport frames the body itself. The
  default is applied at SEND time, not a field of `Http.defaults` —
  so a shown/pinned request stays stable across releases, and `show
  req` does NOT display the UA the wire will carry [D:http-ua]. `auth` is a UNION,
  `Auth` (`NoAuth`/`Bearer of Secret`/`Basic of string * Secret` — Basic does
  the base64); a `Secret` carries WHOLE (interpolating a token is a
  check error) and `show` masks it. Status is DATA (`if resp.status >=
  400 then fail …`, a 404 binds); only TRANSPORT failure raises, naming
  the host that failed — a redirect's target, not the origin (and a
  redirect loop — past 50 hops it raises, naming it). The proxy comes
  from `HTTP_PROXY`/`HTTPS_PROXY`; a `NO_PROXY` entry bypasses it as
  curl reads it — `example.com` (or `.example.com`) for the host and
  every subdomain, trailing dots ignored, a non-ASCII host matched by
  its punycode (write the entry as `xn--…`), `*` for every host, an
  address or a CIDR (`10.0.0.0/8`, `::1`, bracket-less) for an IP
  host, no ports. A malformed proxy variable (`http://h:99999`) raises,
  naming it — never a silent direct connection. A URL's
  `user:pass@` is sent as `Authorization: Basic` (percent-decoded),
  as curl does, unless the request sets Authorization; displays mask
  it. A dead proxy, a proxy
  refusing the tunnel (407, 403, 502) or closing the connection is
  named in the error — host:port, never
  its credentials. `auth` plus an
  explicit `Authorization` header is refused (two credentials). A
  header the wire cannot carry raises before anything is sent, naming
  the header — a CR/LF/NUL byte, a non-token name (`"Bad Name"`), a
  control or non-ASCII value byte, or a body header (`Content-Type`,
  `Expires`) on a `NoBody` request; for a secret value (`auth`,
  `secretHeaders`) the message gives the byte offset, never the
  character. On a
  cross-origin redirect `auth`, every `secretHeaders` name and a plain
  `Authorization`/`Proxy-Authorization`/`Cookie` header are dropped. The
  body is `NoBody`/`RawJson of seq<string>`/`Text of string`/`Form of seq<string * string>`
  [D:json-value] — `Json value` (or `value |> Json`) BUILDS a `RawJson`
  from the VALUE (any shape `to json` admits, the same law checked at
  the call site), byte-exact to the wire (the curl `-d` mangling this
  exists to prevent); `Json` is never a function value or a pattern.
  Lines already rendered are `RawJson lines`, the case a `match` sees —
  `Json (x |> to json)` checks but sends the lines as an array of strings.
  `Form` percent-encodes
  its pairs at send (withQuery's escaper) with
  `application/x-www-form-urlencoded` — the token-endpoint shape, never
  hand-built `k=v&…`. `resp.body |> from json
  T` reads the response — pretty-printed or minified, one document
  either way; for a plain GET, `curl url |> from json T` is still the
  spelling. `secretHeaders` for credential headers; headers stay
  PAIRS (`seq<string * string>`), never a map — duplicate header
  names are legal HTTP (Set-Cookie), and a map cannot hold them;
  parallel
  fetches are `urls |> Seq.pmap (fun u -> Http.send { Http.defaults with
  url = u })`.
- Params are idents, `()` (a unit param: `let cleanup () =`;
  `cleanup 5` is a type error), parenthesized irrefutable patterns
  (`let dist (x, y) =`), or bare record patterns [D:record-patterns].
  REFUTABLE patterns stay rejected ("this pattern can fail; use match").
- No async/task/await — processes and pipelines are the concurrency
  model. A task that truly needs async belongs in full F#, not weir.
  For fan-out over items: `xs |> Seq.pmap (fun x -> ...)` (parallel,
  ordered results) / `Seq.piter` for effects (`pfor x in xs do` is its
  loop spelling) — sized for I/O-BOUND
  arms (spawns/waits/sleeps): the DEFAULT ceiling is PER FAN-OUT and
  shrinks with nesting — 64 at top level, 8 inside a worker, and a
  fan-out nested twice runs serially — so nested fan-outs cannot multiply into a width
  nobody chose (64 outer x 8 inner caps the product at 512).
  `Seq.pmapWith n` / `piterWith n` / `pfirstWith n` set the ceiling
  explicitly and are NEVER reduced: a written number is the author's
  decision, nesting included.
  Every arm runs even if one fails; the first error BY INPUT ORDER
  rethrows after the join. The exception is `exit n` in an arm: it
  stops the fan-out (no new arm; the arms in flight are cut and joined,
  their `always` cleanups whole — a read is cut too, even of a pipe
  an orphan holds) and the script exits n, never masked by another
  arm's error [D:fanout-exit] [D:scope-tree]. Workers fork the session:
  `cd` inside a worker is worker-local and gone at the join — force
  worker output inside the worker (`Seq.head`/`Seq.freeze`) if its cd
  matters. The RACE is `xs |> Seq.pfirst (fun x -> ...)`: the first
  arm to SUCCEED wins, losers' spawned processes are tree-killed and
  their failures never surface (all-failed rethrows the first by
  input order; empty raises). `Seq.pfirstWith n` sets the ceiling.
  Losers are cancelled at their next builtin call, command, sleep or
  Http send (an in-flight request is cut), and `pfirst` waits for
  every loser before returning — AFTER `pfirst` RETURNS, NO LOSER
  EFFECT RUNS [D:pfirst-join]; every evaluated step is a boundary, so
  only a builtin's own loop (`Seq.length` of a huge range) holds the
  return until it ends, and a loser's `always` cleanup
  still runs whole, its commands included (before the return). A
  loser blocked reading stdin or a FIFO is cut too (POSIX; on Linux the
  cut closes the FIFO, so a later read gets the writer's data
  [D:fifo-read-polled]), and so is one writing, hashing or copying a FIFO
  (Linux; `File.writeAtomic` refuses a FIFO) [D:fifo-ops-polled]; `Dir.copy`
  recreates a FIFO and never opens it [D:dircopy-special]. `exit n` in an arm ends the race and the
  script, as in `pmap`.
- A SCOPED background process is `within proc srv = <command>` +
  an indented block [D:scoped-procs]: the scope IS the lifetime —
  at every exit (normal or raise) the process TREE is killed and
  reaped (`cmd | exec` inside the scope — inside any `within` — is a
  check error, the one exit that would skip the kill
  [D:exec-scope-refused], through helpers too [D:exec-scope-transitive]); there is no `&` — an unscoped BACKGROUND
  child is unrepresentable. A bare FOREGROUND command is synchronous (weir
  waits for it), so the no-orphan claim's one gap is weir dying WHILE
  it waits: the group signal or the controlling terminal's HUP reaps
  the child then, and a child that refuses INT and HUP outlives weir
  — the `kill -9` carve-out's register [D:pty-review].
  The readiness
  wait is `poll timeout=10s watch=srv` + `Net.portOpen <port>` as the
  body — `watch=` fails at the next interval tick if the child dies (its last output rides
  the error) and stamps the child's state on a timeout. The handle is
  data: `Proc.pid`/`running`/`tail`; `Proc.wait` lets it finish
  naturally (exit code as data); `Proc.stop` tears down early. BOTH
  the child's streams spill to files in a managed tmp dir — never the
  parent's terminal or its stdout DATA channel (a server logging to
  stdout cannot break `weir script | next`); the spill is bounded by
  disk, not memory, and `Proc.tail` reads its last ~100 lines (from
  the spill's end, at most 1 MiB; a line cut by that window starts
  with `…`) [D:proc-tail-window]. THE
  SURFACING RULE: a scoped child's own exit is DATA, the one place
  raise-by-default does not apply — failure becomes visible through
  `watch=` or `Proc.wait`, nowhere else. Nested scopes release LIFO.
  The command position takes splices and env sigils like any command;
- A SCOPED HTTP LISTENER is `within serve srv port=8080 handler=route`
  + an indented block [D:http-serve]. The head is the server's name,
  then `key=value` OPTIONS — `retry`'s rule, each pair one field of
  `Server.defaults` [D:serve-defaults]: `bind` (a `ServerBind` [D:serve-bind-type]:
  `Server.loopback` — the default, 127.0.0.1 and ::1, a Host not naming
  them gets 404; `Server.any` — every interface, `::` dual-stack or
  0.0.0.0 without IPv6, the in-cluster shape; or
  `ServerBind.create "10.0.0.5"` for one address — the Host check
  follows the ADDRESS: a loopback literal keeps it, past loopback EVERY
  Host reaches the handler [D:serve-bind]. `ServerBind` is a validated
  type over the string `loopback`/`any`/an IP: a `ServerBind` field in
  an `Env.load`/`Args.load` record or a json document is checked as it
  is read, and a string in the slot is a check error), `port` (an `Option<int>`,
  default `None` = an ephemeral port the kernel picks
  [D:serve-port-option]), `maxConcurrent` (default: the processor
  count, at least 8), `maxQueued` (16 per default slot; past it the
  server answers 503 with `Retry-After` [D:serve-queue]), `bodyTimeout`
  (30s), `maxBody` (16MiB), `handler`
  (default: a landing page — `GET /` 200 saying no handler is set,
  anything else 404). IN `key=value` OPTIONS A PLAIN VALUE FOR AN
  `Option` KEY MEANS `Some`: `port=8080` is `port=(Some 8080)`
  (`port=None` still checks), and `retry timeout=2m` likewise — never in
  a record you write. The options are the record `ServerConfig`, so
  `within serve srv = cfg` takes one (`let cfg = { Server.defaults with
  port = Some 8080; handler = route }`) — ONE record, the handler its
  field; a second word after it (`= cfg route`, the pre-0.0.87
  spelling) is a parse error [D:serve-one-record]. NO BLOCK: `until stopped`
  directly under the head (`within serve srv` / `until stopped`) serves
  until the stop signal and prints `serving on http://localhost:<port>
  — Ctrl+C to stop` on stderr; with a block weir prints nothing. A head
  with neither a block nor `until stopped` is a parse error. The
  socket lifetime IS the block — served until the scope exits
  (normal, raise, SIGINT/SIGTERM) and CLOSED on every path, so the
  port frees (a second bind then succeeds). Same no-orphan discipline
  as `within proc`, port edition. The handler is a plain SYNCHRONOUS
  `HttpServerRequest -> HttpServerResponse` function — no async
  surface; the runtime multiplexes connections on tasks under it (the
  `pmap`/`spawn` doctrine). It ROUTES with an ordinary `match` on
  `rq.method, rq.path` — weir's union dispatch, not a routing
  framework: a string arm for a fixed path, a `Regex` arm to capture a
  segment (`| Post, Regex @"^/topic/([^/]+)$" topic -> …`). Anchor it
  with `^…$` so the regex matches the WHOLE path: the `Regex` pattern
  is a search, so without them `/x/topic/a/b` would match too.
  `HttpServerRequest` carries `method`/`path`/`query` (the raw string,
  no leading `?` — `Str.trySplitOnce "=" req.query`)/`headers` (pairs,
  one per value: a repeated header such as a proxied `X-Forwarded-For`
  chain arrives whole, in wire order within the name; compare names
  case-insensitively)/`body` (request text;
  request-body streaming is out of scope v1). `method` is `HttpMethod`:
  a well-formed verb the union does not name (`TRACE`, a proxy's own)
  reads as `Other of string` so a handler can route on it (`| Other v ->
  …`, 405 by choice); `QUERY` reads as `Query`; a malformed method token
  is refused at the boundary with 400. The response `body` is an
  `HttpBody` — the SAME union the `Http` client uses (`NoBody`/`Text`/
  `RawJson`/`Form`), plus `Stream of seq<string>`: the runtime PULLS and FLUSHES
  each element as produced (chunked, SSE-shaped: one event per element,
  one `data:` line per line of it — a newline cannot forge an event), so a lazy
  producer streams incrementally — the client sees early elements before
  the seq ends. `Events of seq<ServerEvent>` (`evs |> Reply.events 200`,
  `type ServerEvent = { id: string; data: string }`) is the same stream
  with an `id:` on each event [D:serve-event-id]: a browser's
  EventSource that reconnects sends the last id back as the
  `Last-Event-ID` request header (`req |> Http.header "last-event-id"`), so a
  handler resumes from there; an id is ONE line (a break or a NUL is a
  producer failure), `""` sends none. A stream whose CLIENT LEAVES is
  CUT where it waits [D:serve-stream-cut] — a producer that sleeps or
  runs a command between elements ends there, its children killed,
  nothing recorded; no heartbeat element is needed. An OPEN stream holds
  no handler slot (`maxConcurrent` does not bound subscribers
  [D:serve-stream-slot]) and no thread while its producer waits
  [D:serve-stream-suspends]. If a `Stream` producer RAISES mid-body, the failure is
  surfaced to the script through `Server.streamErrors srv` (the
  designated channel, Proc.wait's shape — it is not raised out of the
  handler), and the client sees a TRUNCATED body: the connection closes
  without the final empty chunk (curl exits 18), never a clean end. A
  response header the wire cannot carry (a non-token name, a control or
  non-ASCII value byte, CR/LF) is refused, never dropped: a 500 to the
  client, the header and reason on `Server.streamErrors`. A handler
  that RAISES (or returns a status outside 100–999) answers 500 and is
  recorded there too (`serve handler on GET /x failed: …`); a REPL
  `^C` that cuts a handler is no failure: its connection closes
  unanswered and nothing is recorded [D:repl-interrupt]. A HEAD, 1xx, 204 or 304 reply carries no body bytes
  whatever the handler returned (HEAD still declares the GET length).
  Framing and hop-by-hop headers a handler returns (`Transfer-Encoding`,
  `Content-Length`, `Connection`, `Keep-Alive`, `TE`, `Trailer`,
  `Upgrade`) are dropped — the server frames the response.
  When the scope closes, handlers still running get 2s together to
  finish; past that each is cut at its next builtin call, command,
  sleep or Http send (the `pfirst` loser's cut, its children killed),
  so NO HANDLER EFFECT LANDS AFTER `within serve` RETURNS [D:serve-cut]
  (its late response is dropped); a cut handler's `always` cleanup
  runs whole, as long as it takes, before the scope returns, and pure
  computation holds the return as a `pfirst` loser's does
  [D:serve-cut-joins-cleanup]. A script's signal closes it the same way,
  its handlers cut at once: the close waits at most 2s, then joins
  their cleanups whole [D:serve-drain-signal].
  `maxConcurrent` bounds handlers-at-once (the `pmapWith` law);
  excess queues; pipelined requests are answered in order. A request
  whose `Host` is not a loopback name (`127.0.0.1`, `localhost`,
  `[::1]`) gets a 404 before any handler runs. The body is read before a
  handler slot is taken, so a slow upload never holds one: `bodyTimeout`
  (a `Duration`, OPTIONAL — default 30s) bounds that read (408);
  `maxBody` (a `Size`, OPTIONAL — default 16MiB) bounds its size, a
  larger body answered 413 without being buffered [D:serve-max-body].
  `req.body` is decoded per the request's declared charset (UTF-8 when
  none); a charset weir cannot decode is answered 415 before any
  handler, never guessed at [D:serve-charset].
  A config LITERAL naming `port` and `maxConcurrent` may leave the
  other fields out (`{ port = Some 8080; maxConcurrent = 4; maxBody =
  1MiB }`); they rest at `Server.defaults`. The handle surface is `Server.port`
  (the port actually BOUND — the kernel's pick under `None`)/`Server.running`/
  `Server.streamErrors` — no `stop` (the scope IS the teardown). ONE type
  family: `HttpMethod`, header pairs and the body union are shared
  client↔server; only the records differ where the wire does
  (`path`+`query` not `url`, no `auth`/`timeout`). BOUNDED OUT v1, each a
  stated non-goal: TLS (reverse-proxy posture), a routing DSL, WebSockets
  (the study proved them unneeded), request-body streaming, HTTP/2.

```weir
// the scope opens the socket and frees it on exit — this block binds
// the handle, asks itself two routes, and exits (no outside client)
let route = fun rq ->
    match rq.method, rq.path with
    | Get, "/health" -> Reply.text 200 "ok"
    | Post, Regex @"^/topic/([^/]+)$" topic ->
        Reply.text 202 $"queued on {topic}"
    | Get, "/stream" -> HttpServerResponse { status = 200; headers = []; body = Stream ["a"; "b"; "c"] }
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
- A bare `within` (no kind) + `always` is the exit discipline alone
  [D:within-always]: the indented body runs, then the `always` block
  runs on EVERY exit — normal, `fail`, `exit n`, SIGINT/SIGTERM (not
  `kill -9`, the standing carve-out; `cmd | exec` in the body is a
  check error, like `exit` inside `always` [D:exec-scope-refused]). On a signal the body's commands
  stop, but the `always` block's commands (and fan-outs) run — teardown
  commands are what it is for. A `pfirst` or `within serve` opened
  inside `always` still cuts its own losers and late handlers
  [D:cleanup-owns-its-cuts]. The rulings: a cleanup raise on
  a CLEAN exit propagates (always is never where a raise disappears);
  when already unwinding, the ORIGINAL error wins and the cleanup's
  own failure goes to stderr with a marker; a failed inner cleanup
  never strands the outer scopes (teardown continues LIFO). `exit`
  inside `always` is a check error (teardown must finish); retry/poll
  inside are fine. ANY kind takes a trailing `always` too
  [D:within-always-any] (`within tmp d` + body + `always` + cleanup):
  the cleanup runs INSIDE the scope while the resource is held (tmp
  dir present, cd/env in force, lock held, proc/serve alive), the
  release follows, the binder is in scope — exactly a bare within
  nested as the body.
- `until stopped` after ANY `within`'s block (bare included, where it
  replaces the required `always`) HOLDS the scope [D:held-scope]: the
  block runs, then the scope waits for the stop request, then it
  closes by its NORMAL path — `serve` drains its in-flight handlers
  (2s, not the signal path's cut), `proc` tree-kills, `always` runs
  whole — the statements after it run, exit 0. Order is block,
  `until stopped`, `always` (held, then cleaned up); `until stopped`
  after `always` is a parse error. While held, the first INT/TERM/HUP
  is the request and the second the teardown [D:stop-request]; a
  signal during the block itself is the teardown; with a stop already
  requested (sticky) the hold returns at once. `stopped` is a word
  after a within's `until`, not a value (any other word errors); the
  scope's value is the block's. Refused in `plan` and `pure`;
  `readonly` admits it. The server/sidecar spelling:
  `within serve srv handler=route` + body, then `until stopped` at the
  `within`'s column (or no body at all, for `serve`).
- `within lock "path"` holds an ADVISORY file lock for the block
  [D:within-lock]: created if missing, nothing bound (there is
  nothing to ask a lock). Blocking by default; `timeout=30s` bounds
  the wait and exhaustion raises, retry-style (a negative timeout, an
  empty path or a directory raises). Excludes across
  processes AND across `pmap` arms (flock semantics, per open file —
  probe-pinned), and interoperates with `flock(1)`. The one scope
  whose guarantee survives `kill -9`: the KERNEL releases the lock on
  any death. Advisory means a non-cooperating process can ignore it;
  on NFS and network filesystems advisory locking is unreliable — use
  a local path. Re-acquiring a lock you already hold (nested, or via
  a function) waits like any contender: give it a timeout. It is the
  only lock weir takes [D:lock-advisory], so the block may read and
  write the locked file itself (`within lock "state.json"` +
  `File.read`/`File.write` of it) on Linux and macOS. On Windows the
  lock is a real sharing mode and the holder's own reads fail: lock a
  SIDECAR file there (`within lock "state.json.lock"`), which works
  everywhere.
  pipelines and reifiers refuse (`| complete` WAITS — the opposite of
  backgrounding; compose inside `sh -c`); the block starts on the
  NEXT line (the command owns the rest of its own). THE NON-CLAIM,
  stated: normal exit, raise, SIGINT, SIGTERM, SIGHUP (the
  terminal closed, `kill -HUP`) and SIGQUIT (^\, no core dump,
  `$?` 131 [D:sigquit-teardown]) all close every scope (on the flow's
  own thread — the script's, a REPL entry's, on Windows too — so no
  statement runs after the signal; a flow stuck where no step comes
  has its cleanups run by a 1s backstop, still whole, once, LIFO
  [D:scope-tree]; a reader closing weir's stdout ends the script the
  same way, exit 141, no message) — at a tty AND detached (a
  `kill -INT`/`-TERM`/`-HUP` on a `setsid`/backgrounded weir unwinds
  the same way) [D:sighup-teardown]. After the unwind weir dies BY the
  signal, scoped or not (`$?` 130/143/129; a calling bash loop stops at
  one ^C) [D:die-by-signal]. A second signal hard-exits at once, the
  double-Ctrl+C escape: no cleanup runs or runs on, every child dies,
  and weir dies by the FIRST signal [D:hard-exit]. While a `repeat`
  runs or a scope is held (`until stopped`), the first INT/TERM/HUP is
  only a stop REQUEST — no unwind, no kill, exit 0 after the loop or
  scope — and the second is this teardown [D:stop-request]. `nohup weir …`
  keeps SIGHUP ignored. A hung-up terminal never aborts weir: console
  writes after the hangup are dropped, so the cleanups still run whole
  and weir dies by the SIGHUP [D:console-hangup] (a command's own write
  to the dead terminal is that command's failure). A full or closed
  stderr (`2>/dev/full`, `2>&-`) never aborts or fails a run either:
  `printerr`, `Log.*` and the final error write nothing and the exit
  code is the run's own; a closed stdin reads nothing and a closed
  stdout writes nowhere [D:console-write].
  A signal sent to weir's pid alone (`timeout`, `docker stop`, a CI
  cancel, a `kill -INT`) tree-kills the running foreground command and
  every fan-out arm's command too, scoped or not [D:sigint-reaps]. A
  terminal ^C while no `tmp`/`proc`/`serve`/`always` scope is open is
  not that [D:sigint-live-scopes]: when weir is the
  terminal's foreground group the ^C reached the command too, so weir
  kills nothing, waits for it (its own ^C handling runs — terraform,
  make, a Python traceback), then dies by the SIGINT (a second ^C
  kills it and exits at once); the cost is that a `kill -INT`
  of an interactive weir that is the foreground group behaves the same,
  and its child may survive [D:sigint-terminal-group]; an
  arm the teardown kills is the teardown, never a "command failed"
  [D:teardown-kill-not-failure]. The tree kill reaches every
  descendant still linked to the command by parent pid (a `setsid`
  child included); one that daemonized away (`(cmd &)`) is out of
  reach [D:tree-kill-walk]. An `always` cleanup running or about to
  start when the signal lands runs whole, its commands too, then the
  signal's exit [D:teardown-never-preempts]; at a terminal its commands
  start with SIGINT and SIGQUIT ignored, so a terminal ^C or ^\ cannot
  kill them, while they keep the terminal and its input (a pager
  works; one that handles ^C itself still quits on it)
  [D:cleanup-sigign]. Without a tty, a group-directed TERM/HUP (`kill --
  -pgid`) that kills a cleanup's running statement command is the
  signal's and the cleanup runs on; a value the cleanup captures from a
  killed command fails instead — a truncated output is never a value
  [D:cleanup-group-signal].
  A `pmap`/`piter`/`pfirst` takes no new arm after the signal (or the
  closed stdout), and arms already running are cut at their next
  builtin call, command, sleep or wait and JOINED before any
  enclosing scope closes [D:teardown-joins-arms] — no arm effect lands
  after a lock is released or an `always` begins; a read is cut too
  (a FIFO, a pipe an orphaned grandchild holds), so only an arm busy
  in a builtin's own loop holds the teardown (a second signal
  hard-exits) [D:scope-tree].
  Two carve-outs, both by design: `kill -9` of weir itself cannot, by
  definition — no userspace design closes that hole (nor can SIGUSR1,
  SIGUSR2 or SIGALRM, whose default ends weir at once); an inherited
  ignored SIGTERM stays ignored, as in shells
  [D:sigterm-inherited-ign]; and a weir
  BACKGROUNDED WHERE JOB CONTROL IS OFF (`weir … &` in a script,
  `sh -c 'weir … &'`, after `set +m`) with a controlling terminal
  inherits SIGINT ignored — the shell's rule for a background command
  — so a terminal Ctrl+C does not reach it, and neither does a `kill
  -INT` of its pid (send SIGTERM, or SIGHUP unless `nohup` ignored that
  too) [D:sigint-ignored-tty]. With job control on (`weir … &` or
  `nohup weir … &` typed at an interactive shell) SIGINT stays live:
  `kill -INT` works as usual [D:sigint-ignored-jobcontrol]. AND THE MIRROR non-claim: the
  tree-kill weir performs lands as SIGKILL on the CHILDREN too
  (measured: wait = 137), so `within proc` does not run your child's
  cleanup — a child that traps SIGTERM to flush state, remove a
  lockfile or deregister never gets the chance. A child that must
  OUTLIVE the script is a daemon — write a unit file; weir declines
  nohup.
- `pure` + an indented block is the PURITY ASSERTION
  [D:pure-stage1]: the body must reach NO effect — filesystem,
  commands, network, environment, console, clock, any `within`
  resource — or check refuses, naming the offender at its site.
  `Self.stdin` counts (reading drains the input stream); the per-run
  `Self` constants and union constructors are pure.
  `let pure f x = …` is the binding spelling (weir's one post-let
  modifier; an impure body is a check error, and the binding keeps
  its `(pure)` hover badge). Opt-in ONLY: weir stays effect-normal —
  nothing outside a `pure` region is ever gated. Conservatism is the
  law: an unknown callable (a function-typed param, an import's
  member) forfeits purity — the judgement may refuse a truly-pure
  body, it never accepts an effectful one. `pure` is its own head,
  never `within pure`.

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

- `readonly` + an indented block is the READ-ONLY ASSERTION
  [D:pure-stage2], ONE TIER UP from `pure`: the body must reach no
  EXTERNAL MUTATION — `fs.write`/`fs.delete`, `proc` (a command or a
  Proc member), `cd`, console writes (`Term.title` too), the mutating HTTP methods
  (POST/PUT/DELETE/PATCH and any `Other` verb), any `within` resource — but AMBIENT READS
  are fine: `fs.read`, `Env`/`Args`, `pwd`, `Path.home`/`configHome`/
  `stateHome`/`cacheHome`, `Term.width`/`Color` (they read the terminal),
  the clock (`Instant.now`), the
  `Uuid` generators, the query HTTP methods (`Http.query`, and
  `Http.send`/`Http.expect` of a GET/HEAD/OPTIONS/QUERY request), and
  `Self.stdin` — all refused by `pure`. So
  `readonly == only ambient-input`, and a `pure` body (only ∅)
  is trivially read-only. A reachable mutation is a located check
  error naming the offender AND its class ("this 'readonly' block
  forbids external mutation, but 'File.write' writes the filesystem —
  reads are allowed"). The line is [PLAN-plan-apply]'s too: the same
  ambient/mutation partition drives `--can`'s class grouping (ambient
  reads vs mutations) and plan/apply's reads-run / mutations-capture
  rule. Opt-in ONLY, effect-normal outside, its own head — never
  `within readonly`.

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

- `plan` + an indented block is the PLAN/APPLY CAPTURE [D:plan-apply],
  the third standalone head — dry-run as a language primitive. The
  body runs, but its external MUTATIONS (`File`/`Dir`/mutating-`Http`)
  are CAPTURED as `Op` values instead of performed, while AMBIENT
  READS still run (a script reads to decide what to write). The block
  yields a `Plan` — an equatable, showable value over a `seq<Op>` you
  inspect, diff, confirm, then apply. Two plans compare directly (both
  capture, neither performs), so `plan <actual> == plan <expected>` is
  the mock-free test; `Plan.ops` gives the raw ops for a per-op assert
  (`(pl |> Plan.ops |> Seq.exactlyOne) == WriteFile(p, c)` — the
  parens are needed, `==` binds tighter than `|>`, and a recorded op
  holds the ABSOLUTE path; a bare `seq<Op>` itself is not equatable,
  so compare plans or ops, not the seq).
  `Plan.preview` renders human lines (wrote nothing), `Plan.isEmpty`,
  and `Plan.apply` performs in capture order. The Op arms are the mutation surface: `WriteFile of
  string * seq<string>`, `WriteFileAtomic` (`File.writeAtomic`; apply
  replaces the file atomically too), `DeleteFile`, `Copy`/`Move`/`CopyDir`/`MoveDir of
  string * string`, `MakeDir`, `DeleteDir` (empty only), `DeleteTree`
  (`Dir.deleteAll`), `HttpSend of HttpRequest` (a
  mutating method only — an `Other` verb included unless it is a safe one; `show` masks the auth Secret). Content is
  snapshotted at plan time, so `preview == apply`. Each captured op
  checks its preconditions at capture against the filesystem as the
  plan's earlier ops leave it, and raises there with the direct call's
  error (copy onto an existing or planned file, delete of a missing or
  already-deleted file, copy/move from a missing source, `Dir.delete`
  of a dir the plan filled, a write, copy or move into a missing or
  deleted dir, a `Dir.copy`/`Dir.move` into its own subtree), following
  symlinks as the kernel will (a write through `L` lands where `L`
  points; a delete or move acts on the link itself) —
  a plan never holds an op certain to fail at apply. The refusals:
  `proc` inside a plan (a spawned binary is uncapturable — plan covers
  weir-native mutation only), the parallel combinators inside a plan
  (`Seq.pmap/pmapWith/piter/piterWith/pfirst/pfirstWith` and `pfor` —
  their arms run on threads outside the plan's capture frame; fan out
  outside the plan [D:plan-refuses-fanout]), `within serve` inside a plan
  (its handlers run on the server's threads, outside the capture too),
  `apply` inside a plan (a capture cannot
  be captured — apply OUTSIDE), a known-after-apply read (any file
  read, existence check or listing at, under, or over a path an
  earlier captured mutation changes would see stale state — a write in
  `d` makes `Dir.list d` and `Path.glob "d/*"` refuse; a captured
  `Dir.deleteAll d` makes every read under `d` refuse; paths compare
  through symlinks both ways, case-folded on Windows and macOS, a
  `File.write` also refuses a read through another HARD LINK to its
  file, and an inner `plan` sees every enclosing plan's ops), and a captured
  op under a `within tmp` dir opened inside the plan (the dir is gone
  before apply — build the content in memory, or do the tmp work
  outside the plan).
  `apply` is NOT transactional: it stops at the first failing op with
  prior ops done, no rollback (that is the IaC line weir does not
  cross). `confirm` is your own branch on a Plan value, not a builtin.
  Opt-in, effect-normal outside, its own head — never `within plan`.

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

- A `let` RHS takes command mode wherever lets go — top level AND
  inside bodies (`let tree = git rev-parse $c |> Seq.exactlyOne` in a
  function); `$()` covers sub-expression positions. `function | pat -> e | …`
  is the implicit-match lambda (`fun x -> match x with …` exactly;
  first `|` optional, guards work) — the usual spelling for
  `Seq.choose` over lines.
- No `while`. The loops: `for` over a seq (endless over
  `Seq.initInfinite`, which a signal TEARS DOWN mid-iteration),
  `retry` (attempts), `poll` (time), and `repeat` (until stopped,
  gracefully — below); a scope held with no loop is
  `within … until stopped` (the scopes section). For a long-running
  loop use `repeat`, not `for` over `Seq.initInfinite`. The bounded
  ones, `retry`/`poll`, are compound forms:
  `retry attempts=5 delay=30s` + an indented body block (optional
  total-time ceiling `timeout=2m` — an `Option<Duration>`, default
  `None`, a plain value in the head meaning `Some`
  [D:serve-defaults]; it cancels a pending delay), then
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
  [D:repeat] — the watcher/publisher/subscriber loop: run the block,
  wait the interval, run it again. While a `repeat` (or a held scope,
  `within … until stopped`) runs, the FIRST SIGINT/SIGTERM/SIGHUP (Ctrl+C
  on Windows) is only a REQUEST [D:stop-request]: nothing is cut or
  killed, the iteration in hand finishes (its own sleeps/polls/retries
  included — only the interval wait ends at once), `repeat` returns,
  the code after runs, and weir exits 0. A SECOND signal is the usual
  teardown (`always` runs, 130/143/129). The request is process-wide
  and STICKY: every `repeat` in a fan-out arm stops (the fan-out then
  completes), and a `repeat` starting afterwards returns without
  running its block. A `kill -TERM` of weir leaves the iteration's
  running command to finish; a terminal ^C reaches it too (as in
  bash), and a command started before the request that fails after it
  is the stop, not an error — the loop ends there
  [D:stop-caused-failure]. `interval=` is required and positive (a
  missing or literal-zero one is a check error). The rest mirrors
  `poll`: a bool block ends it when true, `until r` returns the value
  that passed, `timeout=5m` raises. Refused inside `plan`. A
  `for` over `Seq.initInfinite` also runs until a signal, but the
  signal TEARS IT DOWN mid-iteration — `repeat` is the graceful one.
  `repeat … until stopped` is a parse error (a repeat already ends
  when stopped); the loop-free hold is a within's `until stopped`.

```weir
let n = repeat interval=10ms
    1 + 1
until r
    r == 2
repeat interval=10ms
    print $"got {n}"
    true
```
- A loop CARRIES STATE with `from` [D:loop-state] — weir has no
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
  unit; the binder TYPES from the source [D:for-binder], so a
  `match x with | Case …` body dispatches). A bare command
  body is an ordinary statement: `for f in files do git add $f`
  streams and raises per iteration.
  `pfor x in xs do body` is the PARALLEL `for` [D:pfor]: exactly
  `xs |> Seq.piter (fun x -> body)` — `for`'s binder and body rules,
  `piter`'s everything else (the 64/8/1 default ceiling with no
  ceiling syntax — `Seq.piterWith n` sets one; unit body; arms finish
  in any order and their output INTERLEAVES — a command in an arm
  inherits the terminal at a tty, relays whole lines when redirected,
  so capture with `| complete` or collect via `Seq.pmap` for tidy
  output; first error by input order after every arm; refused inside
  `plan`; the same signal teardown). Effects only: `pfor x in xs -> e`
  and a `yield` body refuse, naming `Seq.pmap`.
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

- Graph/tree walks need no recursion [D:structural-walk] — the
  frontier/visited worklist is a builtin, bounded by construction (the
  visited set caps a finite graph; a 100000-step budget turns anything
  else into an error, never a hang). The frontier is FIFO
  (breadth-first, sibling order = the seq's order), so a parent is
  always processed before its children. `Graph.reach keyOf neighbors
  start` = every node reachable from start, each ONCE (cycles and
  diamonds safe — the string key dedups); the neighbor function IS the
  graph. `Tree.walk step root` walks for EFFECTS, parent-first: the
  step runs each node's effect and returns its children — so a child's
  existence may depend on the parent's effect (make the dir, then the
  files inside it). `Frontier.fold keyOf seed step frontier` is the
  power tool both derive from: the step folds an accumulator AND
  discovers children (`fun acc n -> (acc', children)`); a `""` key
  opts a node out of dedup (the tree convention).
  `Tree.fold children combine root` is the VALUE twin of `Tree.walk`,
  LEAVES-UP [D:tree-fold]: `combine node results` receives a node and
  its children's results in order (a leaf gets `[]`) and returns the
  node's result; the answer is the root's. It is what a recursive
  function over a tree would be — render a recursive union, total a
  directory, roll up a dependency. Linear, depth costs no stack, no
  dedup (a shared subtree folds once per parent), same 100000 budget.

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
  `Seq.groupBy` join the forcing family — reversal, ordering,
  counting and grouping need the whole input, so none of them returns
  from an infinite source [D:groupby-forcing]. `Seq.windowed n` is lazy (short
  source = empty seq, no partial window; n <= 0 raises). `Option.iter` runs a Some-only
  effect; `Option.orElse fallback opt` stays in Option
  (`defaultValue` is the one that unwraps). `Option.bind f opt` chains
  an Option-returning step (map without the re-wrap); `Option.flatten`
  collapses `Option<Option<T>>` to `Option<T>`. `Path.tempRoot ()` only
  READS where temp lives (it creates nothing, but `pure` counts it a
  filesystem touch and refuses it, as it refuses `Path.glob`);
  `Path.newTempDir ()` CREATES (owner-only, 0700, like `within tmp`'s
  dir and `within proc`'s spill files [D:private-temp]; cleanup is yours —
  `within tmp` is the scoped-cleanup spelling). Binding a `newTempDir`
  then `Dir.delete`/`Dir.deleteAll`-ing it in the same scope is a
  checker WARNING [D:newtempdir-lint] pointing at `within tmp` (which
  also cleans up on Ctrl+C/kill); `newTempDir` is for a directory that
  must OUTLIVE the scope, so an un-deleted bind is silent.

```weir
// bind chains an Option step; flatten collapses one nesting level
let step = fun x -> if x > 0 then Some (x + 1) else None
print (Some 5 |> Option.bind step |> Option.defaultValue 0)
print (Option.flatten (Some (Some 9)) |> Option.defaultValue 0)
print (Option.flatten (Some None) |> Option.defaultValue 0)
```
- Filesystem [D:fs-members]: `File.delete/copy/move/size` (copy/move
  = (src, dst), REFUSE existing destinations — delete first to
  overwrite), `File.exists` (a FILE at the path — false for a
  directory; `Dir.exists` is the directory question), `Dir.create`
  (idempotent, makes parents) /`exists`/
  `delete` (empty only)/`deleteAll` (RECURSIVE, destructive)/`list`
  (full paths, sorted, both kinds; `Path.glob "**"` recurses)/`move`
  (a rename; across filesystems it copies then deletes, as `mv` does,
  keeping directory modes and mtimes [D:dir-move-cross-device]);
  `Dir.copy` keeps directory modes, as `cp -R` [D:dir-copy-modes]. A
  symlink moves as the link (target text verbatim) with `File.move` and
  `Dir.move`, across filesystems too [D:file-move-link].
  Every failure names its path.

```weir
// File.exists asks for a file; a directory answers to Dir.exists
within tmp d
    print (File.exists d)
    print (Dir.exists d)
```
- `Seq.freeze` materializes (consume to completion, eager in-memory;
  STRICT — not for infinite seqs). When to force, three customers:
  REUSE (a command-backed seq re-runs its process per enumeration —
  force once, consume twice; `weir check` WARNS on the second pull of
  an unforced command-backed binding, indirect pulls included — two
  calls of a function reading it, a read in a `for`/`Seq.*` lambda,
  a lazy binding derived from it [D:reenum-indirect] — advisory, exit
  stays 0; the
  REPL echo of such a `let` shows `name (command-backed — runs
  on each use; type name to run it)` (`name : type (…)` under
  `#types on` [D:repl-types]) and NEVER runs it
  [D:repl-let-echo-lazy]); TIMING (a lazy `ls`/`Path.glob`/command
  re-runs on each read, so files created after the `let` show up;
  only an enclosing `within cd`/`within env` is captured where it
  was WRITTEN — outside any `within` it runs in the cwd/env current at
  the read, so a later `cd` moves it [D:ambient-capture-within]; force
  pins the
  data NOW); and the non-customer: a
  SPLAT (`$@xs`) forces at spawn by necessity — argv is finite, no
  explicit force needed at the splice.
- Concatenation is `Seq.append` (lazy; piped spelling puts the TAIL
  in the pipe: `tail |> Seq.append head`).
- The wider Seq surface [D:seq-gaps], all lazy unless said otherwise:
  `collect` (map-and-flatten — F#'s name; there is no flatMap) and
  `concat`; `find` (raises; `tryFind` asks) and `pick`/`tryPick`
  (choose-then-head in one pass); `indexed` (position pairs — mapi is
  `indexed |> map`); `takeWhile`/`skipWhile`; `distinctBy`/`countBy`
  (Eq on the key); `reduce` (fold without a seed, raises on empty) and
  `scan` (fold with intermediates, seed first); `chunkBySize` (the
  batching member); `except` (set difference, exclusions first);
  `replicate`; `initInfinite f` (F#'s: the endless `f 0, f 1, …`,
  lazy — the one infinite source; bound it with `take`/`takeWhile`/a
  slice before forcing); `max`/`min`/`maxBy`/`minBy` (Ord — scalars,
  `Option`, `[<Ord n>]`-numbered types; raise on empty; one pass, no sort); `take` (`first` is retired [D:first-retired]). Sums: `Seq.sum`
  and `Seq.average` take int, float, Duration or Size elements
  [D:seq-sum-additive] — the sum is the element type (empty: its zero);
  the mean of ints is a float, a Duration/Size mean keeps its type
  (truncated to whole ms/bytes), and an empty mean raises. Any other
  element type is a check error; an element type nothing determines is
  int (`let total xs = Seq.sum xs` is `seq<int> -> int`). There is no
  `Float.sum`/`Size.sum`/`Duration.sum`. `Seq.filter` teaches `where`.
  `Seq.groupBy` yields `(key, items)` PAIRS — F#'s own shape, the same
  tuples `countBy`/`zip`/`pairwise` speak; the pairs feed
  `Map.ofPairs` directly, any equatable key [D:groupby-pairs]; it
  FORCES the source before the first pair, as `countBy` does:

```weir
["aa"; "ab"; "b"]
    |> Seq.groupBy (Str.sub 0 1)
    |> Seq.iter (fun (k, g) -> print $"{k}:{g |> Seq.length}")
```
  An OPERATOR can be a value, UNAPPLIED only [D:operator-values]:
  `Seq.reduce (+)`, `Seq.fold (+) 0` — exactly `fun a b -> a + b`, so
  context resolves the overload (`(+)` sums floats/strings/Durations/
  Sizes where the elements say so). Admitted: `+ - * / % > < >= <= ==
  <>`. Partial application REFUSES, piped too (`(>) 10` and `10 |> (>)` read backwards — the
  message shows both lambda directions, as interchangeable only for
  `*`; for the rest it says the directions differ) — EXCEPT `(==)` and
  `(<>)`, which read the same either way [D:symmetric-sections]:
  `Seq.where ((==) "a")`, `Seq.where ((<>) 0)`; `(&&)`/`(||)` refuse (a value
  cannot short-circuit); the pipes and `>>` refuse (grammar /
  already the composed function).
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
  holds for a BARE lambda [D:bracket-lambda-body]: a field or element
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
  or-patterns `| "a" | "b" ->` / `| Debug | Info ->` [D:or-patterns]
  (one arm per alternative sharing the guard and body; v1 alternatives
  bind no names — split a binding one into separate arms; at most 64
  alternatives per arm — past that, `| x when Seq.contains x values ->`), and
  constructor patterns. **A non-exhaustive match is a hard error**, and
  guarded arms don't count as coverage — always include an unguarded
  catch-all or cover every case. The dual is also a hard error: an
  unguarded catch-all with arms below it (a lowercase name like
  `| clean ->` BINDS — a typo'd constructor swallows the match).
  A constructor pattern TYPES an unresolved scrutinee from its union
  [D:match-scrutinee-infer]: `let f x = match x with | Some n -> …
  | None -> …` checks with no annotation, nested payloads included
  (`Some (Ok n)` resolves the inner union too). The one exception is an
  AMBIGUOUS case — a name two unions share (`type A = Dup` + `type B =
  Dup`) — which stays a check error (nothing picks the union; match on
  typed data, or rename a case).
  An arm body takes BARE COMMANDS [D:match-arm-commands] — the
  case-runner idiom, no sigil: `| "build" -> sh -c "make"`. In
  statement position each arm streams; a value-position match (a `let`
  RHS) captures the last arm's chain as `seq<string>`. The chain ends
  at the next `| <pattern> ->`, so argv spelling `| x ->` needs
  quoting to stay an argument (a lone `x ->` is fine).
- `let x = e in body` inline; in multi-line scripts an indented `let`
  line closes at the next line of the same indent (F# light syntax).
- String/seq ops are data-last for piping: `Seq.where (Str.contains "err")`.
- Width and repetition are members, not hand-rolled loops
  [D:port-members]: `Str.replicate n s` (n copies concatenated;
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
  There is no `<<` and no `<|` [D:left-to-right-ops]: both are teaching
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
// tuples landed 2026-07-21 (flipped from must-fail; extractor proved it)
let p = (1, 2)

match p with
| (a, b) -> print $"{a + b}"
```

```weir
// literal patterns landed 2026-07-21 (this block flipped from
// must-fail — the doc-test extractor proves the edit)
let v = match 1 with | 0 -> 0 | _ -> 1
let cleanup () = printerr "cleaning"
cleanup ()
print $"{v}"
```

```weir-error
// (the ! district retired [D:district-retirement]: commands are ordinary statements)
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
- A command→command pipe hop is a RAW BYTE PIPE [D:byte-pipes]: no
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
- A bare STATEMENT command at a tty INHERITS stdout
  [D:colour-inherit]: the child sees the terminal (isatty true), so
  tools that colour for a tty colour under weir. So does every ARMED
  statement [D:armed-inherit] — a command in a
  `within`/`match`/function block body (REPL included), and a statement
  chain's TAIL (`git log | less` pages, `xs | fzf` picks) — so editors
  and pagers work there; `let x = vi f` still CAPTURES (a value), so an
  editor goes in statement position. Weir never
  holds the bytes (no guard or cap on that path: the bytes are the
  child's own, bash's posture; a child ending mid-line leaves its
  wart, also bash's). Every VALUE form keeps the pipe — `cmd |>
  print`, `$()`, `| complete`, reifiers — a value must DECODE and
  decoding requires a pipe: the one deliberate path divergence,
  chosen for colour. A redirected weir keeps the pipe everywhere
  (byte laws intact — and the child would see a pipe in bash too).
  For colour in a CAPTURED form, most tools honour their own env
  convention: `let c = Env.ofPairs [("FORCE_COLOR", "1")]` then
  `$c(cmd | complete)` — per-tool foreign conventions, deliberately
  not a weir feature.
- At the REPL, `^C` stops what the evaluation is WAITING on and the
  SESSION returns to the prompt with `↳ exit 130 (SIGINT —
  interrupted/cancelled)` [D:repl-isig] [D:repl-interrupt]: a
  foreground child dies of the group SIGINT (the script path's exact
  message), and a wait weir owns — `Duration.sleep`, a `poll`
  interval, a `retry` delay, a `within lock` acquire, `Proc.wait`, an
  Http request, a `Self.prompt` (which takes no line) — is cut where
  it stands (in a `pmap`/`piter` arm too); a fan-out takes no new arm,
  and an arm whose command died of the `^C` is the interrupt, not a
  failure [D:repl-interrupt-fanout]. An entry of several statements
  is one evaluation: a `^C` or a failure ends all of it [D:scope-tree].
  The exception is a `repeat` or a held scope (`until stopped`) at the
  prompt: the first `^C` is its stop request (the loop finishes its
  iteration, the scope closes normally, and the prompt returns, no
  `↳ exit 130`), a second `^C` cuts as above,
  and the request ends with the entry, so the next `repeat` runs
  [D:repl-stop-request].
  `within`'s scopes close as on any raise; an `always` block
  runs as written unless `^C` is pressed again. At an idle prompt
  `^C` clears the line. Computation stops too [D:repl-interrupt-compute]:
  every function and builtin call is a `^C` boundary, and so is a long
  range, so `Seq.initInfinite id |> Seq.freeze` returns to the prompt.
- A REPL foreground child hung reading stdin ends with `^D^D`: the
  first `^D` delivers the partial line (icanon's delimiter — a
  mid-line `^D` is NOT EOF), the second at the now-empty line is EOF.
  Works on every build.
- Bareword heads run externals: `git status` works at a statement head.
  Builtins shadow PATH (`ls` is typed rows, `seq<FileRow>` — files AND
  subdirectories: name, kind (`FileKind` = `Regular | Directory | Symlink` — a
  fact, not an answer; `where (fun f -> f.kind == Directory)`),
  target (`Some` for a symlink — the one fact no `File.*` query
  answers; `None` otherwise, and the table hides an all-`None`
  column), bytes (`0 B` for a directory), modified (the last-write
  `Instant` — the file's own fact, stable under binding; the TABLE
  renders it relatively ("a week ago"), `show`/interpolation keep
  ISO), hidden, path — so
  `where (fun f -> Instant.now () - f.modified < 1h)` is the
  spelling). Narrow facts are QUERIES, not columns:
  `File.mode p` gives `Some "rw-r--r--"` (`None` on Windows — the
  platform limit stated, never invented), so the 0600 check that
  should precede `File.readSecret` is
  `File.mode p == Some "rw-------"`. The mode READ follows a symlink
  (the `File.*` rule); existence does not — a dangling link raises
  naming the dangle, agreeing with `File.stat`/`ls` about what
  exists. `File.isExecutable p : bool` is the mode's owner execute
  bit as a bool (the bit an installer sets — never substring-match
  the mode text); it follows symlinks and raises on a missing path
  like `File.mode`, and on Windows (no execute bit) it answers by
  extension — `.exe`/`.bat`/`.cmd`/`.com`, a stated posture. Rows come back SORTED by name — ordinal, like
  `Dir.list`/`Path.glob` (case-sensitive, uppercase first; never the
  locale — coreutils inherits LC_COLLATE, weir does not), and
  `Env.vars` sorts the same way. `name` is for MATCHING and display,
  `path` for handing to `File.*` — name derives from path, never the
  reverse (a later `cd` makes name→path ambiguous), which is why both
  ride the row. `^ls` forces the external — use `^` only at a REAL
  conflict (a binding/alias shadows the tool you mean); a head that
  checks bare has no conflict, and a habitual `^` degrades the signal
  (the checker catches future shadowing loudly — expression mode, not
  a silent tool swap). Builtins WITHOUT a
  qualified spelling (`cd`, `pwd`, `print`, `printerr`, `show`,
  `exit`, `fail`, `not`, `fst`, `snd`) are RESERVED
  binder names [D:reserve-builtins] — a binding would shadow them for
  the whole file with no way back, so the checker refuses; bare
  aliases (`max`, `find`, `item`…) stay bindable because the
  qualified member survives. `id` (the identity, F#'s) is NOT reserved
  [D:id-builtin]: `let id = …` binds, its way back being `fun x -> x`.
  `ls` LEFT the reserved set with
  `Dir.stat` [D:dir-stat]: `Dir.stat "."` is the escape a shadow
  leaves open, so `let ls = …` is now a user preference, not an
  error.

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
// range slicing [D:range-slicing]: inclusive, clamping, on seqs and strings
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
  directory's rows (same rows, same order — ls's own enumeration; two
  names because weir is curried with no optional-parameter spelling,
  so one name cannot serve both arities), `Dir.list p` its paths
  (`seq<string>` — what `File.*` and argv want), `Path.glob` pattern
  strings (a trailing `/` matches directories only, each shown with its
  slash: `Path.glob "*/"` is `a/`, as in bash). `File.stat p` is the one-path bridge — `ls`'s OWN
  row, so `Path.glob ... |> Seq.map File.stat` filters a
  glob on any row field. It describes a symlink ITSELF (`kind ==
  Symlink`, `target Some` — a dangling link is a row, not an absence),
  matching `ls` — a stated third position beside `**`'s
  skip-symlinked-dirs law and `File.*`'s follow-as-a-shell-does
  (`..` included: `File.read "L/../x"` steps up from where the link
  `L` really points, as `cat L/../x` does [D:fs-dotdot-physical], and
  `Path.glob "L/../*"` walks the same place;
  `cd`/`within cd` keep the shell's logical `..`).
  Raises when absent, naming the resolved path — and a glob hit can
  vanish before `stat` reaches it, the same TIMING seam `Seq.freeze`
  documents for glob.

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
  path too (`$cli.tag`, `$cli.out.dir`, `$@cli.files`, `^$cli.bin`)
  [D:field-splices]; only an identifier extends the path, and bash's
  `$f.bak` on a string is a check error naming `$"{f}.bak"`. `$@xs` (and
  `$@(expr)`) is N words — the argv splat, each `seq<string>` element
  one word, never re-split, never re-joined (no injection either
  way). `$@xs` is to `$x` what `yield!` is to `yield`. An empty seq
  contributes ZERO words (`git fetch $@qf origin` with `qf = []`
  drops nothing) — the typed replacement for bash's conditional-flag
  idiom. `$@` demands `seq<string>` exactly (a scalar or `seq<int>`
  is a check error naming the fix); it cannot head a command
  (the head is one program — `^$name` is the dynamic spelling
  [D:dynamic-head]) or join a word mid-construction
  (`--flag=$@xs` — map the prefix on, or separate args).
- No glob EXPANSION (`Path.glob` is the typed spelling — a
  function, not argv magic), no redirects, no `&&`. `$NAME` with an
  UPPERCASE first letter is the environment variable [D:env-sigil] —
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
// [D:sized-findings]: a function on the right takes |>, never |
within tmp d
    echo redirected |> File.write $"{d}/out.txt"
    File.read $"{d}/out.txt" |> Seq.iter print
```
```weir
// the byte-exact redirect [D:into-file]: the file is the last program's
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
  command [D:exec] (execve — keeps weir's pid, so as a container
  entrypoint the app gets signals directly with no forwarding layer);
  it NEVER returns, diverging like `fail`/`exit`, so it is a legal bare
  statement and cannot take a piped stdin (there is no parent left to
  feed it). The image starts in the session cwd (a `cd` before it
  counts) under the env overlay. Inside ANY resource scope — `within
  tmp/proc/lock/serve/cd/env`, a bare `within … always` — it is a
  CHECK error [D:exec-scope-refused]: the replaced image would skip
  every teardown (the tmp dir, the proc tree, the `always` block), so
  close the scope first and exec after it. The check follows helper
  calls (a function that execs, called inside a scope, an `always`
  cleanup or a `pfor`/`Seq.pmap`/`piter`/`pfirst` arm, is refused the
  same way) [D:exec-scope-transitive]; a helper the check cannot see
  (passed as an argument, imported) is refused at RUN while any scope or
  parallel arm is open. A failed exec (command not found) leaves the
  session's env and cwd as they were [D:exec-failure-restores]. `cmd | line` reifies a one-value CLI to its single trimmed
  line of stdout as a `string` [D:reify-line] — the
  `$(cmd) |> Seq.exactlyOne` idiom for `az … -o tsv`/`git rev-parse`;
  it raises on a nonzero exit or on 0-or-2+ lines, and composes with
  the env sigil (`$e(cmd | line)`) and a value head. `cmd | text` is
  the multi-line sibling [D:reify-text]: the whole stdout as one
  `string` (joined with newlines, trailing blank lines dropped, raises
  on nonzero) — for `Str.*` on command output, instead of
  `r.stdout |> Str.join "\n"`. `cmd | into path` is the FILE SINK
  [D:into-file], a shell's `>`: the file (created, or replaced) is the
  last program's own stdout, so the bytes land exactly as produced,
  any size, never decoded or line-split — `curl -s $url | into "a.bin"`,
  `tar c src | gzip | into "src.tgz"`. `| into append path` is `>>`.
  The path is ONE atom (a string, a `$"…"`, a name, a parenthesized
  expression). It is unit — a statement, nothing to bind — raises on a
  nonzero exit (the file holds what was written), takes a value head's
  stdin and an env prefix like the others, and is refused inside
  `plan`. A weir VALUE goes to a file with `|> File.write` (lines) or
  `File.writeBytes`; `| into` is for a command's bytes. `cmd | bytes`
  is the RAW CAPTURE [D:reify-bytes]: stdout as `Bytes`, exactly as
  written — no decode, no line split, no dropped newline — for a small
  binary or encoding-sensitive result (`openssl rand 32 | bytes`,
  `curl -s $url | bytes |> Bytes.sha256`). In memory, under the capture
  cap, so a large output belongs in a file (`| into`); raises on a
  nonzero exit; chain, value head and env prefix like the rest.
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
  output captured, monotonic clock [D:measure]); `to json`/`to yaml` write it
  as integer milliseconds. RECEIPTS ARE READ-ONLY [D:receipts-read-only]:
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
- Command chaining [D:cmd-chaining]: `cmd | and <rest>` / `cmd | or
  <rest>` are bash's `&&`/`||`. `| and` runs the right only if the left
  SUCCEEDED (the left raises on failure, so the right is skipped); `| or`
  runs the right only if the left FAILED (its nonzero exit is the branch,
  no raise). Both STREAM and yield unit; the RHS is a full command line,
  so they chain (`a | and b | and c`) and a builtin like `cd` is a legal
  operand (`mkdir d | and cd d`). Right-associative — `a | or b | or c` is
  `a | or (b | or c)`. MIXING `and` and `or` in one chain is an ERROR
  [D:and-or-no-mix] (right-grouping would differ from bash) — write the
  branch as `if a | succeeds then b else c`.
  `| or`'s left is an external command or a pipeline (leftmost failing
  code, as for `| exitCode`); a builtin can't be (it raises rather
  than exit-codes). A reifier can't end the chain (`a | and b |
  complete` would capture only `b` and drop it) — it's an error; `| exec`
  is the exception. Nor can `| and`/`| or` follow a reifier
  (`a | succeeds | and b` is an error — use `if a | succeeds then`).
  A weir VALUE has no exit code, so `<value> | and …`/`| or …` (and
  `<value> | line` or any reifier) is a parse error at check and run
  alike [D:value-chain-word]; branch on a value with `if`.
  This is not for aliases — `#alias` is a
  resolution table, not a macro.

```weir
sh -c "exit 1" | or echo "fell back"
echo built | and echo linked
```
- Capture is IN MEMORY: `| complete` holds the whole output as one
  byte buffer + line offsets (~2x the text in RSS; lines decode
  per pull). Unbounded output is still unbounded — for gigabyte or
  endless children STREAM it (`|> Seq.iter`, `| File.write`) instead
  of capturing; the ceiling is the box, and a single capture past
  ~2 GiB is a located error naming the command, never a truncation
  [D:capture-cap-error]. `| succeeds` reads and discards the output, so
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
  (`{| a: {| b: int |} |}`, `{| rows: seq<{| id: string |}> |}`) —
  so a REPL session can sketch a whole foreign payload anonymously
  before declaring anything. The teaching stands: once a shape is
  YOUR data model, name it. The LITERAL writes the same shape:
  `{| key = k; n = 3 |}` builds a value typed by its canonical name —
  heterogeneous fields, unlike a `Map` — and it unifies with the
  adapter shape of the same fields. Every field needs a CONCRETE type
  at the literal (a name cannot hold a type variable — declare a
  record for the generic case). No punning (`{| key |}`), no empty
  `{||}` — each refusal teaches. EXTENSION is `{| r with f = v; … |}`
  [D:anon-with], F#'s form: a NEW anonymous record holding every
  field of `r` (a declared or an anonymous record) plus the named
  ones; naming a field `r` has replaces it, and may change its type.
  `r` is any expression, evaluated once, and its type must be KNOWN
  there — a lambda's parameter is, where a typed seq flows in
  (`xs |> Seq.map (fun r -> {| r with n = 1 |})`); an untyped
  parameter (`let f r = {| r with n = 1 |}`) is refused. The result is
  anonymous even when `r` was declared. The plain-brace update keeps
  the shape and the type instead: `{ r with n = 4 }` never adds a field.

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
  sniffs the input. The write side mirrors it [D:to-jsonl]:
  `value |> to json` writes ONE minified document (a record is an
  object, a seq an ARRAY — building the one line forces the seq);
  `xs |> to jsonl` writes one document per element, lazily — the
  streaming form. Strings escape only what JSON requires — `<`, `&`,
  `'` and non-ASCII stay raw (astral chars as a `\u` pair). Every adapter pairs with its own name across the
  arrow: `to json |> from json T`, `xs |> to json |> from json
  seq<T>`, `xs |> to jsonl |> from jsonl T`.
  A TAGGED UNION crosses the wire [D:wire-unions]: `[<Tag "kind">]`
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
  ONE object; an empty mapping writes `[]` and reads back empty; a
  repeated key last-wins at its first position, and `to json`/`to
  yaml` refuse a pair-seq or `YMap` holding a key twice, naming it),
  a `Map<string, T>` of one, or an opaque `Yaml` node — any subtree
  read whole (JSON is a YAML subset: object -> `YMap` in document
  order, a repeated key last-wins, `null` -> `YNull`) and written back as the JSON it denotes
  [D:json-yaml-field] — so `{ entityids: Entity }`,
  `{ items: seq<Item> }`, `{ labels: seq<string * string> }`, and an
  ID-keyed `{ documents: Map<string, Doc> }` all read. A `Map`'s keys are DATA, not schema, and AT THE
  WIRE strings ONLY (JSON object keys ARE strings; a `Map<int, …>`
  field, slot or `to json` teaches the conversion, `Map.pairs |>
  Seq.map (fun (k, v) -> (show k, v)) |> Map.ofPairs`). The
  whole document can be the map: `from json Map<string, T>` (the
  adapter slot's third form; `T` is anything a `Map` field's value
  may be — a record, `{| … |}`, `int`, `seq<string>`, `Option<…>`,
  another `Map` [D:map-values]; `Map<int, …>` teaches here too;
  `jsonl` refuses — a map is ONE object; `yaml` does not take a
  `Map` at all yet). INSIDE a program `Map<K, V>` takes any key with
  equality [D:map-keys] — int, string, bool, Duration, Size, Instant,
  Uuid, Bytes, Secret, and unions, tuples and records of those; a
  `float` key (or a record holding one) refuses as `==` does, and so
  do seq, function and `Map` keys. The ORDER is deterministic: scalars
  as `Seq.sort` orders them, tuples element by element, records field
  by field in field-name order, union cases by case NAME (ordinal) then
  payload (Bytes and Secret by content) — NOT F#'s declaration order
  (an `[<Ord n>]`-numbered type SORTS by its key and is a Map key in
  name order — the two agree on scalars only): a union value carries
  only its case name, and name order needs no hidden state (`Error`
  sorts before `Ok`). Duplicate keys last-win.
  `Map` surface: `ofPairs`
  (last-wins) / `pairs` / `keys` / `values` (key-sorted) / `get`
  (raises, naming the key — a non-string key as `show` renders it) /
  `tryGet` / `has` / `add` / `remove` /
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
  `null` for a `None` array ELEMENT (a slot cannot be omitted), so
  the roundtrip holds for nested shapes too. `Args.load`/`Env.load`
  stay FLAT — a CLI flag or env var is a string; nesting has no
  spelling there. YAML is the TREE boundary: `from yaml T` reads
  ONE document (a mapping) -> `T` (an element holding newlines is several
  lines, as json and toml read it); `from yaml seq<T>` reads one
  top-level SEQUENCE document -> `seq<T>` (nested records, seqs,
  `seq<string * string>` for labels, `Option`; bool is EXACTLY
  true/false; plain `null`/`Null`/`NULL`/`~` and an empty value are
  null -> `None`, quoted `"null"` is a string; anchors rejected;
  indentation is SPACES only — a tab there refuses, a tab before `#`
  starts a comment; a plain value trims only space/tab). NUMBERS are
  YAML 1.2 core [D:yaml-number-text]: `0x1F`/`0o17` are ints, `.inf`/
  `.nan` numbers; a LEADING ZERO (`0644`) is decimal 644 to 1.2 but
  OCTAL 420 to YAML 1.1 readers (PyYAML, kubectl) — a `Yaml` node
  (`Yaml.parse`/`yaml patch`) keeps such a number's TEXT and `to yaml`
  writes it back unchanged (a Pod's `defaultMode: 0644` survives a
  patch), while reading `0644` into an `int` field REFUSES (write
  `0o644`, `644`, or quote it — a `float` field refuses it too); a
  FLOAT weir would write differently (`1e5`, `+.5`, `3.10`) keeps its
  text the same way, `1e400` rides a YStr written plain, and `to json`
  writes values (an int past int64 as decimal digits, `0x…` too);
  KEYS are strings, but a key the document wrote plain (`200:`,
  `true:`) writes back plain — a key built in weir is quoted; 1.1-only forms
  (`1_000`, `0b101`, `1:20`) are strings, written quoted. A plain value holding `: ` (`f: a: b`) refuses, as every YAML reader does — quote it. A block sequence reads in BOTH indent
  styles — indented under its key OR at the SAME column as its key
  (kubectl's `items:` / `- apiVersion: v1` flush-left form), and a
  sequence may nest on the dash line (`- - x`, any depth, read as PyYAML
  reads it) [D:yaml-inline-nested-seq]; a `yaml` block reads the same
  forms. Text after a closing quote (`'a'b`) refuses. Only the
  EMPTY flow collections `{}` and `[]` are read (into an empty
  mapping/seq, or an opaque `Yaml` field) — POPULATED flow (`{a: 1}`,
  `[1, 2]`) still rejects. `from yaml stream T` reads a
  `---` STREAM — N documents, EACH as T -> `seq<T>` [D:wire-unions];
  the heterogeneous bundle (a k8s apply file) is `from yaml stream
  KDoc` over a tagged union — stream is the cardinality, the union
  is the per-document dispatch, composed. An empty stream is zero
  documents; the one-document forms refuse a stream naming the
  stream spelling. The write side pairs the same way
  [D:yaml-seq-doc]: `value |> to yaml` writes ONE document — a
  record is a mapping, a seq a SEQUENCE document (`[1; 2] |> to
  yaml` is `- 1` / `- 2`, json's array one format over), a pair-seq
  ONE mapping; `xs |> to yaml stream` writes one document per
  element (the bundle write — `to yaml stream |> from yaml stream
  T` roundtrips, `to yaml |> from yaml seq<T>` too). `None` fields
  omit — a record with every field `None` writes `{}`; an empty seq
  writes `[]` and an empty `seq<string * _>` `{}` at any depth, so
  `Some []` reads back `Some []` (a Deployment's `args: []`/`labels:
  {}` round-trip) and no document is ever empty text; a seq inside a
  seq nests block-wise under a bare `-`; a `None` PAIR value writes
  `null` (the key kept); a string any YAML 1.1/1.2 reader would type
  auto-quotes, keys too (`"no"`/`"007"`/`"+.5"`/`"y"`/`"<<"`/`"="`); an
  int64-overflowing integer read into a `Yaml` node is a `YFloat` that
  writes back its digits (into an `int` field it refuses, suggesting
  `Yaml`); an exponent float writes with a dot and signed exponent
  (`1.0e-05`, a 1.1 reader's float). `Yaml`
  nodes (`YStr`/`YInt`/`YFloat`/`YBool`/`YNull`/`YSeq`/`YMap`;
  `YMap [("k", YStr "v")]`) render directly —
  `YMap` keeps YOUR key order; record fields render in DECLARATION
  order [D:record-order] (wire order for an anonymous shape).
  Literal block scalars `|`/`|-` are in the subset (folded `>` and
  `|+` reject; an indentation indicator `|2`/`|2-`/`|-2` READS from
  files, relative to the key or dash column [D:yaml-indent-indicator],
  but a `yaml` block literal takes none): `|` MEANS ends-with-one-newline, `|-` ends-with-none —
  the form follows the value both directions, and a multiline string
  renders as a block scalar automatically. A QUOTED scalar may
  continue on deeper-indented lines (kubectl's long `message:`
  values), both quote styles: the closing quote ends it, each line
  break folds to a single space, an empty continuation line becomes
  a newline, and the folded value is still a STRING wherever it
  lands (quotedness keeps the Norway law). Read side only — weir
  never writes the multi-line quoted form. A `yaml` BLOCK is a
  checked template: `let d = yaml` + an indented
  YAML block (canonical: the marker on the binding line; fmt
  rewrites the next-line spelling; blanks around the `=` are free —
  `let y =  yaml`, `let y= yaml` — but the marker line may not end in a blank
  (as `<<<`) [D:yaml-marker-blanks]). Arming is token-precise: a bare
  `yaml` or a `= yaml` RHS arms; `yaml` as a command ARGUMENT stays
  argv (`kubectl get po -o yaml`, `--format yaml` are commands, not
  districts). `$name`/`$(expr)` splice VALUES (never text — no
  injection is possible); a QUOTED key or value is literal text
  (`"$x": …`, `v: '$x'` keep the `$`); a `None` splice omits its entry, and
  `for (k, v) in pairs` under a mapping yields dynamic keys (under a
  sequence, items). `yaml schema=<name>` on the marker line validates
  the district against `.weir/schemas/<name>.json` at CHECK time
  (add one with `weir add schema <url> --as <name>`; structural errors
  like a misspelled field are check errors with did-you-mean; splices
  check by TYPE; a district with no declaration is unvalidated).
  A `key: |` block scalar's content is LITERAL —
  `$VAR` and `for` lines inside it are bytes (embedded scripts stay
  verbatim); templated content interpolates upstream and splices as a
  whole value. Paste a manifest, replace values with `$`.
- `yaml patch` — edit YAML you did not fully declare [D:yaml-nodes]:
  `Yaml.parse` reads ONE document into `Yaml` nodes (typeless —
  structure held whole, undeclared keys included, where `from yaml T`
  would drop them on a rewrite), and `Yaml.merge` applies a `yaml
  patch` district: the patch's STRUCTURE is the address (kustomize's
  strategic-merge model — no path language). Maps upsert recursively;
  a seq appends-if-absent, or upserts by the marker line's `by=<key>`;
  scalars replace; the `$-` TOMBSTONE removes (value position = the
  key; `- $- <content>` = the matching item). Update-or-insert is the
  SEMANTICS of `by=`, not control flow; merge is idempotent (a patch
  applied twice is applied once) and map and `by=` merges are
  orderless — only append-if-absent is not: two patches each
  appending to one seq land in patch order. LAWS: a patch types as `YamlPatch` and does NOT render
  (`to yaml` refuses at check — no tombstone can leak into a file);
  `$-` is refused outside a patch district; `patch` × `schema=`
  refuse (a patch is partial); `Yaml.parse` can never produce a
  tombstone (parsed text is data). The file round-trip is composition:
  `File.read f |> Yaml.parse |> Yaml.merge p |> to yaml |> File.write f`.
- The typed-boundary TIERING [D:schema-types]: `#infer`/`inferShape`
  SCAFFOLD from a sample (they see only what the sample had); a
  published JSON Schema is a CONTRACT — `weir gen types --schema
  <name>` (CLI, after `weir add schema … --as <name>`) generates a
  user-owned decl-only module at `.weir/types/<name>.weir` from the
  locked schema, where `required` decides plain-vs-`Option`,
  `additionalProperties` becomes the `seq<string * V>` mapping, and
  `$ref` definition names become type names; an int-or-string field
  (a k8s port; `format: int-or-string` too), a number-or-string
  field (a quantity), a boolean-or-string/number field (`oneOf` too, a `$ref`
  side counting by its target's type), a `oneOf` with one alternative
  per JSON kind and a type array mixing a scalar with `array`/`object` (a compose
  `command`) draft `Yaml` with a note (8080 stays `YInt`, `"25%"`
  `YStr`, `true` `YBool`) — never a silent pick of one kind;
  an `enum` drafts its declared type, else its values' one kind
  (`int`, `float`, `bool`, `string`), and a mixed enum drafts `Yaml`
  (a `null` value makes it `Option<…>`); `anyOf`/`oneOf` of X and
  `{type: null}` (either order) drafts `Option<X>`; a `$ref`'s
  sibling `properties`/`required` merge into one record; deep
  in-document pointers and `#` resolve;
  validation keywords (`minLength`, `pattern`, `minimum`, `maxItems`,
  `uniqueItems`, `readOnly`, `const`, `format`, `contentEncoding`, …)
  are accepted but NOT enforced — each gets a `// note: not enforced:`
  line (`const` drafts its type); a root `$id` is ignored; import it with
  `import "weir:<name>" as X` (the slot takes `X.Name`, or the bare
  name while no other import declares it). `from table` stays the tier for tools with no
  schema at all. The generated file is yours — regeneration is an
  explicit re-run, and every place the schema could not decide is a
  `// note:` line, never a silent guess.
- `Json.inferShape`/`Yaml.inferShape`/`Table.inferShape : seq<string>
  -> string` draft named `type` declarations from a SAMPLE
  [D:repl-infer] — the `weir add schema` category (external structure
  → a declaration you own and edit), NOT check-time inference (check
  never evaluates, `from json`/`from yaml`/`from table` never sniff).
  It returns the declaration TEXT (top record `Root`; nested records
  auto-named, seq elements singularised; array elements MERGE — a key
  absent in some elements drafts `Option`; an object whose keys are
  data — one value shape with mostly non-identifier keys, differing
  key sets across sibling elements, or an empty `{}` — drafts the
  `seq<string * _>` mapping; a table drafts the flat ROW record per
  column [D:from-table]; empty-array/null/type-conflict cases ride as
  `//` notes). The REPL's `#infer <source> |> from <json|jsonl|yaml|table|csv> as <Name>`
  directive also INJECTS the drafted types into the session (so
  `from json <Name>` and field completion light up); the one-shot
  `#infer let <x> = <src> |> from <fmt> as <Name|_>` [D:infer-one-shot]
  additionally BINDS `<x>` to the value parsed from the same sample —
  the source runs exactly once (no freeze, no re-parse) and `as _`
  auto-names the root type (`Type1`); `from … as <Name>` is a
  DIRECTIVE spelling only — in a script, declare the type and write
  `from <fmt> <Name>` (the parser teaches this); `#save <path>`
  DISTILLS a session to a runnable script — it keeps the `type` decls
  and named `let` bindings (real multi-line source preserved, bare
  aliases qualified), dedups a redeclared name to its last form, drops
  the scratch echoes, and GUARANTEES the file `weir check`s clean
  (an `it`-referencing binding is dropped with a note). The init file
  (`weir/init.weir`) also takes `#alias name = cmd [args...]` lines
  [D:command-head-alias] — a REPL-only command-head alias (`#alias k =
  kubectl` makes `k get po` run `kubectl get po`, argv bare and
  injection-safe; `^k` forces PATH; single-hop). A session BINDING
  shadows the table [D:alias-binding-shadow] — resolution is session
  lets, then aliases, then builtins/PATH — and defining an alias over
  a bound name refuses (live, and located all-or-nothing at init
  load); an alias over a BUILTIN name (`#alias ls = ls --color`) is
  the canonical case and keeps resolving. `#save` desugars
  alias heads back to the real invocation so the saved file is
  alias-free. Aliases never reach scripts or `-e`. At the prompt,
  `#help <Module>` glances one member per line (name + its doc's
  first line) and `#find [query]` fuzzy-searches modules, members and types
  [D:help-find] (fzf with a live doc preview at a tty; a substring
  fallback piped/without fzf). `#history [N]` shows history (bare =
  all, `N` = last N) with the file path in its header — the quick way
  to find where history lives. `#keys` lists the editor's key
  bindings. `#quit` (or `^D`) exits. The init
  file's FIRST line must be `#init`; it holds declarations, imports,
  `#alias` lines and one `#session { cwd; env; logLevel; echoCap;
  prompt; continuationPrompt }` block (`prompt` = a string or a
  `unit -> string` / `PromptStatus -> string` function from the file;
  `continuationPrompt` = a string for the later lines of a multi-line
  entry, default a dim `∙` — weir pads or cuts it to the prompt's
  width [D:continuation-prompt]). It is STRICT:
  script rules (no bare `map`), alias targets refuse `|`/`|>`/`&&`/
  `||`/`;`, `#session` values cannot run commands nor (except
  `prompt`) name the file's declarations; `weir check init.weir`
  checks it. All REPL scaffolding — see docs/repl.md.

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
- TOML is a READ-ONLY typed boundary [D:from-toml]: `from toml T` reads
  ONE document (TOML 1.1, so 1.0 too) into a record or tagged union —
  the YAML field law (records, seqs, `Option`, `[<Wire "key">]`,
  codecs); `seq`/`stream`/`Map` tops refuse (the document is a table).
  Arrays of tables (`[[bin]]`) are `seq<record>`. A date/time reads as
  its TEXT (`[<Iso8601>]` takes an offset date-time into `Instant`; a
  local date-time, date or time has no offset and refuses there);
  `inf`/`nan` parse but refuse into a `float` field. Duplicate keys and
  re-defined tables are located errors. No `to toml`.
- XML is a READ-ONLY typed boundary [D:from-xml]: `from xml T` reads
  one document into `T` (point it at a `.csproj`/`.slnx`). The root
  element is the top record; a field name matches a CHILD ELEMENT by
  LOCAL name (a default `xmlns` — MSBuild's — is stripped, so field
  names stay plain); `[<Attr>]`/`[<Attr "Include">]` reads an
  ATTRIBUTE; `[<Elem "ProjectReference">]` names the REPEATED child a
  `seq< >` field reads (default: the element type's name for
  `seq<record>`, the field name for `seq<string>`); a nested record
  reads a child element. Every leaf is TEXT — a field is `string`,
  `Option<string>` (present-or-absent), a record, or a `seq` of a
  string-or-record; a numeric/bool field is declared `string` and
  converted (`Str.toInt`), the checker teaches it. `[<Attr>]` fits only
  `string`/`Option<string>`, `[<Elem>]` only a `seq`, the top level is
  one root (`from xml seq<T>` refuses — a repeat is a `seq< >` field),
  and there is NO `to xml`. `Bytes` read too (`File.readBytes p |>
  from xml T`): decoded by BOM, else the declaration's encoding (UTF-8/
  16/32, ASCII, ISO-8859-1 only — convert others with iconv), else
  UTF-8, strictly [D:xml-encoding] [D:xml-encoding-builtin]; `utf8`/`Latin-1`
  spellings accepted; a pure-ASCII document reads under ANY declared
  label (a `Windows-1252` `.vcproj`), non-ASCII under an undecodable
  one refuses (iconv to UTF-8 AND change the declaration), a malformed
  label refuses [D:xml-labels]; text under a non-UTF-8 declaration
  reads only if ASCII; a UTF-16/32 label over 8-bit bytes (no BOM)
  refuses as a contradiction [D:xml-label-contradiction]; nesting past
  500 elements refuses [D:xml-depth]. Element text is read AS WRITTEN — whitespace-only
  text (`&#32;`, `  `) is kept, as `xml.etree` reads it
  [D:xml-whitespace]. A DTD (`<!DOCTYPE …>`) refuses
  [D:xml-no-dtd] — no declared entity expands or resolves.
  An element that repeats under a `string`/`Option<string>`/record
  field refuses (never silently the first) — declare a `seq< >`. A
  text field over MIXED content (`<n>a<b/>c</n>`) refuses too, naming
  the element and field — never the concatenated text
  [D:from-xml-mixed].

```weir
type Ref  = { [<Attr>] Include: string }
type Proj = { [<Elem "ProjectReference">] refs: seq<Ref> }
let refs =
    ["<Project><ProjectReference Include=\"../Core/Core.csproj\" /></Project>"]
    |> from xml Proj
    |> _.refs
refs |> Seq.iter (fun r -> print r.Include)
```
- CSV is a typed boundary both ways [D:csv-adapter]: `from csv T`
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
  lines). Cells are `string`/`int`/`float`/`bool`/`Uuid`, or `Option`
  of one; an `Instant`/`Duration`/`Size` field needs the wire attribute
  it needs for json (`[<Iso8601>]`, `[<Millis>]`, `[<ByteCount>]`…);
  records, seqs and unions are refused at CHECK. An EMPTY cell is None
  for an Option, `""` for a string, an error elsewhere. A column no
  field names is ignored; a field with no column must be an Option.
  Nothing is guessed: a wrong cell count, an unparseable cell, a stray
  or unclosed quote raises naming line and column. `to csv` writes the
  header then a record per element, columns in the type's DECLARED
  field order (an anonymous record's: alphabetical), quoting a cell
  that needs it; None is an empty cell. No `seq`/`stream`/`Map` around
  the type. `#infer <src> |> from csv as Row` drafts the record.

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
- ALIGNED TABLES are a read-only typed boundary [D:from-table]:
  `from table T` reads kubectl/docker-style output — one header row,
  aligned data rows — into row records, yielding `seq<T>`
  (`kubectl get po |> from table Pod`). The first non-blank line is
  the HEADER; columns slice at HEADER OFFSETS, never whitespace runs,
  so a spaced value (`Up 2 hours`) survives; offsets count code points
  as the tools pad [D:str-code-points], so an emoji cell stays put; a header boundary is a
  run of 2+ SPACES — a single interior space stays inside one header
  (`CONTAINER ID` is ONE column; both tools pad with 3 spaces). A
  field matches its header by normalized name, case-insensitively on
  the alphanumerics (`podTemplateHash` reads `POD-TEMPLATE-HASH`);
  `[<Wire "HEADER">]` matches a raw header verbatim. Cells trim and
  type by the field — `string`/`int`/`float`/`bool`, and an `Option`
  field reads an EMPTY cell or exactly `<none>` (the kubectl idiom)
  as None; a required field refuses an absent cell naming the Option
  repair. Extra columns are ignored, blank lines skip, a header-only
  table is the empty seq, and every error is located (a missing
  column lists the headers seen; a bad cell carries line and column).
  An `az … -o table` dashes separator (`------  ----------`) under the
  header is skipped when it is the first data row, so az output reads
  too; kubectl/docker (no separator) are unchanged.
  Rows are already plural — no `seq`/`stream`/`Map` wrap — and there
  is NO `to table` (the REPL's record echo already renders tables
  for display). `table` stays an ordinary identifier elsewhere.
  `#infer <src> |> from table as Pod` / `sample |> Table.inferShape`
  draft the row record from a live sample (per-column type scan;
  `Option` + a note where a column has empty/`<none>` cells; the
  value reads as `seq<Pod>`).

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
- `<<<` / `$<<<` heredoc blocks [D:text-block]: line-end `<<<` opens
  the PLAIN multiline literal — every byte below the marker is
  content (`$` and `{` included), interior blank lines and deeper
  indentation survive (relative to the first line; TRAILING blanks
  clip — the block-scalar rule; indentation is SPACES ONLY in every
  block [D:spaces-only-indent] — a tab in a content line's leading
  whitespace is an error, a tab is content only after the line's
  first non-whitespace character; a `//` line is content too, so one
  outdented below the first line is an outdent error unless the block
  ends there), and the value is
  `seq<string>`, one element per line (compose with `File.write`,
  pipes, `Seq`). `$<<<` is the interpolated twin with EXACTLY the
  string forms' hole rules: `{expr}` substitutes, `{{`/`}}` are
  literal braces, `$` STILL stays a byte (shell `$VAR` text passes
  through untouched). `$$<<<` is the SPLICE twin for templating
  brace-heavy text (JSON/config) [D:heredoc-splice]: `$name` /
  `${expr}` substitute, `$$` is a literal `$` (a `$` not starting a
  name/`${` stays literal; a malformed `${…}` is a parse error), and
  `{`/`}`/`"` are ALL literal — a pasted
  JSON blob templates with no `{{`/`}}` doubling. It substitutes raw
  like any template (a `"`/newline in a value can break the output —
  reach for `to json` from a record/`{| … |}`/Map when a value is
  untrusted or the shape is structured). The markers are GLYPHS, not
  words — no identifier is reserved; any
  line ENDING in the glyph arms a block (no indented block below is
  an error), and nothing else may legally end in `<<<`. Canonical:
  the marker on the head line — `let x = <<<`, `then <<<`, `else <<<`,
  `| pat -> <<<` [D:arm-blocks] — never alone on a continuation line;
  both spellings parse, `weir fmt` rewrites the next-line one. A block
  is never a trailing ARGUMENT (`File.write p <<<` is an error naming
  the repair): start with the block and pipe it on its closing line,
  `|> File.write p`. YAML
  `key: |` scalars stay fully literal — a `$<<<` block is the
  interpolated spelling. The block is a `seq<string>` VALUE — pipe it
  or bind it like any other; a `|>` on the line that closes the block
  (at or left of the marker) composes with the whole block. The
  `yaml` district behaves the same (its value is a `Yaml` node).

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

- Commands are ordinary statements inside any block
  [D:district-retirement]: `if clean then` + indented `git checkout
  main` / `git pull` lines just works [D:interior-arming], and a match arm
  body takes them too [D:match-arm-commands]. An `else`/`elif` ends a
  then-body's command [D:if-body-stop] — `if ok then git pull else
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
  expressions; a `let` that runs a command at import is refused,
  through a reifier or a saturated call of the module's own
  command-running helper too — wrap it: `let v () = …`; a command
  reached at import any other way — a helper passed as a value,
  composed, or in a `Seq.pmap` arm — raises at run time, located
  [D:module-import-no-commands]), not runnable. Import it with `import "./lib/x.weir"`
  (a literal path; imports go first by convention, but a later
  `import` works — its alias is in scope from its line on,
  [D:late-imports]) or
  `import "./lib/x.weir" as X`. Access is ALWAYS qualified:
  `X.helper`, `X.Ctx` types cross the boundary; a member named like
  a builtin (`Doc.Text`, `M.id`) exports too, reached qualified — the
  bare name stays the builtin [D:module-builtin-names]. THE EXPORT RULE
  [D:module-signatures]: a SIGNATURE line — `let helper : int -> int`
  with NO `=` — declares a member's type AND exports it; the
  signature IS the export. An unsigned member is module-PRIVATE
  (full inference inside the module, invisible to importers —
  importing one errors with the exact signature to add, inferred
  type included). The implementation follows as its own plain
  `let helper n = …`, annotation-free: the signature's types flow
  INTO its checking, so a param can pattern-match its declared union
  and a generic sig (`'a -> 'a`) is honoured — an impl that pins `'a`
  refuses as less-general. An imported type is `X.Ty` in ANY type
  position [D:qualified-type-names] — signature, field, case payload,
  the adapter slot (`from json X.Cfg`, `seq<X.Cfg>`), `Env.load`/`Args.load`,
  the literal `X.Cfg { … }` — and its bare name works while ONE import
  declares it. Two imports declaring one name (`A.Cfg`, `B.Cfg`) are two
  types, field-identical or not; the bare `Cfg` then refuses, naming both
  spellings — never a silent pick. A local `type` keeps the bare name over
  an import below it (the import's is reached qualified). A type a module
  imports crosses to ITS importers with the signatures that mention
  it (fields, show, `==`, match all work), but stays the defining
  module's — no `B.Pt { … }` literal through the re-exporter.
  The sig precedes its impl; a sig without
  an impl is a check error at the sig. `///` docs live ON the
  signature line (hover reads sig + doc there; a doc on the impl of
  a signed member teaches the one home). `type` declarations stay
  auto-exported — already fully explicit. SCRIPTS REFUSE the
  signature form (scripts infer; the API law is a module law).
  Construct an imported record with the qualified literal
  `X.Ctx { field = v; ... }` (or `Ctx { ... }` when the name is
  unambiguous); a bare `{ ... }` still works when exactly one record
  in scope has those fields. The alias defaults to the module's
  declared name (or the capitalized filename). Errors are named:
  running a module, importing a non-module, a self-import, a module
  `let` that runs a command at import (a reifier, `$(… | line)`,
  `|> Seq.freeze` or any function the command is passed to — wrap it
  in a function), or a missing
  file (the message shows the resolved absolute path). Resolution is
  check-time — nothing loads at runtime. The REPL prompt and `-e`
  import too [D:repl-import]: a relative path resolves from the
  session's cwd when the import runs (after a `cd`, from the new
  directory; `-e` from the start cwd), the module rules unchanged,
  and re-running a prompt import reloads the edited file; the init
  file imports like a script [D:init-import]. In a file, a relative
  path resolves from the importing file's
  REAL location (a symlinked script or init imports beside the
  original; `Self.scriptPath` keeps the link). Imports are transitive (a module may import); a
  shared module is checked once and its body RUNS once per program
  [D:module-once] — diamonds, re-aliases and symlinks (identity is
  the real path) share one instance — and an import cycle is a named
  check error. A LAZY command `let` (`let gl = git
  log -n 10`, a pipeline of commands, a value piped into a command)
  is a value: binding it spawns nothing, each use runs it — allowed
  in a module and in the init file [D:lazy-command-lets].

```weir
// a module: the signed member exports, the unsigned one is private
[
    "module Msig"
    "type Verdict = Good of int | Bad"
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
// two imports, one type name: each reached qualified [D:qualified-type-names]
["module"; "type Cfg = { name: string }"] |> File.write "qtn-a.weir"
["module"; "type Cfg = { name: string; port: int }"] |> File.write "qtn-b.weir"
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
// an imported case in patterns, bare or qualified [D:qualified-case-patterns]
["module"; "type Ref = Ref of string"] |> File.write "qcp-a.weir"
["module"; "type Ref = Ref of int"] |> File.write "qcp-b.weir"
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
  [D:statement-lets] — top level, param-ful included
  (`let f r = git rev-parse $r |> Seq.exactlyOne`), and any body where
  statements sequence: if/elif/else, `for`, match arms, every `within`
  kind and its `always` block, `pure` blocks (the parser admits the
  grammar there; the purity checker refuses at CHECK, located at the
  command), and lambda bodies wherever the lambda sits
  [D:lambda-lets]. `let files = git ls-files` binds `seq<string>`;
  `let r = git status | complete` binds the record. Externals only —
  builtins stay functions there (`let w = cd target` applies the
  BINDING target). The carve-outs are EXPRESSION positions: paren
  interiors. The bare single-line `let ... in` is NOT one —
  `let n = echo a b in n` runs the command, the bareword `in`
  ending its argv [D:let-in-commands]. In a refused position a
  command-shaped RHS teaches `$()`, naming the actual context. A
  bareword `in` on a let RHS ends the command grammar; quote `"in"` to
  pass it.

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
- Irrefutable RECORD patterns [D:record-patterns] destructure at every
  binding position — `let { names = n } = c`, params (bare, no parens
  needed), lambdas, match arms (the `when` guard does the testing),
  `for` binders. The literal's spelling exactly; PARTIAL field mention
  is the point. A param destructuring types by ROW: it accepts ANY
  record carrying the fields (copy-and-update's generality). Match
  scrutinees do NOT need a known record type — a match arm emits the
  same row a binder does, so `let h p = match p with | { name = n } -> n`
  types and generalises like `let g { name = n } = n`, and arms
  ACCUMULATE their fields (two arms naming different fields require
  both). CONSTRUCTOR patterns still need the nominal type: `Some` names
  a case from a closed set, which is the requirement a field name does
  not carry [D:record-pattern-rows]. Anonymous shapes destructure
  with the same spelling — there is deliberately NO `{| |}` pattern
  form, and `{ id = id }` over `{| id: string |}` is legal if
  odd-reading (fields and binders are different namespaces; punning
  does not exist). Field patterns may be REFUTABLE
  in a match (`{ state = "up" }`, `{ t = Some "x" }`, `{ items = h :: t }`)
  — the pattern is then refutable too and never completes the match, so
  a catch-all is owed exactly as for a bare literal arm; binder
  positions (`let`, params, `for`) still demand irrefutable children.
  Duplicate and unknown fields teach,
  `{ }` refuses (it binds nothing). `until`/`within` binders stay
  plain names.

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
  is NOT normalized. `Path.combine` does not confine — building a path
  from hostile data can escape a directory you imagined as a bound.
  **`Path.under base name` is the confining join**: same shape, so it
  substitutes at the call site, but it normalizes and then requires the
  result to be inside `base`, RAISING otherwise (an absolute or
  drive/UNC-shaped `name` never joins; interior `..` like `a/../b` is
  fine; the boundary is segment-wise, so `/safe/uploads-evil` is not
  under `/safe/uploads`). One line to choose between them: **combine for
  paths you control, under for paths you do not.** `Path.normalize` is
  the third spelling — a lexical `..`/`.` collapse (no filesystem
  touch, no cwd, symlinks never followed) for the legitimate escape
  both siblings decline: combine keeps `..`, under raises. A relative
  path keeps its leading `..`s; at an absolute root `..` swallows
  (on Windows a drive root `C:/` is a root too: `C:/../y` is `C:/y`).
  `under` is purely
  TEXTUAL — it confines the PATH, never the resolved target, so a
  symlink inside `base` pointing out is textually under and is NOT
  confined; following links would mean touching the disk, which makes
  the check impure, racy, and dependent on the path existing. And `File.*`/explicit paths FOLLOW
  symlinked dirs that `Path.glob`'s `**` deliberately skips — each is
  correct in isolation (glob skips for loop-immunity, explicit access
  follows as a shell does), but they are not the same rule.
- One file NAME [D:path-name]: **isName to check one name; toName to
  make one; under to confine a join.** `Path.isName s` is true iff `s`
  is a single name valid on Linux, macOS AND Windows — not `""`/`.`/`..`,
  no `/` `\` control char or `< > : " | ? *`, no trailing space or dot,
  not a Windows device name (`CON`, `PRN`, `AUX`, `NUL`, `CONIN$`, `CONOUT$`, `COM0`–`COM9`,
  `LPT0`–`LPT9`, `COM¹`–`COM³`, `LPT¹`–`LPT³`, any case, any extension),
  at most 255 UTF-8 bytes. `Path.toName s` makes one from any text:
  forbidden chars become `_`, trailing spaces/dots go, a device name
  gets a `_` prefix, the cut to 255 bytes never splits a character, an
  empty result is `_`; a valid name comes back unchanged, so it is
  idempotent. Both are pure.

```weir
print (Path.toName "Q3: draft/final?.txt")
let fixed = Path.toName "CON.txt"
print $"{fixed} {Path.isName fixed}"
```
- `Path.glob "src/**/*.fs" : seq<string>` — typed discovery
  (nothing expands in argv, ever): `*` within-segment, `**`
  cross-segment (never through symlinked dirs — bash globstar),
  `?`, `[abc]`/`[!abc]`/`[a-z]` (one code point; a `]` first is a
  member, a reversed range matches nothing, `\` is a plain member —
  never regex; a segment matches in linear time, so no pattern can
  hang on a long name). Each path comes once, however many `**` the
  pattern repeats. Bash's dotfile law: `*` skips dotfiles, a
  `.`-leading segment matches them. Sorted per level (a directory's
  matches, then its subdirectories' — not one global sort); relative patterns
  echo relative and resolve against the cwd AT ENUMERATION —
  `|> Seq.freeze` pins the answer before a `cd`. No matches = the
  empty seq (`match ... with | [] -> fail "no matches"`).
  Unreadable dirs skip (discovery, not assertion). On Windows `\`
  separates too (never a class member there) and a `C:/`,
  `\\host\share` or leading-separator prefix roots the pattern, so
  `Path.glob (Path.combine d "*.txt")` works; matches are shown with `/`.
- Editor mode-coloring (LSP semantic tokens) is for humans — agents
  read `weir check`; colors carry no information the checker does
  not already report.
- Iterate with `weir check file.weir` (all errors, located, coded) or
  `weir check --json file.weir` (structured: file/line/col/code/
  severity) BEFORE running — no evaluation happens, by construction.
  check WARNS on commands missing from PATH (cmd-not-found, exit 0)
  where run ERRORS — scripts for uninstalled tools stay editable. A path
  head (`./gen.sh`) that does not exist yet warns the same way
  [D:path-head-warn]; to run a script the same run creates, bind the
  path (`let tool = "./gen.sh"` then `^$tool`).
  Stranded-script reports should cite the error codes.
- Casing law: binding names start LOWERCASE (`let foo`, `fun x ->`);
  uppercase is types/modules/constructors. Record fields keep their
  names: `let level = cfg.LOG_LEVEL`.
  No tuple ordering (a tuple sort key refuses) — name the parts in a
  record and number them with `[<Ord n>]`. Records remain the spelling
  for anything with NAMES. Prefix minus
  follows F#'s adjacency rule: `-n`, `2 * -3`, and `f -1` (passes -1
  as the ARGUMENT) are prefix; `x-1` and `x - 1` are subtraction —
  with `x` bound, `x-1` is never the program named `x-1`, to check and
  run alike (`^x-1` forces it) [D:dash-binding]. `-x`
  negates in x's own type (float, Duration, Size too)
  [D:prefix-minus-typed]; a lambda parameter of not-yet-known type
  (`fun x -> -x`) still types as int.
```weir-error
// tuples have no order — name the parts in a record and number them with [<Ord n>]
[(1, "b"); (2, "a")] |> Seq.sort |> Seq.iter (fun p -> print (show p))
```
- Element access: `xs[0]` (raises; = `Seq.item 0 xs`; F# 6 whitespace
  rule — `f [0]` WITH a space is applying a list) / `Seq.tryItem`
  (Option) / `Seq.skip`; `_[0]` is shorthand for `fun x -> x[0]`.
  Slicing is `xs[a..b]` [D:range-slicing]: INCLUSIVE both ends, CLAMPING
  (out-of-range and reversed give the empty result, never a raise), on
  strings, seqs, AND Bytes (`"abc"[0..1]` is `"ab"`, `xs[3..100]`
  truncates, `b[1..3]` slices Bytes to Bytes), with open ends
  `xs[..b]`/`xs[a..]`. `xs[i]` stays the single-element accessor (raises
  out of range; = `Seq.item i xs`) and `Str.sub start len` the
  offset-and-length string form; Bytes has no single `b[i]` (`Bytes.sub
  start len` takes one byte's window). String positions and widths —
  slices, `Str.length`/`sub`/`tryIndexOf`/`padLeft`/`padRight` — count
  Unicode code points [D:str-code-points]: `Str.length "a😀b"` is 3 and
  no cut splits an emoji; regex members count the same way (`.` and
  negated classes match a whole code point, `Str.rreplace "." "*" "😀"`
  is `*`) [D:regex-code-points]. `Str.width s : int` is the TERMINAL COLUMNS
  instead [D:str-width] — wide CJK/fullwidth/emoji 2, combining marks,
  controls and escape sequences (SGR colour) 0, an emoji sequence (ZWJ,
  VS16, flag) one glyph: `Str.width "a😀b"` is 4. Align printed text
  with it (`Str.replicate (w - Str.width s) " "`), not `padLeft`. FROM-THE-END is `^n` (F#'s
  spelling, `^n` = length − n) — `xs[^1]` is the last element, and it
  works as a slice bound too: `xs[..^2]` is all-but-last, `xs[^2..]` the
  last two, `xs[^3..^1]` both ends from the end. A `^`-bound resolves
  against the length, so a from-end SEQ slice FORCES the sequence (like
  `Seq.last`); forward open-ended slices stay lazy. `xs.[i]` (F#'s dotted
  indexer) is refused naming the dotless spelling [D:accessor-teaching].
  Membership: `Seq.contains x xs` (equatable elements),
  `Seq.exists`/`Seq.forall` with predicates. Whole-seq comparison is
  `Seq.equal xs ys` [D:port-members] — element-wise, length-sensitive,
  equatable elements; lockstep and short-circuiting (never pulls
  beyond need, so a finite seq compares against an infinite one).
  `==` stays undefined for seqs; `Seq.equal` is the spelling, and a
  join-then-compare is the lossy approximation it retires. Dedupe is
  `Seq.distinct` (lazy, first occurrence wins, equatable elements —
  functions/seqs rejected at the use site).
- Argv: `Args.load T` (script-only) — the typed front door. Three
  shapes: a RECORD of flags (`bool` = presence; `string`/`int` =
  required valued; `Option<string|int>` = optional valued;
  `Option<bool>` rejected — presence is already optional); a
  UNION of record-payload cases = subcommands (first token matches
  the lowercased case name; bare cases take no flags); or a record
  CONTAINING exactly one union-typed field — shared flags by
  containment: the scalar siblings are global flags recognized
  ANYWHERE on the line, the union field is the subcommand slot (its
  name derives no flag), payload flags bind only after the case
  token. A flag name declared in both tiers is a check error
  (shared flags are declared once); a short contested across tiers
  derives for neither in that case's scope. `--help` prints the
  two-tier usage (an empty section is left out); `tool <case> --help`
  scopes it. A case's `///` first line shows beside its subcommand
  and is that case's description (else its payload record's doc); the
  `Args.load` type's own `///` first paragraph is the program's
  description [D:help-case-docs]. Field names
  derive kebab flags (`dryRun` → `--dry-run`) and unambiguous
  first-letter shorts (contested letters derive for nobody, nor does a
  leading `_`;
  `[<Short "C">]` overrides — one letter or digit, punctuation is a
  check error [D:short-alnum] — `[<NoShort>]` suppresses, `-h` is
  help). `[<Default v>]` moves the resting point: the field stays
  non-Option, an absent flag fills the literal, help shows it;
  `[<Default true>]` on bool mints the `--no-x` twin (`--no-*`
  never derives a short). COMPUTED defaults keep Option + code —
  literals only in the attribute. Default on Option/false-on-bool/
  the subcommand slot are check errors. STRICT: unknown flags (did-you-mean), unexpected
  arguments, repeats, missing requireds — all collected into ONE
  boundary error. A value is the NEXT argument (`--out x`; `--out=x`
  is refused, teaching the spaced form; the message never repeats the
  value of a `Secret` field or of an unknown flag — the token after a
  misspelled flag is reported as an unexpected argument WITHOUT its
  text, in every spelling (`--x`, `--x=v` shown as `--x=…`, `-x`, `-xv`,
  `-42`) and after a subcommand that takes nothing
  [D:args-unknown-flag-no-echo]; a known subcommand word after an
  unknown flag is still the subcommand [D:args-unknown-flag-command]). That error is the
  script USER's usage error [D:args-usage-error]: `tool.weir: <problem>`
  lines, the involved flags' help lines, `run 'tool.weir --help' for
  usage`, exit 2, no weir location (`try` still captures it). A file
  write, command or network call in a top-level statement above the
  first top-level `Args.load`/`Env.load` is a check warning
  [D:effect-before-args] — it would run on `--help` too; load first. `--help` prints derived usage (short truth +
  the `///` doc's first line), exit 0, even on invalid invocations; a
  field deriving `--help` is a check error (reserved). No
  positionals — spell operands as flags. The untyped floor:
  `Args.flag "--clean" "-c"` (bool), `Args.value "--out"`
  (Option of the next token). For a small script the record can be
  INLINE [D:env-inline-type]: `Args.load {| verbose: bool; out:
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
  default only when unset) [D:env-need-getor]. All three read the same
  way: a set-but-EMPTY var is set and gives `""`, the `within env`
  overlay counts, and `--can` names a literal variable. They are
  string-only on purpose — anything typed goes through `Env.load`.
  `Env.load Config` for typed config — declare
  `type Config = { PORT: int; DEBUG: bool; TOKEN: Option<string> }`
  (field names = env-var names VERBATIM unless `[<Wire "NAME">]` says
  otherwise — weir never case-maps the name, since only enum VALUES are
  case-insensitive; note the WINDOWS environment block is itself
  case-insensitive, so a differently-cased name resolves there and not
  on POSIX — that difference is the platform's, not weir's; scalars, 0-arity-case enum
  unions, + Option of these; bool is exactly true/false), load once,
  typed thereafter; every missing/garbage field reported in ONE
  error. An ENUM field (`type Lvl = Debug | Info` + `LOG_LEVEL:
  Lvl`) converts the var like int/bool does — matching is
  CASE-INSENSITIVE (`=DEBUG`, `=debug`, `=Debug` all select
  `Debug`; the CLI subcommand rule stays lowercase-verbatim — two
  conventions, two rules), and a miss errors with the full case
  list + a hint. Payload-carrying cases reject at check time; an
  enum's resting point spells `Option<Lvl>` + `Option.defaultValue`
  (Default takes literals only). `[<Default v>]` fills an
  ABSENT var (the field stays non-Option; any set var wins — the
  resting point sits below the whole overlay stack). No twin mints
  here: env bools are text, so `[<Default false>]` is legal
  ("absent → false" is a real statement, unlike argv presence). `Env.vars` lists everything.
  The type may be written INLINE [D:env-inline-type] — `Env.load {|
  TOKEN: string; PORT: int; CI: Option<string> |}`, the `from json
  {| … |}` shape: same field law, same one-error report, same `--can`
  names. An anonymous type takes NO attributes, here or anywhere
  (F#'s rule): an optional var is `Option<T>` + `Option.defaultValue`
  at the use, and `[<Default>]`/`[<Wire>]` need a declared `type`.
  `$NAME` — the name's FIRST LETTER UPPERCASE — is `Env.need "NAME"`
  [D:env-sigil], in argv (`echo $HOME`, `FOO=$HOME cmd`, `^$EDITOR f`)
  and as an expression (`let h = $HOME`, `$"{$HOME}/bin"`): a string,
  raising `Env.need: NAME is not set` when unset — never an empty
  argument. It is one whole word like any splice (`$HOME/bin` refuses,
  naming the interpolated spelling), has no default form (`Env.getOr`),
  and a lowercase-named variable keeps `Env.need "http_proxy"`. Inside
  a `$$<<<` text block or a yaml block `$name` stays a weir binding only
  (the variable there is `${$HOME}`). With a member path the name is a
  binding or a module, never a variable (`$@Self.args`). An env prefix
  covers its command's OWN WORDS too [D:env-prefix-scope]: `FOO=1 echo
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
- `//` mid-token is NOT a comment: bareword URLs (`https://...`) pass
  through; comments need line start or a preceding space.
- Every command head is a LITERAL program name resolved at check
  time, OR a `^$`-spliced VALUE head [D:dynamic-head]: `^$tool arg`
  (or a field, `^$cli.bin arg`)
  runs the program the string `tool` names — `^`'s force-external law
  on a runtime string, resolved at RUN on the PATH the command runs
  with — a `within env`/`PATH=` overlay's when one sets it, as for every
  head at run time [D:overlay-path] (check draws no cmd-not-found
  there; a missing program is a located run error naming the value).
  The value is ONE program, never re-lexed — a spaced head value is
  one program, argv stays typed argv (no injection; the plugin/
  callback dispatch shape without `sh -c`). It must be a string: a
  seq capture refuses with the bind-and-pick teaching
  (`let tool = cmd | line`, then `^$tool`); a
  string-typed capture (`^$(… | line)`) heads directly;
  `^$@xs` and `^$"…"` refuse with teachings. Composes with pipes,
  `$()`, reifiers and env sigils exactly as a literal head
  (`^$tool build | complete`); `--can` reports it as not statically
  known and `--strict` treats it like the other opaque sites.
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
- `xs | prog args` [D:value-headed-pipe] pipes a weir seq into an
  external command's STDIN (data-last; stdout streams back as
  `seq<string>`; input pulls lazily, stdin closes at exhaustion):
  `snips | sha256sum`. Resolution decides: an EXTERNAL head after `|`
  is the pipe; a binding/library head keeps the `|`-chains-commands
  teaching (spell `|>`). LHS must be `seq<string>`. Reifiers compose
  on the tail — `files | grep -c foo | complete` applies to the (single
  external) segment WITH the value as stdin (`| succeeds`/`| exitCode`/
  `| orFail` too). A reifier follows a whole chain too [D:chain-reifiers]
  (`git log | head -1 | line`): the code is the LEFTMOST failing
  stage's, `complete.stderr` is every stage's in order; a stage killed
  by SIGPIPE because its downstream stopped reading first is not a
  failure [D:pipe-early-exit] — one that survives the broken pipe and
  exits nonzero is, as under `bash -o pipefail` [D:pipe-direct];
  `exec` alone stays single-command.
- One-command env, bash-style [D:env-prefix]: `EDITOR=nano git commit`
  — `NAME=value` words BEFORE the head (value = one word, quoted,
  `$x` or `$"…"`; `NAME=` is empty) join that stage's overlay; each
  pipeline stage takes its own; after the head `CC=gcc` is argv. A
  lone `FOO=1` is an error (no shell variables — `let` binds). No
  unset spelling: `env -u NAME cmd`. The same words scope a BLOCK:
  `within env A=1 B=$x` + an indented body [D:within-env-pairs] (or
  `within env e` for a bound `seq<EnvVar>`); a body line's own
  `NAME=value cmd` prefix stays that one command's. Inside the block
  weir's own reads see the overlay too — `Env.get`/`Env.vars`/`Env.load`
  [D:env-overlay-read], `Path.home`/`configHome`/`stateHome`/`cacheHome`
  and a typed `~` [D:home-overlay], and every command head resolves on
  the overlay's `PATH` [D:overlay-path], as `pwd` sees `within cd`; the process env
  itself is never written. A key that is empty or holds `=` or NUL is
  refused where it is built — `Env.pair`, `Env.ofPairs`, `within env`,
  `$e(…)` — naming the key [D:env-key-refusal] (the child would read
  `FOO=BAR` as the variable `FOO`).
- The env capture sigil `$e(...)` (ident GLUED to glyph and paren)
  injects child-env into every spawn in the captured chain (overlay:
  set those names, inherit the rest; parent untouched). `Env.fromFile "x.env"`
  loads the dotenv SUBSET (KEY=VALUE, optional quotes, # comments — NO
  export/$VAR; those lines error, naming the `sh -c "set -a; . file;
  ..."` escape). It reads the file once, at the call — the value is a
  snapshot, and a bad line in the file is an error at the call
  [D:env-fromfile-bind-once]. Bind once: `let e = Env.fromFile p`, then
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
  anything runs [D:can-report] — capability, not behaviour (an untaken
  branch still counts): every command it can run (heads are literal by
  the argv law, so the set is static), filesystem reads/writes (literal
  paths named; otherwise "not statically known"), network members with
  literal urls, environment reads/writes, Secret loads AND any Secret
  reaching a command's argv (the ps-visible non-claim, surfaced), and
  scoped processes. `sh -c` and the other interpreters are FIRST-CLASS
  UNKNOWNS — the report's header says "incomplete: N opaque site(s)" and
  `--strict` exits 2 on any, so CI chooses whether unanalysable means
  failure. `--json` for machines. The boundary, stated: the report
  covers what WEIR does; any external can itself do anything.
- A failure as a VALUE, for expressions [D:try-form]: `e |> try` is
  `Option<'T>` (None if evaluating `e` raised), `e |> try result` is
  `Result<'T, string>` (`Ok v` / `Error msg`). A FORM after `|>`, not a
  function: it captures EVERYTHING to its left (`|>` groups left to
  right) and forces the value inside (lazy seqs included, so an infinite
  one never finishes). `exit` passes through; earlier effects are not
  undone. `try` anywhere else is an error. A script's own `Ok`/`Error`
  cases shadow Result's for construction; patterns resolve by type (an
  untyped scrutinee by the union owning ALL the arms' cases). Commands
  keep their own spelling: `cmd | complete`.
- The inverse of try [D:orfail-form]: `e |> orFail` turns a failed
  VALUE back into a raise — `Result<'T, string> |> orFail : 'T` and
  `Option<'T> |> orFail : 'T` (`Ok v`/`Some v` give `v`). The same FORM
  shape as `try` (after `|>`, captures everything to its left, `orFail`
  is reserved) with an optional message atom, as the reifier takes one:
  `Error msg` raises `msg`, or `"<message>: msg"` with a message (the
  Error's text is data — CR/LF/escapes render visibly
  [D:error-data-escape]); `None` raises the message, or `orFail: no
  value (None)` without one. Anything else is a check error naming
  both shapes. The raise is located at the `orFail` and is an ordinary
  one — `|> try` catches it, `pure` admits it (raising is not an
  effect). Fail fast inside, value at the boundary: helpers `|> orFail`,
  the caller decides with `|> try result`. One meaning, two positions:
  after a COMMAND it is the reifier `cmd | orFail "msg"` (single pipe;
  `cmd |> orFail` teaches it).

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
  raises (a literal is a check error) [D:exit-range]; `fail "msg"` is
  the message-carrying exit-1. No GENERAL try/finally — cleanup-always
  is SCOPED: resource kinds release on every exit
  (`within tmp/cd/env/proc/lock`, raise included), and a bare
  `within` + `always` carries the exit discipline with no resource
  [D:within-always] (see the scopes section). For a fallible middle
  that is neither, make it data with `| complete`, clean up, then
  propagate.
- Blank lines are TRANSPARENT while a statement is open — bodies,
  arms, brackets, districts group freely with gaps. A statement ends
  at the next column-0 line (or EOF), nowhere else.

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
  `print`, at a tty it neutralizes terminal-driving escapes in the
  text (so do `Log.*`, the `Self.prompt` message, the `-e` echo,
  `Args.load --help` and weir's own diagnostics); a bare CR passes, so
  a progress line can rewrite itself. Redirected, the bytes pass
  unchanged. Renderers that draw a VALUE go further: `show` writes a
  CR as `\r`, and the REPL and `-e` echo (table cells included),
  `Plan.preview` lines (paths and an `http send`'s request), `weir
  verify`/`restore` lines and `weir add sig`'s output (the line and the
  generated file) show CR and colour escapes visibly. So does a
  runtime error for the data it quotes — a parse input, a document
  excerpt, a path, a file name, an env var name — always, piped too:
  CR, LF and escapes render as `\x0d`, `\x0a`, `\x1b` [D:error-data-escape].
- DEBUGGING [D:debug-aids] [D:command-trace]: `weir --trace f.weir`
  (or `WEIR_TRACE=1` for a shebang run) shows each command on stderr
  before it starts — `+ f.weir:12: git tag 'v 1' ***` — one word per
  argument, a spaced or empty word quoted, a Secret masked.
  `x |> Debug.peek` shows the value on stderr with its `file:line` and
  hands it on unchanged (a lazy seq is cached first, so the look takes
  nothing from the next reader). `Debug.break ()` stops there and opens
  a prompt over the names in scope: expressions echo, `let` binds for
  the prompt's life, commands run; an empty line or `#continue` goes
  on, `#vars` lists the names, `#quit` ends the script (exit 1). It
  needs a terminal on stdin; without one it is skipped with a note.
  Write it APPLIED — the scope is taken where `Debug.break ()` is
  written, so `Debug.break` passed as a value does nothing. `weir
  check` WARNS at each aid: they are not meant to stay.
- `Log.trace/debug/info/warn "msg"` — levelled diagnostics, ALWAYS to
  stderr (stdout is data; there is no stream knob). `WEIR_LOG=level`
  selects (`trace|debug|info|warn|off`; default `info`; invalid
  values error at startup). There is NO `Log.error` — an error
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
- `Dir`: `copy` `create` `delete` `deleteAll` `exists` `list` `move` `stat`
- `Duration`: `h` `m` `measure` `ms` `parse` `s` `sleep` `toMillis` `toSeconds` `tryParse`
- `Env`: `fromFile` `get` `getOr` `load` `need` `ofPairs` `pair` `vars`
- `File`: `append` `copy` `delete` `exists` `isExecutable` `mode` `move` `read` `readBytes` `readBytesAt` `readFrom` `readSecret` `sha1` `sha256` `size` `stat` `write` `writeAtomic` `writeBytes` — `mode` is the permissions as `Some "rwxr-xr-x"` (`None` on Windows); `stat` is one path's `FileRow` (a symlink describes the link itself); `append` is kernel-atomic for CONCURRENT appenders (O_APPEND on Unix, one write per call: calls land contiguous and intact, no lock ever blocks a reader) [D:append-oappend]; `write` is in-place (same inode, hardlinks/held handles/`tail -f`/bind mounts keep working) and leaves the file untouched when its payload raises; `writeAtomic` is the whole-file swap (same-dir temp + fsync + rename): a reader sees complete old or complete new, never a window — but the INODE CHANGES (hardlinks split, held handles and `tail -f` keep the old file, a Docker single-file bind mount breaks); it replaces a symlink's TARGET and preserves mode and an existing BOM [D:write-integrity], and refuses a FIFO (use `write`) [D:fifo-ops-polled] — the temp file is born with that mode, so a 0600 file's new content is never readable wider [D:private-temp]
- `Float`: `abs` `near` `ofInt` `parse` `round` `toInt` `tryParse`
- `Instant`: `epochMs` `now` `ofEpochMs` `parse` `parseWith` `tryParse` `tryParseWith`
- `Uuid`: `fromBytes` `instant` `max` `nil` `ns` `parse` `toBytes` `toString` `tryParse` `v4` `v5` `v7` `v7At` `version`
- `Json`: `inferShape`
- `Table`: `inferShape` `render`
- `Yaml`: `parse` `merge` `inferShape`
- `Graph`: `reach` — `Graph.reach keyOf neighbors start`, every reachable node once, breadth-first
- `Frontier`: `fold` — the worklist fold `Graph.reach` and `Tree.walk` derive from
- `Tree`: `fold` `walk` — `Tree.walk step root`, parents before children, for effects; `Tree.fold children combine root`, children before parents, for a value
- `Http`: `defaults` `delete` `expect` `get` `head` `header` `headerAll` `options` `patch` `post` `put` `query` `send` `withQuery`
- `Debug`: `break` `peek`
- `Log`: `debug` `debugWith` `info` `infoWith` `trace` `traceWith` `warn` `warnWith`
- `Map`: `add` `count` `get` `has` `keys` `ofPairs` `pairs` `remove` `tryGet` `values`
- `Net`: `portOpen`
- `Reply`: `empty` `events` `header` `html` `json` `rawJson` `redirect` `stream` `text` — `evs |> Reply.events 200` is `stream` with an id on each event; a handler's responses: `Reply.text 200 "ok"`, `Reply.json 200 {| ok = true |}` (the value, as `Json` takes it; rendered lines are `Reply.rawJson 200 lines`), `Reply.html 200 page`, `Reply.redirect 302 "/login"`, `events |> Reply.stream 200`; `resp |> Reply.header "k" "v"` adds a header; each an ordinary `HttpServerResponse`
- `Result`: `bind` `defaultValue` `isOk` `map` `mapError` `toOption` — what `e |> try result` gives (`Ok v` / `Error msg`)
- `Option`: `bind` `defaultValue` `defaultWith` `flatten` `iter` `map` `orElse` `orElseWith` — `bind` chains lookups that may each fail (`f` returns an Option; no nesting); `flatten` collapses `Option<Option<T>>`
- `Path`: `cacheHome` `combine` `configHome` `dir` `extension` `fileName` `glob` `home` `isName` `newTempDir` `normalize` `stateHome` `stem` `tempRoot` `toName` `under` `which` — `isName` is true for one file name valid on Linux, macOS and Windows; `toName` turns any text into one; `which name : Option<string>` is the full path of the program a command head would run, found as the spawn finds it: on the PATH the command runs with (a `within env` overlay's included [D:overlay-path]) and PATHEXT on Windows; a name with a `/` answers itself when the file exists; an ambient read (readonly admits it, pure refuses) [D:path-which]; `normalize` resolves `.`/`..` in the path TEXT (no filesystem, no symlinks; use it where `under` refuses a path that leaves its base); `home`/`configHome`/`stateHome`/`cacheHome` (each `unit -> string`) are home in an EXPRESSION (`File.read $"{Path.home ()}/.bashrc"`) — home is `$HOME` verbatim when set, the OS lookup when unset, and an empty HOME raises [D:home-verbatim]; HOME and `XDG_*` are read through a `within env` overlay [D:home-overlay]; in a COMMAND LINE an unquoted word-leading `~`/`~/…` expands to home at run time [D:tilde] (`cat ~/.bashrc`, `~/bin/tool`) — quoted `"~/x"`, `$"…"` and spliced values stay literal, `~user` too, and `$HOME` never expands. The working directory is `pwd`, a `string` read where it is used [D:pwd-string]; `cd dir` returns the absolute directory it moved to
- `Poll`: `defaults`
- `Plan`: `apply` `isEmpty` `ops` `preview` — the value a `plan` block yields: `ops` the recorded `Op`s, `preview` one line each, `apply` performs them in order
- `Proc`: `pid` `running` `stop` `tail` `wait`
- `Server`: `defaults` `loopback` `any` `port` `running` `streamErrors` — `loopback` and `any` are the two `ServerBind` words as values; `defaults` is the default `ServerConfig` (`{ Server.defaults with port = Some 8080 }`); `streamErrors` lists the errors of `Stream` bodies that raised partway (the client got a truncated body; never raised out of the handler)
- `Retry`: `defaults`
- `Secret`: `map` `of` `reveal`
- `Color`: `red` `green` `yellow` `blue` `magenta` `cyan` `gray` `bold` `dim` `underline` `sgr` — each `string -> string`, wrapping in a colour/attribute. Context-aware: emits the escape only at a terminal with colour on (no `NO_COLOR`) and returns the plain string when piped, so `print (Color.green x)` colours interactively and stays plain in a pipe. Nest to combine (`Color.bold (Color.red "!")`); `Color.sgr "38;5;208" s` is the raw-code escape hatch for 256-colour/truecolor. `print` keeps colour (SGR) at a tty but still neutralizes every terminal-driving escape a value carries (title, clipboard, cursor) and shows bidi controls as a visible `\uXXXX`; a bare CR passes.
- `Term`: `width` `title` — `Term.width () : int`, the terminal columns queried live; falls back to 80 when there is no terminal (piped/redirected), so it never raises. The `tput cols` primitive. `Term.title : string -> unit` sets the window title (an OSC 0 to stdout, or stderr when only that is a terminal; `Console.Title` on Windows); controls, escapes and bidi controls in the text are dropped and it is capped at 256 code points; with no terminal it does nothing. A console write: `pure` and `readonly` refuse it. Call it from the init.weir `prompt` function to keep the title current.
- `Self`: `prompt`, everywhere — writes its message to stderr and reads one stdin line (raises at end of input); and `args` `entryPath` `pid` `scriptPath` `stdin` (script-only — absent in the REPL, so `#help` does not list it)
- `Seq`: `append` `average` `choose` `chunkBySize` `collect` `concat` `contains` `countBy` `distinct` `distinctBy` `equal` `except` `exactlyOne` `exists` `find` `fold` `forall` `freeze` `groupBy` `head` `indexed` `initInfinite` `isEmpty` `item` `iter` `last` `length` `map` `max` `maxBy` `min` `minBy` `pairwise` `pfirst` `pfirstWith` `pick` `piter` `piterWith` `pmap` `pmapWith` `range` `reduce` `replicate` `rev` `scan` `skip` `skipWhile` `sort` `sortBy` `sortByDescending` `sortDescending` `sum` `take` `takeWhile` `tryExactlyOne` `tryFind` `tryHead` `tryItem` `tryLast` `tryPick` `tryReduce` `where` `windowed` `zip`
- `Bytes`: `fromBase64` `fromHex` `hmacSha256` `length` `sha1` `sha256` `sub` `toBase64` `toHex` `tryFromBase64`
- `Size`: `bytes` `parse` `toBytes` `tryParse`
- `Str`: `contains` `endsWith` `fields` `fromBase64` `isEmpty` `isMatch` `join` `length` `nonEmpty` `padLeft` `padRight` `replace` `replicate` `rmatch` `rmatchAll` `rreplace` `rsplit` `rsplitOnce` `sha1` `sha256` `split` `splitOnce` `startsWith` `sub` `toBase64` `toInt` `toLower` `toUpper` `toUtf8` `trim` `trimEnd` `trimStart` `tryFromBase64` `tryFromUtf8` `tryIndexOf` `tryRsplitOnce` `trySplitOnce` `tryToInt` `fromUtf8` `width`

Bare builtins and the prelude types (a union lists its cases, the
constructors; a record its fields), kept honest by a unit test against
the checker's own environment [D:surface-gate] — same contract as above:

- bare builtins: `cd` `exit` `fail` `fst` `id` `ls` `not` `print` `printerr` `pwd` `show` `snd`
- type `Auth`: `NoAuth` `Bearer` `Basic`
- type `Completed`: { `ok` `exitCode` `stdout` `stderr` `elapsed` }
- type `EnvVar`: { `name` `value` }
- type `FileKind`: `Regular` `Directory` `Symlink`
- type `FileChunk`: { `lines` `next` }
- type `FileLine`: { `line` `end` }
- type `FileRow`: { `name` `kind` `target` `bytes` `modified` `hidden` `path` }
- type `HttpBody`: `NoBody` `RawJson` `Text` `Stream` `Events` `Form`
- type `HttpMethod`: `Get` `Post` `Put` `Delete` `Patch` `Head` `Options` `Query` `Other`
- type `HttpRequest`: { `method` `url` `auth` `headers` `secretHeaders` `body` `timeout` `insecure` }
- type `HttpResponse`: { `status` `headers` `body` }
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
- type `Yaml`: `YStr` `YInt` `YFloat` `YBool` `YNull` `YSeq` `YMap`
