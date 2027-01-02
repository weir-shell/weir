# Security

weir is a typed shell: it parses, checks and runs `.weir` scripts. This
page says what weir guarantees, what it leaves to you, and how to report
a problem. The reasoning behind each item is in `docs/DECISIONS.md`.

## weir is not a sandbox

A `.weir` script can do anything your user account can do, exactly like
a bash script. Do not run one you would not run as a shell script.

"Untrusted input" on this page means hostile script *text* given to the
parser or checker. weir's job there is to reject it with a diagnostic.
It makes no attempt to run hostile code safely.

## Reporting a vulnerability

Report privately, through GitHub's private vulnerability reporting
(`github.com/weir-shell/weir` → Security → Report a vulnerability) or by
email to `4584075+queil@users.noreply.github.com`. Please do not open a
public issue before the problem is fixed.

## What weir guarantees

### 1. A value is one argument

A spliced value reaches the child process as exactly one argv word,
byte for byte. `$@xs` contributes one word per element. Spaces,
newlines, quotes, glob characters, `;`, `&&` and `$(...)` inside a value
are data. No spelling turns a variable's contents into several
arguments, a flag or a subcommand by accident.

The one byte that cannot cross is NUL, because argv and the environment
are NUL-terminated. A value containing NUL is refused with a diagnostic
when the process is started; it is never truncated.

This holds by construction: weir starts processes from an argv vector
and never builds a shell command line from script values.

There is one place it goes through `/bin/sh`: a command started by an
`always` cleanup at a terminal, on Linux and macOS, so that Ctrl+C does
not kill the cleanup. The shell script there is a constant
(`trap "" INT QUIT; exec "$@"`). The program and its arguments are
passed to it as separate parameters and are never part of the script
text. Where there is no `/bin/sh`, the command starts directly.

### 2. The source decides what runs

Which program a name refers to is decided by the script's source and
scope, not by the ambient `PATH`. A `let git = …` binding shadows a
binary of the same name, and `^git` is the only way to reach `PATH`
past it. The checker resolves names the same way the runtime does.
A name that does reach `PATH` is looked up by weir itself, on `PATH`
only: a same-named file in the working directory, or beside the weir
binary, is not tried.

### 3. Hostile text is rejected, not misexecuted

For any input, the checker returns a located diagnostic. It does not
crash and does not hang:

- Nesting is limited to 500 levels in every recursive grammar
  (expressions, types, patterns, commands, yaml blocks). CI checks that
  each recursive parser path goes through the limit, so a new one cannot
  ship unguarded.
- Inputs that parse shallow but build deep trees (operator, cons and
  field chains) are bounded after parsing. So is a run of statements:
  at most 20000 follow one another along one path of blocks.
- Type inference has a work budget. Exhausting it is a diagnostic ("this
  expression's type grew too large"). The budget is a cost ceiling far
  above real programs, not a proven bound.
- A statement's type nests at most 500 levels, the limit a written type
  has, so a file of bindings each one level deeper than the last is a
  diagnostic and not a slow check.

A fuzzer and pinned unit tests exercise these on every nesting
construct.

### 4. One binary

weir ships as a single ahead-of-time-compiled binary with no separate
runtime. Besides the .NET runtime and ASP.NET Core's HTTP server, both
compiled in, it links one third-party library: FParsec 1.1.1 (Simplified
BSD). `FSharp.Compiler.Service` and `FsCheck` are used only by the
tests.

Each binary is stamped with the source revision it was built from
(`weir --version`), and the test suites refuse to run against a binary
that does not match the checkout.

### What weir's own messages show

- Environment values are never echoed. A failed command's error shows
  the program and its arguments only, and a `| complete` record has no
  environment field.
- A `Secret` spliced into argv reaches the child in the clear, but every
  message weir prints from that command line shows the word as `***`.
  The mask works by text: any argv word equal to a `Secret` spliced
  earlier in the run is masked.
- Not masked: a word that only contains a secret (a revealed value
  joined into a longer string is a plain string), the child's own
  output, and `ps`.

## What weir does not protect against

In each case below the script can do the risky thing, and weir does not
stop it. That is deliberate.

### Paths

- **A value in a glob is not a pattern.** `Path.glob $"{dir}/*.log"`
  matches `dir` exactly as it is: a `*`, `?` or `[` in the value is that
  character, so a value can't widen what a glob matches. A hole inside
  a `[…]` class you wrote is refused, since nothing makes a value
  literal there. The pattern
  must be written at the call, and the checker refuses one held in a
  variable. `Path.globPattern` takes a pattern as data and gives no
  such protection. A value can still name another directory (`..`, an
  absolute path); that is the next point.
- **Most path functions do not confine.** `Path.glob "../../**"` leaves
  any directory you thought of as a boundary. `Path.combine` follows
  .NET: an absolute second argument wins (`Path.combine "/safe"
  "/etc/x"` is `/etc/x`), and `..` is kept.
- **`Path.under base name` confines the text of a path, not its
  target.** It normalizes, then requires the result to be inside `base`,
  segment by segment (`/safe/uploads-evil` is not under
  `/safe/uploads`), and raises otherwise. A symlink inside `base` that
  points outside passes. Use `Path.combine` for paths you control and
  `Path.under` for paths you do not.
- **Symlinks are followed unevenly.** `Path.glob`'s `**` skips
  symlinked directories; `File.*` follows them.

### Commands and arguments

- **One word is not a safe word.** weir guarantees a value arrives as
  one argument. It does not stop the command reading that argument as a
  flag: a file named `-rf` globbed into `rm` is still `-rf`. Put `--`
  before values you do not control.
- **On Windows, batch files re-parse their command line.** For a `.bat`
  or `.cmd` target, `cmd` parses the arguments again, so the one-word
  guarantee ends at the hand-off. Native executables are unaffected.
- **A command signature checks your command line, not the binary.**
  `#sig tool` makes the checker reject unknown flags. It does not
  control which `tool` the OS finds: a hostile one earlier on `PATH`
  still runs. `weir lock verify` compares `--version` output, which a
  wrapper can forward.
- **A vendored contract changes what the checker accepts, nothing at
  run time.** A wrong schema cannot execute code, since contracts are
  data read by weir's own parser, but it can make the checker pass
  something it should not. Contracts are therefore pinned by sha256 in a
  checked-in lockfile, vendored as readable source, and fetched only by
  an explicit `weir module|sig|schema add` or `weir lock restore`,
  never during check, completion or a run. What `restore` and `update`
  fetch is named by the lock, which a cloned repository brings with
  it, so those fetches connect to public addresses only unless you
  pass `--allow-private` or list the host in `WEIR_FETCH_PRIVATE`.
- **A `.weir/` is taken from whoever owns the place you work in.** On
  Linux and macOS, weir uses the first `.weir/` above a script only if
  it belongs to you, to root, or to the owner of the directory the
  search started in; another user's is refused. On Windows there is no
  such check, so do not run scripts from a directory other users can
  write above.

### Secrets

`Secret` marks a value so that weir's own renderers refuse to print it:
`show` gives `***`, interpolation and the json/yaml writers refuse, the
REPL echo is safe, and errors raised while reading into a type that
holds a `Secret` (a document, the command line, the environment), or
inside `Secret.map`, withhold their detail. That is all it does. It is not a secrets manager and not memory protection.

It does not cover:

- **A secret you reveal.** `Secret.reveal` followed by `print`, or a
  secret passed in argv, which `ps` shows on many systems. Passing one
  to a command is allowed on purpose (`curl -H $auth`).
- **A secret in a command's output, a response body or a file.** weir
  cannot know it is there.
- **A secret in an environment variable.** Children inherit it and
  `/proc/<pid>/environ` exposes it. `within env` passes it to children
  by design.
- **The value in memory.** A `Secret` wraps an ordinary managed string:
  not zeroed, not pinned, not encrypted. A core dump, a debugger or swap
  can see it. `Bytes` is the same.
- **Anything you did not mark.** `Secret` is opt-in. A field declared
  `GITHUB_TOKEN: string` is a plain string; weir does not guess from
  names.

### Output at a terminal

- **A command run as a statement writes to the terminal directly.** Its
  stdout is inherited, which is how colour works, so weir never sees the
  bytes and applies no binary guard. This is bash's behaviour.
- **`cmd |> print` streams raw bytes.** It is the explicit way to print
  deliberately.
- The value echo keeps its guard: a bound value, a `| complete` record
  and `-e`'s echo refuse binary data at a terminal.

### Processes, scopes and cleanup

- **Temp directories survive `kill -9`.** `within tmp` directories are
  removed when the scope ends, and on normal exit, SIGINT, SIGTERM and
  SIGHUP. SIGKILL runs no code, so they stay; the `weir-tmp-` prefix
  identifies them. They are created `0700`, and `within proc`'s spill
  logs `0600`. `Dir.newTempDir` is never removed by weir.
- **`within proc` kills its child with SIGKILL.** A child that traps
  SIGTERM to flush state or remove a lockfile gets no chance to. A child
  that ignored a polite signal would otherwise outlive its scope.
- **`within lock` is advisory.** It excludes only processes that ask for
  the same lock, and advisory locks are unreliable on NFS and other
  network filesystems. Because it is a kernel file lock, it is released
  on every death, `kill -9` included.
- **Ignored signals stay ignored.** weir started with SIGINT ignored (as
  under `nohup`) keeps ignoring it. A foreground child that itself
  ignores INT and HUP can outlive a dying weir.
- **Two parallel readers of the terminal corrupt each other's input.**
  The kernel splits the bytes of one typed line between them. weir
  cannot tell that a child reads the terminal, so it does not detect
  this. Run interactive tools one at a time.
- **Capturing output is unbounded.** `| complete` and `Seq.freeze` hold
  their whole input in memory (about twice the text size for
  `| complete`, and at most about 2 GB per capture). Exhausting memory
  is reported as an error, but the limit is the machine's. Stream large
  output instead of capturing it.

### Data written for other programs

- **`to csv` writes a cell as it is.** A cell is quoted so that it reads
  back as the same text, nothing more. One that starts with `=`, `+`,
  `-` or `@` is a formula to a spreadsheet, quoted or not, and weir does
  not prefix it: `-5` would stop being a number and the file would no
  longer read back. If untrusted text goes into a CSV someone will open
  in Excel or LibreOffice, prefix those cells yourself (a leading `'`)
  before `to csv`.

### HTTP client

- **`Http.send` fetches any URL it is given,** including `localhost`,
  link-local and cloud metadata addresses. A script that fetches a URL
  taken from its arguments is a server-side request forgery risk
  wherever it runs with privileges.
- **`publicOnly = true` is the guard for such a request.** weir
  resolves the host itself and connects only to a public address, at
  the first URL and at every redirect. Loopback, private, link-local,
  carrier-grade NAT, cloud metadata and the other special-purpose
  ranges are refused, in IPv4 and IPv6, including an IPv4 address
  carried inside an IPv6 one. The address checked is the address
  connected to, so a name that changes its answer between the check
  and the connection gains nothing. A request the environment's proxy
  would carry is refused, because weir can't see where the proxy
  connects. It is off by default, since scripts that call `localhost`
  are common. It does not judge a public address: an internal service
  published on one is reachable. It covers `Http`, not a `curl` the
  script runs.
- **A redirect from `https` to `http` is never followed.** The request
  fails, naming the target. Other redirects are followed, up to 50,
  and credentials are dropped when the origin changes.
- **You build the URL.** `Http.withQuery` percent-encodes the query
  string. Nothing encodes the path for you: `$"{base}/{input}"` can
  escape with `../`. `Str.urlEncode input` encodes one segment, slashes
  included; a segment that is exactly `..` is still `..`.
- **`insecure = true` turns off TLS verification for that one request.**
  Verification is on by default. The switch is a field on the request,
  visible at the call site and in `show`. There is no global switch.
- **A `Secret` in a header is sent in the clear,** as it must be. A
  credential written into a URL as a plain string is not a `Secret`.
  Error messages redact `user:pass@`, but not a token in a query string.
- **At log level `debug` or `trace`, requests are logged to stderr.**
  Credential headers print as `***` and a URL's `user:pass@` is
  redacted, but a token in a query string or in a path is logged as
  written, and so is a redirect's signed URL. Bodies are never logged.
  Nothing is logged at the default level.
- **Every request identifies weir.** The default header is
  `User-Agent: weir/<version>`. Set your own to override it.
- **No request runs during check or in the language server.**

### HTTP server (`within serve`)

- **No TLS and no authentication.** Put a reverse proxy in front for
  either.
- **By default it listens on loopback only** (`127.0.0.1` and `::1`),
  and a request whose `Host` is not a loopback name gets 404. That stops
  a browser on the same machine being pointed at the server through a
  name an attacker controls.
- **`bind = "any"` or a non-loopback address removes the `Host` check.**
  Every `Host` reaches the handler, including requests from a browser on
  the same machine. The handler has the headers if it needs to judge
  them.
- **Limits are per server, and you set them.** `maxBody` (default
  16 MiB) bounds one request body, `bodyTimeout` (30s) bounds how long
  it may take to arrive, and `maxQueued` bounds requests waiting or
  still sending a body; past it the answer is 503. The number of open
  connections is not capped, and neither is the number of open streams:
  a stream stops counting against `maxConcurrent` once its handler has
  returned. `Server.streamErrors` keeps the most recent 1,000 failures,
  each cut to 4,096 characters, and quotes at most 256 characters of a
  request's method or path.

### Editor and REPL

- **The language server reads the text your editor sends, the files
  those documents name, and the workspace's weir files.** The named
  files are the modules reachable by `import` (from the editor buffer
  if open, otherwise from disk) and the signature files named by
  `#sig`. To answer references, rename and workspace symbols it also
  reads every `*.weir` file in the folders the editor opened (the
  file's own directory when it opened none): a directory whose name
  starts with a dot is skipped, a linked directory is not entered, a
  linked file is read only when its target is inside those folders,
  and the walk stops at 5,000 files or 32 levels. It reads nothing
  else and evaluates nothing.
- **The REPL saves what you type** to `$XDG_STATE_HOME/weir/history`
  (`%LOCALAPPDATA%\weir\history` on Windows). A line containing a secret
  literal is saved as typed. The file is created `0600`; on Windows it
  inherits the profile's ACLs. An administrator can read it either way.
  Scripts never write to it.
- **Tab in the REPL can run the tool being completed.** For a command
  whose signature names a completion mechanism, Tab asks the tool
  itself for argument values (`git`, or a cobra tool's `__complete`):
  a fixed argument list, no shell, 300 ms, output capped. The tool is
  found as a run would find it, so a hostile one earlier on `PATH`
  runs on Tab as it would on Enter. Check and the language server
  start no process.

## Provenance

A human decides what gets built and approves the plans; an AI agent
writes most of the code from them. The evidence for the claims above is
in the repository: every boundary behaviour is pinned against the
compiled binary (`ci/e2e.sh`), agreement with F# is checked against the
real F# compiler (`tests/Weir.Fidelity`), and the parser and checker are
fuzzed (`tests/Weir.Fuzz`).
