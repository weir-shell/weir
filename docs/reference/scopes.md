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

SIGINT and SIGTERM unwind the scopes, then weir dies by the signal
(`$?` 130/143). This works at a terminal and detached: a `kill -INT`
or `kill -TERM` sent to a `setsid` or backgrounded weir behaves the
same.

- Cleanup runs on the flow's own thread (a script's, a REPL entry's).
  No statement after the signal runs: a sleep or a wait on a scoped
  process is cut short and the block unwinds from there.
- Running `pmap`, `piter` and `pfirst` arms stop at their next builtin
  call, command or sleep. The script waits for them before any scope
  releases.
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

While a `repeat` runs or a scope is held by
[`until stopped`](#until-stopped), the first SIGINT, SIGTERM or SIGHUP
only asks to stop ([`repeat`](loops.md#repeat)). Nothing is cut or
killed: the loop finishes its iteration, the held scope stops holding,
and the scopes close normally. The second signal is the teardown
above.

Two exceptions, both by design:

- `kill -9` of weir skips cleanup. Only a lock is still released, by
  the kernel.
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
block to remove the directory itself before it exits:

```weir
let digest = within tmp d
    ["payload"] |> File.write $"{d}/f.txt"
    Str.sha256 (File.read $"{d}/f.txt" |> Str.join "-")

print digest[..11]
```

## `cd`

Runs its block in the given directory and restores the previous one
however the block exits. A missing directory is an error, raised
before the block runs, that shows the absolute path.

## `env`

Adds environment variables for every process started in the block.

Inside the block weir's own reads see the overlay too, as `pwd` sees
`within cd`: `Env.get`, `Env.vars`, `Env.load`, `Path.home`, the XDG
helpers (`Path.configHome` and the rest) and a typed `~`. After the
block they read the unchanged process environment.

If the overlay sets `PATH`, commands in the block are looked up on it,
as the child would: `^$tool` heads and `Path.which` included.

Nested overlays combine, inner values winning. An env given on a
capture (`$e(...)`) wins over any enclosing `within env`:

```weir
let vars = [Env.pair "GREETING" "scoped"]

within env vars
    sh -c "echo child sees $GREETING"

print (Env.get "GREETING" |> Option.defaultValue "parent stays clean")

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
and cleanup of the enclosing scopes continues:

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
        Net.portOpen 5432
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

An advisory file lock. It waits for the lock by default; with
`timeout=30s` it raises an error if the time runs out. It works
across processes and across parallel `pmap` workers.

## `proc`

Starts a background process and binds a handle to it. However the
block exits, the process and its children are killed and cleaned up.
Several scoped processes are stopped in reverse order of starting. A
child's own exit status is a value (`Proc.wait`), not an error. The
[guide](../GUIDE.md#parallelism) covers the details: `watch=`, output
files and `Proc.tail`. A process that must outlive the script is a
daemon and belongs under systemd; weir has no `nohup`.

## `serve`

An HTTP server that lives as long as the block:

```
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
is free. There is no `stop`. The listener accepts connections from
this machine only.

The head takes the server's name, then options as `key=value` pairs.
Each pair replaces one field of `Server.defaults`:

| Key | Type | Default |
|---|---|---|
| `port` | `Option<int>` | `None`: a free port, reported by `Server.port` |
| `maxConcurrent` | `int` | the number of processors, at least 8 |
| `bind` | `ServerBind` | `Server.loopback` |
| `maxQueued` | `int` | 16 times the default `maxConcurrent` |
| `bodyTimeout` | `Duration` | `30s` |
| `maxBody` | `Size` | `16MiB` |
| `handler` | `HttpServerRequest -> HttpServerResponse` | answers `GET /` with a page saying no handler is set, anything else with 404 |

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
server:

```
within serve srv port=8080 handler=route

within serve srv = { Server.defaults with port = Some 8080; handler = route }

let cfg = { Server.defaults with port = Some 8080; handler = route }
within serve srv = cfg
```

Exactly one record follows the `=`; the handler is its `handler`
field. A record literal written there that names `port` and
`maxConcurrent` may leave the other fields out; they take their
defaults.

With no block, `until stopped` comes directly under the head. weir
then prints one line on stderr, `serving on http://localhost:<port> —
Ctrl+C to stop` (the bind address in place of `localhost` when one is
set), because nothing else would say where the server is.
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
and `Server.streamErrors`.

### Config

| field | type | default | |
|---|---|---|---|
| `bind` | `ServerBind` | `Server.loopback` | where to listen: `Server.loopback`, `Server.any`, or `ServerBind.create` of an IP address |
| `port` | `Option<int>` | required | `None` picks a free port |
| `maxConcurrent` | `int` | required | handlers at once; the rest queue |
| `maxQueued` | `int` | 16 × the default `maxConcurrent` | requests waiting for a handler; past it, 503 with `Retry-After: 1` |
| `bodyTimeout` | `Duration` | 30s | slower uploads get 408 |
| `maxBody` | `Size` | 16MiB | larger bodies get 413, unbuffered |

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

- `method`: an `HttpMethod`. `QUERY` is `Query`; other valid methods
  are `Other of string`; a malformed one gets 400.
- `path`
- `query`: the raw string, no leading `?`
- `headers`: one pair per value, in arrival order. Repeated headers
  stay whole. Compare names case-insensitively.
- `body`: text, decoded by the `Content-Type` charset (UTF-8 if none).
  Only utf-8, utf-16, utf-32, us-ascii and iso-8859-1 decode; anything
  else gets 415.

### Response

`body` is an `HttpBody`, the same type the `Http` client uses:
`NoBody`, `Text`, `RawJson`, `Form`, `Stream of seq<string>` or
`Events of seq<ServerEvent>`.
`Json value` builds a `RawJson` from a value. The `Reply` module
builds the common responses: `empty`, `text`, `html`, `json`,
`rawJson`, `stream`, `events`, `redirect`, and `header` to add one
header.

`Stream` sends each element as it's produced, as server-sent events:
one event per element, one `data:` line per line, so a newline can't
forge an event. If the seq raises partway through, the client gets a
truncated body (curl exits 18) and the error goes to
`Server.streamErrors`.

When the client disconnects, the stream is cut where it is waiting: a
producer that sleeps or runs a command between elements stops there.
Nothing is recorded as an error.

An open stream doesn't count against `maxConcurrent`: the handler's
slot is free again once it has returned the reply, so subscribers never
keep other requests waiting. A producer that is waiting (a
`Duration.sleep`, a command's next line, an `Http.send`) holds no
thread either, so a server can keep many idle streams open. The number
of open streams isn't capped.

`Events` is a stream whose events carry an id
(`type ServerEvent = { id: string; data: string }`):

```weir-demo
let since n = Seq.initInfinite (fun i -> { id = $"{n + i + 1}"; data = $"message {n + i + 1}" })

let app = fun req ->
    let last = req |> Http.header "last-event-id" |> Option.map Str.toInt |> Option.defaultValue 0
    since last |> Reply.events 200
```

A browser's `EventSource` remembers the last id it received and sends
it as the `Last-Event-ID` header when it reconnects, so the handler
can carry on from there. An id is one line; an empty id sends none.

### Failures

The client gets 500 and `Server.streamErrors` gets a line when:

- the handler raises (`serve handler on GET /x failed: …`)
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
Nothing a handler does happens after the block exits.

A signal skips the 2 seconds and stops handlers at once, unless the
scope is held by `until stopped`: then the first signal gets the
normal 2-second drain.

### Not supported

TLS (use a reverse proxy), WebSockets, request-body streaming, HTTP/2.
