#!/usr/bin/env bash
# Doc-tests for skills/weir/SKILL.md: every fenced `weir` block must run
# clean against the AOT binary; every `weir-error` block must fail.
# A skill-file line that stops being true fails the build.
set -euo pipefail

BIN="${WEIR_BIN:-$HOME/.local/bin/weir}"

# the size budget [D:skill-budget] [D:skill-doc-manual]: the skill is the
# authoring surface — each form stated once; how it behaves at the edges
# lives in the docs, and a member's detail in `weir doc`
SKILL_MAX_BYTES=100000
skill_bytes=$(wc -c < "$(dirname "$0")/../skills/weir/SKILL.md")
if [ "$skill_bytes" -gt "$SKILL_MAX_BYTES" ]; then
    echo "skill-doc FAIL: skills/weir/SKILL.md is $skill_bytes bytes, over the $SKILL_MAX_BYTES-byte budget [D:skill-budget] — keep the rule in one line with a pointer and put the detail in docs/reference/<page>.md (or docs/GUIDE.md, docs/repl.md, docs/tooling.md), a member's in its `weir doc` text" >&2
    exit 1
fi

# stale-binary guard [D:masking-mechanized]: the one shared gate — a
# doc-test validating against a stale binary is exactly the masked
# failure the gate exists to prevent
"$(dirname "$0")/check-fresh.sh" "$BIN"

# child weir in doc blocks resolves to the binary under test — the e2e
# blocks' rule applied once at harness level (CI has no weir on PATH). A
# `weir` link in a private dir, not the binary's own dir: a publish names
# it `Weir`, which a block's `weir` would miss for an older one on PATH
bindir=$(mktemp -d "${TMPDIR:-/tmp}/weir-skilldoc-bin.XXXXXX")
trap 'rm -rf "$bindir"' EXIT
ln -s "$(cd "$(dirname "$BIN")" && pwd)/$(basename "$BIN")" "$bindir/weir"
export PATH="$bindir:$PATH"
DOCS=("$(dirname "$0")/../skills/weir/SKILL.md" "$(dirname "$0")/../docs/GUIDE.md" "$(dirname "$0")/../docs/COMING-FROM.md" "$(dirname "$0")/../docs/FAQ.md")
# the written reference pages [D:reference]: every behaviour claim is a fence
for refdoc in "$(dirname "$0")"/../docs/reference/*.md; do
    [ -e "$refdoc" ] && DOCS+=("$refdoc")
done

work=$(mktemp -d)
trap 'rm -rf "$work" "$bindir"' EXIT
(
    cd "$work"
    git init -q
    echo seed > seed.txt
    git add -A
    git -c user.email=ci@ci -c user.name=ci commit -qm seed
)

# extract blocks from every doc: emit "<kind>\t<file>" pairs
# (while-read, not mapfile: macOS ships bash 3.2)
blocks=()
while IFS= read -r line; do blocks+=("$line"); done < <(cat "${DOCS[@]}" | awk -v out="$work" '
    /^```weir-error$/ { kind="err"; n++; f=out"/block-"n".weir"; printf "" > f; inblock=1; print kind"\t"f; next }
    /^```weir$/       { kind="ok";  n++; f=out"/block-"n".weir"; printf "" > f; inblock=1; print kind"\t"f; next }
    /^```$/           { inblock=0; next }
    inblock           { print $0 >> f }
')

[ "${#blocks[@]}" -gt 0 ] || { echo "skill-doc FAIL: no blocks extracted" >&2; exit 1; }

i=0
for entry in "${blocks[@]}"; do
    kind="${entry%%$'\t'*}"
    file="${entry#*$'\t'}"
    i=$((i + 1))

    if [ "$kind" = "ok" ]; then
        if ! out=$(cd "$work" && "$BIN" "$file" 2>&1); then
            echo "skill-doc FAIL: block $i should run clean:" >&2
            cat "$file" >&2
            echo "--- output:" >&2
            echo "$out" >&2
            exit 1
        fi
        echo "skill-doc ok: block $i runs"
    else
        if (cd "$work" && "$BIN" "$file" >/dev/null 2>&1); then
            echo "skill-doc FAIL: block $i should be rejected:" >&2
            cat "$file" >&2
            exit 1
        fi
        echo "skill-doc ok: block $i rejected as documented"
    fi
done

echo "skill-doc: all $i blocks hold"

# the doc's completeness is checked beside its correctness
# [D:skill-surface]: every shipped member documented or omitted-on-purpose
"$(dirname "$0")/skill-surface.sh"
