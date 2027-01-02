module Weir.Can

// `weir check --can` [D:can-report]: what a script can do, derived
// from the typed tree after a clean check — a separate post-check
// walk, so the collector cannot touch the check's error path by
// construction (the design argument the order-insensitive Eq arm won
// on). This is a report, not an effect system: no annotations, no
// inference on signatures — if it ever wants one, reopen the question.
//
// Capability, not behaviour: a command inside a branch that never runs
// still counts — the report is a sound over-approximation of
// weir-level actions, never a prediction. The model boundary, stated
// once: the report covers what weir spawns and touches; any external
// can itself spawn children, read files, or reach the network — no
// static report closes that, and the interpreter list below only
// marks the common deliberate escapes (their argument is a program
// this report cannot read).

open Weir.Types
open Weir.Ast
open Weir.Check
open Weir.Assemble
open Weir.ReplColor
open Weir.Statements
open Weir.ModuleLoader
open Weir.Diagnostics
open Weir.Sigs
open Weir.Init
open Weir.Analyze
open Weir.Script

type Site = { File: string; Line: int; Col: int }

type Fact =
    | Runs of prog: string
    // a dynamic head [D:dynamic-head]: the program is a runtime value
    // — an unresolved external, counted with the opaque sites
    | RunsDyn of display: string
    | OpaqueArg of interp: string
    | FsRead of member_: string * path: string option
    | FsWrite of member_: string * path: string option
    | TempWrite of what: string
    | CwdChange of via: string
    | Network of member_: string * url: string option
    | EnvRead of what: string
    | EnvWrite of via: string * names: string list option
    | SecretLoad of what: string
    | SecretArgv of prog: string
    | ProcScope
    // a scoped HTTP listener [D:http-serve]: binds a port and runs a
    // handler per request — the listen side of the network, distinct
    // from Network's client sends
    | ServeScope of port: int option
    | ProcCtl of member_: string
    // a plan's operations are data from anywhere [D:plan-apply]: the
    // report cannot list what applying one writes, so it is an opaque site
    | PlanApply
    | Terminates of via: string

type Cap = { Fact: Fact; Site: Site }

// the common deliberate escapes: heads whose argument is a program
// this report cannot read. Everything else external is still listed
// under runs — this set only adds the loud opaque marker.
let private interpreters =
    Set [
        "sh"
        "bash"
        "zsh"
        "dash"
        "ksh"
        "python"
        "python3"
        "perl"
        "ruby"
        "node"
        "deno"
        "env"
        "xargs"
        "sudo"
        "doas"
        "nohup"
        "timeout"
        "watch"
        "eval"
        // weir itself [D:can-report]: `weir file.weir` takes a
        // program as its argument in exactly sh -c's sense — the
        // report cannot see through it (the showcase had 22
        // unmarked self-invocations without this entry)
        "weir"
    ]

// a program named by its path is that program [D:can-opaque-path]:
// `/bin/sh -c "…"` is `sh -c "…"` to the report as it is to the kernel
let private isInterpreter (prog: string) : bool =
    interpreters.Contains(prog.Substring(prog.LastIndexOfAny [| '/'; '\\' |] + 1))

// module-member classification: what a reference to each member means
// for the report. Pure members (Path.fileName, Http.get the
// constructor…) are deliberately absent — building a request is not
// sending it.
// the filesystem members' side comes from the purity partition
// (Effects.effectClass), never a second hand-kept list [D:can-report]:
// a File/Dir member the partition calls a mutation is a write here, any
// other is a read. The Path/Env members that touch the filesystem ride
// the same question.
let private fsPathReads =
    Set [ "Path.glob"; "Path.globPattern"; "Path.which"; "Path.has"; "Env.fromFile" ]

/// Some true = a filesystem write, Some false = a read, None = neither
let private fsSide (qual: string) : bool option =
    match qual.Split '.' with
    | [| ("File" | "Dir"); _ |] ->
        (match Weir.Effects.effectClass qual with
         | Some Weir.Effects.Mutation -> Some true
         | _ -> Some false)
    | _ ->
        if fsPathReads.Contains qual then Some false
        elif qual = "Path.newTempDir" then Some true
        else None

let private isFsRead (qual: string) = fsSide qual = Some false
let private isFsWrite (qual: string) = fsSide qual = Some true

let private networkMembers =
    Set [ "Http.send"; "Http.expect"; "Http.stream"; "Net.portOpen" ]

// the request constructors — the one-ctor-deep shapes whose literal url
// a send/expect report can name [D:fetch-retired]
let private httpCtorMembers =
    Set [
        "Http.get"
        "Http.post"
        "Http.put"
        "Http.delete"
        "Http.patch"
        "Http.head"
        "Http.options"
        "Http.query"
    ]

// the one-var reads name a literal variable [D:env-need-getor]
let private envOneVar = Set [ "Env.tryGet"; "Env.get"; "Env.getOr" ]

let private procMembers = Set [ "Proc.stop"; "Proc.wait" ]

// which argument a path-taking member's path is [D:file-reader-order]: the
// two offset readers take it last, so a literal there is read from its own
// slot; every other File/Dir member (and the one-var Env reads) leads
// with it
let private pathSlotOf (qual: string) : int =
    match qual with
    | "File.readBytesAt" -> 2
    | "File.readFrom" -> 1
    | _ -> 0

// overlay names, when literal [D:can-report]: Env.pair lists and
// Env.ofPairs tuple lists carry their keys statically; a let-bound
// overlay resolves through the binds map (top-level and expression
// lets both register). Anything else is reported as unknown.
let rec private envNamesOf
    (binds: System.Collections.Generic.Dictionary<string, string list>)
    (e: TypedExpr)
    : string list option =
    let allSome (xs: 'a option list) =
        if xs |> List.forall Option.isSome then
            Some(xs |> List.map Option.get)
        else
            None

    let pairKey (item: TypedExpr) =
        match item.Kind with
        // the NAME=value words — `within env A=1` and a command's prefix
        // [D:within-env-pairs] [D:env-prefix]
        | TEApp({
                    Kind = TEApp({
                                     Kind = TEVar("Env.pair" | "|envPair")
                                 },
                                 { Kind = TEStr k })
                },
                _) -> Some k
        | TETuple [ { Kind = TEStr k }; _ ] -> Some k
        | _ -> None

    match e.Kind with
    | TEVar n ->
        match binds.TryGetValue n with
        | true, ns -> Some ns
        | _ -> None
    | TEApp({ Kind = TEVar "Env.ofPairs" }, inner) -> envNamesOf binds inner
    | TEList items -> items |> List.map pairKey |> allSome
    | _ -> None

/// a field's type loads a Secret: itself, or one an Option, a sequence
/// or a Map holds [D:can-secret-load]
let rec private loadsSecret (t: Ty) : bool =
    match t with
    | TSecret -> true
    | TNamed(("Option" | "Map"), args) -> args |> List.exists loadsSecret
    | TSeq inner -> loadsSecret inner
    | _ -> false

/// the Secret fields an adapter's shape reads, each with its record
/// [D:can-secret-load]; a shape that is a Secret outside any record has
/// the empty field name
let private secretFieldsOf (shape: Yaml.Shape) : (string * string) list =
    let seen = System.Collections.Generic.HashSet<string>()
    let acc = ResizeArray<string * string>()

    let rec holds (s: Yaml.Shape) =
        match s with
        | Yaml.SSecret -> true
        | Yaml.SOpt i
        | Yaml.SSeq i
        | Yaml.SPairs i
        | Yaml.SMap i -> holds i
        | _ -> false

    let rec go (s: Yaml.Shape) =
        match s with
        | Yaml.SRec(name, fields) ->
            if seen.Add name then
                for field, _, shape in fields do
                    if holds shape then
                        acc.Add(field, name)

                    go shape
        | Yaml.SOpt i
        | Yaml.SSeq i
        | Yaml.SPairs i
        | Yaml.SMap i -> go i
        | Yaml.SUnion(_, _, cases, _) ->
            for _, _, payload in cases do
                payload |> Option.iter go
        | Yaml.SValid(_, _, payload) -> go payload
        | _ -> ()

    if holds shape then
        acc.Add("", "")

    go shape
    List.ofSeq acc

/// walk one typed expression, mapping spans through the logical line's
/// segment table (the same translation every diagnostic uses)
let rec private walkExpr
    (binds: System.Collections.Generic.Dictionary<string, string list>)
    (site: Span -> Site)
    (acc: ResizeArray<Cap>)
    (te: TypedExpr)
    : unit =
    let add fact (span: Span) =
        acc.Add { Fact = fact; Site = site span }

    // a literal argument, one level deep — never a guess
    let literalStr (e: TypedExpr) =
        match e.Kind with
        | TEStr s -> Some s
        | _ -> None

    let rec headOf (e: TypedExpr) =
        match e.Kind with
        | TEApp(g, _) -> headOf g
        | k -> k

    let rec argsOf (e: TypedExpr) =
        match e.Kind with
        | TEApp(g, a) -> argsOf g @ [ a ]
        | _ -> []

    // a dotted head's member name, "" for any other head
    let memberOf (e: TypedExpr) =
        match headOf e with
        | TEVar q when q.Contains "." -> q
        | _ -> ""

    let secretLoads (adapter: string) (fields: (string * string) list) =
        for field, record in fields do
            add
                (SecretLoad(
                    if field = "" then
                        $"a Secret ({adapter})"
                    else
                        $"{field} ({adapter} {record})"
                ))
                te.Span

    let addProg (slot: TypedExpr) =
        match literalStr slot with
        | Some p ->
            add (Runs p) slot.Span

            if isInterpreter p then
                add (OpaqueArg p) slot.Span
        | None ->
            // a reified dynamic head [D:dynamic-head]: the
            // prog slot carries the head value, not a literal
            let display =
                match slot.Kind with
                | TEVar n -> $"^${n}"
                | _ -> "^$(…)"

            add (RunsDyn display) slot.Span

    // a request argument's literal url, one constructor deep
    // [D:fetch-retired]: `Http.get "lit"` (and its method siblings)
    // names the url; a `with`-updated or computed request is the bare
    // fact
    let requestUrlLit (e: TypedExpr) =
        match e.Kind with
        | TEApp({ Kind = TEVar ctor }, { Kind = TEStr lit }) when httpCtorMembers.Contains ctor -> Some lit
        | _ -> None

    // a module member applied (or piped into): the fact its name carries,
    // upgraded by a literal in its path slot
    let classifyMember (qual: string) (pathArg: TypedExpr option) (span: Span) =
        match pathArg |> Option.bind literalStr with
        | Some lit when qual = "File.readSecret" ->
            add (FsRead(qual, Some lit)) span
            add (SecretLoad $"File.readSecret {lit}") span
        | Some lit when isFsRead qual -> add (FsRead(qual, Some lit)) span
        | Some lit when isFsWrite qual -> add (FsWrite(qual, Some lit)) span
        | Some lit when envOneVar.Contains qual -> add (EnvRead $"{lit} ({qual})") span
        | _ when qual = "File.readSecret" ->
            add (FsRead(qual, None)) span
            add (SecretLoad "File.readSecret") span
        | _ ->
            // non-literal application still counts as the bare fact
            if isFsRead qual then
                add (FsRead(qual, None)) span
            elif isFsWrite qual then
                add (FsWrite(qual, None)) span
            elif networkMembers.Contains qual then
                // an `Http.get "lit"`-shaped request names its url
                // and a request whose method the text decides names it too
                let sent =
                    match pathArg |> Option.bind Purity.requestMethod with
                    | Some m -> $"{qual} {m}"
                    | None -> qual

                add (Network(sent, pathArg |> Option.bind requestUrlLit)) span
            elif procMembers.Contains qual then
                add (ProcCtl qual) span
            elif qual = "Plan.apply" then
                add PlanApply span
            elif envOneVar.Contains qual then
                add (EnvRead $"a named variable ({qual})") span
            elif qual = "Env.vars" then
                add (EnvRead "the entire environment (Env.vars)") span

    // the file sink's destination [D:into-file]: the (append, path) pair
    // the desugar carries ahead of the program; a literal path names the
    // write, as `File.write` would
    let addIntoDest (dest: TypedExpr option) (span: Span) =
        match dest with
        | Some {
                   Kind = TETuple [ { Kind = TEBool append }; pathE ]
               } -> add (FsWrite((if append then ">>" else ">"), literalStr pathE)) span
        | _ -> ()

    let mutable skipChildren = false

    (match te.Kind with
     | TECmd(head, args, envO) ->
         (match head with
          | THeadLit prog ->
              add (Runs prog) te.Span

              if isInterpreter prog then
                  add (OpaqueArg prog) te.Span
          | THeadDyn(display, _) -> add (RunsDyn $"^{display}") te.Span)

         for a in args do
             match a.Ty with
             | TSecret -> add (SecretArgv(theadDisplay head)) a.Span
             | _ -> ()

         envO
         |> Option.iter (fun ov -> add (EnvWrite("env sigil", envNamesOf binds ov)) te.Span)
     | TELet(n, _, v, _) -> envNamesOf binds v |> Option.iter (fun ns -> binds[n] <- ns)
     | TEWithin(kind, _, arg, _, _) ->
         // exhaustive on the kind union [D:within-kind-union] — no
         // wildcard, so a new kind cannot silently drift past this
         // table
         (match kind with
          | WithinTmp -> add (TempWrite "within tmp (a temporary directory)") te.Span
          | WithinProc ->
              add ProcScope te.Span
              add (TempWrite "the proc scope's spill files") te.Span
          // the listener binds a port [D:http-serve]; the port literal is
          // not statically read here (a record field), so None
          | WithinServe -> add (ServeScope None) te.Span
          | WithinEnv ->
              let names = arg |> Option.bind (envNamesOf binds)
              add (EnvWrite("within env", names)) te.Span
          | WithinCd -> add (CwdChange "within cd") te.Span
          // the lock file is a write [D:within-lock]: the scope
          // creates it when missing, so omitting it would deny a
          // write that happens
          | WithinLock -> add (FsWrite("within lock", arg |> Option.bind literalStr)) te.Span
          // pure/readonly regions assert, they do not touch
          // [D:pure-stage1] [D:pure-stage2] — the capabilities inside
          // still surface through their own nodes; a plan region
          // [D:plan-apply] transforms them into Ops but the same nodes
          // report what the plan can do when applied
          | WithinPure
          | WithinReadonly
          | WithinPlan -> ())
     | TEEnvLoad(def, _) ->
         for fname, fty in def.Fields do
             add (EnvRead $"{fname} (Env.load {def.Name})") te.Span

             match fty with
             | TSecret
             | TNamed("Option", [ TSecret ]) -> add (SecretLoad $"{fname} (Env.load {def.Name})") te.Span
             | _ -> ()
     | TEArgsLoad(target, _) ->
         let defs =
             match target with
             | ArgsRecord d -> [ d ]
             | ArgsUnion(_, payloads) -> payloads |> Map.toList |> List.map snd
             | ArgsShared(outer, _, _, payloads) -> outer :: (payloads |> Map.toList |> List.map snd)

         for d in defs do
             for fname, fty in d.Fields do
                 // the operand's words are Secrets too [D:can-secret-load]
                 if loadsSecret fty then
                     add (SecretLoad $"{fname} (Args.load {d.Name})") te.Span
     // a Secret an adapter reads is a secret loaded, as a loader's is
     // [D:can-secret-load]
     | TEFrom(format, top, defs, _, _, _, shape) ->
         let fields =
             match shape with
             | Some s -> secretFieldsOf s
             | None ->
                 let tops =
                     match top with
                     | TopRec d -> [ d ]
                     | _ -> []

                 tops @ (defs |> Map.toList |> List.map snd)
                 |> List.distinctBy (fun d -> d.Name)
                 |> List.collect (fun d ->
                     d.Fields
                     |> List.filter (fun (_, t) -> loadsSecret t)
                     |> List.map (fun (f, _) -> f, d.Name))

         secretLoads $"from {format}" fields
     | TEFromYaml(_, shape, _) -> secretLoads "from yaml" (secretFieldsOf shape)
     | TEFromToml(_, shape) -> secretLoads "from toml" (secretFieldsOf shape)
     | TEFromNode(_, shape) -> secretLoads "from node" (secretFieldsOf shape)
     // a module member is a dotted TEVar (the checker's resolution) —
     // classify the reference; a following literal application upgrades
     // "some path/url" to the named one
     | TEVar qual when qual.Contains "." ->
         if qual = "File.readSecret" then
             add (FsRead(qual, None)) te.Span
             add (SecretLoad "File.readSecret") te.Span
         elif isFsRead qual then
             add (FsRead(qual, None)) te.Span
         elif isFsWrite qual then
             add (FsWrite(qual, None)) te.Span
         elif networkMembers.Contains qual then
             add (Network(qual, None)) te.Span
         elif procMembers.Contains qual then
             add (ProcCtl qual) te.Span
         elif qual = "Plan.apply" then
             add PlanApply te.Span
         elif envOneVar.Contains qual then
             add (EnvRead $"a named variable ({qual})") te.Span
         elif qual = "Env.vars" then
             add (EnvRead "the entire environment (Env.vars)") te.Span
     // the whole application at once, so the path is read from the
     // member's own slot [D:file-reader-order]; short of that slot (a
     // partial application) the fact stays bare
     | TEApp _ when memberOf te <> "" ->
         let qual = memberOf te
         let args = argsOf te
         classifyMember qual (List.tryItem (pathSlotOf qual) args) te.Span

         // the fn side is fully handled; walk only the arguments
         for a in args do
             walkExpr binds site acc a

         skipChildren <- true
     // the path piped in (`path |> File.readFrom 0B`): the pipe's left
     // side fills the member's last slot — a request's url too, in the
     // piped idiom (`Http.get u |> Http.expect`) [D:fetch-retired]
     | TEPipe(lhs, rhs) when memberOf rhs <> "" && pathSlotOf (memberOf rhs) = List.length (argsOf rhs) ->
         classifyMember (memberOf rhs) (Some lhs) te.Span
         walkExpr binds site acc lhs

         for a in argsOf rhs do
             walkExpr binds site acc a

         skipChildren <- true
     // the bare builtins that touch the directory [D:purity-ambient]:
     // `cd` moves the process, `ls` reads where it stands
     | TEVar "cd" -> add (CwdChange "cd") te.Span
     | TEVar "ls" -> add (FsRead("ls", Some "(the working directory)")) te.Span
     // named is enough, as it is for `cd` and `ls` [D:can-report]: `exit`
     // or `fail` handed on as a value ends the script where it is applied
     | TEVar "exit" -> add (Terminates "exit") te.Span
     | TEVar "fail" -> add (Terminates "fail") te.Span
     | TEApp _ ->
         // the reifier desugar [D:exit-reifiers]: the program rides as
         // a literal argument to the internal |complete family — the
         // third spawn shape, still statically visible
         match headOf te with
         // only a command reifier is a spawn here [D:desugar-namespace]:
         // a library desugar (|seqIter from `for`, |seqRange from a
         // range) targets a plain member and adds no capability (a
         // `for` loop must not report a phantom dynamic head)
         // a reified chain [D:chain-reifiers]: every stage tuple
         // (prog, argv, env) is its own spawn — the same facts a single
         // command reports (orFail's msg rides ahead of the stage list)
         | TEVar h when h.StartsWith "|chain" ->
             if h = "|chainIntoed" then
                 addIntoDest (argsOf te |> List.tryItem 0) te.Span

             match
                 argsOf te
                 |> List.tryItem (if h = "|chainOrFailed" || h = "|chainIntoed" then 1 else 0)
             with
             | Some { Kind = TEList stages } ->
                 // each stage at its program's own span — the tuple spans
                 // the whole chain
                 for st in stages do
                     match st.Kind with
                     | TETuple [ prog; argv; envE ] ->
                         addProg prog

                         match argv.Kind with
                         | TEList items ->
                             for a in items do
                                 if a.Ty = TSecret then
                                     add (SecretArgv(defaultArg (literalStr prog) "a dynamic head")) a.Span
                         | _ -> ()

                         match envE.Kind with
                         | TEList [] -> ()
                         | _ -> add (EnvWrite("env prefix", envNamesOf binds envE)) prog.Span
                     | _ -> ()
             | _ -> ()
         | TEVar h when Weir.Effects.isCommandReifier h ->
             // find the program's position in the desugar, then check
             // literalness: base twins take (prog, args); orFail's msg
             // comes first; the Env twins lead with the overlay;
             // orFailedEnv has both. Filtering to literal strings
             // first would mis-slot whenever the msg is interpolated,
             // reporting the message as a command
             let progSlot =
                 if h.StartsWith "|orFailedEnv" || h.StartsWith "|intoedEnv" then
                     2
                 elif h.StartsWith "|orFailed" || h.StartsWith "|intoed" then
                     1
                 elif h.EndsWith "Env" then
                     1
                 else
                     0

             // the program slot carries the command's own span;
             // the application's starts at the reifier marker
             argsOf te |> List.tryItem progSlot |> Option.iter addProg

             if h.StartsWith "|intoed" then
                 addIntoDest (argsOf te |> List.tryItem (progSlot - 1)) te.Span

             // an Env twin leads its program with the overlay — the same
             // fact the plain command's sigil or prefix reports
             if h.EndsWith "Env" then
                 match argsOf te |> List.tryItem (progSlot - 1) with
                 | Some ov ->
                     let via =
                         match ov.Kind with
                         | TEList _ -> "env prefix"
                         | _ -> "env sigil"

                     add (EnvWrite(via, envNamesOf binds ov)) te.Span
                 | None -> ()

             // the argv follows the program [D:can-secret-reifier]: a Secret
             // there reaches ps as it does for the plain statement
             match argsOf te |> List.tryItem (progSlot + 1) with
             | Some { Kind = TEList items } ->
                 let prog =
                     argsOf te
                     |> List.tryItem progSlot
                     |> Option.bind literalStr
                     |> Option.defaultValue "a dynamic head"

                 for a in items do
                     if a.Ty = TSecret then
                         add (SecretArgv prog) a.Span
             | _ -> ()
         | _ -> ()
     | _ -> ())

    if not skipChildren then
        childExprs te |> List.iter (walkExpr binds site acc)

/// walk a checked file: the script's (line, statement) pairs plus
/// every imported module's, recursing through the import graph — each
/// module once, however many imports reach it
let rec private walkStmts
    (seen: System.Collections.Generic.HashSet<string>)
    (file: string)
    (acc: ResizeArray<Cap>)
    (pairs: (LogicalLine * CheckedStmt) list)
    : unit =
    let binds = System.Collections.Generic.Dictionary<string, string list>()

    for ll, stmt in pairs do
        let site (span: Span) =
            let line, col = translate ll span.Start.Col
            { File = file; Line = line; Col = col }

        match stmt with
        | CLet(n, te) ->
            envNamesOf binds te |> Option.iter (fun ns -> binds[n] <- ns)
            walkExpr binds site acc te
        | CLetPat(_, te)
        | CExpr te
        | CCmd te -> walkExpr binds site acc te
        | CType _
        | CNoop -> ()
        | CImport lm ->
            if seen.Add lm.AbsPath then
                walkStmts seen lm.AbsPath acc lm.Body

let private dedupe (caps: Cap list) : Cap list = caps |> List.distinct

let collect (file: string) (pairs: (LogicalLine * CheckedStmt) list) : Cap list =
    let acc = ResizeArray()
    walkStmts (System.Collections.Generic.HashSet<string>()) file acc pairs
    dedupe (List.ofSeq acc)

/// what an init file's directives do at load [D:can-init-directives]:
/// an alias names the program its name will run, and #session sets the
/// working directory and the environment before the first prompt
let initCaps (file: string) (lines: string list) : Cap list =
    if not (isInitMarked lines) then
        []
    else
        let ic = checkInit assumeResolver file lines
        let binds = System.Collections.Generic.Dictionary<string, string list>()

        [
            for line, _, alias in ic.Aliases do
                let site = { File = file; Line = line; Col = 1 }

                if alias.Exe = "cd" then
                    yield {
                        Fact = CwdChange "#alias"
                        Site = site
                    }
                else
                    yield { Fact = Runs alias.Exe; Site = site }

                    if isInterpreter alias.Exe then
                        yield {
                            Fact = OpaqueArg alias.Exe
                            Site = site
                        }
            for ll, name, te in ic.Settings do
                let site = { File = file; Line = ll.Head; Col = 5 }

                match name with
                | "cwd" ->
                    yield {
                        Fact = CwdChange "#session cwd"
                        Site = site
                    }
                | "env" ->
                    yield {
                        Fact = EnvWrite("#session env", envNamesOf binds te)
                        Site = site
                    }
                | _ -> ()
        ]

// ---- rendering -------------------------------------------------------------

let private siteStr (s: Site) = $"{s.File}:{s.Line}:{s.Col}"

let private factLine (c: Cap) : string * string =
    // (section, message) — the site renders separately so identical
    // messages can group [D:can-report]
    match c.Fact with
    | Runs p -> "runs", p
    | RunsDyn d -> "runs", $"{d} (not statically known — a dynamic head resolves at run)"
    | OpaqueArg i -> "opaque", $"{i} takes a program as its argument — not analyzed"
    | FsRead(m, Some p) -> "reads", $"{m} {p}"
    | FsRead(m, None) -> "reads", $"{m} (path not statically known)"
    | FsWrite(m, Some p) -> "writes", $"{m} {p}"
    | FsWrite(m, None) -> "writes", $"{m} (path not statically known)"
    | TempWrite w -> "writes", w
    | CwdChange via -> "filesystem", $"changes the working directory ({via})"
    | Network(m, Some u) -> "network", $"{m} {u}"
    | Network(m, None) -> "network", $"{m} (url not statically known)"
    | EnvRead w -> "environment", $"reads {w}"
    | EnvWrite(via, Some ns) -> "environment", $"""sets {ns |> String.concat ", "} for children ({via})"""
    | EnvWrite(via, None) -> "environment", $"sets variables for children ({via}; names not statically known)"
    | SecretLoad w -> "secrets", $"loads {w}"
    | SecretArgv p -> "secrets", $"a Secret reaches the argv of {p} (visible in ps — weir does not hide argv)"
    | ProcScope -> "processes", "a scoped background process (within proc)"
    | ServeScope(Some p) -> "network", $"an HTTP listener on port {p} (within serve)"
    | ServeScope None -> "network", "an HTTP listener (within serve)"
    | ProcCtl m -> "processes", m
    | PlanApply ->
        "writes", "Plan.apply runs a plan's writes, deletes and requests (which ones is not statically known)"
    | Terminates via -> "terminates", via

let private sectionOrder = [
    "runs"
    "opaque"
    "reads"
    "writes"
    "filesystem"
    "network"
    "environment"
    "secrets"
    "processes"
    "terminates"
]

// the ambient/mutation class of a capability [D:pure-stage2]: the same
// partition the `readonly` ceiling and plan/apply use, applied to the
// report so "what does this script change?" is answerable — not just
// "what can it touch?". Ambient reads the world (reproducible),
// Mutation changes it. A network fact carries its member; Http.send's
// per-method split is not statically known here (the request value is
// dynamic), so send lands under mutations conservatively — fetch and
// query read.
let private factClass (f: Fact) : Weir.Effects.EffectClass =
    match f with
    | FsRead _
    | EnvRead _
    | SecretLoad _ -> Weir.Effects.Ambient // loading a secret reads a channel
    | Network(m, _) ->
        // a send that names its method is classed by it, as `readonly`
        // classes it [D:http-safe-verbs]; one that does not is a mutation
        match m.Split ' ' with
        | [| _; verb |] -> Weir.Effects.httpMethodClass verb
        | _ ->
            match Weir.Effects.effectClass m with
            | Some c -> c
            | None -> Weir.Effects.Mutation
    // everything else changes the world: commands, writes, cwd, env
    // overlays for children, scoped procs, proc control, termination,
    // an argv-visible secret (rides a spawn), an opaque interpreter arg
    | Runs _
    | RunsDyn _
    | OpaqueArg _
    | FsWrite _
    | TempWrite _
    | CwdChange _
    | EnvWrite _
    | SecretArgv _
    | ProcScope
    | ServeScope _
    | ProcCtl _
    | PlanApply
    | Terminates _ -> Weir.Effects.Mutation

let opaqueCount (caps: Cap list) : int =
    caps
    |> List.sumBy (fun c ->
        match c.Fact with
        | OpaqueArg _
        // a dynamic head is an unresolved external — counted for --strict
        | RunsDyn _
        | PlanApply -> 1
        | _ -> 0)

let renderHuman (script: string) (caps: Cap list) : string =
    let sb = System.Text.StringBuilder()

    sb.AppendLine $"{Weir.Types.quoteData script} can (capability, not behaviour — an untaken branch still counts):"
    |> ignore

    let opaque = opaqueCount caps

    if opaque > 0 then
        sb.AppendLine
            $"  ⚠ this report is incomplete: {opaque} opaque site(s) — an interpreter's argument, a dynamic head or an applied plan cannot be analyzed statically"
        |> ignore

    // opacity marks its runs line inline (the header carries the
    // count; a separate section would repeat it) — the opaque section
    // itself renders only in --json [D:can-report]
    let opaqueSites =
        caps
        |> List.choose (fun c ->
            match c.Fact with
            | OpaqueArg i -> Some(i, c.Site)
            | _ -> None)
        |> Set.ofList

    // each entry carries its class (ambient read vs mutation)
    // alongside its section+message+site, so the report groups by
    // class first [D:pure-stage2] — "what does this script change?"
    // is answerable
    // a line quotes the script's literals (a path, a url, a program
    // name) — data, rendered visibly so it cannot forge a report line
    // [D:error-data-escape]
    let entries =
        caps
        |> List.choose (fun c ->
            match c.Fact with
            | OpaqueArg _ -> None
            | Runs p when opaqueSites.Contains(p, c.Site) -> Some(factClass c.Fact, ("runs", $"{p} (opaque)"), c.Site)
            | _ -> Some(factClass c.Fact, factLine c, c.Site))
        |> List.map (fun (cls, (kind, text), site) ->
            cls,
            (kind, Weir.Types.quoteData text),
            {
                site with
                    File = Weir.Types.quoteData site.File
            })

    // identical messages group with a count, sites kept — repeated
    // runs of the same program carry one line of information
    // [D:can-report]. Distinct sites stay visible, so a genuine
    // same-line pair reads as one.
    let grouped =
        entries
        |> List.groupBy (fun (cls, sm, _) -> cls, sm)
        |> List.map (fun ((cls, (section, msg)), hits) -> cls, section, msg, hits |> List.map (fun (_, _, s) -> s))

    // the two class buckets [D:pure-stage2], ambient reads first (they
    // inform, they do not change), then mutations (what the script does
    // to the world) — each bucket keeps the section order within it
    let renderBucket (cls: Weir.Effects.EffectClass) (heading: string) =
        let inClass = grouped |> List.filter (fun (c, _, _, _) -> c = cls)

        if not inClass.IsEmpty then
            sb.AppendLine $"  {heading}:" |> ignore

            for section in sectionOrder do
                let lines = inClass |> List.filter (fun (_, sec, _, _) -> sec = section)

                if not lines.IsEmpty then
                    sb.AppendLine $"    {section}:" |> ignore

                    for _, _, msg, sites in lines do
                        // the path once per file, then line:col — the first
                        // site stays a full path:line:col (clickable)
                        // [D:can-report]
                        let siteList =
                            sites
                            |> List.groupBy (fun s -> s.File)
                            |> List.map (fun (file, ss) ->
                                match ss with
                                | first :: rest ->
                                    (siteStr first :: (rest |> List.map (fun s -> $"{s.Line}:{s.Col}")))
                                    |> String.concat ", "
                                | [] -> file)
                            |> String.concat " · "

                        let line =
                            if List.length sites > 1 then
                                $"{msg} × {List.length sites}  {siteList}"
                            else
                                $"{msg}  {siteList}"

                        sb.AppendLine $"      {line}" |> ignore

    renderBucket Weir.Effects.Ambient "ambient reads (inform, change nothing)"
    renderBucket Weir.Effects.Mutation "mutations"

    if caps.IsEmpty then
        sb.AppendLine "  nothing — no commands, no filesystem, no network, no environment"
        |> ignore

    sb.ToString().TrimEnd()

let renderJson (script: string) (warnings: (System.Text.Json.Utf8JsonWriter -> unit) list) (caps: Cap list) : string =
    // the CLI's encoder [D:json-raw-user]
    let opts = rawJsonWriterOptions.Value
    use ms = new System.IO.MemoryStream()
    use w = new System.Text.Json.Utf8JsonWriter(ms, opts)

    let writeSite (s: Site) =
        Json.jfields {
            "file", s.File
            "line", s.Line
            "col", s.Col
        }

    (Json.jobj {
        "script", script
        "ok", true
        "diagnostics", warnings
        "model", "capability, not behaviour"
        "opaqueSites", opaqueCount caps

        "capabilities",
        [
            for c in caps ->
                Json.jobj {
                    let kind, detail =
                        match c.Fact with
                        | Runs p -> "runs", p
                        | RunsDyn d -> "runs-dynamic", d
                        | OpaqueArg i -> "opaque", i
                        | FsRead(m, p) -> "read", m + (p |> Option.map (fun x -> " " + x) |> Option.defaultValue "")
                        | FsWrite(m, p) -> "write", m + (p |> Option.map (fun x -> " " + x) |> Option.defaultValue "")
                        | TempWrite t -> "write", t
                        | CwdChange via -> "cwd", via
                        | Network(m, u) -> "network", m + (u |> Option.map (fun x -> " " + x) |> Option.defaultValue "")
                        | EnvRead x -> "env-read", x
                        | EnvWrite(v, ns) ->
                            "env-write",
                            v
                            + (ns
                               |> Option.map (fun xs -> ": " + String.concat ", " xs)
                               |> Option.defaultValue "")
                        | SecretLoad x -> "secret-load", x
                        | SecretArgv p -> "secret-argv", p
                        | ProcScope -> "proc-scope", "within proc"
                        | ServeScope(Some p) -> "serve-scope", $"within serve (port {p})"
                        | ServeScope None -> "serve-scope", "within serve"
                        | ProcCtl m -> "proc-ctl", m
                        | PlanApply -> "plan-apply", "Plan.apply"
                        | Terminates v -> "terminates", v

                    "kind", kind
                    "detail", detail
                    // an entry the report cannot see into: these, and only
                    // these, are what `opaqueSites` counts and --strict refuses
                    "opaque", opaqueCount [ c ] > 0
                    // the ambient/mutation class [D:pure-stage2] — machines get the
                    // partition too, so "what changes?" is a filter, not a heuristic
                    "class",
                    (match factClass c.Fact with
                     | Weir.Effects.Ambient -> "ambient"
                     | Weir.Effects.Mutation -> "mutation")

                    yield! writeSite c.Site
                }
        ]
    })
        w

    w.Flush()
    System.Text.Encoding.UTF8.GetString(ms.ToArray())


// ---- the command entry -----------------------------------------------------

/// analyzeLines' product adapted to the walker's pair shape
let ofChecked (pairs: (LogicalLine * CheckedStatement) list) : (LogicalLine * CheckedStmt) list =
    pairs
    |> List.choose (fun (ll, cs) ->
        match cs.Kind with
        | KLet(n, _, te) -> Some(ll, CLet(n, te))
        | KLetPat(p, _, te) -> Some(ll, CLetPat(p, te))
        | KExpr te -> Some(ll, CExpr te)
        | KCmd te -> Some(ll, CCmd te)
        | KImport lm -> Some(ll, CImport lm)
        | KType(d, v) -> Some(ll, CType(d, v))
        | KModule _ -> None)

/// `weir check --can` — implies the check (decision 4): reporting on a
/// script that does not typecheck would report on something that cannot
/// run, so errors print (the same rendering `check` uses) and suppress
/// the report. `--strict` exits 1 on any opaque site — CI's "treat
/// unanalysable as failure" as a flag, not a default.
let run (json: bool) (strict: bool) (path: string) : int =
    match readNamedScript path with
    | path, Error msg ->
        eprintfn $"weir: {msg}"

        if json then
            System.Console.WriteLine(
                diagnosticsObject path [ unreadDiag path msg ]
                |> Eval.sanitizeJsonIfTty System.Console.IsOutputRedirected
            )

        2
    | path, Ok rawLines ->
        let diags, pairs, _, _, _ = analyzeLines path rawLines

        if diags |> List.exists (fun d -> d.Severity = "error") then
            // one shape whatever the outcome: a script that does not check
            // is the same object with `ok` false and its diagnostics
            if json then
                System.Console.WriteLine(
                    diagnosticsObject path diags
                    |> Eval.sanitizeJsonIfTty System.Console.IsOutputRedirected
                )
            else
                printDiags json (not (List.isEmpty pairs)) (Some(path, Array.ofList rawLines)) diags

            1
        else
            let caps = collect path (ofChecked pairs) @ initCaps path rawLines

            // tty sink only; redirected stays byte-faithful [D:tty-bidi-sanitize]
            // — the human report is the audit a person reads, so a path or
            // argv from the script must display as its bytes
            let report =
                if json then
                    renderJson path [ for d in diags -> fun w -> writeDiag w d ] caps
                else
                    renderHuman path caps

            System.Console.WriteLine(
                report
                |> (if json then Eval.sanitizeJsonIfTty else Eval.sanitizeIfTty) System.Console.IsOutputRedirected
            )

            if strict && opaqueCount caps > 0 then 1 else 0

// ---- purity [D:pure] ------------------------------------------------------
// The classifier lives in Purity.fs (between Builtins and Script, so
// the enforcement stage can reach it [D:pure-stage1]); only the
// Script-shaped fold stays here — pureTopBindings reads
// CheckedStatement, a Script type Purity.fs cannot see.

/// per-binding purity over a checked script, in declaration order (no
/// `let rec` exists, so a single forward pass is total)
let pureTopBindings (stmts: (Assemble.LogicalLine * Statements.CheckedStatement) list) : Map<string, bool> =
    stmts
    |> List.fold
        (fun (env: Map<string, bool>) (_, st) ->
            match st.Kind with
            | Statements.KLet(n, _, te) ->
                Map.add n (Purity.withTypes st.Env.Types (fun () -> Purity.isPureExpr env te)) env
            | _ -> env)
        Map.empty
