# Compiler Documentation

The compiler's implemented reality is stated by the code and tests; this directory holds reference notes on:

- **IR pipeline** — AST `InstList` → HLIR → MLIR → LLIR (all Struct-of-Arrays `InstList`)
- **LLIR ISA** — implemented 6502-adjacent opcode table
- **Atari 2600 codegen** — 4KB ROM emission, zero-page addressing, self-loop termination
- **Error handling** — categories, `GameVmException`, Diagnostic Journal

**Planned / aspirational compiler features** (type system, uniform language integration, inline assembly, modules, module resolution, dynamic loading, build system, CLI, superinstructions/JIT/optimization, LLIR ISA design) are tracked as planned work in GitHub Issues. They stay out of `docs/` until implemented, except for ADRs and documents recording an approved decision that state plainly at the top that the behavior is not yet implemented — see [`docs/AGENTS.md`](../AGENTS.md).

This directory is intentionally lean, and aspirational design is tracked in GitHub Issues. Shared vocabulary is in [`GLOSSARY.md`](../../GLOSSARY.md).