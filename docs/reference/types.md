# Types

## Scalars

- `int`: 64-bit. Overflow raises instead of wrapping. A range stops at
  the type's limit, so every value it yields is correct.
- `float`: always finite. An operation that would give `NaN` or
  `Infinity` raises. `==` compares floats exactly; for computed
  values `Float.near eps a b` allows a tolerance (`0.1 + 0.2 == 0.3`
  is `false`).
- `string`: positions and lengths count Unicode code points
  (`Str.length`, `Str.sub`, slices, `Str.padLeft`, and regex
  positions, lengths and captures). `Str.width` counts terminal
  columns instead: two for a wide CJK character or an emoji, none for
  a combining mark or a colour escape.
- `bool`
- `unit`: what an effect returns, written `()`.

Nothing converts implicitly. `3 / 2` is integer division, and mixing
int and float is a type error suggesting `Float.ofInt`:

```weir-error
print $"{3 / 2.0}" // no implicit widening; use Float.ofInt 3
```

`%` is integer remainder, truncated: the sign follows the dividend.
`-7 % 3` is `-1`, as in F# and .NET (Python's floored `%` gives `2`).
Dividing by zero raises, as with `/`. Floats are refused: weir floats
are always finite, and IEEE remainder can produce NaN.

```weir
print $"{7 % 3} {-7 % 3}"
```

```weir-error
print $"{7.5 % 2.0}" // '%' is integer-only — Float.toInt one side
```

## The unit-bearing scalars

`Duration`, `Size` and `Instant` carry their unit in the value.
Durations and sizes have literals ([durations](lexical.md#duration-literals),
[sizes](lexical.md#size-literals));
instants come from `Instant.now ()`, `Instant.parse` or
`Instant.parseWith`.

An `Instant` holds whole milliseconds. Reading a timestamp with a
finer fraction drops the digits past the third; it does not round:
`Instant.parse "2026-08-14T12:00:00.123999Z"` is `…12:00:00.123Z`, and
`.9999Z` is `.999Z`, never the next second. The `[<Iso8601>]` codec
reads the same way, so a microsecond timestamp read from JSON and
written back comes out in milliseconds.

Arithmetic works within a type where it makes sense. Across types it
doesn't exist: `1s + 2` is a type error (`expected Duration, got
int`). Convert one side first. A number becomes a unit with
`Duration.ms`, `Duration.s` or `Size.bytes`; a unit becomes a number
with `Duration.toMillis`, `Size.toBytes` or `Instant.toEpochMillis`.

`Duration.measure f` runs `f ()` and returns `(result, Duration)`: the
time on a monotonic clock, in whole milliseconds. `Instant.now () - t`
is wall time instead. It times what `f` does, and a command capture
`$(cmd)` is lazy, so a function returning one has not run the command.

## `Uuid`

A 128-bit identifier with its own type, not a string.

| make | gives |
|---|---|
| `Uuid.v7 ()` | time-ordered, strictly increasing within the process: sorts by creation as uuid and as text |
| `Uuid.v4 ()` | random |
| `Uuid.v5 ns name` | name-based, deterministic |
| `Uuid.parse s` | reads hex-and-dash, 32 bare hex digits, or a `urn:uuid:` prefix, any case; raises on anything else |
| `Uuid.tryParse s` | the same, as an `Option` |

```weir
let id = Uuid.v7 ()
print $"{id} is version {Uuid.version id}"
print $"{Uuid.v5 Uuid.ns.url "https://example.com"}"
```

Uuids support `==` and sort (`Seq.sort`, `Seq.min`) by their
big-endian bytes, which is also their text order. There is no `<`:
identifiers are not quantities. That holds through generic code too
(`let before a b = Some a < Some b` called with Uuids is a check
error).

JSON and YAML write them as the lowercase string, and argv splices
get the same text.

## `list` and `seq`

There are two sequence types, and the type says which a value is.

- A `list<T>` is in memory. Reading it twice costs nothing and runs
  nothing.
- A `seq<T>` may be lazy: each read may compute it again.

A list is accepted wherever a seq is. A `list<T>` parameter or field
refuses a seq: `expected list<int>, got seq<int>`. Hover and the inlay
hint on a binding show its type, so they show which it is.

What makes each:

| a list | a seq |
|---|---|
| a bracket form: `[a; b]`, `[for x in xs -> e]`, `[a..b]` | a command's lines, `$(…)` |
| `Seq.toList` | `Path.glob`, `ls`, `Env.vars`, `Self.stdin`, `Http.lines` |
| a decoded array: `from json list<T>` | `Seq.range`, `Seq.initInfinite` |
| `File.read`, `Str.split`, `Map.keys`, `Dir.list`, a `complete`'s `stdout` | a `Seq` function or `from jsonl` over a seq |
| the rows of `from csv` and `from table` | |

### A `Seq` function keeps the kind

The `Seq` module serves both types. Over a list a function runs at
once and gives a list; over a seq it is lazy and gives a seq.

```
let names = ["b"; "a"] |> Seq.sort |> Seq.map Str.toUpper      // list<string>
let lines = git log --oneline |> Seq.map Str.toUpper            // seq<string>
```

So the function a `Seq.map` takes runs once, at the binding, when the
input is a list, and at each read when it is a seq. One that reads two
sequences (`Seq.append`, `Seq.zip`, what `Seq.collect`'s function
returns) gives a list only when all of them are lists. A function you
write keeps the kind the same way, with nothing to annotate.

A written `seq<T>` on a parameter takes either kind from its callers and
keeps it, but inside the function it is never a list: `==` on it, or
handing it to a `list<T>` parameter, is a check error. Write `list<T>`
to demand one. A binding or a result written `seq<T>` is a seq.

Two doors lead from one to the other:

- `Seq.toList` reads a seq to its end and gives the list.
- `Seq.ofList` gives a lazy view of a list, for a pipeline that should
  stop early: `xs |> Seq.ofList |> Seq.map slow |> Seq.head` runs
  `slow` once.

`weir check` warns (`list-early-exit`) where a pipeline over a list no
longer stops early. Two shapes: a function that is not pure runs over
the whole list before a later stage reads the first element
(`Seq.head`, `Seq.tryFind`, `Seq.take` and the like), or a
`Seq.takeWhile` has asked its predicate of every element before the
work after it runs, so a time bound never trips. The message names the
stage to put `Seq.ofList` before. A pure function is left alone: it
costs time, never a different result.

### A list is data

A list compares with `==`, orders with `<` and `Seq.sort`, and keys a
Map, element by element and the shorter first. A record compares when
its sequence fields are `list<T>`. A seq does none of this: `Seq.toList`
makes it a list, and `Seq.equal a b` compares two sequences.

An anonymous record holds data, so a sequence in its shape is a list
whichever word wrote it: `{| xs: seq<int> |}` names the same type as
`{| xs: list<int> |}`. A field that may be lazy is refused at the
literal; `Seq.toList` it, or declare a record with a `seq<T>` field.

`weir check` warns (`redundant-tolist`) where `Seq.toList` is given a
value that is already a list.

### Re-reading a seq runs it again

Iterating a bound seq a second time runs its effects again, external
commands included. `Seq.toList` runs once and keeps the values; it's
the usual fix.

The checker warns (`possible re-enumeration`; `weir check` still exits
0) when a command-backed binding that is not a list is read in a
second place. Indirect reads count:

- two calls of a function that reads it
- a read inside a `for` body or a `Seq.map` lambda
- two uses of a lazy binding derived from it (`let ys = xs |> Seq.where …`)

### Lazy `let`

A `let` bound to a command, a pipeline of commands, `ls` or
`Path.glob` runs nothing when bound. Each read runs it, in the
directory and environment current at that read. Only an enclosing
`within cd`/`within env` where it was written is kept, however late
the read: `let top = ls`, then `cd "src"`, and `top` lists `src`.

These run at once instead:

- the reifiers: `| line`, `| text`, `| bytes`, `| complete`,
  `| succeeds`, `| exitCode`, `| orFail`, `| exec`
- a redirect, `cmd > path`
- the chains `| and` and `| or`
- `Seq.toList`, and any function that reads the whole sequence
- `$(…)` or `$@xs` in a command argument (argv is built immediately)

By context ([guide](../GUIDE.md#lazy-values-a-let-is-a-recipe)):

| context | lazy `let` |
|---|---|
| script | runs when the value is used |
| REPL | the echo shows `name : type (command-backed — runs on each use; type name to run it)` and never runs it |
| init file, modules | a command, a pipeline of commands, or a value piped into a command is allowed; eager forms and passing the command to a function are refused, since no command runs at load (a builtin called in a top-level `let` still does) |

### List literals

Items are separated by `;` or line breaks. A comma builds a tuple, so
`[1, 2]` is a one-item list holding `(1, 2)`. The checker warns about
that shape and suggests `[1; 2]`, or `[(1, 2)]` if you meant the
tuple. A list of pairs, `["a", 1; "b", 2]`, is fine.

A range is a list of ints: `[1..5]` is 1 through 5, both ends
included, and `[1..2..9]` steps by 2 (`[1; 3; 5; 7; 9]`). A negative
step counts down (`[5..-1..1]`); a start past its end with no step is
empty. A range is not stored until something needs its elements, so a
long one costs nothing by itself. `Seq.range start step stop` is the
lazy range.

### Indexing and slicing

- `xs[i]` is `Seq.item i xs`; it raises when out of range. The bracket
  must touch the name: `f [0]` is a function call. There is no dotted
  `xs.[i]`.
- `xs[a..b]` slices, **inclusive and clamped**, never an error: an
  end past the last element stops there (`[0; 1; 2][1..10]` is
  `[1; 2]`), and a range wholly outside the sequence, or one whose
  start is past its end, is empty. Either end can be open: `xs[..b]`,
  `xs[a..]`.
- A slice has the type of what you slice: `list` gives `list`, `seq`
  gives `seq`, `string`
  gives `string` (`"weir"[1..2]` is `"ei"`, in code points), `Bytes`
  gives `Bytes`.
- A bounded slice stops reading a lazy source, so
  `(Seq.initInfinite id)[0..4]` terminates.
- `^n` counts from the end (length − n): `xs[^1]` is the last element,
  `xs[..^2]` all but the last, `xs[^2..]` the last two, `xs[^3..^1]`
  both bounds from the end. A `^` bound needs the length, so it reads
  the whole seq; slices from the start stay lazy.

## Tuples

`(a, b)`: two or more elements. The type is just the element types; no
declaration needed. Once the parts need names, use a record. `fst` and
`snd` work on pairs only.

## Records

Records are nominal with a fixed field set. A literal names every
field; `with` copies with some fields changed but can't add new ones.
Adding a field is `{| r with extra = v |}`: a new anonymous record of
`r`'s fields plus the named ones, where `r`'s type is known.

```weir
type Score = { Name: string; Points: int }

let s = { Name = "a"; Points = 12 }
let s2 = { s with Points = 13 }
print $"{s2.Points}"
```

```weir-error
type P = { N: int }
let p = { N = 1 }
let q = { p with Extra = 2 } // record update cannot add fields; {| p with Extra = 2 |} does
print $"{q}"
```

Two declared records with the same fields are different types, and a
literal that fits both is refused as ambiguous. A record you declare
wins over a built-in one with the same fields: with
`type Ev = { id: string; data: string }` declared,
`{ id = "1"; data = "x" }` is an `Ev`, not a `ServerEvent`.
Anonymous records like `{| ip: string |}` are the exception: same
fields, same type, whatever the order. Use them to read an external
shape once (`from json {| ip: string |}`); declare a record for your
own data. `{| r with f = v |}` builds one from any record whose type
is known where it is written, adding or replacing the named fields:

```weir
type Book = { title: string; year: int }
let rows = [{ title = "Emma"; year = 1815 }] |> Seq.map (fun b -> {| b with age = 2026 - b.year |})
rows |> Seq.iter (fun r -> print $"{r.title} {r.age}")
```

Fields take attributes ([Lexical](lexical.md#attributes)), read at
check time with no runtime effect. A JSON/YAML key that isn't a legal
identifier goes in `[<Wire "key">]`.

### Ordering

A record sorts and compares once its fields carry `[<Ord n>]`
([Constraints](#constraints)):

- Order is by numbered fields, ascending `n`: position 1 decides,
  position 2 breaks ties. The numbers count, never declaration order.
- Unnumbered fields take no part. Two values equal on the key but
  different elsewhere are neither `<`, `>` nor `==`, and a sort keeps
  their input order.
- Each numbered field must itself order (a scalar,
  `Duration`/`Size`/`Instant`/`Uuid`, an `Option` of one, another
  numbered type), or the declaration is refused, naming the field.

```weir
type SemVer = { [<Ord 1>] major: int; [<Ord 2>] minor: int; [<Ord 3>] patch: int; build: Option<string> }

let top = [{ major = 1; minor = 0; patch = 0; build = None }; { major = 0; minor = 9; patch = 2; build = Some "x" }] |> Seq.sort |> Seq.last
print $"{top.major}.{top.minor}.{top.patch}"
print $"{top < { major = 2; minor = 0; patch = 0; build = None }}"
```

## Unions

Each case can carry a payload; several values make a tuple payload.
Write the case name to construct. An imported union needs the module
name to construct (`X.Red`), but a pattern names the case bare
(`| Red ->`):

```weir
type Verdict =
    | Pass of int
    | Fail

let v = Pass 12

match v with
| Pass n -> print $"{n}"
| Fail -> print "no"
```

`[<Ord n>]` on every case orders values by case position, then by
payload: `Pre "alpha" < Release` below. A union numbers every case or
none. A tuple payload (`C of int * string`) orders part by part.

```weir
type Pre = [<Ord 1>] Pre of string | [<Ord 2>] Release

print $"{Pre "alpha" < Release}"
print $"{[Release; Pre "b"; Pre "a"] |> Seq.sort}"
```

## Validated types

A single-case union can carry an indented `validate <binder> = <expr>`
block under its declaration. The type then holds only values the
block accepted.

- The binder takes the payload. The body only checks, returning
  `unit`.
- It refuses by raising: `fail` with the message users see, or any
  other raise (a failing `Int.parse`, an `|> orFail`), whose message
  becomes the refusal. The idiom is `if … then fail …` with no `else`.
- It can't change the value. An accepted payload is stored exactly as
  given, so a wire round trip is byte-identical and `==` compares what
  was written. Normalising is the caller's job:
  `Email.create (Str.toLower input)`.

```weir
type Email = Email of string
    /// one @, no spaces
    validate s =
        if not (Str.isMatch @"^[^@\s]+@[^@\s]+$" s) then fail $"not an email: {s}"

let (Email raw) = Email.create "Ada@Example.org"
print raw
let (Email low) = Email.create (Str.toLower "Ada@Example.org")
print low
print $"{Email.create "nope" |> try result}"
```

(prints `Ada@Example.org`, then `ada@example.org`, then
`Error "not an email: nope"`.)

- **`T.create` is the only way to build a value.** Weir derives
  `T.create : payload -> T` in the type's own name (`Email.create`;
  from another module `Mail.Email.create`, or bare `Email.create`
  while one import declares `Email`). When `validate` refuses,
  `create` raises with its message, located at the call — an ordinary
  raise, like `Uuid.parse`'s: `|> try result` turns it into
  `Error "not an email: nope"`, `|> try` into `None`
  ([errors](errors.md#try)). There is no `tryCreate`.
- **The case does not construct**, anywhere — the declaring module
  included, so the check has exactly one gate:

```weir-error
type Email = Email of string
    validate s = if not (Str.contains "@" s) then fail "no @"
let e = Email "x" // 'Email' is validated — build it with Email.create (it raises when validate refuses; `|> try result` for a Result)
```

- **Reading is public.** Patterns destructure the value anywhere —
  `match`, `let (Email raw) = e`, `let f (Email raw) = …`, bare or
  qualified ([Patterns](patterns.md#matching-validated-types)).
- **A name shared with a built-in module.** In the file that declares
  a validated `type Dir = Dir of string`, `Dir.create` is the type's
  constructor, whatever the case is called, and the built-in
  `Dir.create` has no spelling there. A type without `validate`, and a
  validated type reached through an import (`M.Dir.create`), leave the
  built-in alone.
- **Single-case only.** A union of several cases composes validated
  payloads (`type Contact = Mail of Email | Call of Phone` can only be
  built from valid values) and needs no validator of its own; so does
  a record with validated fields. `validate` on a record, a
  multi-case union or a case with no payload is a check error that
  says so. A validated type is monomorphic and untagged.
- **A validated payload is already valid.** `type Work = Work of Email`
  with its own `validate` takes an `Email`, so `Work.create` expects an
  `Email` value and never re-runs `Email`'s check.
- **`validate` is pure** (the [`pure`](lexical.md#keywords) rules): no file,
  environment, command, network, clock or console touch. A type
  promises a fact about the value, and the block runs unseen wherever
  a value is built; whether a path exists is a question for the place
  that uses it (`Dir.exists`, or the failing `File.read`). Raising is
  not an effect, so `fail` is fine; `exit` is refused. It cannot call
  its own `T.create` (weir has no recursion).
- **Every boundary runs it.** `from json`/`jsonl`/`yaml`/`toml`/`csv`,
  `Args.load` and `Env.load` read the payload and then validate,
  failing with the field path, flag or variable
  ([Adapters](adapters.md#validated-types-at-the-boundaries)); `to json`/`to yaml`/`to csv`
  write the payload. `show`, interpolation and `==` treat the value as
  any single-case union. `Args.load` and `Env.load` refuse a validated
  field over an optional payload (`Port of Option<int>`): one flag or
  variable cannot tell an absent field from an absent payload, so
  declare the field `Option<Port>` over `Port of int`.
- Hover on the type or on `T.create` shows the `///` doc above
  `validate`; an `Args.load` flag of a validated type shows the type's
  name in `--help` (`--to <Email>`).

## `Option`

`Some x` / `None`: a value that may be missing. The `try` functions
return them (`Seq.tryFind`, `Int.tryParse`, `Bytes.tryFromBase64`).
Handle them with `match` or the `Option` module (`defaultValue`,
`map`, `orFail`).

Options order, `None` first, so they sort and can be numbered fields
of an ordered record:

```weir
print $"{[Some 2; None; Some 1] |> Seq.sort}"
```

## `Map`

`Map<K, V>` takes any key `==` compares: `int`, `float`, `string`,
`bool`, `Duration`, `Size`, `Instant`, `Uuid`, `Bytes`, `Secret`, and
lists, unions, tuples and records of those. Not allowed: a seq that
may be lazy, a function or a map (see [Constraints](#constraints)).

| function | |
|---|---|
| `ofPairs` | last duplicate key wins |
| `get` | raises on a missing key, naming it as `show` would |
| `tryGet`, `has`, `add`, `remove`, `count` | |
| `pairs`, `keys`, `values` | sorted by key |

There is no `m[k]` indexing, and `==` is not defined.

### Key order

The same keys always give the same order:

- scalars as `Seq.sort` sorts them
- tuples element by element
- a record or union numbered with `[<Ord n>]` as `<` orders it; a
  record's unnumbered fields break a tie
- any other record field by field, in field-name order
- any other union by case name (ordinal), then payload
- `Bytes` and `Secret` by content

A union with no `[<Ord n>]` orders by case name, not by the order the
cases were declared in. So `Large` sorts before `Small` below, and
`Error` before `Ok` in a `Map<Result<int, string>, V>`.

```weir
type Tier = Small | Medium | Large

let counts = [Large; Small; Large] |> Seq.countBy id |> Map.ofPairs
counts |> Map.pairs |> Seq.iter (fun (s, n) -> print $"{s}: {n}")
print $"{Map.ofPairs [((2, "b"), 1); ((1, "z"), 2)]}"
```

### On the wire

JSON object keys are strings, so only `Map<string, V>` crosses
`to json`/`from json`. A `Map<int, V>` there is an error showing the
conversion: `Map.pairs |> Seq.map (fun (k, v) -> (show k, v)) |>
Map.ofPairs`. YAML doesn't take a `Map` yet.

```weir-error
let a = Map.ofPairs [("k", 1)]
print (show (a == a)) // '==' is not defined for Map<string, int>
```

```weir-error
print $"{Map.length (Map.ofPairs [(Seq.range 1 1 2, "a")])}" // a seq key: it may be lazy, so it has no equality
```

## `Bytes` and `Secret`

`Bytes` is binary data ([guide](../GUIDE.md#binary-data-bytes)):

- Never converted to or from text implicitly. Read and write it with
  `File.readBytes`, `File.writeBytes` and similar; wherever it would
  render as text, the error names the function to use.
- Slices like a seq: `b[1..3]`, `b[..2]`, `b[3..]`, inclusive and
  clamped, giving `Bytes`.
- No single-element `b[i]`. `Bytes.sub start len` takes a range,
  including one byte (`Bytes.sub i 1`).

`Secret` marks a credential so it's never shown by accident:

- `show` masks it; interpolation and serialization refuse it.
- `Secret.reveal` is the only way to get the text.
- Spliced into argv, it passes as-is.

## Functions

`let f x y = …` is curried; any function can be partially applied.
Bindings are generic where possible: `let id x = x` takes any type,
and function-typed parameters are inferred, so `let apply f x = f x`
is `('a -> 'b) -> 'a -> 'b`:

```weir
let apply f x = f x
print (apply (fun n -> n + 1) 1)
```

One gap: `+` on two values of unknown type can't be inferred (int,
float or string?). A type annotation says which.

### Type annotations

An annotation states a type where inference would otherwise decide it. There
are three places:

```weir
let add (a: int) (b: int) = a + b
let total: int = add 1 2
let half x : float = x / 2.0
print $"{total} {half 3.0}"
```

- **A parameter:** `(a: int)`, in a `let` or a `fun`. A tuple
  parameter annotates its names one by one: `(a: int, b: string)`.
- **A binding:** `let n: int = …`, at the top level or inside a block.
- **A result:** `let f x : int = …`, after the parameters.

Any type can be written, generics and function types included
(`seq<int>`, `Option<string>`, `int -> bool`). A type variable such as
`'a` stands for one type throughout the statement, so
`(a: 'a) (b: 'a)` says the two are the same type without saying which.

An annotation is a hint and a check. The value is inferred as usual and then
held to the annotation; if they disagree, the error is at the annotation:

```weir-error
let n: int = "three" // the type written here is int, but the value is string
```

Annotations work in scripts and modules alike. In a module, `pub let` exports
a member with the type its annotations spell, so there every parameter and the
result take one. An annotation goes on a name:
a pattern such as `((a, b): int * int)` and an arbitrary expression
`(e : int)` take none.

### Function types

You can write a function type in a union payload, a record field or a
generic argument: `Custom of (string -> bool)`,
`{ matches: string -> bool }`.

- `->` is right-associative and binds looser than `*` and generics:
  `int * string -> bool` is `(int * string) -> bool`.
- A function-typed argument needs parentheses:
  `(unit -> int) -> string`.
- You can construct the value and call the function inside it, but
  `==`, `to json`, `to yaml` and `show` reject any type containing a
  function, naming the field. A record of plain scalars works
  everywhere.

## Constraints

Equality, rendering and ordering each work through a built-in
constraint. Constraints are inferred, never written, and you can't
define your own (no user type classes).

`let same x y = x == y` works on any type with equality; any other
type is an error at the call. Functions and seqs can't be compared.

```weir
let same x y = x == y
print $"{same 1 1} {same "a" "b"}"
```

Ordering is the one you opt into for your own types. A record or
union sorts (`Seq.sort`, `sortBy` keys, `min`/`max`) and compares
(`<`, `>`, `<=`, `>=`) only by `[<Ord n>]` positions on its fields or
cases. The order is written down, never read off the declaration.

What orders, both for `Seq.sort` and the operators:

- scalars: `int`, `float`, `string` (ordinal by code point: no
  locale, uppercase before lowercase, the order `LC_ALL=C sort` gives,
  so a character outside the BMP such as an emoji sorts after every
  BMP character), `bool`, `Duration`,
  `Size`, `Instant`
- `Option` of them
- a tuple of them, part by part from the left
- numbered types

```weir
print ("a" < "b")
print (None < Some "x")
print ((1, "b") < (1, "c"))
[(2, "a"); (1, "z"); (1, "b")] |> Seq.sort |> Seq.iter (fun p -> print (show p))
```
