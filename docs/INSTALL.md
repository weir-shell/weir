# Installing weir

weir is a single native binary of about 22 MB with nothing else to
install. Each release has one binary per platform, plus a `SHA256SUMS`
file with their checksums.

Linux has two builds: one for glibc distributions and one for musl
(Alpine 3.20 or newer). The installer picks the right one.

## The quick way

Linux, macOS:

```
curl -fsSL https://weir.sh/install.sh | sh
```

Windows (PowerShell):

```
irm https://weir.sh/install.ps1 | iex
```

Both scripts detect your platform, download the release the script
was made for, **check its checksum**, and install it:

- `~/.local/bin/weir` on Linux and macOS
- `%LOCALAPPDATA%\Programs\weir\weir.exe` on Windows

Set `WEIR_INSTALL_DIR` to install somewhere else.

A new copy of each script is made for every release and served from
`weir.sh`, while the binaries are downloaded from GitHub. The script
already contains that release's version and checksums, so it doesn't
fetch checksums from GitHub along with the binary. Someone who
replaced a binary on GitHub couldn't also make the checksum match:
the installer would notice the change and stop. The scripts themselves
are checked when the site is published: each carries GitHub's signed
build provenance from the release workflow, and the site does not
serve one without it. If `gh` is installed and logged in,
the installer also checks GitHub's signed build provenance, as a
second check from a separate source. If that check can't run, the
checksum still applies.

Each script installs the one version it was made for. `weir.sh`
always serves the script for the latest release, so to upgrade, fetch
the script from `weir.sh` again (or download the binary by hand, as
below). To install a specific or older version, fetch the installer
from that release instead of from `weir.sh`. Every release has its
own `install.sh` and `install.ps1` with that version's checksums:

```
curl -fsSL https://github.com/weir-shell/weir/releases/download/<tag>/install.sh | sh
```

There are no packages for `brew`, `winget` or `apt` yet. Use the
script above or download the binary by hand.

> Don't run the `install.sh` / `install.ps1` files in the repo. They
> are templates with `@WEIR_TAG@` / `@WEIR_SHA256SUMS@` placeholders
> that are filled in for each release. Fetch the installer from
> `weir.sh` or from a release.

## Manual download

Download the binary for your platform, and that release's
`SHA256SUMS`, from
[releases](https://github.com/weir-shell/weir/releases):

| platform | artifact |
|---|---|
| Linux x64 | `weir-<tag>-linux-x64` |
| Linux arm64 | `weir-<tag>-linux-arm64` |
| Linux x64, musl (Alpine) | `weir-<tag>-linux-musl-x64` |
| Linux arm64, musl (Alpine) | `weir-<tag>-linux-musl-arm64` |
| macOS (Apple silicon) | `weir-<tag>-osx-arm64` |
| Windows x64 | `weir-<tag>-win-x64.exe` |
| Windows arm64 | `weir-<tag>-win-arm64.exe` |

Check the checksum, then install. This is the same check the
installer does: it picks the binary's line out of `SHA256SUMS` and
uses no GNU-only flags, so it works on macOS too:

```
grep " weir-<tag>-<rid>$" SHA256SUMS | sha256sum -c -   # macOS: shasum -a 256 -c -
chmod +x weir-<tag>-<rid>
mv weir-<tag>-<rid> ~/.local/bin/weir
```

`~/.local/bin` must be on your `PATH`. The `curl | sh` installer
says so when it isn't, with the `export PATH=…` line to paste; a manual
install doesn't. `sh install.sh --help` prints the usage and installs
nothing. On Windows the
install directory is `%LOCALAPPDATA%\Programs\weir`, which isn't on
`PATH` by default either.

On Windows, run `Get-FileHash -Algorithm SHA256 weir-<tag>-win-<arch>.exe`
and compare the result with the binary's line in `SHA256SUMS`.

A binary downloaded through a browser triggers the first-run dialogs
described [below](#unsigned-binaries--the-first-run-dialogs). The
`curl | sh` installer doesn't.

`weir --version` reports the release tag (`v<tag>+<sha>`).

## Container image

The image holds the same released binary on a distroless base. You
can use it three ways:

```
# the REPL — needs a tty
docker run --rm -it ghcr.io/weir-shell/weir:latest

# run a script from the current directory
docker run --rm -v "$PWD:/w" -w /w ghcr.io/weir-shell/weir:latest script.weir

# a one-liner
docker run --rm ghcr.io/weir-shell/weir:latest -e 'print "hello"'
```

The REPL needs a terminal, so pass `-it`. Without it, the REPL prints
a prompt, reads end-of-file and exits at once. That is the correct
behaviour, but it looks broken.

Worth knowing:

- `:latest` is the latest published release. It never points at a
  prerelease; the release flow enforces this.
- The same image works on amd64 and arm64, so there's nothing to
  choose. The whole download is about 22 MB compressed: the binary
  (about 22 MB on disk, 11 MB compressed) plus the distroless base.
- The image runs as a non-root user (uid 65532). Writing to a
  mounted volume follows the volume's normal permissions for that
  user.
- There is no shell inside, so `docker run … sh` doesn't work and
  `docker exec` has nothing to run. The image is just weir on the
  distroless base.
- The image comes with signed build provenance, which you can check:
  `gh attestation verify oci://ghcr.io/weir-shell/weir:latest --repo weir-shell/weir`
- It is not a build environment: there is no SDK and no source. The
  development container is a separate image, built from
  `ci/run.Dockerfile` in the repo.

### The Alpine image

`ghcr.io/weir-shell/weir:alpine` is the same release on Alpine, with
the musl build. Use it when a script needs other commands: it has a
shell and the usual small tools, and more can be added.

```
docker run --rm -v "$PWD:/w" -w /w ghcr.io/weir-shell/weir:alpine script.weir
```

To build an image of your own on it, switch to root to install
packages, then back:

```
FROM ghcr.io/weir-shell/weir:alpine
USER root
RUN apk add --no-cache git curl
USER nonroot
```

- `:alpine` follows `:latest`; a fixed release is `:<tag>-alpine`.
- It runs as the same non-root user (uid 65532), works on amd64 and
  arm64, and carries the same signed provenance.
- The binary is at `/weir`, as in the default image, and is also on
  `PATH`. It is the musl build: copy it into another image only if
  that image is Alpine too.

## Unsigned binaries — the first-run dialogs

The binaries are **not code-signed** yet; signing is planned for a
later release. Until then, two platforms warn on first run:

- **macOS** quarantines binaries downloaded through a browser. Either
  remove the quarantine flag with
  `xattr -d com.apple.quarantine ~/.local/bin/weir`, or allow weir
  under System Settings → Privacy & Security after macOS first blocks
  it. (Binaries installed with `curl | sh` aren't quarantined.)
- **Windows SmartScreen** shows "Windows protected your PC". Choose
  *More info* → *Run anyway*. Check the checksum first, so you know
  the binary is the one that was released.

These warnings are expected and don't mean the download is malware.

## Versioning

weir is `0.0.x`, and until `0.1.0` **anything can break between
releases.** The release notes say what changed and what broke.

From `0.1.0` on, three rules hold:

- **A breaking change lands only in a minor release** (`0.1` to
  `0.2`). A patch release (`0.1.0` to `0.1.1`) runs every script the
  one before it ran.
- **A removal is announced one release ahead.** The form still works
  in that release, with a warning that names its replacement.
- **A diagnostic's code is stable; its message is not.** Match on the
  code in brackets (`error [unused-binding]`), never on the wording.

`0.1.0` does not freeze the language: features are still added and
removed, under these rules. `1.0` will come when the language stops
changing under its users, not on a set date.

### What counts as breaking

A change is breaking when a script that checked and ran on the release
before it now:

- fails `weir check`, or
- computes a different value, sends a different request, writes
  different data or exits with a different code.

These are not breaking, and can land in a patch release:

- **A new warning.** A new check *error*, a warning that becomes an
  error and a new reserved word are breaking.
- **A new member, attribute, adapter, subcommand or flag.** A new
  subcommand takes its word from a script of that name in the current
  directory: `weir ./name` always runs the file.
- **A new field on a built-in record**, apart from `ServerEvent`,
  `HttpServerResponse`, `Repeat` and `RaisedAt`. Every other one is filled in by
  weir or built from a default (`Http.defaults`, `Server.defaults`,
  `Server.request`, `Retry.defaults`, `Poll.defaults`), so no script
  names all of its fields.
- **A different spelling of the same data.** `to json`, `to yaml`,
  `to toml` and `to csv` may change how they write a value, such as
  which strings they quote, as long as every reader gets the same
  value back.
- **Text meant for people.** What `show` and the REPL print, and the
  wording of every message, can change in any release.
- **A new key in machine output.** `weir check --json`,
  `weir test --json`, `--can --json`, `weir doc --json`, the lock file
  and the `WEIR_TEST_REPORT` lines may gain keys. Removing, renaming
  or retyping a key is breaking.

A new built-in type or module is breaking, since a script cannot use
a built-in type's name for its own type or a built-in module's name
for an import: it lands in a minor release. New members of a module
that exists are not.

Only the `WEIR_*` variables the documentation names are covered.

One exception: **a security fix may refuse, in a patch release, what
the release before it did**, with no warning release first. The
release notes name it under `### Security`.

In the release notes a breaking change sits under `### Breaking` with
the line that replaces the old form, and a form on its way out under
`### Deprecated`.

## Building from source

See the Developing section of the README. In short: run
`./publish.sh` with the .NET 11 SDK and clang installed
(`./publish.ps1` with the VS Build Tools on Windows).
