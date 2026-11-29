# ADR-008: MLIR as a CFG Flattened to SoA

Date: 2026-11-28

## Status

Accepted

## Context

The IR redesign (approved 2026-11-07) requires MLIR to be a real CFG
flattened to struct-of-arrays: basic blocks with terminators and edges,
and branches referencing stable Block IDs instead of StringPool label
offsets. Before this change the MLIR was a flat instruction list: the
`CfgConstructionPass` / `CfgTable` machinery existed and assigned Block
IDs, but nothing in the pipeline constructed them, and every branch
carried the target label's StringPool offset as its operand — an offset
that depends on interning order, not on the program's control flow.

## Decision

**The HLIR→MLIR transformer builds the CFG.** `HlirTreeToMlirTransformer`
finishes lowering by running `CfgConstructionPass` over the stream it
just emitted: every `Branch` is flagged `Terminator`, every instruction
is assigned a Block ID (1-based handles, 0 = unassigned), and every
branch operand is rewritten from the target label's pool offset to the
Block ID of the block that label opens. A branch naming a label with no
`Label` instruction in the stream, or carrying no target operand, is
malformed MLIR and fails loudly (`ErrorCode.UnhandledInstruction`)
instead of emitting a branch to a target that does not exist.

**Every compilation constructs the CFG.** `CompileUseCase` builds the
`CfgTable` from the MLIR on every compilation, re-deriving the blocks
from the branch operands (Block IDs) with a resolver that reads the
target block by its first instruction and adds the fall-through
successor for a conditional branch. A branch naming a block with no
instruction fails loudly there too. The table is returned by the
wiring and exposed on `CompilationResult.Cfg` (null when compilation
fails before the CFG step): the construction must be observable, or
the wiring is untestable — removing the call would change nothing any
test could see. No compilation stage consumes the table yet.

**One conditionality rule.** Whether a branch can fall through is
decided by `CfgConstructionPass.BranchIsConditional`, shared by the
transformer and `CompileUseCase`: a branch preceded by `Cmp` or `Load`
is conditional, and one preceded by a `Transition` or `Bcs` marker is
conditional when that marker follows a `Cmp`. This is the same rule the
backend's `MidToLowLevelTransformer.ProcessBranch` uses to decide
between a conditional `Branch` and an unconditional `Jump`; the CFG and
the backend must agree on it, or the CFG claims a fall-through edge the
ROM does not have (or misses one it does).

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
- **Positive**: the CFG is observable — the table rides on
  `CompilationResult.Cfg`, so tests and tooling can read blocks and
  edges from any compilation instead of taking the wiring on trust.
- **Neutral**: LLIR and code generation still carry label pool offsets.
  Block IDs do not propagate past MLIR in this slice; that is later
  work (the LLIR kind-set slice), not a gap in this one.
- **Neutral**: `Return` instructions are not flagged `Terminator` yet,
  so code after a `Return` stays in the same block unless it is a
  branch target. Flagging returns is follow-on work, not part of this
  slice.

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
