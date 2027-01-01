module Weir.Yaml

// The owned strict-YAML subset [D:yaml-v1] — scalars, block maps, block
// sequences, `#` comments; multi-doc `---`; literal block scalars `|`
// and `|-` [D:block-scalars]. Not parsed, each with a teaching error:
// anchors/aliases, tags, flow style, directives, complex keys, folded
// scalars (`>`), `|+`. Explicit indentation indicators (`|2`, `|-2`)
// are read from files [D:yaml-indent-indicator]. The subset is
// small enough to own outright — weir's own error positions, zero
// dependency bytes.

// the check-time-resolved target shape for `from yaml T` — eval has no
// env.Types, so what eval needs is packed into the typed node at check
// (the pattern [D:env-enums] set)
type Shape =
    | SInt
    | SFloat
    | SStr
    // a string scalar read into a Secret [D:secret-read]
    | SSecret
    | SBool
    // read through the strict uuid parser [D:wire-table]
    | SUuid
    // a field's declared encoding [D:wire-codecs]
    | SCodec of Weir.Types.Codec
    | SOpt of Shape
    // (field, wire key, shape) [D:wire-keys] — matching reads the wire,
    // construction writes the field
    | SRec of name: string * fields: (string * string * Shape) list
    | SSeq of Shape
    // seq<string * X> — an open mapping (labels/annotations)
    | SPairs of Shape
    // Map<string, X> — the ID-keyed object, read at the JSON boundary
    // [D:map-string]
    | SMap of Shape
    // the opaque `DNode` [D:yaml-empty-flow]: a field whose shape is
    // undecided (e.g. #infer's empty-mapping fallback) reads structure
    // whole into the public DNode union — the read sibling of the write
    // side, which already renders DNodes directly
    | SNode
    // a tagged union [D:wire-unions]: the tag field picks the case;
    // cases carry (name, tagValue, payload record shape option); other
    // is the [<Other>] fallback (name, carries-the-tag-string)
    | SUnion of
        name: string *
        tag: string *
        cases: (string * string * Shape option) list *
        other: (string * bool) option
    // a validated type [D:validated-types]: the payload's shape, then
    // the runtime `create` registered under id
    | SValid of name: string * id: string * payload: Shape

// the internal node tree — quotedness and positions ride here; the
// public `DNode` union (prelude) carries neither, because construction
// never needs them and typed conversion does
type Node =
    | NScalar of raw: string * quoted: bool * line: int
    // blockness is quotedness's sibling [D:block-scalars]: a block scalar
    // is unambiguously a string (an int/bool field errors on one), and
    // this case is the internal record of the form
    | NBlock of text: string * line: int
    | NNull of line: int
    | NSeq of items: Node list * line: int
    | NMap of entries: (string * Node) list * line: int

let nodeLine (n: Node) =
    match n with
    | NScalar(_, _, l)
    | NBlock(_, l)
    | NNull l
    | NSeq(_, l)
    | NMap(_, l) -> l

/// The comment and blank lines a mapping entry or a sequence item owns
/// [D:yaml-comments]: the lines above it, each with its column counted
/// from the entry's; the comment lines below it that sit deeper than
/// what follows, counted the same way; and the comment ending its own
/// line, with the blanks before the `#`. A blank line is `(0, "")`.
type Trivia = {
    Before: (int * string) list
    After: (int * string) list
    Tail: string
}

// What a parse keeps of how the document was written, for a reader
// that keeps the nodes (`Yaml.parse`, a typed read holding a `DNode`).
// A block remembers how far right of its owner it sat [D:yaml-layout]:
// a key's value counts columns from the key, a sequence item's content
// from its dash. A scalar the document did not write as weir would
// remembers its token [D:yaml-spelling]. An entry (by its key string)
// and an item (by its node) remember their comments [D:yaml-comments].
// By identity, per parse.
type Written() =
    member val Offsets = System.Collections.Generic.Dictionary<Node, int>(HashIdentity.Reference)
    member val Tokens = System.Collections.Generic.Dictionary<Node, string>(HashIdentity.Reference)
    member val KeyTrivia = System.Collections.Generic.Dictionary<string, Trivia>(HashIdentity.Reference)
    member val NodeTrivia = System.Collections.Generic.Dictionary<Node, Trivia>(HashIdentity.Reference)
    /// the last source line a node or a comment already accounts for
    member val Upto = 0 with get, set
    /// the comment ending a content line, until its owner takes it
    member val Tails = System.Collections.Generic.Dictionary<int, string>()

let private sitsAt (written: Written option) (offset: int) (node: Node) : Node =
    match written, node with
    | Some w, (NSeq _ | NMap _ | NBlock _) -> w.Offsets[node] <- offset
    | _ -> ()

    node

/// the columns a block sat right of its key or dash
let sitsOf (written: Written) (node: Node) : int option =
    match written.Offsets.TryGetValue node with
    | true, offset -> Some offset
    | _ -> None

/// the token a quoted scalar or a written null was read from
let tokenOf (written: Written) (node: Node) : string option =
    match written.Tokens.TryGetValue node with
    | true, token -> Some token
    | _ -> None

/// the comments a mapping entry owns, by its key string
let keyTriviaOf (written: Written) (key: string) : Trivia option =
    match written.KeyTrivia.TryGetValue key with
    | true, t -> Some t
    | _ -> None

/// the comments a sequence item or a document's scalar owns
let nodeTriviaOf (written: Written) (node: Node) : Trivia option =
    match written.NodeTrivia.TryGetValue node with
    | true, t -> Some t
    | _ -> None

// ---- lexical helpers ------------------------------------------------------

// YAML's white space is space and tab alone [D:yaml-ws]: a plain scalar
// or key trims only these (NBSP, U+3000 are content); CR/LF never
// survive line splitting but trim with them
let yamlWs = [| ' '; '\t'; '\r'; '\n' |]

let indentOf (s: string) =
    let mutable i = 0

    while i < s.Length && s[i] = ' ' do
        i <- i + 1

    i

// strip a trailing ` #comment` outside quotes — YAML's own lexical rule
// (a yaml-text scanner, not a second weir-text quote machine).
// One machine, two faces [D:district-hash]: the plain face is YAML's
// lexical rule alone; the district face also skips $(...) splice
// holes, whose interior is weir expression text (weir string rules:
// double with backslash escapes, single raw). A `#` inside a hole or
// inside quotes is data; a whitespace-preceded `#` outside both is a
// comment. A quote opens a quoted scalar only where a scalar starts — at
// the line's first character, after a `- ` or after a key's `: `; inside a
// plain scalar it is a character like any other (`it's # a comment`)
// [D:yaml-plain-quote]
let private commentCutAt (holes: bool) (s: string) : int =
    let mutable inD = false // yaml double quote (backslash escapes)
    let mutable inS = false // yaml single quote
    let mutable start = true // the next non-blank character starts a scalar
    let mutable holeDepth = 0 // $(...) nesting, district face only
    let mutable wD = false // weir double-quoted string inside a hole
    let mutable wS = false // weir single-quoted raw inside a hole
    let mutable cut = -1
    let mutable i = 0

    while cut < 0 && i < s.Length do
        let c = s[i]

        if holeDepth > 0 then
            if wD then
                if c = '\\' then
                    i <- i + 1
                elif c = '"' then
                    wD <- false
            elif wS then
                if c = '\'' then
                    wS <- false
            elif c = '"' then
                wD <- true
            elif c = '\'' then
                wS <- true
            elif c = '(' then
                holeDepth <- holeDepth + 1
            elif c = ')' then
                holeDepth <- holeDepth - 1
        elif inD then
            if c = '\\' then
                i <- i + 1
            elif c = '"' then
                inD <- false
        elif inS then
            // `''` is the escaped quote, not the closing one
            if c = '\'' then
                if i + 1 < s.Length && s[i + 1] = '\'' then
                    i <- i + 1
                else
                    inS <- false
        elif holes && c = '$' && i + 1 < s.Length && s[i + 1] = '(' then
            holeDepth <- 1
            start <- false
            i <- i + 1
        elif c = '"' && start then
            inD <- true
            start <- false
        elif c = '\'' && start then
            inS <- true
            start <- false
        elif c = '#' && i > 0 && (s[i - 1] = ' ' || s[i - 1] = '\t') then
            cut <- i
        elif c = ' ' || c = '\t' then
            ()
        else
            let blankNext = i + 1 = s.Length || s[i + 1] = ' ' || s[i + 1] = '\t'
            // past a sequence dash or a key's colon the next scalar starts
            start <- blankNext && (c = ':' || (c = '-' && start))

        i <- i + 1

    cut

let private stripTrailingComment (s: string) =
    let cut = commentCutAt false s
    (if cut >= 0 then s.Substring(0, cut) else s).TrimEnd yamlWs

/// The district face [D:district-hash]: a whitespace-preceded `#` on a
/// district structure line is a comment (YAML's own rule, matching the
/// read side); quoted regions and $(...) holes are data. Block-scalar
/// content never reaches this (consumed as bytes first).
let stripDistrictComment (s: string) =
    let cut = commentCutAt true s
    (if cut >= 0 then s.Substring(0, cut) else s).TrimEnd yamlWs

// ---- the comments a document carries [D:yaml-comments] ---------------------
//
// A comment or blank line belongs to the content line it sits above,
// unless it sits deeper than that line: then it trails the entry above
// it. A comment ending a content line belongs to that line. Source
// lines are numbered from one, in order.

// asked of the line after every entry: no string is made
let private firstInk (s: string) : int =
    let mutable i = 0

    while i < s.Length && (s[i] = ' ' || s[i] = '\t' || s[i] = '\r' || s[i] = '\n') do
        i <- i + 1

    if i < s.Length then i else -1

let private isBlankLine (s: string) = firstInk s < 0

let private isCommentLine (s: string) =
    let i = firstInk s
    i >= 0 && s[i] = '#'

let private isDocStart (s: string) = s.TrimEnd yamlWs = "---"

let private lineAt (raw: (int * string)[]) (no: int) : string option =
    let i = if raw.Length = 0 then -1 else no - fst raw[0]
    if i >= 0 && i < raw.Length then Some(snd raw[i]) else None

/// the comment and blank lines between what is accounted for and the
/// content line `no` at column `col`: that line's own. A document's
/// `---` rides with them when nothing came before it
let private takeBefore (w: Written) (raw: (int * string)[]) (no: int) (col: int) : (int * string) list =
    if no - 1 <= w.Upto then
        w.Upto <- max w.Upto no
        []
    else
        let atTop = w.Upto = 0

        let lines = [
            for n in w.Upto + 1 .. no - 1 do
                match lineAt raw n with
                | Some text when isBlankLine text -> yield (0, "")
                | Some text when isCommentLine text || (atTop && isDocStart text) ->
                    yield (indentOf text - col, text.Substring(indentOf text))
                | _ -> ()
        ]

        w.Upto <- max w.Upto no
        lines

/// the comment lines below a finished entry at column `col` that sit
/// deeper than the content line after them — or at `col` and deeper
/// when a shallower line or nothing follows — with the blank lines
/// among them: they trail the entry
let private takeAfter (w: Written) (raw: (int * string)[]) (col: int) : (int * string) list =
    let start = w.Upto + 1

    let isTrivia (n: int) =
        match lineAt raw n with
        | Some t -> isBlankLine t || isCommentLine t
        | None -> false

    if not (isTrivia start) then
        []
    else
        let mutable fin = start

        while isTrivia fin do
            fin <- fin + 1

        let nextCol =
            match lineAt raw fin with
            | Some t when not (isDocStart t) && t.TrimEnd yamlWs <> "..." -> indentOf t
            | _ -> -1

        let taken = ResizeArray<int * string>()
        let pending = ResizeArray<int * string>()
        let mutable last = w.Upto
        let mutable n = start
        let mutable stop = false

        while not stop && n < fin do
            let text = (lineAt raw n).Value

            if isBlankLine text then
                pending.Add((0, ""))
            else
                let c = indentOf text

                if c >= col && c > nextCol then
                    taken.AddRange pending
                    pending.Clear()
                    taken.Add((c - col, text.Substring c))
                    last <- n
                else
                    stop <- true

            n <- n + 1

        w.Upto <- last
        List.ofSeq taken

/// the comment ending the content line `no`, with the blanks before its
/// `#` — for the first owner that asks, the innermost on its line
let private takeTail (w: Written) (no: int) : string =
    if w.Tails.Count = 0 then
        ""
    else
        match w.Tails.TryGetValue no with
        | true, tail ->
            w.Tails.Remove no |> ignore
            tail
        | _ -> ""

let private triviaOf (before: (int * string) list) (after: (int * string) list) (tail: string) : Trivia option =
    if before.IsEmpty && after.IsEmpty && tail = "" then
        None
    else
        Some {
            Before = before
            After = after
            Tail = tail
        }

// find the closing quote in a fragment already inside a quoted scalar:
// double skips backslash escapes, single treats '' as the escaped
// quote — the scan that decides where the value ends
let private closeQuoteAt (dq: bool) (s: string) : int option =
    let mutable i = 0
    let mutable found = -1

    while found < 0 && i < s.Length do
        let c = s[i]

        if dq then
            if c = '\\' then i <- i + 2
            elif c = '"' then found <- i
            else i <- i + 1
        elif c = '\'' then
            if i + 1 < s.Length && s[i + 1] = '\'' then
                i <- i + 2
            else
                found <- i
        else
            i <- i + 1

    if found < 0 then None else Some found

let private afterClose (q: string) =
    $"content after the closing {q} — the quoted value ends at its closing quote"

// a scalar token: quoted (double: \" \\ \n \t \r \N \L \P \xNN \uNNNN
// unescaped — the emitter's own escape set, so weir reads what weir
// writes; single: '' = ') or plain (raw, trimmed). Rejections carry
// the subset's teaching. The core is position-free so the yaml
// district's template parser reuses it (one machine); parseScalar
// wraps it with the line prefix.
// Ok None = null (empty or a core-schema null); Ok (Some (text, quoted)) = a scalar.
let scalarCore (raw: string) : Result<(string * bool) option, string> =
    let t = raw.Trim yamlWs

    // the 1.2 core schema's plain nulls [D:yaml-core-null]; quoted
    // forms stay strings
    if t = "" || t = "null" || t = "Null" || t = "NULL" || t = "~" then
        Ok None
    elif t.StartsWith "\"" then
        // the closing quote is the first unescaped one: `"a\"` is unclosed
        // (its last quote is escaped), the multi-line form's opening
        match closeQuoteAt true (t.Substring 1) with
        | None -> Error "unclosed double-quoted scalar"
        | Some idx when idx + 2 < t.Length -> Error(afterClose "\"")
        | Some _ ->
            let body = t.Substring(1, t.Length - 2)
            let sb = System.Text.StringBuilder()
            let mutable i = 0
            let mutable bad = None
            let mutable lone = false

            let hex (start: int) (len: int) =
                if start + len <= body.Length then
                    let mutable v = 0
                    let mutable ok = true

                    for k in start .. start + len - 1 do
                        let c = body[k]

                        if System.Uri.IsHexDigit c then
                            v <- v * 16 + System.Uri.FromHex c
                        else
                            ok <- false

                    if ok then Some v else None
                else
                    None

            while i < body.Length do
                if body[i] = '\\' && i + 1 < body.Length then
                    (match body[i + 1] with
                     | 'n' ->
                         sb.Append '\n' |> ignore
                         i <- i + 2
                     | 't' ->
                         sb.Append '\t' |> ignore
                         i <- i + 2
                     | 'r' ->
                         sb.Append '\r' |> ignore
                         i <- i + 2
                     | 'N' ->
                         sb.Append '\u0085' |> ignore
                         i <- i + 2
                     | 'L' ->
                         sb.Append '\u2028' |> ignore
                         i <- i + 2
                     | 'P' ->
                         sb.Append '\u2029' |> ignore
                         i <- i + 2
                     | '\\' ->
                         sb.Append '\\' |> ignore
                         i <- i + 2
                     | '"' ->
                         sb.Append '"' |> ignore
                         i <- i + 2
                     | 'x' ->
                         (match hex (i + 2) 2 with
                          | Some v ->
                              sb.Append(char v) |> ignore
                              i <- i + 4
                          | None ->
                              bad <- Some 'x'
                              i <- i + 2)
                     | 'u' ->
                         (match hex (i + 2) 4 with
                          // a surrogate escape is text only as a high+low
                          // pair; a lone one refuses, as from json does
                          // [D:encoding-law]
                          | Some v when v >= 0xD800 && v <= 0xDBFF ->
                              (match
                                  (if i + 7 < body.Length && body[i + 6] = '\\' && body[i + 7] = 'u' then
                                       hex (i + 8) 4
                                   else
                                       None)
                               with
                               | Some lo when lo >= 0xDC00 && lo <= 0xDFFF ->
                                   sb.Append(char v).Append(char lo) |> ignore
                                   i <- i + 12
                               | _ ->
                                   lone <- true
                                   i <- i + 6)
                          | Some v when v >= 0xDC00 && v <= 0xDFFF ->
                              lone <- true
                              i <- i + 6
                          | Some v ->
                              sb.Append(char v) |> ignore
                              i <- i + 6
                          | None ->
                              bad <- Some 'u'
                              i <- i + 2)
                     | c ->
                         bad <- Some c
                         i <- i + 2)
                else
                    sb.Append body[i] |> ignore
                    i <- i + 1

            match bad with
            | Some c ->
                Error $"unsupported escape '\\{c}' (the subset takes \\\" \\\\ \\n \\t \\r \\N \\L \\P \\xNN \\uNNNN)"
            | None when lone ->
                Error "a string escape is a lone surrogate (\\uD800-\\uDFFF without its pair), which is not text"
            | None -> Ok(Some(sb.ToString(), true))
    elif t.StartsWith "'" then
        // `''` is the escaped quote: `'a''` is unclosed
        match closeQuoteAt false (t.Substring 1) with
        | None -> Error "unclosed single-quoted scalar"
        | Some idx when idx + 2 < t.Length -> Error(afterClose "'")
        | Some _ -> Ok(Some(t.Substring(1, t.Length - 2).Replace("''", "'"), true))
    elif t.StartsWith "&" || t.StartsWith "*" then
        Error "anchors/aliases are outside the yaml subset (repeat the value, or build with weir)"
    elif t.StartsWith "{" || t.StartsWith "[" then
        Error "flow style is outside the yaml subset (use block maps and sequences)"
    elif t.StartsWith "!" then
        Error "tags are outside the yaml subset"
    // a plain scalar never holds `: ` or a trailing `:` — every other
    // YAML reader refuses `f: a: b`, so reading it as "a: b" would
    // diverge from them
    elif t.Contains ": " || t.EndsWith ":" then
        Error "mapping values are not allowed here — quote the value (\"a: b\")"
    elif t.StartsWith "|" || t.StartsWith ">" then
        // block scalars live in value positions (mapping value, sequence
        // item, whole document) and are intercepted there; a header
        // reaching the scalar path is misplaced [D:block-scalars]
        Error
            "a block scalar cannot appear in this position (| and |- work as a mapping value, a sequence item, or a whole document)"
    else
        Ok(Some(t, false))

// a quoted scalar and a null written out keep their token
// [D:yaml-spelling]; a plain scalar's text is its own
let private spelledAs (written: Written option) (raw: string) (node: Node) : Node =
    match written with
    | Some w ->
        let token = raw.Trim yamlWs

        if token <> "" then
            w.Tokens[node] <- token
    | None -> ()

    node

let private parseScalar (written: Written option) (lineNo: int) (raw: string) : Result<Node, string> =
    match scalarCore raw with
    | Error msg -> Error $"line {lineNo}: {msg}"
    | Ok None -> Ok(spelledAs written raw (NNull lineNo))
    | Ok(Some(text, true)) -> Ok(spelledAs written raw (NScalar(text, true, lineNo)))
    | Ok(Some(text, false)) -> Ok(NScalar(text, false, lineNo))

// the only flow forms the block-only subset admits [D:yaml-empty-flow]:
// the empty collections `{}` and `[]` (inner whitespace tolerated),
// unambiguous at zero elements where the Norway/ambiguity class that
// justifies block-only cannot fire. Populated flow stays rejected by
// scalarCore's teaching. `{}` → empty mapping, `[]` → empty sequence.
let private emptyFlow (lineNo: int) (raw: string) : Node option =
    let t = raw.Trim yamlWs

    let empty (o: string) (c: string) =
        t.StartsWith o && t.EndsWith c && t.Substring(1, t.Length - 2).Trim yamlWs = ""

    if empty "{" "}" then Some(NMap([], lineNo))
    elif empty "[" "]" then Some(NSeq([], lineNo))
    else None

// split `key: value` / `key:` at the first unquoted `: ` (or `:` at EOL);
// keys may be plain (k8s dotted/slashed labels) or quoted — a quoted key
// unescapes through scalarCore (one machine with values, so the
// emitter's keys read back, `""` included). Ok None = not a key line
let splitKeyR (s: string) : Result<(string * string) option, string> =
    let mutable inD = false
    let mutable inS = false
    // a quoted key opens at the first non-blank character
    let lead = s.Length - s.TrimStart(yamlWs).Length
    let mutable i = 0
    let mutable found = -1

    while found < 0 && i < s.Length do
        let c = s[i]

        if inD then
            if c = '\\' then
                i <- i + 1
            elif c = '"' then
                inD <- false
        elif inS then
            // `''` is the escaped quote, not the closing one
            if c = '\'' then
                if i + 1 < s.Length && s[i + 1] = '\'' then
                    i <- i + 1
                else
                    inS <- false
        elif c = '"' && i = lead then
            inD <- true
        elif c = '\'' && i = lead then
            inS <- true
        // a tab separates as a space does [D:yaml-ws]
        elif c = ':' && (i + 1 = s.Length || s[i + 1] = ' ' || s[i + 1] = '\t') then
            found <- i

        i <- i + 1

    if found < 0 then
        Ok None
    else
        let rawKey = s.Substring(0, found).Trim yamlWs
        let rest = s.Substring(found + 1)

        if rawKey = "" then
            Ok None
        elif
            (rawKey.StartsWith "\"" && rawKey.EndsWith "\""
             || rawKey.StartsWith "'" && rawKey.EndsWith "'")
            && rawKey.Length >= 2
        then
            match scalarCore rawKey with
            | Ok(Some(key, _)) -> Ok(Some(key, rest))
            | Ok None -> Ok(Some("", rest))
            | Error msg -> Error $"in this key: {msg}"
        else
            Ok(Some(rawKey, rest))

let splitKey (s: string) : (string * string) option = splitKeyR s |> Result.defaultValue None

// a document key written plain keeps that spelling [D:yaml-key-spelling]:
// the parsed key string itself is remembered (by identity, weakly), so
// an untouched `Yaml.parse |> to yaml` writes `200:` back plain while a
// key built in weir — another string — still takes the quoting law
let private plainKeys =
    System.Runtime.CompilerServices.ConditionalWeakTable<string, obj>()

let private markPlainKey (key: string) = plainKeys.AddOrUpdate(key, null)

let private isQuotedKey (line: string) =
    let t = line.TrimStart yamlWs
    t.StartsWith "\"" || t.StartsWith "'"

// ---- multi-line quoted flow scalars [D:quoted-fold] ------------------------

// the index of the first raw line past line `no`: numbers ascend, so the
// place is found by halving — a scalar does not walk the document to
// reach itself [D:yaml-scalar-start]
let private indexAfter (raw: (int * string)[]) (no: int) : int =
    let mutable lo = 0
    let mutable hi = raw.Length

    while lo < hi do
        let mid = (lo + hi) / 2

        if fst raw[mid] <= no then lo <- mid + 1 else hi <- mid

    lo

/// A quoted scalar whose closing quote sits on a later line
/// [D:quoted-fold]. Continuation lines come from the raw source (blank
/// lines and `#`-shaped lines are bytes inside the quotes, exactly the
/// block-scalar rule) and are consumed by the scalar. YAML's flow
/// folding: a line break folds to one space, each empty continuation
/// line to one newline; continuation indentation strips (lines must sit
/// right of the owning key/dash column); trailing space before the
/// closing quote is content. Escapes resolve after folding, through
/// scalarCore — one machine — so `''` and the double-quote escape set
/// work mid-continuation (a `\`-escaped line break is not supported).
/// Returns the node and the last raw line consumed.
let private multilineQuoted
    (raw: (int * string)[])
    (openNo: int)
    (parentIndent: int)
    (afterQuote: string)
    (dq: bool)
    : Result<Node * int, string> =
    let q = if dq then "\"" else "'"
    let kind = if dq then "double" else "single"

    let unterminated =
        Error
            $"line {openNo}: unclosed {kind}-quoted scalar — the closing {q} must appear before the block dedents to the key's column"

    let segs = ResizeArray<string>()
    let mutable i = indexAfter raw openNo

    let mutable frag = afterQuote
    let mutable fragNo = openNo
    let mutable result = None

    while Option.isNone result do
        match closeQuoteAt dq frag with
        | Some idx ->
            // content before the quote is verbatim (trailing space kept);
            // the closing quote ends the value — anything after it on
            // the line is an error, not a second value
            let after = frag.Substring(idx + 1)
            let rest = after.TrimStart yamlWs

            // a comment may follow, set off by a blank as anywhere
            if rest <> "" && not (rest.StartsWith "#" && rest.Length < after.Length) then
                result <-
                    Some(
                        Error
                            $"line {fragNo}: content after the closing {q} — the quoted value ends at its closing quote"
                    )
            else
                segs.Add(frag.Substring(0, idx))
                result <- Some(Ok fragNo)
        | None ->
            // a break follows: trailing whitespace folds away
            segs.Add(frag.TrimEnd(yamlWs))

            if i >= raw.Length then
                result <- Some unterminated
            else
                let no, line = raw[i]
                let l = (line.TrimEnd '\r')

                if l.Trim(yamlWs) <> "" && indentOf l <= parentIndent then
                    result <- Some unterminated
                else
                    frag <- l.TrimStart(yamlWs)
                    fragNo <- no
                    i <- i + 1

    match result with
    | Some(Error e) -> Error e
    | Some(Ok lastNo) ->
        // the fold: one break = one space; k empty lines = k newlines
        let sb = System.Text.StringBuilder(segs[0])
        let mutable pendingNl = 0

        for k in 1 .. segs.Count - 1 do
            if k < segs.Count - 1 && segs[k] = "" then
                pendingNl <- pendingNl + 1
            else
                sb.Append(
                    if pendingNl > 0 then
                        String.replicate pendingNl "\n"
                    else
                        " "
                )
                |> ignore

                sb.Append segs[k] |> ignore
                pendingNl <- 0

        // escapes resolve through scalarCore on the re-wrapped body —
        // safe because an unescaped closing quote cannot survive the
        // scan into the fold
        match scalarCore (q + sb.ToString() + q) with
        | Ok(Some(text, _)) -> Ok(NScalar(text, true, openNo), lastNo)
        | Ok None -> Ok(NScalar("", true, openNo), lastNo)
        | Error msg -> Error $"line {openNo}: {msg}"
    | None -> Error "unreachable: the scan loop exits only via Some"

// ---- block scalars [D:block-scalars] --------------------------------------

/// Classify a value slot as a block scalar header: Ok (keep?, indicator)
/// for `|`/`|-` with an optional indentation indicator `N` (`|2`, `|2-`,
/// `|-2`) [D:yaml-indent-indicator], a teaching error for the rejected
/// forms, None for a non-header
let blockHeaderIndicated (rest: string) : Result<bool * int option, string> option =
    let t = rest.Trim(yamlWs)

    let keepPlus =
        "'|+' (keep all trailing newlines) is outside the yaml subset — use | (one trailing newline) or |- (none)"

    if t.StartsWith ">" then
        Some(Error "folded block scalars (>) are outside the yaml subset — use | (literal)")
    elif t.StartsWith "|" then
        // the header's indicators, in either order: chomping (- or +) and
        // a 1-9 indentation digit, each at most once
        let ind = t.Substring 1

        let digit, chomp =
            match ind.ToCharArray() |> List.ofArray with
            | [] -> None, None
            | [ c ] when System.Char.IsDigit c -> Some c, None
            | [ c ] -> None, Some c
            | [ a; b ] when System.Char.IsDigit a && not (System.Char.IsDigit b) -> Some a, Some b
            | [ a; b ] when System.Char.IsDigit b && not (System.Char.IsDigit a) -> Some b, Some a
            | _ -> Some 'x', Some 'x' // malformed: falls to the inline-content teaching

        match digit, chomp with
        | _, Some '+' -> Some(Error keepPlus)
        | Some '0', _ -> Some(Error "a block scalar's indentation indicator is 1-9 — 0 is not allowed")
        | Some d, (None | Some '-') when System.Char.IsDigit d -> Some(Ok(chomp.IsNone, Some(int d - int '0')))
        | None, None -> Some(Ok(true, None)) // clip: exactly one trailing newline
        | None, Some '-' -> Some(Ok(false, None)) // strip: none
        | _ -> Some(Error "a block scalar header takes no inline content — the content is the indented lines below")
    else
        None

/// `blockHeaderIndicated` for weir's own `yaml` blocks, which detect
/// content indentation from the first line and take no indicator
let blockHeader (rest: string) : Result<bool, string> option =
    blockHeaderIndicated rest
    |> Option.map (
        Result.bind (function
            | _, Some _ ->
                Error
                    "explicit indentation indicators are not needed in a yaml block — content indentation is detected from the first line"
            | keep, None -> Ok keep)
    )

/// Content comes from the raw lines (blank lines and `#`-shaped lines
/// are bytes inside a block scalar — the filtered view already dropped
/// them), bounded by the first non-blank line at or left of the parent
/// indent. Chomping is semantic: `|` yields one trailing newline, `|-`
/// none; interior blanks become newlines; more-indented lines keep
/// their extra indentation.
let private blockScalar
    (written: Written option)
    (raw: (int * string)[])
    (headerNo: int)
    (parentIndent: int)
    (keep: bool)
    (indicator: int option)
    : Result<Node, string> =
    let content = ResizeArray<int * string>()
    let mutable i = indexAfter raw headerNo

    let mutable stop = false

    while not stop && i < raw.Length do
        let no, line = raw[i]

        // a whitespace-only line is kept raw: bytes beyond the
        // block's indentation are content (PyYAML agrees), bytes
        // at-or-below it are an empty line — extraction decides
        if line.Trim(yamlWs) = "" || indentOf line > parentIndent then
            content.Add(no, line.TrimEnd '\r')
            i <- i + 1
        else
            stop <- true

    let isWsOnly (l: string) = l.Trim(yamlWs) = ""

    // an indentation indicator states the content indentation relative to
    // the parent (PyYAML's reading), so the first line may carry leading
    // spaces; without one it is the first content line's
    let firstIndent =
        content
        |> Seq.filter (fun (_, l) -> not (isWsOnly l))
        |> Seq.tryHead
        |> Option.map (snd >> indentOf)

    match
        firstIndent
        |> Option.map (fun detected -> defaultArg (indicator |> Option.map ((+) parentIndent)) detected)
    with
    | None -> Error $"line {headerNo}: a block scalar header needs an indented block below it"
    | Some cIndent ->
        match content |> Seq.tryFind (fun (_, l) -> not (isWsOnly l) && indentOf l < cIndent) with
        | Some(no, _) -> Error $"line {no}: this line sits left of the block scalar's content indentation"
        | None ->
            let extracted =
                content
                |> Seq.map (fun (_, l) -> if l.Length > cIndent then l.Substring cIndent else "")
                |> Seq.toArray

            // trailing empty lines drop for both forms (keeping them is
            // |+'s job, rejected); a trailing whitespace line beyond the
            // indent is content and stays — dropping it loses bytes
            let mutable last = extracted.Length

            while last > 0 && extracted[last - 1] = "" do
                last <- last - 1

            let body = extracted[.. last - 1] |> String.concat "\n"

            Ok(
                NBlock((if keep then body + "\n" else body), headerNo)
                |> sitsAt written (cIndent - parentIndent)
            )

/// The last content line's number, for the extent-consistency guard
let private blockLastNo (raw: (int * string)[]) (headerNo: int) (parentIndent: int) : int =
    let mutable last = headerNo
    let mutable i = indexAfter raw headerNo

    let mutable stop = false

    while not stop && i < raw.Length do
        let no, line = raw[i]

        if line.Trim(yamlWs) = "" then
            i <- i + 1
        elif indentOf line > parentIndent then
            last <- no
            i <- i + 1
        else
            stop <- true

    last

// ---- the block parser -----------------------------------------------------

// nesting ceiling [D:yaml-depth]: parseBlock recurses once per mapping/
// sequence level, so an adversarial ladder recurses unboundedly (and
// each map level re-scans its extent — cubic in depth, the hang). The
// cap converts that into an immediate located diagnostic. 500 matches
// the expression parser's ceiling [D:depth-guard] and sits far above
// any real manifest (kubectl output nests ~10). The residual per-level
// re-scan within the cap is a known follow-up, not fixed here.
let private maxDepth = 500

let private isDashItem (b: string) =
    b.StartsWith "- " || b.TrimEnd(yamlWs) = "-"

// a line whose content opens with a flow indicator: never a plain key
let private opensFlow (b: string) = b.StartsWith "{" || b.StartsWith "["

// numbered content lines (blank and full-line-comment lines already
// dropped, trailing comments stripped) → one document node. `raw` is
// the unfiltered source — block scalar content reads from it
// [D:block-scalars], because inside a block those dropped lines are bytes.
// `depth` counts the mapping/sequence nesting level [D:yaml-depth].
let rec private parseBlock
    (written: Written option)
    (rawSrc: (int * string)[])
    (lines: (int * string)[])
    (start: int)
    (fin: int)
    (indent: int)
    (depth: int)
    : Result<Node, string> =

    if depth > maxDepth then
        let no = if start < lines.Length then fst lines[start] else 0

        Error
            $"line {no}: yaml nesting is too deep (limit {maxDepth}) — the subset reads real manifests, not adversarial ladders"
    else

        // a block value, with the extent guard: a dedented `#` line inside
        // the extent would strand the deeper lines after it outside the
        // content — refuse rather than silently drop them
        let blockValue
            (no: int)
            (parentIndent: int)
            (keep: bool, indicator: int option)
            (i: int)
            (j: int)
            : Result<Node, string> =
            let lastNo = blockLastNo rawSrc no parentIndent

            match lines[i + 1 .. j - 1] |> Array.tryFind (fun (n2, _) -> n2 > lastNo) with
            | Some(n2, _) ->
                Error
                    $"line {n2}: this line is inside the block scalar's extent but outside its content (a dedented line above it ended the block)"
            | None ->
                // its lines are content, never a comment [D:yaml-comments]
                written |> Option.iter (fun w -> w.Upto <- max w.Upto lastNo)
                blockScalar written rawSrc no parentIndent keep indicator

        // a quoted value whose closing quote sits on a later line
        // [D:quoted-fold]: the continuation lines belong to the scalar and
        // must never reach the block parser. None = not that form — the
        // single-line paths handle it (a closed scalar, the other teachings,
        // scalarCore's own unclosed error when no continuation exists)
        let quotedValue (no: int) (parentIndent: int) (i: int) (j: int) (s: string) : Result<Node, string> option =
            let t = s.Trim(yamlWs)
            let dq = t.StartsWith "\""

            if not (dq || t.StartsWith "'") then
                None
            else
                match scalarCore s with
                | Ok _ -> None
                | Error msg when not (msg.StartsWith "unclosed") -> None
                | Error _ ->
                    match multilineQuoted rawSrc no parentIndent (t.Substring 1) dq with
                    | Error e -> Some(Error e)
                    | Ok(node, lastNo) ->
                        written |> Option.iter (fun w -> w.Upto <- max w.Upto lastNo)

                        // the extent guard, as blockValue's: a deeper line
                        // after the closing quote has no owner
                        match lines[i + 1 .. j - 1] |> Array.tryFind (fun (n2, _) -> n2 > lastNo) with
                        | Some(n2, _) ->
                            Some(
                                Error
                                    $"line {n2}: this line sits inside the quoted scalar's indentation but after its closing quote"
                            )
                        | None -> Some(Ok node)

        // a scalar that starts on the line below its key or dash is still
        // that key's value [D:yaml-indent-indicator]: a block scalar's
        // content and its indentation indicator are measured from the
        // owner's column, not the header's, and a quoted scalar's
        // continuation lines sit right of the owner. None = a nested block
        let below (i: int) (j: int) (ownerIndent: int) : Result<Node, string> option =
            let no, line = lines[i + 1]

            match blockHeaderIndicated line with
            | Some(Error msg) -> Some(Error $"line {no}: {msg}")
            | Some(Ok header) -> Some(blockValue no ownerIndent header (i + 1) j)
            | None -> quotedValue no ownerIndent (i + 1) j line

        // is the (content) line at `k` a block-sequence item at exactly
        // `col`? kubectl's zero-indent form puts a sequence at the same
        // column as its parent mapping key
        let isSeqAt (col: int) (k: int) =
            k < fin
            && indentOf (snd lines[k]) = col
            && isDashItem ((snd lines[k]).Substring col)

        // the extent of a same-indent block sequence starting at `k`: the
        // run of lines at indent >= col, stopping at the first line that
        // dedents below `col` (a sibling mapping key sits at exactly `col`
        // but is not a `- ` line, so it too begins the sequence's parse —
        // the sequence loop itself stops on the first non-`- ` line at col)
        let seqExtent (col: int) (k: int) =
            let mutable e = k + 1

            while e < fin && (indentOf (snd lines[e]) > col || isSeqAt col e) do
                e <- e + 1

            e

        // every line in [start, fin) belongs to this block (the caller's
        // extent), so one left of `indent` sits between the parent's level
        // and this block's — no owner; dropping it would lose data
        let misIndented (no: int) (col: int) =
            $"line {no}: this line is indented less than the block it belongs to (its siblings start at column {col + 1}) — align it with them or with its parent"

        // a tab where indentation is read [D:yaml-ws]: YAML indents with
        // spaces only, and reading the tab as nothing would flatten the
        // nesting silently
        let tabAt (raw: string) (ind: int) = ind < raw.Length && raw[ind] = '\t'

        let tabIndented (no: int) =
            $"line {no}: a tab indents this line — YAML indents with spaces only; replace the tabs with spaces"

        if start >= fin then
            Ok(
                NNull(
                    if start > 0 && start <= lines.Length then
                        fst lines[start - 1]
                    else
                        0
                )
            )
        else
            let firstNo, firstRaw = lines[start]
            let firstBody = firstRaw.Substring indent

            if tabAt firstRaw (indentOf firstRaw) then
                Error(tabIndented firstNo)
            elif isDashItem firstBody then
                // a block sequence: items at exactly this indent
                let rec items i acc =
                    if i >= fin then
                        Ok(List.rev acc)
                    else
                        let no, raw = lines[i]
                        let ind = indentOf raw

                        if tabAt raw ind then
                            Error(tabIndented no)
                        elif ind < indent then
                            Error(misIndented no indent)
                        elif ind > indent then
                            Error $"line {no}: unexpected indentation (a sequence item line must start with '- ')"
                        elif not (isDashItem (raw.Substring indent)) then
                            Error $"line {no}: expected a '- ' sequence item at this indentation"
                        else
                            // the comment lines above the item are its own
                            // [D:yaml-comments]
                            let before =
                                match written with
                                | Some w -> takeBefore w rawSrc no indent
                                | None -> []

                            // the item's content: rest of this line at virtual
                            // indent+2, plus deeper lines until the next sibling
                            let mutable j = i + 1

                            while j < fin && indentOf (snd lines[j]) > indent do
                                j <- j + 1

                            let inline' =
                                raw.Substring(indent + (if raw.Substring(indent).TrimEnd(yamlWs) = "-" then 1 else 2))

                            let itemR =
                                match blockHeaderIndicated inline' with
                                | Some(Error msg) -> Error $"line {no}: {msg}"
                                | Some(Ok header) -> blockValue no indent header i j
                                | None ->

                                    if inline'.Trim yamlWs = "" then
                                        match (if j > i + 1 then below i j indent else None) with
                                        | Some r -> r
                                        | None ->
                                            // the item is the nested block below, at
                                            // its own column (or null)
                                            let col =
                                                if j > i + 1 then
                                                    indentOf (snd lines[i + 1])
                                                else
                                                    indent + 2

                                            parseBlock written rawSrc lines (i + 1) j col (depth + 1)
                                    else
                                        let inlineT = inline'.TrimStart(yamlWs)

                                        let nested col =
                                            let shifted =
                                                Array.append
                                                    [| no, String.replicate col " " + inlineT |]
                                                    lines[i + 1 .. j - 1]

                                            parseBlock written rawSrc shifted 0 shifted.Length col (depth + 1)
                                            |> Result.map (sitsAt written (col - indent))

                                        match (if j = i + 1 then emptyFlow no inline' else None) with
                                        | Some node ->
                                            // an empty flow collection as a sequence item
                                            Ok node
                                        | None when isDashItem inlineT ->
                                            // a sequence nested on the dash line, `- - x`, any
                                            // depth — PyYAML's reading [D:yaml-inline-nested-seq]:
                                            // the inner sequence's column is the one after the
                                            // dash's gap, as a compact map item's is
                                            let col = indent + 2 + indentOf inline'

                                            // each level keeps its own copy of the line's rest, so a
                                            // dash ladder retains about (col / 2) x its length:
                                            // bound the product [D:yaml-inline-nested-seq]
                                            if int64 col * int64 inlineT.Length > 32_000_000L then
                                                Error
                                                    $"line {no}: yaml nesting is too deep for a line this long — split the item over several lines"
                                            else
                                                nested col
                                        | None when
                                            // populated flow in item position: `- {a: 1}`
                                            // would otherwise be mis-split into a compact
                                            // map key `{a` — route it to the scalar path so
                                            // the block-only teaching fires [D:yaml-empty-flow]
                                            (let t = inline'.Trim(yamlWs) in t.StartsWith "{" || t.StartsWith "[")
                                            ->
                                            parseScalar written no inline'
                                        | None ->

                                            match splitKeyR inline' with
                                            | Error msg -> Error $"line {no}: {msg}"
                                            | Ok(Some _) ->
                                                // compact map item: `- key: v` — the first
                                                // entry lives on this line at the column
                                                // after the dash's gap (`-   x: 1` puts its
                                                // siblings at indent+4, the 4-indent style)
                                                nested (indent + 2 + indentOf inline')
                                            | Ok None ->
                                                match quotedValue no indent i j inline' with
                                                | Some r -> r
                                                | None ->
                                                    if j > i + 1 then
                                                        Error
                                                            $"line {no}: a scalar sequence item cannot have a nested block"
                                                    else
                                                        parseScalar written no inline'

                            match itemR with
                            | Error e -> Error e
                            | Ok item ->
                                match written with
                                | Some w ->
                                    let after = takeAfter w rawSrc indent

                                    triviaOf before after (takeTail w no)
                                    |> Option.iter (fun t -> w.NodeTrivia[item] <- t)
                                | None -> ()

                                items j (item :: acc)

                items start [] |> Result.map (fun its -> NSeq(its, firstNo))
            elif opensFlow firstBody && (fin > start + 1 || (emptyFlow firstNo firstBody).IsNone) then
                // populated flow opening a line would otherwise be mis-split
                // into a key `{a` — the block-only teaching fires
                // [D:yaml-empty-flow]
                parseScalar written firstNo firstBody
            else
                match splitKeyR firstBody with
                | Error msg -> Error $"line {firstNo}: {msg}"
                | Ok(Some _) ->
                    // a block map: entries at exactly this indent
                    let rec entries i acc (seen: Set<string>) =
                        if i >= fin then
                            Ok(List.rev acc)
                        else
                            let no, raw = lines[i]
                            let ind = indentOf raw

                            if tabAt raw ind then
                                Error(tabIndented no)
                            elif ind < indent then
                                Error(misIndented no indent)
                            elif ind > indent then
                                Error $"line {no}: unexpected indentation"
                            elif isDashItem (raw.Substring indent) then
                                Error
                                    $"line {no}: a '- ' sequence item cannot sit among a mapping's keys — put the sequence under a key of its own ('items:' on the line above)"
                            elif opensFlow (raw.Substring indent) then
                                match parseScalar written no (raw.Substring indent) with
                                | Error e -> Error e
                                | Ok _ -> Error $"line {no}: expected 'key: value' in this mapping"
                            else
                                match splitKeyR (raw.Substring indent) with
                                | Error msg -> Error $"line {no}: {msg}"
                                | Ok None -> Error $"line {no}: expected 'key: value' in this mapping"
                                | Ok(Some(key, rest)) ->
                                    let plain = not (isQuotedKey (raw.Substring indent))

                                    if plain then
                                        markPlainKey key

                                    if plain && key = "<<" then
                                        // another reader merges the value into
                                        // this mapping; weir would keep it as one
                                        // entry [D:yaml-merge-key]
                                        Error
                                            $"line {no}: a merge key (<<) is outside the yaml subset — weir does not merge: write the keys out, or quote it (\"<<\") for a key of that name"
                                    elif seen.Contains key then
                                        Error $"line {no}: duplicate key '{Weir.Types.excerpt key}'"
                                    else
                                        // the comment lines above the entry are
                                        // its own [D:yaml-comments]
                                        let before =
                                            match written with
                                            | Some w -> takeBefore w rawSrc no indent
                                            | None -> []

                                        let mutable j = i + 1

                                        while j < fin && indentOf (snd lines[j]) > indent do
                                            j <- j + 1

                                        // a valueless key followed by a block sequence at
                                        // the same indent (kubectl's zero-indent form): the
                                        // sequence is the value — consume its whole extent
                                        let seqValue = rest.Trim yamlWs = "" && j = i + 1 && isSeqAt indent (i + 1)

                                        let jSeq = if seqValue then seqExtent indent (i + 1) else j

                                        let valueR =
                                            match blockHeaderIndicated rest with
                                            | Some(Error msg) -> Error $"line {no}: {msg}"
                                            | Some(Ok header) -> blockValue no indent header i j
                                            | None ->

                                                if seqValue then
                                                    parseBlock written rawSrc lines (i + 1) jSeq indent (depth + 1)
                                                    |> Result.map (sitsAt written 0)
                                                elif rest.Trim yamlWs = "" then
                                                    if j > i + 1 then
                                                        match below i j indent with
                                                        | Some r -> r
                                                        | None ->
                                                            let col = indentOf (snd lines[i + 1])

                                                            parseBlock written rawSrc lines (i + 1) j col (depth + 1)
                                                            |> Result.map (sitsAt written (col - indent))
                                                    else
                                                        Ok(NNull no)
                                                else
                                                    match quotedValue no indent i j rest with
                                                    | Some r -> r
                                                    | None ->
                                                        if j > i + 1 then
                                                            Error
                                                                $"line {no}: '{Weir.Types.excerpt key}' has both an inline value and a nested block"
                                                        else
                                                            emptyFlow no rest
                                                            |> Option.map Ok
                                                            |> Option.defaultWith (fun () ->
                                                                parseScalar written no rest)

                                        match valueR with
                                        | Error e -> Error e
                                        | Ok v ->
                                            // an entry's comments ride its key string;
                                            // the empty key is one shared string
                                            match written with
                                            | Some w when key <> "" ->
                                                let after = takeAfter w rawSrc indent

                                                triviaOf before after (takeTail w no)
                                                |> Option.iter (fun t -> w.KeyTrivia[key] <- t)
                                            | _ -> ()

                                            entries jSeq ((key, v) :: acc) (seen.Add key)

                    entries start [] Set.empty |> Result.map (fun es -> NMap(es, firstNo))
                | Ok None ->
                    match blockHeaderIndicated firstBody with
                    | Some(Error msg) -> Error $"line {firstNo}: {msg}"
                    | Some(Ok header) ->
                        // a whole-document block scalar: `|` at the doc root
                        blockValue firstNo indent header start fin
                    | None ->
                        if fin > start + 1 then
                            Error $"line {firstNo}: expected 'key:' or '- ' at this indentation"
                        else
                            emptyFlow firstNo firstBody
                            |> Option.map Ok
                            |> Option.defaultWith (fun () -> parseScalar written firstNo firstBody)

/// Parse numbered raw lines into documents (`---` separated, indent-0
/// separators only; a leading `---` is allowed, a `...` ends a document)
let private parseDocsRaw (written: Written option) (numbered: (int * string) list) : Result<Node list, string> =
    // a byte order mark is the stream's encoding signature, and may open
    // each document: it is no character of the first key [D:yaml-bom]
    let numbered =
        let bom = "\uFEFF"

        let rec go (first: bool) (acc: (int * string) list) (rest: (int * string) list) =
            match rest with
            | [] -> List.rev acc
            | (no, raw: string) :: tail ->
                let raw = if first && raw.StartsWith bom then raw.Substring 1 else raw
                let marker = let t = raw.TrimEnd yamlWs in t = "---" || t = "..."
                go marker ((no, raw) :: acc) tail

        go true [] numbered

    let content =
        numbered
        |> List.filter (fun (no, raw) ->
            let t = raw.TrimEnd yamlWs

            // a directive starts at column 0 [D:block-scalars]; an
            // indented `%` line is block-scalar content (a LogFormat)
            if t.StartsWith "%" then
                true // kept so the rejection below fires with its line
            else
                t <> "" && not (t.TrimStart(yamlWs).StartsWith "#"))
        |> List.map (fun (no, raw) ->
            let stripped = stripTrailingComment raw

            // the comment the line ends in waits for its owner
            // [D:yaml-comments]
            match written with
            | Some w when stripped.Length < (raw.TrimEnd yamlWs).Length -> w.Tails[no] <- raw.Substring stripped.Length
            | _ -> ()

            no, stripped)
        |> List.filter (fun (_, raw) -> raw.Trim yamlWs <> "")

    match content |> List.tryFind (fun (_, raw) -> raw.StartsWith "%") with
    | Some(no, _) -> Error $"line {no}: directives are outside the yaml subset"
    | None ->

        match
            content
            |> List.tryFind (fun (_, raw) -> raw.StartsWith "? " || raw.TrimStart(yamlWs).StartsWith "? ")
        with
        | Some(no, _) -> Error $"line {no}: complex keys are outside the yaml subset"
        | None ->

            // split into docs on indent-0 `---`
            let docs = ResizeArray<ResizeArray<int * string>>()
            docs.Add(ResizeArray())

            // content on a marker's own line starts a document in YAML; read
            // as a key of the document above, that document would hold what
            // another reader sees as the next one [D:yaml-marker-line]
            let onMarker =
                content
                |> List.tryFind (fun (_, raw) ->
                    (raw.StartsWith "---" || raw.StartsWith "...")
                    && raw.Length > 3
                    && (raw[3] = ' ' || raw[3] = '\t')
                    && raw.TrimEnd(yamlWs).Length > 3)

            for (no, raw) in content do
                // `...` is the spec's document-end marker: it closes the
                // document as `---` does, and a following `---` opens no
                // empty one
                if raw.TrimEnd(yamlWs) = "---" || raw.TrimEnd(yamlWs) = "..." then
                    if docs[docs.Count - 1].Count > 0 then
                        docs.Add(ResizeArray())
                else
                    docs[docs.Count - 1].Add((no, raw))

            let rawArr = Array.ofList numbered

            let rec build (acc: Node list) (ds: (int * string)[] list) =
                match ds with
                | [] -> Ok(List.rev acc)
                | d :: rest ->
                    if d.Length = 0 then
                        build acc rest
                    else
                        let baseIndent = indentOf (snd d[0])

                        let seen =
                            match written with
                            | Some w -> w.Upto
                            | None -> 0

                        match parseBlock written rawArr d 0 d.Length baseIndent 0 with
                        | Error e -> Error e
                        | Ok node ->
                            let reached =
                                match written with
                                | Some w -> w.Upto
                                | None -> 0

                            // a document that is no block owns its comments
                            // by its node [D:yaml-comments]
                            match written, node with
                            | Some _, (NMap(_ :: _, _) | NSeq(_ :: _, _)) -> ()
                            | Some w, _ ->
                                let no = fst d[0]
                                // a block scalar already accounted for its
                                // own lines: the lines above it stand
                                w.Upto <- seen
                                let before = takeBefore w rawArr no baseIndent
                                w.Upto <- max w.Upto reached
                                let after = takeAfter w rawArr 0

                                triviaOf before after (takeTail w no)
                                |> Option.iter (fun t -> w.NodeTrivia[node] <- t)
                            | None, _ -> ()

                            build (node :: acc) rest

            match onMarker with
            | Some(no, raw) ->
                Error
                    $"line {no}: content after the document marker '{raw.Substring(0, 3)}' is outside the yaml subset — start the document on the next line"
            | None -> build [] (docs |> Seq.map (fun d -> d.ToArray()) |> List.ofSeq)

/// a document's elements as numbered physical lines: an element holding
/// newlines (a joined string — json and toml read those too) is several
/// lines, `\r\n` included, numbered on through the whole input so a
/// message's line is the joined document's line
let numberLines (elements: seq<string>) : (int * string) list =
    elements
    |> Seq.collect (fun (e: string) ->
        if e.IndexOf '\n' < 0 then
            Seq.singleton e
        else
            let parts = e.Split '\n'

            parts
            |> Seq.mapi (fun i (l: string) ->
                if i < parts.Length - 1 && l.EndsWith "\r" then
                    l.Substring(0, l.Length - 1)
                else
                    l))
    |> Seq.mapi (fun i l -> i + 1, l)
    |> List.ofSeq

/// the parse's messages quote the document's keys and scalars
/// [D:error-data-escape]: they render visibly, never drive the terminal
let parseDocs (numbered: (int * string) list) : Result<Node list, string> =
    parseDocsRaw None numbered |> Result.mapError Weir.Types.quoteData

/// `parseDocs`, with what the parse keeps of how the document was
/// written [D:yaml-layout] [D:yaml-spelling]
let parseDocsWritten (numbered: (int * string) list) : Result<Node list * Written, string> =
    let written = Written()

    parseDocsRaw (Some written) numbered
    |> Result.map (fun docs -> docs, written)
    |> Result.mapError Weir.Types.quoteData

// ---- the render-side scalar law -------------------------------------------

// the resolvers' number and timestamp forms [D:yaml-plain-resolvers],
// each wider than any one reader's [D:yaml-digit-head]: `_` and `,`
// count as digits (go-yaml drops the first before it reads, Psych the
// second), a base prefix is either case, an exponent needs no digits,
// a date takes any tail
let private typedForm =
    lazy
        (let d = "[0-9_,]"

         System.Text.RegularExpressions.Regex(
             "^[-+]?(?:"
             + $"[0-9]{d}*(?:\\.{d}*)?(?:[eE][-+]?{d}*)?"
             + $"|\\.(?:{d}+(?:[eE][-+]?{d}*)?|[eE][-+]?{d}*)"
             + "|0(?:[bB][01_,]*|[oO][0-7_,]*|[xX][0-9a-fA-F_,]*)"
             + $"|[0-9]{d}*(?::{d}*)+(?:\\.{d}*)?"
             + "|[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:[Tt \\t].*)?"
             + ")\\z",
             System.Text.RegularExpressions.RegexOptions.CultureInvariant
         ))

// a head only a number or a timestamp has — an optional sign, then a
// digit or a dot — and a form some reader types [D:yaml-digit-head]: a
// digit head that fits none (a short SHA, a version, a quantity, an
// address) is a string to every reader. A signed or digit-headed text
// is asked again with its `_` dropped, as go-yaml reads it (`0_x1f`,
// `+_1`, `1e_+5`). weir's own reader (Int64/Double parse) is checked
// directly so the write side can never drift from it
let private looksNumeric (s: string) =
    let typed (t: string) =
        let h =
            if t.Length > 1 && (t[0] = '-' || t[0] = '+') then
                t[1]
            else
                (if t.Length > 0 then t[0] else ' ')

        ((h >= '0' && h <= '9') || h = '.') && typedForm.Value.IsMatch t

    typed s
    || (s.Length > 1
        && ((s[0] >= '0' && s[0] <= '9') || s[0] = '+' || s[0] = '-')
        && s.Contains '_'
        && typed (s.Replace("_", "")))
    || fst (System.Int64.TryParse s)
    || fst (
        System.Double.TryParse(
            s,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture
        )
    )

let private ambiguousPlain =
    // the reverse-Norway set: a plain rendering a YAML reader would
    // mis-type — booleans in three casings (the 1.1 legacy set, with
    // go-yaml v2's y/Y/n/N), null forms, the float specials (.inf/.nan
    // families) — a reader types those as floats — and 1.1's merge
    // `<<` and value `=` keys [D:yaml-plain-resolvers]
    set [
        "y"
        "Y"
        "n"
        "N"
        "<<"
        "="
        "true"
        "false"
        "yes"
        "no"
        "on"
        "off"
        "null"
        "~"
        "True"
        "False"
        "Yes"
        "No"
        "On"
        "Off"
        "Null"
        "TRUE"
        "FALSE"
        "YES"
        "NO"
        "ON"
        "OFF"
        "NULL"
        ".inf"
        ".Inf"
        ".INF"
        "+.inf"
        "+.Inf"
        "+.INF"
        "-.inf"
        "-.Inf"
        "-.INF"
        ".nan"
        ".NaN"
        ".NAN"
    ]

// the two noncharacters YAML's printable set leaves out of the BMP
// [D:yaml-nonchar-escape]: never written raw
let isNonchar (c: char) = c = '\uFFFE' || c = '\uFFFF'

// the quotes a plain spelling needs to read back as the same text at
// all — the part of the law that is not about a reader's type
let private structuralQuote (s: string) =
    s = ""
    || s <> s.Trim()
    || s.Contains '\n'
    || s.Contains ": "
    || s.EndsWith ":"
    || s.Contains " #" // a mid-line comment marker would truncate the value
    || "-?[]{},#&*!|>'\"%@`".Contains s[0]
    || (s.StartsWith "- ")
    // a leading `...` reads as a document end, a leading U+FEFF as a
    // byte-order mark a reader strips
    || s.StartsWith "..."
    || s[0] = '\uFEFF'
    // past Char.IsControl: U+2028/U+2029 are line breaks to a YAML
    // reader but not IsControl, so they must force quoting too
    || s
       |> Seq.exists (fun c -> System.Char.IsControl c || c = '\u2028' || c = '\u2029' || isNonchar c)

let private needsQuote (s: string) =
    structuralQuote s || ambiguousPlain.Contains s || looksNumeric s // "007", "1e5", "1.5" must not re-read as numbers

/// A plain scalar's text that reads back as that scalar wherever a value
/// is written — after a key, as a sequence item, as a document — so the
/// quotes weir would add are about a reader's type alone, and what a
/// document wrote plain can stand [D:yaml-spelling]. A flag (`--port=80`,
/// `-v`) is one; a dash and a blank opens a sequence and is not
let plainKeeps (s: string) : bool =
    let flag =
        s.Length > 1
        && s[0] = '-'
        && s[1] <> ' '
        && s[1] <> '\t'
        && not (s.StartsWith "---")
        && not (structuralQuote ("x" + s.Substring 1))

    s <> ""
    && s[0] <> ':'
    && not (s.Contains "\t#")
    && (flag || not (structuralQuote s))

/// a plain scalar weir would quote whose plain spelling can stand
/// [D:yaml-spelling]: what a document read without a type keeps. Asked
/// of every plain scalar of such a read, so the common word is turned
/// away on its first character
let plainSpelled (s: string) : bool =
    s.Length > 0
    && (let c = s[0]

        let typed =
            (s.Length <= 5 && ambiguousPlain.Contains s)
            || ((System.Char.IsDigit c
                 || c = '+'
                 || c = '-'
                 || c = '.'
                 || c = 'i'
                 || c = 'I'
                 || c = 'n'
                 || c = 'N')
                && looksNumeric s)

        (typed || c = '-') && plainKeeps s && needsQuote s)

/// Render a string scalar per the quoting law [D:yaml-v1]: plain when a
/// reader cannot mis-type it, double-quoted otherwise — the
/// reverse-Norway rule: `"no"`, `"007"`, `"1e5"` get quotes so no YAML
/// reader turns them into bool/number. Every control character and
/// unicode line break is escaped inside the quotes (\r \N \L \P, \xNN
/// for the rest): a raw CR/NEL/LS in a quoted scalar is a line break
/// to a YAML reader and the value changes
let renderScalar (s: string) : string =
    if not (needsQuote s) then
        s
    else
        let sb = System.Text.StringBuilder()
        sb.Append '"' |> ignore

        for c in s do
            (match c with
             | '"' -> sb.Append "\\\"" |> ignore
             | '\\' -> sb.Append "\\\\" |> ignore
             | '\n' -> sb.Append "\\n" |> ignore
             | '\t' -> sb.Append "\\t" |> ignore
             | '\r' -> sb.Append "\\r" |> ignore
             | '\u0085' -> sb.Append "\\N" |> ignore
             | '\u2028' -> sb.Append "\\L" |> ignore
             | '\u2029' -> sb.Append "\\P" |> ignore
             // escaped, so no reader takes it for a byte-order mark
             | '\uFEFF' -> sb.Append "\\uFEFF" |> ignore
             // ToString, not sprintf: printf's generic specialization
             // is reflection under AOT and this arm must run there
             | c when System.Char.IsControl c || isNonchar c ->
                 (if int c < 256 then
                      sb.Append("\\x").Append((int c).ToString "X2")
                  else
                      sb.Append("\\u").Append((int c).ToString "X4"))
                 |> ignore
             | c -> sb.Append c |> ignore)

        sb.Append '"' |> ignore
        sb.ToString()

/// Render a mapping key: a key the document wrote plain writes plain
/// again, even when a reader types it (`200:`, `true:`, `0644:`) — the
/// source's own spelling [D:yaml-key-spelling]; any other key, or one
/// whose plain text would not read back as the same key, takes
/// renderScalar's law
let renderKey (k: string) : string =
    match plainKeys.TryGetValue k with
    // the merge and value keys are structure to a YAML 1.1 reader: quoted
    // whatever the document spelled [D:yaml-merge-key]
    | true, _ when not (structuralQuote k) && k <> "<<" && k <> "=" -> k
    | _ -> renderScalar k
