module SecretSweep

// the guard behind [D:from-secret-excerpt]: one well-formed document
// whose every string and key carries a marker, damaged one place at a
// time, read under a Secret-holding type by every adapter that admits
// one — no error may print the marker

open System.IO
open Expecto
open TestPrelude

let private marker =
    "ZQX detail withheld <excerpt withheld: the type holds a Secret>"

type private J =
    | JS of string
    | JRaw of string
    | JB of bool
    | JN
    | JA of J list
    | JO of (string * J) list

let private types (keyed: string) = [
    "type Pin = Pin of string"
    "    validate p = if Str.length p <> 4 then fail $\"not a pin: {p}\""
    "type Inner = { key: Secret; n: int; tags: seq<string> }"
    "[<Tag \"kind\">]"
    "type Cred = | Token of {| token: Secret |} | Pass of {| pass: Secret; ttl: int |}"
    "type Doc = {"
    "    name: string"
    "    n: int"
    "    f: float"
    "    b: bool"
    "    pin: Pin"
    "    cred: Cred"
    "    inner: Inner"
    "    items: seq<Inner>"
    $"    m: {keyed}"
    "    pairs: seq<string * int>"
    "    [<EpochMillis>]"
    "    at: Instant"
    "    opt: Option<int>"
    "}"
    "type Row = {"
    "    tok: Secret"
    "    n: int"
    "    f: float"
    "    b: bool"
    "    pin: Pin"
    "    name: string"
    "    [<EpochMillis>]"
    "    at: Instant"
    "    opt: Option<int>"
    "}"
    "let said r ="
    "    match r with"
    "    | Error m -> m"
    "    | Ok _ -> \"\""
]

let private inner (n: int) =
    JO [
        "key", JS(marker + "k")
        "n", JRaw(string n)
        "tags", JA [ JS(marker + "x") ]
    ]

let private good =
    JO [
        "name", JS(marker + "name")
        "n", JRaw "1"
        "f", JRaw "1.5"
        "b", JB true
        "pin", JS(marker + "1")
        "cred", JO [ "kind", JS "Token"; "token", JS(marker + "t") ]
        "inner", inner 2
        "items", JA [ inner 3 ]
        "m", JO [ marker + "e1", inner 4 ]
        "pairs", JO [ marker + "p1", JRaw "1" ]
        "at", JRaw "1700000000000"
        "opt", JRaw "5"
    ]

let private stand = [
    JS(marker + "v")
    JRaw "7"
    JRaw "1.5"
    JB true
    JN
    JA [ JS(marker + "a") ]
    JO [ marker + "key", JS(marker + "val") ]
    JO [ marker + "key", JRaw "1" ]
    JA []
    JO []
    JS ""
    JRaw "-1"
    JRaw "99999999999999999999"
]

// every tree that differs from `t` at one place
let rec private damaged (t: J) : J list =
    let here = stand

    let below =
        match t with
        | JO fields ->
            let at i f =
                fields |> List.mapi (fun j x -> if i = j then f x else [ x ]) |> List.concat

            [
                for i, (k, v) in List.indexed fields do
                    for v' in damaged v do
                        yield JO(at i (fun _ -> [ k, v' ]))

                    yield JO(at i (fun _ -> []))
                    yield JO(at i (fun _ -> [ marker + "ren", v ]))
                yield JO(fields @ [ marker + "extra", JS(marker + "val") ])
                yield JO(fields @ [ marker + "extra", JO [ marker + "k2", JA [ JS(marker + "v2") ] ] ])
            ]
        | JA items -> [
            for i, v in List.indexed items do
                for v' in damaged v do
                    yield JA(items |> List.mapi (fun j x -> if i = j then v' else x))
            yield JA(items @ [ JS(marker + "more") ])
            yield JA(items @ [ JO [ marker + "k3", JS(marker + "v3") ] ])
          ]
        | _ -> []

    here @ below

let private quoted (s: string) =
    "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""

let rec private json (t: J) : string =
    match t with
    | JS s -> quoted s
    | JRaw r -> r
    | JB b -> if b then "true" else "false"
    | JN -> "null"
    | JA items -> "[" + (items |> List.map json |> String.concat ", ") + "]"
    | JO fields ->
        "{"
        + (fields
           |> List.map (fun (k, v) -> quoted k + ": " + json v)
           |> String.concat ", ")
        + "}"

let rec private yaml (plain: bool) (depth: int) (t: J) : string list =
    let pad = String.replicate depth "  "

    let scalar (t: J) =
        match t with
        | JS s when plain && s <> "" -> s
        | JA [] -> "[]"
        | JO [] -> "{}"
        | t -> json t

    let nested (t: J) =
        match t with
        | JA(_ :: _)
        | JO(_ :: _) -> true
        | _ -> false

    match t with
    | JO fields when nested t ->
        fields
        |> List.collect (fun (k, v) ->
            if nested v then
                $"{pad}{k}:" :: yaml plain (depth + 1) v
            else
                [ $"{pad}{k}: {scalar v}" ])
    | JA items when nested t ->
        items
        |> List.collect (fun v ->
            if nested v then
                match yaml plain (depth + 1) v with
                | first :: rest -> $"{pad}- {first.TrimStart()}" :: rest
                | [] -> []
            else
                [ $"{pad}- {scalar v}" ])
    | t -> [ pad + scalar t ]

// None where TOML has no spelling: a null, a top level that is no table
let private toml (t: J) : string list option =
    let rec holdsNull (t: J) =
        match t with
        | JN -> true
        | JA items -> List.exists holdsNull items
        | JO fields -> fields |> List.exists (snd >> holdsNull)
        | _ -> false

    let rec inl (t: J) =
        match t with
        | JA items -> "[" + (items |> List.map inl |> String.concat ", ") + "]"
        | JO [] -> "{}"
        | JO fields ->
            "{ "
            + (fields |> List.map (fun (k, v) -> $"{quoted k} = {inl v}") |> String.concat ", ")
            + " }"
        | t -> json t

    match t with
    | JO fields when not (holdsNull t) -> Some(fields |> List.map (fun (k, v) -> $"{quoted k} = {inl v}"))
    | _ -> None

let rec private node (t: J) : string =
    match t with
    | JS s -> "DStr " + quoted s
    | JRaw r when r.Contains "." -> "DFloat " + r
    | JRaw r when r.Length > 18 -> "DStr " + quoted r
    | JRaw r -> "DInt " + r
    | JB b -> if b then "DBool true" else "DBool false"
    | JN -> "DNull"
    | JA items -> "DSeq [" + (items |> List.map node |> String.concat "; ") + "]"
    | JO fields ->
        "DMap ["
        + (fields
           |> List.map (fun (k, v) -> $"({quoted k}, {node v})")
           |> String.concat "; ")
        + "]"

let private lines (ls: string list) =
    "[" + (ls |> List.map quoted |> String.concat "; ") + "]"

// a text cut short at every seventh character, and the same with the
// marker set in at the cut
let private torn (text: string) : string list = [
    for cut in 1..7 .. text.Length - 1 do
        yield text.Substring(0, cut)
        yield text.Substring(0, cut) + marker + "junk" + text.Substring cut
        yield text.Substring(0, cut) + "\"" + marker + "junk" + text.Substring cut
]

let private csvReads: string list =
    let header = [ "tok"; "n"; "f"; "b"; "pin"; "name"; "at"; "opt" ]

    let row = [
        marker + "t"
        "1"
        "1.5"
        "true"
        marker + "1"
        marker + "name"
        "1700000000000"
        "5"
    ]

    let cells = [
        marker + "v"
        ""
        "7"
        "1.5"
        "true"
        "-1"
        "99999999999999999999"
        "\"" + marker + "q"
        "\"" + marker + "q\"x"
        marker + "a," + marker + "b"
        " "
    ]

    let doc (h: string list) (rows: string list list) =
        String.concat "," h :: (rows |> List.map (String.concat ","))

    let put i (v: string) (xs: string list) =
        xs |> List.mapi (fun j x -> if i = j then v else x)

    let docs = [
        for i in 0 .. header.Length - 1 do
            for c in cells do
                yield doc header [ row; put i c row ]

            yield doc (put i (marker + "hdr") header) [ row ]
            yield doc (put i header[(i + 1) % header.Length] header) [ row ]
            yield doc (put i "" header) [ row ]
            yield doc header [ row |> List.indexed |> List.filter (fun (j, _) -> j <> i) |> List.map snd ]
        yield doc header [ row @ [ marker + "extra" ] ]
        yield doc (header @ [ marker + "xh" ]) [ row @ [ marker + "extra" ] ]
        yield doc (header @ [ "tok" ]) [ row @ [ marker + "extra" ] ]
        for t in torn (doc header [ row; row ] |> String.concat "\n") do
            yield List.ofArray (t.Split '\n')
    ]

    docs
    |> List.map (fun d -> $"{lines d} |> from csv Row |> Seq.toList |> try result |> said")

let private sweep (label: string) (keyed: string) (reads: string list) =
    withTempDir "weir-secret-sweep" (fun td ->
        let out = Path.Combine(td, "said.txt")
        let script = Path.Combine(td, "sweep.weir")

        File.WriteAllLines(
            script,
            types keyed
            @ (reads |> List.mapi (fun i r -> $"let r{i} = {r}"))
            @ [
                "["
                yield! reads |> List.mapi (fun i _ -> $"    r{i}")
                $"] |> Seq.map (Str.replace \"\\n\" \" \") |> File.write {quoted out}"
            ]
        )

        Expect.equal (Weir.Script.run script []) 0 $"{label}: the sweep runs"
        let said = File.ReadAllLines out
        Expect.equal said.Length reads.Length $"{label}: one line a read"
        let refused = said |> Array.filter (fun m -> m <> "")
        Expect.isGreaterThan refused.Length (reads.Length / 2) $"{label}: most damage is refused"

        let leaks = refused |> Array.filter (fun m -> m.Contains marker) |> Array.truncate 5
        Expect.isEmpty leaks $"{label}: a read error prints the document's text")

[<Tests>]
let secretSweepTests =
    let trees = good :: damaged good
    let byId = marker + "id"

    let spread (text: string) =
        List.ofArray (text.Replace(", ", ",\n").Split '\n')

    testSequenced
    <| testList "a read error under a Secret-holding type prints none of the document [D:from-secret-excerpt]" [
        test "from json, the document on one line and on several" {
            sweep "json" "Map<string, Inner>" [
                for t in trees do
                    yield $"{lines [ json t ]} |> from json Doc |> try result |> said"
                    yield $"{lines (spread (json t))} |> from json Doc |> try result |> said"
                for t in torn (json good) do
                    yield $"{lines [ t ]} |> from json Doc |> try result |> said"
            ]
        }
        test "from json under a seq and a Map at the top" {
            sweep "json tops" "Map<string, Inner>" [
                for t in trees do
                    yield
                        $"{lines [ json (JA [ good; t ]) ]} |> from json list<Doc> |> Seq.toList |> try result |> said"

                    yield $"{lines [ json (JO [ byId, t ]) ]} |> from json Map<string, Doc> |> try result |> said"
            ]
        }
        test "from jsonl" {
            sweep "jsonl" "Map<string, Inner>" [
                for t in trees do
                    yield $"{lines [ json good; json t ]} |> from jsonl Doc |> Seq.toList |> try result |> said"
                for t in torn (json good) do
                    yield $"{lines [ t ]} |> from jsonl Doc |> Seq.toList |> try result |> said"
            ]
        }
        test "from yaml, strings quoted and plain" {
            sweep "yaml" "seq<string * Inner>" [
                for t in trees do
                    yield $"{lines (yaml false 0 t)} |> from yaml Doc |> try result |> said"
                    yield $"{lines (yaml true 0 t)} |> from yaml Doc |> try result |> said"
                for t in torn (yaml false 0 good |> String.concat "\n") do
                    yield $"{lines (List.ofArray (t.Split '\n'))} |> from yaml Doc |> try result |> said"
            ]
        }
        test "from toml" {
            sweep "toml" "seq<string * Inner>" [
                for t in trees do
                    match toml t with
                    | Some ls -> yield $"{lines ls} |> from toml Doc |> try result |> said"
                    | None -> ()
                for t in torn (toml good |> Option.get |> String.concat "\n") do
                    yield $"{lines (List.ofArray (t.Split '\n'))} |> from toml Doc |> try result |> said"
            ]
        }
        test "from node" {
            sweep "node" "seq<string * Inner>" [
                for t in trees do
                    yield $"{node t} |> from node Doc |> try result |> said"
            ]
        }
        test "from csv" { sweep "csv" "Map<string, Inner>" csvReads }
    ]
