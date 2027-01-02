# Tooling

This page covers the tools around the language: the `weir` command,
command signatures, YAML schemas, remote modules, the `.weir/`
directory and configuration. Read it when you set up a project or a
CI pipeline; for the language itself, see the reference.
[Editors](editors.md) and [the REPL](repl.md) have their own pages.

## The CLI

weir is a single binary with a handful of subcommands (CI checks this
block matches `weir --help` exactly):

<!-- cli-usage-pin: ci/e2e.sh diffs this fence against `weir --help` -->
```text
usage: weir                                    the REPL
       weir <script> [args...]                 run a script
       weir --xtrace <script> [args...]        run it, each command shown on stderr
       weir -e <program>                       evaluate a program; the result is its last expression
       weir -r <program>                       the same, the result as print writes it: a string or a number bare, a seq of strings one per line

       weir check [--json] <script>...         diagnostics only (no evaluation)
       weir check --can [--strict] [--json] <script>  the static capability report
       weir fmt [--check] <script>...          canonical formatter
       weir test [paths...]                    run the *.test.weir files, one process each
       weir doc [<name>]                       the docs for a module, member, type or form; alone, the modules and the forms
       weir doc --find <text>                  search names and summaries
       weir doc --json <name>                  one name's docs as JSON
       weir skill                              the agent skill file (SKILL.md) this build was made with

       weir lsp                                language server (stdio)
       weir dap                                debug adapter (stdio), for an editor's debugger

       weir module add <src>//<file>@<ref> --as <name>  vendor a remote module, lock it
       weir module add <url> [--path <file>] --as <name>  the raw-URL form (--path: the URL is the root)
       weir module add <name>[@<tag>] [--as <name>]    an official library module (github.com/weir-shell/lib); no tag = latest
       weir module list | available [<name>] | update [<name>...] | remove <name>
       weir sig add [--global] <tool>          generate a command signature from the installed binary
       weir sig list | update [<tool>...] | remove <tool>
       weir schema add <url> --as <name>       fetch an external contract, lock it
       weir schema types <name>                generate weir types from a locked schema
       weir schema list | update [<name>...] | remove <name>
       weir lock list                          everything vendored, and what each was added as
       weir lock restore [--allow-private]     re-create vendored files from the lock
       weir lock verify [--probe-paths]        vendored files vs the lock

       weir --version                          the build stamp
```

### Running

- `weir` — start the [REPL](repl.md). It accepts short unqualified
  names like `map`, which scripts don't.
- `weir script.weir args...` — run a script. A `#!/usr/bin/env weir`
  shebang works too. The script gets its arguments as `Self.args`, or
  parsed into a type you declare with `Args.load`.
- `weir --xtrace script.weir args...` — run a script and show each
  command on stderr just before it starts, with the file and line it
  was written on: `+ deploy.weir:12: rsync -av 'my file' backup:/srv`.
  Every word is one argument; a word holding a space, or nothing, is
  quoted so that shows. A `Secret` spliced into a command shows as
  `***`. `WEIR_XTRACE=1` does the same for a script run through its
  shebang.
- `weir -e '<program>'` — run a program and print the value of its
  last statement with its type (`3 : int`), as the REPL echoes it with
  `#types on`: a unit value prints nothing, and a lazy seq shows its
  first 100 elements (the REPL's echo limit).
  - Newlines separate statements, as in a file.
  - The last statement must be an expression. If it's a declaration (a
    `let`, a `type`, …), the error says which kind.
  - Directives are refused: `-e` takes weir code only (the REPL's
    directives work at the prompt).
  - `weir -r '<program>'` is `-e` for a shell to capture: it prints the
    result as `print` would. A string comes with no quotes or type, a
    number, a bool or a Uuid bare (`weir -r '1 + 1'` prints `2`), a
    seq of strings one per line.
    `version=$(weir -r 'File.read "VERSION" |> Seq.head')`.
    Any other result is refused before anything runs, naming `show`
    and `to json`.

### Checking

**`weir check script.weir`** prints the diagnostics, each with its
location and code, without running anything. Three whole-file checks
(an unused binding, a seq read twice, a temp directory left behind)
are judged only once every statement checks: an error elsewhere often
causes them, so they wait for it to be fixed. A command that isn't on
PATH is only a warning here (running the script makes it an error), so
you can work on scripts for tools you haven't installed. Give it
several scripts and it checks each: the exit code is 1 if any has an
error, and `--json` prints one array for all of them. A script named
`-` is read from standard input and called `<stdin>` in its
diagnostics; its imports resolve from the current directory.

A word that is no program and misspells a binding of the script
(`totl` beside `let total`) is not taken for a missing command when
the line checks with the binding's name in its place
(`let y = totl + 1`): it is that name unbound, an error here as when
the script runs. A program that only resembles a binding (`file -b x`
beside `let files`) stays a missing command.

Each diagnostic is one line, `file:line:col: error [code]: message`,
and that line is all a pipe or a file gets. At a terminal the line is
followed by what a person reads next: the source line with the span
marked, each related site, and the repair your editor would apply.

```text
deploy.weir:1:5: error [unused-binding]: 'x' is bound but never used before being rebound at line 2 — read it, or name it '_x' to keep it deliberately
    let x = 1
        ^
  related: deploy.weir:2:5: 'x' is rebound here
  fix: Rename to '_x'
```

A source line wider than the terminal is left out, and so is one in
another file than the script being checked.

`--json` prints the same diagnostics as JSON, for other tools and AI
agents:

- A diagnostic with a related site carries it in a `related` array of
  `{file, line, col, message}`: the signature an implementation
  mismatches, the import an imported error came through, the rebinding
  that shadows an unread binder. The key is absent otherwise.
- A diagnostic weir knows how to repair carries a `fix`: a `title` and
  the `edits` that apply it, the same edits the editor's quick fix
  applies. Each edit has `line`, `col`, `endLine`, `endCol` (1-based,
  end-exclusive, all against the unedited file) and `newText`.
- Every diagnostic has `file` (absolute), `line`, `col`, `severity`
  (`error`, `warning`, or `note` for the import an imported error came
  through), `code` and `message`. `endLine` and `endCol` are there when
  the span is known; a parse error has only its start.
- A script that cannot be read (missing, a directory, not UTF-8) is in
  the array too, as one `io` error at line 1, so stdout is one array
  for every script you named. The message also goes to stderr, and the
  exit code is 2.
- **Columns count UTF-16 code units**, 1-based, as an editor counts
  them. `Str.length` and `Str.sub` count code points, so a character
  outside the basic plane (an emoji) before the span shifts one against
  the other.
- A `message` may hold line breaks; it is one JSON string.

**Codes.** The `code` names the rule, and it is what a tool should
match on: the wording of a message changes between releases, a code
does not. Every error the checker reports has one of these; a text
that does not parse is `parse`.

<!-- codes:begin — generated by tools/gen-codes.weir -->
| Code | What it marks |
|---|---|
| `parse` | the text is not weir |
| `layout` | the file's indentation or a statement's shape on its lines |
| `directive` | a `#` line: `#weir`, `#sig`, a REPL directive in a script |
| `import` | an `import` that does not resolve, or a module that cannot load |
| `export` | a `pub` declaration that cannot export |
| `type-mismatch` | a value of one type where another is expected, a written type included |
| `undetermined-type` | a type nothing in the statement decides |
| `infinite-type` | a type that would contain itself |
| `type-arity` | a type given the wrong number of type arguments, or an undeclared type parameter |
| `not-a-function` | a value applied, piped into or composed as a function that is not one, or given too many arguments |
| `not-a-record` | a field read or update on a value that is not a record |
| `not-equatable` | `==` or a key over a type that has no equality |
| `not-orderable` | a sort key, or `<` and its kin, over a type that has no order |
| `not-renderable` | `show`, an interpolation hole or `print` over a value that does not render |
| `operator` | an operator on types it is not defined for |
| `index` | an index or slice on a value that takes none |
| `unbound` | a name nothing binds |
| `unknown-member` | a module member that does not exist |
| `unknown-field` | a record field that does not exist |
| `unknown-type` | a type that does not exist |
| `unknown-case` | a union case that does not exist |
| `unknown-module` | a module that does not exist |
| `unknown-attribute` | an attribute that does not exist |
| `unknown-format` | an adapter format that does not exist |
| `ambiguous-name` | a name that more than one declaration answers |
| `module-qualified` | a module member written bare, or a module used as a value |
| `reserved-name` | a declaration that takes a built-in's name |
| `duplicate` | a name, field, case, key or attribute given twice |
| `retired` | a name weir used to have; the message names its replacement |
| `deprecated` | a name on its way out: it still works, and the message names its replacement and the release where it goes (a warning) |
| `private` | a module's member or type that is not exported |
| `shadowed-command` | a command head that a binding of the same name hides |
| `foreign-form` | another language's spelling of something weir writes differently |
| `literal` | a number, size, duration or string literal that is not written that way |
| `uppercase-name` | a type or case name that starts lowercase |
| `scope-form` | a `within` head or section that does not fit its kind |
| `precedence` | an expression that parses differently from how it reads |
| `lowercase-binding` | a binder that starts with a capital |
| `unused-binding` | a `let` nothing reads |
| `discard` | a value computed and dropped |
| `non-unit-statement` | a line in a block whose value is neither bound nor unit |
| `refutable-binder` | a `let` pattern that can fail |
| `non-exhaustive` | a `match` that misses a case |
| `unreachable-arm` | a `match` arm no value reaches |
| `pattern` | a pattern that does not fit the value it matches |
| `regex` | a regex that does not compile |
| `regex-binder-count` | a `Regex` pattern whose binders do not fit its groups |
| `record-shape` | a record literal whose fields fit no declared record |
| `read-only-record` | a literal or update of a record only weir fills in |
| `record-from-defaults` | a whole literal of a record that is built from its defaults |
| `anonymous-record` | an anonymous record that cannot be formed |
| `command-argument` | a value that cannot be a command's word, head or input |
| `form-position` | a form used where it does not go |
| `loop-form` | a `retry`, `poll` or `repeat` whose options or body do not fit |
| `argument-order` | a member's arguments in the wrong order |
| `exit-code` | an exit code outside 0..255 |
| `glob-pattern` | a `Path.glob` pattern that cannot be one |
| `script-only` | something only a script file has, used in the REPL or `-e` |
| `effect` | an effect a `pure`, `readonly`, `plan` or `validate` region forbids |
| `effect-before-args` | an effect above the script's `Args.load` or `Env.load` |
| `validated-type` | a `validate` block or a validated type's constructor misused |
| `attribute` | an attribute in the wrong place or with the wrong argument |
| `load-shape` | a type `Args.load` or `Env.load` cannot load |
| `adapter-slot` | a `from` or `to` whose type slot does not fit the format |
| `wire-type` | a type that cannot cross an adapter |
| `wire-identity` | two fields or cases with one name on the wire |
| `tagged-union` | a `[<Tag>]` union that breaks the tagged-union rules |
| `yaml-district` | a `yaml` block, patch or splice that cannot be one |
| `sig` | a command signature |
| `schema` | a schema |
| `cmd-not-found` | a command that is not on PATH (a warning) |
| `re-enumeration` | a lazy seq read a second time (a warning) |
| `redundant-tolist` | `Seq.toList` over what is already a list (a warning) |
| `list-early-exit` | an early exit over a list that was read whole (a warning) |
| `temp-dir-cleanup` | a temp directory removed by hand (a warning) |
| `continued-command` | a command line that reads as two (a warning) |
| `debug-aid` | a `Debug` call left in (a warning) |
| `string-literal-dollar` | `$name` inside a plain "…" where `name` is a binding: the string holds the text, not the value (a warning) |
| `doc-align` | a `///` doc that does not sit on its declaration |
| `session-key` | a `#session` key given twice or unknown, in an init file |
| `session-names-declaration` | a `#session` value that names a declaration it cannot use |
| `session-shape` | a `#session` line that is not `key = value` |
| `session-type` | a `#session` value of the wrong type |
| `session-value` | a `#session` value that cannot be one |
| `init-alias` | an alias in an init file that cannot be one |
| `init-decl` | a declaration an init file does not allow |
| `init-marker` | an init file without its `#init` first line |
| `module-declares-only` | a module whose top level does more than declare |
| `imported-here` | the import a module's error came through (a note) |
| `budget` | a statement too large or too deeply nested to check |
| `io` | a script that cannot be read: missing, a directory, unreadable, or not UTF-8 text |
| `internal` | a fault in weir itself |
<!-- codes:end -->

**Where output goes.** `weir check` writes its diagnostics to stdout,
in text and in `--json`. A failed run (`weir script.weir`), `weir -e`
and `weir fmt` write theirs to stderr, and a script's own stdout stays
clean. `weir test` writes its report to stdout.

**`weir check --can script.weir`** lists what the script can run,
read, write and connect to, with a `file:line` for each item. That's
what the script *could* do, not what it will do, so a branch that
never runs still counts. `--strict` exits 1 if the script contains
anything weir can't look inside (`sh -c` and other interpreters), so
CI can reject scripts that can't be analysed.

`--can --json` prints one object, whatever the outcome:

- `script`, the path as given; `ok`, false when the script does not
  check; `diagnostics`, in `check --json`'s shape (the errors when
  `ok` is false, the warnings otherwise).
- When `ok` is false nothing was analysed: `opaqueSites` is 0 and
  `capabilities` is empty, so read `ok` first. A script that cannot be
  read is the same object, its diagnostic an `io` error.
- `model` is the reminder that the report lists capability, not
  behaviour; `opaqueSites` is how many entries weir cannot see into.
- `capabilities` is the list. Each entry has `kind`, `detail`,
  `class`, `opaque`, and its `file`, `line`, `col`.
  - `kind` is one of `runs`, `runs-dynamic`, `opaque`, `read`,
    `write`, `cwd`, `network`, `env-read`, `env-write`, `secret-load`,
    `secret-argv`, `proc-scope`, `serve-scope`, `proc-ctl`,
    `plan-apply`, `terminates`.
  - `class` is `ambient` (it reads) or `mutation` (it changes
    something). A request whose method the text decides carries it in
    `detail` (`Http.send GET https://…`) and is classed by it, as
    `readonly` classes it; any other send is a `mutation`.
  - `opaque` is true on exactly the entries `opaqueSites` counts and
    `--strict` refuses: an interpreter's argument, a computed command
    name, an applied plan. `sh -c "…"` is two entries, a `runs` and an
    `opaque`; count sites by `opaque`, not by `kind`.

A `secret-load` is every place a `Secret` comes in from outside: an
`Env.load` or `Args.load` field (a positional `seq<Secret>` too),
`File.readSecret`, and a `Secret` field read by `from json`, `jsonl`,
`yaml`, `toml`, `csv` or `node`. For an
[init file](repl.md#the-init-file) the report also lists what its
directives do at load: the program each `#alias` names (an interpreter
is opaque, as in a script) and the `cwd` and `env` its `#session` block
sets.

The exit code is 0, 1 when the script does not check or `--strict`
finds an opaque site, and 2 for a script that cannot be read or a
usage error (a usage error prints nothing on stdout).

**`weir fmt script.weir`** formats the script in place, and several
scripts when given several. It names each file it changed and says
nothing about a file that was already formatted. `--check` writes
nothing and exits 1 if a file isn't formatted, which is what you want
in CI.

`weir fmt -` formats standard input and writes the result to stdout,
for an editor that formats a buffer; it touches no file, and with
`--check` it writes nothing. `-` is formatted alone.

| Exit code | Meaning |
|---|---|
| 0 | formatted, or already so |
| 1 | `--check`: a file would change |
| 2 | usage error, or a file that can't be read or written |
| 3 | a file doesn't parse |

Over several scripts the exit code is the highest any one gave.

- A `;` between two expressions is spaced on both sides (`e1 ; e2`);
  inside a list or a record it follows its item (`[1; 2]`). An operator
  section stays whole (`(==)`), and a named argument stays glued
  (`timeout=10s`).
- The file is replaced in one step: the formatted text is written
  beside it and renamed over it, so a write that fails leaves the
  script as it was. The script's directory must be writable.
- White space that is data is not layout: the end of a line that ends
  inside a string, and every line of a text block or a yaml block
  scalar, stay as written.
- A shebang line is left exactly as written, and a formatted file ends
  in one newline. A file of only blank lines becomes that one newline;
  an empty file stays empty.
- A file that doesn't parse isn't touched; the error names its line.
- Line breaks are read as check reads them (LF, CRLF or a bare CR).
- In an init file, every `#session` field is seated at column 4.
- A heredoc line indented less than the block's first line, a comment
  included, is refused with its line and column.

### Looking things up: `weir doc`

**`weir doc <name>`** prints what the REPL's `#help <name>` prints,
without starting a session, for everything built in:

```text
$ weir doc Str.trim
Str.trim (s: string) : string

Drop leading and trailing whitespace.
Str.trim "  x  "
```

- A member (`Str.trim`, or a bare name like `map`) gives its signature,
  what it does and an example.
  A bare member only one module holds answers as that member
  (`weir doc glob` is `weir doc Path.glob`); one several hold
  (`parse`) lists them and is a miss.
- A module (`Str`) lists its members, one line each.
- A type (`HttpRequest`) gives its fields or cases.
- A form or a keyword (`within`, `plan`, `match`, `from json`) gives
  how it is written. A word that lives inside a form answers as the
  form: `weir doc else` is `weir doc if`.
- An operator (`'|>'`; `weir doc operators` lists them), a type that
  needs no declaration (`list`, `seq`, `float`) or an attribute
  (`Wire`) gives what it means.
- `weir doc` alone lists the modules and the forms.

**`weir doc <file.weir> [<name>]`** answers for a module of your
project, and `weir doc weir:<name> [<name>]` for a vendored one: the
module's doc and its members, or one member or type of it. The file is
read and typechecked as an import is, and nothing in it runs. A module
that does not check is a miss that shows its first error.

`weir doc --find <text>` lists every name whose name or summary
contains the text. `weir doc --json <name>` prints one JSON object with
`name`, `kind` (`member`, `module`, `form`, `record`, `union`, `type`,
`operator` or `attribute`) and the fields that kind has: `signature`,
`summary`, `example` and `pointer`; a module's `members`; a record's
`fields` or a union's `cases`. A module's listing shortens long
summaries to the terminal's width, and the JSON never does. A module
file has no JSON form.

The exit code is 0 for an answer, 1 for a miss and 2 for a usage
error. A miss is a name nothing has, or a module file that is missing,
is not a module or does not check; it goes to stderr, with the closest
name when there is one. Apart from a module file you name, `weir doc`
reads no files, so a script's own bindings and imports are not in it.

### Requiring a weir version: `#weir`

A file can say which weir it needs. `#weir <version>` in the head of a
script or a module names the oldest release the file runs on:

```text
#!/usr/bin/env weir
#weir 0.0.106
```

A weir older than that refuses the file at the line, before the newer
feature's own error can confuse things:

```text
deploy.weir:2:1: error: this file needs weir v0.0.110 or newer, and this is v0.0.104 — update weir (https://weir.sh), or take a version of the file made for v0.0.104
```

`weir check`, running the file and importing it as a module all apply
it. The line sits in the head block with the `#sig` lines, after a
shebang and before any code, comment or blank line; the version is
`major.minor.patch`, with or without a leading `v`. A build from
source carries no release number and accepts every file.

Releases before v0.0.106 don't know the line and report it as an
unknown directive, so the lowest version worth writing is `0.0.106`.

### The project subcommands

These maintain the [`.weir/` tree](#project-layout-weir). They are
grouped by what they work on: `module`, `sig`, `schema`, and `lock`
for the whole tree.

**`weir module`**, for [remote modules](#remote-modules):

- `weir module add` downloads a copy of a remote module, with the
  files it imports, into `.weir/modules/` and records it in the lock:
  - `<src>//<file>@<ref> --as <name>`, from a git host
  - `<url> --as <name>`, one file from any other host
  - `<root url> --path <file> --as <name>`, a file and its imports from
    any other host
  - `<name>`, a module of the official library at its latest release;
    `<name>@v<x.y.z>` at one ([the library](#the-library))
- `weir module list` shows each vendored module, the commit it is at,
  and what it was added as.
- `weir module available` lists the official library's modules with
  their latest release, the weir each needs and a one-line
  description. `weir module available <name>` lists one module's
  releases, newest first.
- `weir module update [<name>...]` moves each module to what it was
  added as. A module added at a branch (`@main`) moves to the
  branch's current commit, and a library module added by bare name
  moves to its latest release. A module added at a tag or a commit
  stays where it is; for a pinned library module, `update` says when
  a newer release exists. The new copy is checked before it replaces
  the old one, as in `add`. `--check` changes nothing: it says what
  would move, and exits 1 if anything would.
- `weir module update <name>@<ref>` moves one module to a commit, a
  tag or a branch, and records that as what it was added as. It is how
  a module pinned at a commit moves. A module added from a raw URL has
  no ref to replace: add it again from the new URL.
- `weir module remove <name>` deletes the module's files and its lock
  entry.

The lock records what a module was added as (its `source`), which is
what `update` resolves again. An entry written by an older weir has no
`source`: a library module is then treated as following its latest
release, and any other module needs adding once more.

**`weir sig`**, for [command signatures](#command-signatures):

- `weir sig add <tool>` reads the flags of the installed tool and
  writes `.weir/sigs/<tool>.weir`, plus an entry in the lock. With
  `--global`, it writes to your user sig directory instead, with no
  lock entry ([signatures drive Tab](#signatures-drive-tab-completion)).
- `weir sig list` shows each signature and the tool version it
  records.
- `weir sig update [<tool>...]` generates the signatures again from
  the tools installed now.
- `weir sig remove <tool>` deletes a signature and its lock entry.

**`weir schema`**, for [YAML schemas](#yaml-schemas):

- `weir schema add <url> --as <name>` downloads a JSON schema into
  `.weir/schemas/` and records it in the lock. The source must be an
  http(s) URL, as for `module add`; a local path or `file://` is
  refused
  (`weir schema add: schema add takes an http(s) URL; got '<x>'`).
- `weir schema list`, `weir schema update [<name>...]` (fetch again)
  and `weir schema remove <name>` work as for modules.
- `weir schema types <name>` generates weir `type` declarations from a
  locked schema into `.weir/types/<name>.weir`
  ([types from a schema](#types-from-a-schema)).

**`weir lock`**, for everything at once:

- `weir lock list` shows every entry of all three kinds.
- `weir lock restore` brings the downloaded files back in line with
  the lock, checking each hash. A missing or locally changed file is
  downloaded again. A missing signature can't be restored, because it
  was generated rather than downloaded; `restore` reports it and tells
  you to run `weir sig add` again.
- The URLs `restore` and `update` fetch are the ones the lock records,
  so they connect to public addresses only: a loopback, private,
  link-local or cloud-metadata address is refused, at the URL and at
  every redirect, and the error names the address. For a module host
  on your own network, pass `--allow-private` (`weir lock restore
  --allow-private`, `weir module update --allow-private`, `weir schema
  update --allow-private`) or list its host names in
  `WEIR_FETCH_PRIVATE`, separated by commas. An `add` fetches the URL
  you typed and is not restricted. Behind a proxy weir cannot see the
  address the proxy connects to: it judges an address written in the
  URL and a name it can resolve itself, and leaves the rest to the
  proxy.
- `weir lock verify` compares the vendored files against the lock. It
  reports every missing or modified file, and for signatures a tool
  version mismatch or a missing tool; it exits 1 if there are any.

Before v0.0.109 these were `weir add <kind>`, `weir gen types
--schema`, `weir restore` and `weir verify`. Each old spelling now
stops with a line naming the new one.

### Conventions

- `weir --help` prints usage on stdout and exits 0 when asked for, and
  so does `--help` after a command (`weir fmt --help`), with that
  command's lines. Any unrecognized invocation exits 2 with a message
  on stderr: for a command, why (`weir module: unknown subcommand
  'ad'. Did you mean 'add'?`) and then that command's help; for an
  unknown option, a pointer to `weir --help`. There is no `help`
  command: `weir help` says the help is the flag.
- An argument that cannot be what its place takes also exits 2, with
  the reason alone: a `module add` source that is not a spec
  (`semver@0.1.0` for `semver@v0.1.0`, a shorthand without `//` or
  `@ref`), an `--as` that is not a plain name, a `schema add` source
  that is not an http(s) URL. Exit 1 is for what was tried and failed:
  a host that does not answer, a file that does not check.
- If you mistype an option, weir suggests the one it begins
  (`--vers`) or the closest one. A command written as an option
  (`--check`) is named as the command, and a mistyped command
  (`weir chek x.weir`) is named too, when no file has that name.
- `weir dap` is the debug adapter: the Debug Adapter Protocol over
  stdio, for an editor's debugger. It starts the script as a child
  process and relays its output, so nothing but the protocol is on its
  stdout. See [Debugging](GUIDE.md#debugging).
- `weir lsp` speaks JSON-RPC over stdio; arguments that editors
  commonly pass, like `--stdio`, are accepted ([editors](editors.md)).
- `weir --version` prints `<tag>+<hash>`, identifying the exact
  build.

## Running tests: `weir test`

`weir test` finds test files, runs each one as its own weir process and
reports. A test file is an ordinary script: it passes when it exits 0.

```text
$ weir test
ok    tests/semver.weir  parses a release  1ms
ok    tests/paths.weir  16ms
FAIL  tests/semver.weir  bump keeps tags
      tests/semver.weir:10:9
        not equal:
        - .tags[1]: "b"
        + .tags[1]: "c"
      output:
        parsing 1.2.3
FAIL  tools/deploy.test.weir  (exited 3)  12ms
3 files: 2 failed, 1 passed; 2 cases: 1 failed, 1 passed (0.04s)
```

**Which files.** Under each path you give (the working directory when
you give none): every file named `*.test.weir`. The name is the opt-in:
a fixture or a helper script is never run just because it sits in a
`tests` directory. A path that is a file is run as it is, whatever it
is called.
Directories whose name starts with a dot are skipped, so vendored
modules under `.weir/` are never run. A symlinked directory is
followed, but each real file runs once, under the first path that
reached it, so a link back to a parent does not repeat anything.
`--list` prints the files and runs nothing.

**What a test file sees.** A file named `*.test.weir` sees everything
in a module it imports by path: the members without `pub`, the types without
`pub` and their cases, as well as the exports. So a private helper is
tested directly, with no need to export it. This comes from the file's
name, not from `weir test`, so `weir check` and the editor agree with
the run. A vendored module (`weir:name`) shows a test file only its
exports, like any importer. A private member that only a test uses is
unused as far as its module can tell: the module's own check fails on
it, and so does any other file that imports the module. The test file
still loads the module and runs, so a helper can be tested before
anything calls it.

**One process per file.** An `exit`, a crash or a hang in one file
can't affect another. Files run in parallel (`--jobs <n>`, default the
number of processors, at most 8) and are reported in a fixed order. A
file that runs longer than `--timeout <duration>` (default `60s`) is
killed with its children and reported as timed out. Its stdin is
closed, and its commands write to a pipe, not the terminal, so a tool
that colours its output only at a terminal won't. A process the file
detached (`sh -c "server &"`) is not one of its children any more: it
is not killed, and `weir test` does not wait for it, though a file
that itself waits on such a process's output runs into the timeout.
Start a helper with `within proc`, which ends it with the block.

**Output.** Every failure is printed after every pass, just above the
summary, so the end of the report is what needs reading. Within each
group the files keep their order. (`--json` prints a file's results once every
file before it has finished, so the lines keep the files' order.) What a file prints is shown only when it fails;
`--show-output` shows it always. The report is coloured at a terminal;
`--color` forces colour (for a CI log that renders it), `--no-color`
and `NO_COLOR` turn it off. `--json` prints one JSON object per result
and a final `{"summary": …}` line instead.

**The last line** counts files and cases apart. A file fails when it
exits nonzero, times out or reports a failed case; the cases are those
the files reported, and are left out when none did. With `--json` the
summary carries the same counts as `files`, `filesPassed`,
`filesFailed`, `casesPassed` and `casesFailed`. A file's or a failed
case's object carries what the file printed as `output` (both streams
as they came), `stdout` and `stderr`; a file that stopped (a check
error, a nonzero exit) says why in `message`: `exited 1: ` and the
first block of its stderr.

**What a file can cost the run** is bounded: its output is kept up to
8 MiB (a single line up to 64 KiB), the rest is read and counted, and
the count is said at the end of what was kept. Its report is read as a
file: a pipe put at that path, or a report over 64 MiB, fails the file
and is not read.

**Exit code.** 0 when everything passed, 1 when something failed or
`--only` selected no case, 2 for a usage error, 3 when there were no
test files.

### Reporting cases from a file

A file can report more than its exit code. `weir test` sets
`WEIR_TEST_REPORT` to a file path; each line the test appends there is
one case:

```text
{"name": "bump keeps tags", "ok": false, "file": "tests/semver.weir", "line": 10, "col": 9, "message": "not equal: …", "ms": 3}
```

`name` and `ok` are required; `message`, `file`/`line`/`col` (where it
failed) and `ms` are optional. A file that reports cases is shown case
by case; it still fails as a whole if it exits non-zero. A test library
writes these lines for you: catch each case with
[`try located`](reference/errors.md#try) and append its result.

`--only <text>` is passed to the files as `WEIR_TEST_ONLY`, for a test
library to run only the cases whose name contains it. `weir test` does
not filter by itself, because it doesn't know a file's cases before the
file runs; it reports what it saw. When no file reported a case, the
filter selected nothing and the run fails with exit 1:
`--pass-with-no-tests` accepts that, for a CI job that runs a subset
which may be empty. When a file reported a case the text does not
hold, a note names the file and the case, since that file applied
another rule or none. The library's `test` module applies the filter
by `contains`, case and all: `weir module add test`.

## Command signatures

weir checks that a command exists before running a script. A
signature goes one step further and checks the flags you pass it.
With a signature for `bicep`, the typo in `bicep build --outfil x` is
an error from `weir check` that points at the line, instead of a
failure at 3am. (A generated signature is partial, so there it is a
warning.)

### Creating a signature

Generate a signature from the installed tool:

```text
weir sig add bicep      # probes the installed binary, writes .weir/sigs/bicep.weir + a lock entry
```

Then declare it in each script that should be checked against it.
Scripts without the `#sig` line aren't affected:

```text
#sig bicep
bicep build --outfile x.json
```

The signature records the tool's version: the first line of its
`--version` output (some tools, like az, print pages of environment
details), with runs of whitespace collapsed and a trailing list of
library versions dropped (curl's `libcurl/8.18.0 OpenSSL/3.5.5 …`).

A tool given by path (`weir sig add ./tools/jp`) is recorded by its
path from the project root, the directory holding `.weir/`: run from
`sub/`, `weir sig add ./jp` records `./sub/jp`. A script names it that
way (`#sig ./sub/jp`), or as it sees the tool from its own directory
(`#sig ./jp` in `sub/`). A path outside the project is refused; an
absolute path is recorded as written.

`weir lock verify` compares it with the installed tool's version and
reports any difference at all. It probes only a tool named plainly
(found on PATH): a signature recorded for a path (`./tools/jp`) keeps
its hash check, and verify does not run the file. `weir lock verify
--probe-paths` does: it runs each such file from the project root (the
directory holding `.weir/`) and compares its version too — for a
checkout you trust, such as a job that runs the scripts anyway. When the tool updates, run
`weir sig add` again. If the regenerated file shows no diff, nothing
that matters to your scripts changed.

### Signatures drive Tab completion

A signature also completes the tool's arguments: the REPL's Tab and
the editor (through `weir lsp`) offer the same things.

- After the tool and after each subcommand word: the subcommand words
  (`git com<TAB>` gives `git commit`).
- A word starting with `-`: the flags of the subcommand you are in,
  `--long` and `-x`. When the signature is `negatable`, typing `--no-`
  offers the `--no-x` forms too (a bare `--` lists only the real flags).
  A Go tool's flags are offered as `-name`, find's predicates as
  `-name`. For a tool that takes unique prefixes, the full name is
  offered.
- After a flag that takes a value, and after `--flag=`: paths when the
  value is a file or directory (the flag's name or its description
  says so: `--file`, `-C <path>` described as "run in this
  directory"…), the choices when the signature lists them (a field
  typed by a union of bare cases: `type Color = | Always | Never |
  Auto`, then `color: Option<Color>`), otherwise nothing.
- After the first operand of a `stopAtOperand` subcommand, inside an
  `unchecked` subcommand, after `--`, or after a subcommand the
  signature doesn't know: paths only, since the signature can't know
  what comes next.

In a script, completion uses the signatures the `#sig` lines declare.
The REPL has no `#sig` line, so it looks a signature up by the command
name when you press Tab:

1. the nearest project's `.weir/sigs/` (found the way `#sig` finds
   it, from the REPL's current directory);
2. then your user sig directory, `$XDG_CONFIG_HOME/weir/sigs/`
   (`~/.config/weir/sigs/`; `%APPDATA%\weir\sigs\` on Windows).

No signature means plain path completion, as before. A signature is
read once and re-read when its file changes.

`weir sig add --global <tool>` writes to the user directory, so one
signature serves the REPL in every directory. It gets no lock entry:
`weir lock verify` and `weir lock restore` only look at the project's lock, so
they never see it, and scripts never read it (a script's `#sig` always
means the project's file, so the script checks the same way on every
machine). To update it, run `weir sig add --global <tool>` again.

#### Values from the tool itself

Some values only the tool knows at the moment you type: branch names,
pods, pull requests. A signature can let the REPL ask for them with
one line naming how:

- `let dynamic = "git"`: branches, tags and remotes, read by weir's own
  fixed git commands (`git for-each-ref --format=%(refname:short)
  refs/heads refs/remotes refs/tags`, `git remote`). See the table
  below for which operand takes what.
- `let dynamic = "cobra"`: a Cobra tool (kubectl, helm, gh, docker…)
  answers `<tool> __complete <the words typed> <partial>` itself.

What `"git"` offers:

| where | offers |
|---|---|
| any operand of checkout, switch, merge, rebase, diff, log, reset, cherry-pick, revert, show | a ref |
| `branch -d`/`-D`, `-m`/`-c` | a branch |
| `tag -d` | a tag |
| push, fetch, pull: first operand | a remote |
| push, pull: second operand | a branch |
| `git remote remove\|rename\|set-url\|… <remote>` | a remote |

A typed `--`, or `-C`, `-c`, `--git-dir`, `--work-tree` before the
subcommand, asks nothing.

`weir sig add` writes the line when it read the tool through its Cobra
endpoint or git's completion helper; delete it to turn it off.

The tool is asked only for an operand or a flag's value where the
signature has paths or nothing to offer. Subcommands and flag names
stay the signature's, so Tab starts no program there.

- If the tool answers, you get its candidates. If it has none, fails,
  or takes longer than 300 ms, you get what the signature alone gives.
  A Cobra tool that says "no files" gets no path fallback.
- The child runs in the REPL's directory and environment with empty
  input, no terminal, and its error output discarded.
- It's killed (with its children) at 300 ms, past 1 MiB or 10,000
  lines of output, or as soon as you press another key; that key still
  lands in the buffer.
- Answers are kept for the rest of the line you're editing.
- A candidate is offered only if it can be typed as a plain argument;
  anything that would need quoting is dropped.

```text
#alias co = git checkout
co <TAB>          # your branches
```

**Trust.** A project's `.weir/sigs/` is read without asking, so a
signature there must never make Tab run a program on its say-so.

- `"git"` runs only weir's own read-only git commands, never text from
  the signature, so any signature can use it.
- `"cobra"` runs the tool, so it's honored only from your user
  directory (`weir sig add --global <tool>`). A project signature
  asking for it still completes subcommands, flags and values, and the
  REPL says once per session: `dynamic completion for kubectl needs a
  user-level sig: weir sig add --global kubectl`.

Only the REPL asks. In the editor a script names what it means, not
whatever branch or pod exists right now, so `weir lsp` stays with the
signature alone.

### Partial by default

A generated signature is partial: an unknown flag is a warning, not
an error, because the flags read from a tool's help may be
incomplete. Once you have checked the flag list by hand, add
`let exhaustive = true` to the signature file, and unknown flags
become errors.

`weir sig add` reads the tool's own descriptions of itself, best
first:

- a Cobra tool (gh, docker, kubectl, kustomize, yq): its completion
  endpoint, `<tool> __complete <command> -`, for every command —
  exact flag names with their short forms, plugin commands included;
- git: its command list (`git --list-cmds=builtins`) and, per command,
  its completion helper and `-h` (run in an empty temporary repository);
- fish completions the tool prints (`<tool> completion fish`) or ships
  beside its own install (`<prefix>/share/fish/…` for
  `<prefix>/bin/<tool>`);
- a full help the tool's `--help` names: `--help all` (curl),
  `--help-all` (python), `--v8-options` (node), and GnuPG's
  `--dump-options`;
- then `--help` itself, or `-h`/`-help` when `--help` is refused.

The help pages are always read too: they show which flags take a
value and list the subcommands.

- Only words a help page lists under a commands heading are ever run as
  subcommands (`<tool> <command> --help`).
- Subcommands are walked up to four levels deep, depth-first within a
  budget per top-level command, so `gh pr create` and
  `docker compose up` are both reached.
- A subcommand whose help is the tool's main page again (systemctl's
  verbs) isn't a separate case.

For a tool with subcommands, the signature lists flags per
subcommand:

- weir uses the longest subcommand path that matches (`jira issue list`
  rather than `jira issue`).
- Each subcommand accepts its own flags and the tool's global ones,
  which the signature records once, as `type Globals`. So
  `docker ps --detach` gets a warning that names `docker ps`.
- A word that names no subcommand the signature knows (a plugin, an
  alias it never saw, a command it could not walk) ends the check:
  the flags after it belong to a command weir has no list for.
- A flag written before the subcommand is checked against the
  subcommand the line reaches, as Cobra parses it
  (`gh --repo o/r issue view 3`).

A tool without subcommands gets one flat list of flags. If no flags
are found at all, `weir sig add` says so and names the file to
write by hand (`.weir/sigs/<tool>.weir` for a plain name), in either
form; it's an ordinary weir file.

### What a signature records

Each flag is a field; its type says what the flag takes:

```text
type Cmd = {
    verbose: bool              // --verbose takes nothing
    [<Short "o">]
    output: string             // -o x, -ox, --output x, --output=x
    color: Option<string>      // only --color=when (the value is attached)
    [<Wire "-m">]
    mod: seq<string>           // -m mod: the tool's own options end here
}
```

So `docker --context prod ps -a` reads `prod` as the value, and a
bundle like `tar -xzf a.tgz` is checked letter by letter. A field
whose `[<Wire>]` starts with a dash has exactly that spelling: a
second short (`-r` beside `-E`), `-h`, a short-only flag (python's
`-B`), or a single-dash word.

A few `let`s describe the tool's conventions. An older signature has
none of them and checks exactly as before: GNU flags, none taking a
value, and a multi-letter single-dash word like `-fsSL` never read.

- `let bundles = true` — a multi-letter single-dash word is a bundle of
  short flags, checked letter by letter (`tr -dQ` warns on `-Q`).
  `weir sig add` writes it into every GNU-style signature it generates.

- `let convention = "go"` — Go's flag package: `-name`, `--name`
  and `-n` are one flag, never bundled. `"find"` — whole single-dash
  words (`-name`, `-mtime`), and `--x` only where listed. The default
  is `"gnu"`.
- `let abbreviations = true` — the tool takes a unique prefix of a
  long flag (`tar --verb`), as GNU getopt does; detected by asking
  `--versio`.
- `let negatable = true` — `--no-x` turns off any switch `--x`
  (node).
- `let dashWords = true` — a single-dash word that does not start
  with a known short is the tool's own value (kill's `-<signal>`:
  `kill -TERM 1`).
- `let stopAtOperand = [ "run"; "exec" ]` — in these subcommands
  (`""` is the tool itself) the first operand ends the tool's options:
  `docker run --rm alpine sh -c x` checks nothing after `alpine`, and
  `python3 script.py --verbose` nothing after the script.
- `let unchecked = [ "log" ]` — subcommands whose flags no source can
  list (git's `log` and `show` take revision options outside its
  option parser); a line that reaches one is not checked. `[ "" ]`
  names the tool itself: npm takes any config key as a flag (`npm
  <command> --key=value`, its help says), so its generated signature
  checks none of its flags.
- `let hyphenated = [ "checkout-index"; "remote set-head" ]` — the
  subcommands whose name holds a hyphen, written as they are typed. A
  case name can't say whether `CheckoutIndex` is the one word
  `checkout-index` or `checkout` followed by `index`; this line does.
  Without it every hyphen in a case's name is read as a word break, so
  `checkout-index` would make `checkout` look like a parent with a
  subcommand `index`. `weir sig add` writes the line; a signature
  generated before v0.0.106 gains it when you run `sig add` again.

Unknown flags get a did-you-mean when a known flag is close, short
forms included (`--H` suggests `-H`); a distant match is never
offered.

### Checking in CI

`weir check` never runs the tool and never downloads anything. A
signature is a checked-in file that only matters at check time
([project layout](#project-layout-weir)). So you can check scripts for
tools that are only installed in CI, and CI can check them offline.
Commit the signature file: if it is in the lock but missing on disk,
`weir lock restore` can't recreate it, and tells you to regenerate it with
`weir sig add`.

For why you would want a signature, see the short section in the
[guide](GUIDE.md#declaring-a-tool-command-signatures).

## YAML schemas

A `yaml` block can name a JSON schema on its first line, and
`weir check` then validates the block's structure against it before
anything runs:

```text
let svc = yaml schema=k8s-service
    apiVersion: v1
    kind: Service
    ...
```

### Vendoring

```text
weir schema add <url> --as <name>    # fetches into .weir/schemas/<name>.json, locks it
```

The schema file is checked in, recorded in the lock with its hash,
and only matters at check time ([project layout](#project-layout-weir)).
`weir check` never downloads anything, so checking works offline and
in CI. If a schema is in the lock but missing on disk, `weir lock restore`
recreates it and verifies its hash. `weir lock verify` reports missing or
modified schemas.

For Kubernetes, use the schema files whose names end in
`…-standalone-strict.json`. Their `additionalProperties: false` is
what makes an unknown field an error; the plain variants accept any
key.

### What the schema check covers

A passing check doesn't mean every value was validated:

- a spliced `int` is checked against an `integer` constraint
- a spliced `string` is not checked against a `pattern` or `enum`
  constraint, because its value is only known at run time
- content generated with `for` is not checked against the schema's
  structure
- validation keywords — `minLength`, `maxLength`, `pattern`,
  `minimum`, `maximum`, `multipleOf`, `minItems`, `maxItems`,
  `uniqueItems`, `minProperties`, `maxProperties`, `readOnly`,
  `writeOnly`, `deprecated`, `const`, `format`, `contentEncoding`,
  `contentMediaType` — are accepted in a schema but not enforced; a
  root `$id` is ignored

In short, the schema checks what weir can see before the script runs.
Templates, block scalars and splices are explained in the
[guide](GUIDE.md#commands-and-processes).

### Types from a schema

The same locked schema can generate the `from json`/`from yaml` types
for you. This is the more reliable counterpart of the REPL's
[`#infer`](repl.md#infer-draft-types-from-a-sample):

```text
weir schema types pod [--as Pod] [--out <path>|-]
```

This reads the vendored `.weir/schemas/pod.json` (never the
network), writes a weir module containing only type declarations to
`.weir/types/pod.weir`, and prints the line to import it. `weir:pod`
then names that file; if a vendored module `.weir/modules/pod.weir`
also exists, the import is an error — rename one.

`#infer` drafts types from a sample, so it only knows what that
sample contained: if the next run returns a container without `env`,
the drafted type breaks. The schema knows what no sample can.

| in the schema | in weir |
|---|---|
| a `required` property | a plain field |
| any other property | `Option<…>` |
| nullable (`type: [.., "null"]` / `nullable: true`) | `Option<…>` |
| `anyOf`/`oneOf` of one schema and `{"type": "null"}`, either order | `Option<…>` of that schema |
| `additionalProperties` | a `seq<string * V>` mapping |
| a `$ref` definition name | a type name (`io.k8s.api.core.v1.PodSpec` → `PodSpec`) |
| a deeper in-document pointer (`#/definitions/opts/properties/inner`) | a type named from its last segment |
| `#` | the whole schema; a reference to it from inside is a cycle (see self-reference) |
| a `$ref` with sibling `properties`/`required` (JSON Schema 2020-12) | one merged record, with a note |
| an `allOf` of one `$ref` plus annotations | flattened (common in Kubernetes schemas) |
| a `const` | its type (`type`, or the value's own kind) |
| a field that refers back to its own definition | `DNode`, with a note: a weir record is a finite tree, so the subtree is read whole as an untyped node |

Enums:

- a string `enum` becomes `string` plus a `//` note listing the values
  (string unions are planned)
- an enum under `type: boolean`, `integer` or `number`, or of values
  that are all one such kind, becomes `bool`, `int` or `float`
- an enum mixing kinds becomes `DNode`
- a `null` among the values makes it `Option<…>`

Fields that can hold more than one kind become `DNode`, which reads
each value as what it is and writes it back unchanged to JSON and
YAML:

- integer or string: `anyOf` of the two, `x-kubernetes-int-or-string`
  (Kubernetes ports), or `type: string` with `format: int-or-string`.
  `8080` reads as `DInt 8080`, `"25%"` as `DStr "25%"`.
- number or string, such as a Kubernetes quantity (`cpu: 1` or
  `cpu: "500m"`)
- a `oneOf` with one alternative per JSON kind (a string or an object,
  say). A `oneOf` alternative that's a `$ref` counts by its target's
  type.
- an `anyOf` mixing a scalar with an array or object (a string or a
  list of strings, say), with a note naming how each kind reads. Any
  other `anyOf` uses the first variant, with a note asking you to check
  it.

Also:

- each validation keyword the schema uses gets one
  `// note: not enforced: …` line naming where it appears
- field names are cleaned up the way `#infer` does it, so a `type:` key
  becomes `[<Wire "type">] kind`

Where the schema leaves a question open, the file has a `// note:`
line saying what was chosen, instead of a silent guess.

The generated file is **yours**: edit it freely. Nothing regenerates
it behind your back (signatures work the same way); running
`weir schema types` again regenerates it and overwrites your edits.

It's deliberately **not in the lock**: the lock records the files
`add` downloaded, and this file belongs to you once it's generated. A
header in the file records the schema name and the lock hash it came
from instead.

The same locked schema always produces the same output. Before
writing, `weir schema types` checks the module with the normal checker;
if the schema can't be expressed in weir, the command fails with the
reason and writes nothing.

Import it anywhere in the project. The `weir:` prefix looks in
vendored modules first, then in generated types:

```text
import "weir:pod" as Pod
let p = kubectl get pod web -o json |> from json Pod
```

(An imported type can be named without its module prefix while no
other import declares the same name, so `from json` takes `Pod`;
`Pod.Pod` always works. Two generated modules that both declare, say,
`ObjectMeta` are each reached by the qualified name.)

## Remote modules

To share code across repos, you vendor it: weir downloads a copy into
your repo. This is not a package manager. There is no registry, no
dependency resolution and no version ranges.

```text
weir module add github.com/org/repo//lib/retry.weir@v1.2.0 --as retry
```

The source starts with the host. `//` separates the repo from the
path of the file inside it. (GitLab groups can nest, so weir can't
guess where the repo name ends. Marking it explicitly also means one
syntax works for every host.)

The `@ref` is required: a tag, branch or the full commit sha. weir
resolves it to the **full commit sha** and records that sha in the URL
stored in the lock, so `restore` downloads exactly what you reviewed.
It lists the repo's refs the way `git ls-remote` does: git's own
protocol, so no API, no token for a public repo, no rate limit. A tag
or branch the repo doesn't have is refused with a link to its tags
page.

This short form works for `github.com` and `gitlab.com`. For any other
host, give the full raw URL:

```text
weir module add https://raw.githubusercontent.com/org/repo/<sha>/lib/retry.weir --as retry
```

A module that imports other files of its repo by relative path
(`./lib/config.weir`, `../fmt.weir`, `sib.weir`) is vendored together
with them. `add` follows the imports and downloads every file at the
same commit, then copies them into `.weir/modules/<name>/`, keeping
their positions relative to each other, so the imports work without
changes. For example, the starship port's entry imports eight files
under `lib/`:

```text
weir module add github.com/weir-shell/ports//starship/starship.weir@main --as starship
```

```text
.weir/modules/starship/
  starship.weir
  lib/config.weir
  lib/mods/vcs.weir   # imports ../config.weir
  ...
```

A module without imports is a single file, `.weir/modules/<name>.weir`,
as before.

A file can end up vendored twice: once inside one module's directory
and once on its own, or inside two modules that both import it. While
the copies are the same, weir treats them as one module, so a value
built through one copy is accepted by the other. "The same" means the
file's bytes and everything it imports. When the copies differ (one was
re-added at a newer commit), each is its own module, their types don't
mix, and `add` says so:

```text
note: webhook.weir is vendored 2 times with different content (modules/slack/webhook.weir, modules/webhook.weir) — …
```

Re-add the modules from the same commit to bring them back together.
There is no version resolution: weir never picks a copy for you.

Inside a vendored file, `add` refuses three kinds of import, each
reported with the file and line:

- a `weir:` import. Vendoring a module that depends on another
  remote module isn't supported yet; vendor both and import each from
  your own code.
- an absolute path
- a relative path that leads outside the repo

A raw URL is one file, fetched exactly as written (a `//` in it is part
of the URL). It has no repo to fetch imports from, so a raw URL whose
file imports is refused. To vendor imports from any host, give the repo
root as the URL and the entry file, relative to it, with `--path`:

```text
weir module add https://raw.githubusercontent.com/org/repo/<sha>/ --path lib/retry.weir --as retry
```

The root gets a trailing `/` if it lacks one; a root with a `?` or
`#` is refused. `--path` must be a relative path that stays inside
the root (no leading `/`, no `..` that climbs out), and it only goes
with a raw URL: the short form already carries the path after `//`.

Before writing anything, `add` checks that every file:

- is a `module` (only declarations)
- typechecks (the entry file is loaded with its imports, the way an
  import loads it)

If any check fails, nothing is written to `.weir/` and the lock is not
changed. The report line names the number of files and the entry's
members.

Then import the module by name anywhere in the project. `weir:` finds
it by searching upward for `.weir/`, the same way `#sig` does,
stopping at a `.git` directory or file or at the filesystem root (see
[project layout](#project-layout-weir)). So the import line is the
same at any directory depth, and it works the same way for a module
vendored outside any git repo:

```text
import "weir:retry" as Retry
```

### The library

Modules the weir project itself maintains live in one repo,
[github.com/weir-shell/lib](https://github.com/weir-shell/lib), one
file per module under `modules/`. A bare name vendors one of them at
its latest release:

```text
weir module add semver
```

Each module is tagged on its own, `<name>/v<semver>` (`semver/v0.1.0`,
`yaml/v0.2.3`): a tag names one module, and the tag list filtered to
the module is its changelog.

The bare add reads the repo's tag list and picks the highest stable
`semver/v*` tag by semver precedence (a prerelease only when no stable
tag exists), says which on stderr (`semver: latest is semver/v0.1.0`),
and vendors it. To pin, spell the version with its `v`:

```text
weir module add semver@v0.1.0
```

**Which weir a release needs.** Every library module names the oldest
weir it runs on in its first lines (`#weir 0.0.117`), and
`weir module available` shows it beside each release. An older weir
refuses the module at that line, at `add` and at import, so a bare
`weir module add semver` on an old weir says which weir the latest
release needs; `weir module available semver` then lists the releases
to pick an older one from.

The other direction has no line: a release made before a weir removed
something does not know it. The copy in your project fails inside its
own code, and the error names the module and the repair:
`weir module update semver`. When a weir release removes something a
library module uses, that module gets a new release on the same day,
with its `#weir` line moved to that weir; the older tags stay, for
the older weir.

From weir 0.1.0 on ([versioning](INSTALL.md#versioning)), a patch
release of weir never needs a new module release, and a removal is
announced one release ahead, so a module release that runs on both
sides of it comes first.

That's the same as
`weir module add github.com/weir-shell/lib//modules/semver.weir@semver/v0.1.0 --as semver`:
the name is the file and the import alias, and `--as` renames it as
usual (`weir module add semver --as sv` gives
`import "weir:sv" as Sv`).

Everything after resolving the name is the ordinary `add`. The lock
holds the raw URL at the full commit sha, not the tag, so a later `add`
of the same spelling re-reads the tag list; `verify` and `restore`
can't tell the two spellings apart.

- A spec with a `/` is never read as a library name.
- `semver@0.1.0` (no `v`) and `semver@` are refused, naming the
  spelling. A full 40-hex sha after the `@` is taken as is.
- There are no ranges and no branch to track: the latest release, or a
  tag.
- A name whose alias is a builtin module (`retry` → `Retry`) is refused
  as with `--as`; the library never publishes such a name.

Every library module is a single file with no imports, because a
vendored module can't import another vendored module yet (above).
The module list and the versioning rule are in the repo's README.

The first module is `semver`: parse, order and bump a version, with
`[<Ord n>]` on the parsed record's key so `Seq.sort`, `<` and
`Seq.max` follow the spec's precedence (build metadata is the one
field left unnumbered). Vendored as above and used from a release
script:

```text
import "weir:semver" as SemVer

let strip t = if Str.startsWith "v" t then t[1..] else t
let latest =
    git tag
    |> Seq.map strip
    |> Seq.choose SemVer.tryParse
    |> Seq.where (fun v -> not (SemVer.isPrerelease v))
    |> Seq.max
print (SemVer.toString (SemVer.bumpMinor latest))
```

`strip` is the consumer's leniency — the `v` of a git tag — named
where it lives; the module has none (`v1.2.3`, whitespace and `1.2`
are refusals, and `tryParse` turns each into `None`).

To update, run `add` again. It overwrites the file and prints the old
and new sha, and you review the change in the vendored file's diff. For
a module with imports it prints the old and new sha of each file that
changed, and deletes files the module no longer imports. If a vendored
file is modified or deleted, `verify` reports it and `restore`
downloads it again, at the commit in the lock.

The lock entry of a module with imports records the commit, the entry
file and every file's sha256. A lock with such an entry has
`"schemaVersion": 2`; older weir versions refuse to read it rather
than misread it. It's an error at the import when both
`.weir/modules/<name>.weir` and `.weir/modules/<name>/` exist, or when
a `.weir/modules/<name>/` has no lock entry (the lock names the entry
file).

`check --can` follows imports, so a vendored module's commands, file
writes and network access appear in **your** report, each at the
module's own `file:line`. You can see what a dependency is able to do
before running anything.

For a private repo, set `WEIR_TOKEN_GITHUB_COM` or
`WEIR_TOKEN_GITLAB_COM` (the host upper-cased, a dot as `_`, a hyphen
as `__`). A token is sent only over https. Only `add` and `restore` need the token; using
the committed file doesn't. Tokens are read from the environment and
never stored. A private repo without a token answers 401 on the ref
listing and 404 on the file, so weir's error mentions the token in
both cases.

Modules aren't signed. You decide to trust a module by reviewing its
code. From then on, the lock holds its hash, and your repo's history
records every change to it.

## Project layout: `.weir/`

A project that uses [signatures](#command-signatures),
[schemas](#yaml-schemas) or [remote modules](#remote-modules) grows
one directory:

```text
.weir/
  lock.json          # the lock: exact identity + hash for every vendored artifact
  sigs/<tool>.weir   # command signatures (weir sig add)
  schemas/<name>.json# JSON schemas (weir schema add)
  modules/<name>.weir# vendored modules (weir module add)
  modules/<name>/    # a vendored module with the files it imports
  types/<name>.weir  # generated, user-owned type modules (weir schema types — not locked)
```

A script finds its `.weir/` by searching upward from its own
directory and using the first one found. The search stops at a `.git`
directory or file (so git worktrees work) or at the filesystem root,
and if nothing is found, the error says what was looked for and where
the search stopped. One `.weir/` at the repo root serves every script
below it.

On Linux and macOS the `.weir/` found must belong to you, to root, or
to the owner of the directory the search started in. Another user's,
such as one left in a shared directory above your script, is refused
with an error that names it. It is never skipped in favour of one
further up.

In the lock, an entry's `path` is the one weir writes for its kind and
name: `schemas/<name>.json`, `modules/<name>.weir` (or
`modules/<name>` for a module with files), and a `.weir` file directly
in `sigs/`. An entry with another path is refused as hand-edited, and
so is a field holding a line break.

### Commit all of it

Check in the whole directory, including the lock, signatures and
schemas. That is the point of vendoring: `weir check` never downloads
anything, so CI checks against exactly what you committed. If a fresh
clone is missing a downloaded file, `weir lock restore` gets it back and
verifies its hash, but with `.weir/` committed you never need to.

### How it behaves

- **Checked in.** Everything is in your repo; nothing is downloaded
  during a check.
- **Exact versions.** Each file is locked to one exact version, never
  a range. Each file is tracked on its own; there is no dependency
  graph.
- **Signatures and schemas only affect checking.** Delete every
  signature and schema, and every script still runs exactly the same;
  they only change what `weir check` accepts.
- **Scripts opt in.** The mere presence of a `.weir/` directory never
  changes how a file is checked. A script opts in with `#sig` or
  `schema=`.

## Configuration

weir has very little configuration: one environment variable for
logging and one JSON file that only the REPL reads. Neither changes
what a script does, so a script behaves the same wherever it runs;
only its own file decides what it does.

### `WEIR_LOG`

`Log.trace`, `Log.debug`, `Log.info` and `Log.warn` write log lines
to stderr. By default you see `info` and `warn`; `WEIR_LOG` sets the
level for one run (`trace`, `debug`, `info`, `warn` or `off`):

```text
WEIR_LOG=debug weir script.weir    # turn the detail on
WEIR_LOG=off weir script.weir      # silence the log
```

A script can also set the level itself: `Log.setLevel Debug` applies
for the rest of the run, whatever `WEIR_LOG` said, and `Log.level ()`
reads the level in force. Both use the `LogLevel` type (`Trace`,
`Debug`, `Info`, `Warn`, `Off`), so a misspelled level is a check
error, and an `Env.load` field of that type reads `LOG_LEVEL=debug`
in any letter case. The setting belongs to the
script's own process; a command it starts still reads `WEIR_LOG`.

weir writes a few lines of its own at these levels: each `Http` send
at `debug`, with its headers at `trace`
([`Http` on the wire](GUIDE.md#http-on-the-wire)), and a nested
fan-out that its lower ceiling holds back, at `debug`.

`printerr` and `fail` always print, whatever the level. There is
deliberately no `Log.error`, because an environment variable should
never be able to hide an error message. Logging never writes to
stdout, so stdout is the same at every level.

### The REPL config

The REPL reads its settings from `$XDG_CONFIG_HOME/weir/config.json`
(`~/.config/weir/config.json` if `XDG_CONFIG_HOME` isn't set;
`%APPDATA%\weir\config.json` on Windows). Nothing else reads this
file.

| key | default | meaning |
|---|---|---|
| `historySize` | `5000` | entries kept |
| `historyDedup` | `true` | remove duplicates and keep the latest, so each entry appears once, most recent last |
| `historyPath` | `<state>/weir/history` | where history lives (`$XDG_STATE_HOME`, `~/.local/state`, or `%LOCALAPPDATA%`) |
| `finderFlags` | `["--height", "40%", "--reverse"]` | extra arguments for fzf: the `Ctrl+R` search, `#find` and Tab |
| `tabFinder` | `false` | `true` makes Tab over several candidates open fzf, when it is installed, in place of the plain listing. `WEIR_TAB_FINDER=0` in the environment turns it off for one run |
| `echoElems` | `100` | how many elements of a lazy seq the REPL prints ([the REPL](repl.md)) |
| `types` | `false` | `true` shows types in the REPL echo (`2 : int`); `#types` overrides it for the session ([the REPL](repl.md#what-the-echo-shows)) |

An unknown key gets a warning suggesting the closest valid key, so
a typo doesn't silently do nothing. If the file is missing or can't be
parsed, the defaults apply.

The REPL also loads an optional [init file](repl.md#the-init-file)
from the same directory. It holds your own declarations (functions, a
custom prompt), `#alias` lines, and a `#session` block for settings.

weir also honors [`NO_COLOR`](https://no-color.org) everywhere: it
turns off color in the REPL and the checker. Piped output is always
plain.
