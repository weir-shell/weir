/// The module loader: reading sources, loading and replaying modules, imports, and a vendored closure. One of the files Script.fs was [D:script-by-concern].
module Weir.ModuleLoader

open System
open Weir.Ast
open Weir.Types
open Weir.Assemble
open Weir.ReplColor
open Weir.Statements

// ---- the module loader [D:modules-v1] ------------------------------------
// A module's own base env: builtins (strict) + prelude + Self, with
// Self.scriptPath = the module's own path. Pure — no stdin/args/Session
// wiring, so loading a module never disturbs the entry's process facts.
// the type side alone — the check's reads; a check never builds the
// builtin value table
let private moduleBaseTypeEnv (absPath: string) : TypeEnv =
    let te = Prelude.extendTypes Builtins.typeEnvStrict

    {
        te with
            Modules = te.Modules |> Map.add "Self" selfMembers
    }

let private moduleBaseEnvs (absPath: string) : TypeEnv * Eval.Env =
    let te, ve = Prelude.extend Builtins.typeEnvStrict Builtins.valueEnv.Value

    {
        te with
            Modules = te.Modules |> Map.add "Self" selfMembers
    },
    Eval.splitBase ve |> Map.add "Self.scriptPath" (Eval.VStr absPath)

// the lock as `weir:` resolution reads it [D:add-module-closure]: a
// closure module's entry file is recorded there, so the checker and the
// LSP read lock.json — once per (path, mtime, length), not per import
let private lockReads =
    System.Collections.Concurrent.ConcurrentDictionary<
        string,
        DateTime * int64 * Result<Contracts.LockEntry list, string>
     >()

let private readLockCached (weirDir: string) : Result<Contracts.LockEntry list, string> =
    let p = IO.Path.Combine(weirDir, "lock.json")

    let stamp =
        try
            let fi = IO.FileInfo p

            if fi.Exists then
                fi.LastWriteTimeUtc, fi.Length
            else
                DateTime.MinValue, -1L
        with _ ->
            DateTime.MinValue, -1L

    match lockReads.TryGetValue p with
    | true, (t, n, r) when (t, n) = stamp -> r
    | _ ->
        let r = Contracts.readLock weirDir
        lockReads[p] <- (fst stamp, snd stamp, r)
        r

// a closure module's entry file [D:add-module-closure]: the lock entry
// for a .weir/modules/<name>/ directory names it, confined like every
// lock path; a directory the lock does not record is an error, never a
// guessed entry
let private vendoredDirEntry (weirDir: string) (name: string) : Result<string, string> =
    let dir = IO.Path.Combine(weirDir, "modules", name)

    match readLockCached weirDir with
    | Error e -> Error $"'{quoteData dir}' is a vendored module directory, and the lock cannot be read: {e}"
    | Ok entries ->
        match entries |> List.tryFind (fun e -> e.Kind = "module" && e.Name = name) with
        | Some({ Closure = Some c } as e) -> Contracts.closureFileDest weirDir e c.Entry
        | Some _ ->
            Error
                $"'{quoteData dir}' is a vendored module directory, but the lock records module '{quoteData name}' as a single file — re-add it: weir module add <host>/<org>/<repo>//<file>@<ref> --as {Contracts.shellWord name}"
        | None ->
            Error
                $"'{quoteData dir}' is a vendored module directory the lock has no entry for, so its entry file is unknown — re-add it (weir module add <host>/<org>/<repo>//<file>@<ref> --as {Contracts.shellWord name}) or remove the directory"

let private resolveImportPathRaw (importingAbsPath: string) (path: string) : string =
    // a NUL names no file and the path calls refuse one [D:import-path-nul]:
    // it resolves made visible, to a file that is not there
    let path = path.Replace("\000", "\\0")
    let dir = IO.Path.GetDirectoryName importingAbsPath

    if path.StartsWith "weir:" then
        // the vendored namespace [D:add-module] — shape-scoped, never a
        // fallback: `weir:` always resolves via the .weir/ walk (a file
        // literally containing a colon keeps the ./ spelling). Both bare
        // import shapes were already meaningful, so the vendored
        // spelling had to be distinct.
        let name = path.Substring 5

        match Contracts.findWeirDir dir with
        | Ok wd ->
            let modPath = IO.Path.GetFullPath(IO.Path.Combine(wd, "modules", name + ".weir"))

            let modDir = IO.Path.GetFullPath(IO.Path.Combine(wd, "modules", name))

            if IO.File.Exists modPath then
                modPath
            elif IO.Directory.Exists modDir then
                // a closure module [D:add-module-closure]: its entry per
                // the lock (a fault is vendoredFault's error)
                match vendoredDirEntry wd name with
                | Ok entry -> entry
                | Error _ -> modPath
            else
                // one namespace, two homes [D:schema-types]: vendored
                // modules first, then generated types (.weir/types/ —
                // `weir schema types` output); a name in both is refused at
                // import (vendoredCollision), a missing name still errors
                // through the modules path below
                let typesPath = IO.Path.GetFullPath(IO.Path.Combine(wd, "types", name + ".weir"))

                if IO.File.Exists typesPath then typesPath else modPath
        | Error _ ->
            // no .weir/ anywhere: a display path for the not-found error
            IO.Path.GetFullPath(IO.Path.Combine(dir, ".weir", "modules", name + ".weir"))
    else
        IO.Path.GetFullPath(IO.Path.Combine(dir, path))

// a module's identity is its real path [D:module-once]: every symlinked
// component resolved, so two links to one file import one module
// One walk from the root [D:path-walk-linear]: a path of many segments
// costs their count, and no segment is resolved twice
let internal realPath (full: string) : string = Contracts.realPath full


// one `weir:` name, two vendored homes: a module under .weir/modules and a
// generated types module under .weir/types both named <name> — an error,
// never a silent precedence (the modules file would shadow the types one).
// A module's two forms, <name>.weir and <name>/, are the same error
// [D:add-module-closure], and so is a <name>/ the lock does not record
let private vendoredFault (importingAbsPath: string) (path: string) : string option =
    if path.StartsWith "weir:" then
        let name = path.Substring 5
        let dir = IO.Path.GetDirectoryName importingAbsPath

        match Contracts.findWeirDir dir with
        | Error _ when (Contracts.foreignWeirDir dir).IsSome -> Contracts.foreignWeirDir dir
        | Ok wd ->
            let m = IO.Path.GetFullPath(IO.Path.Combine(wd, "modules", name + ".weir"))
            let md = IO.Path.GetFullPath(IO.Path.Combine(wd, "modules", name))
            let t = IO.Path.GetFullPath(IO.Path.Combine(wd, "types", name + ".weir"))
            let hasDir = IO.Directory.Exists md

            if IO.File.Exists m && hasDir then
                Some
                    $"'{quoteData path}' names two vendored forms, {quoteData m} and {quoteData md} — a module is one file or one directory; re-add it (weir module add … --as {Contracts.shellWord name}) to settle the form, or remove the stale one"
            elif (IO.File.Exists m || hasDir) && IO.File.Exists t then
                let m = if hasDir then md else m

                Some
                    $"'{quoteData path}' names two vendored files, {quoteData m} and {quoteData t} — a vendored module and a generated types module cannot share a name; regenerate the types under another name (weir schema types <schema> --out .weir/types/<other>.weir) or re-add the module with another --as"
            elif hasDir then
                match vendoredDirEntry wd name with
                | Error e -> Some e
                | Ok _ -> None
            else
                None
        | Error _ -> None
    else
        None

// F#'s filename fallback for a bare `module`: capitalize the base name. A
// non-identifier filename has no derivation (name it, or import `as`).
let internal deriveModuleName (absPath: string) : string option =
    let bare = IO.Path.GetFileNameWithoutExtension absPath

    if
        bare.Length > 0
        && System.Char.IsLetter bare[0]
        && bare |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || c = '_')
    then
        Some(string (System.Char.ToUpper bare[0]) + bare.Substring 1)
    else
        None

// does evaluating this RHS at import run a command? — the weak purity rule
// [D:modules-v1]. Eager positions only, stops at lambdas: a command in a
// lambda body is deferred, so a param-ful `let f r = git …` is a function,
// not an import-time effect. A module/init let refines it with
// Check.commandRunsNow (a lazy command seq passes, [D:lazy-command-lets]).
// The walk lives in Check beside the re-enumeration machinery that
// shares it [D:reenum-warning].
let runsCommandT: Check.TypedExpr -> bool = Check.runsCommandT

// a module let that calls a command-reaching helper of its own runs the
// command at import, as a direct command would [D:modules-v1]
let internal helperAtImport (name: string) (h: string) =
    $"a module 'let' cannot run a command at import — '{h}' runs one, and this calls it now; wrap this in a function too (let {name} () = …), the command runs when a script calls it"

// a module let whose RHS runs a command now; a lazy command seq is a
// value and passes [D:lazy-command-lets]
let internal commandAtImport (why: string) =
    $"a module 'let' cannot run a command at import: {why}"

// a source file's read, once into a result: an entry script or an import
// that is missing, a directory, unreadable or not a regular file (a device
// that never ends) is a weir-worded refusal, never a raw .NET exception
type SourceFault =
    | NotFound
    | IsDirectory
    | PermissionDenied
    | NotRegular
    | IoFault of string
    // the first invalid byte's 1-based line and column [D:source-utf8]
    | InvalidUtf8 of line: int * col: int

// a zero-length stat is a pipe, a procfs file or a device: read it with a
// ceiling, so /dev/zero refuses instead of filling memory
let private unsizedCap = 16 * 1024 * 1024

// no source file is this large: past it the read refuses, whatever the
// stat said
let private sourceCap = 64L * 1024L * 1024L

exception private SourceTooLarge

let private readSourceBytes (path: string) : byte[] =
    use fs =
        new IO.FileStream(path, IO.FileMode.Open, IO.FileAccess.Read, IO.FileShare.ReadWrite)

    let sized =
        try
            fs.Length
        with _ ->
            0L

    if sized > sourceCap then
        raise SourceTooLarge

    let cap = if sized > 0L then sourceCap else int64 unsizedCap
    use ms = new IO.MemoryStream(int (max 0L sized))
    let buf = Array.zeroCreate<byte> 65536
    let mutable n = fs.Read(buf, 0, buf.Length)

    while n > 0 do
        if ms.Length + int64 n > cap then
            if sized > 0L then
                raise SourceTooLarge
            else
                raise (IO.InvalidDataException "unsized")

        ms.Write(buf, 0, n)
        n <- fs.Read(buf, 0, buf.Length)

    ms.ToArray()

// a source file is UTF-8 [D:source-utf8]: strict decoding, so the first
// invalid byte is a located refusal, never a silent U+FFFD. One leading
// BOM is skipped; lines split as ReadAllLines splits (\r\n, \n, \r).
exception private BadUtf8 of line: int * col: int

/// the one line splitter [D:one-pipeline]: a line ends at \r\n, \n or a
/// bare \r — as ReadAllLines reads a script — so fmt and the LSP see
/// the lines check and run see. Every piece is kept: a text ending in a
/// break yields a final "" (an editor's last, empty line)
let splitSourceText (text: string) : string list =
    let acc = Collections.Generic.List<string>()
    let mutable start = 0
    let mutable i = 0

    while i < text.Length do
        match text[i] with
        | '\r' ->
            acc.Add(text.Substring(start, i - start))

            i <-
                if i + 1 < text.Length && text[i + 1] = '\n' then
                    i + 2
                else
                    i + 1

            start <- i
        | '\n' ->
            acc.Add(text.Substring(start, i - start))
            i <- i + 1
            start <- i
        | _ -> i <- i + 1

    acc.Add(text.Substring start)
    List.ofSeq acc

/// does the text end in a line break (any of the three)?
let endsWithLineBreak (text: string) : bool =
    text.EndsWith "\n" || text.EndsWith "\r"

let private strictUtf8 = Text.UTF8Encoding(false, true)

let private decodeSourceLines (bytes: byte[]) : string list =
    let start =
        if bytes.Length >= 3 && bytes[0] = 0xEFuy && bytes[1] = 0xBBuy && bytes[2] = 0xBFuy then
            3
        else
            0

    let text =
        try
            strictUtf8.GetString(bytes, start, bytes.Length - start)
        with :? Text.DecoderFallbackException as ex ->
            // the bad byte's offset; its line is the newlines before it,
            // its column the code points before it on that line, plus one
            let at = start + max 0 ex.Index
            let lineStart = (Array.LastIndexOf(bytes, 10uy, max 0 (at - 1)) + 1) |> max start

            let line =
                1 + (bytes[start .. at - 1] |> Array.sumBy (fun b -> if b = 10uy then 1 else 0))

            let prefix = Text.Encoding.UTF8.GetString(bytes, lineStart, at - lineStart)
            let col = 1 + (prefix.EnumerateRunes() |> Seq.length)
            raise (BadUtf8(line, col))

    use sr = new IO.StringReader(text)
    let acc = Collections.Generic.List<string>()
    let mutable line = sr.ReadLine()

    while not (isNull line) do
        acc.Add line
        line <- sr.ReadLine()

    List.ofSeq acc

let readSourceFile (path: string) : Result<string list, SourceFault> =
    if IO.Directory.Exists path then
        Error IsDirectory
    else
        try
            Ok(decodeSourceLines (readSourceBytes path))
        with
        | :? IO.FileNotFoundException
        | :? IO.DirectoryNotFoundException -> Error NotFound
        // an empty path, or one with a NUL in it: no file has such a name
        | :? ArgumentException -> Error NotFound
        | :? UnauthorizedAccessException -> Error PermissionDenied
        | :? IO.InvalidDataException -> Error NotRegular
        | SourceTooLarge -> Error(IoFault "the file is larger than 64 MiB, and no weir source is")
        | BadUtf8(l, c) -> Error(InvalidUtf8(l, c))
        | :? IO.IOException as ex -> Error(IoFault ex.Message)

/// the entry script's read, worded for the CLI: `weir: <message>`, exit 2
let readEntryScript (path: string) : Result<string list, string> =
    readSourceFile path
    |> Result.mapError (function
        | NotFound -> $"no such script: {quoteData path}"
        | IsDirectory -> $"{quoteData path} is a directory, not a script"
        | PermissionDenied -> $"cannot read {quoteData path}: permission denied"
        | NotRegular -> $"cannot read {quoteData path}: not a regular file — a script is a text file"
        | IoFault m -> $"cannot read {quoteData path}: {quoteData m}"
        | InvalidUtf8(l, c) ->
            $"{quoteData path}:{l}:{c}: invalid UTF-8 — a source file must be UTF-8; this byte is not")

/// the name a script read from standard input goes by [D:stdin-script]
let stdinName = "<stdin>"

/// standard input read whole, as a script file is read — strict UTF-8,
/// under the ceiling a pipe has: the text as written (a BOM dropped) and
/// its lines [D:stdin-script]
let readStdinScript () : Result<string * string list, string> =
    try
        use input = Console.OpenStandardInput()
        use ms = new IO.MemoryStream()
        let buf = Array.zeroCreate<byte> 65536
        let mutable n = input.Read(buf, 0, buf.Length)

        while n > 0 do
            if ms.Length + int64 n > int64 unsizedCap then
                raise SourceTooLarge

            ms.Write(buf, 0, n)
            n <- input.Read(buf, 0, buf.Length)

        let bytes = ms.ToArray()
        let lines = decodeSourceLines bytes

        let start =
            if bytes.Length >= 3 && bytes[0] = 0xEFuy && bytes[1] = 0xBBuy && bytes[2] = 0xBFuy then
                3
            else
                0

        Ok(strictUtf8.GetString(bytes, start, bytes.Length - start), lines)
    with
    | SourceTooLarge -> Error "standard input is larger than 16 MiB, and no weir source is"
    | BadUtf8(l, c) -> Error $"{stdinName}:{l}:{c}: invalid UTF-8 — a source is UTF-8; this byte is not"
    | :? IO.IOException as ex -> Error $"cannot read standard input: {quoteData ex.Message}"

/// the script a command was given: a file, or `-` for standard input —
/// the name its diagnostics carry, and its lines [D:stdin-script]
let readNamedScript (path: string) : string * Result<string list, string> =
    if path = "-" then
        stdinName, (readStdinScript () |> Result.map snd)
    else
        path, readEntryScript path

// buffer-over-disk [D:modules-v1]: when the LSP sets this, an imported file's
// content is asked of it first, so an unsaved dependency checks against what
// the user sees (decision 14). It answers for text it HOLDS — an open
// buffer, a rename's edited lines — and None sends the read to the disk,
// which is read one way whoever asks [D:lsp-disk-read-bound].
let importSourceOverride: (string -> string list option) option ref = ref None

// the import read, once into a Result [D:lockfile-confinement]: an
// unguarded Exists-then-ReadAllLines crashes on an unreadable file
// (mode 000), and the two-call shape (isNone then get) races a file
// deleted between them. Absent -> None (the "no file at …" message);
// present-but-unreadable -> Error naming the path (a located
// diagnostic, never a crash). A buffer the override holds is its text;
// anything else is the disk's bounded read [D:lsp-disk-read-bound].
type internal ImportRead =
    | ISource of string list
    | IAbsent
    | IUnreadable of string
    | IBadUtf8 of line: int * col: int

let internal readImportSource (absPath: string) : ImportRead =
    // before the buffer override too: the editor's read of a file that is
    // not open falls to the disk [D:artifact-not-a-pipe]
    if Contracts.pipeLike absPath then
        IUnreadable "not a regular file — a module is a text file"
    else

        match importSourceOverride.Value |> Option.bind (fun held -> held absPath) with
        | Some lines -> ISource lines
        | None ->
            // present but unreadable — permission denied, a directory, a
            // device, an IO fault; name the path and the reason, located
            match readSourceFile absPath with
            | Ok lines -> ISource lines
            | Error NotFound -> IAbsent
            | Error IsDirectory -> IUnreadable "it is a directory, not a module"
            | Error PermissionDenied -> IUnreadable "permission denied"
            | Error NotRegular -> IUnreadable "not a regular file — a module is a text file"
            | Error(IoFault m) -> IUnreadable m
            | Error(InvalidUtf8(l, c)) -> IBadUtf8(l, c)

// one run's module loads [D:parallel-imports]: the per-key memo (real
// path -> result) the loader always had, now shared by worker threads —
// the import DAG is discovered before any module checks (discoverImports
// below), and `Schedule` hands its acyclic modules to at most
// `importWorkerBound` workers, each taking the ready module earliest in
// load order. `Run` is the single-flight door every load goes through:
// a module is claimed by whoever asks first (a worker, or the importer's
// fold reaching its import line) and everyone else waits for that one
// result, so a module checks exactly once and its Body is one object
// [D:module-once]. Results surface at the import statement in load
// order, so diagnostics are the sequential loader's to the byte. An
// Error is remembered with the path it was reached by: a second site
// spelling the path differently re-checks, as the sequential loader did.
// a module's source as the check takes it, read and assembled once
// [D:parallel-imports]: discovery reads a file for its import lines and
// the check that follows takes the same body instead of reading again
type internal PreparedSource = {
    Read: ImportRead
    // for ISource: the numbered body and its assembly
    Body: ((int * string) list * Result<LogicalLine list, string>) option
}

let internal prepareSource (absPath: string) : PreparedSource =
    let read = readImportSource absPath

    match read with
    | ISource rawLines ->
        let body, bodyOffset, _ = scriptBody rawLines
        let numbered = body |> List.mapi (fun i l -> bodyOffset + i + 1, l)

        {
            Read = read
            Body = Some(numbered, assemble numbered)
        } // raw lines: assemble classifies/strips internally [D:content-bytes]
    | _ -> { Read = read; Body = None }

type private LoadState =
    | LPending
    // the claiming thread's id: its own nested asks compute, every other
    // thread waits on the event
    | LRunning of System.Threading.ManualResetEventSlim * owner: int
    | LDone of (unit -> Result<LoadedModule, ImportError>) * absPath: string

// the worker bound: the processor count, capped at 8 — a prompt script
// should not fan 64 threads, and past 8 a DAG rarely has that many ready
// siblings; one processor is the sequential loader. Tests set it, never
// a flag or an env var [D:parallel-imports]
let mutable importWorkerBound = min 8 Environment.ProcessorCount

type ModuleLoads() =
    let gate = obj ()
    let states = Collections.Generic.Dictionary<string, LoadState>()
    // (key, absPath, deps, run) in load order; a worker takes the first
    // still pending whose deps are all done
    let plan =
        ResizeArray<string * string * string list * (unit -> Result<LoadedModule, ImportError>)>()

    let sources = Collections.Generic.Dictionary<string, PreparedSource>()
    let parentCwd = Session.Cwd()
    let parentEnv = Session.envOverlay ()
    let mutable active = 0

    let isDone key =
        match states.TryGetValue key with
        | true, LDone _ -> true
        | _ -> false

    // A module is looked at when it is planned and when its last
    // dependency finishes, never by a walk of the plan
    // [D:module-ready-queue]: its place in the plan, how many of its
    // dependencies are not yet done, who waits on whom, and `ready` —
    // the places of the pending modules whose dependencies are all done,
    // in plan order
    let placeOf = Collections.Generic.Dictionary<string, int>()
    let waiting = Collections.Generic.Dictionary<string, int>()

    let dependents = Collections.Generic.Dictionary<string, ResizeArray<string>>()

    let ready = Collections.Generic.SortedSet<int>()

    let me () =
        Threading.Thread.CurrentThread.ManagedThreadId

    // under the gate
    let finish (key: string) (absPath: string) (result: unit -> Result<LoadedModule, ImportError>) =
        match states.TryGetValue key with
        | true, LRunning(ev, _) ->
            states[key] <- LDone(result, absPath)

            // whoever waited on this one alone is ready now
            match dependents.TryGetValue key with
            | true, waiters ->
                dependents.Remove key |> ignore

                for w in waiters do
                    let left = waiting[w] - 1
                    waiting[w] <- left

                    if left = 0 then
                        match states.TryGetValue w with
                        | true, LPending -> ready.Add placeOf[w] |> ignore
                        | _ -> ()
            | _ -> ()

            ev.Set()
        | _ -> ()

    let capture (compute: unit -> Result<LoadedModule, ImportError>) : unit -> Result<LoadedModule, ImportError> =
        try
            let r = compute ()
            fun () -> r
        with ex ->
            let info = Runtime.ExceptionServices.ExceptionDispatchInfo.Capture ex

            fun () ->
                info.Throw()
                Unchecked.defaultof<_>

    // the worker claims at pick time (under the gate), so two workers never
    // take one module; the load's own Run sees its thread as the owner and
    // computes. A load that returns without passing Run (none does, by
    // discovery's filter) is finished here all the same
    member private this.Worker() =
        Session.enterWorker parentCwd parentEnv

        try
            let mutable go = true

            while go do
                let next =
                    lock gate (fun () ->
                        if ready.Count > 0 then
                            let place = ready.Min
                            ready.Remove place |> ignore
                            let key, absPath, _, run = plan[place]
                            states[key] <- LRunning(new Threading.ManualResetEventSlim(false), me ())
                            Some(key, absPath, run)
                        else
                            active <- active - 1
                            None)

                match next with
                | Some(key, absPath, run) ->
                    let result = capture run

                    lock gate (fun () ->
                        finish key absPath result
                        this.Pump())
                | None -> go <- false
        finally
            Session.exitWorker ()

    // under the gate: workers up to the bound while ready modules
    // outnumber them. The reserved stack is the main thread's
    // [D:block-width]; a refused thread leaves the rest to the askers
    member private this.Pump() =
        let mutable spawning = true

        while spawning && active < min importWorkerBound ready.Count do
            let t = Threading.Thread((fun () -> this.Worker()), 256 * 1024 * 1024)
            t.IsBackground <- true

            try
                t.Start()
                active <- active + 1
            with _ ->
                spawning <- false

    // discovery's read, kept for the check (the file read outside the gate;
    // a race reads twice, harmlessly)
    member internal this.Prepare(absPath: string) : PreparedSource =
        match lock gate (fun () -> sources.TryGetValue absPath) with
        | true, p -> p
        | _ ->
            let p = prepareSource absPath
            lock gate (fun () -> sources[absPath] <- p)
            p

    // the check's read: discovery's if it prepared this path, else fresh
    member internal this.TakeSource(absPath: string) : PreparedSource =
        match
            lock gate (fun () ->
                match sources.TryGetValue absPath with
                | true, p ->
                    sources.Remove absPath |> ignore
                    Some p
                | _ -> None)
        with
        | Some p -> p
        | None -> prepareSource absPath

    member this.Schedule(nodes: (string * string * string list * (unit -> Result<LoadedModule, ImportError>)) list) =
        lock gate (fun () ->
            for (key, _, deps, _) as node in nodes do
                if not (states.ContainsKey key) then
                    states[key] <- LPending
                    placeOf[key] <- plan.Count
                    plan.Add node

                    let mutable left = 0

                    for d in deps do
                        if not (isDone d) then
                            left <- left + 1

                            match dependents.TryGetValue d with
                            | true, waiters -> waiters.Add key
                            | _ ->
                                let waiters = ResizeArray<string>()
                                waiters.Add key
                                dependents[d] <- waiters

                    waiting[key] <- left

                    if left = 0 then
                        ready.Add placeOf[key] |> ignore

            this.Pump())

    member this.Run
        (key: string)
        (absPath: string)
        (importAs: string option)
        (compute: unit -> Result<LoadedModule, ImportError>)
        : Result<LoadedModule, ImportError> =
        let realias (r: Result<LoadedModule, ImportError>) =
            r
            |> Result.map (fun cached -> {
                cached with
                    Alias = importAs |> Option.defaultValue cached.NaturalName
            })

        let claim =
            lock gate (fun () ->
                match states.TryGetValue key with
                | true, LDone(result, at) -> Choice1Of3(result, at)
                | true, LRunning(ev, owner) when owner <> me () -> Choice2Of3 ev
                | true, LRunning(ev, _) -> Choice3Of3 ev
                | _ ->
                    let ev = new Threading.ManualResetEventSlim(false)
                    states[key] <- LRunning(ev, me ())

                    // taken by its asker: no worker picks it
                    match placeOf.TryGetValue key with
                    | true, place -> ready.Remove place |> ignore
                    | _ -> ()

                    Choice3Of3 ev)

        match claim with
        | Choice1Of3(result, at) ->
            match result () with
            | Error _ when at <> absPath -> compute ()
            | r -> realias r
        | Choice2Of3 ev ->
            ev.Wait()
            this.Run key absPath importAs compute
        | Choice3Of3 _ ->
            let result = capture compute

            lock gate (fun () ->
                finish key absPath result
                this.Pump())

            realias (result ())

/// the import statements of a module source, located (line, col, path),
/// read by the real assembler and parser; a source that does not decode
/// or assemble yields none here, and validation reports it located
let importsOfSource (bytes: byte[]) : (int * int * string) list =
    try
        let body, off, _ = scriptBody (decodeSourceLines bytes)
        let numbered = body |> List.mapi (fun i l -> off + i + 1, l)

        match assemble numbered with
        | Error _ -> []
        | Ok lls ->
            let r = resolver (moduleBaseTypeEnv "/vendored.weir")

            lls
            |> List.choose (fun ll ->
                if ll.Text.TrimStart().StartsWith "import" then
                    match Parser.parseLineFull r ll.Text with
                    | Ok(SImport(p, span, _)) ->
                        let l, c = translate ll span.Start.Col
                        Some(l, c, p)
                    | _ -> None
                else
                    None)
    with _ -> []

// ---- a vendored module's identity [D:vendored-identity] --------------------

// the .weir/modules directory a file sits under, if any
let private vendoredRoot (real: string) : string option =
    let rec up (dir: string) =
        if isNull dir then
            None
        elif
            IO.Path.GetFileName dir = "modules"
            && IO.Path.GetFileName(IO.Path.GetDirectoryName dir |> Option.ofObj |> Option.defaultValue "") = ".weir"
        then
            Some dir
        else
            up (IO.Path.GetDirectoryName dir)

    up (IO.Path.GetDirectoryName real)

// each vendored file's identity: its bytes and its imports' identities, so
// two copies are one module only when everything they reach is the same
let private vendoredIdentities (root: string) (files: string list) : Map<string, string> =
    let inRoot = Set.ofList files
    let ids = Collections.Generic.Dictionary<string, string>()

    let rec idOf (visiting: Set<string>) (file: string) : string =
        match ids.TryGetValue file with
        | true, id -> id
        | _ ->
            // a module is a text file within the source ceiling; anything
            // else has no content to share an identity over [D:artifact-not-a-pipe]
            let bytes =
                if Contracts.pipeLike file || IO.FileInfo(file).Length > sourceCap then
                    Text.Encoding.UTF8.GetBytes("not a module: " + file)
                else
                    IO.File.ReadAllBytes file

            let deps =
                importsOfSource bytes
                |> List.map (fun (_, _, path) ->
                    let target = realPath (resolveImportPathRaw file path)

                    if inRoot.Contains target && not (visiting.Contains target) then
                        idOf (visiting.Add file) target
                    else
                        path)

            use sha =
                Security.Cryptography.IncrementalHash.CreateHash Security.Cryptography.HashAlgorithmName.SHA256

            sha.AppendData bytes

            for d in deps do
                sha.AppendData [| 0uy |]
                sha.AppendData(Text.Encoding.UTF8.GetBytes d)

            let id = Convert.ToHexStringLower(sha.GetHashAndReset())
            ids[file] <- id
            id

    files |> List.map (fun f -> f, idOf Set.empty f) |> Map.ofList

let private vendoredTables =
    Collections.Concurrent.ConcurrentDictionary<string, (string * int64 * int64) list * Map<string, string>>()

// file -> identity for one .weir/modules tree, recomputed when a file in
// it changes (an editor outlives a `weir module add`)
let private vendoredIdsOf (root: string) : Map<string, string> =
    // the tree as it is on disk: a link is neither walked into nor read
    // through, so the scan stays inside .weir/modules
    let onDisk =
        IO.EnumerationOptions(
            RecurseSubdirectories = true,
            AttributesToSkip = IO.FileAttributes.ReparsePoint,
            IgnoreInaccessible = true
        )

    let files =
        IO.Directory.EnumerateFiles(root, "*.weir", onDisk)
        |> Seq.map realPath
        |> Seq.distinct
        |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b))
        |> List.ofSeq

    let stamp =
        files
        |> List.map (fun f ->
            let i = IO.FileInfo f
            f, i.Length, i.LastWriteTimeUtc.Ticks)

    match vendoredTables.TryGetValue root with
    | true, (was, table) when was = stamp -> table
    | _ ->
        let table = vendoredIdentities root files
        vendoredTables[root] <- (stamp, table)
        table

/// a module's identity [D:module-once]: its real path — and, under
/// .weir/modules, the first path (ordinal) holding the same content
/// [D:vendored-identity], so a module vendored twice is imported once
let internal moduleKey (absPath: string) : string =
    let real = realPath absPath

    try
        match vendoredRoot real with
        | None -> real
        | Some root ->
            let table = vendoredIdsOf root

            match Map.tryFind real table with
            | None -> real
            | Some id -> table |> Map.toSeq |> Seq.find (fun (_, other) -> other = id) |> fst
    with _ ->
        real

/// vendored files that share a name and differ in content
/// [D:vendored-identity]: (file name, paths relative to .weir), for the
/// note `weir module add` prints
let vendoredSplits (weirDir: string) : (string * string list) list =
    try
        let root = realPath (IO.Path.Combine(weirDir, "modules"))

        if not (IO.Directory.Exists root) then
            []
        else
            let table = vendoredIdsOf root

            let rel (f: string) =
                IO.Path.GetRelativePath(realPath weirDir, f).Replace('\\', '/')

            table
            |> Map.toList
            |> List.groupBy (fun (f, _) -> IO.Path.GetFileName f)
            |> List.filter (fun (_, group) -> (group |> List.map snd |> List.distinct).Length > 1)
            |> List.map (fun (name, group) -> name, group |> List.map (fst >> rel))
    with _ -> []

// a `weir:` import names a vendored module, never a path [D:add-module]
let private vendoredNameFault (path: string) : bool =
    path.StartsWith "weir:"
    && (let n = path.Substring 5 in n = "" || n.Contains "/" || n.Contains "\\" || n.Contains "..")

// resolve + check an imported module to a LoadedModule, or an ImportError.
// The graph [D:modules-v1]: `loads` (real path -> result) checks a shared
// module once (diamonds) and schedules the DAG's siblings on workers
// [D:parallel-imports]; `chain` is the current DFS path of importing
// files, so a repeat is a cycle. Transitive: a reached module's own imports
// resolve too, sharing the cache with this module pushed on the chain.
// sigContract [D:unused-bindings]: a #sig file is a module whose
// members (version, exhaustive, Cmd) are read by the sig loader, not by
// the module's own text — the loader is the use, so the unused check
// stays off for that one consumer
// a check-only run keeps no module body [D:check-drops-bodies]: the
// typed trees are read while the module loads and never again (no
// replay, no capability walk, no editor), so holding them until exit
// only makes every collection copy them; a #sig load keeps its body —
// the sig loader reads it after the load
let mutable dropModuleBodies = false

// an unsigned member nothing in its module reads refuses the module for
// every importer but the module's own test file [D:test-sees-private]
let private refuseDeadPrivate (r: Result<LoadedModule, ImportError>) : Result<LoadedModule, ImportError> =
    match r with
    | Ok {
             AbsPath = abs
             DeadPrivate = Some(l, c, msg)
         } ->
        Error {
            File = Some abs
            Line = l
            Col = c
            Code = Codes.unusedBinding
            Message = msg
        }
    | r -> r

let rec loadModuleCachedWith
    (sigContract: bool)
    (mkR: TypeEnv -> Parser.Resolver)
    (loads: ModuleLoads)
    (chain: string list)
    (importingAbsPath: string)
    (path: string)
    (importAs: string option)
    : Result<LoadedModule, ImportError> =
    // the path as the user reaches it (diagnostics, the LSP's locations)
    // and the identity [D:module-once] apart: on macOS /var is a link to
    // /private/var, and an editor must get back the path it opened
    let reached = resolveImportPathRaw importingAbsPath path
    let key = moduleKey reached
    // a second vendored copy loads from the one its identity names
    // [D:vendored-identity]
    let absPath = if key = realPath reached then reached else key

    // an import-statement error reports at the import line (File=None)
    let stmt msg =
        Error {
            File = None
            Line = 0
            Col = 0
            Code = Codes.import
            Message = msg
        }

    let notAModule =
        stmt $"{quoteData absPath} is not a module; add `module` at the top, or invoke it as a command"

    if path.Contains '\000' then
        stmt "an import path holds a NUL character — no file's name does"
    elif vendoredNameFault path then
        stmt "a weir: import names a vendored module, never a path — weir:<name>, no separators"
    elif (vendoredFault importingAbsPath path).IsSome then
        stmt (vendoredFault importingAbsPath path).Value
    elif key = moduleKey importingAbsPath then
        stmt "a file cannot import itself"
    elif List.contains key chain then
        // a cycle — same detector as self-import, different rendering
        // (decision 9): render the loop by file name
        let recent = chain |> List.takeWhile ((<>) key)

        let loop =
            (key :: (List.rev recent @ [ key ]))
            |> List.map IO.Path.GetFileName
            |> String.concat " → "

        stmt $"import cycle: {quoteData loop}"
    else

        // a diamond's shared module is checked once (re-aliased per import
        // site), by whichever thread asks first [D:parallel-imports]
        loads.Run key absPath importAs (fun () ->

            // read the source once [D:lockfile-confinement] — no Exists/read race,
            // and present-but-unreadable is its own located diagnostic, not a crash
            let prepared = loads.TakeSource absPath

            match prepared.Read with
            | IAbsent ->
                if path.StartsWith "weir:" then
                    let n = path.Substring 5

                    stmt
                        $"no vendored module '{quoteData n}' ({quoteData absPath}) — vendor it: weir module add {Contracts.shellWord n} (an official library module, its latest release; @<tag> pins one), or <host>/<org>/<repo>//<file>@<ref> --as {Contracts.shellWord n} (a generated types module lands here via: weir schema types {Contracts.shellWord n})"
                else
                    stmt $"cannot resolve import: no file at {quoteData absPath}"
            | IUnreadable reason -> stmt $"cannot read import {quoteData absPath}: {quoteData reason}"
            | IBadUtf8(l, c) ->
                Error {
                    File = Some absPath
                    Line = l
                    Col = c
                    Code = Codes.parse
                    Message = "invalid UTF-8 — a source file must be UTF-8; this byte is not"
                }
            | ISource rawLines ->
                let numbered, assembled = prepared.Body.Value

                match weirHeaderFault Weir.Version.current rawLines, assembled with
                // a module made for a newer weir [D:weir-header]: said
                // before the newer feature's own error can be
                | Some(line, msg), _ ->
                    Error {
                        File = Some absPath
                        Line = line
                        Col = 1
                        Code = Codes.directive
                        Message = msg
                    }
                | None, Error msg -> stmt (assemblyErrorLocated absPath numbered msg)
                | None, Ok [] -> notAModule
                | None, Ok(first :: rest) ->
                    let baseTenv = moduleBaseTypeEnv absPath

                    match Parser.parseLineFull (mkR baseTenv) first.Text with
                    | Ok(SModule(declName, _)) ->
                        let natural = declName |> Option.orElseWith (fun () -> deriveModuleName absPath)

                        match importAs |> Option.orElse natural with
                        | None ->
                            stmt
                                $"cannot derive a module name from '{quoteData (IO.Path.GetFileName absPath)}'; name it (module Name) or import it as a name (import \"…\" as Name)"
                        | Some alias ->
                            // transitive: a reached module's own imports resolve, sharing
                            // the cache, with this module pushed on the chain
                            let childLoader: ImportLoader =
                                fun p _ a ->
                                    loadModuleCachedWith false mkR loads (key :: chain) absPath p a
                                    |> refuseDeadPrivate

                            // a module-content error reports at the module's own site
                            let at (code: string) line col msg : Result<_, ImportError> =
                                Error {
                                    File = Some absPath
                                    Line = line
                                    Col = col
                                    Code = code
                                    Message = msg
                                }

                            // unused bindings in the module's own text
                            // [D:unused-bindings]: signed members exempt at flush
                            let moduleUnused = UnusedTracker()

                            // first declaration per type name: line * came-from-import
                            // — a module refuses a duplicate as a script does
                            // [D:dup-type-decl]
                            let declaredTypes = System.Collections.Generic.Dictionary<string, int * bool>()

                            // helpers: the module's command-reaching functions and
                            // lazy command values so far, in declaration order
                            let rec go
                                (tenv: TypeEnv)
                                (sc: SigContext)
                                (helpers: Map<string, int>)
                                (accBody: (LogicalLine * CheckedStmt) list)
                                (stmts: LogicalLine list)
                                =
                                match stmts with
                                | [] -> Ok(tenv, sc, List.rev accBody)
                                | (ll: LogicalLine) :: tail ->
                                    match checkStatement true (Some sc) mkR childLoader tenv ll with
                                    | Error d ->
                                        // a deeper module's error (File already set)
                                        // propagates unchanged; this module's own error
                                        // takes this module's site
                                        Error {
                                            File = d.File |> Option.orElse (Some absPath)
                                            Line = d.PhysLine
                                            Col = d.PhysCol
                                            Code = d.Code
                                            Message = d.Message
                                        }
                                    | Ok chk ->
                                        let letRhs =
                                            match chk.Kind with
                                            | KLet(_, _, te)
                                            | KLetPat(_, _, te) -> Some te
                                            | _ -> None

                                        let eagerHelper = letRhs |> Option.bind (Check.eagerCommandHelper helpers)
                                        let runsNow = letRhs |> Option.bind (Check.commandRunsNow helpers)

                                        match chk.Kind with
                                        | KType(decl, _) when declaredTypes.ContainsKey decl.Name ->
                                            let firstLine, viaImport = declaredTypes[decl.Name]

                                            at
                                                Codes.duplicate
                                                ll.Head
                                                1
                                                (if viaImport then
                                                     $"type '{decl.Name}' is already provided by the import at line {firstLine}; rename one"
                                                 else
                                                     $"type '{decl.Name}' is already declared at line {firstLine}")
                                        | KType(decl, validator) ->
                                            declaredTypes[decl.Name] <- (ll.Head, false)

                                            go chk.Env sc helpers ((ll, CType(decl, validator)) :: accBody) tail
                                        | KImport lm ->
                                            for tn in lm.TypeNames do
                                                if not (declaredTypes.ContainsKey tn) then
                                                    declaredTypes[tn] <- (ll.Head, true)

                                            go chk.Env sc helpers ((ll, CImport lm) :: accBody) tail
                                        | KLet _
                                        | KLetPat _ when runsNow.IsSome ->
                                            at Codes.import ll.Head 1 (commandAtImport runsNow.Value)
                                        | KLet(name, _, _) when eagerHelper.IsSome ->
                                            at Codes.import ll.Head 1 (helperAtImport name eagerHelper.Value)
                                        | KLetPat _ when eagerHelper.IsSome ->
                                            at Codes.import ll.Head 1 (helperAtImport "f" eagerHelper.Value)
                                        | KLet(name, _, te) ->
                                            // a `pub let` signs itself [D:pub-let]
                                            let sc =
                                                match chk.Export with
                                                | Some sd -> {
                                                    sc with
                                                        Signed = Set.add name sc.Signed
                                                        SigLines = Map.add name sd.Line sc.SigLines
                                                  }
                                                | None -> sc

                                            let sc' = {
                                                sc with
                                                    Implemented = Set.add name sc.Implemented
                                            }

                                            moduleUnused.Feed ll chk

                                            go
                                                chk.Env
                                                sc'
                                                (Check.recordCommandBinding helpers name te)
                                                ((ll, CLet(name, te)) :: accBody)
                                                tail
                                        | KLetPat(pat, schemes, te) ->
                                            let sc' = {
                                                sc with
                                                    Implemented =
                                                        schemes
                                                        |> List.fold (fun s (n, _) -> Set.add n s) sc.Implemented
                                            }

                                            moduleUnused.Feed ll chk
                                            go chk.Env sc' helpers ((ll, CLetPat(pat, te)) :: accBody) tail
                                        | KModule _ ->
                                            at
                                                Codes.import
                                                ll.Head
                                                1
                                                "a file has at most one 'module' marker, and it comes first"
                                        | KCmd _
                                        | KExpr _ ->
                                            at
                                                Codes.moduleDeclaresOnly
                                                ll.Head
                                                1
                                                "a module declares only — 'type' and 'let', no commands or bare expressions"

                            match go baseTenv SigContext.empty Map.empty [] rest with
                            | Error e -> Error e
                            | Ok(finalTenv, sc, moduleBody) ->
                                let mutable deadPrivate = None

                                let lawError =
                                    if not sigContract then
                                        // a binder a member's body never reads refuses the
                                        // module [D:unused-bindings]; an unexported member the
                                        // module never reads refuses it at the importer —
                                        // its test file may be what reads it, and that
                                        // import alone goes through [D:test-sees-private]
                                        let dead, rest =
                                            moduleUnused.Flush sc.Signed true
                                            |> List.partition (fun f -> f.UPrivateMember)

                                        deadPrivate <-
                                            dead |> List.tryHead |> Option.map (fun f -> f.ULine, f.UCol, f.UMessage)

                                        rest |> List.tryHead |> Option.map (fun f -> f.ULine, f.UCol, f.UMessage)
                                    else
                                        None

                                match lawError with
                                | Some(l, c, msg) -> at Codes.unusedBinding l c msg
                                | None ->

                                    // a module's own types (from its Body's decls); what it
                                    // imported crosses only as reachableDefs below, never as
                                    // its own [D:transitive-types]; Members already exclude
                                    // imported ones (those live under Modules[·], not Values)
                                    let typeDefs =
                                        moduleBody
                                        |> List.choose (function
                                            | _, CType(decl, _) ->
                                                Map.tryFind decl.Name finalTenv.Types
                                                |> Option.map (fun d -> decl.Name, d)
                                            | _ -> None)

                                    // the export split [D:pub-let]: `pub let` is the
                                    // export — exported members and declared types'
                                    // constructors cross; the other members stay private
                                    // (carried for the import-of-private error only)
                                    // only a `pub` type crosses [D:pub-types]: its
                                    // name, its definition and its cases
                                    let pubTypes =
                                        moduleBody
                                        |> List.choose (function
                                            // a command signature is no import: its
                                            // types are its whole content
                                            | _, CType(decl, _) when decl.Pub || sigContract -> Some decl.Name
                                            | _ -> None)
                                        |> Set.ofList

                                    let casesOf (defs: (string * TypeDef) list) =
                                        defs
                                        |> List.collect (fun (n, d) ->
                                            match d with
                                            | Union u -> u.Cases |> List.map (fun (c, _) -> c, n)
                                            | Record _ -> [])

                                    let privateTypes =
                                        let hidden = typeDefs |> List.filter (fun (n, _) -> not (pubTypes.Contains n))
                                        (hidden |> List.map (fun (n, _) -> n, n)) @ casesOf hidden

                                    let allCtorNames = casesOf typeDefs |> List.map fst |> Set.ofList
                                    let hiddenDefs = typeDefs |> List.filter (fun (n, _) -> not (pubTypes.Contains n))
                                    let typeDefs = typeDefs |> List.filter (fun (n, _) -> pubTypes.Contains n)
                                    let ctorNames = casesOf typeDefs |> List.map fst |> Set.ofList

                                    // own = declared in this body, a builtin's name
                                    // included — exported, reachable qualified
                                    // (`Doc.Text`); the bare name stays the builtin
                                    // [D:module-builtin-names]
                                    let declared =
                                        moduleBody
                                        |> List.collect (function
                                            | _, CLet(n, _) -> [ n ]
                                            | _, CLetPat(p, _) -> Parser.patLeafNames p
                                            | _ -> [])
                                        |> Set.ofList
                                        |> Set.union ctorNames

                                    let privateCtors = Set.difference allCtorNames ctorNames

                                    let ownMembers =
                                        finalTenv.Values
                                        |> Map.toList
                                        |> List.filter (fun (n, _) -> declared.Contains n)

                                    let members, privateMembers =
                                        ownMembers
                                        |> List.partition (fun (n, _) ->
                                            Set.contains n sc.Signed || Set.contains n ctorNames)

                                    // an imported type reachable from what this module
                                    // exports (a signature, an own type's field or case)
                                    // crosses with it, so an importer can read, show and
                                    // compare the values it receives; it is not this
                                    // module's type (TypeNames: no qualified literal, no
                                    // re-export under this alias) [D:transitive-types]
                                    let reachableFrom
                                        (members: (string * Scheme) list)
                                        (typeDefs: (string * TypeDef) list)
                                        =
                                        let own = typeDefs |> List.map fst |> Set.ofList
                                        let seen = System.Collections.Generic.HashSet<string>(own)

                                        let rec walk (ty: Ty) =
                                            match ty with
                                            | TFun(a, b) ->
                                                walk a
                                                walk b
                                            | TSeq t -> walk t
                                            | TTuple ts -> List.iter walk ts
                                            | TRowVar(_, fields) ->
                                                for _, t in fields do
                                                    walk t
                                            | TNamed(n, args) ->
                                                List.iter walk args

                                                if not (seen.Contains n) && not (Map.containsKey n baseTenv.Types) then
                                                    match Map.tryFind n finalTenv.Types with
                                                    | Some def ->
                                                        seen.Add n |> ignore
                                                        defTys def |> List.iter walk
                                                    | None -> ()
                                            | _ -> ()

                                        and defTys (def: TypeDef) =
                                            match def with
                                            | Record rd -> rd.Fields |> List.map snd
                                            | Union u -> u.Cases |> List.choose snd

                                        for _, sch in members do
                                            walk sch.Ty

                                        for _, def in typeDefs do
                                            defTys def |> List.iter walk

                                        seen
                                        |> Seq.filter (fun n -> not (own.Contains n))
                                        |> Seq.sort
                                        |> List.ofSeq
                                        |> List.choose (fun n ->
                                            Map.tryFind n finalTenv.Types |> Option.map (fun d -> n, d))

                                    let reachableDefs = reachableFrom members typeDefs

                                    let hiddenMembers =
                                        (privateMembers |> List.filter (fun (n, _) -> not (privateCtors.Contains n)))
                                        @ (finalTenv.Values
                                           |> Map.toList
                                           |> List.filter (fun (n, _) -> privateCtors.Contains n))

                                    // the imported types only the internals reach
                                    let hiddenReachable =
                                        let shown = reachableDefs |> List.map fst |> Set.ofList

                                        reachableFrom (members @ hiddenMembers) (typeDefs @ hiddenDefs)
                                        |> List.filter (fun (n, _) -> not (shown.Contains n))

                                    let ownOrigin n =
                                        $"{natural |> Option.defaultValue alias}.{n}@{absPath}"

                                    let originsOf (own: (string * TypeDef) list) (reached: (string * TypeDef) list) =
                                        (own |> List.map (fun (n, _) -> n, ownOrigin n))
                                        @ (reached
                                           // an anonymous shape carries no origin: same-shape
                                           // anonymous types are one type, from any module
                                           // [D:anon-literals]
                                           |> List.filter (fun (n, _) -> not (n.StartsWith "{|"))
                                           |> List.map (fun (n, _) ->
                                               n,
                                               Map.tryFind n finalTenv.TypeOrigins
                                               |> Option.defaultValue (ownOrigin n)))

                                    let loaded = {
                                        Alias = alias
                                        NaturalName = natural |> Option.defaultValue alias
                                        AbsPath = absPath
                                        TypeDefs = typeDefs @ reachableDefs
                                        Members = members
                                        PrivateMembers =
                                            privateMembers |> List.filter (fun (n, _) -> not (privateCtors.Contains n))
                                        PrivateTypes = privateTypes
                                        MemberDocs =
                                            let byLine =
                                                docAttachments rawLines
                                                |> List.map (fun d -> d.Line, d.Doc)
                                                |> Map.ofList

                                            sc.SigLines
                                            |> Map.toList
                                            |> List.choose (fun (n, l) ->
                                                Map.tryFind l byLine |> Option.map (fun d -> n, d))
                                            |> Map.ofList
                                        ModuleDoc = moduleDocOf rawLines
                                        TypeNames = typeDefs |> List.map fst
                                        TypeOrigins = originsOf typeDefs reachableDefs
                                        Body =
                                            (if dropModuleBodies && not sigContract then
                                                 []
                                             else
                                                 moduleBody)
                                        MayRebind = false
                                        DeadPrivate = deadPrivate
                                        PureMembers =
                                            finalTenv.PureBindings
                                            |> Map.toSeq
                                            |> Seq.choose (fun (n, isPure) -> if isPure then Some n else None)
                                            |> Set.ofSeq
                                        Internals = {
                                            Members = hiddenMembers
                                            TypeNames = hiddenDefs |> List.map fst
                                            TypeDefs = hiddenDefs @ hiddenReachable
                                            TypeOrigins = originsOf hiddenDefs hiddenReachable
                                            MemberDocs =
                                                let hidden = hiddenMembers |> List.map fst |> Set.ofList

                                                let lineOf =
                                                    moduleBody
                                                    |> List.choose (function
                                                        | ll, CLet(n, _) when hidden.Contains n -> Some(ll.Head, n)
                                                        | _ -> None)
                                                    |> Map.ofList

                                                docAttachments rawLines
                                                |> List.choose (fun d ->
                                                    Map.tryFind d.Line lineOf |> Option.map (fun n -> n, d.Doc))
                                                |> Map.ofList
                                        }
                                    }

                                    Ok loaded
                    | Ok _ -> notAModule
                    // a `module` line with a misspelled name is a module with
                    // a fault of its own, said as checking the file says it
                    | Error f when Text.RegularExpressions.Regex.IsMatch(first.Text, @"^\s*module\s+[^A-Z\s]") ->
                        let l, c = translate first (defaultArg f.Col 1)

                        Error {
                            File = Some absPath
                            Line = l
                            Col = c
                            Code = f.Code
                            Message = cleanParseDump first f.Message
                        }
                    | Error _ -> notAModule)

// the module-body replayer [D:modules-v1]: evaluate a checked module's Body
// in its own clean env (Self.scriptPath is the module's; process facts ride
// from the entry), exposing a nested import's members as `alias.member` for
// this module's own lets. Returns the module's venv (bindings under bare
// names); the caller exposes this module's Members qualified.
//
// A module's body runs once per program [D:module-once]: keyed by its
// identity, and by the checked Body itself — a reloaded module (the REPL
// re-importing an edited file) is a new body and runs afresh.
let private replayed =
    System.Collections.Generic.Dictionary<string, (LogicalLine * CheckedStmt) list * Eval.Env>()

/// what a `let`, a pattern or a type binds [D:statement-exec] — the part
/// of a statement's effect a module body and a run share; the values, and
/// the names a `let` or a pattern made. None for every other statement
let internal bindsOf (venv: Eval.Env) (stmt: CheckedStmt) : (Eval.Env * (string * Eval.Value) list) option =
    match stmt with
    | CType(decl, validator) -> Some(Eval.declare venv decl validator, [])
    | CLet(name, te) ->
        let v = Eval.eval venv te
        Some(Map.add name v venv, [ name, v ])
    | CLetPat(pat, te) ->
        let bindings = Eval.bindPattern pat (Eval.eval venv te)
        Some(bindings |> List.fold (fun m (n, v) -> Map.add n v m) venv, bindings)
    | CExpr _
    | CCmd _
    | CNoop
    | CImport _ -> None

let private expose (alias: string) (members: (string * Scheme) list) (from: Eval.Env) (into: Eval.Env) =
    members
    |> List.fold
        (fun acc (n, _) ->
            match Map.tryFind n from with
            | Some v -> Map.add $"{alias}.{n}" v acc
            | None -> acc)
        into

let rec replayModule (procFacts: (string * Eval.Value) list) (lm: LoadedModule) : Eval.Env =
    let key = moduleKey lm.AbsPath

    match replayed.TryGetValue key with
    | true, (body, venv) when obj.ReferenceEquals(body, lm.Body) -> venv
    | _ ->
        Session.enterImportGuard lm.NaturalName

        let venv =
            try
                replayModuleBody procFacts lm
            finally
                Session.exitImportGuard ()

        replayed[key] <- (lm.Body, venv)
        venv

and private replayModuleBody (procFacts: (string * Eval.Value) list) (lm: LoadedModule) : Eval.Env =
    let _, mBase0 = moduleBaseEnvs lm.AbsPath
    let mBase = procFacts |> List.fold (fun m (k, v) -> Map.add k v m) mBase0

    let rec replay (mv: Eval.Env) body =
        match body with
        | [] -> mv
        | (_, CImport nested) :: t ->
            let nestedVenv = replayModule procFacts nested
            replay (expose nested.Alias nested.Members nestedVenv mv) t
        | (_, stmt) :: t -> replay (bindsOf mv stmt |> Option.map fst |> Option.defaultValue mv) t

    replay mBase lm.Body

// a session import's values [D:repl-import]: replay the module with the
// session's process facts and bind `Alias.member`, as the runner does
let importInto (venv: Eval.Env) (lm: LoadedModule) : Eval.Env =
    let procFacts =
        [ "Self.pid"; "Self.args"; "Self.stdin"; "Self.entryPath" ]
        |> List.choose (fun k -> Map.tryFind k venv |> Option.map (fun v -> k, v))

    let moduleVenv = replayModule procFacts lm
    expose lm.Alias lm.Members moduleVenv venv

let private memberCountOf (r: Result<LoadedModule, ImportError>) : Result<int, string> =
    match r with
    | Ok lm -> Ok(List.length lm.Members)
    | Error e ->
        let where =
            match e.File with
            | Some f -> $"{quoteData f}:{e.Line}:{e.Col}: "
            | None -> ""

        Error $"{where}{e.Message}"

/// add-time validation for a single fetched module file [D:add-module]:
/// the same loader imports use — is-a-module, the module purity rules, a
/// full typecheck — with imports refused first: a single file vendors as
/// a leaf (a file with imports vendors its closure, [D:add-module-closure]).
/// Returns the member count for the add's report line.
let checkVendoredModule (absPath: string) : Result<int, string> =
    match readImportSource absPath with
    | IAbsent -> Error $"cannot read {absPath}"
    | IUnreadable reason -> Error $"cannot read {absPath}: {reason}"
    | IBadUtf8(l, c) -> Error $"{absPath}:{l}:{c}: invalid UTF-8 — a source file must be UTF-8; this byte is not"
    | ISource raws ->
        if raws |> List.exists (fun l -> l.StartsWith "import ") then
            Error
                "the module imports — a single file vendors as a leaf; vendor a module with imports by its repo path, <host>/<org>/<repo>//<file>@<ref>, so its imports are fetched with it"
        else
            let loads = ModuleLoads()
            // a phantom importer in the same directory: never equal to
            // absPath, so the self-import guard stays quiet
            let phantom = absPath + ".add"

            loadModuleCachedWith false resolver loads [] phantom absPath None
            |> refuseDeadPrivate
            |> memberCountOf

// ---- vendoring a module's closure [D:add-module-closure] ------------------

let private repoSegments (p: string) = p.Split '/' |> List.ofArray

// '.'/'..'/empty segments folded; None when `..` climbs past the root
let private normRepoPath (segs: string list) : string list option =
    (Some [], segs)
    ||> List.fold (fun acc seg ->
        match acc, seg with
        | None, _ -> None
        | Some st, ("" | ".") -> Some st
        | Some [], ".." -> None
        | Some(_ :: t), ".." -> Some t
        | Some st, s -> Some(s :: st))
    |> Option.map List.rev

/// walk a module's imports from its repo path, fetching each file at the
/// same commit: relative imports (every spelling that resolves relative
/// today) join the closure; a `weir:` import, an absolute path and a path
/// escaping the repo root refuse, located at file:line:col. A file is
/// fetched once (a cycle is the loader's error at validation). Returns
/// (repo path, bytes) in discovery order, the entry first.
let walkVendorClosure
    (fetch: string -> Result<byte[], string>)
    (entry: string)
    : Result<(string * byte[]) list, string> =
    match normRepoPath (repoSegments entry) with
    | None
    | Some [] -> Error $"'{quoteData entry}' is not a file inside the repo"
    | Some entrySegs ->
        let entryPath = String.concat "/" entrySegs
        let seen = Collections.Generic.HashSet<string>([ entryPath ])

        let rec go (acc: (string * byte[]) list) (queue: (string * string option) list) =
            match queue with
            | [] -> Ok(List.rev acc)
            | (file, from) :: rest ->
                match fetch file with
                | Error e ->
                    match from with
                    | Some at -> Error $"{quoteData file} (imported at {quoteData at}): {e}"
                    | None -> Error e
                | Ok bytes ->
                    let dirSegs = repoSegments file |> List.take (List.length (repoSegments file) - 1)

                    let rec classify (found: (string * string) list) imports =
                        match imports with
                        | [] -> Ok(List.rev found)
                        | (l, c, p: string) :: t ->
                            let at = $"{file}:{l}:{c}"

                            if p.StartsWith "weir:" then
                                Error
                                    $"{quoteData at}: imports '{quoteData p}' — a weir: import inside a vendored module is not vendored with it (cross-remote vendoring is a current boundary, not a refusal of the idea): inline the dependency, or vendor both and import each from your own code"
                            elif
                                p.StartsWith "/"
                                || p.StartsWith "\\"
                                || (p.Length >= 2 && Char.IsLetter p[0] && p[1] = ':')
                            then
                                Error
                                    $"{quoteData at}: imports the absolute path '{quoteData p}' — a vendored module reaches only files of its own repo, by relative path"
                            else
                                match normRepoPath (dirSegs @ repoSegments p) with
                                | None
                                | Some [] ->
                                    Error
                                        $"{quoteData at}: imports '{quoteData p}', which resolves outside the repo root — a vendored module reaches only files inside its repo"
                                | Some segs -> classify ((String.concat "/" segs, at) :: found) t

                    match classify [] (importsOfSource bytes) with
                    | Error e -> Error e
                    | Ok targets ->
                        let fresh = targets |> List.filter (fun (t, _) -> seen.Add t)
                        go ((file, bytes) :: acc) (rest @ (fresh |> List.map (fun (t, at) -> t, Some at)))

        go [] [ entryPath, None ]

/// the closure's layout [D:add-module-closure]: the common ancestor
/// directory of every file ("" or "a/b/"), so files keep their relative
/// positions under modules/<name>/ and imports need no rewriting
let closureAncestor (paths: string list) : string =
    let dirs =
        paths
        |> List.map (fun p ->
            let segs = repoSegments p
            List.take (List.length segs - 1) segs)

    let rec common (a: string list) (b: string list) =
        match a, b with
        | x :: xs, y :: ys when x = y -> x :: common xs ys
        | _ -> []

    match dirs with
    | [] -> ""
    | d :: ds ->
        match List.fold common d ds with
        | [] -> ""
        | segs -> String.concat "/" segs + "/"

/// add-time validation for a closure written under `dir` [D:add-module-closure]:
/// the entry loads through the normal loader, which checks every file it
/// reaches transitively with the module purity rules (a cycle is its
/// cycle error). Returns the entry's member count.
let checkVendoredClosure (dir: string) (entryRel: string) : Result<int, string> =
    let entryAbs = IO.Path.GetFullPath(IO.Path.Combine(dir, entryRel))
    let loads = ModuleLoads()

    loadModuleCachedWith false resolver loads [] (entryAbs + ".add") entryAbs None
    |> refuseDeadPrivate
    |> memberCountOf

// where a file's imports resolve from: its real location, through a
// symlink [D:init-import] — a linked dotfile or ~/bin script finds its
// neighbours. Self.scriptPath keeps the link [D:script-path]
let importAnchor (path: string) : string =
    let full = IO.Path.GetFullPath path

    try
        match IO.FileInfo(full).ResolveLinkTarget true with
        | null -> full
        | target -> target.FullName
    with _ ->
        full

// the DAG before the check [D:parallel-imports]: the entry's import
// lines, transitively, in the sequential loader's order (depth-first,
// lines top to bottom) — each module's first site, the chain at it, its
// imports — each handed to the loads' workers as soon as its own imports
// are known (post-order: a leaf checks while the walk goes on). A cycle
// makes no node and taints every module on the path reaching it, and so
// does a module importing a tainted one; a missing, unreadable or
// malformed import makes no node either: those modules stay with the
// loader's own path, which reports them as it always did. Sources are
// read once, for the check to take; an entry that cannot be read
// schedules nothing.
let private discoverImports (mkR: TypeEnv -> Parser.Resolver) (loads: ModuleLoads) (entryAbs: string) : unit =
    match
        (if importWorkerBound > 1 then
             (loads.Prepare entryAbs).Body
         else
             None)
    with
    | Some(_, Ok entryLines) ->
        let r = mkR (moduleBaseTypeEnv entryAbs)

        let sitesOf (lls: LogicalLine list) : (string * string option) list =
            lls
            |> List.choose (fun ll ->
                if ll.Text.TrimStart().StartsWith "import" then
                    match
                        (try
                            Some(Parser.parseLineFull r ll.Text)
                         with _ ->
                             None)
                    with
                    | Some(Ok(SImport(p, _, alias))) -> Some(p, alias |> Option.map fst)
                    | _ -> None
                else
                    None)

        let visited = Collections.Generic.HashSet<string>()
        let tainted = Collections.Generic.HashSet<string>()

        // the importer's dep keys, or None once it reaches a cycle
        let rec visit (chain: string list) (importerAbs: string) (importerKey: string) (lls: LogicalLine list) =
            let deps = ResizeArray<string>()
            let mutable taint = false

            for path, alias in sitesOf lls do
                try
                    let reached = resolveImportPathRaw importerAbs path
                    let key = moduleKey reached
                    let absPath = if key = realPath reached then reached else key

                    if
                        vendoredNameFault path
                        || (vendoredFault importerAbs path).IsSome
                        || key = importerKey
                    then
                        ()
                    elif List.contains key chain then
                        chain |> List.iter (tainted.Add >> ignore)
                        taint <- true
                    elif visited.Contains key then
                        if tainted.Contains key then taint <- true else deps.Add key
                    else
                        visited.Add key |> ignore

                        match (loads.Prepare absPath).Body with
                        | Some(_, Ok mlls) ->
                            match visit (key :: chain) absPath key mlls with
                            | Some childDeps ->
                                deps.Add key

                                loads.Schedule [
                                    key,
                                    absPath,
                                    childDeps,
                                    fun () -> loadModuleCachedWith false mkR loads chain importerAbs path alias
                                ]
                            | None -> taint <- true
                        | _ -> ()
                with _ ->
                    ()

            if taint || tainted.Contains importerKey then
                tainted.Add importerKey |> ignore
                None
            else
                Some(List.ofSeq deps)

        visit [ entryAbs ] entryAbs (moduleKey entryAbs) entryLines |> ignore
    | _ -> ()

// the vendored module a path lies in: the name under `.weir/modules/`
let private vendoredName (absPath: string) : string option =
    let norm = absPath.Replace('\\', '/')

    match norm.LastIndexOf "/.weir/modules/" with
    | -1 -> None
    | i ->
        let rest = norm.Substring(i + "/.weir/modules/".Length)

        let first =
            match rest.IndexOf '/' with
            | -1 -> rest
            | j -> rest.Substring(0, j)

        Some(
            if first.EndsWith ".weir" then
                first.Substring(0, first.Length - 5)
            else
                first
        )

// an error inside a vendored module is seldom the importer's to fix: the
// copy may predate this weir, and the repair is to fetch it again
// [D:vendored-stale]
let private namingVendored (r: Result<LoadedModule, ImportError>) : Result<LoadedModule, ImportError> =
    r
    |> Result.mapError (fun e ->
        match e.File |> Option.bind vendoredName with
        | Some name when not (e.Message.Contains "weir module update") -> {
            e with
                Message =
                    e.Message
                    + $" — this is inside the vendored module '{name}', which may have been written for an older weir: `weir module update {Contracts.shellWord name}` fetches it again (`{Contracts.shellWord name}@<ref>` for a commit or a tag)"
          }
        | _ -> e)

// a file's import loader [D:modules-v1]: imports resolve against the
// importing file; one cache per loader dedups a diamond, the chain catches
// a cycle. The REPL init file uses it too [D:init-import]
// mkR is the importer's own resolver: a check reads an imported module
// under assumeResolver exactly as it reads the importing file, the runner
// under the hard one [D:assume-resolver]
let fileImportLoader (mkR: TypeEnv -> Parser.Resolver) (importingAbsPath: string) : ImportLoader =
    let loads = ModuleLoads()
    // the DAG is discovered at the first import line, not at creation: a
    // script with no imports pays nothing [D:parallel-imports]
    let discovered = lazy (discoverImports mkR loads importingAbsPath)

    // a test file sees the whole of a module it imports by path, never of
    // a vendored one [D:test-sees-private]
    let isTest = (IO.Path.GetFileName importingAbsPath).EndsWith ".test.weir"

    fun p _ alias ->
        discovered.Force()

        let lm =
            loadModuleCachedWith false mkR loads [ importingAbsPath ] importingAbsPath p alias
            |> namingVendored

        // vendored is where the file lies, however the import spells it
        let vendored =
            p.StartsWith "weir:"
            || (match lm with
                | Ok m -> (vendoredName m.AbsPath).IsSome
                | Error _ -> false)

        if isTest && not vendored then
            lm |> Result.map withInternals
        else
            refuseDeadPrivate lm

// the session import loader [D:repl-import]: the prompt and -e resolve an
// import against the session cwd at the moment it runs — a phantom
// importer in that directory (never a file, so the self-import guard stays
// quiet). A fresh cache per import, so a re-import re-reads the file
let sessionImportLoader: ImportLoader =
    fun p _ alias ->
        let phantom = IO.Path.Combine(Session.Cwd(), "(session)")

        loadModuleCachedWith false resolver (ModuleLoads()) [] phantom p alias
        |> namingVendored
        |> refuseDeadPrivate

// the no-import loader: a form with no place for an import statement (an
// #infer source, a completion repair, a test harness) refuses it
let scriptOnlyImport: ImportLoader =
    fun _ _ _ ->
        Error {
            File = None
            Line = 0
            Col = 0
            Code = Codes.formPosition
            Message = "import is a statement of its own — not available here"
        }
