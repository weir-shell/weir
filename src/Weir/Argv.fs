module Weir.Argv

// CLI schema policy, kept apart from the checker: kebab derivation,
// short-flag tables, minted --no-X twins, Default/shape/collision
// validation. It runs at check time by necessity (no reflection — the
// Args.load/Env.load arms read declarations), but it is policy, not
// typing; the checker keeps the arms (resolution, typed-node
// construction, error-span plumbing) and calls in here.

open Weir.Types

// short-flag resolution: a letter is owned or contested; contested
// letters derive for no flag and error with candidates at invocation
type ShortOwner =
    | ShortOf of longFlag: string
    | AmbiguousShort of longFlags: string list

// field name -> kebab flag: split at lower->upper boundaries and
// before the last upper of an acronym run [D:typed-argv]
let kebabFlag (name: string) : string =
    let sb = System.Text.StringBuilder()

    for i in 0 .. name.Length - 1 do
        let c = name[i]

        let boundary =
            i > 0
            && System.Char.IsUpper c
            && (System.Char.IsLower name[i - 1]
                || System.Char.IsDigit name[i - 1]
                || (i + 1 < name.Length
                    && System.Char.IsUpper name[i - 1]
                    && System.Char.IsLower name[i + 1]))

        if boundary then
            sb.Append '-' |> ignore

        sb.Append(System.Char.ToLowerInvariant c) |> ignore

    sb.ToString()

let private attrOf (def: RecordDef) (field: string) (attr: string) =
    def.Attrs
    |> Map.tryFind field
    |> Option.bind (List.tryFind (fun (n, _) -> n = attr))

// the one operand [D:args-positional]: the field carrying
// [<Positional>], which derives no flag and no short
let positionalOf (def: RecordDef) : (string * Ty) option =
    def.Fields |> List.tryFind (fun (f, _) -> (attrOf def f "Positional").IsSome)

// the fields that derive flags: all but the operand [D:args-positional]
let flagFields (def: RecordDef) : (string * Ty) list =
    def.Fields |> List.filter (fun (f, _) -> (attrOf def f "Positional").IsNone)

// how the operand is written in usage and messages: `<dir>`
let operandName (field: string) : string = "<" + kebabFlag field + ">"

// the derived --help text for a field: the `///` doc's first line
// [D:doc-help]. There is no separate `[<Doc>]` attribute — one source,
// so hover and --help agree by construction. The runner populates
// `def.Docs` from the source.
let docOf (def: RecordDef) (field: string) : string option = Map.tryFind field def.Docs

// [D:default-attr]: the resting-point literal, when declared
let defaultOf (def: RecordDef) (field: string) : AttrArg option =
    match attrOf def field "Default" with
    | Some(_, Some a) -> Some a
    | _ -> None

// Default-true bools mint their `--no-X` twin — the minted names
// join collision checks and did-you-mean, never short derivation
let mintedFlags (def: RecordDef) : (string * string) list =
    flagFields def
    |> List.choose (fun (f, ty) ->
        match ty, defaultOf def f with
        | TBool, Some(ABool true) -> Some(f, "no-" + kebabFlag f)
        | _ -> None)

// (flag -> short) and (letter -> owner). Explicit [<Short>] beats
// derivation: the derived short retires, --help is the truth.
// 'h' never derives (reserved; [<Short "h">] rejects at attachment)
let shortTables (def: RecordDef) : Map<string, string> * Map<string, ShortOwner> =
    let flagged = flagFields def |> List.map (fun (f, _) -> f, "--" + kebabFlag f)

    let explicits =
        flagged
        |> List.choose (fun (f, flag) ->
            match attrOf def f "Short" with
            | Some(_, Some(AStr sh)) -> Some(flag, sh)
            | _ -> None)

    let taken = explicits |> List.map snd |> Set.ofList

    let derivers =
        flagged
        |> List.filter (fun (f, _) -> (attrOf def f "Short").IsNone && (attrOf def f "NoShort").IsNone)
        |> List.map (fun (_, flag) -> flag, string flag[2])
        // only a letter or digit derives, as only one is declarable
        // [D:short-alnum]: `_y` takes no short
        |> List.filter (fun (_, letter) ->
            letter <> "h"
            && System.Char.IsLetterOrDigit letter[0]
            && not (Set.contains letter taken))

    let derivedGroups = derivers |> List.groupBy snd

    let singles =
        derivedGroups
        |> List.choose (fun (letter, group) ->
            match group with
            | [ (flag, _) ] -> Some(flag, letter)
            | _ -> None)

    let flagShorts = Map.ofList (explicits @ singles)

    let shortIndex =
        (explicits |> List.map (fun (flag, letter) -> letter, ShortOf flag))
        @ (derivedGroups
           |> List.map (fun (letter, group) ->
               match group with
               | [ (flag, _) ] -> letter, ShortOf flag
               | many -> letter, AmbiguousShort(many |> List.map fst)))
        |> Map.ofList

    flagShorts, shortIndex

// the outer record minus its subcommand slot: the shared-flags
// record [D:shared-flags]
let sharedOf (outer: RecordDef) (unionField: string) : RecordDef = {
    outer with
        Fields = outer.Fields |> List.filter (fun (f, _) -> f <> unionField)
        Attrs = outer.Attrs |> Map.remove unionField
}

let explicitShorts (def: RecordDef) : (string * string) list =
    def.Fields
    |> List.choose (fun (f, _) ->
        match attrOf def f "Short" with
        | Some(_, Some(AStr sh)) -> Some(f, sh)
        | _ -> None)

// ---- the Default resting-point validators [D:default-attr] --------
// Two rules on purpose, adjacent so the divergence reads as decided
// rather than copied wrong: Env.load accepts [<Default false>] (an
// env-backed bool genuinely rests at false), Args.load rejects it as
// redundant (flag presence already rests at false) — the flip cell.

let badEnvDefault (def: RecordDef) : string option =
    def.Fields
    |> List.tryPick (fun (f, ft) ->
        match defaultOf def f with
        | None -> None
        | Some a ->
            match ft, a with
            | TStr, AStr _
            | TInt, AInt _
            | TFloat, AFloat _
            | TBool, ABool _
            | TDur, ADur _
            | TSize, ASize _ -> None
            // the Args teaching, one rule for both boundaries [D:secret]
            | TSecret, _ ->
                Some
                    $"'{f}': a Secret takes no [<Default>] — a hardcoded default secret defeats the type; set the variable in the environment"
            | TNamed("Option", _), _ ->
                Some(
                    "'"
                    + f
                    + "': optional with a default IS a default — drop the Option or the attribute"
                )
            | ft, _ -> Some $"'{f}': the Default literal does not match the field, which is {formatTy ft}")

// the resting-point cells [D:default-attr]: literal matches the
// field, Option is contradictory, bool-false redundant
let private badArgsDefault (label: string) (def: RecordDef) : string option =
    def.Fields
    |> List.tryPick (fun (f, ft) ->
        match defaultOf def f with
        | None -> None
        | Some a ->
            match ft, a with
            | TStr, AStr _
            | TInt, AInt _
            | TFloat, AFloat _
            | TDur, ADur _
            | TSize, ASize _ -> None
            | TBool, ABool true -> None
            | TBool, ABool false ->
                Some $"{label}'{f}': [<Default false>] is redundant — presence already rests at false"
            | TSecret, _ ->
                // a literal default secret is a secret hardcoded in source —
                // the exact anti-pattern this type exists to replace [D:secret]
                Some
                    $"{label}'{f}': a Secret takes no [<Default>] — a hardcoded default secret defeats the type; load it from env or an argument"
            | TNamed("Option", _), _ ->
                Some(
                    $"{label}'"
                    + f
                    + "': optional with a default IS a default — drop the Option or the attribute"
                )
            | TSeq _, _ ->
                Some
                    $"{label}'{f}': a seq operand rests at empty, so [<Default>] has nothing to fill — drop the attribute"
            | ft, _ -> Some $"{label}'{f}': the Default literal does not match the field, which is {formatTy ft}")

let private badArgsShape (label: string) (def: RecordDef) : string option =
    let operand = positionalOf def |> Option.map fst

    let badShape =
        def.Fields
        |> List.tryFind (fun (f, ft) ->
            match ft with
            // the operand's type is its arity [D:args-positional]
            | TSeq(TStr | TInt | TFloat | TDur | TSize | TInstant | TSecret) when operand = Some f -> false
            | TStr
            | TInt
            | TFloat
            | TBool
            | TDur
            | TSize
            | TInstant
            | TSecret
            | TNamed("Option", [ TStr | TInt | TFloat | TDur | TSize | TInstant | TSecret ]) -> false
            | _ -> true)

    match badShape with
    | Some(f, TNamed("Option", [ TBool ])) ->
        Some $"{label}'{f}' is Option<bool>: a presence flag is already optional; use bool"
    | Some(f, (TSeq _ as ft)) when operand = Some f ->
        Some
            $"{label}'{f}' is {formatTy ft}: an operand's elements are string, int, float, Duration, Size, Instant, Secret, an enum or a validated type"
    | Some(f, ft) ->
        let several =
            match ft with
            | TSeq _ -> " — only the [<Positional>] operand takes several"
            | _ -> ""

        Some
            $"{label}Args.load fields must be string, int, float, bool, Duration, Size, Instant, Secret, or Option of those; an Option of an enum union is a flag that takes a case's name; '{f}' is {formatTy ft}{several}"
    | None -> None

let private dupFlag (label: string) (def: RecordDef) : string option =
    let flags =
        // minted --no-X twins join the namespace [D:default-attr]
        (flagFields def |> List.map (fun (f, _) -> f, kebabFlag f)) @ mintedFlags def

    match flags |> List.groupBy snd |> List.tryFind (fun (_, g) -> g.Length > 1) with
    | Some(flag, (a, _) :: (b, _) :: _) -> Some $"{label}fields '{a}' and '{b}' derive the same flag '--{flag}'"
    | _ -> None

/// Args.load field validation, chained in order: Default cells, then
/// field shapes, then flag collisions.
/// `[<Wire>]` is rejected at Args.load [D:wire-keys]: argv is weir's own
/// boundary, not a foreign document's, so there is no wire to match. Flags are
/// derived (`dryRun` -> `--dry-run`) and the naming controls already exist —
/// `[<Short "C">]` and `[<NoShort>]`. A Wire here would be a fourth naming
/// mechanism for a surface that has three. Refused at the call site, not the
/// declaration: a Wire-carrying record is perfectly legal (Env.load and the
/// adapters honour it), using it with Args.load is not.
let private wireAtArgs (label: string) (def: RecordDef) : string option =
    def.Fields
    |> List.tryPick (fun (name, _) ->
        match Map.tryFind name def.Attrs with
        | Some specs when specs |> List.exists (fun (n, _) -> n = "Wire") ->
            Some
                $"{label}'{name}' carries [<Wire>], which Args.load does not take — a flag is DERIVED from the field name; name it with [<Short \"c\">] or suppress it with [<NoShort>]"
        | _ -> None)

// the operand's own rules [D:args-positional]: one per record (two
// operands need names), no presence type, no flag spelling to shorten
let private positionalAtArgs (label: string) (def: RecordDef) : string option =
    let operands =
        def.Fields |> List.filter (fun (f, _) -> (attrOf def f "Positional").IsSome)

    match operands with
    | (a, _) :: (b, _) :: _ ->
        Some
            $"{label}'{a}' and '{b}' are both [<Positional>] — a record takes one operand, since two would need an order to remember; name them as flags instead (--{kebabFlag a} / --{kebabFlag b})"
    | [ (f, (TBool | TNamed("Option", [ TBool ]))) ] ->
        Some
            $"{label}'{f}' is a [<Positional>] bool: presence has no operand spelling — drop the attribute and it is the flag --{kebabFlag f}"
    | [ (f, _) ] when (attrOf def f "Short").IsSome || (attrOf def f "NoShort").IsSome ->
        Some
            $"{label}'{f}' is [<Positional>], which derives no flag — [<Short>] and [<NoShort>] have nothing to name there; drop one or the other"
    | _ -> None

// `--help` is the usage text's own flag (as `-h` its short): a field
// deriving it would be shadowed and never set, so it is refused
let private helpAtArgs (label: string) (def: RecordDef) : string option =
    flagFields def
    |> List.tryPick (fun (f, _) ->
        if kebabFlag f = "help" then
            Some
                $"{label}'{f}' would derive '--help', which is reserved for the usage text — name the field something else"
        else
            None)

let fieldProblems (label: string) (def: RecordDef) : string option =
    [
        positionalAtArgs
        helpAtArgs
        wireAtArgs
        badArgsDefault
        badArgsShape
        dupFlag
    ]
    |> List.tryPick (fun check -> check label def)
