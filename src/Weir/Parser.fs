module Weir.Parser

open System
open FParsec
open Weir.Types
open Weir.Ast

// public: the REPL colorizer reuses this set [D:repl-color] — one
// keyword source, no drift
let keywords = Desugar.keywords

let isKeyword = Desugar.isKeyword

type Resolver = Desugar.Resolver

// A teaching failure names its rule [D:diagnostic-codes]. `teach` and
// `teachF` take the message as it is written at the site that raises
// it — a literal, or an interpolated string's template — and record it
// with its code; a failure whose text carries a recorded message
// carries that code. A parse error nobody teaches is `parse`.
let private taught =
    System.Collections.Concurrent.ConcurrentDictionary<string, string * Text.RegularExpressions.Regex>()

let private teachPattern (code: string) (key: string) (pattern: unit -> string) : unit =
    if not (taught.ContainsKey key) then
        taught.TryAdd(key, (code, Text.RegularExpressions.Regex(pattern ()))) |> ignore

// the text as a pattern: a failure's dump wraps a long message, so a
// space matches any run of white space
let private asPattern (text: string) : string =
    Text.RegularExpressions.Regex.Escape(text).Replace(@"\ ", @"\s+")

let private teach (code: string) (msg: string) : string =
    teachPattern code msg (fun () -> asPattern msg)
    msg

// a hole matches whatever was written into it; a format string doubles
// its literal braces
let private teachF (code: string) (msg: FormattableString) : string =
    teachPattern code msg.Format (fun () ->
        Text.RegularExpressions.Regex.Split(
            msg.Format.Replace("{{", "\u0001").Replace("}}", "\u0002"),
            @"\{\d+(?::[^}]*)?\}"
        )
        |> Array.map (fun part -> asPattern (part.Replace("\u0001", "{").Replace("\u0002", "}")))
        |> String.concat @"[\s\S]*?")

    msg.ToString()

// a message another module builds: the part of it that never changes
// carries the code
let private teachBy (code: string) (fragment: string) (msg: string) : string =
    teachPattern code fragment (fun () -> asPattern fragment)
    msg

/// the code of a parse failure: the longest taught message its text carries
let private taughtCode (text: string) : string =
    taught
    |> Seq.filter (fun kv -> (snd kv.Value).IsMatch text)
    |> Seq.sortByDescending (fun kv -> kv.Key.Length)
    |> Seq.tryHead
    |> Option.map (fun kv -> fst kv.Value)
    |> Option.defaultValue Codes.parse

// Sigil interiors ($(...)) need the resolver inside the
// expression grammar, which is otherwise resolver-free. parseLine sets
// this per call; ThreadLocal keeps parallel test runs isolated.
let private ambientResolver =
    new System.Threading.ThreadLocal<Resolver>(fun () -> {
        Desugar.IsKnown = (fun _ -> true)
        Desugar.IsCommandCallable = (fun _ -> false)
        Desugar.IsExternal = (fun _ -> false)
        Desugar.ExternalNames = (fun () -> Seq.empty)
        Desugar.BareHome = (fun _ -> None)
        Desugar.AliasHead = fun _ -> None
        Desugar.IsBuiltinName = fun _ -> false
    })

let private ambientProxy: Resolver = {
    IsKnown = fun n -> ambientResolver.Value.IsKnown n
    IsCommandCallable = fun n -> ambientResolver.Value.IsCommandCallable n
    IsExternal = fun n -> ambientResolver.Value.IsExternal n
    IsBuiltinName = fun n -> ambientResolver.Value.IsBuiltinName n
    ExternalNames = fun () -> ambientResolver.Value.ExternalNames()
    BareHome = fun n -> ambientResolver.Value.BareHome n
    AliasHead = fun n -> ambientResolver.Value.AliasHead n
}

// Block-let command RHS [D:block-let-cmd][D:statement-lets]:
// context-derived — true along the spine a top-level let's RHS
// assembles into (its let-in chain included; inheritance through
// parens and lambda bodies untouched, [D:multiline-lambda]) and
// wherever a statement body opens (if/elif/else, for, match arms,
// every within kind + always blocks, pure, lambda bodies
// [D:lambda-lets]); false in expression territory — paren interiors
// and the bare single-line let-in (REPL/-e), holding the original
// in-swallow park's boundary.
let private letCmdOk = new System.Threading.ThreadLocal<bool>(fun () -> false)

// [D:statement-lets] tags the grant's source: true when the current
// letCmdOk came from a statement body, so paren interiors clear that
// grant while the spine's flag rides through them exactly as before.
let private letCmdStmt = new System.Threading.ThreadLocal<bool>(fun () -> false)

// plain parens are expression territory [D:interior-arming]: the
// interior-command element does not apply there ($() is the
// command paren) — but a lambda body re-enables it even inside parens
// (`xs |> Seq.iter (fun f -> git add $f)` is the idiom)
let private exprParen = new System.Threading.ThreadLocal<bool>(fun () -> false)

let private withTL (tl: System.Threading.ThreadLocal<'t>) (v: 't) (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        let saved = tl.Value
        tl.Value <- v

        try
            p stream
        finally
            tl.Value <- saved

let private withExprParen (v: bool) (p: Parser<'a, unit>) : Parser<'a, unit> = withTL exprParen v p

// The inline command condition [D:if-succeeds]: true only while an
// if/elif condition parses — gates the then-stop in reifierEnd exactly
// as letCmdOk gates the in-stop, so a `then` after a reifier ends the
// condition there and nowhere else.
let private ifCondOk = new System.Threading.ThreadLocal<bool>(fun () -> false)

// set while a then/elif body parses [D:if-body-stop]: a command chain
// there ends at a bareword `else`/`elif`, so the keyword reaches the if
// instead of becoming argv. An else body inherits the enclosing value,
// so a dangling else binds to the nearest if.
let private ifBodyOk = new System.Threading.ThreadLocal<bool>(fun () -> false)

// forwarded: the let-in value position sits above the command grammar
let private letRhsCmd, private letRhsCmdRef =
    createParserForwardedToRef<Expr, unit>()

// forwarded: a block statement's env-prefix teaching [D:env-prefix] sits
// above the command grammar it reuses
let private envPrefixStmtGuard, private envPrefixStmtGuardRef =
    createParserForwardedToRef<Choice<Expr, Expr>, unit>()

// forwarded: `within env A=1 B=$x` reads the env-prefix words [D:within-env-pairs]
let private envAssignsFwd, private envAssignsFwdRef =
    createParserForwardedToRef<Expr, unit>()

// forwarded: the if/elif condition position sits above it too [D:if-succeeds]
let private ifCondCmd, private ifCondCmdRef =
    createParserForwardedToRef<Expr, unit>()

// a block let's RHS ends at its `in` [D:value-headed-pipe]: a value-headed
// pipe there (`let out = xs | prog`) stops its argv at the bareword, as a
// command-headed RHS does [D:let-in-commands]
let private letRhsIn = new System.Threading.ThreadLocal<bool>(fun () -> false)

let private withLetRhsIn (p: Parser<'a, unit>) : Parser<'a, unit> = withTL letRhsIn true p

let private withLetCmd (v: bool) (p: Parser<'a, unit>) : Parser<'a, unit> = withTL letCmdOk v p

// [D:statement-lets] a statement body grants command-mode lets — the
// top-level law, one body deeper. Unconditional on parens: bodies are
// statement territory even inside (assembler-wrapped) parens — the
// pattern [D:interior-arming] set, and a paren-gated version refuses
// a nested if's let behind the assembler's wrap. A flag already up
// (the spine) is never re-tagged, so its inheritance is untouched.
let private withStmtLetCmd (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        if letCmdOk.Value then
            p stream
        else
            let savedOk = letCmdOk.Value
            let savedStmt = letCmdStmt.Value
            letCmdOk.Value <- true
            letCmdStmt.Value <- true

            try
                p stream
            finally
                letCmdOk.Value <- savedOk
                letCmdStmt.Value <- savedStmt

// [D:statement-lets] spans that parsed as a granted command-let RHS in
// an earlier attempt of the same line: a backtrack that re-reaches one
// through a refused route (a re-parse after unrelated junk killed the
// first route) is an artifact, and no refusal fatal — the hardened
// teaching, the reifier-stage guard, the bare-pipe hint — may steal
// the true error's site from inside it (the fuzz arbitration property
// caught exactly that theft). Cleared per line.
let private grantedRhsRanges =
    new System.Threading.ThreadLocal<ResizeArray<struct (int64 * int64)>>(fun () -> ResizeArray())

// a chain-structure refusal (foldChain) is a fatal, but an enclosing
// attempt (topLet's among them) turns it into a backtrack and a later
// route's error wins. Remembered per line; reported only when the line
// fails to parse [D:cmd-chaining]
let private chainTeach =
    new System.Threading.ThreadLocal<(string * Span) option>(fun () -> None)

// a fatal the command route raised past its head in a block body: the
// body's attempt turns it into a backtrack and the expression route's
// error would win. Remembered per line; reported when the line fails at
// an earlier word [D:cmd-route-teach]
let private cmdRouteTeach =
    new System.Threading.ThreadLocal<(string * int64) option>(fun () -> None)

let private inGrantedRange (off: int64) : bool =
    grantedRhsRanges.Value |> Seq.exists (fun struct (s, e) -> off >= s && off < e)

// [D:statement-lets] the hardened teaching names the actual refusing
// context ("inside parentheses, a command needs $(…)") — innermost
// setter wins; the default covers the genuine single-line spelling
// (REPL/-e/top level), the one place no setter has run.
let private exprCtxName =
    new System.Threading.ThreadLocal<string>(fun () -> "in the single-line let…in form")

let private withExprCtxName (n: string) (p: Parser<'a, unit>) : Parser<'a, unit> = withTL exprCtxName n p

// [D:statement-lets] paren interiors are expression territory for the
// statement grant only — the spine's flag still rides through them
// ([D:multiline-lambda], untouched).
let private clearStmtLetCmd (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        if letCmdStmt.Value then
            let savedOk = letCmdOk.Value
            let savedStmt = letCmdStmt.Value
            letCmdOk.Value <- false
            letCmdStmt.Value <- false

            try
                p stream
            finally
                letCmdOk.Value <- savedOk
                letCmdStmt.Value <- savedStmt
        else
            p stream

let private withIfCond (v: bool) (p: Parser<'a, unit>) : Parser<'a, unit> = withTL ifCondOk v p

let private withIfBody (p: Parser<'a, unit>) : Parser<'a, unit> = withTL ifBodyOk true p

// Nonzero while a match arm's body parses [D:match-arm-commands]: a
// command chain there ends at the next arm's `| <pattern> ->`, so
// `| _ -> git pull` streams without a sigil. A depth counter, not a
// flag — a nested match's inner arms restore the outer value on exit,
// and arm attribution stays innermost-wins (the rule expressions
// already live by). Gated so the `|`-boundary lookahead is paid only
// inside arm bodies.
let private matchArmDepth = new System.Threading.ThreadLocal<int>(fun () -> 0)

let private withMatchArm (v: bool) (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        let saved = matchArmDepth.Value
        matchArmDepth.Value <- (if v then saved + 1 else 0)

        try
            p stream
        finally
            matchArmDepth.Value <- saved

// names bound in scope beat the alias table [D:alias-binding-shadow] —
// one set, not a closure per binding: a long run of block lets would
// otherwise chain a frame per name into every alias lookup
let private aliasMasked =
    new System.Threading.ThreadLocal<Set<string>>(fun () -> Set.empty)

let private aliasHeadOf (r: Resolver) (w: string) =
    if aliasMasked.Value.Contains w then None else r.AliasHead w

// the names scopes have bound around the parse, as one set under one
// closure [D:let-chain-linear]: a closure a scope chained a frame a name
// into every head lookup, and a run of block lets is as deep as it is
// long. The record is the closure this installed, what it stands on and
// its names — a scope opened while that closure is still the resolver's
// joins the set; one opened over anything else starts its own
let private scopeNames =
    new System.Threading.ThreadLocal<struct ((string -> bool) * (string -> bool) * Set<string>) voption>(fun () ->
        ValueNone)

let private withScopeNames (added: Set<string>) (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        let saved = ambientResolver.Value
        let savedNames = scopeNames.Value
        let savedMask = aliasMasked.Value

        let basis, names =
            match savedNames with
            | ValueSome(struct (ours, basis, names)) when obj.ReferenceEquals(ours, saved.IsKnown) ->
                basis, Set.union added names
            | _ -> saved.IsKnown, added

        let isKnown = fun n -> Set.contains n names || basis n
        ambientResolver.Value <- { saved with IsKnown = isKnown }
        scopeNames.Value <- ValueSome(struct (isKnown, basis, names))
        aliasMasked.Value <- Set.union added savedMask

        try
            p stream
        finally
            ambientResolver.Value <- saved
            scopeNames.Value <- savedNames
            aliasMasked.Value <- savedMask

// the param-ful law one scope deeper [D:block-let-cmd]: a block-let
// name shadows PATH for every later parse in its body
let private withAmbientName (name: string) (p: Parser<'a, unit>) : Parser<'a, unit> =
    withScopeNames (Set.singleton name) p

// a reply's messages, each once [D:let-chain-linear]. Nested forms end at
// one position, where every level leaves the same expectations; FParsec
// keeps them all and copies the list at each level's merge, so a chain of
// N lets copied N lists of up to N messages. What is reported is the set
// (FParsec prints a list through one), so nothing a reader sees changes
let private eachOnce (errors: ErrorMessageList) : ErrorMessageList =
    // a list of ordinary length is left alone: only a pile is worth a set
    let mutable rest = errors
    let mutable count = 0

    while not (isNull rest) && count <= 64 do
        count <- count + 1
        rest <- rest.Tail

    if count <= 64 then
        errors
    else
        let seen = System.Collections.Generic.HashSet<ErrorMessage>()
        let kept = ResizeArray<ErrorMessage>()
        rest <- errors

        while not (isNull rest) do
            if seen.Add rest.Head then
                kept.Add rest.Head

            rest <- rest.Tail

        let mutable out: ErrorMessageList = null

        for i in kept.Count - 1 .. -1 .. 0 do
            out <- ErrorMessageList(kept[i], out)

        out

/// `p`, its reply's messages each once
let private onceEach (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        let mutable reply = p stream
        reply.Error <- eachOnce reply.Error
        reply

let private isIdentStart = Desugar.isIdentStart
let private isIdentCont = Desugar.isIdentCont

[<Literal>]
let argvIn = Desugar.argvIn

let private ws: Parser<unit, unit> = spaces

// a bareword `in` the assembler marked is argv, never a let's `in` [D:argv-in]
let private atArgvIn: Parser<unit, unit> =
    fun stream ->
        if stream.Peek(-1) = argvIn then
            Reply(())
        else
            Reply(Error, NoErrorMessages)

let private str_ws s = pstring s >>. ws

[<Literal>]
let sibSep = Desugar.sibSep

let sibSepStr = Desugar.sibSepStr

[<Literal>]
let districtClose = Desugar.districtClose

let districtCloseStr = Desugar.districtCloseStr

[<Literal>]
let fieldSep = Desugar.fieldSep

let fieldSepStr = Desugar.fieldSepStr

/// a record/list/decl field separator: an explicit `;` or the assembler's
/// field sentinel [D:field-sep-sentinel] — a field value's `;` cannot
/// reach here (seqExpr stops at the sentinel), so fields split cleanly
let private fieldSepP: Parser<unit, unit> =
    (str_ws ";" <|> str_ws fieldSepStr) |>> ignore

let private stripYamlModifiers (piece: string) (strip: bool) : string =
    let isModifier (tok: string) =
        tok = "patch"
        || (tok.StartsWith "schema=" && tok.Length > 7)
        || (tok.StartsWith "by=" && tok.Length > 3)

    // the end of what is kept moves left over the text: a line of many
    // modifiers is read once, not copied per modifier
    let mutable keep = piece.Length
    let mutable go = strip

    while go do
        match (if keep = 0 then -1 else piece.LastIndexOf(' ', keep - 1)) with
        | -1 -> go <- false
        | i ->
            if isModifier (piece.Substring(i + 1, keep - i - 1)) then
                keep <- i

                while keep > 0 && System.Char.IsWhiteSpace piece[keep - 1] do
                    keep <- keep - 1
            else
                go <- false

    if keep = piece.Length then
        piece
    else
        piece.Substring(0, keep)

/// Line-end `yaml` arms a district; `to yaml` / `from yaml` are the
/// boundary adapters [D:yaml-district]. One predicate, shared with the
/// REPL colorizer's marker tint — never a second classifier.
let isYamlMarkerPiece (piece: string) =
    // marker-local modifier suffixes — `schema=<name>` [D:yaml-schemas],
    // `patch` / `by=<key>` [D:yaml-nodes] — strip them (right to left),
    // then apply the marker law. The residue must still be the marker,
    // so `run patch` stays a command.
    let core = stripYamlModifiers piece (piece.Contains "yaml")

    // Token-precise arming [D:yaml-district]: a district marker is only
    // ever a bare `yaml` (the next-line form) or an assignment RHS
    // (`let d = yaml`). `yaml` preceded by argv — `-o yaml`,
    // `--format yaml`, a trailing bare word — is a command, not a
    // marker. So the residue arms iff its tokens are exactly ["yaml"]
    // or its last two are exactly ["="; "yaml"]. This subsumes the
    // `to yaml`/`from yaml` adapters (["to";"yaml"]/["from";"yaml"] are
    // not `= yaml`) and excludes `>= yaml`/`== yaml` (the token before
    // `yaml` is `>=`/`==`, never `=`).
    // any run of blanks separates tokens (`=  yaml`, `=<TAB>yaml`), and
    // a let's glued `name=` is its `=` [D:yaml-marker-blanks]
    core.Contains "yaml"
    && (let toks = core.Split([| ' '; '\t' |], System.StringSplitOptions.RemoveEmptyEntries)

        let n = toks.Length

        let gluedLetEq (t: string) =
            toks[0] = "let"
            && t.Length > 1
            && t.EndsWith "="
            && t.Substring(0, t.Length - 1)
               |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || c = '_')

        (n = 1 && toks[0] = "yaml")
        || (n >= 2 && toks[n - 1] = "yaml" && (toks[n - 2] = "=" || gluedLetEq toks[n - 2])))

/// the marker suffix's length in a marker piece — `yaml` plus its
/// modifiers (`patch`, `by=`, `schema=`); the REPL colorizer's tint
/// region, derived from the same strip loop so they cannot disagree
let yamlMarkerLen (piece: string) : int =
    let core = stripYamlModifiers piece true

    // from the `yaml` word through the end of the modifiers
    min piece.Length (piece.Length - core.Length + 4)

/// Line-end `<<<` / `$<<<` arms a heredoc district [D:text-block] — the
/// yaml district's sibling. The block forms mirror the string forms:
/// plain and $-interpolated; the marker law is yaml's. A glyph, not a
/// word, so no identifier is soft-reserved and `$<<<` can never read
/// as a splice [D:text-block].
let isHeredocMarkerPiece (piece: string) =
    piece = "<<<"
    || piece.EndsWith " <<<"
    || piece = "$<<<"
    || piece.EndsWith " $<<<"
    // `$$<<<` [D:heredoc-splice] — the splice-interpolated block: `$name` /
    // `${expr}` substitute, braces are literal (JSON/config templating);
    // the shell-heredoc twin of `$<<<`'s `{expr}` holes
    || piece = "$$<<<"
    || piece.EndsWith " $$<<<"

/// the grammar manifest's blockHeads field reads this list [D:text-block]
let blockHeads = [ "<<<"; "yaml" ]


let private pos (p: Position) : Pos = {
    Line = int p.Line
    Col = int p.Column
}

let private here: Parser<Pos, unit> =
    fun stream ->
        Reply {
            Line = int stream.Line
            Col = int stream.Column
        }

let private spanned (p: Parser<'a, unit>) : Parser<'a * Span, unit> =
    pipe3 here p here (fun s x e -> x, { Start = s; End = e })

// interned: a name read and the name bound are then one string
let private rawWord =
    many1Satisfy2L isIdentStart isIdentCont "identifier" |>> System.String.Intern

// a splice's name and its `.field` path [D:field-splices]: `$cli.tag`
// is one word, the field's value — only an identifier tail extends it,
// so `$x.` and `$x/y` still meet the concatenation guard. With a path
// the name is a binding or a module (`$@Self.args`), never the
// environment: a variable's value is a string and has no members
// [D:env-sigil]
let private splicePath (sigil: Parser<unit, unit>) : Parser<Expr, unit> =
    spanned (sigil >>. rawWord) .>>. many (attempt (pchar '.' >>. spanned rawWord))
    |>> fun ((n, sp), fields) ->
        fields
        |> List.fold
            (fun target (f, fsp) -> {
                Kind = EField(target, f, fsp)
                Span = { Start = sp.Start; End = fsp.End }
            })
            (if fields.IsEmpty then
                 spliceName n sp
             else
                 { Kind = EVar n; Span = sp })

// what may follow a `$` name for it to be one whole word [D:argv-splat]
let private endsDollarWord (c: char) : bool =
    c = FParsec.CharStream.EndOfStreamChar
    || System.Char.IsWhiteSpace c
    || c = ')'
    || c = ']'
    || c = '}'
    || c = ','
    || c = ';'
    || c = '|'
    || c = sibSep
    || c = fieldSep

let private bashBracesTeach =
    (teach
        Codes.foreignForm
        "`${NAME}` is bash — use '$NAME' for an environment variable, one whole word; inside a word, interpolate: `$\"{$NAME}/bin\"`")

// `within env NAME=$X/more`: the pairs are read under an `attempt`, which
// would turn the value's own refusal into "expecting the scope's block" —
// so the glued value is named here, ahead of them [D:argv-splat]
let private envPairGlueTeach: Parser<unit, unit> =
    fun stream ->
        let mutable i = 0
        let mutable verdict = Reply(())
        let mutable go = true

        while go do
            let start = i

            while isIdentCont (stream.Peek i) do
                i <- i + 1

            if i = start || not (isIdentStart (stream.Peek start)) || stream.Peek i <> '=' then
                go <- false
            else
                i <- i + 1

                if stream.Peek i = '$' && stream.Peek(i + 1) = '{' then
                    stream.Skip i
                    verdict <- Reply(ReplyStatus.FatalError, messageError bashBracesTeach)
                    go <- false
                elif stream.Peek i = '$' && isIdentStart (stream.Peek(i + 1)) then
                    let dollar = i
                    i <- i + 1

                    while isIdentCont (stream.Peek i) do
                        i <- i + 1

                    if not (endsDollarWord (stream.Peek i)) then
                        stream.Skip dollar

                        verdict <-
                            Reply(
                                ReplyStatus.FatalError,
                                messageError (
                                    teach
                                        Codes.commandArgument
                                        "an environment value is one whole word — text cannot be joined onto a `$` name here. Build it with an interpolated string: `NAME=$\"{$HOME}/bin\"`"
                                )
                            )

                        go <- false

                if go then
                    while (let c = stream.Peek i in

                           c <> FParsec.CharStream.EndOfStreamChar
                           && not (System.Char.IsWhiteSpace c)
                           && c <> sibSep) do
                        i <- i + 1

                    while stream.Peek i = ' ' || stream.Peek i = '\t' do
                        i <- i + 1

        verdict

// a `$` in expression position [D:env-sigil]: `$NAME` whole is the
// environment read; every other `$` word here gets its repair named,
// where the atom's token list would be all it had. `$name(` is the
// capture sigil's and `$"`/`$@` have their own readers, so none of
// those reach this. No label of its own: off a `$` the atom's Expecting
// list stands as it is
let private envAtom: Parser<Expr, unit> =
    fun stream ->
        let fatal (msg: string) =
            Reply(ReplyStatus.FatalError, messageError msg)

        if stream.Peek() <> '$' then
            Reply(ReplyStatus.Error, NoErrorMessages)
        elif stream.Peek 1 = '{' then
            fatal bashBracesTeach
        elif stream.Peek 1 = '*' && (isIdentStart (stream.Peek 2) || stream.Peek 2 = '(') then
            fatal "`$*xs` joins a seq into one word of a command; in an expression that is `xs |> Str.join \"\\n\"`"
        elif not (isIdentStart (stream.Peek 1)) then
            Reply(ReplyStatus.Error, NoErrorMessages)
        else
            let mutable len = 1

            while isIdentCont (stream.Peek(1 + len)) do
                len <- len + 1

            let name = stream.PeekString(1 + len).Substring 1
            let next = stream.Peek(1 + len)

            if next = '(' then
                Reply(ReplyStatus.Error, NoErrorMessages)
            elif not (endsDollarWord next) then
                fatal (
                    teachF
                        Codes.commandArgument
                        $"`${name}` is one whole word — text cannot be joined onto it. Build the word with an interpolated string: `$\"{{${name}}}…\"`"
                )
            elif isEnvName name then
                (spanned (pchar '$' >>. rawWord) .>> ws |>> fun (n, sp) -> envRead n sp) stream
            else
                fatal
                    $"`${name}` splices a binding into a command's words; in an expression the binding is just `{name}`. (An environment variable is `$NAME` when its name starts uppercase, `Env.get \"{name}\"` otherwise.)"

// the two-pipe cliff [D:pipe-hint]: a bare `|` after a completed
// expression is not an operator — name the spelling instead of
// dumping the token set (`||` and `|>` belong to the expression
// grammar and never reach this check)
// failFatally, anchored [D:anchor-before-read]: raise the fatal at a
// captured position, not wherever the stream drifted after consuming the
// trigger. Consuming the trigger first is what clears the competing
// "expected" errors at that spot (a plain lookAhead-restore keeps the
// fatal non-consuming, so <|> merges them back in); seeking to the anchor
// then reports on the trigger. `run` reads err.Position, so the seek is
// the whole mechanism.
let private failFatallyAt (anchor: Position) (msg: string) : Parser<'a, unit> =
    fun stream ->
        stream.Seek anchor.Index
        Reply(ReplyStatus.FatalError, messageError msg)

// same anchor by column, for sites whose token is already captured as a
// Span (parse runs on one assembled logical line, so Index = Col - 1)
let private failFatallyAtCol (col: int) (msg: string) : Parser<'a, unit> =
    fun stream ->
        stream.Seek(int64 (col - 1))
        Reply(ReplyStatus.FatalError, messageError msg)

let private teachAt (trigger: Parser<'t, unit>) (msg: string) : Parser<'a, unit> =
    attempt (getPosition .>> trigger) >>= fun at -> failFatallyAt at msg

let private silentGate (test: CharStream<unit> -> bool) : Parser<unit, unit> =
    fun stream ->
        if test stream then
            Reply(())
        else
            Reply(ReplyStatus.Error, NoErrorMessages)

let private spanAt (p: Position) : Span = { Start = pos p; End = pos p }

let private failChain (m: string) (sp: Span) : Parser<'a, unit> =
    if chainTeach.Value.IsNone then
        chainTeach.Value <- Some(m, sp)

    failFatallyAtCol sp.Start.Col m

// the fifth refusal cell's teaching [D:reifier-family-complete] — one
// text, two firing sites (the piped-stage guard and the bare-pipe hint)
let private reifierHereMsg (name: string) =
    // orFail also has an expression position [D:orfail-form]
    let exprHint =
        if name = "orFail" then
            "; after a Result or an Option, write `<expr> |> orFail`"
        else
            ""

    // `| into` is the redirect's former spelling [D:redirect]
    if name = "into" then
        (teach
            Codes.retired
            "'| into' is written with '>' in weir: `cmd > out.txt` replaces the file, `cmd >> out.txt` adds to it; a weir value goes to a file with `|> File.write \"out.txt\"`; to run a program called 'into', write ^into")
    else
        (teachF
            Codes.formPosition
            $"'{name}' is a reifier, not a PATH program — it goes right after a command, as in `let r = <command> | {name}`{exprHint}; to run a program called '{name}', write ^{name}")

let private reifierWordEnd: Parser<unit, unit> =
    notFollowedBy (
        satisfy (fun c ->
            not (System.Char.IsWhiteSpace c)
            && c <> ')'
            && c <> ';'
            && c <> '|'
            && c <> sibSep
            && c <> fieldSep)
    )

let private barePipeHint: Parser<unit, unit> =
    // a bare `|` after a completed expression [D:pipe-hint]; anchor the
    // caret on the `|`, not the ws after it [D:anchor-before-read].
    // Inside a granted command-let span the hint stands down
    // [D:statement-lets] — a refused re-parse there is backtrack
    // artifact, and its fatal would steal the true error's site.
    (attempt (
        getPosition .>> pchar '|' .>> notFollowedBy (anyOf "|>")
        >>= fun p ->
            if inGrantedRange p.Index then
                // pre-ifail position: the marker spelled inline (the
                // label is attempt-swallowed either way)
                fail "a granted route owns this pipe"
            else
                preturn p
     )
     >>= fun pipePos ->
         // a reifier name after the bare pipe teaches the reifier
         // boundary, not the pipe glyph [D:reifier-family-complete]
         (attempt (
             ws >>. getPosition
             .>>. (choice (reifierNames |> List.map pstring) .>> reifierWordEnd)
             .>>. lookAhead (manySatisfy (fun c -> c <> '\n' && c <> sibSep))
          )
          >>= fun ((at, name), rest) ->
              // `| into $p` inside a block lands here, not in the stage
              // guard: the same path teaching [D:reifier-stage-teach]
              let rest = rest.Trim()

              if name = "into" then
                  failFatallyAt
                      at
                      (teach
                          Codes.retired
                          "'| into' is written with '>' in weir: `cmd > out.txt` replaces the file, `cmd >> out.txt` adds to it")
              else
                  failFatallyAt at (reifierHereMsg name))
         // `<value> | and`/`| or` [D:value-chain-word]: and/or branch on an
         // exit code, which a weir value does not have
         <|> (attempt (
                  ws >>. getPosition
                  .>>. (choice [ pstring "and"; pstring "or" ] .>> reifierWordEnd)
              )
              >>= fun (at, kw) ->
                  failFatallyAt
                      at
                      (teachF
                          Codes.formPosition
                          $"'| {kw}' must follow an external command or a pipeline of them — the left side here is a weir value, which has no exit code; to branch on a value, write an if"))
         <|> failFatallyAt pipePos "'|' chains commands; pipe expressions with '|>'")
    <|> preturn ()

// non-declaration positions name the scope decision [D:attr-positions]
let private attrsRejectHere: Parser<unit, unit> =
    followedBy (pstring "[<")
    >>. failFatally "attributes attach to record fields, union cases, and type declarations"

let private keyword s =
    attempt (pstring s .>> notFollowedBy (satisfy isIdentCont)) .>> ws

// a declaration keyword at a statement's head: glued to a dash it is a
// command word (`type-check`, `module-assistant`), never the keyword
let private declKeyword s =
    attempt (pstring s .>> notFollowedBy (satisfy (fun c -> isIdentCont c || c = '-')))
    .>> ws

// internal backtrack labels [D:label-leaks]: bookkeeping for the
// combinators, never a user-facing repair — the marker lets the dump
// cleaner drop them from FParsec's 'Other error messages' pile, closing
// the leak as a class (deliberate teaching stays on failFatally)
let internalLabelMarker = "\u0006"

let private ifailErrors =
    System.Collections.Concurrent.ConcurrentDictionary<string, ErrorMessageList>()

let private ifailError =
    System.Func<string, ErrorMessageList>(fun label -> messageError (internalLabelMarker + label))

let private ifail (label: string) : Parser<'a, unit> =
    let error = ifailErrors.GetOrAdd(label, ifailError)
    fun _ -> Reply(Error, error)

let private onHeadIf (test: char -> bool) (miss: Parser<'b, unit>) (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        if test (stream.Peek()) then
            p stream
        else
            Reply(Error, (miss stream).Error)

let private onHead (c: char) (miss: Parser<'b, unit>) (p: Parser<'a, unit>) : Parser<'a, unit> = onHeadIf ((=) c) miss p

/// a keyword where a name was wanted; the two F# reserves for the error
/// alone say what weir has in their place [D:fs-reflexes]
let private keywordMsg (w: string) : string =
    match w with
    | "rec" ->
        (teach
            Codes.foreignForm
            "'rec' is a keyword — weir has no `let rec`: repeat with `for` or a Seq function, and walk a tree or a graph with `Tree.fold`, `Tree.walk` or `Graph.reach`")
    | "mutable" ->
        (teach
            Codes.foreignForm
            "'mutable' is a keyword — weir has no mutable bindings: bind the new value with another `let`, or carry it through `Seq.fold` or a loop's `from`")
    | _ -> $"'{w}' is a keyword"

let private notKeyword (w: string) =
    if keywords.Contains w then
        fail (keywordMsg w)
    else
        preturn w

let private identSpanned =
    attempt (spanned rawWord >>= fun (w, span) -> notKeyword w >>% (w, span)) .>> ws

let private ident = identSpanned |>> fst

let private expr, private exprRef = createParserForwardedToRef<Expr, unit>()

let private mkExpr = Desugar.mkExpr

// e1 ; e2 — block sequencing. Deployed at body positions (then/else,
// arm and lambda bodies, let-in bodies, parens, statements) and greedy
// there: `if c then a ; b` sequences inside the then-branch, matching
// the block-shaped source it assembles from. This diverges from F#
// verbose grouping (named divergence row) — the alternative made
// assembled if-blocks silently unconditional (see the Session-2
// stop-and-report in NOTES).
let private seqExpr, private seqExprRef = createParserForwardedToRef<Expr, unit>()

let private stmtSepOpt: Parser<unit option, unit> =
    opt (str_ws ";" <|> str_ws sibSepStr)

let private stmtBodyP: Parser<Expr, unit> =
    withStmtLetCmd (withExprParen false seqExpr)

// comma is the tuple constructor at F#'s precedence [D:bare-comma]:
// below `;` (`a, b ; c` is `(a, b) ; c`), above `|>`
// (`xs |> f, ys |> g` groups F#-identically).
// Command mode is untouched by construction: barewords keep their commas.
let private commaExpr, private commaExprRef =
    createParserForwardedToRef<Expr, unit>()

// update-source expressions [D:record-update]: compound-free (a bare
// match/if source is rejected — parens required [D:record-update]);
// assigned once the operator table exists
let private updateSource, private updateSourceRef =
    createParserForwardedToRef<Expr, unit>()

// exponent tail of a float literal [D:floats]: e5 / E-3; a letter
// follow backtracks (2e stays int-applied-to-ident, never a trap)
let private floatExponent =
    attempt (
        (pchar 'e' <|> pchar 'E') >>. opt (anyOf "+-") .>>. many1Satisfy isDigit
        .>> notFollowedBy (satisfy (fun c -> System.Char.IsLetterOrDigit c || c = '_'))
        |>> fun (sign, ds) ->
            (match sign with
             | Some c -> string c
             | None -> "")
            + ds
    )

// an optional literal tail whose alternatives never reach an Expecting
// list — `1` then a stray token is not missing a unit suffix
let private quietOpt (p: Parser<'a, unit>) : Parser<'a option, unit> =
    fun stream ->
        let tag = stream.StateTag
        let r = p stream

        if r.Status = Ok then
            Reply(Some r.Result)
        elif r.Status = Error && stream.StateTag = tag then
            Reply(None)
        else
            Reply(r.Status, r.Error)

// the upcoming run of chars matching pred, unconsumed
let private peekRun (pred: char -> bool) : Parser<string, unit> =
    fun stream ->
        let mutable n = 0

        while pred (stream.Peek n) && stream.Peek n <> CharStream.EndOfStreamChar do
            n <- n + 1

        Reply(stream.PeekString n)

// a literal glued to its next char that reads as another notation —
// named here, before it falls through to an application of the literal
let private literalTailTeaching (at: Position) (text: string) (isFloat: bool) : Parser<unit, unit> =
    peekRun (fun c -> System.Char.IsLetterOrDigit c || c = '_' || c = '.')
    >>= fun tail ->
        let digitAt i =
            tail.Length > i && System.Char.IsDigit tail[i]

        let whole = text + tail

        if
            not isFloat
            && text = "0"
            && tail.Length > 1
            && "xXoObB".Contains tail[0]
            && System.Char.IsLetterOrDigit tail[1]
        then
            let radix =
                match System.Char.ToLowerInvariant tail[0] with
                | 'x' -> 16
                | 'o' -> 8
                | _ -> 2

            let value =
                try
                    $"write {System.Convert.ToInt64(tail.Substring 1, radix)}"
                with _ ->
                    "write the decimal value"

            failFatallyAt
                at
                (teachF
                    Codes.literal
                    $"int literals are decimal only — '{whole}' has no literal form (no 0x/0o/0b prefixes); {value}")
        elif tail.StartsWith "_" && digitAt 1 then
            let plain = whole.Replace("_", "")
            failFatallyAt at (teachF Codes.literal $"number literals have no digit separators — write {plain}")
        elif isFloat && tail.StartsWith "." && digitAt 1 then
            failFatallyAt
                at
                (teachF
                    Codes.literal
                    $"a number has one decimal point at most — '{whole}' reads as version text; quote it (\"{whole}\")")
        else
            preturn ()

let private fracUnitSuffix: Parser<string, unit> =
    choice (List.map pstring [ "KiB"; "MiB"; "GiB"; "TiB"; "ms"; "B"; "s"; "m"; "h" ])

let private intLit =
    onHeadIf isDigit (many1Satisfy isDigit)
    <| spanned (
        // anchor at the literal's start [D:anchor-before-read]: the fail
        // fires after consuming the digits (and the measure), so seek back
        getPosition
        .>>. (many1Satisfy isDigit
              .>>. quietOpt (attempt (pchar '<' >>. rawWord .>> pchar '>'))
              .>>. quietOpt (
                  attempt (
                      // a digit after the unit is captured, not rejected:
                      // 1m30s deserves its own teaching, below
                      choice (
                          List.map pstring [
                              "KiB"
                              "MiB"
                              "GiB"
                              "TiB"
                              "KB"
                              "MB"
                              "GB"
                              "TB"
                              "ms"
                              "B"
                              "s"
                              "m"
                              "h"
                              "d"
                          ]
                      )
                      .>>. lookAhead (opt (satisfy System.Char.IsDigit))
                      .>> notFollowedBy (satisfy (fun c -> System.Char.IsLetter c || c = '_'))
                  )
              )
              // fraction digits optional so `1.` reaches its teaching;
              // `..` (a range) backtracks before consuming [D:floats]
              .>>. quietOpt (
                  attempt (
                      pchar '.' >>. notFollowedBy (pchar '.') >>. opt (many1Satisfy isDigit)
                      .>>. opt fracUnitSuffix
                  )
              )
              .>>. quietOpt floatExponent)
        >>= fun (at, ((((digits, m), sfx), dec), expo)) ->
            let isSizeUnit u =
                match u with
                | "B"
                | "KiB"
                | "MiB"
                | "GiB"
                | "TiB" -> true
                | _ -> false

            let compoundTeaching u =
                if isSizeUnit u then
                    // nobody writes compound sizes [D:size]
                    (teach
                        Codes.literal
                        "sizes take a single unit — write 1536KiB, not a compound (decimals live in Size text: Size.parse \"1.5MiB\")")
                else
                    (teach
                        Codes.literal
                        "compound durations are text, not literals — add single units (1m + 30s) or parse: Duration.parse \"1m30s\"")

            match m, sfx with
            | Some _, _ -> failFatallyAt at "units of measure are not supported; use bare int"
            | _, Some(("KB" | "MB" | "GB" | "TB") as si, _) ->
                // the SI suffixes are ambiguous in the wild [D:size] —
                // 10^n in SI, 2^n in common usage — and weir refuses to
                // guess; Size.parse reads them (the writer chose)
                failFatallyAt
                    at
                    (teachF
                        Codes.literal
                        $"'{si}' is ambiguous (10^n in SI, 2^n in common usage) — write the binary unit ({si[0]}iB), or Size.parse \"…{si}\" for SI text")
            | _, Some(u, Some _) -> failFatallyAt at (compoundTeaching u)
            | _, Some("d", _) ->
                // no 'd' [D:duration]: a day is not a uniform length
                failFatallyAt
                    at
                    (teach Codes.literal "durations have no 'd' suffix — a day is not a fixed length; write hours (24h)")
            | _, Some(unit, None) ->
                match dec, expo with
                | None, None ->
                    let factor =
                        match unit with
                        | "ms"
                        | "B" -> 1L
                        | "s" -> 1000L
                        | "m" -> 60000L
                        | "h" -> 3600000L
                        | "KiB" -> 1024L
                        | "MiB" -> 1024L * 1024L
                        | "GiB" -> 1024L * 1024L * 1024L
                        | _ -> 1024L * 1024L * 1024L * 1024L

                    // checked: the value is stored in ms / bytes, and a
                    // literal past int64 there is an error, never a wrap
                    match System.Int64.TryParse digits with
                    | true, n when n <= System.Int64.MaxValue / factor ->
                        preturn (
                            if isSizeUnit unit then
                                ESize(n * factor)
                            else
                                EDur(n * factor)
                        )
                    | _ ->
                        let what =
                            if isSizeUnit unit then
                                "size literal out of range (64-bit bytes)"
                            else
                                "duration literal out of range (64-bit milliseconds)"

                        failFatallyAt at $"{what}: {digits}{unit}"
                | _ -> failFatallyAt at (compoundTeaching unit)
            | None, None ->
                match dec, expo with
                | Some(None, _), _ ->
                    failFatallyAt at "float literals need digits on both sides of the point (write 1.0)"
                | Some(Some fr, Some su), _ ->
                    if isSizeUnit su then
                        // 1.5MiB is text, not a literal [D:size]
                        failFatallyAt
                            at
                            (teachF
                                Codes.literal
                                $"decimal size literals do not exist — decimals are a rendering; write whole units ({digits}.{fr}{su} — e.g. 1.5MiB is 1536KiB) or Size.parse")
                    else
                        // 2.5s is a rendering, not a literal [D:duration]
                        failFatallyAt
                            at
                            (teachF
                                Codes.literal
                                $"decimal duration literals do not exist — decimals are a rendering; write the ms form (2.5s is 2500ms)")
                | Some(Some frac, None), _ ->
                    let text =
                        $"{digits}.{frac}"
                        + (match expo with
                           | Some e -> "e" + e
                           | None -> "")

                    match parseFloat text with
                    | Result.Ok f -> literalTailTeaching at text true >>. preturn (EFloat f)
                    | Result.Error _ -> failFatallyAt at $"float literal out of range: {text}"
                | None, Some e ->
                    match parseFloat $"{digits}e{e}" with
                    | Result.Ok f -> preturn (EFloat f)
                    | Result.Error _ -> failFatallyAt at $"float literal out of range: {digits}e{e}"
                | None, None ->
                    match System.Int64.TryParse digits with
                    | true, n -> literalTailTeaching at digits false >>. preturn (EInt n)
                    | _ -> failFatallyAt at $"int literal out of range (64-bit): {digits}"
    )
    |>> mkExpr
    .>> ws

// the one escape decoder — plain strings and interp text share it.
// A backslash followed by a letter is overwhelmingly a Windows path
// [D:windows-findings]: name the repair (the verbatim string), not just
// the constraint — every Windows user hits this in their first hour.
// Non-letter invalid escapes keep the bare expecting-list (a hint on an
// ambiguous shape is worse than none). `\e` is ESC and `\u{…}` one
// Unicode scalar value, 1–6 hex digits [D:string-escapes]; a surrogate
// or a value past 10FFFF is no character, so it refuses here.
let private escapeList = "\\\" \\\\ \\n \\t \\e \\u{…}"

let private unicodeEscape (at: Position) : Parser<string, unit> =
    let digitsMsg =
        (teach Codes.literal "'\\u{…}' takes 1 to 6 hex digits naming a code point, e.g. \\u{1F600} or \\u{e9}")

    let scalar (digits: string) : Parser<string, unit> =
        let v = System.Convert.ToInt32(digits, 16)

        if v >= 0xD800 && v <= 0xDFFF then
            failFatallyAt
                at
                (teachF
                    Codes.literal
                    $"'\\u{{{digits}}}' is a UTF-16 surrogate, not a character — write the code point itself (\\u{{1F600}}, not its two halves)")
        elif v > 0x10FFFF then
            failFatallyAt at $"'\\u{{{digits}}}' is past the last Unicode code point, \\u{{10FFFF}}"
        else
            preturn (System.Char.ConvertFromUtf32 v)

    let body (digits: string) : Parser<string, unit> =
        if digits = "" || digits.Length > 6 then
            failFatallyAt at digitsMsg
        else
            (pchar '}' <|> failFatallyAt at digitsMsg) >>. scalar digits

    pchar 'u'
    >>. (pchar '{'
         <|> failFatallyAt at (teach Codes.literal "'\\u' takes its code point in braces, e.g. \\u{1F600} or \\u{e9}"))
    >>. manyMinMaxSatisfy 0 7 isHex
    >>= body

// dispatch on the peeked char, never an alternation [D:anchor-before-read]:
// a failing `anyOf`/'u' pair would lead the message with FParsec's
// expected-set and demote the teaching to a footnote
let private escapedChar: Parser<string, unit> =
    getPosition .>> pchar '\\' .>>. getPosition .>>. lookAhead (opt anyChar)
    >>= fun ((at, after), next) ->
        match next with
        | Some('"' | '\\' | 'n' | 't' | 'e') ->
            anyChar
            |>> function
                | 'n' -> "\n"
                | 't' -> "\t"
                | 'e' -> "\u001b"
                | c -> string c
        | Some 'u' -> unicodeEscape at
        | Some c when System.Char.IsLetter c ->
            failFatallyAt
                after
                (teachF
                    Codes.literal
                    $"'\\{c}' is not an escape (the escapes are {escapeList}) — for a Windows path use a verbatim string: @\"C:\\path\" (forward slashes also work)")
        // a surrogate pair is one character [D:escape-names-char]: name it
        // whole, never a lone half
        | Some c when System.Char.IsHighSurrogate c ->
            lookAhead (anyString 2)
            >>= fun pair ->
                failFatallyAt
                    after
                    (teachF
                        Codes.literal
                        $"'\\{pair}' is not an escape (the escapes are {escapeList}; a literal backslash is \\\\)")
        // a mid-line control char (a TAB) is named, not taken for the line end
        | Some c when
            System.Char.IsControl c
            && c <> '\n'
            && c <> '\r'
            && c <> sibSep
            && c <> fieldSep
            && c <> districtClose
            ->
            let name =
                if c = '\t' then
                    "a TAB"
                else
                    $"the control character U+{int c:X4}"

            failFatallyAt
                after
                (teachF
                    Codes.literal
                    $"a backslash followed by {name} is not an escape (the escapes are {escapeList}; a literal backslash is \\\\)")
        // a non-letter is no path shape: the list alone, no hint to misfire
        | Some c when not (System.Char.IsControl c) ->
            failFatallyAt
                after
                (teachF
                    Codes.literal
                    $"'\\{c}' is not an escape (the escapes are {escapeList}; a literal backslash is \\\\)")
        | _ ->
            failFatallyAt
                after
                (teachF
                    Codes.literal
                    $"a backslash at the end of a string line is not an escape (the escapes are {escapeList}) — a literal backslash is \\\\, and strings are single-line (use \\n for a line break)")

let private stringChar =
    choice [ many1Satisfy (fun c -> c <> '"' && c <> '\\'); escapedChar ]

// a missing closer at end-of-input is the pasted-multi-line-literal
// shape (PLAN-dx-review D8): the assembler split the paste, so the
// newline itself is never seen — teach the spelling instead of the
// end-of-input dump. Thrown past FParsec's error protocol like
// DepthExceeded: the open quote usually sits inside an attempt
// (topLet's RHS), and a fatal inside an attempt is not a fatal — the
// exception unwinds straight to parseLineFull with the teaching.
// Per kind [D:interp-raw]: the opener anchors the report and the
// missing closer is named. Each literal gates its getPosition-bind
// behind followedBy — the bind reconstructs the combinator chain per
// call, and ungated it runs at every atom position (the 50k-op fuzz
// spine pays it ~200k times)
exception private UnclosedString of Pos * string * string

let private unclosed (opener: FParsec.Position) (kind: string) (closer: string) : Parser<'a, unit> =
    fun stream ->
        if stream.IsEndOfStream then
            raise (UnclosedString(pos opener, kind, closer))
        else
            (ifail "unclosed string") stream

let private strLit =
    followedBy (pchar '"') >>. getPosition
    >>= fun opener ->
        spanned (
            pchar '"' >>. manyStrings stringChar
            .>> (pchar '"' <|> unclosed opener "\"" "\"")
            |>> EStr
        )
        |>> mkExpr
        .>> ws

// raw strings [D:raw-strings] — F#'s two kinds, single-line, pinned by
// oracle probes before implementation: @"..." verbatim (backslashes
// literal, "" = one embedded quote) and """...""" (no escapes at
// all; closes at the first triple, so a trailing extra quote is an
// error — FCS's verdict on the quad-closer edge).
let private verbatimBody =
    manyStrings (choice [ many1Satisfy (fun c -> c <> '"'); attempt (pstring "\"\"") >>% "\"" ])

let private tripleBody =
    manyStrings (
        choice [
            many1Satisfy (fun c -> c <> '"')
            attempt (pchar '"' .>> notFollowedBy (pstring "\"\"")) >>% "\""
        ]
    )

let private verbatimLit =
    followedBy (pstring "@\"") >>. getPosition
    >>= fun opener ->
        spanned (
            pstring "@\"" >>. verbatimBody .>> (pchar '"' <|> unclosed opener "@\"" "\"")
            |>> EStr
        )
        |>> mkExpr
        .>> ws

let private tripleLit =
    followedBy (pstring "\"\"\"") >>. getPosition
    >>= fun opener ->
        spanned (
            pstring "\"\"\"" >>. tripleBody
            .>> (pstring "\"\"\"" <|> unclosed opener "\"\"\"" "\"\"\"")
            |>> EStr
        )
        |>> mkExpr
        .>> ws

let private wordAtom =
    attempt (
        spanned rawWord
        >>= fun (s, span) ->
            match s with
            | "true" -> preturn { Kind = EBool true; Span = span }
            | "false" -> preturn { Kind = EBool false; Span = span }
            | s when keywords.Contains s -> fail (keywordMsg s)
            | s -> preturn { Kind = EVar s; Span = span }
    )
    // a `$` word glued onto a name (`f$HOME`) joins nothing [D:argv-splat]
    .>> (fun stream ->
        if stream.Peek() = '$' && (isIdentStart (stream.Peek 1) || stream.Peek 1 = '{') then
            Reply(
                ReplyStatus.FatalError,
                messageError (
                    teach
                        Codes.commandArgument
                        "a `$` word cannot be joined onto the name before it — put a space between them, or build one word with an interpolated string: `$\"…{$NAME}\"`"
                )
            )
        else
            Reply(()))
    .>> ws

let private unitLit =
    spanned (attempt (pchar '(' >>. ws >>. pchar ')') >>% EUnit) |>> mkExpr .>> ws

// (op): an operator as a value, unapplied only [D:operator-values].
// Admitted (+ - * / % > < >= <= == <>): the checker desugars to the
// lambda, so overload-by-context, int defaulting, and the Eq/Ord
// classes all inherit the infix answers. Refused here with reasons:
// && || (a value cannot short-circuit), |> | (grammar, not functions),
// >> << (composition already yields the composed function), = != <|
// (not weir operators — the infix teachings). Longest
// tokens first — the choice's order does the trie's job.
let private opValue =
    spanned (
        attempt (
            pchar '(' >>. ws >>. getPosition
            .>>. choice [
                pstring ">="
                pstring "<="
                pstring "=="
                pstring "<>"
                pstring "!="
                pstring "<|"
                pstring "|>"
                pstring "||"
                pstring "&&"
                pstring ">>"
                pstring "<<"
                pstring "+"
                attempt (pstring "-" .>> notFollowedBy (pchar '>'))
                pstring "*"
                pstring "/"
                pstring "%"
                pstring "="
                pstring ">"
                pstring "<"
                pstring "|"
            ]
            .>> ws
            .>> pchar ')'
        )
        >>= fun (at, op) ->
            match op with
            | "&&"
            | "||" ->
                failFatallyAt
                    at
                    (teachF
                        Codes.operator
                        $"'({op})' cannot be a value: '{op}' short-circuits its right operand, and a function value cannot — spell the lambda if eager evaluation is truly meant")
            | "|>"
            | "|" ->
                failFatallyAt
                    at
                    (teachF Codes.operator $"'({op})' is grammar, not a function — a pipe cannot be a value")
            | ">>" ->
                failFatallyAt
                    at
                    (teach
                        Codes.operator
                        "'(>>)' as a value has no use — composition already yields the composed function; write f >> g directly")
            // the reversed composition is not a weir operator [D:left-to-right-ops]
            | "<<" -> failFatallyAt at (teach Codes.foreignForm "weir composes left to right — `f << g` is `g >> f`")
            // the infix teachings, for the operator-value spelling [D:left-to-right-ops]
            | "=" -> failFatallyAt at (teach Codes.foreignForm "weir's equality is `==` — write `(==)`")
            | "!=" -> failFatallyAt at (teach Codes.foreignForm "weir's inequality is `<>` — write `(<>)`")
            | "<|" -> failFatallyAt at (teach Codes.foreignForm "weir has no `<|` — write `f (x)`, or pipe `x |> f`")
            | op -> preturn (EOpValue op)
    )
    |>> mkExpr
    .>> ws

let private parens =
    // (e) groups; tuples come from the comma inside seqExpr (the
    // bare-comma amendment moved the comma into the expression grammar)
    // — and a statement body's let-cmd grant stops here [D:statement-lets]
    spanned (
        pchar '('
        >>. ws
        >>. withExprParen true (withExprCtxName "inside parentheses" (clearStmtLetCmd seqExpr))
        .>> pchar ')'
    )
    |>> fun (inner, span) -> { inner with Span = span }
    .>> ws

let private fieldAssign =
    identSpanned .>> str_ws "=" .>>. commaExpr |>> fun ((n, s), v) -> n, s, v

// record literal or copy-and-update [D:record-update]: after `{`,
// try the field-assign head; else parse a (compound-free) source and
// expect `with` — the bounded backtrack. Paths carry the nested
// I.X sugar; the checker walks them.
let private updatePath = sepBy1 (spanned rawWord .>> ws) (pchar '.' >>. ws)

let private updateAssign =
    (attrsRejectHere >>% Unchecked.defaultof<_>)
    <|> (updatePath .>> str_ws "=" .>>. commaExpr)

// `{ <keyword> = ` is a field-assign with a reserved name — dominate
// [D:anchor-before-read] before the literal-vs-update commit-check
// [D:arm-commit], which would otherwise bury it in the update path. The
// decision is inside the attempt (a real field backtracks, no consume);
// only the fatal escapes, and `{` has already committed the atom.
let private keywordFieldGuard: Parser<ExprKind, unit> =
    attempt (
        getPosition .>>. spanned rawWord .>> ws .>> followedBy (str_ws "=")
        >>= fun (at, (w, _)) ->
            if keywords.Contains w then
                preturn (at, w)
            else
                ifail "real field"
    )
    >>= fun (at, w) -> failFatallyAt at (keywordMsg w)

// anonymous record literal [D:anon-literals]: `{| field = expr; … |}`,
// F#'s spelling — the canonical synthetic-nominal name is minted at
// check time (values sit here, not types; the parse-time
// pendingAnonDefs push cannot serve this form). `{|` is one token, no
// interior ws (FCS-matched; the grammars already tokenize it so).
// Fences are fatal teachings [D:label-leaks]: punning and the `:`
// type-spelling confusion fire per-field so `{| a = 1; b |}` teaches
// at 'b'; the empty form is refused though F# admits {||} — a named
// divergence edge (COMING-FROM), Map.ofPairs [] already writes {}.
let private anonRecordLit =
    let punFence: Parser<string * Span * Expr, unit> =
        attempt (
            getPosition
            .>> identSpanned
            .>> ws
            .>> (followedBy (pchar ';') <|> followedBy (pstring "|}"))
        )
        >>= fun at ->
            failFatallyAt
                at
                (teach
                    Codes.anonymousRecord
                    "anonymous record fields take field = value — write {| key = key |}, not {| key |}")

    let typeFence: Parser<string * Span * Expr, unit> =
        attempt (getPosition .>> identSpanned .>> ws .>> followedBy (pchar ':'))
        >>= fun at ->
            failFatallyAt
                at
                (teach
                    Codes.anonymousRecord
                    "':' spells the anonymous TYPE — a literal takes field = value: {| key = expr |}")

    // `{| source with field = value; … |}` [D:anon-with]: the source's
    // fields and the named ones, as a new anonymous record. The checker
    // needs the source's type to spell them out, so the parse hands it
    // an update under an un-typeable head
    // decided on a bounded look: a field cannot open with anything but a
    // name, so any other opener is a source; a name is one when its
    // field path meets `with`. A computed source goes in parentheses —
    // trying a whole expression first would parse every nested literal
    // twice [D:parse-fast-path]
    let withAhead: Parser<unit, unit> =
        followedBy (sepBy1 (identSpanned .>> ws) (pchar '.' >>. ws) >>. keyword "with")
        <|> notFollowedBy (satisfy (fun c -> System.Char.IsLetter c || c = '_'))

    let withForm: Parser<ExprKind, unit> =
        (withAhead >>. updateSource .>> keyword "with")
        .>>. (sepBy1 (punFence <|> typeFence <|> fieldAssign) fieldSepP .>> pstring "|}")
        |>> fun (src, fields) ->
            EApp(
                {
                    Kind = EVar "|anonWith"
                    Span = src.Span
                },
                {
                    Kind = EUpdate(src, fields |> List.map (fun (n, s, v) -> [ n, s ], v))
                    Span = src.Span
                }
            )

    let emptyFence: Parser<ExprKind, unit> =
        getPosition .>> followedBy (ws >>. pstring "|}")
        >>= fun at ->
            failFatallyAt
                at
                (teach
                    Codes.anonymousRecord
                    "an anonymous record needs at least one field — an empty object is Map.ofPairs []")

    spanned (
        pstring "{|"
        >>. (emptyFence
             <|> (ws
                  >>. (keywordFieldGuard
                       <|> withForm
                       <|> (sepBy1 (punFence <|> typeFence <|> fieldAssign) fieldSepP .>> pstring "|}"
                            |>> EAnonRecord))))
    )
    |>> mkExpr
    .>> ws

let private recordLit =
    spanned (
        pchar '{'
        >>. ws
        >>. (keywordFieldGuard
             <|> choice [ // the consumed-separator law's record instance
                 // [D:arm-commit]: the literal commits on its head
                 // (`ident =`, not `==`) — a deep field failure reports
                 // at its own site instead of rewinding the whole literal
                 // into the update alternative's shallower dump
                 attempt (lookAhead (identSpanned .>> str_ws "=" .>> notFollowedBy (pchar '=')))
                 >>. (sepBy1 fieldAssign fieldSepP .>> pchar '}')
                 |>> ERecord
                 // `{ expr }` with no `with` is an unambiguous shape
                 // with a nameable repair — first-reached teaching
                 // beats the expecting-list [D:label-leaks]
                 (updateSource
                  .>> (keyword "with"
                       <|> (getPosition .>> followedBy (pchar '}')
                            >>= fun p ->
                                failFatallyAt
                                    p
                                    (teach
                                        Codes.recordShape
                                        "a record update needs 'with' — { r with field = v }; to group an expression, use parentheses"))))
                 .>>. sepBy1 updateAssign fieldSepP
                 .>> pchar '}'
                 |>> EUpdate
             ])
    )
    |>> mkExpr
    .>> ws

let private dotdot = pstring ".." .>> ws

// Range endpoints/steps are simple expressions only (literals, idents, field
// access, parenthesized anything) — reject-rather-than-guess. The attempt on
// fieldSuffix keeps the first dot of '..' out of field-access parsing. The
// negative-literal form predates general prefix minus [D:prefix-minus] and stays:
// range steps allow the spaced form ([10.. -1 ..1]) that adjacency rejects.
// rangeTerm is a forward ref: it needs atom, which needs listLit.
// complex endpoints are refused by design; both refusal sites name the
// repair [D:range-endpoint-teach]
let private rangeEndpointMsg =
    "a range endpoint is a literal, a name or a field access — parenthesize a computed one, as in [(n - 1) .. (-m)]"

let private negIntLit =
    spanned (
        getPosition .>> pchar '-'
        >>= (fun at -> many1Satisfy isDigit <|> failFatallyAt at rangeEndpointMsg)
        >>= fun digits ->
            match System.Int64.TryParse("-" + digits) with
            | true, n -> preturn (EInt n)
            // not anchored [D:anchor-before-read]: seeking to the '-' would
            // drop the fatal into the unary-minus operator's contested spot
            // and merge its expecting-list — a message-domination finding,
            // coupled to that separate class; the clean message wins here
            | false, _ -> failFatally $"int literal out of range (64-bit): -{digits}"
    )
    |>> mkExpr
    .>> ws

let private rangeTerm, private rangeTermRef =
    createParserForwardedToRef<Expr, unit>()

// Fail the range probe fast on a list/record opener [D:range-probe]:
// a range endpoint is never `[`/`{`, so committing to the list path
// here is safe — and it stops rangeTerm from descending into nested
// brackets that the backtrack would then re-parse (O(2^n) on `[[[…]]]`).
// the probe's other doubling faces [D:range-probe]: a paren group or an
// interpolation at the element's head is parsed by the probe and again
// by the element loop when no `..` follows — O(2^n) on `[([(…)])]`. A
// quote-aware look past that first atom (its matching `)`, or the
// string's close), its `.field` tail and the whitespace decides whether
// a `..` is there at all; only then does the probe run. An extent the
// look cannot settle (a `$(` sigil, an unbalanced group) runs the probe
// as before. Consuming nothing and failing with no message, it merges
// exactly as the opener guard does.
let private rangeProbeAhead: Parser<unit, unit> =
    fun stream ->
        let c = stream.Peek()

        if c <> '(' && c <> '$' then
            Reply(())
        else
            let rest = stream.PeekString(int (stream.IndexOfLastCharPlus1 - stream.Index))

            let atomEnd =
                if c = '(' then
                    let struct (_, e) =
                        Scan.foldOutsideStrings
                            (fun (struct (d, e)) i ch ->
                                if e >= 0 then
                                    struct (d, e)
                                elif ch = '(' then
                                    struct (d + 1, e)
                                elif ch = ')' then
                                    (if d = 1 then struct (0, i + 1) else struct (d - 1, e))
                                else
                                    struct (d, e))
                            (struct (0, -1))
                            rest

                    e
                elif rest.Length > 1 && rest[1] = '"' then
                    // the first code character after the opener is past the string
                    Scan.foldOutsideStrings
                        (fun e i _ ->
                            if e >= 0 then e
                            elif i > 0 then i
                            else e)
                        -1
                        rest
                else
                    -1

            if atomEnd < 0 then
                Reply(())
            else
                let mutable j = atomEnd

                let skipWs () =
                    while j < rest.Length && (rest[j] = ' ' || rest[j] = '\t') do
                        j <- j + 1

                skipWs ()

                while j + 1 < rest.Length && rest[j] = '.' && isIdentStart rest[j + 1] do
                    j <- j + 1

                    while j < rest.Length && isIdentCont rest[j] do
                        j <- j + 1

                    skipWs ()

                if j + 1 < rest.Length && rest[j] = '.' && rest[j + 1] = '.' then
                    Reply(())
                else
                    Reply(ReplyStatus.Error, NoErrorMessages)

let private rangeBody =
    notFollowedBy (anyOf "[{")
    >>. rangeProbeAhead
    >>. attempt (rangeTerm .>> dotdot)
    .>>. rangeTerm
    .>>. opt (dotdot >>. rangeTerm)
    >>= fun ((a, b), c) ->
        let start, step, stop =
            match c with
            | Some stop -> a, b, stop
            | None -> a, { Kind = EInt 1L; Span = a.Span }, b

        match step.Kind with
        // anchor on the step, not the range's end [D:anchor-before-read]
        | EInt 0L -> failFatallyAtCol step.Span.Start.Col "range step is zero"
        | _ -> preturn (start, step, stop)

// [a..s..b] is pure sugar for Seq.range a s b; [a; b; c] stays an eager list.
let private buildBracket (content, span) : Expr =
    match content with
    | Choice1Of2(start, step, stop) -> Desugar.rangeExpr span start step stop
    | Choice2Of2 items -> { Kind = EList items; Span = span }

let private listLit =
    spanned (
        pchar '['
        >>. ws
        >>. choice [
            rangeBody
            .>> (pchar ']' <?> "']' (complex range endpoints need parentheses: [a..(f x)])")
            |>> Choice1Of2
            sepBy commaExpr fieldSepP
            .>> (pchar ']'
                 <|> (getPosition .>> followedBy (pstring "..")
                      >>= fun at -> failFatallyAt at rangeEndpointMsg))
            |>> Choice2Of2
        ]
    )
    |>> buildBracket
    .>> ws

let private interpChar =
    choice [
        many1Satisfy (fun c -> c <> '"' && c <> '\\' && c <> '{' && c <> '}')
        escapedChar
    ]

// inside an interpolation hole [D:anchor-before-read]: a stray '\' at
// expression level produced a dump a reader turned into a false rule
// ("strings are not allowed inside holes" — PLAN-dx-review D3); weir
// has no expression-level escape, so the char can teach directly
let private inHole = new System.Threading.ThreadLocal<bool>(fun () -> false)

let private holeExpr: Parser<Expr, unit> = withTL inHole true expr

let private interpPart =
    choice [
        pstring "{{" >>% IStr "{"
        pstring "}}" >>% IStr "}"
        pchar '{' >>. ws >>. holeExpr .>> pchar '}' |>> IExpr
        many1Strings interpChar |>> IStr
    ]

let private interpLit =
    followedBy (pstring "$\"") >>. getPosition
    >>= fun opener ->
        spanned (
            pstring "$\"" >>. many interpPart .>> (pchar '"' <|> unclosed opener "$\"" "\"")
            |>> EInterp
        )
        |>> mkExpr
        .>> ws

// the raw interpolated literal [D:interp-raw]: escapes off, holes on —
// a backslash is a backslash, a bare " (or "") is content, `{` opens a
// hole. No brace escape exists (raw means no escapes): a literal brace
// belongs to the ordinary $"..." form, and the {{ attempt teaches.
// Reopened from the no-interpolated-raw park on its own stated trigger
// (raw-with-splice receipts). Single-line, like every string kind.
let private interpRawPart =
    choice [
        lookAhead (pstring "{{") >>. getPosition
        >>= fun p ->
            failFatallyAt
                p
                (teach
                    Codes.literal
                    "a literal brace has no spelling in a raw interpolated string — use the ordinary $\"…\" form ({{ escapes there)")
        pchar '{' >>. ws >>. expr .>> pchar '}' |>> IExpr
        attempt (pstring "\"\"" .>> notFollowedBy (pchar '"')) >>% IStr "\"\""
        attempt (pchar '"' .>> notFollowedBy (pstring "\"\"")) >>% IStr "\""
        many1Satisfy (fun c -> c <> '"' && c <> '{' && c <> '\n' && c <> '\r') |>> IStr
    ]

let private interpRawLit =
    followedBy (pstring "$\"\"\"") >>. getPosition
    >>= fun opener ->
        spanned (
            pstring "$\"\"\"" >>. many interpRawPart
            .>> (pstring "\"\"\"" <|> unclosed opener "$\"\"\"" "\"\"\"")
            |>> EInterp
        )
        |>> mkExpr
        .>> ws

// $@"…" does not exist — one raw interpolated spelling [D:interp-raw]
// (two spellings for one capability is what this project removes)
let private dollarAtTeach: Parser<Expr, unit> =
    lookAhead (pstring "$@\"") >>. getPosition
    >>= fun p ->
        failFatallyAt
            p
            (teach
                Codes.literal
                "no $@\"…\" — the raw interpolated spelling is $\"\"\"…\"\"\" (escapes off, {holes} on)")

// Command-mode sigils: explicit, delimited guest entry for command
// chains in expression position. Interior grammar is identical to a
// statement-level chain (cmdLine — same segments, splices, pipes,
// | complete, bareword heads incl. command-callables; the sigil makes
// the intent unambiguous, unlike the bare let-RHS which excludes
// builtins). $(chain) captures the value.
// [D:env-sugar-layers]: sigils take an optional env slot between glyph
// and paren — $e(...), e : seq<EnvVar>, applied to every
// spawn in the interior chain (segments and | complete alike, threaded
// at construction). The ident must be glued to both glyph and paren;
// with a space the parse falls back ($name splice, plain paren).
let mutable private sigilChainImpl: Expr option -> Parser<Expr, unit> =
    fun _ -> ifail "sigilChain not initialized"

let private sigilChain (envO: Expr option) : Parser<Expr, unit> =
    fun stream -> (sigilChainImpl envO) stream

// value-headed pipelines [D:value-headed-pipe]: after an expression, a
// bare `|` whose head resolves external feeds the value as stdin
// (`snips | sha256sum` ≡ `snips |> feed "sha256sum" []`). A known/library
// head keeps the barePipeHint teaching. Forward-declared (needs the
// command grammar below); set after cmdLineWith.
let mutable private valueHeadedTailImpl: Expr -> Parser<Expr, unit> =
    fun _ -> ifail "valueHeadedTail not initialized"

let private valueHeadedTail (lhs: Expr) : Parser<Expr, unit> =
    fun stream -> (valueHeadedTailImpl lhs) stream

// the RHS of `| and` / `| or` [D:cmd-chaining]: a full command line, so
// the chain is right-associative and the left of an `or` is always a
// single command segment. Forward-declared — needs the command grammar
// below; set after cmdLineWith.
let mutable private cmdChainRhsImpl: bool -> Parser<Expr, unit> -> Expr option -> Resolver -> Parser<Expr, unit> =
    fun _ _ _ _ -> ifail "cmdChainRhs not initialized"

let private cmdChainRhs bh ap se r : Parser<Expr, unit> =
    fun stream -> (cmdChainRhsImpl bh ap se r) stream

// after seqExpr, either a value-headed pipeline or the barePipeHint
// (which fatals on a bare `|` into an expression, else passes)
let private pipeOrHint (lhs: Expr) : Parser<Expr, unit> =
    valueHeadedTail lhs <|> (barePipeHint >>% lhs)

let private sigilOpen (glyph: char) : Parser<Expr option, unit> =
    attempt (
        pchar glyph >>. spanned (opt rawWord) .>> pchar '('
        |>> fun (nameO, span) -> nameO |> Option.map (fun n -> { Kind = EVar n; Span = span })
    )

let private exitCodeSpine = Desugar.exitCodeSpine
let private chainReifier = Desugar.chainReifier
// a weir name heading a `$( )` (`let date = 3` then `$(date)`, the
// builtin `ls`): the command grammar refuses it, and the refusal names
// the two spellings that run a program [D:directive-diagnostic]
let private sigilKnownHead: Parser<Expr, unit> =
    lookAhead (
        getPosition .>>. many1Satisfy2 isIdentStart isIdentCont
        .>> notFollowedBy (pchar '.')
    )
    >>= fun (at, w) ->
        let r = ambientResolver.Value

        if r.IsKnown w && not (keywords.Contains w) then
            // consume the word so the fatal clears the competing expectations
            many1Satisfy isIdentCont
            >>. failFatallyAt
                    at
                    (teachF
                        Codes.shadowedCommand
                        $"'{w}' is a weir name, not a program — $(…) runs a program and captures its output; call {w} as weir code — `({w} …)`, without the `$` — or write $(^{w} …) for a program of that name")
        else
            fail "not a known head"

let private captureSigil =
    spanned (
        sigilOpen '$'
        >>= fun envO ->
            ws >>. (sigilChain envO <|> sigilKnownHead)
            >>= fun chain ->
                (if exitCodeSpine chain then
                     failFatally (
                         teach
                             Codes.formPosition
                             "exitCode streams; $() captures — use '| complete' inside $() and read .exitCode, or move the exitCode chain to a let RHS"
                     )
                 else
                     preturn chain)
                .>> (pchar ')'
                     <?> "')' — close the sigil on this line, or bind with 'let x = <command>' at statement level")
    )
    |>> (fun (chain, span) ->
        // the capture assertion survives to the statement gate
        // [D:district-retirement]: $() never arms, in any position
        {
            Kind = ECapture { chain with Span = span }
            Span = span
        })
    .>> ws

// prefix minus [D:prefix-minus] — F#'s adjacency rule: `-` is prefix
// when the previous char cannot end an operand (start, space, `(`,
// `[`, `{`, `=`, ...) and the operand is glued to the glyph. In an
// application chain `f -1` means `f (-1)`; `x-1` and `x - 1` stay
// infix. Desugars to `0 - e` for an int literal, else to a once-bound
// `n - n - n` [D:prefix-minus-typed], so typing and eval are untouched.
let private postfixAtomFwd, private postfixAtomFwdRef =
    createParserForwardedToRef<Expr, unit>()

let private negAtom =
    attempt (
        // the trailing '-': `--` is one operator token in F# (unknown,
        // rejected) — prefix minus never rides a preceding minus, which
        // also keeps `tool --flag` lines parse-failing into the
        // missing-command diagnosis instead of silently typechecking
        previousCharSatisfiesNot (fun c ->
            Char.IsLetterOrDigit c
            || c = '_'
            || c = ')'
            || c = ']'
            || c = '}'
            || c = '"'
            || c = '\''
            || c = '-')
        >>. getPosition
        .>> pchar '-'
        .>> notFollowedBy (anyOf " \t>")
    )
    // the attempt covers only the prefix detection [D:anchor-before-read]:
    // once committed to prefix-minus the operand parses outside it, so a
    // failing operand (an out-of-range literal) propagates its fatal
    // instead of being swallowed by the attempt (a fatal inside an attempt
    // is not a fatal) and merged into a dump
    >>= fun p ->
        // `--` has no reading [D:double-minus-teach]: the second `-` can
        // never start a prefix minus (it follows a `-`), so without this
        // the operand fails into an expected-token dump
        (followedBy (pchar '-')
         >>. failFatallyAt
                 p
                 (teach
                     Codes.foreignForm
                     "'--' is not an operator (weir has no decrement) — to negate a negative, parenthesize: -(-x); a command flag belongs on a command line, not in an expression"))
        <|>
        // Int64.MinValue's magnitude has no positive literal, so the 0 - e
        // desugar cannot spell it; F# reads `-9223372036854775808` as one
        // literal and so does weir
        // a silent gate: the special case must never surface as an
        // expected token in a message (`--5` would list it)
        (attempt (
            silentGate (fun stream -> stream.Match "9223372036854775808")
            >>. pstring "9223372036854775808"
            >>. notFollowedBy (satisfy (fun c -> Char.IsLetterOrDigit c || c = '_'))
            >>. notFollowedBy (pchar '.' >>. satisfy isDigit)
         )
         >>. getPosition
         .>> ws
         |>> fun e -> {
             Kind = EInt Int64.MinValue
             Span = { Start = pos p; End = pos e }
         })
        <|> (postfixAtomFwd
             |>> fun e ->
                 let span = { Start = pos p; End = e.Span.End }

                 // fold into the literal for the non-int scalars [D:floats]:
                 // the 0 - e desugar would mix types (0 is an int); -0.0
                 // normalizes at construction, the literal included
                 match e.Kind with
                 | EFloat f -> {
                     Kind = EFloat(if f = 0.0 then 0.0 else -f)
                     Span = span
                   }
                 | EDur n -> { Kind = EDur(-n); Span = span }
                 | ESize b -> { Kind = ESize(-b); Span = span }
                 | EInt _ -> {
                     Kind = EBinOp("-", { Kind = EInt 0L; Span = e.Span }, e)
                     Span = span
                   }
                 // any other operand negates in its own type [D:prefix-minus-typed]:
                 // `n - n - n` is `-n` exactly for int, Duration, Size and the
                 // finite floats, without an int 0 pinning the type; bound once
                 // so the operand evaluates once
                 | _ ->
                     let v = { Kind = EVar "|neg"; Span = e.Span }

                     let sub a b = {
                         Kind = EBinOp("-", a, b)
                         Span = span
                     }

                     {
                         Kind = ELet("|neg", e.Span, e, sub (sub v v) v)
                         Span = span
                     })

// Depth guard [D:depth-guard]: unbounded expression depth blows the
// native stack — the recursive-descent parser on deep nesting (parens/
// brackets), and check/eval's tree-walk on a deep left-spine (a long
// `a + a + …` chain parses shallow but builds a deep AST). One ceiling,
// two enforcement points: `deepen` stops nesting during the parse
// (before the parser itself overflows); the post-parse gate in
// parseLineFull catches the spine. The limit sits far above any real
// program (corpus max nesting is ~11) and well below the crash floor
// (~6000). "Margin for smaller stacks" cannot be a constant — macOS
// test-host threads overflowed at ~420 of the 500 — so deepen also
// probes the actual stack; the ceiling bounds cost, the probe bounds
// the resource, and capacity between them is platform-dependent by
// design [D:depth-guard].
let private maxDepth = 500

let private parseDepth = new System.Threading.ThreadLocal<int>(fun () -> 0)

// Thrown past FParsec's error protocol [D:depth-guard]: a failFatally
// here gets swallowed by the surrounding attempt/choice backtracking
// (a shallower "expecting expression" wins the merge); an exception
// unwinds straight to parseLineFull with the exact position and
// message. Only fires above the ceiling, which no legitimate program
// reaches, so it never perturbs a real parse.
exception private DepthExceeded of Pos

// the stack probe only engages past a shallow floor: depth <= 64
// cannot overflow even the 512KB macOS test-host stack (it died at
// ~420 of 500), and probing on every shallow attempt made long flat
// spines pay 10x for the guards on the opp's term alternatives
let private stackProbeFloor = 64

let private deepen (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        parseDepth.Value <- parseDepth.Value + 1

        try
            if
                parseDepth.Value > maxDepth
                || (parseDepth.Value > stackProbeFloor
                    && not (System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()))
            then
                raise (DepthExceeded(pos stream.Position))
            else
                p stream
        finally
            parseDepth.Value <- parseDepth.Value - 1

// a block's continuation is width, not depth [D:block-width]: the body
// after a `let … in` parses at its binder's depth, so a long block never
// meets the ceiling. The stack probe still guards it unconditionally —
// the counter no longer climbs past the probe floor here.
let private undeepen (p: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream ->
        if not (System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()) then
            raise (DepthExceeded(pos stream.Position))

        parseDepth.Value <- parseDepth.Value - 1

        try
            p stream
        finally
            parseDepth.Value <- parseDepth.Value + 1

// [for p in xs -> e] — forward-declared: the comprehension needs the
// pattern grammar, which is defined after atom [D:for-do]
let private comprehensionLit, private comprehensionLitRef =
    createParserForwardedToRef<Expr, unit>()

// a leading '.' before a digit is the .5 spelling [D:floats]: teach
// the full form (attempted after intLit — digits-first literals never
// reach it; `_.name` and command paths live in other grammars)
let private holeBackslashTeaching: Parser<Expr, unit> =
    fun stream ->
        if inHole.Value && stream.Peek() = '\\' then
            (getPosition
             >>= fun at ->
                 failFatallyAt
                     at
                     (teach Codes.literal "'\\' is not an escape here — a quote needs none inside an interpolation hole"))
                stream
        else
            (ifail "not a hole backslash") stream

// a `~` in an expression is not the home directory [D:tilde]: only a
// command word expands it, so teach the expression spelling instead of
// the generic expecting-list (the block-body `cd ~` reaches here, where
// cd is the ordinary string -> string function)
let private tildeTeaching: Parser<Expr, unit> =
    onHead '~' (pchar '~')
    // `~x` too: no expression reading starts with `~`
    <| teachAt
        (pchar '~')
        (teach
            Codes.foreignForm
            "'~' is the home directory only in a command line — in an expression, Path.home () is the home path ($\"{Path.home ()}/…\" for one below it)")

// C negation `!x` in an expression teaches weir's word [D:left-to-right-ops]
let private bangNegationTeaching: Parser<Expr, unit> =
    onHead '!' (pchar '!')
    <| (attempt (
            getPosition
            .>> pchar '!'
            .>> followedBy (many1Satisfy2 isIdentStart isIdentCont)
        )
        >>= fun at -> failFatallyAt at (teach Codes.foreignForm "weir has no `!` negation — write `not x`"))

let private dotFloatTeaching =
    onHead '.' (pchar '.')
    <| (attempt (getPosition .>> pchar '.' .>> lookAhead (satisfy System.Char.IsDigit))
        >>= fun at -> failFatallyAt at "float literals need a digit before the point (write 0.5)")

// `try` is a form after `|>` (a term, tried before atoms); as an argument
// it is misplaced — teach the form [D:try-form]
let private tryAtomTeaching: Parser<Expr, unit> =
    onHead 't' (pstring "try")
    <| attempt (
        getPosition
        .>> pstring "try"
        .>> notFollowedBy (satisfy (fun c -> isIdentCont c || c = '-'))
    )
    >>= fun at ->
        failFatallyAt
            at
            (teach
                Codes.formPosition
                "'try' goes after a pipeline: `<expr> |> try` gives an Option (None if it failed), `<expr> |> try result` a Result with the error message")

// `orFail` after `|>` is a form (a term, tried before atoms) and after
// a command's `|` a reifier; as an argument it is misplaced [D:orfail-form]
let private orFailAtomTeaching: Parser<Expr, unit> =
    onHead 'o' (pstring "orFail")
    <| attempt (getPosition .>> pstring "orFail" .>> notFollowedBy (satisfy isIdentCont))
    >>= fun at ->
        failFatallyAt
            at
            (teach
                Codes.formPosition
                "'orFail' goes after a pipeline: `<expr> |> orFail` unwraps a Result or an Option and raises on Error/None (`|> orFail \"msg\"` adds your message); after a command, `<command> | orFail \"msg\"`")

// the grammar's atom — the error oracle [D:parse-fast-path]: this
// choice, in this order, produces every atom failure (its merged
// Expecting list reaches users verbatim), so it is never reordered
let private atomChoice =
    choice [
        attrsRejectHere >>% Unchecked.defaultof<Expr>
        negAtom
        intLit
        dotFloatTeaching
        holeBackslashTeaching
        tildeTeaching
        bangNegationTeaching
        tripleLit
        verbatimLit
        strLit
        dollarAtTeach
        interpRawLit
        interpLit
        captureSigil
        envAtom
        unitLit
        opValue
        parens
        anonRecordLit
        recordLit
        comprehensionLit
        listLit
        tryAtomTeaching
        orFailAtomTeaching
        wordAtom
    ]

// the atom dispatch [D:parse-fast-path]: the next character names the
// one alternative that can succeed — the oracle's first tokens are
// disjoint per character, and every alternative ahead of the chosen
// one fails cleanly on it. Only a success is returned; any failure
// rewinds and replays the unchanged oracle, so the error (and its
// Expecting list) is always the grammar's. Only alternatives that never
// descend back into the atom take this path: an opener, a sigil, an
// interpolation or a prefix minus would parse its interior once here
// and again in the replay, doubling per nesting level.
let private atomDispatch (stream: CharStream<unit>) : Parser<Expr, unit> =
    let c = stream.Peek()

    if isIdentStart c then
        wordAtom
    elif isDigit c then
        intLit
    elif c = '"' then
        if stream.Match "\"\"\"" then tripleLit else strLit
    elif c = '@' && stream.Peek 1 = '"' then
        verbatimLit
    else
        Unchecked.defaultof<_>

let private atom: Parser<Expr, unit> =
    deepen (fun stream ->
        let p = atomDispatch stream

        if obj.ReferenceEquals(p, null) then
            atomChoice stream
        else
            let state = stream.State
            let reply = p stream

            if reply.Status = Ok then
                reply
            else
                if state.Tag <> stream.StateTag then
                    stream.BacktrackTo state

                atomChoice stream)

let private fieldSuffix = pchar '.' >>. spanned rawWord .>> ws

let private indexDesugar = Desugar.indexDesugar
let private fromEndIndexDesugar = Desugar.fromEndIndexDesugar

// the block forms sit among the opp's term alternatives, tried and
// failed on every term of a flat spine — the guard engages only when
// the form's keyword is actually ahead, so a failing alternative pays
// one cheap lookahead, not the ThreadLocal/try cost [D:depth-guard]
let private deepenAfter (kws: string list) (p: Parser<'a, unit>) : Parser<'a, unit> =
    let ahead = choice (kws |> List.map (fun k -> followedBy (pstring k)))
    ahead >>. deepen p

// index interiors nest without re-entering atom (a[a[…]]) — a named
// deepen node so every recursive cycle routes through the guard
// [D:depth-guard]
let private indexExpr = deepen expr

type private Suffix =
    | SSlice of Expr option * Expr option * bool * bool * Pos
    | SField of string * Span
    | SIndex of bool * Expr * Pos

let private postfixAtom =
    // one suffix step; the chain is a loop, not recursion — a long
    // field chain (a.b.b.…) must not grow the parser stack
    // [D:depth-guard]

    // xs[a..b], xs[..b], xs[a..], xs[..], and the from-end `^` bounds
    // xs[^2..], xs[..^1], xs[^3..^1] [D:range-slicing]. A bound is an
    // optional `^` (from the end) then an index expr; `..` is not an
    // expr, so an absent bound is an open end.
    let bound =
        opt (attempt (opt (pchar '^') .>>. indexExpr) |>> fun (caret, e) -> (e, caret.IsSome))

    let sliceNext =
        attempt (
            pchar '[' >>. ws >>. bound .>> str_ws ".." .>>. bound .>> pchar ']' .>>. here
            .>> ws
            |>> fun ((loB, hiB), endP) ->
                let split (b: (Expr * bool) option) =
                    match b with
                    | Some(e, c) -> Some e, c
                    | None -> None, false

                let lo, loEnd = split loB
                let hi, hiEnd = split hiB

                SSlice(lo, hi, loEnd, hiEnd, endP)
        )

    let spacedBracket: Parser<Suffix, unit> =
        attempt (ifail "whitespace before [ means application")

    // xs.[i] — F# 5's indexer spelling; the same muscle-memory
    // population the while/return/try reservations serve
    let dotBracketGuard =
        onHead '.' (pchar '.')
        <| attempt (getPosition .>> pchar '.' .>> followedBy (pchar '['))
        >>= fun at -> failFatallyAt at (teach Codes.foreignForm "weir indexes without the dot: xs[i], not xs.[i]")

    let fieldNext = attempt fieldSuffix |>> SField

    let indexNext =
        attempt (
            pchar '[' >>. ws >>. opt (pchar '^') .>>. indexExpr .>> pchar ']' .>>. here
            .>> ws
            |>> fun ((caret, idx), endP) -> SIndex(caret.IsSome, idx, endP)
        )

    // the guards lead: dotBracketGuard detects xs.[i] (fatal teach),
    // sliceNext the `..` forms (incl. `^` from-end bounds), indexNext
    // the single index (incl. `^n` from-end)
    let immediateSuffix = dotBracketGuard <|> sliceNext <|> fieldNext <|> indexNext
    let spacedSuffix = dotBracketGuard <|> spacedBracket <|> fieldNext <|> spacedBracket

    let applySuffix (target: Expr) (suffix: Suffix) : Expr =
        match suffix with
        | SSlice(lo, hi, loEnd, hiEnd, endP) -> {
            Kind = ESlice(target, lo, hi, loEnd, hiEnd)
            Span = {
                Start = target.Span.Start
                End = endP
            }
          }
        | SField(name, fspan) -> {
            Kind = EField(target, name, fspan)
            Span = Span.union target.Span fspan
          }
        | SIndex(true, idx, endP) -> fromEndIndexDesugar target idx endP
        | SIndex(false, idx, endP) -> indexDesugar target idx endP

    let suffixes (target: Expr) : Parser<Expr, unit> =
        fun stream ->
            let mutable cur = target
            let mutable bad = Reply(cur)
            let mutable failedHard = false
            let mutable go = true

            while go do
                let tag = stream.StateTag

                let immediate =
                    int stream.Line = cur.Span.End.Line && int stream.Column = cur.Span.End.Col

                let r = (if immediate then immediateSuffix else spacedSuffix) stream

                if r.Status = Ok then
                    cur <- applySuffix cur r.Result
                elif stream.StateTag = tag then
                    // clean no-progress failure: the chain ends here
                    go <- false
                else
                    // consumed input or fatal: propagate the reply
                    bad <- Reply(r.Status, r.Error)
                    failedHard <- true
                    go <- false

            if failedHard then bad else Reply(cur)

    atom
    >>= fun target ->
        suffixes target
        |>> fun applied ->
            match target.Kind with
            | EVar "_" when applied <> target -> {
                Kind = ELambda("_", target.Span, applied)
                Span = applied.Span
              }
            | _ -> applied

rangeTermRef.Value <-
    choice [
        negIntLit
        atom .>>. many (attempt fieldSuffix)
        |>> fun (target, fields) ->
            fields
            |> List.fold
                (fun t (name, fspan) -> {
                    Kind = EField(t, name, fspan)
                    Span = Span.union t.Span fspan
                })
                target
    ]

postfixAtomFwdRef.Value <- postfixAtom

// the anonymous shape's field-list parser is set after tySyn and
// fieldNameDecl exist (forward ref, as sigilChain does)
// [D:anon-records]
let private anonShape, private anonShapeRef =
    createParserForwardedToRef<(string * Ty) list, unit>()

// `Env.load {| … |}` / `Args.load {| … |}` [D:env-inline-type]: the one
// expression position an anonymous TYPE takes. The shape passes as its
// canonical name — the name IS the type [D:anon-records], registered
// through the pending table like a nested shape — so the checker's
// named-record arm validates it unchanged. Commits on `{| name :` or
// `{| [<` (the attribute teaching); a `{| name = …` literal falls
// through to the ordinary argument.
let private isLoadHead (e: Expr) =
    match e.Kind with
    | EField({ Kind = EVar("Env" | "Args") }, "load", _) -> true
    | _ -> false

let private loadShapeArg: Parser<Expr, unit> =
    attempt (
        lookAhead (
            pstring "{|"
            >>. ws
            >>. ((pstring "[<" >>% ()) <|> (identSpanned >>. ws >>. skipChar ':'))
        )
    )
    >>. spanned anonShape
    |>> fun (fields, span) ->
        let n = anonRecordName fields
        pushAnonDef n fields
        { Kind = EVar n; Span = span }

// a text block after an application is a trailing argument
// [D:arm-blocks]: its content would end mid-call, so teach the pipe
let private blockArgGuard: Parser<unit, unit> =
    (getPosition
     .>> attempt (
         (pstring "$$<<<" <|> pstring "$<<<" <|> pstring "<<<")
         .>> followedBy (pstring sibSepStr)
     )
     >>= fun at ->
         failFatallyAt
             at
             (teach
                 Codes.formPosition
                 "a text block cannot be a trailing argument — start the value with the block (`let body = <<<`, or `<<<` on its own line) and pipe it on the line that closes it: `|> File.write path`"))
    <|> preturn ()

// a `fun` after an application is a lambda argument written without its
// parentheses [D:lambda-parens]: the parentheses are what end the
// lambda, so there is no form without them
let private bareLambdaArgGuard: Parser<unit, unit> =
    fun stream ->
        if stream.Peek() <> 'f' then
            Reply(())
        else
            ((getPosition
              .>> attempt (
                  pstring "fun"
                  .>> notFollowedBy (satisfy isIdentCont)
                  .>> followedBy (anyOf " \t(_")
              )
              >>= fun at ->
                  failFatallyAt
                      at
                      (teach
                          Codes.formPosition
                          "a lambda argument is written in parentheses — `xs |> Seq.map (fun x -> …)`; a body that runs over several lines stays inside them, and the `)` ends it"))
             <|> preturn ())
                stream

// one small frame per nesting level, as before the guard
// [D:depth-stack-probe]: the guard and the fold run in their own frame
// after the atoms return, off the recursion path; the guard's no-op
// error never merges into the chain's
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private finishAppChain (stream: CharStream<unit>) (negHead: bool) (reply: Reply<Expr list>) : Reply<Expr> =
    let guard = (blockArgGuard >>. bareLambdaArgGuard) stream

    if guard.Status <> ReplyStatus.Ok then
        Reply(guard.Status, guard.Error)
    else
        Reply(ReplyStatus.Ok, Desugar.appChainOf negHead (List.head reply.Result) (List.tail reply.Result), reply.Error)

let private appChain: Parser<Expr, unit> =
    let atoms =
        postfixAtom
        >>= fun head ->
            if isLoadHead head then
                // `Env.load Box<int>` [D:load-generic-instance]: a generic
                // instance would read as `Box < int > …`; the boundary takes
                // monomorphic records only, so teach that instead
                let who =
                    match head.Kind with
                    | EField({ Kind = EVar m }, _, _) -> $"{m}.load"
                    | _ -> "load"

                (attempt (
                    getPosition
                    .>>. lookAhead (
                        many1Satisfy2 Char.IsUpper isIdentCont
                        .>> pchar '<'
                        .>> ws
                        .>> satisfy (fun c -> Char.IsLetter c || c = '\'')
                    )
                 )
                 >>= fun (at, name) ->
                     failFatallyAt
                         at
                         (teachF
                             Codes.adapterSlot
                             $"{who} needs a monomorphic record; '{name}' is generic — declare a concrete record with the field types filled in and load that"))
                <|> preturn ()
                >>. opt loadShapeArg
                .>>. many postfixAtom
                |>> fun (shape, rest) -> head :: (Option.toList shape @ rest)
            else
                many postfixAtom |>> fun rest -> head :: rest

    fun stream ->
        let negHead = stream.Peek() = '-'
        let reply = atoms stream

        if reply.Status = ReplyStatus.Ok then
            finishAppChain stream negHead reply
        else
            Reply(reply.Status, reply.Error)

// Binder patterns [D:pattern-binders]: params are plain
// idents, `()`, or parenthesized irrefutable patterns (F# also requires
// the parens in param position). Refutability is a check-time error.
let private binderParam, private binderParamRef =
    createParserForwardedToRef<Pattern, unit>()

// let-binder: a full pattern, bare commas allowed at the top
// (`let x, y = ...` — the closed binder grammar makes the comma free)
let private binderPat, private binderPatRef =
    createParserForwardedToRef<Pattern, unit>()

// duplicate params reject in both sugar positions [D:fun-sugar];
// explicit nested lambdas may still shadow.
let private rejectDupParams (ps: Pattern list) =
    // a name inside a parameter's pattern counts too [D:pattern-binds-once]
    match duplicateBinder ps with
    // anchor on the second binder, not the '=' that closed the params
    // [D:anchor-before-read]
    | Some(n, span) -> failFatallyAtCol span.Start.Col $"duplicate parameter '{n}'"
    | None -> preturn ()

let private curryParams = Desugar.curryParams

// type annotations [D:type-annotations]: `(x: int)` on a parameter, `: int` before a
// binding's `=`. The type grammar is set where it is defined.
let private annotTySyn, private annotTySynRef =
    createParserForwardedToRef<Ty, unit>()

type private ParamAnnot = string * Span * Ty * Span

// `: <type>`, never the `::` of a cons pattern
let private resultAnnot: Parser<Ty * Span, unit> =
    attempt (pchar ':' .>> notFollowedBy (pchar ':')) >>. ws >>. spanned annotTySyn
    .>> ws

// a parenthesised parameter whose names carry annotations: `(x: int)`,
// `(a: int, b: string)`. One without an annotation is a pattern like any other
let private annotatedParam: Parser<Pattern * ParamAnnot list, unit> =
    attempt (
        spanned (
            str_ws "(" >>. sepBy1 (identSpanned .>>. opt resultAnnot) (str_ws ",")
            .>> pchar ')'
        )
        .>> ws
        >>= fun (elems, span) ->
            let annotations =
                elems
                |> List.choose (fun ((n, ns), annotation) -> annotation |> Option.map (fun (ty, at) -> n, ns, ty, at))

            if annotations.IsEmpty then
                ifail "no annotation — the pattern path takes it"
            else
                let vars = elems |> List.map (fun ((n, ns), _) -> { PKind = PVar n; PSpan = ns })

                match vars with
                | [ one ] -> preturn (one, annotations)
                | many -> preturn ({ PKind = PTuple many; PSpan = span }, annotations)
    )
    <|> (binderParam |>> fun p -> p, [])

// each annotated parameter is held to its type before the body is read,
// then the body to its own annotation
let private withAnnots (annotations: ParamAnnot list) (ret: (Ty * Span) option) (body: Expr) : Expr =
    let body =
        match ret with
        | Some(ty, at) -> {
            Kind = EAnnot(body, ty, at, None)
            Span = body.Span
          }
        | None -> body

    List.foldBack
        (fun (n, ns, ty, at) rest -> {
            Kind = EAnnot({ Kind = EVar n; Span = ns }, ty, at, Some rest)
            Span = rest.Span
        })
        annotations
        body

let rec private paramLeafNames (pt: Pattern) : string list =
    match pt.PKind with
    | PVar n -> [ n ]
    | PTuple pts -> pts |> List.collect paramLeafNames
    | PRecord fields -> fields |> List.map snd |> List.collect paramLeafNames
    | PCase(_, Some inner, _) -> paramLeafNames inner
    | _ -> []

let private withNames (namesOf: unit -> string list) (inner: Parser<'a, unit>) : Parser<'a, unit> =
    fun stream -> withScopeNames (namesOf () |> Set.ofList) inner stream

let private withParamNames (ps: Pattern list) (inner: Parser<'a, unit>) : Parser<'a, unit> =
    withNames (fun () -> ps |> List.collect paramLeafNames) inner

let private lambdaBody =
    // fun a b -> e desugars to nested lambdas [D:fun-sugar] — the
    // lambda-side twin of let-param sugar, same param set, same
    // curryParams, zero checker surface. The body inherits the spine
    // flag [D:multiline-lambda]: block lets in a lambda body on a
    // let-RHS spine take command RHS like any other spine position —
    // and the params extend the ambient resolver for the body, so
    // params shadow PATH exactly as let params do [D:paramful-rhs]
    getPosition
    >>= fun p ->
        (keyword "fun" >>. many1 annotatedParam
         >>= fun pps -> rejectDupParams (List.map fst pps) >>% pps
         .>> str_ws "->")
        >>= fun pps ->
            let ps = List.map fst pps

            // a lambda body is a statement body [D:lambda-lets]: it
            // grants command lets wherever it sits, as the spine does
            withParamNames ps (withExprParen false (withStmtLetCmd seqExpr))
            |>> fun body ->
                let inner = curryParams ps (withAnnots (List.collect snd pps) None body)

                {
                    inner with
                        Span = { Start = pos p; End = body.Span.End }
                }

// let f x y = e desugars to nested lambdas [D:let-param-sugar].
// Params are plain idents or () — the unit param pins its type in the
// checker (the name "()" is unforgeable through declarations); other
// pattern params stay rejected.

// every name a pattern binds [D:interior-arming]: arm bodies and for
// bodies must know their binders at parse time, or the assume resolver
// claims a binder head as a phantom command (`| t :: _ -> t` read `t`
// as an external) — the same bindings-beat-PATH extension lambda
// params and let-in names already get.
// Iterative (explicit work-stack), not recursive [D:pattern-width]: a
// recursive name walk recurses once per leaf, and the parse depth
// guard counts nesting, not leaf count — so a flat-reading but wide
// pattern (an `a :: a :: … :: _` cons chain, a long tuple) slips past
// the guard and a recursive walk would overflow the call stack. That
// is a Property-3 crash on the width axis, and the depth-graph gate
// [D:depth-coverage] is blind to it (unbounded recursion over a
// bounded-depth structure). The post-parse iterative gate does the
// same for the AST walk. Caller uses the names as a Set, so
// pop-order is immaterial.
let patLeafNames = Desugar.patLeafNames

let private withPatNames (p: Pattern) (inner: Parser<'a, unit>) : Parser<'a, unit> =
    withNames (fun () -> patLeafNames p) inner

// deepen on every block form [D:depth-guard]: their bodies nest
// through seqExpr without re-entering atom, so a chain of them
// (fun … -> fun … ->, let … in let … in) is its own depth axis
let private lambda = deepenAfter [ "fun" ] lambdaBody

let private letInBody =
    let patForm =
        attempt (
            keyword "let" >>. binderPat .>> str_ws "="
            >>= fun b ->
                match b.PKind with
                | PVar _
                | PCase(_, None, None) -> ifail "plain binder takes the ident path"
                | _ -> preturn b
        )

    choice [
        getPosition
        .>>. (patForm .>>. withLetRhsIn (seqExpr >>= pipeOrHint) .>> keyword "in")
        >>= fun (p, (binder, value)) ->
            // the pattern's names are bindings in the body, as a plain
            // let's name is — a bound name heads no command
            // [D:paramful-rhs]
            withPatNames binder (onceEach (undeepen seqExpr))
            |>> fun body -> {
                Kind = ELetPat(binder, value, body)
                Span = { Start = pos p; End = body.Span.End }
            }
        getPosition
        >>= fun p ->
            (keyword "let" >>. spanned ident .>>. many annotatedParam .>>. opt resultAnnot
             >>= fun ((n, pps), ret) -> rejectDupParams (List.map fst pps) >>% (n, pps, ret))
            .>> str_ws "="
            >>= fun ((name, nameSpan), pps, ret) ->
                let ps = List.map fst pps
                let annotated = withAnnots (List.collect snd pps) ret
                // the block-let command RHS [D:block-let-cmd]: the same
                // grammar the top-level bare RHS takes (in-stop argv, one
                // gate), live on the spine and in every statement
                // context [D:statement-lets]
                let cmdRhs: Parser<Expr, unit> =
                    fun stream ->
                        if letCmdOk.Value then
                            // a granted success memoizes its span so a
                            // later refused re-parse of the same text never
                            // teaches over the true error [D:statement-lets]
                            let off = stream.Index
                            let reply = letRhsCmd stream

                            if reply.Status = ReplyStatus.Ok then
                                grantedRhsRanges.Value.Add(struct (off, stream.Index))

                            reply
                        elif inGrantedRange stream.Index then
                            ifail "a granted route owns this RHS — backtrack artifact, no teach" stream
                        else
                            // the hardened teaching [D:statement-lets]: probe
                            // the RHS under a granted flag — a chain that
                            // parses with a reifier is a command this
                            // expression context refuses, so teach $() at
                            // the head, naming the actual context; the probe
                            // consumes nothing and fires before the
                            // expression parse, so a `--flag` argv teaches
                            // exactly like one that survives to the pipe. A
                            // reifier-free chain falls through — the
                            // interior-command element takes it.
                            let teach =
                                attempt (lookAhead (getPosition .>>. withLetCmd true letRhsCmd))
                                >>= fun (at, probed) ->
                                    match chainReifier probed with
                                    | Some reif ->
                                        failFatallyAt
                                            at
                                            ((teachF
                                                Codes.formPosition
                                                $"{exprCtxName.Value}, a command needs $(…) on a 'let' RHS — write: let {name} = $(<command> | {reif}); ")
                                             + "bare command lets belong to statement bodies (top level, if/for/match arms, within blocks)")
                                    | None -> ifail "reifier-free chain — the interior element takes it"

                            (teach <|> ifail "block-let command RHS is statement-context-only") stream

                // params shadow PATH inside their own RHS
                // [D:paramful-rhs] — the top-level rule at block-let
                // depth: without this a param heading an if-condition
                // resolved as a PATH command under check's
                // assume-resolver (bindings-beat-PATH, params included)
                let withParams (inner: Parser<Expr, unit>) : Parser<Expr, unit> = withParamNames ps inner

                // a bare `let name =` with nothing after it gets its own
                // first-reached diagnosis [D:windows-findings] — without
                // this the report was a 12-item expecting list with the
                // spine-only gate's internal label leaking underneath as
                // a false "specific" diagnosis
                (followedBy eof
                 >>. fun stream -> failFatally $"this binding has no value — give '{name}' a right-hand side" stream)
                <|> (withParams (cmdRhs <|> withLetRhsIn (seqExpr >>= pipeOrHint)) .>> keyword "in")
                >>= fun value ->
                    withAmbientName name (withExprParen false (onceEach (undeepen seqExpr)))
                    |>> fun body -> {
                        Kind = ELet(name, nameSpan, curryParams ps (annotated value), body)
                        Span = { Start = pos p; End = body.Span.End }
                    }
    ]

let private letIn = deepenAfter [ "let" ] letInBody // [D:depth-guard]

let private binOp = Desugar.binOp
let private pipeOp = Desugar.pipeOp

let private mkOpp (withPipe: bool) =
    let opp = OperatorPrecedenceParser<Expr, unit, unit>()

    if withPipe then
        opp.AddOperator(InfixOperator("|>", ws, 1, Associativity.Left, pipeOp))

    opp.AddOperator(InfixOperator("||", ws, 2, Associativity.Left, binOp "||"))
    opp.AddOperator(InfixOperator("&&", ws, 3, Associativity.Left, binOp "&&"))
    opp.AddOperator(InfixOperator("==", ws, 4, Associativity.Left, binOp "=="))
    // '=' parses and always rejects at check with the equality teaching
    // (PLAN-dx-review D3): failing the parse here buried the repair
    // under the expecting-list dump
    opp.AddOperator(InfixOperator("=", notFollowedBy (pchar '=') >>. ws, 4, Associativity.Left, binOp "="))
    opp.AddOperator(InfixOperator("<>", ws, 4, Associativity.Left, binOp "<>"))
    // C's inequality parses only to teach weir's `<>` [D:left-to-right-ops]
    opp.AddOperator(InfixOperator("!=", ws, 4, Associativity.Left, binOp "!="))
    opp.AddOperator(InfixOperator(">=", ws, 4, Associativity.Left, binOp ">="))
    opp.AddOperator(InfixOperator("<=", ws, 4, Associativity.Left, binOp "<="))
    // composition [D:composition-operators] at the pipe's level:
    // `xs |> f >> g` is `(xs |> f) >> g` (F#'s shared infix class) —
    // the idiom needs parens, `xs |> (f >> g)`. OPP's operator trie
    // keeps > / >= / >> apart.
    opp.AddOperator(InfixOperator(">>", ws, 1, Associativity.Left, binOp ">>"))
    // the reversed spellings parse only to teach the forward ones
    // [D:left-to-right-ops]: `<<` is `>>` reversed, `<|` is `|>` reversed
    opp.AddOperator(InfixOperator("<<", ws, 1, Associativity.Left, binOp "<<"))
    opp.AddOperator(InfixOperator("<|", ws, 1, Associativity.Left, binOp "<|"))
    opp.AddOperator(InfixOperator(">", ws, 4, Associativity.Left, binOp ">"))
    opp.AddOperator(InfixOperator("<", ws, 4, Associativity.Left, binOp "<"))
    opp.AddOperator(InfixOperator("+", ws, 6, Associativity.Left, binOp "+"))
    opp.AddOperator(InfixOperator("-", notFollowedBy (pchar '>') >>. ws, 6, Associativity.Left, binOp "-"))
    opp.AddOperator(InfixOperator("*", ws, 7, Associativity.Left, binOp "*"))
    opp.AddOperator(InfixOperator("/", ws, 7, Associativity.Left, binOp "/"))
    // modulo [D:modulo]: F#'s spelling at */'s level; int-only (the
    // checker's arm) and truncated (the oracle referees fidelity)
    opp.AddOperator(InfixOperator("%", ws, 7, Associativity.Left, binOp "%"))
    opp

let private opp = mkOpp true
let private segOpp = mkOpp false

let private pat, private patRef = createParserForwardedToRef<Pattern, unit>()

let private keywordWordAhead: Parser<unit, unit> =
    attempt (
        rawWord
        >>= fun w ->
            if keywords.Contains w && w <> "true" && w <> "false" then
                preturn ()
            else
                fail "not a keyword"
    )

let private patWord =
    // the keyword check dominates [D:anchor-before-read], outside the
    // word's own attempt: a keyword is never a valid pattern, so where the
    // context is committed (a match arm past its `|`, a lambda past `fun`)
    // the fatal surfaces the teaching; where an outer attempt encloses it
    // (params, destructure) it is swallowed as before — no worse.
    (attempt (spanned rawWord)
     >>= fun (w, span) ->
         if w = "true" || w = "false" then
             preturn (w, span)
         elif keywords.Contains w then
             failFatallyAtCol span.Start.Col (keywordMsg w)
         else
             preturn (w, span))
    .>> ws

// literal patterns [D:literal-patterns]: int and string pin
// the scrutinee; () is the irrefutable unit pattern
let private patLit =
    choice [
        attempt (spanned (pstring "()") .>> ws)
        |>> fun (_, span) -> { PKind = PUnit; PSpan = span }
        attempt (getPosition .>>. spanned (opt (pchar '-') .>>. many1Satisfy isDigit) .>> ws)
        >>= fun (at, ((neg, digits), span)) ->
            match System.Int64.TryParse((if neg.IsSome then "-" else "") + digits) with
            | true, n -> preturn { PKind = PInt n; PSpan = span }
            // anchor at the literal start [D:anchor-before-read]
            | false, _ -> failFatallyAt at $"int literal out of range (64-bit): {digits}"
        spanned (pstring "\"\"\"" >>. tripleBody .>> pstring "\"\"\"") .>> ws
        |>> fun (s, span) -> { PKind = PStr s; PSpan = span }
        spanned (pstring "@\"" >>. verbatimBody .>> pchar '"') .>> ws
        |>> fun (s, span) -> { PKind = PStr s; PSpan = span }
        spanned (between (pchar '"') (pchar '"') (manyStrings stringChar)) .>> ws
        |>> fun (s, span) -> { PKind = PStr s; PSpan = span }
    ]

// one-or-tuple over comma-separated patterns — shared by paren
// interiors and binder positions (was written twice)
let private commaPats =
    sepBy1 pat (str_ws ",")
    |>> function
        | [ one ] -> one
        | many -> {
            PKind = PTuple many
            PSpan = {
                Start = (List.head many).PSpan.Start
                End = (List.last many).PSpan.End
            }
          }

// a `:` after a parenthesised pattern that is no annotated name
// [D:type-annotations]: `((a, b): int)`, a pattern in a match arm
let private patAnnotationTeaching: Parser<unit, unit> =
    attempt (getPosition .>> pchar ':' .>> notFollowedBy (pchar ':'))
    >>= fun at ->
        failFatallyAt
            at
            "a type annotation goes on a parameter's name, `(x: int)` or `(a: int, b: string)`, and names a type — this is a pattern, or what follows the ':' is not a type"

let private patParens =
    between (str_ws "(") (str_ws ")") (commaPats .>> (patAnnotationTeaching <|> preturn ()))

// seq patterns [D:seq-patterns]: [] and fixed-arity [p; q]
let private patSeq =
    spanned (str_ws "[" >>. sepBy pat fieldSepP .>> pchar ']') .>> ws
    |>> fun (ps, span) ->
        match ps with
        | [] -> { PKind = PSeqNil; PSpan = span }
        | ps -> { PKind = PSeqList ps; PSpan = span }

// irrefutable record patterns [D:record-patterns]: the literal's field
// spelling (`Name = pat`, ;-separated) at a pattern position — `{` was
// a parse error in every pattern position, so the arm is unambiguous.
// {} parses and the checker refuses it (a parse-time fatal is
// swallowed by enclosing attempts [D:anchor-residue-ab]); refutability
// and duplicate fields are the checker's too (did-you-mean, spans).
let private patRecordArm =
    spanned (
        pchar '{'
        >>. ws
        >>. sepBy (identSpanned .>> str_ws "=" .>> notFollowedBy (pchar '=') .>>. pat) fieldSepP
        .>> pchar '}'
    )
    .>> ws
    |>> fun (fields, span) -> { PKind = PRecord fields; PSpan = span }

// a qualified case's `.Case` tail [D:qualified-case-patterns]: the case
// word is uppercase, so `Seq.head` after an arm stays what it was
let private qualifiedCaseWord =
    attempt (
        pchar '.' >>. identSpanned
        >>= fun (c, sp) -> if Char.IsUpper c[0] then preturn (c, sp) else pzero
    )

let private patAtom =
    choice [
        patLit
        patParens
        patSeq
        patRecordArm
        patWord
        >>= fun (w, span) ->
            if w = "_" then
                preturn { PKind = PWildcard; PSpan = span }
            elif w = "true" then
                preturn { PKind = PBool true; PSpan = span }
            elif w = "false" then
                preturn { PKind = PBool false; PSpan = span }
            elif Char.IsUpper w[0] then
                // a qualified case [D:qualified-case-patterns]
                opt qualifiedCaseWord
                |>> function
                    | Some(c, cspan) -> {
                        PKind = PCase(c, None, Some(w, span))
                        PSpan = { Start = span.Start; End = cspan.End }
                      }
                    | None -> {
                        PKind = PCase(w, None, None)
                        PSpan = span
                      }
            else
                preturn { PKind = PVar w; PSpan = span }
    ]

// a Regex binder whose groups carry types [D:regex-typed-groups]:
// `(id: int, tab)` — the one pattern position a type is written, since
// a group is text read as that type. No typed group, no claim: the
// plain binder is the pattern grammar's
let private regexGroupTy, private regexGroupTyRef =
    createParserForwardedToRef<Ty, unit>()

let private regexTypedBinder: Parser<Pattern * RegexGroup option list, unit> =
    let leaf =
        patWord
        .>>. opt (pchar ':' >>. notFollowedBy (pchar ':') >>. ws >>. spanned regexGroupTy .>> ws)

    spanned (str_ws "(" >>. sepBy1 leaf (str_ws ",") .>> pchar ')') .>> ws
    >>= fun (leaves, span) ->
        let named =
            leaves
            |> List.forall (fun ((w, _), _) -> w = "_" || (w <> "true" && w <> "false" && not (Char.IsUpper w[0])))

        if not named || leaves |> List.forall (snd >> Option.isNone) then
            fail "no typed group"
        else
            let pats =
                leaves
                |> List.map (fun ((w, sp), _) -> {
                    PKind = (if w = "_" then PWildcard else PVar w)
                    PSpan = sp
                })

            let groups =
                leaves
                |> List.map (fun (_, ty) -> ty |> Option.map (fun (t, at) -> { Written = t; At = at; Read = None }))

            let binder =
                match pats with
                | [ one ] -> { one with PSpan = span }
                | ps -> { PKind = PTuple ps; PSpan = span }

            preturn (binder, groups)

// The Regex position parses any string kind and tags it; the
// checker enforces raw-only there [D:raw-strings].
let private regexPatternLit =
    choice [
        spanned (pstring "\"\"\"" >>. tripleBody .>> pstring "\"\"\"")
        |>> fun (p, sp) -> p, sp, true
        spanned (pstring "@\"" >>. verbatimBody .>> pchar '"')
        |>> fun (p, sp) -> p, sp, true
        spanned (between (pchar '"') (pchar '"') (manyStrings stringChar))
        |>> fun (p, sp) -> p, sp, false
    ]
    .>> ws

let private patCore =
    choice [
        patLit
        patParens
        patSeq
        patRecordArm
        patWord
        >>= fun (w, span) ->
            if w = "_" then
                preturn { PKind = PWildcard; PSpan = span }
            elif w = "true" then
                preturn { PKind = PBool true; PSpan = span }
            elif w = "false" then
                preturn { PKind = PBool false; PSpan = span }
            elif w = "Regex" then
                // bespoke pattern form, literal-only [D:regex-pattern]
                choice [
                    regexPatternLit .>>. (attempt regexTypedBinder <|> (patAtom |>> fun b -> b, []))
                    |>> fun ((pat, litSpan, raw), (binder, groups)) -> {
                        PKind = PRegex(pat, litSpan, raw, binder, groups)
                        PSpan = {
                            Start = span.Start
                            End = binder.PSpan.End
                        }
                    }
                    failFatally
                        "Regex patterns take a LITERAL string; computed patterns live on the expression side (Str.isMatch / Str.rmatch)"
                ]
            elif Char.IsUpper w[0] then
                // a qualified case `A.Case` names the import whose union
                // declares it [D:qualified-case-patterns]; the checker
                // resolves the qualifier
                // a keyword ends the case (`| None when …`, `| A | B when …`):
                // it is never the payload
                opt qualifiedCaseWord .>>. opt (notFollowedBy keywordWordAhead >>. patAtom)
                |>> fun (q, arg) ->
                    let ctor, qual, headEnd =
                        match q with
                        | Some(c, cspan) -> c, Some(w, span), cspan.End
                        | None -> w, None, span.End

                    let e = arg |> Option.map (fun a -> a.PSpan.End) |> Option.defaultValue headEnd

                    {
                        PKind = PCase(ctor, arg, qual)
                        PSpan = { Start = span.Start; End = e }
                    }
            else
                preturn { PKind = PVar w; PSpan = span }
    ]

// cons is the pattern grammar's one infix: right-associative, tighter
// than comma, looser than constructor application [D:seq-patterns]
// deepen: the pattern grammar nests through parens/seq/ctor args the
// same way the expression grammar does [D:depth-guard]; the fold is
// iterative because a bare cons chain arrives as a flat list
patRef.Value <-
    deepen (
        sepBy1 patCore (str_ws "::")
        |>> fun ps ->
            match List.rev ps with
            | last :: rest ->
                rest
                |> List.fold
                    (fun t h -> {
                        PKind = PCons(h, t)
                        PSpan = {
                            Start = h.PSpan.Start
                            End = t.PSpan.End
                        }
                    })
                    last
            | [] -> failwith "sepBy1 never yields empty"
    )


binderParamRef.Value <-
    choice [
        attrsRejectHere >>% Unchecked.defaultof<Pattern>
        spanned (pstring "()") .>> ws
        |>> fun (_, span) -> { PKind = PUnit; PSpan = span }
        identSpanned |>> fun (n, span) -> { PKind = PVar n; PSpan = span }
        // a bare record pattern as a param [D:record-patterns] — the
        // plan's motivating position; parens stay legal around it
        patRecordArm
        patParens
    ]

binderPatRef.Value <- commaPats

// a qualified type name in the adapter slot [D:qualified-type-names]:
// `A.Config` names module A's type, the same spelling every type
// position takes; the checker resolves it through the import
let private adapterName (w: string) : Parser<string, unit> =
    opt (attempt (pchar '.' >>. identSpanned))
    |>> function
        | Some(m, _) -> w + "." + m
        | None -> w

// a generic record's instantiation in the slot, `B<int>`
// [D:wire-generics] — the args are the one type grammar (tySyn),
// set after it exists
let private slotTyArgs, private slotTyArgsRef =
    createParserForwardedToRef<Ty list, unit>()

// one type in the slot's Map< > wrap [D:map-values] — the one type
// grammar (tySyn), set after it exists
let private slotTy, private slotTyRef = createParserForwardedToRef<Ty, unit>()

let private slotName (w: string) : Parser<FromShape, unit> =
    opt slotTyArgs
    |>> function
        | Some args -> FromApp(w, args)
        | None -> FromName w

let private fromExpr =
    spanned (
        keyword "from" >>. ident
        // the stream cardinality word [D:wire-unions]: `from yaml stream T`
        // reads N `---` documents, each as T. Marker-local like `schema=` —
        // never a reserved identifier (the slot's names are uppercase, so
        // the lowercase word is unambiguous here)
        .>>. opt (attempt (pstring "stream" .>> notFollowedBy (satisfy isIdentCont)) .>> ws)
        .>>. opt (
            // the slot takes a record name, the narrow seq<…> wrap
            // [D:from-json-seq], or an anonymous shape `{| f: ty |}`
            // [D:anon-records] — never the general type grammar at the
            // top (tySyn is reachable only inside the shape's fields, a
            // generic name's args [D:wire-generics], and the Map< > wrap's
            // two slots [D:map-values])
            (anonShape |>> fun fs -> FromAnon fs, false)
            // `as` after the format word is the REPL directive's
            // spelling leaking into a file [D:infer-one-shot] —
            // recognized whole first so the fatal fires outside the
            // slot's attempt, like the qualified teach above
            <|> (attempt (
                     identSpanned
                     >>= fun (w, wspan) ->
                         if w = "as" then
                             preturn wspan
                         else
                             ifail "not the #infer spelling"
                 )
                 >>= fun wspan ->
                     failFatallyAtCol
                         wspan.Start.Col
                         (teach
                             Codes.adapterSlot
                             "the adapter slot takes a declared record name — 'from … as <Name>' is the REPL's #infer spelling; here, declare the type and write the name (draft it at the prompt: #infer let x = <src> |> from <fmt> as _)"))
            // a lowercase type in the slot (`int`, `seq<int>`) is a scalar
            // or builtin type, never a record [D:adapter-slot-teach]:
            // recognized whole first, so the fatal fires outside the
            // slot's attempt, as the #infer spelling's does
            // a decoded array is a list [D:list-type]: the slot says so
            <|> (attempt (
                     identSpanned
                     >>= fun (w, wspan) ->
                         if w = "seq" then
                             str_ws "<" >>% wspan
                         else
                             ifail "not the seq< > spelling"
                 )
                 >>= fun wspan ->
                     failFatallyAtCol
                         wspan.Start.Col
                         (teach
                             Codes.adapterSlot
                             "an array in the slot is written list<Name> — a decoded array is a list, in memory: `list<Pod>`, or with the record inline, `list<{| name: string |}>`"))
            <|> (attempt (
                     (identSpanned
                      >>= fun (w, wspan) ->
                          if w = "list" then
                              str_ws "<" >>. identSpanned
                              >>= fun (inner, ispan) ->
                                  if Char.IsLower inner[0] then
                                      preturn (ispan, $"'{inner}' inside list< >")
                                  else
                                      ifail "a record name inside list< >"
                          elif Char.IsLower w[0] && w <> "stream" then
                              preturn (wspan, $"'{w}'")
                          else
                              ifail "not a lowercase slot type")
                 )
                 >>= fun (sp, what) ->
                     failFatallyAtCol
                         sp.Start.Col
                         (teachF
                             Codes.adapterSlot
                             $"{what} is not a declared record name — the adapter slot takes one: declare a record that holds the data (type Doc = {{ items: list<int> }}) and write its name, or list<Name> for a list of records"))
            <|> attempt (
                identSpanned
                >>= fun (w, _) ->
                    if w = "Map" then
                        // Map<K, V> [D:map-string] [D:map-values]: both
                        // slots are the one type grammar — the checker
                        // teaches a non-string key as a declared type's
                        // does, and V is any wire-crossable type, as a
                        // Map field's is; `{| … |}` stays the slot's own
                        // anon form, a dotted name the slot's teaching
                        between
                            (str_ws "<")
                            (str_ws ">")
                            (slotTy .>> str_ws "," .>>. ((anonShape |>> FromAnon) <|> (slotTy |>> FromTy)))
                        |>> fun (k, sh) -> FromMap(k, sh), false
                    elif w = "list" then
                        between
                            (str_ws "<")
                            (str_ws ">")
                            ((anonShape |>> FromAnon)
                             <|> (identSpanned
                                  >>= fun (inner, ispan) ->
                                      if Char.IsUpper inner[0] then
                                          adapterName inner >>= slotName
                                      else
                                          fail "a record name inside list< >"))
                        |>> fun sh -> sh, true
                    elif Char.IsUpper w[0] then
                        adapterName w >>= slotName |>> fun sh -> sh, false
                    else
                        fail "a record name"
            )
        )
    )
    |>> fun (((fmt, streamW), arg), span) ->
        let shape, seqOf =
            match arg with
            | Some(sh, s) -> Some sh, s
            | None -> None, false

        {
            Kind = EFrom(fmt, shape, seqOf, streamW.IsSome)
            Span = span
        }

// the `try` form [D:try-form]: `try`, `try result` or `try located`
// [D:try-located], only meaningful after `|>` (pipeOp folds it); `result`
// and `located` are modifier words here, no keywords
let private tryForm =
    spanned (
        keyword "try"
        >>. opt (
            attempt (
                (pstring "result" >>% TryResult <|> (pstring "located" >>% TryLocated))
                .>> notFollowedBy (satisfy isIdentCont)
                .>> ws
            )
        )
    )
    |>> fun (r, span) -> {
        Kind = ETryForm(defaultArg r TryOption)
        Span = span
    }

// the `orFail` form [D:orfail-form]: `orFail` with an optional message
// atom (the `| orFail "msg"` reifier's message shape), only meaningful
// after `|>` (pipeOp folds it)
let private orFailForm =
    spanned (keyword "orFail" >>. opt (attempt postfixAtom))
    |>> fun (msg, span) -> { Kind = EOrFailForm msg; Span = span }

let private toExpr =
    spanned (
        keyword "to" >>. ident
        // the write-side stream word [D:yaml-seq-doc]: `to yaml stream`
        // writes one document per element — the mirror of `from yaml
        // stream T`. json's stream form keeps its own name (jsonl);
        // the checker fences `to json stream` toward it.
        .>>. opt (attempt (pstring "stream" .>> notFollowedBy (satisfy isIdentCont)) .>> ws)
    )
    |>> fun ((fmt, streamW), span) -> {
        Kind = ETo(fmt, streamW.IsSome)
        Span = span
    }

// an or-pattern's alternative [D:or-patterns]: before the arm's `->`, a
// `|` (not `||`/`|>`) can only separate alternatives — arms are separated
// after a body
let private orAlternative =
    attempt (pchar '|' .>> notFollowedBy (anyOf "|>") .>> ws) >>. commaPats

let private maxOrAlternatives = 64

let private matchArm =
    // bare-comma tuple patterns [D:bare-comma]: the arm rides the same
    // one-or-tuple production as binder positions — `when`/`->` are not
    // commas, so the guard sits outside the tuple by construction
    commaPats .>>. many orAlternative
    >>= fun (p, alts) ->
        // each alternative re-checks the shared body (one arm apiece), so
        // the count is capped [D:or-patterns] — work stays O(cap × body)
        match List.tryItem (maxOrAlternatives - 1) alts with
        | Some extra ->
            failFatallyAtCol
                extra.PSpan.Start.Col
                (teachF
                    Codes.pattern
                    $"an or-pattern takes at most {maxOrAlternatives} alternatives — test membership in a guard instead: `| x when Seq.contains x values ->`")
        | None -> preturn (p, alts)
        >>= fun (p, alts) ->
            // or-patterns desugar to one arm per alternative sharing the
            // guard and body [D:or-patterns]; v1 alternatives bind no names
            // (F#'s same-names-same-types rule waits for a receipt)
            match alts |> List.tryFind (fun a -> not (List.isEmpty (patLeafNames a))) with
            | Some a ->
                failFatallyAtCol
                    a.PSpan.Start.Col
                    (teach
                        Codes.pattern
                        "an or-pattern's alternatives cannot bind names yet — split it into one arm per alternative")
            | None when not alts.IsEmpty && not (List.isEmpty (patLeafNames p)) ->
                failFatallyAtCol
                    p.PSpan.Start.Col
                    (teach
                        Codes.pattern
                        "an or-pattern's alternatives cannot bind names yet — split it into one arm per alternative")
            | None ->
                // the body is arm-body territory [D:match-arm-commands]: a command
                // chain ends at the next `| <pattern> ->`, so `| _ -> git pull`
                // streams without a sigil (the interior-arming positions, extended)
                withPatNames
                    p
                    (opt (keyword "when" >>. expr) .>> str_ws "->"
                     // an arm body takes command lets [D:statement-lets]
                     .>>. withMatchArm true stmtBodyP)
                |>> fun (guard, body) -> (p :: alts) |> List.map (fun pat -> pat, guard, body)

// a consumed '|' commits to its arm [D:arm-commit] — the
// consumed-separator law's second instance (seq-commit's twin):
// a failing arm RHS reports at its own site instead of silently
// ending the arm list, whose leftover '|' then wrongly read as
// a completed expression to the bare-pipe fatal
let private matchArms =
    opt (str_ws "|") >>. matchArm .>>. many (str_ws "|" >>. matchArm)
    |>> fun (arm0, rest) -> arm0 @ List.concat rest

let private dupKeyTeach (pairs: ((string * Span) * Expr) list) : Parser<'a, unit> option =
    pairs
    |> List.groupBy (fun ((k, _), _) -> k)
    |> List.tryFind (fun (_, g) -> g.Length > 1)
    |> Option.map (fun (k, g) ->
        // anchor on the second spelling [D:anchor-before-read]
        let ((_, ks), _) = g[1]
        failFatallyAtCol ks.Start.Col (teachF Codes.duplicate $"duplicate key '{k}' — each option is given once"))

// within <kind> <binder> + block [D:within-scopes]: a scoped resource
// as an ordinary expression — the body is a plain expression block
// (statements sequence, commands arm, the last expression is the
// value), so mode-from-position needs no rule.
let private withinExprBody =
    getPosition .>> keyword "within"
    >>= fun p ->
        // the dangle space-joins the first body statement (the
        // then-convention); siblings arrive sentineled
        let block =
            stmtSepOpt
            // every within kind's body is a statement context [D:statement-lets]
            >>. (stmtBodyP <?> "the scope's block")

        let sep = stmtSepOpt

        // `until stopped` [D:held-scope]: a section any kind takes, before
        // `always` — the body runs, then the scope is held until the stop
        // request, then it closes by its normal path. `stopped` is a
        // contextual word after `until` here, never a value; any other word
        // teaches it (a condition is retry/poll/repeat's `until`)
        let untilStopped: Parser<bool, unit> =
            opt (attempt (sep >>. keyword "until"))
            >>= function
                | None -> preturn false
                | Some _ ->
                    getPosition
                    >>= fun up ->
                        opt identSpanned
                        >>= function
                            | Some("stopped", _) ->
                                getPosition
                                >>= fun ep ->
                                    (followedBy (eof <|> skipChar ';' <|> skipString sibSepStr <|> skipAnyOf ")]}")
                                     >>% true)
                                    <|> failFatallyAt
                                            ep
                                            (teach
                                                Codes.scopeForm
                                                "`until stopped` takes no block and nothing after it on the line — the scope's work goes in its block; an `always` cleanup comes on its own line after")
                            | Some(w, sp) ->
                                failFatallyAtCol
                                    sp.Start.Col
                                    (teachF
                                        Codes.scopeForm
                                        $"a within's until section is `until stopped` — the scope is held until the first stop signal (SIGINT, SIGTERM, SIGHUP), then closes normally; `until {w}` with a condition belongs to retry/poll/repeat")
                            | None ->
                                failFatallyAt
                                    up
                                    (teach
                                        Codes.scopeForm
                                        "a within's until section is `until stopped` — the scope is held until the first stop signal (SIGINT, SIGTERM, SIGHUP), then closes normally")

        // `until stopped` after `always` reads as the cleanup's — the order
        // is fixed: held, then cleaned up [D:held-scope]
        let noUntilAfterAlways: Parser<unit, unit> =
            opt (attempt (sep >>. getPosition .>> keyword "until"))
            >>= function
                | None -> preturn ()
                | Some up ->
                    failFatallyAt
                        up
                        (teach
                            Codes.scopeForm
                            "`until stopped` goes before `always` — write the block, then `until stopped`, then `always` and its cleanup: the scope is held, then the cleanup runs")

        let hold (held: bool) (body: Expr) =
            if held then
                { Kind = EHold body; Span = body.Span }
            else
                body

        // the bare scope [D:within-always]: no resource, the exit
        // discipline alone — a body then the `always` segment, run on
        // every exit path (normal, raise, exit; signals via the hook).
        // Discriminated by kind-table membership: the first body
        // statement space-joins the head, so a non-kind word here is
        // the bare form's body (a typo'd kind surfaces at the missing
        // always segment, which names both readings).
        // held by `until stopped`, the bare scope needs no always
        // [D:held-scope]
        let bareForm =
            block .>>. untilStopped
            >>= fun (body, held) ->
                let always =
                    attempt (sep >>. keyword "always")
                    >>. sep
                    // the always block joins the statement contexts [D:statement-lets]
                    >>. (stmtBodyP <?> "the always block")
                    .>> noUntilAfterAlways

                if held then
                    opt always
                    |>> function
                        | Some cleanup -> {
                            Kind = EAlways(hold true body, cleanup)
                            Span = {
                                Start = pos p
                                End = cleanup.Span.End
                            }
                          }
                        | None -> {
                            Kind = EHold body
                            Span = { Start = pos p; End = body.Span.End }
                          }
                else
                    (always
                     <?> $"the always segment (bare within = body + always cleanup; a resource scope names its kind: {Ast.withinKindList}; a held scope ends with `until stopped`)")
                    |>> fun cleanup -> {
                        Kind = EAlways(body, cleanup)
                        Span = {
                            Start = pos p
                            End = cleanup.Span.End
                        }
                    }

        let kinded =
            attempt (
                identSpanned
                >>= fun (kind, kspan) ->
                    if Ast.withinKinds |> List.exists (fun k -> k.Name = kind) then
                        preturn (kind, kspan)
                    else
                        fail "not a scope kind"
            )
            >>= fun (kind, _) ->
                // dispatch off the kind union [D:within-kind-union]: the
                // table resolves the word, then every kind claims its form
                // here or the build fails; the teaching list still derives
                // from the table [D:within-kinds]
                match Ast.withinKinds |> List.tryFind (fun k -> k.Name = kind) with
                | None ->
                    failFatally (
                        teachF Codes.scopeForm $"unknown scope kind '{kind}' — within takes {Ast.withinKindList}"
                    )
                | Some wk ->
                    match wk.Id with
                    | Ast.WithinPure ->
                        // the standalone head [D:pure-stage1]: `pure` is in
                        // the family, not behind `within` (unreachable while
                        // `pure` is a keyword — identSpanned refuses it — but
                        // the union demands the arm say so)
                        failFatally (
                            teach
                                Codes.formPosition
                                "'pure' is its own head — write `pure` and an indented block, not `within pure`"
                        )
                    | Ast.WithinReadonly ->
                        // the second standalone head [D:pure-stage2], same
                        // posture (unreachable while it is a keyword)
                        failFatally (
                            teach
                                Codes.formPosition
                                "'readonly' is its own head — write `readonly` and an indented block, not `within readonly`"
                        )
                    | Ast.WithinPlan ->
                        // the third standalone head [D:plan-apply], same
                        // posture (unreachable while it is a keyword)
                        failFatally (
                            teach
                                Codes.formPosition
                                "'plan' is its own head — write `plan` and an indented block, not `within plan`"
                        )
                    | Ast.WithinProc ->
                        // the scoped process [D:scoped-procs]: binder `=` then one
                        // command line (the block-let RHS grammar — splices, ^, the
                        // argv law); a pipeline refuses — the scope owns one child,
                        // compose inside sh -c
                        identSpanned .>> ws .>> str_ws "="
                        >>= fun (binder, bspan) ->
                            letRhsCmd
                            >>= fun cmdE ->
                                (match cmdE.Kind with
                                 | ECmd _ -> preturn cmdE
                                 | _ ->
                                     failFatally (
                                         teach
                                             Codes.scopeForm
                                             "within proc takes ONE command — a pipeline or capture is not a scoped child; compose inside sh -c \"…\""
                                     ))
                                >>= fun cmdE ->
                                    stmtSepOpt
                                    // proc bodies too [D:statement-lets] — the head owns
                                    // its own line, so no collision with body lets
                                    >>. (withPatNames { PKind = PVar binder; PSpan = bspan } stmtBodyP
                                         <?> "the scope's block")
                                    |>> fun body -> {
                                        Kind = EWithin(wk.Id, Some(binder, bspan), Some cmdE, None, body)
                                        Span = { Start = pos p; End = body.Span.End }
                                    }
                    | Ast.WithinServe ->
                        // the scoped listener [D:http-serve], an options head
                        // [D:serve-defaults]: a binder, then `key=value`
                        // pairs over the defaults (retry's desugar), or `=`
                        // and one config atom — the handler is the record's
                        // field, never a second word [D:serve-one-record].
                        // An atom, never a greedy expr (the within-cd
                        // argument rule). arg = config.
                        let shape =
                            "`within serve s port=8080 handler=route` (options over Server.defaults), or `within serve s = config` (a ServerConfig record), then an indented block or `until stopped`"

                        let blockEnd =
                            eof
                            <|> skipChar ';'
                            <|> skipString sibSepStr
                            <|> skipAnyOf ")]}"
                            <|> (keyword "until" >>% ())
                            <|> (keyword "always" >>% ())

                        let defaults at = {
                            Kind = EVar "|serveDefaults"
                            Span = { Start = at; End = at }
                        }

                        let kv =
                            attempt (identSpanned .>> pchar '=')
                            .>>. (postfixAtom <?> "the key's value (an atom; parenthesize a compound)")

                        let record =
                            str_ws "="
                            >>. (postfixAtom
                                 <?> "the server's config (a ServerConfig record; parenthesize a compound)")
                            .>> (followedBy blockEnd
                                 // options after `name=value`: the name was
                                 // read as the binder — the teach below
                                 <|> followedBy (attempt (identSpanned .>> pchar '='))
                                 <|> (getPosition
                                      >>= fun at ->
                                          failFatallyAt
                                              at
                                              (teach
                                                  Codes.scopeForm
                                                  "within serve takes one record after `=` — the handler is its `handler` field: `within serve s = { config with handler = route }`, or an option: `within serve s port=8080 handler=route`")))
                            .>> (notFollowedBy (attempt (identSpanned .>> pchar '='))
                                 <|> (getPosition
                                      >>= fun at ->
                                          failFatallyAt
                                              at
                                              (teachF
                                                  Codes.scopeForm
                                                  $"within serve takes a name for the server before its options — {shape}")))
                            |>> fun cfgE -> Some cfgE, None

                        let options =
                            getPosition .>>. many kv
                            >>= fun (at, pairs) ->
                                match dupKeyTeach pairs with
                                | Some teach -> teach
                                | None ->
                                    match pairs with
                                    | [] -> preturn (Some(defaults (pos at)), None)
                                    | _ ->
                                        preturn (
                                            Some {
                                                Kind =
                                                    EUpdate(
                                                        defaults (pos at),
                                                        pairs |> List.map (fun ((k, ks), v) -> [ (k, ks) ], v)
                                                    )
                                                Span = {
                                                    Start = pos at
                                                    End = (List.last pairs |> snd).Span.End
                                                }
                                            },
                                            None
                                        )

                        ((identSpanned .>> ws)
                         <|> (getPosition
                              >>= fun at ->
                                  failFatallyAt
                                      at
                                      (teachF Codes.scopeForm $"within serve takes a name for the server — {shape}")))
                        >>= fun (binder, bspan) ->
                            (record <|> options)
                            >>= fun (cfgE, handlerE) ->
                                stmtSepOpt >>. getPosition
                                >>= fun at ->
                                    // no block [D:serve-defaults]: `until
                                    // stopped` or `always` directly under
                                    // the head — the edge stays written
                                    ((followedBy ((keyword "until" >>% ()) <|> (keyword "always" >>% ()))
                                      >>% Ast.absentBody (pos at))
                                     <|> (followedBy (eof <|> skipAnyOf ")]}")
                                          >>. failFatallyAt
                                                  at
                                                  (teach
                                                      Codes.scopeForm
                                                      "within serve needs an indented block, or `until stopped` on the next line to serve until the script is stopped"))
                                     <|> (withPatNames { PKind = PVar binder; PSpan = bspan } stmtBodyP
                                          <?> "the scope's block"))
                                    |>> fun body -> {
                                        Kind = EWithin(wk.Id, Some(binder, bspan), cfgE, handlerE, body)
                                        Span = { Start = pos p; End = body.Span.End }
                                    }
                    | Ast.WithinTmp ->
                        // a binding kind produces its resource: a binder, joining
                        // bindings-beat-PATH (the patLeafNames class, 5th site)
                        identSpanned
                        >>= fun (binder, bspan) ->
                            stmtSepOpt
                            // tmp bodies too [D:statement-lets]
                            >>. (withPatNames { PKind = PVar binder; PSpan = bspan } stmtBodyP
                                 <?> "the scope's block")
                            |>> fun body -> {
                                Kind = EWithin(wk.Id, Some(binder, bspan), None, None, body)
                                Span = { Start = pos p; End = body.Span.End }
                            }
                    | Ast.WithinCd
                    | Ast.WithinEnv
                    | Ast.WithinLock ->
                        // a consuming kind takes a value: one atom (a literal, a
                        // name, a paren, an interpolation) — never a greedy expr,
                        // which would swallow the space-joined first statement.
                        // lock alone takes an optional timeout= key (Duration),
                        // the retry key=value spelling [D:within-lock]
                        // env takes `NAME=value` words too [D:within-env-pairs]
                        ((if wk.Id = Ast.WithinEnv then
                              envPairGlueTeach >>. (envAssignsFwd <|> postfixAtom)
                          else
                              postfixAtom)
                         <?> $"the {kind} scope's argument (parenthesize a compound)")
                        >>= fun argE ->
                            (if wk.Id = Ast.WithinLock then
                                 opt (attempt (pstring "timeout" >>. ws >>. pchar '=' >>. ws >>. postfixAtom))
                             else
                                 preturn None)
                            >>= fun optsE ->
                                block
                                |>> fun body -> {
                                    Kind = EWithin(wk.Id, None, Some argE, optsE, body)
                                    Span = { Start = pos p; End = body.Span.End }
                                }

        // a trailing `always` after ANY kind [D:within-always-any]: the
        // cleanup runs INSIDE the scope, while the resource is held —
        // desugared to a bare within as the body, so no new runtime
        // (`within K b` + BODY + always C ≡ `within K b` + (BODY always C))
        // `until stopped` before it [D:held-scope] holds the body inside
        // the same desugar: within K b (held BODY always C)
        let kindedAlways =
            kinded .>>. untilStopped
            >>= fun (w, held) ->
                match w.Kind with
                | EWithin(k, binder, arg, opts, body) ->
                    let names =
                        match binder with
                        | Some(n, sp) -> withPatNames { PKind = PVar n; PSpan = sp }
                        | None -> id

                    opt (
                        attempt (sep >>. keyword "always")
                        >>. sep
                        >>. (names stmtBodyP <?> "the always block")
                        .>> noUntilAfterAlways
                    )
                    |>> function
                        | None when held -> {
                            w with
                                Kind = EWithin(k, binder, arg, opts, hold true body)
                          }
                        | None -> w
                        | Some cleanup ->
                            let inner = {
                                Kind = EAlways(hold held body, cleanup)
                                Span = {
                                    Start = body.Span.Start
                                    End = cleanup.Span.End
                                }
                            }

                            {
                                Kind = EWithin(k, binder, arg, opts, inner)
                                Span = {
                                    Start = w.Span.Start
                                    End = cleanup.Span.End
                                }
                            }
                | _ -> preturn w

        kindedAlways <|> bareForm

// retry/poll [D:retry-poll]: `retry attempts=5 interval=30s` desugars at
// parse to `retry { Retry.defaults with attempts = 5; interval = 30s }` —
// the same nodes the manual spelling builds, so the equivalence is by
// construction. Keys are atoms (parenthesize compounds — the within-cd
// argument rule); with no keys, one atom is the options value
// (`retry fast`); the head never falls through to the body.
let private withinExpr = deepenAfter [ "within" ] withinExprBody // [D:depth-guard]

let private standaloneHeadBody (kw: string) kindId (label: string) (teach: string) : Parser<Expr, unit> =
    getPosition .>> keyword kw
    >>= fun p ->
        ((stmtSepOpt >>. (stmtBodyP <?> label)) <|> failFatally teach)
        |>> fun body -> {
            Kind = EWithin(kindId, None, None, None, body)
            Span = { Start = pos p; End = body.Span.End }
        }

// the purity assertion [D:pure-stage1]: a bare `pure` head + block — a
// withinKinds sibling through the union (no binder, no arg, and never
// `within pure`); the law (the body reaches no effect) is enforced by
// the checked-statement pipeline, not here
// the parser admits command lets here [D:statement-lets]; the
// purity checker refuses them with its own located teaching —
// the better span than a parse error at the head
let private pureExprBody =
    standaloneHeadBody
        "pure"
        Ast.WithinPure
        "the pure block's body"
        (teach
            Codes.formPosition
            "pure takes a block — indent its body (the body must reach no effect); a pure BINDING is `let pure f x = …`")

let private pureExpr = deepenAfter [ "pure" ] pureExprBody // [D:depth-guard]

// the read-only assertion [D:pure-stage2]: a bare `readonly` head
// + block — the second standalone withinKinds head (no binder, no arg,
// never `within readonly`); the law (the body reaches no external
// mutation) is enforced by the checked-statement pipeline, ambient reads
// admitted
// the parser admits command lets here [D:statement-lets]; the
// read-only checker refuses a mutating command with its own
// located teaching (a reading command is allowed)
let private readonlyExprBody =
    standaloneHeadBody
        "readonly"
        Ast.WithinReadonly
        "the readonly block's body"
        (teach
            Codes.formPosition
            "readonly takes a block — indent its body (the body must reach no external mutation; ambient reads are allowed)")

let private readonlyExpr = deepenAfter [ "readonly" ] readonlyExprBody // [D:depth-guard]

// the plan/apply capture [D:plan-apply]: a bare `plan` head + block — the
// third standalone withinKinds head (no binder, no arg, never `within
// plan`). Unlike pure/readonly it changes the value: the region
// yields a Plan (the body's external mutations captured as Ops, reads
// still run). The body admits command lets like the other standalone
// heads; a `proc` inside is refused by the checked-statement pipeline.
let private planExprBody =
    standaloneHeadBody
        "plan"
        Ast.WithinPlan
        "the plan block's body"
        (teach
            Codes.formPosition
            "plan takes a block — indent its body (its external mutations are captured as Ops; the block yields a Plan to inspect and apply)")

let private planExpr = deepenAfter [ "plan" ] planExprBody // [D:depth-guard]

let private retryExprBody =
    getPosition
    .>>. ((keyword "retry" >>% LoopRetry)
          <|> (keyword "poll" >>% LoopPoll)
          <|> (keyword "repeat" >>% LoopRepeat))
    >>= fun (p, kind) ->
        let famName =
            match kind with
            | LoopRetry -> "Retry"
            | LoopPoll -> "Poll"
            | LoopRepeat -> "Repeat"

        let headWord = loopHead kind

        // an internal, un-shadowable key [D:desugar-capture] — the same
        // value Retry.defaults/Poll.defaults name publicly; Repeat has no
        // public defaults (interval is required) [D:repeat]
        let defaultsKey =
            match kind with
            | LoopRetry -> "|retryDefaults"
            | LoopPoll -> "|pollDefaults"
            | LoopRepeat -> "|repeatDefaults"

        // an operator glued to a head value is a compound the atom cannot
        // hold [D:loop-body-teach]: say so, not "needs a body"
        let atomOnly (what: string) : Parser<unit, unit> =
            (attempt (
                skipMany (anyOf " \t") >>. getPosition
                .>> (anyOf "+-*/%<>" .>> notFollowedBy (pchar '>'))
             )
             >>= fun at ->
                 failFatallyAt at (teachF Codes.loopForm $"{what} is an atom — parenthesize the compound: (…)"))
            <|> preturn ()

        let kv =
            attempt (identSpanned .>> pchar '=')
            .>>. (postfixAtom <?> "the key's value (an atom; parenthesize a compound)")
            >>= fun (((k, _), _) as pair) -> atomOnly $"'{k}='s value" >>% pair

        many kv
        >>= fun pairs ->
            (dupKeyTeach pairs |> Option.defaultValue (preturn ()))
            >>= fun () ->
                // watch= is a head key [D:scoped-procs]: peeled before
                // the record desugar — a live handle is per-call, not
                // configuration, so it never enters the options record
                let watchE =
                    pairs |> List.tryPick (fun ((k, _), v) -> if k = "watch" then Some v else None)

                let pairs = pairs |> List.filter (fun ((k, _), _) -> k <> "watch")

                let defaults = {
                    Kind = EVar defaultsKey
                    Span = { Start = pos p; End = pos p }
                }

                (match pairs with
                 | [] when watchE.IsSome ->
                     // watch alone: the defaults record, the bare-head form
                     preturn defaults
                 // a bare `repeat` [D:repeat-missing-interval]: no options at
                 // all reads as the empty update, so the checker's
                 // missing-interval error names the gap (not a parse dump
                 // that blames the body)
                 | [] when kind = LoopRepeat && not (watchE.IsSome) ->
                     (followedBy (skipString sibSepStr <|> skipChar ';' <|> eof)
                      >>% {
                              Kind = EUpdate(defaults, [])
                              Span = { Start = pos p; End = pos p }
                          })
                     <|> (postfixAtom <?> $"{headWord}'s options (key=value pairs or a {famName} record)")
                 | [] ->
                     // the record form: one atom, exactly as within cd
                     postfixAtom <?> $"{headWord}'s options (key=value pairs or a {famName} record)"
                 | _ ->
                     preturn {
                         Kind = EUpdate(defaults, pairs |> List.map (fun ((k, ks), v) -> [ (k, ks) ], v))
                         Span = {
                             Start = pos p
                             End = (List.last pairs |> snd).Span.End
                         }
                     })
                >>= fun optsE ->
                    // `from s = init` [D:loop-state]: the state the body reads
                    // as `s` and answers with its next value
                    opt (
                        attempt (keyword "from" >>. identSpanned .>> ws .>> pchar '=' .>> ws)
                        .>>. (postfixAtom <?> "the state's first value (an atom; parenthesize a compound)")
                        .>> atomOnly "the state's first value"
                        .>> ws
                    )
                    >>= fun from ->
                        stmtSepOpt
                        // the body is statement territory [D:statement-lets]
                        >>. ((match from with
                              | Some((s, sspan), _) -> withPatNames { PKind = PVar s; PSpan = sspan } stmtBodyP
                              | None -> stmtBodyP)
                             // nothing that starts a body [D:loop-body-teach]
                             <|> (getPosition
                                  >>= fun at ->
                                      failFatallyAt
                                          at
                                          (teachF
                                              Codes.loopForm
                                              $"'{headWord}' needs a body — the indented lines below it")))
                        >>= fun body ->
                            // the body becomes `|loopFrom init (fun s -> body)`
                            let body =
                                match from with
                                | Some((s, sspan), init) ->
                                    let at (k: ExprKind) = { Kind = k; Span = body.Span }

                                    at (
                                        EApp(
                                            at (
                                                EApp(
                                                    {
                                                        Kind = EVar loopFromKey
                                                        Span = sspan
                                                    },
                                                    init
                                                )
                                            ),
                                            at (ELambda(s, sspan, body))
                                        )
                                    )
                                | None -> body

                            opt (
                                attempt (stmtSepOpt >>. keyword "until") >>. identSpanned
                                >>= fun (b, bspan) ->
                                    let pred =
                                        stmtSepOpt
                                        >>. (withPatNames { PKind = PVar b; PSpan = bspan } stmtBodyP
                                             <?> "the until predicate")

                                    // a block-less `until stopped` is a within's held
                                    // section [D:held-scope]; a repeat already ends
                                    // when stopped
                                    (if b = "stopped" then
                                         attempt pred
                                         <|> failFatallyAtCol
                                                 bspan.Start.Col
                                                 (match kind with
                                                  | LoopRepeat ->
                                                      (teach
                                                          Codes.loopForm
                                                          "a repeat already ends when stopped — drop `until stopped`; use `until x` and a predicate block for a condition")
                                                  | LoopRetry
                                                  | LoopPoll ->
                                                      (teachF
                                                          Codes.loopForm
                                                          $"`until stopped` holds a within scope; a {headWord}'s until names the body's value and takes a predicate block (`until x`, then the condition indented)"))
                                     else
                                         pred)
                                    |>> fun pred -> ((b, bspan), pred)
                            )
                            >>= fun until ->
                                let endSpan =
                                    match until with
                                    | Some(_, pr) -> pr.Span.End
                                    | None -> body.Span.End

                                // a stateful repeat with no until runs until it is
                                // stopped; a retry or a poll has to say when its
                                // state is the answer [D:loop-state]
                                match from, until, kind with
                                | Some((s, sspan), _), None, (LoopRetry | LoopPoll) ->
                                    failFatallyAtCol
                                        sspan.Start.Col
                                        (teachF
                                            Codes.loopForm
                                            $"a {headWord} that carries state says when the state is its answer — add `until {s}` and a predicate block")
                                | _ ->
                                    preturn {
                                        Kind = ERetry(kind, optsE, watchE, body, until)
                                        Span = { Start = pos p; End = endSpan }
                                    }

let private retryExpr = deepenAfter [ "retry"; "poll"; "repeat" ] retryExprBody // [D:depth-guard]

let private matchExprBody =
    pipe3
        getPosition
        // the scrutinee is an ordinary expression at the let-RHS's
        // precedence [D:bare-comma]: `match a, b with` builds the tuple;
        // `with` is reserved, so it terminates the comma chain cleanly
        (keyword "match" >>. commaExpr .>> keyword "with")
        matchArms
        (fun p scrut arms ->
            let lastBody = List.last arms |> fun (_, _, b) -> b

            {
                Kind = EMatch(scrut, arms)
                Span = {
                    Start = pos p
                    End = lastBody.Span.End
                }
            })

// function — the implicit-match lambda [D:function-keyword]: F#'s
// `function | arms` is `fun x -> match x with | arms` exactly. The
// desugar binds the internal |-binder, so every consumer sees an
// ordinary lambda over an ordinary match; fmt alone recognizes the
// shape and prints the spelling back (the |-key discipline:
// completion/hints filter on isUserName, so the binder cannot leak)
let private matchExpr = deepenAfter [ "match" ] matchExprBody // [D:depth-guard]

let private functionExprBody =
    getPosition .>> keyword "function"
    >>= fun p ->
        matchArms
        |>> fun arms ->
            let lastBody = List.last arms |> fun (_, _, b) -> b

            let kwSpan = {
                Start = pos p
                End = {
                    Line = (pos p).Line
                    Col = (pos p).Col + 8
                }
            }

            let span = {
                Start = pos p
                End = lastBody.Span.End
            }

            let scrut = {
                Kind = EVar "|function"
                Span = kwSpan
            }

            {
                Kind =
                    ELambda(
                        "|function",
                        kwSpan,
                        {
                            Kind = EMatch(scrut, arms)
                            Span = span
                        }
                    )
                Span = span
            }

// the condition takes a command chain too [D:if-succeeds]: the let-RHS
// acceptance gate one position over — the command grammar is attempted
// first (its head backtracks on keywords and known bindings, so
// `if ok then` and `if true then` stay expression mode by the same
// bindings-beat-PATH rule), and the expression grammar is the
// fallthrough. `then` terminates the chain's argv (position-sensitive:
// only inside a condition), so `if test -f $p | succeeds then` parses;
// the checker still demands bool, so a streaming chain teaches there.
let private functionExpr = deepenAfter [ "function" ] functionExprBody // [D:depth-guard]

let private ifCond: Parser<Expr, unit> = withIfCond true ifCondCmd <|> expr

let private ifExprBody =
    // elif is pure spelling [D:elif]: `elif c then e` desugars at parse to
    // `else if c then e` — zero checker surface; the trailing else
    // stays optional under the unit rule, F#'s chain exactly
    pipe5
        getPosition
        (keyword "if" >>. ifCond)
        // bodies are statement territory even inside (assembler-wrapped)
        // parens [D:interior-arming] — the pattern lambda-body set; and
        // statement bodies grant command lets [D:statement-lets]
        (keyword "then" >>. withIfBody stmtBodyP)
        (many ((keyword "elif" >>. ifCond) .>>. (keyword "then" >>. withIfBody stmtBodyP)))
        (opt (keyword "else" >>. stmtBodyP))
        (fun p cond thn elifs els ->
            // fold from the right, iteratively — a long elif chain is a
            // spine and must not recurse per clause [D:depth-guard]
            let chained =
                (els, List.rev elifs)
                ||> List.fold (fun inner (c: Expr, t: Expr) ->
                    let e = (inner |> Option.defaultValue t).Span.End

                    Some {
                        Kind = EIf(c, t, inner)
                        Span = { Start = c.Span.Start; End = e }
                    })

            let endPos = (chained |> Option.defaultValue thn).Span.End

            {
                Kind = EIf(cond, thn, chained)
                Span = { Start = pos p; End = endPos }
            })

// for/do [D:for-do]: the general effect loop -- F#'s own statement form,
// desugared at parse to `xs |> Seq.iter (fun p -> body)` (as the
// reifier does: the typed tree never sees `for`, so checking, warnings,
// hover, and eval all ride the existing machinery). A bare command body
// is an armed statement -- `for f in files do git add $f` streams and
// raises per iteration, the natural shell shape; known heads fall
// through to the expression body exactly as the statement classifier
// decides.
// lookahead twin of seqSep for forExpr (defined before seqSep itself)
let private ifExpr = deepenAfter [ "if" ] ifExprBody // [D:depth-guard]

let private seqSepAhead: Parser<unit, unit> =
    (attempt (pchar ';') |>> ignore) <|> (attempt (pstring sibSepStr) |>> ignore)

// pfor [D:pfor]: the same loop over `Seq.piter` — `for`'s parser with
// another keyword and target, so binder, body and arming cannot drift.
// Effects only: the collecting spellings (`-> e`, a `yield` body)
// refuse toward Seq.pmap
let private pforCollectMsg =
    (teach
        Codes.loopForm
        "`pfor` runs effects only and collects nothing — gather parallel results with `xs |> Seq.pmap (fun x -> e)` (ordered results)")

let private loopExprBody (kw: string) (iterKey: string) =
    let isPfor = kw = "pfor"

    let cmdBody =
        attempt (
            // a multi-line body yields to seqExpr [D:interior-arming]:
            // eating only the first chain here stranded the siblings
            // outside the binder's scope
            // the guard rejects but its message never surfaces: this whole
            // parser sits inside `attempt`, so the failure backtracks and the
            // expression alternative reports the line instead. Load-bearing
            // as a rejection, invisible as a teaching — removing it accepts a
            // discarded exit code in a single-line for body
            spanned (sigilChain None) .>> notFollowedBy seqSepAhead
            >>= fun (chain, span) ->
                if exitCodeSpine chain then
                    failFatally (teach Codes.discard exitCodeDiscardMsg)
                else
                    preturn {
                        Kind = EPipe(chain, { Kind = EVar "|print"; Span = span })
                        Span = span
                    }
        )

    let refusal (trigger: Parser<string, unit>) : Parser<unit, unit> =
        if isPfor then
            teachAt trigger pforCollectMsg <|> preturn ()
        else
            preturn ()

    let collectRefusal = refusal (pstring "->")
    let yieldRefusal = refusal (keyword "yield")

    getPosition .>> keyword kw
    >>= fun p ->
        binderPat .>> keyword "in"
        >>= fun binder ->
            expr
            // a bare range `1..3` is F#'s for-loop shape; weir's range is a
            // list literal [D:left-to-right-ops]
            .>> (teachAt
                     (pstring "..")
                     (teachF Codes.foreignForm $"a range is a list — wrap it in brackets: `{kw} i in [a..b] do`")
                 <|> preturn ())
            .>> collectRefusal
            .>> keyword "do"
            .>> yieldRefusal
            >>= fun source ->
                // the body knows its binder [D:interior-arming] — same
                // bindings-beat-PATH extension as lambda params; for
                // bodies are statement contexts [D:statement-lets]
                withPatNames binder (cmdBody <|> stmtBodyP)
                |>> fun body ->
                    let span = { Start = pos p; End = body.Span.End }
                    let mk k = { Kind = k; Span = span }
                    let iter = mk (EVar iterKey)
                    // the pipe shape, not plain application [D:for-binder]:
                    // EPipe infers the source first, so the binder's type
                    // is known when the body checks — a constructor match
                    // on the binder resolves (the applied shape checked
                    // the lambda blind and refused it)
                    mk (EPipe(source, mk (EApp(iter, mk (ELambdaPat(binder, body))))))

// [for p in xs -> e] [D:for-do]: F#'s list comprehension, desugared to
// `xs |> Seq.map (fun p -> e) |> Seq.toList` -- Seq.toList keeps the list
// literal's eagerness contract. The desugar bypasses EList entirely, so
// list-literal inference (the empty-list fresh var, element unification)
// is untouched -- same path as the statement form.
let private forExpr = deepenAfter [ "for" ] (loopExprBody "for" "|seqIter") // [D:depth-guard]

let private pforExpr = deepenAfter [ "pfor" ] (loopExprBody "pfor" "|seqPiter") // [D:depth-guard]

comprehensionLitRef.Value <-
    spanned (
        // committed at the arrow: what follows is the element, and an
        // error in it is its own, not a list literal's
        attempt (
            pchar '[' >>. ws >>. keyword "for" >>. binderPat .>> keyword "in" .>>. expr
            .>> str_ws "->"
        )
        // the element knows its binder [D:interior-arming], as a `for`
        // body does: a binder named like a program is the binder there
        >>= (fun (binder, source) -> withPatNames binder expr |>> fun elem -> (binder, source), elem)
        .>> (pchar ']' <?> "']' to close the comprehension")
    )
    |>> (fun (((binder, source), elem), span) ->
        let mk k = { Kind = k; Span = span }

        let field name =
            mk (EVar(if name = "map" then "|seqMap" else "|seqToList"))

        // the pipe shape [D:for-binder] — the comprehension's twin of the
        // statement form's fix: source first, so the binder types
        let mapped =
            mk (EPipe(source, mk (EApp(field "map", mk (ELambdaPat(binder, elem))))))

        mk (EApp(field "toList", mapped)))
    .>> ws

// ---- the yaml district [D:yaml-district] ---------------------------------
// `yaml` followed by the machine sentinel can only come from the
// assembler's wrap (the sentinel is unproduceable), so `yaml` needs no
// reservation — a binding named yaml never collides. The tail is
// sentinel-separated verbatim block lines with indentation relative to
// the block's first line; the template parser reconstructs the 2D
// structure, and fragment parses run padded so every span lands at its
// true logical column (translate then maps it physically).

// run a weir sub-parser on a fragment at logical column `col` — the
// padding aligns FParsec's columns with the logical line, so no span
// shifting is ever needed
// the message's tail can be an "Other error messages:" trailer (interp
// note messages) — cut there, or the extraction lands on the trailer
// instead of the Expecting line. Rendered unwrapped and snippet-free:
// FParsec's default dump wraps at 79 columns, and the last line alone
// was the tail of a wrapped Expecting list
let private fragmentErrorLine (err: ParserError) =
    let msg =
        use sw = new System.IO.StringWriter()
        err.WriteTo(sw, positionPrinter = (fun _ _ _ _ -> ()), columnWidth = System.Int32.MaxValue)
        sw.ToString()

    let lines = msg.Split '\n'

    let cut =
        match lines |> Array.tryFindIndex (fun l -> l.Trim() = "Other error messages:") with
        | Some i -> lines[.. i - 1]
        | None -> lines

    (cut |> Array.filter (fun l -> l.Trim() <> "") |> Array.tryLast)
    |> Option.defaultValue msg
    |> fun s -> s.Trim()

let private runFragment (col: int) (frag: string) (p: Parser<'a, unit>) : Result<'a, string> =
    match run (ws >>. p .>> eof) (System.String(' ', col - 1) + frag) with
    | Success(v, _, _) -> Result.Ok v
    | Failure(_, err, _) -> Result.Error(fragmentErrorLine err)

// runFragment plus the error position — the padded run's column is
// already the true logical column, so a heredoc line's hole errors land
// on the offending character [D:text-block]. The `col - 1` pad is
// column bookkeeping only: skip exactly that many spaces (never `ws`,
// which would also eat the fragment's own leading indent) so `$<<<`
// preserves relative indentation byte-for-byte like plain `<<<` — the
// twins differ only in hole interpolation [D:text-block].
let private runFragmentAt (col: int) (frag: string) (p: Parser<'a, unit>) : Result<'a, string * int> =
    match
        run
            (skipManyMinMaxSatisfy (col - 1) (col - 1) (fun c -> c = ' ') >>. p .>> eof)
            (System.String(' ', col - 1) + frag)
    with
    | Success(v, _, _) -> Result.Ok v
    | Failure(_, err, _) -> Result.Error(fragmentErrorLine err, int err.Position.Column)

let private isIdentWord (w: string) =
    w.Length > 0
    && (System.Char.IsLetter w[0] || w[0] = '_')
    && w |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || c = '_')

// a template value slot: a whole-slot splice ($name / $(expr)), or a
// subset scalar. Mid-text `$` is literal (compute with $(...) instead).
// the binders of the template `for`s around a fragment
// [D:interior-arming]: a block's lines are parsed one fragment at a
// time, outside any parser that could carry the names, so they ride here
let private tplLoopNames =
    new System.Threading.ThreadLocal<string list>(fun () -> [])

let private withTplNames (p: Parser<'a, unit>) : Parser<'a, unit> =
    withNames (fun () -> tplLoopNames.Value) p

let private tplValueSlot (col: int) (text: string) : Result<YamlTpl, string * int> =
    let lead = text.Length - text.TrimStart().Length
    let t = text.Trim()
    let tCol = col + lead

    let mkSpan len = {
        Start = { Line = 1; Col = tCol }
        End = { Line = 1; Col = tCol + len }
    }

    if t = "$-" then
        // the tombstone [D:yaml-nodes] — remove the key this value sits
        // under; the checker scopes it to `yaml patch` districts
        Result.Ok(YtDrop(mkSpan 2))
    elif t.StartsWith "$" then
        let inner = t.Substring 1

        if inner.StartsWith "(" then
            match runFragment (tCol + 1) inner (withTplNames expr) with
            | Result.Ok e -> Result.Ok(YtSplice e)
            | Result.Error m -> Result.Error($"in this splice: {m}", tCol)
        elif isIdentWord inner then
            Result.Ok(
                YtSplice {
                    Kind = EVar inner
                    Span = mkSpan t.Length
                }
            )
        else
            Result.Error("a $ splice is $name or $(expr)", tCol)
    else
        match Yaml.scalarCore t with
        | Result.Error m -> Result.Error(m, tCol)
        // the empty slot is null — carried as an empty plain scalar,
        // constructed as DNull at eval
        | Result.Ok None -> Result.Ok(YtScalar("", false, mkSpan 0))
        | Result.Ok(Some(txt, q)) -> Result.Ok(YtScalar(txt, q, mkSpan t.Length))

let private tplForHeader (col: int) (text: string) : Result<Pattern * Expr, string * int> =
    match runFragment col text (keyword "for" >>. binderPat .>> keyword "in" .>>. withTplNames expr) with
    | Result.Ok(b, src) -> Result.Ok(b, src)
    | Result.Error m ->
        // the effect-loop reflex: `do` is a reserved word, never an expr
        // tail, so a trailing one is the `for x in xs do` mistake — a
        // district `for` is bodyless, the entries sit indented below it
        let trimmed = text.TrimEnd()

        if trimmed = "do" || trimmed.EndsWith " do" || trimmed.EndsWith "\tdo" then
            Result.Error(
                (teach
                    Codes.yamlDistrict
                    "a district `for` takes no `do` — the indented lines below it are the body (YAML entries with `$` splices); drop the `do`"),
                col
            )
        else
            Result.Error($"in this for: {m}", col)

// block scalar content in a district [D:block-scalars]: the lines are
// bytes — consumed here, before the splice/for scanners ever see them,
// so `$name`, `$(expr)`, and `for x in xs` survive verbatim. Blank
// district lines ride the sentinel as empty verbatim lines (the
// assembler's yaml-blank join) and become newlines here.
let private tplBlockScalar
    (lines: (int * int * string)[])
    (start: int)
    (fin: int)
    (keep: bool)
    (headerCol: int)
    : Result<YamlTpl, string * int> =
    let content = ResizeArray<int * string>() // (col, reconstructed line)

    for k in start .. fin - 1 do
        let c, r, t = lines[k]

        content.Add(c, (if t.Trim() = "" then "" else String.replicate r " " + t))

    while content.Count > 0 && snd content[content.Count - 1] = "" do
        content.RemoveAt(content.Count - 1)

    if content.Count = 0 then
        Result.Error((teach Codes.yamlDistrict "a block scalar header needs an indented block below it"), headerCol)
    else
        let cIndent =
            content
            |> Seq.filter (fun (_, l) -> l <> "")
            |> Seq.head
            |> snd
            |> Yaml.indentOf

        match content |> Seq.tryFind (fun (_, l) -> l <> "" && Yaml.indentOf l < cIndent) with
        | Some(c, _) -> Result.Error("this line sits left of the block scalar's content indentation", c)
        | None ->
            let body =
                content
                |> Seq.map (fun (_, l) -> if l = "" then "" else l.Substring cIndent)
                |> String.concat "\n"

            Result.Ok(
                YtBlock(
                    (if keep then body + "\n" else body),
                    {
                        Start = { Line = 1; Col = headerCol }
                        End = { Line = 1; Col = headerCol + 1 }
                    }
                )
            )

// structure-transparency for template lines [D:district-hash]: blanks
// and full-line comment shapes are bytes inside block-scalar content
// (consumed before these loops) and invisible to structure everywhere
// else — one predicate, consumed by the units skip, the extent scan,
// the nested-content counter, and the nested-indent probe (the fourth
// site was found by the fuzz production's comment-insertion transform)
let private tplTransparent (t: string) =
    t.Trim() = "" || t.TrimStart().StartsWith "#" || t.TrimStart().StartsWith "//"

// one block-level unit of a template
type private TplUnit =
    | UPair of YamlTplKey * YamlTpl
    | UItem of YamlTplItem
    | UFor of Pattern * Expr * YamlTpl // body block, context-checked later

// the district's block walker recurses per nesting level and cannot
// wear `deepen` (not an FParsec parser) — it carries the same counter
// and stack probe by hand [D:depth-guard]; depth-coverage.py recognizes
// the spelling
let rec private parseTplBlock
    (lines: (int * int * string)[]) // (logical col of text start, rel indent, text)
    (start: int)
    (fin: int)
    (indent: int)
    : Result<YamlTpl, string * int> =
    parseDepth.Value <- parseDepth.Value + 1

    try
        if
            parseDepth.Value > maxDepth
            || not (System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
        then
            let col =
                if start < fin then
                    let (c, _, _) = lines[start]
                    c
                else
                    1

            Result.Error(
                (teachF Codes.budget $"expression nested too deeply (limit {maxDepth}, less on small stacks)"),
                col
            )
        else
            parseTplBlockBody lines start fin indent
    finally
        parseDepth.Value <- parseDepth.Value - 1

and private parseTplBlockBody
    (lines: (int * int * string)[])
    (start: int)
    (fin: int)
    (indent: int)
    : Result<YamlTpl, string * int> =
    if start >= fin then
        Result.Ok(
            YtScalar(
                "",
                false,
                {
                    Start = { Line = 1; Col = 1 }
                    End = { Line = 1; Col = 1 }
                }
            )
        )
    else
        let firstCol, _, _ = lines[start]

        let spanAt col = {
            Start = { Line = 1; Col = col }

            End = { Line = 1; Col = col + 1 }
        }

        // the first non-blank line's rel in a range (nested-block indent)
        let firstContentRel a b fallback =
            seq { a .. b - 1 }
            |> Seq.tryPick (fun k ->
                let (_, r, t) = lines[k]

                // comment-shaped lines are structure-transparent here
                // exactly as in the units loop — a shallow `// noise`
                // between a key and its block must not set the block's
                // indent (the yaml fuzz production's first catch)
                if tplTransparent t then None else Some r)
            |> Option.defaultValue fallback

        // collect the units at exactly this indent; blank lines are
        // structure-transparent (they are bytes only inside a block
        // scalar's content [D:block-scalars])
        let rec units i acc =
            if i >= fin then
                Result.Ok(List.rev acc)
            else
                let col, rel, textRaw = lines[i]

                // mid-line ` #` on a structure line is a comment — YAML's
                // own rule, the read side's rule, now the district's too
                // [D:district-hash]; quoted regions and $() holes are
                // data, and block content was consumed as bytes before
                // this loop ever ran
                let text = Yaml.stripDistrictComment textRaw

                if tplTransparent text then
                    // blanks and full-line `#` comments are structure-
                    // transparent; both are bytes inside a block scalar's
                    // content, which consumed its lines before this loop
                    units (i + 1) acc
                elif rel < indent then
                    Result.Ok(List.rev acc)
                elif rel > indent then
                    Result.Error("unexpected indentation in this yaml block", col)
                else
                    // the extent of this unit's nested block (blanks ride along)
                    let mutable j = i + 1

                    while j < fin && (let (_, r, t) = lines[j] in tplTransparent t || r > indent) do
                        j <- j + 1

                    // blanks and `#` lines ride the extent but are not
                    // structure — nested-block decisions count content
                    let hasNested =
                        seq { i + 1 .. j - 1 }
                        |> Seq.exists (fun k ->
                            let (_, _, t) = lines[k]

                            not (tplTransparent t))

                    if text.StartsWith "for " then
                        match tplForHeader col text with
                        | Result.Error e -> Result.Error e
                        | Result.Ok(binder, src) ->
                            let outer = tplLoopNames.Value
                            tplLoopNames.Value <- patLeafNames binder @ outer

                            let body =
                                try
                                    parseTplBlock
                                        lines
                                        (i + 1)
                                        j
                                        (indent
                                         + (if hasNested then
                                                (firstContentRel (i + 1) j (indent + 4)) - indent
                                            else
                                                4))
                                finally
                                    tplLoopNames.Value <- outer

                            match body with
                            | Result.Error e -> Result.Error e
                            | Result.Ok body -> units j (UFor(binder, src, body) :: acc)
                    elif text.StartsWith "- " || text.TrimEnd() = "-" then
                        let rawInline = if text.TrimEnd() = "-" then "" else text.Substring 2

                        // `- $- <content>` removes the matching item
                        // [D:yaml-nodes]; the sigil needs content to match
                        let isDropItem = rawInline.StartsWith "$- " || rawInline.TrimEnd() = "$-"

                        let inlinePart, inlineCol =
                            if isDropItem then
                                (if rawInline.TrimEnd() = "$-" then
                                     ""
                                 else
                                     rawInline.Substring 3),
                                col + 5
                            else
                                rawInline, col + 2

                        let itemR =
                            match Yaml.blockHeader inlinePart with
                            | Some(Result.Error msg) -> Result.Error(msg, inlineCol)
                            | Some(Result.Ok keep) -> tplBlockScalar lines (i + 1) j keep inlineCol |> Result.map YtItem
                            | None ->

                                if inlinePart.Trim() = "" then
                                    if hasNested then
                                        let r1 = firstContentRel (i + 1) j (indent + 2)
                                        parseTplBlock lines (i + 1) j r1 |> Result.map YtItem
                                    else
                                        Result.Ok(YtItem(YtScalar("", false, spanAt col)))
                                else
                                    // the dash's gap sets the nested column: `-   x: 1`
                                    // puts its siblings at item+4, as Yaml.parse reads
                                    let gap = inlinePart.Length - inlinePart.TrimStart(' ').Length
                                    let inlineBody = inlinePart.Substring gap

                                    // compact item: the first entry (or a nested
                                    // sequence's first item, `- - x`
                                    // [D:yaml-inline-nested-seq]) lives on this line
                                    // at a virtual rel of item+2+gap
                                    let compact () =
                                        let shifted =
                                            Array.append
                                                [| (inlineCol + gap, indent + 2 + gap, inlineBody) |]
                                                lines[i + 1 .. j - 1]

                                        parseTplBlock shifted 0 shifted.Length (indent + 2 + gap) |> Result.map YtItem

                                    if inlineBody.StartsWith "- " || inlineBody.TrimEnd() = "-" then
                                        compact ()
                                    else
                                        match Yaml.splitKey inlinePart with
                                        | Some _ -> compact ()
                                        | None ->
                                            if hasNested then
                                                Result.Error(
                                                    (teach
                                                        Codes.yamlDistrict
                                                        "a scalar sequence item cannot have a nested block"),
                                                    col
                                                )
                                            else
                                                tplValueSlot inlineCol inlinePart |> Result.map YtItem

                        let itemR =
                            if not isDropItem then
                                itemR
                            else
                                match itemR with
                                | Result.Ok(YtItem(YtScalar("", false, _))) ->
                                    Result.Error(
                                        (teach
                                            Codes.yamlDistrict
                                            "a tombstone item removes what matches the content after it — write `- $- <value>` (or `- $- key: value` under by=)"),
                                        col
                                    )
                                | Result.Ok(YtItem t) -> Result.Ok(YtDropItem(t, spanAt col))
                                | other -> other

                        match itemR with
                        | Result.Error e -> Result.Error e
                        | Result.Ok item -> units j (UItem item :: acc)
                    else
                        match Yaml.splitKey text with
                        | None -> Result.Error("expected 'key:', '- ', or 'for … in …' in this yaml block", col)
                        | Some(rawKey, rest) ->
                            // a valueless key over a sequence at its own column
                            // (kubectl's flush-left form, [D:yaml-seq]): the
                            // sequence's items and their nested lines are the value
                            let isItemAt k =
                                let (_, r, t) = lines[k]
                                r = indent && (t.StartsWith "- " || t.TrimEnd() = "-")

                            let j0 = j

                            let j =
                                if rest.Trim() = "" && not hasNested && j < fin && isItemAt j then
                                    let mutable k = j

                                    while k < fin
                                          && (let (_, r, t) = lines[k] in tplTransparent t || r > indent || isItemAt k) do
                                        k <- k + 1

                                    k
                                else
                                    j

                            let flushSeq = j > j0

                            // a quoted key is literal, as a quoted value is:
                            // only a bare `$name` key splices
                            let quotedKey = text.StartsWith "\"" || text.StartsWith "'"

                            // key span: text start through the key's
                            // width — schema validation anchors here
                            let keySpan = {
                                Start = { Line = 1; Col = col }
                                End = { Line = 1; Col = col + rawKey.Length }
                            }

                            let keyR =
                                if rawKey.StartsWith "$" && not quotedKey then
                                    let kIdent = rawKey.Substring 1

                                    if isIdentWord kIdent then
                                        Result.Ok(YtKeySplice { Kind = EVar kIdent; Span = keySpan })
                                    else
                                        Result.Error("a key splice is $name (string-typed)", col)
                                else
                                    Result.Ok(YtKeyLit(rawKey, keySpan))

                            match keyR with
                            | Result.Error e -> Result.Error e
                            | Result.Ok key ->
                                let valueR =
                                    match Yaml.blockHeader rest with
                                    | Some(Result.Error msg) -> Result.Error(msg, col + text.Length - rest.Length)
                                    | Some(Result.Ok keep) ->
                                        tplBlockScalar lines (i + 1) j keep (col + text.Length - rest.Length)
                                    | None ->

                                        if flushSeq then
                                            parseTplBlock lines j0 j indent
                                        elif rest.Trim() = "" then
                                            if hasNested then
                                                let r1 = firstContentRel (i + 1) j (indent + 4)
                                                parseTplBlock lines (i + 1) j r1
                                            else
                                                Result.Ok(YtScalar("", false, spanAt col))
                                        elif hasNested then
                                            Result.Error("this key has both an inline value and a nested block", col)
                                        else
                                            tplValueSlot (col + text.Length - rest.Length) rest

                                match valueR with
                                | Result.Error e -> Result.Error e
                                | Result.Ok v -> units j (UPair(key, v) :: acc)

        match units start [] with
        | Result.Error e -> Result.Error e
        | Result.Ok us ->
            let hasPair =
                us
                |> List.exists (function
                    | UPair _ -> true
                    | _ -> false)

            let hasItem =
                us
                |> List.exists (function
                    | UItem _ -> true
                    | _ -> false)

            if hasPair && hasItem then
                Result.Error("this yaml block mixes 'key:' entries and '- ' items", firstCol)
            elif hasPair then
                us
                |> List.fold
                    (fun acc u ->
                        acc
                        |> Result.bind (fun es ->
                            match u with
                            | UPair(k, v) -> Result.Ok(YtPair(k, v) :: es)
                            | UFor(b, src, body) ->
                                match body with
                                | YtMap(entries, _) -> Result.Ok(YtForEntries(b, src, entries) :: es)
                                | _ ->
                                    Result.Error(
                                        (teach
                                            Codes.yamlDistrict
                                            "a for under a mapping must yield 'key: value' entries"),
                                        firstCol
                                    )
                            | UItem _ -> Result.Error("unreachable: mixed block", firstCol)))
                    (Result.Ok [])
                |> Result.map (fun es -> YtMap(List.rev es, spanAt firstCol))
            elif hasItem then
                us
                |> List.fold
                    (fun acc u ->
                        acc
                        |> Result.bind (fun its ->
                            match u with
                            | UItem it -> Result.Ok(it :: its)
                            | UFor(b, src, body) ->
                                let bodyItems =
                                    match body with
                                    | YtSeq(items, _) -> items
                                    | other -> [ YtItem other ]

                                Result.Ok(YtForItems(b, src, bodyItems) :: its)
                            | UPair _ -> Result.Error("unreachable: mixed block", firstCol)))
                    (Result.Ok [])
                |> Result.map (fun its -> YtSeq(List.rev its, spanAt firstCol))
            else
                // only for-units (or a single scalar/splice line)
                match us with
                | [ UFor(b, src, body) ] ->
                    match body with
                    | YtMap(entries, _) -> Result.Ok(YtMap([ YtForEntries(b, src, entries) ], spanAt firstCol))
                    | YtSeq(items, _) -> Result.Ok(YtSeq([ YtForItems(b, src, items) ], spanAt firstCol))
                    | other -> Result.Ok(YtSeq([ YtForItems(b, src, [ YtItem other ]) ], spanAt firstCol))
                | [] ->
                    // a single non-key non-item line: a scalar/splice document
                    let col, _, text = lines[start]

                    if fin > start + 1 then
                        Result.Error("expected 'key:', '- ', or 'for … in …' in this yaml block", col)
                    else
                        tplValueSlot col text
                | _ -> Result.Error("multiple for blocks need a surrounding mapping or sequence context", firstCol)

// decode a district's sentinel tail into (col, rel, content) lines and
// the end column — shared by the yaml and text districts [D:text-block]
let private districtTail: Parser<(int * int * string)[] * int, unit> =
    getPosition .>>. manySatisfy (fun c -> c <> districtClose)
    .>> opt (pchar districtClose >>. ws)
    |>> fun (tailP, tail) ->
        let parts = tail.Split sibSep
        // parts[0] is the empty prefix before the first sentinel
        let lineList = System.Collections.Generic.List<int * int * string>()
        let mutable colCursor = int tailP.Column

        for i in 1 .. parts.Length - 1 do
            let part = parts[i]
            let partStart = colCursor + 1 // past the sentinel char
            let rel = Yaml.indentOf part
            let content = part.Substring rel

            if content.TrimEnd() <> "" then
                // untrimmed: trailing whitespace is bytes inside a
                // block scalar; structure decisions Trim on their own
                lineList.Add((partStart + rel, rel, content))
            else
                // a blank district line is bytes inside a block
                // scalar [D:block-scalars]; the structure loops skip it
                lineList.Add((partStart, 0, ""))

            colCursor <- partStart + part.Length

        lineList.ToArray(), colCursor

// a schema's name as `schema=` takes it
let private schemaNameChar (c: char) =
    System.Char.IsLower c || System.Char.IsDigit c || c = '-'

let isSchemaName (s: string) : bool =
    s <> "" && s |> Seq.forall schemaNameChar

let private yamlSchemaMod: Parser<string, unit> =
    pstring " schema=" >>. many1Satisfy schemaNameChar

let private yamlPatchMod: Parser<string option, unit> =
    pstring " patch"
    >>. opt (pstring " by=" >>. many1Satisfy (fun c -> c <> ' ' && c <> sibSep))

let private yamlDistrictBody: Parser<Expr, unit> =
    attempt (
        // canonical modifier order: yaml [patch [by=<key>]] [schema=<name>]
        // — `by=` belongs to `patch` (a sequence merge key has no meaning
        // in a plain district), so the grammar nests it [D:yaml-nodes]
        getPosition .>> pstring "yaml" .>>. opt yamlPatchMod .>>. opt yamlSchemaMod
        .>> followedBy (pstring sibSepStr)
    )
    >>= fun ((startP, patchBy), schemaName) ->
        districtTail
        >>= fun (lines, colCursor) ->
            if lines |> Array.forall (fun (_, _, t) -> t = "") then
                failFatallyAtCol (int startP.Column) "this yaml block is empty"
            else
                let baseRel = let (_, r, _) = lines[0] in r

                match parseTplBlock lines 0 lines.Length baseRel with
                | Result.Error(msg, col) -> failFatallyAtCol col msg
                | Result.Ok tpl ->
                    let endCol = colCursor

                    preturn {
                        Kind = EYaml(tpl, schemaName, patchBy)
                        Span = {
                            Start = pos startP
                            End = { Line = int startP.Line; Col = endCol }
                        }
                    }

let private yamlDistrict = deepenAfter [ "yaml" ] yamlDistrictBody // [D:depth-guard]

// ---- the heredoc district [D:text-block] -----------------------------------
// Multiline content as lines — the yaml district's content half with
// the structure stripped away. `<<<` is the plain form: every byte is
// content, $ stays $. `$<<<` is the interpolated form: {expr} holes,
// {{ }} literal braces, $ still literal — the block forms mirror the
// string forms. Both yield seq<string> (a list of line strings), so
// File.write, command stdin and Seq composition take them unchanged.

let private heredocLinePart: Parser<InterpPart<Expr>, unit> =
    choice [
        pstring "{{" >>% IStr "{"
        pstring "}}" >>% IStr "}"
        pchar '{' >>. ws >>. holeExpr .>> pchar '}' |>> IExpr
        many1Satisfy (fun c -> c <> '{' && c <> '}') |>> IStr
    ]

let private heredocInterpLine: Parser<InterpPart<Expr> list, unit> =
    many heredocLinePart
    .>> (eof
         <|> (getPosition
              >>= fun p -> failFatallyAt p "a literal } in a $<<< line is }} ('{' opens a hole, '{{' a literal brace)"))

// a $$<<< splice line [D:heredoc-splice]: `$name` / `${expr}` substitute,
// `$$` is a literal `$`, and braces/quotes are literal (JSON just passes
// through). Reuses EInterp — the holes' node — so check and eval are
// unchanged; only the surface (splices, not `{}` holes) differs. A `$` not
// starting a name or `${` is a literal `$` (so `$1`/`$-` survive).
let private heredocSplicePart: Parser<InterpPart<Expr>, unit> =
    choice [
        pstring "$$" >>% IStr "$"
        // committed after `${`: a malformed splice is an error, never
        // literal text
        pstring "${" >>. ws >>. holeExpr .>> (pchar '}' <?> "'}' closing the ${ splice")
        |>> IExpr
        attempt (spanned (pchar '$' >>. many1Satisfy2 isIdentStart isIdentCont))
        |>> (fun (n, sp) -> IExpr { Kind = EVar n; Span = sp })
        pchar '$' >>% IStr "$"
        many1Satisfy (fun c -> c <> '$') |>> IStr
    ]

let private heredocSpliceLine: Parser<InterpPart<Expr> list, unit> =
    many heredocSplicePart .>> eof

let private heredocDistrictBody: Parser<Expr, unit> =
    attempt (
        // 0 = literal `<<<`, 1 = `{expr}` holes `$<<<`, 2 = `$var` splices
        // `$$<<<` [D:heredoc-splice] — longest marker first
        getPosition
        .>>. (pstring "$$<<<" >>% 2 <|> (pstring "$<<<" >>% 1) <|> (pstring "<<<" >>% 0))
        .>> followedBy (pstring sibSepStr)
    )
    >>= fun (startP, mode) ->
        districtTail
        >>= fun (lines, colCursor) ->
            if lines |> Array.forall (fun (_, _, t) -> t = "") then
                failFatallyAtCol (int startP.Column) "this heredoc block is empty"
            else
                let baseRel =
                    lines |> Array.pick (fun (_, r, t) -> if t <> "" then Some r else None)

                let items = System.Collections.Generic.List<Expr>()
                let mutable err: (int * string) option = None

                for (col, rel, content) in lines do
                    if err.IsNone then
                        let lineSpan len = {
                            Start = { Line = 1; Col = col }
                            End = { Line = 1; Col = col + len }
                        }

                        if content = "" then
                            items.Add { Kind = EStr ""; Span = lineSpan 0 }
                        elif rel < baseRel then
                            err <- Some(col, "this heredoc line is dedented below the block's first line")
                        else
                            let lineText = System.String(' ', rel - baseRel) + content

                            let interpWith lineParser =
                                match runFragmentAt (col - (rel - baseRel)) lineText lineParser with
                                | Result.Ok parts ->
                                    items.Add {
                                        Kind = EInterp parts
                                        Span = lineSpan lineText.Length
                                    }
                                | Result.Error(m, ecol) -> err <- Some(ecol, m)

                            match mode with
                            | 1 -> interpWith heredocInterpLine // {expr} holes
                            | 2 -> interpWith heredocSpliceLine // $var splices
                            | _ ->
                                items.Add {
                                    Kind = EStr lineText
                                    Span = lineSpan lineText.Length
                                }

                match err with
                | Some(col, msg) -> failFatallyAtCol col msg
                | None ->
                    // trailing blanks clip — the block-scalar ruling
                    // ([D:block-scalars]: |+ rejected): a blank separating
                    // the block from the next statement is layout, not
                    // content. Interior blanks stay bytes.
                    while items.Count > 0
                          && (match items[items.Count - 1].Kind with
                              | EStr "" -> true
                              | _ -> false) do
                        items.RemoveAt(items.Count - 1)

                    preturn {
                        Kind = EList(List.ofSeq items)
                        Span = {
                            Start = pos startP
                            End = {
                                Line = int startP.Line
                                Col = colCursor
                            }
                        }
                    }

let private heredocDistrict =
    deepenAfter [ "<<<"; "$<<<"; "$$<<<" ] heredocDistrictBody // [D:depth-guard]

// a `<<<` that is not the line's last token never opened a block
// [D:text-block]: name it, instead of the expected-set dump (whose
// backtrack note talks about tab stops when a tab trails the marker)
let private heredocMarkerTeach: Parser<Expr, unit> =
    getPosition
    .>> silentGate (fun stream -> stream.Match "<<<" || stream.Match "$<<<" || stream.Match "$$<<<")
    >>= fun at ->
        failFatallyAt
            at
            (teach
                Codes.formPosition
                "a text block marker '<<<' must end its line — nothing may follow it, not even trailing spaces or tabs; the block is the indented lines below")

// after a `yaml` word: the rest of an assembler-armed marker line ends
// in a blank [D:yaml-marker-blanks] — the district's first content line
// is glued to the sentinel, a sibling statement's join is spaced
let private yamlBlankTailIn (rest: string) : bool =
    let cut = rest.IndexOf sibSep

    cut > 0
    && cut + 1 < rest.Length
    && rest[cut + 1] <> ' '
    && (let seg = "yaml" + rest.Substring(0, cut)

        (seg.EndsWith " " || seg.EndsWith "\t") && isYamlMarkerPiece (seg.TrimEnd()))

let private yamlBlankTail: Parser<unit, unit> =
    silentGate (fun stream -> yamlBlankTailIn (stream.PeekString 512))

// the `<<<` teaching for it, not a command `yaml` or an expected-set dump
let private yamlMarkerTeach: Parser<Expr, unit> =
    // a silent gate: `yaml` must never join an expected-token list
    getPosition
    .>> silentGate (fun stream ->
        let rest = stream.PeekString 516
        rest.StartsWith "yaml" && yamlBlankTailIn (rest.Substring 4))
    >>= fun at ->
        failFatallyAt
            at
            (teach
                Codes.formPosition
                "a yaml block marker must end its line — nothing may follow it, not even trailing spaces or tabs; the block is the indented lines below")

opp.TermParser <-
    choice [
        lambda
        functionExpr
        letIn
        ifExpr
        matchExpr
        forExpr
        pforExpr
        withinExpr
        pureExpr
        readonlyExpr
        planExpr
        retryExpr
        yamlDistrict
        yamlMarkerTeach
        heredocDistrict
        heredocMarkerTeach
        fromExpr
        toExpr
        tryForm
        orFailForm
        appChain
    ]

updateSourceRef.Value <-
    (let u = mkOpp true
     u.TermParser <- appChain
     u.ExpressionParser)

segOpp.TermParser <-
    choice [
        lambda
        functionExpr
        letIn
        ifExpr
        matchExpr
        withinExpr
        pureExpr
        readonlyExpr
        planExpr
        retryExpr
        fromExpr
        toExpr
        appChain
    ]

exprRef.Value <- opp.ExpressionParser

commaExprRef.Value <-
    expr .>>. many (attempt (str_ws "," >>. expr))
    |>> fun (first, rest) ->
        match rest with
        | [] -> first
        | _ ->
            let all = first :: rest

            {
                Kind = ETuple all
                Span = Span.union first.Span (List.last all).Span
            }

let private foldSeqExpr = Desugar.foldSeqExpr

// the sequencing separator [D:seq-commit][D:sibling-sentinel]: a
// user-typed ';' or the machine sibling sentinel. Both commit (no
// attempt) — a failing element must not un-consume the separator.
// the sentinel is unproduceable [D:sibling-sentinel], so it must never
// surface in an expected-set — relabel the whole separator as ';', the
// only form a user can type
let private seqSep = (str_ws ";" <|> str_ws sibSepStr) <?> "';'"

// interior command statements [D:interior-arming]: a command line is a
// legal statement wherever a block sequences (if bodies, lambda bodies,
// block-lets) — parsed by the same chain grammar as a let-RHS. Arming
// is positional: a non-final command arms as an effect here (EPipe into
// print — the for/do desugar, generalized); the final element stays the
// plain chain (capture-typed, the block's value) and the checker arms
// it when the context demands unit (the if-body case). Known heads and
// keywords fall through to the expression grammar exactly as the
// statement classifier decides.
// foreign control-flow words teach weir's spelling at statement
// positions (PLAN-dx-review D4) — reserved words (bar `def`
// [D:def-shape]), so they can never resolve as identifiers or PATH
// programs; the guard dominates the
// expecting-list [D:anchor-before-read]
/// the foreign words' keys, public so the diagnostic funnel can strip them
/// from expecting-lists — a word kept only to say "weir does not have
/// this" must never be offered as something the parser expects. One source:
/// this list, never a second copy.
let foreignKeywordWords = [ "while"; "return"; "try"; "def" ]

let private foreignKeywordTeachings = [
    "while",
    (teach
        Codes.foreignForm
        "'while' is not a weir word — a bounded loop is 'retry'/'poll'; iterate a seq with 'for x in xs do'")
    "return", (teach Codes.foreignForm "'return' is not a weir word — a function's last expression is its value")
    "try",
    (teach
        Codes.formPosition
        "'try' goes after a pipeline, not before a block — `<expr> |> try` gives an Option (None if it failed), `<expr> |> try result` a Result; for a failing command, `<command> | complete`; for cleanup that always runs, `within … always`")
    "def", (teach Codes.foreignForm "'def' is not a weir word — define with 'let f x = ...'")
]

// `def` is not reserved [D:def-shape]: `let def = 1` and `x.def` are
// ordinary names, so its teaching fires only on the definition
// statement's shape — `def <name> … =` (a lone `=`, not `==`/`<=`/`>=`)
let private defStatementShape: Parser<unit, unit> =
    followedBy (regex @"def[ \t]+[A-Za-z_][A-Za-z0-9_']*[^\n]*?(?<![=<>!])=(?!=)")

// the def teaching alone, for the command grammar: `def` is an ordinary
// word, so a body line a command spine reaches first (a let RHS's) would
// read `def g x = x` as a command line
let private defStatementGuard () : Parser<'a, unit> =
    let teach = foreignKeywordTeachings |> List.find (fst >> (=) "def") |> snd

    attempt (getPosition .>> defStatementShape .>> pstring "def")
    >>= fun at -> failFatallyAt at teach

let private foreignKeywordGuard () : Parser<'a, unit> =
    choice (
        foreignKeywordTeachings
        |> List.map (fun (w, teach) ->
            let shape = if w = "def" then defStatementShape else preturn ()

            // glued to a dash the word is a command name (`try-x`), as the
            // declaration keywords are
            attempt (
                getPosition
                .>> shape
                .>> pstring w
                .>> notFollowedBy (satisfy (fun c -> isIdentCont c || c = '-'))
            )
            >>= fun at -> failFatallyAt at teach)
    )

let private stmtElem: Parser<Choice<Expr, Expr>, unit> =
    let cmdTry: Parser<Expr, unit> =
        fun stream ->
            if exprParen.Value then
                ifail "plain parens are expression territory" stream
            else
                letRhsCmd stream

    // a value-headed pipe on a body statement belongs to that statement
    // [D:within-tail-pipe]: claim the `| cmd` tail per element, so a
    // block's inline pipe cannot escape to the enclosing expression
    // (`(within …) | cmd` spawned after the scope restored). Chain-classed
    // (Choice1) so armSeq arms a non-final one exactly like a
    // command-headed chain; expression parens stay pipe-free (cmdTry's
    // gate, same reason). A zero-stage claim (the arm-boundary stop)
    // stays an expression.
    let exprElem: Parser<Choice<Expr, Expr>, unit> =
        // the tail's look consumes nothing, so its messages join the
        // expression's own: each once [D:let-chain-linear]
        onceEach (
            commaExpr
            >>= fun e ->
                fun stream ->
                    if exprParen.Value then
                        Reply(Choice2Of2 e)
                    else
                        ((valueHeadedTail e
                          |>> fun e2 ->
                              if LanguagePrimitives.PhysicalEquality e2 e then
                                  Choice2Of2 e2
                              else
                                  Choice1Of2 e2)
                         <|> preturn (Choice2Of2 e))
                            stream
        )

    let cmdTry: Parser<Expr, unit> =
        fun stream ->
            let start = stream.Index
            let reply = cmdTry stream

            if reply.Status = ReplyStatus.FatalError && stream.Index > start then
                let rec firstMessage (l: ErrorMessageList) =
                    if isNull l then
                        None
                    else
                        match l.Head with
                        | :? ErrorMessage.Message as m when not (m.String.Contains internalLabelMarker) -> Some m.String
                        | _ -> firstMessage l.Tail

                match firstMessage reply.Error, cmdRouteTeach.Value with
                | Some _, Some(_, at) when at >= stream.Index -> ()
                | Some m, _ -> cmdRouteTeach.Value <- Some(m, stream.Index)
                | None, _ -> ()

            reply

    choice [
        foreignKeywordGuard ()
        attempt (cmdTry |>> Choice1Of2)
        envPrefixStmtGuard
        exprElem
    ]

let private armSeq (all: Choice<Expr, Expr> list) : Parser<Expr, unit> =
    let n = List.length all

    let armed =
        all
        |> List.mapi (fun i el ->
            match el with
            | Choice2Of2 e -> Result.Ok e
            | Choice1Of2 chain when i = n - 1 -> Result.Ok chain
            | Choice1Of2 chain when exitCodeSpine chain -> Result.Error chain.Span
            | Choice1Of2 chain ->
                Result.Ok {
                    Kind =
                        EPipe(
                            chain,
                            {
                                Kind = EVar "|print"
                                Span = chain.Span
                            }
                        )
                    Span = chain.Span
                })

    match
        armed
        |> List.tryPick (function
            | Result.Error sp -> Some sp
            | _ -> None)
    with
    | Some sp -> failFatallyAtCol sp.Start.Col (teach Codes.discard exitCodeDiscardMsg)
    | None ->
        preturn (
            foldSeqExpr (
                armed
                |> List.map (function
                    | Result.Ok e -> e
                    | _ -> failwith "unreachable")
            )
        )

seqExprRef.Value <-
    // a consumed separator commits to its element [D:seq-commit]: a
    // failing element must not un-consume it — the backtrack would
    // re-parse the tail outside its let-in scope, where check's
    // assume-resolver claims the then-unknown binding as a phantom command
    // …except when the next segment is a trailing `until`/`always`
    // keyword: the separator backs out so the owning parser (retry, the
    // bare within) consumes it — commands in the body already stopped
    // at the sentinel [D:until-argv-join]
    stmtElem
    .>>. many (
        attempt (seqSep .>> notFollowedBy (keyword "until" <|> keyword "always"))
        >>. stmtElem
    )
    >>= fun (first, rest) ->
        match rest with
        | [] ->
            match first with
            | Choice1Of2 e
            | Choice2Of2 e -> preturn e
        | _ -> armSeq (first :: rest)

let private segExpr = segOpp.ExpressionParser


let cmdWordChar c =
    not (System.Char.IsWhiteSpace c)
    && c <> '|'
    && c <> '('
    && c <> ')'
    && c <> '"'
    && c <> '\''
    && c <> '$'
    // command mode stops at the machine sibling boundary
    // [D:sibling-sentinel]; a user ';' is still a bareword (prior-bleed)
    && c <> sibSep
    // and at the record/list field boundary [D:field-sep-sentinel]
    && c <> fieldSep

let private cmdWord = many1Satisfy cmdWordChar

let private isIdentLike (w: string) =
    isIdentStart w[0] && w |> Seq.forall isIdentCont

let private singleQuoted =
    spanned (between (pchar '\'') (pchar '\'') (manySatisfy ((<>) '\'')) |>> EStr)
    |>> mkExpr
    .>> ws

// A splice glued into a word under construction is fatal [D:argv-splat]:
// the glued prefix would silently drop (`--flag=$x` → `["--flag="; x]`),
// so name the two honest spellings. Shared by `$x` and `$@xs` — the
// scalar path teaches its own fix, the splat path teaches per-element.
let private notMidWord (teach: string) : Parser<unit, unit> =
    // consume the '$' then anchor back [D:anchor-before-read]: the sibling
    // cmdArg alternatives all fail at the '$', so a non-consuming fatal
    // merges their expected-set into a dump — consuming clears it
    (previousCharSatisfiesNot (fun c -> c = ' ' || c = '\t') >>. getPosition
     >>= fun at -> pchar '$' >>. failFatallyAt at teach)
    <|> preturn ()

// does the word-under-construction (back to the last whitespace) contain a
// path separator? [D:argv-splat] — a path splice wants interpolation or
// Path.combine, not the space repair, which would split one path into two
// arguments (`./dir/ $x` is a directory and a separate operand). Non-
// consuming: peeks backward over the already-read word from the `$`.
let private wordHasPathSep: Parser<bool, unit> =
    fun stream ->
        let mutable off = -1
        let mutable found = false
        let mutable scanning = true

        while scanning do
            let c = stream.Peek off

            if c = FParsec.CharStream.EndOfStreamChar || c = ' ' || c = '\t' then
                scanning <- false
            elif c = '/' then
                found <- true
                scanning <- false
            else
                off <- off - 1

        Reply found

// argv pieces do not concatenate [D:argv-splat]: every piece is one
// whole word, and before this guard an adjacent piece silently became
// its own argument — `$root/*` ran as `$root` then `/*` (the Steam
// shape, reproduced), `--flag="v"` passed `--flag=` and `v` separately.
// A piece may start only after whitespace, `|`, an opener, or the
// sibling sentinel; the `$`-starting pieces keep notMidWord's more
// specific teach (this guard passes `$` through to them).
// a quoted piece glued to a plain prefix (`jsonpath='…'`, `--flag="v"`)
// is the pasted-command shape of the refusal below [D:glued-quote-repair]:
// the whole word, quoted, is the repair, so the stream's own text builds
// it. None when either side is anything but plain text, or the piece is
// glued on its far side too
let private gluedQuoteRepair: Parser<string option, unit> =
    fun stream ->
        let eos = FParsec.CharStream.EndOfStreamChar

        let edge (c: char) =
            c = eos || System.Char.IsWhiteSpace c || c = sibSep

        let q = stream.Peek()

        if q <> '\'' && q <> '"' then
            Reply None
        else
            let prefix = System.Text.StringBuilder()
            let mutable off = -1

            while not (edge (stream.Peek off)) && stream.Peek off <> '|' && stream.Peek off <> '(' do
                prefix.Insert(0, stream.Peek off) |> ignore
                off <- off - 1

            let body = System.Text.StringBuilder()
            let mutable i = 1
            let mutable closed = false

            while not closed && stream.Peek i <> eos && stream.Peek i <> '\n' do
                let c = stream.Peek i

                if c = q then
                    closed <- true
                elif c = '\\' && q = '"' && stream.Peek(i + 1) <> eos then
                    body.Append(c).Append(stream.Peek(i + 1)) |> ignore
                    i <- i + 2
                else
                    body.Append c |> ignore
                    i <- i + 1

            let after = stream.Peek(i + 1)
            let plain = prefix.ToString() |> Seq.forall (fun c -> not ("'\"$\\(){}".Contains c))

            if
                closed
                && plain
                && prefix.Length > 0
                && not (Desugar.isTildeWord (prefix.ToString()))
                && (edge after || after = '|' || after = ')')
            then
                Reply(Some $"{q}{prefix}{body}{q}")
            else
                Reply None

let private notGluedPiece: Parser<unit, unit> =
    (previousCharSatisfiesNot (fun c -> System.Char.IsWhiteSpace c || c = '|' || c = '(' || c = sibSep)
     >>. getPosition
     >>= fun at ->
         gluedQuoteRepair
         >>= function
             // only a double quote a shell would expand is left to
             // refuse [D:glued-double-quote]
             | Some word when word.StartsWith "\"" ->
                 anyChar
                 >>. failFatallyAt
                         at
                         (teachF
                             Codes.commandArgument
                             $"argv words do not concatenate — a shell would expand the '$' inside these quotes, and weir passes it as written: quote the whole word for that text ({word}), or interpolate a binding (`$\"--flag={{x}}\"`)")
             | Some word ->
                 anyChar
                 >>. failFatallyAt
                         at
                         (teachF Codes.commandArgument $"argv words do not concatenate — quote the whole word: {word}")
             | None ->
                 anyChar
                 >>. failFatallyAt
                         at
                         (teach
                             Codes.commandArgument
                             "argv words do not concatenate — the glued piece would be its own argument; build one word (`$\"{root}/*\"`, or `Path.under dir name` for a path) or quote the whole word"))
    <|> preturn ()

let private spliceVar =
    // gate the mid-word check behind the `$` (as splat gates behind `$@`)
    // so it fires only on an actual splice, never on a plain bareword. The
    // hint is context-sensitive [D:splice-path-hint]: a path-ish word leads with
    // interpolation/Path.combine (the space repair is wrong for a path), a
    // flag-ish word leads with the space.
    lookAhead (pchar '$')
    >>. (wordHasPathSep
         >>= fun isPath ->
             notMidWord (
                 if isPath then
                     (teach
                         Codes.commandArgument
                         "a splice cannot join a path under construction — spell it as one interpolated arg (`$\"dir/{x}\"`), or `Path.under dir name` for a filesystem path; a space (`dir/ $x`) would pass two arguments, not one path")
                 else
                     (teach
                         Codes.commandArgument
                         "a splice cannot join a word under construction — spell it with a space (`--flag $x`) or an interpolated arg (`$\"--flag={x}\"`)")
             ))
    // bash's `${NAME}` [D:env-sigil]: name the spelling, as the other
    // `$` teaches do
    >>. ((lookAhead (pstring "${") >>. getPosition
          >>= fun at -> pchar '$' >>. failFatallyAt at bashBracesTeach)
         <|> preturn ())
    >>. splicePath (skipChar '$')
    .>> ws

// $@name / $@(expr) — the argv splat [D:argv-splat]: N words, never
// re-split. `$@"` stays the parked interpolated-verbatim opener's
// cell (lookahead-decided, pinned); mid-word adjacency is fatal — N
// words cannot live inside one word under construction.
let private spliceSplat: Parser<Expr, unit> =
    lookAhead (attempt (pstring "$@" .>> notFollowedBy (pchar '"')))
    >>. notMidWord (
        teach
            Codes.commandArgument
            "a splat cannot join a word under construction — map the prefix onto the elements, or pass it as a separate argument"
    )
    >>. spanned (
        attempt (splicePath (skipString "$@"))
        <|> (pstring "$@"
             >>. ((pchar '(' >>. ws >>. withExprParen true (clearStmtLetCmd seqExpr)
                   .>> ws
                   .>> pchar ')')
                  <?> "a name or (expr) after '$@' — the argv splat"))
    )
    |>> (fun (inner, span) -> { Kind = ESplat inner; Span = span })
    .>> ws

// $*name / $*(expr) — the join splice [D:join-splice]: ONE word, the
// seq<string>'s elements joined with a line break; an empty seq is one
// empty word. Sugar for `(Str.join "\n" xs)`, so the checker and the
// spawn boundary see an ordinary string argument
let private spliceJoin: Parser<Expr, unit> =
    lookAhead (pstring "$*")
    >>. notMidWord (
        teach
            Codes.commandArgument
            "a join splice cannot join a word under construction — pass it as its own argument (`--flag $*xs`), or build the word: `$\"--flag={xs |> Str.join \"\\n\"}\"`"
    )
    >>. spanned (
        (attempt (pstring "$*" >>. spanned rawWord)
         .>>. many (attempt (pchar '.' >>. spanned rawWord))
         |>> fun ((n, sp), fields) ->
             fields
             |> List.fold
                 (fun target (f, fsp) -> {
                     Kind = EField(target, f, fsp)
                     Span = { Start = sp.Start; End = fsp.End }
                 })
                 { Kind = EVar n; Span = sp })
        <|> (pstring "$*"
             >>. ((pchar '(' >>. ws >>. withExprParen true (clearStmtLetCmd seqExpr)
                   .>> ws
                   .>> pchar ')')
                  <?> "a name or (expr) after '$*' — the join splice"))
    )
    |>> (fun (inner, span) ->
        let at k = { Kind = k; Span = span }
        at (EApp(at (EApp(at (EVar "|strJoin"), at (EStr "\n"))), inner)))
    .>> ws

let private isTildeWord = Desugar.isTildeWord
let private tildeExpr = Desugar.tildeExpr

// `@"…"` is not an argv word [D:argv-at-raw]: `@` is argv text (curl's
// `@file`), so `-d @"my file"` reading as a verbatim string would drop it
let private verbatimArgTeach: Parser<Expr, unit> =
    getPosition
    >>= fun at ->
        // remembered for the line [D:reifier-stage-teach]: inside a let the
        // refusal is a backtrack, and a later route's error would win
        anyChar
        >>. failChain
                (teach
                    Codes.commandArgument
                    "a verbatim string `@\"…\"` is not an argv word — `@` is meaningful argv text (curl's `@file`). For a literal `@` argument quote the whole word (`\"@my file\"`, `$\"@{path}\"`); for a verbatim string bind it first (`let p = @\"C:\\x\"`) and splice `$p`")
                (spanAt at)

let private cmdArgStops (stopAtIn: bool) (stopAtThen: bool) (stopAtElse: bool) =
    let stopWord (w: string) =
        notFollowedBy (attempt (pstring w .>> notFollowedBy (satisfy cmdWordChar)))

    let bareword =
        // the machine boundary, arg face [D:yaml-district]: a bareword
        // glued to the sentinel can only be the assembler's yaml wrap
        // (`yaml schema=x` + glued sentinel) — statement joins space it.
        // Refusing here makes the command path fall through to the
        // district arm, exactly as the head guard does for bare `yaml`.
        // a single-quoted literal that ends the word joins it: one
        // argument, `--format='a b'` [D:glued-single-quote]
        let gluedLiteral =
            attempt (
                pchar '\'' >>. manySatisfy ((<>) '\'')
                .>> pchar '\''
                .>> notFollowedBy (satisfy Desugar.gluesOn)
            )

        // and a double-quoted one a shell would not expand
        // [D:glued-double-quote]
        let gluedDouble =
            attempt (
                notFollowedBy (pstring "\"\"\"") >>. pchar '"' >>. manyStrings stringChar
                .>> pchar '"'
                .>> notFollowedBy (satisfy Desugar.gluesOn)
                >>= fun body -> if Desugar.shellInert body then preturn body else pzero
            )

        let gluedLiteral = gluedLiteral <|> gluedDouble

        let core =
            spanned (
                cmdWord
                >>= fun w ->
                    if Desugar.takesGluedLiteral w then
                        opt gluedLiteral |>> fun lit -> w + Option.defaultValue "" lit, lit.IsSome
                    else
                        preturn (w, false)
            )
            |>> (fun ((w, joined), span) ->
                if joined then
                    mkExpr (EStr w, span)
                elif isTildeWord w then
                    tildeExpr w span
                // a backslash word is bash's continuation or escape; it
                // parses to a marker the checker teaches [D:argv-backslash]
                elif w.StartsWith "\\" then
                    mkExpr (EVar("|backslash " + w), span)
                else
                    mkExpr (EStr w, span))
            .>> notFollowedBy (pchar sibSep)
            .>> ws

        // In a let RHS, a bareword `in` would silently become argv (the
        // let...in cliff); in an if/elif condition, a bareword `then`
        // would [D:if-succeeds]. Stop instead: the parse falls through
        // to the expression grammar / the keyword. Quote the word to
        // pass it to a command from those positions.
        let core = if stopAtThen then stopWord "then" >>. core else core
        // and in a then/elif body, a bareword `else`/`elif` is the if's
        // next clause [D:if-body-stop]
        let core =
            if stopAtElse then
                stopWord "else" >>. stopWord "elif" >>. core
            else
                core

        if stopAtIn then
            (atArgvIn <|> stopWord "in") >>. core
        else
            core

    // each guard is gated on its piece's opener (notMidWord's shape) so
    // the fatal fires only where a piece genuinely starts — never on the
    // `|` of `hi |grep` or the `)` that closes a capture
    // a line-end text block is never an argv word [D:arm-blocks]: the
    // expression chain's blockArgGuard, command face
    // silent when absent: the gate names no expected token
    let cmdBlockArgGuard =
        getPosition
        .>> silentGate (fun stream ->
            let atMarker (m: string) = stream.Match(m + sibSepStr)
            atMarker "<<<" || atMarker "$<<<" || atMarker "$$<<<")
        >>= fun at ->
            // failChain: the teaching survives a speculative head probe
            // (the value-headed tail's lookAhead) that would swallow it
            failChain
                (teach
                    Codes.formPosition
                    "a text block cannot be a command argument — bind it first (`let body = <<<`, the block below it) and pass the value: `$body`")
                { Start = pos at; End = pos at }

    // rawness is a kind, never positional [D:raw-strings]: a triple
    // quote is one word here as anywhere [D:argv-at-raw]
    choice [
        cmdBlockArgGuard
        lookAhead (pstring "\"\"\"") >>. notGluedPiece >>. tripleLit
        lookAhead (pchar '"') >>. notGluedPiece >>. strLit
        lookAhead (pchar '\'') >>. notGluedPiece >>. singleQuoted
        lookAhead (pstring "@\"") >>. notGluedPiece >>. verbatimArgTeach
        dollarAtTeach
        lookAhead (pstring "$\"\"\"") >>. notGluedPiece >>. interpRawLit
        lookAhead (pstring "$\"") >>. notGluedPiece >>. interpLit
        lookAhead (pstring "$(") >>. notGluedPiece >>. captureSigil
        spliceSplat
        spliceJoin
        spliceVar
        lookAhead (pchar '(') >>. notGluedPiece >>. parens
        lookAhead (satisfy cmdWordChar) >>. notGluedPiece >>. bareword
    ]

let private cmdArgWith (stopAtIn: bool) = cmdArgStops stopAtIn false false

let private cmdArg = cmdArgWith false
let private cmdArgLetRhs = cmdArgWith true
let private cmdArgIfBody = cmdArgStops true false true
let private cmdArgIfCond = cmdArgStops false true false

type private HeadKind =
    | ExternalHead
    | BuiltinHead
    // a command-head alias resolved to (real exe, fixed prefix args)
    // [D:command-head-alias]: the ECmd fold swaps the head to the exe and
    // prepends the prefix as literal argv (before the user's own args)
    | AliasedHead of exe: string * prefix: string list
    // ^$name / ^$(…) — a force-external value head [D:dynamic-head]:
    // the program string resolves at run time; argv stays typed argv
    | DynamicHead of display: string * head: Expr

// `NAME=value` words before a command head [D:env-prefix] — bash's
// one-line child env. The name is identifier-shaped and glued to `=` (and
// never `==`, so a condition like `x==1` is untouched); the value is one
// word (bare, quoted, spliced or interpolated) or nothing (`NAME= cmd`, an
// empty value). Only before a head: a later `CC=gcc` stays argv, as in bash.
// The value is glued to `=` by design, so it is read here, not by the argv
// piece parser (whose guard refuses glued pieces).
let private envValue: Parser<Expr, unit> =
    choice [
        lookAhead (pstring "$\"\"\"") >>. interpRawLit
        lookAhead (pstring "$\"") >>. interpLit
        lookAhead (pstring "$(") >>. captureSigil
        lookAhead (pstring "${") >>. failFatally bashBracesTeach
        // the value is one whole word too [D:argv-splat]: `FOO=$HOME/bin/x`
        // would otherwise end the value at the name and run `/bin/x`
        (spanned (pchar '$' >>. rawWord)
         .>> (fun stream ->
             if endsDollarWord (stream.Peek()) then
                 Reply(())
             else
                 Reply(
                     ReplyStatus.FatalError,
                     messageError (
                         teach
                             Codes.commandArgument
                             "an environment value is one whole word — text cannot be joined onto a `$` name here. Build it with an interpolated string: `NAME=$\"{$HOME}/bin\" cmd`"
                     )
                 )))
        |>> fun (n, sp) -> spliceName n sp
        lookAhead (pstring "\"\"\"") >>. tripleLit
        lookAhead (pchar '"') >>. strLit
        lookAhead (pchar '\'') >>. singleQuoted
        spanned cmdWord
        |>> fun (w, sp) ->
            if isTildeWord w then
                tildeExpr w sp
            else
                { Kind = EStr w; Span = sp }
    ]

let private envAssign: Parser<(string * Expr) * Span, unit> =
    attempt (
        spanned (
            (many1Satisfy2 isIdentStart isIdentCont
             .>> pchar '='
             .>> notFollowedBy (pchar '='))
            .>>. ((followedBy (satisfy (fun c -> c = ' ' || c = '\t')) >>% None)
                  <|> (envValue |>> Some))
            .>> ws
        )
    )
    |>> fun ((name, valueO), sp) ->
        let value = valueO |> Option.defaultValue { Kind = EStr ""; Span = sp }

        (name, value), sp

// a statement that is only env prefixes, or whose command did not resolve,
// teaches instead of reading `FOO` as a variable [D:env-prefix] — reached
// only after the command grammar refused the line
let private envPrefixGuard () : Parser<'a, unit> =
    attempt (lookAhead (getPosition .>>. many1 envAssign .>>. opt (spanned cmdWord)))
    >>= fun ((at, assigns), next) ->
        let (name, _), _ = List.head assigns

        let r = ambientResolver.Value

        match next with
        // the head is a weir name, which a prefix cannot run under
        | Some(w, sp) when
            isIdentLike w
            && r.IsKnown w
            && not (keywords.Contains w)
            && not (r.IsCommandCallable w)
            && (aliasHeadOf r w).IsNone
            ->
            failFatallyAtCol
                sp.Start.Col
                (teachF
                    Codes.shadowedCommand
                    $"'{w}' is a weir name, not a program, and an environment prefix sets a variable for one program — write `{name}=… ^{w}` for the program of that name, or scope weir code with `within env {name}=…` and an indented body")
        // a head that resolves was refused for another reason — that
        // route's error is the true one
        | Some(w, _) when
            isIdentLike w
            && (r.IsExternal w || (aliasHeadOf r w).IsSome || r.IsCommandCallable w)
            ->
            ifail "the head resolves; not an env-prefix failure"
        | Some(w, sp) when not (keywords.Contains w) ->
            failFatallyAtCol
                sp.Start.Col
                (teachF
                    Codes.cmdNotFound
                    $"command not found: {quoteData w} (after the environment prefix {quoteData name}=…) — `NAME=value cmd` sets a variable for that one command")
        | _ ->
            failFatallyAt
                at
                (teachF
                    Codes.foreignForm
                    $"'{name}=…' is not an assignment — weir binds values with `let`; `{name}=value cmd` sets an environment variable for that one command")

// a `\`-escaped command head (`\ls`, bash's alias bypass) teaches weir's
// `^` [D:argv-backslash] — reached only after the command grammar refused
let private backslashHeadGuard () : Parser<'a, unit> =
    attempt (getPosition .>> pchar '\\' .>> followedBy (satisfy isIdentStart))
    >>= fun at ->
        failFatallyAt
            at
            (teach
                Codes.foreignForm
                "weir has no `\\`-escape for commands — `^name` runs the PATH program, skipping aliases and builtins")

envPrefixStmtGuardRef.Value <- envPrefixGuard () <|> backslashHeadGuard ()

envAssignsFwdRef.Value <- many1 envAssign |>> Desugar.envAssignsList

// ^$name / ^$(…) — the dynamic head [D:dynamic-head]: `^` gains a
// `$`-splice alternative beside the literal — a runtime string can
// never be a weir binding, so a dynamic head is necessarily external
// and `^` already says exactly that. The value is one program, never
// re-lexed; the fatal spellings (^$@, ^$", bare ^$) are guarded
// ahead of the segment so their teachings survive the backtrack.
let private dynHead: Parser<HeadKind * string * Span, unit> =
    attempt (getPosition .>> pchar '^' .>> followedBy (pchar '$'))
    >>= fun startP ->
        (captureSigil |>> (fun e -> "$(…)", e)
         <|> (splicePath (skipChar '$')
              |>> fun e -> Weir.Ast.spliceDisplay Weir.Ast.sexpr e, e))
        .>> ws
        |>> fun (disp, e) ->
            let span = { Start = pos startP; End = e.Span.End }
            DynamicHead(disp, e), disp, span

// the head word is bounded [D:head-word-bound]: a resolvable command
// head is a PATH entry (a filename component, <=255 bytes), so an
// unbounded `cmdWord` here only ever helps the doomed command-mode
// attempt on a `;`-spine (`let x = b;b;b;…`) — where `;` is a bareword
// char, so the head scan swallowed the whole remaining line before
// failing, once per bareword: O(N^2). Capping the scan keeps every
// resolvable head byte-identical and makes the doomed attempt linear.
let private cmdHeadWord = manyMinMaxSatisfy 1 1024 cmdWordChar

// the literal head word, built once: the resolver enters only in its
// continuation inside commandSegment
let private litHeadWord: Parser<(char option * string) * Span, unit> =
    spanned (opt (pchar '^') .>>. cmdHeadWord)
    // the machine boundary [D:yaml-district]: a head glued to the
    // sentinel can only be the assembler's yaml-district wrap
    // (statement joins always space the sentinel) — never a command
    .>> notFollowedBy (pchar sibSep)
    // …and its marker+modifier face [D:yaml-schemas][D:yaml-nodes]:
    // a modifier suffix (` patch [by=<key>]` and/or ` schema=<name>`)
    // glued to the sentinel is the same wrap (`yaml patch`,
    // `yaml schema=x`); no user argv is ever glued, so the whole
    // segment refuses here and the parse falls through to the
    // district arm. The check-side resolver assumes unknown heads
    // are commands [D:assume-resolver], so without the patch face
    // `weir check` claimed a patch marker as a command while the
    // runner's hard resolver fell through correctly.
    .>> notFollowedBy (
        attempt (
            choice [ yamlPatchMod >>. opt yamlSchemaMod >>% (); yamlSchemaMod >>% () ]
            >>. pchar sibSep
        )
    )
    // …and a marker with a trailing blank [D:yaml-marker-blanks]: the
    // district arm teaches it, check's assume-resolver must not run it
    >>= (fun (((forced, w), _) as head) ->
        if forced.IsNone && w = "yaml" then
            notFollowedBy yamlBlankTail >>% head
        else
            preturn head)
    .>> ws

let private commandSegment
    (builtinHeads: bool)
    (argP: Parser<Expr, unit>)
    (sigilEnv: Expr option)
    (r: Resolver)
    : Parser<Expr, unit> =
    let litHead =
        litHeadWord
        >>= fun ((forced, w), span) ->
            if w[0] = '[' then
                // '[' never heads a command [D:bracket-heads-expression]: a line-head
                // string list would otherwise resolve to /usr/bin/[. The
                // external is still reachable by a dynamic head.
                if forced.IsSome then
                    failFatally (
                        teach
                            Codes.foreignForm
                            "'[' cannot begin a command — run `test` (the same program, with no closing `]`), or bind the name and run it: `let bracket = \"[\"` then `^$bracket … \"]\"`"
                    )
                else
                    // [D:value-headed-pipe] this fail is discarded at statement
                    // level (the expression grammar takes the list); it only
                    // surfaces in command-only contexts — a district or sigil
                    // interior — where it should teach the value-headed spelling
                    fail (
                        teach
                            Codes.commandArgument
                            "'[' is command mode here (a district or sigil interior takes command lines); feed a value into a command with a value-headed pipeline bound outside the block — `let out = xs | prog`"
                    )
            elif w.StartsWith "~/" then
                // a typed home path heads a command too [D:tilde], expanded
                // at run like an argv word; existence is check's warning,
                // as for any head
                preturn (DynamicHead(w, tildeExpr w span), w, span)
            elif forced.IsSome then
                // ^ forces PATH: the alias table is skipped [D:command-head-alias]
                if r.IsExternal w then
                    preturn (ExternalHead, w, span)
                else
                    failFatally (
                        teachF Codes.cmdNotFound $"command not found: {quoteData w}{didYouMean w (r.ExternalNames())}"
                    )
            elif isIdentLike w && (aliasHeadOf r w).IsSome then
                // the alias table is consulted before builtins and PATH, so
                // an alias shadowing a real name (`#alias ls = ls --color`)
                // wins here and `^ls` (above) is the bypass [D:command-head-alias]
                match aliasHeadOf r w with
                | Some(exe, prefix) -> preturn (AliasedHead(exe, prefix), w, span)
                | None -> ifail "not an alias"
            elif builtinHeads && isIdentLike w && r.IsCommandCallable w then
                preturn (BuiltinHead, w, span)
            elif isIdentLike w && (keywords.Contains w || r.IsKnown w) then
                ifail "known name; expression mode"
            elif Desugar.dashBinding r.IsKnown r w then
                ifail "a bound name minus a value; expression mode"
            elif r.IsExternal w then
                preturn (ExternalHead, w, span)
            else
                ifail "not an external command"

    let head = dynHead <|> litHead


    // the fatal `^$` spellings [D:dynamic-head], guarded outside the
    // head attempt (the `$@`-head guard's mechanism) so the teachings
    // survive the backtrack: a splat head, an interpolated head, and a
    // bare `^$` each name their repair
    let dynHeadGuards =
        choice [
            getPosition .>> attempt (pstring "^$@")
            >>= fun at ->
                failFatallyAt
                    at
                    (teach
                        Codes.commandArgument
                        "a splat cannot head a command (N words would be N heads) — a dynamic head takes one program: ^$name")
            getPosition .>> attempt (pstring "^$" .>> followedBy (pchar '"'))
            >>= fun at ->
                failFatallyAt
                    at
                    (teach
                        Codes.commandArgument
                        "an interpolated string cannot head a command — bind it first (let tool = $\"…\"), then run ^$tool")
            getPosition
            .>> attempt (pstring "^$" .>> notFollowedBy (satisfy (fun c -> isIdentStart c || c = '(')))
            >>= fun at ->
                failFatallyAt
                    at
                    (teach Codes.commandArgument "'^$' needs a name or a capture — a dynamic head is ^$name or ^$(…)")
        ]

    // consume the trigger, then anchor back [D:anchor-before-read]: a
    // non-consuming fatal here merges the head alternative's expected-set
    dynHeadGuards
    <|> (getPosition .>> pstring "$@"
         >>= fun at ->
             fun stream ->
                 // $@" is the F# reflex for interpolated-verbatim — teach the
                 // one spelling instead of the splat guard's message [D:interp-raw]
                 failFatallyAt
                     at
                     (if stream.Peek() = '"' then
                          (teach
                              Codes.literal
                              "no $@\"…\" — the raw interpolated spelling is $\"\"\"…\"\"\" (escapes off, {holes} on)")
                      else
                          (teach
                              Codes.commandArgument
                              "a splat cannot head a command (N words would be N heads); a command head is one program — a dynamic one is ^$name"))
                     stream)
    <|> (attempt (many envAssign .>>. head) .>>. many argP)
    |>> fun ((assigns, (kind, prog, span)), args) ->
        let sigilEnv = Desugar.segmentEnv sigilEnv assigns

        let fullSpan = {
            Start = span.Start
            End =
                (match args with
                 | [] -> span.End
                 | _ -> (List.last args).Span.End)
        }

        let buildBuiltinApp = Desugar.buildBuiltinApp

        match kind with
        | ExternalHead -> {
            Kind = ECmd(HeadLit prog, args, sigilEnv)
            Span = fullSpan
          }
        | DynamicHead(disp, he) -> {
            Kind = ECmd(HeadDyn(disp, he), args, sigilEnv)
            Span = fullSpan
          }
        | AliasedHead(exe, prefix) ->
            // swap the head to the real exe, prepend the fixed prefix as
            // literal argv words; the user's argv stays typed and unchanged
            // (`k get $x` still passes $x as one arg) [D:command-head-alias].
            // Prefix words carry the head's own span (source-free, but
            // located at the alias head for diagnostics).
            let prefixArgs = prefix |> List.map (fun a -> { Kind = EStr a; Span = span })
            let allArgs = prefixArgs @ args

            if r.IsCommandCallable exe then
                // the alias resolves to a builtin (cd) — apply it, never
                // HeadLit (that would spawn the external /usr/sbin/cd)
                buildBuiltinApp exe span allArgs
            else
                {
                    Kind = ECmd(HeadLit exe, allArgs, sigilEnv)
                    Span = fullSpan
                }
        | BuiltinHead -> buildBuiltinApp prog span args

type private Seg = Desugar.Seg

let private pipeSep = (attempt (pstring "|>") <|> pstring "|") .>> ws


let private segment
    (builtinHeads: bool)
    (argP: Parser<Expr, unit>)
    (sigilEnv: Expr option)
    (r: Resolver)
    : Parser<Expr, unit> =
    choice [ commandSegment builtinHeads argP sigilEnv r; segExpr ]

let private reifierEnd =
    let stopAt
        (flag: System.Threading.ThreadLocal<bool>)
        (word: Parser<string, unit>)
        (miss: string)
        : Parser<unit, unit> =
        fun stream ->
            if flag.Value then
                (attempt (word .>> notFollowedBy (satisfy cmdWordChar)) |>> ignore) stream
            else
                ifail miss stream

    // the let-RHS chain also ends at bare `in` [D:block-let-cmd] —
    // without this, `| succeeds in body` demotes the reifier to a
    // bareword stage
    let inStop =
        notFollowedBy atArgvIn >>. stopAt letCmdOk (pstring "in") "no in-stop here"

    // an if/elif condition's chain ends at `then` [D:if-succeeds] — the
    // in-stop shape one keyword over, gated so `then` is ordinary argv
    // everywhere else
    let thenStop = stopAt ifCondOk (pstring "then") "no then-stop here"

    // and a then/elif body's chain at its else/elif [D:if-body-stop]
    let elseStop =
        stopAt ifBodyOk (pstring "else" <|> pstring "elif") "no else-stop here"

    // a reifier also ends at a statement boundary [D:interior-arming] —
    // without this, `| orFail "m"` as an interior statement demoted the
    // reifier to a bareword stage (the addendum's cmd-not-found case)
    lookAhead (
        choice [
            pipeSep |>> ignore
            pchar ')' |>> ignore
            eof
            inStop
            thenStop
            elseStop
            attempt (pchar ';') |>> ignore
            attempt (pstring sibSepStr) |>> ignore
        ]
    )

let private reifierMarker (word: string) (mk: Span -> Seg) : Parser<Seg, unit> =
    attempt (
        spanned (pstring word .>> notFollowedBy (satisfy cmdWordChar))
        .>> ws
        .>> reifierEnd
    )
    |>> fun (_, span) -> mk span

let private completeMarker = reifierMarker "complete" Desugar.CompleteMarker
let private succeedsMarker = reifierMarker "succeeds" Desugar.SucceedsMarker

let private orFailMarker =
    attempt (
        spanned (pstring "orFail" .>> notFollowedBy (satisfy cmdWordChar)) .>> ws
        .>>. postfixAtom
        .>> reifierEnd
    )
    |>> fun ((_, span), msg) -> Desugar.OrFailMarker(msg, span)

// `| into` is refused where a reifier may stand [D:redirect]: the file
// sink is the redirect now
let private intoMarker: Parser<Desugar.Seg, unit> =
    getPosition .>> attempt (pstring "into" .>> notFollowedBy (satisfy cmdWordChar))
    >>= fun at ->
        failFatallyAt
            at
            (teach
                Codes.retired
                "'| into' is written with '>' in weir: `cmd > out.txt` replaces the file, `cmd >> out.txt` adds to it")

let private exitCodeMarker = reifierMarker "exitCode" Desugar.ExitCodeMarker
let private execMarker = reifierMarker "exec" Desugar.ExecMarker
let private lineMarker = reifierMarker "line" Desugar.LineMarker
let private textMarker = reifierMarker "text" Desugar.TextMarker
let private bytesMarker = reifierMarker "bytes" Desugar.BytesMarker

// `cmd | and <rest>` / `cmd | or <rest>` [D:cmd-chaining]: bash &&/||.
// The RHS is a full command line, parsed right-associatively (so `a | or
// b | or c` reads `a | or (b | or c)` and the left of each `or` is a lone
// command). `notFollowedBy cmdWordChar` keeps a command whose name begins
// with `and`/`or` (`android-tool`) an ordinary stage, not a marker.
// reached only when no command line parses after `| and`/`| or`: name
// what is there instead of FParsec's merged expected-list
let private chainRhsTeach (kw: string) (r: Resolver) : Parser<Expr, unit> =
    getPosition .>>. opt (lookAhead (many1Satisfy cmdWordChar))
    >>= fun (at, w) ->
        match w with
        | Some w when isIdentLike w && (keywords.Contains w || r.IsKnown w) ->
            // the resolver never picks the repair [D:value-chain-word]:
            // check assumes every head external, run does not, so both
            // name the weir-code repair and (for a name) the ^ spelling
            let weirFix =
                if kw = "and" then
                    (teach
                        Codes.foreignForm
                        "to run weir code when the command succeeds, use `if <command> | succeeds then …`")
                else
                    (teach
                        Codes.foreignForm
                        "to run weir code when the command fails, use `if not (<command> | succeeds) then …`")

            let fix =
                if keywords.Contains w then
                    weirFix
                else
                    $"{weirFix}; to run a program named {w}, write ^{w}"

            let what = if keywords.Contains w then "keyword" else "name"

            failChain
                (teachF
                    Codes.formPosition
                    $"'{w}' is a weir {what}, not a program — '| {kw}' must be followed by a command; {fix}")
                (spanAt at)
        | _ ->
            failChain
                (teachF
                    Codes.formPosition
                    $"'| {kw}' must be followed by a command, as in `<command> | {kw} <other command>`")
                (spanAt at)

// the RHS always admits a command-callable builtin head (`mkdir d | and
// cd d`) [D:cmd-chaining]: after `| and`/`| or` the text is a command
// line by construction, so the let-RHS/block grammar's `builtinHeads =
// false` (which keeps `let d = cd x` an application) does not carry
// into it; only the argv stop-words (`in`, `then`, `else`) do
let private chainMarker (kw: string) (mk: Expr * Span -> Seg) ap se r : Parser<Seg, unit> =
    attempt (spanned (pstring kw .>> notFollowedBy (satisfy cmdWordChar)) .>> ws)
    .>>. (cmdChainRhs true ap se r <|> chainRhsTeach kw r)
    |>> fun ((_, span), rhs) -> mk (rhs, span)

let private andMarker _bh ap se r : Parser<Seg, unit> =
    chainMarker "and" Desugar.AndMarker ap se r

let private orMarker _bh ap se r : Parser<Seg, unit> =
    chainMarker "or" Desugar.OrMarker ap se r

let private foldChain h rest =
    Desugar.foldChain (fun n -> ambientResolver.Value.BareHome n) h rest

let private foldChainP h rest : Parser<Expr, unit> =
    match foldChain h rest with
    | Result.Ok e -> preturn e
    | Result.Error(m, sp) -> failChain m sp

let private captureReifierMsg = Desugar.captureReifierMsg

// the pipe glyph, captured with its span [D:pipe-rhs-decides] — foldChain
// checks it against the right-hand stage kind (| for a program/reifier, |>
// for a function) and anchors the teaching error on the glyph
let private pipeSepSpanned: Parser<string * Span, unit> =
    spanned (attempt (pstring "|>") <|> pstring "|") .>> ws

// the fifth refusal cell [D:reifier-family-complete]: a stage that
// begins with a reifier name whose marker did not match (off the
// let-RHS spine, or trailing argv) must teach, never resolve the name
// on PATH — ambient PATH deciding what runs is the shape Property 2
// exists to deny. `^name` stays the escape for a real tool of that
// name (the caret refuses this guard by construction).
let private reifierStageGuard: Parser<Seg, unit> =
    attempt (
        getPosition
        .>>. (choice (reifierNames |> List.map pstring)
              .>> notFollowedBy (satisfy cmdWordChar))
        // inside a granted command-let span the guard stands down
        // [D:statement-lets] — the refused re-parse is backtrack
        // artifact; its fatal must not steal the true error's site
        >>= fun (at, name) ->
            if inGrantedRange at.Index then
                ifail "a granted route owns this stage"
            else
                preturn (at, name)
    )
    >>= fun (at, name) ->
        // what follows the word decides the teaching [D:reifier-stage-teach]
        lookAhead (manySatisfy (fun c -> c <> '\n' && c <> sibSep))
        >>= fun rest ->
            let rest = rest.Trim()

            let ends =
                rest = "" || rest.StartsWith "|" || rest.StartsWith ")" || rest.StartsWith ";"

            let msg =
                if name = "into" then
                    (teach
                        Codes.retired
                        "'| into' is written with '>' in weir: `cmd > out.txt` replaces the file, `cmd >> out.txt` adds to it")
                elif not ends then
                    (teachF
                        Codes.formPosition
                        $"'{name}' takes nothing after it — it turns the command before it into a value; put arguments on the command, before the '|'")
                else
                    reifierHereMsg name

            failFatallyAt at msg

// '||' in a command chain is the bash prior (PLAN-dx-review D2): the
// first '|' reads as the pipe, so the second lands at a stage position
// — teach the branch idiom instead of the stage expecting-list
let private doublePipeGuard: Parser<Seg, unit> =
    // `cmd | |> f`: a stage that is not there [D:empty-stage]. No other
    // reading of `| |>` exists, so the refusal is remembered as a chain
    // one is — in a lambda body or a let's value the command route is one
    // attempt among several, and a later route's error would hide it
    (getPosition .>> followedBy (pstring "|>")
     >>= fun at ->
         failChain
             (teach
                 Codes.formPosition
                 "a pipe stage is missing — nothing sits between '|' and '|>'; to hand the command's output on, drop the '|': cmd |> f")
             (spanAt at))
    <|> teachAt
            (pchar '|')
            (teach
                Codes.foreignForm
                "'||' does not chain commands in weir — write `cmd | or fallback`, or branch on the exit: if cmd | succeeds then ... else ... (a literal '||' argument needs quotes)")

// the match-arm boundary [D:match-arm-commands]: inside an arm body a
// `|` that opens the next arm (`| <pattern> ->` or `| <pattern> when`)
// ends the command chain rather than reading as a pipe stage. The `->`
// / `when` requirement is the discriminator — `| complete`, `| grep`,
// `| orFail "m"` have neither, so a reifier or program stage still binds
// to the `|`. Gated on the arm-body depth so no other chain pays the
// pattern lookahead; a pure lookAhead, consuming nothing.
let private armBoundaryAhead: Parser<unit, unit> =
    fun stream ->
        if matchArmDepth.Value > 0 then
            (attempt (
                lookAhead (
                    pstring "|" >>. ws >>. commaPats
                    // the next arm may be an or-pattern [D:or-patterns] —
                    // binder-free only, the arm's own law: `| line | _ ->`
                    // is a reifier stage and then an arm, never `line | _`
                    .>>. many orAlternative
                    >>= (fun (p, alts) ->
                        if
                            not alts.IsEmpty
                            && (p :: alts |> List.exists (fun a -> not (List.isEmpty (patLeafNames a))))
                        then
                            fail "a binding or-pattern is no arm boundary"
                        else
                            preturn ())
                    >>. (followedBy (str_ws "->") <|> followedBy (keyword "when"))
                )
            ))
                stream
        else
            ifail "not in a match arm" stream

// `cmd |> try` [D:try-form]: the form catches an expression's raise; a
// command chain's stage is never one — the stage parses (the checker
// teaches the reifier, so no let-spine attempt can swallow the lesson)
let private tryCmdStage: Parser<Seg, unit> = tryForm |>> Desugar.Stage

// `cmd |> orFail` [D:orfail-form]: the form after a command chain's `|>`
// parses as a stage so the checker can teach the reifier `| orFail "msg"`
let private orFailCmdStage: Parser<Seg, unit> = orFailForm |>> Desugar.Stage

let private pipedStages (builtinHeads: bool) (argP: Parser<Expr, unit>) (sigilEnv: Expr option) (r: Resolver) =
    many (
        notFollowedBy armBoundaryAhead >>. pipeSepSpanned
        >>= fun ((op, _) as sep) ->
            // after `|>`, `orFail` is the form, never the reifier [D:orfail-form]
            ((if op = "|>" then orFailCmdStage else pzero)
             <|> doublePipeGuard
             <|> completeMarker
             <|> succeedsMarker
             <|> exitCodeMarker
             <|> orFailMarker
             <|> intoMarker
             <|> execMarker
             <|> lineMarker
             <|> textMarker
             <|> bytesMarker
             <|> andMarker builtinHeads argP sigilEnv r
             <|> orMarker builtinHeads argP sigilEnv r
             <|> reifierStageGuard
             <|> tryCmdStage
             <|> (segment builtinHeads argP sigilEnv r |>> Desugar.Stage))
            |>> fun seg -> sep, seg
    )

// the def guard at the command line's type, built once
let private defStatementGuardCmd: Parser<Expr * ((string * Span) * Seg) list, unit> =
    defStatementGuard ()

let private cmdLineWith
    (builtinHeads: bool)
    (argP: Parser<Expr, unit>)
    (sigilEnv: Expr option)
    (r: Resolver)
    : Parser<Expr, unit> =
    defStatementGuardCmd
    <|> (commandSegment builtinHeads argP sigilEnv r
         .>>. pipedStages builtinHeads argP sigilEnv r)
    >>= fun (h, rest) -> foldChainP h rest

let private cmdLine (r: Resolver) : Parser<Expr, unit> = cmdLineWith true cmdArg None r

// deepen: sigils nest through command args ($(cmd $(cmd …))) without
// re-entering atom [D:depth-guard]
sigilChainImpl <- fun envO -> deepen (fun stream -> (cmdLineWith true cmdArg envO ambientResolver.Value) stream)

// the `| and`/`| or` RHS is a full command line, depth-guarded for the
// right-associative recursion [D:cmd-chaining]
cmdChainRhsImpl <- fun bh ap se r -> deepen (fun stream -> (cmdLineWith bh ap se r) stream)

// a single bare pipe `|` — not `|>` (expression pipe) or `||` (or)
let private singlePipe: Parser<unit, unit> =
    attempt (pchar '|' .>> notFollowedBy (anyOf "|>")) >>. ws

// gate [D:value-headed-pipe]: a single `|` then a head that
// resolves to an external command (an ECmd — a known/library
// head fails commandSegment and falls through to barePipeHint).
// The lookAhead consumes nothing; the stages re-parse from `|`.
// a chain word or a reifier is never the external head
// [D:value-chain-word]: under check's assume-resolver `and`/`line`
// read as programs, under run's they do not — both refuse here so the
// barePipeHint teaching is the one answer
let private valueHeadedGate =
    lookAhead (
        singlePipe
        >>. notFollowedBy (choice (("and" :: "or" :: reifierNames) |> List.map pstring) .>> reifierWordEnd)
        >>. (commandSegment true cmdArg None ambientProxy
             >>= fun seg ->
                 match seg.Kind with
                 | ECmd _ -> preturn ()
                 | _ -> ifail "value-headed pipe needs an external command head")
    )

let private valueHeadedStages = pipedStages true cmdArg None ambientProxy

let private valueHeadedStagesLetRhs =
    pipedStages true cmdArgLetRhs None ambientProxy

valueHeadedTailImpl <-
    // deepen: the tail re-enters the command grammar [D:depth-guard]
    fun lhs ->
        deepen (
            // a capture then a reifier: the gate refuses the reifier head, so
            // the capture's own teaching is raised here, check and run alike
            // [D:value-chain-word]
            (match lhs.Kind with
             | ECapture inner ->
                 attempt (
                     lookAhead (
                         singlePipe >>. getPosition
                         .>>. (choice (reifierNames |> List.map pstring) .>> reifierWordEnd)
                     )
                 )
                 >>= fun (at, name) ->
                     failFatallyAt
                         at
                         (teachBy
                             Codes.formPosition
                             "must directly follow a single external command segment"
                             (captureReifierMsg inner name))
             | _ -> ifail "not a capture head")
            <|> (valueHeadedGate
                 >>. (fun stream ->
                     if letRhsIn.Value then
                         valueHeadedStagesLetRhs stream
                     else
                         valueHeadedStages stream)
                 >>= foldChainP lhs)
        )

// let-RHS command lines stop at a bareword `in` (see cmdArgWith), and
// command-callable builtins (cd) stay ordinary functions there —
// `let workdir = cd target` must apply the binding target, never read
// it as a bareword.
let private cmdLineLetRhs (r: Resolver) : Parser<Expr, unit> = cmdLineWith false cmdArgLetRhs None r

// deepen: a block let's command RHS re-enters the statement grammar
// through its args (cmd (let y = cmd (…))) [D:depth-guard]
let private ifBodyCmdShared = cmdLineWith false cmdArgIfBody None ambientProxy
let private letRhsCmdShared = cmdLineLetRhs ambientProxy

letRhsCmdRef.Value <-
    deepen (fun stream ->
        // a then/elif body's statement chain also stops at else/elif
        // [D:if-body-stop] — read at entry, so a sigil or paren interior
        // (its own argument parser) is untouched
        if ifBodyOk.Value then
            ifBodyCmdShared stream
        else
            letRhsCmdShared stream)

// the condition's command grammar [D:if-succeeds]: the let-RHS shape
// (no builtin heads — `myfunc x` in a condition is already expression
// application) with `then` stopping argv instead of `in`
ifCondCmdRef.Value <- cmdLineWith false cmdArgIfCond None ambientProxy

let private tySyn, private tySynRef = createParserForwardedToRef<Ty, unit>()
regexGroupTyRef.Value <- tySyn

// deepen: the type grammar nests through seq<…>/Option<…>/Map<…>/
// {| … |} exactly like the expression grammar's brackets [D:depth-guard]
tySynRef.Value <-
    deepen (
        choice [
            // a parenthesised type [D:function-types]: needed for a
            // function domain (`(unit -> string) -> string`) and so the
            // rendered form round-trips — formatTy parenthesises a
            // function domain, so the reader must accept those parens.
            // Committing on '(' is right: nothing else opens with it.
            between (str_ws "(") (str_ws ")") tySyn
            // the one-level rule reversed [D:anon-nesting]: the shape
            // parses anywhere a type is written — the canonical name is
            // the type (synthetic-nominal recursion for free); the fields
            // ride the pending table for the registration seams to drain
            anonShape
            |>> fun fields ->
                let n = anonRecordName fields
                pushAnonDef n fields
                TNamed(n, [])
            pchar '\'' >>. rawWord .>> ws |>> TVar
            rawWord
            >>= fun w ->
                match w with
                | "int" ->
                    // anchor at the measure's '<' [D:anchor-before-read]
                    getPosition .>>. opt (attempt (pchar '<' >>. rawWord .>> pchar '>')) .>> ws
                    >>= (fun (at, m) ->
                        match m with
                        | Some _ -> failFatallyAt at "units of measure are not supported; use bare int"
                        | None -> preturn TInt)
                | w when scalarTypes.ContainsKey w -> ws >>% scalarTypes[w]
                | "seq" -> ws >>. between (str_ws "<") (str_ws ">") tySyn |>> TSeq
                // a list is in memory [D:list-type]
                | "list" -> ws >>. between (str_ws "<") (str_ws ">") tySyn |>> (fun t -> TSeqK(t, TData))
                | w when keywords.Contains w -> fail (keywordMsg w)
                | w ->
                    // a qualified type name (`M.Spec`) names module M's
                    // type [D:qualified-type-names]; the checker resolves
                    // it through the import
                    opt (attempt (pchar '.' >>. rawWord))
                    >>= fun quald ->
                        let name =
                            match quald with
                            | Some sub -> w + "." + sub
                            | None -> w

                        ws >>. opt (between (str_ws "<") (str_ws ">") (sepBy1 tySyn (str_ws ",")))
                        |>> fun args -> TNamed(name, Option.defaultValue [] args)
        ]
        // t1 * t2 [* ...] is a tuple type [D:tuples-reversal]; `a -> b` is
        // a function type [D:function-types] — right-associative and looser
        // than `*` and generics (`int * string -> bool` is
        // `(int * string) -> bool`), matching the render path formatTy uses
        |> fun atom ->
            let tuple =
                sepBy1 atom (attempt (str_ws "*"))
                |>> function
                    | [ one ] -> one
                    | many -> TTuple many

            // bounded [D:arrow-chain-bound]: every walk of a type recurses
            // once per arrow
            getPosition .>>. sepBy1 tuple (str_ws "->")
            >>= fun (at, parts) ->
                if parts.Length > maxTypeArrows + 1 then
                    failFatallyAt
                        at
                        (teachF
                            Codes.typeArity
                            $"a function type of {parts.Length - 1} arrows — weir's bound is {maxTypeArrows}; pass a record instead of that many arguments")
                else
                    preturn (List.reduceBack (fun a b -> TFun(a, b)) parts)
    )

annotTySynRef.Value <- tySyn

// literal-only attribute arguments [D:attributes]
let private attrArgLit =
    choice [
        between (pchar '"') (pchar '"') (manyStrings stringChar) |>> AStr
        // a leading `-` is part of the literal [D:attr-negative-literal]:
        // `[<Default -1>]` is an int literal exactly as `-1` is anywhere
        getPosition
        .>>. (opt (getPosition .>> pchar '-')
              >>= function
                  | None -> many1Satisfy isDigit
                  // the consumed `-` would report an empty message
                  | Some at ->
                      (many1Satisfy isDigit
                       <|> failFatallyAt
                               at
                               (teach
                                   Codes.attribute
                                   "a '-' in an attribute argument must be followed by a number, as in [<Default -1>] — attribute arguments are literals"))
                      |>> fun d -> "-" + d)
        .>>. opt (
            attempt (
                fracUnitSuffix
                .>> notFollowedBy (satisfy (fun c -> System.Char.IsLetterOrDigit c || c = '_'))
            )
        )
        // [<Default 0.5>] — attrArgLit is its own tiny lexer
        // [D:floats]
        .>>. opt (attempt (pchar '.' >>. many1Satisfy isDigit))
        // the integer arms parse the digits into int64 [D:attr-int-overflow]:
        // a raw `int64 digits` cast throws OverflowException past the 64-bit
        // range (SIGABRT for the whole tool); TryParse turns it into the
        // integer-literal parser's located teaching. The fraction arm goes to
        // Double (finite-only, never throws). The unit arms also bound their
        // multiply so a large-but-in-range base cannot silently wrap past
        // Int64.MaxValue — the same range refusal, one shape.
        >>= fun (((at, digits), sfx), frac) ->
            let outOfRange () =
                failFatallyAt at $"attribute argument out of range (64-bit): {digits}"

            let scaled (n: int64) (factor: int64) : Parser<int64, unit> =
                // Int64 saturating check: |n| * factor overflows iff
                // |n| > MaxValue / factor (a negative n is bounded the same)
                if
                    factor <> 0L
                    && (n > System.Int64.MaxValue / factor || n < -(System.Int64.MaxValue / factor))
                then
                    outOfRange ()
                else
                    preturn (n * factor)

            match sfx, frac with
            | _, Some f ->
                preturn (
                    AFloat(
                        let v =
                            System.Double.Parse($"{digits}.{f}", System.Globalization.CultureInfo.InvariantCulture)

                        if v = 0.0 then 0.0 else v
                    )
                )
            | Some unit, _ ->
                match System.Int64.TryParse digits with
                | false, _ -> outOfRange ()
                | true, n ->
                    match unit with
                    | "ms" -> preturn (ADur n)
                    | "s" -> scaled n 1000L |>> ADur
                    | "m" -> scaled n 60000L |>> ADur
                    | "h" -> scaled n 3600000L |>> ADur
                    | "B" -> preturn (ASize n)
                    | "KiB" -> scaled n 1024L |>> ASize
                    | "MiB" -> scaled n (1024L * 1024L) |>> ASize
                    | "GiB" -> scaled n (1024L * 1024L * 1024L) |>> ASize
                    | _ -> scaled n (1024L * 1024L * 1024L * 1024L) |>> ASize
            | None, _ ->
                match System.Int64.TryParse digits with
                | true, n -> preturn (AInt n)
                | false, _ -> outOfRange ()
        keyword "true" >>% ABool true
        keyword "false" >>% ABool false
    ]
    .>> ws

let private attrSpec =
    spanned (ident .>>. opt attrArgLit)
    |>> fun ((name, arg), sp) -> { AName = name; AArg = arg; ASpan = sp }

let private attrList = str_ws "[<" >>. sepBy1 attrSpec fieldSepP .>> str_ws ">]"

// a record-decl field name dominates on a keyword [D:anchor-before-read]:
// typeDecl is committed past `type T = {`, so the fatal propagates (no
// enclosing attempt to swallow it, unlike the shared `ident`)
let private fieldNameDecl: Parser<string, unit> =
    getPosition .>>. spanned rawWord .>> ws
    >>= fun (at, (w, _)) ->
        if keywords.Contains w then
            // the repair has a name [D:wire-keys]: a wire key that
            // is a keyword rides the attribute on a declared record
            failFatallyAt
                at
                (teachF
                    Codes.reservedName
                    $"'{w}' is a keyword — for a wire key spelled '{w}', name the field and carry the key: [<Wire \"{w}\">] {w}Field: …")
        else
            preturn w

// stacked attribute lines (`[<Short "n">]` above `[<Default 5>]`) join
// with a space, so a field may carry several lists [D:attr-stacked-lines]
let private fieldDecl =
    many attrList .>>. (fieldNameDecl .>> str_ws ":") .>>. tySyn
    |>> fun ((attrs, name), ty) -> name, ty, List.concat attrs

let private recordBody =
    str_ws "{" >>. sepBy1 fieldDecl fieldSepP .>> str_ws "}" |>> DRecord

// `{| f: ty; … |}` — the adapter slot's anonymous shape
// [D:anon-records]: field names follow the declared-record law
// (fieldNameDecl), field types are the one type grammar (tySyn); no
// attrs, no docs — a foreign shape read once. `{|` is unambiguous in
// the slot (a record literal/update cannot sit there), and tySyn does
// not nest the form (a nested object needs a declared record).
slotTyArgsRef.Value <- attempt (between (str_ws "<") (str_ws ">") (sepBy1 tySyn (str_ws ",")))

slotTyRef.Value <- tySyn

anonShapeRef.Value <-
    // no attributes on an anonymous type [D:env-inline-type] (F#'s rule
    // too): Default/Wire/… need a declared record
    let attrFence: Parser<string * Ty, unit> =
        getPosition .>> followedBy (pstring "[<")
        >>= fun at ->
            failFatallyAt
                at
                (teach
                    Codes.attribute
                    "field attributes need a named type — declare `type T = { … }` and use T (an anonymous type takes no attributes)")

    between
        (attempt (pstring "{|") .>> ws)
        (str_ws "|}")
        (sepBy1 (attrFence <|> (fieldNameDecl .>> str_ws ":" .>>. tySyn)) fieldSepP)

let private caseDecl =
    // a case hosts attributes [D:attr-positions] — [<Wire>]/[<Other>]
    // ride here; validation is the checker's (position-scoped registry)
    // peek-validate-then-consume: a post-consumption fail reports past
    // the word (its trailing ws even crosses physical lines) — lookAhead
    // restores the position so the error lands on the constructor
    many attrList
    .>>. (lookAhead rawWord
          >>= fun w ->
              if keywords.Contains w then
                  failFatally (keywordMsg w)
              elif not (Char.IsUpper w[0]) then
                  failFatally (teach Codes.uppercaseName "constructor names must start with an uppercase letter")
              else
                  rawWord .>> ws >>= fun w -> opt (keyword "of" >>. tySyn) |>> fun ty -> w, ty)
    |>> fun (attrs, (w, ty)) -> w, ty, List.concat attrs

let private unionBody = opt (str_ws "|") >>. sepBy1 caseDecl (str_ws "|") |>> DUnion

let private typeParams =
    opt (between (str_ws "<") (str_ws ">") (sepBy1 (getPosition .>> pchar '\'' .>>. rawWord .>> ws) (str_ws ",")))
    >>= fun ps ->
        let ps = defaultArg ps []

        // a repeated parameter is named at its second spelling
        // [D:anchor-before-read]
        match
            ps
            |> List.indexed
            |> List.tryFind (fun (i, (_, n)) -> ps |> List.take i |> List.exists (fun (_, m) -> m = n))
        with
        | Some(_, (at, n)) ->
            failFatallyAt
                at
                (teachF Codes.duplicate $"duplicate type parameter '{n} — each type parameter is declared once")
        | None -> preturn (ps |> List.map snd)

// `validate <binder> = <expr>` [D:validated-types]: a contextual word —
// only after a declaration body, so `validate` stays an ordinary name
// everywhere else. The binder's names shadow PATH in the body, the
// param-ful let's rule [D:paramful-rhs]. Any declaration takes the
// clause here; the checker teaches where it belongs.
let private validateClause: Parser<Validator, unit> =
    attempt (spanned (pstring "validate" .>> notFollowedBy (satisfy isIdentCont)) .>> ws)
    .>>. binderParam
    .>> str_ws "="
    >>= fun ((_, kwSpan), binder) ->
        let body =
            paramLeafNames binder
            |> List.fold (fun (p: Parser<Expr, unit>) n -> withAmbientName n p) seqExpr

        body
        |>> fun b -> {
            Binder = binder
            Body = b
            Span = kwSpan
        }

// a type name is uppercase (the casing law) [D:type-name-upper]; the
// peek keeps the error on the name, as caseDecl's does. A scalar's own
// name goes through to the checker's refusal [D:scalar-names-reserved]
let private typeNameDecl: Parser<string, unit> =
    lookAhead (opt rawWord)
    >>= fun w ->
        match w with
        | Some w when
            not (keywords.Contains w)
            && not (Char.IsUpper w[0])
            && not (List.contains w [ "int"; "float"; "string"; "bool"; "unit"; "seq"; "list" ])
            ->
            failFatally (teach Codes.uppercaseName "type names must start with an uppercase letter")
        | _ -> ident

let private typeDecl =
    // a declaration-level attribute list precedes `type`
    // [D:attr-positions] ([<Tag "kind">] type K = …); once attrs are
    // consumed the decl is committed — anything but `type` next gets
    // the position teaching, never a backtrack into expression land
    getPosition .>>. opt attrList
    >>= fun (p, attrs) ->
        let core =
            pipe4
                (opt (attempt (declKeyword "pub" .>> followedBy (declKeyword "type")))
                 .>>. (declKeyword "type" >>. typeNameDecl .>>. typeParams .>> str_ws "="))
                (recordBody <|> unionBody)
                (opt validateClause)
                getPosition
                (fun (pub, (name, tps)) body validate e ->
                    SType {
                        Name = name
                        Pub = pub.IsSome
                        Params = tps
                        Body = body
                        Attrs = defaultArg attrs []
                        Validate = validate
                        Span = { Start = pos p; End = pos e }
                    })

        match attrs with
        | Some _ ->
            core
            <|> failFatally "attributes attach to record fields, union cases, and type declarations"
        | None -> core

// A top-level let RHS admits command mode: the RHS occupies the rest
// of the logical line, so commit-to-command semantics carry over.
// Expression-level `let ... in` stays expression-only — a greedy
// command grammar would eat `in x` as barewords.
// a top-level let from its `=` on: the head is topLet's, or a annotated
// name's (`let n: int = …`) [D:type-annotations]
let private topLetTail
    (pureMod: string option)
    (name: string)
    (pps: (Pattern * ParamAnnot list) list)
    (ret: (Ty * Span) option)
    : Parser<Stmt, unit> =
    let ps = List.map fst pps
    let annotated = withAnnots (List.collect snd pps) ret

    (rejectDupParams ps
     >>= fun () ->
         // RHS takes sequenced blocks too, and commands
         // [D:paramful-rhs] — param splices are boundary-safe.
         // params shadow PATH in their own RHS
         // [D:paramful-rhs] — bindings-beat-PATH; ^x still
         // reaches the binary
         let paramNames = ps |> List.collect paramLeafNames |> Set.ofList
         let r = ambientResolver.Value

         let r' = {
             r with
                 IsKnown = fun n -> Set.contains n paramNames || r.IsKnown n
         }

         // command-first body [D:sibling-sentinel]: the command
         // is one statement; the sentinel-separated tail (inner
         // block-lets and expressions) sequences after it, so
         // `cmd ⟨sib⟩ let x = … in body` parses as a real ESeq
         // instead of command mode over-running the boundary. A
         // user ';' after the command is still a bareword arg
         // (eaten by cmdArg), so only the machine sentinel splits.
         let rhsCmd =
             // the spine RHS memoizes its granted span too
             // [D:statement-lets]: topLet's attempt swallows the
             // arming fatals (the exit-discard teaching among
             // them), and the refused re-parse behind it must
             // fall through to the same teaching, not the $() one
             (fun stream ->
                 let off = stream.Index
                 let reply = letRhsCmdShared stream

                 if reply.Status = ReplyStatus.Ok then
                     grantedRhsRanges.Value.Add(struct (off, stream.Index))

                 reply)
             .>>. many (str_ws sibSepStr >>. stmtElem)
             >>= fun (h, rest) -> armSeq (Choice1Of2 h :: rest)

         let rhsP = rhsCmd <|> ((seqExpr >>= pipeOrHint))

         // the RHS spine carries the flag + the param-extended
         // resolver, so interior block lets parse commands with
         // params and earlier block names known [D:block-let-cmd]
         let withSpine (p: Parser<'a, unit>) : Parser<'a, unit> =
             fun stream ->
                 let saved = ambientResolver.Value
                 let savedMask = aliasMasked.Value
                 ambientResolver.Value <- r'
                 // a param beats the alias table [D:alias-binding-shadow]
                 aliasMasked.Value <- Set.union paramNames savedMask

                 try
                     (withLetCmd true p) stream
                 finally
                     ambientResolver.Value <- saved
                     aliasMasked.Value <- savedMask

         withSpine (rhsP .>> eof)
         |>> fun rhs ->
             let curried = curryParams ps (annotated rhs)

             let value =
                 match pureMod with
                 | Some _ ->
                     // the modifier is a pure region spanning the
                     // whole RHS (params included — the region
                     // wraps the curried lambda) [D:pure-stage1]
                     {
                         Kind = EWithin(Ast.WithinPure, None, None, None, curried)
                         Span = curried.Span
                     }
                 | None -> curried

             SLet(name, value))

let private topLet (_: Resolver) =
    attempt (
        // `let pure f …` [D:pure-stage1]: weir's first post-let modifier
        // (no let rec/inline/mutable exists) — a new let-head production,
        // one token, no list; desugars below to a body-spanning pure block
        keyword "let" >>. opt (attempt (keyword "pure"))
        .>>. (ident .>>. many annotatedParam .>>. opt resultAnnot)
        .>> str_ws "="
        >>= fun (pureMod, ((name, pps), ret)) -> topLetTail pureMod name pps ret
    )

// `pub let name (x: int) : int = …` [D:pub-let]: the let the word
// stands before; the checker reads the export off the statement's text
let private pubLet (r: Resolver) : Parser<Stmt, unit> =
    attempt (declKeyword "pub" .>> followedBy (keyword "let"))
    >>. (topLet r
         <|> failFatally (
             teach
                 Codes.export
                 "'pub let' exports a member with its implementation — write pub let name (x: <type>) : <type> = …"
         ))

// `let <keyword>` [D:anchor-before-read]: a keyword in the binder-name
// slot is always an error — dominate at the word so its teaching is not
// buried under the let-parsers' merged backtrack. Must fire outside any
// attempt (topLet's attempt would swallow the fatal); the peek engages
// only when the name is reserved, so every real binder falls through.
let private letKeywordGuard: Parser<Stmt, unit> =
    // scan the whole binder region for a keyword [D:anchor-before-read]:
    // the name, its params, and any destructure/param pattern. Finding a
    // reserved word in an identifier slot between `let` and the top-level
    // `=` is a lexical question, so the scan collects barewords while
    // skipping pattern delimiters ( ) [ ] { } , ; _ — no pattern parse,
    // no nesting logic. Fires outside any attempt (a stmtWith alternative
    // before topLet/SLetPat, whose attempts would swallow the fatal); the
    // scan stops at `=`, so a keyword in the RHS never counts as a binder.
    let binderTok =
        choice [
            getPosition .>>. spanned rawWord .>> ws |>> Some
            anyOf "()[]{},;_" .>> ws >>% None
        ]

    attempt (
        keyword "let" >>. many binderTok
        >>= fun toks ->
            match
                (match toks |> List.choose id with
                 // `let pure f …` [D:pure-stage1]: a leading `pure` with a
                 // binder after it is the purity modifier, not a binder —
                 // topLet owns it; `let pure = …` (nothing after) still
                 // teaches the keyword
                 | (_, ("pure", _)) :: (_ :: _ as rest) -> rest
                 | other -> other)
                |> List.tryPick (fun (at, (w, _)) ->
                    // true/false are literal patterns, not keyword names
                    // (patWord's rule) — a refutable binder, not a parse error
                    if keywords.Contains w && w <> "true" && w <> "false" then
                        Some(at, w)
                    else
                        None)
            with
            | Some hit -> preturn hit
            | None -> ifail "real binder(s)"
    )
    >>= fun (at, w) -> failFatallyAt at (keywordMsg w)

// `let name : <ty>` with no `=` — the parse succeeds so the checker can
// refuse it with the `pub let` it becomes [D:pub-let]
let private letSig: Parser<Stmt, unit> =
    attempt (keyword "let" >>. identSpanned .>> str_ws ":")
    >>= fun (name, nameSpan) ->
        spanned tySyn .>> ws
        >>= fun (ty, at) ->
            choice [
                eof >>% SSig(name, ty, nameSpan)
                // with a value it is a annotated binding [D:type-annotations]
                str_ws "=" >>. topLetTail None name [] (Some(ty, at))
                failFatally "unexpected content after the signature's type"
            ]

// module + import statements [D:modules-v1] — top-level, no `=`, no body.
// A module/alias name is uppercase (the casing law: uppercase declares).
let private upperName (role: string) : Parser<string * Span, unit> =
    spanned rawWord .>> ws
    >>= fun (w, sp) ->
        if System.Char.IsUpper w[0] then
            preturn (w, sp)
        else
            fail (teachF Codes.uppercaseName $"{role} must be uppercase")

// `module` (name derived from the filename) or `module Name`
let private moduleDecl: Parser<Stmt, unit> =
    pipe2
        (attempt (spanned (pstring "module" .>> notFollowedBy (satisfy (fun c -> isIdentCont c || c = '-'))))
         .>> ws)
        (opt (upperName "a module name") .>> eof)
        (fun (_, kwSpan) nameOpt -> SModule(Option.map fst nameOpt, kwSpan))

// `import "path"` / `import "path" as Name` — the path is a literal string
// (resolution is check-time); anything else gets the teaching error
let private importDecl: Parser<Stmt, unit> =
    declKeyword "import"
    >>. (spanned (between (pchar '"') (pchar '"') (manyStrings stringChar)) .>> ws
         <|> failFatally (teach Codes.import "import takes a literal string path, e.g. import \"./lib/paths.weir\""))
    .>>. (opt (keyword "as" >>. upperName "an import alias") .>> eof)
    |>> fun ((path, pathSpan), aliasOpt) -> SImport(path, pathSpan, aliasOpt)

let private foreignKeywordGuardS: Parser<Stmt, unit> = foreignKeywordGuard ()
let private envPrefixGuardS: Parser<Stmt, unit> = envPrefixGuard ()
let private backslashHeadGuardS: Parser<Stmt, unit> = backslashHeadGuard ()

let private stmtWith (r: Resolver) =
    ws
    >>. choice [
        moduleDecl
        importDecl
        typeDecl .>> eof
        // destructuring let statement (pattern binder, expression RHS);
        // fully attempt-wrapped so `let (x, y) = v in body` backtracks
        // to the expression grammar's letIn form
        attempt (
            (keyword "let" >>. binderPat .>> str_ws "="
             >>= fun b ->
                 match b.PKind with
                 | PVar _
                 | PCase(_, None, None) -> ifail "plain binder takes the ident path"
                 | _ -> preturn b)
            .>>. ((seqExpr >>= pipeOrHint))
            .>> eof
        )
        |>> SLetPat
        foreignKeywordGuardS
        letKeywordGuard
        letSig
        pubLet r
        topLet r
        cmdLine r .>> eof |>> SCmd
        envPrefixGuardS
        backslashHeadGuardS
        (seqExpr >>= pipeOrHint) .>> eof |>> SExpr
    ]

let private noExternals = {
    Desugar.IsKnown = fun _ -> true
    Desugar.IsCommandCallable = fun _ -> false
    Desugar.IsExternal = fun _ -> false
    Desugar.ExternalNames = (fun () -> Seq.empty)
    Desugar.BareHome = (fun _ -> None)
    Desugar.AliasHead = fun _ -> None
    Desugar.IsBuiltinName = fun _ -> false
}

// Structured failure: the position travels as data
// [D:structured-parse-failure]. Message text is unchanged; Col is
// Some only for the single-logical-line case the runner translates.
type ParseFailure = {
    Message: string
    Col: int option
    Code: string
}

// Iterative max-depth probe [D:depth-guard] — the checker/evaluator
// walk the tree recursively, so a spine past the ceiling would overflow
// their stack; this measures depth without recursing (an explicit
// stack), then early-exits at the first over-limit node. Catches the
// operator/application/pipe/sequencing spines that parse shallow —
// and the pattern spines (a bare cons chain), which nest the same way.
type private DeepNode =
    | NExpr of Expr
    | NPat of Pattern

let private nodeSpan =
    function
    | NExpr e -> e.Span
    | NPat p -> p.PSpan

// the located site is the CHAIN that crossed the limit, not the deep
// leaf [D:depth-locate-chain]: a flat `a + b + …` or `x |> f |> …` nests
// along its left spine, so the deepest node is an arbitrary inner prefix
// (the 5th term, the 105th stage); each node carries the span of the
// outermost operator node of its spine, and a hit reports that
let private deepStack =
    new System.Threading.ThreadLocal<System.Collections.Generic.Stack<struct (DeepNode * int * Span option)>>(fun () ->
        System.Collections.Generic.Stack())

let private nodeTooDeep (root: DeepNode) : Span option =
    let stack = deepStack.Value
    stack.Clear()
    stack.Push(struct (root, 1, None))
    let mutable hit = None

    // a spine continues into the left operand of the same operator kind
    let spineOf (parent: Expr) (chain: Span option) = Some(defaultArg chain parent.Span)

    while hit.IsNone && stack.Count > 0 do
        let struct (node, d, chain) = stack.Pop()

        if d > maxDepth then
            hit <- Some(defaultArg chain (nodeSpan node))
        else
            match node with
            // a block's continuation is width, not depth [D:block-width]
            | NExpr({ Kind = ELet(_, _, v, body) }) ->
                stack.Push(struct (NExpr v, d + 1, None))
                stack.Push(struct (NExpr body, d, None))
            | NExpr({ Kind = ELetPat(p, v, body) }) ->
                stack.Push(struct (NPat p, d + 1, None))
                stack.Push(struct (NExpr v, d + 1, None))
                stack.Push(struct (NExpr body, d, None))
            | NExpr({ Kind = ESeq(a, rest) }) ->
                stack.Push(struct (NExpr a, d + 1, None))
                stack.Push(struct (NExpr rest, d, None))
            | NExpr({ Kind = EBinOp(op, l, r) } as e) ->
                stack.Push(struct (NExpr r, d + 1, None))

                match l.Kind with
                | EBinOp(op2, _, _) when op2 = op -> stack.Push(struct (NExpr l, d + 1, spineOf e chain))
                | _ -> stack.Push(struct (NExpr l, d + 1, None))
            | NExpr({ Kind = EPipe(a, f) } as e) ->
                stack.Push(struct (NExpr f, d + 1, None))

                match a.Kind with
                | EPipe _ -> stack.Push(struct (NExpr a, d + 1, spineOf e chain))
                | _ -> stack.Push(struct (NExpr a, d + 1, None))
            | NExpr e ->
                iterExprChildren (fun c -> stack.Push(struct (NExpr c, d + 1, None))) e

                for p in exprPats e do
                    stack.Push(struct (NPat p, d + 1, None))
            | NPat p ->
                for c in patChildren p do
                    stack.Push(struct (NPat c, d + 1, None))

    stack.Clear()
    hit

// a block's statements are width to the nesting limit [D:block-width],
// but the checker's walks go one statement inside the next: a run of
// them along one path is bounded too, well inside the stack the front
// end is given [D:block-run]
let maxBlockRun = 20000

let private blockTooLong (root: Expr) : Span option =
    let stack = System.Collections.Generic.Stack<struct (Expr * int)>()
    stack.Push(struct (root, 1))
    let mutable hit = None

    while hit.IsNone && stack.Count > 0 do
        let struct (e, run) = stack.Pop()

        if run > maxBlockRun then
            hit <- Some e.Span
        else
            match e.Kind with
            | ELet(_, _, v, body)
            | ELetPat(_, v, body) ->
                stack.Push(struct (v, run))
                stack.Push(struct (body, run + 1))
            | ESeq(a, rest) ->
                stack.Push(struct (a, run))
                stack.Push(struct (rest, run + 1))
            | _ ->
                for c in exprChildren e do
                    stack.Push(struct (c, run))

    hit

let private stmtNodes (s: Stmt) : DeepNode list =
    match s with
    | SLet(_, v)
    | SExpr v
    | SCmd v -> [ NExpr v ]
    | SLetPat(p, v) -> [ NPat p; NExpr v ]
    | SType { Validate = Some v } -> [ NPat v.Binder; NExpr v.Body ]
    | SType _
    | SSig _
    | SModule _
    | SImport _ -> []

let stmtExprs (s: Stmt) : Expr list =
    match s with
    | SLet(_, v)
    | SLetPat(_, v)
    | SExpr v
    | SCmd v -> [ v ]
    | SType _
    | SSig _
    | SModule _
    | SImport _ -> []

// expr |> cmd [D:pipe-rhs-decides]: the `|>` operator fed a value into a
// program (its RHS is headed by an external command). foldChain catches the
// command-chain mismatches; this catches the value-headed operator form,
// anchored on the offending program name.
let private pipeToCommand (r: Resolver) (root: Expr) : (Span * string option) option =
    let rec cmdHead (bound: Set<string>) (e: Expr) =
        match e.Kind with
        | EVar n when not (Set.contains n bound) && r.IsExternal n && not (r.IsKnown n) ->
            let teach =
                r.BareHome n
                |> Option.map (fun home ->
                    (teachF
                        Codes.moduleQualified
                        $"'{n}' is a bare module member — spell it '{home}.{n}' (bare names live in the REPL session)"))

            Some(e.Span, teach)
        | EApp(f, _) -> cmdHead bound f
        | _ -> None

    // Statement-local binders are in scope for this walk [D:statement-lets]:
    // a block-local `let pad …` inside a function body is not in the
    // resolver's env (that map holds completed statements only), and
    // under check's assume-command rule any command-shaped word claims
    // IsExternal — so without tracking, `… |> pad` inside the same
    // statement mis-reads as a program (the acme port's false positive).
    // Bindings beat PATH, block-locals included.
    let rec walk (bound: Set<string>) (e: Expr) =
        // a long block is width to the parser [D:block-width] but depth to
        // this walk: on a small stack (a test host, an embedder) it stops
        // with the depth diagnostic instead of overflowing; the CLI's
        // 256MB thread never gets here
        if not (System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()) then
            raise (DepthExceeded e.Span.Start)

        let kids b = tryPickExprChild (walk b) e

        match e.Kind with
        | ELet(n, _, v, body) ->
            match walk bound v with
            | Some hit -> Some hit
            | None -> walk (Set.add n bound) body
        | ELetPat(p, v, body) ->
            match walk bound v with
            | Some hit -> Some hit
            | None -> walk (Set.union (Set.ofList (patLeafNames p)) bound) body
        | ELambda(p, _, body) -> walk (Set.add p bound) body
        | ELambdaPat(p, body) -> walk (Set.union (Set.ofList (patLeafNames p)) bound) body
        | EMatch(scrut, arms) ->
            walk bound scrut
            |> Option.orElseWith (fun () ->
                arms
                |> List.tryPick (fun (p, guard, body) ->
                    let armBound = Set.union (Set.ofList (patLeafNames p)) bound

                    guard
                    |> Option.bind (walk armBound)
                    |> Option.orElseWith (fun () -> walk armBound body)))
        | EWithin(_, binder, arg, opts, body) ->
            let inner =
                binder
                |> Option.map fst
                |> Option.map (fun n -> Set.add n bound)
                |> Option.defaultValue bound

            [ arg; opts ]
            |> List.tryPick (Option.bind (walk bound))
            |> Option.orElseWith (fun () -> walk inner body)
        | ERetry(_, opts, watch, body, until) ->
            [ Some opts; watch; Some body ]
            |> List.tryPick (Option.bind (walk bound))
            |> Option.orElseWith (fun () -> until |> Option.bind (fun ((n, _), pred) -> walk (Set.add n bound) pred))
        | EPipe(_, rhs) -> cmdHead bound rhs |> Option.orElseWith (fun () -> kids bound)
        | _ -> kids bound

    walk Set.empty root

let private stmtShared = stmtWith ambientProxy

// the last-resort teacher [D:dump-teach]: a parse that still ends in
// FParsec's expected-token list is read once more at its error site, and
// the shapes users reach by reflex get the repair in their own words. One
// table, consulted only when nothing in the grammar taught.
let private dumpTeach (r: Resolver) (input: string) (idx: int) (msg: string) : string option =
    let lines = msg.Replace("\r", "").Split '\n'

    // a deliberate teaching FParsec merged beside the expected list
    let others =
        match lines |> Array.tryFindIndex (fun l -> l = "Other error messages:") with
        | Some i ->
            lines[i + 1 ..]
            |> Array.takeWhile (fun l -> l.StartsWith "  ")
            |> Array.map (fun l -> l.Trim())
            |> Array.filter (fun l -> l <> "" && not (l.Contains internalLabelMarker) && not (l.Contains "\\u0006"))
        | None -> [||]

    let idx = max 0 (min idx input.Length)
    let before = input.Substring(0, idx)
    let rest = input.Substring idx
    let beforeT = before.TrimEnd()

    let wordAt (t: string) =
        t
        |> Seq.takeWhile (fun c -> not (System.Char.IsWhiteSpace c) && c <> sibSep && c <> fieldSep)
        |> System.String.Concat

    let rx (p: string) (t: string) =
        let m = System.Text.RegularExpressions.Regex.Match(t, p)
        if m.Success then Some m.Groups[1].Value else None

    let lastIdent = rx @"(?:^|[\s(])([A-Za-z_][A-Za-z0-9_]*)$" beforeT

    // `ls /`: the `/` read as division, the error lands past it
    let pathAfterWord =
        let m =
            System.Text.RegularExpressions.Regex.Match(
                beforeT,
                @"(?:^|[\s(])([A-Za-z_][A-Za-z0-9_]*)\s+((?:\.{0,2}|~)/[^\s]*)$"
            )

        if m.Success then
            Some(m.Groups[1].Value, m.Groups[2].Value)
        else
            None

    let parenDepth =
        before
        |> Seq.sumBy (fun c ->
            if c = '(' then 1
            elif c = ')' then -1
            else 0)

    if not (msg.Contains "Expecting:") then
        None
    elif others.Length > 0 then
        Some(String.concat " " others)
    elif
        msg.Contains "'do'"
        && (try
                System.Text.RegularExpressions.Regex.IsMatch(
                    before,
                    @"\bp?for\s+\S.*?\sin\s(?!.*\bdo\b)",
                    System.Text.RegularExpressions.RegexOptions.Singleline,
                    System.TimeSpan.FromMilliseconds 100.0
                )
            with :? System.Text.RegularExpressions.RegexMatchTimeoutException ->
                false)
    then
        Some(teach Codes.loopForm "a for header ends with 'do' — `for x in xs do`, then the body indented below")
    // `x :: xs` builds nothing: the same glyph takes a sequence apart in a
    // pattern, which is where a reader meets it first
    elif rest.StartsWith "::" then
        Some(
            teach
                Codes.foreignForm
                "'::' takes a sequence apart in a pattern (`| x :: rest ->`); to put an element in front of one, write `Seq.append [x] xs`"
        )
    elif System.Text.RegularExpressions.Regex.IsMatch(rest, @"^-\s+-") then
        Some(
            teach Codes.operator "a prefix '-' is glued to its operand (-x) — to negate a negative, parenthesize: -(-x)"
        )
    elif rest.StartsWith "-" && beforeT.EndsWith "-" then
        if before.EndsWith "-" then
            Some(
                teach
                    Codes.foreignForm
                    "'--' is not an operator (weir has no decrement) — to negate a negative, parenthesize: -(-x)"
            )
        else
            Some(
                teach
                    Codes.operator
                    "a prefix '-' is glued to its operand (-x) — to negate a negative, parenthesize: -(-x)"
            )
    elif
        (rx @"^\|\s*([A-Za-z]+)(?![A-Za-z0-9_-])" rest
         |> Option.exists (fun w -> List.contains w reifierNames))
    then
        let name = (rx @"^\|\s*([A-Za-z]+)" rest).Value

        if name = "exec" then
            Some(
                teach
                    Codes.formPosition
                    "'| exec' hands the process over and never returns, so it can't sit inside an expression — write it as a statement of its own: `<command> | exec`"
            )
        else
            Some(
                teachF
                    Codes.formPosition
                    $"'| {name}' ends a command statement, so it can't sit inside an expression — bind it first: `let r = <command> | {name}`, then use r"
            )
    elif (rx @"^(import)(?![A-Za-z0-9_])" rest).IsSome then
        Some(
            teach
                Codes.formPosition
                "an import is a top-level statement — put it at column 0, outside any block, before the code that uses it"
        )
    elif
        System.Text.RegularExpressions.Regex.IsMatch(before, @"\$[A-Za-z_]*\($")
        && (rx @"^([A-Za-z_][A-Za-z0-9_]*)" rest |> Option.exists r.IsKnown)
    then
        let w = (rx @"^([A-Za-z_][A-Za-z0-9_]*)" rest).Value

        Some(
            teachF
                Codes.shadowedCommand
                $"'{w}' is a weir name, not a program — $(…) runs a program and captures its output; call {w} as weir code — `({w} …)`, without the `$` — or write $(^{w} …) for a program of that name"
        )
    elif rest.StartsWith ")" && beforeT.EndsWith "(" then
        Some(teach Codes.commandArgument "an empty '()' is not a command argument — quote literal text: \"()\"")
    elif rest.StartsWith ":" && not (rest.StartsWith "::") && parenDepth > 0 then
        Some(
            teach
                Codes.foreignForm
                "weir has no type annotation inside an expression — it infers the type, so drop the `: <type>`; a `let` annotates its parameters and its result: `let f (y: <type>) : <type> = …`"
        )
    elif
        (rest.StartsWith "/" || rest.StartsWith "./" || rest.StartsWith "~/")
        && lastIdent.IsSome
        || pathAfterWord.IsSome
    then
        let w, path =
            match pathAfterWord with
            // the error may land inside the word (`c++`): name all of it
            | Some(w, p) when before = beforeT -> w, p + wordAt rest
            | Some wp -> wp
            | None -> lastIdent.Value, wordAt rest

        Some(
            teachF
                Codes.shadowedCommand
                $"'{w}' is a weir name here, so {path} is read as weir code — quote the path (\"{path}\"), or run the program: ^{w} {path}"
        )
    elif (rx @"^\s*(ls|pwd)\s+[-\w./~*]" input).IsSome then
        // a command-name builtin with shell arguments [D:ls-command-teach]:
        // an argument weir cannot read as code (`c++`) fails here, before
        // the checker's own teaching can
        let w = (rx @"^\s*(ls|pwd)\s+[-\w./~*]" input).Value

        Some(
            teachF
                Codes.shadowedCommand
                $"'{w}' is a weir name here, so its arguments are read as weir code — run the program with ^{input.Trim()}"
        )
    elif
        lines |> Array.exists (fun l -> l.Trim() = "Expecting: end of input")
        && rest.Trim() <> ""
    then
        Some $"'{wordAt rest}' is left over — the statement is already complete before it"
    else
        None

// the oracle mode [D:hand-parser]: both parsers on every statement,
// any difference a failure — CI runs the whole battery this way
let private oracleMode =
    System.Environment.GetEnvironmentVariable "WEIR_PARSE_ORACLE" = "1"

let private colOf (p: Pos) : int option = if p.Line = 1 then Some p.Col else None

let private viaGrammar (r: Resolver) (input: string) : Result<Stmt, ParseFailure> =
    cmdRouteTeach.Value <- None

    match run stmtShared input with
    | Success(s, _, _) -> Result.Ok s
    | Failure(_, _, _) when chainTeach.Value.IsSome ->
        let m, sp = chainTeach.Value.Value

        // a chain the desugar refuses: a stage where it does not go, or
        // shell syntax weir does not take [D:shell-leftovers]
        Result.Error {
            Message = m
            Col = colOf sp.Start
            Code =
                (if Desugar.shellLeftoverTexts |> List.exists m.Contains then
                     Codes.foreignForm
                 else
                     Codes.formPosition)
        }
    | Failure(_, err, _) when
        (match cmdRouteTeach.Value with
         | Some(_, at) ->
             // a whole word further, or both errors name the same word
             err.Position.Line = 1L
             && at > err.Position.Index
             && at <= int64 input.Length
             && input.Substring(int err.Position.Index, int (at - err.Position.Index)).Contains ' '
         | None -> false)
        ->
        let m, at = cmdRouteTeach.Value.Value

        Result.Error {
            Message = m
            Col = Some(int at + 1)
            Code = taughtCode m
        }
    | Failure(msg, err, _) ->
        let col =
            if err.Position.Line = 1L then
                Some(int err.Position.Column)
            else
                None

        // the argv `in` mark is a tab the source never held [D:argv-in]:
        // the tab-stop note it draws describes nothing the user wrote
        let msg =
            if input.Contains "\tin" then
                msg.Replace("\r\n", "\n").Split '\n'
                |> Array.filter (fun l -> l.Trim() <> "Note: The column count assumes a tab stop distance of 8 chars.")
                |> String.concat "\n"
            else
                msg

        let msg =
            match col with
            | Some c ->
                // keep FParsec's position + snippet + caret head, the
                // shape every consumer strips, and swap the body
                let ls = msg.Replace("\r\n", "\n").Split '\n'

                let caret =
                    ls
                    |> Array.tryFindIndex (fun l -> l.Trim() <> "" && l.Trim() |> Seq.forall ((=) '^'))

                match dumpTeach r input (c - 1) msg, caret with
                | Some m, Some k -> String.concat "\n" (Array.append ls[..k] [| m |])
                | _ -> msg
            | None -> msg

        Result.Error {
            Message = msg
            Col = col
            Code = taughtCode msg
        }

/// the fast parser against the grammar on one statement: None when they
/// agree (tree, and the anonymous shapes each pushed), else the report
let parseOracle (r: Resolver) (input: string) : string option =
    ambientResolver.Value <- r
    parseDepth.Value <- 0
    grantedRhsRanges.Value.Clear()
    chainTeach.Value <- None

    try
        let held = Types.drainAnonDefs ()
        let fast = Fast.tryStmt r input
        let fastPushes = Types.drainAnonDefs ()

        let slow =
            try
                viaGrammar r input
            with
            | UnclosedString _ ->
                Result.Error {
                    Message = "unclosed string"
                    Col = None
                    Code = Codes.literal
                }
            | DepthExceeded _ ->
                Result.Error {
                    Message = "depth"
                    Col = None
                    Code = Codes.budget
                }

        let slowPushes = Types.drainAnonDefs ()

        for name, fields in held @ slowPushes do
            Types.pushAnonDef name fields

        // structural equality recurses per node: a tree past the depth
        // ceiling is refused by both paths' post-parse probe, so only the
        // probe's verdict is compared there
        let tooDeep (s: Stmt) =
            s |> stmtNodes |> List.exists (fun n -> (nodeTooDeep n).IsSome)

        match fast, slow with
        | None, _ -> None
        | Some f, Result.Ok g when tooDeep f && tooDeep g -> None
        | Some f, Result.Ok g when
            (fastPushes = slowPushes
             && (if input.Length < 2048 then
                     f = g
                 else
                     // a long statement nests along a sequence spine (width
                     // to the probe, depth to the comparison): compare on a
                     // thread with room for it
                     let mutable eq = false
                     let t = System.Threading.Thread((fun () -> eq <- (f = g)), 256 * 1024 * 1024)
                     t.Start()
                     t.Join()
                     eq))
            ->
            None
        | Some f, Result.Ok g ->
            let shapes =
                if (stmtExprs f |> List.map Ast.sexpr) = (stmtExprs g |> List.map Ast.sexpr) then
                    "agree"
                else
                    "differ"

            Some(
                $"the fast parser's tree differs from the grammar's (span-free shapes {shapes})\ninput: {input}\nfast:\n%A{f}\ngrammar:\n%A{g}"
                + (if fastPushes <> slowPushes then
                       $"\nfast pushes: %A{fastPushes}\ngrammar pushes: %A{slowPushes}"
                   else
                       "")
            )
        | Some f, Result.Error e ->
            Some
                $"the fast parser accepted what the grammar refuses\ninput: {input}\nfast:\n%A{f}\ngrammar: {e.Message}"
    finally
        ambientResolver.Value <- noExternals

let parseLineFull (r: Resolver) (input: string) : Result<Stmt, ParseFailure> =
    ambientResolver.Value <- r
    aliasMasked.Value <- Set.empty
    parseDepth.Value <- 0
    // per-line memo [D:statement-lets] — offsets are line-relative
    grantedRhsRanges.Value.Clear()
    chainTeach.Value <- None

    try
        try
            let parsed =
                if oracleMode then
                    match parseOracle r input with
                    | Some report -> failwith $"parse oracle: {report}"
                    | None ->
                        ambientResolver.Value <- r
                        viaGrammar r input
                else
                    match Fast.tryStmt r input with
                    | Some s -> Result.Ok s
                    | None -> viaGrammar r input

            match parsed with
            | Result.Ok s ->
                match s |> stmtNodes |> List.tryPick nodeTooDeep with
                | Some span ->
                    // the recursive parse already passed, so the depth is a flat
                    // chain's left spine [D:depth-guard]: name that repair
                    Result.Error {
                        Message =
                            $"expression nested too deeply (limit {maxDepth}) — a long chain (a + b + …, x |> f |> …) nests one level per operator; bind intermediates with let, or fold a list (Seq.sum, Seq.fold)"
                        Col = colOf span.Start
                        Code = Codes.budget
                    }
                // only a statement long enough to hold such a run is walked
                | None when
                    input.Length > maxBlockRun
                    && (s
                        |> stmtNodes
                        |> List.exists (fun n ->
                            match n with
                            | NExpr e -> (blockTooLong e).IsSome
                            | NPat _ -> false))
                    ->
                    let span =
                        s
                        |> stmtNodes
                        |> List.pick (fun n ->
                            match n with
                            | NExpr e -> blockTooLong e
                            | NPat _ -> None)

                    Result.Error {
                        Message =
                            $"a block runs more than {maxBlockRun} statements one after another — split it into functions"
                        Col = colOf span.Start
                        Code = Codes.budget
                    }
                | None ->
                    match s |> stmtExprs |> List.tryPick (pipeToCommand r) with
                    | Some(span, teach) ->
                        Result.Error {
                            Message = teach |> Option.defaultValue "'|>' applies functions; feed a program with '|'"
                            Col = colOf span.Start
                            Code =
                                match teach with
                                | Some said -> taughtCode said
                                | None -> Codes.notAFunction
                        }
                    | None -> Result.Ok s
            | Result.Error e -> Result.Error e
        with
        | UnclosedString(p, kind, closer) ->
            Result.Error {
                Message =
                    $"string literal not closed — the {kind} opened here needs its closing {closer}; strings are single-line (use \\n for a line break)"
                Col = colOf p
                Code = Codes.literal
            }
        | DepthExceeded p ->
            Result.Error {
                Message = $"expression nested too deeply (limit {maxDepth}, less on small stacks)"
                Col = colOf p
                Code = Codes.budget
            }
    finally
        ambientResolver.Value <- noExternals

let parseLine (r: Resolver) (input: string) : Result<Stmt, string> =
    parseLineFull r input |> Result.mapError _.Message

let parseStmt (input: string) : Result<Stmt, string> = parseLine noExternals input

let parseExpr (input: string) : Result<Expr, string> =
    match parseStmt input with
    | Result.Ok(SExpr e)
    | Result.Ok(SCmd e) -> Result.Ok e
    | Result.Ok _ -> Result.Error "expected an expression, got a declaration"
    | Result.Error msg -> Result.Error msg
