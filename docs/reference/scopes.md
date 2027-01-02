# Scopes

`within` holds a resource for the length of a block and releases it
however the block exits: normally, by an error, by `exit n`, or on a
signal.

| form | holds | on every exit |
|---|---|---|
| `within tmp d` | a fresh directory | removes it |
| `within cd "path"` | the working directory | restores it |
| `within env vars` | an env overlay for child spawns | drops it |
| `within` … `always` | nothing — a body plus cleanup | runs the `always` block |
| `within lock "path"` | an advisory file lock | releases it — the kernel does, even on `kill -9` |
| `within proc h = cmd` | a background process | kills and reaps its tree |
| `within serve s port=8080 handler=route` | an HTTP listener | closes the socket — the port frees |

The block is an ordinary block: its statements run and the last
expression is its value. It also works as a plain statement.

`cmd | exec` is refused inside any `within` block at check time, since
the replaced process would skip the release. Close the scope first and
exec after it. This includes an exec reached through a function called
in the block; one the check can't see is refused when it runs.

### Signals

SIGINT, SIGTERM, SIGHUP (the terminal closed, or `kill -HUP`) and
SIGQUIT (Ctrl+\, no core dump) unwind the scopes, then weir dies by
the signal (`$?` 130/143/129/131). This works at a terminal and
detached: a `kill -INT`, `-TERM` or `-HUP` sent to a `setsid` or
backgrounded weir behaves the same. `nohup weir …` keeps SIGHUP
ignored.

- Cleanup runs on the flow's own thread (a script's, a REPL entry's).
  No statement after the signal runs: a sleep or a wait on a scoped
  process is cut short and the block unwinds from there. A flow stuck
  where no step comes has its cleanups run by a one-second backstop:
  still whole, once, in reverse order.
- The body's commands stop, but the commands (and fan-outs) of an
  `always` block run: teardown commands are what it is for. A cleanup
  that is running, or about to start, when the signal arrives runs
  whole; then weir exits by the signal.
- A signal sent to weir's pid alone (`timeout`, `docker stop`, a CI
  cancel, `kill -INT`) kills the running foreground command's process
  tree, and every fan-out arm's command, whether or not a scope is
  open. A command the teardown kills is reported as the teardown,
  never as "command failed".
- A terminal Ctrl+C with no `tmp`, `proc`, `serve` or `always` scope
  open is different. weir is the terminal's foreground group, so the
  Ctrl+C reached the command too: weir kills nothing and waits for it
  (terraform, make or a Python traceback get to handle the Ctrl+C
  themselves), then dies by SIGINT. A second Ctrl+C kills the command
  and exits at once. A `kill -INT` of an interactive weir in that
  state behaves the same way, so its child may survive.
- The tree kill reaches every descendant still linked to the command
  by parent pid, a `setsid` child included. One that daemonized away
  (`(cmd &)`) is out of reach. The kill is SIGKILL (the child's wait
  status is 137), so a child that traps SIGTERM to flush state, remove
  a lockfile or deregister never gets to: `within proc` doesn't run
  your child's cleanup.
- Running `pmap`, `piter` and `pfirst` arms stop at their next builtin
  call, command, sleep or wait, and no new arm starts. The script
  waits for them before any scope releases, so nothing an arm does
  lands after a lock is released or an `always` begins. A blocked read
  is cut too (a FIFO, a pipe an orphaned grandchild holds); only an
  arm busy inside one builtin's own loop holds the teardown, and a
  second signal still exits.
- A reader closing weir's stdout (`weir s.weir | head -1`) ends the
  script the same way, with exit 141 (bash's SIGPIPE status) and no
  message.
- A second signal during cleanup exits at once: Ctrl+C twice gets you
  out. No cleanup runs after it, every child is killed, and weir dies
  by the first signal.
- At a terminal, commands run by an `always` cleanup start with Ctrl+C
  and Ctrl+\ ignored, so a Ctrl+C reaches the script but doesn't kill
  them. They keep the terminal, so a pager in a cleanup works.
  On Linux and macOS this goes through `/bin/sh`; on a system without
  one the command starts directly and Ctrl+C can reach it.
- Without a terminal, a TERM or HUP sent to the whole group
  (`kill -- -pgid`) can kill a cleanup's running command. If the
  command was a statement, the cleanup carries on. If the cleanup was
  capturing its output, the capture fails: truncated output is never a
  value.
- A hung-up terminal doesn't abort weir. Console writes after the
  hangup are dropped, the cleanups run whole, and weir dies by SIGHUP.
  A command's own write to the dead terminal is that command's
  failure.
- A full or closed stderr (`2>/dev/full`, `2>&-`) never fails a run:
  `printerr`, `Log.*` and the final error write nothing, and the exit
  code is the run's own. A closed stdin reads nothing; a closed stdout
  writes nowhere.

While a `repeat` runs or a scope is held by
[`until stopped`](#until-stopped), the first SIGINT, SIGTERM or SIGHUP
only asks to stop ([`repeat`](loops.md#repeat)). Nothing is cut or
killed: the loop finishes its iteration, the held scope stops holding,
and the scopes close normally. The second signal is the teardown
above.

The exceptions, all by design:

- `kill -9` of weir skips cleanup. Only a lock is still released, by
  the kernel. SIGUSR1, SIGUSR2 and SIGALRM aren't handled either:
  their default action ends weir at once.
- A SIGTERM that weir inherited as ignored stays ignored, as in
  shells.
- A weir started in the background with job control off (`weir … &` in
  a script, `sh -c 'weir … &'`, after `set +m`) inherits SIGINT
  ignored, the shell's rule for background commands. While it keeps a
  controlling terminal, neither Ctrl+C nor `kill -INT` of its pid
  reaches it. Send SIGTERM, or SIGHUP unless `nohup` ignored that too.
  With job control on (`weir … &` or `nohup weir … &` at an
  interactive shell) the job gets its own process group with SIGINT
  live: a terminal Ctrl+C isn't sent to it, and `kill -INT` works as
  usual.

## `tmp`

Creates a fresh directory and binds its path. It is fine for the
block to remove the directory itself before it exits. A directory that
cannot be removed at the exit (a read-only subtree, say) is an error
naming it: `within tmp: permission denied: /tmp/weir-tmp-…`. If the
block is already failing, its own error is the one reported and the
cleanup failure is a note on stderr.

```weir
let digest = within tmp d
    ["payload"] |> File.write $"{d}/f.txt"
    Str.sha256 (File.read $"{d}/f.txt" |> Str.join "-")

print digest[..11]
```

## `cd`

Runs its block in the given directory and restores the previous one
however the block exits. A missing directory is an error, raised
before the block runs, that shows the absolute path; so is a directory
that exists but cannot be entered (no search permission).

A command whose working directory has been deleted, or closed to it,
fails with an error that names the directory:
`cannot start sh: the working directory no longer exists: /path`.

## `env`

Adds environment variables for every process started in the block.

Inside the block weir's own reads see the overlay too, as `pwd` sees
`within cd`: `Env.tryGet`, `Env.vars`, `Env.load`, `Path.home`, the XDG
helpers (`Path.configHome` and the rest) and a `~` written in a
command line. After the
block they read the unchanged process environment.

If the overlay sets `PATH`, commands in the block are looked up on it,
as the child would: `^$tool` heads and `Path.which` included.

Nested overlays combine, inner values winning. An env given on a
capture (`$e(...)`) wins over any enclosing `within env`:

```weir
let vars = [Env.pair "GREETING" "scoped"]

within env vars
    sh -c "echo child sees $GREETING"

print (Env.tryGet "GREETING" |> Option.defaultValue "parent stays clean")

within env HOME="/srv/app"
    print (Path.home ())
```

The variables can also be written right after `within env`, as you
would for one command (`NAME=value cmd`):

```weir
let stage = "prod"
within env STAGE=$stage REGION=eu-1
    sh -c "echo $STAGE in $REGION"
```

A body of one command can go on the same line: `within env A=1 make`,
`within cd "src" make`.

## Bare `within` and `always`

Holds no resource; the `always` block runs however the body exits.
When both the body and the cleanup fail, the body's error is the one
raised, the cleanup's failure is printed to stderr with a marker,
and cleanup of the enclosing scopes continues. A cleanup that fails
after a clean body raises as any error does. `exit` inside `always` is
a check error, since teardown has to finish; `retry` and `poll` there
are fine. A `pfirst` or `within serve` opened inside `always` still
cuts its own losers and late handlers:

```weir
within tmp d
    within lock $"{d}/demo.lock" timeout=10s
        within
            print "one holder at a time"
        always
            print "released either way"
```

## `always` after any kind

Every kind of `within` can take a trailing `always`. It runs inside
the scope while the resource is still held, and the resource is
released afterwards. So the cleanup still sees the `tmp` directory,
runs in the `cd` directory with the `env` overlay, holds the `lock`,
and finds a `proc` or `serve` still running (they are stopped after
it). The bound name is still in scope:

```weir
within tmp d
    ["report"] |> File.write $"{d}/report.txt"
always
    cp $"{d}/report.txt" report.txt
```

It behaves exactly like a bare `within` … `always` nested inside the
scope, so all the rules above apply.

## `until stopped`

Any `within` can end with `until stopped`, the bare one included. The
block runs, then the scope holds until the program is asked to stop,
then closes normally: a `serve` drains its handlers, a `proc` kills its
process tree, `always` runs whole. The statements after it run, and the
program exits 0. This is how a server or sidecar stays up until the
operator stops it:

```weir-demo
within serve srv port=8080 handler=route
    print $"listening on {Server.port srv}"
until stopped

print "server stopped"
```

The stop request is the first SIGINT, SIGTERM or SIGHUP (Ctrl+C on
Windows) while the scope is held. It cuts and kills nothing: handlers
in flight get the normal two-second drain, not the signal path's
immediate cut.

- A second signal is the usual [teardown](#signals).
- A signal while the block is still running is the usual teardown
  too; the scope only listens for the request once it holds.
- If a stop was already requested (say, by a `repeat` that ended on
  it), the scope doesn't hold and closes right after its block.
- At the prompt, the first Ctrl+C ends the hold and the prompt
  returns.

`always` comes after `until stopped`: hold, then clean up, then
release. Undoing a set-up when the operator stops the script needs no
resource at all:

```weir-demo
within
    kubectl scale deploy/worker --replicas=1
until stopped
always
    kubectl scale deploy/worker --replicas=0
```

Scoped processes nest. A tunnel held for as long as the script runs,
with a server behind it:

```weir-demo
within proc fwd = kubectl port-forward svc/db 5432:5432
    poll timeout=30s interval=200ms watch=fwd
        Net.portOpen "127.0.0.1" 5432
    within proc tun = ssh -N -R 9000:localhost:8080 bastion
        within serve srv port=8080 handler=route
            print "up"
        until stopped
print "tunnels closed"
```

The inner scope holds; when it is asked to stop, the server drains,
then `ssh` and `kubectl` are killed in reverse order of starting.

`until stopped` is refused inside `plan` (a dry run can't wait for a
signal) and `pure`. `stopped` is not a value, just a word after a
`within`'s `until`; any other word there is an error. Written after
`always`, it's an error that gives the right order.

## `lock`

An advisory file lock, held for the block. The file is created if
missing and nothing is bound. It waits for the lock by default; with
`timeout=30s` it raises an error if the time runs out. A negative
timeout, an empty path or a directory is an error.

- It excludes other processes and other `pmap` arms (flock semantics,
  per open file), and works with `flock(1)`.
- The kernel releases it however weir dies, `kill -9` included.
- Advisory means a process that doesn't ask for the lock can ignore
  it. On NFS and other network filesystems advisory locks are
  unreliable; use a local path.
- Taking a lock you already hold (nested, or through a function)
  waits like any other contender, so give it a timeout.
- It is the only lock weir takes, so on Linux and macOS the block can
  read and write the locked file itself. On Windows the lock is a
  sharing mode and the holder's own reads fail: lock a sidecar file
  (`within lock "state.json.lock"`), which works everywhere.

## `proc`

Starts a background process and binds a handle to it. However the
block exits, the process and its children are killed and cleaned up.
Several scoped processes are stopped in reverse order of starting. A
child's own exit status is a value (`Proc.wait`), not an error: a
failure shows through `poll watch=` or `Proc.wait` and nowhere else.

- The command takes splices and env prefixes like any command.
  Pipelines and reifiers are refused (compose inside `sh -c`), and the
  block starts on the next line.
- Both of the child's streams go to files in a private temp
  directory, never to weir's terminal or stdout, so a server that logs
  to stdout can't corrupt `weir script | next`. The files are bounded
  by disk, not memory.
- `Proc.tail` returns at most 100 lines: the last lines of stderr
  first, then the last lines of stdout to fill what is left, never
  interleaved. It reads the last 1 MiB of each file; a line cut by
  that window starts with `…`.
- `poll watch=h` fails at the next interval tick if the child has
  died, with its last output in the error, and reports the child's
  state on a timeout.
- There is no `&`. A plain command is synchronous, so the only way a
  child outlives weir is weir dying while it waits: the group signal
  or the terminal's hangup then reaps the child, unless the child
  ignores both.

The
[guide](../GUIDE.md#parallelism) covers the details: `watch=`, output
files and `Proc.tail`. A process that must outlive the script is a
daemon and belongs under systemd; weir has no `nohup`.

## `serve`

An HTTP server that lives as long as the block:

```weir-demo
let route = fun rq ->
    match rq.method, rq.path with
    | Get, "/health" -> Reply.text 200 "ok"
    | _ -> Reply.text 404 "not found"

within serve srv port=8080 handler=route
    print $"listening on {Server.port srv}"
until stopped
```

The handler is a plain function, `HttpServerRequest ->
HttpServerResponse`, called once per request. Route with `match`.
When the block exits, however it exits, the socket closes and the port
is free. There is no `stop`. By default the listener accepts
connections from this machine only; `bind` changes that (see
[Where it listens](#where-it-listens)).

The head takes the server's name, then options as `key=value` pairs.
Each pair replaces one field of `Server.defaults`; [Config](#config)
lists the fields and their defaults.

A plain value for an `Option` key means `Some`: `port=8080` is
`port=(Some 8080)`, and `port=None` still asks for a free port. This
holds in `key=value` options only (`retry timeout=2m` too); a record
you write takes the `Some`.

```weir
let route = fun rq -> Reply.text 200 $"you asked for {rq.path}"

within serve srv handler=route
    let reply = Http.get $"http://127.0.0.1:{Server.port srv}/hello" |> Http.expect |> Seq.head
    print reply
```

The options are the record `ServerConfig`, so the same server can be
written with a record after `=`. These three heads are the same
server (each is followed by its block, or by `until stopped`):

```weir-demo
within serve srv port=8080 handler=route
until stopped

within serve srv = { Server.defaults with port = Some 8080; handler = route }
until stopped

let cfg = { Server.defaults with port = Some 8080; handler = route }
within serve srv = cfg
until stopped
```

Exactly one record follows the `=`; the handler is its `handler`
field. A record literal written there that names `port` and
`maxConcurrent` may leave the other fields out; they take their
defaults.

With no block, `until stopped` comes directly under the head. weir
then prints one line on stderr, `serving on http://localhost:<port> —
Ctrl+C to stop` (the bind address in place of `localhost` when one is
set).
With a block it prints nothing: the block is where you announce it.

```weir-demo
within serve srv port=8080 handler=route
until stopped
```

A head with neither a block nor `until stopped` is an error.

Without [`until stopped`](#until-stopped) the server closes as soon as
the block's body finishes, which suits tests and one-shot exchanges.
With it, the server runs until Ctrl+C or SIGTERM, then drains.

The handle supports `Server.port` (the bound port), `Server.running`
and `Server.streamErrors`, which holds the most recent 1,000 errors,
each at most 4,096 characters (see [Failures](#failures)).

`within serve` is refused inside `plan`: its handlers run on the
server's threads, outside the capture.

### Config

| field | type | default | meaning |
|---|---|---|---|
| `bind` | `ServerBind` | `Server.loopback` | where to listen: `Server.loopback`, `Server.any`, or `ServerBind.create` of an IP address |
| `port` | `Option<int>` | `None` | `None` picks a free port, reported by `Server.port` |
| `maxConcurrent` | `int` | the number of processors, at least 8 | handlers at once; the rest queue |
| `maxQueued` | `int` | 16 times the default `maxConcurrent` | requests waiting for a handler; past it, 503 with `Retry-After: 1` |
| `bodyTimeout` | `Duration` | `30s` | slower uploads get 408 |
| `maxBody` | `Size` | `16MiB` | larger bodies get 413, unbuffered |
| `handler` | `HttpServerRequest -> HttpServerResponse` | answers `GET /` with a page saying no handler is set, anything else with 404 | what answers each request |

These are the defaults of `Server.defaults`, which `key=value` options
and `{ Server.defaults with … }` start from. A `ServerConfig` is built
from them: a literal that names every field is refused, since the
record can gain a field in any release.

The body is read before a handler slot is taken, so a slow upload
doesn't hold one. Pipelined requests are answered in order.

### Where it listens

By default, `bind = Server.loopback`: it listens on `127.0.0.1` and `[::1]`
(skipped if the host has no IPv6), reachable from this machine only.
A request whose `Host` is not `127.0.0.1`, `localhost` or `[::1]`
gets 404, which stops a browser on the same machine being pointed at
it through a name an attacker controls. For a public address behind a
reverse proxy, keep the default and have the proxy pass a loopback
`Host`; nginx's default `proxy_pass http://127.0.0.1:8080` does.

`bind = Server.any` listens on every interface: one dual-stack socket on
`[::]`, or `0.0.0.0` if the host has no IPv6. An IP address listens on
that address alone. The `Host` check follows the address, not the
word: `"127.0.0.1"` or `"::1"` keep it, anything reachable from
another machine drops it and every `Host` reaches the handler. A
pod's probes and its Service name have no fixed spelling to list.

```weir-demo
within serve srv bind=Server.any port=8080 handler=route
until stopped
```

`ServerBind.create "10.0.0.5"` builds one from text, and raises on
anything that is not `loopback`, `any` or an IP address. Declare a
field as `ServerBind` and the check happens where the value is read:

```weir-demo
type Config = {
    [<Default "loopback">]
    APP_BIND: ServerBind
}
let cfg = Env.load Config          // APP_BIND=localhost fails here, naming the variable
within serve srv bind=cfg.APP_BIND handler=route
until stopped
```

### Request

The server makes each request. To test a handler without a server,
build one from `Server.request`, a GET of `/` with no query, headers
or body: `route { Server.request with path = "/health" }`. A literal
that names every field is refused, since the record can gain a field
in any release.

- `method`: an `HttpMethod`: `Get`, `Post`, `Put`, `Delete`, `Patch`,
  `Head`, `Options` or `Query`. Any other valid verb is `Other` with
  its name (`Other "TRACE"`); a malformed one gets 400.
- `path`: percent-decoded (`/caf%C3%A9` arrives as `/café`), except
  that a `%2F` stays, so a slash inside a segment never splits it; dot
  segments are normalised. A malformed escape (`%zz`, a lone `%`) gets
  400 before any handler, and so does a path that decodes to a control
  character (`%0d%0a`). One limit: a request for `%2F` and one for
  `%252F` both arrive as the text `%2F`, so a handler can't tell an
  encoded slash from an encoded `%2F`.
- `query`: the raw string, no leading `?`
- `headers`: one pair per value, in arrival order. Repeated headers
  stay whole. Compare names case-insensitively.
- `body`: text, decoded by the `Content-Type` charset (UTF-8 if none).
  Only utf-8, utf-16, utf-32, us-ascii and iso-8859-1 decode; anything
  else gets 415.

### Response

`body` is an `HttpBody`, the same type the `Http` client uses:
`NoBody`, `Text`, `RawJson`, `Form`, `Lines of seq<string>` or
`Events of seq<ServerEvent>`.
`Json value` builds a `RawJson` from a value. The `Reply` module
builds the common responses: `empty`, `text`, `html`, `json`,
`rawJson`, `lines`, `events`, `redirect`, and `header` to add one
header.

`Lines` and `Events` are the two streamed bodies: each element is
sent as it's produced, and the status and headers go out as soon as
the handler returns, before the first element. If the seq raises
partway through, the client gets a truncated body (curl exits 18) and
the error goes to `Server.streamErrors`.

`Lines` sends plain text, one element per line: the way to stream
JSONL, a log or a long download. The content type is `text/plain`
unless the handler sets one. An element that holds a line break fails
the stream, so a reader can rely on one line being one element:

```weir
let app = fun req ->
    Seq.initInfinite (fun i -> {| n = i |} |> to json |> Str.join "")
    |> Reply.lines 200
    |> Reply.withHeader "Content-Type" "application/x-ndjson"

let _server = { Server.defaults with handler = app }
```

`Events` sends server-sent events, the format a browser's
`EventSource` reads: one event per element, one `data:` line per line
of its data, so a newline can't forge an event.

When the client disconnects, the stream is cut where it is waiting: a
producer that sleeps or runs a command between elements stops there.
Nothing is recorded as an error.

An open stream doesn't count against `maxConcurrent`: the handler's
slot is free again once it has returned the reply, so subscribers never
keep other requests waiting. A producer that is waiting (a
`Duration.sleep`, a command's next line, an `Http.send`) holds no
thread either, so a server can keep many idle streams open. The number
of open streams isn't capped.

An event carries an id
(`type ServerEvent = { id: string; data: string }`):

```weir
let since n = Seq.initInfinite (fun i -> { id = $"{n + i + 1}"; data = $"message {n + i + 1}" })

let app = fun req ->
    let last = req |> Http.header "last-event-id" |> Option.map Int.parse |> Option.defaultValue 0
    since last |> Reply.events 200

let _server = { Server.defaults with handler = app }
```

A browser's `EventSource` remembers the last id it received and sends
it as the `Last-Event-ID` header when it reconnects, so the handler
can carry on from there. An id is one line (a line break or a NUL in
one fails the stream); an empty id sends none.

A HEAD, 1xx, 204 or 304 reply carries no body bytes whatever the
handler returned; HEAD still declares the GET's length. Framing and
hop-by-hop headers a handler returns (`Transfer-Encoding`,
`Content-Length`, `Connection`, `Keep-Alive`, `TE`, `Trailer`,
`Upgrade`) are dropped: the server frames the response.

### Failures

The client gets 500 and `Server.streamErrors` gets a line when:

- the handler raises (`serve handler on GET /x failed: …`; a method
  or path longer than 256 characters is cut there, with its length)
- it returns a status outside 100–999
- a response header can't be sent (bad name, or a control or
  non-ASCII character in the value)

`exit n` in a handler stops the server, runs pending cleanups and
exits the script with `n`. A REPL Ctrl+C during a handler closes the
connection unanswered and records nothing.

### Shutdown

When the block exits, the port frees at once and queued requests are
dropped. Running handlers get 2 seconds, between them, to finish.
After that each is stopped at its next builtin call, command, sleep
or request, its commands are killed, and its response is discarded.
Nothing a handler does happens after the block exits. A stopped
handler's own `always` cleanup still runs whole, however long it
takes, before the scope returns; a handler busy in pure computation
holds the return until its next step.

A signal skips the 2 seconds and stops handlers at once, unless the
scope is held by `until stopped`: then the first signal gets the
normal 2-second drain. The close itself waits at most 2 seconds, then
joins the handlers' cleanups.

### Not supported

TLS (use a reverse proxy), WebSockets, request-body streaming, HTTP/2.
