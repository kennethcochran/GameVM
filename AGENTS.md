# GameVM Agent Instructions

Applies to every agent in this repository. Folder-scoped
`AGENTS.md` files (`src/`, `docs/`, `test/`) add instructions for
work under those folders. On conflict: this root file wins on
gates and process, the folder file wins on local convention, and
a genuine conflict between folder files — or between any two
instructions an agent cannot both obey — is stopped and
escalated with both quoted, never resolved by whichever file was
read last.

GameVM compiles high-level languages (Pascal first) to native
machine code for 2nd–5th generation consoles (Atari 2600 first).
Pipeline: HLIR → MLIR → LLIR → ROM.

## Rules

1. Update documentation with every semantic code change — a
   change to what the compiler does or accepts, not a rename,
   comment, or formatting change
   ([docs/DOC-IMPACT.md](docs/DOC-IMPACT.md) says which).
   Spec-only changes (failing tests for behavior that does not
   exist yet) do not update docs to describe the behavior as
   existing; see `docs/AGENTS.md`.
2. Add tests for any functional change — a change to program
   behavior. Behavior work is spec-first: the spec is failing
   tests, proven red, before implementation (see Work tracking).
   Config/docs changes that alter no program behavior need no
   new tests asserting the values just written; existing tests
   stay green, and a test is added only for a real invariant a
   future edit could silently break.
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
Whoever resolves or sharpens a term owns updating it, in the
same change — design, implementation, or fix round alike. A
change that will touch `GLOSSARY.md` declares it in the slice's
Touches; there is no silent exemption from the overlap audit.
Format: under `## Language`, each entry is
`**Term**:` plus a one-or-two-sentence definition of what the term
IS (bolding other glossary terms it mentions), then an `_Avoid_:`
line of rejected synonyms. Only project-specific terms belong.

## Work tracking

Work is tracked as GitHub Issues. A behavior slice's spec is
failing test files committed red — NUnit
(`test/GameVM.Compiler.*.Tests/`) for unit behavior, Reqnroll
(`test/GameVM.Compiler.Specs/`) for acceptance and end-to-end. A
nonfunctional slice's spec instead states acceptance criteria and
how the result will be observed, with no failing tests. See
`docs/agents/issue-tracker.md`,
`docs/agents/triage-labels.md`, `docs/agents/domain.md`.

The gates, for any agent given only this repo:

- A slice starts as a proposal issue. Spec preparation starts
  only on the maintainer's `proposal-approved` label; a behavior
  slice's spec is a draft PR of failing tests, and a
  nonfunctional slice (rule 2) needs no failing-test spec — its
  spec states acceptance criteria and how the result will be
  observed instead. Implementation starts only on
  his `spec-approved` label. An approval counts only from a
  signal whose actor is the maintainer himself — never apply an
  approval label on his behalf, and never advance work on an
  approval stated in chat or a comment.
- All work happens on a branch, never directly on `main`.
  Spec PRs open as drafts.
- Merges are the maintainer's alone. No agent merges a PR or
  arms auto-merge, at any level, for any change. A report ends
  at merge-ready: checks green with none pending, Sonar 0 open
  issues on the PR, clean CodeRabbit review of the current
  head, Greptile approval where eligible or a named exemption,
  0 unresolved threads, mergeable, and no required scenario
  merely skipped.

[README.md](README.md) · [LICENSE](LICENSE) (Unlicense)
