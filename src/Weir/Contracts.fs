module Weir.Contracts

// External contracts [D:contracts-spine]: vendored, pinned artifacts
// that constrain what the checker accepts and contribute nothing at
// run time. Four properties, each load-bearing: vendored (checked in
// under .weir/, never fetched during check), pinned (exact identity,
// no ranges — pairwise comparisons, not a dependency graph), check-time
// only (deleting every contract leaves every script running
// identically), declared not discovered (a .weir/ directory's mere
// existence never changes how a file checks).
//
// The first customer is YAML schemas [D:yaml-schemas]; command
// signatures and remote modules inherit this spine.

open System
open System.IO
open System.Runtime.InteropServices
open Weir.Ast
open Weir.Types

// ---- the path/name boundary [D:lockfile-confinement] -----------------------
// A path that came from outside (a lock entry, an `--as` name) is joined
// with a base and then used; a hostile or fat-fingered value must not
// reach a write/read outside `.weir/`. Two guards, one copy each — the
// confining join (Path.under's lexical core, Session-free so it lives
// here, before Builtins) and the plain-name validator (`module add`'s
// rule, shared with `schema add`/`sig`/`schema types`).

/// absolute/rooted on any platform — refused by shape, the safe
/// direction (a script must confine identically on Linux and Windows).
/// Mirrors Builtins.absoluteShaped [D:path-under]; kept here so the lock
/// read (before Builtins) can confine.
let private absoluteShapedPath (p: string) : bool =
    p.StartsWith "/"
    || p.StartsWith "\\"
    || (p.Length >= 2 && System.Char.IsLetter p[0] && p[1] = ':')

/// the confining join, Path.under's lexical core [D:path-under]: join
/// `rel` under an already-resolved `root` and return the confined
/// absolute path, or Error when `rel` escapes (absolute, or `..` past the
/// base). Purely textual — GetFullPath never touches disk, so a symlink
/// out is textually under (the same bound Path.under states). `root` is
/// resolved by the caller (weirDir is already absolute).
let confineUnder (root: string) (rel: string) : Result<string, string> =
    if absoluteShapedPath rel then
        Error $"'{rel}' is an absolute path — it must be a relative path under the base"
    else
        let baseDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath root)
        let joined = Path.GetFullPath(Path.Combine(baseDir, rel))
        let sep = string Path.DirectorySeparatorChar
        let prefix = if baseDir.EndsWith sep then baseDir else baseDir + sep

        // segment-wise, never prefix-string-wise (`/safe/uploads-evil`
        // starts with `/safe/uploads` and is not under it)
        if joined = baseDir || joined.StartsWith prefix then
            Ok joined
        else
            Error $"'{rel}' escapes the base — it must stay under it"

// ---- symlink-resolving confinement [D:lockfile-symlink-confinement] ---------
// confineUnder is purely lexical — GetFullPath normalizes `..` without
// touching disk, so a symlink out (an intermediate dir like `.weir/schemas`
// → outside, or a final component that is itself a link) escapes a
// lexically-clean path. This layer resolves the real filesystem object and
// requires it under the real root, closing DA-04.

/// segment-wise containment of an already-resolved path under an
/// already-resolved root — the same rule confineUnder's textual check uses
/// (`/safe/uploads-evil` is not under `/safe/uploads`), applied to real
/// paths. Both arguments are absolute; the empty tail (path == root) is in.
let private underResolved (realRoot: string) (realPath: string) : bool =
    let root = Path.TrimEndingDirectorySeparator realRoot
    let sep = string Path.DirectorySeparatorChar
    let prefix = if root.EndsWith sep then root else root + sep
    realPath = root || realPath.StartsWith prefix

/// the real path a read or a write of `path` reaches
/// [D:lockfile-symlink-confinement]: each component that exists is taken as
/// the filesystem holds it, so a link is followed wherever on the way it
/// sits — also above a real directory — and the components past the last
/// existing one are appended as written. Nothing on disk is created.
/// `path` is absolute and lexically normalized (confineUnder's output).
/// A component that does not exist ends the walk: the rest is one join,
/// whatever its length [D:lock-path-bounds]
let private resolveExistingPrefix (path: string) : Result<string, string> =
    let seps = [| Path.DirectorySeparatorChar; Path.AltDirectorySeparatorChar |]

    let segsOf (p: string) =
        p.Split(seps, StringSplitOptions.RemoveEmptyEntries)

    let pending = Collections.Generic.Stack<string>()

    let push (segs: string[]) =
        for i in segs.Length - 1 .. -1 .. 0 do
            pending.Push segs[i]

    let root = Path.GetPathRoot path
    push (segsOf (path.Substring root.Length))

    let mutable cur = root
    let mutable hops = 0
    let mutable result = None

    while result.IsNone do
        if pending.Count = 0 then
            result <- Some(Ok cur)
        else
            match pending.Pop() with
            | "." -> ()
            | ".." ->
                match Directory.GetParent cur with
                | null -> ()
                | parent -> cur <- parent.FullName
            | seg ->
                let next = Path.Combine(cur, seg)

                let target =
                    try
                        FileInfo(next).LinkTarget
                    with _ ->
                        null

                if not (isNull target) then
                    hops <- hops + 1

                    // the kernel's own bound on a chain of links
                    if hops > 40 then
                        result <- Some(Error $"'{path}': too many symbolic links on the way")
                    elif Path.IsPathRooted target then
                        let targetRoot = Path.GetPathRoot target
                        cur <- targetRoot
                        push (segsOf (target.Substring targetRoot.Length))
                    else
                        push (segsOf target)
                elif File.Exists next || Directory.Exists next then
                    cur <- next
                else
                    // nothing is here, so no link is below it; a `..` a link
                    // left pending folds as if the missing names were made
                    let rest = Array.append [| next |] (pending.ToArray())

                    // a join the platform cannot hold (Windows: past its
                    // length limit) names no file [D:lock-path-bounds]
                    result <-
                        Some(
                            try
                                Ok(Path.GetFullPath(String.Join(string Path.DirectorySeparatorChar, rest)))
                            with
                            | :? IOException
                            | :? ArgumentException
                            | :? NotSupportedException ->
                                Error $"'{Weir.Types.quoteData path}' is not a path this platform takes"
                        )

    result.Value

/// `path` with every link on its way followed, in one walk from the root
/// [D:lock-link-anywhere]; a path whose links loop is returned as written
let realPath (path: string) : string =
    match resolveExistingPrefix path with
    | Ok real -> real
    | Error _ -> path

// the vendor root is a directory of its own: were `.weir` a link, the
// confinement would hold inside whatever it points at (`.git`, say)
let private linkedDir (dir: string) : bool =
    try
        not (isNull (DirectoryInfo(Path.TrimEndingDirectorySeparator dir).LinkTarget))
    with _ ->
        false

let private linkedRootRefusal (dir: string) : string =
    $"'{Weir.Types.quoteData dir}' is a symbolic link — the vendor directory is a directory of its own; this checkout was tampered with"

/// the real-path confinement [D:lockfile-symlink-confinement]: `dest` is
/// already lexically confined under `root` (confineUnder ran), but a
/// symlink on the way — an intermediate dir or the final component — can
/// still redirect the actual object outside. Resolve both the root and the
/// destination's existing prefix to their real paths and require the
/// destination under the root. The final component is checked too: if it
/// exists as a link out, the walk follows it and the check fails.
let confineRealUnder (root: string) (dest: string) : Result<string, string> =
    if linkedDir root then
        Error(linkedRootRefusal root)
    else
        // resolve both sides through their existing prefixes: a not-yet-created
        // root (the add fallback, a fresh tree) resolves to its lexical self —
        // there is no symlink to follow when nothing exists, so confinement
        // matches the lexical result until a real symlinked component appears.
        match resolveExistingPrefix root, resolveExistingPrefix dest with
        | Error e, _
        | _, Error e -> Error e
        | Ok realRoot, Ok realDest ->
            if underResolved realRoot realDest then
                Ok dest
            else
                Error
                    $"'{dest}' resolves through a symlink to outside .weir/ — the real object escapes the vendor directory"

/// an I/O failure's reason, for a `cannot …` refusal
let ioReason (ex: exn) : string =
    match ex with
    | :? UnauthorizedAccessException -> "permission denied"
    | _ -> Weir.Types.quoteData ex.Message

// ---- whole-file swap and the .weir/ writer lock [D:weir-dir-lock] ----------

/// the whole-file swap File.writeAtomic and the .weir/ writers share
/// [D:write-integrity]: the payload lands in a same-directory exclusive
/// temp, is fsynced, and renames over the target — a reader sees the
/// complete old file or the complete new one, never a window, and a
/// signal mid-write leaves the old file whole
module AtomicFile =
    [<Literal>]
    let private O_CLOEXEC_LINUX = 0x80000

    [<Literal>]
    let private O_CLOEXEC_MACOS = 0x1000000

    [<DllImport("libc", SetLastError = true)>]
    extern int private ``open``(string pathname, int flags, int mode)

    [<DllImport("libc", SetLastError = true)>]
    extern int private fsync(int fd)

    [<DllImport("libc", SetLastError = true)>]
    extern int private flock(int fd, int operation)

    // a read-only fd on a directory (O_RDONLY = 0), None when it cannot open
    let private openDir (dir: string) : Microsoft.Win32.SafeHandles.SafeFileHandle option =
        let flags =
            if OperatingSystem.IsMacOS() then
                O_CLOEXEC_MACOS
            else
                O_CLOEXEC_LINUX

        match ``open`` (dir, flags, 0) with
        | fd when fd >= 0 -> Some(new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, true))
        | _ -> None

    let fsyncDir (dir: string) : unit =
        match openDir dir with
        | Some h ->
            use h = h
            fsync (int (h.DangerousGetHandle())) |> ignore
        | None -> ()

    /// the file a write lands in: a symlink's target, not the link
    let resolveTarget (path: string) : string =
        let fi = FileInfo path

        if fi.Exists then
            match fi.ResolveLinkTarget true with
            | null -> path
            | t -> t.FullName
        else
            path

    /// replace `target` (already resolved) with `payload`; the temp is
    /// born with `mode` [D:private-temp]
    let replaceBytes (target: string) (payload: byte[]) (mode: UnixFileMode option) (allowInPlace: bool) : unit =
        let dir =
            match Path.GetDirectoryName target with
            | "" -> "."
            | d -> d

        // a SIGKILL mid-temp strands one dot-temp; the next writer to the
        // same target sweeps stale twins — age-keyed, never pid-keyed
        // (containers renumber pids across namespaces)
        for stale in Directory.EnumerateFiles(dir, $".{Path.GetFileName target}.weir-tmp-*") do
            try
                if DateTime.UtcNow - File.GetLastWriteTimeUtc stale > TimeSpan.FromMinutes 10.0 then
                    File.Delete stale
            with _ ->
                ()

        let tmp =
            Path.Combine(dir, $".{Path.GetFileName target}.weir-tmp-{Environment.ProcessId}-{Path.GetRandomFileName()}")

        try
            let opts =
                FileStreamOptions(Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None)

            mode |> Option.iter (fun m -> opts.UnixCreateMode <- Nullable m)

            (use fs = new FileStream(tmp, opts)
             fs.Write(payload, 0, payload.Length)
             fs.Flush true)

            mode |> Option.iter (fun m -> File.SetUnixFileMode(tmp, m))

            if OperatingSystem.IsWindows() then
                // a reader holding the target without FILE_SHARE_DELETE makes
                // the rename throw — bounded backoff, never on not-found
                let rec move attempt =
                    try
                        File.Move(tmp, target, true)
                    with :? IOException as e when
                        not (e :? DirectoryNotFoundException)
                        && not (e :? FileNotFoundException)
                        && attempt < 6 ->
                        Threading.Thread.Sleep(5 <<< attempt)
                        move (attempt + 1)

                move 0
            else
                try
                    File.Move(tmp, target, true)
                    fsyncDir dir
                // EBUSY: the target is a mount point (a file bind-mounted
                // into a container), which no rename can replace — its
                // bytes are rewritten in place instead, the one write that
                // is not atomic [D:mountpoint-write]. Only for a target the
                // caller named itself: one reached through a link may be
                // another's mount point, which the rename could never touch
                with :? IOException as e when e.HResult = 16 && File.Exists target && allowInPlace ->
                    (use fs = new FileStream(target, FileMode.Truncate, FileAccess.Write, FileShare.None)
                     fs.Write(payload, 0, payload.Length)
                     fs.Flush true)

                    File.Delete tmp
        with e ->
            (try
                File.Delete tmp
             with _ ->
                 ())

            raise e

    /// replace a file (through a symlink to its target), keeping its mode
    let replaceFile (path: string) (payload: byte[]) : unit =
        // the rename writes through a link; the in-place fallback never
        // does [D:mountpoint-write]
        let allowInPlace =
            try
                isNull (FileInfo(path).LinkTarget)
            with _ ->
                false

        let target = resolveTarget path

        let mode =
            if not (OperatingSystem.IsWindows()) && File.Exists target then
                Some(File.GetUnixFileMode target)
            else
                None

        replaceBytes target payload mode allowInPlace

    let private lockWaitMs = 60000L

    /// run `f` holding the .weir/ writer lock [D:weir-dir-lock]: every
    /// read-modify-write of lock.json and a vendored file runs under it,
    /// so parallel adds serialize instead of losing entries. The lock is
    /// on the directory holding `.weir/` (it exists before the first add
    /// creates `.weir/`): Unix an flock on its fd, released by the kernel
    /// at exit; Windows a share-exclusive `.weir.lock` there, deleted on
    /// close. A directory that will not open runs unlocked.
    let withWeirDirLock (weirDir: string) (f: unit -> Result<'a, string>) : Result<'a, string> =
        // a file under .weir/ that will not read, write or delete is a
        // refusal, never an escaping exception
        let f () =
            try
                f ()
            with
            | :? UnauthorizedAccessException
            | :? IOException as ex ->
                Error $"cannot update '{Weir.Types.quoteData weirDir}': {Weir.Types.quoteData ex.Message}"

        let parent =
            match Path.GetDirectoryName(Path.GetFullPath weirDir) with
            | null
            | "" -> "."
            | d -> d

        let timedOut =
            Error
                $"another weir is updating {Weir.Types.quoteData weirDir} — waited {lockWaitMs / 1000L}s for its lock; nothing was written, retry when it finishes"

        let sw = Diagnostics.Stopwatch.StartNew()

        if OperatingSystem.IsWindows() then
            let path = Path.Combine(parent, ".weir.lock")

            let rec acquire () =
                let attempt =
                    try
                        Ok(
                            new FileStream(
                                path,
                                FileMode.OpenOrCreate,
                                FileAccess.ReadWrite,
                                FileShare.None,
                                1,
                                FileOptions.DeleteOnClose
                            )
                        )
                    with
                    | :? UnauthorizedAccessException
                    | :? DirectoryNotFoundException -> Error false
                    | :? IOException -> Error true

                match attempt with
                | Ok fs -> Ok(Some fs)
                | Error false -> Ok None
                | Error true when sw.ElapsedMilliseconds < lockWaitMs ->
                    Threading.Thread.Sleep 25
                    acquire ()
                | Error true -> Error()

            match acquire () with
            | Error() -> timedOut
            | Ok held ->
                try
                    f ()
                finally
                    held |> Option.iter (fun fs -> fs.Dispose())
        else
            match openDir parent with
            | None -> f ()
            | Some h ->
                use h = h
                let fd = int (h.DangerousGetHandle())
                let LOCK_EX, LOCK_NB = 2, 4
                let EINTR = 4
                let EWOULDBLOCK = if OperatingSystem.IsLinux() then 11 else 35

                // false: timed out; a filesystem without flock runs unlocked
                let rec acquire () =
                    if flock (fd, LOCK_EX ||| LOCK_NB) = 0 then
                        true
                    else
                        match Marshal.GetLastPInvokeError() with
                        | e when e = EINTR -> acquire ()
                        | e when e = EWOULDBLOCK && sw.ElapsedMilliseconds < lockWaitMs ->
                            Threading.Thread.Sleep 25
                            acquire ()
                        | e when e = EWOULDBLOCK -> false
                        | _ -> true

                // closing the fd releases the lock
                if acquire () then f () else timedOut

/// POSIX open(2) with O_NOFOLLOW on the final component, the TOCTOU-tight
/// write [D:lockfile-symlink-confinement]: the parent is realpath-verified
/// under root by the caller, and O_NOFOLLOW makes the kernel refuse if the
/// final name is a symlink — so the check and the open refer to the same
/// object with no replacement window on the leaf. Unix only; the Windows
/// path falls back to the realpath preflight (its residual window is
/// stated in the ledger).
module private Posix =
    // the whole open(2) flag set is per-OS [D:lockfile-symlink-confinement]:
    // O_WRONLY agrees (0x0001) but O_CREAT/O_TRUNC/O_NOFOLLOW differ between
    // Linux and macOS/BSD (fcntl.h). Branching only O_NOFOLLOW would leave
    // the Linux O_CREAT (0x0040) / O_TRUNC (0x0200) meaning the wrong bits
    // on macOS (O_ASYNC / O_CREAT), so a re-write over a longer existing
    // file is never truncated — stale trailing bytes break the
    // restore-repair hash. writeFlags () ORs the correct set for the
    // running OS.
    [<Literal>]
    let private O_WRONLY = 0x0001 // same on Linux and macOS

    [<Literal>]
    let private O_CREAT_LINUX = 0x0040

    [<Literal>]
    let private O_TRUNC_LINUX = 0x0200

    [<Literal>]
    let private O_NOFOLLOW_LINUX = 0x20000

    [<Literal>]
    let private O_CREAT_MACOS = 0x0200

    [<Literal>]
    let private O_TRUNC_MACOS = 0x0400

    [<Literal>]
    let private O_NOFOLLOW_MACOS = 0x0100

    [<DllImport("libc", SetLastError = true)>]
    extern int private ``open``(string pathname, int flags, int mode)

    // set the mode on the already-open fd [D:lockfile-symlink-confinement]:
    // libc open(2) is variadic (mode_t is a `...` arg), and on ARM64 macOS
    // a variadic trailing arg travels on the stack — the fixed-signature
    // `open` P/Invoke above passes mode positionally, supplying garbage
    // there, so the leaf lands with a wrong/zero mode and a later
    // File.ReadAllBytes hits Permission denied. fchmod is non-variadic
    // (two fixed args), so its P/Invoke is register-exact on every ABI;
    // applied to the fd already held it re-follows nothing — the
    // O_NOFOLLOW leaf confinement stands.
    [<DllImport("libc", SetLastError = true)>]
    extern int private fchmod(int fd, int mode)

    [<DllImport("libc", SetLastError = true)>]
    extern int private close(int fd)

    let private writeFlags () =
        if OperatingSystem.IsMacOS() then
            O_WRONLY ||| O_CREAT_MACOS ||| O_TRUNC_MACOS ||| O_NOFOLLOW_MACOS
        else
            O_WRONLY ||| O_CREAT_LINUX ||| O_TRUNC_LINUX ||| O_NOFOLLOW_LINUX

    /// write bytes creating/truncating the final component, refusing to
    /// follow a symlinked leaf (ELOOP). Returns Error on any libc failure,
    /// naming the leaf — the caller turns that into the located refusal.
    let writeNoFollow (path: string) (bytes: byte[]) : Result<unit, string> =
        let fd = ``open`` (path, writeFlags (), 0o644)

        if fd < 0 then
            let err = Marshal.GetLastWin32Error()
            // ELOOP (40 on Linux, 62 on macOS) is the symlinked-leaf refusal
            Error $"cannot open '{path}' without following symlinks (errno {err})"
        else
            // nail the mode on the open fd before writing [D:lockfile-symlink-confinement]:
            // the variadic-open mode arg is unreliable on ARM64 macOS, so the
            // 0o644 passed above may not have taken — fchmod on the fd we hold
            // makes the leaf 0o644 regardless (no re-follow; the O_NOFOLLOW
            // confinement already fixed which object this fd names).
            fchmod (fd, 0o644) |> ignore

            try
                use fs =
                    new FileStream(new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint fd, true), FileAccess.Write)

                fs.Write(bytes, 0, bytes.Length)
                Ok()
            with ex ->
                Error $"cannot write '{Weir.Types.quoteData path}': {Weir.Types.quoteData ex.Message}"

/// write `bytes` to `dest`, which is confined under `root`
/// [D:lockfile-symlink-confinement]. The parent directory is realpath-
/// verified under root; on Unix the leaf is opened O_NOFOLLOW so a
/// symlinked final component is refused by the kernel at open time (check
/// and write name the same object). On Windows the realpath preflight
/// stands alone (residual window stated in the ledger).
let writeConfined (root: string) (dest: string) (bytes: byte[]) : Result<unit, string> =
    let parent = Path.GetDirectoryName dest

    // the parent must resolve under root — an intermediate symlink out is
    // caught here even when the leaf does not yet exist
    confineRealUnder root parent
    // and the leaf, if it already exists as a link out, is caught too
    |> Result.bind (fun _ -> confineRealUnder root dest)
    |> Result.bind (fun _ ->
        try
            Directory.CreateDirectory parent |> ignore
        with _ ->
            ()

        if OperatingSystem.IsWindows() then
            try
                File.WriteAllBytes(dest, bytes)
                Ok()
            with ex ->
                Error $"cannot write '{Weir.Types.quoteData dest}': {Weir.Types.quoteData ex.Message}"
        else
            Posix.writeNoFollow dest bytes)

/// the confinement a whole-file replace asks, with nothing written: the
/// parent resolves under root, and a leaf that is a link is refused
let confinedLeaf (root: string) (dest: string) : Result<unit, string> =
    confineRealUnder root (Path.GetDirectoryName dest)
    |> Result.bind (fun _ -> confineRealUnder root dest)
    |> Result.bind (fun _ ->
        let linked =
            try
                not (isNull (FileInfo(dest).LinkTarget))
            with _ ->
                false

        if linked then
            Error $"'{Weir.Types.quoteData dest}' is a symbolic link — a vendored file is a regular file"
        else
            Ok())

/// the same confinement for a file replaced whole (temp + rename: a reader
/// never sees it half-written): the parent resolves under root, and a leaf
/// that is a link is refused, never replaced through
let replaceConfined (root: string) (dest: string) (bytes: byte[]) : Result<unit, string> =
    confinedLeaf root dest
    |> Result.bind (fun () ->
        try
            Directory.CreateDirectory(Path.GetDirectoryName dest) |> ignore
            AtomicFile.replaceFile dest bytes
            Ok()
        with ex ->
            Error $"cannot write '{Weir.Types.quoteData dest}': {Weir.Types.quoteData ex.Message}")

/// a vendored name safe as a file-name segment [D:lockfile-confinement]:
/// the F14 guard at the argv crossing — no separators, no `..`, no
/// leading dot, no absolute shape, so `--as` can only ever name a file
/// directly inside its kind's directory. Hyphens are allowed (a schema
/// name like `k8s-configmap` is legitimate); the stricter identifier
/// rule an import alias needs is `plainName`, layered on top by
/// `module add`. This is the confinement floor every `--as` shares; the
/// lock-read confinement is the defence in depth behind it.
let vendorNameSafe (name: string) : bool =
    name.Length > 0
    && not (absoluteShapedPath name)
    && not (name.Contains "..")
    && not (name.StartsWith ".")
    && name
       |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || c = '_' || c = '-' || c = '.')

/// a plain name that can also be an import alias: a letter, then
/// letters/digits/_ — the rule `module add` enforces (its name becomes a
/// module alias, so no hyphen, no dot). Stricter than vendorNameSafe.
let plainName (name: string) : bool =
    name.Length > 0
    && System.Char.IsLetter name[0]
    && name |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || c = '_')

// ---- discovery -------------------------------------------------------------

/// who owns a path [D:weir-dir-owner]. None where the question has no
/// answer: Windows, or a platform whose stat layout is not listed here
module private Owner =
    // struct statx is one layout on every Linux architecture: stx_uid at 20
    [<DllImport("libc", SetLastError = true)>]
    extern int private statx(int dirfd, string pathname, int flags, uint32 mask, byte[] buf)

    // struct stat on arm64 macOS: st_uid at 16
    [<DllImport("libc", SetLastError = true, EntryPoint = "stat")>]
    extern int private statMac(string pathname, byte[] buf)

    [<DllImport("libc", SetLastError = true, EntryPoint = "lstat")>]
    extern int private lstatMac(string pathname, byte[] buf)

    [<DllImport("libc")>]
    extern uint32 private geteuid()

    /// the owner of `path` — of a link itself when `link`, else of what it names
    let ofPath (link: bool) (path: string) : uint32 option =
        try
            let buf = Array.zeroCreate<byte> 256

            if OperatingSystem.IsLinux() then
                // AT_FDCWD; AT_SYMLINK_NOFOLLOW; STATX_UID
                if statx (-100, path, (if link then 0x100 else 0), 0x8u, buf) = 0 then
                    Some(BitConverter.ToUInt32(buf, 20))
                else
                    None
            elif
                OperatingSystem.IsMacOS()
                && RuntimeInformation.ProcessArchitecture = Architecture.Arm64
            then
                if (if link then lstatMac (path, buf) else statMac (path, buf)) = 0 then
                    Some(BitConverter.ToUInt32(buf, 16))
                else
                    None
            else
                None
        with _ ->
            None

    let me () : uint32 option =
        try
            if OperatingSystem.IsWindows() then
                None
            else
                Some(geteuid ())
        with _ ->
            None

/// the owner a `.weir` must not have [D:weir-dir-owner]: Some uid when it
/// is neither root, nor the user running weir, nor the owner of the
/// directory the walk started in. An owner that cannot be read is no one's
let foreignOwner (owner: uint32 option) (me: uint32 option) (startOwner: uint32 option) : uint32 option =
    match owner with
    | Some o when o <> 0u && me <> Some o && startOwner <> Some o -> Some o
    | _ -> None

// what the upward walk met first
type private WeirDirSearch =
    | Found of string
    | Foreign of string
    | Missing of string

// a `.weir` supplies the modules a script imports and the schemas it is
// checked against, so it is taken only from someone the script already
// trusts [D:weir-dir-owner]: the user running weir, root, or the owner of
// the directory the walk started in. Another user's — in a shared parent,
// or beside a script in a world-writable directory — is refused, not
// skipped: skipping would let it hide the project's own
let private searchWeirDir (fromDir: string) : WeirDirSearch =
    let start = Path.GetFullPath fromDir

    let rec walk (dir: string) =
        let candidate = Path.Combine(dir, ".weir")

        if Directory.Exists candidate then
            match foreignOwner (Owner.ofPath true candidate) (Owner.me ()) (Owner.ofPath false start) with
            | Some owner ->
                Foreign
                    $"{candidate} belongs to another user (uid {owner}) — a .weir is read when it is yours, root's, or belongs to the owner of {start}; this one could supply the modules and schemas a script here runs with. Work in a directory of your own, or have its owner remove it"
            | None -> Found candidate
        elif
            Directory.Exists(Path.Combine(dir, ".git"))
            || File.Exists(Path.Combine(dir, ".git"))
        then
            Missing $"no .weir directory between {fromDir} and the repo root {dir}"
        else
            match Directory.GetParent dir with
            | null -> Missing $"no .weir directory between {fromDir} and the filesystem root"
            | parent -> walk parent.FullName

    walk start

/// walk up from `fromDir` to the first `.weir/`; stop there. Bounded by
/// a `.git` (dir or file — worktrees) and the filesystem root. The
/// error names both what was looked for and where the walk stopped.
let findWeirDir (fromDir: string) : Result<string, string> =
    match searchWeirDir fromDir with
    | Found dir -> Ok dir
    | Foreign why
    | Missing why -> Error why

/// the refusal of a `.weir` that is someone else's [D:weir-dir-owner], for
/// a caller that reads "no .weir" as "none yet"
let foreignWeirDir (fromDir: string) : string option =
    match searchWeirDir fromDir with
    | Foreign why -> Some why
    | _ -> None

/// the name a tool given by path is recorded under [D:sig-root-relative]:
/// its path from the project root (the directory holding `.weir/`), so
/// the name means one file from any directory. A plain name and an
/// absolute path are their own name; in the root itself the name stands
/// as typed. A leading `./` or `../` comes out as `./`. A path that
/// leaves the root is refused
let rootRelativeTool (weirDir: string) (fromDir: string) (tool: string) : Result<string, string> =
    if tool.IndexOfAny [| '/'; '\\' |] < 0 || Path.IsPathRooted tool then
        Ok tool
    else
        // a name no path can be made of is left for the probe to refuse
        let resolved =
            try
                let root = Path.GetDirectoryName(Path.GetFullPath weirDir)
                let from = Path.GetFullPath fromDir
                let full = Path.GetFullPath(tool, from)
                Some(root, from, full, Path.GetRelativePath(root, full))
            with _ ->
                None

        match resolved with
        | None -> Ok tool
        | Some(root, from, full, rel) ->
            let rel =
                if Path.DirectorySeparatorChar = '\\' then
                    rel.Replace('\\', '/')
                else
                    rel

            if rel = ".." || rel.StartsWith "../" || Path.IsPathRooted rel then
                Error
                    $"'{Weir.Types.quoteData tool}' is {Weir.Types.quoteData full}, outside the project root {Weir.Types.quoteData root} — a signature for a path is recorded by its path from the root; name a tool inside the project, or one on PATH by its plain name"
            elif Path.TrimEndingDirectorySeparator from = Path.TrimEndingDirectorySeparator root then
                Ok tool
            else
                Ok((if tool.StartsWith "." then "./" else "") + rel)

// ---- the lockfile ----------------------------------------------------------

/// a lock field as one word of a suggested command line: single-quoted
/// unless it is plainly safe, so a pasted suggestion runs nothing the
/// lock smuggled in [D:lock-print-sanitize]
let shellWord (v: string) : string =
    if
        v <> ""
        && v
           |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || "-_./=:,+@%".Contains c)
    then
        v
    else
        "'" + (quoteData v).Replace("'", "'\\''") + "'"

// per artifact: kind, name, source url, sha256 of the file bytes, and
// the path relative to .weir/. The lockfile is the manifest (a
// deliberate choice — no ranges means nothing for a separate manifest
// to hold): an `add` writes it, `weir lock restore` re-materializes from
// it, `weir lock verify` checks it. Absent until the first add.
type LockEntry = {
    Kind: string
    Name: string
    // for a generated artifact (a signature) there is no URL: the
    // slot records the generation source instead ("generated:help",
    // "generated:completion-fish", …) [D:command-signatures] — the
    // lock is still the record of intent, and a generated entry's
    // intent is "this signature describes the tool I had"
    Url: string
    Sha256: string
    Path: string
    // sig entries only: the tool's verbatim --version output at
    // generation time — denormalized from the file (hash-protected,
    // so they cannot drift apart) so verify needs no weir parser
    Version: string option
    // a module with relative imports [D:add-module-closure]: Path is
    // the directory modules/<name>, Url the fetch base its files hang
    // off, Sha256 the tree hash over Files. None = a single file
    Closure: ModuleClosure option
    // what the entry was asked for, as typed (`test`, `test@v0.2.0`,
    // `host/org/repo//file@main`) — what `update` resolves again
    // [D:cli-groups]. None: an entry from before the field
    Source: string option
}

/// a vendored module's closure [D:add-module-closure]: the entry and
/// every file it reaches by relative import, fetched at one commit.
/// Paths are '/'-separated, relative to the entry's modules/<name>/
and ModuleClosure = {
    Commit: string option
    Entry: string
    // (path, sha256), sorted by path (ordinal)
    Files: (string * string) list
}

/// where an entry of its kind and name lives [D:lock-path-kind]: a schema
/// at schemas/<name>.json, a module at modules/<name>.weir (modules/<name>
/// as a closure), a signature in one .weir file directly in sigs/. weir
/// writes the path from the kind and the name, so another value is a hand
/// edit — and would let one kind's entry write where another kind's file,
/// or a generated types module, is read from
let private pathOfKind (e: LockEntry) : bool =
    let p = e.Path.Replace('\\', '/')

    match e.Kind, e.Closure with
    | "schema", _ -> vendorNameSafe e.Name && p = "schemas/" + e.Name + ".json"
    | "module", Some _ -> vendorNameSafe e.Name && p = "modules/" + e.Name
    | "module", None -> vendorNameSafe e.Name && p = "modules/" + e.Name + ".weir"
    | "sig", _ ->
        p.StartsWith "sigs/"
        && p.EndsWith ".weir"
        && p.Length > "sigs/.weir".Length
        && p.IndexOf('/', "sigs/".Length) < 0
    | _ -> false

let private kindRefusal (e: LockEntry) : string =
    let home =
        match e.Kind, e.Closure with
        | "schema", _ -> $"schemas/{e.Name}.json"
        | "module", Some _ -> $"modules/{e.Name}"
        | "module", None -> $"modules/{e.Name}.weir"
        | _ -> "a .weir file directly in sigs/"

    $"{e.Kind} {e.Name}: the lock records path '{e.Path}', and a {e.Kind} of this name lives at {home} — the path follows from the kind and the name; this lock was tampered with or hand-edited"

/// the confined dest for a lock entry [D:lockfile-confinement] — every
/// consumer (restore/verify/gen types) resolves an entry's Path through
/// this, per entry: a hostile path (absolute, `..`) is a located refusal
/// naming the entry, never a write/read outside `.weir/`. Per-entry, not
/// whole-lock: a tampered entry does not strand the benign siblings — the
/// hostile one refuses, the rest proceed.
let rec entryDest (weirDir: string) (e: LockEntry) : Result<string, string> =
    if not (pathOfKind e) then
        Error(kindRefusal e)
    else
        confinedDest weirDir e e.Path

// an entry's path, or a closure file's under it, through the two gates
and private confinedDest (weirDir: string) (e: LockEntry) (path: string) : Result<string, string> =
    // two gates [D:lockfile-symlink-confinement]: the lexical confineUnder
    // (an absolute/`..` path), then the real-path check (a symlinked
    // intermediate dir or final component that redirects the actual object
    // outside .weir/ — DA-04). Both refuse per entry, naming the entry, so
    // a benign sibling still restores.
    let tampered () =
        $"{e.Kind} {e.Name}: the lock records path '{path}', which escapes .weir/ — a lock entry must stay under the vendor directory; this lock was tampered with or hand-edited"

    // the lockfile and the vendor root itself are inside .weir/ but are
    // never an artifact [D:lockfile-confinement] — an entry naming either
    // (lexically or through a symlinked leaf) would let restore overwrite
    // the lock it is reading
    let reserved (p: string) =
        let full = Path.TrimEndingDirectorySeparator(Path.GetFullPath p)
        let root = Path.TrimEndingDirectorySeparator(Path.GetFullPath weirDir)

        String.Equals(full, root, StringComparison.OrdinalIgnoreCase)
        || String.Equals(full, Path.Combine(root, "lock.json"), StringComparison.OrdinalIgnoreCase)

    let reservedReal (dest: string) =
        match resolveExistingPrefix weirDir, resolveExistingPrefix dest with
        | Ok realRoot, Ok realDest ->
            String.Equals(realDest, realRoot, StringComparison.OrdinalIgnoreCase)
            || String.Equals(realDest, Path.Combine(realRoot, "lock.json"), StringComparison.OrdinalIgnoreCase)
        | _ -> false

    confineUnder weirDir path
    |> Result.bind (confineRealUnder weirDir)
    |> Result.mapError (fun _ -> tampered ())
    |> Result.bind (fun dest ->
        if reserved dest || reservedReal dest then
            Error
                $"{e.Kind} {e.Name}: the lock records path '{path}', which names .weir/lock.json or .weir/ itself — an artifact never overwrites the lockfile; this lock was tampered with or hand-edited"
        else
            Ok dest)

let sha256Hex (bytes: byte[]) : string =
    use sha = Security.Cryptography.SHA256.Create()

    sha.ComputeHash bytes
    |> Array.map (fun b -> b.ToString "x2")
    |> String.concat ""

/// a closure file's confined dest [D:add-module-closure]: lexically under
/// the entry's own modules/<name>/ first (a file path never leaves its
/// module's directory), then the entry's two gates, per file
let closureFileDest (weirDir: string) (e: LockEntry) (rel: string) : Result<string, string> =
    match confineUnder (Path.Combine(weirDir, e.Path)) rel with
    | Error _ ->
        Error
            $"{e.Kind} {e.Name}: the lock records file '{rel}', which escapes .weir/{e.Path}/ — a lock entry must stay under the vendor directory; this lock was tampered with or hand-edited"
    | Ok _ when not (pathOfKind e) -> Error(kindRefusal e)
    | Ok _ -> confinedDest weirDir e (e.Path + "/" + rel)

/// one hash for a whole closure [D:add-module-closure]: sha256 over
/// `<sha256>  <path>` lines in path order (the sha256sum shape), so a
/// re-add that changes nothing reads as unchanged
let treeHash (files: (string * string) list) : string =
    files
    |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))
    |> List.map (fun (p, h) -> $"{h}  {p}\n")
    |> String.concat ""
    |> Text.Encoding.UTF8.GetBytes
    |> sha256Hex

let private lockPath (weirDir: string) = Path.Combine(weirDir, "lock.json")

let private artifactCap = 64L * 1024L * 1024L

module private Seekable =
    [<DllImport("libc", SetLastError = true)>]
    extern int private ``open``(string pathname, int flags, int mode)

    [<DllImport("libc", SetLastError = true)>]
    extern int64 private lseek(int fd, int64 offset, int whence)

    [<DllImport("libc", SetLastError = true)>]
    extern int private close(int fd)

    // O_RDONLY | O_NONBLOCK | O_CLOEXEC: a FIFO opens without its writer
    let probe (path: string) : bool =
        let fd =
            ``open`` (path, (if OperatingSystem.IsMacOS() then 0x1000004 else 0x80800), 0)

        if fd < 0 then
            // ENXIO: a socket, or a device with nothing behind it
            Marshal.GetLastPInvokeError() <> 6
        else
            let seekable = lseek (fd, 0L, 1) >= 0L
            close fd |> ignore
            seekable

/// a FIFO or a socket where a file is expected: opening it would wait for a
/// writer that never comes (Linux and macOS; false elsewhere) [D:artifact-not-a-pipe]
let pipeLike (path: string) : bool =
    (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
    && (try
            not (Seekable.probe path)
        with _ ->
            false)

/// a vendored file's bytes, with a ceiling: a lock, a schema or a signature
/// that is a device (or a link to one) refuses instead of filling memory
let readArtifact (path: string) : byte[] =
    if pipeLike path then
        raise (IOException "not a regular file, or larger than 64 MiB")

    use fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)
    use ms = new MemoryStream()
    let buf = Array.zeroCreate<byte> 65536
    let mutable n = fs.Read(buf, 0, buf.Length)

    while n > 0 do
        if ms.Length + int64 n > artifactCap then
            raise (IOException "not a regular file, or larger than 64 MiB")

        ms.Write(buf, 0, n)
        n <- fs.Read(buf, 0, buf.Length)

    ms.ToArray()

/// the same, as text (a leading BOM skipped, as File.ReadAllText skips it)
let readArtifactText (path: string) : string =
    use r = new StreamReader(new MemoryStream(readArtifact path))
    r.ReadToEnd()

// a file's hash for the lock comparison; one that cannot be read compares
// unequal to every recorded hash
let private artifactSha (path: string) : string =
    try
        sha256Hex (readArtifact path)
    with _ ->
        "unreadable: not a regular file, or larger than 64 MiB"

exception private LockShape of string

// the longest path a filesystem takes [D:lock-path-bounds]
let private lockFieldMax = 4096

let readLock (weirDir: string) : Result<LockEntry list, string> =
    let p = lockPath weirDir

    if linkedDir weirDir then
        Error(linkedRootRefusal weirDir)
    elif Directory.Exists p then
        Error $"{Weir.Types.quoteData p}: malformed lockfile — it is a directory; a lock is a regular file"
    elif not (File.Exists p) then
        Ok [] // absent until the first fetch — nothing vendored yet
    else
        try
            // the lock is a file of its own: read through a link it would be
            // rewritten through it too [D:lockfile-symlink-confinement]
            if not (isNull (FileInfo(p).LinkTarget)) then
                failwith "it is a symbolic link — a lock is a regular file"

            use doc = Text.Json.JsonDocument.Parse(readArtifactText p)

            if doc.RootElement.ValueKind <> Text.Json.JsonValueKind.Object then
                raise (LockShape "the lockfile must be a JSON object")

            let ver =
                match doc.RootElement.TryGetProperty "schemaVersion" with
                | true, v when v.ValueKind = Text.Json.JsonValueKind.Number ->
                    (match v.TryGetInt32() with
                     | true, n -> n
                     | _ -> raise (LockShape "\"schemaVersion\" must be a whole number"))
                | true, _ -> raise (LockShape "\"schemaVersion\" must be a number")
                | _ -> 1 // pre-field locks are version 1

            // 2 = a module closure entry is present [D:add-module-closure]
            if ver > 2 then
                failwith $"lock schemaVersion {ver} is newer than this weir understands — upgrade weir"

            // every entry is validated at read, naming the entry and the
            // field [D:lockfile-confinement]: a hand-edited lock must be a
            // weir-worded refusal, never a null or a short-sha crash in a
            // consumer
            let bad (msg: string) = raise (LockShape msg)

            // a name, a path or a hash is no longer than a path gets
            // [D:lock-path-bounds]: weir writes them itself and splices them
            // into file paths. No field holds a NUL — a path with one would
            // reach the filesystem calls as it is. A `url` and a `source`
            // are what `add` was given and a signature's `version` is a
            // tool's own output: kept as recorded. Any other character is
            // data, shown escaped wherever a field is printed
            // [D:lock-print-sanitize]
            let lineField (where: string) (field: string) (v: string) : string =
                let asRecorded = field = "version" || field = "url" || field = "source"

                if v.Contains '\000' then
                    bad $"{where}: \"{field}\" holds a NUL character"
                elif not asRecorded && v.Length > lockFieldMax then
                    bad $"{where}: \"{field}\" is {v.Length} characters long — weir writes at most {lockFieldMax} there"
                else
                    v

            let artifacts =
                match doc.RootElement.TryGetProperty "artifacts" with
                | true, a when a.ValueKind = Text.Json.JsonValueKind.Array -> a
                | true, _ -> bad "\"artifacts\" must be an array"
                | _ -> bad "no \"artifacts\" array"

            artifacts.EnumerateArray()
            |> Seq.mapi (fun i e ->
                let at = $"artifacts[{i}]"

                if e.ValueKind <> Text.Json.JsonValueKind.Object then
                    bad $"{at} must be an object"

                let str (field: string) (required: bool) : string option =
                    match e.TryGetProperty field with
                    | true, v when v.ValueKind = Text.Json.JsonValueKind.String ->
                        Some(lineField at field (v.GetString()))
                    | true, _ -> bad $"{at}: \"{field}\" must be a string"
                    | _ when required -> bad $"{at}: missing \"{field}\""
                    | _ -> None

                let need (field: string) =
                    match str field true with
                    | Some "" -> bad $"{at}: \"{field}\" is empty"
                    | Some v -> v
                    | None -> ""

                let kind = need "kind"

                // the kinds weir writes [D:lock-print-sanitize]; any other is a hand edit
                if kind <> "schema" && kind <> "module" && kind <> "sig" then
                    bad $"{at}: unknown \"kind\" '{kind}' — weir locks schema, module and sig entries"

                let name = need "name"
                let at = $"{at} ({kind} {name})"
                let url = need "url"
                let sha = need "sha256"
                let path = need "path"

                let hex64 (v: string) =
                    v.Length = 64 && v |> Seq.forall Uri.IsHexDigit

                if not (hex64 sha) then
                    bad $"{at}: \"sha256\" must be 64 hex digits, got '{sha}'"

                let closure =
                    match e.TryGetProperty "files" with
                    | false, _ -> None
                    | true, fs when fs.ValueKind = Text.Json.JsonValueKind.Array && kind = "module" ->
                        let files =
                            fs.EnumerateArray()
                            |> Seq.mapi (fun j f ->
                                let fat = $"{at}: files[{j}]"

                                let fstr (field: string) =
                                    match
                                        (if f.ValueKind = Text.Json.JsonValueKind.Object then
                                             f.TryGetProperty field
                                         else
                                             bad $"{fat} must be an object")
                                    with
                                    | true, v when v.ValueKind = Text.Json.JsonValueKind.String && v.GetString() <> "" ->
                                        lineField fat field (v.GetString())
                                    | _ -> bad $"{fat}: \"{field}\" must be a non-empty string"

                                let fp = fstr "path"
                                let fh = fstr "sha256"

                                if not (hex64 fh) then
                                    bad $"{fat}: \"sha256\" must be 64 hex digits, got '{fh}'"

                                fp, fh.ToLowerInvariant())
                            |> List.ofSeq

                        let entry =
                            match str "entry" true with
                            | Some v when files |> List.exists (fun (p, _) -> p = v) -> v
                            | Some v -> bad $"{at}: \"entry\" '{v}' is not one of its files"
                            | None -> ""

                        Some {
                            Commit = str "commit" false
                            Entry = entry
                            Files = files
                        }
                    | true, _ when kind <> "module" -> bad $"{at}: only a module entry carries \"files\""
                    | true, _ -> bad $"{at}: \"files\" must be an array"

                {
                    Kind = kind
                    Name = name
                    Url = url
                    Sha256 = sha.ToLowerInvariant()
                    Path = path
                    Version = str "version" false
                    Closure = closure
                    Source = str "source" false
                })
            |> List.ofSeq
            |> Ok
        with
        | LockShape msg -> Error $"{p}: malformed lockfile — {msg}; re-add the artifact or fix the entry"
        // the parser's position in weir's words, never its text
        // [D:user-language-messages]; JSON positions are 0-based
        | :? Text.Json.JsonException as je ->
            let at =
                match Option.ofNullable je.LineNumber, Option.ofNullable je.BytePositionInLine with
                | Some l, Some c -> $" (line {l + 1L}, column {c + 1L})"
                | Some l, None -> $" (line {l + 1L})"
                | _ -> ""

            Error
                $"{Weir.Types.quoteData p}: malformed lockfile — not valid JSON{at}; fix the file or restore it from version control"
        | ex -> Error $"{Weir.Types.quoteData p}: cannot read the lockfile: {Weir.Types.quoteData ex.Message}"

let writeLock (weirDir: string) (entries: LockEntry list) : unit =
    use ms = new MemoryStream()

    (use w =
        new Text.Json.Utf8JsonWriter(ms, Text.Json.JsonWriterOptions(Indented = true))

     (Json.jobj {
         // a lock with no closure entry stays version 1, byte-identical; a
         // closure entry is a shape version-1 weir would misread as a missing
         // file, so it writes 2 and older weir refuses [D:add-module-closure]
         "schemaVersion",
         (if entries |> List.exists (fun e -> e.Closure.IsSome) then
              2
          else
              1)

         "artifacts",
         [
             for e in entries ->
                 Json.jobj {
                     "kind", e.Kind
                     "name", e.Name
                     "url", e.Url
                     "sha256", e.Sha256
                     "path", e.Path
                     "version", Json.orOmit e.Version
                     "source", Json.orOmit e.Source

                     match e.Closure with
                     | Some c ->
                         "commit", Json.orOmit c.Commit
                         "entry", c.Entry

                         "files",
                         [
                             for p, h in c.Files ->
                                 Json.jobj {
                                     "path", p
                                     "sha256", h
                                 }
                         ]
                     | None -> ()
                 }
         ]
     })
         w)

    AtomicFile.replaceFile (lockPath weirDir) (ms.ToArray())

/// writeLock as a refusal: a lock that cannot be written names itself
let tryWriteLock (weirDir: string) (entries: LockEntry list) : Result<unit, string> =
    try
        writeLock weirDir entries
        Ok()
    with ex ->
        Error $"cannot write '{Weir.Types.quoteData (lockPath weirDir)}': {ioReason ex}"

// ---- fetch (ruling 4: each failure mode its own message) -------------------

// the credential headers the contract client carries [D:contract-redirect]:
// GitHub's Authorization and GitLab's PRIVATE-TOKEN. On a cross-origin
// redirect these are dropped — the contract-fetch client is a separate
// client from Http.send, and a bare HttpClient re-sends them (DA-05: the
// BCL's built-in drop covers Authorization only, so PRIVATE-TOKEN would
// reach the redirect target). The set is lowercased for a
// case-insensitive match, the same shape [D:secret-redirect] uses.
let private contractSensitiveHeaders: Set<string> =
    Set.ofList [ "authorization"; "private-token" ]

/// which non-public targets a fetch may reach [D:lock-fetch-public]: the
/// URLs `restore` and `update` fetch are the lock's, and a lock is whoever
/// wrote the repository's
type PrivateFetch =
    | AnyAddress
    | PublicAnd of hosts: Set<string>

// the policy of the lock-driven command that is running; None outside one
// (an `add` fetches the URL its user typed)
let private lockFetch = Threading.AsyncLocal<PrivateFetch option>()

/// the hosts WEIR_FETCH_PRIVATE admits: names or addresses, comma-separated
let private privateFetchHosts () : Set<string> =
    match Environment.GetEnvironmentVariable "WEIR_FETCH_PRIVATE" with
    | null -> Set.empty
    | v ->
        v.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
        |> Array.map (fun h -> h.Trim('[', ']').ToLowerInvariant())
        |> Set.ofArray

/// run `f` fetching what a lock names [D:lock-fetch-public]
let fromLock (allowPrivate: bool) (f: unit -> 'a) : 'a =
    let saved = lockFetch.Value

    lockFetch.Value <-
        Some(
            if allowPrivate then
                AnyAddress
            else
                PublicAnd(privateFetchHosts ())
        )

    try
        f ()
    finally
        lockFetch.Value <- saved

let fetchBytesWith (headers: (string * string) list) (url: string) : Result<byte[] * string option, string> =
    // the hop in flight: a transport failure names the host that failed
    let mutable curUrl = url

    // a lock's fetch connects to public addresses, unless its host is
    // admitted [D:lock-fetch-public]; judged at every hop
    let guarded (hopUrl: string) : bool =
        match lockFetch.Value with
        | None
        | Some AnyAddress -> false
        | Some(PublicAnd hosts) -> not (hosts.Contains(Uri(hopUrl).IdnHost.ToLowerInvariant()))

    try
        // auto-redirect off so the contract client controls the
        // credential-drop on an origin change [D:contract-redirect] — the
        // default handler would re-send PRIVATE-TOKEN to the redirect target
        use handler = new Net.Http.HttpClientHandler()
        handler.AllowAutoRedirect <- false
        Http.useEnvProxy handler
        use client = new Net.Http.HttpClient(handler)
        client.Timeout <- TimeSpan.FromSeconds 60.0
        // a contract is small: a body past the artifact ceiling is refused,
        // never buffered whole
        client.MaxResponseContentBufferSize <- artifactCap

        // the client of a guarded hop: it connects only where the guard
        // admits [D:lock-fetch-public]
        use guardedClient: Net.Http.HttpClient =
            match lockFetch.Value with
            | Some(PublicAnd _) ->
                let c = new Net.Http.HttpClient(Http.guardedFetchHandler Http.nonPublic)
                c.Timeout <- TimeSpan.FromSeconds 60.0
                c.MaxResponseContentBufferSize <- artifactCap
                c
            | _ -> null

        // the explicit follow loop [D:contract-redirect], Http.send's shape:
        // per-message headers (not DefaultRequestHeaders, which cannot be
        // filtered per hop), dropping the credential headers on a
        // cross-origin change. Covers both the API-resolution request and the
        // artifact download — every fetchBytesWith caller.
        // a userinfo URL from argv rides as Basic auth, as Http.send sends
        // it, unless a token header already set Authorization [D:url-redact]
        let mutable curHeaders =
            if
                headers
                |> List.exists (fun (k, _) -> String.Equals(k, "Authorization", StringComparison.OrdinalIgnoreCase))
            then
                headers
            else
                (Http.userinfoAuth url |> Option.toList) @ headers

        let mutable hops = 0
        let mutable result: Net.Http.HttpResponseMessage = null
        let mutable go = true

        while go do
            Http.checkEnvProxy curUrl

            // a hop the proxy carries was judged by name; any other
            // connects through the guard
            let sender =
                if guarded curUrl && not (Http.guardFetchHop Http.nonPublic curUrl) then
                    guardedClient
                else
                    client

            use msg = new Net.Http.HttpRequestMessage(Net.Http.HttpMethod.Get, curUrl)

            for k, v in curHeaders do
                msg.Headers.TryAddWithoutValidation(k, v) |> ignore

            let resp = sender.SendAsync(msg).Result
            let code = int resp.StatusCode

            let location = Option.ofObj resp.Headers.Location

            // ten hops [D:contract-hop-bound]; past them the redirect itself
            // is the answer, and reads as the status it is
            match Http.nextHop 10 contractSensitiveHeaders hops curUrl curHeaders code location with
            | Http.Follow(nextUrl, kept) ->
                resp.Dispose()
                hops <- hops + 1
                curHeaders <- kept
                curUrl <- nextUrl
            | Http.Downgrade target ->
                resp.Dispose()
                Http.refuseDowngrade target
            | Http.Exhausted
            | Http.Final ->
                result <- resp
                go <- false

        use resp = result

        if not resp.IsSuccessStatusCode then
            Error $"{quoteData (Http.redactUrl url)} answered {int resp.StatusCode} ({resp.StatusCode})"
        else
            let ct =
                resp.Content.Headers.ContentType
                |> Option.ofObj
                |> Option.map (fun t -> t.MediaType)

            Ok(resp.Content.ReadAsByteArrayAsync().Result, ct)
    with ex ->
        let rec tooBig (e: exn) =
            not (isNull e)
            && ((e :? Net.Http.HttpRequestException && e.Message.Contains "buffer size")
                || tooBig e.InnerException)

        if tooBig ex then
            Error $"{quoteData (Http.redactUrl curUrl)} sent more than 64 MiB — a contract is not that large"
        else
            // the shared transport classifier [D:transport-words] — 60s is
            // this fetch's own client timeout above
            match Http.transportFailure 60000L curUrl ex with
            | msg, Http.AddressRefused _ ->
                Error
                    $"{msg} (the address is the lock's, not one you typed; `--allow-private`, or this host in WEIR_FETCH_PRIVATE, lets the fetch reach it)"
            | msg, _ -> Error msg

let fetchBytes (url: string) : Result<byte[] * string option, string> = fetchBytesWith [] url

/// the single most likely user error for `schema add <url>` is a
/// GitHub/GitLab file page where the raw URL was meant — recognize the
/// host and offer the rewritten raw URL, because the fix is a URL edit
/// the user may not know how to construct [D:add-validates]
let rawUrlHint (url: string) : string =
    let m =
        Text.RegularExpressions.Regex.Match(url, "^https://github\\.com/([^/]+)/([^/]+)/blob/(.+)$")

    if m.Success then
        let raw =
            $"https://raw.githubusercontent.com/{m.Groups[1].Value}/{m.Groups[2].Value}/{m.Groups[3].Value}"

        $" — this is a GitHub file page; use the raw URL: {quoteData raw}"
    else
        let g =
            Text.RegularExpressions.Regex.Match(url, "^https://gitlab\\.com/(.+)/-/blob/(.+)$")

        if g.Success then
            let raw = $"https://gitlab.com/{g.Groups[1].Value}/-/raw/{g.Groups[2].Value}"
            $" — this is a GitLab file page; use the raw URL: {quoteData raw}"
        else
            " — if this is a GitHub or GitLab file page, use the raw URL"

// ---- remote module sources [D:add-module] ----------------------------------
// The shorthand is CLI sugar only — the lock never sees it: a plain URL
// plus content hash goes in, host-agnostic, so restore/verify stay
// generic. Host-first with the `//` repo/path separator required on
// every host (GitLab nests groups, so the boundary must be spelled; a
// host-conditional parse is a guess). A tag goes in, the full SHA is
// stored. An
// explicit @ref is required — weir does not guess a default branch.

/// the env var a host's token is read from — never stored anywhere. One
/// host per name [D:host-token-injective]: a dot is `_` and a hyphen is
/// `__`, so `gitlab-acme.com` never reads the token of `gitlab.acme.com`
let hostTokenVar (host: string) : string =
    "WEIR_TOKEN_" + host.ToUpperInvariant().Replace("-", "__").Replace(".", "_")

// labels of letters and digits, hyphens inside a label only: the shape the
// name above is injective on
let private tokenHostShape =
    Text.RegularExpressions.Regex(
        @"^[a-z0-9]+(-+[a-z0-9]+)*(\.[a-z0-9]+(-+[a-z0-9]+)*)*$",
        Text.RegularExpressions.RegexOptions.IgnoreCase
        ||| Text.RegularExpressions.RegexOptions.CultureInvariant
    )

// a token rides https only (loopback aside): cleartext would hand it to
// the path [D:host-token-injective]
let private secureUrl (url: string) : bool =
    try
        let u = Uri url
        u.Scheme = Uri.UriSchemeHttps || u.IsLoopback
    with _ ->
        false

let private hostOf (url: string) : string =
    try
        (Uri url).Host
    with _ ->
        ""

let private hostToken (host: string) : string option =
    if not (tokenHostShape.IsMatch host) then
        None
    else
        match Environment.GetEnvironmentVariable(hostTokenVar host) with
        | null
        | "" -> None
        | t -> Some t

/// a private repo without a token reads as 404 on a raw fetch, 401 on
/// the ref listing (both hosts), 403 elsewhere — the hint fires on all
/// three, or every private repo reads as a typo
let hintPrivate (host: string) (e: string) : string =
    if
        e.Contains "answered 404"
        || e.Contains "answered 403"
        || e.Contains "answered 401"
    then
        e + $" — or the repo is private: set {hostTokenVar host}"
    else
        e

type ResolvedModuleSource = {
    Url: string
    Sha: string option
    FetchHeaders: (string * string) list
    Host: string option
    // the repo root the file sits in [D:add-module-closure]: (fetch
    // base ending '/', the file's repo path), so a relative import is
    // fetched at the same commit. None = a raw URL without --path, no root
    Root: (string * string) option
}

let private uaHeader = [ "User-Agent", "weir/" + Version.current ]

/// a `--path` entry, relative to a raw root URL [D:add-module-closure]:
/// confineUnder's lexical rule against a stand-in root — not empty, not
/// absolute, no `..` past the root, and naming a file, not the root itself
let private rootEntryPath (path: string) : Result<string, string> =
    let stand = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "weir-root"))

    if path.Trim() = "" then
        Error "--path is empty — name the entry file relative to the root URL: --path lib/x.weir"
    else
        match confineUnder stand path with
        | Error _ when absoluteShapedPath path ->
            Error
                $"--path '{quoteData path}' is absolute — it names the entry file relative to the root URL (--path lib/x.weir)"
        | Error _ ->
            Error $"--path '{quoteData path}' climbs above the root URL — the entry and its imports must stay inside it"
        | Ok j when j = stand ->
            Error $"--path '{quoteData path}' names the root itself — name the entry file relative to it"
        | Ok _ -> Ok path

// the official library's short spelling [D:lib-short-name]: a spec with
// no `/` is `<name>[@<tag>]` and expands to the github shorthand at
// libRepo; everything with a `/` is the existing grammar, untouched. The
// tag is per module, `<name>/v<semver>` [D:lib-module-tags]: `@v0.1.0`
// names `semver/v0.1.0`, no tag means the latest stable one
let libRepo = "github.com/weir-shell/lib"

type LibSpec = {
    Name: string
    // None: a bare name, the resolver picks the latest tag; Some: the
    // version as typed (`v0.1.0`) or a full sha
    Tag: string option
}

/// the shorthand a library spec expands to at a resolved ref: the
/// per-module tag (`semver/v0.1.0`) or a sha
let libSource (name: string) (ref: string) : string = $"{libRepo}//modules/{name}.weir@{ref}"

/// semver 2.0.0 precedence key [D:lib-module-tags]: `MAJOR.MINOR.PATCH
/// [-pre][+build]` → (major, minor, patch, prerelease); build metadata is
/// dropped; None when the text is not a version (a leading zero, a
/// missing part, an empty identifier)
let semverKey (v: string) : (int * int * int * string option) option =
    let m =
        Text.RegularExpressions.Regex.Match(
            v,
            @"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$"
        )

    let numeric (s: string) = s |> Seq.forall Char.IsDigit

    let part (i: int) =
        match Int32.TryParse m.Groups[i].Value with
        | true, n -> Some n
        | _ -> None

    if not m.Success then
        None
    else
        let pre = if m.Groups[4].Success then Some m.Groups[4].Value else None

        // a numeric prerelease identifier carries no leading zero
        let preOk =
            pre
            |> Option.forall (fun p ->
                p.Split '.'
                |> Array.forall (fun id -> not (numeric id && id.Length > 1 && id[0] = '0')))

        match part 1, part 2, part 3 with
        | Some ma, Some mi, Some pa when preOk -> Some(ma, mi, pa, pre)
        | _ -> None

/// semver 2.0.0 precedence over two keys [D:lib-module-tags]: the core
/// numerically; a release above any prerelease of it; prerelease
/// identifiers dot-wise — numeric before alphanumeric, numerically then
/// ordinally, the longer list above its prefix
let semverCompare (a: int * int * int * string option) (b: int * int * int * string option) : int =
    let (ma, mia, pa, pra), (mb, mib, pb, prb) = a, b
    let numeric (s: string) = s |> Seq.forall Char.IsDigit

    let rec ids (xs: string list) (ys: string list) =
        match xs, ys with
        | [], [] -> 0
        | [], _ -> -1
        | _, [] -> 1
        | x :: xs, y :: ys ->
            let c =
                match numeric x, numeric y with
                // no leading zeros, so length then text is numeric order
                | true, true -> compare (x.Length, x) (y.Length, y)
                | true, false -> -1
                | false, true -> 1
                | false, false -> sign (String.CompareOrdinal(x, y))

            if c <> 0 then c else ids xs ys

    match compare (ma, mia, pa) (mb, mib, pb) with
    | 0 ->
        match pra, prb with
        | None, None -> 0
        | None, Some _ -> 1
        | Some _, None -> -1
        | Some x, Some y -> ids (List.ofArray (x.Split '.')) (List.ofArray (y.Split '.'))
    | c -> c

/// the module's latest tag in a ref listing [D:lib-module-tags]: the
/// highest stable `refs/tags/<name>/v<semver>` by precedence, a
/// prerelease only when no stable tag exists; (tag, sha) with the
/// peeled `^{}` sha preferred as pickRef does. A tag whose version
/// does not parse is not a candidate
let latestModuleTag (refs: (string * string) list) (name: string) : (string * string) option =
    let prefix = $"refs/tags/{name}/v"

    let candidates =
        refs
        |> List.choose (fun (sha, r) ->
            if r.StartsWith prefix then
                let v = r.Substring prefix.Length
                let peeled = v.EndsWith "^{}"
                let v = if peeled then v.Substring(0, v.Length - 3) else v
                semverKey v |> Option.map (fun k -> k, v, sha, peeled)
            else
                None)

    let best (cs: _ list) =
        cs
        |> List.fold
            (fun acc ((kc, _, _, pc) as c) ->
                match acc with
                | None -> Some c
                | Some((ka, _, _, pa) as a) ->
                    let d = semverCompare kc ka
                    if d > 0 || (d = 0 && pc && not pa) then Some c else Some a)
            None
        |> Option.map (fun (_, v, sha, _) -> $"{name}/v{v}", sha)

    best (candidates |> List.filter (fun ((_, _, _, pre), _, _, _) -> pre.IsNone))
    |> Option.orElseWith (fun () -> best candidates)

/// Ok None: not library-shaped (has a `/` or `:`) — the caller passes the
/// spec through unchanged. Ok (Some s): the name and the tag as typed, None
/// for a bare name. Error: library-shaped but malformed; the message names
/// the spelling.
let libSpec (spec: string) : Result<LibSpec option, string> =
    if spec.IndexOfAny([| '/'; ':' |]) >= 0 then
        Ok None
    else
        let j = spec.LastIndexOf '@'
        let name = if j < 0 then spec else spec.Substring(0, j)
        let tag = if j < 0 then None else Some(spec.Substring(j + 1))

        if not (plainName name) then
            Error
                $"'{quoteData spec}' is not a library module name — <name>[@<tag>], the name a letter then letters/digits/_: weir module add semver@v0.1.0"
        else
            match tag with
            | Some "" ->
                Error
                    $"'{quoteData spec}' has nothing after the @ — leave it off for the latest release (weir module add {quoteData name}) or name one: weir module add {quoteData name}@v0.1.0"
            | Some t when (semverKey t).IsSome ->
                Error
                    $"'{quoteData spec}' spells the version without its v — the tag is {quoteData name}/v{quoteData t}: weir module add {quoteData name}@v{quoteData t}"
            | _ -> Ok(Some { Name = name; Tag = tag })

// ref → sha over git's own ref advertisement [D:ref-resolve-smart-http]:
// every git host serves `<repo>.git/info/refs?service=git-upload-pack`
// (what `git ls-remote` reads) — no token for a public repo, no API rate
// limit, one shape for both hosts. The raw-file URL is still per host,
// so the host list stays closed.

let private fullSha (s: string) : bool =
    s.Length = 40 && s |> Seq.forall Uri.IsHexDigit

/// (sha, refname) pairs from a smart-HTTP ref advertisement: pkt-line
/// framed (4 hex digits of self-inclusive length, `0000` a flush), the
/// `# service=` line skipped, the first ref line's `\0` and capability
/// list dropped. Error: not an advertisement.
let parseRefListing (bytes: byte[]) : Result<(string * string) list, string> =
    let pktLen (pos: int) : int option =
        if pos + 4 > bytes.Length then
            None
        else
            let s = Text.Encoding.ASCII.GetString(bytes, pos, 4)

            if s |> Seq.forall Uri.IsHexDigit then
                Some(Convert.ToInt32(s, 16))
            else
                None

    let rec go (pos: int) (acc: (string * string) list) =
        if pos >= bytes.Length then
            Ok(List.rev acc)
        else
            match pktLen pos with
            | None -> Error $"not a pkt-line at byte {pos}"
            | Some 0 -> go (pos + 4) acc
            | Some len when len < 4 || pos + len > bytes.Length ->
                Error $"a pkt-line length past the body at byte {pos}"
            | Some len ->
                let line = Text.Encoding.UTF8.GetString(bytes, pos + 4, len - 4).TrimEnd('\n')

                if line.StartsWith "#" then
                    go (pos + len) acc
                else
                    let payload =
                        match line.IndexOf '\000' with
                        | -1 -> line
                        | i -> line.Substring(0, i)

                    if payload.Length > 41 && payload[40] = ' ' && fullSha (payload.Substring(0, 40)) then
                        go (pos + len) ((payload.Substring(0, 40), payload.Substring 41) :: acc)
                    else
                        Error $"not a ref line: {quoteData payload}"

    go 0 []

/// the sha a ref name resolves to: a 40-hex name is its own sha (no
/// listing needed); otherwise refs/tags/<name>^{} (an annotated tag's
/// peeled commit) over refs/tags/<name> over refs/heads/<name>
let pickRef (refs: (string * string) list) (name: string) : string option =
    if fullSha name then
        Some name
    else
        [ $"refs/tags/{name}^{{}}"; $"refs/tags/{name}"; $"refs/heads/{name}" ]
        |> List.tryPick (fun r -> refs |> List.tryFind (fun (_, n) -> n = r) |> Option.map fst)

/// a repo's ref advertisement, parsed [D:ref-resolve-smart-http]. The
/// listing carries the Basic pair git over HTTPS sends for the host
/// (`listUser` + the host's token); the raw fetch keeps the host's own
/// header
let private listRefs (host: string) (repo: string) (listUser: string) : Result<(string * string) list, string> =
    let auth =
        hostToken host
        |> Option.map (fun t ->
            "Authorization",
            "Basic "
            + Convert.ToBase64String(Text.Encoding.UTF8.GetBytes(listUser + ":" + t)))
        |> Option.toList

    let url = $"https://{host}/{repo}.git/info/refs?service=git-upload-pack"

    fetchBytesWith (uaHeader @ auth) url
    |> Result.mapError (fun e -> hintPrivate host $"listing refs: {e}")
    |> Result.bind (fun (bytes, _) ->
        parseRefListing bytes
        |> Result.mapError (fun _ -> $"unexpected answer listing refs at {quoteData url}"))

let private pathNeedsRawRoot =
    "--path goes with a raw root URL (weir module add https://host/base/ --path lib/x.weir --as <name>); the shorthand already carries the path after // — <host>/<org>/<repo>//<path>@<ref>"

let private resolveModuleSpecBy
    (listing: string -> string -> string -> Result<(string * string) list, string>)
    (spec: string)
    (entryPath: string option)
    : Result<ResolvedModuleSource, string> =
    if spec.StartsWith "http://" || spec.StartsWith "https://" then
        // the explicit raw-URL form — any host, no expansion
        let host = hostOf spec

        let hdrs =
            (if secureUrl spec then hostToken host else None)
            |> Option.map (fun t -> "Authorization", "token " + t)
            |> Option.toList

        let src root url = {
            Url = url
            Sha = None
            FetchHeaders = uaHeader @ hdrs
            Host = (if host = "" then None else Some host)
            Root = root
        }

        // without --path the URL is one file, fetched verbatim (a `//` in
        // it is data); with --path the URL is the root and --path the
        // entry inside it [D:add-module-closure]
        match entryPath with
        | None -> Ok(src None spec)
        | Some _ when spec.IndexOfAny([| '?'; '#' |]) >= 0 ->
            Error
                $"--path takes a root URL without a query or fragment — '{quoteData (Http.redactUrl spec)}' has one; the entry is joined onto the root as a path"
        | Some p ->
            rootEntryPath p
            |> Result.map (fun p ->
                let rootUrl = if spec.EndsWith "/" then spec else spec + "/"
                src (Some(rootUrl, p)) (rootUrl + p))
    elif entryPath.IsSome then
        Error pathNeedsRawRoot
    else
        match spec.IndexOf "//" with
        | -1 ->
            Error
                "the shorthand needs the // repo/path separator — <host>/<org>/<repo>//<path>@<ref> (GitLab nests groups, so the boundary must be spelled); any host also takes the full raw URL"
        | i ->
            let left = spec.Substring(0, i)
            let right = spec.Substring(i + 2)

            match right.LastIndexOf "@" with
            | -1 ->
                Error "an explicit @ref is required — @main, @v1.2.0, or @<sha>; weir does not guess a default branch"
            | j ->
                let path = right.Substring(0, j)
                let refName = right.Substring(j + 1)

                if path = "" || refName = "" then
                    Error
                        "an explicit @ref is required — @main, @v1.2.0, or @<sha>; weir does not guess a default branch"
                else
                    match left.IndexOf "/" with
                    | -1 ->
                        Error $"the shorthand is <host>/<org>/<repo>//<path>@<ref>; '{quoteData left}' has no repo part"
                    | k ->
                        let host = left.Substring(0, k)
                        let repo = left.Substring(k + 1)

                        // one path per host: list, pick, then the host's raw URL
                        // at the sha; a full sha skips the listing
                        let hostArm
                            (listUser: string)
                            (rawBase: string -> string)
                            (rawAuth: (string * string) list)
                            (tagsUrl: string)
                            =
                            let sha =
                                match pickRef [] refName with
                                | Some sha -> Ok sha
                                | None ->
                                    listing host repo listUser
                                    |> Result.bind (fun refs ->
                                        match pickRef refs refName with
                                        | Some sha -> Ok sha
                                        | None ->
                                            Error
                                                $"no tag or branch '{quoteData refName}' at {host}/{repo} — the tags: {tagsUrl}")

                            sha
                            |> Result.map (fun sha ->
                                let b = rawBase sha

                                {
                                    Url = b + path
                                    Sha = Some sha
                                    FetchHeaders = uaHeader @ rawAuth
                                    Host = Some host
                                    Root = Some(b, path)
                                })

                        match host with
                        | "github.com" ->
                            hostArm
                                "x-access-token"
                                (fun sha -> $"https://raw.githubusercontent.com/{repo}/{sha}/")
                                (hostToken host
                                 |> Option.map (fun t -> "Authorization", "token " + t)
                                 |> Option.toList)
                                $"https://github.com/{repo}/tags"
                        | "gitlab.com" ->
                            hostArm
                                "oauth2"
                                (fun sha -> $"https://gitlab.com/{repo}/-/raw/{sha}/")
                                (hostToken host |> Option.map (fun t -> "PRIVATE-TOKEN", t) |> Option.toList)
                                $"https://gitlab.com/{repo}/-/tags"
                        | h ->
                            Error
                                $"unknown host '{quoteData h}' — the shorthand knows github.com and gitlab.com; any other host takes the full raw URL: weir module add https://… --as <name>"

let resolveModuleSpec (spec: string) (entryPath: string option) : Result<ResolvedModuleSource, string> =
    resolveModuleSpecBy listRefs spec entryPath

// stands in for the listing a look at the spec's own shape never makes
let private unlisted = "\000unlisted"

/// what is wrong with a module spec as it was typed, told before any
/// request is made [D:cli-values-usage]; None when only the host can say
let moduleSpecRefusal (spec: string) (entryPath: string option) : string option =
    match resolveModuleSpecBy (fun _ _ _ -> Error unlisted) spec entryPath with
    | Error e when e <> unlisted -> Some e
    | _ -> None

/// a library spec resolved [D:lib-module-tags]: a full sha skips the
/// listing; a version names the tag `<name>/v<ver>`; a bare name takes
/// `latestModuleTag` over the same listing. The ref picked rides back
/// beside the source (`semver/v0.1.0`, or the sha) — the lock holds the
/// raw URL only, so the add's printed line is where the tag shows
let resolveLibSpec (l: LibSpec) (entryPath: string option) : Result<ResolvedModuleSource * string, string> =
    let host, repo =
        libRepo.Substring(0, libRepo.IndexOf '/'), libRepo.Substring(libRepo.IndexOf '/' + 1)

    let tagsUrl = $"https://{libRepo}/tags?q={l.Name}/"

    let at (ref: string) =
        resolveModuleSpec (libSource l.Name ref) None
        |> Result.map (fun src -> src, ref)

    if entryPath.IsSome then
        Error pathNeedsRawRoot
    else
        match l.Tag with
        | Some t when fullSha t -> at t
        | Some t ->
            let tag = $"{l.Name}/{t}"

            listRefs host repo "x-access-token"
            |> Result.bind (fun refs ->
                match pickRef refs tag with
                | Some sha -> at sha |> Result.map (fun (src, _) -> src, tag)
                | None ->
                    Error
                        $"no tag '{quoteData tag}' at {libRepo} — a library module is released as <name>/v<semver>; the tags: {tagsUrl}")
        | None ->
            listRefs host repo "x-access-token"
            |> Result.bind (fun refs ->
                match latestModuleTag refs l.Name with
                | Some(tag, sha) -> at sha |> Result.map (fun (src, _) -> src, tag)
                | None ->
                    Error
                        $"no {l.Name}/v* tag at {libRepo} — a library module is released as <name>/v<semver>; the tags: {tagsUrl}")

/// the library's modules and each one's releases, newest first
/// [D:cli-groups]: (name, [(version, sha)]) read from the tag listing —
/// a release is a `<name>/v<semver>` tag [D:lib-module-tags]
let libCatalogue () : Result<(string * (string * string) list) list, string> =
    let host, repo =
        libRepo.Substring(0, libRepo.IndexOf '/'), libRepo.Substring(libRepo.IndexOf '/' + 1)

    listRefs host repo "x-access-token"
    |> Result.map (fun refs ->
        refs
        |> List.choose (fun (sha, r) ->
            let m =
                Text.RegularExpressions.Regex.Match(r, @"^refs/tags/([A-Za-z][A-Za-z0-9_]*)/v([^/^]+)(\^\{\})?$")

            if m.Success then
                semverKey m.Groups[2].Value
                |> Option.map (fun k -> m.Groups[1].Value, (k, m.Groups[2].Value, sha, m.Groups[3].Success))
            else
                None)
        |> List.groupBy fst
        |> List.sortBy fst
        |> List.map (fun (name, vs) ->
            name,
            vs
            |> List.map snd
            // an annotated tag lists twice: the peeled line is the commit
            |> List.groupBy (fun (_, v, _, _) -> v)
            |> List.map (fun (_, same) ->
                same
                |> List.sortBy (fun (_, _, _, peeled) -> if peeled then 0 else 1)
                |> List.head)
            |> List.sortWith (fun (a, _, _, _) (b, _, _, _) -> semverCompare b a)
            |> List.map (fun (_, v, sha, _) -> "v" + v, sha)))

/// what a library module says of itself at a commit: its `///` module
/// doc's first line and the weir its `#weir` line asks for
let libModuleHead (name: string) (sha: string) : string * string =
    match fetchBytesWith uaHeader $"https://raw.githubusercontent.com/weir-shell/lib/{sha}/modules/{name}.weir" with
    | Error _ -> "", ""
    | Ok(bytes, _) ->
        let lines =
            Text.Encoding.UTF8.GetString(bytes).Split('\n')
            |> Array.map (fun l -> l.TrimEnd('\r'))
            |> Array.takeWhile (fun l -> not (l.StartsWith "module"))

        let doc =
            lines
            |> Array.tryFind (fun l -> l.StartsWith "///")
            |> Option.map (fun l -> l.Substring(3).Trim())
            |> Option.defaultValue ""

        let weir =
            lines
            |> Array.tryFind (fun l -> l.StartsWith "#weir ")
            |> Option.map (fun l -> l.Substring(6).Trim())
            |> Option.defaultValue ""

        doc, weir

/// the credential a re-fetch of a locked module carries — the same
/// WEIR_TOKEN_<host> header `module add` sent, derived from the locked
/// raw URL (the lock never stores a token). A raw.githubusercontent.com
/// URL is the github.com shorthand's download, so it reads that host's
/// token when its own is unset.
let moduleFetchHeaders (url: string) : (string * string) list * string option =
    let host = hostOf url

    let secure = secureUrl url

    let token, tokenHost =
        match (if secure then hostToken host else None) with
        | Some t -> Some t, host
        | None when secure && host = "raw.githubusercontent.com" -> hostToken "github.com", "github.com"
        | None -> None, host

    let auth =
        match token with
        | Some t when host = "gitlab.com" -> [ "PRIVATE-TOKEN", t ]
        | Some t -> [ "Authorization", "token " + t ]
        | None -> []

    uaHeader @ auth, (if tokenHost = "" then None else Some tokenHost)

/// delete a module's closure files the new form no longer has
/// [D:add-module-closure] — each through its confined dest, then every
/// directory left empty under modules/<name>/, the directory itself too
let private removeClosureFiles (weirDir: string) (e: LockEntry) (keep: Set<string>) : unit =
    match e.Closure with
    | None -> ()
    | Some c ->
        let dirs = Collections.Generic.HashSet<string>()

        for rel, _ in c.Files do
            if not (keep.Contains rel) then
                match closureFileDest weirDir e rel with
                | Ok dest ->
                    (try
                        if File.Exists dest then
                            File.Delete dest
                     with _ ->
                         ())

                    let mutable d = Path.GetDirectoryName dest
                    let top = Path.GetFullPath(Path.Combine(weirDir, e.Path))

                    while d.Length >= top.Length && d.StartsWith top do
                        dirs.Add d |> ignore
                        d <- Path.GetDirectoryName d
                | Error _ -> ()

        for d in dirs |> Seq.sortByDescending (fun d -> d.Length) do
            try
                if Directory.Exists d && Seq.isEmpty (Directory.EnumerateFileSystemEntries d) then
                    Directory.Delete d
            with _ ->
                ()

let private writeEntry
    (weirDir: string)
    (entries: LockEntry list)
    (kind: string)
    (name: string)
    (rel: string)
    (url: string)
    (bytes: byte[])
    (afterLock: unit -> unit)
    : Result<string, string> =
    let dest = Path.Combine(weirDir, rel)
    let hash = sha256Hex bytes

    let entry = {
        Kind = kind
        Name = name
        Url = Http.stripUserinfo url
        Sha256 = hash
        Path = rel
        Version = None
        Closure = None
        Source = None
    }

    let others = entries |> List.filter (fun e -> not (e.Kind = kind && e.Name = name))

    // even a vendored kind directory (.weir/modules) can be a symlink
    // out [D:lockfile-symlink-confinement] — writeConfined realpath-
    // verifies the parent and opens the leaf O_NOFOLLOW
    writeConfined weirDir dest bytes
    |> Result.bind (fun () ->
        try
            writeLock weirDir (others @ [ entry ])
            afterLock ()
            Ok hash
        with ex ->
            (try
                File.Delete dest
             with _ ->
                 ())

            Error $"write failed: {quoteData ex.Message} — the partial file was removed")

/// the shared vendoring tail: write the artifact and upsert its lock
/// entry together, or neither. Returns (sha256, prior entry's sha) so
/// the caller can render added/updated — a re-add is the update path,
/// and the sha change is the review signal.
let vendorFile
    (weirDir: string)
    (kind: string)
    (name: string)
    (rel: string)
    (url: string)
    (bytes: byte[])
    : Result<string * string option, string> =
    AtomicFile.withWeirDirLock weirDir (fun () ->
        readLock weirDir
        |> Result.bind (fun entries ->
            let priorEntry = entries |> List.tryFind (fun e -> e.Kind = kind && e.Name = name)
            let prior = priorEntry |> Option.map (fun e -> e.Sha256)

            // a closure re-added as one file leaves no directory
            // behind [D:add-module-closure]
            writeEntry weirDir entries kind name rel url bytes (fun () ->
                priorEntry |> Option.iter (fun pe -> removeClosureFiles weirDir pe Set.empty))
            |> Result.map (fun hash -> hash, prior)))

/// one closure file's change on a re-add [D:add-module-closure]: the
/// path, the old sha (None = new to the closure), the new sha (None =
/// it left the closure and was removed)
type ClosureChange = string * string option * string option

/// the closure vendoring tail [D:add-module-closure]: every file under
/// modules/<name>/ (confined, as vendorFile writes one), the files that
/// left the closure removed, a prior single-file form removed, the lock
/// entry upserted last. Returns the tree hash, the prior entry's hash,
/// and the per-file changes in path order.
let vendorClosure
    (weirDir: string)
    (name: string)
    (url: string)
    (commit: string option)
    (entryRel: string)
    (files: (string * byte[]) list)
    : Result<string * string option * ClosureChange list, string> =
    AtomicFile.withWeirDirLock weirDir (fun () ->
        readLock weirDir
        |> Result.bind (fun entries ->
            let priorEntry =
                entries |> List.tryFind (fun e -> e.Kind = "module" && e.Name = name)

            let hashed =
                files
                |> List.map (fun (p, b) -> p, sha256Hex b)
                |> List.sortWith (fun (a, _) (b, _) -> String.CompareOrdinal(a, b))

            let entry = {
                Kind = "module"
                Name = name
                Url = Http.stripUserinfo url
                Sha256 = treeHash hashed
                Path = "modules/" + name
                Version = None
                Closure =
                    Some {
                        Commit = commit
                        Entry = entryRel
                        Files = hashed
                    }
                Source = None
            }

            let priorFiles =
                match priorEntry with
                | Some { Closure = Some c } -> Map.ofList c.Files
                | _ -> Map.empty

            let newFiles = Map.ofList hashed

            let changes: ClosureChange list =
                Set.union (Set.ofSeq priorFiles.Keys) (Set.ofSeq newFiles.Keys)
                |> Seq.sortWith (fun a b -> String.CompareOrdinal(a, b))
                |> Seq.map (fun p -> p, Map.tryFind p priorFiles, Map.tryFind p newFiles)
                |> List.ofSeq

            let rec writeAll (fs: (string * byte[]) list) =
                match fs with
                | [] -> Ok()
                | (rel, bytes) :: rest ->
                    match closureFileDest weirDir entry rel with
                    | Error e -> Error e
                    | Ok dest ->
                        match writeConfined weirDir dest bytes with
                        | Error e -> Error e
                        | Ok() -> writeAll rest

            writeAll files
            |> Result.bind (fun () ->
                try
                    let others =
                        entries |> List.filter (fun e -> not (e.Kind = "module" && e.Name = name))

                    writeLock weirDir (others @ [ entry ])

                    match priorEntry with
                    | Some({ Closure = Some _ } as pe) -> removeClosureFiles weirDir pe (Set.ofSeq newFiles.Keys)
                    | Some pe ->
                        // the single-file form gives way to the directory
                        match entryDest weirDir pe with
                        | Ok leaf when File.Exists leaf -> File.Delete leaf
                        | _ -> ()
                    | None -> ()

                    Ok(entry.Sha256, priorEntry |> Option.map (fun e -> e.Sha256), changes)
                with ex ->
                    Error $"write failed: {quoteData ex.Message}")))

// ---- the JSON Schema subset [D:yaml-schemas] -------------------------------

// corpus-measured (six real k8s standalone-strict schemas), then grown
// for the raw k8s OpenAPI shape [D:schema-types]. In the subset: type
// (string or array-of-strings, the nullable spelling), properties,
// required, items, additionalProperties (bool or schema), enum, oneOf
// restricted to scalar-type alternatives (every corpus occurrence is
// the IntOrString idiom), anyOf (all-scalar folds like oneOf; otherwise
// the alternatives are kept as SChoice — first-variant for the
// generator, unvalidated for the district), `nullable: true` (the
// OpenAPI 3.0 spelling), allOf of one schema plus annotations (the k8s
// $ref-with-description idiom), and in-document $ref
// (#/definitions/<name>, #/$defs/<name>, #/components/schemas/<name>)
// resolved against root-level holders. Annotations accepted and
// ignored: description, title, $schema, a root $id, x-*; format, const
// and the content keywords are noted, never checked
// [D:schema-const-format]. Everything else
// rejects with a teaching error naming the keyword and its JSON path —
// a cross-file $ref's teaching names the standalone variants (refs
// inlined at publish).
type Schema =
    | SAny
    | SScalar of kinds: Set<string> // "string" | "integer" | "number" | "boolean" | "null"
    // `kind`: the declared scalar type, else the values' one JSON kind
    // ("integer" | "number" | "boolean" | "string"), "mixed" when they
    // differ [D:schema-int-enum] [D:schema-enum-kind]
    // `nullListed`: null is one of the values AND the type allows it —
    // the note lists it only then [D:schema-enum-null]
    | SEnum of values: string list * kind: string * nullListed: bool
    | SObject of props: (string * Schema) list * required: string list * additional: AdditionalProps
    | SArray of items: Schema
    // an in-document reference, resolved via SchemaDoc.Defs — the name
    // is kept (the generator mints type names from it) [D:schema-types]
    | SRef of name: string
    // a general anyOf: alternatives in document order [D:schema-types]
    | SChoice of Schema list
    // `nullable: true` on a non-scalar (a scalar folds "null" into its
    // kind set instead) [D:schema-types]
    | SNullable of Schema
    // `format: int-or-string` on a string: the scalar is widened to
    // integer/string; the generator notes the format [D:schema-num-or-string]
    | SIntOrStringFormat of Schema
    // `format: uint64` on an integer: values past int64 exist, so the
    // generator drafts the digit-keeping DNode [D:schema-uint64]
    | SUint64Format of Schema
    // a type array mixing a scalar with array/object (or array with
    // object): one alternative per kind — SScalar, SObject, SArray —
    // the value's node kind picks the one it validates against
    // [D:schema-mixed-kinds]
    | SMixed of kinds: Set<string> * alts: Schema list
    // a $ref beside shape keywords (2020-12: the ref and its siblings
    // both apply) — validated as every member, drafted as one merged
    // record when all are objects [D:schema-ref-siblings]
    | SAllOf of Schema list

and AdditionalProps =
    | Closed
    | OpenProps
    | Vals of Schema

/// a parsed schema document: the root shape plus the root-level shared
/// definitions in-document $ref resolves against [D:schema-types]
type SchemaDoc = {
    Root: Schema
    Defs: Map<string, Schema>
    // validation keywords read but not enforced [D:schema-validation-keys]:
    // (definition key — None for the root tree, keyword, node path
    // within that tree); the generator notes the ones it drafts
    Unenforced: (string option * string * string) list
}

let private annotationKeys =
    set [
        "description"
        "format"
        "title"
        "$schema"
        "$comment"
        "example"
        "examples"
        "default"
    ]

// keywords that only VALIDATE a value — admitted, never enforced, each
// noted by the generator [D:schema-validation-keys]; a keyword that
// changes the shape stays refused
let private validationKeys =
    set [
        "minLength"
        "maxLength"
        "pattern"
        "minimum"
        "maximum"
        "exclusiveMinimum"
        "exclusiveMaximum"
        "multipleOf"
        "minItems"
        "maxItems"
        "uniqueItems"
        "minProperties"
        "maxProperties"
        "readOnly"
        "writeOnly"
        "deprecated"
        // the base type drafts; the value is not checked [D:schema-const-format]
        "const"
        "contentEncoding"
        "contentMediaType"
    ]

let private rejectedTeaching (path: string) (kw: string) : string =
    let where = if path = "" then "the schema root" else quoteData path

    match kw with
    | "$defs"
    | "definitions"
    | "components" ->
        $"at {where}: '{quoteData kw}' holds shared definitions at the schema ROOT only — in-document $ref resolves against the root holders"
    | "not"
    | "if"
    | "then"
    | "else" ->
        $"at {where}: '{quoteData kw}' (schema composition) is outside the subset — zero uses in the measured corpus"
    | _ -> $"at {where}: '{quoteData kw}' is outside the schema subset (it joins when a corpus needs it)"

/// the in-document $ref forms the subset resolves [D:schema-types]:
/// #/definitions/<name>, #/$defs/<name>, #/components/schemas/<name> —
/// one segment, JSON-pointer unescaped (~1 → /, ~0 → ~)
/// Any other in-document pointer (`#`, `#/definitions/a/properties/b`)
/// is kept whole as its key, starting with `#`, and resolved against the
/// document by parseSchema [D:schema-deep-refs]
let private refTarget (r: string) : string option =
    [ "#/definitions/"; "#/$defs/"; "#/components/schemas/" ]
    |> List.tryPick (fun prefix ->
        if r.StartsWith prefix then
            let rest = r.Substring prefix.Length

            if rest <> "" && not (rest.Contains "/") then
                Some(rest.Replace("~1", "/").Replace("~0", "~"))
            else
                None
        else
            None)
    |> Option.orElse (if r = "#" || r.StartsWith "#/" then Some r else None)

let private tryProp (name: string) (el: Text.Json.JsonElement) : Text.Json.JsonElement option =
    match el.TryGetProperty name with
    | true, v -> Some v
    | _ -> None

/// an in-document JSON pointer's target (RFC 6901 in a URI fragment:
/// percent-decoded, then ~1 → /, ~0 → ~), or None when it names no node
let pointerTarget (root: Text.Json.JsonElement) (ptr: string) : Text.Json.JsonElement option =
    if ptr = "#" then
        Some root
    elif not (ptr.StartsWith "#/") then
        None
    else
        ptr.Substring(2).Split '/'
        |> Array.map (fun seg -> Uri.UnescapeDataString(seg).Replace("~1", "/").Replace("~0", "~"))
        |> Array.fold
            (fun (acc: Text.Json.JsonElement option) seg ->
                match acc with
                | Some el when el.ValueKind = Text.Json.JsonValueKind.Object -> tryProp seg el
                | Some el when el.ValueKind = Text.Json.JsonValueKind.Array ->
                    match Int32.TryParse seg with
                    | true, i when i >= 0 && i < el.GetArrayLength() -> Some(el[i])
                    | _ -> None
                | _ -> None)
            (Some root)

/// the parse's context: the unenforced-keyword sink and the document
/// root, for a oneOf/anyOf alternative's $ref [D:schema-bool-or-string]
type private ParseCtx = {
    Unenforced: Collections.Generic.List<string * string>
    Root: Text.Json.JsonElement
}

// a schema node's shape keywords — beside a $ref they apply too
// (2020-12) [D:schema-ref-siblings]; everything else there annotates
let private shapeKeys =
    set [
        "properties"
        "required"
        "additionalProperties"
        "items"
        "enum"
        "oneOf"
        "anyOf"
        "allOf"
    ]

// a null-only alternative ({type: null} / {type: ["null"]})
let private nullOnly (alt: Text.Json.JsonElement) =
    alt.ValueKind = Text.Json.JsonValueKind.Object
    && (match alt.TryGetProperty "type" with
        | true, t when t.ValueKind = Text.Json.JsonValueKind.String -> t.GetString() = "null"
        | true, t when t.ValueKind = Text.Json.JsonValueKind.Array ->
            t.GetArrayLength() = 1
            && t[0].ValueKind = Text.Json.JsonValueKind.String
            && t[0].GetString() = "null"
        | _ -> false)
    && alt.EnumerateObject()
       |> Seq.forall (fun p -> p.Name = "type" || annotationKeys.Contains p.Name || p.Name.StartsWith "x-")

/// an allOf member that carries only annotations (description, x-*, …)
/// contributes no shape — the k8s idiom wraps one $ref with one of these
let private annotationOnly (el: Text.Json.JsonElement) : bool =
    el.ValueKind = Text.Json.JsonValueKind.Object
    && el.EnumerateObject()
       |> Seq.forall (fun p -> annotationKeys.Contains p.Name || p.Name.StartsWith "x-")

let private sequenceResults (rs: Result<'a, 'e> list) : Result<'a list, 'e> =
    (Ok [], rs)
    ||> List.fold (fun acc r ->
        match acc, r with
        | Error e, _
        | _, Error e -> Error e
        | Ok list, Ok a -> Ok(a :: list))
    |> Result.map List.rev

let rec private parseNode (ctx: ParseCtx) (path: string) (el: Text.Json.JsonElement) : Result<Schema, string> =
    let unenforced = ctx.Unenforced
    let parseNode = parseNode ctx
    let objectNode = objectNode ctx
    let where = if path = "" then "the schema root" else quoteData path

    if el.ValueKind <> Text.Json.JsonValueKind.Object then
        Error $"at {where}: a schema node must be an object"
    else
        // reject unknown keywords first, so the teaching names them; the
        // definition holders are known at the root only [D:schema-types]
        let mutable rejection = None

        for p in el.EnumerateObject() do
            let k = p.Name

            let known =
                k = "type"
                || shapeKeys.Contains k
                || k = "$ref"
                || k = "nullable"
                || (path = "" && (k = "definitions" || k = "$defs" || k = "components"))
                // a root $id names the document, ignored: refs resolve
                // in-document [D:schema-const-format]
                || (path = "" && k = "$id")
                || annotationKeys.Contains k
                || k.StartsWith "x-"
                || validationKeys.Contains k

            if validationKeys.Contains k then
                unenforced.Add((k, path))

            // a format is never checked [D:schema-const-format];
            // int-or-string changes the draft and carries its own note
            let intOrString =
                p.Value.ValueKind = Text.Json.JsonValueKind.String
                && p.Value.GetString() = "int-or-string"

            if k = "format" && not intOrString then
                unenforced.Add((k, path))

            if not known && rejection.IsNone then
                rejection <- Some(rejectedTeaching path k)

        match rejection with
        | Some e -> Error e
        | None ->

            let getProp (name: string) = tryProp name el

            // `nullable: true` (the OpenAPI 3.0 spelling) folds into a
            // scalar's kind set; anything else wraps [D:schema-types]
            let applyNullable (r: Result<Schema, string>) =
                match getProp "nullable" with
                | Some n when n.ValueKind = Text.Json.JsonValueKind.True ->
                    r
                    |> Result.map (function
                        | SScalar kinds -> SScalar(Set.add "null" kinds)
                        | s -> SNullable s)
                | _ -> r

            // a value's JSON kind in the subset's type words
            let jsonKind (v: Text.Json.JsonElement) =
                match v.ValueKind with
                | Text.Json.JsonValueKind.String -> Some "string"
                | Text.Json.JsonValueKind.Number when fst (v.TryGetInt64()) -> Some "integer"
                | Text.Json.JsonValueKind.Number -> Some "number"
                | Text.Json.JsonValueKind.True
                | Text.Json.JsonValueKind.False -> Some "boolean"
                | Text.Json.JsonValueKind.Null -> Some "null"
                | _ -> None

            let typeKinds =
                match getProp "type" with
                | None ->
                    // an untyped const drafts its value's scalar kind
                    // [D:schema-const-format]
                    getProp "const" |> Option.bind jsonKind |> Option.map Set.singleton
                | Some t when t.ValueKind = Text.Json.JsonValueKind.String -> Some(Set.singleton (t.GetString()))
                | Some t when t.ValueKind = Text.Json.JsonValueKind.Array ->
                    Some(t.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> Set.ofSeq)
                | Some _ -> Some Set.empty

            // the scalar-alternatives fold shared by oneOf and anyOf —
            // the IntOrString idiom in both its spellings
            // — a $ref alternative speaks through its target's type
            // (GH Actions' `boolean | ${{ expr }}`) [D:schema-bool-or-string]
            let rec altKinds (depth: int) (alt: Text.Json.JsonElement) =
                match alt.TryGetProperty "type" with
                | true, t when t.ValueKind = Text.Json.JsonValueKind.String -> [ t.GetString() ]
                | true, t when t.ValueKind = Text.Json.JsonValueKind.Array ->
                    t.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> List.ofSeq
                | _ ->
                    match alt.TryGetProperty "$ref" with
                    | true, r when r.ValueKind = Text.Json.JsonValueKind.String && depth < 32 ->
                        let raw = r.GetString()

                        let target =
                            match refTarget raw with
                            | Some key when not (key.StartsWith "#") ->
                                [ "definitions"; "$defs" ]
                                |> List.tryPick (fun h ->
                                    match ctx.Root.TryGetProperty h with
                                    | true, hv when hv.ValueKind = Text.Json.JsonValueKind.Object -> tryProp key hv
                                    | _ -> None)
                                |> Option.orElse (pointerTarget ctx.Root raw)
                            | Some _ -> pointerTarget ctx.Root raw
                            | None -> None

                        match target with
                        | Some t when t.ValueKind = Text.Json.JsonValueKind.Object -> altKinds (depth + 1) t
                        | _ -> [ "?" ]
                    | _ -> [ "?" ]

            let scalarAlts (alts: Text.Json.JsonElement) =
                let kinds = alts.EnumerateArray() |> Seq.collect (altKinds 0) |> Set.ofSeq

                if kinds.Contains "?" || kinds.Contains "object" || kinds.Contains "array" then
                    None
                else
                    Some(SScalar kinds)

            // `[X, {type: null}]` in either order is X or null — Option<X>
            // for any X, a $ref, array or object included [D:schema-null-alt]
            let nullPair (kw: string) (alts: Text.Json.JsonElement) =
                if alts.ValueKind = Text.Json.JsonValueKind.Array && alts.GetArrayLength() = 2 then
                    match nullOnly alts[0], nullOnly alts[1] with
                    | true, false -> Some(parseNode (path + $"{kw}[1].") alts[1])
                    | false, true -> Some(parseNode (path + $"{kw}[0].") alts[0])
                    | _ -> None
                    |> Option.map (
                        Result.map (function
                            | SScalar kinds -> SScalar(Set.add "null" kinds)
                            | SNullable s -> SNullable s
                            | s -> SNullable s)
                    )
                else
                    None

            // a format the scalar fold would drop (uint64, int-or-string)
            // beside null keeps its draft under the Option [D:schema-null-format]
            let formattedNull (r: Result<Schema, string>) =
                match r with
                | Ok(SNullable(SUint64Format _ | SIntOrStringFormat _)) -> true
                | _ -> false

            match getProp "$ref" with
            | Some r when r.ValueKind = Text.Json.JsonValueKind.String ->
                // a $ref node is the reference; its shape siblings apply
                // too (2020-12) — annotations stay annotations (draft-4,
                // the k8s shape) [D:schema-types] [D:schema-ref-siblings]
                let raw = r.GetString()

                let siblings =
                    el.EnumerateObject()
                    |> Seq.filter (fun p -> shapeKeys.Contains p.Name)
                    |> List.ofSeq

                let withSiblings (target: Schema) =
                    if siblings.IsEmpty then
                        Ok target
                    else
                        // the node minus its $ref, parsed as its own schema
                        let buffer = Buffers.ArrayBufferWriter<byte>()

                        (use w = new Text.Json.Utf8JsonWriter(buffer)
                         w.WriteStartObject()

                         for p in el.EnumerateObject() do
                             if p.Name <> "$ref" && p.Name <> "nullable" then
                                 p.WriteTo w

                         w.WriteEndObject())

                        let restEl = Text.Json.JsonDocument.Parse(buffer.WrittenMemory).RootElement
                        parseNode path restEl |> Result.map (fun sib -> SAllOf [ target; sib ])

                (match refTarget raw with
                 | Some name -> withSiblings (SRef name)
                 | None ->
                     Error
                         $"at {where}: '$ref' \"{quoteData raw}\" does not point into this document — in-document refs only (#/definitions/<name>, #/$defs/<name>, #/components/schemas/<name>); for cross-file refs add a bundled or standalone variant of the schema")
                |> applyNullable
            | Some _ -> Error $"at {where}: '$ref' must be a string"
            | None ->

                match getProp "allOf" with
                | Some members ->
                    // one schema plus annotations flattens (the k8s
                    // $ref-with-description idiom); anything else stays
                    // outside the subset [D:schema-types]
                    let substantive =
                        members.EnumerateArray()
                        |> Seq.filter (fun m -> not (annotationOnly m))
                        |> List.ofSeq

                    (match substantive with
                     | [ one ] -> parseNode (path + "allOf.") one
                     | _ ->
                         Error
                             $"at {where}: 'allOf' is supported as ONE schema plus annotations (the k8s $ref-with-description idiom) — general composition is outside the subset")
                    |> applyNullable
                | None ->

                    match getProp "enum" with
                    | Some e ->
                        // a null member (or a null in the type list) is
                        // absence: the enum drafts Option<T> over the rest
                        // [D:schema-enum-null]
                        let enumNull =
                            e.EnumerateArray()
                            |> Seq.exists (fun v -> v.ValueKind = Text.Json.JsonValueKind.Null)

                        let hasNull =
                            enumNull || (typeKinds |> Option.exists (fun ks -> ks.Contains "null"))

                        let nullListed =
                            enumNull && (typeKinds |> Option.forall (fun ks -> ks.Contains "null"))

                        let values =
                            e.EnumerateArray()
                            |> Seq.filter (fun v -> v.ValueKind <> Text.Json.JsonValueKind.Null)
                            |> Seq.map (fun v ->
                                match v.ValueKind with
                                | Text.Json.JsonValueKind.String -> v.GetString()
                                | _ -> v.GetRawText())
                            |> List.ofSeq

                        // the declared scalar type wins; else the values'
                        // own kind (integers inside a number enum count as
                        // numbers), "mixed" when they disagree
                        // [D:schema-enum-kind]
                        let declared =
                            typeKinds
                            |> Option.map (Set.remove "null")
                            |> Option.filter (fun ks -> ks.Count = 1)
                            |> Option.map Set.minElement
                            |> Option.filter (fun k -> List.contains k [ "string"; "integer"; "number"; "boolean" ])

                        let kind =
                            match declared with
                            | Some k -> k
                            | None ->
                                let kinds =
                                    e.EnumerateArray()
                                    |> Seq.map (fun v -> jsonKind v |> Option.defaultValue "mixed")
                                    |> Set.ofSeq
                                    |> Set.remove "null"

                                match Set.toList kinds with
                                | [ k ] -> k
                                | [ "integer"; "number" ] -> "number"
                                | [] -> "string"
                                | _ -> "mixed"

                        applyNullable (
                            Ok(
                                match values, hasNull with
                                | [], true -> SScalar(Set.singleton "null")
                                | _, true -> SNullable(SEnum(values, kind, nullListed))
                                | _, false -> SEnum(values, kind, false)
                            )
                        )
                    | None ->

                        match getProp "oneOf" with
                        | Some alts ->
                            // the IntOrString idiom: every alternative must be scalar-typed
                            (match scalarAlts alts, nullPair "oneOf" alts with
                             | _, Some r when formattedNull r -> r
                             | Some s, _ -> Ok s
                             | None, Some r -> r
                             | None, None ->
                                 // one alternative per JSON kind (a scalar
                                 // beside an object/array) is a type list —
                                 // the mixed-kinds draft [D:schema-mixed-kinds]
                                 let kinds =
                                     alts.EnumerateArray()
                                     |> Seq.map (fun alt ->
                                         match altKinds 0 alt with
                                         | [ k ] when k <> "?" && k <> "null" -> Some k
                                         | _ -> None)
                                     |> List.ofSeq

                                 let known = kinds |> List.choose id

                                 if
                                     kinds |> List.forall Option.isSome
                                     && known.Length >= 2
                                     && List.distinct known = known
                                     && not (List.contains "integer" known && List.contains "number" known)
                                     && (List.contains "object" known || List.contains "array" known)
                                 then
                                     let alt (k: string) =
                                         let i = known |> List.findIndex (fun k2 -> k2 = k)
                                         parseNode (path + $"oneOf[{i}].") alts[i]

                                     let scalars = known |> List.filter (fun k -> k <> "object" && k <> "array")

                                     [
                                         match scalars with
                                         | [] -> ()
                                         | [ one ] -> yield alt one
                                         | many -> yield Ok(SScalar(Set.ofList many))
                                         if List.contains "object" known then
                                             yield alt "object"
                                         if List.contains "array" known then
                                             yield alt "array"
                                     ]
                                     |> sequenceResults
                                     |> Result.map (fun alts -> SMixed(Set.ofList known, alts))
                                 else
                                     Error
                                         $"at {where}: 'oneOf' is supported only over scalar type alternatives (the IntOrString idiom), one alternative per JSON kind, or one schema beside null — general composition is outside the subset")
                            |> applyNullable
                        | None ->

                            match getProp "anyOf" with
                            | Some alts ->
                                // all-scalar folds like oneOf; otherwise the
                                // alternatives are kept — first-variant for the
                                // generator, unvalidated for the district
                                // [D:schema-types]
                                (match scalarAlts alts, nullPair "anyOf" alts with
                                 | _, Some r when formattedNull r -> r
                                 | Some s, _ -> Ok s
                                 | None, Some r -> r
                                 | None, None ->
                                     alts.EnumerateArray()
                                     |> Seq.indexed
                                     |> Seq.fold
                                         (fun acc (i, alt) ->
                                             acc
                                             |> Result.bind (fun list ->
                                                 parseNode (path + $"anyOf[{i}].") alt
                                                 |> Result.map (fun s -> s :: list)))
                                         (Ok [])
                                     |> Result.map (List.rev >> SChoice))
                                |> applyNullable
                            | None ->

                                // `type: ["object","null"]` / `["array","null"]`
                                // wrap like `nullable: true` does — the null
                                // spelling follows the value [D:schema-types]
                                let nullListed = typeKinds |> Option.exists (fun ks -> ks.Contains "null")

                                let formatIs (v: string) =
                                    getProp "format"
                                    |> Option.exists (fun f ->
                                        f.ValueKind = Text.Json.JsonValueKind.String && f.GetString() = v)

                                let wrapNullListed (r: Result<Schema, string>) =
                                    if nullListed then Result.map SNullable r else r

                                let mixed (kinds: Set<string>) =
                                    let containers = Set.intersect kinds (set [ "object"; "array" ])
                                    let scalars = kinds - containers

                                    not containers.IsEmpty
                                    && (containers.Count > 1 || not (Set.remove "null" scalars).IsEmpty)

                                let arrayNode () =
                                    match getProp "items" with
                                    | Some items -> parseNode (path + "items.") items |> Result.map SArray
                                    | None -> Ok(SArray SAny)

                                (match typeKinds with
                                 // a scalar beside a container is neither
                                 // [D:schema-mixed-kinds]: every kind keeps
                                 // its own alternative
                                 | Some kinds when mixed kinds ->
                                     let scalars = kinds - set [ "object"; "array" ]

                                     [
                                         if not scalars.IsEmpty then
                                             yield Ok(SScalar scalars)
                                         if kinds.Contains "object" then
                                             yield objectNode path el getProp
                                         if kinds.Contains "array" then
                                             yield arrayNode ()
                                     ]
                                     |> sequenceResults
                                     |> Result.map (fun alts -> SMixed(kinds, alts))
                                 | Some kinds when
                                     kinds.Contains "object" || (kinds.IsEmpty && getProp("properties").IsSome)
                                     ->
                                     objectNode path el getProp |> wrapNullListed
                                 | None when (getProp "properties").IsSome -> objectNode path el getProp
                                 | Some kinds when kinds.Contains "array" -> arrayNode () |> wrapNullListed
                                 // `format: int-or-string` on a string field
                                 // (swagger's IntOrString) [D:schema-num-or-string]
                                 | Some kinds when
                                     kinds.Contains "string"
                                     && Set.isSubset kinds (set [ "string"; "integer"; "null" ])
                                     && formatIs "int-or-string"
                                     ->
                                     Ok(SIntOrStringFormat(SScalar(Set.add "integer" kinds)))
                                 | Some kinds when
                                     Set.remove "null" kinds = Set.singleton "integer" && formatIs "uint64"
                                     ->
                                     Ok(SUint64Format(SScalar kinds))
                                 | Some kinds when not kinds.IsEmpty -> Ok(SScalar kinds)
                                 // the k8s int-or-string marker alone, no
                                 // type: the anyOf idiom's own kinds
                                 // [D:schema-int-or-string]
                                 | None when
                                     getProp "x-kubernetes-int-or-string"
                                     |> Option.exists (fun m -> m.ValueKind = Text.Json.JsonValueKind.True)
                                     ->
                                     Ok(SScalar(Set.ofList [ "integer"; "string" ]))
                                 | _ -> Ok SAny)
                                |> applyNullable

and private objectNode
    (ctx: ParseCtx)
    (path: string)
    (el: Text.Json.JsonElement)
    (getProp: string -> Text.Json.JsonElement option)
    =
    let parseNode = parseNode ctx

    let required =
        match getProp "required" with
        | Some r when r.ValueKind = Text.Json.JsonValueKind.Array ->
            r.EnumerateArray() |> Seq.map (fun e -> e.GetString()) |> List.ofSeq
        | _ -> []

    let additional =
        match getProp "additionalProperties" with
        | Some a when a.ValueKind = Text.Json.JsonValueKind.False -> Ok Closed
        | Some a when a.ValueKind = Text.Json.JsonValueKind.Object ->
            parseNode (path + "additionalProperties.") a |> Result.map Vals
        | _ -> Ok OpenProps

    additional
    |> Result.bind (fun additional ->
        let props =
            match getProp "properties" with
            | Some ps when ps.ValueKind = Text.Json.JsonValueKind.Object ->
                ps.EnumerateObject()
                |> Seq.fold
                    (fun acc p ->
                        acc
                        |> Result.bind (fun list ->
                            parseNode (path + "properties." + p.Name + ".") p.Value
                            |> Result.map (fun s -> (p.Name, s) :: list)))
                    (Ok [])
                |> Result.map List.rev
            | _ -> Ok []

        props |> Result.map (fun props -> SObject(props, required, additional)))

// every SRef a tree reaches — the parse-time resolution check's walk
let rec private refsOf (s: Schema) : string list =
    match s with
    | SRef n -> [ n ]
    | SObject(props, _, additional) ->
        (props |> List.collect (snd >> refsOf))
        @ (match additional with
           | Vals v -> refsOf v
           | _ -> [])
    | SArray items -> refsOf items
    | SNullable inner
    | SIntOrStringFormat inner
    | SUint64Format inner -> refsOf inner
    | SChoice alts
    | SAllOf alts
    | SMixed(_, alts) -> alts |> List.collect refsOf
    | SAny
    | SScalar _
    | SEnum _ -> []

/// parse a vendored schema file's text into the subset tree — the root
/// shape plus the root-level definition holders (definitions / $defs /
/// components.schemas) in-document $ref resolves against; every $ref is
/// checked to resolve here, so consumers never meet a dangling name.
/// Errors carry the schema name and the JSON path of the offender.
let parseSchema (name: string) (text: string) : Result<SchemaDoc, string> =
    match parseJsonBounded text with
    | Error(Some why) -> Error $"schema {quoteData name}: valid JSON, but {why}"
    | Error None ->
        let why =
            try
                Text.Json.JsonDocument.Parse(text).Dispose()
                ""
            with ex ->
                ex.Message

        Error $"schema {quoteData name}: not valid JSON — {Weir.Types.quoteData why}"
    | Ok parsed ->
        try
            use doc = parsed
            let root = doc.RootElement

            let holders =
                if root.ValueKind <> Text.Json.JsonValueKind.Object then
                    []
                else
                    [
                        tryProp "definitions" root
                        tryProp "$defs" root
                        tryProp "components" root |> Option.bind (tryProp "schemas")
                    ]
                    |> List.choose id
                    |> List.filter (fun h -> h.ValueKind = Text.Json.JsonValueKind.Object)

            let unenforced = ResizeArray<string option * string * string>()

            // one tree's unenforced keywords, paths relative to that tree
            let parseTree (key: string option) (prefix: string) (el: Text.Json.JsonElement) =
                let acc = Collections.Generic.List<string * string>()
                let r = parseNode { Unenforced = acc; Root = root } prefix el

                for kw, p in acc do
                    unenforced.Add((key, kw, p.Substring prefix.Length))

                r

            let defs =
                holders
                |> List.collect (fun h -> h.EnumerateObject() |> List.ofSeq)
                |> List.fold
                    (fun acc p ->
                        acc
                        |> Result.bind (fun m ->
                            parseTree (Some p.Name) $"definitions.{p.Name}." p.Value
                            |> Result.map (fun s -> Map.add p.Name s m)))
                    (Ok Map.empty)

            (defs
             |> Result.bind (fun defs ->
                 parseTree None "" root
                 |> Result.bind (fun rootSchema ->
                     // a pointer ref (`#`, `#/definitions/a/properties/b`) joins
                     // the defs under its own key: the subtree it names, parsed
                     // once; `#` is the root itself [D:schema-deep-refs]
                     let rec closePointers (defs: Map<string, Schema>) (pending: string list) =
                         match pending with
                         | [] -> Ok defs
                         | key :: rest when Map.containsKey key defs || not (key.StartsWith "#") ->
                             closePointers defs rest
                         | "#" :: rest -> closePointers (Map.add "#" rootSchema defs) rest
                         | key :: rest ->
                             match pointerTarget root key with
                             | None ->
                                 Error
                                     $"'$ref' \"{quoteData key}\" does not resolve — no such location in this document"
                             | Some el ->
                                 let prefix =
                                     (key.Substring(2).Split '/'
                                      |> Array.map (fun seg ->
                                          Uri.UnescapeDataString(seg).Replace("~1", "/").Replace("~0", "~"))
                                      |> String.concat ".")
                                     + "."

                                 match parseTree (Some key) prefix el with
                                 | Error e -> Error e
                                 | Ok sub -> closePointers (Map.add key sub defs) (refsOf sub @ rest)

                     let allRefs =
                         refsOf rootSchema @ (defs |> Map.toList |> List.collect (snd >> refsOf))

                     closePointers defs allRefs
                     |> Result.bind (fun defs ->
                         let dangling =
                             (refsOf rootSchema @ (defs |> Map.toList |> List.collect (snd >> refsOf)))
                             |> List.tryFind (fun n -> not (Map.containsKey n defs))

                         match dangling with
                         | Some n ->
                             Error
                                 $"'$ref' to '{quoteData n}' does not resolve — no such definition in the document's root holders"
                         | None ->
                             Ok {
                                 Root = rootSchema
                                 Defs = defs
                                 Unenforced = List.ofSeq unenforced
                             }))))
            |> Result.mapError (fun e -> $"schema {quoteData name}: {e}")
        with ex ->
            Error $"schema {quoteData name}: not valid JSON — {Weir.Types.quoteData ex.Message}"

/// follow a chain of pure refs to a shape (a ref-to-a-ref); a ref cycle
/// with no shape in between lands on SAny — validation relaxes, the
/// generator notes [D:schema-types]
let rec deref (defs: Map<string, Schema>) (seen: Set<string>) (s: Schema) : Schema =
    match s with
    | SRef n when Set.contains n seen -> SAny
    | SRef n ->
        match Map.tryFind n defs with
        | Some t -> deref defs (Set.add n seen) t
        | None -> SAny
    | s -> s

/// `additionalProperties: false` present anywhere in the document — a
/// schema without one cannot fire unknown-field checks [D:yaml-schemas];
/// add warns off this fact, the schema= hover renders it [D:schema-hover]
let rec anyClosedProps (el: Text.Json.JsonElement) : bool =
    match el.ValueKind with
    | Text.Json.JsonValueKind.Object ->
        el.EnumerateObject()
        |> Seq.exists (fun p ->
            (p.Name = "additionalProperties"
             && p.Value.ValueKind = Text.Json.JsonValueKind.False)
            || anyClosedProps p.Value)
    | Text.Json.JsonValueKind.Array -> el.EnumerateArray() |> Seq.exists anyClosedProps
    | _ -> false

// ---- add / restore / verify ------------------------------------------------
// `add <kind>` is kind-aware (acquiring differs per kind: a schema is
// a url fetch; a signature will generate from the installed tool; a
// module will clone at a ref); `restore` and `verify` are
// kind-agnostic by construction — every lock entry is source + hash +
// path, so they need to know nothing about the artifact.

/// `weir schema add <url> --as <name>`: fetch, write under the kind
/// directory, upsert the lock entry.
let addFetched (weirDir: string) (kind: string) (name: string) (url: string) : Result<string, string> =
    // a local path or a non-http URL is refused by the command's own
    // usage, never the transport's words [D:http-url-refused]
    match
        (match Http.urlUnsendable url with
         | Some _ -> Error $"{kind} add takes an http(s) URL; got '{quoteData (Http.redactUrl url)}'"
         | None -> fetchBytes url)
    with
    | Error e -> Error e
    | Ok(bytes, contentType) ->
        // [D:add-validates]: add validates everything the checker will
        // later require and writes nothing if it cannot — an artifact
        // that passes add and fails at check has already put a broken
        // entry in the one file restore and verify trust. Gates in
        // order; the first failure returns with .weir/ untouched.
        let ct = contentType |> Option.defaultValue "unknown"

        let parsed =
            match parseJsonBytesBounded bytes with
            | Ok d -> Ok d
            | Error(Some why) -> Error $"the response is valid JSON, but {why}; nothing was written"
            | Error None ->
                Error $"the response is not JSON (Content-Type: {quoteData ct}){rawUrlHint url}; nothing was written"

        parsed
        |> Result.bind (fun doc ->
            use doc = doc
            let root = doc.RootElement

            let schemaShaped =
                root.ValueKind = Text.Json.JsonValueKind.Object
                && [ "$schema"; "type"; "properties"; "$defs" ]
                   |> List.exists (fun k -> (tryProp k root).IsSome)

            if kind = "schema" && not schemaShaped then
                Error
                    "valid JSON, but not a schema — no $schema, type, properties, or $defs at the top level; nothing was written"
            else

                // the subset check runs at add, not at first use: the failure
                // lands where the user can act, and an out-of-subset schema
                // never reaches the lockfile
                let subset =
                    if kind = "schema" then
                        parseSchema name (Text.Encoding.UTF8.GetString bytes) |> Result.map ignore
                    else
                        Ok()

                match subset with
                | Error e -> Error $"{e}; nothing was written"
                | Ok() ->

                    AtomicFile.withWeirDirLock weirDir (fun () ->
                        readLock weirDir
                        |> Result.bind (fun entries ->
                            // a schema with no `additionalProperties: false` anywhere cannot
                            // fire unknown-field checks — the feature's whole point — so a
                            // silently-inert contract warns at add time (the vacuous-pin
                            // class). Plain `-standalone` k8s variants have exactly this
                            // shape; `-standalone-strict` is the load-bearing variant.
                            if kind = "schema" then
                                if not (anyClosedProps root) then
                                    Console.Error.WriteLine
                                        $"weir schema add: warning: {quoteData name} has no `additionalProperties: false` anywhere — unknown-field checking will NOT fire for it (for k8s, use the -standalone-strict variant)"

                            // only now touch the disk — the file and the lock entry
                            // land together or not at all
                            let rel = Path.Combine(kind + "s", name + ".json")

                            writeEntry weirDir entries kind name rel url bytes ignore
                            |> Result.map (fun hash ->
                                $"added {kind} {quoteData name} ({hash.Substring(0, 12)}…) from {quoteData (Http.redactUrl url)}"))))

/// is `url` the base's own origin, at or below the base's path
/// [D:closure-url-under] — asked of the URL as the HTTP client reads it, so
/// a `%2e%2e` or a backslash that the client folds into `..` is seen folded.
/// A closure file is fetched with the entry's token only from there
let urlUnder (baseUrl: string) (url: string) : bool =
    try
        let b = Uri baseUrl
        let u = Uri url

        u.Scheme = b.Scheme
        && u.Host = b.Host
        && u.Port = b.Port
        && u.UserInfo = b.UserInfo
        && b.AbsolutePath.EndsWith "/"
        && u.AbsolutePath.StartsWith(b.AbsolutePath, StringComparison.Ordinal)
    with _ ->
        false

/// restore one closure entry [D:add-module-closure]: every file present
/// and true is left alone; an absent or drifted one is refetched at the
/// pinned commit (the locked base + its path) and hash-checked against
/// its own lock line before the confined write
let private restoreClosure (weirDir: string) (e: LockEntry) (c: ModuleClosure) : Result<string list, string> =
    let headers, tokenHost = moduleFetchHeaders e.Url

    let rec go (acc: string list) (files: (string * string) list) =
        match files with
        | [] -> Ok(List.rev acc)
        | (rel, sha) :: rest ->
            match closureFileDest weirDir e rel with
            | Error refusal -> Error refusal
            | Ok dest ->
                let present = File.Exists dest

                if present && artifactSha dest = sha then
                    go acc rest
                else
                    let url = e.Url + rel

                    // the file is fetched where the entry lives: a path that
                    // moves the url to another origin, or out from under the
                    // entry's own, would carry the entry's token there
                    let under = urlUnder e.Url url

                    match
                        (if under then
                             fetchBytesWith headers url
                         else
                             Error "the path leaves the entry's url — this lock was tampered with or hand-edited")
                    with
                    | Error err ->
                        let err =
                            match tokenHost with
                            | Some h -> hintPrivate h err
                            | None -> err

                        Error $"{e.Kind} {e.Name}: {rel}: {err}"
                    | Ok(bytes, _) ->
                        let hash = sha256Hex bytes

                        if hash <> sha then
                            // a raw root's lock entry is its own re-add: the
                            // base url plus --path entry [D:add-module-closure]
                            let readd =
                                match c.Commit with
                                | None ->
                                    $"weir module add {shellWord (Http.redactUrl e.Url)} --path {shellWord c.Entry} --as {shellWord e.Name}"
                                | Some _ -> $"weir module add <src>//<file>@<ref> --as {shellWord e.Name}"

                            Error
                                $"{e.Kind} {e.Name}: {rel}: fetched bytes hash {hash.Substring(0, 12)}… but the lock records {sha.Substring(0, 12)}… — the source changed; if intended, re-add it: `{readd}`"
                        else
                            match writeConfined weirDir dest bytes with
                            | Error w -> Error $"{e.Kind} {e.Name}: {w}"
                            | Ok() ->
                                let line =
                                    if present then
                                        $"{e.Kind} {e.Name}: {rel}: repaired — refetched over a modified copy"
                                    else
                                        $"{e.Kind} {e.Name}: {rel}: restored from {quoteData (Http.redactUrl url)}"

                                go (line :: acc) rest

    match go [] c.Files with
    | Ok [] -> Ok [ $"{e.Kind} {e.Name}: present ({List.length c.Files} files)" ]
    | other -> other

let restore (weirDir: string) : Result<string list, string> =
    match readLock weirDir with
    | Error e -> Error e
    | Ok [] -> Ok [ "the lock records nothing yet — add with: weir schema add <url> --as <name>" ]
    | Ok entries ->
        let results =
            entries
            |> List.map (fun e ->
                match e.Closure with
                | Some c -> restoreClosure weirDir e c
                | None ->
                    // confine per entry [D:lockfile-confinement]: a hostile
                    // path refuses here (located, naming the entry) and writes
                    // nothing; a benign sibling still restores. restore
                    // overwrites only its own artifacts inside .weir/, never a
                    // path outside it — the confinement makes "outside"
                    // unreachable [D:lockfile-confinement]
                    entryDest weirDir e
                    |> Result.bind (fun dest ->
                        // a present-but-modified url artifact is drift from the
                        // lock's intent — restore repairs it by refetching, the
                        // same hash-checked path an absent file takes (a
                        // deliberate local edit is a re-add, not an edit-in-place)
                        let actual = if File.Exists dest then Some(artifactSha dest) else None

                        if actual = Some e.Sha256 then
                            Ok [ $"{e.Kind} {e.Name}: present" ]
                        elif e.Url.StartsWith "generated:" && actual.IsSome then
                            // a modified generated file is reported as verify reports
                            // it — never `present`; restore cannot refetch it and never
                            // regenerates [D:command-signatures]
                            Error
                                $"{e.Kind} {e.Name}: MODIFIED — sha256 {actual.Value.Substring(0, 12)}…, lock records {e.Sha256.Substring(0, 12)}… — a generated file is not refetched; restore the checked-in copy, or regenerate deliberately with `weir sig add {shellWord e.Name}`"
                        elif e.Url.StartsWith "generated:" then
                            // the ruled restore behaviour for a generated entry
                            // [D:command-signatures]: never regenerate (that would
                            // make a checked-in signature depend on the machine
                            // running restore). Present = confirmed by the verify
                            // pass; absent = it was never checked in, and only
                            // regeneration can recreate it — say so.
                            Error
                                $"{e.Kind} {e.Name}: ABSENT and generated (nothing to fetch) — the file should be checked in; recreate deliberately with `weir sig add {shellWord e.Name}`"
                        else
                            // a module re-fetch carries the host token `module add`
                            // sent, or a private module 404s
                            let fetched =
                                if e.Kind = "module" then
                                    let headers, tokenHost = moduleFetchHeaders e.Url

                                    fetchBytesWith headers e.Url
                                    |> Result.mapError (fun err ->
                                        match tokenHost with
                                        | Some h -> hintPrivate h err
                                        | None -> err)
                                else
                                    fetchBytes e.Url

                            match fetched with
                            | Error err -> Error $"{e.Kind} {e.Name}: {err}"
                            | Ok(bytes, _) ->
                                let hash = sha256Hex bytes

                                // the re-add names the entry's own kind — a module's
                                // locked url is the raw URL `module add` accepts
                                let readd =
                                    $"`weir {e.Kind} add {shellWord (Http.redactUrl e.Url)} --as {shellWord e.Name}`"

                                if hash <> e.Sha256 then
                                    Error
                                        $"{e.Kind} {e.Name}: fetched bytes hash {hash.Substring(0, 12)}… but the lock records {e.Sha256.Substring(0, 12)}… — the source changed; if intended, re-add it: {readd}"
                                else
                                    let repaired = File.Exists dest

                                    // the TOCTOU-tight write [D:lockfile-symlink-confinement]:
                                    // writeConfined realpath-verifies the parent and opens the
                                    // leaf O_NOFOLLOW, so a symlinked component (DA-04) is
                                    // refused at open, not merely at the earlier preflight
                                    match writeConfined weirDir dest bytes with
                                    | Error w -> Error $"{e.Kind} {e.Name}: {w}"
                                    | Ok() ->

                                        Ok [
                                            (if repaired then
                                                 $"{e.Kind} {e.Name}: repaired — refetched over a modified copy"
                                             else
                                                 $"{e.Kind} {e.Name}: restored from {quoteData (Http.redactUrl e.Url)}")
                                        ]))

        results |> sequenceResults |> Result.map List.concat

/// the version probe's three honest answers [D:sig-version-probe]:
/// absent, speaks, or refuses every rung — a nonzero exit's output is
/// a usage dump (paths included), never an identity; recording it
/// would leak the error text into committed sigs
type VersionProbe =
    | ToolAbsent
    | RefusesVersionFlag
    | ToolVersion of string

// ---- what the lock holds, by entry [D:cli-groups] --------------------------

/// a recorded source as it is shown: a URL's userinfo masked. A
/// shorthand (`test@v0.2.0`, `host/org/repo//file@ref`) has none — its
/// `@` names a ref
let shownSource (source: string) : string =
    if Http.schemed source then
        Http.redactUrl source
    else
        source

/// record what an entry was asked for, after the add that wrote it —
/// without a URL's userinfo, as the entry's own URL [D:lock-no-userinfo]
let recordSource (weirDir: string) (kind: string) (name: string) (source: string) : unit =
    let source = Http.stripUserinfo source

    AtomicFile.withWeirDirLock weirDir (fun () ->
        readLock weirDir
        |> Result.map (fun entries ->
            entries
            |> List.map (fun e ->
                if e.Kind = kind && e.Name = name then
                    { e with Source = Some source }
                else
                    e)
            |> writeLock weirDir))
    |> ignore

let private libLeafUrl =
    Text.RegularExpressions.Regex(
        @"^https://raw\.githubusercontent\.com/weir-shell/lib/[0-9a-f]{40}/modules/([A-Za-z][A-Za-z0-9_]*)\.weir$"
    )

let private libRootUrl =
    Text.RegularExpressions.Regex(@"^https://raw\.githubusercontent\.com/weir-shell/lib/[0-9a-f]{40}/modules/$")

/// what `update` resolves again: the recorded source, or for an entry
/// from before the field a library module's own name, which tracks its
/// latest release as a bare add does
let sourceOf (e: LockEntry) : string option =
    match e.Source, e.Closure with
    | Some s, _ -> Some s
    | None, _ when e.Kind <> "module" -> None
    | None, None ->
        let m = libLeafUrl.Match e.Url
        if m.Success then Some m.Groups[1].Value else None
    | None, Some c when
        libRootUrl.IsMatch e.Url
        && c.Entry.EndsWith ".weir"
        && not (c.Entry.Contains '/')
        ->
        Some(c.Entry.Substring(0, c.Entry.Length - 5))
    | None, Some _ -> None

let private commitIn = Text.RegularExpressions.Regex(@"/([0-9a-f]{40})/")

/// where an entry stands: a module's commit, a signature's recorded
/// version, a schema's content hash — each shortened
let standingOf (e: LockEntry) : string =
    match e.Kind, e.Version with
    | "sig", Some v -> (v.Split('\n')[0]).Trim()
    | _ ->
        match e.Closure |> Option.bind (fun c -> c.Commit) with
        | Some c when c.Length >= 7 -> c.Substring(0, 7)
        | _ ->
            let m = commitIn.Match e.Url

            if m.Success then
                m.Groups[1].Value.Substring(0, 7)
            else
                e.Sha256.Substring(0, 12) + "…"

/// the lock's entries of one kind (None: every kind) as aligned rows:
/// kind, name, where it stands, what it was asked for
let listRows (kind: string option) (entries: LockEntry list) : string list =
    let rows =
        entries
        |> List.filter (fun e -> kind |> Option.forall ((=) e.Kind))
        |> List.sortBy (fun e -> e.Kind, e.Name)
        |> List.map (fun e ->
            let from =
                match sourceOf e with
                | Some s -> shownSource s
                | None when e.Kind = "sig" -> e.Url
                | None -> Http.redactUrl e.Url

            [ e.Kind; e.Name; standingOf e; from ])

    let width i =
        rows |> List.fold (fun w (r: string list) -> max w r[i].Length) 0

    let ws = [ width 0; width 1; width 2 ]

    rows
    |> List.map (fun r -> $"{r[0].PadRight ws[0]}  {r[1].PadRight ws[1]}  {r[2].PadRight ws[2]}  {r[3]}".TrimEnd())

/// drop an entry and the files it vendored, each through its confined
/// destination [D:lockfile-confinement]
let removeEntry (weirDir: string) (kind: string) (name: string) : Result<string, string> =
    AtomicFile.withWeirDirLock weirDir (fun () ->
        readLock weirDir
        |> Result.bind (fun entries ->
            match entries |> List.tryFind (fun e -> e.Kind = kind && e.Name = name) with
            | None ->
                let have =
                    entries |> List.filter (fun e -> e.Kind = kind) |> List.map (fun e -> e.Name)

                Error $"no {kind} '{Weir.Types.quoteData name}' in the lock{Weir.Types.didYouMean name have}"
            | Some e ->
                let gone =
                    match e.Closure with
                    | Some _ ->
                        removeClosureFiles weirDir e Set.empty
                        Ok()
                    | None ->
                        entryDest weirDir e
                        |> Result.bind (fun dest ->
                            try
                                if File.Exists dest then
                                    File.Delete dest

                                Ok()
                            with ex ->
                                Error $"cannot remove '{Weir.Types.quoteData dest}': {ioReason ex}")

                gone
                |> Result.bind (fun () ->
                    entries
                    |> List.filter (fun x -> not (x.Kind = kind && x.Name = name))
                    |> tryWriteLock weirDir)
                |> Result.map (fun () -> $"removed {kind} {name}")))

/// probe output is parsed, so terminal escapes are noise — a colored
/// help banner fails an all-caps test (ToUpper turns the CSI final
/// byte `m` into `M`), and a colored version would store escapes in
/// the sig [D:sig-version-probe]
let stripAnsi (text: string) : string =
    Text.RegularExpressions.Regex.Replace(text, "\x1b\\[[0-9;?]*[A-Za-z]", "")

/// a version line's identity [D:sig-version-identity]: whitespace collapsed,
/// and a trailing library list dropped (curl's `libcurl/8.18.0
/// OpenSSL/3.5.5 zlib/1.3.1 …` — three or more `name/version` words in a
/// row) — a library bump is the environment, not the tool. Idempotent,
/// so verify compares a recorded identity of either vintage through it.
let versionIdentity (line: string) : string =
    let words =
        Text.RegularExpressions.Regex.Replace(line.Trim(), "\\s+", " ").Split ' '

    let lib (w: string) =
        Text.RegularExpressions.Regex.IsMatch(w, "^[A-Za-z][\\w.+-]*/v?[0-9]")

    let cut =
        [ 1 .. words.Length - 3 ]
        |> List.tryFind (fun i -> lib words[i] && lib words[i + 1] && lib words[i + 2])

    match cut with
    | Some i -> String.Join(" ", words[.. i - 1])
    | None -> String.Join(" ", words)

/// one bounded probe's outcome [D:sig-probe-bounds]: the exit code (None
/// when the time bound killed it), the two streams as read, and whether a
/// stream passed the byte bound (the rest was never read)
type ProbeOutput = {
    Exit: int option
    Out: string
    Err: string
    Cut: bool
}

/// a probe that needs this long is a hang, not a slow tool
let probeTimeoutMs = 15000

/// per stream: a help page larger than this is cut, the head kept
let probeMaxBytes = 4 * 1024 * 1024

/// after the tool exits, its pipes get this long to drain — a daemon it
/// left holding stdout never closes them
let probeGraceMs = 1000

// what a probe holds while it runs [D:sig-probe-bounds]: its process group
// (or, on the managed path, its Process) and the temp dirs generation
// made. The probe's own group never sees the terminal's ^C, so a signal
// to weir kills each group and removes the dirs, then dies by the signal
// (the runtime's default action: the handler does not cancel). A probe
// that starts once the signal arrived is killed at its start.
module ProbeGuard =
    [<DllImport("libc", SetLastError = true, EntryPoint = "kill")>]
    extern int private sysKill(int pid, int signal)

    let private groups = Collections.Concurrent.ConcurrentDictionary<int, unit>()

    let private procs =
        Collections.Concurrent.ConcurrentDictionary<Diagnostics.Process, unit>()

    let private paths = Collections.Concurrent.ConcurrentDictionary<string, unit>()
    let mutable private stopping = 0
    let mutable private installed = 0
    let mutable private roots: obj list = []

    let private killGroup (pgid: int) =
        try
            sysKill (-pgid, 9) |> ignore
        with _ ->
            ()

    let private killProc (p: Diagnostics.Process) =
        try
            p.Kill true
        with _ ->
            ()

    let private sweep () =
        Threading.Volatile.Write(&stopping, 1)

        for kv in groups do
            killGroup kv.Key

        for kv in procs do
            killProc kv.Key

        for kv in paths do
            try
                if Directory.Exists kv.Key then
                    Directory.Delete(kv.Key, true)
                elif File.Exists kv.Key then
                    File.Delete kv.Key
            with _ ->
                ()

    /// the signal hook, once per process (POSIX only: Windows delivers
    /// Ctrl+C to the console's whole group, the probe included)
    let install () =
        if
            not (OperatingSystem.IsWindows())
            && Threading.Interlocked.Exchange(&installed, 1) = 0
        then
            for s in
                [
                    PosixSignal.SIGINT
                    PosixSignal.SIGTERM
                    PosixSignal.SIGHUP
                    PosixSignal.SIGQUIT
                ] do
                try
                    roots <- (PosixSignalRegistration.Create(s, (fun _ -> sweep ())) :> obj) :: roots
                with _ ->
                    ()

    let stoppingNow () = Threading.Volatile.Read &stopping = 1

    let trackGroup (pgid: int) =
        groups[pgid] <- ()

        if stoppingNow () then
            killGroup pgid

    let untrackGroup (pgid: int) = groups.TryRemove pgid |> ignore

    let trackProc (p: Diagnostics.Process) =
        procs[p] <- ()

        if stoppingNow () then
            killProc p

    let untrackProc (p: Diagnostics.Process) = procs.TryRemove p |> ignore

    /// a temp dir or file generation made: removed if a signal ends weir
    let trackPath (path: string) = paths[path] <- ()

    let untrackPath (path: string) = paths.TryRemove path |> ignore

// the probe's own process group [D:sig-probe-bounds]: .NET cannot start a
// child in a new group, so on Linux the probe is a posix_spawn with
// POSIX_SPAWN_SETPGROUP, read through poll — every bound (time, the
// drain after exit, bytes) ends in one kill of the group. A daemon that
// left the group (setsid) is out of reach; the bounded read still ends.
module private ProbeSpawn =
    [<DllImport("libc", SetLastError = true)>]
    extern int pipe2(int[] fds, int flags)

    [<DllImport("libc", SetLastError = true)>]
    extern int close(int fd)

    [<DllImport("libc", SetLastError = true)>]
    extern nativeint read(int fd, byte[] buf, unativeint count)

    [<DllImport("libc", SetLastError = true)>]
    // struct pollfd as bytes ({ int fd; short events; short revents }): a
    // byte array is pinned, so the kernel's revents are seen
    extern int poll(byte[] fds, unativeint nfds, int timeout)

    [<DllImport("libc", SetLastError = true)>]
    extern int kill(int pid, int signal)

    [<DllImport("libc", SetLastError = true)>]
    extern int waitpid(int pid, int& status, int options)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_init(nativeint fa)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_destroy(nativeint fa)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_adddup2(nativeint fa, int fd, int newfd)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_addopen(nativeint fa, int fd, string path, int oflag, int mode)

    [<DllImport("libc")>]
    extern int posix_spawn_file_actions_addchdir_np(nativeint fa, string path)

    [<DllImport("libc")>]
    extern int posix_spawnattr_init(nativeint attr)

    [<DllImport("libc")>]
    extern int posix_spawnattr_destroy(nativeint attr)

    [<DllImport("libc")>]
    extern int posix_spawnattr_setflags(nativeint attr, int16 flags)

    [<DllImport("libc")>]
    extern int posix_spawnattr_setpgroup(nativeint attr, int pgroup)

    [<DllImport("libc")>]
    extern int posix_spawnattr_setsigdefault(nativeint attr, byte[] set)

    [<DllImport("libc")>]
    extern int posix_spawnattr_setsigmask(nativeint attr, byte[] set)

    [<DllImport("libc")>]
    extern int sigemptyset(byte[] set)

    [<DllImport("libc")>]
    extern int sigaddset(byte[] set, int signo)

    [<DllImport("libc")>]
    extern int posix_spawn(int& pid, string path, nativeint fa, nativeint attr, string[] argv, string[] envp)

    let private O_CLOEXEC = 0x80000
    let private POSIX_SPAWN_SETPGROUP = 0x02s
    let private POSIX_SPAWN_SETSIGDEF = 0x04s
    let private POSIX_SPAWN_SETSIGMASK = 0x08s
    let private SIGKILL = 9
    let private SIGSTOP = 19
    let private WNOHANG = 1
    let private POLLIN = 0x001s

    let private decode (status: int) =
        if status &&& 0x7f = 0 then
            (status >>> 8) &&& 0xff
        else
            128 + (status &&& 0x7f)

    // a bare name searches PATH as the environment states it (the C
    // environ can lag .NET's)
    let private locate (prog: string) : string option =
        if prog.Contains '/' then
            Some prog
        else
            (Environment.GetEnvironmentVariable "PATH"
             |> Option.ofObj
             |> Option.defaultValue "")
                .Split(':', StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun d -> Path.Combine(d, prog))
            |> Array.tryFind (fun p ->
                File.Exists p
                && (File.GetUnixFileMode p
                    &&& (UnixFileMode.UserExecute
                         ||| UnixFileMode.GroupExecute
                         ||| UnixFileMode.OtherExecute))
                   <> enum 0)

    /// None: the spawn failed (absent tool); raises EntryPointNotFound on
    /// a libc without addchdir_np, for the caller's managed fallback
    let run (prog: string) (args: string list) (cwd: string) : ProbeOutput option =
        match locate prog with
        | None -> None
        | Some path ->
            let outP = Array.zeroCreate<int> 2
            let errP = Array.zeroCreate<int> 2

            if pipe2 (outP, O_CLOEXEC) <> 0 then
                None
            elif pipe2 (errP, O_CLOEXEC) <> 0 then
                close outP[0] |> ignore
                close outP[1] |> ignore
                None
            else
                let fa = Marshal.AllocHGlobal 1024
                let attr = Marshal.AllocHGlobal 1024
                let mutable pid = 0

                // the read ends close here on a failed spawn, the
                // write ends always (the child holds its own)
                let spawned =
                    try
                        try
                            posix_spawn_file_actions_init fa |> ignore
                            posix_spawnattr_init attr |> ignore

                            try
                                posix_spawn_file_actions_addopen (fa, 0, "/dev/null", 0, 0) |> ignore
                                posix_spawn_file_actions_adddup2 (fa, outP[1], 1) |> ignore
                                posix_spawn_file_actions_adddup2 (fa, errP[1], 2) |> ignore

                                if posix_spawn_file_actions_addchdir_np (fa, cwd) <> 0 then
                                    failwith "addchdir"

                                // the dispositions a command expects: .NET
                                // ignores SIGPIPE, and an ignored signal
                                // survives exec — a flood must die on its pipe
                                let all = Array.zeroCreate<byte> 128
                                sigemptyset all |> ignore

                                for s in 1..31 do
                                    if s <> SIGKILL && s <> SIGSTOP then
                                        sigaddset (all, s) |> ignore

                                let none = Array.zeroCreate<byte> 128
                                sigemptyset none |> ignore
                                posix_spawnattr_setsigdefault (attr, all) |> ignore
                                posix_spawnattr_setsigmask (attr, none) |> ignore
                                posix_spawnattr_setpgroup (attr, 0) |> ignore

                                posix_spawnattr_setflags (
                                    attr,
                                    POSIX_SPAWN_SETPGROUP ||| POSIX_SPAWN_SETSIGDEF ||| POSIX_SPAWN_SETSIGMASK
                                )
                                |> ignore

                                let argv = Array.append (Array.ofList (path :: args)) [| null |]

                                let envp = [|
                                    for e in
                                        Environment.GetEnvironmentVariables() |> Seq.cast<Collections.DictionaryEntry> do
                                        yield $"{e.Key}={e.Value}"
                                    yield null
                                |]

                                posix_spawn (&pid, path, fa, attr, argv, envp) = 0
                            finally
                                posix_spawn_file_actions_destroy fa |> ignore
                                posix_spawnattr_destroy attr |> ignore
                        finally
                            Marshal.FreeHGlobal fa
                            Marshal.FreeHGlobal attr
                            close outP[1] |> ignore
                            close errP[1] |> ignore
                    with _ ->
                        close outP[0] |> ignore
                        close errP[0] |> ignore
                        reraise ()

                if not spawned then
                    close outP[0] |> ignore
                    close errP[0] |> ignore
                    None
                else
                    ProbeGuard.trackGroup pid
                    let bufs = [| new MemoryStream(); new MemoryStream() |]
                    let fds = [| outP[0]; errP[0] |]
                    let isOpen = [| true; true |]
                    let chunk = Array.zeroCreate<byte> 65536
                    let clock = Diagnostics.Stopwatch.StartNew()
                    let mutable exitCode: int option = None
                    let mutable exitedAt = 0L
                    let mutable killed = false
                    let mutable cut = false
                    let mutable timedOut = false

                    let killGroup () =
                        if not killed then
                            killed <- true
                            kill (-pid, SIGKILL) |> ignore

                    let reap (options: int) =
                        if exitCode.IsNone then
                            let mutable status = 0

                            if waitpid (pid, &status, options) = pid then
                                exitCode <- Some(decode status)
                                exitedAt <- clock.ElapsedMilliseconds

                    try
                        let mutable go = true

                        while go do
                            let live = [
                                for i in 0..1 do
                                    if isOpen[i] then
                                        yield i
                            ]

                            if not live.IsEmpty then
                                let pfds = Array.zeroCreate<byte>(8 * live.Length)

                                live
                                |> List.iteri (fun k i ->
                                    Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
                                        System.Span<byte>(pfds, 8 * k, 4),
                                        fds[i]
                                    )

                                    Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(
                                        System.Span<byte>(pfds, 8 * k + 4, 2),
                                        POLLIN
                                    ))

                                if poll (pfds, unativeint live.Length, 10) > 0 then
                                    for k in 0 .. live.Length - 1 do
                                        if
                                            Buffers.Binary.BinaryPrimitives.ReadInt16LittleEndian(
                                                ReadOnlySpan(pfds, 8 * k + 6, 2)
                                            )
                                            <> 0s
                                        then
                                            let i = live[k]
                                            let n = int (read (fds[i], chunk, unativeint chunk.Length))

                                            if n <= 0 then
                                                isOpen[i] <- false
                                            elif bufs[i].Length + int64 n > int64 probeMaxBytes then
                                                bufs[i].Write(chunk, 0, probeMaxBytes - int bufs[i].Length)
                                                cut <- true
                                                isOpen[i] <- false
                                            else
                                                bufs[i].Write(chunk, 0, n)
                            else
                                Threading.Thread.Sleep 5

                            reap WNOHANG

                            if cut then
                                killGroup ()
                                go <- false
                            elif exitCode.IsSome && not isOpen[0] && not isOpen[1] then
                                go <- false
                            elif exitCode.IsSome && clock.ElapsedMilliseconds - exitedAt > int64 probeGraceMs then
                                // a daemon holds the pipes: its output so far
                                // is the answer
                                killGroup ()
                                go <- false
                            elif clock.ElapsedMilliseconds > int64 probeTimeoutMs then
                                timedOut <- true
                                killGroup ()
                                go <- false

                        // the tool's own group goes with it (a backgrounded
                        // child still writing, a sleep it started)
                        killGroup ()

                        while exitCode.IsNone && clock.ElapsedMilliseconds < int64 (probeTimeoutMs + 2000) do
                            reap WNOHANG

                            if exitCode.IsNone then
                                Threading.Thread.Sleep 5

                        let text (b: MemoryStream) =
                            Text.Encoding.UTF8.GetString(b.GetBuffer(), 0, int b.Length)

                        Some {
                            Exit =
                                (if timedOut then
                                     None
                                 else
                                     exitCode |> Option.orElse (Some 137))
                            Out = text bufs[0]
                            Err = text bufs[1]
                            Cut = cut
                        }
                    finally
                        ProbeGuard.untrackGroup pid
                        close fds[0] |> ignore
                        close fds[1] |> ignore

// a spawn weir makes on its own [D:spawn-path-only]: rooted PATH entries,
// runnable files — never the shell's rule, where a relative entry or the
// working directory can name a repository's file
let private ownSpawn: PathLookup.Rule = { Anchor = None; Executable = true }

let private toolExts () : string list =
    PathLookup.extsOf (Environment.GetEnvironmentVariable "PATHEXT" |> Option.ofObj)

/// a tool's file at a path: the path itself, or on Windows under a
/// PATHEXT extension; executable on Unix
let private toolFile (path: string) : string option =
    PathLookup.fileOrExt ownSpawn (toolExts ()) path

/// a bare tool name as the file PATH provides [D:spawn-path-only]: .NET's
/// Process looks a bare name up in the working directory before PATH, so a
/// spawn weir makes on its own never hands it one. Rooted PATH entries
/// only; a name with a separator (or a drive) is not a tool name
let locateTool (prog: string) : string option =
    if
        prog = ""
        || prog = "."
        || prog = ".."
        || prog.Contains '\000'
        || Path.GetFileName prog <> prog
        || (OperatingSystem.IsWindows() && prog.Contains ':')
    then
        None
    else
        PathLookup.find
            ownSpawn
            (toolExts ())
            (PathLookup.dirsOf (
                Environment.GetEnvironmentVariable "PATH"
                |> Option.ofObj
                |> Option.defaultValue ""
            ))
            prog

// elsewhere (macOS, Windows, a libc without addchdir_np): .NET's Process,
// the same bounds, the tree kill in place of the group's
let private runProbeManaged (prog: string) (args: string list) (cwd: string) : ProbeOutput option =
    try
        let prog =
            if Path.GetFileName prog <> prog then
                prog
            else
                match locateTool prog with
                | Some p -> p
                | None -> raise (FileNotFoundException prog)

        let psi = Diagnostics.ProcessStartInfo(prog)

        for a in args do
            psi.ArgumentList.Add a

        psi.RedirectStandardOutput <- true
        psi.RedirectStandardError <- true
        psi.RedirectStandardInput <- true
        psi.UseShellExecute <- false
        psi.WorkingDirectory <- cwd
        use p = Diagnostics.Process.Start psi
        ProbeGuard.trackProc p
        p.StandardInput.Close()
        let mutable cut = false

        let kill () =
            try
                p.Kill true
            with _ ->
                ()

        let pump (b: MemoryStream) (s: Stream) =
            Threading.Tasks.Task.Run(fun () ->
                let chunk = Array.zeroCreate<byte> 65536
                let mutable go = true

                while go do
                    let n =
                        try
                            s.Read(chunk, 0, chunk.Length)
                        with _ ->
                            0

                    if n <= 0 then
                        go <- false
                    elif b.Length + int64 n > int64 probeMaxBytes then
                        lock b (fun () -> b.Write(chunk, 0, probeMaxBytes - int b.Length))
                        cut <- true
                        kill ()
                        go <- false
                    else
                        lock b (fun () -> b.Write(chunk, 0, n)))

        let outB = new MemoryStream()
        let errB = new MemoryStream()
        let outT = pump outB p.StandardOutput.BaseStream
        let errT = pump errB p.StandardError.BaseStream
        let exited = p.WaitForExit probeTimeoutMs

        if not exited then
            kill ()

        // a daemon holding the pipes: what was read in the drain is the
        // answer
        Threading.Tasks.Task.WaitAll([| outT; errT |], probeGraceMs) |> ignore

        let get (b: MemoryStream) =
            lock b (fun () -> Text.Encoding.UTF8.GetString(b.GetBuffer(), 0, int b.Length))

        ProbeGuard.untrackProc p

        Some {
            Exit = (if exited then Some p.ExitCode else None)
            Out = get outB
            Err = get errB
            Cut = cut
        }
    with _ ->
        None

let mutable private nativeProbe = OperatingSystem.IsLinux()

/// run `<prog> <args>` as a probe [D:sig-probe-bounds]: stdin empty, the
/// cwd `cwd` or a fresh temp dir (removed after), bounded in time
/// (probeTimeoutMs, then probeGraceMs to drain after the exit) and bytes
/// (probeMaxBytes per stream), the probe's process group killed at any
/// bound. None: it did not start
let runProbe (prog: string) (args: string list) (cwd: string option) : ProbeOutput option =
    ProbeGuard.install ()

    let dir =
        match cwd with
        | Some d -> d
        | None ->
            let d = Path.Combine(Path.GetTempPath(), $"weir-sigprobe-{Guid.NewGuid():N}")
            ProbeGuard.trackPath d
            Directory.CreateDirectory d |> ignore
            d

    try
        let viaManaged () = runProbeManaged prog args dir

        // a signal already arrived: weir is dying, nothing more starts
        if ProbeGuard.stoppingNow () then
            None
        elif nativeProbe then
            try
                ProbeSpawn.run prog args dir
            with
            | :? EntryPointNotFoundException
            | :? DllNotFoundException ->
                nativeProbe <- false
                viaManaged ()
            | Failure "addchdir" -> viaManaged ()
        else
            viaManaged ()
    finally
        if cwd.IsNone then
            try
                Directory.Delete(dir, true)
            with _ ->
                ()

            ProbeGuard.untrackPath dir

/// one probe rung: spawn `<tool> <arg>` and read the exit code.
/// stdin is null and the cwd a fresh temp dir — probing the bare
/// `version` word must not hang a stdin-reader (`grep version`) or
/// serve a local VERSION file as the identity (`cat version`)
/// [D:sig-version-probe]
let private probeRung (resolve: string -> string) (tool: string) (arg: string) : VersionProbe =
    match
        (try
            runProbe (resolve tool) [ arg ] None
         with _ ->
             None)
    with
    | None -> ToolAbsent
    // a version probe that needs a minute is a hang, not a slow tool —
    // killed, no identity
    | Some { Exit = None } -> RefusesVersionFlag
    | Some r when r.Exit <> Some 0 && not r.Cut -> RefusesVersionFlag
    | Some r ->
        match stripAnsi (if r.Out.Trim() <> "" then r.Out else r.Err) with
        | blank when blank.Trim() = "" -> RefusesVersionFlag
        | text ->
            // the identity is the first line, whitespace-collapsed
            // [D:sig-version-probe]: az's --version is a whole
            // environment report — machine paths, dependency lists,
            // even a volatile update marker; the headline is the
            // version, the rest is environment
            let firstLine =
                text.Split '\n'
                |> Array.tryFind (fun l -> l.Trim() <> "")
                |> Option.defaultValue text

            ToolVersion(versionIdentity firstLine)

/// the ladder — `--version`, then the `version` subcommand (jira,
/// kubectl, terraform, go, gh). Two rungs only, both stated: the
/// single-dash spellings are excluded by ruling (`-v` is verbose on
/// half the world, and `ls -v` exits 0 with a listing as the
/// "identity"). Fenced to the two commands allowed to ask the
/// environment (`weir lock verify`, `weir sig add`); check/completion
/// never call this [D:command-signatures]
/// `resolve` is the spawn-side PATHEXT resolution (Proc.resolveProg —
/// this module compiles before it): CreateProcess appends only .exe,
/// so a .bat tool needs its real file handed over [D:windows-s2]
let probeToolVersion (resolve: string -> string) (tool: string) : VersionProbe =
    match probeRung resolve tool "--version" with
    | RefusesVersionFlag -> probeRung resolve tool "version"
    | answer -> answer

/// the rungs separately, for the add side's gated ladder
/// [D:sig-version-probe]: a flag probe is safe on any tool; a bare
/// word is not (`code completion fish` opened VS Code on two files) —
/// the add side runs the word rung only when the tool's help
/// advertises a `version` subcommand. verify keeps the full ladder:
/// it only probes tools with a recorded version, i.e. tools that
/// answered a rung at add time.
let probeVersionFlag (resolve: string -> string) (tool: string) : VersionProbe = probeRung resolve tool "--version"

let probeVersionWord (resolve: string -> string) (tool: string) : VersionProbe = probeRung resolve tool "version"

/// `weir lock verify`, two arms: the hash arm, and the signature arm —
/// tool `--version` against the recorded identity
/// [D:command-signatures].
type VerifyFinding =
    | Absent of LockEntry
    | Modified of LockEntry * actual: string
    // the signature arm [D:command-signatures]: the tool's --version
    // no longer matches the recorded identity, or the tool is missing
    // (an environment mismatch — verify is the command allowed to ask
    // the environment)
    | VersionMismatch of LockEntry * actual: string
    | ToolMissing of LockEntry

let verify (weirDir: string) (probePaths: bool) : Result<string list * VerifyFinding list, string> =
    readLock weirDir
    |> Result.map (fun entries ->
        let lines = ResizeArray<string>()
        let findings = ResizeArray<VerifyFinding>()

        // one probe per tool however many entries name it, and only of the
        // file PATH provides [D:spawn-path-only] — or, asked for, of the file
        // a path-form name is from the project root [D:verify-probe-paths]
        let probes = Collections.Generic.Dictionary<string, VersionProbe>()

        let pathForm (name: string) = name.IndexOfAny [| '/'; '\\' |] >= 0

        let located (name: string) : string option =
            if not (pathForm name) then
                locateTool name
            else
                try
                    toolFile (Path.GetFullPath(name, Path.GetDirectoryName(Path.GetFullPath weirDir)))
                with _ ->
                    None

        let probe (name: string) : VersionProbe =
            match probes.TryGetValue name with
            | true, r -> r
            | _ ->
                let r =
                    match located name with
                    | Some abs -> probeToolVersion (fun _ -> abs) name
                    | None -> ToolAbsent

                probes[name] <- r
                r

        for e in entries do
            match e.Closure with
            | Some c ->
                // every file of a closure, each against its own lock line
                // [D:add-module-closure]
                let before = findings.Count

                for rel, sha in c.Files do
                    match closureFileDest weirDir e rel with
                    | Error refusal ->
                        findings.Add(Modified(e, "escapes .weir/"))
                        lines.Add refusal
                    | Ok dest when not (File.Exists dest) ->
                        findings.Add(Absent e)
                        lines.Add $"{e.Kind} {e.Name}: {rel} ABSENT — run `weir lock restore`"
                    | Ok dest ->
                        let actual = artifactSha dest

                        if actual <> sha then
                            findings.Add(Modified(e, actual))

                            lines.Add
                                $"{e.Kind} {e.Name}: {rel} MODIFIED — sha256 {actual.Substring(0, 12)}…, lock records {sha.Substring(0, 12)}…"

                if findings.Count = before then
                    lines.Add $"{e.Kind} {e.Name}: ok ({List.length c.Files} files)"
            | None ->
                // confine per entry [D:lockfile-confinement]: verify must not
                // read outside .weir/ either — a hostile path is a Modified-class
                // finding naming the escape, never a read of the escaped file
                match entryDest weirDir e with
                | Error refusal ->
                    findings.Add(Modified(e, "escapes .weir/"))
                    lines.Add $"{refusal}"
                | Ok dest ->

                    match e.Kind with
                    // the hash arm: vendored artifacts verify by content
                    | _ when not (File.Exists dest) ->
                        findings.Add(Absent e)
                        // a sig is generated, never fetched: restore cannot bring it back
                        if e.Kind = "sig" then
                            lines.Add $"{e.Kind} {e.Name}: ABSENT — regenerate it: weir sig add {shellWord e.Name}"
                        else
                            lines.Add $"{e.Kind} {e.Name}: ABSENT — run `weir lock restore`"
                    | _ ->
                        let actual = artifactSha dest

                        if actual <> e.Sha256 then
                            findings.Add(Modified(e, actual))

                            lines.Add
                                $"{e.Kind} {e.Name}: MODIFIED — sha256 {actual.Substring(0, 12)}…, lock records {e.Sha256.Substring(0, 12)}…"
                        else
                            // the version arm — sig entries compare the tool's
                            // verbatim --version against the recorded identity;
                            // exact match, no tolerance [D:command-signatures]
                            match e.Version with
                            // a path-form name is a file the lock chose: verify
                            // spawns only a tool PATH provides [D:verify-probe-path-only]
                            | Some _ when e.Kind <> "sig" || (pathForm e.Name && not probePaths) ->
                                lines.Add
                                    $"{e.Kind} {e.Name}: ok (hash; version not probed — verify runs no file a lock names by path; --probe-paths does)"
                            | Some recorded ->
                                match probe e.Name with
                                | ToolAbsent ->
                                    findings.Add(ToolMissing e)

                                    let where =
                                        if pathForm e.Name then
                                            "is no executable file from the project root"
                                        else
                                            "is not on PATH"

                                    lines.Add
                                        $"{e.Kind} {e.Name}: TOOL MISSING — '{e.Name}' {where} (the signature records: {recorded})"
                                | RefusesVersionFlag ->
                                    findings.Add(
                                        VersionMismatch(e, "(the tool no longer answers --version or version)")
                                    )

                                    lines.Add
                                        $"{e.Kind} {e.Name}: VERSION MISMATCH — the installed tool answers neither --version nor version, the signature records '{recorded.Trim()}' — regenerate: weir sig add {shellWord e.Name}"
                                | ToolVersion actual when versionIdentity actual <> versionIdentity recorded ->
                                    findings.Add(VersionMismatch(e, actual))

                                    lines.Add
                                        $"{e.Kind} {e.Name}: VERSION MISMATCH — installed says '{actual.Trim()}', the signature records '{recorded.Trim()}' — regenerate: weir sig add {shellWord e.Name}"
                                | ToolVersion _ -> lines.Add $"{e.Kind} {e.Name}: ok (hash + version)"
                            | None -> lines.Add $"{e.Kind} {e.Name}: ok"

        List.ofSeq lines, List.ofSeq findings)

// ---- validation against a district template [D:yaml-schemas] ---------------
//
// Structural validation always (unknown fields, missing required
// fields, misplaced nesting); value validation where types permit
// (a splice checks by its weir type; enum/pattern constraints on
// splices do not check). `for`-generated entries and key splices
// relax the unknown/required checks for the map they touch — dynamic
// keys may supply what the checker cannot see. All stated in docs.

let private didYouMean (k: string) (props: (string * Schema) list) =
    props
    |> List.map (fun (p, _) -> p, editDistance k p)
    |> List.filter (fun (_, d) -> k.Length > 3 && d <= 2)
    |> List.sortBy snd
    |> function
        | (best, _) :: _ -> $" — did you mean '{quoteData best}'?"
        | [] -> ""

/// the scalar kind a weir type guarantees, or None when the type
/// cannot speak (DNodes, unresolved template parameters)
let rec private tyKind (t: Ty) : string option =
    match t with
    | TStr -> Some "string"
    | TInt -> Some "integer"
    | TFloat -> Some "number"
    | TBool -> Some "boolean"
    | TNamed("Option", [ inner ]) -> tyKind inner
    | _ -> None

let private kindOk (kinds: Set<string>) (got: string) =
    kinds.Contains got
    || (got = "integer" && kinds.Contains "number")
    || (got = "null" && kinds.Contains "null")

let private kindsText (kinds: Set<string>) = String.Join("/", Set.toList kinds)

let private literalKind (raw: string) (quoted: bool) =
    if quoted then
        "string"
    elif raw = "" then
        "null"
    elif raw = "true" || raw = "false" then
        "boolean"
    else
        match Int64.TryParse raw with
        | true, _ -> "integer"
        | _ ->
            match parseFloat raw with
            | Ok _ -> "number"
            | Error _ -> "string"

// paths are always in the message (ruling: a few characters buys a
// self-contained CI log — the span still carries editor identity).
// The root renders without a suffix so shallow messages stay terse.
let private atPath (p: string) =
    if p = "" then "" else $" at {quoteData p}"

let private fieldName (p: string) =
    if p = "" then "this value" else $"field {quoteData p}"

// enum rendering: a single allowed value states it plainly (k8s `kind`
// is a one-element enum — the common case); longer lists cap at 6 with
// an honest remainder count, never a decorative ellipsis
let private enumText (values: string list) =
    match values with
    | [ one ] -> $"'{quoteData one}'"
    | vs when List.length vs <= 6 -> "one of " + String.Join(", ", vs |> List.map quoteData)
    | vs ->
        let shown = vs |> List.truncate 6 |> List.map quoteData |> String.concat ", "
        $"one of {shown} (+{List.length vs - 6} more)"

let private tplShape (tpl: Check.TypedYamlTpl) : (Span * string) option =
    match tpl with
    | Check.TYtScalar(_, _, span)
    | Check.TYtBlock(_, span) -> Some(span, "a scalar")
    | Check.TYtMap(_, span) -> Some(span, "a mapping")
    | Check.TYtSeq(_, span) -> Some(span, "a sequence")
    | Check.TYtSplice _
    | Check.TYtDrop _ -> None

let rec validateTpl
    (name: string)
    (defs: Map<string, Schema>)
    (path: string)
    (schema: Schema)
    (tpl: Check.TypedYamlTpl)
    : (Span * string) list =
    validateTplAt (Collections.Generic.HashSet<string>()) name defs path schema tpl

// `entered`: the definitions already applied to this template node
// [D:schema-ref-depth]. The template drives the walk downward, but a
// `$ref` with shape siblings, an `allOf` and a nullable all stay on the
// node they are at: without the set a `$ref` that reaches itself through
// its siblings never ended, and a chain of them doubled per level. A
// definition met again at the same node has nothing new to say
and private validateTplAt
    (entered: Collections.Generic.HashSet<string>)
    (name: string)
    (defs: Map<string, Schema>)
    (path: string)
    (schema: Schema)
    (tpl: Check.TypedYamlTpl)
    : (Span * string) list =
    let child k = if path = "" then k else path + "." + k

    let mismatch (expects: string) (tpl: Check.TypedYamlTpl) : (Span * string) list =
        tplShape tpl
        |> Option.map (fun (span, got) ->
            span, $"schema {quoteData name}: {fieldName path} expects {expects}, got {got}")
        |> Option.toList

    match schema, tpl with
    | SAny, _ -> []
    // unreachable: patch x schema= refuses at check [D:yaml-nodes]
    | _, Check.TYtDrop _ -> []
    | _, Check.TYtSplice te -> spliceCheck name defs path schema te
    // an in-document ref validates against its target; a pure ref cycle
    // derefs to SAny (the template drives every other recursion, so it
    // always terminates) [D:schema-types]
    | SRef _, tpl ->
        let rec follow (s: Schema) =
            match s with
            | SRef n when not (entered.Add n) -> None
            | SRef n ->
                match Map.tryFind n defs with
                | Some t -> follow t
                | None -> Some SAny
            | s -> Some s

        match follow schema with
        | Some target -> validateTplAt entered name defs path target tpl
        | None -> []
    // a general anyOf is unvalidated — a value legal under any variant
    // must not error, and the checker picks no variant (stated
    // relaxation, never a false positive) [D:schema-types]
    | SChoice _, _ -> []
    // a $ref with shape siblings: every member applies [D:schema-ref-siblings]
    | SAllOf members, tpl ->
        members
        |> List.collect (fun m -> validateTplAt entered name defs path m tpl)
        |> List.distinct
    // nullable: a null scalar passes; anything else validates the inner
    | SNullable _, Check.TYtScalar(raw, quoted, _) when literalKind raw quoted = "null" -> []
    | SNullable inner, tpl -> validateTplAt entered name defs path inner tpl
    | SIntOrStringFormat inner, tpl
    | SUint64Format inner, tpl -> validateTplAt entered name defs path inner tpl
    // the node's kind picks its alternative [D:schema-mixed-kinds]
    | SMixed(kinds, alts), tpl ->
        let pick =
            alts
            |> List.tryFind (fun alt ->
                // a oneOf alternative may be a $ref or an enum
                // [D:schema-mixed-kinds]
                match deref defs Set.empty alt, tpl with
                | (SScalar _ | SEnum _), Check.TYtScalar _
                | (SScalar _ | SEnum _), Check.TYtBlock _
                | SObject _, Check.TYtMap _
                | SArray _, Check.TYtSeq _ -> true
                | _ -> false)

        match pick, tpl with
        | Some alt, tpl -> validateTplAt entered name defs path alt tpl
        | None, tpl -> mismatch (kindsText kinds) tpl
    | SObject(props, required, additional), Check.TYtMap(entries, mspan) ->
        let hasDynamic =
            entries
            |> List.exists (function
                | Check.TYtPair(Check.TYtKeySplice _, _) -> true
                | Check.TYtForEntries _ -> true
                | _ -> false)

        let literalKeys =
            entries
            |> List.choose (function
                | Check.TYtPair(Check.TYtKeyLit(k, _), _) -> Some k
                | _ -> None)

        let rec entryErrors (es: Check.TypedYamlTplEntry list) =
            es
            |> List.collect (function
                | Check.TYtPair(Check.TYtKeyLit(k, kspan), v) ->
                    match props |> List.tryFind (fun (p, _) -> p = k) with
                    | Some(_, sub) -> validateTpl name defs (child k) sub v
                    | None ->
                        match additional with
                        | Vals s -> validateTpl name defs (child k) s v
                        | OpenProps -> []
                        | Closed -> [
                            kspan,
                            $"schema {quoteData name}: unknown field '{quoteData k}'{atPath path}{didYouMean k props}"
                          ]
                | Check.TYtPair(Check.TYtKeySplice _, v) ->
                    // a dynamic key: unknowable at check; its value still
                    // checks when the schema constrains all values
                    match additional with
                    | Vals s -> validateTpl name defs path s v
                    | _ -> []
                | Check.TYtForEntries(_, _, body) -> entryErrors body)

        let missing =
            if hasDynamic then
                [] // dynamic keys may supply the required fields
            else
                required
                |> List.filter (fun r -> not (List.contains r literalKeys))
                |> List.map (fun r ->
                    mspan, $"schema {quoteData name}: missing required field '{quoteData r}'{atPath path}")

        entryErrors entries @ missing
    | SObject _, tpl -> mismatch "a mapping" tpl
    | SArray items, Check.TYtSeq(elems, _) ->
        let rec itemErrors (es: Check.TypedYamlTplItem list) =
            es
            |> List.collect (function
                | Check.TYtItem t -> validateTpl name defs path items t
                // unreachable: patch x schema= refuses at check [D:yaml-nodes]
                | Check.TYtDropItem(t, _) -> validateTpl name defs path items t
                | Check.TYtForItems(_, _, body) -> itemErrors body)

        itemErrors elems
    | SArray _, tpl -> mismatch "a sequence" tpl
    | SScalar kinds, Check.TYtScalar(raw, quoted, span) ->
        let got = literalKind raw quoted

        if kindOk kinds got then
            []
        else
            [
                span,
                $"schema {quoteData name}: {fieldName path} expects {kindsText kinds}, got {got} ('{quoteData raw}')"
            ]
    | SScalar kinds, Check.TYtBlock(_, span) ->
        if kindOk kinds "string" then
            []
        else
            [
                span,
                $"schema {quoteData name}: {fieldName path} expects {kindsText kinds}, got a block scalar (string)"
            ]
    | SScalar _, tpl -> mismatch "a scalar" tpl
    | SEnum(values, _, _), Check.TYtScalar(raw, _, span) ->
        if List.contains raw values then
            []
        else
            [
                span, $"schema {quoteData name}: {fieldName path} expects {enumText values}, got '{quoteData raw}'"
            ]
    | SEnum(values, _, _), Check.TYtBlock(text, span) ->
        if List.contains text values then
            []
        else
            [
                span, $"schema {quoteData name}: {fieldName path} expects {enumText values}, got a block scalar"
            ]
    | SEnum _, Check.TYtMap(_, span)
    | SEnum _, Check.TYtSeq(_, span) -> [
        span, $"schema {quoteData name}: {fieldName path} expects a scalar (enum), got a collection"
      ]

and private spliceCheck
    (name: string)
    (defs: Map<string, Schema>)
    (path: string)
    (schema: Schema)
    (te: Check.TypedExpr)
    : (Span * string) list =
    // value validation where types permit: the splice's weir type is
    // all the checker can see. DNode-typed and unresolved splices skip;
    // enum constraints on splices skip (stated).
    match schema with
    | SAny
    | SEnum _ -> []
    // the ref resolves; a general anyOf skips; nullable checks the
    // inner (a splice's Option-ness already unwraps in tyKind)
    // [D:schema-types]
    | SRef _ -> spliceCheck name defs path (deref defs Set.empty schema) te
    | SChoice _ -> []
    | SAllOf members ->
        members
        |> List.collect (fun m -> spliceCheck name defs path m te)
        |> List.distinct
    | SNullable inner
    | SIntOrStringFormat inner
    | SUint64Format inner -> spliceCheck name defs path inner te
    // a seq checks against the array alternative, a scalar type against
    // the scalar one; any other splice skips [D:schema-mixed-kinds]
    | SMixed(_, alts) ->
        let alt =
            match te.Ty with
            | TSeq _ ->
                alts
                |> List.tryFind (function
                    | SArray _ -> true
                    | _ -> false)
            | t when (tyKind t).IsSome ->
                alts
                |> List.tryFind (function
                    | SScalar _ -> true
                    | _ -> false)
            | _ -> None

        match alt with
        | Some a -> spliceCheck name defs path a te
        | None -> []
    | SScalar kinds ->
        match te.Ty with
        | TSeq _ -> [
            te.Span,
            $"schema {quoteData name}: {fieldName path}: a seq splices as sequence items; it expects {kindsText kinds}"
          ]
        | t ->
            match tyKind t with
            | None -> []
            | Some got ->
                if kindOk kinds got then
                    []
                else
                    [
                        te.Span,
                        $"schema {quoteData name}: {fieldName path} expects {kindsText kinds}, but the splice is {got}"
                    ]
    | SObject _ ->
        match tyKind te.Ty with
        | Some got -> [
            te.Span, $"schema {quoteData name}: {fieldName path} expects a mapping, but the splice is {got}"
          ]
        | None -> []
    | SArray items ->
        match te.Ty with
        | TSeq elem ->
            (match items, tyKind elem with
             | SScalar kinds, Some got when not (kindOk kinds got) -> [
                 te.Span,
                 $"schema {quoteData name}: {fieldName path}: sequence items expect {kindsText kinds}, but the spliced seq's elements are {got}"
               ]
             | _ -> [])
        | t ->
            match tyKind t with
            | Some got -> [
                te.Span, $"schema {quoteData name}: {fieldName path} expects a sequence, but the splice is {got}"
              ]
            | None -> []
