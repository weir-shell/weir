module Weir.Serve

// the typed server boundary [D:http-serve] — a standalone .NET leg
// (like Http.fs, the client twin): primitives in, primitives out, no
// Value dependency, so Builtins owns the Value<->primitive translation.
// The server is Kestrel from the ASP.NET Core shared framework, driven
// directly — no generic host, no console lifetime, no log provider
// [D:serve-kestrel]. Kestrel pushes a request delegate per request; Eval
// pulls (accept, readRequest, writeResponse), so the delegate parks each
// request on a channel and awaits the worker's finish. This module owns
// the socket lifetime: Serve.start binds, Serve.stop unbinds — the
// within-serve scope wires stop to the finally + signal hook so the
// socket frees on every exit [D:http-serve].

open System
open System.Net
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Threading.Channels
open Microsoft.AspNetCore.Hosting.Server
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.AspNetCore.Server.Kestrel.Core
open Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets
open Microsoft.Extensions.Logging.Abstractions
open Microsoft.Extensions.Options

// the request as flat primitives, the server mirror of Http.Req: no
// url (path + query instead), no auth/timeout/insecure (client
// concerns) — the shared family is HttpMethod + header pairs + the
// body union, never a second copy [D:http-serve]
type SReq = {
    Method: string
    Path: string
    // the raw query string without the leading '?' (empty when none);
    // the handler splits it (weir's Str.splitOnce / Http.withQuery
    // shape), so the server stays out of query-DSL business
    Query: string
    Headers: (string * string) list
    Body: string
}

// the response body, the server side of the shared HttpBody union
// [D:http-serve]: NoBody/Text/Json mirror the client cases; Stream is
// the server-only case — a lazy line source written chunked as it is
// pulled (SSE-shaped), the pattern print set for streaming, server-side
type SBody =
    | RNoBody
    | RText of string
    | RJson of string
    // the urlencoded case [D:http-dx], pre-encoded by the caller (the
    // shared Http.formUrlEncode) — written like RText with its own type
    | RForm of string
    // the lazy body [D:http-serve]: each element written and flushed as
    // produced, so a client sees bytes before the seq ends (the
    // incremental law the acceptance pins). Chunked transfer, one SSE
    // event per element, one `data:` line per line of it. Each element is
    // (id, data): a non-empty id rides as the event's `id:` field
    // [D:serve-event-id]
    | RStream of seq<string * string>
    // plain lines, flushed as produced [D:reply-lines]: the same
    // incremental write with no event framing; the elements are the
    // caller's to pull
    | RLines

type SResp = {
    Status: int
    Headers: (string * string) list
    Body: SBody
}

/// the request-body bounds, applied as the body is read
/// [D:serve-body-timeout] [D:serve-max-body]
type Limits = {
    BodyTimeoutMs: int
    MaxBody: int64
    // how many requests may wait for a handler slot [D:serve-queue]
    MaxQueued: int
}

/// where the listener binds [D:serve-bind]: Loopback is the local
/// posture (127.0.0.1 and ::1, a Host allowlist); Any is every interface
/// (:: dual-stack, 0.0.0.0 without IPv6); Addr is one address as written
type Bind =
    | Loopback
    | Any
    | Addr of IPAddress

/// the config's `bind` string as a Bind: the two words, or an IP literal
let bindOf (s: string) : Bind option =
    match s.Trim().ToLowerInvariant() with
    | "loopback" -> Some Loopback
    | "any" -> Some Any
    | t ->
        // an address as written: the parser also takes `8080` and `127.1`
        // (an integer, a short form), which here are mistakes
        match IPAddress.TryParse t with
        | true, a when a.AddressFamily <> Sockets.AddressFamily.InterNetwork || t.Split('.').Length = 4 -> Some(Addr a)
        | _ -> None

/// the bind as the announce and the bind error show it: host form, an
/// IPv6 literal bracketed
let bindText (b: Bind) : string =
    match b with
    | Loopback -> "localhost"
    | Any -> "0.0.0.0"
    | Addr a when a.AddressFamily = Sockets.AddressFamily.InterNetworkV6 -> $"[{a}]"
    | Addr a -> string a

// the body as the request delegate read it, before any handler slot is
// taken [D:serve-kestrel]: a slow or oversized body is settled here, so
// it never holds one of maxConcurrent
type private BodyRead =
    | BodyText of string
    | BodyTimedOut
    | BodyOverMax
    // read whole, in a declared charset weir cannot decode [D:serve-charset]
    | BodyCharset of string

/// one parked request: Kestrel's context, the pre-read body, and the
/// completion its request delegate awaits. Opaque outside this module.
[<ReferenceEquality>]
type SCtx = private {
    Http: HttpContext
    Body: BodyRead
    Done: TaskCompletionSource
    // writes and detach serialize on it [D:serve-drain]: once
    // detached (scope closed past the drain), a late handler's
    // writes are dropped, never raced against Kestrel's own end
    Gate: obj
    mutable Detached: bool
    // a refused body's connection close, applied with the head
    mutable CloseAfter: bool
}

// the listener handle: the socket lifetime lives here, closed by stop
// on every scope exit path [D:http-serve]
type Handle = {
    Server: KestrelServer
    // the port actually bound [D:serve-port-option] — read back from
    // the listener after start, so an asked-for free port is reported
    mutable Port: int
    // where the listener was asked to bind [D:serve-bind]
    Bind: Bind
    // the addresses actually bound [D:serve-loopback-names]
    Bound: string list
    // every bound address is loopback — the Host allowlist's condition
    // [D:serve-bind]: the word or a loopback literal, never the spelling
    LoopbackOnly: bool
    mutable Closed: bool
    Queue: Channel<SCtx>
    // the requests parked on Queue and not yet accepted [D:serve-queue]
    // — counted here, a single-reader channel cannot be asked
    mutable Waiting: int
    // the bodies being read, not yet parked [D:serve-queue]: they count
    // toward maxQueued, or a peer holds one buffer per connection it opens
    mutable Reading: int
    // every parked request whose delegate still awaits — what stop
    // detaches when the drain runs out [D:serve-drain]
    Live: Collections.Concurrent.ConcurrentDictionary<SCtx, unit>
    LiveLock: obj
    // the stream-producer failure channel [D:serve-stream]: a Stream
    // body whose producer raises mid-flight records its message here
    // (Server.streamError surfaces it, Proc.wait's shape); it is not a
    // raise out of the handler. Guarded by its own lock — worker threads
    // write it, the scope reads it.
    StreamErrors: System.Collections.Generic.List<string>
    StreamErrorLock: obj
}

let private await (t: Task) = t.GetAwaiter().GetResult()

/// release a parked request's delegate without a response: abort the
/// connection (outside the gate, so a flush blocked on a slow client
/// returns), then latch Detached so later writes are dropped
let private detach (s: SCtx) : unit =
    (try
        s.Http.Abort()
     with _ ->
         ())

    lock s.Gate (fun () -> s.Detached <- true)
    s.Done.TrySetResult() |> ignore

/// whether a Host names this server [D:serve-loopback-names]: one of the
/// loopback names, any port. A foreign name is refused before any handler
/// runs — the loopback posture, which is also a DNS-rebinding guard
/// [D:serve-kestrel]. An HTTP/1.0 request may omit Host. A listener bound
/// past loopback has no names of its own: every Host passes [D:serve-bind]
let private hostOk (loopbackOnly: bool) (authority: string) (http10: bool) : bool =
    if not loopbackOnly then
        true
    elif String.IsNullOrEmpty authority then
        http10
    else
        match HostString(authority).Host.ToLowerInvariant() with
        | "127.0.0.1"
        | "localhost"
        | "[::1]" -> true
        | _ -> false

let private rawTarget (http: HttpContext) : string =
    match http.Features.Get<IHttpRequestFeature>() with
    | null -> http.Request.Path.Value + http.Request.QueryString.Value
    | f -> f.RawTarget

// the request target as a Uri: origin-form joins a fixed authority, so the
// path loses its dot segments (a `%2e` among them) and keeps its other
// escapes for decodePath; absolute-form is its own Uri
let private targetUri (raw: string) : Uri option =
    let ok, u =
        if raw.StartsWith "/" then
            Uri.TryCreate("http://localhost" + raw, UriKind.Absolute)
        else
            Uri.TryCreate(raw, UriKind.Absolute)

    if ok then Some u else None

// the path a handler sees [D:serve-path-decoded]: percent-decoded, except
// `%2F` — a slash inside a segment must not split it — which stays, spelled
// `%2F`; the dot segments are already normalised by the Uri (a `%2e` is one)
let private decodePath (p: string) : string =
    RegularExpressions.Regex.Split(p, "%2[Ff]")
    |> Array.map Uri.UnescapeDataString
    |> String.concat "%2F"

let private badEscape =
    RegularExpressions.Regex("%(?![0-9A-Fa-f]{2})", RegularExpressions.RegexOptions.Compiled)

let private badPathByte =
    RegularExpressions.Regex("[\u0000-\u001F\u007F]", RegularExpressions.RegexOptions.Compiled)

/// a `%` not followed by two hex digits is no escape [D:serve-path-decoded]:
/// refused with 400 before any handler, never re-escaped or passed through;
/// so is a path that decodes to a control character — a `%0d%0a` would
/// forge a line wherever the handler writes its path
let private pathFault (raw: string) : string option =
    let path =
        match raw.IndexOf '?' with
        | -1 -> raw
        | i -> raw.Substring(0, i)

    if badEscape.IsMatch path then
        Some "malformed percent-escape in request path"
    elif badPathByte.IsMatch(decodePath path) then
        Some "control character in request path"
    else
        None

/// the request body's text encoding: the Content-Type charset, UTF-8 when
/// none is declared; a charset the runtime does not know is the Error,
/// never a guessed UTF-8 decode [D:serve-charset]
let private bodyEncoding (http: HttpContext) : Result<Encoding, string> =
    match http.Request.ContentType with
    | null -> Ok Encoding.UTF8
    | ct ->
        match Net.Http.Headers.MediaTypeHeaderValue.TryParse ct with
        | true, mt when not (String.IsNullOrWhiteSpace mt.CharSet) ->
            let cs = mt.CharSet.Trim().Trim('"')

            try
                Ok(Encoding.GetEncoding cs)
            with _ ->
                Error cs
        | _ -> Ok Encoding.UTF8

/// read the whole body under the deadline and the size bound
/// [D:serve-body-timeout] [D:serve-max-body], on the delegate (no thread,
/// no slot): the bound counts bytes as they arrive, so a chunked body with
/// no Content-Length is bounded too. The deadline is the only rate rule —
/// Kestrel's minimum body data rate is off [D:serve-kestrel].
let private readBody (http: HttpContext) (lim: Limits) : Task<BodyRead> =
    task {
        let req = http.Request

        let canHaveBody =
            match http.Features.Get<IHttpRequestBodyDetectionFeature>() with
            | null -> true
            | f -> f.CanHaveBody

        if not canHaveBody then
            return BodyText ""
        else
            // a declared length is Kestrel's to enforce: its own refusal
            // closes the connection at once instead of draining the unread
            // body. A chunked body is counted here — Kestrel's count takes
            // in framing (a 3-byte chunked body trips a 10-byte bound).
            match http.Features.Get<IHttpMaxRequestBodySizeFeature>() with
            | null -> ()
            | f when f.IsReadOnly -> ()
            | f ->
                f.MaxRequestBodySize <-
                    (if req.ContentLength.HasValue then
                         Nullable lim.MaxBody
                     else
                         Nullable())

            use cts = new CancellationTokenSource(lim.BodyTimeoutMs)
            use ms = new IO.MemoryStream()
            let buf = Array.zeroCreate<byte> 65536
            let mutable result = None

            try
                while result.IsNone do
                    let! n = req.Body.ReadAsync(buf.AsMemory(), cts.Token)

                    if n = 0 then
                        match bodyEncoding http with
                        | Ok enc ->
                            ms.Position <- 0L
                            use r = new IO.StreamReader(ms, enc)
                            result <- Some(BodyText(r.ReadToEnd()))
                        | Error cs -> result <- Some(BodyCharset cs)
                    else
                        ms.Write(buf, 0, n)

                        if ms.Length > lim.MaxBody then
                            result <- Some BodyOverMax
            with
            | :? OperationCanceledException when cts.IsCancellationRequested -> result <- Some BodyTimedOut
            | :? Microsoft.AspNetCore.Http.BadHttpRequestException as b when b.StatusCode = 413 ->
                result <- Some BodyOverMax

            return result.Value
    }

/// the overload answer [D:serve-queue]: 503 and when to come back. An
/// unread body cannot stay in frame, so that connection closes.
let private refuseBusy (http: HttpContext) (bodyUnread: bool) : Task =
    task {
        http.Response.StatusCode <- 503
        http.Response.ContentType <- "text/plain; charset=utf-8"
        http.Response.Headers.RetryAfter <- "1"

        if bodyUnread then
            http.Response.Headers.Connection <- "close"

        http.Response.ContentLength <- Nullable 11L
        do! http.Response.WriteAsync "server busy"
    }

/// the request delegate [D:serve-kestrel]: refuse a foreign Host, read the
/// body, park the request on the channel, and await the worker's finish.
/// Runs on Kestrel's pool — a parked request costs no thread.
let private onRequest (h: Handle) (lim: Limits) (features: IFeatureCollection) : Task =
    task {
        let http = DefaultHttpContext features :> HttpContext
        let raw = rawTarget http

        let authority =
            if raw.StartsWith "/" then
                http.Request.Headers.Host.ToString()
            else
                match targetUri raw with
                | Some u -> u.Authority
                | None -> ""

        if not (hostOk h.LoopbackOnly authority (http.Request.Protocol = "HTTP/1.0")) then
            http.Response.StatusCode <- 404
            http.Response.ContentType <- "text/plain; charset=utf-8"
            http.Response.ContentLength <- Nullable 12L
            do! http.Response.WriteAsync "unknown host"
        elif (pathFault raw).IsSome then
            // the body is left unread, so the connection closes after
            let msg = (pathFault raw).Value
            http.Response.StatusCode <- 400
            http.Response.Headers.Connection <- "close"
            http.Response.ContentType <- "text/plain; charset=utf-8"
            http.Response.ContentLength <- Nullable(int64 msg.Length)
            do! http.Response.WriteAsync msg
        elif Volatile.Read(&h.Waiting) + Interlocked.Increment(&h.Reading) > lim.MaxQueued then
            // full before the body is read: refuse without buffering it
            Interlocked.Decrement(&h.Reading) |> ignore
            do! refuseBusy http true
        else
            let! body =
                task {
                    try
                        return! readBody http lim
                    finally
                        Interlocked.Decrement(&h.Reading) |> ignore
                }

            let s = {
                Http = http
                Body = body
                Done = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                Gate = obj ()
                Detached = false
                // a refused body is left unread, so the connection
                // cannot stay in frame past the refusal
                CloseAfter =
                    (match body with
                     | BodyText _
                     | BodyCharset _ -> false
                     | _ -> true)
            }

            // add-then-check against stop's set-then-sweep, under one lock:
            // either stop sees this request in Live or it sees Closed
            // the queue may have filled while this body was read
            // [D:serve-queue]: None is that refusal
            let parked =
                lock h.LiveLock (fun () ->
                    if h.Closed then
                        Some false
                    elif h.Waiting >= lim.MaxQueued then
                        None
                    else
                        h.Live[s] <- ()
                        let wrote = h.Queue.Writer.TryWrite s

                        if wrote then
                            Interlocked.Increment(&h.Waiting) |> ignore

                        Some wrote)

            match parked with
            | Some true ->
                do! s.Done.Task
                h.Live.TryRemove s |> ignore
            | Some false ->
                h.Live.TryRemove s |> ignore
                http.Abort()
            | None -> do! refuseBusy http s.CloseAfter
    }

// a free port, asked of the kernel [D:serve-port-option]: picked up
// front so 127.0.0.1 and ::1 bind the SAME port (two `:0` listens would
// pick two), then handed to the listener like an explicit one. Probed on
// the bind's own address [D:serve-bind]
let private freePort (probe: IPAddress) : int =
    use s =
        new Sockets.Socket(probe.AddressFamily, Sockets.SocketType.Stream, Sockets.ProtocolType.Tcp)

    s.Bind(IPEndPoint(probe, 0))
    (s.LocalEndPoint :?> IPEndPoint).Port

let private socketErrorIn (codes: Sockets.SocketError list) (ex: exn) : bool =
    let rec go (e: exn) =
        match e with
        | null -> false
        | :? Sockets.SocketException as se -> List.contains se.SocketErrorCode codes
        | e -> go e.InnerException

    go ex

let private addressInUse (ex: exn) : bool =
    socketErrorIn [ Sockets.SocketError.AddressAlreadyInUse ] ex

/// bind bind:port and start serving; port 0 binds a free port, and the
/// handle's Port is the one bound [D:serve-port-option]. Raises a worded
/// error on a bind failure (a port already taken is the common one — the
/// acceptance's "second bind succeeds after close" pins the inverse)
/// [D:http-serve]
let start (bind: Bind) (port: int) (lim: Limits) : Handle =
    // loopback by default — a reverse-proxy posture, no TLS (TLS is the
    // proxy's, a stated bounded-out) [D:http-serve]. ::1 sits beside
    // 127.0.0.1 [D:serve-loopback-names]; a host with no IPv6 loopback
    // binds 127.0.0.1 alone. Any is :: dual-stack, 0.0.0.0 without IPv6
    // — one socket, both families; two would collide [D:serve-bind]
    let probe =
        match bind with
        | Loopback -> IPAddress.Loopback
        | Any -> IPAddress.Any
        | Addr a -> a

    // the address as the bind error names it
    let where =
        match bind with
        | Loopback -> "127.0.0.1"
        | b -> bindText b

    // the probe binds the address too: one that is not this machine's
    // fails here, and says so in the same words as the listen
    let port =
        if port <> 0 then
            port
        else
            try
                freePort probe
            with ex ->
                failwith $"serve: cannot listen on {where} — the listener could not open: {ex.Message}"

    let build (addrs: IPAddress list) =
        let opts = KestrelServerOptions()
        // the settings weir pins rather than inherits [D:serve-kestrel]
        opts.AddServerHeader <- false
        // set per request by readBody
        opts.Limits.MaxRequestBodySize <- Nullable()
        // bodyTimeout bounds the body read; a second, rate-shaped rule
        // would refuse a slow upload the documented deadline admits
        opts.Limits.MinRequestBodyDataRate <- null
        opts.Limits.MaxRequestLineSize <- 256 * 1024
        opts.Limits.MaxRequestHeaderCount <- 1000

        for a in addrs do
            opts.Listen(a, port, fun lo -> lo.Protocols <- HttpProtocols.Http1)

        let transport =
            SocketTransportFactory(Options.Create(SocketTransportOptions()), NullLoggerFactory.Instance)

        new KestrelServer(Options.Create opts, transport, NullLoggerFactory.Instance)

    let h0 server (addrs: IPAddress list) = {
        Server = server
        Port = port
        Bind = bind
        Bound = addrs |> List.map string
        LoopbackOnly = addrs |> List.forall IPAddress.IsLoopback
        Closed = false
        Queue = Channel.CreateUnbounded<SCtx>(UnboundedChannelOptions(SingleReader = true))
        Waiting = 0
        Reading = 0
        Live = Collections.Concurrent.ConcurrentDictionary<SCtx, unit>(HashIdentity.Reference)
        LiveLock = obj ()
        StreamErrors = System.Collections.Generic.List<string>()
        StreamErrorLock = obj ()
    }

    let run (addrs: IPAddress list) =
        let server = build addrs
        let h = h0 server addrs

        let app = {
            new IHttpApplication<IFeatureCollection> with
                member _.CreateContext f = f
                member _.ProcessRequestAsync f = onRequest h lim f
                member _.DisposeContext(_, _) = ()
        }

        try
            await (server.StartAsync(app, CancellationToken.None))

            // the bound port as the listener reports it [D:serve-port-option]
            match server.Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>() with
            | null -> ()
            | f ->
                f.Addresses
                |> Seq.tryPick (fun a ->
                    match Uri.TryCreate(a, UriKind.Absolute) with
                    | true, u when u.Port > 0 -> Some u.Port
                    | _ -> None)
                |> Option.iter (fun p -> h.Port <- p)

            h
        with ex ->
            (try
                server.Dispose()
             with _ ->
                 ())

            raise ex

    let unwrap (ex: exn) =
        match ex with
        | :? AggregateException as a when not (isNull a.InnerException) -> a.InnerException
        | e -> e

    let v6Absent (ex: exn) =
        socketErrorIn
            [
                Sockets.SocketError.AddressFamilyNotSupported
                Sockets.SocketError.AddressNotAvailable
            ]
            ex

    // the v6-inclusive listen, with its v4-only stand-in where the host
    // has no IPv6
    let withV6 (v6: IPAddress list) (v4: IPAddress list) =
        if Sockets.Socket.OSSupportsIPv6 then
            try
                run v6
            with ex when v6Absent (unwrap ex) ->
                run v4
        else
            run v4

    try
        match bind with
        | Loopback -> withV6 [ IPAddress.Loopback; IPAddress.IPv6Loopback ] [ IPAddress.Loopback ]
        | Any -> withV6 [ IPAddress.IPv6Any ] [ IPAddress.Any ]
        | Addr a -> run [ a ]
    with ex ->
        // the bind failure in its own words — the port is the fact the
        // caller needs; a taken port is named as such, never as the
        // runtime's "Failed to bind to address" line
        let why =
            if addressInUse ex then
                "the port is already in use (another process holds it, or a server on it is still closing)"
            else
                $"the listener could not open: {(unwrap ex).Message}"

        failwith $"serve: cannot listen on {where}:{port} — {why}"

let streamErrorsKept = 1000

/// the most characters one recorded failure holds
/// [D:serve-stream-error-size]
let streamErrorChars = 4096

/// the most of a request's method or path a recorded failure quotes
/// [D:serve-stream-error-size]
let streamErrorQuoted = 256

/// `s` cut to `most` characters, its length said when it was longer
let private cutTo (most: int) (s: string) : string =
    if s.Length <= most then
        s
    else
        let n = Weir.Types.CodePoints.length s

        if n <= most then
            s
        else
            $"{Weir.Types.CodePoints.head s most}… ({n} chars)"

/// a request's method or path as a recorded failure quotes it
/// [D:serve-stream-error-size]
let quotedForError (s: string) : string =
    Weir.Types.quoteData (cutTo streamErrorQuoted s)

/// record a stream-producer failure on the handle [D:serve-stream] — the
/// designated channel a Stream body's mid-flight raise reports through
let recordStreamError (h: Handle) (msg: string) : unit =
    // an entry is bounded as the list is [D:serve-stream-error-size]
    let msg = cutTo streamErrorChars msg

    lock h.StreamErrorLock (fun () ->
        // the most recent are kept [D:serve-stream-errors-cap]
        if h.StreamErrors.Count >= streamErrorsKept then
            h.StreamErrors.RemoveAt 0

        h.StreamErrors.Add msg)

/// the stream-producer failures seen so far, in occurrence order
/// [D:serve-stream] — Server.streamErrors reads this
let streamErrors (h: Handle) : string list =
    lock h.StreamErrorLock (fun () -> List.ofSeq h.StreamErrors)

/// close the server idempotently — the scope-exit tail and the signal
/// sweep share it, so a double close (finally after a signal) is benign.
/// The port frees at once; queued requests are dropped unstarted; requests
/// in flight get `drainMs` to finish, then their connections close and
/// their late writes are dropped [D:serve-drain]. Closing ends the queue,
/// which the accept loop reads as "shut down".
let stop (h: Handle) (drainMs: int) : unit =
    let first =
        lock h.LiveLock (fun () ->
            if h.Closed then
                false
            else
                h.Closed <- true
                true)

    if first then
        h.Queue.Writer.TryComplete() |> ignore

        let mutable s = Unchecked.defaultof<SCtx>

        while h.Queue.Reader.TryRead(&s) do
            Interlocked.Decrement(&h.Waiting) |> ignore
            detach s

        use cts = new CancellationTokenSource(max 0 drainMs)

        // past the drain, every still-parked delegate is released so
        // Kestrel's abort does not wait on a handler that never returns
        use _reg =
            cts.Token.Register(fun () ->
                for kv in h.Live do
                    detach kv.Key)

        (try
            await (h.Server.StopAsync cts.Token)
         with _ ->
             ())

        for kv in h.Live do
            detach kv.Key

        try
            h.Server.Dispose()
        with _ ->
            ()

/// pull one request, or None once the server has stopped (the
/// signal/scope-exit path). Blocks until a request is parked or the queue
/// closes. A request whose client already left is dropped unstarted
/// [D:serve-drain]. This is the accept-loop's step; the caller owns the
/// concurrency ceiling around the handler it runs per request.
let accept (h: Handle) : SCtx option =
    let rec go () =
        let mutable s = Unchecked.defaultof<SCtx>

        if h.Queue.Reader.TryRead(&s) then
            Interlocked.Decrement(&h.Waiting) |> ignore

            if h.Closed || s.Http.RequestAborted.IsCancellationRequested then
                detach s
                go ()
            else
                Some s
        else
            let more =
                try
                    h.Queue.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult()
                with _ ->
                    false

            if more then go () else None

    go ()

/// run `f` when the request's client goes away; dispose to stop watching
let onClientGone (ctx: SCtx) (f: unit -> unit) : IDisposable =
    ctx.Http.RequestAborted.Register(Action f) :> IDisposable

/// release a request's delegate once the worker is done with it — every
/// accepted request is finished exactly once, response or not
let finish (ctx: SCtx) : unit = ctx.Done.TrySetResult() |> ignore

/// close a request's connection unanswered (an interrupted handler)
let abandon (ctx: SCtx) : unit = detach ctx

/// a well-formed HTTP method is a non-empty RFC 7230 token — tchar only
/// [D:serve-method]: no control chars, whitespace, or separators. A
/// malformed token is refused at the boundary (400), the same byte-class
/// refusal Bundle C's header guard performs; a well-formed unlisted verb
/// (TRACE, a proxy's own) is preserved, carried to the handler as Other.
let methodTokenOk (m: string) : bool =
    not (String.IsNullOrEmpty m) && m |> Seq.forall Http.isTchar

/// raised when the request-body read exceeds the configured bound
/// [D:serve-body-timeout] — a distinguishable signal so the accept loop
/// answers 408 rather than a generic 500 (a slow client is not an error
/// inside the handler)
exception BodyReadTimeout

/// raised when the request body is larger than the configured maxBody
/// [D:serve-max-body] — the accept loop answers 413 without reading on
exception BodyTooLarge

/// raised when the request body declares a charset weir cannot decode
/// [D:serve-charset] — the accept loop answers 415 before any handler,
/// as the client refuses such a response body [D:encoding-law]
exception BodyCharsetUnknown of charset: string

/// raised when a handler-returned response header carries CR/LF/NUL
/// [D:http-header-bytes] — the inbound-response face of the review's F3 —
/// or cannot be sent at all [D:http-header-unsendable]. A distinguishable
/// signal (BodyReadTimeout's shape) so the accept loop refuses the
/// response without emitting the header (never a silent drop) and
/// surfaces the located message to the script through the stream-error
/// channel. Carries the located refusal.
exception ResponseHeaderRefused of message: string

/// raised when a handler returns a status HTTP cannot carry (outside
/// 100–999) [D:serve-handler-errors] — the accept loop answers 500 and
/// records it, like a header refusal
exception ResponseStatusRefused of status: int

/// read the request primitives off a parked request — path, query (no
/// '?'), method, headers (one pair per value; values of one name in wire
/// order), body as text (request-body streaming is out of scope v1
/// [D:http-serve]). The body was read before the request was parked, under
/// `bodyTimeout` [D:serve-body-timeout] and `maxBody` [D:serve-max-body];
/// a refused body raises its signal here.
let readRequest (ctx: SCtx) : SReq =
    let req = ctx.Http.Request

    // one pair per value [D:serve-kestrel]: a repeated header (an
    // X-Forwarded-For chain) reaches the handler whole, never collapsed
    let headers = [
        for kv in req.Headers do
            for v in kv.Value do
                if not (isNull v) then
                    kv.Key, v
    ]

    let body =
        match ctx.Body with
        | BodyOverMax -> raise BodyTooLarge
        | BodyTimedOut -> raise BodyReadTimeout
        | BodyCharset cs -> raise (BodyCharsetUnknown cs)
        | BodyText t -> t

    let path, query =
        match targetUri (rawTarget ctx.Http) with
        | Some u -> decodePath u.AbsolutePath, (if isNull u.Query then "" else u.Query).TrimStart('?')
        | None -> req.Path.Value, req.QueryString.Value.TrimStart('?')

    {
        Method = req.Method
        Path = path
        Query = query
        Headers = headers
        Body = body
    }

/// the framing and hop-by-hop headers (RFC 9110 §7.6.1, RFC 9112 §6) —
/// the server owns them: a handler's Transfer-Encoding beside the
/// computed Content-Length (or a stale Content-Length) desynchronizes the
/// client's framing, so they are dropped from a handler's response
let framingHeaders: Set<string> =
    Set.ofList [
        "transfer-encoding"
        "content-length"
        "connection"
        "keep-alive"
        "proxy-connection"
        "te"
        "trailer"
        "upgrade"
    ]

let private nonFraming (headers: (string * string) list) : (string * string) list =
    headers
    |> List.filter (fun (k, _) -> not (framingHeaders.Contains(k.ToLowerInvariant())))

/// refuse the first response header the server cannot send
/// [D:http-header-unsendable]: the shared predicate words the reason, so a
/// header the wire would refuse is never dropped unnamed (writeResponse's
/// add raises the same refusal as a backstop). Framing headers are
/// skipped — the server owns them (dropped by design)
let refuseUnsendableResponseHeaders (headers: (string * string) list) : unit =
    for (k, v) in nonFraming headers do
        match Http.headerUnsendable (k, v) with
        | Some reason -> raise (ResponseHeaderRefused(Http.headerUnsendableMessage "response header" k reason))
        | None -> ()

// a stream body under way [D:serve-stream]: the response is started and
// the caller drives it — `Write` is false once the client is gone, `Fail`
// ends it truncated and reports, `End` ends it whole
type StreamOut = {
    Gone: unit -> bool
    Write: string -> string -> bool
    Fail: string -> unit
    End: unit -> unit
}

/// write a response to a parked request. A Stream body is written chunked
/// and flushed per element (the incremental law); every other body is a
/// single write. The response is completed (or the connection aborted)
/// before this returns; the caller still owes `finish` [D:http-serve].
///
/// `onStreamFailure` is the designated channel for a Stream producer
/// raising mid-body [D:serve-stream]: modelled on `within proc`'s
/// scoped-child surfacing, a producer failure does not raise out of the
/// handler — it aborts the connection with the chunked body unterminated
/// [D:serve-stream-truncate] (so the client's own HTTP layer sees a
/// truncated body: curl exits 18) and reports the message here, where the
/// serve scope surfaces it to the script (a Server member, Proc.wait's
/// shape). A client disconnect is not a producer failure: it ends
/// enumeration (the slot frees) and is unreported.
let beginResponse (ctx: SCtx) (resp: SResp) (onStreamFailure: string -> unit) : StreamOut option =
    // every header and the status are checked before the response is
    // touched [D:http-header-unsendable], so a refusal leaves a clean
    // response for the accept loop's 500
    refuseUnsendableResponseHeaders resp.Headers

    if resp.Status < 100 || resp.Status > 999 then
        raise (ResponseStatusRefused resp.Status)

    let http = ctx.Http
    let out = http.Response

    // a write to a detached request is dropped [D:serve-drain]; Kestrel's
    // writes are asynchronous, awaited here on the worker's own thread
    let guarded (f: unit -> unit) : bool =
        lock ctx.Gate (fun () ->
            if ctx.Detached then
                false
            else
                f ()
                true)

    let write (bytes: byte[]) =
        await (out.Body.WriteAsync(bytes, 0, bytes.Length))

    let ok =
        guarded (fun () ->
            if not out.HasStarted then
                out.Headers.Clear()

            out.StatusCode <- resp.Status

            if ctx.CloseAfter then
                out.Headers.Connection <- "close"

            for (k, v) in nonFraming resp.Headers do
                try
                    out.Headers.Append(k, Microsoft.Extensions.Primitives.StringValues v)
                with ex ->
                    out.Headers.Clear()
                    raise (ResponseHeaderRefused(Http.headerUnsendableMessage "response header" k ex.Message)))

    // no body on HEAD, 1xx, 204 or 304 (RFC 9110 §6.4.1): bytes there
    // are read as the start of the next response on a kept-alive
    // connection. HEAD still declares the length a GET would carry.
    let isHead = HttpMethods.IsHead http.Request.Method
    let bodyless = isHead || resp.Status < 200 || resp.Status = 204 || resp.Status = 304

    let defaultType (t: string) =
        if String.IsNullOrEmpty out.ContentType then
            out.ContentType <- t

    let fixedBytes =
        match resp.Body with
        | RNoBody -> Some [||]
        | RText s
        | RJson s
        | RForm s -> Some(Encoding.UTF8.GetBytes s)
        | RStream _
        | RLines -> None

    let typeOf () =
        match resp.Body with
        | RJson _ -> defaultType "application/json"
        | RForm _ -> defaultType "application/x-www-form-urlencoded"
        | RStream _ -> defaultType "text/event-stream"
        | RLines -> defaultType "text/plain; charset=utf-8"
        // a Text body is text unless the handler says otherwise
        // [D:serve-text-type]: left untyped, a browser sniffs it, and
        // request text echoed into it would run as markup
        | RText _ -> defaultType "text/plain; charset=utf-8"
        | RNoBody -> ()

    if ok then
        try
            match resp.Body, fixedBytes with
            | _ when bodyless ->
                guarded (fun () ->
                    typeOf ()

                    match fixedBytes with
                    | Some b when isHead && resp.Status >= 200 && resp.Status <> 204 && resp.Status <> 304 ->
                        out.ContentLength <- Nullable(int64 b.Length)
                    | _ when resp.Status >= 200 && resp.Status <> 204 && resp.Status <> 304 ->
                        out.ContentLength <- Nullable 0L
                    | _ -> ()

                    await (out.CompleteAsync()))
                |> ignore

                None
            | (RStream _ | RLines), _ ->
                // SSE-shaped chunked stream [D:http-serve], buffering off and
                // a flush per element, so the client sees each before the seq
                // ends. On HTTP/1.1 weir frames the chunks itself
                // [D:serve-stream-truncate]: Kestrel's own chunking writes the
                // terminator on every graceful end, so a producer failure
                // could only abort (a reset — curl 56, not 18)
                let framed = HttpProtocol.IsHttp11 http.Request.Protocol

                guarded (fun () ->
                    typeOf ()

                    if framed then
                        out.Headers.TransferEncoding <- "chunked"

                    match http.Features.Get<IHttpResponseBodyFeature>() with
                    | null -> ()
                    | f -> f.DisableBuffering()

                    await (out.StartAsync())
                    // the status and headers go out now, not with the first
                    // element [D:serve-stream-headers]: a client learns the
                    // stream is open while the producer still has nothing to say
                    await (out.Body.FlushAsync()))
                |> ignore

                Some {
                    Gone = fun () -> http.RequestAborted.IsCancellationRequested
                    Write =
                        fun (id: string) (data: string) ->
                            // one `data:` line per line of the element: SSE
                            // ends a field at CR, LF or CRLF, so an embedded
                            // newline would otherwise forge a new field or event

                            let fields =
                                data.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')
                                |> Array.map (fun l -> $"data: {l}\n")
                                |> String.concat ""

                            // the id is one line by the time it is here: the
                            // producer side refused a break or a NUL
                            // [D:serve-event-id]
                            let idField = if id = "" then "" else $"id: {id}\n"

                            // a plain line is itself and its break [D:reply-lines]
                            let event =
                                if resp.Body = RLines then
                                    Encoding.UTF8.GetBytes(data + "\n")
                                else
                                    Encoding.UTF8.GetBytes(idField + fields + "\n")

                            let frame =
                                if framed then
                                    Array.concat [
                                        Encoding.ASCII.GetBytes $"{event.Length:x}\r\n"
                                        event
                                        Encoding.ASCII.GetBytes "\r\n"
                                    ]
                                else
                                    event

                            let wrote =
                                try
                                    guarded (fun () ->
                                        write frame
                                        await (out.Body.FlushAsync()))
                                with _ ->
                                    false

                            wrote
                    Fail =
                        fun (msg: string) ->
                            // no terminating chunk [D:serve-stream-truncate]: the
                            // connection closes (gracefully) mid-body, so the
                            // client's HTTP layer can tell the stream died
                            let closed =
                                try
                                    framed
                                    && (match
                                            http.Features.Get<
                                                Microsoft.AspNetCore.Connections.Features.IConnectionLifetimeNotificationFeature
                                             >()
                                        with
                                        | null -> false
                                        | f ->
                                            f.RequestClose()
                                            guarded (fun () -> await (out.CompleteAsync())))
                                with _ ->
                                    false

                            if not closed then
                                try
                                    http.Abort()
                                with _ ->
                                    ()

                            // surface the failure to the script through the
                            // designated channel — Proc.wait's shape, not a raise
                            onStreamFailure msg
                    End =
                        fun () ->
                            try
                                guarded (fun () ->
                                    if framed then
                                        write (Encoding.ASCII.GetBytes "0\r\n\r\n")

                                    await (out.CompleteAsync()))
                                |> ignore
                            with _ ->
                                try
                                    http.Abort()
                                with _ ->
                                    ()
                }
            | _, Some bytes ->
                guarded (fun () ->
                    typeOf ()
                    out.ContentLength <- Nullable(int64 bytes.Length)

                    if bytes.Length > 0 then
                        write bytes

                    await (out.CompleteAsync()))
                |> ignore

                None
            | _, None -> None
        with
        | ResponseHeaderRefused _ -> reraise ()
        | _ ->
            // any late write failure (client vanished) — the connection is
            // already lost; closing is best-effort
            try
                http.Abort()
            with _ ->
                ()

            None
    else
        None

/// Write a response whole, a stream body pulled on the calling thread
let writeResponse (ctx: SCtx) (resp: SResp) (onStreamFailure: string -> unit) : unit =
    match beginResponse ctx resp onStreamFailure, resp.Body with
    | Some out, RStream lines ->
        // the pull (producer) and the write (client) are separated
        // so their failures do not conflate [D:serve-stream]: a
        // producer raise on MoveNext is the script's own error
        // (abort + report); a client gone ends the stream quietly
        use e = lines.GetEnumerator()
        let mutable go = true
        let mutable producerError = None

        while go do
            let hasNext =
                if out.Gone() then
                    Some false
                else
                    try
                        Some(e.MoveNext())
                    with ex ->
                        // a producer cut because its client left
                        // ends quietly [D:serve-stream-cut];
                        // otherwise it raised mid-body — the
                        // designated channel, not a raise out of
                        // the handler
                        if out.Gone() then
                            Some false
                        else
                            producerError <- Some ex.Message
                            None

            match hasNext with
            | None
            | Some false -> go <- false
            | Some true ->
                let (id: string), (data: string) = e.Current

                // client gone or scope closed: end enumeration
                if not (out.Write id data) || out.Gone() then
                    go <- false

        match producerError with
        | Some msg -> out.Fail msg
        | None -> out.End()
    | _ -> ()
