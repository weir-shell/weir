/// Whole-file analysis: `weir check`'s driver and its diagnostics. One of the files Script.fs was [D:script-by-concern].
module Weir.Analyze

open System
open Weir.Ast
open Weir.Types
open Weir.Assemble
open Weir.ReplColor
open Weir.Statements
open Weir.ModuleLoader
open Weir.Diagnostics
open Weir.Sigs
open Weir.Init

// ---- effects before the CLI parse [D:effect-before-args] ------------------
// A top-level statement BEFORE the entry script's first top-level
// `Args.load`/`Env.load` that writes the filesystem, spawns or touches the
// network still runs on `--help` or a bad argument. Advisory (a warning).
// The classification is Effects.effectClass's mutation side — console,
// exit and cd excluded — plus the network members; a function body is a
// definition (it does not run here), and the statement holding the load
// is never judged (a `within` wrapping the load is deliberate). A load
// only inside a function or a branch is a runtime fact: no judgement.

/// the effect a statement runs, as the message names it, and its span
let private firstRunEffect (isLetRhs: bool) (te: Check.TypedExpr) : (string * Span) option =
    let quiet =
        Set [ "print"; "printerr"; "Self.prompt"; "Term.setTitle"; "exit"; "cd"; "|print" ]

    let memberEffect (n: string) =
        match n with
        | "Http.send"
        | "Http.expect"
        | "Http.stream"
        | "Net.portOpen" -> Some $"'{n}'"
        | _ when quiet.Contains n || (Modules.rowFor n |> Option.exists (fun r -> r.Quiet)) -> None
        | _ when Effects.isCommandReifier n -> None // the command is named at its program slot
        | _ ->
            match Effects.effectClass n with
            | Some Effects.Mutation -> Some $"'{n}'"
            | _ -> None

    let rec headOf (e: Check.TypedExpr) =
        match e.Kind with
        | Check.TEApp(g, _) -> headOf g
        | k -> k

    let rec argsOf (e: Check.TypedExpr) =
        match e.Kind with
        | Check.TEApp(g, a) -> argsOf g @ [ a ]
        | _ -> []

    let rec go (top: bool) (e: Check.TypedExpr) : (string * Span) option =
        match e.Kind with
        // a binding's lazy command spawns nothing until read
        // [D:lazy-command-lets]
        | Check.TECmd _ when top && isLetRhs -> None
        | Check.TECmd(Check.THeadLit prog, _, _) -> Some($"the command '{prog}'", e.Span)
        | Check.TECmd(Check.THeadDyn(d, _), _, _) -> Some($"the command '^{d}'", e.Span)
        // a reified command: the program rides the desugar's arguments
        | Check.TEApp _ when
            (match headOf e with
             | Check.TEVar h -> Effects.isCommandReifier h && h <> "|print"
             | _ -> false)
            ->
            // the program's slot in the desugar, as --can reads it
            let h =
                match headOf e with
                | Check.TEVar h -> h
                | _ -> ""

            let progArg =
                if h.StartsWith "|chain" then
                    match
                        argsOf e
                        |> List.tryItem (if h = "|chainOrFailed" || h = "|chainIntoed" then 1 else 0)
                    with
                    | Some {
                               Kind = Check.TEList({ Kind = Check.TETuple(p :: _) } :: _)
                           } -> Some p
                    | _ -> None
                else
                    let slot =
                        if h.StartsWith "|orFailedEnv" || h.StartsWith "|intoedEnv" then
                            2
                        elif h.StartsWith "|orFailed" || h.StartsWith "|intoed" then
                            1
                        elif h.EndsWith "Env" then
                            1
                        else
                            0

                    argsOf e |> List.tryItem slot

            let prog =
                progArg
                |> Option.bind (fun a ->
                    match a.Kind with
                    | Check.TEStr s -> Some(s, a.Span)
                    | _ -> None)

            match prog with
            | Some(p, span) -> Some($"the command '{p}'", span)
            | None -> Some("a command", e.Span)
        | Check.TEVar n -> memberEffect n |> Option.map (fun m -> m, e.Span)
        | Check.TELambda _
        | Check.TELambdaPat _ -> None
        | Check.TEWithin(kind, _, _, _, body) ->
            match kind with
            | WithinTmp -> Some("'within tmp'", e.Span)
            | WithinLock -> Some("'within lock'", e.Span)
            | WithinProc -> Some("'within proc'", e.Span)
            | WithinServe -> Some("'within serve'", e.Span)
            // a plan captures its mutations instead of running them
            | WithinPlan -> None
            | WithinCd
            | WithinEnv
            | WithinPure
            | WithinReadonly -> go false body
        | _ -> Check.tryPickChild (go false) e

    go true te

/// does a top-level statement run a typed boundary load unconditionally
/// (outside a function body or a branch)? Its message name if so.
let private topLevelLoad (te: Check.TypedExpr) : (string * Span) option =
    let named (prefix: string) (name: string) =
        if name.StartsWith "{" then prefix else $"{prefix} {name}"

    let rec go (e: Check.TypedExpr) =
        match e.Kind with
        | Check.TEArgsLoad(target, _) ->
            let name =
                match target with
                | Check.ArgsRecord d -> d.Name
                | Check.ArgsUnion(u, _) -> u.Name
                | Check.ArgsShared(o, _, _, _) -> o.Name

            Some(named "Args.load" name, e.Span)
        | Check.TEEnvLoad(def, _) -> Some(named "Env.load" def.Name, e.Span)
        | Check.TELambda _
        | Check.TELambdaPat _ -> None
        | Check.TEIf(cond, _, _) -> go cond
        | Check.TEMatch(scrut, _) -> go scrut
        | _ -> Check.tryPickChild go e

    go te

/// the warnings over a script's checked statements, in file order
let effectBeforeArgs (path: string) (stmts: (LogicalLine * CheckedKind) list) : Diagnostic list =
    let teOf (k: CheckedKind) =
        match k with
        | KLet(_, _, te)
        | KLetPat(_, _, te) -> Some(true, te)
        | KCmd te
        | KExpr te -> Some(false, te)
        | _ -> None

    let indexed = stmts |> List.indexed

    let load =
        indexed
        |> List.tryPick (fun (i, (ll, k)) ->
            teOf k
            |> Option.bind (fun (_, te) -> topLevelLoad te)
            |> Option.map (fun (name, span) -> i, name, fst (translate ll span.Start.Col)))

    match load with
    | None -> []
    | Some(at, loadName, loadLine) ->
        let consequence =
            if loadName.StartsWith "Env.load" then
                "on a missing or bad variable it has already run; load the environment first"
            else
                "on --help or a bad argument it still runs; load the arguments first"

        indexed
        |> List.takeWhile (fun (i, _) -> i < at)
        |> List.choose (fun (_, (ll, k)) ->
            teOf k
            |> Option.bind (fun (isLet, te) -> firstRunEffect isLet te)
            |> Option.map (fun (what, span) ->
                let l, c = translate ll span.Start.Col
                let el, ec = translate ll span.End.Col

                {
                    File = path
                    Line = l
                    Col = c
                    EndLine = Some el
                    EndCol = Some(if el = l then max (c + 1) ec else ec)
                    Severity = "warning"
                    Parse = false
                    Code = "effect-before-args"
                    Related = []
                    Fix = None
                    Message = $"{what} runs before '{loadName}' (line {loadLine}) — {consequence}"
                }))

// the recovery pass [D:block-recovery], tooling-only: an errored
// statement is re-checked once for its tree, so the editor keeps
// answering inside it. The diagnostic stays the first pass's; the
// binder schemes are the hole schemes the Error branch binds, so the
// partial's kind and its env agree
let private recoverStatement (tenv: TypeEnv) (holeScheme: Scheme) (stmt: Stmt) : CheckedKind option * bool =
    let recovered (e: Expr) (wrap: Check.TypedExpr -> CheckedKind) =
        match Check.typecheckRecovering tenv e with
        | Check.RecoveredExpr(te, _) -> Some(wrap te), false
        | Check.NoRecovery -> None, false
        | Check.RecoveryBudgetExhausted -> None, true

    match stmt with
    | SLet(name, e) -> recovered e (fun te -> KLet(name, holeScheme, te))
    | SLetPat(pat, e) ->
        recovered e (fun te -> KLetPat(pat, Check.patNameSpans pat |> List.map (fun (n, _) -> n, holeScheme), te))
    | SCmd e -> recovered e KCmd
    // statement position demands unit — checkStatementCore's arming
    | SExpr e -> recovered (Check.armTail e) KExpr
    | SType _
    | SSig _
    | SModule _
    | SImport _ -> None, false

/// a `#` line past the directive head [D:directive-diagnostic]: the one
/// pass for `check` and `run`, so both name the same mistake the same way.
/// Column-0 only: a directive is a statement-position thing. Indented `#`
/// lines are continuations — inside a yaml district they are content
/// (`#!/bin/sh` in a block scalar, `#` comments) [D:block-scalars];
/// anywhere else they fail the parse. Returns (physical line, message)
/// per stray line; `run` stops at the first, `check` reports them all.
let directiveMisuses (rawLines: string list) : (int * string) list =
    let body, bodyOffset, _ = scriptBody rawLines

    // a file made for a newer weir says so first [D:weir-header]: the
    // errors below it would be the newer feature's, not the cause
    (weirHeaderFault Weir.Version.current rawLines |> Option.toList)
    @ (body
       |> List.mapi (fun i l -> i, l.TrimEnd())
       |> List.filter (fun (_, l) -> l.StartsWith "#")
       |> List.map (fun (i, l) ->
           let word = l.Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries).[0]

           let msg =
               if word = "#init" then
                   "an init file is not runnable — the REPL loads it; author it anywhere with #init on the first line and symlink it to the config dir (weir/init.weir)"
               elif word = "#session" then
                   "#session lives in the REPL init file (config dir, weir/init.weir) — a script takes its settings from flags and env"
               elif word = "#alias" then
                   "#alias lives in the REPL init file (config dir, weir/init.weir) and at the REPL prompt — a script names its programs directly"
               elif word = "#sig" then
                   "misplaced directive: #sig — #sig lines belong at the file head, before any code, comment or blank line"
               elif word = "#weir" then
                   "misplaced directive: #weir — the #weir line belongs at the file head, before any code, comment or blank line"
               elif word.StartsWith "#!" then
                   "a shebang (#!) is only the first line of the file"
               else
                   $"unknown directive: {word} — a script's directives are #sig and #weir (the REPL init file takes #init, #session and #alias)"

           bodyOffset + i + 1, msg))

/// analyzeLines, with `asInit` forcing the init-file reading (the LSP's
/// canonical init path, marked or not [D:init-marker]). The fifth
/// product is the partials [D:block-recovery]: statements that did NOT
/// check, with their recovered trees — never among `stmts`, so every
/// diagnostic consumer sees exactly the checked ones
/// `let rec f …` and `let mutable x …` fail to parse, so `f` and `x` are
/// never bound: every later "unbound variable" or "command not found"
/// about them repeats the one mistake, and is dropped
let private withoutLostBinders (path: string) (rawLines: string list) (diags: Diagnostic list) : Diagnostic list =
    let lines = Array.ofList rawLines

    let lost =
        diags
        |> List.choose (fun d ->
            if d.File = path && d.Parse && d.Line >= 1 && d.Line <= lines.Length then
                let m =
                    Text.RegularExpressions.Regex.Match(
                        lines[d.Line - 1],
                        @"^\s*let\s+(?:rec|mutable)\s+([a-z_][A-Za-z0-9_']*)"
                    )

                if m.Success then Some m.Groups[1].Value else None
            else
                None)
        |> Set.ofList

    if lost.IsEmpty then
        diags
    else
        diags
        |> List.filter (fun d ->
            not (
                (d.Code = "unbound" || d.Code = "cmd-not-found")
                && lost
                   |> Set.exists (fun n ->
                       d.Message.StartsWith $"unbound variable '{n}'"
                       || d.Message.StartsWith $"command not found on PATH: {n} ")
            ))

/// where a diagnostic sorts in a file's report: by its own position, and
/// one from an imported module by the import line that brought it in,
/// ahead of the note on that line — an error is read before its "imported
/// here", never after
let private anchorOf (path: string) (d: Diagnostic) : int * int * int =
    if d.File = path then
        d.Line, d.Col, (if d.Severity = "note" then 1 else 0)
    else
        match d.Related |> List.tryFind (fun (f, _, _, _) -> f = path) with
        | Some(_, l, c, _) -> l, c, -1
        | None -> d.Line, d.Col, 0

let private analyzeLinesUnder
    (asInit: bool)
    (path: string)
    (rawLines: string list)
    : Diagnostic list *
      (LogicalLine * CheckedStatement) list *
      TypeEnv *
      LogicalLine list *
      (LogicalLine * CheckedStatement) list
    =
    // an #init-marked file checks as the init it is [D:init-marker]:
    // directives rewritten for the full-file pass (hover, completion,
    // statement errors), its declarations are session exports — the
    // unused-binding judgement does not apply (the loader never judges
    // it) — and checkInit adds the loader's own rules
    let initMarked = asInit || isInitMarked rawLines

    // the #session lines are checkInit's: the full-file pass checks their
    // rewritten lets in file order, which is not the loader's (settings
    // before names, prompt after the declarations) — its errors there give
    // way
    let withInitRules (ds: Diagnostic list) : Diagnostic list =
        if initMarked then
            let ic = checkInit assumeResolver path rawLines

            (ds
             |> List.filter (fun d ->
                 not (d.Severity = "error" && d.File = path && Set.contains d.Line ic.Split.BlockLines)))
            @ ic.Diags
        else
            ds

    let rawLines =
        if initMarked then
            stripInitDirectives rawLines
        else
            rawLines

    let rawArr = List.toArray rawLines
    let body, bodyOffset, sigDecls = scriptBody rawLines
    let numbered = body |> List.mapi (fun i l -> bodyOffset + i + 1, l)

    let typeEnv0 = Prelude.extendTypes Builtins.typeEnvStrict

    let typeEnv0 = {
        typeEnv0 with
            Modules = typeEnv0.Modules |> Map.add "Self" selfMembers
    }

    // imports resolve relative to the file being checked [D:modules-v1];
    // one cache per check dedups a diamond, one chain catches a cycle
    let analyzeImport: ImportLoader =
        fileImportLoader assumeResolver (importAnchor path)

    Extern.refresh ()

    // Check-only consumers assume unknown heads are commands, so a
    // script for uninstalled tools still parses; each head missing
    // from PATH becomes a warning (cmd-not-found). The runner keeps
    // hard resolution — same pipeline, explicitly different resolver
    // input (the gateExprs pattern) [D:assume-resolver].

    // Assembly recovery [D:assembly-recovery]: drop the line the
    // error names and retry, keeping each drop as a diagnostic. The
    // runner keeps hard assembly failure; tooling-only.
    let assemblyDiags = ResizeArray<Diagnostic>()

    let plainDiag (line: int) (col: int) (sev: string) (code: string) (msg: string) : Diagnostic = {
        File = path
        Line = line
        Col = col
        EndLine = None
        EndCol = None
        Severity = sev
        Parse = false
        Code = code
        Related = []
        Fix = None
        Message = msg
    }

    let physicalIndent =
        numbered
        |> List.map (fun (n, raw) -> n, raw |> Seq.takeWhile ((=) ' ') |> Seq.length)
        |> Map.ofList

    // the lines a recovery attempt re-indented, at their source indent
    let reindented = ref Map.empty

    let rec assembleRecovering (attempts: int) (input: (int * string) list) =
        let misaligned = ref None

        match assembleWith (fun l c -> misaligned.Value <- Some(l, c)) input with
        | Ok lls -> lls
        | Error msg when attempts > 0 ->
            let line, message =
                match assemblyErrorAt input msg with
                | Some(l, _, rest) -> l, rest
                | None -> -1, msg

            // the named line's content start is the column — in the
            // source, not in an earlier attempt's re-indent
            // [D:recovery-physical-indent]
            let col =
                physicalIndent.TryFind line
                |> Option.map (fun i -> i + 1)
                |> Option.defaultValue 1

            assemblyDiags.Add(plainDiag (if line > 0 then line else 1) col "error" "layout" message)

            match misaligned.Value with
            | Some(l, c) when l = line ->
                // re-indent onto the siblings' column: the line's closers
                // still close, so the statement checks on
                let fix (n, raw: string) =
                    if n = line then
                        n, String(' ', c) + raw.TrimStart(' ')
                    else
                        n, raw

                reindented.Value <- reindented.Value |> Map.add line physicalIndent[line]

                assembleRecovering (attempts - 1) (input |> List.map fix)
            | _ when line > 0 && input |> List.exists (fun (n, _) -> n = line) ->
                assembleRecovering (attempts - 1) (input |> List.filter (fun (n, _) -> n <> line))
            | _ -> []
        | Error _ -> []

    let logicalLines =
        numbered
        |> assembleRecovering 10 // raw lines: assemble classifies/strips internally
        |> List.map (withPhysicalIndents reindented.Value)

    let diags = ResizeArray<Diagnostic>()
    // a shared module's own error is reported once [D:module-error-once]:
    // a module that fails is re-checked at every import site (only a
    // loaded module is cached), so its error arrives once per site —
    // and under each spelling of its path (a symlink); identity is the
    // real path, the first spelling seen is the one printed
    let seenModuleErrors =
        System.Collections.Generic.HashSet<string * int * int * string>()

    let stmts = ResizeArray<LogicalLine * CheckedStatement>()
    let partials = ResizeArray<LogicalLine * CheckedStatement>()
    // first declaration per type name: line * came-from-import
    // [D:dup-type-decl]
    let declaredTypes = System.Collections.Generic.Dictionary<string, int * bool>()

    let warn (wl, wc, code, wm) =
        diags.Add(plainDiag wl wc "warning" code wm)

    let mutable tenv = {
        typeEnv0 with
            LoadTargets = loadTargetsOf typeEnv0 logicalLines
    }

    // a module file [D:modules-v1] is checkable in isolation: direct
    // `weir check` enforces the same decl-only + weak-purity rules an
    // import would (decision 10)
    let isModule =
        match logicalLines with
        | first :: _ ->
            let t = first.Text.TrimStart()
            t = "module" || t.StartsWith "module "
        | [] -> false

    let rec cmdHeads (te: Check.TypedExpr) =
        (match te.Kind with
         | Check.TECmd(Check.THeadLit prog, _, _) when not (Extern.exists prog) -> [ prog, te.Span ]
         // a typed home-path head [D:tilde]: this machine's home
         | Check.TECmd(Check.THeadDyn(d, _), _, _) when
             d.StartsWith "~/"
             && not (
                 System.IO.File.Exists(
                     (try
                         Builtins.homeDir ()
                      with _ ->
                          "")
                     + d.Substring 1
                 )
             )
               ->
               [ d, te.Span ]
         // a reified pipeline's stages [D:chain-reifiers]
         | Check.TEApp(f, { Kind = Check.TEList stages }) when
             (let rec chainVar (g: Check.TypedExpr) =
                 match g.Kind with
                 | Check.TEVar v -> v.StartsWith "|chain"
                 | Check.TEApp(h, _) -> chainVar h
                 | _ -> false

              chainVar f)
             ->
             stages
             |> List.choose (fun st ->
                 match st.Kind with
                 | Check.TETuple({ Kind = Check.TEStr prog; Span = sp } :: _) when not (Extern.exists prog) ->
                     Some(prog, sp)
                 | _ -> None)
         // a single reified command (`$(cmd | complete)`): the program
         // rides as the desugar's literal argument, warned like a
         // plain head [D:exit-reifiers]
         | Check.TEApp _ ->
             let rec spine (e: Check.TypedExpr) acc =
                 match e.Kind with
                 | Check.TEApp(g, a) -> spine g (a :: acc)
                 | Check.TEVar v -> Some(v, acc)
                 | _ -> None

             match spine te [] with
             | Some(v, args) ->
                 match reifiedProgSlot v with
                 | Some(idx, arity) when List.length args = arity ->
                     match List.item idx args with
                     | { Kind = Check.TEStr prog; Span = sp } when not (Extern.exists prog) -> [ prog, sp ]
                     | _ -> []
                 | _ -> []
             | None -> []
         | _ -> [])
        @ (Check.childExprs te |> List.collect cmdHeads)

    // the export state [D:pub-let] — module files only; scripts pass
    // None so `pub` refuses with its explanation
    let mutable sigState = if isModule then Some SigContext.empty else None
    // the module's command-reaching functions so far [D:modules-v1]
    let mutable moduleHelpers: Map<string, int> = Map.empty
    // aliases of imports that failed: a later "no module named" for
    // one echoes the import's own error, so it is not reported
    let mutable failedImports: Set<string> = Set.empty
    // a type declaration that errored: its later uses (`T.create`,
    // `from json T`) are echoes of the one real error, not new ones
    let mutable failedTypes: Set<string> = Set.empty
    // …and a failed record's literal, which resolves to no record now
    let mutable failedRecordLiterals: Set<string> = Set.empty

    // unused bindings [D:unused-bindings]: fed per statement, judged
    // after the fold with the module's Signed set
    let unusedTracker = UnusedTracker()

    // possible re-enumeration [D:reenum-warning]: fed per statement,
    // flushed after the fold; modules too [D:reenum-modules]
    let reenumTracker = ReenumTracker()

    // `Seq.toList` on what is already a list [D:list-type]: the same
    // per-statement feed and post-fold flush
    let toListTracker = ToListTracker()

    // a list pipeline that no longer stops early [D:list-type]: the same
    let eagerRunTracker = EagerRunTracker()

    // the newTempDir footgun [D:newtempdir-lint]: same per-statement
    // feed / post-fold flush; scripts only (modules cannot pair a
    // newTempDir bind with a delete)
    let tempDirTracker = TempDirTracker()

    // budget stop-at-first [D:budget-stop-first]: the per-statement
    // inference budget is a whole-file DoS when the multi-error fold
    // multiplies it across independent burning statements. A budget
    // diagnostic is a stop-and-fix (like the runner/module-loader
    // aborting on first error), so once one is seen the fold reports
    // it and processes no further statement — one burn bounds the file.
    // Ordinary type errors still all report.
    let mutable budgetStop = false

    for ll in logicalLines do
        if not budgetStop then
            // one spelling for the head warning, shared by the Ok walk
            // (typed) and the Error walk (parse-level) below
            let warnMissingHead (prog: string) (startCol: int) =
                let wl, wc = translate ll startCol

                // a near-miss binding bridges the check/run
                // verdict split: the runner reads this head in
                // expression mode and errors "unbound 'xx' —
                // did you mean 'xr'?"; check's command reading
                // must surface the same candidate
                // a missing program suggests programs — externals and
                // lowercase user bindings; a constructor (DMap) is never
                // a plausible command (PLAN-dx-review D5)
                // the name never suggests itself: a forced head that is a
                // binding's own name (`^tool` beside `let tool = …`) is
                // no typo of it
                let hint =
                    didYouMean
                        prog
                        (Seq.append
                            (Extern.names () :> seq<string>)
                            (Map.keys tenv.Values
                             |> Seq.filter Types.isUserName
                             |> Seq.filter (fun n -> n <> prog && n.Length > 0 && System.Char.IsLower n[0])))

                // a string binding of that name is what the dynamic
                // spelling runs [D:dynamic-head]
                let namesProgram =
                    match Map.tryFind prog tenv.Values with
                    | Some sch -> Types.isUserName prog && sch.Ty = TStr
                    | None -> false

                let msg =
                    match Map.tryFind prog Builtins.bareAliasHomes with
                    | Some home ->
                        $"'{prog}' is a bare module member, not a program — spell it '{home}.{prog}' (bare names live in the REPL session)"
                    | None when prog.StartsWith "~/" || Extern.isPathy prog ->
                        $"no executable at {prog} — weir resolves commands before running, so the script cannot start until it exists"
                    | None when namesProgram ->
                        $"command not found on PATH: {prog} — '{prog}' is a binding here, and `^${prog}` runs the program it names"
                    | None ->
                        match Types.foreignReflex prog with
                        | Some said -> $"command not found on PATH: {prog} — {said}"
                        | None ->
                            $"command not found on PATH: {prog}{hint} — weir resolves commands before running, so the script cannot start until it is installed"

                diags.Add {
                    File = path
                    Line = wl
                    Col = wc
                    // the full head word squiggles, not one
                    // char [PLAN-diagnostics-arc A4]
                    EndLine = Some wl
                    EndCol = Some(wc + prog.Length)
                    Severity = "warning"
                    Parse = false
                    Code = "cmd-not-found"
                    Related = []
                    Fix = fixOf rawArr "cmd-not-found" msg wl wc (Some wl) (Some(wc + prog.Length))
                    Message = msg
                }

            match checkStatement true sigState assumeResolver analyzeImport tenv ll with
            | Ok chk ->
                // the statement's own minted anonymous shapes join its env
                // now, not at the next statement's drain [D:anon-literals]:
                // the editor reads a statement's env (completion after the
                // last good line), and the pending table is per-thread
                // state that would otherwise leak into the next analysis
                // [D:lsp-analysis-cache]
                let chk = {
                    chk with
                        Env = Check.withPendingAnonDefs chk.Env
                }

                chk.Warnings |> List.iter warn

                // a duplicate type declaration is an error, not a silent
                // replacement [D:dup-type-decl] — replacement would be
                // retroactive (code above the redeclaration re-resolves
                // against the winner). Scripts only; the REPL replaces
                // by design.
                (match chk.Kind with
                 | KType(decl, _) ->
                     match declaredTypes.TryGetValue decl.Name with
                     | true, (firstLine, viaImport) ->
                         diags.Add(
                             plainDiag
                                 ll.Head
                                 1
                                 "error"
                                 "dup-type"
                                 (if viaImport then
                                      $"type '{decl.Name}' is already provided by the import at line {firstLine}; rename one"
                                  else
                                      $"type '{decl.Name}' is already declared at line {firstLine}")
                         )
                     | _ -> declaredTypes[decl.Name] <- (ll.Head, false)
                 | KImport lm ->
                     for tn in lm.TypeNames do
                         if not (declaredTypes.ContainsKey tn) then
                             declaredTypes[tn] <- (ll.Head, true)
                 | _ -> ())

                (match chk.Kind with
                 | KType _
                 | KModule _
                 | KImport _ -> ()
                 | KLet(_, _, te)
                 | KLetPat(_, _, te)
                 | KCmd te
                 | KExpr te ->
                     for prog, span in cmdHeads te do
                         warnMissingHead prog span.Start.Col)

                (if isModule then
                     let violation =
                         match chk.Kind with
                         | KCmd _
                         | KExpr _ -> Some "a module declares only — 'type' and 'let', no commands or bare expressions"
                         | KLet(_, _, te)
                         | KLetPat(_, _, te) when (Check.commandRunsNow moduleHelpers te).IsSome ->
                             Some(commandAtImport (Check.commandRunsNow moduleHelpers te).Value)
                         | KLet(name, _, te) ->
                             Check.eagerCommandHelper moduleHelpers te |> Option.map (helperAtImport name)
                         | KLetPat(_, _, te) ->
                             Check.eagerCommandHelper moduleHelpers te |> Option.map (helperAtImport "f")
                         | _ -> None

                     (match chk.Kind with
                      | KLet(name, _, te) -> moduleHelpers <- Check.recordCommandBinding moduleHelpers name te
                      | _ -> ())

                     match violation with
                     | Some msg ->
                         let wl, wc = translate ll 1
                         diags.Add(plainDiag wl wc "error" "module-declares-only" msg)
                     | None -> ())

                (match sigState, chk.Kind with
                 | Some sc, KLet(name, _, _) ->
                     // a `pub let` signs itself [D:pub-let]
                     let sc =
                         match chk.Export with
                         | Some sd -> {
                             sc with
                                 Signed = Set.add name sc.Signed
                                 SigLines = Map.add name sd.Line sc.SigLines
                           }
                         | None -> sc

                     sigState <-
                         Some {
                             sc with
                                 Implemented = Set.add name sc.Implemented
                         }
                 | Some sc, KLetPat(_, schemes, _) ->
                     sigState <-
                         Some {
                             sc with
                                 Implemented = schemes |> List.fold (fun st (n, _) -> Set.add n st) sc.Implemented
                         }
                 | _ -> ())

                unusedTracker.Feed ll chk

                reenumTracker.Feed ll chk
                toListTracker.Feed ll chk
                eagerRunTracker.Feed ll chk

                if not isModule then
                    tempDirTracker.Feed ll chk

                stmts.Add(ll, chk)
                tenv <- chk.Env
            | Error d ->
                unusedTracker.Poison()
                reenumTracker.Poison()
                toListTracker.Poison()
                eagerRunTracker.Poison()
                tempDirTracker.Poison()
                d.Warnings |> List.iter warn

                let holeScheme = {
                    Forall = Set.singleton "__hole"
                    Cs = Map.empty
                    Ty = TVar "__hole"
                    RowOrigins = Map.empty
                    HoleDefaults = []
                }

                // [PLAN-diagnostics-arc B5+B6]: an errored statement
                // still (a) surfaces its command-head warnings — no
                // typed tree exists, so the walk is parse-level — and
                // (b) binds its let names to hole schemes so downstream
                // uses don't cascade as "unbound". Suppression with
                // deferral, deliberately: a hole unifies with anything,
                // so a later genuine mismatch against the real type may
                // surface only after this error is fixed — one real
                // error beats N echoes. (The poison-type alternative —
                // suppressing downstream errors that mention the name —
                // needs a new type node through unify; declined as
                // disproportionate.)
                (match Parser.parseLine (assumeResolver tenv) ll.Text with
                 | Ok stmt ->
                     let rec eheads (e: Expr) =
                         (match e.Kind with
                          | ECmd(HeadLit prog, _, _) when not (Extern.exists prog) -> [ prog, e.Span ]
                          | _ -> [])
                         @ (chainStageHeads e |> List.filter (fst >> Extern.exists >> not))
                         @ (reifiedHead e |> Option.filter (fst >> Extern.exists >> not) |> Option.toList)
                         @ (exprChildren e |> List.collect eheads)

                     let exprs =
                         match stmt with
                         | SLet(_, v)
                         | SLetPat(_, v)
                         | SExpr v
                         | SCmd v -> [ v ]
                         | SType _
                         | SSig _
                         | SModule _
                         | SImport _ -> []

                     for prog, span in exprs |> List.collect eheads do
                         if not (d.Code = Codes.unbound && d.Message.StartsWith $"unbound variable '{prog}'") then
                             warnMissingHead prog span.Start.Col

                     let rec patVars (p: Pattern) =
                         match p.PKind with
                         | PVar n -> [ n ]
                         | PTuple ps -> ps |> List.collect patVars
                         | PRecord fields -> fields |> List.map snd |> List.collect patVars
                         | PCase(_, Some inner, _) -> patVars inner
                         | _ -> []

                     let bound =
                         match stmt with
                         | SLet(name, _) -> [ name ]
                         | SLetPat(pat, _) -> patVars pat
                         // a failed union still names its cases, as a
                         // failed let names its binder [D:block-recovery]
                         | SType { Body = DUnion cases } -> cases |> List.map (fun (c, _, _) -> c)
                         | _ -> []

                     (match stmt with
                      | SType decl ->
                          failedTypes <- Set.add decl.Name failedTypes

                          match decl.Body with
                          | DRecord fields ->
                              let names =
                                  fields |> List.map (fun (n, _, _) -> n) |> Set.ofList |> String.concat ", "

                              failedRecordLiterals <-
                                  Set.add $"no declared record has exactly the fields: {names}" failedRecordLiterals
                          | DUnion _ -> ()
                      | _ -> ())

                     (match stmt with
                      | SImport(ipath, _, alias) ->
                          alias
                          |> Option.map fst
                          |> Option.orElseWith (fun () -> deriveModuleName ipath)
                          |> Option.iter (fun alias -> failedImports <- Set.add alias failedImports)
                      | _ -> ())

                     // the tree, against the env the statement checked in;
                     // its env is the hole-bound one below. A budget failure
                     // is not paid twice [D:budget-stop-first]
                     let recovered, recoveryBudget =
                         if Check.isBudgetMessage d.Message then
                             None, false
                         else
                             recoverStatement tenv holeScheme stmt

                     for n in bound do
                         tenv <- bindValue n holeScheme tenv

                     recovered
                     |> Option.iter (fun kind ->
                         partials.Add(
                             ll,
                             {
                                 Kind = kind
                                 Env = tenv
                                 Warnings = []
                                 Export = None
                             }
                         ))

                     // a spent recovery budget stops the fold exactly as a
                     // published budget diagnostic does [D:budget-stop-first]:
                     // one burn bounds the file, not one burn per statement
                     if recoveryBudget then
                         budgetStop <- true
                 | Error _ ->
                     // a statement that does not parse still names its
                     // binder [D:parse-error-binds]: harvested lexically, a
                     // `let NAME` at the statement's start only (never argv),
                     // so its later uses don't echo as "unbound"
                     let m =
                         System.Text.RegularExpressions.Regex.Match(
                             ll.Text,
                             @"^\s*(?:pub\s+)?let\s+([A-Za-z_][A-Za-z0-9_']*)"
                         )

                     if m.Success && not (Parser.keywords.Contains m.Groups[1].Value) then
                         tenv <- bindValue m.Groups[1].Value holeScheme tenv)

                let echoesFailedImport =
                    failedImports
                    |> Set.exists (fun a -> d.Message.StartsWith $"no module named '{a}'")
                    || (match d.File with
                        | Some mf -> not (seenModuleErrors.Add((realPath mf, d.PhysLine, d.PhysCol, d.Message)))
                        | None -> false)
                    || failedTypes
                       |> Set.exists (fun t ->
                           d.Message.StartsWith $"no module named '{t}'"
                           || d.Message.StartsWith $"unknown type '{t}'")
                    || failedRecordLiterals
                       |> Set.exists (fun m -> d.Message = m || d.Message.StartsWith(m + " — "))

                // multi-file [D:modules-v1]: a module error carries File +
                // PhysLine/Col into that other file; its Note is the "imported
                // here" pointer at the import line in this file
                if not echoesFailedImport then
                    let code = d.Code

                    diags.Add {
                        File = d.File |> Option.defaultValue path
                        Line = d.PhysLine
                        Col = d.PhysCol
                        EndLine = d.PhysEnd |> Option.map fst
                        EndCol = d.PhysEnd |> Option.map snd
                        Severity = "error"
                        Parse = d.Parse
                        // the note's site rides as related too [D:diagnostic-tags]
                        Related =
                            (d.Related
                             |> List.map (fun (l, c, m) -> d.File |> Option.defaultValue path, l, c, m))
                            @ (d.Note |> Option.map (fun (nl, nc, nmsg) -> path, nl, nc, nmsg) |> Option.toList)
                        Code = code
                        Fix =
                            fixOf
                                (if d.File.IsSome then [||] else rawArr)
                                code
                                d.Message
                                d.PhysLine
                                d.PhysCol
                                (d.PhysEnd |> Option.map fst)
                                (d.PhysEnd |> Option.map snd)
                        Message = d.Message
                    }

                (match d.Note with
                 | Some(nl, nc, nmsg) when not echoesFailedImport || d.File.IsNone ->
                     diags.Add {
                         File = path
                         Line = nl
                         Col = nc
                         EndLine = None
                         EndCol = None
                         Severity = "note"
                         Parse = false
                         Code = "imported-here"
                         Related = [ d.File |> Option.defaultValue path, d.PhysLine, d.PhysCol, d.Message ]
                         Fix = None
                         Message = nmsg
                     }
                 | _ -> ())

                // budget stop-at-first [D:budget-stop-first]: a budget
                // diagnostic ends the fold — no further statement is
                // checked, so one exhaustion cannot multiply across the file
                if Check.isBudgetMessage d.Message then
                    budgetStop <- true

    // the unused-binding check [D:unused-bindings]: whole-file, so it
    // judges after the fold; poisoned (any errored statement) = silent.
    // A file under .weir/sigs/ is a sig contract — its members
    // (version, exhaustive, Cmd) are read by the sig loader, so the
    // loader is the use and a direct `weir check` agrees with it
    (let isSigContract =
        let norm = path.Replace('\\', '/')
        norm.Contains "/.weir/sigs/" || norm.StartsWith ".weir/sigs/"

     let signedNames =
         sigState |> Option.map (fun sc -> sc.Signed) |> Option.defaultValue Set.empty

     for f in
         (if isSigContract then
              []
          else
              unusedTracker.Flush signedNames isModule) do
         diags.Add {
             File = path
             Line = f.ULine
             Col = f.UCol
             EndLine = Some f.ULine
             EndCol = Some f.UEndCol
             Severity = "error"
             Parse = false
             Code = "unused-binding"
             Related = f.URelated |> List.map (fun (l, c, m) -> path, l, c, m)
             Fix = fixOf rawArr "unused-binding" f.UMessage f.ULine f.UCol (Some f.ULine) (Some f.UEndCol)
             Message = f.UMessage
         })

    // the re-enumeration warning lands on the second and later
    // enumerating uses [D:reenum-warning] — warning severity, so
    // check still exits 0
    (for f in reenumTracker.Flush() do
        diags.Add {
            File = path
            Line = f.RLine
            Col = f.RCol
            EndLine = Some f.RLine
            EndCol = Some f.REndCol
            Severity = "warning"
            Parse = false
            Code = "re-enumeration"
            Related = []
            Fix = None
            Message = f.RMessage
        })

    // `Seq.toList` on a list [D:list-type] — warning severity
    (for f in toListTracker.Flush() do
        diags.Add {
            File = path
            Line = f.RLine
            Col = f.RCol
            EndLine = Some f.RLine
            EndCol = Some f.REndCol
            Severity = "warning"
            Parse = false
            Code = "redundant-tolist"
            Related = []
            Fix = None
            Message = f.RMessage
        })

    // a list pipeline that no longer stops early [D:list-type] — warning
    // severity
    (for f in eagerRunTracker.Flush() do
        diags.Add {
            File = path
            Line = f.RLine
            Col = f.RCol
            EndLine = Some f.RLine
            EndCol = Some f.REndCol
            Severity = "warning"
            Parse = false
            Code = "list-early-exit"
            Related = []
            Fix = None
            Message = f.RMessage
        })

    // the newTempDir footgun [D:newtempdir-lint] lands on the delete
    // site — warning severity, so check still exits 0
    (for f in tempDirTracker.Flush() do
        diags.Add {
            File = path
            Line = f.TLine
            Col = f.TCol
            EndLine = Some f.TLine
            EndCol = Some f.TEndCol
            Severity = "warning"
            Parse = false
            Code = "temp-dir-cleanup"
            Related = []
            Fix = None
            Message = f.TMessage
        })

    // effects before the CLI parse [D:effect-before-args]: the entry
    // script only (a module or init file has no Args.load), silent
    // when a statement errored — one real error beats advice
    (if
         not isModule
         && not initMarked
         && not (diags |> Seq.exists (fun d -> d.Severity = "error"))
     then
         for d in effectBeforeArgs path (stmts |> Seq.map (fun (ll, chk) -> ll, chk.Kind) |> List.ofSeq) do
             diags.Add d)

    (let sigLoadDiags, sigInfos = loadSigs path sigDecls

     // position order, not accumulation order (rider D1): assembly
     // diagnostics are gathered before parsing, so unsorted output leads
     // with "line 4" for a file that was not plausible from byte one.
     // Sorted at the one return, so check / --json / --can / the LSP
     // all inherit it [D:one-pipeline]; stable, so same-position
     // diagnostics keep their emission order.
     List.ofSeq assemblyDiags
     @ List.ofSeq diags
     @ docMisalignments path rawLines
     @ schemaDiagnostics path (List.ofSeq stmts)
     @ sigLoadDiags
     @ sigCmdDiagnostics path sigInfos (List.ofSeq stmts)
     @ continuedCommandDiagnostics path sigInfos (List.ofSeq stmts)
     |> withInitRules
     |> withoutLostBinders path rawLines
     |> List.sortBy (anchorOf path)
     // one diagnostic per source position [D:diagnostic-once]: an
     // or-pattern's body is checked once per alternative [D:or-patterns]
     |> List.distinctBy (fun d -> d.File, d.Line, d.Col, d.Code, d.Message)
     // init declarations are session exports [D:init-marker]: the
     // unused-binding judgement does not apply to a marked file
     |> List.filter (fun d -> not (initMarked && d.Code = "unused-binding"))),
    List.ofSeq stmts,
    typeEnv0,
    logicalLines,
    List.ofSeq partials

/// the stray directive lines report as run reports them, and the rest of
/// the file still checks with those lines blanked (line numbers kept) —
/// never an expected-token dump at the `#` — for every consumer: check,
/// fmt's parse gate, the LSP [D:directive-diagnostic]. An init-marked
/// file checks as the init it is [D:init-marker]; its directives are
/// checkInit's to judge
// one analysis, one budget of suggestion work [D:hint-bounds]: it reports
// every error of a file, so the suggestions are bounded across them
let private analyzeLinesBare (asInit: bool) (path: string) (rawLines: string list) =
    Types.HintBudget.scope (fun () -> analyzeLinesUnder asInit path rawLines)

let analyzeLinesAs (asInit: bool) (path: string) (rawLines: string list) =
    let misuses =
        if asInit || isInitMarked rawLines then
            []
        else
            directiveMisuses rawLines

    if List.isEmpty misuses then
        analyzeLinesBare asInit path rawLines
    else
        let stray = misuses |> List.map fst |> Set.ofList

        let directiveDiags =
            misuses
            |> List.map (fun (line, msg) -> {
                File = path
                Line = line
                Col = 1
                EndLine = None
                EndCol = None
                Severity = "error"
                Parse = false
                Code = "directive"
                Message = msg
                Related = []
                Fix = None
            })

        let checkedLines =
            rawLines |> List.mapi (fun i l -> if stray.Contains(i + 1) then "" else l)

        let diags, stmts, env, lls, partials = analyzeLinesBare asInit path checkedLines

        (directiveDiags @ diags
         |> List.sortBy (fun d ->
             let l, _, r = anchorOf path d
             l, r)),
        stmts,
        env,
        lls,
        partials

let analyzeLines (path: string) (rawLines: string list) = analyzeLinesAs false path rawLines

/// diagnostic rendering shared by `check` and `check --can`
/// [D:can-report] — one spelling for both consumers
/// `parsedAny` is "did any statement parse" — the conservative half of the
/// not-weir heuristic (rider D4). Without it a real script with a broken
/// first line would be told it is not weir at all.
/// `check --can --json` for a script that does not check: the report's
/// object, with no capabilities to list
/// a script that could not be read, as a diagnostic: what a tool reading
/// stdout gets for it [D:check-json-unread]
let unreadDiag (path: string) (message: string) : Diagnostic = {
    File = path
    Line = 1
    Col = 1
    EndLine = None
    EndCol = None
    Severity = "error"
    Parse = false
    Code = Codes.io
    Message = message
    Related = []
    Fix = None
}

/// the capability report of a script nothing was analysed for: every key
/// of the report, empty [D:check-json-unread]
let diagnosticsObject (script: string) (diags: Diagnostic list) : string =
    let none: (System.Text.Json.Utf8JsonWriter -> unit) list = []

    jsonBuild (
        Json.jobj {
            "script", script
            "ok", false
            "diagnostics", [ for d in diags -> fun w -> writeDiag w d ]
            "model", "capability, not behaviour"
            "opaqueSites", 0
            "capabilities", none
        }
    )

/// what a reader at a terminal gets under a diagnostic's own line
/// [D:check-rich]: the source line with the span marked, each related
/// site, and the repair an editor would apply. `source` is the checked
/// file and its lines: a diagnostic in another file shows no line, and
/// neither does a line too wide for the terminal, where a wrapped line
/// would put the mark under the wrong text
let richLines (color: bool) (width: int) (source: (string * string[]) option) (d: Diagnostic) : string list =
    // a tab is four cells here, so the mark's column does not depend on
    // the terminal's stops; the text is data [D:tty-diag-sanitize]
    let shown (s: string) =
        Eval.sanitizeIfTty false (s.Replace("\t", "    "))

    let tint =
        if d.Severity = "error" then
            Color.red color
        else
            Color.yellow color

    let snippet =
        match source with
        | Some(file, lines) when d.File = file && d.Line >= 1 && d.Line <= lines.Length ->
            let raw = lines[d.Line - 1]
            let at = min raw.Length (max 0 (d.Col - 1))

            let stop =
                match d.EndLine, d.EndCol with
                | Some el, Some ec when el = d.Line -> min raw.Length (max (at + 1) (ec - 1))
                | Some el, _ when el > d.Line -> raw.Length
                | _ -> min raw.Length (at + 1)

            let before = shown (raw.Substring(0, at))
            let under = shown (raw.Substring(at, stop - at))
            let line = before + under + shown (raw.Substring stop)

            if String.IsNullOrWhiteSpace raw || CellWidth.ofString line + 4 > width then
                []
            else
                [
                    "    " + line
                    "    "
                    + String(' ', CellWidth.ofString before)
                    + tint (String('^', max 1 (CellWidth.ofString under)))
                ]
        | _ -> []

    snippet
    @ [
        for file, line, col, msg in d.Related ->
            Eval.sanitizeIfTty false $"  related: {quoteData file}:{line}:{col}: {msg}"
    ]
    @ [
        match d.Fix with
        | Some f -> Eval.sanitizeIfTty false $"  fix: {f.Title}"
        | None -> ()
    ]

let printDiags (json: bool) (parsedAny: bool) (source: (string * string[]) option) (diags: Diagnostic list) : unit =
    if json then
        // the encoder is unchanged; a tty sink gets the safe rendering
        // [D:tty-bidi-sanitize]
        Console.WriteLine(
            jsonBuild (Json.arr (seq { for d in diags -> fun w -> writeDiag w d }))
            |> Eval.sanitizeJsonIfTty Console.IsOutputRedirected
        )
    else
        let c = Color.onStdout.Value

        // rider D4: a file that failed at its first statement and produced no
        // parsed statement anywhere is probably not a weir script — say so
        // once instead of leaving the reader to infer it from a list. It
        // precedes the detail rather than replacing it (a reader who wants
        // the parse errors keeps them), and never appears in --json, where a
        // gate wants real diagnostics and not a human affordance. No
        // extension rule: this also covers shebang files, stdin and
        // extensionless fixtures, which an extension check cannot.
        // a bare-member teaching is weir's own diagnosis of weir code —
        // the file is weir, so no preamble [D:bare-partition]
        // nor is any error weir names by its rule: a line it can teach
        // (`a && b`, a foreign keyword) is weir with a habit in it, and
        // only an unrecognised first statement leaves the question open
        let notWeir =
            not parsedAny
            && diags
               |> List.exists (fun d -> d.Line = 1 && d.Parse && d.Severity = "error" && d.Code = Codes.parse)
            && not (
                diags
                |> List.exists (fun d ->
                    d.Line = 1
                    && (d.Message.Contains "is a bare module member"
                        // `let rec` and `let mutable` are weir with a habit in it
                        || d.Message.Contains "is a keyword"
                        || (d.Parse && d.Severity = "error" && d.Code <> Codes.parse)))
            )

        if notWeir then
            match diags with
            | d :: _ ->
                Console.WriteLine(
                    Color.bold c $"{quoteData d.File}"
                    + ": this does not look like a weir script — the first statement could not be parsed"
                    |> Eval.sanitizeIfTty Console.IsOutputRedirected
                )
            | [] -> ()

        for d in diags do
            let sev =
                if d.Severity = "warning" then
                    Color.yellow c $"warning [{d.Code}]"
                elif d.Severity = "note" then
                    Color.bold c $"note [{d.Code}]"
                else
                    Color.red c $"error [{d.Code}]"

            // a message echoes source, paths, patterns [D:tty-diag-sanitize]
            Console.WriteLine(
                Color.bold c $"{quoteData d.File}:{d.Line}:{d.Col}" + $": {sev}: {d.Message}"
                |> Eval.sanitizeIfTty Console.IsOutputRedirected
            )

            // a pipe gets the one line a tool reads; a terminal gets what a
            // person needs next [D:check-rich]
            if not Console.IsOutputRedirected then
                let width =
                    try
                        if Console.WindowWidth > 0 then Console.WindowWidth else 80
                    with _ ->
                        80

                for l in richLines c width source d do
                    Console.WriteLine l

let directiveMisuse (rawLines: string list) : (int * string) option =
    directiveMisuses rawLines |> List.tryHead

let checkOnly (json: bool) (paths: string list) : int =
    dropModuleBodies <- true

    let results =
        paths
        |> List.map (fun path ->
            match readNamedScript path with
            | path, Error msg ->
                Console.Error.WriteLine $"weir: {msg}"
                2, (if json then Some [ unreadDiag path msg ] else None)
            | path, Ok rawLines ->
                // the stray directive lines report as run reports them, and the
                // rest of the file still checks with those lines blanked (line
                // numbers kept) — never an expected-token dump at the `#`. An
                // init-marked file checks as the init it is [D:init-marker]; its
                // directives are analyzeLines' to judge
                let diags, stmts, _, _, _ = analyzeLines path rawLines
                let anyDirective = diags |> List.exists (fun d -> d.Code = "directive")

                if not json then
                    printDiags
                        false
                        (not (List.isEmpty stmts) || anyDirective)
                        (Some(path, Array.ofList rawLines))
                        diags

                (if diags |> List.exists (fun d -> d.Severity = "error") then
                     1
                 else
                     0),
                Some diags)

    // one array for every script named [D:check-json-unread]
    if json then
        printDiags true true None (results |> List.collect (snd >> Option.defaultValue []))

    results |> List.map fst |> List.max
