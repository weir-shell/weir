module Weir.Proc

open System.Diagnostics

// The spawn spec [D:spawn-spec]: one description of a child —
// Prog / Args / Env / Input — consumed by one starter. The output
// axis is the consumer function (lines / streamCode / complete),
// which carries the meaning — the reifier law restated in code. The
// public wrappers keep their signatures; they are thin constructors
// over the spec.
type Spec = {
    Prog: string
    Args: string list
    Env: (string * string) list
    Input: seq<string> option
    // the scope snapshot [D:ambient-capture] [D:ambient-capture-within]:
    // a lazy command spawn replays the enclosing `within` scope it was
    // written in; None reads the live session at spawn (outside any
    // scope, and the eager statement paths)
    Cwd: string option
    Ambient: (string * string) list option
}

let private ambientOf (ambient: (string * string) list option) : (string * string) list =
    ambient
    |> Option.defaultWith (fun () -> Session.envOverlay () |> List.rev |> List.collect id)

/// the env pairs a spawn applies, in order [D:overlay-path]: the scope
/// snapshot (else the live `within env` layers, outer-first), then the
/// command's own pairs — what `spawn` itself applies
let spawnPairs (ambient: (string * string) list option) (env: (string * string) list) =
    List.append (ambientOf ambient) env

/// the live-session ambient — the default for every eager spawn
let liveAmbient () = {
    Prog = ""
    Args = []
    Env = []
    Input = None
    Cwd = None
    Ambient = None
}

// a Secret spliced into argv reaches the child in the clear, but every
// message weir renders from an argv shows it as *** [D:secret-argv-mask]:
// the splice registers the word's text; the renderer masks any word equal
// to a registered one (equal text IS the secret — the safe direction)
let private secretWords =
    System.Collections.Concurrent.ConcurrentDictionary<string, byte>()

let markSecretWord (s: string) : unit =
    if s <> "" then
        secretWords.TryAdd(s, 0uy) |> ignore

/// one command line for a message, Secret-spliced words masked
let showArgv (words: string list) : string =
    words
    |> List.map (fun w -> if secretWords.ContainsKey w then "***" else w)
    |> String.concat " "

let private shownOf (s: Spec) : string = showArgv (s.Prog :: s.Args)

let private shownChain (specs: Spec list) : string =
    specs |> List.map shownOf |> String.concat " | "

/// one command line for the trace [D:command-trace]: every word bounded,
/// so a word holding a space or nothing reads as the one argument it is;
/// Secret-spliced words masked, data escaped [D:error-data-escape]
let traceArgv (words: string list) : string =
    words
    |> List.map (fun w ->
        if secretWords.ContainsKey w then
            "***"
        elif
            w <> ""
            && w
               |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || "-_./=:,+@%^".Contains c)
        then
            w
        else
            "'" + (Types.quoteData w).Replace("'", "'\\''") + "'")
    |> String.concat " "

// NUL refusal at the spawn hand-off [D:spawn-nul-funnel]: argv and
// env are NUL-terminated C strings, so a NUL-bearing word would
// silently truncate at the child (the prefix runs; exit 0; no
// diagnostic). The evaluator's statement path already refused, but the
// reifier builtins, the ambient `within env` overlay, and the
// dynamic head assemble argv/env downstream and skipped it, so the
// byte leaked. Refusing here — the one point every process start
// funnels through — covers all of them. Same located message the
// statement path raised.
let private nulRefusal (what: string) (s: string) : unit =
    if s.Contains '\u0000' then
        failwith
            $"{what} contains a NUL byte — it would silently truncate at the process boundary (argv and env are NUL-terminated); NUL-bearing data is binary: pass it via a file or stdin, not an argument"

// why a start failed, named by its errno [D:start-failure-errno]: an
// argv + env past the OS limit (E2BIG; Windows' command-line ceiling) is
// the command's size, not a missing program; the rest stays the
// not-found message
let startFailureMessage (prog: string) (args: string list) (env: (string * string) list) (errno: int) : string =
    let tooBig =
        if System.OperatingSystem.IsWindows() then
            errno = 206
        else
            errno = 7

    if tooBig then
        let bytes (t: string) =
            int64 (System.Text.Encoding.UTF8.GetByteCount t) + 1L

        let size =
            (prog :: args |> List.sumBy bytes)
            + (env |> List.sumBy (fun (k, v) -> bytes k + bytes v + 1L))

        $"cannot start {Weir.Types.quoteData prog}: its arguments and environment are too large for the OS (argument list too long; {Weir.Types.formatSize size} of them in this command alone) — pass big data on stdin (`xs | cmd`) or through a file, not as an argument"
    else
        $"command not found or not executable: {Weir.Types.quoteData prog}"

// POSIX access(2): may this process search (enter) a directory?
[<System.Runtime.InteropServices.DllImport("libc",
                                           SetLastError = true,
                                           CharSet = System.Runtime.InteropServices.CharSet.Ansi)>]
extern int private access(string path, int mode)

/// why no child can start in `cwd`, when the directory is the reason
/// [D:cwd-start-failure]: it is gone, or this process may not enter it
/// (no search permission)
let cwdRefusal (cwd: string) : string option =
    if not (System.IO.Directory.Exists cwd) then
        Some $"the working directory no longer exists: {Weir.Types.quoteData cwd}"
    elif not (System.OperatingSystem.IsWindows()) && access (cwd, 1) <> 0 then
        Some $"the working directory cannot be entered (permission denied): {Weir.Types.quoteData cwd}"
    else
        None

/// an env key a child can receive [D:env-key-refusal]: never empty, never
/// '=' (the child splits at the first one — another variable), never NUL
let envKeyRefusal (where: string) (k: string) : unit =
    if k = "" then
        failwith $"{where}: an env key is empty — a child cannot receive an unnamed variable"
    elif k.Contains '=' then
        failwith
            $"{where}: the env key '{k}' contains '=' — a child would read it as the variable '{k.Substring(0, k.IndexOf '=')}'; an env name has no '='"
    elif k.Contains '\u0000' then
        failwith $"{where}: the env key '{Weir.Types.quoteData k}' contains a NUL byte — an env name is NUL-free"

// no command runs while a module is imported [D:module-import-no-commands]:
// the check-time walk refuses the direct forms; a helper reached through
// a value, a lambda or composition lands here
let private importRefusal (prog: string) : unit =
    match Session.importGuardModule () with
    | Some m ->
        failwith
            $"'{prog}' runs a command while module {m} is imported — a module's lets must not run commands at import; wrap the value in a function: let v () = …"
    | None -> ()

// the children started after weir acted on a signal: none ran when it
// came, so none took it with weir [D:cleanup-group-signal]
let private startedAfterSignal =
    System.Runtime.CompilerServices.ConditionalWeakTable<Process, obj>()

// the children started once a stop was requested: the request cannot
// have caused their failure [D:stop-caused-failure]
let private startedAfterStop =
    System.Runtime.CompilerServices.ConditionalWeakTable<Process, obj>()

// the single spawn point [D:spawn-spec]: psi construction, the env
// law, cwd, the not-found mapping, and the race-group registration
// every child owes [D:seq-pfirst]. Redirection is the caller's — the
// only axis the two starters differ on, so everything else lives here.
let private spawnWith
    (inH: Microsoft.Win32.SafeHandles.SafeFileHandle)
    (outH: Microsoft.Win32.SafeHandles.SafeFileHandle)
    (redirectOut: bool)
    (redirectErr: bool)
    (redirectIn: bool)
    (cwdO: string option)
    (ambientO: (string * string) list option)
    (prog: string)
    (args: string list)
    (env: (string * string) list)
    : Process =
    // a run that traces is told each start, before it [D:command-trace]
    match Session.currentRunHooks () with
    | null -> ()
    | hooks ->
        match hooks.OnSpawn with
        | null -> ()
        | told -> told.Invoke(prog, args)

    // runtime plan refusal [D:plan-proc-runtime-guard]: the syntactic
    // firstPlanRefusal follows earlier top-level helpers but not a
    // callable passed as a value or imported, so an indirect proc
    // reaches the spawn. The helper runs on the capturing thread, so this
    // thread-local guard is set — refuse here, the one point all
    // process starts funnel through.
    if Session.planGuardActive () then
        failwith
            $"'{prog}' runs a command, and commands are refused inside 'plan' — a spawned binary reads and writes opaquely, so its effects cannot be captured; plan covers weir-native mutation only (File/Dir/Http)"

    importRefusal prog

    // ambient `within env` layers apply outer-first under the explicit
    // spec env, so inner and explicit keys win [D:within-scopes] —
    // applied at the spawn so every child (reifiers, scoped
    // procs) obeys the one law, not just the Eval command paths. A lazy
    // spawn replays its scope snapshot [D:ambient-capture-within].
    let ambient = ambientOf ambientO

    // integrity gate [D:spawn-nul-funnel]: the program name, every
    // argument, and every env key and value — no NUL crosses. The
    // resolved ambient is checked (the live `within env` overlay, not
    // just a captured snapshot — the reifier path carries None here).
    // An empty program name and a NUL-bearing path-like name get
    // weir-shaped diagnostics too (the raw platform exception otherwise
    // leaked).
    nulRefusal "a dynamic command head" prog

    if prog = "" then
        failwith "the command program name is empty — nothing to run"

    for a in args do
        nulRefusal "a command argument" a

    for k, v in ambient do
        nulRefusal $"the env key '{k}'" k
        envKeyRefusal "a command's environment" k
        nulRefusal $"the env value for '{k}'" v

    for k, v in env do
        nulRefusal $"the env key '{k}'" k
        envKeyRefusal "a command's environment" k
        nulRefusal $"the env value for '{k}'" v

    // a bare program resolves on the PATH the child runs with
    // [D:overlay-path]: a `within env`/`PATH=` overlay's PATH is searched
    // here — .NET would search weir's own — so the spawn and the child
    // agree on what the name means; with no overlay PATH, weir's own
    // (on Windows through PATHEXT, which CreateProcess does not apply)
    let prog =
        if Extern.isPathy prog then
            prog
        else
            let pairs = List.append ambient env

            match Extern.overlayPath pairs with
            | Some pv ->
                match Extern.resolveOn pairs pv prog with
                | Some full -> full
                | None ->
                    failwith
                        $"command not found: {Weir.Types.quoteData prog} — not on the PATH it runs with (set by a `within env` or a PATH= prefix)"
            | None when System.OperatingSystem.IsWindows() -> Extern.resolveFile prog |> Option.defaultValue prog
            | None -> prog

    Session.sigpipeForChildren.Force()
    Session.resetDetachedSigint.Force()
    // a cleanup's command at a foreground terminal starts with ^C and ^\
    // ignored, through the sh shim [D:cleanup-sigign]: the program is
    // resolved here, as the start would, so a missing one fails the same way
    // no sh (a shell-less image): the command starts directly and the
    // cleanup still runs, its command open to the terminal's ^C
    let viaShim =
        Session.cleanupIgnoresTerminal ()
        && System.IO.File.Exists Session.CleanupShim.shell

    let psi =
        if viaShim then
            let runnable (path: string) =
                System.IO.File.Exists path
                && (System.IO.File.GetUnixFileMode path
                    &&& (System.IO.UnixFileMode.UserExecute
                         ||| System.IO.UnixFileMode.GroupExecute
                         ||| System.IO.UnixFileMode.OtherExecute))
                   <> enum 0

            let found =
                if prog.Contains '/' then
                    Some(Session.resolve prog)
                else
                    (System.Environment.GetEnvironmentVariable "PATH"
                     |> Option.ofObj
                     |> Option.defaultValue "")
                        .Split(':', System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun d -> System.IO.Path.Combine(d, prog))
                    |> Array.tryFind runnable

            let cwd = cwdO |> Option.defaultWith Session.Cwd

            match found with
            | Some path when runnable path && Session.CleanupShim.execAccepts path cwd runnable ->
                let psi = ProcessStartInfo(Session.CleanupShim.shell)
                psi.ArgumentList.Add "-c"
                psi.ArgumentList.Add Session.CleanupShim.script
                psi.ArgumentList.Add "sh"
                psi.ArgumentList.Add path
                psi
            | _ ->
                match cwdRefusal cwd with
                | Some m -> failwith $"cannot start {Weir.Types.quoteData prog}: {m}"
                | None -> failwith $"command not found or not executable: {Weir.Types.quoteData prog}"
        else
            ProcessStartInfo(prog)

    for a in args do
        psi.ArgumentList.Add a

    // Windows: a cleanup's command in a new process group, which Ctrl+C
    // does not reach [D:cleanup-sigign]
    if System.OperatingSystem.IsWindows() && Session.inCleanup () then
        psi.CreateNewProcessGroup <- true

    for k, v in ambient do
        psi.Environment[k] <- v

    for k, v in env do
        psi.Environment[k] <- v

    psi.WorkingDirectory <- cwdO |> Option.defaultWith Session.Cwd

    psi.UseShellExecute <- false
    psi.RedirectStandardOutput <- redirectOut && isNull outH
    psi.RedirectStandardError <- redirectErr
    psi.RedirectStandardInput <- redirectIn && isNull inH

    if not (isNull inH) then
        psi.StandardInputHandle <- inH

    if not (isNull outH) then
        psi.StandardOutputHandle <- outH

    // a child reading weir's stdin starts after any line weir began
    // [D:prompt-cut-whole-line]
    if not redirectIn && isNull inH then
        Session.Stdin.finishForChild ()

    // start through registration inside the spawn gate: the teardown kill
    // sees every started child, and none starts after it
    // [D:signal-main-unwind]
    Session.gatedSpawn (fun () ->
        // read before the start: a child forked before weir acted on a
        // signal took a group-directed one with weir [D:cleanup-group-signal]
        let afterSignal = Session.teardownRequested () <> 0
        let afterStop = Session.stopRequested ()

        // a shim a ^C killed before its trap never started the command:
        // start it again [D:cleanup-sigign]
        let rec startOnce (tries: int) =
            let p =
                try
                    Process.Start psi
                with :? System.ComponentModel.Win32Exception as e ->
                    // a start that failed for its directory names the directory
                    // [D:cwd-start-failure]
                    match cwdRefusal psi.WorkingDirectory with
                    | Some m -> failwith $"cannot start {Weir.Types.quoteData prog}: {m}"
                    | None -> failwith (startFailureMessage prog args (List.append ambient env) e.NativeErrorCode)

            if viaShim && tries < 5 && not (Session.CleanupShim.passedTrap p) then
                p.Dispose()
                startOnce (tries + 1)
            else
                p

        let p = startOnce 0

        if afterSignal then
            startedAfterSignal.Add(p, null)

        if afterStop then
            startedAfterStop.Add(p, null)

        // a racing arm's children join its group [D:seq-pfirst] — a no-op
        // outside pfirst, and the scoped child owes it too: the spill path
        // reached the exit-hook backstop without ever joining the group
        Session.registerChild p

        // every live child is the signal handler's to tree-kill
        // [D:signal-main-unwind]: a pid-targeted SIGTERM (timeout, docker
        // stop, a CI cancel) reaches weir alone, and an unregistered
        // foreground child outlived it, reparented to init. Deregistered at
        // its exit; the check after subscribing covers an exit that raced it.
        let pid = p.Id
        Session.registerForeground p
        p.Exited.Add(fun _ -> Session.deregisterProcAt pid p)
        p.EnableRaisingEvents <- true

        if p.HasExited then
            Session.deregisterProcAt pid p

        p)

let private spawn
    (redirectOut: bool)
    (redirectErr: bool)
    (redirectIn: bool)
    (cwdO: string option)
    (ambientO: (string * string) list option)
    (prog: string)
    (args: string list)
    (env: (string * string) list)
    : Process =
    spawnWith null null redirectOut redirectErr redirectIn cwdO ambientO prog args env

// a pipe's reader or writer on its own thread, never the pool's: blocked
// on a child that never writes (a race's loser), it holds no pool thread
// a winner's reader waits for [D:pipe-threads]. The thread joins the
// flow's node, as Task.Run's work would. A thread the OS refuses is a weir
// error naming the limit
let private offPool (what: string) (f: unit -> 'a) : System.Threading.Tasks.Task<'a> =
    let done' =
        System.Threading.Tasks.TaskCompletionSource<'a>(
            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
        )

    let t =
        System.Threading.Thread(
            (fun () ->
                try
                    done'.SetResult(f ())
                with ex ->
                    done'.SetException ex),
            IsBackground = true
        )

    Session.startThread what t
    done'.Task

// the one starter: the shared spawn plus the stdin writer, which pulls
// the input seq lazily as the pipe accepts (laziness reaches inputs too).
// The second result rethrows the PRODUCER's raise (or exit) on the
// calling thread: only a failed write — the child closed its stdin, as
// `head -1` does — is the pipe's business and stays silent. Call it
// once the child has exited: the fault is recorded before stdin closes,
// so the child's EOF orders after it, and nothing waits on a producer
// that is still blocked.
// the stdin feed on a flow: PIPE_BUF-sized writes, each after the poller
// says the pipe has room, so no write waits
let private feedSuspended
    (p: Process)
    (fd: int)
    (lines: seq<string>)
    (fault: exn ref)
    : System.Threading.Tasks.Task<bool> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        try
            try
                let dst = p.StandardInput.BaseStream
                let enc = p.StandardInput.Encoding
                let chunk = if System.OperatingSystem.IsLinux() then 4096 else 512
                use e = lines.GetEnumerator()
                let mutable go = true

                while go do
                    let more =
                        try
                            e.MoveNext()
                        with ex ->
                            System.Threading.Volatile.Write(&fault.contents, ex)
                            false

                    if more then
                        try
                            // a child's stdin is data: LF on every platform
                            // [D:lf-output]
                            let bytes = enc.GetBytes(e.Current + "\n")
                            let mutable off = 0

                            while off < bytes.Length do
                                System.Runtime.CompilerServices.AsyncHelpers.Await(Session.pipeWritable fd)
                                let k = min chunk (bytes.Length - off)
                                dst.Write(bytes, off, k)
                                off <- off + k
                        with _ ->
                            go <- false
                    else
                        go <- false
            with _ ->
                ()
        finally
            try
                p.StandardInput.Close()
            with _ ->
                ()

        true
    )

let private startWith
    (outH: Microsoft.Win32.SafeHandles.SafeFileHandle)
    (redirectOut: bool)
    (redirectErr: bool)
    (s: Spec)
    : Process * (unit -> unit) =
    let p =
        spawnWith null outH redirectOut redirectErr s.Input.IsSome s.Cwd s.Ambient s.Prog s.Args s.Env

    let fault = ref (null: exn)

    let fd =
        if
            obj.ReferenceEquals(System.Threading.Tasks.TaskScheduler.Current, Session.armScheduler)
            && s.Input.IsSome
        then
            Session.pipeFd p.StandardInput.BaseStream
        else
            -1

    match s.Input with
    // on a flow the feed waits on the pipe, not on a thread [D:async-flows]
    // — a flow of its own: the producer's pulls must not hold the starter,
    // which is about to read what the child writes [D:value-headed-pipe]
    | Some lines when fd >= 0 -> Session.startFlow (fun () -> feedSuspended p fd lines fault) |> ignore
    | Some lines ->
        try
            offPool "a command's stdin feed" (fun () ->
                try
                    try
                        // a child's stdin is data: LF on every platform
                        // [D:lf-output] — WriteLine's Environment.NewLine
                        // fed \r\n into child hashes on Windows
                        p.StandardInput.NewLine <- "\n"
                        use e = lines.GetEnumerator()
                        let mutable go = true

                        while go do
                            let more =
                                try
                                    e.MoveNext()
                                with ex ->
                                    System.Threading.Volatile.Write(&fault.contents, ex)
                                    false

                            if more then
                                try
                                    p.StandardInput.WriteLine e.Current
                                with _ ->
                                    go <- false
                            else
                                go <- false
                    with _ ->
                        ()
                finally
                    try
                        p.StandardInput.Close()
                    with _ ->
                        ())
            |> ignore
        with _ ->
            Session.killTree p
            reraise ()
    | None -> ()

    let rethrowFault () =
        match System.Threading.Volatile.Read &fault.contents with
        | null -> ()
        | ex -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex).Throw()

    p, rethrowFault

let private start (redirectOut: bool) (redirectErr: bool) (s: Spec) : Process * (unit -> unit) =
    startWith null redirectOut redirectErr s

// pipe reads a cut stops [D:pfirst-join] [D:scope-tree]: the reader is
// over the child's stream wrapped by Session.cutStream, so the cut is
// checked per fill, never per line
let private readLine (r: System.IO.StreamReader) : string = r.ReadLine()

let private readChars (r: System.IO.StreamReader) (buf: char[]) : int = r.Read(buf, 0, buf.Length)

let private readBytes (s: System.IO.Stream) (buf: byte[]) (off: int) (len: int) : int = s.Read(buf, off, len)

// tree-kill then reap — the lifecycle tail shared by the streaming
// consumers (complete disposes without killing: it has already read
// both pipes to the end, unless a cut stopped the reads)
let private reap (p: Process) =
    // settled before any exit [D:kill-settle]
    Session.killTree p

    try
        p.WaitForExit()
    with _ ->
        ()

/// a command's nonzero exit as a typed failure [D:repl-cmd-fail]: the
/// REPL catches this specifically to render a bare command statement's
/// failure as a quiet exit-code status (there is no `$?`, so the code
/// must show), while a script — or a value/reifier position — keeps
/// the loud raise. The Message is byte-identical to the old failwith,
/// so every existing catcher (the script runner, the top-level guard,
/// `orFail`'s siblings) renders exactly as before.
type CommandFailure(code: int, signalNote: string, shown: string) =
    inherit exn($"command failed with exit code {code}{signalNote}: {Weir.Types.quoteData shown}")
    member _.Code = code
    member _.SignalNote = signalNote
    member _.Shown = shown
    /// raised outside a cleanup, where weir's signal arriving first would
    /// have made the death the teardown's [D:settle-pending]
    member val SignalMayOwn = false with get, set
    /// a command started before the stop request that failed once it was
    /// set: the stop, not an error — `repeat` ends on it
    /// [D:stop-caused-failure]
    member val StopCaused = false with get, set

/// a script's fatal error that is a signal's after all: a command outside
/// a cleanup that died 129-143 took a signal weir's own reached later —
/// Some of the teardown's code, so the script dies by it with no message
/// [D:settle-pending]
let fatalTeardown (ex: exn) : int option =
    match ex with
    | :? CommandFailure as cf when cf.SignalMayOwn ->
        match Session.settleFatal cf.Code with
        | 0 -> None
        | c -> Some c
    | _ -> None

let private raiseFailure (s: Spec) (stopCaused: bool) (code: int) : unit =
    let shown = shownOf s

    let signalNote =
        // 128+N = terminated by signal N; name the common ones so a
        // cancelled fzf reads as a cancel, not a mystery number
        match code with
        | 130 -> " (SIGINT — interrupted/cancelled)"
        | 143 -> " (SIGTERM — terminated)"
        | 137 -> " (SIGKILL — killed)"
        | c when c > 128 && c < 165 -> $" (signal {c - 128})"
        | _ -> ""

    raise (CommandFailure(code, signalNote, shown, SignalMayOwn = not (Session.inCleanup ()), StopCaused = stopCaused))

// `statement`: the command's output is unused (a statement relays or
// inherits it), so a death the cleanup pass covers truncates no value
let private raiseNonzero (statement: bool) (p: Process) (s: Spec) (code: int) : unit =
    // a child killed by a teardown is the teardown's, not a failure
    // [D:signal-main-unwind] — on an arm too, which the teardown cuts
    // [D:teardown-kill-not-failure]; a terminal ^C's death likewise
    // [D:sigint-terminal-group]
    Session.settleInterrupt code
    Session.checkTeardown ()
    Session.checkCancelled ()

    // a REPL ^C's death is the interrupt, inside a scope's body too
    // [D:repl-interrupt]
    if code = 130 then
        Session.settleReplInterrupt code |> ignore
        Session.checkInterrupted ()

    // a cleanup's statement command the teardown's own signal killed (a
    // group-directed TERM/HUP) is the signal's: the cleanup runs on whole
    // [D:cleanup-group-signal]
    let running =
        let mutable o = null
        not (startedAfterSignal.TryGetValue(p, &o))

    // a command running when the stop was requested, failing once it is
    // set (the terminal's ^C reached it too): the stop's
    // [D:stop-caused-failure]
    let stopCaused =
        Session.stopRequested ()
        && (let mutable o = null in not (startedAfterStop.TryGetValue(p, &o)))

    if not (Session.cleanupKilledByTeardown statement running code) then
        raiseFailure s stopCaused code

// ---- the consumers (the output axis) -------------------------------

// stdout as a lazy line seq; raise-at-force on nonzero; stderr inherits
let private linesOfWith (statement: bool) (s: Spec) : seq<string> =
    seq {
        let p, producerFault = start true false s
        use _ = p

        try
            let out = Session.cutReader p p.StandardOutput
            let mutable line = readLine out

            while line <> null do
                yield line
                line <- readLine out

            p.WaitForExit()
            producerFault ()

            if p.ExitCode <> 0 then
                raiseNonzero statement p s p.ExitCode
        finally
            reap p
    }

let linesOf (s: Spec) : seq<string> = linesOfWith false s

/// a statement command's lines (`cmd` armed as `cmd |print`): its output
/// is relayed, never a value [D:cleanup-group-signal]
let statementLinesOf (s: Spec) : seq<string> = linesOfWith true s

// the chunk-level relay [D:stream-echo]: onText receives content the
// moment it arrives — partials included, so an interactive prompt shows
// before its newline — and onBreak marks each terminator (\n, \r,
// \r\n: exactly ReadLine's split, so the segment stream is linesOf's
// lines with immediacy). Raises nonzero like every forced spawn.
let streamSegmentsOf (s: Spec) (onText: string -> unit) (onBreak: unit -> unit) : unit =
    let p, producerFault = start true false s
    use _ = p

    try
        let out = Session.cutReader p p.StandardOutput
        let buf = Array.zeroCreate<char> 4096
        let seg = System.Text.StringBuilder()

        let flushSeg () =
            if seg.Length > 0 then
                onText (seg.ToString())
                seg.Clear() |> ignore

        let mutable pendingCR = false
        let mutable n = readChars out buf

        while n > 0 do
            for i in 0 .. n - 1 do
                let c = buf[i]

                if c = '\r' then
                    flushSeg ()
                    onBreak ()
                    pendingCR <- true
                elif c = '\n' then
                    if pendingCR then
                        pendingCR <- false
                    else
                        flushSeg ()
                        onBreak ()
                else
                    pendingCR <- false
                    seg.Append c |> ignore

            flushSeg ()
            n <- readChars out buf

        p.WaitForExit()
        producerFault ()

        if p.ExitCode <> 0 then
            raiseNonzero true p s p.ExitCode
    finally
        reap p

// colour from the child [D:colour-inherit]: a bare statement command
// at a tty spawns with stdout inherited — the child sees the terminal
// (isatty true, colour on) and weir never holds the bytes, so the
// relay's guard/threshold do not apply (bash's posture: the child
// chose its bytes for a terminal it can see). Stderr was always
// inherited on this path; the raise contract is every forced spawn's.
let runInherited (s: Spec) : unit =
    let p, producerFault = start false false s
    use _ = p

    try
        p.WaitForExit()
        producerFault ()

        if p.ExitCode <> 0 then
            raiseNonzero true p s p.ExitCode
    finally
        reap p

// ---- the suspended consumers [D:async-flows] ----------------------------
// each is its blocking twin above with the waits awaited: the exit through
// Session.processExit, a pipe through the poller (Session.pipesReady) and
// then the same cut-checked fill. Spawn, registration, the nonzero raise
// and the reap are the shared code
let runInheritedSuspended (s: Spec) : System.Threading.Tasks.Task<bool> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let p, producerFault = start false false s
        use _ = p

        try
            System.Runtime.CompilerServices.AsyncHelpers.Await(Session.processExit p)
            p.WaitForExit()
            producerFault ()

            if p.ExitCode <> 0 then
                raiseNonzero true p s p.ExitCode
        finally
            reap p

        true
    )

// a child's bytes as StreamReader.ReadLine's lines, fed a fill at a time —
// a reader cannot be suspended mid-line. The same contract: the BOM switch,
// and \n, \r and \r\n each ending a line
type private LineFeed(fallback: System.Text.Encoding) =
    let head = ResizeArray<byte>()
    let seg = System.Text.StringBuilder()
    let mutable decoder: System.Text.Decoder = null
    let mutable chars: char[] = null
    let mutable pendingCR = false

    let split (n: int) (lines: ResizeArray<string>) =
        let mutable i = 0

        while i < n do
            let k =
                System.MemoryExtensions.IndexOfAny(System.ReadOnlySpan<char>(chars, i, n - i), '\r', '\n')

            if k < 0 then
                seg.Append(chars, i, n - i) |> ignore
                pendingCR <- false
                i <- n
            else
                let c = chars[i + k]

                if k > 0 then
                    pendingCR <- false

                if c = '\n' && pendingCR then
                    pendingCR <- false
                else
                    if seg.Length = 0 then
                        lines.Add(System.String(chars, i, k))
                    else
                        seg.Append(chars, i, k) |> ignore
                        lines.Add(seg.ToString())
                        seg.Clear() |> ignore

                    pendingCR <- (c = '\r')

                i <- i + k + 1

    let decode (bytes: byte[]) (off: int) (n: int) (flush: bool) (lines: ResizeArray<string>) =
        let need = n + 16

        if isNull chars || chars.Length < need then
            chars <- Array.zeroCreate<char> need

        split (decoder.GetChars(bytes, off, n, chars, 0, flush)) lines

    let choose (lines: ResizeArray<string>) =
        let b = head.ToArray()
        let at (i: int) (v: byte) = b.Length > i && b[i] = v

        let enc, skip =
            if at 0 0xFEuy && at 1 0xFFuy then
                (System.Text.UnicodeEncoding(true, true) :> System.Text.Encoding), 2
            elif at 0 0xFFuy && at 1 0xFEuy then
                if at 2 0uy && at 3 0uy then
                    (System.Text.UTF32Encoding(false, true) :> System.Text.Encoding), 4
                else
                    (System.Text.UnicodeEncoding(false, true) :> System.Text.Encoding), 2
            elif at 0 0xEFuy && at 1 0xBBuy && at 2 0xBFuy then
                (System.Text.UTF8Encoding(true) :> System.Text.Encoding), 3
            elif at 0 0uy && at 1 0uy && at 2 0xFEuy && at 3 0xFFuy then
                (System.Text.UTF32Encoding(true, true) :> System.Text.Encoding), 4
            else
                fallback, 0

        decoder <- enc.GetDecoder()
        decode b skip (b.Length - skip) false lines

    member _.Push(bytes: byte[], n: int, lines: ResizeArray<string>) : unit =
        if isNull decoder then
            for i in 0 .. n - 1 do
                head.Add bytes[i]

            // decide as soon as the bytes cannot grow into a longer mark:
            // a short first line (`ok`) must not wait for a fourth byte
            // that an idle child never sends [D:async-seq]
            if not (Session.markUndecided (fun i -> head[i]) head.Count) then
                choose lines
        else
            decode bytes 0 n false lines

    member _.Finish(lines: ResizeArray<string>) : unit =
        if isNull decoder then
            choose lines

        decode Array.empty 0 0 true lines

        if seg.Length > 0 then
            lines.Add(seg.ToString())
            seg.Clear() |> ignore

let statementRelaySuspended (s: Spec) (emit: seq<string> -> unit) : System.Threading.Tasks.Task<bool> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let p, producerFault = start true false s
        use _ = p
        // pooled: a buffer per command is the arm's whole allocation rate
        let buf = System.Buffers.ArrayPool<byte>.Shared.Rent 65536

        try
            let out = Session.cutStream p p.StandardOutput.BaseStream
            let streams = [| out |]
            let feed = LineFeed p.StandardOutput.CurrentEncoding
            let lines = ResizeArray<string>()
            let mutable go = true

            while go do
                System.Runtime.CompilerServices.AsyncHelpers.Await(Session.pipesReady streams)
                let n = readBytes out buf 0 buf.Length

                if n > 0 then
                    feed.Push(buf, n, lines)
                else
                    feed.Finish lines
                    go <- false

                if lines.Count > 0 then
                    emit (lines.ToArray())
                    lines.Clear()

            System.Runtime.CompilerServices.AsyncHelpers.Await(Session.processExit p)
            p.WaitForExit()
            producerFault ()

            if p.ExitCode <> 0 then
                raiseNonzero true p s p.ExitCode
        finally
            System.Buffers.ArrayPool<byte>.Shared.Return buf
            reap p

        true
    )

// process replacement [D:exec] — execvp, not spawn: the current weir
// image is replaced by the command and keeps its pid, so as a container
// entrypoint (PID 1) the app receives signals directly, with no weir
// layer to forward or reap. Does not return on POSIX success. Windows
// has no execve (CreateProcess only), so it spawns the child in the
// foreground, waits, and returns the exit code for the caller to exit
// with — the same observable end (weir gone, the app's status is the
// script's) minus the pid handoff. The env overlay and cwd land on
// this process first, so the replaced image inherits them; execvp
// searches PATH for a bare name.
[<System.Runtime.InteropServices.DllImport("libc",
                                           SetLastError = true,
                                           CharSet = System.Runtime.InteropServices.CharSet.Ansi)>]
extern int private execvp(string file, string[] argv)

// execvp reads the C `environ`, which .NET's SetEnvironmentVariable
// does not sync to on Unix [D:exec] — the env overlay must land via
// libc setenv (overwrite = 1) for the replacement image to inherit it.
[<System.Runtime.InteropServices.DllImport("libc",
                                           SetLastError = true,
                                           CharSet = System.Runtime.InteropServices.CharSet.Ansi)>]
extern int private setenv(string name, string value, int overwrite)

[<System.Runtime.InteropServices.DllImport("libc",
                                           SetLastError = true,
                                           CharSet = System.Runtime.InteropServices.CharSet.Ansi)>]
extern int private unsetenv(string name)

let exec (s: Spec) : unit =
    // runtime plan refusal [D:plan-proc-runtime-guard]: process
    // replacement must obey the guard `spawn` enforces — POSIX execvp
    // does not funnel through `spawn`, so an indirect `exec` inside a
    // `plan` block (a helper that invokes it) would otherwise run and
    // replace the image instead of being refused. Applied here
    // directly, with the same message spawn raises.
    if Session.planGuardActive () then
        failwith
            $"'{s.Prog}' runs a command, and commands are refused inside 'plan' — a spawned binary reads and writes opaquely, so its effects cannot be captured; plan covers weir-native mutation only (File/Dir/Http)"

    importRefusal s.Prog

    // a run that traces is told the replacing command too [D:command-trace]
    match Session.currentRunHooks () with
    | null -> ()
    | hooks ->
        match hooks.OnSpawn with
        | null -> ()
        | told -> told.Invoke(s.Prog, s.Args)

    // the runtime backstop of the check's refusal [D:exec-scope-transitive]:
    // a helper reached through a value or an import execs while a scope's
    // teardown or a sibling arm is still owed
    Session.execScopeRefusal () |> Option.iter failwith

    // the same boundary spawn enforces [D:spawn-nul-funnel]
    nulRefusal "the command program name" s.Prog

    if s.Prog = "" then
        failwith "the command program name is empty — nothing to run"

    for a in s.Args do
        nulRefusal "a command argument" a

    let isWindows = System.OperatingSystem.IsWindows()

    let pairs = spawnPairs s.Ambient s.Env

    for k, v in pairs do
        nulRefusal $"the env key '{k}'" k
        nulRefusal $"the env value for '{k}'" v

    // a failed exec leaves the session as it found it [D:exec-failure-restores]:
    // the overlay and cwd land on this process only for the image that
    // replaces it — a refused start must not leak them into the rest of
    // the script (an env prefix applies to that one command)
    let savedEnv =
        pairs
        |> List.map fst
        |> List.distinct
        |> List.map (fun k -> k, System.Environment.GetEnvironmentVariable k)

    let savedCwd = System.IO.Directory.GetCurrentDirectory()

    let restore () =
        for k, old in savedEnv do
            System.Environment.SetEnvironmentVariable(k, old)

            if not isWindows then
                match old with
                | null -> unsetenv k |> ignore
                | o -> setenv (k, o, 1) |> ignore

        try
            System.IO.Directory.SetCurrentDirectory savedCwd
        with _ ->
            ()

    try
        for k, v in pairs do
            System.Environment.SetEnvironmentVariable(k, v)
            // POSIX execvp reads the C environ, not .NET's managed copy —
            // setenv so the replacement inherits the overlay; Windows spawns
            // (CreateProcess inherits the process env block set above)
            if not isWindows then
                setenv (k, v, 1) |> ignore

        // the cwd the spawn path gives a child (Session.Cwd — `cd`, `within
        // cd`) lands on THIS process before execve, so the image inherits it [D:exec]
        let wd = s.Cwd |> Option.defaultWith Session.Cwd

        if System.IO.Directory.Exists wd then
            System.IO.Directory.SetCurrentDirectory wd
        else
            failwith $"the working directory no longer exists: {Weir.Types.quoteData wd}"

        if isWindows then
            // no execve: run foreground, then hard-exit with the child's
            // code (no scope unwind — exec discards the image, matching
            // POSIX)
            let p, _ = start false false s
            p.WaitForExit()
            let code = p.ExitCode
            reap p
            System.Environment.Exit code
        else
            // argv[0] is the program name by convention; the array is
            // NULL-terminated (the null element marshals to a NULL pointer)
            let argv = Array.append (List.toArray (s.Prog :: s.Args)) [| null |]
            execvp (s.Prog, argv) |> ignore
            // execvp returns only on failure — success replaced the image
            let errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError()
            failwith (startFailureMessage s.Prog s.Args pairs errno)
    with _ ->
        restore ()
        reraise ()

// stdout relayed to the console as it arrives; the code as the result
// [D:exit-reifiers]: output goes to the human, the code is the meaning
let streamCodeOf (s: Spec) : int =
    let p, producerFault = start true false s
    use _ = p

    try
        let out = Session.cutReader p p.StandardOutput
        let mutable line = readLine out

        while line <> null do
            System.Console.Out.WriteLine line
            line <- readLine out

        p.WaitForExit()
        producerFault ()
        Session.settleReplInterrupt p.ExitCode
    finally
        reap p

// ---- capture representation [D:capture-buffer]: one byte buffer per
// stream + line offsets; stdout/stderr are lazy views decoding a
// string per pull. Same observable seq<string>, ~2x the text in RSS
// instead of ~18x (per-string object overhead + UTF-16 were the old
// cost). Offsets are int into one array — a single capture caps at
// the .NET ~2GB array bound, where the old representation met OOM at
// a fraction of that text anyway. The view holds the buffer alive
// while referenced (the same data the old lists held).

let private utf8 = System.Text.Encoding.UTF8

// fixed-size segments are the storage — no doubling, no final
// assembly copy, so peak touched pages ≈ the text itself (a growable
// array's doubling+trim touched ~3x and MaxRSS keeps LOH pages)
let private segBits = 22 // 4MB
let private segSize = 1 <<< segBits
let private segMask = segSize - 1

type private Segments = {
    Segs: byte[][]
    Total: int
} with

    member this.At(g: int) : byte = this.Segs[g >>> segBits][g &&& segMask]

// the single-capture cap [D:capture-cap-error]: offsets are int into
// one logical array, so a capture holds less than 2 GiB. Reaching it is
// a weir error naming the cap and the command — never a wrapped total
// that reads back as empty or truncated output
let captureCap = 1L <<< 31

exception private CaptureCapReached

// one stream's capture as it fills; `keep = false` drains without
// holding (a reifier that discards the output owes no cap)
type private SegmentsBuilder(cap: int64, keep: bool) =
    let segs = ResizeArray<byte[]>()
    let mutable seg = Array.zeroCreate<byte>(if keep then segSize else 65536)
    let mutable fill = 0

    /// one read into the buffer; 0 at EOF
    member _.Fill(stream: System.IO.Stream) : int =
        if not keep then
            readBytes stream seg 0 seg.Length
        else
            let n = readBytes stream seg fill (segSize - fill)
            fill <- fill + n

            if int64 segs.Count * int64 segSize + int64 fill >= cap then
                raise CaptureCapReached

            if fill = segSize then
                segs.Add seg
                seg <- Array.zeroCreate segSize
                fill <- 0

            n

    member _.Done() : Segments =
        let total = segs.Count * segSize + fill

        if fill > 0 || segs.Count = 0 then
            // the tail segment, trimmed exact (small)
            System.Array.Resize(&seg, fill)
            segs.Add seg

        { Segs = segs.ToArray(); Total = total }

let private readAllBytes (cap: int64) (keep: bool) (stream: System.IO.Stream) : Segments =
    let b = SegmentsBuilder(cap, keep)

    while b.Fill stream > 0 do
        ()

    b.Done()

// a child's output pipes read to EOF on the calling thread, poll(2)
// choosing the next fill [D:pipe-threads]: a `| complete` costs its arm
// no second thread, and a loser blocked on its child holds no thread but
// its own. Windows reads every pipe after the first on a thread of its own
let private readAllPipes (cap: int64) (keep: bool) (streams: System.IO.Stream[]) : Segments[] =
    if Session.pollablePipes streams then
        let builders = streams |> Array.map (fun _ -> SegmentsBuilder(cap, keep))
        let live = Array.copy streams
        let ready = Array.zeroCreate<bool> streams.Length
        let mutable open' = streams.Length

        while open' > 0 do
            Session.waitPipes live ready

            for i in 0 .. live.Length - 1 do
                if ready[i] && builders[i].Fill live[i] = 0 then
                    live[i] <- null
                    open' <- open' - 1

        builders |> Array.map (fun b -> b.Done())
    else
        let rest =
            streams[1..]
            |> Array.map (fun s -> offPool "a command's output reader" (fun () -> readAllBytes cap keep s))

        let first = readAllBytes cap keep streams[0]
        Array.append [| first |] (rest |> Array.map Session.cutJoin)

// StreamReader's BOM detection is part of today's pinned contract: a
// UTF-16/32 BOM switches decoding. Those captures take the fallback
// (a real StreamReader over the bytes — byte-for-byte the old
// behavior); everything else takes the per-line fast path.
let private nonUtf8Bom (b: Segments) =
    let len = b.Total

    (len >= 2 && b.At 0 = 0xFFuy && b.At 1 = 0xFEuy)
    || (len >= 2 && b.At 0 = 0xFEuy && b.At 1 = 0xFFuy)
    || (len >= 4 && b.At 0 = 0uy && b.At 1 = 0uy && b.At 2 = 0xFEuy && b.At 3 = 0xFFuy)

let private utf8BomSkip (b: Segments) =
    if b.Total >= 3 && b.At 0 = 0xEFuy && b.At 1 = 0xBBuy && b.At 2 = 0xBFuy then
        3
    else
        0

// the rare-path reader (encoding-switch captures are tiny in practice)
let private readerOver (b: Segments) =
    let all = Array.zeroCreate<byte> b.Total
    let mutable off = 0

    for seg in b.Segs do
        System.Array.Copy(seg, 0, all, off, seg.Length)
        off <- off + seg.Length

    new System.IO.StreamReader(new System.IO.MemoryStream(all), utf8, true)

// decode one line: within a segment it is a zero-copy GetString; the
// rare boundary-crossing line assembles a small temp first. Newline
// bytes are hard UTF-8 sequence boundaries, so per-line decoding with
// the default replacement fallback matches the streaming decoder.
let private decodeAt (b: Segments) (start: int) (len: int) : string =
    if len = 0 then
        ""
    else
        let si = start >>> segBits

        if (start + len - 1) >>> segBits = si then
            utf8.GetString(b.Segs[si], start &&& segMask, len)
        else
            let tmp = Array.zeroCreate<byte> len

            for k in 0 .. len - 1 do
                tmp[k] <- b.At(start + k)

            utf8.GetString tmp

// two passes over the bytes: count lines, then fill exact (start,len)
// arrays — no growable-array churn, the offsets cost is 8B/line flat.
// isStdout selects the oracle-pinned rule: stdout = ReadLine (\n,
// \r\n, lone \r; empties kept); stderr = \n-only split, empties
// dropped, \r retained.
let private scanLines (b: Segments) (isStdout: bool) : int[] * int[] =
    let len = b.Total
    let start0 = utf8BomSkip b

    let pass (fill: bool) (starts: int[]) (lens: int[]) : int =
        let mutable count = 0
        let mutable i = start0
        let mutable ls = start0

        let add (s: int) (l: int) =
            if isStdout || l > 0 then
                if fill then
                    starts[count] <- s
                    lens[count] <- l

                count <- count + 1

        while i < len do
            let c = b.At i

            if c = 10uy then
                add ls (i - ls)
                i <- i + 1
                ls <- i
            elif c = 13uy && isStdout then
                add ls (i - ls)
                i <- if i + 1 < len && b.At(i + 1) = 10uy then i + 2 else i + 1
                ls <- i
            else
                i <- i + 1

        if ls < len then
            add ls (len - ls)

        count

    let n = pass false Array.empty Array.empty
    let starts = Array.zeroCreate<int> n
    let lens = Array.zeroCreate<int> n
    pass true starts lens |> ignore
    starts, lens

let private linesView (b: Segments) (isStdout: bool) : seq<string> =
    if nonUtf8Bom b then
        // byte-for-byte the old StreamReader behavior, eagerly (rare)
        use r = readerOver b

        if isStdout then
            let acc = ResizeArray<string>()
            let mutable line = r.ReadLine()

            while line <> null do
                acc.Add line
                line <- r.ReadLine()

            acc :> seq<string>
        else
            r.ReadToEnd().Split('\n') |> Array.filter (fun l -> l <> "") :> seq<string>
    else
        let starts, lens = scanLines b isStdout

        seq {
            for i in 0 .. starts.Length - 1 do
                yield decodeAt b starts[i] lens[i]
        }

// the cap's refusal in the script author's words [D:capture-cap-error]:
// the cap, the command, and the ways out that hold no capture
let captureCapMessage (cap: int64) (shown: string) : string =
    $"the output of '{shown}' reached the {Weir.Types.formatSize cap} single-capture cap — a capture holds the whole output in memory; stream it instead: run the command bare, iterate its lines (`cmd |> Seq.iter …`), or write them to a file (`cmd |> File.write path`) and read back what you need"

let private capReached (e: exn) =
    match e with
    | CaptureCapReached -> true
    | :? System.AggregateException as ae ->
        ae.InnerExceptions
        |> Seq.exists (function
            | CaptureCapReached -> true
            | _ -> false)
    | _ -> false

let private capRefusal (cap: int64) (shown: string) (f: unit -> 'a) : 'a =
    try
        f ()
    with e when capReached e ->
        failwith (captureCapMessage cap shown)

/// both pipes captured to completion under `cap`; `keep = false` drains
/// them unheld (the code-only reifiers)
let private completedRaw (cap: int64) (keep: bool) (s: Spec) : int * seq<string> * seq<string> =
    let p, producerFault = start true true s
    use _ = p

    let outBytes, errBytes =
        try
            let read =
                readAllPipes cap keep [|
                    Session.cutStream p p.StandardOutput.BaseStream
                    Session.cutStream p p.StandardError.BaseStream
                |]

            read[0], read[1]
        with _ ->
            // a cut stopped the reads before EOF: the tree dies before the
            // dispose, or the cut's own kill finds the Process disposed and
            // misses it (a Windows read wakes on the token at once)
            // [D:scope-tree]
            Session.killTree p
            reraise ()

    p.WaitForExit()
    producerFault ()
    Session.settleReplInterrupt p.ExitCode, linesView outBytes true, linesView errBytes false

let private readAllPipesSuspended
    (cap: int64)
    (keep: bool)
    (streams: System.IO.Stream[])
    : System.Threading.Tasks.Task<Segments[]> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let builders = streams |> Array.map (fun _ -> SegmentsBuilder(cap, keep))
        let live = Array.copy streams
        let ready = Array.zeroCreate<bool> streams.Length
        let mutable open' = streams.Length

        while open' > 0 do
            System.Runtime.CompilerServices.AsyncHelpers.Await(Session.pipesReady live)
            Session.waitPipes live ready

            for i in 0 .. live.Length - 1 do
                if ready[i] && builders[i].Fill live[i] = 0 then
                    live[i] <- null
                    open' <- open' - 1

        builders |> Array.map (fun b -> b.Done())
    )

let completedCappedSuspended
    (cap: int64)
    (keep: bool)
    (s: Spec)
    : System.Threading.Tasks.Task<int * seq<string> * seq<string>> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        try
            let p, producerFault = start true true s
            use _ = p

            let read =
                try
                    let r =
                        System.Runtime.CompilerServices.AsyncHelpers.Await(
                            readAllPipesSuspended cap keep [|
                                Session.cutStream p p.StandardOutput.BaseStream
                                Session.cutStream p p.StandardError.BaseStream
                            |]
                        )

                    r
                with _ ->
                    Session.killTree p
                    reraise ()

            System.Runtime.CompilerServices.AsyncHelpers.Await(Session.processExit p)
            p.WaitForExit()
            producerFault ()
            Session.settleReplInterrupt p.ExitCode, linesView read[0] true, linesView read[1] false
        with e when capReached e ->
            failwith (captureCapMessage cap (shownOf s))
    )

let completedCapped (cap: int64) (keep: bool) (s: Spec) : int * seq<string> * seq<string> =
    capRefusal cap (shownOf s) (fun () -> completedRaw cap keep s)

// both pipes captured to completion; the record's raw material
let completedOf (s: Spec) : int * seq<string> * seq<string> = completedCapped captureCap true s

// ---- the byte chain [D:byte-pipes]: raw command→command hops -------
// A hop makes no value, so weir does not hold the bytes
// ([D:colour-inherit]'s own rationale, completed): stage stdout copies
// 1:1 into the next stage's stdin — no decode, no line split, no
// appended newline. Only the chain's ends are edges: the head may take
// a text stdin feed (Input on the first spec), the tail's stdout is
// read under the same line law as any single command.
// the result is true when the DOWNSTREAM stopped reading first: the
// failed write closes the upstream's stdout too, so the producer gets
// EPIPE/SIGPIPE as in a shell pipe instead of blocking on a full pipe
// [D:pipe-early-exit]
let private pumpBytes
    (src: System.IO.Stream)
    (dst: System.IO.Stream)
    (closeDst: unit -> unit)
    : System.Threading.Tasks.Task<bool> =
    offPool "a pipe between two commands" (fun () ->
        let mutable broken = false

        try
            try
                let buf = Array.zeroCreate<byte> 65536
                let mutable n = src.Read(buf, 0, buf.Length)

                while n > 0 do
                    try
                        dst.Write(buf, 0, n)
                        n <- src.Read(buf, 0, buf.Length)
                    with _ ->
                        broken <- true
                        n <- 0

                if not broken then
                    dst.Flush()
            with _ ->
                ()
        finally
            closeDst ()

            if broken then
                try
                    src.Close()
                with _ ->
                    ()

        broken)

// start every stage and wire the hops: the head owns the (optional) text
// stdin feed, every downstream stage's stdin is the raw pipe from its left
let private startChainPumped
    (tailH: Microsoft.Win32.SafeHandles.SafeFileHandle)
    (tailOut: bool)
    (allErr: bool)
    (specs: Spec list)
    =
    let lastIdx = specs.Length - 1

    let headFault = ref ignore

    let procs =
        specs
        |> List.mapi (fun i sp ->
            if i = 0 then
                let p, fault = start true allErr sp
                headFault.Value <- fault
                sp, p
            else
                sp,
                spawnWith
                    null
                    (if i = lastIdx then tailH else null)
                    (i < lastIdx || tailOut)
                    allErr
                    true
                    sp.Cwd
                    sp.Ambient
                    sp.Prog
                    sp.Args
                    sp.Env)

    let pumps =
        try
            procs
            |> List.pairwise
            |> List.map (fun ((_, a), (_, b)) ->
                pumpBytes a.StandardOutput.BaseStream b.StandardInput.BaseStream (fun () ->
                    try
                        b.StandardInput.Close()
                    with _ ->
                        ()))
        with _ ->
            for _, p in procs do
                Session.killTree p

            reraise ()

    procs, pumps, headFault.Value

// POSIX [D:pipe-direct]: stage N's stdout IS stage N+1's stdin — a kernel
// pipe weir holds neither end of once both are started
let private startChainDirect
    (tailH: Microsoft.Win32.SafeHandles.SafeFileHandle)
    (tailOut: bool)
    (allErr: bool)
    (specs: Spec list)
    =
    let lastIdx = specs.Length - 1
    let headFault = ref ignore
    let started = ResizeArray<Spec * Process>()
    let mutable fromLeft: Microsoft.Win32.SafeHandles.SafeFileHandle = null

    try
        specs
        |> List.iteri (fun i sp ->
            let mutable r: Microsoft.Win32.SafeHandles.SafeFileHandle = null
            let mutable w: Microsoft.Win32.SafeHandles.SafeFileHandle = null

            if i < lastIdx then
                Microsoft.Win32.SafeHandles.SafeFileHandle.CreateAnonymousPipe(&r, &w)

            try
                let p =
                    if i = 0 then
                        let p, fault = startWith w true allErr sp
                        headFault.Value <- fault
                        p
                    else
                        spawnWith
                            fromLeft
                            (if i = lastIdx then tailH else w)
                            (i < lastIdx || tailOut)
                            allErr
                            true
                            sp.Cwd
                            sp.Ambient
                            sp.Prog
                            sp.Args
                            sp.Env

                started.Add((sp, p))
            finally
                if not (isNull w) then
                    w.Dispose()

                if not (isNull fromLeft) then
                    fromLeft.Dispose()

                fromLeft <- r)
    with _ ->
        if not (isNull fromLeft) then
            fromLeft.Dispose()

        for _, p in started do
            Session.killTree p

        reraise ()

    List.ofSeq started, ([]: System.Threading.Tasks.Task<bool> list), headFault.Value

// `tailH`: the last stage's stdout, when it is a file's [D:into-file]
let private startChainTo
    (tailH: Microsoft.Win32.SafeHandles.SafeFileHandle)
    (tailOut: bool)
    (allErr: bool)
    (specs: Spec list)
    =
    if Session.pipesSuspend then
        startChainDirect tailH tailOut allErr specs
    else
        startChainPumped tailH tailOut allErr specs

let private startChain (tailOut: bool) (allErr: bool) (specs: Spec list) = startChainTo null tailOut allErr specs

// the chain's failure, after every stage exited: the LEFTMOST failing
// stage — where the fault began — except a stage told to stop: its
// downstream quit reading first, so its exit is the pipe closing, not a
// fault [D:pipe-early-exit]. Over direct pipes only SIGPIPE's 141 says
// so [D:pipe-direct]
let private chainFailure (procs: (Spec * Process) list) (pumps: System.Threading.Tasks.Task<bool> list) =
    procs
    |> List.mapi (fun i (sp, p: Process) -> i, sp, p, p.ExitCode)
    |> List.tryFind (fun (i, _, _, code) ->
        code <> 0
        && not (
            if pumps.IsEmpty then
                i < procs.Length - 1 && code = 141
            else
                i < pumps.Length && Session.cutJoin pumps[i]
        ))
    |> Option.map (fun (_, sp, p, code) -> sp, p, code)

let private chainLinesOfWith (statement: bool) (specs: Spec list) : seq<string> =
    match specs with
    | [] -> Seq.empty
    | [ one ] -> linesOfWith statement one
    | _ ->
        seq {
            let procs, pumps, producerFault = startChain true false specs

            try
                // the tail is the command→expression edge: same line law
                // as a single command
                let _, last = List.last procs
                let out = Session.cutReader last last.StandardOutput
                let mutable line = readLine out

                while line <> null do
                    yield line
                    line <- readLine out

                for _, p in procs do
                    p.WaitForExit()

                producerFault ()

                match chainFailure procs pumps with
                | Some(sp, p, code) -> raiseNonzero statement p sp code
                | None -> ()
            finally
                for _, p in procs do
                    reap p
        }

// a command's (or a chain's) lines for a flow [D:async-seq]: `linesOf`'s
// lifecycle — start at the first pull, the exit law at the end, reap on
// close or raise — with the wait on the poller. `raises = false` is the
// code reifiers' relay
[<AllowNullLiteral>]
type LinesPull(statement: bool, specs: Spec list, raises: bool) =
    let lines = ResizeArray<string>()
    let mutable buf: byte[] = System.Buffers.ArrayPool<byte>.Shared.Rent 65536
    let mutable procs: (Spec * Process) list = []
    let mutable pumps: System.Threading.Tasks.Task<bool> list = []
    let mutable producerFault: unit -> unit = ignore
    let mutable streams: System.IO.Stream[] = null
    let mutable feed: LineFeed = Unchecked.defaultof<LineFeed>
    let mutable pos = 0
    let mutable eof = false
    let mutable ended = false
    let mutable closed = false
    let mutable code = 0
    let mutable current: string = null

    member _.Current = current
    member _.Code = code

    member _.TryTake() : bool =
        if pos < lines.Count then
            current <- lines[pos]
            pos <- pos + 1
            true
        else
            false

    member this.Close() : unit =
        if not closed then
            closed <- true

            if not (isNull buf) then
                System.Buffers.ArrayPool<byte>.Shared.Return buf
                buf <- null

            for _, p in procs do
                try
                    reap p
                finally
                    p.Dispose()

    member this.NextAsync() : System.Threading.Tasks.Task<bool> =
        Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
            try
                if isNull streams && not closed then
                    match specs with
                    | [ one ] ->
                        let started, fault = start true false one
                        procs <- [ one, started ]
                        producerFault <- fault
                    | _ ->
                        let started, hops, fault = startChain true false specs
                        procs <- started
                        pumps <- hops
                        producerFault <- fault

                    let _, last = List.last procs
                    streams <- [| Session.cutStream last last.StandardOutput.BaseStream |]
                    feed <- LineFeed last.StandardOutput.CurrentEncoding

                if closed then
                    false
                else
                    while pos >= lines.Count && not eof do
                        lines.Clear()
                        pos <- 0
                        System.Runtime.CompilerServices.AsyncHelpers.Await(Session.pipesReady streams)
                        let n = readBytes streams[0] buf 0 buf.Length

                        if n > 0 then
                            feed.Push(buf, n, lines)
                        else
                            feed.Finish lines
                            eof <- true

                    if pos < lines.Count then
                        current <- lines[pos]
                        pos <- pos + 1
                        true
                    else
                        if not ended then
                            ended <- true
                            let mutable rest = procs

                            while not rest.IsEmpty do
                                let _, p = rest.Head
                                rest <- rest.Tail
                                System.Runtime.CompilerServices.AsyncHelpers.Await(Session.processExit p)
                                p.WaitForExit()

                            producerFault ()

                            match procs with
                            | [ one, p ] ->
                                code <- p.ExitCode

                                if raises && code <> 0 then
                                    raiseNonzero statement p one code
                            | _ ->
                                match chainFailure procs pumps with
                                | Some(sp, p, c) ->
                                    code <- c

                                    if raises then
                                        raiseNonzero statement p sp c
                                | None -> ()

                            this.Close()

                        false
            with _ ->
                this.Close()
                reraise ()
        )

let streamCodeSuspended (specs: Spec list) : System.Threading.Tasks.Task<int> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let pull = LinesPull(false, specs, false)

        try
            while (let more = System.Runtime.CompilerServices.AsyncHelpers.Await(pull.NextAsync())
                   more) do
                System.Console.Out.WriteLine pull.Current
        finally
            pull.Close()

        Session.settleReplInterrupt pull.Code
    )

let runChainInheritedSuspended (specs: Spec list) : System.Threading.Tasks.Task<bool> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let procs, pumps, producerFault = startChain false false specs

        try
            let mutable rest = procs

            while not rest.IsEmpty do
                let _, p = rest.Head
                rest <- rest.Tail
                System.Runtime.CompilerServices.AsyncHelpers.Await(Session.processExit p)
                p.WaitForExit()

            producerFault ()

            match chainFailure procs pumps with
            | Some(sp, p, code) -> raiseNonzero true p sp code
            | None -> ()
        finally
            for _, p in procs do
                reap p

        true
    )

let chainLinesOf (specs: Spec list) : seq<string> = chainLinesOfWith false specs

/// a statement chain's lines (armed as `chain |print`) [D:cleanup-group-signal]
let chainStatementLinesOf (specs: Spec list) : seq<string> = chainLinesOfWith true specs

// a reified chain's code [D:chain-reifiers]: the leftmost failing
// stage's, or 0
let private chainCode procs pumps =
    match chainFailure procs pumps with
    | Some(_, _, code) -> code
    | None -> 0

let private chainStreams (last: Process) (procs: (Spec * Process) list) : System.IO.Stream[] =
    Array.ofList (
        Session.cutStream last last.StandardOutput.BaseStream
        :: (procs |> List.map (fun (_, p) -> Session.cutStream p p.StandardError.BaseStream))
    )

let private chainErrLines (read: Segments[]) : seq<string> =
    let errLines =
        read[1..]
        |> List.ofArray
        |> List.collect (fun b -> linesView b false |> List.ofSeq)

    errLines :> seq<string>

// `chain | complete`: the tail's stdout, every stage's stderr in stage
// order, the chain's code [D:chain-reifiers]
let private chainCompletedRaw (cap: int64) (keep: bool) (specs: Spec list) : int * seq<string> * seq<string> =
    match specs with
    | [ one ] -> completedRaw cap keep one
    | _ ->
        let procs, pumps, producerFault = startChain true true specs

        try
            let _, last = List.last procs

            let read = readAllPipes cap keep (chainStreams last procs)

            let outBytes = read[0]

            for _, p in procs do
                p.WaitForExit()

            producerFault ()

            let errLines = chainErrLines read

            Session.settleReplInterrupt (chainCode procs pumps), linesView outBytes true, errLines
        finally
            for _, p in procs do
                reap p

let chainCompletedSuspended
    (keep: bool)
    (specs: Spec list)
    : System.Threading.Tasks.Task<int * seq<string> * seq<string>> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        try
            let procs, pumps, producerFault = startChain true true specs

            try
                let _, last = List.last procs

                let read =
                    System.Runtime.CompilerServices.AsyncHelpers.Await(
                        readAllPipesSuspended captureCap keep (chainStreams last procs)
                    )

                let outBytes = read[0]
                let mutable rest = procs

                while not rest.IsEmpty do
                    let _, p = rest.Head
                    rest <- rest.Tail
                    System.Runtime.CompilerServices.AsyncHelpers.Await(Session.processExit p)
                    p.WaitForExit()

                producerFault ()

                let errLines = chainErrLines read

                Session.settleReplInterrupt (chainCode procs pumps), linesView outBytes true, errLines
            finally
                for _, p in procs do
                    reap p
        with e when capReached e ->
            failwith (captureCapMessage captureCap (shownChain specs))
    )

let chainCompletedCapped (cap: int64) (keep: bool) (specs: Spec list) : int * seq<string> * seq<string> =
    capRefusal cap (shownChain specs) (fun () -> chainCompletedRaw cap keep specs)

let chainCompletedOf (specs: Spec list) : int * seq<string> * seq<string> =
    chainCompletedCapped captureCap true specs

/// a chain's code, every output drained unheld (`| succeeds`)
let chainCompletedCode (specs: Spec list) : int =
    let code, _, _ = chainCompletedCapped captureCap false specs
    code

// `chain | exitCode` / `| orFail` / `| succeeds`: the tail's stdout
// relayed as it arrives, the chain's code as the result
// [D:chain-reifiers]
let chainStreamCodeOf (specs: Spec list) : int =
    match specs with
    | [ one ] -> streamCodeOf one
    | _ ->
        let procs, pumps, producerFault = startChain true false specs

        try
            let _, last = List.last procs
            let out = Session.cutReader last last.StandardOutput
            let mutable line = readLine out

            while line <> null do
                System.Console.Out.WriteLine line
                line <- readLine out

            for _, p in procs do
                p.WaitForExit()

            producerFault ()

            Session.settleReplInterrupt (chainCode procs pumps)
        finally
            for _, p in procs do
                reap p

// the statement chain at a tty [D:armed-inherit]: the byte chain with
// the tail's stdout inherited, so the last stage sees the terminal
// (`git log | less` pages) — runInherited's chain-shaped twin. Hops stay
// raw pipes; the leftmost failing stage raises, as in chainLinesOf.
let runChainInherited (specs: Spec list) : unit =
    match specs with
    | [] -> ()
    | [ one ] -> runInherited one
    | _ ->
        let procs, pumps, producerFault = startChain false false specs

        try
            for _, p in procs do
                p.WaitForExit()

            producerFault ()

            match chainFailure procs pumps with
            | Some(sp, p, code) -> raiseNonzero true p sp code
            | None -> ()
        finally
            for _, p in procs do
                reap p

// `chain | bytes` [D:reify-bytes]: the tail's stdout exactly as written —
// no decode, no line law — held in memory under the capture cap
// [D:capture-buffer]. Stderr stays the terminal's; the leftmost failing
// stage raises, as in chainLinesOf
let chainBytesOf (specs: Spec list) : byte[] =
    let flat (b: Segments) : byte[] =
        let all = Array.concat b.Segs

        if all.Length > b.Total then
            Array.sub all 0 b.Total
        else
            all

    capRefusal captureCap (shownChain specs) (fun () ->
        match specs with
        | [] -> [||]
        | [ one ] ->
            let p, producerFault = start true false one
            use _ = p

            try
                let bytes =
                    try
                        readAllBytes captureCap true (Session.cutStream p p.StandardOutput.BaseStream)
                    with _ ->
                        Session.killTree p
                        reraise ()

                p.WaitForExit()
                producerFault ()

                if p.ExitCode <> 0 then
                    raiseNonzero false p one p.ExitCode

                flat bytes
            finally
                reap p
        | _ ->
            let procs, pumps, producerFault = startChain true false specs

            try
                let _, last = List.last procs

                let bytes =
                    try
                        readAllBytes captureCap true (Session.cutStream last last.StandardOutput.BaseStream)
                    with _ ->
                        for _, p in procs do
                            Session.killTree p

                        reraise ()

                for _, p in procs do
                    p.WaitForExit()

                producerFault ()

                match chainFailure procs pumps with
                | Some(sp, p, code) -> raiseNonzero false p sp code
                | None -> ()

                flat bytes
            finally
                for _, p in procs do
                    reap p)

// `chain | into path` [D:into-file]: the tail's stdout IS the open file,
// as a shell's `>` makes it — weir holds no byte of the output, so it is
// exact and unbounded. Hops stay raw pipes; the leftmost failing stage
// raises, as in runChainInherited. The caller owns the handle
let runChainTo (out: Microsoft.Win32.SafeHandles.SafeFileHandle) (specs: Spec list) : unit =
    match specs with
    | [] -> ()
    | [ one ] ->
        let p, producerFault = startWith out false false one
        use _ = p

        try
            p.WaitForExit()
            producerFault ()

            if p.ExitCode <> 0 then
                raiseNonzero true p one p.ExitCode
        finally
            reap p
    | _ ->
        let procs, pumps, producerFault = startChainTo out false false specs

        try
            for _, p in procs do
                p.WaitForExit()

            producerFault ()

            match chainFailure procs pumps with
            | Some(sp, p, code) -> raiseNonzero true p sp code
            | None -> ()
        finally
            for _, p in procs do
                reap p

// ---- the public wrappers (signatures unchanged) --------------------

let specOf (overlay: (string * string) list) (prog: string) (args: string list) : Spec = {
    Prog = prog
    Args = args
    Env = overlay
    Input = None
    Cwd = None
    Ambient = None
}

// Child-env overlay [D:child-env-overlay]: `lines` is the empty
// overlay, so cmd/cmdEnv share one path by construction.
let linesWith
    (overlay: (string * string) list)
    (prog: string)
    (args: string list)
    (input: seq<string> option)
    : seq<string> =
    linesOf {
        specOf overlay prog args with
            Input = input
    }

let lines (prog: string) (args: string list) (input: seq<string> option) : seq<string> = linesWith [] prog args input

let streamCode (overlay: (string * string) list) (prog: string) (args: string list) : int =
    streamCodeOf (specOf overlay prog args)

let completeWith
    (overlay: (string * string) list)
    (prog: string)
    (args: string list)
    (input: seq<string> option)
    : int * seq<string> * seq<string> =
    completedOf {
        specOf overlay prog args with
            Input = input
    }

let complete (prog: string) (args: string list) (input: seq<string> option) : int * seq<string> * seq<string> =
    completeWith [] prog args input

/// a command's code, its output drained unheld — `| succeeds` reads the
/// code alone, so it owes no capture cap [D:capture-cap-error]
let completeCode
    (overlay: (string * string) list)
    (prog: string)
    (args: string list)
    (input: seq<string> option)
    : int =
    let code, _, _ =
        completedCapped captureCap false {
            specOf overlay prog args with
                Input = input
        }

    code

let completeWithSuspended
    (overlay: (string * string) list)
    (prog: string)
    (args: string list)
    : System.Threading.Tasks.Task<int * seq<string> * seq<string>> =
    completedCappedSuspended captureCap true (specOf overlay prog args)

let completeCodeSuspended
    (overlay: (string * string) list)
    (prog: string)
    (args: string list)
    : System.Threading.Tasks.Task<int * seq<string> * seq<string>> =
    completedCappedSuspended captureCap false (specOf overlay prog args)

// a scoped background child [D:scoped-procs]: both streams spill to
// files (the parent's terminal never interleaves; Proc.tail and the
// poll-watch errors read them back), stdin closed — a child that reads
// gets EOF. Registered with the exit hook by the caller, which creates
// both files.
/// returns the process and a bounded drain: joining the pump threads
/// guarantees the spill holds the child's last output before a reader
/// composes an error from it — a fast-exiting child raced the pumps
/// and the died-at-startup message lost its cause [D:scoped-procs]
let startSpilled
    (overlay: (string * string) list)
    (prog: string)
    (args: string list)
    (outPath: string)
    (errPath: string)
    : Process * (unit -> unit) =
    let p = spawn true true true None None prog args overlay

    // stdin closed here, not through the writer task: a scoped child
    // that reads must see EOF at once, with no thread between
    p.StandardInput.Close()

    // per-chunk flush: the spill must be readable while the child runs
    // (tail during the scope) — CopyTo's big buffer would sit on lines
    let pump (src: System.IO.Stream) (path: string) =
        let t =
            System.Threading.Thread(fun () ->
                try
                    // the caller created the file, owner-only [D:private-temp];
                    // opened, never created, so a swept spill dir gains no
                    // entry [D:hard-exit]
                    let opts =
                        System.IO.FileStreamOptions(
                            Mode = System.IO.FileMode.Open,
                            Access = System.IO.FileAccess.Write,
                            Share = System.IO.FileShare.ReadWrite
                        )

                    use dst = new System.IO.FileStream(path, opts)

                    let buf = Array.zeroCreate 8192
                    let mutable n = src.Read(buf, 0, buf.Length)

                    while n > 0 do
                        dst.Write(buf, 0, n)
                        dst.Flush()
                        n <- src.Read(buf, 0, buf.Length)
                with _ ->
                    ())

        t.IsBackground <- true
        t.Start()
        t

    // cut as the flow that opened the scope is: after a cut the drain never
    // waits for the EOF of a pipe a descendant the kill missed still holds
    // [D:wait-after-cut]
    let tOut = pump (Session.cutStream p p.StandardOutput.BaseStream) outPath
    let tErr = pump (Session.cutStream p p.StandardError.BaseStream) errPath

    let drain () =
        // bounded: a dead child's pipes hit EOF at once, so the join is
        // instant in the case that matters; the cap only guards a live
        // caller from a chatty child
        tOut.Join 2000 |> ignore
        tErr.Join 2000 |> ignore

    p, drain

/// tree-kill then reap, idempotent — the scope-exit tail and Proc.stop
/// share it (reap's own try/catch absorbs an already-dead child)
let stopTree (p: Process) : unit = reap p

/// the program a spec carries [D:overlay-path]: the NUL refusal and a
/// path-like name's cwd resolution; a bare name stays bare and resolves
/// at the spawn, against the PATH the child runs with
let specProg (prog: string) : string =
    nulRefusal "a dynamic command head" prog

    if prog.Contains '/' then Session.resolve prog else prog

let resolveProg (prog: string) : string =
    // the NUL refusal reaches the resolve too [D:spawn-nul-funnel]: a
    // path-like name (`/`-bearing) resolves through Path.GetFullPath
    // before the spawn funnel, which raised a raw platform exception
    // ("Null character in path") on a NUL. Refuse here with the same
    // weir-shaped diagnostic the spawn boundary produces.
    nulRefusal "a dynamic command head" prog

    if prog.Contains '/' then
        Session.resolve prog
    elif System.OperatingSystem.IsWindows() && not (prog.Contains '\\') then
        // the checker's existence gate resolves x -> x.bat via PATHEXT;
        // the spawn must hand CreateProcess the same real file (it
        // appends only .exe itself) [D:windows-s2]
        Extern.resolveFile prog |> Option.defaultValue prog
    else
        prog
