# GameVM Agent Instructions — src/

Instructions for agents touching compiler source under `src/`.
Supplements the [root AGENTS.md](../AGENTS.md).

## Architecture

- **HLIR**: language-agnostic tree preserving high-level semantics.
- **MLIR**: control-flow graph; optimizations and resource
  management. MLIR has its own types and uses no LLIR types.
- **LLIR**: accumulator-based virtual ISA, close to machine code.
  Instruction definitions live in the LLIR code
  (`GameVM.Compiler.Core/IR/`); there is no separate ISA document.
  `LowLevelIR.cs` is the obsolete legacy hierarchy.
- **Frontends** (`GameVM.Compiler.Pascal`, …) parse languages;
  **Core** holds IR transformations; **Backends**
  (`GameVM.Compiler.Backend.*`) generate platform code;
  **Optimizers** are separate mid/low-level projects.
- Platform constraints (RAM, CPU) are in `docs/platforms/specs/`.
  Focus on architecture-independent optimizations in MLIR first;
  platform-specific optimization comes later.

## Build

.NET 10 SDK; JDK 21+ only for ANTLR parser generation.

**Build via nudge, never bare `dotnet build`.** Nudge turns build
diagnostics into coaching guides (Why / Do this / AVOID); read the
Why, follow Do this, heed AVOID — it names the metric-gaming dodges
(suppression, rule-dodging restructures) explicitly. Fix the
underlying issue, then rebuild to confirm the diagnostic is gone
because the code changed. If a guide's advice is wrong or missing,
file it at `kennethcochran/nudge` — that feedback is the point of
dogfooding.

```bash
DOTNET_ROOT=$HOME/dotnet PATH=$HOME/.dotnet/tools:$HOME/dotnet:$PATH \
  nudge --sln GameVM.sln --baseline .nudge/baseline.txt
```

(`DOTNET_ROOT` is required for the nudge apphost to find the runtime
in this environment.) All warnings are errors, including Sonar and
Roslyn analyzer warnings.

## Sonar verification

After changing code, check SonarCloud for the pull request: zero
open issues is the bar. The CLI, when available:
`sonar list issues -p kennethcochran_GameVM --resolved=false`,
`sonar analyze --staged`, `sonar show rule <RULE_KEY>`,
`sonar show quality-gate -p kennethcochran_GameVM`. Fix HIGH,
BLOCKER, and SECURITY findings before calling work complete; never
suppress one (root rule 3). Note nudge sees only build diagnostics:
rules the analyzer packages ship inactive or info-level, and
non-C# rules, surface only in the SonarCloud scan — decompose
proactively rather than waiting for Sonar to flag complexity.

## Code standards

- Classes, methods, namespaces: PascalCase. Variables: camelCase.
  Constants: UPPER_SNAKE_CASE.
- XML documentation comments on public APIs. Avoid deep nesting.
  Write testable code; prefer dependency injection.
- Comments are a necessary evil: express it in code first; a
  comment must earn its place and states why, never what.

## Common tasks

**Adding an LLIR instruction:** add a `LlirInstructionKind` value
(`GameVM.Compiler.Core/IR/Enums/LlirInstructionKind.cs`), emit it
from the lowering transformer, handle it in optimizer passes,
implement it in target backends, add test cases.

**Backend optimization:** implement in the appropriate optimizer
project, add unit tests in the corresponding `.Tests` project,
consider performance impact.
