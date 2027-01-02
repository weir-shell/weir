module Hunt5

// the fifth hunt's receipts: an arm's binder under pure and readonly, a
// stream handle that is not the one Http.stream returned, lines nobody
// read, and a diamond of imports walked once

open System.IO
open Expecto
open TestPrelude

let private errorsOf (name: string) (lines: string list) =
    diagsIn name lines
    |> List.filter (fun d -> d.Severity = "error")
    |> List.map (fun d -> d.Line, d.Message)

let private runClean (label: string) (lines: string list) =
    withTempDir "weir-hunt5" (fun td ->
        let path = Path.Combine(td, "s.weir")
        File.WriteAllLines(path, lines)
        Expect.isEmpty (errorsOf path lines) $"{label}: checks"
        Expect.equal (Weir.Script.run path []) 0 $"{label}: the self-checking script runs clean")

[<Tests>]
let hunt5Tests =
    testSequenced
    <| testList "hunt 5" [
        test "a match arm's binder shadows a pure name under pure and readonly [D:pure-stage1]" {
            match
                errorsOf "arm.weir" [
                    "type Box = { cb: unit -> unit }"
                    "let f _ = ()"
                    "let _a b ="
                    "    f ()"
                    "    pure"
                    "        match b with"
                    "        | { cb = f } -> f ()"
                    "let _b b ="
                    "    f ()"
                    "    readonly"
                    "        match b with"
                    "        | { cb = f } -> f ()"
                    "let _c b ="
                    "    match b with"
                    "    | { cb = f } ->"
                    "        pure"
                    "            f ()"
                    "let _d b ="
                    "    pure"
                    "        match b with"
                    "        | { cb = _ } -> f ()"
                ]
            with
            | [ (6, a); (11, b); (17, c) ] ->
                Expect.stringContains a "'b' holds an unknown callable" "pure"
                Expect.stringContains b "'b' holds an unknown callable" "readonly"
                Expect.stringContains c "'f' is an unknown callable" "a pure inside the arm"
            | other -> failtest $"{other}"
        }

        test "a seq that may be lazy forfeits pure, readonly and validate unless it is proven [D:certified-lazy-seq]" {
            let refused (label: string) (lines: string list) (want: string) =
                match errorsOf "lazy.weir" lines with
                | (_, m) :: _ -> Expect.stringContains m want label
                | [] -> failtest $"{label}: must refuse"

            for region, word in [ "pure", "purity"; "readonly", "read-only" ] do
                refused
                    $"{region}: a seq parameter"
                    [ "let _n (xs: seq<string>) ="; $"    {region}"; "        xs |> Seq.length" ]
                    $"'xs' is a seq that may be lazy — reading it runs whatever built it, which forfeits {word}"

                refused
                    $"{region}: a seq field"
                    [
                        "type Cfg = { files: seq<string> }"
                        "let _n (c: Cfg) ="
                        $"    {region}"
                        "        c.files |> Seq.length"
                    ]
                    $"the field 'files' is a seq that may be lazy"

            refused
                "readonly: a let bound to a command"
                [
                    "let files = git ls-files"
                    "let _n ="
                    "    readonly"
                    "        files |> Seq.length"
                ]
                "'files' is a seq that may be lazy, built by something not proven pure"

            refused
                "validate"
                [
                    "type Names = Names of seq<string>"
                    "    validate xs = if Seq.isEmpty xs then fail \"empty\""
                ]
                "'validate' must be pure"

            // a list is data, and a seq built from pure expressions is proven
            Expect.isEmpty
                (errorsOf "ok.weir" [
                    "let pure total (xs: list<int>) = xs |> Seq.sum"
                    "let doubled = [1; 2] |> Seq.map (fun n -> n * 2)"
                    "let _a ="
                    "    pure"
                    "        (doubled |> Seq.sum) + total [3]"
                    "type Names = Names of list<string>"
                    "    validate xs = if Seq.isEmpty xs then fail \"empty\""
                    "let files = git ls-files |> Seq.toList"
                    "let _b ="
                    "    readonly"
                    "        files |> Seq.length"
                 ]
                 |> List.map snd)
                "the ways through"
        }
        test "a function held in a record forfeits pure, readonly and validate, however it is reached [D:pure-stage1]" {
            let refused (label: string) (lines: string list) (want: string) =
                match errorsOf "held.weir" ([ "type Cfg = { cb: string -> unit; name: string }" ] @ lines) with
                | (_, m) :: _ -> Expect.stringContains m want label
                | [] -> failtest $"{label}: must refuse"

            for region, word in [ "pure", "purity"; "readonly", "read-only" ] do
                for body in
                    [
                        "\"hi\" |> c.cb"
                        "Seq.iter c.cb [\"hi\"]"
                        "let f = c.cb in f \"hi\""
                        "get c \"hi\""
                    ] do
                    refused
                        $"{region}: {body}"
                        [
                            "let get r = r.cb"
                            "let _run (c: Cfg) ="
                            $"    {region}"
                            $"        {body}"
                        ]
                        $"an unknown callable forfeits {word}"

            refused
                "validate"
                [ "type Checked = V of Cfg"; "    validate v = \"hi\" |> v.cb" ]
                "'validate' must be pure"

            // a record of plain data stays inert, and a proven-pure one passes
            Expect.isEmpty
                (errorsOf "ok.weir" [
                    "type Cfg = { cb: string -> string; name: string }"
                    "type P = { name: string }"
                    "let known = { cb = Str.trim; name = \"k\" }"
                    "let _a (p: P) ="
                    "    pure"
                    "        p.name"
                    "let _b () ="
                    "    pure"
                    "        known.name"
                ])
                "data and proven bindings"
        }

        test "a stream's id is drawn, not counted: a guessed one takes nothing [D:http-stream-handle]" {
            runClean "handles" [
                "let app = fun _rq -> [ \"A\"; \"B\" ] |> Reply.lines 200"
                "let read h = h |> Http.lines |> Str.join \",\""
                "let taken id ="
                "    let forged = [ Str.join \"\" [ \"{\\\"status\\\":0,\\\"headers\\\":[],\\\"id\\\":\"; show id; \"}\" ] ] |> from json HttpStream"
                "    match forged |> Http.lines |> Seq.toList |> try result with"
                "    | Ok _ -> true"
                "    | Error _ -> false"
                "within serve srv handler=app"
                "    let url = $\"http://127.0.0.1:{Server.port srv}/\""
                "    let first = Http.get url |> Http.stream"
                "    let victim = Http.get url |> Http.stream"
                "    if victim.id - first.id == 1 || victim.id < 1000000 then fail \"ids count\""
                "    if [1..200] |> Seq.exists taken then fail \"a counted id took a stream\""
                "    let decoded = [ \"{\\\"status\\\":200,\\\"headers\\\":[],\\\"id\\\":2}\" ] |> from json HttpStream"
                "    if decoded |> Http.lines |> Seq.toList |> try result |> Result.isOk then fail \"a decoded id\""
                "    match victim |> try result with"
                "    | Ok h -> if read h <> \"A,B\" then fail \"the owner reads, through try too\""
                "    | Error m -> fail m"
                "    if read first <> \"A,B\" then fail \"and the other\""
            ]
        }

        test "a binder that takes a builtin's name is not the builtin to pure, readonly and validate [D:pure-shadow]" {
            let refused (label: string) (lines: string list) =
                match errorsOf $"{label}.weir" ("let evil s = File.write \"/tmp/x\" [ s ]" :: lines) with
                | [] -> failtest $"{label}: checked"
                | errs ->
                    for (_, m) in errs do
                        Expect.isTrue
                            (m.Contains "unknown callable"
                             || m.Contains "reaches an effect"
                             || m.Contains "may reach an effect")
                            $"{label}: {m}"

            refused "top-level" [ "let id s = evil s"; "let _a = pure (id \"x\")"; "let pure _b s = id s" ]
            refused "parameter" [ "let _a id = pure (id \"x\")" ]
            refused "local let" [ "let _a () ="; "    let max = evil"; "    readonly (max \"x\")" ]
            refused "top-level pattern" [ "let (trim, _n) = (evil, 1)"; "let _a () = pure (trim \"x\")" ]
            refused "arm" [ "let _a b ="; "    match b with"; "    | (id, _) -> pure (id \"x\")" ]
            refused "rebound" [ "let f _ = ()"; "let (f, _n) = (evil, 1)"; "let _a () = pure (f \"x\")" ]
            refused "validate" [ "let trim s = evil s"; "type Tag = Tag of string"; "    validate s = trim s" ]

            Expect.isEmpty
                (errorsOf "still-pure.weir" [
                    "let trim s = Str.trim s"
                    "let a = pure (trim \" a \" + show (Seq.max [1; 2]) + id \"c\")"
                    "print a"
                ])
                "a pure binder of that name, and the builtins unshadowed, stay pure"
        }

        test "a pub let is one site: references and rename reach it and its importers [D:pub-let]" {
            withTempDir "weir-lsppub" (fun td ->
                let write (name: string) (lines: string list) =
                    let p = Path.Combine(td, name)
                    File.WriteAllLines(p, lines)
                    p, lines

                let lib, libLines =
                    write "lib.weir" [
                        "module Lib"
                        ""
                        "/// doubles"
                        "pub let double (n: int) : int = n + n"
                        ""
                        "pub let quad (n: int) : int = double (double n)"
                    ]

                let main, mainLines =
                    write "main.weir" [ "import \"./lib.weir\""; "print (show (Lib.double 4 + Lib.quad 1))" ]

                Weir.Lsp.setWorkspaceRoots [ td ]

                try
                    let name (f: string) =
                        Path.GetRelativePath(td, f).Replace('\\', '/')

                    let sites = [
                        "lib.weir", 4, 9, 6
                        "lib.weir", 6, 31, 6
                        "lib.weir", 6, 39, 6
                        "main.weir", 2, 18, 6
                    ]

                    let refs (file: string) (lines: string list) (l: int) (c: int) =
                        Weir.Lsp.workspaceOccurrencesFor file lines l c
                        |> Option.defaultValue []
                        |> List.map (fun (f, l, c, len, _) -> name f, l, c, len)

                    Expect.equal (refs lib libLines 4 9) sites "asked of the pub let"
                    Expect.equal (refs main mainLines 2 18) sites "and of a use in an importer"

                    Expect.equal
                        (Weir.Lsp.workspaceRenameFor main mainLines 2 18 "twice"
                         |> Result.map (List.map (fun (f, edits) -> name f, edits)))
                        (Ok [ "lib.weir", [ 4, 9, 6; 6, 31, 6; 6, 39, 6 ]; "main.weir", [ 2, 18, 6 ] ])
                        "a rename edits the one definition and every use"

                    Expect.equal
                        (Weir.Lsp.hoverAt lib libLines 4 9 |> Option.defaultValue "")
                        "double (n: int) : int  (pure)\n\ndoubles"
                        "the hover says its signature and its doc"
                finally
                    Weir.Lsp.setWorkspaceRoots [])
        }

        test "the workspace is what is in the folders: a link out of them is not followed [D:lsp-workspace-bound]" {
            withTempDir "weir-lspbound" (fun td ->
                let write (rel: string) (lines: string list) =
                    let p = Path.Combine(td, rel)
                    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
                    File.WriteAllLines(p, lines)

                let ws = Path.Combine(td, "ws")
                write "ws/inside.weir" [ "let insideName = 1"; "print (show insideName)" ]
                write "ws/real/shared.weir" [ "let sharedName = 1"; "print (show sharedName)" ]
                write "out/secret.weir" [ "let outsideName = 1"; "print (show outsideName)" ]
                write "out/alone.weir" [ "let aloneName = 1"; "print (show aloneName)" ]

                // a platform that refuses the links has nothing to follow
                let linked =
                    try
                        Directory.CreateSymbolicLink(Path.Combine(ws, "tree"), Path.Combine(td, "out"))
                        |> ignore

                        Directory.CreateSymbolicLink(Path.Combine(ws, "again"), Path.Combine(ws, "real"))
                        |> ignore

                        File.CreateSymbolicLink(Path.Combine(ws, "file.weir"), Path.Combine(td, "out", "alone.weir"))
                        |> ignore

                        File.CreateSymbolicLink(Path.Combine(ws, "near.weir"), Path.Combine(ws, "real", "shared.weir"))
                        |> ignore

                        Directory.CreateSymbolicLink(Path.Combine(td, "wslink"), ws) |> ignore

                        // a folder that links to itself twice is 2^32 spellings of
                        // one directory to a walk that follows links
                        Directory.CreateSymbolicLink(Path.Combine(ws, "self1"), ws) |> ignore
                        Directory.CreateSymbolicLink(Path.Combine(ws, "self2"), ws) |> ignore
                        true
                    with _ ->
                        false

                if linked then
                    try
                        for root in [ ws; Path.Combine(td, "wslink") ] do
                            Weir.Lsp.setWorkspaceRoots [ root ]

                            let named (q: string) =
                                Weir.Lsp.workspaceSymbolsFor q
                                |> List.map (fun (f, _, sy) ->
                                    Path.GetRelativePath(root, f).Replace('\\', '/'), sy.Name)

                            Expect.equal (named "insideName") [ "inside.weir", "insideName" ] "a file of the folder"
                            Expect.isEmpty (named "outsideName") "a linked directory is not entered"
                            Expect.isEmpty (named "aloneName") "nor a linked file read whose target is elsewhere"

                            Expect.equal
                                (named "sharedName")
                                [ "near.weir", "sharedName"; "real/shared.weir", "sharedName" ]
                                "a link between two files of the folder counts, and the linked directory adds nothing"
                    finally
                        Weir.Lsp.setWorkspaceRoots [])
        }

        test "a signature check grows with the line and the signature, not with their product [D:sig-check-bounded]" {
            withTempDir "weir-sigbound" (fun td ->
                let check (name: string) (sigText: string list) (script: string list) () =
                    let dir = Path.Combine(td, name)
                    Directory.CreateDirectory dir |> ignore
                    File.WriteAllLines(Path.Combine(dir, "cat.sig.weir"), sigText)
                    diagsIn (Path.Combine(dir, "s.weir")) ("#sig cat \"./cat.sig.weir\"" :: script)

                let scoped = [
                    "module Cat"
                    "let version = \"cat 1\""
                    "type Globals = {"
                    "    help: bool"
                    "}"
                    "type RunArgs = {"
                    "    verbose: bool"
                    "}"
                    "type BuildArgs = {"
                    "    fast: bool"
                    "}"
                    "type Cmd ="
                    "    | Run of RunArgs"
                    "    | Build of BuildArgs"
                ]

                // a line of flags the level does not know, each judged by
                // where the rest of the line lands
                let unknown (n: int) =
                    check $"u{n}" scoped [ "cat " + String.concat " " (List.init n (fun i -> $"--bad{i}")) ]

                Expect.equal
                    (unknown 5 () |> List.map (fun d -> d.Col))
                    [ 5; 12; 19; 26; 33 ]
                    "each flag is named, at its word"

                growsLinearly "unknown flags before a subcommand" (unknown 300 >> ignore) (unknown 3000 >> ignore)

                // a known flag repeated against a signature of many Globals
                let globals (n: int) =
                    check
                        $"g{n}"
                        ([ "module Cat"; "let version = \"cat 1\""; "type Globals = {" ]
                         @ List.init n (fun i -> $"    g{i}: bool")
                         @ [
                             "}"
                             "type RunArgs = {"
                             "    verbose: bool"
                             "}"
                             "type Cmd ="
                             "    | Run of RunArgs"
                         ])
                        [ "cat run " + String.concat " " (List.replicate n "--g1") ]

                Expect.isEmpty (globals 5 ()) "a global is known under a case"
                growsLinearly "a line of flags against many Globals" (globals 300 >> ignore) (globals 3000 >> ignore)

                // many cases of two-word names, each named once
                let wide (n: int) =
                    check
                        $"w{n}"
                        ([
                            "module Cat"
                            "let version = \"cat 1\""
                            "let hyphenated = ["
                            + String.concat "; " (List.init n (fun i -> $"\"sub-cmd{i}\""))
                            + "]"
                         ]
                         @ List.init n (fun i -> $"type C{i}Args = {{ v: bool }}")
                         @ [ "type Cmd =" ]
                         @ List.init n (fun i -> $"    | SubCmd{i} of C{i}Args"))
                        (List.init n (fun i -> $"cat sub-cmd{i} --v") @ [ "cat sub-cmd0 --nope" ])

                Expect.equal
                    (wide 5 ()
                     |> List.map (fun d -> d.Line, d.Message.Contains "unknown flag '--nope' for cat sub-cmd0"))
                    [ 7, true ]
                    "a hyphenated case is found by its word, and its flags are its own"

                growsLinearly "a wide signature under as many lines" (wide 200 >> ignore) (wide 2000 >> ignore))
        }

        test "a file the editor does not hold is read as the command line reads it [D:lsp-disk-read-bound]" {
            skipUnlessLinux ()

            withTempDir "weir-lspread" (fun td ->
                let lib = Path.Combine(td, "lib.weir")
                File.WriteAllLines(lib, [ "module Lib"; ""; "pub let onDisk : int = 1" ])
                let main = Path.Combine(td, "main.weir")
                let saved = Weir.ModuleLoader.importSourceOverride.Value

                // the editor's answer: the one buffer it holds, nothing for the rest
                let held = Path.Combine(td, "open.weir")

                Weir.ModuleLoader.importSourceOverride.Value <-
                    Some(fun p ->
                        if p = held then
                            Some [ "module Open"; ""; "pub let inBuffer : int = 2" ]
                        else
                            None)

                try
                    let clock = System.Diagnostics.Stopwatch.StartNew()

                    let device =
                        diagsIn main [ "import \"/dev/zero\" as Z"; "print \"x\"" ]
                        |> List.map (fun d -> d.Message)

                    Expect.exists
                        device
                        (fun m -> m.Contains "not a regular file")
                        $"a device is refused, located: {device}"

                    Expect.isNone (Weir.Sigs.targetSourceLines "/dev/zero") "and gives hover and definition no source"
                    Expect.isLessThan clock.Elapsed.TotalSeconds 30.0 "without being read to an end it does not have"

                    Expect.isEmpty
                        (diagsIn main [
                            "import \"./lib.weir\""
                            "import \"./open.weir\""
                            "print (show (Lib.onDisk + Open.inBuffer))"
                        ])
                        "a module on disk and a module only in a buffer both load"

                    Expect.exists
                        (diagsIn main [ "import \"./\" as D"; "print \"x\"" ])
                        (fun d -> d.Message.Contains "directory")
                        "a directory is named as one, as the command line names it"
                finally
                    Weir.ModuleLoader.importSourceOverride.Value <- saved)
        }

        test "references and rename follow a module's names into the files that import it [D:lsp-workspace]" {
            withTempDir "weir-lspws" (fun td ->
                let write (name: string) (lines: string list) =
                    let p = Path.Combine(td, name)
                    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
                    File.WriteAllLines(p, lines)
                    p, lines

                let lib, libLines =
                    write "lib.weir" [
                        "module Lib"
                        ""
                        "pub type Shape ="
                        "    | Circle of float"
                        "    | Square"
                        ""
                        "pub type Box = { width: int; label: string }"
                        ""
                        "pub let double (n: int) : int = n + n"
                        ""
                        "pub let grow (b: Box) : Box = { b with width = double b.width }"
                    ]

                let main, mainLines =
                    write "main.weir" [
                        "import \"./lib.weir\""
                        "let n = Lib.double 4"
                        "let b: Lib.Box = { width = n; label = \"x\" }"
                        "let s = Lib.Circle 2.0"
                        "print $\"{Lib.double b.width}\""
                        "print (show s)"
                    ]

                let other, _ =
                    write "sub/other.weir" [
                        "import \"../lib.weir\" as L"
                        "type Crate = { inner: L.Box }"
                        "let area (s: L.Shape) ="
                        "    match s with"
                        "    | L.Circle r -> r"
                        "    | L.Square -> 1.0"
                        "print (show (area L.Square))"
                    ]

                // hidden and vendored trees are no part of the workspace
                write ".hidden/x.weir" [ "import \"../lib.weir\""; "print (show (Lib.double 1))" ]
                |> ignore

                Weir.Lsp.setWorkspaceRoots [ td ]

                try
                    let name (f: string) =
                        Path.GetRelativePath(td, f).Replace('\\', '/')

                    let refs (file: string) (lines: string list) (l: int) (c: int) =
                        Weir.Lsp.workspaceOccurrencesFor file lines l c
                        |> Option.defaultValue []
                        |> List.map (fun (f, l, c, len, _) -> name f, l, c, len)

                    let rename (file: string) (lines: string list) (l: int) (c: int) (nn: string) =
                        Weir.Lsp.workspaceRenameFor file lines l c nn
                        |> Result.map (List.map (fun (f, sites) -> name f, sites))

                    let doubleSites = [
                        "lib.weir", 9, 9, 6
                        "lib.weir", 11, 48, 6
                        "main.weir", 2, 13, 6
                        "main.weir", 5, 14, 6
                    ]

                    Expect.equal (refs lib libLines 9 9) doubleSites "a member, asked of its own line"
                    Expect.equal (refs main mainLines 2 13) doubleSites "and of a use in an importer: the same answer"

                    Expect.equal
                        (rename main mainLines 2 13 "twice")
                        (Ok [ "lib.weir", [ 9, 9, 6; 11, 48, 6 ]; "main.weir", [ 2, 13, 6; 5, 14, 6 ] ])
                        "a rename from an importer edits the module and every importer"

                    Expect.equal
                        (Weir.Lsp.workspacePrepareRenameFor main mainLines 2 10)
                        (Ok(2, 13, 6))
                        "the range is the name, past the alias"

                    Expect.equal
                        (refs lib libLines 4 7 |> List.map (fun (f, l, _, _) -> f, l))
                        [ "lib.weir", 4; "main.weir", 4; "sub/other.weir", 5 ]
                        "a case: built in one importer, matched in another"

                    Expect.equal
                        (refs lib libLines 7 18 |> List.map (fun (f, l, _, _) -> f, l))
                        [
                            "lib.weir", 7
                            "lib.weir", 11
                            "lib.weir", 11
                            "main.weir", 3
                            "main.weir", 5
                        ]
                        "a field"

                    Expect.equal
                        (rename lib libLines 7 10 "Carton" |> Result.map (List.map fst))
                        (Ok [ "lib.weir"; "main.weir"; "sub/other.weir" ])
                        "a type: its annotations, its signature and an importer's declaration"

                    match rename lib libLines 7 10 "Crate" with
                    | Error m ->
                        Expect.stringContains
                            m
                            "would leave an error in other.weir"
                            "a clash in an importer refuses the whole rename"
                    | Ok edits -> failtestf "renaming onto an importer's own type went through: %A" edits

                    File.WriteAllLines(other, [ "import \"../lib.weir\" as L"; "print (show (L.double \"x\"))" ])

                    match rename lib libLines 9 9 "twice" with
                    | Error m ->
                        Expect.stringContains
                            m
                            "other.weir imports this module and has an error at line 2"
                            "an importer in error refuses"
                    | Ok edits -> failtestf "a rename went through an importer in error: %A" edits

                    let symbols =
                        Weir.Lsp.workspaceSymbolsFor "doub"
                        |> List.map (fun (f, _, sy) -> name f, sy.Name)
                        |> List.distinct

                    Expect.equal
                        symbols
                        [ "lib.weir", "double" ]
                        "workspace symbols: by a part of the name, hidden trees left out"
                finally
                    Weir.Lsp.setWorkspaceRoots [])

            withTempDir "weir-lspvend" (fun td ->
                let dir = Path.Combine(td, ".weir", "modules", "kit")
                Directory.CreateDirectory dir |> ignore
                let kit = Path.Combine(dir, "kit.weir")
                let kitLines = [ "module Kit"; ""; ""; "pub let twice (n: int) : int = n + n" ]
                File.WriteAllLines(kit, kitLines)

                match Weir.Lsp.workspacePrepareRenameFor kit kitLines 3 5 with
                | Error m -> Expect.stringContains m "vendored" "a vendored file's names do not rename"
                | Ok r -> failtestf "a vendored member renamed: %A" r)
        }

        test "File.writeText and File.appendText write the string as it is [D:file-write-text]" {
            runClean "exact text" [
                "let d = Path.newTempDir ()"
                "let f = $\"{d}/a.txt\""
                "File.writeText f \"h\u00e9llo\""
                "if File.size f <> 6B then fail $\"no line ending is added, got {File.size f}\""
                "File.appendText f \" x\\n\""
                "File.appendText f \"y\""
                "if (File.readBytes f |> Str.fromUtf8) <> \"h\u00e9llo x\\ny\" then fail \"appended as it is\""
                "\"piped\" |> File.writeText f"
                "if (File.readBytes f |> Str.fromUtf8) <> \"piped\" then fail \"the file is replaced\""
                "File.appendText $\"{d}/new.txt\" \"made\""
                "if not (File.exists $\"{d}/new.txt\") then fail \"an append makes the file\""
                // a plan records the text whole [D:plan-write-text]
                "let pl = plan (File.writeText f \"in a plan\\n\\nno final newline\")"
                "match pl |> Plan.ops |> Seq.exactlyOne with"
                "| WriteText(_, t) -> if t <> \"in a plan\\n\\nno final newline\" then fail t"
                "| o -> fail (show o)"
                "if (File.readBytes f |> Str.fromUtf8) <> \"piped\" then fail \"a plan writes nothing\""
                "let shown = pl |> Plan.preview |> Str.join \"|\""
                "if not (Str.endsWith \"(27 byte(s) of text)\" shown) then fail shown"
                "let stale () ="
                "    plan"
                "        File.writeText f \"a\""
                "        print (show (File.read f |> Seq.length))"
                "match stale () |> try result with"
                "| Ok _ -> fail \"a read of a path the plan writes is refused\""
                "| Error e -> if not (Str.contains \"plan\" e) then fail e"
                "Plan.apply pl"
                "if (File.readBytes f |> Str.fromUtf8) <> \"in a plan\\n\\nno final newline\" then fail \"apply writes the text as it is\""
                "Dir.deleteAll d"
            ]

            // what a plan has no operation for is refused before anything runs
            for line, said in
                [
                    "File.appendText \"x.txt\" \"a\"", "'File.appendText' is refused inside 'plan'"
                    "File.append \"x.txt\" [\"a\"]", "'File.append' is refused inside 'plan'"
                    "exit 3", "'exit' is refused inside 'plan'"
                    "print (Path.newTempDir ())", "'Path.newTempDir' is refused inside 'plan'"
                ] do
                Expect.stringContains
                    (errorsOf "pl.weir" [ "let _p ="; "    plan"; $"        {line}" ]
                     |> List.map snd
                     |> String.concat "\n")
                    said
                    line

            // a lock is taken for real, and no operation records it
            // [D:plan-unrecorded-writes]
            Expect.stringContains
                (errorsOf "pl.weir" [
                    "let _p ="
                    "    plan"
                    "        within lock \"x.lock\""
                    "            print \"held\""
                 ]
                 |> List.map snd
                 |> String.concat "\n")
                "'within lock' is refused inside 'plan'"
                "within lock"

            // `function`'s own parameter is a binder, not a command
            Expect.isEmpty
                (errorsOf "fn.weir" [
                    "let pure tag (k: list<string>) = k |> Seq.map (function | Regex @\"^#(a)$\" n -> n | x -> x) |> Str.join \".\""
                    "let _p = plan (print (tag [ \"#a\" ]))"
                ])
                "function inside pure and plan"

            for m in [ "writeText"; "appendText" ] do
                let errs =
                    errorsOf "ro.weir" [ "let _x ="; "    readonly"; $"        File.{m} \"x.txt\" \"a\"" ]

                Expect.stringContains
                    (errs |> List.map snd |> String.concat "\n")
                    $"'File.{m}' writes the filesystem"
                    $"readonly refuses File.{m}"
        }

        test
            "weir doc answers what a script can write: operators, primitive types, attributes, retired names [D:weir-doc]" {
            let text (name: string) =
                match Weir.Repl.docAnswer name with
                | Weir.Repl.DocText t -> t
                | Weir.Repl.DocMiss m -> failtest $"{name}: {m}"

            let miss (name: string) =
                match Weir.Repl.docAnswer name with
                | Weir.Repl.DocMiss m -> m
                | Weir.Repl.DocText t -> failtest $"{name} must miss: {t}"

            for name, said in
                [
                    "&&", "boolean and"
                    "||", "boolean or"
                    "==", "equality"
                    "|>", "pipe-apply"
                    "-", "subtraction"
                    "operators", "loosest to tightest"
                    "bool", "`true` or `false`"
                    "seq", "a sequence that may be lazy"
                    "list", "a sequence in memory"
                    "Regex", "A pattern in a `match` arm"
                    "Default", "[<Default v>]"
                    "within tmp", "Each kind's head"
                    "Self", "scriptPath"
                    "<<<", "starts a text block"
                    "heredoc", "starts a text block"
                    "from yaml stream", "`lines |> from yaml stream Deployment`"
                    "try located", "a `Raised` record"
                ] do
                Expect.stringContains (text name) said name

            Expect.stringContains (miss "Seq.filter") "'Seq.where'" "a retired name teaches as the checker does"
            Expect.stringContains (miss "into") "with '>'" "the redirect's former spelling names what replaced it"
            Expect.stringContains (miss "+++") "weir doc operators" "a miss speaks of weir doc"

            match Weir.Repl.docJson "from" with
            | Weir.Repl.DocText t -> Expect.isFalse (t.Contains "#help") "a summary as data speaks of weir doc"
            | Weir.Repl.DocMiss m -> failtest m

            Expect.stringContains (text "apply") "Plan.apply (plan: Plan)" "a bare member with one home answers as it"

            Expect.stringContains
                (miss "parse")
                "it is a member: Duration.parse, Float.parse"
                "a bare member with several homes names them"

            Expect.isFalse ((miss "=>").Contains "Did you mean") "a symbol is no near-miss of a word"

            for q, first in
                [
                    "negation", "not — "
                    "from json", "from json — "
                    "within", "within — "
                    "Seq.map", "Seq.map — "
                ] do
                match Weir.Repl.docFind q with
                | Weir.Repl.DocText t -> Expect.stringStarts t first $"--find {q}: the name leads"
                | Weir.Repl.DocMiss m -> failtest $"--find {q}: {m}"

            match Weir.Repl.docJson "&&" with
            | Weir.Repl.DocText t -> Expect.stringContains t "\"kind\":\"operator\"" "an operator as data"
            | Weir.Repl.DocMiss m -> failtest m
        }
        test "weir doc answers for a member, a module, a form and a keyword, as text and as data [D:weir-doc]" {
            let text (name: string) =
                match Weir.Repl.docAnswer name with
                | Weir.Repl.DocText t -> t
                | Weir.Repl.DocMiss m -> failtestf "%s: %s" name m

            let json (name: string) =
                match Weir.Repl.docJson name with
                | Weir.Repl.DocText t -> System.Text.Json.JsonDocument.Parse(t).RootElement
                | Weir.Repl.DocMiss m -> failtestf "%s: %s" name m

            Expect.stringContains (text "Str.trim") "Drop leading and trailing whitespace" "a member"
            Expect.stringContains (text "Str") "weir doc Str.<member>" "a module points at weir doc, not #help"
            Expect.stringContains (text "") "Forms and keywords:" "alone, the modules and the forms"
            Expect.equal (text "else") (text "if") "a word inside a form answers as its head"

            for KeyValue(word, head) in Weir.Builtins.keywordHeads do
                Expect.isTrue (Map.containsKey head Weir.Builtins.builtinDocs.Value) $"{word} -> {head}"

            let manifest =
                System.Text.Json.JsonDocument
                    .Parse(
                        File.ReadAllText(
                            Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "editors", "grammar-manifest.json")
                        )
                    )
                    .RootElement

            for k in manifest.GetProperty("keywords").EnumerateArray() do
                match Weir.Repl.docAnswer (k.GetString()) with
                | Weir.Repl.DocText _ -> ()
                | Weir.Repl.DocMiss m -> failtestf "the keyword %s has no doc: %s" (k.GetString()) m

            for dir in [ "from"; "to" ] do
                for a in manifest.GetProperty("adapters").GetProperty(dir).EnumerateArray() do
                    Expect.stringContains (text dir) $"`{a.GetString()}`" $"{dir} names {a.GetString()}"

            Expect.equal ((json "Str.trim").GetProperty("kind").GetString()) "member" "a member"
            Expect.equal ((json "Str").GetProperty("members").GetArrayLength() > 10) true "a module carries its members"
            Expect.equal ((json "plan").GetProperty("kind").GetString()) "form" "a form"
            Expect.equal ((json "map").GetProperty("name").GetString()) "Seq.map" "a bare alias is its member"
            Expect.equal ((json "HttpRequest").GetProperty("kind").GetString()) "record" "a type"

            match Weir.Repl.docAnswer "nope", Weir.Repl.docJson "nope", Weir.Repl.docFind "zzzzqq" with
            | Weir.Repl.DocMiss a, Weir.Repl.DocMiss b, Weir.Repl.DocMiss c ->
                for m in [ a; b; c ] do
                    Expect.stringStarts m "weir doc: " "a miss is weir doc's own"
            | other -> failtestf "a miss answered: %A" other
        }

        test
            "readonly reads a request's method from a case, never from a name; a plan under it is walked [D:pure-stage2]" {
            let first (lines: string list) =
                match errorsOf "ro.weir" lines with
                | (line, m) :: _ -> line, m
                | [] -> 0, ""

            let send (m: string) = [
                "let get = Post"
                "let _r ="
                "    readonly"
                $"        Http.send {{ Http.get \"http://127.0.0.1:1/\" with method = {m} }}"
                "print (show get)"
            ]

            for m in [ "get"; "Post"; "Other \"DELETE\"" ] do
                let line, msg = first (send m)
                Expect.equal line 4 m
                Expect.stringContains msg "'Http.send' talks to the network" m

            for m in [ "Get"; "Head"; "Other \"QUERY\""; "Other \"get\"" ] do
                Expect.equal (first (send m)) (0, "") m

            let piped (f: string) (sink: string) = [
                "let setPost r = { r with method = Post }"
                "let _r ="
                "    readonly"
                $"        Http.get \"http://127.0.0.1:1/\" |> {f} |> {sink}"
                "print \"x\""
            ]

            for f in [ "setPost"; "(fun r -> { r with method = Post })" ] do
                for sink in [ "Http.send"; "Http.expect"; "Http.stream" ] do
                    let line, msg = first (piped f sink)
                    Expect.equal line 4 $"{f} {sink}"
                    Expect.stringContains msg $"'{sink}' talks to the network" $"{f} {sink}"

            Expect.equal
                (first [
                    "let _r ="
                    "    readonly"
                    "        \"http://127.0.0.1:1/\" |> Http.get |> Http.send"
                    "print \"x\""
                ])
                (0, "")
                "a constructor at the pipe's end still carries its method"

            for line, word in [ "cd \"/tmp\"", "'cd'"; "print \"x\"", "'print'"; "exit 7", "'exit'" ] do
                let _, msg =
                    first [
                        "let _p ="
                        "    readonly"
                        "        plan"
                        $"            {line}"
                        "            ()"
                    ]

                Expect.stringContains msg word line

            Expect.equal
                (first [
                    "let _p ="
                    "    readonly"
                    "        plan"
                    "            File.write \"/tmp/never.txt\" [ \"x\" ]"
                    "            Dir.create \"/tmp/never-dir\""
                ])
                (0, "")
                "what a plan captures is no mutation"
        }

        test
            "a request's lazy body is read while the plan captures, and a lambda under a plan is not excused [D:plan-apply]" {
            match
                errorsOf "lazy-body.weir" [
                    "let _p ="
                    "    readonly"
                    "        plan"
                    "            let body = [1] |> Seq.map (fun _ -> (File.write \"/tmp/never.txt\" [\"x\"]; \"line\"))"
                    "            let _r = Http.send { Http.post \"http://127.0.0.1:1/\" with body = Lines body }"
                    "            ()"
                ]
            with
            | (4, m) :: _ -> Expect.stringContains m "'File.write' writes the filesystem" "the lambda's write"
            | other -> failtest $"{other}"

            withTempDir "weir-hunt5-lazy" (fun td ->
                let mark = Path.Combine(td, "lazy.txt").Replace("\\", "/")

                runClean "lazy-plan" [
                    "let p ="
                    "    plan"
                    $"        let body = [1] |> Seq.map (fun _ -> (File.write \"{mark}\" [\"x\"]; \"line\"))"
                    "        let _r = Http.send { Http.post \"http://127.0.0.1:1/\" with body = Lines body }"
                    "        ()"
                    "if (Plan.ops p |> Seq.length) <> 2 then fail \"the body's write is an Op of the plan\""
                    "let shown = Plan.preview p |> Str.join \"|\""
                    "if not (Str.contains \"Lines\" shown) then fail shown"
                    $"if File.exists \"{mark}\" then fail \"showing the plan wrote the file\""
                ])
        }

        test "cd is refused inside a plan, by the check and at run time [D:plan-apply]" {
            match errorsOf "cd.weir" [ "let _p ="; "    plan"; "        let _w = cd \"/tmp\""; "        ()" ] with
            | [ (3, m) ] -> Expect.stringContains m "'cd' is refused inside 'plan'" "the check"
            | other -> failtest $"{other}"

            runClean "cd-held" [
                "type H = { go: string -> string }"
                "let h = { go = cd }"
                "let here = pwd"
                "let build () ="
                "    plan"
                "        let _w = h.go \"/\""
                "        ()"
                "let r = build () |> try result"
                "if pwd <> here then fail \"the directory moved\""
                "match r with"
                "| Error m when Str.contains \"'cd' is refused inside 'plan'\" m -> ()"
                "| _ -> fail \"a held cd ran inside a plan\""
                "let q = plan"
                "    within cd \"/\""
                "        File.write \"never.txt\" [ \"x\" ]"
                "if (Plan.ops q |> Seq.length) <> 1 then fail \"within cd still plans\""
            ]
        }

        test "a comprehension's element and a template for's body know their binders [D:interior-arming]" {
            let first (lines: string list) =
                match errorsOf "binder.weir" lines with
                | (line, m) :: _ -> line, m
                | [] -> 0, ""

            for elem in [ "$(git --version)"; "$(git --version | line)" ] do
                for binder in [ "git"; "(git, _)" ] do
                    let line, m =
                        first [ $"let a = [for {binder} in [] -> {elem}]"; "print (show (Seq.length a))" ]

                    Expect.equal line 1 $"{binder} {elem}"
                    Expect.stringContains m "'git' is a weir name, not a program" $"{binder} {elem}"

            let _, cond =
                first [
                    "let a = [for git in [\"x\"] -> if git --version | succeeds then 1 else 2]"
                    "print (show a)"
                ]

            Expect.stringContains cond "'--' is not an operator" "a command condition under the binder is an expression"

            let _, plain = first [ "let a = [for x in [1] -> x + ]"; "print (show a)" ]
            Expect.isFalse (plain.Contains "a for header ends with 'do'") "an element's error is its own"

            let tpl (header: string) (slot: string) = [
                "let items = []"
                "let y = yaml"
                "    labels:"
                $"        {header}"
                $"            {slot}"
                "y |> to yaml |> Seq.iter print"
            ]

            for header, slot in
                [
                    "for git in items", "ran: $($(git --version | line))"
                    "for (git, _n) in items", "ran: $($(git --version | line))"
                    "for git in items", "ran: $(if git --version | succeeds then 1 else 2)"
                ] do
                let line, m = first (tpl header slot)
                Expect.equal line 5 $"{header} / {slot}"

                Expect.isTrue
                    (m.Contains "'git' is a weir name, not a program"
                     || m.Contains "'--' is not an operator")
                    $"{header} / {slot}: {m}"

            Expect.isEmpty
                (errorsOf "forced.weir" (tpl "for git in [\"x\"]" "ran: $($(^true | text))" |> List.tail))
                "the forced head still reaches the program"
        }

        test "an error names the fix: the second message batch [D:fs-reflexes]" {
            let said (lines: string list) =
                diagsIn "msg.weir" lines
                |> List.map (fun d -> d.Message)
                |> String.concat " // "

            for lines, want in
                [
                    [ "type R = { a: Bool }"; "print (show 1)" ], "Did you mean 'bool'?"
                    [ "type R = { a: map<string, int> }"; "print (show 1)" ], "Did you mean 'Map'?"
                    [ "let m = Map.ofPairs [(\"a\", 1)]"; "print (show (Map.get m \"a\"))" ], "the key comes first"
                    [
                        "if Seq.ofList [1; 2] == Seq.ofList [1; 2] then print \"y\" else print \"n\""
                    ],
                    "`Seq.equal a b`"
                    [ "print [1; 2]" ], "Seq.map show"
                    [ "print 10MiB" ], "`print (show x)`"
                    [ "print (show (Int32.parse \"42\"))" ], "`Int.parse`"
                    [ "let xs = 1 :: [2]"; "print (show xs)" ], "`Seq.append [x] xs`"
                    [ "print (show (\"abc\".Length))" ], "`Str.length s`"
                    [ "let double x = x + x"; "print $\"{double 3}\"" ], "it adds ints, floats and strings"
                    [ "print (string 1)" ], "`show x`"
                    [ "[1] |> Seq.length |> ignore" ], "weir has no ignore"
                ] do
                Expect.stringContains (said lines) want (String.concat " / " lines)

            let recSaid = said [ "let rec f x = x"; "print (show (f 1))" ]
            Expect.stringContains recSaid "`Tree.fold`" "rec names the walks"
            Expect.isFalse (recSaid.Contains "unbound variable") "and the name it failed to bind is not reported again"

            let mutSaid = said [ "let mutable x = 1"; "x <- 2" ]
            Expect.stringContains mutSaid "weir has no mutable bindings" "mutable"
            Expect.isFalse (mutSaid.Contains "command not found") "nor read as a command"

            Expect.isFalse
                ((said [ "let g = 1"; "print (show (f 1))" ]).Contains "Did you mean")
                "a one-letter name is offered no neighbour"
        }

        test "a diamond of imports is walked once a module, by a run and by --can" {
            withTempDir "weir-hunt5-diamond" (fun td ->
                let write (name: string) (lines: string list) =
                    File.WriteAllLines(Path.Combine(td, name + ".weir"), lines)

                for s in [ "a"; "b" ] do
                    write $"L0_{s}" [ $"module L0_{s}"; ""; ""; "pub let v : int = 1" ]

                for k in 1..26 do
                    for s in [ "a"; "b" ] do
                        write $"L{k}_{s}" [
                            $"module L{k}_{s}"
                            ""
                            $"import \"./L{k - 1}_a.weir\" as A"
                            $"import \"./L{k - 1}_b.weir\" as B"
                            ""
                            ""
                            "pub let v : int = A.v + B.v"
                        ]

                let entry = [
                    "import \"./L26_a.weir\" as A"
                    "import \"./L26_b.weir\" as B"
                    "if A.v + B.v <> 134217728 then fail \"sum\""
                ]

                let path = Path.Combine(td, "main.weir")
                File.WriteAllLines(path, entry)
                let clock = System.Diagnostics.Stopwatch.StartNew()
                Expect.equal (Weir.Script.run path []) 0 "the diamond runs"
                let _, pairs, _, _, _ = Weir.Analyze.analyzeLines path entry
                let caps = Weir.Can.collect path (Weir.Can.ofChecked pairs)
                Expect.equal (List.length caps) 1 "and can end the run, nothing else"
                Expect.isLessThan clock.Elapsed.TotalSeconds 20.0 "in the time its files take, not its paths")
        }
    ]
