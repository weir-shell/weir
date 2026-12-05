# weir + Fresh

A language pack for the [Fresh](https://github.com/sinelaw/fresh)
editor: syntax highlighting for `.weir` files and weir shebang scripts,
and the language server (`weir lsp`) for diagnostics, hover,
completion, go to definition, references, rename and formatting.

Install it from Fresh's command palette (`Ctrl+P`): choose
**Package: Install from URL** and enter

    https://github.com/weir-shell/weir#editors/fresh

`weir` must be on PATH.

`grammars/weir.sublime-syntax` is generated from the TextMate grammar
by `ci/fresh-grammar.py`. Change
`editors/vscode/syntaxes/weir.tmLanguage.json` and regenerate; don't
edit the generated file.
