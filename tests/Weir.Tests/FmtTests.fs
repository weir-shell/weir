module FmtTests

// The fmt suites. A suite sits in the file of the area it mostly
// exercises; Tests.fs lists every suite for the runner.

open System.Diagnostics
open System.IO
open Expecto
open Weir.Ast
open Weir.Types
open Weir.Argv
open Weir.Check
open Weir.Eval
open TestPrelude
open ParserTests
open CheckerTests
open EvalTests
open BuiltinsTests
open AdaptersTests
open CliTests

let private indentOfLine (l: string) : int = l.Length - l.TrimStart(' ').Length

// the one formatter entry point the CLI and the LSP share [D:fmt-v1]
let fmtSourceTests =
    testList "fmt: formatSource (CLI and LSP)" [
        test "the shebang rides verbatim, trailing spaces and all" {
            match Weir.Fmt.formatSource "t.weir" "#!/usr/bin/env weir  \nlet x=1\nprint (show x)\n" with
            | Ok(lines, changed) ->
                Expect.equal lines [ "#!/usr/bin/env weir  "; "let x = 1"; "print (show x)" ] "formatted body"
                Expect.isTrue changed "the body changed"
            | Error e -> failtest e
        }
        test "an error names the file's own line under a shebang" {
            match Weir.Fmt.formatSource "t.weir" "#!/usr/bin/env weir\nprint \"a\"\nlet x = <<<\n" with
            | Error e -> Expect.stringContains e "line 3" "counted from the shebang line"
            | Ok r -> failtestf "must refuse: %A" r
        }
        test "an indented first statement under a shebang is refused, not re-indented" {
            match Weir.Fmt.formatSource "t.weir" "#!/usr/bin/env weir\n  print \"a\"\n" with
            | Error _ -> ()
            | Ok r -> failtestf "must refuse as the CLI does: %A" r
        }
        test "a missing final newline is not canonical; CRLF is" {
            match Weir.Fmt.formatSource "t.weir" "let x = 1\nprint (show x)" with
            | Ok(_, changed) -> Expect.isTrue changed "no final newline"
            | Error e -> failtest e

            match Weir.Fmt.formatSource "t.weir" "let x = 1\r\nprint (show x)\r\n" with
            | Ok(lines, changed) ->
                Expect.isFalse changed "CRLF reads as LF"
                Expect.equal lines [ "let x = 1"; "print (show x)" ] ""
            | Error e -> failtest e

            match Weir.Fmt.formatSource "t.weir" "" with
            | Ok(lines, changed) ->
                Expect.isEmpty lines "an empty file"
                Expect.isFalse changed "is canonical"
            | Error e -> failtest e
        }
        test "a bare CR ends a line, as the script reader reads it [D:one-pipeline]" {
            // check/run split \r\n, \n and a bare \r; fmt must see the same
            // lines, or it formats a running file into a failing one
            match
                Weir.Fmt.formatSource
                    "t.weir"
                    "let f x =\n    let y = x\r            + 1\n    y * 10\nprint $\"{f 1}\"\n"
            with
            | Ok(lines, _) ->
                Expect.equal
                    lines
                    [
                        "let f x ="
                        "    let y = x"
                        "        + 1"
                        "    y * 10"
                        "print $\"{f 1}\""
                    ]
                    "the CR line break is a line break"
            | Error e -> failtest e

            match Weir.Fmt.formatSource "t.weir" "print \"a\"\rprint \"b\"\r" with
            | Ok(lines, _) -> Expect.equal lines [ "print \"a\""; "print \"b\"" ] "a CR-only file"
            | Error e -> failtest e

            Expect.equal
                (Weir.ModuleLoader.splitSourceText "a\r\nb\rc\nd\n")
                [ "a"; "b"; "c"; "d"; "" ]
                "the one splitter"
        }
        test "a yaml block whose first line is a deeper comment formats, never crashes [D:yaml-district]" {
            // the comment is invisible to the reader's layout: the block's
            // base is its first code line
            for src in
                [
                    "let y = yaml\n          // note\n    a: 1\nprint (show y)\n"
                    "let y = yaml\n        // note\n    a: 1\nprint (show y)\n"
                ] do
                match Weir.Fmt.formatSource "t.weir" src with
                | Ok(lines, _) -> Expect.equal (lines |> List.item 2) "    a: 1" $"the block keeps its base: {lines}"
                | Error e -> failtest $"{src}: {e}"
        }
        test "a heredoc whose comment line breaks its layout is refused, located — never a crash" {
            match Weir.Fmt.formatSource "t.weir" "let m = <<<\n            //\n    a\nprint m\n" with
            | Error e ->
                Expect.equal
                    e
                    "cannot format: line 3:5: this heredoc line outdents below the block's first line (fix errors first)"
                    "the reader's own error"
            | Ok r -> failtestf "must refuse: %A" r
        }
        test "a match later on its line takes its arms' `|>` continuation [D:fmt-arm-pipe]" {
            let src = [
                "let x = 2"
                "let r = match x with"
                "        | 1 -> \"a\""
                "        | _ -> \"b\""
                "               |> Str.toUpper"
                "print r"
            ]

            match Weir.Fmt.formatLines src with
            | Ok out -> Expect.equal out src "already canonical"
            | Error e -> failtest e
        }
        test "an else between its if and a deeper then-body formats, keeping the parse [D:fmt-depth-model]" {
            match
                Weir.Fmt.formatLines [
                    "let x = 1"
                    "let v ="
                    "    if x > 0 then"
                    "          \"a\""
                    "        else"
                    "        \"b\""
                    "print v"
                ]
            with
            | Ok out ->
                Expect.equal
                    out
                    [
                        "let x = 1"
                        "let v ="
                        "    if x > 0 then"
                        "            \"a\""
                        "        else"
                        "        \"b\""
                        "print v"
                    ]
                    "the then-body steps past the else"
            | Error e -> failtest e
        }
        test "an init file's #session fields seat at 4, however they were indented [D:init-session-fields]" {
            match
                Weir.Fmt.formatSource
                    "init.weir"
                    "#init\n#session {\n      cwd = \"/tmp\"\n    logLevel = \"info\"\n}\nlet  twice x = x * 2\n"
            with
            | Ok(lines, _) ->
                Expect.equal
                    lines
                    [
                        "#init"
                        "#session {"
                        "    cwd = \"/tmp\""
                        "    logLevel = \"info\""
                        "}"
                        "let twice x = x * 2"
                    ]
                    "aligned"
            | Error e -> failtest e
        }
        test "a field with a line that cannot ride along stays where it is [D:init-session-fields]" {
            let src =
                String.concat "\n" [
                    "#init"
                    "#session {"
                    "      prompt = fun () -> match 1 with"
                    "      | 1 -> match 2 with"
                    "        | 2 -> \"A\""
                    "        | _ -> \"B\""
                    "      | _ -> \"C\""
                    "}"
                    "let marker = \"MARKER_LOADED\""
                    ""
                ]

            let errors (text: string) =
                let diags, _, _, _, _ =
                    Weir.Analyze.analyzeLines "init.weir" (Weir.ModuleLoader.splitSourceText text)

                diags |> List.filter (fun d -> d.Severity = "error") |> List.map _.Code

            Expect.isEmpty (errors src) "the source checks"

            match Weir.Fmt.formatSource "init.weir" src with
            | Ok(lines, _) ->
                let text = String.concat "\n" lines + "\n"
                Expect.isEmpty (errors text) $"the formatted init still checks:\n{text}"

                let arms =
                    lines
                    |> List.filter (fun l -> l.TrimStart().StartsWith "|")
                    |> List.map indentOfLine

                Expect.equal (List.length (List.distinct arms)) 2 $"two arm levels stay two:\n{text}"

                match Weir.Fmt.formatSource "init.weir" text with
                | Ok(again, changed) ->
                    Expect.isFalse changed "a fixed point"
                    Expect.equal again lines ""
                | Error e -> failtest e
            | Error e -> failtest e

            // a field whose lines are all deeper than it still seats at 4, as one piece
            match
                Weir.Fmt.formatSource
                    "init.weir"
                    "#init\n#session {\n      paths = [\n          \"/a\"\n          \"/b\"\n      ]\n}\n"
            with
            | Ok(lines, _) ->
                Expect.equal (List.item 2 lines) "    paths = [" "the field"
                Expect.equal (List.item 5 lines) "    ]" "its closer rides by the same amount"
            | Error e -> failtest e
        }
        test "a session block ends where the loader ends it [D:init-session-fields]" {
            let src =
                "#init\nlet _s = <<<\n    #session {\n      cwd = \"/work\"\n      }\u3000\n      target = \"value\"\n      end\n"

            let errors (text: string) =
                let diags, _, _, _, _ =
                    Weir.Analyze.analyzeLines "init.weir" (Weir.ModuleLoader.splitSourceText text)

                diags |> List.filter (fun d -> d.Severity = "error") |> List.map _.Code

            match Weir.Fmt.formatSource "init.weir" src with
            | Ok(lines, _) ->
                let text = String.concat "\n" lines + "\n"
                Expect.equal (errors text) (errors src) $"fmt adds no error:\n{text}"

                let rel (ls: string list) =
                    let at (frag: string) =
                        ls |> List.find (fun l -> l.Contains frag) |> indentOfLine

                    at "end" - at "target"

                Expect.equal
                    (rel lines)
                    (rel (Weir.ModuleLoader.splitSourceText src))
                    "the text block's lines keep their offsets"
            | Error _ -> ()
        }
        test "fmt keeps a command's argv whichever way its head reads [D:fmt-argv-verbatim]" {
            for line in
                [
                    "sort a+b"
                    "head a+b"
                    "find a=b"
                    "join a<>b"
                    "cd a+b"
                    "cd a=b"
                    "^$(echo p1+p2 |> Seq.exactlyOne) outer"
                    "let x = ^$(echo p1+p2 |> Seq.exactlyOne) outer"
                ] do
                match Weir.Fmt.formatLines [ line ] with
                | Ok out -> Expect.equal out [ line ] $"kept as written: {line}"
                | Error e -> failtest $"{line}: {e}"

            match Weir.Fmt.formatLines [ "let n = 1+2"; "let ys = xs|>Seq.map (fun x -> x+1)" ] with
            | Ok out ->
                Expect.equal out [ "let n = 1 + 2"; "let ys = xs |> Seq.map (fun x -> x + 1)" ] "expressions still pad"
            | Error e -> failtest e
        }
        test "the end of a line that ends inside a string is the string's [D:fmt-data-ends]" {
            match Weir.Fmt.formatSource "t.weir" "let s = \"a  \n    b\"\nlet n = 1  \nprint $\"{s}{n}\"\n" with
            | Ok(lines, changed) ->
                Expect.equal
                    lines
                    [ "let s = \"a  "; "    b\""; "let n = 1"; "print $\"{s}{n}\"" ]
                    "the string keeps its two spaces; the space after code goes"

                Expect.isTrue changed "line 3 changed"
            | Error e -> failtest e

            for opener in [ "@\""; "$\""; "\"\"\"" ] do
                let closer = if opener.EndsWith "\"\"\"" then "\"\"\"" else "\""
                let src = $"let s = {opener}a\t \n      b{closer}\nprint s\n"

                match Weir.Fmt.formatSource "t.weir" src with
                | Ok(lines, _) -> Expect.equal (List.head lines) $"let s = {opener}a\t " $"kept: {opener}"
                | Error e -> failtest $"{opener}: {e}"
        }
        test "a line of any white space is blank to fmt, as it is to the reader [D:one-pipeline]" {
            let read (ls: string list) =
                match ls |> List.mapi (fun i l -> i + 1, l) |> Weir.Assemble.assemble with
                | Ok lls -> lls |> List.map (fun ll -> ll.Text)
                | Error e -> failtest e

            for blank in [ "\u00A0"; "\u3000"; "\u000B"; "\u000C"; "\u2028"; "  \u00A0 " ] do
                for body in
                    [
                        [ "let s = <<<"; "      a"; blank; "      // c"; "      b"; "print (show s)" ]
                        [ "let d = yaml"; "    k: |"; "      a"; blank; "      // c"; "print (show d)" ]
                    ] do
                    match Weir.Fmt.formatSource "t.weir" (String.concat "\n" body + "\n") with
                    | Ok(lines, _) ->
                        Expect.equal
                            (read lines)
                            (read body)
                            $"the value is the one written (blank U+{int blank[blank.Length / 2]:X4})"

                        match Weir.Fmt.formatSource "t.weir" (String.concat "\n" lines + "\n") with
                        | Ok(_, changed) -> Expect.isFalse changed "a fixed point"
                        | Error e -> failtest e
                    | Error e -> failtest e
        }
        test "weir fmt replaces the file in one step: mode, link and BOM survive, no temp is left [D:write-integrity]" {
            withTempDir "weir-fmt-atomic" (fun d ->
                let real = Path.Combine(d, "real.weir")
                let link = Path.Combine(d, "link.weir")

                File.WriteAllBytes(
                    real,
                    Array.append [| 0xEFuy; 0xBBuy; 0xBFuy |] "#!/usr/bin/env weir\nlet x=1\nprint (show x)\n"B
                )

                if not (System.OperatingSystem.IsWindows()) then
                    File.SetUnixFileMode(
                        real,
                        UnixFileMode.UserRead
                        ||| UnixFileMode.UserWrite
                        ||| UnixFileMode.UserExecute
                        ||| UnixFileMode.GroupRead
                    )

                    File.CreateSymbolicLink(link, real) |> ignore

                let target = if System.OperatingSystem.IsWindows() then real else link
                Expect.equal (Weir.Fmt.formatFile false target) 0 "formatted"

                Expect.equal
                    (File.ReadAllBytes real)
                    (Array.append [| 0xEFuy; 0xBBuy; 0xBFuy |] "#!/usr/bin/env weir\nlet x = 1\nprint (show x)\n"B)
                    "the BOM and the new text"

                if not (System.OperatingSystem.IsWindows()) then
                    Expect.isNotNull (FileInfo(link).LinkTarget) "the link is still a link"

                    Expect.equal
                        (File.GetUnixFileMode real)
                        (UnixFileMode.UserRead
                         ||| UnixFileMode.UserWrite
                         ||| UnixFileMode.UserExecute
                         ||| UnixFileMode.GroupRead)
                        "the script keeps its mode"

                Expect.equal
                    (Directory.GetFiles d |> Array.map Path.GetFileName |> Array.sort |> List.ofArray)
                    (if System.OperatingSystem.IsWindows() then
                         [ "real.weir" ]
                     else
                         [ "link.weir"; "real.weir" ])
                    "no temp file is left beside it"

                // a read-only script is refused, as an in-place write refused it
                let ro = Path.Combine(d, "ro.weir")
                File.WriteAllText(ro, "let y=2\nprint (show y)\n")

                if not (System.OperatingSystem.IsWindows()) then
                    File.SetUnixFileMode(ro, UnixFileMode.UserRead)

                    let writable =
                        try
                            (use _f = new FileStream(ro, FileMode.Open, FileAccess.Write)
                             ())

                            true
                        with _ ->
                            false

                    if not writable then
                        Expect.equal (Weir.Fmt.formatFile false ro) 2 "permission denied"
                        Expect.equal (File.ReadAllText ro) "let y=2\nprint (show y)\n" "left as it was"

                    File.SetUnixFileMode(ro, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

                File.Delete ro)
        }
        test "one analysis spends a bounded amount on suggestions, and reports every error [D:hint-bounds]" {
            let n = 3000

            let lines =
                [ for i in 1..n -> $"let value{i} = {i}" ]
                @ [ for i in 1..n -> $"print valu{i}" ]

            let diags, _, _, _, _ = Weir.Analyze.analyzeLines "big.weir" lines
            let errors = diags |> List.filter (fun d -> d.Severity = "error")
            Expect.equal (List.length errors) n "every unbound name is reported"
            Expect.stringContains (List.head errors).Message "Did you mean" "the first ones carry their suggestion"

            Expect.isFalse
                ((List.last errors).Message.Contains "Did you mean")
                "past the budget an error keeps its message only"

            // the next analysis starts with its own budget, and outside one there is none
            let again, _, _, _, _ =
                Weir.Analyze.analyzeLines "small.weir" [ "let value = 1"; "print valu" ]

            Expect.stringContains
                (again |> List.map _.Message |> String.concat "\n")
                "Did you mean 'value'"
                "a fresh budget"

            Expect.equal
                (Weir.Types.didYouMean "nmae" [ "name" ])
                ". Did you mean 'name'?"
                "unbounded outside an analysis"
        }
        test "a validated type that holds itself is refused where it is declared [D:validated-no-self]" {
            for body in
                [
                    [ "type Cli = { v: V }"; "let cli = Args.load Cli"; "print $\"{cli}\"" ]
                    [
                        "type Row = { v: V }"
                        "let rows = [\"v\"; \"x\"] |> from csv Row"
                        "print $\"{rows |> Seq.length}\""
                    ]
                    [ "type Cfg = { V: V }"; "let cfg = Env.load Cfg"; "print $\"{cfg}\"" ]
                ] do
                let diags, _, _, _, _ =
                    Weir.Analyze.analyzeLines "v.weir" ([ "type V = V of V"; "    validate s = ()" ] @ body)

                Expect.isTrue
                    (diags
                     |> List.exists (fun d -> d.Severity = "error" && d.Line = 2 && d.Message.Contains "holds itself"))
                    $"the declaration is refused: {diags |> List.map _.Message}"
        }
        test "long runs format in one pass [D:single-pass-scans]" {
            let docs =
                [ for i in 1..30000 -> $"  /// line {i}" ] @ [ "let x = 1"; "print (show x)" ]

            match Weir.Fmt.formatLines docs with
            | Ok out ->
                Expect.equal (List.head out) "/// line 1" "every doc line takes the anchor of the code below"
                Expect.equal (List.item 29999 out) "/// line 30000" "the last one too"
            | Error e -> failtest e

            let depth = 1500

            let nested = [
                "let x = " + String.replicate depth "["
                String.replicate depth "["
                "1"
                String.replicate depth "]"
                String.replicate depth "]"
            ]

            match Weir.Fmt.formatLines nested with
            | Ok out -> Expect.equal (List.length out) 5 "a deep bracket stack is walked once per line"
            | Error _ -> ()

            // a bracket closed and reopened on one line keeps its place in the layout
            let src = [ "let f = g (fun x ->"; "    x) (fun y ->"; "    y)"; "print (show f)" ]

            match Weir.Fmt.formatLines src with
            | Ok out -> Expect.equal out src "unchanged"
            | Error e -> failtest e
        }
        test "a misplaced directive refuses fmt with check's message, not a parser dump [D:directive-diagnostic]" {
            match Weir.Fmt.formatSource "t.weir" "print \"a\"\n#sig git\n" with
            | Error e ->
                Expect.equal
                    e
                    "cannot format: line 2:1: misplaced directive: #sig — #sig lines belong at the file head, before any code, comment or blank line (fix errors first)"
                    "the directive message"
            | Ok r -> failtestf "must refuse: %A" r
        }
        test "only parser whitespace is trimmed: U+3000/U+2028/U+FEFF are tokens and stay" {
            for tail in [ "\u3000"; "\u2028"; "\uFEFF" ] do
                match Weir.Fmt.formatSource "t.weir" ("print \"a\"" + tail + "\n") with
                | Ok(lines, _) -> Expect.equal lines [ "print \"a\"" + tail ] $"kept: U+{int tail[0]:X4}"
                | Error _ -> () // a refusal also leaves the file as it is
        }
        test "a layout that would not settle is refused, never flip-flopped" {
            match Weir.Fmt.formatLines [ "match {((}"; "| _ -> 1" ] with
            | Error e -> Expect.stringContains e "does not settle" "named"
            | Ok out ->
                match Weir.Fmt.formatLines out with
                | Ok again -> Expect.equal again out "if accepted, a fixed point"
                | Error e -> failtestf "accepted once, refused after: %s" e
        }
        // [D:fmt-v1] [D:body-blanks]
        test "a formatted file ends in exactly one newline — trailing blank lines go" {
            for src in
                [
                    "print \"a\"\n\n\n"
                    "print \"a\"\n  \n\n"
                    "#!/usr/bin/env weir\nprint \"a\"\n\n"
                ] do
                match Weir.Fmt.formatSource "t.weir" src with
                | Ok(lines, changed) ->
                    Expect.isTrue changed "trailing blanks are not canonical"
                    Expect.notEqual (List.last lines) "" "no blank last line"

                    match Weir.Fmt.formatSource "t.weir" (String.concat "\n" lines + "\n") with
                    | Ok(again, changedAgain) ->
                        Expect.equal again lines "idempotent"
                        Expect.isFalse changedAgain "canonical once formatted"
                    | Error e -> failtest e
                | Error e -> failtest e
        }
        // [D:fmt-blank-file]
        test "a blank-only file formats to one line break, which is canonical; an empty file stays empty" {
            for src in [ "\n\n"; "  \n\n\n"; "\r\n\r\n"; "   " ] do
                match Weir.Fmt.formatSource "t.weir" src with
                | Ok(lines, changed) ->
                    Expect.isTrue changed $"%A{src} is not canonical"
                    let out = Weir.Fmt.formattedText src lines
                    Expect.equal out (if src.Contains "\r\n" then "\r\n" else "\n") "one line break, the file's own"

                    match Weir.Fmt.formatSource "t.weir" out with
                    | Ok(_, changedAgain) -> Expect.isFalse changedAgain "canonical once formatted"
                    | Error e -> failtest e
                | Error e -> failtest e

            Expect.equal (Weir.Fmt.formattedText "print 1\n" [ "print 1" ]) "print 1\n" "the lines, one final newline"
        }
        // [D:fmt-parse-gate]
        test "a file check cannot parse is refused, located — a yaml district too" {
            for src, at in
                [
                    "let d = yaml\n    a: [1\n    b:  2\nprint (show d)\n", "line 2:"
                    "let x = (1 +\nprint  x\n", "line 1:"
                    "let x =  1 +* 2\n", "line 1:"
                ] do
                match Weir.Fmt.formatSource "t.weir" src with
                | Error e ->
                    Expect.stringContains e "cannot format" "refused"
                    Expect.stringContains e at "located"
                | Ok r -> failtestf "must refuse an unparseable file: %A" r
        }
        // [D:fmt-respace] [D:content-bytes]
        test "respace never touches heredoc content or a line inside a multi-line hole" {
            let keeps (src: string list) =
                match Weir.Fmt.formatLines src with
                | Ok out -> Expect.equal out src "unchanged"
                | Error e -> failtest e

            keeps [ "let a = 1"; "let s = $<<<"; "    x {a}  q"; "    y  {a}"; "print s" ]
            keeps [ "let a = 1"; "let s = $$<<<"; "    y  {a}"; "print s" ]
            keeps [ "let a = 1"; "let s = $\"x{a +"; "    1}  y{a}  z\""; "print s" ]

            match Weir.Fmt.formatLines [ "let a = 1"; "let s = $\"x{"; "  a  }y{a}\""; "print s" ] with
            | Ok out ->
                Expect.equal out [ "let a = 1"; "let s = $\"x{"; "    a  }y{a}\""; "print s" ] "re-indented only"

                match Weir.Fmt.formatLines out with
                | Ok again -> Expect.equal again out "idempotent"
                | Error e -> failtest e
            | Error e -> failtest e
        }
    ]

// inside an open bracket fmt shifts, never re-levels [D:fmt-bracket-shift]
let fmtBracketShiftTests =
    // formats, asserts the expected layout, then that fmt is the identity
    // on its own output (formatLines' safety check pins the parse)
    let fmtTo (input: string list) (expected: string list) =
        match Weir.Fmt.formatLines input with
        | Ok out ->
            Expect.equal out expected "layout"

            match Weir.Fmt.formatLines out with
            | Ok again -> Expect.equal again out "idempotent"
            | Error e -> failtest e
        | Error e -> failtest e

    let keeps (input: string list) = fmtTo input input

    testList "fmt: bracket layout shifts, never re-levels" [
        test "a |> continuing an arm at its body column keeps that column [D:fmt-arm-pipe]" {
            keeps [ "match 5 with"; "| n -> n"; "       |> print" ]

            keeps [
                "let r = (match 5 with"
                "         | n -> n"
                "                |> show)"
                "print r"
            ]
        }
        test "a |> closing a match stays at the arm column wherever the match sits [D:match-pipe-inline]" {
            keeps [
                "let g t = match t with"
                "          | 1 -> 10"
                "          | _ -> 0"
                "          |> (fun v -> v + 1)"
                "          |> show"
                "print (g 1)"
            ]

            fmtTo [
                "let g t = match t with"
                "    | 1 -> 10"
                "    | _ -> 0"
                "    |> (fun v -> v + 1)"
                "print (g 1)"
            ] [
                "let g t = match t with"
                "          | 1 -> 10"
                "          | _ -> 0"
                "          |> (fun v -> v + 1)"
                "print (g 1)"
            ]

            fmtTo [
                "let g t ="
                "    match t with"
                "      | 1 -> 10"
                "      | _ -> 0"
                "      |> (fun v -> v + 1)"
                "print (g 1)"
            ] [
                "let g t ="
                "    match t with"
                "    | 1 -> 10"
                "    | _ -> 0"
                "    |> (fun v -> v + 1)"
                "print (g 1)"
            ]

            // an outer arm after a nested match's closing pipe returns to its own set
            keeps [
                "let z t u = match t with"
                "            | 1 -> match u with"
                "                   | 1 -> 100"
                "                   | _ -> 200"
                "                   |> (fun v -> v + 1)"
                "            | _ -> 0"
                "            |> (fun v -> v + 1)"
                "print (z 1 1)"
            ]
        }
        test "a re-indented arm carries its |> continuations with its body [D:fmt-arm-pipe]" {
            fmtTo [
                "let f v ="
                "  match v with"
                "  | n -> n + 1"
                "         |> show"
                "print (f 2)"
            ] [
                "let f v ="
                "    match v with"
                "    | n -> n + 1"
                "           |> show"
                "print (f 2)"
            ]

            keeps [
                "let x ="
                "    match 5 with"
                "    | 1 -> \"one\""
                "    | n -> show n"
                "           |> Str.toUpper"
                "           |> Str.trim"
                "print x"
            ]
        }
        test "F1: a multi-line value inside a record entry keeps its layout" {
            keeps [
                "let step st line ="
                "    { A = not st.A"
                "      Kept ="
                "        (if st.A then"
                "             st.Kept"
                "         else"
                "             $\"{st.Kept}\\n{line}\") }"
            ]
        }
        test "F2: lines inside an open paren keep their paren-aligned columns" {
            keeps [
                "let s ="
                "    (if true then"
                "         \"a\""
                "     else"
                "         \"b\")"
            ]

            keeps [
                "let burned ="
                "    (File.read \"ci/release-burned.yaml\""
                "     |> from yaml {| burned: seq<{| tag: string; reason: string |}> |})"
                "        .burned"
                "    |> Seq.toList"
            ]
        }
        test "a record inside a list keeps its entry's multi-line value" {
            keeps [
                "let xs ="
                "    [ { A = true"
                "        Kept ="
                "          (if true then"
                "               \"x\""
                "           else"
                "               \"y\") }"
                "      { A = false; Kept = \"z\" } ]"
            ]
        }
        test "a record inside a paren keeps its layout" {
            keeps [
                "let r ="
                "    ({ A = 1"
                "       B ="
                "         (if true then"
                "              2"
                "          else"
                "              3) })"
            ]
        }
        test "a Stroustrup entry's continuation keeps its depth" {
            keeps [ "let x = {"; "    A ="; "        1"; "    B = 2"; "}" ]
        }
        test "when the opener moves, the inside shifts by the same amount" {
            fmtTo [
                "let s ="
                "      (if true then"
                "           \"a\""
                "       else"
                "           \"b\")"
            ] [
                "let s ="
                "    (if true then"
                "         \"a\""
                "     else"
                "         \"b\")"
            ]

            fmtTo [ "let xs ="; "      [ [ 1"; "          2 ]"; "        [ 3 ] ]" ] [
                "let xs ="
                "    [ [ 1"
                "        2 ]"
                "      [ 3 ] ]"
            ]

            fmtTo [
                "let step st line ="
                "      { A = not st.A"
                "        Kept ="
                "          (if st.A then"
                "               st.Kept"
                "           else"
                "               \"x\") }"
            ] [
                "let step st line ="
                "    { A = not st.A"
                "      Kept ="
                "        (if st.A then"
                "             st.Kept"
                "         else"
                "             \"x\") }"
            ]
        }
        test "a pulled-back `(match` arm carries its body with it [D:fmt-match-arms]" {
            fmtTo [
                "let f x ="
                "    match x with"
                "    | Some n ->"
                "        (match n with"
                "            | 1 ->"
                "                \"a\""
                "            | _ -> \"b\")"
                "    | None -> \"c\""
            ] [
                "let f x ="
                "    match x with"
                "    | Some n ->"
                "        (match n with"
                "         | 1 ->"
                "             \"a\""
                "         | _ -> \"b\")"
                "    | None -> \"c\""
            ]
        }
        test "a line after a closed paren levels past the paren's lines" {
            keeps [
                "let r ="
                "    if true then"
                "        1"
                "    else"
                "        (r.body"
                "            |> from json {| runs: seq<{| id: int |}> |})"
                "                .runs"
                "        |> Seq.length"
            ]
        }
    ]

let fmtMatchTests =
    testList "fmt: match arm alignment" [
        test "arms align under the m (the drift pull)" {
            match
                Weir.Fmt.formatLines [
                    "let category ="
                    "    match 3 with"
                    "        | s when s > 2 -> \"big\""
                    "        | _ -> \"small\""
                ]
            with
            | Ok lines ->
                Expect.equal lines[2] "    | s when s > 2 -> \"big\"" ""
                Expect.equal lines[3] "    | _ -> \"small\"" ""
            | Error e -> failtest e
        }
        test "nested matches align to their own m; the outer arm returns" {
            match
                Weir.Fmt.formatLines [
                    "let deep ="
                    "    match 1 with"
                    "        | 1 ->"
                    "            match 2 with"
                    "                | 2 -> \"a\""
                    "                | _ -> \"b\""
                    "        | _ -> \"c\""
                ]
            with
            | Ok lines ->
                Expect.equal lines[2] "    | 1 ->" "outer arm at outer m"
                Expect.equal lines[4] "        | 2 -> \"a\"" "inner arm at inner m"
                Expect.equal lines[6] "    | _ -> \"c\"" "outer resumes after inner closes"
            | Error e -> failtest e
        }
        test "a parenthesized match aligns its arms under the m, not the line indent [D:fmt-match-arms]" {
            // `(match …` — the `m` sits one past the `(`, so the arms align at
            // that column (9 here), not at the block-depth column (12) the
            // old `piece.StartsWith \"match \"` check produced by missing the `(`
            match
                Weir.Fmt.formatLines [
                    "let f x ="
                    "    match x with"
                    "    | Some n ->"
                    "        (match n with"
                    "            | 1 -> \"a\""
                    "            | _ -> \"b\")"
                    "    | None -> \"c\""
                ]
            with
            | Ok lines ->
                Expect.equal lines[3] "        (match n with" "the parenthesized match head"
                Expect.equal lines[4] "         | 1 -> \"a\"" "inner arm under the m (col 9), not col 12"
                Expect.equal lines[5] "         | _ -> \"b\")" "inner arm under the m"
                Expect.equal lines[6] "    | None -> \"c\"" "outer arm resumes"
            | Error e -> failtest e
        }
        test "union cases and chain stages are not arms" {
            match Weir.Fmt.formatLines [ "type Cmd ="; "    | First of int"; "    | Second" ] with
            | Ok lines -> Expect.equal lines[1] "    | First of int" "union case untouched"
            | Error e -> failtest e

            match
                Weir.Fmt.formatLines [
                    "let r ="
                    "    match 1 with"
                    "    | 1 ->"
                    "        sh -c \"echo one\""
                    "        | complete"
                    "    | _ -> 0"
                ]
            with
            | Ok lines ->
                Expect.equal lines[4] "        | complete" "arm-body chain stage keeps its depth"
                Expect.equal lines[5] "    | _ -> 0" "the next arm still aligns"
            | Error e -> failtest e
        }
        test "col-0 statement match arms stay at column 0" {
            match Weir.Fmt.formatLines [ "match 1 with"; "| 1 -> print \"a\""; "| _ -> print \"b\"" ] with
            | Ok lines -> Expect.equal lines[1] "| 1 -> print \"a\"" ""
            | Error e -> failtest e
        }
    ]

let fmtStroustrupTests =
    testList "fmt: Stroustrup brackets" [
        test "dangling opener: a CONSISTENT group canonicalizes to +4" {
            // misaligned groups are assembly errors now [D:field-alignment]
            match
                Weir.Fmt.formatLines [ "type Ctx = {"; "        Subdir: string"; "        Repo: string"; "    }" ]
            with
            | Ok lines ->
                Expect.equal lines[1] "    Subdir: string" ""
                Expect.equal lines[2] "    Repo: string" ""
                Expect.equal lines[3] "}" "closer returns to the opener line"
            | Error e -> failtest e
        }
        test "misaligned fields are an assembly error, not an fmt repair" {
            match Weir.Fmt.formatLines [ "type Ctx = {"; "        Subdir: string"; "      Repo: string"; "    }" ] with
            | Error e -> Expect.stringContains e "indented off its siblings" ""
            | Ok _ -> failtest "expected the alignment error"
        }
        test "with-header takes Stroustrup rules" {
            match Weir.Fmt.formatLines [ "let c2 = { c with"; "        Repo = \"r2\""; "}" ] with
            | Ok lines ->
                Expect.equal lines[1] "    Repo = \"r2\"" ""
                Expect.equal lines[2] "}" ""
            | Error e -> failtest e
        }
        test "inline opener: aligned input is fmt-stable (both styles accepted)" {
            match Weir.Fmt.formatLines [ "let target ="; "    { Name = \"a\""; "      Bp = \"b\" }" ] with
            | Ok lines -> Expect.equal lines[2] "      Bp = \"b\" }" "brace+2 stable"
            | Error e -> failtest e
        }
        test "nested Stroustrup: inner opener indents from its own line" {
            match Weir.Fmt.formatLines [ "let xs = ["; "    {"; "            A = 1"; "    }"; "]" ] with
            | Ok lines ->
                Expect.equal lines[1] "    {" "inner opener is an element"
                Expect.equal lines[2] "        A = 1" "inner entries +4 from the inner opener"
                Expect.equal lines[3] "    }" "inner closer at the inner opener's indent"
                Expect.equal lines[4] "]" "outer closer at the head"
            | Error e -> failtest e
        }
    ]

let fmtTests =
    testList "Formatter" [
        test "normalizes structural indentation to 4 per depth" {
            match Weir.Fmt.formatLines [ "let x ="; "      let a = 1"; "      a + 1" ] with
            | Ok fmt -> Expect.equal fmt [ "let x ="; "    let a = 1"; "    a + 1" ] ""
            | Error e -> failtest e
        }
        test "nested blocks and pipes canonicalize together" {
            match
                Weir.Fmt.formatLines [ "let x ="; "  let a ="; "        [1; 2]"; "        |> Seq.sum"; "  a + 1" ]
            with
            | Ok fmt ->
                Expect.equal
                    fmt
                    [
                        "let x ="
                        "    let a ="
                        "        [1; 2]"
                        "        |> Seq.sum"
                        "    a + 1"
                    ]
                    ""
            | Error e -> failtest e
        }
        test "column-0 pipe style is preserved" {
            match Weir.Fmt.formatLines [ "git branch"; "| Seq.map Str.trim" ] with
            | Ok fmt -> Expect.equal fmt [ "git branch"; "| Seq.map Str.trim" ] ""
            | Error e -> failtest e
        }
        test "trailing whitespace stripped; comments verbatim" {
            match Weir.Fmt.formatLines [ "// aligned comment  "; "let x = 1   // tail  " ] with
            | Ok fmt -> Expect.equal fmt [ "// aligned comment"; "let x = 1   // tail" ] ""
            | Error e -> failtest e
        }
        test "idempotent" {
            let src = [ "let x ="; "  let a = 1"; "  a + 1"; ""; "print $\"{x}\"" ]

            match Weir.Fmt.formatLines src with
            | Ok once ->
                match Weir.Fmt.formatLines once with
                | Ok twice -> Expect.equal twice once "format twice = format once"
                | Error e -> failtest e
            | Error e -> failtest e
        }
        test "invalid files are refused, not mangled" {
            match Weir.Fmt.formatLines [ "let x ="; "    let a = 1" ] with
            | Error msg ->
                Expect.stringContains msg "cannot format" "assembler error surfaces"
                // located as a parse refusal is [D:assembly-col]
                Expect.stringContains msg "cannot format: line 2:5: this let needs a body" "line:col"
            | Ok _ -> failtest "expected refusal"
        }
    ]

let fmtRecordTests =
    testList "fmt: record field alignment" [ // misaligned fields ERROR at assembly [D:field-alignment] —
        // fmt owns no repair job
        test "field drift is an assembly error (the repair job retired)" {
            match
                Weir.Fmt.formatLines [
                    "let target ="
                    "    { Name = \"a\""
                    "        BicepPath = \"b\""
                    "        Env = \"c\" }"
                ]
            with
            | Error e -> Expect.stringContains e "indented off its siblings" ""
            | Ok _ -> failtest "expected the alignment error"
        }
        test "nested record fields align under the inner brace" {
            // the inner anchor is V's column (13); W aligned there is
            // legal and fmt-stable [D:field-alignment]
            match
                Weir.Fmt.formatLines [
                    "let o ="
                    "    { Name = \"x\""
                    "      In = { V = 1"
                    "             W = 2 } }"
                ]
            with
            | Ok lines -> Expect.equal (lines[3].TrimEnd()) (String.replicate 13 " " + "W = 2 } }") ""
            | Error e -> failtest e
        }
        test "an update header anchors on its first FIELD, not the source [D:field-alignment]" {
            let asm lines =
                Weir.Assemble.assemble (lines |> List.mapi (fun i l -> i + 1, l))

            match asm [ "let c = { d with host = \"x\""; "                 port = 2 }" ] with
            | Ok [ ll ] -> Expect.stringContains ll.Text "port = 2" "one statement, aligned under host"
            | other -> failtest $"expected one statement: %A{other}"

            match asm [ "let c = { d with host = \"x\""; "          port = 2 }" ] with
            | Error e -> Expect.stringContains e "they sit at column 17" "under the source is off the field"
            | Ok _ -> failtest "aligned under the source must refuse"

            // a source with parens and a string still finds its `with`
            match
                asm [
                    "let c = { (pick \"a with b\") with host = \"x\""
                    "                                 port = 2 }"
                ]
            with
            | Ok [ _ ] -> ()
            | other -> failtest $"expected one statement: %A{other}"

            // `match … with` inside a field value is not a header
            match asm [ "let r = { a = match x with"; "              | _ -> 1"; "          b = 2 }" ] with
            | Ok _ -> ()
            | Error e -> failtest e
        }
    ]
