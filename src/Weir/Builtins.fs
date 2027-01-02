module Weir.Builtins

open System.Diagnostics
open System.IO
open System.Threading.Tasks
open Weir.Types
open Weir.Eval

let fileRow: RecordDef =
    // the stated surface [D:ls-truth]: what FileSystemInfo offers and
    // which parts are included live in the decision row; symlink is
    // excluded (Windows semantics unverifiable off-matrix)
    {
        Name = "FileRow"
        Params = []
        Fields =
            // declaration order is display order [D:record-order] — name
            // leads (the ls-rider's ask), path trails (the widest column
            // reads best at the edge)
            [
                "name", TStr
                // kind, not isDirectory [D:filerow]: a fact, not an answer —
                // and it extends (Symlink needed no new column). `type` is a
                // keyword; `kind` is the fallback the plan named
                "kind", TNamed("FileKind", [])
                // the one fact no File.* query can answer [D:filerow]
                "target", TNamed("Option", [ TStr ])
                "size", TSize
                // the file's own fact [D:instant] — unlike age (derived,
                // snapshotted per pull, stale after binding)
                "modified", TInstant
                "hidden", TBool
                "path", TStr
            ]
        Attrs = Map.empty
        OrdKey = []
        Docs = Map.empty
    }

// the row's kind axis [D:filerow]: module names are load-bearing
// (`File`/`Dir` as cases would turn Dir.create into field access on a
// union), so the cases are Regular (POSIX's own term), Directory,
// Symlink
let fileKind: UnionDef = {
    Name = "FileKind"
    Params = []
    Cases = [ "Regular", None; "Directory", None; "Symlink", None ]
    Tag = None
    CaseWires = Map.empty
    OtherCase = None
    Validated = None
    OrdKey = []
    Docs = Map.empty
}

/// the log levels as a type [D:log-set-level], declared from the most
/// detail to none
let logLevelDef: UnionDef = {
    Name = "LogLevel"
    Params = []
    Cases = [ "Trace", None; "Debug", None; "Info", None; "Warn", None; "Off", None ]
    Tag = None
    CaseWires = Map.empty
    OtherCase = None
    Validated = None
    OrdKey = []
    Docs = Map.empty
}

let seqFileRow = TSeq(TNamed(fileRow.Name, []))

/// fields by name, in declaration order: a missing, extra, misnamed or
/// transposed field throws here at the construction site [D:record-keys]
let recordOf (def: RecordDef) (fields: (string * Value) list) : Value =
    if List.map fst fields <> List.map fst def.Fields then
        let given = fields |> List.map fst |> String.concat ", "
        let declared = def.Fields |> List.map fst |> String.concat ", "
        unreachable $"builtin record {def.Name}: fields {given} for the declared {declared}"

    VRecord(def.Name, fields)

let file (name: string) (bytes: int64) (hidden: bool) : Value =
    // the fixture-friendly constructor: test rows are plain files at
    // the cwd, modified at the epoch — real rows come from lsRow below
    // (readOnly retired with the row's reshape [D:filerow]; hidden is
    // the fixture's filterable bool now)
    recordOf fileRow [
        "name", VStr name
        "kind", VUnion("Regular", None)
        "target", VUnion("None", None)
        "size", VSize bytes
        "modified", VInstant 0L
        "hidden", VBool hidden
        "path", VStr name
    ]

let private lsRow (info: FileSystemInfo) : Value =
    let isDir = info.Attributes.HasFlag FileAttributes.Directory

    let bytes =
        // a directory's "size" is meaningless on every platform — 0
        // plus the kind flag is honest [D:ls-truth]
        match info with
        | :? FileInfo as f when not isDir -> f.Length
        | _ -> 0L

    let hidden =
        // one meaning across platforms: the dot-name (POSIX's whole
        // convention) or the attribute (Windows's real bit)
        info.Name.StartsWith "." || info.Attributes.HasFlag FileAttributes.Hidden

    let kind =
        // LinkTarget is the honest symlink probe (net6+): non-null even
        // when the target dangles; the reparse-point attribute alone
        // also matches junctions, which is what we want on Windows
        if not (isNull info.LinkTarget) then "Symlink"
        elif isDir then "Directory"
        else "Regular"

    recordOf fileRow [
        "name", VStr info.Name
        "kind", VUnion(kind, None)
        "target",
        (match info.LinkTarget with
         | null -> VUnion("None", None)
         | t -> VUnion("Some", Some(VStr t)))
        "size", VSize bytes
        "modified",
        VInstant(System.DateTimeOffset(info.LastWriteTimeUtc, System.TimeSpan.Zero).ToUnixTimeMilliseconds())
        "hidden", VBool hidden
        "path", VStr info.FullName
    ]

let private lsEnumerate (cwd: string) : seq<Value> =
    PlanMode.checkTree "ls" cwd
    // the whole directory — files and subdirectories (GetFiles
    // silently halved the listing for a month) [D:ls-truth]
    let infos =
        try
            DirectoryInfo(cwd).GetFileSystemInfos()
        with
        | :? System.UnauthorizedAccessException -> failwith $"ls: permission denied: {quoteData cwd}"
        | :? System.IO.DirectoryNotFoundException ->
            failwith $"ls: the working directory no longer exists: {quoteData cwd}"
        | :? System.IO.IOException as e -> failwith $"ls: cannot access {quoteData cwd} — {quoteData e.Message}"

    // sorted by name, by code point [D:ls-sort]
    // [D:str-order-code-points]: the third discovery surface joins
    // Dir.list/Path.glob's rule — case-sensitive, uppercase first,
    // never the locale; coreutils ls inherits LC_COLLATE, weir does not
    infos
    |> Array.sortWith (fun a b -> CodePoints.compare a.Name b.Name)
    |> Seq.map lsRow

// cwd bound at construction — the `within cd` capture Eval's rebinder uses
// [D:ambient-capture-within]; the directory read stays lazy inside the delay
let private lsForCwd (cwd: string) : Value =
    VSeq(Seq.delay (fun () -> lsEnumerate cwd))

// reads the cwd at force time — what `ls` is outside any `within cd`
// [D:ambient-capture-within]
let private realLs: Value = VSeq(Seq.delay (fun () -> lsEnumerate (Session.Cwd())))

// deep lazy chains walk iteratively [D:seq-depth-iterative], the
// [D:eq-depth] rule for seqs: a fold nesting a lazy combinator 100k deep
// nested one enumerator per level, and the first pull recursed through
// every level. A chain is a tree of appends and per-element stages over
// opaque leaves; its enumerator walks the tree on a heap stack, carrying
// the stages still to apply as a list (innermost first). A stage is
// built fresh per enumeration (its state spans every leaf under it); a
// Close marker below its subtree runs its finish, and a stage that stops
// abandons its subtree down to that marker. A Splice (collect/concat)
// parks the running leaf and walks the spliced seq through the outer
// stages only. Lazy and re-enumerable like the F# combinators it
// replaces; parked and active leaves are disposed on early exit.
type private Step =
    | Skip
    | Emit of Value
    | EmitStop of Value
    | Stop
    | Splice of seq<Value>

type private Stage = {
    Step: Value -> Step
    StepAsync: Flow -> Value -> Task<Step>
    Prefix: Value list
    Finish: unit -> Value list
}

let private stage (step: Value -> Step) : Stage = {
    Step = step
    StepAsync = Unchecked.defaultof<_>
    Prefix = []
    Finish = fun () -> []
}

type private Chain =
    | Leaf of seq<Value>
    | Append of Chain * Chain
    | Staged of (unit -> Stage) * Chain

type private Work =
    | Node of Chain * Stage list
    | Resume of System.Collections.Generic.IEnumerator<Value> * Stage list
    | Close of Stage * Stage list

// One driver for both evaluators [D:async-seq]: `advance` is the loop, and
// it never waits — on a flow it returns a parked state for `Resume` to
// await; MoveNext is the same loop with waits taken in place
type private ChainEnumerator(root: Chain) =
    let pending = System.Collections.Generic.Stack<Work>()
    let mutable leaf: System.Collections.Generic.IEnumerator<Value> = null
    let mutable leafPull: ISuspPull = null
    let mutable fns: Stage list = []
    let mutable current = VUnit
    // the suspendable drive [D:async-seq]: `susp` while a flow drives it;
    // a pull or a stage that must wait parks its state here and the
    // advance returns -1 (the leaf) or -2 (the stage) for the driver to
    // await, then resume
    let mutable susp = false
    let mutable leafReady = false
    let mutable leafMore = false
    let mutable parkedStage = Unchecked.defaultof<Stage>
    let mutable parkedValue = VUnit
    let mutable parkedRest: Stage list = []
    let mutable parkedStop: Stage option = None
    let mutable waiting = 0
    do pending.Push(Node(root, []))

    let dropLeaf () =
        if not (isNull leaf) then
            leaf.Dispose()
            leaf <- null
            leafPull <- null

    let takeLeaf (e: System.Collections.Generic.IEnumerator<Value>) =
        leaf <- e

        leafPull <-
            (match e with
             | :? ISuspPull as sp -> sp
             | _ -> null)

    // abandon a stopped stage's subtree: everything above its Close marker
    let abandon (st: Stage) =
        dropLeaf ()
        let mutable found = false

        while not found do
            match pending.Pop() with
            | Close(s, _) when obj.ReferenceEquals(s, st) -> found <- true
            | Resume(e, _) -> e.Dispose()
            | _ -> ()

    // one element through its stages: 1 = it is `current`, 2 = it was
    // consumed, -2 = a stage's call must be awaited (parked). `taken` is
    // the parked stage's answer on resume
    let stages (v0: Value) (rest0: Stage list) (stop0: Stage option) (taken: Step voption) : int =
        let mutable v = v0
        let mutable rest = rest0
        let mutable dropped = false
        let mutable stopAt = stop0
        let mutable splice = None
        let mutable parked = false
        let mutable first = taken

        while not dropped && not parked && (first.IsSome || not rest.IsEmpty) do
            let mutable st = parkedStage
            let mutable step = Skip

            if first.IsSome then
                step <- first.Value
                first <- ValueNone
            else
                st <- rest.Head
                rest <- rest.Tail

                if susp && not (obj.ReferenceEquals(st.StepAsync, null)) then
                    parkedStage <- st
                    parkedValue <- v
                    parkedRest <- rest
                    parkedStop <- stopAt
                    parked <- true
                else
                    step <- st.Step v

            if not parked then
                match step with
                | Skip -> dropped <- true
                | Emit w -> v <- w
                | EmitStop w ->
                    v <- w
                    stopAt <- Some st
                | Stop ->
                    stopAt <- Some st
                    dropped <- true
                | Splice s ->
                    splice <- Some(s, rest)
                    dropped <- true

        if parked then
            -2
        else
            // the outermost stop covers any inner one
            match stopAt with
            | Some st -> abandon st
            | None -> ()

            match splice with
            | Some(s, outer) ->
                if not (isNull leaf) then
                    pending.Push(Resume(leaf, fns))
                    leaf <- null
                    leafPull <- null

                let inner =
                    match s with
                    | :? ChainSeq as c -> c.Root
                    | s -> Leaf s

                pending.Push(Node(inner, outer))
            | None -> ()

            if dropped then
                2
            else
                current <- v
                1

    // 1 = an element is `current`, 0 = the end, -1 = the leaf's pull must
    // be awaited, -2 = a stage's call must be awaited
    let advance () : int =
        let mutable r = 2

        while r = 2 do
            if not (isNull leaf) then
                let mutable more = false

                if leafReady then
                    leafReady <- false
                    more <- leafMore
                elif susp && not (isNull leafPull) then
                    if leafPull.TryNext() then more <- true else r <- -1
                else
                    more <- leaf.MoveNext()

                if r <> -1 then
                    if more then
                        r <- stages leaf.Current fns None ValueNone
                    else
                        dropLeaf ()
            elif pending.Count = 0 then
                r <- 0
            else
                match pending.Pop() with
                | Node(Leaf s, fs) ->
                    takeLeaf (s.GetEnumerator())
                    fns <- fs
                | Node(Append(l, r), fs) ->
                    pending.Push(Node(r, fs))
                    pending.Push(Node(l, fs))
                | Node(Staged(mk, inner), fs) ->
                    let st = mk ()
                    pending.Push(Close(st, fs))
                    pending.Push(Node(inner, st :: fs))

                    if not st.Prefix.IsEmpty then
                        pending.Push(Node(Leaf st.Prefix, fs))
                | Resume(e, fs) ->
                    takeLeaf e
                    fns <- fs
                | Close(st, fs) ->
                    match st.Finish() with
                    | [] -> ()
                    | tail -> pending.Push(Node(Leaf tail, fs))

        r

    member _.Current = current

    /// advance for a flow without waiting: 1 or 0 as `advance`, negative
    /// when `Resume` must finish the step
    member _.TryAdvance() : int =
        susp <- true
        advance ()

    /// finish a step `TryAdvance` left waiting at `state`
    member _.Resume(flow: Flow, state: int) : Task<bool> =
        Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
            let mutable r = state

            while r < 0 || r = 2 do
                if r = -1 then
                    let m = awaitLeaf (leafPull.NextAsync flow)
                    leafMore <- m
                    leafReady <- true
                    susp <- true
                    r <- advance ()
                elif r = -2 then
                    let step = awaitFrame flow (parkedStage.StepAsync flow parkedValue)
                    susp <- true
                    r <- stages parkedValue parkedRest parkedStop (ValueSome step)
                else
                    susp <- true
                    r <- advance ()

            r = 1
        )

    // a puller that knows only the seq — the serve stream loop
    // [D:serve-stream-suspends] — drives the same two steps
    interface ISuspPull with
        member this.TryNext() : bool =
            waiting <- this.TryAdvance()
            waiting = 1

        member this.NextAsync(flow: Flow) : Task<bool> =
            if waiting >= 0 then
                Task.FromResult((waiting = 1))
            else
                this.Resume(flow, waiting)

    interface System.Collections.Generic.IEnumerator<Value> with
        member _.Current = current

    interface System.Collections.IEnumerator with
        member _.Current = box current

        member _.MoveNext() =
            susp <- false
            advance () = 1

        member _.Reset() = raise (System.NotSupportedException())

    interface System.IDisposable with
        member _.Dispose() =
            dropLeaf ()

            while pending.Count > 0 do
                match pending.Pop() with
                | Resume(e, _) -> e.Dispose()
                | _ -> ()

and private ChainSeq(root: Chain, susp: bool) =
    member _.Root = root
    member _.Susp = susp

    interface System.Collections.Generic.IEnumerable<Value> with
        member _.GetEnumerator() = new ChainEnumerator(root)

    interface System.Collections.IEnumerable with
        member _.GetEnumerator() = new ChainEnumerator(root)

let rec private chainOf (s: seq<Value>) : Chain =
    match s with
    | :? ChainSeq as c -> c.Root
    // a list that is not stored is its parts [D:list-type]: an append
    // of appends stays one chain, never a tower of enumerators
    | :? ListView as v -> chainOf v.Items
    | s -> Leaf s

let rec private seqSusp (s: seq<Value>) : bool =
    match s with
    | :? ChainSeq as c -> c.Susp
    | :? ISuspSeq -> true
    | :? ListView as v -> seqSusp v.Items
    | _ -> false

// a flow's pull: no await while elements are at hand
let inline private pullNext (flow: Flow) (e: ChainEnumerator) : bool =
    let r = e.TryAdvance()

    if r >= 0 then
        r = 1
    else
        awaitFrame flow (e.Resume(flow, r))

let private drainSuspended (flow: Flow) (items: seq<Value>) : Task<Value[]> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)
        let all = ResizeArray<Value>()

        try
            while pullNext flow e do
                all.Add e.Current
        finally
            (e :> System.IDisposable).Dispose()

        all.ToArray()
    )

// a seq that reads its source whole on the first pull (a sort, a
// grouping): a flow drains a suspendable source without holding a thread
// [D:async-seq]
type private DrainedEnum(items: seq<Value>, finish: seq<Value> -> seq<Value>) =
    let mutable inner: System.Collections.Generic.IEnumerator<Value> = null

    interface ISuspPull with
        member _.TryNext() : bool = not (isNull inner) && inner.MoveNext()

        member _.NextAsync(flow: Flow) : Task<bool> =
            Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
                if isNull inner then
                    let all = awaitFrame flow (drainSuspended flow items)
                    inner <- (finish (all :> seq<Value>)).GetEnumerator()

                inner.MoveNext()
            )

    interface System.Collections.Generic.IEnumerator<Value> with
        member _.Current = inner.Current

    interface System.Collections.IEnumerator with
        member _.Current = box inner.Current

        member _.MoveNext() =
            if isNull inner then
                inner <- (finish items).GetEnumerator()

            inner.MoveNext()

        member _.Reset() = raise (System.NotSupportedException())

    interface System.IDisposable with
        member _.Dispose() =
            if not (isNull inner) then
                inner.Dispose()

type private DrainedSeq(items: seq<Value>, finish: seq<Value> -> seq<Value>) =
    interface ISuspSeq

    interface System.Collections.Generic.IEnumerable<Value> with
        member _.GetEnumerator() : System.Collections.Generic.IEnumerator<Value> = new DrainedEnum(items, finish)

    interface System.Collections.IEnumerable with
        member _.GetEnumerator() : System.Collections.IEnumerator = new DrainedEnum(items, finish)

let private delayedSeq (items: seq<Value>) (finish: seq<Value> -> seq<Value>) : seq<Value> =
    if seqSusp items then
        DrainedSeq(items, finish) :> seq<Value>
    else
        Seq.delay (fun () -> finish items)

let private stagedWith (susp: bool) (items: seq<Value>) (mk: unit -> Stage) : Value =
    VSeq(ChainSeq(Staged(mk, chainOf items), susp || seqSusp items))

let private staged (items: seq<Value>) (mk: unit -> Stage) : Value = stagedWith false items mk

let private stageSuspending (step: Value -> Step) (stepAsync: Flow -> Value -> Task<Step>) : Stage = {
    Step = step
    StepAsync = stepAsync
    Prefix = []
    Finish = fun () -> []
}

// a stage that calls weir code which may wait [D:async-seq]: the call is
// awaited on a flow, and `k` decides the step from its answer either way
let private callStep (fnOf: unit -> Value) (k: Value -> Value -> Step) (flow: Flow) (x: Value) : Task<Step> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let r = awaitFrame flow (applyAsync flow (fnOf ()) x)
        k x r
    )

let private stageCalling (fnOf: unit -> Value) (k: Value -> Value -> Step) : Stage =
    stageSuspending (fun x -> k x (apply (fnOf ()) x)) (callStep fnOf k)

let private stagedCalling (f: Value) (items: seq<Value>) (k: Value -> Value -> Step) : Value =
    stagedWith true items (fun () -> stageCalling (fun () -> f) k)

let private whereImpl: Value =
    VBuiltin(fun pred ->
        VBuiltin(fun s ->
            match s with
            | VSeq items when maySuspend pred ->
                stagedCalling pred items (fun item r ->
                    match r with
                    | VBool true -> Emit item
                    | VBool false -> Skip
                    | v -> unreachable $"the checker rejects a non-bool predicate result: {formatValue v}")
            | VSeq items ->
                staged items (fun () ->
                    stage (fun item ->
                        match apply pred item with
                        | VBool true -> Emit item
                        | VBool false -> Skip
                        | v -> unreachable $"the checker rejects a non-bool predicate result: {formatValue v}"))
            | v -> unreachable $"the checker rejects 'where' on {formatValue v}"))

let private truncateImpl: Value =
    VBuiltin(fun n ->
        VBuiltin(fun s ->
            match n, s with
            // a negative count raises, Seq.replicate's convention [D:seq-gaps]
            | VInt n, VSeq _ when n < 0L -> failwith $"take: the count must be non-negative; got {n}"
            | VInt n, VSeq items ->
                let n = toIntArg "Seq.take" Amount n

                if n <= 0 then
                    VSeq []
                else
                    staged items (fun () ->
                        let taken = ref 0

                        stage (fun x ->
                            taken.Value <- taken.Value + 1
                            if taken.Value >= n then EmitStop x else Emit x))
            | _ -> unreachable "the checker rejects truncation on these arguments"))

let private mapImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items when maySuspend f -> stagedCalling f items (fun _ r -> Emit r)
            | VSeq items -> staged items (fun () -> stage (fun x -> Emit(apply f x)))
            | v -> unreachable $"the checker rejects 'map' on {formatValue v}"))

// the match-or-skip member [D:seq-choose]: lazy, constraint-free
let private chooseImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items when maySuspend f ->
                stagedCalling f items (fun _ r ->
                    match r with
                    | VUnion("Some", Some v) -> Emit v
                    | VUnion("None", None) -> Skip
                    | v -> unreachable $"the checker guarantees an Option chooser, got {formatValue v}")
            | VSeq items ->
                staged items (fun () ->
                    stage (fun x ->
                        match apply f x with
                        | VUnion("Some", Some v) -> Emit v
                        | VUnion("None", None) -> Skip
                        | v -> unreachable $"the checker guarantees an Option chooser, got {formatValue v}"))
            | v -> unreachable $"the checker rejects 'choose' on {formatValue v}"))

let private appendImpl: Value =
    VBuiltin(fun a ->
        VBuiltin(fun b ->
            match a, b with
            | VSeq xs, VSeq ys -> VSeq(ChainSeq(Append(chainOf xs, chainOf ys), seqSusp xs || seqSusp ys))
            | v, _ -> unreachable $"the checker rejects 'append' on {formatValue v}"))

let private sumImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            let total =
                items
                |> Seq.fold
                    (fun acc v ->
                        match v with
                        | VInt n ->
                            try
                                Checked.(+) acc n
                            with :? System.OverflowException ->
                                failwith "integer overflow in sum"
                        | v -> unreachable $"the checker rejects summing {formatValue v}")
                    0L

            VInt total
        | v -> unreachable $"the checker rejects 'sum' on {formatValue v}")

// F#'s Seq.initInfinite [D:init-infinite]: f 0, f 1, … lazily, the one
// infinite-sequence spelling; an int64 index, so no int32 ceiling
let private initInfiniteImpl: Value =
    VBuiltin(fun f ->
        let indices = Seq.unfold (fun i -> Some(VInt i, i + 1L)) 0L
        // a generator that waits is a stage that suspends [D:async-seq]: a
        // stream's producer sleeping between elements holds no thread
        // [D:serve-stream-suspends]
        if maySuspend f then
            stagedCalling f indices (fun _ r -> Emit r)
        else
            VSeq(indices |> Seq.map (apply f)))

let private notImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VBool b -> VBool(not b)
        | v -> unreachable $"the checker rejects 'not' on {formatValue v}")

let private asString (v: Value) : string =
    match v with
    | VStr s -> s
    | v -> unreachable $"the checker rejects non-string command arguments: {formatValue v}"

// argv words follow the command-argument law [D:secret]: the checker's
// `|argv` marker admits Secret/Uuid/int/bool beside string
let private argStrings (args: seq<Value>) : string list =
    args |> Seq.map (Eval.scalarString "command argument") |> List.ofSeq

let private cdImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VStr path ->
            // the argument is data: a `~` here is a literal name
            // [D:tilde-literal] — a typed `~` already expanded at the
            // command line, and bare `cd` passes the home path itself
            let resolved = Session.resolve path

            // reached through a value the check could not name
            // [D:plan-proc-runtime-guard]
            if PlanMode.active () then
                failwith
                    "'cd' is refused inside 'plan' — it changes the working directory for real, and the plan cannot record that; use 'within cd' for the lines that need it, or change directory outside the plan"

            if not (Directory.Exists resolved) then
                failwith $"cd: no such directory: {quoteData resolved}"

            Session.setCwd resolved
            // return what was stored, so cd and pwd cannot disagree on shape
            VStr(Session.Cwd())
        | v -> unreachable $"the checker rejects 'cd' on {formatValue v}")

// the cwd as a string, read where `pwd` is evaluated — Eval's rebinder
// [D:ambient-capture] [D:pwd-string]
let private pwdForCwd (cwd: string) : Value = VStr cwd

// the builtin's own object, the rebinder's identity key: every `pwd`
// reference rebinds to the eval-time read, so this value is never seen
let private pwdImpl: Value = VStr ""

let private headImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items ->
            match Seq.tryHead items with
            | Some x -> x
            | None -> failwith "head: empty sequence"
        | v -> unreachable $"the checker rejects 'head' on {formatValue v}")

let private windowedImpl: Value =
    VBuiltin(fun nV ->
        VBuiltin(fun v ->
            match nV, v with
            | VInt n, VSeq items ->
                if n <= 0L then
                    failwith $"windowed: the window size must be positive; got {n}"
                else
                    // lazy per the family: windows are produced as the
                    // source is pulled; a short source yields the empty
                    // seq (F#'s rule — no partial final window). Windows
                    // are views over the same (memoized-once) elements.
                    VSeq(
                        items
                        |> Seq.windowed (toIntArg "windowed" Amount n)
                        |> Seq.map (fun w -> VSeq(w :> seq<Value>))
                    )
            | _ -> unreachable "the checker rejects 'windowed' on these arguments"))

// a materialised seq answers length and index in O(1) [D:seq-index-o1]:
// a frozen seq is an array, and any ICollection (an array, a buffer)
// knows its count. An F# list is not one of these — its Count walks.
let private knownCount (items: seq<Value>) : int voption =
    match items with
    | :? System.Collections.Generic.ICollection<Value> as c -> ValueSome c.Count
    | _ -> ValueNone

let private (|Indexed|_|) (items: seq<Value>) : System.Collections.Generic.IList<Value> option =
    match items with
    | :? System.Collections.Generic.IList<Value> as l -> Some l
    | _ -> None

let private lastImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq(Indexed l) ->
            if l.Count = 0 then
                failwith "last: empty sequence"
            else
                l[l.Count - 1]
        | VSeq items ->
            // asserts non-empty (the X/tryX rule); forces the whole
            // source by necessity
            match Seq.tryLast items with
            | Some x -> x
            | None -> failwith "last: empty sequence"
        | v -> unreachable $"the checker rejects 'last' on {formatValue v}")

let private tryLastImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq(Indexed l) ->
            if l.Count = 0 then
                VUnion("None", None)
            else
                VUnion("Some", Some l[l.Count - 1])
        | VSeq items ->
            match Seq.tryLast items with
            | Some x -> VUnion("Some", Some x)
            | None -> VUnion("None", None)
        | v -> unreachable $"the checker rejects 'tryLast' on {formatValue v}")

let private isMaterialized (items: seq<Value>) : bool = ListView.InMemory items

let private toListImpl: Value =
    VBuiltin(fun v ->
        match v with
        // an array already is the snapshot
        | VSeq(:? (Value[])) -> v
        // an array, so the snapshot indexes in O(1) [D:seq-index-o1]
        | VSeq items -> VSeq(Seq.toArray items :> seq<Value>)
        | v -> unreachable $"the checker rejects 'toList' on {formatValue v}")

// the other door [D:list-type]: a lazy view of a list, for a pipeline
// that should stop early instead of running over every element
let private ofListImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items -> VSeq(Seq.delay (fun () -> items))
        | v -> unreachable $"the checker rejects 'ofList' on {formatValue v}")

/// a result or a field that is a list whatever went in [D:list-type]
let private listTy (element: Ty) : Ty = TSeqK(element, TData)

let completedDef: RecordDef = {
    Name = "Completed"
    Params = []
    // ok leads [D:record-order], the verdict before the detail — it is
    // exitCode == 0 exactly (`| succeeds`'s law), derived at the one
    // construction funnel so no receipt can carry both [D:receipts-read-only]
    Fields = [
        "ok", TBool
        "exitCode", TInt
        "stdout", listTy TStr
        "stderr", listTy TStr
        "elapsed", TDur
    ]
    Attrs = Map [ "elapsed", [ "Millis", None ] ]
    OrdKey = []
    Docs = Map.empty
}

// whole milliseconds on the monotonic clock [D:measure]
let private elapsedSince (started: int64) : Value =
    VDur(int64 (System.Diagnostics.Stopwatch.GetElapsedTime started).TotalMilliseconds)

let completedOf (started: int64) (code: int) (stdout: seq<string>) (stderr: seq<string>) : Value =
    recordOf completedDef [
        "ok", VBool(code = 0)
        "exitCode", VInt(int64 code)
        // lists [D:list-type]: the output is already captured
        "stdout", VSeq(stdout |> Seq.map VStr |> Seq.toArray)
        "stderr", VSeq(stderr |> Seq.map VStr |> Seq.toArray)
        "elapsed", elapsedSince started
    ]

// completedWith is the shared body; completed is the empty overlay and
// completedEnv the env-sigil desugar target — the cmd/cmdEnv pattern.
let private completedSuspended
    (overlay: (string * string) list)
    (prog: string)
    (argsV: Value)
    : System.Threading.Tasks.Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        match argsV with
        | VSeq args ->
            let argv = argStrings args
            let started = System.Diagnostics.Stopwatch.GetTimestamp()

            let code, stdout, stderr =
                System.Runtime.CompilerServices.AsyncHelpers.Await(
                    Proc.completeWithSuspended overlay (Proc.specProg prog) argv
                )

            completedOf started code stdout stderr
        | _ -> unreachable "the checker rejects 'completed' on these arguments"
    )

let private completedWith (overlay: (string * string) list) : Value =
    VBuiltin(fun progV ->
        let sync =
            VBuiltin(fun argsV ->
                match progV, argsV with
                | VStr prog, VSeq args ->
                    let argv = argStrings args
                    let started = System.Diagnostics.Stopwatch.GetTimestamp()

                    let code, stdout, stderr = Proc.completeWith overlay (Proc.specProg prog) argv None

                    // lazy views over the capture buffer [D:capture-buffer]
                    // — decode per pull, stable on re-enumeration
                    completedOf started code stdout stderr
                | _ -> unreachable "the checker rejects 'completed' on these arguments")

        match progV with
        | VStr prog when Session.pipesSuspend -> registerAsync sync (completedSuspended overlay prog)
        | _ -> ()

        sync)

let private completedImpl: Value = completedWith []

// the exit-code reifiers [D:exit-reifiers], under the one law: output
// goes where the meaning goes. succeeds is exactly exitCode == 0,
// output captured and discarded (a predicate is silent); orFail and
// exitCode stream (their output is for the human — the result travels
// separately): orFail raises `msg (exit N)` on nonzero, exitCode
// yields the code as int and never raises.
let private succeededSuspended
    (overlay: (string * string) list)
    (prog: string)
    (argsV: Value)
    : System.Threading.Tasks.Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        match argsV with
        | VSeq args ->
            let argv = argStrings args

            let code, _, _ =
                System.Runtime.CompilerServices.AsyncHelpers.Await(
                    Proc.completeCodeSuspended overlay (Proc.specProg prog) argv
                )

            VBool(code = 0)
        | _ -> unreachable "the checker rejects 'succeeded' on these arguments"
    )

let private succeededWith (overlay: (string * string) list) : Value =
    VBuiltin(fun progV ->
        let sync =
            VBuiltin(fun argsV ->
                match progV, argsV with
                | VStr prog, VSeq args ->
                    let argv = argStrings args
                    VBool(Proc.completeCode overlay (Proc.specProg prog) argv None = 0)
                | _ -> unreachable "the checker rejects 'succeeded' on these arguments")

        match progV with
        | VStr prog when Session.pipesSuspend -> registerAsync sync (succeededSuspended overlay prog)
        | _ -> ()

        sync)

let private streamCodeSuspended
    (overlay: (string * string) list)
    (progV: Value)
    (argsV: Value)
    (finish: int -> Value)
    : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        match progV, argsV with
        | VStr prog, VSeq args ->
            let code =
                awaitLeaf (Proc.streamCodeSuspended [ Proc.specOf overlay (Proc.specProg prog) (argStrings args) ])

            finish code
        | _ -> unreachable "the checker rejects a code reifier on these arguments"
    )

let private suspendingN (arity: int) (run: Flow -> Value list -> Task<Value>) (b: Value) : Value =
    if Session.pipesSuspend then
        registerAsyncN b arity run

    b

let private orFailCode (msg: string) (code: int) : Value =
    if code <> 0 then
        failwith $"{msg} (exit {code})"

    VUnit

let private orFailedWith (overlay: (string * string) list) : Value =
    suspendingN 3 (fun _ args ->
        match args with
        | [ VStr msg; progV; argsV ] -> streamCodeSuspended overlay progV argsV (orFailCode msg)
        | _ -> null)
    <| VBuiltin(fun msgV ->
        VBuiltin(fun progV ->
            VBuiltin(fun argsV ->
                match msgV, progV, argsV with
                | VStr msg, VStr prog, VSeq args ->
                    let argv = argStrings args
                    orFailCode msg (Proc.streamCode overlay (Proc.specProg prog) argv)
                | _ -> unreachable "the checker rejects 'orFailed' on these arguments")))

let private exitCodedWith (overlay: (string * string) list) : Value =
    suspendingN 2 (fun _ args ->
        match args with
        | [ progV; argsV ] -> streamCodeSuspended overlay progV argsV (fun code -> VInt(int64 code))
        | _ -> null)
    <| VBuiltin(fun progV ->
        VBuiltin(fun argsV ->
            match progV, argsV with
            | VStr prog, VSeq args ->
                let argv = argStrings args
                VInt(int64 (Proc.streamCode overlay (Proc.specProg prog) argv))
            | _ -> unreachable "the checker rejects 'exitCoded' on these arguments"))

// process replacement [D:exec]: Proc.exec replaces the image (execve)
// — it never returns on success, and raises on a missing/failed exec,
// so the VBuiltin's own result is unreachable. Diverging (typed tA),
// like fail/exit. The overlay lands on this process before the
// handoff, so the replacement inherits it (the env-sigil route
// `$e(cmd | exec)`).
let private execedWith (overlay: (string * string) list) : Value =
    VBuiltin(fun progV ->
        VBuiltin(fun argsV ->
            match progV, argsV with
            | VStr prog, VSeq args ->
                Proc.exec {
                    Prog = Proc.specProg prog
                    Args = argStrings args
                    Env = overlay
                    Input = None
                    Cwd = None
                    Ambient = None
                }

                unreachable "exec returned — execve replaces the image or raises"
            | _ -> unreachable "the checker rejects 'exec' on these arguments"))

// the single-line capture [D:reify-line]: `cmd | line` reads a
// one-value CLI (`az … -o tsv`, `git rev-parse`, `id -un`) as a
// trimmed string — the `$(cmd) |> Seq.exactlyOne` idiom as a
// first-class reifier. It captures stdout and raises on a nonzero
// exit (the `$(…)` path via Proc.linesWith), then asserts exactly one
// line: a value was expected, so 0 or 2+ lines is the caller's
// mistake, named.
let private oneLine (prog: string) (argv: string list) (lines: seq<string>) : Value =
    match List.ofSeq lines with
    | [ one ] -> VStr(one.Trim())
    | ls ->
        // the argv is data: a newline in it renders escaped [D:error-data-escape]
        let shown = quoteData (Proc.showArgv (prog :: argv))
        failwith $"'{shown} | line' expected exactly one line of output, got {List.length ls}"

let private linedWith (overlay: (string * string) list) : Value =
    VBuiltin(fun progV ->
        VBuiltin(fun argsV ->
            match progV, argsV with
            | VStr prog, VSeq args ->
                let argv = argStrings args
                oneLine prog argv (Proc.linesWith overlay (Proc.specProg prog) argv None)
            | _ -> unreachable "the checker rejects 'line' on these arguments"))

// the whole-output capture [D:reify-text]: `cmd | text` — stdout as one
// string, lines joined with "\n" and trailing blank lines dropped (bash's
// `$(…)` strip). Raises on a nonzero exit, as `| line` does.
let private wholeText (lines: seq<string>) : Value =
    let ls = List.ofSeq lines |> List.rev |> List.skipWhile ((=) "") |> List.rev
    VStr(String.concat "\n" ls)

let private textedWith (overlay: (string * string) list) : Value =
    VBuiltin(fun progV ->
        VBuiltin(fun argsV ->
            match progV, argsV with
            | VStr prog, VSeq args -> wholeText (Proc.linesWith overlay (Proc.specProg prog) (argStrings args) None)
            | _ -> unreachable "the checker rejects 'text' on these arguments"))

let private textedWithIn (overlay: (string * string) list) : Value =
    VBuiltin(fun progV ->
        VBuiltin(fun argsV ->
            VBuiltin(fun stdinV ->
                match progV, argsV, stdinV with
                | VStr prog, VSeq args, VSeq stdin ->
                    let input = stdin |> Seq.map asString |> Eval.pinnedFeed
                    wholeText (Proc.linesWith overlay (Proc.specProg prog) (argStrings args) (Some input))
                | _ -> unreachable "the checker rejects 'textIn' on these arguments")))

let private reifiedIn (name: string) (k: string -> string list -> seq<string> -> Value) : Value =
    VBuiltin(fun progV ->
        VBuiltin(fun argsV ->
            VBuiltin(fun stdinV ->
                match progV, argsV, stdinV with
                | VStr prog, VSeq args, VSeq stdin ->
                    let argv = argStrings args
                    let input = stdin |> Seq.map asString |> Eval.pinnedFeed
                    k prog argv input
                | _ -> unreachable $"the checker rejects '{name}' on these arguments")))

let private streamCodeIn
    (overlay: (string * string) list)
    (prog: string)
    (argv: string list)
    (input: seq<string>)
    : int =
    Proc.streamCodeOf {
        Prog = Proc.specProg prog
        Args = argv
        Env = overlay
        Input = Some input
        Cwd = None
        Ambient = None
    }

let private linedWithIn (overlay: (string * string) list) : Value =
    reifiedIn "lineIn" (fun prog argv input ->
        oneLine prog argv (Proc.linesWith overlay (Proc.specProg prog) argv (Some input)))

// stdin-carrying reifier twins [D:value-headed-pipe]: `xs | grep foo |
// complete` reifies the segment with the value as stdin. Internal —
// the public expression-position spellings (completed/succeeded/…)
// keep their arities exactly; these take a trailing seq<string>. The
// input param was already on Proc.completeWith / the streaming Spec.
// (Env twins are unpopulated: a value-headed pipe carries no env
// sigil today — spawn-park pressure note in NOTES.)
let private completedWithIn (overlay: (string * string) list) : Value =
    reifiedIn "completedIn" (fun prog argv input ->
        let started = System.Diagnostics.Stopwatch.GetTimestamp()

        let code, out, err =
            Proc.completeWith overlay (Proc.specProg prog) argv (Some input)

        completedOf started code out err)

let private succeededWithIn (overlay: (string * string) list) : Value =
    reifiedIn "succeededIn" (fun prog argv input ->
        VBool(Proc.completeCode overlay (Proc.specProg prog) argv (Some input) = 0))

let private exitCodedWithIn (overlay: (string * string) list) : Value =
    reifiedIn "exitCodedIn" (fun prog argv input -> VInt(int64 (streamCodeIn overlay prog argv input)))

let private orFailedWithIn (overlay: (string * string) list) : Value =
    VBuiltin(fun msgV ->
        VBuiltin(fun progV ->
            VBuiltin(fun argsV ->
                VBuiltin(fun stdinV ->
                    match msgV, progV, argsV, stdinV with
                    | VStr msg, VStr prog, VSeq args, VSeq stdin ->
                        let argv = argStrings args
                        let input = stdin |> Seq.map asString |> Eval.pinnedFeed
                        orFailCode msg (streamCodeIn overlay prog argv input)
                    | _ -> unreachable "the checker rejects 'orFailedIn' on these arguments"))))

// the expression-side regex family [D:regex-pattern] — computed
// patterns are fine here; an invalid runtime pattern joins the
// boundary-validation class (raises at the call)
let private compiledOrRaise (pat: string) =
    match Weir.Check.compileRegex pat with
    | Ok rx -> rx
    | Error msg -> failwith $"invalid regex: {msg}"

let private isMatchImpl: Value =
    VBuiltin(fun patV ->
        VBuiltin(fun subjectV ->
            match patV, subjectV with
            | VStr pat, VStr s -> VBool(Check.regexGuarded pat s (fun () -> (compiledOrRaise pat).IsMatch s))
            | _ -> unreachable "the checker rejects 'isMatch' on these arguments"))

let private rmatchImpl: Value =
    VBuiltin(fun patV ->
        VBuiltin(fun subjectV ->
            match patV, subjectV with
            | VStr pat, VStr s ->
                let m = Check.regexGuarded pat s (fun () -> (compiledOrRaise pat).Match s)

                if m.Success then
                    VUnion("Some", Some(VSeq [ for i in 1 .. m.Groups.Count - 1 -> VStr m.Groups[i].Value ]))
                else
                    VUnion("None", None)
            | _ -> unreachable "the checker rejects 'rmatch' on these arguments"))

// rmatchAll [D:rmatch-all]: every match's group seq, lazily — the
// plural of rmatch, no Option (absence is the empty seq). Walks via
// Match/NextMatch so a match is computed only when the consumer pulls
// it (the pull-count guarantee); the inner group seq is finite per
// match. `(?s)`/`(?m)` inline flags cover DOTALL/MULTILINE, so no
// options API grows.
let private rmatchAllImpl: Value =
    VBuiltin(fun patV ->
        VBuiltin(fun subjectV ->
            match patV, subjectV with
            | VStr pat, VStr s ->
                let re = compiledOrRaise pat

                VSeq(
                    seq {
                        let budget = Check.RegexBudget(pat, s)
                        let mutable m = budget.Run(fun () -> re.Match s)

                        while m.Success do
                            yield VSeq [ for i in 1 .. m.Groups.Count - 1 -> VStr m.Groups[i].Value ]
                            m <- budget.Run m.NextMatch
                    }
                )
            | _ -> unreachable "the checker rejects 'rmatchAll' on these arguments"))

// rsplit [D:str-fields]: split on every regex match — split's empties
// law verbatim (adjacent matches and edges yield empty pieces).
// Between-match pieces only: capture groups never interleave (Go's
// regexp Split, not .NET's Regex.Split wart). A bad pattern raises in
// the r-family's error class (compiledOrRaise).
let private rsplitImpl: Value =
    VBuiltin(fun patV ->
        VBuiltin(fun subjectV ->
            match patV, subjectV with
            | VStr pat, VStr s ->
                let re = compiledOrRaise pat

                VSeq(
                    seq {
                        let budget = Check.RegexBudget(pat, s)
                        let mutable pos = 0
                        let mutable m = budget.Run(fun () -> re.Match s)

                        while m.Success do
                            yield VStr(s.Substring(pos, m.Index - pos))
                            pos <- m.Index + m.Length
                            m <- budget.Run m.NextMatch

                        yield VStr(s.Substring pos)
                    }
                )
            | _ -> unreachable "the checker rejects 'rsplit' on these arguments"))

// rreplace [D:str-rreplace]: replace every regex match, the r-family's
// pattern-first shape. The replacement is weir's own small language,
// not .NET's: `$1`/`${1}` a group, `$0` the whole match, `$$` one `$`.
// Anything else after a `$` raises — .NET's `$&`/`$_`/`$+` would be a
// second dialect, and `${name}` has no group to name [D:no-named-groups]
// — and a group past the pattern's count raises before any match runs.
type private ReplPart =
    | RLit of string
    | RGroup of int

let private parseReplacement (groups: int) (rep: string) : ReplPart list =
    let parts = ResizeArray<ReplPart>()
    let lit = System.Text.StringBuilder()

    let group (g: int) (shown: string) =
        if g > groups then
            let has =
                match groups with
                | 0 -> "has no groups"
                | 1 -> "has 1 group"
                | n -> $"has {n} groups"

            failwith $"rreplace: the replacement refers to {shown}, but the pattern {has}"

        if lit.Length > 0 then
            parts.Add(RLit(lit.ToString()))
            lit.Clear() |> ignore

        parts.Add(RGroup g)

    let lone () =
        failwith
            "rreplace: a '$' in the replacement starts a group — write $1 or ${1} for a group, $0 for the whole match, $$ for a literal '$'"

    let mutable i = 0

    while i < rep.Length do
        let c = rep[i]

        if c <> '$' then
            lit.Append c |> ignore
            i <- i + 1
        elif i + 1 >= rep.Length then
            lone ()
        elif rep[i + 1] = '$' then
            lit.Append '$' |> ignore
            i <- i + 2
        elif System.Char.IsAsciiDigit rep[i + 1] then
            let mutable j = i + 1

            while j < rep.Length && System.Char.IsAsciiDigit rep[j] do
                j <- j + 1

            let digits = rep.Substring(i + 1, j - i - 1)

            match System.Int32.TryParse digits with
            | true, g -> group g $"${digits}"
            | _ -> group System.Int32.MaxValue $"${excerpt digits}"

            i <- j
        elif rep[i + 1] = '{' then
            match rep.IndexOf('}', i + 2) with
            | -1 -> failwith "rreplace: '${' in the replacement needs its closing '}', as in ${1}"
            | close ->
                let name = rep.Substring(i + 2, close - i - 2)

                if name <> "" && name |> Seq.forall System.Char.IsAsciiDigit then
                    match System.Int32.TryParse name with
                    | true, g -> group g $"${{{name}}}"
                    | _ -> group System.Int32.MaxValue $"${{{name}}}"
                else
                    failwith
                        $"rreplace: '${{{excerpt name}}}' names a group, and weir reads groups by position only — refer to it by position, ${{1}} for the first"

                i <- close + 1
        else
            lone ()

    if lit.Length > 0 then
        parts.Add(RLit(lit.ToString()))

    List.ofSeq parts

let private rreplaceImpl: Value =
    VBuiltin(fun patV ->
        VBuiltin(fun repV ->
            VBuiltin(fun subjectV ->
                match patV, repV, subjectV with
                | VStr pat, VStr rep, VStr s ->
                    let re = compiledOrRaise pat
                    let parts = parseReplacement (re.GetGroupNumbers().Length - 1) rep
                    let sb = System.Text.StringBuilder()
                    let budget = Check.RegexBudget(pat, s)
                    let mutable pos = 0
                    let mutable m = budget.Run(fun () -> re.Match s)

                    VStr(
                        guardStrBuild "Str.rreplace" (fun () ->
                            while m.Success do
                                sb.Append(s, pos, m.Index - pos) |> ignore

                                for p in parts do
                                    match p with
                                    | RLit t -> sb.Append t |> ignore
                                    | RGroup g -> sb.Append m.Groups[g].Value |> ignore

                                pos <- m.Index + m.Length
                                m <- budget.Run m.NextMatch

                            sb.Append(s, pos, s.Length - pos) |> ignore
                            sb.ToString())
                    )
                | _ -> unreachable "the checker rejects 'rreplace' on these arguments")))

let private codePointsOf (s: string) : int[] =
    let out = ResizeArray<int>(s.Length)
    let mutable q = 0

    while q < s.Length do
        if System.Char.IsSurrogatePair(s, q) then
            out.Add(System.Char.ConvertToUtf32(s, q))
            q <- q + 2
        else
            out.Add(int s[q])
            q <- q + 1

    out.ToArray()

// Path.glob [D:path-glob] — the standard subset (`*` within-segment,
// `**` cross-segment, `?`, `[abc]`/`[!abc]`), bash's laws: `*` never
// matches dotfiles (a `.`-leading segment does); sorted per level
// (deterministic output); lazy against the cwd at enumeration (the
// cd seam — `|> Seq.toList` pins the answer now); `**` does not
// traverse symlinked dirs (bash ≥4.3 globstar parity — loop-immune;
// explicit segments still follow links); unreadable dirs skipped (a
// pattern is discovery, not assertion); no matches = the empty seq.
// Hand-rolled: FileSystemGlobbing cannot express the dotfile law
// (and is unrestorable offline).
// one glob bracket class at seg[i] = '[' [D:surface-glob], read member
// by member: `!`/`^` negates, a `]` first is a member, `a-z` is a
// code-point range (a reversed one matches nothing), a `-` at either end
// and a backslash are members. Matches one code point, never half a
// surrogate pair. None = no closer, so the `[` is literal.
let private globClass (seg: string) (i: int) : (bool * (int * int) list * int) option =
    let mutable j = i + 1
    let negate = j < seg.Length && (seg[j] = '!' || seg[j] = '^')

    if negate then
        j <- j + 1

    let start = j

    let mutable k =
        if start < seg.Length && seg[start] = ']' then
            start + 1
        else
            start

    while k < seg.Length && seg[k] <> ']' do
        k <- k + 1

    if k >= seg.Length then
        None
    else
        let body = seg.Substring(start, k - start)

        let cps = codePointsOf body |> List.ofArray

        let rec ranges acc cps =
            match cps with
            | a :: 45 :: b :: rest -> ranges ((a, b) :: acc) rest
            | a :: rest -> ranges ((a, a) :: acc) rest
            | [] -> List.rev acc

        Some(negate, ranges [] cps, k)

// a glob segment's units, matched over code points [D:glob-linear]
type private GlobUnit =
    | GLit of int
    | GOne
    | GClass of negate: bool * ranges: (int * int) list
    | GStar

let private isStar (u: GlobUnit) =
    match u with
    | GStar -> true
    | _ -> false

let private globUnits (seg: string) : GlobUnit[] =
    let units = ResizeArray<GlobUnit>()
    let mutable i = 0

    while i < seg.Length do
        (match seg[i] with
         // a run of stars is one star
         | '*' ->
             if units.Count = 0 || not (isStar units[units.Count - 1]) then
                 units.Add GStar
         | '?' -> units.Add GOne
         | '[' ->
             match globClass seg i with
             | Some(negate, ranges, close) ->
                 units.Add(GClass(negate, ranges))
                 i <- close
             | None -> units.Add(GLit(int '['))
         | _ when System.Char.IsSurrogatePair(seg, i) ->
             units.Add(GLit(System.Char.ConvertToUtf32(seg, i)))
             i <- i + 1
         | c -> units.Add(GLit(int c)))

        i <- i + 1

    units.ToArray()

let private unitMatches (u: GlobUnit) (c: int) : bool =
    match u with
    | GLit l -> c = l
    | GOne -> true
    | GClass(negate, ranges) ->
        // a lone surrogate is never a class member
        let isMember =
            (c < 0xD800 || c > 0xDFFF)
            && ranges |> List.exists (fun (lo, hi) -> lo <= c && c <= hi)

        isMember <> negate
    | GStar -> false

// a segment matcher with no regex [D:glob-linear]: the greedy walk keeps
// only the last star's resume point, so a failing name costs at most
// O(name x pattern) — never the backtracking a regex can spend on
// `*-*-*-*-*-*-*.gz`
let private globSegMatcher (seg: string) : string -> bool =
    let units = globUnits seg

    fun (name: string) ->
        let cs = codePointsOf name
        let mutable p = 0
        let mutable c = 0
        let mutable starP = -1
        let mutable starC = 0
        let mutable ok = true

        while ok && c < cs.Length do
            if p < units.Length && isStar units[p] then
                starP <- p
                starC <- c
                p <- p + 1
            elif p < units.Length && unitMatches units[p] cs[c] then
                p <- p + 1
                c <- c + 1
            elif starP >= 0 then
                p <- starP + 1
                starC <- starC + 1
                c <- starC
            else
                ok <- false

        while ok && p < units.Length && isStar units[p] do
            p <- p + 1

        ok && p = units.Length

/// a glob pattern's root and segments [D:path-glob]: `Some (fsRoot,
/// shownRoot)` for an absolute pattern, None for a relative one. `/`
/// separates everywhere; on Windows `\` separates too (no Windows name
/// holds one, so it is never a literal there) and a drive (`C:/`), a
/// UNC share (`\\host\share`) or a leading separator roots the pattern;
/// matches below the root are shown with `/` [D:path-drive-root].
let globSplit (windows: bool) (pattern: string) : (string * string) option * string list =
    let seps = if windows then [| '/'; '\\' |] else [| '/' |]
    let isSep c = Array.contains c seps

    let segsOf (s: string) =
        s.Split(seps, System.StringSplitOptions.RemoveEmptyEntries) |> Array.toList

    let n = pattern.Length

    if
        windows
        && n >= 3
        && System.Char.IsAsciiLetter pattern[0]
        && pattern[1] = ':'
        && isSep pattern[2]
    then
        let d = pattern.Substring(0, 2)
        Some(d + "\\", d + "/"), segsOf (pattern.Substring 3)
    else
        match segsOf pattern with
        | host :: share :: rest when windows && n >= 2 && isSep pattern[0] && isSep pattern[1] ->
            Some($"\\\\{host}\\{share}\\", $"//{host}/{share}/"), rest
        | segs when n >= 1 && isSep pattern[0] -> Some((if windows then "\\" else "/"), "/"), segs
        | segs -> None, segs

let private globWalk (rootFs: string) (pattern: string) : seq<string> =
    seq {
        let windows = System.OperatingSystem.IsWindows()
        let root, split = globSplit windows pattern

        // `**/**` is `**` — and every `**` past the first can reach a path
        // twice, so those walks dedupe: bash yields each path once
        let segs =
            split
            |> List.fold
                (fun acc seg ->
                    if seg = "**" && List.tryHead acc = Some "**" then
                        acc
                    else
                        seg :: acc)
                []
            |> List.rev

        let once =
            if (segs |> List.filter ((=) "**") |> List.length) > 1 then
                let seen = System.Collections.Generic.HashSet<string>()
                Seq.filter seen.Add
            else
                id

        let rootDisplay =
            match root with
            | Some(_, shown) -> shown
            | None -> ""

        let entriesOf (dirFs: string) =
            try
                System.IO.Directory.EnumerateFileSystemEntries dirFs
                |> Seq.map System.IO.Path.GetFileName
                |> Seq.sortWith CodePoints.compare
                |> List.ofSeq
            with _ -> []

        let hasWild (seg: string) =
            seg |> Seq.exists (fun c -> c = '*' || c = '?' || c = '[')

        // `**` never descends a symlinked dir (bash globstar's law)
        let realDir (dirFs: string) =
            try
                System.IO.Directory.Exists dirFs
                && not (System.IO.File.GetAttributes(dirFs).HasFlag System.IO.FileAttributes.ReparsePoint)
            with _ ->
                false

        // with more than one `**` a directory is reached at the same place
        // in the pattern once for every way the blocks before it can share
        // the levels above: each such place is walked once — what a second
        // walk yields is what `once` drops [D:path-walk-bounded]
        let several = (segs |> List.filter ((=) "**") |> List.length) > 1
        let walked = System.Collections.Generic.HashSet<struct (string * string * int)>()

        let rec walk (dirFs: string) (prefix: string) (segs: string list) : seq<string> =
            seq {
                match segs with
                | [] -> ()
                | _ when several && not (walked.Add(struct (dirFs, prefix, segs.Length))) -> ()
                | [ "**" ] ->
                    // trailing globstar: everything below, recursively
                    for name in entriesOf dirFs do
                        if not (name.StartsWith ".") then
                            let sub = System.IO.Path.Combine(dirFs, name)
                            yield prefix + name

                            if realDir sub then
                                yield! walk sub (prefix + name + "/") [ "**" ]
                | "**" :: rest ->
                    // zero directories...
                    yield! walk dirFs prefix rest

                    // ...or one-plus (dot-dirs stay unentered, bash's law)
                    for name in entriesOf dirFs do
                        if not (name.StartsWith ".") then
                            let sub = System.IO.Path.Combine(dirFs, name)

                            if realDir sub then
                                yield! walk sub (prefix + name + "/") ("**" :: rest)
                | seg :: _ when not (hasWild seg) ->
                    // literal segments echo without enumeration; `..`
                    // steps up physically, as File.*/Dir.* resolve it
                    // [D:fs-dotdot-physical] — an enumeration would
                    // collapse it lexically. A run of them is one pass with
                    // the shown path built once: a walk and a copy of the
                    // whole prefix per segment cost the run squared
                    // [D:path-walk-bounded]
                    let shown = System.Text.StringBuilder(prefix)
                    let mutable dir = dirFs
                    let mutable left = segs
                    let mutable going = true

                    while going
                          && (match left with
                              | s :: _ -> not (hasWild s)
                              | [] -> false) do
                        let s = List.head left

                        let sub =
                            if s = ".." then
                                Session.resolveFs (System.IO.Path.Combine(dir, s))
                            else
                                System.IO.Path.Combine(dir, s)

                        match List.tail left with
                        | [] ->
                            if System.IO.File.Exists sub || System.IO.Directory.Exists sub then
                                yield shown.ToString() + s

                            going <- false
                        | tail ->
                            if System.IO.Directory.Exists sub then
                                dir <- sub
                                shown.Append(s).Append('/') |> ignore
                                left <- tail
                            else
                                going <- false

                    if going then
                        yield! walk dir (shown.ToString()) left
                | seg :: rest ->
                    let matches = globSegMatcher seg
                    let dotOk = seg.StartsWith "."

                    for name in entriesOf dirFs do
                        if (dotOk || not (name.StartsWith ".")) && matches name then
                            let sub = System.IO.Path.Combine(dirFs, name)

                            match rest with
                            | [] -> yield prefix + name
                            | _ ->
                                if System.IO.Directory.Exists sub then
                                    yield! walk sub (prefix + name + "/") rest
            }

        // a trailing `/` matches directories only, each shown with its
        // slash — bash's law (`*/` is `a/`, never a file) [D:path-glob]
        if
            pattern.Length > 1
            && (pattern.EndsWith "/" || (windows && pattern.EndsWith "\\"))
        then
            for m in once (walk rootFs rootDisplay segs) do
                if System.IO.Directory.Exists(System.IO.Path.Combine(rootFs, m)) then
                    yield m + "/"
        else
            yield! once (walk rootFs rootDisplay segs)
    }

let private globImpl: Value =
    VBuiltin(fun patV ->
        match patV with
        | VStr pat ->
            // a relative pattern captures the enclosing `within cd` where
            // glob is CALLED, else walks the cwd current at enumeration
            // [D:ambient-capture-within] (an absolute pattern ignores the
            // cwd). The walk stays lazy.
            let scoped = Session.scopedCwd ()

            let root, segs = globSplit (System.OperatingSystem.IsWindows()) pat

            let rootOf () =
                match root with
                | Some(fsRoot, _) -> fsRoot
                | None -> scoped |> Option.defaultWith Session.Cwd

            // inside a plan the walk's literal prefix is a listing root
            // [D:plan-stale-reads], judged where glob is called
            if PlanMode.active () then
                let literal =
                    segs
                    |> List.toArray
                    |> Array.takeWhile (fun seg -> not (seg |> Seq.exists (fun c -> c = '*' || c = '?' || c = '[')))

                PlanMode.checkTree
                    "Path.glob"
                    (Session.resolveFs (System.IO.Path.Combine(Array.append [| rootOf () |] literal)))

            VSeq(Seq.delay (fun () -> globWalk (rootOf ()) pat |> Seq.map VStr))
        | _ -> unreachable "the checker rejects 'glob' on this argument")

// strict, unlike Uri.UnescapeDataString, which passes a malformed escape
// through [D:str-url-encode]: `%` needs two hex digits and the bytes
// must be UTF-8. `+` is a plus — the form rule is not a URL's
let private urlDecodeText (s: string) : string =
    let bytes = ResizeArray<byte>()
    let mutable i = 0

    let hex (c: char) =
        if c >= '0' && c <= '9' then int c - int '0'
        elif c >= 'a' && c <= 'f' then int c - int 'a' + 10
        elif c >= 'A' && c <= 'F' then int c - int 'A' + 10
        else -1

    while i < s.Length do
        if s[i] = '%' then
            let hi = if i + 1 < s.Length then hex s[i + 1] else -1
            let lo = if i + 2 < s.Length then hex s[i + 2] else -1

            if hi < 0 || lo < 0 then
                let shown = s.Substring(i, min 3 (s.Length - i))

                failwith
                    $"Str.urlDecode: \"{quoteData shown}\" at index {i} is not a percent escape (%% and two hex digits)"

            bytes.Add(byte (hi * 16 + lo))
            i <- i + 3
        else
            let n =
                if System.Char.IsHighSurrogate s[i] && i + 1 < s.Length then
                    2
                else
                    1

            bytes.AddRange(System.Text.Encoding.UTF8.GetBytes(s.Substring(i, n)))
            i <- i + n

    try
        System.Text.UTF8Encoding(false, true).GetString(bytes.ToArray())
    with :? System.Text.DecoderFallbackException ->
        failwith "Str.urlDecode: the decoded bytes are not valid UTF-8"

let private str1 (name: string) (f: string -> string) : Value =
    VBuiltin(fun v ->
        match v with
        | VStr s -> VStr(f s)
        | v -> unreachable $"the checker rejects '{name}' on {formatValue v}")

let private str2Bool (name: string) (f: string -> string -> bool) : Value =
    VBuiltin(fun a ->
        VBuiltin(fun b ->
            match a, b with
            | VStr x, VStr y -> VBool(f x y)
            | _ -> unreachable $"the checker rejects '{name}' on these arguments"))

let private vSome (v: Value) : Value = VUnion("Some", Some v)
let private vNone: Value = VUnion("None", None)

let private vOpt (o: Value option) : Value =
    match o with
    | Some v -> vSome v
    | None -> vNone

// the cardinality assertion [D:exactly-one]: head silently accepts a
// second element, so a wrong-arity command output passes quietly at
// the boundary where it is most likely. Two distinct messages — a
// source that produced nothing and one that produced more are
// different bugs; collapsing them wastes the member. The more-case
// stops at the second element, never a count: the source may be
// infinite, and enumerating it to report a number is the hang the
// lazy law forbids.
let private exactlyOneImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items ->
            use e = items.GetEnumerator()

            if not (e.MoveNext()) then
                failwith "exactlyOne: expected exactly one element, got none"

            let x = e.Current

            if e.MoveNext() then
                failwith "exactlyOne: expected exactly one element, got more"

            x
        | v -> unreachable $"the checker rejects 'exactlyOne' on {formatValue v}")

let private tryExactlyOneImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items ->
            use e = items.GetEnumerator()

            if not (e.MoveNext()) then
                vNone
            else
                let x = e.Current
                if e.MoveNext() then vNone else vSome x
        | v -> unreachable $"the checker rejects 'tryExactlyOne' on {formatValue v}")


let private tryHeadImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items -> vOpt (Seq.tryHead items)
        | v -> unreachable $"the checker rejects 'tryHead' on {formatValue v}")

let private seqLengthImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items ->
            match knownCount items with
            | ValueSome n -> VInt(int64 n)
            | ValueNone -> VInt(int64 (Seq.length items))
        | v -> unreachable $"the checker rejects 'Seq.length' on {formatValue v}")

let private isEmptyImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items -> VBool(Seq.isEmpty items)
        | v -> unreachable $"the checker rejects 'isEmpty' on {formatValue v}")

let private foldImpl: Value =
    VBuiltin(fun folder ->
        VBuiltin(fun init ->
            VBuiltin(fun sv ->
                match sv with
                | VSeq items -> items |> Seq.fold (fun acc v -> apply2 folder acc v) init
                | v -> unreachable $"the checker rejects 'fold' on {formatValue v}")))

// reversed comparison args keep Seq.sortWith's stability, matching
// F#'s sortByDescending (equal keys stay in input order)
let private sortByWith (name: string) (desc: bool) : Value =
    VBuiltin(fun keyf ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                VSeq(
                    delayedSeq items (fun items ->
                        items
                        |> Seq.map (fun item -> apply keyf item, item)
                        |> Seq.sortWith (fun (k1, _) (k2, _) ->
                            if desc then
                                orderCompare name k2 k1
                            else
                                orderCompare name k1 k2)
                        |> Seq.map snd)
                )
            | v -> unreachable $"the checker rejects '{name}' on {formatValue v}"))

let private sortByImpl: Value = sortByWith "sortBy" false

let private sortByDescImpl: Value = sortByWith "sortByDescending" true

let private splitImpl: Value =
    VBuiltin(fun sep ->
        VBuiltin(fun subject ->
            match sep, subject with
            | VStr sep, VStr s -> VSeq(s.Split sep |> Array.map VStr)
            | _ -> unreachable "the checker rejects 'split' on these arguments"))

// field splitting [D:str-fields]: whitespace runs delimit and empties
// never appear — POSIX field splitting, Go's strings.Fields. The
// whitespace class is trim's (Char.IsWhiteSpace: a null separator
// array means "split on whitespace" by String.Split's own contract).
let private fieldsImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VStr s ->
            VSeq(
                s.Split((null: char array), System.StringSplitOptions.RemoveEmptyEntries)
                |> Array.map VStr
            )
        | v -> unreachable $"the checker rejects 'fields' on {formatValue v}")

// split at the first occurrence, tail intact [D:split-once] — Rust's
// split_once shape (Go's Cut, Python's partition are the same
// correction): "at most one split" is a different operation from
// "split into pieces", and Str.split + a seq pattern silently misses
// when the tail contains the separator
let private splitOnceWith
    (name: string)
    (indexOf: string -> string -> int)
    (miss: string -> Value)
    (hit: Value -> Value)
    : Value =
    VBuiltin(fun sep ->
        VBuiltin(fun subject ->
            match sep, subject with
            | VStr sep, VStr s ->
                if sep = "" then
                    failwith $"{name}: the separator cannot be empty"
                else
                    match indexOf s sep with
                    | -1 -> miss sep
                    | i -> hit (VTuple [ VStr(s.Substring(0, i)); VStr(s.Substring(i + sep.Length)) ])
            | _ -> unreachable $"the checker rejects '{name}' on these arguments"))

let private noSep (name: string) (sep: string) : Value =
    failwith $"{name}: no \"{excerpt sep}\" in the input"

let private splitOnceImpl: Value =
    splitOnceWith "splitOnce" (fun (s: string) (sep: string) -> s.IndexOf sep) (noSep "splitOnce") id

let private trySplitOnceImpl: Value =
    splitOnceWith "trySplitOnce" (fun (s: string) (sep: string) -> s.IndexOf sep) (fun _ -> vNone) vSome

// split at the last occurrence [D:split-once] — splitOnce from the
// right (Rust's rsplit_once): `user@host:port` wants the last colon,
// a path its last `/`. Same at-most-one-split shape, LastIndexOf.
let private splitOnceLastImpl: Value =
    splitOnceWith "splitOnceLast" (fun (s: string) (sep: string) -> s.LastIndexOf sep) (noSep "splitOnceLast") id

let private trySplitOnceLastImpl: Value =
    splitOnceWith "trySplitOnceLast" (fun (s: string) (sep: string) -> s.LastIndexOf sep) (fun _ -> vNone) vSome

let private joinImpl: Value =
    VBuiltin(fun sep ->
        VBuiltin(fun s ->
            match sep, s with
            | VStr sep, VSeq items ->
                let parts = items |> Seq.map asString |> Array.ofSeq

                let chars =
                    (parts |> Array.sumBy (fun p -> int64 p.Length))
                    + int64 sep.Length * int64 (max 0 (parts.Length - 1))

                if chars > maxStrLen then
                    failwith (strTooLarge "Str.join" chars)

                VStr(guardStrBuild "Str.join" (fun () -> String.concat sep parts))
            | _ -> unreachable "the checker rejects 'join' on these arguments"))

let private replaceImpl: Value =
    VBuiltin(fun pat ->
        VBuiltin(fun rep ->
            VBuiltin(fun subject ->
                match pat, rep, subject with
                | VStr "", VStr _, VStr _ ->
                    failwith "Str.replace: the text to replace is empty — there is nothing to find"
                | VStr p, VStr r, VStr s -> VStr(guardStrBuild "Str.replace" (fun () -> s.Replace(p, r)))
                | _ -> unreachable "the checker rejects 'replace' on these arguments")))

let private strLenImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VStr s -> VInt(int64 (CodePoints.length s)) // [D:str-code-points]
        | v -> unreachable $"the checker rejects 'strLen' on {formatValue v}")

let private toIntImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VStr s ->
            match System.Int64.TryParse s with
            | true, n -> VInt n
            // digits past the 64-bit range are an integer weir cannot hold,
            // which is not the same mistake as text that is no number
            | _ when System.Text.RegularExpressions.Regex.IsMatch(s, @"^\s*[+-]?[0-9]+\s*$") ->
                failwith $"Int.parse: out of range for a 64-bit integer: \"{excerpt s}\""
            | _ -> failwith $"Int.parse: not an integer: \"{excerpt s}\""
        | v -> unreachable $"the checker rejects 'Int.parse' on {formatValue v}")

let private tryToIntImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VStr s ->
            match System.Int64.TryParse s with
            | true, n -> vSome (VInt n)
            | _ -> vNone
        | v -> unreachable $"the checker rejects 'Int.tryParse' on {formatValue v}")

let private tryFindImpl: Value =
    VBuiltin(fun pred ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                items
                |> Seq.tryFind (fun item ->
                    match apply pred item with
                    | VBool b -> b
                    | v -> unreachable $"the checker rejects a non-bool predicate result: {formatValue v}")
                |> vOpt
            | v -> unreachable $"the checker rejects 'tryFind' on {formatValue v}"))

let private tryIndexOfImpl: Value =
    VBuiltin(fun needle ->
        VBuiltin(fun subject ->
            match needle, subject with
            | VStr n, VStr s ->
                match s.IndexOf n with
                | -1 -> vNone
                | i -> vSome (VInt(int64 (CodePoints.ofOffset s i))) // [D:str-code-points]
            | _ -> unreachable "the checker rejects 'tryIndexOf' on these arguments"))

let private substringImpl: Value =
    VBuiltin(fun start ->
        VBuiltin(fun len ->
            VBuiltin(fun subject ->
                match start, len, subject with
                | VInt st64, VInt ln64, VStr s ->
                    // bounds in int64, so no start + length can wrap past
                    // the check [D:int-narrowing]; positions are code
                    // points [D:str-code-points]
                    let n = int64 (CodePoints.length s)

                    if st64 < 0L || ln64 < 0L || st64 > n || ln64 > n - st64 then
                        failwith $"substring: out of bounds (start {st64}, length {ln64}, string length {n})"
                    else
                        VStr(CodePoints.sub s (toIntArg "Str.sub" Position st64) (toIntArg "Str.sub" Amount ln64))
                | _ -> unreachable "the checker rejects 'substring' on these arguments")))

// base64 is 4 chars per 3 bytes: a result past the string ceiling is
// refused, sized, in weir's words [D:int-narrowing]
let private base64Of (who: string) (bytes: byte array) : string =
    let chars = (int64 bytes.Length + 2L) / 3L * 4L

    if chars > maxStrLen then
        failwith (strTooLarge who chars)

    System.Convert.ToBase64String bytes

// Str.replicate / padLeft / padRight [D:port-members]: the width
// primitives every columnar CLI hand-rolled (the asdf port's receipt).
// Negative counts/widths refuse like Seq.replicate — the one convention.
// A result past .NET's string ceiling is refused in weir's words
// [D:int-narrowing], as is a failed allocation below it.
let private buildStr (who: string) (chars: int64) (f: unit -> string) : string =
    if chars > maxStrLen then
        failwith (strTooLarge who chars)

    try
        f ()
    with :? System.OutOfMemoryException ->
        failwith $"{who}: out of memory building a {chars}-char string"

let private strReplicateImpl: Value =
    VBuiltin(fun nV ->
        VBuiltin(fun sV ->
            match nV, sV with
            | VInt n, VStr s ->
                if n < 0L then
                    failwith $"Str.replicate: the count must be non-negative; got {n}"
                else
                    let n32 = toIntArg "Str.replicate" Amount n
                    VStr(buildStr "Str.replicate" (n * int64 s.Length) (fun () -> String.replicate n32 s))
            | _ -> unreachable "the checker rejects 'Str.replicate' on these arguments"))

// .NET PadLeft/PadRight semantics, deliberately: width is the total
// width (in code points [D:str-code-points]), spaces pad, an
// already-longer string is unchanged
let private padImpl (name: string) (f: int -> string -> string) : Value =
    VBuiltin(fun wV ->
        VBuiltin(fun sV ->
            match wV, sV with
            | VInt w, VStr s ->
                if w < 0L then
                    failwith $"Str.{name}: the width must be non-negative; got {w}"
                else
                    let w32 = toIntArg $"Str.{name}" Amount w
                    let pad = max 0L (w - int64 (CodePoints.length s))
                    VStr(buildStr $"Str.{name}" (int64 s.Length + pad) (fun () -> f w32 s))
            | _ -> unreachable $"the checker rejects 'Str.{name}' on these arguments"))

let private defaultToImpl: Value =
    VBuiltin(fun fallback ->
        VBuiltin(fun opt ->
            match opt with
            | VUnion("Some", Some v) -> v
            | VUnion("None", None) -> fallback
            | v -> unreachable $"the checker rejects 'defaultValue' on {formatValue v}"))

let private defaultWithImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun opt ->
            match opt with
            | VUnion("Some", Some v) -> v
            | VUnion("None", None) -> apply f VUnit
            | v -> unreachable $"the checker rejects 'defaultWith' on {formatValue v}"))

let private mapOptionImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun opt ->
            match opt with
            | VUnion("Some", Some v) -> vSome (apply f v)
            | VUnion("None", None) -> vNone
            | v -> unreachable $"the checker rejects 'mapOption' on {formatValue v}"))

let private optionBindImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun opt ->
            match opt with
            | VUnion("Some", Some v) -> apply f v
            | VUnion("None", None) -> vNone
            | v -> unreachable $"the checker rejects 'Option.bind' on {formatValue v}"))

let private optionFlattenImpl: Value =
    VBuiltin(fun opt ->
        match opt with
        | VUnion("Some", Some inner) -> inner
        | VUnion("None", None) -> vNone
        | v -> unreachable $"the checker rejects 'Option.flatten' on {formatValue v}")

let private seqInt = TSeq(TInt)
let private tA = TVar "a"
let private tB = TVar "b"

// pairwise/zip produce tuples [D:tuples-reversal]
let private pairwiseImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            staged items (fun () ->
                let prev = ref None

                stage (fun x ->
                    match prev.Value with
                    | None ->
                        prev.Value <- Some x
                        Skip
                    | Some p ->
                        prev.Value <- Some x
                        Emit(VTuple [ p; x ])))
        | v -> unreachable $"the checker rejects 'pairwise' on {formatValue v}")

let private zipImpl: Value =
    VBuiltin(fun s1 ->
        VBuiltin(fun s2 ->
            match s1, s2 with
            | VSeq a, VSeq b -> VSeq(Seq.zip a b |> Seq.map (fun (x, y) -> VTuple [ x; y ]))
            | _ -> unreachable "the checker rejects 'zip' on these arguments"))

let private groupByImpl: Value =
    VBuiltin(fun keyf ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                VSeq(
                    // any Eq key, by Value's structural equality — countBy's
                    // key [D:groupby-eq-keys]
                    delayedSeq items (fun items ->
                        items
                        |> Seq.groupBy (apply keyf)
                        |> Seq.map (fun (key, group) -> VTuple [ key; VSeq(List.ofSeq group :> seq<Value>) ]))
                )
            | v -> unreachable $"the checker rejects 'groupBy' on {formatValue v}"))

let private iterImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                for item in items do
                    apply f item |> ignore

                VUnit
            | v -> unreachable $"the checker rejects 'iter' on {formatValue v}"))

// ---- terminals on a flow [D:async-seq] ----------------------------------
// each registers a suspending form that returns null unless the seq (or
// the function it calls) can suspend. Three shapes besides the loops:
// drain then run the blocking form (it reads to the end anyway), take a
// prefix (head, item), and probe — await the predicate per element, then
// replay its answers to the blocking form
let private iterSuspended (flow: Flow) (f: Value) (items: seq<Value>) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)

        try
            let mutable go = true

            while go do
                let more = pullNext flow e

                if more then
                    let _ = awaitFrame flow (applyAsync flow f e.Current)
                    ()
                else
                    go <- false
        finally
            (e :> System.IDisposable).Dispose()

        VUnit
    )

let private foldSuspended (flow: Flow) (folder: Value) (init: Value) (items: seq<Value>) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)
        let mutable acc = init

        try
            let mutable go = true

            while go do
                let more = pullNext flow e

                if more then
                    let g = awaitFrame flow (applyAsync flow folder acc)
                    let r = awaitFrame flow (applyAsync flow g e.Current)
                    acc <- r
                else
                    go <- false
        finally
            (e :> System.IDisposable).Dispose()

        acc
    )

let private drainedSuspended (flow: Flow) (items: seq<Value>) (finish: Value -> Value) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)
        let all = ResizeArray<Value>()

        try
            let mutable go = true

            while go do
                let more = pullNext flow e

                if more then all.Add e.Current else go <- false
        finally
            (e :> System.IDisposable).Dispose()

        finish (VSeq(all.ToArray() :> seq<Value>))
    )

let private eachSuspended (flow: Flow) (items: seq<Value>) (each: Value -> unit) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)

        try
            let mutable go = true

            while go do
                let more = pullNext flow e

                if more then each e.Current else go <- false
        finally
            (e :> System.IDisposable).Dispose()

        VUnit
    )

let private lengthSuspended (flow: Flow) (items: seq<Value>) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)
        let mutable n = 0L

        try
            let mutable go = true

            while go do
                let more = pullNext flow e

                if more then n <- n + 1L else go <- false
        finally
            (e :> System.IDisposable).Dispose()

        VInt n
    )

// ---- the kind a sequence function gives back [D:list-type] --------------
// "a list in, a list out": when every sequence a transformer reads is
// materialized its result is pulled now, into an array; given a lazy one
// it is the lazy form untouched. The type says the same thing with one
// kind variable shared between the sequences it reads and its result.

let private isList (v: Value) : bool =
    match v with
    | VSeq items -> isMaterialized items
    | _ -> false

let private pulledNow (v: Value) : Value =
    match v with
    | VSeq items when not (isMaterialized items) -> VSeq(Seq.toArray items :> seq<Value>)
    | v -> v

/// `ready args`: every sequence the member reads is a list. `direct` is
/// the eager form written out, where a member has one: it answers when
/// nothing in the call can wait, and saves draining the lazy stage
let private keepsVia
    (arity: int)
    (ready: Value list -> bool)
    (direct: Value list -> Value voption)
    (lazyForm: Value)
    : Value =
    let run (args: Value list) : Value = args |> List.fold apply lazyForm

    let rec take (left: int) (got: Value list) : Value =
        VBuiltin(fun v ->
            let got = v :: got

            if left = 1 then
                let args = List.rev got

                if ready args then
                    match direct args with
                    | ValueSome r -> r
                    | ValueNone -> pulledNow (run args)
                else
                    run args
            else
                take (left - 1) got)

    let b = take arity []

    // a function that waits is awaited on the flow, not blocked on. What
    // has run here is the answer: a null would run the call a second time
    registerAsyncN b arity (fun flow args ->
        if ready args then
            match direct args with
            | ValueSome r -> Task.FromResult r
            | ValueNone ->
                match run args with
                | VSeq items when seqSusp items -> drainedSuspended flow items id
                | r -> Task.FromResult(pulledNow r)
        else
            null)

    b

let private keepsWhen (arity: int) (ready: Value list -> bool) (lazyForm: Value) : Value =
    keepsVia arity ready (fun _ -> ValueNone) lazyForm

/// the sequence arguments sit at `seqArgs`
let private keeps (arity: int) (seqArgs: int list) (lazyForm: Value) : Value =
    keepsWhen arity (fun args -> seqArgs |> List.forall (fun i -> isList (List.item i args))) lazyForm

// one eager pass over a list: `each` gives the element to keep, if any
let private eachNow (items: seq<Value>) (each: Value -> Value voption) : Value =
    let out =
        match items with
        | :? System.Collections.Generic.ICollection<Value> as c -> ResizeArray<Value>(c.Count)
        | _ -> ResizeArray<Value>()

    let mutable n = 0

    for x in items do
        n <- n + 1

        // a long list is a boundary now and then [D:repl-interrupt-compute]
        if n &&& 0xFFF = 0 then
            Session.checkCancels ()

        match each x with
        | ValueSome v -> out.Add v
        | ValueNone -> ()

    VSeq(out.ToArray())

/// a member that takes a function and then the sequence, its eager form
/// written as one pass — the commonest three [D:list-type]
let private keepsEach (each: Value -> Value -> Value voption) (lazyForm: Value) : Value =
    keepsVia
        2
        (fun args -> isList (List.item 1 args))
        (fun args ->
            match args with
            | [ f; VSeq items ] when not (maySuspend f) -> ValueSome(eachNow items (each f))
            | _ -> ValueNone)
        lazyForm

/// a member whose result is a list whatever it reads. It runs once, at
/// the call, and waits on nothing: no suspending form, so a flow calls
/// it as any thread does and a function using it stays pure
let private lists (arity: int) (lazyForm: Value) : Value =
    let rec take (left: int) (got: Value list) : Value =
        VBuiltin(fun v ->
            let got = v :: got

            if left = 1 then
                pulledNow (List.rev got |> List.fold apply lazyForm)
            else
                take (left - 1) got)

    take arity []

let private drainValue (flow: Flow) (items: seq<Value>) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let all = awaitFrame flow (drainSuspended flow items)
        VSeq(all :> seq<Value>)
    )

do
    suspDrain <-
        (fun flow v ->
            match v with
            | VSeq items when seqSusp items -> drainValue flow items
            | _ -> null)

    registerAsyncN iterImpl 2 (fun flow args ->
        match args with
        | [ f; VSeq items ] when seqSusp items || maySuspend f -> iterSuspended flow f items
        | _ -> null)

    registerAsyncN foldImpl 3 (fun flow args ->
        match args with
        | [ folder; init; VSeq items ] when seqSusp items || maySuspend folder -> foldSuspended flow folder init items
        | _ -> null)

    registerAsyncN seqLengthImpl 1 (fun flow args ->
        match args with
        | [ VSeq items ] when seqSusp items && (knownCount items).IsNone -> lengthSuspended flow items
        | _ -> null)

    registerAsyncN toListImpl 1 (fun flow args ->
        match args with
        | [ VSeq items ] when seqSusp items -> drainedSuspended flow items id
        | _ -> null)

    registerAsyncN joinImpl 2 (fun flow args ->
        match args with
        | [ sep; VSeq items ] when seqSusp items ->
            drainedSuspended flow items (fun all -> apply (apply joinImpl sep) all)
        | _ -> null)

let private rangeImpl: Value =
    VBuiltin(fun a ->
        VBuiltin(fun s ->
            VBuiltin(fun b ->
                match a, s, b with
                | VInt start, VInt step, VInt stop ->
                    if step = 0L then
                        failwith "range step is zero"

                    VSeq(
                        seq {
                            let mutable i = start
                            let mutable go = if step > 0L then i <= stop else i >= stop

                            let mutable n = 0

                            while go do
                                // a long range is a boundary now and then: a
                                // cut or a REPL ^C stops it [D:repl-interrupt-compute]
                                n <- n + 1

                                if n &&& 0xFFF = 0 then
                                    Session.checkCancels ()

                                yield VInt i
                                let next = i + step
                                // wrap past Int64 boundary = the range is done
                                let wrapped = (step > 0L && next < i) || (step < 0L && next > i)
                                i <- next
                                go <- not wrapped && (if step > 0L then i <= stop else i >= stop)
                        }
                    )
                | _ -> unreachable "the checker rejects non-int range bounds")))

// Data parallelism, not concurrency machinery (see the async
// rejection): eager, input-order results, ceiling-64 degree, first
// worker error rethrown. Output interleaving from piter workers is
// line-atomic and owned by the user, as with any parallel tool.
// the fan-out ceiling [D:tasks-underneath]: 64, stated — well above
// any core count because arms are I/O-bound by domain; the cap keeps
// an unbounded fan-out over 10k items from becoming a fork bomb.
// WEIR_LOG (trace|debug|info|warn|off), read once at startup, and
// Log.setLevel from then on [D:log-set-level]; the level
// changes what is printed, never what the script computes. There is
// deliberately no Log.error: an error silenced by WEIR_LOG=off is the
// one message a user needs — unconditional messages are `printerr`,
// stopping is `fail`; `warn` is the top of the filterable range.

let logLevelNames = [ "trace"; "debug"; "info"; "warn"; "off" ]

let parseLogLevel (s: string) : Result<int, string> =
    // case-insensitive like every env-loaded enum (the skill file's
    // rule: env is the channel where DEBUG/Debug/debug all mean debug)
    let lowered = s.ToLowerInvariant()

    match logLevelNames |> List.tryFindIndex ((=) lowered) with
    | Some i -> Ok i
    | None -> Error $"WEIR_LOG={s}: unknown log level (one of trace|debug|info|warn|off)"

// the default is info: Log.info is useful without ceremony,
// debug/trace are opt-in, WEIR_LOG=off is genuine silence
let mutable private logThreshold = 2

/// the init file's one write [D:repl-init]: #session logLevel goes
/// through parseLogLevel first, so the two spellings cannot diverge
let setLogThreshold (i: int) : unit = logThreshold <- i

/// the current threshold, so a refused init load restores it [D:init-all-or-nothing]
let logThresholdNow () : int = logThreshold

/// read WEIR_LOG once; Program calls this before dispatch so an
/// invalid value is a loud startup error, never a silent fallback
let initLogLevel () : Result<unit, string> =
    match System.Environment.GetEnvironmentVariable "WEIR_LOG" with
    | null
    | "" -> Ok()
    | v -> parseLogLevel v |> Result.map (fun i -> logThreshold <- i)

/// is debug (or trace) enabled? Public so a diagnostic renderer can keep
/// parser-internal detail reachable by weir's own developers without putting
/// it in front of users — the alternative to deleting the capability.
let debugEnabled () : bool = logThreshold <= 1

let private logTint (code: string) (label: string) =
    if Types.Color.onStderr.Value then
        $"\x1b[{code}m{label}\x1b[0m"
    else
        label

let private logAt (level: int) (code: string) (label: string) (msg: string) =
    if level >= logThreshold then
        // the message is data bound for stderr [D:tty-sink-sanitize]
        System.Console.Error.WriteLine(logTint code label + " " + sanitizeIfTty System.Console.IsErrorRedirected msg)


let private parallelCeiling = 64

// the default ceiling is a ladder over nesting depth
// [D:parallel-ladder]: 64 / 8 / 1 — a fan-out inside a worker gets a
// smaller ceiling, and one nested twice runs serially (depth 2 and
// beyond hit the ladder's 1), so the product is <= 512 at any depth
// (two reasonable call sites in different files can no longer compose
// into a width nobody chose). Measured: the 64x8 shape runs 512 arms
// in one round at ~26MB peak RSS (.NET commits thread stacks lazily —
// the 512MB reserve-math worst case does not materialise). An
// explicit `With n` is the author's number and is never reduced —
// nesting pmapWith 64 in pmapWith 64 stays possible and stays the
// author's decision.
let private parallelLadder = [| parallelCeiling; 8; 1 |]

let private defaultParallelCeiling (label: string) (items: Value array) : int =
    let d = Session.parallelDepthNow ()
    let c = parallelLadder[min d (parallelLadder.Length - 1)]

    // said only where the reduced ceiling holds arms back
    // [D:ladder-note-bites]
    if d > 0 && items.Length > c then
        // diagnostics, not a warning: reducing a ceiling changes
        // timing, never meaning (order and first-error-by-input-order
        // are structural) — this line exists for whoever asks why a
        // nested fan-out is slower than they expected
        logAt
            1
            "36"
            "debug"
            $"{label}: nested fan-out (depth {d}) — {items.Length} arms run {c} at a time (the default ceiling is lower inside a parallel arm)"

    c

// the plan-capture refusal for parallel/race combinators
// [D:plan-parallel-refusal]: PlanMode's capture frame is thread-local
// (Eval), so a callback dispatched to a worker thread runs without it
// — a native mutation inside the arm would execute for real while the
// plan reports empty. Refuse on the calling thread (where the frame
// is active) before any Task is scheduled; combinators outside a plan
// are unaffected.
let private refuseParallelInPlan (combinator: string) =
    if PlanMode.active () then
        failwith
            $"'{combinator}' is refused inside 'plan' — its per-worker callbacks run on threads that do not inherit the plan's capture frame, so their effects cannot be captured; run parallel/race combinators outside the plan"

let private startArmWorkers (what: string) (n: int) (worker: int -> Task<int>) (stop: exn -> unit) : Task[] =
    let started = ResizeArray<Task>(n)
    Session.ArmScheduler.Strict <- true

    try
        try
            for w in 0 .. n - 1 do
                // the arm's end is signalled on the thread that ends it, so
                // the join never waits on the runtime's pool — which may
                // have no thread to give at the process/thread limit
                // [D:pipe-threads]
                let ended = TaskCompletionSource<bool>()

                Task.Factory.StartNew(
                    (fun () ->
                        (worker w)
                            .ContinueWith(
                                (fun (t: Task<int>) ->
                                    if t.IsFaulted then
                                        ended.TrySetException t.Exception.InnerExceptions |> ignore
                                    else
                                        ended.TrySetResult true |> ignore),
                                TaskContinuationOptions.ExecuteSynchronously
                            )
                        |> ignore),
                    System.Threading.CancellationToken.None,
                    TaskCreationOptions.None,
                    Session.armScheduler
                )
                |> ignore

                started.Add ended.Task
        with :? TaskSchedulerException ->
            stop (Session.threadLimitError what)
    finally
        Session.ArmScheduler.Strict <- false

    started.ToArray()

let private runParallelWith (degree: int) (f: Value) (items: seq<Value>) : Value array =
    if degree < 1 then
        failwith $"parallel degree must be at least 1, got {degree}"

    let arr = Seq.toArray items
    let out = Array.zeroCreate arr.Length
    // fork the ambient session: workers inherit the parent cwd; cd inside
    // a worker is worker-local and dies at the join
    let parentCwd = Session.Cwd()
    let parentEnv = Session.envOverlay ()
    // arms block (child waits, sleeps, network) — LongRunning gives
    // each active worker a dedicated thread, sidestepping the pool's
    // slow injection heuristic; the ceiling is resource protection,
    // not CPU sizing [D:tasks-underneath]
    let workers = min degree (max 1 arr.Length)
    let mutable next = -1
    let errors = System.Collections.Concurrent.ConcurrentDictionary<int, exn>()
    // an arm's raise is blamed where the arm raised [D:runtime-position];
    // an arm that raises before evaluating anything falls back to the call
    let callNode = RunPos.Current

    // `exit n` in an arm stops the fan-out as it ends a race
    // [D:fanout-exit]: no new arm, the in-flight ones cut (their children
    // killed by their group) and joined, then the exit — never ranked
    // with the arms' errors
    let mutable exited: exn = null
    // this fan-out's node [D:scope-tree]: each arm runs in a node under it;
    // a cut of an enclosing race, fan-out or serve scope reaches it, so it
    // takes no new arm then [D:fanout-exit]
    let fanNode = Session.openNode (Session.currentNode ()) Session.NodeKind.Fan

    let stop (e: exn) =
        if isNull (System.Threading.Interlocked.CompareExchange(&exited, e, null)) then
            // the in-flight arms' children die with the cut [D:fanout-exit]
            Session.cutNode fanNode 1 Session.CutReason.FanExit true

    let work (w: int) : Task<int> =
        Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
            // a teardown stops new arms [D:teardown-stops-arms] and cuts the
            // in-flight ones at their next boundary [D:teardown-joins-arms]; a
            // REPL ^C stops them too [D:repl-interrupt-fanout]
            let take () =
                if
                    Session.stopTakingArms ()
                    || Session.interruptRequested ()
                    || not (isNull (System.Threading.Volatile.Read &exited))
                    || Session.isCut fanNode
                then
                    arr.Length
                else
                    System.Threading.Interlocked.Increment &next

            // one node per worker [D:scope-tree]: a fan-out's arms are only
            // ever cut together (the fan-out's own cut, or one reaching it), so
            // the worker's items share it — no node per item. An exit landing
            // as the worker starts opens it cut, its children killed as they
            // register
            let home = Session.currentNode ()
            let armNode = Session.openNode fanNode Session.NodeKind.Arm
            Session.setCurrentNode armNode
            let flow = Flow()

            try
                let mutable i = take ()

                while i < arr.Length do
                    Session.enterWorker parentCwd parentEnv
                    Session.setArmPosition (i + 1) arr.Length
                    RunPos.Current <- callNode

                    try
                        try
                            let r = awaitFrame flow (applyAsync flow f arr[i])
                            out[i] <- r
                        with
                        | :? ExitRequest as e -> stop e
                        | e ->
                            pinOnThread e
                            // every arm still runs (data parallelism does not
                            // half-finish); the first error by input order
                            // rethrows after the join
                            errors[i] <- e
                    finally
                        Session.exitWorker ()

                    i <- take ()
            finally
                Session.setCurrentNode home
                Session.closeNode armNode

            0
        )

    // arms are one level deeper [D:parallel-ladder]: set before
    // StartNew so the workers capture depth+1, restored after the join
    let depth = Session.parallelDepthNow ()
    Session.setParallelDepth (depth + 1)

    try
        use _ =
            Session.armScheduler.WatchRefusals(fun () -> stop (Session.threadLimitError "a pmap arm"))

        let tasks = startArmWorkers "a pmap arm" workers work (fun e -> stop e)

        Session.waitTask (Task.WhenAll(tasks: Task[]))
    finally
        Session.setParallelDepth depth
        Session.closeNode fanNode

    // arms skipped by a teardown leave no result: the fan-out ends with
    // the teardown's code, never a partial array [D:teardown-stops-arms]
    if Session.stopTakingArms () then
        raise (ExitRequest(Session.teardownRequested ()))

    // an arm whose child died of the ^C is the interrupt, not a failure
    // [D:repl-interrupt-fanout]
    Session.checkInterrupted ()

    match exited with
    | null -> ()
    | e -> System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e).Throw()

    // an enclosing cut (a fan-out's exit, a race, the serve cut) stopped
    // this one: never a partial result
    if Session.isCut fanNode then
        raise (Session.Cancelled())

    if not errors.IsEmpty then
        raise errors[Seq.min errors.Keys]

    out

// the race [D:seq-pfirst]: the first success wins; losers' spawned
// process trees are killed with their nodes, so their failures are
// swallowed by construction. Losers are cancelled cooperatively
// [D:pfirst-join]: the race's token stops each at its next boundary
// (a builtin call, spawn, sleep, Http send), and the race joins every
// arm before returning — after pfirst returns no loser effect runs. A
// pure-compute loser holds the return until it reaches a boundary or
// ends. `exit n` (or a REPL ^C) in an arm ends the race with that raise.
// All-failed rethrows the first error by input order; empty input raises.
let private runRaceWith (degree: int) (f: Value) (items: seq<Value>) : Value =
    if degree < 1 then
        failwith $"parallel degree must be at least 1, got {degree}"

    let arr = Seq.toArray items

    if arr.Length = 0 then
        failwith "pfirst: empty sequence — a race needs at least one arm; guard with Seq.isEmpty"

    let parentCwd = Session.Cwd()
    let parentEnv = Session.envOverlay ()
    let mutable won = 0
    let mutable failedCount = 0
    let errors = System.Collections.Concurrent.ConcurrentDictionary<int, exn>()

    let outcome =
        TaskCompletionSource<Value>(TaskCreationOptions.RunContinuationsAsynchronously)

    let workers = min degree arr.Length
    let mutable next = -1
    // this race's node [D:scope-tree]: each arm runs in a node under it
    let raceNode = Session.openNode (Session.currentNode ()) Session.NodeKind.Race
    // blamed where the arm raised, as in runParallelWith
    let callNode = RunPos.Current

    // the first outcome ends the race: it takes no new arm, and every
    // other arm is cut, its children killed
    let settle (mine: Session.Node) (set: unit -> unit) =
        if System.Threading.Interlocked.CompareExchange(&won, 1, 0) = 0 then
            Session.closeToArms raceNode |> ignore

            for other in Session.nodeKids raceNode do
                if not (obj.ReferenceEquals(other, mine)) then
                    Session.cutNode other 1 Session.CutReason.RaceLost true

            set ()

    let work (_: int) : Task<int> =
        Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
            let home = Session.currentNode ()
            let flow = Flow()
            let mutable i = System.Threading.Interlocked.Increment &next

            while i < arr.Length
                  && System.Threading.Volatile.Read &won = 0
                  && not (Session.isCut raceNode)
                  && not (Session.stopTakingArms ())
                  && not (Session.interruptRequested ()) do
                Session.enterWorker parentCwd parentEnv
                Session.setArmPosition (i + 1) arr.Length
                // null once the race was won meanwhile: the arm never starts
                let armNode = Session.tryOpenArm raceNode

                if not (isNull armNode) then
                    Session.setCurrentNode armNode
                    RunPos.Current <- callNode

                try
                    try
                        if not (isNull armNode) then
                            let v = awaitFrame flow (applyAsync flow f arr[i])
                            settle armNode (fun () -> outcome.TrySetResult v |> ignore)
                    with
                    | :? Session.Cancelled -> ()
                    | e when (e :? ExitRequest) || (e :? Session.Interrupted) ->
                        let ex = e
                        settle armNode (fun () -> outcome.TrySetException ex |> ignore)
                    | e ->
                        pinOnThread e
                        errors[i] <- e

                        if System.Threading.Interlocked.Increment &failedCount = arr.Length then
                            outcome.TrySetException errors[Seq.min errors.Keys] |> ignore
                finally
                    Session.setCurrentNode home

                    if not (isNull armNode) then
                        Session.closeNode armNode

                    Session.exitWorker ()

                i <- System.Threading.Interlocked.Increment &next

            0
        )

    try
        (fun () ->
            // arms are one level deeper [D:parallel-ladder]
            let depth = Session.parallelDepthNow ()
            Session.setParallelDepth (depth + 1)

            use _ =
                Session.armScheduler.WatchRefusals(fun () ->
                    settle null (fun () -> outcome.TrySetException(Session.threadLimitError "a pfirst arm") |> ignore))

            let tasks =
                try
                    startArmWorkers "a pfirst arm" workers work (fun e ->
                        settle null (fun () -> outcome.TrySetException e |> ignore))
                finally
                    Session.setParallelDepth depth

            let all = Task.WhenAll(tasks: Task[])

            try
                // the losers join before the race returns [D:pfirst-join],
                // under a teardown too [D:teardown-joins-arms]
                Session.waitTask all

                // every arm stopped without an outcome: an enclosing race
                // cancelled this one
                if not outcome.Task.IsCompleted then
                    Session.checkInterrupted ()
                    raise (Session.Cancelled())

                // every arm failed under a ^C: the interrupt [D:repl-interrupt-fanout]
                if outcome.Task.IsFaulted then
                    Session.checkInterrupted ()

                outcome.Task.Result
            with :? System.AggregateException as ae when ae.InnerExceptions.Count = 1 ->
                raise ae.InnerExceptions[0]) ()
    finally
        Session.closeNode raceNode

let private pfirstImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                refuseParallelInPlan "pfirst"
                let arr = Seq.toArray items
                runRaceWith (defaultParallelCeiling "pfirst" arr) f arr
            | v -> unreachable $"the checker rejects 'pfirst' on {formatValue v}"))

let private pfirstWithImpl: Value =
    VBuiltin(fun nv ->
        VBuiltin(fun f ->
            VBuiltin(fun s ->
                match nv, s with
                | VInt n, VSeq items ->
                    refuseParallelInPlan "pfirstWith"
                    runRaceWith (toIntArg "pfirstWith" Amount n) f items
                | v, _ -> unreachable $"the checker rejects 'pfirstWith' on {formatValue v}")))

let private pmapImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                refuseParallelInPlan "pmap"
                let arr = Seq.toArray items
                VSeq(runParallelWith (defaultParallelCeiling "pmap" arr) f arr :> seq<Value>)
            | v -> unreachable $"the checker rejects 'pmap' on {formatValue v}"))

let private pmapWithImpl: Value =
    VBuiltin(fun nv ->
        VBuiltin(fun f ->
            VBuiltin(fun s ->
                match nv, s with
                | VInt n, VSeq items ->
                    refuseParallelInPlan "pmapWith"
                    VSeq(runParallelWith (toIntArg "pmapWith" Amount n) f items :> seq<Value>)
                | v, _ -> unreachable $"the checker rejects 'pmapWith' on {formatValue v}")))

let private piterWithImpl: Value =
    VBuiltin(fun nv ->
        VBuiltin(fun f ->
            VBuiltin(fun s ->
                match nv, s with
                | VInt n, VSeq items ->
                    refuseParallelInPlan "piterWith"
                    runParallelWith (toIntArg "piterWith" Amount n) f items |> ignore
                    VUnit
                | v, _ -> unreachable $"the checker rejects 'piterWith' on {formatValue v}")))

// one body for `Seq.piter` and its `pfor` sugar [D:pfor]; the label only
// names the spelling the user wrote in a refusal or a log line
let private piterAs (label: string) : Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                refuseParallelInPlan label
                let arr = Seq.toArray items
                runParallelWith (defaultParallelCeiling label arr) f arr |> ignore
                VUnit
            | v -> unreachable $"the checker rejects '{label}' on {formatValue v}"))

let private piterImpl: Value = piterAs "piter"

let private pforImpl: Value = piterAs "pfor"

let private boolOf (pred: Value) (v: Value) : bool =
    match apply pred v with
    | VBool b -> b
    | r -> unreachable $"the checker rejects a non-bool predicate: {formatValue r}"

let private existsImpl: Value =
    VBuiltin(fun pred ->
        VBuiltin(fun s ->
            match s with
            | VSeq items -> VBool(Seq.exists (boolOf pred) items)
            | v -> unreachable $"the checker rejects 'exists' on {formatValue v}"))

let private forallImpl: Value =
    VBuiltin(fun pred ->
        VBuiltin(fun s ->
            match s with
            | VSeq items -> VBool(Seq.forall (boolOf pred) items)
            | v -> unreachable $"the checker rejects 'forall' on {formatValue v}"))

let private containsImpl: Value =
    VBuiltin(fun needle ->
        VBuiltin(fun s ->
            match s with
            | VSeq items -> VBool(items |> Seq.exists (fun v -> v = needle))
            | v -> unreachable $"the checker rejects 'contains' on {formatValue v}"))

// Seq.equal [D:port-members]: element-wise, length-sensitive, Eq on the
// elements (Seq.contains's constraint mirrored). Lockstep enumeration
// short-circuits at the first mismatch and never pulls beyond need —
// the honest spelling of what a lossy join-then-compare approximates.
let private seqEqualImpl: Value =
    VBuiltin(fun a ->
        VBuiltin(fun b ->
            match a, b with
            | VSeq xs, VSeq ys ->
                use ex = xs.GetEnumerator()
                use ey = ys.GetEnumerator()

                let rec go () =
                    let mx, my = ex.MoveNext(), ey.MoveNext()

                    if mx <> my then false
                    elif not mx then true
                    elif ex.Current = ey.Current then go ()
                    else false

                VBool(go ())
            | v, _ -> unreachable $"the checker rejects 'Seq.equal' on {formatValue v}"))

// Seq.distinct [D:seq-distinct]: lazy, first-occurrence-wins,
// remembers only what it has yielded; equality is the checker-vetted
// structural `=` (Eq-constrained — functions/seqs rejected at use),
// hashed like distinctBy [D:value-hash]
let private distinctImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            staged items (fun () ->
                let seen = System.Collections.Generic.HashSet<Value>(HashIdentity.Structural)
                stage (fun x -> if seen.Add x then Emit x else Skip))
        | v -> unreachable $"the checker rejects 'distinct' on {formatValue v}")

// weir owns its runtime messages [D:message-ownership]: FSharp.Core's
// text for these two is a composite template whose {0} is the generic
// "insufficient elements" sentence, so the raw form reads as a spliced
// fragment. Same wrapping the empty-seq family already has.
let private itemImpl: Value =
    VBuiltin(fun n ->
        VBuiltin(fun s ->
            match n, s with
            | VInt i, VSeq items ->
                if i < 0L then
                    failwith $"item: negative index {i}"
                else
                    match items with
                    | Indexed l ->
                        if i < int64 l.Count then
                            l[toIntArg "item" Position i]
                        else
                            failwith $"item: no element at index {i}"
                    | _ ->
                        match items |> Seq.tryItem (toIntArg "item" Position i) with
                        | Some v -> v
                        | None -> failwith $"item: no element at index {i}"
            | _ -> unreachable "the checker rejects 'item' on these arguments"))

// `xs[^n]` [D:range-slicing]: the element n from the end (`^1` is the
// last), F#'s rule — `^0` is past the end. Needs the length, so it forces
// the seq (as Seq.last does); out of range names the `^n` and the length.
let private itemFromEndImpl: Value =
    VBuiltin(fun n ->
        VBuiltin(fun s ->
            match n, s with
            | VInt i, VSeq items ->
                let arr =
                    match items with
                    | Indexed l -> l
                    | _ -> Seq.toArray items :> System.Collections.Generic.IList<Value>

                if i < 1L || i > int64 arr.Count then
                    failwith $"item: index ^{i} is out of range for length {arr.Count}"
                else
                    arr[arr.Count - toIntArg "item" Position i]
            | _ -> unreachable "the checker rejects a from-end index on these arguments"))

let private tryItemImpl: Value =
    VBuiltin(fun n ->
        VBuiltin(fun s ->
            match n, s with
            | VInt i, VSeq(Indexed l) ->
                if i >= 0L && i < int64 l.Count then
                    VUnion("Some", Some l[toIntArg "tryItem" Position i])
                else
                    VUnion("None", None)
            // no element stands at an index below zero or past what a seq is
            // counted in: said at once, where a count that could never reach
            // the index walked the seq to its end — which a seq need not have
            // [D:seq-str-bounded]
            | VInt i, VSeq _ when i < 0L || i > int64 System.Int32.MaxValue -> VUnion("None", None)
            | VInt i, VSeq items -> items |> Seq.tryItem (toIntArg "tryItem" Position i) |> vOpt
            | _ -> unreachable "the checker rejects 'tryItem' on these arguments"))

let private skipImpl: Value =
    VBuiltin(fun n ->
        VBuiltin(fun s ->
            match n, s with
            | VInt i, VSeq _ when i < 0L -> failwith $"skip: the count must be non-negative; got {i}"
            | VInt i, VSeq items ->
                // still lazy [D:message-ownership]: the count is checked as
                // the seq is walked, not by probing its length up front
                staged items (fun () ->
                    let seen = ref 0L

                    {
                        Step =
                            fun x ->
                                let keep = seen.Value >= i
                                seen.Value <- seen.Value + 1L
                                if keep then Emit x else Skip
                        StepAsync = Unchecked.defaultof<_>
                        Prefix = []
                        Finish =
                            fun () ->
                                if seen.Value < i then
                                    failwith $"skip: fewer than {i} elements to skip (the seq had {seen.Value})"

                                []
                    })
            | _ -> unreachable "the checker rejects 'skip' on these arguments"))


// ---- the Seq-gaps cohort [D:seq-gaps] ------------------------------

// lazy, F#'s collect (flatMap elsewhere)
let private collectImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items when maySuspend f ->
                stagedCalling f items (fun _ r ->
                    match r with
                    | VSeq inner -> Splice inner
                    | v -> unreachable $"the checker guarantees a seq-yielding mapper, got {formatValue v}")
            | VSeq items ->
                staged items (fun () ->
                    stage (fun x ->
                        match apply f x with
                        | VSeq inner -> Splice inner
                        | v -> unreachable $"the checker guarantees a seq-yielding mapper, got {formatValue v}"))
            | v -> unreachable $"the checker rejects 'collect' on {formatValue v}"))

let private concatImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            staged items (fun () ->
                stage (fun x ->
                    match x with
                    | VSeq inner -> Splice inner
                    | v -> unreachable $"the checker rejects concatenating {formatValue v}"))
        | v -> unreachable $"the checker rejects 'concat' on {formatValue v}")

// find/tryFind: the X/tryX pair completed — X asserts, tryX asks
let private findImpl: Value =
    VBuiltin(fun pred ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                match items |> Seq.tryFind (fun x -> apply pred x = VBool true) with
                | Some x -> x
                | None -> failwith "find: no matching element"
            | v -> unreachable $"the checker rejects 'find' on {formatValue v}"))

let private indexedImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            staged items (fun () ->
                let i = ref -1L

                stage (fun x ->
                    i.Value <- i.Value + 1L
                    Emit(VTuple [ VInt i.Value; x ])))
        | v -> unreachable $"the checker rejects 'indexed' on {formatValue v}")

// forcing: reversal needs the whole input (named in when-do-I-force)
let private revImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items -> VSeq(delayedSeq items (fun items -> items |> List.ofSeq |> List.rev :> seq<Value>))
        | v -> unreachable $"the checker rejects 'rev' on {formatValue v}")

let private chunkImpl: Value =
    VBuiltin(fun nV ->
        VBuiltin(fun s ->
            match nV, s with
            | VInt n, VSeq items ->
                if n <= 0L then
                    failwith $"chunkBySize: the chunk size must be positive; got {n}"
                else
                    // a growing buffer, not Seq.chunkBySize: that one
                    // preallocates n slots, so a large n failed in .NET's words
                    let size = toIntArg "chunkBySize" Amount n

                    staged items (fun () ->
                        let buf = ResizeArray<Value>()

                        {
                            Step =
                                fun x ->
                                    buf.Add x

                                    if buf.Count = size then
                                        let chunk = VSeq(buf.ToArray() :> seq<Value>)
                                        buf.Clear()
                                        Emit chunk
                                    else
                                        Skip
                            StepAsync = Unchecked.defaultof<_>
                            Prefix = []
                            Finish =
                                fun () ->
                                    if buf.Count > 0 then
                                        [ VSeq(buf.ToArray() :> seq<Value>) ]
                                    else
                                        []
                        })
            | v, _ -> unreachable $"the checker rejects 'chunkBySize' on {formatValue v}"))

// blocks between marker elements [D:seq-split-when]: the marker is
// dropped, an empty block is not a block
let private splitWhenImpl: Value =
    VBuiltin(fun pred ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                let susp = maySuspend pred

                stagedWith susp items (fun () ->
                    let buf = ResizeArray<Value>()

                    let k (x: Value) (r: Value) : Step =
                        match r with
                        | VBool true when buf.Count > 0 ->
                            let block = VSeq(buf.ToArray() :> seq<Value>)
                            buf.Clear()
                            Emit block
                        | VBool true -> Skip
                        | VBool false ->
                            buf.Add x
                            Skip
                        | v -> unreachable $"the checker rejects a non-bool predicate result: {formatValue v}"

                    let st =
                        if susp then
                            stageCalling (fun () -> pred) k
                        else
                            stage (fun x -> k x (apply pred x))

                    {
                        st with
                            Finish =
                                fun () ->
                                    if buf.Count > 0 then
                                        [ VSeq(buf.ToArray() :> seq<Value>) ]
                                    else
                                        []
                    })
            | v -> unreachable $"the checker rejects 'splitWhen' on {formatValue v}"))

let private takeWhileImpl: Value =
    VBuiltin(fun pred ->
        VBuiltin(fun s ->
            match s with
            | VSeq items when maySuspend pred ->
                stagedCalling pred items (fun x r -> if r = VBool true then Emit x else Stop)
            | VSeq items ->
                staged items (fun () -> stage (fun x -> if apply pred x = VBool true then Emit x else Stop))
            | v -> unreachable $"the checker rejects 'takeWhile' on {formatValue v}"))

let private skipWhileImpl: Value =
    VBuiltin(fun pred ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                staged items (fun () ->
                    let skipping = ref true

                    stage (fun x ->
                        if skipping.Value && apply pred x = VBool true then
                            Skip
                        else
                            skipping.Value <- false
                            Emit x))
            | v -> unreachable $"the checker rejects 'skipWhile' on {formatValue v}"))

// counts by projected key, first-seen key order; forces on first pull
let private countByImpl: Value =
    VBuiltin(fun keyf ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                VSeq(
                    delayedSeq items (fun items ->
                        items
                        |> Seq.countBy (apply keyf)
                        |> Seq.map (fun (k, n) -> VTuple [ k; VInt(int64 n) ]))
                )
            | v -> unreachable $"the checker rejects 'countBy' on {formatValue v}"))

let private distinctByImpl: Value =
    VBuiltin(fun keyf ->
        VBuiltin(fun s ->
            match s with
            | VSeq items when maySuspend keyf ->
                stagedWith true items (fun () ->
                    let seen = System.Collections.Generic.HashSet<Value>(HashIdentity.Structural)
                    stageCalling (fun () -> keyf) (fun x r -> if seen.Add r then Emit x else Skip))
            | VSeq items ->
                staged items (fun () ->
                    let seen = System.Collections.Generic.HashSet<Value>(HashIdentity.Structural)
                    stage (fun x -> if seen.Add(apply keyf x) then Emit x else Skip))
            | v -> unreachable $"the checker rejects 'distinctBy' on {formatValue v}"))

let private reduceOpt (folder: Value) (items: seq<Value>) : Value voption =
    let mutable acc = ValueNone

    for x in items do
        acc <-
            match acc with
            | ValueNone -> ValueSome x
            | ValueSome a -> ValueSome(apply2 folder a x)

    acc

// fold without a seed: the first element is the accumulator (raises on
// empty — the head message shape)
let private reduceImpl: Value =
    VBuiltin(fun folder ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                match reduceOpt folder items with
                | ValueSome a -> a
                | ValueNone -> failwith "reduce: empty sequence"
            | v -> unreachable $"the checker rejects 'reduce' on {formatValue v}"))

// reduce's Option twin [D:try-convention]: reduce on an empty sequence
// is genuinely undefined (no seed), so None is the honest answer where
// reduce raises
let private tryReduceImpl: Value =
    VBuiltin(fun folder ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                match reduceOpt folder items with
                | ValueSome a -> vSome a
                | ValueNone -> vNone
            | v -> unreachable $"the checker rejects 'tryReduce' on {formatValue v}"))

// fold with intermediates, initial state first (F# semantics); lazy
let private scanImpl: Value =
    VBuiltin(fun folder ->
        VBuiltin(fun init ->
            VBuiltin(fun s ->
                match s with
                | VSeq items when maySuspend folder ->
                    stagedWith true items (fun () ->
                        let acc = ref init

                        {
                            stageCalling (fun () -> apply folder acc.Value) (fun _ r ->
                                acc.Value <- r
                                Emit r) with
                                Prefix = [ init ]
                        })
                | VSeq items ->
                    staged items (fun () ->
                        let acc = ref init

                        {
                            Step =
                                fun x ->
                                    acc.Value <- apply2 folder acc.Value x
                                    Emit acc.Value
                            StepAsync = Unchecked.defaultof<_>
                            Prefix = [ init ]
                            Finish = fun () -> []
                        })
                | v -> unreachable $"the checker rejects 'scan' on {formatValue v}")))

let private pickerOf (f: Value) (x: Value) : Value option =
    match apply f x with
    | VUnion("Some", Some v) -> Some v
    | VUnion("None", None) -> None
    | v -> unreachable $"the checker guarantees an Option picker, got {formatValue v}"

let private tryPickImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items -> vOpt (Seq.tryPick (pickerOf f) items)
            | v -> unreachable $"the checker rejects 'tryPick' on {formatValue v}"))

let private pickImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                match Seq.tryPick (pickerOf f) items with
                | Some v -> v
                | None -> failwith "pick: no matching element"
            | v -> unreachable $"the checker rejects 'pick' on {formatValue v}"))

// set difference, F#'s argument order: the exclusions first, the
// source last (data-last holds) — the exclusion set materializes on
// the first pull, the source streams
let private exceptImpl: Value =
    VBuiltin(fun excl ->
        VBuiltin(fun s ->
            match excl, s with
            | VSeq ex, VSeq items ->
                staged items (fun () ->
                    let seen = System.Collections.Generic.HashSet<Value>(ex, HashIdentity.Structural)
                    stage (fun x -> if seen.Add x then Emit x else Skip))
            | v, _ -> unreachable $"the checker rejects 'except' on {formatValue v}"))

let private replicateImpl: Value =
    VBuiltin(fun nV ->
        VBuiltin(fun x ->
            match nV with
            | VInt n ->
                if n < 0L then
                    failwith $"replicate: the count must be non-negative; got {n}"
                else
                    VSeq(Seq.replicate (toIntArg "replicate" Amount n) x)
            | v -> unreachable $"the checker rejects 'replicate' on {formatValue v}"))

// max/min and the By twins: Ord-constrained, raise on empty (the head
// message shape); one strict pass, no sort
let private extremumImpl (name: string) (better: int -> bool) : Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            let mutable best = ValueNone

            for x in items do
                best <-
                    match best with
                    | ValueNone -> ValueSome x
                    | ValueSome b ->
                        if better (orderCompare name x b) then
                            ValueSome x
                        else
                            ValueSome b

            match best with
            | ValueSome b -> b
            | ValueNone -> failwith $"{name}: empty sequence"
        | v -> unreachable $"the checker rejects '{name}' on {formatValue v}")

let private extremumByImpl (name: string) (better: int -> bool) : Value =
    VBuiltin(fun keyf ->
        VBuiltin(fun s ->
            match s with
            | VSeq items ->
                let mutable best = ValueNone

                for x in items do
                    let k = apply keyf x

                    best <-
                        match best with
                        | ValueNone -> ValueSome(x, k)
                        | ValueSome(bx, bk) ->
                            if better (orderCompare name k bk) then
                                ValueSome(x, k)
                            else
                                ValueSome(bx, bk)

                match best with
                | ValueSome(bx, _) -> bx
                | ValueNone -> failwith $"{name}: empty sequence"
            | v -> unreachable $"the checker rejects '{name}' on {formatValue v}"))

// key-less sort: Ord on the elements themselves; forces on first pull
let private sortPlainImpl (name: string) (flip: bool) : Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            VSeq(
                delayedSeq items (fun items ->
                    items
                    |> Seq.sortWith (fun a b ->
                        if flip then
                            orderCompare name b a
                        else
                            orderCompare name a b))
            )
        | v -> unreachable $"the checker rejects '{name}' on {formatValue v}")

// the mean of ints is a float — what floats were added for; empty
// raises (absence is Option's job, and 0 would be a guess)
let private averageImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            let mutable total = 0L
            let mutable count = 0L

            for x in items do
                match x with
                | VInt n ->
                    (try
                        total <- Checked.(+) total n
                     with :? System.OverflowException ->
                         failwith "integer overflow in average")

                    count <- count + 1L
                | v -> unreachable $"the checker rejects averaging {formatValue v}"

            if count = 0L then
                failwith "average: empty sequence"
            else
                VFloat(float total / float count)
        | v -> unreachable $"the checker rejects 'average' on {formatValue v}")

// Seq.sum and Seq.average over the other additive types
// [D:seq-sum-additive]: the checker names the element type's own
// implementation, so an empty sequence still sums to that type's zero
let private typedSumImpl (name: string) (get: Value -> int64) (mk: int64 -> Value) : Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            let mutable total = 0L

            for x in items do
                try
                    total <- Checked.(+) total (get x)
                with :? System.OverflowException ->
                    failwith $"{name}: overflow"

            mk total
        | v -> unreachable $"the checker rejects '{name}' on {formatValue v}")

let private typedAverageImpl (name: string) (get: Value -> int64) (mk: int64 -> Value) : Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            let mutable total = 0L
            let mutable count = 0L

            for x in items do
                (try
                    total <- Checked.(+) total (get x)
                 with :? System.OverflowException ->
                     failwith $"{name}: overflow")

                count <- count + 1L

            if count = 0L then
                failwith $"{name}: empty sequence"
            else
                mk (total / count)
        | v -> unreachable $"the checker rejects '{name}' on {formatValue v}")

let private floatSumImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            let total =
                items
                |> Seq.fold
                    (fun acc v ->
                        match v with
                        | VFloat f -> acc + f
                        | v -> unreachable $"the checker rejects summing {formatValue v}")
                    0.0

            if System.Double.IsFinite total then
                VFloat total
            else
                failwith "sum: the sum is not finite"
        | v -> unreachable $"the checker rejects 'sum' on {formatValue v}")

let private floatAverageImpl: Value =
    VBuiltin(fun s ->
        match s with
        | VSeq items ->
            let mutable total = 0.0
            let mutable count = 0L

            for x in items do
                match x with
                | VFloat f ->
                    total <- total + f
                    count <- count + 1L
                | v -> unreachable $"the checker rejects averaging {formatValue v}"

            if count = 0L then
                failwith "average: empty sequence"
            elif System.Double.IsFinite(total / float count) then
                VFloat(total / float count)
            else
                failwith "average: the mean is not finite"
        | v -> unreachable $"the checker rejects 'average' on {formatValue v}")

let private sizeOf (v: Value) : int64 =
    match v with
    | VSize b -> b
    | v -> unreachable $"the checker rejects summing {formatValue v}"

let private durOf (v: Value) : int64 =
    match v with
    | VDur d -> d
    | v -> unreachable $"the checker rejects summing {formatValue v}"

// the implementation the checker names for each element type
// [D:seq-sum-additive]; a Size or Duration mean truncates to the whole
// base unit (bytes, milliseconds)
let private additiveImpls: Map<string, Ty * Value> =
    Map [
        "|seqSumFloat", (TFun(TSeq TFloat, TFloat), floatSumImpl)
        "|seqSumSize", (TFun(TSeq TSize, TSize), typedSumImpl "sum" sizeOf VSize)
        "|seqSumDuration", (TFun(TSeq TDur, TDur), typedSumImpl "sum" durOf VDur)
        "|seqAverageFloat", (TFun(TSeq TFloat, TFloat), floatAverageImpl)
        "|seqAverageSize", (TFun(TSeq TSize, TSize), typedAverageImpl "average" sizeOf VSize)
        "|seqAverageDuration", (TFun(TSeq TDur, TDur), typedAverageImpl "average" durOf VDur)
    ]

let private prefixSuspended (flow: Flow) (items: seq<Value>) (n: int) (finish: Value -> Value) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)
        let got = ResizeArray<Value>()

        try
            while got.Count < n
                  && (let more = pullNext flow e
                      more) do
                got.Add e.Current
        finally
            (e :> System.IDisposable).Dispose()

        finish (VSeq(got.ToArray() :> seq<Value>))
    )

let private probeSuspended
    (flow: Flow)
    (f: Value)
    (items: seq<Value>)
    (stop: Value -> bool)
    (finish: Value -> Value -> Value)
    : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)
        // constant memory, as the blocking form: only the element the
        // probe stopped at and its answer are kept, and the blocking
        // form, handed that one element (or none), answers as it would
        // over the whole prefix
        let mutable prefix: Value[] = Array.empty
        let mutable answer = VUnit

        try
            let mutable go = true

            while go do
                let more = pullNext flow e

                if more then
                    let x = e.Current
                    let r = awaitFrame flow (applyAsync flow f x)

                    if stop r then
                        prefix <- [| x |]
                        answer <- r
                        go <- false
                else
                    go <- false
        finally
            (e :> System.IDisposable).Dispose()

        finish (VBuiltin(fun _ -> answer)) (VSeq(prefix :> seq<Value>))
    )

// a terminal that reads to the end but holds one value (sum, last, max,
// reduce) keeps the blocking form's constant memory on a flow: the source
// is folded a bounded chunk at a time through that form, the value so far
// leading the next chunk. `carry` takes that value out of a result (an
// Option-returning terminal carries its payload)
let private chunkedSuspended
    (flow: Flow)
    (items: seq<Value>)
    (fold: Value -> Value)
    (carry: Value -> Value voption)
    : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let e = new ChainEnumerator(chainOf items)
        let chunk = ResizeArray<Value>()
        let mutable result = VUnit
        let mutable folded = false

        try
            let mutable go = true

            while go do
                let more = pullNext flow e

                if more then
                    chunk.Add e.Current

                if chunk.Count >= 4096 || (not more && (chunk.Count > 0 || not folded)) then
                    result <- fold (VSeq(chunk.ToArray() :> seq<Value>))
                    folded <- true
                    chunk.Clear()

                    match carry result with
                    | ValueSome v -> chunk.Add v
                    | ValueNone -> ()

                    if not more then
                        chunk.Clear()

                if not more then
                    go <- false
        finally
            (e :> System.IDisposable).Dispose()

        result
    )

let private carryWhole (r: Value) : Value voption = ValueSome r

let private carrySome (r: Value) : Value voption =
    match r with
    | VUnion("Some", Some v) -> ValueSome v
    | _ -> ValueNone

let private folds (carry: Value -> Value voption) (impl: Value) : Value =
    registerAsyncN impl 1 (fun flow args ->
        match args with
        | [ VSeq items ] when seqSusp items -> chunkedSuspended flow items (fun c -> apply impl c) carry
        | _ -> null)

    impl

let private foldsAfter (carry: Value -> Value voption) (impl: Value) : Value =
    registerAsyncN impl 2 (fun flow args ->
        match args with
        | [ f; VSeq items ] when seqSusp items -> chunkedSuspended flow items (fun c -> apply (apply impl f) c) carry
        | _ -> null)

    impl

// a consumer that holds its whole input in the blocking form too (a file's
// content is assembled before it is written) drains it on the flow
let private drainsAfter (impl: Value) : Value =
    registerAsyncN impl 2 (fun flow args ->
        match args with
        | [ f; VSeq items ] when seqSusp items -> drainedSuspended flow items (fun all -> apply (apply impl f) all)
        | _ -> null)

    impl

let private takesPrefix (n: int) (impl: Value) : unit =
    registerAsyncN impl 1 (fun flow args ->
        match args with
        | [ VSeq items ] when seqSusp items -> prefixSuspended flow items n (fun got -> apply impl got)
        | _ -> null)

let private probes (stop: Value -> bool) (impl: Value) : unit =
    registerAsyncN impl 2 (fun flow args ->
        match args with
        | [ f; VSeq items ] when seqSusp items || maySuspend f ->
            probeSuspended flow f items stop (fun replay got -> apply (apply impl replay) got)
        | _ -> null)

do
    for impl in [ sumImpl; lastImpl ] do
        folds carryWhole impl |> ignore

    folds carrySome tryLastImpl |> ignore
    foldsAfter carryWhole reduceImpl |> ignore
    foldsAfter carrySome tryReduceImpl |> ignore

    for impl in [ headImpl; tryHeadImpl; isEmptyImpl ] do
        takesPrefix 1 impl

    for impl in [ exactlyOneImpl; tryExactlyOneImpl ] do
        takesPrefix 2 impl

    for impl in [ itemImpl; tryItemImpl ] do
        registerAsyncN impl 2 (fun flow args ->
            match args with
            | [ VInt i; VSeq items ] when seqSusp items && i >= 0L && i < 1_000_000L ->
                prefixSuspended flow items (toIntArg "item" Position i + 1) (fun got ->
                    apply (apply impl (VInt i)) got)
            | _ -> null)

    let isTrue (v: Value) = (v = VBool true)
    let isFalse (v: Value) = (v = VBool false)

    let isSome (v: Value) =
        match v with
        | VUnion("Some", _) -> true
        | _ -> false

    for impl in [ tryFindImpl; findImpl; existsImpl ] do
        probes isTrue impl

    probes isFalse forallImpl

    for impl in [ tryPickImpl; pickImpl ] do
        probes isSome impl

    registerAsyncN containsImpl 2 (fun flow args ->
        match args with
        | [ needle; VSeq items ] when seqSusp items ->
            probeSuspended flow (VBuiltin(fun v -> VBool(v = needle))) items isTrue (fun _ got ->
                apply (apply containsImpl needle) got)
        | _ -> null)

// the kind a transformer keeps [D:list-type]: one variable shared by the
// sequences it reads and its result — `kept` on both sides of the arrow —
// so a list gives a list and a seq gives a seq
let private tKind = TVar "k!"
let private kept (element: Ty) : Ty = TSeqK(element, tKind)
// collect is map then concat: over a list the function runs now on every
// element, and the result is a list when every sequence it gave is one
let private collectKeeps: Value =
    let finish (parts: Value) : Value =
        match parts with
        | VSeq inner when inner |> Seq.forall isList -> pulledNow (apply concatImpl parts)
        | parts -> apply concatImpl parts

    let b =
        VBuiltin(fun f ->
            VBuiltin(fun s ->
                if isList s then
                    finish (pulledNow (apply (apply mapImpl f) s))
                else
                    apply (apply collectImpl f) s))

    registerAsyncN b 2 (fun flow args ->
        match args with
        | [ f; VSeq items ] when isMaterialized items && maySuspend f ->
            match apply (apply mapImpl f) (VSeq items) with
            | VSeq mapped -> drainedSuspended flow mapped finish
            | _ -> null
        | _ -> null)

    b

// two lists appended are a list that is not stored: nothing is computed,
// so nothing is copied — a fold that appends as it goes stays linear
let private appendKeeps: Value =
    VBuiltin(fun a ->
        VBuiltin(fun b ->
            match apply (apply appendImpl a) b with
            | VSeq items when isList a && isList b -> VSeq(ListView items)
            | r -> r))

// concat reads the outer sequence and each one in it
let private concatKeeps: Value =
    keepsWhen
        1
        (fun args ->
            match args with
            | [ VSeq outer ] -> isMaterialized outer && outer |> Seq.forall isList
            | _ -> false)
        concatImpl

let private seqMembers: (string * Ty * Value) list = [
    "map", TFun(TFun(tA, tB), TFun(kept tA, kept tB)), keepsEach (fun f x -> ValueSome(apply f x)) mapImpl
    "where",
    TFun(TFun(tA, TBool), TFun(kept tA, kept tA)),
    keepsEach
        (fun pred x ->
            match apply pred x with
            | VBool true -> ValueSome x
            | VBool false -> ValueNone
            | v -> unreachable $"the checker rejects a non-bool predicate result: {formatValue v}")
        whereImpl
    "take", TFun(TInt, TFun(kept tA, kept tA)), keeps 2 [ 1 ] truncateImpl
    "head", TFun(TSeq tA, tA), headImpl
    "exactlyOne", TFun(TSeq tA, tA), exactlyOneImpl
    "tryExactlyOne", TFun(TSeq tA, TNamed("Option", [ tA ])), tryExactlyOneImpl
    "sum", TFun(seqInt, TInt), sumImpl
    // the two doors between the kinds [D:list-type]
    "toList", TFun(TSeq tA, listTy tA), toListImpl
    "ofList", TFun(TSeq tA, TSeq tA), ofListImpl
    "tryHead", TFun(TSeq tA, TNamed("Option", [ tA ])), tryHeadImpl
    "tryFind", TFun(TFun(tA, TBool), TFun(TSeq tA, TNamed("Option", [ tA ]))), tryFindImpl
    "isEmpty", TFun(TSeq tA, TBool), isEmptyImpl
    "length", TFun(TSeq tA, TInt), seqLengthImpl
    // fold [D:seq-fold]: strict (an infinite source does not
    // return); state-first folder; constraint-free by construction
    "fold", TFun(TFun(tA, TFun(tB, tA)), TFun(tA, TFun(TSeq tB, tA))), foldImpl
    "choose",
    TFun(TFun(tA, TNamed("Option", [ tB ])), TFun(kept tA, kept tB)),
    keepsEach
        (fun f x ->
            match apply f x with
            | VUnion("Some", Some v) -> ValueSome v
            | VUnion("None", None) -> ValueNone
            | v -> unreachable $"the checker guarantees an Option chooser, got {formatValue v}")
        chooseImpl
    // two sequences read: a list only when both are
    "append", TFun(kept tA, TFun(kept tA, kept tA)), appendKeeps
    "sortBy", TFun(TFun(tA, tB), TFun(kept tA, kept tA)), keeps 2 [ 1 ] sortByImpl
    "sortByDescending", TFun(TFun(tA, tB), TFun(kept tA, kept tA)), keeps 2 [ 1 ] sortByDescImpl
    "iter", TFun(TFun(tA, TUnit), TFun(TSeq tA, TUnit)), iterImpl
    "pmap", TFun(TFun(tA, tB), TFun(kept tA, kept tB)), keeps 2 [ 1 ] pmapImpl
    "piter", TFun(TFun(tA, TUnit), TFun(TSeq tA, TUnit)), piterImpl
    "pmapWith", TFun(TInt, TFun(TFun(tA, tB), TFun(kept tA, kept tB))), keeps 3 [ 2 ] pmapWithImpl
    "pfirst", TFun(TFun(tA, tB), TFun(TSeq tA, tB)), pfirstImpl
    "pfirstWith", TFun(TInt, TFun(TFun(tA, tB), TFun(TSeq tA, tB))), pfirstWithImpl
    "piterWith", TFun(TInt, TFun(TFun(tA, TUnit), TFun(TSeq tA, TUnit))), piterWithImpl
    "range", TFun(TInt, TFun(TInt, TFun(TInt, seqInt))), rangeImpl
    "windowed", TFun(TInt, TFun(kept tA, kept (listTy tA))), keeps 2 [ 1 ] windowedImpl
    "last", TFun(TSeq tA, tA), lastImpl
    "tryLast", TFun(TSeq tA, TNamed("Option", [ tA ])), tryLastImpl
    "pairwise", TFun(kept tA, kept (TTuple [ tA; tA ])), keeps 1 [ 0 ] pairwiseImpl
    "zip", TFun(kept tA, TFun(kept tB, kept (TTuple [ tA; tB ]))), keeps 2 [ 0; 1 ] zipImpl
    "exists", TFun(TFun(tA, TBool), TFun(TSeq tA, TBool)), existsImpl
    "forall", TFun(TFun(tA, TBool), TFun(TSeq tA, TBool)), forallImpl
    "item", TFun(TInt, TFun(TSeq tA, tA)), itemImpl
    "tryItem", TFun(TInt, TFun(TSeq tA, TNamed("Option", [ tA ]))), tryItemImpl
    "skip", TFun(TInt, TFun(kept tA, kept tA)), keeps 2 [ 1 ] skipImpl
    "contains", TFun(tA, TFun(TSeq tA, TBool)), containsImpl
    "equal", TFun(TSeq tA, TFun(TSeq tA, TBool)), seqEqualImpl
    "distinct", TFun(kept tA, kept tA), keeps 1 [ 0 ] distinctImpl
    // pairs, F#'s own shape [D:groupby-pairs] — countBy/zip/pairwise
    // already speak tuples; the record was the lone deviation
    "groupBy", TFun(TFun(tA, tB), TFun(kept tA, kept (TTuple [ tB; listTy tA ]))), keeps 2 [ 1 ] groupByImpl
    // ---- the Seq-gaps cohort [D:seq-gaps] ----------------------
    "collect", TFun(TFun(tA, kept tB), TFun(kept tA, kept tB)), collectKeeps
    "concat", TFun(kept (kept tA), kept tA), concatKeeps
    "find", TFun(TFun(tA, TBool), TFun(TSeq tA, tA)), findImpl
    "indexed", TFun(kept tA, kept (TTuple [ TInt; tA ])), keeps 1 [ 0 ] indexedImpl
    "rev", TFun(kept tA, kept tA), keeps 1 [ 0 ] revImpl
    "chunkBySize", TFun(TInt, TFun(kept tA, kept (listTy tA))), keeps 2 [ 1 ] chunkImpl
    "splitWhen", TFun(TFun(tA, TBool), TFun(kept tA, kept (listTy tA))), keeps 2 [ 1 ] splitWhenImpl
    "takeWhile", TFun(TFun(tA, TBool), TFun(kept tA, kept tA)), keeps 2 [ 1 ] takeWhileImpl
    "skipWhile", TFun(TFun(tA, TBool), TFun(kept tA, kept tA)), keeps 2 [ 1 ] skipWhileImpl
    "countBy", TFun(TFun(tA, tB), TFun(kept tA, kept (TTuple [ tB; TInt ]))), keeps 2 [ 1 ] countByImpl
    "distinctBy", TFun(TFun(tA, tB), TFun(kept tA, kept tA)), keeps 2 [ 1 ] distinctByImpl
    "reduce", TFun(TFun(tA, TFun(tA, tA)), TFun(TSeq tA, tA)), reduceImpl
    "tryReduce", TFun(TFun(tA, TFun(tA, tA)), TFun(TSeq tA, TNamed("Option", [ tA ]))), tryReduceImpl
    "scan", TFun(TFun(tA, TFun(tB, tA)), TFun(tA, TFun(kept tB, kept tA))), keeps 3 [ 2 ] scanImpl
    "tryPick", TFun(TFun(tA, TNamed("Option", [ tB ])), TFun(TSeq tA, TNamed("Option", [ tB ]))), tryPickImpl
    "pick", TFun(TFun(tA, TNamed("Option", [ tB ])), TFun(TSeq tA, tB)), pickImpl
    "except", TFun(kept tA, TFun(kept tA, kept tA)), keeps 2 [ 0; 1 ] exceptImpl
    "replicate", TFun(TInt, TFun(tA, listTy tA)), lists 2 replicateImpl
    "initInfinite", TFun(TFun(TInt, tA), TSeq tA), initInfiniteImpl
    "max", TFun(TSeq tA, tA), folds carryWhole (extremumImpl "max" (fun c -> c > 0))
    "min", TFun(TSeq tA, tA), folds carryWhole (extremumImpl "min" (fun c -> c < 0))
    "maxBy", TFun(TFun(tA, tB), TFun(TSeq tA, tA)), extremumByImpl "maxBy" (fun c -> c > 0)
    "minBy", TFun(TFun(tA, tB), TFun(TSeq tA, tA)), extremumByImpl "minBy" (fun c -> c < 0)
    "sort", TFun(kept tA, kept tA), keeps 1 [ 0 ] (sortPlainImpl "sort" false)
    "sortDescending", TFun(kept tA, kept tA), keeps 1 [ 0 ] (sortPlainImpl "sortDescending" true)
    "average", TFun(seqInt, TFloat), averageImpl
]

// the encoding law [D:encoding-law]: weir encodes and decodes UTF-8 at
// every boundary — what gets read, written, hashed, and base64'd is
// UTF-8 bytes (in-memory representation is not the law's business).
// Strict decode: invalid bytes are an error, never U+FFFD corruption
// presented as success.
let private utf8Strict = System.Text.UTF8Encoding(false, true)

// the same, emitting a leading BOM — File.write reaches for it only to
// preserve a BOM an overwritten file already had [D:encoding-law]
let private utf8Bom = System.Text.UTF8Encoding(true, true)

module private AppendNative =
    [<Literal>]
    let private O_WRONLY = 0x1

    [<Literal>]
    let private O_APPEND_LINUX = 0x400

    [<Literal>]
    let private O_APPEND_MACOS = 0x8

    [<Literal>]
    let private O_CLOEXEC_LINUX = 0x80000

    [<Literal>]
    let private O_CLOEXEC_MACOS = 0x1000000

    [<Literal>]
    let private ENOENT = 2

    [<Literal>]
    let private EINTR = 4

    [<System.Runtime.InteropServices.DllImport("libc", SetLastError = true)>]
    extern int private ``open``(string pathname, int flags, int mode)

    [<System.Runtime.InteropServices.DllImport("libc", SetLastError = true)>]
    extern nativeint private write(int fd, byte[] buf, unativeint count)

    let private appendFlags () =
        if System.OperatingSystem.IsMacOS() then
            O_WRONLY ||| O_APPEND_MACOS ||| O_CLOEXEC_MACOS
        else
            O_WRONLY ||| O_APPEND_LINUX ||| O_CLOEXEC_LINUX

    let openAppend (path: string) : Microsoft.Win32.SafeHandles.SafeFileHandle =
        let rec go attempt =
            let fd = ``open`` (path, appendFlags (), 0)

            if fd >= 0 then
                fd
            else
                let errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError()

                if errno = ENOENT && attempt < 3 then
                    (try
                        (new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)).Dispose()
                     with _ ->
                         ())

                    go (attempt + 1)
                else
                    raise (IOException $"open failed (errno {errno})")

        new Microsoft.Win32.SafeHandles.SafeFileHandle(nativeint (go 0), true)

    let private writeAll (fd: int) (payload: byte[]) =
        let rec go (rest: byte[]) =
            if rest.Length > 0 then
                let n = write (fd, rest, unativeint rest.Length)

                if n < 0n then
                    let errno = System.Runtime.InteropServices.Marshal.GetLastPInvokeError()

                    if errno = EINTR then
                        go rest
                    else
                        raise (IOException $"write failed (errno {errno})")
                elif int n = rest.Length then
                    ()
                else
                    go rest[int n ..]

        go payload

    [<Literal>]
    let private FILE_APPEND_DATA = 0x4u

    [<Literal>]
    let private SYNCHRONIZE = 0x100000u

    [<Literal>]
    let private FILE_SHARE_RWD = 0x7u

    [<Literal>]
    let private OPEN_ALWAYS = 4u

    [<Literal>]
    let private FILE_ATTRIBUTE_NORMAL = 0x80u

    [<System.Runtime.InteropServices.DllImport("kernel32.dll",
                                               SetLastError = true,
                                               CharSet = System.Runtime.InteropServices.CharSet.Unicode)>]
    extern nativeint private CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        nativeint lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        nativeint hTemplateFile
    )

    [<System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private WriteFile(
        nativeint hFile,
        byte[] lpBuffer,
        uint nNumberOfBytesToWrite,
        uint& lpNumberOfBytesWritten,
        nativeint lpOverlapped
    )

    [<System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private SetFilePointerEx(nativeint hFile, int64 distance, nativeint newPointer, uint moveMethod)

    // an ordinary write handle with its pointer moved to the end, for a
    // child to inherit as stdout — cmd's `>>` [D:into-file]
    let openAtEndWindows (path: string) : Microsoft.Win32.SafeHandles.SafeFileHandle =
        let h =
            File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)

        // FILE_END = 2
        if not (SetFilePointerEx(h.DangerousGetHandle(), 0L, 0n, 2u)) then
            let e = System.Runtime.InteropServices.Marshal.GetLastPInvokeError()
            h.Dispose()
            raise (IOException $"seek to the end failed (win32 {e})")

        h

    // append-only access: every write through the handle lands at the end,
    // whoever holds it
    let openAppendWindows (path: string) : Microsoft.Win32.SafeHandles.SafeFileHandle =
        let h =
            CreateFileW(
                path,
                FILE_APPEND_DATA ||| SYNCHRONIZE,
                FILE_SHARE_RWD,
                0n,
                OPEN_ALWAYS,
                FILE_ATTRIBUTE_NORMAL,
                0n
            )

        if h = -1n then
            raise (IOException $"open failed (win32 {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})")

        new Microsoft.Win32.SafeHandles.SafeFileHandle(h, true)

    let private appendWindows (path: string) (payload: byte[]) =
        use sfh = openAppendWindows path

        let rec go (rest: byte[]) =
            if rest.Length > 0 then
                let mutable written = 0u

                if not (WriteFile(sfh.DangerousGetHandle(), rest, uint rest.Length, &written, 0n)) then
                    raise (
                        IOException
                            $"write failed (win32 {System.Runtime.InteropServices.Marshal.GetLastPInvokeError()})"
                    )

                if int written < rest.Length then
                    go rest[int written ..]

        go payload

    let appendBytes (path: string) (payload: byte[]) : unit =
        if System.OperatingSystem.IsWindows() then
            appendWindows path payload
        else
            use sfh = openAppend path
            writeAll (int (sfh.DangerousGetHandle())) payload

let private writePayload (keepBom: bool) (lines: Value seq) : byte[] =
    let sb = System.Text.StringBuilder()

    for l in lines do
        sb.Append(asString l).Append '\n' |> ignore

    let body = utf8Strict.GetBytes(sb.ToString())

    if keepBom then
        Array.append (utf8Bom.GetPreamble()) body
    else
        body

let private bomAt (fs: FileStream) : bool =
    // read the 3 BOM bytes FULLY [D:write-integrity]: a single Read may
    // return fewer than asked even when more follow (APFS does, on a
    // small just-opened file), so a one-shot read mis-reads the BOM as
    // absent and drops it
    let head = Array.zeroCreate 3

    let rec fill got =
        if got = 3 then
            got
        else
            let n = fs.Read(head, got, 3 - got)
            if n = 0 then got else fill (got + n)

    fill 0 = 3 && head[0] = 0xEFuy && head[1] = 0xBBuy && head[2] = 0xBFuy
// readers grant ReadWrite|Delete sharing [D:write-integrity]: a Windows
// share grant cuts both ways — the .NET read default (FileShare.Read)
// denies any live writer, and without FILE_SHARE_DELETE a held reader
// makes writeAtomic's rename throw. Unix is unchanged: every non-None
// share is the same LOCK_SH.
let private openShared (r: string) : FileStream =
    new FileStream(r, FileMode.Open, FileAccess.Read, FileShare.ReadWrite ||| FileShare.Delete)

// a FIFO's open and read block where no kill reaches: on Linux the read
// is polled beside the cut and the cut closes it [D:fifo-read-polled];
// elsewhere a lost race, a REPL ^C or a teardown abandons the blocking
// call, run off the flow [D:stdin-reader] [D:scope-tree]
let private withReadStream (r: string) (f: Stream -> 'a) : 'a =
    match Session.openPolled r with
    | Some s ->
        use s = s
        f s
    | None when System.OperatingSystem.IsLinux() ->
        use s = openShared r
        f (s :> Stream)
    | None ->
        Session.cutBlocking (fun () ->
            use s = openShared r
            f (s :> Stream))

let private readAllLines (sr: StreamReader) : string[] =
    let acc = ResizeArray()
    let mutable line = sr.ReadLine()

    while line <> null do
        acc.Add line
        line <- sr.ReadLine()

    acc.ToArray()

let private readLinesShared (r: string) : string[] =
    withReadStream r (fun s ->
        use sr = new StreamReader(s)
        readAllLines sr)

// a read-only window [start, start+len) over a seekable stream — the
// byte range File.readFrom decodes [D:file-readfrom]
type private WindowStream(inner: Stream, start: int64, len: int64) =
    inherit Stream()
    let mutable pos = 0L
    override _.CanRead = true
    override _.CanSeek = false
    override _.CanWrite = false
    override _.Length = len

    override _.Position
        with get () = pos
        and set _ = raise (System.NotSupportedException())

    override _.Flush() = ()
    override _.Seek(_, _) = raise (System.NotSupportedException())
    override _.SetLength _ = raise (System.NotSupportedException())
    override _.Write(_, _, _) = raise (System.NotSupportedException())

    override _.Read(buffer: byte[], offset: int, count: int) =
        let want = int (min (int64 count) (len - pos))

        if want <= 0 then
            0
        else
            inner.Position <- start + pos
            let n = inner.Read(buffer, offset, want)

            if n = 0 then
                raise (IOException "the file shrank while it was being read")

            pos <- pos + int64 n
            n

// File.readFrom's body [D:file-readfrom]: the complete lines from byte
// `off` up to the size at open (a snapshot), and the offset just past the
// last one's line end. File.read's decoding and line split over that window;
// a UTF-8 BOM is skipped only at offset 0.
let private readLinesFrom (op: string) (r: string) (off: int64) : string[] * int64[] * int64 =
    withReadStream r (fun s0 ->
        if not s0.CanSeek then
            failwith $"{op}: {quoteData r} is not a regular file (a FIFO or device cannot seek to an offset)"

        // a /proc file seeks but reports no length [D:file-readbytesat]:
        // its bytes are read whole, so the snapshot has a size to scan
        let s: Stream =
            if s0.Length = 0L then
                let ms = new MemoryStream()
                s0.CopyTo ms
                ms.Position <- 0L
                ms
            else
                s0

        let size = s.Length

        let readByteAt (p: int64) =
            s.Position <- p

            match s.ReadByte() with
            | -1 -> raise (IOException "the file shrank while it was being read")
            | b -> byte b

        if off < 0L then
            failwith $"{op}: the offset {off} is negative"

        if off > size then
            failwith
                $"{op}: the offset {off} is past the end of {quoteData r} ({size} bytes) — the file was truncated or replaced"

        // byte offsets count UTF-8 bytes; a UTF-16/32 file has no '\n' byte boundary
        if size >= 2L then
            let b0, b1 = readByteAt 0L, readByteAt 1L

            let utf32be =
                size >= 4L
                && b0 = 0uy
                && b1 = 0uy
                && readByteAt 2L = 0xFEuy
                && readByteAt 3L = 0xFFuy

            if (b0 = 0xFFuy && b1 = 0xFEuy) || (b0 = 0xFEuy && b1 = 0xFFuy) || utf32be then
                failwith $"{op}: {quoteData r} starts with a UTF-16/32 byte order mark — byte offsets need UTF-8 text"

        // a line start: past a '\n', or past a lone '\r' — every line's
        // `end` is one [D:readfrom-line-ends]
        let atLineStart =
            off = 0L
            || (match readByteAt (off - 1L) with
                | 10uy -> true
                | 13uy -> off = size || readByteAt off <> 10uy
                | _ -> false)

        if not atLineStart then
            failwith
                $"{op}: the offset {off} is not at a line start in {quoteData r} — the byte before it is not a newline (pass 0 or a 'next' File.readFrom returned)"

        // the last line end in [off, size) that the snapshot holds whole:
        // a '\n', or a '\r' with a byte after it — not its '\n', or the
        // scan had stopped there. A '\r' that ends the snapshot may yet
        // become a '\r\n', so it waits [D:readfrom-lone-cr]
        let lastEnd =
            let buf = Array.zeroCreate<byte> 65536

            let rec scan (hi: int64) =
                if hi <= off then
                    -1L
                else
                    let lo = max off (hi - int64 buf.Length)
                    let n = int (hi - lo)
                    s.Position <- lo
                    s.ReadExactly(buf, 0, n)

                    let mutable i = n - 1
                    let mutable found = -1L

                    while found < 0L && i >= 0 do
                        let at = lo + int64 i

                        if buf[i] = 10uy || (buf[i] = 13uy && at < size - 1L) then
                            found <- at

                        i <- i - 1

                    if found >= 0L then found else scan lo

            scan size

        if lastEnd < 0L then
            [||], [||], off
        else
            let next = lastEnd + 1L

            // each line's end, as the reader below splits them: at '\n',
            // '\r\n' or a lone '\r' [D:readfrom-line-ends]
            let ends =
                let acc = ResizeArray<int64>()
                let buf = Array.zeroCreate<byte> 65536
                let mutable p = off
                let mutable cr = false
                s.Position <- off

                while p < next do
                    let n = int (min (int64 buf.Length) (next - p))
                    s.ReadExactly(buf, 0, n)

                    for i in 0 .. n - 1 do
                        let at = p + int64 i

                        match buf[i] with
                        | 10uy ->
                            // the '\n' of a '\r\n' moves the end it closed
                            if cr then
                                acc[acc.Count - 1] <- at + 1L
                            else
                                acc.Add(at + 1L)

                            cr <- false
                        | 13uy ->
                            acc.Add(at + 1L)
                            cr <- true
                        | _ -> cr <- false

                    p <- p + int64 n

                acc.ToArray()

            use w = new WindowStream(s, off, next - off)
            use sr = new StreamReader(w, System.Text.UTF8Encoding(false), (off = 0L))
            let lines = readAllLines sr

            if lines.Length <> ends.Length then
                unreachable $"{op} split {lines.Length} line(s) and found {ends.Length} end(s)"

            lines, ends, next)

let private readTextShared (r: string) : string =
    withReadStream r (fun s ->
        use sr = new StreamReader(s)
        sr.ReadToEnd())

let private readBytesShared (r: string) : byte[] =
    withReadStream r (fun s ->
        use ms = new MemoryStream()
        s.CopyTo ms
        ms.ToArray())

// File.readBytesAt's body [D:file-readbytesat]: at most `length` bytes
// from byte `offset` — only that range is read, and a range reaching
// past the end gives the bytes that are there (none, from an offset at
// or past it). A stream that cannot seek is read up to the offset
let private readBytesAt (op: string) (r: string) (offset: int64) (length: int64) : byte[] =
    if offset < 0L || length < 0L then
        failwith $"{op}: the offset and the length count bytes from the file's start — neither can be negative"

    withReadStream r (fun s ->
        let chunk: byte[] = Array.zeroCreate 81920

        // a /proc file seeks but reports no length: it is read up to the offset too
        if s.CanSeek && s.Length > 0L then
            s.Seek(min offset s.Length, SeekOrigin.Begin) |> ignore
        else
            let mutable left = offset
            let mutable live = true

            while live && left > 0L do
                let n = s.Read(chunk, 0, int (min left (int64 chunk.Length)))
                if n = 0 then live <- false else left <- left - int64 n

        use ms = new MemoryStream()
        let mutable left = length
        let mutable live = true

        while live && left > 0L do
            let n = s.Read(chunk, 0, int (min left (int64 chunk.Length)))

            if n = 0 then
                live <- false
            else
                ms.Write(chunk, 0, n)
                left <- left - int64 n

        ms.ToArray())

// the whole-file swap behind File.writeAtomic: the payload lands in a
// same-directory exclusive temp, is fsynced, and renames over the
// resolved target — a reader sees the complete old file or the complete
// new one, never a window. The rename replaces the symlink's TARGET,
// not the link; the inode changes (hardlinks split, held handles and
// tail -f keep the old file, a single-file bind mount into a container breaks).
// a FIFO has no file to replace: an atomic replace refuses rather than
// rename a regular file over the channel [D:fifo-ops-polled]
let private refuseFifoAtomic (op: string) (r: string) : unit =
    if Session.isFifo r then
        failwith $"{op}: {quoteData r} is a FIFO — an atomic replace has no meaning there; use File.write"

let private atomicReplace (r: string) (lines: Value seq) : unit =
    let target = Contracts.AtomicFile.resolveTarget r

    let keepBom =
        File.Exists target
        && (use fs = openShared target
            bomAt fs)

    let payload = writePayload keepBom lines

    let mode =
        if not (System.OperatingSystem.IsWindows()) && File.Exists target then
            Some(File.GetUnixFileMode target)
        else
            None

    Contracts.AtomicFile.replaceBytes target payload mode false

// liberal-in: unpadded standard-alphabet base64 pads before decoding;
// encoding emits padded (the one stated default). URL-safe (-_) is
// parked with the JWT trigger [D:encoding-law].
let private base64Bytes (s: string) : byte[] =
    let t = s.Trim()
    System.Convert.FromBase64String(t + System.String('=', (4 - t.Length % 4) % 4))

// bytes -> text is the same gate fromBase64 wears [D:encoding-law]:
// strict UTF-8, and NUL is non-text (the byte the binary detector
// keys on, and the one that truncates at every C boundary)
let private utf8TextOf (name: string) (b: byte[]) : Result<string, string> =
    if System.Array.IndexOf(b, 0uy) >= 0 then
        Error $"{name}: the bytes are not text (they contain NUL — keep them Bytes, or Bytes.toBase64 for a text form)"
    else
        try
            Ok(utf8Strict.GetString b)
        with _ ->
            Error $"{name}: the bytes are not text (not valid UTF-8)"

let private fromBase64Text (name: string) (s: string) : Result<string, string> =
    let bytes =
        try
            Ok(base64Bytes s)
        with _ ->
            Error $"{name}: invalid base64: \"{excerpt s}\""

    bytes
    |> Result.bind (fun (b: byte[]) ->
        // NUL is non-text too [D:encoding-law]: it is valid UTF-8, but
        // it is the byte the binary detector keys on [D:binary-echo],
        // and a NUL-bearing string silently truncates at every C
        // boundary (argv, env) — binary payloads belong in Bytes
        if System.Array.IndexOf(b, 0uy) >= 0 then
            Error
                $"{name}: the decoded content is not text (it contains NUL bytes — binary payloads need the BYTES type, not string)"
        else
            try
                Ok(utf8Strict.GetString b)
            with _ ->
                Error $"{name}: the decoded content is not text (not valid UTF-8)")

let private strMembers: (string * Ty * Value) list = [
    "contains", TFun(TStr, TFun(TStr, TBool)), str2Bool "contains" (fun needle s -> s.Contains needle)
    "startsWith", TFun(TStr, TFun(TStr, TBool)), str2Bool "startsWith" (fun p s -> s.StartsWith p)
    "endsWith", TFun(TStr, TFun(TStr, TBool)), str2Bool "endsWith" (fun p s -> s.EndsWith p)
    "trim", TFun(TStr, TStr), str1 "trim" (fun s -> s.Trim())
    // both spellings read well point-free [D:id-builtin]:
    // `Seq.where Str.nonEmpty` beside `Str.isEmpty >> not`
    "isEmpty",
    TFun(TStr, TBool),
    VBuiltin (function
        | VStr s -> VBool(s = "")
        | v -> unreachable $"the checker rejects 'Str.isEmpty' on {formatValue v}")
    "nonEmpty",
    TFun(TStr, TBool),
    VBuiltin (function
        | VStr s -> VBool(s <> "")
        | v -> unreachable $"the checker rejects 'Str.nonEmpty' on {formatValue v}")
    "trimStart", TFun(TStr, TStr), str1 "trimStart" (fun s -> s.TrimStart())
    "trimEnd", TFun(TStr, TStr), str1 "trimEnd" (fun s -> s.TrimEnd())
    "toLower", TFun(TStr, TStr), str1 "toLower" (fun s -> s.ToLowerInvariant())
    "toUpper", TFun(TStr, TStr), str1 "toUpper" (fun s -> s.ToUpperInvariant())
    "split", TFun(TStr, TFun(TStr, listTy TStr)), splitImpl
    "fields", TFun(TStr, listTy TStr), fieldsImpl
    "splitOnce", TFun(TStr, TFun(TStr, TTuple [ TStr; TStr ])), splitOnceImpl
    "trySplitOnce", TFun(TStr, TFun(TStr, TNamed("Option", [ TTuple [ TStr; TStr ] ]))), trySplitOnceImpl
    "splitOnceLast", TFun(TStr, TFun(TStr, TTuple [ TStr; TStr ])), splitOnceLastImpl
    "trySplitOnceLast", TFun(TStr, TFun(TStr, TNamed("Option", [ TTuple [ TStr; TStr ] ]))), trySplitOnceLastImpl
    "join", TFun(TStr, TFun(TSeq TStr, TStr)), joinImpl
    "replace", TFun(TStr, TFun(TStr, TFun(TStr, TStr))), replaceImpl
    "length", TFun(TStr, TInt), strLenImpl
    // terminal columns [D:str-width]: the REPL prompt's own width table
    "width",
    TFun(TStr, TInt),
    VBuiltin (function
        | VStr s -> VInt(int64 (CellWidth.ofString s))
        | v -> unreachable $"the checker rejects 'Str.width' on {formatValue v}")
    "sub", TFun(TInt, TFun(TInt, TFun(TStr, TStr))), substringImpl
    "replicate", TFun(TInt, TFun(TStr, TStr)), strReplicateImpl
    "padLeft", TFun(TInt, TFun(TStr, TStr)), padImpl "padLeft" CodePoints.padLeft
    "padRight", TFun(TInt, TFun(TStr, TStr)), padImpl "padRight" CodePoints.padRight
    // sha256 and sha1 [D:encoding-law] [D:sha1]: md5 is broken
    // (offering it invites its use), sha512 has no receipt; sha1 is
    // here for the protocols that name it (git object ids, legacy
    // checksums), never as a security hash. Lowercase hex =
    // sha256sum/sha1sum parity (the tools they replace).
    "sha256",
    TFun(TStr, TStr),
    str1 "sha256" (fun s ->
        System.Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes s)
        ))
    "sha1",
    TFun(TStr, TStr),
    str1 "sha1" (fun s ->
        System.Convert.ToHexStringLower(
            System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes s)
        ))
    // unwrapped by construction — GNU base64 wraps at 76 cols (the -w0
    // tax); Convert.ToBase64String simply does not have the problem
    "toBase64",
    TFun(TStr, TStr),
    str1 "toBase64" (fun s -> base64Of "Str.toBase64" (System.Text.Encoding.UTF8.GetBytes s))
    "fromBase64",
    TFun(TStr, TStr),
    VBuiltin(fun v ->
        match v with
        | VStr s ->
            match fromBase64Text "fromBase64" s with
            | Ok t -> VStr t
            | Error e -> failwith e
        | v -> unreachable $"the checker rejects 'fromBase64' on {formatValue v}")
    "tryFromBase64",
    TFun(TStr, TNamed("Option", [ TStr ])),
    VBuiltin(fun v ->
        match v with
        | VStr s ->
            match fromBase64Text "tryFromBase64" s with
            | Ok t -> VUnion("Some", Some(VStr t))
            | Error _ -> VUnion("None", None)
        | v -> unreachable $"the checker rejects 'tryFromBase64' on {formatValue v}")
    // one value for a URL path segment or a query part [D:str-url-encode]:
    // withQuery's escaper, so everything but RFC 3986's unreserved set is
    // percent-encoded as UTF-8
    "urlEncode", TFun(TStr, TStr), str1 "urlEncode" (fun s -> System.Uri.EscapeDataString s)
    "urlDecode", TFun(TStr, TStr), str1 "urlDecode" urlDecodeText
    "toUtf8",
    TFun(TStr, TBytes),
    VBuiltin(fun v ->
        match v with
        | VStr s -> VBytes(System.Text.Encoding.UTF8.GetBytes s)
        | v -> unreachable $"the checker rejects 'Str.toUtf8' on {formatValue v}")
    "fromUtf8",
    TFun(TBytes, TStr),
    VBuiltin(fun v ->
        match v with
        | VBytes b ->
            (match utf8TextOf "Str.fromUtf8" b with
             | Ok t -> VStr t
             | Error e -> failwith e)
        | v -> unreachable $"the checker rejects 'Str.fromUtf8' on {formatValue v}")
    "tryFromUtf8",
    TFun(TBytes, TNamed("Option", [ TStr ])),
    VBuiltin(fun v ->
        match v with
        | VBytes b ->
            (match utf8TextOf "Str.tryFromUtf8" b with
             | Ok t -> VUnion("Some", Some(VStr t))
             | Error _ -> VUnion("None", None))
        | v -> unreachable $"the checker rejects 'Str.tryFromUtf8' on {formatValue v}")
    "tryIndexOf", TFun(TStr, TFun(TStr, TNamed("Option", [ TInt ]))), tryIndexOfImpl
    "isMatch", TFun(TStr, TFun(TStr, TBool)), isMatchImpl
    "rmatch", TFun(TStr, TFun(TStr, TNamed("Option", [ listTy TStr ]))), rmatchImpl
    "rmatchAll", TFun(TStr, TFun(TStr, listTy (listTy TStr))), lists 2 rmatchAllImpl
    "rsplit", TFun(TStr, TFun(TStr, listTy TStr)), lists 2 rsplitImpl
    "rreplace", TFun(TStr, TFun(TStr, TFun(TStr, TStr))), rreplaceImpl
]

// Path — string surgery over paths, System.IO.Path underneath.
// extension keeps the dot and is "" when there is none; dir is "" at
// the top (GetDirectoryName's null coerced); combine is prefix-first
// (Path.combine dir name), matching Path.Combine — named combine, not
// join, because bare `join` is Str.join's alias (last-wins map).
let private pathCombineImpl: Value =
    VBuiltin(fun a ->
        VBuiltin(fun b ->
            match a, b with
            | VStr x, VStr y -> VStr(Path.Combine(x, y))
            | _ -> unreachable "the checker rejects 'Path.combine' on these arguments"))

/// `Path.under` [D:path-under] — the confining join. `Path.combine`
/// keeps BCL semantics (an absolute second argument wins; `..` is not
/// normalised) and is the primitive for paths you control; `under` is
/// the one for input you do not. Purely textual by design: it confines
/// the path, never the resolved target, so a symlink inside the base
/// pointing out is textually under and is not confined. Following
/// links would mean touching the disk, which makes the check impure,
/// racy (TOCTOU) and dependent on the path existing — the same
/// register as `Secret` being a rendering marker.
let private absoluteShaped (p: string) : bool =
    // refused on every platform, not only where the host OS agrees: a
    // script must confine identically on Linux and Windows, and
    // refusing the shape is the safe direction. Covers /x and \x, a
    // drive root or drive-relative `C:x` (the BCL treats both as
    // rooted), and UNC `\\server\share`.
    p.StartsWith "/"
    || p.StartsWith "\\"
    || (p.Length >= 2 && System.Char.IsLetter p[0] && p[1] = ':')

// Path.relativeTo base path [D:path-relative-to]: the path as read from
// base when it is at or below it, otherwise the path as given — it never
// climbs with `..`. Text only: both sides resolve against the session cwd
// and normalise, no disk and no symlink is consulted
let private pathRelativeToImpl: Value =
    VBuiltin(fun a ->
        VBuiltin(fun b ->
            match a, b with
            | VStr basePath, VStr path ->
                let root = Path.TrimEndingDirectorySeparator(Session.resolve basePath)
                let full = Path.TrimEndingDirectorySeparator(Session.resolve path)
                let sep = string Path.DirectorySeparatorChar
                let prefix = if root.EndsWith sep then root else root + sep

                // Windows names fold case; elsewhere a name is its bytes
                let how =
                    if Path.DirectorySeparatorChar = '\\' then
                        System.StringComparison.OrdinalIgnoreCase
                    else
                        System.StringComparison.Ordinal

                if System.String.Equals(full, root, how) then
                    VStr "."
                elif full.StartsWith(prefix, how) then
                    // spelled with `/` where `\` is a separator; on POSIX a
                    // backslash is a byte of the name and stays one
                    let rest = full.Substring(prefix.Length)

                    VStr(
                        if Path.DirectorySeparatorChar = '\\' then
                            rest.Replace('\\', '/')
                        else
                            rest
                    )
                else
                    VStr path
            | a, b -> unreachable $"the checker rejects 'Path.relativeTo' on {formatValue a} and {formatValue b}"))

let private pathUnderImpl: Value =
    VBuiltin(fun a ->
        VBuiltin(fun b ->
            match a, b with
            | VStr basePath, VStr name ->
                // the base is normalised first, and a relative base resolves
                // against the session cwd at call time — Path.glob's
                // resolve-at-use rule, and the cwd every runtime surface reads
                let root = Path.TrimEndingDirectorySeparator(Session.resolve basePath)

                let escape () : Value =
                    failwith
                        $"Path.under: '{excerpt name}' escapes '{excerpt root}' — under confines a path to its base; Path.combine is the unconfined join"

                if absoluteShaped name then
                    escape ()
                else
                    // normalise then confine: rejecting literal `..` segments is
                    // neither sufficient (separators and encodings get past a
                    // textual scan) nor necessary (`a/b/../c` is legitimately
                    // inside). GetFullPath is lexical — it never touches disk.
                    // A path the platform cannot hold is refused here: its own
                    // message quotes the path whole [D:diagnostic-data-bounded]
                    let joined =
                        try
                            Path.GetFullPath(Path.Combine(root, name))
                        with
                        | :? System.IO.PathTooLongException
                        | :? System.ArgumentException
                        | :? System.NotSupportedException ->
                            failwith $"Path.under: '{excerpt name}' is not a path this platform takes"

                    let sep = string Path.DirectorySeparatorChar
                    let prefix = if root.EndsWith sep then root else root + sep

                    // segment-wise, not prefix-string-wise: `/safe/uploads-evil`
                    // starts with `/safe/uploads` as a string and is not under
                    // it — the classic bug in every hand-rolled version
                    if joined = root || joined.StartsWith prefix then
                        VStr joined
                    else
                        escape ()
            | _ -> unreachable "the checker rejects 'Path.under' on these arguments"))

// the lexical normalize: collapse '.' and '..' segments in text — no
// filesystem touch, no cwd resolution, symlinks never followed. The
// third spelling beside its siblings: combine keeps '..' (paths you
// control), under refuses an escape (paths you do not), normalize
// collapses the text — for the legitimate escape (a project reference
// leaving its own directory) both siblings decline. A relative path
// keeps its leading '..'s; at an absolute root '..' swallows.
let pathNormalizeOn (windows: bool) (p: string) : string =
    let seps = if windows then [| '\\'; '/' |] else [| '/' |]

    // a Windows drive root ("C:/", "C:\\") is a root like "/" — platform-
    // gated so a POSIX file literally named "c:" stays an ordinary segment
    // [D:path-drive-root]
    let drive =
        windows
        && p.Length >= 3
        && System.Char.IsAsciiLetter p[0]
        && p[1] = ':'
        && Array.contains p[2] seps

    let rooted = drive || (p.Length > 0 && Array.contains p[0] seps)

    let segments =
        (if drive then p.Substring 3 else p).Split(seps, System.StringSplitOptions.RemoveEmptyEntries)

    // two leading separators name a root of their own on Windows
    // [D:path-unc-root]: a share (\\server\share), the device namespace
    // (\\.\) or the extended-length prefix (\\?\, with the drive or the
    // UNC\server\share after it). Its segments stand as written, and
    // '..' stops at it as at "/" and a drive root
    let rootSegments =
        if not (windows && p.Length >= 2 && Array.contains p[0] seps && Array.contains p[1] seps) then
            0
        else
            let isDrive (s: string) =
                s.Length = 2 && System.Char.IsAsciiLetter s[0] && s[1] = ':'

            match List.ofArray segments with
            | ("?" | ".") :: d :: _ when isDrive d -> 2
            | "?" :: unc :: _ when unc.Equals("UNC", System.StringComparison.OrdinalIgnoreCase) -> min segments.Length 4
            | ("?" | ".") :: _ -> 1
            | _ -> min segments.Length 2

    let out = ResizeArray<string>()

    for s in Array.skip rootSegments segments do
        match s with
        | "." -> ()
        | ".." ->
            if out.Count > 0 && out[out.Count - 1] <> ".." then
                out.RemoveAt(out.Count - 1)
            elif not rooted then
                out.Add ".."
        | s -> out.Add s

    // one output shape on every platform ([D:lf-output]'s sibling
    // law): '/' — Windows accepts it, and both porting receipts
    // normalize to it (the originals do .Replace('\\', "/"))
    let body = String.concat "/" (List.ofSeq out)

    if rootSegments > 0 then
        "//" + String.concat "/" (Array.take rootSegments segments) + "/" + body
    elif drive then
        p.Substring(0, 2) + "/" + body
    elif rooted then
        "/" + body
    elif body = "" then
        "."
    else
        body

let private pathNormalize (p: string) : string =
    pathNormalizeOn (System.OperatingSystem.IsWindows()) p

// one portable file name [D:path-name]: valid on Linux, macOS AND
// Windows, so the rule is the union of their refusals, the same on
// every host
let private nameMaxBytes = 255

// the Windows device names; COM0/LPT0 and the superscript digits are on
// Microsoft's reserved list too, and since Windows 8 the console names
// CONIN$/CONOUT$ are DOS devices in every directory
let private reservedDeviceNames =
    set [
        yield! [ "CON"; "PRN"; "AUX"; "NUL"; "CONIN$"; "CONOUT$" ]
        for d in [ "0"; "1"; "2"; "3"; "4"; "5"; "6"; "7"; "8"; "9"; "¹"; "²"; "³" ] do
            yield "COM" + d
            yield "LPT" + d
    ]

// the code points of a string, a lone surrogate as None (no UTF-8 form) —
// one at a time, never as a list: a name is at most 255 bytes, so the
// walks below stop there and bulk text costs a name's work
let private namePoints (s: string) : seq<string * int option> =
    seq {
        let mutable i = 0

        while i < s.Length do
            let c = s[i]

            if
                System.Char.IsHighSurrogate c
                && i + 1 < s.Length
                && System.Char.IsLowSurrogate s[i + 1]
            then
                yield s.Substring(i, 2), Some(System.Char.ConvertToUtf32(c, s[i + 1]))
                i <- i + 2
            elif System.Char.IsSurrogate c then
                yield string c, None
                i <- i + 1
            else
                yield string c, Some(int c)
                i <- i + 1
    }

let private utf8Len (cp: int) : int =
    if cp < 0x80 then 1
    elif cp < 0x800 then 2
    elif cp < 0x10000 then 3
    else 4

let private nameForbidden (cp: int option) : bool =
    match cp with
    | None -> true
    | Some c -> c < 0x20 || (c < 0x80 && "/\\<>:\"|?*".Contains(char c))

// a device name with or without an extension: the part before the first
// dot, trailing spaces dropped, case-insensitive
let private nameReserved (s: string) : bool =
    let stem =
        match s.IndexOf '.' with
        | -1 -> s
        | i -> s.Substring(0, i)

    reservedDeviceNames.Contains(stem.TrimEnd(' ').ToUpperInvariant())

let private nameBytes (s: string) : int =
    namePoints s |> Seq.sumBy (snd >> Option.map utf8Len >> Option.defaultValue 3)

let pathIsName (s: string) : bool =
    // no code point is shorter than one UTF-8 byte, so more UTF-16 units
    // than the byte limit is never a name: refused before any walk
    s.Length <= nameMaxBytes
    && s <> ""
    && s <> "."
    && s <> ".."
    && not (namePoints s |> Seq.exists (snd >> nameForbidden))
    && not (s.EndsWith ' ' || s.EndsWith '.')
    && not (nameReserved s)
    && nameBytes s <= nameMaxBytes

// truncate to the byte limit at a code-point boundary — never inside a
// surrogate pair or a UTF-8 sequence — replacing a forbidden code point
// with '_' when asked; the walk stops at the limit
let private nameTruncate (replaceForbidden: bool) (s: string) : string =
    let sb = System.Text.StringBuilder()
    let mutable bytes = 0
    use points = (namePoints s).GetEnumerator()
    let mutable more = true

    while more && points.MoveNext() do
        let text, cp = points.Current

        let text, n =
            if replaceForbidden && nameForbidden cp then
                "_", 1
            else
                text, cp |> Option.map utf8Len |> Option.defaultValue 3

        if bytes + n <= nameMaxBytes then
            sb.Append text |> ignore
            bytes <- bytes + n
        else
            more <- false

    sb.ToString()

let pathToName (s: string) : string =
    let trim (t: string) = t.TrimEnd(' ', '.')

    let named =
        match trim (nameTruncate true s) with
        | "" -> "_"
        | t -> t

    if nameReserved named then
        trim (nameTruncate false ("_" + named))
    else
        named

// home + XDG dirs [D:path-home], the one implementation the REPL's
// config/state paths also use: Windows maps to SpecialFolder
// (%APPDATA% / %LOCALAPPDATA%), POSIX to the XDG_* var else the ~
// fallback. Re-read per call — the environment can change. The typed
// home for expressions (a command word's `~` desugars to Path.home,
// [D:tilde]; `$HOME` never expands): injection-proof by construction.
// `$HOME` verbatim when set, as bash reads it — even a missing dir;
// the OS lookup only when unset; no home at all raises, never "" (an
// empty home would turn `~/x` into `/x`) [D:home-verbatim]. HOME and
// XDG_* are read through the `within env` overlay, as Env.tryGet reads
// them — the home a child would see [D:home-overlay]
let homeDir () : string =
    let home =
        Session.getEnv "HOME"
        |> Option.defaultWith (fun () -> System.Environment.GetFolderPath System.Environment.SpecialFolder.UserProfile)

    if home = "" then
        failwith "Path.home: no home directory — HOME is empty (or unset with no OS home); `~` and Path.home need one"

    home

let xdgDir (var: string) (fallback: string) : string =
    match Session.getEnv var with
    | None
    | Some "" -> System.IO.Path.Combine(homeDir (), fallback)
    | Some v -> v

let configDir () : string =
    if System.OperatingSystem.IsWindows() then
        System.Environment.GetFolderPath System.Environment.SpecialFolder.ApplicationData
    else
        xdgDir "XDG_CONFIG_HOME" ".config"

let stateDir () : string =
    if System.OperatingSystem.IsWindows() then
        System.Environment.GetFolderPath System.Environment.SpecialFolder.LocalApplicationData
    else
        xdgDir "XDG_STATE_HOME" ".local/state"

let cacheDir () : string =
    if System.OperatingSystem.IsWindows() then
        System.Environment.GetFolderPath System.Environment.SpecialFolder.LocalApplicationData
    else
        xdgDir "XDG_CACHE_HOME" ".cache"

let private pathMembers: (string * Ty * Value) list = [
    "extension", TFun(TStr, TStr), str1 "extension" Path.GetExtension
    "fileName", TFun(TStr, TStr), str1 "fileName" Path.GetFileName
    "stem", TFun(TStr, TStr), str1 "stem" Path.GetFileNameWithoutExtension
    "dir",
    TFun(TStr, TStr),
    str1 "dir" (fun s ->
        match Path.GetDirectoryName s with
        | null -> ""
        | d -> d)
    "combine", TFun(TStr, TFun(TStr, TStr)), pathCombineImpl
    "normalize", TFun(TStr, TStr), str1 "normalize" pathNormalize
    "isName",
    TFun(TStr, TBool),
    VBuiltin(fun v ->
        match v with
        | VStr s -> VBool(pathIsName s)
        | v -> unreachable $"the checker rejects 'isName' on {formatValue v}")
    "toName", TFun(TStr, TStr), str1 "toName" pathToName
    "under", TFun(TStr, TFun(TStr, TStr)), pathUnderImpl
    "relativeTo", TFun(TStr, TFun(TStr, TStr)), pathRelativeToImpl
    "glob", TFun(TStr, TSeq TStr), globImpl
    // the same walk for a pattern that is data [D:glob-pattern-at-call]
    "globPattern", TFun(TStr, TSeq TStr), globImpl
    // the program a command head would run [D:path-which]: the spawn's
    // own lookup, on the PATH the command runs with (the `within env`
    // layers [D:overlay-path]), PATHEXT on Windows
    "which",
    TFun(TStr, TNamed("Option", [ TStr ])),
    VBuiltin(fun v ->
        match v with
        | VStr prog -> Extern.which (Proc.spawnPairs None []) prog |> Option.map VStr |> vOpt
        | v -> unreachable $"the checker rejects 'Path.which' on {formatValue v}")
    // is the program there [D:path-has]: `Path.which` as a bool, and the
    // test that lets a statement name a program the machine may lack
    "has",
    TFun(TStr, TBool),
    VBuiltin(fun v ->
        match v with
        | VStr prog -> VBool((Extern.which (Proc.spawnPairs None []) prog).IsSome)
        | v -> unreachable $"the checker rejects 'Path.has' on {formatValue v}")
    // home + XDG dirs [D:path-home] — the typed replacement for `~`/`$HOME`
    // (weir expands nothing in argv): `cat $"{Path.home ()}/.bashrc"`
    "home", TFun(TUnit, TStr), VBuiltin(fun _ -> VStr(homeDir ()))
    "configHome", TFun(TUnit, TStr), VBuiltin(fun _ -> VStr(configDir ()))
    "stateHome", TFun(TUnit, TStr), VBuiltin(fun _ -> VStr(stateDir ()))
    "cacheHome", TFun(TUnit, TStr), VBuiltin(fun _ -> VStr(cacheDir ()))
    // the query (pure): the system temp root, no trailing separator
    "tempRoot",
    TFun(TUnit, TStr),
    VBuiltin(fun _ ->
        VStr(
            System.IO.Path
                .GetTempPath()
                .TrimEnd(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar)
        ))
    // the creator (side effect visible in the name): a fresh unique
    // dir, `within tmp`'s spelling exactly (weir-tmp- prefix, guid);
    // cleanup is the caller's or the OS's — `within tmp` is the
    // scoped-cleanup spelling
    "newTempDir",
    TFun(TUnit, TStr),
    VBuiltin(fun _ ->
        // the run-time half of plan's refusal [D:plan-unrecorded-writes]:
        // a call reached through a helper's parameter is one the checker
        // cannot name
        if PlanMode.active () then
            failwith
                "'Path.newTempDir' is refused inside 'plan' — it creates a directory for real, and a dry run changes nothing; make the directory outside the plan"

        let dir =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"weir-tmp-{System.Guid.NewGuid():N}")

        Session.createPrivateDir dir
        VStr dir)
]

let private optionIterImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun opt ->
            match opt with
            | VUnion("Some", Some v) ->
                apply f v |> ignore
                VUnit
            | VUnion("None", None) -> VUnit
            | v -> unreachable $"the checker rejects 'Option.iter' on {formatValue v}"))

// fallback first so the pipe reads data-last (F#'s order):
// `opt |> Option.orElse fallback`. Stays in Option, where
// defaultValue unwraps. The fallback is an ordinary (eager) argument;
let private optionOrElseImpl: Value =
    VBuiltin(fun fallback ->
        VBuiltin(fun opt ->
            match opt with
            | VUnion("Some", _) -> opt
            | VUnion("None", None) -> fallback
            | v -> unreachable $"the checker rejects 'Option.orElse' on {formatValue v}"))

// the lazy twin of orElse — defaultWith's shape [D:gap-a-remainder]: the
// fallback is a thunk, run only on None, so an expensive second lookup
// does not fire when the first hit
let private optionOrElseWithImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun opt ->
            match opt with
            | VUnion("Some", _) -> opt
            | VUnion("None", None) -> apply f VUnit
            | v -> unreachable $"the checker rejects 'Option.orElseWith' on {formatValue v}"))

let private optionIsSomeImpl (want: bool) (who: string) : Value =
    VBuiltin(fun opt ->
        match opt with
        | VUnion("Some", _) -> VBool want
        | VUnion("None", None) -> VBool(not want)
        | v -> unreachable $"the checker rejects '{who}' on {formatValue v}")

let private optionMembers: (string * Ty * Value) list = [
    "isSome", TFun(TNamed("Option", [ tA ]), TBool), optionIsSomeImpl true "Option.isSome"
    "isNone", TFun(TNamed("Option", [ tA ]), TBool), optionIsSomeImpl false "Option.isNone"
    "iter", TFun(TFun(tA, TUnit), TFun(TNamed("Option", [ tA ]), TUnit)), optionIterImpl
    "orElse", TFun(TNamed("Option", [ tA ]), TFun(TNamed("Option", [ tA ]), TNamed("Option", [ tA ]))), optionOrElseImpl
    "orElseWith",
    TFun(TFun(TUnit, TNamed("Option", [ tA ])), TFun(TNamed("Option", [ tA ]), TNamed("Option", [ tA ]))),
    optionOrElseWithImpl
    "map", TFun(TFun(tA, tB), TFun(TNamed("Option", [ tA ]), TNamed("Option", [ tB ]))), mapOptionImpl
    "bind",
    TFun(TFun(tA, TNamed("Option", [ tB ])), TFun(TNamed("Option", [ tA ]), TNamed("Option", [ tB ]))),
    optionBindImpl
    "flatten", TFun(TNamed("Option", [ TNamed("Option", [ tA ]) ]), TNamed("Option", [ tA ])), optionFlattenImpl
    "defaultValue", TFun(tA, TFun(TNamed("Option", [ tA ]), tA)), defaultToImpl
    "defaultWith", TFun(TFun(TUnit, tA), TFun(TNamed("Option", [ tA ]), tA)), defaultWithImpl
]

// Result [D:try-form]: what `e |> try result` produces — F#'s shape, the
// few members a caller of `try result` reaches for
let private tE = TVar "e"
let private resultTy a = TNamed("Result", [ a; tE ])

let private resultMapImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun r ->
            match r with
            | VUnion("Ok", Some v) -> VUnion("Ok", Some(apply f v))
            | VUnion("Error", Some _) -> r
            | v -> unreachable $"the checker rejects 'Result.map' on {formatValue v}"))

let private resultBindImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun r ->
            match r with
            | VUnion("Ok", Some v) -> apply f v
            | VUnion("Error", Some _) -> r
            | v -> unreachable $"the checker rejects 'Result.bind' on {formatValue v}"))

let private resultMapErrorImpl: Value =
    VBuiltin(fun f ->
        VBuiltin(fun r ->
            match r with
            | VUnion("Ok", Some _) -> r
            | VUnion("Error", Some e) -> VUnion("Error", Some(apply f e))
            | v -> unreachable $"the checker rejects 'Result.mapError' on {formatValue v}"))

let private resultDefaultValueImpl: Value =
    VBuiltin(fun fallback ->
        VBuiltin(fun r ->
            match r with
            | VUnion("Ok", Some v) -> v
            | VUnion("Error", Some _) -> fallback
            | v -> unreachable $"the checker rejects 'Result.defaultValue' on {formatValue v}"))

let private resultToOptionImpl: Value =
    VBuiltin(fun r ->
        match r with
        | VUnion("Ok", Some v) -> VUnion("Some", Some v)
        | VUnion("Error", Some _) -> VUnion("None", None)
        | v -> unreachable $"the checker rejects 'Result.toOption' on {formatValue v}")

let private resultIsOkImpl: Value =
    VBuiltin(fun r ->
        match r with
        | VUnion("Ok", Some _) -> VBool true
        | VUnion("Error", Some _) -> VBool false
        | v -> unreachable $"the checker rejects 'Result.isOk' on {formatValue v}")

let private resultMembers: (string * Ty * Value) list = [
    "map", TFun(TFun(tA, tB), TFun(resultTy tA, resultTy tB)), resultMapImpl
    "bind", TFun(TFun(tA, resultTy tB), TFun(resultTy tA, resultTy tB)), resultBindImpl
    "mapError", TFun(TFun(tE, TVar "f"), TFun(resultTy tA, TNamed("Result", [ tA; TVar "f" ]))), resultMapErrorImpl
    "defaultValue", TFun(tA, TFun(resultTy tA, tA)), resultDefaultValueImpl
    "toOption", TFun(resultTy tA, TNamed("Option", [ tA ])), resultToOptionImpl
    "isOk", TFun(resultTy tA, TBool), resultIsOkImpl
]

// Args — script-only scanners over the invocation argv (Session.ScriptArgs;
// empty in the REPL by design). One spelling per call, as written on
// the command line [D:surface-0-1].
let private argsFlagImpl: Value =
    VBuiltin(fun l ->
        match l with
        | VStr flag -> VBool(Session.ScriptArgs |> List.contains flag)
        | v -> unreachable $"the checker rejects 'Args.flag' on {formatValue v}")

let private argsValueImpl: Value =
    VBuiltin(fun l ->
        match l with
        | VStr flag ->
            Session.ScriptArgs
            |> Seq.pairwise
            |> Seq.tryPick (fun (f, v) -> if f = flag then Some(VStr v) else None)
            |> vOpt
        | v -> unreachable $"the checker rejects 'Args.value' on {formatValue v}")

let private argsMembers: (string * Ty * Value) list = [
    "flag", TFun(TStr, TBool), argsFlagImpl
    "value", TFun(TStr, TNamed("Option", [ TStr ])), argsValueImpl
]

let envVarDef: RecordDef = {
    Name = "EnvVar"
    Params = []
    Fields = [ "name", TStr; "value", TStr ]
    Attrs = Map.empty
    OrdKey = []
    Docs = Map.empty
}

// Env.fromFile parses the dotenv subset only: KEY=VALUE, optional
// single/double quotes around the value, # full-line and trailing
// comments, blank lines. No export keyword, no $VAR references, no
// command substitution — sourcing is shell evaluation; this is a
// parser, and anything needing evaluation is a per-line boundary
// error naming the sh escape. (The formalization scanner is not
// reused here: it speaks weir-string quote rules and lives in a later
// compile unit; dotenv's quoting is its own three-case grammar.)
let private dotenvEscape =
    "this .env line needs shell semantics; use sh -c \"set -a; . file; ...\""

let private parseDotenvLine (path: string) (lineNo: int) (raw: string) : (string * string) option =
    let bad (why: string) =
        failwith $"{quoteData path}:{lineNo}: {why} — {dotenvEscape}"

    let line = raw.Trim()

    if line = "" || line.StartsWith "#" then
        None
    elif line.StartsWith "export " then
        bad "the export keyword is shell syntax"
    else
        match line.IndexOf '=' with
        | -1 -> bad "not a KEY=VALUE line"
        | eq ->
            let key = line.Substring(0, eq).TrimEnd()

            let keyOk =
                key.Length > 0
                && (System.Char.IsLetter key[0] || key[0] = '_')
                && key |> Seq.forall (fun c -> System.Char.IsLetterOrDigit c || c = '_')

            if not keyOk then
                bad $"invalid key '{excerpt key}'"

            let rest = line.Substring(eq + 1).TrimStart()

            let closedQuote (q: char) =
                let close = rest.IndexOf(q, 1)

                if close < 0 then
                    bad $"unterminated {q} quote"

                let value = rest.Substring(1, close - 1)
                let tail = rest.Substring(close + 1).TrimStart()

                if tail <> "" && not (tail.StartsWith "#") then
                    bad "text after the closing quote"

                value

            let value =
                if rest.StartsWith "\"" then
                    let v = closedQuote '"'

                    if v.Contains '$' || v.Contains '`' then
                        bad "shell expansion in a double-quoted value"

                    v
                elif rest.StartsWith "'" then
                    // single quotes are shell-literal: $ is just a character
                    closedQuote '\''
                else
                    let cut =
                        match rest.IndexOf '#' with
                        | i when i > 0 && System.Char.IsWhiteSpace rest[i - 1] -> rest.Substring(0, i)
                        | _ -> rest

                    let v = cut.TrimEnd()

                    if v.Contains '$' || v.Contains '`' then
                        bad "shell expansion in an unquoted value"

                    if v |> Seq.exists System.Char.IsWhiteSpace then
                        bad "unquoted value with spaces"

                    v

            Some(key, value)

// read once, at the call [D:env-fromfile-bind-once]: the bound env is a
// snapshot, so a later edit or delete of the file changes nothing, and
// a bad line is refused where the env is built, not at its first reader
let private envFromFileImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VStr path ->
            let resolved = Session.resolveFs path
            PlanMode.checkRead "Env.fromFile" resolved

            // the File-family guards, in Env.fromFile's own words —
            // a missing .env must not leak
            // FileNotFoundException's text [D:transport-words]
            if Directory.Exists resolved then
                failwith $"Env.fromFile: {quoteData resolved} is a directory"

            if not (File.Exists resolved) then
                failwith $"Env.fromFile: no such file: {quoteData resolved}"

            let lines =
                try
                    readLinesShared resolved |> List.ofSeq
                with
                | :? System.UnauthorizedAccessException ->
                    failwith $"Env.fromFile: permission denied: {quoteData resolved}"
                | :? System.IO.IOException as e ->
                    failwith $"Env.fromFile: cannot access {quoteData resolved} — {quoteData e.Message}"

            VSeq(
                lines
                |> List.indexed
                |> List.choose (fun (i, raw) -> parseDotenvLine path (i + 1) raw)
                |> List.map (fun (k, value) -> recordOf envVarDef [ "name", VStr k; "value", VStr value ])
            )
        | v -> unreachable $"the checker rejects 'Env.fromFile' on {formatValue v}")

// Env.pair / Env.ofPairs [D:seq-fold] — inline-env construction
// for a known nominal type (not an anonymous-records case).
let private envPairImpl: Value =
    VBuiltin(fun n ->
        VBuiltin(fun v ->
            match n, v with
            // the `NAME=$s` desugar admits a Secret [D:secret]
            | VStr n, (VStr v | VSecret v) ->
                Proc.envKeyRefusal "Env.pair" n
                recordOf envVarDef [ "name", VStr n; "value", VStr v ]
            | _ -> unreachable "the checker rejects 'Env.pair' on these arguments"))

let private envOfPairsImpl: Value =
    VBuiltin(fun sv ->
        match sv with
        | VSeq items ->
            // forced here so a bad key is refused where the env is built,
            // not at its first reader [D:env-key-refusal]
            VSeq(
                items
                |> Seq.map (fun p ->
                    match p with
                    | VTuple [ VStr n; VStr v ] ->
                        Proc.envKeyRefusal "Env.ofPairs" n
                        recordOf envVarDef [ "name", VStr n; "value", VStr v ]
                    | v -> unreachable $"the checker rejects 'Env.ofPairs' elements: {formatValue v}")
                |> List.ofSeq
            )
        | v -> unreachable $"the checker rejects 'Env.ofPairs' on {formatValue v}")

// Env.vars under an overlay snapshot (None = the live overlay at force);
// the bare value captures an enclosing `within env` at eval
// [D:ambient-capture-within] [D:env-overlay-read]
let private envVarsFor (snap: (string * string) list list option) : Value =
    VSeq(
        Seq.delay (fun () ->
            // hashtable order is noise [D:ls-sort]: sorted by name,
            // the same code-point rule. (fromFile/ofPairs stay in given
            // order — there the order is the author's information,
            // the DMap argument.)
            Session.envVarsIn (snap |> Option.defaultWith Session.envOverlay)
            |> Seq.sortWith (fun (a, _) (b, _) -> CodePoints.compare a b)
            |> Seq.map (fun (k, v) -> recordOf envVarDef [ "name", VStr k; "value", VStr v ]))
    )

let private envVarsImpl: Value = envVarsFor None

// Env — process environment [D:typed-env]
let private envMembers: (string * Ty * Value) list = [
    "pair", TFun(TStr, TFun(TStr, TNamed("EnvVar", []))), envPairImpl
    "ofPairs", TFun(TSeq(TTuple [ TStr; TStr ]), listTy (TNamed("EnvVar", []))), lists 1 envOfPairsImpl
    "tryGet",
    TFun(TStr, TNamed("Option", [ TStr ])),
    VBuiltin(fun v ->
        match v with
        | VStr name ->
            // the `within env` overlay included [D:env-overlay-read]
            Session.getEnv name |> Option.map VStr |> vOpt
        | v -> unreachable $"the checker rejects 'Env.tryGet' on {formatValue v}")
    // the one-var string forms [D:env-need-getor]: Env.tryGet's read
    // (overlay included, set-but-empty is set) with the unwrap built in
    "get",
    TFun(TStr, TStr),
    VBuiltin(fun v ->
        match v with
        | VStr name ->
            match Session.getEnv name with
            | Some value -> VStr value
            | None -> failwith $"Env.get: {excerpt name} is not set"
        | v -> unreachable $"the checker rejects 'Env.get' on {formatValue v}")
    "getOr",
    TFun(TStr, TFun(TStr, TStr)),
    VBuiltin(fun n ->
        VBuiltin(fun d ->
            match n, d with
            | VStr name, VStr dflt -> VStr(Session.getEnv name |> Option.defaultValue dflt)
            | _ -> unreachable "the checker rejects 'Env.getOr' on these arguments"))
    "vars", TSeq(TNamed(envVarDef.Name, [])), envVarsImpl
    "fromFile", TFun(TStr, listTy (TNamed(envVarDef.Name, []))), lists 1 envFromFileImpl
]

// the read-side guards [D:sized-findings]: reads must give the same
// weir-shaped messages as the delete side, never raw .NET exception
// text. Pre-check the common failures with the delete side's shapes
// (the path named, no second family); wrap the residual (permissions,
// exotic IO) so no raw .NET message reaches a user. Encoding never
// throws here — ReadAllLines substitutes replacement chars, so
// is-a-directory / not-found / permission are the whole enumerable
// surface.
// a symlink whose final target is missing (or a link loop): the path
// exists as a row, but there is nothing to read through it
let private isDangling (r: string) : bool =
    let fi = FileInfo r

    not (isNull fi.LinkTarget)
    // the kernel is asked first [D:link-target-asked]: `/dev/stdin` on a
    // pipe is a link whose target TEXT (`pipe:[…]`) is no path, while
    // what it leads to is there and readable
    && Session.followsTo r <> Some true
    && (try
            match fi.ResolveLinkTarget true with
            | null -> true
            | t -> not t.Exists
        with :? System.IO.IOException ->
            true)

let private readGuard (op: string) (r: string) : unit =
    if System.IO.Directory.Exists r then
        failwith $"{op}: {quoteData r} is a directory"
    elif not (File.Exists r) then
        failwith $"{op}: no such file: {quoteData r}"
    elif isDangling r then
        failwith $"{op}: dangling symlink: {quoteData r} — its target does not exist"


// what a mutation's preconditions ask of the filesystem
// [D:plan-preconditions]: the real one for a direct call and Plan.apply,
// the plan's simulated one at capture — one set of checks, so a plan
// refuses at capture exactly what the direct call would
type private FsProbe = {
    Kind: string -> int // 0 absent, 1 file, 2 dir, 4 another entry
    IsDir: string -> bool // Kind = 2, in one stat
    EmptyDir: string -> bool
    Dangling: string -> bool
    Canon: string -> string // every symlink followed
    Looped: string -> bool
} // its symlinks loop (ELOOP)

let private realProbe = {
    Kind = PlanMode.realKind
    IsDir = System.IO.Directory.Exists
    EmptyDir = fun r -> System.IO.Directory.EnumerateFileSystemEntries r |> Seq.isEmpty
    Dangling = isDangling
    Canon = PlanMode.realCanon
    Looped = PlanMode.realLooped
}

let private planProbe = {
    Kind = PlanMode.simKind
    IsDir = PlanMode.simIsDir
    EmptyDir = PlanMode.simEmptyDir
    Dangling = PlanMode.simDangling isDangling
    Canon = PlanMode.simCanon
    Looped = PlanMode.simLooped
}

// a new entry's parent must be a directory
let private requireParent (pr: FsProbe) (op: string) (r: string) : unit =
    let parent = System.IO.Path.GetDirectoryName r

    if not (isNull parent) && parent <> "" && not (pr.IsDir parent) then
        failwith $"{op}: no such directory: {quoteData parent}"

let private preWrite (pr: FsProbe) (op: string) (r: string) : unit =
    if pr.IsDir r then
        failwith $"{op}: {quoteData r} is a directory"
    elif pr.Looped r then
        failwith $"{op}: cannot access {quoteData r} — Too many levels of symbolic links"
    else
        requireParent pr op r

        // a write follows its links: where it lands needs a directory too
        let c = pr.Canon r

        if c <> r then
            let parent = System.IO.Path.GetDirectoryName c

            if not (isNull parent) && parent <> "" && not (pr.IsDir parent) then
                failwith $"{op}: no such directory: {quoteData parent} — the symlink {quoteData r} points into it"

let private writeGuard (op: string) (r: string) : unit = preWrite realProbe op r

let private ioGuarded (op: string) (r: string) (f: unit -> 'a) : 'a =
    try
        f ()
    with
    | :? System.UnauthorizedAccessException -> failwith $"{op}: permission denied: {quoteData r}"
    | :? System.IO.IOException as e -> failwith $"{op}: cannot access {quoteData r} — {quoteData e.Message}"

// ---- plan/apply capture [D:plan-apply] ------------------------------
// The mutation builtins consult PlanMode: inside a `plan` block they
// capture an PlanOp (a `VUnion` of the prelude `PlanOp` type) and return
// VUnit instead of performing. Ambient reads do not call these — they
// run. Each helper returns Some VUnit (captured — the builtin returns
// it) or None (not planning — the builtin performs). The PlanOp carries
// the user's path (apply re-resolves through the normal builtin); the
// resolved path is the known-after-apply target key. Content is
// forced here (ruling 6: every plan is all-data, preview == apply) —
// a lazy `seq<string>` captured raw would let a read run at apply
// time, breaking the snapshot; forcing now runs its reads under the
// plan's own frame (a nested mutation in the content is
// captured/refused).

/// a captured op checks its preconditions at capture against the plan's
/// simulated filesystem, as outside a plan [D:plan-preconditions]
/// (ruling R4): a plan never holds an op certain to fail at apply
/// capture a WriteFile op (File.write) or WriteFileAtomic (File.writeAtomic,
/// applied through the atomic path [D:plan-writeatomic]): force the
/// content seq to data now.
/// The captured path is the resolved absolute path [D:plan-path-bound]:
/// the target is fixed at capture, so apply writes exactly the previewed
/// location regardless of the apply-time cwd.
let private capWrite (op: string) (case: string) (resolved: string) (lines: Value seq) : Value option =
    if PlanMode.active () then
        let snapshot = lines |> List.ofSeq // FORCE: snapshot content at plan time
        preWrite planProbe op resolved
        PlanMode.capture (VUnion(case, Some(VTuple [ VStr resolved; VSeq snapshot ]))) [ resolved ]
        Some VUnit
    else
        None

/// capture a one-path op (DeleteFile / MakeDir / DeleteDir): stores the
/// resolved absolute path [D:plan-path-bound]
let private capPath1 (pre: FsProbe -> unit) (case: string) (resolved: string) : Value option =
    if PlanMode.active () then
        pre planProbe
        PlanMode.capture (VUnion(case, Some(VStr resolved))) [ resolved ]
        Some VUnit
    else
        None

/// capture a two-path op (CopyFile / Move): the destination is the target a
/// later read would see stale, and a move's source (a copy's is only
/// read). Both
/// paths are stored resolved absolute [D:plan-path-bound] — apply
/// replays the exact captured source and destination, cwd-independent.
let private capPath2 (pre: FsProbe -> unit) (case: string) (resolvedSrc: string) (resolvedDst: string) : Value option =
    if PlanMode.active () then
        pre planProbe

        // a move also changes its source (gone after apply) [D:plan-stale-reads]
        let targets =
            match case with
            | "MoveFile"
            | "MoveDir" -> [ resolvedSrc; resolvedDst ]
            | _ -> [ resolvedDst ]

        PlanMode.capture (VUnion(case, Some(VTuple [ VStr resolvedSrc; VStr resolvedDst ]))) targets
        Some VUnit
    else
        None

/// a mutation builtin with no PlanOp in v1 refuses inside a plan
/// [D:plan-apply] — the kind-first discipline: an uncaptured mutation
/// cannot silently perform under a plan. File.append/writeBytes are the
/// two fs.write members outside the v1 PlanOp union.
let private refuseInPlan (op: string) (why: string) : Value option =
    if PlanMode.active () then
        failwith
            $"{op}: no PlanOp in v1 — {why}; a plan captures File.write/writeAtomic/writeText/delete/copy/move, Dir.create/delete/deleteAll/move/copy, and mutating Http.send. Restructure to those, or run this outside the plan"
    else
        None

// File.writeText's performer [D:file-write-text]: the string's UTF-8
// bytes, nothing added
let private doWriteText (op: string) (r: string) (text: string) : unit =
    writeGuard op r

    ioGuarded op r (fun () ->
        let b = utf8Strict.GetBytes text

        match Session.openPolledWrite r with
        | Some s ->
            use s = s
            s.Write(b, 0, b.Length)
        | None -> System.IO.File.WriteAllBytes(r, b))

// the performers [D:plan-apply]: one body per mutation, shared by the
// direct builtin and Plan.apply's replay of its PlanOp, so an applied plan
// runs exactly the direct call's checks. `op` names the caller in messages.
let private requireFileIn (pr: FsProbe) (op: string) (r: string) (dirHint: string) : unit =
    let k = pr.Kind r

    if k = 2 then
        failwith $"{op}: {quoteData r} is a directory — {dirHint}"

    if k <> 1 then
        failwith $"{op}: no such file: {quoteData r}"

let private preFileDelete (pr: FsProbe) (op: string) (r: string) : unit =
    requireFileIn pr op r "Dir.delete removes a directory"

let private doFileDelete (op: string) (r: string) : unit =
    preFileDelete realProbe op r
    ioGuarded op r (fun () -> System.IO.File.Delete r)

let private refuseExistingDst (pr: FsProbe) (op: string) (dst: string) : unit =
    if pr.Kind dst <> 0 then
        failwith $"{op}: destination exists: {quoteData dst}"

let private preFileCopy (pr: FsProbe) (op: string) (src: string) (dst: string) : unit =
    requireFileIn pr op src "Dir.copy copies a directory"

    if pr.Dangling src then
        failwith $"{op}: dangling symlink: {quoteData src} — its target does not exist"

    refuseExistingDst pr op dst
    requireParent pr op dst

let private doFileCopy (op: string) (src: string) (dst: string) : unit =
    preFileCopy realProbe op src dst

    ioGuarded op src (fun () ->
        if Session.isFifo src then
            // a FIFO source is read as File.read's is, so a cut stops it
            // [D:fifo-ops-polled]
            withReadStream src (fun from ->
                use into = new FileStream(dst, FileMode.CreateNew, FileAccess.Write)
                from.CopyTo into)
        else
            System.IO.File.Copy(src, dst))

let private preFileMove (pr: FsProbe) (op: string) (src: string) (dst: string) : unit =
    requireFileIn pr op src "Dir.move moves a directory"

    refuseExistingDst pr op dst
    requireParent pr op dst

// a rename's cross-filesystem failure (EXDEV) [D:dir-move-cross-device]
let private crossDevice (src: string) (dst: string) (e: System.IO.IOException) : bool =
    if System.OperatingSystem.IsWindows() then
        not (
            System.String.Equals(
                System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath src),
                System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath dst),
                System.StringComparison.OrdinalIgnoreCase
            )
        )
    else
        e.HResult = 18 // EXDEV on Linux and macOS

let private ioReason (e: exn) : string =
    match e with
    | :? System.UnauthorizedAccessException -> "permission denied"
    | e -> e.Message

let private renamedInPlace (op: string) (src: string) (dst: string) : bool =
    try
        System.IO.Directory.Move(src, dst)
        true
    with
    | :? System.UnauthorizedAccessException -> failwith $"{op}: permission denied: {quoteData src}"
    | :? System.IO.IOException as e when crossDevice src dst e -> false
    | :? System.IO.IOException as e -> failwith $"{op}: cannot access {quoteData src} — {quoteData e.Message}"

let private doFileMove (op: string) (src: string) (dst: string) : unit =
    preFileMove realProbe op src dst

    match System.IO.FileInfo(src).LinkTarget with
    | null -> ioGuarded op src (fun () -> System.IO.File.Move(src, dst))
    | target ->
        // a symlink moves as the LINK, its target text verbatim, dangling
        // or not — File.Move's cross-filesystem fallback would copy what
        // it points at [D:file-move-link]. Directory.Move is the bare
        // rename(2), EXDEV surfacing as an IOException, as Dir.move uses.
        if not (renamedInPlace op src dst) then
            try
                System.IO.File.CreateSymbolicLink(dst, target) |> ignore
            with e ->
                failwith
                    $"{op}: cannot move the link {quoteData src} to {quoteData dst} across filesystems ({quoteData (ioReason e)}); the source is unchanged"

            try
                System.IO.File.Delete src
            with e ->
                failwith
                    $"{op}: linked {quoteData dst} across filesystems, but could not remove the source link {quoteData src} — {quoteData (ioReason e)}"

// mkdir -p: a file at the path or at any ancestor blocks it
let private preDirCreate (pr: FsProbe) (op: string) (r: string) : unit =
    let rec ancestors (p: string) =
        match System.IO.Path.GetDirectoryName p with
        | null
        | "" -> [ p ]
        | parent when parent = p -> [ p ]
        | parent -> p :: ancestors parent

    ancestors r
    |> List.rev
    |> List.tryFind (fun p -> pr.Kind p = 1)
    |> Option.iter (fun f -> failwith $"{op}: {quoteData f} is a file — a directory cannot be created there")

let private doDirCreate (op: string) (r: string) : unit =
    // mkdir -p: parents created, existing = the post-condition
    preDirCreate realProbe op r
    ioGuarded op r (fun () -> System.IO.Directory.CreateDirectory r |> ignore)

let private requireDirIn (pr: FsProbe) (op: string) (r: string) : unit =
    match pr.Kind r with
    | 2 -> ()
    | 1 -> failwith $"{op}: {quoteData r} is not a directory"
    | _ -> failwith $"{op}: no such directory: {quoteData r}"

let private requireDir (op: string) (r: string) : unit = requireDirIn realProbe op r

let private preDirDelete (pr: FsProbe) (op: string) (r: string) : unit =
    requireDirIn pr op r

    if not (pr.EmptyDir r) then
        failwith $"{op}: not empty: {quoteData r} — Dir.deleteAll removes a tree"

let private doDirDelete (op: string) (r: string) : unit =
    requireDir op r

    ioGuarded op r (fun () ->
        preDirDelete realProbe op r
        System.IO.Directory.Delete r)

let private doDirDeleteAll (op: string) (r: string) : unit =
    requireDir op r
    ioGuarded op r (fun () -> System.IO.Directory.Delete(r, true))

// a destination inside the source: a copy would copy into itself, a
// move cannot happen (EINVAL). Symlinks are followed on the
// destination's parent and — for a copy, which reads through a final
// link — the source, so a link cannot hide the nesting; a move renames
// a final link itself
let private refuseIntoSelf (pr: FsProbe) (op: string) (followSrc: bool) (src: string) (dst: string) : unit =
    let sep = string System.IO.Path.DirectorySeparatorChar

    let trim (p: string) =
        System.IO.Path.TrimEndingDirectorySeparator p

    let underParent (p: string) =
        let full = trim (System.IO.Path.GetFullPath p)

        match System.IO.Path.GetDirectoryName full with
        | null -> full
        | parent -> System.IO.Path.Combine(pr.Canon parent, System.IO.Path.GetFileName full)

    let fs = trim (if followSrc then pr.Canon src else underParent src)
    let fd = trim (underParent dst)

    let cmp =
        if System.OperatingSystem.IsLinux() then
            System.StringComparison.Ordinal
        else
            System.StringComparison.OrdinalIgnoreCase

    if fd.StartsWith(fs + sep, cmp) || System.String.Equals(fd, fs, cmp) then
        failwith $"{op}: destination {quoteData dst} is inside the source {quoteData src}"

let private preDirMove (pr: FsProbe) (op: string) (src: string) (dst: string) : unit =
    requireDirIn pr op src
    refuseExistingDst pr op dst
    refuseIntoSelf pr op false src dst
    requireParent pr op dst


// copying a directory means copying its contents — there is no
// non-recursive reading, so the delete/deleteAll naming split does
// not repeat here (no Dir.copyAll) [D:sized-findings]. The family's
// overwrite rule: refuse an existing destination; Dir.deleteAll is the
// deliberate replace spelling. A symlink inside the tree is copied as a
// link (dangling ones too), never followed — `cp -a`'s reading; a FIFO,
// socket or device is recreated, never opened [D:dircopy-special]; a
// destination inside the source would copy into itself, so it refuses.
let private preDirCopy (pr: FsProbe) (op: string) (src: string) (dst: string) : unit =
    requireDirIn pr op src
    refuseExistingDst pr op dst
    refuseIntoSelf pr op true src dst
    requireParent pr op dst

// the tree copy itself (no preflight): Dir.copy's body and Dir.move's
// cross-filesystem fallback share it, so both keep one reading of links
// and special files. Each directory keeps its permission bits, set once
// its contents are in (a read-only source directory must still be
// filled) — `cp -R`'s and `mv`'s reading, never the umask default
// [D:dir-copy-modes]; the move also keeps directory mtimes, as `mv` does.
let private copyTree (op: string) (keepTimes: bool) (src: string) (dst: string) : unit =
    let unix = not (System.OperatingSystem.IsWindows())

    let rec go (s: string) (d: string) =
        // the copy's directory is its owner's alone until it has the
        // source's own mode, set below once it is full [D:dircopy-private]:
        // under the umask's default a private tree's files could be read
        // while they were being copied, and for good if the copy was cut
        if unix then
            System.IO.Directory.CreateDirectory(
                d,
                System.IO.UnixFileMode.UserRead
                ||| System.IO.UnixFileMode.UserWrite
                ||| System.IO.UnixFileMode.UserExecute
            )
            |> ignore
        else
            System.IO.Directory.CreateDirectory d |> ignore

        let srcInfo = DirectoryInfo s

        for e in srcInfo.EnumerateFileSystemInfos() do
            let target = System.IO.Path.Combine(d, e.Name)

            match e.LinkTarget with
            | null ->
                match e with
                | :? DirectoryInfo -> go e.FullName target
                | _ ->
                    // a FIFO, socket or device is recreated, never
                    // opened — `cp -R`'s reading [D:dircopy-special]
                    match Session.specialFile e.FullName with
                    | Some special ->
                        Session.makeSpecialFile target special
                        |> Option.iter (fun why ->
                            failwith $"{op}: cannot create the special file {quoteData target} — {why}")
                    | None -> System.IO.File.Copy(e.FullName, target)
            | link ->
                match e with
                | :? DirectoryInfo -> System.IO.Directory.CreateSymbolicLink(target, link) |> ignore
                | _ -> System.IO.File.CreateSymbolicLink(target, link) |> ignore

        if unix then
            System.IO.File.SetUnixFileMode(d, srcInfo.UnixFileMode)

        if keepTimes then
            System.IO.Directory.SetLastWriteTimeUtc(d, srcInfo.LastWriteTimeUtc)

    // a source that is itself a link is copied as the link it is, like
    // every link below it [D:dircopy-link] — `cp -R`'s reading of a link
    // named as the source, and what Dir.move does with one
    match (DirectoryInfo src).LinkTarget with
    | null -> go src dst
    | link -> System.IO.Directory.CreateSymbolicLink(dst, link) |> ignore

let private doDirCopy (op: string) (src: string) (dst: string) : unit =
    preDirCopy realProbe op src dst
    ioGuarded op src (fun () -> copyTree op false src dst)

// rename(2) cannot cross a filesystem (EXDEV); `mv`'s answer is the
// move's: copy the tree, then delete the source [D:dir-move-cross-device].
// A failed copy removes its partial destination and leaves the source
// whole; every message names both paths.
let private doDirMove (op: string) (src: string) (dst: string) : unit =
    preDirMove realProbe op src dst

    if not (renamedInPlace op src dst) then
        // a final symlink moves as the link, its target text verbatim —
        // what the rename would have done; nothing is read through it
        // [D:dir-move-cross-device]
        match System.IO.DirectoryInfo(System.IO.Path.TrimEndingDirectorySeparator src).LinkTarget with
        | null ->
            // the fallback READS through the source's final symlink (a copy,
            // not a rename), so the copy-side refusal — links followed — is
            // the one that decides the nesting
            refuseIntoSelf realProbe op true src dst

            try
                copyTree op true src dst
            with e ->
                let leftover =
                    try
                        if System.IO.Directory.Exists dst then
                            System.IO.Directory.Delete(dst, true)

                        ""
                    with ce ->
                        $"; the partial copy at {quoteData dst} could not be removed ({quoteData (ioReason ce)})"

                failwith
                    $"{op}: cannot move {quoteData src} to {quoteData dst} across filesystems — the copy failed ({quoteData (ioReason e)}); the source is unchanged{leftover}"

            try
                System.IO.Directory.Delete(src, true)
            with e ->
                failwith
                    $"{op}: copied {quoteData src} to {quoteData dst} across filesystems, but could not remove the source — {quoteData (ioReason e)}"
        | target ->
            try
                System.IO.Directory.CreateSymbolicLink(dst, target) |> ignore
            with e ->
                failwith
                    $"{op}: cannot move the link {quoteData src} to {quoteData dst} across filesystems ({quoteData (ioReason e)}); the source is unchanged"

            try
                System.IO.Directory.Delete(System.IO.Path.TrimEndingDirectorySeparator src)
            with e ->
                failwith
                    $"{op}: linked {quoteData dst} across filesystems, but could not remove the source link {quoteData src} — {quoteData (ioReason e)}"

let private overwriteKeepingBom (r: string) (lines: Value seq) : unit =
    // one handle for peek + truncate + write — a separate
    // read-open racing the write-open trips a Windows sharing
    // violation [D:encoding-law]. Peek the existing first
    // bytes to decide the BOM, truncate, then write.
    use fs =
        new FileStream(r, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read)

    // preserve an existing UTF-8 BOM; a new or no-BOM file
    // stays bare, so this never adds a BOM
    let keepBom = bomAt fs

    // LF bytes on every platform [D:lf-output] — a
    // written file is data (hashes, sigs, diffs).
    let payload = writePayload keepBom lines

    fs.SetLength 0L
    fs.Seek(0L, SeekOrigin.Begin) |> ignore
    fs.Write(payload, 0, payload.Length)

let private fileMembers: (string * Ty * Value) list = [
    "read",
    TFun(TStr, listTy TStr),
    VBuiltin(fun v ->
        match v with
        | VStr path ->
            let r = Session.resolveFs path
            PlanMode.checkRead "File.read" r
            readGuard "File.read" r
            VSeq(ioGuarded "File.read" r (fun () -> readLinesShared r) |> Array.map VStr)
        | v -> unreachable $"the checker rejects 'File.read' on {formatValue v}")
    // the polling reader of an append-only file [D:file-readfrom]: eager
    // like File.read, so `next` is exact when the call returns
    // the path last, so it pipes in [D:file-reader-order]
    "readFrom",
    TFun(TSize, TFun(TStr, TNamed("FileChunk", []))),
    VBuiltin(fun offV ->
        VBuiltin(fun pathV ->
            match pathV, offV with
            | VStr path, VSize off ->
                let r = Session.resolveFs path
                PlanMode.checkRead "File.readFrom" r
                readGuard "File.readFrom" r

                let lines, ends, next =
                    ioGuarded "File.readFrom" r (fun () -> readLinesFrom "File.readFrom" r off)

                // a line with where it ends [D:readfrom-line-ends]
                let rows =
                    Array.map2 (fun l e -> VRecord("FileLine", [ "line", VStr l; "end", VSize e ])) lines ends

                VRecord("FileChunk", [ "lines", VSeq(rows :> seq<Value>); "next", VSize next ])
            | _ -> unreachable "the checker rejects 'File.readFrom' on these arguments"))
    // a token in a file is a real pattern [D:secret]: a mounted
    // container secret is a file. One member (a family would be
    // parked): the whole content is the secret, trailing newlines
    // trimmed (the tooling convention — `echo tok > f` adds one, a
    // mounted secret does not)
    "readSecret",
    TFun(TStr, TSecret),
    VBuiltin(fun v ->
        match v with
        | VStr path ->
            let r = Session.resolveFs path
            PlanMode.checkRead "File.readSecret" r
            readGuard "File.readSecret" r
            VSecret((ioGuarded "File.readSecret" r (fun () -> readTextShared r)).TrimEnd('\n', '\r'))
        | v -> unreachable $"the checker rejects 'File.readSecret' on {formatValue v}")
    "write",
    TFun(TStr, TFun(TSeq TStr, TUnit)),
    drainsAfter
    <| VBuiltin(fun pathV ->
        VBuiltin(fun linesV ->
            match pathV, linesV with
            | VStr path, VSeq lines ->
                let r = Session.resolveFs path

                match capWrite "File.write" "WriteFile" r lines with
                | Some captured -> captured
                | None ->
                    writeGuard "File.write" r

                    ioGuarded "File.write" r (fun () ->
                        match Session.openPolledWrite r with
                        | Some s ->
                            // a FIFO: no BOM to peek, nothing to truncate — cut as
                            // a read is [D:fifo-ops-polled]
                            use s = s
                            let payload = writePayload false lines
                            s.Write(payload, 0, payload.Length)
                        | None -> overwriteKeepingBom r lines)

                    VUnit
            | _ -> unreachable "the checker rejects 'File.write' on these arguments"))
    "writeAtomic",
    TFun(TStr, TFun(TSeq TStr, TUnit)),
    drainsAfter
    <| VBuiltin(fun pathV ->
        VBuiltin(fun linesV ->
            match pathV, linesV with
            | VStr path, VSeq lines ->
                let r = Session.resolveFs path

                refuseFifoAtomic "File.writeAtomic" r

                match capWrite "File.writeAtomic" "WriteFileAtomic" r lines with
                | Some captured -> captured
                | None ->
                    writeGuard "File.writeAtomic" r

                    ioGuarded "File.writeAtomic" r (fun () -> atomicReplace r lines)

                    VUnit
            | _ -> unreachable "the checker rejects 'File.writeAtomic' on these arguments"))
    "append",
    TFun(TStr, TFun(TSeq TStr, TUnit)),
    drainsAfter
    <| VBuiltin(fun pathV ->
        VBuiltin(fun linesV ->
            match pathV, linesV with
            | VStr path, VSeq lines ->
                let r = Session.resolveFs path

                match refuseInPlan "File.append" "an append is a read-modify-write with no captured PlanOp" with
                | Some _ -> VUnit
                | None ->
                    writeGuard "File.append" r

                    ioGuarded "File.append" r (fun () ->
                        let bytes = writePayload false lines

                        match Session.openPolledWrite r with
                        | Some s ->
                            use s = s
                            s.Write(bytes, 0, bytes.Length)
                        | None -> AppendNative.appendBytes r bytes)

                    VUnit
            | _ -> unreachable "the checker rejects 'File.append' on these arguments"))
    "exists",
    TFun(TStr, TBool),
    VBuiltin(fun v ->
        match v with
        // nothing is at an empty path [D:empty-path]
        | VStr "" -> VBool false
        | VStr path ->
            let r = Session.resolveFs path
            PlanMode.checkRead "File.exists" r
            VBool(File.Exists r)
        | v -> unreachable $"the checker rejects 'File.exists' on {formatValue v}")
]

// fail keeps exit-1 (message-carrying); `exit n` is the propagation
// spelling [D:exit-rename] — both diverge (`-> 'a`, F#'s typing), so a
// fail/exit arm sits opposite a value arm [D:fail-bottom].
let private exitImpl: Value =
    VBuiltin(fun v ->
        match v with
        // the OS keeps only the low byte, so `exit 256` would exit 0 [D:exit-range]
        | VInt n when n < 0L || n > 255L ->
            failwith
                $"exit {n}: an exit code is 0..255 — the OS keeps only the low byte, so it would exit {n &&& 255L}"
        | VInt n -> raise (ExitRequest(int n))
        | v -> unreachable $"the checker rejects 'exit' on {formatValue v}")

// ---- the Log module [D:log-module] -----------------------------------------
// Levelled diagnostics that respect the pipeline: every member writes
// to stderr, unconditionally — stdout is data (what pipes carry, what
// $() captures), and that is a law, not a default.
let private logMember (level: int) (code: string) (label: string) : Value =
    VBuiltin(fun v ->
        match v with
        | VStr msg ->
            logAt level code label msg
            VUnit
        | v -> unreachable $"the checker rejects logging {formatValue v}")

// the With twins: the thunk runs only when the level passes — the same
// shape as Option.defaultWith for the expensive-argument case (weir
// has no lazy argument position, stated in the docs)
let private logWithMember (level: int) (code: string) (label: string) : Value =
    VBuiltin(fun f ->
        (if level >= logThreshold then
             match apply f VUnit with
             | VStr msg -> logAt level code label msg
             | v -> unreachable $"the checker rejects a non-string log thunk: {formatValue v}")

        VUnit)

// ---- the Debug module [D:debug-aids] ---------------------------------------
// peek shows a value on stderr with where it was written and hands it on;
// a seq is cached first, so the look takes nothing from whoever reads
// next — a list is handed on as it is [D:list-type]
let private debugPeekImpl: Value =
    VBuiltin(fun v ->
        let v =
            match v with
            | VSeq items when not (isMaterialized items) -> VSeq(Seq.cache items)
            | v -> v

        let at =
            match Session.currentRunHooks () with
            | null -> ""
            | hooks ->
                match hooks.PositionOf with
                | null -> ""
                | f -> f.Invoke RunPos.Current

        let shown = echoPrep v
        System.Console.Out.Flush()

        // binary refuses the terminal here as at every echo [D:binary-echo]
        let text =
            if not System.Console.IsErrorRedirected && echoBinary echoPipedCap shown then
                "(binary output — the echo refuses a terminal; redirect stderr to a file to see it)"
            else
                let struct (rendered, tail) =
                    echoShown System.Console.IsErrorRedirected echoPipedCap shown

                rendered + tail

        System.Console.Error.WriteLine((if at = "" then "[peek] " else $"[{at}] ") + text)

        v)

let private debugMembers: (string * Ty * Value) list = [
    "peek", TFun(tA, tA), debugPeekImpl
    "break", TFun(TUnit, TUnit), VBuiltin(fun _ -> VUnit)
]

let private logMembers: (string * Ty * Value) list =
    let thunk = TFun(TUnit, TStr)

    [
        "trace", TFun(TStr, TUnit), logMember 0 "90" "TRACE"
        "debug", TFun(TStr, TUnit), logMember 1 "36" "DEBUG"
        "info", TFun(TStr, TUnit), logMember 2 "32" "INFO"
        "warn", TFun(TStr, TUnit), logMember 3 "33" "WARN"
        "traceWith", TFun(thunk, TUnit), logWithMember 0 "90" "TRACE"
        "debugWith", TFun(thunk, TUnit), logWithMember 1 "36" "DEBUG"
        "infoWith", TFun(thunk, TUnit), logWithMember 2 "32" "INFO"
        "warnWith", TFun(thunk, TUnit), logWithMember 3 "33" "WARN"
        // the level, read and set by the script [D:log-set-level]
        "level",
        TFun(TUnit, TNamed(logLevelDef.Name, [])),
        VBuiltin(fun _ -> VUnion(fst logLevelDef.Cases[logThresholdNow ()], None))
        "setLevel",
        TFun(TNamed(logLevelDef.Name, []), TUnit),
        VBuiltin(fun v ->
            match v with
            | VUnion(case, None) ->
                setLogThreshold (logLevelDef.Cases |> List.findIndex (fun (c, _) -> c = case))
                VUnit
            | v -> unreachable $"the checker rejects the level {formatValue v}")
    ]

// ---- the filesystem family [D:fs-members] ---------------------------
// copy/move take (src, dst) — the universal convention; neither arg is
// "the data", so data-last does not apply. Destinations refuse to
// overwrite (reject-don't-guess; the overwriting spelling is an
// explicit File.delete first). Dir.create is the one idempotent
// exception: an existing directory is create's post-condition, where
// an existing copy destination is data the caller did not ask to
// destroy. Every path resolves against the session cwd.
// a two-path fs mutation [D:plan-apply]: `opCase` is its PlanOp (CopyFile /
// MoveFile) — inside a plan it captures (src, dst) and records the dst as
// the known-after-apply target; otherwise it performs f.
let private fsStr2
    (name: string)
    (opCase: string)
    (pre: FsProbe -> string -> string -> string -> unit)
    (f: string -> string -> unit)
    : Value =
    VBuiltin(fun a ->
        VBuiltin(fun b ->
            match a, b with
            | VStr src, VStr dst ->
                let s, d = Session.resolveFs src, Session.resolveFs dst

                match capPath2 (fun pr -> pre pr name s d) opCase s d with
                | Some captured -> captured
                | None ->
                    f s d
                    VUnit
            | _ -> unreachable $"the checker rejects '{name}' on these arguments"))

let private fsStr1
    (name: string)
    (opCase: string)
    (pre: FsProbe -> string -> string -> unit)
    (f: string -> string -> unit)
    : Value =
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p

            match capPath1 (fun pr -> pre pr name r) opCase r with
            | Some captured -> captured
            | None ->
                f name r
                VUnit
        | v -> unreachable $"the checker rejects '{name}' on {formatValue v}")

let private fileHashImpl (name: string) (hash: Stream -> byte[]) : Value =
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkRead name r
            readGuard name r

            VStr(
                ioGuarded name r (fun () ->
                    // a FIFO is cut as File.read's is [D:fifo-ops-polled]
                    withReadStream r (fun fs -> System.Convert.ToHexStringLower(hash fs)))
            )
        | v -> unreachable $"the checker rejects '{name}' on {formatValue v}")

let private fsMoreFileMembers: (string * Ty * Value) list = [
    "mode",
    // the narrow fact stays a query, not a column [D:filerow]:
    // rwxr-xr-x shaped; None on Windows — the platform limit stated,
    // never invented [D:ls-truth]. The receipt: the 0600 check that
    // should precede File.readSecret
    TFun(TStr, TNamed("Option", [ TStr ])),
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkRead "File.mode" r

            if not (System.IO.File.Exists r || System.IO.Directory.Exists r || FileInfo(r).Exists) then
                failwith $"File.mode: no such path: {quoteData r}"

            try
                let m = System.IO.File.GetUnixFileMode r

                let bit (flag: System.IO.UnixFileMode) (ch: string) = if m.HasFlag flag then ch else "-"

                let text =
                    bit System.IO.UnixFileMode.UserRead "r"
                    + bit System.IO.UnixFileMode.UserWrite "w"
                    + bit System.IO.UnixFileMode.UserExecute "x"
                    + bit System.IO.UnixFileMode.GroupRead "r"
                    + bit System.IO.UnixFileMode.GroupWrite "w"
                    + bit System.IO.UnixFileMode.GroupExecute "x"
                    + bit System.IO.UnixFileMode.OtherRead "r"
                    + bit System.IO.UnixFileMode.OtherWrite "w"
                    + bit System.IO.UnixFileMode.OtherExecute "x"

                VUnion("Some", Some(VStr text))
            with
            | :? System.PlatformNotSupportedException -> VUnion("None", None)
            | :? System.IO.FileNotFoundException
            | :? System.IO.DirectoryNotFoundException ->
                // the read follows; existence does not
                // [D:mode-existence]: a path with a row (File.stat/ls
                // describe the link) fails here for the honest reason,
                // never as absent
                if isNull (FileInfo(r).LinkTarget) then
                    failwith $"File.mode: no such path: {quoteData r}"
                else
                    failwith $"File.mode: dangling symlink: {quoteData r} — no target to read a mode from"
        | v -> unreachable $"the checker rejects 'File.mode' on {formatValue v}")
    "isExecutable",
    // the mode string's 'x', as a bool [D:port-members]: the owner
    // execute bit (the bit an installer sets), replacing the stringly
    // `File.mode |> Str.contains "x"`. Follows a symlink like mode;
    // a missing path raises. Windows posture, stated not guessed
    // [D:ls-truth]: there is no execute bit there — the answer is by
    // extension (.exe/.bat/.cmd/.com), CreateProcess's own law.
    TFun(TStr, TBool),
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkRead "File.isExecutable" r

            // "" is a no-such-path, not the cwd [D:isexecutable-empty]:
            // Session.resolveFs "" folds to the cwd, which exists and
            // carries the dir's x bit — the empty string must raise the
            // same located error as a missing path, never answer true.
            if
                p = ""
                || not (System.IO.File.Exists r || System.IO.Directory.Exists r || FileInfo(r).Exists)
            then
                failwith $"File.isExecutable: no such path: {quoteData r}"

            try
                let m = System.IO.File.GetUnixFileMode r
                VBool(m.HasFlag System.IO.UnixFileMode.UserExecute)
            with
            | :? System.PlatformNotSupportedException ->
                let ext = System.IO.Path.GetExtension(r).ToLowerInvariant()
                VBool(List.contains ext [ ".exe"; ".bat"; ".cmd"; ".com" ])
            | :? System.IO.FileNotFoundException
            | :? System.IO.DirectoryNotFoundException ->
                // the read follows; existence does not [D:mode-existence]
                if isNull (FileInfo(r).LinkTarget) then
                    failwith $"File.isExecutable: no such path: {quoteData r}"
                else
                    failwith $"File.isExecutable: dangling symlink: {quoteData r} — no target to read a mode from"
        | v -> unreachable $"the checker rejects 'File.isExecutable' on {formatValue v}")
    "readBytes",
    // the byte-faithful read [D:bytes]: File.read decodes leniently
    // and line-splits; this one does neither
    TFun(TStr, TBytes),
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkRead "File.readBytes" r
            readGuard "File.readBytes" r
            VBytes(ioGuarded "File.readBytes" r (fun () -> readBytesShared r))
        | v -> unreachable $"the checker rejects 'File.readBytes' on {formatValue v}")
    // a byte range, without the rest of the file [D:file-readbytesat]
    // the path last, so it pipes in [D:file-reader-order]
    "readBytesAt",
    TFun(TSize, TFun(TSize, TFun(TStr, TBytes))),
    VBuiltin(fun offV ->
        VBuiltin(fun lenV ->
            VBuiltin(fun pathV ->
                match pathV, offV, lenV with
                | VStr p, VSize off, VSize len ->
                    let r = Session.resolveFs p
                    PlanMode.checkRead "File.readBytesAt" r
                    readGuard "File.readBytesAt" r
                    VBytes(ioGuarded "File.readBytesAt" r (fun () -> readBytesAt "File.readBytesAt" r off len))
                | _ -> unreachable "the checker rejects 'File.readBytesAt' on these arguments")))
    "writeBytes",
    TFun(TStr, TFun(TBytes, TUnit)),
    VBuiltin(fun pathV ->
        VBuiltin(fun bytesV ->
            match pathV, bytesV with
            | VStr path, VBytes b ->
                let r = Session.resolveFs path

                match refuseInPlan "File.writeBytes" "the WriteFile PlanOp carries text lines, not bytes" with
                | Some _ -> VUnit
                | None ->
                    writeGuard "File.writeBytes" r

                    ioGuarded "File.writeBytes" r (fun () ->
                        match Session.openPolledWrite r with
                        | Some s ->
                            use s = s
                            s.Write(b, 0, b.Length)
                        | None -> System.IO.File.WriteAllBytes(r, b))

                    VUnit
            | _ -> unreachable "the checker rejects 'File.writeBytes' on these arguments"))
    // text as it is [D:file-write-text]: the string's UTF-8 bytes, no
    // line ending added, no BOM kept — File.write and File.append are the
    // line-oriented pair
    "writeText",
    TFun(TStr, TFun(TStr, TUnit)),
    VBuiltin(fun pathV ->
        VBuiltin(fun textV ->
            match pathV, textV with
            | VStr path, VStr text ->
                let r = Session.resolveFs path

                // a plan records the text whole [D:plan-write-text]
                if PlanMode.active () then
                    preWrite planProbe "File.writeText" r
                    PlanMode.capture (VUnion("WriteText", Some(VTuple [ VStr r; VStr text ]))) [ r ]
                else
                    doWriteText "File.writeText" r text

                VUnit
            | _ -> unreachable "the checker rejects 'File.writeText' on these arguments"))
    "appendText",
    TFun(TStr, TFun(TStr, TUnit)),
    VBuiltin(fun pathV ->
        VBuiltin(fun textV ->
            match pathV, textV with
            | VStr path, VStr text ->
                let r = Session.resolveFs path

                match refuseInPlan "File.appendText" "an append is a read-modify-write with no captured PlanOp" with
                | Some _ -> VUnit
                | None ->
                    writeGuard "File.appendText" r

                    ioGuarded "File.appendText" r (fun () ->
                        let b = utf8Strict.GetBytes text

                        match Session.openPolledWrite r with
                        | Some s ->
                            use s = s
                            s.Write(b, 0, b.Length)
                        | None -> AppendNative.appendBytes r b)

                    VUnit
            | _ -> unreachable "the checker rejects 'File.appendText' on these arguments"))
    "sha256",
    // streams internally [D:bytes] — the value type is bounded, the
    // implementation is not required to materialise; the install
    // story hashes files bigger than a value should be
    TFun(TStr, TStr),
    fileHashImpl "File.sha256" (fun s -> System.Security.Cryptography.SHA256.HashData s)
    "sha1",
    // streamed like File.sha256 [D:sha1]
    TFun(TStr, TStr),
    fileHashImpl "File.sha1" (fun s -> System.Security.Cryptography.SHA1.HashData s)
    "delete", TFun(TStr, TUnit), fsStr1 "File.delete" "DeleteFile" preFileDelete doFileDelete
    "copy", TFun(TStr, TFun(TStr, TUnit)), fsStr2 "File.copy" "CopyFile" preFileCopy (doFileCopy "File.copy")
    "move", TFun(TStr, TFun(TStr, TUnit)), fsStr2 "File.move" "MoveFile" preFileMove (doFileMove "File.move")
    "size",
    // Size, not int [D:size] — the type is the point: show can
    // render what the type names (a deliberate break)
    TFun(TStr, TSize),
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkRead "File.size" r
            readGuard "File.size" r

            // the size of what a read sees — a link's target, not the link.
            // A file that goes between the guard and the read is the guard's
            // own refusal, not the platform's exception [D:stat-race]
            try
                let fi = System.IO.FileInfo r

                match fi.LinkTarget with
                | null -> VSize fi.Length
                | _ -> VSize (fi.ResolveLinkTarget(true) :?> System.IO.FileInfo).Length
            with
            | :? System.IO.FileNotFoundException
            | :? System.IO.DirectoryNotFoundException -> failwith $"File.size: no such file: {quoteData r}"
        | v -> unreachable $"the checker rejects 'File.size' on {formatValue v}")
    "stat",
    // the bridge from paths to rows [D:file-stat]: ls's own
    // constructor over one resolved path, so the two producers cannot
    // diverge. Describes the link, not its target (the ls agreement);
    // raises when absent — a dangling symlink is a row, not an absence
    TFun(TStr, TNamed(fileRow.Name, [])),
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkRead "File.stat" r

            // FileInfo.Exists is the path's own fact (true for a
            // dangling link); a directory — or a link to one — takes
            // the DirectoryInfo shape, as the enumeration does
            let fi = FileInfo r

            // a path that goes while its row is being read is a path that
            // is not there [D:stat-race]
            try
                if fi.Exists then
                    lsRow fi
                else
                    let di = DirectoryInfo r

                    if di.Exists then
                        lsRow di
                    else
                        failwith $"File.stat: no such path: {quoteData r}"
            with
            | :? System.IO.FileNotFoundException
            | :? System.IO.DirectoryNotFoundException -> failwith $"File.stat: no such path: {quoteData r}"
        | v -> unreachable $"the checker rejects 'File.stat' on {formatValue v}")
]

let private dirMembers: (string * Ty * Value) list = [
    "create", TFun(TStr, TUnit), fsStr1 "Dir.create" "CreateDir" preDirCreate doDirCreate
    "exists",
    TFun(TStr, TBool),
    VBuiltin(fun v ->
        match v with
        // nothing is at an empty path [D:empty-path]
        | VStr "" -> VBool false
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkRead "Dir.exists" r
            VBool(System.IO.Directory.Exists r)
        | v -> unreachable $"the checker rejects 'Dir.exists' on {formatValue v}")
    "delete", TFun(TStr, TUnit), fsStr1 "Dir.delete" "DeleteDir" preDirDelete doDirDelete
    "deleteAll", TFun(TStr, TUnit), fsStr1 "Dir.deleteAll" "DeleteTree" requireDirIn doDirDeleteAll
    "list",
    TFun(TStr, listTy TStr),
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkTree "Dir.list" r

            if not (System.IO.Directory.Exists r) then
                failwith $"Dir.list: no such directory: {quoteData r}"

            // full paths, files and directories, sorted (as glob
            // does), eager (a listing is bounded); ** recursion
            // is Path.glob's job
            VSeq(
                ioGuarded "Dir.list" r (fun () ->
                    System.IO.Directory.EnumerateFileSystemEntries r
                    |> Seq.sortWith CodePoints.compare
                    |> Array.ofSeq)
                |> Array.map VStr
            )
        | v -> unreachable $"the checker rejects 'Dir.list' on {formatValue v}")
    "entries",
    TFun(TStr, listTy (TNamed(fileRow.Name, []))),
    VBuiltin(fun v ->
        match v with
        | VStr p ->
            let r = Session.resolveFs p
            PlanMode.checkTree "Dir.entries" r

            if not (System.IO.Directory.Exists r) then
                failwith $"Dir.entries: no such directory: {quoteData r}"

            // the rows form of Dir.list [D:dir-stat]: ls's own
            // enumeration and row constructor over the named
            // directory, so the discovery surfaces cannot diverge;
            // eager like list (a listing is bounded)
            VSeq(
                ioGuarded "Dir.entries" r (fun () ->
                    DirectoryInfo(r).GetFileSystemInfos()
                    |> Array.sortWith (fun a b -> CodePoints.compare a.Name b.Name)
                    |> Array.map lsRow
                    |> List.ofArray)
            )
        | v -> unreachable $"the checker rejects 'Dir.entries' on {formatValue v}")
    "move", TFun(TStr, TFun(TStr, TUnit)), fsStr2 "Dir.move" "MoveDir" preDirMove (doDirMove "Dir.move")
    // the tree copy [D:sized-findings] — see doDirCopy
    "copy", TFun(TStr, TFun(TStr, TUnit)), fsStr2 "Dir.copy" "CopyDir" preDirCopy (doDirCopy "Dir.copy")
]

// ---- Float [D:floats]: finite-only; no implicit widening -----------
let private floatFn (name: string) (f: float -> Value) : Value =
    VBuiltin(fun v ->
        match v with
        | VFloat x -> f x
        | v -> unreachable $"the checker rejects 'Float.{name}' on {formatValue v}")

// the X.parse/X.tryParse pair builder [D:maintenance-2]: one shape
// for the three families (Float, Size, Duration), which had drifted
// apart when each spelled the pair by hand. parse raises with
// "{label}.parse: {e}"; tryParse wraps Option. (The Int and fromBase64
// pairs stay separate: their message shapes differ.)
let private parsePairImpl (label: string) (parser: string -> Result<'a, string>) (ctor: 'a -> Value) =
    let parseImpl =
        VBuiltin(fun v ->
            match v with
            | VStr s ->
                (match parser s with
                 | Ok x -> ctor x
                 | Error e -> failwith $"{label}.parse: {e}")
            | v -> unreachable $"the checker rejects '{label}.parse' on {formatValue v}")

    let tryImpl =
        VBuiltin(fun v ->
            match v with
            | VStr s ->
                (match parser s with
                 | Ok x -> VUnion("Some", Some(ctor x))
                 | Error _ -> VUnion("None", None))
            | v -> unreachable $"the checker rejects '{label}.tryParse' on {formatValue v}")

    parseImpl, tryImpl

let private floatMembers: (string * Ty * Value) list = [
    "ofInt",
    TFun(TInt, TFloat),
    VBuiltin(fun v ->
        match v with
        | VInt n -> VFloat(float n)
        | v -> unreachable $"the checker rejects 'Float.ofInt' on {formatValue v}")
    "toInt",
    TFun(TFloat, TInt),
    floatFn "toInt" (fun x ->
        // truncates toward zero, the int-division rule; out of the
        // 64-bit range raises (the checkedInt posture)
        // (-2^63 itself is Int64.MinValue, in range; 2^63 is not)
        if x >= 9.2233720368547758e18 || x < -9.2233720368547758e18 then
            failwith $"Float.toInt: out of int range: {formatFloat x}"
        else
            VInt(int64 (truncate x)))
    "round",
    TFun(TFloat, TFloat),
    // away-from-zero, the school rule — banker's rounding surprises
    // -0.4 rounds to -0.0, which normalizes to 0.0 [D:floats]
    floatFn "round" (fun x ->
        let r = System.Math.Round(x, System.MidpointRounding.AwayFromZero)
        VFloat(if r = 0.0 then 0.0 else r))
    "abs", TFun(TFloat, TFloat), floatFn "abs" (fun x -> VFloat(abs x))
    "near",
    TFun(TFloat, TFun(TFloat, TFun(TFloat, TBool))),
    floatFn "near" (fun eps ->
        VBuiltin(fun v ->
            match v with
            | VFloat a ->
                VBuiltin(fun v2 ->
                    match v2 with
                    | VFloat b -> VBool(abs (a - b) <= eps)
                    | v2 -> unreachable $"the checker rejects 'Float.near' on {formatValue v2}")
            | v -> unreachable $"the checker rejects 'Float.near' on {formatValue v}"))
    "parse", TFun(TStr, TFloat), fst (parsePairImpl "Float" parseFloat VFloat)
    "tryParse", TFun(TStr, TNamed("Option", [ TFloat ])), snd (parsePairImpl "Float" parseFloat VFloat)
]

// ---- Size [D:size]: integer bytes; decimals only in text -----------
// the non-text value's members [D:bytes] — the smallest useful cut:
// every member answers a receipt (F4's closed base64 route, the NUL
// route through File.read, hashing for the install story). Bounded and
// in-memory by the capture law; unbounded data streams to a sink.
let private bytesMembers: (string * Ty * Value) list = [
    "fromBase64",
    TFun(TStr, TBytes),
    VBuiltin(fun v ->
        match v with
        | VStr s ->
            (try
                VBytes(base64Bytes s)
             with _ ->
                 failwith $"Bytes.fromBase64: invalid base64: \"{excerpt s}\"")
        | v -> unreachable $"the checker rejects 'Bytes.fromBase64' on {formatValue v}")
    "tryFromBase64",
    TFun(TStr, TNamed("Option", [ TBytes ])),
    VBuiltin(fun v ->
        match v with
        | VStr s ->
            (try
                VUnion("Some", Some(VBytes(base64Bytes s)))
             with _ ->
                 VUnion("None", None))
        | v -> unreachable $"the checker rejects 'Bytes.tryFromBase64' on {formatValue v}")
    "toBase64",
    TFun(TBytes, TStr),
    VBuiltin(fun v ->
        match v with
        | VBytes b -> VStr(base64Of "Bytes.toBase64" b)
        | v -> unreachable $"the checker rejects 'Bytes.toBase64' on {formatValue v}")
    "sha256",
    TFun(TBytes, TStr),
    VBuiltin(fun v ->
        match v with
        | VBytes b -> VStr(System.Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData b))
        | v -> unreachable $"the checker rejects 'Bytes.sha256' on {formatValue v}")
    "sha1",
    TFun(TBytes, TStr),
    VBuiltin(fun v ->
        match v with
        | VBytes b -> VStr(System.Convert.ToHexStringLower(System.Security.Cryptography.SHA1.HashData b))
        | v -> unreachable $"the checker rejects 'Bytes.sha1' on {formatValue v}")
    "length",
    TFun(TBytes, TSize),
    VBuiltin(fun v ->
        match v with
        | VBytes b -> VSize(int64 b.Length)
        | v -> unreachable $"the checker rejects 'Bytes.length' on {formatValue v}")
    // hex, the crypto boundary's other text form [D:port-members]:
    // lowercase out (sha256/sha256sum parity), either case in;
    // odd-length and non-hex refuse with the fromBase64 posture
    "fromHex",
    TFun(TStr, TBytes),
    VBuiltin(fun v ->
        match v with
        | VStr s ->
            if s.Length % 2 <> 0 then
                failwith $"Bytes.fromHex: odd-length hex ({s.Length} chars) — every byte is two hex digits"
            else
                (try
                    VBytes(System.Convert.FromHexString s)
                 with _ ->
                     failwith $"Bytes.fromHex: invalid hex: \"{excerpt s}\"")
        | v -> unreachable $"the checker rejects 'Bytes.fromHex' on {formatValue v}")
    "toHex",
    TFun(TBytes, TStr),
    VBuiltin(fun v ->
        match v with
        | VBytes b -> VStr(buildStr "Bytes.toHex" (2L * int64 b.Length) (fun () -> System.Convert.ToHexStringLower b))
        | v -> unreachable $"the checker rejects 'Bytes.toHex' on {formatValue v}")
    // Str.sub's exact shape on bytes [D:port-members]: start, then
    // length, data last; out of range raises with the same detail
    "sub",
    TFun(TInt, TFun(TInt, TFun(TBytes, TBytes))),
    VBuiltin(fun start ->
        VBuiltin(fun len ->
            VBuiltin(fun subject ->
                match start, len, subject with
                | VInt st64, VInt ln64, VBytes b ->
                    // int64 bounds, exact narrowing [D:int-narrowing]
                    if st64 < 0L || ln64 < 0L || st64 > int64 b.Length || ln64 > int64 b.Length - st64 then
                        failwith $"Bytes.sub: out of bounds (start {st64}, length {ln64}, byte length {b.Length})"
                    else
                        let st, ln = toIntArg "Bytes.sub" Position st64, toIntArg "Bytes.sub" Amount ln64
                        VBytes(b[st .. st + ln - 1])
                | _ -> unreachable "the checker rejects 'Bytes.sub' on these arguments")))
    // key -> message -> mac; .NET's own HMACSHA256, no reflection.
    // A Secret key exits through Secret.reveal |> Str.toUtf8 —
    // deliberate, the one Secret exit [D:secret]
    "hmacSha256",
    TFun(TBytes, TFun(TBytes, TBytes)),
    VBuiltin(fun keyV ->
        VBuiltin(fun msgV ->
            match keyV, msgV with
            | VBytes key, VBytes msg -> VBytes(System.Security.Cryptography.HMACSHA256.HashData(key, msg))
            | _ -> unreachable "the checker rejects 'Bytes.hmacSha256' on these arguments"))
]

let private sizeMembers: (string * Ty * Value) list = [
    "bytes",
    TFun(TInt, TSize),
    VBuiltin(fun v ->
        match v with
        | VInt n -> VSize n
        | v -> unreachable $"the checker rejects 'Size.bytes' on {formatValue v}")
    "toBytes",
    TFun(TSize, TInt),
    VBuiltin(fun v ->
        match v with
        | VSize b -> VInt b
        | v -> unreachable $"the checker rejects 'Size.toBytes' on {formatValue v}")
    "parse", TFun(TStr, TSize), fst (parsePairImpl "Size" parseSize VSize)
    "tryParse", TFun(TStr, TNamed("Option", [ TSize ])), snd (parsePairImpl "Size" parseSize VSize)
]

// ---- Duration [D:duration]: integer ms; decimals only in text ------
let private durCtor (name: string) (mult: int64) : Value =
    VBuiltin(fun v ->
        match v with
        | VInt n ->
            try
                VDur(Checked.(*) n mult)
            with :? System.OverflowException ->
                failwith $"Duration.{name}: {n} overflows a Duration"
        | v -> unreachable $"the checker rejects 'Duration.{name}' on {formatValue v}")

let private sleepSuspended (v: Value) : System.Threading.Tasks.Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        match v with
        | VDur n ->
            if n < 0L then
                failwith $"Duration.sleep: negative duration ({formatDuration n})"

            let mutable left = n
            use _ = Waiting.start $"sleeping {formatDuration n}"

            while left > 0L do
                let slice = min left (int64 System.Int32.MaxValue - 1L)

                let _ =
                    System.Runtime.CompilerServices.AsyncHelpers.Await(
                        Session.sleepSuspended (System.TimeSpan.FromTicks(slice * System.TimeSpan.TicksPerMillisecond))
                    )

                left <- left - slice

            VUnit
        | v -> unreachable $"the checker rejects 'Duration.sleep' on {formatValue v}"
    )

let private suspending (f: Value -> System.Threading.Tasks.Task<Value>) (b: Value) : Value =
    registerAsync b f
    b

// [D:measure]: the thunk's own work on the monotonic clock; a lazy
// sequence it returns has not run
let private measureSuspended (flow: Flow) (f: Value) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let started = System.Diagnostics.Stopwatch.GetTimestamp()
        let v = awaitFrame flow (applyAsync flow f VUnit)
        VTuple [ v; elapsedSince started ]
    )

let private measureImpl: Value =
    suspendingN 1 (fun flow args ->
        match args with
        | [ f ] -> measureSuspended flow f
        | _ -> null)
    <| VBuiltin(fun f ->
        let started = System.Diagnostics.Stopwatch.GetTimestamp()
        let v = apply f VUnit
        VTuple [ v; elapsedSince started ])

let private durationMembers: (string * Ty * Value) list = [
    "measure", TFun(TFun(TUnit, tA), TTuple [ tA; TDur ]), measureImpl
    "ms", TFun(TInt, TDur), durCtor "ms" 1L
    "s", TFun(TInt, TDur), durCtor "s" 1000L
    "m", TFun(TInt, TDur), durCtor "m" 60000L
    "h", TFun(TInt, TDur), durCtor "h" 3600000L
    "toMillis",
    TFun(TDur, TInt),
    VBuiltin(fun v ->
        match v with
        | VDur n -> VInt n
        | v -> unreachable $"the checker rejects 'Duration.toMillis' on {formatValue v}")
    // float-returning and lossless [D:floats]; Duration's own
    // parse/render path stays integer
    "toSeconds",
    TFun(TDur, TFloat),
    VBuiltin(fun v ->
        match v with
        | VDur n -> VFloat(float n / 1000.0)
        | v -> unreachable $"the checker rejects 'Duration.toSeconds' on {formatValue v}")
    "parse", TFun(TStr, TDur), fst (parsePairImpl "Duration" parseDurationMs VDur)
    "tryParse", TFun(TStr, TNamed("Option", [ TDur ])), snd (parsePairImpl "Duration" parseDurationMs VDur)
    // the one consumer worth landing with the type — module-qualified
    // so the coreutils sleep is never shadowed (bindings-beat-PATH
    // would flip `sleep 5`'s meaning)
    "sleep",
    TFun(TDur, TUnit),
    suspending sleepSuspended
    <| VBuiltin(fun v ->
        match v with
        | VDur n ->
            // a negative duration rejects, located — the deadline
            // idiom (sleep (deadline - now)) must not silently no-op
            // on a past deadline [D:duration]
            if n < 0L then
                failwith $"Duration.sleep: negative duration ({formatDuration n})"
            elif n > 0L then
                // integer ticks — no float anywhere [D:duration]
                // Thread.Sleep takes at most Int32.MaxValue ms, so a longer
                // duration sleeps in slices — every valid Duration sleeps
                Waiting.during $"sleeping {formatDuration n}" (fun () ->
                    let mutable left = n

                    while left > 0L do
                        let slice = min left (int64 System.Int32.MaxValue - 1L)

                        Session.sleepInterruptible (
                            System.TimeSpan.FromTicks(slice * System.TimeSpan.TicksPerMillisecond)
                        )

                        left <- left - slice)

            VUnit
        | v -> unreachable $"the checker rejects 'Duration.sleep' on {formatValue v}")
]

// the Color module [D:tty-color]: SGR-wrapping helpers so intentional
// colour needs no escape-cobbling. Context-aware — each emits the escape
// only when colour is on (a tty, no NO_COLOR; the same onStdout flag the
// tool's own output honours) and returns the plain string otherwise, so
// `print (Color.green x)` colours at a terminal and stays plain when
// piped. print keeps SGR at a tty [D:tty-color], so these survive to the
// screen; every other escape family a value carries is still neutralized.
let private colorEsc = string (char 0x1b) // the ESC byte [D:tty-color]

let private wrapSgr (code: string) (s: string) : Value =
    if Types.Color.onStdout.Value then
        VStr(colorEsc + "[" + code + "m" + s + colorEsc + "[0m")
    else
        VStr s

let private colorHelper (code: string) : Value =
    VBuiltin(fun v ->
        match v with
        | VStr s -> wrapSgr code s
        | v -> unreachable $"the checker rejects a Color helper on {formatValue v}")

// the Term module [D:tty-color]: live terminal facts. width () queries the
// terminal each call (so a resize is reflected); when there is no terminal
// (piped, redirected) or the query fails, it falls back to 80 rather than
// raising — a pipe has no width, and a tool sizing its output should not
// crash. The columns primitive the git-status/tput-cols shapes wanted.
// Term.setTitle's text [D:term-title]: the title rides inside an OSC 0, so
// nothing in it may end or start another sequence — C0 (ESC/BEL among
// them), DEL, C1 and the bidi controls are DROPPED (not shown as \xNN:
// a title is display, not data to keep honest), then the result is
// capped at 256 code points
let sanitizeTermTitle (s: string) : string =
    let sb = System.Text.StringBuilder()
    let mutable n = 0

    for r in s.EnumerateRunes() do
        let c = r.Value

        let dropped =
            c < 0x20
            || (c >= 0x7F && c <= 0x9F)
            || (c >= 0x202A && c <= 0x202E)
            || (c >= 0x2066 && c <= 0x2069)
            || c = 0x200E
            || c = 0x200F
            || c = 0x061C

        if not dropped && n < 256 then
            sb.Append(r.ToString()) |> ignore
            n <- n + 1

    sb.ToString()

// set the window title [D:term-title]: Windows sets Console.Title (also
// honoured by Windows Terminal); elsewhere an OSC 0 goes to stdout when
// it is a terminal, else stderr when that is — with neither, nothing
// (a piped run has no window to title, and no error)
let private setTermTitle (t: string) =
    if System.OperatingSystem.IsWindows() then
        if not (System.Console.IsOutputRedirected && System.Console.IsErrorRedirected) then
            try
                System.Console.Title <- t
            with _ ->
                ()
    else
        let w =
            if not System.Console.IsOutputRedirected then
                Some System.Console.Out
            // past the stderr diagnostic sanitizer [D:tty-diag-sanitize],
            // which would defang the escape — the indicator's own channel
            elif not System.Console.IsErrorRedirected then
                Some(
                    if isNull Types.Waiting.control then
                        System.Console.Error
                    else
                        Types.Waiting.control
                )
            else
                None

        match w with
        | Some w ->
            w.Write("\u001b]0;" + t + "\u0007")
            w.Flush()
        | None -> ()

let private termMembers: (string * Ty * Value) list = [
    "width",
    TFun(TUnit, TInt),
    VBuiltin(fun _ ->
        let w =
            try
                System.Console.WindowWidth
            with _ ->
                0

        VInt(int64 (if w > 0 then w else 80)))
    "setTitle",
    TFun(TStr, TUnit),
    VBuiltin(fun v ->
        match v with
        | VStr t ->
            setTermTitle (sanitizeTermTitle t)
            VUnit
        | v -> unreachable $"the checker rejects 'Term.setTitle' on {formatValue v}")
]

let private colorMembers: (string * Ty * Value) list = [
    "red", TFun(TStr, TStr), colorHelper "31"
    "green", TFun(TStr, TStr), colorHelper "32"
    "yellow", TFun(TStr, TStr), colorHelper "33"
    "blue", TFun(TStr, TStr), colorHelper "34"
    "magenta", TFun(TStr, TStr), colorHelper "35"
    "cyan", TFun(TStr, TStr), colorHelper "36"
    "gray", TFun(TStr, TStr), colorHelper "90"
    "bold", TFun(TStr, TStr), colorHelper "1"
    "dim", TFun(TStr, TStr), colorHelper "2"
    "underline", TFun(TStr, TStr), colorHelper "4"
    // the escape hatch for 256-colour / truecolor: a raw SGR parameter
    // string (`38;5;208`, `38;2;255;128;0`) the caller owns
    "sgr",
    TFun(TStr, TFun(TStr, TStr)),
    VBuiltin(fun codeV ->
        VBuiltin(fun sV ->
            match codeV, sV with
            | VStr code, VStr s -> wrapSgr code s
            | _ -> unreachable "the checker rejects 'Color.sgr' on these arguments"))
]

// the builtin names a raise leads with (`Int.parse: …`, `Bytes.fromHex: …`),
// filled once the module table exists [D:secret-map-withheld]
let private raiseNames = System.Collections.Generic.HashSet<string>()

// a raise inside Secret.map may quote the clear value: the message is
// withheld, the builtin's name kept when it leads [D:secret-map-withheld]
let private secretMapWithheld (msg: string) : string =
    match msg.IndexOf ": " with
    | i when i > 0 && raiseNames.Contains(msg.Substring(0, i)) ->
        $"{msg.Substring(0, i)}: failed inside Secret.map — the message is withheld (it may carry the secret)"
    | _ -> "Secret.map: the function raised — the message is withheld (it may carry the secret)"

let private secretMembers: (string * Ty * Value) list =
    // a marker the renderers respect [D:secret] — of asserts secrecy (the
    // safe direction, for computed secrets), reveal is the one guarded exit
    [
        "of",
        TFun(TStr, TSecret),
        VBuiltin(fun v ->
            match v with
            | VStr s -> VSecret s
            | v -> unreachable $"the checker rejects 'Secret.of' on {formatValue v}")
        "reveal",
        TFun(TSecret, TStr),
        VBuiltin(fun v ->
            match v with
            | VSecret s -> VStr s
            | v -> unreachable $"the checker rejects 'Secret.reveal' on {formatValue v}")
        // map keeps a derived value secret [D:secret]: `"Bearer " + reveal`
        // would defeat the type; Secret.map (fun t -> "Bearer " + t) does not
        "map",
        TFun(TFun(TStr, TStr), TFun(TSecret, TSecret)),
        VBuiltin(fun f ->
            VBuiltin(fun v ->
                match v with
                | VSecret s ->
                    // the kind survives: a Failure stays a Failure, a
                    // command failure keeps its code [D:secret-map-withheld]
                    let mapped =
                        try
                            apply f (VStr s)
                        with
                        | ExitRequest _ -> reraise ()
                        | :? System.OperationCanceledException -> reraise ()
                        | ex when isInternal ex -> reraise ()
                        | :? Proc.CommandFailure as cf ->
                            raise (Proc.CommandFailure(cf.Code, cf.SignalNote, "<withheld inside Secret.map>"))
                        | ex -> failwith (secretMapWithheld ex.Message)

                    (match mapped with
                     | VStr s' -> VSecret s'
                     | v' -> unreachable $"the checker rejects 'Secret.map' result {formatValue v'}")
                | v -> unreachable $"the checker rejects 'Secret.map' on {formatValue v}"))
    ]

let private httpMethodName (v: Value) : string =
    match v with
    // Other carries its verb verbatim to the wire [D:serve-method] — the
    // one method whose name is data, so a request built with `Other v`
    // (e.g. a proxy echo) sends v; the listed cases are their own names
    | VUnion("Other", Some(VStr m)) -> m
    | VUnion(m, None) -> m.ToUpperInvariant()
    | v -> unreachable $"the checker rejects a non-method {formatValue v}"

// the ambient/mutation class of an `Http.send` request value at eval
// time [D:pure-stage2] — the per-method net split, resolved where the
// interpreter holds the request (the slice [PLAN-plan-apply] intercepts
// at eval). The method rides the request record as VUnion(case, None);
// the class map is Effects', shared with the checker so send{post} and
// send{get} classify identically both ends.
let httpRequestClass (reqV: Value) : Weir.Effects.EffectClass =
    match reqV with
    | VRecord("HttpRequest", f) -> Weir.Effects.httpMethodClass (httpMethodName (recGet "method" f))
    | v -> unreachable $"the checker rejects a request on {formatValue v}"

/// the eval-time effect class of a builtin call [D:pure-stage2]: the
/// name places every fixed-class effect (Effects.effectClass), and
/// `Http.send`'s per-method class is resolved from the request value the
/// interpreter holds at the call site. This is the partition made
/// consultable at eval — plan/apply's actual dependency. Returns None
/// for a name that is not classified-effectful (a pure builtin).
let effectClassOfCall (name: string) (args: Value list) : Weir.Effects.EffectClass option =
    match name with
    | "Http.send"
    | "Http.expect"
    | "Http.stream" ->
        match args with
        | reqV :: _ -> Some(httpRequestClass reqV)
        // no request in hand (partial application): its class is the
        // method's, unknowable until applied — the caller decides how to
        // treat an unresolved send; here it is honestly None
        | [] -> None
    | _ -> Weir.Effects.effectClass name

// auth is a union the runner encodes [D:http]: Basic is
// base64(user:pass), an encoding no caller should build by hand. The
// Secret is revealed here — the one deliberate reveal (the value
// reaches the socket in the clear, a stated non-claim, the argv
// analogue)
let private authHeaders (v: Value) : (string * string) list =
    match v with
    | VUnion("NoAuth", None) -> []
    | VUnion("Bearer", Some(VSecret t)) -> [ "Authorization", "Bearer " + t ]
    | VUnion("Basic", Some(VTuple [ VStr u; VSecret p ])) -> [ "Authorization", "Basic " + Http.basicToken u p ]
    | v -> unreachable $"the checker rejects this auth {formatValue v}"

let private httpBodyOf (v: Value) : (string * string) option =
    match v with
    | VUnion("NoBody", None) -> None
    // RawJson carries pre-serialized `to json` lines [D:http]: send joins them
    // with \n and sets the content type — byte-exact, the whole point over
    // curl -d (which strips the newlines)
    | VUnion("RawJson", Some(VSeq lines)) -> Some("application/json", lines |> Seq.map asString |> String.concat "\n")
    | VUnion("Text", Some(VStr s)) -> Some("text/plain", s)
    // Lines is the server response's streamed case [D:reply-lines]; on
    // the client send path it materializes (request-body streaming is
    // out of scope v1) — the lines join like Json's
    | VUnion("Lines", Some(VSeq lines)) -> Some("text/plain", lines |> Seq.map asString |> String.concat "\n")
    // Events is a response's case too [D:serve-event-id]; sent, its data
    // lines join as Lines' do
    | VUnion("Events", Some(VSeq events)) ->
        Some(
            "text/plain",
            events
            |> Seq.map (fun ev ->
                match ev with
                | VRecord(_, ef) -> asString (recGet "data" ef)
                | v -> unreachable $"the checker rejects an event of {formatValue v}")
            |> String.concat "\n"
        )
    // Form is the urlencoded write [D:http-dx]: pairs percent-encoded at
    // send, never by the caller
    | VUnion("Form", Some(VSeq pairs)) ->
        let kvs =
            pairs
            |> Seq.map (fun it ->
                match it with
                | VTuple [ VStr k; VStr v ] -> k, v
                | v -> unreachable $"the checker rejects a form pair {formatValue v}")

        Some("application/x-www-form-urlencoded", Http.formUrlEncode kvs)
    | v -> unreachable $"the checker rejects this body {formatValue v}"

let private headerPairs (v: Value) : (string * string) list =
    match v with
    | VSeq items ->
        items
        |> Seq.map (fun it ->
            match it with
            // secretHeaders: revealed at send, the same deliberate reveal
            | VTuple [ VStr k; (VStr hv | VSecret hv) ] -> k, hv
            | v -> unreachable $"the checker rejects a header pair {formatValue v}")
        |> List.ofSeq
    | v -> unreachable $"the checker rejects a header seq {formatValue v}"

let private httpDefaults: Value =
    VRecord(
        "HttpRequest",
        [
            "method", VUnion("Get", None)
            "url", VStr ""
            "auth", VUnion("NoAuth", None)
            "headers", VSeq []
            "secretHeaders", VSeq []
            "body", VUnion("NoBody", None)
            "timeout", VDur 30000L
            "insecure", VBool false
            "publicOnly", VBool false
        ]
    )

let private isAuthorization (k: string, _: string) : bool =
    System.String.Equals(k, "Authorization", System.StringComparison.OrdinalIgnoreCase)

let private requestUrl (f: (string * Value) list) : string =
    match recGet "url" f with
    | VStr s -> s
    | v -> unreachable $"url {formatValue v}"

// a send in the log [D:http-log]: at trace each hop's request line and
// headers and each response's status and headers, as they happen; at
// debug one line when it ends — every hop, the last status and the
// time, or the failure. A credential's value never prints: the request's
// sensitive header names and Set-Cookie show `***`, a URL's userinfo is
// redacted [D:url-redact]. None above debug, so a send then pays nothing
let private httpListener (sensitive: Set<string>) (method: string) (url: string) : Http.Listener option =
    if logThreshold > 1 then
        None
    else
        let clock = System.Diagnostics.Stopwatch()
        let line = System.Text.StringBuilder()
        let lastStatus = ref 0
        let lastMethod = ref method
        let masked = sensitive.Add "set-cookie"

        let header (k: string, v: string) =
            if masked.Contains(k.ToLowerInvariant()) then
                $"{k}: ***"
            else
                $"{k}: {v}"

        let trace (text: string) = logAt 0 "90" "trace" $"Http: {text}"

        Some {
            Sending =
                fun m u headers ->
                    let shown = Http.redactUrl u

                    if line.Length = 0 then
                        clock.Start()
                        line.Append(m).Append(' ').Append(shown) |> ignore
                    else
                        line.Append(" -> ").Append(lastStatus.Value).Append(' ') |> ignore

                        if m <> lastMethod.Value then
                            line.Append(m).Append(' ') |> ignore

                        line.Append shown |> ignore

                    lastMethod.Value <- m

                    if logThreshold <= 0 then
                        trace $"> {m} {shown}"
                        headers () |> List.iter (fun h -> trace $"> {header h}")
            Received =
                fun status headers ->
                    lastStatus.Value <- status

                    if logThreshold <= 0 then
                        trace $"< {status}"
                        headers () |> List.iter (fun h -> trace $"< {header h}")
            Ended =
                fun result ->
                    let hops =
                        if line.Length = 0 then
                            $"{method} {Http.redactUrl url}"
                        else
                            line.ToString()

                    match result with
                    | Ok status -> logAt 1 "36" "debug" $"Http: {hops} -> {status} in {clock.ElapsedMilliseconds}ms"
                    | Error why -> logAt 1 "36" "debug" $"Http: {hops} -> {why}"
        }

// translate the request record to Http.Req, send, raise on transport
// failure (status is data — the caller decides) [D:http]
let private prepareRequest (reqV: Value) : Http.Req * string =
    match reqV with
    | VRecord("HttpRequest", f) ->
        let get k = recGet k f

        let auth = authHeaders (get "auth")
        let secret = headerPairs (get "secretHeaders")
        let plain = headerPairs (get "headers")

        // `auth` and an explicit Authorization header would merge into one
        // invalid header on the wire — two credentials, refused
        if not auth.IsEmpty then
            (plain @ secret)
            |> List.tryFind isAuthorization
            |> Option.iter (fun (k, _) ->
                failwith
                    $"Http: the request sets both `auth` and an '{k}' header — two credentials for one header; keep one (`auth` is the usual spelling)")

        // the credential channels [D:secret-redirect]: auth's Authorization
        // and every secretHeaders name are dropped on a cross-origin
        // redirect, so the two channels agree (F4). The credential-bearing
        // names are dropped from plain `headers` too (Authorization,
        // Proxy-Authorization, Cookie) — as the BCL drops them. Names are
        // lowercased for a case-insensitive match, the same casing
        // Http.send filters on.
        let sensitive =
            (auth @ secret)
            |> List.map (fun (k, _) -> k.ToLowerInvariant())
            |> Set.ofList
            |> Set.union (Set.ofList [ "authorization"; "proxy-authorization"; "cookie" ])

        let url = requestUrl f

        // the URL's userinfo rides as Basic auth, as curl sends it, unless
        // the request already sets Authorization [D:url-redact]
        let urlAuth =
            if (auth @ plain @ secret) |> List.exists isAuthorization then
                []
            else
                Http.userinfoAuth url |> Option.toList

        let method = httpMethodName (get "method")

        let req: Http.Req = {
            Method = method
            Url = url
            Headers = urlAuth @ auth @ plain @ secret
            SensitiveHeaders = sensitive
            Body = httpBodyOf (get "body")
            TimeoutMs =
                (match get "timeout" with
                 // any positive Duration is honoured [D:long-waits]
                 | VDur ms when ms <= 0L -> failwith $"Http: the timeout must be positive; got {formatDuration ms}"
                 | VDur ms -> ms
                 | v -> unreachable $"timeout {formatValue v}")
            Insecure =
                (match get "insecure" with
                 | VBool b -> b
                 | v -> unreachable $"insecure {formatValue v}")
            Guard =
                (match get "publicOnly" with
                 | VBool true -> Some Http.nonPublic
                 | VBool false -> None
                 | v -> unreachable $"publicOnly {formatValue v}")
            Listen = httpListener sensitive method url
        }

        // refuse a header name or value carrying CR/LF/NUL at the send
        // boundary [D:http-header-bytes]: the outbound face of review
        // finding F3 — TryAddWithoutValidation would otherwise forge a
        // second header on the wire. One crossing, the argv-NUL
        // guard's shape.
        Http.refuseHeaderInjection "request header" failwith req.Headers

        // a header with no place on the wire is refused, never skipped
        // [D:http-header-unsendable]: a non-token name, a control or
        // non-ASCII value byte, a body header on a bodyless request
        Http.refuseUnsendableRequestHeader
            failwith
            req.Body.IsSome
            ((urlAuth @ auth @ secret)
             |> List.map (fun (k, _) -> k.ToLowerInvariant())
             |> Set.ofList)
            req.Headers

        // `Other v` is refused before send when v is not a method token
        // [D:http-method-token] — the header rule's sibling
        Http.methodUnsendable req.Method
        |> Option.iter (fun why -> failwith $"Http: {why}")

        let host =
            try
                System.Uri(req.Url).Host
            with _ ->
                // the unparseable-URL fallback names it in the wait label —
                // redact userinfo [D:url-redact], matching the transport
                // error's own fallback
                quoteData (Http.redactUrl req.Url)

        req, host
    | v -> unreachable $"the checker rejects a request on {formatValue v}"

let private sentResponse (sent: Result<Http.Resp, string * Http.TransportError>) : Http.Resp =
    match sent with
    | Ok resp -> resp
    // the TLS case names its per-request repair [D:http-s2]
    | Error(msg, Http.TlsUntrusted) -> failwith $"{msg} (a self-signed endpoint can opt out: insecure = true)"
    // the guard's refusals name the field that set it [D:http-public-only]
    | Error(msg, (Http.AddressRefused _ | Http.GuardedViaProxy _)) -> failwith $"{msg} (publicOnly = true)"
    | Error(msg, _) -> failwith msg

let private runRequest (reqV: Value) : Http.Resp =
    let req, host = prepareRequest reqV

    // the send is a boundary and a wait [D:pfirst-join] [D:repl-interrupt]
    Session.checkCancels ()

    let sent =
        Waiting.during $"{req.Method} {host}" (fun () -> Session.withWaitToken (fun t -> Http.send t req))

    Session.checkCancels ()
    sentResponse sent

// the response body under weir's one line law [D:http-body-lines]: a
// raw `.Split('\n')` kept a trailing-newline body's final "" (so a
// one-line file arrived as two elements), carried a stray \r on a CRLF
// body, and turned an empty body into [""] — none of which File.read
// (ReadAllLines) or command output (ReadLine) do. StringReader.ReadLine
// is the same reader command output uses, so `curl url` and an
// `Http.expect` body agree exactly. Public for the line-law pin.
let bodyLines (body: string) : string list = [
    use r = new StringReader(body)
    let mutable line = r.ReadLine()

    while not (isNull line) do
        yield line
        line <- r.ReadLine()
]

let private respBodyLines (resp: Http.Resp) : seq<Value> =
    resp.Body |> bodyLines |> List.map VStr :> seq<Value>

// status is data [D:http]: a 4xx/5xx binds, never raises (the `| complete`
// posture for exit codes); only transport failure raises
// a captured send's placeholder response [D:plan-apply]: a mutating
// Http.send inside a plan does not run (it is a pending HttpSend PlanOp), so
// it has no real response. It yields an empty response (status 0) — the
// body ran for its capture, its value is discarded; a script that reads
// this response inside the plan is reading a not-yet-sent request, the
// http analogue of known-after-apply.
let private plannedResponse: Value =
    VRecord("HttpResponse", [ "status", VInt 0L; "headers", VSeq []; "body", VSeq [] ])

let private responseValue (resp: Http.Resp) : Value =
    VRecord(
        "HttpResponse",
        [
            "status", VInt(int64 resp.Status)
            "headers", VSeq(resp.Headers |> List.map (fun (k, hv) -> VTuple [ VStr k; VStr hv ]))
            "body", VSeq(respBodyLines resp)
        ]
    )

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private runRequestSuspended (reqV: Value) =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let req, host = prepareRequest reqV
        Session.checkCancels ()
        let token = Session.withWaitToken id
        let waiting = Waiting.start $"{req.Method} {host}"

        let sent =
            try
                System.Runtime.CompilerServices.AsyncHelpers.Await(Http.sendAsync token req)
            finally
                waiting.Dispose()

        Session.checkCancels ()
        sentResponse sent
    )

let private runRequestAsync (reqV: Value) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let resp = awaitLeaf (runRequestSuspended reqV)
        responseValue resp
    )

// a captured request is read whole while the plan is still capturing
// [D:plan-apply], as a write's content is: a lazy body left in the PlanOp
// would run when the plan is shown or applied, outside the capture
let rec private planSnapshot (v: Value) : Value =
    match v with
    | VSeq items -> VSeq(items |> Seq.map planSnapshot |> Seq.toArray :> seq<Value>)
    | VRecord(n, fields) -> VRecord(n, fields |> List.map (fun (k, x) -> k, planSnapshot x))
    | VUnion(c, Some p) -> VUnion(c, Some(planSnapshot p))
    | VTuple xs -> VTuple(xs |> List.map planSnapshot)
    | v -> v

let private httpSendImpl: Value =
    let sync =
        VBuiltin(fun reqV ->
            // reads (GET/HEAD/OPTIONS/QUERY) run even inside a plan — they
            // inform it; only a mutating method is captured as an PlanOp
            // [D:plan-apply] (the per-method class resolves from the
            // request value)
            if PlanMode.active () && httpRequestClass reqV = Weir.Effects.Mutation then
                PlanMode.capture (VUnion("HttpSend", Some(planSnapshot reqV))) []
                plannedResponse
            else
                responseValue (runRequest reqV))

    registerAsync sync (fun reqV ->
        if PlanMode.active () && httpRequestClass reqV = Weir.Effects.Mutation then
            PlanMode.capture (VUnion("HttpSend", Some(planSnapshot reqV))) []
            Task.FromResult plannedResponse
        else
            runRequestAsync reqV)

    sync

// a constructor [D:http-s2]: `Http.get u` = `{ Http.defaults with
// method = Get; url = u }` byte-identically (pinned) — a record
// producer, not a builder combinator; names only the method, the one
// thing already enumerated. The common case stops naming the record.
let private httpCtor (methodCase: string) : Value =
    VBuiltin(fun urlV ->
        match urlV, httpDefaults with
        | VStr url, VRecord("HttpRequest", f) ->
            VRecord("HttpRequest", f |> recSet "method" (VUnion(methodCase, None)) |> recSet "url" (VStr url))
        | v, _ -> unreachable $"the checker rejects an Http constructor on {formatValue v}")

// the raising body read for a built request [D:http-dx]: the one
// raising spelling (the bare-url Http.fetch retired into it,
// [D:fetch-retired]) — non-2xx raises, body out; fetch's law
// (non-2xx raises, body only) for the request that needed `with` — auth,
// headers, a method. The raise names method, redacted url, status and a
// capped body snippet (a minified structured error usually fits whole);
// when the error body is data to inspect, Http.send binds it instead.
let private expectedBody (f: (string * Value) list) (resp: Http.Resp) : Value =
    if resp.Status < 200 || resp.Status >= 300 then
        let url = requestUrl f

        let snippet =
            let flat = resp.Body.Replace("\r", " ").Replace("\n", " ").Trim()

            if CodePoints.length flat > 200 then
                quoteData (CodePoints.head flat 200) + "…"
            else
                quoteData flat

        let detail = if snippet = "" then "" else $": {snippet}"
        let methodName = httpMethodName (recGet "method" f)

        failwith $"{methodName} {quoteData (Http.redactUrl url)} answered {resp.Status}{detail}"
    else
        VSeq(respBodyLines resp)

let private expectSuspended (reqV: Value) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        match reqV with
        | VRecord("HttpRequest", f) ->
            let resp = awaitLeaf (runRequestSuspended reqV)
            expectedBody f resp
        | v -> unreachable $"the checker rejects 'Http.expect' on {formatValue v}"
    )

let private httpExpectImpl: Value =
    suspendingN 1 (fun _ args ->
        match args with
        | [ reqV ] when not (PlanMode.active ()) -> expectSuspended reqV
        | _ -> null)
    <| VBuiltin(fun reqV ->
        match reqV with
        | VRecord("HttpRequest", f) ->
            // a mutating read inside a plan has no response to return —
            // the request would be a pending PlanOp [D:plan-apply]; refuse
            // loudly where send captures
            if PlanMode.active () && httpRequestClass reqV = Weir.Effects.Mutation then
                failwith
                    "inside a plan a mutating request is a pending PlanOp with no response, and Http.expect needs one — Http.send captures it as the PlanOp"
            else
                expectedBody f (runRequest reqV)
        | v -> unreachable $"the checker rejects 'Http.expect' on {formatValue v}")

// the streams `Http.stream` has opened and `Http.lines` has not yet
// taken [D:http-stream], by the id the handle carries. The id is the
// whole claim on the stream, so it is drawn at random: a counter let any
// code take another request's stream by counting [D:http-stream-handle]
let private httpStreams =
    System.Collections.Concurrent.ConcurrentDictionary<int64, Http.LineStream>()

let private newStreamId (s: Http.LineStream) : int64 =
    let draw () =
        System.BitConverter.ToInt64(System.Security.Cryptography.RandomNumberGenerator.GetBytes 8, 0)
        &&& System.Int64.MaxValue

    let mutable id = draw ()

    while not (httpStreams.TryAdd(id, s)) do
        id <- draw ()

    id

// an opened response as the handle a script holds [D:http-stream]: a
// refusal raises here, in Http.expect's words, and the handle carries
// no sequence for `try` to drain
let private streamHandle (f: (string * Value) list) (opened: Result<Http.Opened, string * Http.TransportError>) =
    match opened with
    | Error(msg, Http.TlsUntrusted) -> failwith $"{msg} (a self-signed endpoint can opt out: insecure = true)"
    // the guard's refusals name the field that set it [D:http-public-only]
    | Error(msg, (Http.AddressRefused _ | Http.GuardedViaProxy _)) -> failwith $"{msg} (publicOnly = true)"
    | Error(msg, _) -> failwith msg
    | Ok o when isNull o.Stream ->
        expectedBody f {
            Status = o.Status
            Headers = o.Headers
            Body = o.Refused
        }
    | Ok o ->
        let id = newStreamId o.Stream

        // one nobody takes is closed when the idle clock runs out
        // [D:http-stream-untaken]
        System.Threading.Tasks.Task
            .Delay(System.TimeSpan.FromMilliseconds(float o.Stream.IdleMs))
            .ContinueWith(fun (_: System.Threading.Tasks.Task) ->
                match httpStreams.TryRemove id with
                | true, s -> s.Close()
                | false, _ -> ())
        |> ignore

        VRecord(
            "HttpStream",
            [
                "status", VInt(int64 o.Status)
                "headers", VSeq(o.Headers |> List.map (fun (k, hv) -> VTuple [ VStr k; VStr hv ]))
                "id", VInt id
            ]
        )

let private planRefusesStream (reqV: Value) : unit =
    if PlanMode.active () && httpRequestClass reqV = Weir.Effects.Mutation then
        failwith
            "inside a plan a mutating request is a pending PlanOp with no response, and Http.stream needs one — Http.send captures it as the PlanOp"

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let private openSuspended (reqV: Value) =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let req, host = prepareRequest reqV
        Session.checkCancels ()
        let token = Session.withWaitToken id
        let waiting = Waiting.start $"{req.Method} {host}"

        let opened =
            try
                System.Runtime.CompilerServices.AsyncHelpers.Await(Http.openStreamAsync token req)
            finally
                waiting.Dispose()

        Session.checkCancels ()
        opened
    )

let private streamSuspended (reqV: Value) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        match reqV with
        | VRecord("HttpRequest", f) ->
            let opened = awaitLeaf (openSuspended reqV)
            streamHandle f opened
        | v -> unreachable $"the checker rejects 'Http.stream' on {formatValue v}"
    )

// open, then read [D:http-stream]: a flow awaits the open; anything else
// takes the blocking form, as Http.send does
let private httpStreamImpl: Value =
    suspendingN 1 (fun _ args ->
        match args with
        | [ reqV ] when not (PlanMode.active ()) -> streamSuspended reqV
        | _ -> null)
    <| VBuiltin(fun reqV ->
        match reqV with
        | VRecord("HttpRequest", f) ->
            planRefusesStream reqV
            let req, host = prepareRequest reqV
            Session.checkCancels ()

            let opened =
                Waiting.during $"{req.Method} {host}" (fun () ->
                    Session.withWaitToken (fun t -> Http.openStream t req))

            Session.checkCancels ()
            streamHandle f opened
        | v -> unreachable $"the checker rejects 'Http.stream' on {formatValue v}")

// a stream's lines [D:http-stream] [D:async-seq]: a flow pulls through
// NextAsync and holds no thread while a line is awaited; MoveNext is the
// same read taken in place. Each wait is a boundary a cancel cuts
// [D:pfirst-join] [D:repl-interrupt]
type private HttpLinesEnum(s: Http.LineStream) =
    let mutable current = VUnit

    let take (line: string) =
        if isNull line then
            false
        else
            current <- VStr line
            true

    interface ISuspPull with
        member _.TryNext() : bool = false

        member _.NextAsync(_: Flow) : Task<bool> =
            Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
                Session.checkCancels ()
                let token = Session.withWaitToken id
                use _cut = token.Register(fun () -> s.Cut())
                let line = System.Runtime.CompilerServices.AsyncHelpers.Await(s.NextAsync())
                Session.checkCancels ()
                take line
            )

    interface System.Collections.Generic.IEnumerator<Value> with
        member _.Current = current

    interface System.Collections.IEnumerator with
        member _.Current = box current

        member _.MoveNext() =
            Session.checkCancels ()

            let line =
                Session.withWaitToken (fun t ->
                    use _cut = t.Register(fun () -> s.Cut())
                    s.NextAsync().GetAwaiter().GetResult())

            Session.checkCancels ()
            take line

        member _.Reset() = raise (System.NotSupportedException())

    interface System.IDisposable with
        member _.Dispose() = s.Close()

type private HttpLinesSeq(s: Http.LineStream) =
    let mutable taken = false

    let once () =
        if taken then
            failwith
                "Http.lines: these lines are read as they arrive and cannot be read again — bind what you need from the first pass"

        taken <- true
        new HttpLinesEnum(s)

    // lines nobody ever read leave the stream open with no clock on it:
    // closed when the sequence itself is let go [D:http-stream-untaken]
    override _.Finalize() =
        if not taken then
            try
                s.Close()
            with _ ->
                ()

    interface ISuspSeq

    interface System.Collections.Generic.IEnumerable<Value> with
        member _.GetEnumerator() : System.Collections.Generic.IEnumerator<Value> = once ()

    interface System.Collections.IEnumerable with
        member _.GetEnumerator() : System.Collections.IEnumerator = once ()

let private httpLinesImpl: Value =
    VBuiltin(fun sv ->
        match sv with
        | VRecord("HttpStream", f) ->
            let id =
                match recGet "id" f with
                | VInt n -> n
                | v -> unreachable $"an HttpStream id of {formatValue v}"

            match httpStreams.TryRemove id with
            | false, _ ->
                failwith
                    "Http.lines: this stream is no longer open — its lines were already taken, or it waited untaken past the request's timeout; open another with Http.stream"
            | true, s -> VSeq(HttpLinesSeq s)
        | v -> unreachable $"the checker rejects 'Http.lines' on {formatValue v}")

// the query-string builder [D:http-s2] — named withQuery so it does not
// collide with `query` the method constructor. Percent-encodes each key
// and value: `$"{base}/search?q={term}"` can escape a path or break on a
// raw `&`; this cannot. (The non-claim's path half still stands.)
let private httpWithQueryImpl: Value =
    // data-last [D:sized-findings]: the URL is the pipeline operand
    // (`url |> Http.withQuery [(k, v)]`)
    VBuiltin(fun paramsV ->
        VBuiltin(fun baseV ->
            match baseV, paramsV with
            | VStr baseUrl, VSeq items ->
                let enc (x: string) = System.Uri.EscapeDataString x

                let qs =
                    items
                    |> Seq.map (fun it ->
                        match it with
                        | VTuple [ VStr k; VStr v ] -> $"{enc k}={enc v}"
                        | v -> unreachable $"the checker rejects a query pair {formatValue v}")
                    |> String.concat "&"

                if qs = "" then
                    VStr baseUrl
                else
                    // the query lands before any #fragment (a fragment is
                    // never sent, so a parameter inside it would be lost);
                    // a bare trailing `?` takes the pairs without a `&`
                    let url, fragment =
                        match baseUrl.IndexOf '#' with
                        | -1 -> baseUrl, ""
                        | i -> baseUrl.Substring(0, i), baseUrl.Substring i

                    let sep =
                        if url.EndsWith "?" then ""
                        elif url.Contains "?" then "&"
                        else "?"

                    VStr(url + sep + qs + fragment)
            | v, _ -> unreachable $"the checker rejects 'Http.withQuery' on {formatValue v}"))

// the header accessors [D:http-dx]: header names are case-insensitive
// by HTTP's own law, so the naive pairs filter is wrong by default —
// these are the one spelling that cannot miss ETag vs etag. Pairs stay
// the representation (Set-Cookie repeats legally); headerAll is the
// multiplicity read, wire order kept.
let private httpHeaderImpl (all: bool) : Value =
    VBuiltin(fun nameV ->
        VBuiltin(fun respV ->
            match nameV, respV with
            | VStr name, VRecord(_, f) ->
                let hits =
                    headerPairs (recGet "headers" f)
                    |> List.filter (fun (k, _) ->
                        System.String.Equals(k, name, System.StringComparison.OrdinalIgnoreCase))
                    |> List.map snd

                if all then
                    VSeq(hits |> Seq.map VStr)
                else
                    match hits with
                    | v :: _ -> VUnion("Some", Some(VStr v))
                    | [] -> VUnion("None", None)
            | v, _ -> unreachable $"the checker rejects 'Http.header' on {formatValue v}"))

// a record with a `headers` field of name/value pairs
// the row takes headers of either kind [D:list-type]
let private headersRow =
    TRowVar("h", [ "headers", TSeqK(TTuple [ TStr; TStr ], TVar "k!h") ])

let private httpMembers: (string * Ty * Value) list =
    let ctorTy = TFun(TStr, TNamed("HttpRequest", []))

    [
        "defaults", TNamed("HttpRequest", []), httpDefaults
        "send", TFun(TNamed("HttpRequest", []), TNamed("HttpResponse", [])), httpSendImpl
        "expect", TFun(TNamed("HttpRequest", []), listTy TStr), httpExpectImpl
        // the open-then-read pair [D:http-stream]
        "stream", TFun(TNamed("HttpRequest", []), TNamed("HttpStream", [])), httpStreamImpl
        "lines", TFun(TNamed("HttpStream", []), TSeq TStr), httpLinesImpl
        "withQuery", TFun(TSeq(TTuple [ TStr; TStr ]), TFun(TStr, TStr)), httpWithQueryImpl
        // anything that carries headers [D:header-any-record]: a client's
        // response, a handler's request, a response being built
        "header", TFun(TStr, TFun(headersRow, TNamed("Option", [ TStr ]))), httpHeaderImpl false
        "headerAll", TFun(TStr, TFun(headersRow, listTy TStr)), lists 2 (httpHeaderImpl true)
        "get", ctorTy, httpCtor "Get"
        "post", ctorTy, httpCtor "Post"
        "put", ctorTy, httpCtor "Put"
        "delete", ctorTy, httpCtor "Delete"
        "patch", ctorTy, httpCtor "Patch"
        "head", ctorTy, httpCtor "Head"
        "options", ctorTy, httpCtor "Options"
        "query", ctorTy, httpCtor "Query"
    ]

// ---- plan/apply: the Plan.* members [D:plan-apply] -----------------
// A Plan is a VRecord("Plan", ["ops", VSeq ops]) built by the `plan`
// region (Eval). Its ops are PlanOp VUnions. The members inspect (ops /
// isEmpty), render (preview — Secrets masked by formatValue), and
// perform (apply — replay through the normal mutation path,
// sequential, stopping at the first failing PlanOp with prior ops done,
// no rollback).

let private planOps (v: Value) : Value seq =
    match v with
    | VRecord("Plan", f) ->
        match recGet "ops" f with
        | VSeq ops -> ops
        | v -> unreachable $"a Plan's ops is not a seq: {formatValue v}"
    | v -> unreachable $"the checker rejects a Plan member on {formatValue v}"

// human render of one PlanOp [D:plan-apply] — formatValue masks a Secret in
// an HttpSend request via the recursive renderer, so a preview line
// never leaks an auth token
let private previewOp (op: Value) : string =
    // a path is data: CR, LF and escapes render visibly, so a name cannot
    // rewrite or forge a preview line [D:tty-echo-strict]
    let shown (p: string) =
        (sanitizeTtyEcho p).Replace("\n", "\\x0a")

    match op with
    | VUnion("WriteFile", Some(VTuple [ VStr p; VSeq lines ])) -> $"write {shown p} ({lines |> Seq.length} line(s))"
    | VUnion("WriteFileAtomic", Some(VTuple [ VStr p; VSeq lines ])) ->
        $"write {shown p} atomically ({lines |> Seq.length} line(s))"
    | VUnion("WriteText", Some(VTuple [ VStr p; VStr text ])) ->
        $"write {shown p} ({System.Text.Encoding.UTF8.GetByteCount text} byte(s) of text)"
    | VUnion("DeleteFile", Some(VStr p)) -> $"delete file {shown p}"
    | VUnion("CreateDir", Some(VStr p)) -> $"make dir {shown p}"
    | VUnion("DeleteDir", Some(VStr p)) -> $"delete dir {shown p}"
    | VUnion("DeleteTree", Some(VStr p)) -> $"delete tree {shown p}"
    | VUnion("CopyFile", Some(VTuple [ VStr s; VStr d ])) -> $"copy {shown s} -> {shown d}"
    | VUnion("CopyDir", Some(VTuple [ VStr s; VStr d ])) -> $"copy dir {shown s} -> {shown d}"
    | VUnion("MoveFile", Some(VTuple [ VStr s; VStr d ])) -> $"move {shown s} -> {shown d}"
    | VUnion("MoveDir", Some(VTuple [ VStr s; VStr d ])) -> $"move dir {shown s} -> {shown d}"
    | VUnion("HttpSend", Some req) -> $"http send {shown (formatValue req)}"
    | v -> shown (formatValue v)

// perform one PlanOp through the real IO [D:plan-apply] — each PlanOp names
// exactly one mutation builtin, and replays through that builtin's own
// performer, so apply runs the direct call's checks (Dir.delete's
// not-empty refusal, File.copy's file-only source). Apply runs with no
// active plan frame. Paths were resolved to absolute at capture
// [D:plan-path-bound], so apply replays the exact captured target — no
// re-resolve against the apply-time cwd.
let private applyOp (op: Value) : unit =
    match op with
    | VUnion("WriteFile", Some(VTuple [ VStr r; VSeq lines ])) ->
        writeGuard "Plan.apply (WriteFile)" r

        ioGuarded "Plan.apply (WriteFile)" r (fun () -> overwriteKeepingBom r lines)
    | VUnion("WriteFileAtomic", Some(VTuple [ VStr r; VSeq lines ])) ->
        writeGuard "Plan.apply (WriteFileAtomic)" r
        refuseFifoAtomic "Plan.apply (WriteFileAtomic)" r
        ioGuarded "Plan.apply (WriteFileAtomic)" r (fun () -> atomicReplace r lines)
    | VUnion("WriteText", Some(VTuple [ VStr r; VStr text ])) -> doWriteText "Plan.apply (WriteText)" r text
    | VUnion("DeleteFile", Some(VStr r)) -> doFileDelete "Plan.apply (DeleteFile)" r
    | VUnion("CreateDir", Some(VStr r)) -> doDirCreate "Plan.apply (CreateDir)" r
    | VUnion("DeleteDir", Some(VStr r)) -> doDirDelete "Plan.apply (DeleteDir)" r
    | VUnion("DeleteTree", Some(VStr r)) -> doDirDeleteAll "Plan.apply (DeleteTree)" r
    | VUnion("CopyFile", Some(VTuple [ VStr s; VStr d ])) -> doFileCopy "Plan.apply (CopyFile)" s d
    | VUnion("CopyDir", Some(VTuple [ VStr s; VStr d ])) -> doDirCopy "Plan.apply (CopyDir)" s d
    | VUnion("MoveFile", Some(VTuple [ VStr s; VStr d ])) -> doFileMove "Plan.apply (MoveFile)" s d
    | VUnion("MoveDir", Some(VTuple [ VStr s; VStr d ])) -> doDirMove "Plan.apply (MoveDir)" s d
    | VUnion("HttpSend", Some req) -> runRequest req |> ignore
    | v -> unreachable $"an unknown PlanOp reached Plan.apply: {formatValue v}"

let private planApplyImpl: Value =
    VBuiltin(fun v ->
        // apply-in-plan refuses [D:plan-apply]: the check catches it, but
        // a Plan value applied through an unchecked path (a computed
        // call) still must not capture-a-capture — refuse at runtime too
        if PlanMode.active () then
            failwith
                "Plan.apply is refused inside a 'plan' block — a mutation cannot be coherently captured; apply the plan OUTSIDE the block"

        // sequential, in capture order; stops at the first failing PlanOp
        // (prior ops stay done); no rollback — the non-claim, stated
        for op in planOps v do
            applyOp op

        VUnit)

let private planMembers: (string * Ty * Value) list =
    let planTy = TNamed("Plan", [])

    [
        "ops", TFun(planTy, listTy (TNamed("PlanOp", []))), lists 1 (VBuiltin(fun v -> VSeq(planOps v)))
        "preview",
        TFun(planTy, listTy TStr),
        lists 1 (VBuiltin(fun v -> VSeq(planOps v |> Seq.map (previewOp >> VStr))))
        "apply", TFun(planTy, TUnit), planApplyImpl
        "isEmpty", TFun(planTy, TBool), VBuiltin(fun v -> VBool(planOps v |> Seq.isEmpty))
    ]


// ---- Diff [D:diff-of]: where two values of one type differ -----------
// Structural, a lazy sequence included (`==` refuses that): one `-`/`+` pair
// of lines per difference, each naming the path to it; no lines when
// the two are the same
let private diffValues (expected: Value) (actual: Value) : string list =
    let out = ResizeArray<string>()
    let cap = 200
    let diffDepth = 100
    let mutable dropped = 0

    let line (sign: string) (path: string) (text: string) =
        if out.Count < cap then
            out.Add(
                if path = "" then
                    $"{sign} {text}"
                else
                    $"{sign} {path}: {text}"
            )
        else
            dropped <- dropped + 1

    // past this nesting the two sides are compared whole [D:eq-depth]:
    // equality is a heap work-list and the renderer bounds itself, so a
    // value of any depth costs no stack here
    let rec go (depth: int) (path: string) (a: Value) (b: Value) =
        match a, b with
        | _ when depth >= diffDepth ->
            if not (a.Equals b) then
                line "-" path (formatValue a)
                line "+" path (formatValue b)
        | VRecord(name, fa), VRecord(_, fb) ->
            // a request's url is shown as `show` shows it [D:url-redact-show]:
            // the walk reaches the field as a bare string, past the record
            // that says what it is
            let shown (k: string) (v: Value) =
                match name, k, v with
                | "HttpRequest", "url", VStr s -> VStr(Http.redactUrl s)
                | _ -> v

            for k, va in fa do
                match fb |> List.tryFind (fun (kb, _) -> kb = k) with
                | Some(_, vb) when name = "HttpRequest" && k = "url" ->
                    if not (va.Equals vb) then
                        line "-" $"{path}.{k}" (formatValue (shown k va))
                        line "+" $"{path}.{k}" (formatValue (shown k vb))
                | Some(_, vb) -> go (depth + 1) $"{path}.{k}" va vb
                | None -> line "-" $"{path}.{k}" (formatValue (shown k va))

            for k, vb in fb do
                if not (fa |> List.exists (fun (ka, _) -> ka = k)) then
                    line "+" $"{path}.{k}" (formatValue (shown k vb))
        | VUnion(ca, Some pa), VUnion(cb, Some pb) when ca = cb -> go (depth + 1) path pa pb
        | VTuple xs, VTuple ys when xs.Length = ys.Length ->
            List.iteri2 (fun i x y -> go (depth + 1) $"{path}.{i}" x y) xs ys
        | VSeq xs, VSeq ys ->
            let xs = Seq.toArray xs
            let ys = Seq.toArray ys

            for i in 0 .. max xs.Length ys.Length - 1 do
                if i < xs.Length && i < ys.Length then
                    go (depth + 1) $"{path}[{i}]" xs[i] ys[i]
                elif i < xs.Length then
                    line "-" $"{path}[{i}]" (formatValue xs[i])
                else
                    line "+" $"{path}[{i}]" (formatValue ys[i])
        | VMap ma, VMap mb ->
            for KeyValue(k, va) in ma do
                match Map.tryFind k mb with
                | Some vb -> go (depth + 1) $"{path}[{formatValue k}]" va vb
                | None -> line "-" $"{path}[{formatValue k}]" (formatValue va)

            for KeyValue(k, vb) in mb do
                if not (Map.containsKey k ma) then
                    line "+" $"{path}[{formatValue k}]" (formatValue vb)
        // a text of several lines differs by its lines
        | VStr x, VStr y when x <> y && (x.Contains '\n' || y.Contains '\n') ->
            let xs = x.Split '\n'
            let ys = y.Split '\n'

            for i in 0 .. max xs.Length ys.Length - 1 do
                let at =
                    if path = "" then
                        $"line {i + 1}"
                    else
                        $"{path} line {i + 1}"

                if i < xs.Length && i < ys.Length then
                    if xs[i] <> ys[i] then
                        line "-" at (formatValue (VStr xs[i]))
                        line "+" at (formatValue (VStr ys[i]))
                elif i < xs.Length then
                    line "-" at (formatValue (VStr xs[i]))
                else
                    line "+" at (formatValue (VStr ys[i]))
        | _ ->
            if not (a.Equals b) then
                line "-" path (formatValue a)
                line "+" path (formatValue b)

    go 0 "" expected actual

    if dropped > 0 then
        out.Add $"… {dropped} more line(s)"

    List.ofSeq out

let private diffMembers: (string * Ty * Value) list = [
    "of",
    TFun(tA, TFun(tA, listTy TStr)),
    VBuiltin(fun expected -> VBuiltin(fun actual -> VSeq(diffValues expected actual |> List.map VStr)))
]

// ---- Map<K, V> [D:map-keys]: any equatable key ---------------------
// The key var 'k carries Eq (the Map module's scheme override); the
// order is Value's CompareTo. The wire takes string keys only
// [D:map-string]. Data-last throughout; get asserts, tryGet asks.
let private tK = TVar "k"
let private mapTy (v: Ty) = TNamed("Map", [ tK; v ])

let private asMap (name: string) =
    function
    | VMap m -> m
    | v -> unreachable $"the checker rejects '{name}' on {formatValue v}"

// the scoped-process surface [D:scoped-procs]: the handle is data —
// pid/running/wait make the lifecycle inspectable, stop is the early
// teardown (the scope's own exit is then a no-op), tail reads the
// spill (the child's last words; poll-watch errors carry it free)
let private procTy = TNamed("Proc", [])

let private asProc (who: string) (v: Value) : ProcHandle =
    match v with
    | VProc h -> h
    | v -> unreachable $"the checker rejects '{who}' on {formatValue v}"

let private procMembers: (string * Ty * Value) list = [
    "pid", TFun(procTy, TInt), VBuiltin(fun v -> VInt(int64 (asProc "Proc.pid" v).Proc.Id))
    "running",
    TFun(procTy, TBool),
    VBuiltin(fun v ->
        let h = asProc "Proc.running" v

        VBool(
            try
                not h.Proc.HasExited
            with _ ->
                false
        ))
    "wait",
    TFun(procTy, TInt),
    VBuiltin(fun v ->
        let h = asProc "Proc.wait" v

        Waiting.during $"waiting for pid {h.Proc.Id}" (fun () ->
            Session.waitProcess h.Proc
            // a child killed by a teardown returns no code
            // [D:signal-main-unwind]
            Session.checkTeardown ()
            VInt(int64 h.Proc.ExitCode)))
    "stop",
    TFun(procTy, TUnit),
    VBuiltin(fun v ->
        // the run-time half of plan's refusal [D:plan-proc-runtime-guard]:
        // a stop reached through a helper's parameter is no call the
        // checker can name, and it stopped a real process in a dry run
        if Session.planGuardActive () then
            failwith
                "'Proc.stop' is refused inside 'plan' — it stops a real process, and a dry run changes nothing; stop the process outside the plan"

        Proc.stopTree (asProc "Proc.stop" v).Proc
        VUnit)
    "tail", TFun(procTy, listTy TStr), VBuiltin(fun v -> VSeq(procTail (asProc "Proc.tail" v) |> List.map VStr))
]

// the scoped-listener surface [D:http-serve]: the handle is data — port
// reads the bound port (a computed port is knowable), running reports
// whether the socket is still open. The within-serve scope owns the
// lifetime; there is no `stop` member (the scope is the teardown, unlike
// Proc where an early stop is meaningful).
let private serverTy = TNamed("Server", [])

let private asServer (who: string) (v: Value) : Serve.Handle =
    match v with
    | VServer h -> h
    | v -> unreachable $"the checker rejects '{who}' on {formatValue v}"

// the handler `Server.defaults` rests at [D:serve-defaults]: a server
// started with no handler says so and shows the line that sets one —
// `GET /` answers 200, anything else 404 with the same hint
let private serveLandingHint =
    "weir is serving, but no handler is set.\n\n"
    + "Set one with handler=, a function from the request to a response:\n\n"
    + "    let route = fun req -> Reply.text 200 \"hello\"\n"
    + "    within serve s handler=route\n"
    + "    until stopped\n"

let private serveLandingHandler: Value =
    VBuiltin(fun v ->
        match v with
        | VRecord("HttpServerRequest", f) ->
            let isRoot =
                match recGet "method" f, recGet "path" f with
                | VUnion("Get", None), VStr "/" -> true
                | _ -> false

            VRecord(
                "HttpServerResponse",
                [
                    "status", VInt(if isRoot then 200L else 404L)
                    "headers", VSeq [ VTuple [ VStr "Content-Type"; VStr "text/plain; charset=utf-8" ] ]
                    "body", VUnion("Text", Some(VStr serveLandingHint))
                ]
            )
        | v -> unreachable $"the checker rejects a serve request of {formatValue v}")

// the resting server [D:serve-defaults]: maxConcurrent is the CPU count
// with a floor of 8 — handlers mostly wait on I/O, and a 1-CPU container
// must not serve serially
let private serverDefaults: Value =
    VRecord(
        "ServerConfig",
        [
            // loopback unless asked otherwise [D:serve-bind]
            "bind", Eval.serverBind (VStr "loopback")
            "port", VUnion("None", None)
            "maxConcurrent", VInt(int64 (max 8 System.Environment.ProcessorCount))
            // sixteen waiting per default slot [D:serve-queue]: room for a
            // burst, a bound on what a stalled server holds
            "maxQueued", VInt(int64 (16 * max 8 System.Environment.ProcessorCount))
            "bodyTimeout", VDur 30_000L
            "maxBody", VSize(16L * 1024L * 1024L)
            "handler", serveLandingHandler
        ]
    )

// the request a handler test starts from [D:runtime-records]: a GET of
// "/" with nothing else, the base `{ Server.request with … }` updates
let private serverRequest: Value =
    VRecord(
        "HttpServerRequest",
        [
            "method", VUnion("Get", None)
            "path", VStr "/"
            "query", VStr ""
            "headers", VSeq []
            "body", VStr ""
        ]
    )

let private serverMembers: (string * Ty * Value) list = [
    "defaults", TNamed("ServerConfig", []), serverDefaults
    "request", TNamed("HttpServerRequest", []), serverRequest
    // the two words of a bind as values [D:serve-bind-type]: no string to
    // mistype; an address is `ServerBind.create "10.0.0.5"`
    "loopback", TNamed("ServerBind", []), Eval.serverBind (VStr "loopback")
    "any", TNamed("ServerBind", []), Eval.serverBind (VStr "any")
    "port", TFun(serverTy, TInt), VBuiltin(fun v -> VInt(int64 (asServer "Server.port" v).Port))
    "running", TFun(serverTy, TBool), VBuiltin(fun v -> VBool(not (asServer "Server.running" v).Closed))
    // the stream-producer failure channel [D:serve-stream]: a Stream
    // body whose producer raised mid-flight is not a raise out of the
    // handler (it aborts the client's body instead) — it surfaces here,
    // Proc.wait's data-not-raise shape, so a monitoring loop can tell a
    // truncated stream from a clean one. Occurrence order; empty until a
    // producer fails.
    "streamErrors",
    TFun(serverTy, listTy TStr),
    VBuiltin(fun v -> VSeq(Serve.streamErrors (asServer "Server.streamErrors" v) |> List.map VStr))
]

// Reply [D:reply]: the three responses a handler writes most, as the
// plain HttpServerResponse record — headers and stream bodies stay an
// ordinary record update
let private replyTy = TNamed("HttpServerResponse", [])

let private replyWith (headers: (string * Value) list) (status: Value) (body: Value) : Value =
    VRecord(
        "HttpServerResponse",
        [
            "status", status
            "headers", VSeq(headers |> List.map (fun (k, v) -> VTuple [ VStr k; v ]))
            "body", body
        ]
    )

let private replyOf: Value -> Value -> Value = replyWith []

// one more header on a response [D:reply-members]: html and redirect
// carry a header of their own, which a `with headers = …` would drop
let private replyHeader (name: Value) (value: Value) (resp: Value) : Value =
    match resp with
    | VRecord(n, fields) ->
        VRecord(
            n,
            fields
            |> List.map (function
                | "headers", VSeq hs -> "headers", VSeq(Seq.append hs [ VTuple [ name; value ] ])
                | f -> f)
        )
    | v -> v

let private replyRawJson: Value =
    VBuiltin(fun status -> VBuiltin(fun lines -> replyOf status (VUnion("RawJson", Some lines))))

let private replyMembers: (string * Ty * Value) list = [
    "empty", TFun(TInt, replyTy), VBuiltin(fun status -> replyOf status (VUnion("NoBody", None)))
    "text",
    TFun(TInt, TFun(TStr, replyTy)),
    VBuiltin(fun status -> VBuiltin(fun s -> replyOf status (VUnion("Text", Some s))))
    // the checker renders the value where it is written; the member
    // itself receives the lines [D:json-value]
    "json", TFun(TInt, TFun(tA, replyTy)), replyRawJson
    "rawJson", TFun(TInt, TFun(TSeq TStr, replyTy)), replyRawJson
    "html",
    TFun(TInt, TFun(TStr, replyTy)),
    VBuiltin(fun status ->
        VBuiltin(fun s ->
            replyWith [ "content-type", VStr "text/html; charset=utf-8" ] status (VUnion("Text", Some s))))
    // plain lines as they are produced [D:reply-lines]
    "lines",
    TFun(TInt, TFun(TSeq TStr, replyTy)),
    VBuiltin(fun status -> VBuiltin(fun lines -> replyOf status (VUnion("Lines", Some lines))))
    "events",
    TFun(TInt, TFun(TSeq(TNamed("ServerEvent", [])), replyTy)),
    VBuiltin(fun status -> VBuiltin(fun events -> replyOf status (VUnion("Events", Some events))))
    "redirect",
    TFun(TInt, TFun(TStr, replyTy)),
    VBuiltin(fun status -> VBuiltin(fun url -> replyWith [ "location", url ] status (VUnion("NoBody", None))))
    "withHeader",
    TFun(TStr, TFun(TStr, TFun(replyTy, replyTy))),
    VBuiltin(fun name -> VBuiltin(fun value -> VBuiltin(replyHeader name value)))
]

// Net [D:scoped-procs]: one readiness probe — poll's body. The host
// is an argument [D:surface-0-1]; localhost is the scoped-process
// pattern.
let private netMembers: (string * Ty * Value) list = [
    "portOpen",
    TFun(TStr, TFun(TInt, TBool)),
    VBuiltin(fun h ->
        VBuiltin(fun v ->
            match h, v with
            | VStr host, VInt port ->
                if port < 1L || port > 65535L then
                    failwith $"Net.portOpen: a port is 1..65535; got {port}"

                if System.String.IsNullOrWhiteSpace host then
                    failwith "Net.portOpen: the host is empty — name one, such as \"127.0.0.1\""

                // an address literal, and localhost as the loopback
                // addresses, connect with no lookup (getaddrinfo on a
                // loaded macOS runner turned "127.0.0.1" into ~400ms
                // per probe and the poll starved past its own timeout);
                // any other name is resolved, and one that does not
                // resolve is a port that is not open
                let addresses =
                    if host = "localhost" then
                        [| System.Net.IPAddress.Loopback; System.Net.IPAddress.IPv6Loopback |]
                    else
                        match System.Net.IPAddress.TryParse host with
                        | true, address -> [| address |]
                        | _ ->
                            try
                                System.Net.Dns.GetHostAddresses host
                            with _ -> [||]

                let accepts (address: System.Net.IPAddress) =
                    try
                        use sock =
                            new System.Net.Sockets.Socket(
                                address.AddressFamily,
                                System.Net.Sockets.SocketType.Stream,
                                System.Net.Sockets.ProtocolType.Tcp
                            )

                        sock.ConnectAsync(address, toIntArg "Net.portOpen" Amount port).Wait 250
                        && sock.Connected
                    with _ ->
                        false

                VBool(addresses |> Array.exists accepts)
            | _ -> unreachable $"the checker rejects 'Net.portOpen' on {formatValue h} and {formatValue v}"))
]

// a point on the UTC timeline [D:instant]: the boring subset — no
// local zones, no calendar arithmetic; parse in, epoch out, `-` for
// the Duration between (the binop table's arms)
let private instantMembers: (string * Ty * Value) list =
    let parseP, tryParseP = parsePairImpl "Instant" parseInstantMs VInstant

    [
        "now", TFun(TUnit, TInstant), VBuiltin(fun _ -> VInstant(System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
        "parse", TFun(TStr, TInstant), parseP
        "tryParse", TFun(TStr, TNamed("Option", [ TInstant ])), tryParseP
        "parseWith",
        TFun(TStr, TFun(TStr, TInstant)),
        VBuiltin(fun fmtV ->
            VBuiltin(fun v ->
                match fmtV, v with
                | VStr fmt, VStr text ->
                    (match parseInstantWithMs fmt text with
                     | Ok ms -> VInstant ms
                     | Error e -> failwith $"Instant.parseWith: {e}")
                | _ -> unreachable "the checker rejects 'Instant.parseWith' on these arguments"))
        "tryParseWith",
        TFun(TStr, TFun(TStr, TNamed("Option", [ TInstant ]))),
        VBuiltin(fun fmtV ->
            VBuiltin(fun v ->
                match fmtV, v with
                | VStr fmt, VStr text ->
                    // a FORMAT defect raises here too, whatever the input —
                    // only an input miss is None
                    (match instantFormatDefect fmt with
                     | Some defect -> failwith $"Instant.tryParseWith: {defect}"
                     | None ->
                         match parseInstantWithMs fmt text with
                         | Ok ms -> VUnion("Some", Some(VInstant ms))
                         | Error _ -> VUnion("None", None))
                | _ -> unreachable "the checker rejects 'Instant.tryParseWith' on these arguments"))
        "toEpochMillis",
        TFun(TInstant, TInt),
        VBuiltin(fun v ->
            match v with
            | VInstant ms -> VInt ms
            | v -> unreachable $"the checker rejects 'Instant.toEpochMillis' on {formatValue v}")
        "ofEpochMillis",
        TFun(TInt, TInstant),
        VBuiltin(fun v ->
            match v with
            | VInt ms -> VInstant(checkInstant "Instant.ofEpochMillis" ms)
            | v -> unreachable $"the checker rejects 'Instant.ofEpochMillis' on {formatValue v}")
    ]

// the uuid generators [D:uuid]. Bytes are big-endian (RFC 9562 network
// order) everywhere; Guid's default byte array is mixed-endian, so it is
// never used. Randomness is RandomNumberGenerator only.
let private uuidOfBytes (b: byte[]) =
    System.Guid(System.ReadOnlySpan<byte>(b), bigEndian = true)

let private uuidBytes (g: System.Guid) = g.ToByteArray(bigEndian = true)

let private uuidRandom (n: int) =
    let b = Array.zeroCreate<byte> n
    System.Security.Cryptography.RandomNumberGenerator.Fill(System.Span<byte>(b))
    b

let private uuidStamp (b: byte[]) (ver: int) =
    b[6] <- byte ((int b[6] &&& 0x0F) ||| (ver <<< 4))
    b[8] <- byte ((int b[8] &&& 0x3F) ||| 0x80)

let private uuidV4 () =
    let b = uuidRandom 16
    uuidStamp b 4
    uuidOfBytes b

let private uuidV5 (ns: System.Guid) (name: string) =
    let h =
        System.Security.Cryptography.SHA1.HashData(
            Array.append (uuidBytes ns) (System.Text.Encoding.UTF8.GetBytes name)
        )

    let b = h[0..15]
    uuidStamp b 5
    uuidOfBytes b

// unix_ts_ms is 48 bits; v7 encodes nothing before the epoch
let private uuidMaxMs = (1L <<< 48) - 1L

// v7 = 48-bit ms + rand_a + rand_b; randA fills the 12 bits after the
// version nibble
let private uuidV7Build (ms: int64) (randA: int) =
    let b = Array.zeroCreate<byte> 16
    System.Security.Cryptography.RandomNumberGenerator.Fill(System.Span<byte>(b, 8, 8))

    for i in 0..5 do
        b[i] <- byte (ms >>> (40 - 8 * i))

    b[6] <- byte (0x70 ||| ((randA >>> 8) &&& 0x0F))
    b[7] <- byte (randA &&& 0xFF)
    b[8] <- byte ((int b[8] &&& 0x3F) ||| 0x80)
    uuidOfBytes b

// per-process monotonic state, RFC 9562 §6.2 method 1: rand_a is a
// counter, seeded each new ms with 11 random bits (the top bit stays 0
// as the RFC's rollover guard — at least 2049 increments per ms)
let private uuidGate = obj ()
let mutable private uuidLastMs = System.Int64.MinValue
let mutable private uuidCounter = 0

let private uuidSeed () =
    let b = uuidRandom 2
    ((int b[0] <<< 8) ||| int b[1]) &&& 0x7FF

let private uuidV7Fresh (ms: int64) =
    let b = uuidRandom 2
    uuidV7Build ms (((int b[0] <<< 8) ||| int b[1]) &&& 0xFFF)

// a clock that steps back reuses the last ms and keeps counting (§6.2
// monotonic error checking); overflow advances the ms by one
let private uuidV7 () =
    let now = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

    lock uuidGate (fun () ->
        if now > uuidLastMs then
            uuidLastMs <- now
            uuidCounter <- uuidSeed ()
        elif uuidCounter < 0xFFF then
            uuidCounter <- uuidCounter + 1
        else
            uuidLastMs <- uuidLastMs + 1L
            uuidCounter <- uuidSeed ()

        uuidV7Build uuidLastMs uuidCounter)

// v7At keeps its timestamp exactly. It joins the monotonic state only
// for last <= ms <= now: an earlier ms, a future ms (which would drag
// every later v7 ahead of the clock) or a full counter gets fresh
// randomness with no ordering guarantee
let private uuidV7At (ms: int64) =
    if ms < 0L || ms > uuidMaxMs then
        let shown =
            if
                ms >= System.DateTimeOffset.MinValue.ToUnixTimeMilliseconds()
                && ms <= System.DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            then
                formatInstant ms
            else
                $"epoch ms {ms}"

        failwith $"Uuid.v7At: {shown} is outside v7's range (the unix epoch onward, 48-bit milliseconds)"

    let now = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()

    lock uuidGate (fun () ->
        if ms < uuidLastMs || ms > now then
            uuidV7Fresh ms
        elif ms > uuidLastMs then
            uuidLastMs <- ms
            uuidCounter <- uuidSeed ()
            uuidV7Build ms uuidCounter
        elif uuidCounter < 0xFFF then
            uuidCounter <- uuidCounter + 1
            uuidV7Build ms uuidCounter
        else
            uuidV7Fresh ms)

let private uuidVersion (g: System.Guid) = int (uuidBytes g).[6] >>> 4

// Some only for an RFC-variant v7 whose timestamp an Instant can show
// (a parsed v7 may carry any 48-bit value; past year 9999 has no ISO
// spelling)
let private uuidInstant (g: System.Guid) =
    let b = uuidBytes g

    if (int b[6] >>> 4) = 7 && (int b[8] >>> 6) = 2 then
        let mutable ms = 0L

        for i in 0..5 do
            ms <- (ms <<< 8) ||| int64 b[i]

        if ms <= System.DateTimeOffset.MaxValue.ToUnixTimeMilliseconds() then
            Some ms
        else
            None
    else
        None

// RFC 9562 Table 3 (6ba7b813 is unassigned)
let private uuidNamespaces = [
    "dns", "6ba7b810-9dad-11d1-80b4-00c04fd430c8"
    "url", "6ba7b811-9dad-11d1-80b4-00c04fd430c8"
    "oid", "6ba7b812-9dad-11d1-80b4-00c04fd430c8"
    "x500", "6ba7b814-9dad-11d1-80b4-00c04fd430c8"
]

let private uuidMembers: (string * Ty * Value) list =
    let parseP, tryParseP = parsePairImpl "Uuid" parseUuid VUuid
    let optUuid = TNamed("Option", [ TUuid ])

    let one (name: string) (f: System.Guid -> Value) =
        VBuiltin(fun v ->
            match v with
            | VUuid g -> f g
            | v -> unreachable $"the checker rejects 'Uuid.{name}' on {formatValue v}")

    [
        "v4", TFun(TUnit, TUuid), VBuiltin(fun _ -> VUuid(uuidV4 ()))
        "v7", TFun(TUnit, TUuid), VBuiltin(fun _ -> VUuid(uuidV7 ()))
        "v7At",
        TFun(TInstant, TUuid),
        VBuiltin(fun v ->
            match v with
            | VInstant ms -> VUuid(uuidV7At ms)
            | v -> unreachable $"the checker rejects 'Uuid.v7At' on {formatValue v}")
        "v5",
        TFun(TUuid, TFun(TStr, TUuid)),
        VBuiltin(fun nsV ->
            VBuiltin(fun nameV ->
                match nsV, nameV with
                | VUuid ns, VStr name -> VUuid(uuidV5 ns name)
                | _ -> unreachable "the checker rejects 'Uuid.v5' on these arguments"))
        "ns",
        TNamed("UuidNamespaces", []),
        VRecord(
            "UuidNamespaces",
            uuidNamespaces
            |> List.map (fun (k, s) -> k, VUuid(System.Guid.ParseExact(s, "D")))
        )
        "parse", TFun(TStr, TUuid), parseP
        "tryParse", TFun(TStr, optUuid), tryParseP
        "version", TFun(TUuid, TInt), one "version" (fun g -> VInt(int64 (uuidVersion g)))
        "instant",
        TFun(TUuid, TNamed("Option", [ TInstant ])),
        one "instant" (uuidInstant >> Option.map VInstant >> vOpt)
        "nil", TUuid, VUuid System.Guid.Empty
        "max", TUuid, VUuid System.Guid.AllBitsSet
        "toBytes", TFun(TUuid, TBytes), one "toBytes" (fun g -> VBytes(uuidBytes g))
        "fromBytes",
        TFun(TBytes, TUuid),
        VBuiltin(fun v ->
            match v with
            | VBytes b when b.Length = 16 -> VUuid(uuidOfBytes b)
            | VBytes b -> failwith $"Uuid.fromBytes: a uuid is 16 bytes, got {b.Length}"
            | v -> unreachable $"the checker rejects 'Uuid.fromBytes' on {formatValue v}")
    ]

let private mapMembers: (string * Ty * Value) list = [
    "ofPairs",
    TFun(TSeq(TTuple [ tK; tA ]), mapTy tA),
    VBuiltin(fun v ->
        match v with
        | VSeq items ->
            // duplicate keys: last wins, matching the JSON boundary's
            // stated law — never a silent first-wins split
            items
            |> Seq.fold
                (fun m x ->
                    match x with
                    | VTuple [ k; value ] -> Map.add k value m
                    | v -> unreachable $"the checker rejects a pair {formatValue v}")
                Map.empty
            |> VMap
        | v -> unreachable $"the checker rejects 'Map.ofPairs' on {formatValue v}")
    "pairs",
    TFun(mapTy tA, listTy (TTuple [ tK; tA ])),
    VBuiltin(fun v ->
        VSeq(
            asMap "Map.pairs" v
            |> Seq.map (fun kv -> VTuple [ kv.Key; kv.Value ])
            |> Seq.toArray
        ))
    "keys", TFun(mapTy tA, listTy tK), VBuiltin(fun v -> VSeq(asMap "Map.keys" v |> Seq.map _.Key |> Seq.toArray))
    "values", TFun(mapTy tA, listTy tA), VBuiltin(fun v -> VSeq(asMap "Map.values" v |> Seq.map _.Value |> Seq.toArray))
    "get",
    TFun(tK, TFun(mapTy tA, tA)),
    VBuiltin(fun k ->
        VBuiltin(fun mv ->
            match Map.tryFind k (asMap "Map.get" mv) with
            | Some v -> v
            | None ->
                // a string key keeps its quotes; any other renders as
                // show does (a Secret masks) [D:map-keys]
                match k with
                | VStr key -> failwith $"Map.get: no key \"{excerpt key}\""
                | k -> failwith $"Map.get: no key {excerpt (formatValue k)}"))
    "tryGet",
    TFun(tK, TFun(mapTy tA, TNamed("Option", [ tA ]))),
    VBuiltin(fun k -> VBuiltin(fun mv -> vOpt (Map.tryFind k (asMap "Map.tryGet" mv))))
    "has",
    TFun(tK, TFun(mapTy tA, TBool)),
    VBuiltin(fun k -> VBuiltin(fun mv -> VBool(Map.containsKey k (asMap "Map.has" mv))))
    "length", TFun(mapTy tA, TInt), VBuiltin(fun v -> VInt(int64 (asMap "Map.length" v).Count))
    "add",
    TFun(tK, TFun(tA, TFun(mapTy tA, mapTy tA))),
    VBuiltin(fun k -> VBuiltin(fun value -> VBuiltin(fun mv -> VMap(Map.add k value (asMap "Map.add" mv)))))
    "remove",
    TFun(tK, TFun(mapTy tA, mapTy tA)),
    VBuiltin(fun k -> VBuiltin(fun mv -> VMap(Map.remove k (asMap "Map.remove" mv))))
]

// ---- structural walks [D:structural-walk] --------------------------------
// the frontier/visited worklist as a builtin: a graph or tree walk needs
// no recursion, and the bound is structural — the visited set caps a
// finite graph, the step budget caps everything else with a teaching
// error, never a hang. The frontier is FIFO (breadth-first; sibling
// order = the seq's order), so a parent is always processed before the
// children it discovers.
let private frontierBudget = 100000

let private frontierWalk
    (who: string)
    (keyFor: Value -> string option)
    (onNode: Value -> Value seq)
    (initial: Value seq)
    : unit =
    let queue = System.Collections.Generic.Queue<Value>()
    // the keys queued or processed: a node is queued once, so what waits
    // in the queue is work the budget must still pay for
    let visited = System.Collections.Generic.HashSet<string>()
    let mutable steps = 0

    // the budget is checked where a node is discovered: an endless child
    // seq or frontier raises at its 100001st node instead of filling
    // memory before the first step
    let enqueue (node: Value) =
        let fresh = keyFor node |> Option.forall visited.Add

        if fresh then
            if steps + queue.Count >= frontierBudget then
                failwith
                    $"{who}: exceeded {frontierBudget} steps — the limit counts every node taken, not depth; is the graph finite, or is the key too coarse to dedup?"

            queue.Enqueue node

    initial |> Seq.iter enqueue

    while queue.Count > 0 do
        let node = queue.Dequeue()
        steps <- steps + 1
        onNode node |> Seq.iter enqueue

let private frontierFoldImpl: Value =
    VBuiltin(fun keyOf ->
        VBuiltin(fun seed ->
            VBuiltin(fun step ->
                VBuiltin(fun frontier ->
                    match frontier with
                    | VSeq initial ->
                        let mutable acc = seed

                        frontierWalk
                            "Frontier.fold"
                            (fun n ->
                                match apply keyOf n with
                                // "" opts the node out of dedup — the
                                // tree convention [D:structural-walk]
                                | VStr "" -> None
                                | VStr k -> Some k
                                | v -> unreachable $"the checker rejects a non-string key: {formatValue v}")
                            (fun n ->
                                match apply (apply step acc) n with
                                | VTuple [ acc'; VSeq children ] ->
                                    acc <- acc'
                                    children
                                | v ->
                                    unreachable $"the checker rejects a non-(acc, children) step: {formatValue v}")
                            initial

                        acc
                    | v -> unreachable $"the checker rejects 'Frontier.fold' on {formatValue v}"))))

let private graphReachImpl: Value =
    VBuiltin(fun keyOf ->
        VBuiltin(fun neighbors ->
            VBuiltin(fun start ->
                let reached = ResizeArray<Value>()

                frontierWalk
                    "Graph.reach"
                    (fun n ->
                        match apply keyOf n with
                        | VStr k -> Some k
                        | v -> unreachable $"the checker rejects a non-string key: {formatValue v}")
                    (fun n ->
                        reached.Add n

                        match apply neighbors n with
                        | VSeq cs -> cs
                        | v -> unreachable $"the checker rejects non-seq neighbors: {formatValue v}")
                    [ start ]

                VSeq(List.ofSeq reached))))

let private treeWalkImpl: Value =
    VBuiltin(fun step ->
        VBuiltin(fun root ->
            frontierWalk
                "Tree.walk"
                (fun _ -> None)
                (fun n ->
                    match apply step n with
                    | VSeq cs -> cs
                    | v -> unreachable $"the checker rejects non-seq children: {formatValue v}")
                [ root ]

            VUnit))

// [D:tree-fold]: children before their parent, on a heap stack of
// frames, so depth costs no host stack
let private treeFoldImpl: Value =
    VBuiltin(fun children ->
        VBuiltin(fun combine ->
            VBuiltin(fun root ->
                let stack =
                    System.Collections.Generic.Stack<
                        struct (Value * System.Collections.Generic.IEnumerator<Value> * ResizeArray<Value>)
                     >()

                let mutable steps = 0
                let mutable result = VUnit

                let enter (n: Value) =
                    if steps >= frontierBudget then
                        failwith
                            $"Tree.fold: exceeded {frontierBudget} nodes — the limit counts every node visited, not depth, and a subtree two parents share is visited for each; is the tree this large, or does a branch never end?"

                    steps <- steps + 1

                    match apply children n with
                    | VSeq cs -> stack.Push(struct (n, cs.GetEnumerator(), ResizeArray<Value>()))
                    | v -> unreachable $"the checker rejects non-seq children: {formatValue v}"

                try
                    enter root

                    while stack.Count > 0 do
                        let struct (n, e, results) = stack.Peek()

                        if e.MoveNext() then
                            enter e.Current
                        else
                            stack.Pop() |> ignore
                            e.Dispose()
                            let r = apply (apply combine n) (VSeq(results.ToArray() :> seq<Value>))

                            if stack.Count > 0 then
                                let struct (_, _, parent) = stack.Peek()
                                parent.Add r
                            else
                                result <- r
                finally
                    for struct (_, e, _) in stack do
                        e.Dispose()

                result)))

let private frontierMembers: (string * Ty * Value) list = [
    "fold",
    TFun(TFun(tA, TStr), TFun(tB, TFun(TFun(tB, TFun(tA, TTuple [ tB; TSeq tA ])), TFun(TSeq tA, tB)))),
    frontierFoldImpl
]

let private graphMembers: (string * Ty * Value) list = [
    "reach", TFun(TFun(tA, TStr), TFun(TFun(tA, TSeq tA), TFun(tA, listTy tA))), graphReachImpl
]

let private treeMembers: (string * Ty * Value) list = [
    "walk", TFun(TFun(tA, TSeq tA), TFun(tA, TUnit)), treeWalkImpl
    "fold", TFun(TFun(tA, TSeq tA), TFun(TFun(tA, TFun(TSeq tB, tB)), TFun(tA, tB))), treeFoldImpl
]

// ---- the typeless yaml boundary [D:yaml-nodes] ----------------------------
// Yaml.parse reads one document into the public DNode union (structure
// held whole, undeclared keys included — what typed RMW cannot do);
// Yaml.merge applies a `yaml patch` district. Pure value ops — the file
// round-trip is composition (File.read |> Yaml.parse |> Yaml.merge p
// |> to yaml |> File.write), so the one mutation stays visible.

let private ymapPairs (xs: Value seq) : (string * Value) list =
    xs
    |> Seq.map (fun p ->
        match p with
        | VTuple [ VStr k; v ] -> k, v
        | v -> unreachable $"a DMap pair is (string, DNode): {formatValue v}")
    |> List.ofSeq

// structural node equality: DMap order-insensitive (a reordered mapping
// is the same document), DSeq order-sensitive; seqs forced
let rec private yamlEq (a: Value) (b: Value) : bool =
    match a, b with
    | VUnion("DMap", Some(VSeq ap)), VUnion("DMap", Some(VSeq bp)) ->
        let al, bl = ymapPairs ap |> List.sortBy fst, ymapPairs bp |> List.sortBy fst

        al.Length = bl.Length
        && List.forall2 (fun (ka, va) (kb, vb) -> ka = kb && yamlEq va vb) al bl
    | VUnion("DSeq", Some(VSeq ai)), VUnion("DSeq", Some(VSeq bi)) ->
        let al, bl = List.ofSeq ai, List.ofSeq bi
        al.Length = bl.Length && List.forall2 yamlEq al bl
    | VUnion(na, pa), VUnion(nb, pb) -> na = nb && pa = pb
    | _ -> false

// a patch subtree inserted where no target exists: tombstones mean
// absence, and absent it already is — they strip to nothing
let rec private stripDrops (v: Value) : Value option =
    match v with
    | VUnion("|ydrop", _) -> None
    | VUnion("DMap", Some(VSeq pairs)) ->
        pairs
        |> Seq.choose (fun p ->
            match p with
            | VTuple [ VStr k; pv ] -> stripDrops pv |> Option.map (fun sv -> VTuple [ VStr k; sv ])
            | v -> unreachable $"a DMap pair is (string, DNode): {formatValue v}")
        |> List.ofSeq
        |> fun ps -> Some(VUnion("DMap", Some(VSeq(List.toSeq ps))))
    | VUnion("DSeq", Some(VSeq items)) ->
        items
        |> Seq.choose (fun i ->
            match i with
            | VUnion("|ydropitem", _) -> None
            | i -> stripDrops i)
        |> List.ofSeq
        |> fun xs -> Some(VUnion("DSeq", Some(VSeq(List.toSeq xs))))
    | v -> Some v

// a node's shape as text: the same text for any two nodes `yamlEq` calls
// equal, and for some it does not — it finds the candidates `yamlEq` then
// judges, so a lookup replaces a scan without deciding anything itself
// [D:data-walk-bounded]
let rec private yamlShape (sb: System.Text.StringBuilder) (v: Value) : unit =
    match v with
    | VUnion("DMap", Some(VSeq pairs)) ->
        sb.Append "M{" |> ignore

        for k, pv in ymapPairs pairs |> List.sortBy fst do
            sb.Append(k.Length).Append(':').Append(k) |> ignore
            yamlShape sb pv

        sb.Append '}' |> ignore
    | VUnion("DSeq", Some(VSeq items)) ->
        sb.Append "S[" |> ignore

        for i in items do
            yamlShape sb i

        sb.Append ']' |> ignore
    | VUnion(name, payload) ->
        sb.Append('U').Append(name).Append(':') |> ignore

        (match payload with
         | Some(VStr t) -> sb.Append('s').Append(t.Length).Append(':').Append(t)
         | Some(VInt n) -> sb.Append('i').Append(n).Append(';')
         | Some(VBool b) -> sb.Append(if b then "t;" else "f;")
         // the two zeros are one value to `=`
         | Some(VFloat f) when f = 0.0 -> sb.Append "d0;"
         | Some(VFloat f) ->
             sb.Append('d').Append(f.ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
         | Some _ -> sb.Append "?;"
         | None -> sb.Append "-;")
        |> ignore
    | _ -> sb.Append "?;" |> ignore

let private yamlShapeOf (v: Value) : string =
    let sb = System.Text.StringBuilder()
    yamlShape sb v
    sb.ToString()

/// the merge key's value under a mapping item, when present
let private keyValOf (by: string) (v: Value) : Value option =
    match v with
    | VUnion("DMap", Some(VSeq pairs)) ->
        pairs
        |> Seq.tryPick (fun p ->
            match p with
            | VTuple [ VStr k; pv ] when k = by -> Some pv
            | _ -> None)
    | _ -> None

// the depth the YAML reader stops at [D:data-walk-bounded]
let private yamlMergeDepth = 500

/// does the node nest deeper than `limit`? Found without recursion — the
/// question is asked of values no reader bounded
let private yamlDeeperThan (limit: int) (root: Value) : bool =
    let pending = System.Collections.Generic.Stack<struct (Value * int)>()
    pending.Push(struct (root, 1))
    let mutable deeper = false

    while not deeper && pending.Count > 0 do
        let struct (v, depth) = pending.Pop()

        if depth > limit then
            deeper <- true
        else
            match v with
            | VUnion("DMap", Some(VSeq pairs)) ->
                for p in pairs do
                    match p with
                    | VTuple [ _; pv ] -> pending.Push(struct (pv, depth + 1))
                    | _ -> ()
            | VUnion("DSeq", Some(VSeq items)) ->
                for i in items do
                    pending.Push(struct (i, depth + 1))
            | VUnion(("|ydrop" | "|ydropitem"), Some inner) -> pending.Push(struct (inner, depth))
            | _ -> ()

    deeper

// the merge laws [D:yaml-nodes]: maps upsert recursively; seqs
// append-if-absent (under `by=`, a seq-of-mappings upserts/removes by
// the key); scalars replace; tombstones remove. Orderless, idempotent.
let rec private yamlMerge (by: string) (patch: Value) (target: Value) : Value =
    // a structured patch landing where the target has nothing merges onto
    // the empty shape, so its own items meet the merge laws too (two patch
    // items sharing a `by=` key fold into one, as a second application
    // would fold them)
    let fresh (p: Value) : Value option =
        match p with
        | VUnion("DMap", Some _) -> Some(yamlMerge by p (VUnion("DMap", Some(VSeq []))))
        | VUnion("DSeq", Some _) -> Some(yamlMerge by p (VUnion("DSeq", Some(VSeq []))))
        | p -> stripDrops p

    match patch, target with
    | VUnion("DMap", Some(VSeq ppairs)), VUnion("DMap", Some(VSeq tpairs)) ->
        // the target's pairs in their places, found by key: a key is looked
        // up, never searched for [D:data-walk-bounded]
        let slots = ResizeArray<(string * Value) voption>()
        let places = System.Collections.Generic.Dictionary<string, ResizeArray<int>>()

        let put (k: string) (v: Value) =
            match places.TryGetValue k with
            | true, at -> at.Add slots.Count
            | _ -> places[k] <- ResizeArray [ slots.Count ]

            slots.Add(ValueSome(k, v))

        for k, v in ymapPairs tpairs do
            put k v

        for k, pv in ymapPairs ppairs do
            match pv, places.TryGetValue k with
            | VUnion("|ydrop", _), (true, at) ->
                for i in at do
                    slots[i] <- ValueNone

                places.Remove k |> ignore
            | VUnion("|ydrop", _), _ -> ()
            | _, (true, at) ->
                for i in at do
                    match slots[i] with
                    | ValueSome(ek, ev) -> slots[i] <- ValueSome(ek, yamlMerge by pv ev)
                    | ValueNone -> ()
            | _ ->
                match fresh pv with
                | Some sv -> put k sv
                | None -> ()

        let merged =
            slots
            |> Seq.choose (fun slot ->
                match slot with
                | ValueSome(k, v) -> Some(VTuple [ VStr k; v ])
                | ValueNone -> None)
            |> List.ofSeq

        // the merged node stands where its target stood [D:yaml-layout]
        VUnion("DMap", Some(VSeq(List.toSeq merged))) |> yamlKeepLayout target
    | VUnion("DSeq", Some(VSeq pitems)), VUnion("DSeq", Some(VSeq titems)) ->
        // the target's items in their places, found two ways: by the shape
        // of their merge key and by their own. A shape only names the
        // candidates; `yamlEq` judges each, as it judged every item before
        // [D:data-walk-bounded]
        let slots = ResizeArray<Value voption>()
        let byKey = System.Collections.Generic.Dictionary<string, ResizeArray<int>>()
        let byShape = System.Collections.Generic.Dictionary<string, ResizeArray<int>>()

        let note (index: System.Collections.Generic.Dictionary<string, ResizeArray<int>>) (shape: string) (i: int) =
            match index.TryGetValue shape with
            | true, at -> at.Add i
            | _ -> index[shape] <- ResizeArray [ i ]

        // an item at its place, under both shapes (a place holds the shapes
        // of what stood there before too: `yamlEq` passes over those)
        let learn (i: int) (t: Value) =
            if by <> "" then
                keyValOf by t |> Option.iter (fun k -> note byKey (yamlShapeOf k) i)

            note byShape (yamlShapeOf t) i

        let put (t: Value) =
            slots.Add(ValueSome t)
            learn (slots.Count - 1) t

        for t in titems do
            put t

        let live
            (index: System.Collections.Generic.Dictionary<string, ResizeArray<int>>)
            (shape: string)
            : (int * Value) seq =
            match index.TryGetValue shape with
            | true, at ->
                at
                |> Seq.choose (fun i ->
                    match slots[i] with
                    | ValueSome t -> Some(i, t)
                    | ValueNone -> None)
            | _ -> Seq.empty

        for pi in pitems do
            match pi with
            | VUnion("|ydropitem", Some content) ->
                // remove by the merge key when both sides carry
                // it, else by structural equality
                let contentKey = if by = "" then None else keyValOf by content
                let stripped = stripDrops content

                let matches (t: Value) =
                    match contentKey, keyValOf by t with
                    | Some pk, Some tk -> yamlEq pk tk
                    | _ -> stripped |> Option.exists (fun sc -> yamlEq sc t)

                // every match goes: a patch applied twice is applied once
                let candidates =
                    Seq.append
                        (match contentKey with
                         | Some pk -> live byKey (yamlShapeOf pk)
                         | None -> Seq.empty)
                        (match stripped with
                         | Some sc -> live byShape (yamlShapeOf sc)
                         | None -> Seq.empty)
                    |> List.ofSeq

                for i, t in candidates do
                    if matches t then
                        slots[i] <- ValueNone
            | _ ->
                // a tombstoned key is no key: the item merges structurally
                let keyed =
                    match (if by = "" then None else keyValOf by pi) with
                    | Some(VUnion("|ydrop", _)) -> None
                    | k -> k

                match keyed with
                | Some pkv ->
                    let hit =
                        live byKey (yamlShapeOf pkv)
                        |> Seq.tryFind (fun (_, t) -> keyValOf by t |> Option.exists (yamlEq pkv))

                    match hit with
                    | Some(i, t) ->
                        let merged = yamlMerge by pi t
                        slots[i] <- ValueSome merged
                        learn i merged
                    | None ->
                        match fresh pi with
                        | Some sv -> put sv
                        | None -> ()
                | None ->
                    match fresh pi with
                    | Some sv ->
                        if not (live byShape (yamlShapeOf sv) |> Seq.exists (fun (_, t) -> yamlEq sv t)) then
                            put sv
                    | None -> ()

        let merged = slots |> Seq.choose ValueOption.toOption |> List.ofSeq

        VUnion("DSeq", Some(VSeq(List.toSeq merged))) |> yamlKeepLayout target
    // a structured patch over a different target shape replaces it
    // fresh (the source-shape-wins law); scalars replace outright
    | p, _ -> fresh p |> Option.defaultValue (VUnion("DNull", None))

let private yamlParseImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq lines ->
            let numbered =
                lines
                |> Seq.map (fun l ->
                    match l with
                    | VStr s -> s
                    | v -> unreachable $"the checker rejects 'Yaml.parse' on non-string elements: {formatValue v}")
                |> Yaml.numberLines

            match Yaml.parseDocsWritten numbered with
            | Error msg -> failwith $"Yaml.parse: {msg}"
            | Ok([], _) -> failwith "Yaml.parse: empty input — expected one YAML document"
            | Ok([ doc ], written) -> yamlNodeValue (Some written) doc
            | Ok(docs, _) ->
                failwith
                    $"Yaml.parse: reads one document; this input has {List.length docs} documents — split on '---' and parse each"
        | v -> unreachable $"the checker rejects 'Yaml.parse' on {formatValue v}")

let private yamlMergeImpl: Value =
    VBuiltin(fun patch ->
        VBuiltin(fun doc ->
            match patch with
            | VUnion("|ypatch", Some(VTuple [ VStr by; tree ])) ->
                // the merge walks both trees by recursion: deeper than a
                // YAML document can be read is refused before the stack
                // is [D:data-walk-bounded]
                for what, node in [ "patch", tree; "document", doc ] do
                    if yamlDeeperThan yamlMergeDepth node then
                        failwith
                            $"Yaml.merge: the {what} nests deeper than {yamlMergeDepth} levels — no YAML document is read that deep, so a value built to it has no file to merge into"

                yamlMerge by tree doc
            | v -> unreachable $"the checker admits only a yaml patch district here: {formatValue v}"))

// #infer's composable core as a builtin [D:repl-infer]: a sample's
// lines -> the declaration text (one string, newline-separated), so
// `sample |> Json.inferShape |> print` scaffolds a type outside the
// REPL. The REPL directive is a thin wrapper that also injects. The
// default top name is `Root` — the directive supplies the real `as`
// name. Raises on a parse failure (the builtin-raise law).
let private inferShapeImpl (fmt: Infer.Format) : Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items ->
            let lines = items |> Seq.map asString
            // the builtin's baseline taken set [D:repl-infer]: no session
            // env here, so builtin + prelude nominals (registered by
            // prelude-close, populated by call time) + the primitives
            let taken = Infer.takenTypeNames Check.builtinTypeNames.Keys
            VStr(Infer.inferShapeText Parser.keywords taken fmt "Root" lines)
        | v -> unreachable $"the checker rejects 'inferShape' on {formatValue v}")

// text as an unquoted scalar reads it [D:yaml-plain]: the node a framing
// function makes from a string it has not typed; empty text is an empty
// string, there being no document to be absent from
let private yamlPlainImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VStr "" -> VUnion("DStr", Some(VStr ""))
        | VStr s -> yamlScalarValue s false
        | v -> unreachable $"the checker rejects 'Yaml.plain' on {formatValue v}")

let private yamlModuleMembers: (string * Ty * Value) list = [
    "parse", TFun(TSeq TStr, TNamed("DNode", [])), yamlParseImpl
    "plain", TFun(TStr, TNamed("DNode", [])), yamlPlainImpl
    "merge", TFun(TNamed("YamlPatch", []), TFun(TNamed("DNode", []), TNamed("DNode", []))), yamlMergeImpl
    "inferShape", TFun(TSeq TStr, TStr), inferShapeImpl Infer.Yaml
]

let private jsonModuleMembers: (string * Ty * Value) list = [
    "inferShape", TFun(TSeq TStr, TStr), inferShapeImpl Infer.Json
]

let private tableModuleMembers: (string * Ty * Value) list = [
    "inferShape", TFun(TSeq TStr, TStr), inferShapeImpl Infer.Table
    // the display renderer the REPL echo already uses [D:tty-color],
    // exposed to scripts: a seq of same-shaped records -> aligned column
    // lines to `print`. This is DISPLAY, distinct from the refused wire
    // `to table` (a table is not a round-trip format). Width tracks the
    // terminal when colour is on, unclamped when piped; no tint (the
    // caller colours). A non-record seq fails with the repair.
    "render",
    TFun(TSeq tA, listTy TStr),
    lists 1
    <| VBuiltin(fun v ->
        match v with
        | VSeq items ->
            // force once — a display consumes every row anyway, and this
            // avoids the re-enumeration echoTable + an emptiness peek
            // would otherwise cost a command-backed seq
            let rows = List.ofSeq items

            if List.isEmpty rows then
                VSeq [] // no rows, no shape to infer — print nothing
            else
                let width =
                    if Types.Color.onStdout.Value then
                        try
                            Some(max 20 System.Console.WindowWidth)
                        with _ ->
                            None
                    else
                        None

                match Eval.echoTable None width (VSeq(rows :> seq<Value>)) with
                | Some(lines, _) -> VSeq(lines |> List.map VStr :> seq<Value>)
                | None ->
                    failwith
                        "Table.render needs a seq of same-shaped records, or of tuples, with scalar fields; for other sequences use Seq.map show"
        | _ -> unreachable $"the checker rejects 'Table.render' on {formatValue v}")
]

// text to int reads as every other type's text does [D:surface-0-1]
let private intMembers: (string * Ty * Value) list = [
    "parse", TFun(TStr, TInt), toIntImpl
    "tryParse", TFun(TStr, TNamed("Option", [ TInt ])), tryToIntImpl
]

let private moduleTable: (string * (string * Ty * Value) list) list = [
    "Seq", seqMembers
    "Str", strMembers
    // the interactive read [D:prompt]: message to stderr (a piped
    // stdout stays data), one line from stdin; EOF refuses — no
    // phantom input. The one static Self member — the script FACTS
    // inject per-run in Script [D:self-module], overriding this
    // module entry with the full set (prompt included)
    "Self",
    [
        "prompt",
        TFun(TStr, TStr),
        VBuiltin(fun v ->
            match v with
            | VStr msg ->
                // [D:tty-sink-sanitize]
                eprintf "%s " (sanitizeIfTty System.Console.IsErrorRedirected msg)
                System.Console.Error.Flush()

                // weir's one stdin reader [D:stdin-reader]
                match Session.Stdin.readPromptLine () with
                | null ->
                    failwith
                        "Self.prompt: stdin is closed (EOF) — no line to read; pipe an answer in, or run at a terminal"
                // a terminal's arrows are ignored [D:prompt-tty-keys]
                | line when not System.Console.IsInputRedirected -> VStr(Session.Stdin.dropKeySequences line)
                | line -> VStr line
            | v -> unreachable $"the checker rejects 'Self.prompt' on {formatValue v}")
    ]
    "Frontier", frontierMembers
    "Graph", graphMembers
    "Tree", treeMembers
    "Yaml", yamlModuleMembers
    "Json", jsonModuleMembers
    "Table", tableModuleMembers
    "Map", mapMembers
    "Instant", instantMembers
    "Uuid", uuidMembers
    "Proc", procMembers
    "Server", serverMembers
    "Reply", replyMembers
    "Net", netMembers
    "Path", pathMembers
    "Option", optionMembers
    "Result", resultMembers
    "File", fileMembers @ fsMoreFileMembers
    "Dir", dirMembers
    "Args", argsMembers
    "Env", envMembers
    "Log", logMembers
    "Debug", debugMembers
    "Duration", durationMembers
    "Size", sizeMembers
    "Bytes", bytesMembers
    "Secret", secretMembers
    "Color", colorMembers
    "Term", termMembers
    // the bounded-loop option templates [D:retry-poll]: the resting
    // values the key=value head desugars over
    "Retry",
    [
        "defaults",
        TNamed("Retry", []),
        VRecord("Retry", [ "attempts", VInt 5L; "interval", VDur 1000L; "timeout", VUnion("None", None) ])
    ]
    "Poll",
    [
        "defaults", TNamed("Poll", []), VRecord("Poll", [ "timeout", VDur 60000L; "interval", VDur 1000L ])
    ]
    "Http", httpMembers
    // plan/apply [D:plan-apply]: the Plan value's members —
    // ops/preview/apply/isEmpty (the `plan` scope itself is a keyword
    // head, not a member)
    "Plan", planMembers
    "Diff", diffMembers
    "Float", floatMembers
    "Int", intMembers
]

// ---- builtin docs [D:builtin-docs] (PLAN-doc-comments half 2) --------
// Out-of-band, exactly as half 1: Value/Eval/Check never see a doc.
// The Example is executable data (run by the doc-example test), not
// prose parsed from a literal — so a builtin hover is the only doc
// that cannot rot. Rendered type-first by the LSP (half 1's declHover
// layout), so the Summary never restates the signature; the Pointer
// names the law or boundary a member obeys (quoted from
// SEMANTICS/DECISIONS, not memory).
type BuiltinDoc = {
    Summary: string
    Example: string option
    Pointer: string option
    // parameter names for the annotated hover signature
    // [D:annotated-signature] — a separate field, never parsed out of
    // the prose (that is D1's F#-literal trap). Empty -> arrow fallback.
    // Half 2's writing pass names every parameter; this is a sample.
    Params: string list
}

let private bd (summary: string) (example: string option) (pointer: string option) : BuiltinDoc = {
    Summary = summary
    Example = example
    Pointer = pointer
    Params = []
}

/// a keyword that lives inside a form answers as the form's head
let keywordHeads: Map<string, string> =
    Map [
        "elif", "if"
        "else", "if"
        "then", "if"
        "with", "match"
        "when", "match"
        "do", "for"
        "in", "for"
        "of", "type"
        "false", "true"
    ]

/// a word for what weir writes as a symbol answers as the symbol
let symbolWords: Map<string, string> = Map [ "heredoc", "<<<" ]

/// the name a doc lookup is answered under [D:weir-doc-file]
let docHead (word: string) : string =
    Map.tryFind word keywordHeads
    |> Option.orElse (Map.tryFind word symbolWords)
    |> Option.defaultValue word

/// the keywords documented as forms: a name spelled like one (`from`,
/// `to`, a `true` literal) is not the form, so hover does not answer
/// with it
let keywordForms: Set<string> =
    set [
        "let"
        "fun"
        "function"
        "if"
        "match"
        "for"
        "pfor"
        "type"
        "module"
        "import"
        "plan"
        "readonly"
        "always"
        "until"
        "from"
        "to"
        "true"
        "rec"
        "mutable"
        "while"
        "return"
    ]

/// name a member's parameters for the annotated signature (a `{ bd … with
/// Params = … }` shorthand for the sample; the full pass is half 2)
let private named (ps: string list) (d: BuiltinDoc) : BuiltinDoc = { d with Params = ps }

/// keyed as the name appears at a use site: `Seq.map`, a bare `print`,
/// `Env.load`. Filled set by set; coverage is reported as a fraction.
// a member that keeps the kind says so [D:list-type]: its signature
// reads `seq<'a> -> seq<'b>` whichever it is given, so the docs carry
// the rule — derived from the member's type, never written per member
let private keepsKindNote =
    "Keeps the kind: over a list it runs at once and gives a list; over a seq it stays lazy."

let private keepsKindNotes (docs: Map<string, BuiltinDoc>) : Map<string, BuiltinDoc> =
    let rec result (t: Ty) =
        match t with
        | TFun(_, b) -> result b
        | t -> t

    let keepers =
        moduleTable
        |> List.collect (fun (m, members) ->
            members
            |> List.choose (fun (n, ty, _) ->
                match result ty with
                | TSeqK(_, TVar "k!") -> Some $"{m}.{n}"
                | _ -> None))
        |> Set.ofList

    docs
    |> Map.map (fun name d ->
        if keepers.Contains name then
            {
                d with
                    Pointer =
                        Some(
                            match d.Pointer with
                            | Some p -> $"{p} {keepsKindNote}"
                            | None -> keepsKindNote
                        )
            }
        else
            d)

let builtinDocs: Lazy<Map<string, BuiltinDoc>> =
    lazy
        (Map [
            // ---- the form heads [D:scoped-procs]: #help retry/poll/within
            // answer like any member — the docs live here, one source
            "try",
            bd
                "Turn a failure into a value: `<expr> |> try` gives Some value, or None if evaluating the expression raised (a failed command, a parse error, a fail, a missing file). `<expr> |> try result` gives Ok value or Error message instead, and `<expr> |> try located` gives Ok value or Error with a `Raised` record: the message, where it was raised (`at`: file, line, col) and the calls that led there (`callers`). Everything to the left of `|> try` is captured, and its value is fully evaluated inside, so a lazy sequence cannot fail later. `exit` still exits, and effects that happened before the failure are not undone."
                (Some "File.read \"Cargo.toml\" |> from toml {| package: {| version: string |} |} |> try")
                (Some "Commands have their own form: `<command> | complete` gives the exit code and output as a record.")
            "retry",
            bd
                "Re-run an indented body until it succeeds: `retry attempts=5 interval=30s` followed by the body. If the body returns a bool, true means success. If it returns another value, add `until r` and a predicate block; retry then returns the value that passed. Running out of attempts raises. An error raised inside the body is not retried, it propagates; to retry a failing command, turn its result into data with `| succeeds` or `| complete`."
                (Some "retry attempts=2 interval=1ms true")
                (Some
                    "The options are a record, so you can also write `retry { Retry.defaults with attempts = 3 }`. `timeout=2m` sets the optional ceiling on the whole retry: in key=value options a plain value for an optional key means Some.")
            "poll",
            bd
                "Like retry, but bounded by time instead of attempts: `poll timeout=5m interval=10s` followed by a body that checks readiness. With `watch=<proc>`, poll fails immediately if that scoped process dies (the error includes its last output), and a timeout error reports the process's state."
                (Some "poll timeout=1s interval=1ms true")
                (Some
                    "To wait for a server to come up, start it with `within proc srv = …`, then `poll timeout=10s watch=srv` with `Net.portOpen \"127.0.0.1\" <port>` as the body.")
            "repeat",
            bd
                "Run an indented block until the program is asked to stop: `repeat interval=1s` followed by the block, which runs, then the interval passes, then it runs again. The first stop signal (`SIGINT`, `SIGTERM`, `SIGHUP`; Ctrl+C on Windows) lets the iteration in hand finish and returns, so the code after the loop runs and the program exits 0; a second signal tears down as usual. A bool block ends the loop when true; `until r` binds a value block's result and returns it once the predicate holds; `timeout=5m` raises when it passes, as poll's does. Waits inside the block are not ended by the request — only the interval is."
                (Some "repeat interval=1ms true")
                (Some
                    "A server or sidecar held until the operator stops it is a `within` scope with `until stopped` after its block instead.")
            "within",
            bd
                ("Open a resource for an indented block. It is released however the block exits, normally or by an error. The kinds: "
                 + (Ast.withinKinds
                    |> List.filter (fun k -> not k.Standalone)
                    |> List.map (fun k -> $"`{k.Name}` — {k.Doc}")
                    |> String.concat "; ")
                 + ". After the block, `until stopped` holds the scope until the first stop signal (`SIGINT`, `SIGTERM`, `SIGHUP`), then it closes by its normal path and the program exits 0; an `always` cleanup comes after it.")
                (Some "within tmp d\n    print d")
                (Some
                    "Each kind's head: `within tmp d` binds the directory's path as `d`; `within cd \"path\"` takes the directory; `within env A=1 B=$x` takes words, or `within env e` a `seq<EnvVar>`; `within lock \"path\" timeout=10s` takes the lock file. `within proc srv = <command>` binds a Proc handle; the process and its children are killed and reaped when the block exits. `within serve srv port=8080 handler=route` binds a Server handle; its options are `Server.defaults`' fields, and with no block, `until stopped` goes directly under the head.")
            // the purity assertion's two spellings [D:pure-stage1] — its
            // own head, never `within pure`
            "pure",
            bd
                "Assert that an indented block has no side effects: no filesystem, commands, network, environment, console or clock. If the block can reach one, `weir check` reports an error naming it. This is opt-in; code outside a pure block is not restricted."
                (Some "pure 1 + 1")
                (Some
                    "To mark a whole function, use `let pure`. Calls the checker cannot see into (a function parameter, a member of an import) count as impure, so the check may reject code that is actually pure, but it never accepts code that is not.")
            "let pure",
            bd
                "Mark a binding as pure: `let pure f x = …` asserts that its whole body has no side effects, and `weir check` reports an error if it does. It works the same as wrapping the body in a `pure` block; hover shows the binding with a (pure) badge."
                (Some "let pure double n = n * 2")
                (Some "See `#help pure` for the block form and the list of effects.")
            // ---- the keywords: a word that starts a form answers like a
            // member; the words inside a form answer as its head
            // (keywordHeads). A declaration has no example: an example is
            // run as a statement
            "let",
            bd
                "Bind a name: `let x = 1` a value, `let f a b = a + b` a function, `let (a, b) = pair` and `let { name = n } = r` by pattern. A binding does not change; a later `let` of the same name is a new binding that hides the old one. The body may be an indented block, whose last expression is the value. The name may carry its type: `let n: int = …`, `let p: Port = …`."
                (Some "let double n = n * 2\ndouble 21")
                (Some
                    "There is no `let rec` and no `let mutable`: iterate with `Seq.fold`, a `for`, or the `Tree` and `Graph` walks.")
            "fun",
            bd
                "A function written in place: `fun x -> x + 1`, `fun a b -> a + b`, `fun (k, v) -> k`. Used where a function is an argument."
                (Some "[1; 2; 3] |> Seq.map (fun n -> n * 2)")
                (Some "`function` is the form that matches on its one argument.")
            "function",
            bd
                "A function that matches on its one argument: `function | pat -> e | …` is `fun x -> match x with …`. The first `|` is optional and guards work."
                (Some "[Some 1; None; Some 3] |> Seq.choose (function | Some n -> Some (n * 2) | None -> None)")
                None
            "if",
            bd
                "Choose by a bool: `if c then a else b` is an expression, and both branches have one type. `elif` chains further conditions. The `else` may be left out only when the `then` branch is unit."
                (Some "if 1 + 1 == 2 then \"eq\" else \"ne\"")
                (Some "Equality is `==` and `<>`; negation is the word `not`.")
            "match",
            bd
                "Choose by shape: `match x with` and one `| pattern -> result` arm per case. Patterns take apart union cases, tuples, records, lists (`[]`, `x :: rest`) and literals; `_` matches anything; `when` adds a condition to an arm. The checker reports a case no arm covers."
                (Some "match Some 3 with\n| Some n when n > 2 -> \"big\"\n| Some _ -> \"small\"\n| None -> \"none\"")
                (Some "For an Option alone, `Option.defaultValue` and `Option.map` are often shorter.")
            "for",
            bd
                "Run a body once per element, for its effects: `for x in xs do body`, with the body on the line or indented below. It is `Seq.iter` as a statement, so the body is unit. The binder may be a pattern: `for (k, v) in pairs do …`. In a list, `[for x in xs -> e]` builds one element per item."
                (Some "for n in [1; 2; 3] do print (show n)")
                (Some
                    "To transform or filter use `Seq.map` and `Seq.where`; a running total is `Seq.fold`. There is no `while`: `retry`, `poll` and `repeat` are the loops that wait.")
            "pfor",
            bd
                "The parallel `for`: `pfor x in xs do body` runs the bodies at once and returns when all are done, as `Seq.piter` does. Their output interleaves and they finish in any order. Effects only; it is refused inside a `plan`."
                (Some "pfor n in [1; 2; 3] do Duration.sleep 1ms")
                (Some "For results in order use `Seq.pmap`; `Seq.piterWith n` caps how many run at once.")
            "type",
            bd
                "Declare a type. A record: `type Port = { name: string; port: int }`. A union: `type Shape = | Circle of float | Square`. There is no alias form: a name for `seq<Port>` is not a type, so write `seq<Port>` where it is meant. A single case with an indented `validate v = if … then fail \"…\"` block is a validated type, built only through its `create`; the block returns unit and refuses by raising. In a module, `pub type` exports it."
                None
                (Some
                    "Field attributes such as `[<Wire \"type\">]` and `[<Default v>]` go before the field. `#help from json` shows how a type reads data.")
            "module",
            bd
                "A file whose first line is `module` or `module Name` is a module: it holds only `type` and `let` declarations, is imported, and is never run. `pub let` exports a member, and it annotates every parameter and its result with a type: `pub let helper (n: int) : int = …`; a member without `pub` is private. `pub type` exports a type."
                None
                (Some "A file named `*.test.weir` sees the private members of a module it imports by path.")
            "import",
            bd
                "Bring a module into scope: `import \"./lib/x.weir\"` or `import \"./lib/x.weir\" as X`. The path is a literal, relative to the importing file. Members are always reached qualified, `X.helper`; the alias defaults to the module's declared name. `import \"weir:<name>\" as M` imports a module vendored with `weir module add`."
                None
                None
            "plan",
            bd
                "Run an indented block as a dry run. Its reads happen; its file, directory and mutating-request changes are captured in order instead of performed, and the block's value is a `Plan`. `Plan.preview` renders it, `Plan.apply` performs it, and two plans compare with `==`."
                (Some "let p =\n    plan\n        File.write \"out.txt\" [\"x\"]\nPlan.isEmpty p")
                (Some
                    "A command, `cd`, `exit`, an append (`File.append`, `File.appendText`), `File.writeBytes`, `Path.newTempDir`, `within serve`, `within lock`, `repeat`, `until stopped`, `Plan.apply` and parallel work are refused inside a plan: they cannot be captured. Everything else in the block runs at once as it is written: a `print` prints and a read reads while the plan is being built. `within tmp` and `within cd` run there. `Plan.apply` is not transactional; it stops at the first change that fails.")
            "readonly",
            bd
                "Assert that an indented block changes nothing outside the program: no file writes, commands, `cd`, console output, mutating requests or `within` resources. Reads are allowed: files, the environment, the clock, query requests. `weir check` reports a reachable change as an error naming it."
                (Some "readonly\n    Env.tryGet \"HOME\" |> Option.defaultValue \"/\"")
                (Some
                    "`pure` is the stricter block, which allows no reads either. A request whose method the checker cannot determine counts as a change.")
            "always",
            bd
                "A cleanup block after a `within`: `always` at the `within`'s column, then an indented block that runs however the scope ends, whether normally, by an error, by `exit` or by a signal. A bare `within` with no kind exists to carry one."
                (Some "within\n    print \"work\"\nalways\n    print \"cleanup\"")
                (Some
                    "`exit` inside `always` is refused. If the body failed and the cleanup fails too, the body's error is the one reported.")
            "until",
            bd
                "Two uses. After the body of `retry` or `poll`, `until r` and an indented predicate decide whether the body's value `r` is the one to keep. After a `within`'s block, `until stopped` holds the scope open until the first stop signal, then closes it normally and exits 0."
                (Some "retry attempts=3 interval=1ms\n    2\nuntil r\n    r > 1")
                (Some "See `#help retry`, `#help poll` and `#help within`.")
            "from",
            bd
                "Read lines of text into typed data: `<lines> |> from <format> <Type>`, where the lines are a file's, a command's or a response body's. The formats: `csv`, `json`, `jsonl`, `node`, `table`, `toml`, `xml`, `yaml`. Each has its own entry, `#help from json` and so on. `from` is a keyword only in that position."
                (Some "[\"{\\\"n\\\": 1}\"] |> from json {| n: int |}")
                (Some "A value that does not fit the type is an error naming the field path.")
            "to",
            bd
                "Write data as text: `<value> |> to <format>`. The formats: `csv`, `json`, `jsonl`, `yaml`. Each has its own entry, `#help to json` and so on. `to` is a keyword only in that position."
                (Some "{| n = 1 |} |> to json")
                None
            "true",
            bd
                "The bool values are `true` and `false`. `not` negates; `&&` and `||` combine."
                (Some "not (true && false)")
                None
            "rec",
            bd
                "Reserved, and not used: weir has no recursive bindings. Fold over data with `Seq.fold`; walk a tree or a graph with `Tree.fold`, `Tree.walk` and the `Graph` module."
                None
                None
            "mutable",
            bd
                "Reserved, and not used: a binding does not change. Bind a new name, or carry state through `Seq.fold` and `Seq.scan`."
                None
                None
            "while",
            bd
                "Reserved for a helpful error: weir has no `while`. `for` runs over a sequence, `retry` repeats by attempts, `poll` by time, and `repeat` runs until its block returns true, its `until` holds or the program is stopped. There is no `break`: a loop that ends early runs over `Seq.takeWhile`."
                None
                None
            "return",
            bd
                "Reserved for a helpful error: weir has no `return`. A block's value is its last expression; `exit n` ends the program and `fail \"…\"` raises."
                None
                None
            // ---- Instant: the UTC point [D:instant] ----
            "Instant.now",
            bd "The current instant (UTC)." (Some "Instant.now () > Instant.parse \"2020-01-01\"") None
            |> named [ "unit" ]
            "Instant.parse",
            bd
                "Parse an ISO 8601 timestamp with Z or a numeric offset, converted to UTC. A bare date means midnight UTC. An Instant holds whole milliseconds: fraction digits past the third are dropped, not rounded (.123999Z is .123Z). Raises on anything else; use tryParse to get an Option instead."
                (Some "Instant.parse \"2026-08-14T12:00:00Z\"")
                None
            |> named [ "text" ]
            "Instant.tryParse",
            bd "Some instant, or None when the text is not ISO 8601." (Some "Instant.tryParse \"not-a-time\"") None
            |> named [ "text" ]
            "Instant.parseWith",
            bd
                "Parse a timestamp using a format string: %Y %m %d %e (1-2 digit day) %b (Jan..Dec) %H %M %S %f %z, with %% for a literal %; any other text must match exactly. Only the start of the text has to match, so trailing text such as the rest of a log line is ignored. Without %z the time is UTC. Raises on a mismatch, naming the position."
                (Some "Instant.parseWith \"%Y/%m/%d %H:%M:%S\" \"2026/08/14 09:15:00 GET /health\"")
                None
            |> named [ "format"; "text" ]
            "Instant.tryParseWith",
            bd
                "Some instant, or None when the text does not match. An unknown directive in the format still raises, because that is a bug in the format, not in the data."
                (Some "Instant.tryParseWith \"%Y-%m-%d\" \"no timestamp here\"")
                None
            |> named [ "format"; "text" ]
            "Instant.toEpochMillis",
            bd
                "Milliseconds since the Unix epoch, as an int. Useful for JSON fields and other tools (like `date +%s%3N`)."
                (Some "Instant.parse \"1970-01-01T00:00:01Z\" |> Instant.toEpochMillis")
                None
            |> named [ "t" ]
            "Instant.ofEpochMillis",
            bd
                "The instant for a number of milliseconds since the Unix epoch."
                (Some "Instant.ofEpochMillis 0 |> show")
                None
            |> named [ "ms" ]
            // ---- Uuid: 128-bit identifiers [D:uuid] ----
            "Uuid.v4",
            bd
                "A random uuid (version 4), from the system's cryptographic generator."
                (Some "Uuid.v4 () |> Uuid.version")
                None
            |> named [ "unit" ]
            "Uuid.v7",
            bd
                "A time-ordered uuid (version 7): epoch milliseconds, then a counter and random bits. Values are strictly increasing within this process, so they sort by creation time both as uuids and as text."
                (Some "Uuid.v7 () |> Uuid.instant")
                None
            |> named [ "unit" ]
            "Uuid.v7At",
            bd
                "A version 7 uuid for the given instant, truncated to milliseconds. Use it for records that carry their own timestamp. If the instant is between the last generated uuid and now, it sorts correctly with v7 uuids; an earlier or future instant gets random bits and no ordering guarantee. Raises for instants before the Unix epoch."
                (Some "Uuid.v7At (Instant.parse \"2022-02-22T19:22:22Z\") |> Uuid.instant")
                None
            |> named [ "t" ]
            "Uuid.v5",
            bd
                "The name-based uuid (version 5): SHA-1 over the namespace's bytes and the name's UTF-8 bytes. The same name in the same namespace always gives the same uuid."
                (Some "Uuid.v5 Uuid.ns.dns \"www.example.com\"")
                None
            |> named [ "ns"; "name" ]
            "Uuid.ns",
            bd
                "The RFC 9562 namespaces for v5: `dns`, `url`, `oid`, `x500`. Any uuid works as a namespace of your own."
                (Some "Uuid.ns.url")
                None
            "Uuid.parse",
            bd
                "Parse a uuid: 8-4-4-4-12 hex digits or 32 digits without dashes, in any case, with an optional urn:uuid: prefix. Every version and variant is accepted. Raises on anything else; use tryParse to get an Option instead."
                (Some "Uuid.parse \"urn:uuid:F81D4FAE-7DEC-11D0-A765-00A0C91E6BF6\"")
                None
            |> named [ "text" ]
            "Uuid.tryParse",
            bd
                "Some uuid, or None when the text is not one (including braces and other platform-specific forms)."
                (Some "Uuid.tryParse \"{f81d4fae-7dec-11d0-a765-00a0c91e6bf6}\"")
                None
            |> named [ "text" ]
            "Uuid.version",
            bd
                "The version field: 4, 5, 7 and so on (0 for nil, 15 for max). Meaningful for the RFC 9562 variant."
                (Some "Uuid.parse \"017f22e2-79b0-7cc3-98c4-dc0c0c07398f\" |> Uuid.version")
                None
            |> named [ "id" ]
            "Uuid.instant",
            bd
                "Some creation instant for a version 7 uuid (millisecond precision); None for every other version."
                (Some "Uuid.parse \"017f22e2-79b0-7cc3-98c4-dc0c0c07398f\" |> Uuid.instant")
                None
            |> named [ "id" ]
            "Uuid.nil", bd "The all-zero uuid, used to mean \"no uuid\"." (Some "show Uuid.nil") None
            "Uuid.max", bd "The all-ones uuid. It sorts after every other uuid." (Some "show Uuid.max") None
            "Uuid.toBytes",
            bd
                "The 16 bytes in big-endian (network) order, the same order as the text form."
                (Some "Uuid.nil |> Uuid.toBytes |> Bytes.toBase64")
                None
            |> named [ "id" ]
            "Uuid.fromBytes",
            bd
                "The uuid of 16 big-endian bytes. Raises on any other length."
                (Some "Uuid.nil |> Uuid.toBytes |> Uuid.fromBytes")
                None
            |> named [ "b" ]
            // ---- Map: any equatable key [D:map-keys] ----
            "Map.ofPairs",
            bd
                "Build a map from (key, value) pairs. A key is any type `==` compares: a scalar (a float too), or a list, tuple, record or union of such — not a seq that may be lazy, a function or a Map. If a key repeats, the last value wins, as when reading JSON."
                (Some "Map.ofPairs [(\"a\", 1); (\"b\", 2)]")
                None
            |> named [ "pairs" ]
            "Map.pairs",
            bd
                "The entries as (key, value) pairs, key-sorted."
                (Some "Map.ofPairs [(\"b\", 2); (\"a\", 1)] |> Map.pairs")
                None
            |> named [ "m" ]
            "Map.keys",
            bd "The keys, sorted." (Some "Map.ofPairs [(\"b\", 2); (\"a\", 1)] |> Map.keys") None
            |> named [ "m" ]
            "Map.values",
            bd "The values, in key-sorted order." (Some "Map.ofPairs [(\"b\", 2); (\"a\", 1)] |> Map.values") None
            |> named [ "m" ]
            "Map.get",
            bd
                "The value for a key. Raises, naming the key (as show renders it), when it is missing; use tryGet to get an Option instead."
                (Some "Map.ofPairs [(\"aaa\", 1)] |> Map.get \"aaa\"")
                None
            |> named [ "key"; "m" ]
            "Map.tryGet",
            bd
                "Some value when the key is present, None when not."
                (Some "Map.ofPairs [(\"aaa\", 1)] |> Map.tryGet \"zzz\"")
                None
            |> named [ "key"; "m" ]
            "Map.has",
            bd "True when a key is present." (Some "Map.ofPairs [(\"aaa\", 1)] |> Map.has \"aaa\"") None
            |> named [ "key"; "m" ]
            "Map.length",
            bd "The number of entries." (Some "Map.ofPairs [(\"aaa\", 1)] |> Map.length") None
            |> named [ "m" ]
            "Map.add",
            bd
                "A new map with the entry added, replacing any existing value for the key; the original is unchanged."
                (Some "Map.ofPairs [(\"a\", 1)] |> Map.add \"k\" 5")
                None
            |> named [ "key"; "value"; "m" ]
            "Map.remove",
            bd
                "A new map without the key (a missing key is not an error); the original is unchanged."
                (Some "Map.ofPairs [(\"a\", 1); (\"k\", 2)] |> Map.remove \"k\"")
                None
            |> named [ "key"; "m" ]
            // ---- Proc: the scoped-process handle [D:scoped-procs] ----
            "Proc.pid",
            bd "The child's OS process id." None (Some "within proc p = <command> binds the handle; see #help within")
            |> named [ "p" ]
            "Proc.running",
            bd
                "True while the child has not exited."
                None
                (Some "`poll watch=p` checks this for you and gives better errors.")
            |> named [ "p" ]
            "Proc.wait",
            bd
                "Wait until the child exits on its own and return its exit code. Use this to let a scoped process finish; otherwise it is killed when the block exits."
                None
                None
            |> named [ "p" ]
            "Proc.stop",
            bd
                "Kill the process and its children now and wait for them. Safe to call more than once; the block's exit then has nothing left to do."
                None
                None
            |> named [ "p" ]
            "Proc.tail",
            bd
                "The child's last ~100 lines of output (stderr first). You can read it while the process is still running."
                None
                (Some "Errors from `poll watch=…` include this automatically.")
            |> named [ "p" ]
            // ---- Server: the scoped-listener handle [D:http-serve] ----
            "Server.defaults",
            bd
                "The default server settings: bind = Server.loopback, port = None (a free port), maxConcurrent = the number of processors, at least 8, maxQueued = 16 times that, bodyTimeout = 30s, maxBody = 16MiB, and a handler that answers `GET /` with a page saying no handler is set. `within serve srv port=8080 handler=route` is short for `within serve srv = { Server.defaults with port = Some 8080; handler = route }`."
                (Some "Server.defaults.maxConcurrent >= 8")
                (Some "The listener accepts connections from this machine only (loopback).")
            "Server.request",
            bd
                "A request to build on in a test of a handler: a GET of `/` with no query, headers or body. A handler gets its requests from the server; a test writes `{ Server.request with path = \"/health\" }` and calls the handler with it."
                (Some
                    "let route req = Reply.text 200 req.path\n(route { Server.request with path = \"/health\" }).status")
                None
            "Server.loopback",
            bd
                "Listen on this machine only: 127.0.0.1 and ::1. A request whose Host is not a loopback name gets 404. The default bind."
                None
                (Some "`within serve srv bind=Server.loopback handler=route`")
            "Server.any",
            bd
                "Listen on every interface (one dual-stack socket). Every Host reaches the handler. For one address, use `ServerBind.create \"10.0.0.5\"`."
                None
                (Some "`within serve srv bind=Server.any port=8080 handler=route`")
            "Server.port",
            bd
                "The port the listener bound — the port asked for, or the free one picked for `port = None`."
                None
                (Some "`within serve srv port=8080 handler=route` binds the handle; see #help within")
            |> named [ "srv" ]
            "Server.running",
            bd "True while the listener is still open (the scope has not exited)." None None
            |> named [ "srv" ]
            "Server.streamErrors",
            bd
                "Error messages from Stream response bodies that raised partway through (the client received a truncated body for each), from response headers that could not be sent, and from handlers that raised or returned an invalid status (the client received a 500 for each). Empty until one fails. These errors are reported here instead of being raised out of the handler. Holds the most recent 1,000."
                None
                (Some "When a Stream body raises, the client's response is cut off and the error is recorded here.")
            |> named [ "srv" ]
            // ---- Reply: a handler's responses [D:reply] ----
            "Reply.empty",
            bd
                "A response with this status and no body. The result is an ordinary HttpServerResponse record, so headers are a record update."
                (Some "(Reply.empty 404).status")
                None
            |> named [ "status" ]
            "Reply.text",
            bd
                "A response with this status and a text body."
                (Some "{ Reply.text 200 \"ok\" with headers = [(\"cache-control\", \"no-store\")] }")
                None
            |> named [ "status"; "body" ]
            "Reply.json",
            bd
                "A response with this status and the value as its JSON body: any shape `to json` admits, rendered where it is written, so it is applied or piped, never passed as a function."
                (Some "Reply.json 200 {| ok = true |}")
                None
            |> named [ "status"; "value" ]
            "Reply.rawJson",
            bd
                "A response with this status and a JSON body that is already rendered: the lines of a document, sent as they are."
                (Some "Reply.rawJson 200 [ \"{}\" ]")
                None
            |> named [ "status"; "lines" ]
            "Reply.html",
            bd
                "A response with this status and an HTML body: a Text body sent as `text/html; charset=utf-8`. The text is sent as written, so escape anything that came from a request."
                (Some "Reply.html 200 \"<h1>ok</h1>\"")
                None
            |> named [ "status"; "body" ]
            "Reply.lines",
            bd
                "A response with this status whose body is plain text sent a line at a time, each element as it is produced: the way to stream JSON lines, a log or a long download. One element is one line; an element holding a line break fails the stream. The content type is text/plain unless you set one with `Reply.withHeader`. For server-sent events use `Reply.events`."
                (Some "[ \"one\"; \"two\" ] |> Reply.lines 200")
                None
            |> named [ "status"; "lines" ]
            "Reply.events",
            bd
                "A response with this status whose body is sent as server-sent events that carry an id, one per element, as each is produced. A browser's EventSource that reconnects sends the last id it saw as the `Last-Event-ID` request header, so the handler can resume from there. An id is one line."
                (Some "[ { id = \"1\"; data = \"one\" } ] |> Reply.events 200")
                None
            |> named [ "status"; "events" ]
            "Reply.redirect",
            bd
                "A response with this status, no body and a `location` header."
                (Some "Reply.redirect 302 \"/login\"")
                None
            |> named [ "status"; "location" ]
            "Reply.withHeader",
            bd
                "The response with one more header. The headers it already has are kept, which a `with headers = …` update would replace."
                (Some "Reply.html 200 \"<h1>ok</h1>\" |> Reply.withHeader \"cache-control\" \"no-store\"")
                None
            |> named [ "name"; "value"; "response" ]
            // ---- Net: readiness probes [D:scoped-procs] ----
            "Net.portOpen",
            bd
                "True when the host's port accepts a TCP connection within 250ms. Meant as a readiness check inside poll. The host is an address or a name: `localhost` tries 127.0.0.1 and ::1, and a name that does not resolve gives false."
                (Some "Net.portOpen \"127.0.0.1\" 1")
                None
            |> named [ "host"; "port" ]
            // ---- Seq: the functions of list<T> and seq<T> alike [D:list-type] ----
            "Seq.map",
            bd "Apply a function to every element." (Some "[1; 2; 3] |> Seq.map (fun x -> x + 1)") None
            |> named [ "f"; "xs" ]
            "Seq.where",
            bd "Keep the elements a predicate accepts." (Some "[1; 2; 3] |> Seq.where (fun x -> x > 1)") None
            |> named [ "pred"; "xs" ]
            "Seq.choose",
            bd
                "Apply a function that returns an Option and keep only the Some values."
                (Some "[1; 2; 3] |> Seq.choose (fun x -> if x > 1 then Some x else None)")
                None
            |> named [ "f"; "xs" ]
            "Seq.fold",
            bd
                "Combine the elements from left to right, starting from an initial accumulator."
                (Some "[1; 2; 3] |> Seq.fold (+) 0")
                None
            |> named [ "f"; "init"; "xs" ]
            "Seq.toList",
            bd
                "Pull a sequence now and keep the result as a list."
                (Some "Seq.range 1 1 3 |> Seq.toList")
                (Some
                    "A seq may be lazy: a command's output runs again on each read. A list is in memory, so read it as often as you like and compare it with `==`. Use this on a seq you will read more than once, or to capture its contents now (a command's output, a directory listing) before something changes them. A list is already one.")
            |> named [ "xs" ]
            "Seq.ofList",
            bd
                "A lazy view of a list."
                (Some "[1; 2; 3] |> Seq.ofList |> Seq.map (fun x -> x * 2) |> Seq.head")
                (Some
                    "Sequence functions run at once over a list. Through this view they run only as far as the result is read, so a pipeline that stops early does no more work than it needs.")
            |> named [ "xs" ]
            "Seq.head",
            (bd "The first element (raises on empty)." (Some "Seq.head [1; 2; 3]") None
             |> named [ "xs" ])
            "Seq.tryHead",
            (bd "The first element as an Option, None when empty." (Some "Seq.tryHead [1; 2; 3]") None
             |> named [ "xs" ])
            "Seq.exactlyOne",
            (bd
                "The only element. Raises if there are none or more than one (unlike head, which quietly ignores extra elements). Use it for command output that should be exactly one line."
                (Some "[\"one line\"] |> Seq.exactlyOne |> print")
                None
             |> named [ "xs" ])
            "Seq.tryExactlyOne",
            (bd
                "Like exactlyOne, but returns an Option: Some when there is exactly one element, None otherwise."
                (Some "[42] |> Seq.tryExactlyOne")
                None
             |> named [ "xs" ])
            "Seq.tryFind",
            bd
                "The first element a predicate accepts, as an Option."
                (Some "[1; 2; 3] |> Seq.tryFind (fun x -> x > 1)")
                None
            |> named [ "pred"; "xs" ]
            "Seq.item",
            (bd "The element at a zero-based index (raises out of range)." (Some "[1; 2; 3] |> Seq.item 0") None
             |> named [ "i"; "xs" ])
            "Seq.tryItem",
            (bd "The element at an index as an Option." (Some "[1; 2; 3] |> Seq.tryItem 0") None
             |> named [ "i"; "xs" ])
            "Seq.take",
            (bd "The first n elements; pairs with Seq.skip." (Some "[1; 2; 3] |> Seq.take 2") None
             |> named [ "n"; "xs" ])
            "Seq.skip",
            (bd "Drop the first n elements, keep the rest." (Some "[1; 2; 3] |> Seq.skip 1") None
             |> named [ "n"; "xs" ])
            "Seq.length",
            (bd "Count the elements (forces the sequence)." (Some "Seq.length [1; 2; 3]") None
             |> named [ "xs" ])
            "Seq.isEmpty",
            (bd "True when the sequence has no elements." (Some "Seq.isEmpty [1; 2; 3]") None
             |> named [ "xs" ])
            "Seq.sum",
            (bd
                "Add up the elements: ints, floats, Durations or Sizes, and the total is the same type. An empty sequence sums to that type's zero. Raises on integer overflow or a non-finite float total."
                (Some "Seq.sum [1; 2; 3]")
                None
             |> named [ "xs" ])
            "Seq.contains",
            (bd "True when an element is present." (Some "Seq.contains 2 [1; 2; 3]") None
             |> named [ "x"; "xs" ])
            "Seq.equal",
            (bd
                "True when both sequences have the same length and equal elements in order. Elements must support equality, as for Seq.contains. It stops at the first mismatch without reading further. Prefer it to joining and comparing strings, which can give a wrong answer when elements contain the separator."
                (Some "[\"a\"; \"b\"] |> Seq.equal [\"a\"; \"b\"]")
                None
             |> named [ "xs"; "ys" ])
            "Seq.exists",
            (bd "True when any element satisfies a predicate." (Some "[1; 2; 3] |> Seq.exists (fun x -> x > 2)") None
             |> named [ "pred"; "xs" ])
            "Seq.forall",
            (bd "True when every element satisfies a predicate." (Some "[1; 2; 3] |> Seq.forall (fun x -> x > 0)") None
             |> named [ "pred"; "xs" ])
            "Seq.distinct",
            (bd "Drop duplicate elements, keeping first order." (Some "[1; 1; 2] |> Seq.distinct") None
             |> named [ "xs" ])
            "Seq.append",
            (bd "Concatenate two sequences. The result is a list when both are." (Some "Seq.append [1; 2] [3; 4]") None
             |> named [ "xs"; "ys" ])
            "Seq.sortBy",
            (bd "Order by a key projection." (Some "[3; 1; 2] |> Seq.sortBy (fun x -> x)") None
             |> named [ "key"; "xs" ])
            "Seq.sortByDescending",
            bd "Order by a key projection, descending." (Some "[1; 3; 2] |> Seq.sortByDescending (fun x -> x)") None
            |> named [ "key"; "xs" ]
            "Seq.iter",
            (bd "Run a unit-returning effect over each element." (Some "[1; 2; 3] |> Seq.iter (fun x -> ())") None
             |> named [ "f"; "xs" ])
            "Seq.windowed",
            (bd
                "Sliding windows of n consecutive elements, each a list. A source shorter than n gives an empty sequence (there are no partial windows). The windows share the same cached elements. Raises when n <= 0."
                (Some "[1; 2; 3] |> Seq.windowed 2")
                None
             |> named [ "n"; "xs" ])
            "Seq.last",
            (bd
                "The last element. Raises 'last: empty sequence' when empty; Seq.tryLast returns None instead. It reads the whole sequence, so it never returns on an infinite one."
                (Some "[1; 2; 3] |> Seq.last")
                None
             |> named [ "xs" ])
            "Seq.tryLast",
            (bd
                "The last element as an Option, None when empty. Reads the whole sequence."
                (Some "[] |> Seq.tryLast")
                None
             |> named [ "xs" ])
            "Seq.pairwise",
            (bd "Adjacent pairs: (e0,e1), (e1,e2), and so on." (Some "[1; 2; 3] |> Seq.pairwise") None
             |> named [ "xs" ])
            "Seq.zip",
            bd "Pair two sequences element-wise, stopping at the shorter." (Some "Seq.zip [1; 2] [3; 4]") None
            |> named [ "xs"; "ys" ]
            "Seq.range",
            (bd "A lazy arithmetic range: start, step, stop." (Some "Seq.range 1 1 5 |> Seq.toList") None
             |> named [ "start"; "step"; "stop" ])
            "Seq.groupBy",
            bd
                "Group elements by a key into (key, items) pairs, as in F#."
                (Some "[1; 2; 3] |> Seq.groupBy (fun x -> x)")
                None
            |> named [ "key"; "xs" ]
            // ---- the Seq-gaps cohort [D:seq-gaps] ----------------------
            "Seq.collect",
            bd
                "Map each element to a sequence and flatten the results into one (flatMap in other languages)."
                (Some "[\"a<b\"; \"c\"] |> Seq.collect (Str.split \"<\")")
                None
            |> named [ "f"; "xs" ]
            "Seq.concat",
            bd
                "Flatten a sequence of sequences into one. The result is a list when the outer sequence and every one in it are."
                (Some "[[1; 2]; [3]] |> Seq.concat")
                None
            |> named [ "xss" ]
            "Seq.find",
            bd
                "The first element a predicate accepts. Raises when none match; use tryFind to get an Option instead."
                (Some "[1; 5; 3] |> Seq.find (fun x -> x > 2)")
                None
            |> named [ "pred"; "xs" ]
            "Seq.indexed",
            bd
                "Pair every element with its zero-based index. For F#'s mapi/iteri, use `indexed |> map`/`iter` on the pairs."
                (Some "[\"a\"; \"b\"] |> Seq.indexed")
                None
            |> named [ "xs" ]
            "Seq.rev",
            bd
                "Reverse the sequence. The whole input is read when the first element is requested, so it cannot be used on an infinite sequence."
                (Some "[1; 2; 3] |> Seq.rev")
                None
            |> named [ "xs" ]
            "Seq.chunkBySize",
            bd
                "Split into consecutive batches of at most n elements, each a list. The last batch may be shorter."
                (Some "[1; 2; 3; 4; 5] |> Seq.chunkBySize 2")
                None
            |> named [ "n"; "xs" ]
            "Seq.splitWhen",
            bd
                "Split into blocks at each element the predicate marks, each block a list: the marker is dropped and the elements between two markers are one block. Empty blocks are skipped, so repeated, leading and trailing markers add nothing. The way to read text whose records are separated by a line, such as a blank one."
                (Some "[\"a\"; \"b\"; \"\"; \"c\"] |> Seq.splitWhen Str.isEmpty")
                None
            |> named [ "pred"; "xs" ]
            "Seq.takeWhile",
            bd
                "The leading elements for which the predicate holds; stops at the first one that fails."
                (Some "[1; 2; 9; 1] |> Seq.takeWhile (fun x -> x < 5)")
                None
            |> named [ "pred"; "xs" ]
            "Seq.skipWhile",
            bd
                "Drop leading elements while the predicate holds, then return all the rest."
                (Some "[1; 2; 9; 1] |> Seq.skipWhile (fun x -> x < 5)")
                None
            |> named [ "pred"; "xs" ]
            "Seq.countBy",
            bd
                "Count the elements per key as (key, count) pairs, in the order each key is first seen. The whole input is read when the first pair is requested."
                (Some "[\"a\"; \"bb\"; \"c\"] |> Seq.countBy Str.length")
                None
            |> named [ "key"; "xs" ]
            "Seq.distinctBy",
            bd
                "Keep only the first element for each key. Like distinct, but compares by a key function."
                (Some "[\"a\"; \"bb\"; \"cc\"] |> Seq.distinctBy Str.length")
                None
            |> named [ "key"; "xs" ]
            "Seq.reduce",
            bd
                "Like fold without an initial value: the first element is the starting accumulator. Raises on an empty sequence; use fold when you have a starting value."
                (Some "[1; 2; 3] |> Seq.reduce (+)")
                None
            |> named [ "f"; "xs" ]
            "Seq.tryReduce",
            bd
                "Like reduce, but returns an Option: Some result, or None for an empty sequence (where reduce raises)."
                (Some "[1; 2] |> Seq.where (fun n -> n > 9) |> Seq.tryReduce (+)")
                None
            |> named [ "f"; "xs" ]
            "Seq.scan",
            bd
                "Like fold, but returns every intermediate accumulator, starting with the initial value."
                (Some "[1; 2; 3] |> Seq.scan (+) 0")
                None
            |> named [ "f"; "init"; "xs" ]
            "Seq.tryPick",
            bd
                "Apply a function to each element and return the first Some result, or None."
                (Some "[\"a\"; \"12\"] |> Seq.tryPick Int.tryParse")
                None
            |> named [ "f"; "xs" ]
            "Seq.pick",
            bd
                "Apply a function to each element and return the value of the first Some result. Raises when there is none; use tryPick to get an Option instead."
                (Some "[\"a\"; \"12\"] |> Seq.pick Int.tryParse")
                None
            |> named [ "f"; "xs" ]
            "Seq.except",
            bd
                "The elements of the sequence that are not in the excluded values, each kept once (a repeat is dropped, as F#'s Seq.except does). The excluded values come first and are read in full on the first request; the sequence itself is read lazily."
                (Some "[1; 2; 3; 4] |> Seq.except [2; 4]")
                None
            |> named [ "excluded"; "xs" ]
            "Seq.replicate",
            bd "A list of n copies of a value. Raises on a negative count." (Some "Seq.replicate 3 \"x\"") None
            |> named [ "n"; "x" ]
            "Seq.initInfinite",
            bd
                "The endless sequence f 0, f 1, f 2, …, computed lazily as it is read. Bound it with take, takeWhile or a slice before forcing it."
                (Some "Seq.initInfinite (fun i -> i * i) |> Seq.take 4 |> Seq.toList")
                None
            |> named [ "f" ]
            "Seq.max",
            bd
                "The largest element, found in one pass without sorting. Elements must be comparable; raises on an empty sequence."
                (Some "Seq.max [3; 1; 2]")
                None
            |> named [ "xs" ]
            "Seq.min",
            bd
                "The smallest element, found in one pass without sorting. Elements must be comparable; raises on an empty sequence."
                (Some "Seq.min [3; 1; 2]")
                None
            |> named [ "xs" ]
            "Seq.maxBy",
            bd
                "The element with the largest key. Keys must be comparable; raises on an empty sequence."
                (Some "[\"a\"; \"ccc\"] |> Seq.maxBy Str.length")
                None
            |> named [ "key"; "xs" ]
            "Seq.minBy",
            bd
                "The element with the smallest key. Keys must be comparable; raises on an empty sequence."
                (Some "[\"a\"; \"ccc\"] |> Seq.minBy Str.length")
                None
            |> named [ "key"; "xs" ]
            "Seq.sort",
            bd
                "Sort the elements in ascending order (they must be comparable). The whole input is read when the first element is requested."
                (Some "[\"pear\"; \"apple\"] |> Seq.sort")
                None
            |> named [ "xs" ]
            "Seq.sortDescending",
            bd
                "Sort the elements in descending order (they must be comparable). The whole input is read when the first element is requested."
                (Some "[1; 3; 2] |> Seq.sortDescending")
                None
            |> named [ "xs" ]
            "Seq.average",
            bd
                "The mean of ints (as a float), floats, Durations or Sizes. A Duration or Size mean keeps its type, truncated to whole milliseconds or bytes. Raises on an empty sequence."
                (Some "[1; 2] |> Seq.average")
                None
            |> named [ "xs" ]
            "Seq.pmap",
            bd
                "Map in parallel across worker threads."
                (Some "[1; 2; 3] |> Seq.pmap (fun x -> x + 1)")
                (Some
                    "Results keep the input order. It runs eagerly with up to 64 workers; if several items fail, the error from the earliest item is the one reported.")
            |> named [ "f"; "xs" ]
            "Seq.piter",
            bd
                "Run an effect over each element in parallel."
                (Some "[1; 2; 3] |> Seq.piter (fun x -> ())")
                (Some
                    "Each worker gets its own copy of the session: a `cd` inside a worker affects only that worker and is gone when the workers finish.")
            |> named [ "f"; "xs" ]
            "Seq.pmapWith",
            bd
                "Seq.pmap with an explicit number of workers. Use it when the work is rate-limited or uses a lot of memory."
                (Some "[1; 2; 3] |> Seq.pmapWith 2 (fun x -> x + 1)")
                (Some
                    "Plain `pmap` uses fewer workers when parallel calls are nested; the n you give here is always used as is.")
            |> named [ "n"; "f"; "xs" ]
            "Seq.piterWith",
            bd
                "Seq.piter with an explicit worker count."
                (Some "[1; 2; 3] |> Seq.piterWith 2 (fun x -> ())")
                (Some
                    "Plain `piter` uses fewer workers when parallel calls are nested; the n you give here is always used as is.")
            |> named [ "n"; "f"; "xs" ]
            "Seq.pfirst",
            bd
                "Run the function on every element in parallel and return the first successful result. Processes started by the others are killed, along with their children; each other call stops at its next builtin call, command, sleep or Http send, and pfirst returns only after they have all stopped, so nothing they do happens after it returns. `exit n` in a call ends the race and the script. If every call fails, the error of the earliest element is raised; an empty sequence raises. Errors from the calls that did not win are discarded, so if only one element can ever succeed, the others' errors stay hidden and a misconfiguration can go unnoticed."
                (Some "[3; 1; 2] |> Seq.pfirst (fun n -> n * 10)")
                (Some
                    "A race, not a retry: for example the same download from several mirrors, where the first answer wins and the losers' processes are killed.")
            |> named [ "f"; "xs" ]
            "Seq.pfirstWith",
            bd
                "Seq.pfirst with a maximum number of parallel calls."
                (Some "[1; 2] |> Seq.pfirstWith 2 (fun n -> n)")
                None
            |> named [ "degree"; "f"; "xs" ]

            // ---- Option ----
            "Option.iter",
            (bd
                "Run a side effect on the value inside Some; do nothing for None. Saves writing a match."
                (Some "Some \"x\" |> Option.iter print")
                None
             |> named [ "f"; "opt" ])
            "Option.orElse",
            (bd
                "The option itself when it is Some, otherwise the fallback option. The fallback comes first so it works in a pipe. The result is still an Option; use Option.defaultValue to unwrap. The fallback is evaluated even when the option is Some."
                (Some "None |> Option.orElse (Some 1)")
                None
             |> named [ "fallback"; "opt" ])
            "Option.orElseWith",
            (bd
                "Like orElse, but the fallback is a function (unit -> Option) called only when the option is None. Use it when the fallback is expensive to compute."
                (Some "None |> Option.orElseWith (fun () -> Some 1)")
                None
             |> named [ "f"; "opt" ])
            "Result.map",
            (bd
                "Apply a function to the value inside Ok; an Error stays as it is."
                (Some "File.read \"n.txt\" |> Seq.length |> try result |> Result.map (fun n -> n * 2)")
                None
             |> named [ "f"; "r" ])
            "Result.bind",
            (bd
                "Chain a step that can itself fail: apply a function returning a Result to the value inside Ok; an Error stays as it is and the function is not called."
                (Some "\"42\" |> Int.parse |> try result |> Result.bind (fun n -> n / 2 |> try result)")
                None
             |> named [ "f"; "r" ])
            "Result.mapError",
            (bd
                "Apply a function to the error inside Error; an Ok stays as it is."
                (Some "File.read \"n.txt\" |> try result |> Result.mapError (fun e -> $\"config: {e}\")")
                None
             |> named [ "f"; "r" ])
            "Result.defaultValue",
            (bd
                "The value inside Ok, or the fallback for an Error."
                (Some "File.read \"n.txt\" |> Seq.length |> try result |> Result.defaultValue 0")
                None
             |> named [ "fallback"; "r" ])
            "Result.toOption",
            (bd
                "Some value for Ok, None for an Error (the message is dropped)."
                (Some "File.read \"n.txt\" |> try result |> Result.toOption")
                None
             |> named [ "r" ])
            "Result.isOk",
            (bd "True for Ok, false for an Error." (Some "File.read \"n.txt\" |> try result |> Result.isOk") None
             |> named [ "r" ])
            "Option.map",
            (bd
                "Apply a function to the value inside Some; None stays None."
                (Some "Option.map (fun x -> x + 1) (Some 5)")
                None
             |> named [ "f"; "opt" ])
            "Option.bind",
            (bd
                "Apply a function that itself returns an Option to the value inside Some, without nesting the result. Use it to chain lookups that may each fail."
                (Some "Some 5 |> Option.bind (fun x -> Some (x + 1))")
                None
             |> named [ "f"; "opt" ])
            "Option.isSome",
            (bd
                "True for Some, false for None. It works for any Option, where == None needs a value that compares: an Option of a sequence or of a function has no ==."
                (Some "Env.tryGet \"HOME\" |> Option.isSome")
                None
             |> named [ "opt" ])
            "Option.isNone",
            (bd "True for None, false for Some." (Some "Env.tryGet \"NO_SUCH_VARIABLE\" |> Option.isNone") None
             |> named [ "opt" ])
            "Option.flatten",
            (bd
                "Collapse a nested Option<Option<T>> into Option<T> (Some (Some x) -> Some x; any None -> None)."
                (Some "Option.flatten (Some (Some 5))")
                None
             |> named [ "opt" ])
            "Frontier.fold",
            (bd
                "Fold over a graph that is discovered as you go. Nodes are taken from a first-in, first-out queue; a node whose key was already seen is skipped. The step returns the new accumulator and the node's children, which are added to the queue. It ends when the queue is empty. Cycles are safe, and after 100000 steps it raises instead of running forever. A node with key \"\" is never skipped as a duplicate."
                (Some "[1] |> Frontier.fold (fun n -> show n) 0 (fun acc n -> (acc + n, if n < 3 then [n + 1] else []))")
                None
             |> named [ "keyOf"; "seed"; "step"; "frontier" ])
            "Graph.reach",
            (bd
                "Every node reachable from a start node, breadth-first, each listed once; nodes with the same key count as one, so cycles are safe. The neighbors function defines the graph, so nothing has to be built up front."
                (Some "Graph.reach (fun n -> show n) (fun n -> if n < 3 then [n + 1] else []) 1")
                None
             |> named [ "keyOf"; "neighbors"; "start" ])
            "Tree.walk",
            (bd
                "Walk a tree for its side effects, parents before children. The step function does the work for a node and returns its children, so which children exist can depend on what the parent did. Nodes are not de-duplicated; for structures with cycles use Graph.reach or Frontier.fold. The 100000-step limit still applies."
                (Some "1 |> Tree.walk (fun n -> if n < 3 then [n + 1] else [])")
                None
             |> named [ "step"; "root" ])
            "Tree.fold",
            (bd
                "Fold a tree from the leaves up. children gives a node's children; combine receives a node and the results of its children, in order, and returns the node's result. The answer is the root's result. Each node is combined once, a node with no children gets an empty seq, and depth is not limited by the stack."
                (Some "Tree.fold (fun n -> if n < 4 then [n * 2; n * 2 + 1] else []) (fun n rs -> n + Seq.sum rs) 1")
                (Some
                    "Nodes are not de-duplicated, so a shared subtree is folded once per parent; for a structure with cycles use Graph.reach or Frontier.fold. After 100000 nodes it raises instead of running forever.")
             |> named [ "children"; "combine"; "root" ])
            "Option.defaultValue",
            bd "The Some value, or a fallback when None." (Some "Option.defaultValue 0 (Some 5)") None
            |> named [ "fallback"; "opt" ]
            "Option.defaultWith",
            bd
                "Like defaultValue, but the fallback is computed only when None."
                (Some "Option.defaultWith (fun () -> 0) None")
                None
            |> named [ "fallback"; "opt" ]

            // ---- bare / hot-path ----
            "print",
            (bd
                "Write a value and a trailing newline to stdout. Takes a string, int, float, bool, Uuid, or seq<string> (one line per element); for anything else, render through an interpolation hole ($\"{row}\") or show."
                (Some "print \"hi\"")
                None
             |> named [ "value" ])
            "printerr",
            (bd
                "Write a value and a newline to stderr. Use it for diagnostics and keep stdout for data. Accepts the same types as print: string, int, float, bool, Uuid, or seq<string>."
                (Some "printerr \"oops\"")
                None
             |> named [ "value" ])
            "show",
            (bd
                "Turn any value into its text form, the same text string interpolation produces. Use it where interpolation does not fit, such as `Seq.map show`. A Secret cannot be interpolated, but `show` renders it masked. It works on every value; functions show as an opaque placeholder."
                (Some "[1; 2; 3] |> Seq.map show")
                None
             |> named [ "value" ])
            "not", (bd "Boolean negation." (Some "not true") None |> named [ "b" ])
            "id",
            (bd
                "The identity function: returns its argument unchanged. Useful where a function is expected, as in `Seq.choose id` over a seq of Options. Unlike `not` or `fst`, `id` can still be used as a variable name; a binding named `id` simply shadows it."
                (Some "[Some 1; None; Some 3] |> Seq.choose id")
                None
             |> named [ "x" ])
            "fst",
            (bd "The first element of a pair. Wider tuples are a type error, as in F#." (Some "fst (1, \"a\")") None
             |> named [ "pair" ])
            "snd",
            (bd "The second element of a pair. Wider tuples are a type error, as in F#." (Some "snd (1, \"a\")") None
             |> named [ "pair" ])
            "ls",
            (bd
                "The current directory's entries as typed rows (name, kind, target, size, modified, hidden, path), sorted by name. Dir.entries gives the same rows for a named directory; ^ls runs the external ls."
                (Some "ls |> Seq.where (fun f -> f.kind == Directory)")
                None)
            "pwd", (bd "The session's current directory, read where it is used." (Some "pwd") None)
            "cd",
            (bd
                "Change the session's directory and return the absolute directory it moved to (`let here = cd \"/tmp\"`). A bare name uses the value of that binding (`cd target`). `cd` with no argument, or a typed `cd ~`, goes to the home directory; a string argument is used literally. To change directory for a block only, use `within cd`."
                (Some "cd \".\"")
                None
             |> named [ "path" ])
            "toList",
            (bd
                "Pull a sequence now and keep the result as a list. Same as Seq.toList."
                (Some "Seq.range 1 1 3 |> toList")
                None
             |> named [ "xs" ])
            "fail",
            (bd
                "Stop with a message and exit code 1."
                None
                // the divergence claim is [D:fail-bottom]'s
                (Some
                    "Use `exit n` to exit with a code and no message. fail never returns (its type is `string -> 'a`), so it can stand in any branch, for example opposite a branch that returns a value.")
             |> named [ "message" ])
            "exit", (bd "Exit the process with a status code." None None |> named [ "code" ])
            // ---- Str ----
            "Str.isEmpty",
            (bd
                "True for the empty string \"\" (whitespace is not empty; Str.trim first for that)."
                (Some "Str.isEmpty \"\"")
                None
             |> named [ "s" ])
            "Str.nonEmpty",
            (bd
                "True for any string but \"\" — the point-free filter: `lines |> Seq.where Str.nonEmpty`."
                (Some "[\"a\"; \"\"] |> Seq.where Str.nonEmpty")
                None
             |> named [ "s" ])
            "Str.contains",
            (bd "True when a substring is present." (Some "\"abc\" |> Str.contains \"b\"") None
             |> named [ "needle"; "s" ])
            "Str.startsWith",
            (bd "True when the string starts with a prefix." (Some "\"abc\" |> Str.startsWith \"a\"") None
             |> named [ "prefix"; "s" ])
            "Str.endsWith",
            (bd "True when the string ends with a suffix." (Some "\"abc\" |> Str.endsWith \"c\"") None
             |> named [ "suffix"; "s" ])
            "Str.trim",
            (bd "Drop leading and trailing whitespace." (Some "Str.trim \"  x  \"") None
             |> named [ "s" ])
            "Str.trimStart",
            (bd "Drop leading whitespace." (Some "Str.trimStart \"  x\"") None
             |> named [ "s" ])
            "Str.trimEnd",
            (bd "Drop trailing whitespace." (Some "Str.trimEnd \"x  \"") None
             |> named [ "s" ])
            "Str.toLower",
            (bd "Lowercase (invariant culture)." (Some "Str.toLower \"ABC\"") None
             |> named [ "s" ])
            "Str.toUpper",
            (bd "Uppercase (invariant culture)." (Some "Str.toUpper \"abc\"") None
             |> named [ "s" ])
            "Str.split",
            (bd
                "Split on a separator into a sequence. Empty pieces are kept: adjacent separators, or a separator at either end, produce \"\"."
                (Some "Str.split \",\" \"a,b,c\"")
                None
             |> named [ "sep"; "s" ])
            "Str.fields",
            (bd
                "Split on runs of whitespace (the same whitespace trim removes) into fields. Never produces empty pieces; a blank or empty string gives an empty sequence."
                (Some "\"NAME   READY  1/1\" |> Str.fields")
                None
             |> named [ "s" ])
            "Str.splitOnce",
            (bd
                "Split at the first occurrence of the separator into (before, after); the after part is kept whole, including any later separators. Raises when the separator is missing; trySplitOnce returns an Option instead. An empty separator is refused by both."
                (Some "Str.splitOnce \"=\" \"key=a=b\" |> snd |> print")
                None
             |> named [ "sep"; "s" ])
            "Str.trySplitOnce",
            (bd
                "Like splitOnce, but returns an Option: Some (before, after) at the first occurrence, None when the separator is missing. Handy for parsing `KEY=VALUE`."
                (Some "match Str.trySplitOnce \"=\" \"key=val\" with | Some (k, v) -> print k | None -> print \"no\"")
                None
             |> named [ "sep"; "s" ])
            "Str.splitOnceLast",
            (bd
                "Split at the last occurrence of the separator into (before, after). Raises when the separator is missing; trySplitOnceLast returns an Option instead. Useful for host:port when the host may contain colons."
                (Some "Str.splitOnceLast \":\" \"[::1]:8080\" |> snd |> print")
                None
             |> named [ "sep"; "s" ])
            "Str.trySplitOnceLast",
            (bd
                "Like splitOnceLast, but returns an Option: Some (before, after) at the last occurrence, None when the separator is missing."
                (Some
                    "match Str.trySplitOnceLast \"@\" \"a@b@host\" with | Some (u, h) -> print h | None -> print \"no\"")
                None
             |> named [ "sep"; "s" ])
            "Str.join",
            (bd "Join a sequence of strings with a separator." (Some "Str.join \",\" [\"a\"; \"b\"]") None
             |> named [ "sep"; "xs" ])
            "Str.replace",
            bd
                "Replace every occurrence of a substring. The text is literal, not a regex (Str.rreplace takes a pattern)."
                (Some "Str.replace \"a\" \"b\" \"aba\"")
                None
            |> named [ "old"; "new"; "s" ]
            "Str.length",
            (bd "The number of characters (Unicode code points)." (Some "Str.length \"abc\"") None
             |> named [ "s" ])
            "Str.width",
            (bd
                "The number of terminal columns the string takes when printed: two for a wide character (Chinese, Japanese, Korean, fullwidth forms, emoji), none for a combining mark, a zero-width or control character, or an escape sequence such as a colour, one for the rest. An emoji built from several code points (a family joined by zero-width joiners, a flag) counts once. Use it to pad or align text you print; Str.length counts code points instead."
                (Some "Str.width \"日本\"")
                None
             |> named [ "s" ])
            "Str.sub",
            (bd
                "A substring by start index and length, both in characters (code points)."
                (Some "Str.sub 0 2 \"abc\"")
                None
             |> named [ "start"; "len"; "s" ])
            "Str.replicate",
            (bd
                "The string repeated n times. 0 gives the empty string; a negative count raises, as in Seq.replicate."
                (Some "Str.replicate 3 \"ab\"")
                None
             |> named [ "n"; "s" ])
            "Str.padLeft",
            (bd
                "Pad with spaces on the left to a total width, for right-aligned columns. A string already that long is unchanged; a negative width raises."
                (Some "Str.padLeft 5 \"42\"")
                None
             |> named [ "width"; "s" ])
            "Str.padRight",
            (bd
                "Pad with spaces on the right to a total width, for left-aligned columns (like printf \"%-15s\"). A string already that long is unchanged; a negative width raises."
                (Some "Str.padRight 6 \"name\"")
                None
             |> named [ "width"; "s" ])
            "Int.parse",
            (bd "Parse an int (raises on a non-number)." (Some "Int.parse \"42\"") None
             |> named [ "s" ])
            "Int.tryParse",
            (bd "Parse an int as an Option, None when it is not a number." (Some "Int.tryParse \"42\"") None
             |> named [ "s" ])
            "Str.sha256",
            (bd
                "The SHA-256 digest of the string's UTF-8 bytes, as lowercase hex (same output as sha256sum)."
                (Some "Str.sha256 \"hello\"")
                None
             |> named [ "s" ])
            "Str.sha1",
            (bd
                "The SHA-1 digest of the string's UTF-8 bytes, as lowercase hex (same output as sha1sum). SHA-1 is broken for security; use it only where a protocol names it (git object ids, legacy checksums), and Str.sha256 otherwise."
                (Some "Str.sha1 \"hello\"")
                None
             |> named [ "s" ])
            "Str.toBase64",
            (bd
                "Base64 of the string's UTF-8 bytes, on one line. It is never wrapped at 76 columns, so there is no need for base64 -w0."
                (Some "Str.toBase64 \"caf\u00e9\"")
                None
             |> named [ "s" ])
            "Str.fromBase64",
            (bd
                "Decode standard base64 (padded or unpadded) to text. Raises on invalid base64 or when the decoded bytes are not valid UTF-8, instead of silently inserting replacement characters."
                (Some "Str.fromBase64 \"Y2Fmw6k=\"")
                None
             |> named [ "s" ])
            "Str.tryFromBase64",
            (bd
                "Like fromBase64, but returns an Option: None both for malformed base64 and for valid base64 that does not decode to text."
                (Some "Str.tryFromBase64 \"!!!\"")
                None
             |> named [ "s" ])
            "Str.urlEncode",
            (bd
                "Percent-encode one value for a URL: a path segment or a query part. Everything except letters, digits and - . _ ~ is encoded as UTF-8, so a slash, a space or a ? in the value cannot change the URL's shape. Encode each segment, not a whole URL. Http.withQuery already does this for a query string."
                (Some "$\"/topic/{Str.urlEncode \"a b/c\"}\"")
                None
             |> named [ "s" ])
            "Str.urlDecode",
            (bd
                "Decode percent escapes (%20) back to text. Raises on a % that is not followed by two hex digits, and when the decoded bytes are not valid UTF-8. A + stays a plus. A within serve request's path already arrives decoded; its query is the raw string, so decode the parts you take from that."
                (Some "Str.urlDecode \"a%20b%2Fc\"")
                None
             |> named [ "s" ])
            "Str.toUtf8",
            (bd "The string's UTF-8 bytes as a Bytes value." (Some "Str.toUtf8 \"caf\u00e9\"") None
             |> named [ "s" ])
            "Str.fromUtf8",
            (bd
                "Decode Bytes as UTF-8 text. Raises when the bytes are not valid UTF-8 or contain a NUL byte, so corrupt data is never decoded silently."
                None
                None
             |> named [ "b" ])
            "Str.tryFromUtf8",
            (bd
                "Like fromUtf8, but returns an Option: None when the bytes are not text (including bytes with NUL)."
                None
                None
             |> named [ "b" ])
            "Str.tryIndexOf",
            (bd "The index of a substring as an Option." (Some "Str.tryIndexOf \"b\" \"abc\"") None
             |> named [ "needle"; "s" ])
            "Str.isMatch",
            bd "True when a regex matches anywhere in the string." (Some "Str.isMatch \"[0-9]+\" \"x42\"") None
            |> named [ "pattern"; "subject" ]
            "Str.rmatch",
            bd
                "The groups of the first regex match as Some sequence, or None when there is no match. Groups are positional, counted by opening paren: a named group `(?<x>...)` is read by its position like any other, and its name is only a label."
                (Some "Str.rmatch \"([0-9]+)\" \"x42\"")
                None
            |> named [ "pattern"; "s" ]
            "Str.rmatchAll",
            bd "Every regex match's groups, as a sequence of sequences." (Some "Str.rmatchAll \"[0-9]+\" \"a1b2\"") None
            |> named [ "pattern"; "s" ]
            "Str.rsplit",
            bd
                "Split on every regex match. As with split, empty pieces are kept (adjacent matches, or a match at either end, produce \"\"). Capture groups do not add extra pieces."
                (Some "Str.rsplit @\"\\s*,\\s*\" \"a , b,c\"")
                None
            |> named [ "pattern"; "s" ]
            "Str.rreplace",
            bd
                "Replace every regex match. In the replacement, $1 (or ${1}) is a group, $0 the whole match, and $$ a literal $; any other $ raises, as does a group the pattern does not have. Str.replace is the literal form."
                (Some "Str.rreplace @\"(\\w+)@(\\w+)\" \"$2 at $1\" \"me@host\"")
                None
            |> named [ "pattern"; "replacement"; "s" ]

            // ---- Path (pure string ops; glob touches the filesystem) ----
            "Path.dir",
            (bd "The directory part of a path." (Some "Path.dir \"a/b/c\"") None
             |> named [ "path" ])
            "Path.fileName",
            (bd "The final component of a path." (Some "Path.fileName \"a/b.txt\"") None
             |> named [ "path" ])
            "Path.stem",
            (bd "The file name without its extension." (Some "Path.stem \"a/b.txt\"") None
             |> named [ "path" ])
            "Path.extension",
            (bd "The extension, including the dot." (Some "Path.extension \"a.txt\"") None
             |> named [ "path" ])
            "Path.combine",
            (bd "Join two path segments." (Some "Path.combine \"a\" \"b\"") None
             |> named [ "a"; "b" ])
            "Path.under",
            (bd
                "Join a name onto base, normalize, and raise if the result ends up outside base. The check is by whole path segments, so uploads-evil is not inside uploads. Use combine for paths you control and under for paths you do not (such as user input). It works on the text only and never touches the disk or follows symlinks. An absolute or Windows-style name is rejected on every platform."
                (Some "Path.under (Path.tempRoot ()) \"a/b\"")
                None
             |> named [ "base"; "name" ])
            "Path.relativeTo",
            (bd
                "A path as read from base: the part below base when the path is at or under it, '.' when it is base itself, and the path as given when it is anywhere else. It never climbs with '..'. Both sides resolve against the working directory and normalize first; it works on the text only and never touches the disk or follows symlinks. The base comes first so a path pipes in: file |> Path.relativeTo pwd."
                (Some "Path.relativeTo \"/srv/app\" \"/srv/app/logs/today.log\"")
                None
             |> named [ "base"; "path" ])
            "Path.normalize",
            (bd
                "Resolve '.' and '..' segments in the text of a path, without touching the filesystem, using the current directory, or following symlinks. combine leaves '..' in place and under rejects paths that leave the base; use normalize when going up out of a directory is intended. A relative path keeps its leading '..' segments; at the root of an absolute path, '..' is dropped (on Windows a drive root such as C:/ counts as a root, and so does a share: \\\\server\\share is written //server/share/)."
                (Some "Path.normalize \"src/App/../Core/Core.csproj\"")
                None
             |> named [ "path" ])
            "Path.isName",
            (bd
                "True when the string is one file name that is valid on Linux, macOS and Windows alike: not empty, '.' or '..'; no '/', '\\', control character (U+0000 to U+001F) or any of < > : \" | ? *; no trailing space or dot; not a Windows device name (`CON`, `PRN`, `AUX`, `NUL`, `CONIN$`, `CONOUT$`, `COM0`-`COM9`, `LPT0`-`LPT9`, `COM¹`-`COM³`, `LPT¹`-`LPT³`) in any case, with or without an extension; at most 255 bytes in UTF-8. Use toName to turn arbitrary text into such a name."
                (Some "Path.isName \"report-2026.txt\"")
                None
             |> named [ "name" ])
            "Path.toName",
            (bd
                "Turn arbitrary text into a file name for which isName is true: each forbidden character becomes '_', trailing spaces and dots are dropped, a device name gets a '_' prefix (`CON.txt` becomes `_CON.txt`), the result is cut to 255 UTF-8 bytes without splitting a character, and an empty result becomes '_'. Everything else is kept as it is, and a name that is already valid comes back unchanged."
                (Some "Path.toName \"Q3: draft/final?.txt\"")
                None
             |> named [ "text" ])
            "Path.tempRoot",
            (bd
                "The system temp directory, in the platform's native form and without a trailing separator. Has no side effects."
                (Some "Path.tempRoot ()")
                None
             |> named [ "()" ])
            "Path.newTempDir",
            (bd
                "Create a new, uniquely named directory under the temp root and return its path (named the same way as `within tmp`, and like it readable only by you). It is never removed automatically; deleting it is up to you or the OS. For a directory that is removed when a block exits (also on Ctrl+C or kill), use `within tmp dir`."
                (Some "Path.newTempDir () |> Str.startsWith (Path.tempRoot ())")
                None
             |> named [ "()" ])
            "Path.globPattern",
            bd
                "Path.glob for a pattern that is data: the whole string is the pattern, so a * or [ anywhere in it is glob syntax. Use it for a pattern read from a config file or an argument; never build its argument from an untrusted value, which could widen the match. `**` does not follow symlinks."
                (Some "Path.globPattern (Env.getOr \"NOTES_GLOB\" \"*.nope123\") |> Seq.toList")
                None
            |> named [ "pattern" ]
            "Path.glob",
            bd
                "The paths matching a glob pattern, lazily. The pattern is written at the call: a string literal, or an interpolated one where a value in a hole is matched exactly as it is, so a * in a value is a star in a file name and never widens the match. `**` does not follow symlinks."
                (Some "Path.glob \"*.nope123\" |> Seq.toList")
                None
            |> named [ "pattern" ]
            "Path.which",
            bd
                "The full path of the program a command name would run, as Some path, or None when there is none. It looks the name up the way weir does when it runs a command: on the PATH the command would run with, including one set by `within env PATH=…`, and through PATHEXT on Windows. A name with a / in it is checked as a path."
                (Some "Path.which \"sh\"")
                None
            |> named [ "name" ]
            "Path.has",
            bd
                "True when a command name would run a program: `Path.which` as a bool. A statement that tests a literal name with it may run that program: `if Path.has \"apt\" then apt install -y jq` checks and runs on a machine with no apt, where a command weir cannot find otherwise stops the script before its first line."
                (Some "Path.has \"sh\"")
                (Some
                    "The test and the command it guards are one statement: an `if`, a `match`, or a function body. A name held in a binding is not a test of it.")
            |> named [ "name" ]
            "Path.home",
            (bd
                "The user's home directory: `$HOME` as set (even if that directory is missing), the OS lookup when it is unset; raises when there is none (an empty `$HOME`). Has no side effects. In a command line, a typed `~` means this path; in an expression, build paths with `$\"{Path.home ()}/.bashrc\"`."
                (Some "Path.home ()")
                None
             |> named [ "()" ])
            "Path.configHome",
            (bd
                "The base directory for user config: `$XDG_CONFIG_HOME` (or `~/.config`) on POSIX, `%APPDATA%` on Windows."
                (Some "Path.configHome ()")
                None
             |> named [ "()" ])
            "Path.stateHome",
            (bd
                "The base directory for user state: `$XDG_STATE_HOME` (or `~/.local/state`) on POSIX, `%LOCALAPPDATA%` on Windows. Where the REPL keeps its history."
                (Some "Path.stateHome ()")
                None
             |> named [ "()" ])
            "Path.cacheHome",
            (bd
                "The base directory for user cache: `$XDG_CACHE_HOME` (or `~/.cache`) on POSIX, `%LOCALAPPDATA%` on Windows."
                (Some "Path.cacheHome ()")
                None
             |> named [ "()" ])

            // ---- File (read/write touch the filesystem — no inline example) ----
            "File.exists",
            (bd
                "True when the path is a file. A directory gives false; Dir.exists asks for one."
                (Some "File.exists \"README.md\"")
                None
             |> named [ "path" ])
            "File.delete",
            (bd
                "Delete a file. Raises, naming the path, when it does not exist. Copy and move never overwrite, so delete the destination first when you want to replace it."
                (Some
                    "let d = Path.newTempDir ()\n[\"x\"] |> File.write $\"{d}/f.txt\"\nFile.delete $\"{d}/f.txt\"\nDir.delete d")
                None
             |> named [ "path" ])
            "File.copy",
            (bd
                "Copy a file from src to dst. The arguments are in the usual (src, dst) order rather than data-last, since neither one is the data. Raises, naming the path, if the destination exists; delete it first to overwrite."
                (Some
                    "let d = Path.newTempDir ()\n[\"x\"] |> File.write $\"{d}/a.txt\"\nFile.copy $\"{d}/a.txt\" $\"{d}/b.txt\"\nDir.deleteAll d")
                None
             |> named [ "src"; "dst" ])
            "File.move",
            (bd
                "Move (rename) a file from src to dst. Raises if the destination exists."
                (Some
                    "let d = Path.newTempDir ()\n[\"x\"] |> File.write $\"{d}/a.txt\"\nFile.move $\"{d}/a.txt\" $\"{d}/b.txt\"\nDir.deleteAll d")
                None
             |> named [ "src"; "dst" ])
            "File.size",
            (bd
                "The file's size as a Size, which you can compare directly (`File.size p > 10MiB`); use Size.toBytes to get an int. Raises when the file does not exist (there is no trySize yet)."
                (Some
                    "let d = Path.newTempDir ()\nlet f = $\"{d}/a.txt\"\n[\"x\"] |> File.write f\nprint $\"{File.size f}\"\nDir.deleteAll d")
                None
             |> named [ "path" ])
            "File.stat",
            (bd
                "The FileRow for one path, the same row ls shows, so `Path.glob ... |> Seq.map File.stat` turns paths into rows. For a symlink it describes the link itself (kind Symlink, target Some), not what it points to. Raises when the path does not exist; note that a file found by glob may be deleted before stat reads it."
                (Some
                    "let d = Path.newTempDir ()\nlet f = $\"{d}/a.txt\"\n[\"x\"] |> File.write f\nprint (File.stat f).name\nDir.deleteAll d")
                None
             |> named [ "path" ])
            "Dir.create",
            (bd
                "Create a directory and any missing parents (like mkdir -p). Does nothing if it already exists, unlike copy and move, which raise on an existing destination."
                (Some "Dir.create (Path.tempRoot ())")
                None
             |> named [ "path" ])
            "Dir.exists",
            (bd "True when the directory exists." (Some "Dir.exists \".\"") None
             |> named [ "path" ])
            "Dir.delete",
            (bd
                "Delete an empty directory. Raises when it does not exist, or when it is not empty (the error points you to Dir.deleteAll)."
                (Some "Dir.delete (Path.newTempDir ())")
                None
             |> named [ "path" ])
            "Dir.deleteAll",
            (bd
                "Delete the directory and everything in it, recursively. There is no undo."
                (Some "let d = Path.newTempDir ()\nDir.create $\"{d}/tree-a/tree-b\"\nDir.deleteAll d")
                None
             |> named [ "path" ])
            "Dir.list",
            (bd
                "The full paths of the directory's entries, both files and directories, sorted by name and read immediately. Filter with Seq.where and File.exists/Dir.exists; for a recursive listing use `Path.glob \"**\"`."
                (Some "let d = Path.newTempDir ()\nprint $\"{Dir.list d |> Seq.length}\"\nDir.delete d")
                None
             |> named [ "path" ])
            "Dir.entries",
            (bd
                "The directory's entries as FileRow values, the same rows ls shows, but for any directory (ls only lists the current one). Sorted by name and read immediately."
                (Some "let d = Path.newTempDir ()\nprint $\"{Dir.entries d |> Seq.length}\"\nDir.delete d")
                None
             |> named [ "path" ])
            "Dir.move",
            (bd
                "Move (rename) a directory from src to dst. Raises if the destination exists."
                (Some "let d = Path.newTempDir ()\nDir.move d $\"{d}-m\"\nDir.delete $\"{d}-m\"")
                None
             |> named [ "src"; "dst" ])
            "Dir.copy",
            (bd
                "Copy a directory and everything in it from src to dst. Raises if the destination exists (use Dir.deleteAll first to replace it) or lies inside the source. The copy is always recursive; symlinks are copied as links, never followed, and a FIFO, socket or device is recreated, never opened (as cp -R does)."
                (Some "let d = Path.newTempDir ()\nDir.copy d $\"{d}-c\"\nDir.deleteAll d\nDir.deleteAll $\"{d}-c\"")
                None
             |> named [ "src"; "dst" ])
            "File.read",
            (bd "Read a file's lines. The whole file is read immediately." None None
             |> named [ "path" ])
            "File.readFrom",
            (bd
                "Read the complete lines of a file from a byte offset, for polling a file that is being appended to. Returns a FileChunk: lines, each a FileLine (its text as line, and end, the byte offset just past it), and next, the offset to pass on the next call (the last line's end). Only the bytes from the offset to the file's size when the read starts are read, and a last line without its newline yet is left for the next call, so every line is returned once and whole. Lines decode as File.read's do (a BOM is skipped only at offset 0, and a \\r\\n line ending counts as two bytes). Raises when the offset is past the end (the file was truncated or replaced) or is not at the start of a line; pass 0, a next, or a line's end."
                (Some
                    "let d = Path.newTempDir ()\nlet f = $\"{d}/log.txt\"\n[\"a\"; \"b\"] |> File.append f\nlet c = File.readFrom 0B f\nc.lines |> Seq.iter (fun l -> print l.line)\n[\"c\"] |> File.append f\n(File.readFrom c.next f).lines |> Seq.iter (fun l -> print l.line)\nDir.deleteAll d")
                None
             |> named [ "offset"; "path" ])
            "File.readBytes",
            (bd
                "Read a file's raw bytes, exactly as stored, without decoding or splitting into lines (File.read does both and replaces invalid characters). The whole file is loaded into memory, so it is not meant for very large files; File.readBytesAt reads a part of one."
                None
                None
             |> named [ "path" ])
            "File.readBytesAt",
            (bd
                "Read at most length bytes of a file, starting at a byte offset. Only that range is read, so a header or a slice of a very large file costs what it holds. A range that reaches past the end gives the bytes that are there, and an offset at or past the end gives none."
                (Some
                    "let d = Path.newTempDir ()\nlet f = $\"{d}/data.bin\"\n[\"hello world\"] |> File.write f\nf |> File.readBytesAt 0B 5B |> Str.fromUtf8 |> print\nFile.readBytesAt 6B 100B f |> Bytes.length |> show |> print\nDir.deleteAll d")
                None
             |> named [ "offset"; "length"; "path" ])
            "File.writeBytes",
            (bd
                "Write raw bytes to a file exactly as given (File.write instead encodes lines and ends each with LF)."
                None
                None
             |> named [ "path"; "bytes" ])
            "File.writeText",
            (bd
                "Write a string to a file exactly as it is: its UTF-8 bytes, with no line ending added. The file is replaced. Use it for text that is already whole, such as a rendered template or a `to json` result joined by hand; `File.write` takes lines and ends each with LF."
                (Some
                    "let d = Path.newTempDir ()\nFile.writeText $\"{d}/a.txt\" \"no newline\"\nFile.size $\"{d}/a.txt\" |> show |> print\nDir.deleteAll d")
                (Some "Inside a `plan` it is recorded as a `WriteText` op, the text whole.")
             |> named [ "path"; "text" ])
            "File.appendText",
            (bd
                "Append a string to a file exactly as it is, with no line ending added. Like `File.append`, each call is one append, so text from several processes does not interleave within a call. The file is created when missing."
                (Some
                    "let d = Path.newTempDir ()\nFile.appendText $\"{d}/a.txt\" \"a\"\nFile.appendText $\"{d}/a.txt\" \"b\\n\"\nFile.read $\"{d}/a.txt\" |> print\nDir.deleteAll d")
                None
             |> named [ "path"; "text" ])
            "File.sha256",
            (bd
                "The SHA-256 digest of a file's bytes, as lowercase hex (same output as sha256sum). The file is streamed, never loaded into memory whole."
                None
                None
             |> named [ "path" ])
            "File.sha1",
            (bd
                "The SHA-1 digest of a file's bytes, as lowercase hex (same output as sha1sum). The file is streamed, never loaded into memory whole. SHA-1 is broken for security; use it only where a protocol names it, and File.sha256 otherwise."
                None
                None
             |> named [ "path" ])
            "File.readSecret",
            (bd
                "Read a file's whole content as a Secret, for example a secret mounted into a container. Trailing newlines are removed."
                None
                None
             |> named [ "path" ])
            "File.write",
            (bd "Write a sequence of lines to a file, replacing its contents." None None
             |> named [ "path"; "lines" ])
            "File.writeAtomic",
            (bd
                "Write a sequence of lines by replacing the whole file at once: the content goes to a temp file in the same directory, is flushed to disk, and is then renamed over the target. Readers see either the complete old file or the complete new one, and a failed write leaves the original intact. For a symlink, the file it points to is replaced, not the link; the file's permissions and any existing BOM are kept. Because the file is a new inode, hard links are separated, open handles and tail -f keep seeing the old file, and a single-file bind mount into a container stops updating; use File.write when you need an in-place write. Inside a plan it records a WriteFileAtomic op, and apply replaces the file the same way. A FIFO refuses: use File.write."
                None
                None
             |> named [ "path"; "lines" ])
            "File.append",
            (bd
                "Append a sequence of lines, safely even when other processes append to the same file. Each call is written as a single append (O_APPEND on Unix, append-only access on Windows), so its lines stay together and intact, and no lock blocks readers. If the system writes only part of the data (disk full, a size limit), the rest is retried and another writer's data may land in between. This holds on local filesystems, including bind mounts on the same host, but not on network filesystems (nfs, smb)."
                None
                None
             |> named [ "path"; "lines" ])
            "File.mode",
            (bd
                "The path's permissions as text like rwxr-xr-x, wrapped in Some; None on Windows, which has no POSIX permissions. Like the other File.* queries it follows symlinks, so a broken link raises, naming the link. A typical use is checking for 0600 before File.readSecret: File.mode p == Some \"rw-------\"."
                (Some "File.mode \".\" |> Option.defaultValue \"none\"")
                None
             |> named [ "path" ])
            "File.isExecutable",
            (bd
                "True when the owner execute bit is set (the bit an installer sets). Simpler than checking File.mode with Str.contains \"x\". Follows symlinks like the other File.* queries; a missing path raises. Windows has no execute bit, so there the answer is based on the extension (.exe/.bat/.cmd/.com)."
                (Some "File.isExecutable \".\"")
                None
             |> named [ "path" ])

            // ---- Debug [D:debug-aids]: for the hour a script misbehaves ----
            "Debug.peek",
            (bd
                "Show a value on stderr, with the file and line of the call, and return it unchanged. It drops into the middle of a pipeline. A lazy sequence is cached first, so the look does not use it up."
                (Some "[1; 2; 3] |> Seq.map (fun n -> n * 2) |> Debug.peek |> Seq.sum")
                None
             |> named [ "value" ])
            "Debug.break",
            (bd
                "Stop the script here and open a prompt that sees every name in scope: evaluate expressions, bind names, run commands. An empty line or #continue goes on, #vars lists the names, #quit ends the script. Write it applied, Debug.break (). Without a terminal on stdin it is skipped with a note."
                (Some "Debug.break ()")
                None
             |> named [ "unit" ])
            // ---- Log [D:log-module]: STDERR always — stdout is DATA ----
            "Log.trace",
            (bd
                "Write a TRACE line to stderr. This is the most detailed level, hidden unless WEIR_LOG=trace."
                (Some "Log.trace \"entering the retry loop\"")
                None
             |> named [ "message" ])
            "Log.debug",
            (bd
                "Write a DEBUG line to stderr; hidden unless WEIR_LOG=debug (or trace). All Log functions write to stderr so stdout stays free for data; there is no option to log to stdout."
                (Some "Log.debug \"cache miss\"")
                None
             |> named [ "message" ])
            "Log.info",
            (bd
                "Write an INFO line to stderr. Shown by default; set WEIR_LOG to a level (case-insensitive) to change what is shown, or to off to silence logging."
                (Some "Log.info \"deploy starting\"")
                None
             |> named [ "message" ])
            "Log.warn",
            (bd
                "Write a WARN line to stderr. This is the highest level, shown unless WEIR_LOG=off."
                (Some "Log.warn \"lockfile missing, regenerating\"")
                None
             |> named [ "message" ])
            "Log.traceWith",
            (bd
                "Like Log.trace, but takes a function that builds the message, called only when trace logging is on. Plain Log.trace always builds its message, so use this when that is expensive."
                (Some "Log.traceWith (fun () -> \"expensive detail\")")
                None
             |> named [ "thunk" ])
            "Log.debugWith",
            (bd
                "Like Log.debug, but takes a function that builds the message, called only when debug logging is on."
                (Some "Log.debugWith (fun () -> \"expensive detail\")")
                None
             |> named [ "thunk" ])
            "Log.infoWith",
            (bd
                "Like Log.info, but takes a function that builds the message, called only when info logging is on."
                (Some "Log.infoWith (fun () -> \"expensive detail\")")
                None
             |> named [ "thunk" ])
            "Log.warnWith",
            (bd
                "Like Log.warn, but takes a function that builds the message, called only when warnings are shown."
                (Some "Log.warnWith (fun () -> \"expensive detail\")")
                None
             |> named [ "thunk" ])

            "Log.level",
            (bd
                "The log level in force, a LogLevel: Trace, Debug, Info, Warn or Off. It starts as WEIR_LOG says, or Info."
                (Some "Log.level ()")
                None
             |> named [ "unit" ])
            "Log.setLevel",
            (bd
                "Set the log level for the rest of the run, whatever WEIR_LOG said: Trace, Debug, Info, Warn or Off. The level belongs to this process; a command the script starts still reads WEIR_LOG."
                (Some "Log.setLevel Debug")
                (Some "Keep Log.level () first to put the level back afterwards.")
             |> named [ "level" ])

            // ---- Env ----
            "Env.tryGet",
            (bd "A process environment variable as an Option." (Some "Env.tryGet \"PATH\"") None
             |> named [ "name" ])
            "Env.get",
            (bd
                "A required environment variable as a string; raises naming the variable when it is unset. A set-but-empty variable gives \"\"."
                (Some "Env.get \"PATH\"")
                (Some "For a typed or multi-variable read, use Env.load.")
             |> named [ "name" ])
            "Env.getOr",
            (bd
                "An environment variable as a string, or the default when it is unset. A set-but-empty variable gives \"\", not the default."
                (Some "Env.getOr \"PORT\" \"8080\"")
                None
             |> named [ "name"; "fallback" ])
            "Env.vars", bd "Every environment variable as EnvVar records." (Some "Env.vars |> Seq.toList") None
            "Env.pair",
            (bd
                "Build one EnvVar from a name and value. A name that is empty or contains `=` is an error."
                (Some "Env.pair \"K\" \"V\"")
                None
             |> named [ "name"; "value" ])
            "Env.ofPairs",
            (bd
                "Build EnvVar records from name/value tuples. A name that is empty or contains `=` is an error."
                (Some "Env.ofPairs [(\"K\", \"V\")]")
                None
             |> named [ "pairs" ])
            "Env.fromFile",
            (bd "Read `.env` lines (`KEY=value`) as EnvVar records." None None
             |> named [ "path" ])
            "Env.load",
            bd
                "Load environment variables into a typed record. Fields can be scalars, bool, or Option."
                None
                (Some
                    "Each field reads the variable with exactly that name (case included), and the field types are checked before the script runs.")

            // ---- Args ----
            "Args.flag",
            (bd
                "True when the flag is among the script's arguments, spelled as on the command line. A short form is its own call: `Args.flag \"--clean\" || Args.flag \"-c\"`."
                (Some "Args.flag \"--verbose\"")
                None
             |> named [ "flag" ])
            "Args.value",
            (bd
                "The argument that follows an option, as an Option: `Args.value \"--out\"` is Some \"x\" for `--out x`. The option is spelled as on the command line."
                (Some "Args.value \"--out\"")
                None
             |> named [ "flag" ])
            "Args.load",
            bd
                "Parse argv into a typed record or union."
                None
                (Some
                    "The type can be a record (flags), a union (subcommands), or a record that contains a union (shared flags plus subcommands).")

            // ---- Self (per-run introspection) ----
            "Self.pid", bd "This process's id." None None
            "Self.args", bd "The command-line arguments of the script that was run. The same in every module." None None
            "Self.stdin", bd "This process's standard input, as lazy lines. The same in every module." None None
            "Self.prompt",
            (bd
                "Write a message to stderr and read one line from stdin, for interactive input. The prompt goes to stderr, so piped stdout still carries only data. Raises at end of input instead of returning an empty answer. To read the rest of stdin as a stream, use Self.stdin — both read the same input, so a line a prompt took is not seen again."
                None
                (Some "`let name = Self.prompt \"your name?\"`. In tests, pipe the answer in.")
             |> named [ "message" ])
            "Self.scriptPath",
            bd "The path of the file that contains this code; in a module, the module's own path." None None
            "Self.entryPath",
            bd "The path of the script that was run. Unlike scriptPath, it is the same in every module." None None

            // ---- Float: finite-only [D:floats] ---------------------------
            "Float.ofInt",
            (bd
                "Convert an int to a float. weir never converts between them automatically."
                (Some "Float.ofInt 3 / 2.0")
                None
             |> named [ "n" ])
            "Float.toInt",
            (bd
                "The integer part, rounding toward zero. Raises when the value is outside the 64-bit int range."
                (Some "Float.toInt 2.9")
                None
             |> named [ "f" ])
            "Float.round",
            (bd
                "Round to the nearest whole number, with halves rounded away from zero (2.5 becomes 3.0)."
                (Some "Float.round 2.5")
                None
             |> named [ "f" ])
            "Float.abs", (bd "The absolute value." (Some "Float.abs (0.0 - 1.5)") None |> named [ "f" ])
            "Float.near",
            (bd
                "True when a and b differ by at most eps. `==` compares floats exactly, so this is how to compare computed values. The tolerance comes first, so a value pipes in: `x |> Float.near 1e-9 y`."
                (Some "Float.near 1e-9 (0.1 + 0.2) 0.3")
                None
             |> named [ "eps"; "a"; "b" ])
            "Float.parse",
            (bd
                "Parse a float in the form show prints. Raises on anything else, including NaN and Infinity, because weir floats are always finite."
                (Some "Float.parse \"1.5e-3\"")
                None
             |> named [ "text" ])
            "Float.tryParse",
            (bd "Like Float.parse, but returns None instead of raising." (Some "Float.tryParse \"nope\"") None
             |> named [ "text" ])

            // ---- retry/poll option templates [D:retry-poll] --------------
            "Retry.defaults",
            bd
                "The default retry options: attempts = 5, interval = 1s, timeout = None. `retry attempts=5` is short for `retry { Retry.defaults with attempts = 5 }`."
                None
                None
            "Poll.defaults", bd "The default poll options: timeout = 1m, interval = 1s." None None
            "Http.defaults",
            bd
                "The default request: method = Get, empty url, NoAuth, no body, 30s timeout. Start from it with `Http.send { Http.defaults with url = u }`. `Http.get url` and the other method helpers return a request built from it."
                None
                None
            "Http.send",
            (bd
                "Send a request and return the response. A non-2xx status such as 404 is returned, not raised; only network failures raise. A `Json value` body is sent exactly as `to json` renders it. Auth values hold Secrets, and show masks them."
                None
                None
             |> named [ "request" ])
            "Http.get",
            (bd
                "Build a GET request for the url; nothing is sent yet. `Http.get u` is the same as `{ Http.defaults with method = Get; url = u }`. Send it with Http.send (returns the response, whatever the status) or Http.expect (returns the body, raises on failure). Set other fields with `with`: `Http.send { Http.get u with auth = Bearer t }`."
                (Some "Http.get \"http://x/y\"")
                None
             |> named [ "url" ])
            "Http.post",
            (bd "Build a Post request for the url; add a body or auth with `with`." None None
             |> named [ "url" ])
            "Http.put", (bd "Build a Put request for the url." None None |> named [ "url" ])
            "Http.delete", (bd "Build a Delete request for the url." None None |> named [ "url" ])
            "Http.patch", (bd "Build a Patch request for the url." None None |> named [ "url" ])
            "Http.head", (bd "Build a Head request for the url." None None |> named [ "url" ])
            "Http.options", (bd "Build an Options request for the url." None None |> named [ "url" ])
            "Http.query",
            (bd
                "Build a QUERY request (RFC 10008) for the url. QUERY is idempotent by definition, so wrapping it in `retry` is safe. Few servers support it yet, so expect 405."
                None
                None
             |> named [ "url" ])
            "Http.expect",
            (bd
                "Send a request and return the response body as lines. Raises on a non-2xx status; the error names the method, url and status and includes the start of the body. Use `Http.get url |> Http.expect` for a simple read; requests built with `with` work the same way. If you need to inspect an error response, use Http.send instead."
                None
                None
             |> named [ "request" ])
            "Http.stream",
            (bd
                "Send a request and return as soon as the response's headers are in, with the body still unread. Raises on a non-2xx status, as `Http.expect` does. The result is a handle: read its text with `Http.lines`. Opening and reading are separate so the open, which is finite, can sit under `|> try result` while the body may never end. For a stream the request's `timeout` bounds each wait (the connection, then the silence before each line), not the whole exchange. A handle whose lines are not taken within that `timeout` is closed."
                None
                None
             |> named [ "request" ])
            "Http.lines",
            (bd
                "The text of an open stream, one line per element, each as it arrives. Lazy and read once: it ends when the server closes the connection, and raises if the stream sits silent past the request's `timeout` or breaks off. Pipe it into an adapter to read a format: `stream |> Http.lines |> from jsonl T`."
                None
                None
             |> named [ "stream" ])
            "Http.header",
            (bd
                "The first value of a header, or None when it is missing. Takes anything with a `headers` field: a response from `Http.send`, the request a `within serve` handler receives, or a response being built. Header names match case-insensitively, as HTTP requires, so ETag and etag are the same header. For headers that can repeat (Set-Cookie), use Http.headerAll."
                None
                (Some
                    "After a send: `let r = Http.get url |> Http.send`, then `r |> Http.header \"etag\"`. In a handler: `req |> Http.header \"last-event-id\"`.")
             |> named [ "name"; "resp" ])
            "Http.headerAll",
            (bd
                "Every value of a header, in the order received, matching the name case-insensitively. Takes anything with a `headers` field, as Http.header does. Use it for headers that can repeat (Set-Cookie). Empty when the header is missing."
                None
                None
             |> named [ "name"; "resp" ])
            "Http.withQuery",
            (bd
                "Add a query string to a url. The parameters come first and the url last, so it fits a pipe: `url |> Http.withQuery [(k, v)]`. Keys and values are percent-encoded, so a space or `&` cannot break the url. (Not to be confused with `Http.query`, which builds a QUERY request.)"
                (Some "\"http://x/s\" |> Http.withQuery [(\"q\", \"a b\")]")
                None
             |> named [ "params"; "base" ])

            // ---- plan/apply [D:plan-apply]: the Plan value's members ------
            "Plan.ops",
            (bd
                "The operations recorded in a plan, in the order they were recorded, as a seq<PlanOp>. Useful for tests and inspection (`plan <block> == [WriteFile(p, c)]`); PlanOp values can be compared and shown, with Secrets masked."
                None
                None
             |> named [ "plan" ])
            "Plan.preview",
            (bd
                "A readable description of a plan's operations, one line each. Nothing has been changed yet; only Plan.apply makes the changes. Secrets are masked."
                None
                None
             |> named [ "plan" ])
            "Plan.apply",
            (bd
                "Carry out a plan's operations in the order they were recorded, using the normal functions. Stops at the first operation that fails; earlier ones stay done, since there is no rollback. Not allowed inside a `plan` block."
                None
                None
             |> named [ "plan" ])
            "Diff.of",
            (bd
                "Where two values of one type differ: a `-` line (the first value) and a `+` line (the second) per difference, each naming the path to it (.field, [index], line N of a multi-line string). No lines when they are the same. It compares structurally, a seq included, which == refuses (== takes a list); both sides are read whole, so an endless sequence never finishes. A Secret that differs is shown as ***."
                (Some "Diff.of {| name = \"ada\"; tags = [\"a\"; \"b\"] |} {| name = \"ada\"; tags = [\"a\"; \"c\"] |}")
                None
             |> named [ "expected"; "actual" ])
            "Plan.isEmpty",
            (bd "True when the plan recorded no operations, for example because the script only read things." None None
             |> named [ "plan" ])

            // ---- Size: bytes as a type [D:size] --------------------------
            "Bytes.fromBase64",
            (bd
                "Decode standard base64 (padded or unpadded) to Bytes. Raises on malformed input. Use it for binary data; Str.fromBase64 decodes to text."
                (Some "Bytes.fromBase64 \"iVBORw0KGgo=\"")
                None
             |> named [ "s" ])
            "Bytes.tryFromBase64",
            (bd
                "Like fromBase64, but returns an Option: None for malformed base64."
                (Some "Bytes.tryFromBase64 \"!!!\"")
                None
             |> named [ "s" ])
            "Bytes.toBase64",
            (bd
                "Base64 of the bytes, on one line. Use it to turn bytes into text, since print, JSON and YAML do not accept raw bytes."
                None
                None
             |> named [ "b" ])
            "Bytes.sha256",
            (bd "The SHA-256 digest of the bytes, as lowercase hex (same output as sha256sum)." None None
             |> named [ "b" ])
            "Bytes.sha1",
            (bd
                "The SHA-1 digest of the bytes, as lowercase hex (same output as sha1sum). For protocols that name SHA-1; Bytes.sha256 otherwise."
                None
                None
             |> named [ "b" ])
            "Bytes.length", (bd "The byte count as a Size." None None |> named [ "b" ])
            "Bytes.fromHex",
            (bd
                "Decode hex (upper or lower case) to Bytes. Raises on odd-length or non-hex input. Handy for crypto values such as fingerprints, moduli and EC points, which are usually written in hex."
                (Some "Bytes.fromHex \"0a1B\" |> Bytes.toHex")
                None
             |> named [ "s" ])
            "Bytes.toHex",
            (bd
                "The bytes as lowercase hex on one line (the same format sha256 uses)."
                (Some "Str.toUtf8 \"hi\" |> Bytes.toHex")
                None
             |> named [ "b" ])
            "Bytes.sub",
            (bd
                "A slice of the bytes by start index and length. Works like Str.sub, including the error when the range is out of bounds."
                (Some "Str.toUtf8 \"abcd\" |> Bytes.sub 1 2 |> Bytes.toHex")
                None
             |> named [ "start"; "len"; "b" ])
            "Bytes.hmacSha256",
            (bd
                "Compute an HMAC-SHA256 of a message with a key (key first), returned as Bytes. To use a Secret as the key, pass `Secret.reveal s |> Str.toUtf8`; revealing a Secret is always explicit."
                (Some "Bytes.hmacSha256 (Str.toUtf8 \"key\") (Str.toUtf8 \"msg\") |> Bytes.toHex")
                None
             |> named [ "key"; "msg" ])
            "Size.bytes",
            (bd "A size of n bytes. The function form of a literal like 512B." (Some "Size.bytes 512") None
             |> named [ "n" ])
            "Size.toBytes",
            (bd
                "The exact number of bytes as an int. (show truncates sizes to one decimal place.)"
                (Some "Size.toBytes 2KiB")
                None
             |> named [ "s" ])
            "Secret.of",
            (bd
                "Mark a computed string (a generated token, a derived key) as secret. show prints it as ***; only Secret.reveal gives back the plain value."
                (Some "Secret.of \"hunter2\"")
                None
             |> named [ "s" ])
            "Secret.reveal",
            (bd
                "The secret's plain value. This is the only way to get it out of a Secret, so each use (a header, a hash) is explicit and easy to find when auditing."
                (Some "Secret.reveal (Secret.of \"x\")")
                None
             |> named [ "s" ])
            "Secret.map",
            (bd
                "Transform a secret's value while keeping it secret. `Secret.map (fun t -> \"Bearer \" + t)` gives a Secret, whereas revealing and then concatenating would give a plain string."
                (Some "Secret.map (fun t -> \"Bearer \" + t) (Secret.of \"x\")")
                None
             |> named [ "f"; "s" ])
            // Color [D:tty-color]: wrap a string in an SGR colour/attribute,
            // auto-off when piped or NO_COLOR — `print (Color.green x)` colours
            // at a terminal, plain elsewhere. Nest to combine.
            "Color.red",
            (bd
                "Color the text red. No color when output is piped or NO_COLOR is set."
                (Some "print (Color.red \"error\")")
                None
             |> named [ "s" ])
            "Color.green",
            (bd
                "Color the text green. No color when output is piped or NO_COLOR is set."
                (Some "print (Color.green \"ok\")")
                None
             |> named [ "s" ])
            "Color.yellow",
            (bd
                "Color the text yellow. No color when output is piped or NO_COLOR is set."
                (Some "print (Color.yellow \"warn\")")
                None
             |> named [ "s" ])
            "Color.blue",
            (bd
                "Color the text blue. No color when output is piped or NO_COLOR is set."
                (Some "print (Color.blue \"info\")")
                None
             |> named [ "s" ])
            "Color.magenta",
            (bd
                "Color the text magenta. No color when output is piped or NO_COLOR is set."
                (Some "print (Color.magenta \"x\")")
                None
             |> named [ "s" ])
            "Color.cyan",
            (bd
                "Color the text cyan. No color when output is piped or NO_COLOR is set."
                (Some "print (Color.cyan \"x\")")
                None
             |> named [ "s" ])
            "Color.gray",
            (bd
                "Color the text gray (bright black). No color when output is piped or NO_COLOR is set."
                (Some "print (Color.gray \"muted\")")
                None
             |> named [ "s" ])
            "Color.bold",
            (bd
                "Make the text bold; combine with a color by nesting. No styling when output is piped or NO_COLOR is set."
                (Some "print (Color.bold (Color.red \"!\"))")
                None
             |> named [ "s" ])
            "Color.dim",
            (bd
                "Make the text dim. No styling when output is piped or NO_COLOR is set."
                (Some "print (Color.dim \"note\")")
                None
             |> named [ "s" ])
            "Color.underline",
            (bd
                "Underline the text. No styling when output is piped or NO_COLOR is set."
                (Some "print (Color.underline \"link\")")
                None
             |> named [ "s" ])
            "Color.sgr",
            (bd
                "Style the text with a raw terminal escape code, for 256-color (`38;5;208`) or truecolor (`38;2;r;g;b`). No styling when output is piped or NO_COLOR is set."
                (Some "print (Color.sgr \"38;5;208\" \"orange\")")
                None
             |> named [ "code"; "s" ])
            "Term.width",
            (bd
                "The terminal width in columns, read each time it is called, so resizes are picked up. Returns 80 instead of raising when there is no terminal (output piped or redirected). Use it to size output, like `tput cols`."
                (Some "print (show (Term.width ()))")
                None
             |> named [ "()" ])
            "Term.setTitle",
            (bd
                "Set the terminal window title. Control characters, escape sequences and bidi controls in the text are dropped, and it is cut to 256 characters. Does nothing when there is no terminal (output piped or redirected). Call it from the init.weir prompt function to keep the title current."
                (Some "Term.setTitle $\"weir: {pwd |> Path.fileName}\"")
                None
             |> named [ "text" ])
            "Size.parse",
            (bd
                "Parse a size. Binary units are powers of 1024 (1.5MiB); SI units are powers of 10 (1MB is 10^6 bytes); B means bytes. Raises if the value is not a whole number of bytes."
                (Some "Size.parse \"1.5MiB\"")
                None
             |> named [ "text" ])
            "Size.tryParse",
            (bd "Like Size.parse, but returns None instead of raising." (Some "Size.tryParse \"nope\"") None
             |> named [ "text" ])

            // ---- Duration: time as a type [D:duration] -------------------
            "Duration.ms",
            (bd "A duration of n milliseconds. The function form of a literal like 500ms." (Some "Duration.ms 500") None
             |> named [ "n" ])
            "Duration.s", (bd "A duration of n seconds." (Some "Duration.s 30") None |> named [ "n" ])
            "Duration.m", (bd "A duration of n minutes." (Some "Duration.m 5") None |> named [ "n" ])
            "Duration.h", (bd "A duration of n hours." (Some "Duration.h 2") None |> named [ "n" ])
            "Duration.toMillis",
            (bd
                "The total milliseconds as an int, for example for ratios or JSON fields."
                (Some "Duration.toMillis 2m")
                None
             |> named [ "d" ])
            "Duration.toSeconds",
            (bd
                "The total seconds as a float, without losing precision (2500ms is 2.5)."
                (Some "Duration.toSeconds 2500ms")
                None
             |> named [ "d" ])
            "Duration.parse",
            (bd
                "Parse a duration in the form show prints, such as 1h30m, 2.5s or 500ms. Raises on anything else, including values finer than a millisecond."
                (Some "Duration.parse \"1h30m\"")
                None
             |> named [ "text" ])
            "Duration.tryParse",
            (bd
                "Like Duration.parse, but returns None instead of raising."
                (Some "Duration.tryParse \"not-a-duration\"")
                None
             |> named [ "text" ])
            "Duration.measure",
            (bd
                "Run the function and return its result with the time it took, in whole milliseconds on a monotonic clock (a wall-clock step does not skew it)."
                (Some "Duration.measure (fun () -> Duration.sleep 20ms)")
                (Some
                    "It times what the function does. A command capture is lazy, so `fun () -> $(make)` returns at once with the command not yet run: end it with `| text`, `| complete` or `|> Seq.toList` to time the run.")
             |> named [ "f" ])
            "Duration.sleep",
            (bd
                "Pause for the duration. Zero returns immediately; a negative duration raises. The OS timer resolution (about 15ms on Windows, 1ms on Linux) means a short sleep may last longer than asked, never shorter. It is called Duration.sleep so that plain `sleep` still runs the system command."
                (Some "Duration.sleep 10ms")
                None
             |> named [ "d" ])

            // ---- boundary forms: adapters between text and typed data ----
            "from json",
            bd
                "Parse one JSON document, which may span several lines (so a pretty-printed HTTP body can be piped straight in), into the type named after it: a declared record, an inline one (`{| n: int |}`), a `Map<string, T>`, or `list<T>` of those for a document that is an array. A field can be a scalar, a record, a seq or a list, a `Map<string, T>`, a tagged union, a `DNode`, or an Option of one; a missing key or null becomes None, and a missing or null seq, mapping or Map field reads as empty. A value that does not fit is refused naming its line and field path."
                (Some "[\"[{\\\"n\\\": 1}, {\\\"n\\\": 2}]\"] |> from json list<{| n: int |}>")
                (Some "Use it as a pipe stage: `resp.body |> from json Config`.")
            "from jsonl",
            bd
                "Parse JSON lines (NDJSON, one document per line, as `to jsonl` writes) into declared records. A refusal names the line (the element's position, blank ones counted) and the field path."
                None
                (Some "Use it as a pipe stage: `xs |> from jsonl Config`.")
            "to json",
            bd
                "Write one value as a single-line JSON document. A record becomes an object and a seq becomes an array (the whole seq is read first). A None field is left out, so from json reads it back as None."
                None
                (Some "Use it as a pipe stage: `payload |> to json`.")
            "to jsonl",
            bd
                "Write a sequence as JSON lines (NDJSON, one document per element, as `from jsonl` reads), lazily."
                None
                (Some "Use it as a pipe stage: `xs |> to jsonl`.")
            "from yaml",
            bd
                "Parse one YAML document into a declared record, or into `list<T>` when the document is a sequence. Supports a strict subset: block mappings and sequences, scalars and # comments. Fields can be scalars, nested records, seqs and lists, seq<string * _> for mappings, and Option (a missing key or null becomes None). Anchors, tags and flow style are rejected; an empty `[]` or `{}` is read."
                None
                (Some
                    "Use it as a pipe stage: `lines |> from yaml Deployment` gives one Deployment. `lines |> from yaml stream Deployment` reads every document of a stream separated by `---` and gives a seq<Deployment>.")
            "to yaml",
            bd
                "Write one value as a YAML document. A record becomes a mapping, a seq a sequence, and a seq of pairs a mapping. `to yaml stream` writes one document per element, separated by `---`. A None field is left out; strings that YAML could misread as another type (no, 007, 1e5) are quoted."
                None
                (Some "Use it as a pipe stage: `deployment |> to yaml`.")
            "from toml",
            bd
                "Parse one TOML document (TOML 1.1, so every 1.0 file too) into a declared record, the same way `from yaml` does: nested records for tables, seqs for arrays and arrays of tables, Option for a key that may be missing, [<Wire \"key\">] for a key that is not a weir name (`current-context`, `requires-python`). Duplicate keys and redefined tables are errors, with the line. A date or time is read as its text; an offset date-time can be read into an Instant field with [<Iso8601>]. Reading only; there is no `to toml`."
                None
                (Some "Use it as a pipe stage: `File.read \"Cargo.toml\" |> from toml Cargo`.")
            "from node",
            bd
                "Read a `DNode` into a declared record, the same way `from yaml` does: nested records for maps, seqs for sequences, Option for a key that may be missing, [<Wire \"key\">] for a key that differs from its field, a tagged union by its tag. The node can come from `Yaml.parse` or be built in a script, so a function that turns any text into nodes gets typed reading for free. An error names the field path. One node gives one value; map it over many."
                None
                (Some "Use it as a pipe stage: `DMap [(\"n\", DInt 1)] |> from node Tick`.")
            "from xml",
            bd
                "Parse one XML document (a .csproj, .slnx or any XML) into a declared record. The root element is the record, and each field matches a child element by local name (a default xmlns is ignored). Use [<Attr>] to read an attribute, [<Elem \"X\">] for a repeated child, and a nested record for a child element. All values are text: fields are string, Option<string>, a record, or a seq of these, so declare a number as string and convert it with Int.parse. Reading only; there is no `to xml`."
                None
                (Some "Use it as a pipe stage: `File.read \"App.csproj\" |> from xml Proj`.")
            "from table",
            bd
                "Parse column-aligned tool output (a header row followed by aligned rows) into declared records, giving a seq<T>. Columns are cut at the header positions, not at every space, so a value with spaces (`Up 2 hours`) stays whole; headers are separated by 2 or more spaces (`CONTAINER ID` is one column). Fields match headers by their letters and digits, ignoring case (`podTemplateHash` matches `POD-TEMPLATE-HASH`); `[<Wire \"HEADER\">]` matches a header exactly. Cells are trimmed and converted to the field type (string, int, float, bool); for an Option field, an empty or `<none>` cell becomes None. Extra columns and blank lines are ignored, and errors report the line and column. Reading only; there is no `to table`."
                None
                (Some "Use it as a pipe stage on a tool's table output: `… |> from table Pod`.")
            "from csv",
            bd
                "Parse comma-separated values (RFC 4180) into declared records, giving a seq<T>. The first record is the header, and each field reads the column named for it: a header with spaces or symbols matches a field by its letters and digits (`Order ID` reads into orderId), or exactly through [<Wire \"…\">]. A cell may be quoted, and a quoted cell can hold commas, quotes (written \"\") and line breaks. Cells are string, int, float, bool or Uuid, an Instant, Duration or Size carrying its wire attribute, or Option of one of those: an empty cell is None for an Option and \"\" for a string. A column no field names is ignored; a field with no column must be an Option. A record with the wrong number of cells, or a cell that does not parse, raises naming the line and the column."
                None
                (Some
                    "Use it as a pipe stage: `File.read \"orders.csv\" |> from csv Order`. `#infer … |> from csv as Order` drafts the record from a sample.")
            "to csv",
            bd
                "Write a sequence of records as comma-separated values (RFC 4180), lazily: a header row, then one record per element, with the columns in the order the type declares its fields. A cell holding a comma, a quote, a line break or outer spaces is quoted; None is an empty cell."
                None
                (Some "Use it as a pipe stage: `orders |> to csv |> File.write \"orders.csv\"`.")
            "Yaml.parse",
            (bd
                "Parse one YAML document (the same strict subset) into a DNode without a declared type. Every key is kept, including ones `from yaml T` would drop. Scalar types follow the same rules as in a `yaml` block: unquoted true/3/1.5 become DBool/DInt/DFloat, quoted or block scalars become DStr, and empty values become DNull."
                (Some "[\"replicas: 3\"] |> Yaml.parse")
                None
             |> named [ "lines" ])
            "Yaml.plain",
            (bd
                "The node a piece of text is when nothing says its type, read as an unquoted YAML scalar is: \"80\" is a DInt, \"0.5\" a DFloat, \"true\" a DBool and anything else a DStr. For a function that splits text into keys and values and leaves the typing to `from node T`: a field declared `int` takes \"80\", a field declared `string` takes it too, as its text. Empty text is an empty string."
                (Some "Yaml.plain \"80\"")
                None
             |> named [ "text" ])
            "Yaml.merge",
            (bd
                "Apply a `yaml patch` block to a document. The patch's structure says where each change goes: mappings are merged recursively; sequence items are appended if missing, or updated/removed by the key given with `by=<key>`; scalars are replaced; `$-` removes a key or a matching item. The order of entries does not matter and applying a patch twice changes nothing more. Write the result with `to yaml`."
                None
                (Some
                    "Define the patch with `let p = yaml patch by=name` and indented patch lines, then run `File.read f |> Yaml.parse |> Yaml.merge p |> to yaml |> File.write f`.")
             |> named [ "patch"; "doc" ])
            "Yaml.inferShape",
            (bd
                "Generate draft `type` declarations from a YAML sample and return them as text; this is what `#infer` uses. The top record is named Root and nested records are named automatically. Array elements are merged, and a key missing from some elements becomes an Option. An object used as a dictionary (values of one shape with mostly non-identifier keys, different keys in sibling objects, or an empty {}) becomes seq<string * _>. Notes are added as `//` lines. The draft only covers what the sample contains, so review and edit it. This runs on a sample at runtime; it does not affect type checking."
                (Some "let sample = <<<\n    name: web\n    port: 8080\nprint (Yaml.inferShape sample)")
                (Some
                    "Like `weir schema add`, this turns outside data into a type declaration you paste into your script and own; it does not change how `check` or `from yaml` behave.")
             |> named [ "lines" ])
            "Json.inferShape",
            (bd
                "Generate draft `type` declarations from a JSON sample and return them as text; this is what `#infer` uses. The top record is named Root; nested records are named after their field, with array element types in the singular. Array elements are merged, and a key missing from some elements becomes an Option. An object used as a dictionary (values of one shape with mostly non-identifier keys, different keys in sibling objects, or an empty {}) becomes seq<string * _>. Notes are added as `//` lines. The draft only covers what the sample contains, so review and edit it. This runs on a sample at runtime; it does not affect type checking."
                (Some "print (Json.inferShape [\"{\\\"id\\\": 1, \\\"name\\\": \\\"x\\\"}\"])")
                (Some
                    "Like `weir schema add`, this turns outside data into a type declaration you paste into your script and own; it does not change how `check` or `from json` behave.")
             |> named [ "lines" ])
            "Table.inferShape",
            (bd
                "Generate a draft row `type` declaration from a sample of column-aligned output and return it as text; this is what `#infer … from table` uses. Each column's type comes from its values: int if all are ints, otherwise float or bool if they all fit, otherwise string; a column with empty or `<none>` cells becomes an Option, with a note. Headers become field names, with `[<Wire>]` added when the original header cannot be recovered from the name. A note says the result is read as seq<Root>. Review and edit the draft. This runs on a sample at runtime; it does not affect type checking."
                (Some "print (Table.inferShape [\"NAME   RESTARTS\"; \"web-1  0\"])")
                (Some
                    "Like `weir schema add`, this turns outside data into a type declaration you paste into your script and own; it does not change how `check` or `from table` behave.")
             |> named [ "lines" ])
            "Table.render",
            (bd
                "Format a seq of records of the same type as aligned table lines for `print`, with a bold header and the same layout the REPL uses. It is for display only: there is no `to table`, and a table cannot be read back reliably, so use `to json` or `to yaml` to exchange data. The table is fitted to the terminal width, and not limited when piped. A seq of non-records is an error that points at the location."
                (Some "ls |> Table.render |> Seq.iter print")
                None
             |> named [ "rows" ])

            // ---- reifiers: a `|` stage that turns a command's run into a value
            // [D:exit-reifiers] [D:reifier-term].
            // Surface names; the typed tree carries the un-typeable |completed
            // key (+ Env/In twins), mapped back by reifierSurface below. ----
            "complete",
            bd
                "Run the command (or pipeline) and capture everything as a `Completed` record: ok (exitCode == 0), its exit code, stdout and stderr. A nonzero exit does not raise."
                None
                (Some
                    "Use it when you need the exit code and the output together: `let r = git push | complete`, then `if r.ok then …` or read `r.exitCode`, `r.stdout`, `r.stderr`.")
            "succeeds",
            bd
                "Run the command and return true if it exited 0. Its output is discarded."
                None
                (Some "Use it in a condition: `if git diff --quiet | succeeds then …`.")
            "orFail",
            bd
                "Stop with a message if it didn't work. After a command, `<command> | orFail \"msg\"` runs it with its output streaming to the terminal; if it exits nonzero, it raises with your message and the exit code. After an expression, `<expr> |> orFail` is the inverse of `|> try`: `Ok v` and `Some v` give `v`, `Error msg` raises `msg`, and `None` raises `orFail: no value (None)`. With a message, `|> orFail \"msg\"` raises `msg: <error>` for an Error and `msg` for None."
                (Some "Map.tryGet \"port\" (Map.ofPairs [(\"port\", \"8080\")]) |> orFail \"no port\"")
                (Some
                    "Use it to stop the script when a command fails: `make test | orFail \"tests failed\"`. The raise is an ordinary one: `|> try` catches it.")
            "exitCode",
            bd
                "Run the command with its output streaming to the terminal and return its exit code as an int. It never raises."
                None
                (Some
                    "Bind or match the result, as in `let rc = make test | exitCode`. Using it as a bare statement is an error, because the code would be thrown away.")
            "exec",
            bd
                "Replace weir's process with the command (execve), so it never returns. The program keeps weir's process id, which means a container entrypoint receives signals directly. It cannot take piped stdin."
                None
                (Some
                    "Like `fail` and `exit`, it ends the script, so it fits in any branch, whatever type the other branches have.")
            "line",
            bd
                "Run a one-value command and return its single line of output as a trimmed string — for tools like `git rev-parse HEAD` or `az … -o tsv`. Raises on a nonzero exit, or when the output is not exactly one line."
                None
                (Some
                    "For several lines use `| text` (one string), or bind the command itself (a seq<string>, one element per line).")
            "text",
            bd
                "Run the command and return its whole output as one string: lines joined with newlines, trailing blank lines dropped (like bash's `$(…)`). Raises on a nonzero exit."
                None
                (Some "To keep the exit code instead of raising, use `| complete`.")
            "bytes",
            bd
                "Run the command and return its output as Bytes, exactly as the program wrote it — nothing is decoded as text or split into lines. For a binary or encoding-sensitive result small enough to hold in memory: a digest, a key, an image. Raises on a nonzero exit."
                None
                (Some "A large output belongs in a file: `<command> > path`. For text use `| text` or `| line`.")
            "Completed",
            bd
                "A finished command: ok, exitCode, stdout, stderr, elapsed. ok is exitCode == 0; elapsed is the time from starting the command to its exit with the output captured, in whole milliseconds on a monotonic clock; a tool whose nonzero codes mean something (grep's 1) reads the code. You get one from `| complete`, and only from there: it is a receipt of a run, so a literal or `{ r with … }` is refused."
                None
                None
            "FileRow",
            bd
                "A directory entry, as returned by `ls`. Fields: name; kind (Regular, Directory or Symlink); target (Some link target for a symlink, None otherwise; no File.* function gives you this); size (0 B for a directory); modified (the last-write time as an Instant, which does not change after you read it; tables show it as relative time, show prints ISO); hidden; and path. `ls` lists files and subdirectories sorted by name, case-sensitively with uppercase first, regardless of locale. Use name for matching and display and path when calling File.* functions. Less common details are separate functions rather than fields, such as File.mode for permissions."
                None
                None
            "EnvVar",
            bd
                "A name/value environment pair. From `Env.vars`, `Env.pair`, `Env.ofPairs` and `Env.fromFile`; `within env` takes a seq of them."
                None
                None
            "Raised",
            bd
                "What `e |> try located` carries when e raised: message, the error text; at, where it was raised; callers, the calls that led there, innermost first. A helper that reports failures picks the first position outside its own file."
                None
                None
            "RaisedAt",
            bd
                "A place in a script: file (the full path), line and col. In a session with no script file (weir -e, the REPL) the file is empty and the numbers are 0."
                None
                None
            "FileLine",
            bd
                "One line of a File.readFrom chunk: line, its text, and end, the byte offset just past it. An end is a valid offset for File.readFrom, so a reader can resume after any line."
                None
                None
            "FileChunk",
            bd
                "What File.readFrom returns: lines, the complete lines read (each a FileLine), and next, the byte offset just past the last one (the offset you started from when there were none). Pass next to the following File.readFrom."
                None
                None
            "FileKind",
            bd
                "What a FileRow's kind says an entry is: Regular, Directory or Symlink. Compare with `f.kind == Directory`."
                None
                None
            "LogLevel",
            bd
                "A log level: Trace, Debug, Info, Warn or Off, from the most detail to none. `Log.setLevel` takes one and `Log.level ()` gives the one in force. As an `Env.load` field it reads its name in any letter case."
                None
                None
            "Option",
            bd
                "A value that may be absent: Some value or None. `Option.defaultValue` unwraps with a fallback and `|> orFail` raises on None. json and yaml read a missing or null field as None, and `to json` omits it."
                None
                None
            "Result",
            bd
                "Ok value or Error message, what `e |> try result` gives. `|> orFail` turns an Error back into a raise; `Result.defaultValue` unwraps with a fallback."
                None
                None
            "Retry",
            bd
                "retry's options: attempts (default 5), interval, the wait between attempts (default 1s), and timeout, an optional ceiling on the whole retry (default None). `retry attempts=3 interval=10s` sets them; `Retry.defaults` is the record."
                None
                None
            "Poll",
            bd
                "poll's options: timeout (default 1m) and interval between checks (default 1s). `poll timeout=5m interval=10s` sets them; `Poll.defaults` is the record."
                None
                None
            "Repeat",
            bd
                "repeat's options: interval between runs (required) and timeout, an optional ceiling (default None). `repeat interval=1s` sets them."
                None
                None
            "DNode",
            bd
                "A data node of any shape: DStr, DInt, DFloat, DBool, DNull, DSeq or DMap (keys in document order). `Yaml.parse` reads one, a `DNode` field holds a subtree whole, and `to yaml` writes it back."
                None
                None
            "UuidNamespaces",
            bd
                "The standard namespaces for name-based ids: dns, url, oid and x500, as in `Uuid.v5 Uuid.ns.dns \"example.com\"`."
                None
                None
            "PromptStatus",
            bd
                "What a REPL prompt function gets about the last entry: ok, exitCode (a failed command's exit code, None otherwise) and elapsed (how long the entry took). Give `prompt` in init.weir as a `PromptStatus -> string` function."
                None
                None
            "HttpMethod",
            bd
                "An HTTP verb: Get, Post, Put, Delete, Patch, Head, Options, Query, or Other of string for any other. A request's method; `within serve` hands a handler the verb it received, unknown ones as Other."
                None
                None
            "HttpAuth",
            bd
                "How a request sends credentials: NoAuth, Bearer of a Secret token, or Basic of a user name and a Secret password (Basic does the base64). Set it as a request's auth; `show` masks the secret."
                None
                None
            "ServerEvent",
            bd
                "One server-sent event for `Reply.events`: its id (what a reconnecting client sends back as `Last-Event-ID`; one line, empty for none) and its data."
                None
                None
            "HttpBody",
            bd
                "A request or response body: NoBody, RawJson of rendered lines (sent with application/json; `Json value` builds one from any value `to json` takes), Text of a string, Form of key/value pairs (percent-encoded), or, in a `within serve` response, Lines of a seq, sent as plain lines while it is produced, or Events of a seq of ServerEvent, sent as server-sent events."
                None
                None
            "HttpRequest",
            bd
                "What `Http.send` sends: method, url, auth, headers (pairs), secretHeaders (credential headers, masked in output), body, timeout (default 30s), insecure (skip TLS verification for this request) and publicOnly (connect to public addresses only, at every redirect too). Build one with `Http.get u`, `Http.post u` and friends, or `{ Http.defaults with … }`."
                None
                None
            "HttpResponse",
            bd
                "What `Http.send` returns: status, headers (one pair per received header line) and body (lines). A non-2xx status is data, not an error; read a header with `Http.header`. Only `Http.send` makes one."
                None
                None
            "HttpStream",
            bd
                "An open response from `Http.stream`: its status and headers, and an id naming the connection. Its body is not here; `Http.lines` reads it, once."
                None
                None
            "HttpServerRequest",
            bd
                "What a `within serve` handler receives: method, path, query (the raw string without the leading ?), headers (pairs in arrival order; compare names case-insensitively) and body (the request text). The server makes them; a test builds one from `Server.request`."
                None
                None
            "HttpServerResponse",
            bd
                "What a `within serve` handler returns: status, headers (pairs) and body, an HttpBody, Stream included. A Json body sets Content-Type itself."
                None
                None
            "ServerBind",
            bd
                "Where `within serve` listens: `loopback`, `any` or an IP address. A validated type: `ServerBind.create \"any\"` raises on anything else, and a ServerBind field read by `Env.load`, `Args.load` or `from json` is checked as it is read. `Server.loopback` and `Server.any` are the two words as values."
                None
                None
            "ServerConfig",
            bd
                "`within serve`'s settings: bind (a ServerBind, where to listen: `Server.loopback` for 127.0.0.1 and ::1, where only the loopback names are accepted as Host; `Server.any` for every interface; or `ServerBind.create` of one IP address), port (Some n for that port, None for a free one the kernel picks), maxConcurrent (handlers at once; the rest queue), maxQueued (how many may queue; past it the answer is 503), bodyTimeout (how long a request body may take to arrive), maxBody (the largest request body accepted) and handler (the function from a request to its response). `Server.defaults` holds the default for each."
                None
                None
            "PlanOp",
            bd
                "One change a `plan` block captured instead of performing: WriteFile, WriteFileAtomic, WriteText, DeleteFile, Copy, Move, CopyDir, MoveDir, MakeDir, DeleteDir, DeleteTree or HttpSend. `Plan.ops` lists them; `Plan.apply` performs them in order."
                None
                None
         ]

         /// the boundary adapters a direction supports, derived from the doc keys
         /// (`from json` / `to yaml` …) [D:form-word-hover] — the one source the
         /// adapters' own hovers already read, so the `from`/`to` discovery hover,
         /// the completion, and the colorizer cannot drift from it. `dir` is
         /// "from" or "to". Map is key-sorted, so the order is stable.
         /// the attribute registry's user-facing docs [D:lsp-typename] — one
         /// line per name, shown on hover inside `[<…>]`. Keyed by the bare
         /// name; the checker owns validation, this owns the explanation.
         |> keepsKindNotes)

/// the infix operators and the words other languages spell them with
/// [D:weir-doc]: what `weir doc` answers for a name that is no member, no
/// type and no form. Precedence runs loosest to tightest down the
/// `operators` table; every operator is left-associative.
let operatorDocs: Map<string, string> =
    let table =
        [
            "|>  >>", "pipe-apply, composition (loosest)"
            "||", "boolean or"
            "&&", "boolean and"
            "==  <>  <  <=  >  >=", "equality and comparison"
            "+  -", "additive"
            "*  /  %", "multiplicative (tightest)"
        ]
        |> List.map (fun (ops, what) -> $"  {ops.PadRight 22}{what}")
        |> String.concat "\n"

    let cmp (op: string) (what: string) =
        op,
        $"`a {op} b` — {what}, a bool. Both sides have one type, and it orders: numbers, strings, Duration, Size, Instant, or a type whose members carry `[<Ord n>]`."

    Map.ofList [
        "operators",
        "The infix operators, loosest to tightest; all are left-associative:\n"
        + table
        + "\n\nA minus directly before a value negates it (`2 * -3`). `|` is not here: it is the command pipe.\nweir doc '<operator>' shows one."
        "|>",
        "`x |> f` — pipe-apply: `f x`. It shares the loosest level with `>>`, so `xs |> f >> g` is `(xs |> f) >> g`; write `xs |> (f >> g)`. When the right side is a program, the pipe is `|`."
        ">>", "`f >> g` — composition, left to right: `fun x -> g (f x)`. There is no `<<` and no `<|`."
        "||",
        "`a || b` — boolean or, in an expression. On a command line `||` is refused: chain commands with `cmd | or <rest>`."
        "&&",
        "`a && b` — boolean and, in an expression; it binds tighter than `||`. On a command line `&&` is not the chain: write `cmd | and <rest>`."
        "==", "`a == b` — equality, a bool. `=` is not equality: it binds in `let` and in record fields."
        "<>", "`a <> b` — inequality, a bool. `!=` is not weir."
        cmp "<" "less than"
        cmp "<=" "less than or equal"
        cmp ">" "greater than"
        cmp ">=" "greater than or equal"
        "+",
        "`a + b` — addition: int, float, Duration, Size, and it joins two strings. Both sides have one type; an int beside a float is wrapped with `Float.ofInt`."
        "-", "`a - b` — subtraction: int, float, Duration, Size. Directly before a value it negates: `2 * -3`."
        "*", "`a * b` — multiplication: int and float; a Duration or a Size times an int."
        "/", "`a / b` — division: int (whole) and float; a Duration or a Size by an int."
        "%", "`a % b` — integer remainder, with the sign of the left side. Floats are refused."
        "=", "`=` binds: `let x = 1`, `{ name = \"a\" }`. Equality is `==`."
        "!=", "`!=` is not weir: inequality is `<>`."
        "!", "`!` is not weir: negation is the word `not`."
        "|",
        "`|` is the command pipe: `git log | grep x` feeds a program, and the reifiers end a command (`cmd | text`, `cmd | complete`). To apply a weir function, pipe with `|>`."
        "<<<",
        "`<<<` at the end of a line starts a text block (a heredoc): the indented lines below it are the text, a `list<string>` with one element per line, and everything in them is literal. `$<<<` fills `{expr}` holes as `$\"…\"` does; `$$<<<` fills `$name` and `${expr}` and leaves braces alone."
    ]

/// the types a script writes without declaring them [D:weir-doc]
let primitiveDocs: Map<string, string> =
    Map.ofList [
        "int", "A whole number, 64 bits: `42`, `-7`. An int beside a float is wrapped with `Float.ofInt`."
        "float",
        "A number with a fraction: `1.5`. Always finite — no infinity, no NaN — so `==` compares it as it does any number."
        "string",
        "Text: `\"plain\"`, `$\"with {holes}\"`, `@\"verbatim\\path\"`. The escapes are `\\\"`, `\\\\`, `\\n`, `\\t`, `\\e`, `\\u{…}`. Its members are the `Str` module; lengths and positions count code points."
        "bool", "`true` or `false`. The operators are `&&`, `||` and the word `not`."
        "unit",
        "The value `()`: what a statement that only acts returns. Every statement that is not a command line is unit."
        "list",
        "`list<T>` — a sequence in memory: `[1; 2; 3]` is a `list<int>`, `[a..b]` a range, and it is what `Seq.toList` and the decoders give. A list compares with `==` and orders element by element. A `Seq` function runs at once over a list and gives a list back. There is no array type. Its members are the `Seq` module."
        "seq",
        "`seq<T>` — a sequence that may be lazy: a command's lines, `Path.glob`, `Seq.range`. Each read may run it again; `Seq.toList` makes it a list. A list is accepted wherever a seq is, and a `Seq` function over a seq stays lazy. Its members are the `Seq` module."
        "Regex",
        "A pattern in a `match` arm: `| Regex @\"(\\w+)=(\\d+)\" (key, count) -> …` matches a string and binds one name per group. A binder may carry a type, read as that type's `parse`: `(count: int, wait: Duration)`. A group that does not read raises naming the group; `(port: Result<int, string>)` takes the failure as data."
    ]

let attrDocs: Map<string, string> =
    Map.ofList [
        "Short", "[<Short \"c\">] — the flag's one-character short form (Args.load); overrides the derived letter"
        "NoShort", "[<NoShort>] — suppress this flag's short form (Args.load)"
        "Positional",
        "[<Positional>] — an operand, not a flag: the one operand of an Args.load record (its type is its arity: T one, Option<T> zero or one, seq<T> any number), or a tool's operand in a command signature"
        "Default", "[<Default v>] — the value used when the flag/env var is absent (Args.load/Env.load)"
        "Wire",
        "[<Wire \"key\">] — the field's (or tagged case's) wire key, when it differs from the weir name (json/yaml/env)"
        "Tag",
        "[<Tag \"field\">] — marks a union as wire-tagged: the named field discriminates the case at the json/yaml boundary"
        "Other",
        "[<Other>] — the open-world fallback case: wire tags matching no declared case land here (carries the raw tag as a string, or nothing)"
        "Ord",
        "[<Ord n>] — a position in the type's ordering key, on a record field or a union case: the type then sorts, min/max-es, keys sortBy and compares with < > <= >= by its numbered members in ascending n (a union by case position, then payload). Unnumbered record fields take no part: two values equal on the key but different elsewhere are neither < nor > nor ==; Seq.sort keeps their input order, min/max return the first"
        "Iso8601", "[<Iso8601>] — an Instant field crosses json/yaml as an ISO 8601 string"
        "EpochMillis", "[<EpochMillis>] — an Instant field crosses json/yaml as integer epoch milliseconds"
        "EpochSeconds",
        "[<EpochSeconds>] — an Instant field crosses json/yaml as integer epoch seconds (a sub-second value raises on write)"
        "Millis", "[<Millis>] — a Duration field crosses json/yaml as integer milliseconds"
        "Seconds",
        "[<Seconds>] — a Duration field crosses json/yaml as integer seconds (a sub-second value raises on write)"
        "ByteCount", "[<ByteCount>] — a Size field crosses json/yaml as an integer byte count"
        "Attr",
        "[<Attr>] / [<Attr \"Name\">] — read this field from an XML attribute (from xml), named like the field unless given"
        "Elem", "[<Elem \"Child\">] — the repeated child element a seq field reads (from xml)"
    ]

let adapterNames (dir: string) : string list =
    builtinDocs.Value
    |> Map.toList
    |> List.choose (fun (k, _) ->
        if k.StartsWith(dir + " ") then
            Some(k.Substring(dir.Length + 1))
        else
            None)
    |> List.distinct

/// every adapter word in either direction — the colorizer's membership
/// test (it has no direction context, only "is this word an adapter")
let allAdapterNames: Set<string> =
    Set.union (Set.ofList (adapterNames "from")) (Set.ofList (adapterNames "to"))

/// map a reifier's internal key (|completed, |completedEnv, |completedIn,
/// and the succeeded/orFailed/exitCoded families) back to the surface
/// name a user wrote, so hover keys the doc [D:builtin-docs].
let reifierSurface (name: string) : string option = Ast.reifierOfVar name

/// the hover/completion text: summary, then example, then pointer — each
/// on its own line, in the order half 1 renders after the type.
/// `tintCode` is the caller's tint for the Example — an example is weir
/// CODE, so the REPL's tty render passes its own input colorizer
/// [D:help-tint] (Script compiles after this file, hence the seam); id
/// keeps today's bytes (hover, piped, --repl-doc).
let renderBuiltinDocWith (tintCode: string -> string) (d: BuiltinDoc) : string =
    [ Some d.Summary; d.Example |> Option.map tintCode; d.Pointer ]
    |> List.choose id
    |> String.concat "\n"

let renderBuiltinDoc (d: BuiltinDoc) : string = renderBuiltinDocWith id d

// ---- module blurbs [D:help-glance] -----------------------------------
// One terse line per module for the bare-#help glance and the #find
// candidate lines — builtinDocs' sibling, same out-of-band posture.
// Completeness is unit-pinned two ways against typeEnv.Modules (the
// gen-lexical pattern): a new module without a blurb fails loud, and a
// blurb for a retired module fails too.
let moduleBlurbs: Map<string, string> =
    // each module's line in the one table [D:module-table]
    Modules.rows |> List.map (fun r -> r.Name, r.Blurb) |> Map.ofList

// the allowlist [D:bare-allowlist]: only these modules contribute
// bare aliases to the REPL. An allowlist, not a blocklist: a blocklist
// made every new module unsafe by default, one hot-path-named member
// away from a collision (Secret.map stole bare `map`; Http.head stole
// `head`). Widening this set is a deliberate act with a recorded
// reason, never a side effect of adding a module.
let bareAliasModules: Set<string> = Set [ "Seq"; "Str" ]

// the bare-member rule [D:bare-partition]: unambiguous means bare — a
// member is bare iff its name has exactly one home among the
// allowlisted modules; a two-home name is qualified-only on both sides
// (a bare slot holds one value: Map.ofList silently resolved `contains`
// to Str's and the Seq hot path errored with "expected string" — the
// derivation makes that accident structurally unrepeatable). The
// curation is bareAliasModules plus the pinned collision set: a new
// collision demotes a bare name, so the gate fails until someone
// decides.
// The derivation is factored over the table so the property is
// pinnable: a non-allowlisted module with a `map`/`head` member must
// contribute nothing, and a colliding name must vanish from the set.
let private singleHomed (table: (string * (string * Ty * Value) list) list) =
    let allowed = table |> List.filter (fun (m, _) -> bareAliasModules.Contains m)

    let count =
        allowed
        |> List.collect (fun (_, members) -> members |> List.map (fun (n, _, _) -> n))
        |> List.countBy id
        |> Map.ofList

    allowed, (fun n -> count[n] = 1)

let bareEntriesOf (table: (string * (string * Ty * Value) list) list) : (string * Ty * Value) list =
    let allowed, isSingle = singleHomed table
    allowed |> List.collect snd |> List.filter (fun (n, _, _) -> isSingle n)

let private bareEntries: (string * Ty * Value) list = bareEntriesOf moduleTable

let private failImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VStr msg -> failwith msg
        | v -> unreachable $"the checker rejects 'fail' on {formatValue v}")

let private printerrImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items ->
            writeLinesTo System.Console.Error items
            VUnit
        | (VStr _ | VInt _ | VFloat _ | VBool _ | VUuid _) as scalar ->
            // the print rule on stderr [D:tty-sink-sanitize]
            System.Console.Error.WriteLine(
                sanitizeIfTty System.Console.IsErrorRedirected (scalarString "printerr argument" scalar)
            )

            VUnit
        | v -> unreachable $"the checker rejects 'printerr' on {formatValue v}")

// cmdEnv/runEnv [D:child-env-overlay] via Proc.linesWith (lines is
// linesWith [] — one spawn path by construction). The overlay seq is
// forced inside the delay.
let private envVarPairs (v: Value) : (string * string) list =
    match v with
    | VSeq items ->
        items
        |> Seq.map (fun item ->
            match item with
            | VRecord(_, fields) ->
                match recGet "name" fields, recGet "value" fields with
                | VStr n, VStr value -> n, value
                | _ -> unreachable "the checker rejects non-EnvVar overlay entries"
            | _ -> unreachable "the checker rejects non-EnvVar overlay entries")
        |> List.ofSeq
    | v -> unreachable $"the checker rejects 'cmdEnv' on {formatValue v}"

// reifiers after a command chain [D:chain-reifiers]: the parser hands the
// chain as (prog, argv, env) stage tuples — each built exactly as a single
// reified segment's — plus the value head's stdin, if any
let private chainSpecs (stagesV: Value) (stdinV: Value) : Proc.Spec list =
    let input =
        match stdinV with
        | VUnion("Some", Some(VSeq xs)) -> Some(xs |> Seq.map asString)
        | _ -> None

    match stagesV with
    | VSeq stages ->
        stages
        |> List.ofSeq
        |> List.mapi (fun i st ->
            match st with
            | VTuple [ VStr prog; VSeq args; envV ] -> {
                Proc.Spec.Prog = Proc.specProg prog
                Proc.Spec.Args = argStrings args
                Proc.Spec.Env = envVarPairs envV
                Proc.Spec.Input = (if i = 0 then input else None)
                Proc.Spec.Cwd = None
                Proc.Spec.Ambient = None
              }
            | v -> unreachable $"the parser builds chain stages as tuples, got {formatValue v}")
    | v -> unreachable $"the parser builds a chain as a stage list, got {formatValue v}"

let private chainShown (specs: Proc.Spec list) =
    specs
    |> List.map (fun sp -> Proc.showArgv (sp.Prog :: sp.Args))
    |> String.concat " | "

let private chainBuiltin (k: Proc.Spec list -> Value) : Value =
    VBuiltin(fun stagesV -> VBuiltin(fun stdinV -> k (chainSpecs stagesV stdinV)))

let private chainSuspended (k: Proc.Spec list -> Task<Value>) (flow: Flow) (args: Value list) : Task<Value> =
    match args with
    | [ stagesV; stdinV ] ->
        match chainSpecs stagesV stdinV with
        | []
        | [ _ ] -> null
        | specs -> k specs
    | _ -> null

let private chainCompletedSuspended
    (keep: bool)
    (finish: int * seq<string> * seq<string> -> Value)
    (specs: Proc.Spec list)
    : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let r = awaitLeaf (Proc.chainCompletedSuspended keep specs)
        finish r
    )

let private chainCodeSuspended (finish: int -> Value) (specs: Proc.Spec list) : Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let code = awaitLeaf (Proc.streamCodeSuspended specs)
        finish code
    )

let private chainCompletedImpl =
    suspendingN
        2
        (chainSuspended (fun specs ->
            let started = System.Diagnostics.Stopwatch.GetTimestamp()

            chainCompletedSuspended true (fun (code, stdout, stderr) -> completedOf started code stdout stderr) specs))
    <| chainBuiltin (fun specs ->
        let started = System.Diagnostics.Stopwatch.GetTimestamp()
        let code, stdout, stderr = Proc.chainCompletedOf specs
        completedOf started code stdout stderr)

let private chainSucceededImpl =
    suspendingN 2 (chainSuspended (chainCompletedSuspended false (fun (code, _, _) -> VBool(code = 0))))
    <| chainBuiltin (fun specs -> VBool(Proc.chainCompletedCode specs = 0))

let private chainExitCodedImpl =
    suspendingN 2 (chainSuspended (chainCodeSuspended (fun code -> VInt(int64 code))))
    <| chainBuiltin (fun specs -> VInt(int64 (Proc.chainStreamCodeOf specs)))

let private chainOrFail (msgV: Value) (code: int) : Value =
    match msgV with
    | VStr msg when code <> 0 -> failwith $"{msg} (exit {code})"
    | _ -> VUnit

let private chainOrFailedImpl =
    suspendingN 3 (fun flow args ->
        match args with
        | msgV :: rest -> chainSuspended (chainCodeSuspended (chainOrFail msgV)) flow rest
        | _ -> null)
    <| VBuiltin(fun msgV -> chainBuiltin (fun specs -> chainOrFail msgV (Proc.chainStreamCodeOf specs)))

let private chainLinedImpl =
    chainBuiltin (fun specs ->
        match List.ofSeq (Proc.chainLinesOf specs) with
        | [ one ] -> VStr(one.Trim())
        | ls ->
            failwith
                $"'{quoteData (chainShown specs)} | line' expected exactly one line of output, got {List.length ls}")

let private chainTextedImpl =
    chainBuiltin (fun specs -> wholeText (Proc.chainLinesOf specs))

// the file sink [D:into-file]: `cmd | into path` hands the open file to
// the last program as its stdout — a shell's `>` (`into append`: `>>`,
// O_APPEND where the platform has it [D:append-oappend]). No byte of the
// output passes through weir. A file write, so the write's own guards
// stand; a plan cannot hold it (the bytes exist only once the command
// has run)
let private intoRun (destV: Value) (specs: Proc.Spec list) : Value =
    match destV with
    | VTuple [ VBool append; VStr path ] ->
        let op = if append then ">>" else ">"
        let r = Session.resolveFs path

        if PlanMode.active () then
            failwith
                $"'{op}' is refused inside 'plan' — the file's content is the command's output, which exists only once the command has run; run it outside the plan"

        writeGuard op r

        ioGuarded op r (fun () ->
            use out =
                if not append then
                    File.OpenHandle(r, FileMode.Create, FileAccess.Write, FileShare.Read)
                elif System.OperatingSystem.IsWindows() then
                    // an Append-mode handle's pointer starts at 0 for a child
                    AppendNative.openAtEndWindows r
                else
                    AppendNative.openAppend r

            Proc.runChainTo out specs)

        VUnit
    | v -> unreachable $"the parser builds into's destination as (append, path), got {formatValue v}"

let private intoedWith (overlay: (string * string) list) : Value =
    VBuiltin(fun destV ->
        VBuiltin(fun progV ->
            VBuiltin(fun argsV ->
                match progV, argsV with
                | VStr prog, VSeq args ->
                    intoRun destV [ Proc.specOf overlay (Proc.specProg prog) (argStrings args) ]
                | _ -> unreachable "the checker rejects 'intoed' on these arguments")))

let private intoedWithIn (overlay: (string * string) list) : Value =
    VBuiltin(fun destV ->
        reifiedIn "intoedIn" (fun prog argv input ->
            intoRun destV [
                {
                    Proc.specOf overlay (Proc.specProg prog) argv with
                        Input = Some input
                }
            ]))

let private chainIntoedImpl = VBuiltin(fun destV -> chainBuiltin (intoRun destV))

// the raw capture [D:reify-bytes]: `cmd | bytes` — stdout as Bytes, as
// the program wrote it. In memory, so for payloads that fit there; a
// large output goes to a file (`| into`)
let private bytesedWith (overlay: (string * string) list) : Value =
    VBuiltin(fun progV ->
        VBuiltin(fun argsV ->
            match progV, argsV with
            | VStr prog, VSeq args ->
                VBytes(Proc.chainBytesOf [ Proc.specOf overlay (Proc.specProg prog) (argStrings args) ])
            | _ -> unreachable "the checker rejects 'bytesed' on these arguments"))

let private bytesedWithIn (overlay: (string * string) list) : Value =
    reifiedIn "bytesedIn" (fun prog argv input ->
        VBytes(
            Proc.chainBytesOf [
                {
                    Proc.specOf overlay (Proc.specProg prog) argv with
                        Input = Some input
                }
            ]
        ))

let private chainBytesedImpl =
    chainBuiltin (fun specs -> VBytes(Proc.chainBytesOf specs))

// fst/snd — F#'s pair projections; the pair-only typing (TTuple [a; b])
// makes wider tuples a unification error, same as F#
// the identity, F#'s `id` [D:id-builtin]
let private idImpl: Value = VBuiltin(fun v -> v)

let private fstImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VTuple(a :: _) -> a
        | v -> unreachable $"the checker rejects 'fst' on {formatValue v}")

let private sndImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VTuple(_ :: b :: _) -> b
        | v -> unreachable $"the checker rejects 'snd' on {formatValue v}")

// stage list -> optional stdin -> result [D:chain-reifiers]
let private intoDest = TTuple [ TBool; TStr ]

let private chainTy (result: Ty) : Ty =
    let stage = TTuple [ TStr; TSeq TStr; TSeq(TNamed("EnvVar", [])) ]
    TFun(TSeq stage, TFun(TNamed("Option", [ TSeq TStr ]), result))

let private entries: (string * Ty * Value) list =
    [
        "ls", seqFileRow, realLs
        "cd", TFun(TStr, TStr), cdImpl
        "pwd", TStr, pwdImpl
        "not", TFun(TBool, TBool), notImpl
        "id", TFun(tA, tA), idImpl
        "fst", TFun(TTuple [ tA; tB ], tA), fstImpl
        "snd", TFun(TTuple [ tA; tB ], tB), sndImpl
        // reifier desugar targets [D:drop-reify-builtins]: '|'-prefixed so
        // `| complete`/`| succeeds`/`| orFail`/`| exitCode` resolve them,
        // user code cannot (identifiers are [A-Za-z_]..). Reification at
        // expression position is `let r = cmd | complete`; a computed argv
        // splats into the chain [D:splat-reifier-chains].
        "|completed", TFun(TStr, TFun(TSeq TStr, TNamed(completedDef.Name, []))), completedImpl
        "|succeeded", TFun(TStr, TFun(TSeq TStr, TBool)), succeededWith []
        "|orFailed", TFun(TStr, TFun(TStr, TFun(TSeq TStr, TUnit))), orFailedWith []
        "|exitCoded", TFun(TStr, TFun(TSeq TStr, TInt)), exitCodedWith []
        // the single-line capture [D:reify-line] — `cmd | line` : the one
        // trimmed line of stdout as a string (the one-value-CLI idiom)
        "|lined", TFun(TStr, TFun(TSeq TStr, TStr)), linedWith []
        // the whole-output capture [D:reify-text] — `cmd | text` : stdout as
        // one string
        "|texted", TFun(TStr, TFun(TSeq TStr, TStr)), textedWith []
        // the file sink [D:into-file] — `cmd | into path`; the leading
        // pair is (append, path)
        "|intoed", TFun(intoDest, TFun(TStr, TFun(TSeq TStr, TUnit))), intoedWith []
        // the raw capture [D:reify-bytes] — `cmd | bytes` : stdout as Bytes
        "|bytesed", TFun(TStr, TFun(TSeq TStr, TBytes)), bytesedWith []
        // process replacement [D:exec] — diverging (tA), like fail/exit; the
        // stdin twin is refused at parse (no parent to feed a replacement)
        "|execed", TFun(TStr, TFun(TSeq TStr, tA)), execedWith []
        // stdin-carrying twins — the value-headed reifier route
        // (`xs | grep | complete`) [D:value-headed-pipe]
        "|completedIn", TFun(TStr, TFun(TSeq TStr, TFun(TSeq TStr, TNamed(completedDef.Name, [])))), completedWithIn []
        "|succeededIn", TFun(TStr, TFun(TSeq TStr, TFun(TSeq TStr, TBool))), succeededWithIn []
        "|orFailedIn", TFun(TStr, TFun(TStr, TFun(TSeq TStr, TFun(TSeq TStr, TUnit)))), orFailedWithIn []
        "|exitCodedIn", TFun(TStr, TFun(TSeq TStr, TFun(TSeq TStr, TInt))), exitCodedWithIn []
        "|linedIn", TFun(TStr, TFun(TSeq TStr, TFun(TSeq TStr, TStr))), linedWithIn []
        "|textedIn", TFun(TStr, TFun(TSeq TStr, TFun(TSeq TStr, TStr))), textedWithIn []
        "|intoedIn", TFun(intoDest, TFun(TStr, TFun(TSeq TStr, TFun(TSeq TStr, TUnit)))), intoedWithIn []
        "|bytesedIn", TFun(TStr, TFun(TSeq TStr, TFun(TSeq TStr, TBytes))), bytesedWithIn []
        // diverging [D:fail-bottom]: the result var generalizes, so an arm
        // or branch that fails/exits unifies with the value the others make
        "fail", TFun(TStr, tA), failImpl
        "exit", TFun(TInt, tA), exitImpl
        // env-carrying twins — the env-sigil reifier route
        // (`$e(cmd | complete)`)
        "|completedEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(TStr, TFun(TSeq TStr, TNamed(completedDef.Name, [])))),
        VBuiltin(fun envV -> completedWith (envVarPairs envV))
        "|succeededEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(TStr, TFun(TSeq TStr, TBool))),
        VBuiltin(fun envV -> succeededWith (envVarPairs envV))
        "|orFailedEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(TStr, TFun(TStr, TFun(TSeq TStr, TUnit)))),
        VBuiltin(fun envV -> orFailedWith (envVarPairs envV))
        "|exitCodedEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(TStr, TFun(TSeq TStr, TInt))),
        VBuiltin(fun envV -> exitCodedWith (envVarPairs envV))
        "|execedEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(TStr, TFun(TSeq TStr, tA))),
        VBuiltin(fun envV -> execedWith (envVarPairs envV))
        "|linedEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(TStr, TFun(TSeq TStr, TStr))),
        VBuiltin(fun envV -> linedWith (envVarPairs envV))
        "|textedEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(TStr, TFun(TSeq TStr, TStr))),
        VBuiltin(fun envV -> textedWith (envVarPairs envV))
        "|intoedEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(intoDest, TFun(TStr, TFun(TSeq TStr, TUnit)))),
        VBuiltin(fun envV -> intoedWith (envVarPairs envV))
        "|bytesedEnv",
        TFun(TSeq(TNamed("EnvVar", [])), TFun(TStr, TFun(TSeq TStr, TBytes))),
        VBuiltin(fun envV -> bytesedWith (envVarPairs envV))
        // reifiers after a command chain [D:chain-reifiers]: a stage list of
        // (prog, argv, env) and the value head's stdin
        "|chainCompleted", chainTy (TNamed(completedDef.Name, [])), chainCompletedImpl
        "|chainSucceeded", chainTy TBool, chainSucceededImpl
        "|chainExitCoded", chainTy TInt, chainExitCodedImpl
        "|chainOrFailed", TFun(TStr, chainTy TUnit), chainOrFailedImpl
        "|chainLined", chainTy TStr, chainLinedImpl
        "|chainTexted", chainTy TStr, chainTextedImpl
        "|chainIntoed", TFun(intoDest, chainTy TUnit), chainIntoedImpl
        "|chainBytesed", chainTy TBytes, chainBytesedImpl
    ]
    @ bareEntries

let private showImpl: Value =
#if WEIR_MONITOR
    VBuiltin(fun v ->
        Monitor.showCheck v
        VStr(formatValue v))
#else
    VBuiltin(formatValue >> VStr)
#endif

let private printImpl: Value =
    VBuiltin(fun v ->
        match v with
        | VSeq items ->
            writeLines items
            VUnit
        | (VStr _ | VInt _ | VFloat _ | VBool _ | VUuid _) as scalar ->
            // data bound for a tty is sanitized [D:binary-echo]; a
            // redirected stdout stays byte-faithful
            System.Console.WriteLine(
                sanitizeIfTty System.Console.IsOutputRedirected (scalarString "print argument" scalar)
            )

            VUnit
        // unit prints nothing [D:exit-reifiers] — the armed-statement
        // desugar's command may be unit (| orFail)
        | VUnit -> VUnit
        | v -> unreachable $"the checker rejects 'print' on {formatValue v}")

do
    registerAsyncN printImpl 1 (fun flow args ->
        match args with
        | [ VSeq items ] when seqSusp items -> eachSuspended flow items (fun item -> writeLines [| item |])
        | _ -> null)

let commandCallable: Set<string> = Set [ "cd" ]

// desugar-internal aliases [D:desugar-capture]: every name a desugar
// references, re-registered under a `|`-prefixed un-typeable key (the
// reifier's trick, second use) — the same scheme and value objects
// as the public members, so the sugar and the manual spelling cannot
// diverge (pinned by reference equality). A user constructor named
// Seq or a shadowed print no longer changes what a rewrite means.
// a value in a hole of a glob pattern is matched as it is written
// [D:glob-pattern-at-call]: `*`, `?` and `[` become one-character
// classes, the glob's own spelling of a literal — `\` is no escape here
let private globHoleImpl: Value =
    VBuiltin(fun v ->
        let text =
            match v with
            | VStr s -> s
            | v -> formatValue v

        // one pass, so a class written for one character is never read
        // again; `]` and `-` too, which mean something only inside a class
        // the checker never lets a hole into
        VStr(
            String.collect
                (fun c ->
                    match c with
                    | '[' -> "[[]"
                    | ']' -> "[]]"
                    | '*' -> "[*]"
                    | '?' -> "[?]"
                    | '-' -> "[-]"
                    | c -> string c)
                text
        ))

let internalAliases: (string * Ty * Value) list =
    let m (modName: string) (field: string) =
        moduleTable
        |> List.find (fst >> (=) modName)
        |> snd
        |> List.find (fun (n, _, _) -> n = field)
        |> fun (_, ty, v) -> ty, v

    // the (key, module, field) list is Effects.libraryDesugars — the one
    // copy [D:desugar-namespace], read here to resolve each to its Value
    // and by the Purity/Can/Effects classifiers to read a library key as
    // its target member
    [
        for key, modName, field in Weir.Effects.libraryDesugars do
            let ty, v =
                if key = "|globHole" then
                    TFun(tA, TStr), globHoleImpl
                elif key = "|repeatDefaults" then
                    // the base the key=value head updates; the parser demands
                    // interval=, so the 0ms never runs [D:repeat]
                    TNamed("Repeat", []), VRecord("Repeat", [ "interval", VDur 0L; "timeout", VUnion("None", None) ])
                else
                    m modName field
            // the desugars whose value is not their classification target:
            // the from-end twin, and pfor's refusal naming `pfor` [D:pfor]
            let v =
                match key with
                | "|seqItemFromEnd" -> itemFromEndImpl
                | "|seqPiter" -> pforImpl
                | "|listRange" ->
                    VBuiltin(fun a ->
                        VBuiltin(fun s ->
                            VBuiltin(fun b ->
                                match apply (apply (apply rangeImpl a) s) b with
                                | VSeq items -> VSeq(ListView items)
                                | v -> v)))
                | _ -> v

            // the bracket range is a list [D:list-type]
            let ty =
                if key = "|listRange" then
                    TFun(TInt, TFun(TInt, TFun(TInt, listTy TInt)))
                else
                    ty

            // the per-type sums and means [D:seq-sum-additive]
            let ty, v = Map.tryFind key additiveImpls |> Option.defaultValue (ty, v)

            yield key, ty, v

        // a loop's carried state [D:loop-state]: `from s = init` desugars
        // the body to `|loopFrom init (fun s -> body)`, so the checker
        // types the state like any application; the loop itself threads it
        yield Ast.loopFromKey, TFun(tA, TFun(TFun(tA, tA), tA)), VBuiltin(fun init -> VBuiltin(fun f -> apply f init))
    ]

let bareAliasHomesOf (table: (string * (string * Ty * Value) list) list) : Map<string, string> =
    let allowed, isSingle = singleHomed table

    allowed
    |> List.collect (fun (m, members) ->
        members
        |> List.choose (fun (n, _, _) -> if isSingle n then Some(n, m) else None))
    |> Map.ofList

let bareAliasHomes: Map<string, string> = bareAliasHomesOf moduleTable

for m, members in moduleTable do
    for n, _, _ in members do
        raiseNames.Add n |> ignore
        raiseNames.Add $"{m}.{n}" |> ignore

for n, _, _ in entries do
    raiseNames.Add n |> ignore

let bareAliases: Set<string> =
    bareAliasHomes |> Map.toSeq |> Seq.map fst |> Set.ofSeq

// the collision set, derived — every name here is qualified-only on
// both sides. The gate pins its exact contents [D:bare-partition]: a
// new collision silently demotes a bare name, which must be decided.
let bareTwoHome: Set<string> =
    moduleTable
    |> List.filter (fun (m, _) -> bareAliasModules.Contains m)
    |> List.collect (fun (_, members) -> members |> List.map (fun (n, _, _) -> n))
    |> List.countBy id
    |> List.choose (fun (n, c) -> if c > 1 then Some n else None)
    |> Set.ofList

// sortBy : Ord b => (a -> b) -> seq<a> -> seq<a> — the constraint that
// killed the runtime scalar-key rule (sentinel-ledger customer four).
let private sortByScheme: Scheme = {
    Forall = Set [ "a"; "b"; "k!" ]
    Cs = Map [ "b", Set [ Cls.Ord ] ]
    Ty = TFun(TFun(TVar "a", TVar "b"), TFun(kept (TVar "a"), kept (TVar "a")))
    RowOrigins = Map.empty
    HoleDefaults = []
}

// the cohort's constrained schemes [D:seq-gaps]: Ord on the element for
// the key-less sorts and extrema, Ord on the key for the By twins
// (sortBy's shape), Eq on the key for the projection twins, Eq on the
// element for set difference
let private ordSeqToElem: Scheme = {
    Forall = Set.singleton "a"
    Cs = Map [ "a", Set [ Cls.Ord ] ]
    Ty = TFun(TSeq(TVar "a"), TVar "a")
    RowOrigins = Map.empty
    HoleDefaults = []
}

let private ordSeqToSeq: Scheme = {
    Forall = Set [ "a"; "k!" ]
    Cs = Map [ "a", Set [ Cls.Ord ] ]
    Ty = TFun(kept (TVar "a"), kept (TVar "a"))
    RowOrigins = Map.empty
    HoleDefaults = []
}

let private ordByToElem: Scheme = {
    Forall = Set [ "a"; "b" ]
    Cs = Map [ "b", Set [ Cls.Ord ] ]
    Ty = TFun(TFun(TVar "a", TVar "b"), TFun(TSeq(TVar "a"), TVar "a"))
    RowOrigins = Map.empty
    HoleDefaults = []
}

let private eqKeyCountBy: Scheme = {
    Forall = Set [ "a"; "b"; "k!" ]
    Cs = Map [ "b", Set [ Cls.Eq ] ]
    Ty = TFun(TFun(TVar "a", TVar "b"), TFun(kept (TVar "a"), kept (TTuple [ TVar "b"; TInt ])))
    RowOrigins = Map.empty
    HoleDefaults = []
}

let private eqKeyGroupBy: Scheme = {
    Forall = Set [ "a"; "b"; "k!" ]
    Cs = Map [ "b", Set [ Cls.Eq ] ]
    Ty = TFun(TFun(TVar "a", TVar "b"), TFun(kept (TVar "a"), kept (TTuple [ TVar "b"; listTy (TVar "a") ])))
    RowOrigins = Map.empty
    HoleDefaults = []
}

let private eqKeyDistinctBy: Scheme = {
    Forall = Set [ "a"; "b"; "k!" ]
    Cs = Map [ "b", Set [ Cls.Eq ] ]
    Ty = TFun(TFun(TVar "a", TVar "b"), TFun(kept (TVar "a"), kept (TVar "a")))
    RowOrigins = Map.empty
    HoleDefaults = []
}

let private eqExcept: Scheme = {
    Forall = Set [ "a"; "k!" ]
    Cs = Map [ "a", Set [ Cls.Eq ] ]
    Ty = TFun(kept (TVar "a"), TFun(kept (TVar "a"), kept (TVar "a")))
    RowOrigins = Map.empty
    HoleDefaults = []
}

// Seq.equal mirrors Seq.contains's Eq constraint [D:port-members] — the
// element type must compare, so functions/seqs refuse at the use site
let private eqSeqEqual: Scheme = {
    Forall = Set.singleton "a"
    Cs = Map [ "a", Set [ Cls.Eq ] ]
    Ty = TFun(TSeq(TVar "a"), TFun(TSeq(TVar "a"), TBool))
    RowOrigins = Map.empty
    HoleDefaults = []
}

// members whose signature is a constrained scheme, not a plain
// generalization — applied at the module map and at the bare slot
// [D:bare-partition]: a bare `sortBy` must keep its Ord key, or the
// bare spelling would be laxer than the qualified one
let private seqSchemeOverrides: (string * Scheme) list = [
    "sum", Check.sumScheme
    "average", Check.averageScheme
    "contains", Check.containsScheme
    "equal", eqSeqEqual
    "distinct", Check.distinctScheme
    "sortBy", sortByScheme
    "sortByDescending", sortByScheme
    "max", ordSeqToElem
    "min", ordSeqToElem
    "sort", ordSeqToSeq
    "sortDescending", ordSeqToSeq
    "maxBy", ordByToElem
    "minBy", ordByToElem
    "countBy", eqKeyCountBy
    "groupBy", eqKeyGroupBy
    "distinctBy", eqKeyDistinctBy
    "except", eqExcept
]

// a hand-written scheme opens its parameters too [D:list-type]
let private openScheme (sch: Scheme) : Scheme =
    // the sum family is recognized by its scheme, and typed at the use
    if sch = Check.sumScheme || sch = Check.averageScheme then
        sch
    else

        let ty = kindOpenParams sch.Ty

        {
            sch with
                Ty = ty
                Forall = sch.Forall + (tyVarsOf ty |> Set.filter isKindVar)
        }

let typeEnv: TypeEnv = {
    Values =
        entries @ internalAliases
        |> List.map (fun (n, ty, _) -> n, generalize (kindOpenParams ty))
        |> Map.ofList
        // FileKind's constructors [D:filerow] — values like any user
        // union's cases, not bare members (no alias machinery)
        |> fun vs ->
            fileKind.Cases
            |> List.fold (fun acc (c, _) -> Map.add c (generalize (TNamed(fileKind.Name, []))) acc) vs
        // LogLevel's cases, the same way [D:log-set-level]
        |> fun vs ->
            logLevelDef.Cases
            |> List.fold (fun acc (c, _) -> Map.add c (generalize (TNamed(logLevelDef.Name, []))) acc) vs
        |> fun vs ->
            seqSchemeOverrides
            |> List.fold
                (fun acc (n, sch) ->
                    (if bareAliases.Contains n then
                         Map.add n (openScheme sch) acc
                     else
                         acc))
                vs
        |> Map.add "print" Check.printScheme
        |> Map.add "printerr" Check.printScheme
        // the arming desugar's un-shadowable print [D:desugar-capture]
        |> Map.add "|print" Check.printScheme
        |> Map.add "show" Check.showScheme
    Modules =
        moduleTable
        |> List.map (fun (m, members) ->
            m,
            members
            |> List.map (fun (n, ty, _) -> n, generalize (kindOpenParams ty))
            |> Map.ofList)
        |> Map.ofList
        |> Map.change
            "Seq"
            (Option.map (fun ms ->
                seqSchemeOverrides
                |> List.fold (fun acc (n, sch) -> Map.add n (openScheme sch) acc) ms))
        // every key slot demands equality [D:map-keys] — the class `==`
        // uses, so a float key refuses as `==` on floats does
        |> Map.change
            "Map"
            (Option.map (
                Map.map (fun _ sch ->
                    if sch.Forall.Contains "k" then
                        {
                            sch with
                                Cs = Map [ "k", Set [ Cls.Eq ] ]
                        }
                    else
                        sch)
            ))
    Types =
        Map [
            fileRow.Name, Record fileRow
            fileKind.Name, Union fileKind
            logLevelDef.Name, Union logLevelDef
            completedDef.Name, Record completedDef
            envVarDef.Name, Record envVarDef
        ]
    LoadTargets = Map.empty
    ModuleTypes = Map.empty
    TypeOrigins = Map.empty
    ModulePrivate = Map.empty
    OwnTypes = Map.empty
    ModulePrivateTypes = Map.empty
    PureBindings = Map.empty
    PlanRefused = Map.empty
    ExecHelpers = Set.empty
    OpenIndex = None
    AnonLitDefs = System.Collections.Generic.Dictionary()
}

let typeEnvStrict: TypeEnv = {
    typeEnv with
        Values = bareAliasHomes |> Map.fold (fun vs name _ -> Map.remove name vs) typeEnv.Values
}

let valueEnv: Lazy<Env> =
    lazy
        (let flat = entries |> List.map (fun (n, _, v) -> n, v)

         let mangled =
             moduleTable
             |> List.collect (fun (m, members) -> members |> List.map (fun (n, _, v) -> $"{m}.{n}", v))

         (logLevelDef.Cases |> List.map (fun (c, _) -> c, VUnion(c, None)))
         @ ("Regular", VUnion("Regular", None))
           :: ("Directory", VUnion("Directory", None))
           :: ("Symlink", VUnion("Symlink", None))
           :: ("print", printImpl)
           :: ("printerr", printerrImpl)
           :: ("show", showImpl)
           :: ("|print", printImpl)
           :: (internalAliases |> List.map (fun (n, _, v) -> n, v))
         @ flat
         @ mangled
         |> Map.ofList

        // the reserved-binder set [D:reserve-builtins]: builtins with no
        // qualified spelling — derived from the flat entries (bare aliases
        // keep the standing values-shadow-builtins rule: Seq.max is the
        // escape `let max = …` leaves open; these have none)
        // escapes that are not aliases [D:dir-stat]: `ls` (a value) and
        // Dir.entries (a function) are not one value with two names, so no
        // bareAliasHomes entry — that map means alias (strict mode removes
        // its names; hover claims the home). But [D:strict-only]'s criterion
        // is an escape's existence, and `Dir.entries "."` is ls's way back:
        // shadowing ls no longer strands the rows.
        // `id` too [D:id-builtin]: its way back is `fun x -> x`, and `id` is an
        // everyday binder name (`let id = Uuid.v7 ()`, `for id in ids`)
        )

let private escapeBearers: Set<string> = Set [ "ls"; "id" ]

Check.reservedBinderNames.Value <-
    (entries |> List.map (fun (n, _, _) -> n)) @ [ "print"; "printerr"; "show" ]
    |> List.filter (fun n ->
        not (n.StartsWith "|")
        && not (n.Contains ".")
        // a bare alias keeps the standing shadow rule — its qualified
        // home is the way back (`let max = …` leaves Seq.max reachable)
        && not (Map.containsKey n bareAliasHomes)
        && not (Set.contains n escapeBearers))
    |> Set.ofList

// ls/Env.vars capture the enclosing `within` scope where they are EVALUATED
// [D:ambient-capture-within], live outside one; `pwd` is a string, read
// where evaluated: keyed by the builtin's own object (the value the env
// still holds), so a user shadow is returned untouched. Eval consults this
// in the identifier arm. glob captures at its call, so it needs no rebinder.
Eval.registerAmbient "ls" realLs (fun () ->
    match Session.scopedCwd () with
    | Some cwd -> lsForCwd cwd
    | None -> realLs)

Eval.registerAmbient "pwd" pwdImpl (fun () -> pwdForCwd (Session.Cwd()))

Eval.registerAmbient "Env.vars" envVarsImpl (fun () ->
    match Session.scopedOverlay () with
    | Some layers -> envVarsFor (Some layers)
    | None -> envVarsImpl)
