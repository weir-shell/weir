# Loops and parallelism

There is no `while` and no `let rec`. A walk over a tree or a graph
has its own builtins, [below](#walking-trees-and-graphs). The loops:

| loop | runs | ends |
|---|---|---|
| `for` over a seq | once per item | at the end of the seq |
| `pfor`, `Seq.pmap`, `Seq.piter` | once per item, in parallel | when every item is done |
| `retry` | until success | after a number of attempts |
| `poll` | until ready | after a time limit |
| `repeat` | every interval | when its block returns `true`, its `until` holds, or the program is asked to stop; the iteration in hand finishes and the code after the loop runs |

A `for` over `Seq.initInfinite` also runs until a signal, but the
signal ends it by teardown: the iteration is cut wherever it is. For
a long-running loop (a watcher, a publisher, a subscriber), use
`repeat`.

To keep a server or sidecar up with no loop at all, hold the scope:
`within … until stopped` ([scopes](scopes.md#until-stopped)).

## `retry` and `poll`

Both take `key=value` options after the keyword, a block whose last
statement is its value, and an optional `until` section that binds
that value and tests it. If the block's value is a `bool`, that is the
success condition, and the form returns unit:

```weir
retry attempts=3 interval=100ms
    weir -e "print 1" | succeeds
```

To keep the successful attempt's output, yield a value and bind it
in `until`:

```weir
let out = retry attempts=3 interval=100ms
    let r = weir -e "print 42" | complete
    r
until r
    r.exitCode == 0

print (out.stdout |> Seq.head)
```

`retry` also takes a total-time ceiling, `timeout=2m` (an
`Option<Duration>`, default `None`). When it passes, the retry fails
without waiting out the pending delay. In `key=value` options a plain
value for an `Option` key means `Some`, so `timeout=2m` and
`timeout=(Some 2m)` are the same; a `Retry` record you write yourself
takes the `Some`.

`poll timeout=5m interval=10s` has the same form, limited by time: the
loop for waiting until something is ready. `watch=<proc handle>` makes
it fail at once if the watched child dies.

When attempts or time run out, the error states the attempts made and
the time elapsed.

The options are a record, so you can compute and share them:
`let fast = { Retry.defaults with attempts = 3 }`, then `retry fast`.
A `Retry` or a `Poll` is built from its `defaults`; a literal that
names every field is refused, since the record can gain a field in any
release.

## `repeat`

`repeat interval=1s` runs its block, waits the interval, and runs it
again until the program is asked to stop or the block ends the loop
(the other ways out are below). It's the loop for a watcher, a
publisher or a subscriber.

```weir-demo
let sub handle =
    repeat interval=1s
        for m in newMessages () do
            handle m
        saveCursor ()
    print "subscriber stopped"
```

The first stop signal (SIGINT, SIGTERM or SIGHUP; Ctrl+C on Windows)
is a request, not a cut:

- the iteration in hand runs to its end
- a pending `interval` wait ends at once
- no new iteration starts
- `repeat` returns, the code after it runs, and the program exits 0

A second signal, sent while the iteration is still finishing, is the
usual teardown: the iteration is cut, `always` blocks run, weir exits
130/143/129. So Ctrl+C twice still stops a stuck iteration. (A signal
that arrives during that cleanup exits at once:
[scopes](scopes.md).)

Details:

- Waits inside the block (`Duration.sleep`, `poll`, `retry`) are the
  iteration's work and the request doesn't end them. Only the
  `interval` wait ends.
- A command running in the iteration keeps running: `kill -TERM` of
  weir reaches weir alone, and the command finishes. A terminal Ctrl+C
  reaches the command too, as in bash; if it dies of it, that's the
  stop, not an error, and the loop ends there.
- The request is process-wide and stays set. Every `repeat` in a
  `Seq.piter`/`pmap` arm sees it and returns, and the fan-out completes
  normally. A `repeat` that starts after the request returns at once
  without running its block. At the prompt the request ends with the
  entry, so the next `repeat` you type runs.
- `interval=` is required and must be positive.

The other ways out mirror `poll`. A `bool` block ends the loop when
true; `until r` binds a value block and returns the value that passed;
`timeout=5m` raises when time is up:

```weir
let n = repeat interval=10ms
    1 + 1
until r
    r == 2

repeat interval=10ms
    print $"got {n}"
    true
```

`repeat` is refused inside `plan` (a dry run can't honour a loop only
a signal ends). It takes no `until stopped`: it already ends when
stopped. To hold a scope open with no loop, end the `within` with
`until stopped` ([scopes](scopes.md#until-stopped)).

## Carrying state: `from`

weir has no assignment, so a loop cannot update a variable. A loop
that must remember something between iterations (a counter, a cursor,
the last value seen) carries it instead. `from name = value` in the
head names the state and gives its first value; the block reads it by
that name, and the block's value is the state for the next iteration:

```weir
let n = repeat interval=10ms from count = 0
    count + 1
until c
    c >= 3
print $"counted to {n}"
```

- With `until`, the name after it is the new state, and the loop
  returns the state that passed.
- A `repeat` with no `until` runs until it is stopped and is a
  statement; the state is the loop's own.
- A `retry` or a `poll` that carries state needs an `until`.
- `from` belongs to `repeat`, `retry` and `poll`. A `for` has no
  `from`: it carries state with `Seq.fold`.

There is no `break` and no `continue`. A loop that ends early runs
over a bounded sequence (`xs |> Seq.takeWhile (fun x -> …)`), and one
that skips items runs over a filtered one (`xs |> Seq.where …`).
- The state can be any value: a tuple or a record carries several
  things at once.
- The first value is an atom, like a key's value: parenthesize
  anything longer (`from acc = (0, [])`).
- A state of type `bool` is state, not the "done" answer; say when to
  stop with `until`.

Following an append-only file, with the cursor as the state:

```weir-demo
repeat interval=300ms from offset = 0
    let c = File.readFrom (Size.bytes offset) "events.jsonl"
    c.lines |> Seq.iter (fun l -> print l.line)
    Size.toBytes c.next
```

## `Seq.pmap` / `Seq.piter`

These run a function over a seq in parallel. Results come back in
input order and every item is processed. If any fail, the earliest
item's error (in input order) is raised once all have finished:

```weir
[30; 10; 20] |> Seq.pmap (fun ms -> ms * 2) |> Seq.map show |> print
```

Each worker gets its own copy of the session: a `cd` or env change in
one affects only that worker and is gone afterwards.

At most 64 run at once. The limit protects system resources rather
than matching CPU count, since the work is usually I/O-bound.
`Seq.pmapWith` / `Seq.piterWith` set it explicitly; below 1 is an
error:

```weir-error
let xs = [1] |> Seq.pmapWith 0 (fun x -> x) // parallel degree must be at least 1, got 0
print $"{xs}"
```

The default limit is per fan-out and shrinks with nesting: 64 at the
top level, 8 inside another fan-out's worker, and one at a time below
that, so nested fan-outs can't multiply into a width nobody chose. A
number you write with a `…With` form is never reduced, nested or not.

`exit n` in a worker stops the fan-out: no new worker starts, the
running ones are stopped (a blocked read too) and waited for, their
`always` cleanups run whole, and the script exits `n`. Another
worker's error never hides it.

## `Seq.pfirst`

`xs |> Seq.pfirst f` is a race: the first worker to succeed wins.
The losers' processes are killed with their children, and their
errors are discarded. If every worker fails, the earliest item's error
is raised; an empty seq is an error. `Seq.pfirstWith n` sets the
limit.

- A loser stops at its next builtin call, command, sleep or Http send;
  a request in flight is cut. `pfirst` waits for every loser before it
  returns, so nothing a loser does happens afterwards. Only a loser
  busy inside one builtin's own loop (`Seq.length` of a huge range)
  delays the return.
- A loser's `always` cleanup still runs whole, commands included,
  before `pfirst` returns.
- A loser blocked reading stdin or a FIFO is stopped too (POSIX
  systems). On Linux the same goes for one writing, hashing or copying a
  FIFO, and stopping a reader closes the FIFO, so a later read gets
  the writer's data. `File.writeAtomic` refuses a FIFO; `Dir.copy`
  recreates one without opening it.
- `exit n` in a worker ends the race and the script, as in `pmap`.

## `pfor`

`pfor x in xs do body` is `xs |> Seq.piter (fun x -> body)` written as
a loop. The binder takes the same patterns as `for`; the body is an
indented block (or the rest of the line) run once per item, commands
included:

```weir
pfor n in [3; 1; 2] do
    Duration.sleep (Duration.ms (n * 10))
    print $"slept {n}"
```

Everything else is `Seq.piter`'s:

- The body must be unit. Arms finish in no particular order.
- Every arm runs even if one fails; the earliest item's error (in
  input order) is raised once all have finished.
- At most 64 arms at once, 8 inside another fan-out's arm, one at a
  time deeper than that. There's no ceiling syntax: use
  `xs |> Seq.piterWith n (fun x -> …)` to choose.
- Refused inside `plan`.
- On Ctrl+C or SIGTERM running arms stop and are cleaned up the same
  way.

Arms write straight to weir's stdout as they run, so output from
different arms interleaves. A command in an arm gets the terminal when
weir has one; when weir's output is redirected, its lines pass through
whole. For tidy output, capture each arm with `| complete` and print
it in one go, or collect results with `Seq.pmap` and print at the end.

`pfor` runs effects only. To collect a value per item, use `Seq.pmap`;
`pfor x in xs -> e` and a `yield` body are refused with that pointer:

```weir-error
pfor x in [1; 2] -> x * 2 // collects nothing: use Seq.pmap
```

There is no async/await. Concurrency comes from processes, pipelines
and the parallel members above, which run their work on threads.

## Walking trees and graphs

There is no `let rec`. A walk over a tree or a graph is a builtin
that takes the function a recursive one would have been:

| builtin | gives | order | a node met twice |
|---|---|---|---|
| `Tree.fold children combine root` | one value for the root | leaves up | folded each time |
| `Tree.walk step root` | nothing; `step` acts | parents first | walked each time |
| `Graph.reach keyOf neighbors start` | every node reached, once | breadth-first | counted once, by key |
| `Frontier.fold keyOf seed step frontier` | an accumulator | breadth-first | skipped, by key |

**A value over a tree** is `Tree.fold`. `children` says what is under
a node; `combine` gets the node and its children's results, in order,
and returns the node's own. A leaf gets `[]`.

```weir
type Expr =
    | Num of int
    | Add of Expr * Expr
    | Mul of Expr * Expr

let children e =
    match e with
    | Num _ -> []
    | Add (a, b) -> [a; b]
    | Mul (a, b) -> [a; b]

let eval e results =
    match e with
    | Num n -> n
    | Add _ -> Seq.sum results
    | Mul _ -> results |> Seq.fold (fun acc r -> acc * r) 1

print (show (Tree.fold children eval (Add (Num 2, Mul (Num 3, Num 4))))) // 14
```

**Effects down a tree** are `Tree.walk`. The step does the node's work
and returns its children, so what exists below can depend on what the
parent just did (make the directory, then the files in it).

```weir
type Item =
    | Folder of string * seq<Item>
    | Leaf of string

let visit item =
    match item with
    | Folder (name, items) ->
        print $"dir  {name}"
        items
    | Leaf name ->
        print $"file {name}"
        []

Folder ("site", [Leaf "index.html"; Folder ("css", [Leaf "main.css"])]) |> Tree.walk visit
```

**What a graph reaches** is `Graph.reach`. The neighbor function is
the graph; `keyOf` names a node, and two nodes with one key are one
node, so a cycle ends.

```weir
let deps = Map.ofPairs [("app", ["util"]); ("util", ["core"]); ("core", ["log"; "app"])]
let neighbors p = Map.tryGet p deps |> Option.defaultValue []
Graph.reach (fun p -> p) neighbors "app" |> Seq.iter print
```

**A fold that discovers as it goes** is `Frontier.fold`, which the
other two graph walks are built on. A node can carry context: here
each one carries its distance from the start. A key of `""` opts a
node out of the once-only rule.

```weir
let deps = Map.ofPairs [("app", ["util"]); ("util", ["core"]); ("core", ["log"; "app"])]

let step farthest (name, hops) =
    let next = Map.tryGet name deps |> Option.defaultValue [] |> Seq.map (fun d -> (d, hops + 1))
    let far = if hops > farthest then hops else farthest
    (far, next)

let hops = [("app", 0)] |> Frontier.fold (fun (name, _) -> name) 0 step
print $"the farthest module is {hops} imports away" // 3
```

Each walk stops with an error after 100000 nodes, so a graph that
never ends is a message and not a hang. The limit counts every node
visited, not how deep the walk is. `Tree.fold` and `Tree.walk` do not
recognise a node they have seen, so a subtree two parents share is
visited for each of them: for a structure with sharing or cycles use
`Graph.reach` or `Frontier.fold`.

## Background processes

`within proc h = cmd` runs a background process for the length of a
block. The process and its children are killed however the block
exits.

- `poll watch=h` catches a process that crashes on startup.
- The child's output goes to files; `Proc.tail` reads the last lines.
- Its exit status is a value from `Proc.wait`, not an error.

The [guide](../GUIDE.md#parallelism) walks through an example with a
running server; the [scopes page](scopes.md) covers scopes.
