# Statements

## The statement rule

There are two kinds of statement:

- a command line streams its output as the program produces it;
- every other statement must have type unit — bind its value
  (`let x = …`) or print it (`expr |> print`).

A value that is computed and then ignored is a check error, not
silent output:

```weir-error
ls |> Seq.length // computes an int and discards it — bind it, or pipe it to print
```

## Layout

A statement starts at column 0. Indented lines continue it; the next
column-0 line ends it. Blank and comment lines don't count, so a block
can have gaps.

Indentation is spaces only. A tab in a line's leading whitespace is an
error, inside text and `yaml` blocks too.

### Indented lines under a command

They are more arguments to that command. So a pasted list of commands
that kept its indentation runs as one command.

When such a line starts with a program name (one on `PATH`, `cd`, or
an explicit `^cmd`), `weir check` warns (`continued-command`) and the
REPL refuses the entry before running anything. These don't count:

- a flag, a quoted word, a splice or a path
- a `|` line (a multi-line pipeline)
- lines under a command that takes a command: `sudo`, `env`, `xargs`,
  `timeout`, `ssh` and the like, or a signature's `stopAtOperand`

Dedent the line to run it on its own, or quote the word to keep it as
an argument.

### Lets and brackets

An indented `let` ends at the next line with the same indentation.
An open bracket keeps the statement going until it closes, wherever
the closing bracket sits:

```weir
let xs = [
    1
    2
    ]

print $"{xs |> Seq.length}"
```

### Literal blocks

A line ending in `yaml` or a text-block marker (`<<<`, `$<<<`, `$$<<<`)
opens a block. The indented lines below are the literal's content, not
statements; the first less-indented line ends it. A marker with no
indented block below is an error naming the marker.

Text blocks are covered in [Lexical](lexical.md#strings); the `yaml`
template in [the guide](../GUIDE.md#commands-and-processes) and
[Adapters](adapters.md).

```weir
let motd = $<<<
    one line, {1 + 1} holes, $literal bytes

motd |> Seq.iter print
```

## Blocks

Lines at the same indentation inside a block run in order. Each one
except the last must be unit, and the last expression is the block's
value. A check before the result, such as `if … then fail …`, is unit,
so it may come first:

```weir
type Target = { Name: string }

let target =
    let stack = "web"
    if stack == "" then fail "usage"
    { Name = stack }

print target.Name
```

## Sequencing with `;`

`;` puts several statements on one line. After an `if` or `match`,
everything following the `;` still belongs to the body, as if it were
an indented block. Both statements on the first line below are in the
then-branch, so neither prints; the next line is its own statement
(the script prints `after`):

```weir
if 1 > 2 then print "a" ; print "b"
print "after"
```

To run something after an `if`, put it on its own line (or wrap the
`if` in parentheses). A command line takes no `;`: put one command per
line (an unquoted `;` there is a check error; `";"` is an argument).

## A lambda at the end of a line

A lambda passed as an argument needs no parentheses when its `->` ends
the line. The deeper lines below are its body. The first line that is
not deeper than the line the lambda started on ends it, and so does the
end of the statement:

```weir
let total =
    [["apple"; "pear"]; ["milk"]]
    |> Seq.map fun cart ->
        cart
        |> Seq.where (fun item -> item <> "pear")
        |> Seq.length
    |> Seq.sum

print $"{total}"
```

The two `|>` lines under `cart` sit at the body's column, so they
belong to the lambda. `|> Seq.sum` is back at the column of
`|> Seq.map`, so it is the next stage of the outer pipeline. It reads
exactly as `Seq.map (fun cart -> …)` followed by `|> Seq.sum`.

The column is all that separates the two, so weir is strict about it:

- A line between the two columns, deeper than the lambda's line but
  left of its body, is an error.
- A lambda with no deeper line below it is an error.
- A `)`, `]` or `}` that closes something opened before the lambda
  cannot sit on a body line. Put it on its own line, back at the
  lambda's column or left of it.

This applies to a lambda that is an argument: `Seq.map fun x ->`,
`retry 3 fun () ->`. One that fits on its line keeps its parentheses
(`Seq.map (fun x -> x + 1)`), and so does one that takes more arguments
after it. A lambda that is a whole value, as in `let f = fun x ->` or a
record field, never needed them. `function` still takes parentheses.

## `match` arms and a trailing `|>`

What a `|>` on its own line after a match arm does depends on its
column. Lined up with the arm's `|`, it **ends the match and pipes the
whole match** — no parentheses needed:

```weir
match 5 with
| 5 -> 50
| _ -> 0
|> print
```

That prints `50`: the whole match is piped to `print`, not just the
last arm's `0`. Put the `|>` **at or under the start of the arm's
body** and it continues *that arm* instead, whether inline or on its
own line:

```weir
match 5 with
| n -> n
       |> print
```

Any column in between — left of the body but right of the `|` — is
an error. The error tells you the body's column and suggests either
moving back to the `|` (to pipe the whole match) or under the body (to
continue the arm). weir does not guess which one you meant.

The rule is the same for a `match` that does not start its line
(`let r = match x with`, `if c then match x with`, `| p -> match y
with`): a `|>` at its arms' column pipes that whole match.

## `if` / `elif` / `else`

`if` is an expression. `else` is optional only when the then-branch
is unit, and `elif` is short for `else if`. The condition can be a
command chain written directly: its arguments stop at `then`, and the
condition must still be a `bool`:

```weir
if git rev-parse HEAD | succeeds then print "in a repo"
```

## `let`

`let` binds a value, defines a function (`let f x y = …`, curried),
or destructures (`let host, port = target`,
`let { names = n } = row`). The right-hand side can be a command
chain written directly, wherever a `let` appears:

```weir
let tree = git rev-parse HEAD | line
print tree[..6]
```

## `for … in … do`

`for` runs a block for each element of a seq, for its effects. The
seq goes on the right of `in`, a pattern on the left. The body
streams output and raises errors as each iteration runs. It is the
same as `Seq.iter`; to transform values, use pipelines. The
comprehension form `[for … -> …]` builds a list:

```weir
for greeting in ["hello"; "again"] do
    print greeting

let squares = [for x in [1..5] -> x * x]
squares |> Seq.map show |> print
```

## Declarations

`type`, `module` and `import` are statements too. An `import` usually
opens the file; a later one works, and its alias is usable from that
line down ([Modules](modules.md)). A file that starts with `module` is
a module: it contains only declarations, can be imported, and cannot
be run. Directives go at the top of the file and are read at check
time: `#sig <tool>` turns on a command signature
([tooling](../tooling.md#command-signatures)), and `#weir 0.0.117`
names the oldest weir release the file runs on. An older weir refuses
the file at that line, at check, at run and at import.
