# Backlog

(Moved from SEMANTICS.md at its retirement — planning residue never
belonged in a semantics document.)

0. ~~**Block effect-sequencing**~~ — done, and was already done when this
   note moved here from SEMANTICS.md: the sibling-sentinel ESeq spine
   ([D:seq-commit]/[D:sibling-sentinel]) sequences any unit expression
   mid-block, a non-unit line refuses with `[seq-unit]` ("bind it or
   print it" — the statement rule's discipline inside blocks, exactly as
   priced), and the fuzz invariant "block siblings and single-line ';'
   agree" pins it. Probe-confirmed 2026-08-28.
1. ~~**Measure algebra**~~ — superseded: **measures were removed
   entirely** (2026-07-18; see the tombstone section and the NOTES arc).
   The 2026-07-17 drop decision and the `no_unit_algebra` tripwire
   retired with them *and* the `*`/`/`-defaulting rule above.
(Done: backlog #1 and the exit-code policy — old #3 — landed as
`Seq.force` (né `collect`) and `complete`; see "Processes and the
session".)

(Done: comparison/boolean completeness — landed with `<>` inheriting `==`'s
equatability and short-circuit `&&`/`||`, as pre-committed.)

## From the fuzzer's hunt-2 invariants (2026-10-15, W6, [D:fuzz-hunt2-invariants])

Invariant 8 was red on deep runs (green on the pinned smoke and the
e2e `--seed 4242 --count 10` cell). Found over 6,500 generated
programs x 5 neighbors; two classes, nothing else (no crash, no
"internal error", no fmt idempotence break). Both closed 2026-10-16.

- ~~**check positions past the end of their line** (23 of 6,500)~~ —
  done: assembly recovery's re-indent of a misaligned line no longer
  moves any position; segments carry the source indent, so assembly,
  parse, check and LSP columns land on the line as written
  [D:recovery-physical-indent]. Minimal (was `4:12` on a 9-wide line):

      let xs = [ 1
                 2
                3
      print "a"

- ~~**fmt repairs a `doc-align` error** (14 of 6,500)~~ — ruled
  (user, 2026-10-16): the law narrows to "fmt never makes a checking
  file fail and never masks a non-layout error"; repairing a pure
  layout error is fmt's job [D:fmt-repairs-layout].

## From the second bug hunt (2026-10-14, PLAN-hunt2-fixes.md)

Ruled 2026-10-15 (PLAN-daily-driver W4): **every item below is daily-driver — fix all.**

- ~~**`from json` reading a `Yaml` field**~~ — done: `Yaml` crosses json
  both ways and `gen types` drafts a cyclic field as `Yaml`
  [D:json-yaml-field].
- ~~**`serve` answers only the first of pipelined requests**~~ — done:
  `serve` runs on Kestrel, which answers them in order (F10 and the F8
  reflection went with it) [D:serve-kestrel].
- ~~**Inference order:**~~ — done: `+` over two unknowns defers to any
  later anchor in the statement [D:plus-defer].
- ~~**Re-enumeration warning** misses indirect pulls (through a function, a
  loop, a derived binding).~~ — done: carriers replay their pulls, a
  loop read counts twice [D:reenum-indirect].
- ~~**User generic types at the wire**~~ — done: `from json B<int>` /
  `seq<B<int>>` and instances inside records cross json/jsonl/yaml;
  SKILL documents user generics [D:wire-generics].
- ~~**Runtime error positions** are statement-granular inside a one-line
  `if … then fail … else …`.~~ — done: a raising call reports its
  callee's column [D:runtime-position-call].
- ~~**LSP re-analyzes a large file per hover** (20k lines ≈ 3s).~~ — done:
  one analysis per (file, text), dropped on any document event
  [D:lsp-analysis-cache].
- ~~**A Secret spliced into argv shows in clear in "command failed" errors**
  (SECURITY.md non-claim; CI logs make it worth revisiting).~~ — done:
  argv-rendering messages mask it as `***` [D:secret-argv-mask].
- ~~**`from xml` mixed content** (`<N>a<b/>c</N>`) is silently concatenated.~~
  — done: a text field over mixed content refuses [D:from-xml-mixed].
- ~~**fmt** formats a file with a yaml-district parse error, and spaces inside
  multi-line interpolation holes.~~ done: fmt refuses any file check cannot
  parse; respace skips district content and lines inside a hole [D:fmt-parse-gate].
- ~~**History file and fmt rewrite invalid UTF-8** as U+FFFD ([D:source-utf8]
  covers source files only).~~ — done: fmt refuses located and leaves the
  file untouched; history skips an invalid line from recall, writes it back
  byte-for-byte on every rewrite and says so once [D:history-utf8].

## Open findings, re-probed on main (2026-12-31)

Every open low from the bug hunts of October and November 2026 (hunt 3
rounds 1 to 7, hunt 4, hunt 5) was re-run on main at 90e9d97b. What
main has fixed is gone from this file. A tag names the round a finding
came from: R1 to R7 for hunt 3, H4 and H5 for the two after it.

### To fix before 0.1.0

The fix changes what a checking, running script observes: a value, an exit code, the bytes written or sent, whether a file checks.

#### R1-B formats

- **R2 TOML inf/nan/1e400 into a DNode field become strings** — Ok { f = DStr "inf" } / DStr "nan" / DStr "1e400" **Fix:** a fix (refuse, or a float) changes the value or whether the read succeeds.
- **R4 a :60 leap second refused** — Error not an ISO 8601 instant **Fix:** accepting it changes whether a read succeeds.
- **R1/R2/R4/R6 -0.0 round-trips as 0.0** — from json/yaml float -0.0 -> to json {"f":0.0}, to yaml f: 0.0 (a DNode from Yaml.parse keeps -0.0) **Fix:** fix changes bytes written.

#### R1-F regressions sweep

- **R1 a JSON int beyond int64 becomes a float in a DNode field** — { a = DFloat (1e+20) } (to json writes the digits back) **Fix:** a fix changes the value a script matches on (DFloat vs refusal/other).

#### Http client

- **R1 a Basic user containing `:` is sent silently** — Authorization: Basic base64("a:b:pw") goes out **Fix:** refusing changes whether the send succeeds / what is on the wire.
- **H4 the Http client comma-joins a header given twice in different casings** — wire has `X-A: 1, 2` **Fix:** fix changes the header lines sent.
- **R5/R6 the HTTP client refuses charset=windows-1252/cp1252/utf8 even for ASCII bodies** — Error "body in charset 'windows-1252'/'utf8', which weir cannot decode" **Fix:** accepting changes whether a read succeeds.
- **R5 NO_PROXY malformed entries over-bypass** — b3/get-local.weir with a dead proxy: NO_PROXY=127.000.000.001, =127.0.0.1/, =127.0.0.1/-1 each go direct (Ok 200); /64x does not **Fix:** fix changes which requests go through the proxy.

#### misc R1

- **R1 Path.glob with a NUL is silently empty** — Path.glob/globPattern "/etc/host\0*" -> [] **Fix:** raising instead changes whether the script fails.
- **R1 Path.newTempDir inside a plan really creates a dir** — Dir.exists true inside the plan, temp root gains a dir **Fix:** fix changes a filesystem effect.

#### serve

- **R1 serve passes status 600 and 101 to the wire; H5 Reply.text 100 is sent as the final response, 101 closes the connection** — raw.py s600/s101/s100: "HTTP/1.1 600", "101 Switching Protocols" + Connection: close, "100 Continue" then nothing **Fix:** a fix (500 + streamErrors, as status 99 gets) changes the bytes sent.
- **R2 an empty response header value is dropped** — raw.py emptyhdr: no X-Empty line **Fix:** wire.
- **H5 a handler can put two Content-Type lines on the wire via Reply.header in two casings** — raw.py twoct: "Content-Type: a/b" and "Content-Type: c/d" **Fix:** wire.
- **H4 a HEAD reply for a Stream body declares Content-Length: 0** — raw.py head-stream **Fix:** wire.
- **R2 lowercase `get` -> Get and a 10 KB method token -> Other** — raw.py lower-get, long-method: handler sees M=Get / M=Other "AAAA…" **Fix:** handler-visible value (a fix answers 400/501).
- **R2 `TE: gzip, chunked` accepted undecoded; chunked on HTTP/1.0; the Host port is unvalidated; R3 an HTTP/1.0 request with no Host reaches the handler** — raw.py te-gzip-chunked, chunked-http10, host-badport (Host: 127.0.0.1:99999), http10-nohost: all 200 from the handler
- **R4 CL+TE gives the handler a synthesized X-Content-Length** — raw.py cl-te: headers hold ("X-Content-Length", "3")
- **R2 chunk-size >= 2^31 answers a bare 500; R4 an overflowing chunk size answers 500 not 400** — raw.py chunk-2g, chunk-overflow: 500 with empty body
- **R4 `OPTIONS *` answers 404; `GET a` answers 405 `Allow: CONNECT`** — raw.py options-star ("unknown host" 404), get-a
- **R4 `req.query` partly percent-decoded despite "raw"** — raw.py query-raw: ?a=%41%2Fb -> Q=a=A%2Fb
- **R2 the request body is BOM-sniffed/charset-honoured and invalid UTF-8 becomes U+FFFD; R3 the UTF-16 charset body decode** — raw.py bom-body (B=abc), bad-utf8-body (a�b), utf16-body (B=abc)
- **R5 serve: a charset with control bytes decodes as UTF-8 instead of 415; the 415 body echoes an unbounded charset** — raw.py charset-ctl: 200; charset-long: 415 with a 3 KB body
- **R2 a declared chunk past maxBody waits out bodyTimeout (408) not 413** — maxBody=1KiB bodyTimeout=3s, chunk size 0x2000 declared -> 408 after ~8.7 s **Fix:** status on the wire and how long a slot is held.
- **H5 ServerBind.create accepts spellings it does not normalise** — "LOOPBACK" Ok but == Server.loopback false; " any", "::ffff:127.0.0.1", "01.2.3.4", "[::1]" all Ok; "127.0.0.1:80" refused **Fix:** normalising or refusing changes == and whether create succeeds.

#### formats: yaml / json

- **R2/R5 yaml's 500-level depth vs json's 100** — Yaml.parse of 150 levels |> to json writes JSON that `from json` refuses ("nests deeper than 100 levels") **Fix:** aligning the bounds changes which documents read or write.
- **R2 `from yaml` keeps refusing duplicate keys (JSON reads take the last)** *(refused today, would work)* — json {"a":1,"a":2} -> a = 2; yaml "duplicate key 'a'"
- **R3 one-line `--- {}` reads as a scalar** *(works today, would change)* — Yaml.parse ["--- {}"] -> DStr "--- {}" (also "--- []") **Fix:** a fix changes the value read.
- **R5 lenient on invalid YAML (`a: - b`, reserved indicators, raw NUL, a trailing empty `---`)** *(works today, would change)* — DStr "- b"; DStr "@b" / "`d"; NUL reads as "b c"; "a: 1\n---" reads as one document **Fix:** refusing them makes reads fail.
- **R5 valid YAML refused: escapes \/ \U \_ \e \0 \a \b \v \f, an escaped line break in double quotes** *(refused today, would work)* — b6/yaml-many.weir esc-*: "unsupported escape"
- **R4/R6 `a:\tx` "got a scalar" / reads as one string; R6 a tab right after `-`** *(works today, would change)* — b6 tabval: Yaml.parse -> DStr "a:\tx"; tabdash: DStr "-\tx" (no longer refused; one scalar, not a seq) **Fix:** a fix changes the value read.
- **R6 a multi-line quoted scalar followed by `# c` is refused** *(refused today, would work)* — b6 mlquoted: "content after the closing \""
- **H4 a plain key `-0:` writes back quoted** *(works today, would change)* — b6 negzerokey: to yaml writes `"-0": 1` **Fix:** bytes written.
- **R6 a typed int read of `00` refuses though 1.1 and 1.2 agree** *(refused today, would work)* — b6 int00: "'00' has a leading zero …" teaching refusal
- **R4 a BOM in a later stream document becomes key text** *(works today, would change)* — b6 bomdoc2: second document reads { a = None; b = None } for "\xEF\xBB\xBFb: 2" **Fix:** a fix changes the value read.
- **R5 1.0/1e2 into int refused** *(refused today, would work)* — "expected int, got '1.0' — declare the field float"
- **R1/R2 toml invalid files accepted via File.read (bare CR, bad UTF-8 -> U+FFFD, UTF-16 BOM); R5 a lone CR in TOML accepted** *(works today, would change)* — "a = 1\rb = 2" -> { a = 1; b = 2 }; "x\xffy" -> "x�y"; a UTF-16LE file with BOM reads **Fix:** refusing them makes reads fail.
- **R4 yaml keys over 1024 chars written implicit (PyYAML refuses)** *(works today, would change)* — b6/longkey.weir -> longkey-out.yaml: PyYAML "mapping values are not allowed here … column 1101" **Fix:** bytes written (explicit `? key` form).
- **H5 csv: int/float cells trim surrounding spaces even inside quotes while bool/Uuid/string do not** *(works today, would change)* — " 7 " -> 7, " 1.5 " -> 1.5; " true " and the uuid refuse; " x " kept **Fix:** one rule either way changes values or whether a read succeeds.
- **H5 a CRLF inside a quoted csv cell read via File.read comes back as LF** *(works today, would change)* — { a = "line1\nline2" }
- **R6 an ASCII document labelled utf-7 reads `+AOk-` literally** *(works today, would change)* — b6/utf7.xml via from xml: { v = "caf+AOk-" } (the Http client refuses charset=utf-7)

#### strings / regex / rendering

- **H4 an explicit surrogate atom (`\uD83D`, `\p{Cs}`) ends a match mid-pair and yields a lone-surrogate string** *(works today, would change)* — rmatch "(\uD83D)" "😀x" -> Some [U+FFFD on output]; rsplit "\uD83D" "a😀b" -> ["a"; <lone low surrogate>"b"] **Fix:** a fix changes match results.
- **H4 `(?i)` does not fold astral letters** *(works today, would change)* — isMatch "(?i)𐐀" "𐐨" -> false
- **H4 a `1e-400` literal is `0.0` while `1e400` is a parse error** *(works today, would change)* — b7/tiny-float.weir prints 0.0; huge-float.weir "float literal out of range" **Fix:** refusing the underflow makes a checking file fail.
- **R3 no `[[:alpha:]]` in globs** *(refused today, would work)* — `[[:alpha:]]b` -> [] (`[a-z]b` matches)
- **R2 `Instant.now () - d` infers `d` as Instant** *(works today, would change)* — `let ago d = Instant.now () - d` then `ago 5s` -> "expected Instant, got Duration" **Fix:** a different default changes which programs check.

#### paths / plans

- **R5 File.delete of a link to a dir says "is a directory"** *(works today, would change)* — "File.delete: …/linkdir is a directory — Dir.delete removes a directory" **Fix:** deleting the link changes a filesystem effect.
- **R5 physical `..` diverges from the kernel (`x/../x` on a file, `new/../w.txt`, dangling link, link loop)** *(works today, would change)* — all four read or write where cat/sh answer ENOTDIR, ENOENT, ENOENT, ELOOP **Fix:** following the kernel makes these fail.
- **R5 Path.under is logical inside `within cd`** *(works today, would change)* — cd through a symlink, Path.under "." "../escape.txt" judged against the link path while File.write "../probe.txt" lands in the link target's parent
- **R5 Dir.deleteAll "LA/.." / "." removes the cwd's contents (rm refuses)** *(works today, would change)* — both Ok and the directory is emptied **Fix:** refusing changes a filesystem effect.
- **R3 File.stat of a link refused after a write to its target; listing any ancestor of a captured write refused** — both "known-after-apply"

#### signals / cancellation / scopes

- **R4 `exit` reached through a function inside `always` passes the check (ends the cleanup early)** *(works today, would change)* — checks, exits 3, the rest of the cleanup never runs **Fix:** a check error makes such a file stop checking.
- **R2 a cancelled File.write loser leaves an empty new file** *(works today, would change)* — the losing arm's file exists after the race **Fix:** removing it changes a filesystem effect.
- **R6 an inherited SIG_IGN SIGQUIT is kept without a tty** *(works today, would change)* — b9/sigign.weir run with QUIT ignored: the child's SigIgn mask is 0x4 **Fix:** resetting it changes the disposition children start with.

#### checker / parser / fmt / cli

- **H5 a bare top-level `cmd | bytes` statement is admitted and prints `<3 B>` to stdout** *(works today, would change)* — prints "<3 B>", rc 0; the same line in a function is [discard], and as a block value "print will not render Bytes".
- **H5 a `from` state binder the body never reads is not flagged by the unused-binding law** *(works today, would change)* — b10/from-unused.weir checks clean **Fix:** flagging it makes a checking file fail.
- **R5 a lone CR in a `//` comment ends the line (the rest runs)** *(works today, would change)* — `print "one" // c\rprint "hidden"` prints "hidden" **Fix:** any fix changes which statements run.

#### REPL at a pty

- **R3/R4 Self.prompt keeps a trailing bare CR at EOF** *(works today, would change)* — b10/prompt-cr.weir with stdin "answer\r": "answer\r"
- **R3 a child after a partial Self.stdin loses 64 KiB** — after Seq.head of 200,000 lines, `wc -l` sees 187,229
- **H4 a timer in an arm fires up to 1 ms early** — 14 of 600 `Duration.sleep 10ms` calls in pmap arms measured under 10 ms

### Open, and no script observes the fix

Message wording, generators, the REPL and editors, performance.

#### R1-B formats

- **R1 `f = 1e400` in TOML refuses "expected float" (name the overflow); R6 same** — "expected float, got '1e400'"
- **R1 out-of-range year says "not an ISO 8601 instant"; R4 an instant past 9999 after offset** — same generic message

#### R1-F regressions sweep

- **R1 `from json seq<Map<string,int>>` says "unknown type 'Map'. Did you mean 'Op'?"** — `from json list<Map<string, int>>` -> "unknown type 'Map'. Did you mean 'Map'?" (seq<> slot now teaches list<>)
- **R1 `Env.need ""` double-spaces; --can prints `reads  (Env.getOr)`** — b2/env-need-empty.weir "Env.need:  is not set"; b2/env-getor-empty.weir --can "reads  (Env.getOr)"
- **R1 argv renderer shows `sh -c exit 3 x` without quoting; H5 argv in "command failed"/"expected exactly one line" rendered unquoted** — "command failed with exit code 3: sh -c exit 3 x a b"; "'printf **Fix:** line' expected exactly one line".

#### Http client

- **R6 a CR in an Http.expect snippet renders as a space** — "answered 404: line1 line2"
- **R2 Http.expect redacts userinfo only, query-string tokens print; R3 show of a request prints query tokens** — ?token=SEKRET printed; userinfo now `***@` (that half FIXED)
- **H5 a response cut short of its Content-Length says "closed the connection before answering"** — b3/short-body.weir
- **R6 an IDN-rejected host quotes .NET text direct** — "Request Uri's host could not be Punycode encoded."
- **H5 a proxy answering non-HTTP bytes is reported as the ORIGIN answering garbage** — b3/badproxy.py garbage: "origin.example.test answered with something that is not HTTP"
- **R3 a blackholed (timing-out) proxy still names the target** — b3/badproxy.py hang: "timed out after 3s reaching origin.example.test"
- **H5 CR/LF/NUL in a secretHeaders/auth value refused without the promised byte offset** — "carries a CR byte in its value" — no offset
- **R7 display masking over-masks a URL whose query holds @host.tld; R6 `http://h\@evil/` hides the host** — "http://***@host.tld", "http://***@evil.test/"
- **R3 --can says "url not statically known" for `{ Http.get "lit" with … }`** — b3/can-lit.weir

#### misc R1

- **R1 Path.under with a NUL gives a raw .NET message** — "Null character in path. (Parameter 'path')"
- **R1 X fmt rewrites `within lock lf timeout=t` to `timeout = t` (also after an interpolated path)** — b4/fmt-lock.weir (result still checks)

#### schema add / schema types

- **R1/R2/R3/R4/R5 `{}`, items-less array draft string; `additionalProperties: true`, `type: object` without properties, x-kubernetes-preserve-unknown-fields draft string pairs (DNode fits)** — sch/srv/open.json -> any: Option<string>, arr: list<string>, extra/noprops/pres: list<string * string> (each with a note)
- **R5 gen types: `additionalProperties: true` beside declared properties drops extras without a note** — no note
- **R1 a required+nullable field drafts Option so to json omits a required key** — still Option<string>; a note now says so and names DNode
- **R1 `schema types --as Thing` colliding with a def name silently makes Thing2** — pub type Thing2, said only in the "read with" line
- **R1 a top-level array schema generates only the element type, with no note** — no note in the file; the CLI hint reads "from json Toparr.list<Toparr>" (malformed spelling)
- **R2/R3 a mixed-enum note lists values unquoted; empty enum "an enum of  —"** — "(1, 1, x)", "an enum of  — drafted string"
- **R3 `const` object/array drafts string with a false note; `format: int-or-string` without type -> string, with type integer -> int silently** — "unconstrained in the schema — drafted string"; ios2: Option<int> no note
- **R3 a `$ref` against the root `$id` URL refused as cross-document** — "does not point into this document"
- **R3 a definitions-only root "not a schema"; R5 an OpenAPI document root refused** — "valid JSON, but not a schema"
- **R2/R4 patternProperties refused; a boolean schema `true`; draft-07 tuple `items`; annotation-only keywords (ruled low); `dependencies`** — sch/srv/patprops,booltrue,tupleitems,annot,deps.json: each refuses the whole schema
- **R4 a `pattern` inside a oneOf alternative has no note** — p drafted DNode, no "not enforced: pattern"
- **R5 `$ref "#/$defs/a%2Fb"` lacks RFC 6901 decoding** — "'$ref' to 'a%2Fb' does not resolve" (the ~1 form resolves)
- **R5 a wrong $ref-sibling note when the sibling is only `required`; a conflicting sibling type silently wins** — a gets the generic "siblings that are not both objects" note; b ($ref + type: string) drafts A with no note
- **R6 `type: string` + `enum [x,y,null]` and `type [string,null]` + `enum [x,y]` draft Option with a "required and nullable" note; `type: number` + `format: uint64` drafts float** — sch/srv/enumnull.json

#### lock / restore / add

- **R1/R4 restore/verify on a symlinked artifact blames "tampered or hand-edited"** — sch/proj: "the lock records path 'schemas/open.json', which escapes .weir/ … this lock was tampered with or hand-edited"
- **R4 kind/path mismatches (a schema under modules/) accepted** — sch/proj4: lock path edited to modules/ap.json -> verify "ok", restore "present"
- **R2 the contract fetch's HTTP-status failure after a redirect names the original URL** — "http://127.0.0.1:…/r answered 404" (the 404 came from /moved/target.json)
- **R3 `add` accepts plain http:// sources** — every schema add above was http://, no warning

#### command signatures

- **R5 uutils clap `--x <V>` defeats abbreviation detection (`ls --almost`, `date --dat`); `[alias: --utc]` unrecorded** — all three warn "unknown flag"
- **R5 ambiguous prefixes reported "unknown" without candidates; `--f x` suggests `-f`** — `git rebase --auto` -> "Did you mean '--onto'?", `--f x` -> "Did you mean '-f'?"
- **R5 did-you-mean ties (`--autosqash` -> `--autostash` only)** — sig/flags.weir
- **R5 `chmod -x` mode operand read as a flag; `ps --no-headers/--sort`; `sha256sum -b` hidden; awk program text doesn't end options** — each warns unknown flag
- **R5 regeneration moves the lock entry; the `generated … on <date>` line guarantees a diff** — `weir sig update ls`: lock entry moved to the end; file line 2 carries today's date
- **R5 git Globals after the subcommand pass (FN)** — `git log --no-pager -1` no warning (log is in `unchecked`);
- **R6 skill/snice -KILL/-STOP warn; micro's `-<option> value` not detected as open; unzip -Z warns** — sig/flags.weir
- **R6 the cmd-not-found did-you-mean for a missing `fx` suggests '['** — sig/fx.weir
- **R6 apt-get/apt/man "found no flags"** — `weir sig add apt-get` / `man`: "found no flags to record"
- **R6 git submodule/bisect get no cases** — `git submodule --bogus`, `git bisect --bogus` no warning
- **R5 sig docs drop a CR / double escapes; R6 a flag with invalid UTF-8 is cut at the bad byte, NUL in a doc double-escaped; R7 `d\e[31moc\a` -> `doc\\x07`; H5 clap repeat marker leaks into the doc** — sig/fakebin/faket -> .weir/sigs/faket.weir: "has aCR inside", `\"hi\"`, `a\\x00NUL`, flag `bad`, `/// doc\\x07 colour`, `/// ...     More output`

#### serve

- **R4 a bad-response-header streamErrors entry lacks the path** — "response header 'Bad Name' cannot be sent — …" (the status-99 entry has "on GET /s99")
- **H5 the partial-config-literal error does not name ServerConfig** — "no declared record has exactly the fields: bind, handler, port"
- **H5 the announce line says http://0.0.0.0:<port> for Server.any and http://[::]:<port> for ServerBind.create "::"** — b5/announce-any.weir, announce-v6.weir

#### formats: yaml / json

- **R6 `a: |\n\t x` says "needs an indented block"** — b6 blocktab
- **R6 `0x1F` into a float field says "expected float"; `1e400` into a float field says "expected float", not out of range** — b6 hexfloat, bigfloat
- **R6 `from yaml seq<Yaml>` refused as an untagged union** — b6: `from yaml stream DNode` -> "'DNode' is an untagged union" (check time; additive if admitted)
- **R3/R4 the jsonl depth error doesn't name the line; R4 invalid-JSON errors carry no position, JSONL errors don't name the line; R3 invalid JSON under a Secret-holding type reports no position** — a 121-deep line 2 -> "from jsonl: not valid JSON: {…}"; "from json: not valid JSON: {\x0a …" ; "<excerpt withheld: the type holds a Secret>"
- **R2 `from jsonl` refusal echoes the whole offending line (600 KB)** — error text is 600,042 chars for a 600 KB line
- **R4/R5 `[<Wire "">]` refused** — check error "'Wire' refuses an empty wire key" (additive if admitted)
- **H4 a `yaml` block refuses `{}` and `[]`, which `to yaml` writes** — "flow style is outside the yaml subset" (check time; additive if admitted)
- **H4 inferShape tells you to read a top-level open mapping as a pair list, a slot the parser refuses; same for an array of arrays** — "read it as 'list<string * string>'" / "'list<list<int>>'"; b6/slot-pairs.weir, slot-nested.weir: both slots are parse errors (Map<string, string> works)
- **H5 `#infer … |> from csv` drafts a uuid column as string** — piped REPL + #save: type R = { id: int; u: string }

#### strings / regex / rendering

- **R3 `show` prints `\r` but string literals have no `\r` escape** — "'\r' is not an escape (the escapes are \" \\ \n \t \e \u{…})"; b7/show-escapes.weir shows CR as \r
- **R4 `show` escapes CR not ESC so `print (show x)` passes SGR** — b7/show-escapes.weir, print-tty.weir under script(1): ESC [ 3 1 m goes out
- **H4 `Seq.item` at 2^31 or past says "out of range" on an endless seq** — "item: index 2147483648 is out of range"
- **R5 data-escape ambiguity: U+2028/U+200B pass while U+202E is escaped** — error text keeps U+2028 and U+200B raw, writes ‮; `\` is now doubled (that half FIXED)
- **R1/R3/R4 at a tty weir emits `ESC[?1h ESC=` and never resets it** — script(1) + od: emitted at start, no reset at exit
- **R4 `print` escapes LRM/RLM (mangles RTL) while ZWSP, a mid-string U+FEFF and the soft hyphen pass** — b7/print-tty.weir under script(1): ‎, ‏, ‮ written as text; E2 80 8B, EF BB BF, C2 AD raw

#### paths / plans

- **R6 `File.copy "g.txt" "g.txt/x"` says "no such directory" for a file** — b8/paths.weir
- **R4 Copy/Move read their source at apply (the snapshot line covers WriteFile only)** — the copy holds text written after the plan was built; no doc line found for it

#### signals / cancellation / scopes

- **R2 re-acquiring one's own lock says "(held elsewhere)"** — b9/lock-twice.weir
- **R2/R3 a pfirst loser's failing `always` says "the cleanup ALSO failed … (the original error wins)" with no original** — b9/pfirst-loser-always.weir
- **R5 SIGHUP shown "(signal 1)" while TERM is named** — b9/sig-hup.weir "exit code 129 (signal 1)"; sig-term.weir "143 (SIGTERM — terminated)"
- **R6 the `[for … ->]` hint suggests `do`** — `let xs = for x in [1; 2] -> x * 2` -> "a for header ends with 'do'"; for-hint1.weir `[for x in xs do x * 2]` -> "expected unit, got int"

#### checker / parser / fmt / cli

- **H4 `weir fmt` refuses valid layouts: `let first =match 1 with` + arms** — b10/fmt1.weir runs ("one"); fmt: "the layout does not settle — a bracket is likely mismatched"
- **H4 the seq coverage witness for `[]` + `x :: []` says `_ :: _`** — "missing: _ :: _"
- **H4 `weir check` is quadratic in the sequential lets of one block** — b10/lets1000.weir 188 ms, lets4000.weir 5.5 s
- **H5 check on a chain of `{| rN with aN = n |}` links is superlinear** — 117 ms, 387 ms, 2.0 s
- **H4 a check warning for Seq.initInfinite flowing into a forcing member** — `Seq.initInfinite … |> Seq.length` checks clean
- **H5 `FOO=(expr) cmd` is refused as "unbound variable 'FOO'"; `$@HOME` hint says "use $x"; `$_X` -> "Did you mean 'cd'?"** — b10/env-expr.weir, splat-home.weir, underscore-var.weir
- **H5 a redirect to "" reports the cwd as "is a directory"; a redirect failure is located at the path atom** — b10/redirect-empty.weir ">: /work/tmp/backlog/b10 is a directory"; redirect-fail.weir located at 1:8 (was `| into`, now `>`)
- **H5 a second `from` in a loop head is reported as "unknown format 'd'"** — b10/from-twice.weir
- **H5 a reifier after `|>` or a value head gets "unbound variable" or the PATH-program teaching** — b10/reifier-value1.weir "unbound variable 'line'"; reifier-value2.weir "'line' is a reifier, not a PATH program"
- **H5 `{| r with a.x = 5 |}` is a bare parser expectation** — "Expecting: '='"
- **H5 `check --json` gives the Debug.peek warning the placeholder code "warning" and no end position; the `-e` warning has no position** — {"line":1,"col":9,"severity":"warning","code":"warning",…}; -e prints "warning: Debug.peek is a debugging aid" with no position
- **R5 a full-disk stdout error doesn't name stdout** — b10/out.weir > /dev/full: "out.weir:1:1: error: No space left on device", rc 1
- **R6 config.json errors show raw .NET text** — "'tru' is an invalid JSON literal. Expected the literal 'true'. LineNumber: 0 **Fix:** BytePositionInLine: 14.".
- **R3 the source-echo caret misaligns once escapes expand** — b10/caret-esc.weir under script(1): the echo shows "a\x1bb" but the caret stays under column 17
- **H4 the REPL pty probes read the developer's own init.weir** — tests/lib/ptysession.py sets no XDG dirs; 8 of 25 tests/repl probes mention XDG_CONFIG_HOME
- **binary-size section: e2e port flake — the Http echo-server cell picks a fixed-range port without claim-and-retry** — 14665 `hport=$((21000 + RANDOM % 2000))`
- **R1 `Seq.fold` string concatenation is quadratic (name Str.join in the docs)** — `weir doc Seq.fold` and the guide carry no such note
- **R1 `File.write` buffers the whole seq** — peak RSS 237 MB at 1M lines, 857 MB at 4M lines (baseline 96 MB)
- **R1/R4 adapter RSS is 19–46x the input; `from jsonl |> to json` ~14x** — 9.4 MB of JSON -> 311 MB peak; jsonl-tojson.weir: 9.2 MB -> 230 MB peak
- **R1/R2/R4 `fmt` is slow on large files** — perf/fmt20k.weir (20k lines): fmt --check 2.5 s, check 0.66 s (no v0.0.74 baseline run)

#### REPL at a pty

- **R7 the Delete key (ESC[3~) does nothing; Alt+Backspace (ESC DEL) abandons the buffer** — "abXc" still printed after Delete; the line is dropped after ESC DEL
- **R6 long strings are clipped with `…` and no hint even with `#echo all`** — 3000-char string echo ends `…"`
- **R6 with types off an anonymous function echoes `<fun>` (repl.md says `<fun> : ty`)** — "<fun>"; docs/repl.md:251
- **H4 #save: renaming an unused `x` to `_x` collides with an existing `_x` and drops its reader** — piped REPL (`let _x = 1`, `let x = 2`, `print (show _x)`, #save): the file holds only `let _x = 2`
- **R4 `yaml schema=` messages: mixed `[integer, object]` says "expects integer"; a seq item error lacks its index** — "field m expects integer, got string"; "field xs expects integer, got string ('two')"
- **R4 a `sig` lock entry with an http url is restored from it (docs say sigs can't be restored)** — rs/: lock url edited to http://127.0.0.1/faket.weir -> "sig faket: restored from http://…"; docs/tooling.md:332
- **R1 a captured Http.send returns a status-0 placeholder inside a plan — undocumented** — b4/plan-http.weir prints "status in plan: 0"; no doc line found (GUIDE, reference, skill)

### Not re-probed

Needs Windows or macOS, a real terminal, an editor client, a scale or a race this run did not build; or the report was too vague to re-run.

#### command signatures

- **R5 `bat cache --build`; R6 gpg prefixes (`--detach-sig`)** — bat and gpg are not installed here
- **R5 LSP hover on `curl --retry` shows weir's retry keyword doc** — needs an LSP client session
- **R5 `weir add sig` over 100 hanging subcommands (240 s); R5 did-you-mean O(sig flags); R6 `weir add sig git` probes 2x base; R6 4 MiB help line; R6 unremovable probe subdirectory / probe dirs 0755; R6 binfmt_misc under the shim** — run time over 10 s, or needs a setup not attempted

#### formats: yaml / json

- **R5 misleading YAML flow refusals; R6 the two-document Yaml.parse message** — flow shapes all say "flow style is outside the yaml subset"; two documents say "reads one document; this input has 2 documents — split on '---' and parse each" — the original complaint is not specified enough to judge

#### strings / regex / rendering

- **H4 Instant.parseWith compares an astral literal in the format per UTF-16 unit** — same emoji matches, a different one does not — no observable fault found

#### paths / plans

- **R2 `within tmp` in-plan capture compares paths as written** — needs a temp root reached through a symlink or a case-insensitive volume

#### REPL at a pty

- **R7 a CRLF paste submits early** — "let a = 1\r\nprint …" typed raw runs as two entries and prints 2; with bracketed paste on, a real paste takes another path

#### NOT-PROBED

- **Windows / macOS: Windows tree-kill of MSYS grandchildren; R6 wide Seq.pfirst over `| complete` on Windows; R7 transient .weir.lock on Windows; R3 FIFO polling and /proc walk off Linux; R6 Dir.copy of a socket on macOS; R6 malformed proxy variable off Linux**
- **interactive terminal: R1 REPL paste redraw cost, history O(size), wide table echo; R2 REPL directive/alias echo raw, TtyErrWriter per write, REPL sanitizing pty pin; R2 fast-typed multi-line input; R3 #help prints init `///` raw, iutf8 backspace, third ^D, spinner over a prompt, ^C inside a serve body; R4 spinner items, tty Self.prompt lone ESC, ^C at a trap script; R5 ^C at weir-in-weir, REPL ^C on a captured command, bindings kept before a failure; R6 second ^C in a cleanup, #types off + Alt+Enter; R7 ^D during an eval, history/indent/Home+Backspace/smart-indent/queued-indent/`$$<<<` completion; H5 break-prompt items**
- **LSP / DAP client needed: R1 semanticTokens re-analysis; R2 completion at a negative position; R5 hover on `curl --retry`; R6 interpolation hole offers REPL directives; H4 the three hover items, "Qualify all bare names", definition/documentLink on a degenerate URI; H5 `weir dap` fractional seq**
- **size or run time: R1 HTTP response > 2 GB / 600 MB RSS; H5 2 GiB `| bytes` cap message; R5 100 hanging subcommands; R2-R6 perf lines needing a v0.0.74 baseline or 1e6+ inputs (pipe-read cut, Self.stdin, Self.prompt per byte, piped REPL exponent, serve RSS, Str.join RSS, F# list walks, tryIndexOf walk, nested fan-out set-up, 1e6 failing arms, NO_PROXY re-parse, within/always per iteration, plan guard, symlink chains, glob with 400 `..`, YAML 1e6 round trips, cleanup shim with 10k args, fmt 200k lines); `from table` streaming from stdin**
- **race or limit set-ups not built: R2 pmap arm stuck on an orphan's pipe, teardown cutting a lazy stdin producer; R3 child exiting 130 delays weir, piterWith 1000 under a pid cap, group SIGINT grandchildren (bash parity); R4 signal during EPIPE teardown, third signal of another kind, concurrency.md boundary list; R5 interleaved stderr across arms, stdin gate fairness, one TERM with an arm in an uncut call, pid-cgroup exhaustion; R6 every pfirst arm group-killed in a cleanup; R7 pool abort at the pids limit, SIGHUP handler over 250 ms, stuck pool work, 32-bit ELF under the shim, failing lazy `$(a** — b)` in a cleanup, Dir.copy past PATH_MAX, vanished entry mid-copy, add without flock
- **other: R1/R4 `insecure = true` through a cross-host redirect (needs two TLS origins; no doc line links the two); R3 hardlink check scope; R5 schema behind basic auth 401 on restore (follows from [D:lock-no-userinfo]); R6 IDN host through a proxy; H4 `[re-enumeration]` printed three times (no repro on file); H4 `cd` inside a value-headed pipe's producer (shape not given); H4 #save alias and `yaml schema=` items; H4 unit-test flake; R1 F3-serve e2e flake**

## Parked by ruling: binary size (2026-10-16, PLAN-binary-size.md)

- **`builtinDocs` as data** — the ~400-entry docs table compiles into one
  287 KB method plus 118 KB / 57 KB static initializers (Builtins, Parser);
  moving it to an embedded data resource saves ~0.25–0.35 MB. A mechanical
  refactor of ~1,580 lines; ruled "only if size starts to matter".
- **`from xml` on System.Xml — 1.09 MB (parked 2026-10-18):** measured by disabling `XmlReader.Create`/`XDocument.Load` (18.10 → 17.01 MB, ~6%); stubbing the writer and the DTD parser saves only 8 KB, the rest is the reader's settings-driven branches the trimmer cannot prove dead. Options when size matters: a weir-owned reader for the subset (elements, attributes, text, the five entities and character references, no DTD — ~300–400 lines like Yaml.fs/Toml.fs, est. ≤60 KB, ~−1.0 MB net, the existing tests as the pin), or drop `from xml` with a refusal teaching `yq -p xml -o json` / `dotnet msbuild -getProperty` + `from json`. Ruled: park (user). Audit: /output/tmp/h3r4f-audit/.
- **gRPC via grpcurl — doc parked (2026-10-18):** no native gRPC (estimate: MVP unary + server streaming ~4–6k lines, +150–300 KB); the chosen path is a verified guide section on calling services through grpcurl. Blocked on a reachable gRPC server (the sandbox proxy blocks grpcb.in / grpc.postman-echo.com; a local test server needs a download). Verified offline with grpcurl v1.9.3: no compact output mode (`-format json|text`; streamed pretty objects vs `from jsonl` untested); `-expand-headers` takes `${NAME}` from the env so credentials stay out of argv; `-d @` reads the request from stdin; `-import-path`/`-proto` list/describe without reflection; dial failures and `-max-time` deadlines exit 1, readable stderr, `| complete` captures them. Scratch /output/tmp/grpcurl-doc/.
