module Weir.Main

open System
open Weir.Ast
open Weir.Types

// -e takes a program: newlines are statement boundaries exactly as in
// a file (assemble handles blocks and comment stripping), and a lone
// declaration is still refused with its kind's teaching — the property
// is "-e evaluates something and shows you the result", a deliberate
// divergence from python -c and friends [D:e-programs]. Strict like
// files: bare module members live in the REPL session only.
let private evalOnce (raw: bool) (input: string) : int =
    let typeEnv, valueEnv =
        Prelude.extend Builtins.typeEnvStrict Builtins.valueEnv.Value

    let valueEnv = Eval.splitBase valueEnv

    // `Debug.break ()` in a -e program reaches the prompt — or its skip
    // note — as it does in a file [D:debug-aids] [D:debug-break-terminals]
    let hooks = Session.RunHooks()
    use _hooks = Session.withRunHooks hooks
    use _breaks = Check.capturingBreaks ()

    hooks.OnBreak <-
        Action<int64, obj>(fun scope venv ->
            match Check.settledBreakScope scope with
            | Some tenv -> Script.breakPrompt "-e" tenv (venv :?> Eval.Env)
            | None -> ())

    let printHint (line: string) =
        Diagnose.hint
            (fun n -> Map.containsKey n typeEnv.Values || Map.containsKey n typeEnv.Modules)
            Builtins.commandCallable.Contains
            Extern.exists
            line
        |> Option.iter (fun h -> Console.Error.WriteLine $"hint: {h}")

    let normalized = (input: string).Replace("\r\n", "\n")
    let srcLines = normalized.Split('\n') |> Array.toList

    // blank or comment-only input has no statement to point at — say so,
    // never a bare caret under nothing
    if srcLines |> List.forall (fun l -> (Assemble.stripComment l).Trim() = "") then
        Console.Error.WriteLine "weir -e: nothing to evaluate — give it an expression: weir -e '1 + 2'"
        2
    elif srcLines |> List.exists (fun l -> l.StartsWith "#") then
        // a directive is a prompt (or script-head) thing: named, never an
        // expected-token dump [D:directive-diagnostic]
        let word =
            (srcLines |> List.find (fun l -> l.StartsWith "#"))
                .Split([| ' '; '\t' |], StringSplitOptions.RemoveEmptyEntries)
                .[0]

        Console.Error.WriteLine
            $"weir -e: {word} is a directive — -e evaluates weir code and takes none (the REPL's directives work at the weir prompt)"

        1
    else
        let assembled =
            if normalized.Contains '\n' then
                Assemble.assemble (srcLines |> List.mapi (fun i l -> i + 1, l))
            else
                // the single-line spelling keeps its exact path (stripComment
                // up front [D:trailing-comments]); multi-line strips inside
                // assembly, as files do
                Ok [ Assemble.singleLine (Assemble.stripComment input) ]

        let srcLine (n: int) =
            srcLines |> List.tryItem (n - 1) |> Option.defaultValue ""

        let showDiag (d: Statements.StmtDiag) =
            let line = srcLine d.PhysLine

            (if d.Parse then
                 Console.Error.WriteLine line

                 Console.Error.WriteLine(
                     Types.Color.red Types.Color.onStderr.Value (String(' ', max 0 (d.PhysCol - 1)) + "^")
                 )

                 Console.Error.WriteLine d.Message
             else
                 match d.Span with
                 | Some _ ->
                     Console.Error.WriteLine line

                     let width =
                         match d.PhysEnd with
                         | Some(el, ec) when el = d.PhysLine -> max 1 (ec - d.PhysCol)
                         | _ -> 1

                     Console.Error.WriteLine(
                         Types.Color.red
                             Types.Color.onStderr.Value
                             (String(' ', max 0 (d.PhysCol - 1)) + String('^', width))
                     )

                     Console.Error.WriteLine $"type error: {d.Message}"
                 | None ->
                     match d.File with
                     // an import's module error, at the module's own site
                     // [D:repl-import]
                     | Some mf -> Console.Error.WriteLine $"{quoteData mf}:{d.PhysLine}:{d.PhysCol}: error: {d.Message}"
                     | None -> Console.Error.WriteLine d.Message)

            printHint line

        match assembled with
        | Error msg ->
            // the named line under a caret at its indentation
            // [D:assembly-col], as a parse error shows its line
            match Assemble.assemblyErrorAt (srcLines |> List.mapi (fun i l -> i + 1, l)) msg with
            | Some(l, c, _) ->
                Console.Error.WriteLine(srcLine l)
                Console.Error.WriteLine(Types.Color.red Types.Color.onStderr.Value (String(' ', c - 1) + "^"))
            | None -> ()

            Console.Error.WriteLine msg
            1
        | Ok lls ->
            let rec checkAll tenv acc rest =
                match rest with
                | [] -> Ok(List.rev acc)
                | (ll: Assemble.LogicalLine) :: tail ->
                    match
                        Statements.checkStatement
                            false
                            None
                            Statements.resolver
                            ModuleLoader.sessionImportLoader
                            tenv
                            ll
                    with
                    | Error d -> Error d
                    | Ok chk -> checkAll chk.Env ((ll, chk) :: acc) tail

            match checkAll typeEnv [] lls with
            | Error d ->
                showDiag d
                1
            | Ok checked' ->
                // reading (b) [D:e-programs]: every statement may declare,
                // but the program must end in an expression — each kind
                // keeps its own specific refusal message
                let lastKindError =
                    checked'
                    |> List.tryLast
                    |> Option.bind (fun (_, chk) ->
                        match chk.Kind with
                        | Statements.KType _ -> Some "-e takes an expression, not a declaration"
                        | Statements.KLet _ -> Some "-e takes an expression, not a let statement"
                        | Statements.KLetPat _ -> Some "-e evaluates one expression; use 'let (x, y) = ... in ...'"
                        | Statements.KModule _ -> Some "-e takes an expression, not a module declaration"
                        | Statements.KImport _ -> Some "-e takes an expression, not an import — follow it with one"
                        | Statements.KExpr _
                        | Statements.KCmd _ -> None)

                // -r is `print` of the result [D:e-raw]: only what print
                // writes as it is, decided before anything runs
                let lastKindError =
                    lastKindError
                    |> Option.orElseWith (fun () ->
                        match checked' |> List.tryLast with
                        | Some(_, chk) when raw ->
                            match chk.Kind with
                            | Statements.KExpr {
                                                   Ty = Types.TStr | Types.TInt | Types.TFloat | Types.TBool | Types.TUuid | Types.TUnit | Types.TSeq Types.TStr
                                               }
                            | Statements.KCmd _ -> None
                            | Statements.KExpr te ->
                                Some
                                    $"weir -r prints a string, a number, a bool or a Uuid, or a seq of strings one per line, as they are; this result is {formatEchoTy te.Ty} — end with `|> show` for its text or `|> to json` for data"
                            | _ -> None
                        | _ -> None)

                match lastKindError with
                | Some m ->
                    Console.Error.WriteLine m
                    1
                | None ->
                    for _, chk in checked' do
                        for wl, wc, code, wm in chk.Warnings do
                            if List.length lls > 1 then
                                Console.Error.WriteLine $"{wl}:{wc}: warning [{code}]: {wm}"
                            else
                                Console.Error.WriteLine $"warning [{code}]: {wm}"

                    let lastIdx = List.length checked' - 1

                    let rec execAll (venv: Eval.Env) idx rest =
                        match rest with
                        | [] -> 0
                        | (_, (chk: Statements.CheckedStatement)) :: tail ->
                            try
                                match Script.bindStatement venv chk.Kind with
                                | Script.Binds(bound, _) -> execAll bound (idx + 1) tail
                                | Script.Declares ->
                                    // unreachable: gated above / by the
                                    // sig-context refusal [D:module-signatures]
                                    execAll venv (idx + 1) tail
                                | Script.Runs(te, command) when idx < lastIdx ->
                                    // mid-program statements behave as in a file:
                                    // commands stream, expression values discard
                                    (if command then
                                         Statements.printResult (Eval.eval venv te)
                                     else
                                         Eval.eval venv te |> ignore)

                                    execAll venv (idx + 1) tail
                                | Script.Runs(te, _) ->
                                    // the last statement is the result — the -e echo
                                    let v = Eval.eval venv te

                                    if raw then
                                        match Eval.lookupValue "print" valueEnv with
                                        | Some(Eval.VBuiltin print) -> print v |> ignore
                                        | _ -> ()
                                    elif v <> Eval.VUnit then
                                        // the -e echo applies the same
                                        // binary refusal as the REPL's
                                        // [D:binary-echo], so every echo
                                        // path shares it
                                        let v = Eval.echoPrep v

                                        // the -e echo shares the REPL echo's var
                                        // normalization (formatEchoTy) — the one
                                        // consumer beside the REPL meta lines
                                        // [D:repl-fn-echo]
                                        if not Console.IsOutputRedirected && Eval.echoBinary Eval.echoPipedCap v then
                                            Console.WriteLine
                                                $": {formatEchoTy te.Ty} (binary output — the echo refuses a terminal; redirect to a file, or print deliberately)"
                                        else
                                            // a named function short of arguments
                                            // echoes what it lacks [D:partial-echo]
                                            let names (head: string) =
                                                Statements.builtinParamNames chk.Env head
                                                |> Option.orElseWith (fun () ->
                                                    Eval.lookupValue head venv
                                                    |> Option.map (fun f -> head, Eval.closureParamNames f))

                                            match Statements.partialApp names te with
                                            | Some p ->
                                                Statements.partialEchoLines plainSigStyle p
                                                |> List.iter Console.WriteLine
                                            | None ->

                                                // the REPL echo's renderer [D:echo-one-renderer]
                                                let struct (rendered, tail') =
                                                    Eval.echoShown Console.IsOutputRedirected Eval.echoPipedCap v

                                                Console.WriteLine $"{rendered} : {formatEchoTy te.Ty}{tail'}"

                                    0
                            with
                            | Eval.ExitRequest code -> code
                            | ex ->
                                // a command death the signal owns ends
                                // silently [D:settle-pending]
                                match Proc.fatalTeardown ex with
                                | Some code -> code
                                | None ->
                                    Console.Error.WriteLine(
                                        Types.Color.red Types.Color.onStderr.Value "error"
                                        + $": {Eval.sanitizeIfTty Console.IsErrorRedirected ex.Message}"
                                    )

                                    1

                    execAll valueEnv 0 checked'

// `weir lock verify`/`restore`/`add`/`schema types` lines carry lock.json fields
// and tool text — messages, so CR, LF and escapes show visibly, piped too
// [D:lock-print-sanitize]: one line out per line made
let private lockText (s: string) : string = Types.quoteData s

// the lock is committed: an add drops the URL's userinfo from it and
// says so [D:lock-no-userinfo]
let private userinfoNote (url: string) : unit =
    if Http.stripUserinfo url <> url then
        Console.Error.WriteLine
            "weir: note: the URL's credentials are not written to .weir/lock.json (it is committed) — `weir lock restore` fetches without them"

let private weirDirOrLocal () : string =
    Contracts.findWeirDir "."
    // computed, not created [D:add-validates]: a failed add must
    // leave the tree byte-identical, including no empty .weir/
    |> Result.defaultWith (fun _ -> IO.Path.GetFullPath ".weir")

// a script (or -e) tears down on its main thread: signals and a closed
// stdout end it with their own code [D:signal-main-unwind] [D:stdout-epipe]
let private runOnMain (run: unit -> int) : int =
    // an inherited SIG_IGN on SIGINT without a tty is reset at start, so a
    // detached poller that never spawns dies by a `kill -INT` too
    // [D:signal-teardown]
    Session.resetDetachedSigint.Force()
    Session.registerMainThread ()
    Session.armStdout ()
    // the mode a hard exit puts back [D:hard-exit]
    Session.saveTerminal ()
    run () |> Session.exitCodeOr

// an update names what moved; the import line is the add's own
// the scratch a fetched file is checked in before it lands
// [D:add-validates] must exist: None when it does, else the refusal
let private scratchRefusal () : string option =
    try
        IO.Directory.Delete(IO.Directory.CreateTempSubdirectory("weir-probe-").FullName)
        None
    with ex ->
        let var = if OperatingSystem.IsWindows() then "TMP" else "TMPDIR"

        Some
            $"the temporary directory {quoteData (IO.Path.GetTempPath())} cannot be used ({ex.Message}) — the file is checked there before it is written; point {var} at a writable directory"

let mutable private updating = false

// `weir module add` [D:add-module]: resolve, fetch, validate, vendor.
// A successful add records what was asked for [D:cli-groups]
let private moduleAddCore (spec: string) (flags: string list) : int =
    let asName, entryPath =
        match flags with
        | [ "--as"; n ] -> Some n, None
        | [ "--as"; n; "--path"; p ]
        | [ "--path"; p; "--as"; n ] -> Some n, Some p
        | [ "--path"; p ] -> None, Some p
        | _ -> None, None

    // the library's short spelling [D:lib-short-name] resolves through
    // its own ref pick [D:lib-module-tags]; everything after the
    // resolve sees the shorthand's result, as if typed
    let lib, name, libError =
        match Contracts.libSpec spec with
        | Error e -> None, "", Some e
        | Ok None -> None, (asName |> Option.defaultValue ""), None
        | Ok(Some l) -> Some l, (asName |> Option.defaultValue l.Name), None

    let weirDir = weirDirOrLocal ()

    // R5: the alias namespace — a builtin module's name is reserved,
    // and the name must be able to derive an import alias. The
    // plain-name rule is Contracts.plainName [D:lockfile-confinement]
    // — the one spelling every `--as` kind shares
    let nameOk = Contracts.plainName name

    let derivedAlias =
        if name.Length > 0 then
            string (System.Char.ToUpper name[0]) + name.Substring 1
        else
            name

    // what was typed cannot be a module to add: the caller's usage error
    // [D:cli-values-usage]. An update replays the lock's record, which
    // nobody typed
    let asTyped = if updating then 1 else 2

    let specRefusal =
        if lib.IsSome then
            entryPath |> Option.bind (fun _ -> Contracts.moduleSpecRefusal spec entryPath)
        else
            Contracts.moduleSpecRefusal spec entryPath

    if libError.IsSome then
        Console.Error.WriteLine $"weir module add: {lockText (Option.get libError)}"
        asTyped
    elif not nameOk then
        Console.Error.WriteLine
            $"weir module add: '--as {quoteData name}' must be a plain name (a letter, then letters/digits/_) — it becomes the vendored file and the import alias"

        asTyped
    elif Map.containsKey derivedAlias Builtins.typeEnvStrict.Modules then
        Console.Error.WriteLine
            $"weir module add: '{name}' derives the alias '{derivedAlias}', a builtin module — pick another --as"

        asTyped
    elif specRefusal.IsSome then
        Console.Error.WriteLine $"weir module add: {lockText (Option.get specRefusal)}"
        asTyped
    elif (scratchRefusal ()).IsSome then
        Console.Error.WriteLine $"weir module add: {Option.get (scratchRefusal ())}"
        1
    else
        let shortSha (h: string) = h.Substring(0, 12) + "…"

        // one name vendored at two contents [D:vendored-identity]:
        // said here, where the second copy arrives
        let splitNote () =
            for file, paths in ModuleLoader.vendoredSplits weirDir do
                let listed = paths |> List.map quoteData |> String.concat ", "

                Console.Error.WriteLine
                    $"note: {quoteData file} is vendored {paths.Length} times with different content ({listed}) — each copy is its own module, so a value of one's types is not a value of the other's; re-add them from the same commit to share one"

        // the single-file form, unchanged [D:add-module]
        let addLeaf (url: string) (bytes: byte[]) =
            // validate before any .weir/ write [D:add-validates]:
            // a module that does not check must not land
            let scratch = IO.Directory.CreateTempSubdirectory("weir-add-").FullName
            let tmp = IO.Path.Combine(scratch, name + ".weir")

            let checked' =
                try
                    IO.File.WriteAllBytes(tmp, bytes)
                    ModuleLoader.checkVendoredModule tmp
                finally
                    try
                        IO.Directory.Delete(scratch, true)
                    with _ ->
                        ()

            match checked' with
            | Error e ->
                // the error names the source, not the temp
                // file validation ran against
                let e = e.Replace(tmp, quoteData (Http.redactUrl url))
                Console.Error.WriteLine $"weir module add: {lockText e}; nothing was written"
                1
            | Ok memberCount ->
                match Contracts.vendorFile weirDir "module" name ("modules/" + name + ".weir") url bytes with
                | Error e ->
                    Console.Error.WriteLine $"weir module add: {lockText e}"
                    1
                | Ok(hash, prior) ->
                    (match prior with
                     | Some old when old <> hash ->
                         // a re-add is the update path: the sha
                         // pair signals there is a diff to review
                         Console.WriteLine $"updated module {name}: {shortSha old} → {shortSha hash}"
                     | Some _ -> Console.WriteLine $"module {name}: unchanged ({shortSha hash})"
                     | None ->
                         Console.WriteLine
                             $"added module {name} ({shortSha hash}, {memberCount} member(s)) from {quoteData (Http.redactUrl url)}")

                    if not updating then

                        Console.WriteLine $"import it:  import \"weir:{name}\" as {derivedAlias}"

                    userinfoNote url
                    splitNote ()
                    0

        // the closure form [D:add-module-closure]: validated whole in
        // a scratch directory, then vendored under modules/<name>/
        let addClosure (src: Contracts.ResolvedModuleSource) (rawBase: string) (files: (string * byte[]) list) =
            let entryRepo = fst files.Head
            let ancestor = ModuleLoader.closureAncestor (files |> List.map fst)
            let rel (p: string) = p.Substring ancestor.Length
            let baseUrl = rawBase + ancestor
            let scratch = IO.Directory.CreateTempSubdirectory($"weir-add-{name}-").FullName

            let checked' =
                // a fetched path is confined before it is written anywhere
                // [D:lockfile-confinement]: a repo path is '/'-separated on
                // every host, so a backslash in one is refused too
                let write (p: string) (b: byte[]) : Result<unit, string> =
                    if (rel p).Contains '\\' then
                        Error $"'{quoteData (rel p)}' holds a backslash — a module's file path is '/'-separated"
                    else
                        Contracts.confineUnder scratch (rel p)
                        |> Result.map (fun dest ->
                            IO.Directory.CreateDirectory(IO.Path.GetDirectoryName dest) |> ignore
                            IO.File.WriteAllBytes(dest, b))

                try
                    match
                        files
                        |> List.fold
                            (fun acc (p, b) -> acc |> Result.bind (fun () -> write p b))
                            (Ok(): Result<unit, string>)
                    with
                    | Error e -> Error e
                    | Ok() -> ModuleLoader.checkVendoredClosure scratch (rel entryRepo)
                finally
                    try
                        IO.Directory.Delete(scratch, true)
                    with _ ->
                        ()

            match checked' with
            | Error e ->
                // the error names the source files, not the scratch copy
                let e =
                    e.Replace(scratch + string IO.Path.DirectorySeparatorChar, Http.redactUrl baseUrl)

                Console.Error.WriteLine $"weir module add: {lockText e}; nothing was written"
                1
            | Ok memberCount ->
                let relFiles = files |> List.map (fun (p, b) -> rel p, b)

                match Contracts.vendorClosure weirDir name baseUrl src.Sha (rel entryRepo) relFiles with
                | Error e ->
                    Console.Error.WriteLine $"weir module add: {lockText e}"
                    1
                | Ok(hash, prior, changes) ->
                    let n = List.length files

                    (match prior with
                     | Some old when old = hash ->
                         Console.WriteLine $"module {name}: unchanged ({n} files, {shortSha hash})"
                     | Some _ ->
                         // the R4 update path, per file: the sha pairs
                         // say where the diff to review is
                         Console.WriteLine $"updated module {name}: {n} files, {memberCount} member(s)"

                         for p, o, nw in changes do
                             match o, nw with
                             | Some a, Some b when a <> b ->
                                 Console.WriteLine $"  {quoteData p}: {shortSha a} → {shortSha b}"
                             | None, Some b -> Console.WriteLine $"  {quoteData p}: added ({shortSha b})"
                             | Some _, None -> Console.WriteLine $"  {quoteData p}: removed"
                             | _ -> ()
                     | None ->
                         Console.WriteLine
                             $"added module {name} ({n} files, {memberCount} member(s)) from {quoteData (Http.redactUrl baseUrl)}")

                    if not updating then

                        Console.WriteLine $"import it:  import \"weir:{name}\" as {derivedAlias}"

                    userinfoNote src.Url
                    splitNote ()
                    0

        let fetchFail (src: Contracts.ResolvedModuleSource) (e: string) =
            let e =
                match src.Host with
                | Some h -> Contracts.hintPrivate h e
                | None -> e

            Console.Error.WriteLine $"weir module add: {lockText e}; nothing was written"
            1

        let resolved =
            match lib with
            | Some l ->
                Contracts.resolveLibSpec l entryPath
                |> Result.map (fun (src, picked) ->
                    // a bare add says which tag it picked — the lock
                    // holds the raw URL only [D:lib-module-tags]
                    if l.Tag.IsNone && not updating then
                        Console.WriteLine $"{l.Name}: latest is {picked}"

                    src)
            | None -> Contracts.resolveModuleSpec spec entryPath

        (match resolved with
         | Error e ->
             Console.Error.WriteLine $"weir module add: {lockText e}"
             1
         | Ok({ Root = None } as src) ->
             match Contracts.fetchBytesWith src.FetchHeaders src.Url with
             | Error e -> fetchFail src e
             | Ok(bytes, _) ->
                 match ModuleLoader.importsOfSource bytes with
                 | (l, _, p) :: _ ->
                     // one raw URL has no repo root to fetch an import from
                     Console.Error.WriteLine
                         $"weir module add: {quoteData (Http.redactUrl src.Url)} imports '{quoteData p}' (line {l}), and a single raw URL has no repo root to fetch it from — name the root and the entry: weir module add <root url> --path <file> --as {name}, or vendor it as <host>/<org>/<repo>//<file>@<ref>; nothing was written"

                     1
                 | [] -> addLeaf src.Url bytes
         | Ok({ Root = Some(rawBase, entry) } as src) ->
             // a file of the closure is fetched under the root it was named
             // from, as restore fetches it [D:closure-url-under]
             let fetch (p: string) =
                 if Contracts.urlUnder rawBase (rawBase + p) then
                     Contracts.fetchBytesWith src.FetchHeaders (rawBase + p) |> Result.map fst
                 else
                     Error
                         $"'{quoteData p}' is not a file under {quoteData (Http.redactUrl rawBase)} — a vendored module reaches only files inside its repo, and an encoded '..' (%%2e%%2e) or a backslash in a path is read as leaving it"

             match ModuleLoader.walkVendorClosure fetch entry with
             | Error e -> fetchFail src e
             | Ok [ (p, bytes) ] -> addLeaf (rawBase + p) bytes
             | Ok files -> addClosure src rawBase files)

let private moduleAdd (spec: string) (flags: string list) : int =
    let rc = moduleAddCore spec flags

    if rc = 0 then
        let asName, path =
            match flags with
            | [ "--as"; n ] -> Some n, None
            | [ "--as"; n; "--path"; p ]
            | [ "--path"; p; "--as"; n ] -> Some n, Some p
            | [ "--path"; p ] -> None, Some p
            | _ -> None, None

        let name =
            match asName, Contracts.libSpec spec with
            | Some n, _ -> Some n
            | None, Ok(Some l) -> Some l.Name
            | _ -> None

        let source =
            match path with
            | Some p -> spec + " --path " + p
            | None -> spec

        name
        |> Option.iter (fun n -> Contracts.recordSource (weirDirOrLocal ()) "module" n source)

    rc

// the lock's entries of one kind, or of every kind [D:cli-groups]
let private listEntries (kind: string option) : int =
    match Contracts.findWeirDir "." |> Result.bind Contracts.readLock with
    | Error e ->
        Console.Error.WriteLine $"weir: {lockText e}"
        1
    | Ok entries ->
        match Contracts.listRows kind entries with
        | [] ->
            Console.WriteLine(
                match kind with
                | Some k -> $"no {k} in the lock"
                | None -> "the lock is empty"
            )
        | rows -> rows |> List.iter (fun r -> Console.WriteLine(lockText r))

        0

// the entries of a kind an update or a check is asked about: every one,
// or the named ones — an unknown name refuses before anything moves
let private entriesNamed (kind: string) (names: string list) : Result<string * Contracts.LockEntry list, string> =
    Contracts.findWeirDir "."
    |> Result.bind (fun weirDir ->
        Contracts.readLock weirDir
        |> Result.bind (fun entries ->
            let ofKind = entries |> List.filter (fun e -> e.Kind = kind)
            let have = ofKind |> List.map (fun e -> e.Name)

            match names |> List.tryFind (fun n -> not (List.contains n have)) with
            | Some n -> Error $"no {kind} '{quoteData n}' in the lock{didYouMean n have}"
            | None when names.IsEmpty -> Ok(weirDir, ofKind)
            | None -> Ok(weirDir, ofKind |> List.filter (fun e -> List.contains e.Name names))))

// a recorded source back as `module add`'s spec and flags
let private addArgs (e: Contracts.LockEntry) (source: string) : string * string list =
    match source.IndexOf " --path " with
    | -1 -> source, [ "--as"; e.Name ]
    | i -> source.Substring(0, i), [ "--as"; e.Name; "--path"; source.Substring(i + 8) ]

let private moduleUpdate (asked: string list) : int =
    // `name@ref` moves one entry to a commit, a tag or a branch
    // [D:vendored-stale]; a bare name follows what it was added as
    let refs =
        asked
        |> List.choose (fun a ->
            match a.IndexOf '@' with
            | -1 -> None
            | i -> Some(a.Substring(0, i), a.Substring(i + 1)))
        |> Map.ofList

    let names =
        asked
        |> List.map (fun a ->
            match a.IndexOf '@' with
            | -1 -> a
            | i -> a.Substring(0, i))

    // the recorded spec with its ref replaced: `…//file@old` and a library
    // name take one; a raw URL names its commit in its path and takes none
    let repinned (spec: string) (ref: string) : string option =
        if Http.schemed spec then
            None
        else
            match spec.LastIndexOf '@' with
            | -1 -> Some $"{spec}@{ref}"
            | i -> Some(spec.Substring(0, i) + "@" + ref)

    match entriesNamed "module" names with
    | Error e ->
        Console.Error.WriteLine $"weir module update: {lockText e}"
        1
    | Ok(_, []) ->
        Console.WriteLine "no module in the lock"
        0
    | Ok(_, entries) ->
        updating <- true

        entries
        |> List.fold
            (fun rc e ->
                match Contracts.sourceOf e with
                | None ->
                    Console.Error.WriteLine
                        $"module {lockText e.Name}: the lock does not record what it was added as — add it once more (weir module add …) and update follows it from then on"

                    1
                | Some source when
                    refs.ContainsKey e.Name
                    && (repinned (fst (addArgs e source)) refs[e.Name]).IsNone
                    ->
                    Console.Error.WriteLine
                        $"module {lockText e.Name}: it was added from a raw URL, which names its commit in its own path — add it again from the URL at {lockText refs[e.Name]}"

                    1
                | Some source ->
                    let spec, flags = addArgs e source

                    let spec =
                        match Map.tryFind e.Name refs with
                        | Some ref -> (repinned spec ref).Value
                        | None -> spec

                    let one = moduleAdd spec flags

                    // a pinned library module says when a newer release exists
                    (match Contracts.libSpec spec with
                     | Ok(Some({ Tag = Some t } as l)) when t.StartsWith "v" ->
                         match Contracts.resolveLibSpec { l with Tag = None } None with
                         | Ok(_, latest) when latest <> $"{l.Name}/{t}" ->
                             let v = latest.Substring(latest.IndexOf '/' + 1)
                             let moved = Contracts.shellWord $"{l.Name}@{v}"

                             Console.WriteLine
                                 $"module {lockText e.Name}: pinned at {lockText t}; the latest is {lockText v} — weir module add {lockText moved} moves it"
                         | _ -> ()
                     | _ -> ())

                    max rc one)
            0

// what an update would move, changing nothing: exit 1 when anything would
let private moduleUpdateCheck (names: string list) : int =
    match entriesNamed "module" names with
    | Error e ->
        Console.Error.WriteLine $"weir module update: {lockText e}"
        2
    | Ok(_, entries) ->
        entries
        |> List.fold
            (fun rc e ->
                match Contracts.sourceOf e with
                | None ->
                    Console.WriteLine $"module {lockText e.Name}: no recorded source"
                    rc
                | Some source ->
                    let spec, flags = addArgs e source

                    let path =
                        match flags with
                        | [ _; _; "--path"; p ] -> Some p
                        | _ -> None

                    let resolved =
                        match Contracts.libSpec spec with
                        | Ok(Some l) -> Contracts.resolveLibSpec l path |> Result.map fst
                        | Ok None -> Contracts.resolveModuleSpec spec path
                        | Error err -> Error err

                    let standing = Contracts.standingOf e

                    match resolved with
                    | Error err ->
                        Console.Error.WriteLine $"module {lockText e.Name}: {lockText err}"
                        max rc 2
                    | Ok { Sha = Some sha } when not (sha.StartsWith standing) ->
                        Console.WriteLine
                            $"module {lockText e.Name}: {standing} → {sha.Substring(0, 7)}  ({lockText (Contracts.shownSource source)})"

                        max rc 1
                    | Ok _ ->
                        Console.WriteLine $"module {lockText e.Name}: up to date ({standing})"
                        rc)
            0

let private schemaUpdate (names: string list) : int =
    match entriesNamed "schema" names with
    | Error e ->
        Console.Error.WriteLine $"weir schema update: {lockText e}"
        1
    | Ok(_, []) ->
        Console.WriteLine "no schema in the lock"
        0
    | Ok(weirDir, entries) ->
        entries
        |> List.fold
            (fun rc e ->
                match Contracts.addFetched weirDir "schema" e.Name e.Url with
                | Ok line ->
                    Console.WriteLine line
                    rc
                | Error err ->
                    Console.Error.WriteLine $"weir schema update: {lockText err}"
                    1)
            0

let private sigUpdate (names: string list) : int =
    match entriesNamed "sig" names with
    | Error e ->
        Console.Error.WriteLine $"weir sig update: {lockText e}"
        1
    | Ok(_, []) ->
        Console.WriteLine "no sig in the lock"
        0
    | Ok(weirDir, entries) ->
        entries
        |> List.fold
            (fun rc e ->
                // generation runs the tool it is handed, and a name the lock
                // supplies is not the user's to vouch for
                // [D:verify-probe-path-only]
                if e.Name.IndexOfAny [| '/'; '\\' |] >= 0 then
                    Console.Error.WriteLine
                        $"weir sig update: sig {lockText e.Name} not generated again — update runs no file a lock names by path; add it yourself: weir sig add {Contracts.shellWord e.Name}"

                    1
                else
                    match SigGen.generateTo None weirDir e.Name with
                    | Ok line ->
                        Console.WriteLine(lockText line)
                        rc
                    | Error err ->
                        Console.Error.WriteLine $"weir sig update: {lockText err}"
                        1)
            0

// the library's modules, or one module's releases [D:cli-groups]
let private moduleAvailable (name: string option) : int =
    match Contracts.libCatalogue () with
    | Error e ->
        Console.Error.WriteLine $"weir module available: {lockText e}"
        1
    | Ok catalogue ->
        match name with
        | Some n ->
            (match catalogue |> List.tryFind (fun (m, _) -> m = n) with
             | None ->
                 Console.Error.WriteLine
                     $"weir module available: the library has no module '{quoteData n}'{didYouMean n (catalogue |> List.map fst)}"

                 1
             | Some(_, versions) ->
                 for v, sha in versions do
                     let _, weir = Contracts.libModuleHead n sha
                     Console.WriteLine(lockText (if weir = "" then v else $"{v}  weir ≥ {weir}"))

                 0)
        | None ->
            let rows =
                catalogue
                |> List.map (fun (m, versions) ->
                    let v, sha = versions.Head
                    let doc, weir = Contracts.libModuleHead m sha
                    [ m; v; (if weir = "" then "" else $"weir ≥ {weir}"); doc ])

            let width i =
                rows |> List.fold (fun w (r: string list) -> max w r[i].Length) 0

            for r in rows do
                Console.WriteLine(
                    lockText (
                        $"{r[0].PadRight(width 0)}  {r[1].PadRight(width 1)}  {r[2].PadRight(width 2)}  {r[3]}"
                            .TrimEnd()
                    )
                )

            0

[<EntryPoint>]
let main argv =

    // a closed stdin, stdout or stderr is /dev/null: nothing weir opens
    // lands on fd 0-2 — first, before any console stream exists
    // [D:console-write]
    Session.nullClosedStdio ()

    // captured output is data: LF on every platform [D:lf-output] —
    // the dual of the content-bytes input ruling (a line ending is
    // not data). A tty is display and keeps the platform newline:
    // Windows raw-mode rendering needs CRLF, and bytes only matter
    // where they persist.
    if Console.IsOutputRedirected then
        Console.Out.NewLine <- "\n"

    if Console.IsErrorRedirected then
        Console.Error.NewLine <- "\n"
        // stderr is weir's diagnostic channel: a write it refuses (a full
        // disk, a closed pipe) is dropped, never a raise [D:console-write]
        Console.SetError(new Types.HangupWriter(Console.Error))
    else
        // one choke point for every stderr diagnostic [D:tty-diag-sanitize];
        // a hung-up terminal's EIO never aborts weir [D:console-hangup]
        let err = new Types.HangupWriter(Console.Error)
        Types.Waiting.control <- err
        Console.SetError(new Eval.TtyErrWriter(err))

    if not Console.IsOutputRedirected then
        Console.SetOut(new Types.HangupWriter(Console.Out))

    // WEIR_LOG validates once, before anything runs — an invalid level
    // is a loud startup error, never a silent fallback [D:log-module]
    match Builtins.initLogLevel () with
    | Error msg ->
        Console.Error.WriteLine $"weir: {msg}"
        exit 2
    | Ok() -> ()

    // top-level CLI guard [D:cli-exception-guard]: check/run/fmt/-e
    // run the front end, and a residual exception there (a parser edge
    // the located teachings miss) would otherwise abort with a raw
    // stack trace and exit 134; this guard covers that whole class.
    // Mirrors the LSP's per-document guard: turn it into a located
    // lint diagnostic with a non-zero exit. `exit`/`fail` never reach
    // here (Environment.Exit terminates; ExitRequest is caught inside
    // run/-e), and it is re-raised in case.
    let usage =
        "usage: weir                                    the REPL\n"
        + "       weir <script> [args...]                 run a script\n"
        + "       weir --xtrace <script> [args...]        run it, each command shown on stderr\n"
        + "       weir -e <program>                       evaluate a program; the result is its last expression\n"
        + "       weir -r <program>                       the same, the result as print writes it: a string or a number bare, a seq of strings one per line\n"
        + "\n"
        + "       weir check [--json] <script>...         diagnostics only (no evaluation)\n"
        + "       weir check --can [--strict] [--json] <script>  the static capability report\n"
        + "       weir fmt [--check] <script>...          canonical formatter\n"
        + "       weir test [paths...]                    run the *.test.weir files, one process each\n"
        + "       weir doc [<name>]                       the docs for a module, member, type or form; alone, the modules and the forms\n"
        + "       weir doc --find <text>                  search names and summaries\n"
        + "       weir doc --json <name>                  one name's docs as JSON\n"
        + "       weir skill                              the agent skill file (SKILL.md) this build was made with\n"
        + "\n"
        + "       weir lsp                                language server (stdio)\n"
        + "       weir dap                                debug adapter (stdio), for an editor's debugger\n"
        + "\n"
        + "       weir module add <src>//<file>@<ref> --as <name>  vendor a remote module, lock it\n"
        + "       weir module add <url> [--path <file>] --as <name>  the raw-URL form (--path: the URL is the root)\n"
        + "       weir module add <name>[@<tag>] [--as <name>]    an official library module (github.com/weir-shell/lib); no tag = latest\n"
        + "       weir module list | available [<name>] | update [<name>...] | remove <name>\n"
        + "       weir sig add [--global] <tool>          generate a command signature from the installed binary\n"
        + "       weir sig list | update [<tool>...] | remove <tool>\n"
        + "       weir schema add <url> --as <name>       fetch an external contract, lock it\n"
        + "       weir schema types <name>                generate weir types from a locked schema\n"
        + "       weir schema list | update [<name>...] | remove <name>\n"
        + "       weir lock list                          everything vendored, and what each was added as\n"
        + "       weir lock restore [--allow-private]     re-create vendored files from the lock\n"
        + "       weir lock verify [--probe-paths]        vendored files vs the lock\n"
        + "\n"
        + "       weir --version                          the build stamp"

    let commands = [
        "check"
        "fmt"
        "test"
        "doc"
        "skill"
        "lsp"
        "dap"
        "module"
        "sig"
        "schema"
        "lock"
    ]

    // a command's whole usage: its forms, its flags, where it writes and
    // what it exits with — the one text `weir <command> --help` and the
    // command's own usage error both print
    let commandHelp: Map<string, string> =
        Map.ofList [
            "check",
            "usage: weir check [--json] <script>...\n"
            + "       weir check --can [--strict] [--json] <script>\n"
            + "       typechecks each script and resolves its commands; nothing runs. A script named - is standard input.\n"
            + "       --json     the diagnostics as one JSON array (file, line, col, endLine, endCol, severity, code, message, fix, related)\n"
            + "       --can      what the script can do: the files, commands, network and environment it reaches (one script)\n"
            + "       --strict   with --can: exit 1 when a site cannot be seen into (sh -c, a computed command)\n"
            + "       diagnostics go to stdout. A command that is not on PATH is a warning here; a run refuses to start without it.\n"
            + "       exit 0 no error (warnings allowed), 1 an error (and --strict's opaque sites), 2 a usage error or an unreadable file"
            "fmt",
            "usage: weir fmt [--check] <script>...\n"
            + "       rewrites each script in the canonical layout (4 spaces a block); a file with a type error still formats.\n"
            + "       weir fmt [--check] -   formats standard input to stdout, and writes no file\n"
            + "       --check    change nothing; say which files would change\n"
            + "       every message goes to stderr, a 'formatted <file>' notice included.\n"
            + "       exit 0 nothing to do or formatted, 1 --check found a file to reformat, 2 an unreadable file, 3 a file that does not parse"
            "doc",
            "usage: weir doc                    the modules, the forms and the keywords\n"
            + "       weir doc <name>             a module, a member (Seq.map), a type, a form (within, from json), an operator ('&&'), an attribute\n"
            + "       weir doc operators          the operators and their precedence\n"
            + "       weir doc <file.weir> [<member>]   a module of the project, or a vendored one (weir:name), and one member or type of it\n"
            + "       weir doc --find <text>      search every name and summary; a name that matches comes first\n"
            + "       weir doc --json <name>      one name as a JSON object (name, kind, signature, summary, example, pointer)\n"
            + "       the answer goes to stdout. exit 0 found, 1 no such name (stderr says what is close), 2 a usage error"
            "skill", "usage: weir skill — print the agent skill file (SKILL.md) this build was made with, to stdout"
            "dap",
            "usage: weir dap — the debug adapter, DAP over stdio. An editor's debugger starts it: see docs/editors.md"
            "lsp",
            "usage: weir lsp — the language server, JSON-RPC over stdio (conventional client argv like --stdio is tolerated).\nWire your editor to run this command: see docs/editors.md"
            "sig",
            "usage: weir sig add [--global] <tool>   generate a signature from the installed binary (--global: into the user dir, for the REPL's Tab everywhere)\n       weir sig list                      the signatures in the lock\n       weir sig update [<tool>...]        generate them again from the installed tools\n       weir sig remove <tool>             drop a signature and its lock entry"
            "module",
            "usage: weir module add <host>/<org>/<repo>//<file>@<ref> --as <name>   vendor a remote module, lock it\n       weir module add <raw url> --as <name>                           one file, fetched verbatim\n       weir module add <raw root url> --path <file> --as <name>        the entry <file> under the root, with its imports\n       weir module add <name>[@<tag>] [--as <name>]                    an official library module (github.com/weir-shell/lib); no tag = the latest release\n       (an explicit @ref is required on the shorthand)\n       weir module list                   the modules in the lock, and what each was added as\n       weir module available [<name>]     the library's modules, or one module's releases\n       weir module update [--allow-private] [--check] [<name>...]   move each to what it was added as: a branch's head, the latest release (--check: say what would move, exit 1 if anything would)\n       weir module update <name>@<ref>    move one to a commit, a tag or a branch\n       weir module remove <name>          drop a module, its files and its lock entry"
            "schema",
            "usage: weir schema add <url> --as <name>   fetch a JSON schema into .weir/schemas/, lock it\n       weir schema list                   the schemas in the lock\n       weir schema update [--allow-private] [<name>...]     fetch them again\n       weir schema remove <name>          drop a schema and its lock entry\n       weir schema types <name> [--as <TypeName>] [--out <path>|-]   generate weir types from a locked schema"
            "lock",
            "usage: weir lock list                    everything the lock holds\n       weir lock verify [--probe-paths]   vendored files against the lock: a file absent or modified is a finding, exit 1 (--probe-paths also runs a tool the lock names by path, for its version)\n       weir lock restore [--allow-private]   re-create vendored files from the lock, each verified against its hash (a non-public address only with the flag, or its host in WEIR_FETCH_PRIVATE)"
        ]

    let commandUsage (cmd: string) =
        commandHelp
        |> Map.tryFind cmd
        |> Option.defaultWith (fun () ->
            usage.Split '\n'
            |> Array.filter (fun l -> l.Contains $"weir {cmd} " || l.Contains $"weir {cmd}\t")
            |> Array.mapi (fun i l -> (if i = 0 then "usage: " else "       ") + l.Substring 7)
            |> String.concat "\n")

    // a usage error [D:usage-errors]: why, then the command's whole help
    // [D:usage-contracts], exit 2
    let usageError (cmd: string) (why: string) : int =
        Console.Error.WriteLine $"weir {cmd}: {why}\n{commandUsage cmd}"
        2

    // why a group's arguments fit none of its forms
    let groupWhy (verbs: string list) (flags: string list) (args: string list) : string =
        match args with
        | [] ->
            let listed = String.concat ", " verbs
            $"which subcommand? — {listed}"
        | verb :: _ when not (List.contains verb verbs) ->
            $"unknown subcommand '{quoteData verb}'{didYouMean verb verbs}"
        | verb :: rest ->
            match rest |> List.tryFind (fun a -> a.StartsWith "-" && not (List.contains a flags)) with
            | Some f -> $"unknown flag '{quoteData f}'{didYouMean f flags}"
            | None when rest.IsEmpty -> $"'{verb}' is missing an argument — its forms are below"
            | None -> $"these arguments fit no form of '{verb}' — its forms are below"

    // a word that is no file and reads as a command misspelt
    let misspeltCommand (word: string) =
        if
            word.IndexOfAny [| '/'; '\\'; '.' |] >= 0
            || IO.File.Exists word
            || IO.Directory.Exists word
        then
            None
        else
            commands
            |> List.tryFind (fun c ->
                let d = Types.editDistance word c

                d = 1
                || (d = 2
                    && (word.Length >= 5 || Seq.sort word |> Seq.toList = (Seq.sort c |> Seq.toList))))

    let dispatch () =
        match Array.toList argv with
        // `--raw` on -e is retired for -r [D:e-raw]
        | "-e" :: rest when List.contains "--raw" rest ->
            Console.Error.WriteLine "weir -e --raw is written weir -r: `weir -r '<program>'`"
            2
        | "--raw" :: _ ->
            Console.Error.WriteLine "weir -e --raw is written weir -r: `weir -r '<program>'`"
            2
        | [ "-e"; input ] -> runOnMain (fun () -> evalOnce false input)
        | [ "-r"; input ] -> runOnMain (fun () -> evalOnce true input)
        // asked for: stdout, exit 0; `weir test` prints its own
        | cmd :: rest when
            cmd <> "test"
            && List.contains cmd commands
            && rest |> List.exists (fun a -> a = "--help" || a = "-h")
            ->
            Console.WriteLine(commandUsage cmd)
            0
        // a signal's teardown of an evaluation ends the REPL by the signal
        // [D:die-by-signal]
        | [] -> Weir.Repl.run () |> Session.exitCodeOr
        // the reference dump [D:reference] — machine surface for the site's
        // generated pages; the e2e currency gate diffs it against the
        // committed site/src/data/reference.json
        // the skill an agent reads, as this build shipped it [D:skill-shipped]:
        // a path into the repo becomes the URL of that file at this
        // build's tag, so the text stands alone wherever it is copied
        | [ "skill" ] ->
            use stream =
                Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream "SKILL.md"

            use reader = new IO.StreamReader(stream, Text.Encoding.UTF8)

            let tag =
                match Weir.Version.current.Split '+' with
                | [| tag; _ |] when tag.StartsWith "v" -> tag
                | _ -> "main"

            let text =
                Text.RegularExpressions.Regex.Replace(
                    reader.ReadToEnd(),
                    @"(?<![\w/.])((?:docs|tests)/[A-Za-z0-9_./-]+\.md)",
                    $"https://github.com/weir-shell/weir/blob/{tag}/$1"
                )

            Console.Out.Write text
            0
        | [ "docs-json" ] ->
            // Write + "\n", never WriteLine: the trailing newline must be LF
            // on Windows too — the dump is diffed against a committed file
            Console.Out.Write(Weir.Repl.docsJson () + "\n")
            0
        // the headless doc render [D:help-find]: the exact `#help <name>`
        // text for the builtin surface — #find's fzf --preview runs it per
        // highlighted line. Read-only (no user code, no eval); deliberately
        // absent from the usage text (an internal seam, lightly documented
        // in docs/repl.md).
        // the docs without a session [D:weir-doc]: an answer on stdout
        // and 0, a miss on stderr and 1
        | "doc" :: rest ->
            let say (a: Weir.Repl.DocAnswer) =
                match a with
                | Weir.Repl.DocText t ->
                    // a module's doc is its author's text: at a terminal it
                    // is shown, never obeyed [D:diagnostic-data-bounded]
                    Console.WriteLine(Eval.sanitizeIfTty Console.IsOutputRedirected t)
                    0
                | Weir.Repl.DocMiss m ->
                    Console.Error.WriteLine m
                    1

            match rest with
            | [] -> say (Weir.Repl.docAnswer "")
            // a module of the project, or a vendored one, and a member of it
            | [ target ] when target.EndsWith ".weir" || target.StartsWith "weir:" ->
                say (Weir.Repl.docModule target None)
            | [ target; mem ] when
                (target.EndsWith ".weir" || target.StartsWith "weir:")
                && not (mem.StartsWith "-")
                ->
                say (Weir.Repl.docModule target (Some mem))
            // an operator may begin with a dash
            | [ name ] when Weir.Builtins.operatorDocs.ContainsKey name -> say (Weir.Repl.docAnswer name)
            | "--find" :: (_ :: _ as query) when query |> List.forall (fun q -> not (q.StartsWith "--")) ->
                say (Weir.Repl.docFind (String.concat " " query))
            | [ "--json"; target ]
            | [ target; "--json" ] when target.EndsWith ".weir" || target.StartsWith "weir:" ->
                Console.Error.WriteLine
                    $"weir doc: --json answers for the names weir has — a module file is shown as text: weir doc {quoteData target}"

                2
            // the flag before the name or after it, the name one word or several
            | args when
                (args |> List.filter ((=) "--json") |> List.length) = 1
                && (match args |> List.filter ((<>) "--json") with
                    | [] -> false
                    | names -> names |> List.forall (fun n -> not (n.StartsWith "-")))
                ->
                say (Weir.Repl.docJson (args |> List.filter ((<>) "--json") |> String.concat " "))
            // a form of two words unquoted: `weir doc from json`
            | names when names |> List.forall (fun n -> not (n.StartsWith "-")) ->
                say (Weir.Repl.docAnswer (String.concat " " names))
            | args ->
                let flags = [ "--find"; "--json" ]

                usageError
                    "doc"
                    (match args |> List.tryFind (fun a -> a.StartsWith "-" && not (List.contains a flags)) with
                     | Some f -> $"unknown flag '{quoteData f}'{didYouMean f flags}"
                     | None when List.contains "--find" args -> "--find takes the text to search for, and no other flag"
                     | None -> "--json takes one name")
        | [ "--repl-doc"; name ] ->
            Console.WriteLine(Weir.Repl.replDocText name)
            0
        // the Tab finder's preview [D:tab-finder], the same internal seam
        | [ "--repl-preview"; file; index ] ->
            Console.WriteLine(Weir.Repl.replPreviewText file index)
            0
        | [ "--version" ] ->
            // the build stamp [D:masking-mechanized] — <tag>+<hash>; the
            // harness gates read the hash (the part after the last '+') and
            // compare it against git HEAD. The same source the LSP
            // serverInfo.version reads, so the two cannot diverge.
            Console.WriteLine Weir.Version.current
            0
        // LSP clients conventionally append transport argv (languageclient
        // v10 adds --stdio/--clientProcessId to Executables) — tolerated
        // and ignored, stdio is the only transport anyway
        | "lsp" :: rest when
            rest
            |> List.forall (fun a -> a = "--stdio" || a = "--debug" || a.StartsWith "--clientProcessId")
            ->
            Lsp.run (List.contains "--debug" rest)
        | "lsp" :: rest ->
            let odd =
                rest
                |> List.find (fun a -> not (a = "--stdio" || a = "--debug" || a.StartsWith "--clientProcessId"))

            usageError "lsp" $"unknown argument '{quoteData odd}'"
        // check's flags in any order [D:can-report]: --can
        // implies the check; --strict (with --can) exits 1 on any opaque
        // site (CI's choice, not a default); --json for either report
        // the test runner [D:weir-test]: a file named `test` still runs
        // as `weir ./test`
        | "test" :: rest -> TestRunner.run rest
        | "check" :: rest ->
            // a flag is never read as a script's path; `-` alone is standard
            // input [D:stdin-script]
            let flags, paths = rest |> List.partition (fun a -> a.StartsWith "-" && a <> "-")
            let known = set [ "--json"; "--can"; "--strict" ]
            let usage = usageError "check"

            match flags |> List.tryFind (fun f -> not (known.Contains f)), paths with
            | Some f, _ -> usage $"unknown flag '{quoteData f}'{didYouMean f known}"
            | None, [] -> usage "which script? — give its path, or - for standard input"
            | None, _ when (paths |> List.filter ((=) "-") |> List.length) > 1 ->
                usage "standard input is one script — name - once"
            | None, _ ->
                let has f = List.contains f flags

                if has "--strict" && not (has "--can") then
                    usage "--strict applies to the capability report — add --can"
                elif has "--can" then
                    match paths with
                    | [ path ] -> Can.run (has "--json") (has "--strict") path
                    | _ ->
                        usage
                            $"""--can reports on one script at a time — got {paths |> String.concat " " |> quoteData}"""
                else
                    Analyze.checkOnly (has "--json") paths

        // fmt's one flag in either position — a flag is
        // never read as a script path, as check does
        | "fmt" :: rest ->
            let flags, paths = rest |> List.partition (fun a -> a.StartsWith "-" && a <> "-")
            let usage = usageError "fmt"

            match flags |> List.tryFind (fun f -> f <> "--check"), paths with
            | Some f, _ -> usage $"""unknown flag '{quoteData f}'{didYouMean f [ "--check" ]}"""
            | None, [] -> usage "which script? — give its path, or - for standard input"
            // standard input in, the formatted text out [D:stdin-script]
            | None, [ "-" ] -> Fmt.formatStdin (List.contains "--check" flags)
            | None, _ when List.contains "-" paths -> usage "standard input is formatted alone — name - by itself"
            | None, _ -> paths |> List.map (Fmt.formatFile (List.contains "--check" flags)) |> List.max
        // external contracts [D:contracts-spine]: `add <kind>` is
        // kind-aware (acquiring differs per kind); `restore`/`verify`
        // operate on the lockfile and are kind-agnostic by construction.
        // All resolve .weir/ from the CWD; check never does any of this.
        // A .weir that is someone else's is neither read nor written to,
        // and an add does not start a second one beside it [D:weir-dir-owner]
        | ("module" | "sig" | "schema" | "lock" as group) :: verb :: _ when
            verb <> "available" && (Contracts.foreignWeirDir ".").IsSome
            ->
            let why = Contracts.foreignWeirDir "." |> Option.defaultValue ""
            Console.Error.WriteLine $"weir {group} {quoteData verb}: {lockText why}"
            1
        | [ ("module" | "sig" | "schema" as kind); "list" ] -> listEntries (Some kind)
        | [ "lock"; "list" ] -> listEntries None
        | [ ("module" | "sig" | "schema" as kind); "remove"; name ] when not (name.StartsWith "-") ->
            (match
                Contracts.findWeirDir "."
                |> Result.bind (fun w -> Contracts.removeEntry w kind name)
             with
             | Ok line ->
                 Console.WriteLine(lockText line)
                 0
             | Error e ->
                 Console.Error.WriteLine $"weir {kind} remove: {lockText e}"
                 1)
        // what an update fetches is the lock's to name: a non-public
        // address only when asked, the flag right after the verb
        // [D:lock-fetch-public]
        | "module" :: "update" :: "--allow-private" :: "--check" :: names when
            names |> List.forall (fun n -> not (n.StartsWith "-"))
            ->
            Contracts.fromLock true (fun () -> moduleUpdateCheck names)
        | "module" :: "update" :: "--allow-private" :: names when names |> List.forall (fun n -> not (n.StartsWith "-")) ->
            Contracts.fromLock true (fun () -> moduleUpdate names)
        | "schema" :: "update" :: "--allow-private" :: names when names |> List.forall (fun n -> not (n.StartsWith "-")) ->
            Contracts.fromLock true (fun () -> schemaUpdate names)
        | "module" :: "update" :: "--check" :: names when names |> List.forall (fun n -> not (n.StartsWith "-")) ->
            Contracts.fromLock false (fun () -> moduleUpdateCheck names)
        | "module" :: "update" :: names when names |> List.forall (fun n -> not (n.StartsWith "-")) ->
            Contracts.fromLock false (fun () -> moduleUpdate names)
        | "schema" :: "update" :: names when names |> List.forall (fun n -> not (n.StartsWith "-")) ->
            Contracts.fromLock false (fun () -> schemaUpdate names)
        | "sig" :: "update" :: names when names |> List.forall (fun n -> not (n.StartsWith "-")) -> sigUpdate names
        | [ "module"; "available" ] -> moduleAvailable None
        | [ "module"; "available"; name ] when not (name.StartsWith "-") -> moduleAvailable (Some name)
        | [ "schema"; "add"; url; "--as"; name ] ->
            let weirDir = weirDirOrLocal ()

            // the vendor-name guard at the argv crossing [D:lockfile-confinement]
            // — the name becomes the vendored file, so a separator/`..`/absolute
            // `--as` must refuse before the fetch, writing nothing (F14). Hyphens
            // are fine (k8s-configmap); only path-escaping shapes refuse.
            if not (Contracts.vendorNameSafe name) then
                Console.Error.WriteLine
                    $"weir schema add: '--as {quoteData name}' must be a plain file name — no path separators, '..', or leading dot; it becomes the vendored file .weir/schemas/{quoteData name}.json"

                2
            elif (Http.urlUnsendable url).IsSome then
                // not a URL to fetch: said as addFetched says it, as the
                // usage error it is [D:cli-values-usage]
                Console.Error.WriteLine
                    $"weir schema add: schema add takes an http(s) URL; got '{quoteData (Http.redactUrl url)}'"

                2
            else
                (match Contracts.addFetched weirDir "schema" name url with
                 | Ok line ->
                     Console.WriteLine line
                     userinfoNote url
                     0
                 | Error e ->
                     Console.Error.WriteLine $"weir schema add: {lockText e}"
                     1)
        | [ "sig"; "add"; tool ]
        | [ "sig"; "add"; "--global"; tool ] when not (tool.StartsWith "-") ->
            let weirDir = weirDirOrLocal ()

            // --global: the user dir, no lock [D:sig-arg-complete]
            let globalDir =
                if Array.contains "--global" argv then
                    Some(Sigs.SigLookup.userDir ())
                else
                    None

            // a tool given by path is recorded, and probed, from the project
            // root [D:sig-root-relative]; a user-level signature has no root
            let rooted =
                match globalDir with
                | Some _ -> Ok(weirDir, tool)
                | None ->
                    Contracts.rootRelativeTool weirDir "." tool
                    |> Result.map (fun name ->
                        if name = tool then
                            weirDir, tool
                        else
                            let abs = IO.Path.GetFullPath weirDir
                            let root = IO.Path.GetDirectoryName abs
                            IO.Directory.SetCurrentDirectory root
                            Session.setCwd root
                            abs, name)

            (match
                rooted
                |> Result.bind (fun (weirDir, tool) -> SigGen.generateTo globalDir weirDir tool)
             with
             | Ok line ->
                 // the line quotes the tool's --version [D:sig-text-sanitize]
                 Console.WriteLine(lockText line)
                 0
             | Error e ->
                 Console.Error.WriteLine $"weir sig add: {lockText e}"
                 1)
        | "sig" :: rest -> usageError "sig" (groupWhy [ "add"; "list"; "update"; "remove" ] [ "--global" ] rest)
        | "module" :: "add" :: spec :: flags when
            (match flags with
             // a bare name derives --as [D:lib-short-name]; the long form
             // keeps requiring it (its path is not a name) and falls to usage
             | []
             | [ "--path"; _ ] -> Contracts.libSpec spec <> Ok None
             | [ "--as"; _ ]
             | [ "--as"; _; "--path"; _ ]
             | [ "--path"; _; "--as"; _ ] -> true
             | _ -> false)
            ->
            moduleAdd spec flags
        | "module" :: rest ->
            usageError
                "module"
                (groupWhy
                    [ "add"; "list"; "available"; "update"; "remove" ]
                    [ "--as"; "--path"; "--check"; "--allow-private" ]
                    rest)
        | "lock" :: "restore" :: ([] | [ "--allow-private" ] as flags) ->
            (match Contracts.findWeirDir "." with
             | Error e ->
                 Console.Error.WriteLine $"weir lock restore: {lockText e}"
                 1
             | Ok weirDir ->
                 match Contracts.fromLock (not flags.IsEmpty) (fun () -> Contracts.restore weirDir) with
                 | Ok lines ->
                     lines |> List.iter (fun l -> Console.WriteLine(lockText l))

                     0
                 | Error e ->
                     Console.Error.WriteLine $"weir lock restore: {lockText e}"
                     1)
        | "lock" :: "restore" :: rest ->
            usageError "lock" (groupWhy [ "restore" ] [ "--allow-private" ] ("restore" :: rest))
        | "lock" :: "verify" :: ([] | [ "--probe-paths" ] as flags) ->
            (match Contracts.findWeirDir "." with
             | Error e ->
                 Console.Error.WriteLine $"weir lock verify: {lockText e}"
                 1
             | Ok weirDir ->
                 match Contracts.verify weirDir (not (List.isEmpty flags)) with
                 | Error e ->
                     Console.Error.WriteLine $"weir lock verify: {lockText e}"
                     1
                 | Ok(lines, findings) ->
                     lines |> List.iter (fun l -> Console.WriteLine(lockText l))

                     if List.isEmpty findings then 0 else 1)
        | "lock" :: "verify" :: rest -> usageError "lock" (groupWhy [ "verify" ] [ "--probe-paths" ] ("verify" :: rest))
        // the schema→types generator [D:schema-types]: locked schema →
        // a decl-only weir module the user owns. `gen`, not `add`: add's
        // invariant is artifact-plus-lock-entry together, and the generated
        // module is deliberately unlocked (user-owned after generation —
        // regeneration is an explicit re-run, as with sigs/restore).
        // Reads only the vendored file: never fetches (the offline rule).
        | "schema" :: "types" :: schemaName :: rest when not (schemaName.StartsWith "-") ->
            let rest = "--schema" :: schemaName :: rest

            let usage =
                "usage: weir schema types <name> [--as <TypeName>] [--out <path>|-]\n       generate weir type declarations from a locked schema (.weir/types/<name>.weir by default)"

            let rec walk (m: Map<string, string>) rest =
                match rest with
                | [] -> Ok m
                | f :: v :: tail when (f = "--schema" || f = "--as" || f = "--out") && not (Map.containsKey f m) ->
                    walk (Map.add f v m) tail
                | f :: _ -> Error f

            (match walk Map.empty rest with
             | Error f ->
                 Console.Error.WriteLine $"weir schema types: unexpected '{quoteData f}'\n{usage}"
                 2
             | Ok m when not (Map.containsKey "--schema" m) ->
                 Console.Error.WriteLine usage
                 2
             | Ok m ->
                 let name = m["--schema"]

                 let fail1 (msg: string) =
                     Console.Error.WriteLine $"weir schema types: {lockText msg}"
                     1

                 match
                     (match scratchRefusal () with
                      | Some refusal -> Error refusal
                      | None ->
                          Contracts.findWeirDir "."
                          |> Result.mapError (fun e ->
                              $"{e} — vendor the schema first: weir schema add <url> --as {Contracts.shellWord name}"))
                 with
                 | Error e -> fail1 e
                 | Ok weirDir ->
                     match Contracts.readLock weirDir with
                     | Error e -> fail1 e
                     | Ok entries ->
                         match entries |> List.tryFind (fun e -> e.Kind = "schema" && e.Name = name) with
                         | None ->
                             fail1
                                 $"no locked schema '{quoteData name}' — add it: weir schema add <url> --as {quoteData name}"
                         | Some entry ->
                             // schema types writes weir source, so it is the
                             // highest-value consumer of the lock-read
                             // confinement [D:lockfile-confinement]: resolve the
                             // schema file through entryDest, refusing a hostile
                             // path before reading it
                             match Contracts.entryDest weirDir entry with
                             | Error refusal -> fail1 refusal
                             | Ok file ->

                                 let read =
                                     try
                                         Ok(Contracts.readArtifact file)
                                     with ex ->
                                         Error
                                             $"schema '{quoteData name}': cannot read {quoteData file}: {Contracts.ioReason ex}"

                                 if not (IO.File.Exists file) then
                                     fail1
                                         $"schema '{quoteData name}': no {quoteData file} — the lock records it; run `weir lock restore`"
                                 elif Result.isError read then
                                     fail1 (Result.defaultWith id (Result.map (fun _ -> "") read))
                                 else
                                     let bytes = Result.defaultValue [||] read
                                     let actual = Contracts.sha256Hex bytes

                                     if actual <> entry.Sha256 then
                                         // generation must be reproducible from the lock:
                                         // a drifted file would stamp a hash the bytes
                                         // do not carry
                                         fail1
                                             $"schema '{quoteData name}': the vendored file hashes {actual.Substring(0, 12)}… but the lock records {entry.Sha256.Substring(0, 12)}… — `weir lock restore` repairs it, or re-add"
                                     else
                                         match Contracts.parseSchema name (Text.Encoding.UTF8.GetString bytes) with
                                         | Error e -> fail1 e
                                         | Ok doc ->
                                             // prelude registration populates the builtin
                                             // nominal set the taken-name guard reads
                                             Prelude.extendTypes Builtins.typeEnvStrict |> ignore
                                             let taken = Infer.takenTypeNames Check.builtinTypeNames.Keys
                                             let asName = Map.tryFind "--as" m

                                             let asNameOk =
                                                 match asName with
                                                 | None -> Ok()
                                                 | Some n when
                                                     n.Length > 0
                                                     && Char.IsUpper n[0]
                                                     && n |> Seq.forall (fun c -> Char.IsLetterOrDigit c || c = '_')
                                                     ->
                                                     if Set.contains n taken then
                                                         Error
                                                             $"'--as {quoteData n}' is a builtin type name — pick another"
                                                     else
                                                         Ok()
                                                 | Some n ->
                                                     Error
                                                         $"'--as {quoteData n}' must be a type name: an uppercase letter first, then letters, digits or _"

                                             match asNameOk with
                                             | Error e -> fail1 e
                                             | Ok() ->
                                                 match
                                                     SchemaTypes.moduleText
                                                         Parser.keywords
                                                         (Set.ofSeq Check.builtinTypeNames.Keys)
                                                         name
                                                         asName
                                                         entry.Sha256
                                                         entry.Url
                                                         doc
                                                 with
                                                 | Error e -> fail1 e
                                                 | Ok gen ->
                                                     // add-validates [D:add-validates]: the emitted
                                                     // module must check before anything lands — a
                                                     // schema producing unrepresentable weir refuses
                                                     // with the located reason
                                                     let tmp =
                                                         IO.Path.Combine(
                                                             IO.Path.GetTempPath(),
                                                             $"weir-gentypes-{Guid.NewGuid():N}.weir"
                                                         )

                                                     IO.File.WriteAllText(tmp, gen.Text)
                                                     let checked' = ModuleLoader.checkVendoredModule tmp

                                                     (try
                                                         IO.File.Delete tmp
                                                      with _ ->
                                                          ())

                                                     match checked' with
                                                     | Error e ->
                                                         let e = e.Replace(tmp, "<generated>")

                                                         fail1
                                                             $"the generated module does not check: {e} — this is a generator bug; nothing was written"
                                                     | Ok _ ->
                                                         match Map.tryFind "--out" m with
                                                         | Some "-" ->
                                                             Console.Out.Write gen.Text
                                                             0
                                                         | Some "" -> fail1 "'--out' needs a path, or - for stdout"
                                                         | Some p when IO.Directory.Exists p ->
                                                             fail1 $"cannot write '{quoteData p}': it is a directory"
                                                         | out ->
                                                             let dest, importPath, confineWrite =
                                                                 match out with
                                                                 // --out is a user-chosen path (combined as
                                                                 // given, not confined — the user controls
                                                                 // it); the default .weir/types/ path is
                                                                 // vendor-directory territory and confines
                                                                 // through a symlinked `types` dir
                                                                 // [D:lockfile-symlink-confinement]
                                                                 | Some p -> IO.Path.GetFullPath p, $"\"{p}\"", false
                                                                 | None ->
                                                                     IO.Path.Combine(weirDir, "types", name + ".weir"),
                                                                     $"\"weir:{name}\"",
                                                                     true

                                                             let writeRes =
                                                                 if confineWrite then
                                                                     Contracts.writeConfined
                                                                         weirDir
                                                                         dest
                                                                         (Text.Encoding.UTF8.GetBytes gen.Text)
                                                                 else
                                                                     try
                                                                         IO.Directory.CreateDirectory(
                                                                             IO.Path.GetDirectoryName dest
                                                                         )
                                                                         |> ignore

                                                                         IO.File.WriteAllText(dest, gen.Text)
                                                                         Ok()
                                                                     with
                                                                     | :? UnauthorizedAccessException
                                                                     | :? IO.IOException as ex ->
                                                                         Error
                                                                             $"cannot write '{quoteData dest}': {Contracts.ioReason ex}"

                                                             match writeRes with
                                                             | Error w -> fail1 w
                                                             | Ok() ->

                                                                 let notes =
                                                                     if gen.NoteCount = 0 then
                                                                         ""
                                                                     else
                                                                         $", {gen.NoteCount} note(s) inside"

                                                                 Console.WriteLine
                                                                     $"generated {quoteData dest} — {gen.TypeCount} type(s){notes}; user-owned (re-run to regenerate)"

                                                                 Console.WriteLine
                                                                     $"import it:  import {quoteData importPath} as {gen.ModuleName}"

                                                                 Console.WriteLine
                                                                     $"read with:  from json {gen.ModuleName}.{gen.TopType} / from yaml {gen.ModuleName}.{gen.TopType}  (or the bare name, while no other import declares it)"

                                                                 0)
        | "schema" :: rest ->
            usageError
                "schema"
                (groupWhy [ "add"; "list"; "update"; "remove"; "types" ] [ "--as"; "--out"; "--allow-private" ] rest)
        | "lock" :: rest ->
            usageError "lock" (groupWhy [ "list"; "verify"; "restore" ] [ "--probe-paths"; "--allow-private" ] rest)
        // the commands this grouping replaced [D:cli-groups]: each names
        // its new spelling
        | ("add" | "gen" | "restore" | "verify" as old) :: rest ->
            let now =
                match old, rest with
                | "add", "module" :: _ -> "weir module add …"
                | "add", "sig" :: _ -> "weir sig add …"
                | "add", "schema" :: _ -> "weir schema add …"
                | "add", _ -> "weir module add …, weir sig add … or weir schema add …"
                | "gen", _ -> "weir schema types <name>"
                | "restore", _ -> "weir lock restore"
                | _ -> "weir lock verify"

            Console.Error.WriteLine
                $"weir {old} is now spelled by what it works on: {now} (weir --help lists the groups)"

            2
        | [ "dap" ] -> Debugger.runAdapter ()
        | "dap" :: odd :: _ -> usageError "dap" $"unknown argument '{quoteData odd}' — weir dap takes none"
        // the help is a flag [D:usage-errors]; a file called `help` still runs
        | "help" :: rest when not (IO.File.Exists "help") ->
            let flag =
                match rest with
                | cmd :: _ when List.contains cmd commands -> $"weir {cmd} --help"
                | _ -> "weir --help"

            Console.Error.WriteLine $"weir: there is no 'help' command — the help is a flag: {flag}"
            2
        | word :: _ when not (word.StartsWith "-") && (misspeltCommand word).IsSome ->
            Console.Error.WriteLine
                $"weir: no command or script '{quoteData word}'. Did you mean '{(misspeltCommand word).Value}'? (weir --help lists the commands)"

            2
        | path :: rest when not (path.StartsWith "-") -> runOnMain (fun () -> Script.run path rest)
        | "--xtrace" :: path :: rest when not (path.StartsWith "-") ->
            Script.traceCommands.Value <- true
            runOnMain (fun () -> Script.run path rest)
        | [ "--xtrace" ] ->
            Console.Error.WriteLine
                "usage: weir --xtrace <script> [args...] — run a script, telling stderr each command it starts"

            2
        | "--xtrace" :: next :: _ ->
            Console.Error.WriteLine
                $"weir --xtrace runs a script file, and '{quoteData next}' is not one — usage: weir --xtrace <script> [args...]"

            2
        // the switch's name before 0.1.0 [D:surface-0-1]: trace is a log level
        | "--trace" :: _ ->
            Console.Error.WriteLine
                "weir --trace is now --xtrace (weir --xtrace <script>): it shows each command a script starts, where WEIR_LOG=trace is the log level"

            2
        // teaching arms, not dumps [D:windows-v1]: a mistyped option gets a
        // did-you-mean; a mis-quoted -e gets its arity named (on Windows a
        // one-expression intent often arrives shell-split into many argv)
        | [ ("-e" | "-r" as flag) ] ->
            Console.Error.WriteLine $"weir {flag} takes exactly one argument: the program"
            2
        | ("-e" | "-r" as flag) :: rest ->
            Console.Error.WriteLine
                $"weir {flag} takes ONE program argument, got {List.length rest} — quote the program so the shell passes it whole"

            2
        | "--version" :: _ ->
            Console.Error.WriteLine "weir --version takes no arguments"
            2
        | opt :: _ when opt.StartsWith "-" && opt <> "--help" && opt <> "-h" ->
            let bare = opt.TrimStart '-'
            let longs = [ "--help"; "--version"; "--xtrace" ]

            // a command is written without a dash; an option started is the
            // one it starts; a lone letter is near every other letter
            let hint =
                match
                    commands
                    |> List.tryFind (fun c -> c = bare || (bare.Length >= 4 && Types.editDistance bare c <= 1))
                with
                | Some c -> $". '{c}' is a command, written without a dash: weir {c}"
                | None ->
                    match longs |> List.filter (fun l -> bare <> "" && l.StartsWith("--" + bare)) with
                    | [ one ] -> $". Did you mean '{one}'?"
                    | _ when opt.Length = 2 -> ""
                    | _ -> didYouMean opt ([ "-e"; "-r" ] @ longs)

            Console.Error.WriteLine $"weir: unknown option '{quoteData opt}'{hint} (weir --help for usage)"

            2
        | args ->
            match args with
            | [ "--help" ] // asked for: stdout, exit 0
            | [ "-h" ] ->
                Console.WriteLine usage
                0
            | _ ->
                Console.Error.WriteLine usage
                2

    let guarded () =
        try
            dispatch ()
        with
        | Eval.ExitRequest code -> code
        // An output stream that cannot be written — a full disk, a quota,
        // an I/O error behind a redirect — is the system's failure, not a
        // weir bug [D:output-write-fails]: one line, exit 1. ENOSPC 28,
        // EIO 5, EFBIG 27, EDQUOT 122; a closed pipe exits 141 where it is
        // met [D:stdout-epipe]
        | :? IO.IOException as io when List.contains io.HResult [ 28; 5; 27; 122 ] ->
            (try
                Console.Error.WriteLine
                    $"weir: cannot write output: {Eval.sanitizeIfTty Console.IsErrorRedirected io.Message}"
             with _ ->
                 ())

            1
        | ex ->
            // located like a lint error: file:1:1 with the class, non-zero
            // (2 — the tool's own failure, distinct from a script's exit 1)
            // ex.Message interpolates attacker-influenced data (a filename,
            // URL, or value), so it is sanitized at a tty like every other
            // error-echo site [D:binary-echo]; the class name is weir-internal.
            Console.Error.WriteLine(
                Types.Color.red Types.Color.onStderr.Value "internal error"
                + $": {ex.GetType().Name}: {Eval.sanitizeIfTty Console.IsErrorRedirected ex.Message}"
            )

            Console.Error.WriteLine
                "this is a weir bug — the front end should have produced a located diagnostic; please report it with the script"

            2

    // the front end and the runner get a stack of their own, not the
    // platform's main-thread size (1MB on Windows, `ulimit -s` on POSIX):
    // a block's statements are width, not depth, so a long function body
    // recurses once per statement through parse/check/eval [D:block-width];
    // nesting stays bounded by the counted ceiling and the stack probe
    // [D:depth-guard]. Reserved, not committed — pages are touched on use.
    let code = ref 0

    let worker =
        Threading.Thread((fun () -> code.Value <- guarded ()), 256 * 1024 * 1024)

    worker.Start()
    worker.Join()

    // the coverage counter [D:hand-parser] — its own switch, so oracle
    // runs leave every captured stream byte-identical
    if Environment.GetEnvironmentVariable "WEIR_PARSE_STATS" = "1" then
        let taken, refused = Fast.stats ()
        Console.Error.WriteLine $"parse oracle: fast path took {taken} of {taken + refused} statements"

    code.Value
