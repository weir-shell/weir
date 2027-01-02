module Weir.Infer

// The composable core of #infer [D:repl-infer]: a sample value becomes
// a set of named `type` declarations (the `weir schema add` category).
// Nothing here evaluates weir or touches the session; a concrete
// JSON/YAML document is turned into declaration text (the REPL
// directive is a thin wrapper that also injects). This file is never
// on a check path, so check stays evaluation-free.

open System

// The schema-less intermediate: the one shape both adapters lower
// into, so the walker and the auto-naming pass are written once.
// Scalars carry no value (inference wants the type, not the datum);
// objects keep field order (declaration order is wire order). IOpt and
// IMap are merge verdicts [D:repl-infer], produced only by the
// array-element merge and the open-map detection below, never by the
// adapters: a key absent in some elements is IOpt (drafts Option), an
// object whose keys are data is IMap (drafts the mapping
// seq<string * V>).
type INode =
    | IStr
    | IInt
    | IFloat
    | IBool
    | INull
    | IObj of (string * INode) list
    | IArr of INode list
    | IOpt of INode
    | IMap of INode
    // a number no int/float field reads back as written (a leading
    // zero, a radix int past int64, .inf/.nan, 1e400): drafts the
    // opaque `DNode`, which keeps the text [D:yaml-float-text];
    // `why` rides the note
    | IYaml of why: string

// A printed note [D:repl-infer]: every place the sample cannot decide
// (empty array, null field, heterogeneous array) surfaces here rather
// than guessing silently.
type Note = string

// ---- adapters: text -> INode ------------------------------------------

let rec private ofJsonElement (el: System.Text.Json.JsonElement) : INode =
    match el.ValueKind with
    | System.Text.Json.JsonValueKind.Object ->
        // a repeated key last-wins at its first position, as `from json`
        // reads it
        let last = System.Collections.Generic.Dictionary<string, INode>()
        let keys = ResizeArray<string>()

        for p in el.EnumerateObject() do
            if not (last.ContainsKey p.Name) then
                keys.Add p.Name

            last[p.Name] <- ofJsonElement p.Value

        IObj [ for k in keys -> k, last[k] ]
    | System.Text.Json.JsonValueKind.Array -> IArr [ for e in el.EnumerateArray() -> ofJsonElement e ]
    | System.Text.Json.JsonValueKind.String -> IStr
    | System.Text.Json.JsonValueKind.True
    | System.Text.Json.JsonValueKind.False -> IBool
    | System.Text.Json.JsonValueKind.Null -> INull
    | System.Text.Json.JsonValueKind.Number ->
        // number widening [D:floats-boundaries]: a decimal token is
        // float, an integer token is int — the raw token tells them
        // apart, exactly as the from-json reader does
        let raw = el.GetRawText()

        // — and an integer past int64 is float, as the readers type it
        // (an `int` field could never read the sample it was drafted from)
        if raw.Contains '.' || raw.Contains 'e' || raw.Contains 'E' then
            IFloat
        else if fst (Int64.TryParse raw) then
            IInt
        else
            IFloat
    | _ -> IStr

// where System.Text.Json stopped, in the author's terms — its own
// exception text never reaches a message [D:user-language-messages]
let private jsonWhere (ex: exn) : string =
    match ex with
    | :? System.Text.Json.JsonException as je when je.LineNumber.HasValue && je.BytePositionInLine.HasValue ->
        $" (line {je.LineNumber.Value + 1L}, byte {je.BytePositionInLine.Value + 1L})"
    | _ -> ""

/// join the sample lines and parse one JSON document into an INode
let private jsonNode (lines: string seq) : Result<INode, string> =
    let text = String.Join("\n", lines)

    match Weir.Types.parseJsonBounded text with
    | Ok doc ->
        use doc = doc
        Ok(ofJsonElement doc.RootElement)
    | Error(Some why) -> Error $"#infer: the sample is valid JSON, but {why}"
    | Error None when text.Trim() = "" -> Error "#infer: the sample is empty — there is no JSON to draft from"
    | Error None ->
        try
            System.Text.Json.JsonDocument.Parse(text).Dispose()
            Error "#infer: the sample is not valid JSON"
        with ex ->
            Error $"#infer: the sample is not valid JSON{jsonWhere ex}"

/// NDJSON — one JSON document per non-blank line, gathered into an array
let private jsonlNode (lines: string seq) : Result<INode, string> =
    let docs = ResizeArray<INode>()
    let mutable err = None

    for line in lines do
        if err.IsNone && line.Trim() <> "" then
            match Weir.Types.parseJsonBounded line with
            | Ok doc ->
                use doc = doc
                docs.Add(ofJsonElement doc.RootElement)
            | Error(Some why) -> err <- Some $"#infer: a jsonl line is valid JSON, but {why}"
            | Error None ->
                try
                    System.Text.Json.JsonDocument.Parse(line).Dispose()
                    err <- Some "#infer: a jsonl line is not valid JSON"
                with ex ->
                    err <- Some $"#infer: a jsonl line is not valid JSON{jsonWhere ex}"

    match err with
    | Some e -> Error e
    | None -> Ok(IArr(List.ofSeq docs))

// classify an unquoted yaml scalar (quoted is always a string) — the
// yaml number/bool boundary, integer-or-float by the token's shape
// — the YAML 1.2 core schema's shapes, as the typed readers take them
// [D:yaml-float-text]: a draft must read its own sample
let private classifyYamlScalar (text: string) : INode =
    let t = text.Trim()

    let isMatch (rx: string) =
        System.Text.RegularExpressions.Regex.IsMatch(t, rx)

    if t = "true" || t = "false" then
        IBool
    elif isMatch "^[-+]?0[0-9]+$" then
        IYaml
            $"{t} has a leading zero (YAML 1.2 reads decimal, 1.1 readers such as PyYAML and kubectl octal) — an int field refuses it"
    elif isMatch "^[-+]?[0-9]+$" then
        // past int64 the yaml reader types it float; the draft agrees
        if fst (Int64.TryParse t) then IInt else IFloat
    elif isMatch "^0x[0-9a-fA-F]+$|^0o[0-7]+$" then
        let radix = if t.StartsWith "0x" then 16 else 8

        let fits =
            t.Substring 2
            |> Seq.fold
                (fun (acc: Numerics.BigInteger) c ->
                    acc * Numerics.BigInteger radix + Numerics.BigInteger(Uri.FromHex c))
                Numerics.BigInteger.Zero
            |> fun n -> n <= Numerics.BigInteger Int64.MaxValue

        if fits then
            IInt
        else
            IYaml $"{t} is past int64 — an int field refuses it"
    elif isMatch "^[-+]?(\.inf|\.Inf|\.INF)$|^(\.nan|\.NaN|\.NAN)$" then
        IYaml $"{t} is not finite — a float field refuses it"
    elif isMatch "^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$" then
        match Double.TryParse(t, Globalization.NumberStyles.Float, Globalization.CultureInfo.InvariantCulture) with
        | true, f when Double.IsFinite f -> IFloat
        | _ -> IYaml $"{t} is past float range — a float field refuses it"
    else
        IStr

let rec private ofYamlNode (n: Yaml.Node) : INode =
    match n with
    | Yaml.NNull _ -> INull
    | Yaml.NBlock _ -> IStr
    | Yaml.NScalar(text, quoted, _) -> if quoted then IStr else classifyYamlScalar text
    | Yaml.NSeq(items, _) -> IArr(items |> List.map ofYamlNode)
    | Yaml.NMap(entries, _) -> IObj(entries |> List.map (fun (k, v) -> k, ofYamlNode v))

/// parse one yaml document into an INode
let private yamlNode (lines: string seq) : Result<INode, string> =
    let numbered = Yaml.numberLines lines

    match Yaml.parseDocs numbered with
    | Error msg -> Error $"#infer: the sample is not valid YAML: {msg}"
    | Ok [] -> Error "#infer: the yaml sample is empty"
    | Ok(doc :: _) -> Ok(ofYamlNode doc)

// ---- auto-naming helpers ----------------------------------------------

let capitalize (s: string) : string =
    if s = "" then
        s
    else
        string (Char.ToUpperInvariant s[0]) + s.Substring 1

// sanitize a wire key into an identifier stem: keep letters/digits/_,
// split on the rest, camel-join. `metadata.name` / `kube-system`
// become legible type stems; a head that starts with a digit is
// repaired.
let identStem (key: string) : string =
    let parts =
        System.Text.RegularExpressions.Regex.Split(key, "[^A-Za-z0-9]+")
        |> Array.filter (fun p -> p <> "")

    let joined = parts |> Array.map capitalize |> String.concat ""

    let cleaned =
        String(joined |> Seq.filter (fun c -> Char.IsLetterOrDigit c || c = '_') |> Seq.toArray)

    match cleaned with
    | "" -> "Field"
    | c when Char.IsDigit c[0] -> "N" + c
    | c -> c

/// Best-effort singularisation [D:repl-infer] for naming seq elements.
/// Conservative: a word that does not obviously pluralise (data,
/// status, metadata, series) is left as-is, so the fallback is the
/// field name.
let singularize (s: string) : string =
    let lower = s.ToLowerInvariant()

    // words that are already singular or do not pluralise the -s way
    let invariant =
        set [ "data"; "status"; "metadata"; "series"; "info"; "spec"; "news" ]

    if Set.contains lower invariant then
        s
    elif s.EndsWith "ies" && s.Length > 3 then
        s.Substring(0, s.Length - 3) + "y"
    elif s.EndsWith "ses" && s.Length > 3 then
        s.Substring(0, s.Length - 2)
    elif s.EndsWith "s" && not (s.EndsWith "ss") && s.Length > 1 then
        s.Substring(0, s.Length - 1)
    else
        s

// ---- the taken-name guard ---------------------------------------------
// A drafted type must not land on a type name the session already
// resolves [D:repl-infer]: `type Secret = { … }` injects, but a
// `secret: Secret` annotation still resolves to the primitive (the
// parser eats Secret/Duration/Instant/Size/Bytes before any declared
// type), and a registered builtin name (DNode, Option, Retry, …)
// refuses at checkDecl — either way the draft is shadowed or dead.
// Callers thread the live name set (env Types keys,
// Check.builtinTypeNames — both compile after this file, as
// Parser.keywords does); the primitive spellings are completed here
// from the renderer (Types.formatTy), so no name is hand-spelled.

/// the taken type-name set for a draft: the caller's live names
/// (session Types keys and/or the registered builtin nominals)
/// completed with the parser's primitive spellings
let takenTypeNames (liveNames: string seq) : Set<string> =
    [
        Types.TDur
        Types.TInstant
        Types.TUuid
        Types.TSize
        Types.TBytes
        Types.TSecret
    ]
    |> List.map Types.formatTy
    |> Set.ofList
    |> Set.union (Set.ofSeq liveNames)

// ---- the walker + naming pass -----------------------------------------
// The registry disambiguates: a desired name maps to the shapes
// claimed under it. The same name with the same shape dedups to one
// type; the same name with a different shape — or a name the
// environment already holds (`taken`) — gets a parent prefix
// (PodSpec / ContainerSpec, VolumeSecret). Children resolve before
// their parent references them (bottom-up), so a field's rendered
// type already carries the child's final name.

type Registry(taken: Set<string>, topName: string) =
    // desiredName -> list of (structural signature, finalName, fields)
    let claimed =
        System.Collections.Generic.Dictionary<string, ResizeArray<string * string * (string * string) list>>()
    // emission order preserved: finalName -> fields (rendered), in insert order
    let order = ResizeArray<string * (string * string) list>()
    let notes = ResizeArray<Note>()
    let noted = System.Collections.Generic.HashSet<Note>()
    // every name handed out, whichever desired name it came from: a
    // parent-prefixed landing (`PodSpec` for pod.spec) is taken for a
    // later key that desires it (`podSpec`)
    let finals = System.Collections.Generic.HashSet<string>()

    /// how many records enclose the one being shaped: the top record
    /// claims at 0 and alone may take the top name
    member val Depth = 0 with get, set

    member _.Notes = List.ofSeq notes
    // a note quotes wire keys and values, so it renders them visibly
    // [D:error-data-escape] — a generated comment line stays one line
    member _.AddNote(n: Note) =
        let n = Weir.Types.quoteData n

        if noted.Add n then
            notes.Add n

    member _.Decls = List.ofSeq order

    /// claim a record type for an object with `fields` (rendered field
    /// types), desiring `desired` (derived from the wire key `srcKey`),
    /// whose parent stem is `parentStem`. Returns the final type name
    /// to reference.
    member this.Claim
        (desired: string)
        (srcKey: string)
        (parentStem: string)
        (fields: (string * string) list)
        : string =
        let sign =
            fields
            |> List.sortBy fst
            |> List.map (fun (n, t) -> $"{n}:{t}")
            |> String.concat ";"

        let bucket =
            match claimed.TryGetValue desired with
            | true, b -> b
            | _ ->
                let b = ResizeArray<_>()
                claimed[desired] <- b
                b

        match bucket |> Seq.tryFind (fun (s, _, _) -> s = sign) with
        | Some(_, fin, _) -> fin // DEDUP: same name, same shape
        | None ->
            // a name is unusable when a sibling claim or the
            // environment holds it — a taken landing would be shadowed
            // the top name is the top record's: a nested object whose key
            // capitalises to it lands elsewhere
            let topOnly n = n = topName && this.Depth > 0

            let inUse n =
                Set.contains n taken || finals.Contains n || topOnly n

            let candidate =
                if not (inUse desired) then
                    desired
                else
                    // collision (same name different shape, or taken
                    // by the environment): parent-prefix, then a
                    // numeric fallback
                    let pfx = capitalize parentStem + desired

                    if pfx <> desired && not (inUse pfx) then
                        pfx
                    else
                        let mutable n = max 2 (bucket.Count + 1)

                        while inUse (desired + string n) do
                            n <- n + 1

                        desired + string n

            if Set.contains desired taken then
                // the never-guess-silently convention [D:repl-infer]
                this.AddNote $"'{srcKey}' would shadow the existing type '{desired}' — drafted as '{candidate}'"
            elif topOnly desired then
                this.AddNote $"'{srcKey}' would take the top record's name '{desired}' — drafted as '{candidate}'"

            finals.Add candidate |> ignore
            bucket.Add(sign, candidate, fields)
            order.Add(candidate, fields)
            candidate

let private isIdentStart c = System.Char.IsLetter c || c = '_'

// the lexer's rule (Desugar.isIdentCont): digits are ASCII's — a key with
// another script's digit is not a field name, it rides [<Wire>]
let private isIdentCont c = Desugar.isIdentCont c

// a key with identifier shape — grammar only, so a reserved word still
// counts (`type:` is a schema key on real wires; keywords never vote
// an object into a mapping) [D:repl-infer]
let private isIdentShaped (k: string) : bool =
    k.Length > 0 && isIdentStart k[0] && k |> Seq.forall isIdentCont

/// Option is a merge verdict, never nested and never over null: an
/// absent-or-null key wraps once; a further merge folds into the wrap
let private iopt (n: INode) : INode =
    match n with
    | INull -> INull
    | IOpt _ -> n
    | _ -> IOpt n

// Open-map detection [D:repl-infer], value half: the object's entries
// carry one value shape — every value structurally identical, none
// null, at least one entry. Without a single value type there is no V
// to write in seq<string * V>, so the object stays a record.
let private uniformValue (vals: INode list) : INode option =
    match vals |> List.distinct with
    | [ v ] when v <> INull -> Some v
    | _ -> None

// Open-map detection [D:repl-infer], key half (a): the keys look like
// data — a majority (strictly more than half) are not
// identifier-shaped, i.e. would need [<Wire>] sanitization (k8s
// labels/annotations: dots, slashes, dashes). Both halves must hold.
// The other trigger, (b), lives in the merge: sibling elements of one
// array carrying different key sets for the same object. An object
// with identifier-shaped keys identical across elements is schema,
// not a mapping.
let private detectOpenMap (fields: (string * INode) list) : INode option =
    match uniformValue (fields |> List.map snd) with
    | Some v when 2 * (fields |> List.filter (fst >> isIdentShaped >> not) |> List.length) > List.length fields ->
        Some v
    | _ -> None

// ---- the array-element merge [D:repl-infer] ---------------------------
// The element type is the union of every element's shape: object key
// sets union (a key absent in some elements drafts Option); a key
// whose sibling key sets differ under one uniform value shape is an
// open map (detection half b); a genuine type conflict keeps the first
// element's shape with a printed verify note rather than a silent
// guess. `path` is the wire-key path from the array's own key down —
// the address the notes use.

// The fold is over a `Shape` mutated in place [D:infer-merge-linear]: a
// fold over immutable nodes copied everything merged so far for each
// element — the union of an object's keys with every one-sided key
// rewrapped, an array's pooled items. An object's fields stand in
// first-seen order and are found by key, each with the number of object
// elements that carried it: a field some element lacked is optional when
// the shape is read back, which is when `iopt` would have had its last
// say. The laws, as the pairwise merge had them: null beside a value
// makes it optional; objects union their keys, a shared key merging
// recursively; arrays pool their elements (the enclosing seq walk merges
// the pool); anything else keeps the first element's shape, with a note.
[<AllowNullLiteral>]
type private Shape() =
    // read back under IOpt
    member val Opt = false with get, set
    // nothing but null so far
    member val Null = true with get, set
    member val Leaf: INode = INull with get, set
    // an object: key, its shape, how many object elements carried it
    member val Fields: ResizeArray<struct (string * Shape * int ref)> = null with get, set
    member val Places: Collections.Generic.Dictionary<string, ResizeArray<int>> = null with get, set
    member val Objects = 0 with get, set
    // an array's pooled elements
    member val Pool: ResizeArray<INode> = null with get, set

let rec private shapeInto (s: Shape) (n: INode) : unit =
    match n with
    | INull -> ()
    | IOpt x ->
        shapeInto s x
        s.Opt <- true
    | IObj fields ->
        s.Null <- false
        s.Fields <- ResizeArray()
        s.Places <- Collections.Generic.Dictionary()
        s.Objects <- 1

        for k, v in fields do
            addField s k v
    | IArr items ->
        s.Null <- false
        s.Pool <- ResizeArray items
    | leaf ->
        s.Null <- false
        s.Leaf <- leaf

and private addField (s: Shape) (k: string) (v: INode) : unit =
    let child = Shape()
    shapeInto child v

    match s.Places.TryGetValue k with
    | true, at -> at.Add s.Fields.Count
    | _ -> s.Places[k] <- ResizeArray [ s.Fields.Count ]

    s.Fields.Add(struct (k, child, ref 1))

let rec private readShape (s: Shape) : INode =
    let body =
        if s.Null then
            INull
        elif not (isNull s.Fields) then
            IObj [
                for struct (k, child, seen) in s.Fields ->
                    let n = readShape child
                    k, (if seen.Value < s.Objects then iopt n else n)
            ]
        elif not (isNull s.Pool) then
            IArr(List.ofSeq s.Pool)
        else
            s.Leaf

    if s.Opt then iopt body else body

// `s` becomes what merging `b` into it gives
let rec private absorb (note: Note -> unit) (path: string) (s: Shape) (b: INode) : unit =
    match b with
    | INull ->
        if not s.Null then
            s.Opt <- true
    | IOpt y ->
        absorb note path s y

        if not s.Null then
            s.Opt <- true
    | _ when s.Null ->
        shapeInto s b
        s.Opt <- true
    | IObj ys when not (isNull s.Fields) ->
        // a key the element repeats is read as its last value, as a Map of
        // its fields read it
        let last = Collections.Generic.Dictionary<string, INode>()

        for k, v in ys do
            last[k] <- v

        // the fields this element shares, in the shape's own order — the
        // order their notes come in — and the keys it brings, in its own
        let shared =
            last.Keys
            |> Seq.collect (fun k ->
                match s.Places.TryGetValue k with
                | true, at -> at :> seq<int>
                | _ -> Seq.empty)
            |> Seq.sort
            |> Array.ofSeq

        let brought = ys |> List.filter (fun (k, _) -> not (s.Places.ContainsKey k))
        s.Objects <- s.Objects + 1

        for i in shared do
            let struct (k, child, seen) = s.Fields[i]
            absorb note $"{path}.{k}" child last[k]
            seen.Value <- seen.Value + 1

        for k, v in brought do
            addField s k v
    | IArr ys when not (isNull s.Pool) ->
        // two equal arrays are one, as two equal nodes of any kind are
        if not (s.Pool.Count = ys.Length && Seq.forall2 (=) s.Pool ys) then
            s.Pool.AddRange ys
    | _ ->
        if not (isNull s.Fields && isNull s.Pool && s.Leaf = b) then
            note $"a heterogeneous array at '{path}' — kept the first element's type; verify the rest"

// The open-map verdict, deferred to the fully-merged shape (detection
// half b) [D:repl-infer]: an object whose keys differ across the
// array's elements — every field optional after the union, none
// shared — and whose values share one shape has data keys, drafted
// seq<string * V>. Deciding here rather than in the pairwise merge is
// what lets value uniformity be judged over all siblings (a
// securityContext's bool+int values are not uniform, so it stays a
// record; a ConfigMap data's all-string values are). Walks bottom-up
// so a nested map is settled before its parent is judged.
let rec private openMaps (note: Note -> unit) (path: string) (node: INode) : INode =
    match node with
    | IObj fields ->
        let fields' = fields |> List.map (fun (k, v) -> k, openMaps note $"{path}.{k}" v)

        let allOptional =
            fields'
            |> List.forall (fun (_, v) ->
                (match v with
                 | IOpt _ -> true
                 | _ -> false))

        let bare =
            fields'
            |> List.map (fun (_, v) ->
                (match v with
                 | IOpt x -> x
                 | x -> x))

        match
            (if allOptional && List.length fields' > 1 then
                 uniformValue bare
             else
                 None)
        with
        | Some v ->
            note
                $"'{path}' carries different keys across the array's elements — its keys are data, drafted as an open mapping list<string * _>"

            IMap v
        | None -> IObj fields'
    | IArr items -> IArr(items |> List.map (openMaps note path))
    | IOpt x -> iopt (openMaps note path x)
    | IMap v -> IMap(openMaps note path v)
    | _ -> node

/// merge every non-null element of an array into one element shape
/// (null elements never decide a shape, consistent with the adapters),
/// then settle open maps over the full result
let private mergeElems (note: Note -> unit) (path: string) (items: INode list) : INode option =
    match items |> List.filter ((<>) INull) with
    | [] -> None
    | first :: rest ->
        let shape = Shape()
        shapeInto shape first

        for item in rest do
            absorb note path shape item

        let merged = readShape shape |> openMaps note path
        // a null beside real elements is an element that can be absent:
        // the adapters read it as None only under an Option
        Some(if items |> List.contains INull then iopt merged else merged)

/// the keys a [<Wire "…">] literal can spell: weir strings escape only
/// \" \\ \n \t, so a key holding another control character (CR, ESC,
/// BEL, …) or a bidi control has no safe spelling — DROPPED from the
/// draft with a note, as is the empty key, which no field name spells
/// and [<Wire>] refuses (reading tolerates an undeclared key)
/// [D:infer-wire-escape]
let wireSpellable (reg: Registry) (where: string) (fields: (string * 'a) list) : (string * 'a) list =
    fields
    |> List.filter (fun (k, _) ->
        if k = "" then
            reg.AddNote
                $"an empty-string key under '{where}' — no field name can spell it and [<Wire>] refuses an empty wire key, so the key is DROPPED from the draft (reading tolerates the extra key)"

            false
        else
            // a bidi control spells raw only, reordering the source line
            // around it — dropped with the controls
            let bare = k.Replace("\n", "").Replace("\t", "")
            let ok = Weir.Types.quoteData bare = bare

            if not ok then
                reg.AddNote
                    $"the key '{k}' under '{where}' holds a control or bidi character a [<Wire>] literal cannot spell — the key is DROPPED from the draft (reading tolerates the extra key)"

            ok)

// `srcKey` is the wire key (or top name) that produced `desired` — every
// note names the user's own spelling (the drafted field), not the derived
// type stem
let rec private shapeOf (reg: Registry) (desired: string) (srcKey: string) (parentStem: string) (node: INode) : string =
    match node with
    | IStr -> "string"
    | IInt -> "int"
    | IFloat -> "float"
    | IBool -> "bool"
    | IYaml why ->
        reg.AddNote $"'{srcKey}': {why}; drafted DNode, which keeps the number's text"
        "DNode"
    | INull ->
        // a null field cannot be inferred — Option<string> + a note
        reg.AddNote $"a null value under '{srcKey}' — inferred Option<string> (edit if the real type is known)"
        "Option<string>"
    | IOpt inner ->
        // a merge verdict: the key is absent (or null) in some of the
        // array's elements [D:repl-infer]
        $"Option<{shapeOf reg desired srcKey parentStem inner}>"
    | IMap v ->
        // a merge verdict (detection half b) — the note fired at the
        // merge; here the value shape renders [D:repl-infer]
        $"list<string * {shapeOf reg (capitalize (singularize (identStem desired))) srcKey parentStem v}>"
    | IObj [] ->
        // an empty mapping [D:yaml-empty-flow] (`{}` — kubectl's
        // resources/securityContext/…): an open map with zero entries.
        // No evidence for V, so string, with a note (as for empty
        // arrays); the mapping shape reads on both wire boundaries,
        // which an opaque DNode field does not
        reg.AddNote
            $"an empty mapping under '{srcKey}' — no entries to infer, drafted as list<string * string> (edit if the real shape is known)"

        "list<string * string>"
    | IObj fields ->
        match detectOpenMap fields with
        | Some v ->
            // open-map detection half (a) [D:repl-infer]: one value
            // shape plus a majority of non-identifier keys — the keys
            // are data (k8s labels/annotations), so the draft is the
            // mapping, not a record full of [<Wire>]; mapping keys
            // need no sanitizing, an empty-string key included
            reg.AddNote
                $"'{srcKey}' has mostly non-identifier keys — its keys are data, drafted as an open mapping list<string * _>"

            $"list<string * {shapeOf reg (capitalize (singularize (identStem desired))) srcKey parentStem v}>"
        | None ->
            // an empty-string key is unspellable either way
            // [D:infer-wire-sanitize]; wireSpellable drops it with a note
            // (the readers tolerate an undeclared key, so the drafted
            // type still reads the sample)
            let spellable = wireSpellable reg srcKey fields

            match spellable with
            | [] ->
                // nothing spellable remains — fall back to opaque
                // DNode; the drop note already fired
                "DNode"
            | spellable ->
                // the collision prefix is the enclosing record's stem
                // (a `spec` under `pod` disambiguates to `PodSpec`),
                // so each field's child carries this record's stem as
                // its parentStem, not the field's
                let thisStem = identStem desired

                reg.Depth <- reg.Depth + 1

                let rendered =
                    try
                        spellable
                        |> List.map (fun (k, v) ->
                            let childDesired = capitalize (identStem k)
                            k, shapeOf reg childDesired k thisStem v)
                    finally
                        reg.Depth <- reg.Depth - 1

                reg.Claim desired srcKey parentStem rendered
    | IArr [] ->
        reg.AddNote $"an empty array under '{srcKey}' — element type unknown, inferred list<string> (edit if known)"
        "list<string>"
    | IArr items ->
        // array elements merge [D:repl-infer]: the element type is
        // the union of every element's shape — absent keys draft
        // Option, conflicts keep the first with a verify note
        match mergeElems reg.AddNote srcKey items with
        | None ->
            reg.AddNote $"an all-null array under '{srcKey}' — inferred list<Option<string>> (edit if known)"
            "list<Option<string>>"
        | Some elem ->
            // the element of a seq-of-record takes the singularised
            // field name; a seq of scalars is seq<scalar>. The
            // element's collision prefix is the record enclosing
            // the seq field (parentStem), so two same-named seqs
            // under different parents disambiguate.
            let elemDesired = capitalize (singularize (identStem desired))
            let inner = shapeOf reg elemDesired srcKey parentStem elem
            $"list<{inner}>"

// ---- the public surface -----------------------------------------------

// a wire key that a weir field name cannot spell rides the [<Wire>]
// attribute on a legal identifier [D:wire-keys]/[D:infer-wire-sanitize]:
// keyword keys (`in`, `let`, `match`, … — the parser rejects every
// keyword in field position) and keys that are not valid weir
// identifiers (k8s labels: `k8s-app`, `node.kubernetes.io/os`,
// `helm.sh/chart`). A key that is a legal, non-reserved identifier
// stays verbatim — zero churn. The reserved set is the parser's own
// (Weir.Parser.keywords), threaded in by every caller because Parser
// compiles after this file — one source, no hand copy to drift.

/// a key weir can spell as a field name as-is: a legal identifier that
/// is not a reserved word
let private isCleanFieldName (reserved: Set<string>) (f: string) : bool =
    isIdentShaped f && not (Set.contains f reserved)

let private camelJoin (segs: string[]) : string =
    segs
    |> Array.mapi (fun i s ->
        if i = 0 then
            string (Char.ToLowerInvariant s[0]) + s.Substring 1
        else
            string (Char.ToUpperInvariant s[0]) + s.Substring 1)
    |> String.concat ""

let private repairIdent (reserved: Set<string>) (camel: string) : string =
    let camel =
        if camel = "" || not (isIdentStart camel[0]) then
            "f" + camel
        else
            camel

    // any other reserved word (`in`, `let`, `match`, …) — or a camel
    // result that lands on one (`in-` camelizes to `in`) — takes the
    // parser's repair spelling: `in` → `inField`
    if Set.contains camel reserved then
        camel + "Field"
    else
        camel

let private freshName (used: System.Collections.Generic.HashSet<string>) (baseName: string) : string =
    if used.Add baseName then
        baseName
    else
        let mutable n = 2

        while not (used.Add(baseName + string n)) do
            n <- n + 1

        baseName + string n

/// derive a valid weir identifier from an arbitrary wire key: camelCase
/// the alnum segments (split on every non-alnum run), lower the first
/// segment, capitalize the rest — `k8s-app`→`k8sApp`,
/// `node.kubernetes.io/os`→`nodeKubernetesIoOs`. A leading digit (or an
/// all-symbol key) gets an `f` prefix so it starts with a letter.
let private toIdent (reserved: Set<string>) (key: string) : string =
    let segs =
        key.Split(
            [|
                for c in key do
                    if not (System.Char.IsLetterOrDigit c) then
                        c
            |]
        )
        |> Array.filter (fun s -> s <> "")

    let camel = camelJoin segs

    let camel =
        // the reserved-word landings keep their historical spellings so
        // existing pins do not churn
        match key with
        | "type" -> "kind"
        | "to" -> "target"
        | "from" -> "source"
        | _ -> camel

    repairIdent reserved camel

/// a record's fields as (fieldName, wireKeyOrNone, ty): clean keys keep
/// their name and carry no wire attribute; others sanitize to a deduped
/// valid identifier and carry [<Wire "key">]. Dedup is deterministic:
/// clean keys (the user's own spellings) reserve their names first,
/// then sanitized names take the next free `base`/`base2`/`base3`… —
/// so a sanitized key never steals a clean field's name.
let resolveFieldNames
    (reserved: Set<string>)
    (fields: (string * string) list)
    : (string * string option * string) list =
    let used = System.Collections.Generic.HashSet<string>()

    // pass 1: clean keys reserve their exact names
    for (key, _) in fields do
        if isCleanFieldName reserved key then
            used.Add key |> ignore

    // pass 2: emit in order; sanitized keys disambiguate around the
    // reserved clean names and each other
    fields
    |> List.map (fun (key, ty) ->
        if isCleanFieldName reserved key then
            key, None, ty
        else
            freshName used (toIdent reserved key), Some key, ty)

/// a wire key as the body of a weir string literal — the escapes weir
/// strings take (\\ \" \n \t); wireSpellable dropped the other controls
/// [D:infer-wire-escape]
let private wireLiteral (k: string) : string =
    k.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\t", "\\t")

let private renderRecord (name: string) (fields: (string * string option * string) list) : string =
    let body =
        fields
        |> List.map (fun (fname, wire, t) ->
            // a key weir cannot spell as a field name rides the
            // wire attribute over a sanitized identifier
            // [D:infer-wire-sanitize]
            match wire with
            | Some k -> $"    [<Wire \"{wireLiteral k}\">]\n    {fname}: {t}"
            | None -> $"    {fname}: {t}")
        |> String.concat "\n"

    $"type {name} = {{\n{body}\n}}"

/// render claimed records as `type` decls, house style — the single
/// emitter tail, shared by #infer and the schema→types generator
/// [D:schema-types] (field names ride the Wire sanitizer either way)
let renderDecls (reserved: Set<string>) (decls: (string * (string * string) list) list) : string list =
    decls
    |> List.map (fun (name, fields) -> renderRecord name (resolveFieldNames reserved fields))

/// the inferred declarations plus printed notes, for a sample already
/// lowered to an INode with a chosen top name. A top object is the
/// named record; a top array (or jsonl) names the element (the user
/// writes seq<Name>). `reserved` is the parser's own keyword set
/// (Weir.Parser.keywords); `taken` is the in-scope type-name set
/// (takenTypeNames over the live env) that derived names must dodge —
/// both threaded in because their sources compile after this file.
let inferDeclsNoting
    (noteElement: bool)
    (reserved: Set<string>)
    (taken: Set<string>)
    (topName: string)
    (node: INode)
    : string list * Note list =
    // the top name is the caller's choice, exempt from the guard: the
    // REPL refuses a builtin 'as'-name outright, and re-inferring under
    // a session name re-declares it (the REPL's redeclare semantics)
    let reg = Registry(Set.remove topName taken, topName)

    (match node with
     | IArr items ->
         match mergeElems reg.AddNote topName items with
         | None ->
             reg.AddNote
                 $"the sample's top level is an array — '{topName}' names the element; read it as 'list<{topName}>'"

             reg.AddNote "an empty top-level array — element type unknown"
         | Some elem ->
             let ty = shapeOf reg topName topName (identStem topName) elem

             // a top-level array of open mappings claims no record — the
             // read spelling is the note's job [D:repl-infer]
             if ty.StartsWith "list<string * " then
                 reg.AddNote
                     $"the sample's top level is an array of open mappings — nothing to name; read it as 'list<{ty}>'"
             elif noteElement then
                 reg.AddNote
                     $"the sample's top level is an array — '{topName}' names the element; read it as 'list<{ty}>'"
     | IObj _ ->
         let ty = shapeOf reg topName topName (identStem topName) node

         // a top-level object detected as an open map claims no record —
         // its keys are data, so there is nothing to name [D:repl-infer]
         if ty.StartsWith "list<string * " then
             reg.AddNote $"the sample's top level is an open mapping — nothing to name; read it as '{ty}'"
     | _ ->
         // a top-level scalar has no record to declare
         reg.AddNote "the sample's top level is a scalar — nothing to name; #infer drafts record shapes")

    renderDecls reserved reg.Decls, reg.Notes

let inferDecls (reserved: Set<string>) (taken: Set<string>) (topName: string) (node: INode) : string list * Note list =
    inferDeclsNoting true reserved taken topName node

// ---- the aligned-table drafting arm [D:from-table] --------------------
// A table never lowers to INode: Option-ness is a per-column merge
// over every row (any empty/`<none>` cell), which the first-element
// walker cannot see — so the column scan lives here and Table.fs owns
// the text model (columns, cells, match keys).

/// derive a field name from a table header: split on non-alnum runs,
/// lowercase the all-caps segments (headers are usually uppercase),
/// camel-join — `NAME`→name, `POD-TEMPLATE-HASH`→podTemplateHash,
/// `CONTAINER ID`→containerId. Reserved-word landings keep toIdent's
/// historical spellings (`TYPE`→kind); the rest take the `Field`
/// suffix repair.
let private tableFieldName (reserved: Set<string>) (header: string) : string =
    let segs =
        System.Text.RegularExpressions.Regex.Split(header, "[^A-Za-z0-9]+")
        |> Array.filter (fun s -> s <> "")

    let camel =
        segs
        |> Array.map (fun s ->
            if s |> Seq.forall (fun c -> not (Char.IsLower c)) then
                s.ToLowerInvariant()
            else
                s)
        |> camelJoin

    let camel =
        match camel with
        | "type" -> "kind"
        | "to" -> "target"
        | "from" -> "source"
        | c -> c

    repairIdent reserved camel

let private tableIntRx = System.Text.RegularExpressions.Regex "^-?[0-9]+$"

let private tableFloatRx =
    System.Text.RegularExpressions.Regex "^-?[0-9]+\.[0-9]+([eE][-+]?[0-9]+)?$|^-?[0-9]+[eE][-+]?[0-9]+$"

/// draft the row record from a table sample [D:from-table]: per-column
/// token scan over the data rows (all-int → int, else float/bool by
/// token, else string); any empty/`<none>` cell → Option<T> plus a
/// note; a note says the value reads as seq<Name> (as for a bare
/// top-level array). The `as` name is the caller's own — the
/// taken-name guard is the caller's refusal, exactly as for
/// inferDecls' top name.
let private columnDecls
    (reserved: Set<string>)
    (topName: string)
    (noun: string)
    (absent: string)
    (isAbsent: string -> bool)
    (parsed: Result<Table.Column list * (int * string list) list, string>)
    : Result<string list * Note list, string> =
    match parsed with
    | Error e -> Error $"#infer: {e}"
    | Ok(cols, rows) ->
        let notes = ResizeArray<Note>()
        notes.Add $"{noun} reads rows — '{topName}' names the row; read the value as 'list<{topName}>'"

        if rows.IsEmpty then
            notes.Add "no data rows under the header — every column drafted string; verify against a fuller sample"

        let used = System.Collections.Generic.HashSet<string>()

        let fields =
            cols
            |> List.mapi (fun i c ->
                let cells =
                    rows |> List.map (fun (_, cs) -> if i < List.length cs then cs[i] else "")

                let vals = cells |> List.filter (fun s -> not (isAbsent s))

                let tyText =
                    if rows.IsEmpty then
                        "string"
                    elif vals.IsEmpty then
                        notes.Add
                            $"column '{Weir.Types.excerpt c.Header}' has no values — drafted Option<string> (edit if the real type is known)"

                        "Option<string>"
                    else
                        let scanned =
                            if vals |> List.forall (fun v -> tableIntRx.IsMatch v && fst (Int64.TryParse v)) then
                                "int"
                            elif vals |> List.forall (fun v -> tableIntRx.IsMatch v || tableFloatRx.IsMatch v) then
                                "float"
                            elif vals |> List.forall (fun v -> v = "true" || v = "false") then
                                "bool"
                            else
                                "string"

                        if List.length vals < List.length cells then
                            notes.Add
                                $"column '{Weir.Types.excerpt c.Header}' has {absent} cells — drafted Option<{scanned}>"

                            $"Option<{scanned}>"
                        else
                            scanned

                let name = freshName used (tableFieldName reserved c.Header)

                // the Wire decision is the read-side recovery test: a
                // field whose normalized name still matches the header
                // needs no attribute; anything lossier carries the raw
                // header verbatim [D:from-table]
                let wire =
                    if Table.matchKey name = Table.matchKey c.Header then
                        None
                    else
                        Some c.Header

                name, wire, tyText)

        Ok([ renderRecord topName fields ], List.ofSeq notes)

let private tableDecls
    (reserved: Set<string>)
    (topName: string)
    (lines: string seq)
    : Result<string list * Note list, string> =
    lines
    |> Seq.mapi (fun i l -> i + 1, l)
    |> List.ofSeq
    |> Table.parse
    |> columnDecls reserved topName "a table" "empty/<none>" Table.isAbsent

/// draft the row record from a CSV sample [D:csv-adapter]: the header's
/// names and the per-column scan a table gets; only an empty cell is
/// absent. A column with no name or a repeated one is no field's
/// [D:csv-hunt5], so the draft skips it and says so
let private csvDecls
    (reserved: Set<string>)
    (topName: string)
    (lines: string seq)
    : Result<string list * Note list, string> =
    lines
    |> Seq.mapi (fun i l -> i + 1, l)
    |> List.ofSeq
    |> Csv.parse
    |> Result.bind (fun (_, header, rows) ->
        let skipped = ResizeArray<Note>()
        let named = System.Collections.Generic.HashSet<string>()

        let keep =
            header
            |> List.indexed
            |> List.filter (fun (i, h) ->
                if h = "" then
                    skipped.Add $"column {i + 1} has no name — skipped: no field can read it"
                    false
                elif not (named.Add h) then
                    skipped.Add $"column {i + 1} repeats '{Weir.Types.excerpt h}' — skipped: a field reads the first"
                    false
                else
                    true)
            |> List.map fst

        let pick (cells: string list) =
            let arr = List.toArray cells
            keep |> List.map (fun i -> arr[i])

        let cols = pick header |> List.map (fun h -> { Table.Header = h; Table.Start = 0 })

        columnDecls
            reserved
            topName
            "a CSV file"
            "empty"
            (fun s -> s = "")
            (Ok(cols, rows |> List.map (fun (n, cs) -> n, pick cs)))
        |> Result.map (fun (decls, notes) -> decls, notes @ List.ofSeq skipped))

// ---- format dispatch --------------------------------------------------

type Format =
    | Json
    | Jsonl
    | Yaml
    | Table
    | Csv

let parseFormat (s: string) : Result<Format, string> =
    match s.Trim() with
    | "json" -> Ok Json
    | "jsonl" -> Ok Jsonl
    | "yaml" -> Ok Yaml
    | "table" -> Ok Table
    | "csv" -> Ok Csv
    | other -> Error $"#infer: unknown format '{other}' — use json, jsonl, yaml, table, or csv"

let nodeOf (fmt: Format) (lines: string seq) : Result<INode, string> =
    match fmt with
    | Json -> jsonNode lines
    | Jsonl -> jsonlNode lines
    | Yaml -> yamlNode lines
    // a table never lowers to a document node [D:from-table] — `infer`
    // dispatches it to the per-column scan before reaching here
    | Table
    | Csv -> Error "#infer: a table or a CSV file drafts per column, not from a document node"

/// the whole pipeline for a chosen format + name: lines -> decls + notes
let infer
    (reserved: Set<string>)
    (taken: Set<string>)
    (fmt: Format)
    (topName: string)
    (lines: string seq)
    : Result<string list * Note list, string> =
    match fmt with
    | Table ->
        // the top name is the caller's choice (the REPL refuses builtin
        // landings), and a flat row drafts no nested types — `taken`
        // has nothing left to guard here
        ignore taken
        tableDecls reserved topName lines
    | Csv ->
        ignore taken
        csvDecls reserved topName lines
    | fmt ->
        nodeOf fmt lines
        |> Result.map (fun node -> inferDeclsNoting (fmt <> Jsonl) reserved taken topName node)

/// the composable builtin body: sample lines -> declaration text (the
/// notes ride as trailing `//` comment lines so the one-string return
/// stays honest outside the REPL). Raises on a parse failure, per the
/// builtin-raise convention.
let inferShapeText
    (reserved: Set<string>)
    (taken: Set<string>)
    (fmt: Format)
    (topName: string)
    (lines: string seq)
    : string =
    match infer reserved taken fmt topName lines with
    | Error msg ->
        // the script's caller names the failure, not the REPL directive
        let caller =
            match fmt with
            | Json
            | Jsonl -> "Json.inferShape"
            | Yaml -> "Yaml.inferShape"
            | Table -> "Table.inferShape"
            | Csv -> "#infer"

        failwith (
            if msg.StartsWith "#infer: " then
                $"{caller}: {msg.Substring 8}"
            else
                msg
        )
    | Ok(decls, notes) ->
        let noteLines = notes |> List.map (fun n -> $"// note: {Weir.Types.quoteData n}")
        String.Join("\n", decls @ noteLines)
