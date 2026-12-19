# GameVM Context & Glossary

> **CONTEXT.md** is the high-fidelity, single-file source of truth for the GameVM compiler. It is **owned by `docs/AGENTS.md`**. If it describes something not in the code, that content is aspirational and lives under `.scratch/` until implemented.

---

## 1. Domain Glossary

| Term | Definition |
|---|---|
| **InstList** | Struct-of-Arrays (SoA) instruction container. Holds `byte[] Tags`, `ushort[] Flags`, `ushort[] ArgCounts`, `uint[] FixedOps`, `uint[] Extra`, `uint[] ExtraOffsets`, `int[] BlockIds`. |
| **InstListBuilder** | Auto-resizing incremental builder for `InstList`. |
| **StringPool** | Interned byte-buffer for identifiers; returns `uint` offsets. Shared across all IR stages. |
| **AST** | Parse-time `AstTree` (array-of-structures node array with contiguous child spans). Frontend-internal: each frontend owns its own copy (`GameVM.Compiler.Pascal.Ast`, `GameVM.Compiler.CSharp.Ast`) rather than sharing a Core type. |
| **MLIR** | Target-independent optimization stage `InstList`. |
| **LLIR** | Virtual Machine ISA `InstList` (`LlirInstructionKind`). |
| **IR Transformation** | `IIRSlabTransformer.TransformSlab(inputSlab, stringPool) -> InstList`. |
| **Mid Level Optimizer** | `IMidLevelOptimizer.OptimizeSlab(hlirSlab, stringPool, level) -> InstList`. |
| **Low Level Optimizer** | `ILowLevelOptimizer.OptimizeSlab(llirSlab, stringPool, level) -> InstList`. |
| **Backend** | `ICodeGenerator.GenerateFromSlab(llirSlab, stringPool, options) -> byte[]`. |
| **Frontend** | A language parser (`PascalFrontend`, `CSharpFrontend`) — `ParseToHlir: string → HlirTree`. Pascal frontend runs a dedicated `PascalSemanticAnalyzer` between AST build and HLIR lowering; violations return `HlirTree.Empty` and expose `SemanticErrors` (structured) + `LastParseErrors` (strings). |
| **String Handle** | A `uint` offset into the `StringPool`. |
| **InstIndex** | A readonly struct wrapping an instruction position in an `InstList`. |
| **BlockId** | A readonly struct wrapping a basic-block ID. |
| **SymbolId** | A readonly struct wrapping a symbol-table offset. |
| **SlotIndex** | A readonly struct wrapping a local/abstract-stack slot. |
| **SymbolTable** | SoA (Struct-of-Arrays) container for symbol metadata. Parallel arrays indexed by `SymbolId`: `Name[]`, `Kind[]`, `TypeId[]`, `ScopeId[]`, `FileId[]`, `Line[]`, `Col[]`, `StorageClass[]`. Embedded in the HLIR module file alongside code, types, and optional debug attributes. |
| **DeclarationContext** | SoA table tracking which container owns a symbol (function, block, module). Each entry carries `ParentContextId`, `OwnerSymbolId`, and `Kind`. Represents structural ownership, not language-specific visibility rules. |
| **ScopeId** | A readonly struct wrapping a declaration-context index in the `DeclarationContext` table. |
| **TypeId** | A readonly struct wrapping a type-table index. References existing HLIR type infrastructure (`IRType`, `IRField`, `IRParameter`). |
| **DebugAttributes** | Optional section in the HLIR module carrying debug metadata: `LineNumberTable` (IL offset → source line), `LocalVariableTable` (slot → name/type/scope), `ScopeTree` (context hierarchy). Absent in release builds. |

---

## 2. High-Level Architecture

GameVM is a **cross-compiler**: complex analysis, optimization, and transformation happen on the host (PC/Mac/Linux), producing a tailored binary (ROM or disk image) for a retro gaming target.

```
Pascal / C# source
   ↓ ParseToHlir           (PascalFrontend / CSharpFrontend — single method, string → HlirTree)
   ↓ PascalSemanticAnalyzer (dedicated pass, errors → HlirTree.Empty; positions from visitor side table)
HLIR HlirTree            (AoS semantic tree, same container pattern as AST)
   ↓ HlirTreeToMlirTransformer
MLIR InstList             (a real CFG: Block IDs, terminators, edges; optimizable)
   ↓ IMidLevelOptimizer.OptimizeSlab
Optimized MLIR
   ↓ MidToLowLevelTransformer.TransformSlab
LLIR InstList             (tags = LlirInstructionKind, 6502-adjacent)
   ↓ ILowLevelOptimizer.OptimizeSlab
Optimized LLIR
   ↓ Atari2600CodeGenerator.GenerateFromSlab
Atari 2600 ROM (4KB, $F000-$FFFF)
```

### Key Invariants

- **No OOP AST node hierarchy:** The parse tree is represented as an array-of-structures `AstTree` (AoS) with contiguous child spans. There is no `PascalAstNode` class tree. The `AstTree` is frontend-internal — not exposed across the `ILanguageFrontend` boundary.
- **Shared StringPool:** A single `StringPool` is created during `ParseToHlir` and threaded through every stage. Symbols never leave the pool as strings.
- **Handle-based addressing:** Cross-stage references between instructions, blocks, symbols, and slots use strongly-typed readonly structs (`InstIndex`, `BlockId`, `SymbolId`, `SlotIndex`).
- **MLIR is a CFG:** `HlirTreeToMlirTransformer` creates the CFG directly from HLIR: labels pre-allocate their Block ID on creation, a `Label` opens its block, a new block starts after every `Branch` and every `Return`, every `Branch` is flagged `Terminator` and carries its target block's ID as its operand, and conditional branches carry the `Conditional` flag, set at emit time. There is no separate CFG construction step. `MidToLowLevelTransformer` resolves Block IDs back to label pool offsets at the MLIR→LLIR boundary, so LLIR and code generation keep the label-offset encoding (see ADR-008).
- **Immutable InstList:** All `InstList` instances are constructed via `InstListBuilder`, with Block IDs, `Terminator` flags, and branch operands assigned at emit time. The list is immutable from the moment it is built; there is no in-place mutation step after construction. Optimizations produce a new `InstList`.

### Core APIs (C#)

```csharp
// Located in GameVM.Compiler.Core.IR.Soa
public readonly struct InstList { ... }
public struct InstListBuilder { ... }

// Located in GameVM.Compiler.Core.IR.Interfaces
public interface IIRSlabTransformer {
    InstList TransformSlab(InstList inputSlab, StringPool stringPool);
}

// Located in GameVM.Compiler.Application.Services
public interface IMidLevelOptimizer {
    InstList OptimizeSlab(InstList hlirSlab, StringPool stringPool, OptimizationLevel optimizationLevel);
}
public interface ILowLevelOptimizer {
    InstList OptimizeSlab(InstList llirSlab, StringPool stringPool, OptimizationLevel optimizationLevel);
}

// Located in GameVM.Compiler.Core.CodeGen
public interface ICodeGenerator {
    byte[] GenerateFromSlab(InstList llirSlab, StringPool stringPool, CodeGenOptions options);
}
```

### Operand Access

```csharp
// Fast path: <= 4 operands from FixedOps array
// Slow path: > 4 operands from Extra pool + ExtraOffsets
ReadOnlySpan<uint> InstList.GetOperands(int instIdx);
uint InstList.GetOperand(int instIdx, int operandIdx);
int InstList.GetOperandOffset(int instIdx, int operandIdx); // absolute index into flat operand arrays
```

### IR Stage Instruction Kinds

The HLIR stage is an AoS tree (`HlirTree`, `HlirNodeKind`). The AST stage (`AstTree`) is frontend-internal — not exposed across the `ILanguageFrontend` boundary. The MLIR and LLIR stages reuse the `InstList` SoA slab with `MlirInstructionKind` and `LlirInstructionKind` tag bytes respectively:

MLIR kinds are MLIR's own semantic vocabulary (issue #86): no emitted MLIR kind value equals an LLIR kind value, so an MLIR stream cannot carry an LLIR kind byte the backend passes through by coincidence. The one exception is the `Unknown` sentinel, which is byte `0` in both enums — it is not an instruction either stage may emit, so it sits outside the non-overlap invariant. The `MlirBoundaryAnalyzer` (GVM007) flags MLIR code referencing LLIR types, casting between the kind enums, or naming MLIR kinds with low-level vocabulary; the `MidToLowLevelTransformer` lowering boundary is the one place both vocabularies meet.

| Kind (`MlirInstructionKind`) | Byte | Operands | Meaning |
|---|---|---|---|
| `Nop` | 1 | — | no operation |
| `Label` | 2 | `[labelSlot]` | function entry / control-flow label |
| `Branch` | 3 | `[targetBlockId]` | conditional / unconditional branch to a basic block by stable Block ID |
| `Assign` | 4 | `[targetSlot, valueSlot]` | data movement (slot / pool-offset operands) |
| `Call` | 5 | `[calleeSlot]` | function call; argument values are assigned to the callee's parameter slots before the `Call`, never carried as its operands |
| `Output` | 6 | `[0=write / 1=writeln]` | built-in output; backends without a console reject it loudly |
| `Add` / `Subtract` / `Multiply` | 7 / 8 / 9 | `[leftSlot, rightSlot]` | arithmetic on values |
| `BitwiseAnd` / `BitwiseOr` / `BitwiseNot` | 10 / 11 / 12 | `[leftSlot, rightSlot]` / `[operandSlot]` | bitwise operations on values |
| `Compare` | 13 | `[leftSlot, rightSlot]` | relates two values without naming processor flags |
| `Constant` | 14 | `[literalSlot]` | materializes a literal value |
| `BranchOnEqual` / `BranchOnGreaterOrEqual` | 15 / 16 | — | the following `Branch` is taken when the preceding `Compare` found the values equal / the left greater than or equal to the right |
| `Return` | 17 | `[expr?]` | return from current function |
| `Variable` / `ExpressionStatement` | 18 / 20 | — | declaration / expression scaffolding |

Operands are either **slot IDs** (`StringPool` offsets for temporaries/constants/labels) or **`InstIndex` handles** referencing other instructions. Identifiers are always interned pool offsets — never `string.GetHashCode()`, which is non-reversible.

**LLIR ISA** — a minimal, 6502-adjacent virtual ISA (`LlirInstructionKind`):

| Kind | Byte | Operands | Description |
|---|---|---|---|
| `Label` | 0xC0 | `[funcNameHash]` | entry point / control-flow label |
| `Load` | 0xC1 | `[reg, value]` or `[reg, addrLow, addrHigh]` | load immediate or from address |
| `Store` | 0xC2 | `[reg, addrLow, addrHigh?]` | store; **zero-page** (`0x85`) when address `<$100`, else absolute (`0x8D`) |
| `Call` | 0xC3 | `[target]` | JSR |
| `Jump` | 0xC4 | `[target]` | JMP |
| `Branch` | 0xC5 | `[condition?, target]` | conditional branch (JUMPZ/JUMPN etc.) |
| `Return` | 0xC6 | — | RTS |
| `Syscall` | 0xC7 | `[vector]` | OS / TIA vector trap |
| `Multiply` | 0xD2 | `[right, 0, scratchM, scratchN]` or `[rightVal, scratchM, scratchN]`; with `WideResult`: four source bytes as `(value, isAddress)` pairs, destination low/high (high = 256 for a one-slot destination), six scratch bytes (multiplicand, multiplier, and result low/high pairs) | unsigned product; narrow form is an 8-bit inline shift-and-add routine (22 bytes), product left in A, used only when the product provably fits in one byte; wide form is a 16-bit shift-and-add routine (58 bytes, 54 for a one-slot destination) accumulating the product in RAM result scratch — a one-slot destination is a write-only TIA register and is never read — and storing the product's low 16 bits (low byte alone for a one-slot destination) to the destination slots once, after the loop; scratch are compiler-allocated zero-page bytes |

Register encoding: `0` = accumulator (A), `1+` = R0, R1, …. Addresses are low-byte-first; zero-page form is chosen when the resolved address `< $100` (variable in Atari zero-page `$80`-`$FF`). Function names and identifiers are 32-bit `StringPool` hashes resolved by `MidToLowLevelTransformer`.
### Error Handling

- Errors are categorised **Fatal / Error / Warning / Info**, reported through `GameVmException` (C#) carrying an `ErrorCode` and a context dictionary.
- Compiler diagnostics are written to a lightweight **Diagnostic Journal**, never mixed into the executable instruction slab (metadata header has a Diagnostic Present flag on the affected instruction).
- Error codes are grouped by domain: general (0x0001 OutOfMemory, 0x0002 InvalidArgument), file (0x1000+), network (0x2000+), module (0x3000+), backend/codegen (0x4000+).
- `GameVmException` lives in `GameVM.Compiler.Core.Exceptions`; `ErrorCode` and `ErrorSeverity` live in `GameVM.Compiler.Core.Enums`. The context dictionary carries the construct name and whatever position info the stage has (IR stages below the frontend generally only have slab indexes).

### Fail-Loud Error Contract (Slice 1)

Silent miscompilation is a P0 defect: every stage must either lower a construct
correctly or throw a `GameVmException` naming it — never a quiet `Nop`.

- **L1 — `MidToLowLevelTransformer`:** MLIR `Nop` (the write/writeln stub — the 2600
  has no console) and any MLIR kind with no LLIR mapping now throw
  `ErrorCode.UnhandledInstruction` naming the kind and slab index.
### Pascal Semantic Errors (Ticket 01)

- `PascalFrontend` now runs `PascalSemanticAnalyzer` between AST build and HLIR lowering.
- Violations are accumulated in one pass (never abort early), each as a `SemanticError` with line/column from the visitor's per-node source-position side table.
- Frontend returns `HlirTree.Empty`, populates `LastParseErrors` (message strings, keeps existing grep tests) and `SemanticErrors` (structured — ticket 02 will propagate through `CompilationResult`).
- Error messages are byte-identical to the prior transformer checks:
  - `Undefined variable '{name}'`
  - `Type mismatch: cannot assign '{valueText}' to Integer variable '{targetName}'`
- Named types are resolved: the visitor visits the `type` section and emits a
  `TypeDefinition` node (Identifier child carrying the declared name, then the
  underlying type — a bare `TypeDefinition` leaf naming it for an alias, member
  identifiers for an enumerated type, bound constants for a subrange; a bare
  leaf with no children remains a type reference). The analyzer registers each
  definition (scoped to the callable, like variable declarations) and resolves
  a variable's named type transitively through alias chains — an integer
  subrange resolves to Integer — so the PAS0002 check applies to a variable of
  a named Integer type exactly as to a plain Integer variable. The same check
  applies at call sites: each callable's value parameters are recorded with
  their resolved types (scoped like the callable declaration), and a string
  or boolean literal passed to an Integer parameter reports PAS0002
  `Type mismatch: cannot pass '{value}' to Integer parameter '{name}'`
  instead of reaching lowering as a slot named after its text. A type name
  that is neither built in (`integer`, `boolean`, `char`, `real`, `string`,
  `byte`, `word`, `shortint`, `longint`) nor declared reports PAS0004
  `Undefined type '{name}'`, including an alias chain ending at an undeclared
  name, reported once naming the undeclared type at the end of the chain. An
  inline type form in a variable declaration (`array[1..10] of Integer`,
  `set of Integer`) is not a name reference and is never reported. A declared
  definition shadows a non-reserved built-in name (`byte`, `word`, `shortint`,
  `longint`) in scope, and a subrange bound naming an integer constant —
  directly or through a constant alias — classifies the subrange as Integer.
  A type definition lowers to a HLIR `Nop`: it is a declaration only, and must not
  lower its name identifier as a variable read.

### Slice 1 Frontend Correctness (F1)

- **F1 — Unary minus.** `VisitSignedFactor` used to visit the factor twice and
  wrap it in a 1-child `BinaryOp`, which `BuildBinaryOp` rejected (needs ≥2
  children) — `x := -y;` vanished silently. It now emits the new
  `PascalAstNodeKind.UnaryOp` (payload `'-'`, single operand child).
  `PascalAstToHlirTransformer` lowers it to the previously-never-produced
  `HlirNodeKind.UnaryOp`, constant-folding integer literals and named constants
  to their 16-bit two's complement value (`-5` → `65531`);
  `HlirTreeToMlirTransformer` lowers `-x` to MLIR `Sub(0, x)` carrying the
  `WideResult` flag, because negation produces a 16-bit result even from a
  one-slot operand. The Atari backend lowers that Sub as two byte pairs:
  the low pair runs through LLIR to `SEC; SBC` on the 6502, and the high
  pair carries `CarryIn`, so its `SBC` is emitted without a `SEC` of its
  own and consumes the borrow the low byte produced.
  `PascalSemanticAnalyzer` recurses into `UnaryOp` children so
  `x := -undeclared` still reports PAS0001.

### Pascal Procedure Declarations (Slice 2)

- **Zero-argument user procedures now lower end-to-end.** `PascalToAstVisitor.VisitBlock`
  visits `procedureAndFunctionDeclarationPart`; a parameterless `procedureDeclaration`
  becomes a `MethodDeclaration` AST node (payload = name pool offset, single child = the
  declaration's `Block`). Before this slice the visitor never visited the declaration
  part, so every user procedure body was silently dropped and a call to one compiled to
  the backend's unresolved-label fallback (`JSR $F000`, the reset entry).
- `PascalAstToHlirTransformer` lowers a nested `MethodDeclaration` through the same
  `ProcessFunction` path as the program entry, appending an implicit `Return` to the
  body (Pascal procedures return by reaching the end of their block; the HLIR contract
  expects a callable body to end in an explicit `Return`, which HLIR→MLIR flags
  `CalleeReturn` so the backend emits a real `RTS`). The program entry gets no implicit
  return — its return is the halt loop.
- `PascalSemanticAnalyzer.ProcessMethodDeclaration` is now live code (it was written
  for a node the visitor never emitted): a procedure body's declarations register and
  its statements are checked, so an undeclared variable inside a body reports PAS0001.
- **Callable scopes are restored after lowering.** Both the transformer
  (`ProcessFunction` snapshots `_constantValues`) and the semantic analyzer
  (`ProcessMethodDeclaration` snapshots its declared sets) restore the enclosing
  scope when a callable finishes: a procedure-local `const k = 2` shadows the
  program-level `k` only inside the procedure. Without the restore, the local value
  leaked into the enclosing body — later folds resolved to the wrong constant
  (transformer) and out-of-scope uses passed the undefined-variable check (analyzer).
- **Procedure identifiers intern canonically lowercase** (`InternIdentifier` in the
  visitor, used by the declaration site and `VisitProcedureStatement`): Pascal is
  case-insensitive, so `Bump` declared and `bump;` called must share one pool offset
  or the call's label never resolves. String literals are not normalized.
- **Instruction flags are semantics.** `DefaultLowLevelOptimizer.OptimizeSlab` copies
  every surviving instruction with its original `InstructionFlag`s; it previously
  rebuilt instructions with `InstructionFlag.None`, silently stripping `CalleeReturn`
  (a called procedure's return became a jump to the halt loop). Regression-tested in
  `LowLevelOptimizerTests.OptimizeSlab_ShouldPreserveInstructionFlags`.
- **Parameterless function declarations lower like procedures.** A `function`
  with no formal parameter list becomes a `MethodDeclaration` (payload =
  lowercased name offset, child = body Block) and lowers through
  `ProcessFunction` with an implicit Return; the function name is in scope as
  a variable inside its body (the return target), so `Seven := 42` is
  accepted, and it leaves scope when the body ends. The node carries the
  `PascalAstNodeMarkers.Function` flag so the analyzer can tell it from a
  procedure: a procedure name assigned inside its own body is still
  PAS0001, and the program entry's `MethodDeclaration` ("main") carries no
  flag either. The analyzer matches declared variables case-insensitively
  through a name index that returns the declaration's own offset: the pool
  is case-sensitive while Pascal identifiers are not, and callable names
  are interned lowercased while references keep source case — so a
  mixed-case assignment to an Integer (`X := 'hello'` for `var x:
  Integer`) reports PAS0002 naming the declared variable. The index is
  consulted before any exact-offset match, so a shadowing local wins over
  an outer declaration of the same name in a different case. The function
  result variable carries no type: when it is registered, any inherited
  type entry for its (lowercased) offset is removed, so an enclosing
  variable of the same name cannot lend the result its type — the
  snapshot restore puts the enclosing entry back when the body ends.
  The result variable is likewise not an enclosing constant of the same
  name: the transformer removes the callable's name from the constant map
  while lowering its body, so identifiers there resolve to the result
  variable instead of folding to the constant's value; the restore returns
  the enclosing constant afterward. The removal matches the constant by
  name, case-insensitively: the callable name is interned lowercased
  while an enclosing constant keeps source case, so their pool offsets
  differ and an offset-based removal would miss it. Every case variant
  is removed, not just the first: nested scopes can leave two
  differently cased keys in the map, and a leftover key still folds
  that spelling to the constant. A procedure has no result variable,
  so it keeps the enclosing constant. A folded named-constant read emits
  a `LiteralInt` whose payload is the StringPool offset of the value's
  text, never the raw value: the backend resolves a `LiteralInt` payload
  as a pool offset, so a raw value could name another pool entry and load
  a variable's address instead of the constant. Mixed-case spellings of one variable share one zero-page slot downstream (the
  backend allocates addresses per variable name, case-insensitively), so
  `COUNT := 7` for a declared `count` stores where `count` reads.
  Regression-tested in
  `PascalToAstVisitorTests.FunctionDeclarationProducesMethodDeclaration`,
  `PascalSemanticAnalyzerTests.FunctionNameAssignmentInsideFunctionIsNotUndefinedVariable`,
  `PascalSemanticAnalyzerTests.ProcedureNameAssignmentInsideProcedureIsUndefinedVariable`,
  `PascalSemanticAnalyzerTests.MixedCaseReferenceToIntegerVariableReportsTypeMismatch`,
  `PascalSemanticAnalyzerTests.MixedCaseTypeMismatchNamesTheReferencedVariable`,
  `PascalSemanticAnalyzerTests.ShadowedNameResolvesToLocalDeclaration`,
  `PascalSemanticAnalyzerTests.FunctionNameDoesNotInheritEnclosingVariableType`,
  `PascalProcedureDeclarationTests.FunctionNameDoesNotFoldToEnclosingConstant`,
  `PascalProcedureDeclarationTests.FunctionNameDoesNotFoldToEnclosingConstantRegardlessOfCase`,
  `PascalProcedureDeclarationTests.FunctionNameShadowsEveryCaseVariantOfEnclosingConstant`,
  `PascalProcedureDeclarationTests.FunctionNameDoesNotFoldToEnclosingConstantRegardlessOfCaseInNestedScope`,
  `PascalProcedureDeclarationTests.ProcedureNameDoesNotRemoveEnclosingConstant`,
  `PascalProcedureDeclarationTests.FunctionEntersSymbolTableAndLowersToCallableDeclaration`,
  `PascalProcedureRomTests.Compile_FunctionProgram_EmitsBodyReachedByJsrEndingInRts`,
  and `PascalProcedureRomTests.Compile_MixedCaseVariableProgram_StoresToOneSlot`.
- **Parameterized callables lower end-to-end (value parameters).** A
  declaration with a formal parameter list becomes a `MethodDeclaration`
  whose children are one `FunctionParameter` per formal parameter (payload =
  name pool offset, child = type) followed by the body Block; the HLIR
  `FunctionDeclaration` carries the parameters as `Identifier` children
  before the body, and a call evaluates every argument first, assigns the
  values into the callee's parameter slots, then emits the `Call` (which
  carries only the callee). Expression-position calls capture the
  function-name result slot into a `__call_result_N` slot after the call.
  Each parameter's storage slot is mangled with its declaring callable's
  name (`__param$f$x`), and each ordinary local's likewise
  (`__local$f$x`), so neither shares storage with a same-named global
  or another callable's parameter or local — a caller's local stays
  live across a call whose callee declares the same name. Body
  references and the declaration's initializing store resolve through
  the transformer's identifier scopes (innermost declaration wins;
  globals, constants, nested callables, and the result enter as
  identity entries, so a global read inside a callable still names
  the global). Callable bindings resolve through separate scopes of
  their own, because one name can declare both in a single scope: a
  function `Q` declaring a nested procedure `Q` binds `Q := 9` to its
  result slot and `Q;` to the nested callable, whose identity is
  distinct from the enclosing function and from the result slot
  (`PascalProcedureDeclarationTests.ParseToHlir_NestedProcedureSharingEnclosingFunctionName_CallTargetsNestedCallable`).
  Parameters and the result live in static slots, so a recursive call
  would overwrite its caller's values: the semantic analyzer rejects
  recursion with a loud diagnostic instead. A `var` (by-reference) or
  procedural parameter likewise fails loudly in the visitor rather than
  silently lowering as a value parameter. Regression-tested in
  `PascalProcedureDeclarationTests.ParseToHlir_ParameterShadowingGlobal_GetsItsOwnSlot`,
  `PascalProcedureDeclarationTests.ParseToHlir_LocalsShadowingGlobalAndCalleeLocal_GetOwnSlots`,
  and the MAME scenarios for variable scope, function calls in
  expressions, and Bug #008 (recursion).
- **`for` loops lower with a signed head test and an equality exit.**
  The final value is materialized once (`__for_end_N`); the head test
  biases both the bound and the control variable by 32768 so the
  unsigned carry branch decides signed order (negative bounds run),
  and an equality test after the body exits on reaching the final
  value before the step can wrap past it (`downto 0` finishes).
  `not` at the root of a condition is logical negation: the branch
  polarity flips per `not` in a root `not` chain instead of
  complementing a value bitwise, so `not not a` branches on `a`
  itself. Inside a compound condition (`if a or not b`) the `not`
  takes the value-expression path and complements bitwise; only the
  root chain flips polarity.
  A comparison condition — bare or under a root `not` chain —
  branches on the comparison's own truth for every relation:
  `>`/`<=` compare swapped operands so the one carry branch decides
  them, branching over an unconditional branch where carry fires on
  the opposite truth value from the one needed. Relational
  comparisons bias both operands by 32768 before the carry test, in
  condition position and in value position alike, so the unsigned
  carry decides signed `Integer` order (a negative operand does not
  read as a large unsigned value); equality compares raw.
- **Known remaining gaps (not lowered yet):** by-reference (`var`) and
  procedural parameters (loud diagnostic, above), and recursion (loud
  diagnostic, above).

### Semantic Error Structure

- `SemanticError` is a plain data class in `GameVM.Compiler.Core.Interfaces` with properties: `Message`, `ErrorCode`, `Line`, `Column`.
- Constructed by `PascalSemanticAnalyzer` during its single-pass validation; no early abort on first error.
- `SemanticErrors` (structured list) and `LastParseErrors` (string messages) are both populated on violation; structured errors propagate through `CompilationResult` (ticket 02).

### Compile Use Case

- `CompileUseCase` lives in `GameVM.Compiler.Application` and coordinates the full pipeline: frontend → mid-level optimizer → low-level optimizer → IR slab transformer → code generator.
- Constructor signature: `(ILanguageFrontend, IMidLevelOptimizer, ILowLevelOptimizer, IIRSlabTransformer, ICodeGenerator, ICapabilityProvider, ICapabilityValidatorService)` — seven dependencies, no defaults.
- Returns `CompilationResult` with binary output or diagnostic errors from any stage.

### Compile Host Entry Point

- `GameVM.Compile.Program.Main` uses Microsoft.Extensions.Hosting for DI container setup, wiring `ICompilerService` through the registered concrete types (`PascalFrontend`, `DefaultMidLevelOptimizer`, `DefaultLowLevelOptimizer`, `MidToLowLevelTransformer`, `Atari2600CodeGenerator`).
- CLI uses `System.CommandLine`: `--input` (source file path) and `--output` (ROM output path) options.

### Backup File Cleanup

- Removed orphan `.orig` and `.bak` files (`ISemanticAnalyzer.cs.orig`, `DefaultMidLevelOptimizer.cs.orig`, `Atari2600CodeGenerator.cs.bak`) — these were staging artifacts, not part of the source tree.

## 3. Current Platform Reality

- **Backend:** Atari 2600 (`Atari2600CodeGenerator`) — emits 4KB ROM images (`$F000`-`$FFFF`). Uses zero-page pointer promotion and strict cycle budgeting.
- **Conditional branch polarity:** `if x <> 0 then y := 1` lowers to MLIR `Compare(x,0); BranchOnEqual; Branch(blockId)` (skip when x==0) and `if x = 0 then y := 1` to `Compare(x,0); Branch(blockId)` (skip when x!=0), where `blockId` is the Block ID of the block the end label opens; the MLIR→LLIR lowering resolves it to the label's pool offset and renders `BranchOnEqual` as the LLIR `Transition` marker ahead of the LLIR `Branch`, so codegen selects BEQ where the MLIR branch condition is equality and BNE where no branch-condition kind precedes the branch. Relational conditions carry `BranchOnGreaterOrEqual`, rendered as the LLIR `Bcs` marker (BCS).
- **Atari 2600 codegen mechanics:** `GenerateFromSlab` emits 6502 opcodes — `LLIR_LOAD` → `LDA #imm` (`0xA9`) for a single-operand immediate; `LDA` zero-page (`0xA5`) when two operands form an address `< $100`, else absolute (`0xAD`). `LLIR_STORE` → `STA` zero-page (`0x85`) when addr `< $100`, else absolute (`0x8D`). `LLIR_SUB` → `SEC; SBC #imm` (`0x38 0xE9`). `LLIR_CMP` → `CMP #imm` (`0xC9`). A loaded cartridge has total machine control, so the emitted program never returns: codegen emits a 13-byte reset prologue at `$F000` (`SEI; CLD; LDX #$FF; TXS;` then a loop zeroing all 256 zero-page bytes, which also parks the TIA in a safe state), every LLIR `Return` on the main path is patched to `JMP` the halt loop (never `RTS` — there is no caller and the stack was just initialized), while a `Return` lowered inside a function body carries the `CalleeReturn` flag (set at HLIR→MLIR lowering, where function nesting is known) and emits a real `RTS` (`0x60`, 1 byte) so a `JSR` caller resumes; nested callable declarations are branched over at the same lowering (an unconditional `Branch` to an `L_after_fn_N` label placed after the body) so sequential execution — above all the program entry path, which reaches declarations before the program's own statements — can never fall through into a callee body and hit its `RTS` with an empty stack; `EmitSize` sizes flagged returns as 1 and entry returns as 3 so label addresses stay exact; a conditional branch whose target lies outside the 6502 relative range (-128..+127) is relaxed at layout time to the inverse branch over an absolute `JMP` to the target (5 bytes), so a long skipped arm compiles instead of failing `BranchOutOfRange`, while in-range branches keep the 2-byte encoding; and a **self-loop** (`JMP *` → `0x4C <self>`) is appended so the CPU holds the final state instead of falling into zeroed ROM. Reset/IRQ vectors (`$FFFC`-`$FFFF`) point to `$F000`. Variables resolve via the shared `StringPool`: known TIA registers map to hardware per the full 45-register Stella Programmer's Guide write map (`VSYNC`→`$00` … `CXCLR`→`$2C`; e.g. `COLUBK`→`$09`, `COLUPF`→`$08`, `COLUP0`→`$06`, `RESP0`→`$10`, `GRP0`→`$1B`, `HMOVE`→`$2A`), user variables allocate zero-page from `$80` upward.

### Aspirational / Not Yet Implemented

- **Testing:** 490 tests, `dotnet test` must pass. SonarQube quality gate is enforced on CI.
