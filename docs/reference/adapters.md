# Adapters

`from` reads a data format into a type you declare; `to` writes one.

| format | read | write |
|---|---|---|
| `json`, `jsonl`, `yaml`, `csv` | yes | yes |
| `toml`, `xml`, `table` | yes | no |

You always name the format. `from json T` reads one document, however
many lines it spans. `from jsonl T` reads one document per line
(skipping blank lines) and keeps the kind of its lines: a list of lines
gives a `list<T>`, a seq a `seq<T>`.

```weir
type Peer = { host: string; port: int }

let peer = ["{\"host\": \"a\", \"port\": 9000}"] |> from json Peer
print $"{peer.host}:{peer.port}"

let peers = ["{\"host\": \"a\", \"port\": 1}"; "{\"host\": \"b\", \"port\": 2}"] |> from jsonl Peer
print $"{peers |> Seq.length} peers"
```

Writing mirrors reading:

- `to json` writes one minified document. A record is an object, a seq
  an array, built in memory (one line can't be streamed).
- `to jsonl` writes one document per element, keeping the kind: a
  list of records gives a list of lines, a seq stays lazy.

Strings escape only what JSON requires (`"`, `\`, control characters).
`<`, `&`, `'` and non-ASCII are written as-is; characters beyond the
BMP as a `\uXXXX` surrogate pair. Each format reads back what it
writes: `to json |> from json T`, `to jsonl |> from jsonl T`.

```weir
type P = { a: int }
{ a = 1 } |> to json |> Seq.iter print
[{ a = 1 }; { a = 2 }] |> to json |> Seq.iter print
[{ a = 1 }; { a = 2 }] |> to jsonl |> Seq.iter print
```

(prints `{"a":1}`, then `[{"a":1},{"a":2}]` — one array document —
then the two NDJSON lines.)

## Which field types are allowed

A field is one of:

- a scalar (`int`, `float`, `string`, `bool`)
- a `Uuid`, a `Secret`, or an `Instant`, `Duration` or `Size` with
  its codec ([below](#which-types-serialize-automatically))
- a [validated type](types.md#validated-types) over one of those
- a record, declared or anonymous (`{| name: string |}`), whose fields
  are all of these types
- a tagged union ([below](#documents-in-several-shapes))
- a `DNode`, which keeps that part of the document untyped
- an `Option` of one of these types
- a `seq` or a `list` of one of these types
- a `Map<string, T>`

The rule applies recursively. A self-referential record is a check
error naming the cycle.

- A top-level JSON array is spelled in the type: `from json list<Peer>`,
  or with the record inline, `from json list<{| host: string |}>`. The
  element is a record; `list<int>` in the slot is refused.
- `float` fields accept integer-looking numbers (JSON has one number
  type).
- A missing or `null` array, mapping or `Map` field reads as empty,
  as `from yaml` reads it. Declare the field `Option` to tell an
  absent one from an empty one.
- A value that does not fit is refused naming its line and field
  path: `from json: line 4: inner.n: expected int, got '1.5' — …`.
  `from jsonl` counts its elements as lines, blank ones too. Under a
  type that holds a `Secret` a refusal that would quote the document
  keeps its place and withholds the rest.
- Unknown keys are ignored on read.
- `[<Wire "key">]` maps a key that isn't a legal weir identifier. Two
  fields mapping to the same key are an error at the declaration.

## Documents in several shapes

A **tagged union** reads documents whose shape depends on one field.
`[<Tag "kind">]` on the union names that field.

- Each case carries a declared record, or nothing for a tag-only
  document.
- The tag value is the case name; `[<Wire "v1">]` on a case overrides
  it.
- Works in JSON and YAML, top level or nested: `from jsonl KDoc` reads
  mixed NDJSON, `from json list<KDoc>` a mixed array.
- One `[<Other>]` case (`of string`, or no payload) catches unknown
  tags instead of raising. Without it, an unknown tag is an error.
- A document with no tag field is always an error: it's malformed, not
  unknown.
- Writing puts the tag first. An `[<Other>]` value can't be written.

Unions without a tag aren't supported; the error suggests `[<Tag>]`.

## Keys that are data

`Map<string, T>` reads an object keyed by IDs, as a field or as the
whole document (`from json Map<string, int>`; `T` is anything a field
can hold). `to json` writes the object back.

- Keys are strings at the JSON boundary. A `Map<int, T>` is fine
  elsewhere in the program; convert its keys with `show` to write it.
- Entries iterate in key order.
- For duplicate keys, the last one wins.

```weir
let counts = ["{\"b\": 2, \"a\": 1}"] |> from json Map<string, int>
counts |> Map.pairs |> Seq.iter (fun (k, n) -> print $"{k}={n}")
```

## YAML

`from yaml T` takes the same shapes as JSON, except `Map<string, T>`
fields, which yaml refuses both ways. Use a seq of pairs,
`seq<string * T>`, instead.

### Scalars and layout

- Quoting decides the type, both ways: `rate: 1.5` is a number,
  `"1.5"` a string.
- Null is an empty value or plain `null`, `Null`, `NULL`, `~` (YAML
  1.2 core schema): `None` in an `Option` field, an error in a required
  one. `"null"` is a string.
- Indentation is spaces only. A tab where indentation is read is an
  error naming the line; a tab before `#` starts a comment, like a
  space.
- A tab separates a key from its value as a space does
  (`key:<TAB>value`).
- A plain value trims only spaces and tabs, so a no-break space or
  U+3000 stays in the value.
- A quote starts a quoted value only where a value starts. Inside a
  plain value it is a character like any other: `who: it's me # note`
  reads `it's me`.
- A block scalar's header, or a quoted value, may start on the line
  below its key or dash (`key:` then `|` on the next line). It is read
  as if it sat on the key's line: its content, and an indentation
  indicator, are measured from the key.
- A block sequence may be indented under its key or sit at the key's
  column (kubectl's `items:` then `- apiVersion: v1`).
- Sequences may nest on the dash line (`- - x`, any depth), read as
  PyYAML reads them. A `yaml` block takes the same forms.
- Text after a quoted value's closing quote (`'a'b`) is an error.
- A plain value holding `: ` (`f: a: b`) is an error, as in every YAML
  reader. Quote it.
- Of the flow collections only the empty ones, `{}` and `[]`, are
  read. Populated flow (`{a: 1}`, `[1, 2]`) and anchors are errors.
- A merge key (a plain `<<:`) is an error: weir does not merge, and
  another reader would. Quote it (`"<<":`) for a key of that name.
- `---` and `...` stand on a line of their own. Content after one on
  the same line (`--- {a: 1}`) is an error.
- A document with no content is skipped: two markers in a row, a
  trailing `---`, or a document of comments only. It is not counted by
  `from yaml stream` and is not read as null.
- A byte order mark at the start of the input, or of a document, is
  skipped.
- `bool` is exactly `true` or `false`.
- An input element that holds line breaks counts as several lines, as
  for json and toml.

### YAML numbers

Numbers follow YAML 1.2's core schema, which differs from the YAML 1.1
readers many tools still use (PyYAML, kubectl's go-yaml v2). A `DNode`
node (`Yaml.parse`, `yaml patch`) keeps a number's original text where
the two disagree, so `to yaml` writes it back unchanged.

| input | weir reads | in a `DNode` |
|---|---|---|
| `0x1F`, `0o17` | int | text kept |
| `.inf`, `.nan` | number | a `DStr` that writes plain (no finite value) |
| `0644` | decimal 644 (1.1 reads octal 420); into an `int` or `float` field it's an error | text kept, so a Pod's `defaultMode: 0644` survives |
| `1e5`, `+.5`, `3.10` | float | text kept (1.1 reads `1e5`, `+.5` as strings; a short git SHA can be `1e5`) |
| `1e400` | too large for a float | a `DStr` that writes plain |
| `0x`/`0o`/decimal integer beyond int64 | — | a `DFloat` |
| `1_000`, `0b101`, `1:20` | string (1.1-only forms) | a string; one read from a document is written back as it was, one built in weir is quoted so 1.1 readers agree |

For a leading zero in an `int` field, write `0o644` (octal), `644`
(decimal), or quote it (string). `to json` writes the value: a float
as a number, an integer as its decimal digits.

### Multi-line strings

A quoted scalar may continue on deeper-indented lines, as in kubectl's
long `message:` values:

- the closing quote ends it
- each line break folds to a single space
- an empty continuation line becomes a newline
- the folded value stays a string

Literal block scalars (`key: |`, `key: |-`) read as strings. An
indentation indicator (`|2`, `|2-`, which kubeconfigs sometimes carry)
sets the content's indentation relative to the key, so the first line
can keep leading spaces. Folded scalars (`>`) and `|+` are not
supported. `|` means the value ends with one newline and `|-` with
none, both reading and writing. A `yaml` block literal takes no
indentation indicator.

### Streams

`from yaml stream T` reads a `---`-separated stream, each document as
`T`. An empty stream gives zero documents. For a mixed bundle such as
a Kubernetes apply file, use `from yaml stream KDoc` with a tagged
union: `stream` means many documents, the union picks each one's
shape.

### Writing

- `to yaml` writes one document: a record is a mapping, a seq a
  sequence document, a seq of pairs one mapping.
- `to yaml stream` writes one document per element.
- An all-`None` record is `{}`, an empty seq `[]`, so no document is
  empty.
- A `None` record field is left out; a `None` value in a seq of pairs
  is written as `null`, so the key reads back.
- A seq of pairs or `DMap` holding a key twice is refused by `to yaml`
  and `to json`, naming the key. Reading JSON into a seq of pairs keeps
  the last value of a repeated key, at the first key's position.
- A multiline string is written as a block scalar (`|`, or `|-` when
  it ends without a line break), its later lines indented as they are.
  It is written quoted, with `\n` escapes, when its first line starts
  with a space or tab, when it ends in more than one line break, or
  when it holds other control characters.
- A seq inside a seq nests block-wise under a bare `-`; one a document
  wrote on its dash's line (`- - x`) is written back there. Empty
  collections are written as `[]` and `{}` at any depth, so `Some []`
  reads back as `Some []`.
- Record fields are written in declaration order; a `DMap` keeps the
  order you gave it.
- A float in exponent form gets a dot and a signed exponent
  (`1.0e-05`), which 1.1 readers need to see a number.
- An integer beyond int64, held as a `DFloat`, writes back its
  original digits (through `try` too). Read into an `int` field it's an
  error suggesting `DNode`, since a `float` would round it.

Strings that any YAML 1.1 or 1.2 reader would type differently are
quoted, keys included:

- number forms: `007`, `1e5`, `+.5`, `0x1F`, `1_000`, `1,000`,
  `8080:80`
- dates and timestamps: `2026-12-30`
- booleans: `yes`, `on`, `y`, `N`, …
- the null forms, `.inf`, `.nan`
- the merge and value keys `<<` and `=`

A string that starts with a digit but is none of these stays plain: a
short SHA (`9f91e45`), a version (`1.2.3`), a quantity (`100m`), an
address (`10.0.0.1`). A SHA that happens to spell a number (`12e4567`,
`0e12345`, `1234567`) is quoted.

Keys are strings (`Yaml.parse` reads `200:` as the key "200"). A key
the document wrote plain is written back plain, so an untouched round
trip keeps `200:`, `true:`, `null:` and `0644:`. A key built in weir is
quoted by the same rule as a value.

Each form reads back with its reader: `to yaml |> from yaml list<T>`,
`to yaml stream |> from yaml stream T`.

In a `yaml` block the marker sits on the binding line (`let d = yaml`;
`weir fmt` rewrites the next-line spelling). Blanks around the `=` are
free, but the marker line may not end in one. Only a bare `yaml` or a
`= yaml` right-hand side opens a block: `yaml` as a command argument
(`kubectl get po -o yaml`) is an argument. A block with no `schema=`
is not validated.

The `yaml` template literal (checked structure, splices as nodes,
`schema=`) is covered in the [guide](../GUIDE.md#commands-and-processes);
vendoring schemas is on the [tooling page](../tooling.md#yaml-schemas).

## Nodes: `from node T`

`from node T` reads one `DNode` into a declared record or tagged
union. The node can come from `Yaml.parse` or be built in a script, so
a function that turns some other text format into nodes gets the typed
reading without writing it:

```weir
type Port = { name: string; port: int }
let node = DMap [("name", DStr "http"); ("port", DInt 80)]
let p = node |> from node Port
print $"{p.name} {p.port}"
```

- The fields are read as `from yaml` reads them: nested records for
  maps, seqs for sequences, `Option` for a key that may be missing,
  `[<Wire "key">]`, codecs, tagged unions and validated types.
- A `DStr` is a string: it is refused for an `int`, `float` or `bool`
  field, as a quoted YAML scalar is. A `DInt` or `DFloat` reads into a
  `string` field as its text.
- `Yaml.plain text` makes the node for text nothing has typed yet,
  read as an unquoted YAML scalar is: `Yaml.plain "80"` fits an `int`
  field and a `string` field alike. Use it when splitting text into
  keys and values; empty text is an empty string.
- An error names the field path, since a node has no line:
  `from node: ports[0].port: a DStr is a string; this field expects int`.
- One node gives one value. For many, map it:
  `nodes |> Seq.map (from node Port)`.

## TOML

`from toml T` reads one TOML document — a `Cargo.toml`, a
`pyproject.toml`, a tool's config. It reads TOML 1.1 (so 1.0 too). It
is read-only: there is no `to toml`.

The document is a table, so `T` is a record or tagged union; `seq`,
`stream` and `Map` tops are refused. Fields follow YAML's rules:
tables are records, arrays and arrays of tables (`[[bin]]`) are seqs,
a key that may be missing is an `Option`, and `[<Wire "key">]` names a
key that isn't a weir name (`requires-python`).

- Integers in any spelling (`1_000`, `0xff`, `0o7`, `0b1`) read as
  `int`.
- `inf` and `nan` parse, but are an error in a `float` field (weir
  floats are finite).
- A `string` (or `Secret`) field takes a TOML string. A number or
  boolean there is an error, `expected string, got a number`, as in
  `from json`: `mode = 0o644` is the integer 420, so quote it
  (`mode = "0o644"`) to keep the text. This is where TOML differs from
  YAML, whose unquoted scalars read into a string field as written.
- A date or time reads as its text. An offset date-time
  (`2024-03-01T10:00:00Z`; lowercase `t`/`z` and TOML 1.1's
  seconds-less `10:00Z` included) reads into an `[<Iso8601>]` `Instant`
  field. A local date-time, date or time has no offset, so it's an
  error there.
- Duplicate keys and tables defined twice are errors with the line, as
  the spec requires.

```weir
type Package = { name: string; version: string }
type Cargo = { package: Package; bin: seq<{| name: string |}> }

let cargo = <<<
    [package]
    name = "demo"
    version = "0.3.1"

    [[bin]]
    name = "cli"

let c = cargo |> from toml Cargo
print $"{c.package.name} {c.package.version}: {c.bin |> Seq.map _.name |> Str.join ","}"
```

## XML

`from xml T` reads one XML document into `T`. Read-only, and a subset
of XML.

- The root element is the top-level record.
- A field matches a child element by local name. A default `xmlns`
  (MSBuild's) is stripped, so field names stay plain.
- `[<Attr>]` or `[<Attr "Include">]` reads an attribute, matched by
  local name: the unprefixed attribute if the element has one, else a
  single prefixed one (`xlink:href` for a field `href`). Two prefixed
  attributes with that local name and no unprefixed one are an error.
  A namespace declaration (`xmlns`, `xmlns:xlink`) is never read as an
  attribute.
- `[<Elem "ProjectReference">]` names the repeated child a `seq< >`
  field reads. The default is the element type's name for
  `seq<record>`, the field name for `seq<string>`.
- A nested record reads a child element.

```weir
type Ref  = { [<Attr>] Include: string }
type Pg   = { IsPackable: Option<string> }
type Proj = { [<Elem "PropertyGroup">] groups: seq<Pg>
              [<Elem "ProjectReference">] refs: seq<Ref> }
let proj =
    [ "<Project>"
      "  <PropertyGroup><IsPackable>false</IsPackable></PropertyGroup>"
      "  <ProjectReference Include=\"../Core/Core.csproj\" />"
      "</Project>" ]
    |> from xml Proj
print $"{Seq.length proj.refs} refs, {Seq.length proj.groups} property groups"
```

### Field types

Every XML leaf is text, so a field is `string`, `Option<string>`
(element or attribute present or absent), a record, or a `seq` of a
string or record. Nothing else.

- Numbers and booleans are declared `string` and converted
  (`Int.parse`). The checker says so; XML defines no convention to
  guess.
- `[<Attr>]` fits only `string`/`Option<string>`; `[<Elem>]` only a
  `seq`.
- The top level is one root, so there is no `from xml seq<T>`; read
  repeated children with a `seq< >` field.
- There is no `to xml`.

Three things are errors rather than a guess:

- a DTD (`<!DOCTYPE …>`): no declared entity is expanded or resolved
- an element that repeats under a `string`, `Option<string>` or record
  field (never silently the first one); declare a `seq< >`
- a text field over mixed content (`<n>a<b/>c</n>`); the error names
  the element and the field

Element text is read as written, whitespace included, as Python's
`xml.etree` does: `<Sep>&#32;</Sep>` reads `" "`, `<Two>  </Two>`
reads `"  "`, an empty element reads `""`.

### Encodings

`from xml` also takes `Bytes` (`File.readBytes "legacy.xml" |> from
xml Proj`). They're decoded by the byte-order mark, else the encoding
the XML declaration names, else UTF-8.

- Supported: UTF-8, UTF-16, UTF-32, US-ASCII, ISO-8859-1, including the
  spellings `utf8`, `UTF8`, `Latin-1`.
- A plain-ASCII document reads under any declared encoding, so a
  Visual Studio 2008 `.vcproj` labelled `Windows-1252` reads.
- Non-ASCII under an encoding weir can't decode (windows-1252,
  Shift_JIS, …) is an error naming it. Convert the file to UTF-8
  (`iconv`) and change the declaration to `encoding="UTF-8"`.
- A malformed encoding name (`" windows-1252"`, `"ebcdic;"`) is an
  error; so is an undecodable byte.
- Text input is already decoded as UTF-8, so a text document declaring
  another encoding reads only if it's plain ASCII; otherwise the error
  asks for the bytes.
- A UTF-16 or UTF-32 declaration on bytes with no byte-order mark that
  start with a single-byte `<?xml` is an error: the declaration
  contradicts the bytes (usually the file is UTF-8).

Elements nested more than 500 deep are an error, as in YAML.

## Aligned tables

`from table T` reads the aligned column output `kubectl` and `docker`
print — one header row, then aligned data rows — into row records,
yielding `list<T>`.

The first non-blank line is the header. Columns are cut at the
*header positions*, not at whitespace, so a value with spaces
(`Up 2 hours`, a free-text last column) stays whole. Headers are
separated by two or more spaces; a single space stays inside a header,
so `CONTAINER ID` is one column (both tools pad with three spaces).

```weir
type Pod = { name: string; status: string; restarts: int; node: Option<string> }
let pods =
    [ "NAME    STATUS    RESTARTS   NODE"
      "web-1   Running   0          k3d-a"
      "db-0    Pending   3          <none>" ]
    |> from table Pod
pods |> Seq.iter (fun p -> print $"{p.name}: {p.status} ({show p.restarts} restarts)")
```

- A field matches its header ignoring case and anything not a letter
  or digit: `name` reads `NAME`, `podTemplateHash` reads
  `POD-TEMPLATE-HASH`. `[<Wire "HEADER">]` matches a header exactly.
- Cells are trimmed and converted to the field's type (`string`,
  `int`, `float`, `bool`).
- An `Option` field reads an empty cell, or exactly `<none>` (as
  kubectl prints), as `None`. An empty cell in a required field is an
  error suggesting `Option`.
- Extra columns are ignored (like unknown JSON keys); blank lines are
  skipped.
- A header-only table is an empty seq (`docker ps` with nothing
  running).
- A missing column is an error listing the headers found; a bad cell
  is reported with its row and column.
- A row must sit under its header. If unbroken text runs across the
  position where a column starts — a right-aligned number, or a value
  wider than its column, as `df` and `ps` print — and a field reads
  the column on either side, the row is an error naming the line, the
  column and the text; it is never cut in two. Text that ends at a
  column's start, values with spaces, and a last column of any width
  are fine. Split such output on whitespace instead (`Str.fields`).
- The result is already a seq of rows: no `seq`/`stream`/`Map` around
  the type. There is no `to table`.

`az … -o table` and other `tabulate`-style tools draw a dashes rule
under the header (`------  ----------`). It's skipped when it's the
first data row, so az output reads without a garbage row and `#infer`
types from the real rows. Only a row of nothing but dashes and spaces,
in first position, is dropped; kubectl and docker output is unaffected.

`#infer <src> |> from table as Pod` (or `sample |> Table.inferShape`)
drafts the row record from a real sample: each column's type, `Option`
where a column has empty or `<none>` cells, and a note that the value
reads as `list<Pod>`.

## CSV

`from csv T` reads comma-separated values into row records, yielding
`list<T>`; `to csv` writes a sequence of records back. The format is
RFC 4180 with a comma as the only separator.

```weir
type Order = { orderId: int; customer: string; qty: int; note: Option<string> }
let orders =
    [ "Order ID,customer,qty,note"
      "1,\"Smith, J.\",3,\"said \"\"rush\"\"\""
      "2,Lee,10," ]
    |> from csv Order
orders |> Seq.where (fun o -> o.qty > 5) |> to csv |> Seq.iter print
```

Reading:

- The first record is the header, and it is required. A field reads
  the column named for it. Like a table's, the match ignores case and
  anything that is not a letter or digit, so `orderId` reads
  `Order ID`; `[<Wire "HEADER">]` matches a header exactly.
- A cell may be quoted. Inside the quotes a comma is data, a quote is
  written `""`, and a line break is part of the cell, so one record
  can span several lines.
- Cells are `string`, `int`, `float`, `bool`, `Uuid` or `Secret`, or
  `Option` of one. An `Instant`, `Duration` or `Size` field needs the
  same wire attribute it needs for JSON (`[<Iso8601>]`, `[<Millis>]`,
  `[<ByteCount>]`, …), which says how it is spelled. A
  [validated type](types.md#validated-types) over one of those is its
  payload's cell: the cell parses as the payload, then `validate`
  runs, and a refusal is the read's error naming the line and the
  column. A `Secret` field wraps its cell on the way in, and an error
  in a row type that holds a `Secret` withholds the bad cell. Records,
  seqs and unions have no CSV form and are refused when the script is
  checked. A generic record's instance (`from csv Row<string>`) reads
  as it does from JSON.
- An empty cell is `None` for an `Option` field and `""` for a
  `string`. In any other field it is an error suggesting `Option`.
- A column no field names is ignored, whatever its name: an empty
  header cell (a pandas index column) or a repeated one is no one's.
  Two columns of one name refuse when a field reads them. A field
  with no column must be an `Option` (it reads as `None`); otherwise
  the read fails, listing the header.
- Nothing is skipped or guessed: a record with the wrong number of
  cells, a cell that does not parse, a quote inside an unquoted cell
  or a quote that is never closed raises, naming the line and the
  column (the column counts code points). Empty lines between records
  are skipped — a line of spaces is a record holding them — and a
  byte-order mark and CRLF line ends are accepted.

Writing:

- `to csv` takes a seq of records and yields lines lazily: the header,
  then a record per element. An empty seq writes the header alone, so
  what `to csv` wrote always reads back (as zero rows).
- Columns follow the order the type declares its fields (an anonymous
  record has none, so its columns are alphabetical). A header is the
  field's name, or its `[<Wire>]` name.
- A cell is quoted when it holds a comma, a quote, a line break or
  space at either end. `None` is an empty cell; a validated field
  writes its payload. A `Secret` field is refused when the script is
  checked — `Secret.reveal` it into a string first if you mean to
  write it.

`#infer <src> |> from csv as Order` drafts the row record from a
sample file: a field per column, typed from its cells, `Option` where
a column has empty ones.

## Editing YAML: `Yaml.parse` and `yaml patch`

`from yaml T` drops every field you didn't declare, so it's the wrong
tool for read-modify-write. Use the untyped pair, which keeps the whole
document:

- `Yaml.parse` reads one document into `DNode`. Scalars get their
  type from their text, as in a `yaml` block.
- `Yaml.merge` applies a `yaml patch` block.

The patch's *structure* says where each change goes — kustomize's
strategic merge, no path language.

| in the patch | effect |
|---|---|
| a map | merged recursively, keys added or updated |
| a sequence item | appended if absent |
| a sequence item, with `by=<key>` on the marker line | updated by that key, inserted if none matches |
| a scalar | replaced |
| `$-` as a value | removes the key it sits under |
| `- $- <content>` | removes the matching item |

Applying a patch twice equals applying it once. Map merges and `by=`
upserts don't depend on patch order; only append-if-absent does — two
patches appending to the same sequence land in the order applied. With
`by=` you never write an update-or-insert branch yourself.

```weir
let doc = <<<
    kind: Kustomization
    images:
        - name: app
          newTag: v1
|> Yaml.parse
let p = yaml patch by=name
    images:
        - name: app
          newTag: v2
doc |> Yaml.merge p |> to yaml |> Seq.iter print
```

A patch has type `YamlPatch`, not `DNode`, and the type enforces the
rules:

- `to yaml` on a patch is a check error: a patch is instructions, not a
  document, so a `$-` can never end up in a file.
- `$-` outside a `yaml patch` block is an error.
- `patch` can't be combined with `schema=`: a patch is partial, schemas
  validate whole documents.
- `Yaml.parse` never produces a `$-`; parsed text is plain data.

There is no in-place edit function. Write the round trip as a pipeline
so the change stays visible:
`File.read f |> Yaml.parse |> Yaml.merge p |> to yaml |> File.write f`.

The document keeps its indentation through that round trip, so a patch
changes only the lines it names:

- Each mapping and sequence is written as far right of its key, or of
  its dash, as it was read. A four-space document stays four-space,
  kubectl's sequences stay at their key's column, and `-   name: app`
  keeps its gap. A block scalar's content keeps its indentation too.
- What a patch adds was never read, so it sits as its siblings do: a
  new item like the items beside it, a new nested mapping like the
  mappings beside it. With no sibling to follow it takes the
  indentation of the collection it lands in, then the document's
  first, then two columns.
- A node built or moved in weir code follows the same rule.
- A scalar the patch leaves alone is written as the document wrote
  it: a plain `yes`, `100m`, `10.0.0.1` or `--port=80` stays plain, a
  string keeps the quotes it had (`'x'`, `"x"`), and a null written
  `null` or `~` stays that. What a patch writes is quoted by weir's own
  rule: a new `enabled: yes` comes out as `"yes"`, and a new
  `tag: 9f91e45` stays plain, since no reader takes it for a number.
- Comments, blank lines and a leading `---` are kept. A comment
  belongs to the line it sits above, or to the entry above it when it
  sits deeper than the line that follows; one that ends a line belongs
  to that line. So a value the patch replaces keeps its line's comment
  (`newTag: v2   # pinned`), a removed entry takes its comments with
  it, and what a patch adds lands after the comments of the entry
  before it. A block scalar's lines are its text, `#` or not.
- Not kept: extra spaces after a key's colon, blank lines at the end
  of the file, and the line breaks of a quoted string folded over
  several lines (it is written on one).

## Which types serialize automatically

A type with one obvious encoding is serialized automatically. A type
that could be encoded several ways is refused, and the error names the
explicit conversion. JSON and YAML follow the same rule both ways, with
the same messages.

| type | |
|---|---|
| `int`, `float`, `string`, `bool` | direct |
| `Uuid` | direct: written as its lowercase string, read in any form `Uuid.parse` accepts. A malformed string is an error naming the field. A JSON-lines log keyed by `Uuid.v7` stays sortable by id as text |
| `Instant`, `Duration`, `Size` | need a codec attribute, or an explicit conversion; the error offers both |
| `Bytes` | refused; the error suggests `Bytes.toBase64` |
| `Secret` | always refused: credentials are never serialized, in any encoding |

Epoch numbers and text are both reasonable encodings for time, and
weir won't guess which the other side expects. So you pick a codec:

| type | codecs | written as |
|---|---|---|
| `Instant` | `[<Iso8601>]`, `[<EpochMillis>]`, `[<EpochSeconds>]` | ISO 8601 string; epoch ms; epoch seconds |
| `Duration` | `[<Millis>]`, `[<Seconds>]` | integer ms; integer seconds |
| `Size` | `[<ByteCount>]` | integer bytes |

```weir
type Event = {
    [<Iso8601>] at: Instant
    [<Millis; Wire "elapsed_ms">] took: Duration
}
let line = [{ at = Instant.parse "2026-08-14T12:00:00Z"; took = 1500ms }] |> to jsonl |> Seq.head
print line
let back = [line] |> from jsonl Event |> Seq.head
print $"{back.took}"
```

- One declaration covers both directions, so writer and reader can't
  disagree.
- A codec applies to a `T`, `Option<T>` or `seq<T>` field and must fit
  the field's type, checked at the declaration.
- `[<Iso8601>]` reads a JSON or YAML time without an offset as UTC.
  An offset is `Z`, or a sign and `hh:mm`, `hhmm` or `hh`, with hours
  up to 23; `+2:00` is refused.
- `[<Iso8601>]` keeps whole milliseconds: fraction digits past the
  third are dropped on read, not rounded (`.123999Z` reads as `.123Z`
  and is written back that way).
- `[<EpochSeconds>]` and `[<Seconds>]` raise on sub-second precision rather
  than drop it.
- Codecs affect only `to`/`from` `json`, `jsonl` and `yaml`; `show` and
  `==` ignore them.

## Validated types at the boundaries

A [validated type](types.md#validated-types) crosses every boundary as
its payload, and every boundary runs its `validate` block. A reader
parses the payload as usual, validates it, and keeps it exactly as
read, so a round trip writes back the same bytes. A refusal (whatever
`validate` raised) becomes the adapter's own located error, naming the
field path.

This holds for record fields, seq elements, `Option` fields, `Map`
values, anonymous shapes and the whole document (`from json Email`,
`from json list<Email>`), in `json`, `jsonl`, `yaml` (which also names
the line), `toml` and `csv` (a cell, naming the line and the column).
`to json`/`to yaml`/`to csv` write the payload.

```weir
type Email = Email of string
    validate s = if not (Str.contains "@" s) then fail $"not an email: {s}"
type User = { name: string; email: Email }

let u = ["{\"name\": \"ada\", \"email\": \"Ada@Example.org\"}"] |> from json User
u |> to json |> Seq.iter print
let bad = ["{\"users\": [{\"name\": \"b\", \"email\": \"x\"}]}"] |> from json {| users: seq<User> |} |> try result
print $"{bad}"
```

(prints `{"name":"ada","email":"Ada@Example.org"}`, then
`Error "from json: line 1: users[0].email: not an email: x"`.)

`Args.load` and `Env.load` parse the payload like a plain field (an
`int` for `Small of int`), then validate. A refusal joins the load's
one error, naming the flag or the variable; for `Args.load` that's the
usage error (`mail.weir: --to: not an email: x`, exit 2). A
`[<Default>]` literal is validated too, and `--help` shows the type's
name as the flag's value (`--to <Email>`).

## Anonymous shapes at the boundary

For a shape you read only once, write the type inline:

```weir
let n = ["{\"count\": 3, \"noise\": true}"] |> from json {| count: int |} |> _.count
print $"{n}"
```

Declared records are distinct types even when their fields match. Two
anonymous shapes with the same fields are the same type, whatever the
field order.
