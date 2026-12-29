module ListKind

// list<T> and seq<T> [D:list-type]: what is in memory reads `list`, what
// may be lazy reads `seq`, and a sequence function gives back the kind it
// was given — in the types and at run time

open System.IO
open Expecto
open Weir.Types
open Weir.Eval
open TestPrelude

let private ty (input: string) : string = formatTy (checkOk input).Ty

let private errorsOf (name: string) (lines: string list) =
    diagsIn name lines
    |> List.filter (fun d -> d.Severity = "error")
    |> List.map _.Message

let private runClean (label: string) (lines: string list) =
    withTempDir "weir-listkind" (fun td ->
        let path = Path.Combine(td, "s.weir")
        File.WriteAllLines(path, lines)
        Expect.isEmpty (errorsOf path lines) $"{label}: checks"
        Expect.equal (Weir.Script.run path []) 0 $"{label}: the self-checking script runs clean")

[<Tests>]
let listKindTests =
    testSequenced
    <| testList "list and seq [D:list-type]" [
        test "the source decides: brackets and the two doors" {
            for input, want in
                [
                    "[1; 2]", "list<int>"
                    "[for x in [1; 2] -> x * 2]", "list<int>"
                    "[1..3]", "list<int>"
                    "[0..2..10]", "list<int>"
                    "Seq.range 1 1 3", "seq<int>"
                    "Seq.initInfinite (fun i -> i)", "seq<int>"
                    "Seq.range 1 1 3 |> Seq.toList", "list<int>"
                    "[1; 2] |> Seq.ofList", "seq<int>"
                    "Str.split \",\" \"a,b\"", "list<string>"
                    "Map.ofPairs [(\"a\", 1)] |> Map.keys", "list<string>"
                    "Seq.replicate 2 \"x\"", "list<string>"
                ] do
                Expect.equal (ty input) want input
        }
        test "a transformer keeps the kind; two sequences read are a list only when both are" {
            for input, want in
                [
                    "[1; 2] |> Seq.map (fun x -> x + 1)", "list<int>"
                    "Seq.range 1 1 3 |> Seq.map (fun x -> x + 1)", "seq<int>"
                    "[3; 1] |> Seq.where (fun x -> x > 1) |> Seq.sortBy (fun x -> x) |> Seq.take 1", "list<int>"
                    "Seq.range 1 1 3 |> Seq.where (fun x -> x > 1) |> Seq.rev", "seq<int>"
                    "Seq.append [1] [2]", "list<int>"
                    "Seq.append [1] (Seq.range 1 1 2)", "seq<int>"
                    "Seq.zip [1] (Seq.range 1 1 2)", "seq<int * int>"
                    "[[1]; [2]] |> Seq.concat", "list<int>"
                    "[Seq.range 1 1 2] |> Seq.concat", "seq<int>"
                    "[1] |> Seq.collect (fun x -> [x; x])", "list<int>"
                    "[1] |> Seq.collect (fun x -> Seq.range 1 1 x)", "seq<int>"
                    "[1; 2; 3] |> Seq.chunkBySize 2", "list<list<int>>"
                    "Seq.range 1 1 3 |> Seq.chunkBySize 2", "seq<list<int>>"
                    "[1; 2] |> Seq.groupBy (fun x -> x)", "list<int * list<int>>"
                ] do
                Expect.equal (ty input) want input
        }
        test "a function over sequences keeps the kind too — inferred, never written" {
            Expect.equal (ty "let f xs = xs |> Seq.map (fun x -> x + 1) in f") "seq<int> -> seq<int>" "its own type"
            Expect.equal (ty "let f xs = xs |> Seq.map (fun x -> x + 1) in f [1]") "list<int>" "given a list"

            Expect.equal
                (ty "let f xs = xs |> Seq.map (fun x -> x + 1) in f (Seq.range 1 1 2)")
                "seq<int>"
                "given a seq"

            // a written seq<T> is a sequence of either kind
            Expect.equal
                (ty "let f (xs: seq<int>) : seq<int> = xs |> Seq.where (fun x -> x > 0) in f [1]")
                "list<int>"
                "an annotated one keeps it"

            Expect.equal (ty "let f xs = xs |> Seq.map (fun x -> x + 1) |> Seq.toList in f") "seq<int> -> list<int>" ""
        }
        test "list<T> demands a list: a seq is refused, and the demand is inferred through a helper" {
            Expect.equal
                (checkErr "let f (xs: list<int>) = Seq.length xs in f (Seq.range 1 1 2)").Message
                "expected list<int>, got seq<int>"
                "at the call"

            Expect.equal (ty "let f (xs: list<int>) = Seq.length xs in f [1]") "int" "a list fits"
            Expect.equal (ty "let f (xs: list<int>) = Seq.length xs in f ([1] |> Seq.map (fun x -> x))") "int" ""

            Expect.equal
                (checkErr "let f (xs: list<int>) = Seq.length xs in let g ys = f ys in g (Seq.range 1 1 2)").Message
                "expected list<int>, got seq<int>"
                "through an unannotated helper"

            // a list is accepted wherever a seq is, a declared one too
            Expect.equal
                (ty "let f (xs: list<int>) = Seq.append xs (Seq.range 1 1 2) in f [1]")
                "seq<int>"
                "a list joins a seq"
        }
        test "a list compares and orders; a seq that may be lazy does neither" {
            expectValue "[1; 2] == [1; 2]" (VBool true)
            expectValue "[1; 2] <> [1; 3]" (VBool true)
            expectValue "[1; 2] < [1; 3]" (VBool true)
            expectValue "[1] < [1; 0]" (VBool true)
            expectValue "show (Seq.sort [[2]; [1; 5]; [1]])" (VStr "[[1]; [1; 5]; [2]]")
            expectValue "[[1]; [1]; [2]] |> Seq.distinct |> Seq.length" (VInt 2L)
            expectValue "(1, [\"a\"]) == (1, [\"a\"])" (VBool true)
            expectValue "let same a b = a == b in same [1] [1]" (VBool true)

            Expect.stringContains
                (checkErr "Seq.range 1 1 2 == Seq.range 1 1 2").Message
                "a seq may be lazy and cannot be compared — `Seq.toList` makes it a list"
                "=="

            Expect.stringContains
                (checkErr "let same a b = a == b in same (Seq.range 1 1 2) (Seq.range 1 1 2)").Message
                "requires equatable values, got seq<int>"
                "through a generic helper"
        }
        test "a list runs a function once, at the binding; a seq runs it at each read" {
            runClean "a list" [
                "within tmp d"
                "    let log = $\"{d}/log\""
                "    let xs = [1; 2; 3] |> Seq.map (fun n -> ([\"x\"] |> File.append log; n * 2))"
                "    if Seq.length (File.read log) <> 3 then exit 3"
                "    let total = Seq.sum xs + Seq.sum xs"
                "    if total <> 24 then exit 4"
                "    if Seq.length (File.read log) <> 3 then exit 5"
            ]

            runClean "a seq" [
                "within tmp d"
                "    let log = $\"{d}/log\""
                "    let xs = Seq.range 1 1 3 |> Seq.map (fun n -> ([\"x\"] |> File.append log; n * 2))"
                "    if File.exists log then exit 3"
                "    let total = Seq.sum xs + Seq.sum xs"
                "    if total <> 24 then exit 4"
                "    if Seq.length (File.read log) <> 6 then exit 5"
            ]

            runClean "the lazy view of a list" [
                "within tmp d"
                "    let log = $\"{d}/log\""
                "    let first = [1; 2; 3] |> Seq.ofList |> Seq.map (fun n -> ([\"x\"] |> File.append log; n * 2)) |> Seq.head"
                "    if first <> 2 then exit 3"
                "    if Seq.length (File.read log) <> 1 then exit 4"
            ]
        }
        test "data holds lists: a record, a node, a list key and a decoded array compare" {
            runClean "data" [
                "type Pod = { name: string; tags: list<string> }"
                "let a = { name = \"x\"; tags = [\"t\"; \"u\"] }"
                "let b = { name = \"x\"; tags = [\"t\"] |> Seq.append [\"u\"] |> Seq.rev }"
                "if a <> b then exit 3"
                "let n1 = [\"k:\"; \"  - 1\"; \"  - 2\"] |> Yaml.parse"
                "let n2 = [\"k:\"; \"  - 1\"; \"  - 2\"] |> Yaml.parse"
                "if n1 <> n2 then exit 4"
                "let byTags = Map.ofPairs [([\"t\"], 1); ([\"u\"], 2)]"
                "if Map.get [\"u\"] byTags <> 2 then exit 6"
                "let decoded = [\"[{\\\"name\\\": \\\"x\\\", \\\"tags\\\": [\\\"t\\\", \\\"u\\\"]}]\"] |> from json list<Pod>"
                "if decoded <> [a] then exit 7"
            ]
        }
        test "a command's captured output is a list" {
            skipOnWindows ()

            runClean "complete" [
                "let r = sh -c \"echo a; echo b\" | complete"
                "if r.stdout <> [\"a\"; \"b\"] then exit 5"
            ]
        }
        test "on a flow a list-returning builtin runs once" {
            skipOnWindows ()

            // a FIFO tells a second read from the first: the writer has a second line for it
            runClean "fifo" [
                "let dir = Self.scriptPath |> Path.dir"
                "mkfifo $\"{dir}/ff\""
                "within proc w = sh -c $\"echo once > {dir}/ff; sleep 5; echo twice > {dir}/ff\""
                "    [0] |> Seq.piter (fun _ ->"
                "        let got = File.read $\"{dir}/ff\""
                "        if got <> [\"once\"] then fail $\"read {got}\")"
            ]
        }
        test "a list that is not stored: a bracket range, and two lists appended" {
            expectValue "[1..1000000000] |> Seq.take 2 |> Seq.length" (VInt 2L)
            expectValue "[1..1000000000] |> Seq.length" (VInt 1000000000L)
            expectValue "[1..3] == [1; 2; 3]" (VBool true)
            expectValue "[1..200000] |> Seq.fold (fun acc i -> Seq.append acc [i]) [] |> Seq.length" (VInt 200000L)
            expectValue "show ([1..3] |> Seq.toList)" (VStr "[1; 2; 3]")
        }
        test "a list stays in memory through what hands it on: a peek, a cons arm's rest, a slice" {
            let inMemory (input: string) =
                match run input with
                | VSeq items -> ListView.InMemory items
                | v -> failtest $"{input}: not a sequence: {v}"

            for input in
                [
                    "[1; 2; 3] |> Seq.map (fun n -> n * 2) |> Debug.peek"
                    "match [1; 2; 3] with | _ :: rest -> rest | [] -> []"
                    "match [1; 2; 3] |> Seq.toList with | _ :: rest -> rest | [] -> []"
                    "[1; 2; 3][1..]"
                    "[1..9][2..4]"
                    "Seq.append [1] [2]"
                ] do
                Expect.isTrue (inMemory input) input

            Expect.isFalse (inMemory "Seq.range 1 1 3 |> Seq.map (fun n -> n * 2)") "a seq stays lazy"
        }
        test "the adapter slot says list; the materializer's earlier names teach its own" {
            Expect.equal
                (ty "[\"[]\"] |> from json list<{| a: int |}>")
                "list<{| a: int |}>"
                "a decoded array is a list"

            // the row adapters and the kind: jsonl is a document per line and
            // keeps it; csv and table read their whole input, so rows are a list
            Expect.equal (ty "[\"{}\"] |> from jsonl {| a: int |}") "list<{| a: int |}>" "lines in memory"

            Expect.equal
                (ty "Seq.ofList [\"{}\"] |> from jsonl {| a: int |}")
                "seq<{| a: int |}>"
                "lines that may be lazy"

            Expect.equal (ty "Seq.ofList [\"a\"; \"1\"] |> from csv {| a: int |}") "list<{| a: int |}>" "csv rows"
            Expect.equal (ty "[{| a = 1 |}] |> to jsonl") "list<string>" "a row writer keeps the kind"
            Expect.equal (ty "Seq.ofList [{| a = 1 |}] |> to csv") "seq<string>" ""

            match Weir.Parser.parseExpr "[\"[]\"] |> from json seq<{| a: int |}>" with
            | Error m -> Expect.stringContains m "an array in the slot is written list<Name>" "the slot's teaching"
            | Ok _ -> failtest "seq< > in the slot must teach"

            Expect.stringContains (checkErr "[1] |> Seq.freeze").Message "renamed 'Seq.toList'" "freeze"
            Expect.stringContains (checkErr "[1] |> Seq.force").Message "renamed 'Seq.toList'" "force"
        }
        test "a sequence written seq<T> keeps the kind for its callers and is never a list inside" {
            Expect.equal (ty "let f (xs: seq<int>) = xs |> Seq.where (fun x -> x > 0) in f [1]") "list<int>" ""

            Expect.stringContains
                (checkErr "let f (xs: seq<int>) = xs == [1] in f [1]").Message
                "'==' is not defined for seq<int>"
                "a comparison inside is refused, not turned into a list parameter"

            Expect.equal
                (checkErr "let total (ys: list<int>) = Seq.length ys in let f (xs: seq<int>) = total xs in f [1]")
                    .Message
                "expected list<int>, got seq<int>"
                "and so is handing it to a list parameter"

            Expect.equal (ty "let f xs = xs == [1] in f") "list<int> -> bool" "unwritten, the demand is inferred"
            Expect.equal (ty "let f () : seq<int> = [1; 2] in f ()") "seq<int>" "a result written seq is one"
        }
        test "an anonymous record holds data: one shape is one type, and a lazy field is refused" {
            Expect.equal (ty "{| xs = [1; 2] |}") "{| xs: list<int> |}" "the literal"

            Expect.equal
                (ty "let f (r: {| xs: seq<int> |}) = Seq.length r.xs in f {| xs = [1] |}")
                "int"
                "a shape written with seq names the same type"

            expectValue "([\"{\\\"xs\\\": [1, 2]}\"] |> from json {| xs: seq<int> |}) == {| xs = [1; 2] |}" (VBool true)

            Expect.stringContains
                (checkErr "{| xs = Seq.range 1 1 3 |}").Message
                "field 'xs' is seq<int>, which may be lazy — an anonymous record holds data: `Seq.toList` it"
                "a lazy field"

            Expect.equal (ty "{| xs = Seq.range 1 1 3 |> Seq.toList |}") "{| xs: list<int> |}" ""
        }
        test "weir check says when Seq.toList is given a list — and only then" {
            let hits (lines: string list) =
                diagsIn "t.weir" lines
                |> List.filter (fun d -> d.Code = "redundant-tolist")
                |> List.map (fun d -> d.Line, d.Col, d.Severity)

            Expect.equal
                (hits [
                    "let lines = File.read \"x.txt\" |> Seq.toList"
                    "let names = lines |> Seq.map Str.trim |> Seq.toList"
                    "let log = Seq.range 1 1 3 |> Seq.toList"
                    "let keep (xs: list<int>) = xs |> Seq.toList"
                    "let any xs = xs |> Seq.toList"
                    "print $\"{names} {log} {keep [1]} {any [1]}\""
                ])
                [ (1, 34, "warning"); (2, 42, "warning"); (4, 34, "warning") ]
                "a list is flagged at the member; a seq and an undecided kind are not"

            let said =
                diagsIn "t.weir" [ "let xs = [1; 2] |> Seq.toList"; "print $\"{xs}\"" ]
                |> List.filter (fun d -> d.Code = "redundant-tolist")
                |> List.map _.Message

            Expect.equal
                said
                [
                    "this is already a list<int> — `Seq.toList` is not needed here; drop it (a seq is what needs it)"
                ]
                "the sentence"

            // a list that is not stored is left alone: there `Seq.toList` makes the array
            Expect.isEmpty
                (hits [
                    "let stored = [1..1000] |> Seq.toList"
                    "let joined = Seq.append [1] [2] |> Seq.toList"
                    "let piped = [1] |> Seq.append [2] |> Seq.toList"
                    "print $\"{stored} {joined} {piped}\""
                ])
                "a bracket range and an append written there"
        }
    ]
