# The weir REPL

`weir` with no arguments starts the REPL. There you can use short
unqualified names like `map` and `where` (scripts need the qualified
names), every value is echoed back, and Tab completion and history
work as you'd expect. `Ctrl+D`, `#quit` or `quit` exits.

For a tour, see the [guide](GUIDE.md#the-repl). This page covers the
details, and the [FAQ](FAQ.md) answers the common questions about
init.weir, the prompt and completion.

### Ctrl+C

At an idle prompt `Ctrl+C` abandons the current line. While an entry
runs, it stops what the entry is waiting on and returns to the prompt:
a command, a sleep, a `poll` or `retry` wait, a lock, an Http request,
a `Self.prompt` (which takes no input), `Proc.wait`, or the rest of a
`pmap` or `piter`. The prompt shows `↳ exit 130 (SIGINT —
interrupted/cancelled)`.

- A foreground command dies of the terminal's SIGINT, with the message
  a script would give. In a fan-out no new arm starts, and an arm
  whose command died of the `Ctrl+C` counts as the interrupt, not as a
  failure.
- An entry of several statements is one evaluation: a `Ctrl+C` or a
  failure ends all of it.
- `within` scopes close as on any error. An `always` block runs as
  written unless you press `Ctrl+C` again.
- Computation stops too: every function and builtin call is a point
  where `Ctrl+C` lands, and so is a long range, so
  `Seq.initInfinite id |> Seq.toList` returns to the prompt.
- A `Ctrl+C` that cuts a `within serve` handler is not a failure: its
  connection closes unanswered and nothing is recorded.

A foreground command stuck reading stdin ends with `Ctrl+D` twice: the
first delivers the partial line (mid-line, `Ctrl+D` is not end of
input), the second, on the now-empty line, is end of input.

A `repeat`, or a scope held by `until stopped`, is the exception. The
first `Ctrl+C` asks it to stop: the loop finishes its iteration (the
scope closes normally) and the prompt returns. A second `Ctrl+C` stops
it at once. The next `repeat` you type runs as usual.

### Directives

A line starting with `#` is an instruction to the tooling, not part of
the language. The file directive (`#sig`) is read at check time;
session directives (`#help`, `#quit`) run immediately. The
[reference table](reference/lexical.md#directives) lists where each
directive is used.

## Tab completion

Tab completes the word under the cursor: module members, record
fields, keywords, bindings, and, where a command can go, the programs
you can run. A command can go at the start of a statement *or right
after `=` in a top-level `let`*, so `let svc = kubect<TAB>` completes
like a bare `kubect<TAB>`.

The words after a command complete as arguments: subcommands, flags
and flag values when the command has a signature, otherwise directory
entries, or session bindings after a `$`.

Coloring follows the same rule: the command word is colored as you
type, so in `let svc = kubectl …` the color of `kubectl` shows whether
it resolves. Session [aliases](#alias-command-head-aliases) are
recognized in both places, for coloring and for Tab. A command starting
with `^` completes from PATH only, skipping bindings and aliases.

Completion never runs anything. At most it reads a directory, a
signature file, or a cached PATH entry.

A file name, a program name or a variable name is inserted as text
that means that name where the cursor is: quoted as an argument when
it holds a space, escaped inside a string. A name that cannot be
written there is not offered and has to be typed: one with a line
break anywhere, one with a quote inside a `"""` string, one with a
brace inside a `$"""` string. In a comment, a text block or a yaml
block only plain names are offered.

**At an empty prompt.** Tab types `#help`, not a list of everything;
Enter then shows the directives. `#` and Tab lists the directives.
Once you start typing you get the usual filtered list. Tab in an
argument position still lists the directory.

**Record fields through a pipe.** A record piped into `_.` or a lambda
parameter completes its fields, like a bound `r.`: `r |> _.`, `raw |>
from yaml Pod |> _.`, `… |> (fun row -> row.`. This is where `#infer`
helps most: once a record has a type, its fields complete wherever the
value goes.

**`#help` names.** `#help Pat<TAB>` offers every name `#help` can
document with that prefix: modules, types (including those from
`#infer`) and top-level forms. `#help Module.<TAB>` completes that
module's members. Anything you can `#help`, you can complete.

**Map keys.** A map's keys are data (such as `data: seq<string *
string>` from `#infer`), so completion reads them from the value you
already have. Type the opening quote of the key after a piped
`Map.get`, `Map.tryGet` or `Map.has` (`d |> Map.tryGet "Cor<TAB>`) and
the matching keys of `d` complete inside the quotes. You type the
closing quote.

The value on the left must be a plain session binding (`it` counts)
that is already computed: a map, or a list of pairs. Completion
never evaluates anything, so a pipeline on the left
(`cm |> from json … |> _.data |> Map.tryGet "`) completes nothing:
finding its keys would mean running it. Bind it first (`let d = …`).
A lazy seq is never read, for the same reason.

**Command arguments from a signature.** With a signature for `git`
(`weir sig add git`):

- `git com<TAB>` gives `git commit`
- `git commit --am<TAB>` gives `--amend`
- after a flag that takes a value (`--file <TAB>`, `--color=<TAB>`) you
  get paths for a file, the choices the signature lists, or nothing

The signature is looked up by command name: the project's
`.weir/sigs/` first, then `$XDG_CONFIG_HOME/weir/sigs/`, where
`weir sig add --global git` puts one for every directory. It works
after `^`, after `NAME=value` prefixes, in a pipeline stage and after
`let x =`. A session [alias](#alias-command-head-aliases) completes as
what it expands to: with `#alias co = git checkout`, `co -<TAB>` offers
checkout's flags. See
[signatures drive Tab completion](tooling.md#signatures-drive-tab-completion).

**`$` splices.** In a command argument, `$` completes the bindings in
scope: `az … --location $l<TAB>` offers every binding starting with
`l`, such as `$location`, including a `for` variable, a function
parameter or a `let` in the same block. An argument without `$`
completes paths only.

**Several candidates.** Tab extends the word as far as the candidates
agree and then lists them. With `"tabFinder": true` in the
[config](tooling.md#configuration) and [fzf](#weir-and-fzf)
installed, Tab opens fzf over the candidates instead: type to narrow
them, Enter inserts the one you picked, Esc leaves the line as it
was. A side pane shows what the highlighted candidate is: a member's
`#help` text, a binding's type, or where a program lives. Files and
directories show no pane, and nor do flags or the values a tool
supplies.

**Long lists.** Without the finder, Tab extends the word as far as the
candidates agree and then lists them all in
columns that fit the terminal; past 200 it counts the rest. At the
start of a command the candidates are colored as they would be once
typed: programs on PATH bold blue, weir names and modules bold.

**Type names.** Where a type is written, Tab offers type names: after
`from json`, `from toml` and the other adapters, only the types that
can actually be read there; in a `type` declaration, the built-in names
and your own. `M.<TAB>` lists an imported module's types with its
members, and a validated type completes to `T.create`.

**Paths.** In an expression a path completes quoted, because a bare
path isn't a valid weir expression: `File.read ./x<TAB>` and
`File.read x<TAB>` give `File.read "./x"` and `File.read "x"`. Outside
a path parameter or a command's arguments, file names aren't offered.

As a command argument (`cat ./x`, `ls ./dir`) it stays unquoted,
unless a character would split or end the word: `cat my<TAB>` gives
`cat "my file.txt"`.

If you already typed the opening quote (`File.read "./x<TAB>`), the
completion goes inside it without a second quote, escaped for that
kind of string: `\"` in `"…"`, `""` in `@"…"`, `{{` in `$"…"`. A
directory keeps its trailing `/` inside the quotes. Tab again continues
the same path, spaces included: `cat "dir with space/<TAB>`.

A path glued to a flag (`--file=my<TAB>`) offers only names that need
no quotes: weir can't quote half a word, so type the quotes around the
whole word yourself.

A leading `~` completes to your home directory's literal path:
`cat ~/.con<TAB>` becomes `cat /home/you/.config/`, and `cd ~<TAB>`
becomes `cd /home/you/` (a statement `cd` takes its argument like a
command), so the line shows exactly what will run. In an expression the
path is quoted: `File.read ~/.b<TAB>` gives `File.read "/home/you/.bashrc"`.

After `import`, a path completes quoted and lists only directories and
`.weir` files: `import li<TAB>` gives `import "lib/"`.

**Options.** After `retry`, `poll`, `repeat`, `within serve s` or
`within lock "p"`, Tab offers the option keys you haven't given yet:
`repeat int<TAB>` gives `repeat interval=`, and `within serve s
<TAB>` lists `port=`, `maxConcurrent=`, `bodyTimeout=`, `maxBody=`
and `handler=`. A `yaml` marker offers `patch`, `by=` and
`schema=`, in the order they're written. Below a `within` block,
`until <TAB>` offers `stopped`.

A buffer with more lines than the terminal has rows shows the lines
around the cursor and scrolls as you move through it. Running or
abandoning the entry prints all of it.

## What the echo shows

At a terminal, how a value is echoed depends on its type:

- a seq of records: a table with a bold header and a dim rule, fitted
  to the terminal width (the widest column is cut to fit)
- a seq of tuples: the same table, its columns headed by position
  (`0`, `1`, …)
- a seq of strings: its lines
- a record too wide for the terminal: one field per line, the names
  aligned; a field that is still too wide opens below its name (a
  nested record as its own fields, a seq of records or tuples as its
  table, any other seq one element per line). A record that fits
  stays on one line
- a named function: a short help entry (below)
- anything else: a literal

A note follows when a seq hasn't been fully evaluated.

### Types in the echo

The echo doesn't show types by default: `2` echoes `2`, `let x = 5`
echoes `x = 5`, and a statement that returns nothing (`print "a"`)
echoes nothing after its output.

- `#types on` adds them for the session: `2 : int`, `x : int = 5`, and
  a `: seq<string>` line under a seq's lines. A unit value still echoes
  nothing.
- `#types off` drops them; `#types` alone shows the setting.
- `"types": true` in the [config](tooling.md#the-repl-config) turns
  them on at startup; the directive overrides it.
- Piped output always shows types.

Type variables in the type line are renamed to `'a`, `'b`, …; error
messages use the checker's internal names instead. `NO_COLOR` turns
off the styling.

### Modules

A module's name alone (`Bytes`) shows what `#help Bytes` shows. If
that is taller than the terminal you get the member names in columns
and a line pointing at `#help Bytes` for the descriptions.

### Functions and `let`s

A **named function** echoes what `#help` would show:

- a builtin: its qualified signature plus the first line of its doc
  (`find` shows where it lives, `Seq.find`)
- a function defined in the session: `name : type` (with or without
  `#types`) plus a dim line with the first line of its definition (the
  latest one, if redefined)
- a named function given only some of its arguments: its signature
  with the supplied parameters as bare names, then a line saying what
  is bound and what is still missing. If the last argument came in
  through `|>`, the line says which parameter the piped value became:

  ```
  weir> "msg" |> Str.toUtf8 |> Bytes.hmacSha256
  Bytes.hmacSha256 key (msg: Bytes) : Bytes
  partial application — the piped value is key; still needs msg
  ```

- an anonymous or composed function: `<fun> : ty`, since it has no
  name

A `let` echoes the value's lines (or table) first, then a line with
the name (and the type, with `#types on`) and the note about
unevaluated seqs. The name line always comes after the value, so a
cut-off value never looks like data silently went missing: you see
where it was cut, then the note saying so and how to see the rest
(`Seq.toList`).

### Command-backed `let`s

A `let` bound to a command isn't run by the echo. The binding is lazy,
as in a script, so the echo shows only its name and how to run it.
Typing the name runs the command and prints its output, every time:

```
weir> let pods = kubectl get po -A
pods (command-backed — runs on each use; type pods to run it)
weir> pods
…the pods…
weir> let snap = kubectl get po -A |> Seq.toList
…the pods…
snap (list)
```

So `let cleanup = rm -rf build` deletes nothing until you type
`cleanup`. The same holds for a `let` that reads such a binding
(`let running = pods |> Seq.where …`).

An eager right-hand side (`|> Seq.toList`, `| line`, `| text` and the
other reifiers) has already run when the `let` is evaluated, so its
value is echoed as usual, and a list says `(list)` — with `#types on`
its type reads `list<…>` instead. A lazy seq that doesn't run commands
gets no note. At a terminal, these notes and the truncation note share
one pair of parentheses; piped output never includes them. In a script, the
checker warns when a command-backed binding is used twice.

## Seeing all of the output

The echo is only a preview. There are three ways to see a result:

- the **echo**, for a quick look. By default it shows up to 100
  elements of a lazy seq — at a terminal, piped and in `weir -e`
  alike — which is enough for typical command output
  without a `Seq.toList`. A long string is cut short with `…`; print
  it to see all of it.
- **`|> print`**, which shows everything, one element per line. For a
  seq of anything other than strings, use `|> Seq.map show |> print`.
- a **bare command**, which streams its output live, as the program
  produces it.

`#echo` changes the echo's limit for the session: `#echo 25`, or
`#echo all` for no limit (an infinite seq will then hang). `#echo` on
its own shows the current limit, and `echoElems` in the config sets
the starting value. A list is echoed in full (a range and two lists
appended, which are not stored, are clipped like a seq); the limit
applies to lazy ones. It applies to a piped session too.

## Help

`#help` lists the directives. `#help modules` lists the modules, one
per line with a short description: the built-in ones first, then the
modules you imported, each with the first line of its doc (or its file
when it has none). `#keys` lists the editor's
[key bindings](#multi-line-editing).

- `#help Seq` lists one module's members, one per line, each with the
  first line of its doc, cut to fit the terminal.
- `#help Seq.collect` shows one member's full doc.
- A short name such as `#help map` shows the same doc and says which
  member it stands for (`map is Seq.map`).

It's the same doc editor hover shows, and the one-line summaries are
its first line.

At a terminal, `` `code` `` in the docs is shown colored, without the
backticks. The signature line and the example are colored too: in the
signature the name is bold, types are yellow and punctuation is dim,
and the example is colored the same way as the input you type at the
prompt. When output is piped, or with `NO_COLOR`/`TERM=dumb`, there is
no coloring: the backticks stay, so you can still see where code
starts and ends.

`#find [query]` does a fuzzy search over all of it. With fzf
installed, at a terminal, every module (`Seq — summary`), member
(`Seq.map — summary`) and type (`Completed — summary`) is listed in
fzf with a **live preview** of the
selected name's full doc. Enter prints the `#help` output for the
selection; Esc returns to the prompt.

Without fzf, or when piped, `#find query` filters the same lines by
case-insensitive substring, and never asks you to install fzf.

The preview runs `weir --repl-doc <name>` in the background, which
prints exactly what `#help <name>` would. It covers builtin docs only
and evaluates nothing.

## History

`#history` shows the session's history, starting with the **file
path**: `history at <path> (N entries)`, so you can `cat` the file
directly. `#history` alone prints every entry, numbered; `#history 20`
shows the last twenty. A multi-line entry is joined with `⏎` onto one
line, as in history search, so you can still grep it.

The file is at `$XDG_STATE_HOME/weir/history` (otherwise
`~/.local/state/weir/history`; `%LOCALAPPDATA%\weir\` on Windows).
`Path.stateHome ()` gives that base directory in a script. The file is
created with mode `0600`, since a REPL line can contain a secret.

- In a piped session (`printf '…' | weir`), `#history` shows the file
  plus that session's lines, which aren't saved.
- With no usable home (`HOME=` empty, or the file can't be written),
  the REPL still starts with history off for that session, and one note
  says why.

History keeps each entry once: when you enter a command again, it
moves to the most recent position and the earlier copy is removed. So
Up-arrow, `#history` and `Ctrl+R` each show a command once
(duplicates already in the file are merged when it loads). Turn this
off with `historyDedup = false` in the
[config](tooling.md#configuration).

A line in the history file that is not valid UTF-8 (say, written by
another tool) is left out of history — Up-arrow, `#history` and
`Ctrl+R` never show it — and one note names the first such line. The
REPL never changes it: whenever it rewrites the file, that line is
written back byte for byte, in its place.

## The last result: `it`

Every expression and command sets `it` to its result, even when the
result is unit (as in F# Interactive). So the result of the pipeline
you just ran is one word away:

```
weir> kubectl get po -o json |> from json Pods |> _.items
weir> it |> Seq.map _.name
```

A `let` binds only its own name: `let o = 10` leaves `it` alone, as
`let o = 10;;` does in F# Interactive. Directives never change it, and
in a new session `it` isn't defined yet.

`it` exists only in the REPL; scripts and `-e` don't have it, just as
they don't have the short unqualified names. The name comes from F#
Interactive and ghci. `_` wasn't an option: it already means the
`_.field` shorthand and the `let _ =` discard.

At a terminal, a bare command writes straight to the terminal, so its
colors are kept and weir never sees the output. Its value is
therefore `()`, and that is what `it` is set to.

When such a command exits nonzero, the REPL shows a dim `↳ exit N`
line and the next prompt turns red, instead of printing a red error.
The output has already been shown and the session carries on, much
like `$?` in a shell.

The nonzero exit still *raises*, though. In a script it stops the
script. Inside a value (`$(cmd)`, a reifier, a binding) you see the
full `error:`, because there the failure interrupted a computation.
To get a nonzero exit as a value, use `cmd | exitCode` or
`cmd | complete`.

Using that unit `it` where a value is needed is an ordinary type
error, and the error shows how to capture the command instead, using
the exact command you ran:

```
weir> kubectl get po -A -o yaml
…the pods, live…
weir> #infer it |> from yaml as Pods
#infer: the source has type unit; the adapter needs seq<string> (a captured JSON/YAML sample)
to capture: let x = kubectl get po -A -o yaml
```

## `#infer`: draft types from a sample

Exploring an unfamiliar JSON/YAML document (or a kubectl-style
aligned table) normally means writing out its shape by hand. `#infer`
drafts the types for you from a sample:

```
weir> let raw = kubectl get po -o json
weir> #infer raw |> from json as Pods
defined: Pods, Metadata, Status (3 types)
weir> raw |> from json Pods |> _.items |> Seq.map _.⟨TAB⟩
```

`#infer <source> |> from <json|jsonl|yaml|table|csv> as <Name>` reads as
the language does, with `as <Name>` where the type would stand. It
evaluates the source once, parses it in that format, derives named
`type` declarations from it, and adds them to the session as if you
had typed them. After that, `from json Pods` checks and field
completion works.

- The last result is `it`, so `#infer it |> from json as Pods` drafts
  from whatever you just looked at.
- Two older spellings still work and print a note saying what to write
  instead: without the `|>` (`#infer raw from json as Pods`), and
  without a source (`#infer from json as Pods`, which read `it`).
- For a top-level array (or `from jsonl`), `Name` is the element type,
  and you read the value as `seq<Name>`.
- `from table` drafts the row record from the header and each column's
  cells. A column with empty or `<none>` cells becomes an `Option`, with
  a note. The value reads as `seq<Name>`.

The one-step form drafts the types *and* binds the parsed value:

```
weir> #infer let po = kubectl get po -o json |> from json as _
defined: Type1, Metadata, Status (3 types)
po : Type1 = { items = …; count = 3 }
weir> po.items |> Seq.map _.⟨TAB⟩
```

`#infer let <x> = <source> |> from <fmt> as <Name|_>` runs the source
exactly once and uses that one sample both to infer the types and to
bind the value. Nothing runs twice (no `Seq.toList` needed), and you
don't need a third statement repeating the name.

- `as _` names the top-level type automatically (`Type1`), the way
  nested types are always named. It works in the two-step form too.
- A top-level array is bound as `seq<Name>`.
- If the sample's top level is a scalar or a map with data keys,
  `#infer` defines what types it can and binds nothing; the notes show
  how to read the value.

`#save` writes out the explicit form, the `type` declarations plus
`let x = source |> from <fmt> Name`, never the directive line. The
one-step form is a REPL convenience; the saved file is ordinary weir
that `weir check` accepts. In a script, `from json as Name` is a check
error that tells you to declare the type, and how to draft it with
`#infer`.

The result is ordinary `type` declarations that you own and can edit.
Like `weir schema types`, `#infer` generates types once, up front;
nothing is inferred at check time (`check` never evaluates anything, and
`from json` never guesses a shape).

Array elements are merged: the element type has every key seen in any
element, and a key missing from some elements becomes `Option<T>`. So
one sample of a Kubernetes List reveals the optional fields that
differ between its items. Where the sample doesn't settle a question,
`#infer` prints a note rather than guessing:

- an empty array becomes `seq<string>`
- a null field becomes `Option<string>`
- a key whose type differs between elements gets the first element's
  type, and the note asks you to check it

When the format has a published JSON Schema, generate the types from
that instead: [`weir schema types`](tooling.md#types-from-a-schema) reads
a locked schema and knows what no sample can, such as which fields
are required, `additionalProperties`, and the definition names.

### Objects with data keys

An object whose keys are data rather than field names is drafted as a
map, `seq<string * V>`, with a note. That happens when all its values
have the same shape and either:

- most of its keys don't look like identifiers (Kubernetes
  `labels`/`annotations`, with dots, slashes and dashes; a reserved
  word like `type` still counts as an identifier), or
- its keys differ between elements of the same array (a ConfigMap's
  `data`).

Map keys are data, so no `[<Wire>]` is drafted; read them as pairs
(`cm.data |> Seq.tryFind (fun (k, _) -> k == "Corefile")`). Both
`from json` and `from yaml` support this shape.

An object with identifier keys that are the same in every element,
like `metadata`, stays a record. An empty `{}` is drafted as
`seq<string * string>`, a map with no entries, with a note: with no
values to go on, the value type defaults to string.

### Names

A drafted type name never reuses a name already in the session,
whether a builtin (`Secret`, `DNode`, `Duration`, …) or a type you
declared. A Kubernetes volume's `secret:` object would otherwise draft
`type Secret`, and every `secret: Secret` field would then mean the
builtin `Secret` (which `from yaml` refuses to read). So `#infer`
prefixes the parent's name (`VolumeSecret`) and notes the rename. The
name you give with `as` is never renamed: `#infer … as Secret` is
refused and asks you to pick another name.

A key that isn't a valid weir field name never breaks the draft (a
map needs no field names at all, since its keys are data). In a
record:

- a key that isn't an identifier, or is a keyword, gets a derived field
  name with `[<Wire "the-key">]` on it (`k8s-app`→`k8sApp`,
  `in`→`inField`; no keyword can be a field name)
- an empty-string key can't be a field name and `[<Wire>]` doesn't
  accept it, so it's dropped with a note (reading ignores the extra
  key)

### When a draft doesn't check

If a drafted type still fails to check (say the sample had the same
key twice), `#infer` shows the `line:col` within the drafted type and
prints the offending line with a caret, like any parse or type error:

```
weir> #infer sample |> from json as Pods
#infer: a drafted type did not check at line 1, col 1: duplicate field 'a'
  type Pods = {
  ^
```

You can see exactly which generated field is wrong and fix the sample
(or hand-edit once you `#save`).

The same inference is available as a function outside the REPL:
`sample |> Json.inferShape |> print` (and `Yaml.inferShape`,
`Table.inferShape`) returns the declaration text.

## `#save`: distill the session to a script

`#save <path>` writes the session's reusable definitions to a file.
The session is scratch space; the file is what you keep. You use
`#infer` to explore and `#save` to keep what you found.

The file gets:

- the `type` declarations, including the ones `#infer` added
- the named `let` bindings, with their original multi-line source (so
  a heredoc keeps its newlines). A name defined more than once is
  saved in its latest form, and an earlier form that a saved line still
  reads is saved too, so a chain like `let xs = [1; 2]` then
  `let xs = xs |> Seq.map …` is kept whole, as is a `g` that calls an
  `f` you redefined later. A type is saved in its latest form only; a
  value built from an earlier declaration of it is dropped with the
  note below.
- the imports, with relative paths written out absolute (they meant
  the session's directory, not the saved file's)

Expressions that were only echoed are left out. Short unqualified
names are replaced with qualified ones (`map` → `Seq.map`,
`startsWith` → `Str.startsWith`), and the result is formatted. A name
of your own is left alone wherever it is in scope: the parameter in
`fun head -> head`, a `let` inside a block, a name a `match` arm or a
`for` binds.

The file always passes `weir check`:

- A statement that depends on something only the session has (such as
  `let x = it`, where `it` is the result of an echoed line) is dropped,
  and `#save` notes how many were dropped.
- A binding nothing in the file reads is kept with a `_` added to its
  name (`let _total = …`, or `let (a, _b) = …` inside a pattern), so the
  unused-binding check accepts it.

`#save` also expands [command aliases](#alias-command-head-aliases),
since scripts don't have them. Each saved line's command is rewritten
to the real command: `let pods = k get po` is saved as
`let pods = kubectl get po`, and `kb overlays/prod` as
`kustomize build overlays/prod`. Only the command word itself is
rewritten, so a `k` in a string or an argument is left alone. The
saved script contains no aliases and passes `weir check`.

## Importing at the prompt

`import` works at the prompt as it does in a script:

```text
weir> import "./tools.weir" as X
module X imported (2 members: hi, v)
weir> X.hi ()
"hi" : string
```

A relative path resolves against the session's current directory
when the import runs, so `cd` first and then import. `weir:<name>`
finds the nearest `.weir/` above that directory. A `~/` path is not
expanded, as in scripts; write the absolute path.

The module rules are a script's: only a file starting with `module`
can be imported, nothing runs a command while it loads, the whole
module is checked before anything is bound, and only members with a
signature are visible. An import that fails binds nothing.

Running an import again re-reads the file, so after editing a module,
repeat the import to get the new types and values (the echo says
`reloaded`). Importing under a different alias binds the new alias
and keeps the old one, as a new `let` leaves earlier ones alone.
`#help X.member` shows the member's `///` doc, and `X.` completes the
members with Tab.

The import lasts for the session. `#save` keeps it, with the path
written out absolute, so the saved script imports the same file.
To import a module in every session, put the import in the
[init file](#the-init-file).

## The prompt and the colors

The prompt turns red after an entry that fails, and returns to normal
after the next one that succeeds. A nonzero exit that you asked for
as a value (`cmd | exitCode`, `| complete`) is not an error, so the
prompt stays normal. weir has no global `$?`; the color only shows
errors.

Input is colored as you type: keywords, strings, comments, numbers and
the command markers. The command word is colored by what it resolves
to: bold for a known binding or builtin, blue for a program found on
PATH, and red if it would fail. A red command word lets you catch a
typo before pressing Enter. `NO_COLOR` is honored, and piped sessions
are always plain text.

When an entry waits on weir itself for more than half a second (a
`Duration.sleep`, an `Http.send`, a `retry` or `poll` delay), a
spinner on stderr names what it is waiting for, and is erased before
anything else prints. It never draws over a running command, and it is
the REPL's alone: scripts and `weir -e` stay silent through the same
waits.

## The init file

`init.weir` beside the [config file](tooling.md#configuration)
(`$XDG_CONFIG_HOME/weir/`, else `~/.config/weir/`; `%APPDATA%\weir\`
on Windows) is loaded before the first prompt.

Like a module, it may contain only declarations (`type` and `let`) and
[imports](reference/modules.md), plus
[`#alias`](#alias-command-head-aliases) lines and one `#session` block
for settings a declaration can't express. An imported module's members
are available in the session as `Alias.member`. It follows the script
rules, so bare names like `map` or `where` are refused (write
`Seq.map`); those are for typing at the prompt.

The file must start with `#init` on its first line; the REPL refuses
to load it otherwise. Any file starting with `#init` is checked as an
init file *wherever it is*. So you can keep it in a dotfiles repo,
with full editor support (`#session` and `#alias` are recognized and
the declarations are checked), and symlink it into place:

```text
ln -s ~/dotfiles/weir/init.weir ~/.config/weir/init.weir
```

Imports resolve from the file's real location, so with that link,
`import "./prompt.weir"` loads `~/dotfiles/weir/prompt.weir`.

The REPL loads only `<configHome>/weir/init.weir`. Which init file
loads never depends on the current directory, so a stray `init.weir`
in a cloned repo is never loaded automatically. An init file can't
be run as a script: `weir init.weir` refuses it.

An example:

```text
#init

#session {
    cwd = "/home/me/work"
    logLevel = "debug"
    echoCap = 50
    env = [
        "EDITOR", "hx"
    ]
}

/// push the current branch and set upstream
let pu () = git push --set-upstream origin HEAD
```

The `#session` keys:

- `cwd` — the directory to start in, applied before the first prompt
- `env` — a `seq<string * string>` set into the process environment
  once, so `Env.vars`, every started process, and `within env` all
  see it. An entry adds or overrides a variable; it can't unset one
- `logLevel` — the same levels as `WEIR_LOG`, parsed the same way
- `echoCap` — a permanent `#echo` limit; it takes precedence over the
  config file's `echoElems`
- `prompt` — see below
- `continuationPrompt` — a string shown at the start of the second and
  later lines of a multi-line entry, in place of the default dim `∙`;
  see [below](#the-continuation-prompt)

A misspelled key gets a suggestion for the closest one. The values
can't run commands, and every value but `prompt` is read before the
file's declarations, so it can't name them either. Write it inline:
`"HOST", File.read "/etc/hostname" |> Seq.exactlyOne` (a file read
isn't a command). `weir check` on the init file reports all of this.

A `let pu () = …` is a function with no arguments, not a command
alias. Functions can take parameters and span several lines, but you
have to call them with `()`, and they don't accept command-line
arguments. When you want a short command name that passes its
arguments straight through, like `k get po`, use `#alias` (below).

A `let` can hold a command: `let gl = git log --oneline -n 10` binds a
lazy value, so nothing runs while the file loads, and typing `gl` runs
it, every time. It runs in the directory you're in when you use it, so
`gl` logs the repo you've `cd`-ed into; only a command written inside
`within cd`/`within env` keeps that scope.

A `let` that would run its command at load is refused with the reason:
a reifier (`| line`, `| text`, `| succeeds`…), `|> Seq.toList`, or
passing the command to a function. Wrap those in a function, as with
`pu` above.

Loading is all-or-nothing, which is safe because nothing in the file
runs while loading. If the init file has an error, the REPL prints it
with its location plus `init: not loaded`, and the session starts
without any of it: no `#session` setting (`cwd`, `env`, `logLevel`, …)
stays applied, whichever part failed.

- Every bad `#session` value is reported, not just the first.
  `weir check` on the init file reports the same value errors (code
  `session-value`) for values written literally.
- An init file takes `#init`, `#session` and `#alias` lines; any other
  directive is an error.
- A successful load prints nothing, and neither does a missing init
  file. Only failures are reported.
- `#help` on a name from the init file shows its `///` doc.

### `#reload`: read the init file again

After editing the init file, `#reload` reads it again without leaving
the session:

```text
> #reload
init: reloaded (/home/ada/.config/weir/init.weir)
```

The file loads over the session as it is. Its names are bound again, so
a name you also bound at the prompt now has the file's value; its
aliases and `#session` settings apply. Whatever the file no longer
holds stays as it was: a name, an alias or a setting is not taken
back. `cwd` is where a session starts, so a reload leaves the working
directory alone.

A reload is all-or-nothing too. If the file has an error, the REPL
prints it with its location plus `init: not reloaded`, and the session
keeps every binding and setting it had.

### `prompt`: your own prompt

`prompt` takes a string, or the name of a `unit -> string` or
`PromptStatus -> string` function declared in the same file.

`PromptStatus` describes how the last entry went:

- `ok` is `true` when it succeeded. A bare command's nonzero exit
  counts as a failure; an exit you asked for as a value, with
  `| exitCode` or `| complete`, is not an error and counts as success.
- `exitCode` is that bare command's exit code (`Option<int>`; `None`
  in every other case).
- `elapsed` is how long the last entry took to run (a `Duration`,
  from pressing Enter until it finished; `0ms` before the first entry).
  A blank or comment-only line leaves it as it was.

So a custom prompt can color itself red or green where the default
prompt would turn red, show the code the way `↳ exit N` does, and show
how long a slow command took. This one adds the time when it is over
two seconds:

```text
let prompt st =
    let took = if st.elapsed > 2s then $"took {st.elapsed} " else ""
    $"{took}weir> "
```

Write the parameter without a type and read its fields (`st.ok`,
`st.exitCode`, `st.elapsed`). The init file has no signatures, so the
function's type is inferred from the fields it uses, and it's accepted
as long as `PromptStatus` has every field it reads.

One catch: `exitCode` is an `Option<int>`, so `st.exitCode == 0`
doesn't check here: it asks for a status whose `exitCode` is an `int`.
Match on it (`match st.exitCode with | Some n -> … | None -> …`), use
the `Option` functions
(`st.exitCode |> Option.map show |> Option.defaultValue ""`), or read
`st.ok`.

The function may run commands. It is called once each time the REPL
reads an entry (never on every keystroke), after the previous entry
has finished. Because `prompt` refers to your declarations, it is
checked after they are defined.

An example that shows the current directory and git branch:

```text
let sigil () =
    let dir = pwd |> Path.fileName
    let g = git branch --show-current | complete

    let branch =
        if g.exitCode == 0 then
            g.stdout |> Seq.tryHead |> Option.defaultValue ""
        else
            ""

    let tag = if branch == "" then "" else $" ({branch})"
    $"≋ {dir}{tag}> "

#session {
    prompt = sigil
}
```

That shows `≋ weir (main)> ` inside a repo and `≋ tmp> ` outside
one; `| complete` keeps `git` from raising an error outside a repo.

You can use colors in the prompt:

- Color escapes (SGR) don't count toward the prompt's width, and a
  reset is added at the end so the color doesn't spill into what you
  type.
- Other escape sequences (window title, clipboard, hyperlinks) are
  removed.
- Newlines and other control characters become spaces, and the
  continuation prompt is padded to the same width.

If the function raises, the REPL falls back to the default `weir> `
and says so once on stderr; later failures in the same session are
silent.

To put something in the terminal's window title, call `Term.setTitle`
from the function. It writes the title straight to the terminal as a
side effect, before the prompt is drawn, so it is not part of the
returned prompt and doesn't affect its width:

```text
let sigil () =
    Term.setTitle $"weir: {pwd}"
    $"≋ {pwd |> Path.fileName}> "

#session {
    prompt = sigil
}
```

The title then follows `cd` on every prompt. Control characters and
escape sequences in the title are dropped (so a directory name can't
smuggle in another escape), and it's cut to 256 characters. With no
terminal, `Term.setTitle` does nothing; on Windows it sets the console
title.

Two limits:

- A session with redirected input always uses the default prompt, so
  your function doesn't run there.
- The default prompt's red error color ([above](#the-prompt-and-the-colors))
  doesn't apply to a custom prompt; it chooses its own colors.

### The continuation prompt

The second and later lines of a multi-line entry start with a dim `∙`,
lined up under the end of the prompt. `continuationPrompt` replaces it:

```text
#session {
    prompt = sigil
    continuationPrompt = "\e[90m│\e[0m "
}
```

It is always exactly as wide as the prompt, so the lines of an entry
stay aligned:

- Shorter text is placed at the right, under the end of the prompt.
- Longer text is cut to the prompt's width, and loses its color.
- The same cleaning as the prompt applies: color escapes are kept and
  don't count toward the width, other escape sequences are removed,
  and control characters become spaces.

It is a plain string, not a function, and like the prompt it doesn't
apply to a session with redirected input.

### A prompt from a vendored module

A prompt someone else wrote, like the
[starship port](https://github.com/weir-shell/ports/tree/main/starship),
can be [vendored](tooling.md#remote-modules) next to the init file
instead of cloned. Run `add` in the directory that holds `init.weir`:

```text
cd ~/.config/weir
weir module add github.com/weir-shell/ports//starship/starship.weir@main --as starship
```

`add` uses the nearest `.weir/` above the current directory; when
there is none, it creates `.weir/` right there, next to `init.weir`.
A `weir:` import in the init file looks for `.weir/` the same way,
starting from the init file's real location, so it finds the module:

```text
#init

import "weir:starship" as Ship

/// starship's prompt, rendered by the weir port
let starship st = Ship.prompt st

#session {
    prompt = starship
}
```

If `init.weir` is a symlink into a dotfiles repo, run `add` in the
directory of the real file (or anywhere in that repo, if it already
has a `.weir/`).

## `#alias`: command-head aliases

A `#alias` maps a short name to a program plus some fixed leading
arguments. It only applies where a command name goes. Declare aliases
in `init.weir` (the usual place), one per line:

```text
#alias k  = kubectl
#alias kb = kustomize build
```

Now `k get po -o yaml` runs `kubectl get po -o yaml`, and
`kb overlays/prod` runs `kustomize build overlays/prod`: the fixed
arguments go right after the program, then yours.

An alias isn't a text substitution. Only the command word is replaced:
your arguments pass as usual, so `k get $x` still passes `$x` as one
argument, and a `k` in a string, a variable or an argument is left
alone. A keyword (`let`, `if`, …) can't be an alias name, since a line
starting with it is never a command.

Since an alias is a program plus fixed words, not a command line,
weir syntax in it is **not interpreted**: a `$(…)` capture becomes a
literal argument. A pipe or chain word (`|`, `|>`, `&&`, `||`, `;`)
is refused, since it could only ever reach the program as an argument.
For a shortcut that needs those (say, cd to the repo root), write a
function with no arguments in `init.weir` and call it with `()`:

```text
let root () = cd $(git rev-parse --show-toplevel | line)
```

The alias target *may* be a builtin like `cd`: `#alias up = cd ..`
runs the `cd` builtin, not an external `cd`.

A binding beats an alias of the same name. A session `let` (even one
named like a command, such as `let find = 3`), a function parameter, a
lambda parameter, a `match` binder or a block `let` all shadow an alias
where they are in scope, and `#alias` at the prompt refuses a name that
a session binding already holds. An alias over a builtin command
(`#alias ls = ls --color`) is fine.

`ls` and `pwd` are weir values at the prompt, so `ls -la` is an error
that points at `^ls -la`. To make them the programs for good, alias
each to itself: `#alias ls = ls`, `#alias pwd = pwd`. `Dir.entries "."`
still gives the typed rows.

Aliases are looked up **before PATH**, and a `^` prefix skips them:
with `#alias ls = ls --color`, `ls x` runs `ls --color x` and `^ls x`
runs the real `ls x`.

- An alias always points at a program, **never at another alias**; an
  alias of an alias is rejected when the init file loads.
- The program doesn't need to exist when you define the alias (as in
  bash).
- A malformed `#alias` line is an init error, so nothing in the init
  file is loaded.

Aliases exist **only in the REPL**. Scripts and `-e` never load
`init.weir`, so an alias name there is just an unknown command.
`#save` [expands](#save-distill-the-session-to-a-script) aliases, so a
saved script contains none.

You can also type `#alias` at the prompt (`#alias` on its own lists
all aliases), but `init.weir` is the usual place for them.

## Multi-line editing

Enter submits when the statement is complete, and starts a new line
when it isn't. weir's own parser decides, so after `match x with` you
get a new line, while `1 + 1` is submitted. Up and Down move between
lines, and a recalled history entry comes back whole: a three-line
match comes back as three editable lines. Lines you type before the
first prompt appears are kept, and their Enter submits them as usual.

To write several lines when the first is already complete, press
<kbd>Alt+Enter</kbd> (or <kbd>Ctrl+J</kbd>): it starts a new line and
the entry becomes one you compose. From then on <kbd>Enter</kbd> adds
a line, whatever the statement's state, and the entry runs when you
press <kbd>Alt+Enter</kbd> again or <kbd>Enter</kbd> on an empty last
line. Pasting several lines starts composing the same way. An entry
that Enter grew by itself (an unfinished `let f x =`), and one recalled
from history, are not composed: Enter runs them once they are complete.

A new line starts at the indentation of the line above. It goes one
level (4 spaces) deeper when that line opens a body: it ends in `=`,
`->`, `then`, `else`, `do` or `with`, or is a block head such as
`within …`, `always`, `for … do` or `retry …`. A comparison (`==`,
`<=`, `>=`, `!=`), a record field's `=` inside an open `{`, and text
inside a string or comment don't count, and neither does the `with`
of a `match` that starts its line: its arms go at the `match`'s own
indentation. A line that ends in a block marker (`<<<`, `yaml`,
`yaml patch`) opens a level too: the block's lines sit deeper than it.

- <kbd>Backspace</kbd> in the leading spaces goes back one level (4
  columns); that's how you end a block.
- <kbd>Tab</kbd> in the leading spaces of a line after the first goes
  on one level, to the next multiple of 4. Anywhere else it completes.
- A paste is inserted whole, with exactly its own indentation, and
  nothing runs until you say so — even when its first line is a
  complete statement: <kbd>Enter</kbd> for one pasted line,
  <kbd>Alt+Enter</kbd> or an empty line's <kbd>Enter</kbd> for
  several. (In a terminal without bracketed
  paste, and on Windows, pasted lines arrive as typed ones: each
  complete line runs as it comes.)
- An empty last line still submits when it holds only indentation.

For example, type `let total =` and Enter, then `[1; 2; 3]` and
Alt+Enter, then `|> Seq.sum` and Alt+Enter, without typing any spaces:

```
weir> let total =
    ∙     [1; 2; 3]
    ∙     |> Seq.sum
total = 6
```

The key bindings (they can't be customized). `#keys` prints them at
the prompt, and <kbd>F1</kbd> prints them in the middle of an edit:
the list appears below what you have typed, then the prompt and every
line of the buffer come back with the cursor where it was (nothing is
submitted or added to history).

| key | in the buffer |
|---|---|
| <kbd>Enter</kbd> | submit if complete, otherwise start a new line; on an empty last line, submit anyway (a way out of an unfinished statement: the error is shown and your input is kept). In an entry you are composing, add a line |
| <kbd>Alt+Enter</kbd> | start composing a multi-line entry: a newline even when the statement is complete. Pressed again, run the entry. <kbd>Shift+Enter</kbd> can't be used, because terminals don't distinguish it from <kbd>Enter</kbd>. Windows Terminal uses left-<kbd>Alt+Enter</kbd> for fullscreen: use right-Alt there, or <kbd>Ctrl+J</kbd> and an empty line's <kbd>Enter</kbd> |
| <kbd>Ctrl+J</kbd> | insert a newline, always; it starts composing as <kbd>Alt+Enter</kbd> does. Like <kbd>Enter</kbd>'s new line, it starts at the line's indentation |
| <kbd>Backspace</kbd> | delete the character before the cursor; in a line's leading spaces, go back one indent level (to the previous multiple of 4) |
| <kbd>Left</kbd> / <kbd>Right</kbd> | move a character; at the start or end of a line, onto the line above or below |
| <kbd>Ctrl+Left</kbd> / <kbd>Ctrl+Right</kbd> | move a word |
| <kbd>Home</kbd> / <kbd>Ctrl+A</kbd> | go to the start of the line |
| <kbd>End</kbd> / <kbd>Ctrl+E</kbd> | go to the end of the line |
| <kbd>Up</kbd> / <kbd>Down</kbd> | move between lines; <kbd>Up</kbd> on the first line recalls history |
| <kbd>Tab</kbd> | complete the word under the cursor (see [Tab completion](#tab-completion)); in the leading spaces of a line after the first, go on one indent level (to the next multiple of 4) |
| <kbd>Ctrl+R</kbd> | history search (uses fzf when installed; each entry is shown on one line, joined with ⏎) |
| <kbd>Ctrl+W</kbd> / <kbd>Ctrl+U</kbd> / <kbd>Ctrl+K</kbd> | cut back to the last space / to the start of the line / to the end of the line, saving it for <kbd>Ctrl+Y</kbd>. <kbd>Ctrl+W</kbd> takes a whole path or flag, as a shell's does |
| <kbd>Ctrl+Y</kbd> | paste the last cut text at the cursor, or the buffer you last abandoned. Cut text is kept for the whole session, so you can cut on one line and paste into a later one. (To copy from *elsewhere*, use your terminal's mouse selection; weir does not read the OS clipboard.) |
| <kbd>Esc</kbd> / <kbd>Ctrl+C</kbd> | abandon the whole buffer; <kbd>Ctrl+Y</kbd> brings it back, every line of it |
| <kbd>Ctrl+D</kbd> | EOF on an empty buffer; delete/join otherwise |
| <kbd>F1</kbd> | print these bindings below the buffer, then redraw the buffer unchanged |

A session with redirected input (`printf '…' | weir`) has no editor,
but it still groups multi-line statements the way a script does. It
keeps reading while the statement is unfinished (a heredoc body, a
multi-line `type`, an indented `if`/`match` block, a pipeline continued
with `|>` lines), so a pasted or scripted block runs as one statement.

A blank line ends the statement even if it's unfinished, as an empty
last line does in the editor: the error is shown and the lines after
it still run. So does a line that starts a statement of its own at
column 0, as in a script: after `let y = 1 +`, a line `2` is not the
rest of the sum. Indent the continuation (`  2`) to carry on; a `|>`
line, an `else`, a `match` arm or a closing bracket continues at
column 0 as it does in a file. Input with one statement per line works
as usual, and a directive is always a single line.

An entry whose indented line continues a command with what looks like
a second command (`echo a` above `    echo b`) is refused before any of
it runs, with the message `weir check` gives as a warning (see
[Statements](reference/statements.md)): dedent the line, or quote the
word if it is meant as an argument.

## weir and fzf

fzf is always optional: everything that uses it has a built-in
fallback, and weir never tells you to install it. When it is on
PATH:

- **<kbd>Ctrl+R</kbd>** history search runs through fzf (fallback: a
  minimal reverse substring search).
- **`#find`** is fuzzy help search with a live doc preview
  (fallback: a substring filter over the same candidate lines).
- **Tab** over several candidates picks one in fzf, when
  `tabFinder` is on in the config (off by default; fallback: the
  candidate listing).
- **fzf and similar tools work in ordinary pipelines.** An
  interactive picker draws on /dev/tty while its input and output are
  piped, so `git branch | fzf` just works. When you need both the
  selection and the exit code (for a cancel), use `cmd | complete`
  ([guide](GUIDE.md#exit-codes-from-command-to-value)).
- **`finderFlags`** in the [config](tooling.md#configuration) sets the
  fzf options (`--height 40% --reverse` by default) for all three.

One catch is handled for you: characters common in weir (`^`, `|`,
`$`, `!`) are *operators* in fzf's extended search, so weir passes
`--no-extended` first, for plain fuzzy matching over code and names.
fzf uses the last flag given, so `finderFlags = ["--extended"]` turns
extended search back on.
