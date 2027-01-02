# Coming from another language

You already know how to write scripts; this page shows what changes.
For each language: what you write today, what you write in weir, and
the one thing most likely to trip you up. The [guide](GUIDE.md)
teaches weir from scratch; this page translates.

## Coming from bash / POSIX sh

The biggest change: `$x` always passes exactly one argument, and
`$@xs` passes one argument per element. Nothing is ever split on
spaces or joined back together. What bash needs quotes and `IFS` for
(`"$x"`, `"$@"`) is what a bare `$x` and `$@xs` already do, so word
splitting, and the injection bugs that come with it, can't happen.

Leave the quotes off with the habit: a plain `"…"` never interpolates,
so `"$x"` in weir is the two characters `$x`. Pass `$x` bare, and
build a string with a hole: `$"{x}.bak"`. `weir check` warns where a
plain string holds the `$name` of one of your bindings.

| bash | weir |
|---|---|
| `out=$(git branch)` | `let out = git branch` gives a `seq<string>`, one element per line |
| `for f in *.txt; do … done` | `for f in Path.glob "*.txt" do …` |
| `if grep -q pat f; then` | `if grep -q pat f \| succeeds then` |
| `cmd > out.txt` | `cmd \> "out.txt"` |
| `$?` | `cmd \| exitCode` (the output still prints; you get the code as an `int`) |
| `a && b` / `a \|\| b` | `a \| and b` / `a \| or b` |
| `FOO=1 cmd` | `FOO=1 cmd`, same as bash |
| `$(pwd)` | `pwd`, already a string |
| `cat <<EOF … EOF \| cmd` | `let lines = <<<` + an indented block, then `lines \| cmd` |
| `# comment` | `// comment`, on its own line or after code (with a space before it) |
| `cmd a \` + newline | indent the next line instead; a trailing `\` is an error that tells you so |
| `find … -exec cmd {} \;` | `find … -exec cmd {} ";"` (no backslash escapes in commands, so quote the word) |
| `--format='a b'`, `-o jsonpath='{.items[0]}'` | the same: a single-quoted piece that ends a word joins it, and nothing inside is read |
| `--flag="a b"` | the same, while the quoted text holds no `$` or backtick. `--flag="$v"` is an error, because a shell would expand it and weir would pass it as written: write `$"--flag={v}"` |
| `\ls` (skip the alias) | `^ls` runs the program from PATH |
| `[ "$a" != "$b" ]` | `a <> b` (`!=` is an error that points you to `<>`) |
| `cp "$f" "$f.bak"` | `cp $f $"{f}.bak"` |

A few notes on those rows:

- `|` feeds a command; when the right-hand side is a function, use `|>`.
- `| succeeds` goes inline in an `if`. If you need the answer twice,
  bind it first: `let hit = grep -q pat f | succeeds`.
- A heredoc is an ordinary value. `$<<<` fills in `{holes}`; `$` is
  plain text in both forms.
- `$f.bak` reads a field named `bak` (like `$cli.tag` on a record), so
  on a string it's an error that suggests `$"{f}.bak"`.

```weir
let msg = "two words"
printf "[%s]" $msg

let branches = $(git branch) |> Seq.length
print $"branches: {branches}"
```

That `printf` gets one argument, brackets and all. Nothing is re-split.

**The one thing that will catch you out:** a capture gives you lines,
not a string. bash's `$(cmd)` is one string with trailing newlines
stripped; weir's is a `seq<string>`, one element per line. For a single
string, use `cmd | text` (all of stdout) or `cmd | line` (exactly one
line). For binary output, `cmd | bytes` gives `Bytes`, undecoded.

It cuts the other way too. Piping a value into a command (`expr | cmd`)
writes each element as a line, newline included, so `["x"] | sha256sum`
hashes `x\n` (like `printf 'x\n'`, not `printf 'x'`). Take care when
hashing; this is one of the few places bash is more convenient.

`set -e` is always on and has no name. A nonzero exit raises (once the
command's output has been read to the end) and stops the script at the
failing line. To inspect a failure instead, make it data:
`cmd | complete` gives `{ ok; exitCode; stdout; stderr; elapsed }`, where `ok` is
`exitCode == 0`. That record is also where stderr lives, where bash
would use `2>&1`.

```weir-error
// set -e is unconditional and unnamed: a nonzero exit raises
sh -c "exit 3"
print "unreached"
```

**Not here, and what to write instead:**

- Glob expansion in commands. `Path.glob "src/**/*.c"` is a function
  that returns a seq. To pass the matches as arguments, splat them:
  `git add $@(Path.glob "*.txt" |> Seq.toList)`. (`~` does expand.)
- Redirects other than standard output to a file. `cmd > out.txt`
  and `cmd >> out.txt` work as in a shell, at the end of the line,
  and the bytes land as the program wrote them. There is no `2>`,
  `&>` or `<`. A weir value goes with
  `|> File.write` or `File.append`.
- `;` chaining. Write one command per line; a `;` in a command line is
  a check error (quote it, `";"`, to pass one as an argument). A failure already stops
  the script, so consecutive lines behave like an `&&` chain.
- `&&` and `||` in a one-liner: `cmd | and next` and `cmd | or next`.
  A chain repeats one word (`a | and b | and c`, `a | or b | or c`).
  Mixing them is an error, because it wouldn't mean what bash means:
  - weir's right side is the rest of the line, so `a | and b | or c`
    would group as `a | and (b | or c)`, where bash reads
    `(a && b) || c`.
  - A failed `a` stops a weir script; bash carries on.
  - bash's `a && b || c` is a trap anyway (`c` also runs when `b`
    fails). Its intent, "if a then b else c", is
    `if a | succeeds then b else c`.
- `$var` expansion of a lowercase name: that is a weir binding. A
  name that starts uppercase is the environment variable, so
  `echo $HOME` works; unlike bash it raises when the variable is unset
  and never joins a word (`$HOME/bin` is `$"{$HOME}/bin"`). It is an
  expression too: `let editor = $EDITOR`. `NAME=value cmd` sets a
  variable for one command, as in bash.
- `while`. weir has none. Instead:
  - [`retry` and `poll`](GUIDE.md#retrying-and-polling), bounded by
    attempts or time (`retry attempts=5 interval=30s` + a block). Running
    out raises.
  - [`repeat interval=…`](reference/loops.md#repeat) runs until its
    block returns `true`, its `until` holds, or you stop it. On Ctrl+C
    or SIGTERM it finishes the iteration in hand and the script carries
    on after it.
  - A `for` over `Seq.initInfinite` also runs forever, but a signal
    cuts it mid-iteration.
  - To keep a server up until stopped, end its `within` with
    [`until stopped`](reference/scopes.md#until-stopped).
- Anything else from bash. `sh -c "the bash line"` is an ordinary
  command. Inside that quoted line, `$w` is sh's variable, not weir's,
  so interpolate first: `sh -c $"echo got-{w}"`.

## Coming from fish

Fish already fixed the parts of bash that weir rules out: variables
are lists, expansion never splits on spaces, and `(cmd)` splits on
newlines rather than `IFS`. weir keeps all three habits and adds
types. A capture is a `seq<string>`, each list element is exactly one
argument, and string functions live in a module (`Str`) rather than
the `string` command.

| fish | weir |
|---|---|
| `set out (git branch)` | `let out = git branch`, a `seq<string>` with one element per line (the newline split you already expect) |
| `echo $files` (one word per element) | `echo $@files`; spreading a list into arguments is explicit, and `$x` is always exactly one argument |
| `set files *.txt` (glob in argv) | `let files = Path.glob "*.txt"`, a function that returns a seq |
| `string split , $s` / `string trim` | `Str.split "," s` / `Str.trim` |
| `open data.csv` / `to csv` | `File.read "data.csv" \|> from csv Row` (a record you declare) / `rows \|> to csv` |
| `string match -r 'v(\d+)' $s` | `match s with \| Regex @"v(\d+)" v -> v \| _ -> "0"` (`v` is typed, and the no-match arm is required) |
| `if test -f $path` | `let ok = test -f $path \| succeeds` then `if ok then` |
| `$status` | `cmd \| exitCode` (the output still prints; you get the code as an `int`) |
| `count $files` | `files \|> Seq.length` |
| `function deploy; …; end` (`$argv`) | `let deploy target = …`, with named, typed parameters instead of `$argv[1]` |
| `for f in (cat list.txt); …; end` | `for f in File.read "list.txt" do …` |

```weir
let words = ["a b"; "c"]
printf "<%s>" $@words

let lines = $(printf "one\ntwo") |> Seq.map Str.toUpper
lines |> Seq.iter print
```

That `printf` gets `a b` as one argument, then `c`: fish's list rule,
kept. The capture splits on newlines, like fish's command
substitution, but now it has a type.

**The one thing that will catch you out:** in fish, an unset or empty
variable expands to zero arguments and the command runs anyway. weir
rejects the script before anything runs:

- `$x` is always exactly one argument, so an empty seq can't silently
  drop out of a command line.
- An unbound name is a check error.
- A seq spreads into several arguments only through `$@x`.

Where fish quietly changes how many arguments a command gets, weir
makes the count visible in the code.

```weir-error
// fish: an unset $nope expands to nothing and echo runs bare;
// weir: an unbound name is a check error before line one
echo $nope
```

**Not here, and what to write instead:**

- Universal variables (`set -U`) and interactive config. weir is not
  your login shell, but its REPL has an init file,
  `~/.config/weir/init.weir` (or `$XDG_CONFIG_HOME/weir/`;
  `%APPDATA%\weir\` on Windows). It starts with `#init` and holds only:
  - declarations (`let`/`type`, for example prompt helpers)
  - `#alias` lines
  - one `#session { … }` block with `cwd`, `env`, `logLevel`, `echoCap`,
    `prompt` and `continuationPrompt`

  The closest thing to `set -U` is `#session`'s `env`: it sets
  environment variables once per session, and `Env.vars`, every started
  process and `within env` all see them. A *script's* configuration is
  separate: read it with `Env.load`, `Args.load` or `from json T`,
  typed as it comes in.
- Autoloaded functions (`~/.config/fish/functions`). Use
  `import "./lib.weir" as Lib`, so the script names what it depends on.
- `and` / `or` command chaining. Write `cmd | and next` /
  `cmd | or next`. A nonzero exit already raises an error, so
  consecutive lines chain by default. For a true/false answer, use
  `cmd | succeeds`.
- Abbreviations and `alias`. In a script, a short name is a `let`;
  nothing rewrites your command lines. In the REPL, `#alias k = kubectl`
  gives you a command alias.
- Globs expanding in argv. `Path.glob` is a function; splat a batch
  with `git add $@(Path.glob "*.txt" |> Seq.toList)`.

## Coming from F#

weir looks like F# on purpose (pipelines, records, unions, `match`
including `function`, indentation-based blocks), but it is not F#.
Every difference is listed in
[tests/fidelity/divergences.md](../tests/fidelity/divergences.md).
The short version: no mutation, no catch blocks (a failure is raised and
turned into a value with `|> try`), no classes or objects,
no async (parallelism is `Seq.pmap`/`piter`; the TypeScript section
shows how), no computation expressions, no `let rec`, and no implicit
widening.

| F# | weir |
|---|---|
| `if x = y then` | `if x == y then`; `=` is only for `let` and record fields |
| `printfn "%d files" n` | `print $"{n} files"`; there's no printf family, so use interpolation |
| `try … with` | `e \|> try` (an `Option`) or `e \|> try result` (a `Result<'T, string>`); for a command, `cmd \| complete` |
| `try … finally` | a bare `within` + `always` block |
| `while` / `let rec` | neither exists; `let rec` is a parse error (`'rec' is a keyword`). A recursive function over a tree is [`Tree.fold`](reference/loops.md#walking-trees-and-graphs) |
| `open Seq` | no `open`; names are always qualified. Share code with `import "./lib/x.weir" as X` |
| `.fsi` / `.mli` signature files | none: `pub let f (n: int) : int = …` exports a member and states its type |
| `\| MyMod.Case v ->` qualified cases in patterns | the same (`\| X.Case v ->`, where `X` is the import's name), or bare: `\| Case v ->` |
| `$@"…"` / `$$"""…"""` | only `$"""…{hole}…"""`; a literal brace in `$"…"` is `{{` |
| `[\| 1; 2 \|]` arrays | no arrays: `[1; 2]` is a `list<int>` |
| `List.map`, `List.filter` | one module, `Seq`, for `list<'a>` and `seq<'a>`; it keeps the kind, so `Seq.map` over a list gives a list |
| `Seq.toList`, `List.toSeq` | `Seq.toList` and `Seq.ofList` |
| `{\| ip = "x" \|}` anonymous records | the same syntax and types, with a few limits (below) |
| `(+)` and `(>) 10` | `(+)` works (`Seq.reduce (+)`), but partially applied operators don't; write the lambda. `(==) v` and `(<>) v` are the exception |

The longer story behind some of those rows:

- `within` + `always` runs the cleanup however the block exits:
  normally, by error, by `exit`, or on a signal. For resources, use a
  `within` kind instead (`within tmp`, `within proc`, `within lock`).
- Instead of `while` and recursion: `retry`/`poll` for loops that wait
  on a condition (always bounded), `repeat interval=…` for a loop that
  runs until its block ends it or the program is stopped, pipelines and
  `Seq.fold` to transform or accumulate, and `for … do` (the same as
  `Seq.iter`) for effects.
- `pub let` is what exports a function: a member without it is private
  to the module. A `pub let` annotates every parameter and its result; a
  private `let` needs none, though it can take one as any
  `let` can.
- In a pattern, the type of the value being matched tells weir which
  union a case belongs to, imported unions included.
- There's one raw interpolated string form; F#'s scheme of multiple
  `$` signs to change the brace count doesn't exist. Every string
  literal is single-line (multi-line text uses a `<<<` block).
- An anonymous record literal needs concrete field types:
  `fun x -> {| a = x |}` is rejected, though F# accepts it. There's
  also no empty `{||}` (F# allows it) and no punning.
  `{| r with extra = v |}` works as in F#: a new anonymous record of
  `r`'s fields plus the named ones, where `r`'s type is known.
- `(>) 10` means `fun x -> 10 > x`, which almost everyone reads the
  wrong way round, so weir doesn't allow partially applied operators.
  `(==) v` and `(<>) v` read the same either way and are allowed.

```weir
let same x y = x == y
print $"{same "a" "a"} {same 1 2}"
```

Equality, `show` and sorting work generically, through constraints
that weir infers. The set of constraints is fixed by the compiler; you
can't define your own type classes.

**The one thing that will catch you out:** `==` versus `=`, from the
first minute. `==` is weir's equality and an error in F#; `=` is F#'s
equality and weir's binding. (Floats compare exactly with `==`; for
computed values `Float.near eps a b` allows a tolerance. See
[GUIDE.md](GUIDE.md#rates-and-percentages-floats-finite-only).)

Equality on collections surprises you the other way: weir's `==`
rejects seqs at check time. F#'s `=` on a `seq<'T>` compiles, but the
answer depends on the runtime type: structural for a list or array,
reference equality for a computed seq. So
`Seq.map id [1;2] = Seq.map id [1;2]` is `false`. weir refuses rather
than answer differently depending on where the value came from.
Compare what you mean: `Seq.length`, a `Str.join`ed string, or an
element-by-element check.

What F# only warns about, weir treats as an error, reported before
anything runs: a non-exhaustive match, a discarded non-unit value, an
unreachable arm below a catch-all, and a `|` that's off by one column.

```weir-error
// F# warns FS0025 and runs anyway; weir refuses before line one
let word = match 1 with | 1 -> "one"
print word
```

**Not here, and what to write instead:**

- Computation expressions (`seq { }`, `async { }`). Use pipelines;
  `[for x in xs -> e]` comprehensions do exist.
- Async/task. Processes are the way to run things concurrently.
  `Seq.pmap`/`Seq.piter` run work in parallel (bounded, results in
  order), on threads inside weir rather than as child processes.
- Classes, interfaces, members. Use records and functions.
- `mutable`, `<-`. Use copy-and-update: `{ r with F = v }`.
- `(e : ty)` ascription on an expression. weir infers types. Where
  you want to say one, a parameter, a binding and a result each take an
  annotation as in F#: `let f (x: int) : int = …`, `let n: int = …`. They are
  rarely needed; higher-order parameters need none
  (`let apply f x = f x`).

## Coming from PowerShell

The first thing to know: weir does carry structured values through
pipelines. `ls` yields typed rows, `from json T` gives a record of a
shape you declared (`from jsonl T` gives one per line), and
`_.name` reads a field of the piped value. It works on any record that
has the field, which is what you'd expect from `Where-Object`, and not
what you'd expect from a statically typed language.

| PowerShell | weir |
|---|---|
| `Get-ChildItem \| Where-Object Length -gt 1kb` | `ls \|> Seq.where (fun f -> f.size > 1KiB)` |
| `… \| ForEach-Object { $_.Name }` | `… \|> Seq.map _.name` |
| `ConvertFrom-Json` | `\|> from json T`, against a shape you declared |
| `"$($x.Name) ready"` | `$"{x.name} ready"` |
| `$LASTEXITCODE` | `cmd \| exitCode` |

```weir
git status --porcelain |> Seq.choose (fun l -> match l with | Regex @"^.. (.*)$" path -> Some path | _ -> None) |> print
```

**The one thing that will catch you out:** there are two pipes, not
one. PowerShell has a single object pipeline. In weir:

- `|` carries text to and from external programs.
- `|>` carries values between functions.

What's on the right decides which you need; the wrong one gives an
error that names the other.

Turning text into values is up to you. Cmdlets convert for you, but
weir runs ordinary programs that print text, and `from json T` /
`from yaml T` are where that text becomes typed data in the shape you
declared.

That trade cuts both ways. PowerShell's types stop at the cmdlet
boundary: a plain `.exe` gives you strings, and `Where-Object Length`
looks the property up at run time, so a misspelled name matches
nothing and silently filters out everything. weir's types start at the
boundary: `from json T` is checked before anything runs, and a
misspelled field is a check error with a did-you-mean.

**Not here, and what to write instead:**

- The verb-noun cmdlets, parameter sets and providers. `Seq.*`,
  `Str.*`, `Path.*` and `File.*` are plain functions, and commands are
  just commands.
- `$x` as a variable that also gives you properties. In weir, `$x`
  splices a value into a command and an expression uses the bare
  name; a string takes it in a hole, `$"{x}"`, and a plain `"$x"` is
  text. `$NAME`, uppercase, is the environment variable, in a command
  and in an expression alike.
- `trap`/`try`. See the exit-code forms in
  [GUIDE.md](GUIDE.md#exit-codes-from-command-to-value).
- On Windows, bare command names are looked up through the full
  `PATHEXT` list, as the platform itself does. `.bat` and `.cmd` files
  are a known limit: the batch interpreter re-parses its command line,
  so the one-splice-one-argument guarantee holds only up to that
  hand-off. Native executables receive their arguments exactly. See
  `SECURITY.md`.

## Coming from Nushell

Nushell is weir's closest neighbour. A structured, typed pipeline
where `ls | where size > 1kb | length` carries real values rather than
text to re-parse is exactly the idea weir shares. Most of your habits
carry over, safety included: on both, a spliced variable is one
argument (`^echo $x` with `$x = "a b"` passes a single word, and so
does weir's `echo $x`), so neither has word-splitting injection bugs.

| Nushell | weir |
|---|---|
| `ls \| where size > 1kb` | `ls \|> Seq.where (fun f -> f.size > 1KiB)` |
| `$rows \| each { \|r\| $r.name }` | `rows \|> Seq.map _.name` |
| `'…' \| from json \| get host` | `… \|> from json T`, then `r.host` |
| `^cmd \| complete \| get exit_code` | `cmd \| complete`, then `.exitCode` |
| `$"(…)"` | `$"{…}"` |

```weir
ls |> Seq.where (fun f -> f.size > 1KiB) |> Seq.length |> print
```

**Where the two part company: when the check happens.** Nushell
parses and type-checks before running: `"s" + 5` is a parse error even
in a branch that never runs, which is more than most shells do. But
three things are left to run time:

| | Nushell | weir |
|---|---|---|
| external commands | looked up when execution reaches them: `print "before"; frobnicate` prints `before`, then errors | every name resolved before line one, untaken branches included; the same file is refused with nothing printed. `weir check --can` lists every command the script could run |
| parameter types | advisory: `def greet [name: string]` accepts `greet 5` | checked |
| data shapes | `from json` gives a dynamic record; a missing field is a run-time `column_not_found` at the line that reads it | `from json T`, `Args.load T` and `yaml schema=` name the shape; a missing field, unknown flag or misspelled manifest key is a check error with a did-you-mean |

**The trade, honestly:** nu is an interactive shell first, with a REPL
you live in, a plugin system and a large library of structured
commands. weir isn't trying to be that; its REPL is for trying out
weir code. What weir adds is the up-front check. When a nu one-liner
grows into a script, it fails at the line that breaks; the weir
version fails when you check it, before any side effect. If you want a
shell, use nu. If you want the script it turned into, checked as a
whole, use weir.

## Coming from Python

Start with what a Python script can't do. First, the whole weir file
is checked before the first line runs, including that every command
you call exists. (`weir check` only warns about a missing command, so
you can keep editing scripts for tools you haven't installed; running
the script refuses before doing anything.) Second,
`subprocess.run("… " + arg, shell=True)` has no equivalent, and can't
have one: arguments are data, a splice is one argument, and no shell
ever re-parses your command line.

| Python | weir |
|---|---|
| `subprocess.run(["git", "add", f])` | `git add $f` |
| `f"{n} files"` | `$"{n} files"` |
| `with tempfile.TemporaryDirectory() as d:` | `within tmp d` + an indented block |
| `os.environ["PORT"]` | `$PORT` (raises when unset); `os.environ.get("PORT")` is `Env.tryGet "PORT"`, an `Option`, and `.get("PORT", "8080")` is `Env.getOr "PORT" "8080"`. For typed settings, `Env.load Config` (one error reports every bad field) |
| `argparse` | `Args.load Cli`; the flags come from a record you declare |
| `json.loads(...)` → dict soup | `\|> from json T` → your declared record |
| `csv.DictReader` / `csv.DictWriter` | `\|> from csv Row` → your declared record / `rows \|> to csv` |
| `requests.post(url, json=payload)` | `Http.send { Http.post u with body = Json payload }` |
| `-7 % 3 == 2` (floored) | `-7 % 3 == -1` (truncated, as in F#, .NET and C) |

With `Http.send`, the response status is data you inspect, auth can be
a `Secret`, and the body is sent byte for byte. weir's `%` takes the
sign of the left operand; it agrees with Python whenever both operands
are positive.

```weir
type Cfg = { name: string; port: int }
let text = """{ "name": "api", "port": 8080 }"""
let cfg = [text] |> from json Cfg
print $"{cfg.name}:{cfg.port}"
```

**The one thing that will catch you out:** indentation matters, but
differently. No `:` opens a block; a block is the lines indented under
the line that starts it. A statement starts at column 0 and runs until
the next line at column 0, and blank lines inside a statement don't
end it. In practice: an `if` body is just indented lines, and the next
line back at column 0 is the next statement.

Python's `with` is weir's `within`, and it covers more than files.
`within tmp d` creates a fresh directory and removes it however the
block exits, errors included. `within cd` and `within env` scope the
working directory and the child processes' environment the same way.

```weir
within tmp d
    ["data"] |> File.write $"{d}/f.txt"
    let back = File.read $"{d}/f.txt"
    print (back |> Seq.head)
```

**Not here, and what to write instead:**

- `while`. `retry attempts=… interval=…` and `poll timeout=… interval=…`
  are the bounded loops, `repeat interval=…` is the `while True:` that
  stops cleanly on Ctrl+C or SIGTERM, `for x in xs do` runs an effect
  per item, and transformations are pipelines.
- Classes. Use records and functions, and `{ r with F = v }` instead of
  changing attributes.
- Exceptions and `try/except`. `fail` stops the script. Turn an
  expression that may fail into data with `|> try` (an Option) or
  `|> try result` (`Ok`/`Error`), and a command with `| complete`.
- Dicts. `Map<K, V>` is for keys that are data (JSON objects keyed
  by ID, counters): `Map.ofPairs`/`get`/`tryGet`/`pairs`, any key with
  equality (not `float`), and `from json Map<string, T>` to read one —
  JSON keys are strings. When you know the keys while writing the
  script, declare a record instead.
- `os.path`/`pathlib`. `Path.*` functions work on plain strings, using
  the platform's own path rules (`Path.combine`, `Path.stem`,
  `Path.glob`).

## Coming from TypeScript / Node scripting (zx, execa, bun $)

zx also calls itself "a real language for shell scripts", so the
differences are easy to see. There are two. weir checks the whole file
before running a line: types, fields, match coverage, and whether the
commands exist. zx finds a misspelled binary only when it reaches that
`await`, halfway through the deploy. And there's no runtime to
install: one native binary, millisecond startup, no `node_modules`,
no `package.json`.

| zx / Node | weir |
|---|---|
| ``await $`git status` `` | `git status` |
| ``$`git add ${file}` `` (zx escapes) | `git add $file`; always one argument, nothing to escape |
| `$.nothrow` / `.exitCode` | `cmd \| complete` / `cmd \| exitCode` |
| `await Promise.all(xs.map(f))` / `p-map` | `xs \|> Seq.pmap f` |
| `await Promise.any(xs.map(f))` | `xs \|> Seq.pfirst f` |
| `globby`, `fs/promises` | `Path.glob`, `File.*` / `Dir.*` |
| `zod` schema `.parse(...)` at runtime | `from json T` and vendored JSON schemas, checked before the script runs |
| `await fetch(url).then(r => r.json())` | `Http.get u \|> Http.expect \|> from json T` (raises on an error status); for the status as data, use `Http.send` |

`Seq.pmap` runs a bounded number of calls at once (`Seq.pmapWith n`
sets the limit) and returns results in input order; if calls fail, you
get the first failure in input order. `Seq.pfirst` returns the first
call to succeed. The rest are stopped (their process trees killed,
their requests cut, each halted at its next step) and their failures
ignored; nothing they do lands after `pfirst` returns.
`Seq.pfirstWith n` sets the limit.

```weir
let target = "seed.txt"
git add $target
[1; 2; 3] |> Seq.pmap (fun n -> n * n) |> Seq.map show |> print
```

**The one thing that will catch you out:** the habit of gluing values
into template literals. In zx, `--file=${f}` interpolates into the
command string. In weir a splice is a whole argument, and gluing one
into the middle of a word is an error. Write `--file $f`, or build the
word first: `$"--file={f}"`.

```weir-error
// the zx habit: a mid-word splice is a hard error, not an escape
let f = "seed.txt"
echo --file=$f
```

**Not here, and what to write instead:**

- `async`/`await`. None, and none needed: I/O is synchronous from the
  script's point of view, and parallelism is `Seq.pmap`/`piter`. A task
  that truly needs async has outgrown a shell script.
- `try/catch`. End an expression with `|> try` (an Option) or
  `|> try result` (`Ok`/`Error`); for commands use the exit-code forms,
  and `| orFail "msg"` is the one-line assert.
- npm dependencies. `import "./lib/x.weir"` shares code between
  scripts; external tools stay external tools.

## Coming from Make

Start with what weir doesn't have. Make is a dependency graph with
rules for what's out of date; weir is a script. There's no
`target: prereq`, no timestamp comparison, no skipping work that's up
to date, so if that's what you're after, it isn't here. What you get
instead: real types, errors before any side effect, and none of the
recipe quirks: no tabs-versus-spaces, no new shell per line, no `$$`
escaping, no `.PHONY`.

| Make | weir |
|---|---|
| `$(VAR)` | `$var` |
| `$(shell git rev-parse HEAD)` | `let sha = git rev-parse HEAD \| line` |
| `$@`, `$<` automatic variables | ordinary named bindings (and see the false friend below) |
| `VAR = …` vs `VAR := …` | each `let` is evaluated once, in order, so there's no difference to make |
| `.PHONY: deploy` | not needed: a weir file is a script, not a set of targets |

```weir
let sha = git rev-parse --short HEAD | line
print $"building {sha}"
```

**The one thing that will catch you out:** in Make, every recipe line
runs in its own shell, so a `cd` on one line is gone on the next. A
weir file is one program: a `cd` lasts until you scope it
(`within cd "dir"` changes back when the block ends). And `$@` is a
true false friend: in Make it's the target, in weir it spreads a list
into arguments (`$@xs` passes one argument per element).

**Not here, and what to write instead:** targets ordered by
dependency. Keep the graph in Make (or a task runner) and call weir
from the recipe; the next section covers that.

## Coming from Just / Task / npm-scripts

Task runners are thin wrappers around shell strings, and weir is a
language you'd write the recipe body in. So it isn't weir versus just:
weir replaces the shell inside the recipe, and a `justfile` whose
recipe line is `weir deploy.weir --env prod` is a perfectly good end
state.

What weir adds inside a recipe: the whole script is checked before
anything runs; the script's own flags are declared, typed, and get a
generated `--help`; and arguments stay intact from start to finish.

```weir
type Cli = {
    [<Default "dev">]
    /// target environment
    env: string
}
let cli = Args.load Cli
print $"deploying to {cli.env}"
```

**What weir does not do:** task discovery, `--list`, ordering tasks by
their dependencies, a self-documenting menu. Those stay the runner's
job. This section is short on purpose: the two tools overlap little
and work well together.

## Coming from Ruby

A pleasant surprise first: weir's row polymorphism is the nearest
thing to duck typing, but static. `Seq.map _.name` works on any record
that has a `name` field, and it's checked before the script runs.

| Ruby | weir |
|---|---|
| `` `git status` ``, `%x{git status}` | `$(git status)`, a `seq<string>` of lines |
| `system("git", "add", f)` | `git add $f` |
| `Dir.glob("**/*.rb")` | `Path.glob "**/*.rb"` |
| `xs.map { \|x\| x.strip }` | `xs \|> Seq.map Str.trim` |
| `OptionParser` | `Args.load Cli` |

```weir
$(git log --oneline -1) |> Seq.map Str.toUpper |> print
```

**The one thing that will catch you out:** there are no trailing
blocks. A lambda is an ordinary argument in parentheses:
`xs.each { |x| … }` becomes `xs |> Seq.iter (fun x -> …)`. For a
multi-line body, end the line with `(fun x ->`, put the body in an
indented block below, and close it with `)`. The block-passing feel
survives in `retry`, `poll` and `within`, which each take an indented
block directly.

**Not here, and what to write instead:**

- Monkey-patching, `method_missing`, classes. Use records, functions,
  and the built-in modules (which you can't extend).
- `begin/rescue/ensure`. `within` scopes clean up when an error is
  raised too; turn a step that may fail into data with `| complete`.
- `rake`. See the task-runner section above.

## Coming from Perl

Your regex habits carry over well. weir's `Regex` pattern matches and
extracts in a single match arm. The pattern is compiled at check time,
so an invalid regex is a check error, and the number of names you bind
must match the number of capture groups.

| Perl | weir |
|---|---|
| `if (/pat/)` on `$_` | `if s \|> Str.isMatch @"pat"` (no `$_`; you always name the value) |
| `($k) = $l =~ m/(\w+)=/` | `match l with \| Regex @"(\w+)=" k -> …` |
| `s/old/new/` (literal) | `Str.replace "old" "new" s` (literal text) |
| `s/o+/0/g` (regex) | `Str.rreplace @"o+" "0" s` |
| `qx/git status/`, backticks | `$(git status)` |
| `@ARGV` | `Self.args`, or `Args.load Cli` for typed flags |

```weir
let ver = match "release v42 ready" with | Regex @"v(\d+)" n -> n | _ -> "0"
print $"version {ver}"
```

`Str.rmatch` returns an `Option`, and `Str.rmatchAll` returns every
match (lazily; no matches gives an empty seq). The inline flags `(?s)`
and `(?m)` turn on DOTALL and MULTILINE. **A named group `(?<name>…)` (or
Python's `(?P<name>…)`) is a group like any other**: it is read by its
position, counted by opening paren, and its name is only a label. The
binder is what names a capture (`Regex @"(\w+)=(\d+)" (k, v)`), and
nothing refers to a group by name: `\k<name>` and `${name}` are
errors. Lookbehind (`(?<=`, `(?<!`) works.

**The one thing that will catch you out:** sigils. In Perl, `$`/`@`/`%`
mark what kind of variable you have. In weir, `$` splices a value into
a command line or a string, and ordinary variables have no sigil at
all. `use strict` is always on, with no name.

```weir-error
// a Regex pattern must be a raw string (@"a\+") — an ordinary string
// is rejected here, which is what makes the double-escape footgun
// unrepresentable rather than merely avoidable
let m = match "a+b" with | Regex "a\\+" () -> "hit" | _ -> "miss"
print m
```

**Not here, and what to write instead:**

- Implicit `$_`. Name the value; `_.field` and `_[0]` are the short
  forms for "the piped value's field / first element".
- `tr///`. Pipe through `tr`. (Regex `s///` is `Str.rreplace`, in the
  table above.)
- `local` and dynamic scope. Bindings are lexical; `within env` sets
  environment variables for child processes within a block.

## The false friends, collected

The most useful rows on this page: the same spelling with a different
meaning.

| glyph | there | here |
|---|---|---|
| `$@` | Make: the target; bash: all args | spreads a list into arguments: `$@xs` passes one per element |
| `$x` | Perl/PowerShell: a variable (sigil for its kind / property access) | a splice: one argument, or a hole in a string |
| `` `${f}` `` | zx: interpolation, escaped for you | gluing a splice into a word is an error; a splice is a whole argument |
| `$()` | bash: capture as one string, trailing newlines stripped | capture as `seq<string>`, one element per line |
| `=` | F#: equality | binding only; equality is `==` |
| `\|` | F#: not a pipe (`\|>` is) | sends text to or from an external program; `\|>` is still the function pipe |
| `!` | bash: history / negation | not used: negation is `not`, and a command runs just by being written as a statement |
| `//` | C-family: always a comment | a comment only at line start or after whitespace; a standalone `//` argument needs quotes |

With `|` and `|>`, what's on the right decides which one you need. A
`//` inside a word, as in `http://a`, stays plain text.

## What nobody arrives knowing

Everything above is a translation. These are the things no other
language prepares you for, each with what it costs you.

- **The whole file is checked before anything runs**: types, match
  coverage, discarded values, and whether the commands exist. A broken
  script is refused before its first line, so it never dies halfway
  through its side effects.\
  *Cost:* you can't run the working half of a broken script, and a
  missing tool blocks the run entirely (`weir check` only warns, so you
  can keep editing).
- **One splice, one argument.** `$x` is one argument, `$@xs` one per
  element, and nothing is ever re-split, so shell injection can't be
  written at all. Splices into `yaml` blocks go in as typed values,
  never as text, so YAML injection can't happen either.\
  *Cost:* a standalone `//` argument reads as a comment (quote it), and
  gluing a splice into a word (`--file=$f`) is refused; build the word
  explicitly.
- **Name lookup decides between command and expression.** A bare name
  at the start of a line is a command if it names one, an expression
  otherwise. Your bindings win over PATH; `^ls` forces the external
  program. No syntax marks the difference, but the editor colors the
  first word of each line to show which you got.\
  *Cost:* adding a binding with a command's name changes what a later
  line means.

```weir
let rows = ls |> Seq.length
print $"typed rows: {rows}"
^ls -a
```

- **`within` scopes**, in a language with no `defer`, no `try/finally`
  and no `IDisposable`. Six kinds (`tmp`, `cd`, `env`, `lock`, `proc`,
  `serve`), plus a bare `within` with `always` for your own cleanup.
  `within proc` replaces a backgrounded `&`: when the block ends, its
  process tree is killed and reaped. `within lock` replaces `flock`.
  Cleanup runs on normal exit, `fail`, `exit n`, SIGINT and SIGTERM.
  Only `kill -9` escapes it, since nothing can catch that (a
  `within lock` still frees: the kernel drops the lock).\
  *Cost:* the tree is killed with SIGKILL, children included, so a
  scoped child's own SIGTERM handler never runs. A process that must
  flush on shutdown should be a daemon, not a `within proc`.
- **`yaml` blocks** are literals checked like code. A structural error
  is a check error. Values YAML would misread are quoted when
  rendered, so `"no"` stays a string instead of becoming `false` (the
  "Norway problem"). `yaml schema=<name>` validates against a vendored
  JSON schema at check time.\
  *Cost:* only a subset of YAML is supported (anchors and populated
  flow collections are rejected; empty `{}` and `[]` are read).
  Splices are checked by type only (a string spliced where the schema
  has a `pattern` or `enum` isn't checked against it), and content
  generated with `for` isn't checked structurally.
- **External contracts.** `weir schema add <url> --as <name>` saves a
  schema into your project, version locked. It constrains what the
  checker accepts and does nothing at run time: an F# type provider
  that runs no code and never changes underneath you.\
  *Cost:* keeping the saved copies current is up to you, and
  validation only reaches what the checker can see.
- **Where a command's output goes depends on the reifier.**

  | reifier | output |
  |---|---|
  | `complete` | captured into the record |
  | `orFail`, `exitCode` | streams to your terminal: you get the status, the output is for a person |
  | `succeeds` | discarded: the true/false is the whole answer |

  *Cost:* `succeeds` means exactly `exitCode == 0` (grep's "no match"
  is false; use `complete` when exit codes carry meaning). `complete`
  holds the output in memory (about twice the text's size; past ~2 GiB
  a capture is an error), so stream huge outputs instead.
- **Floats are finite-only.** A calculation that would give NaN or
  Infinity raises, so floats always sort consistently and `show` never
  prints a special value.\
  *Cost:* `1.0 / 0.0` is a run-time error, code that used NaN as a
  "missing" marker must use `Option`.
- **Time is stored as integers.** A `Duration` is whole milliseconds;
  decimals appear only when parsing and printing (`show 90500ms` is
  `"1m30.5s"`).\
  *Cost:* a literal uses one unit (`2.5s` and `1m30s` are errors that
  show the right spelling; parse compound text with `Duration.parse`).
  A `Duration` field goes into JSON only once you pick its encoding
  (`[<Millis>]` or `[<Seconds>]`) or convert it with
  `Duration.toMillis`.
- **The REPL init file** looks like a shell rc file, but it's checked
  before it runs. `~/.config/weir/init.weir` loads before the first
  prompt. It starts with `#init` and holds only declarations
  (`let`/`type`, for example prompt helpers; no commands run at
  startup), `#alias` lines for command aliases, and one
  `#session { … }` block for what a declaration can't express (`cwd`,
  `env`, `logLevel`, `echoCap`, `prompt`, `continuationPrompt`). It is not a login shell: there's no job control.\
  *Cost:* loading is all-or-nothing. An error shows with its location
  and the REPL starts with *none* of the file loaded (safe, since
  nothing in it runs while loading). A helper you rely on is missing,
  with the error reported, rather than half-loaded.
- **The docs run.** Every complete example on this page, in the GUIDE,
  the FAQ, the reference pages and the skill file runs against the
  release binary in CI, and each one shown as an error must fail, so a
  stale example fails the build. Fragments that need a service or the
  program around them are not run. That's why examples lean on `git`
  and `sh`: they must run in a bare CI container.

If a section above sent you looking for more: [GUIDE.md](GUIDE.md)
teaches the language, [the reference](reference/lexical.md) describes
it precisely, and
[tests/fidelity/divergences.md](../tests/fidelity/divergences.md)
lists every difference from F#, each checked against the real F#
compiler.
