# Boundaries: argv and env

Command-line arguments and environment variables load the same way:
declare a record, load it once, and use the typed values from then
on. Loading is strict and reports every problem at once, in a single
error, before anything after the load runs. What a script does above
its load has already happened, which is why the load
[comes first](#argsload).

## `Args.load`

Each field becomes a flag:

- the name in kebab case: `dryRun` → `--dry-run`
- a first-letter short flag when unambiguous (a letter or digit only:
  `__y` gets none)
- `bool` is true when the flag is present; `string`, `int` and the
  other scalars are required; `Option` makes a field optional
- an `Option` of a union whose cases carry nothing is a flag that
  takes one of the cases by name, in any letter case:
  `format: Option<Format>` reads `--format yaml` as `Some Yaml`, and
  `--help` lists the words (`<json|yaml|table>`). A wrong word names
  the choices. The built-in `LogLevel` works the same way
- the first line of the field's `///` doc is its `--help` text

```weir
type Cli = {
    [<Short "C">]
    /// clean the target first
    clean: bool

    port: Option<int>
}

let cli = Args.load Cli
print $"{cli.clean} {cli.port}"
```

`[<Short "c">]` sets a short flag (`"h"` is reserved for `--help`),
and `[<NoShort>]` removes one.

A flag's value is the next argument or is attached with `=`:
`--port 8080` and `--port=8080` are the same, and everything after the
first `=` is the value. A `bool` flag takes `=true` or `=false` and
nothing else. Short `bool` flags bundle, `-vq` for `-v -q`, and the
last letter may be a flag that takes the next argument as its value
(`-vp 8080`). A short flag's value is not attached: `-p8080` and
`-p=8080` are refused. The argument after a value flag is always its
value, so `--msg --port=1` gives `msg` the text `--port=1`.

These problems are all reported together:

- unknown flags (with a did-you-mean)
- unexpected arguments
- missing required flags
- unparseable values

`--help` prints the usage even when the rest of the command line is
invalid. A `///` doc on the record type is the program's description;
its first paragraph shows under the usage line. Empty sections are
left out, and `[flags]` shows in the usage line only when there are
flags.

A bad command line is the user's mistake, not the script's, so the
error looks like any tool's usage error: the script's name, one line
per problem, the help lines of the flags involved, and a pointer to
`--help`. No weir source location; exit code 2.

The word after an unknown flag is reported without its text, since the
flag may be a misspelled secret. That holds for every spelling (`-tok`,
`-xv`, and `--tok=…` hides its attached text) and after a subcommand
that takes no arguments. A known subcommand name after an unknown flag
is still read as the subcommand.

`weir deploy.weir --trget prod` gives:

```text
deploy.weir: unknown flag '--trget'. Did you mean '--target'?
deploy.weir: unexpected argument after '--trget'
deploy.weir: missing required flag '--target'
  -t, --target <string>       required — the environment to deploy to
run 'weir deploy.weir --help' for usage
```

The last line is the command as you ran it, so it pastes: the path as
given behind `weir`, or the path alone (`./deploy.weir --help`) when
the file is executable and starts with a `#!` line.

`try` still captures it, with this text as the message.

When the type being loaded holds a `Secret` anywhere (with
subcommands: in the shared flags or the chosen command's own record;
every command's, until one is chosen), a value in the wrong place may
be that secret, so no value is shown: a stray argument,
an unknown command and a value that does not read as its flag's type
print `<excerpt withheld: the type holds a Secret>` where the value
would be, and a refusal keeps only its head (`--port: not an int:
<excerpt withheld: …>`). An unknown flag is shown only when it is
within two edits of a flag's name, the case a did-you-mean answers;
otherwise it prints as `'--…'`, or as the flag's name it starts with
(`'--token***'` for `--token<value>`, the space left out). `Env.load`
follows the same rule for a variable's value.

Load the arguments first. A top-level statement above the first
top-level `Args.load` or `Env.load` that writes files, runs a command
or uses the network would still run on `--help` or a bad argument, so
`weir check` warns (`effect-before-args`). Reads, printing, function
definitions and a `within` whose body holds the load don't count.

To parse arguments by hand, `Args.flag` and `Args.value` scan the raw
`Self.args`.

### The operand

A record takes at most one operand: the field marked `[<Positional>]`.
It derives no flag and no short. Its type is its arity:

| Field type | Operands | Usage line |
|---|---|---|
| `T` | exactly one | `<dir>` |
| `Option<T>` | zero or one | `[<dir>]` |
| `seq<T>` | zero or more | `[<dir>...]` |

`T` is any type a flag's value can have, an enum written bare, or a
validated type; a `bool` is refused. `[<Default v>]` fills an absent
`T`.

```weir
type Cli = { [<Positional>] files: seq<string>; verbose: bool }
let cli = Args.load Cli
print $"{cli.files |> Seq.length} {cli.verbose}"
```

Flags are read on both sides of the operand. `--` is the only
terminator: everything after the first one is operand text, so
`tool.weir a -- -c --d` gives `["a"; "-c"; "--d"]`. Before it, an
argument that starts with `-` is always a flag, and the error for an
unknown one names `--`.

A missing operand, a surplus one and one that does not read as its
type join the same usage error as flag problems. A `Secret` operand is
never echoed.

With subcommands the operand belongs to a case's payload record. On
the record that holds the subcommand field it is a check error, since
a mistyped command would be read as the operand.

Two operands in an order (`cp src dst`) are not supported: name them
as flags.

## Subcommands

Declare subcommands as a union whose cases carry records. The first
argument picks the case, the rest are parsed as that case's flags,
and the checker makes sure your `match` covers every case. Flags
shared by all subcommands go once on a containing record, and may
appear before or after the subcommand name:

```weir-error
type CloneArgs = { remote: string; force: bool }
type Cmd = Clone of CloneArgs | Status
match Args.load Cmd with // no argv here: "missing command — one of:" and the commands
| Clone a -> print a.remote
| Status -> print "status"
```

A case's `///` doc (its first line) is shown beside the subcommand in
`--help`, and `tool clone --help` shows it as the subcommand's
description. A case without a doc falls back to its payload record's
doc:

```weir
let src = <<<
    type CloneArgs = { remote: string }

    /// A tiny git front end.
    type Cmd =
        /// copy a repository
        | Clone of CloneArgs
        /// show the working tree state
        | Status

    let cmd = Args.load Cmd
    print $"{cmd}"

src |> File.write "ref-help.weir"
weir ref-help.weir --help
```

prints

```text
usage: ref-help.weir <command> [flags]

A tiny git front end.

commands:
  clone    copy a repository
  status   show the working tree state
clone flags:
  -r, --remote <string>       required
```

## `Defaults`

`[<Default v>]` supplies a value when the flag is absent; the field
stays non-`Option`, and `--help` shows the default. On a bool,
`[<Default true>]` adds a `--no-x` flag to turn it off.
`[<Default false>]` is rejected on a bool, since a missing flag is
already false. The attribute takes literals only; for a computed
default, keep the field an `Option` and fill it in with one line of
code.

## `Env.load`

The same approach works for environment variables. Field names match
variable names exactly, with no case conversion (use
`[<Wire "NAME">]` for a name that is not a legal identifier).
`[<Default>]` fills in missing variables, and a `Secret` field is the
standard way to take in a token. Env bools are read from text
(`FLAG=false`), not from whether the variable is set. On Windows the
environment itself is case-insensitive, so a differently-cased name
resolves there and not on POSIX; that difference is the platform's.

When a variable has a fixed set of allowed values, declare it as a
union of cases without payloads. Matching is case-insensitive (env
values are usually uppercase), and an unknown value is an error that
lists the allowed ones with a did-you-mean:

```weir
type Level =
    | Debug
    | Info

type LogCfg = { REF_BOUND_LEVEL: Level }

["REF_BOUND_LEVEL=debug"] |> File.write "ref-bound.env"
let e = Env.fromFile "ref-bound.env"
within env e
    sh -c "echo level=$REF_BOUND_LEVEL"
print "declared sets beat stringly config"
```

One variable is `$NAME`, a `string` that raises when the variable is
unset (`let editor = $EDITOR`; the name's first letter is uppercase).
`Env.tryGet "NAME"` reads it as `Option<string>`, `Env.getOr "NAME" "d"`
with a default, and `Env.get "NAME"` is the sigil spelled out.
`Env.fromFile` reads a subset of dotenv (`KEY=VALUE`, quotes, `#`
comments; no `export` and no `$VAR` expansion). It reads the file once,
when it is called: the result is a snapshot, and a bad line is an error
at the call.

## What both refuse

Both refuse `Bytes` fields, and the error lists the field types they
take. Both parse `Instant` fields as ISO 8601. A `Secret` passed as a
flag is visible in `ps` output; weir does not hide argv.
