module Weir.Effects

// The ambient/mutation partition [D:pure-stage2] — Stage 2 of PLAN-pure.
//
// Every builtin carries an effect label ({ fs.read, fs.write, net,
// proc, env, clock }); the labels live implicitly in Purity's
// classification sets and effectPhrase vocabulary (there is no
// materialized label table — the classifier is the table). This module
// refines that table into a two-way split by one principled line: does
// an effect read the world (ambient input — reproducible) or change it
// (external mutation)?
//
//   - Ambient (reads, changes nothing): fs.read, env, clock, the query
//     subset of net (GET/HEAD/OPTIONS/QUERY — idempotent by HTTP's own
//     semantics), Net.portOpen (a probe), and Self.stdin (ambient input).
//   - Mutation (changes the world): fs.write, fs.delete, proc (a command
//     or a Proc member — opaque read+write), console writes, log writes,
//     `exit`, and the mutating subset of net (POST/PUT/DELETE/PATCH).
//
// This line is load-bearing twice, which is why it earns its own tier:
// it is the `readonly` ceiling (a computation that only reads
// ambient input is reproducible) and it is exactly [PLAN-plan-apply]'s
// reads-run / mutations-capture rule. One classification, two consumers.
//
// It lives here — before Builtins (Eval) and before Purity (Check) — so
// both ends consult the same source of truth: the checker refuses a
// mutation in a `readonly` block, and the interpreter (plan/apply)
// classifies a builtin call at eval time. `net` cannot be split on the
// name alone: `Http.send` carries its method in the request value, so
// its class is per-call — resolved at the value (Builtins reads the
// runtime request's method case; the checker reads a literal request's
// method where derivable, else conservatively refuses via the unknown
// path).

type EffectClass =
    | Ambient
    | Mutation

// ---- the effectful-name classification (here, not in Purity, so the
// partition can gate on it) [D:pure-stage2] --------------------------------
// whole effectful modules (new members default impure — the safe drift
// direction), the effectful members of otherwise-pure modules, and the
// bare effectful names. `fail` stays pure (control flow); `exit` does
// not. This is the set the boolean purity judgement reads and the gate
// effectClass reads (a name outside it is pure → no class).
let effectfulModules =
    // Term/Color read the terminal (width, tty-ness) — ambient; Term.setTitle
    // writes it (a mutation, placed in effectClass) [D:term-title]
    // [D:purity-ambient]
    Modules.rows
    |> List.filter (fun r -> r.Whole && r.Effect <> Modules.NoEffect)
    |> List.map (fun r -> r.Name)
    |> Set.ofList

let effectfulQualified =
    Set [
        "Http.send"
        "Http.expect"
        "Http.stream"
        "Http.lines"
        "Http.query"
        "Path.glob"
        "Path.globPattern"
        // reads PATH and the filesystem [D:path-which]
        "Path.which"
        "Path.has"
        "Path.tempRoot"
        "Path.newTempDir"
        // the home/XDG dirs read the environment [D:purity-ambient]
        "Path.home"
        "Path.configHome"
        "Path.stateHome"
        "Path.cacheHome"
        "Instant.now"
        // nondeterministic generators [D:uuid]: randomness is ambient
        // input like the clock; Uuid.v5 is a pure function of its args
        "Uuid.v4"
        "Uuid.v7"
        "Uuid.v7At"
        "Duration.sleep"
        "Duration.measure"
        // Self.stdin is a per-run value injected by Script (not a
        // Builtins member), so the effect walk sees a plain variable
        // — classified here or nowhere. Reading it drains the live
        // one-shot fd: ambient input, an effect. Its siblings
        // (Self.args/pid/scriptPath/entryPath) are per-run constants
        // and stay pure-admissible [D:pure-stdin-ctors]
        "Self.stdin"
        // Self.prompt is a static builtin under the Self name [D:prompt]:
        // reads stdin, writes stderr — ambient input like Self.stdin
        "Self.prompt"
        // the one member of Plan that acts [D:plan-apply]: it runs the
        // plan's writes, deletes and requests
        "Plan.apply"
    ]

// `cd` writes the process's directory, `pwd` reads it [D:purity-ambient]
let effectfulBare = Set [ "ls"; "glob"; "print"; "printerr"; "exit"; "cd"; "pwd" ]

// the library desugars [D:desugar-namespace]: `|`-prefixed keys that a
// rewrite (for, ranges, retry/poll) targets at a plain library member,
// not a spawn — the other `|`-family (the command reifiers |completed
// /|orFailed/|print/…) does target a command. Both wear the un-typeable
// `|` prefix, so `StartsWith "|"` alone conflates them; a classifier
// must consult this map and read the library key as its target member.
// The one copy lives here (before both Builtins' alias registration and
// the Purity/Can classifiers) so the sugar's meaning and its
// classification cannot drift — Builtins.internalAliases resolves each
// triple to its Value from the same list.
let libraryDesugars: (string * string * string) list = [
    "|seqIter", "Seq", "iter"
    // `pfor` [D:pfor]
    "|seqPiter", "Seq", "piter"
    "|seqMap", "Seq", "map"
    "|seqToList", "Seq", "toList"
    "|seqAppend", "Seq", "append"
    // `$*xs` [D:join-splice]
    "|strJoin", "Str", "join"
    "|seqRange", "Seq", "range"
    // `[a..b]` [D:list-type]: classified as the range it is; its value is
    // the list (Builtins.internalAliases)
    "|listRange", "Seq", "range"
    "|seqItem", "Seq", "item"
    // `xs[^n]` [D:range-slicing]: classified as Seq.item; its value is
    // the from-end twin (Builtins.internalAliases)
    "|seqItemFromEnd", "Seq", "item"
    // Seq.sum and Seq.average at a non-int element type
    // [D:seq-sum-additive]: classified as the member, valued per type
    // a hole of a glob pattern [D:glob-pattern-at-call]: pure text
    "|globHole", "Str", "trim"
    "|seqSumFloat", "Seq", "sum"
    "|seqSumSize", "Seq", "sum"
    "|seqSumDuration", "Seq", "sum"
    "|seqAverageFloat", "Seq", "average"
    "|seqAverageSize", "Seq", "average"
    "|seqAverageDuration", "Seq", "average"
    "|retryDefaults", "Retry", "defaults"
    "|pollDefaults", "Poll", "defaults"
    // repeat's desugar base [D:repeat]: internal only (interval is
    // required, so Repeat has no public defaults) — read as the record
    // value it is
    "|repeatDefaults", "Repeat", "defaults"
    // within serve's key=value base [D:serve-defaults]
    "|serveDefaults", "Server", "defaults"
    // a typed `~` in a command word [D:tilde]
    "|home", "Path", "home"
    // `NAME=value cmd`'s overlay items [D:env-prefix]
    "|envPair", "Env", "pair"
]

// a `|`-desugar key → its qualified target member (Some "Seq.iter"),
// or None when the name is not a library desugar (a command reifier, or
// not a `|`-name at all). A classifier reads a library desugar as this
// target; a command reifier stays a spawn.
let private libraryDesugarTargets: Map<string, string> =
    libraryDesugars |> List.map (fun (k, m, f) -> k, $"{m}.{f}") |> Map.ofList

let libraryDesugarTarget (n: string) : string option = libraryDesugarTargets.TryFind n

/// the `|`-name family split [D:desugar-namespace]: a command reifier
/// targets a spawn (effectful); a library desugar targets a plain member
/// (classified as that member, never as a command).
let isCommandReifier (n: string) =
    n.StartsWith "|"
    && not (libraryDesugarTargets.ContainsKey n)
    // a validated type's `create` is weir code, no spawn [D:validated-types]
    && not (n.StartsWith Weir.Types.createVarPrefix)
    // `function`'s own parameter is a binder, no spawn
    && n <> "|function"

/// is a name classified-effectful? A command reifier targets a spawn
/// [D:exit-reifiers]; a library desugar reads as its target member, so a
/// pure library target (Seq.iter) is not effectful [D:desugar-namespace].
let rec effectfulName (n: string) =
    if n.Contains "." then
        effectfulQualified.Contains n
        || (match n.Split '.' with
            | [| m; _ |] -> effectfulModules.Contains m
            | _ -> false)
    else
        match libraryDesugarTarget n with
        | Some target ->
            // read the desugar as its target member (Seq.iter is pure);
            // the recursion terminates — a target is never a `|`-name
            effectfulName target
        | None -> effectfulBare.Contains n || isCommandReifier n

// the filesystem write members (File/Dir), the fs.write ∪ fs.delete
// label's membership — the one source both effectClass (the partition)
// and Purity.effectPhrase (the teaching vocabulary) read, so the two
// cannot drift.
let fsWriteMembers =
    Set [
        "write"
        "writeAtomic"
        "writeBytes"
        "writeText"
        "append"
        "appendText"
        "copy"
        "create"
        "delete"
        "deleteAll"
        "move"
    ]

// the safe HTTP methods — the per-method net split's source of truth,
// shared by the check-time literal path and eval-time resolution. Method
// names are the union case names uppercased (Builtins.httpMethodName's
// shape) or an `Other` verb as written, compared case-insensitively:
// GET/HEAD/OPTIONS/QUERY/TRACE are Ambient; every other verb — the
// mutating cases and any other `Other` — is Mutation [D:http-safe-verbs].
let httpSafeMethods = Set [ "GET"; "HEAD"; "OPTIONS"; "QUERY"; "TRACE" ]

/// class of an `Http.send` call from its method name (Get/Post/…, or an
/// `Other` verb, any casing) — the per-method net split. The safe verbs
/// are ambient; everything else is mutation.
let httpMethodClass (methodCase: string) : EffectClass =
    if httpSafeMethods.Contains(methodCase.ToUpperInvariant()) then
        Ambient
    else
        Mutation

/// class of an effectful name. `Http.send` is method-dependent and
/// returns None here (the caller resolves it from the request value —
/// eval-time in Builtins, or the literal-request path in the checker);
/// every other classified-effectful name has a fixed class. The dispatch
/// mirrors Purity.effectPhrase's exactly — same label table, one
/// refinement, so a name effectPhrase names is a name effectClass places.
let effectClass (n: string) : EffectClass option =
    if not (effectfulName n) then
        None // a pure name has no class — the partition is over effects only
    elif isCommandReifier n then
        Some Mutation // a COMMAND reifier targets a spawn (proc); a library
    // desugar never reaches here — effectfulName already read it as its
    // pure target [D:desugar-namespace]
    else
        match n with
        | "print"
        | "printerr" -> Some Mutation // a console write changes the world
        | "Self.prompt" -> Some Mutation // reads stdin and writes the prompt to stderr
        | "Term.setTitle" -> Some Mutation // writes the title escape to the terminal [D:term-title]
        | "exit" -> Some Mutation // takes the process down
        | "cd" -> Some Mutation // writes the process's directory [D:purity-ambient]
        | "pwd" -> Some Ambient // reads the process's directory
        | "ls"
        | "glob"
        | "Path.glob"
        | "Path.globPattern" -> Some Ambient // reads the filesystem
        | "Path.which"
        | "Path.has" -> Some Ambient // reads PATH and the filesystem [D:path-which]
        // Path.tempRoot is a pure query (the tmp root path); Path.newTempDir
        // creates a directory — a filesystem write, external mutation
        | "Path.tempRoot" -> Some Ambient
        | "Path.home"
        | "Path.configHome"
        | "Path.stateHome"
        | "Path.cacheHome" -> Some Ambient // reads HOME / XDG_* [D:purity-ambient]
        | "Path.newTempDir" -> Some Mutation
        | "Instant.now" -> Some Ambient // reads the clock (ambient input)
        | "Uuid.v4"
        | "Uuid.v7"
        | "Uuid.v7At" -> Some Ambient // draws randomness (v7 also the clock)
        | "Duration.sleep" -> Some Ambient // waits on the clock — no world change
        | "Duration.measure" -> Some Ambient // reads the clock
        | "Self.stdin" -> Some Ambient // reads the process's input stream
        // Http.send/expect: per-method, resolved at the request value (None here)
        | "Http.send"
        | "Http.expect"
        | "Http.stream" -> None
        | "Http.lines" -> Some Ambient // reads an open stream
        | "Http.query" -> Some Ambient // the query method — idempotent
        | _ ->
            match n.Split '.' with
            | [| ("File" | "Dir"); m |] when fsWriteMembers.Contains m -> Some Mutation
            | _ ->
                // the module's own row [D:module-table]; a name with none is
                // an unclassified effect: the safe (refusing) direction
                match Modules.rowFor n |> Option.map (fun r -> r.Effect) with
                | Some(Modules.Reads _) -> Some Ambient
                | Some(Modules.Writes _)
                | Some Modules.NoEffect
                | None -> Some Mutation
