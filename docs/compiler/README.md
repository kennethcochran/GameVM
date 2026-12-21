# Compiler Documentation

The compiler's implemented reality is stated by the code and tests; this directory is an index to where that reality lives, not a duplicate of it. An opcode table copied here would rot against the enums that define it, so none is kept.

- **IR pipeline** — frontend AST (frontend-internal) → HLIR → MLIR → LLIR. HLIR is an array-of-structures tree (`HlirTree` in `src/GameVM.Compiler.Core/IR/Hlir/`); MLIR and LLIR are Struct-of-Arrays `InstList` programs. See [ADR-003](../adr/003-aos-tree-container.md), [ADR-004](../adr/004-frontend-seam-hlir-only.md), and [ADR-008](../adr/008-mlir-cfg.md).
- **LLIR ISA** — the virtual instruction set is defined by `LlirInstructionKind` in `src/GameVM.Compiler.Core/IR/Enums/`; MLIR kinds by `MlirInstructionKind` beside it. Those enums are the opcode table.
- **Atari 2600 codegen** — `src/GameVM.Compiler.Backend.Atari2600/` (4KB ROM emission, zero-page addressing, self-loop termination).
- **Error handling** — `GameVmException` and the semantic-error types in `src/GameVM.Compiler.Core/`; diagnostics fail loudly rather than miscompiling silently.

**Planned / aspirational compiler features** (type system, uniform language integration, inline assembly, modules, module resolution, dynamic loading, build system, CLI, superinstructions/JIT/optimization, LLIR ISA design) are tracked as planned work in GitHub Issues. They stay out of `docs/` until implemented, except for ADRs and documents recording an approved decision that state plainly at the top that the behavior is not yet implemented — see [`docs/AGENTS.md`](../AGENTS.md).

Shared vocabulary is in [`GLOSSARY.md`](../../GLOSSARY.md).
