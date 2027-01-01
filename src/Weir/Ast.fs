module Weir.Ast

open Weir.Types

[<Struct>]
type Pos = { Line: int; Col: int }

// a struct like Pos: every node carries one, and as a record it was a
// heap object per node
[<Struct>]
type Span = { Start: Pos; End: Pos }

module Span =
    let union (a: Span) (b: Span) = { Start = a.Start; End = b.End }

type Pattern = { PKind: PatternKind; PSpan: Span }

and PatternKind =
    | PWildcard
    | PVar of string
    | PBool of bool
    | PInt of int64
    | PStr of string
    | PUnit
    | PTuple of Pattern list
    // irrefutable record patterns [D:record-patterns]: field name +
    // its span (the provenance anchor) + the sub-pattern; partial
    // field mention is the point (the row's native semantics)
    | PRecord of ((string * Span) * Pattern) list
    // qual: the module alias a qualified case names (`A.Case`) and its
    // span [D:qualified-case-patterns]; None for a bare case
    | PCase of ctor: string * arg: Pattern option * qual: (string * Span) option
    // the bespoke Regex pattern [D:regex-pattern] — one pattern kind,
    // not a general active-pattern mechanism. The literal is kept
    // verbatim (its backslashes belong to the regex engine); litSpan
    // aims check errors at the literal, not the whole pattern.
    // `groups` lines up with the binder's leaves when any carries a type,
    // and is empty when none does [D:regex-typed-groups]
    | PRegex of pattern: string * litSpan: Span * raw: bool * binder: Pattern * groups: RegexGroup option list
    // seq patterns [D:seq-patterns]: F#'s list spelling, seq semantics,
    // bounded force at the match site
    | PSeqNil
    | PCons of head: Pattern * tail: Pattern
    | PSeqList of elems: Pattern list

// a typed Regex group [D:regex-typed-groups]: the type as written, and
// once checked how its text is read — the scalar it converts to (a
// validated type's payload), an enum's cases, a validated type's case
// and validator, and whether a failed read raises or is a value
and RegexGroup = {
    Written: Ty
    At: Span
    Read: RegexRead option
}

and RegexRead = {
    Wrap: RegexWrap
    Scalar: Ty
    Enum: (string * string list) option
    Validated: (string * string) option
}

and RegexWrap =
    | RPlain
    | ROption
    | RResult

/// the names a pattern binds, in source order, each with its own span
let rec patternBinders (p: Pattern) : (string * Span) list =
    match p.PKind with
    | PVar n -> [ n, p.PSpan ]
    | PTuple ps
    | PSeqList ps -> List.collect patternBinders ps
    | PRecord fs -> fs |> List.collect (fun (_, sub) -> patternBinders sub)
    | PCase(_, Some arg, _) -> patternBinders arg
    | PRegex(_, _, _, binder, _) -> patternBinders binder
    | PCons(h, t) -> patternBinders h @ patternBinders t
    | _ -> []

/// the second occurrence of a name a set of patterns binds twice
/// [D:pattern-binds-once]
let duplicateBinder (ps: Pattern list) : (string * Span) option =
    let seen = System.Collections.Generic.HashSet<string>()

    ps
    |> List.collect patternBinders
    |> List.tryFind (fun (n, _) -> n <> "_" && not (seen.Add n))

/// the hidden name a loop's `from` clause desugars through [D:loop-state]
let loopFromKey = "|loopFrom"

type InterpPart<'e> =
    | IStr of string
    | IExpr of 'e

// the kind as a union [D:within-kind-union]: every kind-matching
// consumer (parser dispatch, Check's contracts, Eval, Can) dispatches
// on this type kind-first, so a new case is a build failure (FS0025
// under [D:host-strictness]) at each of them, never a silent gap
type WithinKindId =
    | WithinTmp
    | WithinCd
    | WithinEnv
    | WithinProc
    // the scoped HTTP listener [D:http-serve]: the socket lives
    // exactly as long as the block — served until the scope exits
    // (normal, raise, SIGINT/SIGTERM), the listener closed on every
    // path (the port frees). Binds a `Server` handle; takes key=value
    // options or a config record [D:serve-defaults].
    | WithinServe
    | WithinLock
    // the purity assertion [D:pure-stage1] — the family's first
    // standalone head: spelled `pure`, never `within pure`
    | WithinPure
    // the read-only assertion [D:pure-stage2] — a standalone head one
    // tier up the lattice from pure: the body reaches no external
    // mutation (ambient reads are fine); spelled `readonly`, never
    // `within readonly`
    | WithinReadonly
    // the plan/apply capture [D:plan-apply] — a standalone head like
    // pure/readonly, but it changes the value: the body's external
    // mutations are captured as Ops (reads still run) and the region
    // yields a `Plan`. Spelled `plan`, never `within plan`.
    | WithinPlan

// the `within` kinds as data — one table, three consumers (the
// parser's dispatch, hover, completion) [D:within-kinds]. Binds is the
// form's central asymmetry: tmp produces a binder, cd/env consume an
// atom. Standalone marks a kind spelled as its own head (pure) — the
// `within <kind>` surfaces (dispatch, hover, completion, the teaching
// list) filter it out [D:pure-stage1]. The editor grammars list the
// same closed set by necessity (separate files); the inventory guard
// pins them to this table.
type WithinKind = {
    Id: WithinKindId
    Name: string
    Binds: bool
    Standalone: bool
    Doc: string
    // the head as written — the hover's shape line [D:serve-defaults]
    Shape: string
}

let withinKinds: WithinKind list = [
    {
        Id = WithinTmp
        Name = "tmp"
        Binds = true
        Standalone = false
        Doc = "a fresh directory, removed when the block exits"
        Shape = "within tmp <name>"
    }
    {
        Id = WithinCd
        Name = "cd"
        Binds = false
        Standalone = false
        Doc = "the working directory for the block, restored after"
        Shape = "within cd <dir>"
    }
    {
        Id = WithinEnv
        Name = "env"
        Binds = false
        Standalone = false
        Doc = "environment variables set for the commands the block runs"
        Shape = "within env NAME=value …  (or one value: a seq of Env.pair)"
    }
    // the no-orphan law [D:scoped-procs]: the process lives exactly
    // as long as the block
    {
        Id = WithinProc
        Name = "proc"
        Binds = true
        Standalone = false
        Doc = "a background process, stopped together with anything it started when the block exits"
        Shape = "within proc <name> = <command>"
    }
    // the scoped HTTP listener [D:http-serve]: the socket lives
    // exactly as long as the block, freed on every exit path (the
    // no-orphan law applied to ports). Binds a Server handle; takes
    // key=value options or a config record [D:serve-defaults].
    {
        Id = WithinServe
        Name = "serve"
        Binds = true
        Standalone = false
        Doc = "an HTTP server that runs until the block exits; its port is freed however the block ends"
        Shape =
            "within serve <name> [key=value …]  (or `within serve <name> = <config>`), then a block or `until stopped`"
    }
    // advisory file lock [D:within-lock] — the one kind whose
    // guarantee survives kill -9 (the kernel releases it)
    {
        Id = WithinLock
        Name = "lock"
        Binds = false
        Standalone = false
        Doc = "an advisory file lock, held for the block and released however it ends, even on kill -9"
        Shape = "within lock <path> [timeout=<duration>]"
    }
    // [D:pure-stage1]: in the family (the union's exhaustiveness,
    // the grammar inventory) but its own head — the one kind that
    // scopes a law instead of a resource
    {
        Id = WithinPure
        Name = "pure"
        Binds = false
        Standalone = true
        Doc = "a block that must have no effects at all"
        Shape = "pure"
    }
    // [D:pure-stage2]: one tier up from pure — the body must reach no
    // external mutation; ambient reads (fs.read, env, clock, query-net)
    // are allowed. Its own head, never `within readonly`.
    {
        Id = WithinReadonly
        Name = "readonly"
        Binds = false
        Standalone = true
        Doc = "a block that may read (files, the environment, the clock, HTTP GETs) but change nothing"
        Shape = "readonly"
    }
    // [D:plan-apply]: the third standalone head — like readonly it
    // partitions ambient/mutation, but instead of refusing mutation it
    // captures it as an PlanOp; the region yields a Plan. Its own head,
    // never `within plan`.
    {
        Id = WithinPlan
        Name = "plan"
        Binds = false
        Standalone = true
        Doc =
            "a block whose file, directory and HTTP changes are recorded instead of made (reads still run); it returns a Plan you can inspect and apply"
        Shape = "plan"
    }
]

/// a kind's table row — total by construction: an Id only enters the
/// tree through this table (the parser's name lookup), so the find
/// cannot miss [D:within-kind-union]
let withinKind (id: WithinKindId) : WithinKind =
    withinKinds |> List.find (fun k -> k.Id = id)

let withinKindName (id: WithinKindId) : string = (withinKind id).Name

/// "tmp, cd, or env" — the teaching list for `within <kind>`, derived
/// so a new kind cannot miss the message; standalone heads (pure) are
/// not within kinds and stay out [D:pure-stage1]
let withinKindList =
    match
        withinKinds
        |> List.filter (fun k -> not k.Standalone)
        |> List.map (fun k -> k.Name)
    with
    | [] -> ""
    | [ one ] -> one
    | names ->
        let front = names |> List.take (names.Length - 1) |> String.concat ", "
        $"{front}, or {List.last names}"

/// the exit-code discard teaching [D:exit-reifiers], one string for
/// every site that refuses a discarded `| exitCode`: the parser's
/// sigil and sequence guards and the checker's else-less if. Shared
/// because separate unpinned copies drifted apart
let exitCodeDiscardMsg =
    "this discards the exit code — bind it (let rc = <command> | exitCode), match on it, or drop '| exitCode'"

// the adapter type slot's payload [D:anon-records]: a declared name,
// or an anonymous field list `{| f: ty; … |}` (adapter slot only —
// there is no anonymous literal, and tySyn does not nest it)
type FromShape =
    | FromName of string
    | FromAnon of fields: (string * Ty) list
    // a generic record instantiated in the slot, `B<int>` [D:wire-generics]
    | FromApp of name: string * args: Ty list
    // the ID-keyed object [D:map-string]: Map<K, V> in the adapter
    // slot — the checker refuses a non-string key; the value is a
    // record shape or any wire-crossable type [D:map-values]
    | FromMap of key: Ty * inner: FromShape
    // a non-record value type, only under FromMap [D:map-values]
    | FromTy of Ty

/// the loop family's three heads [D:retry-poll] [D:repeat]
type LoopKind =
    | LoopRetry
    | LoopPoll
    /// ends on a stop signal, an `until` or a timeout
    | LoopRepeat

/// the head word a loop is written with
let loopHead (k: LoopKind) =
    match k with
    | LoopRetry -> "retry"
    | LoopPoll -> "poll"
    | LoopRepeat -> "repeat"

// what `|> try` yields [D:try-form]: an Option, a Result carrying the
// message, or a Result carrying where it was raised [D:try-located]
type TryMode =
    | TryOption
    | TryResult
    | TryLocated

let tryWords (m: TryMode) : string =
    match m with
    | TryOption -> "try"
    | TryResult -> "try result"
    | TryLocated -> "try located"

type Expr = { Kind: ExprKind; Span: Span }

and ExprKind =
    | EInt of value: int64
    // a duration literal: 30s / 250ms, stored as ms [D:duration]
    | EDur of ms: int64
    | EFloat of value: float
    | ESize of bytes: int64
    // retry/poll [D:retry-poll]: a two-segment compound — options
    // record, block body yielding 'a, optional `until` binder+predicate
    // block (absent = the body is the predicate, form yields unit)
    | ERetry of
        kind: LoopKind *
        opts: Expr *
        // poll's watched handle [D:scoped-procs]: a head key, never an
        // options field — a live handle is per-call, not configuration,
        // so the record form deliberately cannot spell it
        watch: Expr option *
        body: Expr *
        until: ((string * Span) * Expr) option
    | EStr of string
    | EBool of bool
    | EUnit
    | EVar of string
    | ELet of name: string * nameSpan: Span * value: Expr * body: Expr
    | ELambda of param: string * paramSpan: Span * body: Expr
    | EApp of fn: Expr * arg: Expr
    | EPipe of arg: Expr * fn: Expr
    | EField of target: Expr * field: string * fieldSpan: Span
    // a slice `x[lo..hi]` [D:range-slicing]: inclusive, clamping; lo/hi
    // absent for the open ends (`x[..hi]`, `x[lo..]`). Type-directed at
    // check (string -> substring, seq -> subsequence), the one node whose
    // meaning the parser cannot fix.
    | ESlice of target: Expr * lo: Expr option * hi: Expr option * loFromEnd: bool * hiFromEnd: bool
    | EBinOp of op: string * left: Expr * right: Expr
    // an operator as a value, unapplied only [D:operator-values] —
    // the checker desugars it to `fun a b -> a op b` verbatim
    | EOpValue of op: string
    | ERecord of fields: (string * Span * Expr) list
    // an anonymous record literal [D:anon-literals] — typed as its
    // canonical synthetic-nominal name; the typed node is TERecord
    | EAnonRecord of fields: (string * Span * Expr) list
    | EMatch of scrutinee: Expr * arms: (Pattern * Expr option * Expr) list
    | EIf of cond: Expr * thn: Expr * els: Expr option
    | ESeq of first: Expr * rest: Expr
    | EFrom of format: string * shape: FromShape option * seqOf: bool * streamOf: bool
    | ETo of format: string * streamOf: bool
    // `e |> try` / `e |> try result` [D:try-form]: e evaluated inside a
    // capture; the parser folds the form and its left side into this node
    | ETry of body: Expr * mode: TryMode
    // the bare form before `|>` folds it; anywhere else it is a check error
    | ETryForm of mode: TryMode
    // `e |> orFail [msg]` [D:orfail-form]: try's inverse — a failed
    // Result/Option back into a raise at `site` (the form's own span)
    | EOrFail of body: Expr * message: Expr option * site: Span
    // the bare form before `|>` folds it; anywhere else it is a check error
    | EOrFailForm of message: Expr option
    | EList of items: Expr list
    | ETuple of items: Expr list
    | ELetPat of binder: Pattern * value: Expr * body: Expr
    | ELambdaPat of binder: Pattern * body: Expr
    // a type annotation [D:type-annotations]: `subject` has type `ty`, said at `at`.
    // With no `rest` it is the subject (a binding's or a body's annotation);
    // with one, the subject is a parameter's name and the value is the
    // rest. The checker unifies and drops the node: no typed form
    | EAnnot of subject: Expr * ty: Ty * at: Span * rest: Expr option
    // within <kind> … + block [D:within-scopes]: a scoped resource.
    // The kinds are asymmetric by design: tmp produces a path (binder,
    // no arg); cd and env consume one (arg, no binder) — which is why
    // the form is `within <kind> <args…>`, not one fixed shape
    | EWithin of kind: WithinKindId * binder: (string * Span) option * arg: Expr option * opts: Expr option * body: Expr
    // the bare scope [D:within-always]: no resource, just the exit
    // discipline — body, then the always block on every exit path
    | EAlways of body: Expr * cleanup: Expr
    // a within's `until stopped` [D:held-scope]: the body runs, then the
    // scope is held until the stop request; the value is the body's
    | EHold of body: Expr
    // the $() capture assertion [D:district-retirement]: $() means
    // capture in every position — the wrapper marks the chain so
    // statement arming never touches it; erased at check
    | ECapture of Expr
    | ECmd of head: CmdHead * args: Expr list * env: Expr option
    // a dynamic head reified [D:dynamic-head]: the `|completed` family
    // takes the program as a string argument, so a `^$` head rides the
    // desugar as this wrapper — typed string-exactly at check, erased
    | EDynProg of display: string * head: Expr
    // $@xs / $@(expr) — N argv words [D:argv-splat]
    | ESplat of Expr
    // copy-and-update [D:record-update]: paths carry nested sugar
    // (I.X); the checker walks them, eval overlays — the source is
    // evaluated once
    | EUpdate of source: Expr * updates: ((string * Span) list * Expr) list
    | EInterp of parts: InterpPart<Expr> list
    // the yaml district [D:yaml-district]: a checked block literal — the
    // template tree parsed at check time; splices and `for` sources are
    // ordinary Exprs, so typing/hover/eval ride existing machinery.
    // patchBy [D:yaml-nodes]: None = a plain yaml district; Some by = a
    // `yaml patch` district (typed YamlPatch), by = the optional
    // `by=<key>` sequence merge key
    | EYaml of tpl: YamlTpl * schema: string option * patchBy: string option option

and YamlTpl =
    | YtScalar of raw: string * quoted: bool * span: Span
    // a literal block scalar [D:block-scalars]: content is bytes,
    // consumed before the splice/for scanners run, already chomped
    | YtBlock of text: string * span: Span
    | YtSplice of Expr
    | YtSeq of items: YamlTplItem list * span: Span
    | YtMap of entries: YamlTplEntry list * span: Span
    // the tombstone `$-` in value position [D:yaml-nodes]: remove the
    // mapping key it sits under — patch districts only
    | YtDrop of span: Span

and YamlTplEntry =
    | YtPair of key: YamlTplKey * value: YamlTpl
    // `for p in xs` under a mapping: the body yields entries per element
    | YtForEntries of binder: Pattern * source: Expr * body: YamlTplEntry list

and YamlTplItem =
    | YtItem of YamlTpl
    // `for p in xs` under a sequence: the body yields items per element
    | YtForItems of binder: Pattern * source: Expr * body: YamlTplItem list
    // `- $- <content>` [D:yaml-nodes]: remove the sequence item matching
    // the content (by the merge key under `by=`, else by equality)
    | YtDropItem of YamlTpl * span: Span

and YamlTplKey =
    // the key span feeds schema validation's located errors [D:yaml-schemas]
    | YtKeyLit of string * span: Span
    | YtKeySplice of Expr

// the command head [D:dynamic-head]: a literal program name (the argv
// law's static case), or a `^$`-spliced value resolved at run — display
// is the source spelling ($name / $(…)) for messages
and CmdHead =
    | HeadLit of string
    | HeadDyn of display: string * head: Expr

let headDisplay (h: CmdHead) : string =
    match h with
    | HeadLit p -> p
    | HeadDyn(d, _) -> $"^{d}"

// [<Name arg>] attachment [D:attributes] — check-time, fully erased
type AttrSpec = {
    AName: string
    AArg: AttrArg option
    ASpan: Span
}

type DeclBody =
    | DRecord of fields: (string * Ty * AttrSpec list) list
    | DUnion of cases: (string * Ty option * AttrSpec list) list

// `validate <binder> = <expr>` under a single-case union
// [D:validated-types]: the type's one gate — Span is the keyword's
type Validator = {
    Binder: Pattern
    Body: Expr
    Span: Span
}

type Decl = {
    Name: string
    // `pub type` [D:pub-types]: a module's type an importer may name
    Pub: bool
    Params: string list
    Body: DeclBody
    // declaration-level attributes [D:attr-positions] — union decls
    // host [<Tag>]; validated at checkDecl, bound at consumption
    Attrs: AttrSpec list
    Validate: Validator option
    Span: Span
}

// every Expr embedded in a yaml template — splices, key splices, and
// `for` sources; tooling walks reach inside districts through this
let rec yamlTplExprs (tpl: YamlTpl) : Expr list =
    match tpl with
    | YtScalar _
    | YtBlock _
    | YtDrop _ -> []
    | YtSplice e -> [ e ]
    | YtSeq(items, _) ->
        items
        |> List.collect (function
            | YtItem t
            | YtDropItem(t, _) -> yamlTplExprs t
            | YtForItems(_, src, body) ->
                src
                :: (body
                    |> List.collect (fun i -> yamlTplExprs (YtSeq([ i ], Unchecked.defaultof<Span>)))))
    | YtMap(entries, _) ->
        entries
        |> List.collect (function
            | YtPair(YtKeyLit _, v) -> yamlTplExprs v
            | YtPair(YtKeySplice k, v) -> k :: yamlTplExprs v
            | YtForEntries(_, src, body) ->
                src
                :: (body
                    |> List.collect (fun e -> yamlTplExprs (YtMap([ e ], Unchecked.defaultof<Span>)))))

// the pattern tree's child list — the depth gate walks patterns the
// way it walks expressions (a bare cons chain is a spine that parses
// shallow) [D:depth-guard]
let patChildren (p: Pattern) : Pattern list =
    match p.PKind with
    | PWildcard
    | PVar _
    | PBool _
    | PInt _
    | PStr _
    | PUnit
    | PSeqNil -> []
    | PTuple ps
    | PSeqList ps -> ps
    | PRecord fields -> fields |> List.map snd
    | PCase(_, arg, _) -> Option.toList arg
    | PRegex(_, _, _, binder, _) -> [ binder ]
    | PCons(h, t) -> [ h; t ]

// every Pattern embedded in a yaml template — the `for` binders
let rec yamlTplPats (tpl: YamlTpl) : Pattern list =
    match tpl with
    | YtScalar _
    | YtBlock _
    | YtDrop _
    | YtSplice _ -> []
    | YtSeq(items, _) ->
        items
        |> List.collect (function
            | YtItem t
            | YtDropItem(t, _) -> yamlTplPats t
            | YtForItems(b, _, body) ->
                b
                :: (body
                    |> List.collect (fun i -> yamlTplPats (YtSeq([ i ], Unchecked.defaultof<Span>)))))
    | YtMap(entries, _) ->
        entries
        |> List.collect (function
            | YtPair(_, v) -> yamlTplPats v
            | YtForEntries(b, _, body) ->
                b
                :: (body
                    |> List.collect (fun e -> yamlTplPats (YtMap([ e ], Unchecked.defaultof<Span>)))))

// the patterns attached directly to an expression node — the depth
// gate pairs this with exprChildren to cover both trees
let exprPats (e: Expr) : Pattern list =
    match e.Kind with
    | EMatch(_, arms) -> arms |> List.map (fun (p, _, _) -> p)
    | ELetPat(p, _, _)
    | ELambdaPat(p, _) -> [ p ]
    | EYaml(tpl, _, _) -> yamlTplPats tpl
    | _ -> []

// the expression tree's child list — tooling walks share this (the
// TypedExpr twin lives in Check.childExprs)
/// the reifiers [D:reifier-term]: each surface word with the stem of its
/// desugar variables (`|<stem>`, `|<stem>Env`, `|<stem>In`, and a chain's
/// `|chain<Stem>`) — the one list every reifier-name check reads
let reifiers = [
    "complete", "completed"
    "succeeds", "succeeded"
    "exitCode", "exitCoded"
    "orFail", "orFailed"
    "exec", "execed"
    "line", "lined"
    "text", "texted"
    "into", "intoed"
    "bytes", "bytesed"
]

let reifierNames = reifiers |> List.map fst

let reifierStem (surface: string) =
    reifiers |> List.find (fun (s, _) -> s = surface) |> snd

// every desugar spelling, built once: the walks ask about every variable
// they meet, and a user name never starts with `|`
let private reifierVars =
    reifiers
    |> List.collect (fun (surface, stem) ->
        let chain =
            "|chain" + string (System.Char.ToUpperInvariant stem[0]) + stem.Substring 1

        [
            "|" + stem, surface
            $"|{stem}Env", surface
            $"|{stem}In", surface
            chain, surface
        ])
    |> Map.ofList

/// the surface reifier a desugar variable stands for, if any
let reifierOfVar (v: string) : string option =
    if v.StartsWith "|" then Map.tryFind v reifierVars else None

/// where a single reified command's program rides among its desugar
/// variable's arguments [D:exit-reifiers]: `|<stem> prog argv`, the env
/// twin's env first, orFail's message (into's file) ahead of the program, the stdin
/// twin's value last — (program index, full arity), or None for a
/// non-reifier or a chain
let reifiedProgSlot (v: string) : (int * int) option =
    if v.StartsWith "|chain" || (reifierOfVar v).IsNone then
        None
    else
        let idx =
            (if v.EndsWith "Env" then 1 else 0)
            + (if v.StartsWith "|orFailed" || v.StartsWith "|intoed" then
                   1
               else
                   0)

        Some(idx, idx + (if v.EndsWith "In" then 3 else 2))

/// `$NAME` — an environment read [D:env-sigil]: a name that starts
/// uppercase is no binder's (the casing law), so after `$` it is the
/// variable, read as `Env.get "NAME"`
let isEnvName (name: string) : bool =
    name.Length > 0 && System.Char.IsUpper name[0]

let envRead (name: string) (sp: Span) : Expr = {
    Kind =
        EApp(
            {
                Kind = EField({ Kind = EVar "Env"; Span = sp }, "get", sp)
                Span = sp
            },
            { Kind = EStr name; Span = sp }
        )
    Span = sp
}

/// a `$name`'s expression: the binding, or the environment read
let spliceName (name: string) (sp: Span) : Expr =
    if isEnvName name then
        envRead name sp
    else
        { Kind = EVar name; Span = sp }

/// the variable a `$NAME` named, read back off its desugar: one span
/// covers the whole of it, which a written `Env.get "NAME"` never does
let envReadName (e: Expr) : string option =
    match e.Kind with
    | EApp({
               Kind = EField({ Kind = EVar "Env" }, "get", _)
               Span = hsp
           },
           { Kind = EStr name; Span = asp }) when hsp = e.Span && asp = e.Span -> Some name
    | _ -> None

/// a splice as it was written, for a message: `$NAME`, else its tree
let spliceDisplay (show: Expr -> string) (e: Expr) : string =
    match envReadName e with
    | Some n -> "$" + n
    | None -> "$" + show e

/// the literal program of a single reified command (`cmd | complete`),
/// read off the saturated desugar application
let reifiedHead (e: Expr) : (string * Span) option =
    let rec spine (e: Expr) acc =
        match e.Kind with
        | EApp(g, a) -> spine g (a :: acc)
        | EVar v -> Some(v, acc)
        | _ -> None

    match e.Kind with
    | EApp _ ->
        match spine e [] with
        | Some(v, args) ->
            match reifiedProgSlot v with
            | Some(idx, arity) when List.length args = arity ->
                match (List.item idx args).Kind with
                | EStr prog -> Some(prog, (List.item idx args).Span)
                | _ -> None
            | _ -> None
        | None -> None
    | _ -> None

/// the literal program names of a reified pipeline's stages: a reifier
/// after a chain desugars to `|chain… [(prog, argv, env); …] stdin`, so
/// the heads live in that list, not in command nodes [D:chain-reifiers]
let chainStageHeads (e: Expr) : (string * Span) list =
    let rec chainVar (f: Expr) =
        match f.Kind with
        | EVar v -> v.StartsWith "|chain"
        | EApp(g, _) -> chainVar g
        | _ -> false

    match e.Kind with
    | EApp(f, { Kind = EList stages }) when chainVar f ->
        stages
        |> List.choose (fun st ->
            match st.Kind with
            | ETuple({ Kind = EStr prog; Span = sp } :: _) -> Some(prog, sp)
            | _ -> None)
    | _ -> []

let exprChildren (e: Expr) : Expr list =
    match e.Kind with
    | EInt _
    | EDur _
    | EFloat _
    | ESize _
    | EStr _
    | EBool _
    | EUnit
    | EVar _
    | EFrom _
    | ETo _
    | ETryForm _ -> []
    | ETry(b, _) -> [ b ]
    | EOrFail(b, m, _) -> b :: Option.toList m
    | EOrFailForm m -> Option.toList m
    | ELet(_, _, v, b)
    | ELetPat(_, v, b) -> [ v; b ]
    | EAnnot(s, _, _, r) -> s :: Option.toList r
    | ELambda(_, _, b)
    | ELambdaPat(_, b) -> [ b ]
    | EWithin(_, _, arg, opts, b) -> Option.toList arg @ Option.toList opts @ [ b ]
    | EAlways(b, c) -> [ b; c ]
    | EHold b -> [ b ]
    | ECapture e -> [ e ]
    | EApp(f, x) -> [ f; x ]
    | EPipe(x, f) -> [ x; f ]
    | EField(t, _, _) -> [ t ]
    | ESlice(t, lo, hi, _, _) -> t :: (Option.toList lo @ Option.toList hi)
    | EBinOp(_, l, r) -> [ l; r ]
    | EOpValue _ -> []
    | ERecord fields
    | EAnonRecord fields -> fields |> List.map (fun (_, _, v) -> v)
    | EMatch(s, arms) -> s :: (arms |> List.collect (fun (_, g, b) -> (g |> Option.toList) @ [ b ]))
    | EIf(c, t, e) -> c :: t :: Option.toList e
    | ESeq(a, b) -> [ a; b ]
    | EList items
    | ETuple items -> items
    | ECmd(h, args, envO) ->
        (match h with
         | HeadDyn(_, e) -> [ e ]
         | HeadLit _ -> [])
        @ args
        @ Option.toList envO
    | EDynProg(_, e) -> [ e ]
    | ESplat e -> [ e ]
    | EUpdate(src, ups) -> src :: (ups |> List.map snd)
    | ERetry(_, opts, watch, body, until) ->
        [ opts ]
        @ Option.toList watch
        @ [ body ]
        @ (until |> Option.map (snd >> List.singleton) |> Option.defaultValue [])
    | EInterp parts ->
        parts
        |> List.choose (function
            | IExpr e -> Some e
            | IStr _ -> None)
    | EYaml(tpl, _, _) -> yamlTplExprs tpl

/// the first child `f` answers on, in exprChildren order, without
/// building the list
let tryPickExprChild (f: Expr -> 'a option) (e: Expr) : 'a option =
    let ofOpt (o: Expr option) = Option.bind f o

    let two (a: Expr) (b: Expr) =
        match f a with
        | Some _ as r -> r
        | None -> f b

    match e.Kind with
    | EInt _
    | EDur _
    | EFloat _
    | ESize _
    | EStr _
    | EBool _
    | EUnit
    | EVar _
    | EFrom _
    | ETo _
    | ETryForm _
    | EOpValue _ -> None
    | ETry(b, _) -> f b
    | EOrFail(b, m, _) ->
        match f b with
        | Some _ as r -> r
        | None -> ofOpt m
    | EOrFailForm m -> ofOpt m
    | ELet(_, _, v, b)
    | ELetPat(_, v, b) -> two v b
    | EAnnot(s, _, _, r) ->
        match f s with
        | Some _ as hit -> hit
        | None -> ofOpt r
    | ELambda(_, _, b)
    | ELambdaPat(_, b) -> f b
    | EWithin(_, _, arg, opts, b) ->
        match ofOpt arg with
        | Some _ as r -> r
        | None ->
            match ofOpt opts with
            | Some _ as r -> r
            | None -> f b
    | EAlways(b, c) -> two b c
    | EHold b -> f b
    | ECapture e -> f e
    | EApp(fn, x) -> two fn x
    | EPipe(x, fn) -> two x fn
    | EField(t, _, _) -> f t
    | ESlice(t, lo, hi, _, _) ->
        match f t with
        | Some _ as r -> r
        | None ->
            match ofOpt lo with
            | Some _ as r -> r
            | None -> ofOpt hi
    | EBinOp(_, l, r) -> two l r
    | ERecord fields
    | EAnonRecord fields ->
        let rec go (xs: (string * Span * Expr) list) =
            match xs with
            | [] -> None
            | (_, _, v) :: rest ->
                match f v with
                | Some _ as r -> r
                | None -> go rest

        go fields
    | EMatch(s, arms) ->
        match f s with
        | Some _ as r -> r
        | None ->
            let rec go (xs: (Pattern * Expr option * Expr) list) =
                match xs with
                | [] -> None
                | (_, g, b) :: rest ->
                    match ofOpt g with
                    | Some _ as r -> r
                    | None ->
                        match f b with
                        | Some _ as r -> r
                        | None -> go rest

            go arms
    | EIf(c, t, e) ->
        match two c t with
        | Some _ as r -> r
        | None -> ofOpt e
    | ESeq(a, b) -> two a b
    | EList items
    | ETuple items -> List.tryPick f items
    | ECmd(h, args, envO) ->
        match
            (match h with
             | HeadDyn(_, e) -> f e
             | HeadLit _ -> None)
        with
        | Some _ as r -> r
        | None ->
            match List.tryPick f args with
            | Some _ as r -> r
            | None -> ofOpt envO
    | EDynProg(_, e) -> f e
    | ESplat e -> f e
    | EUpdate(src, ups) ->
        match f src with
        | Some _ as r -> r
        | None ->
            let rec go (xs: ((string * Span) list * Expr) list) =
                match xs with
                | [] -> None
                | (_, v) :: rest ->
                    match f v with
                    | Some _ as r -> r
                    | None -> go rest

            go ups
    | ERetry(_, opts, watch, body, until) ->
        match f opts with
        | Some _ as r -> r
        | None ->
            match ofOpt watch with
            | Some _ as r -> r
            | None ->
                match f body with
                | Some _ as r -> r
                | None ->
                    match until with
                    | Some(_, pred) -> f pred
                    | None -> None
    | EInterp parts ->
        let rec go (xs: InterpPart<Expr> list) =
            match xs with
            | [] -> None
            | IExpr e :: rest ->
                match f e with
                | Some _ as r -> r
                | None -> go rest
            | IStr _ :: rest -> go rest

        go parts
    | EYaml(tpl, _, _) -> List.tryPick f (yamlTplExprs tpl)

/// every child of a node, in exprChildren order, without the list
let iterExprChildren (f: Expr -> unit) (e: Expr) : unit =
    let ofOpt (o: Expr option) = Option.iter f o

    match e.Kind with
    | EInt _
    | EDur _
    | EFloat _
    | ESize _
    | EStr _
    | EBool _
    | EUnit
    | EVar _
    | EFrom _
    | ETo _
    | ETryForm _
    | EOpValue _ -> ()
    | ETry(b, _) -> f b
    | EOrFail(b, m, _) ->
        f b
        ofOpt m
    | EOrFailForm m -> ofOpt m
    | ELet(_, _, v, b)
    | ELetPat(_, v, b) ->
        f v
        f b
    | EAnnot(s, _, _, r) ->
        f s
        ofOpt r
    | ELambda(_, _, b)
    | ELambdaPat(_, b) -> f b
    | EWithin(_, _, arg, opts, b) ->
        ofOpt arg
        ofOpt opts
        f b
    | EAlways(b, c) ->
        f b
        f c
    | EHold b -> f b
    | ECapture e -> f e
    | EApp(fn, x) ->
        f fn
        f x
    | EPipe(x, fn) ->
        f x
        f fn
    | EField(t, _, _) -> f t
    | ESlice(t, lo, hi, _, _) ->
        f t
        ofOpt lo
        ofOpt hi
    | EBinOp(_, l, r) ->
        f l
        f r
    | ERecord fields
    | EAnonRecord fields ->
        for _, _, v in fields do
            f v
    | EMatch(s, arms) ->
        f s

        for _, g, b in arms do
            ofOpt g
            f b
    | EIf(c, t, e) ->
        f c
        f t
        ofOpt e
    | ESeq(a, b) ->
        f a
        f b
    | EList items
    | ETuple items -> List.iter f items
    | ECmd(h, args, envO) ->
        (match h with
         | HeadDyn(_, e) -> f e
         | HeadLit _ -> ())

        List.iter f args
        ofOpt envO
    | EDynProg(_, e) -> f e
    | ESplat e -> f e
    | EUpdate(src, ups) ->
        f src

        for _, v in ups do
            f v
    | ERetry(_, opts, watch, body, until) ->
        f opts
        ofOpt watch
        f body

        match until with
        | Some(_, pred) -> f pred
        | None -> ()
    | EInterp parts ->
        for part in parts do
            match part with
            | IExpr e -> f e
            | IStr _ -> ()
    | EYaml(tpl, _, _) -> List.iter f (yamlTplExprs tpl)

type Stmt =
    | SLet of name: string * value: Expr
    | SLetPat of binder: Pattern * value: Expr
    | SExpr of Expr
    | SCmd of Expr
    | SType of Decl
    // `let name : <ty>` with no `=` — parsed so the checker can refuse it
    // with the `pub let` it becomes [D:pub-let]
    | SSig of name: string * ty: Ty * nameSpan: Span
    // the module marker [D:modules-v1] — `module` (name from filename) or
    // `module Name`; kwSpan aims the running-a-module and ordering errors
    | SModule of name: string option * kwSpan: Span
    // `import "path"` / `import "path" as Name` [D:modules-v1] — path is a
    // literal string; alias (uppercase) is the namespace override
    | SImport of path: string * pathSpan: Span * alias: (string * Span) option

// Span-free sexpr rendering — renders the parse shape only. Two
// consumers: the test suite's parse pins and fmt's respace safety
// check (a formatted statement must sexpr-match its original)
// [D:fmt-respace].
// a case's written spelling: `A.Case` when qualified
let qualCase (qual: (string * Span) option) (ctor: string) : string =
    match qual with
    | Some(m, _) -> m + "." + ctor
    | None -> ctor

/// a key=value head's desugar base (`|retryDefaults`, `|serveDefaults`,
/// …) [D:desugar-capture]: un-typeable, so an update of one is always
/// the sugar's and never a written record — the mark the option lift
/// reads [D:serve-defaults]
let isOptionsBase (name: string) : bool =
    name.StartsWith "|" && name.EndsWith "Defaults"

/// the block a body-less `within serve` leaves out [D:serve-defaults]: a
/// unit of zero width at the head's end — a written `()` has its two
/// columns, so the two stay apart for the announce and the formatter
let absentBody (at: Pos) : Expr = {
    Kind = EUnit
    Span = { Start = at; End = at }
}

let rec sexprPat (p: Pattern) : string =
    match p.PKind with
    | PWildcard -> "_"
    | PBool b -> if b then "true" else "false"
    | PInt n -> string n
    | PStr s -> $"\"{s}\""
    | PUnit -> "()"
    | PVar x -> x
    | PTuple ps -> "(" + (ps |> List.map sexprPat |> String.concat ", ") + ")"
    | PRecord fields ->
        "{ "
        + (fields
           |> List.map (fun ((f, _), sub) -> $"{f} = {sexprPat sub}")
           |> String.concat "; ")
        + " }"
    | PCase(c, None, q) -> qualCase q c
    | PCase(c, Some arg, q) -> $"({qualCase q c} {sexprPat arg})"
    | PRegex(pat, _, _, binder, []) -> $"(regex \"{pat}\" {sexprPat binder})"
    | PRegex(pat, _, _, binder, groups) ->
        let tys =
            groups
            |> List.map (function
                | Some g -> formatTy g.Written
                | None -> "_")
            |> String.concat " "

        $"(regex \"{pat}\" {sexprPat binder} : {tys})"
    | PSeqNil -> "[]"
    | PCons(h, t) -> $"({sexprPat h} :: {sexprPat t})"
    | PSeqList ps -> "[" + (ps |> List.map sexprPat |> String.concat "; ") + "]"

let rec sexpr (e: Expr) : string =
    match e.Kind with
    | EAnnot(subject, ty, _, None) -> $"(annot {sexpr subject} {Weir.Types.formatTy ty})"
    | EAnnot(subject, ty, _, Some rest) -> $"(annot {sexpr subject} {Weir.Types.formatTy ty} {sexpr rest})"
    | EInt n -> string n
    | EDur n -> formatDuration n
    | EFloat f -> formatFloat f
    | ESize b -> formatSize b
    | ERetry(kind, opts, watch, body, until) ->
        let head = loopHead kind

        let w =
            watch |> Option.map (fun e -> $" (watch {sexpr e})") |> Option.defaultValue ""

        match until with
        | Some((b, _), pred) -> $"({head} {sexpr opts}{w} {sexpr body} (until {b} {sexpr pred}))"
        | None -> $"({head} {sexpr opts}{w} {sexpr body})"
    | EStr s -> $"\"{s}\""
    | EBool b -> if b then "true" else "false"
    | EVar x -> x
    | EUnit -> "()"
    // a block's statements nest one in the next: rendered along the
    // spine into one buffer, since a string built per level copies every
    // level below it
    | ELet _
    | ELetPat _
    | ESeq _ ->
        let sb = System.Text.StringBuilder()
        let mutable cur = e
        let mutable closes = 0
        let mutable go = true

        while go do
            match cur.Kind with
            | ELet(n, _, v, b) ->
                sb.Append("(let ").Append(n).Append(' ').Append(sexpr v).Append(' ') |> ignore
                closes <- closes + 1
                cur <- b
            | ELetPat(p, v, b) ->
                sb.Append("(letpat ").Append(sexprPat p).Append(' ').Append(sexpr v).Append(' ')
                |> ignore

                closes <- closes + 1
                cur <- b
            | ESeq(a, b) ->
                sb.Append("(seq ").Append(sexpr a).Append(' ') |> ignore
                closes <- closes + 1
                cur <- b
            | _ ->
                sb.Append(sexpr cur) |> ignore
                go <- false

        sb.Append(')', closes).ToString()
    | ELambda(p, _, b) -> $"(fun {p} {sexpr b})"
    | ELambdaPat(p, b) -> $"(funpat {sexprPat p} {sexpr b})"
    | EWithin(WithinPure, _, _, _, b) ->
        // the standalone head renders as written [D:pure-stage1]
        $"(pure {sexpr b})"
    | EWithin(WithinReadonly, _, _, _, b) ->
        // the second standalone head [D:pure-stage2]
        $"(readonly {sexpr b})"
    | EWithin(WithinPlan, _, _, _, b) ->
        // the third standalone head [D:plan-apply]
        $"(plan {sexpr b})"
    | EWithin(k, binder, arg, opts, b) ->
        let bn = binder |> Option.map fst |> Option.defaultValue ""
        let av = arg |> Option.map sexpr |> Option.defaultValue ""

        // the opts slot is lock's timeout
        let ov =
            opts |> Option.map (fun o -> $"timeout={sexpr o}") |> Option.defaultValue ""

        let ba = [ bn; av; ov ] |> List.filter ((<>) "") |> String.concat " "
        $"(within {withinKindName k} {ba} {sexpr b})"
    | EAlways(b, c) -> $"(within {sexpr b} (always {sexpr c}))"
    | EHold b -> $"(held {sexpr b})"
    | ECapture e -> $"(capture {sexpr e})"
    | EApp(f, a) -> $"({sexpr f} {sexpr a})"
    | EPipe(a, f) -> $"({sexpr a} |> {sexpr f})"
    | EField(t, f, _) -> $"{sexpr t}.{f}"
    | ESlice(t, lo, hi, loEnd, hiEnd) ->
        let part = Option.map sexpr >> Option.defaultValue ""
        let mark b = if b then "^" else ""
        $"(slice {sexpr t} [{mark loEnd}{part lo}..{mark hiEnd}{part hi}])"
    | EBinOp(op, l, r) -> $"({op} {sexpr l} {sexpr r})"
    | EOpValue op -> $"({op})"
    | ERecord fields ->
        let body =
            fields |> List.map (fun (n, _, v) -> $"{n} = {sexpr v}") |> String.concat "; "

        "{" + body + "}"
    | EAnonRecord fields ->
        let body =
            fields |> List.map (fun (n, _, v) -> $"{n} = {sexpr v}") |> String.concat "; "

        "{|" + body + "|}"
    | EUpdate(src, ups) ->
        let body =
            ups
            |> List.map (fun (path, v) -> (path |> List.map fst |> String.concat ".") + $" = {sexpr v}")
            |> String.concat "; "

        "{" + sexpr src + " with " + body + "}"
    | EMatch(scrut, arms) ->
        let showArm (p, g, b) =
            match g with
            | None -> $"[{sexprPat p} -> {sexpr b}]"
            | Some g -> $"[{sexprPat p} when {sexpr g} -> {sexpr b}]"

        let armsStr = arms |> List.map showArm |> String.concat " "
        $"(match {sexpr scrut} {armsStr})"
    | EIf(c, t, None) -> $"(if {sexpr c} {sexpr t})"
    | EIf(c, t, Some e) -> $"(if {sexpr c} {sexpr t} {sexpr e})"
    | ETry(b, m) -> "(" + tryWords m + " " + sexpr b + ")"
    | ETryForm m -> "(" + tryWords m + ")"
    | EOrFail(b, None, _) -> $"(orFail {sexpr b})"
    | EOrFail(b, Some m, _) -> $"(orFail {sexpr b} {sexpr m})"
    | EOrFailForm None -> "(orFail)"
    | EOrFailForm(Some m) -> $"(orFail {sexpr m})"
    | EFrom(fmt, None, _, _) -> $"(from {fmt})"
    | EFrom(fmt, Some(FromName ty), false, true) -> $"(from {fmt} stream {ty})"
    | EFrom(fmt, Some(FromName ty), false, _) -> $"(from {fmt} {ty})"
    | EFrom(fmt, Some(FromName ty), true, _) -> $"(from {fmt} list<{ty}>)"
    | EFrom(fmt, Some(FromApp(n, args)), s, st) ->
        let shape = formatTy (TNamed(n, args))

        if st then $"(from {fmt} stream {shape})"
        elif s then $"(from {fmt} list<{shape}>)"
        else $"(from {fmt} {shape})"
    | EFrom(fmt, Some(FromAnon fields), s, _) ->
        let shape = anonRecordName fields

        if s then
            $"(from {fmt} list<{shape}>)"
        else
            $"(from {fmt} {shape})"
    | EFrom(fmt, Some(FromMap(k, inner)), _, _) ->
        let shape =
            match inner with
            | FromName n -> n
            | FromApp(n, args) -> formatTy (TNamed(n, args))
            | FromAnon fields -> anonRecordName fields
            | FromTy ty -> formatTy ty
            | FromMap _ -> "…"

        $"(from {fmt} Map<{formatTy k}, {shape}>)"
    | EFrom(fmt, Some(FromTy ty), _, _) -> $"(from {fmt} {formatTy ty})"
    | ETo(fmt, true) -> $"(to {fmt} stream)"
    | ETo(fmt, false) -> $"(to {fmt})"
    | EList items ->
        let body = items |> List.map sexpr |> String.concat "; "
        $"[{body}]"
    | ETuple items -> "(tuple " + (items |> List.map sexpr |> String.concat ", ") + ")"
    | EInterp parts ->
        let body =
            parts
            |> List.map (function
                | IStr s -> $"\"{s}\""
                | IExpr e -> "{" + sexpr e + "}")
            |> String.concat ""

        $"(interp {body})"
    | ESplat e -> $"(splat {sexpr e})"
    | EDynProg(d, e) -> $"(dynprog {d} {sexpr e})"
    | ECmd(h, [], None) -> $"(cmd {sexprHead h})"
    | ECmd(h, args, None) ->
        let body = args |> List.map sexpr |> String.concat " "
        $"(cmd {sexprHead h} {body})"
    | ECmd(h, args, Some envE) ->
        let body = args |> List.map sexpr |> String.concat " "
        $"(cmdenv {sexpr envE} {sexprHead h} {body})"
    | EYaml(tpl, schema, patchBy) ->
        let s =
            match schema with
            | Some n -> $" schema={n}"
            | None -> ""

        let pb =
            match patchBy with
            | None -> ""
            | Some None -> " patch"
            | Some(Some k) -> $" patch by={k}"

        $"(yaml{pb}{s} {sexprYamlTpl tpl})"

// a captured head prints its capture [D:fmt-argv-readings]: the display
// is one text for every `^$(…)`, and the command inside is argv too
and sexprHead (h: CmdHead) : string =
    match h with
    | HeadDyn(_, ({ Kind = ECapture _ } as e)) -> "^" + sexpr e
    | h -> headDisplay h

and sexprYamlTpl (tpl: YamlTpl) : string =
    let space = " "

    match tpl with
    | YtScalar(raw, quoted, _) ->
        let q = "\""
        if quoted then q + raw + q else raw
    | YtBlock(text, _) ->
        let escaped = text.Replace("\n", "\\n")
        "(block " + escaped + ")"
    | YtSplice e ->
        let inner = sexpr e
        "$(" + inner + ")"
    | YtDrop _ -> "$-"
    | YtSeq(items, _) ->
        let body =
            items
            |> List.map (function
                | YtItem t -> sexprYamlTpl t
                | YtDropItem(t, _) -> "($- " + sexprYamlTpl t + ")"
                | YtForItems(p, src, body) ->
                    let b =
                        body
                        |> List.map (fun i -> sexprYamlTpl (YtSeq([ i ], Unchecked.defaultof<Span>)))
                        |> String.concat space

                    let hd = sexprPat p
                    let srcS = sexpr src
                    "(for " + hd + " in " + srcS + " " + b + ")")
            |> String.concat "; "

        "[" + body + "]"
    | YtMap(entries, _) ->
        let body =
            entries
            |> List.map (function
                | YtPair(YtKeyLit(k, _), v) -> k + ": " + sexprYamlTpl v
                | YtPair(YtKeySplice e, v) ->
                    let ks = sexpr e
                    "$(" + ks + "): " + sexprYamlTpl v
                | YtForEntries(p, src, body) ->
                    let b =
                        body
                        |> List.map (fun e -> sexprYamlTpl (YtMap([ e ], Unchecked.defaultof<Span>)))
                        |> String.concat space

                    let hd = sexprPat p
                    let srcS = sexpr src
                    "(for " + hd + " in " + srcS + " " + b + ")")
            |> String.concat "; "

        "{" + body + "}"

let sexprStmt (s: Stmt) : string =
    match s with
    | SLet(n, e) -> $"(slet {n} {sexpr e})"
    | SLetPat(p, e) -> $"(sletpat {sexprPat p} {sexpr e})"
    | SExpr e -> $"(sexpr {sexpr e})"
    | SCmd e -> $"(scmd {sexpr e})"
    | SType({ Validate = Some v } as d) ->
        // the validator body is code fmt respaces [D:validated-types]
        $"(stype {d.Name} (validate {sexprPat v.Binder} {sexpr v.Body}))"
    | SType d -> $"(stype {d.Name})"
    | SSig(n, ty, _) -> $"(ssig {n} {formatTy ty})"
    | SModule(None, _) -> "(module)"
    | SModule(Some n, _) -> $"(module {n})"
    | SImport(path, _, None) -> $"(import \"{path}\")"
    | SImport(path, _, Some(a, _)) -> $"(import \"{path}\" as {a})"
