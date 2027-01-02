module Weir.Repl

open System
open System.IO
open Weir.Ast
open Weir.Types

let private defaultPrompt = "weir> "

// the #session prompt [D:session-prompt]: an init-file provider (a
// string, or a unit -> string function that may run commands when
// called) replaces the default. The provider runs once per entry read
// in readInput — never per keystroke, never in a redirected session —
// and its output is held stable across repaints. Set by loadInit after
// the declarations bind, so it can call the init's own functions.
// The PromptStatus argument [D:red-prompt] [D:prompt-status-arg]:
// ok is the tint (true when the last entry ran clean), exit a bare
// command's nonzero code, duration the last entry's wall time — a
// custom prompt owns its colors, so the status arrives as data instead
// of a paint.
let mutable private promptProvider: ((bool * int option * int64) -> string) option =
    None

// the prompt in effect for the entry being read; sanitized text (SGR
// allowed), its visible width, and a same-width continuation prompt.
// Column math everywhere counts promptWidth, not String.Length — SGR
// spans are zero-width on screen [D:red-prompt].
let mutable private prompt = "weir> "
let mutable private promptWidth = 6
let mutable private promptWarned = false

/// display width of a prompt: terminal cells once escape sequences are
/// dropped — rune-aware, so CJK and emoji count their two cells and
/// combining marks count none [D:session-prompt]; the one width table
/// Str.width reads too [D:str-width]
let private visibleWidth (s: string) = CellWidth.ofString s

/// the width seam for tests [D:session-prompt] (as parseAliasLineForTest is)
let visibleWidthForTest = visibleWidth

/// provider output carries SGR color only [D:session-prompt]: OSC
/// (title, clipboard, hyperlink), DCS, and non-SGR CSI drive the
/// terminal, and the output can carry attacker-influenced bytes (a
/// directory name with an ESC in it) — so `ESC [ … m` survives, every
/// other escape family is dropped whole, and a dangling ESC never
/// reaches the paint (CWE-150). Runs before control-flattening: the
/// OSC/DCS terminators (BEL, `ESC \`) must still be present to bound
/// what gets dropped. computePrompt below: default when no provider or
/// redirected (a piped session's prompt mirror stays fixed — a provider
/// could run commands per piped line); otherwise the provider's output
/// sanitized here, a raising provider falling back to the default with
/// one note per session.
let private keepSgrOnly (s: string) =
    let rx (pat: string) =
        System.Text.RegularExpressions.Regex(pat, System.Text.RegularExpressions.RegexOptions.Singleline)

    // \G anchors each Match(s, i) at i — no scanning past the ESC
    let sgr = rx "\\G\x1b\\[[0-9;:]*m"
    let csi = rx "\\G\x1b\\[[0-9;:?]*[ -/]*[@-~]"
    let osc = rx "\\G\x1b\\].*?(\x07|\x1b\\\\)"
    let dcs = rx "\\G\x1b[PX^_].*?\x1b\\\\"

    let sb = Text.StringBuilder()
    let mutable i = 0

    while i < s.Length do
        if s.[i] = '\x1b' then
            let kept = sgr.Match(s, i)

            if kept.Success then
                sb.Append kept.Value |> ignore
                i <- i + kept.Length
            else
                let dropped =
                    [ csi; osc; dcs ]
                    |> List.tryPick (fun r ->
                        let m = r.Match(s, i)
                        if m.Success then Some m.Length else None)

                // an unparseable/unterminated sequence loses its ESC
                // alone — the rest stays as visible text, driving nothing
                i <- i + (dropped |> Option.defaultValue 1)
        else
            sb.Append s.[i] |> ignore
            i <- i + 1

    sb.ToString()

/// the sanitizer seam for tests [D:session-prompt]: escapes filtered to
/// SGR, remaining controls flattened, colors closed with a reset
let sanitizePromptForTest (raw: string) =
    let safe = keepSgrOnly raw

    let flat =
        safe
        |> String.map (fun c -> if System.Char.IsControl c && c <> '\x1b' then ' ' else c)

    if flat.Contains '\x1b' then flat + "\x1b[0m" else flat

// The prompt's status tint [D:red-prompt]: true after an entry ends in
// a printed error (parse, check, or eval), false after one executes
// clean. A reified nonzero exit (`cmd | exitCode`, `| complete`) is
// data and never reddens (the reifier family's point); directives
// clear like any succeeding entry; blank/comment no-ops leave it
// untouched (bash's own $? behavior for empty input). The tint is
// zero-width — column math everywhere counts prompt.Length.
let mutable private lastErrored = false

// did any entry of the session fail: a redirected session's exit code
let mutable private sessionErrored = false

let private markErrored () =
    lastErrored <- true
    sessionErrored <- true

// the tint's exit twin [D:prompt-status-arg]: a bare command's nonzero
// code, None for every other outcome — set and cleared wherever the
// tint is
let mutable private lastExit: int option = None

// the duration twin [D:prompt-duration]: the last entry's wall time in
// ms, from submit to the next prompt (0 before the first entry). A
// blank or comment-only entry starts no clock, so it leaves the last
// duration in place, as it leaves the tint
let mutable private lastDurationMs = 0L
let mutable private entryStarted: int64 option = None

let private computePrompt () =
    match promptProvider with
    | None -> defaultPrompt
    | Some _ when Console.IsInputRedirected -> defaultPrompt
    | Some f ->
        try
            f (not lastErrored, lastExit, lastDurationMs) |> sanitizePromptForTest
        with
        | Eval.ExitRequest _ -> reraise ()
        | :? Session.Interrupted -> defaultPrompt
        | ex ->
            if not promptWarned then
                promptWarned <- true

                Console.Error.WriteLine
                    $"prompt: {ex.Message} — using the default prompt (later prompt errors stay quiet)"

            defaultPrompt

// The kill-ring [D:repl-killring]: the last text a kill verb removed
// (Ctrl+U/Ctrl+K/Ctrl+W), or the buffer last abandoned
// [D:repl-abandon-yank], yanked back by Ctrl+Y. Session-scoped
// (readline parity) so a kill on one line yanks into a later one. The
// last kill wins; consecutive kills do not accumulate.
let mutable private killRing = ""

// The streamed-statement latch [D:repl-it]: Some <source text> while
// the current `it` binding came from a streamed statement (the inherit
// path [D:colour-inherit] — the child wrote the terminal itself, weir
// never held the bytes, so `it` bound `()`, FSI parity). Any other
// expression/command rebinds `it` and clears the latch; a `let`, a
// `type`, a directive, or a check error leaves it (`it` is still the
// stream's unit). Read by the misuse teach: a type error on a line
// that uses the unit-bound `it` appends the capture repair with the
// command verbatim.
let mutable private lastStreamed: string option = None

// the session's live aliases, name -> (exe, prefix) [D:command-head-alias]:
// a ref like currentEnv (the loop refreshes both), read by the one
// membership below and by Tab (the head pool, and the sig lookup through
// an alias [D:sig-arg-complete]) — the alias table itself stays in State
let private currentAliases: Map<string, string * string list> ref = ref Map.empty

// the alias head lookup for the parse/completeness resolver
// [D:command-head-alias]: bufferComplete parses the buffer to decide
// Enter-submit, and without the alias table an alias head reads as an
// ordinary name — so `co -` parses as the expression `co - …`
// (trailing operator → "more wanted") and never submits on one Enter.
// The eval resolver already carries this; the completeness one must too.
let private currentAliasHead: (string -> (string * string list) option) ref =
    ref (fun _ -> None)

// the session values ride the same way [D:value-key-complete]: the
// map-key completion slot peeks at a bound value's keys — a table
// read, never an evaluation
let private currentVals: Eval.Env ref = ref Map.empty

// the session resolver's verdict [D:repl-color]: one membership check
// feeding both the live prompt's head tint and the #help example tint
// [D:help-tint] — values, modules, the command-callable externs, and
// the session's alias heads [D:command-head-alias] — never two lists
let private knownInWith (aliases: Set<string>) (env: TypeEnv) (n: string) : bool =
    Map.containsKey n env.Values
    || Map.containsKey n env.Modules
    || Builtins.commandCallable.Contains n
    || aliases.Contains n

let private knownIn (env: TypeEnv) : string -> bool =
    knownInWith (currentAliases.Value |> Map.keys |> Set.ofSeq) env

// the prompt's colorizer: the session's alias heads arm command mode
// [D:alias-argv-tint]
let private colorizeSession (isKnown: string -> bool) : string -> string =
    ReplColor.colorizeReplWith (fun n -> (currentAliasHead.Value n).IsSome) isKnown

// The session transcript [D:repl-save]: the accepted statements, in
// order, that `#save` distills into a runnable .weir file (option B — a
// session is scratch; #save crystallizes its definitions and guarantees
// the output `weir check`s clean). A statement lands here only after it
// checks and evaluates clean (errored lines drop).
//
// `PhysText` is the statement's real physical source — a multi-line
// heredoc/`type`/binding carries its newlines + indentation, not the
// assembler's control-char-joined logical line (`ll.Text`), so a kept
// definition round-trips through `weir check`. `Kind` classifies the
// statement so #save can keep definitions and drop scratch:
//   - `TDef name` — a `type` decl or a named `let` binding (a real
//     binder, not `_`-prefixed / a `_r<n>` discard). #save keeps these,
//     deduping by name (last wins), and checks each survivor.
//   - `TDiscard` — a non-unit expression/command echo (bare scratch).
//     Dropped; it never carried reuse value.
//   - `TOther` — a unit statement (an effect echo). Dropped from the
//     distilled file (a session's effects are not definitions).
// Directives never record; #infer records the drafted type decls (each
// a `TDef`) instead of the directive line.
type private TranscriptKind =
    | TDef of name: string
    | TDiscard
    | TOther

type private TranscriptLine = {
    Text: string
    PhysText: string
    Kind: TranscriptKind
    // the constructors a `type` decl binds — session names #save
    // must not let dangle [D:repl-save-chain]
    Binds: string list
}

let private transcript = System.Collections.Generic.List<TranscriptLine>()

let private mkLine (kind: TranscriptKind) (binds: string list) (physText: string) (text: string) : TranscriptLine = {
    Text = text
    PhysText = physText
    Kind = kind
    Binds = binds
}

// record a kept definition (type or named let) with its physical source
let private recordDef (name: string) (physText: string) (text: string) =
    transcript.Add(mkLine (TDef name) [] physText text)

// record a checked definition: a union decl carries its constructors
let private recordChecked (chk: Statements.CheckedStatement) (name: string) (physText: string) (text: string) =
    let binds =
        match chk.Kind with
        | Statements.KType({ Body = DUnion cases }, _) -> cases |> List.map (fun (c, _, _) -> c)
        | _ -> []

    transcript.Add(mkLine (TDef name) binds physText text)

// record a bare non-unit echo — scratch, dropped by #save
let private recordDiscard (physText: string) (text: string) =
    transcript.Add(mkLine TDiscard [] physText text)

// record a unit statement — an effect echo, dropped by #save
let private recordOther (physText: string) (text: string) =
    transcript.Add(mkLine TOther [] physText text)

// the physical source of a logical line [D:repl-save]: a multi-line
// statement (a heredoc, a `type` decl, a block let) assembled `ll.Text`
// with the group-separator sentinel — unparseable in a file. Every
// segment carries its physical line number, so the real source is those
// lines, in order, from the dedented `srcLines` the submission built.
// One physical line (the REPL's common case) is just its own text.
let private physicalSource (srcLines: string[]) (ll: Assemble.LogicalLine) : string =
    let lineNos =
        [ for (_, lineNo, _) in ll.Segments -> lineNo ]
        |> List.append [ ll.Head ]
        |> List.distinct
        |> List.sort
        |> List.filter (fun n -> n >= 1 && n <= srcLines.Length)

    match lineNos with
    | [] -> ll.Text
    | _ -> lineNos |> List.map (fun n -> srcLines[n - 1]) |> String.concat "\n"

// how an accepted statement records [D:repl-save]: a `type` decl or a
// named `let` binds a definition (`Some (TDef name)`); a `_`-prefixed
// or `_r<n>` discard binder is scratch (`Some TDiscard` — it carried no
// reuse value); a non-unit expression/command echo is scratch too
// (`Some TDiscard`); a unit statement is an effect echo (`Some TOther`);
// a module/import/sig never records (`None`).
//
// a named binder is a real name — not `_` and not `_`-prefixed (the
// deliberate-discard escape and the REPL's own `_r<n>` scratch both lead
// with `_`, so both drop from the distilled file)
let private isNamedBinder (name: string) = name <> "" && not (name.StartsWith "_")

let private recordKind (chk: Statements.CheckedStatement) : TranscriptKind option =
    match chk.Kind with
    | Statements.KLet(name, _, _) -> Some(if isNamedBinder name then TDef name else TDiscard)
    | Statements.KLetPat(_, schemes, _) ->
        // a destructuring binds several names (the schemes list); keep
        // it as a definition when any binder is real (the line reads its
        // RHS once). Dedup keys on the first real name — a destructuring
        // is rarely reshadowed whole, and the check guarantee catches
        // any survivor that still fails
        let names = schemes |> List.map fst

        match names |> List.filter isNamedBinder with
        | first :: _ -> Some(TDef first)
        | [] -> Some TDiscard
    | Statements.KType(decl, _) -> Some(TDef decl.Name)
    | Statements.KCmd te
    | Statements.KExpr te -> Some(if te.Ty = TUnit then TOther else TDiscard)
    | Statements.KModule _
    | Statements.KImport _ -> None

// the init file's /// docs [D:repl-init]: position-keyed attachments
// mapped to binding names at load, so #help on a session name answers
// with its doc — and a failed init leaves this empty, never stale. A
// prompt import adds its members' docs [D:repl-import]
let mutable private initDocs: Map<string, string list> = Map.empty

// each imported module's file, by alias — #help modules names it for a
// module with no doc [D:module-doc]
let mutable private importPaths: Map<string, string> = Map.empty

// a module's own doc rides initDocs under its alias [D:module-doc]
let private withModuleDoc (lm: Statements.LoadedModule) (docs: Map<string, string list>) =
    importPaths <- Map.add lm.Alias lm.AbsPath importPaths

    match lm.ModuleDoc with
    | [] -> Map.remove lm.Alias docs
    | d -> Map.add lm.Alias d docs

// the prompt's import loader [D:repl-import]: the session cwd anchors the
// path, and an alias an earlier import holds may be rebound (a reload)
let private sessionImport: Statements.ImportLoader =
    fun p span alias ->
        ModuleLoader.sessionImportLoader p span alias
        |> Result.map (fun lm -> { lm with MayRebind = true })

// a prompt import records for #save [D:repl-import], keyed by alias and
// re-spelled with its resolved path (a relative path meant the session
// cwd, not the saved file's directory; a weir: name keeps its spelling).
// A re-import replaces the earlier line in place, so it still precedes
// the lets that use it
let private recordImport (chk: Statements.CheckedStatement) (text: string) =
    match chk.Kind with
    | Statements.KImport lm ->
        let path =
            match Parser.parseLineFull (Statements.resolver chk.Env) text with
            | Ok(SImport(p, _, _)) when p.StartsWith "weir:" -> p
            | _ -> lm.AbsPath

        let literal = "\"" + path.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
        let line = $"import {literal} as {lm.Alias}"
        let key = $"import {lm.Alias}"

        match transcript |> Seq.tryFindIndex (fun t -> t.Kind = TDef key) with
        | Some i -> transcript[i] <- mkLine (TDef key) [] line line
        | None -> recordDef key line line
    | _ -> ()

let private recordAccepted (chk: Statements.CheckedStatement) (phys: string) (text: string) =
    match recordKind chk with
    | Some(TDef name) -> recordChecked chk name phys text
    | Some TDiscard -> recordDiscard phys text
    | Some TOther -> recordOther phys text
    | None -> recordImport chk text

// the cooked-terminal trap [D:repl-cooked-trap]: when a child that shares
// the terminal runs long enough, .NET restores cooked mode for it and can
// fail to re-apply its raw config afterwards (the managed surface offers
// no way to force it — ReadKey latches whatever mode it entered with).
// So weir snapshots the raw termios .NET itself established and
// re-asserts it at each editor entry. POSIX-only; Windows has no termios
// and no such restore path.
module private Term =
    open System.Runtime.InteropServices

    [<DllImport("libc", SetLastError = true)>]
    extern int private tcgetattr(int fd, byte[] termios)

    [<DllImport("libc", SetLastError = true)>]
    extern int private tcsetattr(int fd, int optionalActions, byte[] termios)

    // 128 bytes covers struct termios on linux (~60) and macOS (~72)
    let mutable private raw: byte[] option = None

    /// capture once, right after a ReadKey — the one moment raw mode is
    /// known to be .NET's own configuration
    let snapshot () =
        if not (System.OperatingSystem.IsWindows()) && raw.IsNone then
            let buf = Array.zeroCreate<byte> 128

            if tcgetattr (0, buf) = 0 then
                raw <- Some buf

    /// re-apply the captured raw mode (TCSANOW = 0); a no-op before the
    /// first snapshot and on Windows
    let reassert () =
        if not (System.OperatingSystem.IsWindows()) then
            raw |> Option.iter (fun buf -> tcsetattr (0, 0, buf) |> ignore)

    // the shell's cooked termios, captured at run() before the editor's
    // first raw entry — ISIG included. Eval runs under this disposition
    // [D:repl-isig], so a ^C is a group SIGINT and a foreground child
    // dies the way it does in a script; the editor's raw config (ISIG
    // alone cleared — TreatControlCAsInput's footprint) re-asserts at
    // the eval boundary and at each editor entry.
    let mutable private cooked: byte[] option = None

    let snapshotCooked () =
        if not (System.OperatingSystem.IsWindows()) && cooked.IsNone then
            let buf = Array.zeroCreate<byte> 128

            if tcgetattr (0, buf) = 0 then
                cooked <- Some buf

    let restoreCooked () =
        if not (System.OperatingSystem.IsWindows()) then
            cooked |> Option.iter (fun buf -> tcsetattr (0, 0, buf) |> ignore)

    /// the editor-active gate for the watchdog below — children run
    /// during eval, when this is false, so the watchdog never fights an
    /// interactive child (fzf, an editor) for the terminal
    let editorActive = ref false

    let mutable private watchdogStarted = false

    /// .NET's restore lands asynchronously after the child's reap —
    /// later than any single re-assert at editor entry can outwait. A
    /// watchdog re-applies the raw config whenever the live termios
    /// drifts while the editor owns the prompt.
    let startWatchdog () =
        if not (System.OperatingSystem.IsWindows()) && not watchdogStarted then
            watchdogStarted <- true

            let t =
                System.Threading.Thread(
                    (fun () ->
                        while true do
                            System.Threading.Thread.Sleep 50

                            if editorActive.Value then
                                match raw with
                                | Some good ->
                                    let cur = Array.zeroCreate<byte> 128

                                    if tcgetattr (0, cur) = 0 && cur <> good then
                                        tcsetattr (0, 0, good) |> ignore
                                | None -> ()),
                    IsBackground = true
                )

            t.Start()

// a terminal that hung up [D:console-hangup]: its mode calls and reads
// fail. The hangup's SIGHUP ends the session through its teardown, so the
// REPL waits for it rather than failing; with no signal (an ignored
// SIGHUP) the dead terminal is the end of input
let private ttyGone () : 'a =
    let clock = Diagnostics.Stopwatch.StartNew()

    while Session.teardownRequested () = 0 && clock.ElapsedMilliseconds < 1000L do
        Threading.Thread.Sleep 10

    raise (Eval.ExitRequest(Session.teardownRequested ()))

/// a terminal call that a hangup fails ends the session [D:console-hangup]
let private ttyIo (f: unit -> 'a) : 'a =
    try
        f ()
    with :? IOException ->
        ttyGone ()

// a command-head alias [D:command-head-alias] — the type and its parser
// live with the init rules (Init.checkInit), one definition for the
// loader, `weir check` and the live #alias directive
type private Alias = Init.CommandAlias

let private parseAliasLine = Init.parseAliasLine

/// a test seam over parseAliasLine [D:command-head-alias]: the private
/// Alias record is flattened to a public (exe, prefix) pair so unit tests
/// can assert on the parse without the module-private type
let parseAliasLineForTest (body: string) : Result<string * (string * string list), string> =
    parseAliasLine body |> Result.map (fun (n, a) -> (n, (a.Exe, a.Prefix)))

type private State = {
    TypeEnv: TypeEnv
    Values: Eval.Env
    // REPL-only, populated from init.weir's #alias lines (and a live
    // `#alias` at the prompt). Consulted only in command-head position,
    // before PATH; never threaded to scripts/-e.
    Aliases: Map<string, Alias>
}

let private initial =
    let typeEnv, valueEnv = Prelude.extend Builtins.typeEnv Builtins.valueEnv.Value

    {
        TypeEnv = typeEnv
        Values = Eval.splitBase valueEnv
        Aliases = Map.empty
    }

let private currentEnv = ref initial.TypeEnv

/// the reference dump [D:reference]: the same source #help and hover
/// read — builtinDocs plus the typed signatures — emitted as JSON for
/// the site's generated reference pages (weir docs-json). Modules carry
/// their members with signatures; the form heads (retry/poll/within…)
/// are builtinDocs keys with no module and no scheme.
let docsJson () : string =
    let te = initial.TypeEnv
    use ms = new MemoryStream()

    use w =
        // LF on every platform [D:lf-output]: the dump is a generated,
        // committed, diffed artifact — Indented's default newline is
        // Environment.NewLine, which made the Windows dump byte-different
        new System.Text.Json.Utf8JsonWriter(ms, System.Text.Json.JsonWriterOptions(Indented = true, NewLine = "\n"))

    let writeDocFields (d: Builtins.BuiltinDoc option) =
        Json.jfields {
            match d with
            | Some d ->
                "summary", d.Summary
                "example", d.Example
                "pointer", d.Pointer
            | None ->
                "summary", Json.nil
                "example", Json.nil
                "pointer", Json.nil
        }

    (Json.jobj {
        // Self is script-only [D:self-module] — absent from the REPL env this
        // dump reads, but the reference documents the language, so it joins
        // the module walk from its one source (Statements.selfMembers)
        let modules = te.Modules |> Map.add "Self" Statements.selfMembers

        "modules",
        [
            for KeyValue(m, members) in modules ->
                Json.jobj {
                    "name", m

                    "members",
                    [
                        for KeyValue(mem, sch) in members ->
                            let q = $"{m}.{mem}"
                            let d = Map.tryFind q Builtins.builtinDocs.Value

                            let ps = d |> Option.map (fun d -> d.Params) |> Option.defaultValue []

                            Json.jobj {
                                "name", mem
                                "signature", formatSignature q ps sch.Ty
                                yield! writeDocFields d
                            }
                    ]
                }
        ]

        "forms",
        [
            // a type's doc rides its types entry, never a form [D:prelude-type-docs]
            for KeyValue(k, d) in Builtins.builtinDocs.Value do
                if not (k.Contains '.') && not (Map.containsKey k te.Types) then
                    Json.jobj {
                        "name", k

                        "signature",
                        Map.tryFind k te.Values
                        |> Option.map (fun sch -> formatSignature k d.Params sch.Ty)

                        yield! writeDocFields (Some d)

                        // the within entry carries its kind table structurally — the
                        // site renders rows where the summary's prose enumeration
                        // cannot (the one source: Ast.withinKinds)
                        if k = "within" then
                            "kinds",
                            [
                                for kind in Ast.withinKinds |> List.filter (fun x -> not x.Standalone) ->
                                    Json.jobj {
                                        "name", kind.Name
                                        "doc", kind.Doc
                                    }
                            ]
                    }
        ]

        // the prelude types, generated from the env [D:reference]: every
        // record with its fields and every union with its cases (the
        // constructors), so the reference covers them by construction
        "types",
        [
            for KeyValue(n, def) in te.Types ->
                Json.jobj {
                    "name", n
                    yield! writeDocFields (Map.tryFind n Builtins.builtinDocs.Value)

                    match def with
                    | Types.Record r ->
                        "kind", "record"

                        "fields",
                        [
                            for f, ty in r.Fields ->
                                Json.jobj {
                                    "name", f
                                    "type", Types.formatTy ty
                                }
                        ]
                    | Types.Union u ->
                        "kind", "union"

                        "cases",
                        [
                            for c, payload in u.Cases ->
                                Json.jobj {
                                    "name", c
                                    "payload", payload |> Option.map Types.formatTy
                                }
                        ]
                }
        ]

        // the diagnostic codes with what each marks [D:diagnostic-codes]
        "codes",
        [
            for code, marks in Types.Codes.all ->
                Json.jobj {
                    "code", code
                    "marks", marks
                }
        ]
    })
        w

    w.Flush()
    Text.Encoding.UTF8.GetString(ms.ToArray())

// ---- the REPL config [D:repl-quality]: inert data (values that tune an
// affordance, never anything that runs), read only by the REPL. It lives
// in this module by design — scripts never touch Repl.fs, so `weir
// script.weir` provably ignores it; that is the property the whole
// language exists to keep.
type private ReplConfig = {
    HistorySize: int
    HistoryDedup: bool
    // None = the default under the state home, resolved on first use
    HistoryPath: string option
    FinderFlags: string list
    // Tab over several candidates opens the finder [D:tab-finder]
    TabFinder: bool
    // feeds the session echo cap [D:echo-cap]
    EchoElems: int
    // seeds the session's type echo [D:repl-types]
    Types: bool
}

// config/state dirs come from Builtins [D:path-home] — the same impl
// the Path.home/configHome/stateHome members also expose
let private configHome () = Builtins.configDir ()
let private stateHome () = Builtins.stateDir ()

let private defaultConfig = {
    HistorySize = 5000
    HistoryDedup = true
    // state, not config — history is data the REPL produced, not settings
    HistoryPath = None
    FinderFlags = [ "--height"; "40%"; "--reverse" ]
    TabFinder = false
    EchoElems = 100
    Types = false
}

let private configKeys =
    set [
        "historySize"
        "historyDedup"
        "historyPath"
        "finderFlags"
        "tabFinder"
        "echoElems"
        "types"
    ]

// read $XDG_CONFIG_HOME/weir/config.json (fallback ~/.config/weir/config.json);
// unknown keys are rejected with did-you-mean — a typo must not silently
// do nothing. Absent file / parse error -> defaults.
let private loadConfig () : ReplConfig =
    // no home (HOME=) means no config file to read [D:home-verbatim] —
    // the REPL still starts
    let path =
        try
            Path.Combine(configHome (), "weir", "config.json")
        with _ ->
            ""

    if path = "" || not (File.Exists path) then
        defaultConfig
    else
        try
            use doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText path)
            let root = doc.RootElement

            for prop in root.EnumerateObject() do
                if not (configKeys.Contains prop.Name) then
                    Console.Error.WriteLine $"weir: config: unknown key '{prop.Name}'{didYouMean prop.Name configKeys}"

            {
                HistorySize = Json.intOr defaultConfig.HistorySize "historySize" root
                HistoryDedup = Json.boolOr defaultConfig.HistoryDedup "historyDedup" root
                HistoryPath =
                    match Json.strOr "" "historyPath" root with
                    | "" -> defaultConfig.HistoryPath
                    | p -> Some p
                FinderFlags = Json.strListOr defaultConfig.FinderFlags "finderFlags" root
                TabFinder = Json.boolOr defaultConfig.TabFinder "tabFinder" root
                EchoElems = Json.intOr defaultConfig.EchoElems "echoElems" root
                Types =
                    match root.TryGetProperty "types" with
                    | false, _ -> defaultConfig.Types
                    | true, v when v.ValueKind = System.Text.Json.JsonValueKind.True -> true
                    | true, v when v.ValueKind = System.Text.Json.JsonValueKind.False -> false
                    | true, v ->
                        Console.Error.WriteLine
                            $"weir: config: types takes true or false; got {v.GetRawText()} (using false)"

                        defaultConfig.Types
            }
        with ex ->
            Console.Error.WriteLine $"weir: config: {ex.Message} (using defaults)"
            defaultConfig

let private config = loadConfig ()

// the session echo cap [D:echo-cap]: config seeds it, #echo moves it;
// None = uncapped. A non-positive config value cannot mean anything
// (Seq.truncate refuses it) — say so once and keep the default.
let mutable private echoCap: int option =
    if config.EchoElems > 0 then
        Some config.EchoElems
    else
        Console.Error.WriteLine $"weir: config: echoElems must be positive; got {config.EchoElems} (using 100)"
        Some 100

// the session's type echo [D:repl-types]: config seeds it, #types
// moves it. The piped surface keeps its types whatever this says — its
// bytes are pinned, and a session setting must not move them (the
// echo cap's rule [D:echo-cap])
let mutable private typesOn: bool = config.Types

let private echoTypes () = typesOn || Console.IsOutputRedirected

// a `let` echo's head: `name : ty`, or the name alone with types off
let private letEchoHead (name: string) (ty: Ty) =
    if echoTypes () then $"{name} : {formatEchoTy ty}" else name

// the history path resolves lazily [D:repl-history]: an unusable home
// (HOME= is empty [D:home-verbatim]) or an unwritable file turns history
// off with one note — the REPL never fails to start over its history
let mutable private historyOff = false

let private historyOffNote (why: string) =
    if not historyOff then
        historyOff <- true
        Console.Error.WriteLine $"weir: history off for this session — {why}"

let private historyPath =
    lazy
        (config.HistoryPath
         |> Option.orElseWith (fun () ->
             try
                 Some(Path.Combine(stateHome (), "weir", "history"))
             with ex ->
                 historyOffNote ex.Message
                 None))

let private historyFile () =
    match historyPath.Force() with
    | Some p when not historyOff -> Some p
    | _ -> None

// the table's tint is positional [D:table-polish]: echoTable's lines
// stay plain (one law, its pinned output unchanged) — the printer knows
// line 0 is the header, line 1 the rule, a trailing "…" the clip row.
// Cells are data and stay untinted; NO_COLOR and piped ride Color's
// own gate.
// an echo ^C stopped: the entry ends there, and not as a failure [D:echo-interrupt]
let mutable private echoCut = false

// the echo yields to ^C [D:echo-interrupt]: a forced seq echoes whole
// [D:echo-rule], and a large one would hold the prompt until its last
// line. ^C is looked for between lines; the echo stops there and says so,
// and the value — computed before the echo began — is kept
let private echoLines (render: int -> string -> string) (lines: string list) : unit =
    let mutable rest = lines
    let mutable i = 0

    while not rest.IsEmpty do
        if Session.interruptRequested () then
            rest <- []
            echoCut <- true

            Console.WriteLine(
                Types.Color.dim Types.Color.onStdout.Value "… (the echo stopped at ^C; the value is kept)"
            )
        else
            Console.WriteLine(render i rest.Head)
            rest <- rest.Tail
            i <- i + 1

// one long line: written in pieces, ^C looked for between them
let private echoLong (text: string) : unit =
    let piece = 16384

    if text.Length <= piece then
        Console.WriteLine text
    else
        let mutable at = 0

        while at < text.Length do
            if Session.interruptRequested () then
                at <- text.Length
                echoCut <- true
                Console.WriteLine()

                Console.WriteLine(
                    Types.Color.dim Types.Color.onStdout.Value "… (the echo stopped at ^C; the value is kept)"
                )
            else
                // never between the halves of a surrogate pair
                let n =
                    let n = min piece (text.Length - at)

                    if at + n < text.Length && Char.IsHighSurrogate text[at + n - 1] then
                        n - 1
                    else
                        n

                Console.Write(text.Substring(at, n))
                at <- at + n

                if at >= text.Length then
                    Console.WriteLine()

let private printTable (lines: string list) =
    let on = Types.Color.onStdout.Value

    lines
    |> echoLines (fun i l ->
        if i = 0 then Types.Color.bold on l
        elif i = 1 || l = "…" then Types.Color.dim on l
        else l)

// the echo's metadata line (name : ty = / : ty (hint)) recedes — dim
// at a tty, plain elsewhere [D:table-polish]
let private echoMeta (s: string) =
    Console.WriteLine(Types.Color.dim Types.Color.onStdout.Value s)

// the `let`-echo meta line [D:echo-teaching-consistency]: name, type,
// and the same truncation-teaching tail the bare-expression echo
// carries — one spelling, so a clipped `let` bind can never look like
// it silently dropped data (the tail is printed after the lines, so it
// stays visible). The meta also states the bound seq's state
// [D:reenum-warning]: a command-backed unforced seq is echoed as this
// meta alone, never enumerated [D:repl-let-echo-lazy]; a list says so
// by its type, or by the word where types are off [D:list-type]; a pure
// lazy seq stays unannotated. The state rides the one parenthetical,
// joined before the truncation teaching.
let letEchoMeta (types: bool) (name: string) (ty: Ty) (state: string option) (hint: string option) : string =
    let tail =
        match state, hint with
        | Some s, Some h -> Some $"{s}; {h}"
        | Some s, None -> Some s
        | None, h -> h

    if types then
        $"{name} : {formatEchoTy ty}{Eval.echoTail tail}"
    else
        $"{name}{Eval.echoTail tail}"

/// the bare-expression meta line: the type and its teaching tail; with
/// types off [D:repl-types] the tail alone, or no line at all
let exprEchoMeta (types: bool) (ty: Ty) (hint: string option) : string option =
    match types, hint with
    | true, _ -> Some $": {formatEchoTy ty}{Eval.echoTail hint}"
    | false, Some h -> Some $"({h})"
    | false, None -> None

// the session's command-backed bindings [D:repl-let-echo-lazy]: a `let`
// reading one (`let g = gl`, `gl |> Seq.filter f`) is command-backed too
let mutable private commandSeqNames: Set<string> = Set.empty

/// an unforced seq whose RHS runs a command (the weak-purity walk) or
/// reads a command-backed binding — enumerating it would run the command
/// [D:repl-let-echo-lazy]
let letCommandBacked (te: Check.TypedExpr) (v: Eval.Value) : bool =
    match v with
    | Eval.VSeq items ->
        (Eval.forcedItems items).IsNone
        && (Check.runsCommandT te || (Check.eagerNameRef commandSeqNames te).IsSome)
    | _ -> false

/// remember (or forget, on a shadow) a session binding's command-backing
let noteCommandSeq (name: string) (te: Check.TypedExpr) (v: Eval.Value) =
    commandSeqNames <-
        if letCommandBacked te v then
            Set.add name commandSeqNames
        else
            Set.remove name commandSeqNames

/// a list says so where its type is not shown [D:list-type]: with types
/// on the meta reads `xs : list<int>`; with them off, `xs (list)`.
/// Display only, tty-only, like the command-backed note
let letListState (types: bool) (ty: Ty) : string option =
    match ty with
    | TSeqK(_, kind) when not types && isDataKind kind -> Some "list"
    | _ -> None

/// the echo of a command-backed `let`: the type and how to run it, never
/// the enumeration (a `let` binds, as in a script) [D:repl-let-echo-lazy]
let commandBackedEcho (types: bool) (name: string) (ty: Ty) : string =
    letEchoMeta types name ty (Some "command-backed — runs on each use") (Some $"type {name} to run it")

// the misuse repair after a streamed statement [D:repl-it]: `it` is
// unit-bound (the stream's `()`), so using it where unit fails the check
// is a located type error — this line rides after it, naming the repair
// (re-type the command as a `let`; the value path captures). The command
// text rides verbatim when it is one clean physical line;
// sentinel-joined (assembled) source falls back to the generic spelling.
// The teach fires only at the misuse — a standing per-command teaching
// was noise.
let streamedItRepair (source: string option) : string =
    let cmd =
        match source with
        | Some s when s.Trim() <> "" && not (s |> Seq.exists Char.IsControl) -> s.Trim()
        | _ -> "<the command>"

    $"to capture: let x = {cmd}"

// does the source use `it` as a word? — the misuse-teach gate [D:repl-it]
let private referencesIt (source: string) : bool =
    Text.RegularExpressions.Regex.IsMatch(source, @"\bit\b")

// the live terminal width for the table clamp — piped echoes never
// tabulate, so None only guards the resize/console-less edge
let private termWidth () =
    try
        Some(max 20 Console.WindowWidth)
    with _ ->
        None

// the Tab listing's lines [D:tab-listing]
/// `paint` tints a candidate; the columns are laid out on the plain
/// text, so a tint never moves them [D:repl-color-words]
let completionListingWith (paint: string -> string) (width: int) (items: string list) : string list =
    let cap = 200
    let shown = items |> List.truncate cap
    let colW = (shown |> List.map String.length |> List.fold max 0) + 2
    let cols = max 1 ((width - 1) / colW)
    let rows = (shown.Length + cols - 1) / cols
    let arr = Array.ofList shown

    let lines = [
        for r in 0 .. rows - 1 do
            [ for c in 0 .. cols - 1 -> c * rows + r ]
            |> List.filter (fun i -> i < arr.Length)
            |> List.map (fun i -> paint arr[i] + String(' ', colW - arr[i].Length))
            |> String.concat ""
            |> fun l -> l.TrimEnd()
    ]

    if items.Length > cap then
        lines @ [ $"… and {items.Length - cap} more — type more to narrow" ]
    else
        lines

let completionListing (width: int) (items: string list) : string list = completionListingWith id width items

// ---------------------------------------------------------------------------
// The owned line editor [D:owned-line-editor]: bash key semantics —
// Ctrl+C cancels the line, Ctrl+D on an empty line is EOF.

// a history file line [D:history-utf8]: valid UTF-8 is an entry; a line
// that is not is held as its raw bytes — never recalled, written back
// byte-for-byte in its place among the entries on every rewrite
type HistoryLine =
    | HEntry of string
    | HRaw of byte[]

// the file image: every line in file order; every rewrite renders it
let private historyLines = ResizeArray<HistoryLine>()

// history holds logical entries [D:repl-multiline] — a multi-line match
// is one entry, recalled whole. In-memory entries carry real newlines.
// It is the image's entries [D:history-utf8] — the one recall source
// (Up, #history, the finder).
let private history = ResizeArray<string>()

let private syncRecall () =
    history.Clear()

    for l in historyLines do
        match l with
        | HEntry e -> history.Add e
        | HRaw _ -> ()

// on disk: one entry per file line (the cap counts lines = entries, the
// file stays greppable), newlines backslash-escaped per entry — `\` ->
// `\\`, newline -> `\n`. Decode reverses. A legacy plain-line file reads
// fine; a legacy entry containing a literal `\n` (a weir string like
// Str.split "\n") decodes with a real newline — accepted pre-adoption,
// while the fix is an amendment and not a migration [D:repl-multiline].
let private encodeEntry (entry: string) =
    entry.Replace("\\", "\\\\").Replace("\n", "\\n")

let private decodeEntry (line: string) =
    let sb = Text.StringBuilder()
    let mutable i = 0

    while i < line.Length do
        if line[i] = '\\' && i + 1 < line.Length then
            sb.Append(if line[i + 1] = 'n' then '\n' else line[i + 1]) |> ignore
            i <- i + 2
        else
            sb.Append line[i] |> ignore
            i <- i + 1

    sb.ToString()

// the one-line display form for search UIs [D:repl-multiline] — fzf
// matches per line, so a multi-line entry feeds as its lines joined
// with ⏎ (every line stays searchable, unlike first-line-plus-ellipsis)
let private displayEntry (entry: string) = entry.Replace("\n", " ⏎ ")

let private strictUtf8 = Text.UTF8Encoding(false, true)

// bytes -> lines [D:history-utf8]: split on \n (a \r before it is part of
// the terminator), a leading UTF-8 BOM skipped; each line decoded
// strictly — a line that fails is kept raw
let private parseHistory (bytes: byte[]) : HistoryLine[] =
    let start =
        if bytes.Length >= 3 && bytes[0] = 0xEFuy && bytes[1] = 0xBBuy && bytes[2] = 0xBFuy then
            3
        else
            0

    let lines = ResizeArray<HistoryLine>()

    let add (s: int) (e: int) =
        let e = if e > s && bytes[e - 1] = '\r'B then e - 1 else e

        try
            lines.Add(HEntry(decodeEntry (strictUtf8.GetString(bytes, s, e - s))))
        with :? Text.DecoderFallbackException ->
            lines.Add(HRaw bytes[s .. e - 1])

    let mutable s = start

    for i in start .. bytes.Length - 1 do
        if bytes[i] = '\n'B then
            add s i
            s <- i + 1

    if s < bytes.Length then
        add s bytes.Length

    lines.ToArray()

// lines -> bytes: an entry encoded, a raw line verbatim, each ended by
// the platform newline
let private renderHistory (lines: HistoryLine seq) : byte[] =
    use ms = new MemoryStream()
    let nl = Text.Encoding.UTF8.GetBytes Environment.NewLine

    for l in lines do
        let b =
            match l with
            | HEntry e -> Text.Encoding.UTF8.GetBytes(encodeEntry e)
            | HRaw r -> r

        ms.Write(b, 0, b.Length)
        ms.Write(nl, 0, nl.Length)

    ms.ToArray()

// the load-time compaction: front-truncate to the cap — file lines, raw
// ones included, since the cap bounds the file [D:history-utf8] — then
// erasedups keep-last over the entries [D:repl-history-dedup]; raw lines
// are never deduped and keep their places
let private compactHistory (cap: int) (dedup: bool) (lines: HistoryLine[]) : HistoryLine[] =
    let capped =
        if lines.Length > cap then
            lines[lines.Length - cap ..]
        else
            lines

    if dedup then
        let seen = Collections.Generic.HashSet<string>()

        [|
            for l in Array.rev capped do
                match l with
                | HEntry e when not (seen.Add e) -> ()
                | _ -> yield l
        |]
        |> Array.rev
    else
        capped

// erasedups on entry over the image [D:repl-history-dedup]: earlier
// copies of the entry drop, raw lines stay; returns how many dropped
let private rememberIn (dedup: bool) (lines: ResizeArray<HistoryLine>) (entry: string) : int =
    let removed =
        if dedup then
            lines.RemoveAll(
                System.Predicate(fun l ->
                    match l with
                    | HEntry e -> e = entry
                    | HRaw _ -> false)
            )
        else
            0

    lines.Add(HEntry entry)
    removed

let historyParseForTest = parseHistory
let historyRenderForTest (lines: HistoryLine seq) = renderHistory lines
let historyCompactForTest = compactHistory
let historyRememberForTest = rememberIn

// a last line without its newline would swallow an appended entry — and
// a raw line's bytes with it [D:history-utf8]
let private endsUnterminated (f: string) =
    use fs = new FileStream(f, FileMode.Open, FileAccess.Read)

    if fs.Length = 0L then
        false
    else
        fs.Seek(-1L, SeekOrigin.End) |> ignore
        fs.ReadByte() <> int '\n'B

// the history file is created 0600 [D:repl-quality] — a REPL line can carry a
// secret (`runEnv [Env.pair "TOKEN" "…"]`), so it is a place secrets land
let private ensureHistoryFile (historyFile: string) =
    let dir = Path.GetDirectoryName historyFile

    if dir <> "" then
        Directory.CreateDirectory dir |> ignore

    if not (File.Exists historyFile) then
        try
            Session.createPrivateFile historyFile
        with :? IOException when File.Exists historyFile ->
            ()

    // 0600 on POSIX. On Windows there is no chmod: the file inherits
    // %LOCALAPPDATA%'s ACLs, which already deny other non-admin users —
    // equivalent protection by inheritance, stated in SECURITY.md, not
    // silently skipped [D:windows-v1]
    if not (OperatingSystem.IsWindows()) then
        try
            File.SetUnixFileMode(historyFile, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)
        with _ ->
            ()

let private loadHistoryFrom (historyFile: string) =
    if File.Exists historyFile then
        let lines = parseHistory (File.ReadAllBytes historyFile)

        // invalid UTF-8 is skipped, not fatal [D:history-utf8]: one located
        // note per session, history stays on
        let bad =
            lines
            |> Array.indexed
            |> Array.choose (fun (i, l) ->
                match l with
                | HRaw _ -> Some(i + 1)
                | HEntry _ -> None)

        if bad.Length > 0 then
            let n = if bad.Length = 1 then "1 line" else $"{bad.Length} lines"

            Console.Error.WriteLine
                $"weir: history: {historyFile}:{bad[0]}: invalid UTF-8 — {n} left out of recall, kept on disk as-is"

        // front-truncate to the cap once at load (per-line append never
        // rewrites during a session — durability); erasedups on load
        // [D:repl-history-dedup]: a file that accumulated duplicates loads
        // clean, so every recall surface sees each command once
        let compacted = compactHistory config.HistorySize config.HistoryDedup lines

        if compacted.Length <> lines.Length then
            ensureHistoryFile historyFile
            File.WriteAllBytes(historyFile, renderHistory compacted)

        historyLines.AddRange compacted
        syncRecall ()

let mutable private historyLoaded = false

let private loadHistory () =
    if not historyLoaded then
        historyLoaded <- true

        match historyFile () with
        | Some f ->
            try
                loadHistoryFrom f
            with ex ->
                historyOffNote $"cannot read {f}: {ex.Message}"
        | None -> ()

// per-entry append with erasedups [D:repl-history-dedup]: a re-entered
// line moves to the most-recent position — earlier copies drop, so history
// is a recency-ordered set (each command once). On a dedup hit the file is
// rewritten from the image (an earlier line must go; raw lines stay
// byte-for-byte [D:history-utf8]); otherwise it is appended.
// the in-memory half: a piped session's entries stop here — #history
// shows them, but piped input is not the user's history file
let private rememberEntry (entry: string) : int =
    let removed = rememberIn config.HistoryDedup historyLines entry
    syncRecall ()
    removed

let private appendHistory (entry: string) =
    let removed = rememberEntry entry

    match historyFile () with
    | Some f ->
        try
            ensureHistoryFile f

            if removed > 0 then
                File.WriteAllBytes(f, renderHistory historyLines)
            else
                let sep = if endsUnterminated f then Environment.NewLine else ""
                File.AppendAllText(f, sep + encodeEntry entry + Environment.NewLine)
        with ex ->
            historyOffNote $"cannot write {f}: {ex.Message}"
    | None -> ()

// #history [N] [D:repl-history]: dump the session's history with the
// file's path in the header — a user cannot cat what they cannot find,
// and nothing in argv expands (`~` is a literal), so the path is the
// answer to "where does history live". Entries render decoded, one per
// line via displayEntry (a multi-line entry stays one greppable line —
// the fzf display form), numbered by their real position. The in-memory
// `history` is the source, so the dump reflects this session including
// the line-per-entry appends not yet load-capped. Bare = all (cat
// parity); a positive N = the last N (tail).
let private historyDirective (arg: string) : string =
    // a piped session never ran the editor's load — read the file now
    loadHistory ()

    let where =
        match historyFile () with
        | Some f -> $"history at {f}"
        | None -> "history (off — not saved)"

    let render (startIdx: int) =
        if history.Count = 0 then
            $"{where} (empty)"
        else
            let width = history.Count.ToString().Length

            let lines = [
                for i in startIdx .. history.Count - 1 ->
                    let n = (i + 1).ToString().PadLeft width
                    $"  {n}  {displayEntry history[i]}"
            ]

            String.concat "\n" ($"{where} ({history.Count} entries)" :: lines)

    match arg.Trim() with
    | "" -> render 0
    | a ->
        match Int32.TryParse a with
        | true, n when n > 0 -> render (max 0 (history.Count - n))
        | _ -> "#history takes a positive count — e.g. #history 20 (bare = all)"

/// the tty editor's key bindings, one source [D:repl-keys]: `#keys`
/// prints this list and docs/repl.md's key table carries the same keys
/// (a unit pin compares them). Each row: the keys, what they do
let keyBindings: (string list * string) list = [
    [ "Enter" ], "submit if complete, else start a new line; on an empty last line, submit anyway"
    [ "Alt+Enter" ], "start a multi-line entry; then Enter adds lines, and Alt+Enter or Enter on an empty line runs it"
    [ "Ctrl+J" ], "insert a newline"
    [ "Backspace" ], "delete back; in a line's leading spaces, back one indent level (4 columns)"
    [ "Left"; "Right" ], "move a character (across lines)"
    [ "Ctrl+Left"; "Ctrl+Right" ], "move a word"
    [ "Home"; "Ctrl+A" ], "start of the line"
    [ "End"; "Ctrl+E" ], "end of the line"
    [ "Up"; "Down" ], "move between lines; Up on the first line recalls history"
    [ "Tab" ], "complete the word under the cursor; in a continuation line's leading spaces, on one indent level"
    [ "Ctrl+R" ], "search history (fzf when installed)"
    [ "Ctrl+W"; "Ctrl+U"; "Ctrl+K" ], "cut back to the last space / to line start / to line end"
    [ "Ctrl+Y" ], "paste the last cut text, or the buffer last abandoned"
    [ "Esc"; "Ctrl+C" ], "abandon the whole buffer"
    [ "Ctrl+D" ], "exit on an empty buffer; delete or join otherwise"
    [ "F1" ], "show these bindings; the buffer stays as it was"
]

/// `#keys` [D:repl-keys]: the bindings in two aligned columns, the keys
/// dim at a tty (meta output), plain when piped; then the typed-newline
/// indentation note
let keysText (color: bool) : string =
    let keys = keyBindings |> List.map (fun (ks, _) -> String.concat " / " ks)
    let w = keys |> List.map String.length |> List.max

    let rows =
        List.map2
            (fun (k: string) (_, what) -> "  " + Types.Color.dim color (k.PadRight w) + "  " + what)
            keys
            keyBindings

    String.concat "\n" rows

// Ctrl+Left/Right navigation; '.' stays a separator here (unlike
// completion's wordStartAt) so field chains hop segment by segment
let private isWordChar (c: char) = Char.IsLetterOrDigit c || c = '_'

// completion's word rule delegates to Complete rather than keeping a
// copy — copies are how the two drift apart
let private wordStartAt (text: string) (pos: int) = Complete.wordStartAt text pos

// ---- history search [D:repl-quality]: fzf when present (the good
// path), a minimal built-in otherwise; never an "install fzf" message —
// behavior is defined either way. Returns the chosen line (the whole
// line replaces the buffer), or None on cancel (buffer unchanged).

let private fzfSearch (query: string) : string option =
    try
        let psi = Diagnostics.ProcessStartInfo((Contracts.locateTool "fzf").Value)

        // history lines are weir code, and weir's glyphs are fzf query
        // operators in its extended-search mode (`^` prefix-anchor vs
        // the force-PATH sigil, `|` OR vs the pipe, `$` suffix, `!`
        // negation) — typing `^ls` would exclude every `^ls …` entry.
        // Literal fuzzy matching is the correct default for searching
        // code, so extended mode is off here (correctness, not style);
        // fzf is last-flag-wins, so finderFlags can restore it with
        // `--extended`.
        psi.ArgumentList.Add "--no-extended"

        for f in config.FinderFlags do
            psi.ArgumentList.Add f

        if query <> "" then
            psi.ArgumentList.Add "--query"
            psi.ArgumentList.Add query

        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.UseShellExecute <- false // fzf draws its UI on /dev/tty directly
        use p = Diagnostics.Process.Start psi
        // feed history most-recent-first as one-line display forms (fzf
        // matches per line); the selection maps back to the full entry —
        // identical displays imply identical text, so the map is lossless
        let byDisplay = Collections.Generic.Dictionary<string, string>()

        // the selection can land before the feed completes (fzf exits on
        // Enter while lines still stream) — the feed's broken pipe is a
        // normal outcome, not a cancel; the selection is still whole on
        // stdout, so only the feed wears the guard [D:repl-quality]
        try
            for i in history.Count - 1 .. -1 .. 0 do
                let d = displayEntry history[i]

                // feed each unique line once, most-recent-first, so the
                // finder never lists a command twice [D:repl-history-dedup]
                // (erasedups already keeps history unique; this also holds
                // when dedup is off and for legacy duplicate display forms)
                if not (byDisplay.ContainsKey d) then
                    byDisplay[d] <- history[i]
                    p.StandardInput.WriteLine d

            p.StandardInput.Close()
        with :? IO.IOException ->
            ()

        let sel = p.StandardOutput.ReadToEnd().TrimEnd('\n', '\r')
        p.WaitForExit()

        // fzf (≥0.52) pushes the kitty keyboard protocol on the tty; a
        // quirky exit can leave it pushed, after which Ctrl+C arrives as
        // CSI-u data (\x1b[99;5u) instead of SIGINT, leaving the child
        // unkillable [D:binary-echo]. Pop unconditionally: popping an
        // empty stack is a no-op by the protocol's own spec.
        if not Console.IsOutputRedirected then
            Console.Out.Write "\x1b[<u"
            Console.Out.Flush()
        // exit 130 (Esc) -> cancel; only a clean selection replaces the line
        if p.ExitCode = 0 && sel <> "" then
            match byDisplay.TryGetValue sel with
            | true, entry -> Some entry
            | _ -> Some sel
        else
            None
    with _ ->
        None

// the fallback: incremental reverse substring search, most-recent-first,
// Esc cancels — sufficient because fzf is the good path
let private minimalSearch (query0: string) : string option =
    let mutable q = query0
    let mutable result = None
    let mutable searching = true

    let firstMatch () =
        seq { history.Count - 1 .. -1 .. 0 }
        |> Seq.map (fun i -> history[i])
        // the query may be the buffer as shown, lines joined
        // [D:repl-search-one-row]
        |> Seq.tryFind (fun h -> h.Contains q || (displayEntry h).Contains q)

    // the search line is ONE row [D:repl-search-one-row]: cut to the
    // terminal's width, so every render overwrites the last
    let render () =
        let m = firstMatch () |> Option.map displayEntry |> Option.defaultValue ""

        let width =
            try
                max 20 Console.WindowWidth
            with _ ->
                80

        let line = Text.StringBuilder()
        let mutable cells = 0

        for r in ($"(reverse-i-search)`{q}': {m}").EnumerateRunes() do
            let cw = CellWidth.ofRune r

            if cells + cw <= width - 2 then
                line.Append(r.ToString()) |> ignore
                cells <- cells + cw
            else
                cells <- width

        if cells >= width then
            line.Append '\u2026' |> ignore

        Console.Write $"\r{line}\x1b[K"

    render ()

    while searching do
        let k = ttyIo (fun () -> Console.ReadKey true)

        match k.Key with
        | ConsoleKey.Enter ->
            result <- firstMatch ()
            searching <- false
        | ConsoleKey.Escape ->
            result <- None
            searching <- false
        | ConsoleKey.Backspace ->
            if q.Length > 0 then
                q <- q.Substring(0, q.Length - 1)
                render ()
        | _ when k.KeyChar >= ' ' ->
            q <- q + string k.KeyChar
            render ()
        | _ -> ()

    Console.Write "\r\x1b[K"
    result

// ---- Tab's finder [D:tab-finder]: several candidates open fzf when it
// is there, and the listing otherwise [D:repl-quality]. Each candidate
// carries one preview line, read back by the headless --repl-preview.

/// what each candidate previews as: a kind, a tab, its subject. Set
/// once the help render exists; until then nothing previews
let private completionPreviewLines: (string list -> string list) ref =
    ref (List.map (fun _ -> "none\t"))

let private tabFinderReady () =
    config.TabFinder
    && Environment.GetEnvironmentVariable "WEIR_TAB_FINDER" <> "0"
    && not Console.IsOutputRedirected
    && not Console.IsInputRedirected
    && (Contracts.locateTool "fzf").IsSome

// one word of the command line fzf hands to a shell for its preview
// [D:fzf-preview-quoted]: the path weir runs from and the temporary
// file's are data, and in double quotes a shell still reads `$(…)` and
// backticks out of a directory's name. Single-quoted whole on POSIX,
// where nothing inside is read; cmd reads the line on Windows, and the
// double quotes it had stay
let previewWord (v: string) : string =
    if OperatingSystem.IsWindows() then
        "\"" + v + "\""
    else
        "'" + v.Replace("'", "'\\''") + "'"

let private completionFzf (candidates: string list) : string option =
    let previews = completionPreviewLines.Value candidates
    let file = Path.GetTempFileName()

    try
        try
            File.WriteAllLines(file, previews)
            let psi = Diagnostics.ProcessStartInfo((Contracts.locateTool "fzf").Value)
            // literal matching over code and names, as Ctrl+R [D:repl-quality]
            psi.ArgumentList.Add "--no-extended"

            if previews |> List.forall (fun p -> p.StartsWith "none\t") then
                psi.ArgumentList.Add "--preview-window"
                psi.ArgumentList.Add "hidden"

            let exe =
                match Environment.ProcessPath with
                | null -> "weir"
                | p -> p

            psi.ArgumentList.Add "--preview"
            psi.ArgumentList.Add(previewWord exe + " --repl-preview " + previewWord file + " {n}")

            for f in config.FinderFlags do
                psi.ArgumentList.Add f

            psi.RedirectStandardInput <- true
            psi.RedirectStandardOutput <- true
            psi.UseShellExecute <- false
            use p = Diagnostics.Process.Start psi

            try
                for c in candidates do
                    p.StandardInput.WriteLine c

                p.StandardInput.Close()
            with :? IO.IOException ->
                ()

            let sel = p.StandardOutput.ReadToEnd().TrimEnd('\n', '\r')
            p.WaitForExit()

            // the kitty keyboard pop, as Ctrl+R [D:binary-echo]
            Console.Out.Write "\x1b[<u"
            Console.Out.Flush()

            // only a line that was offered is inserted
            if p.ExitCode = 0 && List.contains sel candidates then
                Some sel
            else
                None
        with _ ->
            None
    finally
        try
            File.Delete file
        with _ ->
            ()

let private historySearch (query: string) : string option =
    if (Contracts.locateTool "fzf").IsSome then
        fzfSearch query
    else
        minimalSearch query

// is the buffer a complete statement? [D:repl-multiline] — the
// assembler answers structure (open brackets, pending bindings,
// dangling openers); a parse failure at the very end of the assembled
// text means "more input wanted". A mid-text failure is a real error
// and submits (the message shows) — the user is never trapped adding
// newlines.
// At the REPL a leading-space first line has no statement above to
// continue, so its indentation carries no meaning [D:windows-s2]: the
// whole buffer dedents by the first line's indent (relative structure
// inside the entry is preserved — a pasted indented block keeps its
// shape). Scripts are untouched; this is REPL input handling only.
let private dedentEntry (bufLines: string list) : string list =
    match bufLines |> List.tryFind (fun l -> l.Trim() <> "") with
    | Some first when first.Length > first.TrimStart(' ').Length ->
        let n = first.Length - (first.TrimStart ' ').Length

        bufLines
        |> List.map (fun (l: string) ->
            let indent = l.Length - (l.TrimStart ' ').Length
            l.Substring(min n indent))
    | _ -> bufLines

let private numberedCode (lines: string list) : (int * string) list =
    lines
    |> List.mapi (fun i l -> i + 1, l)
    |> List.filter (fun (_, raw) -> Assemble.classifyLine raw <> Assemble.LineKind.CommentOnly)
    |> List.map (fun (n, raw) -> n, Assemble.stripComment raw)

let private bufferComplete (bufLines: string list) : bool =
    let numbered = numberedCode (dedentEntry bufLines)

    if List.isEmpty numbered then
        true
    // weir strings are single-line: a line ending inside one can never
    // be completed by more input — submit (the parse error shows) rather
    // than trap the user growing an unfixable buffer
    elif bufLines |> List.exists Assemble.endsInsideString then
        true
    else
        match Assemble.assemble numbered with
        | Error _ -> false
        | Ok lls ->
            let r = {
                Statements.resolver currentEnv.Value with
                    AliasHead = currentAliasHead.Value
            }

            lls
            |> List.forall (fun ll ->
                match Parser.parseLineFull r ll.Text with
                | Ok _ -> true
                | Error f -> f.Col |> Option.forall (fun c -> c <= ll.Text.TrimEnd().Length))

/// a complete entry that still wants lines [D:repl-match-arms]: its last
/// statement is a match with cases unhandled, each arm of which parses
/// as the whole statement. Checked, never run
let private wantsArms (bufLines: string list) : bool =
    match Assemble.assemble (numberedCode (dedentEntry bufLines)) with
    | Error _ -> false
    | Ok lls ->
        let r = {
            Statements.resolver currentEnv.Value with
                AliasHead = currentAliasHead.Value
        }

        let check te ll =
            Statements.checkStatement false None (fun _ -> r) ModuleLoader.scriptOnlyImport te ll

        match List.rev lls with
        | [] -> false
        | last :: earlier ->
            let env =
                earlier
                |> List.rev
                |> List.fold
                    (fun te ll ->
                        match check te ll with
                        | Ok chk -> Check.withPendingAnonDefs chk.Env
                        | Error _ -> te)
                    currentEnv.Value

            match check env last with
            | Error d -> d.Message.Contains "match is not exhaustive; missing:"
            | Ok _ -> false

// the continuation prompt — the same DISPLAY width as the prompt in
// effect so column math is uniform across rows [D:repl-multiline]. One
// dim ellipsis [D:cont-marker], right-aligned, always present: a short
// custom prompt (`❯ `, two columns) still gets a continuation hint
// instead of blank, and the marker reads the same at every width. SGR
// is zero-width, so the display width stays `w`; dim fires at a colour
// tty only.
let mutable private contPrompt = "   … "

// type-ahead [D:repl-typeahead]: keys typed while the terminal was
// cooked — before the first prompt, or during an entry's evaluation (eval
// runs cooked [D:repl-isig]) — where ICRNL already turned Enter into
// '\n', the Ctrl+J force-newline key. Everything pending at each editor
// entry is drained here, a '\n' read back as Enter, and replayed ahead of
// live keys (across entries: an early line's Enter submits it, the rest
// feeds the next prompt).
let private typeAhead = Collections.Generic.Queue<ConsoleKeyInfo>()
let mutable private typeAheadCr = false

let private drainTypeAhead () =
    try
        while Console.KeyAvailable do
            let k = Console.ReadKey(intercept = true)

            // the LF of a CRLF is its CR's own: one Enter, not two
            if k.KeyChar = '\n' then
                if not typeAheadCr then
                    typeAhead.Enqueue(ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false))

                typeAheadCr <- false
            else
                typeAheadCr <- k.Key = ConsoleKey.Enter && k.KeyChar = '\r'
                typeAhead.Enqueue k
    with _ ->
        ()

/// a key the terminal reported in an extended encoding [D:csi-u-keys],
/// read off what follows its ESC: the kitty keyboard protocol's
/// `[ code ; mods u` and xterm's modifyOtherKeys `[ 27 ; mods ; code ~`.
/// A terminal left in such a mode by another program sends Shift+Tab,
/// Esc and Ctrl+letter this way, and .NET hands the bytes over undecoded.
/// The length consumed and the key — None for a report that is no press
/// (a release) or names no key the editor has
let csiKey (queued: string) : (int * ConsoleKeyInfo option) option =
    let m =
        Text.RegularExpressions.Regex.Match(queued, @"^\[(?:(\d+)(?::\d*)*(?:;(\d+)(?::(\d+))?)?u|27;(\d+);(\d+)~)")

    if not m.Success then
        None
    else
        let num (g: int) =
            if m.Groups[g].Success then int m.Groups[g].Value else 0

        let kitty = m.Groups[1].Success
        let code = if kitty then num 1 else num 5
        let mods = (max 1 (if kitty then num 2 else num 4)) - 1
        let release = kitty && num 3 = 3
        let shift, alt, ctrl = mods &&& 1 <> 0, mods &&& 2 <> 0, mods &&& 4 <> 0

        let key =
            // 0xE000–0xF8FF: the protocol's own codes for keys with no
            // character (Caps Lock, the keypad, media keys)
            if release || code <= 0 || code > 0x10FFFF || (code >= 0xE000 && code <= 0xF8FF) then
                None
            else
                let c = if code <= 0xFFFF then char code else '\000'

                match code with
                | 9 -> Some(ConsoleKeyInfo('\t', ConsoleKey.Tab, shift, alt, ctrl))
                | 13 -> Some(ConsoleKeyInfo('\r', ConsoleKey.Enter, shift, alt, ctrl))
                | 27 -> Some(ConsoleKeyInfo('\027', ConsoleKey.Escape, shift, alt, ctrl))
                | 8
                | 127 -> Some(ConsoleKeyInfo('\127', ConsoleKey.Backspace, shift, alt, ctrl))
                | _ when Char.IsAsciiLetter c ->
                    let shown =
                        if ctrl then char (code &&& 0x1f)
                        elif shift then Char.ToUpperInvariant c
                        else c

                    Some(ConsoleKeyInfo(shown, enum<ConsoleKey>(int (Char.ToUpperInvariant c)), shift, alt, ctrl))
                | _ when Char.IsAsciiDigit c -> Some(ConsoleKeyInfo(c, enum<ConsoleKey> code, shift, alt, ctrl))
                | _ when code >= 32 && code <= 0xFFFF && not (Char.IsControl c) && not ctrl ->
                    Some(ConsoleKeyInfo(c, enum<ConsoleKey> 0, shift, alt, ctrl))
                | _ -> None

        Some(m.Length, key)

// a bracketed paste [D:repl-bracketed-paste]: the text between the
// terminal's `ESC [ 200 ~` and `ESC [ 201 ~`, handed to the editor whole
// behind one key that no keyboard sends
let mutable private pasted: string option = None

let private pasteKey =
    ConsoleKeyInfo('\000', ConsoleKey.NoName, false, false, false)

/// the bracketed-paste switch: on while the editor reads, off before
/// anything else owns the terminal — and before the newline that ends
/// the entry, so what the entry prints follows that newline directly
let mutable private pasteMode = false

let private bracketedPaste (on: bool) =
    if not (OperatingSystem.IsWindows()) && pasteMode <> on then
        pasteMode <- on
        Console.Write(if on then "\027[?2004h" else "\027[?2004l")

/// the paste's text, read up to its end marker; a paste whose marker
/// never comes ends where the input does
let private readPaste () : string =
    let text = Text.StringBuilder()
    let fin = "\027[201~"
    let mutable idle = 0
    let mutable fin' = false

    while not fin' && idle < 200 do
        if typeAhead.Count > 0 || ttyIo (fun () -> Console.KeyAvailable) then
            idle <- 0

            let k =
                if typeAhead.Count > 0 then
                    typeAhead.Dequeue()
                else
                    ttyIo (fun () -> Console.ReadKey(intercept = true))

            // a CR stays a CR here: pasteLines reads CRLF as one line end
            text.Append(
                if k.Key <> ConsoleKey.Enter then k.KeyChar
                elif k.KeyChar = '\n' then '\n'
                else '\r'
            )
            |> ignore

            if
                k.KeyChar = '~'
                && text.Length >= fin.Length
                && text.ToString(text.Length - fin.Length, fin.Length) = fin
            then
                text.Length <- text.Length - fin.Length
                fin' <- true
        else
            idle <- idle + 1
            Threading.Thread.Sleep 5

    text.ToString()

/// a paste as buffer lines: line ends of any kind are newlines, a tab is
/// four columns, no other control character survives, and the newlines
/// that end it are dropped
let pasteLines (text: string) : string list =
    text.Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").TrimEnd('\n').Split '\n'
    |> Array.map (String.filter (Char.IsControl >> not))
    |> List.ofArray

/// a paste's lines as they land at the cursor [D:repl-paste-indent];
/// `before` is the cursor's line up to the cursor. Every line after the
/// first takes the indent the cursor's line has — pasted at an indented
/// prompt, the second line used to land at column 0, outside the block
/// the first went into. Pasted onto a blank line, the lines also lose
/// the indentation they share, so a block copied from a file keeps its
/// shape and nothing more
let pasteAt (before: string) (parts: string list) : string list =
    let widthOf (l: string) = l.Length - l.TrimStart(' ').Length
    let wholeLines = before.Trim() = ""

    let shared =
        if wholeLines then
            match parts |> List.filter (fun l -> l.Trim() <> "") with
            | [] -> 0
            | written -> written |> List.map widthOf |> List.min
        else
            0

    let indent = String(' ', (if wholeLines then before.Length else widthOf before))

    match parts with
    | [] -> [ "" ]
    | first :: rest ->
        first.Substring(min shared first.Length)
        :: (rest
            |> List.map (fun l ->
                if l.Trim() = "" then
                    ""
                else
                    indent + l.Substring(min shared l.Length)))

let rec private readKey () =
    let k =
        if typeAhead.Count > 0 then
            typeAhead.Dequeue()
        else
            ttyIo (fun () -> Console.ReadKey(intercept = true))

    // an ESC with an extended key report queued behind it is that key
    // [D:csi-u-keys]; no waiting, as for the other ESC tails
    // [D:repl-esc-enter]
    if k.Key <> ConsoleKey.Escape then
        k
    else
        while ttyIo (fun () -> Console.KeyAvailable) do
            typeAhead.Enqueue(ttyIo (fun () -> Console.ReadKey(intercept = true)))

        match
            csiKey (
                typeAhead
                |> Seq.truncate 24
                |> Seq.map (fun q -> q.KeyChar)
                |> Array.ofSeq
                |> String
            )
        with
        | Some(n, key) ->
            for _ in 1..n do
                typeAhead.Dequeue() |> ignore

            match key with
            | Some decoded -> decoded
            | None -> readKey ()
        | None when
            typeAhead
            |> Seq.truncate 5
            |> Seq.map (fun q -> q.KeyChar)
            |> Array.ofSeq
            |> String
                =
                "[200~"
            ->
            for _ in 1..5 do
                typeAhead.Dequeue() |> ignore

            pasted <- Some(readPaste ())
            pasteKey
        | None -> k

/// what a statement binds, through the step every front end shares
/// [D:statement-exec]: the values after it and the names it made; a
/// statement that binds nothing leaves the values as they were
let private boundBy (values: Eval.Env) (kind: Statements.CheckedKind) : Eval.Env * (string * Eval.Value) list =
    match Script.bindStatement values kind with
    | Script.Binds(bound, names) -> bound, names
    | Script.Runs _
    | Script.Declares -> values, []

/// after a bare Esc: is an Enter already queued behind it? Alt+Enter is
/// ESC CR, and .NET reads a lone ESC as Escape when the CR is not in its
/// buffer yet — a paste or a real Alt+Enter has it queued. No waiting: a
/// human's Esc then Enter abandons [D:repl-esc-enter]. A key that is not
/// Enter stays queued for the editor
let private escThenEnter () : bool =
    let next =
        if typeAhead.Count > 0 then
            Some(typeAhead.Peek())
        elif ttyIo (fun () -> Console.KeyAvailable) then
            let k = ttyIo (fun () -> Console.ReadKey(intercept = true))
            typeAhead.Enqueue k
            Some k
        else
            None

    match next with
    | Some k when k.Key = ConsoleKey.Enter || k.KeyChar = '\r' ->
        typeAhead.Dequeue() |> ignore
        true
    | _ -> false

/// the length of the F1 sequence tail (what follows its ESC) that
/// `queued` starts with, if any [D:repl-f1-keys]
let f1Tail (queued: string) : int option =
    [ "OP"; "[11~"; "[[A" ]
    |> List.tryFind (fun t -> queued.StartsWith(t, StringComparison.Ordinal))
    |> Option.map String.length

/// after a bare Esc: is the rest of an F1 sequence already queued
/// behind it (SS3 `O P`, `[ 1 1 ~`, the Linux console's `[ [ A`)? The
/// fallback for when .NET hands the bytes over undecoded — consumed and
/// read as F1, so an F1 never abandons or inserts [D:repl-f1-keys]. No
/// waiting, as for escThenEnter [D:repl-esc-enter]; anything else stays
/// queued
let private escF1Tail () : bool =
    while ttyIo (fun () -> Console.KeyAvailable) do
        typeAhead.Enqueue(ttyIo (fun () -> Console.ReadKey(intercept = true)))

    match
        f1Tail (
            typeAhead
            |> Seq.truncate 4
            |> Seq.map (fun k -> k.KeyChar)
            |> Array.ofSeq
            |> String
        )
    with
    | Some n ->
        for _ in 1..n do
            typeAhead.Dequeue() |> ignore

        true
    | None -> false

// the session's own continuation text [D:continuation-prompt]; None is
// the default mark
let mutable private contText: string option = None

// the continuation prompt is as wide as the prompt, whatever it says
// [D:continuation-prompt]: the editor's column math counts one width for
// every row. Shorter text sits at the right, as the default mark does;
// longer text is cut to the width, its colour dropped with the cut
let private deriveContPromptOf (own: string option) (w: int) =
    let on = Types.Color.onStdout.Value

    let text =
        match own with
        | Some t -> sanitizePromptForTest t
        | None -> Types.Color.dim on "∙ "

    let width = visibleWidth text

    if w <= 0 then
        ""
    elif width <= w then
        String(' ', w - width) + text
    else
        // cut between whole characters as the terminal draws them — a
        // joined emoji or a flag is several code points and one cell pair —
        // and measure what is kept as one string, the way the prompt is
        // measured, never as a sum of its parts
        let plain = ReplColor.stripAnsi text
        let elements = Globalization.StringInfo.GetTextElementEnumerator plain
        let mutable cut = ""
        let mutable go = true

        while go && elements.MoveNext() do
            let next = cut + elements.GetTextElement()

            if visibleWidth next <= w then cut <- next else go <- false

        String(' ', w - visibleWidth cut) + cut

// a session with redirected input keeps the default mark, as it keeps
// the default prompt [D:session-prompt]
let private deriveContPrompt (w: int) =
    deriveContPromptOf (if Console.IsInputRedirected then None else contText) w

/// the continuation text seam for tests [D:continuation-prompt]
let deriveContPromptOfForTest = deriveContPromptOf

let deriveContPromptForTest = deriveContPrompt

// the live editor's repaint hook for SIGWINCH (full repaint on resize;
// best-effort — the climb to the region top uses pre-resize wrap math)
let private activeRedraw: (unit -> unit) option ref = ref None

/// returns None on EOF (Ctrl+D at an empty buffer); Some entry (lines
/// joined with \n) otherwise. The buffer is two-dimensional
/// [D:repl-multiline]: a list of lines plus a (row, col) cursor; the
/// horizontal machinery applies per line unchanged.
let private readLineTty () : string option =
    let lines = ResizeArray<Text.StringBuilder>()
    lines.Add(Text.StringBuilder())
    let mutable row = 0
    let mutable col = 0
    let mutable histIdx = history.Count // one past the end = the new entry
    // what each visited entry looks like now [D:repl-history-edits]: the
    // new entry's text and any recalled entry edited in place, kept while
    // this prompt is open so moving away and back loses nothing
    let edited = System.Collections.Generic.Dictionary<int, string>()

    let shownAt (i: int) =
        match edited.TryGetValue i with
        | true, t -> t
        | _ -> if i = history.Count then "" else history[i]
    // display rows between the region top and the cursor at the last
    // paint — the way back up through wraps
    let mutable lastCursorDisplay = 0
    let mutable unpainted = false
    // composing [D:repl-compose]: an asked-for newline or a pasted block
    // set it, a recalled entry clears it
    let mutable asked = false
    let mutable draftAsked = false

    let termWidth () =
        try
            max 20 Console.WindowWidth
        with _ ->
            80

    let termHeight () =
        try
            let h = Console.WindowHeight
            if h < 4 then Int32.MaxValue else h
        with _ ->
            Int32.MaxValue

    // the first buffer line painted [D:repl-tall-buffer]: a buffer taller
    // than the terminal shows the window of lines around the cursor
    let mutable viewTop = 0
    // the whole buffer, window or not: the paint an entry leaves behind
    let mutable paintAll = false

    // where `t`'s first `upto` units end on screen at width w, the prompt
    // before them: (display row, column), in CELLS [D:repl-cell-math] — a
    // wide character takes two and wraps whole, a combining mark none.
    // Column w is the wrap-pending cell: the row is full and the
    // terminal has not moved on, which a line filling its final row
    // exactly and the \r\n emission agree about
    let endPos (w: int) (t: string) (upto: int) : struct (int * int) =
        let mutable r = promptWidth / w
        let mutable x = promptWidth % w

        if x = 0 && r > 0 then
            r <- r - 1
            x <- w

        let mutable i = 0

        while i < upto do
            let c = t[i]

            let cw, n =
                // the common case first: below the combining marks every
                // character is one cell
                if c < '\u0300' then
                    1, 1
                elif Char.IsHighSurrogate c && i + 1 < t.Length && Char.IsLowSurrogate t[i + 1] then
                    CellWidth.ofRune (Text.Rune(c, t[i + 1])), 2
                elif Char.IsSurrogate c then
                    1, 1
                else
                    CellWidth.ofRune (Text.Rune c), 1

            if cw > 0 && x + cw > w then
                r <- r + 1
                x <- 0

            x <- x + cw
            i <- i + n

        struct (r, x)

    // display rows a buffer line occupies at width w (prompt included)
    // a string, not the builder: indexing a builder walks its chunks, and
    // a long typed line has hundreds [D:repl-cell-math]
    let dispRows (w: int) (t: string) =
        let struct (r, _) = endPos w t t.Length
        r + 1

    // (display-row offset from region top, display column) of the
    // cursor. At an exact wrap boundary ((6+col) % w = 0) the logical
    // column has two screen positions [D:windows-findings]: mid-line the
    // true one is the start of the next row (that row exists — more text
    // is painted on it); at end of line it is the wrap-pending cell (the
    // terminal never wrapped, so the next row does not exist) — the last
    // column, named explicitly rather than emitted as an off-screen w
    // for the terminal to clamp (the clamp paints two logical columns at
    // one cell, and the crossing then jumps two)
    let cursorDisplay (w: int) =
        let mutable above = 0

        for i in viewTop .. row - 1 do
            above <- above + dispRows w (lines[i].ToString())

        let struct (r, x) = endPos w (lines[row].ToString()) col

        if x = w then
            if col < lines[row].Length then
                above + r + 1, 0
            else
                above + r, w - 1
        else
            above + r, x

    let cur () = lines[row]

    // the editor moves and deletes by code point [D:str-code-points]: a
    // surrogate pair (an emoji) is one step, never split
    let pairAt (t: Text.StringBuilder) (i: int) =
        i >= 1
        && i < t.Length
        && Char.IsHighSurrogate t[i - 1]
        && Char.IsLowSurrogate t[i]

    let stepBack () =
        if pairAt (cur ()) (col - 1) then 2 else 1

    let stepFwd () =
        if pairAt (cur ()) (col + 1) then 2 else 1

    // a column carried across lines (Up/Down) lands on a boundary
    let snapCol (c: int) =
        let c = min c (cur().Length)
        if pairAt (cur ()) c then c - 1 else c

    let wordLeft (t: string) =
        let mutable p = col

        while p > 0 && not (isWordChar t[p - 1]) do
            p <- p - 1

        while p > 0 && isWordChar t[p - 1] do
            p <- p - 1

        p

    let redraw () =
        // region repaint [D:repl-multiline]: climb to the region top (the
        // tracked cursor offset), clear to screen end, repaint every line
        // with its prompt, reposition by display-row math. The colorizer
        // applies per line [D:repl-color] — buffers never hold escapes,
        // so the math stays plain-text.
        let w = termWidth ()
        let out = Text.StringBuilder()
        out.Append '\r' |> ignore

        if lastCursorDisplay > 0 then
            out.Append $"\x1b[{lastCursorDisplay}A" |> ignore

        out.Append "\x1b[J" |> ignore

        let env = currentEnv.Value
        let isKnown = knownIn env

        // the lines to paint [D:repl-tall-buffer]: all of them when they
        // fit (or when the entry is being left behind); otherwise the
        // window that keeps the cursor's line on screen, moved only as
        // far as the cursor pushes it
        let rowsOf = [| for i in 0 .. lines.Count - 1 -> dispRows w (lines[i].ToString()) |]

        let room =
            if paintAll then
                Int32.MaxValue
            else
                max 1 (termHeight () - 1)

        let viewBot =
            if Array.sum rowsOf <= room then
                viewTop <- 0
                lines.Count - 1
            else
                viewTop <- min viewTop row

                let span a b =
                    let mutable n = 0

                    for i in a..b do
                        n <- n + rowsOf[i]

                    n

                while viewTop < row && span viewTop row > room do
                    viewTop <- viewTop + 1

                let mutable bot = row

                while bot < lines.Count - 1 && span viewTop (bot + 1) <= room do
                    bot <- bot + 1

                bot

        let mutable totalRows = 0

        // the dedent's third consumer [D:windows-s3]: head verdicts run
        // on the dedented text (what will parse), painted back behind the
        // typed prefix — bufferComplete, submission, and the colorizer
        // must share one dedent or the verdict and the paint split
        let bufTexts = [ for i in 0 .. lines.Count - 1 -> lines[i].ToString() ]
        let dedented = dedentEntry bufTexts

        for i in viewTop..viewBot do
            let text = bufTexts[i]
            let ded = dedented[i]

            let painted =
                if Types.Color.onStdout.Value then
                    let dedentPrefix = text.Substring(0, text.Length - ded.Length)

                    // a one-shot `#infer let x = <src>` colors as the
                    // `let x = <src>` statement it wraps [D:infer-one-shot]:
                    // colorizing the whole line let the leading `#infer`
                    // hide the source's known names — so paint `#infer `
                    // plain and colorize the rest as that statement
                    match Complete.inferLetStrip ded with
                    | Some off ->
                        dedentPrefix
                        + ded.Substring(0, off)
                        + colorizeSession isKnown (ded.Substring off)
                    | None -> dedentPrefix + colorizeSession isKnown ded
                else
                    text

            let p0 =
                // the status tint [D:red-prompt] — zero-width dressing;
                // every width computation keeps counting promptWidth.
                // A #session prompt owns its colors, so the tint applies
                // to the default prompt only [D:session-prompt]
                if lastErrored && promptProvider.IsNone then
                    Types.Color.red Types.Color.onStdout.Value prompt
                else
                    prompt

            out.Append(if i = 0 then p0 else contPrompt).Append painted |> ignore

            totalRows <- totalRows + rowsOf[i]

            if i < viewBot then
                out.Append "\r\n" |> ignore

        // the paint leaves the cursor at the end of the last line; walk
        // back up to the (row, col) target
        let curDisplay, curCol = cursorDisplay w
        let up = totalRows - 1 - curDisplay

        if up > 0 then
            out.Append $"\x1b[{up}A" |> ignore

        out.Append '\r' |> ignore

        if curCol > 0 then
            out.Append $"\x1b[{curCol}C" |> ignore

        Console.Write(out.ToString())
        lastCursorDisplay <- curDisplay

    activeRedraw.Value <- Some redraw
    redraw ()

    let bufText () =
        String.Join("\n", lines |> Seq.map (fun sb -> sb.ToString()))

    // an abandoned buffer that holds text goes to the ring, so Ctrl+Y
    // brings it back [D:repl-abandon-yank]
    let keepAbandoned () =
        let text = bufText ()

        if text.Trim() <> "" then
            killRing <- text

    let setBuffer (entry: string) =
        lines.Clear()
        viewTop <- 0
        asked <- false

        for l in entry.Split '\n' do
            lines.Add(Text.StringBuilder(l: string))

        row <- lines.Count - 1
        col <- lines[row].Length
        redraw ()

    // split the current line at the cursor — Enter-on-incomplete and the
    // Alt+Enter / Ctrl+J force share it. A typed newline carries the split
    // line's leading whitespace, one level more after a body opener; one
    // with input already queued behind it
    // (a paste) stays plain so the block keeps its own indent
    // [D:repl-autoindent]
    let insertNewline () =
        let line = cur().ToString()
        let tail = line.Substring col
        cur().Remove(col, cur().Length - col) |> ignore

        let queued = typeAhead.Count > 0 || ttyIo (fun () -> Console.KeyAvailable)

        let indent, tail =
            if queued then
                "", tail
            else
                let before = line.Substring(0, col)

                let carried =
                    before.Substring(0, before.Length - before.TrimStart([| ' '; '\t' |]).Length)
                // smart indent: one level more after a body opener
                (if Assemble.opensIndentedBody before then
                     carried + "    "
                 else
                     carried),
                tail.TrimStart([| ' '; '\t' |])

        lines.Insert(row + 1, Text.StringBuilder(indent + tail))
        row <- row + 1
        col <- indent.Length

        redraw ()

    // park the cursor at the buffer's end, inside the window
    let toWindowEnd () =
        row <- lines.Count - 1
        col <- lines[row].Length
        redraw ()

    // leave the entry behind: the whole buffer painted, the cursor at its
    // end — a tall one scrolls into the terminal's own history
    // [D:repl-tall-buffer]
    let toEnd () =
        paintAll <- true
        toWindowEnd ()
        paintAll <- false

    let below (print: unit -> unit) =
        // park at the region end so the list prints below
        // the buffer — but the tracked (row, col) must
        // survive: toEnd() mutates them, and without the
        // restore the repaint would leave the real cursor
        // at end-of-buffer, past any text after the cursor,
        // so a second Tab would complete from the wrong
        // place [D:windows-findings]
        let keepRow, keepCol = row, col
        toWindowEnd ()
        Console.WriteLine()
        print ()
        row <- keepRow
        col <- keepCol
        lastCursorDisplay <- 0
        redraw ()

    // F1 [D:repl-f1-keys]: #keys' text below the buffer, then the
    // prompt and the whole buffer repainted with the cursor where it was
    // (the Tab listing's park-and-restore)
    let showKeys () =
        below (fun () -> Console.WriteLine(keysText Types.Color.onStdout.Value))

    let mutable result: string option option = None

    let deleteOrEof () =
        if lines.Count = 1 && lines[0].Length = 0 then
            bracketedPaste false
            Console.WriteLine()
            result <- Some None // EOF
        elif col < cur().Length then
            cur().Remove(col, stepFwd ()) |> ignore // readline delete-char
            redraw ()
        elif row < lines.Count - 1 then
            // delete at line end joins the next line
            cur().Append(lines[row + 1].ToString()) |> ignore
            lines.RemoveAt(row + 1)
            redraw ()

    // a slow child's exit can leave the terminal cooked (ICRNL on)
    // behind .NET's cached config — every later Enter then arrives as
    // '\n', the force-newline key, and the buffer can never submit
    // again. Re-assert the known-good raw mode at editor entry; the
    // caller flags the editor active so the watchdog holds it
    // [D:repl-cooked-trap].
    Term.reassert ()
    Term.startWatchdog ()
    drainTypeAhead ()

    // the tool's own values are cached for one edit [D:sig-dynamic-complete]
    DynComplete.clearCache ()

    let composing () = asked && lines.Count > 1

    let submit () =
        let text = bufText ()
        toEnd ()
        bracketedPaste false
        Console.WriteLine()
        result <- Some(Some text)

    bracketedPaste true

    try
        while result.IsNone do
            let k = readKey ()
            Term.snapshot ()
            let ctrl = k.Modifiers.HasFlag ConsoleModifiers.Control
            let alt = k.Modifiers.HasFlag ConsoleModifiers.Alt

            // characters a paste left unpainted show before anything acts on
            // the line [D:repl-paste-repaint]
            if
                unpainted
                && (ctrl
                    || alt
                    || k.KeyChar < ' '
                    || k.KeyChar = '\x7f'
                    || k.Key = ConsoleKey.Backspace
                    || k.Key = ConsoleKey.Delete)
            then
                unpainted <- false
                redraw ()

            match k.Key with
            | ConsoleKey.NoName when pasted.IsSome ->
                // a paste is text, never keys [D:repl-bracketed-paste]: its
                // newlines break lines and submit nothing
                let before = cur().ToString().Substring(0, col)
                let parts = pasteAt before (pasteLines pasted.Value)
                pasted <- None
                let tail = cur().ToString().Substring col
                cur().Remove(col, cur().Length - col).Append(parts.Head) |> ignore

                for l in parts.Tail do
                    row <- row + 1
                    lines.Insert(row, Text.StringBuilder(l: string))

                col <- cur().Length
                cur().Append tail |> ignore
                asked <- asked || not parts.Tail.IsEmpty
                unpainted <- false
                redraw ()
            // Alt+Enter opens a composed entry with a newline, whatever
            // the statement's state, and pressed again submits it; Ctrl+J
            // is always the newline [D:repl-compose]
            | ConsoleKey.Enter when alt && composing () -> submit ()
            | ConsoleKey.Enter when alt ->
                asked <- true
                insertNewline ()
            | _ when k.KeyChar = '\n' ->
                asked <- true
                insertNewline ()
            // composing, Enter is the newline; on an empty last line it
            // submits [D:repl-compose]
            | ConsoleKey.Enter when composing () && not (row = lines.Count - 1 && cur().ToString().Trim() = "") ->
                insertNewline ()
            | ConsoleKey.Enter ->
                // submit when the statement is complete; grow the buffer when
                // it is not — the parser's own answer, not an approximation
                let text = bufText ()
                let bufList = lines |> Seq.map (fun sb -> sb.ToString()) |> List.ofSeq

                // blank-line escape [D:windows-s2]: Enter on an empty final
                // line closes a pending buffer even when incomplete — the
                // parse error shows and the input is kept, instead of Ctrl+C
                // being the only (input-losing) way out of an uncompletable
                // state. Scripts unchanged: blanks are transparent there.
                // Alt+Enter/Ctrl+J never trigger it (deliberate newlines).
                let blankEscape =
                    row = lines.Count - 1
                    && cur().ToString().Trim() = ""
                    && bufList |> List.exists (fun l -> l.Trim() <> "")

                // a match short of arms takes the next one
                // [D:repl-match-arms]; the empty last line still submits
                // it, error and all
                let moreArms =
                    not blankEscape
                    && row = lines.Count - 1
                    && col = cur().Length
                    && bufferComplete bufList
                    && wantsArms bufList

                if (bufferComplete bufList || blankEscape) && not moreArms then
                    toEnd ()
                    bracketedPaste false
                    Console.WriteLine()
                    result <- Some(Some text)
                else
                    insertNewline ()
            // some terminals deliver control chords as bare KeyChars —
            // match the codes as well as the (Key, Modifier) pairs
            | _ when k.KeyChar = '' -> deleteOrEof ()
            | _ when k.KeyChar = '' ->
                keepAbandoned ()
                toEnd ()
                bracketedPaste false
                Console.WriteLine "^C"
                result <- Some(Some "")
            | ConsoleKey.D when ctrl -> deleteOrEof ()
            | ConsoleKey.C when ctrl ->
                // abandon the whole buffer, keep the session
                keepAbandoned ()
                toEnd ()
                bracketedPaste false
                Console.WriteLine "^C"
                result <- Some(Some "")
            | ConsoleKey.Escape when escThenEnter () ->
                // Alt+Enter whose two bytes the terminal read apart (a
                // loaded box): Alt+Enter, not an abandon [D:repl-esc-enter]
                if composing () then
                    submit ()
                else
                    asked <- true
                    insertNewline ()
            | ConsoleKey.Escape when escF1Tail () -> showKeys ()
            | ConsoleKey.F1 -> showKeys ()
            | ConsoleKey.Escape ->
                // Esc mid-buffer: abandon the whole buffer [D:repl-multiline]
                keepAbandoned ()
                toEnd ()
                bracketedPaste false
                Console.WriteLine()
                result <- Some(Some "")
            | ConsoleKey.R when ctrl ->
                // history search [D:repl-quality]: the selection replaces the
                // whole buffer (an entry is a statement, not an insertion); a
                // cancel leaves the buffer untouched. The search is a second
                // reader of the tty, so the paste mode goes off for it
                // [D:repl-bracketed-paste]
                bracketedPaste false

                // the search line takes a row of its own below the buffer
                // and gives it back [D:repl-search-one-row]
                let keepRow, keepCol = row, col
                toWindowEnd ()
                Console.Write "\r\n"
                let found = historySearch (displayEntry (bufText ()))
                Console.Write "\x1b[1A"

                (match found with
                 | Some entry -> setBuffer entry
                 | None ->
                     row <- keepRow
                     col <- keepCol
                     redraw ())

                bracketedPaste true
            | ConsoleKey.Backspace ->
                if col > 0 && cur().ToString(0, col) |> Seq.forall ((=) ' ') then
                    // an all-space prefix dedents one level, to the previous
                    // multiple of 4 [D:repl-autoindent]
                    let n = col - (col - 1) / 4 * 4
                    cur().Remove(col - n, n) |> ignore
                    col <- col - n
                    redraw ()
                elif col > 0 then
                    let n = stepBack ()
                    cur().Remove(col - n, n) |> ignore
                    col <- col - n
                    redraw ()
                elif row > 0 then
                    // backspace at line start joins the previous line
                    let prevLen = lines[row - 1].Length
                    lines[row - 1].Append(cur().ToString()) |> ignore
                    lines.RemoveAt row
                    row <- row - 1
                    col <- prevLen
                    redraw ()
            | ConsoleKey.LeftArrow when ctrl ->
                // readline word-wise: skip separators, then the word
                col <- wordLeft (cur().ToString())
                redraw ()
            | ConsoleKey.RightArrow when ctrl ->
                let t = cur().ToString()
                let mutable p = col

                while p < t.Length && not (isWordChar t[p]) do
                    p <- p + 1

                while p < t.Length && isWordChar t[p] do
                    p <- p + 1

                col <- p
                redraw ()
            | ConsoleKey.LeftArrow ->
                if col > 0 then
                    col <- col - stepBack ()
                    redraw ()
                elif row > 0 then
                    row <- row - 1
                    col <- lines[row].Length
                    redraw ()
            | ConsoleKey.RightArrow ->
                if col < cur().Length then
                    col <- col + stepFwd ()
                    redraw ()
                elif row < lines.Count - 1 then
                    row <- row + 1
                    col <- 0
                    redraw ()
            | ConsoleKey.Home ->
                col <- 0
                redraw ()
            | ConsoleKey.End ->
                col <- cur().Length
                redraw ()
            | ConsoleKey.A when ctrl ->
                col <- 0
                redraw ()
            | ConsoleKey.E when ctrl ->
                col <- cur().Length
                redraw ()
            | ConsoleKey.U when ctrl ->
                // kill to line start → the ring [D:repl-killring]
                if col > 0 then
                    killRing <- cur().ToString().Substring(0, col)
                    cur().Remove(0, col) |> ignore
                    col <- 0
                    redraw ()
            | ConsoleKey.K when ctrl ->
                // kill to line end → the ring [D:repl-killring]
                if col < cur().Length then
                    killRing <- cur().ToString().Substring(col)
                    cur().Remove(col, cur().Length - col) |> ignore
                    redraw ()
            | ConsoleKey.W when ctrl ->
                // kill back to the previous white space → the ring
                // [D:repl-killring]: the shell's word, so a path or a flag
                // goes whole [D:repl-word-rubout]
                let t = cur().ToString()
                let mutable p = col

                while p > 0 && Char.IsWhiteSpace t[p - 1] do
                    p <- p - 1

                while p > 0 && not (Char.IsWhiteSpace t[p - 1]) do
                    p <- p - 1

                if p < col then
                    killRing <- t.Substring(p, col - p)
                    cur().Remove(p, col - p) |> ignore
                    col <- p
                    redraw ()
            | ConsoleKey.Y when ctrl ->
                // yank the ring at the cursor [D:repl-killring]; an abandoned
                // buffer comes back with its lines [D:repl-abandon-yank]
                if killRing <> "" then
                    let parts = killRing.Split '\n'
                    let tail = cur().ToString().Substring col
                    cur().Remove(col, cur().Length - col).Append(parts[0]) |> ignore

                    for l in parts[1..] do
                        row <- row + 1
                        lines.Insert(row, Text.StringBuilder(l: string))

                    col <- cur().Length
                    cur().Append tail |> ignore
                    asked <- asked || parts.Length > 1
                    redraw ()
            | ConsoleKey.UpArrow ->
                // Up moves within the buffer; history only from the first
                // line (the fish/ipython convention; Ctrl+R is the explicit
                // path)
                if row > 0 then
                    row <- row - 1
                    col <- snapCol col
                    redraw ()
                elif histIdx > 0 then
                    edited[histIdx] <- bufText ()

                    if histIdx = history.Count then
                        draftAsked <- asked

                    histIdx <- histIdx - 1
                    setBuffer (shownAt histIdx)
            | ConsoleKey.DownArrow ->
                // Down within the buffer; at the last line, forward through
                // history only while already browsing it — a fresh buffer's
                // last line is a no-op (Up's asymmetry) [D:repl-multiline]
                if row < lines.Count - 1 then
                    row <- row + 1
                    col <- snapCol col
                    redraw ()
                elif histIdx < history.Count then
                    edited[histIdx] <- bufText ()
                    histIdx <- histIdx + 1
                    setBuffer (shownAt histIdx)

                    // the draft comes back composed if it left composed
                    if histIdx = history.Count then
                        asked <- draftAsked
            | ConsoleKey.Tab when row > 0 && cur().ToString().Substring(0, col).Trim() = "" ->
                // in a continuation line's leading blanks Tab is the indent
                // key: on to the next multiple of 4, as Backspace goes back
                // to the previous one [D:repl-tab-indent]
                let stop = (col / 4 + 1) * 4
                cur().Insert(col, String(' ', stop - col)) |> ignore
                col <- stop
                redraw ()
            | ConsoleKey.Tab ->
                // completion operates on the current line (per-line machinery)
                let text = cur().ToString()
                let ws = wordStartAt text col
                // suggest's contract: text ends at the cursor — the tail
                // past it must not leak into the word (a typed closer like
                // ` })` would join the prefix and kill every match);
                // insertion below re-attaches the tail
                let sigil =
                    if ws >= 2 && text.Substring(ws - 2, 2) = "$@" then
                        2
                    elif ws >= 1 && ws <= text.Length && text[ws - 1] = '$' then
                        1
                    else
                        0

                let notes = ResizeArray<string>()

                let suggestions =
                    // a `$` that is literal text — the buffer's lines above
                    // decide the district [D:argv-splice-complete]
                    if
                        sigil > 0
                        && Complete.dollarLiteral
                            [| for i in 0 .. row - 1 -> lines[i].ToString() |]
                            (text.Substring(0, ws - sigil))
                    then
                        []
                    else
                        // the session entry: alias heads join the head-slot pool
                        // [D:command-head-alias]; the session values feed the
                        // map-key slot [D:value-key-complete]; the whole entry up
                        // to the cursor is the context [D:entry-complete] —
                        // earlier statements' bindings join the env, and a
                        // `head.`/`_.` word repairs over its whole statement
                        // the tool's own values [D:sig-dynamic-complete]: a child
                        // bounded by the timeout and the next key, which stays
                        // queued for the editor
                        let all =
                            Sigs.suggestEntryWith
                                (Some {
                                    Run =
                                        DynComplete.ask (fun () ->
                                            typeAhead.Count > 0 || ttyIo (fun () -> Console.KeyAvailable))
                                    Note = notes.Add
                                })
                                currentAliases.Value
                                currentVals.Value
                                currentEnv.Value
                                (dedentEntry (List.init row (fun i -> lines[i].ToString()) @ [ text.Substring(0, col) ]))
                                (text.Substring(0, col))
                                ws

                        // a directive is only a whole entry's first line
                        // [D:repl-directives]: a continuation line offers none
                        // an offer is inserted verbatim: one carrying a control
                        // character (a newline submits a statement, an escape
                        // repaints) is never offered, whatever produced it
                        let offered = all |> List.filter (fun c -> not (c |> Seq.exists Char.IsControl))

                        // in a `$$<<<` body or a yaml block a `$` names a binding
                        // only [D:env-sigil]: no variable is offered where the
                        // checker would refuse it
                        let offered =
                            if
                                sigil = 1
                                && Complete.dollarBindingOnly
                                    [| for i in 0 .. row - 1 -> lines[i].ToString() |]
                                    (text.Substring(0, ws - sigil))
                            then
                                offered |> List.filter (fun c -> not (Ast.isEnvName c))
                            else
                                offered

                        // in a comment or a block's body the word is text
                        // [D:complete-outside-names]
                        let offered =
                            Complete.offeredInText
                                [| for i in 0 .. row - 1 -> lines[i].ToString() |]
                                (text.Substring(0, ws))
                                offered

                        if row = 0 then
                            offered
                        elif text.Substring(0, ws).Trim() = "#" then
                            []
                        else
                            offered |> List.filter (fun c -> not (c.StartsWith "#"))

                // a note under the buffer, the Tab listing's park-and-restore
                if notes.Count > 0 then
                    below (fun () ->
                        for n in notes do
                            Console.WriteLine(Types.Color.dim Types.Color.onStdout.Value n))

                let insert (one: string) =
                    let replaced = text.Substring(0, ws) + one + text.Substring col
                    cur().Clear().Append(replaced) |> ignore
                    // a quoted directory completion lands the cursor INSIDE the
                    // synthesized closing quote [D:repl-path-quote]: the next
                    // segment then continues the same string literal and a
                    // re-Tab nests. Past the quote it would start a fresh word
                    // the quoting branch never re-enters (the trailing `/` marks
                    // the directory; a quoted file is final, cursor stays after)
                    col <-
                        if one.StartsWith "\"" && one.EndsWith "/\"" then
                            ws + one.Length - 1
                        else
                            ws + one.Length

                    redraw ()

                (match suggestions with
                 | [] -> ()
                 | [ one ] -> insert one
                 | many when tabFinderReady () ->
                     // the finder is a second reader of the tty, and takes
                     // the rows below the buffer, as Ctrl+R does
                     // [D:tab-finder] [D:repl-bracketed-paste]
                     bracketedPaste false
                     let keepRow, keepCol = row, col
                     toWindowEnd ()
                     Console.Write "\r\n"
                     let picked = completionFzf many
                     Console.Write "\x1b[1A"
                     row <- keepRow
                     col <- keepCol

                     (match picked with
                      | Some one -> insert one
                      | None -> redraw ())

                     bracketedPaste true
                 | many ->
                     // extend to the common prefix; list on a second Tab-worth
                     let common (xs: string list) =
                         xs
                         |> List.reduce (fun a b ->
                             let n = Seq.zip a b |> Seq.takeWhile (fun (x, y) -> x = y) |> Seq.length
                             a.Substring(0, n))

                     // every candidate a synthesized string literal
                     // [D:repl-path-quote]: their raw common prefix is only the
                     // opening quote plus the shared path (`"/`), an unclosed
                     // literal — extend the CONTENT instead and close it, the
                     // caret inside the closer as for one quoted directory
                     let quoted =
                         many
                         |> List.forall (fun c -> c.Length >= 2 && c.StartsWith "\"" && c.EndsWith "\"")

                     // (replacement, caret offset within it), or None to list
                     let extension =
                         if quoted then
                             let inner =
                                 let p = many |> List.map (fun c -> c.Substring(1, c.Length - 2)) |> common
                                 // never cut an escape in half (`\"` → a dangling `\`)
                                 let trailing = p.Length - p.TrimEnd('\\').Length
                                 if trailing % 2 = 1 then p.Substring(0, p.Length - 1) else p

                             let literal = "\"" + inner + "\""
                             let typed = text.Substring(ws, col - ws)

                             if literal <> typed && inner.Length >= typed.Length then
                                 Some(literal, literal.Length - 1)
                             else
                                 None
                         else
                             let prefix = common many

                             if prefix.Length > col - ws then
                                 Some(prefix, prefix.Length)
                             else
                                 None

                     match extension with
                     | Some(insert, caret) ->
                         let replaced = text.Substring(0, ws) + insert + text.Substring col
                         cur().Clear().Append(replaced) |> ignore
                         col <- ws + caret
                         redraw ()
                     | None ->
                         below (fun () ->
                             // head candidates take the tint they would have
                             // typed — the input colorizer's own verdict
                             // [D:repl-color-words]
                             let paint =
                                 if
                                     Types.Color.onStdout.Value
                                     && sigil = 0
                                     && Complete.headSlotAt (text.Substring(0, ws)) <> Complete.HeadSlot.No
                                 then
                                     colorizeSession (knownIn currentEnv.Value)
                                 else
                                     id

                             for l in completionListingWith paint (termWidth ()) many do
                                 Console.WriteLine l))
            | _ when k.KeyChar >= ' ' ->
                cur().Insert(col, k.KeyChar) |> ignore
                col <- col + 1

                // a paste paints once, at its end [D:repl-paste-repaint]: with
                // more input already queued the line is left unpainted, and the
                // loop paints it before any key that is not another character
                unpainted <- typeAhead.Count > 0 || ttyIo (fun () -> Console.KeyAvailable)

                if not unpainted then
                    redraw ()
            | _ -> ()
    finally
        bracketedPaste false

    activeRedraw.Value <- None
    DynComplete.clearCache ()
    result |> Option.defaultValue None

// rooted: a collected PosixSignalRegistration disposes and stops
// cancelling — the pattern the sweep-hook roots set [D:exit-hook]
let mutable private sigintSurvival: obj option = None

// true only when the tty editor exists [D:repl-isig]: the eval-boundary
// toggle undoes that editor, and the TreatControlCAsInput setter
// throws on Windows with redirected input ("the handle is invalid" — a
// piped REPL has no console). POSIX-scoped like the rest of the split.
let mutable private ttyEval = false

// eval runs under the shell's tty disposition [D:repl-isig]: ISIG on,
// so ^C reaches the foreground child as a group SIGINT (the script
// path's exact behaviour) — weir itself survives via the cancel
// registration in setupLineEditor. The finally closes the eval->prompt
// window; both no-op when there is no tty (piped REPL, Windows).
// the terminal's eval mode, held for a whole entry: a statement inside an
// entry neither enters nor leaves it, so no raw (no-ISIG) gap opens
// between an entry's statements for a ^C to land in as a typed byte
// [D:repl-entry-isig]
let mutable private ttyEvalDepth = 0

let private enterTtyEval () =
    ttyEvalDepth <- ttyEvalDepth + 1

    // the property is the load-bearing half [D:repl-isig]: .NET
    // re-applies its own terminal notion when a child spawns (a raw
    // tcsetattr sticks for ~10ms and the child still sees -isig), so the
    // notion must change — TreatControlCAsInput=false makes .NET's
    // spawn-time config agree with the cooked termios the restore sets
    // now
    if ttyEval && ttyEvalDepth = 1 then
        ttyIo (fun () -> Console.TreatControlCAsInput <- false)
        Term.restoreCooked ()

let private leaveTtyEval () =
    ttyEvalDepth <- max 0 (ttyEvalDepth - 1)

    if ttyEval && ttyEvalDepth = 0 then
        ttyIo (fun () -> Console.TreatControlCAsInput <- true)
        Term.reassert ()

// an evaluation outside an entry (#infer's source, the prompt function)
// runs as an entry does: ISIG on, so a ^C stops it as a signal (never a
// typed byte left for the next line), in its own interruptible node
// [D:repl-isig] [D:repl-interrupt]
let private asEntry (f: unit -> 'a) : 'a =
    enterTtyEval ()
    Session.beginReplEval ()

    try
        f ()
    finally
        Session.endReplEval ()
        leaveTtyEval ()

let private setupLineEditor () =
    // the shell's cooked termios first — the editor's raw config has
    // not been established yet, so this is the one moment the
    // surrounding disposition (ISIG included) is knowable [D:repl-isig]
    Term.snapshotCooked ()

    Console.TreatControlCAsInput <- true // Ctrl+C is a KEY (cancel line), not SIGINT

    // the REPL survives SIGINT (bash parity) [D:repl-isig]: with ISIG
    // restored around eval, a ^C is a group signal — the child dies,
    // the session must not. Cancel suppresses default termination; the
    // exit-hook sweep skips the survived case (Session.replSurvivesSigint).
    if not (OperatingSystem.IsWindows()) then
        ttyEval <- true
        Session.replSurvivesSigint.Value <- true
        // a death by a signal leaves the shell's terminal as it found it,
        // at the prompt too
        Session.beforeDie <- Term.restoreCooked
        Session.installSignalHook ()

        sigintSurvival <-
            Some(
                Runtime.InteropServices.PosixSignalRegistration.Create(
                    Runtime.InteropServices.PosixSignal.SIGINT,
                    // the session's own handler cuts the evaluation's
                    // waits [D:repl-interrupt] [D:settle-pending]
                    fun ctx -> ctx.Cancel <- true
                )
                :> obj
            )
    // full repaint on SIGWINCH [D:repl-multiline] — best-effort (the climb
    // to the region top uses pre-resize wrap math). No SIGWINCH on
    // Windows; Create throws there, so the guard is load-bearing
    // [D:windows-v1] — resize repaint is simply absent.
    if not (OperatingSystem.IsWindows()) then
        Runtime.InteropServices.PosixSignalRegistration.Create(
            Runtime.InteropServices.PosixSignal.SIGWINCH,
            fun _ -> activeRedraw.Value |> Option.iter (fun f -> f ())
        )
        |> ignore

    loadHistory ()

/// does a column-0 `line` end the unfinished entry in `buf`?
/// [D:piped-column-zero] The assembler's answer, as a script's: the line
/// is code at column 0 and appending it raises the statement count. A
/// `|>` tail, an `else`, a match arm or a closing bracket keeps the count
/// and still continues the entry
let pipedStartsStatement (buf: string list) (line: string) : bool =
    line.Length > 0
    && line[0] <> ' '
    && line[0] <> '\t'
    && Assemble.classifyLine line = Assemble.LineKind.Code
    && (match Assemble.statementCount (dedentEntry buf), Assemble.statementCount (dedentEntry (buf @ [ line ])) with
        | Some a, Some b -> b > a
        | _ -> false)

// the redirected-stdin accumulator [D:repl-multiline]: a piped REPL
// (printf '…' | weir) has no tty line editor, so it reads physical
// lines from weir's one stdin reader. A statement that spans lines (heredoc, a
// multi-line `type`, an open `if`/`for`/`match` block, a leading-`|>`
// pipeline, an unbalanced bracket) must assemble the way a script does
// — Assemble.assemble is the one authority (never a second parser). The
// tty editor cannot look ahead (the user types), so it submits on the
// first complete buffer; a pipe has the rest of the input, so it reads
// script-like: keep the current statement open while the next physical
// line still attaches to it (a `|>` tail, an offside `else`, a district
// body). Return one logical statement (lines \n-joined) so the loop's
// existing single/multiline arms handle it unchanged.
//
// A directive line (#help/#quit/#infer/…) is one line by definition —
// returned immediately, its own multi-line handling (#infer) untouched.
// A blank/comment-only first line has no statement to open, so it
// returns alone (the no-op arm). A blank line after the first ends the
// entry, complete or not, as the tty editor's blank-line escape does;
// at EOF an unclosed buffer is returned the same way, to error normally.
let private readRedirected () : string =
    let readLine () = Session.Stdin.readLine () // the one reader [D:stdin-reader]

    // a peeked line that did not attach to the current statement belongs to
    // the next reader [D:repl-multiline]: back into weir's stdin buffer, so a
    // `Self.prompt` the statement runs takes it [D:repl-lookahead-unread]
    let pushBack (line: string) = Session.Stdin.unread line

    // the completed statement's prompts, emitted once at return so the
    // eval output that follows keeps its order [D:repl-multiline] — a
    // peek reads the next statement's line before this one evaluates, so
    // the prompt cannot be written at read time. weir> for the first
    // line, "  ... " (same width) for each continuation, mirroring the
    // tty.
    let emitPrompts (buf: string list) =
        buf
        |> List.iteri (fun i _ -> Console.Write(if i = 0 then prompt else contPrompt))

    let ret (buf: string list) =
        emitPrompts buf
        String.Join("\n", buf)

    // an indented line of code belongs to the entry above it, finished
    // or not, when that entry began at column 0: a statement ends at
    // column 0, as in a script [D:piped-entry-linear]
    let joins (acc: string list) (flush: bool) (line: string) =
        flush
        && not (List.isEmpty acc)
        && line.Length > 0
        && (line[0] = ' ' || line[0] = '\t')
        && Assemble.classifyLine line = Assemble.LineKind.Code

    // `flush`: the entry's first line stands at column 0. `unjudged`:
    // lines have joined since the entry was last asked whether it is
    // complete
    let rec go (acc: string list) (flush: bool) (unjudged: bool) =
        match readLine () with
        | null ->
            match acc with
            | [] ->
                // EOF, empty buffer: still show the prompt the loop would
                // have shown, then end the session (the loop's null arm)
                Console.Write prompt
                null
            | _ -> ret (List.rev acc)
        | line -> step line acc flush unjudged

    // such a line joins unasked: asking the assembler and the parser
    // about the whole entry at every line made a long one cost its
    // length squared. The question waits for a line that could end the
    // entry, and is then answered as it would have been
    // [D:piped-entry-linear]
    and step (line: string) (acc: string list) (flush: bool) (unjudged: bool) =
        if joins acc flush line then
            go (line :: acc) flush true
        elif unjudged then
            let buf = List.rev acc

            // complete, this line is the one peeked after it; unfinished,
            // it is the next one read
            if not (bufferComplete buf) || Assemble.pipedAttaches buf line then
                judge line acc flush
            else
                pushBack line
                ret buf
        else
            judge line acc flush

    // one physical line joins the entry — a line read or a peeked line
    // that attaches: an attached peek is judged like any other line (is
    // the entry complete now? then peek again), never followed by an
    // unconditional read that would swallow the next statement's line
    // [D:repl-lookahead-unread]
    and judge (line: string) (acc: string list) (flush: bool) =
        match line with
        // a column-0 directive never continues an open statement: it
        // ends the entry and is read next as its own line
        | line when not (List.isEmpty acc) && line.StartsWith "#" ->
            pushBack line
            ret (List.rev acc)
        // a column-0 line the assembler reads as a statement of its own
        // ends the open one, as in a script [D:piped-column-zero]: the
        // unfinished entry errors alone and this line is read next
        | line when not (List.isEmpty acc) && pipedStartsStatement (List.rev acc) line ->
            pushBack line
            ret (List.rev acc)
        | line ->
            let acc' = line :: acc
            let buf = List.rev acc'

            // a fresh first line that is a directive, blank, or
            // comment-only is complete on its own — it opens no statement
            // for later lines to continue
            let firstLineComplete =
                List.isEmpty acc
                && (line.TrimStart().StartsWith "#"
                    || Assemble.classifyLine line <> Assemble.LineKind.Code)

            // where the entry begins: its first line's own column
            let flush =
                if List.isEmpty acc then
                    line.Length > 0 && line[0] <> ' ' && line[0] <> '\t'
                else
                    flush

            if firstLineComplete then
                ret buf
            elif line.Trim() = "" then
                // the tty's blank-line escape [D:windows-s2]: a blank line
                // ends a pending entry, so an incomplete one errors here
                // instead of swallowing the rest of stdin
                ret (List.rev acc)
            elif not (bufferComplete buf) then
                go acc' flush false // structurally incomplete — read the body
            else
                // complete as-is; peek whether the next line continues it
                match readLine () with
                | null -> ret buf
                | next when joins acc' flush next -> go (next :: acc') flush true
                | next when Assemble.pipedAttaches buf next -> step next acc' flush false
                | next ->
                    pushBack next
                    ret buf

    go [] false false

let private readInput () =
    // the prompt for this entry [D:session-prompt]: computed once here
    // (a provider may run commands), then held stable across repaints
    prompt <- asEntry computePrompt
    promptWidth <- visibleWidth prompt
    contPrompt <- deriveContPrompt promptWidth

    if Console.IsInputRedirected then
        let entry = readRedirected ()

        if not (isNull entry) && entry.Trim() <> "" then
            loadHistory ()
            rememberEntry entry |> ignore

        entry
    else
        Term.editorActive.Value <- true

        let entry =
            try
                readLineTty ()
            finally
                Term.editorActive.Value <- false

        match entry with
        | None -> null // EOF: the loop's exit condition
        | Some line ->
            if line.Trim() <> "" then
                appendHistory line

            line

let private underline (span: Span) : string =
    String(' ', promptWidth + span.Start.Col - 1)
    + String('^', max 1 (span.End.Col - span.Start.Col))

let private printWarnings (state: State) (te: Check.TypedExpr) =
    Check.warnings te
    |> List.iter (fun w ->
        Console.WriteLine(Types.Color.yellow Types.Color.onStdout.Value (underline w.Span))
        Console.WriteLine(Check.formatWarning w))

// ---- the #help glance sources [D:help-glance], defined here because
// the function-value echo [D:repl-fn-echo] composes from the same
// pieces — one renderer for #help and the echo, never a second copy.

let private glanceWidth () =
    if Console.IsOutputRedirected then
        100
    else
        try
            max 40 Console.WindowWidth
        with _ ->
            100

let private clipTo (width: int) (s: string) : string =
    if s.Length <= width then
        s
    else
        s.Substring(0, width - 1) + "…"

/// a member's glance: the first line of its builtinDocs Summary — the
/// same text hover and `#help Module.member` lead with, never a copy
let private memberGlance (qualified: string) : string =
    match Map.tryFind qualified Builtins.builtinDocs.Value with
    | Some d -> (d.Summary.Split '\n')[0]
    | None ->
        // an imported member glances its own /// doc [D:module-doc]
        match Map.tryFind qualified initDocs with
        | Some(first :: _) -> first
        | _ -> ""

// ---- the tty help render [D:help-tint] -------------------------------
// A doc's `code` spans tint cyan at a colored tty, the backticks
// themselves dropped — the span reads as code, not markdown source.
// One function, called by every REPL help print (the #help dispatch,
// #find's selection and fallback) and the function-value echo's glance
// line [D:repl-fn-echo]; replDocText and piped output keep the literal
// backticks (the pinned byte surface — and the stripped tty, NO_COLOR /
// TERM=dumb, falls back to that spelling so the span boundary is never
// lost). The signature line and the Example block tint upstream, at
// composition (memberHelp's colour flag) — this regex never has to
// re-parse what helpDirective already knew.
let private codeSpanRe = Text.RegularExpressions.Regex @"`([^`\n]+)`"

/// the transform with the colour gate explicit — the unit pins' seam
let renderHelpText (color: bool) (s: string) : string =
    if color then
        codeSpanRe.Replace(s, (fun m -> Types.Color.cyan true m.Groups[1].Value))
    else
        s

// ---- the function-value echo [D:repl-fn-echo]: a bare expression
// evaluating to a function renders a mini-help instead of the opaque
// `<builtin> : ty` / `<fun> : ty` line.
//   - a builtin named by an identifier (a bare alias like `find`
//     resolves to its home, `Seq.find`): the tinted signature + the
//     doc's first line — exactly the #help composition
//     (formatSignatureWith + the glance source), one renderer; piped
//     keeps the plain spelling (the byte discipline).
//   - a session-defined function named bare: `name : <normalized
//     scheme>` + a dim second line with its recorded definition's first
//     physical line (the #save transcript keeps per-name physical
//     source; a redefinition shows the last accepted), clipped to
//     width, `…` when the definition is multi-line.
//   - anonymous/composed closures: `<fun>`/`<builtin>` `: ty` as
//     before — nothing to name; vars normalized only.

/// the last accepted definition's first physical line for a session
/// name, plus whether the definition spans more lines
let private lastDefLine (name: string) : (string * bool) option =
    seq { transcript.Count - 1 .. -1 .. 0 }
    |> Seq.tryPick (fun i ->
        let t = transcript[i]

        match t.Kind with
        | TDef n when n = name ->
            let lines = t.PhysText.Split '\n'
            Some(lines[0], lines.Length > 1)
        | _ -> None)

let private schemeOf (te: TypeEnv) (n: string) =
    match n.Split '.' with
    | [| m; mem |] -> te.Modules |> Map.tryFind m |> Option.bind (Map.tryFind mem)
    | _ -> Map.tryFind n te.Values

/// the deterministic composition, seamed for the unit pins: the lines a
/// named function value echoes, or None (the caller falls back to the
/// plain value echo). `defLine` is the transcript lookup, injected so
/// the pins need no live session.
let functionEchoLines
    (color: bool)
    (width: int)
    (te: TypeEnv)
    (defLine: string -> (string * bool) option)
    (name: string)
    : string list option =
    // a bare alias echoes as its home — the qualified spelling is the
    // one #help documents [D:bare-partition]
    let qualified =
        match Map.tryFind name Builtins.bareAliasHomes with
        | Some m when not (name.Contains ".") && Builtins.bareAliases.Contains name -> $"{m}.{name}"
        | _ -> name

    match Map.tryFind qualified Builtins.builtinDocs.Value, schemeOf te qualified with
    | Some d, Some sch ->
        // the #help composition: the annotated signature + the glance
        let style = if color then sigTintStyle else plainSigStyle

        Some [
            formatSignatureWith style qualified d.Params sch.Ty
            renderHelpText color (memberGlance qualified)
        ]
    | _ ->
        match Map.tryFind name te.Values, defLine name with
        | Some sch, Some(first, multi) ->
            let def = if multi then first + " …" else first

            Some [ $"{name} : {formatEchoTy sch.Ty}"; Types.Color.dim color (clipTo width def) ]
        | _ -> None

/// the live wrapper: keys on the value being a function and the
/// expression being a plain name — anything else declines
let private functionEcho (env: TypeEnv) (values: Eval.Env) (te: Check.TypedExpr) (v: Eval.Value) : string list option =
    match v with
    | Eval.VClosure _
    | Eval.VClosurePat _
    | Eval.VBuiltin _ ->
        match te.Kind with
        | Check.TEVar name when Types.isUserName name ->
            functionEchoLines Types.Color.onStdout.Value (glanceWidth ()) env lastDefLine name
        | _ ->
            // a named function short of arguments [D:partial-echo]
            let names (head: string) =
                Statements.builtinParamNames env head
                |> Option.orElseWith (fun () ->
                    Eval.lookupValue head values
                    |> Option.map (fun f -> head, Eval.closureParamNames f))

            let style =
                if Types.Color.onStdout.Value then
                    sigTintStyle
                else
                    plainSigStyle

            Statements.partialApp names te |> Option.map (Statements.partialEchoLines style)
    | _ -> None

// a name bound by the session (a let, an init declaration) — not a
// builtin or prelude name [D:alias-binding-shadow]: the distinction the
// alias order needs, since `#alias ls = ls --color` over the builtin is
// the canonical shell alias and must keep resolving. A session `let`
// over a builtin's name (`let find = 3`) replaces its entry, so it is
// the entry's identity that tells the two apart, not the name
let private isSessionBinding (state: State) (n: string) : bool =
    match Map.tryFind n state.TypeEnv.Values, Map.tryFind n initial.TypeEnv.Values with
    | Some _, None -> true
    | Some mine, Some builtin -> not (obj.ReferenceEquals(mine, builtin))
    | None, _ -> false

let private resolver (state: State) : Parser.Resolver = {
    Statements.resolver state.TypeEnv with
        // the session alias table beats PATH in command-head position
        // [D:command-head-alias]; `^` skips it (parser-side). Single-hop:
        // the stored Exe is a real program, never another alias name.
        // A session BINDING shadows the table [D:alias-binding-shadow]:
        // the line-decider's law — a bound name heads an expression, so
        // the alias resolves unbound heads only (builtins stay below it).
        AliasHead =
            fun n ->
                if isSessionBinding state n then
                    None
                else
                    Map.tryFind n state.Aliases |> Option.map (fun a -> (a.Exe, a.Prefix))
}

let private checkWith (importer: Statements.ImportLoader) (st: State) (ll: Assemble.LogicalLine) =
    Statements.checkStatement false None (fun _ -> resolver st) importer st.TypeEnv ll

// a diagnostic line echoes the entry, a path, a pattern
// [D:tty-diag-sanitize]
let private diagLine (s: string) =
    Console.WriteLine(Eval.sanitizeIfTty Console.IsOutputRedirected s)

let private hintFor (state: State) (shown: string) (line: string) =
    Diagnose.hint
        (fun n ->
            Map.containsKey n state.TypeEnv.Values
            || Map.containsKey n state.TypeEnv.Modules)
        Builtins.commandCallable.Contains
        Extern.exists
        line
    |> Option.map (fun h ->
        // the prompt's lasting repair is the alias [D:ls-alias-teach];
        // it stands alone when the error already names `^ls`
        match line.TrimStart().Split([| ' '; '\t' |], 2)[0] with
        | ("ls" | "pwd") as head when Map.tryFind head state.TypeEnv.Values = Map.tryFind head Builtins.typeEnv.Values ->
            let alias =
                $"`#alias {head} = {head}` in init.weir makes {head} the program at the prompt"

            if shown.Contains $"^{head}" then alias else $"{h}; {alias}"
        | _ -> h)

let private printHint (state: State) (shown: string) (line: string) =
    hintFor state shown line |> Option.iter (fun h -> diagLine $"hint: {h}")

// The last-result binding [D:repl-it], FSI parity: expressions and
// commands rebind `it` — always, unit included (a streamed bare
// command binds `it := ()`; a unit expression likewise). A `let` does
// not rebind (FSI: `let o = 10;;` binds no it); a directive leaves
// `it` untouched; a fresh session's `it` is unbound. `_` is taken
// (the `_.field` lambda shorthand and the `let _ =` discard), so `it`
// is the spelling; it collides with nothing and is REPL-only
// (scripts/-e never see it, like the bare aliases). Both the TypeEnv
// scheme and the value bind, so the next line both checks and
// evaluates against `it`. Rebinding clears the streamed latch — `it`
// is no longer the stream's unit (the streamed arm re-sets it after
// this).
let private bindIt (ty: Ty) (v: Eval.Value) (env: State) : State =
    lastStreamed <- None

    {
        env with
            TypeEnv = {
                env.TypeEnv with
                    Values = Map.add "it" (Types.generalize ty) env.TypeEnv.Values
            }
            Values = Map.add "it" v env.Values
    }

let private evalError (state: State) (ex: exn) : State =
    markErrored ()
    lastExit <- None

    Console.WriteLine(
        Types.Color.red Types.Color.onStdout.Value "error"
        + $": {Eval.sanitizeIfTty Console.IsOutputRedirected ex.Message}"
    )

    state

let private ttyPresentation (cap: int option) (ty: Ty) ev =
    if Console.IsOutputRedirected then
        None
    // binary refuses the terminal [D:binary-echo] —
    // zero body lines, the reason rides the footer
    elif Eval.echoBinary cap ev then
        Some([], Some "binary output — the echo refuses a terminal; redirect to a file, or print deliberately")
    elif isSeqOf TStr ty then
        Eval.echoLines cap ev
    else
        Eval.echoTable cap (termWidth ()) ev
        // a record wider than the terminal [D:echo-wide-record]
        |> Option.orElseWith (fun () -> Eval.echoWide cap (termWidth ()) ev |> Option.map (fun ls -> ls, None))

let private printPresented (ty: Ty) (lines: string list) =
    match ty with
    | TSeq TStr -> lines |> echoLines (fun _ l -> Eval.sanitizeTtyEcho l)
    | TSeq _ -> printTable lines
    // a wide record's field lines: data, untinted
    | _ -> lines |> echoLines (fun _ l -> Eval.sanitizeTtyEcho l)

// the Ok-side rendering, shared by the single-line and multiline
// submission paths [D:repl-multiline]
let private evalCheckedBody (source: string) (state: State) (chk: Statements.CheckedStatement) : State =
    lastErrored <- false
    lastExit <- None

    match chk.Kind with
    | Statements.KType(decl, validator) ->

        // the REPL replaces on redeclaration [D:dup-type-decl] —
        // scripts error instead; the note exists because the confusing
        // half is real: an old value still echoes with its fields
        // while field access resolves against the new shape
        // an import's own type gave the name up and stays reachable
        // qualified [D:qualified-type-names]
        let movedImport =
            if state.TypeEnv.TypeOrigins.ContainsKey decl.Name then
                chk.Env.ModuleTypes
                |> Map.tryPick (fun _ owned ->
                    match Map.tryFind decl.Name owned with
                    | Some key when key <> decl.Name -> Some key
                    | _ -> None)
            else
                None

        if movedImport.IsSome then
            Console.WriteLine $"type {decl.Name} declared; the imported {decl.Name} is now {movedImport.Value}"
        elif Map.containsKey decl.Name state.TypeEnv.Types then
            Eval.forgetOrd decl.Name
            Console.WriteLine $"type {decl.Name} redeclared; earlier values keep the old shape"
        else
            Console.WriteLine $"type {decl.Name} declared"

        {
            state with
                TypeEnv = chk.Env
                Values = fst (boundBy state.Values chk.Kind)
        }
    | Statements.KLetPat(_, schemes, te) ->
        printWarnings state te

        (try
            let bound, bindings = boundBy state.Values chk.Kind

            for n, _ in schemes do
                commandSeqNames <- Set.remove n commandSeqNames

            // one destructuring line reports each binding on its
            // own line, value included — matching what two lets would
            // have shown (the one-line form; tables stay the plain let's)
            // one cap at a tty and piped [D:echo-cap-100]: #echo moves both
            let cap = echoCap

            for n, sch in schemes do
                match bindings |> List.tryFind (fun (bn, _) -> bn = n) with
                | Some(_, bv) when bv <> Eval.VUnit ->
                    // a command-backed component never runs at echo
                    // [D:repl-let-echo-lazy]; judged against the whole RHS,
                    // so a pure seq beside one is conservatively not echoed
                    if letCommandBacked te bv then
                        noteCommandSeq n te bv
                        echoMeta (commandBackedEcho (echoTypes ()) n sch.Ty)
                    else
                        let struct (rendered, tail) =
                            Eval.echoShown Console.IsOutputRedirected cap (Eval.echoPrep bv)

                        echoLong $"{letEchoHead n sch.Ty} = {rendered}{tail}"
                | _ -> Console.WriteLine(letEchoHead n sch.Ty)

            {
                state with
                    TypeEnv = chk.Env
                    Values = bound
            }
         with
         | Eval.ExitRequest _ -> reraise ()
         | :? Session.Interrupted -> reraise ()
         | ex -> evalError state ex)
    | Statements.KLet(name, _, te) ->
        printWarnings state te

        (try
            let bound, names = boundBy state.Values chk.Kind
            let v = snd names.Head
            let commandBacked = letCommandBacked te v
            noteCommandSeq name te v

            if commandBacked then
                echoMeta (commandBackedEcho (echoTypes ()) name te.Ty)
            elif v <> Eval.VUnit then
                // one enumeration for the whole echo [D:echo-once] — the
                // table probe and the line rendering share a cached
                // prefix; the stored value keeps the original seq (the
                // lazy re-run law is the binding's, not the echo's)
                let ev = Eval.echoPrep v

                // the presentation echoes, tty-only (piped REPL output
                // is pinned surface): records tabulate [D:repl-table],
                // seq<string> shows its lines [D:echo-lines] — keyed on
                // the type, never the content — the literal otherwise
                // one cap at a tty and piped [D:echo-cap-100]: #echo moves both
                let cap = echoCap

                match ttyPresentation cap te.Ty ev with
                | Some(lines, hint) ->
                    // the lines/table first, the meta+teaching last
                    // [D:echo-teaching-consistency]: a truncation footer
                    // printed before 100 lines scrolls off the top, so a
                    // clipped `let` bind can look like it silently
                    // dropped data — the bare-expression echo already
                    // prints the footer last (visible), and the two arms
                    // must agree
                    // data at the tty is sanitized [D:binary-echo]: the
                    // echo is weir's own rendering, so a filename
                    // carrying ANSI/CR must not wreck the terminal (the
                    // table's tint is added inside printTable, around
                    // sanitized cells)
                    printPresented te.Ty lines

                    echoMeta (letEchoMeta (echoTypes ()) name te.Ty (letListState (echoTypes ()) te.Ty) hint)
                | None ->
                    let struct (rendered, tail) = Eval.echoShown Console.IsOutputRedirected cap ev

                    echoLong $"{letEchoHead name te.Ty} = {rendered}{tail}"

            // a `let` binds its name only — it does not rebind `it`
            // (FSI parity) [D:repl-it]
            {
                state with
                    TypeEnv = chk.Env
                    Values = bound
            }
         with
         | Eval.ExitRequest _ -> reraise ()
         | :? Session.Interrupted -> reraise ()
         | ex -> evalError state ex)
    | Statements.KExpr te
    | Statements.KCmd te ->
        printWarnings state te

        // the bare command statement at a tty inherits stdout
        // [D:colour-inherit]: the child writes the terminal itself —
        // isatty true, colour on — and weir never holds the bytes, so
        // the relay's guard/threshold/cap do not apply (bash's posture:
        // the child chose its bytes for a terminal it can see; gzip
        // refuses a tty by itself). The echo cap governs value echoes,
        // which keep the guard. Reifiers/captures are unaffected
        // (| complete is in-memory capture; $() never streams); a
        // redirected REPL keeps the batched value path.
        match te.Kind with
        | _ when Eval.inheritsStdout te ->
            (try
                Console.Out.Flush()
                Eval.inheritCommandStatement state.Values te
                // the plain meta — no standing per-command teach (that
                // was noise); the teach fires only at misuse, via the
                // latch below [D:repl-it]
                if echoTypes () then
                    echoMeta $": {formatEchoTy te.Ty}"
                // FSI parity: the streamed statement binds `it := ()` —
                // weir never held the bytes, so unit is the truth; the
                // latch remembers the command for the misuse repair
                let st = bindIt TUnit Eval.VUnit state
                lastStreamed <- Some source
                st
             with
             | Eval.ExitRequest _ -> reraise ()
             | :? Session.Interrupted -> reraise ()
             // a bare command statement's nonzero exit is the shell's `$?`,
             // not a weir error [D:repl-cmd-fail]: the output already
             // streamed and the session continues, so render a quiet
             // exit-code status (the only surface for the code — there is
             // no `$?`) instead of the loud `error:`. The raise itself is
             // unchanged (scripts still abort; a value/reifier failure
             // below still errors loudly). The red prompt cue rides
             // `lastErrored`.
             | :? Proc.CommandFailure as cf ->
                 markErrored ()
                 lastExit <- Some cf.Code
                 echoMeta $"↳ exit {cf.Code}{cf.SignalNote}"
                 bindIt TUnit Eval.VUnit state
             | ex -> evalError state ex)
        | _ ->

            (try
                let v = Eval.eval state.Values te

                // one enumeration for the whole echo [D:echo-once]; the
                // prepped (cached) value is also what binds to `it`, so a
                // command-backed seq reused as `it` does not re-run
                let ev = if v <> Eval.VUnit then Eval.echoPrep v else v

                if v <> Eval.VUnit then
                    // one cap at a tty and piped [D:echo-cap-100]: #echo moves both
                    let cap = echoCap

                    match functionEcho state.TypeEnv state.Values te ev with
                    // a named function value echoes its mini-help
                    // [D:repl-fn-echo] — never the opaque `<fun>` line
                    | Some lines -> lines |> List.iter Console.WriteLine
                    | None ->

                        match ttyPresentation cap te.Ty ev with
                        | Some(lines, hint) ->
                            // data at the tty is sanitized [D:binary-echo]
                            printPresented te.Ty lines

                            exprEchoMeta (echoTypes ()) te.Ty hint |> Option.iter echoMeta
                        | None ->
                            // one renderer with -e [D:echo-one-renderer]
                            let struct (rendered, tail) = Eval.echoShown Console.IsOutputRedirected cap ev

                            // the value stays plain; the type tail recedes
                            // like every other metadata line [D:table-polish]
                            let meta =
                                if echoTypes () then
                                    $" : {formatEchoTy te.Ty}{tail}"
                                else
                                    tail

                            echoLong (
                                rendered
                                + (if meta = "" then
                                       ""
                                   else
                                       Types.Color.dim Types.Color.onStdout.Value meta)
                            )
                elif not Console.IsOutputRedirected then
                    // FSI parity [D:repl-it]: a unit expression/command
                    // rebinds `it := ()`, and the tty echo says so —
                    // `it` after a streamed command shows `() : unit`,
                    // never an error. The piped surface stays silent
                    // (its bytes are pinned: unit is invisible there).
                    // The whole line is metadata — it recedes [D:table-polish]
                    if echoTypes () then
                        echoMeta "() : unit"

                bindIt te.Ty ev state
             with
             | Eval.ExitRequest _ -> reraise ()
             | :? Session.Interrupted -> reraise ()
             | ex -> evalError state ex)
    | Statements.KModule _ ->
        Console.WriteLine "the REPL has no file to be a module of; 'module' belongs at the top of a script file"

        state
    | Statements.KImport lm ->
        // replay and bind `Alias.member`, as init imports do; a rebound
        // alias drops its old members and docs first [D:repl-import]
        (try
            let prefix = lm.Alias + "."
            let reload = Map.containsKey lm.Alias state.TypeEnv.Modules
            let kept = state.Values |> Map.filter (fun k _ -> not (k.StartsWith prefix))
            let venv = fst (boundBy kept chk.Kind)

            initDocs <-
                lm.MemberDocs
                |> Map.fold
                    (fun acc n d -> Map.add $"{prefix}{n}" d acc)
                    (initDocs |> Map.filter (fun k _ -> not (k.StartsWith prefix)))
                |> withModuleDoc lm

            let count = List.length lm.Members
            let verb = if reload then "reloaded" else "imported"

            let listed =
                if count = 0 then
                    "0 members"
                else
                    let s = if count = 1 then "" else "s"
                    let names = lm.Members |> List.map fst |> String.concat ", "
                    $"{count} member{s}: {names}"

            Console.WriteLine $"module {lm.Alias} {verb} ({listed})"

            {
                state with
                    TypeEnv = chk.Env
                    Values = venv
            }
         with
         | Eval.ExitRequest _ -> reraise ()
         | :? Session.Interrupted -> reraise ()
         | ex -> evalError state ex)

/// the entry's first continued command [D:continued-command], found by
/// checking the whole entry before any statement runs: the fold threads
/// each statement's checked env and evaluates nothing. A statement that
/// does not check ends the search — the real fold reports it
let private entryContinuedCommand (state: State) (lls: Assemble.LogicalLine list) : Sigs.ContinuedCommand option =
    let resolves (w: string) =
        Sigs.resolvesAsProgram w || ((resolver state).AliasHead w).IsSome

    let rec go (tenv: TypeEnv) (rest: Assemble.LogicalLine list) =
        match rest with
        | [] -> None
        | ll :: tail ->
            let st = { state with TypeEnv = tenv }

            match checkWith ModuleLoader.scriptOnlyImport st ll with
            | Error _ -> None
            | Ok chk ->
                let hit =
                    match chk.Kind with
                    | Statements.KLet(_, _, te)
                    | Statements.KLetPat(_, _, te)
                    | Statements.KCmd te
                    | Statements.KExpr te -> Sigs.continuedCommands resolves [] ll te |> List.tryHead
                    | _ -> None

                match hit with
                | Some h -> Some h
                | None -> go (Check.withPendingAnonDefs chk.Env) tail

    if lls |> List.exists (fun ll -> ll.Segments.Length > 1) then
        go state.TypeEnv lls
    else
        None

/// the REPL's continued-command refusal seam [D:continued-command]: the
/// message a fresh session refuses this multi-line entry with, or None
let continuedCommandForTest (entry: string) : string option =
    let numbered = numberedCode (entry.Split '\n' |> Array.toList)

    match Assemble.assemble numbered with
    | Error _ -> None
    | Ok lls ->
        entryContinuedCommand initial lls
        |> Option.map (fun h -> $"{h.CLine}:{h.CCol}: {h.CMessage}")

/// the it-matrix seam [D:repl-it]: fold statements through the real
/// check+eval path against a fresh session and answer `it`'s bound type
/// (None = unbound). Echo output is swallowed — these pins assert the
/// binding; the pty battery pins the rendering (and the tty-only
/// streamed arm, which a redirected test process cannot reach).
let itSchemeForTest (statements: string list) : string option =
    let old = Console.Out
    Console.SetOut TextWriter.Null

    try
        let final =
            statements
            |> List.fold
                (fun st line ->
                    let ll = Assemble.singleLine (Assemble.stripComment line)

                    match checkWith ModuleLoader.scriptOnlyImport st ll with
                    | Ok chk -> evalCheckedBody line st chk
                    | Error _ -> st)
                initial

        Map.tryFind "it" final.TypeEnv.Values |> Option.map (fun sch -> formatTy sch.Ty)
    finally
        Console.SetOut old

// ---- session directives [D:repl-directives] -------------------------
// '#' is the prefix for everything addressed to the tooling: file
// directives (#sig) read at check time, session directives
// (#help, #quit) executed now — one glyph, two lifetimes.

// simple flow-wrap for name lists
let private evalChecked (source: string) (state: State) (chk: Statements.CheckedStatement) : State =
    enterTtyEval ()
    Session.beginReplEval ()

    try
        try
            evalCheckedBody source state chk
        with :? Session.Interrupted ->
            // ^C cut a runtime-owned wait [D:repl-interrupt]: the status a
            // ^C'd child shows, and the session goes on
            markErrored ()
            lastExit <- Some 130
            echoMeta "↳ exit 130 (SIGINT — interrupted/cancelled)"
            state
    finally
        Session.endReplEval ()
        leaveTtyEval ()

// ---- the #help glance [D:help-glance]: one name per line, each with
// the first line of its one-source doc (builtinDocs / moduleBlurbs),
// clipped to the terminal — glanceable by construction. Piped output
// uses a fixed width so the byte surface stays deterministic. The
// glance sources (glanceWidth/clipTo/memberGlance) live above the eval
// path — the function-value echo shares them [D:repl-fn-echo].

/// a module's member names — completion's source (the module map plus
/// the bespoke checker arms), the same derivation `#help Module` shows
let private moduleMembersOf (te: TypeEnv) (name: string) : string list =
    Seq.append
        (te.Modules
         |> Map.tryFind name
         |> Option.map (fun m -> Map.keys m :> seq<string>)
         |> Option.defaultValue Seq.empty)
        (Check.specialModuleMembers |> Map.tryFind name |> Option.defaultValue [])
    // a member the session does not hold is still documented: a script's
    // own facts under `Self`
    |> Seq.append (
        Builtins.builtinDocs.Value
        |> Map.keys
        |> Seq.filter (fun k -> k.StartsWith(name + ".") && k.IndexOf('.', name.Length + 1) < 0)
        |> Seq.map (fun k -> k.Substring(name.Length + 1))
    )
    |> Seq.distinct
    |> Seq.sort
    |> List.ofSeq

/// pad names into a two-column glance table, one entry per line
let private glanceTable (width: int) (rows: (string * string) list) : string =
    // the second column never starts past the line: one name wider than it
    // padded every row out to that name before the clip cut the row back
    // [D:glance-pad-bounded] — what is shown is the same
    let pad = min width (2 + (rows |> List.fold (fun w (n, _) -> max w n.Length) 0))

    rows
    |> List.map (fun (n, g) ->
        if g = "" then
            "  " + n
        else
            clipTo width ("  " + n.PadRight pad + g))
    |> String.concat "\n"

/// one source [D:repl-directives]: the hover's own composition — the
/// annotated signature (formatSignature over the builtinDocs params)
/// plus renderBuiltinDoc. A hover improvement lifts #help for free.
/// `color` [D:help-tint]: at a tty the signature tints structurally at
/// composition (sigTintStyle — the input colorizer's palette) and the
/// Example renders through ReplColor.colorizeRepl itself — an example is
/// weir code, so the live prompt and #help share one renderer; false
/// is the pinned piped/--repl-doc byte surface, untouched.
let private memberHelp (color: bool) (te: TypeEnv) (name: string) : string option =
    let style = if color then sigTintStyle else plainSigStyle
    let fmtSig = formatSignatureWith style

    let tintExample: string -> string =
        if color then
            fun ex ->
                ex.Split '\n'
                |> Array.map (ReplColor.colorizeRepl (knownIn te))
                |> String.concat "\n"
        else
            id

    match Map.tryFind name Builtins.builtinDocs.Value, schemeOf te name with
    | Some d, sch ->
        let sigLine =
            sch
            |> Option.map (fun s -> fmtSig name d.Params s.Ty + "\n\n")
            |> Option.defaultValue ""

        Some(sigLine + Builtins.renderBuiltinDocWith tintExample d)
    | None, Some sch -> Some(fmtSig name [] sch.Ty)
    | None, None -> None

// the module a bare name aliases, while the session has not rebound it
// (the same scheme as the qualified member) [D:bare-partition]
let private bareAliasHome (te: TypeEnv) (name: string) : string option =
    match Map.tryFind name Builtins.bareAliasHomes with
    | Some home when not (Builtins.builtinDocs.Value.ContainsKey name) ->
        match Map.tryFind name te.Values, te.Modules |> Map.tryFind home |> Option.bind (Map.tryFind name) with
        | Some a, Some b when a = b -> Some home
        | _ -> None
    | _ -> None

let rec private helpDirective (color: bool) (te: TypeEnv) (arg: string) : string =
    match Builtins.docHead (arg.Trim()) with
    | "" ->
        // the directives alone, so the list stays on one screen; the
        // modules are #help modules [D:help-modules]
        "Directives:\n"
        // derived [D:repl-directives]: the dispatch's own table
        + (Complete.sessionDirectiveHelp
           |> List.collect snd
           |> List.map (fun l -> "  " + l)
           |> String.concat "\n")
    | "modules" ->
        // modules one per line with their one-source blurb [D:help-glance];
        // a module missing from moduleBlurbs renders bare (the completeness
        // unit pin fails loud, the render never does). Imported modules
        // list apart, under their own doc's first line or their file
        // [D:help-modules]
        let builtin, imported =
            te.Modules
            |> Map.keys
            |> Seq.sort
            |> List.ofSeq
            |> List.partition (fun m -> Map.containsKey m Builtins.typeEnv.Modules)

        let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile

        let importedRow (m: string) =
            match Map.tryFind m initDocs, Map.tryFind m importPaths with
            | Some(first :: _), _ -> m, first
            | _, Some path when home <> "" && path.StartsWith(home + "/") -> m, "~" + path.Substring home.Length
            | _, Some path -> m, path
            | _ -> m, ""

        "Modules:\n"
        + glanceTable
            (glanceWidth ())
            (builtin
             |> List.map (fun m -> m, (Builtins.moduleBlurbs |> Map.tryFind m |> Option.defaultValue "")))
        + (match imported with
           | [] -> ""
           | ms -> "\n\nImported:\n" + glanceTable (glanceWidth ()) (ms |> List.map importedRow))
    | name when Map.containsKey name te.Modules ->
        // members from completion's source — the module map plus the
        // bespoke checker arms — never a copy; each with its doc's first
        // line from builtinDocs, the one member-text source [D:help-glance]
        let members = moduleMembersOf te name

        let rows = members |> List.map (fun m -> m, memberGlance $"{name}.{m}")

        // an imported module leads with its own doc and its file
        // [D:module-doc]
        let lead =
            (match Map.tryFind name initDocs with
             | Some doc -> (doc |> String.concat "\n") + "\n"
             | None -> "")
            + (match Map.tryFind name importPaths with
               | Some path when not (Map.containsKey name Builtins.typeEnv.Modules) ->
                   $"imported from {quoteData path}\n\n"
               | _ -> "")

        lead
        + $"{name} ({List.length members} members):\n"
        + glanceTable (glanceWidth ()) rows
        + $"\n\n#help {name}.<member> shows one member's doc"
    | name when (Check.ctorOwners te name |> List.length) > 1 ->
        // the checker refuses this name [D:ambiguous-ctor]; answering with one
        // candidate would be a confident wrong suggestion
        let owners = Check.ctorOwners te name |> String.concat ", "
        $"'{name}' is an ambiguous constructor; it is declared by: {owners} — rename one of the cases"
    | name when (bareAliasHome te name).IsSome ->
        // a bare alias answers as its qualified member does — `map` is
        // `Seq.map`, one doc, named [D:help-glance]
        let home = (bareAliasHome te name).Value

        match memberHelp color te $"{home}.{name}" with
        | Some h -> $"{name} is {home}.{name}\n\n{h}"
        | None -> $"{name} is {home}.{name}"
    | name ->
        match memberHelp color te name with
        | Some h ->
            (match Map.tryFind name initDocs with
             | Some doc -> h + "\n" + (doc |> String.concat "\n")
             | None -> h)
        | None ->
            match Map.tryFind name te.Types with
            | Some(Record d) ->
                let fields =
                    d.Fields |> List.map (fun (f, t) -> $"{f}: {formatTy t}") |> String.concat "; "

                $"type {name} = {{ {fields} }}"
            | Some(Union u) ->
                let cases =
                    u.Cases
                    |> List.map (fun (c, p) ->
                        match p with
                        | Some t -> $"{c} of {formatTy t}"
                        | None -> c)
                    |> String.concat " | "

                $"type {name} = {cases}"
            | None ->
                // a dotted typo did-you-means within its module's members
                match name.Split '.' with
                | _ when (Check.retiredTeach name).IsSome ->
                    $"#help: '{name}' is retired: {(Check.retiredTeach name).Value}"
                // the redirect's former spelling [D:redirect]
                | _ when name = "into" ->
                    "#help: 'into' is retired: a command's output goes to a file with '>' (`cmd > out.txt` replaces it, `cmd >> out.txt` adds to it), a weir value with `|> File.write \"out.txt\"`"
                | _ when Builtins.operatorDocs.ContainsKey name -> Builtins.operatorDocs[name]
                | _ when Builtins.primitiveDocs.ContainsKey name -> Builtins.primitiveDocs[name]
                | _ when Builtins.attrDocs.ContainsKey name -> Builtins.attrDocs[name]
                | [| m; mem |] when Map.containsKey m te.Modules ->
                    $"#help: {m} has no member '{excerpt mem}'{didYouMean mem (te.Modules[m] |> Map.keys)}"
                | _ when Builtins.bareTwoHome.Contains name ->
                    // a two-home name is qualified-only [D:bare-partition] —
                    // not unknown: name its homes, as the checker does
                    let homes =
                        Builtins.bareAliasModules
                        |> Seq.filter (fun m -> te.Modules |> Map.tryFind m |> Option.exists (Map.containsKey name))
                        |> Seq.map (fun m -> $"{m}.{name}")
                        |> String.concat " or "

                    $"'{name}' is module-qualified here; use {homes}"
                | _ ->
                    // the documentable universe, one source shared with the
                    // #help-arg completion slot [D:help-arg-complete] — so
                    // what #help documents and what #help <TAB> offers, and
                    // the did-you-mean over misses, cannot drift
                    let pool = Complete.helpNames te

                    // a member asked for bare names its modules
                    let homes =
                        te.Modules
                        |> Map.toSeq
                        |> Seq.filter (fun (_, members) -> Map.containsKey name members)
                        |> Seq.map (fun (m, _) -> $"{m}.{name}")
                        |> Seq.sort
                        |> List.ofSeq

                    match homes with
                    | [] ->
                        // a name with no letter in it is no near-miss of a word
                        let hint =
                            if name |> Seq.exists Char.IsLetter then
                                didYouMean name pool
                            else
                                ". #help operators lists the operators"

                        $"#help: unknown name '{excerpt name}'{hint}"
                    | [ home ] -> helpDirective color te home
                    | homes ->
                        let listed = homes |> String.concat ", "
                        $"#help: unknown name '{excerpt name}' — it is a member: {listed}"

/// the headless doc render [D:help-find]: `weir --repl-doc <name>`
/// prints the exact `#help <name>` text for weir's own builtin surface
/// to stdout — read-only, no user code, no eval. #find's fzf --preview
/// is the caller; the e2e pin holds the byte equality.
let replDocText (name: string) : string =
    helpDirective false initial.TypeEnv name

// a candidate's preview line [D:tab-finder]: a name's help text is made
// here, where the session is; a path and a program are looked at when
// highlighted
completionPreviewLines.Value <-
    let escape (s: string) =
        s.Replace("\\", "\\\\").Replace("\n", "\\n")

    fun (candidates: string list) ->
        let te = currentEnv.Value
        let named = Complete.helpNames te |> Set.ofList

        // a name #help answers: a module, a form, a type, a member
        let documented (name: string) =
            named.Contains name
            || Builtins.builtinDocs.Value.ContainsKey name
            || (match name.IndexOf '.' with
                | -1 -> false
                | dot ->
                    Map.tryFind (name.Substring(0, dot)) te.Modules
                    |> Option.exists (Map.containsKey (name.Substring(dot + 1))))

        candidates
        |> List.map (fun candidate ->
            let bare = candidate.Trim '"'

            if documented bare then
                "text\t" + escape (helpDirective false te bare)
            else
                match Map.tryFind bare te.Values with
                | Some sch -> "text\t" + escape $"{bare} : {Types.formatTy sch.Ty}"
                | None ->
                    let full =
                        try
                            Session.resolve bare
                        with _ ->
                            ""

                    // a path shows no preview [D:tab-finder-paths]
                    if bare <> "" && full <> "" && (File.Exists full || Directory.Exists full) then
                        "none\t"
                    elif bare <> "" && not (bare.StartsWith "-") && Extern.exists bare then
                        "prog\t" + bare
                    else
                        "none\t")

/// the headless preview [D:tab-finder]: `weir --repl-preview <file> <n>`
/// prints what line n of the file names — read-only, no user code. The
/// Tab finder's fzf --preview is the caller
let replPreviewText (file: string) (index: string) : string =
    let line =
        try
            match Int32.TryParse index with
            | true, n -> File.ReadAllLines file |> Array.tryItem n |> Option.defaultValue ""
            | _ -> ""
        with _ ->
            ""

    match line.IndexOf '\t' with
    | -1 -> ""
    | tab ->
        let subject = line.Substring(tab + 1)

        match line.Substring(0, tab) with
        | "text" ->
            let sb = Text.StringBuilder()
            let mutable i = 0

            while i < subject.Length do
                if subject[i] = '\\' && i + 1 < subject.Length then
                    sb.Append(if subject[i + 1] = 'n' then '\n' else subject[i + 1]) |> ignore
                    i <- i + 2
                else
                    sb.Append subject[i] |> ignore
                    i <- i + 1

            Eval.sanitizeTtyEcho (sb.ToString())
        | "prog" -> Contracts.locateTool subject |> Option.defaultValue ""
        | _ -> ""

// the tty help render lives above the eval path (the function-value
// echo shares it) [D:help-tint] [D:repl-fn-echo]
let private renderHelp (s: string) : string =
    // the text holds docs an imported module's author wrote: colour
    // passes, what drives a terminal is shown [D:diagnostic-data-bounded]
    renderHelpText Types.Color.onStdout.Value s
    |> Eval.sanitizeIfTty Console.IsOutputRedirected

/// the one tty #help pipeline — composition-time tint (signature,
/// example) and the prose span pass share a single colour gate
let private renderHelpDirective (te: TypeEnv) (arg: string) : string =
    renderHelp (helpDirective Types.Color.onStdout.Value te arg)

/// a bare module name at the prompt [D:module-echo]: its #help text
/// when that fits the screen, else the member names in a grid and where
/// the descriptions are. `height` None (no terminal) takes the full text.
let moduleEchoText (full: string) (height: int option) (width: int) (name: string) (members: string list) : string =
    let fits = height |> Option.forall (fun h -> full.Split('\n').Length <= h - 2)

    if fits then
        full
    else
        let grid =
            completionListing (width - 2) members
            |> List.map (fun l -> "  " + l)
            |> String.concat "\n"

        $"{name} ({List.length members} members):\n{grid}\n\n#help {name} for descriptions, #help {name}.<member> for one"

let private moduleEcho (te: TypeEnv) (name: string) : string =
    let height =
        if Console.IsOutputRedirected then
            None
        else
            try
                Some Console.WindowHeight
            with _ ->
                None

    moduleEchoText (renderHelpDirective te name) height (glanceWidth ()) name (moduleMembersOf te name)

// ---- #find [D:help-find]: fuzzy help search over one candidate set —
// every module (`Seq — blurb`) and every member (`Seq.map — glance`),
// the same sources #help renders, never a second copy. fzf at a tty
// (with a live --preview via the headless doc render); a minimal
// substring fallback otherwise [D:repl-quality] — never an "install
// fzf" message. Piped sessions always take the fallback (deterministic).

let private findCandidates (te: TypeEnv) : string list = [
    for m in te.Modules |> Map.keys |> Seq.sort do
        let blurb = Builtins.moduleBlurbs |> Map.tryFind m |> Option.defaultValue ""
        yield (if blurb = "" then m else $"{m} — {blurb}")

        for mem in moduleMembersOf te m do
            let g = memberGlance $"{m}.{mem}"
            yield (if g = "" then $"{m}.{mem}" else $"{m}.{mem} — {g}")

    // types too: #help documents them [D:find-types]
    for t in te.Types |> Map.keys |> Seq.filter (fun t -> Char.IsUpper t[0]) |> Seq.sort do
        let g = memberGlance t
        yield (if g = "" then $"{t} — type" else $"{t} — {g}")

    // the bare builtins and the forms: every name `#help` answers is found
    for f in
        Builtins.builtinDocs.Value
        |> Map.keys
        |> Seq.filter (fun k -> not (k.Contains '.') && not (Map.containsKey k te.Types))
        |> Seq.sort do
        let g = memberGlance f
        yield (if g = "" then f else $"{f} — {g}")

    for docs in [ Builtins.primitiveDocs; Builtins.operatorDocs; Builtins.attrDocs ] do
        for KeyValue(name, text) in docs do
            yield $"{name} — {text.Replace('\n', ' ')}"
]

/// the fallback (and the piped behavior): case-insensitive substring
/// filter over the candidate lines — name and glance text both match
let private findFallback (te: TypeEnv) (query: string) : string =
    if query = "" then
        "#find <query> — fuzzy-search modules, members and types (interactive with fzf at a tty; a substring filter otherwise)"
    else
        let w = glanceWidth ()

        let has (text: string) =
            text.Contains(query, StringComparison.OrdinalIgnoreCase)

        // a name that matches comes before a summary that mentions it, an
        // exact name first
        let rank (l: string) =
            let name =
                match l.IndexOf " — " with
                | -1 -> l
                | i -> l.Substring(0, i)

            if String.Equals(name, query, StringComparison.OrdinalIgnoreCase) then
                0
            elif name.EndsWith("." + query, StringComparison.OrdinalIgnoreCase) then
                1
            elif has name then
                2
            else
                3

        let hits = findCandidates te |> List.filter has |> List.sortBy rank

        // a line is cut to the screen; a pipe takes it whole, so what
        // matched is always there to read
        let shown (l: string) =
            if Console.IsOutputRedirected then l else clipTo w l

        if List.isEmpty hits then
            $"#find: no matches for '{excerpt query}'"
        else
            hits |> List.map shown |> String.concat "\n"

/// the fzf path: feed the candidates, `{1}` (the name field) previews
/// via the running binary's own --repl-doc, selection prints the exact
/// `#help <name>` answer. Cancel (130/Esc) prints nothing.
let private findFzf (te: TypeEnv) (query: string) : string option =
    try
        let psi = Diagnostics.ProcessStartInfo((Contracts.locateTool "fzf").Value)

        // candidate names carry weir glyphs' module dots only, but the
        // same reasoning as Ctrl+R holds: literal fuzzy matching is the
        // correct default, and last-flag-wins lets finderFlags restore
        // `--extended` [D:repl-quality]
        psi.ArgumentList.Add "--no-extended"

        // the live preview: the running binary renders its own docs
        // headlessly — never assume `weir` is on PATH
        let exe =
            match Environment.ProcessPath with
            | null -> "weir"
            | p -> p

        psi.ArgumentList.Add "--preview"
        psi.ArgumentList.Add(previewWord exe + " --repl-doc {1}")

        for f in config.FinderFlags do
            psi.ArgumentList.Add f

        if query <> "" then
            psi.ArgumentList.Add "--query"
            psi.ArgumentList.Add query

        psi.RedirectStandardInput <- true
        psi.RedirectStandardOutput <- true
        psi.UseShellExecute <- false // fzf draws its UI on /dev/tty directly

        use p = Diagnostics.Process.Start psi

        // the same feed guard as Ctrl+R's [D:repl-quality]: a selection
        // can land before every candidate streamed, and the broken pipe
        // must not read as a cancel
        try
            for line in findCandidates te do
                p.StandardInput.WriteLine line

            p.StandardInput.Close()
        with :? IO.IOException ->
            ()

        let sel = p.StandardOutput.ReadToEnd().TrimEnd('\n', '\r')
        p.WaitForExit()

        // pop the kitty keyboard stack unconditionally — the same
        // unkillable-child guard Ctrl+R's fzf spawn carries [D:binary-echo]
        if not Console.IsOutputRedirected then
            Console.Out.Write "\x1b[<u"
            Console.Out.Flush()

        if p.ExitCode = 0 && sel <> "" then
            // the name is the first whitespace-delimited field ({1} for
            // the preview, the same split here)
            Some((sel.Split ' ')[0])
        else
            None
    with _ ->
        None

let private findDirective (te: TypeEnv) (query: string) =
    let interactive =
        not Console.IsInputRedirected
        && not Console.IsOutputRedirected
        && (Contracts.locateTool "fzf").IsSome

    if interactive then
        match findFzf te query with
        | Some name -> Console.WriteLine(renderHelpDirective te name)
        | None -> () // cancel: no output, the session continues
    else
        Console.WriteLine(renderHelp (findFallback te query))

/// test seams [D:help-find] (as parseAliasLineForTest does): the
/// deterministic pieces, against the builtin session env
let helpTextForTest (arg: string) : string = helpDirective false initial.TypeEnv arg

/// the tty pipeline with the gate forced on [D:help-tint] — the unit
/// pins' seam for the composed tint (signature, example, prose spans)
let helpTintedForTest (arg: string) : string =
    renderHelpText true (helpDirective true initial.TypeEnv arg)

/// the example tint's resolver, exposed so the pins can call the input
/// colorizer with the same verdict the help render uses [D:help-tint]
let knownForTest: string -> bool = knownIn initial.TypeEnv

/// the alias-aware membership's seam [D:command-head-alias]: the pins
/// call the one membership with an explicit alias set — no ref poking
let knownWithAliasesForTest (aliases: Set<string>) : string -> bool = knownInWith aliases initial.TypeEnv
let findFallbackForTest (query: string) : string = findFallback initial.TypeEnv query
let findCandidatesForTest () : string list = findCandidates initial.TypeEnv

/// `weir doc` [D:weir-doc]: the `#help` answers without a session, for
/// the builtin surface — a name, the module list, a search
type DocAnswer =
    | DocText of string
    | DocMiss of string

let private forDoc (text: string) = text.Replace("#help ", "weir doc ")

let private docMiss (prefix: string) (text: string) =
    DocMiss("weir doc: " + forDoc (text.Substring prefix.Length))

let docForms () : string list =
    Builtins.builtinDocs.Value
    |> Map.keys
    |> Seq.filter (fun k -> not (k.Contains '.') && not (Map.containsKey k initial.TypeEnv.Types))
    |> List.ofSeq

let docAnswer (name: string) : DocAnswer =
    match name.Trim() with
    | "" ->
        DocText(
            helpDirective false initial.TypeEnv "modules"
            + "\n\nForms and keywords:\n  "
            + (docForms () |> String.concat ", ")
            + "\n\nweir doc <name> shows a module, a member, a type or a form; weir doc --find <text> searches"
        )
    | name ->
        let answer (name: string) =
            match helpDirective false initial.TypeEnv name with
            | text when text.StartsWith "#help: " -> docMiss "#help: " text
            | text -> DocText(forDoc text)

        // a form asked for with its argument (`within tmp`, `let rec`)
        // answers as the word that has the doc
        let words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        let forms = docForms ()

        match answer name with
        | DocMiss _ as miss when words.Length > 1 ->
            // `from yaml stream` is `from yaml`'s before it is `from`'s
            let headed =
                [ words.Length - 1 .. -1 .. 2 ]
                |> List.map (fun n -> String.concat " " (Array.take n words))
                |> List.tryFind (fun head -> List.contains head forms)

            match
                headed
                |> Option.orElse (words |> Array.tryFind (fun w -> List.contains w forms))
            with
            | Some form -> answer form
            | None -> miss
        | a -> a

/// a module of the project or a vendored one, as `#help` answers after an
/// import [D:weir-doc]: the file (`./lib/x.weir`) or the vendored name
/// (`weir:ci`), then optionally one member or type of it
let docModule (target: string) (mem: string option) : DocAnswer =
    let at = {
        Start = { Line = 1; Col = 1 }
        End = { Line = 1; Col = 1 }
    }

    match ModuleLoader.sessionImportLoader target at None with
    | Error e ->
        let where =
            match e.File with
            | Some f -> $"{Types.quoteData f}:{e.Line}:{e.Col}: "
            | None -> ""

        DocMiss $"weir doc: {where}{e.Message}"
    | Ok lm when Map.containsKey lm.Alias initial.TypeEnv.Modules ->
        // the name an import refuses [D:doc-module-name]: merged over the
        // module weir has, the file's members would answer as that module's
        DocMiss
            $"weir doc: {Types.quoteData target} is the module '{lm.Alias}', and {lm.Alias} is a module weir has — its members would be shown as that module's (a script imports it under another name with 'as')"
    | Ok lm ->
        let te = Statements.mergeModule initial.TypeEnv lm
        let prefix = lm.Alias + "."
        let keptDocs, keptPaths = initDocs, importPaths

        initDocs <-
            lm.MemberDocs
            |> Map.fold (fun acc n d -> Map.add $"{prefix}{n}" d acc) initDocs
            |> withModuleDoc lm

        try
            let name =
                match mem with
                | Some m -> prefix + m
                | None -> lm.Alias

            // a type of the module answers under the key the env holds it by
            let typeKey =
                mem
                |> Option.bind (fun m -> te.ModuleTypes |> Map.tryFind lm.Alias |> Option.bind (Map.tryFind m))

            let asked =
                match typeKey with
                | Some key -> helpDirective false te key
                | None -> helpDirective false te name

            match asked with
            | text when text.StartsWith "#help: " -> docMiss "#help: " text
            | text when mem.IsNone ->
                let types =
                    match lm.TypeNames with
                    | [] -> ""
                    | ts -> "\ntypes: " + String.concat ", " ts

                DocText(
                    (forDoc text)
                        .Replace(
                            $"weir doc {lm.Alias}.<member> shows one member's doc",
                            $"weir doc {target} <name> shows one member or type"
                        )
                    + types
                )
            | text -> DocText(forDoc text)
        finally
            initDocs <- keptDocs
            importPaths <- keptPaths

let docFind (query: string) : DocAnswer =
    match findFallback initial.TypeEnv query with
    | text when text.StartsWith "#find: " -> docMiss "#find: " text
    | text -> DocText text

/// one name as data: what it is, and the fields its kind has
let docJson (name: string) : DocAnswer =
    let te = initial.TypeEnv
    let name = Builtins.docHead (name.Trim())

    let docFields (d: Builtins.BuiltinDoc option) =
        Json.jfields {
            "summary", d |> Option.map (fun d -> forDoc d.Summary)
            "example", d |> Option.bind _.Example
            "pointer", d |> Option.bind (fun d -> d.Pointer |> Option.map forDoc)
        }

    let build (obj: System.Text.Json.Utf8JsonWriter -> unit) =
        use ms = new MemoryStream()

        use w =
            new System.Text.Json.Utf8JsonWriter(
                ms,
                System.Text.Json.JsonWriterOptions(
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
                )
            )

        obj w
        w.Flush()
        DocText(Text.Encoding.UTF8.GetString(ms.ToArray()))

    let memberOf (m: string) (mem: string) (ty: Ty) =
        let q = $"{m}.{mem}"
        let d = Map.tryFind q Builtins.builtinDocs.Value

        Json.jobj {
            "name", q
            "kind", "member"
            "signature", formatSignature q (d |> Option.map _.Params |> Option.defaultValue []) ty
            yield! docFields d
        }

    match name.Split '.' with
    | [| m |] when Map.containsKey m te.Modules ->
        build (
            Json.jobj {
                "name", m
                "kind", "module"
                "summary", Map.tryFind m Builtins.moduleBlurbs
                "members", [ for KeyValue(mem, sch) in te.Modules[m] -> memberOf m mem sch.Ty ]
            }
        )
    | [| m; mem |] when te.Modules |> Map.tryFind m |> Option.exists (Map.containsKey mem) ->
        build (memberOf m mem te.Modules[m].[mem].Ty)
    | _ ->
        match Map.tryFind name te.Types, Map.tryFind name Builtins.builtinDocs.Value, bareAliasHome te name with
        | Some def, d, _ ->
            build (
                Json.jobj {
                    "name", name
                    yield! docFields d

                    match def with
                    | Types.Record r ->
                        "kind", "record"

                        "fields",
                        [
                            for f, ty in r.Fields ->
                                Json.jobj {
                                    "name", f
                                    "type", Types.formatTy ty
                                }
                        ]
                    | Types.Union u ->
                        "kind", "union"

                        "cases",
                        [
                            for c, payload in u.Cases ->
                                Json.jobj {
                                    "name", c
                                    "payload", payload |> Option.map Types.formatTy
                                }
                        ]
                }
            )
        | None, _, Some home -> build (memberOf home name te.Modules[home].[name].Ty)
        | None, Some d, None ->
            build (
                Json.jobj {
                    "name", name
                    "kind", "form"

                    "signature",
                    Map.tryFind name te.Values
                    |> Option.map (fun sch -> formatSignature name d.Params sch.Ty)

                    yield! docFields (Some d)
                }
            )
        | None, None, None ->
            let topic =
                [
                    "operator", Builtins.operatorDocs
                    "type", Builtins.primitiveDocs
                    "attribute", Builtins.attrDocs
                ]
                |> List.tryPick (fun (kind, docs) -> Map.tryFind name docs |> Option.map (fun text -> kind, text))

            match topic with
            | Some(kind, text) ->
                build (
                    Json.jobj {
                        "name", name
                        "kind", kind
                        "summary", text
                    }
                )
            | None ->
                docAnswer name
                |> (function
                | DocMiss m -> DocMiss m
                | DocText t -> DocMiss("weir doc: " + t))

/// a prompt session seam [D:repl-import]: each call runs one entry
/// through the single-line path's check + eval (a `#help` entry through
/// the directive) and answers what it printed; the session carries
/// between calls, and the second function reads its type env
let sessionForTest () : (string -> string) * (unit -> TypeEnv) =
    let st = ref initial

    let run (entry: string) =
        let old = Console.Out
        use sw = new StringWriter()
        Console.SetOut sw

        try
            if entry.StartsWith "#help " then
                Console.WriteLine(helpDirective false st.Value.TypeEnv (entry.Substring 6))
            else
                let ll = Assemble.singleLine (Assemble.stripComment entry)

                match checkWith sessionImport st.Value ll with
                | Ok chk -> st.Value <- evalCheckedBody entry st.Value chk
                | Error d ->
                    let at =
                        match d.File with
                        | Some f -> $"{f}:{d.PhysLine}:{d.PhysCol}: "
                        | None -> ""

                    Console.WriteLine $"error: {at}{d.Message}"
        finally
            Console.SetOut old

        sw.ToString()

    run, (fun () -> st.Value.TypeEnv)

// ---- #infer [D:repl-infer]: draft named types from a sample ----------
// The directive owns its parse (string-match, like #help): split the
// line on the literal ` from ` and ` as ` markers, evaluate the source
// as an ordinary weir expression once, parse the resulting seq<string>
// by the named adapter, walk it to a set of named `type` decls, inject
// them into the session TypeEnv (the same path a typed `type` line
// takes), and print `defined: …` plus any inference notes. `check`
// stays evaluation-free — this is the runtime's exploration surface.

/// split "src from fmt as Name" on the literal markers; source may be
/// empty (defaults to `it`). Returns (source, format, name) or an error.
let private inferUsage =
    "#infer <source> |> from <json|jsonl|yaml|table|csv> as <Name> (the last result is 'it')"

// the directive reads as the language does [D:infer-piped]: a source
// piped into the adapter, `as <Name>` where the type would stand. The
// two spellings it had before the pipe — no `|>`, and no source at all
// (the last result) — still read, and say so: `legacy` is the line to
// write instead
let private parseInfer (rest: string) : Result<string * string * string * string option, string> =
    // find ` as ` last (a name has no spaces), ` from ` before it
    let asIdx = rest.LastIndexOf " as "

    if asIdx < 0 then
        Error $"{inferUsage} — missing 'as <Name>'"
    else
        let head = rest.Substring(0, asIdx)
        let name = rest.Substring(asIdx + 4).Trim()
        let fromIdx = head.LastIndexOf " from "

        let piped (source: string) (fmt: string) =
            $"#infer {source} |> from {fmt} as {name}"

        if fromIdx < 0 then
            // "#infer from json as N": an empty source, the last result
            if head.TrimStart().StartsWith "from " then
                let fmt = head.TrimStart().Substring(5).Trim()
                Ok("", fmt, name, Some(piped "it" fmt))
            else
                Error $"{inferUsage} — missing 'from <format>'"
        else
            let s = head.Substring(0, fromIdx).Trim()
            let fmt = head.Substring(fromIdx + 6).Trim()

            if s.EndsWith "|>" then
                Ok(s.Substring(0, s.Length - 2).TrimEnd(), fmt, name, None)
            else
                Ok(s, fmt, name, Some(piped s fmt))

/// evaluate a source expression to a seq<string> for the adapter (checked
/// against the session env, evaluated once); teaches on a non-seq<string>
let private evalSource (state: State) (source: string) : Result<string list, string> =
    let ll = Assemble.singleLine (Assemble.stripComment source)

    match checkWith ModuleLoader.scriptOnlyImport state ll with
    | Error d -> Error $"#infer: the source does not check: {d.Message}"
    | Ok chk ->
        let teOpt =
            match chk.Kind with
            | Statements.KExpr te
            | Statements.KCmd te
            | Statements.KLet(_, _, te) -> Some te
            | _ -> None

        match teOpt with
        | None -> Error "#infer: the source must be an expression that produces seq<string>"
        | Some te ->
            if not (isSeqOf TStr te.Ty) then
                // the streamed-`it` misuse teach rides here too
                // [D:repl-it]: `#infer it from yaml` after a streamed
                // command reads a unit `it` — append the capture repair
                let repair =
                    if te.Ty = TUnit && lastStreamed.IsSome && referencesIt source then
                        "\n" + streamedItRepair lastStreamed
                    else
                        ""

                Error
                    $"#infer: the source has type {formatTy te.Ty}; the adapter needs seq<string> (a captured JSON/YAML sample){repair}"
            else
                try
                    asEntry (fun () ->
                        match Eval.eval state.Values te with
                        | Eval.VSeq items ->
                            Ok(
                                items
                                |> Seq.map (fun v ->
                                    match v with
                                    | Eval.VStr s -> s
                                    | _ -> "")
                                |> List.ofSeq
                            )
                        | _ -> Error "#infer: the source did not produce a sequence")
                with
                | Eval.ExitRequest _ -> reraise ()
                | ex -> Error $"#infer: evaluating the source raised: {ex.Message}"

/// the drafted-type diagnostic [D:infer-diagnostic]: the drafted text
/// is weir's own synthesis, so a check failure is a generated-field bug
/// the user must see — number the drafted lines and render the
/// offending one with a caret, the same shape weir's normal parse/type
/// errors use (line:col + snippet), so the user can tell which
/// generated field is bad.
let formatDraftedDiag (physical: string list) (d: Statements.StmtDiag) : string =
    let line = physical |> List.tryItem (d.PhysLine - 1) |> Option.defaultValue ""

    let caretWidth =
        match d.PhysEnd with
        | Some(el, ec) when el = d.PhysLine -> max 1 (ec - d.PhysCol)
        | _ -> 1

    let caret = String(' ', max 0 (d.PhysCol - 1)) + String('^', caretWidth)
    let on = Types.Color.onStdout.Value

    String.concat "\n" [
        $"#infer: a drafted type did not check at line {d.PhysLine}, col {d.PhysCol}: {d.Message}"
        "  " + line
        "  " + Types.Color.red on caret
    ]

/// inject the decl text (multi-line `type` blocks) into the session,
/// returning the new state and the ordered list of defined type names.
/// Reuses the assembler + checkStatement — the multiline submission path.
let private injectDecls (state: State) (declText: string list) : Result<State * string list, string> =
    // each decl is a multi-line `type` block — split to physical lines so
    // the assembler groups them (the multiline-submission path)
    let physical = declText |> List.collect (fun d -> d.Split '\n' |> List.ofArray)

    let numbered = numberedCode physical

    match Assemble.assemble numbered with
    | Error msg -> Error $"#infer: the drafted types did not assemble: {msg}"
    | Ok lls ->
        let rec go (st: State) (defined: string list) rest =
            match rest with
            | [] -> Ok(st, List.rev defined)
            | (ll: Assemble.LogicalLine) :: tail ->
                match checkWith ModuleLoader.scriptOnlyImport st ll with
                | Error d -> Error(formatDraftedDiag physical d)
                | Ok chk ->
                    match chk.Kind with
                    | Statements.KType(decl, validator) ->
                        let st' = {
                            st with
                                TypeEnv = chk.Env
                                Values = fst (boundBy st.Values chk.Kind)
                        }

                        go st' (decl.Name :: defined) tail
                    | _ -> Error "#infer: a drafted statement was not a type declaration"

        go state [] lls

// ---- #infer let [D:infer-one-shot]: draft, declare, and bind in one --
// The one-shot form owns the whole motion the manual flow hand-operates
// (freeze, #infer, re-parse): evaluate the source ONCE, draft + inject
// the types, then bind the name to the value parsed from the SAME
// sample — the freeze and the double-run hazard both disappear. The
// binding rides the ordinary let path (check, eval, echo), against a
// hidden materialized copy of the sample; #save records the honest
// two-part spelling (the type decls + a plain `let x = src |> from fmt
// Name`), never the directive line — the distilled file stays the
// checkable language.

/// the `as _` auto-name [D:infer-one-shot]: every nested name is
/// already derived, `_` extends that to the root — the first free TypeN
let private autoTypeName (taken: Set<string>) : string =
    let mutable n = 1

    while Set.contains $"Type{n}" taken do
        n <- n + 1

    $"Type{n}"

let private inferLetUsage =
    "#infer let <name> = <source> |> from <json|jsonl|yaml|table|csv> as <Name|_>"

let private isBinderName (s: string) =
    s <> ""
    && (Char.IsLetter s[0] || s[0] = '_')
    && s |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '_')

/// split "let <name> = <source> |> from <fmt> as <Name|_>" on the
/// literal markers — the directive's own parse, like parseInfer
let private parseInferLet (rest: string) : Result<string * string * string * string, string> =
    let body = rest.Substring 3
    let eqIdx = body.IndexOf '='

    if eqIdx < 0 then
        Error $"{inferLetUsage} — missing '='"
    else
        let binder = body.Substring(0, eqIdx).Trim()
        let rhs = body.Substring(eqIdx + 1)
        let asIdx = rhs.LastIndexOf " as "

        if asIdx < 0 then
            Error $"{inferLetUsage} — missing 'as <Name|_>'"
        else
            let name = rhs.Substring(asIdx + 4).Trim()
            let head = rhs.Substring(0, asIdx)
            let fromIdx = head.LastIndexOf "|> from "

            if fromIdx < 0 then
                Error $"{inferLetUsage} — missing '|> from <format>'"
            else
                let source = head.Substring(0, fromIdx).Trim()
                let fmt = head.Substring(fromIdx + 8).Trim()

                if not (isBinderName binder) || Set.contains binder Parser.keywords then
                    Error $"{inferLetUsage} — '{binder}' is not a bindable name"
                elif source = "" then
                    Error $"{inferLetUsage} — missing the source expression"
                else
                    Ok(binder, source, fmt, name)

/// bind `binder` to the sample parsed by `from <fmt> <spelling>` — the
/// sample rides a hidden materialized binding so the command never
/// re-runs [D:infer-one-shot]; the ordinary let path does the check,
/// eval, and echo, then the hidden name scrubs
let private bindParsed
    (state: State)
    (binder: string)
    (source: string)
    (fmt: Infer.Format)
    (spelling: string)
    (lines: string list)
    : State =
    let fmtWord =
        match fmt with
        | Infer.Json -> "json"
        | Infer.Jsonl -> "jsonl"
        | Infer.Yaml -> "yaml"
        | Infer.Table -> "table"
        | Infer.Csv -> "csv"

    let hidden =
        let free (n: string) =
            n <> binder
            && not (Map.containsKey n state.Values)
            && not (Map.containsKey n state.TypeEnv.Values)

        Seq.initInfinite (fun i -> if i = 0 then "inferSample" else $"inferSample{i}")
        |> Seq.find free

    let scratch = {
        state with
            TypeEnv = {
                state.TypeEnv with
                    Values = Map.add hidden (Types.generalize (TSeq TStr)) state.TypeEnv.Values
            }
            Values = Map.add hidden (Eval.VSeq(lines |> List.map Eval.VStr |> Seq.ofList)) state.Values
    }

    let scrub (st: State) = {
        st with
            TypeEnv = {
                st.TypeEnv with
                    Values = Map.remove hidden st.TypeEnv.Values
            }
            Values = Map.remove hidden st.Values
    }

    let adapter = $"from {fmtWord} {spelling}"
    let stmt = $"let {binder} = {hidden} |> {adapter}"
    let ll = Assemble.singleLine stmt

    match checkWith ModuleLoader.scriptOnlyImport scratch ll with
    | Error d ->
        Console.WriteLine $"#infer: the binding does not check: {d.Message}"
        state
    | Ok chk ->
        let st = scrub (evalCheckedBody stmt scratch chk)

        // #save's honest spelling [D:infer-one-shot]: the drafted types
        // recorded by the caller plus the plain read — a re-run of the
        // source is exactly what a distilled script means
        if not lastErrored && isNamedBinder binder then
            let text = $"let {binder} = {source} |> {adapter}"
            recordDef binder text text

        st

let private inferNameRefusal (name: string) : string option =
    // `as seq<Row>`: the note says the value reads as `seq<Row>`, and the
    // name to give is the element's [D:repl-infer]
    let wrapped =
        Text.RegularExpressions.Regex.Match(name, @"^(?:seq|list|array)\s*<\s*([A-Za-z_][A-Za-z0-9_]*)\s*>$")

    if wrapped.Success then
        let inner = wrapped.Groups[1].Value

        Some
            $"#infer: 'as' names the type to define, and that is one row's — write 'as {inner}'. An array sample then reads as 'list<{inner}>', a jsonl one as 'seq<{inner}>'"
    elif name <> "_" && (name = "" || not (Char.IsUpper name[0])) then
        Some $"#infer: the type name '{name}' must start with an uppercase letter ('_' auto-names)"
    elif
        name <> "_"
        && Set.contains name (Infer.takenTypeNames Check.builtinTypeNames.Keys)
    then
        // the 'as'-name is the user's choice [D:repl-infer]: a
        // builtin name could never be referenced (the builtin
        // wins every use), and renaming their choice silently
        // would be worse — refuse with the teaching
        Some
            $"#infer: '{name}' is a built-in type — a drafted '{name}' could never be referenced (the built-in wins every use); pick another 'as' name"
    else
        None

let private reportDrafted (decls: string list) (defined: string list) (notes: Infer.Note list) =
    // the drafted types are session declarations —
    // record each as a `TDef` carrying its clean
    // multi-line text (not the assembler's
    // control-char-joined logical line) so #save
    // distills runnable `type` decls, deduped by name
    for d in decls do
        // "type <Name> = …" — the name keys dedup
        let declName =
            match d.Trim().Split([| ' '; '\n' |]) with
            | arr when arr.Length >= 2 -> arr[1]
            | _ -> ""

        recordDef declName d d

    let count = List.length defined

    Console.WriteLine $"""defined: {String.concat ", " defined} ({count} type{if count = 1 then "" else "s"})"""

    // a note may quote the sample's own text [D:tty-diag-sanitize]
    for n in notes do
        diagLine $"  note: {n}"

let private inferLetDirective (state: State) (rest: string) : State =
    let fail (msg: string) =
        diagLine msg
        state

    match parseInferLet rest with
    | Error msg -> fail msg
    | Ok(binder, source, fmtStr, name) ->
        match Infer.parseFormat fmtStr with
        | Error msg -> fail msg
        | Ok fmt ->
            match inferNameRefusal name with
            | Some msg -> fail msg
            | None ->
                match evalSource state source with
                | Error msg -> fail msg
                | Ok lines ->
                    let taken =
                        Infer.takenTypeNames (Seq.append Check.builtinTypeNames.Keys (Map.keys state.TypeEnv.Types))

                    let name = if name = "_" then autoTypeName taken else name

                    // the read spelling rides the top shape
                    // [D:infer-one-shot]: `from json T` reads one
                    // document, a top-level array document reads
                    // `from json seq<T>`; jsonl and table read rows ->
                    // seq<T> with the bare name in the slot
                    let inferred =
                        match fmt with
                        | Infer.Table
                        | Infer.Csv ->
                            Infer.infer Parser.keywords taken fmt name lines
                            |> Result.map (fun (decls, notes) -> decls, notes, name)
                        | _ ->
                            Infer.nodeOf fmt lines
                            |> Result.map (fun node ->
                                let decls, notes = Infer.inferDeclsNoting false Parser.keywords taken name node

                                let spelling =
                                    match fmt, node with
                                    | (Infer.Json | Infer.Yaml), Infer.IArr _ -> $"list<{name}>"
                                    | _ -> name

                                decls, notes, spelling)

                    match inferred with
                    | Error msg -> fail msg
                    | Ok(decls, notes, spelling) ->
                        match injectDecls state decls with
                        | Error msg -> fail msg
                        | Ok(state', defined) ->
                            reportDrafted decls defined notes

                            // no root record to read into (a scalar or
                            // open-map top) — the notes above carry the
                            // read spelling; any types stay defined
                            if not (List.contains name defined) then
                                Console.WriteLine
                                    $"#infer: the sample drafts no '{name}' record (its top level is a scalar or an open mapping) — nothing bound; the notes give the read spelling"

                                state'
                            else
                                bindParsed state' binder source fmt spelling lines

let private inferDirective (state: State) (rest: string) : State =
    // the one-shot form [D:infer-one-shot] heads with `let` — a source
    // expression can never begin with the statement keyword
    if rest = "let" || rest.StartsWith "let " then
        inferLetDirective state rest
    else
        let fail (msg: string) =
            diagLine msg
            state

        match parseInfer rest with
        | Error msg -> fail msg
        | Ok(source, fmtStr, name, legacy) ->
            match Infer.parseFormat fmtStr with
            | Error msg -> fail msg
            | Ok fmt ->
                // an empty source defaults to `it` — the last result
                let sourceExpr, sourceMissing =
                    if source = "" then
                        (if Map.containsKey "it" state.TypeEnv.Values then
                             "it", false
                         else
                             "", true)
                    else
                        source, false

                let refusal =
                    if sourceMissing then
                        Some
                            "#infer: no prior result — write '#infer <source> |> from … as <Name>', or run an expression first (it binds 'it')"
                    else
                        inferNameRefusal name

                match refusal with
                | Some msg -> fail msg
                | None ->
                    match evalSource state sourceExpr with
                    | Error msg -> fail msg
                    | Ok lines ->
                        // derived names dodge every name the session already
                        // resolves [D:repl-infer] — a taken landing would be
                        // injected-and-shadowed, never usable
                        let taken =
                            Infer.takenTypeNames (Seq.append Check.builtinTypeNames.Keys (Map.keys state.TypeEnv.Types))

                        // `as _` joins the derived-name family here too
                        // [D:infer-one-shot]
                        let name = if name = "_" then autoTypeName taken else name

                        match Infer.infer Parser.keywords taken fmt name lines with
                        | Error msg -> fail msg
                        | Ok(decls, notes) ->
                            match injectDecls state decls with
                            | Error msg -> fail msg
                            | Ok(state', defined) ->
                                reportDrafted decls defined notes

                                legacy
                                |> Option.iter (fun line ->
                                    Console.WriteLine
                                        $"  note: write this as '{line}' — #infer without '|>' is going away")

                                state'

// ---- #save [D:repl-save]: distill the session to a runnable script ----
// Option B: a REPL session is scratch; `#save <path>` crystallizes its
// reusable definitions and guarantees the written file `weir check`s
// clean. It keeps `type` decls and named `let` bindings (the
// transcript's `TDef`s — carrying their real multi-line source), drops
// the bare-echo scratch and unit effect echoes, dedups a re-declared
// name to its last definition (survivor order preserved), then
// auto-qualifies bare aliases (map -> Seq.map) and formats. The check
// guarantee is the last gate: a survivor that still does not check — a
// named binding whose RHS references session-only state
// (`let gobeldy = it`), or one left unused once its consumers dropped —
// is removed, and #save prints a dropped-count note. Injected #infer
// types are ordinary `type` decls.

// one distilled statement: its dedup key (a type/binder name) and its
// physical source lines (already qualified)
type private DistillStmt = {
    Key: string
    Lines: string list
    IsType: bool
}

// dedup by key, keeping the last definition, preserving survivor order.
// A re-declared `type Color`/rebound `let x` keeps only its final form.
// The indices (into `stmts`) of the survivors.
let private dedupLast (stmts: DistillStmt list) : Set<int> =
    let lastIdx =
        stmts
        |> List.mapi (fun i s -> s.Key, i)
        |> List.fold (fun m (k, i) -> Map.add k i m) Map.empty

    stmts
    |> List.mapi (fun i s -> i, s)
    |> List.filter (fun (i, s) -> Map.find s.Key lastIdx = i)
    |> List.map fst
    |> Set.ofList

// a `cmd-not-found` diagnostic that names the REPL-only `it` [D:repl-it]:
// `it` can never be a real script command (a warning at check time, but
// in a distilled file it is always a session-only reference), so #save
// treats it as a drop trigger — the `let x = it` the guarantee must
// remove. The message is `command not found on PATH: it{. hint | — …}`,
// so a `PATH: it` followed by a word boundary is the exact signal.
let private namesSessionIt (d: Diagnostics.Diagnostic) : bool =
    d.Code = "cmd-not-found"
    && (let marker = "command not found on PATH: it"

        d.Message.StartsWith marker
        && (d.Message.Length = marker.Length
            || (let c = d.Message[marker.Length] in c = '.' || c = ' ')))

// a `cmd-not-found` diagnostic whose word is a name the SESSION bound:
// in the distilled file that word is a dangling reference (its binding
// was dropped, or a redeclaration moved below its reader by the dedup),
// which a script reads as a phantom command — check warns, run fails.
// The guarantee treats it as `it` is treated [D:repl-save].
let private namesSessionBinding (sessionNames: Set<string>) (d: Diagnostics.Diagnostic) : bool =
    d.Code = "cmd-not-found"
    && (let m =
            Text.RegularExpressions.Regex.Match(d.Message, @"^command not found on PATH: ([A-Za-z_][A-Za-z0-9_]*)")

        m.Success && sessionNames.Contains m.Groups[1].Value)

// the name a dangling-reference diagnostic is about: a phantom command
// (`f x`, `xs |> …`) or an unbound variable (`[a; 2]`)
let private danglingName (d: Diagnostics.Diagnostic) : string option =
    let pattern =
        match d.Code with
        | "cmd-not-found" -> Some @"^command not found on PATH: ([A-Za-z_][A-Za-z0-9_]*)"
        | "unbound" -> Some @"^unbound variable '([A-Za-z_][A-Za-z0-9_]*)'"
        | _ -> None

    pattern
    |> Option.bind (fun pat ->
        let m = Text.RegularExpressions.Regex.Match(d.Message, pat)
        if m.Success then Some m.Groups[1].Value else None)

// the distill-fatal diagnostics for a candidate file, [] when clean.
// Line-split each block, assemble the file, analyze it (the synthetic
// path is used only for import resolution — none here — and messages).
// Distill-fatal = any error-severity diagnostic, a session-only `it`
// reference, or a dangling reference to a session-bound name (warnings
// the guarantee still must act on).
let private candidateErrors (sessionNames: Set<string>) (stmts: DistillStmt list) : Diagnostics.Diagnostic list =
    let lines = stmts |> List.collect (fun s -> s.Lines)

    if List.isEmpty lines then
        []
    else
        let diags, _, _, _, _ = Analyze.analyzeLines "#save" lines

        diags
        |> List.filter (fun d -> d.Severity = "error" || namesSessionIt d || namesSessionBinding sessionNames d)

// protect a self-contained-but-unused binder [D:repl-save]: the
// unused-binding law refuses a top-level `let x = <<<…>>>` that nothing
// reads, but a distilled definition is the product, not scratch — so it
// is kept, the finding's own binder `_`-prefixed (the deliberate-discard
// escape, which the law exempts) rather than dropped. The finding's
// line:col places the `_`, so a pattern binder is renamed in place
// (`let (a, _b) = …`) and the pattern itself is never touched. This is
// not a session-only-state drop and is not counted. A `type` decl never
// needs this (types do not trip unused-binding). `localLine` is 0-based
// within the statement, `col` 1-based.
let private protectUnusedAt (s: DistillStmt) (localLine: int) (col: int) (name: string) : DistillStmt =
    let at = col - 1

    match List.tryItem localLine s.Lines with
    | Some line when
        name <> ""
        && not (name.StartsWith "_")
        && at >= 0
        && at + name.Length <= line.Length
        && String.CompareOrdinal(line, at, name, 0, name.Length) = 0
          ->
          {
              s with
                  Lines = s.Lines |> List.mapi (fun i l -> if i = localLine then l.Insert(at, "_") else l)
          }
    | _ -> s

// The check guarantee [D:repl-save]: return the survivors that check
// clean, plus the count dropped for referencing session-only state. Two
// moves, in order:
//   1. Protect — if the only errors are unused-binding, `_`-prefix those
//      named lets (a self-contained definition is kept, not dropped) and
//      recheck. Not counted as a drop.
//   2. Drop — otherwise remove the last survivor whose removal lets the
//      rest check (falling back to the last survivor for progress), the
//      one that referenced session-only state (`it`, an unbound name).
// A binding used only by a later survivor is kept (the whole-file check
// sees the forward reference). The loop always shrinks the candidate set
// or resolves the unused set, so it terminates.
// Which survivor owns a candidate-file line? Blocks are concatenated in
// order, each contributing `Lines.Length` physical lines — so a running
// offset maps a 1-based file line to the survivor index containing it.
// The owner's index and the line's 0-based position within it.
let private ownerAt (kept: DistillStmt list) (fileLine: int) : (int * int) option =
    let rec go idx offset rest =
        match rest with
        | [] -> None
        | (s: DistillStmt) :: tail ->
            let n = s.Lines.Length

            if fileLine >= offset + 1 && fileLine <= offset + n then
                Some(idx, fileLine - offset - 1)
            else
                go (idx + 1) (offset + n) tail

    go 0 0 kept

let private ownerOf (kept: DistillStmt list) (fileLine: int) : int option = ownerAt kept fileLine |> Option.map fst

// the binder an unused-binding finding names: 'b' is bound but never used
let private unusedName (d: Diagnostics.Diagnostic) : string =
    let m = Text.RegularExpressions.Regex.Match(d.Message, "^'([^']+)'")
    if m.Success then m.Groups[1].Value else ""

let rec private guaranteeChecks
    (sessionNames: Set<string>)
    (kept: DistillStmt list)
    (dropped: int)
    : DistillStmt list * int =
    let errs = candidateErrors sessionNames kept

    if List.isEmpty errs then
        kept, dropped
    else
        match kept with
        | [] -> [], dropped
        | _ ->
            // the survivors owning a session-only-state error (an `it`
            // reference, an unbound name) — these are dropped with a note.
            // A bare unused-binding is not here: it means a self-contained
            // definition nothing reads, which is protected, not dropped.
            let sessionErrs = errs |> List.filter (fun d -> not (d.Code = "unused-binding"))

            let ownersToDrop =
                sessionErrs |> List.choose (fun d -> ownerOf kept d.Line) |> List.distinct

            match ownersToDrop with
            | _ :: _ ->
                let kept' =
                    kept
                    |> List.mapi (fun j s -> j, s)
                    |> List.filter (fun (j, _) -> not (List.contains j ownersToDrop))
                    |> List.map snd

                guaranteeChecks sessionNames kept' (dropped + List.length ownersToDrop)
            | [] ->
                // only unused-binding errors remain — protect exactly the
                // lets the findings point at (a definition is the product,
                // kept not dropped) and recheck. Surgical by necessity: a
                // binder a later survivor reads is not unused, and renaming
                // it would orphan its readers into phantom commands
                // (`let _base = …` + `let _total = base |> …` — the rename
                // breaks the chain the session built). If nothing could be
                // protected (a block-local finding, an already-`_` binder),
                // drop the finding's owner for progress.
                let unusedOwners =
                    errs |> List.choose (fun d -> ownerOf kept d.Line) |> List.distinct

                // right to left, so an earlier insert never shifts a later column
                let protectedSet =
                    errs
                    |> List.sortBy (fun d -> d.Line, -d.Col)
                    |> List.fold
                        (fun (acc: DistillStmt list) d ->
                            match ownerAt acc d.Line with
                            | Some(j, localLine) ->
                                acc
                                |> List.mapi (fun i s ->
                                    if i = j then
                                        protectUnusedAt s localLine d.Col (unusedName d)
                                    else
                                        s)
                            | None -> acc)
                        kept

                if protectedSet <> kept then
                    guaranteeChecks sessionNames protectedSet dropped
                else
                    let victim =
                        unusedOwners |> List.tryHead |> Option.defaultValue (List.length kept - 1)

                    let kept' = List.removeAt victim kept

                    guaranteeChecks sessionNames kept' (dropped + 1)

// A shadowing chain survives the dedup [D:repl-save-chain]: the dedup
// keeps a name's last form only, so a survivor that read an EARLIER form
// (`let xs = xs |> …`, a `g` calling the `f` a later `let f` replaced)
// is left reading a name not yet bound. Each such dangling read restores
// the definition the session read there — the latest one of that name
// above the reader — and the file re-checks, until nothing restores. A
// script shadows a top-level let as the session did, so the restored
// chain computes the session's values. A type is never restored (a
// redeclared type is one type in a file); the readers of its old form
// are dropped by the guarantee. An echo-rebound `it` (`SaveEcho`) is
// session-only state: a read of `it` whose latest binder is an echo
// restores nothing and is dropped.
let private restoreChains (all: DistillStmt list) (kept0: Set<int>) : Set<int> =
    let indexed = all |> List.indexed

    let letNames =
        all
        |> List.filter (fun s -> not s.IsType)
        |> List.map (fun s -> s.Key)
        |> Set.ofList

    let rec go (kept: Set<int>) =
        let cand = indexed |> List.filter (fun (i, _) -> kept.Contains i)
        let stmts = List.map snd cand
        let lines = stmts |> List.collect (fun s -> s.Lines)

        let diags =
            if List.isEmpty lines then
                []
            else
                let ds, _, _, _, _ = Analyze.analyzeLines "#save" lines
                ds

        let additions =
            diags
            |> List.choose (fun d ->
                match danglingName d, ownerOf stmts d.Line with
                | Some name, Some ci when letNames.Contains name ->
                    let reader = fst (List.item ci cand)

                    indexed
                    |> List.filter (fun (p, s) -> p < reader && s.Key = name && not s.IsType)
                    |> List.tryLast
                    |> Option.bind (fun (p, s) ->
                        if List.isEmpty s.Lines || kept.Contains p then
                            None
                        else
                            Some p)
                | _ -> None)
            |> Set.ofList

        if Set.isEmpty additions then
            kept
        else
            go (Set.union kept additions)

    go kept0

/// one transcript entry handed to the distill core [D:repl-save]: a
/// definition (its dedup key, physical source, and the constructor names
/// a type binds), or an echo — which rebinds `it` [D:repl-it]
type SaveEntry =
    | SaveDef of key: string * text: string * binds: string list
    | SaveEcho

// the distill core, exposed as a seam for tests: transcript survivors
// through qualify -> dedup -> chain restore -> the check guarantee.
// Returns the final qualified lines (pre-format) and the count of
// statements dropped by the check guarantee.
let distillSession
    (r: Parser.Resolver)
    (aliasOf: string -> (string * string list) option)
    (entries: SaveEntry list)
    : string list * int =
    // a resolver that parses alias names as external heads (so an aliased
    // command line parses to an ECmd) but never rewrites them, so the head
    // keeps its source name and span for the desugar [D:command-head-alias].
    // The identity alias (the name itself, no prefix) keeps the alias table's
    // precedence over a builtin VALUE of the same name (`#alias ls = ls …`):
    // without it `ls /tmp` reads as the typed `ls` applied, and no head is found
    // a name an earlier definition bound is no alias head below it — the
    // session read it as the binding [D:alias-binding-shadow]
    let desugarR (aliasOf: string -> (string * string list) option) = {
        r with
            IsExternal = (fun n -> r.IsExternal n || (aliasOf n).IsSome)
            AliasHead = fun n -> aliasOf n |> Option.map (fun _ -> (n, []))
    }

    // qualify bare module aliases, then desugar command-head aliases (both
    // per physical line, span-based; a multi-line heredoc/type keeps its
    // real newlines)
    let rewrite (bound: Set<string>) (lines: string list) =
        let aliasOf n =
            if bound.Contains n then None else aliasOf n

        lines
        |> Fmt.qualifyBareAliasesIn bound r
        |> List.map (Fmt.desugarAliasHeads (desugarR aliasOf) aliasOf)

    let boundBefore =
        entries
        |> List.scan
            (fun acc e ->
                match e with
                | SaveDef(name, _, binds) -> Set.union acc (Set.ofList (name :: binds))
                | SaveEcho -> acc)
            Set.empty

    let qualified = [
        for e, bound in List.zip entries (List.take entries.Length boundBefore) ->
            match e with
            | SaveDef(name, physText, _) ->
                let lines = physText.Split '\n' |> Array.toList |> rewrite bound

                // a type decl, past any attribute lines above it
                let isType =
                    lines
                    |> List.map (fun l -> l.TrimStart())
                    |> List.tryFind (fun l -> l <> "" && not (l.StartsWith "[<"))
                    |> Option.exists (fun l -> l.StartsWith "type " || l.StartsWith "pub type ")

                {
                    Key = name
                    Lines = lines
                    IsType = isType
                }
            | SaveEcho -> {
                Key = "it"
                Lines = []
                IsType = false
              }
    ]

    let kept = restoreChains qualified (dedupLast qualified)

    let deduped =
        qualified
        |> List.indexed
        |> List.filter (fun (i, s) -> kept.Contains i && not (List.isEmpty s.Lines))
        |> List.map snd

    // a superseded type's constructors are session names too: a value
    // built from one dangles in the file once the type's last form wins
    let sessionNames =
        entries
        |> List.collect (function
            | SaveDef(name, _, binds) -> name :: binds
            | SaveEcho -> [])
        |> Set.ofList

    let survivors, dropped = guaranteeChecks sessionNames deduped 0
    (survivors |> List.collect (fun s -> s.Lines)), dropped

// `distillSession` over plain (name, source) definitions
let distillDefs
    (r: Parser.Resolver)
    (aliasOf: string -> (string * string list) option)
    (defs: (string * string) list)
    : string list * int =
    distillSession r aliasOf [ for name, text in defs -> SaveDef(name, text, []) ]

// #save's argument: a bare path, or a string literal for a path with
// spaces [D:repl-save-path] — never the quotes themselves
let private savePath (arg: string) : Result<string, string> =
    if arg.StartsWith "\"" then
        match Parser.parseExpr arg with
        | Ok { Kind = EStr p } -> Ok p
        | _ ->
            Error $"#save: write the path bare or as one plain string literal (e.g. #save \"my file.weir\"); got {arg}"
    else
        Ok arg

// write the distilled file, refusing in the words File.write uses
let private saveWrite (path: string) (lines: string list) : Result<unit, string> =
    let full = Session.resolve path
    let parent = Path.GetDirectoryName full

    if Directory.Exists full then
        Error $"#save: {quoteData path} is a directory"
    elif not (isNull parent) && parent <> "" && not (Directory.Exists parent) then
        // the parent as the user wrote it, as File.write names it
        let shown =
            match path.LastIndexOfAny [| '/'; '\\' |] with
            | i when i > 0 -> path.Substring(0, i)
            | _ -> parent

        Error $"#save: no such directory: {quoteData shown}"
    else
        try
            File.WriteAllLines(full, lines)
            Ok()
        with
        | :? UnauthorizedAccessException -> Error $"#save: permission denied: {quoteData path}"
        | :? IOException -> Error $"#save: could not write {quoteData path}"

let private saveDirective (state: State) (arg: string) : unit =
    match savePath arg with
    | Error msg -> Console.WriteLine msg
    | Ok "" -> Console.WriteLine "#save <path> — a destination path is required (e.g. #save explore.weir)"
    | Ok path ->
        // keep only definitions (types + named lets); drop scratch echoes
        // and unit effect echoes
        let entries = [
            for entry in transcript do
                match entry.Kind with
                | TDef name -> yield SaveDef(name, entry.PhysText, entry.Binds)
                | TDiscard
                | TOther -> yield SaveEcho
        ]

        if not (entries |> List.exists (fun e -> e <> SaveEcho)) then
            Console.WriteLine
                "#save: nothing to save yet — the session has no definitions (a type or a named let binding)"
        else
            let r = resolver state

            let aliasOf n =
                Map.tryFind n state.Aliases |> Option.map (fun a -> (a.Exe, a.Prefix))

            let distilled, dropped = distillSession r aliasOf entries

            let note () =
                if dropped > 0 then
                    Console.WriteLine
                        $"#save: dropped {dropped} line(s) that referenced session-only state (e.g. it) — bind a self-contained value to keep it"

            if List.isEmpty distilled then
                note ()

                Console.WriteLine
                    "#save: nothing left to save after distilling — every definition referenced session-only state"
            else
                let write (ls: string list) (suffix: string) =
                    match saveWrite path ls with
                    | Ok() ->
                        note ()
                        Console.WriteLine $"#save: wrote {List.length ls} line(s) to {path}{suffix}"
                    | Error msg -> Console.WriteLine msg

                match Fmt.formatLines distilled with
                | Error msg ->
                    // the distilled lines still failed to format — write them
                    // raw rather than lose the session, and say what happened
                    Console.WriteLine $"#save: formatting failed ({msg}); writing unformatted"
                    write distilled " (unformatted)"
                | Ok formatted -> write formatted ""

// #reload's load [D:repl-reload]: the init loader, set where it is defined
let mutable private reloadInit: State -> State = id

let rec private loop (state: State) =
    // an anonymous record bound last line completes its fields now
    let state = {
        state with
            TypeEnv = Check.withPendingAnonDefs state.TypeEnv
    }

    currentEnv.Value <- state.TypeEnv
    // the alias names ride along [D:command-head-alias]: the head tint
    // and the Tab pool read the ref, never a second table
    currentAliases.Value <- state.Aliases |> Map.map (fun _ a -> a.Exe, a.Prefix)

    // and the head lookup for the parse/completeness resolver, the same
    // shape the eval resolver builds [D:command-head-alias]
    currentAliasHead.Value <- fun n -> Map.tryFind n state.Aliases |> Option.map (fun a -> (a.Exe, a.Prefix))
    currentVals.Value <- state.Values

    match entryStarted with
    | Some t ->
        lastDurationMs <- int64 (Diagnostics.Stopwatch.GetElapsedTime t).TotalMilliseconds
        entryStarted <- None
    | None -> ()

    let entry = readInput ()

    if
        not (isNull entry)
        && entry.Split '\n'
           |> Array.exists (fun l -> Assemble.classifyLine l = Assemble.LineKind.Code)
    then
        entryStarted <- Some(Diagnostics.Stopwatch.GetTimestamp())

    match entry with
    | null -> ()
    | line when
        line.Split '\n'
        |> Array.forall (fun l -> Assemble.classifyLine l <> Assemble.LineKind.Code)
        ->
        // blank and comment-only entries are a no-op at the prompt
        // [D:repl-directives]: nothing follows for a comment to be
        // transparent to — no message is the right answer
        loop state
    | line when
        (let t = line.Trim()

         Map.containsKey t state.TypeEnv.Modules
         && not (Map.containsKey t state.TypeEnv.Values))
        ->
        // a module name alone asks what the module holds [D:module-echo]
        lastErrored <- false
        lastExit <- None
        Console.WriteLine(moduleEcho state.TypeEnv (line.Trim()))
        loop state
    | line when
        (line.Trim() = "Reply.json"
         && Map.containsKey "Reply" state.TypeEnv.Modules
         && not (Map.containsKey "Reply" state.TypeEnv.Values))
        ->
        // the name alone asks what it is, as any function's does
        // [D:repl-fn-echo]; the checker refuses it as a value
        // [D:json-value]
        lastErrored <- false
        lastExit <- None

        functionEchoLines Types.Color.onStdout.Value (glanceWidth ()) state.TypeEnv lastDefLine "Reply.json"
        |> Option.iter (List.iter Console.WriteLine)

        loop state
    | line when
        (line.Trim() = "quit"
         && not (Map.containsKey "quit" state.TypeEnv.Values)
         && not (Map.containsKey "quit" state.Aliases)
         && not (Extern.exists "quit"))
        ->
        // `quit` alone leaves, as #quit does [D:repl-quit-word]; a binding,
        // an alias or a command of that name keeps its meaning
        ()
    | line when line.TrimStart().StartsWith "#" ->
        let t = line.Trim()

        lastErrored <- false
        lastExit <- None

        if t = "#quit" then
            ()
        elif t = "#reload" then
            // the init file again, over the session as it stands
            // [D:repl-reload]
            loop (reloadInit state)
        elif t = "#help" || t.StartsWith "#help " then
            Console.WriteLine(renderHelpDirective state.TypeEnv (t.Substring 5))
            loop state
        elif t = "#find" || t.StartsWith "#find " then
            findDirective state.TypeEnv ((t.Substring 5).Trim())
            loop state
        elif t = "#echo" || t.StartsWith "#echo " then
            // the echo cap [D:echo-cap]: bare reports (FSI's #time
            // convention), a count sets, `all` uncaps — the footgun is
            // the user's own (the forced side made the same call)
            (match t.Substring(5).Trim() with
             | "" ->
                 Console.WriteLine(
                     match echoCap with
                     | Some n -> $"echo cap: {n}"
                     | None -> "echo cap: all"
                 )
             | "all" ->
                 echoCap <- None
                 Console.WriteLine "echo cap: all"
             | arg ->
                 match Int32.TryParse arg with
                 | true, n when n > 0 ->
                     echoCap <- Some n
                     Console.WriteLine $"echo cap: {n}"
                 | _ -> Console.WriteLine $"#echo takes a positive count or 'all' — e.g. #echo 100")

            loop state
        elif t = "#types" || t.StartsWith "#types " then
            // the type echo [D:repl-types]: bare reports, on/off sets
            let report () =
                Console.WriteLine(if typesOn then "types: on" else "types: off")

            (match t.Substring(6).Trim() with
             | "" -> report ()
             | "on" ->
                 typesOn <- true
                 report ()
             | "off" ->
                 typesOn <- false
                 report ()
             | arg -> Console.WriteLine $"#types takes 'on' or 'off' — e.g. #types on (got '{arg}')")

            loop state
        elif t = "#infer" || t.StartsWith "#infer " then
            loop (inferDirective state (t.Substring(6).Trim()))
        elif t = "#save" || t.StartsWith "#save " then
            saveDirective state (t.Substring(5).Trim())
            loop state
        elif t = "#history" || t.StartsWith "#history " then
            Console.WriteLine(historyDirective (t.Substring(8).Trim()))
            loop state
        elif t = "#keys" then
            Console.WriteLine(keysText Types.Color.onStdout.Value)
            loop state
        elif t = "#alias" || t.StartsWith "#alias " then
            // a live command-head alias [D:command-head-alias]. init.weir is
            // the canonical place; a bare `#alias` lists the table, a
            // `#alias name = cmd …` adds one (same single-hop rule)
            let body = t.Substring(6)

            if body.Trim() = "" then
                if Map.isEmpty state.Aliases then
                    Console.WriteLine
                        "no aliases — declare them in the init file (weir/init.weir) or here: #alias g = git"
                else
                    for KeyValue(name, a) in state.Aliases do
                        let tgt = String.concat " " (a.Exe :: a.Prefix)
                        Console.WriteLine $"#alias {name} = {tgt}"

                loop state
            else
                match parseAliasLine body with
                | Error msg ->
                    Console.WriteLine msg
                    loop state
                | Ok(name, alias) when alias.Exe <> name && Map.containsKey alias.Exe state.Aliases ->
                    Console.WriteLine
                        $"#alias {name} = {alias.Exe} …: an alias resolves to a program, not to another alias ('{alias.Exe}' is itself an alias) — aliases are single-hop"

                    loop state
                | Ok(name, _) when isSessionBinding state name ->
                    // dead on arrival under the shadow law
                    // [D:alias-binding-shadow] — refuse at define, never
                    // silently hijack (or silently lose) a bound name
                    Console.WriteLine
                        $"#alias {name}: '{name}' is a session binding — a bound name heads an expression, so this alias would never resolve; pick another name"

                    loop state
                | Ok(name, alias) ->
                    let tgt = String.concat " " (alias.Exe :: alias.Prefix)
                    Console.WriteLine $"alias {name} = {tgt}"

                    loop {
                        state with
                            Aliases = Map.add name alias state.Aliases
                    }
        else
            let word = t.Split(' ').[0]

            Console.WriteLine(
                if word = "#session" then
                    "#session is read from the init file (config dir, weir/init.weir) — edit it, then #reload"
                elif word = "#reload" then
                    "#reload takes no argument — type #reload on its own"
                elif word = "#sig" then
                    $"{word} is a file directive, read at check time — it has no effect in the REPL"
                elif word = "#quit" then
                    "#quit takes no argument — type #quit on its own (or press Ctrl+D)"
                elif word = "#keys" then
                    "#keys takes no argument — type #keys on its own"
                else
                    // the did-you-mean pool is the dispatch's one source
                    // (Complete.sessionDirectives) [D:repl-directives]
                    let pool = Complete.sessionDirectives |> List.map (fun d -> "#" + d)
                    $"unknown directive '{word}' — #help lists them{didYouMean word pool}"
            )

            loop state
    | entry when entry.Contains '\n' ->
        // a multiline entry [D:repl-multiline]: the same assembler the
        // script runner uses turns the buffer into logical lines — the
        // submitted text means exactly what the same lines mean in a file
        Extern.refresh ()
        // the same dedent bufferComplete judged by — the two must agree
        // or Enter's verdict and the submission's meaning split
        let srcLines = entry.Split '\n' |> Array.toList |> dedentEntry |> Array.ofList

        let numbered = numberedCode (Array.toList srcLines)

        let assembled = Assemble.assemble numbered

        // a continued command refuses the whole entry before anything runs
        // [D:continued-command]
        let continued =
            assembled |> Result.toOption |> Option.bind (entryContinuedCommand state)

        let next =
            match assembled, continued with
            | _, Some h ->
                markErrored ()
                lastExit <- None

                (if h.CLine >= 1 && h.CLine <= srcLines.Length then
                     diagLine srcLines[h.CLine - 1]

                     Console.WriteLine(
                         Types.Color.red Types.Color.onStdout.Value (String(' ', max 0 (h.CCol - 1)) + "^")
                     ))

                diagLine $"error: {h.CMessage}"
                state
            | Error msg, None ->
                // the named line under a caret at its indentation
                // [D:assembly-col], as a parse error shows its line
                match Assemble.assemblyErrorAt numbered msg with
                | Some(l, c, _) when l >= 1 && l <= srcLines.Length ->
                    diagLine srcLines[l - 1]
                    Console.WriteLine(String(' ', c - 1) + "^")
                | _ -> ()

                diagLine msg
                state
            | Ok lls, None ->
                let entryStatement (st: State) (ll: Assemble.LogicalLine) =
                    match checkWith sessionImport st ll with
                    | Error({ File = Some mf } as d) ->
                        // a prompt import's module error, at the module's
                        // own site [D:repl-import]
                        markErrored ()
                        lastExit <- None
                        diagLine $"{quoteData mf}:{d.PhysLine}:{d.PhysCol}: error: {d.Message}"
                        st
                    | Error d ->
                        markErrored ()
                        lastExit <- None
                        // script-style rendering: the offending source
                        // line + caret + message (the buffer's echo is
                        // rows above; reprinting is deterministic)
                        let src =
                            if d.PhysLine >= 1 && d.PhysLine <= srcLines.Length then
                                srcLines[d.PhysLine - 1]
                            else
                                ""

                        diagLine src

                        Console.WriteLine(
                            Types.Color.red Types.Color.onStdout.Value (String(' ', max 0 (d.PhysCol - 1)) + "^")
                        )

                        // label both kinds [D:not-weir-shape]: an
                        // unlabelled parse message would be the one
                        // place in weir that shows an error without
                        // saying it is one (check says
                        // `error [parse]`, the runner says
                        // `parse error:`)
                        diagLine (
                            if d.Parse then
                                $"parse error: {d.Message}"
                            else
                                $"type error: {d.Message}"
                        )

                        // the streamed-`it` misuse teach, the
                        // multiline arm's copy of the single-line
                        // append [D:repl-it]
                        (if not d.Parse && lastStreamed.IsSome && referencesIt ll.Text then
                             diagLine (streamedItRepair lastStreamed))

                        st
                    | Ok chk ->
                        let st' = evalChecked ll.Text st chk

                        (if not lastErrored then
                             // carry the real physical source (newlines +
                             // indentation), not the sentinel-joined
                             // `ll.Text` — a kept heredoc/type must
                             // round-trip through `weir check` [D:repl-save]
                             let phys = physicalSource srcLines ll

                             recordAccepted chk phys ll.Text)

                        st'

                // one evaluation for the whole entry, which its first failure
                // or ^C ends, as a script's would [D:repl-interrupt]
                let stopped = ref false
                echoCut <- false
                enterTtyEval ()
                Session.beginReplEval ()

                try
                    lls
                    |> List.fold
                        (fun st ll ->
                            if stopped.Value then
                                st
                            else
                                let st' = entryStatement st ll

                                // the entry's node, checked between statements:
                                // a ^C that cut no wait (a cleanup, pure
                                // compute, a `| exitCode` child) ends the entry
                                // too [D:repl-entry-check]
                                let cut = echoCut
                                echoCut <- false

                                if not lastErrored && not cut && Session.interruptRequested () then
                                    markErrored ()
                                    lastExit <- Some 130
                                    echoMeta "↳ exit 130 (SIGINT — interrupted/cancelled)"

                                stopped.Value <- lastErrored || cut
                                st')
                        state
                finally
                    Session.endReplEval ()
                    leaveTtyEval ()

        loop next
    | line ->
        Extern.refresh ()

        let next =
            // [D:one-pipeline]: a single-line LogicalLine feeds
            // checkStatement; the REPL only renders. Comment-stripped
            // first, like scripts (the assembler) and -e do — the
            // multiline arm strips via the assembler, this arm here
            // [D:repl-directives]; a district cannot occur here (marker
            // lines open the multiline buffer)
            let ll = Assemble.singleLine (Assemble.stripComment line)

            match checkWith sessionImport state ll with
            | Error d when d.Parse ->
                markErrored ()
                lastExit <- None
                // the input sits on the prompt line above — caret under it
                Console.WriteLine(
                    Types.Color.red Types.Color.onStdout.Value (String(' ', promptWidth + d.PhysCol - 1) + "^")
                )

                // labelled, like every other parse diagnostic weir prints;
                // a shell reflex over a weir name (`find .`) is named, not
                // answered with the grammar's expectation list
                // [D:directive-diagnostic]
                match hintFor state d.Message line with
                | Some h when d.Message.StartsWith "Expecting:" -> diagLine $"parse error: {h}"
                | h ->
                    diagLine $"parse error: {d.Message}"
                    h |> Option.iter (fun h -> diagLine $"hint: {h}")

                state
            | Error d ->
                markErrored ()
                lastExit <- None

                d.Span
                |> Option.iter (underline >> Types.Color.red Types.Color.onStdout.Value >> Console.WriteLine)

                (match d.Span, d.File with
                 | Some sp, _ ->
                     diagLine (
                         Check.formatError {
                             Span = sp
                             Code = d.Code
                             Message = d.Message
                             Origin = None
                         }
                     )
                 // a prompt import's module error, at the module's own
                 // site [D:repl-import]
                 | None, Some mf -> diagLine $"{quoteData mf}:{d.PhysLine}:{d.PhysCol}: error: {d.Message}"
                 | None, None -> diagLine d.Message)

                // the streamed-`it` misuse teach [D:repl-it]: `it` is
                // unit-bound after a streamed statement (the latch holds
                // the command), so using it where unit fails the check
                // is a located type error — append the capture repair
                // with the command verbatim. Fresh-session unbound `it`
                // keeps the plain error (no latch, no repair).
                (if not d.Parse && lastStreamed.IsSome && referencesIt line then
                     diagLine (streamedItRepair lastStreamed))

                // hint only for expression and let forms;
                // type/binder-pattern errors stay bare
                (match d.Tag with
                 | Some(Statements.StmtTag.Let | Statements.StmtTag.Expr | Statements.StmtTag.Cmd) when d.Span.IsSome ->
                     printHint state d.Message line
                 | _ -> ())

                state
            | Ok chk ->
                let next = evalChecked ll.Text state chk

                (if not lastErrored then
                     // a single-line entry: physical source is its own text
                     recordAccepted chk ll.Text ll.Text)

                next

        loop next


// ---- the init file [D:repl-init] ----------------------------------------
// config dir/weir/init.weir: an implicitly-loaded, declaration-only
// file (the module rule, applied to the prompt) plus one #session
// directive for the four settings a declaration cannot express. Loading
// is all-or-nothing: a broken init reports its located weir error and
// the session starts with none of it — safe to continue past only
// because nothing in the file can run. This is not an exception to
// check-before-run: the init is not part of any program; a failed init
// means fewer names, never a program that half-ran.

let private initFilePath () =
    Path.Combine(configHome (), "weir", "init.weir")

/// print one init diagnostic, with its source line and a caret
let private initDiag (path: string) (line: int) (col: int) (srcLine: string) (msg: string) =
    Console.Error.WriteLine $"{quoteData path}:{line}:{col}: {msg}"

    if srcLine <> "" then
        Console.Error.WriteLine srcLine
        Console.Error.WriteLine(String(' ', max 0 (col - 1)) + "^")

/// judge one checked #session setting — the static rules (key, type,
/// command-free) already held in Init.checkInit [D:repl-init]; what is
/// left needs the value: a cwd that exists, and the value rules
/// (Init.sessionValueRefusal) on a computed value. Returns the
/// setting's apply, run only once every field judged clean
/// [D:init-all-or-nothing]
let private prepareSessionField
    (path: string)
    (lines: string[])
    (ll: Assemble.LogicalLine)
    (name: string)
    (te: Check.TypedExpr)
    (venv: Eval.Env)
    : (unit -> unit) option =
    let srcLine (n: int) =
        if n >= 1 && n <= lines.Length then lines.[n - 1] else ""

    let err msg =
        initDiag path ll.Head 5 (srcLine ll.Head) msg
        None

    // forced once: the value rules and the apply read the same pairs
    let value =
        match Eval.eval venv te with
        | Eval.VSeq items -> Eval.VSeq(List.ofSeq items)
        | v -> v

    // the value rules check runs too [D:session-value-one-home]
    match Init.sessionValueRefusal name value with
    | Some msg -> err msg
    | None ->

        match name, value with
        | "cwd", Eval.VStr p ->
            let home () = Builtins.homeDir ()

            let expanded =
                if p = "~" then
                    home ()
                elif p.StartsWith "~/" then
                    Path.Combine(home (), p.Substring 2)
                else
                    p

            let resolved = Session.resolve expanded

            if Directory.Exists resolved then
                Some(fun () -> Session.setCwd resolved)
            else
                err $"cwd: no such directory: {resolved}"
        | "logLevel", Eval.VStr lvl ->
            match Builtins.parseLogLevel lvl with
            | Ok i -> Some(fun () -> Builtins.setLogThreshold i)
            | Error e -> err e
        | "echoCap", Eval.VInt n ->
            let cap = Eval.toIntArg "echoCap" Eval.Amount n
            Some(fun () -> echoCap <- Some cap)
        | "continuationPrompt", Eval.VStr t -> Some(fun () -> contText <- Some t)
        | "env", Eval.VSeq pairs ->
            // the session's base reality, not an overlay: set the
            // process env once, before the first prompt — exactly what
            // exec'ing weir with this environment would mean. Env.tryGet,
            // Env.vars, and every spawn see it with no new machinery;
            // within env and the sigils layer over it as they layer
            // over any inherited env. (No unset: an entry adds or
            // overrides, never hides.) Every pair was judged above before
            // any is set, so a refused one leaves the process env untouched
            // (all-or-nothing)
            Some(fun () ->
                for item in pairs do
                    match item with
                    | Eval.VTuple [ Eval.VStr k; Eval.VStr v ] -> Environment.SetEnvironmentVariable(k, v)
                    | _ -> ())
        | k, _ -> err $"#session {k}: unexpected value"

// where in its statement a raise came from [D:init-eval-guard]: the
// blamed node's own line and column, as a script's runtime error has
// them, when the raise named one
let private raisedAt (ll: Assemble.LogicalLine) (ex: exn) : (int * int) option =
    let node =
        match Eval.blameOf ex with
        | Some b when not (isNull b.Node) -> b.Node
        | _ -> Eval.RunPos.Current

    match node with
    | :? Check.TypedExpr as te when te.Span.Start.Col >= 1 && te.Span.Start.Col <= ll.Text.Length ->
        Some(Assemble.translate ll te.Span.Start.Col)
    | _ -> None

/// load the init file into the session; all-or-nothing. Returns the
/// state to start with and prints the one report line (stderr — a piped
/// session's stdout stays data). `reload` is #reload's load
/// [D:repl-reload]: over the session as it stands, and it says what it did
let private loadInitAs (reload: bool) (baseState: State) : State =
    // no home means no init file [D:home-verbatim]
    let path =
        try
            initFilePath ()
        with _ ->
            ""

    if path = "" || not (File.Exists path) then
        // no init is the normal case — silent, unless it was asked for
        if reload then
            Console.Error.WriteLine(
                if path = "" then
                    "init: no init file to reload"
                else
                    $"init: no init file to reload ({path})"
            )

        baseState
    else
        let lines = File.ReadAllLines path

        let srcLine (n: int) =
            if n >= 1 && n <= lines.Length then lines.[n - 1] else ""

        let notLoaded () =
            Console.Error.WriteLine(
                if reload then
                    $"init: not reloaded ({path}) — the session keeps its bindings and settings"
                else
                    $"init: not loaded ({path}) — the session starts without it"
            )

            baseState

        // every static rule, shared with `weir check` and the LSP
        // [D:repl-init] — the loader only applies what checked
        let ic = Init.checkInit Statements.resolver path (List.ofArray lines)

        match ic.DeclDiags @ ic.Diags with
        | _ :: _ as ds ->
            for d in ds |> List.sortBy (fun d -> d.Line, d.Col) do
                if d.File = path then
                    initDiag path d.Line d.Col (srcLine d.Line) d.Message
                else
                    Console.Error.WriteLine $"{quoteData d.File}:{d.Line}:{d.Col}: {d.Message}"

            notLoaded ()
        | [] ->

            let strictVenv = Eval.splitBase (Prelude.extendValues Builtins.valueEnv.Value)

            let aliasMap: Map<string, Alias> =
                ic.Aliases |> List.fold (fun m (_, n, a) -> Map.add n a m) Map.empty

            // the settings first — settings before names. Every field is
            // judged before any applies, and a later failure (a name, the
            // prompt) restores what the settings changed: a refused init
            // leaves no partial state [D:init-all-or-nothing]
            let prepared =
                ic.Settings
                |> List.map (fun (ll, name, te) ->
                    try
                        prepareSessionField path lines ll name te strictVenv
                    with ex ->
                        // a raising value (File.read on a missing path…) fails
                        // the load like any other located error, never a raw
                        // trace [D:init-eval-guard]
                        let l, c = raisedAt ll ex |> Option.defaultValue (ll.Head, 5)
                        initDiag path l c (srcLine l) ex.Message
                        None)

            if prepared |> List.exists Option.isNone then
                notLoaded ()
            else

                let savedCwd = Session.Cwd()
                let savedLog = Builtins.logThresholdNow ()
                let savedCap = echoCap
                let savedCont = contText
                let savedPrompt = promptProvider

                let savedEnv = [
                    for e in Environment.GetEnvironmentVariables() |> Seq.cast<Collections.DictionaryEntry> ->
                        string e.Key, string e.Value
                ]

                for (_, name, _), apply in List.zip ic.Settings (List.choose id prepared) do
                    // where a session starts is not where it is
                    // [D:repl-reload]
                    if not (reload && name = "cwd") then
                        apply ()

                let notLoaded () =
                    Session.setCwd savedCwd
                    Builtins.setLogThreshold savedLog
                    echoCap <- savedCap
                    contText <- savedCont
                    promptProvider <- savedPrompt
                    let before = Map.ofList savedEnv

                    for e in Environment.GetEnvironmentVariables() |> Seq.cast<Collections.DictionaryEntry> do
                        if not (before.ContainsKey(string e.Key)) then
                            Environment.SetEnvironmentVariable(string e.Key, null)

                    for k, v in savedEnv do
                        if Environment.GetEnvironmentVariable k <> v then
                            Environment.SetEnvironmentVariable(k, v)

                    notLoaded ()

                // the declarations checked strict (a script's rules); the session
                // binds them in its own env, where bare names stay available at the
                // prompt [D:init-check-one-home] — strict-clean means this re-check
                // passes
                let importer =
                    ModuleLoader.fileImportLoader Statements.resolver (ModuleLoader.importAnchor path)

                let sessionDecls =
                    ic.Decls
                    |> List.fold
                        (fun acc (ll, _) ->
                            match acc with
                            | Error _ -> acc
                            | Ok(env, done') ->
                                match Statements.checkStatement false None Statements.resolver importer env ll with
                                | Ok chk -> Ok(chk.Env, (ll, chk) :: done')
                                | Error d -> Error d)
                        (Ok(baseState.TypeEnv, []))
                    |> Result.map (snd >> List.rev)

                match sessionDecls with
                | Error d ->
                    initDiag path d.PhysLine d.PhysCol (srcLine d.PhysLine) d.Message
                    notLoaded ()
                | Ok sessionDecls ->

                    let attachments = Assemble.docAttachments (List.ofArray lines)
                    let mutable venv = baseState.Values
                    let mutable tenv = baseState.TypeEnv
                    let mutable names = 0
                    let mutable docs: Map<string, string list> = Map.empty
                    let mutable evalFailed = false

                    for ll, chk in sessionDecls do
                        if not evalFailed then
                            tenv <- chk.Env

                            try
                                // every bind is the shared step's [D:statement-exec];
                                // an import replays the module and exposes
                                // `Alias.member`, as the script runner does
                                // [D:init-import]
                                let bound, bindings = boundBy venv chk.Kind
                                venv <- bound

                                match chk.Kind with
                                | Statements.KType _ -> names <- names + 1
                                | Statements.KLet(name, _, te) ->
                                    names <- names + 1
                                    noteCommandSeq name te (snd bindings.Head)

                                    attachments
                                    |> List.tryFind (fun (a: Assemble.DocAttach) -> a.Line = ll.Head)
                                    |> Option.iter (fun a -> docs <- Map.add name a.Doc docs)
                                | Statements.KLetPat _ -> names <- names + bindings.Length
                                | Statements.KImport lm ->
                                    docs <-
                                        lm.MemberDocs
                                        |> Map.fold (fun acc n d -> Map.add $"{lm.Alias}.{n}" d acc) docs
                                        |> withModuleDoc lm

                                    names <- names + List.length lm.Members
                                | _ -> ()
                            with ex ->
                                // a raising let fails the load with a
                                // located error [D:init-eval-guard];
                                // names stay all-or-nothing (nothing
                                // below binds). An effect an earlier
                                // let already ran is the file's own
                                // doing — the load reports, it cannot
                                // unwrite
                                let l, c = raisedAt ll ex |> Option.defaultValue (ll.Head, 1)
                                initDiag path l c (srcLine l) ex.Message
                                evalFailed <- true

                    if evalFailed then
                        notLoaded ()
                    else

                        // the prompt field last [D:session-prompt]: a string renders
                        // as-is; a function runs once per entry read
                        let promptOutcome =
                            match ic.Prompt with
                            | None -> true
                            | Some(ll, te) ->
                                try
                                    match te.Ty with
                                    | Types.TStr ->
                                        match Eval.eval venv te with
                                        | Eval.VStr s ->
                                            promptProvider <- Some(fun _ -> s)
                                            true
                                        | _ -> false
                                    | Types.TFun(Types.TUnit, Types.TStr) ->
                                        let f = Eval.eval venv te

                                        promptProvider <-
                                            Some(fun _ ->
                                                match Eval.apply f Eval.VUnit with
                                                | Eval.VStr s -> s
                                                | _ -> defaultPrompt)

                                        true
                                    // the status-carrying provider [D:prompt-status-arg]:
                                    // ok is the tint — true when the last entry ran
                                    // clean (a bare command's nonzero exit counts as
                                    // not-clean and rides in exit; a reified exit
                                    // stays data)
                                    | _ ->
                                        let f = Eval.eval venv te

                                        promptProvider <-
                                            Some(fun (ok, exit, durationMs) ->
                                                let ex =
                                                    match exit with
                                                    | Some n -> Eval.VUnion("Some", Some(Eval.VInt(int64 n)))
                                                    | None -> Eval.VUnion("None", None)

                                                let st =
                                                    Eval.VRecord(
                                                        "PromptStatus",
                                                        [
                                                            "ok", Eval.VBool ok
                                                            "exitCode", ex
                                                            "elapsed", Eval.VDur durationMs
                                                        ]
                                                    )

                                                match Eval.apply f st with
                                                | Eval.VStr s -> s
                                                | _ -> defaultPrompt)

                                        true
                                with ex ->
                                    initDiag path ll.Head 5 (srcLine ll.Head) ex.Message
                                    false

                        if not promptOutcome then
                            notLoaded ()
                        else

                            initDocs <- docs |> Map.fold (fun acc name doc -> Map.add name doc acc) initDocs

                            if reload then
                                Console.Error.WriteLine $"init: reloaded ({path})"

                            // a successful load is silent [D:repl-init]:
                            // only failure reports (notLoaded above), so
                            // the session opens straight on the prompt —
                            // the loaded names/settings/prompt are their
                            // own evidence it worked
                            {
                                TypeEnv = tenv
                                Values = venv
                                Aliases =
                                    aliasMap
                                    |> Map.fold (fun acc name alias -> Map.add name alias acc) baseState.Aliases
                            }

reloadInit <- loadInitAs true

let run () =
    // the waiting indicator draws in the REPL only [D:waiting-repl-only]
    Waiting.enabled <- true

    if not Console.IsInputRedirected then
        setupLineEditor ()

    let state = loadInitAs false initial

    try
        loop state
        // a session read from a pipe or a file is a script's run to its
        // caller: one failed entry fails it
        if Console.IsInputRedirected && sessionErrored then 1 else 0
    with Eval.ExitRequest code ->
        code
