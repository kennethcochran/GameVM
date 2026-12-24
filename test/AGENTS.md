# GameVM Agent Instructions — test/

For agents writing tests under `test/`. Supplements the
[root AGENTS.md](../AGENTS.md).

- Unit tests: NUnit, `test/GameVM.Compiler.*.Tests/`.
- Acceptance/end-to-end: Reqnroll/Gherkin,
  `test/GameVM.Compiler.Specs/`.
- A `Then` step asserts observable behavior, never emitted bytes.
  Exact codegen belongs in NUnit, where a byte pin needs a
  comment naming the silent miscompile it guards. That comment
  requirement applies to NUnit pins; in Gherkin there are no
  byte pins at all (below).
- Every assertion must discriminate: it fails if the behavior is
  wrong, and no skip, fallback, or early exit bypasses it.
- The hex-sequence step (`the output binary should contain the
  hex sequence`) is not available for new scenarios, with no
  guarded-pin exception; assert what the programmer observes,
  via the behavioral step library. Pre-existing pins are
  grandfathered history to migrate, never a pattern to copy.
- Naming follows `src/AGENTS.md`: PascalCase types and methods,
  camelCase variables, UPPER_SNAKE_CASE constants — tests
  included.

## MAME scenarios

`test/GameVM.Compiler.Specs/Features/MameExecution.feature` runs
compiled ROMs in real MAME (`dotnet run --project
src/GameVM.DevTools -- mame install`). Without MAME or a display,
scenarios report skipped, not failed. `GAMEVM_SKIP_MAME=1` forces
the skip and is for local iteration only. A skipped scenario is
unverified, not passed: it blocks a merge-ready report until the
scenario has passed on the current head (a CI run of that head
counts; a pass on an earlier revision does not), and whoever
reports results names the skip rather than letting it read as a
pass.
