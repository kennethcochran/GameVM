# GameVM Agent Instructions — src/

For agents touching compiler source under `src/`. Supplements the
[root AGENTS.md](../AGENTS.md).

## Architecture

- **HLIR**: language-agnostic tree preserving high-level semantics.
- **MLIR**: control-flow graph; optimizations and resource
  management. The intended design gives MLIR its own types, with
  no LLIR types; arithmetic and branch markers still borrow LLIR
  kinds, and separating them is tracked under `MLIR-own-types`.
- **LLIR**: accumulator-based virtual ISA, close to machine code.
  Definitions live in `GameVM.Compiler.Core/IR/`; there is no
  separate ISA document. `LowLevelIR.cs` is the obsolete legacy
  hierarchy — do not extend it.
- **Frontends** (`GameVM.Compiler.Pascal`, …) parse languages;
  **Core** holds IR transformations; **Backends**
  (`GameVM.Compiler.Backend.*`) generate platform code;
  **Optimizers** are separate mid/low-level projects.
- Platform constraints: `docs/platforms/specs/`. Prefer
  architecture-independent MLIR optimizations over platform-specific
  ones.

## Build

.NET 10 SDK; JDK 21+ only for ANTLR parser generation. All warnings
are errors, including Sonar and Roslyn analyzer warnings.

Build via nudge, never bare `dotnet build`. Follow each guide's
"Do this"; heed "AVOID" — it names the metric-gaming dodges. Fix the
underlying issue, then rebuild to confirm the diagnostic is gone
because the code changed. If a guide is wrong or missing, file it at
`kennethcochran/nudge`.

```bash
DOTNET_ROOT=$HOME/dotnet PATH=$HOME/.dotnet/tools:$HOME/dotnet:$PATH \
  nudge --sln GameVM.sln --baseline .nudge/baseline.txt
```

## Sonar

After changing code, check SonarCloud for the pull request: zero
open issues is the bar; never suppress one (root rule 3). Nudge sees
only build diagnostics — inactive, info-level, and non-C# rules
surface only in the SonarCloud scan, so decompose proactively
rather than waiting for Sonar to flag complexity.

## Code standards

- Classes, methods, namespaces: PascalCase. Variables: camelCase.
  Constants: UPPER_SNAKE_CASE.
- XML documentation comments on public APIs.
- Comments are a necessary evil: express it in code first; a
  comment must earn its place and states why, never what.

## Adding an LLIR instruction

Add a `LlirInstructionKind` value
(`GameVM.Compiler.Core/IR/Enums/LlirInstructionKind.cs`), emit it
from the lowering transformer, handle it in optimizer passes,
implement it in target backends, add test cases.
