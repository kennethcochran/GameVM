# ADR-008: MLIR as a CFG Flattened to SoA

Date: 2026-11-28

## Status

Accepted

## Context

The IR redesign (approved 2026-11-07) requires MLIR to be a real CFG
flattened to struct-of-arrays: basic blocks with terminators and edges,
and branches referencing stable Block IDs instead of StringPool label
offsets. MLIR is itself the CFG in data-oriented form; it is not a flat
list a separate pass derives a CFG from. The transformer creates it
directly from the HLIR, with zero unnecessary steps between HLIR and
MLIR.

## Decision

**The HLIR→MLIR transformer builds the CFG directly.** Labels
pre-allocate their Block ID when they are created, so a forward
reference (a branch to a label not yet emitted) names the block the
label will open. A `Label` opens its pre-allocated block; any other
instruction goes into the currently open block, opening a fresh one
first when the previous instruction was a `Branch` or a `Return`
(textbook leader rule: a new block starts at every label and after
every branch and every return). Every `Branch` is flagged `Terminator`
and carries the Block ID of its target block as its operand;
conditional branches additionally carry the `Conditional` flag, set at
emit time. A branch naming a label with no `Label` instruction in the
stream, or carrying no target operand, is malformed MLIR and fails
loudly (`ErrorCode.UnhandledInstruction`) instead of emitting a branch
to a target that does not exist.

**There is no separate CFG construction step.** No pass re-derives
blocks from the MLIR, and `CompileUseCase` constructs no `CfgTable`:
the branch encoding is validated by the transformer itself on every
compilation, and `CompilationResult` carries no CFG. The MLIR is the
CFG; a second derivation of it would be an unnecessary step.

**One conditionality rule.** Whether a branch can fall through is the
`Conditional` flag the transformer sets at emit time. The backend's
`MidToLowLevelTransformer.ProcessBranch` reads that flag to decide
between a conditional `Branch` and an unconditional `Jump`; the
preceding `Transition`/`Bcs` marker only selects which 6502
conditional the branch uses. There is no shared heuristic inferring
conditionality from the preceding instruction.

**Block IDs stop at the MLIR→LLIR boundary.** `MidToLowLevelTransformer`
resolves each branch's Block ID back to the pool offset of the `Label`
that opens the target block, so the LLIR keeps the label-offset
encoding the code generator already resolves. The ROM bytes a
compilation produces are unchanged by this slice. A branch naming a
block with no label fails loudly at the boundary, where passing the
Block ID through would let the code generator resolve it as a pool
offset and jump to the wrong address silently.

## Consequences

- **Positive**: the MLIR is a real CFG — blocks, terminators, edges,
  Block IDs — so later pipeline stages can reason about control flow
  instead of re-deriving it from labels.
- **Positive**: branch targets are stable handles. Renaming or
  re-interning a label cannot silently retarget a branch.
- **Positive**: the CFG is observable in the MLIR itself — Block IDs,
  `Terminator` flags, and the `Conditional` flag ride on the
  instructions, so tests and tooling can read blocks and edges from any
  compilation instead of taking the wiring on trust.
- **Neutral**: LLIR and code generation still carry label pool offsets.
  Block IDs do not propagate past MLIR in this slice; that is later
  work (the LLIR kind-set slice), not a gap in this one.
- **Neutral**: `Return` instructions close their block (a new block
  starts after every `Return`) but are not flagged `Terminator`; that
  flag is carried by `Branch` only.

## Alternatives Considered

- **Propagate Block IDs through LLIR to code generation**: rejected for
  this slice — it rewrites the code generator's label resolution for
  no behavior gain, and the boundary resolution keeps the ROM bytes
  identical, which is what the slice's green guard
  (`ProgramComputingAProduct`) pins.
- **Add Block IDs but leave branch operands as pool offsets**: rejected
  — the redesign requires branches to reference Block IDs, and a pool
  offset is not a stable handle: it depends on interning order, so two
  compilations of the same program can assign different offsets to the
  same label.
