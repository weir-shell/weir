module Weir.Extern

open System
open System.IO

// the PATH listing, behind a lock: module checks resolve heads on worker
// threads [D:parallel-imports]
let mutable private cache: Set<string> option = None
let private cacheGate = obj ()

// per-program resolution memo [D:head-word-bound]: exists() is called once
// per command head; without it a bareword ';'-spine (20k identical heads)
// rescans PATH×PATHEXT each time — ~20s on POSIX / >800s on Windows.
// Memoise the scan result per name — O(1) amortised per distinct program,
// while a one-command line still pays a single scan (not the full-PATH
// enumeration names() does for completion). ConcurrentDictionary: heads
// resolve off worker threads. Cleared with the name cache so a mid-run
// PATH change is seen after refresh().
let mutable private existsCache =
    System.Collections.Concurrent.ConcurrentDictionary<string, bool>()

let refresh () =
    lock cacheGate (fun () -> cache <- None)
    existsCache <- System.Collections.Concurrent.ConcurrentDictionary<string, bool>()

// Windows resolves a bare `git` to `git.exe` via PATHEXT; the name
// as-given always wins first. POSIX: the empty list — names resolve
// as themselves only. [D:windows-v1]
let private pathExtsOf (value: string option) : string list = PathLookup.extsOf value

// a script's command, found as a shell finds it [D:one-path-walk]: every
// PATH entry counts, a relative one read from where the child starts —
// the session's directory — and a file need only exist
let private shellRule: PathLookup.Rule = {
    Anchor = Some Session.resolve
    Executable = false
}

// the file a command name starts [D:spawn-one-lookup]: the same walk, to
// the first entry holding a file that can run, a relative entry read from
// the directory the child starts in
let private startRule (cwd: string option) : PathLookup.Rule = {
    Anchor =
        Some(
            match cwd with
            | Some dir -> fun p -> Path.GetFullPath(p, dir)
            | None -> Session.resolve
        )
    Executable = true
}

let private pathExts () : string list =
    pathExtsOf (Environment.GetEnvironmentVariable "PATHEXT" |> Option.ofObj)

let private pathDirsOf (value: string) = PathLookup.dirsOf value

let private envPath () : string =
    Environment.GetEnvironmentVariable "PATH"
    |> Option.ofObj
    |> Option.defaultValue ""

let private pathDirs () = pathDirsOf (envPath ())

// the env a command runs with, as pairs applied in order (the `within env`
// layers outer-first, then its own NAME=value prefix): the last pair for a
// name wins, compared as the platform's env does
let private lastPair (pairs: (string * string) list) (name: string) : string option =
    let cmp =
        if OperatingSystem.IsWindows() then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    pairs
    |> List.rev
    |> List.tryFind (fun (k, _) -> cmp.Equals(k, name))
    |> Option.map snd

let private isPathyName (prog: string) =
    prog.Contains '/'
    || (OperatingSystem.IsWindows() && (prog.Contains '\\' || prog.Contains ':'))

let private extsUnder (pairs: (string * string) list) : string list =
    match lastPair pairs "PATHEXT" with
    | Some v -> pathExtsOf (Some v)
    | None -> pathExts ()

/// the PATH a command's env sets, when it differs from weir's own — None
/// means the child searches the PATH weir resolves on [D:overlay-path]
let overlayPath (pairs: (string * string) list) : string option =
    lastPair pairs "PATH" |> Option.filter (fun v -> v <> envPath ())

/// the file a bare program name starts [D:spawn-one-lookup], on the PATH
/// its env sets, else weir's own (and the env's PATHEXT on Windows): the
/// name as-given first in each dir, then each extension; a relative entry
/// reads from `cwd`, where the child starts — None is the session's
let resolveOn (cwd: string option) (pairs: (string * string) list) (prog: string) : string option =
    let pathValue = lastPair pairs "PATH" |> Option.defaultWith envPath
    PathLookup.find (startRule cwd) (extsUnder pairs) (pathDirsOf pathValue) prog

/// the file a command head names [D:path-which]: a bare name on the
/// PATH its env sets, else weir's own — the spawn's rule [D:overlay-path]
/// — and a path-like name is itself when it exists; PATHEXT on Windows
let which (pairs: (string * string) list) (prog: string) : string option =
    if prog = "" || prog.Contains '\000' then
        None
    elif isPathyName prog then
        let exts = extsUnder pairs
        PathLookup.fileOrExt shellRule exts (Session.resolve prog)
    else
        resolveOn None pairs prog

let names () : Set<string> =
    lock cacheGate (fun () ->
        match cache with
        | Some s -> s
        | None ->
            let exts = pathExts ()

            let s =
                pathDirs ()
                |> Seq.collect (fun dir ->
                    try
                        Directory.EnumerateFiles dir |> Seq.map Path.GetFileName
                    with _ ->
                        Seq.empty)
                |> Seq.collect (fun name ->
                    // a PATHEXT file answers to its bare name too
                    match
                        exts
                        |> List.tryFind (fun e -> name.EndsWith(e, StringComparison.OrdinalIgnoreCase))
                    with
                    | Some e -> [ name; name.Substring(0, name.Length - e.Length) ]
                    | None -> [ name ])
                |> Set.ofSeq

            cache <- Some s
            s)

let isPathy (prog: string) = isPathyName prog

/// the spawn-side resolution [D:windows-s2]: CreateProcess appends only
/// .exe to a bare name — a .bat/.cmd (any PATHEXT) implementation needs
/// its real file name handed over. Walks PATH per-dir: the name
/// as-given first (the stated rule), then each PATHEXT in order.
/// POSIX callers never need it (resolveProg passes bare names through).
let resolveFile (prog: string) : string option =
    PathLookup.find shellRule (pathExts ()) (pathDirs ()) prog

// the programs a statement tests for itself [D:path-has]: a statement
// that asks `Path.has "apt"` may name `apt`, wherever it is not installed
let private assumed =
    new System.Threading.ThreadLocal<Set<string>>(fun () -> Set.empty)

/// the programs the statement being checked tests for with `Path.has` or
/// `Path.which`; until the next statement's set replaces it
let assume (names: Set<string>) : unit = assumed.Value <- names

let exists (prog: string) : bool =
    // parse-time NUL guard [D:nul-path]: a NUL-bearing head is not a real
    // program, so it is not-found — this returns before Session.resolve,
    // whose raise would abort the process here (the parse resolver runs
    // outside the runtime try). The classifier then emits its ordinary
    // located missing-command diagnostic instead of a SIGABRT. The
    // run-time raise still guards every other Session.resolve caller.
    if prog.Contains '\000' then
        false
    elif assumed.Value.Contains prog then
        true
    elif isPathy prog then
        (PathLookup.fileOrExt shellRule (pathExts ()) (Session.resolve prog)).IsSome
    else
        // per-program memo (not names()): a distinct name pays one scan
        // then hits the cache; a one-command line does not enumerate all
        // of PATH. Live per-name scan, so a file created after refresh()
        // is still seen on its first query [D:head-word-bound].
        existsCache.GetOrAdd(prog, fun p -> (PathLookup.find shellRule (pathExts ()) (pathDirs ()) p).IsSome)

/// `exists` under a command's env [D:overlay-path]: a PATH the env sets
/// is the one searched, else weir's own
let existsUnder (pairs: (string * string) list) (prog: string) : bool =
    if prog.Contains '\000' || isPathy prog then
        exists prog
    else
        match overlayPath pairs with
        | Some _ -> (resolveOn None pairs prog).IsSome
        | None -> exists prog
