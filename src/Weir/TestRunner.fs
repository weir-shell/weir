/// `weir test` [D:weir-test]: find the test files, run each as its own
/// weir process, and report. A process per file is the isolation — an
/// `exit`, a crash or a hang ends that file's run and nothing else — and
/// a file may say more than its exit code by appending one JSON line per
/// case to the file WEIR_TEST_REPORT names.
module Weir.TestRunner

open System
open System.Text.Json
open Weir.Types

type Case = {
    Name: string
    Ok: bool
    Message: string
    // where it failed, as the case reported it: an empty file is unknown
    File: string
    Line: int
    Col: int
    // -1: not reported
    Ms: int64
}

type FileRun = {
    File: string
    ExitCode: int
    TimedOut: bool
    // what the file printed, the two streams as they came, and each alone
    Output: string
    Stdout: string
    Stderr: string
    Cases: Case list
    // report lines that were not a case
    Unread: int
    // why the report was not read at all [D:test-capture-bound]
    ReportFault: string option
    Ms: int64
}

type Options = {
    Paths: string list
    Jobs: int
    TimeoutMs: int64
    Only: string option
    ShowOutput: bool
    // `--only` that selects no case is a failed run unless this is set
    // [D:test-only-none]
    PassWithNoTests: bool
    Json: bool
    List: bool
    // None: colour when stdout is a terminal
    Color: bool option
}

let usage =
    "usage: weir test [paths...] [--only <text>] [--pass-with-no-tests] [--jobs <n>] [--timeout <duration>] [--show-output] [--list] [--json] [--color | --no-color]\n"
    + "       runs every test file under the paths (default: the working directory): the *.test.weir files (a named file runs whatever it is called);\n"
    + "       each file is its own weir process; exit 0 when all pass, 1 when one fails, 2 on a usage error, 3 when there are no test files"

/// the options, or the usage error's message
let parseArgs (args: string list) : Result<Options, string> =
    let rec go (o: Options) (rest: string list) =
        match rest with
        | [] -> Ok { o with Paths = List.rev o.Paths }
        | "--show-output" :: tl -> go { o with ShowOutput = true } tl
        | "--pass-with-no-tests" :: tl -> go { o with PassWithNoTests = true } tl
        | "--json" :: tl -> go { o with Json = true } tl
        | "--list" :: tl -> go { o with List = true } tl
        | "--color" :: tl -> go { o with Color = Some true } tl
        | "--no-color" :: tl -> go { o with Color = Some false } tl
        | "--only" :: v :: tl when not (v.StartsWith "--") -> go { o with Only = Some v } tl
        | "--jobs" :: v :: tl ->
            match Int32.TryParse v with
            | true, n when n >= 1 -> go { o with Jobs = n } tl
            | _ -> Error $"--jobs takes a whole number from 1, got '{quoteData v}'"
        | "--timeout" :: v :: tl ->
            match parseDurationMs v with
            | Ok ms when ms > 0L -> go { o with TimeoutMs = ms } tl
            | _ -> Error $"--timeout takes a duration such as 30s or 2m, got '{quoteData v}'"
        | ("--only" | "--jobs" | "--timeout" as f) :: _ -> Error $"{f} takes a value"
        | f :: _ when f.StartsWith "--" -> Error $"unknown option '{quoteData f}'"
        | p :: tl -> go { o with Paths = p :: o.Paths } tl

    go
        {
            Paths = []
            Jobs = min 8 (max 1 Environment.ProcessorCount)
            TimeoutMs = 60000L
            Only = None
            ShowOutput = false
            PassWithNoTests = false
            Json = false
            List = false
            Color = None
        }
        args

/// the test files under the paths, as written, in ordinal order: a path
/// that is a file is taken as it is; under a directory, the files named
/// `*.test.weir` — the name is the opt-in, so a fixture or a script that
/// merely sits under a `tests` directory is never run. Dot-directories
/// (`.weir`'s vendored modules, `.git`) are never entered. A linked
/// directory is followed, each real directory entered once and each real
/// file listed once, under the first path that reached it
/// [D:test-discovery-links]
let discover (paths: string list) : Result<string list, string> =
    let roots = if List.isEmpty paths then [ "." ] else paths

    // the path with every link in it resolved; a chain longer than any
    // real one stops where it stands
    let rec canonical (budget: int) (path: string) : string =
        let full = IO.Path.GetFullPath path
        let root = IO.Path.GetPathRoot full

        let segs =
            full
                .Substring(root.Length)
                .Split(
                    [| IO.Path.DirectorySeparatorChar; IO.Path.AltDirectorySeparatorChar |],
                    StringSplitOptions.RemoveEmptyEntries
                )

        let mutable cur = root

        for seg in segs do
            let next = IO.Path.Combine(cur, seg)

            let target =
                try
                    match IO.FileInfo(next).ResolveLinkTarget false with
                    | null -> None
                    | t -> Some t.FullName
                with _ ->
                    None

            cur <-
                match target with
                | Some t when budget > 0 -> canonical (budget - 1) t
                | _ -> next

        cur

    let dirsSeen = Collections.Generic.HashSet<string>()
    let filesSeen = Collections.Generic.HashSet<string>()

    let ordinal (xs: string seq) =
        xs |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b))

    let underDir (root: string) : string list =
        let found = ResizeArray<string>()

        let rec walk (dir: string) =
            if dirsSeen.Add(canonical 40 dir) then
                for f in ordinal (IO.Directory.EnumerateFiles dir) do
                    if (IO.Path.GetFileName f).EndsWith ".test.weir" && filesSeen.Add(canonical 40 f) then
                        found.Add f

                for d in ordinal (IO.Directory.EnumerateDirectories dir) do
                    let name = IO.Path.GetFileName d

                    if not (name.StartsWith ".") && name <> "node_modules" then
                        walk d

        walk root

        // one spelling on every platform: Windows takes `/`, and the
        // report, `--list` and a case's own place then read the same
        found
        |> Seq.map (fun f ->
            let f =
                if IO.Path.DirectorySeparatorChar = '\\' then
                    f.Replace('\\', '/')
                else
                    f

            if f.StartsWith "./" then f.Substring 2 else f)
        |> List.ofSeq

    let rec collect (acc: string list) (rest: string list) =
        match rest with
        | [] -> Ok(acc |> List.distinct |> List.sortWith (fun a b -> String.CompareOrdinal(a, b)))
        | p :: tl ->
            if IO.File.Exists p then
                if filesSeen.Add(canonical 40 p) then
                    collect (p :: acc) tl
                else
                    collect acc tl
            elif IO.Directory.Exists p then
                collect (underDir p @ acc) tl
            else
                Error $"no file or directory at '{quoteData p}'"

    try
        collect [] roots
    with
    // the platform's message holds the path as it is on disk
    | :? UnauthorizedAccessException
    | :? IO.IOException as ex -> Error(quoteData ex.Message)

/// one case per line of the report file: `{"name": …, "ok": …}` with an
/// optional `message`, `file`, `line`, `col` and `ms`. A line that is
/// not one is counted, never guessed at
let readCases (lines: string seq) : Case list * int =
    let cases = ResizeArray<Case>()
    let mutable unread = 0

    for raw in lines do
        if not (String.IsNullOrWhiteSpace raw) then
            try
                use doc = JsonDocument.Parse raw
                let root = doc.RootElement

                let text (key: string) =
                    match root.TryGetProperty key with
                    | true, v when v.ValueKind = JsonValueKind.String -> v.GetString()
                    | _ -> ""

                let number (key: string) (missing: int64) =
                    match root.TryGetProperty key with
                    | true, v when v.ValueKind = JsonValueKind.Number ->
                        match v.TryGetInt64() with
                        | true, n -> n
                        | _ -> missing
                    | _ -> missing

                if root.ValueKind <> JsonValueKind.Object then
                    unread <- unread + 1
                else

                    match root.TryGetProperty "name", root.TryGetProperty "ok" with
                    | (true, name), (true, ok) when
                        name.ValueKind = JsonValueKind.String
                        && (ok.ValueKind = JsonValueKind.True || ok.ValueKind = JsonValueKind.False)
                        ->
                        cases.Add {
                            Name = name.GetString()
                            Ok = ok.GetBoolean()
                            Message = text "message"
                            File = text "file"
                            Line = int (number "line" 0L)
                            Col = int (number "col" 0L)
                            Ms = number "ms" -1L
                        }
                    | _ -> unread <- unread + 1
            with :? JsonException ->
                unread <- unread + 1

    List.ofSeq cases, unread

// how long a finished file's pipes are read on: enough for what it
// printed last, never for a process it left running [D:weir-test]
let private drainGraceMs = 1000

// what one file may leave in the runner's memory [D:test-capture-bound]:
// its two streams together up to the first, a single line up to the
// second. The rest is read, so the file never blocks on a full pipe,
// and counted
let captureCap = 8 * 1024 * 1024
let lineCap = 64 * 1024

/// a stream read to its end as lines (`\n`, `\r\n` or `\r`, as ReadLine
/// ends them), each handed over as its first `lineCap` characters and the
/// count of those cut: a line is never held whole to be measured
let private pumpLines (r: IO.StreamReader) (line: string -> int64 -> unit) : unit =
    let buf = Array.zeroCreate<char> 8192
    let cur = Text.StringBuilder()
    let cut = ref 0L
    let any = ref false
    let mutable afterCr = false

    let flush () =
        line (cur.ToString()) cut.Value
        cur.Clear() |> ignore
        cut.Value <- 0L
        any.Value <- false

    let mutable n = r.Read(buf, 0, buf.Length)

    while n > 0 do
        for i in 0 .. n - 1 do
            match buf[i] with
            | '\n' when afterCr -> afterCr <- false
            | '\n' -> flush ()
            | '\r' ->
                flush ()
                afterCr <- true
            | c ->
                afterCr <- false
                any.Value <- true

                if cur.Length < lineCap then
                    cur.Append c |> ignore
                else
                    cut.Value <- cut.Value + 1L

        n <- r.Read(buf, 0, buf.Length)

    if any.Value then
        flush ()

/// run one file under this same binary: its output captured, its stdin
/// closed, killed with its children past the timeout. The timeout is on
/// the file's own process; a process it detached is not waited for
let runFile (weir: string) (o: Options) (file: string) : FileRun =
    let report =
        IO.Path.Combine(IO.Path.GetTempPath(), $"weir-test-{Guid.NewGuid():N}.jsonl")

    let psi = Diagnostics.ProcessStartInfo(weir)
    psi.ArgumentList.Add file
    psi.RedirectStandardOutput <- true
    psi.RedirectStandardError <- true
    psi.RedirectStandardInput <- true
    psi.UseShellExecute <- false
    psi.Environment["WEIR_TEST_REPORT"] <- report

    match o.Only with
    | Some only -> psi.Environment["WEIR_TEST_ONLY"] <- only
    | None -> psi.Environment.Remove "WEIR_TEST_ONLY" |> ignore

    let output = Text.StringBuilder()
    let out = Text.StringBuilder()
    let err = Text.StringBuilder()
    let kept = ref 0L
    let dropped = ref 0L
    // what is kept is the output's start, whole: after the first line that
    // did not fit, a shorter one that would is not kept either
    let full = ref false

    let keep (own: Text.StringBuilder) (line: string) (cut: int64) =
        lock output (fun () ->
            if not full.Value && kept.Value + int64 line.Length < int64 captureCap then
                kept.Value <- kept.Value + int64 line.Length + 1L
                dropped.Value <- dropped.Value + cut
                output.AppendLine line |> ignore
                own.AppendLine line |> ignore
            else
                full.Value <- true
                dropped.Value <- dropped.Value + int64 line.Length + 1L + cut)

    let clock = Diagnostics.Stopwatch.StartNew()

    try
        try
            use p = new Diagnostics.Process(StartInfo = psi)
            p.Start() |> ignore
            p.StandardInput.Close()

            // the pipes are read on the runner's own tasks, so waiting for
            // the process is waiting for the process: a helper the file
            // left running holds the pipes open as long as it lives, and
            // the event pumps would have waited that out
            let pump (own: Text.StringBuilder) (r: IO.StreamReader) =
                Threading.Tasks.Task.Run(fun () ->
                    try
                        pumpLines r (keep own)
                    with _ ->
                        ())

            let pumps = [| pump out p.StandardOutput; pump err p.StandardError |]

            let timedOut = not (p.WaitForExit(int (min o.TimeoutMs (int64 Int32.MaxValue))))

            if timedOut then
                try
                    p.Kill true
                with _ ->
                    ()

                p.WaitForExit drainGraceMs |> ignore

            let ms = clock.ElapsedMilliseconds

            // what the pipes still hold is read for a moment, not for as
            // long as something keeps them open
            Threading.Tasks.Task.WaitAll(pumps, drainGraceMs) |> ignore

            // the report is the file's to write, so it is read as any file a
            // script names: a regular one, within the loader's bounds
            // [D:test-capture-bound]. A pipe put at its path would be waited
            // on for a writer the timeout cannot end
            let cases, unread, reportFault =
                if Contracts.pipeLike report then
                    [], 0, Some "its report file is a pipe, not a file — nothing was read from it"
                elif IO.File.Exists report then
                    match ModuleLoader.readSourceFile report with
                    | Ok lines ->
                        let cases, unread = readCases lines
                        cases, unread, None
                    | Error _ -> [], 0, Some "its report file could not be read as text within 64 MiB"
                else
                    [], 0, None

            // said where the output ends, on the stream a reader of the
            // failure sees
            lock output (fun () ->
                if dropped.Value > 0L then
                    let note =
                        $"weir test: {dropped.Value} more characters of output were not kept — a file's output is held up to {captureCap / 1024 / 1024} MiB, a line up to {lineCap / 1024} KiB"

                    output.AppendLine note |> ignore
                    err.AppendLine note |> ignore)

            {
                File = file
                ExitCode = (if timedOut then -1 else p.ExitCode)
                TimedOut = timedOut
                Output = lock output (fun () -> output.ToString())
                Stdout = lock output (fun () -> out.ToString())
                Stderr = lock output (fun () -> err.ToString())
                Cases = cases
                Unread = unread
                ReportFault = reportFault
                Ms = ms
            }
        with ex -> {
            File = file
            ExitCode = -1
            TimedOut = false
            Output = $"weir test: could not run the file: {ex.Message}"
            Stdout = ""
            Stderr = $"weir test: could not run the file: {ex.Message}"
            Cases = []
            Unread = 0
            ReportFault = None
            Ms = clock.ElapsedMilliseconds
        }
    finally
        try
            IO.File.Delete report
        with _ ->
            ()

/// did the file's run fail as a whole, apart from its cases
let private fileFault (r: FileRun) : string option =
    if r.TimedOut then
        Some "timed out"
    elif r.ExitCode <> 0 then
        Some $"exited {r.ExitCode}"
    elif r.ReportFault.IsSome then
        r.ReportFault
    elif r.Unread > 0 then
        Some $"{r.Unread} report line(s) that are not a case"
    else
        None

/// (passed, failed) as the summary counts them: each case, and one more
/// for a file that failed apart from its cases or reported none
let tally (r: FileRun) : int * int =
    let passed = r.Cases |> List.filter _.Ok |> List.length
    let failed = r.Cases.Length - passed

    match fileFault r, r.Cases with
    | Some _, _ -> passed, failed + 1
    | None, [] -> 1, 0
    | None, _ -> passed, failed

let private duration (ms: int64) : string =
    if ms < 0L then
        ""
    elif ms < 1000L then
        $"{ms}ms"
    else
        (float ms / 1000.0).ToString("0.00", Globalization.CultureInfo.InvariantCulture)
        + "s"

/// the lines printed for one file. What a test file says of itself — a
/// case's name, message and place — is quoted as data wherever the report
/// goes, so it can neither forge a report line nor carry an escape; its
/// captured output keeps its bytes behind the indent, and `clean` quotes
/// that for a terminal. The lines come in two runs: what passed, and what
/// failed with its output — a report prints every failure after every pass,
/// where the eye lands
let renderParts
    (o: Options)
    (color: bool)
    (clean: string -> string)
    (timeoutMs: int64)
    (r: FileRun)
    : string list * string list =
    let green (s: string) =
        if color then $"\x1b[32m{s}\x1b[0m" else s

    let red (s: string) = Color.red color s
    let ok = green "ok   "
    let failMark = Color.bold color (red "FAIL ")
    let file = quoteData r.File

    let timing (ms: int64) =
        match duration ms with
        | "" -> ""
        | t -> "  " + Color.dim color t

    // a diff's own lines keep their sides apart
    let messageLine (l: string) =
        let l = quoteData l

        if l.StartsWith "- " then red l
        elif l.StartsWith "+ " then green l
        else l

    let indented (pad: string) (text: string) =
        text.Replace("\r\n", "\n").TrimEnd('\n').Split '\n'
        |> Array.map (fun l -> pad + messageLine l)
        |> List.ofArray

    let caseLines (c: Case) =
        if c.Ok then
            [ $"{ok} {file}  {quoteData c.Name}{timing c.Ms}" ]
        else
            [
                $"{failMark} {file}  {quoteData c.Name}{timing c.Ms}"
                if c.File <> "" then
                    "      " + Color.cyan color $"{quoteData c.File}:{c.Line}:{c.Col}"
                if c.Message <> "" then
                    yield! indented "        " c.Message
            ]

    let fault = fileFault r

    let fileLine =
        match fault, r.Cases with
        | Some why, _ ->
            let why =
                if r.TimedOut then
                    $"timed out after {duration timeoutMs}"
                else
                    why

            [ $"{failMark} {file}  " + red $"({why})" + timing r.Ms ]
        | None, [] -> [ $"{ok} {file}{timing r.Ms}" ]
        | None, _ -> []

    let failed = fault.IsSome || r.Cases |> List.exists (fun c -> not c.Ok)

    let outputLines =
        if (failed || o.ShowOutput) && not (String.IsNullOrWhiteSpace r.Output) then
            ("      " + Color.dim color "output:")
            :: (r.Output.Replace("\r\n", "\n").TrimEnd('\n').Split '\n'
                |> Array.map (fun l -> "        " + clean l)
                |> List.ofArray)
        else
            []

    let passes, failures = r.Cases |> List.partition _.Ok

    if failed then
        passes |> List.collect caseLines, (failures |> List.collect caseLines) @ fileLine @ outputLines
    else
        (passes |> List.collect caseLines) @ fileLine @ outputLines, []

/// one file's lines in one run, passes first
let render (o: Options) (color: bool) (clean: string -> string) (timeoutMs: int64) (r: FileRun) : string list =
    let passed, failed = renderParts o color clean timeoutMs r
    passed @ failed

/// one JSON line per case, and one for a file that failed apart from
/// its cases or reported none
let renderJson (r: FileRun) : string list =
    let line (write: Utf8JsonWriter -> unit) =
        use buf = new IO.MemoryStream()

        (use w = new Utf8JsonWriter(buf)
         w.WriteStartObject()
         w.WriteString("file", r.File)
         write w
         w.WriteEndObject())

        Text.Encoding.UTF8.GetString(buf.ToArray())

    // what the file printed: the two streams as they came, and each alone
    let streams (w: Utf8JsonWriter) =
        w.WriteString("output", r.Output)

        if r.Stdout <> "" then
            w.WriteString("stdout", r.Stdout)

        if r.Stderr <> "" then
            w.WriteString("stderr", r.Stderr)

    let caseLine (c: Case) =
        line (fun w ->
            w.WriteString("name", c.Name)
            w.WriteBoolean("ok", c.Ok)

            if c.Message <> "" then
                w.WriteString("message", c.Message)

            if c.File <> "" then
                w.WriteStartObject "at"
                w.WriteString("file", c.File)
                w.WriteNumber("line", c.Line)
                w.WriteNumber("col", c.Col)
                w.WriteEndObject()

            if c.Ms >= 0L then
                w.WriteNumber("ms", c.Ms)

            if not c.Ok && r.Output <> "" then
                streams w)

    // the first block of the file's stderr, as one bounded text
    let saidWhy =
        let block =
            r.Stderr.Split('\n')
            |> Seq.map (fun l -> l.TrimEnd('\r'))
            |> Seq.skipWhile String.IsNullOrWhiteSpace
            |> Seq.takeWhile (fun l -> not (String.IsNullOrWhiteSpace l))
            |> String.concat "\n"

        if block.Length > 2000 then
            block.Substring(0, 2000) + "…"
        else
            block

    let fileLine =
        match fileFault r, r.Cases with
        | None, _ :: _ -> []
        | fault, _ -> [
            line (fun w ->
                w.WriteBoolean("ok", fault.IsNone)

                // a file that stopped says why on stderr — the checker's
                // error, when it never ran: its first block joins the reason
                match fault with
                | Some why when r.ExitCode <> 0 && not r.TimedOut && saidWhy <> "" ->
                    w.WriteString("message", $"{why}: {saidWhy}")
                | Some why -> w.WriteString("message", why)
                | None -> ()

                w.WriteNumber("ms", r.Ms)

                if fault.IsSome && r.Output <> "" then
                    streams w)
          ]

    (r.Cases |> List.map caseLine) @ fileLine

// a path or a line of captured output: quoted for a terminal, its bytes
// kept for a pipe
let private forTerminal (s: string) : string =
    if Console.IsOutputRedirected then s else quoteData s

/// the whole command: 0 all passed, 1 a failure, 2 usage, 3 no test files
let run (args: string list) : int =
    if args |> List.exists (fun a -> a = "--help" || a = "-h") then
        Console.WriteLine usage
        0
    else

        match parseArgs args with
        | Error e ->
            Console.Error.WriteLine $"weir test: {e}\n{usage}"
            2
        | Ok o ->
            match discover o.Paths with
            | Error e ->
                Console.Error.WriteLine $"weir test: {e}"
                2
            | Ok [] ->
                Console.Error.WriteLine
                    "weir test: no test files — a test is a file named *.test.weir (name another file to run it as one: weir test <file>)"

                3
            | Ok files when o.List ->
                files |> List.iter (forTerminal >> Console.WriteLine)
                0
            | Ok files ->
                let color =
                    not o.Json
                    && (match o.Color with
                        | Some c -> c
                        | None -> Color.onStdout.Value)

                let weir =
                    match Environment.ProcessPath with
                    | null -> "weir"
                    | p -> p

                let results: FileRun[] = Array.zeroCreate files.Length

                let ready =
                    files
                    |> List.map (fun _ -> new Threading.ManualResetEventSlim(false))
                    |> Array.ofList

                let next = ref -1
                let clock = Diagnostics.Stopwatch.StartNew()

                let worker () =
                    let mutable i = Threading.Interlocked.Increment next

                    while i < files.Length do
                        results[i] <- runFile weir o files[i]
                        ready[i].Set()
                        i <- Threading.Interlocked.Increment next

                let workers = [
                    for _ in 1 .. min o.Jobs files.Length ->
                        let t = Threading.Thread(worker, IsBackground = true)
                        t.Start()
                        t
                ]

                // each file's lines as soon as every file before it is done
                let mutable failed = 0
                let mutable casesPassed = 0
                let mutable casesFailed = 0
                let mutable filesFailed = 0
                let failures = ResizeArray<string>()

                for i in 0 .. files.Length - 1 do
                    ready[i].Wait()
                    let r = results[i]
                    let _, f = tally r
                    failed <- failed + f
                    let ok = r.Cases |> List.filter _.Ok |> List.length
                    casesPassed <- casesPassed + ok
                    casesFailed <- casesFailed + r.Cases.Length - ok

                    if f > 0 then
                        filesFailed <- filesFailed + 1

                    if o.Json then
                        renderJson r |> List.iter Console.WriteLine
                    else
                        // a pass prints as its file finishes; a failure waits
                        // for the end of the report
                        let passes, fails = renderParts o color forTerminal o.TimeoutMs r
                        passes |> List.iter Console.WriteLine
                        failures.AddRange fails

                workers |> List.iter (fun t -> t.Join())
                failures |> Seq.iter Console.WriteLine

                // --only is a test library's to honour, and weir sees only
                // what the files report. It says what it saw: no case at all
                // (nothing was selected — a failed run [D:test-only-none]),
                // or a case the text does not name (a file that did not
                // apply it); saying nothing would let a run of everything,
                // or of nothing, pass for a run of one
                let selectedNone = o.Only.IsSome && casesPassed + casesFailed = 0

                match o.Only with
                | Some only when selectedNone ->
                    let verdict =
                        if o.PassWithNoTests then
                            "(--pass-with-no-tests: not a failure)"
                        else
                            "so the run fails; --pass-with-no-tests accepts it"

                    Console.Error.WriteLine
                        $"weir test: --only {quoteData only} selected no case: no file reported one — {verdict}. A test library applies --only (it reaches a file as WEIR_TEST_ONLY); a file without one runs whole and reports no cases"
                | Some only ->
                    let unnamed =
                        results
                        |> Array.choose (fun r ->
                            r.Cases
                            |> List.tryFind (fun c -> not (c.Name.Contains only))
                            |> Option.map (fun c -> $"{quoteData r.File} ('{quoteData c.Name}')"))

                    if unnamed.Length > 0 then
                        let names = String.concat ", " unnamed

                        Console.Error.WriteLine
                            $"weir test: --only {quoteData only}: a reported case does not hold that text in {names} — the file applied another rule, or none; --only reaches a file as WEIR_TEST_ONLY for a test library to apply"
                | _ -> ()

                let files' =
                    if files.Length = 1 then
                        "1 file"
                    else
                        $"{files.Length} files"

                if o.Json then
                    Console.WriteLine
                        $"{{\"summary\":{{\"files\":{files.Length},\"filesPassed\":{files.Length - filesFailed},\"filesFailed\":{filesFailed},\"casesPassed\":{casesPassed},\"casesFailed\":{casesFailed},\"ms\":{clock.ElapsedMilliseconds}}}}}"
                else
                    let green (s: string) =
                        if color then $"\x1b[32m{s}\x1b[0m" else s

                    let part (n: int) (noun: string) (bad: bool) =
                        let text = $"{n} {noun}"

                        if bad && n > 0 then Color.bold color (Color.red color text)
                        elif not bad && filesFailed = 0 then green text
                        else text

                    let plural (n: int) (one: string) = if n = 1 then one else one + "s"

                    // files and cases are counted apart: a file with no
                    // cases is a file that passed, never a case
                    let cases =
                        if casesPassed + casesFailed = 0 then
                            ""
                        else
                            let n = casesPassed + casesFailed

                            $"""; {n} {plural n "case"}: {part casesFailed "failed" true}, {part casesPassed "passed" false}"""

                    Console.WriteLine(
                        $"""{files'}: {part filesFailed "failed" true}, {part (files.Length - filesFailed) "passed" false}{cases} """
                        + Color.dim color $"({duration clock.ElapsedMilliseconds})"
                    )

                if failed > 0 || (selectedNone && not o.PassWithNoTests) then
                    1
                else
                    0
