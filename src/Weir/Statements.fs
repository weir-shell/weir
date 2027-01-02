/// Checking one statement: the statement types, the base environments, positions, and the whole-file lints threaded through a check. One of the files Script.fs was [D:script-by-concern].
module Weir.Statements

open System
open Weir.Ast
open Weir.Types
open Weir.Assemble
open Weir.ReplColor

// a `#sig` head directive [D:command-signatures]: tool + optional
// override path + its physical line (so errors can name the declaration)
type SigDecl = {
    Tool: string
    Override: string option
    Line: int
}

// a head line that is the `#weir <version>` directive [D:weir-header]
let private isWeirLine (line: string) : bool =
    let t = line.TrimStart()
    t = "#weir" || t.StartsWith "#weir " || t.StartsWith "#weir\t"

// major.minor.patch, an optional leading `v`; a `-dev` build has no
// number to hold a file to
let private versionOf (text: string) : (int * int * int) option =
    let core = (if text.StartsWith "v" then text.Substring 1 else text).Split('+').[0]

    match core.Split '.' with
    | [| a; b; c |] ->
        match System.Int32.TryParse a, System.Int32.TryParse b, System.Int32.TryParse c with
        | (true, a), (true, b), (true, c) when a >= 0 && b >= 0 && c >= 0 -> Some(a, b, c)
        | _ -> None
    | _ -> None

/// the file's `#weir <version>` head line against the weir that reads it
/// [D:weir-header]: (line, message) when this weir is older than the file
/// needs, or the line is not a version. `current` is the build stamp; a
/// stamp with no release number (a dev build) is held to nothing
let weirHeaderFault (current: string) (rawLines: string list) : (int * string) option =
    let rec head (line: int) (rest: string list) =
        match rest with
        | first :: tail when line = 1 && first.StartsWith "#!" -> head 2 tail
        | first :: tail when first.TrimStart().StartsWith "#sig" -> head (line + 1) tail
        | first :: _ when isWeirLine first -> Some(line, (stripComment first).Trim())
        | _ -> None

    match head 1 rawLines with
    | None -> None
    | Some(line, text) ->
        match
            text.Split([| ' '; '\t' |], System.StringSplitOptions.RemoveEmptyEntries)
            |> List.ofArray
        with
        | [ "#weir"; wanted ] ->
            match versionOf wanted, versionOf current with
            | None, _ ->
                Some(
                    line,
                    $"#weir takes the oldest weir release this file runs on, as major.minor.patch — `#weir 0.0.106`; got '{quoteData wanted}'"
                )
            | Some need, Some have when have < need ->
                let shown (a, b, c) = $"v{a}.{b}.{c}"

                Some(
                    line,
                    $"this file needs weir {shown need} or newer, and this is {shown have} — update weir (https://weir.sh), or take a version of the file made for {shown have}"
                )
            | _ -> None
        | _ -> Some(line, "#weir takes one version — the oldest weir release this file runs on: `#weir 0.0.106`")

// shebang/#sig/#weir peeling — one derivation for the runner and the
// check-side analyzeLines. The head block takes #sig lines and the
// `#weir` line [D:weir-header]; a #-line past it stays the
// misplaced-directive error.
let internal scriptBody (rawLines: string list) : string list * int * SigDecl list =
    let afterShebang, shebangOffset =
        match rawLines with
        | first :: rest when first.StartsWith "#!" -> rest, 1
        | _ -> rawLines, 0

    let mutable rest = afterShebang
    let mutable off = shebangOffset
    let sigs = ResizeArray<SigDecl>()
    let mutable go = true

    while go do
        match rest with
        | first :: tail when first.TrimStart().StartsWith "#sig" ->
            let t = (stripComment first).Trim()

            let tool, over =
                match t.Split(' ', System.StringSplitOptions.RemoveEmptyEntries) |> List.ofArray with
                | [ "#sig"; tool ] -> tool, None
                | [ "#sig"; tool; path ] when path.StartsWith "\"" && path.EndsWith "\"" && path.Length > 1 ->
                    tool, Some(path.Substring(1, path.Length - 2))
                | _ ->
                    // malformed: carry the raw for the diagnostic
                    "", Some t

            sigs.Add {
                Tool = tool
                Override = over
                Line = off + 1
            }

            rest <- tail
            off <- off + 1
        | first :: tail when isWeirLine first ->
            rest <- tail
            off <- off + 1
        | _ -> go <- false

    rest, off, List.ofSeq sigs

type CheckedStmt =
    | CLet of name: string * te: Check.TypedExpr
    | CLetPat of binder: Weir.Ast.Pattern * te: Check.TypedExpr
    | CExpr of te: Check.TypedExpr
    | CCmd of te: Check.TypedExpr
    // validator: a validated type's id and typed `validate` function
    // [D:validated-types] — the run registers its `create` from them
    | CType of decl: Decl * validator: (string * Check.TypedExpr) option
    | CNoop
    // an imported module's replayable body [D:modules-v1] — evaluated once
    // at exec into the module's own venv, exposed as `alias.member`
    | CImport of LoadedModule

// a checked, imported module [D:modules-v1]. Its check-time contributions
// (Members -> Modules[Alias], TypeDefs -> Types, TypeNames -> ModuleTypes)
// merge into the importer's tenv; Body replays at exec to build the
// module's values. AbsPath is the path as reached; the identity is its
// real path [D:module-once].
and LoadedModule = {
    Alias: string
    // the module's own name (declared or filename-derived), independent
    // of a site's `as` — a cached module re-aliases from this [D:modules-v1]
    NaturalName: string
    AbsPath: string
    TypeDefs: (string * TypeDef) list
    Members: (string * Scheme) list
    // unexported members [D:pub-let]: never resolvable from an
    // importer — carried so the import-of-private error can name
    // the type the 'pub let' annotations
    PrivateMembers: (string * Scheme) list
    // a private type's name, or a private union's case -> its type
    // [D:pub-types]
    PrivateTypes: (string * string) list
    TypeNames: string list
    // each TypeDefs entry's identity [D:transitive-types]
    TypeOrigins: (string * string) list
    // each statement with its logical line [D:can-report]: the line
    // carries the segment table, so a capability inside a module can
    // name its own file:line:col like any diagnostic
    Body: (LogicalLine * CheckedStmt) list
    // each exported member's /// doc, read from its `pub let` [D:pub-let]
    MemberDocs: Map<string, string list>
    // the /// run above the `module` line [D:module-doc]
    ModuleDoc: string list
    // a prompt import may take an alias an earlier import holds — the
    // session's reload [D:repl-import]; scripts and -e never set it
    MayRebind: bool
    // what the export split withheld [D:test-sees-private]
    Internals: ModuleInternals
    // an unsigned member nothing in the module reads: every importer but
    // the module's own test file refuses the module at it
    // [D:test-sees-private]
    DeadPrivate: (int * int * string) option
    // the members whose bodies reach no effect: a check-only run keeps no
    // body to judge them from [D:check-drops-bodies], and the early-stop
    // advisory stays quiet over a pure helper [D:list-type]
    PureMembers: Set<string>
}

// a module's unexported part [D:test-sees-private]: its unsigned members
// and private cases, its private types, and the imported types only
// those reach — each shaped as its exported counterpart
and ModuleInternals = {
    Members: (string * Scheme) list
    TypeNames: string list
    TypeDefs: (string * TypeDef) list
    TypeOrigins: (string * string) list
    // each unsigned member's /// doc, read from its `let`
    MemberDocs: Map<string, string list>
}

// an import failure [D:modules-v1]. File=Some for a module-content error —
// reported at the module's own site (Line/Col into that file) plus an
// "imported here" note at the import line; File=None for an import-statement
// error (self-import, missing file, not-a-module) reported at the import line.
and ImportError = {
    File: string option
    Line: int
    Col: int
    Code: string
    Message: string
}

// resolves an `import` to a checked module, or an ImportError [D:modules-v1].
// The caller binds it to the importing file's directory; the script-only
// (-e/REPL) and nested-import variants just return Error. Args: the literal
// path, its span (for error placement), the optional `as` alias.
and ImportLoader = string -> Span -> string option -> Result<LoadedModule, ImportError>

// the Self module [D:self-module]: script/process introspection grouped
// under one name, freeing the bare `args`/`stdin`/`scriptPath` for users.
// Members are per-run, so they inject here (not in static Builtins); the
// type side is a Modules entry, the value side mangled "Self.member" keys
// — module access checks `EField {EVar "Self"} field` -> TEVar "Self.field"
let selfMembers: Map<string, Scheme> =
    Map [
        "pid", generalize TInt
        "args", generalize (TSeqK(TStr, TData))
        "stdin", generalize (TSeq TStr)
        // scriptPath = the file's own path (a module sees its own);
        // entryPath = the invoked script's, a process fact like args/stdin
        // — the same for every file in the run [D:modules-v1] (decision 12)
        "scriptPath", generalize TStr
        "entryPath", generalize TStr
        // the interactive read [D:prompt] — static (Builtins holds the
        // value under the mangled key); grouped here, not bare
        "prompt", generalize (TFun(TStr, TStr))
    ]

// the #session prompt's status domain [D:prompt-status-arg]: records
// are nominal and init.weir admits no signatures, so a provider's
// param types as a ROW ({ ok: bool; .. } — field access on a bare
// param) — accepted when every named field is PromptStatus's own,
// exactly typed; a bare unused param ('a) is accepted and simply
// ignores the status. One predicate, read by the loader and the LSP.
let promptStatusDomain (dom: Ty) : bool =
    match dom with
    | TNamed("PromptStatus", []) -> true
    | TVar _ -> true
    | TRowVar(_, fields) ->
        fields
        |> List.forall (fun (f, t) ->
            // an unpinned var is a field the body only forwards (show,
            // isSome) — the runtime value satisfies it; a WRONGLY pinned
            // field (exitCode as Option<string>, a hole-defaulted ok) refuses
            match f, t with
            | "ok", (TBool | TVar _) -> true
            | "exitCode", (TNamed("Option", [ TInt ]) | TNamed("Option", [ TVar _ ]) | TVar _) -> true
            | "elapsed", (TDur | TVar _) -> true
            | _ -> false)
    | _ -> false

let internal baseEnvs (scriptArgs: string list) (scriptPath: string) =
    let typeEnv = Builtins.typeEnvStrict

    let typeEnv, valueEnv = Prelude.extend typeEnv Builtins.valueEnv.Value

    let typeEnv = {
        typeEnv with
            Modules = typeEnv.Modules |> Map.add "Self" selfMembers
    }

    let stdinStream =
        // one enumeration [D:prompt]: stdin is a live stream — a second
        // GetEnumerator cannot rewind the fd, and yielding empty there
        // silently produces wrong data; raise with the repair instead.
        // 0 untouched, 1 an enumeration began, 2 it read: one cut before
        // its first read (a race's loser) read nothing, so it leaves stdin
        // untouched [D:stdin-reader]
        let consumed = ref 0

        let firstLine () =
            try
                let line = Session.Stdin.readLine ()
                consumed.Value <- 2
                line
            with _ ->
                System.Threading.Interlocked.CompareExchange(&consumed.contents, 0, 1) |> ignore
                reraise ()

        Eval.VSeq(
            Seq.delay (fun () ->
                if System.Threading.Interlocked.CompareExchange(&consumed.contents, 1, 0) <> 0 then
                    failwith
                        "Self.stdin is a live stream and was already consumed — bind ONE enumeration (let lines = Self.stdin |> Seq.toList), or read a line per interaction with `Self.prompt`"

                // weir's one stdin reader [D:stdin-reader]
                seq {
                    let mutable line = firstLine ()

                    while line <> null do
                        yield Eval.VStr line
                        line <- Session.Stdin.readLine ()
                })
        )

    Session.ScriptArgs <- scriptArgs
    Session.EntryPath <- scriptPath

    let valueEnv =
        Eval.splitBase valueEnv
        |> Map.add "Self.pid" (Eval.VInt(int64 System.Environment.ProcessId))
        |> Map.add "Self.args" (Eval.VSeq(scriptArgs |> List.map Eval.VStr :> seq<Eval.Value>))
        |> Map.add "Self.stdin" stdinStream
        // the entry is the invoked script, so its own path and the entry
        // path coincide here; a module later overrides scriptPath with its
        // own while entryPath rides along as a process fact
        |> Map.add "Self.scriptPath" (Eval.VStr scriptPath)
        |> Map.add "Self.entryPath" (Eval.VStr scriptPath)

    typeEnv, valueEnv

// the base resolver over a type env — one constructor behind the
// script/fmt/REPL/CLI call sites
let resolver (typeEnv: TypeEnv) : Parser.Resolver = {
    // a declared type is a name the script knows [D:type-beats-path]: the
    // named literal `Foo { a = 1 }` is headed by it, and an executable
    // called Foo on PATH must not take the line (`^Foo` runs the program)
    IsKnown =
        fun n ->
            Map.containsKey n typeEnv.Values
            || Map.containsKey n typeEnv.Modules
            || Map.containsKey n typeEnv.Types
    IsCommandCallable = fun n -> Builtins.commandCallable.Contains n
    IsExternal = Extern.exists
    ExternalNames = (fun () -> Extern.names () :> seq<string>)
    BareHome = (fun n -> Map.tryFind n Builtins.bareAliasHomes)
    // scripts/fmt/CLI carry no aliases (REPL-only) — the REPL overrides
    // this field with its session alias table [D:command-head-alias]
    AliasHead = fun _ -> None
    IsBuiltinName = fun n -> Map.containsKey n Builtins.typeEnv.Values || Map.containsKey n typeEnv.Modules
}

let internal located (path: string) (lineNo: int) (msg: string) : string =
    let msg =
        if msg.StartsWith "[1:" then
            $"[{lineNo}:" + msg.Substring 3
        else
            msg

    // a file name is data [D:error-data-escape]
    $"{quoteData path}:{lineNo}: {msg}"

// the runtime-error line [D:binary-echo]: an error message may interpolate
// data (a hostile filename, a tenant name), and error text is a tty-bound
// renderer — so sanitize the message when stderr is a tty, the same guard
// print's data path uses. weir's own "error" colour word is added around
// the sanitized message, so colouring is untouched; redirected stderr
// stays byte-faithful.
let internal runtimeErrorLine (path: string) (lineNo: int) (message: string) : string =
    let safe = Eval.sanitizeIfTty Console.IsErrorRedirected message
    located path lineNo (Color.red Color.onStderr.Value "error" + $": {safe}")

// every node of a statement's typed tree -> its physical (line, col), via
// that statement's OWN line map [D:runtime-position] (a logical span means
// nothing through another statement's map — [D:row-provenance]). Keyed by
// node identity; iterative, so a wide tree cannot overflow the stack.
let internal recordPositions
    (file: string)
    (stmt: int)
    (ll: LogicalLine)
    (root: Check.TypedExpr)
    (into: System.Collections.Generic.Dictionary<obj, string * int * int * int>)
    =
    let stack = System.Collections.Generic.Stack<Check.TypedExpr>()
    stack.Push root

    while stack.Count > 0 do
        let n = stack.Pop()
        let key = box n

        if not (into.ContainsKey key) then
            if n.Span.Start.Col >= 1 then
                try
                    let l, c = translate ll n.Span.Start.Col
                    into[key] <- (file, stmt, l, c)
                with _ ->
                    ()

            Check.iterChildren stack.Push n

// Streaming output for command-mode statements — the single exempt form.
// The seq case goes through Eval.writeLines, the same renderer print uses.
let printResult (v: Eval.Value) =
    match v with
    | Eval.VStr s -> Console.WriteLine s
    | Eval.VSeq items -> Eval.writeLines items
    // unit-valued command statements (| orFail) print nothing —
    // the assert idiom is silent on success [D:exit-reifiers]
    | Eval.VUnit -> ()
    | other -> Console.WriteLine(Eval.formatValue other)

// ---- partial application, named [D:partial-echo]: an expression that
// applies a named function to fewer arguments than it names. One
// analysis for the REPL echo, the -e echo, and the statement gate.
type PartialApp = {
    Name: string
    Params: string list
    HeadTy: Ty
    Applied: int
    LastPiped: bool
}

/// a builtin head's display name (a bare alias names its home) and its
/// documented parameters; None when the name is rebound in `tenv`
let builtinParamNames (tenv: TypeEnv) (name: string) : (string * string list) option =
    let schemeIn (te: TypeEnv) =
        match name.Split '.' with
        | [| m; mem |] -> te.Modules |> Map.tryFind m |> Option.bind (Map.tryFind mem)
        | _ -> Map.tryFind name te.Values

    let qualified =
        match Map.tryFind name Builtins.bareAliasHomes with
        | Some m when not (name.Contains ".") -> $"{m}.{name}"
        | _ -> name

    match schemeIn tenv, schemeIn Builtins.typeEnv with
    | Some mine, Some builtin when obj.ReferenceEquals(mine, builtin) ->
        Map.tryFind qualified Builtins.builtinDocs.Value
        |> Option.map (fun d -> qualified, d.Params)
    | _ -> None

let private arrowParts (ty: Ty) : Ty list =
    let rec go t =
        match t with
        | TFun(dom, cod) -> dom :: go cod
        | _ -> []

    go ty

/// `names` resolves a head to its display name and parameter names
let partialApp (names: string -> (string * string list) option) (te: Check.TypedExpr) : PartialApp option =
    match te.Ty with
    | TFun _ ->
        Check.partialSpine te
        |> Option.bind (fun (head, headTy, applied, piped) ->
            names head
            |> Option.bind (fun (shown, ps) ->
                let ps = List.truncate (arrowParts headTy).Length ps

                if ps.Length > applied then
                    Some {
                        Name = shown
                        Params = ps
                        HeadTy = headTy
                        Applied = applied
                        LastPiped = piped
                    }
                else
                    None))
    | _ -> None

/// the echo's two lines: the signature with the bound parameters bare,
/// then what is bound and what is missing
let partialEchoLines (st: SigStyle) (p: PartialApp) : string list = [
    formatPartialSignatureWith st p.Applied p.Name p.Params (normalizeEchoVars p.HeadTy)
    "partial application — "
    + partialClauses (List.truncate p.Applied p.Params) (List.skip p.Applied p.Params) p.LastPiped
]

// the partial-application lesson's marker
let partialDiscardMark = " is partially applied — "

/// the statement gate's lesson for a discarded partial application; a
/// head with no known parameter names still says how many are missing
let partialDiscard (tenv: TypeEnv) (te: Check.TypedExpr) : string option =
    match partialApp (builtinParamNames tenv) te with
    | Some p ->
        let missing =
            List.zip p.Params (List.truncate p.Params.Length (arrowParts p.HeadTy))
            |> List.skip p.Applied
            |> List.map (fun (n, t) -> $"{n} ({formatTy t})")

        Some(
            $"'{p.Name}'{partialDiscardMark}"
            + partialClauses (List.truncate p.Applied p.Params) missing p.LastPiped
        )
    | None ->
        match Check.partialSpine te, arrowParts te.Ty with
        | Some(head, _, _, _), (_ :: _ as rest) ->
            let tys = rest |> List.map formatTy |> String.concat ", "
            let noun = if rest.Length = 1 then "argument" else "arguments"
            Some $"'{head}'{partialDiscardMark}still needs {rest.Length} more {noun} ({tys})"
        | _ -> None

// The statement rule: a pure expression statement must have type unit.
// Classification is the parser's mode decision alone (SCmd vs SExpr) — no
// name lookup, no type direction; the removed form-2 exemption (bare
// sh/cmd applications) must not creep back in here.
// the uncalled-function tail — fixOf reads it back [D:structured-fixes]
let callItTail = " — that is the function itself, not its result: call it with ()"

let discardError (ty: Ty) : string option =
    match ty with
    | TUnit -> None
    // a unit -> X value as a statement is a function nobody called
    // [D:structured-fixes]: the lesson is the call, not the binding
    | TFun(TUnit, _) as ty -> Some $"this statement computes a {formatTy ty} and discards it{callItTail}"
    // a hole-typed statement descends from an already-reported failed
    // let — silent, not a second complaint [PLAN-diagnostics-arc B6]
    | TVar v when v.StartsWith "__hole" -> None
    | TSeq TUnit ->
        Some "this statement computes a seq<unit> and discards it — a lazy effect sequence never runs; use Seq.iter"
    | TSeq(TNamed("FileRow", [])) as ty ->
        Some(
            $"this statement computes a {formatTy ty} and discards it — bind it, or pipe it to print"
            + " (for a plain listing, ^ls runs the real program)"
        )
    // an unresolved statement type [D:exit-polymorphic]: nothing
    // determines it — almost always a helper whose body ends in
    // exit/fail (diverging, so polymorphic — never unit). A bare
    // "computes a 'a1" names no cause; this names it and the repair.
    | TVar _ ->
        Some(
            $"this statement computes a value of undetermined type and discards it — an unresolved type here usually means the helper ends in exit or fail, which makes it polymorphic, not unit: return the exit code and exit at the call site (exit (helper …)), or bind the value"
        )
    | ty -> Some $"this statement computes a {formatTy ty} and discards it — bind it, or pipe it to print"

// ---------------------------------------------------------------------------
// The checked-statement pipeline — one owner [D:one-pipeline]:
// parse -> statement dispatch -> check -> statement-rule gate,
// physical spans computed inside. Every consumer (runner, REPL, -e,
// check/LSP, the oracle mirror) calls this and only renders.

// an exported member's signature [D:pub-let] — what its `pub let` annotations
// spell. Line/Col are the member's own physical site; Scheme is the
// annotated type generalized (the body's check refines its Cs).
type MemberSig = {
    Ty: Ty
    Scheme: Scheme
    Line: int
    Col: int
}

// the export context a module check threads [D:pub-let]: None =
// script/REPL/-e, where `pub` refuses with the teaching. Signed = every
// exported name (the defined-once guard); Implemented = every module-own
// binder so far; SigLines = each exported member's line, where its ///
// doc lives.
type SigContext = {
    Signed: Set<string>
    Implemented: Set<string>
    SigLines: Map<string, int>
}

module SigContext =
    let empty = {
        Signed = Set.empty
        Implemented = Set.empty
        SigLines = Map.empty
    }

type CheckedKind =
    | KType of decl: Decl * validator: (string * Check.TypedExpr) option
    | KLet of name: string * scheme: Scheme * te: Check.TypedExpr
    | KLetPat of binder: Pattern * schemes: (string * Scheme) list * te: Check.TypedExpr
    | KCmd of te: Check.TypedExpr
    | KExpr of te: Check.TypedExpr
    // the module marker [D:modules-v1] — makes the file a module (decl-only,
    // not runnable); the runner turns it into the running-a-module error
    | KModule of name: string option * kwSpan: Span
    // a resolved import [D:modules-v1] — its Env merge already applied
    | KImport of LoadedModule

[<RequireQualifiedAccess>]
type StmtTag =
    | Type
    | Let
    | LetPat
    | Cmd
    | Expr

type StmtDiag = {
    PhysLine: int
    PhysCol: int
    PhysEnd: (int * int) option // physical end of the span, when known
    Tag: StmtTag option // None for parse failures (kind unknown)
    HasCol: bool // false only for col-less parse failures
    Span: Span option // None for parse failures
    Parse: bool // parse error (FParsec text) vs type error (message)
    Code: string // the rule it reports [D:diagnostic-codes]
    Message: string
    // multi-file [D:modules-v1]: File=Some when PhysLine/PhysCol point
    // into another file (a module's own error site); Note carries an
    // extra (line, col, message) in the current file (the import-line
    // "imported here"). Both default to None (single-file).
    File: string option
    Note: (int * int * string) option
    // related sites in the SAME file as the primary [D:diagnostic-tags]
    Related: (int * int * string) list
    // the runner prints warnings even when the discard gate then
    // errors (standing behavior) — they travel with the diag
    Warnings: (int * int * string * string) list
}

// ---- `$name` in a plain string [D:string-literal-dollar] -------------------
// A plain "…" never interpolates, so `echo "hello $name"` prints the
// dollar and the word. The `$name`s written inside the plain string
// literals of a statement, each with the logical column of its `$`: the
// literal is told by its opening quote in the line's own text (not `@"`,
// `$"`, `"""` or a single-quoted word, whose writers chose their form)
let private dollarName =
    Text.RegularExpressions.Regex @"\$(?:@?([A-Za-z_][A-Za-z0-9_]*)|\{([A-Za-z_][A-Za-z0-9_]*)\})"

/// one `$name` as written (`$name`, `$@name`, `${name}`), the logical
/// column of its `$`, the column its literal opens at, and whether the
/// statement itself binds the name around the literal
type DollarName = {
    Written: string
    Name: string
    Col: int
    Literal: int
    Local: bool
}

let dollarNamesIn (ll: LogicalLine) (te: Check.TypedExpr) : DollarName list =
    if not (ll.Text.Contains '$') then
        []
    else
        [
            for s, locals in Check.stringLiterals te do
                let at = s.Span.Start.Col - 1
                let width = s.Span.End.Col - s.Span.Start.Col

                if
                    s.Span.Start.Line = s.Span.End.Line
                    && at >= 0
                    && width >= 2
                    && at + width <= ll.Text.Length
                    && ll.Text[at] = '"'
                    && not (at > 0 && (ll.Text[at - 1] = '@' || ll.Text[at - 1] = '$'))
                    && not (ll.Text.Substring(at, width).StartsWith "\"\"\"")
                then
                    for m in dollarName.Matches(ll.Text.Substring(at, width)) do
                        let name =
                            if m.Groups[1].Success then
                                m.Groups[1].Value
                            else
                                m.Groups[2].Value

                        {
                            Written = m.Value
                            Name = name
                            Col = at + m.Index + 1
                            Literal = at
                            Local = Set.contains name locals
                        }
        ]

/// a name the script bound itself: in scope, and not the builtin of
/// that name (a shell snippet's `$ls` is not about weir's `ls`)
let private ownBinding (tenv: TypeEnv) (name: string) : bool =
    match Map.tryFind name tenv.Values with
    | Some mine ->
        not (System.Char.IsUpper name[0])
        && [ Builtins.typeEnv; Builtins.typeEnvStrict ]
           |> List.forall (fun b ->
               match Map.tryFind name b.Values with
               | Some theirs -> not (obj.ReferenceEquals(mine, theirs))
               | None -> true)
    | None -> false

/// the `$name`s of a statement that name a binding in scope at them —
/// none from a literal that also holds a lowercase `$word` naming nothing:
/// that literal is a template with words of its own (a prompt format's
/// "$symbol$branch in $style"), not a missed interpolation
let dollarBindingsIn (tenv: TypeEnv) (ll: LogicalLine) (te: Check.TypedExpr) : DollarName list =
    let bound (d: DollarName) = d.Local || ownBinding tenv d.Name

    dollarNamesIn ll te
    |> List.groupBy (fun d -> d.Literal)
    |> List.collect (fun (_, ds) ->
        if
            ds
            |> List.exists (fun d -> not (bound d) && not (System.Char.IsUpper d.Name[0]))
        then
            []
        else
            List.filter bound ds)

/// what the warning says [D:string-literal-dollar]
let dollarMessage (d: DollarName) : string =
    let repair =
        if d.Written.StartsWith "$@" then
            $"pass {d.Written} outside the quotes"
        else
            $"write $\"… {{{d.Name}}} …\", or pass ${d.Name} outside the quotes"

    $"'{d.Written}' inside \"…\" is text, not the value of '{d.Name}' — a plain string does not interpolate: {repair} (to mean the text, quote it '…' in a command, @\"…\" in an expression)"

type CheckedStatement = {
    Kind: CheckedKind
    Env: TypeEnv // the env AFTER this statement (bindings added)
    Warnings: (int * int * string * string) list // physical line, col, code, message
    // a `pub let` is its own signature [D:pub-let]: the member it exports
    Export: MemberSig option
}

// gateExprs: scripts apply the statement rule (values must be bound or
// printed); the REPL and -e echo values instead — the same pipeline,
// one explicit switch, never a re-derivation
// assume only command-shaped words (letter-initial, ident chars +
// dashes; never keywords, never dotted): the expression grammar must
// keep claiming Env.load, from-adapters, and punctuation heads
let private caseNameSets =
    System.Runtime.CompilerServices.ConditionalWeakTable<Map<string, TypeDef>, Set<string>>()

let private caseNameSet =
    System.Runtime.CompilerServices.ConditionalWeakTable<Map<string, TypeDef>, Set<string>>.CreateValueCallback
        (fun types ->
            types
            |> Seq.collect (fun (KeyValue(_, def)) ->
                match def with
                | Union u -> u.Cases |> List.map fst
                | Record _ -> [])
            |> Set.ofSeq)

/// the binding of the script's own a head that is no program misspells
/// [D:head-reading]: lowercase, in scope and near. A head of two letters
/// names none — every short program is one edit from another
let nearOwnBinding (tenv: TypeEnv) (head: string) : string option =
    if head.Length < 3 || head.Length > 64 then
        None
    else
        tenv.Values
        |> Map.keys
        |> Seq.filter (fun n ->
            n <> head
            && n.Length > 0
            && System.Char.IsLower n[0]
            && abs (n.Length - head.Length) <= 2
            && ownBinding tenv n)
        |> Seq.map (fun n -> n, editDistance head n)
        |> Seq.filter (fun (n, d) -> nearGuess head n d)
        |> Seq.sortBy snd
        |> Seq.tryHead
        |> Option.map fst

/// the nearest name to a head that is no program here [D:head-reading]:
/// a lowercase name in scope before a program on PATH, the same for
/// check and for run
let missingHeadHint (tenv: TypeEnv) (prog: string) : string =
    didYouMean
        prog
        (Seq.append
            (Map.keys tenv.Values
             |> Seq.filter Types.isUserName
             |> Seq.filter (fun n -> n <> prog && n.Length > 0 && System.Char.IsLower n[0]))
            (Extern.names () :> seq<string>))

let assumeResolver (tenv: TypeEnv) : Parser.Resolver =
    // a union case of any known type (an ambiguous imported one
    // included) is an expression head, never a program — so check
    // reaches the runner's "module-qualified here" verdict [D:assume-resolver]
    {
        resolver tenv with
            IsExternal =
                fun n ->
                    Extern.exists n
                    // a path head that does not exist yet (`./gen.sh`, built
                    // earlier in the script) is the PATH rule's: check warns,
                    // run errors [D:path-head-warn]. Only path-led words — no
                    // expression starts with '/' or '.', while `total/2` is
                    // arithmetic
                    || ((n.StartsWith "./" || n.StartsWith "../" || n.StartsWith "/")
                        && not (n.Contains '\000'))
                    || (n.Length > 0
                        && System.Char.IsLetter n[0]
                        && not (Parser.isKeyword n)
                        // a declared type or module is never a command — else the
                        // named literal `Ctx { .. }` / `Paths.Ctx { .. }` mis-parses
                        // under check's assume-command rule [D:modules-v1]
                        && not (Map.containsKey n tenv.Types)
                        && not (Map.containsKey n tenv.Modules)
                        // an import's type, its bare name ambiguous [D:qualified-type-names]
                        && not (tenv.ModuleTypes |> Map.exists (fun _ owned -> owned.ContainsKey n))
                        && not (caseNameSets.GetValue(tenv.Types, caseNameSet).Contains n)
                        && n |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || c = '_' || c = '-'))
                    // a word no weir expression can be is a program's name
                    // whether or not it is installed [D:program-only-head]:
                    // a `++` (`g++`), or a point before a digit after a
                    // name (`python3.12`)
                    || (n.Length > 1
                        && System.Char.IsLetter n[0]
                        && n
                           |> Seq.forall (fun c ->
                               System.Char.IsLetterOrDigit c || c = '_' || c = '-' || c = '.' || c = '+')
                        && (n.Contains "++"
                            || (not (n.Contains "..")
                                && n |> Seq.pairwise |> Seq.exists (fun (a, b) -> a = '.' && System.Char.IsDigit b))))
    }

// mkR builds the resolver from the current env per statement, so
// script-defined names are known at parse time — bindings shadow PATH
// commands by construction (`let cat = ...` then `cat x` is an
// application; ^cat forces the binary) [D:assume-resolver].
// FParsec dumps embed the assembled logical line — never what the user
// wrote. Strip every snippet+caret block, keep the diagnostic text,
// and translate embedded positions to physical line/col
// [D:clean-parse-dump].
let cleanParseDump (ll: LogicalLine) (msg: string) : string =
    // no-leak [D:sibling-sentinel]: FParsec may echo the assembled line or
    // list the sentinel as an expected token; the machine sentinel must
    // never surface — render both the raw char and FParsec's  escape
    // (its expected-set rendering) as ';'
    let msg =
        msg
            .Replace(Parser.sibSepStr, ";")
            .Replace("\\u001f", ";")
            .Replace(Parser.fieldSepStr, ";")
            .Replace("\\u001d", ";")

    let lines = msg.Replace("\r\n", "\n").Split('\n') |> Array.toList

    let isCaret (l: string) =
        l.Trim() <> "" && l.Trim() |> Seq.forall ((=) '^')

    let translateErrorLine (l: string) : string option =
        let m = System.Text.RegularExpressions.Regex.Match(l, @"Error in Ln: 1 Col: (\d+)")

        if m.Success then
            let pl, pc = translate ll (int m.Groups[1].Value)
            Some($"at line {pl}, col {pc}:")
        else
            None

    let rec go (first: bool) (acc: string list) (rest: string list) =
        match rest with
        | [] -> List.rev acc
        | l :: tail ->
            match translateErrorLine l with
            | Some pos ->
                // drop the snippet rows up to and including the caret
                let indent = l |> Seq.takeWhile ((=) ' ') |> Seq.length

                let rec dropSnippet r =
                    match r with
                    | [] -> []
                    | x :: xs when isCaret x -> xs
                    | _ :: xs -> dropSnippet xs

                // the first position is the diag's own — consumers render
                // it with the source line; only backtrack positions stay
                let acc' = if first then acc else (String(' ', indent) + pos) :: acc
                go false acc' (dropSnippet tail)
            | None -> go first (l :: acc) tail

    // internal backtrack labels never surface [D:label-leaks]: drop any
    // line carrying the marker (raw or FParsec-escaped), then a heading
    // whose whole section emptied
    // openers (header/position lines ending with ':') whose section
    // emptied are dropped too — bottom-up: an opener survives only if
    // the next surviving line is its content (>= indent, non-opener) or
    // a nested opener (> indent)
    let isOpener (l: string) = l.TrimEnd().EndsWith ":"

    let indentOf (l: string) =
        l |> Seq.takeWhile ((=) ' ') |> Seq.length

    let rec dropEmptyOpeners (ls: string list) =
        match ls with
        | [] -> []
        | h :: tail ->
            let kept = dropEmptyOpeners tail

            if isOpener h then
                match kept with
                | next :: _ when
                    (isOpener next && indentOf next > indentOf h)
                    || (not (isOpener next) && indentOf next >= indentOf h)
                    ->
                    h :: kept
                | _ -> kept
            else
                h :: kept

    // rider D3: the foreign words (`while`/`return`/`try`/`def`) are reserved
    // only to explain that weir lacks them, so offering them as tokens the
    // parser expects is backwards. Strip them, consulting Parser's one list.
    // FParsec wraps a long list across lines, so rejoin first — otherwise a
    // token straddling the break is missed, and the list reads better whole.
    // `!` likewise: a guard that only teaches `not` (prefix `!` is not weir)
    let bannedTokens =
        Parser.foreignKeywordWords
        |> List.map (fun w -> "'" + w + "'")
        |> Set.ofList
        |> Set.add "'!'"

    let rebuildExpecting (ls: string list) : string list =
        // FParsec wraps the list at whatever width it likes — sometimes
        // comma-first, sometimes token-first — so a prefix test misses
        // continuations and the banned words survive on the tail line.
        // A continuation is instead any following line that is not a
        // section opener: openers end with ':'.
        let isCont (l: string) =
            l.Trim() <> "" && not (l.TrimEnd().EndsWith ":")

        let rec walk acc rest =
            match rest with
            | [] -> List.rev acc
            | (l: string) :: tail when l.Contains "Expecting:" ->
                let conts = tail |> List.takeWhile isCont
                let after = tail |> List.skip (List.length conts)

                let joined =
                    String.concat " " (l :: (conts |> List.map (fun (c: string) -> c.Trim())))
                // normalise the seam so ", " splitting works wherever it wrapped
                let whole =
                    System.Text.RegularExpressions.Regex.Replace(joined, @"\s+", " ").Replace(" ,", ",")

                let idx = whole.IndexOf "Expecting:"
                let head = whole.Substring(0, idx + "Expecting:".Length)
                let body = whole.Substring(idx + "Expecting:".Length)

                let toks =
                    body.Split([| ", "; " or " |], System.StringSplitOptions.RemoveEmptyEntries)
                    |> Array.map (fun (t: string) -> t.Trim())
                    |> Array.filter (fun t -> t <> "" && not (bannedTokens.Contains t))
                    |> List.ofArray
                    // two alternatives can carry the same relabelled token
                    // [D:clean-parse-dump]: the separator renders `';'` from
                    // more than one branch, so the set read `';' or ';'` —
                    // collapse to distinct, first spelling kept
                    |> List.distinct

                let rendered =
                    match toks with
                    | [] -> head
                    | [ one ] -> head + " " + one
                    | many ->
                        head
                        + " "
                        + String.concat ", " (List.truncate (many.Length - 1) many)
                        + " or "
                        + List.last many

                walk (rendered :: acc) after
            | l :: tail -> walk (l :: acc) tail

        walk [] ls

    // rider D5: FParsec's backtracking trace is the parser talking to its
    // author. `go` already dropped the diagnostic's own position (consumers
    // render that with the source line), so any position line still standing
    // is a backtrack position — drop those and FParsec's EOF note, and the
    // "The parser backtracked after:" opener empties and dropEmptyOpeners
    // takes it.
    //
    // Kept under WEIR_LOG=debug: backtrack positions tell weir's own
    // developers where the grammar gave up — the wrong part was the
    // audience, not the information, so this hides rather than deletes.
    // `Unknown Error(s)` is FParsec claiming an error while having
    // nothing to say — dropped too, since that content alone would keep
    // the backtrack section (and its opener) alive after the position
    // lines go.
    let isBacktrackNoise (l: string) =
        let t = l.Trim()

        t.StartsWith "Note: The error occurred"
        || t = "Unknown Error(s)"
        || System.Text.RegularExpressions.Regex.IsMatch(t, @"^at line \d+, col \d+:$")

    go true [] lines
    |> rebuildExpecting
    |> List.filter (fun l ->
        not (l.Contains Parser.internalLabelMarker || l.Contains "\\u0006")
        && not (not (Builtins.debugEnabled ()) && isBacktrackNoise l)
        && l.Trim() <> "")
    |> dropEmptyOpeners
    // the dump quotes source text (a head, an excerpt) [D:error-data-escape]
    |> List.map quoteData
    |> String.concat "\n"

// ---- transitive types [D:transitive-types] -------------------------------
// a type reached only through another module's signatures holds its plain
// name while nothing else wants it; a local declaration or a direct
// import of another same-named type takes the name, and the transitive
// one moves to its origin-qualified name ("A.Pt") everywhere in the env,
// so its values keep their type

let private renameTy (m: System.Collections.Generic.IReadOnlyDictionary<string, string>) (ty: Ty) : Ty =
    let same (a: obj) (b: obj) = obj.ReferenceEquals(a, b)

    let rec go ty =
        match ty with
        | TNamed(n, args) ->
            let n' =
                match m.TryGetValue n with
                | true, k -> k
                | _ -> n

            let args' = goList args

            if same n' n && same args' args then
                ty
            else
                TNamed(n', args')
        | TFun(a, b) ->
            let a' = go a
            let b' = go b
            if same a' a && same b' b then ty else TFun(a', b')
        | TSeqK(t, k) ->
            let t' = go t
            if same t' t then ty else TSeqK(t', k)
        | TTuple ts ->
            let ts' = goList ts
            if same ts' ts then ty else TTuple ts'
        | TRowVar(r, fields) ->
            let fields' = goFields fields
            if same fields' fields then ty else TRowVar(r, fields')
        | t -> t

    and goList (ts: Ty list) : Ty list = Weir.Check.mapShared go ts

    and goFields (fs: (string * Ty) list) : (string * Ty) list =
        fs
        |> Weir.Check.mapShared (fun ((f, t) as x) ->
            let t' = go t
            if same t' t then x else (f, t'))

    if m.Count = 0 then ty else go ty

let private renameScheme (m: System.Collections.Generic.IReadOnlyDictionary<string, string>) (sch: Scheme) : Scheme =
    let ty = renameTy m sch.Ty

    if obj.ReferenceEquals(ty, sch.Ty) then
        sch
    else
        { sch with Ty = ty }

let private renameDef (m: System.Collections.Generic.IReadOnlyDictionary<string, string>) (def: TypeDef) : TypeDef =
    let changed (a: Ty) (b: Ty) = not (obj.ReferenceEquals(a, b))

    match def with
    | Record rd ->
        let fields = rd.Fields |> List.map (fun (f, t) -> f, renameTy m t)

        if List.exists2 (fun (_, a) (_, b) -> changed a b) fields rd.Fields then
            Record { rd with Fields = fields }
        else
            def
    | Union u ->
        let cases = u.Cases |> List.map (fun (c, p) -> c, p |> Option.map (renameTy m))

        let caseChanged (_, a) (_, b) =
            match a, b with
            | Some a, Some b -> changed a b
            | _ -> false

        if List.exists2 caseChanged cases u.Cases then
            Union { u with Cases = cases }
        else
            def

let private renameEnvTypes (m: Map<string, string>) (tenv: TypeEnv) : TypeEnv =
    if Map.isEmpty m then
        tenv
    else
        let key n =
            Map.tryFind n m |> Option.defaultValue n

        {
            tenv with
                Values = tenv.Values |> Map.map (fun _ sch -> renameScheme m sch)
                Modules =
                    tenv.Modules
                    |> Map.map (fun _ ms -> ms |> Map.map (fun _ sch -> renameScheme m sch))
                ModulePrivate =
                    tenv.ModulePrivate
                    |> Map.map (fun _ ms -> ms |> Map.map (fun _ sch -> renameScheme m sch))
                Types =
                    tenv.Types
                    |> Map.toList
                    |> List.map (fun (n, d) -> key n, renameDef m d)
                    |> Map.ofList
                ModuleTypes = tenv.ModuleTypes |> Map.map (fun _ owned -> owned |> Map.map (fun _ k -> key k))
                TypeOrigins =
                    tenv.TypeOrigins
                    |> Map.toList
                    |> List.map (fun (n, o) -> key n, o)
                    |> Map.ofList
        }

// "A.Pt@/abs/a.weir" -> "A.Pt", made unique against the env's types
let private qualifiedFree (tenv: TypeEnv) (origin: string) : string =
    let at = origin.IndexOf '@'
    let q = if at > 0 then origin.Substring(0, at) else origin

    let rec free (c: string) =
        if Map.containsKey c tenv.Types then free (c + "'") else c

    free q

let private isTransitive (tenv: TypeEnv) (n: string) =
    tenv.TypeOrigins.ContainsKey n
    && not (
        tenv.ModuleTypes
        |> Map.exists (fun _ owned -> owned |> Map.exists (fun _ k -> k = n))
    )

/// a transitive type named `n` gives its plain name up (see above)
let yieldTransitive (n: string) (tenv: TypeEnv) : TypeEnv =
    if isTransitive tenv n then
        renameEnvTypes (Map [ n, qualifiedFree tenv tenv.TypeOrigins[n] ]) tenv
    else
        tenv

// "A" + "T" -> "A.T", made unique against the env's types and `taken`
let private qualifiedKey (tenv: TypeEnv) (taken: Set<string>) (alias: string) (n: string) : string =
    let rec free (c: string) =
        if Map.containsKey c tenv.Types || taken.Contains c then
            free (c + "'")
        else
            c

    free (alias + "." + n)

/// an imported type holding the plain name `n` gives it up: a transitive
/// one to its origin-qualified name, an import's own one to its
/// alias-qualified key [D:qualified-type-names]
let yieldImported (n: string) (tenv: TypeEnv) : TypeEnv =
    let tenv = yieldTransitive n tenv

    match
        tenv.ModuleTypes
        |> Map.tryFindKey (fun _ owned -> owned |> Map.exists (fun plain k -> plain = n && k = n))
    with
    | Some holder when tenv.TypeOrigins.ContainsKey n ->
        renameEnvTypes (Map [ n, qualifiedKey tenv Set.empty holder n ]) tenv
    | _ -> tenv

// merge a loaded module into the importer's env [D:modules-v1]: values
// (and union ctors) under Modules[Alias], types under their key, and the
// alias's name -> key table under ModuleTypes. An own type keys by its
// plain name while no other import declares that name; when one does,
// both move to their qualified keys ("A.T", "B.T") and the bare name
// resolves to neither [D:qualified-type-names]; a local declaration keeps
// the bare name and the import's type is reached qualified. Its
// transitive types [D:transitive-types] join an existing entry of the
// same origin, else take the plain name if free, else the qualified one.
let mergeModule (tenv: TypeEnv) (lm: LoadedModule) : TypeEnv =
    let originOf n =
        lm.TypeOrigins |> List.tryFind (fst >> (=) n) |> Option.map snd

    let own = Set.ofList lm.TypeNames

    // the first key, in key order, holding origin o
    let keyOfOrigin (t: TypeEnv) (o: string) =
        t.TypeOrigins |> Map.tryPick (fun k held -> if held = o then Some k else None)

    // the alias holding a type named n under its plain key, if any
    let plainHolder (t: TypeEnv) (n: string) =
        t.ModuleTypes
        |> Map.tryPick (fun a owned ->
            match Map.tryFind n owned with
            | Some k when k = n -> Some a
            | _ -> None)

    // whether any alias declares a type named n
    let anyOwner (t: TypeEnv) (n: string) =
        t.ModuleTypes |> Map.exists (fun _ owned -> Map.containsKey n owned)

    // each own type claims its key, moving another import's holder of the
    // plain name to that holder's qualified key
    let tenv, ownKeys, ownTaken =
        lm.TypeNames
        |> List.fold
            (fun (t: TypeEnv, keys: Map<string, string>, taken: Set<string>) n ->
                let claim (t: TypeEnv) k =
                    let keys' = Map.add n k keys

                    let taken' =
                        if Map.containsKey n keys then
                            keys' |> Map.values |> Set.ofSeq
                        else
                            Set.add k taken

                    t, keys', taken'

                match originOf n |> Option.bind (keyOfOrigin t) with
                | Some existing -> claim t existing
                | None ->
                    let t = yieldTransitive n t

                    if Map.containsKey n t.Types then
                        let t =
                            match plainHolder t n with
                            | Some holder -> renameEnvTypes (Map [ n, qualifiedKey t taken holder n ]) t
                            | None -> t

                        claim t (qualifiedKey t taken lm.Alias n)
                    elif anyOwner t n then
                        claim t (qualifiedKey t taken lm.Alias n)
                    else
                        claim t n)
            (tenv, Map.empty, Set.empty)

    let subst =
        let acc = System.Collections.Generic.Dictionary<string, string>()
        let taken = System.Collections.Generic.HashSet<string>(ownTaken)

        // an anonymous shape keys by its canonical spelling everywhere —
        // one type, never qualified [D:anon-literals]
        for n, _ in lm.TypeDefs do
            if not (own.Contains n) && not (n.StartsWith "{|") then
                let o = originOf n |> Option.defaultValue n

                match keyOfOrigin tenv o with
                | Some existing -> acc[n] <- existing
                | None when
                    not (Map.containsKey n tenv.Types)
                    && not (own.Contains n)
                    && not (taken.Contains n)
                    && not (tenv.ModuleTypes |> Map.exists (fun _ owned -> Map.containsKey n owned))
                    ->
                    taken.Add n |> ignore
                | None ->
                    let q = qualifiedFree tenv o

                    let rec unique (c: string) =
                        if taken.Contains c then unique (c + "'") else c

                    let q = unique q
                    acc[n] <- q
                    taken.Add q |> ignore

        for KeyValue(n, k) in ownKeys do
            if n <> k then
                acc[n] <- k

        acc

    let rename n =
        match subst.TryGetValue n with
        | true, k -> k
        | _ -> n

    let typeDefs =
        lm.TypeDefs
        |> List.choose (fun (n, d) ->
            let n' = rename n

            // joined an existing same-origin entry: nothing to add
            match Map.tryFind n' tenv.TypeOrigins, originOf n with
            | Some held, Some o when held = o -> None
            | _ when n.StartsWith "{|" && Map.containsKey n tenv.Types -> None
            | _ when n' <> n && Map.containsKey n' tenv.Types && not (own.Contains n) -> None
            | _ -> Some(n', renameDef subst d))

    let origins = lm.TypeOrigins |> List.map (fun (n, o) -> rename n, o)

    {
        tenv with
            Modules =
                Map.add
                    lm.Alias
                    (lm.Members |> List.map (fun (n, s) -> n, renameScheme subst s) |> Map.ofList)
                    tenv.Modules
            Types = typeDefs |> List.fold (fun ts (n, d) -> Map.add n d ts) tenv.Types
            ModuleTypes = Map.add lm.Alias ownKeys tenv.ModuleTypes
            TypeOrigins = origins |> List.fold (fun m (n, o) -> Map.add n o m) tenv.TypeOrigins
            ModulePrivate =
                Map.add
                    lm.Alias
                    (lm.PrivateMembers
                     |> List.map (fun (n, s) -> n, renameScheme subst s)
                     |> Map.ofList)
                    tenv.ModulePrivate
            ModulePrivateTypes = Map.add lm.Alias (Map.ofList lm.PrivateTypes) tenv.ModulePrivateTypes
    }

/// a module as its own test file sees it [D:test-sees-private]: the
/// internals join the exports, and nothing is left private
let withInternals (lm: LoadedModule) : LoadedModule = {
    lm with
        Members = lm.Members @ lm.Internals.Members
        TypeNames = lm.TypeNames @ lm.Internals.TypeNames
        TypeDefs = lm.TypeDefs @ lm.Internals.TypeDefs
        TypeOrigins = lm.TypeOrigins @ lm.Internals.TypeOrigins
        PrivateMembers = []
        PrivateTypes = []
        MemberDocs = lm.Internals.MemberDocs |> Map.fold (fun m n d -> Map.add n d m) lm.MemberDocs
        Internals = {
            Members = []
            TypeNames = []
            TypeDefs = []
            TypeOrigins = []
            MemberDocs = Map.empty
        }
}

// the file's private types a type reaches [D:pub-types]
// the type a `pub let`'s annotations spell [D:pub-let]: every parameter and
// the result carry one. Error names what is missing, at its span when
// it has one
let private pubLetSig (value: Expr) : Result<Ty, Span option * string> =
    // `let pure` wraps the curried value [D:pure-stage1]
    let value =
        match value.Kind with
        | EWithin(WithinPure, None, None, None, inner) -> inner
        | _ -> value

    let rec lambdas (e: Expr) acc =
        match e.Kind with
        | ELambda(n, span, body) -> lambdas body (Choice1Of2(n, span) :: acc)
        | ELambdaPat(pat, body) -> lambdas body (Choice2Of2 pat :: acc)
        | _ -> List.rev acc, e

    let rec annotations (e: Expr) (acc: Map<string, Ty>) =
        match e.Kind with
        | EAnnot({ Kind = EVar n }, ty, _, Some rest) -> annotations rest (Map.add n ty acc)
        | _ -> acc, e

    let ps, body = lambdas value []
    let annotated, inner = annotations body Map.empty

    let needs (n: string) =
        $"the parameter '{n}' has no type — write ({n}: <type>)"

    let paramTy (p: Choice<string * Span, Pattern>) : Result<Ty, Span option * string> =
        match p with
        | Choice1Of2("()", _) -> Ok TUnit
        | Choice1Of2(n, span) ->
            match Map.tryFind n annotated with
            | Some ty -> Ok ty
            | None -> Error(Some span, needs n)
        | Choice2Of2 { PKind = PTuple parts; PSpan = span } ->
            parts
            |> List.fold
                (fun acc part ->
                    match acc, part.PKind with
                    | Error e, _ -> Error e
                    | Ok tys, PVar n ->
                        match Map.tryFind n annotated with
                        | Some ty -> Ok(ty :: tys)
                        | None -> Error(Some part.PSpan, needs n)
                    | Ok _, _ ->
                        Error(
                            Some span,
                            "a parameter that is a pattern has no type — name it and annotate it: (x: <type>)"
                        ))
                (Ok [])
            |> Result.map (List.rev >> TTuple)
        | Choice2Of2 pat ->
            Error(Some pat.PSpan, "a parameter that is a pattern has no type — name it and annotate it: (x: <type>)")

    let tys = ps |> List.map paramTy

    let firstMissing =
        tys
        |> List.tryPick (fun t ->
            match t with
            | Error e -> Some e
            | Ok _ -> None)

    match firstMissing, inner.Kind with
    | Some e, _ -> Error e
    | None, EAnnot(_, result, _, None) ->
        Ok(
            List.foldBack
                (fun t rest ->
                    match t with
                    | Ok ty -> TFun(ty, rest)
                    | Error _ -> rest)
                tys
                result
        )
    | None, _ when ps.IsEmpty -> Error(None, "the value has no type — write 'pub let name : <type> = …'")
    | None, _ -> Error(None, "the result has no type — write ': <type>' before the '='")

let private privateTypesIn (tenv: TypeEnv) (ty: Ty) : string list =
    let rec walk (ty: Ty) : string list =
        match ty with
        | TFun(a, b) -> walk a @ walk b
        | TSeq t -> walk t
        | TTuple ts -> List.collect walk ts
        | TRowVar(_, fields) -> fields |> List.collect (snd >> walk)
        | TNamed(n, args) ->
            (match Map.tryFind n tenv.OwnTypes with
             | Some false -> [ n ]
             | _ -> [])
            @ List.collect walk args
            @ (if n.StartsWith "{|" then
                   match Map.tryFind n tenv.Types with
                   | Some(Record rd) -> rd.Fields |> List.collect (snd >> walk)
                   | _ -> []
               else
                   [])
        | _ -> []

    walk ty |> List.distinct

let rec private checkStatementCore
    (gateExprs: bool)
    (sigCtx: SigContext option)
    (mkR: TypeEnv -> Parser.Resolver)
    (loadImport: ImportLoader)
    (tenv: TypeEnv)
    (ll: LogicalLine)
    : Result<CheckedStatement, StmtDiag> =
    let r = mkR tenv

    let typed (tag: StmtTag) (terr: Check.TypeError) =
        // a bare member the session aliases has one home to name, as the
        // parser names it where check reads the word as a program
        // [D:head-reading]
        let terr =
            let m =
                System.Text.RegularExpressions.Regex.Match(terr.Message, "^'(\\w+)' is module-qualified here; use ")

            match
                (if terr.Code = Codes.moduleQualified && m.Success then
                     Map.tryFind m.Groups[1].Value Builtins.bareAliasHomes
                 else
                     None)
            with
            | Some home ->
                let n = m.Groups[1].Value

                {
                    terr with
                        Message =
                            $"'{n}' is a bare module member — spell it '{home}.{n}' (bare names live in the REPL session)"
                }
            | None -> terr

        // an Origin is already physical, recorded by the statement that
        // owned the access [D:row-provenance] — it bypasses translate
        let physLine, physCol, physEnd =
            match terr.Origin with
            | Some(ol, oc, len) -> ol, oc, Some(ol, oc + len)
            | None ->
                let pl, pc = translate ll terr.Span.Start.Col
                pl, pc, Some(translate ll terr.Span.End.Col)

        {
            PhysLine = physLine
            PhysCol = physCol
            PhysEnd = physEnd
            Tag = Some tag
            HasCol = true
            Span = Some terr.Span
            Parse = false
            Code = terr.Code
            Message = terr.Message
            File = None
            Note = None
            Related = []
            Warnings = []
        }

    let typedAt (code: string) (tag: StmtTag) (span: Span) (msg: string) =
        typed tag {
            Span = span
            Code = code
            Message = msg
            Origin = None
        }

    let warningsOf te = [
        for w in Check.warnings te do
            let physLine, physCol = translate ll w.Span.Start.Col
            physLine, physCol, w.Code, w.Message

        // a plain string holds `$name` as text [D:string-literal-dollar]:
        // where `name` is a binding the script can see, its value was meant
        for d in dollarBindingsIn tenv ll te do
            let physLine, physCol = translate ll d.Col
            physLine, physCol, Codes.stringLiteralDollar, dollarMessage d
    ]

    // physical translator for the checker's boundary-crossing
    // positions [D:row-provenance]; reset so non-statement consumers
    // (Complete, tests) never see a stale statement
    Check.toPhys.Value <- Some(translate ll)

    // a command head not on PATH, named precisely: the parse path's dump
    // and the runner's "unbound variable" for an unknown statement head both
    // come down to a missing program [D:missing-command-diagnosis]
    // the command heads of a statement that are no program here
    let missingHeadsOf (stmt: Stmt) : (string * Span) list =
        let e =
            match stmt with
            | SLet(_, e)
            | SLetPat(_, e)
            | SExpr e
            | SCmd e -> Some e
            | SType _
            | SSig _
            | SModule _
            | SImport _ -> None

        let rec heads (e: Expr) =
            (match e.Kind with
             | ECmd(HeadLit prog, _, _) when not (Extern.exists prog) -> [ prog, e.Span ]
             | _ -> [])
            @ (chainStageHeads e |> List.filter (fst >> Extern.exists >> not))
            @ (reifiedHead e |> Option.filter (fst >> Extern.exists >> not) |> Option.toList)
            @ (exprChildren e |> List.collect heads)

        e |> Option.map heads |> Option.defaultValue []

    // a head is the script's own binding misspelt [D:head-reading] when it
    // is near one and the line checks with that name in its place: a
    // program beside a binding it resembles (`file`, `let files`) is no typo
    let misspelt (head: string, span: Span) : bool =
        match nearOwnBinding tenv head with
        | None -> false
        | Some name ->
            let at = span.Start.Col - 1

            at >= 0
            && at + head.Length <= ll.Text.Length
            && ll.Text.Substring(at, head.Length) = head
            && (let text = ll.Text.Substring(0, at) + name + ll.Text.Substring(at + head.Length)
                let kept = Check.toPhys.Value

                try
                    checkStatementCore gateExprs sigCtx resolver loadImport tenv { ll with Text = text }
                    |> Result.isOk
                finally
                    Check.toPhys.Value <- kept)

    let missingCommandDiagWith (exact: bool) (onlyName: (string * bool) option) : StmtDiag option =
        let missingHeads =
            match Parser.parseLineFull (assumeResolver tenv) ll.Text with
            | Error _ -> []
            | Ok stmt -> missingHeadsOf stmt

        // the runner reads a dashed head as subtraction (`no-such-tool` as
        // `no - …`) and reports its first segment unbound — no weir name has
        // a dash, so it is the program even past a near-miss suggestion
        // [D:missing-command-diagnosis]
        let namesHead (n: string, ownTypo: bool) (prog: string) =
            (n = prog && not ownTypo) || (not exact && prog.StartsWith(n + "-"))

        match missingHeads with
        | (prog, span) :: rest when
            (match onlyName with
             | Some n -> namesHead n prog
             | None -> true)
            ->
            let physLine, physCol = translate ll span.Start.Col

            let others =
                match rest |> List.map fst |> List.distinct |> List.filter ((<>) prog) with
                | [] -> ""
                | more ->
                    let joined = String.concat ", " more
                    $" (also missing: {joined})"

            let code, message =
                (match Map.tryFind prog Builtins.bareAliasHomes with
                 | Some home ->
                     Codes.moduleQualified,
                     $"'{prog}' is a bare module member, not a program — spell it '{home}.{prog}' (bare names live in the REPL session)"
                 | None ->
                     // a misspelled reifier after `|` reads as a program [D:reifier-term]
                     let afterPipe =
                         let at = min ll.Text.Length (max 0 (span.Start.Col - 1))
                         ll.Text.Substring(0, at).TrimEnd().EndsWith "|"

                     let reifier =
                         Ast.reifierNames
                         |> List.map (fun c -> c, editDistance prog c)
                         |> List.filter (fun (_, d) -> d <= 2)
                         |> List.sortBy snd
                         |> List.tryHead

                     match reifier with
                     // an exact reifier read as a program: the position
                     // refuses the chain, not the spelling [D:statement-lets]
                     | Some(c, 0) when afterPipe ->
                         Codes.formPosition,
                         $"'{c}' is a reifier, but this position is an expression — wrap the chain: $(<command> | {c}); bare command lets belong to statement bodies (top level, if/for/match arms, within blocks)"
                     | Some(c, _) when afterPipe ->
                         Codes.cmdNotFound,
                         $"unknown command '{prog}' — not found on PATH. Did you mean the reifier '{c}'? (`<command> | {c}`)"
                     // a path head [D:path-head-warn]: nothing to install
                     | _ when Extern.isPathy prog ->
                         Codes.cmdNotFound,
                         $"no executable at {prog}{others} — weir resolves command names before running; if the script creates it, name it at run time — `let tool = \"{prog}\"` then `^$tool`"
                     | _ ->
                         // the guess check's warning carries [D:head-reading]
                         let hint =
                             match missingHeadHint tenv prog with
                             | "" -> "."
                             | guess -> guess

                         Codes.cmdNotFound,
                         $"unknown command '{prog}' — not found on PATH{others}{hint} weir resolves command names before running: install the tool, or, if it only exists when the script runs, name it at run time — `let tool = \"{prog}\"` then `^$tool`")

            Some {
                PhysLine = physLine
                PhysCol = physCol
                PhysEnd = Some(translate ll span.End.Col)
                Tag = None
                HasCol = true
                Span = Some span
                Parse = true
                Code = code
                Message = message
                File = None
                Note = None
                Related = []
                Warnings = []
            }
        | _ -> None

    let missingCommandDiag = missingCommandDiagWith false

    // an "unbound variable" that is really a missing program — a let's
    // command body inside a function reads as an application under the
    // runner's hard resolver — gets the unknown-command teaching; the
    // name must be the whole head, so `let y = lenth-1` stays arithmetic
    // [D:missing-command-diagnosis]
    let orMissing (exact: bool) (tag: StmtTag) (terr: Check.TypeError) =
        // in a script a head that misspells its own binding stays that name
        // unbound, and any other is the program it would be [D:head-reading];
        // at the prompt every name in scope is the session's, so a word
        // within two edits of one stays a name — whether or not it is near
        // enough to be offered as a guess [D:suggestion-keeps-name]
        let unboundName =
            if terr.Message.StartsWith "unbound variable '" then
                let name = terr.Message.Substring(18).Split('\'').[0]

                let staysName =
                    if gateExprs then
                        misspelt (name, terr.Span)
                    else
                        name.Length >= 2
                        && (Map.keys tenv.Values
                            |> Seq.exists (fun n -> Types.isUserName n && editDistance name n <= 2))

                Some(name, staysName)
            else
                None

        Error(
            unboundName
            |> Option.bind (fun n -> missingCommandDiagWith exact (Some n))
            |> Option.defaultWith (fun () -> typed tag terr)
        )

    let typedOrMissing (tag: StmtTag) (terr: Check.TypeError) = orMissing true tag terr

    try
        // a head check assumes is a program, and that misspells a binding of
        // the script's own, is that name wherever the line reads as an
        // expression — the runner's reading [D:head-reading]
        let parsed =
            match Parser.parseLineFull r ll.Text with
            | Ok stmt as assumed when missingHeadsOf stmt |> List.exists misspelt ->
                match Parser.parseLineFull (resolver tenv) ll.Text with
                | Ok _ as read -> read
                | Error _ -> assumed
            | other -> other

        match parsed with
        | Error f ->
            // FParsec's primary error is often irrelevant when the real cause
            // is an unresolvable command head (the backtrack note buries it).
            // Retry under the assume-resolver: if that parses, the failure is
            // missing commands — name them precisely instead of the dump.
            // check reads a word that is no program as a command head
            // (assume-resolver); the runner reads it as an expression, so
            // a `|>`-into-a-program refusal of it is check's alone — take
            // the runner's verdict instead, so check and run agree
            // (`xs |> contains x` is module-qualified, not a program)
            // [D:assume-resolver]
            // and so is a teaching the runner has for the text as an
            // expression (`f"{name}"`) [D:head-reading]
            let runnersVerdict =
                if Result.isOk (Parser.parseLineFull (resolver tenv) ll.Text) then
                    match checkStatementCore gateExprs sigCtx resolver loadImport tenv ll with
                    | Error d when f.Message.StartsWith "'|>' applies functions" || d.Code = Codes.foreignForm -> Some d
                    | _ -> None
                else
                    None

            match missingCommandDiag None |> Option.orElse runnersVerdict with
            | Some d -> Error d
            | None ->
                let physLine, physCol, hasCol =
                    match f.Col with
                    | Some col ->
                        let l, c = translate ll col
                        l, c, true
                    | None -> ll.Head, 1, false

                Error {
                    PhysLine = physLine
                    PhysCol = physCol
                    PhysEnd = None
                    Tag = None
                    HasCol = hasCol
                    Span = None
                    Parse = true
                    Code = f.Code
                    Message = cleanParseDump ll f.Message
                    File = None
                    Note = None
                    Related = []
                    Warnings = []
                }
        | Ok(SType decl) ->
            // a local declaration takes its name from a transitive type
            // [D:transitive-types], and in the REPL from an import's own
            // type, which stays reachable qualified [D:qualified-type-names]
            // (a script refuses the redeclaration: dup-type-decl)
            match Check.checkDecl (yieldImported decl.Name tenv) decl with
            | Error terr -> Error(typed StmtTag.Type terr)
            | Ok _ when decl.Pub && sigCtx.IsNone ->
                Error(
                    typedAt
                        Codes.export
                        StmtTag.Type
                        decl.Span
                        $"'pub' exports a module's type, and this is not a module — write 'type {decl.Name}'"
                )
            | Ok tenv' ->
                let tenv' = {
                    tenv' with
                        OwnTypes = Map.add decl.Name decl.Pub tenv'.OwnTypes
                }

                let held =
                    if decl.Pub then
                        match Types.typeDefFor tenv' decl.Name with
                        | Some(Record rd) -> rd.Fields |> List.collect (snd >> privateTypesIn tenv')
                        | Some(Union u) ->
                            u.Cases
                            |> List.collect (snd >> Option.toList >> List.collect (privateTypesIn tenv'))
                        | None -> []
                    else
                        []

                match held with
                | t :: _ ->
                    Error(
                        typedAt
                            Codes.privateName
                            StmtTag.Type
                            decl.Span
                            $"'pub type {decl.Name}' holds the private type '{t}' — write 'pub type {t}' too, so an importer can read the whole value"
                    )
                | [] ->

                    // the `validate` block types against the declared type
                    // [D:validated-types] — its purity is the post-check layer's
                    (match decl.Validate, Types.typeDefFor tenv' decl.Name with
                     | Some v, Some(Union { Validated = Some id }) ->
                         Check.typecheckValidator tenv' decl.Name v
                         |> Result.map (fun te -> Some(id, te))
                     | _ -> Ok None)
                    |> Result.mapError (typed StmtTag.Type)
                    |> Result.map (fun validator -> {
                        Kind = KType(decl, validator)
                        Env = tenv'
                        Warnings = []
                        Export = None
                    })
        | Ok(SSig(name, ty, nameSpan)) ->
            // a signature line exports nothing [D:pub-let]: the teaching
            // spells the `pub let` it becomes
            let rec split (t: Ty) =
                match t with
                | TFun(a, r) ->
                    let ps, res = split r
                    a :: ps, res
                | t -> [], t

            let ps, res = split ty

            let annotation (t: Ty) =
                match t with
                | TFun _ -> $"({formatTy t})"
                | t -> formatTy t

            let head =
                ps
                |> List.mapi (fun i t -> if t = TUnit then " ()" else $" (a{i + 1}: {annotation t})")
                |> String.concat ""

            let msg =
                match sigCtx with
                | Some _ ->
                    $"'let {name} : …' exports nothing — a member exports with 'pub let', which annotates its types: write 'pub let {name}{head} : {formatTy res} = …' where '{name}' is defined"
                | None ->
                    $"'let {name} : …' binds nothing — a script infers its types: drop the line, or annotate the binding itself (let {name}{head} : {formatTy res} = …)"

            Error(typedAt Codes.retired StmtTag.Let nameSpan msg)
        | Ok(SLetPat({ PKind = PWildcard } as pat, _)) when gateExprs ->
            // a bare `_` binder discards anonymously — binding is how
            // weir silences raise-on-nonzero, so the discard gets a name
            // [D:unused-bindings]; gateExprs scopes the refusal with the
            // discard family (the REPL and -e keep their echo regime)
            Error(
                typedAt
                    Codes.unusedBinding
                    StmtTag.LetPat
                    pat.PSpan
                    "a bare '_' binder discards its value anonymously — name the discard (let _r = …) so the intent survives a grep"
            )
        | Ok(SLetPat(pat, e)) ->
            // a destructuring let cannot rebind an exported member
            // [D:pub-let] — the export keeps the first definition
            let exported =
                sigCtx
                |> Option.bind (fun sc ->
                    Check.patNameSpans pat |> List.tryFind (fun (n, _) -> Set.contains n sc.Signed))

            match exported with
            | Some(n, span) ->
                Error(
                    typedAt
                        Codes.duplicate
                        StmtTag.LetPat
                        span
                        $"'{n}' is already exported above — an exported member is defined once"
                )
            | None ->
                // anonymous adapter shapes persist their defs [D:anon-records]
                let tenv = Check.withAnonDefs tenv e

                match Check.typecheckBinder tenv pat e with
                | Error terr -> typedOrMissing StmtTag.LetPat terr
                | Ok(te, schemes) ->
                    Ok {
                        Kind = KLetPat(pat, schemes, te)
                        Env = schemes |> List.fold (fun e (n, sch) -> bindValue n sch e) tenv
                        Warnings = warningsOf te
                        Export = None
                    }
        | Ok(SLet(name, e)) ->
            // SLet carries the name as a bare string, so re-derive its own
            // columns from the statement text (grammar: ws `let` ws name)
            // [D:squiggle-on-binder]
            let nameSpan =
                let m = Text.RegularExpressions.Regex.Match(ll.Text, @"^\s*(pub\s+)?let\s+")

                if m.Success then
                    {
                        Start = { Line = 1; Col = m.Length + 1 }
                        End = {
                            Line = 1
                            Col = m.Length + 1 + name.Length
                        }
                    }
                else
                    e.Span

            let tenv = Check.withAnonDefs tenv e

            // `pub let` [D:pub-let]: the annotations spell the signature, and the
            // statement is its own export
            let pubSig: Result<(MemberSig * TypeEnv) option, StmtDiag> =
                if not (Text.RegularExpressions.Regex.IsMatch(ll.Text, @"^\s*pub\s+let\s")) then
                    Ok None
                else
                    let pubErr (code: string) (span: Span) msg =
                        Error(typedAt code StmtTag.Let span msg)

                    match sigCtx with
                    | None ->
                        pubErr
                            Codes.export
                            nameSpan
                            $"'pub' exports a module's member, and this is not a module — write 'let {name} …'"
                    | Some sc when Set.contains name sc.Signed || Set.contains name sc.Implemented ->
                        pubErr
                            Codes.duplicate
                            nameSpan
                            $"'{name}' is already defined above — an exported member is defined once"
                    | Some _ ->
                        match pubLetSig e with
                        | Error(span, missing) ->
                            let inferred =
                                match Check.typecheckWith tenv e with
                                | Ok(te, _, _, _) -> $" (the checker infers {formatTy te.Ty})"
                                | Error _ -> ""

                            pubErr
                                Codes.export
                                (defaultArg span nameSpan)
                                $"'pub let {name}' spells its whole signature, and {missing}{inferred}"
                        | Ok ty ->
                            match Check.validateSigTy tenv nameSpan ty with
                            | Error terr -> Error(typed StmtTag.Let terr)
                            | Ok(tenv', ty) when not (privateTypesIn tenv' ty).IsEmpty ->
                                let t = privateTypesIn tenv' ty |> List.head

                                pubErr
                                    Codes.privateName
                                    nameSpan
                                    $"the signature of '{name}' names the private type '{t}' — write 'pub type {t}' to export it, or keep it out of the signature"
                            | Ok(tenv', ty) ->
                                let line, col = translate ll nameSpan.Start.Col

                                Ok(
                                    Some(
                                        {
                                            Ty = ty
                                            Scheme = generalize ty
                                            Line = line
                                            Col = col
                                        },
                                        tenv'
                                    )
                                )

            match pubSig with
            | Error d -> Error d
            | Ok pubSig ->
                let export = pubSig |> Option.map fst

                let tenv =
                    match pubSig with
                    | Some(_, tenv') -> tenv'
                    | None -> tenv

                match export with
                | Some sd ->
                    // check-against-sig [D:pub-let]: the annotated types flow
                    // into the body's checking; the exported scheme is the
                    // annotations' (plus the body's constraint residue)
                    let sigErrAt (span: Span) msg =
                        Error {
                            typedAt Codes.typeMismatch StmtTag.Let span msg with
                                Related = [ sd.Line, sd.Col, $"the signature declares {formatTy sd.Ty}" ]
                        }

                    match Check.checkBinderName nameSpan name with
                    | Error terr -> Error(typed StmtTag.Let terr)
                    | Ok() ->
                        match Check.typecheckAgainstSig tenv sd.Ty e with
                        | Error(Check.SigBody terr) -> typedOrMissing StmtTag.Let terr
                        | Error(Check.SigShape(implTy, span)) ->
                            // a body ending in a command returns its output
                            // where the signature says unit [D:pub-let]
                            let rec result (t: Ty) =
                                match t with
                                | TFun(_, r) -> result r
                                | t -> t

                            let rec endsInCommand (x: Expr) =
                                match x.Kind with
                                | ELambda(_, _, b)
                                | ELambdaPat(_, b)
                                | ELet(_, _, _, b)
                                | ELetPat(_, _, b)
                                | EAnnot(_, _, _, Some b)
                                | EAnnot(b, _, _, None)
                                | ESeq(_, b) -> endsInCommand b
                                | ECmd _ -> true
                                | EPipe(_, stage) ->
                                    (match stage.Kind with
                                     | ECmd _ -> true
                                     | _ -> false)
                                | _ -> false

                            let hint =
                                match result sd.Ty, result implTy with
                                | TUnit, TSeq TStr when endsInCommand e ->
                                    " — its last line is a command, so it returns the command's output (seq<string>); end the body with `()`"
                                | _ -> ""

                            sigErrAt
                                span
                                ($"the implementation of '{name}' does not match its signature: "
                                 + $"the signature (line {sd.Line}) declares {formatTy sd.Ty}, but the implementation is {formatTy implTy}"
                                 + hint)
                        | Error(Check.SigPinned(v, pinnedTy, span)) ->
                            sigErrAt
                                span
                                ($"the implementation of '{name}' is less general than its signature: "
                                 + $"'{v} (line {sd.Line}) is pinned to {formatTy pinnedTy} here — generalize the implementation, or narrow the signature")
                        | Error(Check.SigMerged(v1, v2, span)) ->
                            sigErrAt
                                span
                                ($"the implementation of '{name}' is less general than its signature: "
                                 + $"'{v1} and '{v2} (line {sd.Line}) are forced to one type here — the signature promises they stay independent")
                        | Ok(te, scheme) ->
                            Ok {
                                Kind = KLet(name, scheme, te)
                                Env = bindValue name scheme tenv
                                Warnings = warningsOf te
                                Export = export
                            }
                | None ->
                    match sigCtx with
                    | Some sc when Set.contains name sc.Signed ->
                        // exported already — a second definition would let the
                        // last binding win at replay while the export keeps the
                        // first's, so the split is refused
                        Error(
                            typedAt
                                Codes.duplicate
                                StmtTag.Let
                                nameSpan
                                $"'{name}' is already exported above — an exported member is defined once"
                        )
                    | _ ->
                        match
                            Check.checkBinderName nameSpan name
                            |> Result.bind (fun () -> Check.typecheckWith tenv e)
                        with
                        | Error terr -> typedOrMissing StmtTag.Let terr
                        | Ok(te, cs, origins, holeDefaults) ->
                            let scheme = generalizeWithOrigins cs origins holeDefaults te.Ty

                            Ok {
                                Kind = KLet(name, scheme, te)
                                Env = bindValue name scheme tenv
                                Warnings = warningsOf te
                                Export = None
                            }
        | Ok(SCmd e) ->
            let tenv = Check.withAnonDefs tenv e

            match Check.typecheck tenv e with
            | Error terr ->
                // a near-miss binding suggestion means a likely typo of a
                // weir name: keep it; otherwise the head is a missing program
                orMissing false StmtTag.Cmd terr
            | Ok te ->
                // a bool-valued chain (| succeeds) as a bare statement is a
                // discarded value, not a stream — the discard family
                // [D:exit-reifiers]. `| complete` (a Completed record) joins
                // it: same mistake, keyed on the distinctive value type.
                let rec exitCodeSpine (t: Check.TypedExpr) =
                    match t.Kind with
                    | Check.TEVar("|exitCoded" | "|exitCodedEnv") -> true
                    | Check.TEApp(f, _) -> exitCodeSpine f
                    | _ -> false

                // the reifier desugar's span starts at the reifier stage
                // (the caret's place) but ends where the command did — before
                // its start; it runs on to the statement's last node
                let wholeSpan =
                    let rec spans (t: Check.TypedExpr) =
                        t.Span :: (Check.childExprs t |> List.collect spans)

                    let key (p: Pos) = p.Line, p.Col
                    let all = spans te |> List.filter (fun sp -> sp.Start.Line > 0)

                    match all with
                    | [] -> te.Span
                    | _ ->
                        let last = all |> List.map (fun sp -> sp.End) |> List.maxBy key

                        if key last > key te.Span.End then
                            { te.Span with End = last }
                        else
                            te.Span

                // where a value is echoed (the REPL, -e) a reified command
                // is a value like any other: `cmd | complete` shows its
                // record, as the value-headed spelling already did
                let reified =
                    match te.Ty with
                    | TBool
                    | TNamed("Completed", _) -> true
                    | TInt -> exitCodeSpine te
                    | _ -> false

                match te.Ty with
                | _ when reified && not gateExprs ->
                    Ok {
                        Kind = KExpr te
                        Env = tenv
                        Warnings = warningsOf te
                        Export = None
                    }
                | TBool ->
                    Error(
                        typedAt
                            Codes.discard
                            StmtTag.Cmd
                            wholeSpan
                            ("this statement computes a bool and discards it — bind it "
                             + "(let ok = ... | succeeds) or use it in a condition")
                    )
                // `set +e; cmd; rc=$?` muscle memory lands here [D:exit-reifiers]
                | TInt when exitCodeSpine te ->
                    Error(
                        typedAt
                            Codes.discard
                            StmtTag.Cmd
                            wholeSpan
                            ("this statement computes the exit code and discards it — bind it "
                             + "(let rc = <command> | exitCode), match on it, or drop '| exitCode' if you don't need the code")
                    )
                // `| complete` captures a Completed record — reading it is
                // the point, so discarding it is the family mistake
                | TNamed("Completed", _) ->
                    Error(
                        typedAt
                            Codes.discard
                            StmtTag.Cmd
                            wholeSpan
                            ("this statement computes a Completed record and discards it — bind it "
                             + "(let r = ... | complete) or read a field (.exitCode, .stdout)")
                    )
                // `cd dir` as a statement moves and says nothing: the
                // directory it returns is a value for the REPL's echo,
                // never a script's stdout [D:cd-silent-statement]
                | _ when
                    (match te.Kind with
                     | Check.TEApp({ Kind = Check.TEVar "cd" }, _) -> true
                     | _ -> false)
                    ->
                    Ok {
                        Kind = KExpr te
                        Env = tenv
                        Warnings = warningsOf te
                        Export = None
                    }
                | _ ->
                    Ok {
                        Kind = KCmd te
                        Env = tenv
                        Warnings = warningsOf te
                        Export = None
                    }
        | Ok(SExpr e) ->
            // statement position demands unit, so a commandish tail arms
            // [D:within-scopes] — reaching through scopes and let-ins.
            // The REPL (gateExprs=false) arms block tails too, so a block's
            // final command inherits the terminal as a top-level one does
            // [D:armed-inherit]; a bare top-level chain stays unarmed for
            // the REPL's own inherit path and its streamed teaching
            let e =
                match e.Kind with
                | _ when gateExprs -> Check.armTail e
                | ECmd _
                | EPipe(_, { Kind = ECmd _ }) -> e
                | _ -> Check.armTail e

            let tenv = Check.withAnonDefs tenv e

            match Check.typecheck tenv e with
            | Error terr ->
                // a near-miss binding suggestion means a likely typo of a
                // weir name: keep it; otherwise the head is a missing program
                orMissing false StmtTag.Expr terr
            | Ok te ->
                // the likeliest intent behind a discarded $(cmd) is "run
                // it" — the wrapper is what is in the way, so the error
                // names the drop [D:district-retirement] (the wrap-it
                // hint's principle, inverted)
                let dropClause = Check.captureDropHint e

                // a diverging tail makes no value to discard
                // [D:fail-bottom]: its fresh var passes the statement gate
                let gated =
                    match te.Ty with
                    | TVar _ when Check.divergesTo e -> None
                    // a discarded partial application names what is
                    // missing [D:partial-echo]; an uncalled unit function
                    // keeps its own lesson
                    | TFun(dom, _) as ty when gateExprs && dom <> TUnit ->
                        partialDiscard tenv te |> Option.orElse (discardError ty)
                    | ty -> if gateExprs then discardError ty else None

                match gated with
                | Some msg ->
                    let msg = msg + dropClause

                    Error {
                        typedAt Codes.discard StmtTag.Expr e.Span msg with
                            Warnings = warningsOf te
                    }
                | None ->
                    Ok {
                        Kind = KExpr te
                        Env = tenv
                        Warnings = warningsOf te
                        Export = None
                    }
        | Ok(SModule(nameOpt, kwSpan)) ->
            // the marker adds no bindings; decl-only enforcement and the
            // running-a-module error are the caller's (loadModule / run)
            Ok {
                Kind = KModule(nameOpt, kwSpan)
                Env = tenv
                Warnings = []
                Export = None
            }
        | Ok(SImport(path, pathSpan, aliasOpt)) ->
            let importLine, importCol = translate ll pathSpan.Start.Col

            // a module-content error (File=Some) reports at the module's own
            // site [D:modules-v1], with an "imported here" note at the import
            // line; an import-statement error reports at the import line
            let importDiag (e: ImportError) =
                match e.File with
                | Some mf -> {
                    PhysLine = e.Line
                    PhysCol = e.Col
                    PhysEnd = None
                    Tag = None
                    HasCol = true
                    Span = None
                    Parse = false
                    Code = e.Code
                    Message = e.Message
                    File = Some mf
                    // point at this level's import; the outermost (entry)
                    // level runs last, so its note (in the entry file) wins
                    Note = Some(importLine, importCol, "imported here")
                    Related = []
                    Warnings = []
                  }
                | None -> {
                    PhysLine = importLine
                    PhysCol = importCol
                    PhysEnd = Some(translate ll pathSpan.End.Col)
                    Tag = None
                    HasCol = true
                    Span = Some pathSpan
                    Parse = false
                    Code = e.Code
                    Message = e.Message
                    File = None
                    Note = None
                    Related = []
                    Warnings = []
                  }

            let stmtErr msg =
                importDiag {
                    File = None
                    Line = 0
                    Col = 0
                    Code = Codes.import
                    Message = msg
                }

            match loadImport path pathSpan (aliasOpt |> Option.map fst) with
            | Error e -> Error(importDiag e)
            | Ok lm ->
                // a session re-import [D:repl-import]: the alias an earlier
                // import holds is unbound first, then the import proceeds as
                // fresh — its types, members and privates replace the old. Its
                // own type keys leave Types/TypeOrigins too, else the new
                // module's same-origin types would join the stale defs
                // [D:qualified-type-names]; a key another import still names
                // stays
                let tenv =
                    if lm.MayRebind && tenv.ModuleTypes.ContainsKey lm.Alias then
                        let others = tenv.ModuleTypes |> Map.remove lm.Alias

                        let dropped =
                            tenv.ModuleTypes[lm.Alias]
                            |> Map.values
                            |> Seq.filter (fun k ->
                                tenv.TypeOrigins.ContainsKey k
                                && not (others |> Map.exists (fun _ owned -> owned |> Map.exists (fun _ k' -> k' = k))))
                            |> Set.ofSeq

                        {
                            tenv with
                                Types = tenv.Types |> Map.filter (fun k _ -> not (dropped.Contains k))
                                TypeOrigins = tenv.TypeOrigins |> Map.filter (fun k _ -> not (dropped.Contains k))
                                Modules = Map.remove lm.Alias tenv.Modules
                                ModuleTypes = Map.remove lm.Alias tenv.ModuleTypes
                                ModulePrivate = Map.remove lm.Alias tenv.ModulePrivate
                                ModulePrivateTypes = Map.remove lm.Alias tenv.ModulePrivateTypes
                        }
                    else
                        tenv

                match lm with
                | lm when Map.containsKey lm.Alias tenv.Modules ->
                    Error(
                        stmtErr
                            $"the name '{lm.Alias}' is already a module in scope; import it under a different name with 'as'"
                    )
                // an alias spelled like a union case in scope (`as Some`) would
                // read as the constructor at every use — refused, as a second
                // module of one name is
                | lm when
                    tenv.Types
                    |> Map.exists (fun _ def ->
                        match def with
                        | Union u -> u.Cases |> List.exists (fun (c, _) -> c = lm.Alias)
                        | _ -> false)
                    ->
                    Error(
                        stmtErr
                            $"the name '{lm.Alias}' is a union case in scope; import the module under a different name with 'as'"
                    )
                | lm ->
                    // a type name another import or a local declaration holds is
                    // no clash: mergeModule keys it [D:qualified-type-names]
                    Ok {
                        Kind = KImport lm
                        Env = mergeModule tenv lm
                        Warnings = []
                        Export = None
                    }
    finally
        Check.toPhys.Value <- None

// [D:pure-stage1]: the pure region's rule, enforced as a post-check
// layer here — the classifier needs the closed builtin surface, so it
// lives after Builtins (Purity.fs), out of Check.fs's compile reach;
// and every consumer — runner, REPL, -e, modules — flows through this
// pipeline [D:one-pipeline], so the layer covers them all. A KLet
// registers its purity into the env the next statement threads:
// transitivity through earlier bindings is one forward pass (no
// `let rec` exists).
// a mismatch between two types of one name from two files
// [D:vendored-identity]: the same module vendored at two contents is two
// modules, and "expected Hook, got Webhook.Hook" alone does not say so
let private twinTypeNote (tenv: TypeEnv) (message: string) : string =
    let m =
        System.Text.RegularExpressions.Regex.Match(message, @"^expected ([A-Za-z_][\w.]*), got ([A-Za-z_][\w.]*)$")

    let origin (name: string) =
        Map.tryFind name tenv.TypeOrigins
        |> Option.bind (fun o ->
            match o.IndexOf '@' with
            | -1 -> None
            | i ->
                let qualified = o.Substring(0, i)
                Some(qualified.Substring(qualified.LastIndexOf '.' + 1), o.Substring(i + 1)))

    if not m.Success then
        ""
    else
        match origin m.Groups[1].Value, origin m.Groups[2].Value with
        | Some(a, fileA), Some(b, fileB) when a = b && fileA <> fileB ->
            $" — two types named {a}: one declared in {quoteData fileA}, the other in {quoteData fileB}; two copies of a module that differ are two modules"
        | _ -> ""

/// the programs a statement tests for with a literal `Path.has "name"` or
/// `Path.which "name"` [D:path-has]
let guardedPrograms (text: string) : Set<string> =
    Text.RegularExpressions.Regex.Matches(text, @"\bPath\.(?:has|which)\s+""([^""\\\s]+)""")
    |> Seq.map (fun m -> m.Groups[1].Value)
    |> Set.ofSeq

let checkStatement
    (gateExprs: bool)
    (sigCtx: SigContext option)
    (mkR: TypeEnv -> Parser.Resolver)
    (loadImport: ImportLoader)
    (tenv: TypeEnv)
    (ll: LogicalLine)
    : Result<CheckedStatement, StmtDiag> =
    // a statement that tests for a program may name it [D:path-has]: the
    // set stands until the next statement's replaces it, so what a
    // consumer reads off this statement afterwards sees it too
    Extern.assume (guardedPrograms ll.Text)
    Desugar.programOnPath.Value <- Extern.exists

    checkStatementCore gateExprs sigCtx mkR loadImport tenv ll
    // no checker var reaches the author [D:user-language-messages]
    |> Result.mapError (fun d -> {
        d with
            Message = Types.normalizeDiagVars d.Message + twinTypeNote tenv d.Message
    })
    |> Result.bind (fun st ->
        let teTag =
            match st.Kind with
            | KLet(_, _, te) -> Some(te, StmtTag.Let)
            | KLetPat(_, _, te) -> Some(te, StmtTag.LetPat)
            | KCmd te -> Some(te, StmtTag.Cmd)
            | KExpr te -> Some(te, StmtTag.Expr)
            | KType(_, Some(_, te)) -> Some(te, StmtTag.Type)
            | KType _
            | KModule _
            | KImport _ -> None

        match teTag with
        | None -> Ok st
        | Some(te, tag) ->
            // pureViolation returns the complete located message
            // (pure's "…forbids effects, but…" or readonly's
            // "…forbids external mutation, but…") [D:pure-stage2]; a
            // validator is a pure region of its own [D:validated-types]
            let coded (code: string) (found: (Span * string) option) =
                found |> Option.map (fun (span, message) -> code, span, message)

            let violation =
                Purity.withTypes st.Env.Types (fun () ->
                    match st.Kind with
                    | KType _ -> Purity.validatorViolation tenv.PureBindings te |> coded Codes.effect
                    | _ ->
                        Purity.pureViolation tenv.PlanRefused tenv.PureBindings te
                        |> coded Codes.effect
                        |> Option.orElseWith (fun () ->
                            Purity.execScopeViolation tenv.ExecHelpers te |> coded Codes.formPosition))

            match violation with
            | Some(code, span, message) ->
                let physLine, physCol = translate ll span.Start.Col

                Error {
                    PhysLine = physLine
                    PhysCol = physCol
                    PhysEnd = Some(translate ll span.End.Col)
                    Tag = Some tag
                    HasCol = true
                    Span = Some span
                    Parse = false
                    Code = code
                    Message = message
                    File = None
                    Note = None
                    Related = []
                    Warnings = []
                }
            | None ->
                match st.Kind with
                | KLet(name, _, te) ->
                    Ok {
                        st with
                            Env = {
                                st.Env with
                                    PureBindings =
                                        Map.add
                                            name
                                            (Purity.withTypes st.Env.Types (fun () ->
                                                Purity.isPureExpr tenv.PureBindings te))
                                            st.Env.PureBindings
                                    PlanRefused =
                                        match Purity.planRefusalOf tenv.PlanRefused te with
                                        | Some why -> Map.add name why st.Env.PlanRefused
                                        | None -> Map.remove name st.Env.PlanRefused
                                    ExecHelpers =
                                        if Purity.execHelperOf tenv.ExecHelpers te then
                                            Set.add name st.Env.ExecHelpers
                                        else
                                            Set.remove name st.Env.ExecHelpers
                            }
                    }
                // a pattern's binders take their names from whatever held
                // them: an earlier pure verdict does not carry over
                // [D:pure-shadow]
                | KLetPat(pat, _, _) ->
                    Ok {
                        st with
                            Env = {
                                st.Env with
                                    PureBindings = Purity.dropPat pat st.Env.PureBindings
                            }
                    }
                | _ -> Ok st)

// ---- unused bindings [D:unused-bindings]: whole-file threading ------------
// The check is a whole-file judgement (a binder's readers may sit any
// number of statements later), so it applies post-fold in every consumer that folds a complete file:
// analyzeLines (check / --can / LSP), the runner's check phase, the
// module loader, and the fidelity mirror. Per-statement consumers
// (REPL, -e, Complete) never see it. An errored statement poisons the
// pass for the whole file — one real error beats N echoes (matching
// the hole scheme).

type UnusedFinding = {
    ULine: int
    UCol: int
    UEndCol: int
    UMessage: string
    // the rebinding site of the shadow variant [D:diagnostic-tags]
    URelated: (int * int * string) list
    // a module's unsigned member nothing in the module reads: its test
    // file may be what reads it, so a test file's import does not refuse
    // the module at it [D:test-sees-private]
    UPrivateMember: bool
}

/// the bare `_` binder's message — the one unused-binding variant that is
/// misnamed, not unnecessary: the structured marker tag consumers test
/// against [D:diagnostic-tags]
let bareDiscardMessage =
    "a bare '_' binder discards its value anonymously — name the discard (let _r = …) so the intent survives a grep"

type UnusedTracker() =
    // pending top-level binders: name -> (physLine, physCol, physEndCol, used)
    let pending =
        System.Collections.Generic.Dictionary<string, int * int * int * bool>()

    let found = ResizeArray<UnusedFinding>()
    let mutable poisoned = false
    // the names written as `$name` inside a plain string somewhere in the
    // file [D:string-literal-dollar]
    let quoted = System.Collections.Generic.HashSet<string>()

    // a binder whose only mention sits in a plain string was meant to be
    // read there: the message says so, where it used to blame the binder
    let plainMsg (n: string) =
        if quoted.Contains n then
            $"'{n}' is bound but never used — the '${n}' inside \"…\" is text, not its value: a plain string does not interpolate. Write $\"… {{{n}}} …\", or pass ${n} outside the quotes"
        else
            $"'{n}' is bound but never used — read it, or name it '_{n}' to keep it deliberately"

    member _.Poison() = poisoned <- true

    member _.Uses(names: seq<string>) =
        for n in names do
            match pending.TryGetValue n with
            | true, (l, c, e, false) -> pending[n] <- (l, c, e, true)
            | _ -> ()

    member _.Locals (ll: LogicalLine) (locals: Check.UnusedLocal list) =
        for u in locals do
            let l, c = translate ll u.USpan.Start.Col
            let _, ec = translate ll u.USpan.End.Col

            found.Add {
                ULine = l
                UCol = c
                UEndCol = max (c + 1) ec
                UMessage =
                    if u.UBareWildcard then
                        bareDiscardMessage
                    else
                        plainMsg u.UName
                URelated = []
                UPrivateMember = false
            }

    /// register a top-level binder; an unread pending binder of the
    /// same name errors at the earlier binder (the shadow rule —
    /// it catches the classic copy-paste bug)
    member _.Binder (ll: LogicalLine) (name: string) (startCol: int) (endCol: int) =
        if not (Check.unusedExempt name) then
            let l, c = translate ll startCol
            let _, ec = translate ll endCol

            (match pending.TryGetValue name with
             | true, (ol, oc, oe, false) ->
                 found.Add {
                     ULine = ol
                     UCol = oc
                     UEndCol = oe
                     UMessage =
                         $"'{name}' is bound but never used before being rebound at line {l} — read it, or name it '_{name}' to keep it deliberately"
                     URelated = [ l, c, $"'{name}' is rebound here" ]
                     UPrivateMember = false
                 }
             | _ -> ())

            pending[name] <- (l, c, max (c + 1) ec, false)

    /// the KLet binder's own span, re-derived from the statement text
    /// exactly as the squiggle does [D:squiggle-on-binder]
    member this.LetBinder (ll: LogicalLine) (name: string) =
        let m =
            Text.RegularExpressions.Regex.Match(ll.Text, @"^\s*(?:pub\s+)?let\s+(?:pure\s+)?")

        let at = if m.Success then m.Length + 1 else 1
        this.Binder ll name at (at + name.Length)

    /// one checked statement, in file order: mark its uses, collect its
    /// block-local findings, then register its own binders (a
    /// same-statement read of the same name reads the outer binding —
    /// no `let rec` exists)
    member this.Feed (ll: LogicalLine) (chk: CheckedStatement) =
        let usage (te: Check.TypedExpr) =
            for d in dollarNamesIn ll te do
                quoted.Add d.Name |> ignore

            let free, locals = Check.bindingUsage te
            this.Uses free
            this.Locals ll locals

        match chk.Kind with
        // a validator reads like a function body [D:validated-types]
        | KType(_, Some(_, te))
        | KCmd te
        | KExpr te -> usage te
        | KType _
        | KModule _
        | KImport _ -> ()
        | KLet(name, _, te) ->
            usage te
            this.LetBinder ll name
        | KLetPat(pat, _, te) ->
            usage te

            for n, sp in Check.patNameSpans pat do
                this.Binder ll n sp.Start.Col sp.End.Col

    /// end of file: every still-unread binder errors — exported module
    /// members exempt (the export is the use); an unexported module
    /// member unread at home is dead private code
    member _.Flush (signedNames: Set<string>) (isModule: bool) : UnusedFinding list =
        if poisoned then
            []
        else
            let flushed = [
                for KeyValue(name, (l, c, e, used)) in pending do
                    if not used && not (Set.contains name signedNames) then
                        {
                            ULine = l
                            UCol = c
                            UEndCol = e
                            UMessage =
                                if isModule then
                                    $"'{name}' is not used in this module — an unexported member is private, so only the module and its test file can read it: use it, export it with 'pub let', or name it '_{name}'"
                                else
                                    plainMsg name
                            URelated = []
                            UPrivateMember = isModule
                        }
            ]

            (List.ofSeq found) @ flushed |> List.sortBy (fun f -> f.ULine, f.UCol)

// ---- possible re-enumeration [D:reenum-warning]: whole-file threading -----
// The hazard is a whole-file judgement like the unused check (a second
// pull may sit any number of statements later), so it applies
// post-fold in analyzeLines — check / --json / --can / the LSP all
// inherit it; the REPL states the same hazard on its binding echo
// instead. Warning severity: advisory, never a gate — check still
// exits 0. Poisoned (any errored statement) = silent, the unused
// check's rule: one real error beats advisory noise.

type ReenumFinding = {
    RLine: int
    RCol: int
    REndCol: int
    RMessage: string
}

type ReenumTracker() =
    // top-level tracked names -> their pulls [D:reenum-indirect];
    // id -> (command, repair)
    let tracked = System.Collections.Generic.Dictionary<string, Check.ReenumCarry>()
    let info = System.Collections.Generic.Dictionary<int, string * string>()
    let counts = System.Collections.Generic.Dictionary<int, int>()
    let found = ResizeArray<ReenumFinding>()
    let mutable nextId = 0
    let mutable poisoned = false

    let fresh () =
        let id = nextId
        nextId <- nextId + 1
        id

    let tracked0 () =
        tracked |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq

    /// count one statement's events: enumerating uses of the tracked set
    /// (top-level and any qualifying block-locals), a warning at the
    /// second and later sites — the first pull is the binding's point,
    /// the second is where the command silently runs again
    let consume (ll: LogicalLine) (events: Check.ReenumEvent list) =
        for ev in events do
            match ev with
            | Check.ReenumBind(id, _, cmd) ->
                // a block-local binder has no clean one-line source to
                // ride the repair — the generic spelling instead
                if not (info.ContainsKey id) then
                    info[id] <- (cmd, "add '|> Seq.toList' at the binding")

                counts[id] <- 0
            | Check.ReenumUse(id, name, note, span) ->
                let n =
                    (match counts.TryGetValue id with
                     | true, c -> c
                     | _ -> 0)
                    + 1

                counts[id] <- n

                if n >= 2 then
                    let cmd, repair = info[id]
                    let l, c = translate ll span.Start.Col
                    let _, ec = translate ll span.End.Col

                    found.Add {
                        RLine = l
                        RCol = c
                        REndCol = max (c + 1) ec
                        RMessage =
                            $"possible re-enumeration: '{name}'{note} is command-backed and unforced — each pull re-runs '{cmd}'; snapshot one run: {repair}"
                    }

    member _.Poison() = poisoned <- true

    member _.Feed (ll: LogicalLine) (chk: CheckedStatement) =
        match chk.Kind with
        | KType _
        | KModule _
        | KImport _ -> ()
        | KLet(name, _, te) ->
            // RHS first (a same-name rebind reads the outer binding — no
            // `let rec` exists)
            let carry, events = Check.reenumLet fresh (tracked0 ()) name te

            // the binding's own command: the repair rides its source when
            // it is one clean line (as streamed-it does); assembled
            // (sentinel-joined) text falls back to the generic spelling
            (match Check.commandBackedUnforced te, carry.Pulls with
             | Some cmd, (id, n) :: _ when n = name ->
                 let src = ll.Text.Trim()

                 let repair =
                     if src.StartsWith "let " && not (src |> Seq.exists System.Char.IsControl) then
                         $"{src} |> Seq.toList"
                     else
                         "add '|> Seq.toList' at the binding"

                 info[id] <- (cmd, repair)
             | _ -> ())

            consume ll events
            tracked.Remove name |> ignore

            if not carry.Pulls.IsEmpty || carry.Forced then
                tracked[name] <- carry
        | KLetPat(pat, _, te) ->
            consume ll (Check.reenumEvents fresh (tracked0 ()) te)

            for n, _ in Check.patNameSpans pat do
                tracked.Remove n |> ignore
        | KCmd te
        | KExpr te -> consume ll (Check.reenumEvents fresh (tracked0 ()) te)

    member _.Flush() : ReenumFinding list =
        if poisoned then [] else List.ofSeq found

// ---- `Seq.toList` on a list [D:list-type]: whole-file threading ----------
// advisory like the re-enumeration warning, and silent the same way when
// any statement errored: the value's type says it is already in memory

type ToListTracker() =
    let found = ResizeArray<ReenumFinding>()
    let mutable poisoned = false

    member _.Poison() = poisoned <- true

    member _.Feed (ll: LogicalLine) (chk: CheckedStatement) =
        match chk.Kind with
        | KType _
        | KModule _
        | KImport _ -> ()
        | KLet(_, _, te)
        | KLetPat(_, _, te)
        | KCmd te
        | KExpr te ->
            for span, ty in Check.redundantToLists te do
                let l, c = translate ll span.Start.Col
                let _, ec = translate ll span.End.Col

                found.Add {
                    RLine = l
                    RCol = c
                    REndCol = max (c + 1) ec
                    RMessage =
                        $"this is already a {formatTy ty} — `Seq.toList` is not needed here; drop it (a seq is what needs it)"
                }

    member _.Flush() : ReenumFinding list =
        if poisoned then [] else List.ofSeq found

// ---- a list pipeline that no longer stops early [D:list-type] --------------
// advisory, fed and flushed as the `Seq.toList` one is: over a list a
// stage finishes where it is written, so a function that is not pure has
// run for elements a later stage would have stopped short of

type EagerRunTracker() =
    let found = ResizeArray<ReenumFinding>()
    let mutable poisoned = false
    // whether reading each top-level name is pure (Purity.readsPure)
    let mutable reads: Map<string, bool> = Map.empty

    member _.Poison() = poisoned <- true

    member _.Feed (ll: LogicalLine) (chk: CheckedStatement) =
        match chk.Kind with
        | KType _
        | KModule _ -> ()
        // a module's pure members stay pure under its alias
        | KImport lm -> reads <- lm.PureMembers |> Set.fold (fun e n -> Map.add $"{lm.Alias}.{n}" true e) reads
        | KLet(_, _, te)
        | KLetPat(_, _, te)
        | KCmd te
        | KExpr te ->
            let runs, after =
                Purity.withTypes chk.Env.Types (fun () ->
                    Purity.eagerRuns reads te,
                    match chk.Kind with
                    | KLet(name, _, _) -> Map.add name (Purity.readsPure reads te) reads
                    | KLetPat(pat, _, _) -> Purity.dropPat pat reads
                    | _ -> reads)

            reads <- after

            for run in runs do
                let l, c = translate ll run.At.Start.Col
                let _, ec = translate ll run.At.End.Col

                found.Add {
                    RLine = l
                    RCol = c
                    REndCol = max (c + 1) ec
                    RMessage =
                        if run.Bound then
                            $"over a list `{run.Stage}` finishes before {run.Later} starts: its predicate has answered for every element by then, so a bound that work moves (the clock, a file) never stops it — `Seq.ofList` before `{run.Stage}` reads the list lazily"
                        else
                            $"over a list `{run.Stage}` finishes before {run.Later} starts: its function runs for elements {run.Later} never reads — `Seq.ofList` before `{run.Stage}` reads the list lazily"
                }

    member _.Flush() : ReenumFinding list =
        if poisoned then [] else List.ofSeq found

// ---- the newTempDir footgun [D:newtempdir-lint]: whole-file threading -----
// A newTempDir binding and its delete can sit any number of statements
// apart (`let d = Path.newTempDir ()` … work … `Dir.deleteAll d`), so the
// pairing is a whole-file judgement — the re-enumeration tracker's shape
// exactly. Fed post-check per statement, flushed after the fold; warning
// severity (advisory, check still exits 0); poisoned on any errored
// statement (one real error beats advisory noise). Modules never bind a
// command/effect `let`, so the pairing cannot arise there — the tracker is
// only fed for scripts.

type TempDirFinding = {
    TLine: int
    TCol: int
    TEndCol: int
    TMessage: string
}

type TempDirTracker() =
    // top-level newTempDir binders: name -> id
    let tracked = System.Collections.Generic.Dictionary<string, int>()
    // every bind id seen (top-level + block-local) still awaiting a delete
    let openIds = System.Collections.Generic.HashSet<int>()
    let found = ResizeArray<TempDirFinding>()
    let mutable nextId = 0
    let mutable poisoned = false

    let fresh () =
        let id = nextId
        nextId <- nextId + 1
        id

    /// walk one statement tree: a delete of an open binder (top-level or a
    /// qualifying block-local) warns once at the delete site
    let consume (ll: LogicalLine) (te: Check.TypedExpr) =
        let tracked0 = tracked |> Seq.map (fun kv -> kv.Key, kv.Value) |> Map.ofSeq

        for ev in Check.tempDirEvents fresh tracked0 te do
            match ev with
            | Check.TempBind(id, _) -> openIds.Add id |> ignore
            | Check.TempDelete(id, name, span, isAll) ->
                if openIds.Remove id then
                    // a matched top-level binder is resolved — drop it so a
                    // later stray delete of a reused name does not re-warn
                    for kv in tracked |> Seq.filter (fun kv -> kv.Value = id) |> Seq.toList do
                        tracked.Remove kv.Key |> ignore

                    let l, c = translate ll span.Start.Col
                    let _, ec = translate ll span.End.Col
                    let deleteCall = if isAll then "Dir.deleteAll" else "Dir.delete"

                    found.Add {
                        TLine = l
                        TCol = c
                        TEndCol = max (c + 1) ec
                        TMessage =
                            $"'{name}' is a Path.newTempDir directory later removed with {deleteCall} — "
                            + $"use a 'within tmp {name}' block instead: it removes the directory on scope exit "
                            + "AND on Ctrl+C/kill, which a manual delete misses (newTempDir is for a directory "
                            + "that must OUTLIVE the scope)"
                    }

    member _.Poison() = poisoned <- true

    member _.Feed (ll: LogicalLine) (chk: CheckedStatement) =
        match chk.Kind with
        | KType _
        | KModule _
        | KImport _ -> ()
        | KLet(name, _, te) ->
            consume ll te
            tracked.Remove name |> ignore

            if Check.isNewTempDirCall te then
                let id = fresh ()
                tracked[name] <- id
                openIds.Add id |> ignore
        | KLetPat(pat, _, te) ->
            consume ll te

            for n, _ in Check.patNameSpans pat do
                tracked.Remove n |> ignore
        | KCmd te
        | KExpr te -> consume ll te

    member _.Flush() : TempDirFinding list =
        if poisoned then [] else List.ofSeq found
