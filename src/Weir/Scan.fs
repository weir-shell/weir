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

    let typeLine () =
        let ls = (if i = 0 then -1 else s.LastIndexOf('\n', i - 1)) + 1
        let pre = s.Substring(ls, i - ls)
        let head = pre.TrimStart()

        let word (w: string) =
            head.StartsWith(w + " ") || head.StartsWith(w + "\t")

        let beforeEq () = not (pre.Contains '=')

        let afterFun () =
            let f = pre.LastIndexOf "fun "

            f >= 0
            && (f = 0 || not (isIdent pre[f - 1]))
            && not (pre.Substring(f).Contains "->")

        let fieldHead () =
            let mutable h = head

            while h.StartsWith "[<" && h.Contains ">]" do
                h <- h.Substring(h.IndexOf ">]" + 2).TrimStart()

            let mutable j = 0

            while j < h.Length && isIdent h[j] do
                j <- j + 1

            let rest = h.Substring(j).TrimStart()
            j > 0 && rest.StartsWith ":" && not (rest.StartsWith "::")

        word "type"
        || (word "pub" && head.Substring(4).TrimStart().StartsWith "type ")
        || word "and"
        || (word "let" && beforeEq ())
        || (head.StartsWith "|" && pre.Contains " of " && not (pre.Contains "->"))
        || (head.StartsWith "{" && beforeEq ())
        || afterFun ()
        || fieldHead ()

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

    // a quote no name follows can only close a string (`'a, b'`): with
    // one ahead in the line's code — double-quoted text skipped, a
    // comment not entered — the quote at `i` opened it. The look ahead
    // is as long as a quoted word gets, so a line of many ticks costs
    // its length
    let closesLater () =
        let mutable j = i + 1
        let last = min s.Length (i + 1 + 4096)
        let mutable found = false
        let mutable stop = false

        while not stop && not found && j < last do
            let c = s[j]

            if c = '\n' then
                stop <- true
            elif c = '"' then
                j <- j + 1

                while j < s.Length && s[j] <> '"' && s[j] <> '\n' do
                    if s[j] = '\\' then
                        j <- j + 1

                    j <- j + 1
            elif
                c = '/'
                && j + 1 < s.Length
                && s[j + 1] = '/'
                && (s[j - 1] = ' ' || s[j - 1] = '\t')
            then
                stop <- true
            elif
                c = '\''
                && not (j + 1 < s.Length && (System.Char.IsLetter s[j + 1] || s[j + 1] = '_'))
            then
                found <- true

            j <- j + 1

        found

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
    && not (closesLater ())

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
