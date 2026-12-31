# HTTP requests

A request is a record. A constructor builds one, `with` sets what is
optional, and one of three functions sends it.

```weir
type Item = { name: string; count: int }

let app = fun rq ->
    match rq.method, rq.path with
    | Get, "/item" -> Reply.text 200 "{\"name\": \"widget\", \"count\": 3}"
    | _ -> Reply.empty 404

within serve srv handler=app
    let base = $"http://127.0.0.1:{Server.port srv}"
    let item = Http.get $"{base}/item" |> Http.expect |> from json Item
    print $"{item.name} x{item.count}"
    let missing = Http.send (Http.get $"{base}/nope")
    print $"send gives the status: {missing.status}"
    match Http.get $"{base}/nope" |> Http.expect |> try result with
    | Ok _ -> print "not reached"
    | Error _ -> print "expect raises on it"
```

## The request

`Http.get url` is `{ Http.defaults with method = Get; url = url }`.
There is one constructor per method: `get`, `post`, `put`, `delete`,
`patch`, `head`, `options`, `query`. Any other verb is
`method = Other "PURGE"`.

A request is always built from `Http.defaults` or a constructor. A
literal that names every field is refused: the record can gain a field
in any release, and a request built from the defaults takes the new
field's default.

| Field | Type | Default |
|---|---|---|
| `method` | `HttpMethod` | `Get` |
| `url` | `string` | `""` |
| `auth` | `HttpAuth`: `NoAuth`, `Bearer secret`, `Basic (user, secret)` | `NoAuth` |
| `headers` | `seq<string * string>` | `[]` |
| `secretHeaders` | `seq<string * Secret>` | `[]` |
| `body` | `HttpBody` | `NoBody` |
| `timeout` | `Duration` | `30s` |
| `insecure` | `bool`; `true` accepts a certificate that is not trusted | `false` |
| `publicOnly` | `bool`; `true` connects to public addresses only | `false` |

A body is `NoBody`, `Text string`, `Json value` (sent as `to json`
renders it), `RawJson lines` (JSON already rendered) or `Form pairs`
(URL-encoded). The body sets the default `Content-Type`; a header you
set wins.

`url |> Http.withQuery [("q", "a b")]` adds a percent-encoded query
string.

Set `publicOnly = true` on a request whose URL comes from outside the
script. weir then resolves the host itself and refuses a loopback,
private, link-local or cloud metadata address, at the first URL and at
every redirect:

```weir
let fetched = Http.send { Http.get "http://169.254.169.254/latest/" with publicOnly = true } |> try result
print $"{fetched}"
```

At log level `debug` (`WEIR_LOG=debug`, or `Log.setLevel Debug`)
every send writes one line to stderr when it ends: the method, the
URL, each redirect, the status and the time, or the failure. At
`trace` the request and response headers are written too. A
credential never prints ([the guide](../GUIDE.md#http-on-the-wire)
lists what is masked).

What is sent and what is refused before sending (default headers,
redirects, proxies, credentials across origins, the addresses
`publicOnly` refuses) is listed in the guide under
[`Http` on the wire](../GUIDE.md#http-on-the-wire).

## Sending

| Function | Returns | A non-2xx status |
|---|---|---|
| `Http.send` | `HttpResponse`: `status`, `headers`, `body` (lines) | is data: read `status` |
| `Http.expect` | the body, as lines | raises, naming the method, the URL and the status |
| `Http.stream` | `HttpStream`: `status`, `headers`, and the body still unread | raises, as `Http.expect` does |

A transport failure (no route, a refused connection, a timeout, an
untrusted certificate) raises from all three.

`Http.header "etag" response` reads the first value of a header, by
any casing, as an `Option`; `Http.headerAll` gives every value in the
order received. Both take anything with a `headers` field.

To retry, wrap the call in [`retry`](loops.md#retry-and-poll); the client has no
retry setting of its own.

## A body that arrives over time

`Http.send` and `Http.expect` return once the response is whole, so
they cannot follow a subscription or a log that never ends. Open such
a response with `Http.stream`, then read it with `Http.lines`:

```weir
type Tick = { n: int }

let app = fun rq -> Seq.initInfinite (fun i -> {| n = i |} |> to json |> Str.join "") |> Reply.lines 200

within serve srv handler=app
    match Http.get $"http://127.0.0.1:{Server.port srv}/ticks" |> Http.stream |> try result with
    | Error why -> print $"cannot subscribe: {why}"
    | Ok stream ->
        for tick in stream |> Http.lines |> from jsonl Tick |> Seq.take 3 do
            print $"tick {tick.n}"
```

- **Two steps.** `try` reads everything to its left to the end, so
  only the open, which is finite, goes under `|> try result`.
- **`Http.lines`** gives the text one line per element as each
  arrives, lazily. It ends when the server closes the connection. A
  stream is read once: a second `Http.lines` on the same handle
  raises.
- **`timeout` bounds each wait**, not the whole exchange: the
  connection, the headers, then the silence before each line. A
  stream silent for longer raises at the reader.
- **A handle that is not read** within the `timeout` is closed.
- **Format is the adapter's.** A line is a line; `from jsonl T` reads
  JSON lines.
- **Reconnecting is yours.** Keep the last position you handled and
  send it with the next request.

### Server-sent events

An event stream is blocks of `key: value` lines with a blank line
after each. `Seq.splitWhen` cuts the blocks as they
arrive, and [`from node T`](adapters.md#nodes-from-node-t) reads each
into a record:

```weir
type Event = { event: Option<string>; id: Option<int>; data: string }
type Tick = { n: int }

let events lines =
    lines
    |> Seq.splitWhen Str.isEmpty
    |> Seq.map (fun block ->
        let fields = block |> Seq.choose (function | Regex @"^([^:]+): ?(.*)$" (k, v) -> Some (k, v) | _ -> None)
        let data = fields |> Seq.where (fun (k, _) -> k == "data") |> Seq.map (fun (_, v) -> v) |> Str.join "\n"
        let rest = fields |> Seq.where (fun (k, _) -> k <> "data") |> Seq.map (fun (k, v) -> (k, Yaml.plain v))
        DMap (Seq.append [("data", DStr data)] rest) |> from node Event)

let feed = Seq.initInfinite (fun i -> [": keep-alive"; "event: tick"; $"id: {i}"; $"data: {{\"n\": {i}}}"; ""]) |> Seq.collect id
let app = fun rq -> feed |> Reply.lines 200

within serve srv handler=app
    match Http.get $"http://127.0.0.1:{Server.port srv}/events" |> Http.stream |> try result with
    | Error why -> print $"cannot subscribe: {why}"
    | Ok stream ->
        for ev in stream |> Http.lines |> events |> Seq.take 3 do
            let tick = [ev.data] |> from json Tick
            print $"{ev.event} {ev.id} n={tick.n}"
```

- A `:` line is a comment and matches no field. Several `data` lines
  are one value, joined with a line break.
- `Yaml.plain` leaves the typing to the record: `id` reads as an
  `int` here and would read as a `string` under another type.
- `id` is the position to send as `Last-Event-ID` when reconnecting.

An open stream runs no thread of its own. A reader waiting for the
next line does hold the thread it is on, so a handler that relays an
upstream stream, or a `Seq.pmap` over many subscriptions, keeps one
thread per waiting reader.

The server side of a stream, `Reply.lines` and `Reply.events`, is
under [`serve`](scopes.md#serve).
