# Errors and diagnostics

## Check, then run

`weir check` reports its diagnostics at once, each with a location
and a code, without running anything. A file whose first statement
does not parse gets one more line ahead of them, with neither: `<file>:
this does not look like a weir script — the first statement could not
be parsed`. A missing command is a warning
at check time (exit 0, so you can still edit scripts for tools you
haven't installed) and an error at run time:

```weir
["nosuchcmd --flag"] |> File.write "ref-missing.weir"
let c = weir check ref-missing.weir | complete
print $"check exits {c.exitCode}"
let r = weir ref-missing.weir | complete
print $"run exits {r.exitCode}"
```

`weir check --json` emits the same diagnostics as an array of
objects, for editors, CI gates and agent loops. Each has `file`,
`line`, `col`, `severity`, `code` and `message`. `endLine` and
`endCol` are there when the span is known, `related` when another
site belongs to the error, and `fix` when weir knows the repair
([tooling](../tooling.md#checking) has the keys and the codes).

## Which error you see

### At check time

A line with several mistakes reports one error. For text that does
not parse, it is the one at the furthest point the parser reached; for
a type error, the first one the checker meets. That holds for
statements joined by `;` too: the first broken one is reported. Each
line that starts a statement reports its own, so a mistake on one
can't hide a mistake on another.

The position is always a real spot in your file. A hint may replace
the message but never moves the position. `check`, `check --json`
and the LSP report the same error.

### At run time

A runtime error is `file:line:col` too, at the statement that failed,
not at the first line of its block (`if`, `match`, `for`, `within`,
`retry`, a pipeline, a lambda). It points at:

| failure | position |
|---|---|
| a command | the command, even if its output is read lines later |
| a reifier (`\| text`, `\| line`, …) | its command |
| a call (`fail`, a builtin such as `Seq.item`) | the function called, so `if bad then fail "x" else …` points at `fail` |
| anything else | the start of the failing line |

A failure inside a function reports the line in the function, then
one `called from` line per call, innermost first. Past ten calls the
rest are counted on a last line, `… N more`:

```text
lib.weir:7:5: error: command failed with exit code 9: sh -c exit 9
  called from deploy.weir:4:1
```

Inline lambdas and `for` bodies add no `called from` line; they're
part of their statement.

Data quoted in a runtime error (a parse input, a document excerpt, a
path, a file name, an env var name) is shown escaped, at a terminal
and piped alike: CR, LF and escape characters appear as `\x0d`, `\x0a`
and `\x1b`. Renderers that draw a value do the same for CR and colour
escapes: `show` writes a CR as `\r`, and the REPL and `-e` echo,
`Plan.preview` lines, `weir lock verify`/`restore` lines and `weir sig
add`'s output show them visibly.

When the type being read holds a `Secret` anywhere, a read error shows
`<excerpt withheld: the type holds a Secret>` in place of the
document, and `Args.load` and `Env.load` show it in place of a value
that is misplaced or does not read as its type. A raise inside
`Secret.map` keeps its kind and the builtin's name, and withholds the
message, whatever the message says.

At a terminal `print`, `printerr`, `Log.*`, the `Self.prompt` message,
`Args.load`'s `--help` and weir's own diagnostics neutralize escape
sequences that drive the terminal. Colour and a bare CR pass, so a
progress line can rewrite itself. Redirected, the bytes pass
unchanged.

## Raising

Operations raise on failure. `|> try` / `|> try result` (or
a `tryX` twin such as `Int.tryParse`) turn a failure into a value.
`|> orFail` turns an `Option`/`Result` back into a raise.

A failing command raises when its output is read. Three reifiers make
the failure a value instead: `| complete`, `| succeeds` and
`| exitCode`; the others still raise on a nonzero exit
([commands](commands.md#reifiers-and-chaining)).
Builtins raise with a location and a readable message
(`File.read: no such file: …`).

There is no try/catch block. Cleanup belongs in a
[`within` scope](scopes.md), which releases its resource however the
block exits.

### `try`

What `| complete` is for a command, `|> try` is for an expression:
the failure as a value. A command takes the reifier, never `|> try`.

- `e |> try` is `Option<'T>`: `Some value`, or `None` if `e` raised.
- `e |> try result` is `Result<'T, string>`: `Ok value` or
  `Error message`. `Result` has `map`, `bind`, `mapError`,
  `defaultValue`, `toOption` and `isOk`. `Result.bind` chains a step
  that returns a `Result` itself; there is no bind operator.
- `e |> try located` is `Result<'T, Raised>`: the message with where it
  was raised. `Raised` is `{ message: string; at: RaisedAt; callers:
  seq<RaisedAt> }` and `RaisedAt` is `{ file: string; line: int; col:
  int }`: `at` is the failing line, `callers` the calls that led to it,
  innermost first, with full paths. A test helper uses it to report the
  caller's line instead of its own. With no script file (`-e`, the
  REPL) the file is empty and the numbers are 0.
- It captures everything to its left (`|>` groups left to right) and
  evaluates it fully, sequences included, so no failure surfaces after
  `try` returns. An infinite sequence on the left never finishes.
- `exit` still exits, and weir's own internal errors aren't caught.
  Effects before the failure are not undone.
- `try` is only valid after `|>`.

### `orFail`

The inverse: a failed value becomes an error. A helper raises with
`|> orFail`, and the caller that can act on the failure turns it back
into a value with `|> try result`.

- `e |> orFail` takes a `Result` or an `Option`: `Ok v` and `Some v`
  give `v`. Anything else is a check error naming both shapes.
- `Error msg` raises `msg`; `None` raises `orFail: no value (None)`.
  The `Error` may hold any value an interpolation hole renders (a
  union of failure cases, a record, an int) and raises as that text;
  a function or a `Secret` there is a check error.
- `e |> orFail "no port"` adds a message (any string expression in the
  atom position `| orFail "msg"` takes): `Error msg` raises
  `no port: msg`, `None` raises `no port`. Control characters in an
  `Error`'s text show escaped, like any data in an error message.
- The error points at the `orFail` and is ordinary: `|> try` catches
  it, and a `pure` block allows it.
- Like `try`, it captures everything to its left, and `orFail` is a
  keyword. After a command the same word is the reifier,
  `<command> | orFail "msg"` (one `|`); `<command> |> orFail` is an
  error pointing at it.

```weir
let cfg = Map.ofPairs [("port", "8080")]
let port = Map.tryGet "port" cfg |> orFail "no port"
let host = Map.tryGet "host" cfg |> orFail "no host" |> try result
print $"{port} {host}"
```

```weir-error
let n = 3 |> orFail // orFail takes a Result or an Option
```

A script's own union cases take precedence over the prelude's: a
`type Status = Ok | Error` declared in the script keeps constructing
its own `Ok`, while a match on a `try result` value still sees
`Result`'s cases.

### Where a failure becomes a value

The two forms together are weir's way to write a sequence of steps
that stops at the first failure. Inside, each step raises; the one
caller that decides what a failure means ends its call with
`|> try result`. A function that returns a `Result` is absorbed where
it is called, with `|> orFail`, so the value flows on and the failure
travels by itself:

```weir
let since offset =
    if offset > 3 then Error $"offset {offset} is past the end" else Ok [offset; offset + 1]

let resumed headers =
    let offset = Map.tryGet "last-event-id" headers |> orFail "no Last-Event-ID" |> Int.parse
    let ids = since offset |> orFail
    ids |> Seq.map (fun id -> $"event {id}")

for id in ["2"; "9"; "x"] do
    match resumed (Map.ofPairs [("last-event-id", id)]) |> try result with
    | Ok events -> print $"200 {events |> Str.join ", "}"
    | Error why -> print $"400 {why}"
```

`resumed` reads top to bottom with no `match` and no `Result.bind`,
and all three failures (a missing header, a bad number, an offset past
the end) reach the one `Error why` arm. Matching on each step's
`Result` in turn, or threading it through `Result.bind` and
`Result.map`, gives the same answers in more lines.

**What sits under `try result` must be finite.** `try` evaluates
everything to its left in full, a lazy sequence included, so a stream
that never ends (a subscription, a `tail -f`, `Seq.initInfinite`)
never comes back from it: the caller hangs before it can reply. Put
only the steps that decide under `try`, and build the stream after
the decision. `Result.bind` does not force a sequence inside an `Ok`:

```weir
let subscribe offset =
    if offset > 100 then Error "past the end" else Ok(Seq.initInfinite (fun i -> offset + i))

let offsetOf text = Int.tryParse text |> orFail $"not an offset: {text}"

for text in ["5"; "x"; "500"] do
    match offsetOf text |> try result |> Result.bind subscribe with
    | Error why -> print $"400 {why}"
    | Ok ids -> ids |> Seq.take 3 |> Seq.map (fun id -> $"event {id}") |> Seq.iter print
```

Two cases are not a sequence of steps that stops at the first
failure, and in both a `Result` in hand is the right tool: collecting
every failure, and failures the caller tells apart.

**Every failure, not the first.** To check a whole list and report
all that is wrong, try each item, then split the outcomes:

```weir
let portOf text =
    let n = Int.tryParse text |> orFail $"'{text}' is not a number"
    if n < 1 || n > 65535 then fail $"{n} is not a port"
    n

let checked = ["8080"; "http"; "70000"] |> Seq.map (fun t -> portOf t |> try result)
let problems = checked |> Seq.choose (fun r -> match r with | Error why -> Some why | Ok _ -> None)
let ports = checked |> Seq.choose Result.toOption
print $"{Seq.length ports} good, {Seq.length problems} bad"
problems |> Seq.iter print
```

**Failures the caller tells apart.** A raise carries a message, so
after `try result` there is only text to look at. When "missing" and
"forbidden" need different handling, return a union that names the
outcomes and match on it; that is an ordinary value, not an error:

```weir
type Lookup = Found of string | Missing | Forbidden

let lookup user =
    match user with
    | "ada" -> Found "ada@example.org"
    | "root" -> Forbidden
    | _ -> Missing

for user in ["ada"; "root"; "bob"] do
    match lookup user with
    | Found mail -> print $"200 {mail}"
    | Missing -> print "404"
    | Forbidden -> print "403"
```

## `fail` and `exit`

`fail "reason"` stops the script with a located error and exit 1.
`exit n` exits silently with a specific code, which is how you pass
on a child process's failure:

```weir
[
    "let r = sh -c \"exit 3\" | complete"
    "if r.exitCode <> 0 then exit r.exitCode"
] |> File.write "ref-exit.weir"

let outer = weir ref-exit.weir | complete
print $"the script exits {outer.exitCode}"
```

## `Log` and log levels

`Log.trace`/`debug`/`info`/`warn` write levelled diagnostics to
stderr; `WEIR_LOG` sets the level for one run (`off` silences them).
There is no `Log.error`: a log level can be silenced. For a message
that must always appear, use `printerr`; to stop, use `fail`. Stdout is exactly
the same at every log level:

```weir
let e = Env.ofPairs [("WEIR_LOG", "off")]
within env e
    weir -e "Log.info \"hidden\" ; printerr \"loud\" ; print 1"
```

## Warnings

Warnings never stop a run; they point out a likely mistake and carry
on. Examples are a missing command at check time and `&&` passed as
a literal argv word. A warning about a spelling says what to write
instead.
