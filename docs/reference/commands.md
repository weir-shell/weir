# Commands

## How a line decides

The first word of a statement decides how the line is read. If it is
a name bound in scope (or a builtin), the line is an expression — an
ordinary function application. If it is an unbound bare word, weir
runs the external program of that name, resolved against PATH before
anything runs. Builtins take precedence over PATH, and `^ls` forces
the real program. Inside a function body, its parameters also take
precedence over PATH:

```weir
let greet name = print $"hi {name}"
greet "io"
echo hi io
```

`Path.which name` answers which file a command name would run: `Some`
its full path, or `None` when nothing on PATH has that name. It looks
the name up exactly as running it would, so inside `within env
PATH=…` it searches that PATH (and PATHEXT on Windows):

```weir
match Path.which "git" with
| Some p -> print $"git is {p}"
| None -> print "git is not installed"
```

The lookup is the one a command's start makes. PATH's directories are
tried in order, a relative one read from the working directory the
command starts in — after a `cd`, that directory — and the first file
that can run is the program: on Linux and macOS a file with no execute
bit is passed over. Nothing outside PATH is tried, so a program in the
working directory runs as `./tool`, never as `tool`. The command starts
by the path found, and that path is the name the program sees for
itself (`$0`, `argv[0]`).

`Path.has name` is the same lookup as a bool. A script that uses
whichever tool the machine has tests for it in the statement that
runs it: a command whose name that statement passes to `Path.has` or
`Path.which` as a literal is not resolved before the run, so the
script starts on a machine without it.

```weir
if Path.has "apt-get" then
    apt-get --version
else if Path.has "brew" then
    brew --version
else
    print "no package manager found"
```

The test and the command have to be in one statement: a test kept in
a binding (`let hasApt = Path.has "apt-get"`) excuses nothing, and
neither does a name that is not a literal. Every other command is
still resolved before anything runs.

## Argv

On a command line every word is passed as written: nothing splits or
concatenates, and the only expansion is a leading `~` (below). A spliced value becomes exactly one argv word.
Pieces written next to each other are an error rather than being
glued together:

```weir-error
let root = "build"
rm -rf $root/* // argv words do not concatenate — write $"{root}/*"
```

One piece does join: a quoted literal that ends a plain word.
`--format='%h %s'` is the one argument `--format=%h %s`, as it is in
a shell, so a pasted `-o jsonpath='{.items[0]}'` runs as written.
Nothing inside single quotes is read. A double-quoted literal joins
the same way (`--name="a b"` is `--name=a b`, with the string's usual
escapes) unless it holds a `$` or a backtick: a shell would expand
those and weir would pass them as written, so `--flag="$v"` is an
error that shows both repairs. An interpolated string never joins;
write the whole word as one, `$"--flag={v}"`.

```weir
printf '%s\n' --format='%h %s' key='' --name="a b" // three arguments: --format=%h %s, key=, --name=a b
```

```weir-error
echo --flag="$HOME/x" // a shell would expand this; weir would not
```

A command line continues onto indented lines, like every other
statement. There is no `\` line continuation:

```weir
printf "%s %s\n" first
    second
```

What command lines don't do:

| bash | weir |
|---|---|
| `\` escapes | an error showing the fix: `\;` is `";"`, a literal backslash is `"\\"`, `\ls` is `^ls` |
| glob expansion | `Path.glob` |
| `$var` | splice a weir binding |
| `$VAR` | the environment variable (first letter uppercase); raises when unset |
| `&&` | two statements, or [`\| and` / `\| or`](#chaining) |
| `>` / `>>` redirects | the same, for standard output: [`cmd > path` / `cmd >> path`](#bytes-and-the-redirect). Nothing else redirects: `2>`, `&>` and `<` are not weir. A weir value goes to a file with `File.write` / `File.append` |

The shell's other operators are check errors when written unquoted, so
a line never runs meaning something else than it reads: `&&` and `||`,
a trailing `&`, `2>`, `2>&1`, `&>`, `<`, and a redirect glued to its
file (`>out.txt`). Each error names the weir spelling. Quoted, any of
them is an ordinary argument (`grep -E "a&&b"`, `find . -name ">*"`).

The one expansion is `~`, written in the line itself. An unquoted word that is `~`
or starts with `~/` is your home directory, resolved when the line
runs: `cat ~/.bashrc`, `~/bin/tool`, `cd ~`. Quoted `"~/x"`,
interpolations and spliced values stay literal (weir never re-reads
data as syntax). `~user` is not expanded.

In an expression, `$HOME` is the variable itself (`File.read
$"{$HOME}/.bashrc"`); `Path.home ()` is the same path with the
platform's lookup as a fallback when `HOME` is unset. For the XDG directories there are `Path.configHome`,
`Path.stateHome` and `Path.cacheHome`, each `unit -> string`. On
POSIX they read `$XDG_*` with the usual fallbacks (`~/.config`); on
Windows, `%APPDATA%`/`%LOCALAPPDATA%`.

`cd dir` changes the session's directory (relative to the current one;
`cd` alone goes home) and returns the absolute path; as a statement in a
script it prints nothing. `pwd` is the
current directory as a `string`, read when used.

If one command's arguments and environment exceed the OS limit
(Linux's argument-list limit), it fails with an error giving their
size. Pass big data on stdin (`xs | cmd`) or through a file.

When you need bash behaviour, run bash: `sh -c "the line"`. Inside
that quoted string, `$w` is a shell variable, not a weir binding — to
pass a weir value, interpolate it (`sh -c $"echo {w}"`).

## Splices

`$name` splices a binding, `(expr)` splices an expression, and `$@xs`
splats a seq, so N elements become N words:

```weir
let marker = "ref"
echo tagged $marker (40 + 2)
echo files: $@(["a.txt"; "b.txt"])
```

`$*xs` is the one-word twin of `$@xs`: the elements of a `seq<string>`
joined with a line break, as one argument. An empty seq is one empty
argument. For any other separator, splice the expression:
`(xs |> Str.join ", ")`.

```weir
let todo = ["buy milk"; "call home"]
echo --body $*todo
```

A splice can read a record field path: `$cli.tag`, `$cli.out.dir`,
`$@cli.files`, or a dynamic head `^$cli.bin`. It is still one word (one
program, for a head). Only an identifier extends the path, so `$x.`
and `$x/y` are refused as glued words, and bash's `$f.bak` on a string
is an error suggesting `$"{f}.bak"`.

```weir
type Cli = { tag: string; bin: string }
let cli = { tag = "v1"; bin = "echo" }
^$cli.bin release $cli.tag
```

Typed values don't convert to argv implicitly: splicing a `Duration` is
an error suggesting `Duration.toMillis d` or `show d`. A `Secret` does
splice, in the clear, since that's what it's for; interpolation and
serialization refuse it.

## Pipes

The operator depends on what is on the right: `|` feeds a program,
`|>` applies a function. Using the wrong one is an error that names
the right one:

```weir
git ls-files | sort | head -1
git ls-files |> Seq.length |> show |> print
```

A value on the left of `|` becomes the program's stdin:

```weir
["b"; "a"] | sort
```

## Streaming, capture, and the markers

A command as a statement streams its output. With `let` in front, the
output is captured as a `seq<string>`, one element per line, and
nothing streams. A bare command works in any block and any `match`
case, so most command lines need no marker:

```weir
let files = git ls-files
print $"{files |> Seq.length} tracked"

if 2 > 1 then
    git status --porcelain
    print ($(git rev-parse HEAD | line)[..6])
```

`$(...)` captures a command chain inside an expression, where a bare
command can't go: an interpolation hole, a record, a splice (as
above).

A command line runs to the end of the line. One command per line: an
unquoted `;` there is a check error, and a quoted `";"` is an
ordinary argument.

A capture holds the whole output in memory and stops with an error
past about 2 GiB. Stream bigger output instead: iterate its lines, or
`File.write` them and read back what you need. `| succeeds` keeps no
output, so that limit does not apply to it.

A captured command writes to a pipe, so a tool that colours only at a
terminal goes plain. Ask it through its own convention, in the
capture's environment: `let c = Env.ofPairs [("FORCE_COLOR", "1")]`,
then `$c(tool | complete)`.

### Environment

Variables for one command go before it, as in bash: `EDITOR=nano git
commit`. Each pipeline stage takes its own. After the program name,
`CC=gcc` is an ordinary argument.

An overlay bound to `e` applies to a block with `within env e` and to
a capture with `$e(...)`. It combines with a prefix; where both set a
name, the prefix wins.

### Choosing a program

There is no `!` negation; use `not`. To pick between two known tools,
branch on the whole command line. When the program is a runtime value,
use a dynamic head.

## Dynamic heads

`^$name` runs the program named by a string: the force-external `^`
applied to a runtime value. The value is one program name, never
re-parsed. Spaces in it are part of the name; nothing is globbed or
split. Arguments after it splice as usual. Use it for plugins or
callbacks without `sh -c`:

```weir
let tool = "printf"
^$tool dyn-head-ok
```

A string-typed capture works directly as a head (`^$(… | line)`). A
seq-typed value is refused, because one program has to be chosen and
weir never picks a line for you:

```weir-error
^$(git branch) status // which line is the program? bind and pick first
```

The program is looked up when the line runs:

- `weir check` reports no command-not-found for it.
- A missing program is a run-time error at the line, naming the value.
- `weir check --can` reports the head as not statically known;
  `--strict` treats it like other opaque sites.

Reifiers, pipes, captures and env overlays work as with a literal
head: `^$tool build | complete` gives the computed program's exit.

A literal path head that doesn't exist yet (`./gen.sh`) is a
command-not-found warning at check time and an error at run time,
before anything runs. If the script creates the file itself, use a
value: `let tool = "./gen.sh"`, then `^$tool`.

<!-- the section's earlier name; kept so published #exit-codes links land here -->
<a id="exit-codes"></a>

## Reifiers and chaining

A failing command raises when its output is read. A **reifier**, a `|`
stage after the command, turns the run into a value instead. The
output is captured when the value contains it, streams when you only
get the exit status, and is discarded by `succeeds`:

| form | output | result |
|---|---|---|
| `cmd \| succeeds` | silent | `bool` — `exitCode == 0`, exactly |
| `cmd \| complete` | captured | `{ ok; exitCode; stdout; stderr; elapsed }` — `ok` is `exitCode == 0`, exactly; `elapsed` is the run's `Duration` |
| `cmd \| orFail "msg"` | streams | unit; raises `msg (exit N)` on nonzero |
| `cmd \| exitCode` | streams | the code as `int`; never raises |
| `cmd \| line` | captured | the one trimmed stdout line, a `string`; raises on nonzero or 0-or-2+ lines |
| `cmd \| text` | captured | the whole stdout as one `string`, trailing blank lines dropped; raises on nonzero |
| `cmd \| bytes` | captured | the whole stdout as `Bytes`, undecoded; raises on nonzero |
| `cmd > path` | to the file | unit; the file holds stdout byte for byte (`>> path` adds to it); raises on nonzero |
| `cmd \| exec` | the child's | never returns — the command replaces the weir process |

```weir
let r = sh -c "echo out; exit 3" | complete
print $"exit {r.exitCode}, said {r.stdout |> Seq.head}"
if r.ok then print "clean" else print "a tool whose nonzero codes mean something reads the code"
```

`elapsed` is the time from starting the command (or chain) to its exit
with the output captured, in whole milliseconds on a monotonic clock.
`to json` and `to yaml` write it as integer milliseconds.

Only `| complete` makes a `Completed`. A record literal or `{ r with …
}` of one is a check error naming where the value comes from. Same for
every record only weir fills in: `FileRow` (from `ls`, `Dir.entries`,
`File.stat`), `HttpResponse` (from `Http.send`), `HttpStream` (from
`Http.stream`), `Raised` (from `|> try located`), `FileChunk` and
`FileLine` (from `File.readFrom`) and `PromptStatus` (the REPL's
prompt function). A `RaisedAt`, the place inside a `Raised`, is an
ordinary record you can also write: `{ file = "a.weir"; line = 3;
col = 7 }`. Functions over their fields are
row-typed, so a test passes an anonymous record with just the fields
read:

```weir
let codeOf { exitCode = c } = c
print (codeOf {| exitCode = 3 |})
```

```weir-error
let r = { exitCode = 3; stdout = []; stderr = [] }
print (show r.exitCode)
```

A reifier can follow a whole chain, `a | b | c | line`:

- The exit code is the leftmost failing stage's (where the problem
  began), or 0.
- `complete` holds the last stage's stdout and every stage's stderr,
  in stage order.
- When a later stage stops reading early (`git log | head -1`), the
  earlier one is told to stop, and its exit isn't a failure.
- `exec` needs a single command; a pipeline can't replace the process.
  Use `sh -c "a | b" | exec`.

```weir
let newest = sh -c "printf 'b\na\n'" | sort | head -1 | line
print newest
```

`exitCode` bound with `let` is the exit code. Inside `$(…)`, or as a
statement whose result nothing reads, it is an error that explains
what to do:

```weir-error
sh -c "exit 3" | exitCode // a bare statement discards the code — bind or match it
```

### `line`, `text`, `bytes`, the redirect and `exec`

The last five rows aren't about the exit code:

- `cmd | line` — the single stdout line, trimmed, as a `string`. It
  raises on a nonzero exit, or if there are no lines or more than one:
  `let sha = git rev-parse HEAD | line`.
- `cmd | text` — all of stdout as one `string`, with trailing blank
  lines dropped, like bash's `$(…)`. It raises on a nonzero exit:
  `let notes = git log -1 --format=%B | text`.
- `cmd | bytes` — all of stdout as `Bytes`, exactly as written: no
  decoding, no line split, no dropped newline. It raises on a nonzero
  exit: `let key = openssl rand 32 | bytes`.
- `cmd > path` — the last program's stdout goes to the file, as
  a shell's `>`. It is a statement, not a value. See below.
- `cmd | exec` — replaces the weir process with the command (`execve`;
  on Windows weir runs it, waits, and exits with its code). See below.

All five accept an env overlay (`$e(cmd | line)`), and all but `exec`
accept piped input (`xs | grep foo | line`).

#### `bytes` and the redirect

`bytes` holds the output in memory, under the capture cap, so it
suits a small binary or encoding-sensitive result
(`curl -s $url | bytes |> Bytes.sha256`). A large output belongs in a
file: `cmd > path` creates or replaces the file and the program
writes into it directly, so the bytes land exactly as produced, at
any size, with nothing decoded or split into lines
(`curl -s $url | gunzip > "data.bin"`,
`tar c src | gzip > "src.tgz"`). `>> path` adds to the
file. The path is one word, like any argument: bare (`out.txt`),
quoted, a splice (`$path`), a `$"…"` or a parenthesized expression.
The redirect ends the line and belongs to the last command of a
pipeline; a literal `>` argument is quoted (`">"`). It raises on a
nonzero exit, with the
file holding what was written, and is refused inside `plan`. A weir
value goes to a file with `|> File.write` (lines), `File.writeText` (a
string exactly as it is) or `File.writeBytes`; the redirect is for a
command's bytes.

```weir
within tmp d
    printf "a\\0b" > $"{d}/raw.bin"
    printf "c" >> $"{d}/raw.bin"
    print (File.readBytes $"{d}/raw.bin" |> Bytes.toHex)
    sh -c "printf 'x\ny\n'" | tr a-z A-Z > $"{d}/up.txt"
    File.read $"{d}/up.txt" |> Seq.iter print
    let raw = printf "ab" | bytes
    print (Bytes.toHex raw)
```

```weir-error
// the redirect needs its file
echo hi >
print "unreached"
```

#### `exec`

The command keeps weir's pid, so as a container entrypoint it gets
signals directly. It never returns, so it can stand alone as a
statement. It starts in the session's current directory (a `cd`
before it counts).

It is refused:

- with piped input
- inside `plan`
- inside any `within` block (`tmp`, `proc`, `lock`, `serve`, `cd`,
  `env`, bare `within … always`), at check time: the replaced process
  would skip the cleanup. Close the scope first.
- in a function that execs, called from a scope, an `always` cleanup
  or a parallel arm (`pfor`, `Seq.pmap`, `piter`, `pfirst`); the check
  follows calls.

A helper the check can't see (passed as an argument, or imported) is
refused when it runs, with `'exec' while a scope is open (a within or
always block) is refused` or `'exec' inside a parallel arm (pfor,
Seq.pmap, Seq.piter, Seq.pfirst) is refused`.

If the exec itself fails (command not found), its env prefix and
directory are undone and the script carries on as before.

### Chaining

- `cmd | and next` is bash's `&&`: `next` runs only if `cmd`
  succeeded. If `cmd` fails, that's an error and the script stops.
- `cmd | or next` is `||`: `next` runs only if `cmd` failed. The
  failure picks the branch instead of raising.

Both stream and return unit. The right side is a whole command line,
so a builtin like `cd` works there:

```weir
sh -c "exit 1" | or echo "fell back"
echo built | and echo linked
```

- **One word per chain.** `a | and b | and c` and `a | or b | or c` are
  fine; `a | and b | or c` is an error. For "if a, then b, else c",
  write `if a | succeeds then b else c` (why mixing is refused:
  [coming from bash](../COMING-FROM.md#coming-from-bash--posix-sh)).
- **The left of `| or`** is an external command or a pipeline, which
  fails with its leftmost failing code. A builtin can't be there: it
  raises instead of returning an exit code.
- **No reifier at either end.** `a | and b | complete` would capture
  only `b`, and `a | succeeds | and b` has no exit left to branch on;
  capture on a separate line instead. `| exec` may end a chain, since
  it hands over.

```weir
if sh -c "exit 1" | succeeds then echo "took the then" else echo "took the else"
```

## Signatures

`weir check` looks up every command named literally in a script. A
declared signature (`#sig tool`, generated by `weir sig add`) extends
the check to the tool's flags. The details are on the
[tooling page](../tooling.md#command-signatures).
