module Weir.Types

// Reifier desugar targets carry an un-typeable '|' prefix
// [D:drop-reify-builtins]: identifiers start [A-Za-z_], so `| complete`
// resolves while user code cannot name it. Suggestion and completion
// pools filter to user-typeable names.
let isUserName (n: string) =
    n.Length > 0 && (System.Char.IsLetter n[0] || n[0] = '_')

/// The diagnostic codes [D:diagnostic-codes]: the stable name of the rule a
/// diagnostic reports. A code is set where the diagnostic is raised and never
/// read back from its text, so a message can be reworded without moving it.
module Codes =
    let parse = "parse"
    let layout = "layout"
    let directive = "directive"
    let import = "import"
    let export = "export"
    let typeMismatch = "type-mismatch"
    let undeterminedType = "undetermined-type"
    let infiniteType = "infinite-type"
    let typeArity = "type-arity"
    let notAFunction = "not-a-function"
    let notARecord = "not-a-record"
    let notEquatable = "not-equatable"
    let notOrderable = "not-orderable"
    let notRenderable = "not-renderable"
    let operator = "operator"
    let index = "index"
    let unbound = "unbound"
    let unknownMember = "unknown-member"
    let unknownField = "unknown-field"
    let unknownType = "unknown-type"
    let unknownCase = "unknown-case"
    let unknownModule = "unknown-module"
    let unknownAttribute = "unknown-attribute"
    let unknownFormat = "unknown-format"
    let ambiguousName = "ambiguous-name"
    let moduleQualified = "module-qualified"
    let reservedName = "reserved-name"
    let duplicate = "duplicate"
    let retired = "retired"
    let deprecated = "deprecated"
    let privateName = "private"
    let shadowedCommand = "shadowed-command"
    let foreignForm = "foreign-form"
    let literal = "literal"
    let uppercaseName = "uppercase-name"
    let scopeForm = "scope-form"
    let precedence = "precedence"
    let lowercaseBinding = "lowercase-binding"
    let unusedBinding = "unused-binding"
    let discard = "discard"
    let nonUnitStatement = "non-unit-statement"
    let refutableBinder = "refutable-binder"
    let nonExhaustive = "non-exhaustive"
    let unreachableArm = "unreachable-arm"
    let pattern = "pattern"
    let regex = "regex"
    let regexBinderCount = "regex-binder-count"
    let recordShape = "record-shape"
    let readOnlyRecord = "read-only-record"
    let recordFromDefaults = "record-from-defaults"
    let anonymousRecord = "anonymous-record"
    let commandArgument = "command-argument"
    let formPosition = "form-position"
    let loopForm = "loop-form"
    let argumentOrder = "argument-order"
    let exitCode = "exit-code"
    let globPattern = "glob-pattern"
    let scriptOnly = "script-only"
    let effect = "effect"
    let effectBeforeArgs = "effect-before-args"
    let validatedType = "validated-type"
    let attribute = "attribute"
    let loadShape = "load-shape"
    let adapterSlot = "adapter-slot"
    let wireType = "wire-type"
    let wireIdentity = "wire-identity"
    let taggedUnion = "tagged-union"
    let yamlDistrict = "yaml-district"
    let sigFile = "sig"
    let schema = "schema"
    let cmdNotFound = "cmd-not-found"
    let reEnumeration = "re-enumeration"
    let redundantTolist = "redundant-tolist"
    let listEarlyExit = "list-early-exit"
    let tempDirCleanup = "temp-dir-cleanup"
    let continuedCommand = "continued-command"
    let debugAid = "debug-aid"
    let stringLiteralDollar = "string-literal-dollar"
    let docAlign = "doc-align"
    let sessionKey = "session-key"
    let sessionNamesDeclaration = "session-names-declaration"
    let sessionShape = "session-shape"
    let sessionType = "session-type"
    let sessionValue = "session-value"
    let initAlias = "init-alias"
    let initDecl = "init-decl"
    let initMarker = "init-marker"
    let moduleDeclaresOnly = "module-declares-only"
    let importedHere = "imported-here"
    let budget = "budget"
    let io = "io"
    let internalFault = "internal"

    /// every code with what it marks, in the order the reference lists them
    let all: (string * string) list = [
        parse, "the text is not weir"
        layout, "the file's indentation or a statement's shape on its lines"
        directive, "a `#` line: `#weir`, `#sig`, a REPL directive in a script"
        import, "an `import` that does not resolve, or a module that cannot load"
        export, "a `pub` declaration that cannot export"
        typeMismatch, "a value of one type where another is expected, a written type included"
        undeterminedType, "a type nothing in the statement decides"
        infiniteType, "a type that would contain itself"
        typeArity, "a type given the wrong number of type arguments, or an undeclared type parameter"
        notAFunction,
        "a value applied, piped into or composed as a function that is not one, or given too many arguments"
        notARecord, "a field read or update on a value that is not a record"
        notEquatable, "`==` or a key over a type that has no equality"
        notOrderable, "a sort key, or `<` and its kin, over a type that has no order"
        notRenderable, "`show`, an interpolation hole or `print` over a value that does not render"
        operator, "an operator on types it is not defined for"
        index, "an index or slice on a value that takes none"
        unbound, "a name nothing binds"
        unknownMember, "a module member that does not exist"
        unknownField, "a record field that does not exist"
        unknownType, "a type that does not exist"
        unknownCase, "a union case that does not exist"
        unknownModule, "a module that does not exist"
        unknownAttribute, "an attribute that does not exist"
        unknownFormat, "an adapter format that does not exist"
        ambiguousName, "a name that more than one declaration answers"
        moduleQualified, "a module member written bare, or a module used as a value"
        reservedName, "a declaration that takes a built-in's name"
        duplicate, "a name, field, case, key or attribute given twice"
        retired, "a name weir used to have; the message names its replacement"
        deprecated,
        "a name on its way out: it still works, and the message names its replacement and the release where it goes (a warning)"
        privateName, "a module's member or type that is not exported"
        shadowedCommand, "a command head that a binding of the same name hides"
        foreignForm, "another language's spelling of something weir writes differently"
        literal, "a number, size, duration or string literal that is not written that way"
        uppercaseName, "a type or case name that starts lowercase"
        scopeForm, "a `within` head or section that does not fit its kind"
        precedence, "an expression that parses differently from how it reads"
        lowercaseBinding, "a binder that starts with a capital"
        unusedBinding, "a `let` nothing reads"
        discard, "a value computed and dropped"
        nonUnitStatement, "a line in a block whose value is neither bound nor unit"
        refutableBinder, "a `let` pattern that can fail"
        nonExhaustive, "a `match` that misses a case"
        unreachableArm, "a `match` arm no value reaches"
        pattern, "a pattern that does not fit the value it matches"
        regex, "a regex that does not compile"
        regexBinderCount, "a `Regex` pattern whose binders do not fit its groups"
        recordShape, "a record literal whose fields fit no declared record"
        readOnlyRecord, "a literal or update of a record only weir fills in"
        recordFromDefaults, "a whole literal of a record that is built from its defaults"
        anonymousRecord, "an anonymous record that cannot be formed"
        commandArgument, "a value that cannot be a command's word, head or input"
        formPosition, "a form used where it does not go"
        loopForm, "a `retry`, `poll` or `repeat` whose options or body do not fit"
        argumentOrder, "a member's arguments in the wrong order"
        exitCode, "an exit code outside 0..255"
        globPattern, "a `Path.glob` pattern that cannot be one"
        scriptOnly, "something only a script file has, used in the REPL or `-e`"
        effect, "an effect a `pure`, `readonly`, `plan` or `validate` region forbids"
        effectBeforeArgs, "an effect above the script's `Args.load` or `Env.load`"
        validatedType, "a `validate` block or a validated type's constructor misused"
        attribute, "an attribute in the wrong place or with the wrong argument"
        loadShape, "a type `Args.load` or `Env.load` cannot load"
        adapterSlot, "a `from` or `to` whose type slot does not fit the format"
        wireType, "a type that cannot cross an adapter"
        wireIdentity, "two fields or cases with one name on the wire"
        taggedUnion, "a `[<Tag>]` union that breaks the tagged-union rules"
        yamlDistrict, "a `yaml` block, patch or splice that cannot be one"
        sigFile, "a command signature"
        schema, "a schema"
        cmdNotFound, "a command that is not on PATH (a warning)"
        reEnumeration, "a lazy seq read a second time (a warning)"
        redundantTolist, "`Seq.toList` over what is already a list (a warning)"
        listEarlyExit, "an early exit over a list that was read whole (a warning)"
        tempDirCleanup, "a temp directory removed by hand (a warning)"
        continuedCommand, "a command line that reads as two (a warning)"
        debugAid, "a `Debug` call left in (a warning)"
        stringLiteralDollar,
        "`$name` inside a plain \"…\" where `name` is a binding: the string holds the text, not the value (a warning)"
        docAlign, "a `///` doc that does not sit on its declaration"
        sessionKey, "a `#session` key given twice or unknown, in an init file"
        sessionNamesDeclaration, "a `#session` value that names a declaration it cannot use"
        sessionShape, "a `#session` line that is not `key = value`"
        sessionType, "a `#session` value of the wrong type"
        sessionValue, "a `#session` value that cannot be one"
        initAlias, "an alias in an init file that cannot be one"
        initDecl, "a declaration an init file does not allow"
        initMarker, "an init file without its `#init` first line"
        moduleDeclaresOnly, "a module whose top level does more than declare"
        importedHere, "the import a module's error came through (a note)"
        budget, "a statement too large or too deeply nested to check"
        io, "a script that cannot be read: missing, a directory, unreadable, or not UTF-8 text"
        internalFault, "a fault in weir itself"
    ]

// Receipt records [D:receipts-read-only]: only the runtime mints these
// (`| complete`, `ls`/`Dir.entries`/`File.stat`, `Http.send`), so a literal
// asserts a run that never happened and an update rewrites one — and a
// derived field (Completed.ok) could contradict its source. Both forms
// are refused, each naming where the value comes from and the
// anonymous-record escape a row-typed function takes. Per type: the
// derived fields (a literal missing only those is still the receipt's
// shape, so it gets the teaching rather than the generic no-such-record
// error), the provenance sentence, what the record reports, and a
// ground-typed anonymous example ([D:anon-literals] refuses `[]`).
type Receipt = {
    Article: string
    Derived: string list
    Source: string
    Reports: string
    Anon: string
}

let receipts: Map<string, Receipt> =
    Map [
        "Completed",
        {
            Article = "a"
            Derived = [ "ok"; "elapsed" ]
            Source = "a Completed is what '| complete' returns — run a command to get one (sh -c \"exit 3\" | complete)"
            Reports = "a run that happened (ok follows exitCode)"
            Anon = "{| exitCode = 3 |}"
        }
        "FileRow",
        {
            Article = "a"
            Derived = [ "hidden" ]
            Source =
                "a FileRow is what 'ls', 'Dir.entries' and 'File.stat' return — stat a path to get one (File.stat \"a.txt\")"
            Reports = "a path as it was seen"
            Anon = "{| name = \"a.txt\"; path = \"a.txt\" |}"
        }
        "HttpResponse",
        {
            Article = "an"
            Derived = []
            Source =
                "an HttpResponse is what 'Http.send' returns — send a request to get one (Http.get url |> Http.send)"
            Reports = "a response that arrived"
            Anon = "{| status = 200 |}"
        }
        "HttpStream",
        {
            Article = "an"
            Derived = []
            Source =
                "an HttpStream is what 'Http.stream' returns — open a response to get one (Http.get url |> Http.stream)"
            Reports = "a response that is open"
            Anon = "{| status = 200 |}"
        }
        "Raised",
        {
            Article = "a"
            Derived = []
            Source =
                "a Raised is what '|> try located' carries when the expression raised — raise to get one (fail \"boom\" |> try located)"
            Reports = "a failure that happened"
            Anon = "{| message = \"boom\" |}"
        }
        "FileChunk",
        {
            Article = "a"
            Derived = []
            Source = "a FileChunk is what 'File.readFrom' returns — read a file to get one (File.readFrom 0B \"a.log\")"
            Reports = "what a read found"
            Anon = "{| next = 0B |}"
        }
        "FileLine",
        {
            Article = "a"
            Derived = []
            Source =
                "a FileLine is one line of the FileChunk 'File.readFrom' returns — read a file to get one (File.readFrom 0B \"a.log\")"
            Reports = "a line as it was read"
            Anon = "{| line = \"text\" |}"
        }
        "PromptStatus",
        {
            Article = "a"
            Derived = []
            Source =
                "a PromptStatus is what the REPL passes to the prompt function in init.weir — it describes the last entry"
            Reports = "how an entry went"
            Anon = "{| ok = true |}"
        }
    ]

let isReceipt (typeName: string) = Map.containsKey typeName receipts

/// the literal refusal (bare, named, or a bare literal that is the
/// receipt's shape minus its derived fields)
let receiptLiteralMsg (typeName: string) =
    let r = receipts[typeName]

    $"{r.Source}; a function over its fields takes any record with them, so a test can pass {r.Anon}"

/// the copy-and-update refusal; the same text at run time when a
/// row-typed updater reaches a receipt only at its call
let receiptUpdateMsg (typeName: string) =
    let r = receipts[typeName]

    $"{r.Article} {typeName} is read-only — it reports {r.Reports}, so no field changes after the fact; to carry different values build a record of your own, {r.Anon}"

// Option records [D:defaults-records]: each is built from the `defaults`
// value its module publishes. A literal names every field the type has,
// so it stops checking when the type gains one; an update of the
// defaults takes the new field's default instead. Per type: the article
// and the spelling the refusal shows.
let fromDefaults: Map<string, string * string> =
    Map [
        "HttpRequest",
        ("an", "{ Http.defaults with url = \"https://example.com\" } (or Http.get \"https://example.com\")")
        "ServerConfig", ("a", "{ Server.defaults with port = Some 8080 }")
        "HttpServerRequest", ("an", "{ Server.request with path = \"/health\" }")
        "Retry", ("a", "{ Retry.defaults with attempts = 3 }")
        "Poll", ("a", "{ Poll.defaults with timeout = 5m }")
    ]

let isFromDefaults (typeName: string) = Map.containsKey typeName fromDefaults

/// what a literal of an option record is told to write instead
let fromDefaultsHint (typeName: string) =
    let (article, example) = fromDefaults[typeName]

    $"{article} {typeName} is built from its defaults: {example}"

/// the literal refusal (named, or bare with the record's whole field set)
let fromDefaultsLiteralMsg (typeName: string) =
    $"{fromDefaultsHint typeName} — the type can gain a field in any release, and a literal that names every field would stop checking then"

// Parse/decode error excerpt [D:excerpt]: a builtin that embeds the
// caller's whole input in its error turns a 500KB invalid input into
// ~500KB of stderr (a log flood, printing the prefix of whatever
// derived value was fed in). So it is bounded: an input of 64 chars or
// fewer is quoted in full (the common typo stays readable, unchanged);
// a longer one shows a 64-char head and names the true length. The call
// site keeps its own surrounding quotes, so only the body is bounded.
[<Literal>]
let excerptHead = 64

/// String positions in Unicode code points [D:str-code-points]: a
/// surrogate pair is one position, so no index, length or cut can split
/// an astral char. An unpaired surrogate counts as one position.
module CodePoints =
    let private pairAt (s: string) (i: int) =
        System.Char.IsHighSurrogate s[i]
        && i + 1 < s.Length
        && System.Char.IsLowSurrogate s[i + 1]

    let private hasSurrogate (s: string) =
        System.MemoryExtensions.IndexOfAnyInRange(System.MemoryExtensions.AsSpan s, '\uD800', '\uDFFF')
        >= 0

    let private walkLength (s: string) : int =
        if not (hasSurrogate s) then
            s.Length
        else
            let mutable n = 0
            let mutable i = 0

            while i < s.Length do
                i <- i + (if pairAt s i then 2 else 1)
                n <- n + 1

            n

    /// `offset`, resuming a walk already at UTF-16 offset `fromUtf16` =
    /// code point `fromCp`: a run of increasing targets costs one pass
    let offsetFrom (s: string) (fromUtf16: int) (fromCp: int) (cp: int) : int =
        let mutable n = fromCp
        let mutable i = fromUtf16

        while n < cp && i < s.Length do
            i <- i + (if pairAt s i then 2 else 1)
            n <- n + 1

        i

    // a long string's code points are indexed once per string instance
    // [D:str-code-points], so a char loop over it is not quadratic: the
    // count, and the UTF-16 offset of every `stride`-th code point.
    // A short string is walked; the walk is cheaper than the lookup.
    [<Literal>]
    let private indexedFrom = 256

    [<Literal>]
    let private stride = 64

    [<AllowNullLiteral>]
    type private Index(count: int, marks: int[]) =
        member _.Count = count
        member _.Marks = marks

    let private indexes =
        System.Runtime.CompilerServices.ConditionalWeakTable<string, Index>()

    let private build (s: string) : Index =
        let marks = ResizeArray<int>()
        let mutable n = 0
        let mutable i = 0

        while i < s.Length do
            if n % stride = 0 then
                marks.Add i

            i <- i + (if pairAt s i then 2 else 1)
            n <- n + 1

        if n % stride = 0 then
            marks.Add i

        Index(n, marks.ToArray())

    // a long string with no surrogate needs no index [D:str-cp-plain]:
    // a position is its offset. It never enters the table, so a stream
    // of strings adds nothing; the last one each thread scanned is
    // remembered (weakly), so a loop over one string scans it once
    let private lastPlain =
        new System.Threading.ThreadLocal<System.WeakReference<string>>(fun () -> System.WeakReference<string>(null))

    // the long string's index; null when it is plain (no surrogate)
    let private indexOf (s: string) : Index =
        let memo = lastPlain.Value

        match memo.TryGetTarget() with
        | true, t when obj.ReferenceEquals(t, s) -> null
        | _ ->
            match indexes.TryGetValue s with
            | true, ix -> ix
            | _ when not (hasSurrogate s) ->
                memo.SetTarget s
                null
            | _ ->
                indexes.GetValue(
                    s,
                    System.Runtime.CompilerServices.ConditionalWeakTable<string, Index>.CreateValueCallback build
                )

    /// the number of entries in the index table (tests: plain strings add none)
    let indexedForTest () : int = Seq.length indexes

    /// the number of code points
    let length (s: string) : int =
        if s.Length <= indexedFrom then
            walkLength s
        else
            match indexOf s with
            | null -> s.Length
            | ix -> ix.Count

    /// the UTF-16 offset of code point `cp`, clamped to [0, s.Length] —
    /// O(cp) on a short string, O(stride) on an indexed one
    let offset (s: string) (cp: int) : int =
        if cp <= 0 then
            0
        elif s.Length <= indexedFrom then
            offsetFrom s 0 0 cp
        else
            match indexOf s with
            | null -> min cp s.Length
            | ix ->
                let marks = ix.Marks
                let k = min (cp / stride) (marks.Length - 1)
                offsetFrom s marks[k] (k * stride) cp

    /// the code-point index of a UTF-16 offset
    let ofOffset (s: string) (utf16: int) : int =
        if s.Length > indexedFrom && isNull (indexOf s) then
            utf16
        else
            length (s.Substring(0, utf16))

    /// `count` code points from code point `start` (both clamped)
    let sub (s: string) (start: int) (count: int) : string =
        let a = offset s start
        let b = offset s (start + count)
        s.Substring(a, b - a)

    /// the first `count` code points
    let head (s: string) (count: int) : string = s.Substring(0, offset s count)

    let padLeft (w: int) (s: string) : string =
        let n = length s
        if n >= w then s else System.String(' ', w - n) + s

    let padRight (w: int) (s: string) : string =
        let n = length s
        if n >= w then s else s + System.String(' ', w - n)

    /// the order of strings [D:str-order-code-points]: by code point, as
    /// UTF-8 bytes order — the first differing UTF-16 units decide, and
    /// only a surrogate against U+E000..U+FFFF needs the fix-up (an
    /// astral character sorts after the whole BMP). Zero exactly for
    /// equal strings
    let compare (x: string) (y: string) : int =
        let i =
            System.MemoryExtensions.CommonPrefixLength(
                System.MemoryExtensions.AsSpan x,
                System.MemoryExtensions.AsSpan y
            )

        if i = x.Length || i = y.Length then
            sign (x.Length - y.Length)
        else
            let a = x[i]
            let b = y[i]

            if
                a >= '\uD800'
                && b >= '\uD800'
                && System.Char.IsSurrogate a <> System.Char.IsSurrogate b
            then
                if System.Char.IsSurrogate a then 1 else -1
            elif a < b then
                -1
            else
                1

/// Terminal cell widths [D:str-width]: how many columns a string takes
/// when printed. East Asian Wide/Fullwidth and emoji presentation take
/// two, combining marks, format characters and controls none, the rest
/// one; an escape sequence (CSI such as SGR colour, OSC) takes none.
/// Emoji sequences count as one glyph: a ZWJ joins the next character
/// into the one before, VS16 turns a narrow character into emoji
/// presentation, a skin-tone modifier or a second regional indicator
/// (a flag's) adds nothing. Terminals disagree at the edges (ambiguous
/// width counts one).
module CellWidth =
    // East_Asian_Width W and F, Unicode 16.0, as inclusive (lo, hi) ranges
    // (generated from the UCD; planes 2 and 3 are wide whole)
    let private wide: (int * int)[] = [|
        0x1100, 0x115F
        0x231A, 0x231B
        0x2329, 0x232A
        0x23E9, 0x23EC
        0x23F0, 0x23F0
        0x23F3, 0x23F3
        0x25FD, 0x25FE
        0x2614, 0x2615
        0x2630, 0x2637
        0x2648, 0x2653
        0x267F, 0x267F
        0x268A, 0x268F
        0x2693, 0x2693
        0x26A1, 0x26A1
        0x26AA, 0x26AB
        0x26BD, 0x26BE
        0x26C4, 0x26C5
        0x26CE, 0x26CE
        0x26D4, 0x26D4
        0x26EA, 0x26EA
        0x26F2, 0x26F3
        0x26F5, 0x26F5
        0x26FA, 0x26FA
        0x26FD, 0x26FD
        0x2705, 0x2705
        0x270A, 0x270B
        0x2728, 0x2728
        0x274C, 0x274C
        0x274E, 0x274E
        0x2753, 0x2755
        0x2757, 0x2757
        0x2795, 0x2797
        0x27B0, 0x27B0
        0x27BF, 0x27BF
        0x2B1B, 0x2B1C
        0x2B50, 0x2B50
        0x2B55, 0x2B55
        0x2E80, 0x2E99
        0x2E9B, 0x2EF3
        0x2F00, 0x2FD5
        0x2FF0, 0x303E
        0x3041, 0x3096
        0x3099, 0x30FF
        0x3105, 0x312F
        0x3131, 0x318E
        0x3190, 0x31E5
        0x31EF, 0x321E
        0x3220, 0x3247
        0x3250, 0xA48C
        0xA490, 0xA4C6
        0xA960, 0xA97C
        0xAC00, 0xD7A3
        0xF900, 0xFAFF
        0xFE10, 0xFE19
        0xFE30, 0xFE52
        0xFE54, 0xFE66
        0xFE68, 0xFE6B
        0xFF01, 0xFF60
        0xFFE0, 0xFFE6
        0x16FE0, 0x16FE4
        0x16FF0, 0x16FF1
        0x17000, 0x187F7
        0x18800, 0x18CD5
        0x18CFF, 0x18D08
        0x1AFF0, 0x1AFF3
        0x1AFF5, 0x1AFFB
        0x1AFFD, 0x1AFFE
        0x1B000, 0x1B122
        0x1B132, 0x1B132
        0x1B150, 0x1B152
        0x1B155, 0x1B155
        0x1B164, 0x1B167
        0x1B170, 0x1B2FB
        0x1D300, 0x1D356
        0x1D360, 0x1D376
        0x1F004, 0x1F004
        0x1F0CF, 0x1F0CF
        0x1F18E, 0x1F18E
        0x1F191, 0x1F19A
        0x1F200, 0x1F202
        0x1F210, 0x1F23B
        0x1F240, 0x1F248
        0x1F250, 0x1F251
        0x1F260, 0x1F265
        0x1F300, 0x1F320
        0x1F32D, 0x1F335
        0x1F337, 0x1F37C
        0x1F37E, 0x1F393
        0x1F3A0, 0x1F3CA
        0x1F3CF, 0x1F3D3
        0x1F3E0, 0x1F3F0
        0x1F3F4, 0x1F3F4
        0x1F3F8, 0x1F43E
        0x1F440, 0x1F440
        0x1F442, 0x1F4FC
        0x1F4FF, 0x1F53D
        0x1F54B, 0x1F54E
        0x1F550, 0x1F567
        0x1F57A, 0x1F57A
        0x1F595, 0x1F596
        0x1F5A4, 0x1F5A4
        0x1F5FB, 0x1F64F
        0x1F680, 0x1F6C5
        0x1F6CC, 0x1F6CC
        0x1F6D0, 0x1F6D2
        0x1F6D5, 0x1F6D7
        0x1F6DC, 0x1F6DF
        0x1F6EB, 0x1F6EC
        0x1F6F4, 0x1F6FC
        0x1F7E0, 0x1F7EB
        0x1F7F0, 0x1F7F0
        0x1F90C, 0x1F93A
        0x1F93C, 0x1F945
        0x1F947, 0x1F9FF
        0x1FA70, 0x1FA7C
        0x1FA80, 0x1FA89
        0x1FA8F, 0x1FAC6
        0x1FACE, 0x1FADC
        0x1FADF, 0x1FAE9
        0x1FAF0, 0x1FAF8
        0x20000, 0x2FFFD
        0x30000, 0x3FFFD
    |]

    let private isWide (cp: int) =
        // binary search over the ranges
        let mutable lo = 0
        let mutable hi = wide.Length - 1
        let mutable found = false

        while not found && lo <= hi do
            let mid = (lo + hi) / 2
            let a, b = wide[mid]

            if cp < a then hi <- mid - 1
            elif cp > b then lo <- mid + 1
            else found <- true

        found

    let private isRegional (cp: int) = cp >= 0x1F1E6 && cp <= 0x1F1FF

    /// one code point's cells, out of context
    let ofRune (r: System.Text.Rune) : int =
        let cp = r.Value

        if cp = 0xAD then
            1 // the soft hyphen prints, as wcwidth counts it
        elif (cp >= 0x1160 && cp <= 0x11FF) || (cp >= 0xD7B0 && cp <= 0xD7FF) then
            0 // Hangul medial vowels and final consonants join the syllable
        else
            match System.Text.Rune.GetUnicodeCategory r with
            | System.Globalization.UnicodeCategory.NonSpacingMark
            | System.Globalization.UnicodeCategory.EnclosingMark
            | System.Globalization.UnicodeCategory.Format
            | System.Globalization.UnicodeCategory.Control -> 0
            | _ -> if isWide cp || isRegional cp then 2 else 1

    // the length of the escape sequence at i (s[i] = ESC): CSI to its
    // final byte, OSC/DCS/APC/PM/SOS to BEL or ST, else ESC and one char
    let private escapeLen (s: string) (i: int) : int =
        if i + 1 >= s.Length then
            1
        else
            match s[i + 1] with
            | '[' ->
                let mutable j = i + 2

                while j < s.Length && (s[j] < '@' || s[j] > '~') do
                    j <- j + 1

                min (j + 1) s.Length - i
            | ']'
            | 'P'
            | '_'
            | '^'
            | 'X' ->
                let mutable j = i + 2
                let mutable stop = false

                while not stop && j < s.Length do
                    if s[j] = '\a' then
                        stop <- true
                        j <- j + 1
                    elif s[j] = '\x1b' && j + 1 < s.Length && s[j + 1] = '\\' then
                        stop <- true
                        j <- j + 2
                    else
                        j <- j + 1

                j - i
            | _ -> 2

    /// the columns `s` takes in a terminal
    let ofString (s: string) : int =
        let mutable w = 0
        let mutable i = 0
        // the previous glyph's own cells, for VS16; -1 after a ZWJ
        let mutable prev = 0
        let mutable prevRegional = false

        while i < s.Length do
            if s[i] = '\x1b' then
                i <- i + escapeLen s i
                prev <- 0
                prevRegional <- false
            else
                let r =
                    match System.Text.Rune.TryGetRuneAt(s, i) with
                    | true, r -> r
                    | _ -> System.Text.Rune.ReplacementChar

                let step = if System.Char.IsSurrogatePair(s, i) then 2 else 1

                let cp = r.Value

                if prev = -1 then
                    // joined into the glyph before the ZWJ
                    prev <- 2
                elif cp = 0x200D then
                    // a joiner with no glyph before it joins nothing
                    if prev > 0 then
                        prev <- -1
                elif cp = 0xFE0F then
                    // emoji presentation of a narrow glyph
                    if prev = 1 then
                        w <- w + 1
                        prev <- 2
                elif cp >= 0x1F3FB && cp <= 0x1F3FF && prev = 2 then
                    () // a skin tone merges into its emoji
                elif isRegional cp && prevRegional then
                    prevRegional <- false // the flag's second half
                else
                    let c = ofRune r
                    w <- w + c

                    if c > 0 then
                        prev <- c

                    prevRegional <- isRegional cp

                i <- i + step

        w

// hostile bytes from data must not reach a terminal [D:binary-echo]:
// the length of an SGR sequence (`ESC [ [0-9;:]* m`) starting at i, or
// 0 [D:tty-color]. SGR sets display attributes only — colour, bold,
// underline, reset — so it cannot move the cursor, clear the screen,
// set the title, or write the clipboard; keeping it is safe where the
// other escape families are not.
let private sgrLenAt (s: string) (i: int) : int =
    if i + 1 < s.Length && s.[i + 1] = '[' then
        let mutable j = i + 2

        while j < s.Length && (System.Char.IsDigit s.[j] || s.[j] = ';' || s.[j] = ':') do
            j <- j + 1

        if j < s.Length && s.[j] = 'm' then j - i + 1 else 0
    else
        0

// [D:binary-echo] already ruled that a NUL-bearing echo refuses a tty;
// this is the same rule one class wider, covering the data a renderer
// prints. A filename or field carrying OSC/DCS escapes, a bare ESC, a
// cursor/screen CSI, or C0/C1 controls can clear the screen, set the
// window title, or write the clipboard. So tty-bound data renderers
// neutralize those bytes: the ESC introducer, C0 controls except \t,
// \n and a bare CR, DEL, and the C1 range render as a visible \xNN
// escape so the text stays honest. CR passes [D:tty-cr-pass]: it only
// returns the cursor, and progress lines rewrite themselves with it.
// SGR sequences are the other exception [D:tty-color]: display-only,
// so intentional colour (the Color module, a coloured prompt) survives
// while every terminal-driving family stays neutralized. Applied only at a tty and only to data — redirected
// output is byte-faithful.
// Bidi controls render as a visible \uXXXX too [D:tty-bidi-sanitize]:
// the text the user reads must match the bytes (Trojan Source).
// `json`: the text is a JSON document [D:json-tty-escape] — a control in
// it stands inside a string, and is written as the `\u00XX` escape JSON
// has, where the `\xNN` a message shows is no JSON at all
let private sanitizeAs (json: bool) (strict: bool) (s: string) : string =
    // bidi = the embeddings/overrides U+202A..202E, the isolates
    // U+2066..2069, LRM/RLM (U+200E/200F) and ALM (U+061C)
    let bidi (c: char) =
        let n = int c

        (n >= 0x202A && n <= 0x202E)
        || (n >= 0x2066 && n <= 0x2069)
        || n = 0x200E
        || n = 0x200F
        || n = 0x061C

    // hostile = ESC (0x1B) the introducer, DEL (0x7F), any C0 control
    // (< 0x20) except TAB, LF and CR [D:tty-cr-pass], and the C1 range
    // (0x80..0x9F)
    let hostile (c: char) =
        let n = int c

        n = 0x1B
        || n = 0x7F
        || (n < 0x20 && c <> '\t' && c <> '\n' && (strict || c <> '\r'))
        || (n >= 0x80 && n <= 0x9F)

    if not (s |> Seq.exists (fun c -> hostile c || bidi c)) then
        s
    else
        let sb = System.Text.StringBuilder(s.Length)
        let hex = "0123456789abcdef"
        let hexU = "0123456789ABCDEF"
        let mutable i = 0

        while i < s.Length do
            let c = s.[i]

            if int c = 0x1B then
                match (if strict then 0 else sgrLenAt s i) with
                | 0 ->
                    // a non-SGR escape (OSC/DCS/cursor CSI/lone ESC): the
                    // introducer renders visible; the rest is now inert text
                    sb.Append(if json then "\\u001B" else "\\x1b") |> ignore
                    i <- i + 1
                | n ->
                    sb.Append(s.Substring(i, n)) |> ignore // SGR kept verbatim
                    i <- i + n
            elif hostile c then
                let n = int c

                if json then
                    sb.Append("\\u00").Append(hexU[(n >>> 4) &&& 0xF]).Append(hexU[n &&& 0xF])
                    |> ignore
                else
                    sb.Append("\\x").Append(hex[(n >>> 4) &&& 0xF]).Append(hex[n &&& 0xF]) |> ignore

                i <- i + 1
            elif bidi c then
                let n = int c

                sb
                    .Append("\\u")
                    .Append(hexU[(n >>> 12) &&& 0xF])
                    .Append(hexU[(n >>> 8) &&& 0xF])
                    .Append(hexU[(n >>> 4) &&& 0xF])
                    .Append(hexU[n &&& 0xF])
                |> ignore

                i <- i + 1
            else
                sb.Append c |> ignore
                i <- i + 1

        sb.ToString()

let private sanitizeWith (strict: bool) (s: string) : string = sanitizeAs false strict s

let sanitizeTtyData (s: string) : string = sanitizeWith false s

/// a JSON document for a terminal [D:json-tty-escape]: what would drive
/// the terminal is shown, in escapes a JSON reader still takes
let sanitizeTtyJson (s: string) : string = sanitizeAs true false s

/// weir's DATA renderers (the REPL and -e echo, table cells) show a
/// bare CR and SGR visibly too [D:tty-echo-strict]: what they render is
/// a value, never the user's intended terminal output
let sanitizeTtyEcho (s: string) : string = sanitizeWith true s

/// a data value quoted in a runtime message [D:error-data-escape]: CR,
/// LF, ESC and every control render visibly, as the echo renders them —
/// the value can neither rewrite, forge nor restyle the message line
let quoteData (s: string) : string =
    // the line and paragraph separators end a line to many of the things
    // that read a log, as LF does to all of them [D:diagnostic-data-bounded]
    (sanitizeTtyEcho s).Replace("\n", "\\x0a").Replace("\u2028", "\\u2028").Replace("\u2029", "\\u2029")

// Regex counts code points [D:regex-code-points]: .NET's engine walks
// UTF-16 units, so `.`, a negated class or `\S` would take half an emoji
// and an empty match could land inside one. The pattern is rewritten so
// every atom that can match a surrogate takes a whole pair instead, an
// astral literal is one unit for a quantifier, and no match starts
// between the halves of a pair. Groups keep their numbers (only
// non-capturing groups are added); the user's own pattern is validated
// first, so errors still quote what they wrote.
/// the first escape in a pattern that names half of a surrogate pair
/// (`\uD83D`) [D:regex-surrogate-escapes]: it is no character, and a
/// match of it would hand out a string no text holds
let regexSurrogateEscape (pat: string) : string option =
    let mutable i = 0
    let mutable found = None

    while found.IsNone && i < pat.Length do
        if pat[i] = '\\' && i + 1 < pat.Length then
            let hex =
                if pat[i + 1] = 'u' && i + 6 <= pat.Length then
                    pat.Substring(i + 2, 4)
                else
                    ""

            match System.Int32.TryParse(hex, System.Globalization.NumberStyles.AllowHexSpecifier, null) with
            | true, code when hex.Length = 4 && hex |> Seq.forall System.Uri.IsHexDigit ->
                if code >= 0xD800 && code <= 0xDFFF then
                    found <- Some(pat.Substring(i, 6))

                i <- i + 6
            | _ -> i <- i + 2
        else
            i <- i + 1

    found

/// whether free-spacing (the `x` option) is on where the pattern ends
/// [D:regex-surrogate-escapes], read from the pattern's own groups: an
/// option set inside a group ends with it, and one written in a class,
/// after a backslash or in a comment is text
let regexFreeSpacingAtEnd (pat: string) : bool =
    let outer = System.Collections.Generic.Stack<bool>()
    let mutable on = false
    let mutable i = 0

    // the index just past the class opened at pat[i] = '['
    let pastClass (start: int) =
        let mutable j = start + 1
        let mutable depth = 1

        if j < pat.Length && pat[j] = '^' then
            j <- j + 1

        if j < pat.Length && pat[j] = ']' then
            j <- j + 1

        while depth > 0 && j < pat.Length do
            (match pat[j] with
             | '\\' -> j <- j + 1
             | '[' when pat[j - 1] = '-' -> depth <- depth + 1
             | ']' -> depth <- depth - 1
             | _ -> ())

            j <- j + 1

        j

    while i < pat.Length do
        match pat[i] with
        | '\\' -> i <- i + 2
        | '[' -> i <- pastClass i
        | '#' when on ->
            i <-
                match pat.IndexOf('\n', i) with
                | -1 -> pat.Length
                | k -> k + 1
        | '(' when i + 2 < pat.Length && pat[i + 1] = '?' && pat[i + 2] = '#' ->
            i <-
                match pat.IndexOf(')', i) with
                | -1 -> pat.Length
                | k -> k + 1
        | '(' when i + 1 < pat.Length && pat[i + 1] = '?' ->
            // the option letters, those after a '-' switched off
            let mutable j = i + 2
            let mutable off = false
            let mutable set = on

            while j < pat.Length && "imnsx-".Contains pat[j] do
                if pat[j] = '-' then
                    off <- true
                elif pat[j] = 'x' then
                    set <- not off

                j <- j + 1

            if j < pat.Length && pat[j] = ')' && j > i + 2 then
                // for the rest of the group it stands in
                on <- set
                i <- j + 1
            elif j < pat.Length && pat[j] = ':' then
                outer.Push on
                on <- set
                i <- j + 1
            else
                outer.Push on
                i <- i + 2
        | '(' ->
            outer.Push on
            i <- i + 1
        | ')' ->
            if outer.Count > 0 then
                on <- outer.Pop()

            i <- i + 1
        | _ -> i <- i + 1

    on

let regexCodePoints (pat: string) : string =
    let pair = @"[\uD800-\uDBFF][\uDC00-\uDFFF]"
    let notSurrogate = @"(?![\uD800-\uDFFF])"

    let takesSurrogate (atom: string) =
        try
            // built, not written: a lone surrogate in a literal is compiled
            // as U+FFFD, and an atom matching that would read as taking pairs
            System.Text.RegularExpressions.Regex(atom).IsMatch(System.String(char 0xD83D, 1))
        with _ ->
            false

    let isPairAt (s: string) (i: int) =
        i + 1 < s.Length
        && System.Char.IsHighSurrogate s[i]
        && System.Char.IsLowSurrogate s[i + 1]

    // the index just past the class opened at s[i] = '[', if it closes
    let rec classEnd (s: string) (i: int) : int option =
        let mutable j = i + 1

        if j < s.Length && s[j] = '^' then
            j <- j + 1

        if j < s.Length && s[j] = ']' then
            j <- j + 1

        let mutable result = None
        let mutable fin = false

        while not fin && j < s.Length do
            match s[j] with
            | '\\' when j + 2 < s.Length && (s[j + 1] = 'p' || s[j + 1] = 'P') && s[j + 2] = '{' ->
                match s.IndexOf('}', j + 3) with
                | -1 -> fin <- true
                | k -> j <- k + 1
            | '\\' -> j <- j + 2
            | '[' when s[j - 1] = '-' ->
                // a subtraction's nested class
                match classEnd s j with
                | Some k -> j <- k
                | None -> fin <- true
            | ']' ->
                result <- Some(j + 1)
                fin <- true
            | _ -> j <- j + 1

        result

    let wrapAtom (atom: string) =
        if takesSurrogate atom then
            $"(?:{pair}|{notSurrogate}{atom})"
        else
            atom

    // the surrogate-pair alternatives matching every code point of an
    // astral range, as UTF-16 sees it
    let astralRange (lo: int) (hi: int) : string list =
        let hs (cp: int) = 0xD800 + ((cp - 0x10000) >>> 10)
        let ls (cp: int) = 0xDC00 + ((cp - 0x10000) &&& 0x3FF)
        let u (c: int) = "\\u" + c.ToString "X4"

        let span (a: int) (b: int) = if a = b then u a else $"[{u a}-{u b}]"

        let ha, la, hb, lb = hs lo, ls lo, hs hi, ls hi

        if ha = hb then
            [ u ha + span la lb ]
        else
            [
                yield u ha + span la 0xDFFF

                if ha + 1 <= hb - 1 then
                    yield span (ha + 1) (hb - 1) + span 0xDC00 0xDFFF

                yield u hb + span 0xDC00 lb
            ]

    let rec wrapClass (cls: string) =
        let neg = cls.Length > 2 && cls[1] = '^'

        let body =
            cls.Substring((if neg then 2 else 1), cls.Length - (if neg then 3 else 2))

        // a subtraction `[base-[sub]]`: the base, where the nested class
        // does not match
        let subAt =
            let mutable at = -1
            let mutable k = 0

            while at < 0 && k < body.Length do
                if body[k] = '\\' then
                    k <- k + 2
                elif
                    body[k] = '-'
                    && k > 0
                    && k + 1 < body.Length
                    && body[k + 1] = '['
                    && body.EndsWith "]"
                then
                    at <- k
                else
                    k <- k + 1

            at

        if
            subAt > 0
            && (takesSurrogate cls || (body |> Seq.exists System.Char.IsSurrogate))
        then
            let baseCls = (if neg then "[^" else "[") + body.Substring(0, subAt) + "]"
            let sub = body.Substring(subAt + 1)
            $"(?:(?!{wrapClass sub}){wrapClass baseCls})"
        else

            let astral = ResizeArray<string>()
            let rest = System.Text.StringBuilder()
            let escapes = System.Text.StringBuilder()
            let mutable k = 0

            // a member at `i`: (its code point, its length), None for an escape
            let memberAt (i: int) : (int * int) option =
                let hex (at: int) (n: int) =
                    if
                        at + n <= body.Length
                        && body.Substring(at, n) |> Seq.forall System.Uri.IsHexDigit
                    then
                        Some(System.Convert.ToInt32(body.Substring(at, n), 16), n + 2)
                    else
                        None

                if i >= body.Length then
                    None
                elif body[i] = '\\' && i + 1 < body.Length && body[i + 1] = 'u' then
                    hex (i + 2) 4
                elif body[i] = '\\' && i + 1 < body.Length && body[i + 1] = 'x' then
                    hex (i + 2) 2
                elif body[i] = '\\' then
                    None
                elif isPairAt body i then
                    Some(System.Char.ConvertToUtf32(body[i], body[i + 1]), 2)
                else
                    Some(int body[i], 1)

            let bmp (c: int) = "\\u" + c.ToString "X4"

            while k < body.Length do
                // a range with an astral end: its BMP part joins the BMP
                // class (surrogates left out), the rest is pair alternatives
                let range =
                    match memberAt k with
                    | Some(lo, n) when k + n + 1 < body.Length && body[k + n] = '-' ->
                        (match memberAt (k + n + 1) with
                         | Some(hi, m) when hi > 0xFFFF || lo > 0xFFFF -> Some(lo, hi, n + 1 + m)
                         | _ -> None)
                    | _ -> None

                match range with
                | Some(lo, hi, len) ->
                    if lo > hi then
                        failwith "[x-y] range in reverse order"

                    if lo <= 0xD7FF then
                        rest.Append(bmp lo).Append('-').Append(bmp (min hi 0xD7FF)) |> ignore

                    if lo <= 0xFFFF && hi >= 0xE000 then
                        rest.Append(bmp (max lo 0xE000)).Append('-').Append(bmp (min hi 0xFFFF))
                        |> ignore

                    if hi >= 0x10000 then
                        astral.AddRange(astralRange (max lo 0x10000) hi)

                    k <- k + len
                | None ->
                    if body[k] = '\\' && k + 1 < body.Length then
                        // an escape, `\p{…}` whole: the only members that can stand
                        // for astral code points without naming one
                        let n =
                            if
                                (body[k + 1] = 'p' || body[k + 1] = 'P')
                                && k + 2 < body.Length
                                && body[k + 2] = '{'
                            then
                                match body.IndexOf('}', k + 3) with
                                | -1 -> 2
                                | e -> e + 1 - k
                            else
                                2

                        rest.Append(body, k, n) |> ignore

                        // a shorthand class or a category; any other escape names
                        // one BMP character
                        if "sSdDwWpP".Contains body[k + 1] then
                            escapes.Append(body, k, n) |> ignore

                        k <- k + n
                    elif isPairAt body k then
                        astral.Add(body.Substring(k, 2))
                        k <- k + 2
                    else
                        rest.Append body[k] |> ignore
                        k <- k + 1

            let rest = rest.ToString()

            // which astral code points the class takes is a question for its
            // astral members and its escapes (`\S`, `\P{L}`), never for a BMP
            // range that happens to span the surrogate block: `[0-\uFFFD]`
            // holds no emoji, `[^0-\uFFFD]` holds them all
            let escapes = escapes.ToString()

            let escapesTake =
                if neg then
                    escapes = "" || takesSurrogate $"[^{escapes}]"
                else
                    escapes <> "" && takesSurrogate $"[{escapes}]"

            if not neg && astral.Count = 0 && not escapesTake && not (takesSurrogate cls) then
                cls
            else
                let lits = System.String.Join("|", astral)
                let bmp = if neg then $"[^{rest}]" else $"[{rest}]"

                let alts = [
                    if neg then
                        if escapesTake then
                            yield (if astral.Count = 0 then pair else $"(?!{lits}){pair}")
                    else
                        if astral.Count > 0 then
                            yield lits

                        if escapesTake then
                            yield pair
                    if rest = "" then
                        if neg then
                            yield $"{notSurrogate}[\\s\\S]"
                    else
                        yield $"{notSurrogate}{bmp}"
                ]

                "(?:" + System.String.Join("|", alts) + ")"

    let sb = System.Text.StringBuilder()
    let mutable i = 0

    while i < pat.Length do
        let c = pat[i]

        if c = '\\' && i + 1 < pat.Length then
            let e = pat[i + 1]
            let close = if i + 2 < pat.Length then pat.IndexOf('}', i + 2) else -1

            if (e = 'p' || e = 'P') && i + 2 < pat.Length && pat[i + 2] = '{' && close > 0 then
                sb.Append(wrapAtom (pat.Substring(i, close + 1 - i))) |> ignore
                i <- close + 1
            elif e = 'S' || e = 'W' || e = 'D' then
                sb.Append(wrapAtom (pat.Substring(i, 2))) |> ignore
                i <- i + 2
            else
                sb.Append(pat, i, 2) |> ignore
                i <- i + 2
        elif c = '(' && i + 2 < pat.Length && pat[i + 1] = '?' && pat[i + 2] = '#' then
            let k = pat.IndexOf(')', i)
            let k = if k < 0 then pat.Length - 1 else k
            sb.Append(pat, i, k + 1 - i) |> ignore
            i <- k + 1
        elif c = '[' then
            match classEnd pat i with
            | Some k ->
                sb.Append(wrapClass (pat.Substring(i, k - i))) |> ignore
                i <- k
            | None ->
                sb.Append(pat, i, pat.Length - i) |> ignore
                i <- pat.Length
        elif c = '.' then
            sb.Append(wrapAtom ".") |> ignore
            i <- i + 1
        elif isPairAt pat i then
            sb.Append("(?:").Append(pat, i, 2).Append(")") |> ignore
            i <- i + 2
        else
            sb.Append c |> ignore
            i <- i + 1

    let body = sb.ToString()

    // no match starts between the halves of a pair. Where the pattern
    // ends in free-spacing a comment could take the closing paren with
    // it, so a line end goes first: it ends the comment, and is white
    // space there [D:regex-surrogate-escapes]
    @"(?!(?<=[\uD800-\uDBFF])[\uDC00-\uDFFF])(?:"
    + body
    + (if regexFreeSpacingAtEnd pat then "\n)" else ")")

/// .NET's string ceiling in chars: a result past it is refused in
/// weir's words [D:int-narrowing], never the runtime's exception text
let maxStrLen = 0x3FFFFFDFL

let strTooLarge (who: string) (chars: int64) : string =
    $"{who}: a {chars}-char result is too large (at most {maxStrLen})"

/// a builder whose result length is not known up front: the ceiling (or
/// a failed allocation) surfaces as the same refusal, sized when known
let guardStrBuild (who: string) (f: unit -> 'a) : 'a =
    try
        f ()
    with
    | :? System.OutOfMemoryException
    | :? System.ArgumentOutOfRangeException ->
        failwith $"{who}: the result is too large for a string (at most {maxStrLen} chars)"

let excerpt (s: string) : string =
    let n = CodePoints.length s

    if n <= excerptHead then
        quoteData s
    else
        $"{quoteData (CodePoints.head s excerptHead)}… ({n} chars)"

type Ty =
    | TInt
    // finite-only floats [D:floats]: NaN/Infinity are unrepresentable —
    // checked arithmetic raises, every boundary parse rejects them
    | TFloat
    | TStr
    | TBool
    | TUnit
    // bytes as a type [D:size]: an integer count of bytes (int64 —
    // ~8 EiB ceiling); decimals exist only in parse and render,
    // following the Duration pattern
    | TSize
    // the non-text value [D:bytes]: an in-memory byte array, opt-in at
    // both ends (readBytes/toUtf8 in, writeBytes/fromUtf8 out); the
    // capture law's scoping applies (bounded, in-memory — unbounded
    // data streams to a sink instead)
    | TBytes
    // time as a type [D:duration]: an integer count of milliseconds;
    // decimals exist only in parsing and rendering — how the no-floats
    // law accommodates time
    | TDur
    // a point on the UTC timeline [D:instant]: integer ms since the
    // Unix epoch — instants only (no local zones, no calendar
    // arithmetic; t + 1d is exactly 24h, never next-day-same-wall-time)
    | TInstant
    // a 128-bit identifier [D:uuid]: its own type, not a string alias —
    // ordered by its big-endian bytes, which is also the order of its
    // canonical text
    | TUuid
    // a marker the renderers respect [D:secret]: a plain string the
    // rendering machinery refuses to print — show is ***, interpolation
    // and the wire boundaries refuse; Secret.reveal is the one exit.
    // Not storage and not memory protection (the in-memory value is a
    // plain string) — flow control at the boundaries weir owns
    | TSecret
    | TFun of domain: Ty * codomain: Ty
    // one constructor for both sequence types [D:list-type]: the kind
    // is `TData` (a list: materialized), `TLazy` (a seq that may be
    // lazy) or a variable, so `list<'a>` is `seq<'a>` with its kind
    // known and a function over sequences can keep whichever it is given
    | TSeqK of element: Ty * kind: Ty
    // the two kind constants — they appear in a TSeqK's kind slot only
    | TData
    | TLazy
    | TTuple of elements: Ty list // arity 2+ [D:tuples-reversal]
    | TNamed of name: string * args: Ty list
    | TVar of name: string
    | TRowVar of name: string * fields: (string * Ty) list

// a kind variable's name [D:list-type]: "d!" is born data (a literal,
// a `Seq.toList`) and reads as a list until it meets a lazy sequence;
// "k!" is a parameter's, the caller's to decide; "k!s" is one the
// binding itself wrote `seq<T>`, which no use inside it may take for a
// list
let isKindVar (v: string) : bool = v.StartsWith "k!" || v.StartsWith "d!"

/// the kind a binding's own `seq<T>` was written with: it takes either
/// kind from a caller, and is never a list inside the binding
let isWrittenSeq (v: string) : bool = v.StartsWith "k!s"

/// of two kind variables unified, the one whose name says more stays
let kindRank (v: string) : int =
    if isWrittenSeq v then 2
    elif v.StartsWith "d!" then 1
    else 0

/// a row an update writes through [D:row-read-open]: its fields meet a
/// record's exactly. A row that only reads takes a record's list
/// wherever it read a seq, as a read of the record itself would
let isWrittenRow (r: string) : bool = r.StartsWith "w!"

let isDataKind (k: Ty) : bool =
    match k with
    | TData -> true
    | TVar v -> v.StartsWith "d!"
    | _ -> false

/// every existing `TSeq t` pattern reads a sequence of any kind
let (|TSeq|_|) (t: Ty) : Ty option =
    match t with
    | TSeqK(e, _) -> Some e
    | _ -> None

/// every existing `TSeq t` construction is a lazy sequence
let TSeq (element: Ty) : Ty = TSeqK(element, TLazy)

/// the kind variables a type takes in (negative positions): one of
/// those is the caller's to decide, so it never reads as a list
let negativeKindVars (ty: Ty) : Set<string> =
    let rec go (pos: bool) (acc: Set<string>) (t: Ty) : Set<string> =
        match t with
        | TFun(a, b) -> go pos (go (not pos) acc a) b
        | TSeqK(e, TVar v) when not pos -> go pos (Set.add v acc) e
        | TSeqK(e, _) -> go pos acc e
        | TTuple ts
        | TNamed(_, ts) -> ts |> List.fold (go pos) acc
        | _ -> acc

    go true Set.empty ty

/// structural equality on a sequence type would compare kinds too
let isSeqOf (element: Ty) (ty: Ty) : bool =
    match ty with
    | TSeqK(e, _) -> e = element
    | _ -> false

/// a builtin's parameters take a sequence of any kind: each lazy one in
/// a negative position gets its own kind variable; results stay as written
let kindOpenParams (ty: Ty) : Ty =
    let mutable n = 0

    let rec go (pos: bool) (t: Ty) : Ty =
        match t with
        | TFun(a, b) -> TFun(go (not pos) a, go pos b)
        | TSeqK(e, TLazy) when not pos ->
            n <- n + 1
            TSeqK(go pos e, TVar $"k!p{n}")
        | TSeqK(e, k) -> TSeqK(go pos e, k)
        | TTuple ts -> TTuple(List.map (go pos) ts)
        | TNamed(nm, args) -> TNamed(nm, List.map (go pos) args)
        | t -> t

    go true ty

/// the type grammar's scalar names [D:type-name-complete]: both parsers
/// read this table, and completion offers its names
let scalarTypes: Map<string, Ty> =
    Map.ofList [
        "string", TStr
        "bool", TBool
        "unit", TUnit
        "float", TFloat
        "Duration", TDur
        "Instant", TInstant
        "Uuid", TUuid
        "Size", TSize
        "Bytes", TBytes
        "Secret", TSecret
    ]

/// every built-in name a type position takes: the scalars, `int` and
/// `seq<…>` (their own grammar arms), and `Map<…>` (a named type)
let builtinTypeNames: string list =
    [ "int"; "seq"; "list"; "Map" ] @ (Map.keys scalarTypes |> List.ofSeq)

/// the most arrows one function type takes [D:arrow-chain-bound]
let maxTypeArrows = 256

let formatTy (ty: Ty) : string =
    let sb = System.Text.StringBuilder()
    let add (s: string) = sb.Append s |> ignore
    // a kind reads as its sequence's name [D:list-type]: `list` when it
    // is data and no caller supplies it
    let takenIn = negativeKindVars ty

    let reads (kind: Ty) =
        match kind with
        | TVar v when takenIn.Contains v -> "seq<"
        | k when isDataKind k -> "list<"
        | _ -> "seq<"

    let rec go (ty: Ty) : unit =
        match ty with
        | TDur -> add "Duration"
        | TInstant -> add "Instant"
        | TUuid -> add "Uuid"
        | TSize -> add "Size"
        | TBytes -> add "Bytes"
        | TSecret -> add "Secret"
        | TVar v ->
            add "'"
            add v
        | TRowVar(_, []) -> add "{ .. }"
        | TRowVar(_, fields) ->
            add "{ "

            for f, t in fields do
                add f
                add ": "
                go t
                add "; "

            add ".. }"
        | TInt -> add "int"
        | TFloat -> add "float"
        | TStr -> add "string"
        | TBool -> add "bool"
        | TUnit -> add "unit"
        // a kind is read through its sequence, never alone
        | TData
        | TLazy -> ()
        | TFun(domain, codomain) ->
            (match domain with
             | TFun _ ->
                 add "("
                 go domain
                 add ")"
             | _ -> go domain)

            add " -> "
            go codomain
        | TSeqK(element, kind) ->
            add (reads kind)
            go element
            add ">"
        | TTuple elements ->
            elements
            |> List.iteri (fun i t ->
                if i > 0 then
                    add " * "

                match t with
                | TFun _
                | TTuple _ ->
                    add "("
                    go t
                    add ")"
                | _ -> go t)
        | TNamed(name, []) -> add name
        | TNamed(name, args) ->
            add name
            add "<"

            args
            |> List.iteri (fun i t ->
                if i > 0 then
                    add ", "

                go t)

            add ">"

    go ty
    sb.ToString()

/// an anonymous record holds data [D:list-type]: a sequence in its shape
/// is a list, whichever word wrote it — so one shape is one type, and
/// `{| xs: seq<int> |}` names the type `{| xs: list<int> |}` does. A
/// declared generic's argument is that type's business and stays as
/// written
let rec anonFieldTy (t: Ty) : Ty =
    match t with
    | TSeqK(e, _) -> TSeqK(anonFieldTy e, TData)
    | TTuple ts -> TTuple(List.map anonFieldTy ts)
    | TNamed(("Option" | "Result" | "Map") as n, args) -> TNamed(n, List.map anonFieldTy args)
    | t -> t

let anonFields (fields: (string * Ty) list) : (string * Ty) list =
    fields |> List.map (fun (n, t) -> n, anonFieldTy t)

/// An anonymous record's canonical name [D:anon-records]: fields
/// sorted by name, rendered as the type's own spelling. The name is
/// also the display form, so formatTy and type errors render it with
/// no extra arm; the leading '{' keeps it un-typeable (no collision
/// with declared names, excluded from suggestion pools by isUserName);
/// two same-shape anonymous types get the same name and so unify. A
/// declared record with the same shape stays a different type — the
/// nominal law is untouched.
let anonRecordName (fields: (string * Ty) list) : string =
    let body =
        fields
        |> List.sortBy fst
        |> List.map (fun (n, t) -> $"{n}: {formatTy (anonFieldTy t)}")
        |> String.concat "; "

    "{| " + body + " |}"

// Nested anonymous shapes [D:anon-nesting]: tySyn admits the form
// anywhere a type is written (reversing the earlier one-level rule for
// REPL shape exploration), and each nested shape it parses lands here.
// The registration seams (withAnonDefs, checkDecl) drain it into the
// env, so every existing TNamed lookup resolves the inner defs with no
// new resolution points. Backtracked parses may leave entries behind;
// registering an unreachable hidden name is benign, so the drain needs
// no parse-success bookkeeping. ThreadLocal because parsing is
// per-thread; workers never share an accumulator.
let pendingAnonDefs: System.Threading.ThreadLocal<ResizeArray<string * (string * Ty) list>> =
    new System.Threading.ThreadLocal<_>(fun () -> ResizeArray())

let pushAnonDef (name: string) (fields: (string * Ty) list) : unit =
    pendingAnonDefs.Value.Add(name, anonFields fields)

let drainAnonDefs () : (string * (string * Ty) list) list =
    let xs = List.ofSeq pendingAnonDefs.Value
    pendingAnonDefs.Value.Clear()
    xs

/// Per-part styling for the annotated signature [D:help-tint]: the tty
/// help render tints name/types/punctuation structurally at composition;
/// plain (id everywhere) is the hover and piped spelling. One
/// composition — never a second signature formatter.
type SigStyle = {
    Name: string -> string
    Ty: string -> string
    Punct: string -> string
    // an already-supplied parameter of a partial application
    // [D:partial-echo]
    Bound: string -> string
}

let plainSigStyle: SigStyle = {
    Name = id
    Ty = id
    Punct = id
    Bound = id
}

/// The annotated declaration form for hover [D:annotated-signature]:
/// `name (p1: t1) (p2: t2) : result`, decomposing `ty` by the given
/// parameter names (the arrow tail beyond the named params is the
/// result). Valid F# declaration syntax — claims nothing false. Zero
/// names -> `name : ty`, no empty parens. The plain arrow `formatTy`
/// stays the fallback (unnamed values) and the truth for type errors.
/// `applied` leading parameters are already supplied [D:partial-echo]:
/// they render as bare names, the rest as the usual `(p: t)` groups.
let private signatureParts
    (st: SigStyle)
    (applied: int)
    (name: string)
    (paramNames: string list)
    (ty: Ty)
    : string * (string * int * int) list =
    // presentation guards [D:sig-render]: the internal sentinel
    // quantifier ('__print) renders as plain 'a — the accepted set is
    // described in the member's prose, and a double-underscore name is
    // not a type a user can write; a unit param renders as bare `()` —
    // the declaration form (`let cleanup () =`), never an annotated
    // binder
    let rec sanitize t =
        match t with
        | TVar v when v.StartsWith "__" -> TVar "a"
        | TFun(a, b) -> TFun(sanitize a, sanitize b)
        | TSeqK(t, k) -> TSeqK(sanitize t, k)
        | TTuple ts -> TTuple(List.map sanitize ts)
        | TNamed(n, args) -> TNamed(n, List.map sanitize args)
        | TRowVar(r, fields) -> TRowVar(r, fields |> List.map (fun (fn, ft) -> fn, sanitize ft))
        | t -> t

    let ty = sanitize ty

    let rec split names t =
        match names, t with
        | n :: rest, TFun(dom, cod) ->
            let ps, result = split rest cod
            (n, dom) :: ps, result
        | _ -> [], t

    match split paramNames ty with
    | [], _ -> st.Name name + st.Punct " : " + st.Ty(formatTy ty), []
    | ps, result ->
        let sb = System.Text.StringBuilder(st.Name name)

        let parts =
            ps
            |> List.mapi (fun i (n, t) ->
                sb.Append " " |> ignore
                let start = sb.Length

                (match t with
                 | _ when i < applied -> sb.Append(st.Bound n)
                 | TUnit -> sb.Append(st.Punct "()")
                 | _ -> sb.Append(st.Punct "(" + n + st.Punct ": " + st.Ty(formatTy t) + st.Punct ")"))
                |> ignore

                n, start, sb.Length)

        sb.Append(st.Punct " : " + st.Ty(formatTy result)).ToString(), parts

let formatSignatureWith (st: SigStyle) (name: string) (paramNames: string list) (ty: Ty) : string =
    fst (signatureParts st 0 name paramNames ty)

/// the signature of a partial application [D:partial-echo] — the one
/// composition, with the first `applied` parameters already supplied
let formatPartialSignatureWith
    (st: SigStyle)
    (applied: int)
    (name: string)
    (paramNames: string list)
    (ty: Ty)
    : string =
    fst (signatureParts st applied name paramNames ty)

/// what a partial application has and lacks, in words [D:partial-echo]:
/// `bound` in application order, `missing` as the caller spells them;
/// `lastPiped` says the last bound parameter arrived through `|>`
let partialClauses (bound: string list) (missing: string list) (lastPiped: bool) : string =
    let named, piped =
        match List.rev bound with
        | last :: earlier when lastPiped -> List.rev earlier, Some last
        | _ -> bound, None

    [
        match named with
        | [] -> ()
        | [ one ] -> $"{one} is bound"
        | many -> (String.concat ", " many) + " are bound"
        match piped with
        | Some p -> $"the piped value is {p}"
        | None -> ()
        "still needs " + String.concat ", " missing
    ]
    |> String.concat "; "

let formatSignature (name: string) (paramNames: string list) (ty: Ty) : string =
    formatSignatureWith plainSigStyle name paramNames ty

/// the plain signature with each named `(p: t)` group's [start, end)
/// offsets in it [D:signature-help] — the one composition, so the
/// offsets cannot drift from the text
let formatSignatureParts (name: string) (paramNames: string list) (ty: Ty) : string * (string * int * int) list =
    signatureParts plainSigStyle 0 name paramNames ty

/// Echo var normalization [D:repl-fn-echo]: the checker's fresh names
/// ('a1, 'a2, 'b3…) rename to 'a, 'b, … in first-appearance order.
/// Display only, for the echo's `: ty` metadata, shared by exactly two
/// consumers: the REPL echo meta lines and the `-e` last-statement echo
/// (formatEchoTy below is their one spelling). Type errors, hover, and
/// `#help` signatures keep their own formatting untouched — errors name
/// the checker's internal vars, #help renders canonical schemes already.
/// Row-var names never render (formatTy shows `{ fields; .. }`), so only
/// TVar names rename; nested row fields recurse.
let normalizeEchoVars (ty: Ty) : Ty =
    let mapping = System.Collections.Generic.Dictionary<string, string>()

    let renameVar (v: string) : string =
        match mapping.TryGetValue v with
        | true, r -> r
        | _ ->
            let i = mapping.Count

            let r =
                if i < 26 then
                    string (char (int 'a' + i))
                else
                    // beyond 'z (never seen in practice): 'a1, 'b1, …
                    $"{char (int 'a' + i % 26)}{i / 26}"

            mapping[v] <- r
            r

    let rec go (t: Ty) : Ty =
        match t with
        | TVar v -> TVar(renameVar v)
        | TFun(a, b) ->
            // domain first — left-to-right first appearance
            let a' = go a
            TFun(a', go b)
        | TSeqK(e, k) -> TSeqK(go e, k)
        | TTuple ts -> TTuple(List.map go ts)
        | TNamed(n, args) -> TNamed(n, List.map go args)
        | TRowVar(r, fields) -> TRowVar(r, fields |> List.map (fun (f, ft) -> f, go ft))
        | t -> t

    go ty

/// The diagnostics' var spelling [D:user-language-messages]: a checker
/// fresh name ('a12, 'r3, '__hole2) never reaches a message — each renames
/// to a single letter in first-appearance order, skipping letters the
/// message already uses (a signature's own 'a). Text-level, so every
/// message site (type errors, the statement layer's discard and
/// suggestion texts) shares the one pass; a quoted name ('a1') is a
/// binding, not a var, and stays.
let private freshVarRe =
    System.Text.RegularExpressions.Regex(@"'(?:__hole|[abcrs])\d+(?![A-Za-z0-9_'])")

let private letterVarRe =
    System.Text.RegularExpressions.Regex(@"'([a-z])(?![A-Za-z0-9_'])")

let normalizeDiagVars (msg: string) : string =
    let fresh = freshVarRe

    if not (fresh.IsMatch msg) then
        msg
    else
        let used =
            letterVarRe.Matches msg |> Seq.map (fun m -> m.Groups[1].Value[0]) |> Set.ofSeq

        let pool =
            [ 'a' .. 'z' ] |> List.filter (fun c -> not (used.Contains c)) |> Array.ofList

        let mapping = System.Collections.Generic.Dictionary<string, string>()

        fresh.Replace(
            msg,
            fun (m: System.Text.RegularExpressions.Match) ->
                match mapping.TryGetValue m.Value with
                | true, r -> r
                | _ ->
                    let i = mapping.Count

                    let r =
                        // every letter already spelled: keep the name
                        if pool.Length = 0 then m.Value
                        elif i < pool.Length then $"'{pool[i]}"
                        else $"'{pool[i % pool.Length]}{i / pool.Length}"

                    mapping[m.Value] <- r
                    r
        )

/// The one echo type spelling [D:repl-fn-echo] — normalizeEchoVars
/// composed with formatTy; every echo meta line renders through it
let formatEchoTy (ty: Ty) : string = formatTy (normalizeEchoVars ty)

let rec tyVars (ty: Ty) : Set<string> =
    match ty with
    | TVar v -> Set.singleton v
    | TRowVar(r, fields) -> fields |> List.fold (fun acc (_, t) -> acc + tyVars t) (Set.singleton r)
    | TFun(a, b) -> tyVars a + tyVars b
    | TSeqK(t, k) -> tyVars t + tyVars k
    | TTuple ts -> ts |> List.fold (fun acc t -> acc + tyVars t) Set.empty
    | TNamed(_, args) -> args |> List.fold (fun acc t -> acc + tyVars t) Set.empty
    | TInt
    | TFloat
    | TStr
    | TBool
    | TUnit
    | TDur
    | TInstant
    | TUuid
    | TSize
    | TBytes
    | TSecret
    | TData
    | TLazy -> Set.empty

// The closed class family [D:inferred-type-classes] — fully erased
// after checking: a constraint never reaches the value domain.
[<RequireQualifiedAccess>]
type Cls =
    | Eq
    | Show
    | Ord
    // "renders in an interpolation hole" [D:hole-generic]: Show minus a
    // Secret at the top (a nested one renders masked, as show does);
    // compiler-owned, never written
    | Render
    // "orders under the comparison operators" [D:uuid-unordered-generic]:
    // Ord minus Uuid (at the top and through Option) — the operator
    // refusal rides a generic's var to its instantiation; compiler-owned,
    // never written
    | Cmp

// Cs: constraints on quantified vars — `Eq a => a -> a -> bool` is
// { Forall = {a}; Cs = [a, {Eq}]; Ty = a -> a -> bool }.
type Scheme = {
    Forall: Set<string>
    Cs: Map<string, Set<Cls>>
    Ty: Ty
    // row-field provenance [D:row-provenance]: quantified row var ->
    // (field, physLine, physCol, len) of the access that demanded it
    // — translated to physical positions at generalization (spans die
    // at statement boundaries), rehydrated at instantiation, reported
    // by the row-vs-record discharge
    RowOrigins: Map<string, (string * int * int * int) list>
    // hole-default provenance (PLAN-dx-review D6): the physical
    // (line, col) of each bare interpolation hole whose var took the
    // string default at this statement's boundary — a later call-site
    // mismatch names the defaulting decision instead of blaming the
    // call
    HoleDefaults: (int * int) list
}

// whether a type mentions any variable — the var set is only built
// when it does (most builtin and finalized types are closed)
let rec hasTyVar (ty: Ty) : bool =
    match ty with
    | TVar _
    | TRowVar _ -> true
    | TFun(a, b) -> hasTyVar a || hasTyVar b
    | TSeqK(t, k) -> hasTyVar t || hasTyVar k
    | TTuple ts
    | TNamed(_, ts) -> ts |> List.exists hasTyVar
    | _ -> false

let tyVarsOf (ty: Ty) : Set<string> =
    if hasTyVar ty then tyVars ty else Set.empty

let generalize (ty: Ty) : Scheme = {
    Forall = tyVarsOf ty
    Cs = Map.empty
    Ty = ty
    RowOrigins = Map.empty
    HoleDefaults = []
}

// generalizeWith + row origins [D:row-provenance], filtered like Cs:
// only origins for quantified row vars ride into the scheme; hole
// defaults ride whole (they anchor prose, not vars)
let generalizeWithOrigins
    (cs: Map<string, Set<Cls>>)
    (origins: Map<string, (string * int * int * int) list>)
    (holeDefaults: (int * int) list)
    (ty: Ty)
    : Scheme =
    let fa = tyVarsOf ty

    {
        Forall = fa
        Cs = cs |> Map.filter (fun v _ -> fa.Contains v)
        Ty = ty
        RowOrigins = origins |> Map.filter (fun v _ -> fa.Contains v)
        HoleDefaults = holeDefaults
    }

// generalization with the checker's constraint residue: only
// constraints on vars actually quantified ride into the scheme
let generalizeWith (cs: Map<string, Set<Cls>>) (ty: Ty) : Scheme =
    generalizeWithOrigins cs Map.empty [] ty

let mono (ty: Ty) : Scheme = {
    Forall = Set.empty
    Cs = Map.empty
    Ty = ty
    RowOrigins = Map.empty
    HoleDefaults = []
}

// attribute arguments [D:attributes]: literal-only, the splice family
type AttrArg =
    | AStr of string
    | AInt of int64
    | ABool of bool
    // a duration literal (30s, 250ms) — stored as ms [D:duration]
    | ADur of int64
    | AFloat of float
    // a size literal (10MiB) — stored as bytes [D:size]
    | ASize of int64

type RecordDef = {
    Name: string
    Params: string list
    Fields: (string * Ty) list
    // check-time data, fully erased [D:attributes] — never reaches
    // eval, Value, show, json, or equatability
    Attrs: Map<string, (string * AttrArg option) list>
    // the `[<Ord n>]` fields by ascending n [D:derived-ord]: the
    // record's ordering key, empty when nothing is numbered; the
    // unnumbered fields take no part. Check-time data like Attrs
    OrdKey: string list
    // field -> the `///` doc's first line, the derived --help text
    // [D:doc-help]. `--help` reads this instead of the retired
    // [<Doc>] attribute; hover still reads the full doc out-of-band.
    // Same check-time-erased nature as Attrs. The key "" holds the
    // type's own doc, its first paragraph [D:help-case-docs].
    Docs: Map<string, string>
}

let private attrPick (def: RecordDef) (field: string) (pick: string * AttrArg option -> 'a option) : 'a option =
    Map.tryFind field def.Attrs |> Option.bind (List.tryPick pick)

/// The wire-key attribute's single reader [D:wire-keys]: a field
/// carrying [<Wire "…">] uses that string as its adapter key
/// (json/jsonl/yaml — and csv when it lands); everywhere else the
/// attribute is inert (Args/Env derive from the field name, documented
/// verbatim)
let wireName (def: RecordDef) (field: string) : string =
    attrPick def field (fun (n, a) ->
        match n, a with
        | "Wire", Some(AStr s) -> Some s
        | _ -> None)
    |> Option.defaultValue field

/// The declared value encodings [D:wire-codecs]: a closed set, one field
/// attribute each, read by the json/yaml boundaries only — never by show
/// or ==. Which type a codec fits is the wire table's answer (Check).
type Codec =
    | Iso8601
    | EpochMillis
    | EpochSeconds
    | Millis
    | Seconds
    | ByteCount

let codecName (c: Codec) : string =
    match c with
    | Iso8601 -> "Iso8601"
    | EpochMillis -> "EpochMillis"
    | EpochSeconds -> "EpochSeconds"
    | Millis -> "Millis"
    | Seconds -> "Seconds"
    | ByteCount -> "ByteCount"

/// every codec, for the attribute registry
let allCodecs = [ Iso8601; EpochMillis; EpochSeconds; Millis; Seconds; ByteCount ]

let codecOfName (name: string) : Codec option =
    allCodecs |> List.tryFind (fun c -> codecName c = name)

/// The codec attribute's single reader [D:wire-codecs]: the field's
/// declared encoding, if any (fit was validated at the declaration)
let fieldCodec (def: RecordDef) (field: string) : Codec option =
    attrPick def field (fun (n, _) -> codecOfName n)

/// The XML attribute a field reads [D:from-xml]: Some name when the field
/// carries [<Attr>] (name defaults to the field) — else None (an element)
let xmlAttr (def: RecordDef) (field: string) : string option =
    attrPick def field (fun (n, a) ->
        match n, a with
        | "Attr", Some(AStr s) -> Some s
        | "Attr", None -> Some field
        | _ -> None)

/// The element name a seq< > field reads [D:from-xml]: the [<Elem "X">]
/// override, else the supplied fallback (the element type / field name)
let xmlElem (def: RecordDef) (field: string) (fallback: string) : string =
    attrPick def field (fun (n, a) ->
        match n, a with
        | "Elem", Some(AStr s) -> Some s
        | _ -> None)
    |> Option.defaultValue fallback

type UnionDef = {
    Name: string
    Params: string list
    Cases: (string * Ty option) list
    // the wire discriminator [D:wire-unions]: Some field-name when
    // the union is tagged — the key that admits it at the json/yaml
    // boundaries. CaseWires holds only the [<Wire>] overrides (a
    // case's tag value defaults to its name — caseWire resolves);
    // OtherCase names the [<Other>] fallback. All three inert when
    // Tag is None.
    Tag: string option
    CaseWires: Map<string, string>
    OtherCase: string option
    // a validated type [D:validated-types]: Some id when the union
    // declares `validate` — the id keys the runtime's derived
    // `create`, which every wire boundary runs (one per checked
    // declaration, so two imports' same-named types never share one)
    Validated: string option
    // the `[<Ord n>]` cases by ascending n [D:derived-ord]: the union
    // orders by this position, then payload; empty when none is
    // numbered (every case is numbered or none)
    OrdKey: string list
    // case -> the `///` doc's first line, a subcommand's --help text,
    // and "" -> the type's own doc [D:help-case-docs]; check-time-erased
    // like RecordDef.Docs
    Docs: Map<string, string>
}

/// the variable a validated type's derived `create` evaluates through
/// [D:validated-types]: the prefix plus the declaration's id — `|` makes
/// it unwritable, so no source name can collide with it
let createVarPrefix = "|create:"

/// a writer's union-table entry [D:wire-unions]: a tagged case writes
/// its tag field and value first (isOther marks the [<Other>]
/// fallback); a validated case drops the case and writes the payload
/// [D:validated-types] — its own case, so no tag spelling collides
type WireCase =
    | WireTagged of tagField: string * tagValue: string * isOther: bool
    | WireValidated

/// a flat boundary field's validated marks [D:validated-types]: the
/// `create` ids (outermost first, space-separated) and the type's name
/// — `|` keeps them out of the attribute registry's reach
let validatedAttr = "|valid"

let validatedNameAttr = "|validName"

/// a flat boundary field's `create` ids, outermost first
let fieldValidators (def: RecordDef) (field: string) : string list =
    attrPick def field (fun (n, a) ->
        match n, a with
        | n, Some(AStr ids) when n = validatedAttr -> Some(ids.Split(' ') |> List.ofArray)
        | _ -> None)
    |> Option.defaultValue []

/// a flat boundary field's validated type name, for `--help`
let fieldValidatedName (def: RecordDef) (field: string) : string option =
    attrPick def field (fun (n, a) ->
        match n, a with
        | n, Some(AStr t) when n = validatedNameAttr -> Some t
        | _ -> None)

/// A tagged case's tag value — the [<Wire>] override or the case name
let caseWire (def: UnionDef) (case: string) : string =
    Map.tryFind case def.CaseWires |> Option.defaultValue case

type TypeDef =
    | Record of RecordDef
    | Union of UnionDef

// The non-closed schemes of one value map [D:env-open-index] — valid only
// while `For` is the env's own Values instance
type OpenIndex = {
    For: Map<string, Scheme>
    Open: Map<string, Scheme>
}

[<NoEquality; NoComparison>]
type TypeEnv = {
    Values: Map<string, Scheme>
    // generalization walks only these [D:env-open-index]; an env whose
    // Values moved without bindValue has a stale index and is rescanned
    OpenIndex: OpenIndex option
    // purity of earlier top-level bindings [D:pure-stage1]: written by
    // the checked-statement pipeline's post-check layer (the classifier
    // lives after Builtins, so Check.fs itself never computes it),
    // carried here so every consumer that threads the env — scripts,
    // modules, the REPL — gets `pure` transitivity for free
    PureBindings: Map<string, bool>
    // earlier top-level FUNCTIONS whose body reaches a plan refusal
    // (a command, a Proc member, Plan.apply) -> that refusal's
    // message, so a call inside `plan` refuses through the helper as
    // `pure` does through PureBindings [D:plan-helper-refusal]
    PlanRefused: Map<string, string>
    // earlier top-level FUNCTIONS whose body reaches `cmd | exec`, so
    // a call inside a resource scope, always block or fan-out arm
    // refuses through the helper [D:exec-scope-transitive]
    ExecHelpers: Set<string>
    Modules: Map<string, Map<string, Scheme>>
    Types: Map<string, TypeDef>
    // the record types the file passes to a typed boundary — type name
    // -> "Args.load"/"Env.load" — so an unbound field name can teach
    // loading it. Empty outside a file check/run.
    LoadTargets: Map<string, string>
    // imported modules [D:modules-v1]: alias -> each type that module
    // declares -> its key in `Types`. The key is the plain name while
    // no other import declares that name, else the qualified one
    // ("A.T") [D:qualified-type-names]; `A.T` resolves through here,
    // a bare name through `Types`. Empty for single-file.
    ModuleTypes: Map<string, Map<string, string>>
    // every imported type's identity [D:transitive-types]: its name in
    // this env -> "Module.Name@absPath" of the module that declared
    // it, so the same type reached twice is one type, and a type
    // reached only transitively can yield its plain name
    TypeOrigins: Map<string, string>
    // imported modules' private members [D:module-signatures]:
    // alias -> unsigned member name -> its inferred scheme. Never
    // resolvable — carried so the import-of-private error can teach
    // the migration (the signature to add, type included). Empty
    // for builtin modules and single-file runs.
    ModulePrivate: Map<string, Map<string, Scheme>>
    // the file's own declared types [D:pub-types]: name -> whether it
    // is `pub`
    OwnTypes: Map<string, bool>
    // imported modules' private types [D:pub-types]: alias -> a private
    // type's name, or a private union's case -> that type's name. Never
    // resolvable — carried so naming one can teach `pub type`
    ModulePrivateTypes: Map<string, Map<string, string>>
    // anonymous literal defs minted mid-statement [D:anon-literals]:
    // a literal's canonical name exists only after inference — too
    // late for the withAnonDefs pre-walk — so the check arm writes
    // it here; `{ env with … }` copies share the instance, making
    // the def visible to the rest of the statement (to json's
    // admitted walk, field access, pattern rows). The arm also
    // pushes to pendingAnonDefs, so the next statement's drain
    // persists it into Types proper. Replaced fresh per typecheck
    // entry — one run is one thread.
    AnonLitDefs: System.Collections.Generic.Dictionary<string, TypeDef>
}

let private schemeIsClosed (sch: Scheme) : bool =
    Set.isEmpty (tyVars sch.Ty - sch.Forall)

/// The env's non-closed schemes [D:env-open-index]: generalization needs
/// only the schemes with free vars, and scanning the whole env per let
/// made checking quadratic in the top-level binding count. Read from the
/// env's index when it is current, else by one scan.
// a removal that leaves a map without the key alone — Map.remove and
// Set.remove rebuild the search path even when nothing is removed
let mapDrop (k: string) (m: Map<string, 'v>) : Map<string, 'v> =
    if m.ContainsKey k then Map.remove k m else m

let setDrop (k: string) (s: Set<string>) : Set<string> =
    if s.Contains k then Set.remove k s else s

let openSchemes (env: TypeEnv) : Map<string, Scheme> =
    match env.OpenIndex with
    | Some ix when obj.ReferenceEquals(ix.For, env.Values) -> ix.Open
    | _ -> env.Values |> Map.filter (fun _ sch -> not (schemeIsClosed sch))

/// The env with a fresh, current index [D:env-open-index]
let indexed (env: TypeEnv) : TypeEnv =
    match env.OpenIndex with
    | Some ix when obj.ReferenceEquals(ix.For, env.Values) -> env
    | _ -> {
        env with
            OpenIndex =
                Some {
                    For = env.Values
                    Open = openSchemes env
                }
      }

/// Bind one value name, keeping the index current in O(log n)
/// [D:env-open-index]
let bindValue (name: string) (sch: Scheme) (env: TypeEnv) : TypeEnv =
    let values = Map.add name sch env.Values
    let opened = openSchemes env

    {
        env with
            Values = values
            OpenIndex =
                Some {
                    For = values
                    Open =
                        if schemeIsClosed sch then
                            mapDrop name opened
                        else
                            Map.add name sch opened
                }
    }

/// The single type-name lookup [D:anon-literals]: declared/registered
/// types first, then the mid-statement anonymous-literal table —
/// the table only ever holds '{'-canonical names, so the fallback
/// is inert for every user-spellable name
let typeDefFor (env: TypeEnv) (name: string) : TypeDef option =
    match Map.tryFind name env.Types with
    | Some d -> Some d
    | None ->
        match env.AnonLitDefs.TryGetValue name with
        | true, d -> Some d
        | _ -> None

#if WEIR_MONITOR
// the declared types the conformance monitor reads [D:type-monitor]: every
// def a check saw, by name — two modules' same-named types both stay
module MonitorDefs =
    let private defs =
        System.Collections.Concurrent.ConcurrentDictionary<string, TypeDef list>()

    let mutable private last: obj = null

    let private add (name: string) (d: TypeDef) : unit =
        defs.AddOrUpdate(name, [ d ], (fun _ ds -> if List.contains d ds then ds else d :: ds))
        |> ignore

    let note (env: TypeEnv) : unit =
        if not (obj.ReferenceEquals(env.Types, last)) then
            last <- env.Types

            for KeyValue(n, d) in env.Types do
                add n d

        for KeyValue(n, d) in env.AnonLitDefs do
            add n d

    let find (name: string) : TypeDef list =
        match defs.TryGetValue name with
        | true, ds -> ds
        | _ -> []
#endif

// a suggestion is at most two edits away, and the lengths alone put a
// floor under the distance: text far longer than a candidate is answered
// from the lengths, never by a matrix over it [D:regex-typed-groups]
/// Exact up to two edits; any farther pair gives three (or, when the
/// lengths alone say so, their difference). Only the cells within two of
/// the diagonal can hold a distance of two or less, so two rows over that
/// band are all it reads [D:hint-bounds]: a pair of long names costs
/// their length, where the whole matrix cost its square
let editDistance (a: string) (b: string) : int =
    let reach = 2
    let far = reach + 1

    if abs (a.Length - b.Length) > reach then
        abs (a.Length - b.Length)
    else
        let mutable prev = Array.create (b.Length + 2) far
        let mutable cur = Array.create (b.Length + 2) far

        for j in 0 .. min b.Length reach do
            prev[j] <- j

        let mutable alive = true
        let mutable i = 1

        while alive && i <= a.Length do
            let lo = max 1 (i - reach)
            let hi = min b.Length (i + reach)
            // the cell left of the band: the first column while it is in
            // reach, out of reach after
            cur[lo - 1] <- (if lo = 1 && i <= reach then i else far)
            let mutable best = cur[lo - 1]

            for j in lo..hi do
                let cost = if a[i - 1] = b[j - 1] then 0 else 1
                let v = min far (min (min (prev[j] + 1) (cur[j - 1] + 1)) (prev[j - 1] + cost))
                cur[j] <- v

                if v < best then
                    best <- v

            // the cell right of the band is out of reach for the next row
            cur[hi + 1] <- far

            if best > reach then
                alive <- false

            let t = prev
            prev <- cur
            cur <- t
            i <- i + 1

        if alive then min far prev[b.Length] else far

/// the did-you-mean work one analysis may spend [D:hint-bounds]. A
/// suggestion reads every candidate, and a file can raise one per line
/// over a pool that grows per line: the product is bounded here, in
/// candidates read. Past the budget an error keeps its message and
/// loses only the suggestion. Outside an analysis (one REPL line) there
/// is no budget to run out.
module HintBudget =
    let perAnalysis = 4_000_000

    let private unbounded = System.Int32.MaxValue

    let private left =
        new System.Threading.ThreadLocal<int ref>(fun () -> ref unbounded)

    /// run one analysis under a fresh budget
    let scope (f: unit -> 'a) : 'a =
        let prior = left.Value
        left.Value <- ref perAnalysis

        try
            f ()
        finally
            left.Value <- prior

    /// the budget this thread reads from
    let current () : int ref = left.Value

    /// spend `n` candidate reads; false once the analysis has none left
    let spend (n: int) : bool =
        let r = left.Value

        if r.Value = unbounded then
            true
        elif r.Value <= 0 then
            false
        else
            r.Value <- r.Value - n
            true

// the longest name a suggestion is looked up for [D:hint-bounds]
let private hintNameMax = 256

/// is a candidate `d` edits away a guess for `name`
/// [D:suggestion-keeps-name]: one edit, two in a name long enough to
/// survive them, or two that only swap its letters
let nearGuess (name: string) (candidate: string) (d: int) : bool =
    d <= 1
    || (d = 2
        && (name.Length >= 5
            || Seq.sort name |> Seq.toList = (Seq.sort candidate |> Seq.toList)))

let didYouMean (name: string) (candidates: seq<string>) : string =
    // a one-letter name is two edits from every short name: `f` is not
    // `Off`, and saying so sends the reader the wrong way
    if name.Length < 2 || name.Length > hintNameMax then
        ""
    else
        let budget = HintBudget.current ()
        let bounded = budget.Value <> System.Int32.MaxValue
        let mutable best = null
        let mutable bestD = 3
        use e = candidates.GetEnumerator()

        // the first of the nearest that is a guess, as a stable sort by
        // distance gives: a name two edits off that is none must not hide
        // the swap beside it
        while (not bounded || budget.Value > 0) && e.MoveNext() do
            if bounded then
                budget.Value <- budget.Value - 1

            let d = editDistance name e.Current

            if d < bestD && nearGuess name e.Current d then
                best <- e.Current
                bestD <- d

        if not (isNull best) then
            $". Did you mean '{quoteData best}'?"
        else
            ""

/// a name another language's habit reaches for, and what weir has in its
/// place [D:fs-reflexes] — said in place of a guess from the registry
let foreignReflex (name: string) : string option =
    match name with
    | "printfn"
    | "printf"
    | "eprintfn"
    | "sprintf" ->
        Some
            $"weir has no {name} — put the values in the string: `print $\"{{n}} files\"` prints, `$\"{{n}} files\"` alone is the text"
    | "string" -> Some "weir has no string function — `show x` is a value as text, and `$\"{x}\"` puts it in a string"
    | "int" ->
        Some "weir has no int function — text to an int is `Int.parse s`, and a float to an int is `Float.toInt x`"
    | "float" ->
        Some "weir has no float function — text to a float is `Float.parse s`, and an int to a float is `Float.ofInt n`"
    | "ignore" -> Some "weir has no ignore — bind what is not needed to a `_` name: `let _unused = expr`"
    | _ -> None

// the did-you-mean inverse [D:structured-fixes]: (typo, suggestion)
// read back from a message carrying the tail above — the typo is the
// last quoted name before it (or the bare word after a colon, the
// cmd-not-found spelling); the fix's edit replaces the typo
let didYouMeanTarget (msg: string) : (string * string) option =
    let m =
        System.Text.RegularExpressions.Regex.Match(msg, @"(?:'([^']+)'[^']*|: ([^\s']+))\. Did you mean '([^']+)'\?")

    if m.Success then
        let typo =
            if m.Groups[1].Success then
                m.Groups[1].Value
            else
                m.Groups[2].Value

        Some(typo, m.Groups[3].Value)
    else
        None

module Color =
    open System

    let private enabled (redirected: bool) =
        not redirected
        && isNull (Environment.GetEnvironmentVariable "NO_COLOR")
        && Environment.GetEnvironmentVariable "TERM" <> "dumb"

    let onStdout = lazy enabled Console.IsOutputRedirected
    let onStderr = lazy enabled Console.IsErrorRedirected

    let private wrap (on: bool) (code: string) (s: string) =
        if on then $"\x1b[{code}m{s}\x1b[0m" else s

    let red on s = wrap on "31" s
    let yellow on s = wrap on "33" s
    let bold on s = wrap on "1" s
    // faint — the table's rule/ellipsis and the echo footers
    // [D:table-polish]: metadata recedes, cells stay untinted data
    let dim on s = wrap on "2" s
    // help text's `code` spans [D:help-tint]: the colorizer's number/
    // sigil tint reused, so "reads as code" is one colour everywhere
    let cyan on s = wrap on "36" s

// the tty signature style [D:help-tint]: the input colorizer's own
// palette — name bold (the known-head tint), types in the casing-law
// yellow (33), punctuation dim — so a #help signature reads like the
// line the user types; plainSigStyle stays the hover/piped byte surface
let sigTintStyle: SigStyle = {
    Name = Color.bold true
    Ty = Color.yellow true
    Punct = Color.dim true
    Bound = Color.dim true
}

// the waiting indicator [D:waiting-indicator]: whoever owns the terminal
// and is working draws the progress — so it wraps only weir's own
// blocking operations (Http.send, Duration.sleep, retry/poll waits),
// never a spawned child (the child owns the terminal; drawing over its
// output is the corruption shells avoid). Stderr, tty-only, a 500ms
// grace so fast calls stay silent, erased before anything else prints —
// stdout is never touched, so the piped byte surface cannot move.
/// a console that is gone [D:console-hangup] [D:console-write]: a write
/// to a tty whose line hung up fails (EIO), one to a full or closed stderr
/// fails too, and an unhandled IOException on a cleanup or the spinner
/// thread aborted weir mid-unwind. Console writes ride this: the first
/// failure marks the writer gone and every later write is dropped — there
/// is no one left to read it; the SIGHUP that comes with a hangup ends
/// the run through its own teardown
type HangupWriter(inner: System.IO.TextWriter) =
    inherit System.IO.TextWriter()
    let mutable gone = false

    /// has a write failed (the terminal hung up)?
    member _.Gone = gone

    member private _.Guard(write: unit -> unit) =
        if not gone then
            try
                write ()
            with
            | :? System.IO.IOException
            // a closed or read-only fd 2: EBADF
            | :? System.UnauthorizedAccessException -> gone <- true

    override _.Encoding = inner.Encoding

    override _.NewLine
        with get () = inner.NewLine
        and set (v: string) = inner.NewLine <- v

    override this.Write(c: char) = this.Guard(fun () -> inner.Write c)
    override this.Write(s: string) = this.Guard(fun () -> inner.Write s)

    override this.Write(buffer: char[], index: int, count: int) =
        this.Guard(fun () -> inner.Write(buffer, index, count))

    override this.WriteLine() = this.Guard(fun () -> inner.WriteLine())
    override this.WriteLine(s: string) = this.Guard(fun () -> inner.WriteLine s)
    override this.Flush() = this.Guard(fun () -> inner.Flush())

module Waiting =
    open System

    let mutable private depth = 0

    /// the REPL turns the indicator on at its start; a script, `-e` and
    /// every other entry stay silent through every wait
    /// [D:waiting-repl-only]
    let mutable enabled = false

    /// the raw stderr under the tty sanitizer [D:tty-diag-sanitize] —
    /// the indicator's own line erase is terminal control, not data
    let mutable control: IO.TextWriter = null

    let private active () =
        enabled
        && not Console.IsErrorRedirected
        && Environment.GetEnvironmentVariable "TERM" <> "dumb"

    let private frames = [| "⠋"; "⠙"; "⠹"; "⠸"; "⠼"; "⠴"; "⠦"; "⠧"; "⠇"; "⠏" |]

    let private idle = {
        new IDisposable with
            member _.Dispose() = ()
    }

    /// the indicator for a wait that ends when the result is disposed —
    /// the form a suspended wait takes [D:async-flows]
    let start (label: string) : IDisposable =
        if not (active ()) then
            idle
        elif Threading.Interlocked.Increment(&depth) > 1 then
            // an indicator is already up — never stack a second line
            {
                new IDisposable with
                    member _.Dispose() =
                        Threading.Interlocked.Decrement(&depth) |> ignore
            }
        else
            let gone = new Threading.ManualResetEventSlim(false)
            let drew = ref false

            let spinner =
                Threading.Thread(
                    (fun () ->
                        let mutable i = 0
                        let mutable go = not (gone.Wait 500)

                        // a background thread's exception aborts the
                        // process: the indicator never takes weir down
                        // [D:console-hangup]
                        try
                            while go do
                                drew.Value <- true
                                Console.Error.Write $"\r{frames[i % frames.Length]} {label}"
                                i <- i + 1
                                go <- not (gone.Wait 80)
                        with _ ->
                            ()),
                    IsBackground = true
                )

            spinner.Start()

            {
                new IDisposable with
                    member _.Dispose() =
                        gone.Set()
                        spinner.Join()
                        gone.Dispose()

                        if drew.Value then
                            try
                                (if isNull control then Console.Error else control).Write "\r\u001b[2K"
                            with :? IO.IOException ->
                                ()

                        Threading.Interlocked.Decrement(&depth) |> ignore
            }

    let during (label: string) (f: unit -> 'a) : 'a =
        use _ = start label
        f ()

// ---- Duration text [D:duration] — the boundary where decimals live.
// Storage is integer ms; these two are the only places decimal text
// exists, and no float appears in either direction.

/// The Go shape: largest-unit-first compound, zero components dropped,
/// sub-second seconds as a decimal (1.5s), pure ms as Nms. Round-trips
/// through parseDurationMs (pinned in tests).
// floats render shortest-round-trippable [D:floats], and an integral
// float keeps a visible decimal so a float never renders identically
// to an int
let formatFloat (f: float) : string =
    let s = f.ToString(System.Globalization.CultureInfo.InvariantCulture)

    if s.Contains '.' || s.Contains 'E' || s.Contains 'e' then
        s.Replace("E", "e")
    else
        s + ".0"

let parseFloat (text: string) : Result<float, string> =
    match
        System.Double.TryParse(
            text,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture
        )
    with
    | true, f when System.Double.IsFinite f -> Ok(if f = 0.0 then 0.0 else f)
    | true, _ -> Error $"not a finite float: '{excerpt text}'"
    | _ -> Error $"not a float: '{excerpt text}'"

// sizes render binary units [D:size] — KiB/MiB/GiB/TiB, one decimal
// above bytes, plain bytes with no decimal. Tenths truncate: a report,
// not an encoding — base-1024 decimals do not terminate, so unlike
// Duration's show this is lossy by design; toBytes is the exact exit.
// Integer math throughout (no float, the grep-clean bar).
let formatSize (totalBytes: int64) : string =
    let sign = if totalBytes < 0L then "-" else ""
    // the magnitude unsigned (Int64.MinValue has no int64 abs), and tenths
    // split as whole + remainder so no `* 10` overflows near the max
    let b =
        if totalBytes < 0L then
            uint64 (-(totalBytes + 1L)) + 1UL
        else
            uint64 totalBytes

    let unitOf =
        [
            1024UL * 1024UL * 1024UL * 1024UL, "TiB"
            1024UL * 1024UL * 1024UL, "GiB"
            1024UL * 1024UL, "MiB"
            1024UL, "KiB"
        ]
        |> List.tryFind (fun (u, _) -> b >= u)

    match unitOf with
    | None -> $"{sign}{b} B"
    | Some(u, name) ->
        let whole = b / u
        let dec = (b % u) * 10UL / u

        if dec = 0UL then
            $"{sign}{whole} {name}"
        else
            $"{sign}{whole}.{dec} {name}"

// parse reads foreign text [D:size]: binary units at 1024-powers, the
// SI spellings as powers of ten (the writer chose the unit — unlike a
// literal, where weir would be guessing), optional space, decimals
// down to whole bytes (sub-byte precision rejects, as sub-ms does)
/// `whole.frac` × unit as an exact magnitude, for the Size and Duration
/// parsers: None when the fraction leaves a remainder (finer than the
/// base unit). Exact arithmetic, so zero padding of any length is
/// harmless; the int64 range is the caller's check AFTER the sign is
/// applied, so the minimum value show prints reads back.
let private scaleExact (whole: string) (frac: string) (unit: int64) : bigint option =
    let whole = whole.TrimStart '0'
    let frac = frac.TrimEnd '0'

    // past 40 digits no int64 can come out; spare bigint the work
    if whole.Length > 40 || frac.Length > 40 then
        Some(bigint.Pow(10I, 41))
    else
        let w = if whole = "" then 0I else bigint.Parse whole
        let f = if frac = "" then 0I else bigint.Parse frac
        let pow10 = bigint.Pow(10I, frac.Length)
        let scaled = f * bigint unit

        if scaled % pow10 <> 0I then
            None
        else
            Some(w * bigint unit + scaled / pow10)

let private inInt64 (v: bigint) =
    v >= bigint System.Int64.MinValue && v <= bigint System.Int64.MaxValue

let parseSize (text: string) : Result<int64, string> =
    let t = text.Trim()
    let neg = t.StartsWith "-"
    let t = if neg then (t.Substring 1).TrimStart() else t

    let units = [
        "TiB", 1024L * 1024L * 1024L * 1024L
        "GiB", 1024L * 1024L * 1024L
        "MiB", 1024L * 1024L
        "KiB", 1024L
        "TB", 1000_000_000_000L
        "GB", 1000_000_000L
        "MB", 1000_000L
        "KB", 1000L
        "B", 1L
    ]

    let m =
        System.Text.RegularExpressions.Regex.Match(t, "^([0-9]+)(?:\.([0-9]+))? ?([A-Za-z]+)$")

    if not m.Success then
        Error $"not a size: '{excerpt text}' — expected digits then a unit (512B, 1.5MiB)"
    else
        match units |> List.tryFind (fun (u, _) -> u = m.Groups[3].Value) with
        | None ->
            Error
                $"not a size: '{excerpt text}' — unknown unit '{excerpt m.Groups[3].Value}' (binary KiB/MiB/GiB/TiB, SI KB/MB/GB/TB, or B)"
        | Some(_, unit) ->
            // the no-silent-wrap law of int arithmetic: overflow gets its
            // own words, never Int64.Parse's [D:transport-words]
            let frac = if m.Groups[2].Success then m.Groups[2].Value else ""

            match scaleExact m.Groups[1].Value frac unit with
            | None -> Error $"not a size: '{excerpt text}' — sub-byte precision (bytes are the unit)"
            | Some mag ->
                let v = if neg then -mag else mag

                if inInt64 v then
                    Ok(int64 v)
                else
                    Error $"not a size: '{excerpt text}' — beyond the 64-bit byte range"

let formatDuration (totalMs: int64) : string =
    if totalMs = 0L then
        "0s"
    else
        let sign = if totalMs < 0L then "-" else ""
        // the magnitude unsigned, as formatSize does (Int64.MinValue has no int64 abs)
        let ms =
            if totalMs < 0L then
                uint64 (-(totalMs + 1L)) + 1UL
            else
                uint64 totalMs

        let h = ms / 3600000UL
        let m = (ms % 3600000UL) / 60000UL
        let s = (ms % 60000UL) / 1000UL
        let frac = ms % 1000UL

        let sec =
            if s = 0UL && frac = 0UL then
                ""
            elif frac = 0UL then
                $"{s}s"
            else
                let f = frac.ToString("000").TrimEnd '0'
                $"{s}.{f}s"

        if h = 0UL && m = 0UL && s = 0UL then
            $"{sign}{frac}ms"
        else
            let hPart = if h > 0UL then $"{h}h" else ""
            let mPart = if m > 0UL then $"{m}m" else ""
            $"{sign}{hPart}{mPart}{sec}"

// ---- Instant [D:instant]: a point on the UTC timeline ----------------

// the ISO reader: full timestamps (Z or a numeric offset, normalized
// to UTC on the way in; fractional seconds truncate to ms) and the
// bare date (midnight UTC). Only this format list is accepted — never
// the platform parser's leniency (invariant M/d/yyyy must not slip in).
let private instantFormats = [| "yyyy-MM-dd'T'HH:mm:ss"; "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF" |]

// the offset is read here, never by the platform's `K`
// [D:instant-offset]: the timestamp, then Z, or a sign and two hour
// digits with two minute digits after them, a colon between or not
let private instantWithOffset =
    System.Text.RegularExpressions.Regex
        @"^([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]+)?)(?:Z|([+-])([0-9]{2})(?::?([0-9]{2}))?)?$"

// RFC 3339 (and so TOML) also spells the separator as a space and the
// fraction past .NET's 7 digits (nanoseconds); both normalize into the
// list's spelling — the fraction truncates to ticks, then to ms anyway
let private instantSpaceSep =
    System.Text.RegularExpressions.Regex @"^(\d{4}-\d{2}-\d{2})[ t](\d{2}:\d{2})"

// RFC 3339 takes a lowercase `z` too, and TOML 1.1 (as ISO 8601) a time
// without seconds, which reads as :00 [D:instant-rfc3339-forms]
let private instantLowerZ =
    System.Text.RegularExpressions.Regex @"^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d+)?)?)z$"

let private instantNoSeconds =
    System.Text.RegularExpressions.Regex @"^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2})(?=$|[Z+-])"

let private instantLongFrac =
    System.Text.RegularExpressions.Regex @"(T\d{2}:\d{2}:\d{2}\.\d{7})\d+"

// .NET's F-fraction also matches zero digits, so `12:34:56.Z` would
// read; a fraction dot needs at least one digit
let private instantEmptyFrac =
    System.Text.RegularExpressions.Regex @"T\d{2}:\d{2}:\d{2}\.(?!\d)"

let parseInstantMs (text: string) : Result<int64, string> =
    // the white space a number may have around it, and no other
    // [D:instant-offset]
    let t = text.Trim([| ' '; '\t'; '\n'; '\r'; '\u000B'; '\u000C' |])

    let norm =
        instantSpaceSep.Replace(t, "$1T$2")
        |> fun n -> instantLowerZ.Replace(n, "$1Z")
        |> fun n -> instantNoSeconds.Replace(n, "$1:00")
        |> fun n -> instantLongFrac.Replace(n, "$1")

    let refused () =
        Error
            $"not an ISO 8601 instant ('{excerpt t}'; 2026-08-14T12:34:56Z — offsets allowed, a bare date reads as midnight UTC)"

    let utc (s: string) (formats: string[]) : int64 option =
        match
            System.DateTimeOffset.TryParseExact(
                s,
                formats,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal
                ||| System.Globalization.DateTimeStyles.AdjustToUniversal
            )
        with
        | true, dto -> Some(dto.ToUnixTimeMilliseconds())
        | _ -> None

    let m = instantWithOffset.Match norm

    if instantEmptyFrac.IsMatch norm then
        refused ()
    elif m.Success then
        // hours to 23 and minutes to 59: the timeline has no offset the
        // platform's type cannot hold [D:instant-offset]
        let offsetMinutes =
            if not m.Groups[2].Success then
                Some 0L
            else
                let hours = int64 m.Groups[3].Value
                let minutes = if m.Groups[4].Success then int64 m.Groups[4].Value else 0L

                if hours > 23L || minutes > 59L then
                    None
                else
                    Some((if m.Groups[2].Value = "-" then -1L else 1L) * (hours * 60L + minutes))

        match offsetMinutes, utc m.Groups[1].Value instantFormats with
        | Some offset, Some ms ->
            let at = ms - offset * 60000L

            if
                at >= System.DateTimeOffset.MinValue.ToUnixTimeMilliseconds()
                && at <= System.DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            then
                Ok at
            else
                refused ()
        | _ -> refused ()
    else
        match utc norm [| "yyyy-MM-dd" |] with
        | Some ms -> Ok ms
        | None -> refused ()

/// an Instant is an epoch-ms in DateTimeOffset's range (years 1-9999);
/// a value outside it raises in weir's words at the point it is made,
/// never later inside a .NET formatter
let checkInstant (who: string) (ms: int64) : int64 =
    let lo = System.DateTimeOffset.MinValue.ToUnixTimeMilliseconds()
    let hi = System.DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()

    if ms < lo || ms > hi then
        failwith $"{who}: instant out of range — epoch ms {ms} is outside years 0001-9999 ({lo}..{hi})"

    ms

/// UTC always; millis shown only when nonzero (show's spelling)
let formatInstant (ms: int64) : string =
    let dto = System.DateTimeOffset.FromUnixTimeMilliseconds ms

    let fmt =
        if ms % 1000L = 0L then
            "yyyy-MM-dd'T'HH:mm:ss'Z'"
        else
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'"

    dto.ToString(fmt, System.Globalization.CultureInfo.InvariantCulture)

// the uuid text forms [D:uuid]: 8-4-4-4-12 hex or 32 bare hex, any case,
// an optional urn:uuid: prefix. Only these — never the platform parser's
// braces, parens or hex-struct forms. Any 128-bit value reads (nil, max,
// every version and variant); inspection is Uuid.version's job.
// exact text, never trimmed [D:uuid-strict]: surrounding whitespace is
// not a uuid spelling
let parseUuid (text: string) : Result<System.Guid, string> =
    let t = text

    let body =
        if t.StartsWith("urn:uuid:", System.StringComparison.OrdinalIgnoreCase) then
            t.Substring 9
        else
            t

    let shaped =
        match body.Length with
        | 36 ->
            body
            |> Seq.indexed
            |> Seq.forall (fun (i, c) ->
                if i = 8 || i = 13 || i = 18 || i = 23 then
                    c = '-'
                else
                    System.Char.IsAsciiHexDigit c)
        | 32 -> body |> Seq.forall System.Char.IsAsciiHexDigit
        | _ -> false

    if shaped then
        Ok(System.Guid.ParseExact(body, (if body.Length = 36 then "D" else "N")))
    else
        Error
            $"not a uuid ('{excerpt t}'; 017f22e2-79b0-7cc3-98c4-dc0c0c07398f — 32 hex digits, hyphens and a urn:uuid: prefix optional)"

/// lowercase 8-4-4-4-12 — the one spelling show, json and toString share
let formatUuid (g: System.Guid) : string = g.ToString "D"

// the named-format reader [D:instant] — a strptime subset for log
// lines: %Y %m %d %H %M %S %f %z, %% for a literal percent, everything
// else literal text. Prefix semantics: the format's end ends the read
// (a log line's tail rides free — slicing is the use case). No %z
// means UTC, stated. The format must carry a full date — year-less
// log formats (syslog) need the year supplied; revisit given real
// cases.
//
// A format defect (an unknown directive, a lone trailing `%`, no full
// date) is found from the format alone, before any input is read — so
// tryParseWith raises on it whatever the input [D:instant].
let instantFormatDefect (fmt: string) : string option =
    let mutable i = 0
    let mutable defect = None
    let mutable year = false
    let mutable month = false
    let mutable day = false

    while defect.IsNone && i < fmt.Length do
        if fmt[i] = '%' then
            if i + 1 >= fmt.Length then
                defect <- Some "a lone '%' ends the format — write %% for a literal percent"
            else
                match fmt[i + 1] with
                | 'Y' -> year <- true
                | 'm'
                | 'b' -> month <- true
                | 'd'
                | 'e' -> day <- true
                | 'H'
                | 'M'
                | 'S'
                | 'f'
                | 'z'
                | '%' -> ()
                | c ->
                    let shown =
                        if System.Char.IsHighSurrogate c && i + 2 < fmt.Length then
                            fmt.Substring(i + 1, 2)
                        else
                            string c

                    defect <-
                        Some
                            $"unknown directive '%%{quoteData shown}' — the format takes %%Y %%m %%d %%e %%b %%H %%M %%S %%f %%z (and %%%% for a literal percent)"

            i <- i + 2
        else
            i <- i + 1

    match defect with
    | None when not (year && month && day) ->
        Some "the format must carry a full date (%Y %m %d) — a year-less log format needs the year supplied elsewhere"
    | d -> d

let parseInstantWithMs (fmt: string) (text: string) : Result<int64, string> =
    let mutable fi = 0
    let mutable ti = 0
    let mutable y = -1
    let mutable mo = -1
    let mutable d = -1
    let mutable h = 0
    let mutable mi = 0
    let mutable sec = 0
    let mutable frac = 0
    let mutable offMin = 0
    let mutable offText = "Z"
    let mutable offShapeOk = true
    // a format defect wins before any input is read
    let mutable error: string option = instantFormatDefect fmt

    let readDigits (n: int) (what: string) =
        if
            ti + n > text.Length
            || text.Substring(ti, n) |> Seq.exists (System.Char.IsAsciiDigit >> not)
        then
            let got =
                if ti < text.Length then
                    text.Substring(ti, min n (text.Length - ti))
                else
                    "end of input"

            error <-
                Some
                    $"input does not match the format at position {ti + 1}: expected {n} digits for {what}, got '{quoteData got}'"

            0
        else
            let v = int (text.Substring(ti, n))
            ti <- ti + n
            v

    while error.IsNone && fi < fmt.Length do
        if fmt[fi] = '%' && fi + 1 < fmt.Length then
            (match fmt[fi + 1] with
             | 'Y' -> y <- readDigits 4 "%Y"
             | 'm' -> mo <- readDigits 2 "%m"
             | 'b' ->
                 // the invariant month abbreviations — openssl's enddate,
                 // most access logs
                 let names = [|
                     "Jan"
                     "Feb"
                     "Mar"
                     "Apr"
                     "May"
                     "Jun"
                     "Jul"
                     "Aug"
                     "Sep"
                     "Oct"
                     "Nov"
                     "Dec"
                 |]

                 if ti + 3 <= text.Length then
                     let w = text.Substring(ti, 3)

                     match
                         names
                         |> Array.tryFindIndex (fun n ->
                             System.String.Equals(n, w, System.StringComparison.OrdinalIgnoreCase))
                     with
                     | Some i ->
                         mo <- i + 1
                         ti <- ti + 3
                     | None ->
                         error <-
                             Some
                                 $"input does not match the format at position {ti + 1}: expected a month name (Jan..Dec) for %%b, got '{quoteData w}'"
                 else
                     error <-
                         Some
                             $"input does not match the format at position {ti + 1}: expected a month name for %%b, got end of input"
             | 'e' ->
                 // 1-2 digit day, optionally space-padded (openssl's 'Aug  4')
                 if ti < text.Length && text[ti] = ' ' then
                     ti <- ti + 1

                 let start = ti

                 while ti < text.Length && System.Char.IsAsciiDigit text[ti] && ti - start < 2 do
                     ti <- ti + 1

                 if ti = start then
                     error <- Some $"input does not match the format at position {start + 1}: expected a day for %%e"
                 else
                     d <- int (text.Substring(start, ti - start))
             | 'd' -> d <- readDigits 2 "%d"
             | 'H' -> h <- readDigits 2 "%H"
             | 'M' -> mi <- readDigits 2 "%M"
             | 'S' -> sec <- readDigits 2 "%S"
             | 'f' ->
                 let start = ti

                 while ti < text.Length && System.Char.IsAsciiDigit text[ti] && ti - start < 9 do
                     ti <- ti + 1

                 if ti = start then
                     error <- Some $"input does not match the format at position {start + 1}: expected digits for %%f"
                 else
                     let digits = text.Substring(start, min 3 (ti - start)).PadRight(3, '0')
                     frac <- int digits
             | 'z' ->
                 if ti < text.Length && (text[ti] = 'Z' || text[ti] = 'z') then
                     ti <- ti + 1
                 elif ti < text.Length && (text[ti] = '+' || text[ti] = '-') then
                     let sign = if text[ti] = '-' then -1 else 1
                     let start = ti
                     ti <- ti + 1
                     let hh = readDigits 2 "%z hours"

                     if error.IsNone then
                         if ti < text.Length && text[ti] = ':' then
                             ti <- ti + 1

                         let mm = readDigits 2 "%z minutes"
                         offMin <- sign * (hh * 60 + mm)
                         offText <- text.Substring(start, ti - start)
                         offShapeOk <- mm < 60 && (hh < 14 || (hh = 14 && mm = 0))
                 else
                     error <- Some $"input does not match the format at position {ti + 1}: expected Z or ±HH:MM for %%z"
             | '%' ->
                 if ti < text.Length && text[ti] = '%' then
                     ti <- ti + 1
                 else
                     error <- Some $"input does not match the format at position {ti + 1}: expected '%%'"
             | c ->
                 error <-
                     Some
                         $"unknown directive '%%{c}' — the format takes %%Y %%m %%d %%e %%b %%H %%M %%S %%f %%z (and %%%% for a literal percent)")

            fi <- fi + 2
        else
            (if ti < text.Length && text[ti] = fmt[fi] then
                 ti <- ti + 1
             else
                 let got = if ti < text.Length then string text[ti] else "end of input"

                 error <-
                     Some
                         $"input does not match the format at position {ti + 1}: expected '{quoteData (string fmt[fi])}', got '{quoteData got}'")

            fi <- fi + 1

    match error with
    | Some e -> Error e
    | None when y < 0 || mo < 0 || d < 0 ->
        Error "the format must carry a full date (%Y %m %d) — a year-less log format needs the year supplied elsewhere"
    | None ->
        let dateText = $"{y:D4}-{mo:D2}-{d:D2} {h:D2}:{mi:D2}:{sec:D2}"

        // the three failures are told apart so the message blames the
        // part that is wrong: the date/time itself, the offset's shape,
        // or the UTC result the offset shifts past the Instant range
        match
            (try
                Ok(System.DateTime(y, mo, d, h, mi, sec, frac))
             with _ ->
                 Error())
        with
        | Error() -> Error $"not a real date/time: {dateText}"
        | Ok local ->
            if not offShapeOk then
                Error $"'{offText}' is not a valid %%z offset — at most ±14:00, minutes below 60"
            else
                try
                    let dto = System.DateTimeOffset(local, System.TimeSpan.FromMinutes(float offMin))
                    Ok(dto.ToUnixTimeMilliseconds())
                with _ ->
                    Error $"{dateText} {offText} is outside the Instant range once shifted to UTC (years 0001-9999)"

/// Parse "30s" / "2.5s" / "1h30m" / "-90s" to ms — compound components
/// largest-first not required; decimals convert by integer math and
/// sub-millisecond precision is rejected rather than rounded.
let parseDurationMs (text: string) : Result<int64, string> =
    let t = text.Trim()
    let neg, body = (if t.StartsWith "-" then true, t.Substring 1 else false, t)

    let unitMs u =
        match u with
        | "ms" -> Some 1L
        | "s" -> Some 1000L
        | "m" -> Some 60000L
        | "h" -> Some 3600000L
        | _ -> None

    // the magnitude accumulates exactly; the int64 range is checked once,
    // after the sign — so the minimum Duration show prints reads back
    let rec go (i: int) (acc: bigint) =
        if i >= body.Length then
            if i = 0 then
                Error $"not a duration: '{excerpt text}'"
            else
                Ok acc
        else
            let j0 = i
            let mutable j = i

            while j < body.Length && System.Char.IsAsciiDigit body[j] do
                j <- j + 1

            if j = j0 then
                Error $"not a duration: '{excerpt text}' — expected digits at position {i + 1}"
            else
                let whole = body.Substring(j0, j - j0)

                let fracDigits, j =
                    if j < body.Length && body[j] = '.' then
                        let f0 = j + 1
                        let mutable k = f0

                        while k < body.Length && System.Char.IsAsciiDigit body[k] do
                            k <- k + 1

                        (if k = f0 then None else Some(body.Substring(f0, k - f0))), k
                    else
                        Some "", j

                match fracDigits with
                | None -> Error $"not a duration: '{excerpt text}' — a decimal point needs digits"
                | Some frac ->
                    let u0 = j
                    let mutable k = j

                    while k < body.Length && System.Char.IsLetter body[k] do
                        k <- k + 1

                    match unitMs (body.Substring(u0, k - u0)) with
                    | None -> Error $"not a duration: '{excerpt text}' — units are ms, s, m, h"
                    | Some unit ->
                        match scaleExact whole frac unit with
                        | None ->
                            Error $"not a duration: '{excerpt text}' — sub-millisecond precision (ms is the base unit)"
                        | Some part ->
                            let acc = acc + part

                            // past the range already: stop growing (a long
                            // compound stays linear) and report it
                            if acc > bigint System.Int64.MaxValue + 1I then
                                Ok acc
                            else
                                go k acc

    // overflow in its own words, never Int64.Parse's [D:transport-words]
    go 0 0I
    |> Result.bind (fun mag ->
        let v = if neg then -mag else mag

        if inInt64 v then
            Ok(int64 v)
        else
            Error $"not a duration: '{excerpt text}' — beyond the 64-bit millisecond range")

// The one JSON string encoder: CLI/LSP payloads and user `to json` /
// `to jsonl` / `--can --json` [D:json-raw-user].
// UnsafeRelaxedJsonEscaping: "unsafe" means HTML-embedding only — these
// payloads are never HTML; the default encoder's \u0022-style quote
// escaping is valid but trips naive clients [D:json-relaxed-escaping]
// BMP non-ASCII passes through raw [D:json-relaxed-escaping]: a
// Private-Use glyph (a Powerline/Nerd-Font prompt icon, U+E000–U+F8FF)
// must reach the client as UTF-8, not a `\u`-escape a naive LSP client
// leaves as literal text. Every System.Text.Json encoder — including
// UnsafeRelaxedJsonEscaping and Create(UnicodeRanges.All) — escapes the
// PUA by a hardcoded policy, so this thin subclass delegates to
// UnsafeRelaxed but refuses to escape any BMP scalar >= 0x80 (surrogate
// halves excepted — astral chars stay a valid escaped pair). The
// JSON-mandatory escapes (`"`, `\`, controls) are untouched.
type RawBmpEncoder() =
    inherit System.Text.Encodings.Web.JavaScriptEncoder()
    let inner = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping

    let allow (u: int) =
        u >= 0x80 && u <= 0xFFFF && not (u >= 0xD800 && u <= 0xDFFF)

    override _.MaxOutputCharactersPerInputCharacter =
        inner.MaxOutputCharactersPerInputCharacter

    override _.WillEncode(u) =
        if allow u then false else inner.WillEncode u

    override _.FindFirstCharacterToEncode(text, textLength) =
        inner.FindFirstCharacterToEncode(text, textLength)

    override _.TryEncodeUnicodeScalar(u, buffer, bufferLength, written) =
        inner.TryEncodeUnicodeScalar(u, buffer, bufferLength, &written)

// built on first use: the encoder's own static setup is startup cost a
// run without JSON output never needs
let rawJsonWriterOptions =
    lazy (System.Text.Json.JsonWriterOptions(Encoder = RawBmpEncoder()))

// The JSON reading depth [D:json-depth]: weir's own value bound (show,
// equality, to yaml all stop at 100), not System.Text.Json's default 64
// — a valid document between the two read as "not valid JSON". Past the
// bound the refusal names the depth; invalid JSON stays its own error.
let jsonMaxDepth = 100

// telling the two failures apart: one reader pass over the rejected
// text, no document built — JsonDocument's own unbounded build is
// quadratic in depth, the reader linear [D:json-deep-linear]
let private validPastBound (utf8: System.ReadOnlySpan<byte>) : bool =
    // the document parser skips a UTF-8 BOM; the bare reader does not
    let utf8 =
        if utf8.Length >= 3 && utf8[0] = 0xEFuy && utf8[1] = 0xBBuy && utf8[2] = 0xBFuy then
            utf8.Slice 3
        else
            utf8

    let mutable reader =
        System.Text.Json.Utf8JsonReader(utf8, System.Text.Json.JsonReaderOptions(MaxDepth = System.Int32.MaxValue))

    let mutable deep = false

    try
        while reader.Read() do
            match reader.TokenType with
            | System.Text.Json.JsonTokenType.StartObject
            | System.Text.Json.JsonTokenType.StartArray when reader.CurrentDepth >= jsonMaxDepth -> deep <- true
            | _ -> ()

        deep
    with :? System.Text.Json.JsonException ->
        false

let private parseJsonBoundedWith
    (parse: System.Text.Json.JsonDocumentOptions -> System.Text.Json.JsonDocument)
    (utf8: unit -> byte array)
    : Result<System.Text.Json.JsonDocument, string option> =
    try
        Ok(parse (System.Text.Json.JsonDocumentOptions(MaxDepth = jsonMaxDepth)))
    with :? System.Text.Json.JsonException ->
        if validPastBound (System.ReadOnlySpan(utf8 ())) then
            Error(Some $"it nests deeper than {jsonMaxDepth} levels, weir's bound for a value")
        else
            Error None

/// parse one JSON document under the bound: Error (Some why) for a
/// valid document nested past it, Error None for text that is not JSON
let parseJsonBounded (text: string) : Result<System.Text.Json.JsonDocument, string option> =
    parseJsonBoundedWith (fun o -> System.Text.Json.JsonDocument.Parse(text, o)) (fun () ->
        System.Text.Encoding.UTF8.GetBytes text)

/// parseJsonBounded over UTF-8 bytes
let parseJsonBytesBounded (bytes: byte array) : Result<System.Text.Json.JsonDocument, string option> =
    parseJsonBoundedWith (fun o -> System.Text.Json.JsonDocument.Parse(System.ReadOnlyMemory<byte> bytes, o)) (fun () ->
        bytes)
