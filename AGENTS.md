# GameVM Agent Instructions

Applies to every agent in this repository. Folder-scoped
`AGENTS.md` files (`src/`, `docs/`, `test/`) add instructions for
work under those folders; deeper files win on conflict.

GameVM compiles high-level languages (Pascal first) to native
machine code for 2nd–5th generation consoles (Atari 2600 first).
Pipeline: HLIR → MLIR → LLIR → ROM.

## Rules

1. Update documentation with every semantic code change
   ([docs/DOC-IMPACT.md](docs/DOC-IMPACT.md) says which).
2. Add tests for any functional change.
3. Never suppress a diagnostic: no `#pragma warning disable`, no
   `[SuppressMessage]`, no `.editorconfig` severity overrides, no
   `// NOSONAR`. Exceptions: ANTLR-generated code under
   `src/*/ANTLR/`, and a tightly scoped S1135 pragma pair around a
   single TODO naming the slice that owns removing it, only until
   that slice lands. Fix the root cause.
4. Silent miscompilation is the worst defect. Semantics are defined
   once in the IR, identical on every backend. Never narrow, drop a
   carry, or wrap silently where source semantics define a wider
   result. Silent failure is a defect: loud error or correct
   behavior, never a quiet no-op. Do not assume a wide machine:
   targets are 8–32 bit with severely limited ROM, RAM, and
   registers.
5. Never bypass pre-commit hooks (`--no-verify` is a severe
   violation). If a hook fails, fix the cause and retry. The
   full-suite gate runs in GitHub `Build & Test`, not as a local
   hook; the local suite below still runs before pushing, and
   failing spec tests committed red are never blocked locally.

## Commands

Build/quality gate and local suite, exact:

```bash
dotnet tool restore
dotnet tool run nudge -- --sln GameVM.sln --baseline .nudge/baseline.txt
dotnet run --project test/GameVM.TestRunner
# one fixture: append -- --test=<Full.Test.Name.Filter>
# MAME unavailable: prefix the suite with GAMEVM_SKIP_MAME=1
```

Never bare `dotnet build` or `dotnet test`. Name the executor
(NUnitLite TestRunner) when reporting results; a test run that
never executed is a blocker to report, not a pass.

## Glossary

`GLOSSARY.md` is the project's ubiquitous language: use its terms,
with its meanings, in code, tests, issues, and discussion; do not
drift to synonyms it lists under `_Avoid_`. It is a glossary and
nothing else — no implementation detail, no spec, no scratch pad.
The component that designs or proposes work owns updating it: when
a term is resolved or sharpened during design, update it inline in
the same change. Format: under `## Language`, each entry is
`**Term**:` plus a one-or-two-sentence definition of what the term
IS (bolding other glossary terms it mentions), then an `_Avoid_:`
line of rejected synonyms. Only project-specific terms belong.

## Work tracking

Work is tracked as GitHub Issues; the spec is failing test files
committed red — NUnit (`test/GameVM.Compiler.*.Tests/`) for unit
behavior, Reqnroll (`test/GameVM.Compiler.Specs/`) for acceptance
and end-to-end. See `docs/agents/issue-tracker.md`,
`docs/agents/triage-labels.md`, `docs/agents/domain.md`.

[README.md](README.md) · [LICENSE](LICENSE) (Unlicense)
