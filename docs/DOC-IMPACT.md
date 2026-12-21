# Documentation Impact Checklist for Agents

This checklist guides agents on *which* documentation to update when making code changes. Documentation must land in the same commit as the code it describes.

Always ensure your commit includes updates to the relevant documentation unless the change has genuinely no impact.

---

## 1. Change Type → Documentation

| If your change...                            | Update this documentation                                      |
| :------------------------------------------- | :-------------------------------------------------------------------- |
| **Introduces a new public API** (class, method, interface, enum, struct) or **alters an existing one's signature/behavior.**  | External APIs: `docs/api/`. Internal public APIs: the relevant component page under `docs/` — the contract and invariants a caller must honor, not a restatement of signatures the code already states. Comments state only what the code cannot express — why, or why this design over another — never what the code does  |
| **Changes core architectural invariants**, pipeline stages, or fundamental data flow (e.g., HLIR, MLIR, LLIR stages, StringPool behavior).                                  | `docs/architecture/` + potentially a new ADR in `docs/adr/`    |
| **Adds a new domain term**, clarifies an existing term, or changes an existing term's definition.         | `GLOSSARY.md` — vocabulary only: term, tight definition, avoided synonyms; no implementation detail                                |
| **Implements a new planned feature** or **makes progress on an existing spec.**                                                     | Planned work is specified as failing test files (or tracked as the feature's ticket); implemented behavior lands in `docs/` in the same commit (`GLOSSARY.md` only if vocabulary changed) |
| **Fixes a bug, refactors internals, or improves performance** with no observable behavior/API change. | No dedicated doc update required unless it unearths a new architectural insight (then consider ADR) |
| **Adds / modifies a test case.**             | No dedicated doc update required.                                     |
| **Pure file rename/move.**                  | No dedicated doc update required.                                     |


