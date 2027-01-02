module Weir.Scan

// compiled before Complete, which asks where a `$` stands
// [D:argv-splice-complete]; Script re-exports it

// The quote-aware scanner, the single string-state primitive
// [D:one-scanner]. Folds f over the characters outside string
// literals: double quotes honor backslash escapes, single quotes close
// at the next single quote.
// The outside-string fold and the end-state question share this one
// machine [D:one-scanner] — a second inline quote machine is a review
// flag. stringScan returns the fold result and whether the line ends
// inside a string.
// The scanner's lexical modes: an interpolation hole is code nested
// inside a string — its own strings and braces nest, and none of it is
// "outside strings" (a `//` or `{` in a hole is string turf).
type private ScanMode =
    | Plain
    | Single
    | Verbatim
    | Triple
    | Interp
    | InterpTriple
    | Hole of depth: int

// the scanner's state between chunks: the open modes, innermost first
type StringState = private StringState of ScanMode list

/// the last index of the escape whose backslash is at `i`: one char,
/// or a whole `\u{…}` [D:string-escapes] — its braces are no hole
/// opener in an interpolated string. Every string scanner skips by it.
let escapeEnd (s: string) (i: int) : int =
    if i + 2 < s.Length && s[i + 1] = 'u' && s[i + 2] = '{' then
        let mutable j = i + 3

        while j < s.Length && j < i + 10 && System.Uri.IsHexDigit s[j] do
            j <- j + 1

        if j < s.Length && s[j] = '}' then j else i + 1
    else
        min (i + 1) (s.Length - 1)

// The facts of one line that a tick's line test asks for
// [D:tyvar-tick-line], found in one pass: where the head's word ends,
// the first `=`, ` of ` and `->`, every `fun ` and `->`, and the field
// name's colon. A line of many ticks is read once [D:tick-line-once] —
// each tick used to copy the text before it and scan the copy
[<AllowNullLiteral>]
type private TickLine(text: string, start: int, stop: int) =
    let isIdent c =
        System.Char.IsLetterOrDigit c || c = '_'

    let skipWs (from: int) =
        let mutable p = from

        while p < stop && System.Char.IsWhiteSpace text[p] do
            p <- p + 1

        p

    let startsAt (p: int) (w: string) =
        p + w.Length <= stop
        && System.String.CompareOrdinal(text, p, w, 0, w.Length) = 0

    let indexOf (w: string) (from: int) =
        if from >= stop then
            -1
        else
            text.IndexOf(w, from, stop - from, System.StringComparison.Ordinal)

    let headAt = skipWs start

    // the index from which the text before a tick holds `w` and the
    // blank after it, or -1 when the line's head is another word
    let wordEnd (w: string) =
        let e = headAt + w.Length

        if startsAt headAt w && e < stop && (text[e] = ' ' || text[e] = '\t') then
            e + 1
        else
            -1

    let typeFrom = wordEnd "type"
    let andFrom = wordEnd "and"
    let letFrom = wordEnd "let"

    let pubTypeFrom =
        if wordEnd "pub" < 0 then
            -1
        else
            let p = skipWs (headAt + 4)
            if startsAt p "type " then p + 5 else -1

    let firstEq =
        match
            (if start >= stop then
                 -1
             else
                 text.IndexOf('=', start, stop - start))
        with
        | -1 -> stop
        | e -> e

    let barHead = headAt < stop && text[headAt] = '|'
    let braceHead = headAt < stop && text[headAt] = '{'
    let firstOf = indexOf " of " start
    let firstArrow = indexOf "->" start

    let all (w: string) =
        let found = ResizeArray<int>()
        let mutable p = indexOf w start

        while p >= 0 do
            found.Add p
            p <- indexOf w (p + w.Length)

        found.ToArray()

    let funs = all "fun "
    let arrows = all "->"

    // the field name's colon, past any `[<…>]` groups, or -1
    let colonAt, doubleColon =
        let mutable p = headAt
        let mutable go = true

        while go do
            let close = if startsAt p "[<" then indexOf ">]" p else -1

            if close >= 0 then p <- skipWs (close + 2) else go <- false

        let mutable j = p

        while j < stop && isIdent text[j] do
            j <- j + 1

        let q = skipWs j

        if j > p && q < stop && text[q] = ':' then
            q, (q + 1 < stop && text[q + 1] = ':')
        else
            -1, false

    // the last element at or below `limit`, or -1
    let lastAtMost (xs: int[]) (limit: int) =
        let mutable lo = 0
        let mutable hi = xs.Length - 1
        let mutable at = -1

        while lo <= hi do
            let mid = (lo + hi) / 2

            if xs[mid] <= limit then
                at <- mid
                lo <- mid + 1
            else
                hi <- mid - 1

        at

    // a look that reached the end of the line's code and found no
    // closing quote answers every later one that starts before that end
    // and outside the double-quoted runs it passed: `clearFrom`,
    // `clearTo` and those runs
    let mutable clearFrom = System.Int32.MaxValue
    let mutable clearTo = -1
    let runs = ResizeArray<struct (int * int)>()

    let inRun (p: int) =
        let mutable lo = 0
        let mutable hi = runs.Count - 1
        let mutable hit = false

        while not hit && lo <= hi do
            let mid = (lo + hi) / 2
            let struct (a, b) = runs[mid]

            if p <= a then hi <- mid - 1
            elif p > b then lo <- mid + 1
            else hit <- true

        hit

    member _.Holds(s: string, i: int) =
        obj.ReferenceEquals(s, text) && start <= i && i < stop

    /// a quote no name follows can only close a string (`'a, b'`): is
    /// one ahead of `i` in the line's code — double-quoted text skipped,
    /// a comment not entered [D:tyvar-tick-shape]. Then the quote at `i`
    /// opened it
    member _.ClosesLater(i: int) : bool =
        if i + 1 >= clearFrom && i + 1 <= clearTo && not (inRun (i + 1)) then
            false
        else
            let passed = ResizeArray<struct (int * int)>()
            let mutable j = i + 1
            let mutable found = false
            let mutable halt = false
            let mutable haltAt = stop

            while not halt && not found && j < stop do
                let c = text[j]

                if c = '\n' then
                    halt <- true
                    haltAt <- j
                elif c = '"' then
                    let opened = j
                    j <- j + 1

                    while j < stop && text[j] <> '"' && text[j] <> '\n' do
                        if text[j] = '\\' then
                            j <- j + 1

                        j <- j + 1

                    passed.Add(struct (opened, j))
                elif
                    c = '/'
                    && j + 1 < stop
                    && text[j + 1] = '/'
                    && (text[j - 1] = ' ' || text[j - 1] = '\t')
                then
                    halt <- true
                    haltAt <- j
                elif
                    c = '\''
                    && not (j + 1 < stop && (System.Char.IsLetter text[j + 1] || text[j + 1] = '_'))
                then
                    found <- true

                j <- j + 1

            if not found && i + 1 < clearFrom then
                clearFrom <- i + 1
                clearTo <- haltAt
                runs.Clear()
                runs.AddRange passed

            found

    /// is the text of this line before `i` a type position's
    member _.TypeBefore(i: int) : bool =
        let beforeEq = firstEq >= i

        let afterFun () =
            match lastAtMost funs (i - 4) with
            | -1 -> false
            | k ->
                let f = funs[k]

                (f = start || not (isIdent text[f - 1]))
                && (match lastAtMost arrows (i - 2) with
                    | -1 -> true
                    | a -> arrows[a] < f)

        (typeFrom >= 0 && i >= typeFrom)
        || (pubTypeFrom >= 0 && i >= pubTypeFrom)
        || (andFrom >= 0 && i >= andFrom)
        || (letFrom >= 0 && i >= letFrom && beforeEq)
        || (barHead
            && i > headAt
            && firstOf >= 0
            && firstOf + 4 <= i
            && not (firstArrow >= 0 && firstArrow + 2 <= i))
        || (braceHead && i > headAt && beforeEq)
        || afterFun ()
        || (colonAt >= 0 && i > colonAt && not (doubleColon && i > colonAt + 1))

let private tickLine = new System.Threading.ThreadLocal<TickLine>()

let private tickLineOf (s: string) (i: int) : TickLine =
    let held = tickLine.Value

    if not (isNull held) && held.Holds(s, i) then
        held
    else
        let start = (if i = 0 then -1 else s.LastIndexOf('\n', i - 1)) + 1

        let stop =
            match s.IndexOf('\n', i) with
            | -1 -> s.Length
            | e -> max e (i + 1)

        let fresh = TickLine(s, start, stop)
        tickLine.Value <- fresh
        fresh

/// does the text of `i`'s line before `i` put it in type position
/// [D:tyvar-tick-line]
let tickLineBefore (s: string) (i: int) : bool = (tickLineOf s i).TypeBefore i

/// can a quote ahead of `i` on its line only close a string
/// [D:tyvar-tick-shape]
let tickClosesLater (s: string) (i: int) : bool = (tickLineOf s i).ClosesLater i

/// a type-variable tick, not a single-quote opener [D:tyvar-tick]: `'`
/// then an identifier that is not closed by another `'`, after a
/// type-position char (`<` `,` `:` `(` `*` `>` `|`, or the word `of`),
/// on a line whose head puts it in type position [D:tyvar-tick-line]:
/// a `type`/`and` line, a `let` header before its `=`, a `|`
/// union case's `of` payload, a `fun` parameter before its `->`, or a record
/// field line (`{`, `[<…>]`, `name:`). A command line's quoted word
/// (`echo key: 'it // works'`) is never a tick, whatever the words
/// before it are [D:tyvar-tick-shape]: after a variable's name comes
/// what follows a type, never another word, and no quote later in the
/// line's code is one that can only close a string.
/// Without it an odd tick count in a type (`type Box<'a> = {` then
/// `v: 'a` on the next line) opened a phantom string that hid the brace.
let isTyvarTick (s: string) (i: int) : bool =
    let isIdent c =
        System.Char.IsLetterOrDigit c || c = '_'

    let typeLine () = tickLineBefore s i

    // what follows a type variable: the line's end, a closer, a
    // separator, an arrow or a comment
    let followsType (j: int) =
        let mutable k = j

        while k < s.Length && (s[k] = ' ' || s[k] = '\t') do
            k <- k + 1

        k >= s.Length
        || s[k] = '\n'
        || s[k] = '\r'
        || ",>)*|;}]=".Contains s[k]
        || (s[k] = '-' && k + 1 < s.Length && s[k + 1] = '>')
        || (s[k] = '/' && k + 1 < s.Length && s[k + 1] = '/')

    s[i] = '\''
    && i + 1 < s.Length
    && (System.Char.IsLetter s[i + 1] || s[i + 1] = '_')
    && (let mutable j = i + 1

        while j < s.Length && isIdent s[j] do
            j <- j + 1

        not (j < s.Length && s[j] = '\'') && followsType j)
    && (let mutable k = i - 1

        while k >= 0 && s[k] = ' ' do
            k <- k - 1

        k >= 0
        && ("<,:(*>|".Contains s[k]
            || (k >= 1 && s[k] = 'f' && s[k - 1] = 'o' && (k = 1 || not (isIdent s[k - 2])))))
    && typeLine ()
    && not (tickClosesLater s i)

let private tripleAt (s: string) (j: int) =
    j + 2 < s.Length && s[j] = '"' && s[j + 1] = '"' && s[j + 2] = '"'

// a string opener at i in code (top level or a hole): raw kinds
// [D:raw-strings] — verbatim @"..." ("" = one quote, no escapes) and
// triple-quoted """...""" (no escapes, closes at the first triple);
// `$` turns a plain or triple quote into its interpolated twin
let private opener (s: string) (i: int) (modes: ScanMode list) : struct (bool * ScanMode list * int) =
    let c = s[i]
    let dollar = i > 0 && s[i - 1] = '$'

    if c = '@' && i + 1 < s.Length && s[i + 1] = '"' then
        struct (true, Verbatim :: modes, i + 1)
    elif tripleAt s i then
        struct (true, (if dollar then InterpTriple else Triple) :: modes, i + 2)
    elif c = '"' then
        struct (true, (if dollar then Interp else Plain) :: modes, i)
    elif c = '\'' && not (isTyvarTick s i) then
        struct (true, Single :: modes, i)
    else
        struct (false, modes, i)

// an opener can only start on these three characters — every other
// code character skips the probe
let inline private mayOpen (c: char) = c = '"' || c = '\'' || c = '@'

// the one machine's loop: `step` sees each code character (outside
// strings) and stops the scan by answering true — the scan's index and
// open modes come back, so a search ends at its first hit
let private scanCore (modes0: ScanMode list) (step: int -> char -> bool) (s: string) : struct (int * ScanMode list) =
    let mutable i = 0
    let mutable stop = false
    // innermost first; empty = top-level code
    let mutable modes: ScanMode list = modes0

    while not stop && i < s.Length do
        let c = s[i]

        match modes with
        | [] ->
            if mayOpen c then
                let struct (opened, m, j) = opener s i modes

                if opened then
                    modes <- m
                    i <- j
                else
                    stop <- step i c
            else
                stop <- step i c
        | Hole d :: rest ->
            let struct (opened, m, j) =
                if mayOpen c then
                    opener s i modes
                else
                    struct (false, modes, i)

            if opened then
                modes <- m
                i <- j
            elif c = '{' then
                modes <- Hole(d + 1) :: rest
            elif c = '}' then
                modes <- (if d = 0 then rest else Hole(d - 1) :: rest)
        | (Plain | Interp as m) :: rest ->
            if c = '\\' && i + 1 < s.Length then
                i <- escapeEnd s i
            elif c = '"' then
                modes <- rest
            elif m = Interp && c = '{' then
                if i + 1 < s.Length && s[i + 1] = '{' then
                    i <- i + 1
                else
                    modes <- Hole 0 :: modes
        | Single :: rest ->
            if c = '\'' then
                modes <- rest
        | Verbatim :: rest ->
            if c = '"' then
                if i + 1 < s.Length && s[i + 1] = '"' then
                    i <- i + 1
                else
                    modes <- rest
        | (Triple | InterpTriple as m) :: rest ->
            if tripleAt s i then
                i <- i + 2
                modes <- rest
            elif m = InterpTriple && c = '{' then
                if i + 1 < s.Length && s[i + 1] = '{' then
                    i <- i + 1
                else
                    modes <- Hole 0 :: modes

        if not stop then
            i <- i + 1

    struct (i, modes)

let private stringScanFrom
    (modes0: ScanMode list)
    (f: 'a -> int -> char -> 'a)
    (init: 'a)
    (s: string)
    : struct ('a * ScanMode list) =
    let mutable st = init

    let struct (_, modes) =
        scanCore
            modes0
            (fun i c ->
                st <- f st i c
                false)
            s

    struct (st, modes)

let stringScan (f: 'a -> int -> char -> 'a) (init: 'a) (s: string) : 'a * bool =
    let struct (st, modes) = stringScanFrom [] f init s
    st, not modes.IsEmpty

let foldOutsideStrings (f: 'a -> int -> char -> 'a) (init: 'a) (s: string) : 'a =
    let struct (st, _) = stringScanFrom [] f init s
    st

/// `foldOutsideStrings` over one chunk of a longer text, from the state
/// the chunks before it left
let foldOutsideStringsFrom
    (StringState modes)
    (f: 'a -> int -> char -> 'a)
    (init: 'a)
    (chunk: string)
    : struct ('a * StringState) =
    let struct (st, modes) = stringScanFrom modes f init chunk
    struct (st, StringState modes)

/// where a line's `//` comment starts, or -1
let commentAt (line: string) : int =
    // comment only at line start or after whitespace: bareword URLs
    // (https://...) live in command lines (nuget-script receipt)
    if line.IndexOf("//", System.StringComparison.Ordinal) < 0 then
        -1
    else

        let struct (i, _) =
            scanCore
                []
                (fun i c ->
                    c = '/'
                    && i + 1 < line.Length
                    && line[i + 1] = '/'
                    && (i = 0 || System.Char.IsWhiteSpace line[i - 1]))
                line

        if i < line.Length then i else -1

// All four weir string kinds are single-line, so a line ending inside
// one can never be completed by more input — the multiline REPL submits
// such a buffer instead of growing it [D:repl-multiline]
let endsInsideString (s: string) : bool =
    let struct (_, modes) = stringScanFrom [] (fun () _ _ -> ()) () s
    not modes.IsEmpty

/// the literal a text ends in, innermost [D:complete-outside-names]: what
/// a name put at its end is read as. An interpolation hole is code
type OpenLiteral =
    | InCode
    | InPlain
    | InSingle
    | InVerbatim
    | InTriple
    | InInterp
    | InInterpTriple

let openLiteral (s: string) : OpenLiteral =
    let struct (_, modes) = stringScanFrom [] (fun () _ _ -> ()) () s

    match modes with
    | []
    | Hole _ :: _ -> InCode
    | Plain :: _ -> InPlain
    | Single :: _ -> InSingle
    | Verbatim :: _ -> InVerbatim
    | Triple :: _ -> InTriple
    | Interp :: _ -> InInterp
    | InterpTriple :: _ -> InInterpTriple

// endsInsideString over a text fed in chunks, linear in the total
// [D:one-scanner]: the state after `a` then `b` is the state after
// `a + b` whenever `b` starts with a newline (no lookahead or lookbehind
// matches across one)
let stringStart: StringState = StringState []

let stringStep (StringState modes) (chunk: string) : StringState =
    let struct (_, modes) = stringScanFrom modes (fun () _ _ -> ()) () chunk
    StringState modes

let isInsideString (StringState modes) : bool = not modes.IsEmpty
