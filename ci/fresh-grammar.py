#!/usr/bin/env python3
# The Fresh editor's grammar [D:fresh-pack] — Fresh highlights with
# syntect, which reads Sublime's .sublime-syntax and refuses .tmLanguage.
# The TextMate grammar is the source; this writes its translation:
#
#   editors/fresh/grammars/weir.sublime-syntax
#
# `--check` verifies the committed file is current (the currency gate);
# without it, the file is (re)written. Both formats run on Oniguruma, so
# every regex crosses unchanged. The shapes translate one to one:
#
#   match            -> match + scope + captures
#   begin/end        -> match + push of a context that pops at `end`
#                       (first in the context: TextMate tries `end`
#                       before the rule's own patterns)
#   name/contentName -> meta_scope / meta_content_scope
#   include #x       -> include: x (each repository key is a context)
#   begin/while      -> match + push, with the negated `while` as a
#                       with_prototype pop: TextMate ends a `while` rule,
#                       and everything open inside it, at the first line
#                       the test fails; a prototype reaches every context
#                       pushed inside and may read the opener's captures
import json, os, sys

root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
source = f"{root}/editors/vscode/syntaxes/weir.tmLanguage.json"
target = f"{root}/editors/fresh/grammars/weir.sublime-syntax"

tm = json.load(open(source, encoding="utf-8"))


def die(msg):
    print(f"fresh-grammar: {msg}")
    sys.exit(1)


KNOWN = {
    "comment", "name", "contentName", "match", "captures", "begin", "end",
    "while", "beginCaptures", "endCaptures", "patterns", "include",
}


def captures_of(*maps):
    out = {}
    for m in maps:
        for n, c in (m or {}).items():
            extra = set(c) - {"name"}
            if extra:
                die(f"a capture carries {sorted(extra)} — only `name` translates")
            out[int(n)] = c["name"]
    return out


def matcher(regex, scope, caps):
    entry = {"match": regex}
    # capture 0 is the whole match: Sublime spells it `scope`
    scopes = [s for s in (scope, caps.pop(0, None)) if s]
    if scopes:
        entry["scope"] = " ".join(scopes)
    if caps:
        entry["captures"] = dict(sorted(caps.items()))
    return entry


def rule(r):
    unknown = set(r) - KNOWN
    if unknown:
        die(f"a rule carries {sorted(unknown)} — teach ci/fresh-grammar.py the shape first")
    if "include" in r:
        ref = r["include"]
        if ref == "$self":
            return [{"include": "main"}]
        if not ref.startswith("#"):
            die(f"include '{ref}' reaches another grammar — a pack's grammar is self-contained")
        return [{"include": ref[1:]}]
    if "match" in r:
        return [matcher(r["match"], r.get("name"), captures_of(r.get("captures")))]
    if "begin" in r:
        begin = r["begin"]
        both = r.get("captures")
        context = []
        if "name" in r:
            context.append({"meta_scope": r["name"]})
        if "contentName" in r:
            context.append({"meta_content_scope": r["contentName"]})
        entry = matcher(begin, None, captures_of(both, r.get("beginCaptures")))
        if "while" in r:
            if "end" in r:
                die("a rule has both `end` and `while`")
            # a prototype pop that matched on the opener's own line would
            # pop the context it was pushed with, at the same column, and
            # the opener would loop: an opener that can match no text is
            # held to one that consumes. Unindented, it needs no bound
            # — the block inside ends at the first unindented line anyway
            if begin.startswith("^([ \\t]*)(?="):
                entry["match"] = "^([ \\t]+)(?=" + begin[len("^([ \\t]*)(?="):]
            elif begin.startswith("^") and not begin.endswith("$"):
                die(f"a `while` rule's begin may match no text: {begin}")
            entry["push"] = context + patterns(r.get("patterns", []))
            entry["with_prototype"] = [{"match": f"^(?!(?:{r['while']}))", "pop": True}]
        else:
            if "end" not in r:
                die(f"a begin rule has neither `end` nor `while`: {begin}")
            end = matcher(r["end"], None, captures_of(both, r.get("endCaptures")))
            end["pop"] = True
            entry["push"] = context + [end] + patterns(r.get("patterns", []))
        return [entry]
    if "patterns" in r:
        return patterns(r["patterns"])
    die(f"a rule with no shape: {sorted(r)}")


def patterns(ps):
    return [e for p in ps for e in rule(p)]


def s(text):
    # a JSON string is a YAML double-quoted scalar
    return json.dumps(text, ensure_ascii=True)


ORDER = ["meta_scope", "meta_content_scope", "include", "match", "scope", "captures", "pop", "push", "with_prototype"]


def emit(entries, indent, out):
    pad = " " * indent
    if not entries:
        out.append(f"{pad}[]")
        return
    for e in entries:
        first = True
        for key in ORDER:
            if key not in e:
                continue
            lead = f"{pad}- " if first else f"{pad}  "
            first = False
            value = e[key]
            if key == "captures":
                out.append(f"{lead}captures:")
                for n, scope in value.items():
                    out.append(f"{pad}    {n}: {s(scope)}")
            elif key in ("push", "with_prototype"):
                if value:
                    out.append(f"{lead}{key}:")
                    emit(value, indent + 4, out)
                else:
                    out.append(f"{lead}{key}: []")
            elif key == "pop":
                out.append(f"{lead}pop: true")
            else:
                out.append(f"{lead}{key}: {s(value)}")


out = [
    "%YAML 1.2",
    "---",
    "# generated by ci/fresh-grammar.py from editors/vscode/syntaxes/weir.tmLanguage.json",
    "# — do not edit; the currency gate diffs this",
    f"name: {s(tm['name'])}",
    f"scope: {s(tm['scopeName'])}",
    "file_extensions:",
    "  - weir",
    f"first_line_match: {s('^#!.*[ /]weir(?:[ \\t]|$)')}",
    "",
    "contexts:",
    "  main:",
]
emit(patterns(tm["patterns"]), 4, out)
for key, r in tm["repository"].items():
    if key == "main":
        die("a repository rule named 'main' collides with the top context")
    out.append("")
    out.append(f"  {key}:")
    emit(rule(r), 4, out)
rendered = "\n".join(out) + "\n"

if "--check" in sys.argv:
    current = open(target, encoding="utf-8").read() if os.path.exists(target) else ""
    if current != rendered:
        print("editors/fresh/grammars/weir.sublime-syntax is STALE — regenerate: python3 ci/fresh-grammar.py")
        sys.exit(1)
    print(f"fresh grammar current ({len(tm['repository'])} rules)")
else:
    os.makedirs(os.path.dirname(target), exist_ok=True)
    open(target, "w", encoding="utf-8", newline="\n").write(rendered)
    print(f"wrote {target}")
