module Weir.Purity

// The purity classifier for [D:pure], placed so the enforcement stage
// can reach it [D:pure-stage1]: Check.fs compiles before Builtins and
// cannot see the closed builtin surface, so the `pure` region's rule
// lives in the post-check layer (Script.fs) and the classifier sits
// between Builtins and Script. Can.pureTopBindings (which needs
// Script's types) stays in Can.fs and delegates.
//
// A binding is pure when its body can reach no effect — exposed as a
// boolean only (labels stay internal; `only`/`readonly` tiers
// expose them later). Conservative by construction: an unknown
// callable (a function-typed param, an applied field, an import's
// member) forfeits — the judgement may miss a pure binding, but it
// never claims purity falsely.

open Weir.Types
open Weir.Ast
open Weir.Check

// Covers whole effectful modules (new members default impure — the
// safe drift direction), the effectful members of otherwise-pure
// modules, and the bare effectful names. `fail` stays pure (control
// flow, not an external touch); `exit` does not (it takes the process
// down). The classification (the sets and the predicate) lives in
// Effects.fs [D:pure-stage2] so the ambient/mutation partition gates
// on the same judgement — a name outside it is pure and has no class.
let private effectfulName = Weir.Effects.effectfulName

// The closed builtin surface: a dotted or bare name found here is
// pure unless classified above — exhaustive by construction, so a
// pure member (Str.trim) never falls into the unknown-callable bucket
let private builtinNames =
    lazy (Weir.Builtins.valueEnv.Value |> Map.toSeq |> Seq.map fst |> Set.ofSeq)

// A bare uppercase name in expression position is a union
// constructor: binders start lowercase (Check.casingError's rule) and
// a module never survives check as a value — so a function type here
// is a payload arrow, not a callable that could reach an effect. Data
// by construction, hence pure [D:pure-stdin-ctors]
// a validated type's `create` is as pure as a constructor: its validator
// is checked pure [D:validated-types]
let private isCtorName (n: string) =
    (not (n.Contains ".") && n.Length > 0 && System.Char.IsUpper n[0])
    || n.StartsWith Weir.Types.createVarPrefix

// the declarations a named type's members are read from, for the span of
// one judgement: a record or union that holds a function carries a
// callable as surely as a bare function does
let private typeDefs =
    new System.Threading.ThreadLocal<Map<string, TypeDef>>(fun () -> Map.empty)

/// run a judgement with the type declarations in scope
let withTypes (types: Map<string, TypeDef>) (f: unit -> 'a) : 'a =
    let prev = typeDefs.Value
    typeDefs.Value <- types

    try
        f ()
    finally
        typeDefs.Value <- prev

let private tyHolds (lazyToo: bool) (t: Ty) =
    let defs = typeDefs.Value
    let seen = System.Collections.Generic.HashSet<string>()

    let rec go (t: Ty) =
        match t with
        | TFun _ -> true
        | TSeqK(i, kind) -> (lazyToo && not (isDataKind kind)) || go i
        | TTuple ts -> ts |> List.exists go
        | TRowVar(_, fields) -> fields |> List.exists (snd >> go)
        | TNamed(n, args) ->
            args |> List.exists go
            || (seen.Add n
                && (match Map.tryFind n defs with
                    | Some(Record d) -> d.Fields |> List.exists (snd >> go)
                    | Some(Union u) -> u.Cases |> List.exists (snd >> Option.exists go)
                    | None -> false))
        | _ -> false

    go t

let tyHasFun (t: Ty) = tyHolds false t

/// a value reading which may run something: it holds a function, or a
/// sequence that may be lazy [D:list-type]
let tyMayRun (t: Ty) = tyHolds true t

// how an unproven name carries its callable: as the function it is, or
// inside the record, union or seq it is
let private unknownCallable (t: Ty) =
    match t with
    | TFun _ -> "is an unknown callable"
    | _ -> "holds an unknown callable"

// why an unproven name forfeits a claim: the callable it carries, or a
// seq that may be lazy — reading one runs what built it
// [D:certified-lazy-seq]
let private unknownForfeits (claim: string) (t: Ty) =
    if tyHasFun t then
        $"{unknownCallable t}, and an unknown callable forfeits {claim}"
    else
        $"is a seq that may be lazy — reading it runs whatever built it, which forfeits {claim}; a list is data (take list<T>, or pass Seq.toList of it)"

// Pattern-bound names shadow: a binder from a pattern is an unknown
// to this judgement (data passes, an unknown callable forfeits).
// Leaving the outer name visible through it could make the judgement
// claim purity falsely, the one direction [D:pure] forbids
let rec private patBound (p: Pattern) : string list =
    match p.PKind with
    | PVar n -> [ n ]
    | _ -> patChildren p |> List.collect patBound

// a name a binder took is the binder's from there on, whatever builtin
// shares its spelling: the mark outlives the removal, so `id` bound by a
// parameter is not read as the builtin `id` [D:pure-shadow]
let private shadowKey (n: string) = "\000" + n

let shadow (n: string) (env: Map<string, bool>) : Map<string, bool> =
    env |> mapDrop n |> Map.add (shadowKey n) true

let private userBound (n: string) (env: Map<string, bool>) : bool =
    env.ContainsKey n || env.ContainsKey(shadowKey n)

let dropPat (p: Pattern) (env: Map<string, bool>) =
    patBound p |> List.fold (fun e n -> shadow n e) env

// A name is judged where it is bound [D:certified-lazy-seq]: a list
// handed to a function written over `seq<T>` is typed as that seq at
// the use, so the use cannot tell a list from a seq that may be lazy.
// A lambda's own domain can: a parameter of inert type is inert
let private inertParam (lambda: TypedExpr) : bool =
    match lambda.Ty with
    | TFun(domain, _) -> not (tyMayRun domain)
    | _ -> false

let private bindParam (lambda: TypedExpr) (p: string) (env: Map<string, bool>) =
    let env = shadow p env
    if inertParam lambda then Map.add p true env else env

// the binders of a pattern whose value reads pure read pure: they are
// that value's own parts
let private bindParts (p: Pattern) (env: Map<string, bool>) =
    patBound p |> List.fold (fun e n -> Map.add n true e) (dropPat p env)

let private bindPatParam (lambda: TypedExpr) (p: Pattern) (env: Map<string, bool>) =
    if inertParam lambda then bindParts p env else dropPat p env

// whether reading a field may run something: by its type as the record
// declares it, since the use is typed as its consumer wrote it
let private fieldMayRun (te: TypedExpr) : bool =
    let declared =
        match te.Kind with
        | TEField({ Ty = TNamed(owner, _) }, field) ->
            match Map.tryFind owner typeDefs.Value with
            | Some(Record d) -> d.Fields |> List.tryFind (fun (name, _) -> name = field) |> Option.map snd
            | _ -> None
        | _ -> None

    tyHasFun te.Ty || tyMayRun (defaultArg declared te.Ty)

let rec private headOf (e: TypedExpr) : TypedExpr =
    match e.Kind with
    | TEApp(g, _) -> headOf g
    | _ -> e

/// conservative purity of a typed expression; `env` carries the purity
/// of known user bindings (earlier top-level lets, local lets)
let rec isPureExpr (env: Map<string, bool>) (te: TypedExpr) : bool =
    match te.Kind with
    | TECmd _ -> false
    | TEWithin(kind, _, _, _, body) ->
        // a pure region is itself pure exactly when its body is (the
        // region asserts, it does not touch); every resource kind is
        // an effect [D:pure-stage1]
        (match kind with
         // pure/readonly assert, they do not touch — the region is
         // pure iff its body is (an ambient read inside a readonly
         // block still makes it impure) [D:pure-stage1] [D:pure-stage2].
         // A plan region [D:plan-apply] is transparent here: its
         // ambient reads still run when the plan is built, so it too
         // is pure iff its body is.
         | WithinPure
         | WithinReadonly
         | WithinPlan -> isPureExpr env body
         | WithinTmp
         | WithinCd
         | WithinEnv
         | WithinProc
         | WithinServe
         | WithinLock -> false)
    | TEEnvLoad _ -> false
    | TEArgsLoad _ -> false
    // retry/poll sleep between attempts — the clock is ambient input
    | TERetry _ -> false
    // a held scope waits for a stop signal [D:held-scope] — ambient input
    | TEHold _ -> false
    | TEVar n ->
        not (effectfulName n)
        && ((not (userBound n env) && (builtinNames.Force().Contains n || isCtorName n))
            || (Map.tryFind n env
                |> Option.defaultWith (fun () ->
                    // a data-typed unknown is inert; an unknown callable
                    // could do anything, and so could the reading of a seq
                    // that may be lazy [D:certified-lazy-seq], so no
                    // purity claim
                    not (tyMayRun te.Ty))))
    // a field that holds a function, or a seq that may be lazy, is
    // something nothing here has seen
    | TEField _ when fieldMayRun te -> false
    | TELet(n, _, v, b) ->
        let pv = isPureExpr env v
        pv && isPureExpr (Map.add n pv env) b
    | TELetPat(p, v, b) -> isPureExpr env v && isPureExpr (bindParts p env) b
    | TELambda(p, _, b) -> isPureExpr (bindParam te p env) b
    | TELambdaPat(p, b) -> isPureExpr (bindPatParam te p env) b
    // an arm's binders shadow as a let pattern's do
    | TEMatch(s, arms) ->
        isPureExpr env s
        && arms
           |> List.forall (fun (p, g, b) ->
               let inArm = bindParts p env
               Option.forall (isPureExpr inArm) g && isPureExpr inArm b)
    | TEApp(_, _) ->
        // applying a computed function (a field's value, a match
        // result) is an unknown call; var heads resolve through the
        // rules above, inline lambdas through their bodies
        (match (headOf te).Kind with
         | TEVar _
         | TELambda _
         | TELambdaPat _ -> true
         | _ -> false)
        && (Check.forallChild (isPureExpr env) te)
    | _ -> Check.forallChild (isPureExpr env) te

// The teaching text: what a classified-effectful name does, in the
// internal labels' vocabulary [D:pure-stage1] — one phrase per
// family, offender + span only in v1 (full call-trace rendering is a
// recorded simplification).
// The fs.write ∪ fs.delete membership lives in Effects [D:pure-stage2]
// — the one set both the partition and this teaching vocabulary read
let private fsWriteMembers = Weir.Effects.fsWriteMembers

let rec private effectPhrase (n: string) : string =
    // a `|`-name is an internal desugar key that must never surface
    // [D:desugar-namespace][D:user-language-messages]: a library
    // desugar reads as its target member; a command reifier is
    // described as the command it runs, without its key
    match Weir.Effects.libraryDesugarTarget n with
    | Some target -> effectPhrase target
    | None when n.StartsWith "|" -> "this runs a command"
    | None ->
        match n with
        | "print"
        | "printerr" -> $"'{n}' writes to the console"
        | "exit" -> "'exit' takes the process down"
        | "cd" -> "'cd' changes the working directory"
        | "pwd" -> "'pwd' reads the working directory"
        | "Path.home"
        | "Path.configHome"
        | "Path.stateHome"
        | "Path.cacheHome" -> $"'{n}' reads the environment"
        | "ls"
        | "glob"
        | "Path.glob"
        | "Path.globPattern" -> $"'{n}' reads the filesystem"
        | "Path.which"
        | "Path.has" -> $"'{n}' reads PATH and the filesystem"
        | "Path.tempRoot"
        | "Path.newTempDir" -> $"'{n}' touches the filesystem"
        | "Instant.now" -> "'Instant.now' reads the clock"
        | "Uuid.v4"
        | "Uuid.v7At" -> $"'{n}' draws randomness"
        | "Uuid.v7" -> "'Uuid.v7' reads the clock and draws randomness"
        | "Duration.sleep" -> "'Duration.sleep' waits on the clock"
        | "Duration.measure" -> "'Duration.measure' reads the clock"
        | "Self.stdin" -> "'Self.stdin' reads the process's input stream"
        | "Self.prompt" -> "'Self.prompt' reads a line from stdin and writes to stderr"
        | "Term.setTitle" -> "'Term.setTitle' writes to the terminal"
        | "Plan.apply" -> "'Plan.apply' runs a plan's writes, deletes and requests"
        | _ ->
            match n.Split '.' with
            | [| ("File" | "Dir"); m |] when fsWriteMembers.Contains m -> $"'{n}' writes the filesystem"
            | _ ->
                // the module's own words [D:module-table]
                match Weir.Modules.rowFor n |> Option.map (fun r -> r.Effect) with
                | Some(Weir.Modules.Reads what)
                | Some(Weir.Modules.Writes what) -> $"'{n}' {what}"
                | Some Weir.Modules.NoEffect
                | None -> $"'{n}' is effectful"

/// the first effectful node under a pure region, with its span — the
/// located teaching's payload [D:pure-stage1]. Mirrors isPureExpr's
/// judgement exactly (same env discipline, same conservatism); where
/// isPureExpr answers false, this names why and where.
let rec firstEffect (env: Map<string, bool>) (te: TypedExpr) : (Span * string) option =
    match te.Kind with
    | TECmd(h, _, _) -> Some(te.Span, $"'{theadDisplay h}' runs a command")
    | TEWithin(kind, _, _, _, body) ->
        (match kind with
         // a nested pure/readonly region asserts, it does not touch —
         // the pure ceiling still walks its body (an ambient read
         // inside a readonly block is an effect pure forbids)
         // [D:pure-stage2]. A plan region [D:plan-apply] is
         // transparent to the outer pure ceiling — its reads run when
         // the plan builds.
         | WithinPure
         | WithinReadonly
         | WithinPlan -> firstEffect env body
         | WithinTmp
         | WithinCd
         | WithinEnv
         | WithinProc
         | WithinServe
         | WithinLock -> Some(te.Span, $"'within {withinKindName kind}' scopes a resource"))
    | TEEnvLoad _ -> Some(te.Span, "'Env.load' reads the environment")
    | TEArgsLoad _ -> Some(te.Span, "'Args.load' reads the arguments")
    | TERetry(kind, _, _, _, _) -> Some(te.Span, $"'{loopHead kind}' waits on the clock")
    | TEHold _ -> Some(te.Span, "'until stopped' waits for a stop signal")
    | TEVar n ->
        if effectfulName n then
            Some(te.Span, effectPhrase n)
        elif not (userBound n env) && (builtinNames.Force().Contains n || isCtorName n) then
            None
        else
            match Map.tryFind n env with
            | Some true -> None
            | Some false -> Some(te.Span, $"'{n}' reaches an effect")
            | None ->
                if tyMayRun te.Ty then
                    Some(te.Span, $"'{n}' " + unknownForfeits "purity" te.Ty)
                else
                    None
    | TEField(_, field) when fieldMayRun te ->
        Some(
            te.Span,
            if tyHasFun te.Ty then
                $"the field '{field}' holds an unknown callable, and an unknown callable forfeits purity"
            else
                $"the field '{field}' " + unknownForfeits "purity" te.Ty
        )
    | TELet(n, _, v, b) ->
        firstEffect env v
        |> Option.orElseWith (fun () -> firstEffect (Map.add n true env) b)
    | TELetPat(p, v, b) ->
        firstEffect env v
        |> Option.orElseWith (fun () -> firstEffect (bindParts p env) b)
    | TELambda(p, _, b) -> firstEffect (bindParam te p env) b
    | TELambdaPat(p, b) -> firstEffect (bindPatParam te p env) b
    | TEMatch(s, arms) ->
        firstEffect env s
        |> Option.orElseWith (fun () ->
            arms
            |> List.tryPick (fun (p, g, b) ->
                let inArm = bindParts p env

                g
                |> Option.bind (firstEffect inArm)
                |> Option.orElseWith (fun () -> firstEffect inArm b)))
    | TEApp(_, _) ->
        (match (headOf te).Kind with
         | TEVar _
         | TELambda _
         | TELambdaPat _ -> Check.tryPickChild (firstEffect env) te
         | _ ->
             Some(
                 (headOf te).Span,
                 "a computed function is an unknown callable, and an unknown callable forfeits purity"
             ))
    | _ -> Check.tryPickChild (firstEffect env) te

/// a validated type's `validate` must be pure [D:validated-types]: it
/// runs unseen wherever a value of the type is built, every wire
/// boundary included — the first effect, located, or None
let validatorViolation (env: Map<string, bool>) (te: TypedExpr) : (Span * string) option =
    firstEffect env te
    |> Option.map (fun (span, phrase) ->
        span,
        $"'validate' must be pure — it runs unseen wherever a value of the type is built, every wire boundary included — but {phrase}; check what the world says where the value is used")

// the mutation-class phrase: effectPhrase names the effect; this
// appends its class so the readonly teaching says both what the
// offender does and that it is external mutation [D:pure-stage2]
let private mutationPhrase (n: string) : string = effectPhrase n

// resolve an `Http.send` request argument's method case at check time
// [D:pure-stage2] — the per-method net split's check-time half. A
// literal constructor (`Http.post u`) or an explicit `method = Post`
// update is determinable; anything else is None (the caller
// conservatively treats an unresolved send as mutation — over-refusing
// is acceptable, admitting a mutation is not).
let rec private httpSendMethod (arg: TypedExpr) : string option =
    // a literal `Other "VERB"` is as determinable as a named case
    // [D:http-safe-verbs]; a computed verb stays unknown
    let methodOf (v: TypedExpr) =
        match v.Kind with
        // a case of HttpMethod by its own spelling: a lowercase name is a
        // binding, whose value this cannot see
        | TEVar("Get" | "Post" | "Put" | "Delete" | "Patch" | "Head" | "Options" | "Query" as case) ->
            Some(case.ToUpperInvariant())
        // a literal verb is classed in any casing, as the run classes it
        | TEApp({ Kind = TEVar "Other" }, { Kind = TEStr verb }) -> Some verb
        | _ -> None

    match arg.Kind with
    // pipes/apps: strip to the constructor head
    | TEApp(f, _) -> httpSendMethod f
    | TEPipe(a, f) ->
        // `u |> Http.get` shape: the fn carries the method; any other fn
        // applied to a request may change it, so it is unknown
        httpSendMethod f
    | TEVar n ->
        match n.Split '.' with
        | [| "Http"; ("get" | "head" | "options" | "query" | "post" | "put" | "delete" | "patch") as m |] ->
            Some(m.ToUpperInvariant())
        // the defaults record is a GET [D:http]
        | [| "Http"; "defaults" |] -> Some "GET"
        | _ -> None
    // { Http.post u with method = Get; … } — an explicit method update
    // wins (last write); otherwise the source's constructor decides
    | TEUpdate(src, ups) ->
        match
            ups
            |> List.tryPick (fun (path, v) -> if path = [ "method" ] then Some v else None)
        with
        | Some v -> methodOf v // None: a computed method — not statically known
        | None -> httpSendMethod src
    | TERecord(_, fields) ->
        fields
        |> List.tryPick (fun (f, v) -> if f = "method" then Some v else None)
        |> Option.bind methodOf
    | _ -> None

/// a request's method where the text decides it (GET, POST, an `Other`
/// verb as written) — what the capability report names beside the send
let requestMethod (arg: TypedExpr) : string option =
    httpSendMethod arg |> Option.map (fun m -> m.ToUpperInvariant())

// the external-mutation class of an Http.send call given its request
// argument [D:pure-stage2]: a determinable idempotent method is
// Ambient (allowed); anything else — a mutating verb or an unresolved
// method — is Mutation (conservative)
let private httpSendIsMutation (arg: TypedExpr option) : bool =
    match arg |> Option.bind httpSendMethod with
    | Some m -> Weir.Effects.httpMethodClass m = Weir.Effects.Mutation
    | None -> true // unknown method — refuse (the safe direction)

// the readonly refusal's phrase: a determinable mutating method is
// named so; an unresolved one is only possibly mutating
let private httpSendPhrase (sendName: string) (arg: TypedExpr option) : string =
    match arg |> Option.bind httpSendMethod with
    | Some _ -> $"'{sendName}' talks to the network (external mutation — a mutating HTTP method)"
    | None ->
        $"'{sendName}' talks to the network, and its method is not known at check time (external mutation unless a query method)"

// the plan's Http.expect refusal claims a mutating method only when
// one is determinable [D:plan-apply]: an unresolved method (a variable,
// a helper's parameter) is left to the run-time refusal, which sees the
// request — a GET must never be called mutating
let private httpSendIsKnownMutation (arg: TypedExpr) : bool =
    match httpSendMethod arg with
    | Some m -> Weir.Effects.httpMethodClass m = Weir.Effects.Mutation
    | None -> false

// what a plan records in place of doing [D:plan-apply]: under a plan
// these are the Plan's data, never an effect of the block
let private planCaptures (n: string) : bool =
    match n with
    | "File.write"
    | "File.writeText"
    | "File.writeAtomic"
    | "File.delete"
    | "File.copy"
    | "File.move"
    | "Dir.create"
    | "Dir.delete"
    | "Dir.deleteAll"
    | "Dir.copy"
    | "Dir.move" -> true
    | _ -> false

/// the first external-mutation node under a `readonly` region, with
/// its span [D:pure-stage2] — the ambient/mutation partition's ceiling
/// walk. Ambient effects (fs.read, env, clock, query-net, Self.stdin)
/// pass; only external mutation (fs.write, fs.delete, proc,
/// mutating-net, console, an unknown callable) is reported. Same env
/// discipline and conservatism as firstEffect; reuses
/// Effects.effectClass as the line.
let rec private firstMutationWith (captured: bool) (env: Map<string, bool>) (te: TypedExpr) : (Span * string) option =
    // the reusable teaching: "'File.write' writes the filesystem"
    let mut (span: Span) (n: string) = Some(span, mutationPhrase n)

    match te.Kind with
    | TECmd(h, _, _) -> Some(te.Span, $"'{theadDisplay h}' runs a command") // proc: mutation
    | TEWithin(kind, _, arg, opts, body) ->
        (match kind with
         // a nested pure/readonly region asserts, does not touch —
         // walk its body for mutations (a pure body has none, so it
         // is trivially read-only; `pure ⊂ readonly`)
         | WithinPure
         | WithinReadonly ->
             [ arg; opts ]
             |> List.choose id
             |> List.tryPick (firstMutationWith captured env)
             |> Option.orElseWith (fun () -> firstMutationWith captured env body)
         // a plan region [D:plan-apply] records what it captures — a
         // File or Dir write, a mutating Http.send — as the Plan's
         // data, and that is no mutation here. Whatever it does not
         // capture still happens: the body is walked for it
         | WithinPlan -> firstMutationWith true env body
         // tmp/cd/env/proc/lock all scope a resource: tmp/proc mutate,
         // cd/env/lock change the process/child world — every within
         // resource is external mutation for the read-only ceiling
         | WithinTmp
         | WithinCd
         | WithinEnv
         | WithinProc
         | WithinServe
         | WithinLock -> Some(te.Span, $"'within {withinKindName kind}' scopes a resource (external mutation)"))
    // Env.load/Args.load read the environment/arguments — ambient
    // input, allowed; keep walking children (an argument could mutate)
    | TEEnvLoad _
    | TEArgsLoad _ -> Check.tryPickChild (firstMutationWith captured env) te
    // retry/poll waits on the clock — ambient; walk the body for
    // mutation, the until arm under its own binder
    | TERetry(_, o, w, b, u) ->
        [ Some o; w; Some b ]
        |> List.choose id
        |> List.tryPick (firstMutationWith captured env)
        |> Option.orElseWith (fun () ->
            u
            |> Option.bind (fun ((n, _), body) -> firstMutationWith captured (shadow n env) body))
    | TEVar n ->
        if effectfulName n then
            match Weir.Effects.effectClass n with
            | Some Weir.Effects.Mutation when captured && planCaptures n -> None
            | Some Weir.Effects.Mutation -> mut te.Span n
            | Some Weir.Effects.Ambient -> None // ambient read — allowed
            | None ->
                // Http.send: method-dependent, resolved at the enclosing
                // application (handled in the TEApp arm); a bare send
                // reference cannot be placed — refuse conservatively
                Some(te.Span, $"'{n}' talks to the network (external mutation unless a query method)")
        elif not (userBound n env) && (builtinNames.Force().Contains n || isCtorName n) then
            None
        else if
            // a user binding: reading data is never a mutation — even
            // a value computed from an impure command holds data once
            // bound (the command ran outside the block). Only what runs
            // when used can mutate: a function when applied, a seq that
            // may be lazy when read [D:certified-lazy-seq]. One proven
            // mutation-free passes; one that is impure or unknown
            // forfeits
            not (tyMayRun te.Ty)
        then
            None
        else
            // conservatism [D:pure-stage1]: PureBindings tracks
            // purity, not mutation-freeness, so a read-only
            // function reads as impure here — over-refusing is
            // acceptable (a refusal never admits a mutation) and
            // avoids tracking a second env
            match Map.tryFind n env with
            | Some true -> None // proven pure ⊂ mutation-free
            | Some false when tyHasFun te.Ty ->
                Some(te.Span, $"'{n}' may reach an effect — a function not proven pure forfeits read-only")
            | Some false ->
                Some(
                    te.Span,
                    $"'{n}' is a seq that may be lazy, built by something not proven pure — reading it here runs that, which forfeits read-only; bind a list outside the block (Seq.toList)"
                )
            | None -> Some(te.Span, $"'{n}' " + unknownForfeits "read-only" te.Ty)
    | TEField(_, field) when fieldMayRun te ->
        Some(
            te.Span,
            if tyHasFun te.Ty then
                $"the field '{field}' holds an unknown callable, and an unknown callable forfeits read-only"
            else
                $"the field '{field}' " + unknownForfeits "read-only" te.Ty
        )
    | TELet(n, _, v, b) ->
        firstMutationWith captured env v
        |> Option.orElseWith (fun () -> firstMutationWith captured (Map.add n true env) b)
    | TELetPat(p, v, b) ->
        firstMutationWith captured env v
        |> Option.orElseWith (fun () -> firstMutationWith captured (bindParts p env) b)
    // a function may run after the plan's block has ended, where nothing
    // is captured: its body is held to the rule outside a plan
    | TELambda(p, _, b) -> firstMutationWith false (bindParam te p env) b
    | TELambdaPat(p, b) -> firstMutationWith false (bindPatParam te p env) b
    | TEMatch(s, arms) ->
        firstMutationWith captured env s
        |> Option.orElseWith (fun () ->
            arms
            |> List.tryPick (fun (p, g, b) ->
                let inArm = bindParts p env

                g
                |> Option.bind (firstMutationWith captured inArm)
                |> Option.orElseWith (fun () -> firstMutationWith captured inArm b)))
    // `req |> Http.send` — the piped send (and Http.expect, the same
    // per-method request record): the request is the pipe's argument
    | TEPipe(reqArg,
             {
                 Kind = TEVar(("Http.send" | "Http.expect" | "Http.stream") as sendName)
             }) ->
        if not (captured && sendName = "Http.send") && httpSendIsMutation (Some reqArg) then
            Some(te.Span, httpSendPhrase sendName (Some reqArg))
        else
            firstMutationWith captured env reqArg
    | TEApp(_, a) ->
        // the per-method net split's check-time site: an Http.send (or
        // Http.expect) application resolves its method from the request
        // argument
        (match (headOf te).Kind with
         | TEVar(("Http.send" | "Http.expect" | "Http.stream") as sendName) ->
             let reqArg = Some a

             if not (captured && sendName = "Http.send") && httpSendIsMutation reqArg then
                 Some((headOf te).Span, httpSendPhrase sendName reqArg)
             else
                 // ambient (query method): walk only the argument for
                 // a nested mutation — not the `Http.send` head var,
                 // whose TEVar arm would re-report the network as
                 // mutation
                 reqArg |> Option.bind (firstMutationWith captured env)
         | TEVar _
         | TELambda _
         | TELambdaPat _ -> Check.tryPickChild (firstMutationWith captured env) te
         | _ ->
             Some(
                 (headOf te).Span,
                 "a computed function is an unknown callable, and an unknown callable forfeits read-only"
             ))
    | _ -> Check.tryPickChild (firstMutationWith captured env) te

let firstMutation (env: Map<string, bool>) (te: TypedExpr) : (Span * string) option = firstMutationWith false env te

/// the first plan-scope refusal under a `plan` region [D:plan-apply]:
/// unlike readonly, fs/http mutations are fine (they are captured as
/// Ops) — but `proc` is refused (a spawned binary reads and writes
/// opaquely, uncapturable) and `apply` inside a plan is refused (a
/// mutation cannot be coherently captured). A nested `plan` region
/// composes: this walk stops at it (its own pureViolation arm
/// re-enters), so a nested plan's proc is caught by the inner region,
/// not double-reported here. The walk carries (span, message, root):
/// root is the refusal a helper call stands for, so a chain of helpers
/// names the command, not every hop.
let rec private planRefusalRoot (refused: Map<string, string>) (te: TypedExpr) : (Span * string * string) option =
    let found (span: Span) (msg: string) = Some(span, msg, msg)

    let without names =
        names |> List.fold (fun m n -> mapDrop n m) refused

    match te.Kind with
    // a command is a proc spawn — uncapturable
    | TECmd(h, _, _) ->
        found
            te.Span
            $"'{theadDisplay h}' runs a command, and commands are refused inside 'plan' — a spawned binary reads and writes opaquely, so its effects cannot be captured; plan covers weir-native mutation only (File/Dir/Http)"
    // a nested plan composes: it handles its own refusals
    | TEWithin(WithinPlan, _, _, _, _) -> None
    // a loop only a signal ends cannot be honoured by a plan's dry run
    // [D:repeat] [D:plan-parallel-refusal]
    | TERetry(LoopRepeat, _, _, _, _) ->
        found
            te.Span
            "'repeat' is refused inside 'plan' — a loop that only a stop signal ends cannot be dry-run; run the loop outside the plan (a plan inside the loop's block is fine)"
    // a listener's handlers run on the server's threads, outside the
    // plan's capture frame — the fan-out refusal's reason
    // [D:plan-parallel-refusal]
    | TEWithin(WithinServe, _, _, _, _) ->
        found
            te.Span
            "'within serve' is refused inside 'plan' — its handlers run on the server's own threads, where the plan cannot capture what they change; open the server outside the plan"
    // a held scope waits for a signal [D:held-scope]
    | TEHold _ ->
        found
            te.Span
            "'until stopped' is refused inside 'plan' — a plan's dry run cannot wait for a signal; hold the scope outside the plan"
    // the lock file is created and taken for real, and the plan has no
    // operation that records it [D:plan-unrecorded-writes]
    | TEWithin(WithinLock, _, _, _, _) ->
        found
            te.Span
            "'within lock' is refused inside 'plan' — it creates the lock file and takes the lock for real, and a dry run changes nothing; take the lock outside the plan, around it and its apply"
    // a helper whose body reaches a refusal refuses at the call
    // [D:plan-helper-refusal]
    | TEVar n when refused.ContainsKey n ->
        Some(te.Span, $"'{n}' cannot run inside 'plan' — in its body, {refused[n]}", refused[n])
    // a mutating Http.expect has no response inside a plan (the request
    // is a pending PlanOp) — the run-time refusal, decided here when the
    // method is determinable; an unknown one is the run time's
    // [D:plan-apply]
    | TEPipe(reqArg, { Kind = TEVar "Http.expect" })
    | TEApp({ Kind = TEVar "Http.expect" }, reqArg) when httpSendIsKnownMutation reqArg ->
        found
            te.Span
            "'Http.expect' with a mutating method is refused inside 'plan' — the request is a pending PlanOp with no response to return; Http.send captures it as the PlanOp"
    | TEPipe(reqArg, { Kind = TEVar "Http.stream" })
    | TEApp({ Kind = TEVar "Http.stream" }, reqArg) when httpSendIsKnownMutation reqArg ->
        found
            te.Span
            "'Http.stream' with a mutating method is refused inside 'plan' — the request is a pending PlanOp with no response to return; Http.send captures it as the PlanOp"
    // the fan-out family runs its callbacks on worker threads outside
    // the plan's capture frame [D:plan-refuses-fanout] [D:plan-parallel-refusal]
    | TEVar("|seqPiter") ->
        found
            te.Span
            "'pfor' is refused inside 'plan' — its body runs on worker threads the plan cannot capture; use a plain 'for' inside the plan, or run the parallel loop outside it"
    | TEVar n ->
        match n.Split '.' with
        | [| "Seq"; ("pmap" | "pmapWith" | "piter" | "piterWith" | "pfirst" | "pfirstWith") as m |] ->
            let sequential =
                match m with
                | "pmap"
                | "pmapWith" -> "; Seq.map is the sequential form"
                | "piter"
                | "piterWith" -> "; Seq.iter is the sequential form"
                | _ -> ""

            found
                te.Span
                $"'Seq.{m}' is refused inside 'plan' — its callbacks run on worker threads the plan cannot capture; run it outside the plan{sequential}"
        | [| "Proc"; m |] ->
            found
                te.Span
                $"'Proc.{m}' touches a process, and 'proc' is refused inside 'plan' — a spawned binary's effects cannot be captured; plan covers weir-native mutation only (File/Dir/Http)"
        | [| "Plan"; "apply" |] ->
            found
                te.Span
                "'Plan.apply' is refused inside 'plan' — a mutation cannot be coherently captured; build the plan here, apply it OUTSIDE the block"
        // a write the plan has no PlanOp for: refused here, as the run refuses it
        | [| "File"; ("append" | "appendText") |] ->
            found
                te.Span
                $"'{n}' is refused inside 'plan' — an append is a read-modify-write, and the plan has no operation that records one; write the whole file (File.write, File.writeText), or append outside the plan"
        | [| "File"; "writeBytes" |] ->
            found
                te.Span
                "'File.writeBytes' is refused inside 'plan' — the plan records text, not bytes; write the bytes outside the plan"
        // a directory made for real, under no operation the plan records
        // [D:plan-unrecorded-writes]
        | [| "Path"; "newTempDir" |] ->
            found
                te.Span
                "'Path.newTempDir' is refused inside 'plan' — it creates a directory for real, and a dry run changes nothing; make the directory outside the plan"
        // it would end the script with the plan unapplied
        | [| "exit" |] ->
            found
                te.Span
                "'exit' is refused inside 'plan' — it ends the script before the plan it is building can be applied; leave the block, then exit"
        // the working directory is the process's, and a plan has no PlanOp
        // for it: a `cd` here would move every later relative path, in
        // the plan and after it
        | [| "cd" |] ->
            found
                te.Span
                "'cd' is refused inside 'plan' — it changes the working directory for real, and the plan cannot record that; use 'within cd' for the lines that need it, or change directory outside the plan"
        // a command reifier targets a spawn (proc) — refused; a
        // library desugar (|seqIter/…) targets a plain member and is
        // captured like any weir-native op, never refused
        // [D:desugar-namespace]
        | _ when Weir.Effects.isCommandReifier n ->
            found
                te.Span
                "a reifier runs a command, and commands are refused inside 'plan' — what a program changes cannot be recorded; plan covers weir's own File/Dir/Http changes only"
        | _ -> None
    // a local binder shadows a refusing top-level helper
    | TELet(n, _, v, b) ->
        planRefusalRoot refused v
        |> Option.orElseWith (fun () -> planRefusalRoot (without [ n ]) b)
    | TELetPat(p, v, b) ->
        planRefusalRoot refused v
        |> Option.orElseWith (fun () -> planRefusalRoot (without (patBound p)) b)
    | TELambda(p, _, b) -> planRefusalRoot (without [ p ]) b
    | TELambdaPat(p, b) -> planRefusalRoot (without (patBound p)) b
    | _ -> Check.tryPickChild (planRefusalRoot refused) te

let firstPlanRefusal (refused: Map<string, string>) (te: TypedExpr) : (Span * string) option =
    planRefusalRoot refused te |> Option.map (fun (span, msg, _) -> span, msg)

/// a top-level binding's plan-refusal summary: Some message when it is a
/// function whose body reaches a refusal (data ran outside any plan)
/// [D:plan-helper-refusal]
let planRefusalOf (refused: Map<string, string>) (te: TypedExpr) : string option =
    if tyHasFun te.Ty then
        planRefusalRoot refused te |> Option.map (fun (_, _, root) -> root)
    else
        None

// ---- exec through helpers [D:exec-scope-transitive] -----------------
// The lexical refusal (Check.execInScope/execInAlways) sees only the
// scope's own text; a helper whose body reaches `cmd | exec` skips the
// teardown just the same. Earlier top-level FUNCTIONS that reach an
// exec ride the env (ExecHelpers), as plan refusals do
// [D:plan-helper-refusal]; a call inside a resource scope, an always
// block or a fan-out arm refuses at the call. Unknown callables (a
// function parameter, an import's member) are the run-time backstop's.

let private isExecVar (n: string) = n.StartsWith "|execed"

// the first exec site under the expression: Some(span, None) for a
// direct exec, Some(span, Some helper) for a call into an exec helper.
// A local binder shadows a top-level helper.
let rec private execReach (helpers: Set<string>) (te: TypedExpr) : (Span * string option) option =
    let without names =
        names |> List.fold (fun h n -> setDrop n h) helpers

    match te.Kind with
    | TEVar n when isExecVar n -> Some(te.Span, None)
    | TEVar n when helpers.Contains n -> Some(te.Span, Some n)
    | TELet(n, _, v, b) -> execReach helpers v |> Option.orElseWith (fun () -> execReach (without [ n ]) b)
    | TELetPat(p, v, b) ->
        execReach helpers v
        |> Option.orElseWith (fun () -> execReach (without (patBound p)) b)
    | TELambda(p, _, b) -> execReach (without [ p ]) b
    | TELambdaPat(p, b) -> execReach (without (patBound p)) b
    | _ -> Check.tryPickChild (execReach helpers) te

/// a top-level binding is an exec helper when it is a function whose
/// body reaches an exec, directly or through another helper
let execHelperOf (helpers: Set<string>) (te: TypedExpr) : bool =
    tyHasFun te.Ty && (execReach helpers te).IsSome

// the fan-out family: its arms run on worker threads the exec would
// orphan — never cut, never joined [D:exec-scope-transitive]
let private fanoutName (n: string) : string option =
    match n with
    | "|seqPiter" -> Some "pfor"
    | "Seq.pmap"
    | "Seq.pmapWith"
    | "Seq.piter"
    | "Seq.piterWith"
    | "Seq.pfirst"
    | "Seq.pfirstWith" -> Some n
    | _ -> None

let private execInFanoutMessage (name: string) (helper: string option) : string =
    let subject =
        match helper with
        | None -> "'exec'"
        | Some h -> $"'{h}' reaches 'exec' in its body, and 'exec'"

    let repair =
        match helper with
        | None -> "run the command without exec"
        | Some _ -> "run its command without exec"

    $"{subject} inside a '{name}' arm is refused — exec replaces weir's process, so the other arms would be orphaned, never cut or joined; {repair}"

/// the first exec reached inside a resource scope, an always block or a
/// fan-out arm — lexically or through a helper [D:exec-scope-transitive]
let rec execScopeViolation (helpers: Set<string>) (te: TypedExpr) : (Span * string) option =
    let recur = execScopeViolation helpers

    let without names =
        names |> List.fold (fun h n -> setDrop n h) helpers

    match te.Kind with
    | TEWithin(kind, _, arg, opts, body) when (Check.execScopeLoss kind).IsSome ->
        let what = (Check.execScopeLoss kind).Value
        // a server's handler runs while the scope is live; another
        // kind's argument runs before it opens
        let live =
            match kind with
            | WithinServe -> [ arg; opts ] |> List.choose id
            | _ -> []

        (live @ [ body ])
        |> List.tryPick (execReach helpers)
        |> Option.map (fun (span, h) -> span, Check.execInScopeMessage kind what h)
        |> Option.orElseWith (fun () -> Check.tryPickChild recur te)
    | TEAlways(body, cleanup) ->
        execReach helpers body
        |> Option.map (fun (span, h) -> span, Check.execInAlwaysMessage false h)
        |> Option.orElseWith (fun () ->
            execReach helpers cleanup
            |> Option.map (fun (span, h) -> span, Check.execInAlwaysMessage true h))
        |> Option.orElseWith (fun () -> Check.tryPickChild recur te)
    | TEApp _ ->
        match (headOf te).Kind with
        | TEVar n when (fanoutName n).IsSome ->
            Check.tryPickChild (execReach helpers) te
            |> Option.map (fun (span, h) -> span, execInFanoutMessage (fanoutName n).Value h)
            |> Option.orElseWith (fun () -> Check.tryPickChild recur te)
        | _ -> Check.tryPickChild recur te
    | TELet(n, _, v, b) -> recur v |> Option.orElseWith (fun () -> execScopeViolation (without [ n ]) b)
    | TELetPat(p, v, b) ->
        recur v
        |> Option.orElseWith (fun () -> execScopeViolation (without (patBound p)) b)
    | TELambda(p, _, b) -> execScopeViolation (without [ p ]) b
    | TELambdaPat(p, b) -> execScopeViolation (without (patBound p)) b
    | _ -> Check.tryPickChild recur te

/// scan a checked statement's tree for `pure` regions and report the
/// first violation [D:pure-stage1] — the env tracks bindings on the way
/// down exactly as isPureExpr does, so a region deep in a statement
/// still sees the statement's own earlier lets
let rec pureViolation (refused: Map<string, string>) (env: Map<string, bool>) (te: TypedExpr) : (Span * string) option =
    match te.Kind with
    | TEWithin(kind, _, arg, opts, body) ->
        (match kind with
         // pure: the located teaching names the offender's effect
         // family [D:pure-stage1] — the full message is built here so
         // the readonly ceiling can carry its own
         | WithinPure ->
             firstEffect env body
             |> Option.map (fun (span, phrase) -> span, $"this 'pure' block forbids effects, but {phrase}")
         // the read-only ceiling [D:pure-stage2]: ambient reads pass,
         // external mutation refuses — the located teaching names the
         // offender and its class
         | WithinReadonly ->
             (firstMutation env body
              |> Option.map (fun (span, phrase) ->
                  span, $"this 'readonly' block forbids external mutation, but {phrase} — reads are allowed"))
             // a plan nested in it reads as no mutation, and keeps its
             // own refusals
             |> Option.orElseWith (fun () -> pureViolation refused env body)
         // the plan scope [D:plan-apply]: fs/http mutations are
         // captured (fine), proc and nested apply refuse — then keep
         // walking the body for nested pure/readonly/plan regions
         | WithinPlan ->
             firstPlanRefusal refused body
             |> Option.orElseWith (fun () -> pureViolation refused env body)
         | WithinTmp
         | WithinCd
         | WithinEnv
         | WithinProc
         | WithinServe
         | WithinLock ->
             [ arg; opts ]
             |> List.choose id
             |> List.tryPick (pureViolation refused env)
             |> Option.orElseWith (fun () -> pureViolation refused env body))
    | TELet(n, _, v, b) ->
        match pureViolation refused env v with
        | Some _ as r -> r
        | None -> pureViolation refused (Map.add n (isPureExpr env v) env) b
    | TELetPat(p, v, b) ->
        match pureViolation refused env v with
        | Some _ as r -> r
        | None -> pureViolation refused (if isPureExpr env v then bindParts p env else dropPat p env) b
    | TELambda(p, _, b) -> pureViolation refused (bindParam te p env) b
    | TELambdaPat(p, b) -> pureViolation refused (bindPatParam te p env) b
    | TEMatch(s, arms) ->
        pureViolation refused env s
        |> Option.orElseWith (fun () ->
            let parts = isPureExpr env s

            arms
            |> List.tryPick (fun (p, g, b) ->
                let inArm = if parts then bindParts p env else dropPat p env

                g
                |> Option.bind (pureViolation refused inArm)
                |> Option.orElseWith (fun () -> pureViolation refused inArm b)))
    | TERetry(_, o, w, b, u) ->
        [ Some o; w; Some b ]
        |> List.choose id
        |> List.tryPick (pureViolation refused env)
        |> Option.orElseWith (fun () ->
            u
            |> Option.bind (fun ((n, _), body) -> pureViolation refused (shadow n env) body))
    | _ -> Check.tryPickChild (pureViolation refused env) te

// ---- a list pipeline that no longer stops early [D:list-type] --------------
// Over a list a transformer finishes where it is written, so a pipeline
// that leaned on laziness to stop runs every element: a reader that takes
// the first hit finds the work already done, and a `takeWhile` has asked
// its predicate of the whole list before a later stage could change the
// answer. Only a function that is not pure is worth the word — a pure one
// costs time, never a different result.

/// a `Seq` member as a stage of a pipeline: the arguments before its
/// sequence, whether the first is a function it calls per element,
/// whether a lazy one hands elements on as they are asked for, and
/// whether it reads no further than it needs
type private StageShape = {
    Lead: int
    Calls: bool
    Streams: bool
    Stops: bool
}

let private stageShapes: Map<string, StageShape> =
    let shape lead calls streams stops = {
        Lead = lead
        Calls = calls
        Streams = streams
        Stops = stops
    }

    Map [
        "Seq.map", shape 1 true true false
        "Seq.where", shape 1 true true false
        "Seq.choose", shape 1 true true false
        "Seq.collect", shape 1 true true false
        "Seq.scan", shape 2 true true false
        "Seq.skipWhile", shape 1 true true false
        "Seq.distinctBy", shape 1 true true false
        "Seq.takeWhile", shape 1 true true true
        "Seq.take", shape 1 false true true
        "Seq.skip", shape 1 false true false
        "Seq.distinct", shape 0 false true false
        "Seq.indexed", shape 0 false true false
        "Seq.pairwise", shape 0 false true false
        "Seq.ofList", shape 0 false true false
        "Seq.tryFind", shape 1 true false true
        "Seq.find", shape 1 true false true
        "Seq.tryPick", shape 1 true false true
        "Seq.pick", shape 1 true false true
        "Seq.exists", shape 1 true false true
        "Seq.forall", shape 1 true false true
        "Seq.contains", shape 1 false false true
        "Seq.item", shape 1 false false true
        "Seq.tryItem", shape 1 false false true
        "Seq.head", shape 0 false false true
        "Seq.tryHead", shape 0 false false true
        "Seq.isEmpty", shape 0 false false true
        "Seq.iter", shape 1 true false false
        "Seq.fold", shape 2 true false false
    ]

/// the members the judgement reads as stages
let stageMembers: string list = stageShapes |> Map.toList |> List.map fst

type private AppliedStage = {
    Member: string
    // as the author wrote it: a `for` is not `Seq.iter` to them
    Shown: string
    At: Span
    Shape: StageShape
    Fn: TypedExpr option
    Input: TypedExpr
}

// a stage member given its sequence, piped or applied
let private appliedStage (te: TypedExpr) : AppliedStage option =
    let rec spine (t: TypedExpr) (args: TypedExpr list) =
        match t.Kind with
        | TEApp(f, a) -> spine f (a :: args)
        // `xs[^n]` reads to the end, whichever member classifies it
        | TEVar "|seqItemFromEnd" -> None
        | TEVar n ->
            let name = Weir.Effects.libraryDesugarTarget n |> Option.defaultValue n

            let shown =
                match n with
                | "|seqIter" -> "the `for` body"
                | "|seqMap" -> "the `[for …]` element"
                | "|seqItem" -> "the `[n]` index"
                | _ -> $"`{name}`"

            Map.tryFind name stageShapes
            |> Option.map (fun shape -> name, shown, t.Span, shape, args)
        | _ -> None

    let stage (name, shown, at, shape, lead: TypedExpr list) (input: TypedExpr) =
        match input.Ty with
        | TSeq _ when lead.Length = shape.Lead ->
            Some {
                Member = name
                Shown = shown
                At = at
                Shape = shape
                Fn = if shape.Calls then List.tryHead lead else None
                Input = input
            }
        | _ -> None

    match te.Kind with
    | TEPipe(x, f) -> spine f [] |> Option.bind (fun s -> stage s x)
    | TEApp _ ->
        spine te []
        |> Option.bind (fun (name, shown, at, shape, args) ->
            match List.rev args with
            | x :: lead -> stage (name, shown, at, shape, List.rev lead) x
            | [] -> None)
    | _ -> None

/// a stage that finished over its whole list before a later one could
/// stop it: the member and where it is written, the later one as the
/// author wrote it, and whether what is lost is the stage's own bound
/// (a `takeWhile` whose answer the later work moves) or the later
/// reader's early stop
type EagerRun = {
    Stage: string
    At: Span
    Later: string
    Bound: bool
}

// the first such stage of one pipeline, reading from its source
let private eagerRunIn (impure: TypedExpr -> bool) (chain: AppliedStage[]) : EagerRun option =
    let isList (t: TypedExpr) =
        match t.Ty with
        | TSeqK(_, kind) -> isDataKind kind
        | _ -> false

    let calls (s: AppliedStage) = s.Fn |> Option.exists impure

    // what follows stage i, while each stage between still hands on
    let rec later (i: int) (j: int) : EagerRun option =
        if j >= chain.Length then
            None
        else
            let found bound =
                Some {
                    Stage = chain[i].Member
                    At = chain[i].At
                    Later = chain[j].Shown
                    Bound = bound
                }

            if chain[i].Member = "Seq.takeWhile" && calls chain[j] then
                found true
            elif chain[j].Shape.Stops then
                found false
            elif chain[j].Shape.Streams then
                later i (j + 1)
            else
                None

    seq { 0 .. chain.Length - 1 }
    |> Seq.tryPick (fun i ->
        if chain[i].Shape.Streams && isList chain[i].Input && calls chain[i] then
            later i (i + 1)
        else
            None)

/// whether reading a name bound to this is pure: data in memory is,
/// whatever computed it; a function or a lazy sequence is as pure as its
/// expression
let readsPure (env: Map<string, bool>) (bound: TypedExpr) : bool =
    not (tyMayRun bound.Ty) || isPureExpr env bound

/// every pipeline in a statement that runs a function that is not pure
/// over a whole list where a lazy one would have stopped — one finding
/// a pipeline, at its first such stage; `env` holds readsPure of the
/// names in scope
let eagerRuns (env: Map<string, bool>) (te: TypedExpr) : EagerRun list =
    let acc = ResizeArray<EagerRun>()

    let chainTo (te: TypedExpr) =
        let rec go (te: TypedExpr) (below: AppliedStage list) =
            match appliedStage te with
            | Some s -> go s.Input (s :: below)
            | None -> below

        go te [] |> Array.ofList

    // `fed` marks a stage's own sequence: its pipeline is judged where it ends
    let rec walk (env: Map<string, bool>) (fed: bool) (te: TypedExpr) =
        if not fed then
            eagerRunIn (fun fn -> not (isPureExpr env fn)) (chainTo te)
            |> Option.iter acc.Add

        match te.Kind with
        | TELet(n, _, v, b) ->
            walk env false v
            walk (Map.add n (readsPure env v) env) false b
        | TELetPat(p, v, b) ->
            walk env false v
            walk (if isPureExpr env v then bindParts p env else dropPat p env) false b
        | TELambda(p, _, b) -> walk (bindParam te p env) false b
        | TELambdaPat(p, b) -> walk (bindPatParam te p env) false b
        | TEMatch(s, arms) ->
            walk env false s
            let parts = isPureExpr env s

            for p, g, b in arms do
                let inArm = if parts then bindParts p env else dropPat p env
                Option.iter (walk inArm false) g
                walk inArm false b
        | _ ->
            match appliedStage te with
            | Some s -> Check.iterChildren (fun c -> walk env (obj.ReferenceEquals(c, s.Input)) c) te
            | None -> Check.iterChildren (walk env false) te

    walk env false te
    List.ofSeq acc
