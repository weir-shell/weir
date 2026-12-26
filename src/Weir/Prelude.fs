module Weir.Prelude

open Weir.Ast
open Weir.Types

// weir's error model is exceptions (`fail`/partial builtins), exit codes,
// and `Completed` from command interaction; `e |> try result` turns a
// failure into a Result value [D:try-form], so Result joins Option here
// (superseding [D:no-result]) with F#'s names and shape.
let source = [
    "type Option<'a> = Some of 'a | None"
    "type Result<'a, 'e> = Ok of 'a | Error of 'e"
    // the YAML node union [D:yaml-v1] — declared in weir's own source
    // (as Option is), so constructors, Show, and the class laws
    // all fall out of existing machinery. Value-domain behavior:
    // Show renders the recursion; Eq rejects it by the existing no-seq
    // rule with its own teaching text (no new rule). DMap preserves key
    // order (the user-controlled escape from record-field alphabetical
    // rendering).
    "type DNode = DStr of string | DInt of int | DFloat of float | DBool of bool | DNull | DSeq of seq<DNode> | DMap of seq<string * DNode>"
    // the bounded-loop option records [D:retry-poll] — the types are
    // the reference: keys, shapes, and (via Retry.defaults /
    // Poll.defaults) the resting values
    "type Retry = { attempts: int; delay: Duration; timeout: Option<Duration> }"
    "type Poll = { timeout: Duration; interval: Duration }"
    // the stop-ended loop's options [D:repeat]: interval is required
    // (no public defaults), timeout mirrors retry's
    "type Repeat = { interval: Duration; timeout: Option<Duration> }"
    // the RFC 9562 namespace IDs [D:uuid] — Uuid.ns's type, so
    // `Uuid.ns.dns` is plain field access on a module value
    "type UuidNamespaces = { dns: Uuid; url: Uuid; oid: Uuid; x500: Uuid }"
    // the typed request boundary [D:http] — field names are public API
    // Other carries a well-formed but unlisted verb [D:serve-method]:
    // a proxy may forward TRACE/QUERY-shaped tokens the union does not
    // name, so the server reads it as `Other v` (route on it, answer 405
    // by handler choice) rather than misreporting it as Get. The client
    // never constructs Other — it is an inbound-only carrier.
    "type HttpMethod = Get | Post | Put | Delete | Patch | Head | Options | Query | Other of string"
    "type Auth = NoAuth | Bearer of Secret | Basic of string * Secret"
    // the #session prompt provider's argument [D:prompt-status-arg]:
    // ok is the red-prompt tint; exit carries a bare command's nonzero
    // code (None after a non-command error, and when ok); duration is
    // the last entry's wall time. Consumers read fields, so the record
    // grows without breaking a prompt.
    "type PromptStatus = { ok: bool; exit: Option<int>; duration: Duration }"
    // File.readFrom's result [D:file-readfrom]: the complete lines and
    // the offset to pass next time, so a poll is one call
    // one line of a File.readFrom chunk and the offset just past it
    // [D:readfrom-line-ends]
    // what `try located` carries [D:try-located]: the message, where it
    // was raised and the calls that led there, innermost first
    "type RaisedAt = { file: string; line: int; col: int }"
    "type Raised = { message: string; at: RaisedAt; callers: seq<RaisedAt> }"
    "type FileLine = { line: string; end: Size }"
    "type FileChunk = { lines: seq<FileLine>; next: Size }"
    // the shared body union [D:http] [D:http-serve]: NoBody/Json/Text
    // are the client-and-server cases; Stream is the server response's
    // lazy line source — pulled and written chunked as produced
    // (SSE-shaped), the pattern print set for streaming, server-side. On
    // the client send path a Stream body materializes (request-body
    // streaming is out of scope v1).
    // one server-sent event with its id [D:serve-event-id]
    "type ServerEvent = { id: string; data: string }"
    "type HttpBody = NoBody | RawJson of seq<string> | Text of string | Lines of seq<string> | Events of seq<ServerEvent> | Form of seq<string * string>"
    "type HttpRequest = { method: HttpMethod; url: string; auth: Auth; headers: seq<string * string>; secretHeaders: seq<string * Secret>; body: HttpBody; timeout: Duration; insecure: bool }"
    "type HttpResponse = { status: int; headers: seq<string * string>; body: seq<string> }"
    // an open response [D:http-stream]: the body is read through Http.lines
    "type HttpStream = { status: int; headers: seq<string * string>; id: int }"
    // the server boundary [D:http-serve] — the ring protocol study's
    // minimal surface. One family: HttpMethod + header pairs + the body
    // union are shared with the client; the server records differ where
    // the wire differs (a path+query, not a url; no auth/timeout — those
    // are client concerns). maxConcurrent is the handler ceiling, the
    // pmapWith concurrency-law on the scope.
    // bodyTimeout bounds the request-body read [D:serve-body-timeout]:
    // a slow client dribbling its body cannot park a handler slot
    // unboundedly. Optional in the config literal — omit it and it rests
    // at 30s (the serve config accepts `{ port; maxConcurrent }` and
    // `{ port; maxConcurrent; bodyTimeout }` both); exhaustion refuses
    // the request (408), bounded. maxBody bounds its size the same
    // way [D:serve-max-body]: optional, 16 MiB, 413 past it.
    // port is optional [D:serve-port-option]: None binds a free port,
    // which Server.port reports
    "type HttpServerRequest = { method: HttpMethod; path: string; query: string; headers: seq<string * string>; body: string }"
    "type HttpServerResponse = { status: int; headers: seq<string * string>; body: HttpBody }"
    // the handler is a field [D:serve-defaults]: one record carries the
    // whole server, so `{ Server.defaults with … }` and the key=value
    // head name it like any other option
    // maxQueued bounds the requests waiting for a handler slot
    // [D:serve-queue]: past it the server answers 503
    // where the listener binds [D:serve-bind-type]: validated, so a bad
    // value fails where it is read (an env var, a flag, a document),
    // not when the socket opens; its `create` is Eval's own
    "type ServerBind = ServerBind of string"
    // bind is where the listener binds [D:serve-bind]: loopback (the
    // default, with its Host allowlist), any, or an IP literal
    "type ServerConfig = { bind: ServerBind; port: Option<int>; maxConcurrent: int; maxQueued: int; bodyTimeout: Duration; maxBody: Size; handler: HttpServerRequest -> HttpServerResponse }"
    // the plan/apply Op union [D:plan-apply] — the user-visible,
    // equatable+showable reification of an external mutation captured
    // inside a `plan` block. Each arm mirrors a mutation builtin's
    // effect, one arm per builtin: File.write -> WriteFile,
    // File.writeAtomic -> WriteFileAtomic [D:plan-writeatomic], File.delete
    // -> DeleteFile, Dir.delete -> DeleteDir, Dir.deleteAll ->
    // DeleteTree, File.copy/move -> Copy/Move, Dir.copy/move ->
    // CopyDir/MoveDir, Dir.create -> MakeDir, Http.send{POST..} -> HttpSend. WriteFile
    // and HttpSend carry data that includes seqs / a Secret (auth);
    // Op/Plan are Eq-admitted by an explicit carve-out in Check (the
    // testing story), and Show masks the Secret via the recursive
    // renderer [D:secret].
    "type Op = WriteFile of string * seq<string> | WriteFileAtomic of string * seq<string> | WriteText of string * string | DeleteFile of string | Copy of string * string | Move of string * string | CopyDir of string * string | MoveDir of string * string | MakeDir of string | DeleteDir of string | DeleteTree of string | HttpSend of HttpRequest"
]

// the declarations, parsed once per process
let private decls: Lazy<Decl list> =
    lazy
        (source
         |> List.map (fun line ->
             match Parser.parseStmt line with
             | Result.Ok(SType decl) -> decl
             | _ -> failwith $"prelude: expected a declaration: {line}"))

let private extendTypesClean (typeEnv: TypeEnv) : TypeEnv =
    Check.preludeLoading.Value <- true

    let te =
        try
            decls.Value
            |> List.fold
                (fun te decl ->
                    match Check.checkDecl te decl with
                    | Result.Ok te' -> te'
                    | Result.Error terr -> failwith $"prelude: {Check.formatError terr}")
                typeEnv
        finally
            Check.preludeLoading.Value <- false

    // the one built-in validated type [D:serve-bind-type]: no `validate`
    // block to check — the runtime's create is native
    let te =
        match Map.tryFind "ServerBind" te.Types with
        | Some(Union u) -> {
            te with
                Types =
                    Map.add
                        "ServerBind"
                        (Union {
                            u with
                                Validated = Some Eval.serverBindId
                        })
                        te.Types
          }
        | _ -> te

    // register every type name present at prelude-close as built-in
    // [D:desugar-capture]: a later user declaration of one is a
    // located error, not a silent retype of the builtins behind it
    for name in te.Types |> Map.keys do
        Check.builtinTypeNames.TryAdd(name, 0uy) |> ignore

    // def-less builtins: type constructors with no Record/Union
    // entry — Map [D:map-string], the Proc handle [D:scoped-procs],
    // and the patch district's type [D:yaml-nodes]. Without this a
    // user `type Proc = …` would silently retype every scoped-process
    // binder behind it. The arity-0 pair rides Check's one list, so
    // registration and signature nameability cannot drift.
    for name in "Map" :: Check.deflessBuiltinNominals do
        Check.builtinTypeNames.TryAdd(name, 0uy) |> ignore

    // the node union's first names still read [D:dnode]: `Yaml` stays a
    // built-in type name, and each `Y` case constructs its `D` case
    Check.builtinTypeNames.TryAdd(Check.nodeTypeAlias, 0uy) |> ignore

    Check.nodeCaseAliases
    |> List.fold
        (fun (te: TypeEnv) (alias, case) ->
            match Map.tryFind case te.Values with
            | Some scheme -> Types.bindValue alias scheme te
            | None -> te)
        te

let private extendValuesClean (valueEnv: Eval.Env) : Eval.Env =
    decls.Value
    |> List.fold
        (fun ve decl ->
            match decl.Body with
            | DUnion cases -> Eval.constructorValues cases |> List.fold (fun m (n, v) -> Map.add n v m) ve
            | DRecord _ -> ve)
        valueEnv
    |> fun ve ->
        Check.nodeCaseAliases
        |> List.fold
            (fun ve (alias, case) ->
                match Map.tryFind case ve with
                | Some v -> Map.add alias v ve
                | None -> ve)
            ve

let private extendedTypes =
    System.Runtime.CompilerServices.ConditionalWeakTable<TypeEnv, TypeEnv>()

let private extendedValues =
    System.Runtime.CompilerServices.ConditionalWeakTable<Eval.Env, Eval.Env>()

/// the type side alone — what a check needs; the value side is built
/// only by a run, a REPL or -e, so a check never builds the builtin
/// value table
let extendTypes (typeEnv: TypeEnv) : TypeEnv =
    let te =
        match extendedTypes.TryGetValue typeEnv with
        | true, te -> te
        | _ ->
            let held = Types.drainAnonDefs ()

            let te =
                try
                    extendTypesClean typeEnv
                finally
                    for name, fields in held do
                        Types.pushAnonDef name fields

            extendedTypes.AddOrUpdate(typeEnv, te)
            te

    {
        te with
            AnonLitDefs = System.Collections.Generic.Dictionary(te.AnonLitDefs)
    }

let extendValues (valueEnv: Eval.Env) : Eval.Env =
    match extendedValues.TryGetValue valueEnv with
    | true, ve -> ve
    | _ ->
        let ve = extendValuesClean valueEnv
        extendedValues.AddOrUpdate(valueEnv, ve)
        ve

let extend (typeEnv: TypeEnv) (valueEnv: Eval.Env) : TypeEnv * Eval.Env =
    extendTypes typeEnv, extendValues valueEnv
