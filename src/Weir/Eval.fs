module Weir.Eval

open Weir.Types
open Weir.Ast
open Weir.Argv
open Weir.Check
open System.Xml.Linq

/// an error of weir's own making [D:internal-mark]: it is marked on the
/// exception, never told by its text — a script's `fail` can say anything,
/// and a guard that lets weir's own errors through must not let those
let unreachable (why: string) : 'a =
    let e = Failure $"unreachable: {why}"
    e.Data["weir.internal"] <- true
    raise e

let isInternal (ex: exn) : bool = ex.Data.Contains "weir.internal"

/// what an int argument means to the builtin narrowing it: a position
/// (an index, a start) or an amount (a count, a size, a width)
type IntArg =
    | Position
    | Amount

/// the one int64 -> int32 narrowing for user ints [D:int-narrowing]:
/// `int` is 64-bit, .NET's indexes and counts are 32-bit; past that range
/// a position is out of range and an amount too large — never wrapped
let toIntArg (who: string) (role: IntArg) (n: int64) : int =
    if n >= int64 System.Int32.MinValue && n <= int64 System.Int32.MaxValue then
        int n
    else
        match role with
        | Position -> failwith $"{who}: index {n} is out of range"
        | Amount when n > 0L -> failwith $"{who}: {n} is too large (at most {System.Int32.MaxValue})"
        | Amount -> failwith $"{who}: {n} is out of range"

// Exit.code's carrier, declared in Session (the teardown raises it too)
exception ExitRequest = Session.ExitRequest

// where a runtime raise happened [D:runtime-position]: the node being
// evaluated, per thread. The runner maps a node to file:line:col and
// installs the same-statement test: a closure whose body is in ANOTHER
// statement (a function defined elsewhere, or in a module) is a CALL, and
// a raise unwinding through it records the call site as a trace frame; an
// inline lambda or a `for` body is not. Without the runner's test (REPL,
// tests) nothing is a call.
type RunPos() =
    [<System.ThreadStatic; DefaultValue>]
    static val mutable private current: obj

    static member Current
        with get () = RunPos.current
        and set (v: obj) = RunPos.current <- v

    [<System.ThreadStatic; DefaultValue>]
    static val mutable private exact: bool

    /// Current is an application's callee while the call runs: a raise
    /// there is reported at its own column [D:runtime-position-call]
    static member Exact
        with get () = RunPos.exact
        and set (v: bool) = RunPos.exact <- v

    static member val SameStatement: System.Func<obj, bool> = null with get, set

    // the answer per body under one statement's hook: a slot holds the body,
    // the hook it was asked of and the answer, replaced whole
    static member val private CallCache: (obj * obj * bool)[] = Array.zeroCreate 64 with get

    static member IsCall(body: obj) =
        let f = RunPos.SameStatement

        if isNull f then
            false
        else
            let slot = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode body &&& 63

            let hit = RunPos.CallCache[slot]

            if
                not (obj.ReferenceEquals(hit, null))
                && (let (b, h, _) = hit in obj.ReferenceEquals(b, body) && obj.ReferenceEquals(h, f))
            then
                (let (_, _, r) = hit in r)
            else
                let r = not (f.Invoke body)
                RunPos.CallCache[slot] <- (body, box f, r)
                r

/// a raise's provenance: the node it is blamed on (a command at its own
/// column, or the innermost node evaluated, line only) and the call sites
/// it unwound through, innermost first
type Blame() =
    member val Node: obj = null with get, set
    member val Exact = false with get, set
    member val Frames = System.Collections.Generic.List<obj>()

// kept beside the exception, which travels unchanged, so type-matching
// catchers (the REPL's CommandFailure) still see it; first blame wins
let private blameTable =
    System.Runtime.CompilerServices.ConditionalWeakTable<exn, Blame>()

let blameOf (ex: exn) : Blame option =
    match blameTable.TryGetValue ex with
    | true, b -> Some b
    | _ -> None

let private blameFor (ex: exn) : Blame =
    match blameTable.TryGetValue ex with
    | true, b -> b
    | _ ->
        let b = Blame()
        blameTable.Add(ex, b)
        b

// a seq whose raise (other than exit) is reported to `onRaise` on the
// thread that pulled it, then rethrown unchanged
let private tapRaise (onRaise: exn -> unit) (inner: seq<'a>) : seq<'a> = {
    new System.Collections.Generic.IEnumerable<'a> with
        member _.GetEnumerator() : System.Collections.Generic.IEnumerator<'a> =
            let e = inner.GetEnumerator()

            {
                new System.Collections.Generic.IEnumerator<'a> with
                    member _.Current = e.Current
                interface System.Collections.IEnumerator with
                    member _.Current = box e.Current

                    member _.MoveNext() =
                        try
                            e.MoveNext()
                        with
                        | ExitRequest _ -> reraise ()
                        | ex ->
                            onRaise ex
                            reraise ()

                    member _.Reset() = e.Reset()
                interface System.IDisposable with
                    member _.Dispose() = e.Dispose()
            }
    interface System.Collections.IEnumerable with
        member this.GetEnumerator() =
            ((this :?> System.Collections.Generic.IEnumerable<'a>).GetEnumerator()) :> System.Collections.IEnumerator
}

let private blameExact (node: obj) (ex: exn) : unit =
    let b = blameFor ex

    if isNull b.Node then
        b.Node <- node
        b.Exact <- true

// a command's failure surfaces where its output is READ, maybe statements
// later: the seq blames the command that produced it
let private blameOn (node: obj) (inner: seq<'a>) : seq<'a> =
    if isNull node then
        inner
    else
        inner |> tapRaise (blameExact node)

/// pin a raise to the node THIS thread was evaluating [D:runtime-position]:
/// positions are per thread, so a raise caught on a worker (a parallel
/// arm, a command's stdin writer) and rethrown on the main thread would
/// otherwise be blamed on the main thread's position
let pinOnThread (ex: exn) : unit =
    match ex with
    | ExitRequest _ -> ()
    | _ ->
        let b = blameFor ex

        if isNull b.Node then
            b.Node <- RunPos.Current
            b.Exact <- RunPos.Exact

/// a command's stdin feed, pinned where the producer raised: the writer
/// thread pulls it, the main thread rethrows the raise
let pinnedFeed (inner: seq<string>) : seq<string> = tapRaise pinOnThread inner

// a scoped process handle [D:scoped-procs]: the live child plus its
// spill paths; identity is the process itself (reference equality,
// pid hash), and the scope that bound it owns the lifetime
[<ReferenceEquality>]
type ProcHandle = {
    Proc: System.Diagnostics.Process
    OutPath: string
    ErrPath: string
    SpillDir: string
    // joins the spill pumps (bounded); call before any read that
    // must see the child's final output [D:scoped-procs]
    Drain: unit -> unit
}

// how many container levels Value.GetHashCode mixes [D:value-hash]
[<Literal>]
let private hashDepth = 4

/// case -> (ordered union, position): a runtime union value carries
/// only its case name, so an ordered union's `[<Ord n>]` positions live
/// here, filled when its `type` statement runs (the validators
/// precedent) and seeded with Option's F# order, `None` first. The
/// checker's collision law keeps two visible ordered unions from
/// sharing a case name; the one pair it cannot see (two modules with
/// no import between them) trips the registration below, never a
/// silent misorder
let private ordCases =
    System.Collections.Concurrent.ConcurrentDictionary<string, string * int64>(
        dict [ "None", ("Option", 0L); "Some", ("Option", 1L) ]
    )

/// record name -> the `[<Ord n>]` fields by ascending n: a record value
/// carries its fields in declaration order and its name, never the
/// key, so the key lives here under the same law as the cases; two
/// records of one name with different keys trip, never misorder
let private ordFields =
    System.Collections.Concurrent.ConcurrentDictionary<string, string list>()

// comparison exists for Map keys only [D:map-keys]: the checker admits
// an equatable key, and CompareTo is the total order a VMap rides
[<CustomEquality; CustomComparison>]
type Value =
    | VInt of int64
    | VFloat of float
    | VDur of ms: int64
    | VInstant of ms: int64
    | VUuid of System.Guid
    | VSize of bytes: int64
    // the non-text value [D:bytes]: every renderer shows a summary,
    // never the content (raw bytes wreck terminals); Bytes.toBase64 is
    // the deliberate conversion to text
    | VBytes of byte[]
    | VStr of string
    // a Secret wraps a plain string [D:secret]; the renderers show *** —
    // Secret.reveal is the only unwrap
    | VSecret of string
    | VBool of bool
    | VUnit
    // fields in declaration order [D:record-order] (wire order for an
    // anonymous shape read at a boundary): the ordered list is the
    // container itself, so order holds by construction with no
    // parallel invariant; the Map it replaced was 6-23x slower to
    // build and bought nothing at record widths. Equality is
    // order-insensitive, implemented once in the custom arm below.
    | VRecord of record: string * fields: (string * Value) list
    | VUnion of case: string * payload: Value option
    | VSeq of items: seq<Value>
    // any equatable key [D:map-keys], ordered by CompareTo below —
    // the wire boundaries still take string keys only [D:map-string]
    | VMap of entries: Map<Value, Value>
    | VTuple of items: Value list
    | VClosure of param: string * body: TypedExpr * env: Scope
    | VClosurePat of binder: Pattern * body: TypedExpr * env: Scope
    | VBuiltin of (Value -> Value)
    | VProc of handle: ProcHandle
    // a scoped listener handle [D:http-serve]: the live socket;
    // identity is the listener (reference equality), and the
    // within-serve scope owns the lifetime, closing it on every exit
    | VServer of handle: Serve.Handle

    /// does the value hold a sequence that is not in memory — looked for
    /// through records, cases and tuples, never inside a sequence
    static member private HoldsLazy(v: Value) : bool =
        match v with
        | VSeq items -> not (ListView.InMemory items)
        | VRecord(_, fields) -> fields |> List.exists (fun (_, x) -> Value.HoldsLazy x)
        | VUnion(_, Some p) -> Value.HoldsLazy p
        | VTuple xs -> xs |> List.exists Value.HoldsLazy
        | _ -> false

    /// a plan's request is compared as data [D:planop-finite]: a sequence
    /// of it that is still lazy would be run by the comparison, without
    /// end when it has none
    static member private RefuseLazyRequest(case: string, a: Value, b: Value) : unit =
        if case = "HttpSend" && (Value.HoldsLazy a || Value.HoldsLazy b) then
            failwith
                "cannot compare this HttpSend: its request holds a sequence that is still lazy (a body or headers built from a seq) — a plan operation is compared as data, so build the request from lists (Seq.toList)"

    override this.Equals(other) =
        match other with
        | :? Value as top ->
            // value equality is iterative [D:eq-depth]: a legally-built
            // recursive-record value (an Option-linked record folded
            // 100k deep, which the checker accepts) once crashed the
            // process with an uncatchable StackOverflow because the
            // walk recursed one frame per nesting level. The
            // pending-pair work-list lives on the heap instead:
            // children are queued, a mismatch ends the loop. The
            // per-arm comparison is unchanged; only the recursion is
            // gone.
            let pending = System.Collections.Generic.Stack<Value * Value>()
            pending.Push(this, top)
            let mutable eq = true

            while eq && pending.Count > 0 do
                let a, b = pending.Pop()

                match a, b with
                | VInt a, VInt b -> eq <- a = b
                // finite-only and -0.0-normalized [D:floats]: reflexive
                | VFloat a, VFloat b -> eq <- a = b
                | VDur a, VDur b -> eq <- a = b
                | VInstant a, VInstant b -> eq <- a = b
                | VUuid a, VUuid b -> eq <- a = b
                | VSize a, VSize b -> eq <- a = b
                // F# array equality is structural, so this is byte equality
                | VBytes a, VBytes b -> eq <- a = b
                | VStr a, VStr b -> eq <- a = b
                | VSecret a, VSecret b -> eq <- a = b
                | VBool a, VBool b -> eq <- a = b
                | VUnit, VUnit -> ()
                | VRecord(n1, f1), VRecord(n2, f2) ->
                    // order-insensitive [D:record-order]: order is
                    // carried but never semantic, so two spellings of
                    // one record are equal; matched field values queue
                    // as pending pairs
                    if n1 = n2 && f1.Length = f2.Length then
                        for (k, v) in f1 do
                            match f2 |> List.tryFind (fun (k2, _) -> k2 = k) with
                            | Some(_, v2) -> pending.Push(v, v2)
                            | None -> eq <- false
                    else
                        eq <- false
                | VUnion(c1, p1), VUnion(c2, p2) ->
                    if c1 = c2 then
                        match p1, p2 with
                        | Some x, Some y ->
                            Value.RefuseLazyRequest(c1, x, y)
                            pending.Push(x, y)
                        | None, None -> ()
                        | _ -> eq <- false
                    else
                        eq <- false
                | VSeq a, VSeq b ->
                    // lockstep via enumerators — neither side is
                    // materialized; short-circuit at the first mismatch
                    // (as Seq.equal does). Element pairs queue.
                    if not (obj.ReferenceEquals(a, b)) then
                        use ea = a.GetEnumerator()
                        use eb = b.GetEnumerator()
                        let mutable go = true

                        while go do
                            let na = ea.MoveNext()
                            let nb = eb.MoveNext()

                            if na && nb then
                                pending.Push(ea.Current, eb.Current)
                            elif na <> nb then
                                eq <- false
                                go <- false
                            else
                                go <- false
                | VMap a, VMap b ->
                    // same key set; entry values queue (keys are
                    // compared by the Map itself) [D:map-keys]
                    if a.Count = b.Count then
                        for kv in a do
                            match b.TryFind kv.Key with
                            | Some v2 -> pending.Push(kv.Value, v2)
                            | None -> eq <- false
                    else
                        eq <- false
                | VTuple a, VTuple b ->
                    if a.Length = b.Length then
                        List.iter2 (fun x y -> pending.Push(x, y)) a b
                    else
                        eq <- false
                | VClosure(p1, b1, e1), VClosure(p2, b2, e2) -> eq <- p1 = p2 && b1 = b2 && obj.ReferenceEquals(e1, e2)
                | VClosurePat(p1, b1, e1), VClosurePat(p2, b2, e2) ->
                    eq <- p1 = p2 && b1 = b2 && obj.ReferenceEquals(e1, e2)
                | VBuiltin f, VBuiltin g -> eq <- obj.ReferenceEquals(f, g)
                | VProc a, VProc b -> eq <- obj.ReferenceEquals(a.Proc, b.Proc)
                | VServer a, VServer b -> eq <- obj.ReferenceEquals(a.Server, b.Server)
                | _ -> eq <- false

            eq
        | _ -> false

    // consistent with Equals above and depth-bounded [D:value-hash]
    // [D:eq-depth]: containers mix their children's hashes down to
    // hashDepth levels, so a seq of tuples or same-type records spreads
    // across buckets instead of all colliding on one length or name
    override this.GetHashCode() =
        let inline mix (h: int) (x: int) = (h * 31) + x

        let rec go (depth: int) (v: Value) : int =
            let child (x: Value) =
                if depth > 0 then go (depth - 1) x else 0

            match v with
            | VInt n -> hash n
            | VFloat f -> hash f
            | VDur n -> hash ("dur", n)
            | VInstant n -> hash ("instant", n)
            | VUuid g -> hash ("uuid", g)
            | VSize b -> hash ("size", b)
            // by content, as Equals compares them: the length alone put
            // every digest of a size in one bucket. The two ends speak for a
            // long value
            | VBytes b ->
                let mutable h = hash ("bytes", b.Length)
                let head = min b.Length 128

                for i in 0 .. head - 1 do
                    h <- mix h (int b[i])

                for i in max head (b.Length - 128) .. b.Length - 1 do
                    h <- mix h (int b[i])

                h
            | VStr s -> hash s
            | VSecret s -> hash ("secret", s)
            | VBool b -> hash b
            | VUnit -> 17
            // order-insensitive like record equality [D:record-order]:
            // the field mix is a commutative sum
            | VRecord(n, fields) -> fields |> List.fold (fun h (k, x) -> h + mix (hash k) (child x)) (hash n)
            | VUnion(c, Some x) -> mix (hash c) (child x)
            | VUnion(c, None) -> hash c
            // its first elements speak for a seq, as its first levels speak
            // for a deep value: a constant put every list in one bucket. A
            // seq not yet read is read that far, as Equals would read it
            | VSeq items -> items |> Seq.truncate 8 |> Seq.fold (fun h x -> mix h (child x)) 7919
            | VMap m -> m |> Map.fold (fun h k x -> h + mix (hash k) (child x)) (hash ("map", m.Count))
            | VTuple items -> items |> List.fold (fun h x -> mix h (child x)) (List.length items)
            | VClosure(p, _, _) -> hash p
            | VClosurePat(p, _, _) -> hash p
            | VBuiltin f -> LanguagePrimitives.PhysicalHash f
            | VProc h -> hash ("proc", h.Proc.Id)
            | VServer h -> hash ("server", h.Port)

        go hashDepth this

    // the Map key order [D:map-keys], total over the equatable values and
    // zero exactly where Equals holds: scalars as Seq.sort orders them,
    // Bytes and Secret by content, tuples and seqs element by element,
    // records field by field in field-name order (field order is never
    // semantic [D:record-order]) — a record's `[<Ord n>]` key first when it
    // has one — union cases by `[<Ord n>]` position or else by case name
    // (ordinal), then payload. Iterative like Equals [D:eq-depth]: pairs queue in
    // lexicographic order, the first nonzero answer ends the walk.
    interface System.IComparable with
        member this.CompareTo(other) =
            match this, (other :?> Value) with
            // the common keys skip the work-list
            | VStr x, VStr y -> CodePoints.compare x y
            | VInt x, VInt y -> compare x y
            | _ ->
                let kind (v: Value) =
                    match v with
                    | VInt _ -> 0
                    | VFloat _ -> 1
                    | VDur _ -> 2
                    | VInstant _ -> 3
                    | VUuid _ -> 4
                    | VSize _ -> 5
                    | VBytes _ -> 6
                    | VStr _ -> 7
                    | VSecret _ -> 8
                    | VBool _ -> 9
                    | VUnit -> 10
                    | VRecord _ -> 11
                    | VUnion _ -> 12
                    | VSeq _ -> 13
                    | VMap _ -> 14
                    | VTuple _ -> 15
                    | VClosure _
                    | VClosurePat _
                    | VBuiltin _
                    | VProc _
                    | VServer _ -> 16

                let pending = System.Collections.Generic.Stack<Value * Value>()
                // children go on in reverse, so the first pops first
                let queue (xs: Value list) (ys: Value list) =
                    List.zip xs ys |> List.rev |> List.iter pending.Push

                pending.Push(this, other :?> Value)
                let mutable result = 0

                while result = 0 && pending.Count > 0 do
                    let a, b = pending.Pop()

                    match a, b with
                    | VInt x, VInt y -> result <- compare x y
                    | VFloat x, VFloat y -> result <- compare x y
                    | VDur x, VDur y -> result <- compare x y
                    | VInstant x, VInstant y -> result <- compare x y
                    | VUuid x, VUuid y -> result <- compare x y
                    | VSize x, VSize y -> result <- compare x y
                    | VBytes x, VBytes y ->
                        result <-
                            System.MemoryExtensions.SequenceCompareTo(System.ReadOnlySpan x, System.ReadOnlySpan y)
                    | VStr x, VStr y
                    | VSecret x, VSecret y -> result <- CodePoints.compare x y
                    | VBool x, VBool y -> result <- compare x y
                    | VUnit, VUnit -> ()
                    | VRecord(n1, f1), VRecord(n2, f2) ->
                        let byName (fs: (string * Value) list) =
                            List.sortWith (fun (k1, _) (k2, _) -> System.String.CompareOrdinal(k1, k2)) fs

                        let s1 = byName f1
                        let s2 = byName f2

                        result <- System.String.CompareOrdinal(n1, n2)

                        if result = 0 then
                            result <- compare (List.map fst s1) (List.map fst s2)

                        if result = 0 then
                            // a record with an `[<Ord n>]` key orders by it
                            // first, as `<` does [D:derived-ord]; the other
                            // fields break a tie, so zero still means equal
                            match ordFields.TryGetValue n1 with
                            | true, key ->
                                let keyed (fs: (string * Value) list) =
                                    key
                                    |> List.choose (fun f -> fs |> List.tryFind (fst >> (=) f) |> Option.map snd)

                                queue (keyed f1 @ List.map snd s1) (keyed f2 @ List.map snd s2)
                            | _ -> queue (List.map snd s1) (List.map snd s2)
                    | VUnion(c1, p1), VUnion(c2, p2) ->
                        // a numbered union by case position, as `<` does;
                        // any other by case name
                        result <-
                            (match ordCases.TryGetValue c1, ordCases.TryGetValue c2 with
                             | (true, (o1, i1)), (true, (o2, i2)) when o1 = o2 -> compare i1 i2
                             | _ -> System.String.CompareOrdinal(c1, c2))

                        if result = 0 then
                            match p1, p2 with
                            | Some x, Some y ->
                                Value.RefuseLazyRequest(c1, x, y)
                                pending.Push(x, y)
                            | None, None -> ()
                            | None, Some _ -> result <- -1
                            | Some _, None -> result <- 1
                    | VTuple xs, VTuple ys ->
                        result <- compare xs.Length ys.Length

                        if result = 0 then
                            queue xs ys
                    | VSeq xs, VSeq ys ->
                        let xs = List.ofSeq xs
                        let ys = List.ofSeq ys
                        let n = min xs.Length ys.Length
                        // a shorter prefix sorts first, after its elements
                        pending.Push(VInt(int64 xs.Length), VInt(int64 ys.Length))
                        queue (List.truncate n xs) (List.truncate n ys)
                    | VMap xs, VMap ys ->
                        let flat (m: Map<Value, Value>) =
                            m |> Seq.collect (fun kv -> [ kv.Key; kv.Value ]) |> List.ofSeq

                        result <- compare xs.Count ys.Count

                        if result = 0 then
                            queue (flat xs) (flat ys)
                    | a, b when kind a <> kind b -> result <- compare (kind a) (kind b)
                    | a, _ -> unreachable $"Map keys are equatable; got {a.GetType().Name}"

                result

and Env = Map<string, Value>

/// the bindings an expression sees: the top level's map, and over it one
/// cell per name a function body, a `let` or a pattern binds — a bind is
/// one cell, a read walks the cells before it asks the map
/// a list that is not stored [D:list-type]: finite, pure, the same on
/// each read — a list by every measure that matters — but held as what
/// makes it. A bracket range is its three numbers, so `[1..1000000000]`
/// costs nothing until something walks it; two lists appended are the two
/// lists, so a fold that appends as it goes stays linear. `Seq.toList`
/// makes the array.
and [<Sealed>] ListView(items: seq<Value>) =
    member _.Items = items

    /// what a list is at run time: a sequence in memory — an F# list (a
    /// literal), a collection (an array, mostly) — or one of these
    static member InMemory(items: seq<Value>) : bool =
        match items with
        | :? (Value list)
        | :? ListView
        | :? System.Collections.Generic.ICollection<Value> -> true
        | _ -> false

    interface System.Collections.Generic.IEnumerable<Value> with
        member _.GetEnumerator() : System.Collections.Generic.IEnumerator<Value> = items.GetEnumerator()

    interface System.Collections.IEnumerable with
        member _.GetEnumerator() : System.Collections.IEnumerator =
            (items :> System.Collections.IEnumerable).GetEnumerator()

and [<Sealed; AllowNullLiteral>] Scope private (name: string, value: Value, next: Scope, top: Env) =
    static member Root(top: Env) : Scope =
        Scope(null, Unchecked.defaultof<Value>, null, top)

    member this.Add(n: string, v: Value) : Scope =
        Scope(n, v, this, Unchecked.defaultof<Env>)

    member private _.Name = name
    member private _.Value = value
    member private _.Next = next
    member private _.Top = top

    member this.TryGet(n: string, v: byref<Value>) : bool =
        let mutable c = this
        let mutable found = false

        while not found && not (isNull c.Name) do
            let k = c.Name

            // the same string, or the same length and first character before
            // any walk of the two
            if
                obj.ReferenceEquals(k, n)
                || (k.Length = n.Length && k.Length > 0 && k[0] = n[0] && System.String.Equals(k, n))
            then
                v <- c.Value
                found <- true
            else
                c <- c.Next

        found || c.Top.TryGetValue(n, &v)

    /// the names bound over the top level, nearest first, each once
    member this.Locals() : (string * Value) list =
        let seen = System.Collections.Generic.HashSet<string>()
        let cells = ResizeArray<string * Value>()
        let mutable c = this

        while not (isNull c.Name) do
            if seen.Add c.Name then
                cells.Add(c.Name, c.Value)

            c <- c.Next

        List.ofSeq cells

    /// the top level's names
    member this.Globals() : Env =
        let mutable c = this

        while not (isNull c.Name) do
            c <- c.Next

        c.Top

    /// every name the scope holds, the nearest bind of each
    member this.ToMap() : Env =
        let cells = ResizeArray<string * Value>()
        let mutable c = this

        while not (isNull c.Name) do
            cells.Add(c.Name, c.Value)
            c <- c.Next

        let mutable m = c.Top

        for i in cells.Count - 1 .. -1 .. 0 do
            let (n, v) = cells[i]
            m <- Map.add n v m

        m

#if WEIR_MONITOR
// the type-conformance monitor [D:type-monitor]: this build checks every
// node's value against the node's type, head only, never forcing; findings
// go to a file under WEIR_MONITOR_OUT and eval carries on
module Monitor =
    open System.Collections.Generic
    open System.Threading

    let private dir = System.Environment.GetEnvironmentVariable "WEIR_MONITOR_OUT"
    let private enabled = not (System.String.IsNullOrEmpty dir)

    let private control =
        System.Environment.GetEnvironmentVariable "WEIR_MONITOR_CONTROL" = "1"

    let mutable private concrete = 0L
    let mutable private row = 0L
    let mutable private wildcard = 0L
    let mutable private frozenLists = 0L
    let mutable private frozenConcrete = 0L
    let mutable private frozenWildcard = 0L
    let mutable private classChecks = 0L
    let mutable private hooked = 0
    let mutable private flushed = 0
    let private gate = obj ()
    let private skipped = Dictionary<string, int64>()
    let private alarms = Dictionary<string, struct (int64 * string)>()
    let private frozenAlarms = Dictionary<string, struct (int64 * string)>()

    let private seen =
        System.Runtime.CompilerServices.ConditionalWeakTable<obj, HashSet<Ty>>()

    [<Struct>]
    type private Outcome =
        | Fits
        | RowFits
        | Wild
        | Skip of name: string
        | Bad of detail: string

    let private tag (v: Value) : string =
        if obj.ReferenceEquals(v, null) then
            "null"
        else
            match v with
            | VInt _ -> "VInt"
            | VFloat _ -> "VFloat"
            | VDur _ -> "VDur"
            | VInstant _ -> "VInstant"
            | VUuid _ -> "VUuid"
            | VSize _ -> "VSize"
            | VBytes _ -> "VBytes"
            | VStr _ -> "VStr"
            | VSecret _ -> "VSecret"
            | VBool _ -> "VBool"
            | VUnit -> "VUnit"
            | VRecord _ -> "VRecord"
            | VUnion _ -> "VUnion"
            | VSeq _ -> "VSeq"
            | VMap _ -> "VMap"
            | VTuple _ -> "VTuple"
            | VClosure _ -> "VClosure"
            | VClosurePat _ -> "VClosurePat"
            | VBuiltin _ -> "VBuiltin"
            | VProc _ -> "VProc"
            | VServer _ -> "VServer"

    let private head (ty: Ty) : string =
        match ty with
        | TFun _ -> "fun"
        | TSeqK(_, k) when isDataKind k -> "list"
        | TSeq _ -> "seq"
        | TTuple es -> $"tuple{es.Length}"
        | TNamed(n, _) -> n
        | TVar _ -> "'var"
        | TRowVar _ -> "{..}"
        | t -> formatTy t

    let private names (fs: (string * 'a) list) : string =
        fs |> List.map fst |> List.sort |> String.concat ","

    let private fitsDef (v: Value) (d: TypeDef) : bool =
        match d, v with
        | Record r, VRecord(n, fs) -> n = r.Name && names fs = names r.Fields
        | Union u, VUnion(c, p) -> u.Cases |> List.exists (fun (cn, cp) -> cn = c && cp.IsSome = p.IsSome)
        | _ -> false

    let private describe (v: Value) : string =
        match v with
        | VRecord(n, fs) -> $"record '{n}' {{{names fs}}}"
        | VUnion(c, p) -> if p.IsSome then $"case {c} with a payload" else $"case {c}"
        | VTuple vs -> $"tuple of {vs.Length}"
        | _ -> tag v

    let private conforms (ty: Ty) (v: Value) : Outcome =
        if obj.ReferenceEquals(v, null) then
            Bad "null"
        else
            match ty, v with
            | TVar _, _ -> Wild
            | TInt, VInt _
            | TFloat, VFloat _
            | TStr, VStr _
            | TBool, VBool _
            | TUnit, VUnit
            | TDur, VDur _
            | TInstant, VInstant _
            | TUuid, VUuid _
            | TSize, VSize _
            | TBytes, VBytes _
            | TSecret, VSecret _ -> Fits
            // a list is in memory [D:list-type]: a lazy sequence under a
            // list's type is a value that does not fit its node
            | TSeqK(_, k), VSeq items when isDataKind k && not (ListView.InMemory items) -> Bad "a lazy seq"
            | TSeq _, VSeq _
            | TFun _, (VClosure _ | VClosurePat _ | VBuiltin _)
            | TNamed("Map", _), VMap _
            | TNamed("Proc", _), VProc _
            | TNamed("Server", _), VServer _
            | TNamed("Option", _), (VUnion("Some", Some _) | VUnion("None", None))
            | TNamed("Result", _), VUnion(("Ok" | "Error"), Some _) -> Fits
            | TTuple es, VTuple vs when es.Length = vs.Length -> Fits
            | TRowVar(_, fs), VRecord(_, vfs) ->
                if fs |> List.forall (fun (f, _) -> vfs |> List.exists (fun (n, _) -> n = f)) then
                    RowFits
                else
                    Bad $"{describe v} lacks a field of {{{names fs}}}"
            | TNamed(n, _), _ when n <> "Map" && n <> "Option" && n <> "Result" && n <> "Proc" && n <> "Server" ->
                match MonitorDefs.find n with
                | [] -> Skip $"no-def:{n}:{tag v}"
                | ds when ds |> List.exists (fitsDef v) -> Fits
                | _ -> Bad(describe v)
            | _ -> Bad(describe v)

    let private trace =
        System.Environment.GetEnvironmentVariable "WEIR_MONITOR_TRACE" = "1"

    let private bump (d: Dictionary<string, struct (int64 * string)>) (key: string) (example: unit -> string) =
        lock gate (fun () ->
            match d.TryGetValue key with
            | true, struct (n, ex) -> d[key] <- struct (n + 1L, ex)
            | _ ->
                let where =
                    if trace then
                        " @ "
                        + System.Environment.StackTrace.Replace('\n', '|').Replace('\t', ' ').Replace('\r', ' ')
                    else
                        ""

                d[key] <- struct (1L, example () + where))

    let private flush () : unit =
        if Interlocked.Exchange(&flushed, 1) = 0 then
            try
                let lines = ResizeArray<string>()
                let argv = System.Environment.GetCommandLineArgs() |> String.concat " "
                lines.Add $"argv\t{argv.Replace('\t', ' ').Replace('\n', ' ')}"
                lines.Add $"count\tconcrete\t{concrete}"
                lines.Add $"count\trow\t{row}"
                lines.Add $"count\twildcard\t{wildcard}"
                lines.Add $"count\tfrozen-lists\t{frozenLists}"
                lines.Add $"count\tfrozen-concrete\t{frozenConcrete}"
                lines.Add $"count\tfrozen-wildcard\t{frozenWildcard}"
                lines.Add $"count\tclass\t{classChecks}"

                lock gate (fun () ->
                    for KeyValue(k, n) in skipped do
                        lines.Add $"skip\t{k}\t{n}"

                    for KeyValue(k, struct (n, ex)) in alarms do
                        lines.Add $"alarm\t{k}\t{n}\t{ex}"

                    for KeyValue(k, struct (n, ex)) in frozenAlarms do
                        lines.Add $"frozen\t{k}\t{n}\t{ex}")

                System.IO.Directory.CreateDirectory dir |> ignore

                let name =
                    $"{System.Environment.ProcessId}-{System.Diagnostics.Stopwatch.GetTimestamp()}.tsv"

                System.IO.File.WriteAllLines(System.IO.Path.Combine(dir, name), lines)
            with _ ->
                ()

    let private probeFrozen (te: TypedExpr) (elem: Ty) (items: Value list) : unit =
        let fresh =
            lock gate (fun () ->
                let set = seen.GetValue(box items, fun _ -> HashSet<Ty>())
                set.Add elem)

        if fresh then
            Interlocked.Increment(&frozenLists) |> ignore

            for e in items do
                match conforms elem e with
                | Fits
                | RowFits -> Interlocked.Increment(&frozenConcrete) |> ignore
                | Wild
                | Skip _ -> Interlocked.Increment(&frozenWildcard) |> ignore
                // the argv law: a command's argument list is typed seq<string>
                // and takes these scalars too
                | Bad _ when
                    (match te.Kind, elem, e with
                     | TEList _, TStr, (VSecret _ | VUuid _ | VInt _ | VBool _) -> true
                     | _ -> false)
                    ->
                    lock gate (fun () ->
                        match skipped.TryGetValue "argv-scalar" with
                        | true, n -> skipped["argv-scalar"] <- n + 1L
                        | _ -> skipped["argv-scalar"] <- 1L)
                | Bad detail ->
                    bump frozenAlarms $"{te.Kind.GetType().Name} {head elem}\t{tag e}" (fun () ->
                        $"{te.Span.Start.Line}:{te.Span.Start.Col} want {formatTy elem}, got {detail}")

    // the erased classes, at the builtins that rely on them: the node check
    // cannot see `==` on a float, which answers a well-typed bool
    let rec private eqOffender (v: Value) : string option =
        match v with
        // a list compares, element by element [D:list-type]; a sequence
        // that is not in memory has no business under `==`
        | VSeq items ->
            if ListView.InMemory items then
                items |> Seq.tryPick eqOffender
            else
                Some "a lazy seq"
        | VMap _
        | VClosure _
        | VClosurePat _
        | VBuiltin _ -> Some(tag v)
        | VStr "control" when control -> Some "control"
        // Eq-admitted by design, seq inside and all [D:plan-apply]
        | VRecord("Plan", _) -> None
        | VUnion(c, _) when
            MonitorDefs.find "PlanOp"
            |> List.exists (function
                | Union u -> u.Cases |> List.exists (fun (n, _) -> n = c)
                | _ -> false)
            ->
            None
        | VRecord(_, fs) -> fs |> List.tryPick (fun (_, f) -> eqOffender f)
        | VUnion(_, Some p) -> eqOffender p
        | VTuple vs -> vs |> List.tryPick eqOffender
        | _ -> None

    let rec private showOffender (v: Value) : string option =
        match v with
        | VClosure _
        | VClosurePat _
        | VBuiltin _ -> Some(tag v)
        | VStr "control" when control -> Some "control"
        | VRecord(_, fs) -> fs |> List.tryPick (fun (_, f) -> showOffender f)
        | VUnion(_, Some p) -> showOffender p
        | VTuple vs -> vs |> List.tryPick showOffender
        | VMap m ->
            m
            |> Map.toList
            |> List.tryPick (fun (k, x) -> showOffender k |> Option.orElse (showOffender x))
        | VSeq items ->
            match box items with
            | :? (Value list) as l -> l |> List.tryPick showOffender
            | _ -> None
        | _ -> None

    let private classCheck (cls: string) (site: string) (offender: string option) : unit =
        match offender with
        | None -> Interlocked.Increment(&classChecks) |> ignore
        | Some t -> bump alarms $"class {cls}\t{site}\t{t}" (fun () -> "")

    let eqCheck (op: string) (a: Value) (b: Value) : unit =
        if enabled then
            try
                classCheck "Eq" op (eqOffender a |> Option.orElse (eqOffender b))
            with _ ->
                ()

    let showCheck (v: Value) : unit =
        if enabled then
            try
                classCheck "Show" "show" (showOffender v)
            with _ ->
                ()

    let check (te: TypedExpr) (v: Value) : Value =
        if not enabled then
            v
        else
            let v =
                match te.Kind with
                | TEInt 424242L when control -> VStr "control"
                | _ -> v

            try
                if Interlocked.Exchange(&hooked, 1) = 0 then
                    System.AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> flush ())
                    Session.monitorFlush <- flush

                match conforms te.Ty v with
                | Fits -> Interlocked.Increment(&concrete) |> ignore
                | RowFits -> Interlocked.Increment(&row) |> ignore
                | Wild -> Interlocked.Increment(&wildcard) |> ignore
                | Skip name ->
                    lock gate (fun () ->
                        match skipped.TryGetValue name with
                        | true, n -> skipped[name] <- n + 1L
                        | _ -> skipped[name] <- 1L)
                | Bad detail ->
                    bump alarms $"{te.Kind.GetType().Name}\t{head te.Ty}\t{tag v}" (fun () ->
                        $"{te.Span.Start.Line}:{te.Span.Start.Col} want {formatTy te.Ty}, got {detail}")

                match te.Ty, v with
                | TSeq elem, VSeq items ->
                    match box items with
                    | :? (Value list) as l -> probeFrozen te elem l
                    | :? (Value[]) as a when a.Length <= 4096 -> probeFrozen te elem (List.ofArray a)
                    | _ -> ()
                | _ -> ()
            with _ ->
                ()

            v
#endif

/// the parameter names a function value still takes [D:partial-echo] —
/// the closure's own binder, then its body's lambda chain; a builtin or
/// a pattern binder names nothing
let closureParamNames (v: Value) : string list =
    match v with
    | VClosure(p, body, _) -> p :: Check.lambdaParamNames body
    | _ -> []

// One renderer, limits threaded [D:repl-echo]: show keeps its shipped
// constants byte-identical (20 items, "; ...", unclipped strings); the
// REPL echo runs the same core tighter (10, "; …", 120-char clip,
// depth bound). Forcing is bounded at MaxItems+1 per level either way.
type private RenderLimits = {
    MaxItems: int
    MaxStr: int option
    MaxDepth: int
    Ellipsis: string
    /// a seq nothing has forced yet is enumerated to be shown; false
    /// renders it as `<lazy seq>` at any depth, so looking runs nothing
    Forces: bool
}

let private showLimits =
    // depth-bounded like the equality walk [D:eq-depth]: a legally-built
    // deeply-nested value (an Option-linked record folded 100k deep)
    // once overflowed the stack through this recursive renderer too —
    // show / interpolation / a to-json error all reach formatValue. 100
    // clears every real value (the corpus max is ~11); past it the
    // guard renders an ellipsis rather than crashing.
    {
        MaxItems = 20
        MaxStr = None
        MaxDepth = 100
        Ellipsis = "; ..."
        Forces = true
    }

let private echoLimits = {
    MaxItems = 10
    MaxStr = Some 120
    MaxDepth = 8
    Ellipsis = "; …"
    Forces = true
}

// a look that runs nothing [D:one-value-renderer]: the echo's clips, and a
// seq nobody forced stays unforced — a debugger's pane must not start the
// command a lazy value stands for
let private inspectLimits = {
    echoLimits with
        MaxItems = 20
        Forces = false
}

// ordered-field access [D:record-order]: a linear scan — record widths
// are single digits and the scan beat the Map it replaced; recSet
// replaces in place, so a copy-and-update keeps the field's position
let recTryGet (name: string) (fields: (string * Value) list) : Value option =
    fields |> List.tryPick (fun (k, v) -> if k = name then Some v else None)

let recGet (name: string) (fields: (string * Value) list) : Value =
    match recTryGet name fields with
    | Some v -> v
    | None -> unreachable $"record field '{name}' missing"

let recSet (name: string) (value: Value) (fields: (string * Value) list) : (string * Value) list =
    fields |> List.map (fun (k, v) -> if k = name then (k, value) else (k, v))

let rec private formatWith (lim: RenderLimits) (depth: int) (v: Value) : string =
    if depth > lim.MaxDepth then
        "…"
    else
        let sub = formatWith lim (depth + 1)

        match v with
        | VInt n -> string n
        | VFloat f -> formatFloat f
        | VDur n -> formatDuration n
        | VInstant n -> formatInstant n
        | VUuid g -> formatUuid g
        | VSize b -> formatSize b
        // a summary, never content [D:bytes]: raw bytes must not reach
        // a terminal; Bytes.toBase64 is the deliberate conversion
        | VBytes b -> $"<{formatSize (int64 b.Length)}>"
        // always *** [D:secret]; because this is the one recursive
        // renderer, a Secret inside a shown record / union / tuple /
        // seq renders *** too (sub calls back here)
        | VSecret _ -> "***"
        | VStr s ->
            let raw, clipped =
                match lim.MaxStr with
                | Some m when CodePoints.length s > m -> CodePoints.head s m, true
                | _ -> s, false

            // the escaped form past the string ceiling is refused in
            // weir's words, sized [D:int-narrowing]
            if int64 raw.Length * 2L + 3L > maxStrLen then
                let mutable chars = int64 raw.Length + 2L

                for c in raw do
                    match c with
                    | '\\'
                    | '"'
                    | '\n'
                    | '\r'
                    | '\t' -> chars <- chars + 1L
                    | _ -> ()

                if chars > maxStrLen then
                    failwith (strTooLarge "show" chars)

            let escaped =
                raw
                    .Replace("\\", "\\\\")
                    .Replace("\"", "\\\"")
                    .Replace("\n", "\\n")
                    .Replace("\r", "\\r") // [D:tty-echo-strict]
                    .Replace("\t", "\\t")

            let tail = if clipped then "…" else ""
            $"\"{escaped}{tail}\""
        | VBool true -> "true"
        | VBool false -> "false"
        | VRecord(name, fields) ->
            // a request's URL shows its userinfo masked [D:url-redact-show];
            // the value itself is unchanged and still sent
            let shownField k v =
                match name, k, v with
                | "HttpRequest", "url", VStr s -> sub (VStr(Http.redactUrl s))
                | _ -> sub v

            let body =
                fields
                |> Seq.map (fun (k, v) -> $"{k} = {shownField k v}")
                |> String.concat "; "

            "{ " + body + " }"
        | VUnion(case, None) -> case
        | VUnion(case, Some payload) ->
            let inner = sub payload

            match payload with
            | VInt _
            | VStr _
            | VBool _
            // a tuple renders its own parens: `Some (1, 2)`, never `Some ((1, 2))`
            | VTuple _ -> $"{case} {inner}"
            | _ -> $"{case} ({inner})"
        | VMap entries ->
            // sorted by construction (F# Map iterates in key order), so
            // output is deterministic; keys and values both recurse (a
            // string key escapes, a Secret masks) [D:map-keys]
            let shown = entries |> Seq.truncate (lim.MaxItems + 1) |> List.ofSeq

            let body =
                shown
                |> List.truncate lim.MaxItems
                |> List.map (fun kv -> $"({sub kv.Key}, {sub kv.Value})")
                |> String.concat "; "

            let ellipsis = if shown.Length > lim.MaxItems then lim.Ellipsis else ""
            "map [" + body + ellipsis + "]"
        | VSeq items when
            not lim.Forces
            && (match items with
                | :? (Value list)
                | :? System.Collections.Generic.ICollection<Value> -> false
                | _ -> true)
            ->
            "<lazy seq>"
        | VSeq items ->
            let shown = items |> Seq.truncate (lim.MaxItems + 1) |> List.ofSeq

            let body = shown |> List.truncate lim.MaxItems |> List.map sub |> String.concat "; "

            let ellipsis = if shown.Length > lim.MaxItems then lim.Ellipsis else ""
            $"[{body}{ellipsis}]"
        | VClosure _
        | VClosurePat _ -> "<fun>"
        | VBuiltin _ -> "<builtin>"
        | VProc h ->
            // queryable after the scope killed it (Kill leaves HasExited
            // readable); the guard is for a disposed handle only
            let state =
                try
                    if h.Proc.HasExited then
                        $"exited {h.Proc.ExitCode}"
                    else
                        "running"
                with _ ->
                    "exited"

            $"proc(pid={h.Proc.Id}, {state})"
        | VServer h ->
            let state = if h.Closed then "closed" else "listening"
            $"server(port={h.Port}, {state})"
        | VUnit -> "()"
        | VTuple items -> "(" + (items |> List.map sub |> String.concat ", ") + ")"

// a container whose rendering crosses the string ceiling: the same
// refusal [D:int-narrowing]
let formatValue (v: Value) : string =
    guardStrBuild "show" (fun () -> formatWith showLimits 0 v)

/// a value as a debugger's pane shows it [D:one-value-renderer]: the one
/// renderer under limits that force nothing — an unforced seq is
/// `<lazy seq>` wherever it sits, strings and containers clipped
let inspectValue (v: Value) : string = formatWith inspectLimits 0 v

// ---- plan/apply capture [D:plan-apply] ------------------------------
// A `plan` block runs its body but captures external mutations as PlanOp
// values instead of performing them. The interpreter holds the running
// Value at each mutation builtin, so the interception is a thread-local
// capture stack the mutation builtins consult: when active, append an
// PlanOp and return VUnit; ambient reads (fs.read/env/clock/query-net)
// ignore it and run. Nested plans compose — each pushes its own frame
// and the top frame captures. The stack is per-thread so pmap arms
// cannot cross-contaminate captures. PlanOp is a `VUnion(case, payload)`
// value (the prelude `PlanOp` type), so equality/show/masking ride the
// existing Value machinery [D:secret].
// one node of the guard's component tries [D:plan-guard-linear]: the
// target index keys a path's components (Target: a target here; Below:
// a target under it), the link cache keys the components as written
// (Resolved: where a link at that prefix leads, null for no link)
[<AllowNullLiteral>]
type private GuardNode(comparer: System.Collections.Generic.IEqualityComparer<string>) =
    let mutable kids: System.Collections.Generic.Dictionary<string, GuardNode> = null

    /// the child on edge `k`, or null
    member _.Find(k: string) : GuardNode =
        if isNull kids then
            null
        else
            match kids.TryGetValue k with
            | true, n -> n
            | _ -> null

    member _.Add(k: string, n: GuardNode) =
        if isNull kids then
            kids <- System.Collections.Generic.Dictionary(comparer)

        kids[k] <- n

    member _.IsEmpty = isNull kids

    member val Target: string = null with get, set
    member val Below: string = null with get, set
    member val Resolved: string = null with get, set

// one node of a plan's simulated filesystem [D:plan-preconditions]: what
// the captured ops have made of a path — State 0 unknown (the layer
// below decides), 1 file, 2 directory, 3 absent; Cleared: nothing below
// it in the layer beneath counts any more (deleted, overwritten, a fresh
// copy); Mirror: the path whose layer-beneath contents back this
// subtree (a copied or moved directory); Link: the target of a symlink
// an op moved here — a moved link stays a link
[<AllowNullLiteral>]
type private SimNode(comparer: System.Collections.Generic.IEqualityComparer<string>) =
    let mutable kids: System.Collections.Generic.Dictionary<string, SimNode> = null

    member _.Find(k: string) : SimNode =
        if isNull kids then
            null
        else
            match kids.TryGetValue k with
            | true, n -> n
            | _ -> null

    member _.Add(k: string, n: SimNode) =
        if isNull kids then
            kids <- System.Collections.Generic.Dictionary(comparer)

        kids[k] <- n

    member _.Clear() = kids <- null

    member _.Names: string list = if isNull kids then [] else List.ofSeq kids.Keys

    member val State = 0 with get, set
    member val Cleared = false with get, set
    member val Mirror: string = null with get, set
    member val Link: string = null with get, set

    member this.Clone() : SimNode =
        let n =
            SimNode(comparer, State = this.State, Cleared = this.Cleared, Mirror = this.Mirror, Link = this.Link)

        for k in this.Names do
            n.Add(k, this.Find(k).Clone())

        n

type private PlanFrame = {
    Ops: ResizeArray<Value>
    // the filesystem as the captured ops leave it, over the real one
    // (or an enclosing plan's) [D:plan-preconditions]
    Sim: SimNode
    // the target paths captured mutations change [D:plan-apply]: a
    // later read at, under, or — for a listing — above one is
    // known-after-apply and refused [D:plan-stale-reads]. Indexed
    // [D:plan-guard-index] as a component trie [D:plan-guard-linear]:
    // each target's comparison keys (as written, and through symlinks
    // [D:plan-guard-links]) mark their node with the path a refusal
    // names and every ancestor node with a target below, so a read
    // costs one walk of its components, never a scan of the captured
    // ops. Session-resolved so a relative read matches an earlier
    // relative write.
    Index: GuardNode
    // the link cache [D:plan-guard-linear]: every prefix is resolved
    // once per plan
    Links: GuardNode
    // the simulation's link cache [D:plan-preconditions]: a real path
    // to its symlink's target, null for no link — read once per plan
    SimLinks: System.Collections.Generic.Dictionary<string, string>
    // a directory copy or move, or a link move, was captured: some
    // simulated path is backed by another real one (or is a link), so
    // the real filesystem alone may not say a path holds no link
    mutable Mirrored: bool
    // the file identities in-place writes target [D:plan-guard-inode]:
    // (device, inode) — the Windows file index — to the path a
    // refusal names
    Files: System.Collections.Generic.Dictionary<struct (uint64 * uint64), string>
    // `within tmp` dirs opened inside this plan [D:plan-within-tmp]:
    // deleted when their scope closes, before any apply
    TmpRoots: ResizeArray<string>
}

// a file's identity [D:plan-guard-inode]: (device, inode) through
// statx on Linux (one layout on every architecture) and stat on macOS
// (the 64-bit-inode entry point on x64), (volume serial, file index)
// through GetFileInformationByHandle on Windows; None when the path is
// absent or unreadable. A final link is followed, as a read follows it
module private FileId =
    open System.Runtime.InteropServices

    [<DllImport("libc", SetLastError = true)>]
    extern int private statx(int dirfd, string path, int flags, uint mask, byte[] buf)

    [<DllImport("libc", EntryPoint = "stat", SetLastError = true)>]
    extern int private statMac(string path, byte[] buf)

    [<DllImport("libc", EntryPoint = "stat$INODE64", SetLastError = true)>]
    extern int private statMacX64(string path, byte[] buf)

    [<DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)>]
    extern nativeint private CreateFileW(
        string name,
        uint access,
        uint share,
        nativeint security,
        uint disposition,
        uint flags,
        nativeint template
    )

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private GetFileInformationByHandle(nativeint handle, byte[] info)

    [<DllImport("kernel32.dll", SetLastError = true)>]
    extern bool private CloseHandle(nativeint handle)

    let private AT_FDCWD = -100
    let private STATX_INO = 0x100u

    let private u32 (b: byte[]) (at: int) =
        uint64 (System.BitConverter.ToUInt32(b, at))

    let private u64 (b: byte[]) (at: int) = System.BitConverter.ToUInt64(b, at)

    let ofPath (path: string) : struct (uint64 * uint64) voption =
        try
            if System.OperatingSystem.IsWindows() then
                // no access, every share mode, OPEN_EXISTING, BACKUP_SEMANTICS
                let h = CreateFileW(path, 0u, 7u, 0n, 3u, 0x02000000u, 0n)

                if h = -1n then
                    ValueNone
                else
                    try
                        let info = Array.zeroCreate<byte> 52

                        if GetFileInformationByHandle(h, info) then
                            ValueSome(struct (u32 info 28, (u32 info 44 <<< 32) ||| u32 info 48))
                        else
                            ValueNone
                    finally
                        CloseHandle h |> ignore
            elif System.OperatingSystem.IsMacOS() then
                let buf = Array.zeroCreate<byte> 256

                let rc =
                    if RuntimeInformation.ProcessArchitecture = Architecture.X64 then
                        statMacX64 (path, buf)
                    else
                        statMac (path, buf)

                if rc = 0 then
                    ValueSome(struct (u32 buf 0, u64 buf 8))
                else
                    ValueNone
            else
                let buf = Array.zeroCreate<byte> 256

                if statx (AT_FDCWD, path, 0, STATX_INO, buf) = 0 then
                    ValueSome(struct ((u32 buf 136 <<< 32) ||| u32 buf 140, u64 buf 32))
                else
                    ValueNone
        with _ ->
            ValueNone

module PlanMode =
    let private stack = new System.Threading.ThreadLocal<PlanFrame list>(fun () -> [])

    /// is a plan currently capturing on this thread?
    let active () = not (List.isEmpty stack.Value)

    let private norm (p: string) =
        let t = System.IO.Path.TrimEndingDirectorySeparator p
        if t = "" then p else t

    /// `p` equals `root` or lies below it, segment-wise. On Windows both
    /// separators count and case folds — the filesystem's own rules, so
    /// `C:\a/B` is under `c:\A` [D:plan-guard-windows]
    let pathWithinOn (windows: bool) (root: string) (p: string) =
        let key (s: string) =
            let s = if windows then s.Replace('/', '\\') else s
            let sep = if windows then '\\' else '/'

            if s.Length > 1 && s[s.Length - 1] = sep then
                s.TrimEnd sep
            else
                s

        let cmp =
            if windows then
                System.StringComparison.OrdinalIgnoreCase
            else
                System.StringComparison.Ordinal

        let r, p = key root, key p
        let sep = if windows then "\\" else "/"

        System.String.Equals(p, r, cmp)
        || p.StartsWith((if r.EndsWith sep then r else r + sep), cmp)

    let private windows = System.OperatingSystem.IsWindows()

    let private within (root: string) (p: string) = pathWithinOn windows root p

    let private sep = if windows then '\\' else '/'

    // case folds where the filesystem does [D:plan-guard-links]: Windows,
    // and macOS, whose default volumes are case-insensitive — a
    // case-sensitive macOS volume over-refuses, it never misses
    let private comparer =
        if windows || System.OperatingSystem.IsMacOS() then
            System.StringComparer.OrdinalIgnoreCase
        else
            System.StringComparer.Ordinal

    // the comparison key: one separator spelling, no trailing separator
    let private keyOf (p: string) =
        let s = if windows then p.Replace('/', '\\') else p

        if s.Length > 1 && s[s.Length - 1] = sep then
            s.TrimEnd sep
        else
            s

    // a key's components, the trie's edges: the root separator is the
    // empty first component, so `/` is [""] and `/a` is [""; "a"]
    let private parts (k: string) : string[] =
        if k = string sep then [| "" |] else k.Split sep

    // the symlink a path names, or None (absent, not a link, unreadable)
    let private linkOf (p: string) : string option =
        try
            match System.IO.FileInfo(p).LinkTarget with
            | null -> None
            | t -> Some t
        with _ ->
            None

    /// `p` (absolute) with the symlinks among its existing components
    /// resolved [D:plan-guard-links]; components that do not exist stay
    /// as written. `followLeaf = false` keeps the last component as is
    /// — a delete or move acts on a link itself. A loop stops resolving
    /// after 40 links (the kernel's own bound). Each prefix as written
    /// is resolved once per plan, through `cache` [D:plan-guard-linear]
    /// — a path costs one lookup per component, a lstat only for the
    /// components no earlier path reached
    let private resolveLinks (cache: GuardNode) (followLeaf: bool) (p: string) : string =
        let split (s: string) =
            s.Split([| '/'; sep |], System.StringSplitOptions.RemoveEmptyEntries)

        let hops = ref 0

        let rec walk (root: string) (comps: string[]) (followLast: bool) : string =
            let mutable node =
                match cache.Find root with
                | null ->
                    let n = GuardNode(System.StringComparer.Ordinal, Resolved = root)
                    cache.Add(root, n)
                    n
                | n -> n

            // the walk so far is `baseR` plus comps[from .. i-1]: a node
            // that is no link keeps no string, so a cached walk builds
            // one path, not one per component
            let mutable baseR = node.Resolved
            let mutable from = 0
            // nothing under a path that is not there is a link: once a
            // component is missing the rest stand as written, unasked —
            // asking built the whole path again for each of them
            // [D:plan-guard-linear]
            let mutable gone = false

            let upTo (i: int) =
                if i <= from then
                    baseR
                else
                    System.IO.Path.Combine(Array.append [| baseR |] comps[from .. i - 1])

            for i in 0 .. comps.Length - 1 do
                let part = comps[i]

                if i < comps.Length - 1 || followLast then
                    match node.Find part with
                    | null ->
                        let resolved =
                            if gone then
                                null
                            else
                                let parent = upTo i
                                let here = System.IO.Path.Combine(parent, part)

                                match linkOf here with
                                | Some target when hops.Value < 40 ->
                                    hops.Value <- hops.Value + 1
                                    let full = System.IO.Path.GetFullPath(System.IO.Path.Combine(parent, target))
                                    let r = System.IO.Path.GetPathRoot full
                                    walk r (split (full.Substring r.Length)) true
                                | Some _ -> null
                                | None ->
                                    gone <- not (System.IO.File.Exists here || System.IO.Directory.Exists here)
                                    null

                        let n = GuardNode(System.StringComparer.Ordinal, Resolved = resolved)
                        node.Add(part, n)
                        node <- n

                        if not (isNull resolved) then
                            baseR <- resolved
                            from <- i + 1
                    | n ->
                        node <- n

                        if not (isNull n.Resolved) then
                            baseR <- n.Resolved
                            from <- i + 1

            upTo comps.Length

        let full = System.IO.Path.GetFullPath p
        let root = System.IO.Path.GetPathRoot full
        walk root (split (full.Substring root.Length)) followLeaf

    // the keys a path compares under: as written, its directory resolved,
    // and — for an op or read that follows a final link — fully resolved
    let private keysOf (cache: GuardNode) (followLeaf: bool) (p: string) : string list =
        let lexical = keyOf (norm p)

        let resolved =
            try
                [
                    keyOf (resolveLinks cache false p)
                    if followLeaf then
                        keyOf (resolveLinks cache true p)
                ]
            with _ -> []

        List.distinct (lexical :: resolved)

    // the outermost frame's link cache — one per plan nest
    let private linkCache () =
        match List.tryLast stack.Value with
        | Some f -> f.Links
        | None -> unreachable "PlanMode.linkCache with no active frame"

    // mark a key's node with its target and every ancestor node with a
    // target below [D:plan-guard-linear]; the first target recorded wins
    let private index (frame: PlanFrame) (k: string) (shown: string) =
        let comps = parts k
        let mutable node = frame.Index

        for i in 0 .. comps.Length - 1 do
            node <-
                match node.Find comps[i] with
                | null ->
                    let n = GuardNode(comparer)
                    node.Add(comps[i], n)
                    n
                | n -> n

            if i < comps.Length - 1 then
                if isNull node.Below then
                    node.Below <- shown
            elif isNull node.Target then
                node.Target <- shown

    /// run f while a fresh capture frame is on top; returns the captured
    /// Ops in capture order (the frame is popped on every exit)
    let capturing (f: unit -> unit) : Value list =
        let frame = {
            Ops = ResizeArray()
            Sim = SimNode(comparer)
            Index = GuardNode(comparer)
            Links = GuardNode(System.StringComparer.Ordinal)
            SimLinks = System.Collections.Generic.Dictionary(System.StringComparer.Ordinal)
            Mirrored = false
            Files = System.Collections.Generic.Dictionary()
            TmpRoots = ResizeArray()
        }

        stack.Value <- frame :: stack.Value
        // mirror the frame push into Session's thread-local guard so the
        // process spawn point (compiled before Eval) can refuse an
        // indirect proc that firstPlanRefusal cannot follow (a callable
        // passed as a value) [D:plan-proc-runtime-guard]
        Session.enterPlanGuard ()

        try
            f ()
        finally
            stack.Value <-
                match stack.Value with
                | _ :: rest -> rest
                | [] -> []

            Session.exitPlanGuard ()

        List.ofSeq frame.Ops

    /// a `within tmp` dir opened while planning [D:plan-within-tmp]:
    /// every open frame records it — the dir is gone before any of
    /// those plans can apply
    let noteTmp (dir: string) =
        for frame in stack.Value do
            frame.TmpRoots.Add(norm dir)

    // ---- the simulated filesystem [D:plan-preconditions] ----------------
    // a captured op checks its preconditions against the state the
    // plan's earlier ops leave, exactly as the direct call checks the
    // real filesystem — preview == apply. Kinds: 0 absent, 1 file,
    // 2 directory, 4 another entry (a dangling link)

    /// the real filesystem's kind of a path
    let realKind (p: string) : int =
        if System.IO.File.Exists p then 1
        elif System.IO.Directory.Exists p then 2
        elif not (isNull (System.IO.FileInfo(p).LinkTarget)) then 4
        else 0

    let private compsOf (p: string) = parts (keyOf (norm p))

    let private joinComps (comps: string[]) =
        if comps = [| "" |] then
            string sep
        else
            System.String.Join(string sep, comps)

    // one layer's view of a path: the state its ops gave it (0 = the
    // layer below decides), the overlay node there (or null), and the
    // path to ask the layer below (null when nothing below counts)
    let private viewIn (root: SimNode) (p: string) : struct (int * SimNode * string) =
        let comps = compsOf p
        let mutable node = root
        let mutable basePath: string = null
        let mutable baseFrom = 0
        let mutable cleared = false
        let mutable result = ValueNone
        let mutable i = 0

        let below () =
            if cleared then
                null
            elif isNull basePath then
                joinComps comps
            elif baseFrom >= comps.Length then
                basePath
            else
                System.IO.Path.Combine(Array.append [| basePath |] comps[baseFrom..])

        while result.IsNone && i < comps.Length do
            let child = node.Find comps[i]
            let last = i = comps.Length - 1

            if isNull child then
                result <- ValueSome(struct ((if cleared then 3 else 0), null, below ()))
            else
                node <- child

                if child.State = 3 || (child.State = 1 && not last) then
                    result <- ValueSome(struct (3, null, null))
                elif child.State = 1 then
                    result <- ValueSome(struct (1, child, null))
                else
                    if not (isNull child.Mirror) then
                        basePath <- child.Mirror
                        baseFrom <- i + 1
                        cleared <- false
                    elif child.Cleared then
                        cleared <- true

                    if last then
                        let st =
                            if child.State = 2 then 2
                            elif cleared then 3
                            else 0

                        result <- ValueSome(struct (st, child, below ()))

            i <- i + 1

        ValueOption.defaultValue (struct (0, null, p)) result

    // `real` answers for a path no layer decided — the full kind, or
    // only as much of it as the caller asks (one stat for "a directory?")
    let rec private kindWith (real: string -> int) (frames: PlanFrame list) (p: string) : int =
        match frames with
        | [] -> real p
        | f :: outer ->
            match viewIn f.Sim p with
            | struct (3, _, _) -> 0
            | struct (0, _, below) when not (isNull below) -> kindWith real outer below
            | struct (0, _, _) -> 0
            | struct (k, _, _) -> k

    let private kindIn frames p = kindWith realKind frames p

    // the real path a view ends at, for the checks only the real
    // filesystem answers (a dangling link); None when an op made it
    let rec private realPathIn (frames: PlanFrame list) (p: string) : string option =
        match frames with
        | [] -> Some p
        | f :: outer ->
            match viewIn f.Sim p with
            | struct (0, _, below) when not (isNull below) -> realPathIn outer below
            | _ -> None

    // one layer's view of a path walked a component at a time
    // [D:plan-preconditions] — viewIn's loop as a step, so canonIn
    // extends the view of its prefix instead of re-walking it per
    // component: Node, this layer's node (null off the trie); Below, the
    // path to ask the layer below (null when nothing below counts);
    // Dead, no extension is decided below any more (absent or a file)
    [<Struct>]
    type private LayerAt = {
        Node: SimNode
        Below: string
        Cleared: bool
        Dead: bool
    }

    let private layerStart (root: SimNode) = {
        Node = root
        Below = null
        Cleared = false
        Dead = false
    }

    let private layerDead = {
        Node = null
        Below = null
        Cleared = true
        Dead = true
    }

    let private appendComp (b: string) (c: string) =
        if isNull b then c
        elif b.Length > 0 && b[b.Length - 1] = sep then b + c
        else b + string sep + c

    // one component further; also says whether Below jumped (a mirror)
    let private layerStep (s: LayerAt) (c: string) : struct (LayerAt * bool) =
        if s.Dead then
            struct (layerDead, false)
        elif isNull s.Node then
            if s.Cleared then
                struct (layerDead, false)
            else
                struct ({ s with Below = appendComp s.Below c }, false)
        else
            match s.Node.Find c with
            | null ->
                if s.Cleared then
                    struct (layerDead, false)
                else
                    struct ({
                                s with
                                    Node = null
                                    Below = appendComp s.Below c
                            },
                            false)
            | child when child.State = 1 && not (isNull child.Link) ->
                // a moved link: decided here, the node kept for its target
                struct ({ layerDead with Node = child }, false)
            | child when child.State = 3 || child.State = 1 -> struct (layerDead, false)
            | child when not (isNull child.Mirror) ->
                struct ({
                            Node = child
                            Below = child.Mirror
                            Cleared = false
                            Dead = false
                        },
                        true)
            | child when child.Cleared || s.Cleared ->
                struct ({
                            Node = child
                            Below = null
                            Cleared = true
                            Dead = false
                        },
                        false)
            | child ->
                struct ({
                            s with
                                Node = child
                                Below = appendComp s.Below c
                        },
                        false)

    // the path to ask below, or null when this layer decided
    let private layerBelow (s: LayerAt) : string =
        if s.Dead || s.Cleared || isNull s.Below then null
        elif not (isNull s.Node) && s.Node.State = 2 then null
        elif s.Below = "" then string sep
        else s.Below

    let private layerWalk (root: SimNode) (p: string) : LayerAt =
        let mutable s = layerStart root

        for c in compsOf p do
            let struct (n, _) = layerStep s c
            s <- n

        s

    let private layerInput (s: LayerAt) =
        if s.Dead || s.Cleared then null else s.Below

    // every layer's view of one path, innermost (the top frame) first;
    // a layer's input is the path the one above asks below
    let private cursorWalk (frames: PlanFrame[]) (from: int) (into: LayerAt[]) (p: string) =
        let mutable path = p

        for i in from .. frames.Length - 1 do
            if isNull path then
                into[i] <- layerDead
            else
                into[i] <- layerWalk frames[i].Sim path
                path <- layerInput into[i]

    let private cursorStep (frames: PlanFrame[]) (cur: LayerAt[]) (c: string) : LayerAt[] =
        let out = Array.zeroCreate cur.Length
        let mutable i = 0

        while i < cur.Length do
            if i > 0 && isNull (layerInput out[i - 1]) then
                out[i] <- layerDead
                i <- i + 1
            else
                let struct (n, jumped) = layerStep cur[i] c
                out[i] <- n
                i <- i + 1

                // a mirror: the layers beneath now see another path
                if jumped && i < cur.Length then
                    cursorWalk frames i out (layerInput n)
                    i <- cur.Length

        out

    // the symlink target a cursor ends at: a link an op moved there, else
    // the real path's link (`real`) when no layer decided; null for none
    let private cursorLink (cur: LayerAt[]) (p: string) (real: string -> string) : string =
        let mutable path = p
        let mutable link: string = null
        let mutable i = 0

        while not (isNull path) && i < cur.Length do
            let s = cur[i]

            if not (isNull s.Node) && not (isNull s.Node.Link) then
                link <- s.Node.Link
                path <- null
            else
                path <- layerBelow s
                i <- i + 1

        if isNull path then link else real path

    // the entry names a directory holds, before asking each one's kind
    let rec private namesIn (frames: PlanFrame list) (p: string) : string list =
        match frames with
        | [] ->
            try
                System.IO.Directory.EnumerateFileSystemEntries p
                |> Seq.map System.IO.Path.GetFileName
                |> List.ofSeq
            with _ -> []
        | f :: outer ->
            let struct (_, node, below) = viewIn f.Sim p
            let mine = if isNull node then [] else node.Names
            let theirs = if isNull below then [] else namesIn outer below
            List.distinct (mine @ theirs)

    // `p` (absolute) with its symlinks followed as the layers see them,
    // as the kernel resolves a path: an entry no op touched is a link
    // when its real path is one; an entry an op made is one only when an
    // op moved a link there (a plan makes no new links). `followLast =
    // false` keeps the last component — a delete or move acts on a link
    // itself. `..` steps up from the resolved prefix (physical). A loop
    // stops after 40 links, the kernel's bound. Also says whether the
    // last component was a link, and whether a loop stopped it (ELOOP)
    let private canonIn (frames: PlanFrame list) (followLast: bool) (p: string) : struct (string * bool * bool) =
        let seps = [| '/'; sep |]

        let split (s: string) =
            s.Split(seps, System.StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

        let cache =
            match List.tryLast frames with
            | Some f -> f.SimLinks
            | None -> null

        let linkAt (r: string) : string =
            if isNull cache then
                Option.toObj (linkOf r)
            else
                match cache.TryGetValue r with
                | true, t -> t
                | _ ->
                    let t = Option.toObj (linkOf r)
                    cache[r] <- t
                    t

        // the layers' view of each prefix of `cur`, extended a component
        // at a time — linear in depth, not a walk per component
        let layers = Array.ofList frames

        let rootView (root: string) =
            let v = Array.zeroCreate layers.Length
            cursorWalk layers 0 v root
            v

        let full = System.IO.Path.GetFullPath p
        let mutable cur = System.IO.Path.GetPathRoot full
        let mutable views = [ rootView cur ]
        let mutable pending = split (full.Substring cur.Length)
        let mutable hops = 0
        let mutable lastLink = false
        let mutable looped = false

        while not pending.IsEmpty do
            let part = pending.Head
            pending <- pending.Tail

            if part = "." then
                ()
            elif part = ".." then
                match System.IO.Path.GetDirectoryName cur with
                | null -> ()
                | parent ->
                    cur <- parent

                    views <-
                        match views with
                        | _ :: (_ :: _ as up) -> up
                        | vs -> vs
            else
                let next = System.IO.Path.Combine(cur, part)
                let view = cursorStep layers views.Head part

                let target =
                    if pending.IsEmpty && not followLast then
                        null
                    else
                        let t = cursorLink view next linkAt

                        if not (isNull t) && hops >= 40 then
                            looped <- true
                            null
                        else
                            t

                if isNull target then
                    cur <- next
                    views <- view :: views
                else
                    hops <- hops + 1
                    lastLink <- lastLink || pending.IsEmpty

                    if System.IO.Path.IsPathRooted target then
                        let t = System.IO.Path.GetFullPath target
                        cur <- System.IO.Path.GetPathRoot t
                        views <- [ rootView cur ]
                        pending <- split (t.Substring cur.Length) @ pending
                    else
                        pending <- split target @ pending

        struct (cur, lastLink, looped)

    // does a path pass through a copied or moved directory, or a moved
    // link, in any layer?
    let private throughMirror (frames: PlanFrame list) (p: string) : bool =
        let comps = compsOf p

        frames
        |> List.exists (fun f ->
            f.Mirrored
            && (let mutable node = f.Sim
                let mutable hit = false
                let mutable i = 0

                while not hit && not (isNull node) && i < comps.Length do
                    node <- node.Find comps[i]
                    hit <- not (isNull node) && not (isNull node.Mirror && isNull node.Link)
                    i <- i + 1

                hit))

    // the plan-time resolution, with the common case cheap: a path
    // through no copied or moved directory and with no link on its real
    // path (the guard's per-plan link cache [D:plan-guard-linear] — one
    // lookup per component) has nothing to follow
    let private canonPlan (followLast: bool) (p: string) : struct (string * bool) =
        let frames = stack.Value

        let plain =
            not (throughMirror frames p)
            && (try
                    keyOf (resolveLinks (linkCache ()) followLast p) = keyOf (norm p)
                with _ ->
                    false)

        if plain then
            struct (p, false)
        else
            let struct (c, viaLink, _) = canonIn frames followLast p
            struct (c, viaLink)

    let private canon (followLast: bool) (p: string) =
        let struct (c, _) = canonPlan followLast p
        c

    /// a path with its symlinks followed, on the real filesystem
    let realCanon (p: string) : string =
        let struct (c, _, _) = canonIn [] true p
        c

    /// does a path's symlink chain loop (ELOOP) on the real filesystem?
    let realLooped (p: string) : bool =
        let struct (_, _, looped) = canonIn [] true p
        looped

    /// does a path's symlink chain loop (ELOOP) as the plan leaves it?
    let simLooped (p: string) : bool =
        let struct (_, _, looped) = canonIn stack.Value true p
        looped

    /// a path with its symlinks followed, as the plan leaves them
    let simCanon (p: string) : string = canon true p

    // the plan-time kind, and whether a final link dangles
    let private simKindLink (p: string) : struct (int * bool) =
        let struct (c, viaLink) = canonPlan true p

        match kindIn stack.Value c with
        | 0 when viaLink -> struct (1, true)
        | k -> struct (k, false)

    /// the plan-time kind of a path (0 absent, 1 file, 2 dir, 4 other) —
    /// a dangling link is a file row, as realKind reports it, so a delete
    /// or move acts on the link itself
    let simKind (p: string) : int =
        let struct (k, _) = simKindLink p
        k

    /// is the path a directory at plan time?
    let simIsDir (p: string) : bool =
        kindWith (fun p -> if System.IO.Directory.Exists p then 2 else 0) stack.Value (canon true p) = 2

    /// does the plan-time directory hold an entry?
    let simEmptyDir (p: string) : bool =
        let c = canon true p

        namesIn stack.Value c
        |> List.forall (fun n -> kindIn stack.Value (System.IO.Path.Combine(c, n)) = 0)

    /// a dangling link at plan time: a link whose target the plan
    /// removed, or a real one no op has touched — nor its target (a
    /// write through a dangling link creates the target)
    let simDangling (isDangling: string -> bool) (p: string) : bool =
        (let struct (_, dangles) = simKindLink p in dangles)
        || (match realPathIn stack.Value (canon false p), realPathIn stack.Value (canon true p) with
            | Some r, Some _ -> isDangling r
            | _ -> false)

    // the top layer's node for a path, created along the way
    let private ensure (root: SimNode) (p: string) : SimNode =
        let mutable node = root

        for c in compsOf p do
            node <-
                match node.Find c with
                | null ->
                    let n = SimNode(comparer)
                    node.Add(c, n)
                    n
                | n -> n

        node

    let private becomeDir (n: SimNode) =
        if n.State = 0 || n.State = 3 then
            if n.State = 3 then
                n.Cleared <- true

            n.State <- 2

    // every proper ancestor exists as a directory once an entry is made
    let private markParents (root: SimNode) (p: string) =
        let comps = compsOf p
        let mutable node = root

        for i in 0 .. comps.Length - 2 do
            node <- node.Find comps[i]
            becomeDir node

    let private setLeaf (root: SimNode) (p: string) (state: int) =
        let n = ensure root p
        n.Clear()
        n.State <- state
        n.Cleared <- true
        n.Mirror <- null
        n.Link <- null

        if state <> 3 then
            markParents root p

    // the target of the symlink at an entry path as the layers see it —
    // one an op moved there, or a real one no op touched — or null
    let private linkIn (frames: PlanFrame list) (entry: string) : string =
        let layers = Array.ofList frames
        let view = Array.zeroCreate layers.Length
        cursorWalk layers 0 view entry
        cursorLink view entry (fun r -> Option.toObj (linkOf r))

    // a moved link stays a link at its new path
    let private setLink (frames: PlanFrame list) (p: string) (target: string) =
        let top = List.head frames
        setLeaf top.Sim p 1
        (ensure top.Sim p).Link <- target
        top.Mirrored <- true

    // a directory copy: the destination is the source's view, overlay
    // cloned, the layer beneath mirrored
    let private copyTree (frames: PlanFrame list) (src: string) (dst: string) =
        let top = (List.head frames).Sim
        (List.head frames).Mirrored <- true
        let struct (_, node, below) = viewIn top src
        let d = ensure top dst
        d.Clear()

        if not (isNull node) then
            for k in node.Names do
                d.Add(k, node.Find(k).Clone())

        d.State <- 2
        d.Cleared <- true
        d.Mirror <- below
        markParents top dst

    // a captured op's effect on the top layer
    // — on the path its symlinks lead to: a write or mkdir lands where a
    // final link points, a delete or move acts on the link itself
    let private simApply (op: Value) =
        let frames = stack.Value
        let top = (List.head frames).Sim
        let entry = canon false
        let through = canon true

        match op with
        | VUnion(("WriteFile" | "WriteFileAtomic" | "WriteText"), Some(VTuple [ VStr p; _ ])) ->
            setLeaf top (through p) 1
        | VUnion(("DeleteFile" | "DeleteDir" | "DeleteTree"), Some(VStr p)) -> setLeaf top (entry p) 3
        | VUnion("CreateDir", Some(VStr p)) ->
            let p = through p
            becomeDir (ensure top p)
            markParents top p
        | VUnion("CopyFile", Some(VTuple [ VStr _; VStr d ])) -> setLeaf top (entry d) 1
        | VUnion((("MoveFile" | "MoveDir") as case), Some(VTuple [ VStr s; VStr d ])) ->
            let s, d = entry s, entry d
            let link = linkIn frames s

            if not (isNull link) then setLink frames d link
            elif case = "MoveFile" then setLeaf top d 1
            else copyTree frames (through s) d

            setLeaf top s 3
        | VUnion("CopyDir", Some(VTuple [ VStr s; VStr d ])) -> copyTree frames (through s) (entry d)
        | _ -> ()

    // the filesystem paths an PlanOp names (HttpSend names none)
    let private opPaths (op: Value) : string list =
        match op with
        | VUnion(("WriteFile" | "WriteFileAtomic" | "WriteText"), Some(VTuple [ VStr p; _ ])) -> [ p ]
        | VUnion(_, Some(VStr p)) -> [ p ]
        | VUnion(_, Some(VTuple [ VStr a; VStr b ])) -> [ a; b ]
        | _ -> []

    /// append a captured PlanOp to the top frame; record its target paths so
    /// a later read at or under one is refused (known-after-apply). An
    /// PlanOp naming a path under a `within tmp` dir this plan opened is
    /// refused [D:plan-within-tmp]: apply would meet a deleted dir
    /// midway, after earlier ops ran.
    let capture (op: Value) (targets: string list) =
        match stack.Value with
        | frame :: _ ->
            let case =
                match op with
                | VUnion(c, _) -> c
                | _ -> "PlanOp"

            for p in opPaths op do
                match frame.TmpRoots |> Seq.tryFind (fun root -> within root (norm p)) with
                | Some root ->
                    failwith
                        $"plan: this captures a {case} of '{quoteData p}', under the 'within tmp' directory '{quoteData root}' opened inside the plan — that directory is deleted when its scope closes, before Plan.apply runs, so apply would fail midway. Build the content in memory and capture the write to its real destination, or do the tmp work outside the plan"
                | None -> ()

            frame.Ops.Add op
            simApply op

            // a write lands where a final symlink points; a delete or
            // move changes the link itself [D:plan-guard-links]
            let followLeaf =
                case = "WriteFile" || case = "WriteFileAtomic" || case = "WriteText"

            let cache = linkCache ()

            for p in targets do
                let shown = norm p

                for k in keysOf cache followLeaf p do
                    index frame k shown

                // an in-place write changes the file under every hard
                // link to it [D:plan-guard-inode]; an atomic write
                // replaces the inode, so the other links keep their content
                if case = "WriteFile" || case = "WriteText" then
                    match FileId.ofPath p with
                    | ValueSome id -> frame.Files.TryAdd(id, shown) |> ignore
                    | ValueNone -> ()
        | [] -> unreachable "PlanMode.capture with no active frame"

    let private refuse (op: string) (resolvedPath: string) (enclosing: bool, target: string, linked: bool) =
        let where = if enclosing then "an enclosing 'plan'" else "this 'plan'"

        let what =
            if linked then
                $"targets '{target}', the same file (a hard link)"
            elif target = norm resolvedPath then
                "targets it"
            else
                $"targets '{target}'"

        failwith
            $"{op}: known-after-apply — this reads '{resolvedPath}', but an earlier captured mutation in {where} {what}; the read would see stale state (the mutation is a pending PlanOp, not yet applied). Restructure so the read does not depend on a captured write, or move it out of the plan"

    // one walk of a key's components in one frame [D:plan-guard-linear]:
    // the target the key equals, else the shallowest one above it, else
    // — when `below` holds — a target under it
    let private lookup (frame: PlanFrame) (k: string) (below: unit -> bool) : string option =
        let comps = parts k
        let mutable node = frame.Index
        let mutable above: string = null
        let mutable i = 0

        while not (isNull node) && i < comps.Length do
            node <- node.Find comps[i]

            if not (isNull node) && i < comps.Length - 1 && isNull above then
                above <- node.Target

            i <- i + 1

        if isNull node then
            Option.ofObj above
        elif not (isNull node.Target) then
            Some node.Target
        elif not (isNull above) then
            Some above
        elif not (isNull node.Below) && below () then
            Some node.Below
        else
            None

    // the guard's walk [D:plan-guard-links]: every enclosing frame — an
    // inner plan's read sees an outer plan's pending ops as stale too —
    // under every key of the read path; `below` decides a hit for a
    // target below the path
    let private guard (op: string) (resolvedPath: string) (below: unit -> bool) =
        match stack.Value with
        | [] -> ()
        | frames when frames |> List.forall (fun f -> f.Index.IsEmpty) -> ()
        | frames ->
            let keys = keysOf (linkCache ()) true resolvedPath

            // the path's file identity, asked only when a frame holds one
            // [D:plan-guard-inode]
            let id =
                lazy
                    (if frames |> List.exists (fun f -> f.Files.Count > 0) then
                         FileId.ofPath resolvedPath
                     else
                         ValueNone)

            frames
            |> List.indexed
            |> List.tryPick (fun (i, frame) ->
                match keys |> List.tryPick (fun k -> lookup frame k below) with
                | Some t -> Some(i > 0, t, false)
                | None ->
                    match id.Value with
                    | ValueSome fid when frame.Files.Count > 0 ->
                        match frame.Files.TryGetValue fid with
                        | true, t -> Some(i > 0, t, true)
                        | _ -> None
                    | _ -> None)
            |> Option.iter (refuse op resolvedPath)

    /// a read builtin's known-after-apply gate [D:plan-apply]
    /// [D:plan-stale-reads]: inside a plan, reading a path an earlier
    /// captured mutation changed would see stale state (the mutation is
    /// still a pending PlanOp). A point read (one path's content, existence
    /// or metadata) conflicts with a target it equals or lies under (a
    /// captured Dir.deleteAll/move covers the tree), and with a target
    /// below a path that does not exist yet (a captured write would
    /// create it). Other reads run. `op`/`path` name the offender.
    let checkRead (op: string) (resolvedPath: string) =
        guard op resolvedPath (fun () -> not (System.IO.Directory.Exists resolvedPath))

    /// the listing gate (Dir.list/stat, Path.glob, ls) [D:plan-stale-reads]:
    /// a listing of `root` also sees every captured target below it
    let checkTree (op: string) (resolvedRoot: string) = guard op resolvedRoot (fun () -> true)

// The REPL/-e echo [D:repl-echo]: bounded render plus the way-out
// hint. The count shows only when already known (a materialized list)
// — counting a lazy seq would force it.
// the spill tail [D:scoped-procs]: the child's final output — stderr
// first (where diagnostics live), stdout filling the remainder; opened
// shared (the pump holds the write handle and flushes per chunk)
let procTail (h: ProcHandle) : string list =
    // an exited child's spill must be complete before it is read —
    // otherwise a fast exit races the pumps and the final output is
    // missing from the watch error
    (try
        if h.Proc.HasExited then
            h.Drain()
     with _ ->
         ())

    // the spill is bounded by disk, not memory [D:scoped-procs]: read
    // back from the end, at most tailWindow bytes, until n lines are in
    // hand — never the whole file. A line the window cuts keeps its end,
    // marked with a leading … [D:proc-tail-window]
    let tailWindow = 1L <<< 20

    let readLast (n: int) (path: string) : string list =
        let fsO =
            try
                Some(
                    new System.IO.FileStream(
                        path,
                        System.IO.FileMode.Open,
                        System.IO.FileAccess.Read,
                        System.IO.FileShare.ReadWrite ||| System.IO.FileShare.Delete
                    )
                )
            with _ ->
                // an escaped handle's scope removed the spill: its tail is
                // empty, never a crash [D:scoped-procs]
                if System.IO.Directory.Exists h.SpillDir then
                    failwith $"Proc.tail: cannot read the spilled output of pid {h.Proc.Id} at {quoteData path}"

                None

        match fsO with
        | None -> []
        | Some fs ->

            use fs = fs
            let len = fs.Length
            let chunk = 65536L
            let mutable start = len
            let mutable newlines = 0

            // n lines end in at most n+1 newlines back from the end (the
            // trailing one terminates the last line)
            while start > 0L && newlines <= n && len - start < tailWindow do
                let size = min chunk start
                start <- start - size
                let buf = Array.zeroCreate<byte>(int size)
                fs.Position <- start
                let mutable got = 0

                while got < buf.Length do
                    let r = fs.Read(buf, got, buf.Length - got)
                    got <- if r = 0 then buf.Length else got + r

                for b in buf do
                    if b = 10uy then
                        newlines <- newlines + 1

            let cut = start > 0L
            let bytes = Array.zeroCreate<byte>(int (len - start))
            fs.Position <- start
            let mutable got = 0

            while got < bytes.Length do
                let r = fs.Read(bytes, got, bytes.Length - got)
                got <- if r = 0 then bytes.Length else got + r

            // the BOM switch is the start of the file's, as a reader would see it
            use r =
                new System.IO.StreamReader(new System.IO.MemoryStream(bytes), System.Text.Encoding.UTF8, not cut)

            let lines = ResizeArray<string>()
            let mutable line = r.ReadLine()

            while line <> null do
                lines.Add line
                line <- r.ReadLine()

            // the window opened mid-line: that line's start is missing
            if cut && lines.Count > 0 && start > 0L then
                fs.Position <- start - 1L

                if fs.ReadByte() <> 10 then
                    lines[0] <- "…" + lines[0]

            lines |> Seq.skip (max 0 (lines.Count - n)) |> List.ofSeq

    let errT = readLast 100 h.ErrPath

    let outT =
        if errT.Length < 100 then
            readLast (100 - errT.Length) h.OutPath
        else
            []

    errT @ outT

// a one-line rendering of the tail for error messages: lines join
// with ⏎, fzf's convention for multi-line content in a one-line
// message
let procTailLine (h: ProcHandle) : string =
    // the tail decorates another error: an unreadable spill must not
    // replace the error it was decorating
    let t =
        try
            procTail h
        with _ -> []

    match t |> List.skip (max 0 (t.Length - 5)) with
    | [] -> ""
    | lines -> " — last output: " + String.concat " ⏎ " lines

// the echo rule [D:echo-rule]: a forced seq echoes in full (the user
// forced it; the ceiling is their own scrollback); an unforced one
// shows the first N and names Seq.toList — the lever that works and
// renders identically. Forced-ness is the materialized-collection
// probe; the REPL's map-key completion peeks through the same probe,
// so echo and completion agree about what "forced" means
// [D:value-key-complete].
let forcedItems (items: seq<Value>) : Value list option =
    match items with
    | :? (Value list) as l -> Some l
    | :? System.Collections.Generic.ICollection<Value> as c -> Some(List.ofSeq c)
    | _ -> None

/// the footer names the cap in effect [D:echo-cap] — a hardcoded
/// count beside a configurable cap could misstate it
let unforcedHint (cap: int) =
    $"first {cap} shown — Seq.toList to echo everything"

// the -e echo cap [D:echo-cap-100]: the REPL's default (100) — one cap
// everywhere, so `-e` echoes as the REPL does and `#echo` tells the truth
// (the REPL's session cap, which #echo moves, serves its piped echo too)
let echoPipedCap: int option = Some 100

/// echo preparation [D:echo-once]: cache an unforced seq so the table
/// probe and the line rendering enumerate the source once — without
/// this the echoTable-then-echoValue composition re-enumerates, and a
/// bare command's child runs twice per echo
let echoPrep (v: Value) : Value =
    match v with
    | VSeq items when (forcedItems items).IsNone -> VSeq(Seq.cache items)
    | v -> v

// the unforced pull, bounded by the cap [D:echo-cap]: cap+1 when
// capped (so the echo never runs more than it shows), everything when
// uncapped (#echo all is the user's own choice; an infinite seq
// hangs, and the #help line says so)
let private cappedPull (cap: int option) (items: seq<Value>) : Value list * bool =
    match cap with
    | Some c ->
        let shown = items |> Seq.truncate (c + 1) |> List.ofSeq
        shown |> List.truncate c, shown.Length > c
    | None -> items |> List.ofSeq, false

// the data sanitizers live in Types [D:tty-echo-strict] — runtime
// messages quote data through them too [D:error-data-escape]
let sanitizeTtyData (s: string) : string = Weir.Types.sanitizeTtyData s

let sanitizeTtyEcho (s: string) : string = Weir.Types.sanitizeTtyEcho s

/// sanitize data only when the sink is a tty [D:binary-echo] —
/// redirected output (a pipe, a file) stays byte-faithful; a terminal
/// gets the safe rendering
let sanitizeIfTty (redirected: bool) (s: string) : string =
    if redirected then s else sanitizeTtyData s

/// the same for a JSON document [D:json-tty-escape]: at a terminal it is
/// still JSON
let sanitizeJsonIfTty (redirected: bool) (s: string) : string =
    if redirected then s else sanitizeTtyJson s

/// the ONE echo renderer, shared by the REPL echo and the -e echo
/// [D:tty-echo-strict] [D:echo-one-renderer]: at a tty a value's controls
/// render visibly; redirected, the echo is the data channel and stays
/// byte-faithful [D:binary-echo]
let echoRender (redirected: bool) (s: string) : string =
    if redirected then s else sanitizeTtyEcho s

/// stderr at a tty [D:tty-diag-sanitize]: every write rides the data
/// sanitizer, so a diagnostic echoing source, a path or a pattern
/// cannot drive the terminal; weir's own SGR colouring passes
type TtyErrWriter(inner: System.IO.TextWriter) =
    inherit System.IO.TextWriter()
    override _.Encoding = inner.Encoding

    override _.NewLine
        with get () = inner.NewLine
        and set v = inner.NewLine <- v

    override _.Write(c: char) = inner.Write(sanitizeTtyData (string c))

    override _.Write(s: string) =
        if not (isNull s) then
            inner.Write(sanitizeTtyData s)

    override _.Write(buffer: char[], index: int, count: int) =
        inner.Write(sanitizeTtyData (System.String(buffer, index, count)))

    override _.WriteLine() = inner.WriteLine()

    override _.WriteLine(s: string) =
        inner.WriteLine(if isNull s then s else sanitizeTtyData s)

    override _.Flush() = inner.Flush()

// binary content must not reach a terminal [D:binary-echo]: a NUL in
// the echo's pulled prefix marks the value binary, and the echo —
// weir's own rendering choice — refuses with the redirect hint;
// `print` stays the user's decision. The marker is NUL, never strict
// UTF-8, which would misdetect. The probe walks the echoPrep cache,
// so no enumeration is added; an uncapped echo probes a bounded
// prefix (101).
// The probe recurses through containers: a `| complete` record holds
// the command's stdout, so records/tuples/unions/maps need the same
// refusal the seq echo has. Secret renders *** and Bytes renders a
// summary, so neither can leak content and neither is probed.
let echoBinary (cap: int option) (v: Value) : bool =
    let bound =
        match cap with
        | Some c -> c + 1
        | None -> 101

    // depth-bounded like every other value walk [D:eq-depth]: `bound`
    // clips seq width, but a recursive record type is finite in width
    // and not in depth, so an unbounded descent stack-overflows
    // (uncatchably) on a deeply-nested value. Cap at 100, the show
    // renderer's ceiling: a NUL nested past 100 goes undetected, which
    // is strictly better than crashing the process.
    let rec has (depth: int) (v: Value) : bool =
        match v with
        | _ when depth > 100 -> false
        | VStr s -> s.Contains '\u0000'
        | VSeq items -> items |> Seq.truncate bound |> Seq.exists (has (depth + 1))
        | VRecord(_, fields) -> fields |> List.exists (snd >> has (depth + 1))
        | VTuple items -> items |> List.exists (has (depth + 1))
        | VUnion(_, Some payload) -> has (depth + 1) payload
        | VMap entries -> entries |> Map.exists (fun _ x -> has (depth + 1) x)
        | _ -> false

    has 0 v

let echoValue (cap: int option) (v: Value) : string * string option =
    match v with
    | VSeq items ->
        match forcedItems items with
        | Some all ->
            // full at the top level; each element keeps the echo's
            // inner clips (a forced outer may hold a lazy inner —
            // [nats] is forcible and must not hang the echo). The cap
            // never clips a forced seq [D:echo-cap]; forced-ness
            // outranks it.
            let body = all |> List.map (formatWith echoLimits 1) |> String.concat "; "
            $"[{body}]", None
        | None ->
            // one forcing pass — the echo must not enumerate its source
            // twice: materialize the capped prefix, render from that list
            let visible, clipped = cappedPull cap items
            let body = visible |> List.map (formatWith echoLimits 1) |> String.concat "; "

            let ellipsis = if clipped then echoLimits.Ellipsis else ""

            $"[{body}{ellipsis}]", (if clipped then Some(unforcedHint cap.Value) else None)
    | _ -> formatWith echoLimits 0 v, None

// the REPL's table rendering [D:repl-table] — presentation only: show
// stays canonical and every other consumer is untouched; the REPL's
// echo (tty-gated by the caller) renders a seq of same-shaped records
// with scalar fields as aligned columns, and a seq of tuples of scalars
// the same way under its positions `0 1 …` [D:tuple-table]. Cells reuse show's spellings
// except strings, which drop their quotes (a display, not a literal);
// columns are alphabetical (show's own field order); numeric-ish
// columns right-align. Widths are char counts (the wrap math assumes
// this).
/// "a week ago" — the table's rendering of an Instant [D:filerow];
/// show/interpolation keep ISO (tests must assert both to pin the
/// split)
let relativeInstant (nowMs: int64) (ms: int64) : string =
    let past = ms <= nowMs
    let s = abs (nowMs - ms) / 1000L

    let phrase =
        if s < 45L then
            "moments"
        elif s < 90L then
            "a minute"
        elif s < 2700L then
            $"{(s + 30L) / 60L} minutes"
        elif s < 5400L then
            "an hour"
        elif s < 79200L then
            $"{(s + 1800L) / 3600L} hours"
        elif s < 129600L then
            "a day"
        elif s < 604800L then
            $"{(s + 43200L) / 86400L} days"
        elif s < 907200L then
            "a week"
        elif s < 2629800L then
            $"{(s + 302400L) / 604800L} weeks"
        elif s < 3944700L then
            "a month"
        elif s < 31557600L then
            $"{(s + 1314900L) / 2629800L} months"
        elif s < 47336400L then
            "a year"
        else
            $"{(s + 15778800L) / 31557600L} years"

    if phrase = "moments" then
        (if past then "just now" else "moments away")
    elif past then
        $"{phrase} ago"
    else
        $"in {phrase}"

let rec private tableCell (clip: bool) (v: Value) : (string * bool) option =
    // (text, numericish) — numericish drives right-alignment
    match v with
    | VStr s ->
        // a glance clips a long cell; a piped Table.render does not
        let clipped =
            match echoLimits.MaxStr with
            | Some m when clip && CodePoints.length s > m -> CodePoints.head s (m - 1) + "…"
            | _ -> s

        // the table is a tty-only renderer [D:binary-echo]: a data cell's
        // hostile bytes are neutralized (the tint is added later, around
        // this sanitized text — weir's own colouring is untouched)
        // a raw TAB would jump the cell off its column: it shows as weir
        // spells it [D:str-width]
        // and a newline would break the row in two
        Some((sanitizeTtyEcho clipped).Replace("\t", "\\t").Replace("\n", "\\n"), false)
    | VInt _
    | VFloat _
    | VSize _
    | VBytes _
    | VDur _ -> Some(formatWith echoLimits 0 v, true)
    // relative in the table, ISO everywhere else [D:filerow]: the same
    // split Duration has (lossless show, abbreviated cell) — no
    // staleness, since the row carries the absolute Instant and this
    // renders at echo time
    | VInstant ms -> Some(relativeInstant (System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ms, false)
    | VBool b -> Some((if b then "true" else "false"), false)
    | VUuid g -> Some(formatUuid g, false)
    | VSecret _ -> Some("***", false)
    | VUnion("None", None) -> Some("", false)
    | VUnion("Some", Some inner) -> tableCell clip inner
    | VUnion(name, None) -> Some(name, false)
    | _ -> None

/// the lines form [D:echo-lines]: seq<string> presents as its lines
/// at a tty — the content arrived as lines, and the list-literal
/// render undid that. Unclipped per line (a tab renders as itself; CR
/// and escapes render visibly at the caller [D:tty-echo-strict];
/// tty-only, so the piped surface cannot change); the count clip and the forced/unforced sentence
/// ride the footer unchanged. Keyed on the type at the caller
/// (seq<string> exactly), never content-sniffing.
let echoLines (cap: int option) (v: Value) : (string list * string option) option =
    let asLine =
        function
        | VStr s -> s
        | v -> unreachable $"the caller gates on seq<string>, got {formatValue v}"

    match v with
    | VSeq items ->
        match forcedItems items with
        | Some all -> Some(all |> List.map asLine, None)
        | None ->
            let visible, clipped = cappedPull cap items

            Some(visible |> List.map asLine, (if clipped then Some(unforcedHint cap.Value) else None))
    | _ -> None

let echoTable (cap: int option) (width: int option) (v: Value) : (string list * string option) option =
    match v with
    | VSeq items ->
        let forced = forcedItems items

        let shown, clipped =
            match forced with
            | Some all -> all, false
            | None -> cappedPull cap items

        // a tuple is a row whose columns are its positions
        // [D:tuple-table]
        let positional =
            match shown with
            | VTuple _ :: _ -> true
            | _ -> false

        let shown =
            shown
            |> List.map (function
                | VTuple parts when positional -> VRecord("", parts |> List.mapi (fun i p -> string i, p))
                | v -> v)

        match shown with
        | VRecord(n0, f0) :: _ ->
            let keys0 = f0 |> List.map fst
            // rows of one type carry the same fields in any order
            // [D:record-order]: a literal keeps its written order, a wire
            // read the document's
            let keySet0 = List.sort keys0
            let clipCells = cap.IsSome || width.IsSome

            // an all-None optional column hides [D:filerow]: a column
            // that says nothing on every shown row only costs width —
            // a general table rule, not a FileRow special case; one
            // Some anywhere brings the column back
            let allNone k =
                shown
                |> List.forall (function
                    | VRecord(_, f) -> recTryGet k f = Some(VUnion("None", None))
                    | _ -> false)

            // a position never hides: the header numbers would skip
            let showKeys =
                if positional then
                    keys0
                else
                    keys0 |> List.filter (allNone >> not)

            let cellsOf (r: Value) =
                match r with
                | VRecord(n, f) when n = n0 && (f |> List.map fst |> List.sort) = keySet0 ->
                    let found = showKeys |> List.map (fun k -> tableCell clipCells (recGet k f))

                    if List.forall Option.isSome found then
                        Some(List.map Option.get found)
                    else
                        None
                | _ -> None

            let rows = shown |> List.map cellsOf

            if rows |> List.exists Option.isNone then
                None
            else
                let rows = rows |> List.map Option.get

                let numeric =
                    [ 0 .. showKeys.Length - 1 ]
                    |> List.map (fun i ->
                        rows
                        |> List.forall (fun r ->
                            let t, num = r[i]
                            num || t = ""))

                // columns measure terminal cells, not code points: a wide
                // (CJK) character takes two, a combining mark none
                // [D:str-width]
                let cells (t: string) = CellWidth.ofString t

                let widths =
                    [ 0 .. showKeys.Length - 1 ]
                    |> List.map (fun i -> rows |> List.fold (fun w r -> max w (cells (fst r[i]))) (cells showKeys[i]))

                // terminal-width clamping [D:table-polish]: the widest
                // column above its floor absorbs the clip (usually the
                // path column), repeatedly until the table fits; a
                // terminal too narrow even for the floors renders
                // unclamped — the terminal wraps rather than the
                // floors being mangled
                let widths =
                    match width with
                    | Some termW ->
                        let sep = 2 * (showKeys.Length - 1)
                        let floorOf i = max 5 (cells showKeys[i])

                        let rec shrink (ws: int list) =
                            let total = List.sum ws + sep

                            if total <= termW then
                                ws
                            else
                                let candidate =
                                    [ 0 .. ws.Length - 1 ]
                                    |> List.filter (fun i -> ws[i] > floorOf i)
                                    |> List.sortByDescending (fun i -> ws[i])
                                    |> List.tryHead

                                match candidate with
                                | None -> ws
                                | Some i ->
                                    let newW = max (floorOf i) (ws[i] - (total - termW))
                                    shrink (ws |> List.mapi (fun j w -> if j = i then newW else w))

                        shrink widths
                    | None -> widths

                // a cell longer than its (possibly clamped) column ends
                // in the ellipsis — never a silent cut
                let clip (w: int) (t: string) =
                    if cells t > w then
                        // the longest prefix that leaves a cell for the `…`
                        let mutable kept = ""
                        let mutable full = false

                        for r in t.EnumerateRunes() do
                            if not full then
                                let next = kept + r.ToString()

                                if cells next <= w - 1 then kept <- next else full <- true

                        kept + "…"
                    else
                        t

                let pad (i: int) (t: string) =
                    let t = clip widths[i] t
                    let fill = System.String(' ', max 0 (widths[i] - cells t))

                    if numeric[i] then fill + t else t + fill

                let line (cells: string list) =
                    (cells |> List.mapi pad |> String.concat "  ").TrimEnd()

                let header = line showKeys
                let rule = line (widths |> List.map (fun w -> System.String('\u2500', w)))
                let body = rows |> List.map (fun r -> line (r |> List.map fst))
                let ellipsisRow = if clipped then [ "…" ] else []

                let hint = if clipped then Some(unforcedHint cap.Value) else None

                Some(header :: rule :: (body @ ellipsisRow), hint)
        | _ -> None
    | _ -> None

/// a record too wide for the terminal, one field to a line
/// [D:echo-wide-record]: names aligned, a field that is still too wide
/// opened one level in — a record as its own fields, a seq of records or
/// tuples as its table. None when the one-line form fits, when there is
/// no width to fit, or when a field holds an unforced seq (the echo
/// enumerates a source once)
let echoWide (cap: int option) (width: int option) (v: Value) : string list option =
    let cells (t: string) = CellWidth.ofString t

    let rec live (depth: int) (v: Value) : bool =
        match v with
        | _ when depth > 100 -> false
        | VSeq items ->
            match forcedItems items with
            | Some all -> all |> List.exists (live (depth + 1))
            | None -> true
        | VRecord(_, fields) -> fields |> List.exists (snd >> live (depth + 1))
        | VTuple items -> items |> List.exists (live (depth + 1))
        | VUnion(_, Some payload) -> live (depth + 1) payload
        | VMap entries -> entries |> Map.exists (fun _ x -> live (depth + 1) x)
        | _ -> false

    match v, width with
    | VRecord(_, fields), Some termW when not fields.IsEmpty && not (live 0 v) ->
        let rec fieldLines (indent: int) (depth: int) (fs: (string * Value) list) : string list =
            let pad = String.replicate indent " "
            let nameW = fs |> List.fold (fun w (k, _) -> max w (cells k)) 0

            fs
            |> List.collect (fun (k, fv) ->
                let name = k + String.replicate (nameW - cells k) " "
                let line = $"{pad}{name} = {fst (echoValue cap fv)}"

                if cells line <= termW || depth >= 4 then
                    [ line ]
                else
                    match fv with
                    | VRecord(_, inner) when not inner.IsEmpty ->
                        $"{pad}{name} =" :: fieldLines (indent + 4) (depth + 1) inner
                    | VSeq _ ->
                        match echoTable cap (Some(max 20 (termW - indent - 4))) fv with
                        | Some(rows, foot) ->
                            let inner = pad + "    "

                            ($"{pad}{name} =" :: (rows |> List.map (fun r -> inner + r)))
                            @ (foot |> Option.map (fun f -> $"{inner}({f})") |> Option.toList)
                        // no table (a cell would be a record or a seq): an
                        // element to a line, under the echo's cap
                        | None ->
                            match fv with
                            | VSeq items ->
                                let all = forcedItems items |> Option.defaultValue []
                                let shown = all |> List.truncate (defaultArg cap all.Length)
                                let inner = pad + "    "

                                ($"{pad}{name} =" :: (shown |> List.map (fun e -> inner + fst (echoValue cap e))))
                                @ (if shown.Length < all.Length then [ inner + "…" ] else [])
                            | _ -> [ line ]
                    | _ -> [ line ])

        if cells (fst (echoValue cap v)) <= termW then
            None
        else
            Some(fieldLines 0 0 fields)
    | _ -> None

// the clipped-echo tail — one spelling for the three echo consumers
// (REPL let/expr arms, -e). No pipe-to-print suggestion [D:echo-rule]:
// that promised continuation but delivered a different rendering; the
// hint names the lever that reproduces this one.
let echoTail (hint: string option) : string =
    match hint with
    | Some h -> $" ({h})"
    | None -> ""

/// an echo's two parts for a stream [D:echo-one-renderer]: the value's
/// text as that stream carries it (visible controls at a tty, the bytes
/// when redirected) and the footer that names a cap. Every echo that is
/// not a table or a list of lines is these two around its own words
let echoShown (redirected: bool) (cap: int option) (v: Value) : struct (string * string) =
    let rendered, hint = echoValue cap v
    struct (echoRender redirected rendered, echoTail hint)

// The line-per-element renderer. Both consumers — the print builtin
// and the runner's command-statement streaming — must call this one
// function; the byte-identity of their output is a stated claim, not
// a coincidence. Data bound for a tty is sanitized [D:binary-echo]
// (redirected output stays byte-faithful, so the byte-identity claim
// holds for a pipe/file).
let writeLinesTo (w: System.IO.TextWriter) (items: seq<Value>) : unit =
    let redirected =
        if System.Object.ReferenceEquals(w, System.Console.Out) then
            System.Console.IsOutputRedirected
        elif System.Object.ReferenceEquals(w, System.Console.Error) then
            System.Console.IsErrorRedirected
        else
            true // a non-console writer (a file) is never a tty

    for item in items do
        match item with
        | VStr s -> w.WriteLine(sanitizeIfTty redirected s)
        | other -> w.WriteLine(sanitizeIfTty redirected (formatValue other))

let writeLines (items: seq<Value>) : unit = writeLinesTo System.Console.Out items

// Overflow policy (Part 3): int arithmetic is checked — silent
// wrapping is the classic shell-calculator bug; a raise joins the
// named runtime failure classes instead.
let private checkedInt (f: unit -> int64) : Value =
    try
        VInt(f ())
    with :? System.OverflowException ->
        failwith "integer overflow"

// non-finite results raise [D:floats], mirroring checkedInt; -0.0
// normalizes so equality and rendering never disagree
let private checkedFloat (op: string) (f: unit -> float) : Value =
    let r = f ()

    if System.Double.IsFinite r then
        VFloat(if r = 0.0 then 0.0 else r)
    else
        failwith $"'{op}' produced a non-finite float (overflow)"

// Size/Duration/Instant arithmetic is checked like int's, in weir's words
let private checkedUnit (what: string) (f: unit -> int64) : int64 =
    try
        f ()
    with :? System.OverflowException ->
        failwith $"{what} overflow"

let private unitDiv (what: string) (a: int64) (b: int64) : int64 =
    if b = 0L then
        failwith "division by zero"
    else
        checkedUnit what (fun () -> a / b)

let private instantShift (a: int64) (d: int64) : Value =
    VInstant(checkInstant "Instant arithmetic" (checkedUnit "Instant" (fun () -> Checked.(+) a d)))

// ---- the derived ordering [D:derived-ord] ---------------------------------

let registerOrdCases (typeName: string) (cases: (string * int64) list) : unit =
    for (c, n) in cases do
        match ordCases.TryGetValue c with
        | true, (owner, m) when owner <> typeName && m <> n ->
            unreachable
                $"case '{c}' is registered to the ordered union '{owner}' at position {m}, and '{typeName}' declares it at position {n}"
        | _ -> ordCases[c] <- (typeName, n)

let registerOrdFields (typeName: string) (key: string list) : unit =
    match ordFields.TryGetValue typeName with
    | true, other when other <> key ->
        unreachable
            $"""record '{typeName}' is registered with the ordering key {String.concat ", " other}, and a declaration keys it by {String.concat ", " key}"""
    | _ -> ordFields[typeName] <- key

/// the REPL replacing a type [D:dup-type-decl] drops its entries, so a
/// redeclaration with other cases or another key leaves nothing stale
let forgetOrd (typeName: string) : unit =
    for KeyValue(c, (owner, _)) in ordCases |> Seq.toList do
        if owner = typeName then
            ordCases.TryRemove c |> ignore

    ordFields.TryRemove typeName |> ignore

let private ordCaseIndex (name: string) (case: string) : int64 =
    match ordCases.TryGetValue case with
    | true, (_, i) -> i
    | _ -> unreachable $"the checker admits '{name}' only on an ordered union, and '{case}' is a case of none"

/// the order the class admits [D:derived-ord]: scalars as before, a
/// record by its `[<Ord n>]` fields in ascending n (the unnumbered
/// take no part, so two values equal on the key compare 0 — sorts keep
/// their input order, min/max the first), a union by case position
/// then payload. Iterative like Equals and CompareTo [D:eq-depth]:
/// pairs queue in key order, the first nonzero answer ends the walk;
/// the scalar path allocates nothing
let orderCompare (name: string) (a: Value) (b: Value) : int =
    let scalar (a: Value) (b: Value) : int voption =
        match a, b with
        | VInt x, VInt y -> ValueSome(compare x y)
        | VStr x, VStr y -> ValueSome(CodePoints.compare x y)
        | VBool x, VBool y -> ValueSome(compare x y)
        | VFloat x, VFloat y -> ValueSome(compare x y)
        | VDur x, VDur y -> ValueSome(compare x y)
        | VInstant x, VInstant y -> ValueSome(compare x y)
        // Guid's CompareTo is field-wise unsigned, which is big-endian byte
        // order [D:uuid] — the canonical text's order too
        | VUuid x, VUuid y -> ValueSome(compare x y)
        | VSize x, VSize y -> ValueSome(compare x y)
        | _ -> ValueNone

    match scalar a b with
    | ValueSome r -> r
    | ValueNone ->
        let pending = System.Collections.Generic.Stack<Value * Value>()
        pending.Push(a, b)
        let mutable result = 0

        while result = 0 && pending.Count > 0 do
            let x, y = pending.Pop()

            match scalar x y with
            | ValueSome r -> result <- r
            | ValueNone ->
                match x, y with
                | VRecord(rn, f1), VRecord(_, f2) ->
                    let key =
                        match ordFields.TryGetValue rn with
                        | true, key -> key
                        | _ ->
                            unreachable $"the checker admits '{name}' only on an ordered record, and '{rn}' has no key"

                    let field (fs: (string * Value) list) f =
                        match fs |> List.tryFind (fst >> (=) f) with
                        | Some(_, v) -> v
                        | None ->
                            unreachable
                                $"'{name}' compares two values of the record '{rn}', and one carries no field '{f}'"

                    // children go on in reverse, so the first pops first
                    key |> List.rev |> List.iter (fun f -> pending.Push(field f1 f, field f2 f))
                | VUnion(c1, p1), VUnion(c2, p2) ->
                    result <- compare (ordCaseIndex name c1) (ordCaseIndex name c2)

                    if result = 0 then
                        match p1, p2 with
                        | Some px, Some py -> pending.Push(px, py)
                        | None, None -> ()
                        | _ -> unreachable $"'{name}': case '{c1}' both carries and does not carry a payload"
                // a tuple part by part, left to right [D:tuple-ord]
                | VTuple xs, VTuple ys -> List.zip xs ys |> List.rev |> List.iter pending.Push
                // a list element by element, the shorter first [D:list-type]:
                // the lengths go on first, so they decide only a tie
                | VSeq xs, VSeq ys ->
                    let xs = Seq.toArray xs
                    let ys = Seq.toArray ys
                    pending.Push(VInt(int64 xs.Length), VInt(int64 ys.Length))

                    for i in min xs.Length ys.Length - 1 .. -1 .. 0 do
                        pending.Push(xs[i], ys[i])
                | v, _ -> unreachable $"the checker rejects '{name}' keys of {formatValue v}"

        result

let private vTrue = VBool true
let private vFalse = VBool false

// the ints a count, an index or a remainder usually is, made once
let private smallInts: Value[] = Array.init 1152 (fun i -> VInt(int64 i - 128L))

let private boxInt (i: int64) : Value =
    if i >= -128L && i < 1024L then
        smallInts[int i + 128]
    else
        VInt i

// two ints, the arms of the table below picked by the operator's characters
let private intBinOp (op: string) (a: int64) (b: int64) : Value voption =
    let c1 =
        match op.Length with
        | 1 -> ' '
        | 2 -> op[1]
        | _ -> '\000'

    try
        match op[0], c1 with
        | '+', ' ' -> ValueSome(boxInt (Checked.(+) a b))
        | '-', ' ' -> ValueSome(boxInt (Checked.(-) a b))
        | '*', ' ' -> ValueSome(boxInt (Checked.(*) a b))
        | '/', ' ' ->
            if b = 0L then
                failwith "division by zero"
            else
                ValueSome(boxInt (a / b))
        | '%', ' ' ->
            if b = 0L then
                failwith "modulo by zero"
            else
                ValueSome(boxInt (a % b))
        | '>', ' ' -> ValueSome(if a > b then vTrue else vFalse)
        | '<', ' ' -> ValueSome(if a < b then vTrue else vFalse)
        | '>', '=' -> ValueSome(if a >= b then vTrue else vFalse)
        | '<', '=' -> ValueSome(if a <= b then vTrue else vFalse)
        | '=', '=' -> ValueSome(if a = b then vTrue else vFalse)
        | '<', '>' -> ValueSome(if a <> b then vTrue else vFalse)
        | _ -> ValueNone
    with :? System.OverflowException ->
        failwith "integer overflow"

let rec private binOp (op: string) (l: Value) (r: Value) : Value =
    match l, r with
    | VInt a, VInt b ->
        match intBinOp op a b with
        | ValueSome v -> v
        | ValueNone -> binOpTable op l r
    | _ -> binOpTable op l r

and private binOpTable (op: string) (l: Value) (r: Value) : Value =
    match op, l, r with
    | "+", VInt a, VInt b -> checkedInt (fun () -> Checked.(+) a b)
    | "+", VFloat a, VFloat b -> checkedFloat "+" (fun () -> a + b)
    | "-", VFloat a, VFloat b -> checkedFloat "-" (fun () -> a - b)
    | "*", VFloat a, VFloat b -> checkedFloat "*" (fun () -> a * b)
    | "/", VFloat a, VFloat b ->
        if b = 0.0 then
            failwith "float division by zero"
        else
            checkedFloat "/" (fun () -> a / b)
    | ">", VFloat a, VFloat b -> VBool(a > b)
    | "<", VFloat a, VFloat b -> VBool(a < b)
    | ">=", VFloat a, VFloat b -> VBool(a >= b)
    | "<=", VFloat a, VFloat b -> VBool(a <= b)
    | "+", VSize a, VSize b -> VSize(checkedUnit "Size" (fun () -> Checked.(+) a b))
    | "-", VSize a, VSize b -> VSize(checkedUnit "Size" (fun () -> Checked.(-) a b))
    | "*", VSize a, VInt b -> VSize(checkedUnit "Size" (fun () -> Checked.(*) a b))
    | "*", VInt a, VSize b -> VSize(checkedUnit "Size" (fun () -> Checked.(*) a b))
    | "/", VSize a, VInt b -> VSize(unitDiv "Size" a b)
    | ">", VSize a, VSize b -> VBool(a > b)
    | "<", VSize a, VSize b -> VBool(a < b)
    | ">=", VSize a, VSize b -> VBool(a >= b)
    | "<=", VSize a, VSize b -> VBool(a <= b)
    | "+", VDur a, VDur b -> VDur(checkedUnit "Duration" (fun () -> Checked.(+) a b))
    | "-", VDur a, VDur b -> VDur(checkedUnit "Duration" (fun () -> Checked.(-) a b))
    | "*", VDur a, VInt b -> VDur(checkedUnit "Duration" (fun () -> Checked.(*) a b))
    | "*", VInt a, VDur b -> VDur(checkedUnit "Duration" (fun () -> Checked.(*) a b))
    | "/", VDur a, VInt b -> VDur(unitDiv "Duration" a b)
    | "-", VInstant a, VInstant b -> VDur(checkedUnit "Duration" (fun () -> Checked.(-) a b))
    | "+", VInstant a, VDur d -> instantShift a d
    | "+", VDur d, VInstant a -> instantShift a d
    | "-", VInstant a, VDur d -> instantShift a (checkedUnit "Instant" (fun () -> Checked.(~-) d))
    | ">", VInstant a, VInstant b -> VBool(a > b)
    | "<", VInstant a, VInstant b -> VBool(a < b)
    | ">=", VInstant a, VInstant b -> VBool(a >= b)
    | "<=", VInstant a, VInstant b -> VBool(a <= b)
    | ">", VDur a, VDur b -> VBool(a > b)
    | "<", VDur a, VDur b -> VBool(a < b)
    | ">=", VDur a, VDur b -> VBool(a >= b)
    | "<=", VDur a, VDur b -> VBool(a <= b)
    | "+", VStr a, VStr b ->
        let chars = int64 a.Length + int64 b.Length
        // past .NET's string ceiling: weir's refusal [D:int-narrowing]
        if chars > maxStrLen then
            failwith (strTooLarge "string +" chars)

        VStr(a + b)
    | "-", VInt a, VInt b -> checkedInt (fun () -> Checked.(-) a b)
    | "*", VInt a, VInt b -> checkedInt (fun () -> Checked.(*) a b)
    | "/", VInt a, VInt b ->
        // weir's own message text [D:message-ownership], matching the
        // float arm above, rather than the BCL's
        if b = 0L then
            failwith "division by zero"
        else
            checkedInt (fun () -> a / b)
    | "%", VInt a, VInt b ->
        // truncated, .NET's own % [D:modulo] — the sign follows the
        // dividend (-7 % 3 = -1), matching F# so the oracle stays
        // divergence-free; same zero handling as /, with % in the
        // message
        if b = 0L then
            failwith "modulo by zero"
        else
            checkedInt (fun () -> a % b)
    | ">", VInt a, VInt b -> VBool(a > b)
    | "<", VInt a, VInt b -> VBool(a < b)
    | ">=", VInt a, VInt b -> VBool(a >= b)
    | "<=", VInt a, VInt b -> VBool(a <= b)
    // an ordered record or union compares by its `[<Ord n>]` key
    // [D:derived-ord]; string, bool and Option by the sort's own order
    // [D:ord-scalar-operators]
    | ">", ((VRecord _ | VUnion _ | VStr _ | VBool _ | VTuple _ | VSeq _) as a), b -> VBool(orderCompare op a b > 0)
    | "<", ((VRecord _ | VUnion _ | VStr _ | VBool _ | VTuple _ | VSeq _) as a), b -> VBool(orderCompare op a b < 0)
    | ">=", ((VRecord _ | VUnion _ | VStr _ | VBool _ | VTuple _ | VSeq _) as a), b -> VBool(orderCompare op a b >= 0)
    | "<=", ((VRecord _ | VUnion _ | VStr _ | VBool _ | VTuple _ | VSeq _) as a), b -> VBool(orderCompare op a b <= 0)
    | "==", a, b ->
#if WEIR_MONITOR
        Monitor.eqCheck op a b
#endif
        VBool(a = b)
    | "<>", a, b ->
#if WEIR_MONITOR
        Monitor.eqCheck op a b
#endif
        VBool(a <> b)
    | _ -> unreachable $"the checker rejects '{op}' on {formatValue l} and {formatValue r}"

// ---- declared codecs [D:wire-codecs] — the json/yaml boundaries only;
// show and == never see them

// a coded field's value as the plain wire value the writers already
// render; a codec that would drop precision raises instead
let rec private encodeCoded (where: string) (c: Codec) (v: Value) : Value =
    let whole (ms: int64) (noun: string) (exact: Codec) =
        if ms % 1000L <> 0L then
            failwith
                $"{where}: [<{codecName c}>] writes whole seconds, and this {noun} carries {abs (ms % 1000L)} ms more — round it, or declare [<{codecName exact}>]"
        else
            ms / 1000L

    match c, v with
    | _, VUnion("None", None) -> v
    | _, VUnion("Some", Some inner) -> VUnion("Some", Some(encodeCoded where c inner))
    | _, VSeq items -> VSeq(items |> Seq.map (encodeCoded where c))
    | Iso8601, VInstant ms -> VStr(formatInstant ms)
    | EpochMillis, VInstant ms -> VInt ms
    | EpochSeconds, VInstant ms -> VInt(whole ms "instant" EpochMillis)
    | Millis, VDur ms -> VInt ms
    | Seconds, VDur ms -> VInt(whole ms "duration" Millis)
    | ByteCount, VSize b -> VInt b
    | _ -> unreachable $"the declaration law fits [<{codecName c}>] to {formatValue v}"

// a block node read from a document remembers how far right of its key
// or dash it sat, by node identity as a number's text is, and `to yaml`
// writes it there [D:yaml-layout]; a node built in weir has no place
let private yamlBlockOffset =
    System.Runtime.CompilerServices.ConditionalWeakTable<Value, obj>()

let private yamlSits (node: Value) : int option =
    match yamlBlockOffset.TryGetValue node with
    | true, o -> Some(unbox<int> o)
    | _ -> None

// the comments a mapping entry owns ride its key string, a sequence
// item's its node [D:yaml-comments]: an entry keeps them when a patch
// replaces its value, since the merge keeps the document's key. No
// lookup is made until a document that has comments was read
let private yamlKeyTrivia =
    System.Runtime.CompilerServices.ConditionalWeakTable<string, Yaml.Trivia>()

let private yamlNodeTrivia =
    System.Runtime.CompilerServices.ConditionalWeakTable<Value, Yaml.Trivia>()

let mutable private yamlTriviaRead = false

let private yamlKeyTriviaOf (key: string) : Yaml.Trivia option =
    if yamlTriviaRead then
        match yamlKeyTrivia.TryGetValue key with
        | true, t -> Some t
        | _ -> None
    else
        None

let private yamlNodeTriviaOf (node: Value) : Yaml.Trivia option =
    if yamlTriviaRead then
        match yamlNodeTrivia.TryGetValue node with
        | true, t -> Some t
        | _ -> None
    else
        None

let private yamlPlaced (sits: int option) (node: Value) : Value =
    match sits with
    | Some offset -> yamlBlockOffset.AddOrUpdate(node, box offset)
    | None -> ()

    node

/// `into` stands where `from` stood: a rebuilt node keeps the place the
/// one it replaces was read at [D:yaml-layout], and the comments it
/// owned as a sequence item [D:yaml-comments]
let yamlKeepLayout (from: Value) (into: Value) : Value =
    match yamlBlockOffset.TryGetValue from with
    | true, o -> yamlBlockOffset.AddOrUpdate(into, o)
    | _ -> ()

    match yamlNodeTriviaOf from with
    | Some t -> yamlNodeTrivia.AddOrUpdate(into, t)
    | None -> ()

    into

// every coded field in a value, encoded — both writers render the
// result, so json and yaml cannot disagree on a codec
let rec private encodeTree (fmt: string) (codecs: Map<string, Map<string, Codec>>) (v: Value) : Value =
    if codecs.IsEmpty then
        v
    else
        match v with
        | VRecord(rname, fields) ->
            let cods = Map.tryFind rname codecs |> Option.defaultValue Map.empty

            VRecord(
                rname,
                fields
                |> List.map (fun (f, fv) ->
                    match Map.tryFind f cods with
                    | Some c -> f, encodeCoded $"to {fmt}: field '{f}'" c fv
                    | None -> f, encodeTree fmt codecs fv)
            )
        // a node the walk leaves alone keeps its identity, and a rebuilt
        // one its place: what a read node remembers rides both
        // [D:yaml-number-text] [D:yaml-layout]
        | VUnion(case, Some payload) ->
            let encoded = encodeTree fmt codecs payload

            if obj.ReferenceEquals(payload, encoded) then
                v
            else
                yamlKeepLayout v (VUnion(case, Some encoded))
        | VSeq items -> VSeq(items |> Seq.map (encodeTree fmt codecs))
        | VTuple items -> VTuple(items |> List.map (encodeTree fmt codecs))
        | VMap entries -> VMap(entries |> Map.map (fun _ ev -> encodeTree fmt codecs ev))
        | v -> v

// a coded field read back: text (a JSON string, any YAML scalar) and/or
// an integer (a JSON number, an unquoted YAML int)
let private decodeCoded (where: string) (c: Codec) (text: string option) (num: int64 option) : Value =
    let needInt (what: string) =
        match num with
        | Some n -> n
        | None ->
            let got =
                text
                |> Option.map (fun t -> $"'{excerpt t}'")
                |> Option.defaultValue "a non-integer"

            failwith $"{where}: [<{codecName c}>] reads {what} (an integer), got {got}"

    let seconds (n: int64) =
        try
            Checked.(*) n 1000L
        with :? System.OverflowException ->
            failwith $"{where}: [<{codecName c}>] value {n} is out of range"

    match c with
    | Iso8601 ->
        match text with
        | Some t ->
            match parseInstantMs t with
            | Ok ms -> VInstant ms
            | Error e -> failwith $"{where}: {e}"
        | None -> failwith $"{where}: [<Iso8601>] reads an ISO 8601 string, got a number"
    | EpochMillis -> VInstant(checkInstant where (needInt "epoch milliseconds"))
    | EpochSeconds -> VInstant(checkInstant where (seconds (needInt "epoch seconds")))
    | Millis -> VDur(needInt "milliseconds")
    | Seconds -> VDur(seconds (needInt "seconds"))
    | ByteCount -> VSize(needInt "a byte count")

// a JSON value as a `DNode` [D:json-yaml-field]: JSON is a YAML
// subset, so an opaque `DNode` field reads any subtree whole — object
// -> DMap (document order), array -> DSeq, and a number by the YAML
// scalar rule (integer-shaped -> DInt, else DFloat). A repeated key
// last-wins at its first position, as records and Map read it
// [D:json-yaml-dupkeys] — a DMap holding both would write YAML weir
// itself refuses.
// an integer past int64 in an opaque DNode [D:yaml-node-bigint]
// reads as DFloat (its nearest value, for code that matches it) and
// remembers its digits by node identity, so a write of that same node
// emits the digits, not the float; a node built in weir has none.
// A plain number whose text weir would not write back the same way —
// a leading-zero int, 0x/0o, .inf/.nan — remembers its text the same
// way and `to yaml` writes it unchanged [D:yaml-number-text]
let private yamlSourceText =
    System.Runtime.CompilerServices.ConditionalWeakTable<Value, string>()

let private unsigned (raw: string) =
    if raw.StartsWith "-" || raw.StartsWith "+" then
        raw.Substring 1
    else
        raw

let private integerShaped (raw: string) =
    let r = unsigned raw
    r.Length > 0 && r |> Seq.forall System.Char.IsAsciiDigit

let private withSourceText (raw: string) (node: Value) : Value =
    yamlSourceText.AddOrUpdate(node, raw)
    node

// an exponent float carries a dot and a signed exponent (1.0e-05): a
// YAML 1.1 reader (PyYAML) loads `1e-05` as a string [D:yaml-interop]
let private yamlFloat (f: float) : string =
    let s = formatFloat f
    let e = s.IndexOf 'e'

    if e < 0 then
        s
    else
        let mant = s.Substring(0, e)
        let exp = s.Substring(e + 1)
        let mant = if mant.Contains '.' then mant else mant + ".0"

        let exp =
            if exp.StartsWith "-" || exp.StartsWith "+" then
                exp
            else
                "+" + exp

        mant + "e" + exp

let yamlFloatNode (raw: string) (f: float) : Value =
    let node = VUnion("DFloat", Some(VFloat f))

    if integerShaped raw then
        withSourceText (raw.TrimStart '+') node
    else
        node

/// a plain YAML float keeps its text whenever weir would write it back
/// differently (`1e5`, `+.5`, `3.10`): a YAML 1.1 reader takes some of
/// those as strings, and an untouched round trip rewrites none
/// [D:yaml-float-text]
let yamlPlainFloatNode (raw: string) (f: float) : Value =
    let node = VUnion("DFloat", Some(VFloat f))

    if integerShaped raw || yamlFloat f <> raw then
        withSourceText raw node
    else
        node

/// a YAML 1.2 core `0x…`/`0o…` int's value at any size. Both radices are
/// powers of two, so the digits are the number's own bits: read in one
/// pass, where a digit-at-a-time fold multiplied the whole number for each
/// [D:data-walk-bounded]. The leading 0 keeps the top bit from reading as a
/// sign
let private yamlRadixBig (raw: string) : System.Numerics.BigInteger =
    let digits = raw.Substring 2

    if raw.StartsWith "0x" then
        System.Numerics.BigInteger.Parse(
            "0" + digits,
            System.Globalization.NumberStyles.AllowHexSpecifier,
            System.Globalization.CultureInfo.InvariantCulture
        )
    else
        let bits = System.Text.StringBuilder(digits.Length * 3 + 1)
        bits.Append '0' |> ignore

        for c in digits do
            bits.Append(System.Convert.ToString(int c - int '0', 2).PadLeft(3, '0'))
            |> ignore

        System.Numerics.BigInteger.Parse(
            bits.ToString(),
            System.Globalization.NumberStyles.AllowBinarySpecifier,
            System.Globalization.CultureInfo.InvariantCulture
        )

/// the decimal digits of an integer past int64 a DFloat node was read
/// from (decimal with any leading zeros, 0x, 0o) [D:yaml-node-bigint] —
/// None for a float's own text, which writes its value
let yamlBigIntText (node: Value) : string option =
    match node with
    | VUnion("DFloat", _) ->
        match yamlSourceText.TryGetValue node with
        | true, t when integerShaped t ->
            Some(System.Numerics.BigInteger.Parse(t, System.Globalization.CultureInfo.InvariantCulture).ToString())
        | true, t when t.StartsWith "0x" || t.StartsWith "0o" -> Some((yamlRadixBig t).ToString())
        | _ -> None
    | _ -> None

/// what a read scalar node writes back as: a number's own text
/// [D:yaml-number-text], or the token of a string or a null the
/// document did not spell as weir would [D:yaml-spelling] — a plain
/// `yes` or `100m`, a string in the quotes it had, a null written out
let private yamlWrittenText (node: Value) : string option =
    match yamlSourceText.TryGetValue node with
    | true, t -> Some t
    | _ -> None

/// the plain text a read scalar node was written as: the same, less a
/// string the document quoted — no plain scalar opens with a quote
let yamlPlainText (node: Value) : string option =
    match yamlSourceText.TryGetValue node with
    | true, t when not (t.StartsWith "\"" || t.StartsWith "'") -> Some t
    | _ -> None

/// `0644`, `-007`: YAML 1.2 reads decimal, YAML 1.1 readers octal (or a
/// string, with an 8 or 9) [D:yaml-number-text]
let yamlLeadingZero (raw: string) =
    let r = unsigned raw
    r.Length > 1 && r[0] = '0' && r |> Seq.forall System.Char.IsAsciiDigit

/// the YAML 1.2 core schema's other ints: 0x1F, 0o17 (unsigned) —
/// Some (Some n) in range, Some None past int64, None for any other text
let yamlCoreRadixInt (raw: string) : int64 option option =
    let digits (radix: int) (ok: char -> bool) =
        let d = raw.Substring 2

        if d.Length > 0 && d |> Seq.forall ok then
            let mutable acc = 0L
            let mutable over = false

            for c in d do
                if not over then
                    let v = int64 (System.Uri.FromHex c)

                    if acc > (System.Int64.MaxValue - v) / int64 radix then
                        over <- true
                    else
                        acc <- acc * int64 radix + v

            Some(if over then None else Some acc)
        else
            None

    if raw.StartsWith "0x" then
        digits 16 System.Uri.IsHexDigit
    elif raw.StartsWith "0o" then
        digits 8 (fun c -> c >= '0' && c <= '7')
    else
        None

/// the YAML 1.2 core schema's number shapes (int and float) — the text
/// every 1.2 reader types as a number, finite or not
let private yamlCoreNumberRx =
    System.Text.RegularExpressions.Regex @"^[-+]?(\.[0-9]+|[0-9]+(\.[0-9]*)?)([eE][-+]?[0-9]+)?$"

/// the YAML 1.2 core schema's non-finite floats — numbers to every
/// reader, no value a weir float holds [D:yaml-number-text]
let yamlCoreNonFinite (raw: string) =
    match raw with
    | ".inf"
    | ".Inf"
    | ".INF"
    | "+.inf"
    | "+.Inf"
    | "+.INF"
    | "-.inf"
    | "-.Inf"
    | "-.INF"
    | ".nan"
    | ".NaN"
    | ".NAN" -> true
    | _ -> false

// a mapping's keys are unique on the wire [D:mapping-dupkeys]: a pair
// seq or DMap holding a key twice would write a document weir reads
// last-wins (json) or refuses (yaml) — the writer refuses, naming it
let private refuseDupKeys (who: string) (keys: string seq) =
    let seen = System.Collections.Generic.HashSet<string>()

    for k in keys do
        if not (seen.Add k) then
            failwith
                $"{who}: the mapping holds the key '{quoteData k}' twice — a document's keys are unique; keep one pair per key before writing"

let private jsonSegment = 1 <<< 24

let private jsonLine
    (renames: Map<string, Map<string, string>>)
    (unions: Map<string, WireCase>)
    (guide: Yaml.Shape option)
    (v: Value)
    : string =
    let buffer = new System.Buffers.ArrayBufferWriter<byte>()
    // the CLI's encoder, not the HTML-safe default [D:json-raw-user]
    use writer = new System.Text.Json.Utf8JsonWriter(buffer, rawJsonWriterOptions.Value)

    let rec write (guide: Yaml.Shape option) (v: Value) =
        match v with
        | VInt n -> writer.WriteNumberValue n
        // the show shape [D:floats-boundaries]: 1.0 emits as 1.0 (a
        // float field is not an integer field); formatFloat is always
        // a valid JSON number since non-finite values are
        // unrepresentable
        | VFloat f -> writer.WriteRawValue(formatFloat f)
        // past System.Text.Json's single-token ceiling (~166M chars) a
        // string writes in segments; the line's own size is checked below
        | VStr s when s.Length > jsonSegment ->
            let mutable i = 0

            while i < s.Length do
                let mutable n = min jsonSegment (s.Length - i)

                // a surrogate pair never straddles two segments
                if i + n < s.Length && System.Char.IsHighSurrogate s[i + n - 1] then
                    n <- n - 1

                writer.WriteStringValueSegment(System.MemoryExtensions.AsSpan(s, i, n), (i + n = s.Length))
                i <- i + n
        | VStr s -> writer.WriteStringValue s
        // the canonical text [D:uuid]: JSON has no uuid type
        | VUuid g -> writer.WriteStringValue(formatUuid g)
        | VBool b -> writer.WriteBooleanValue b
        // Option [D:json-option]: Some writes its scalar; a bare None
        // at the element level is a null line (a None field is
        // omitted, below)
        | VUnion("Some", Some inner) ->
            write
                (match guide with
                 | Some(Yaml.SOpt g) -> Some g
                 | _ -> None)
                inner
        | VUnion("None", None) -> writer.WriteNullValue()
        // a validated case writes its payload — the value is already
        // valid [D:validated-types]
        | VUnion(c, Some payload) when Map.tryFind c unions = Some WireValidated ->
            write
                (match guide with
                 | Some(Yaml.SValid(_, _, g)) -> Some g
                 | g -> g)
                payload
        // a tagged case writes its payload with the tag reinserted
        // first [D:wire-unions] (k8s's own convention); the [<Other>]
        // case holds what was not understood, so nothing faithful can
        // be written
        | VUnion(c, payload) when unions.ContainsKey c ->
            let tagField, tagValue, isOther =
                match unions[c] with
                | WireTagged(f, v, o) -> f, v, o
                | WireValidated -> unreachable $"to json: a validated case '{c}' always carries a payload"

            if isOther then
                failwith
                    $"to json: '{c}' is the [<Other>] fallback — it names a tag that matched no case, and nothing faithful can be written from it"

            writer.WriteStartObject()
            writer.WritePropertyName tagField
            writer.WriteStringValue tagValue

            let caseGuide =
                match guide with
                | Some(Yaml.SUnion(_, _, cases, _)) ->
                    cases |> List.tryPick (fun (n, _, p) -> if n = c then p else None)
                | _ -> None

            (match payload with
             | Some(VRecord(rname, fields)) -> writeFields rname fields caseGuide
             | None -> ()
             | Some v -> unreachable $"the declaration law rejects a tagged payload of {formatValue v}")

            writer.WriteEndObject()
        | VSeq items ->
            // a non-empty pair-seq is one object (the seq<string * _>
            // rule, `to yaml`'s twin [D:repl-infer]); any other seq is
            // a nested array [D:recursive-fields] — elements recurse;
            // an Option element writes null for None (an array slot
            // cannot be omitted; null reads back as None). An empty
            // seq has no pair to show: the type says whether it is the
            // empty object [D:json-empty-mapping].
            let items = List.ofSeq items

            let itemGuide, valueGuide =
                match guide with
                | Some(Yaml.SSeq g) -> Some g, None
                | Some(Yaml.SPairs g) -> None, Some g
                | _ -> None, None

            let asPairs =
                items
                |> List.map (fun i ->
                    match i with
                    | VTuple [ VStr k; v ] -> Some(k, v)
                    | _ -> None)

            if not items.IsEmpty && asPairs |> List.forall Option.isSome then
                let pairs = asPairs |> List.map Option.get
                refuseDupKeys "to json" (List.map fst pairs)
                writer.WriteStartObject()

                for (k, v) in pairs do
                    writer.WritePropertyName k
                    write valueGuide v

                writer.WriteEndObject()
            elif items.IsEmpty && valueGuide.IsSome then
                writer.WriteStartObject()
                writer.WriteEndObject()
            else
                writer.WriteStartArray()
                items |> Seq.iter (write itemGuide)
                writer.WriteEndArray()
        | VMap entries ->
            // an object, keys sorted by construction [D:map-string] —
            // the round-trip's write half
            writer.WriteStartObject()

            for kv in entries do
                match kv.Key with
                | VStr k -> writer.WritePropertyName k
                | k -> unreachable $"the checker admits only string Map keys at the wire, got {formatValue k}"

                write
                    (match guide with
                     | Some(Yaml.SPairs g) -> Some g
                     | _ -> None)
                    kv.Value

            writer.WriteEndObject()
        | VRecord(rname, fields) ->
            writer.WriteStartObject()
            writeFields rname fields guide
            writer.WriteEndObject()
        // a `DNode` writes as the JSON it denotes [D:json-yaml-field]
        // — after the tagged arm, which owns any user case names
        | VUnion("DMap", Some(VSeq entries)) ->
            entries
            |> Seq.choose (function
                | VTuple [ VStr k; _ ] -> Some k
                | _ -> None)
            |> refuseDupKeys "to json"

            writer.WriteStartObject()

            for e in entries do
                match e with
                | VTuple [ VStr k; v ] ->
                    writer.WritePropertyName k
                    write None v
                | v -> unreachable $"a DMap entry is a pair, not {formatValue v}"

            writer.WriteEndObject()
        | VUnion("DSeq", Some(VSeq items)) ->
            writer.WriteStartArray()
            items |> Seq.iter (write None)
            writer.WriteEndArray()
        | VUnion("DFloat", _) when (yamlBigIntText v).IsSome -> writer.WriteRawValue((yamlBigIntText v).Value)
        | VUnion(("DStr" | "DInt" | "DFloat" | "DBool"), Some scalar) -> write None scalar
        | VUnion("DNull", None) -> writer.WriteNullValue()
        | v -> unreachable $"the checker rejects 'to json' on {formatValue v}"

    // the field loop, shared by records and tagged payloads
    // [D:wire-unions] — the tag comes first, the payload's fields
    // follow
    and writeFields (rname: string) (fields: (string * Value) list) (guide: Yaml.Shape option) =
        // the wire key comes back on write [D:wire-keys] — the
        // roundtrip's other half; the rename table rides the TETo
        // node (attrs never reach values)
        let rens = Map.tryFind rname renames |> Option.defaultValue Map.empty

        for kv in fields do
            // [D:json-option]: a None field omits its key, so a
            // weir-produced payload looks like the ecosystem's (gh /
            // kubectl / docker inspect omit rather than null). Missing
            // and null both read back as None, so the roundtrip holds.
            match snd kv with
            | VUnion("None", None) -> ()
            | _ ->
                writer.WritePropertyName(Map.tryFind (fst kv) rens |> Option.defaultValue (fst kv))

                write
                    (match guide with
                     | Some(Yaml.SRec(_, fs)) ->
                         fs |> List.tryPick (fun (n, _, sh) -> if n = fst kv then Some sh else None)
                     | _ -> None)
                    (snd kv)

    // a line past the string ceiling is refused in weir's words, sized
    // when known [D:int-narrowing] — never the runtime's text
    guardStrBuild "to json" (fun () ->
        write guide v
        writer.Flush()
        let chars = int64 (System.Text.Encoding.UTF8.GetCharCount buffer.WrittenSpan)

        if chars > maxStrLen then
            failwith (strTooLarge "to json" chars)

        System.Text.Encoding.UTF8.GetString buffer.WrittenSpan)

// ---- validated types [D:validated-types] ---------------------------------

/// every validated type's derived `create`, by the declaration's id: the
/// `type` statement registers it when it runs (a module's when its body
/// replays), so a boundary reaches a type it can only name transitively
/// the built-in validated type's id [D:serve-bind-type]
let serverBindId = "ServerBind"

/// ServerBind's create: the bind parser is the validator, the text is
/// kept as given
let serverBind (payload: Value) : Value =
    match payload with
    | VStr s when (Serve.bindOf s).IsSome -> VUnion("ServerBind", Some payload)
    | VStr s -> failwith $"bind is \"loopback\", \"any\" or an IP address, got \"{quoteData s}\""
    | v -> unreachable $"the checker rejects ServerBind.create on {formatValue v}"

let private validators =
    let d = System.Collections.Concurrent.ConcurrentDictionary<string, Value -> Value>()

    d[serverBindId] <- serverBind
    d

/// run a validated type's `create` over a payload: Ok the built value,
/// Error the message of whatever validate raised — exit, cancellation and
/// weir's own internal errors pass through, as through try [D:try-form]
let runCreate (id: string) (payload: Value) : Result<Value, string> =
    match validators.TryGetValue id with
    | true, create ->
        try
            Ok(create payload)
        with
        | ExitRequest _ -> reraise ()
        | :? System.OperationCanceledException -> reraise ()
        | ex when isInternal ex -> reraise ()
        | ex -> Error ex.Message
    | _ -> unreachable $"validated type {id} is used before its declaration ran"

// a refusal that quotes nothing the document chose: the guard on a
// Secret-holding read keeps it whole, and rewrites every other
// [D:from-secret-excerpt]
let private refuse (msg: string) : 'a =
    let e = Failure msg
    e.Data["weir.refusal"] <- true
    raise e

// a document snippet for error messages: whole if short, truncated if
// not (a joined body can be megabytes; the message stays a message)
let private jsonSnippet (text: string) : string =
    let t = text.Trim()
    if t.Length <= 120 then t else t.Substring(0, 117) + "..."

// what an error cites in place of the document when the declared shape
// holds a Secret [D:from-secret-excerpt]: any excerpt may carry it
let private secretExcerpt = "<excerpt withheld: the type holds a Secret>"

/// does the declared shape hold a Secret anywhere — fields, payloads,
/// type arguments, at any depth [D:from-secret-excerpt]
let private jsonTopHoldsSecret (top: JsonTop) (defs: Map<string, RecordDef>) (udefs: Map<string, UnionDef>) =
    let seen = System.Collections.Generic.HashSet<string>()

    let rec ty (t: Ty) =
        match t with
        | TSecret -> true
        | TSeq e -> ty e
        | TTuple ts -> List.exists ty ts
        | TFun(a, b) -> ty a || ty b
        | TRowVar(_, fs) -> fs |> List.exists (snd >> ty)
        | TNamed(n, args) -> List.exists ty args || named n
        | _ -> false

    and named (n: string) =
        seen.Add n
        && (Map.tryFind n defs
            |> Option.map record
            |> Option.orElseWith (fun () -> Map.tryFind n udefs |> Option.map union)
            |> Option.defaultValue false)

    and record (d: RecordDef) = d.Fields |> List.exists (snd >> ty)

    and union (u: UnionDef) =
        u.Cases |> List.exists (snd >> Option.exists ty)

    match top with
    | TopRec d ->
        seen.Add d.Name |> ignore
        record d
    | TopUnion u ->
        seen.Add u.Name |> ignore
        union u
    | TopValue t -> ty t

// ---- the read-only XML boundary [D:from-xml] ------------------------------

/// read one XML document under the declared shape [D:from-xml]: the root
/// element is the top record, field names match child elements (matched
/// by local name — a default xmlns is stripped), [<Attr>] reads an attribute,
/// [<Elem "X">] a repeated child, a record a nested element. Every leaf is
/// text (an element's inner text or an attribute value) — no numbers reach
/// here, the checker admits string / Option<string> / record / seq only.
// the XML declaration's encoding value, whatever its quotes hold — a
// malformed name refuses rather than reading as no declaration
// [D:xml-encoding] [D:xml-labels]
let private xmlDeclEncoding =
    System.Text.RegularExpressions.Regex @"^\uFEFF?\s*<\?xml\s[^>]*?\bencoding\s*=\s*(?:""([^""]*)""|'([^']*)')"

// XML's EncName production
let private xmlEncName =
    System.Text.RegularExpressions.Regex @"^[A-Za-z][A-Za-z0-9._-]*$"

let private xmlDeclName (who: string) (m: System.Text.RegularExpressions.Match) : string =
    let name =
        if m.Groups[1].Success then
            m.Groups[1].Value
        else
            m.Groups[2].Value

    if xmlEncName.IsMatch name then
        name
    else
        failwith
            $"{who}: the XML declaration's encoding name '{excerpt name}' is malformed — an encoding name is a letter followed by letters, digits, '.', '_' or '-' (encoding=\"UTF-8\")"

// the encodings a declaration may name: CoreLib's alone (UTF-8/16/32,
// US-ASCII, ISO-8859-1) plus the utf8/Latin-1 spellings — no code-page
// provider [D:xml-encoding-builtin]; None = a name weir cannot decode,
// which still reads a pure-ASCII document [D:xml-labels]
let private xmlEncoding (name: string) : System.Text.Encoding option =
    match name.ToLowerInvariant().Replace("-", "").Replace("_", "") with
    | "utf8" -> Some(System.Text.UTF8Encoding(false) :> System.Text.Encoding)
    | "latin1" -> Some System.Text.Encoding.Latin1
    | _ ->
        try
            Some(System.Text.Encoding.GetEncoding name)
        with _ ->
            None

let private xmlUndecodable (who: string) (name: string) =
    failwith
        $"{who}: the document declares encoding '{excerpt name}', which weir cannot decode, and holds non-ASCII characters — UTF-8, UTF-16, UTF-32, US-ASCII and ISO-8859-1 read; convert it to UTF-8 (iconv -f {excerpt name} -t UTF-8) and change the declaration to encoding=\"UTF-8\""

// UTF-16/UTF-32: code units wider than a byte, so a declaration read
// as 8-bit text cannot be theirs [D:xml-label-contradiction]
let private xmlWideUnits (enc: System.Text.Encoding) =
    match enc.CodePage with
    | 1200
    | 1201
    | 12000
    | 12001 -> true
    | _ -> false

let private xmlWideContradiction (who: string) (name: string) (what: string) =
    failwith
        $"{who}: the document declares encoding '{excerpt name}', but its {what} with an 8-bit '<?xml' and no byte-order mark — the declaration contradicts it; if the file is UTF-8, change the declaration to encoding=\"UTF-8\""

// element nesting ceiling [D:xml-depth]: the document readers' 500
// (yaml, toml, the expression parser) — a typed read never reaches that
// deep, and an adversarial ladder stops at the bound
let private xmlMaxDepth = 500

/// the input of `from xml`: text (already decoded as UTF-8) or the
/// document's bytes, which decode per their BOM or declaration
type XmlInput =
    | XmlText of string
    | XmlBytes of byte[]

let private xmlDoc
    (who: string)
    (top: JsonTop)
    (defs: Map<string, RecordDef>)
    (cite: string -> string)
    (input: XmlInput)
    : Value =
    // DTDs are prohibited [D:xml-no-dtd]: no declared entity expands and
    // no external one resolves; XDocument.Parse's defaults would process
    // an internal subset
    let settings =
        System.Xml.XmlReaderSettings(
            DtdProcessing = System.Xml.DtdProcessing.Prohibit,
            XmlResolver = null,
            // whitespace-only text is text, as xml.etree reads it
            // [D:xml-whitespace]
            IgnoreWhitespace = false
        )

    // the declared encoding decides [D:xml-encoding]: text arrived
    // decoded as UTF-8, so a declaration of another encoding reads only
    // when the text is ASCII (the same characters in either); bytes
    // decode per their BOM, else the declaration, else UTF-8
    let text =
        match input with
        | XmlText text ->
            let m = xmlDeclEncoding.Match text

            if m.Success then
                let name = xmlDeclName who m
                let nonAscii = text |> Seq.exists (fun c -> int c > 0x7F && c <> '\uFEFF')

                match xmlEncoding name with
                | None when nonAscii -> xmlUndecodable who name
                // a declaration the text itself contradicts: its head
                // read as 8-bit characters, never 16/32-bit units
                | Some enc when xmlWideUnits enc && nonAscii -> xmlWideContradiction who name "text starts"
                | Some enc when enc.CodePage <> 65001 && nonAscii ->
                    let tyName =
                        match top with
                        | TopRec d -> d.Name
                        | _ -> "T"

                    failwith
                        $"{who}: the document declares encoding '{excerpt name}', but it arrived as text, which weir decodes as UTF-8 — read its bytes so the declaration decodes them: File.readBytes path |> from xml {tyName}"
                | _ -> ()

            text
        | XmlBytes bytes ->
            let bomLen, bomEnc =
                if bytes.Length >= 3 && bytes[0] = 0xEFuy && bytes[1] = 0xBBuy && bytes[2] = 0xBFuy then
                    3, Some(System.Text.UTF8Encoding(false) :> System.Text.Encoding)
                elif
                    bytes.Length >= 4
                    && bytes[0] = 0xFFuy
                    && bytes[1] = 0xFEuy
                    && bytes[2] = 0uy
                    && bytes[3] = 0uy
                then
                    4, Some(System.Text.UTF32Encoding(false, false) :> System.Text.Encoding)
                elif
                    bytes.Length >= 4
                    && bytes[0] = 0uy
                    && bytes[1] = 0uy
                    && bytes[2] = 0xFEuy
                    && bytes[3] = 0xFFuy
                then
                    4, Some(System.Text.UTF32Encoding(true, false) :> System.Text.Encoding)
                elif bytes.Length >= 2 && bytes[0] = 0xFFuy && bytes[1] = 0xFEuy then
                    2, Some(System.Text.UnicodeEncoding(false, false) :> System.Text.Encoding)
                elif bytes.Length >= 2 && bytes[0] = 0xFEuy && bytes[1] = 0xFFuy then
                    2, Some(System.Text.UnicodeEncoding(true, false) :> System.Text.Encoding)
                elif
                    bytes.Length >= 4
                    && bytes[0] = 0x3Cuy
                    && bytes[1] = 0uy
                    && bytes[2] = 0x3Fuy
                    && bytes[3] = 0uy
                then
                    0, Some(System.Text.UnicodeEncoding(false, false) :> System.Text.Encoding)
                elif
                    bytes.Length >= 4
                    && bytes[0] = 0uy
                    && bytes[1] = 0x3Cuy
                    && bytes[2] = 0uy
                    && bytes[3] = 0x3Fuy
                then
                    0, Some(System.Text.UnicodeEncoding(true, false) :> System.Text.Encoding)
                else
                    0, None

            let enc =
                match bomEnc with
                | Some e -> e
                | None ->
                    // the declaration is ASCII in every ASCII-compatible
                    // encoding; read it from the head as Latin-1
                    let head = System.Text.Encoding.Latin1.GetString(bytes, 0, min bytes.Length 512)
                    let m = xmlDeclEncoding.Match head

                    if m.Success then
                        let name = xmlDeclName who m

                        match xmlEncoding name with
                        // no BOM and an 8-bit `<?xml` head: a UTF-16/32
                        // label contradicts the bytes, whose decode
                        // would be mojibake
                        | Some e when xmlWideUnits e -> xmlWideContradiction who name "bytes start"
                        | Some e -> e
                        // pure ASCII reads the same under any
                        // ASCII-compatible label [D:xml-labels]
                        | None when bytes |> Array.forall (fun b -> b < 0x80uy) -> System.Text.Encoding.ASCII
                        | None -> xmlUndecodable who name
                    else
                        System.Text.UTF8Encoding(false) :> System.Text.Encoding

            // strict: an undecodable byte is an error, never U+FFFD
            // [D:encoding-law]
            let strict =
                System.Text.Encoding.GetEncoding(
                    enc.CodePage,
                    System.Text.EncoderFallback.ExceptionFallback,
                    System.Text.DecoderFallback.ExceptionFallback
                )

            try
                strict.GetString(bytes, bomLen, bytes.Length - bomLen)
            with :? System.Text.DecoderFallbackException ->
                failwith $"{who}: the document is not valid {enc.WebName} (its declared or default encoding)"

    let shown = cite (jsonSnippet text)

    let root =
        try
            // the nesting bound [D:xml-depth]: a streaming pre-scan stops
            // at the bound, before XDocument's superlinear build
            let deep =
                use sr = new System.IO.StringReader(text)
                use scan = System.Xml.XmlReader.Create(sr, settings)
                let mutable deep = false

                while not deep && scan.Read() do
                    if scan.NodeType = System.Xml.XmlNodeType.Element && scan.Depth >= xmlMaxDepth then
                        deep <- true

                deep

            if deep then
                None
            else
                use sr = new System.IO.StringReader(text)
                use reader = System.Xml.XmlReader.Create(sr, settings)
                Some (XDocument.Load reader).Root
        with
        // Prohibit's own error carries no position; the declaration's
        // spelling is what names it
        | :? System.Xml.XmlException when text.Contains "<!DOCTYPE" ->
            failwith
                $"{who}: a DTD (<!DOCTYPE ...>) is outside the XML subset — remove it; only the five predefined entities (&amp; &lt; &gt; &quot; &apos;) and character references read: {shown}"
        | _ ->
            // never System.Xml's words, mirroring the JSON boundary
            failwith $"{who}: not valid XML: {shown}"

    let root =
        match root with
        | Some r -> r
        | None ->
            failwith
                $"{who}: the document nests elements deeper than {xmlMaxDepth} levels, weir's bound for a document: {shown}"

    // children / attributes matched by local name — namespaces
    // (msbuild's default xmlns) are ignored so field names stay plain
    // [D:from-xml]
    let childElems (el: XElement) (name: string) =
        el.Elements() |> Seq.filter (fun e -> e.Name.LocalName = name)

    // a scalar or record field takes ONE element — a repeat is a seq
    // field's shape, never silently its first (yaml refuses a duplicate key)
    let childElem (el: XElement) (name: string) (shownName: string) (want: string) =
        match childElems el name |> Seq.truncate 2 |> List.ofSeq with
        | [] -> None
        | [ c ] -> Some c
        | _ ->
            failwith
                $"{who}: element <{name}> repeats in <{el.Name.LocalName}> for field '{shownName}' — declare {want} to read every one: {shown}"

    // an xmlns declaration is never an attribute; the unprefixed
    // attribute is the field's, a lone prefixed one reads by local name,
    // and two prefixed ones refuse [D:xml-attr-namespace]
    let attr (el: XElement) (name: string) (shownName: string) =
        let named =
            el.Attributes()
            |> Seq.filter (fun a -> not a.IsNamespaceDeclaration && a.Name.LocalName = name)
            |> List.ofSeq

        match named |> List.tryFind (fun a -> a.Name.Namespace = XNamespace.None) with
        | Some plain -> Some plain.Value
        | None ->
            match named with
            | [] -> None
            | [ a ] -> Some a.Value
            | _ ->
                // the first few say it: a prefix is looked up through every
                // declaration in scope, and a message is read by a person
                // [D:reader-scans-bounded]
                let spelled =
                    (named
                     |> List.truncate 4
                     |> List.map (fun a ->
                         match el.GetPrefixOfNamespace a.Name.Namespace with
                         | null -> name
                         | p -> $"{p}:{name}")
                     |> String.concat ", ")
                    + (if named.Length > 4 then
                           $" and {named.Length - 4} more"
                       else
                           "")

                failwith
                    $"{who}: attribute '{name}' on <{el.Name.LocalName}> for field '{shownName}' is spelled under more than one namespace prefix ({spelled}) and none is unprefixed — an attribute field reads one: {shown}"

    // a text leaf is the element's own text: child elements inside it
    // (mixed content) refuse rather than concatenate [D:from-xml-mixed]
    let textOf (c: XElement) (shownName: string) =
        match c.Elements() |> Seq.tryHead with
        | Some inner ->
            failwith
                $"{who}: element <{c.Name.LocalName}> for field '{shownName}' holds a child element <{inner.Name.LocalName}> — a text field reads an element with text only (mixed content is outside the XML subset): {shown}"
        | None -> c.Value

    // one element -> one row; `prefix` is the dotted path above it
    let rec objRowXml (prefix: string) (rdef: RecordDef) (el: XElement) : Value =
        let readField (name: string, ty: Ty) =
            let shownName = prefix + name

            let value =
                match Types.xmlAttr rdef name with
                // [<Attr>]: an attribute's text — present-or-none for Option
                | Some aname ->
                    match ty, attr el aname shownName with
                    | TNamed("Option", [ TStr ]), Some s -> VUnion("Some", Some(VStr s))
                    | TNamed("Option", [ TStr ]), None -> VUnion("None", None)
                    | TStr, Some s -> VStr s
                    | TStr, None ->
                        failwith
                            $"{who}: missing attribute '{aname}' on <{el.Name.LocalName}> for field '{shownName}' in: {shown}"
                    | _ -> unreachable "the checker restricts [<Attr>] to string / Option<string>"
                | None ->
                    match ty with
                    // a child element's inner text (required / optional)
                    | TStr ->
                        match childElem el name shownName "seq<string>" with
                        | Some c -> VStr(textOf c shownName)
                        | None ->
                            failwith
                                $"{who}: missing element <{name}> in <{el.Name.LocalName}> for field '{shownName}' in: {shown}"
                    | TNamed("Option", [ TStr ]) ->
                        match childElem el name shownName "seq<string>" with
                        | Some c -> VUnion("Some", Some(VStr(textOf c shownName)))
                        | None -> VUnion("None", None)
                    // repeated children: [<Elem "X">] names them, else the
                    // element type (a record) or the field name (strings)
                    | TSeq elem ->
                        let elemName =
                            match elem with
                            | TNamed(n, []) when defs.ContainsKey n -> Types.xmlElem rdef name n
                            | _ -> Types.xmlElem rdef name name

                        // zero-based, as weir's xs[i] [D:paths-zero-based]
                        childElems el elemName
                        |> Seq.mapi (fun i c ->
                            match elem with
                            | TStr -> VStr(textOf c $"{shownName}[{i}]")
                            | TNamed(n, []) when defs.ContainsKey n -> objRowXml $"{shownName}[{i}]." defs[n] c
                            | _ -> unreachable "the checker restricts an XML seq to strings or records")
                        |> List.ofSeq
                        |> List.toSeq
                        |> VSeq
                    // a nested element read as a record
                    | TNamed(n, []) when defs.ContainsKey n ->
                        match
                            childElem
                                el
                                name
                                shownName
                                (if n = name then
                                     $"seq<{n}>"
                                 else
                                     $"[<Elem \"{name}\">] seq<{n}>")
                        with
                        | Some c -> objRowXml (shownName + ".") defs[n] c
                        | None ->
                            failwith
                                $"{who}: missing element <{name}> in <{el.Name.LocalName}> for field '{shownName}' in: {shown}"
                    | _ -> unreachable $"the checker rejects XML field type {formatTy ty}"

            name, value

        VRecord(rdef.Name, rdef.Fields |> List.map readField)

    match top with
    | TopRec d -> objRowXml "" d root
    | TopUnion _
    | TopValue _ -> unreachable "the checker admits only records at the XML boundary"

// ---- the aligned-table boundary [D:from-table] ----------------------------

/// read header-aligned rows (kubectl/docker style) under the declared row
/// record [D:from-table]: the first non-blank line is the header; columns
/// slice by header offsets (a header boundary is a run of 2+ spaces, so
/// `CONTAINER ID` stays one column), never whitespace runs — a cell value
/// with spaces survives. Each field reads its column: [<Wire "…">] matches
/// the raw header verbatim, otherwise the normalized names match
/// (case-insensitive, alphanumerics only). Option reads an empty or
/// `<none>` cell as None; extra columns are ignored; blank lines skip.
let private tableRows (who: string) (def: RecordDef) (lines: string list) : Value =
    match Table.parse (lines |> List.mapi (fun i l -> i + 1, l)) with
    | Error e -> failwith $"{who}: {e}"
    | Ok(cols, rows) ->
        let colArr = List.toArray cols
        let headers = cols |> List.map (fun c -> c.Header) |> String.concat ", "

        // resolve each declared field to its column once, before any row
        let fieldCols =
            def.Fields
            |> List.map (fun (fname, fty) ->
                let wire = Types.wireName def fname

                // the attribute's presence decides, not its spelling: a
                // [<Wire>] equal to the field name still matches verbatim
                let hasWire =
                    Map.tryFind fname def.Attrs
                    |> Option.exists (List.exists (fun (n, _) -> n = "Wire"))

                let hit =
                    if hasWire then
                        // the Wire rule: the attribute names the raw header
                        colArr |> Array.tryFindIndex (fun c -> c.Header = wire)
                    else
                        colArr
                        |> Array.tryFindIndex (fun c -> Table.matchKey c.Header = Table.matchKey fname)

                match hit with
                | Some i -> fname, fty, i
                | None ->
                    let want = if hasWire then $"'{wire}'" else $"'{fname}'"
                    failwith $"{who}: missing column {want} for field '{fname}' — headers seen: {excerpt headers}")

        let cellValue (line: int) (col: Table.Column) (ty: Ty) (raw: string) : Value =
            let at = $"{who}: line {line}, col {col.Start + 1}: column '{col.Header}'"

            let scalar (t: Ty) (s: string) =
                match t with
                | TStr -> VStr s
                | TInt ->
                    match System.Int64.TryParse s with
                    | true, n -> VInt n
                    | _ -> failwith $"{at}: expected int, got '{excerpt s}'"
                | TFloat ->
                    match parseFloat s with
                    | Ok f -> VFloat f
                    | Error _ -> failwith $"{at}: expected float, got '{excerpt s}'"
                | TBool ->
                    match s with
                    | "true" -> VBool true
                    | "false" -> VBool false
                    | _ -> failwith $"{at}: expected bool (exactly true/false), got '{excerpt s}'"
                | t -> unreachable $"the checker restricts table cells to scalars: {formatTy t}"

            match ty with
            | TNamed("Option", [ inner ]) ->
                if Table.isAbsent raw then
                    VUnion("None", None)
                else
                    VUnion("Some", Some(scalar inner raw))
            | t ->
                if Table.isAbsent raw then
                    let shownCell = if raw = "" then "an empty cell" else $"a '{raw}' cell"
                    failwith $"{at}: {shownCell} — declare Option<{formatTy t}> to read it as None"
                else
                    scalar t raw

        // a cell that runs across a column's start would be cut in two
        // [D:from-table-straddle]; only the columns a field reads matter
        let lineArr = List.toArray lines
        let readCols = fieldCols |> List.map (fun (_, _, i) -> i) |> Set.ofList

        let refuseStraddle (n: int) =
            Table.firstStraddle (fun i -> readCols.Contains i || readCols.Contains(i - 1)) cols lineArr[n - 1]
            |> Option.iter (fun (i, run) ->
                // a run is shown up to a length a reader takes in
                let run = if run.Length > 80 then run.Substring(0, 80) + "…" else run

                failwith
                    $"{who}: line {n}, col {colArr[i].Start + 1}: '{quoteData run}' runs across the start of column '{colArr[i].Header}' — columns are cut at the header's offsets, so it would be split between '{colArr[i - 1].Header}' and '{colArr[i].Header}'; this row is not aligned under its header (right-aligned or overflowing text)")

        VSeq(
            rows
            |> List.map (fun (n, cs) ->
                refuseStraddle n
                let cellArr = List.toArray cs

                VRecord(
                    def.Name,
                    fieldCols
                    |> List.map (fun (fname, fty, i) ->
                        let raw = if i < cellArr.Length then cellArr[i] else ""
                        fname, cellValue n colArr[i] fty raw)
                ))
            |> List.toSeq
        )

// ---- the CSV boundary [D:csv-adapter] --------------------------------------

/// read comma-separated records under the declared row record
/// [D:csv-adapter]: the first record is the header; each field reads the
/// column named for it ([<Wire "…">] verbatim, otherwise the normalized
/// names match, as a table's do). A column no field names is ignored,
/// whatever its name [D:csv-hunt5]; a field with no column is None when
/// it is an Option and an error otherwise. An empty cell is None for an
/// Option, "" for a string, and an error for any other type
let private csvRows
    (who: string)
    (def: RecordDef)
    (udefs: Map<string, UnionDef>)
    (holdsSecret: bool)
    (lines: string list)
    : Value =
    // an element holding line breaks is several lines, as the other
    // adapters read it
    let lines = lines |> List.collect (fun l -> l.Split '\n' |> List.ofArray)

    // a bad cell is excerpted [D:excerpt], or withheld when the row
    // type holds a Secret [D:from-secret-excerpt]
    let cite (s: string) =
        if holdsSecret then secretExcerpt else $"'{excerpt s}'"

    match Csv.parse (lines |> List.mapi (fun i l -> i + 1, l)) with
    | Error e -> failwith $"{who}: {e}"
    | Ok(hline, header, rows) ->
        let headers = List.toArray header
        let seen = header |> String.concat ", "

        let twice (h: string) =
            failwith $"{who}: line {hline}: the header names '{excerpt h}' twice — columns are matched by name"

        let where (pick: string -> bool) =
            headers |> Array.indexed |> Array.filter (snd >> pick) |> Array.map fst

        // the one column the name picks; two of one name refuse only
        // when a field reads them [D:csv-hunt5]
        let one (idx: int array) =
            match idx with
            | [||] -> None
            | [| i |] -> Some i
            | _ -> twice headers[idx[0]]

        let fieldCols =
            def.Fields
            |> List.map (fun (fname, fty) ->
                let wire = Types.wireName def fname

                let hasWire =
                    Map.tryFind fname def.Attrs
                    |> Option.exists (List.exists (fun (n, _) -> n = "Wire"))

                let hit =
                    if hasWire then
                        one (where ((=) wire))
                    else
                        one (where ((=) fname))
                        |> Option.orElseWith (fun () ->
                            let key = Table.matchKey fname

                            match where (fun h -> Table.matchKey h = key) with
                            | [||] -> None
                            | [| i |] -> Some i
                            | hits ->
                                let a, b = headers[hits[0]], headers[hits[1]]

                                if a = b then
                                    twice a
                                else
                                    failwith
                                        $"{who}: columns '{excerpt a}' and '{excerpt b}' both match the field '{fname}' — spell one exactly as the field, or name the column with [<Wire \"…\">]")

                match hit, fty with
                | None, TNamed("Option", _) -> fname, fty, -1
                | None, _ ->
                    let want = if hasWire then $"'{wire}'" else $"'{fname}'"

                    failwith
                        $"{who}: missing column {want} for field '{fname}' — the header has: {excerpt seen} (declare the field Option to read a file without it)"
                | Some i, _ -> fname, fty, i)

        // a validated type's cell is its payload's [D:csv-hunt5]
        let validated (t: Ty) =
            match t with
            | TNamed(n, []) when udefs.ContainsKey n && udefs[n].Validated.IsSome ->
                match udefs[n].Cases with
                | [ (_, Some pty) ] -> Some(udefs[n].Validated.Value, pty)
                | _ -> unreachable "checkDecl admits validate on one case with a payload"
            | _ -> None

        let rec payloadTy (t: Ty) =
            match validated t with
            | Some(_, pty) -> payloadTy pty
            | None -> t

        let cellValue (line: int) (fname: string) (col: int) (ty: Ty) (raw: string) : Value =
            // the header is the file's own text [D:tty-diag-sanitize]
            let at = $"{who}: line {line}: column '{excerpt headers[col]}'"

            let rec scalar (t: Ty) (s: string) =
                match validated t, t, Types.fieldCodec def fname with
                | Some(id, pty), _, _ ->
                    match runCreate id (scalar pty s) with
                    | Ok v -> v
                    // a validator's message may quote the cell
                    // [D:from-secret-excerpt]
                    | Error _ when holdsSecret -> refuse $"{at}: the cell is refused by its type, {secretExcerpt}"
                    | Error msg -> failwith $"{at}: {msg}"
                | _, _, Some c ->
                    let num =
                        match System.Int64.TryParse s with
                        | true, n -> Some n
                        | _ -> None

                    // the codec's message quotes the cell
                    // [D:from-secret-excerpt]
                    if holdsSecret then
                        try
                            decodeCoded at c (Some s) num
                        with Failure _ ->
                            refuse $"{at}: [<{codecName c}>] does not read this cell, {secretExcerpt}"
                    else
                        decodeCoded at c (Some s) num
                | _, TStr, _ -> VStr s
                // the cell wraps on the way in [D:secret-read]
                | _, TSecret, _ -> VSecret s
                | _, TInt, _ ->
                    match System.Int64.TryParse s with
                    | true, n -> VInt n
                    | _ -> refuse $"{at}: expected int, got {cite s}"
                | _, TFloat, _ ->
                    match parseFloat s with
                    | Ok f -> VFloat f
                    | Error _ -> refuse $"{at}: expected float, got {cite s}"
                | _, TBool, _ ->
                    match s with
                    | "true" -> VBool true
                    | "false" -> VBool false
                    | _ -> refuse $"{at}: expected bool (exactly true/false), got {cite s}"
                | _, TUuid, _ ->
                    match parseUuid s with
                    | Ok g -> VUuid g
                    | Error _ when holdsSecret -> refuse $"{at}: expected uuid, got {cite s}"
                    | Error e -> failwith $"{at}: {e}"
                | _, t, _ -> unreachable $"the checker restricts CSV cells to scalars: {formatTy t}"

            match ty with
            | TNamed("Option", [ inner ]) ->
                if raw = "" then
                    VUnion("None", None)
                else
                    VUnion("Some", Some(scalar inner raw))
            | t when
                (payloadTy t = TStr || payloadTy t = TSecret)
                && (Types.fieldCodec def fname).IsNone
                ->
                scalar t raw
            | t when raw = "" -> failwith $"{at}: an empty cell — declare Option<{formatTy t}> to read it as None"
            | t -> scalar t raw

        VSeq(
            rows
            |> List.map (fun (n, cs) ->
                let cellArr = List.toArray cs

                VRecord(
                    def.Name,
                    fieldCols
                    |> List.map (fun (fname, fty, i) ->
                        if i < 0 then
                            fname, VUnion("None", None)
                        else
                            fname, cellValue n fname i fty cellArr[i])
                ))
            |> List.toSeq
        )

/// write records as CSV [D:csv-adapter]: the header, then a record per
/// element, columns in the declared field order the node carries. The
/// header is the node's too, so an empty seq still writes it
/// [D:csv-hunt5]; a validated cell is its payload; None is an empty cell
let private csvLines
    (renames: Map<string, Map<string, string>>)
    (codecs: Map<string, Map<string, Codec>>)
    (unions: Map<string, WireCase>)
    (rows: seq<Value>)
    : seq<Value> =
    let column (key: string) =
        Map.tryFind key renames
        |> Option.defaultValue Map.empty
        |> Map.toList
        |> List.map snd

    let order = column "|csv-order"
    let header = column "|csv-header"

    let rec cell (where: string) (codec: Codec option) (v: Value) : string =
        match codec, v with
        | _, VUnion("None", None) -> ""
        | _, VUnion("Some", Some inner) -> cell where codec inner
        | _, VUnion(c, Some payload) when Map.tryFind c unions = Some WireValidated -> cell where codec payload
        | Some c, v ->
            match encodeCoded where c v with
            | VStr s -> s
            | VInt n -> string n
            | other -> unreachable $"a wire codec yields text or an integer, got {formatValue other}"
        | None, VStr s -> s
        | None, VInt n -> string n
        | None, VFloat f -> formatFloat f
        | None, VBool b -> if b then "true" else "false"
        | None, VUuid g -> formatUuid g
        | None, other -> unreachable $"the checker restricts CSV cells to scalars: {formatValue other}"

    seq {
        yield VStr(Csv.line header)

        for row in rows do
            match row with
            | VRecord(rname, fields) ->
                let cods = Map.tryFind rname codecs |> Option.defaultValue Map.empty

                yield
                    VStr(
                        order
                        |> List.map (fun f -> cell $"to csv: field '{f}'" (Map.tryFind f cods) (recGet f fields))
                        |> Csv.line
                    )
            | v -> unreachable $"the checker admits only records at the CSV boundary: {formatValue v}"
    }

let private lineText (who: string) (l: Value) : string =
    match l with
    | VStr s -> s
    | v -> unreachable $"the checker rejects '{who}' on non-string elements: {formatValue v}"

// a read error under a Secret-holding type [D:from-secret-excerpt]: what
// follows the adapter and the place it names may quote the document — a
// codec's `got '…'`, a validator's own message — so it is withheld,
// unless it was raised as a refusal weir worded itself
let private withholdDetail (msg: string) : string =
    let said = $"the value does not read as its declared type, {secretExcerpt}"

    match msg.Split(": ", 3) with
    | [| who; place; _ |] -> $"{who}: {place}: {said}"
    | [| who; _ |] -> $"{who}: {said}"
    | _ -> said

// the same for every element of a read that yields lazily
let private withholding (v: Value) : Value =
    let guard (f: unit -> 'a) : 'a =
        try
            f ()
        with Failure msg as e when not (e.Data.Contains "weir.refusal") ->
            failwith (withholdDetail msg)

    match v with
    | VBuiltin read ->
        VBuiltin(fun arg ->
            match guard (fun () -> read arg) with
            | VSeq items ->
                VSeq(
                    seq {
                        use e = items.GetEnumerator()
                        let mutable go = true

                        while go do
                            if guard (fun () -> e.MoveNext()) then
                                yield e.Current
                            else
                                go <- false
                    }
                )
            | read -> read)
    | v -> v

let rec private fromAdapter
    (fmt: string)
    (seqOf: bool)
    (mapOf: bool)
    (top: JsonTop)
    (defs: Map<string, RecordDef>)
    (udefs: Map<string, UnionDef>)
    : Value =
    if jsonTopHoldsSecret top defs udefs then
        withholding (fromAdapterRaw fmt seqOf mapOf top defs udefs)
    else
        fromAdapterRaw fmt seqOf mapOf top defs udefs

and private fromAdapterRaw
    (fmt: string)
    (seqOf: bool)
    (mapOf: bool)
    (top: JsonTop)
    (defs: Map<string, RecordDef>)
    (udefs: Map<string, UnionDef>)
    : Value =
    let holdsSecret = jsonTopHoldsSecret top defs udefs

    let cite (excerpt: string) =
        if holdsSecret then secretExcerpt else quoteData excerpt

    match fmt with
    // one document -> T, reading the root element [D:from-xml]; the
    // lines join back into the text they came from, as json does
    | "xml" ->
        VBuiltin(fun v ->
            match v with
            | VSeq lines ->
                let text = lines |> Seq.map (lineText "from") |> String.concat "\n"

                if text.Trim() = "" then
                    failwith "from xml: empty input — expected one XML document"

                xmlDoc "from xml" top defs cite (XmlText text)
            // the document's bytes decode per its BOM or declaration
            // [D:xml-encoding]
            | VBytes bytes ->
                if bytes.Length = 0 then
                    failwith "from xml: empty input — expected one XML document"

                xmlDoc "from xml" top defs cite (XmlBytes bytes)
            | v -> unreachable $"the checker rejects 'from' on {formatValue v}")
    // header-aligned rows -> seq<T> [D:from-table]: the header must be
    // read before any row slices, so the input materializes here
    | "table" ->
        VBuiltin(fun v ->
            match v with
            | VSeq lines ->
                let strs = lines |> Seq.map (lineText "from") |> List.ofSeq

                match top with
                | TopRec def -> tableRows "from table" def strs
                | TopUnion _
                | TopValue _ -> unreachable "the checker admits only records at the table boundary"
            | v -> unreachable $"the checker rejects 'from' on {formatValue v}")
    // comma-separated records -> seq<T> [D:csv-adapter]: a quoted cell
    // may span lines, so the input materializes here
    | "csv" ->
        VBuiltin(fun v ->
            match v with
            | VSeq lines ->
                let strs = lines |> Seq.map (lineText "from") |> List.ofSeq

                match top with
                | TopRec def -> csvRows "from csv" def udefs holdsSecret strs
                | TopUnion _
                | TopValue _ -> unreachable "the checker admits only records at the CSV boundary"
            | v -> unreachable $"the checker rejects 'from' on {formatValue v}")
    | f -> unreachable $"the checker rejects unknown format '{f}'"

// ---- the yaml boundary [D:yaml-v1] ----------------------------------------

// shape-directed conversion: the checker packed the resolved target
// tree; every error carries the node's line (the in-house parser's
// positions — something YamlDotNet's messages lacked)
// the typeless scalar/node rules [D:yaml-nodes] — pure and
// dependency-free, so the typed `DNode`-field read (yamlConvert's
// SNode) and the district/Yaml.parse path share one implementation
let yamlScalarValue (raw: string) (quoted: bool) : Value =
    // the single typeless scalar rule — the district and Yaml.parse
    // agree by construction [D:yaml-nodes]
    if not quoted && raw = "" then
        VUnion("DNull", None)
    elif not quoted && (raw = "true" || raw = "false") then
        VUnion("DBool", Some(VBool(raw = "true")))
    elif not quoted && yamlCoreNonFinite raw then
        // no float holds it: the text rides a DStr and writes back
        // plain [D:yaml-number-text]
        withSourceText raw (VUnion("DStr", Some(VStr raw)))
    else
        match (if quoted then None else yamlCoreRadixInt raw) with
        | Some(Some n) -> withSourceText raw (VUnion("DInt", Some(VInt n)))
        // past int64 a radix int is the decimal's sibling: its nearest
        // float, the text kept [D:yaml-float-text]
        | Some None ->
            let f = float (yamlRadixBig raw)

            if System.Double.IsFinite f then
                withSourceText raw (VUnion("DFloat", Some(VFloat f)))
            else
                withSourceText raw (VUnion("DStr", Some(VStr raw)))
        | None ->
            match (if quoted then (false, 0L) else System.Int64.TryParse raw) with
            | true, n when yamlLeadingZero raw -> withSourceText raw (VUnion("DInt", Some(VInt n)))
            | true, n -> VUnion("DInt", Some(VInt n))
            | _ ->
                // unquoted float-shaped literals self-type [D:floats-boundaries]
                // — `cpu: 1.5` must not render as "1.5" (same as int;
                // parseFloat refuses non-finite so nan/inf text stays string)
                match (if quoted then Error "" else parseFloat raw) with
                | Ok f -> yamlPlainFloatNode raw f
                // a 1.2 number past float range (1e400): no float holds it,
                // so the text rides a DStr and writes back plain, as .inf
                // does [D:yaml-float-text]
                | Error _ when not quoted && yamlCoreNumberRx.IsMatch raw ->
                    withSourceText raw (VUnion("DStr", Some(VStr raw)))
                | Error _ -> VUnion("DStr", Some(VStr raw))

// a string or a null the document spelled otherwise than weir would
// keeps its token [D:yaml-spelling]
let private yamlSpelled (token: string option) (wouldWrite: string) (value: Value) : Value =
    match token with
    | Some t when t <> wouldWrite && not (t |> Seq.exists Yaml.isNonchar) -> withSourceText t value
    | _ -> value

let private yamlSitsOf (written: Yaml.Written option) (node: Yaml.Node) : int option =
    match written with
    | Some w -> Yaml.sitsOf w node
    | None -> None

let rec yamlNodeValue (written: Yaml.Written option) (node: Yaml.Node) : Value =
    // the typeless read [D:yaml-nodes]: parsed structure into the
    // public DNode union — no tombstone or patch ctor can ever come
    // from here. A block's node carries the place it was read at
    // [D:yaml-layout], a scalar's the token the document wrote where
    // weir would write another [D:yaml-spelling], an entry's key and an
    // item's node the comments they own [D:yaml-comments]
    let value =
        match node with
        | Yaml.NNull _ ->
            match written with
            | Some w -> yamlSpelled (Yaml.tokenOf w node) "" (VUnion("DNull", None))
            | None -> VUnion("DNull", None)
        | Yaml.NBlock(text, _) -> yamlPlaced (yamlSitsOf written node) (VUnion("DStr", Some(VStr text)))
        | Yaml.NScalar(raw, false, _) ->
            match written, yamlScalarValue raw false with
            | Some _, (VUnion("DStr", _) as value) when Yaml.plainSpelled raw && (yamlPlainText value).IsNone ->
                withSourceText raw value
            | _, value -> value
        | Yaml.NScalar(raw, true, _) ->
            match written, yamlScalarValue raw true with
            | Some w, (VUnion("DStr", Some(VStr s)) as value) ->
                // a string with a line break would be written as a block
                yamlSpelled (Yaml.tokenOf w node) (if s.Contains '\n' then "" else Yaml.renderScalar s) value
            | _, value -> value
        | Yaml.NSeq(items, _) ->
            VUnion("DSeq", Some(VSeq(items |> List.map (yamlNodeValue written) |> List.toSeq)))
            |> yamlPlaced (yamlSitsOf written node)
        | Yaml.NMap(entries, _) ->
            match written with
            | Some w when w.KeyTrivia.Count > 0 ->
                for k, _ in entries do
                    match Yaml.keyTriviaOf w k with
                    | Some t ->
                        yamlKeyTrivia.AddOrUpdate(k, t)
                        yamlTriviaRead <- true
                    | None -> ()
            | _ -> ()

            VUnion(
                "DMap",
                Some(
                    VSeq(
                        entries
                        |> List.map (fun (k, v) -> VTuple [ VStr k; yamlNodeValue written v ])
                        |> List.toSeq
                    )
                )
            )
            |> yamlPlaced (yamlSitsOf written node)

    match written with
    | Some w when w.NodeTrivia.Count > 0 ->
        match Yaml.nodeTriviaOf w node with
        | Some t ->
            yamlNodeTrivia.AddOrUpdate(value, t)
            yamlTriviaRead <- true
        | None -> ()
    | _ -> ()

    value

// a binder refusal on its way out [D:validated-types]: the path grows
// as it passes each mapping field and sequence item, and the adapter's
// entry point turns it into its located error
// `place` is the path without the document's own text: a mapping key
// read as data is `[…]` there [D:from-secret-excerpt]
// `pathed`: the yaml and toml edges cite the path beside the line — a
// validator's refusal; the rest are located by their line alone
// `bare`: the message quotes nothing the document chose [D:json-binder]
exception private YamlInvalid of path: string * place: string * line: int * pathed: bool * bare: bool * msg: string

let private yamlRefuse (line: int) (msg: string) : 'a =
    raise (YamlInvalid("", "", line, false, false, msg))

let private yamlRefuseBare (line: int) (msg: string) : 'a =
    raise (YamlInvalid("", "", line, false, true, msg))

// ruling R3 [D:yaml-number-text]: a typed read of a leading-zero
// literal refuses — 1.2 reads decimal, the 1.1 readers beside weir
// (PyYAML, kubectl) do not; `asInt` offers the 0o spelling, which a
// float field cannot read
let private yamlLeadingZeroRefusal (line: int) (raw: string) (asInt: bool) : Value =
    let r = raw.TrimStart('-', '+')

    let n =
        System.Numerics.BigInteger.Parse(raw, System.Globalization.CultureInfo.InvariantCulture)

    let sign = if raw.StartsWith "-" then "-" else ""

    let theirs, octal =
        if r |> Seq.forall (fun c -> c <= '7') then
            let oct = yamlRadixBig ("0o" + r)
            // the core schema's 0o form is unsigned
            $"octal ({sign}{oct})",
            (if asInt && r = raw then
                 $"0o{(r.TrimStart '0').PadLeft(1, '0')} for octal, "
             else
                 "")
        else
            "a string", ""

    yamlRefuse
        line
        $"'{excerpt raw}' has a leading zero — YAML 1.2 (weir) reads decimal {n}, YAML 1.1 readers (PyYAML, kubectl) read it as {theirs}; write {octal}{n} for decimal, or quote it for a string"

let private yamlUnderAs (seg: string) (shown: string) (f: unit -> Value) : Value =
    let joined (seg: string) (path: string) =
        if path = "" then seg
        elif path.StartsWith "[" then seg + path
        else seg + "." + path

    try
        f ()
    with YamlInvalid(path, place, line, pathed, bare, msg) ->
        raise (YamlInvalid(joined seg path, joined shown place, line, pathed, bare, msg))

let private yamlUnder (seg: string) (f: unit -> Value) : Value = yamlUnderAs seg seg f

/// a yaml-family conversion with its refusals located: the line, and for
/// a validator's the field path
let private yamlLocated (who: string) (f: unit -> Value) : Value =
    try
        f ()
    with YamlInvalid(path, _, line, pathed, _, msg) ->
        let at = if pathed && path <> "" then $"{path}: " else ""
        failwith $"{who}: line {line}: {at}{msg}"

// what the one binder is told about the document's format
// [D:json-binder]
type private Dialect = {
    // is this scalar an offset-less TOML datetime [D:toml-local-instant]
    LocalDate: int -> string -> bool
    // the document's scalars carry their type (TOML, JSON) — an unquoted
    // one is a number or boolean, never text [D:toml-string-strict]
    Typed: bool
    Json: bool
    // the format's word for a scalar its spelling makes a string
    Quoted: string
    // what follows the refusal of an unquoted scalar in a string field
    Unquoted: string
    // what the parse kept of the document's writing, for a `DNode` the
    // read keeps [D:yaml-layout] [D:yaml-spelling]
    Written: Yaml.Written option
}

let private yamlDialect = {
    LocalDate = fun _ _ -> false
    Typed = false
    Json = false
    Quoted = "a quoted scalar"
    Unquoted = ""
    Written = None
}

// a JSON subtree as a `DNode` [D:json-yaml-field]: a number is DInt when
// integer-shaped and in range, else DFloat
let rec private jsonNodeValue (node: Yaml.Node) : Value =
    match node with
    | Yaml.NMap(entries, _) ->
        VUnion(
            "DMap",
            Some(
                VSeq(
                    entries
                    |> List.map (fun (k, v) -> VTuple [ VStr k; jsonNodeValue v ])
                    |> List.toSeq
                )
            )
        )
    | Yaml.NSeq(items, _) -> VUnion("DSeq", Some(VSeq(items |> List.map jsonNodeValue |> List.toSeq)))
    | Yaml.NScalar(s, true, _) -> VUnion("DStr", Some(VStr s))
    | Yaml.NScalar("true", false, _) -> VUnion("DBool", Some(VBool true))
    | Yaml.NScalar("false", false, _) -> VUnion("DBool", Some(VBool false))
    | Yaml.NScalar(raw, false, line) ->
        match System.Int64.TryParse raw with
        | true, n -> VUnion("DInt", Some(VInt n))
        | _ ->
            match parseFloat raw with
            | Ok f -> yamlFloatNode raw f
            | Error _ -> yamlRefuse line $"number {excerpt raw} is out of float range"
    | Yaml.NNull _ -> VUnion("DNull", None)
    | Yaml.NBlock _ -> unreachable "a JSON document holds no block scalar"

let rec private yamlConvertWith (d: Dialect) (shape: Yaml.Shape) (node: Yaml.Node) : Value =
    let yamlConvert = yamlConvertWith d

    match shape, node with
    // a validated type reads its payload, then runs `create`
    // [D:validated-types]
    | Yaml.SValid(_, id, inner), n ->
        match runCreate id (yamlConvert inner n) with
        | Ok v -> v
        | Error msg -> raise (YamlInvalid("", "", Yaml.nodeLine n, true, false, msg))
    | Yaml.SOpt _, Yaml.NNull _ -> VUnion("None", None)
    | Yaml.SOpt inner, n -> VUnion("Some", Some(yamlConvert inner n))
    // a typed document's boolean is no number [D:toml-string-strict]
    | (Yaml.SInt | Yaml.SFloat), Yaml.NScalar(("true" | "false"), false, line) when d.Typed ->
        let want = if shape = Yaml.SInt then "int" else "float"
        yamlRefuseBare line $"expected {want}, got a boolean"
    | (Yaml.SInt | Yaml.SFloat | Yaml.SBool), Yaml.NScalar(_, true, line) when d.Json ->
        let want =
            match shape with
            | Yaml.SInt -> "int"
            | Yaml.SFloat -> "float"
            | _ -> "bool"

        yamlRefuseBare line $"expected {want}, got a string"
    | Yaml.SInt, Yaml.NScalar(raw, quoted, line) ->
        if quoted then
            yamlRefuseBare line $"{d.Quoted} is a string; this field expects int"
        else
            match System.Int64.TryParse raw with
            | true, _ when yamlLeadingZero raw -> yamlLeadingZeroRefusal line raw true
            | true, n -> VInt n
            | _ ->
                match yamlCoreRadixInt raw with
                | Some(Some n) -> VInt n
                | Some None ->
                    yamlRefuse
                        line
                        $"'{excerpt raw}' is out of int range (int64) — declare the field DNode to keep its text"
                | None when integerShaped raw ->
                    yamlRefuse
                        line
                        $"'{excerpt raw}' is out of int range (int64) — declare the field DNode to keep its digits (a float would round them)"
                | None when (parseFloat raw).IsOk ->
                    yamlRefuse line $"expected int, got '{excerpt raw}' — declare the field float to read a decimal"
                | None -> yamlRefuse line $"expected int, got '{excerpt raw}'"
    | Yaml.SBool, Yaml.NScalar(raw, quoted, line) ->
        // exactly true/false (Env.load's rule: `yes`/`on`/`1` are
        // data, not booleans — the Norway problem cannot fire)
        if quoted then
            yamlRefuseBare line $"{d.Quoted} is a string; this field expects bool"
        elif raw = "true" then
            VBool true
        elif raw = "false" then
            VBool false
        else
            yamlRefuse line $"expected bool (exactly true/false), got '{excerpt raw}'"
    | Yaml.SFloat, Yaml.NScalar(raw, quoted, line) ->
        if quoted then
            yamlRefuseBare line $"{d.Quoted} is a string; this field expects float"
        else
            // parseFloat rejects non-finite; .inf/.nan get a dedicated
            // message — yaml can spell them, weir forbids the value
            match raw.Trim().ToLowerInvariant() with
            | ".inf"
            | "-.inf"
            | "+.inf"
            | ".nan"
            // TOML's spellings [D:from-toml]
            | "inf"
            | "-inf"
            | "nan"
            | "-nan" ->
                yamlRefuse
                    line
                    $"'{excerpt raw}' is not representable — weir floats are finite (non-finite results raise; there is no value to read into)"
            | _ ->
                match parseFloat raw with
                // a float field is no way around the int refusal
                // [D:yaml-float-text]
                | Ok f when yamlLeadingZero raw -> yamlLeadingZeroRefusal line raw false
                | Ok f -> VFloat f
                | Error _ -> yamlRefuse line $"expected float, got '{excerpt raw}'"
    | (Yaml.SStr | Yaml.SSecret), Yaml.NScalar(raw, false, line) when d.Typed ->
        let got =
            if raw = "true" || raw = "false" then
                "a boolean"
            else
                "a number"

        yamlRefuseBare line $"expected string, got {got}{d.Unquoted}"
    | Yaml.SStr, Yaml.NScalar(raw, _, _) -> VStr raw
    | Yaml.SSecret, Yaml.NScalar(raw, _, _) -> VSecret raw
    | Yaml.SCodec Iso8601, Yaml.NScalar(raw, _, line) when d.LocalDate line raw ->
        let what =
            if not (raw.Contains ':') then "a local date"
            elif not (raw.Contains '-') then "a local time"
            else "a local date-time"

        yamlRefuse
            line
            $"{excerpt raw} is {what} — it has no offset, so it names no instant; write an offset date-time (2024-03-01T10:00:00Z, or +02:00 for the zone), or read it into a string field"
    // a JSON boolean is no codec's input: it takes the mismatch below
    | Yaml.SCodec c, Yaml.NScalar(raw, quoted, line) when not (d.Json && not quoted && (raw = "true" || raw = "false")) ->
        // a JSON number is its integer and no text, a JSON string its
        // text and no integer [D:wire-codecs]
        let text, num =
            match (if quoted then (false, 0L) else System.Int64.TryParse raw) with
            | true, n -> (if d.Json then None else Some raw), Some n
            | _ when d.Json && not quoted -> yamlRefuse line $"[<{codecName c}>] reads an integer, got {excerpt raw}"
            | _ -> Some raw, None

        let where = $"from yaml: line {line}"

        try
            decodeCoded where c text num
        with Failure msg when msg.StartsWith(where + ": ") ->
            yamlRefuse line (msg.Substring(where.Length + 2))
    | Yaml.SUuid, Yaml.NScalar(raw, _, line) ->
        match parseUuid raw with
        | Ok g -> VUuid g
        | Error e -> yamlRefuse line e
    // blockness is quotedness's sibling [D:block-scalars]: a block
    // scalar is unambiguously a string
    | Yaml.SStr, Yaml.NBlock(text, _) -> VStr text
    | Yaml.SSecret, Yaml.NBlock(text, _) -> VSecret text
    | Yaml.SInt, Yaml.NBlock(_, line) -> yamlRefuseBare line "a block scalar is a string; this field expects int"
    | Yaml.SFloat, Yaml.NBlock(_, line) -> yamlRefuseBare line "a block scalar is a string; this field expects float"
    | Yaml.SBool, Yaml.NBlock(_, line) -> yamlRefuseBare line "a block scalar is a string; this field expects bool"
    | Yaml.SRec(name, fields), Yaml.NMap(entries, line) ->
        // extra keys are ignored; a missing or null required field
        // suggests Option [D:json-option]
        let get fname =
            entries |> List.tryFind (fun (k, _) -> k = fname)

        let fieldValues =
            fields
            |> List.map (fun (fname, wire, fshape) ->
                // the wire key matches the document; the field names
                // the record (and the message cites both when they
                // differ) [D:wire-keys]
                let wireNote = if wire <> fname then $" (wire key \"{wire}\")" else ""

                match get wire, fshape with
                | None, Yaml.SOpt _ -> fname, VUnion("None", None)
                | None, (Yaml.SSeq _ | Yaml.SPairs _) -> fname, VSeq []
                | None, Yaml.SMap _ -> fname, VMap Map.empty
                | None, _ ->
                    yamlRefuseBare
                        line
                        $"missing field '{fname}'{wireNote} in '{name}' — if the field is sometimes absent, declare it Option<…>; a type drafted from a sample only sees what the sample had"
                | Some(_, Yaml.NNull l),
                  (Yaml.SInt | Yaml.SFloat | Yaml.SStr | Yaml.SSecret | Yaml.SBool | Yaml.SUuid | Yaml.SCodec _ | Yaml.SRec _ | Yaml.SValid _) ->
                    yamlRefuseBare l $"field '{fname}' is null; declare it Option<…> to allow it"
                | Some(_, v), _ -> fname, yamlUnder fname (fun () -> yamlConvert fshape v))

        // an anonymous shape read from JSON takes the wire's order
        // [D:record-order]
        if d.Json && name.StartsWith "{|" then
            let wireOf = fields |> List.map (fun (fname, wire, _) -> fname, wire) |> Map.ofList

            let wireIndex (fname: string) =
                entries
                |> List.tryFindIndex (fun (k, _) -> k = wireOf[fname])
                |> Option.defaultValue System.Int32.MaxValue

            VRecord(name, fieldValues |> List.sortBy (fst >> wireIndex))
        else
            VRecord(name, fieldValues)
    // the tag dispatch [D:wire-unions]: the discriminator entry picks
    // the case, and the whole mapping reads as its payload record;
    // unmatched values take [<Other>] or refuse naming the cases; a
    // missing tag is a malformed document, never Other's
    | Yaml.SUnion(uname, tag, ucases, other), Yaml.NMap(entries, line) ->
        match entries |> List.tryFind (fun (k, _) -> k = tag) with
        | None -> yamlRefuseBare line $"missing tag field '{tag}' ({uname})"
        // a typed document's tag is a string, never a number
        // [D:toml-string-strict]
        | Some(_, Yaml.NScalar(tagValue, quoted, _)) when quoted || not d.Typed ->
            match ucases |> List.tryFind (fun (_, w, _) -> w = tagValue) with
            | Some(c, _, Some payloadShape) -> VUnion(c, Some(yamlConvert payloadShape node))
            | Some(c, _, None) -> VUnion(c, None)
            | None ->
                match other with
                | Some(oc, hasPayload) -> VUnion(oc, (if hasPayload then Some(VStr tagValue) else None))
                | None ->
                    let cases = ucases |> List.map (fun (_, w, _) -> w) |> String.concat ", "

                    yamlRefuse
                        line
                        $"tag '{tag}' is '{quoteData tagValue}', which matches no case of {uname} (cases: {cases})"
        | Some(_, n) ->
            let want = if d.Json then "a string" else "a string scalar"
            yamlRefuseBare (Yaml.nodeLine n) $"tag field '{tag}' ({uname}) expects {want}"
    | Yaml.SSeq inner, Yaml.NSeq(items, _) ->
        VSeq(
            items
            |> List.mapi (fun i item -> yamlUnder $"[{i}]" (fun () -> yamlConvert inner item))
            |> List.toSeq
        )
    // a null where a seq/mapping sits is the empty collection (the
    // yaml idiom: `ports:` with nothing below)
    | Yaml.SSeq _, Yaml.NNull _ -> VSeq []
    | Yaml.SPairs inner, Yaml.NMap(entries, _) ->
        VSeq(
            entries
            |> List.map (fun (k, v) ->
                VTuple [ VStr k; yamlUnderAs $"[\"{k}\"]" "[…]" (fun () -> yamlConvert inner v) ])
            |> List.toSeq
        )
    | Yaml.SPairs _, Yaml.NNull _ -> VSeq []
    // JSON's empty array reads as the empty mapping
    // [D:json-empty-mapping]
    | Yaml.SPairs _, Yaml.NSeq([], _) when d.Json -> VSeq []
    // the ID-keyed object [D:map-string]
    | Yaml.SMap inner, Yaml.NMap(entries, _) ->
        entries
        |> List.fold
            (fun m (k, v) -> Map.add (VStr k) (yamlUnderAs $"[\"{k}\"]" "[…]" (fun () -> yamlConvert inner v)) m)
            Map.empty
        |> VMap
    | Yaml.SMap _, Yaml.NNull _ -> VMap Map.empty
    // the opaque `DNode` field reads structure whole [D:yaml-empty-flow]
    // — an empty `{}` is DMap [], an empty `[]` is DSeq [], and any
    // node passes through
    | Yaml.SNode, n ->
        if d.Json then
            jsonNodeValue n
        else
            yamlNodeValue d.Written n
    | shape, node when d.Json ->
        let want =
            match shape with
            | Yaml.SInt -> "int"
            | Yaml.SFloat -> "float"
            | Yaml.SStr -> "string"
            | Yaml.SSecret -> "a string (Secret)"
            | Yaml.SBool -> "bool"
            | Yaml.SUuid -> "a uuid string"
            | Yaml.SCodec c -> $"a [<{codecName c}>] string or number"
            | Yaml.SRec(n, _) -> $"an object ({n})"
            | Yaml.SUnion(n, _, _, _) -> $"an object ({n})"
            | Yaml.SSeq _ -> "an array"
            | Yaml.SPairs _
            | Yaml.SMap _ -> "an object"
            | Yaml.SOpt _ -> "an optional value"
            | Yaml.SNode -> "a value"
            | Yaml.SValid(n, _, _) -> $"a {n}"

        let got =
            match node with
            | Yaml.NScalar(_, true, _) -> "a string"
            | Yaml.NScalar(("true" | "false"), false, _) -> "a boolean"
            | Yaml.NScalar _ -> "a number"
            | Yaml.NBlock _ -> "a string"
            | Yaml.NNull _ -> "null"
            | Yaml.NSeq _ -> "an array"
            | Yaml.NMap _ -> "an object"

        yamlRefuseBare (Yaml.nodeLine node) $"expected {want}, got {got}"
    | shape, node ->
        let want =
            match shape with
            | Yaml.SInt -> "an int scalar"
            | Yaml.SFloat -> "a float scalar"
            | Yaml.SStr -> "a string scalar"
            | Yaml.SSecret -> "a string scalar (Secret)"
            | Yaml.SBool -> "a bool scalar"
            | Yaml.SUuid -> "a uuid scalar"
            | Yaml.SCodec c -> $"a [<{codecName c}>] scalar"
            | Yaml.SRec(n, _) -> $"a mapping ({n})"
            | Yaml.SUnion(n, _, _, _) -> $"a mapping ({n})"
            | Yaml.SSeq _ -> "a sequence"
            | Yaml.SPairs _
            | Yaml.SMap _ -> "a mapping"
            | Yaml.SOpt _ -> "an optional value"
            | Yaml.SNode -> "a yaml node"
            | Yaml.SValid(n, _, _) -> $"a {n}"

        let got =
            match node with
            | Yaml.NScalar _ -> "a scalar"
            | Yaml.NBlock _ -> "a block scalar"
            | Yaml.NNull _ -> "null"
            | Yaml.NSeq _ -> "a sequence"
            | Yaml.NMap _ -> "a mapping"

        yamlRefuseBare (Yaml.nodeLine node) $"expected {want}, got {got}"

let private yamlConvert = yamlConvertWith yamlDialect

/// does a wire shape hold a Secret anywhere [D:from-secret-excerpt]
let rec private shapeHoldsSecret (shape: Yaml.Shape) : bool =
    match shape with
    | Yaml.SSecret -> true
    | Yaml.SOpt s
    | Yaml.SSeq s
    | Yaml.SMap s
    | Yaml.SPairs s -> shapeHoldsSecret s
    | Yaml.SRec(_, fields) -> fields |> List.exists (fun (_, _, s) -> shapeHoldsSecret s)
    | Yaml.SUnion(_, _, cases, _) -> cases |> List.exists (fun (_, _, p) -> Option.exists shapeHoldsSecret p)
    | Yaml.SValid(_, _, s) -> shapeHoldsSecret s
    | _ -> false

/// does a wire shape keep a `DNode` anywhere
let rec private shapeHoldsNode (shape: Yaml.Shape) : bool =
    match shape with
    | Yaml.SNode -> true
    | Yaml.SOpt s
    | Yaml.SSeq s
    | Yaml.SMap s
    | Yaml.SPairs s -> shapeHoldsNode s
    | Yaml.SRec(_, fields) -> fields |> List.exists (fun (_, _, s) -> shapeHoldsNode s)
    | Yaml.SUnion(_, _, cases, _) -> cases |> List.exists (fun (_, _, p) -> Option.exists shapeHoldsNode p)
    | Yaml.SValid(_, _, s) -> shapeHoldsNode s
    | _ -> false

let rec private yamlFromImpl (shape: Yaml.Shape) (stream: bool) : Value =
    if shapeHoldsSecret shape then
        withholding (yamlFromRaw shape stream)
    else
        yamlFromRaw shape stream

and private yamlFromRaw (shape: Yaml.Shape) (stream: bool) : Value =
    // a `DNode` the read keeps is placed as its document was
    // [D:yaml-layout]; a read that keeps none collects no places
    let keepsNodes = shapeHoldsNode shape

    VBuiltin(fun v ->
        match v with
        | VSeq lines ->
            let numbered = lines |> Seq.map (lineText "from yaml") |> Yaml.numberLines

            let parsed, yamlConvert =
                if keepsNodes then
                    match Yaml.parseDocsWritten numbered with
                    | Ok(docs, written) ->
                        Ok docs,
                        yamlConvertWith {
                            yamlDialect with
                                Written = Some written
                        }
                    | Error msg -> Error msg, yamlConvert
                else
                    Yaml.parseDocs numbered, yamlConvert

            match parsed with
            | Error msg -> failwith $"from yaml: {msg}"
            | Ok docs when stream ->
                // the stream cardinality [D:wire-unions]: N documents,
                // each converted through the same per-document shape —
                // an empty stream is zero documents, not an error
                VSeq(
                    docs
                    |> List.map (fun d -> yamlLocated "from yaml" (fun () -> yamlConvert shape d))
                    |> List.toSeq
                )
            | Ok [] -> refuse "from yaml: empty input — expected one document"
            | Ok [ doc ] ->
                // one document; the declared shape names the top level
                // [D:yaml-seq] — each mismatch message points at the
                // other spelling
                match shape, doc with
                | Yaml.SSeq _, Yaml.NMap _ ->
                    failwith
                        "from yaml: expected a sequence at the top level (the declared type is list<…>); got a mapping — write from yaml T"
                | Yaml.SRec(n, _), Yaml.NSeq _ ->
                    failwith $"from yaml: the top level is a sequence, not a mapping — declare list<{n}> to read it"
                | _ -> yamlLocated "from yaml" (fun () -> yamlConvert shape doc)
            | Ok docs ->
                // the one-document spelling stays one-document
                // [D:yaml-seq] — the stream form is the suggested
                // repair
                failwith
                    $"from yaml: reads one document; this input has {List.length docs} documents — read a stream with 'from yaml stream T'"
        | v -> unreachable $"the checker rejects 'from yaml' on {formatValue v}")

// the public node union back into the binder's tree [D:from-node]: a
// DStr is a string as a quoted scalar is, a number keeps the text it was
// read from; no node has a line
// as deep as the YAML reader reads [D:data-walk-bounded]: a node built past
// it is refused here, where the walk down it would otherwise end the process
let private nodeDepthLimit = 500

let rec private nodeOfValueAt (depth: int) (v: Value) : Yaml.Node =
    if depth > nodeDepthLimit then
        failwith
            $"from node: the node nests deeper than {nodeDepthLimit} levels — no YAML document is read that deep; a value built to it is not a document's shape"

    let nodeOfValue = nodeOfValueAt (depth + 1)

    let text (fallback: string) =
        match yamlPlainText v with
        | Some t -> t
        | None -> fallback

    match v with
    | VUnion("DStr", Some(VStr s)) ->
        match yamlPlainText v with
        | Some t -> Yaml.NScalar(t, false, 0)
        | None -> Yaml.NScalar(s, true, 0)
    | VUnion("DInt", Some(VInt n)) -> Yaml.NScalar(text (string n), false, 0)
    | VUnion("DFloat", Some(VFloat f)) -> Yaml.NScalar(text (formatFloat f), false, 0)
    | VUnion("DBool", Some(VBool b)) -> Yaml.NScalar((if b then "true" else "false"), false, 0)
    | VUnion("DNull", None) -> Yaml.NNull 0
    | VUnion("DSeq", Some(VSeq items)) -> Yaml.NSeq(items |> Seq.map nodeOfValue |> List.ofSeq, 0)
    | VUnion("DMap", Some(VSeq pairs)) ->
        Yaml.NMap(
            pairs
            |> Seq.map (fun p ->
                match p with
                | VTuple [ VStr k; n ] -> k, nodeOfValue n
                | v -> unreachable $"a DMap entry is a (string, DNode) pair; got {formatValue v}")
            |> List.ofSeq,
            0
        )
    | v -> unreachable $"the checker rejects 'from node' on {formatValue v}"

// from node T [D:from-node]: the yaml binder over a node a script built
// or parsed — failures name the field path, there being no line
let rec private nodeFromImpl (shape: Yaml.Shape) : Value =
    if shapeHoldsSecret shape then
        withholding (nodeFromRaw shape)
    else
        nodeFromRaw shape

and private nodeFromRaw (shape: Yaml.Shape) : Value =
    VBuiltin(fun v ->
        // under a Secret-holding type the detail is withheld here, by the
        // place and not by the message's shape [D:from-secret-excerpt]: a
        // top-level failure has no path for withholdDetail to keep
        let withheld (place: string) =
            let place = if place = "" then "the top level" else place
            failwith $"from node: {place}: the value does not read as its declared type, {secretExcerpt}"

        let secret = shapeHoldsSecret shape

        try
            // a DStr is the node's own word for what yaml calls quoted
            yamlConvertWith { yamlDialect with Quoted = "a DStr" } shape (nodeOfValueAt 1 v)
        with
        | YamlInvalid(_, place, _, _, _, _) when secret -> withheld place
        | Failure _ when secret -> withheld ""
        | YamlInvalid(path, _, _, _, _, msg) ->
            let at = if path = "" then "" else $"{path}: "
            failwith $"from node: {at}{msg}")

// from toml T [D:from-toml]: the toml parser builds the yaml node tree and
// the yaml binder converts it
let rec private tomlFromImpl (shape: Yaml.Shape) : Value =
    if shapeHoldsSecret shape then
        withholding (tomlFromRaw shape)
    else
        tomlFromRaw shape

and private tomlFromRaw (shape: Yaml.Shape) : Value =
    VBuiltin(fun v ->
        match v with
        | VSeq lines ->
            let text = lines |> Seq.map (lineText "from toml") |> String.concat "\n"

            match Toml.parseDocAt text with
            // a parse detail quotes the document [D:from-secret-excerpt]
            | Error(line, _) when shapeHoldsSecret shape ->
                refuse $"from toml: line {line}: not a valid TOML document (detail withheld: the type holds a Secret)"
            | Error(line, msg) -> failwith $"from toml: line {line}: {msg}"
            | Ok doc ->
                let dialect = {
                    LocalDate = fun line raw -> doc.LocalDates.Contains((line, raw))
                    Typed = true
                    Json = false
                    Quoted = "the value"
                    Unquoted = " — a TOML string is quoted; quote the value, or declare the field's own type"
                    Written = None
                }

                yamlLocated "from toml" (fun () -> yamlConvertWith dialect shape doc.Root)
        | v -> unreachable $"the checker rejects 'from toml' on {formatValue v}")

// ---- the json boundary on the one binder [D:json-binder] -------------------

// one JSON document as the binder's tree: a string is a quoted scalar, a
// number or boolean an unquoted one; a repeated key last-wins at its
// first position [D:mapping-dupkeys]. A node's line counts from
// `firstLine`. Error (Some why) for a valid document weir bounds, Error
// None for text that is not JSON
type private JsonFrame = {
    IsObject: bool
    Line: int
    Keys: System.Collections.Generic.List<string>
    Index: System.Collections.Generic.Dictionary<string, int>
    Items: System.Collections.Generic.List<Yaml.Node>
    mutable Key: string
}

let private jsonNodeTree (firstLine: int) (text: string) : Result<Yaml.Node, string option> =
    let bytes = System.Text.Encoding.UTF8.GetBytes text

    // the document parser skips a UTF-8 BOM; the bare reader does not
    let start =
        if bytes.Length >= 3 && bytes[0] = 0xEFuy && bytes[1] = 0xBBuy && bytes[2] = 0xBFuy then
            3
        else
            0

    let mutable reader =
        System.Text.Json.Utf8JsonReader(
            System.ReadOnlySpan<byte>(bytes, start, bytes.Length - start),
            System.Text.Json.JsonReaderOptions(MaxDepth = jsonMaxDepth)
        )

    let stack = System.Collections.Generic.Stack<JsonFrame>()
    let mutable root = Yaml.NNull firstLine
    let mutable line = firstLine
    let mutable pos = start

    let frame (isObject: bool) (line: int) = {
        IsObject = isObject
        Line = line
        Keys = System.Collections.Generic.List<string>()
        Index = System.Collections.Generic.Dictionary<string, int>()
        Items = System.Collections.Generic.List<Yaml.Node>()
        Key = ""
    }

    let add (node: Yaml.Node) : Yaml.Node option =
        if stack.Count = 0 then
            Some node
        else
            let f = stack.Peek()

            if f.IsObject then
                match f.Index.TryGetValue f.Key with
                | true, i -> f.Items[i] <- node
                | _ ->
                    f.Index[f.Key] <- f.Items.Count
                    f.Keys.Add f.Key
                    f.Items.Add node
            else
                f.Items.Add node

            None

    let close () : Yaml.Node =
        let f = stack.Pop()

        if f.IsObject then
            Yaml.NMap(List.init f.Items.Count (fun i -> f.Keys[i], f.Items[i]), f.Line)
        else
            Yaml.NSeq(List.ofSeq f.Items, f.Line)

    try
        while reader.Read() do
            let at = start + int reader.TokenStartIndex

            while pos < at do
                if bytes[pos] = 10uy then
                    line <- line + 1

                pos <- pos + 1

            let done' =
                match reader.TokenType with
                | System.Text.Json.JsonTokenType.StartObject ->
                    stack.Push(frame true line)
                    None
                | System.Text.Json.JsonTokenType.StartArray ->
                    stack.Push(frame false line)
                    None
                | System.Text.Json.JsonTokenType.PropertyName ->
                    stack.Peek().Key <- reader.GetString()
                    None
                | System.Text.Json.JsonTokenType.EndObject
                | System.Text.Json.JsonTokenType.EndArray -> add (close ())
                | System.Text.Json.JsonTokenType.String -> add (Yaml.NScalar(reader.GetString(), true, line))
                | System.Text.Json.JsonTokenType.Number ->
                    add (Yaml.NScalar(System.Text.Encoding.UTF8.GetString reader.ValueSpan, false, line))
                | System.Text.Json.JsonTokenType.True -> add (Yaml.NScalar("true", false, line))
                | System.Text.Json.JsonTokenType.False -> add (Yaml.NScalar("false", false, line))
                | _ -> add (Yaml.NNull line)

            match done' with
            | Some node -> root <- node
            | None -> ()

        Ok root
    with :? System.Text.Json.JsonException ->
        match parseJsonBounded text with
        | Error why -> Error why
        | Ok doc ->
            doc.Dispose()
            Error None

let private jsonDialect = {
    LocalDate = fun _ _ -> false
    Typed = true
    Json = true
    Quoted = "the value"
    Unquoted = ""
    Written = None
}

let private jsonKindOf (node: Yaml.Node) : string =
    match node with
    | Yaml.NMap _ -> "object"
    | Yaml.NSeq _ -> "array"
    | Yaml.NNull _ -> "null"
    | Yaml.NScalar(_, true, _)
    | Yaml.NBlock _ -> "string"
    | Yaml.NScalar(("true" | "false"), false, _) -> "boolean"
    | Yaml.NScalar _ -> "number"

/// parse one document and read it under the declared shape: the type
/// decides what the top level must be, never the input
/// [D:from-json-seq]. `who` names the adapter and `shown` is the input a
/// top-level refusal cites — the line for jsonl, a snippet for a joined
/// document [D:from-jsonl]; below the top level a refusal is located by
/// its line and field path
let private jsonBind
    (who: string)
    (wantSeq: bool)
    (wantMap: bool)
    (top: JsonTop)
    (shape: Yaml.Shape)
    (holdsSecret: bool)
    (shown: string)
    (firstLine: int)
    (text: string)
    : Value =
    let root =
        try
            match jsonNodeTree firstLine text with
            | Ok node -> node
            // never System.Text.Json's words [D:json-boundary]
            | Error(Some why) -> refuse $"{who}: valid JSON, but {why}: {shown}"
            | Error None -> refuse $"{who}: not valid JSON: {shown}"
        // an escape naming a lone surrogate (`"\ud800"`) is valid JSON
        // grammar but not text [D:json-boundary]
        with :? System.InvalidOperationException ->
            refuse
                $"{who}: a string escape is a lone surrogate (\\uD800-\\uDFFF without its pair), which is not text, in: {shown}"

    let topName, rows =
        match top with
        | TopRec d -> d.Name, true
        | TopUnion u -> u.Name, true
        | TopValue ty -> formatTy ty, false

    let kind = jsonKindOf root

    if wantMap then
        match root with
        | Yaml.NMap _ -> ()
        | Yaml.NSeq _ when rows ->
            refuse
                $"{who}: the top level is a JSON array, but the declared type is Map<string, {topName}> — declare list<{topName}> to read an array, in: {shown}"
        | _ ->
            refuse
                $"{who}: the top level is a JSON {kind}, but the declared type is Map<string, {topName}>, in: {shown}"
    elif wantSeq then
        match root with
        | Yaml.NSeq _ -> ()
        | Yaml.NMap _ when rows ->
            refuse
                $"{who}: expected an array (the declared type is list<{topName}>); got an object — write from json {topName}, in: {shown}"
        | _ -> refuse $"{who}: the top level is a JSON {kind}, but the declared type is list<{topName}>, in: {shown}"
    elif rows then
        match root with
        | Yaml.NMap _ -> ()
        // the suggested seq<T> spelling exists, so the message can point
        // at it
        | Yaml.NSeq _ when who = "from json" ->
            refuse
                $"{who}: the top level is a JSON array, not an object — declare list<{topName}> to read it, in: {shown}"
        | _ ->
            let contract =
                if who = "from json" then
                    "from json T reads one object document"
                else
                    "from jsonl T reads one object per element"

            refuse $"{who}: the top level is a JSON {kind}, not an object — {contract}, in: {shown}"

    try
        yamlConvertWith jsonDialect shape root
    with YamlInvalid(path, place, line, _, bare, msg) ->
        let at (p: string) = if p = "" then "" else $"{p}: "

        // under a Secret-holding type a refusal that quotes the document
        // is withheld, its place kept [D:from-secret-excerpt]
        if not holdsSecret then
            failwith $"{who}: line {line}: {at path}{msg}"
        elif bare then
            refuse $"{who}: line {line}: {at place}{msg}"
        else
            refuse $"{who}: line {line}: {at place}the value does not read as its declared type, {secretExcerpt}"

let rec private jsonFromImpl (fmt: string) (seqOf: bool) (mapOf: bool) (top: JsonTop) (shape: Yaml.Shape) : Value =
    if shapeHoldsSecret shape then
        withholding (jsonFromRaw fmt seqOf mapOf top shape)
    else
        jsonFromRaw fmt seqOf mapOf top shape

and private jsonFromRaw (fmt: string) (seqOf: bool) (mapOf: bool) (top: JsonTop) (shape: Yaml.Shape) : Value =
    let holdsSecret = shapeHoldsSecret shape

    let cite (excerpt: string) =
        if holdsSecret then secretExcerpt else quoteData excerpt

    match fmt with
    // one document -> T: join the elements back into the text they
    // came from (a pretty-printed body pipes straight in) [D:from-jsonl]
    | "json" ->
        VBuiltin(fun v ->
            match v with
            | VSeq lines ->
                let text = lines |> Seq.map (lineText "from") |> String.concat "\n"

                if text.Trim() = "" then
                    refuse "from json: empty input — expected one JSON document"

                jsonBind "from json" seqOf mapOf top shape holdsSecret (cite (jsonSnippet text)) 1 text
            | v -> unreachable $"the checker rejects 'from' on {formatValue v}")
    // one document per element -> seq<T> (NDJSON, `to json`'s shape)
    | _ ->
        VBuiltin(fun v ->
            match v with
            | VSeq lines ->
                // a blank line separates nothing — a trailing newline
                // (a file's last line, `printf '…\n\n'`) is not a document
                VSeq(
                    lines
                    |> Seq.indexed
                    |> Seq.choose (fun (i, l) ->
                        match l with
                        | VStr s when s.Trim() = "" -> None
                        | VStr s -> Some(jsonBind "from jsonl" false false top shape holdsSecret (cite s) (i + 1) s)
                        | v -> unreachable $"the checker rejects 'from' on non-string elements: {formatValue v}")
                )
            | v -> unreachable $"the checker rejects 'from' on {formatValue v}")

// the renderer: value-driven (records/seqs/scalars/Option/DNodes).
// Record fields render alphabetically (the VRecord representation's
// existing rule — same as to json); DMap preserves its own order (the
// user-controlled escape). A None field omits its key; a None element
// renders `null` (both per the json-option split).
// the emitter's lines [D:yaml-emit-linear]: a block is indented and
// joined without copying what it holds, and its lines are written once,
// at the end, each with the shifts of the blocks around it
type private YLines =
    | YNone
    | YList of string list
    | YShift of int * YLines
    | YCat of YLines list

// A block carries the place its node was read at, when it has one
// [D:yaml-layout]: its owner indents it there.
type private Rendered =
    | Inline of string
    // a mapping's or a sequence's lines, flush left; `ends`: its last
    // line is a block scalar's content, and this is the column of that
    // scalar's key — a line after it and right of that column would be
    // read as more of the scalar [D:yaml-comments]
    | Block of lines: YLines * isSeq: bool * sits: int option * ends: int option
    // a literal block scalar [D:block-scalars]: the header rides the
    // key/item line, content lines indent one level under it
    | BlockScalar of header: string * content: string list * sits: int option

// a string renders as a block scalar when it holds newlines (and no
// wilder control characters) [D:block-scalars]; the form is
// deterministic — one trailing newline is `|`, none is `|-`; strings
// with more have no form in the subset (`|+` is rejected) and fall
// back below, since dropping bytes is the one thing a renderer must
// never do
let private renderString (s: string) : Rendered =
    // U+2028/U+2029 are line breaks to a YAML reader, so block content
    // cannot carry them; the quoted form escapes them [D:block-scalars]
    let tame =
        s
        |> Seq.forall (fun c ->
            (not (System.Char.IsControl c) || c = '\n' || c = '\t')
            && c <> '\u2028'
            && c <> '\u2029'
            && not (Yaml.isNonchar c))

    // multiple trailing newlines have no block form in the subset (`|+`
    // is rejected) — they fall back to the quoted-with-escapes spelling:
    // valid, exact, round-trips; every legal string stays renderable
    // [D:content-bytes]. A first content line starting with space/tab
    // also falls back: block content indentation is detected from the
    // first non-empty line, so its leading space would be read as
    // indentation, and the indicator that says otherwise is not
    // written. A later line indents freely against the first
    // [D:block-scalar-indent]
    let firstLineFlush =
        s.Split '\n'
        |> Array.tryFind (fun l -> l <> "")
        |> Option.forall (fun l -> not (l.StartsWith " " || l.StartsWith "\t"))

    if
        s.Contains '\n'
        && tame
        && s.TrimEnd '\n' <> ""
        && not (s.EndsWith "\n\n")
        && firstLineFlush
    then
        let keep = s.EndsWith "\n"
        let body = if keep then s.Substring(0, s.Length - 1) else s
        BlockScalar((if keep then "|" else "|-"), body.Split '\n' |> List.ofArray, None)
    else
        Inline(Yaml.renderScalar s)

// nesting ceiling [D:yaml-depth]: yamlRender recurses once per level,
// so a value built iteratively (a Seq.fold nesting a DSeq) overflows the
// native stack with an uncatchable StackOverflow — the tool must never
// crash on hostile data. 100 sits far above any real tree (kubectl nests
// ~10) and safely below the stack crash floor: yamlRender's heavy frames
// overflow a small-stack worker/test thread at ~600 nesting levels, so the
// bound matches the show renderer's MaxDepth rather than a higher number
// the stack cannot reach. The guard turns the crash into a clean error.
let private yamlMaxDepth = 100

// A comment line that sat left of the entry it belongs to is written
// there again [D:yaml-comments]: it carries its column, counted from
// the block it is in and so below zero, until the blocks around it have
// indented it back; one still left of the document's edge sits at it.
let private yamlOutdent (column: int) (text: string) : string =
    if column >= 0 then
        String.replicate column " " + text
    else
        "\uFFFF" + string column + "\uFFFE" + text

let private yamlOutdented (line: string) : (int * string) option =
    if line.Length > 0 && line[0] = '\uFFFF' then
        let close = line.IndexOf '\uFFFE'
        Some(int (line.Substring(1, close - 1)), line.Substring(close + 1))
    else
        None

// one line moved right: a blank stays blank, and a comment still left
// of its block's edge moves toward it [D:yaml-comments]
let private yamlShiftLine (n: int) (l: string) : string =
    if n = 0 || l = "" then
        l
    elif l[0] <> '\uFFFF' then
        String.replicate n " " + l
    else
        match yamlOutdented l with
        | Some(column, text) -> yamlOutdent (column + n) text
        | None -> String.replicate n " " + l

let private yOf (lines: string list) : YLines =
    if lines.IsEmpty then YNone else YList lines

let private yCat (parts: YLines list) : YLines =
    match parts |> List.filter (fun part -> not part.IsYNone) with
    | [] -> YNone
    | [ one ] -> one
    | many -> YCat many

let private indentBy (n: int) (lines: YLines) : YLines =
    if n = 0 || lines.IsYNone then lines else YShift(n, lines)

// the first line as it stands, and the lines after it
let rec private yUncons (lines: YLines) : (string * YLines) option =
    match lines with
    | YNone
    | YList []
    | YCat [] -> None
    | YList(first :: rest) -> Some(first, yOf rest)
    | YShift(n, inner) ->
        yUncons inner
        |> Option.map (fun (first, rest) -> yamlShiftLine n first, indentBy n rest)
    | YCat(head :: tail) ->
        match yUncons head with
        | Some(first, YNone) ->
            Some(
                first,
                match tail with
                | [] -> YNone
                | [ one ] -> one
                | _ -> YCat tail
            )
        | Some(first, rest) -> Some(first, YCat(rest :: tail))
        | None -> yUncons (YCat tail)

// every line, written once, its shifts summed
let private yFlatten (lines: YLines) : string list =
    let out = ResizeArray<string>()
    let pending = System.Collections.Generic.Stack<struct (int * YLines)>()
    pending.Push(struct (0, lines))

    while pending.Count > 0 do
        let struct (shift, node) = pending.Pop()

        match node with
        | YNone -> ()
        | YList ls ->
            for l in ls do
                out.Add(yamlShiftLine shift l)
        | YShift(n, inner) -> pending.Push(struct (shift + n, inner))
        | YCat parts ->
            for part in List.rev parts do
                pending.Push(struct (shift, part))

    List.ofSeq out

// an entry's or an item's lines with the comments it owns: the lines
// above it, the comment ending its first line, the lines trailing it —
// those no further right than the key of a block scalar it ends in,
// where a deeper line would be read as content [D:yaml-comments]
let private yamlWithTrivia (trivia: Yaml.Trivia option) (ends: int option) (lines: YLines) : YLines =
    // the first line is taken out only where there is trivia to put on it
    match
        trivia
        |> Option.bind (fun t -> yUncons lines |> Option.map (fun parts -> t, parts))
    with
    | None -> lines
    | Some(t, (first, rest)) ->
        let above =
            t.Before
            |> List.map (fun (column, text) -> if text = "" then "" else yamlOutdent column text)

        let below =
            t.After
            |> List.map (fun (column, text) ->
                if text = "" then
                    ""
                else
                    let column =
                        match ends with
                        | Some key -> min column key
                        | None -> column

                    String.replicate (max 0 column) " " + text)

        yCat [ yOf above; YList [ first + t.Tail ]; rest; yOf below ]

// the comment and blank lines a block opens with: an item's first
// entry's, to be written above the dash, not after it
let private yamlLeadingTrivia (lines: YLines) : string list * YLines =
    let isTrivia (l: string) =
        l = ""
        || l[0] = '\uFFFF'
        || l = "---"
        || ((l[0] = '#' || l[0] = ' ') && l.TrimStart().StartsWith "#")

    let rec split (lead: string list) (rest: YLines) =
        match yUncons rest with
        | Some(first, after) when isTrivia first -> split (first :: lead) after
        | _ -> List.rev lead, rest

    split [] lines

// how far right a block sits when its node remembers no place: a
// mapping and a sequence under their key, an item's content after its
// dash [D:yaml-layout]
type private YamlSteps = {
    Mapping: int
    Sequence: int
    Item: int
}

// a place holds only where the node now stands: a sequence read at its
// key's column, moved into an item, cannot keep it [D:yaml-layout]
let private yamlHeld (least: int) (sits: int option) : int option =
    sits |> Option.filter (fun n -> n >= least)

// the document's own steps — the first place of each kind its nodes
// remember, so what a patch adds is indented as the rest is; weir's two
// columns where none does. A sequence no document placed sits where a
// mapping would. Only a seq already in memory is walked: the writer
// enumerates a lazy one once. The walk reads a document's opening
// nodes and stops: a value that remembers nothing is not walked whole
// to learn it [D:yaml-layout]
let private yamlSteps (doc: Value) : YamlSteps =
    let mutable map = None
    let mutable seq = None
    let mutable item = None
    let mutable budget = 4096

    let inMemory (xs: seq<Value>) : seq<Value> =
        if ListView.InMemory xs then xs else Seq.empty

    let rec walk (depth: int) (afterDash: bool) (v: Value) : unit =
        if budget > 0 && depth <= yamlMaxDepth && (map.IsNone || seq.IsNone || item.IsNone) then
            budget <- budget - 1

            match v with
            | VUnion(("DMap" | "DSeq") as case, Some(VSeq inner)) ->
                let sits = yamlSits v

                if afterDash then
                    (if item.IsNone then
                         item <- yamlHeld 2 sits)
                elif case = "DSeq" then
                    (if seq.IsNone then
                         seq <- yamlHeld 0 sits)
                elif map.IsNone then
                    map <- yamlHeld 1 sits

                for child in inMemory inner do
                    walk (depth + 1) (case = "DSeq") child
            | VUnion(_, Some payload) -> walk depth afterDash payload
            | VTuple [ VStr _; value ] -> walk depth false value
            | VRecord(_, fields) ->
                for _, value in fields do
                    walk (depth + 1) false value
            | VSeq items ->
                for child in inMemory items do
                    walk (depth + 1) true child
            | _ -> ()

    walk 0 false doc

    let mapStep =
        map
        |> Option.orElse (seq |> Option.filter (fun n -> n > 0))
        |> Option.defaultValue 2

    {
        Mapping = mapStep
        Sequence = defaultArg seq mapStep
        Item = defaultArg item 2
    }

// A block is written as far right of its key or dash as its node was
// read. One with no place sits as its siblings do, else as the block
// around it, else by the document's steps [D:yaml-layout]
let rec private yamlRender
    (renames: Map<string, Map<string, string>>)
    (unions: Map<string, WireCase>)
    (depth: int)
    (steps: YamlSteps)
    (guide: Yaml.Shape option)
    (v: Value)
    : Rendered =
    if depth > yamlMaxDepth then
        failwith $"to yaml: the value nests deeper than {yamlMaxDepth} — the emitter needs finite trees"

    // a None record field omits its key [D:json-option]'s yaml face; a
    // None pair value is the entry's data and writes null, as to json
    // does [D:yaml-pair-none]
    let renderMapWith (omitNone: bool) (entries: (string * Value * Yaml.Shape option) list) : YLines * int option =
        let sibling (case: string) (least: int) (step: int) =
            entries
            |> List.tryPick (fun (_, v, _) ->
                match v with
                | VUnion(c, Some _) when c = case -> yamlHeld least (yamlSits v)
                | _ -> None)
            |> Option.defaultValue step

        let steps = {
            steps with
                Mapping = sibling "DMap" 1 steps.Mapping
                Sequence = sibling "DSeq" 0 steps.Sequence
        }

        // whether the block ends inside a block scalar is its last
        // entry's answer
        let last = ref None

        let lines =
            entries
            |> List.map (fun (k, v, g) ->
                match v with
                | VUnion("None", None) when omitNone -> YNone
                | _ ->
                    let key = Yaml.renderKey k

                    // a place read sets the step for what sits inside it
                    let inside =
                        match v with
                        | VUnion("DMap", Some _) ->
                            match yamlHeld 1 (yamlSits v) with
                            | Some n -> { steps with Mapping = n }
                            | None -> steps
                        | VUnion("DSeq", Some _) ->
                            match yamlHeld 0 (yamlSits v) with
                            | Some n -> { steps with Sequence = n }
                            | None -> steps
                        | _ -> steps

                    let lines, ends =
                        match yamlRender renames unions (depth + 1) inside g v with
                        | Inline "" -> YList [ $"{key}:" ], None
                        | Inline s -> YList [ $"{key}: {s}" ], None
                        | Block(lines, true, sits, ends) ->
                            let n = yamlHeld 0 sits |> Option.defaultValue steps.Sequence
                            yCat [ YList [ $"{key}:" ]; indentBy n lines ], ends |> Option.map ((+) n)
                        | Block(lines, false, sits, ends) ->
                            let n = yamlHeld 1 sits |> Option.defaultValue steps.Mapping
                            yCat [ YList [ $"{key}:" ]; indentBy n lines ], ends |> Option.map ((+) n)
                        | BlockScalar(h, content, sits) ->
                            yCat [
                                YList [ $"{key}: {h}" ]
                                indentBy (yamlHeld 1 sits |> Option.defaultValue steps.Mapping) (yOf content)
                            ],
                            Some 0

                    // an entry's comments ride its key [D:yaml-comments]
                    match yamlKeyTriviaOf k with
                    | None ->
                        last.Value <- ends
                        lines
                    | Some t ->
                        last.Value <- (if t.After.IsEmpty then ends else None)
                        yamlWithTrivia (Some t) ends lines)

        yCat lines, last.Value

    let renderMap = renderMapWith true

    let renderSeq (g: Yaml.Shape option) (items: Value list) : YLines * int option =
        let steps = {
            steps with
                Item =
                    items
                    |> List.tryPick (fun v ->
                        match v with
                        | VUnion(("DMap" | "DSeq"), Some _) -> yamlHeld 2 (yamlSits v)
                        | _ -> None)
                    |> Option.defaultValue steps.Item
        }

        let last = ref None

        let lines =
            items
            |> List.map (fun item ->
                let inside =
                    match item with
                    | VUnion(("DMap" | "DSeq"), Some _) ->
                        match yamlHeld 2 (yamlSits item) with
                        | Some n -> { steps with Item = n }
                        | None -> steps
                    | _ -> steps

                let lines, ends =
                    match yamlRender renames unions (depth + 1) inside g item with
                    | Inline "" -> YList [ "- null" ], None
                    | Inline s -> YList [ $"- {s}" ], None
                    | BlockScalar(h, content, sits) ->
                        yCat [
                            YList [ $"- {h}" ]
                            indentBy (yamlHeld 1 sits |> Option.defaultValue steps.Item) (yOf content)
                        ],
                        Some 0
                    // a sequence no document placed on its dash's line nests
                    // block-wise under a bare `-` [D:yaml-empty-typed], two
                    // columns in
                    | Block(lines, true, sits, ends) when (yamlHeld 2 sits).IsNone ->
                        yCat [ YList [ "-" ]; indentBy 2 lines ], ends |> Option.map ((+) 2)
                    | Block(lines, _, sits, ends) ->
                        let n = yamlHeld 2 sits |> Option.defaultValue steps.Item

                        // the comments its first entry owns go above the dash
                        let lead, entries = yamlLeadingTrivia lines

                        match yUncons entries with
                        | Some(first, rest) ->
                            yCat [
                                indentBy n (yOf lead)
                                YList [ "-" + String.replicate (n - 1) " " + first ]
                                indentBy n rest
                            ],
                            ends |> Option.map ((+) n)
                        | None -> yCat [ indentBy n (yOf lead); YList [ "-" ] ], None

                // an item's comments ride its node [D:yaml-comments]
                match yamlNodeTriviaOf item with
                | None ->
                    last.Value <- ends
                    lines
                | Some t ->
                    last.Value <- (if t.After.IsEmpty then ends else None)
                    yamlWithTrivia (Some t) ends lines)

        yCat lines, last.Value

    // a mapping whose every entry is omitted (an all-None record) is the
    // empty flow mapping — never no text at all, which reads back as
    // null and drops a stream document [D:yaml-empty-doc]
    let mapping (lines: YLines, ends: int option) =
        if lines.IsYNone then
            Inline "{}"
        else
            Block(lines, false, None, ends)

    // the child guides [D:yaml-empty-typed]
    let recGuide (g: Yaml.Shape option) (f: string) =
        match g with
        | Some(Yaml.SRec(_, fs)) -> fs |> List.tryPick (fun (n, _, sh) -> if n = f then Some sh else None)
        | _ -> None

    let wireEntries (rname: string) (fields: (string * Value) list) (g: Yaml.Shape option) =
        let rens = Map.tryFind rname renames |> Option.defaultValue Map.empty

        fields
        |> List.map (fun (f, fv) -> (Map.tryFind f rens |> Option.defaultValue f), fv, recGuide g f)

    let itemGuide, valueGuide =
        match guide with
        | Some(Yaml.SSeq g) -> Some g, None
        | Some(Yaml.SPairs g) -> None, Some g
        | _ -> None, None

    match v with
    | VInt n -> Inline(string n)
    | VFloat f -> Inline(yamlFloat f)
    | VDur n -> Inline(formatDuration n)
    | VSize b -> Inline(formatSize b)
    | VBool b -> Inline(if b then "true" else "false")
    | VStr s -> renderString s
    // the canonical text [D:wire-table], quoted when YAML would misread it
    | VUuid g -> renderString (formatUuid g)
    | VUnion("DStr", Some(VStr s)) ->
        match yamlWrittenText v with
        | Some t -> Inline t
        | None ->
            match renderString s with
            | BlockScalar(header, content, _) -> BlockScalar(header, content, yamlSits v)
            | rendered -> rendered
    | VUnion("DInt", Some(VInt n)) -> Inline(yamlPlainText v |> Option.defaultWith (fun () -> string n))
    | VUnion("DFloat", Some(VFloat f)) -> Inline(yamlPlainText v |> Option.defaultWith (fun () -> yamlFloat f))
    | VUnion("DBool", Some(VBool b)) -> Inline(if b then "true" else "false")
    | VUnion("DNull", None) -> Inline(yamlWrittenText v |> Option.defaultValue "")
    // empty DNode collections render as the empty flow forms so they
    // round-trip [D:yaml-empty-flow] — a bare `key:` reads back as null
    | VUnion("DSeq", Some(VSeq items)) when Seq.isEmpty items -> Inline "[]"
    | VUnion("DMap", Some(VSeq pairs)) when Seq.isEmpty pairs -> Inline "{}"
    | VUnion("DSeq", Some(VSeq items)) ->
        let lines, ends = renderSeq None (List.ofSeq items)
        Block(lines, true, yamlSits v, ends)
    | VUnion("DMap", Some(VSeq pairs)) ->
        let entries =
            pairs
            |> Seq.map (fun p ->
                match p with
                | VTuple [ VStr k; v ] -> k, v, None
                | v -> unreachable $"the checker rejects DMap over {formatValue v}")
            |> List.ofSeq

        refuseDupKeys "to yaml" (entries |> List.map (fun (k, _, _) -> k))
        let lines, ends = renderMap entries
        Block(lines, false, yamlSits v, ends)
    | VUnion("Some", Some inner) ->
        let g =
            match guide with
            | Some(Yaml.SOpt g) -> Some g
            | _ -> None

        yamlRender renames unions (depth + 1) steps g inner
    | VUnion("None", None) -> Inline "null" // element position; fields omit above
    // a validated case writes its payload [D:validated-types]
    | VUnion(c, Some payload) when Map.tryFind c unions = Some WireValidated ->
        let g =
            match guide with
            | Some(Yaml.SValid(_, _, g)) -> Some g
            | g -> g

        yamlRender renames unions depth steps g payload
    // a tagged case renders its payload with the tag entry first
    // [D:wire-unions]; the [<Other>] case refuses — nothing faithful
    // can be written
    | VUnion(c, payload) when unions.ContainsKey c ->
        let tagField, tagValue, isOther =
            match unions[c] with
            | WireTagged(f, v, o) -> f, v, o
            | WireValidated -> unreachable $"to yaml: a validated case '{c}' always carries a payload"

        if isOther then
            failwith
                $"to yaml: '{c}' is the [<Other>] fallback — it names a tag that matched no case, and nothing faithful can be written from it"

        let caseGuide =
            match guide with
            | Some(Yaml.SUnion(_, _, cases, _)) -> cases |> List.tryPick (fun (n, _, p) -> if n = c then p else None)
            | _ -> None

        let payloadEntries =
            match payload with
            | Some(VRecord(rname, fields)) -> wireEntries rname fields caseGuide
            | None -> []
            | Some v -> unreachable $"the declaration law rejects a tagged payload of {formatValue v}"

        mapping (renderMap ((tagField, VStr tagValue, None) :: payloadEntries))
    | VRecord(rname, fields) ->
        // wire keys on the yaml wire too [D:wire-keys]
        mapping (renderMap (wireEntries rname fields guide))
    | VSeq items ->
        let items = List.ofSeq items

        // a pair-seq is one mapping (the seq<string * _> rule)
        let asPairs =
            items
            |> List.map (fun i ->
                match i with
                | VTuple [ VStr k; v ] -> Some(k, v)
                | _ -> None)

        if not items.IsEmpty && asPairs |> List.forall Option.isSome then
            let entries =
                asPairs |> List.map (fun p -> let k, v = Option.get p in k, v, valueGuide)

            refuseDupKeys "to yaml" (entries |> List.map (fun (k, _, _) -> k))
            mapping (renderMapWith false entries)
        elif items.IsEmpty then
            // an empty seq is a flow empty at any depth, so `Some []`
            // reads back `Some []`; the type picks the form
            // [D:yaml-empty-typed] — a seq<string * _> is the empty
            // mapping, any other seq the empty sequence
            match guide with
            | Some(Yaml.SPairs _) -> Inline "{}"
            | _ -> Inline "[]"
        else
            let lines, ends = renderSeq itemGuide items
            Block(lines, true, None, ends)
    | v -> unreachable $"the checker rejects 'to yaml' on {formatValue v}"

let private yamlToLines
    (renames: Map<string, Map<string, string>>)
    (unions: Map<string, WireCase>)
    (guide: Yaml.Shape option)
    (v: Value)
    : string list =
    // the string ceiling crossed while rendering is refused in weir's
    // words [D:int-narrowing]
    guardStrBuild "to yaml" (fun () ->
        let steps = yamlSteps v

        let lines, ends =
            match yamlRender renames unions 0 steps guide v with
            // a null document is the word, never empty text [D:yaml-empty-doc] —
            // the bare inline is a mapping value's form (`key:`), not a document's
            | Inline "" -> YList [ "null" ], None
            | Inline s -> YList [ s ], None
            | Block(lines, _, _, ends) -> lines, ends
            | BlockScalar(h, content, sits) ->
                yCat [
                    YList [ h ]
                    indentBy (yamlHeld 1 sits |> Option.defaultValue steps.Mapping) (yOf content)
                ],
                Some 0

        // a document that is one scalar owns its comments by its node; a
        // comment left of the document's edge sits at it [D:yaml-comments]
        yamlWithTrivia (yamlNodeTriviaOf v) ends lines
        |> yFlatten
        |> List.map (fun l ->
            match yamlOutdented l with
            | Some(_, text) -> text
            | None -> l))

let private yamlToImpl
    (renames: Map<string, Map<string, string>>)
    (unions: Map<string, WireCase>)
    (stream: bool)
    (guide: Yaml.Shape option)
    : Value =
    VBuiltin(fun v ->
        match v with
        // `to yaml stream` [D:yaml-seq-doc]: one document per element
        // — the bundle write. Without the keyword a seq is a single
        // sequence document (yamlRender's own VSeq arm, matching
        // json's array), and a pair-seq is a single mapping document.
        | VSeq items when stream ->
            let docs = items |> Seq.map (yamlToLines renames unions guide) |> List.ofSeq

            let lines =
                match docs with
                | [] -> []
                | first :: rest ->
                    // a document that kept its own `---` brings it
                    // [D:yaml-comments]
                    let opens (d: string list) =
                        d
                        |> List.takeWhile (fun l -> l = "" || l.StartsWith "#" || l = "---")
                        |> List.contains "---"

                    first @ (rest |> List.collect (fun d -> if opens d then d else "---" :: d))

            VSeq(lines |> List.map VStr |> List.toSeq)
        | v -> VSeq(yamlToLines renames unions guide v |> List.map VStr |> List.toSeq))

let scalarString (what: string) (v: Value) : string =
    match v with
    | VStr s -> s
    // a Secret splices to argv in the clear [D:secret]: `curl -H
    // $auth` needs the real value. print/printerr reject Secret at
    // the type (printArgTy), so this arm is reached only via argv —
    // marked so argv-rendering messages mask it [D:secret-argv-mask]
    | VSecret s ->
        Proc.markSecretWord s
        s
    | VUuid g -> formatUuid g
    | VInt n -> string n
    | VBool true -> "true"
    | VBool false -> "false"
    | VFloat f -> formatFloat f
    | v -> unreachable $"the checker rejects {what} {formatValue v}"

// how a typed Regex group's text becomes its value
// [D:regex-typed-groups]; set where the boundary conversions are
let private regexGroupReader: (RegexRead -> string -> Result<Value, string>) ref =
    ref (fun _ _ -> Error "no reader")

let rec private tryBind (p: Pattern) (v: Value) : (string * Value) list option =
    match p.PKind, v with
    | PWildcard, _ -> Some []
    | PVar name, _ -> Some [ name, v ]
    | PBool b, VBool v -> if b = v then Some [] else None
    | PBool _, v -> unreachable $"the checker rejects bool patterns on {formatValue v}"
    | PInt n, VInt v -> if n = v then Some [] else None
    | PInt _, v -> unreachable $"the checker rejects int patterns on {formatValue v}"
    | PStr s, VStr v -> if s = v then Some [] else None
    | PStr _, v -> unreachable $"the checker rejects string patterns on {formatValue v}"
    | PUnit, _ -> Some []
    | PRecord fields, VRecord(_, vfields) ->
        // irrefutable by checking [D:record-patterns]: every field
        // exists (checked) and every sub-pattern binds — the fold can
        // only ever produce Some
        fields
        |> List.fold
            (fun acc ((f, _), sub) ->
                acc
                |> Option.bind (fun bs ->
                    match recTryGet f vfields with
                    | Some v -> tryBind sub v |> Option.map (fun b -> bs @ b)
                    | None -> unreachable $"the checker guarantees record-pattern field '{f}'"))
            (Some [])
    | PRecord _, v -> unreachable $"the checker rejects record patterns on {formatValue v}"
    | PTuple ps, VTuple vs when List.length ps = List.length vs -> bindAll (List.zip ps vs)
    | PTuple _, v -> unreachable $"the checker rejects tuple patterns on {formatValue v}"
    | PCase(ctor, None, _), VUnion(case, None) -> if ctor = case then Some [] else None
    | PCase(ctor, Some argPat, _), VUnion(case, Some payload) -> if ctor = case then tryBind argPat payload else None
    | PCase _, VUnion _ -> None
    | PCase _, v -> unreachable $"the checker rejects constructor patterns on {formatValue v}"
    | PRegex(pat, _, _, binder, groups), VStr s ->
        // the cached instance from check time [D:regex-pattern]; group
        // i binds leaf i (an unmatched optional group binds "")
        (match compileRegex pat with
         | Error msg -> unreachable $"the checker rejects invalid regex literals: {msg}"
         | Ok rx ->
             let m = regexGuarded pat s (fun () -> rx.Match s)

             if not m.Success then
                 None
             else
                 // a typed group's text is read as its type
                 // [D:regex-typed-groups]: a bare type raises on text
                 // that is not one, Option and Result hold the outcome
                 let group (i: int) =
                     let raw = m.Groups[i].Value

                     match List.tryItem (i - 1) groups |> Option.flatten with
                     | None -> VStr raw
                     | Some { Read = Some r } ->
                         // a validated read runs code of its own: the
                         // match keeps the position
                         let cur = RunPos.Current
                         let exact = RunPos.Exact
                         let read = regexGroupReader.Value r raw
                         RunPos.Current <- cur
                         RunPos.Exact <- exact

                         match read, r.Wrap with
                         | Ok v, RPlain -> v
                         | Ok v, ROption -> VUnion("Some", Some v)
                         | Ok v, RResult -> VUnion("Ok", Some v)
                         | Error _, ROption -> VUnion("None", None)
                         | Error e, RResult -> VUnion("Error", Some(VStr e))
                         | Error e, RPlain -> failwith $"Regex group {i}: {e}"
                     | Some _ -> unreachable "the checker resolves every typed Regex group"

                 match binder.PKind with
                 | PUnit
                 | PWildcard -> Some []
                 | PVar n -> Some [ n, group 1 ]
                 | PTuple ps ->
                     ps
                     |> List.mapi (fun i sp -> sp, i + 1)
                     |> List.choose (fun (sp, i) ->
                         match sp.PKind with
                         | PVar n -> Some(n, group i)
                         | _ -> None)
                     |> Some
                 | _ -> unreachable "the checker constrains Regex binders to unit/name/tuple")
    | PRegex _, v -> unreachable $"the checker rejects Regex patterns on {formatValue v}"
    // seq patterns [D:seq-patterns]: probes pull from the match-site
    // cache (see TEMatch) — bounded force, memoize-once
    | PSeqNil, VSeq items -> if Seq.isEmpty items then Some [] else None
    | PCons(h, t), VSeq items ->
        (match items |> Seq.truncate 1 |> List.ofSeq with
         | [ first ] ->
             tryBind h first
             |> Option.bind (fun hb -> tryBind t (VSeq(restOf items)) |> Option.map (fun tb -> hb @ tb))
         | _ -> None)
    | PSeqList ps, VSeq items ->
        let probe = items |> Seq.truncate (List.length ps + 1) |> List.ofSeq

        if List.length probe <> List.length ps then
            None
        else
            bindAll (List.zip ps probe)
    | (PSeqNil | PCons _ | PSeqList _), v -> unreachable $"the checker rejects seq patterns on {formatValue v}"

// the rest of a list is a list [D:list-type]: the tail of one in memory
// is a view of it, never a pull
and private restOf (items: seq<Value>) : seq<Value> =
    match items with
    | :? (Value list) as l -> List.tail l :> seq<Value>
    | :? (Value[]) as a -> System.ArraySegment<Value>(a, 1, a.Length - 1) :> seq<Value>
    | :? System.ArraySegment<Value> as s -> s.Slice 1 :> seq<Value>
    | :? ListView as v -> ListView(Seq.skip 1 v.Items) :> seq<Value>
    | :? System.Collections.Generic.ICollection<Value> -> Seq.skip 1 items |> Seq.toArray :> seq<Value>
    | _ -> Seq.skip 1 items

and private bindAll (pairs: (Pattern * Value) list) : (string * Value) list option =
    (Some [], pairs)
    ||> List.fold (fun acc (p, v) -> acc |> Option.bind (fun bs -> tryBind p v |> Option.map (fun b -> bs @ b)))


// binder patterns are irrefutable by checking, so the bind always
// succeeds — the None arm is the standard checker-guarantee marker
/// a pattern's binds laid over a scope, null where it does not match: the
/// shapes a match arm usually has bind in place, the rest through tryBind
let rec private bindInto (p: Pattern) (v: Value) (env: Scope) : Scope =
    match p.PKind, v with
    | PWildcard, _
    | PUnit, _ -> env
    | PVar name, _ -> env.Add(name, v)
    | PInt n, VInt i -> if n = i then env else null
    | PBool b, VBool x -> if b = x then env else null
    | PCase(ctor, None, _), VUnion(case, None) -> if ctor = case then env else null
    | PCase(ctor, Some argPat, _), VUnion(case, Some payload) ->
        if ctor = case then bindInto argPat payload env else null
    | PCase _, VUnion _ -> null
    | PTuple ps, VTuple vs when List.length ps = List.length vs ->
        let mutable e = env
        let mutable ps = ps
        let mutable vs = vs

        while not (isNull e) && not ps.IsEmpty do
            e <- bindInto ps.Head vs.Head e
            ps <- ps.Tail
            vs <- vs.Tail

        e
    | _ ->
        match tryBind p v with
        | Some bindings -> bindings |> List.fold (fun (e: Scope) (n, bv) -> e.Add(n, bv)) env
        | None -> null

let bindPattern (p: Pattern) (v: Value) : (string * Value) list =
    match tryBind p v with
    | Some bs -> bs
    | None -> unreachable $"the checker guarantees binder patterns match; got {formatValue v}"

let private wrapOpt (ty: Ty) (v: Value) : Value =
    match ty with
    | TNamed("Option", _) -> VUnion("Some", Some v)
    | _ -> v

/// a flat boundary's validated fields [D:validated-types]: each parsed
/// payload runs its type's `create` (innermost first, for a validated
/// type over another); a refusal joins the boundary's one error, named
/// by `label` (the flag or the variable). A field that failed to parse
/// (the VUnit placeholder) stays as it is — its problem is recorded.
/// An `Option<T>` field validates inside Some; None is the absent field,
/// never an absent payload (the checker refuses an optional payload).
let private validateFlat
    (secret: bool)
    (report: string -> string -> unit)
    (label: string -> string)
    (def: RecordDef)
    (fields: (string * Value) list)
    : (string * Value) list =
    let build (f: string) (ids: string list) (v: Value) =
        ids
        |> List.rev
        |> List.fold (fun acc id -> acc |> Result.bind (runCreate id)) (Ok v)
        |> function
            | Ok built -> built
            // a validator's message may quote what it was given
            // [D:boundary-secret-wide]
            | Error _ when secret ->
                report f $"{label f}: the value is refused by its type, {secretExcerpt}"
                VUnit
            | Error msg ->
                report f $"{label f}: {msg}"
                VUnit

    fields
    |> List.map (fun (f, v) ->
        match Types.fieldValidators def f, v with
        | [], _
        | _, VUnit
        | _, VUnion("None", None) -> f, v
        | ids, VUnion("Some", Some inner) ->
            match build f ids inner with
            | VUnit -> f, VUnit
            | built -> f, VUnion("Some", Some built)
        | ids, VSeq items ->
            let built = items |> Seq.map (build f ids) |> List.ofSeq

            if List.contains VUnit built then
                f, VUnit
            else
                f, VSeq built
        | ids, v -> f, build f ids v)

// ---- Args.load [D:typed-argv] ------------------------------------
// collect-then-raise over Session.ScriptArgs; --help short-circuits
// before validation (help must work on invalid invocations)

// the <value> hint on a value-taking flag [D:argv-help-slots]: every
// non-bool field takes a value, so every one gets a slot named for its
// type (bare and Option alike — an optional still takes a value). bool
// is presence-only, so it never shows one.
// the enum flags of the Args.load being read [D:args-enum-flags]: each
// union's case names, set when the load starts
let mutable private argvEnums: Map<string, string list> = Map.empty

let private argvValueSlot (ty: Ty) : string =
    let inner =
        match ty with
        | TNamed("Option", [ t ]) -> t
        | t -> t

    match inner with
    | TInt -> " <int>"
    | TStr -> " <string>"
    | TFloat -> " <float>"
    | TDur -> " <duration>"
    | TSize -> " <size>"
    | TInstant -> " <instant>"
    | TSecret -> " <secret>"
    // the words the flag takes, as they are usually typed
    | TNamed(un, []) when argvEnums.ContainsKey un ->
        " <"
        + (argvEnums[un] |> List.map (fun c -> c.ToLowerInvariant()) |> String.concat "|")
        + ">"
    | _ -> ""

// a string default shows as data [D:args-help-default]: escapes render
// visibly (the error-data rule — a newline never splits the row), and an
// empty or whitespace-only literal is quoted so the row still says what
// the default is
let private argvDefaultText (s: string) : string =
    if s.Trim() = "" then $"\"{s}\"" else quoteData s

let private argvUsageLinesWith (flagShorts: Map<string, string>) (def: RecordDef) : string list =
    // an anonymous type's fields are sorted ordinally (its canonical name);
    // the help sorts by the flag spelling so the list reads alphabetically
    // [D:env-inline-type]
    let fields =
        if def.Name.StartsWith "{|" then
            Argv.flagFields def |> List.sortBy (fun (f, _) -> Argv.kebabFlag f)
        else
            Argv.flagFields def

    fields
    |> List.collect (fun (f, ty) ->
        let flag = "--" + Argv.kebabFlag f

        let short =
            match Map.tryFind flag flagShorts with
            | Some sh -> $"-{sh}, "
            | None -> "    "

        // a validated field shows its type's name [D:validated-types]
        let slot =
            match Types.fieldValidatedName def f with
            | Some n -> $" <{n}>"
            | None -> argvValueSlot ty

        let left = $"  {short}{flag}{slot}"

        let need =
            match ty, Argv.defaultOf def f with
            | TBool, Some(ABool true) -> $"default: on — --no-{Argv.kebabFlag f} disables"
            | TBool, _ -> ""
            | TNamed("Option", _), _ -> "optional"
            | _, Some(AStr s) -> $"default: {argvDefaultText s}"
            | _, Some(AInt n) -> $"default: {n}"
            | _, Some(ADur n) -> $"default: {formatDuration n}"
            | _, Some(AFloat fl) -> $"default: {formatFloat fl}"
            | _, Some(ASize b) -> $"default: {formatSize b}"
            | _, _ -> "required"

        let right =
            [ need; Argv.docOf def f |> Option.defaultValue "" ]
            |> List.filter (fun s -> s <> "")
            |> String.concat " — "

        // the help column [D:args-help-column]: at least two spaces
        // separate a flag from its text; a flag too long for the column
        // wraps its text onto the next line at the column
        if right = "" then
            [ left ]
        elif left.Length + 2 > 30 then
            [ left; sprintf "%30s%s" "" right ]
        else
            [ sprintf "%-30s%s" left right ])

// the operand's row [D:args-positional], in the flags' column
let private argvOperandLines (def: RecordDef) : string list =
    match Argv.positionalOf def with
    | None -> []
    | Some(f, ty) ->
        let left = "  " + Argv.operandName f

        let need =
            match ty, Argv.defaultOf def f with
            | TNamed("Option", _), _ -> "optional"
            | TSeq _, _ -> "zero or more"
            | _, Some(AStr s) -> $"default: {argvDefaultText s}"
            | _, Some(AInt n) -> $"default: {n}"
            | _, Some(ADur n) -> $"default: {formatDuration n}"
            | _, Some(AFloat fl) -> $"default: {formatFloat fl}"
            | _, Some(ASize b) -> $"default: {formatSize b}"
            | _, _ -> "required"

        let right =
            [ need; Argv.docOf def f |> Option.defaultValue "" ]
            |> List.filter (fun s -> s <> "")
            |> String.concat " — "

        if left.Length + 2 > 30 then
            [ left; sprintf "%30s%s" "" right ]
        else
            [ sprintf "%-30s%s" left right ]

// how the usage line writes the operand: `<dir>`, `[<dir>]`, `[<dir>...]`
let private argvOperandSlot (def: RecordDef) : string =
    match Argv.positionalOf def with
    | None -> ""
    | Some(f, TSeq _) -> $" [{Argv.operandName f}...]"
    | Some(f, TNamed("Option", _)) -> $" [{Argv.operandName f}]"
    | Some(f, _) when (Argv.defaultOf def f).IsSome -> $" [{Argv.operandName f}]"
    | Some(f, _) -> " " + Argv.operandName f

let private argvHasFlags (def: RecordDef) : bool = not (Argv.flagFields def).IsEmpty

// a case's sections: its operand, then its flags
let private argvCaseSections (name: string) (shorts: Map<string, string>) (rdef: RecordDef) : string list =
    (match argvOperandLines rdef with
     | [] -> []
     | rows -> $"{name} argument:" :: rows)
    @ (if argvHasFlags rdef then
           $"{name} flags:" :: argvUsageLinesWith shorts rdef
       else
           [])

let private argvUsageLines (def: RecordDef) : string list =
    argvOperandLines def @ argvUsageLinesWith (fst (Argv.shortTables def)) def

// the per-case flag scope [D:shared-flags]: shared and payload fields
// together — short derivation runs over the union of both, so a
// cross-tier contest (-q for --quiet and --query) derives for neither
// in that scope
let private scopeDef (sharedDef: RecordDef) (payloadDef: RecordDef option) : RecordDef =
    match payloadDef with
    | Some pd -> {
        sharedDef with
            Fields = sharedDef.Fields @ pd.Fields
            Attrs = pd.Attrs |> Map.fold (fun m k v -> Map.add k v m) sharedDef.Attrs
            // the two-tier help draws --help text from both tiers [D:doc-help]
            Docs = pd.Docs |> Map.fold (fun m k v -> Map.add k v m) sharedDef.Docs
      }
    | None -> sharedDef

// a token with no leading dash is a value, never a flag or a command
let private argvIsValue (t: string) : bool = not (t.StartsWith "-")

// a Secret anywhere in the record a boundary fills [D:boundary-secret-wide]
let private fieldsHoldSecret (def: RecordDef) : bool =
    def.Fields
    |> List.exists (fun (_, ty) ->
        match ty with
        | TSecret
        | TNamed("Option", [ TSecret ])
        | TSeq TSecret -> true
        | _ -> false)

// is the Args.load under way filling a type that holds a Secret
// [D:boundary-secret-wide]: an argument given in the wrong place may be
// the secret, so no value-shaped token of that command line is shown.
// Set for the one parse, on the thread that runs it
let private argvSecret = new System.Threading.ThreadLocal<bool>()

// a value-shaped token, as a message names it
let private argvValueShown (raw: string) : string =
    if argvSecret.Value then
        secretExcerpt
    else
        $"'{quoteData raw}'"

// one rule for every unknown flag-shaped spelling (`--x`, `--x=v`, `-x`,
// `-xv`, `-long`, `-42`): the value-shaped token after it is taken off
// the line and reported, never echoed [D:args-unknown-flag-no-echo] —
// any of them may be a misspelled Secret. `--` is no flag.
let private argvIsFlagShaped (t: string) : bool = t.StartsWith "-" && t <> "--"

// a known flag's name with more glued on (`--token<value>`, the space or
// the `=` left out): what follows the name may be the value
let private argvGluedOn (known: string list) (word: string) : string option =
    known
    |> List.filter (fun k -> word.StartsWith k && word.Length > k.Length)
    |> List.sortByDescending String.length
    |> List.tryHead

// how an unknown `--word` is named under a type that holds a Secret
// [D:boundary-secret-wide]: within two edits of a flag's name it is a
// slip of the hand and shown; past that only the flag's name it starts
// with is — the rest may be the value
let private argvLongShown (known: string list) (word: string) : string =
    if not argvSecret.Value || didYouMean word known <> "" then
        word
    else
        match argvGluedOn known word with
        | Some k -> k + "…"
        | None -> "--…"

// how a follow-on message names an unknown flag: never its attached text
let private argvFlagShown (known: string list) (t: string) : string =
    if t.StartsWith "--" then
        match t.IndexOf '=' with
        | i when i > 2 ->
            let shown = argvLongShown known (t.Substring(0, i))
            if shown.EndsWith "…" then shown else shown + "=…"
        | _ -> argvLongShown known t
    elif t.Length > 2 then
        t.Substring(0, 2) + "…"
    else
        t

let private argvAfterUnknown (known: string list) (t: string) : string =
    $"unexpected argument after '{quoteData (argvFlagShown known t)}'"

// pass 1 of the shared-flags scan: shared flags float, and the first
// non-flag token anchors as the case selector. An unknown flag takes
// the value after it off the line [D:args-unknown-flag-no-echo] (it may
// be a misspelled Secret, so the value never surfaces as the command);
// the command slot's own flag takes none — the token after `--mode` IS
// the command, and the message teaches the bare spelling. Nor does an
// unknown flag take a command word (`--verbos deploy`): a known command
// is never a withheld value, so it anchors [D:args-unknown-flag-command]
let private argvFindCase
    (sharedDef: RecordDef)
    (unionField: string)
    (caseWords: string list)
    (argv: string list)
    : (int * string) option =
    let slot = "--" + Argv.kebabFlag unionField

    let sharedLong =
        sharedDef.Fields
        |> List.map (fun (f, ty) -> "--" + Argv.kebabFlag f, ty)
        |> Map.ofList

    let _, sharedShorts = Argv.shortTables sharedDef

    let flagTy (t: string) =
        if t.StartsWith "--" then
            Map.tryFind t sharedLong
        elif t.StartsWith "-" && t.Length = 2 then
            match Map.tryFind (t.Substring 1) sharedShorts with
            | Some(ShortOf flag) -> Map.tryFind flag sharedLong
            | _ -> None
        else
            None

    let rec go i (ts: string list) =
        match ts with
        | [] -> None
        | t :: rest ->
            match flagTy t with
            | Some ty when ty <> TBool ->
                (match rest with
                 | _ :: r -> go (i + 2) r
                 | [] -> None)
            | Some _ -> go (i + 1) rest
            | None when t = slot || t.StartsWith(slot + "=") -> go (i + 1) rest
            | None when t.StartsWith "-" ->
                (match rest with
                 | v :: r when argvIsFlagShaped t && argvIsValue v && not (List.contains v caseWords) -> go (i + 2) r
                 | _ -> go (i + 1) rest)
            | None -> Some(i, t)

    go 0 argv

// usage names the invoked script [D:argv-help-slots]: `usage: deploy.weir
// [flags]`, the convention every --help follows. The name is the entry
// script's basename (script-only); the REPL/-e leave it empty and usage
// falls back to the bare form.
let private usageProg () : string =
    match Session.EntryPath with
    | "" -> ""
    // a file's name is data like any other [D:diagnostic-data-bounded]
    | p -> quoteData (System.IO.Path.GetFileName p) + " "

// a type's own doc, the program (or subcommand) description
// [D:help-case-docs]: its first paragraph, kept in Docs under ""
let private typeDesc (docs: Map<string, string>) : string option = Map.tryFind "" docs

// a case's description: its own doc's first line, else its payload
// record's doc (the case doc wins)
let private caseDesc (udef: UnionDef) (payloads: Map<string, RecordDef>) (c: string) : string option =
    Map.tryFind c udef.Docs
    |> Option.orElseWith (fun () -> Map.tryFind c payloads |> Option.bind (fun rd -> typeDesc rd.Docs))

// the commands list [D:help-case-docs]: each case's description (first
// line) beside its token, aligned; a case with none shows the bare token
let private argvCaseLines (udef: UnionDef) (payloads: Map<string, RecordDef>) : string list =
    let names = udef.Cases |> List.map (fun (c, _) -> c, c.ToLowerInvariant())
    let width = (names |> List.map (snd >> String.length) |> List.max) + 3

    names
    |> List.map (fun (c, name) ->
        match caseDesc udef payloads c with
        | Some d -> "  " + name.PadRight width + (d.Split '\n').[0]
        | None -> "  " + name)

// the description block under the usage line, set off by blank lines;
// an empty section is never printed [D:help-case-docs]
let private descBlock (desc: string option) (rest: string list) : string list =
    match desc with
    | Some d -> "" :: List.ofArray (d.Split '\n') @ (if rest.IsEmpty then [] else "" :: rest)
    | None -> rest

// a usage slot appears only when something fills it [D:help-case-docs]
let private flagsSlot (any: bool) = if any then " [flags]" else ""

let argvUsage (target: ArgsTarget) (argv: string list) : string =
    match target with
    | ArgsRecord def ->
        let head =
            [
                $"usage: {usageProg ()}".TrimEnd()
                (if argvHasFlags def then "[flags]" else "")
                (argvOperandSlot def).TrimStart()
            ]
            |> List.filter (fun part -> part <> "")
            |> String.concat " "

        String.concat "\n" (head :: descBlock (typeDesc def.Docs) (argvUsageLines def))
    | ArgsUnion(udef, payloads) ->
        let payloadOf c =
            match Map.tryFind c payloads with
            | Some rdef when not rdef.Fields.IsEmpty -> Some rdef
            | _ -> None

        let blocks =
            udef.Cases
            |> List.collect (fun (c, _) ->
                match payloadOf c with
                | Some rdef -> argvCaseSections (c.ToLowerInvariant()) (fst (Argv.shortTables rdef)) rdef
                | None -> [])

        // case-scoped help when the case token leads [D:shared-flags],
        // as the shared-flags twin scopes it — no global flags precede it
        let scoped =
            argv
            |> List.tryFind (fun t -> t <> "--help" && t <> "-h")
            |> Option.bind (fun tok -> udef.Cases |> List.tryFind (fun (c, _) -> c.ToLowerInvariant() = tok))

        match scoped with
        | Some(c, _) ->
            let name = c.ToLowerInvariant()
            let desc = caseDesc udef payloads c

            match payloadOf c with
            | Some rdef ->
                String.concat
                    "\n"
                    ($"usage: {usageProg ()}{name}{flagsSlot (argvHasFlags rdef)}{argvOperandSlot rdef}"
                     :: descBlock desc (argvCaseSections name (fst (Argv.shortTables rdef)) rdef))
            | None -> String.concat "\n" ($"usage: {usageProg ()}{name}" :: descBlock desc [])
        | None ->
            let anyFlags =
                udef.Cases
                |> List.exists (fun (c, _) -> payloadOf c |> Option.exists argvHasFlags)

            String.concat
                "\n"
                ($"usage: {usageProg ()}<command>{flagsSlot anyFlags}"
                 :: descBlock (typeDesc udef.Docs) ("commands:" :: argvCaseLines udef payloads @ blocks))
    | ArgsShared(outer, uf, udef, payloads) ->
        let sharedDef = Argv.sharedOf outer uf
        let hasGlobals = not sharedDef.Fields.IsEmpty

        let payloadOf c (p: Ty option) =
            if p.IsSome then Map.tryFind c payloads else None

        let scopeShortsFor c p =
            fst (Argv.shortTables (scopeDef sharedDef (payloadOf c p)))

        let hasCaseFlags c p =
            payloadOf c p |> Option.exists argvHasFlags

        let caseBlock c p =
            match payloadOf c p with
            | Some rdef when not rdef.Fields.IsEmpty ->
                argvCaseSections (c.ToLowerInvariant()) (scopeShortsFor c p) rdef
            | _ -> []

        // case-scoped help when a case token rides along [D:shared-flags]
        let scoped =
            argvFindCase
                sharedDef
                uf
                (udef.Cases |> List.map (fun (c, _) -> c.ToLowerInvariant()))
                (argv |> List.filter (fun t -> t <> "--help" && t <> "-h"))
            |> Option.bind (fun (_, tok) -> udef.Cases |> List.tryFind (fun (c, _) -> c.ToLowerInvariant() = tok))

        match scoped with
        | Some(c, p) ->
            let globals =
                if hasGlobals then
                    "global options:" :: argvUsageLinesWith (scopeShortsFor c p) sharedDef
                else
                    []

            String.concat
                "\n"
                ($"usage: {usageProg ()}{c.ToLowerInvariant()}{flagsSlot (hasGlobals || hasCaseFlags c p)}{payloadOf c p
                                                                                                           |> Option.map argvOperandSlot
                                                                                                           |> Option.defaultValue System.String.Empty}"
                 :: descBlock (caseDesc udef payloads c) (globals @ caseBlock c p))
        | None ->
            // the global section shows a derived short only when it holds
            // in every case scope (explicit shorts always hold)
            let sharedOwn, _ = Argv.shortTables sharedDef

            let stable =
                sharedOwn
                |> Map.filter (fun flag letter ->
                    udef.Cases
                    |> List.forall (fun (c, p) ->
                        let _, scopeIdx = Argv.shortTables (scopeDef sharedDef (payloadOf c p))

                        match Map.tryFind letter scopeIdx with
                        | Some(ShortOf f) -> f = flag
                        | _ -> false))

            let blocks = udef.Cases |> List.collect (fun (c, p) -> caseBlock c p)
            let anyCaseFlags = udef.Cases |> List.exists (fun (c, p) -> hasCaseFlags c p)

            let globals =
                if hasGlobals then
                    "global options:" :: argvUsageLinesWith stable sharedDef
                else
                    []

            String.concat
                "\n"
                ($"""usage: {usageProg ()}{(if hasGlobals then "[global flags] " else "")}<command>{flagsSlot anyCaseFlags}"""
                 :: descBlock (typeDesc outer.Docs) (globals @ [ "commands:" ] @ argvCaseLines udef payloads @ blocks))

// an Args.load parse failure is the script USER's usage error
// [D:args-usage-error]: no weir location, exit 2. A plain exception
// otherwise, so `try` still captures it with its text.
type ArgsUsageError(message: string) =
    inherit System.Exception(message)

// the collected problems [D:argv-rules], plus what the error shows from
// the help: the flags a problem names (their help lines) and whether the
// command list helps
type private ArgvProblems() =
    // (message, the commands list follows it)
    let msgs = ResizeArray<string * bool>()
    let flags = ResizeArray<string>()
    member _.Add(m: string) = msgs.Add(m, false)
    member _.AddCommands(m: string) = msgs.Add(m, true)

    member _.AddFor(field: string, m: string) =
        msgs.Add(m, false)

        if not (flags.Contains field) then
            flags.Add field

    member _.Names(field: string) = flags.Contains field
    member _.Count = msgs.Count
    member _.Msgs = List.ofSeq msgs
    member _.Flags = List.ofSeq flags

// the program name as `--help` shows it [D:argv-help-slots]
let private usageName () : string =
    match usageProg () with
    | "" -> "weir"
    | p -> p.TrimEnd()

/// a script's path as one word of a command line [D:usage-as-invoked]:
/// bare when plain, double-quoted otherwise. On Windows a backslash is the
/// path's separator and no shell's escape, so it is plain and stays single
let usageWord (windows: bool) (given: string) : string =
    if
        given
        |> Seq.forall (fun c ->
            System.Char.IsLetterOrDigit c
            || "_./-+@%:=,~".Contains c
            || (windows && c = '\\'))
    then
        given
    elif windows then
        "\"" + given + "\""
    else
        "\""
        + given.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`")
        + "\""

// The command that reaches this script's help, as the script was invoked
// [D:usage-as-invoked]: the path as it was given — alone when the file
// runs by its own `#!` line, behind `weir` otherwise — so the usage
// error's last line pastes. A path the working directory no longer
// resolves, and a run with no script, name the program as `--help` does
let private usageInvocation () : string =
    let given = Session.EntryArg

    let stillThere =
        given <> ""
        && (try
                System.IO.Path.GetFullPath given = Session.EntryPath
            with _ ->
                false)

    if not stillThere then
        usageName ()
    else
        let word = usageWord (System.OperatingSystem.IsWindows()) given

        let runsItself =
            not (System.OperatingSystem.IsWindows())
            && (try
                    let exec =
                        System.IO.UnixFileMode.UserExecute
                        ||| System.IO.UnixFileMode.GroupExecute
                        ||| System.IO.UnixFileMode.OtherExecute

                    (System.IO.File.GetUnixFileMode Session.EntryPath &&& exec) <> enum 0
                    && (use f = System.IO.File.OpenRead Session.EntryPath
                        f.ReadByte() = int '#' && f.ReadByte() = int '!')
                with _ ->
                    false)

        if not runsItself then "weir " + word
        elif given.Contains '/' then word
        else "./" + word

// one line per problem, each led by the program name; a command problem
// carries the commands list, the flag lines of the flags the problems
// name follow (declaration order), then the way to the full help
let private argvUsageFail
    (problems: ArgvProblems)
    (caseLines: string list)
    (flagLines: string list -> string list)
    (helpScope: string)
    : 'a =
    let prog = usageName ()

    let lines =
        problems.Msgs
        |> List.collect (fun (m, withCommands) ->
            if withCommands then
                $"{prog}: {m}" :: caseLines
            else
                [ $"{prog}: {m}" ])

    raise (
        ArgsUsageError(
            String.concat
                "\n"
                (lines
                 @ flagLines problems.Flags
                 @ [ $"run '{usageInvocation ()} {helpScope}--help' for usage" ])
        )
    )

// the help lines of the named fields, in declaration order, with the
// scope's shorts
let private argvFlagLinesOf (shorts: Map<string, string>) (def: RecordDef) (fields: string list) : string list =
    let named = {
        def with
            Fields = def.Fields |> List.filter (fun (f, _) -> List.contains f fields)
    }

    argvOperandLines named @ argvUsageLinesWith shorts named

// the three argv-boundary rules — one implementation each, shared by
// the record and shared-flags twins [D:argv-rules]. The accumulators
// arrive as parameters, never closure captures: problem order stays
// each caller's own (scan order, then declaration-order fills —
// pinned exactly in e2e).

// the resting-point fill [D:default-attr]: run-time Value construction
// lives here in Eval; the Default policy it consumes (Argv.defaultOf)
// is check-time schema, shared in Argv.fs beside the Args/Env flip —
// the check/run split is unchanged by the unification
let private argvFill
    (problems: ArgvProblems)
    (def: RecordDef)
    (values: System.Collections.Generic.Dictionary<string, Value>)
    : (string * Value) list =
    def.Fields
    |> List.map (fun (f, ty) ->
        match values.TryGetValue f with
        | true, v -> f, v
        | false, _ ->
            match Argv.defaultOf def f with
            | Some(AStr s) -> f, VStr s
            | Some(AInt n) -> f, VInt n
            | Some(AFloat fl) -> f, VFloat fl
            | Some(ABool b) -> f, VBool b
            | Some(ADur n) -> f, VDur n
            | Some(ASize b) -> f, VSize b
            | None ->
                match ty with
                | TBool -> f, VBool false
                | TNamed("Option", _) -> f, VUnion("None", None)
                | TSeq _ -> f, VSeq []
                // a flag whose value was refused is already named — one
                // problem per flag [D:args-usage-error]
                | _ when problems.Names f -> f, VUnit
                | _ when Argv.positionalOf def |> Option.exists (fun (p, _) -> p = f) ->
                    problems.AddFor(f, $"missing argument {Argv.operandName f}")
                    f, VUnit
                | _ ->
                    problems.AddFor(f, $"missing required flag '--{Argv.kebabFlag f}'")
                    f, VUnit)

// repeats of one spelling stay the given-twice error; opposite
// polarities name both spellings
let private argvDup
    (problems: ArgvProblems)
    (seen: System.Collections.Generic.HashSet<string>)
    (polarity: System.Collections.Generic.Dictionary<string, bool>)
    (f: string)
    (neg: bool)
    (flagTok: string)
    =
    if not (seen.Add f) then
        let prior =
            (match polarity.TryGetValue f with
             | true, p -> p
             | _ -> false)

        if prior <> neg then
            problems.Add $"'--{Argv.kebabFlag f}' and '--no-{Argv.kebabFlag f}' are both given"
        else
            problems.Add $"'{quoteData flagTok}' is given twice"

    polarity[f] <- neg

// one scalar parse for both argv and env boundaries [D:boundary-bad-value]:
// every refusal reads `not a <type>: '<value>'` (a tail may teach), so
// one Args/Env error never mixes phrasings. A Secret never fails, so its
// value never reaches a message.
// a union case by name, for both boundaries [D:env-enums]
// [D:args-enum-flags]: matching is case-insensitive against the declared
// names, and a miss lists them
let private enumScalar (un: string) (cases: string list) (raw: string) : Result<Value, string> =
    match
        cases
        |> List.tryFind (fun c -> System.String.Equals(c, raw, System.StringComparison.OrdinalIgnoreCase))
    with
    | Some c -> Ok(VUnion(c, None))
    | None ->
        // the hint compares as the matcher does, and names the declared spelling
        let hint =
            cases
            |> List.tryPick (fun c ->
                if didYouMean (raw.ToLowerInvariant()) [ c.ToLowerInvariant() ] <> "" then
                    Some $". Did you mean '{c}'?"
                else
                    None)
            |> Option.defaultValue ""

        let listed = String.concat ", " cases
        Error $"not a {un}: '{excerpt raw}' — expected one of: {listed}{hint}"

let private boundaryScalar (ty: Ty) (raw: string) : Result<Value, string> =
    let inner =
        match ty with
        | TNamed("Option", [ t ]) -> t
        | t -> t

    let wrapped =
        match inner with
        | TInt ->
            match System.Int64.TryParse raw with
            | true, n -> Ok(VInt n)
            | _ -> Error $"not an int: '{excerpt raw}'"
        | TBool ->
            match raw with
            | "true" -> Ok(VBool true)
            | "false" -> Ok(VBool false)
            | _ -> Error $"not a bool: '{excerpt raw}' — exactly true or false"
        | TDur -> parseDurationMs raw |> Result.map VDur
        | TInstant ->
            parseInstantMs raw
            |> Result.map VInstant
            |> Result.mapError (fun _ ->
                $"not an ISO 8601 instant: '{excerpt (raw.Trim())}' — e.g. 2026-08-14T12:34:56Z; offsets allowed, a bare date reads as midnight UTC")
        | TSize -> parseSize raw |> Result.map VSize
        | TFloat ->
            // every infinity spelling is a non-finite float, as nan is
            match parseFloat raw, raw.Trim().TrimStart('+', '-').ToLowerInvariant() with
            | Ok fl, _ -> Ok(VFloat fl)
            | Error _, ("inf" | "infinity" | "nan") -> Error $"not a finite float: '{excerpt raw}'"
            | Error e, _ -> Error e
        // the boundary wraps [D:secret]: a Secret field's token is secret
        // from the moment it enters, so it is VSecret, never a bare VStr
        | TSecret -> Ok(VSecret raw)
        // an enum flag [D:args-enum-flags]: a case's name, in any letter case
        | TNamed(un, []) when argvEnums.ContainsKey un -> enumScalar un argvEnums[un] raw
        | _ -> Ok(VStr raw)

    wrapped |> Result.map (wrapOpt ty)

// the conversion at a boundary whose type holds a Secret
// [D:boundary-secret-wide]: the failure names the type the value did
// not read as, and never the value
let private boundaryScalarIn (secret: bool) (ty: Ty) (raw: string) : Result<Value, string> =
    boundaryScalar ty raw
    |> Result.mapError (fun e ->
        if secret then
            // the refusal keeps its head (`not a <type>`); the value, and a
            // tail that may quote part of it, give way to the note
            match e.IndexOf ": '" with
            | -1 ->
                let inner =
                    match ty with
                    | TNamed("Option", [ t ]) -> t
                    | t -> t

                $"the value does not read as {formatTy inner}, {secretExcerpt}"
            | i -> $"{e.Substring(0, i)}: {secretExcerpt}"
        else
            e)

regexGroupReader.Value <-
    fun r raw ->
        let scalar =
            match r.Enum with
            | Some(un, cases) -> enumScalar un cases raw
            | None -> boundaryScalar r.Scalar raw

        match scalar, r.Validated with
        | Ok payload, Some(_, id) ->
            try
                Ok(validators[id] payload)
            with
            | ExitRequest _ -> reraise ()
            | :? System.OperationCanceledException -> reraise ()
            | ex when isInternal ex -> reraise ()
            | ex -> Error ex.Message
        | res, _ -> res

let private argvParseValue
    (problems: ArgvProblems)
    (values: System.Collections.Generic.Dictionary<string, Value>)
    (f: string)
    (ty: Ty)
    (flagTok: string)
    (raw: string)
    =
    match boundaryScalarIn argvSecret.Value ty raw with
    | Ok v -> values[f] <- v
    | Error e -> problems.AddFor(f, $"{flagTok}: {e}")

// an unknown long flag's message. A known flag's `--name=value` never
// reaches it [D:args-attached], but a presence flag given a value other
// than true or false does.
// A value is echoed only for a known non-Secret flag [D:args-secret-echo]:
// a Secret field's shows as ***, an unknown flag's not at all (it may be
// a misspelled Secret).
let private unknownFlagMessage (t: string) (known: string list) (tyOf: string -> Ty option) : string =
    let secretFlag (k: string) =
        match tyOf k with
        | Some TSecret
        | Some(TNamed("Option", [ TSecret ])) -> true
        | _ -> false

    // a word within two edits of a flag's name is a slip, shown with the
    // name it meant; a longer tail on a flag's name may be its value, a
    // Secret's among them [D:args-secret-echo] [D:boundary-secret-wide]
    let unknownWord (word: string) (tail: string) =
        match didYouMean word known, argvGluedOn known word with
        | hint, _ when hint <> "" -> $"unknown flag '{quoteData word}{tail}'{hint}"
        | _, Some k when secretFlag k ->
            $"unknown flag '{quoteData k}***' — a flag's value is the next argument: write '{quoteData k} <value>'"
        | _, Some k when argvSecret.Value -> $"unknown flag '{quoteData k}…'. Did you mean '{quoteData k}'?"
        | _, None when argvSecret.Value -> "unknown flag '--…'"
        | _ -> $"unknown flag '{quoteData word}{tail}'"

    match t.IndexOf '=' with
    // the end-of-options marker is no misspelled flag [D:args-unknown-flag-no-echo]
    | _ when t = "--" ->
        "unexpected '--' — weir's argv takes no end-of-options marker: every argument is a flag or its value"
    | i when i > 2 && List.contains (t.Substring(0, i)) known ->
        let name, value = t.Substring(0, i), t.Substring(i + 1)

        match tyOf name with
        | Some TBool when argvSecret.Value ->
            $"unknown flag '{quoteData name}=…' — '{name}' is a presence flag and takes no value"
        | Some TBool -> $"unknown flag '{quoteData t}' — '{name}' is a presence flag and takes no value"
        | Some TSecret
        | Some(TNamed("Option", [ TSecret ])) ->
            $"unknown flag '{quoteData name}=***' — a flag's value is the next argument: write '{quoteData name} <value>'"
        | _ when argvSecret.Value ->
            $"unknown flag '{quoteData name}=…' — a flag's value is the next argument: write '{quoteData name} <value>'"
        | _ -> $"unknown flag '{quoteData t}' — a flag's value is the next argument: write '{name} {quoteData value}'"
    | i when i > 2 -> unknownWord (t.Substring(0, i)) "=…"
    | _ -> unknownWord t ""

// a single-dash token with something attached (`-t=x`, `-tx`): the
// short flag's value is the next argument. Echoed only when every
// reading of the letter is a known non-Secret flag [D:args-secret-echo];
// a number (`-42`) is a stray argument, shown as is.
let private attachedShortMessage (t: string) (shorts: Map<string, ShortOwner>) (tyOf: string -> Ty option) : string =
    let isSecret ty =
        match ty with
        | Some TSecret
        | Some(TNamed("Option", [ TSecret ])) -> true
        | _ -> false

    let short = t.Substring(0, 2)
    let value = t.Substring 2
    let value = if value.StartsWith "=" then value.Substring 1 else value

    match Map.tryFind (t.Substring(1, 1)) shorts with
    | _ when
        System.Double.TryParse(
            t,
            System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture
        )
        |> fst
        ->
        $"unexpected argument {argvValueShown t}"
    | Some(ShortOf flag) when isSecret (tyOf flag) ->
        $"unknown flag '{quoteData short}***' — a flag's value is the next argument: write '{quoteData short} <value>'"
    // a bundle that did not hold [D:args-attached]: the letter that broke it
    | Some(ShortOf flag) when tyOf flag = Some TBool ->
        let letters = t.Substring 1 |> Seq.map string |> List.ofSeq

        let broke =
            letters
            |> List.indexed
            |> List.tryPick (fun (i, l) ->
                match Map.tryFind l shorts with
                | None -> Some $"no flag is '-{quoteData l}'"
                | Some(AmbiguousShort candidates) -> Some $"""'-{l}' is ambiguous: {String.concat ", " candidates}"""
                | Some(ShortOf f) when tyOf f <> Some TBool && i < letters.Length - 1 ->
                    Some $"'-{l}' ({f}) takes a value, so it goes last"
                | Some(ShortOf _) -> None)
            |> Option.defaultValue $"'{quoteData short}' ({flag}) is a presence flag and takes no value"

        // what follows a Secret's letter may be its value
        let secretIn =
            letters
            |> List.exists (fun l ->
                match Map.tryFind l shorts with
                | Some(ShortOf f) -> isSecret (tyOf f)
                | _ -> false)

        let shown =
            if secretIn || argvSecret.Value then
                quoteData short + "…"
            else
                quoteData t

        $"unknown flag '{shown}' — {broke}"
    // every letter a flag: a bundle with its value flag first [D:args-attached]
    // — unless the type holds a Secret, whose value may be spelled in
    // letters that are flags too [D:boundary-secret-wide]
    | Some(ShortOf flag) when
        not argvSecret.Value
        && not (t.Contains '=')
        && t.Substring 2
           |> Seq.forall (fun c ->
               match Map.tryFind (string c) shorts with
               | Some(ShortOf _) -> true
               | _ -> false)
        ->
        $"unknown flag '{quoteData t}' — '{quoteData short}' ({flag}) takes a value, so it goes last"
    | Some(ShortOf _) when argvSecret.Value ->
        $"unknown flag '{quoteData short}…' — a flag's value is the next argument: write '{quoteData short} <value>'"
    | Some(ShortOf _) ->
        $"unknown flag '{quoteData t}' — a flag's value is the next argument: write '{quoteData short} {quoteData value}'"
    | Some(AmbiguousShort _)
    | None -> $"unexpected argument '{quoteData short}…'"

// minted --no-X twins ride the index as negative entries
// [D:default-attr]; they join did-you-mean via the same list
let private argvLongFlags (def: RecordDef) : (string * (string * Ty * bool)) list =
    (Argv.flagFields def
     |> List.map (fun (f, ty) -> "--" + Argv.kebabFlag f, (f, ty, false)))
    @ (Argv.mintedFlags def |> List.map (fun (f, m) -> "--" + m, (f, TBool, true)))

// the two attached spellings [D:args-attached]: `--name=value` is
// `--name value`, and a bundle of short presence flags (`-vq`, the last
// of which may take the next argument) is its letters one by one. Only
// a spelling that is known whole is rewritten; anything else stays as it
// was written, for the unknown-flag messages. A flag's value and what
// follows `--` are never read as flags.
let private argvExpand
    (longs: Map<string, string * Ty * bool>)
    (shorts: Map<string, ShortOwner>)
    (tokens: string list)
    : string list =
    let takesValue (flag: string) =
        match Map.tryFind flag longs with
        | Some(_, ty, _) -> ty <> TBool
        | None -> false

    let shortFlag (letter: char) =
        match Map.tryFind (string letter) shorts with
        | Some(ShortOf flag) when Map.containsKey flag longs -> Some flag
        | _ -> None

    let attached (t: string) : string list option =
        match t.IndexOf '=' with
        | i when t.StartsWith "--" && i > 2 ->
            let name, value = t.Substring(0, i), t.Substring(i + 1)

            match Map.tryFind name longs with
            | Some(_, ty, _) when ty <> TBool -> Some [ name; value ]
            | Some _ when value = "true" -> Some [ name ]
            | Some(f, _, neg) when value = "false" ->
                // the other polarity where the flag has one; a presence
                // flag without one is false by being absent
                longs
                |> Map.tryFindKey (fun _ (f', _, neg') -> f' = f && neg' <> neg)
                |> Option.map List.singleton
                |> Option.orElse (Some [])
            | _ -> None
        | _ when t.StartsWith "-" && not (t.StartsWith "--") && t.Length > 2 ->
            let flags = t.Substring 1 |> Seq.map shortFlag |> List.ofSeq

            if
                flags |> List.forall Option.isSome
                && flags
                   |> List.take (flags.Length - 1)
                   |> List.forall (Option.get >> takesValue >> not)
            then
                Some [ for c in t.Substring 1 -> "-" + string c ]
            else
                None
        | _ -> None

    let valueFollows (t: string) =
        if t.StartsWith "--" then
            takesValue t
        elif t.Length = 2 && t.StartsWith "-" then
            shortFlag t[1] |> Option.exists takesValue
        else
            false

    let rec go (ts: string list) (acc: string list) =
        match ts with
        | [] -> List.rev acc
        | "--" :: _ -> List.rev acc @ ts
        | t :: rest ->
            let out = attached t |> Option.defaultValue [ t ]
            let acc = List.rev out @ acc

            // `--name=value` carried its value; otherwise the next token is one
            match out, rest with
            | [ _; _ ], _ when t.StartsWith "--" -> go rest acc
            | _ :: _, v :: rest' when valueFollows (List.last out) -> go rest' (v :: acc)
            | _ -> go rest acc

    go tokens []

let private argvFields
    (problems: ArgvProblems)
    (def: RecordDef)
    (values: System.Collections.Generic.Dictionary<string, Value>)
    : (string * Value) list =
    argvFill problems def values
    |> validateFlat
        argvSecret.Value
        (fun f m -> problems.AddFor(f, m))
        (fun f ->
            if Argv.positionalOf def |> Option.exists (fun (p, _) -> p = f) then
                Argv.operandName f
            else
                "--" + Argv.kebabFlag f)
        def

// a dash-led number (`-1`, `-0.5`): the operand a reader most likely meant
let private argvIsNumber (t: string) : bool =
    t.StartsWith "-"
    && (System.Double.TryParse(
           t,
           System.Globalization.NumberStyles.Float,
           System.Globalization.CultureInfo.InvariantCulture
        )
        |> fst)

// what a dash-led stray is told when the record takes an operand
let private argvDashHint = " — an argument that starts with '-' goes after '--'"

// the one operand's collector [D:args-positional]: the field's type is
// its arity — a seq takes every operand, anything else exactly one. A
// record without an operand refuses each token as before
type private ArgvOperand
    (problems: ArgvProblems, def: RecordDef, values: System.Collections.Generic.Dictionary<string, Value>) =
    let slot = Argv.positionalOf def
    let many = ResizeArray<Value>()
    let mutable first: string option = None

    let secret =
        match slot with
        | Some(_, (TSecret | TNamed("Option", [ TSecret ]) | TSeq TSecret)) -> true
        | _ -> false

    member _.Declared = slot.IsSome

    member _.Take(raw: string) : unit =
        match slot with
        | None -> problems.Add $"unexpected argument {argvValueShown raw}"
        | Some(f, TSeq elem) ->
            match boundaryScalarIn argvSecret.Value elem raw with
            | Ok v -> many.Add v
            | Error e -> problems.AddFor(f, $"{Argv.operandName f}: {e}")
        | Some(f, ty) ->
            match first with
            // a Secret operand is never echoed [D:args-unknown-flag-no-echo]
            | Some _ when secret || argvSecret.Value ->
                problems.Add $"unexpected argument — {Argv.operandName f} takes one value"
            | Some taken ->
                problems.Add
                    $"unexpected argument '{quoteData raw}' — {Argv.operandName f} is already '{quoteData taken}'"
            | None ->
                first <- Some raw

                match boundaryScalarIn argvSecret.Value ty raw with
                | Ok v -> values[f] <- v
                | Error e -> problems.AddFor(f, $"{Argv.operandName f}: {e}")

    // the token an unknown flag took off the line may have been the
    // operand: it is named once, not also reported missing
    member _.Withheld(msg: string) : unit =
        match slot with
        | Some(f, ty) when first.IsNone && not (problems.Names f) ->
            match ty with
            | TSeq _
            | TNamed("Option", _) -> problems.Add msg
            | _ when (Argv.defaultOf def f).IsSome -> problems.Add msg
            | _ -> problems.AddFor(f, msg)
        | _ -> problems.Add msg

    member _.Finish() : unit =
        match slot with
        | Some(f, TSeq _) -> values[f] <- VSeq(List.ofSeq many)
        | _ -> ()

let private argvUnknownCommand (problems: ArgvProblems) (tok: string) (words: string list) : unit =
    match didYouMean tok words with
    | _ when argvSecret.Value -> problems.AddCommands $"unknown command {secretExcerpt} — one of:"
    | "" -> problems.AddCommands $"unknown command '{quoteData tok}' — one of:"
    | hint -> problems.Add $"unknown command '{quoteData tok}'{hint}"

let private argvParseRecord (helpScope: string) (def: RecordDef) (tokens: string list) : Value =
    let flagged = argvLongFlags def
    let longIndex = Map.ofList flagged
    let shortOf, shortIndex = Argv.shortTables def
    let tokens = argvExpand longIndex shortIndex tokens
    let problems = ArgvProblems()
    let values = System.Collections.Generic.Dictionary<string, Value>()
    let seen = System.Collections.Generic.HashSet<string>()
    let polarity = System.Collections.Generic.Dictionary<string, bool>()

    // repeats of one spelling stay the given-twice error; opposite
    // polarities name both spellings
    let dup = argvDup problems seen polarity

    let parseValue = argvParseValue problems values

    let tyOf n =
        Map.tryFind n longIndex |> Option.map (fun (_, ty, _) -> ty)

    let operand = ArgvOperand(problems, def, values)
    let dashHint = if operand.Declared then argvDashHint else ""

    let rec go tokens =
        match tokens with
        | [] -> ()
        // the one terminator [D:args-positional]: all after it is operand text
        | "--" :: rest when operand.Declared -> rest |> List.iter operand.Take
        | "-" :: rest when operand.Declared ->
            operand.Withheld $"unexpected argument '-'{dashHint}"
            go rest
        | (t: string) :: rest when t.StartsWith "--" ->
            match Map.tryFind t longIndex with
            | Some(f, ty, neg) -> consume f ty neg t rest
            | None ->
                problems.Add(unknownFlagMessage t (flagged |> List.map fst) tyOf)
                unknownValue t rest
        | t :: rest when t.StartsWith "-" && t.Length = 2 ->
            match Map.tryFind (t.Substring 1) shortIndex with
            | Some(ShortOf flag) ->
                let f, ty, neg = Map.find flag longIndex
                consume f ty neg t rest
            | Some(AmbiguousShort candidates) ->
                problems.Add $"""'{quoteData t}' is ambiguous: {String.concat ", " candidates}"""
                unknownValue t rest
            | None when operand.Declared && argvIsNumber t ->
                operand.Withheld $"unexpected argument {argvValueShown t}{dashHint}"
                go rest
            | None ->
                problems.Add $"unknown flag '{quoteData t}'{dashHint}"
                unknownValue t rest
        | t :: rest when operand.Declared && argvIsNumber t ->
            operand.Withheld $"unexpected argument {argvValueShown t}{dashHint}"
            go rest
        | t :: rest when t.StartsWith "-" && t.Length > 2 ->
            problems.Add(attachedShortMessage t shortIndex tyOf + dashHint)
            unknownValue t rest
        | t :: rest ->
            operand.Take t
            go rest

    // the value after an unknown flag is reported, never echoed — it may
    // be a misspelled Secret's [D:args-unknown-flag-no-echo]
    and unknownValue t rest =
        match rest with
        | v :: rest' when argvIsFlagShaped t && argvIsValue v ->
            operand.Withheld(argvAfterUnknown (flagged |> List.map fst) t)
            go rest'
        | _ -> go rest

    and consume f ty neg flagTok rest =
        dup f neg flagTok

        match ty with
        | TBool ->
            values[f] <- VBool(not neg)
            go rest
        | _ ->
            match rest with
            | raw :: rest' ->
                parseValue f ty flagTok raw
                go rest'
            | [] -> problems.AddFor(f, $"flag '{flagTok}' needs a value")

    go tokens
    operand.Finish()

    let fields = argvFields problems def values

    if problems.Count > 0 then
        argvUsageFail problems [] (argvFlagLinesOf shortOf def) helpScope

    VRecord(def.Name, fields)

// the shared-flags load [D:shared-flags]: shared flags float anywhere
// on the line; the first non-flag token anchors the case; payload
// flags bind only after it. Both tiers collect into one boundary
// error.
let private argvLoadShared
    (outer: RecordDef)
    (unionField: string)
    (udef: UnionDef)
    (payloads: Map<string, RecordDef>)
    (argv: string list)
    : Value =
    let sharedDef = Argv.sharedOf outer unionField

    let sharedLong = argvLongFlags sharedDef |> Map.ofList

    let caseTable = udef.Cases |> List.map (fun (c, p) -> c.ToLowerInvariant(), (c, p))
    let findCase = argvFindCase sharedDef unionField (List.map fst caseTable)

    // the shared flags' attached spellings first: they decide where the
    // command is; the selected case's follow below [D:args-attached]
    let argv = argvExpand sharedLong (snd (Argv.shortTables sharedDef)) argv
    let caseAt = findCase argv

    let selected =
        caseAt
        |> Option.bind (fun (_, tok) -> caseTable |> List.tryFind (fun (w, _) -> w = tok))
        |> Option.map snd

    let payloadDef =
        selected
        |> Option.bind (fun (c, p) -> if p.IsSome then Map.tryFind c payloads else None)

    // a command once chosen, the load fills the shared record and that
    // command's own: a Secret in another command's is no reason to
    // withhold [D:boundary-secret-wide]
    if selected.IsSome then
        argvSecret.Value <- fieldsHoldSecret outer || (payloadDef |> Option.exists fieldsHoldSecret)

    let payloadLong =
        payloadDef
        |> Option.map (argvLongFlags >> Map.ofList)
        |> Option.defaultValue Map.empty

    let _, scopeShorts = Argv.shortTables (scopeDef sharedDef payloadDef)

    let argv =
        argvExpand (Map.fold (fun m k v -> Map.add k v m) payloadLong sharedLong) scopeShorts argv

    let caseIdx =
        findCase argv |> Option.map fst |> Option.defaultValue System.Int32.MaxValue

    // tier-aware did-you-mean: before the case token, shared flags and
    // case names; after it, shared plus the selected payload's flags
    let beforeCandidates =
        (sharedLong |> Map.toList |> List.map fst) @ (caseTable |> List.map fst)

    let afterCandidates =
        (sharedLong |> Map.toList |> List.map fst)
        @ (payloadLong |> Map.toList |> List.map fst)

    let problems = ArgvProblems()
    let sharedValues = System.Collections.Generic.Dictionary<string, Value>()
    let payloadValues = System.Collections.Generic.Dictionary<string, Value>()
    let seen = System.Collections.Generic.HashSet<string>()
    let polarity = System.Collections.Generic.Dictionary<string, bool>()

    let dup = argvDup problems seen polarity

    let parseValue = argvParseValue problems

    let tyOf n =
        Map.tryFind n sharedLong
        |> Option.orElse (Map.tryFind n payloadLong)
        |> Option.map (fun (_, ty, _) -> ty)

    // the selected case's operand [D:args-positional]; none before the
    // command, where a bare word is the command
    let operand =
        ArgvOperand(problems, (payloadDef |> Option.defaultValue (Argv.sharedOf sharedDef "")), payloadValues)

    let dashHint = if operand.Declared then argvDashHint else ""

    let rec go i (ts: string list) =
        match ts with
        | [] -> ()
        | _ :: rest when i = caseIdx -> go (i + 1) rest
        | "--" :: rest when i > caseIdx && operand.Declared -> rest |> List.iter operand.Take
        | "-" :: rest when i > caseIdx && operand.Declared ->
            operand.Withheld $"unexpected argument '-'{dashHint}"
            go (i + 1) rest
        | t :: rest ->
            let after = if i > caseIdx then dashHint else ""

            let byLong (flag: string) =
                match Map.tryFind flag sharedLong with
                | Some(f, ty, neg) -> Choice1Of3(sharedValues, f, ty, neg)
                | None ->
                    match Map.tryFind flag payloadLong with
                    | Some(f, ty, neg) when i > caseIdx -> Choice1Of3(payloadValues, f, ty, neg)
                    | _ -> Choice2Of3 true

            let resolved =
                if t.StartsWith "--" then
                    byLong t
                elif t.StartsWith "-" && t.Length = 2 then
                    match Map.tryFind (t.Substring 1) scopeShorts with
                    | Some(ShortOf flag) -> byLong flag
                    | Some(AmbiguousShort candidates) ->
                        problems.Add $"""'{quoteData t}' is ambiguous: {String.concat ", " candidates}"""
                        Choice2Of3 false
                    | None -> Choice2Of3 true
                elif t.StartsWith "-" && t.Length > 2 then
                    problems.Add(attachedShortMessage t scopeShorts tyOf + after)
                    Choice2Of3 false
                elif i > caseIdx then
                    operand.Take t
                    Choice3Of3()
                else
                    problems.Add $"unexpected argument {argvValueShown t}"
                    Choice3Of3()

            match resolved with
            | Choice1Of3(values, f, ty, neg) ->
                dup f neg t

                (match ty with
                 | TBool ->
                     values[f] <- VBool(not neg)
                     go (i + 1) rest
                 | _ ->
                     match rest with
                     | raw :: rest' ->
                         parseValue values f ty t raw
                         go (i + 2) rest'
                     | [] -> problems.AddFor(f, $"flag '{t}' needs a value"))
            | Choice2Of3 report ->
                let cands = if i < caseIdx then beforeCandidates else afterCandidates

                // the command slot derives no flag [D:shared-flags]: a
                // `--mode pub` reader meant the bare command
                let slot = "--" + Argv.kebabFlag unionField

                if t = slot || t.StartsWith(slot + "=") then
                    let example =
                        match selected with
                        | Some(c, _) -> c.ToLowerInvariant()
                        | None -> "<command>"

                    // an attached value is not echoed [D:args-secret-echo]
                    let shown = if t = slot then t else slot + "=…"

                    problems.Add
                        $"unknown flag '{shown}' — the command is written bare, without a flag: '{usageName ()} {example}'"

                    go (i + 1) rest
                else
                    if report then
                        problems.Add(unknownFlagMessage t cands tyOf + (if t.StartsWith "--" then "" else after))

                    // the value after an unknown flag is reported, never
                    // echoed [D:args-unknown-flag-no-echo]
                    match rest with
                    | v :: rest' when i + 1 <> caseIdx && argvIsFlagShaped t && argvIsValue v ->
                        if i > caseIdx then
                            operand.Withheld(argvAfterUnknown cands t)
                        else
                            problems.Add(argvAfterUnknown cands t)

                        go (i + 2) rest'
                    | _ -> go (i + 1) rest
            | Choice3Of3() -> go (i + 1) rest

    go 0 argv
    operand.Finish()

    (match caseAt, selected with
     | None, _ -> problems.AddCommands "missing command — one of:"
     | Some(_, tok), None -> argvUnknownCommand problems tok (caseTable |> List.map fst)
     | Some _, Some _ -> ())

    let collectFields = argvFields problems

    let sharedFields = collectFields sharedDef sharedValues

    let payloadValue =
        match selected with
        | Some(c, Some _) ->
            let pd = Map.find c payloads
            Some(c, Some(VRecord(pd.Name, collectFields pd payloadValues)))
        | Some(c, None) -> Some(c, None)
        | None -> None

    if problems.Count > 0 then
        let scope = scopeDef sharedDef payloadDef
        let shorts = fst (Argv.shortTables scope)

        let helpScope =
            match selected with
            | Some(c, _) -> c.ToLowerInvariant() + " "
            | None -> ""

        argvUsageFail problems (argvCaseLines udef payloads) (argvFlagLinesOf shorts scope) helpScope

    let case, payload =
        match payloadValue with
        | Some(c, p) -> c, p
        | None -> unreachable "Args.load: no case after validation"

    VRecord(outer.Name, (unionField, VUnion(case, payload)) :: sharedFields)

// the argv boundary over a given argv [D:typed-argv] (Args.load reads
// Session.ScriptArgs through it)
let rec argvLoadWith (target: ArgsTarget) (argv: string list) : Value =
    // after `--` a `--help` is operand text [D:args-positional]
    let flagged = argv |> List.takeWhile (fun t -> t <> "--")

    if List.contains "--help" flagged || List.contains "-h" flagged then
        // the `///` doc text is the script's data [D:tty-help-sanitize]
        printfn "%s" (argvUsage target argv |> sanitizeIfTty System.Console.IsOutputRedirected)
        raise (ExitRequest 0)

    let defs =
        match target with
        | ArgsRecord def -> [ def ]
        | ArgsShared(outer, _, _, payloads) -> outer :: (payloads |> Map.toList |> List.map snd)
        | ArgsUnion(_, payloads) -> payloads |> Map.toList |> List.map snd

    argvSecret.Value <- defs |> List.exists fieldsHoldSecret

    try
        argvLoadIn target argv
    finally
        argvSecret.Value <- false

and private argvLoadIn (target: ArgsTarget) (argv: string list) : Value =
    match target with
    | ArgsRecord def -> argvParseRecord "" def argv
    | ArgsShared(outer, uf, udef, payloads) -> argvLoadShared outer uf udef payloads argv
    | ArgsUnion(udef, payloads) ->
        let table = udef.Cases |> List.map (fun (c, p) -> c.ToLowerInvariant(), (c, p))
        let problems = ArgvProblems()

        let fail scope =
            argvUsageFail problems (argvCaseLines udef payloads) (fun _ -> []) scope

        match argv with
        | [] ->
            problems.AddCommands "missing command — one of:"
            fail ""
        // a flag where the command goes is never echoed whole, nor the
        // token after it [D:args-unknown-flag-no-echo]
        | tok :: _ when argvIsFlagShaped tok ->
            problems.AddCommands
                $"unexpected flag '{quoteData (argvFlagShown [] tok)}' — the command comes first, one of:"

            fail ""
        | tok :: rest ->
            match table |> List.tryFind (fun (w, _) -> w = tok) with
            | Some(_, (c, None)) ->
                match rest with
                | [] -> VUnion(c, None)
                | extra ->
                    // the chosen command holds nothing, a Secret included
                    // [D:boundary-secret-wide]
                    argvSecret.Value <- false

                    // the no-echo rule holds here too [D:args-unknown-flag-no-echo]
                    let rec strays (ts: string list) =
                        match ts with
                        | [] -> ()
                        | t :: rest ->
                            let shown =
                                if argvIsFlagShaped t then
                                    $"'{quoteData (argvFlagShown [] t)}'"
                                else
                                    argvValueShown t

                            problems.Add $"unexpected argument {shown} — '{quoteData tok}' takes nothing after it"

                            match rest with
                            | v :: rest' when argvIsFlagShaped t && argvIsValue v ->
                                problems.Add(argvAfterUnknown [] t)
                                strays rest'
                            | _ -> strays rest

                    strays extra

                    fail (tok + " ")
            | Some(_, (c, Some _)) ->
                // the chosen command's record alone is being filled
                // [D:boundary-secret-wide]
                argvSecret.Value <- fieldsHoldSecret (Map.find c payloads)
                let payload = argvParseRecord (tok + " ") (Map.find c payloads) rest
                VUnion(c, Some payload)
            | None ->
                argvUnknownCommand problems tok (table |> List.map fst)
                fail ""

let private argvLoad (target: ArgsTarget) : Value = argvLoadWith target Session.ScriptArgs

// the sigil env slot evaluated to overlay pairs — inside the stream's
// delay
let private envPairsOf (where: string) (v: Value) : (string * string) list =
    match v with
    | VSeq items ->
        items
        |> Seq.map (fun item ->
            match item with
            | VRecord(_, fields) ->
                (match recTryGet "name" fields, recTryGet "value" fields with
                 | Some(VStr n), Some(VStr value) ->
                     Proc.envKeyRefusal where n
                     n, value
                 | _ -> unreachable "the checker rejects non-EnvVar overlay entries")
            | _ -> unreachable "the checker rejects non-EnvVar overlay entries")
        |> List.ofSeq
    | _ -> unreachable "the checker rejects non-seq overlays"

// eval-time scope capture for the ambient bare values `ls`/`pwd`/`Env.vars`
// [D:ambient-capture] [D:ambient-capture-within]: a rebinder snapshots the
// enclosing `within` scope where the identifier is EVALUATED (the rule the
// command pipe uses), keyed by the builtin's own object so a user shadow
// (`let ls = …`) is returned untouched. Populated by Builtins at load.
let private ambientRebinders =
    System.Collections.Generic.Dictionary<string, Value * (unit -> Value)>()

// one bit per length a rebinder's name has: a variable read asks this of
// its name before it asks anything of its value
let mutable private ambientNameLengths = 0L

let registerAmbient (name: string) (original: Value) (rebind: unit -> Value) : unit =
    ambientRebinders[name] <- (original, rebind)
    ambientNameLengths <- ambientNameLengths ||| (1L <<< name.Length)

// the builtin table behind every run's env: a name the env misses reads
// here, so an env holds a run's own bindings only and a call's bind is a
// short path
let mutable private baseValues: System.Collections.Generic.Dictionary<string, Value> =
    null

/// move the builtin table behind the env; the run starts from an empty one
let splitBase (values: Env) : Env =
    if isNull baseValues then
        let d =
            System.Collections.Generic.Dictionary<string, Value>(System.StringComparer.Ordinal)

        for KeyValue(k, v) in values do
            d[k] <- v

        baseValues <- d

    Map.empty

let lookupValue (name: string) (env: Env) : Value option =
    match Map.tryFind name env with
    | Some _ as r -> r
    | None ->
        match baseValues with
        | null -> None
        | d ->
            match d.TryGetValue name with
            | true, v -> Some v
            | _ -> None

// the same read for the evaluator's variable arm: null for a miss, no option
let private lookupOrNull (name: string) (env: Scope) : Value =
    let mutable v = Unchecked.defaultof<Value>

    if env.TryGet(name, &v) then
        v
    else
        match baseValues with
        | null -> Unchecked.defaultof<Value>
        | d ->
            if d.TryGetValue(name, &v) then
                v
            else
                Unchecked.defaultof<Value>

// the rebinders' own objects, for the variable arm's first question: is
// this value one of them at all
let mutable private ambientOriginals: Value[] = [||]
let mutable private ambientSeen = 0

let private isAmbientOriginal (v: Value) : bool =
    if ambientSeen <> ambientRebinders.Count then
        ambientOriginals <- ambientRebinders.Values |> Seq.map fst |> Array.ofSeq
        ambientSeen <- ambientRebinders.Count

    let os = ambientOriginals
    let mutable i = 0
    let mutable found = false

    while not found && i < os.Length do
        found <- obj.ReferenceEquals(os[i], v)
        i <- i + 1

    found

// the explicit sigil env only — ambient `within env` layers apply in
// Proc's starters themselves [D:within-scopes], so every spawn
// (reifier desugars included) obeys the outer-first rule,
// not just these Eval paths
// ---- async flows [D:async-flows] ---------------------------------------
// A parallel arm or a serve handler is a FLOW: the evaluator below
// (evalAsync / applyAsync) is the same language as `eval`, written as
// runtime-async methods [D:runtime-async], so a wait — a command, a sleep,
// an Http send, a lazy command's next line — suspends the flow instead of
// parking a thread. weir's syntax has no async; this is the runtime's.
//
// Session state is AsyncLocal, and a runtime-async callee's writes to it
// are dropped when it returns. A frame therefore leaves its ExecutionContext
// here on every exit, normal or raising, and its caller restores it: a `cd`
// in a callee reaches the caller as it does in `eval`.
[<AllowNullLiteral>]
type Flow() =
    member val Ec: System.Threading.ExecutionContext = null with get, set

type RepeatCtl = {
    PastDeadline: unit -> bool
    StopCaused: exn -> bool
    Predicate: Value -> bool
    Finish: Value option -> Value
    TimedOut: int -> Value
    Stoppable: Value option -> bool
    WaitLabel: string
    WaitInterval: unit -> bool option
    IntervalMs: int64
    Slice: int64 -> int64
}

type RetryCtl = {
    Before: unit -> unit
    Predicate: Value -> bool
    Verdict: Value -> bool
    Yields: bool
    Attempts: int
    DelayMs: int64
    Expired: unit -> bool
    Exhausted: int -> Value
    WaitLabel: string
    WaitDelay: unit -> bool
    Slice: int64 -> int64
    Cts: System.Threading.CancellationTokenSource
}

// a seq a flow can pull without waiting on a thread [D:async-seq]. It is
// still a seq<Value>: every consumer that knows nothing of this pulls it
// through IEnumerator and blocks, as before
type ISuspSeq = interface end

// TryNext: an element already at hand (no wait); NextAsync: the pull that
// may suspend. One enumeration uses either the blocking MoveNext or these
[<AllowNullLiteral>]
type ISuspPull =
    abstract TryNext: unit -> bool
    abstract NextAsync: Flow -> System.Threading.Tasks.Task<bool>

// a command's lines [D:async-seq]: the blocking enumerator is the one
// `linesOf` always was; a flow pulls through Proc.LinesPull instead, which
// waits on the pipe poller. The command still starts at the first pull,
// stops when the consumer does, and raises its exit where it is forced
type private CommandEnum(blocking: seq<Value>, statement: bool, specs: Proc.Spec list, node: obj) =
    let mutable inner: System.Collections.Generic.IEnumerator<Value> = null
    let mutable pull: Proc.LinesPull = null
    let mutable current = VUnit

    let blame (ex: exn) =
        match ex with
        | ExitRequest _ -> ()
        | _ when isNull node -> ()
        | _ -> blameExact node ex

    interface ISuspPull with
        member _.TryNext() : bool =
            if not (isNull pull) && pull.TryTake() then
                current <- VStr pull.Current
                true
            else
                false

        member _.NextAsync(_: Flow) : System.Threading.Tasks.Task<bool> =
            Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
                if not (isNull inner) then
                    let more = inner.MoveNext()

                    if more then
                        current <- inner.Current

                    more
                else
                    if isNull pull then
                        pull <- Proc.LinesPull(statement, specs, true)

                    try
                        let more = System.Runtime.CompilerServices.AsyncHelpers.Await(pull.NextAsync())

                        if more then
                            current <- VStr pull.Current

                        more
                    with ex ->
                        blame ex
                        reraise ()
            )

    interface System.Collections.Generic.IEnumerator<Value> with
        member _.Current = current

    interface System.Collections.IEnumerator with
        member _.Current = box current

        member this.MoveNext() =
            if not (isNull pull) then
                (this :> ISuspPull).NextAsync(null).GetAwaiter().GetResult()
            else
                if isNull inner then
                    inner <- blocking.GetEnumerator()

                let more = inner.MoveNext()

                if more then
                    current <- inner.Current

                more

        member _.Reset() = raise (System.NotSupportedException())

    interface System.IDisposable with
        member _.Dispose() =
            if not (isNull inner) then
                inner.Dispose()

            if not (isNull pull) then
                pull.Close()

type CommandSeq(blocking: seq<Value>, statement: bool, specs: Proc.Spec list, node: obj) =
    interface ISuspSeq

    interface System.Collections.Generic.IEnumerable<Value> with
        member _.GetEnumerator() : System.Collections.Generic.IEnumerator<Value> =
            new CommandEnum(blocking, statement, specs, node)

    interface System.Collections.IEnumerable with
        member _.GetEnumerator() : System.Collections.IEnumerator =
            new CommandEnum(blocking, statement, specs, node)

// a builtin's suspending form [D:async-flows], found by the builtin's own
// object. `arity` > 1 collects curried arguments (registered per partial
// application, on a flow only); `framed` forms take the flow because they
// call back into weir code. A null task from `run` means "nothing here can
// suspend": the builtin's blocking form runs
[<AllowNullLiteral>]
type AsyncEntry
    (arity: int, args: Value list, framed: bool, run: Flow -> Value list -> System.Threading.Tasks.Task<Value>) =
    member _.Arity = arity
    member _.Args = args
    member _.Framed = framed
    member _.Run = run

let private asyncBuiltins =
    System.Runtime.CompilerServices.ConditionalWeakTable<obj, AsyncEntry>()

let registerAsync (b: Value) (f: Value -> System.Threading.Tasks.Task<Value>) : unit =
    match b with
    | VBuiltin g -> asyncBuiltins.AddOrUpdate(box g, AsyncEntry(1, [], false, (fun _ args -> f (List.head args))))
    | _ -> ()

let registerAsyncN (b: Value) (arity: int) (run: Flow -> Value list -> System.Threading.Tasks.Task<Value>) : unit =
    match b with
    | VBuiltin g -> asyncBuiltins.AddOrUpdate(box g, AsyncEntry(arity, [], true, run))
    | _ -> ()

let private asyncOf (f: Value -> Value) : AsyncEntry =
    match asyncBuiltins.TryGetValue(box f) with
    | true, e -> e
    | _ -> null

// what can suspend [D:async-flows]: a command, a reifier, a builtin with a
// suspending form, or a closure whose body reaches one. Pure code is never
// async — a subtree that cannot suspend runs on `eval`, at its speed.
//
// A node's answer has two parts. What its text alone decides — a command,
// a reifier — is kept per node. What depends on the values its names are
// bound to is asked of the environment each time: the same `g x` is pure
// under one `g` and waits under another, so only the names are kept. A
// closure is a value, body and bindings both, and keeps its own answer.
[<AllowNullLiteral>]
type private SuspendFacts(always: bool, names: string[]) =
    member _.Always = always
    member _.Names = names

let private suspendFacts =
    System.Runtime.CompilerServices.ConditionalWeakTable<TypedExpr, SuspendFacts>()

let private closureScans =
    System.Runtime.CompilerServices.ConditionalWeakTable<Value, obj>()

let private factsOf (te: TypedExpr) : SuspendFacts =
    match suspendFacts.TryGetValue te with
    | true, f -> f
    | _ ->
        let names = System.Collections.Generic.HashSet<string>()
        let always = ref false

        let rec walk (te: TypedExpr) =
            if not always.Value then
                match te.Kind with
                | TECmd _ -> always.Value <- true
                | TEVar v when (Ast.reifierOfVar v).IsSome -> always.Value <- true
                | TEVar v ->
                    match te.Ty with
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
                    | TSecret -> ()
                    | _ -> names.Add v |> ignore
                | _ -> Check.iterChildren walk te

        walk te
        let f = SuspendFacts(always.Value, Seq.toArray names)
        suspendFacts.AddOrUpdate(te, f)
        f

let rec private bodyMaySuspend
    (seen: System.Collections.Generic.HashSet<TypedExpr>)
    (env: Scope)
    (te: TypedExpr)
    : bool =
    let facts = factsOf te

    facts.Always
    || (let names = facts.Names
        let mutable hit = false
        let mutable i = 0

        while not hit && i < names.Length do
            let fv = lookupOrNull names[i] env
            hit <- not (obj.ReferenceEquals(fv, null)) && valueMaySuspend seen fv
            i <- i + 1

        hit)

and private valueMaySuspend (seen: System.Collections.Generic.HashSet<TypedExpr>) (v: Value) : bool =
    match v with
    | VBuiltin f -> not (isNull (asyncOf f))
    | VClosure(_, body, env)
    | VClosurePat(_, body, env) ->
        match closureScans.TryGetValue v with
        | true, r -> unbox<bool> r
        | _ ->
            let seen =
                if isNull seen then
                    System.Collections.Generic.HashSet<TypedExpr>(HashIdentity.Reference)
                else
                    seen

            if seen.Add body then
                let r = bodyMaySuspend seen env body
                closureScans.AddOrUpdate(v, box r)
                r
            else
                false
    | _ -> false

/// whether evaluating `te` under `env` can reach a wait a flow suspends
/// on [D:async-flows], by the values its names hold now
let nodeMaySuspend (env: Scope) (te: TypedExpr) : bool = bodyMaySuspend null env te

/// a suspendable seq drained by a flow, or null when the seq never
/// suspends [D:async-seq] — Builtins owns the driver and sets this
let mutable suspDrain: Flow -> Value -> System.Threading.Tasks.Task<Value> =
    Unchecked.defaultof<_>

let private drainedThen
    (t: System.Threading.Tasks.Task<Value>)
    (k: Value -> Value)
    : System.Threading.Tasks.Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let v = System.Runtime.CompilerServices.AsyncHelpers.Await t
        k v
    )

/// `b`, a builtin that reads its seq argument whole, draining a
/// suspendable one on the flow first [D:async-seq]
let drainsWhole (b: Value) : Value =
    match b with
    | VBuiltin k ->
        registerAsyncN b 1 (fun flow args ->
            match args with
            | [ VSeq _ as v ] when not (obj.ReferenceEquals(suspDrain, null)) ->
                match suspDrain flow v with
                | null -> null
                | t -> drainedThen t k
            | _ -> null)
    | _ -> ()

    b

let maySuspend (f: Value) : bool =
    match f with
    | VBuiltin g -> not (isNull (asyncOf g))
    | VClosure _
    | VClosurePat _ -> valueMaySuspend null f
    | _ -> false

// the run position is thread-static [D:runtime-position], and a flow
// resumes on whichever arm thread is free: restored after a real
// suspension, and a raise is pinned before it travels
let inline awaitLeaf (t: System.Threading.Tasks.Task<'a>) : 'a =
    if t.IsCompleted then
        System.Runtime.CompilerServices.AsyncHelpers.Await t
    else
        let cur = RunPos.Current
        let exact = RunPos.Exact

        try
            let r = System.Runtime.CompilerServices.AsyncHelpers.Await t
            RunPos.Current <- cur
            RunPos.Exact <- exact
            r
        with ex ->
            RunPos.Current <- cur
            RunPos.Exact <- exact
            pinOnThread ex
            reraise ()

// await a frame that ran weir code: take back the session state it left
let inline awaitFrame (flow: Flow) (t: System.Threading.Tasks.Task<'a>) : 'a =
    try
        let r = awaitLeaf t
        let ec = flow.Ec

        if not (isNull ec) then
            System.Threading.ExecutionContext.Restore ec

        r
    with _ ->
        let ec = flow.Ec

        if not (isNull ec) then
            System.Threading.ExecutionContext.Restore ec

        reraise ()

/// how many function bodies deep the walk is, per thread, kept only
/// while a debugger is attached
type DebugDepth() =
    [<System.ThreadStatic; DefaultValue>]
    static val mutable private depth: int

    static member Depth
        with get () = DebugDepth.depth
        and set (v: int) = DebugDepth.depth <- v

/// what entering a node is, for both evaluators [D:eval-twin-entry]: the
/// position a raise is blamed on, the boundary a signal or a cut unwinds
/// at [D:signal-main-unwind] [D:scope-tree], and the debugger's look
let inline private enterNode (env: Scope) (te: TypedExpr) : unit =
    RunPos.Current <- box te
    RunPos.Exact <- false
    Session.evalBoundary ()

    if Session.debugging then
        match Session.currentRunHooks () with
        | null -> ()
        | hooks ->
            match hooks.OnNode with
            | null -> ()
            | told -> told.Invoke(box te, box env)

// an int expression read without a walk: names, literals and the five
// arithmetic operators answer as raw ints, so nothing between the leaves
// and the root is a value. `ok` falls where the tree holds anything else,
// a name that is no int, or a zero divisor
let rec private intOf (env: Scope) (te: TypedExpr) (ok: byref<bool>) : int64 =
    match te.Kind with
    | TEInt i -> i
    | TEVar name ->
        match lookupOrNull name env with
        | VInt i -> i
        | _ ->
            ok <- false
            0L
    | TEBinOp(op, l, r) when op.Length = 1 ->
        let a = intOf env l &ok
        let b = if ok then intOf env r &ok else 0L

        if not ok then
            0L
        else
            match op[0] with
            | '+' -> Checked.(+) a b
            | '-' -> Checked.(-) a b
            | '*' -> Checked.(*) a b
            | '/' when b <> 0L -> a / b
            | '%' when b <> 0L -> a % b
            | _ ->
                ok <- false
                0L
    | _ ->
        ok <- false
        0L

// the shape intOf reads, asked before any name is: a tree holding a call
// or a field is the walk's from the start
let rec private intShape (te: TypedExpr) : bool =
    match te.Kind with
    | TEInt _
    | TEVar _ -> true
    | TEBinOp(op, l, r) -> op.Length = 1 && intShape l && intShape r
    | _ -> false

/// an operator node over int expressions, answered from them; null where
/// it is anything else or would raise — the walk answers those, and places
/// the raise
let private tryIntTree (env: Scope) (te: TypedExpr) : Value =
    match te.Kind with
    | TEBinOp(op, l, r) when intShape l && intShape r ->
        let mutable ok = true

        try
            let a = intOf env l &ok
            let b = if ok then intOf env r &ok else 0L

            if not ok then
                Unchecked.defaultof<Value>
            else
                match intBinOp op a b with
                | ValueSome v -> v
                | ValueNone -> Unchecked.defaultof<Value>
        with _ ->
            Unchecked.defaultof<Value>
    | _ -> Unchecked.defaultof<Value>

// ---- the arms both evaluators share [D:eval-one-arm] ---------------------
// A node kind whose children can wait is evaluated by `eval` and by the
// flow evaluator. Its arm is written once here, over `ev` — how a child is
// evaluated: a call for `eval`, an awaited frame for a flow — and inlined
// into each, so neither pays for the sharing and an await stays directly
// in the flow evaluator's own method [D:runtime-async].

let inline private armLet
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (name: string)
    (value: TypedExpr)
    (body: TypedExpr)
    : Value =
    let x = ev env value
    let r = ev (env.Add(name, x)) body
    r

let inline private armField
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    ([<InlineIfLambda>] fieldOf: string -> Value -> Value)
    (env: Scope)
    (target: TypedExpr)
    (field: string)
    : Value =
    let t = ev env target
    fieldOf field t

let inline private armSeq
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (a: TypedExpr)
    (b: TypedExpr)
    : Value =
    let _ = ev env a
    let r = ev env b
    r

let inline private armIf
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (cond: TypedExpr)
    (thn: TypedExpr)
    (els: TypedExpr option)
    : Value =
    let c = ev env cond

    match c, els with
    | VBool true, _ ->
        let r = ev env thn
        r
    | VBool false, Some e ->
        let r = ev env e
        r
    | VBool false, None -> VUnit
    | v, _ -> unreachable $"the checker rejects a non-bool condition: {formatValue v}"

let inline private armLetPat
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (pat: Pattern)
    (value: TypedExpr)
    (body: TypedExpr)
    : Value =
    let x = ev env value
    let bindings = bindPattern pat x
    let env' = bindings |> List.fold (fun (m: Scope) (n, bv) -> m.Add(n, bv)) env
    let r = ev env' body
    r

// an application, and a pipe into a function: the callee, the argument,
// then the call under the callee's position [D:runtime-position-call]
let inline private armCall
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    ([<InlineIfLambda>] ap: Value -> Value -> Value)
    ([<InlineIfLambda>] callPos: TypedExpr -> unit)
    (env: Scope)
    (fn: TypedExpr)
    (arg: TypedExpr)
    : Value =
    let f = ev env fn
    let a = ev env arg
    callPos fn
    let r = ap f a
    RunPos.Exact <- false
    r

let inline private armAnd
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (l: TypedExpr)
    (r: TypedExpr)
    : Value =
    let lv = ev env l

    match lv with
    | VBool false -> VBool false
    | VBool true ->
        let rv = ev env r
        rv
    | v -> unreachable $"the checker rejects '&&' on {formatValue v}"

let inline private armOr
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (l: TypedExpr)
    (r: TypedExpr)
    : Value =
    let lv = ev env l

    match lv with
    | VBool true -> VBool true
    | VBool false ->
        let rv = ev env r
        rv
    | v -> unreachable $"the checker rejects '||' on {formatValue v}"

let inline private armBinOp
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (op: string)
    (l: TypedExpr)
    (r: TypedExpr)
    : Value =
    let lv = ev env l
    let rv = ev env r
    binOp op lv rv

// a child at a time, in a loop: an await may not sit in a lambda
// [D:runtime-async], so neither evaluator maps over the children
let inline private armRecord
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (name: string)
    (fields: (string * TypedExpr) list)
    : Value =
    match fields with
    // the sizes a record usually is, built with no array between
    | [ (n1, f1) ] ->
        let v1 = ev env f1
        VRecord(name, [ n1, v1 ])
    | [ (n1, f1); (n2, f2) ] ->
        let v1 = ev env f1
        let v2 = ev env f2
        VRecord(name, [ n1, v1; n2, v2 ])
    | [ (n1, f1); (n2, f2); (n3, f3) ] ->
        let v1 = ev env f1
        let v2 = ev env f2
        let v3 = ev env f3
        VRecord(name, [ n1, v1; n2, v2; n3, v3 ])
    | _ ->
        let built = Array.zeroCreate<string * Value>(List.length fields)
        let mutable rest = fields
        let mutable i = 0

        while not rest.IsEmpty do
            let n, fv = rest.Head
            rest <- rest.Tail
            let v = ev env fv
            built[i] <- (n, v)
            i <- i + 1

        VRecord(name, List.ofArray built)

let inline private armItems
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env: Scope)
    (items: TypedExpr list)
    : Value list =
    match items with
    | [ a ] ->
        let va = ev env a
        [ va ]
    | [ a; b ] ->
        let va = ev env a
        let vb = ev env b
        [ va; vb ]
    | [ a; b; c ] ->
        let va = ev env a
        let vb = ev env b
        let vc = ev env c
        [ va; vb; vc ]
    | _ ->
        let built = Array.zeroCreate<Value>(List.length items)
        let mutable rest = items
        let mutable i = 0

        while not rest.IsEmpty do
            let v = ev env rest.Head
            rest <- rest.Tail
            built[i] <- v
            i <- i + 1

        List.ofArray built

let inline private armInterp
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    ([<InlineIfLambda>] append: System.Text.StringBuilder -> string -> unit)
    ([<InlineIfLambda>] piece: Value -> string)
    (env: Scope)
    (parts: InterpPart<TypedExpr> list)
    : Value =
    let sb = System.Text.StringBuilder()
    let mutable rest = parts

    while not rest.IsEmpty do
        match rest.Head with
        | IStr str -> append sb str
        | IExpr e ->
            let v = ev env e
            append sb (piece v)

        rest <- rest.Tail

    VStr(sb.ToString())

// a failure as a value [D:try-form]: the body runs inside the capture
// and its value is forced there — a lazy seq would otherwise raise
// after `try` returned. exit and weir's own internal errors pass through
/// where a raise came from, for `try located` [D:try-located]: the run
/// that knows the files sets it; null in a session with no positions.
/// Per run, so two runs in one process each read their own
let private raiseOriginSlot =
    System.Threading.AsyncLocal<System.Func<exn, struct ((string * int * int) * (string * int * int) list)>>()

let setRaiseOrigin (f: System.Func<exn, struct ((string * int * int) * (string * int * int) list)>) : unit =
    raiseOriginSlot.Value <- f

let private raisedValue (ex: exn) : Value =
    let at (file: string, line: int, col: int) =
        VRecord("RaisedAt", [ "file", VStr file; "line", VInt(int64 line); "col", VInt(int64 col) ])

    let struct (origin, callers) =
        match raiseOriginSlot.Value with
        | null -> struct (("", 0, 0), [])
        | origin -> origin.Invoke ex

    VRecord(
        "Raised",
        [
            "message", VStr ex.Message
            "at", at origin
            "callers", VSeq(callers |> List.map at |> Seq.ofList)
        ]
    )

let inline private armTry
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    ([<InlineIfLambda>] force: Value -> Value)
    (env: Scope)
    (body: TypedExpr)
    (mode: TryMode)
    : Value =
    try
        let r = ev env body
        let v = force r

        match mode with
        | TryOption -> VUnion("Some", Some v)
        | TryResult
        | TryLocated -> VUnion("Ok", Some v)
    with
    | ExitRequest _ -> reraise ()
    | :? System.OperationCanceledException -> reraise ()
    | ex when isInternal ex -> reraise ()
    | ex ->
        match mode with
        | TryOption -> VUnion("None", None)
        | TryResult -> VUnion("Error", Some(VStr ex.Message))
        | TryLocated -> VUnion("Error", Some(raisedValue ex))

let inline private armMatch
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    ([<InlineIfLambda>] view: (Pattern * TypedExpr option * TypedExpr) list -> Value -> Value)
    (env: Scope)
    (scrutinee: TypedExpr)
    (arms: (Pattern * TypedExpr option * TypedExpr) list)
    : Value =
    let v0 = ev env scrutinee
    let v = view arms v0
    let mutable rest = arms
    let mutable result = Unchecked.defaultof<Value>
    let mutable found = false

    while not found do
        match rest with
        | [] -> unreachable $"the checker guarantees totality; no arm matched {formatValue v}"
        | (pat, guard, body) :: tail ->
            rest <- tail
            let armEnv = bindInto pat v env

            if not (isNull armEnv) then
                let mutable passes = true

                match guard with
                | None -> ()
                | Some g ->
                    let gv = ev armEnv g

                    match gv with
                    | VBool b -> passes <- b
                    | other -> unreachable $"the checker rejects a non-bool guard: {formatValue other}"

                if passes then
                    let r = ev armEnv body
                    result <- r
                    found <- true

    result

// a within scope that holds something for its body [D:within-scopes]
let inline private armScoped
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env': Scope)
    (frame: Session.Frame)
    (release: unit -> unit)
    (body: TypedExpr)
    : Value =
    // a release that fails while the body's own raise unwinds is a note
    // on stderr, as an `always` cleanup's is [D:within-tmp-cleanup-error]
    let mutable completed = false

    try
        let r = ev env' body
        completed <- true
        r
    finally
        if completed then
            Session.releaseFrame frame release
        else
            try
                Session.releaseFrame frame release
            with
            | :? ExitRequest -> reraise ()
            | ce ->
                eprintfn
                    "within/always: the cleanup ALSO failed — %s (the original error wins)"
                    (sanitizeIfTty System.Console.IsErrorRedirected ce.Message)

let inline private armServe
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    (env': Scope)
    (serveNode: Session.Node)
    (home: Session.Node)
    (frame: Session.Frame)
    (release: unit -> unit)
    (body: TypedExpr)
    : Value =
    let mutable v = VUnit

    try
        try
            Session.setCurrentNode serveNode

            try
                let r = ev env' body
                v <- r
            finally
                Session.setCurrentNode home
        with
        | :? ExitRequest -> reraise ()
        // the body cut by a handler's `exit n`: raised below
        | _ when not (isNull serveNode.Exit) -> ()
    finally
        Session.releaseFrame frame release

    match serveNode.Exit with
    | null -> v
    | e -> raise e

// retry and poll [D:retry-poll]: the attempts are one loop for both
// evaluators; `delay` is the wait between two of them — blocking for
// `eval`, suspended for a flow — and answers whether it ran out of time.
// Raises propagate: retry retries on the predicate, never on exceptions
// a loop body that carries state [D:loop-state]: the parser's
// `|loopFrom init (fun s -> body)`, taken apart for the loop to thread
[<Struct>]
type private LoopFrom = {
    Name: string
    Init: TypedExpr
    Body: TypedExpr
}

let private loopFromOf (body: TypedExpr) : LoopFrom voption =
    match body.Kind with
    | TEApp({
                Kind = TEApp({ Kind = TEVar k }, init)
            },
            { Kind = TELambda(name, _, inner) }) when k = Ast.loopFromKey ->
        ValueSome {
            Name = name
            Init = init
            Body = inner
        }
    | _ -> ValueNone

let inline private armRetry
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    ([<InlineIfLambda>] delay: RetryCtl -> bool)
    (env: Scope)
    (ctl: RetryCtl)
    (body: TypedExpr)
    (until: ((string * Span) * TypedExpr) option)
    : Value =
    try
        let mutable n = 1
        let mutable result = VUnit
        let mutable go = true
        // carried state [D:loop-state]: the first value once, then each
        // body's answer is the next body's state
        let slot = loopFromOf body
        let mutable state = VUnit

        if slot.IsSome then
            state <- ev env slot.Value.Init

        while go do
            ctl.Before()

            let v =
                match slot with
                | ValueSome s ->
                    let next = ev (env.Add(s.Name, state)) s.Body
                    state <- next
                    next
                | ValueNone -> ev env body

            let mutable met = false

            match until with
            | Some((b, _), pred) ->
                let pv = ev (env.Add(b, v)) pred
                met <- ctl.Verdict pv
            | None -> met <- ctl.Predicate v

            if met then
                result <- (if ctl.Yields then v else VUnit)
                go <- false
            elif n >= ctl.Attempts || ctl.Expired() then
                result <- ctl.Exhausted n
                go <- false
            else
                // the indicator wraps only the wait between attempts — the
                // body may own the terminal [D:waiting-indicator]
                let timedOut = if ctl.DelayMs > 0L then delay ctl else ctl.Expired()

                if timedOut then
                    result <- ctl.Exhausted n
                    go <- false
                else
                    n <- n + 1

        result
    finally
        ctl.Cts.Dispose()

// repeat [D:repeat]: one loop for both evaluators, stop-aware while it
// runs [D:stop-request]; `interval` is the wait between two iterations and
// answers Some true when a stop ended it, Some false when the deadline
// did, None to go round again
let inline private armRepeat
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    ([<InlineIfLambda>] interval: RepeatCtl -> bool option)
    (env: Scope)
    (ctl: RepeatCtl)
    (body: TypedExpr)
    (until: ((string * Span) * TypedExpr) option)
    : Value =
    let scope = Session.stopAwareScope ()

    try
        let mutable n = 1
        let mutable last: Value option = None
        let mutable result = VUnit
        let mutable go = true
        // carried state [D:loop-state]: the first value once, then each
        // block's answer is the next block's state
        let slot = loopFromOf body
        let mutable state = VUnit

        if slot.IsSome then
            state <- ev env slot.Value.Init

        while go do
            if Session.stopRequested () && ctl.Stoppable last then
                result <- ctl.Finish last
                go <- false
            else
                let mutable v: Value option = None

                try
                    let r =
                        match slot with
                        | ValueSome s ->
                            let next = ev (env.Add(s.Name, state)) s.Body
                            state <- next
                            next
                        | ValueNone -> ev env body

                    v <- Some r
                with ex when ctl.StopCaused ex && ctl.Stoppable last ->
                    ()

                match v with
                | None ->
                    result <- ctl.Finish last
                    go <- false
                // carried state with no until is no predicate, bool or not
                | Some x when (slot.IsNone || until.IsSome) && ctl.Predicate x ->
                    result <- (if until.IsSome then x else VUnit)
                    go <- false
                | Some x when Session.stopRequested () ->
                    result <- ctl.Finish(Some x)
                    go <- false
                | Some _ when ctl.PastDeadline() ->
                    result <- ctl.TimedOut n
                    go <- false
                | Some x ->
                    // the indicator wraps only the wait between iterations
                    // — the block may own the terminal [D:waiting-indicator]
                    match interval ctl with
                    | Some true ->
                        result <- ctl.Finish(Some x)
                        go <- false
                    | Some false ->
                        result <- ctl.TimedOut n
                        go <- false
                    | None ->
                        n <- n + 1
                        last <- Some x

        result
    finally
        scope.Dispose()

// a within's `until stopped` [D:held-scope]: the body, then the hold,
// stop-aware while it waits [D:stop-request]; `waitStop` is one wait for
// the stop
let inline private armHold
    ([<InlineIfLambda>] ev: Scope -> TypedExpr -> Value)
    ([<InlineIfLambda>] waitStop: unit -> unit)
    (env: Scope)
    (body: TypedExpr)
    : Value =
    let v = ev env body
    let scope = Session.stopAwareScope ()

    try
        while not (Session.stopRequested ()) do
            waitStop ()
    finally
        scope.Dispose()

    v

let private withinArg (targ: TypedExpr option) (what: string) : TypedExpr =
    match targ with
    | Some a -> a
    | None -> unreachable $"the parser gives within {what} its argument"

let private withinBinder (binder: (string * Span) option) (what: string) : string =
    match binder with
    | Some(b, _) -> b
    | None -> unreachable $"the parser gives within {what} its binder"

let private deleteTreeQuiet (dir: string) : unit =
    try
        System.IO.Directory.Delete(dir, true)
    with _ ->
        ()

let rec private overlayOf (env: Scope) (cenvO: TypedExpr option) : (string * string) list =
    match cenvO with
    | None -> []
    | Some ce ->
        envPairsOf "the env capture" (evalIn env ce)
        |> List.map (fun (k, v) -> k, noNul $"the env value for '{k}'" v)

// a command's own words are read under its env prefix [D:env-prefix-scope]:
// `NAME=value cmd $NAME` is `within env NAME=value` around the one command,
// so the head and the arguments see the overlay the child will. The
// prefix's values are read before it applies, each against what was there
and private underPrefix (overlay: (string * string) list) (f: unit -> 'a) : 'a =
    if overlay.IsEmpty then
        f ()
    else
        Session.pushEnvOverlay overlay

        try
            f ()
        finally
            Session.popEnvOverlay ()

// a NUL cannot cross the spawn hand-off [D:encoding-law]: argv and env
// are NUL-terminated C strings, so the byte would silently truncate
// the word at the child — and silent truncation is always wrong. The
// boundary holds on its own rather than trusting every upstream
// constructor: once a Bytes type lands there will be other routes to
// a NUL.
and private noNul (what: string) (s: string) : string =
    if s.Contains '\u0000' then
        failwith
            $"{what} contains a NUL byte — it would silently truncate at the process boundary (argv and env are NUL-terminated); NUL-bearing data is binary: pass it via a file or stdin, not an argument"
    else
        s

// spawn-argv assembly [D:argv-splat]: a splat enumerates once at
// spawn (argv is finite, so the splat forces by necessity), order
// preserved, each element one word
and argvOf (env: Scope) (args: Check.TypedExpr list) : string list =
    args
    |> List.collect (fun a ->
        match a.Kind with
        | Check.TESplat inner ->
            match evalIn env inner with
            | VSeq items ->
                items
                |> Seq.map (scalarString "splat element" >> noNul "a splat element")
                |> List.ofSeq
            | v -> unreachable $"the checker rejects '$@' on {formatValue v}"
        | _ -> [
            evalIn env a |> scalarString "command argument" |> noNul "a command argument"
          ])

// a dynamic head resolves at run time [D:dynamic-head] — like
// `^literal`, on the runtime string: no glob, no word-split, no
// re-lex. Not-found raises a located error naming the value.
and private progOf (env: Scope) (h: Check.TCmdHead) (pairs: (string * string) list) : string =
    match h with
    | Check.THeadLit p -> p
    | Check.THeadDyn(display, he) ->
        let s =
            match evalIn env he with
            | VStr s -> s
            | v -> unreachable $"the checker guarantees a string head; got {formatValue v}"

        let s = noNul "a dynamic command head" s

        if s = "" then
            failwith $"the dynamic head ^{quoteData display} is empty — nothing to run"
        // on the PATH the child runs with [D:overlay-path]
        elif not (Extern.existsUnder pairs s) then
            // a typed home path names its own spelling [D:tilde]
            if display.StartsWith "~/" then
                failwith $"command not found: {quoteData s} (from {quoteData display})"
            else
                failwith
                    $"command not found: {quoteData s} — the dynamic head ^{quoteData display} resolves at run time"
        else
            s

and evalIn (env: Scope) (te: TypedExpr) : Value =
#if WEIR_MONITOR
    Monitor.check te (evalInCore env te)

and private evalInCore (env: Scope) (te: TypedExpr) : Value =
#endif
    // a literal and a plain variable read neither raise nor wait: no
    // position to record, no boundary to cross. A debugger watching is
    // the exception for a name: a bare name on its own line (a function's
    // result) is then a line the walk enters, so a breakpoint there stops
    // [D:step-debugger]
    match te.Kind with
    | TEInt n -> VInt(int64 n)
    | TEStr s -> VStr s
    | TEBool b -> if b then vTrue else vFalse
    | TEUnit -> VUnit
    | TEVar name ->
        let v = lookupOrNull name env

        if
            obj.ReferenceEquals(v, null)
            || Session.debugging
            || ((ambientNameLengths >>> name.Length) &&& 1L <> 0L && isAmbientOriginal v)
        then
            evalNode env te
        else
            v
    | _ -> evalNode env te

and private evalNode (env: Scope) (te: TypedExpr) : Value =
    enterNode env te

    match te.Kind with
    | TETry(body, mode) -> armTry (fun e t -> evalIn e t) (fun v -> forceValue v) env body mode
    // the inverse of try [D:orfail-form]: the raise points at the form;
    // an Error's text is data spliced into the message [D:error-data-escape]
    | TEOrFail(body, msg, site) -> orFailValue env msg site (evalIn env body)
    | TEInt n -> VInt(int64 n)
    | TEDur n -> VDur n
    | TESize b -> VSize b
    | TEFloat f -> VFloat f
    | TERetry(LoopRepeat, optsE, _, body, until) -> evalRepeat env optsE body until
    | TERetry(kind, optsE, watchE, body, until) ->
        armRetry
            (fun e t -> evalIn e t)
            (fun ctl -> Waiting.during ctl.WaitLabel ctl.WaitDelay)
            env
            (retryCtl env kind optsE watchE until)
            body
            until
    | TEStr s -> VStr s
    | TEBool b -> VBool b
    | TEUnit -> VUnit
    // recovery is tooling-only [D:block-recovery]: no hole reaches eval
    | TEHole _ -> unreachable "a recovered tree is never evaluated"
    | TEVar name ->
        let found = lookupOrNull name env

        match
            (if obj.ReferenceEquals(found, null) then
                 None
             else
                 Some found)
        with
        | Some v ->
            // an ambient bare value rebinds to eval-time cwd capture, but
            // only while the name still holds the builtin's own object — a
            // shadow returns as-is [D:ambient-capture]
            if isAmbientOriginal v then
                match ambientRebinders.TryGetValue name with
                | true, (original, rebind) when obj.ReferenceEquals(v, original) -> rebind ()
                | _ -> v
            else
                v
        // `T.create` [D:validated-types]: registered when the type ran; a
        // refusal raises validate's message, located at the `T.create`
        | None when name.StartsWith createVarPrefix ->
            let id = name.Substring createVarPrefix.Length

            VBuiltin(fun payload ->
                match runCreate id payload with
                | Ok built -> built
                | Error msg ->
                    RunPos.Current <- box te
                    RunPos.Exact <- true
                    failwith msg)
        | None -> unreachable $"the checker rejects unbound variable '{name}'"
    | TELet(name, _, value, body) -> armLet (fun e t -> evalIn e t) env name value body
    | TELetPat(pat, value, body) -> armLetPat (fun e t -> evalIn e t) env pat value body
    | TELambdaPat(pat, body) -> VClosurePat(pat, body, env)
    | TELambda(param, _, body) -> VClosure(param, body, env)
    // the prompt sees this scope [D:debug-aids]; outside a run the call
    // is the builtin's, which does nothing
    | TEApp({ Kind = TEVar "Debug.break" }, { Kind = TEInt scope }) ->
        (match Session.currentRunHooks () with
         | null -> ()
         | hooks ->
             match hooks.OnBreak with
             | null -> ()
             | hook -> hook.Invoke(scope, box (env.ToMap())))

        VUnit
    | TEApp(fn, arg) -> callAt env fn arg
    | TEPipe(arg, { Kind = TECmd(chead, cargs, cenvO) }) ->
        // collect the command chain left of this hop [D:byte-pipes]: a
        // command feeding a command is a raw byte hop (a hop makes no
        // value — [D:colour-inherit]'s rationale, completed); only the
        // chain's far-left value head (if any) is a text edge
        let specs = chainSpecs env arg chead cargs cenvO
        chainSeq false (box te) specs
    // the armed statement command inherits at a tty [D:armed-inherit]:
    // a command statement — top level or in a block body — arms as
    // `cmd |print`, and get the bare statement's terminal
    // [D:colour-inherit] — isatty true, so editors, pagers and colour
    // work. The pre-spawn flush orders weir's prints against the child's.
    // Redirected output keeps the linesOf path untouched. Reifiers and
    // captures are unaffected (| complete is in-memory capture).
    | TEPipe({ Kind = TECmd(head, args, cenvO) }, { Kind = TEVar "|print" }) when
        not (System.Console.IsOutputRedirected)
        ->
        System.Console.Out.Flush()

        let overlay = overlayOf env cenvO

        let prog, argv =
            underPrefix overlay (fun () ->
                Proc.specProg (progOf env head (Proc.spawnPairs None overlay)), argvOf env args)

        Proc.runInherited {
            Prog = prog
            Args = argv
            Env = overlay
            Input = None
            Cwd = None
            Ambient = None
        }

        VUnit
    // the armed chain likewise: its tail writes the terminal
    // [D:armed-inherit] — `git log | less` pages, `xs | fzf` picks
    | TEPipe({
                 Kind = TEPipe(arg, { Kind = TECmd(chead, cargs, cenvO) })
             },
             { Kind = TEVar "|print" }) when not (System.Console.IsOutputRedirected) ->
        System.Console.Out.Flush()
        Proc.runChainInherited (chainSpecs env arg chead cargs cenvO)
        VUnit
    // a statement command with its output redirected relays its lines,
    // which are never a value [D:cleanup-group-signal]
    | TEPipe({ Kind = TECmd(head, args, cenvO) } as c, ({ Kind = TEVar "|print" } as fn)) ->
        let f = evalIn env fn
        callAtWith fn f (commandLines true env c head args cenvO)
    | TEPipe({
                 Kind = TEPipe(arg, { Kind = TECmd(chead, cargs, cenvO) })
             } as chain,
             ({ Kind = TEVar "|print" } as fn)) ->
        let f = evalIn env fn
        let specs = chainSpecs env arg chead cargs cenvO
        callAtWith fn f (chainSeq true (box chain) specs)
    | TEPipe(arg, fn) -> callAt env fn arg
    | TEField(target, field) -> armField (fun e t -> evalIn e t) (fun f t -> fieldOf f t) env target field
    | TESlice(target, lo, hi, on, loFromEnd, hiFromEnd) ->
        // inclusive, clamping [D:range-slicing]: an absent bound is an open
        // end (lo -> 0, hi -> last), out-of-range and reversed yield the
        // empty result, never a raise. A bounded seq truncates (so an
        // infinite source does not hang); an open end skips lazily. A
        // `^`-bound counts from the end (F#'s `^n` = length - n), which
        // needs the length, so a from-end SEQ slice forces (as Seq.last does).
        // bounds stay int64 [D:int-narrowing]; clamping them to ±2^40 is
        // exact (no target is that long) and keeps `len - v` from wrapping
        let boundVal o =
            match o with
            | None -> None
            | Some e ->
                match evalIn env e with
                | VInt n -> Some(max -(1L <<< 40) (min (1L <<< 40) n))
                | v -> unreachable $"the checker guarantees an int slice bound; got {formatValue v}"

        let loV = boundVal lo
        let hiV = boundVal hi

        // resolve a bound to an absolute index given the target's length
        let absLo (len: int) =
            match loV with
            | None -> 0L
            | Some v -> if loFromEnd then int64 len - v else v

        // the closed (inclusive) upper index, clamped to len - 1; an absent
        // hi is the last element
        let absHi (len: int) =
            match hiV with
            | None -> int64 len - 1L
            | Some v -> min (if hiFromEnd then int64 len - v else v) (int64 len - 1L)

        match on with
        | Check.SliceStr ->
            match evalIn env target with
            | VStr s ->
                // code-point positions [D:str-code-points]
                let n = CodePoints.length s
                let a = max 0L (absLo n)
                let b = absHi n

                if a > b then
                    VStr ""
                else
                    VStr(CodePoints.sub s (int a) (int (b - a + 1L)))
            | v -> unreachable $"the checker guarantees a string slice target; got {formatValue v}"
        | Check.SliceBytes ->
            match evalIn env target with
            | VBytes arr ->
                let a = max 0L (absLo arr.Length)
                let b = absHi arr.Length

                if a > b then
                    VBytes [||]
                else
                    VBytes(Array.sub arr (int a) (int (b - a + 1L)))
            | v -> unreachable $"the checker guarantees a Bytes slice target; got {formatValue v}"
        | Check.SliceSeq ->
            match evalIn env target with
            | VSeq items ->
                if loFromEnd || hiFromEnd then
                    // a from-end bound needs the length — force the seq,
                    // unless it is already an array [D:seq-index-o1]
                    let arr =
                        match items with
                        | :? (Value[]) as a -> a
                        | _ -> Seq.toArray items

                    let a = max 0L (absLo arr.Length)
                    let b = absHi arr.Length

                    if a > b then
                        VSeq []
                    else
                        VSeq(Array.sub arr (int a) (int (b - a + 1L)))
                else
                    // the lazy path (infinite-safe): open end skips lazily,
                    // a bounded hi stops pulling past it; int64 positions
                    let a = max 0L (Option.defaultValue 0L loV)

                    match hiV with
                    | Some b when a > b -> VSeq []
                    | _ ->
                        let sliced =
                            seq {
                                use e = items.GetEnumerator()
                                let mutable i = 0L

                                while (match hiV with
                                       | Some b -> i <= b
                                       | None -> true)
                                      && e.MoveNext() do
                                    if i >= a then
                                        yield e.Current

                                    i <- i + 1L
                            }

                        // a slice keeps the kind [D:list-type]: of a list
                        // it is a list — not stored when the list is not
                        match items with
                        | :? ListView -> VSeq(ListView sliced)
                        | _ when ListView.InMemory items -> VSeq(Seq.toArray sliced)
                        | _ -> VSeq sliced
            | v -> unreachable $"the checker guarantees a sequence slice target; got {formatValue v}"
    | TEBinOp("&&", l, r) -> armAnd (fun e t -> evalIn e t) env l r
    | TEBinOp("||", l, r) -> armOr (fun e t -> evalIn e t) env l r
    // composition sits here, not in binOp: it needs `apply` (the
    // eval/apply knot) [D:composition-operators]
    | TEBinOp(">>", l, r) ->
        let f = evalIn env l
        let g = evalIn env r
        VBuiltin(fun x -> apply g (apply f x))
    | TEBinOp(op, l, r) -> armBinOp (fun e t -> evalIn e t) env op l r
    | TERecord(name, fields) -> armRecord (fun e t -> evalIn e t) env name fields
    | TEUpdate(src, updates) ->
        // source evaluated once [D:record-update]; nested paths overlay
        let source = evalIn env src

        updates
        |> List.fold
            (fun acc (path, tval) ->
                let rec go (v: Value) (path: string list) : Value =
                    match v, path with
                    // a row-typed updater learns its source is a receipt
                    // only here [D:receipts-read-only] — the checker's
                    // refusal, repeated where the value is known
                    | VRecord(n, _), _ when isReceipt n -> failwith (receiptUpdateMsg n)
                    // recSet replaces in place [D:record-order]: an
                    // updated field keeps its position, never moves
                    | VRecord(n, fs), [ f ] -> VRecord(n, recSet f (evalIn env tval) fs)
                    | VRecord(n, fs), f :: rest -> VRecord(n, recSet f (go (recGet f fs) rest) fs)
                    | v, _ -> unreachable $"the checker rejects update on {formatValue v}"

                go acc path)
            source
    | TEList items -> VSeq(armItems (fun e t -> evalIn e t) env items)
    | TETuple items -> VTuple(armItems (fun e t -> evalIn e t) env items)
    | TECmd(head, args, cenvO) -> commandLines false env te head args cenvO
    | TEInterp parts ->
        armInterp (fun e t -> evalIn e t) (fun sb str -> interpAppend sb str) (fun v -> interpPiece v) env parts
    // the row adapters and the kind [D:list-type]: jsonl is a document
    // per line and keeps the kind; csv and table read their whole input
    // at the call, so their rows are a list
    | TEFrom(fmt, top, _, _, seqOf, mapOf, Some shape) ->
        let read = jsonFromImpl fmt seqOf mapOf top shape
        if fmt = "jsonl" then keepingKind read else read
    | TEFrom(fmt, top, defs, udefs, seqOf, mapOf, None) ->
        let read = fromAdapter fmt seqOf mapOf top defs udefs

        match fmt with
        | "csv"
        | "table" -> VBuiltin(fun v -> inMemoryNow (apply read v))
        | "jsonl" -> keepingKind read
        | _ -> read
    | TEFromYaml(_, shape, stream) -> yamlFromImpl shape stream
    | TEFromToml(_, shape) -> tomlFromImpl shape
    | TEFromNode(_, shape) -> nodeFromImpl shape
    | TEYaml(tpl, _, patchBy) ->
        // a patch district wraps its tree with the merge key — the
        // wrapper ctor cannot be produced from user code or from parsed
        // text ([D:yaml-nodes]; the |-prefix trick, [D:drop-reify-builtins])
        let tree = evalYamlTpl env tpl

        match patchBy with
        | None -> tree
        | Some by -> VUnion("|ypatch", Some(VTuple [ VStr(defaultArg by ""); tree ]))
    | TETo("yaml", renames, codecs, unions, stream, guide) ->
        // coded fields become plain values first [D:wire-codecs]
        let render = yamlToImpl renames unions stream guide
        drainsWhole (VBuiltin(fun v -> apply render (encodeTree "yaml" codecs v)))
    // the row writers keep the kind too [D:list-type]
    | TETo("jsonl", renames, codecs, unions, _, guide) ->
        keepingKind (
            VBuiltin(fun v ->
                match v with
                | VSeq items ->
                    VSeq(
                        items
                        |> Seq.map (encodeTree "jsonl" codecs >> jsonLine renames unions guide >> VStr)
                    )
                | v -> unreachable $"the checker rejects 'to jsonl' on {formatValue v}")
        )
    | TETo("csv", renames, codecs, unions, _, _) ->
        // a header and a record per element [D:csv-adapter]
        keepingKind (
            VBuiltin(fun v ->
                match v with
                | VSeq rows -> VSeq(csvLines renames codecs unions rows)
                | v -> unreachable $"the checker rejects 'to csv' on {formatValue v}")
        )
    | TETo(fmt, renames, codecs, unions, _, guide) ->
        // one document [D:to-jsonl] — the whole value through the same
        // renderer, once; an array document forces its seq (one line
        // cannot stream)
        drainsWhole (VBuiltin(fun v -> VSeq [ VStr(jsonLine renames unions guide (encodeTree fmt codecs v)) ]))
    | TEMatch(scrutinee, arms) -> armMatch (fun e t -> evalIn e t) (fun arms v -> matchView arms v) env scrutinee arms
    | TEArgsLoad(target, enums) ->
        argvEnums <- enums
        argvLoad target
    | TEEnvLoad(def, enums) ->
        // snapshot at force time; collect every problem, raise once
        let problems = ResizeArray<string>()
        // a variable holding the wrong thing may hold the secret
        // [D:boundary-secret-wide]
        let secret = fieldsHoldSecret def

        let fields =
            def.Fields
            |> List.map (fun (field, ty) ->
                // the env var this field reads [D:wire-keys]: verbatim unless
                // [<Wire "NAME">] says otherwise. Env var names are not always
                // legal weir field names (a leading digit, a dash, a reserved
                // word), and the author controls the environment no more than
                // a JSON payload — the same wire-key problem as from json.
                // `name` is the wire name from here on, so every message names
                // the variable the author actually asked for.
                let name = Types.wireName def field
                // the `within env` overlay included [D:env-overlay-read]
                let raw = Session.getEnv name |> Option.toObj

                let value =
                    match ty, raw with
                    | TNamed("Option", _), null -> VUnion("None", None)
                    | _, null ->
                        // the resting point sits below the whole overlay
                        // stack [D:default-attr]: any set var wins
                        match Argv.defaultOf def field with // attributes are keyed by FIELD
                        | Some(AStr s) -> VStr s
                        | Some(AInt n) -> VInt n
                        | Some(AFloat fl) -> VFloat fl
                        | Some(ABool b) -> VBool b
                        | Some(ADur n) -> VDur n
                        | Some(ASize b) -> VSize b
                        | None ->
                            problems.Add $"{name} is missing"
                            VUnit
                    // one bad-value phrasing with Args.load [D:boundary-bad-value];
                    // env is the secret channel [D:secret]: a Secret wraps there
                    | (TStr | TInt | TBool | TDur | TInstant | TSize | TFloat | TSecret), v
                    | TNamed("Option", [ (TStr | TInt | TBool | TDur | TInstant | TSize | TFloat | TSecret) ]), v ->
                        match boundaryScalarIn secret ty v with
                        | Ok value -> value
                        | Error e ->
                            problems.Add $"{name}: {e}"
                            VUnit
                    | (TNamed(un, []) | TNamed("Option", [ TNamed(un, []) ])), v ->
                        // the enum conversion [D:env-enums]: matching is
                        // case-insensitive against the declared names (env
                        // convention is uppercase — LOG_LEVEL=DEBUG, =debug
                        // and =Debug all select Debug); an empty value is a
                        // miss listing the candidates, as the int rule does
                        let cases = enums |> Map.tryFind un |> Option.defaultValue []

                        match enumScalar un cases v with
                        | Ok case -> wrapOpt ty case
                        | Error _ when secret ->
                            let listed = String.concat ", " cases
                            problems.Add $"{name}: not a {un}: {secretExcerpt} — expected one of: {listed}"
                            VUnit
                        | Error e ->
                            problems.Add $"{name}: {e}"
                            VUnit
                    | _ -> unreachable "the checker rejects non-scalar Env.load fields"

                field, value) // the RECORD field keeps its weir name
            // validated fields run `create`, naming the variable
            // [D:validated-types]
            |> validateFlat secret (fun _ m -> problems.Add m) (Types.wireName def) def

        if problems.Count > 0 then
            failwith ($"Env.load {def.Name}: " + String.concat "; " problems)

        VRecord(def.Name, fields)
    | TESeq(a, b) -> armSeq (fun e t -> evalIn e t) env a b
    | TEAlways(body, cleanup) ->
        // the bare scope [D:within-always]; raise handling:
        //  1. normal exit + cleanup raises -> the scope raises (always
        //     is never the one place a raise disappears)
        //  2. already unwinding + cleanup raises -> the original wins;
        //     the cleanup failure goes to stderr with a marker (the
        //     diagnosis outranks its consequence)
        //  3. teardown continues outward regardless — one failed
        //     cleanup must not strand the enclosing scopes' LIFO.
        // exit n is a raise (ExitRequest) and unwinds the same way; a
        // signal unwinds the flow, which runs them LIFO [D:scope-tree].
        // a cleanup's commands start even mid-teardown [D:teardown-always-spawns]
        let hooked = Session.registerAlways ()

        // the claim is made inside the cleanup's mark, so a teardown
        // requested from here on waits for it [D:teardown-never-preempts]
        let claimAndRun () =
            Session.runningCleanup (fun () ->
                if Session.deregisterAlways hooked then
                    evalIn env cleanup |> ignore)

        // the main flow's pending cleanup, which the signal backstop runs
        // if it adopts a stuck main flow [D:scope-tree]
        let frame = Session.pushFrame claimAndRun

        alwaysExit
            frame
            claimAndRun
            (try
                Ok(evalIn env body)
             with e ->
                 Error e)
    | TEHold body ->
        // a within's `until stopped` [D:held-scope]: the body, then the hold,
        // stop-aware while it waits [D:stop-request]; the scope around it
        // then closes by its normal path
        if PlanMode.active () then
            failwith
                "'until stopped' is refused inside 'plan' — a plan's dry run cannot wait for a signal; hold the scope outside the plan"

        armHold
            (fun e t -> evalIn e t)
            (fun () ->
                Session.waitOrCancel System.Threading.Timeout.InfiniteTimeSpan (Session.stopToken ())
                |> ignore)
            env
            body
    | TEWithin(kind, binder, targ, topts, body) ->
        // dispatch kind-first on the union [D:within-kind-union]: a new
        // kind must claim its runtime here or the build fails. Binder
        // and arg are extracted by name per kind, never a wildcard over
        // the tuple: a wildcard would absorb a malformed node of any
        // kind instead of reaching the unreachable guard, which is what
        // makes the guard worth having.
        match kind with
        | WithinPure
        | WithinReadonly ->
            // the purity/read-only assertions are check-time rules
            // [D:pure-stage1] [D:pure-stage2]: by the time evaluation
            // reaches the region, the body is verified within its
            // ceiling (∅ for pure, ambient-input for readonly) — the
            // region is transparent at runtime, so ambient reads still
            // run
            evalIn env body
        | WithinPlan ->
            // the plan capture [D:plan-apply]: run the body while a
            // fresh capture frame is on top — the mutation builtins
            // append Ops instead of performing (ambient reads still
            // run); the body's own value is discarded (it ran for its
            // capture). The region yields a Plan (a VRecord carrying
            // the captured Ops in order, all data per ruling 6 —
            // content thunks forced at capture).
            let ops = PlanMode.capturing (fun () -> evalIn env body |> ignore)
            VRecord("Plan", [ "ops", VSeq ops ])
        | WithinServe ->
            let struct (env', serveNode, home, frame, release) =
                serveScope env binder targ topts body

            armServe (fun e t -> evalIn e t) env' serveNode home frame release body
        | WithinLock
        | WithinCd
        | WithinEnv
        | WithinProc
        | WithinTmp ->
            let struct (env', release) = withinScope env kind binder targ topts
            let frame = Session.pushFrame release
            armScoped (fun e t -> evalIn e t) env' frame release body
    | TEIf(cond, thn, els) -> armIf (fun e t -> evalIn e t) env cond thn els
    // TESplat [D:argv-splat] lives only in TECmd argv, expanded by
    // argvOf; it never reaches value evaluation. Closes the match so a
    // stray splat is a clear internal error, not a MatchFailureException.
    | TESplat _ -> unreachable "$@ splat outside command arguments (checker confines it to argv)"


// the yaml district's evaluator [D:yaml-district]: builds DNodes —
// the lift is value-driven (the checker already enforced the liftable
// rule), a None splice omits its entry/item, `for` instantiates its
// body per element (binder = bindPattern, a lambda param's machinery),
// and runtime duplicate keys (for-generated or key-spliced) are
// errors — invalid YAML must not render silently.
// the loop a stop signal ends [D:repeat]: run the block, wait the
// interval, run it again — until the stop request [D:stop-request], the
// `until`/bool predicate, or the timeout (which raises, as poll's does).
// The request lets the iteration in hand finish; only the interval wait
// wakes on it, never a wait inside the block. A command failure the
// request caused ends the loop as the stop [D:stop-caused-failure]. With
// `until` the form yields a value, so the stop is observed once an
// iteration has produced one
and private repeatCtl (env: Scope) (optsE: TypedExpr) (until: ((string * Span) * TypedExpr) option) : RepeatCtl =
    if PlanMode.active () then
        failwith
            "'repeat' is refused inside 'plan' — a loop that only a stop signal ends cannot be dry-run; run the loop outside the plan"

    let fields =
        match evalIn env optsE with
        | VRecord(_, fs) -> fs
        | v -> unreachable $"the checker rejects 'repeat' options of {formatValue v}"

    let intervalMs =
        match recGet "interval" fields with
        | VDur ms -> ms
        | v -> unreachable $"the checker rejects an interval of {formatValue v}"

    let timeoutMs =
        match recGet "timeout" fields with
        | VUnion("Some", Some(VDur t)) -> Some t
        | _ -> None

    if intervalMs <= 0L then
        failwith
            $"repeat: interval must be positive, got {formatDuration intervalMs} — it is the wait between iterations, and no wait is a busy loop"

    match timeoutMs with
    | Some t when t <= 0L -> failwith $"repeat: timeout must be positive, got {formatDuration t}"
    | _ -> ()

    let sw = System.Diagnostics.Stopwatch.StartNew()
    let maxSliceMs = int64 System.Int32.MaxValue - 1L

    let pastDeadline () =
        match timeoutMs with
        | Some t -> sw.ElapsedMilliseconds >= t
        | None -> false

    let rec stopCaused (ex: exn) =
        match ex with
        | :? Weir.Proc.CommandFailure as cf -> cf.StopCaused
        | :? System.AggregateException as a when a.InnerExceptions.Count = 1 -> stopCaused a.InnerException
        | _ -> false

    let slice (left: int64) =
        let budget =
            match timeoutMs with
            | Some t -> t - sw.ElapsedMilliseconds
            | None -> System.Int64.MaxValue

        if budget <= 0L then
            0L
        else
            min left (min budget maxSliceMs)

    // the interval in timer-sized slices, each bounded by what is left
    // of the timeout: Some true = the stop request woke it, Some false =
    // the timeout ended it, None = it elapsed
    let waitInterval () =
        let token = Session.stopToken ()
        let mutable left = intervalMs
        let mutable ended = None

        while left > 0L && ended.IsNone do
            let s = slice left

            if s <= 0L then
                ended <- Some false
            else
                if Session.waitOrCancel (System.TimeSpan.FromTicks(s * System.TimeSpan.TicksPerMillisecond)) token then
                    ended <- Some true

                left <- left - s

        match ended with
        | None when pastDeadline () -> Some false
        | e -> e

    let predicate (v: Value) =
        match until with
        | Some((b, _), pred) ->
            match evalIn (env.Add(b, v)) pred with
            | VBool ok -> ok
            | pv -> unreachable $"the checker rejects a predicate of {formatValue pv}"
        | None ->
            match v with
            | VBool ok -> ok
            | _ -> false

    let finish (last: Value option) =
        match until, last with
        | Some _, Some v -> v
        | _ -> VUnit

    let timedOut (n: int) =
        failwith $"repeat: timed out after {formatDuration sw.ElapsedMilliseconds} ({n} iteration(s))"

    // the stop ends the loop once the form has its value
    let stoppable (last: Value option) = until.IsNone || last.IsSome

    {
        PastDeadline = pastDeadline
        StopCaused = stopCaused
        Predicate = predicate
        Finish = finish
        TimedOut = timedOut
        Stoppable = stoppable
        WaitLabel = $"repeat: waiting {formatDuration intervalMs}"
        WaitInterval = waitInterval
        IntervalMs = intervalMs
        Slice = slice
    }

and private evalRepeat
    (env: Scope)
    (optsE: TypedExpr)
    (body: TypedExpr)
    (until: ((string * Span) * TypedExpr) option)
    : Value =
    armRepeat
        (fun e t -> evalIn e t)
        (fun ctl -> Waiting.during ctl.WaitLabel ctl.WaitInterval)
        env
        (repeatCtl env optsE until)
        body
        until

and private liftYaml (v: Value) : Value option =
    match v with
    | VStr s -> Some(VUnion("DStr", Some(VStr s)))
    | VInt n -> Some(VUnion("DInt", Some(VInt n)))
    | VFloat f -> Some(VUnion("DFloat", Some(VFloat f)))
    | VBool b -> Some(VUnion("DBool", Some(VBool b)))
    | VUnion(("DStr" | "DInt" | "DFloat" | "DBool" | "DNull" | "DSeq" | "DMap"), _) -> Some v
    | VUnion("Some", Some inner) -> liftYaml inner
    | VUnion("None", None) -> None
    | VSeq items ->
        Some(
            VUnion(
                "DSeq",
                Some(
                    VSeq(
                        items
                        |> Seq.map (fun i -> liftYaml i |> Option.defaultValue (VUnion("DNull", None)))
                        |> List.ofSeq
                        |> List.toSeq
                    )
                )
            )
        )
    | v ->
        // as with sortBy, a polymorphic splice's constraint is
        // enforced here at runtime
        failwith
            $"yaml splice: got {formatValue v}; splices take string/int/float/bool, a DNode, Option of one, or a seq of those"

and private evalYamlTpl (env: Scope) (tpl: Check.TypedYamlTpl) : Value =
    match tpl with
    // block scalar content never self-types: it is always a string
    // [D:block-scalars]
    | Check.TYtBlock(text, _) -> VUnion("DStr", Some(VStr text))
    | Check.TYtScalar(raw, quoted, _) -> yamlScalarValue raw quoted
    | Check.TYtDrop _ -> VUnion("|ydrop", None)
    | Check.TYtSplice te -> liftYaml (evalIn env te) |> Option.defaultValue (VUnion("DNull", None))
    | Check.TYtSeq(items, _) -> VUnion("DSeq", Some(VSeq(evalYamlItems env items |> List.toSeq)))
    | Check.TYtMap(entries, _) ->
        let pairs = evalYamlEntries env entries
        let seen = System.Collections.Generic.HashSet<string>()

        for (k, _) in pairs do
            if not (seen.Add k) then
                failwith $"yaml: duplicate key '{quoteData k}' (generated at runtime)"

        VUnion("DMap", Some(VSeq(pairs |> List.map (fun (k, v) -> VTuple [ VStr k; v ]) |> List.toSeq)))

and private evalYamlEntries (env: Scope) (entries: Check.TypedYamlTplEntry list) : (string * Value) list =
    entries
    |> List.collect (fun entry ->
        match entry with
        | Check.TYtPair(key, value) ->
            let k =
                match key with
                | Check.TYtKeyLit(s, _) -> s
                | Check.TYtKeySplice te ->
                    match evalIn env te with
                    | VStr s -> s
                    | v -> unreachable $"the checker rejects a non-string key splice: {formatValue v}"

            // a splice value evaluating to None omits the whole entry
            // (the json-option omit, in template form)
            match value with
            | Check.TYtSplice te ->
                match liftYaml (evalIn env te) with
                | None -> []
                | Some node -> [ k, node ]
            | _ -> [ k, evalYamlTpl env value ]
        | Check.TYtForEntries(binder, source, body) ->
            match evalIn env source with
            | VSeq items ->
                items
                |> Seq.collect (fun item ->
                    let bs = bindPattern binder item
                    let env' = bs |> List.fold (fun (m: Scope) (n, v) -> m.Add(n, v)) env
                    evalYamlEntries env' body)
                |> List.ofSeq
            | v -> unreachable $"the checker rejects a non-seq for source: {formatValue v}")

and private evalYamlItems (env: Scope) (items: Check.TypedYamlTplItem list) : Value list =
    items
    |> List.collect (fun item ->
        match item with
        | Check.TYtItem(Check.TYtSplice te) ->
            // a None splice omits its item; a seq splice flattens as items
            match evalIn env te with
            | VUnion("None", None) -> []
            | VSeq inner ->
                inner
                |> Seq.map (fun i -> liftYaml i |> Option.defaultValue (VUnion("DNull", None)))
                |> List.ofSeq
            | v -> liftYaml v |> Option.map List.singleton |> Option.defaultValue []
        | Check.TYtItem t -> [ evalYamlTpl env t ]
        | Check.TYtDropItem(t, _) -> [ VUnion("|ydropitem", Some(evalYamlTpl env t)) ]
        | Check.TYtForItems(binder, source, body) ->
            match evalIn env source with
            | VSeq elems ->
                elems
                |> Seq.collect (fun item ->
                    let bs = bindPattern binder item
                    let env' = bs |> List.fold (fun (m: Scope) (n, v) -> m.Add(n, v)) env
                    evalYamlItems env' body)
                |> List.ofSeq
            | v -> unreachable $"the checker rejects a non-seq for source: {formatValue v}")

// the chain left of a command hop, as specs [D:byte-pipes]: one builder
// for the captured chain and the inherited statement chain
// [D:armed-inherit], so the two cannot drift
and private chainSpecs env (arg: TypedExpr) chead cargs cenvO : Proc.Spec list =
    // the scope snapshot [D:ambient-capture] [D:ambient-capture-within]:
    // a lazy seq escaping a `within` scope still spawns under the scope
    // it was written in; outside any scope nothing is captured
    let snapCwd = Weir.Session.scopedCwd ()

    let snapAmb = Weir.Session.scopedAmbient ()

    let spec h a e2 input : Proc.Spec =
        let overlay = overlayOf env e2

        let prog, argv =
            underPrefix overlay (fun () -> Proc.specProg (progOf env h (Proc.spawnPairs snapAmb overlay)), argvOf env a)

        {
            Proc.Prog = prog
            Proc.Args = argv
            Proc.Env = overlay
            Proc.Input = input
            Proc.Cwd = snapCwd
            Proc.Ambient = snapAmb
        }

    let rec collect (e: TypedExpr) (acc: Proc.Spec list) : TypedExpr option * Proc.Spec list =
        match e.Kind with
        | TECmd(h2, a2, e2) -> None, spec h2 a2 e2 None :: acc
        | TEPipe(l, { Kind = TECmd(h2, a2, e2) }) -> collect l (spec h2 a2 e2 None :: acc)
        | _ -> Some e, acc

    let valueHead, leftSpecs = collect arg []

    let stdin =
        match valueHead with
        | None -> None
        | Some he ->
            match evalIn env he with
            | VSeq items ->
                items
                |> Seq.map (fun v ->
                    match v with
                    | VStr s -> s
                    | v -> unreachable $"the checker rejects non-string stdin: {formatValue v}")
                |> pinnedFeed
                |> Some
            | v -> unreachable $"the checker rejects piping {formatValue v} into a command"

    (match leftSpecs with
     | first :: rest -> { first with Proc.Input = stdin } :: rest
     | [] -> [])
    @ [ spec chead cargs cenvO (if leftSpecs.IsEmpty then stdin else None) ]

and private fieldOf (field: string) (target: Value) : Value =
    match target with
    | VRecord(name, fields) ->
        match recTryGet field fields with
        | Some v -> v
        // reachable only through a value built under an earlier
        // declaration of the type — the REPL replaces a redeclared
        // type by design [D:dup-type-decl]; say so in the author's terms
        | None ->
            failwith
                $"this value has no field '{field}' — it was built under an earlier declaration of '{name}'; build it again after the redeclaration"
    | v -> unreachable $"the checker rejects field access on {formatValue v}"

// memoize-once rule [D:seq-patterns]: a match containing any
// seq pattern views its scrutinee through one cache — arms
// probe the same buffer (never re-pull), rest binds the buffer
// suffix plus the untouched tail, and effects run once in
// total
and private matchView (arms: (Weir.Ast.Pattern * TypedExpr option * TypedExpr) list) (v0: Value) : Value =
    let rec hasSeqPat (p: Weir.Ast.Pattern) =
        match p.PKind with
        | Weir.Ast.PSeqNil
        | Weir.Ast.PCons _
        | Weir.Ast.PSeqList _ -> true
        | Weir.Ast.PTuple ps -> ps |> List.exists hasSeqPat
        | Weir.Ast.PRecord fields -> fields |> List.exists (snd >> hasSeqPat)
        | Weir.Ast.PCase(_, Some a, _) -> hasSeqPat a
        | _ -> false

    match v0 with
    | VSeq items when arms |> List.exists (fun (p, _, _) -> hasSeqPat p) ->
        // a list is read as it is [D:list-type]: nothing to cache, and
        // the rest a cons arm binds stays a list
        if ListView.InMemory items then
            v0
        else
            VSeq(Seq.cache items)
    | _ -> v0

// a sequence result held in memory [D:list-type]
and private inMemoryNow (v: Value) : Value =
    match v with
    | VSeq out when not (ListView.InMemory out) -> VSeq(Seq.toArray out)
    | v -> v

// a row adapter keeps the kind: given a list it reads every row now
and private keepingKind (f: Value) : Value =
    VBuiltin(fun v ->
        match v with
        | VSeq input when ListView.InMemory input -> inMemoryNow (apply f v)
        | v -> apply f v)

and apply (fn: Value) (arg: Value) : Value =
    match fn with
    | VClosure(param, body, closureEnv) ->
        // a call is a boundary for a cut and a REPL ^C [D:repl-interrupt-compute]
        Session.checkCancels ()

        match body.Kind with
        // the outer half of a two-argument function: its value is the inner
        // closure, and nothing in between can raise
        | TELambda(inner, _, innerBody) -> VClosure(inner, innerBody, closureEnv.Add(param, arg))
        // an operator over int expressions answers without a walk; anything
        // else — and any raise — takes the walk below, which places it
        | TEBinOp _ when not Session.debugging ->
            let env = closureEnv.Add(param, arg)
            let quick = tryIntTree env body

            if obj.ReferenceEquals(quick, null) then
                applyWalk env body
            else
                quick
        | _ -> applyWalk (closureEnv.Add(param, arg)) body
    | VClosurePat(pat, body, closureEnv) ->
        Session.checkCancels ()
        let env' = bindInto pat arg closureEnv

        if isNull env' then
            unreachable $"the checker guarantees binder patterns match; got {formatValue arg}"

        applyWalk env' body
    | VBuiltin f ->
        // every builtin call is a pfirst loser's boundary [D:pfirst-join]
        // and a REPL ^C's [D:repl-interrupt-compute]
        Session.checkCancels ()
        f arg
    | v -> unreachable $"the checker rejects application of {formatValue v}"

// an application: callee, then argument, then the call — which runs with
// the callee as the current node, so a raise from the call itself (`fail`,
// a builtin) is reported at the callee's column, not the line's first
// [D:runtime-position-call]
and private callAt (env: Scope) (fn: TypedExpr) (arg: TypedExpr) : Value =
    armCall (fun e t -> evalIn e t) (fun f a -> apply f a) (fun fn -> callPos fn) env fn arg

// a command's lazy lines; `statement`: armed as a statement, output unused
and private forceValue (v: Value) : Value =
    match v with
    | VSeq items -> VSeq(items |> Seq.map forceValue |> Seq.toArray :> seq<Value>)
    | VRecord(n, fields) -> VRecord(n, fields |> List.map (fun (k, x) -> k, forceValue x))
    // a scalar node keeps its identity — the digits/text a read
    // node remembers ride it [D:yaml-node-bigint]
    | VUnion(c, Some p) ->
        let p' = forceValue p

        if obj.ReferenceEquals(p, p') then
            v
        else
            yamlKeepLayout v (VUnion(c, Some p'))
    | VTuple xs -> VTuple(List.map forceValue xs)
    | VMap m -> VMap(Map.map (fun _ x -> forceValue x) m)
    | v -> v

and private orFailValue (env: Scope) (msg: TypedExpr option) (site: TypedExpr) (v: Value) : Value =
    let label =
        msg
        |> Option.map (fun m ->
            match evalIn env m with
            | VStr s -> s
            | other -> unreachable $"the checker types orFail's message as a string, got {formatValue other}")

    let raiseAtSite (text: string) : Value =
        RunPos.Current <- box site
        RunPos.Exact <- true
        failwith text

    match v, label with
    | VUnion(("Ok" | "Some"), Some x), _ -> x
    | VUnion("Error", Some(VStr e)), Some l -> raiseAtSite $"{l}: {quoteData e}"
    | VUnion("Error", Some(VStr e)), None -> raiseAtSite (quoteData e)
    | VUnion("Error", Some e), Some l -> raiseAtSite $"{l}: {interpPiece e}"
    | VUnion("Error", Some e), None -> raiseAtSite (interpPiece e)
    | VUnion("None", None), Some l -> raiseAtSite l
    | VUnion("None", None), None -> raiseAtSite "orFail: no value (None)"
    | other, _ -> unreachable $"the checker types orFail's left side as a Result or an Option, got {formatValue other}"

and private alwaysExit (frame: Session.Frame) (claimAndRun: unit -> unit) (outcome: Result<Value, exn>) : Value =
    match outcome with
    | Ok v ->
        // case 1: a cleanup raise propagates as the scope's raise —
        // unless a signal's hook already claimed the cleanup
        Session.releaseFrame frame claimAndRun
        v
    | Error original ->
        // the cleanup runs weir code while the body's raise unwinds: pin
        // the raise to where it happened first [D:runtime-position]
        (match original with
         | :? ExitRequest -> ()
         | _ ->
             let b = blameFor original

             if isNull b.Node then
                 b.Node <- RunPos.Current
                 b.Exact <- RunPos.Exact)

        (try
            Session.releaseFrame frame claimAndRun
         with
         | :? ExitRequest ->
             // the checker refuses exit inside always; a raise here
             // would swap the original for a code — unreachable
             ()
         | ce ->
             eprintfn
                 "within/always: the cleanup ALSO failed — %s (the original error wins)"
                 (sanitizeIfTty System.Console.IsErrorRedirected ce.Message))

        raise original

and private withinScope
    (env: Scope)
    (kind: WithinKindId)
    (binder: (string * Span) option)
    (targ: TypedExpr option)
    (topts: TypedExpr option)
    : struct (Scope * (unit -> unit)) =
    let argOf = withinArg targ
    let binderOf = withinBinder binder

    match kind with
    | WithinLock ->
        // the run-time half of plan's refusal [D:plan-unrecorded-writes]:
        // a lock reached through a helper's parameter is one the checker
        // cannot name
        if PlanMode.active () then
            failwith
                "'within lock' is refused inside 'plan' — it creates the lock file and takes the lock for real, and a dry run changes nothing; take the lock outside the plan, around it and its apply"

        // advisory file lock [D:within-lock]: an explicit flock(2) on
        // POSIX [D:lock-advisory] (per-open-file-description, so pmap
        // arms exclude each other; interoperates with flock(1))
        // and native share modes on Windows. Blocking by default,
        // timeout= bounds the wait; the kernel releases on any
        // death, kill -9 included — the one kind whose guarantee
        // survives the hard-exit carve-out. Advisory only: a
        // non-cooperating process ignores it.
        let path =
            match evalIn env (argOf "lock") with
            | VStr s -> s
            | v -> unreachable $"the checker rejects a lock path of {formatValue v}"

        if path = "" then
            failwith "within lock: the lock path is empty — name a lock file"

        let resolved = Session.resolveFs path

        if System.IO.Directory.Exists resolved then
            failwith
                $"within lock: {quoteData resolved} is a directory — the lock is a file (e.g. {quoteData resolved}/.lock)"

        let timeoutMs =
            topts
            |> Option.map (fun o ->
                match evalIn env o with
                | VDur ms when ms < 0L ->
                    failwith $"within lock: timeout must not be negative, got {formatDuration ms}"
                | VDur ms -> ms
                | v -> unreachable $"the checker rejects a lock timeout of {formatValue v}")

        let sw = System.Diagnostics.Stopwatch.StartNew()

        let rec acquire () =
            match
                (try
                    Some(
                        new System.IO.FileStream(
                            resolved,
                            System.IO.FileMode.OpenOrCreate,
                            System.IO.FileAccess.ReadWrite,
                            System.IO.FileShare.None
                        )
                    )
                 with
                 // DirectoryNotFound is an IOException — a missing
                 // parent must fail immediately, not spin as "held
                 // elsewhere"
                 | :? System.IO.DirectoryNotFoundException ->
                     failwith
                         $"within lock: no such directory for {quoteData resolved} — the lock file's parent must exist"
                 | :? System.UnauthorizedAccessException ->
                     failwith $"within lock: cannot open {quoteData resolved}: permission denied"
                 | :? System.IO.IOException -> None)
                // POSIX: the lock is an explicit flock — .NET's own is
                // disabled for weir [D:lock-advisory]
                |> Option.filter (fun fs ->
                    System.OperatingSystem.IsWindows()
                    || Session.tryFlockExclusive fs
                    || (fs.Dispose()
                        false))
            with
            | Some fs -> fs
            | None ->
                match timeoutMs with
                | Some ms when sw.ElapsedMilliseconds >= ms ->
                    failwith
                        $"within lock: timed out after {formatDuration ms} waiting for {quoteData resolved} (held elsewhere)"
                | _ ->
                    Session.sleepInterruptible (System.TimeSpan.FromMilliseconds 25.0)
                    acquire ()

        let fs = acquire ()
        struct (env, fs.Dispose)
    | WithinCd ->
        // cd consumes a path [D:within-scopes]: resolved against
        // the current cwd (so nested relative scopes compose),
        // verified before the block runs, restored on every
        // managed exit
        let path =
            match evalIn env (argOf "cd") with
            | VStr s -> s
            | v -> unreachable $"the checker rejects a cd path of {formatValue v}"

        let resolved = Session.resolve path

        if not (System.IO.Directory.Exists resolved) then
            failwith $"within cd: no such directory: {quoteData resolved}"

        // a directory no child could start in is refused here, before
        // the block runs [D:cwd-start-failure]
        if (Proc.cwdRefusal resolved).IsSome then
            failwith $"within cd: permission denied: {quoteData resolved} — the directory cannot be entered"

        let saved = Session.Cwd()
        Session.setCwd resolved
        Session.enterWithinCd ()

        let restore () =
            Session.exitWithinCd ()
            Session.setCwd saved

        struct (env, restore)
    | WithinEnv ->
        // env pushes an ambient overlay that child spawns see;
        // weir's own Env.load is untouched [D:within-scopes]
        Session.pushEnvOverlay (envPairsOf "within env" (evalIn env (argOf "env")))
        struct (env, Session.popEnvOverlay)
    | WithinProc ->
        // the scoped process [D:scoped-procs]: spawn with both
        // streams spilling, bind the handle, and at every exit —
        // normal and raise alike — tree-kill and reap. The scope
        // is the lifetime; the exit hook is the hard-exit
        // backstop.
        let binderName = binderOf "proc"

        let prog, argv, overlay =
            match (argOf "proc").Kind with
            | TECmd(h, args, cenvO) ->
                let overlay = overlayOf env cenvO

                let prog, argv =
                    underPrefix overlay (fun () -> progOf env h (Proc.spawnPairs None overlay), argvOf env args)

                prog, argv, overlay
            | _ -> unreachable "the parser guarantees a command in the proc slot"

        let spill =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"weir-proc-{System.Guid.NewGuid():N}")

        // created and registered inside the spawn gate, so no spill dir
        // appears after the teardown kill; removed when the start
        // refuses [D:teardown-stops-arms]. Its files too: the pumps only
        // open them, so a hard exit's sweep deletes a tree nothing adds
        // to [D:hard-exit]
        let outPath = System.IO.Path.Combine(spill, "out.log")
        let errPath = System.IO.Path.Combine(spill, "err.log")

        Session.gatedSpawn (fun () ->
            Session.createRegisteredDir spill
            Session.createPrivateFile outPath
            Session.createPrivateFile errPath)

        let p, drain =
            try
                Proc.startSpilled overlay (Proc.specProg prog) argv outPath errPath
            with _ ->
                deleteTreeQuiet spill
                Session.deregisterTmpDir spill
                reraise ()

        Session.registerProc p

        let handle = {
            Proc = p
            OutPath = outPath
            ErrPath = errPath
            SpillDir = spill
            Drain = drain
        }

        let release () =
            Proc.stopTree p
            Session.deregisterProc p
            // pumps settle before the spill dir goes (Windows would
            // refuse the delete under a live write handle)
            drain ()
            deleteTreeQuiet spill
            Session.deregisterTmpDir spill

        struct (env.Add(binderName, (VProc handle)), release)
    | WithinTmp ->
        // kind tmp [D:within-scopes]: a fresh unique directory,
        // bound as the binder for the block; removed on every
        // exit, normal and raise alike (the raise path is the
        // important guarantee).
        let binderName = binderOf "tmp"

        let dir =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"weir-tmp-{System.Guid.NewGuid():N}")

        // the exit hook's backstop registration [D:exit-hook]: a hard
        // exit (pfirst exit-race, Ctrl-C) sweeps what this finally
        // could not; the clean path deregisters and the hook is idle
        Session.createRegisteredDir dir
        // opened inside a plan: a captured op under it is refused
        // [D:plan-within-tmp]
        PlanMode.noteTmp dir

        // a directory that is gone is fine; one that could not be
        // removed is an error naming it [D:within-tmp-cleanup-error]
        let release () =
            let failure =
                try
                    System.IO.Directory.Delete(dir, true)
                    None
                with
                | :? System.IO.DirectoryNotFoundException -> None
                | _ when not (System.IO.Directory.Exists dir) -> None
                | :? System.UnauthorizedAccessException ->
                    Some $"within tmp: permission denied: {quoteData dir} — the directory could not be removed"
                | e -> Some $"within tmp: cannot remove {quoteData dir} — {quoteData e.Message}"

            Session.deregisterTmpDir dir
            failure |> Option.iter failwith

        struct (env.Add(binderName, (VStr dir)), release)
    | _ -> unreachable "withinScope takes the lock, cd, env, proc and tmp kinds"

and private retryCtl
    (env: Scope)
    (kind: LoopKind)
    (optsE: TypedExpr)
    (watchE: TypedExpr option)
    (until: ((string * Span) * TypedExpr) option)
    : RetryCtl =
    let isPoll = kind = LoopPoll
    let head = loopHead kind

    let watched =
        watchE
        |> Option.map (fun w ->
            match evalIn env w with
            | VProc h -> h
            | v -> unreachable $"the checker rejects a watch of {formatValue v}")

    // the watched child dying is itself the answer [D:scoped-procs]:
    // fail immediately with its own output, never a blind timeout
    let watchCheck (sw: System.Diagnostics.Stopwatch) =
        match watched with
        | Some h when
            (try
                h.Proc.HasExited
             with _ ->
                 true)
            ->
            // elapsed is the poll's own clock — Process.StartTime
            // throws on an exited child, and the wait's duration
            // is the number the reader wants anyway
            failwith (
                $"poll: watched process (pid {h.Proc.Id}) exited with code {h.Proc.ExitCode} "
                + $"after {formatDuration sw.ElapsedMilliseconds}"
                + procTailLine h
            )
        | _ -> ()

    let fields =
        match evalIn env optsE with
        | VRecord(_, fs) -> fs
        | v -> unreachable $"the checker rejects '{head}' options of {formatValue v}"

    let dur name =
        match recGet name fields with
        | VDur ms -> ms
        | v -> unreachable $"the checker rejects a {name} of {formatValue v}"

    // the two bounds [D:retry-poll]: retry counts attempts (with
    // an optional total-time ceiling), poll counts time — an
    // unbounded loop is unrepresentable rather than refused
    let attempts, delayMs, timeoutMs =
        if isPoll then
            System.Int32.MaxValue, dur "interval", Some(dur "timeout")
        else
            (match recGet "attempts" fields with
             | VInt n -> toIntArg head Amount n
             | v -> unreachable $"the checker rejects attempts of {formatValue v}"),
            dur "interval",
            (match recGet "timeout" fields with
             | VUnion("Some", Some(VDur t)) -> Some t
             | _ -> None)

    if not isPoll && attempts < 1 then
        failwith $"{head}: attempts must be at least 1, got {attempts}"

    if delayMs < 0L then
        failwith $"{head}: a negative interval ({formatDuration delayMs})"

    // poll is bounded by time alone, so a zero interval re-runs the
    // body in a busy loop until the timeout — refused like timeout=0s
    // [D:retry-poll]; retry's attempts bound it, so interval=0ms stays
    if isPoll && delayMs = 0L then
        failwith "poll: interval must be positive, got 0ms — a zero interval re-runs the body in a busy loop"

    match timeoutMs with
    | Some t when t <= 0L -> failwith $"{head}: timeout must be positive, got {formatDuration t}"
    | _ -> ()

    let sw = System.Diagnostics.Stopwatch.StartNew()
    // the wait is cancellable from the start [D:retry-poll]: the
    // timeout ceiling cancels a pending delay instead of waiting
    // it out; an external token can join the source later
    let cts = new System.Threading.CancellationTokenSource()

    // .NET timers take at most Int32.MaxValue ms; a longer ceiling is
    // the stopwatch's, enforced by the wait's slices — every valid
    // Duration is honoured, as Duration.sleep honours it [D:duration]
    let maxSliceMs = int64 System.Int32.MaxValue - 1L

    match timeoutMs with
    | Some t when t <= maxSliceMs -> cts.CancelAfter(System.TimeSpan.FromTicks(t * System.TimeSpan.TicksPerMillisecond))
    | _ -> ()

    let pastDeadline () =
        match timeoutMs with
        | Some t -> sw.ElapsedMilliseconds >= t
        | None -> false

    let slice (left: int64) =
        let budget =
            match timeoutMs with
            | Some t -> t - sw.ElapsedMilliseconds
            | None -> System.Int64.MaxValue

        if budget <= 0L then
            0L
        else
            min left (min budget maxSliceMs)

    // the delay in timer-sized slices, each bounded by what is left of
    // the timeout — true when the timeout ended the wait
    let waitDelay () =
        let mutable left = delayMs
        let mutable cancelled = false

        while left > 0L && not cancelled do
            let s = slice left

            if s <= 0L then
                cancelled <- true
            else
                cancelled <-
                    Session.waitOrCancel (System.TimeSpan.FromTicks(s * System.TimeSpan.TicksPerMillisecond)) cts.Token

                left <- left - s

        cancelled

    let predicate (v: Value) =
        match until with
        | Some((b, _), pred) ->
            match evalIn (env.Add(b, v)) pred with
            | VBool ok -> ok
            | pv -> unreachable $"the checker rejects a predicate of {formatValue pv}"
        | None ->
            match v with
            | VBool ok -> ok
            | pv -> unreachable $"the checker rejects a {head} body of {formatValue pv}"

    let exhausted (n: int) =
        if isPoll then
            // the watched state rides the exhaustion message
            // [D:scoped-procs]: an up-but-never-ready child is
            // named as such (only poll can reach this message —
            // the reason watch is a key, not a wrapper)
            let watchedNote =
                match watched with
                | Some h -> $"; watched process (pid {h.Proc.Id}) still running{procTailLine h}"
                | None -> ""

            failwith $"poll: timed out after {formatDuration sw.ElapsedMilliseconds} ({n} attempt(s)){watchedNote}"
        elif n >= attempts then
            failwith $"retry: exhausted {attempts} attempt(s) over {formatDuration sw.ElapsedMilliseconds}"
        else
            // the timeout ended it: the attempts actually made
            failwith
                $"retry: timed out after {formatDuration sw.ElapsedMilliseconds} ({n} attempt(s) made of {attempts} allowed)"

    {
        Before = (fun () -> watchCheck sw)
        Predicate = predicate
        Verdict =
            (fun pv ->
                match pv with
                | VBool ok -> ok
                | pv -> unreachable $"the checker rejects a predicate of {formatValue pv}")
        Yields = until.IsSome
        Attempts = attempts
        DelayMs = delayMs
        Expired = (fun () -> cts.IsCancellationRequested || pastDeadline ())
        Exhausted = exhausted
        WaitLabel = $"{head}: waiting {formatDuration delayMs}"
        WaitDelay = waitDelay
        Slice = slice
        Cts = cts
    }

and private chainSeq (statement: bool) (node: obj) (specs: Proc.Spec list) : Value =
    let lines =
        if statement then
            Proc.chainStatementLinesOf
        else
            Proc.chainLinesOf

    // the chain takes the blame wherever it is read [D:chain-blame],
    // as a lone command does
    let blocking = Seq.delay (fun () -> lines specs) |> Seq.map VStr |> blameOn node

    if Session.pipesSuspend && not specs.IsEmpty then
        VSeq(CommandSeq(blocking, statement, specs, node))
    else
        VSeq blocking

// the ceiling checked per piece, so the refusal is weir's
// [D:int-narrowing] and names the size reached
and private interpAppend (sb: System.Text.StringBuilder) (piece: string) : unit =
    let chars = int64 sb.Length + int64 piece.Length

    if chars > maxStrLen then
        failwith (strTooLarge "string interpolation" chars)

    sb.Append piece |> ignore

// a hole renders what show renders [D:interp-show]; a bare string stays
// raw (the value, not its quoted form)
and private interpPiece (v: Value) : string =
    match v with
    | VStr str -> str
    | v -> formatValue v

and private serveScope
    (env: Scope)
    (binder: (string * Span) option)
    (targ: TypedExpr option)
    (topts: TypedExpr option)
    (body: TypedExpr)
    : struct (Scope * Session.Node * Session.Node * Session.Frame * (unit -> unit)) =
    let argOf = withinArg targ
    let binderOf = withinBinder binder

    // a server reached through a value the check could not name — a
    // record's function, an imported helper [D:plan-proc-runtime-guard]:
    // its handlers run on the server's threads, outside the capture
    if Session.planGuardActive () then
        failwith
            "'within serve' is refused inside 'plan' — its handlers run on the server's own threads, where the plan cannot capture what they change; open the server outside the plan"

    // the scoped listener [D:http-serve]: open the socket,
    // serve on a pool of handler threads (the maxConcurrent
    // ceiling, as pmapWith bounds it), bind the handle, run
    // the body, and at every exit — normal, raise,
    // SIGINT/SIGTERM — close the listener so the port frees.
    // The signal path rides the same registerAlways backstop
    // the bare within/always uses.
    let binderName = binderOf "serve"

    let cfg =
        match evalIn env (argOf "serve") with
        | VRecord(_, f) -> f
        | v -> unreachable $"the checker rejects a serve config of {formatValue v}"

    // the port is optional [D:serve-port-option]: None picks a
    // free one (Server.port reports it); Some n is checked here,
    // before the socket, in the config's own words
    let port =
        match recGet "port" cfg with
        | VUnion("None", None) -> None
        | VUnion("Some", Some(VInt n)) ->
            if n < 1L || n > 65535L then
                failwith $"serve: port is 1 to 65535 (None picks a free port), got {n}"

            Some(toIntArg "serve port" Amount n)
        | v -> unreachable $"serve port {formatValue v}"

    let maxConcurrent =
        match recGet "maxConcurrent" cfg with
        | VInt n -> toIntArg "serve maxConcurrent" Amount n
        | v -> unreachable $"serve maxConcurrent {formatValue v}"

    if maxConcurrent < 1 then
        failwith $"serve: maxConcurrent is at least 1, got {maxConcurrent}"

    // where to listen [D:serve-bind]: the two words or an IP literal,
    // checked here, before the socket, in the config's own words
    let bind =
        match recGet "bind" cfg with
        | VUnion("ServerBind", Some(VStr s)) ->
            match Serve.bindOf s with
            | Some b -> b
            | None -> unreachable $"a ServerBind holds {quoteData s}"
        | v -> unreachable $"serve bind {formatValue v}"

    // the waiting line's bound [D:serve-queue]: past it, 503
    let maxQueued =
        match recGet "maxQueued" cfg with
        | VInt n -> toIntArg "serve maxQueued" Amount n
        | v -> unreachable $"serve maxQueued {formatValue v}"

    if maxQueued < 1 then
        failwith $"serve: maxQueued is at least 1, got {maxQueued}"

    // the request-body read timeout [D:serve-body-timeout]: a
    // slow client dribbling the body cannot park a handler
    // slot forever
    let bodyTimeoutMs =
        match recGet "bodyTimeout" cfg with
        | VDur ms -> toIntArg "serve bodyTimeout (ms)" Amount ms
        | v -> unreachable $"serve bodyTimeout {formatValue v}"

    if bodyTimeoutMs < 1 then
        failwith $"serve: bodyTimeout is at least 1ms, got {bodyTimeoutMs}ms"

    // the request-body size bound [D:serve-max-body]: 413 past it
    let maxBody =
        match recGet "maxBody" cfg with
        | VSize b -> b
        | v -> unreachable $"serve maxBody {formatValue v}"

    if maxBody < 0L then
        failwith $"serve: maxBody cannot be negative, got {formatSize maxBody}"

    // the handler closure, read once at scope entry: the config's
    // field [D:serve-defaults]
    let handler = recGet "handler" cfg

    // request primitives -> the HttpServerRequest Value the handler sees
    let requestValue (r: Serve.SReq) : Value =
        // HttpMethod is open-world inbound [D:serve-method]:
        // the listed verbs read as themselves (QUERY included
        // — a case the shared client↔server family already
        // has), and a well-formed but unlisted verb reads as
        // `Other v` so the handler can route on it and answer
        // 405 by choice, never misreported as Get. A malformed
        // token never reaches here (refused with 400 at the
        // boundary before the handler).
        let methodValue =
            match r.Method.ToUpperInvariant() with
            | "GET" -> VUnion("Get", None)
            | "POST" -> VUnion("Post", None)
            | "PUT" -> VUnion("Put", None)
            | "DELETE" -> VUnion("Delete", None)
            | "PATCH" -> VUnion("Patch", None)
            | "HEAD" -> VUnion("Head", None)
            | "OPTIONS" -> VUnion("Options", None)
            | "QUERY" -> VUnion("Query", None)
            | _ -> VUnion("Other", Some(VStr r.Method))

        VRecord(
            "HttpServerRequest",
            [
                "method", methodValue
                "path", VStr r.Path
                "query", VStr r.Query
                "headers", VSeq(r.Headers |> List.map (fun (k, v) -> VTuple [ VStr k; VStr v ]))
                "body", VStr r.Body
            ]
        )

    let asString v =
        match v with
        | VStr s -> s
        | other -> formatValue other

    // one stream element as its (id, data). An id is one line
    // [D:serve-event-id] — a break would forge a field, a NUL makes a
    // browser drop it
    let eventOf (events: bool) (v: Value) : string * string =
        if not events then
            // one element is one line [D:reply-lines]: a break inside it
            // would be a second line the reader cannot tell from a real one
            let line = asString v

            if line.IndexOfAny [| '\r'; '\n' |] >= 0 then
                failwith $"a line sent by Reply.lines is one line, got \"{excerpt line}\""

            "", line
        else
            match v with
            | VRecord(_, ef) ->
                let id = asString (recGet "id" ef)

                if id.IndexOfAny [| '\r'; '\n'; '\u0000' |] >= 0 then
                    failwith $"an event id is one line, got \"{quoteData id}\""

                id, asString (recGet "data" ef)
            | v -> unreachable $"the checker rejects an event of {formatValue v}"

    // the handler's HttpServerResponse Value -> response
    // primitives, and a Stream body apart: it stays the lazy seq<Value>
    // the handler's flow pulls element by element (the incremental
    // rule), with whether its elements carry ids [D:serve-stream-suspends]
    let responseOf (v: Value) : Serve.SResp * (seq<Value> * bool) option =
        match v with
        | VRecord("HttpServerResponse", f) ->
            let mutable stream = None

            let status =
                match recGet "status" f with
                | VInt n -> toIntArg "serve status" Amount n
                | bad -> unreachable $"serve status {formatValue bad}"

            let headers =
                match recGet "headers" f with
                | VSeq items -> [
                    for it in items do
                        match it with
                        | VTuple [ VStr k; VStr hv ] -> k, hv
                        | _ -> ()
                  ]
                | _ -> []

            // refuse a response header carrying CR/LF/NUL
            // [D:http-header-bytes]: the serve face of F3 — a
            // handler-returned header cannot forge a second one
            // on the wire (nor be silently dropped, F11's
            // shape). The located message is surfaced to the
            // script through the stream-error channel, and the
            // response is refused without the injecting header
            // (the accept loop 500s it).
            Http.refuseHeaderInjection "response header" (fun m -> raise (Serve.ResponseHeaderRefused m)) headers

            let body =
                match recGet "body" f with
                | VUnion("NoBody", None) -> Serve.RNoBody
                | VUnion("Text", Some(VStr s)) -> Serve.RText s
                | VUnion("RawJson", Some(VSeq lines)) -> Serve.RJson(lines |> Seq.map asString |> String.concat "\n")
                // the lazy body [D:http-serve]: kept a seq, pulled and
                // flushed an element at a time — a slow producer streams
                // incrementally; plain lines [D:reply-lines]
                | VUnion("Lines", Some(VSeq lines)) ->
                    stream <- Some(lines, false)
                    Serve.RLines
                // events that carry their id [D:serve-event-id]: a client
                // that reconnects sends the last one back as Last-Event-ID
                | VUnion("Events", Some(VSeq events)) ->
                    stream <- Some(events, true)
                    Serve.RStream Seq.empty
                // the urlencoded write [D:http-dx] — encoded by the
                // same shared escaper as the client send path
                | VUnion("Form", Some(VSeq pairs)) ->
                    pairs
                    |> Seq.map (fun it ->
                        match it with
                        | VTuple [ VStr k; VStr v ] -> k, v
                        | bad -> unreachable $"serve form pair {formatValue bad}")
                    |> Http.formUrlEncode
                    |> Serve.RForm
                | bad -> unreachable $"serve body {formatValue bad}"

            {
                Status = status
                Headers = headers
                Body = body
            },
            stream
        | bad -> unreachable $"the checker rejects a serve response of {formatValue bad}"

    let handle =
        Serve.start bind (defaultArg port 0) {
            BodyTimeoutMs = bodyTimeoutMs
            MaxBody = maxBody
            MaxQueued = maxQueued
        }

    // the scope-close drain [D:serve-drain]: in-flight handlers get
    // this long, together, to finish their responses
    let drainMs = 2000

    // a live scope for the terminal-^C rule [D:sigint-live-scopes];
    // a signal unwinds the flow through the close below, and the
    // kernel closes the socket at any death [D:http-serve]
    let hooked = Session.registerAlways ()

    // the handler concurrency ceiling [D:http-serve]: N in
    // flight, excess queues — pmapWith's bound, via a
    // SemaphoreSlim here. Never disposed [D:serve-drain]: a
    // handler outliving the scope still releases its slot.
    let gate = new System.Threading.SemaphoreSlim(maxConcurrent, maxConcurrent)
    let closing = new System.Threading.CancellationTokenSource()
    let parentCwd = Session.Cwd()
    let parentEnv = Session.envOverlay ()
    // each running handler with its node [D:serve-cut]
    let inflight =
        System.Collections.Concurrent.ConcurrentDictionary<Session.Node, System.Threading.Tasks.Task>()

    // the scope's node [D:scope-tree]: the body runs in it, each
    // handler in a node under it
    let home = Session.currentNode ()
    let serveNode = Session.openNode home Session.NodeKind.Serve

    // a handler failure the client sees as a 500 is recorded for
    // the script too [D:serve-handler-errors], on the stream-error
    // channel the header refusals already use
    let recordHandlerError (req: Serve.SReq option) (msg: string) =
        let where =
            match req with
            | Some r -> $" on {Serve.quotedForError r.Method} {Serve.quotedForError r.Path}"
            | None -> ""

        Serve.recordStreamError handle $"serve handler{where} failed: {msg}"

    let answer (ctx: Serve.SCtx) (status: int) (text: string) =
        Serve.writeResponse
            ctx
            {
                Status = status
                Headers = []
                Body = Serve.RText text
            }
            ignore

    let answerQuiet (ctx: Serve.SCtx) (status: int) (text: string) =
        try
            answer ctx status text
        with _ ->
            ()

    let internalError ctx = answerQuiet ctx 500 "internal error"

    // a stream body pulled on the handler's flow [D:serve-stream-suspends]:
    // a producer that waits — a sleep, a command's next line — holds no
    // thread meanwhile. The pull (producer) and the write (client) are
    // separated so their failures do not conflate [D:serve-stream]: a
    // producer raise is the script's own error (truncate + report); a
    // client gone ends the stream quietly [D:serve-stream-cut]
    let pullStream
        (flow: Flow)
        (out: Serve.StreamOut)
        (items: seq<Value>)
        (events: bool)
        : System.Threading.Tasks.Task<bool> =
        Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
            let e = items.GetEnumerator()

            let pull =
                match e with
                | :? ISuspPull as p -> p
                | _ -> null

            let mutable go = true
            let mutable failed: string = null

            try
                while go do
                    if out.Gone() then
                        go <- false
                    else
                        let mutable more = false
                        let mutable id = ""
                        let mutable data = ""

                        try
                            if isNull pull then
                                more <- e.MoveNext()
                            elif pull.TryNext() then
                                more <- true
                            else
                                let waited = awaitFrame flow (pull.NextAsync flow)
                                more <- waited

                            if more then
                                let i, d = eventOf events e.Current
                                id <- i
                                data <- d
                        with
                        // the handler's own cut [D:serve-cut]: a signal, the
                        // scope's close or the client leaving — no producer
                        // failure to record; the connection is abandoned where
                        // the handler's cut is
                        | :? Session.Cancelled
                        | :? Session.Interrupted -> reraise ()
                        | ex ->
                            more <- false

                            if not (out.Gone()) then
                                failed <- ex.Message

                        // client gone or scope closed: end enumeration
                        if not more || not (out.Write id data) || out.Gone() then
                            go <- false
            finally
                e.Dispose()

            if isNull failed then out.End() else out.Fail failed
            true
        )

    // one request as a flow of its own. Past the drain a handler still
    // running is cut at its next effect boundary [D:serve-cut]: the
    // scope's flow token (the pfirst loser's mechanism) and the
    // request's node, whose children die with the cut
    let runHandler
        (ctx: Serve.SCtx)
        (node: Session.Node)
        (ended: System.Threading.Tasks.TaskCompletionSource<bool>)
        : System.Threading.Tasks.Task<bool> =
        Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
            let mutable seen = None
            let mutable slotHeld = true
            let flow = Flow()
            RunPos.Current <- null
            RunPos.Exact <- false

            try
                Session.setCurrentNode node
                // fork the session like a pmap arm — the
                // handler sees the scope's cwd, worker-local
                Session.enterWorker parentCwd parentEnv

                try
                    // the body was read before the slot
                    // [D:serve-body-timeout]: a slow body
                    // arrives here as its 408 signal
                    let req = Serve.readRequest ctx
                    seen <- Some req

                    // a malformed method token is refused
                    // at the boundary [D:serve-method]:
                    // 400 before the handler, the same
                    // byte-class refusal Bundle C's
                    // guard performs
                    if not (Serve.methodTokenOk req.Method) then
                        answer ctx 400 "malformed request method"
                    else
                        let hv = awaitFrame flow (applyAsync flow handler (requestValue req))
                        let resp, stream = responseOf hv

                        // a stream whose client has left is cut where it
                        // waits [D:serve-stream-cut]: the write loop only
                        // sees a gone client when it writes, and a
                        // producer with nothing to say never writes
                        use _gone =
                            match stream with
                            | Some _ ->
                                Serve.onClientGone ctx (fun () ->
                                    Session.cutNode node 1 Session.CutReason.ServeCut true)
                            | None -> null

                        // a Stream producer raising mid-body
                        // goes through the designated
                        // channel [D:serve-stream]: record
                        // it on the handle, do not raise
                        match stream with
                        | None -> Serve.writeResponse ctx resp (Serve.recordStreamError handle)
                        | Some(items, events) ->
                            match Serve.beginResponse ctx resp (Serve.recordStreamError handle) with
                            | None -> ()
                            | Some out ->
                                // an open stream is not a request in
                                // flight [D:serve-stream-slot]: its slot
                                // goes back once the handler has answered
                                gate.Release() |> ignore
                                slotHeld <- false
                                let _ended = awaitFrame flow (pullStream flow out items events)
                                ()
                with
                | Serve.BodyReadTimeout ->
                    // the client dribbled its body past the
                    // bound [D:serve-body-timeout] — refuse
                    // rather than park unboundedly
                    answerQuiet ctx 408 "request body read timed out"
                | Serve.BodyTooLarge ->
                    // past maxBody [D:serve-max-body]: the
                    // rest of the body is never read, so the
                    // connection closes after the 413
                    answerQuiet ctx 413 $"request body exceeds maxBody ({formatSize maxBody})"
                | Serve.BodyCharsetUnknown cs ->
                    // a body in a charset weir cannot decode
                    // [D:serve-charset]: refused before the
                    // handler, never decoded as UTF-8
                    answerQuiet
                        ctx
                        415
                        $"request body charset '{cs}' is not one weir decodes — utf-8, utf-16, utf-32, us-ascii or iso-8859-1"
                | Serve.ResponseHeaderRefused msg ->
                    // a handler returned a header carrying
                    // CR/LF/NUL [D:http-header-bytes] or one
                    // the wire cannot carry
                    // [D:http-header-unsendable]: refuse
                    // the response without the offending
                    // header (never a silent drop) — a 500
                    // to the client, and the located message
                    // to the script via the stream-error
                    // channel so the author learns which
                    // header and byte the handler bug carried
                    Serve.recordStreamError handle msg
                    internalError ctx
                | Serve.ResponseStatusRefused n ->
                    recordHandlerError seen $"status {n} is not an HTTP status (100 to 999)"
                    internalError ctx
                // cut by a signal or the scope's close [D:serve-cut]: the
                // connection closes unanswered — never Kestrel's default 200
                // for a delegate that returns with nothing written
                | :? Session.Cancelled -> Serve.abandon ctx
                // `exit n` in a handler stops the scope [D:serve-handler-exit]:
                // no new request, the other handlers and the body cut
                // (their children killed, their cleanups whole), the
                // scope closes, then the exit; this connection closes
                // unanswered
                | :? ExitRequest as e ->
                    System.Threading.Interlocked.CompareExchange(&serveNode.Exit, (e :> exn), null)
                    |> ignore

                    Session.cutNode serveNode 1 Session.CutReason.HandlerExit true
                    Serve.abandon ctx
                // a REPL ^C passes through as `exit` does [D:repl-interrupt]:
                // the evaluation ends, the connection closes unanswered
                | :? Session.Interrupted -> Serve.abandon ctx
                | ex ->
                    // a handler raise is a 500 — the server
                    // survives one bad request, and the
                    // script hears of it
                    recordHandlerError seen ex.Message
                    internalError ctx
            finally
                Serve.finish ctx
                Session.exitWorker ()

                if slotHeld then
                    gate.Release() |> ignore

                inflight.TryRemove node |> ignore
                Session.setCurrentNode null
                Session.closeNode node
                ended.TrySetResult true |> ignore

            true
        )

    // the accept loop on its own thread: it takes a slot, then
    // blocks in accept until a request is parked or stop() closes
    // the queue (accept then yields None and the loop ends) — a
    // slot is held before a request is dequeued, so nothing waits
    // dequeued while the scope closes [D:serve-drain]. Each request
    // runs the handler as a flow of its own.
    let acceptLoop () =
        let rec go () =
            let slot =
                try
                    gate.Wait closing.Token
                    true
                with _ ->
                    false

            if slot then
                match Serve.accept handle with
                | None -> gate.Release() |> ignore // the server closed — shut down
                // a handler's `exit n` stopped the scope: no new
                // request runs [D:serve-handler-exit]
                | Some ctx when Session.isCut serveNode ->
                    Serve.abandon ctx
                    Serve.finish ctx
                    gate.Release() |> ignore
                    go ()
                | Some ctx ->
                    let node = Session.openNode serveNode Session.NodeKind.Handler

                    let ended =
                        System.Threading.Tasks.TaskCompletionSource<bool>(
                            System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously
                        )

                    inflight[node] <- ended.Task
                    Session.startFlow (fun () -> runHandler ctx node ended) |> ignore
                    go ()

        go ()

    let loopThread = System.Threading.Thread(System.Threading.ThreadStart acceptLoop)

    loopThread.IsBackground <- true
    loopThread.Start()

    // close the server — frees the port, drops queued requests,
    // gives in-flight handlers the drain together; idempotent
    // [D:serve-drain]. A signal landing meanwhile holds the
    // backstop [D:serve-drain-signal]
    let release () =
        Session.closingScope (fun () ->
            Serve.stop handle drainMs
            closing.Cancel()
            Session.deregisterAlways hooked |> ignore
            loopThread.Join 500 |> ignore

            // a handler still running past the drain is cut at its next
            // effect boundary and joined whole, its `always` cleanup
            // included, so none of its effects lands after the scope
            // [D:serve-cut] [D:serve-cut-joins-cleanup]; its writes are
            // dropped and its result discarded, never raised
            // [D:serve-drain]. Pure compute holds the join, as a pfirst
            // loser's does
            for kv in inflight do
                Session.cutNode kv.Key 1 Session.CutReason.ServeCut true

            for kv in inflight do
                Session.joinTask kv.Value

            Session.closeNode serveNode)

    let frame = Session.pushFrame release

    // a server held with no block says where it listens
    // [D:serve-defaults]; a written block is the opt-out
    let rec heldWithNoBlock (b: TypedExpr) =
        match b.Kind with
        | TEHold { Kind = TEUnit; Span = sp } -> sp.Start = sp.End
        | TEAlways(inner, _) -> heldWithNoBlock inner
        | _ -> false

    if heldWithNoBlock body then
        System.Console.Error.WriteLine $"serving on http://{Serve.bindText bind}:{handle.Port} — Ctrl+C to stop"

    struct (env.Add(binderName, (VServer handle)), serveNode, home, frame, release)

and private commandSpec
    (env: Scope)
    (head: Check.TCmdHead)
    (args: TypedExpr list)
    (cenvO: TypedExpr option)
    : Proc.Spec =
    // only the enclosing `within` scopes are captured
    // [D:ambient-capture-within]
    let overlay = overlayOf env cenvO
    let ambient = Weir.Session.scopedAmbient ()

    let prog, argv =
        underPrefix overlay (fun () ->
            let argv = argvOf env args
            Proc.specProg (progOf env head (Proc.spawnPairs ambient overlay)), argv)

    {
        Prog = prog
        Args = argv
        Env = overlay
        Input = None
        Cwd = Weir.Session.scopedCwd ()
        Ambient = ambient
    }

and private commandLines
    (statement: bool)
    (env: Scope)
    (te: TypedExpr)
    (head: Check.TCmdHead)
    (args: TypedExpr list)
    (cenvO: TypedExpr option)
    : Value =
    let spec = commandSpec env head args cenvO
    let lines = if statement then Proc.statementLinesOf else Proc.linesOf

    // the command takes the blame wherever it is read [D:runtime-position]
    let blocking = Seq.delay (fun () -> lines spec) |> Seq.map VStr |> blameOn (box te)

    if Session.pipesSuspend then
        VSeq(CommandSeq(blocking, statement, [ spec ], box te))
    else
        VSeq blocking

and private callPos (fn: TypedExpr) : unit =

    // a reifier's call is its command's: blamed at the command, whose
    // program is the reifier's first argument
    let rec reifiedCmd (e: TypedExpr) =
        match e.Kind with
        | TEApp({ Kind = TEVar v }, first) when v.StartsWith '|' && (Ast.reifierOfVar v).IsSome -> Some first
        | TEApp(g, _) -> reifiedCmd g
        | _ -> None

    let at = reifiedCmd fn |> Option.defaultValue fn

    if at.Span.Start.Col >= 1 then
        RunPos.Current <- box at
        RunPos.Exact <- true

and private callAtWith (fn: TypedExpr) (f: Value) (a: Value) : Value =
    callPos fn
    let r = apply f a
    RunPos.Exact <- false
    r

// a call of a function defined elsewhere [D:runtime-position]: a raise
// unwinding through it is blamed on the innermost node first (if nothing
// blamed it yet), then gains this call site as a trace frame
/// a two-argument function applied whole: `fun a b -> a op b` over two
/// ints answers from its arguments, binding nothing; every other function,
/// operand and raise is `apply` twice
and apply2 (fn: Value) (a: Value) (b: Value) : Value =
    match fn, a, b with
    | VClosure(p1,
               {
                   Kind = TELambda(p2,
                                   _,
                                   {
                                       Kind = TEBinOp(op, { Kind = TEVar l }, { Kind = TEVar r })
                                   })
               },
               _),
      VInt x,
      VInt y ->
        // which argument a name reads: the inner parameter first, as it
        // shadows the outer; 0 is a name that is neither
        let inline side (n: string) =
            if obj.ReferenceEquals(n, p2) then
                2
            elif obj.ReferenceEquals(n, p1) && not (System.String.Equals(p1, p2)) then
                1
            elif System.String.Equals(n, p2) then
                2
            elif System.String.Equals(n, p1) then
                1
            else
                0

        let ls = side l
        let rs = side r

        if ls = 0 || rs = 0 then
            apply (apply fn a) b
        else
            Session.checkCancels ()

            let quick =
                try
                    intBinOp op (if ls = 1 then x else y) (if rs = 1 then x else y)
                with _ ->
                    ValueNone

            match quick with
            | ValueSome v -> v
            | ValueNone -> apply (apply fn a) b
    | _ -> apply (apply fn a) b

and private applyWalk (env: Scope) (body: TypedExpr) : Value =
    if not Session.debugging then
        if RunPos.IsCall body then
            inFunction env body
        else
            evalIn env body
    else
        // a body is one level deeper for a step over or out [D:step-debugger]
        DebugDepth.Depth <- DebugDepth.Depth + 1

        try
            if RunPos.IsCall body then
                inFunction env body
            else
                evalIn env body
        finally
            DebugDepth.Depth <- DebugDepth.Depth - 1

and private inFunction (env: Scope) (body: TypedExpr) : Value =
    let callSite = RunPos.Current
    let exact = RunPos.Exact

    try
        let r = evalIn env body
        // the caller's position again: a builtin applying a function value
        // per element records each call at its own site [D:call-site-restored]
        RunPos.Current <- callSite
        RunPos.Exact <- exact
        r
    with
    | ExitRequest _ -> reraise ()
    | ex ->
        let b = blameFor ex

        if isNull b.Node then
            b.Node <- RunPos.Current
            b.Exact <- RunPos.Exact

        if not (isNull callSite) then
            b.Frames.Add callSite

        reraise ()

// `eval` for a flow [D:async-flows]: the node kinds whose children can
// wait are spelled out, each exactly as `eval` evaluates it; every other
// node, and any subtree that cannot suspend, goes to `eval`. NoInlining and
// the `let r = await …` bindings are compiler workarounds [D:runtime-async]
and [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>] evalAsync
    (flow: Flow)
    (env: Scope)
    (te: TypedExpr)
    : System.Threading.Tasks.Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let v =
            try
                if
                    not (System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
                    || not (nodeMaySuspend env te)
                then
                    evalIn env te
                else
                    match te.Kind with
                    | TELet(name, _, value, body) ->
                        enterNode env te
                        armLet (fun e t -> awaitFrame flow (evalAsync flow e t)) env name value body
                    | TELetPat(pat, value, body) ->
                        enterNode env te
                        armLetPat (fun e t -> awaitFrame flow (evalAsync flow e t)) env pat value body
                    | TEApp(fn, arg) ->
                        enterNode env te

                        armCall
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            (fun f a -> awaitFrame flow (applyAsync flow f a))
                            (fun fn -> callPos fn)
                            env
                            fn
                            arg
                    | TEPipe({ Kind = TECmd(head, args, cenvO) }, { Kind = TEVar "|print" }) when
                        Session.pipesSuspend && not (System.Console.IsOutputRedirected)
                        ->
                        enterNode env te
                        System.Console.Out.Flush()
                        let overlay = overlayOf env cenvO

                        let prog, argv =
                            underPrefix overlay (fun () ->
                                Proc.specProg (progOf env head (Proc.spawnPairs None overlay)), argvOf env args)

                        let _ =
                            awaitLeaf (
                                Proc.runInheritedSuspended {
                                    Prog = prog
                                    Args = argv
                                    Env = overlay
                                    Input = None
                                    Cwd = None
                                    Ambient = None
                                }
                            )

                        VUnit
                    | TEPipe({ Kind = TECmd(head, args, cenvO) } as c, ({ Kind = TEVar "|print" } as fn)) when
                        Session.pipesSuspend
                        ->
                        enterNode env te
                        let f = evalIn env fn
                        let spec = commandSpec env head args cenvO
                        RunPos.Current <- box c
                        RunPos.Exact <- true

                        let _ =
                            awaitLeaf (
                                Proc.statementRelaySuspended spec (fun lines ->
                                    apply f (VSeq(lines |> Seq.map VStr)) |> ignore)
                            )

                        RunPos.Exact <- false
                        VUnit
                    | TEPipe({
                                 Kind = TEPipe(arg, { Kind = TECmd(chead, cargs, cenvO) })
                             } as chain,
                             ({ Kind = TEVar "|print" } as fn)) when Session.pipesSuspend ->
                        enterNode env te

                        if not (System.Console.IsOutputRedirected) then
                            System.Console.Out.Flush()
                            let specs = chainSpecs env arg chead cargs cenvO

                            match specs with
                            | []
                            | [ _ ] -> Proc.runChainInherited specs
                            | _ ->
                                let _ = awaitLeaf (Proc.runChainInheritedSuspended specs)
                                ()

                            VUnit
                        else
                            let f = evalIn env fn
                            let specs = chainSpecs env arg chead cargs cenvO
                            callPos fn
                            let r = awaitFrame flow (applyAsync flow f (chainSeq true (box chain) specs))
                            RunPos.Exact <- false
                            r
                    | TEPipe(arg, fn) when
                        (match fn.Kind, arg.Kind with
                         | TECmd _, _
                         | TEVar "|print", TECmd _
                         | TEVar "|print", TEPipe(_, { Kind = TECmd _ }) -> false
                         | _ -> true)
                        ->
                        enterNode env te

                        armCall
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            (fun f a -> awaitFrame flow (applyAsync flow f a))
                            (fun fn -> callPos fn)
                            env
                            fn
                            arg
                    | TEField(target, field) ->
                        enterNode env te

                        armField
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            (fun f t -> fieldOf f t)
                            env
                            target
                            field
                    | TESeq(a, b) ->
                        enterNode env te
                        armSeq (fun e t -> awaitFrame flow (evalAsync flow e t)) env a b
                    | TEIf(cond, thn, els) ->
                        enterNode env te
                        armIf (fun e t -> awaitFrame flow (evalAsync flow e t)) env cond thn els
                    | TEMatch(scrutinee, arms) ->
                        enterNode env te

                        armMatch
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            (fun arms v -> matchView arms v)
                            env
                            scrutinee
                            arms
                    | TEBinOp("&&", l, r) ->
                        enterNode env te
                        armAnd (fun e t -> awaitFrame flow (evalAsync flow e t)) env l r
                    | TEBinOp("||", l, r) ->
                        enterNode env te
                        armOr (fun e t -> awaitFrame flow (evalAsync flow e t)) env l r
                    | TEBinOp(op, l, r) when op <> ">>" ->
                        enterNode env te
                        armBinOp (fun e t -> awaitFrame flow (evalAsync flow e t)) env op l r
                    | TERecord(name, fields) ->
                        enterNode env te
                        armRecord (fun e t -> awaitFrame flow (evalAsync flow e t)) env name fields
                    | TEList items ->
                        enterNode env te
                        VSeq(armItems (fun e t -> awaitFrame flow (evalAsync flow e t)) env items)
                    | TETuple items ->
                        enterNode env te
                        VTuple(armItems (fun e t -> awaitFrame flow (evalAsync flow e t)) env items)
                    | TEInterp parts ->
                        enterNode env te

                        armInterp
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            (fun sb str -> interpAppend sb str)
                            (fun v -> interpPiece v)
                            env
                            parts
                    | TETry(body, mode) ->
                        enterNode env te

                        armTry (fun e t -> awaitFrame flow (evalAsync flow e t)) (fun v -> forceValue v) env body mode
                    | TEOrFail(body, msg, site) ->
                        enterNode env te
                        let r = awaitFrame flow (evalAsync flow env body)
                        orFailValue env msg site r
                    | TEAlways(body, cleanup) ->
                        enterNode env te
                        let hooked = Session.registerAlways ()

                        let claimAndRun () =
                            Session.runningCleanup (fun () ->
                                if Session.deregisterAlways hooked then
                                    evalIn env cleanup |> ignore)

                        let frame = Session.pushFrame claimAndRun
                        let mutable outcome = Ok VUnit

                        try
                            let r = awaitFrame flow (evalAsync flow env body)
                            outcome <- Ok r
                        with e ->
                            outcome <- Error e

                        if not (isNull frame) then
                            alwaysExit frame claimAndRun outcome
                        else
                            match outcome with
                            | Ok v ->
                                if Session.deregisterAlways hooked then
                                    let scope = Session.cleanupScope ()

                                    try
                                        let _ = awaitFrame flow (evalAsync flow env cleanup)
                                        ()
                                    finally
                                        scope.Dispose()

                                v
                            | Error original ->
                                (match original with
                                 | :? ExitRequest -> ()
                                 | _ ->
                                     let b = blameFor original

                                     if isNull b.Node then
                                         b.Node <- RunPos.Current
                                         b.Exact <- RunPos.Exact)

                                try
                                    if Session.deregisterAlways hooked then
                                        let scope = Session.cleanupScope ()

                                        try
                                            let _ = awaitFrame flow (evalAsync flow env cleanup)
                                            ()
                                        finally
                                            scope.Dispose()
                                with
                                | :? ExitRequest -> ()
                                | ce ->
                                    eprintfn
                                        "within/always: the cleanup ALSO failed — %s (the original error wins)"
                                        (sanitizeIfTty System.Console.IsErrorRedirected ce.Message)

                                raise original
                    | TEHold body when not (PlanMode.active ()) ->
                        enterNode env te

                        armHold
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            (fun () ->
                                let _ =
                                    awaitLeaf (
                                        Session.waitOrCancelSuspended
                                            System.Threading.Timeout.InfiniteTimeSpan
                                            (Session.stopToken ())
                                    )

                                ())
                            env
                            body
                    | TERetry(LoopRepeat, optsE, _, body, until) ->
                        enterNode env te

                        armRepeat
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            (fun ctl ->
                                let mutable ended: bool option = None
                                let mutable left = ctl.IntervalMs
                                let waiting = Waiting.start ctl.WaitLabel

                                try
                                    while left > 0L && ended.IsNone do
                                        let slice = ctl.Slice left

                                        if slice <= 0L then
                                            ended <- Some false
                                        else
                                            let woke =
                                                awaitLeaf (
                                                    Session.waitOrCancelSuspended
                                                        (System.TimeSpan.FromTicks(
                                                            slice * System.TimeSpan.TicksPerMillisecond
                                                        ))
                                                        (Session.stopToken ())
                                                )

                                            if woke then
                                                ended <- Some true

                                            left <- left - slice
                                finally
                                    waiting.Dispose()

                                if ended.IsNone && ctl.PastDeadline() then
                                    ended <- Some false

                                ended)
                            env
                            (repeatCtl env optsE until)
                            body
                            until
                    | TERetry(kind, optsE, watchE, body, until) when kind <> LoopRepeat ->
                        enterNode env te

                        armRetry
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            (fun ctl ->
                                let mutable timedOut = false
                                let mutable left = ctl.DelayMs
                                let waiting = Waiting.start ctl.WaitLabel

                                try
                                    while left > 0L && not timedOut do
                                        let slice = ctl.Slice left

                                        if slice <= 0L then
                                            timedOut <- true
                                        else
                                            let cut =
                                                awaitLeaf (
                                                    Session.waitOrCancelSuspended
                                                        (System.TimeSpan.FromTicks(
                                                            slice * System.TimeSpan.TicksPerMillisecond
                                                        ))
                                                        ctl.Cts.Token
                                                )

                                            timedOut <- cut
                                            left <- left - slice
                                finally
                                    waiting.Dispose()

                                timedOut)
                            env
                            (retryCtl env kind optsE watchE until)
                            body
                            until
                    | TEWithin((WithinPure | WithinReadonly), _, _, _, body) ->
                        enterNode env te
                        let r = awaitFrame flow (evalAsync flow env body)
                        r
                    | TEWithin(WithinServe, binder, targ, topts, body) ->
                        enterNode env te

                        let struct (env', serveNode, home, frame, release) =
                            serveScope env binder targ topts body

                        armServe
                            (fun e t -> awaitFrame flow (evalAsync flow e t))
                            env'
                            serveNode
                            home
                            frame
                            release
                            body
                    | TEWithin((WithinLock | WithinCd | WithinEnv | WithinProc | WithinTmp) as kind,
                               binder,
                               targ,
                               topts,
                               body) ->
                        enterNode env te
                        let struct (env', release) = withinScope env kind binder targ topts
                        let frame = Session.pushFrame release
                        armScoped (fun e t -> awaitFrame flow (evalAsync flow e t)) env' frame release body
                    | _ -> evalIn env te
            with ex ->
                pinOnThread ex
                flow.Ec <- System.Threading.ExecutionContext.Capture()
                reraise ()

        flow.Ec <- System.Threading.ExecutionContext.Capture()
        v
    )

and [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>] applyAsync
    (flow: Flow)
    (fn: Value)
    (arg: Value)
    : System.Threading.Tasks.Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let v =
            try
                match fn with
                | VClosure(param, body, closureEnv) ->
                    Session.checkCancels ()

                    // a body is one level deeper for the debugger, as in
                    // applyWalk; set outright after the wait, which may
                    // have raised nothing but moved nothing either
                    let depth = DebugDepth.Depth

                    if Session.debugging then
                        DebugDepth.Depth <- depth + 1

                    if RunPos.IsCall body then
                        let r = awaitFrame flow (inFunctionAsync flow (closureEnv.Add(param, arg)) body)
                        DebugDepth.Depth <- depth
                        r
                    else
                        let r = awaitFrame flow (evalAsync flow (closureEnv.Add(param, arg)) body)
                        DebugDepth.Depth <- depth
                        r
                | VClosurePat(pat, body, closureEnv) ->
                    Session.checkCancels ()
                    let env' = bindInto pat arg closureEnv

                    if isNull env' then
                        unreachable $"the checker guarantees binder patterns match; got {formatValue arg}"

                    let depth = DebugDepth.Depth

                    if Session.debugging then
                        DebugDepth.Depth <- depth + 1

                    if RunPos.IsCall body then
                        let r = awaitFrame flow (inFunctionAsync flow env' body)
                        DebugDepth.Depth <- depth
                        r
                    else
                        let r = awaitFrame flow (evalAsync flow env' body)
                        DebugDepth.Depth <- depth
                        r
                | VBuiltin f ->
                    Session.checkCancels ()
                    let e = asyncOf f

                    if isNull e then
                        f arg
                    elif e.Arity > 1 then
                        let r = f arg

                        match r with
                        | VBuiltin g ->
                            asyncBuiltins.AddOrUpdate(box g, AsyncEntry(e.Arity - 1, arg :: e.Args, e.Framed, e.Run))
                        | _ -> ()

                        r
                    elif e.Framed then
                        flow.Ec <- System.Threading.ExecutionContext.Capture()
                        let t = e.Run flow (List.rev (arg :: e.Args))

                        if isNull t then
                            f arg
                        else
                            let r = awaitFrame flow t
                            r
                    else
                        let r = awaitLeaf (e.Run flow [ arg ])
                        r
                | other -> unreachable $"the checker rejects application of {formatValue other}"
            with _ ->
                flow.Ec <- System.Threading.ExecutionContext.Capture()
                reraise ()

        flow.Ec <- System.Threading.ExecutionContext.Capture()
        v
    )

and [<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>] private inFunctionAsync
    (flow: Flow)
    (env: Scope)
    (body: TypedExpr)
    : System.Threading.Tasks.Task<Value> =
    Microsoft.FSharp.Core.CompilerServices.StateMachineHelpers.__runtimeAsyncReturn (
        let callSite = RunPos.Current
        let exact = RunPos.Exact

        let v =
            try
                let r = awaitFrame flow (evalAsync flow env body)
                RunPos.Current <- callSite
                RunPos.Exact <- exact
                r
            with
            | ExitRequest _ ->
                flow.Ec <- System.Threading.ExecutionContext.Capture()
                reraise ()
            | ex ->
                let b = blameFor ex

                if isNull b.Node then
                    b.Node <- RunPos.Current
                    b.Exact <- RunPos.Exact

                if not (isNull callSite) then
                    b.Frames.Add callSite

                flow.Ec <- System.Threading.ExecutionContext.Capture()
                reraise ()

        flow.Ec <- System.Threading.ExecutionContext.Capture()
        v
    )

/// the bare-statement spec (argv, overlay) — one builder for the relay
/// and the inheriting spawn, so the two forms cannot drift
/// an expression at the top level: its scope is the env's own map
let eval (env: Env) (te: TypedExpr) : Value = evalIn (Scope.Root env) te

let private commandStatementSpec (top: Env) (te: Check.TypedExpr) : Proc.Spec =
    let env = Scope.Root top

    match te.Kind with
    | Check.TECmd(head, args, cenvO) ->
        let overlay = overlayOf env cenvO

        let prog, argv =
            underPrefix overlay (fun () ->
                Proc.specProg (progOf env head (Proc.spawnPairs None overlay)), argvOf env args)

        {
            Prog = prog
            Args = argv
            Env = overlay
            Input = None
            Cwd = None
            Ambient = None
        }
    | _ -> unreachable "a command-statement helper takes the bare-command statement only"

/// colour from the child [D:colour-inherit]: the bare statement at a
/// tty spawns with stdout inherited, so isatty is true for the child
/// the inherit gate [D:colour-inherit] — one predicate, so the runner
/// and the REPL cannot answer it differently. TECmd is built with
/// Ty = seq<string> at its single site, so the type test is currently
/// redundant but stated anyway: it is the property the spawn depends
/// on, not an incidental fact about TECmd.
let inheritsStdout (te: Check.TypedExpr) : bool =
    match te.Kind with
    | Check.TECmd _
    // a statement chain's tail inherits too [D:armed-inherit]
    | Check.TEPipe(_, { Kind = Check.TECmd _ }) -> not System.Console.IsOutputRedirected && isSeqOf TStr te.Ty
    | _ -> false

let inheritCommandStatement (env: Env) (te: Check.TypedExpr) : unit =
    match te.Kind with
    | Check.TEPipe(arg,
                   {
                       Kind = Check.TECmd(chead, cargs, cenvO)
                   }) -> Proc.runChainInherited (chainSpecs (Scope.Root env) arg chead cargs cenvO)
    | _ -> Proc.runInherited (commandStatementSpec env te)

let constructorValues (cases: (string * Ty option * AttrSpec list) list) : (string * Value) list =
    cases
    |> List.map (fun (case, payload, _) ->
        match payload with
        | None -> case, VUnion(case, None)
        | Some _ -> case, VBuiltin(fun v -> VUnion(case, Some v)))

let private ordPosition (specs: AttrSpec list) : int64 option =
    specs
    |> List.tryPick (fun a ->
        match a.AName, a.AArg with
        | "Ord", Some(AInt n) -> Some n
        | _ -> None)

/// a `type` declaration run [D:validated-types]: its constructors bind in
/// `env`, and a validated type's `create` — the validator, then the case
/// around the payload as given — registers under the declaration's id, where
/// `T.create` and every wire boundary find it
let declare (env: Env) (decl: Decl) (validator: (string * TypedExpr) option) : Env =
    match decl.Body, validator with
    | DUnion [ (case, Some _, _) ], Some(id, vte) ->
        let check = eval env vte

        validators[id] <-
            fun payload ->
                apply check payload |> ignore
                VUnion(case, Some payload)
    | _ -> ()

    match decl.Body with
    | DUnion cases ->
        // an ordered union's case positions register here [D:derived-ord]
        // — the `[<Ord n>]` on each case is the declaration's own
        // spelling of the fact
        registerOrdCases
            decl.Name
            (cases
             |> List.choose (fun (c, _, specs) -> ordPosition specs |> Option.map (fun n -> c, n)))

        constructorValues cases |> List.fold (fun m (n, v) -> Map.add n v m) env
    | DRecord fields ->
        // an ordered record's key registers here [D:derived-ord]: the
        // numbered fields by ascending n
        let key =
            fields
            |> List.choose (fun (f, _, specs) -> ordPosition specs |> Option.map (fun n -> f, n))
            |> List.sortBy snd
            |> List.map fst

        if not key.IsEmpty then
            registerOrdFields decl.Name key

        env
