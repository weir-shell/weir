module Weir.Fmt

open Weir.Ast

// fmt trims only what the parser skips as whitespace: any other
// character (U+3000, U+2028, a BOM) is a token to the parser, so
// trimming it would change whether the file checks
let private parserWs = [| ' '; '\t'; '\r'; '\n' |]

let private indentOf (s: string) =
    s |> Seq.takeWhile ((=) ' ') |> Seq.length

let collectBareUses (e: Expr) : (Span * string) list =
    // traversal is Ast.exprChildren's job; only EVar collects — and a name
    // a binder holds is that binding inside its scope, never the bare
    // member [D:repl-save-scope]
    let acc = ResizeArray<Span * string>()

    let binders (p: Pattern) (bound: Set<string>) =
        patternBinders p |> List.fold (fun b (n, _) -> Set.add n b) bound

    let rec walk (bound: Set<string>) (e: Expr) =
        match e.Kind with
        | EVar name when Map.containsKey name Builtins.bareAliasHomes && not (bound.Contains name) ->
            acc.Add(e.Span, name)
        | ELet(n, _, v, body) ->
            walk bound v
            walk (Set.add n bound) body
        | ELetPat(p, v, body) ->
            walk bound v
            walk (binders p bound) body
        | ELambda(p, _, body) -> walk (Set.add p bound) body
        | ELambdaPat(p, body) -> walk (binders p bound) body
        | EMatch(scrut, arms) ->
            walk bound scrut

            for p, guard, body in arms do
                let armBound = binders p bound
                guard |> Option.iter (walk armBound)
                walk armBound body
        | EWithin(_, binder, arg, opts, body) ->
            arg |> Option.iter (walk bound)
            opts |> Option.iter (walk bound)

            walk
                (match binder with
                 | Some(n, _) -> Set.add n bound
                 | None -> bound)
                body
        | ERetry(_, opts, watch, body, until) ->
            walk bound opts
            watch |> Option.iter (walk bound)
            walk bound body
            until |> Option.iter (fun ((n, _), pred) -> walk (Set.add n bound) pred)
        | _ -> exprChildren e |> List.iter (walk bound)

    walk Set.empty e
    List.ofSeq acc

// ---------------------------------------------------------------------------
// weir fmt <script> [D:fmt-v1] plus intra-line respace [D:fmt-respace]
// (v2): collapse space runs, pad record braces, tidy `;` — under a
// parse-shape safety check: each respaced statement must sexpr-match
// its original (same permissive resolver on both sides) or that
// statement reverts to its pre-respace text. Comments keep their
// text; re-flowing stays parked. Pipe-headed lines keep the column-0
// shell style if they use it.

// `///` doc canonicalization [D:doc-comments]: a doc rides the indent of
// the declaration it attaches to (the line right after the run, if that
// is real code). Docs are transparent to assembly, so re-indenting one
// never changes the logical lines — the safety re-check still holds, and
// the output is always clean under the doc-alignment lint. Idempotent:
// an already-anchored doc is left where it is.
let private canonicalizeDocs (out: string list) : string list =
    let isDoc (s: string) = s.TrimStart(parserWs).StartsWith "///"

    let isCode (s: string) =
        (Assemble.stripComment s).Trim(parserWs) <> ""

    let arr = List.toArray out
    // district content is bytes [D:content-bytes] — a ///-shaped line
    // inside one is data, never re-anchored
    let masked = Assemble.districtContentMask out

    // where the run of doc lines holding each line ends, found in one
    // pass from the bottom
    let runEnd = Array.create (arr.Length + 1) arr.Length

    for i in arr.Length - 1 .. -1 .. 0 do
        runEnd[i] <- if isDoc arr[i] then runEnd[i + 1] else i

    for i in 0 .. arr.Length - 1 do
        if not masked[i] && isDoc arr[i] then
            let j = runEnd[i + 1]

            // a run followed by content sits inside the block (an
            // outdented comment never ends a district) — no anchor
            if j < arr.Length && isCode arr[j] && not masked[j] then
                let anchor = arr[j].Length - arr[j].TrimStart(parserWs).Length
                arr[i] <- String.replicate anchor " " + arr[i].TrimStart(parserWs)

    List.ofArray arr

// district markers ride the binding line [D:district-canonical]: a
// marker alone on a continuation line (`let x =` / `    <<<`) merges
// up onto the line it continues — the assembler joins the two with a
// single space, so the merged line assembles to the same logical text
// and the rewrite is lossless by construction (the caller verifies and
// reverts wholesale on any mismatch). Content lines are bytes and stay
// put — their indentation is relative to the first content line, so
// the main pass re-anchors them under the merged marker's depth. A
// close line between the binding indent and the old marker indent
// (`    |> f` under a next-line marker) outdents with the marker, or
// it would read as content; deeper statement-tail lines ride the same
// uniform shift.
let private canonicalizeDistrictMarkers (body: string list) : string list =
    let arr = List.toArray body

    let isBlank (s: string) = s.Trim(parserWs) = ""

    // the whole piece must be the marker — `<<<`, `$<<<`, `yaml` plus
    // its marker-line modifiers (`patch`, `by=`, `schema=`), nothing
    // else
    let markerOnly (piece: string) =
        match (Assemble.classifyPiece piece).Marker with
        | Assemble.MarkerKind.NoMarker -> false
        | Assemble.MarkerKind.Heredoc -> piece = "<<<" || piece = "$<<<"
        | _ -> Parser.yamlMarkerLen piece = piece.Length

    let out = ResizeArray<string>()
    // the arming marker line's original indent while its content pends
    let mutable armed: int option = None
    // after a merge: the merged line's indent, waiting for the close line
    let mutable pendingShift: int option = None
    // (delta, floor): statement-tail lines deeper than floor outdent by delta
    let mutable tailShift: (int * int) option = None

    let shifted (raw: string) (ind: int) =
        match tailShift with
        | Some(delta, floor) when ind > floor ->
            String.replicate (max floor (ind - delta)) " " + raw.TrimStart(parserWs)
        | _ -> raw

    for i in 0 .. arr.Length - 1 do
        let raw = arr[i]
        let code = Assemble.stripComment raw

        if isBlank raw then
            out.Add raw
        elif code.Trim(parserWs) = "" then
            // comment-only: rides a live tail shift, otherwise verbatim
            // (content bytes and transparent comments alike)
            out.Add(shifted raw (indentOf raw))
        else
            let ind = indentOf code

            match armed with
            | Some m when ind > m -> out.Add(shifted raw ind) // content is bytes
            | _ ->
                // leaving content: a close line above the merged indent must
                // outdent with the marker, and the statement tail rides along
                (match armed, pendingShift with
                 | Some _, Some newBase when ind > newBase -> tailShift <- Some(ind - newBase, newBase)
                 | _ -> ())

                if armed.IsSome then
                    armed <- None
                    pendingShift <- None

                (match tailShift with
                 | Some(_, floor) when ind <= floor -> tailShift <- None
                 | _ -> ())

                let raw = shifted raw ind
                let code = Assemble.stripComment raw
                let ind = indentOf code
                let piece = code.TrimStart(parserWs)

                let mergeTarget =
                    if markerOnly piece && ind > 0 && i > 0 && out.Count > 0 then
                        // the physically previous line, and it must be code
                        // (adjacency: blanks and comments never sit between),
                        // shallower, and comment-free (a trailing comment has
                        // nowhere to go once the marker takes the line end)
                        let prevRaw = arr[i - 1]
                        let prev = out[out.Count - 1]

                        if
                            not (isBlank prevRaw)
                            && (Assemble.stripComment prevRaw).Trim(parserWs) <> ""
                            && indentOf (Assemble.stripComment prev) < ind
                            && (Assemble.stripComment prev).TrimEnd(parserWs) = prev.TrimEnd(parserWs)
                        then
                            Some prev
                        else
                            None
                    else
                        None

                match mergeTarget with
                | Some prev ->
                    out[out.Count - 1] <- prev.TrimEnd(parserWs) + " " + raw.TrimStart(parserWs).TrimEnd(parserWs)
                    armed <- Some ind // the OLD marker indent still bounds the content
                    pendingShift <- Some(indentOf (Assemble.stripComment prev))
                | None ->
                    out.Add raw

                    if Assemble.isMarkerPiece piece then
                        armed <- Some ind

    List.ofSeq out

// an open bracket as fmt tracks it: inside one, a line that is not a
// new entry or a closer moves by the delta (formatted − original indent)
// of the line it continues [D:fmt-bracket-shift]
type private OpenBracket = {
    Kind: char
    // formatted column
    Col: int
    Stroustrup: bool
    // the opener line's formatted indent
    LineIndent: int
    // the opener line's original indent
    OrigLineIndent: int
    // first entry's formatted column (inline `{`/`[`) [D:field-alignment]
    Anchor: int option
    // entries' original indent; a deeper line continues an entry
    EntryIndent: int option
    Delta: int
}

// the column of a `match` keyword heading the arms below a line that
// ends `with`, past the line's start: outside string literals, a whole
// word (not `matched`, `x.match`)
let private midLineMatchHead (code: string) : int option =
    let code = code.TrimEnd(parserWs)

    if not (code.EndsWith " with") then
        None
    else
        let isIdent c =
            System.Char.IsLetterOrDigit c || c = '_' || c = '.' || c = '\''

        let mutable inStr = false
        let mutable found = None
        let mutable i = 0

        while i < code.Length do
            let c = code[i]

            if inStr then
                if c = '\\' then
                    i <- i + 1
                elif c = '"' then
                    inStr <- false
            elif c = '"' then
                inStr <- true
            elif
                i > 0
                && System.String.CompareOrdinal(code, i, "match ", 0, 6) = 0
                && not (isIdent code[i - 1])
            then
                found <- Some i

            i <- i + 1

        found

// `lineOffset`: the physical lines above `body` (a shebang), so an error
// names the file's own line number
let private formatLinesCore (lineOffset: int) (body: string list) : Result<string list, string> =
    // a line's trailing whitespace is layout, except where it is data
    // [D:fmt-data-ends]: on a line that ends inside an open string (the
    // join carries it into the value) and on district content, which is
    // bytes [D:content-bytes]. `keepOf` marks those lines of a text
    let keepOf (ls: string list) : bool[] =
        let arr = List.toArray ls
        let keep = Assemble.districtContentMask ls

        match ls |> List.mapi (fun i l -> i + 1, l) |> Assemble.assemble with
        | Ok lls ->
            for ll in lls do
                let mutable st = Assemble.stringStart

                for (_, pl, _) in ll.Segments do
                    let i = pl - 1

                    if i >= 0 && i < arr.Length then
                        st <- Assemble.stringStep st ("\n" + Assemble.stripComment arr[i])

                        if Assemble.isInsideString st then
                            keep[i] <- true
        | Error _ -> ()

        keep

    // both equivalence passes hand the assembler what the script reader
    // hands it [D:one-pipeline] — comment lines included, since inside a
    // block they are content — less the trailing whitespace that is layout
    let logicalWith (keep: bool[]) (off: int) (ls: string list) =
        ls
        |> List.mapi (fun i l ->
            i + 1 + off,
            (if i < keep.Length && keep[i] then
                 l
             else
                 l.TrimEnd(parserWs)))
        |> Assemble.assemble

    let logicalOf (ls: string list) = logicalWith (keepOf ls) 0 ls

    let texts (lls: Assemble.LogicalLine list) = lls |> List.map (fun ll -> ll.Text)

    let body =
        // adopt the canonical marker layout only under proof: the
        // merged lines must assemble to the byte-identical logical
        // text [D:district-canonical] — anything else keeps the source
        // layout
        let candidate = canonicalizeDistrictMarkers body

        if candidate = body then
            body
        else
            match logicalOf body, logicalOf candidate with
            | Ok a, Ok b when texts a = texts b -> candidate
            | _ -> body

    // the gate reads comment lines as the script reader does: inside a
    // heredoc they are content and can break its layout [D:one-pipeline]
    let keep = keepOf body

    let gate =
        logicalWith keep lineOffset body
        |> Result.bind (fun lls ->
            body
            |> List.mapi (fun i l -> i + 1 + lineOffset, l)
            |> Assemble.assemble
            |> Result.map (fun _ -> lls))

    match gate with
    | Error e ->
        // located as a parse refusal is, line:col [D:assembly-col]
        match Assemble.assemblyErrorAt (body |> List.mapi (fun i l -> i + 1 + lineOffset, l)) e with
        | Some(l, c, rest) -> Error $"cannot format: line {l}:{c}: {rest} (fix errors first)"
        | None -> Error $"cannot format: {e} (fix errors first)"
    | Ok originalLogical ->

        // open indent levels, deepest first [D:fmt-depth-model]: any
        // deeper line opens a level, a line at a level returns to it,
        // col-0 resets — depth preserves every relational comparison
        // the assembler makes (=, <, >), so re-assembly is
        // join-for-join identical. Each level keeps (original indent,
        // formatted column): a line inside a bracket opens a level at the
        // column it was shifted to [D:fmt-bracket-shift], and a deeper
        // line goes to the next 4-column stop past its parent's column.
        let mutable levels: (int * int) list = []
        // open brackets, innermost first. A dangling opener (line ends
        // at the bracket, or a `{ ... with` header) takes Stroustrup
        // rules — entries at opener-indent+4, closers at opener-indent;
        // an inline opener keeps column alignment [D:fmt-stroustrup]
        let mutable braces: OpenBracket list = []
        // district: Some(markerOrigIndent, markerDepth) while inside a
        // district block — yaml is the one surviving marker
        // [D:district-retirement], so yamlDistrict is always true here;
        // a yaml district's relative indentation is semantic
        // [D:yaml-district] — its lines keep their offset from the
        // block's first line (the base), re-anchored at marker+1
        let mutable district: (int * int) option = None
        let mutable yamlDistrict = false
        let mutable yamlBase: int option = None
        // a heredoc's comment lines are its content, so one sets the base
        let mutable heredocDistrict = false
        // open match heads, innermost first: (originalIndent,
        // formattedCol, first arm's original indent once seen) — arms
        // align under the m [D:fmt-match-arms]
        let mutable matches: (int * int * int option) list = []
        // the last arm line's (original indent, original body column,
        // formatted body column): a `|>` line at or under an arm's body
        // continues that arm [D:match-pipe-offside], so it moves with the
        // body, never to block depth (left of it) [D:fmt-arm-pipe]
        let mutable armBody: (int * int * int) option = None

        // the indent of the next code line at or below each line: a
        // comment heading a yaml block takes its base from the block's
        // first code line, as the reader does (comments are invisible
        // to its layout) [D:yaml-district]
        let bodyArr = List.toArray body

        let nextCodeIndent =
            let arr = bodyArr
            let out = Array.create (arr.Length + 1) -1

            for i in arr.Length - 1 .. -1 .. 0 do
                out[i] <-
                    if Assemble.classifyLine arr[i] = Assemble.LineKind.Code then
                        indentOf arr[i]
                    else
                        out[i + 1]

            out

        // the distinct indents strictly between `parent` and `indent` of
        // the `else`/`elif` lines after `lineIdx`, until a line returns to
        // `parent` (arms and pipes have their own alignment)
        let between (lineIdx: int) (parent: int) (indent: int) =
            let arr = bodyArr
            let mutable j = lineIdx + 1
            let mutable stop = false
            let found = System.Collections.Generic.HashSet<int>()

            while not stop && j < arr.Length do
                if Assemble.classifyLine arr[j] = Assemble.LineKind.Code then
                    let i = indentOf arr[j]

                    if i <= parent then
                        stop <- true
                    elif i < indent && Assemble.continuesOpenIf (arr[j].TrimStart ' ') then
                        found.Add i |> ignore

                j <- j + 1

            found.Count

        let formatted =
            body
            |> List.mapi (fun lineIdx raw ->
                let code = Assemble.stripComment raw

                // the end of a line that ends inside a string is the
                // string's [D:fmt-data-ends]
                let content =
                    if keep[lineIdx] then
                        raw.TrimStart(parserWs)
                    else
                        raw.TrimStart(parserWs).TrimEnd(parserWs)

                // blank as the reader finds it [D:one-pipeline]: any
                // white space, not the indentation characters alone
                if System.String.IsNullOrWhiteSpace raw then
                    // blanks never end statements [D:body-blanks]: all
                    // state survives the gap; the col-0 branches reset
                    // levels/matches at real statement boundaries
                    ""
                elif System.String.IsNullOrWhiteSpace code then
                    // comment-only: transparent to assembly [D:comment-transparency];
                    // keep it verbatim and leave formatter state alone
                    // — except inside a yaml district, where the line
                    // is content [D:content-bytes] and rides the
                    // re-anchor
                    let cIndent = indentOf raw

                    match district with
                    | Some(m, mDepth) when yamlDistrict && cIndent > m ->
                        let b =
                            match yamlBase with
                            | Some b -> b
                            | None when not heredocDistrict && nextCodeIndent[lineIdx] > m -> nextCodeIndent[lineIdx]
                            | None ->
                                if heredocDistrict then
                                    yamlBase <- Some cIndent

                                cIndent

                        // a comment outdented past the base keeps its
                        // offset, clamped to stay inside the district
                        String.replicate (max (mDepth * 4 + 1) ((mDepth + 1) * 4 + (cIndent - b))) " "
                        + raw.Substring(min cIndent raw.Length)
                    | _ -> raw.TrimEnd(parserWs)
                else
                    let indent = indentOf code
                    let piece = code.TrimStart(parserWs)

                    match district with
                    | Some(m, mDepth) when indent > m ->
                        if yamlDistrict then
                            let b =
                                match yamlBase with
                                | Some b -> b
                                | None ->
                                    yamlBase <- Some indent
                                    indent

                            // bytes: trailing whitespace survives
                            // [D:content-bytes]; indentation is spaces only
                            // [D:spaces-only-indent] — strip just that
                            String.replicate (max (mDepth * 4 + 1) ((mDepth + 1) * 4 + (indent - b))) " "
                            + raw.Substring(min indent raw.Length)
                        else
                            // unreachable while yaml is the one marker
                            // [D:district-retirement] — kept as the non-yaml
                            // fallback shape, verbatim at marker+1 depth
                            String.replicate ((mDepth + 1) * 4) " " + content
                    | _ ->

                        district <- None
                        yamlDistrict <- false
                        yamlBase <- None

                        // match arms align under the m [D:fmt-match-arms];
                        // runs outside brackets and inside a paren (`(match`)
                        let armColOf () =
                            let isPipe =
                                piece.StartsWith "|"
                                && not (piece.StartsWith "|>")
                                && not (piece.StartsWith "||")
                                && not (piece.StartsWith "|}")

                            // a match closes at the offside boundary:
                            // strictly-shallower lines pop for arms too;
                            // same-indent non-arm lines pop as siblings
                            // a pipe line left of an arm set is past that
                            // match [D:match-pipe-inline]
                            let leftOfArms =
                                piece.StartsWith "|"
                                && not (piece.StartsWith "||")
                                && not (piece.StartsWith "|}")

                            matches <-
                                matches
                                |> List.skipWhile (fun (mi, _, arms) ->
                                    mi > indent
                                    || (mi >= indent && not isPipe)
                                    || (leftOfArms
                                        && (match arms with
                                            | Some ai -> ai > indent
                                            | None -> false)))

                            if isPipe then
                                match matches with
                                | (mi, col, None) :: rest ->
                                    // the first pipe after a match head
                                    // is an arm; its indent anchors the
                                    // arm set [D:fmt-match-arms]
                                    matches <- (mi, col, Some indent) :: rest
                                    Some col
                                | (_, col, Some armIndent) :: _ when indent = armIndent -> Some col
                                | _ -> None
                            else
                                None

                        let armOrPipeCol () =
                            match armColOf () with
                            | Some col ->
                                armBody <-
                                    Assemble.armArrowIndex piece
                                    |> Option.bind (fun a ->
                                        let mutable j = a + 2

                                        while j < piece.Length && piece[j] = ' ' do
                                            j <- j + 1

                                        if j < piece.Length then
                                            Some(indent, indent + j, col + j)
                                        else
                                            None)

                                Some col
                            | None ->
                                match armBody, matches with
                                // a `|>` at the arm column closes the match
                                // and pipes the whole: it stays with the arms
                                // [D:match-pipe-inline]
                                | _, (_, col, Some armIndent) :: _ when piece.StartsWith "|>" && indent = armIndent ->
                                    armBody <- None
                                    Some col
                                | _ ->

                                    match armBody with
                                    | Some(_, ob, nb) when piece.StartsWith "|>" && indent >= ob ->
                                        Some(nb + indent - ob)
                                    | Some(ai, _, _) when indent <= ai ->
                                        armBody <- None
                                        None
                                    | _ -> None

                        // `|}` closes an anonymous record — the one closer
                        // that starts with a pipe [D:anon-literals]
                        let isCloser =
                            piece.StartsWith "]"
                            || piece.StartsWith "}"
                            || piece.StartsWith ")"
                            || piece.StartsWith "|}"

                        // a continuation keeps its offset: it moves by the
                        // delta of the line it continues [D:fmt-bracket-shift]
                        let shifted delta =
                            if indent = 0 then 0 else max 1 (indent + delta)

                        let joinLevel col =
                            levels <- (indent, col) :: (levels |> List.filter (fun (k, _) -> k < indent))
                            col

                        // the assembler does not track parens: a line back at
                        // or left of a paren's opener line is outside it
                        braces <-
                            braces
                            |> List.skipWhile (fun b -> b.Kind = '(' && not isCloser && indent <= b.OrigLineIndent)

                        let col =
                            match braces with
                            | b :: rest when b.Stroustrup ->
                                // Stroustrup: closers return to the opener
                                // line's indent, entries sit one level in
                                if isCloser then
                                    joinLevel b.LineIndent
                                else
                                    match (if b.Kind = '(' then armOrPipeCol () else None), b.EntryIndent with
                                    | Some col, _ ->
                                        braces <- { b with Delta = col - indent } :: rest
                                        col
                                    | _, Some e when indent > e -> joinLevel (shifted b.Delta)
                                    | _ ->
                                        let col = b.LineIndent + 4

                                        braces <-
                                            {
                                                b with
                                                    EntryIndent = Some(defaultArg b.EntryIndent indent)
                                                    Delta = col - indent
                                            }
                                            :: rest

                                        joinLevel col
                            | b :: rest when b.Kind = '(' ->
                                // an arm's body moves with its arm
                                match armOrPipeCol () with
                                | Some col ->
                                    braces <- { b with Delta = col - indent } :: rest
                                    col
                                | None -> joinLevel (shifted b.Delta)
                            | b :: rest ->
                                // a new entry (or a closer) aligns under the
                                // first entry's measured column
                                // [D:field-alignment]; deeper lines continue
                                // an entry and shift with it
                                let anchor = defaultArg b.Anchor (b.Col + (if b.Kind = '{' then 2 else 1))
                                let entry = defaultArg b.EntryIndent (anchor - b.Delta)

                                if isCloser then
                                    joinLevel anchor
                                elif indent <= entry then
                                    braces <- { b with Delta = anchor - indent } :: rest
                                    joinLevel anchor
                                else
                                    joinLevel (shifted b.Delta)
                            | [] ->
                                match armOrPipeCol () with
                                | Some col -> col
                                | None ->
                                    if indent = 0 then
                                        levels <- []
                                        0
                                    else
                                        let col =
                                            match levels |> List.tryFind (fun (k, _) -> k <= indent) with
                                            | Some(k, c) when k = indent -> c
                                            | Some(k, c) ->
                                                // a later line that lands between this
                                                // level and its parent (an `else` between
                                                // its `if` and a deeper then-body) takes
                                                // the next stop, so this level steps past
                                                // it — the relation stays strict
                                                // [D:fmt-depth-model]
                                                (c / 4 + 1 + between lineIdx k indent) * 4
                                            | None -> 4

                                        joinLevel col

                        let formatted = String.replicate col " " + content

                        match (Assemble.classifyPiece piece).Marker with
                        | Assemble.MarkerKind.NoMarker -> ()
                        | marker ->
                            district <- Some(indent, col / 4)
                            // heredoc districts are content-bytes exactly as
                            // yaml's are [D:text-block] — the flag means
                            // "district content is verbatim", not "is yaml"
                            yamlDistrict <- (marker = Assemble.MarkerKind.Yaml || marker = Assemble.MarkerKind.Heredoc)
                            heredocDistrict <- (marker = Assemble.MarkerKind.Heredoc)

                            yamlBase <- None

                        // a match head, possibly opened by `(` on the same
                        // line (`(match …`), aligns its arms under the `m`
                        // [D:fmt-match-arms] — the stored column is the
                        // keyword's own, not the line indent
                        let mOff = piece |> Seq.takeWhile (fun c -> c = '(' || c = ' ') |> Seq.length

                        let mRest = piece.Substring mOff

                        if mRest.StartsWith "match " || mRest = "match" then
                            matches <- (indent, col + mOff, None) :: matches
                        else
                            // a match head later on its line (`let r = match
                            // x with`, `if c then match x with`) opens its arm
                            // set too [D:fmt-arm-pipe]
                            match midLineMatchHead (Assemble.stripComment piece) with
                            | Some at -> matches <- (indent, col + at, None) :: matches
                            | None -> ()

                        // re-annotate: brackets pushed on this line learn
                        // their style from where the line leaves its opener
                        // (comments carry no brackets)
                        let code = Assemble.stripComment formatted
                        let raw = braces |> List.map (fun b -> b.Kind, b.Col)
                        let newRaw = Assemble.braceStack raw code

                        // the brackets open before the line and still open
                        // after it: one past the two stacks' common bottom —
                        // a bracket closed and reopened on the line keeps its
                        // entry — and never more than either holds. One walk
                        // from the bottoms
                        let survived =
                            let rec common n (a: (char * int) list) (b: (char * int) list) =
                                match a, b with
                                | x :: a', y :: b' when x = y -> common (n + 1) a' b'
                                | _ -> n

                            let shared = common 0 (List.rev raw) (List.rev newRaw)
                            min (min (List.length raw) (List.length newRaw)) (shared + 1)

                        let trimmed = code.TrimEnd(parserWs)

                        let pushed =
                            newRaw
                            |> List.take (List.length newRaw - survived)
                            |> List.map (fun (k, c) ->
                                // `{|` is one opener token [D:anon-literals]: a
                                // line ending in it dangles like one ending in `{`
                                let anonOpener = k = '{' && c + 1 < trimmed.Length && trimmed[c + 1] = '|'

                                let stroustrup =
                                    c = trimmed.Length - 1
                                    || (anonOpener && c = trimmed.Length - 2)
                                    || (k = '{' && trimmed.EndsWith " with")

                                // the sibling anchor is the first entry's
                                // measured column [D:field-alignment], not
                                // offset arithmetic (a `[ x` list anchors
                                // at +2 like a brace)
                                let anchor =
                                    let mutable j = if anonOpener then c + 2 else c + 1

                                    while j < trimmed.Length && trimmed[j] = ' ' do
                                        j <- j + 1

                                    if j < trimmed.Length && stroustrup |> not then
                                        Some j
                                    else
                                        None

                                let delta = col - indent

                                {
                                    Kind = k
                                    Col = c
                                    Stroustrup = stroustrup
                                    LineIndent = col
                                    OrigLineIndent = indent
                                    Anchor = anchor
                                    EntryIndent = anchor |> Option.map (fun a -> a - delta)
                                    Delta = delta
                                })

                        braces <- pushed @ (braces |> List.skip (List.length braces - survived))
                        formatted)

        match logicalWith keep lineOffset formatted with
        | Error e -> Error $"fmt safety check failed (file left unchanged): {e}"
        | Ok formattedLogical ->
            if texts originalLogical <> texts formattedLogical then
                Error "fmt safety check failed: reformatting would change the parse; file left unchanged"
            else
                // ---- v2: intra-line respace under the shape guard ----
                // [D:fmt-respace] — a fixed permissive resolver on
                // both sides, so sexpr differences can only come from
                // the respacing itself.
                // Statements.assumeResolver: command-shaped heads only —
                // an always-true IsExternal would claim `{Lomo` as a
                // head and make every let-RHS a command
                let shapeResolver = Statements.assumeResolver Builtins.typeEnv

                // a script reads under the strict names, where `sort` and
                // `head` are programs; an init file under the loose ones,
                // where they are functions — a respace holds only where
                // both readings keep their shape [D:fmt-argv-readings]
                let strictResolver = Statements.assumeResolver Builtins.typeEnvStrict

                // the expression-only twin [D:fmt-respace]: under it no
                // head is a command, so an ident-headed RHS (`dirty ||
                // staged`) keeps its expression shape once spaced — the
                // assume-resolver reads the spaced form as argv and would
                // veto every operator respace on such a line. A real
                // command line refuses to parse here (argv is not an
                // expression), so the assume side still guards argv.
                let exprResolver = {
                    shapeResolver with
                        IsExternal = (fun _ -> false)
                        IsCommandCallable = (fun _ -> false)
                        AliasHead = (fun _ -> None)
                }

                let shapeWith (r: Parser.Resolver) (text: string) =
                    Parser.parseLine r text |> Result.toOption |> Option.map sexprStmt

                let shape = shapeWith shapeResolver
                let shapeStrict = shapeWith strictResolver
                let shapeExpr = shapeWith exprResolver

                // a statement that reads as a command under the assume
                // resolver may BE one — its argv words are data
                // [D:fmt-argv-verbatim], so only the command-side shape
                // may vouch for its respace; one the assume side cannot
                // parse (`echo a||b`) is not proven command-free either.
                // A builtin head (`cd a+b`) builds no command node: it
                // shows as a reading the expression side does not share
                // [D:fmt-argv-readings]
                let mayRunCommand (text: string) =
                    let rec hasCmd (e: Expr) =
                        match e.Kind with
                        | ECmd _ -> true
                        | _ -> exprChildren e |> List.exists hasCmd

                    let viaExpr = shapeExpr text

                    [ shapeResolver; strictResolver ]
                    |> List.exists (fun r ->
                        match Parser.parseLine r text with
                        | Ok stmt -> Parser.stmtExprs stmt |> List.exists hasCmd || Some(sexprStmt stmt) <> viaExpr
                        | Error _ -> true)

                // lines respace never touches [D:fmt-respace]: district
                // content is bytes [D:content-bytes], and a line that begins
                // inside a string (an interpolation hole spanning lines) has
                // no per-line string mask — the shape guard cannot catch a
                // respaced hole (`{a}` → `{ a }` keeps the sexpr)
                let frozen =
                    let arr = List.toArray formatted
                    let mask = Assemble.districtContentMask formatted

                    for ll in formattedLogical do
                        let mutable prefix = Assemble.stringStart

                        for (_, pl, _) in ll.Segments do
                            let i = pl - 1 - lineOffset

                            if i >= 0 && i < arr.Length then
                                if Assemble.isInsideString prefix then
                                    mask[i] <- true

                                prefix <- Assemble.stringStep prefix ("\n" + Assemble.stripComment arr[i])

                    mask

                // the `{` and `[` open before each line, from a walk of
                // its statement: a `;` inside one follows its item
                // [D:fmt-house-style]
                let openBefore =
                    let arr = List.toArray formatted
                    let counts = Array.zeroCreate arr.Length

                    for ll in formattedLogical do
                        let mutable stack: (char * int) list = []

                        for (_, pl, _) in ll.Segments do
                            let i = pl - 1 - lineOffset

                            if i >= 0 && i < arr.Length then
                                counts[i] <- stack |> List.filter (fun (k, _) -> k = '{' || k = '[') |> List.length
                                stack <- Assemble.braceStack stack (Assemble.stripComment arr[i])

                    counts

                let respaced =
                    formatted
                    |> List.mapi (fun i raw ->
                        if frozen[i] then
                            raw
                        else
                            // respace the code only; the gap before a
                            // trailing comment is alignment and survives
                            let code = Assemble.stripComment raw
                            let codeTrim = code.TrimEnd(parserWs)

                            Assemble.respaceLineIn openBefore[i] codeTrim
                            + code.Substring codeTrim.Length
                            + raw.Substring code.Length)

                match logicalWith keep 0 respaced with
                | Error _ -> Ok formatted // respace broke assembly: revert wholesale
                | Ok respacedLogical when List.length respacedLogical <> List.length formattedLogical -> Ok formatted
                | Ok respacedLogical ->
                    // statements whose shape changed (or was never
                    // parseable) revert to their pre-respace lines
                    let revertLines =
                        List.zip formattedLogical respacedLogical
                        |> List.collect (fun (o, n) ->
                            // the assume side proves command lines
                            // unchanged; the expression side vouches only
                            // when neither spelling can be a command
                            // (`c&&d` is an expression, `c && d` may be
                            // argv) [D:fmt-respace] [D:fmt-argv-verbatim]
                            let agreesUnder shapeOf =
                                match shapeOf o.Text, shapeOf n.Text with
                                | Some a, Some b -> a = b
                                | _ -> false

                            if
                                (agreesUnder shape && agreesUnder shapeStrict)
                                || (not (mayRunCommand o.Text)
                                    && not (mayRunCommand n.Text)
                                    && agreesUnder shapeExpr)
                            then
                                []
                            else
                                if System.Environment.GetEnvironmentVariable "WEIR_FMT_DEBUG" <> null then
                                    // %A is reflection printing — FSharp.Core's AOT-flagged
                                    // corner [D:aot-warnings]; interpolation stays AOT-safe
                                    eprintfn $"REVERT {shape o.Text} vs {shape n.Text} for {o.Text} ||| {n.Text}"

                                n.Segments |> List.map (fun (_, pl, _) -> pl))
                        |> Set.ofList

                    let final =
                        List.zip formatted respaced
                        |> List.mapi (fun i (pre, post) -> if Set.contains (i + 1) revertLines then pre else post)

                    Ok final

// fmt is idempotent on everything it accepts: a layout that moves again
// on a second pass (mismatched brackets the re-indenter cannot place) is
// refused, never written to flip-flop between two forms
let private formatSettled (lineOffset: int) (body: string list) : Result<string list, string> =
    let once = formatLinesCore lineOffset body |> Result.map canonicalizeDocs

    match once with
    | Ok first ->
        match formatLinesCore lineOffset first |> Result.map canonicalizeDocs with
        | Ok second when second = first -> once
        | Ok second ->
            let moved =
                Seq.zip first second
                |> Seq.tryFindIndex (fun (a, b) -> a <> b)
                |> Option.defaultValue (min first.Length second.Length)

            Error
                $"cannot format: line {moved + 1 + lineOffset}: the layout does not settle — a bracket is likely mismatched (fix errors first)"
        | Error e -> Error e
    | Error e -> Error e

let formatLines (body: string list) : Result<string list, string> = formatSettled 0 body

// the block is found as the loader finds it (Init.splitInit): a line is
// read trimmed of any white space, and a `key =` line starts a field at
// any indent [D:init-fields-one-piece]
let private alignSessionFields (body: string list) : string list =
    let fieldStart = System.Text.RegularExpressions.Regex @"^[A-Za-z_][A-Za-z0-9_]*\s*="
    let arr = List.toArray body
    let out = Array.copy arr
    let mutable inBlock = false
    let mutable i = 0

    while i < arr.Length do
        let t = arr[i].Trim()

        if not inBlock then
            if t = "#session {" then
                inBlock <- true

            i <- i + 1
        elif t = "}" then
            inBlock <- false
            i <- i + 1
        elif fieldStart.IsMatch t then
            // the field's own lines: up to the next field or the close
            let mutable j = i + 1

            while j < arr.Length
                  && (let u = arr[j].Trim()
                      u <> "}" && not (fieldStart.IsMatch u)) do
                j <- j + 1

            let delta = 4 - indentOf arr[i]

            let isCode (l: string) =
                Assemble.classifyLine l = Assemble.LineKind.Code

            // a field moves only as one piece: every line that continues
            // it keeps its offset and stays inside the block's body — a
            // field with a line that cannot is left where it is
            let fits =
                seq { i + 1 .. j - 1 }
                |> Seq.forall (fun k -> not (isCode arr[k]) || indentOf arr[k] + delta >= 4)

            if delta <> 0 && fits then
                out[i] <- "    " + arr[i].TrimStart ' '

                for k in i + 1 .. j - 1 do
                    let at = indentOf arr[k] + delta

                    if arr[k].Trim() <> "" && at >= 4 then
                        out[k] <- String.replicate at " " + arr[k].TrimStart ' '

            i <- j
        else
            i <- i + 1

    List.ofArray out

/// The one formatter entry point for `weir fmt` and the LSP's
/// formatting request [D:fmt-v1]: a source text in, its canonical lines
/// out, plus whether they differ from the source. The shebang line
/// rides verbatim (never formatted), an error names the file's own line
/// number, and the canonical text ends in exactly one newline — a
/// source without it is not canonical. CRLF reads as LF. A file `weir
/// check` cannot parse is refused [D:fmt-parse-gate]; `path` anchors
/// its imports, as check's does.
let formatSource (path: string) (text: string) : Result<string list * bool, string> =
    // lines split as the script reader splits them (a bare \r too)
    // [D:one-pipeline]
    let lines =
        if text = "" then
            []
        else
            let all = ModuleLoader.splitSourceText text

            if ModuleLoader.endsWithLineBreak text then
                List.take (all.Length - 1) all
            else
                all

    let finalNewline = text = "" || ModuleLoader.endsWithLineBreak text

    let header, body =
        match lines with
        | first :: rest when first.StartsWith "#!" -> [ first ], rest
        | _ -> [], lines

    // the formatter only proves the file assembles; the checker's own
    // parse decides whether it is a script fmt may rewrite — a parse
    // error in this file (an import's is its own) refuses, located
    let parseError () =
        let diags, _, _, _, _ = Analyze.analyzeLines path lines

        diags
        |> List.tryFind (fun d -> d.File = path && (d.Parse || d.Code = "directive") && d.Severity = "error")

    // an init file's #session fields are separate settings, each read on
    // its own (Init.splitInit) — so any field indent loads; fmt seats
    // every field start at 4, its continuation lines riding along
    // [D:init-session-fields]
    let body =
        if Assemble.isInitMarked lines then
            let aligned = alignSessionFields body

            if aligned = body then
                body
            else
                // the seated layout is adopted only under proof
                // [D:init-fields-one-piece]: the loader reads the same
                // settings and declarations out of both, and the checker
                // finds the same errors in both
                let resolver = Statements.assumeResolver Builtins.typeEnvStrict

                let loaded (ls: string list) =
                    let split, shape = Init.splitInit path ls

                    let shapes (part: (int * string) list) =
                        Assemble.assemble part
                        |> Result.map (
                            List.map (fun ll ->
                                match Parser.parseLine resolver ll.Text with
                                | Ok stmt -> sexprStmt stmt
                                | Error _ -> ll.Text)
                        )

                    shapes split.Fields,
                    shapes split.PromptFields,
                    shapes split.Decls,
                    split.Aliases |> List.map snd,
                    shape |> List.map _.Code

                let errors (ls: string list) =
                    let diags, _, _, _, _ = Analyze.analyzeLines path (header @ ls)

                    diags
                    |> List.filter (fun d -> d.Severity = "error")
                    |> List.map _.Code
                    |> List.sort

                if loaded aligned = loaded body && errors aligned = errors body then
                    aligned
                else
                    body
        else
            body

    formatSettled header.Length body
    |> Result.bind (fun formattedBody ->
        match parseError () with
        | Some d -> Error $"cannot format: line {d.Line}:{d.Col}: {d.Message} (fix errors first)"
        | None ->
            // exactly one final newline: trailing blank lines go — blanks
            // never end a statement [D:body-blanks], so the assembly is
            // unchanged (checked, not assumed)
            let trimmed =
                let kept =
                    formattedBody
                    |> List.rev
                    |> List.skipWhile (fun l -> l.Trim(parserWs) = "")
                    |> List.rev

                let assembled (ls: string list) =
                    ls
                    |> List.mapi (fun i l -> i + 1, l)
                    |> Assemble.assemble
                    |> Result.map (List.map _.Text)

                match assembled formattedBody, assembled kept with
                | Ok a, Ok b when a = b -> kept
                | _ -> formattedBody

            let result = header @ trimmed

            // a file of one line break is the canonical blank file: it
            // formats to itself [D:fmt-blank-file]
            let oneBreak = List.isEmpty result && lines = [ "" ]
            Ok(result, not oneBreak && (result <> lines || not finalNewline)))

/// the text a formatted file holds — what `weir fmt` writes and the
/// language server's edit carries [D:lsp-requests]: the lines in the
/// file's own line ending (CRLF reads as LF, so the platform newline would
/// turn an LF file CRLF on Windows), ending in exactly one
let formattedText (text: string) (lines: string list) : string =
    let nl = if text.Contains "\r\n" then "\r\n" else "\n"
    String.concat nl lines + nl

let private rewriteUses (replacementOf: string -> string option) (uses: (Span * string) list) (line: string) : string =
    uses
    // right-to-left so earlier column offsets stay valid
    |> List.sortByDescending (fun (sp, _) -> sp.Start.Col)
    |> List.fold
        (fun (acc: string) (sp, name) ->
            let col = sp.Start.Col - 1 // 1-based -> 0-based

            if
                col >= 0
                && col + name.Length <= acc.Length
                && acc.Substring(col, name.Length) = name
            then
                match replacementOf name with
                | Some replacement -> acc.Substring(0, col) + replacement + acc.Substring(col + name.Length)
                | None -> acc
            else
                acc)
        line

// #save's bare-alias qualifier [D:repl-save]: a saved script is
// strict, where bare aliases (`map`, `where`, `startsWith`) do not
// exist — so each single-home bare name is rewritten to its qualified
// spelling (`Seq.map`, `Str.startsWith`) using the same
// `bareAliasHomes` map the checker's did-you-mean reads. Span-based
// (parse, collect EVar uses, replace right-to-left) so it never
// touches a string literal or a field name that happens to spell a
// bare alias. Operates on a single physical line (the REPL
// transcript's logical-line text); parse failure leaves it unchanged.
/// `qualifyBareAliases`, leaving the names in `bound` alone: a session
/// binding named like a bare alias (`let find = 3`) is the user's value
/// [D:alias-binding-shadow]
let qualifyBareAliasesExcept (bound: Set<string>) (r: Parser.Resolver) (line: string) : string =
    match Parser.parseLineFull r line with
    | Error _ -> line
    | Ok stmt ->
        let uses =
            Parser.stmtExprs stmt
            |> List.collect collectBareUses
            |> List.filter (fun (_, name) -> not (bound.Contains name))

        rewriteUses
            (fun name ->
                Map.tryFind name Builtins.bareAliasHomes
                |> Option.map (fun home -> $"{home}.{name}"))
            uses
            line

let qualifyBareAliases (r: Parser.Resolver) (line: string) : string =
    qualifyBareAliasesExcept Set.empty r line

/// `qualifyBareAliasesExcept` over a statement's physical lines: the
/// statement is assembled and parsed whole, so a name a block's `let`
/// binds on one line is that binding on the lines below it
/// [D:repl-save-scope]. Text that does not assemble or parse is
/// qualified line by line
let qualifyBareAliasesIn (bound: Set<string>) (r: Parser.Resolver) (lines: string list) : string list =
    let perLine () =
        lines |> List.map (qualifyBareAliasesExcept bound r)

    let parsed =
        match lines with
        | []
        | [ _ ] -> None
        | _ ->
            match lines |> List.mapi (fun i l -> i + 1, l) |> Assemble.assemble with
            | Error _ -> None
            | Ok lls ->
                let stmts = lls |> List.map (fun ll -> ll, Parser.parseLineFull r ll.Text)

                if
                    stmts
                    |> List.forall (fun (_, p) ->
                        match p with
                        | Ok _ -> true
                        | Error _ -> false)
                then
                    Some [
                        for ll, p in stmts do
                            match p with
                            | Ok stmt -> yield ll, stmt
                            | Error _ -> ()
                    ]
                else
                    None

    match parsed with
    | None -> perLine ()
    | Some stmts ->
        // each use at its physical place: (line, a span on that line, name)
        let uses =
            stmts
            |> List.collect (fun (ll, stmt) ->
                Parser.stmtExprs stmt
                |> List.collect collectBareUses
                |> List.filter (fun (_, name) -> not (bound.Contains name))
                |> List.map (fun (sp, name) ->
                    let line, col = Assemble.translate ll sp.Start.Col

                    line,
                    ({
                        sp with
                            Start = { sp.Start with Col = col }
                     },
                     name)))

        lines
        |> List.mapi (fun i text ->
            rewriteUses
                (fun name ->
                    Map.tryFind name Builtins.bareAliasHomes
                    |> Option.map (fun home -> $"{home}.{name}"))
                (uses |> List.filter (fun (l, _) -> l = i + 1) |> List.map snd)
                text)

// collect command-head spans and their head names [D:command-head-alias]:
// an ECmd's head is the literal program name, and its token sits at the
// ECmd span's start (length = the name). Only heads, never a name in an
// argument or a string — so `k` as an argv word or inside `"k"` is
// untouched.
let collectCmdHeads (e: Expr) : (Span * string) list =
    let acc = ResizeArray<Span * string>()

    let rec walk (e: Expr) =
        (match e.Kind with
         // literal heads only — a dynamic head [D:dynamic-head] is
         // never an alias, so #save leaves it untouched
         | ECmd(HeadLit prog, _, _) ->
             let headSpan = {
                 Start = e.Span.Start
                 End = {
                     e.Span.Start with
                         Col = e.Span.Start.Col + prog.Length
                 }
             }

             acc.Add(headSpan, prog)
         | _ -> ())

        exprChildren e |> List.iter walk

    walk e
    List.ofSeq acc

// Desugar command-head aliases for `#save` [D:command-head-alias]:
// rewrite each command head that is an alias back to its real
// invocation (exe + fixed prefix args), span-based, so the saved
// script is alias-free and `weir check` clean. Mirrors
// `qualifyBareAliases`' discipline exactly.
//
// The resolver `r` must resolve alias names as external heads (so
// `k get po` parses as an ECmd) without rewriting them (AliasHead =
// None), so the head keeps its source name and span; `aliasOf`
// supplies the desugaring. Operates on a single physical line; parse
// failure leaves it unchanged.
let desugarAliasHeads (r: Parser.Resolver) (aliasOf: string -> (string * string list) option) (line: string) : string =
    match Parser.parseLineFull r line with
    | Error _ -> line
    | Ok stmt ->
        let heads = Parser.stmtExprs stmt |> List.collect collectCmdHeads

        rewriteUses
            (fun name ->
                aliasOf name
                |> Option.map (fun (exe, prefix) ->
                    // a target that names a weir value (`ls`) would read
                    // as that value in a script: force the PATH binary,
                    // as the alias did (`cd` stays — it is command-callable)
                    let exe =
                        if r.IsKnown exe && not (r.IsCommandCallable exe) then
                            "^" + exe
                        else
                            exe

                    String.concat " " (exe :: prefix)))
            heads
            line

/// the script on standard input [D:stdin-script]: its canonical text goes
/// to stdout, and with --check nothing is written
let formatStdin (checkOnly: bool) : int =
    let name = ModuleLoader.stdinName

    match ModuleLoader.readStdinScript () with
    | Error msg ->
        System.Console.Error.WriteLine $"weir: {msg}"
        2
    | Ok(text, _) ->
        match formatSource name text with
        | Error msg ->
            System.Console.Error.WriteLine $"weir fmt: {msg}"
            3
        | Ok(_, changed) when checkOnly ->
            if changed then
                System.Console.Error.WriteLine $"weir fmt: {name} would be reformatted"
                1
            else
                0
        | Ok(result, changed) ->
            System.Console.Out.Write(if changed then formattedText text result else text)
            0

let formatFile (checkOnly: bool) (path: string) : int =
    match ModuleLoader.readEntryScript path with
    | Error msg ->
        System.Console.Error.WriteLine $"weir: {msg}"
        2
    | Ok _ ->
        // the entry read validated the file [D:source-utf8]; the formatter
        // takes the raw text so a BOM and the shebang survive verbatim
        let text =
            try
                Ok(System.IO.File.ReadAllText path)
            with
            | :? System.IO.IOException
            | :? System.UnauthorizedAccessException as ex -> Error ex.Message

        match
            text
            |> Result.bind (fun text -> formatSource path text |> Result.map (fun r -> text, r))
        with
        | Error msg ->
            System.Console.Error.WriteLine $"weir fmt: {msg}"
            3
        | Ok(text, (result, changed)) ->
            if not changed then
                0
            elif checkOnly then
                System.Console.Error.WriteLine $"weir fmt: {Weir.Types.quoteData path} would be reformatted"
                1
            else
                try
                    // a leading BOM is kept: the reader strips exactly one, so
                    // dropping it would expose a second one to the parser
                    let bom =
                        use f = System.IO.File.OpenRead path
                        let head = Array.zeroCreate<byte> 3
                        f.Read(head, 0, 3) = 3 && head = [| 0xEFuy; 0xBBuy; 0xBFuy |]

                    // one step [D:fmt-write-atomic]: a write that fails
                    // leaves the script as it was
                    let payload =
                        Array.append
                            (if bom then [| 0xEFuy; 0xBBuy; 0xBFuy |] else [||])
                            (System.Text.UTF8Encoding(false).GetBytes(formattedText text result))

                    // a file made read-only is not rewritten: the rename
                    // would get past its mode
                    (use _writable =
                        new System.IO.FileStream(
                            path,
                            System.IO.FileMode.Open,
                            System.IO.FileAccess.Write,
                            System.IO.FileShare.ReadWrite
                        )

                     ())

                    Contracts.AtomicFile.replaceFile path payload
                    System.Console.Error.WriteLine $"weir fmt: formatted {Weir.Types.quoteData path}"
                    0
                with
                | :? System.UnauthorizedAccessException ->
                    System.Console.Error.WriteLine
                        $"weir fmt: cannot write {Weir.Types.quoteData path}: permission denied"

                    2
                | :? System.IO.IOException as ex ->
                    System.Console.Error.WriteLine
                        $"weir fmt: cannot write {Weir.Types.quoteData path}: {Weir.Types.quoteData ex.Message}"

                    2
