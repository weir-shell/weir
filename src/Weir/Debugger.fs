/// The step debugger [D:step-debugger], in two halves that talk over a
/// loopback socket, one JSON object a line.
///
/// The ENGINE lives in the script's own process: the evaluator tells it
/// each node it enters, and it stops the walking thread at a breakpoint
/// or a step's end, answering questions about the stopped frames until
/// it is told to go on.
///
/// The ADAPTER is `weir dap`: it speaks the Debug Adapter Protocol to an
/// editor on stdio, starts the script as a child with the engine
/// attached, and hands the child's output on as the protocol's own
/// output events — so a script's stdout never shares a stream with the
/// protocol.
module Weir.Debugger

open System
open System.IO
open System.Text
open System.Text.Json
open Weir.Json

// ---- the wire both halves share: one JSON object per line ---------------------

let private writeLine (stream: Stream) (gate: obj) (build: Utf8JsonWriter -> unit) : unit =
    use buf = new MemoryStream()

    (use w = new Utf8JsonWriter(buf)
     w.WriteStartObject()
     build w
     w.WriteEndObject())

    buf.WriteByte(byte '\n')

    lock gate (fun () ->
        stream.Write(buf.GetBuffer(), 0, int buf.Length)
        stream.Flush())

// a property is read off an object only: a request whose `arguments`
// is absent, null or a scalar has none
let private tryGet (el: JsonElement) (name: string) : bool * JsonElement =
    if el.ValueKind = JsonValueKind.Object then
        el.TryGetProperty name
    else
        false, Unchecked.defaultof<JsonElement>

let private str (el: JsonElement) (name: string) : string = strOr "" name el

let private num (el: JsonElement) (name: string) : int =
    match el.TryGetProperty name with
    | true, v when v.ValueKind = JsonValueKind.Number ->
        match v.TryGetInt32() with
        | true, n -> n
        | _ -> 0
    | _ -> 0

let private flag (el: JsonElement) (name: string) : bool = boolOr false name el

// ---- the engine -------------------------------------------------------------

/// what the walk does next
type private Mode =
    | Running
    | StepIn
    | StepOver of depth: int
    | StepOut of depth: int
    | Pausing

/// a frame's scope kept as the walk passes: frame d is the body d calls
/// deep, its line the last one the walk entered there
[<AllowNullLiteral>]
type private Frame(file: string, line: int, scope: Eval.Scope) =
    member _.File = file
    member _.Line = line
    member _.Scope = scope

/// one thread's walk as the engine sees it: its frames, and the line it
/// last entered. A parallel arm is its own thread, so its stops show its
/// own frames and names
type private ThreadView() =
    member val Frames = ResizeArray<Frame>() with get
    member val LastFile = "" with get, set
    member val LastLine = 0 with get, set
    member val LastDepth = -1 with get, set

[<AllowNullLiteral>]
type private Engine(channel: Stream) =
    let gate = obj ()
    let reader = new StreamReader(channel, UTF8Encoding false)

    let breakpoints =
        Collections.Generic.Dictionary<string, Collections.Generic.HashSet<int>>()

    // the lines the walk can stop at, per file: where a node starts — the
    // table PlaceOf answers from, so a breakpoint is verified against the
    // same lines it is tested on; set once the script's check is done
    let mutable stoppable: (string * int[]) list = []

    // the adapter's lines, read by one thread: a breakpoint request lands
    // in the table as it arrives, the script running or stopped; every
    // other line waits here for the thread that is stopped or starting
    let inbox = new Collections.Concurrent.BlockingCollection<string>()

    let views = new Threading.ThreadLocal<ThreadView>(fun () -> ThreadView())
    // one thread stops at a time; a second that reaches a node waits here
    let stopGate = obj ()
    let mutable mode = Running
    // a step belongs to the thread that was stopped when it was asked for
    let mutable stepThread = 0

    let sameFile (a: string) (b: string) =
        String.Equals(
            a,
            b,
            (if OperatingSystem.IsWindows() then
                 StringComparison.OrdinalIgnoreCase
             else
                 StringComparison.Ordinal)
        )

    let hasBreakpoint (file: string) (line: int) =
        lock breakpoints (fun () ->
            breakpoints
            |> Seq.exists (fun kv -> sameFile kv.Key file && kv.Value.Contains line))

    // a requested line, resolved to the line the walk stops at: the first
    // node start at or after it (a comment, a blank, the inside of a
    // multi-line statement all move down); nothing there, or a file no
    // statement of the run is in, refuses
    let resolve (file: string) (line: int) : Result<int, string> =
        match stoppable |> List.tryFind (fun (f, _) -> sameFile f file) with
        | None -> Error "no statement of this run is in the file"
        | Some(_, lines) ->
            if line < 1 then
                Error "lines start at 1"
            else
                match lines |> Array.tryFind (fun l -> l >= line) with
                | Some l -> Ok l
                | None -> Error $"no statement at or after line {line}"

    // a value for the variables pane: never forces a lazy seq, never long
    let render (v: Eval.Value) : string =
        let text =
            try
                Eval.inspectValue v
            with _ ->
                "<unshowable>"

        let text = Types.quoteData text

        if text.Length > 400 then
            text.Substring(0, 400) + "…"
        else
            text

    let kind (v: Eval.Value) : string =
        match v with
        | Eval.VInt _ -> "int"
        | Eval.VStr _ -> "string"
        | Eval.VBool _ -> "bool"
        | Eval.VSeq _ -> "seq"
        | Eval.VRecord(n, _) -> n
        | Eval.VTuple _ -> "tuple"
        | Eval.VClosure _
        | Eval.VClosurePat _
        | Eval.VBuiltin _ -> "function"
        | _ -> ""

    let send (build: Utf8JsonWriter -> unit) = writeLine channel gate build

    let writeVars (vars: (string * Eval.Value) seq) : Node =
        jfields {
            "variables",
            arr (
                seq {
                    for name, value in vars ->
                        jobj {
                            "name", name
                            "value", render value
                            "type", kind value
                        }
                }
            )
        }

    // the next line the adapter sent, null once it is gone
    let takeLine () : string =
        let mutable text = null

        if inbox.TryTake(&text, Threading.Timeout.Infinite) then
            text
        else
            null

    // the stopped thread answers questions until it is told to go on
    let rec serve (depth: int) : unit =
        let frames = views.Value.Frames
        stepThread <- Environment.CurrentManagedThreadId

        match takeLine () with
        | null ->
            // the adapter is gone: a script with nobody to stop for runs on
            mode <- Running
            lock breakpoints (fun () -> breakpoints.Clear())
        | text ->
            use doc = JsonDocument.Parse text
            let m = doc.RootElement

            match str m "do" with
            | "continue" -> mode <- Running
            | "stepIn" -> mode <- StepIn
            | "next" -> mode <- StepOver depth
            | "stepOut" -> mode <- StepOut depth
            | "stack" ->
                send (
                    jfields {
                        "reply", "stack"

                        "frames",
                        [
                            for d in depth .. -1 .. 0 do
                                if d < frames.Count && not (isNull frames[d]) then
                                    jobj {
                                        "id", d
                                        "file", frames[d].File
                                        "line", frames[d].Line
                                    }
                        ]
                    }
                )

                serve depth
            | "locals"
            | "globals" as which ->
                let d = num m "frame"

                send (
                    jfields {
                        "reply", which

                        if d >= 0 && d < frames.Count && not (isNull frames[d]) then
                            let scope = frames[d].Scope

                            if which = "locals" then
                                yield! writeVars (scope.Locals())
                            else
                                yield!
                                    writeVars (
                                        scope.Globals()
                                        |> Map.toSeq
                                        |> Seq.filter (fun (n, _) -> not (n.StartsWith "Self."))
                                    )
                        else
                            yield! writeVars []
                    }
                )

                serve depth
            | "value" ->
                // a name read in a frame: what a hover asks
                let d = num m "frame"
                let name = str m "name"

                send (
                    jfields {
                        "reply", "value"

                        let found =
                            if d >= 0 && d < frames.Count && not (isNull frames[d]) then
                                Eval.lookupValue name (frames[d].Scope.ToMap())
                            else
                                None

                        match found with
                        | Some v ->
                            "found", true
                            "value", render v
                            "type", kind v
                        | None -> "found", false
                    }
                )

                serve depth
            | _ -> serve depth

    // a file's breakpoints replaced by the request's, each line resolved;
    // the answer says where each one landed, or why it did not
    and setBreakpoints (m: JsonElement) : unit =
        let file = str m "file"

        let requested = [
            match tryGet m "lines" with
            | true, arr when arr.ValueKind = JsonValueKind.Array ->
                for l in arr.EnumerateArray() do
                    match l.TryGetInt32() with
                    | true, n -> n
                    | _ -> ()
            | _ -> ()
        ]

        let resolved =
            lock breakpoints (fun () ->
                let resolved = requested |> List.map (fun l -> l, resolve file l)
                let lines = Collections.Generic.HashSet<int>()

                for _, r in resolved do
                    match r with
                    | Ok l -> lines.Add l |> ignore
                    | Error _ -> ()

                for key in breakpoints.Keys |> Seq.filter (fun k -> sameFile k file) |> List.ofSeq do
                    breakpoints.Remove key |> ignore

                if lines.Count > 0 then
                    breakpoints[file] <- lines

                resolved)

        send (
            jfields {
                "reply", "breakpoints"

                "breakpoints",
                [
                    for line, r in resolved ->
                        jobj {
                            "line", line

                            match r with
                            | Ok at ->
                                "verified", true
                                "at", at
                            | Error why ->
                                "verified", false
                                "message", why
                        }
                ]
            }
        )

    // the reader: breakpoint requests are applied here, at once; the rest
    // queue for the stopped or starting thread
    let pump () =
        try
            let mutable text = reader.ReadLine()

            while not (isNull text) do
                let applied =
                    try
                        use doc = JsonDocument.Parse text

                        if str doc.RootElement "do" = "breakpoints" then
                            setBreakpoints doc.RootElement
                            true
                        else
                            false
                    with _ ->
                        false

                if not applied then
                    inbox.Add text

                text <- reader.ReadLine()
        with _ ->
            ()

        inbox.CompleteAdding()

    do Threading.Thread(pump, IsBackground = true).Start()

    /// the script's check is done: its node table is known, the adapter
    /// may hand over breakpoints, and the word to start is awaited
    member _.Ready(stopLines: unit -> (string * int[]) list) : unit =
        lock breakpoints (fun () -> stoppable <- stopLines ())
        send (jfields { "event", "ready" })
        let mutable started = false

        while not started do
            match takeLine () with
            | null -> started <- true
            | text ->
                use doc = JsonDocument.Parse text
                let m = doc.RootElement

                match str m "do" with
                | "start" ->
                    if flag m "stopOnEntry" then
                        mode <- Pausing

                    started <- true
                | _ -> ()

    member _.OnNode(node: obj, scope: Eval.Scope) : unit =
        let struct (file, line) =
            match Session.currentRunHooks () with
            | null -> struct ("", 0)
            | hooks ->
                match hooks.PlaceOf with
                | null -> struct ("", 0)
                | f -> f.Invoke node

        if line > 0 then
            let depth = Eval.DebugDepth.Depth

            let view = views.Value
            let frames = view.Frames

            lock stopGate (fun () ->
                while frames.Count <= depth do
                    frames.Add null

                frames[depth] <- Frame(file, line, scope)

                let entered =
                    not (line = view.LastLine && depth = view.LastDepth && sameFile file view.LastFile)

                let stepping = stepThread = Environment.CurrentManagedThreadId

                let reason =
                    if not entered then
                        ""
                    else
                        match mode with
                        | Pausing -> "pause"
                        | StepIn when stepping -> "step"
                        | StepOver d when stepping && depth <= d -> "step"
                        | StepOut d when stepping && depth < d -> "step"
                        | _ when hasBreakpoint file line -> "breakpoint"
                        | _ -> ""

                view.LastFile <- file
                view.LastLine <- line
                view.LastDepth <- depth

                if reason <> "" then
                    Console.Out.Flush()
                    Console.Error.Flush()

                    send (
                        jfields {
                            "event", "stopped"
                            "reason", reason
                            "file", file
                            "line", line
                        }
                    )

                    serve depth)

let mutable private attached: Engine = null

/// the script's side: connect to the adapter named by WEIR_DEBUG_PORT.
/// Without the variable a run has no debugger and pays nothing
let attachIfAsked () : unit =
    match Environment.GetEnvironmentVariable "WEIR_DEBUG_PORT" with
    | null
    | "" -> ()
    | port ->
        match Int32.TryParse port with
        | true, p ->
            // a child the script starts must not attach to this session too
            Environment.SetEnvironmentVariable("WEIR_DEBUG_PORT", null)

            try
                let client = new Net.Sockets.TcpClient()
                client.NoDelay <- true
                client.Connect(Net.IPAddress.Loopback, p)
                let stream = client.GetStream()

                // the adapter takes only the script it started: its word first
                let word =
                    match Environment.GetEnvironmentVariable "WEIR_DEBUG_TOKEN" with
                    | null -> ""
                    | t -> t

                Environment.SetEnvironmentVariable("WEIR_DEBUG_TOKEN", null)
                let hello = Encoding.ASCII.GetBytes(word + "\n")
                stream.Write(hello, 0, hello.Length)
                stream.Flush()
                attached <- Engine(stream)
            with ex ->
                Console.Error.WriteLine
                    $"weir: the debugger at port {p} did not answer — running without it ({ex.Message})"
        | _ -> ()

/// after the check, before the first statement: the adapter learns the
/// lines a stop can land on, hands over its breakpoints, and says start;
/// from here the walk tells the engine each node
let startIfAttached (hooks: Session.RunHooks) (stopLines: unit -> (string * int[]) list) : unit =
    match attached with
    | null -> ()
    | engine ->
        engine.Ready stopLines
        hooks.OnNode <- Action<obj, obj>(fun node scope -> engine.OnNode(node, scope :?> Eval.Scope))
        Session.debugging <- true

// ---- the adapter ------------------------------------------------------------

type private Adapter() =
    let input = Console.OpenStandardInput()
    let output = Console.OpenStandardOutput()
    let outGate = obj ()
    let mutable seq = 0
    let mutable child: Diagnostics.Process = null
    let mutable link: Stream = null
    let linkGate = obj ()
    let replies = new Collections.Concurrent.BlockingCollection<string>()
    let mutable listener: Net.Sockets.TcpListener = null
    let mutable stopOnEntry = false
    let pending = ResizeArray<string * int list>()
    // the ids of breakpoints answered before the script could be asked
    let earlyIds = Collections.Generic.Dictionary<string * int, int>()
    let mutable finished = false
    // set when the script's check is done: breakpoints verify from here
    let ready = new Threading.ManualResetEventSlim(false)

    let sendMessage (build: Utf8JsonWriter -> unit) : unit =
        use buf = new MemoryStream()

        (use w = new Utf8JsonWriter(buf)
         w.WriteStartObject()
         build w
         w.WriteEndObject())

        lock outGate (fun () -> Framing.write output (buf.GetBuffer()) (int buf.Length))

    let nextSeq () = Threading.Interlocked.Increment &seq

    let event (name: string) (body: Utf8JsonWriter -> unit) : unit =
        sendMessage (
            jfields {
                "seq", nextSeq ()
                "type", "event"
                "event", name
                "body", jobj { yield! body }
            }
        )

    let respond (request: JsonElement) (ok: bool) (message: string) (body: Utf8JsonWriter -> unit) : unit =
        sendMessage (
            jfields {
                "seq", nextSeq ()
                "type", "response"
                "request_seq", num request "seq"
                "success", ok
                "command", str request "command"

                if not ok then
                    "message", message

                "body", jobj { yield! body }
            }
        )

    let toChild (build: Utf8JsonWriter -> unit) : bool =
        match link with
        | null -> false
        | s ->
            try
                writeLine s linkGate build
                true
            with _ ->
                false

    // ask the stopped script something and wait for its one-line answer.
    // One question at a time — the request loop and the hand-over thread
    // both ask, and the answers carry no name — and an answer that came
    // after its question gave up is dropped, never read as the next one's
    let askGate = obj ()

    let ask (build: Utf8JsonWriter -> unit) : JsonDocument option =
        lock askGate (fun () ->
            let mutable text = null

            while replies.TryTake(&text) do
                ()

            if toChild build then
                // a script that has exited answers nothing: the wait ends
                // with it, never held to the full five seconds
                let waited = Diagnostics.Stopwatch.StartNew()
                let mutable got = replies.TryTake(&text, 50)

                while not got
                      && waited.ElapsedMilliseconds < 5000L
                      && not (not (isNull child) && child.HasExited) do
                    got <- replies.TryTake(&text, 50)

                if got || replies.TryTake(&text) then
                    Some(JsonDocument.Parse text)
                else
                    None
            else
                None)

    // a file's breakpoints, handed to the script and answered: each
    // (requested line, verified, the line it landed on, the reason it did
    // not); None when the script is not there to ask
    let askBreakpoints (file: string) (lines: int list) : (int * bool * int * string) list option =
        if not ready.IsSet then
            None
        else
            match
                ask (
                    jfields {
                        "do", "breakpoints"
                        "file", file
                        "lines", [ for l in lines -> Json.num l ]
                    }
                )
            with
            | Some doc ->
                use doc = doc

                Some [
                    match tryGet doc.RootElement "breakpoints" with
                    | true, bs ->
                        for b in bs.EnumerateArray() do
                            num b "line", flag b "verified", num b "at", str b "message"
                    | _ -> ()
                ]
            | None -> None

    let forward (category: string) (stream: StreamReader) : Threading.Thread =
        let pump () =
            let buf = Array.zeroCreate<char> 4096
            let mutable n = stream.Read(buf, 0, buf.Length)

            while n > 0 do
                let text = String(buf, 0, n)

                event
                    "output"
                    (jfields {
                        "category", category
                        "output", text
                    })

                n <- stream.Read(buf, 0, buf.Length)

        let t = Threading.Thread(pump, IsBackground = true)
        t.Start()
        t

    // the script's side of the socket: its events go to the editor, its
    // answers to whoever asked
    let readChild (s: Stream) : unit =
        let reader = new StreamReader(s, UTF8Encoding false)

        let pump () =
            try
                let mutable text = reader.ReadLine()

                while not (isNull text) do
                    (use doc = JsonDocument.Parse text
                     let m = doc.RootElement

                     match str m "event" with
                     | "stopped" ->
                         event
                             "stopped"
                             (jfields {
                                 "reason", str m "reason"
                                 "threadId", 1
                                 "allThreadsStopped", true
                             })
                     | "ready" -> ready.Set()
                     | _ -> replies.Add text)

                    text <- reader.ReadLine()
            with _ ->
                ()

        Threading.Thread(pump, IsBackground = true).Start()

    let launch (request: JsonElement) : unit =
        let args =
            match tryGet request "arguments" with
            | true, a -> a
            | _ -> Unchecked.defaultof<JsonElement>

        let program = str args "program"

        if program = "" then
            respond request false "launch needs \"program\": the script to run" ignore
        else
            stopOnEntry <- flag args "stopOnEntry"
            listener <- new Net.Sockets.TcpListener(Net.IPAddress.Loopback, 0)
            listener.Start()
            let port = (listener.LocalEndpoint :?> Net.IPEndPoint).Port
            let psi = Diagnostics.ProcessStartInfo(Environment.ProcessPath)
            psi.ArgumentList.Add program

            match tryGet args "args" with
            | true, a when a.ValueKind = JsonValueKind.Array ->
                for x in a.EnumerateArray() do
                    if x.ValueKind = JsonValueKind.String then
                        psi.ArgumentList.Add(x.GetString())
            | _ -> ()

            match str args "cwd" with
            | "" -> ()
            | cwd -> psi.WorkingDirectory <- cwd

            psi.Environment["WEIR_DEBUG_PORT"] <- string port

            // a loopback port is open to every local user: the script proves
            // itself with a word only it was given
            let token =
                Convert.ToHexString(Security.Cryptography.RandomNumberGenerator.GetBytes 16)

            psi.Environment["WEIR_DEBUG_TOKEN"] <- token
            psi.RedirectStandardOutput <- true
            psi.RedirectStandardError <- true
            psi.RedirectStandardInput <- true
            psi.UseShellExecute <- false

            try
                child <- Diagnostics.Process.Start psi
                child.StandardInput.Close()
                let outPump = forward "stdout" child.StandardOutput
                let errPump = forward "stderr" child.StandardError

                // the script connects before its first statement; one that
                // dies first ends the wait. A connection that does not open
                // with the word is dropped and the wait goes on
                let waiter () =
                    let mutable linked = false

                    while not linked && not child.HasExited do
                        if listener.Pending() then
                            let client = listener.AcceptTcpClient()
                            client.NoDelay <- true
                            client.ReceiveTimeout <- 2000
                            let stream = client.GetStream()
                            let said = StringBuilder()

                            try
                                let mutable b = stream.ReadByte()

                                while b >= 0 && b <> int '\n' && said.Length <= 64 do
                                    said.Append(char b) |> ignore
                                    b <- stream.ReadByte()
                            with _ ->
                                ()

                            if
                                Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                                    ReadOnlySpan(Encoding.ASCII.GetBytes(said.ToString())),
                                    ReadOnlySpan(Encoding.ASCII.GetBytes token)
                                )
                            then
                                client.ReceiveTimeout <- 0
                                link <- stream
                                linked <- true
                            else
                                client.Close()
                        else
                            Threading.Thread.Sleep 20

                    listener.Stop()

                    if linked then
                        readChild link

                        // the script says when its check is done; one that
                        // dies first (a check error) ends the wait, and the
                        // session still runs to its exit
                        while not (ready.Wait 20) && not child.HasExited do
                            ()

                        // an early breakpoint was answered unverified: say
                        // where each landed, or why it did not
                        for file, lines in lock pending (fun () -> List.ofSeq pending) do
                            match askBreakpoints file lines with
                            | Some resolved ->
                                for line, verified, at, message in resolved do
                                    match lock earlyIds (fun () -> earlyIds.TryGetValue((file, line))) with
                                    | true, id ->
                                        event
                                            "breakpoint"
                                            (jfields {
                                                "reason", "changed"

                                                "breakpoint",
                                                jobj {
                                                    "id", id
                                                    "verified", verified
                                                    "line", (if verified then at else line)

                                                    if not verified then
                                                        "message", message
                                                }
                                            })
                                    | _ -> ()
                            | None -> ()

                    // a script that died at its check never linked: the
                    // session still opens, and its exit follows
                    event "initialized" ignore

                    child.WaitForExit()
                    outPump.Join 2000 |> ignore
                    errPump.Join 2000 |> ignore
                    finished <- true
                    event "exited" (jfields { "exitCode", child.ExitCode })
                    event "terminated" ignore

                Threading.Thread(waiter, IsBackground = true).Start()
                respond request true "" ignore
            with ex ->
                respond request false $"could not start {program}: {ex.Message}" ignore

    let stop () : unit =
        match child with
        | null -> ()
        | c ->
            try
                if not c.HasExited then
                    c.Kill true
            with _ ->
                ()

    let handle (request: JsonElement) : bool =
        let args =
            match tryGet request "arguments" with
            | true, a -> a
            | _ -> Unchecked.defaultof<JsonElement>

        match str request "command" with
        | "initialize" ->
            respond
                request
                true
                ""
                (jfields {
                    "supportsConfigurationDoneRequest", true
                    "supportsTerminateRequest", true
                    "supportsEvaluateForHovers", true
                })

            true
        | "launch" ->
            launch request
            true
        | "setBreakpoints" ->
            let file =
                match tryGet args "source" with
                | true, src -> str src "path"
                | _ -> ""

            let lines =
                match tryGet args "breakpoints" with
                | true, bs when bs.ValueKind = JsonValueKind.Array -> [ for b in bs.EnumerateArray() -> num b "line" ]
                | _ -> []

            lock pending (fun () ->
                pending.RemoveAll(fun (f, _) -> f = file) |> ignore
                pending.Add(file, lines))

            // verified against the script's own lines once it is there to
            // ask; before that (an early request) each is taken as given
            // and handed over when the script is ready
            let answer =
                match askBreakpoints file lines with
                | Some resolved -> [
                    for line, verified, at, message in resolved ->
                        jobj {
                            "verified", verified
                            "line", (if verified then at else line)

                            if not verified then
                                "message", message
                        }
                  ]
                | None -> [
                    for l in lines ->
                        let id =
                            lock earlyIds (fun () ->
                                match earlyIds.TryGetValue((file, l)) with
                                | true, id -> id
                                | _ ->
                                    let id = earlyIds.Count + 1
                                    earlyIds[(file, l)] <- id
                                    id)

                        jobj {
                            "id", id
                            "verified", false
                            "line", l
                            "message", "pending: checked against the script once it has loaded"
                        }
                  ]

            respond request true "" (jfields { "breakpoints", answer })
            true
        | "setExceptionBreakpoints" ->
            respond request true "" ignore
            true
        | "configurationDone" ->
            toChild (
                jfields {
                    "do", "start"
                    "stopOnEntry", stopOnEntry
                }
            )
            |> ignore

            respond request true "" ignore
            true
        | "threads" ->
            respond
                request
                true
                ""
                (jfields {
                    "threads",
                    [
                        jobj {
                            "id", 1
                            "name", "script"
                        }
                    ]
                })

            true
        | "stackTrace" ->
            match ask (jfields { "do", "stack" }) with
            | Some doc ->
                use doc = doc

                respond
                    request
                    true
                    ""
                    (jfields {
                        let stackFrames = [
                            match tryGet doc.RootElement "frames" with
                            | true, fs ->
                                for f in fs.EnumerateArray() do
                                    let file = str f "file"

                                    jobj {
                                        "id", num f "id"
                                        "name", (if num f "id" = 0 then "script" else "function")

                                        "source",
                                        jobj {
                                            "name", Path.GetFileName file
                                            "path", file
                                        }

                                        "line", num f "line"
                                        "column", 1
                                    }
                            | _ -> ()
                        ]

                        "stackFrames", stackFrames
                        "totalFrames", List.length stackFrames
                    })
            | None -> respond request false "the script is not stopped" ignore

            true
        | "scopes" ->
            let frame = num args "frameId"

            respond
                request
                true
                ""
                (jfields {
                    "scopes",
                    [
                        for name, offset in [ "Locals", 1; "Top level", 2 ] ->
                            jobj {
                                "name", name
                                "variablesReference", frame * 2 + offset
                                "expensive", (offset = 2)
                            }
                    ]
                })

            true
        | "variables" ->
            let reference = num args "variablesReference"
            let frame = (reference - 1) / 2
            let which = if reference % 2 = 1 then "locals" else "globals"

            match
                ask (
                    jfields {
                        "do", which
                        "frame", frame
                    }
                )
            with
            | Some doc ->
                use doc = doc

                respond
                    request
                    true
                    ""
                    (jfields {
                        "variables",
                        [
                            match tryGet doc.RootElement "variables" with
                            | true, vs ->
                                for v in vs.EnumerateArray() do
                                    jobj {
                                        "name", str v "name"
                                        "value", str v "value"
                                        "type", str v "type"
                                        "variablesReference", 0
                                    }
                            | _ -> ()
                        ]
                    })
            | None -> respond request false "the script is not stopped" ignore

            true
        | "evaluate" ->
            match
                ask (
                    jfields {
                        "do", "value"
                        "frame", num args "frameId"
                        "name", (str args "expression").Trim()
                    }
                )
            with
            | Some doc when flag doc.RootElement "found" ->
                use doc = doc

                respond
                    request
                    true
                    ""
                    (jfields {
                        "result", str doc.RootElement "value"
                        "type", str doc.RootElement "type"
                        "variablesReference", 0
                    })
            | Some doc ->
                doc.Dispose()
                respond request false "only a name in scope can be read here" ignore
            | None -> respond request false "the script is not stopped" ignore

            true
        | "continue"
        | "next"
        | "stepIn"
        | "stepOut" as command ->
            // the answer goes out before the script moves: its next stop
            // is an event, and an event never precedes this response
            // [D:step-debugger]
            respond
                request
                true
                ""
                (jfields {
                    if command = "continue" then
                        "allThreadsContinued", true
                })

            toChild (jfields { "do", command }) |> ignore
            true
        | "pause" ->
            respond request false "a running script stops at its next breakpoint; pause is not supported" ignore
            true
        | "terminate"
        | "disconnect" ->
            stop ()
            respond request true "" ignore
            false
        | _ ->
            respond request false "not supported" ignore
            true

    member _.Run() : int =
        let mutable go = true

        // the script never outlives its adapter, however the adapter ends
        try
            while go do
                // the bounds are the shared reader's [D:one-framing]; a request
                // past them is dropped and the session goes on
                match Framing.read input (16 * 1024 * 1024) with
                | Framing.End -> go <- false
                | Framing.Dropped _ -> ()
                | Framing.Message body ->
                    try
                        use doc = JsonDocument.Parse(ReadOnlyMemory body)

                        if str doc.RootElement "type" = "request" then
                            // a request that cannot be served is answered
                            // as failed, and the session goes on
                            try
                                go <- handle doc.RootElement
                            with ex when
                                (ex :? InvalidOperationException
                                 || ex :? FormatException
                                 || ex :? ArgumentException) ->
                                respond doc.RootElement false ex.Message ignore
                    with :? JsonException ->
                        ()
        finally
            stop ()

        0

/// `weir dap`: the adapter an editor starts
let runAdapter () : int = Adapter().Run()
