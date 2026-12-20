# GameVM Agent Instructions — test/

For agents writing tests under `test/`. Supplements the
[root AGENTS.md](../AGENTS.md).

- Unit tests: NUnit, `test/GameVM.Compiler.*.Tests/`.
- Acceptance/end-to-end: Reqnroll/Gherkin,
  `test/GameVM.Compiler.Specs/`.
- A `Then` step asserts observable behavior, never emitted bytes.
  Exact codegen belongs in NUnit; a byte pin needs a comment naming
  the silent miscompile it guards.
- Every assertion must discriminate: it fails if the behavior is
  wrong, and no skip, fallback, or early exit bypasses it.

## Running tests

Use the NUnitLite TestRunner, not `dotnet test` (vstest's testhost
deadlocks on startup in the dev VM):

```bash
dotnet run --project test/GameVM.TestRunner
dotnet run --project test/GameVM.TestRunner -- --test=GameVM.Compiler.Core.Tests.MyFixture
```

Name the executor when reporting results.

## MAME scenarios

`test/GameVM.Compiler.Specs/Features/MameExecution.feature` runs
compiled ROMs in real MAME (`dotnet run --project
src/GameVM.DevTools -- mame install`). Without MAME or a display,
scenarios report skipped, not failed. `GAMEVM_SKIP_MAME=1` forces
the skip.
