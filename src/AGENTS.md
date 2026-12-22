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

### Stage placement

Each piece of functionality belongs to one pipeline stage — front
end, middle end, or back end — and earlier stages must be
expressible without reference to later ones. This is general: it
holds for every frontend language and every backend target, not
just the ones currently implemented.

Placement is a map inside a vertical slice, not a slice boundary.
Slices implement one feature end to end and normally change
several stages in the same slice; stage placement identifies
which changes each stage needs and which stage owns each piece.
It is never a reason to split a feature into per-stage horizontal
slices.

- **Backend concerns never enter front-end or middle-end
  components directly.** No backend types, registers, addressing
  modes, instruction semantics, or hardware facts in a frontend,
  in HLIR, or in MLIR. If a design for an earlier stage can only
  be stated using a backend concept, the functionality is placed
  in the wrong stage — move it later, or restate it in the
  earlier stage's own terms.
- **The optimization caveat.** A backend may supply data an
  earlier stage needs for an optimization that would be too
  costly or impossible if deferred to a later stage. That data
  crosses as abstract capability or cost data through an
  interface the earlier stage defines — never as the backend
  concept itself, and never as a reference from the earlier
  stage to a backend. Optimization is not a current priority:
  deferring a decision to the stage that owns it is the
  default, and pulling a backend fact earlier needs its
  justification stated where the interface is defined.
- **When in doubt, place later.** A behavior implemented in a
  later stage can be moved earlier deliberately, with the
  interface above; a backend assumption baked into an earlier
  stage silently constrains every language and target that
  passes through it.

## Build

.NET 10 SDK; JDK 21+ only for ANTLR parser generation. All warnings
are errors, including Sonar and Roslyn analyzer warnings.

Build via nudge (command in root AGENTS.md). Follow each guide's
"Do this"; heed "AVOID" — it names the metric-gaming dodges. Fix the
underlying issue, then rebuild to confirm the diagnostic is gone
because the code changed. If a guide is wrong or missing, file it at
`kennethcochran/nudge`.

## Sonar

After changing code, check SonarCloud for the pull request: zero
open issues is the bar; never suppress one (root rule 3). Nudge sees
only build diagnostics — inactive, info-level, and non-C# rules
surface only in the SonarCloud scan, so decompose proactively
rather than waiting for Sonar to flag complexity.

## Code standards

- Classes, methods, namespaces: PascalCase. Variables: camelCase.
  Constants: UPPER_SNAKE_CASE.
- Comments are a necessary evil (Clean Code): express it in code
  first. A comment earns its place only by stating what the code
  cannot express — why it is written this way, or why a design was
  chosen over another — never what the code does.

## Adding an LLIR instruction

Add a `LlirInstructionKind` value
(`GameVM.Compiler.Core/IR/Enums/LlirInstructionKind.cs`), emit it
from the lowering transformer, handle it in optimizer passes,
implement it in target backends, add test cases.
