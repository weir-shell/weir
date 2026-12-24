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
            | [ (7, a); (12, b); (17, c) ] ->
                Expect.stringContains a "'f' is an unknown callable" "pure"
                Expect.stringContains b "'f' is an unknown callable" "readonly"
                Expect.stringContains c "'f' is an unknown callable" "a pure inside the arm"
            | other -> failtest $"{other}"
        }

        test "a stream's id is drawn, not counted: a guessed one takes nothing [D:http-stream-handle]" {
            runClean "handles" [
                "let app = fun _rq -> [ \"A\"; \"B\" ] |> Reply.lines 200"
                "let read h = h |> Http.lines |> Str.join \",\""
                "let taken id ="
                "    match { status = 0; headers = []; id = id } |> Http.lines |> Seq.freeze |> try result with"
                "    | Ok _ -> true"
                "    | Error _ -> false"
                "within serve srv handler=app"
                "    let url = $\"http://127.0.0.1:{Server.port srv}/\""
                "    let first = Http.get url |> Http.stream"
                "    let victim = Http.get url |> Http.stream"
                "    if victim.id - first.id == 1 || victim.id < 1000000 then fail \"ids count\""
                "    if [1..200] |> Seq.exists taken then fail \"a counted id took a stream\""
                "    let decoded = [ \"{\\\"status\\\":200,\\\"headers\\\":[],\\\"id\\\":2}\" ] |> from json HttpStream"
                "    if decoded |> Http.lines |> Seq.freeze |> try result |> Result.isOk then fail \"a decoded id\""
                "    match victim |> try result with"
                "    | Ok h -> if read h <> \"A,B\" then fail \"the owner reads, through try too\""
                "    | Error m -> fail m"
                "    if read first <> \"A,B\" then fail \"and the other\""
            ]
        }

        test "a diamond of imports is walked once a module, by a run and by --can" {
            withTempDir "weir-hunt5-diamond" (fun td ->
                let write (name: string) (lines: string list) =
                    File.WriteAllLines(Path.Combine(td, name + ".weir"), lines)

                for s in [ "a"; "b" ] do
                    write $"L0_{s}" [ $"module L0_{s}"; ""; "let v : int"; ""; "let v = 1" ]

                for k in 1..26 do
                    for s in [ "a"; "b" ] do
                        write $"L{k}_{s}" [
                            $"module L{k}_{s}"
                            ""
                            $"import \"./L{k - 1}_a.weir\" as A"
                            $"import \"./L{k - 1}_b.weir\" as B"
                            ""
                            "let v : int"
                            ""
                            "let v = A.v + B.v"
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
