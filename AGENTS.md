# GameVM Agent Instructions

Instructions in this file apply to every agent working anywhere in
this repository. Folder-scoped `AGENTS.md` files (`src/`, `docs/`,
`test/`) carry the instructions for work under those folders and are
injected when work touches them; deeper files win on conflict.

## Project Overview

**GameVM** is a cross-compiler toolchain for retro video game
development: games written in modern high-level languages (Pascal
first) compile to native machine code for 2nd–5th generation
consoles (Atari 2600 first; NES, SNES, Genesis, N64, PlayStation,
etc.). Complex analysis happens on the host; the output is a ROM.
Pipeline: HLIR (high-level) → MLIR (mid-level) → LLIR (low-level).
Early development, not production-ready.

## Rules for every agent

1. **Update documentation** with every semantic code change. See
   [docs/DOC-IMPACT.md](docs/DOC-IMPACT.md) for which documentation.
2. **Add tests** for any functional change.
3. **Never suppress a diagnostic** to appease the compiler or Sonar:
   no `#pragma warning disable`, no `[SuppressMessage]`, no
   `.editorconfig` severity overrides, no `// NOSONAR`. Two
   exceptions: ANTLR-generated code under `src/*/ANTLR/`, and a
   tightly scoped S1135 pragma pair around a single TODO naming the
   slice that owns removing it, permitted only until that slice
   lands. Fix the root cause instead.
4. **Silent miscompilation is the worst defect.** Semantics are
   defined once in the IR and identical on every backend; never
   narrow, drop a carry, or wrap silently where the source semantics
   define a wider result. Targets range from 8-bit to 32-bit, ROM
   and RAM are severely limited, and physical registers are scarce
   on 8/16-bit targets — do not assume a wide machine.
5. **Do not bypass the pre-commit hooks** (`git commit --no-verify`
   is a severe violation). The local hook runs nudge coaching over
   build diagnostics. The full test suite and CRAP check run in the
   GitHub `Build & Test` workflow, not locally; a failing spec
   (red tests committed as the spec) is never blocked by a local
   guard, and the pull request cannot merge until the suite is
   green. If a hook fails, fix the underlying issue and retry.

## Glossary

`GLOSSARY.md` is the project's ubiquitous language: every agent uses
its terms, with its meanings, in code, tests, issues, and discussion,
and does not drift to synonyms it lists under `_Avoid_`. It is a
glossary and nothing else — no implementation detail, no spec, no
scratch pad. The component that designs or proposes work (the
domain-modeling step, before spec-writing) owns updating it: when a
term is resolved or sharpened during design, update `GLOSSARY.md`
inline at that moment, in the same change. Format: under
`## Language` (grouped under subheadings when natural clusters
emerge), each entry is `**Term**:` followed by a one-or-two-sentence
definition of what the term IS, bolding other glossary terms it
mentions, then an `_Avoid_:` line listing rejected synonyms. Only
terms specific to this project belong; general programming concepts
do not.

## Work tracking

Work is tracked as GitHub Issues. The spec is the failing test files
— NUnit (`test/GameVM.Compiler.*.Tests/`) for unit behavior,
Reqnroll (`test/GameVM.Compiler.Specs/`) for acceptance and
end-to-end — and failing spec tests are committed red. See
`docs/agents/issue-tracker.md`. Triage labels: `needs-triage`,
`needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix` (see
`docs/agents/triage-labels.md`). Domain docs: one `GLOSSARY.md` +
`docs/adr/` at repo root (see `docs/agents/domain.md`).

## Links

- Repository: https://github.com/kennethcochran/GameVM
- [README.md](README.md) · [LICENSE](LICENSE) (Unlicense) ·
  [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md)
