# GameVM

GameVM is a cross-compiler that compiles modern languages to machine code for retro game consoles. This glossary is the project's shared vocabulary: use these terms, with these meanings, in code, tests, issues, and discussion.

## Language

### Compilation pipeline

**Frontend**:
The part of the compiler that reads one source language and expresses its meaning as **HLIR**. Each language has its own frontend; nothing downstream knows which language a program was written in.
_Avoid_: Parser (parsing is one step a frontend performs, not the whole of it)

**Backend**:
The part of the compiler that turns **LLIR** into machine code for one target console.
_Avoid_: Code generator (acceptable for the final step, but backend is the component)

**HLIR**:
The high-level intermediate representation: a tree that carries the source program's meaning, independent of any target console.
_Avoid_: AST (the AST is a frontend-internal parse tree; HLIR is what crosses the frontend boundary)

**MLIR**:
The mid-level intermediate representation: a control-flow graph of **basic blocks** that carries language-agnostic program semantics and is where optimization happens. It represents only source-level meaning, nothing target-specific.
_Avoid_: Bytecode

**LLIR**:
The low-level intermediate representation: a virtual instruction set, close to real console hardware but belonging to no single console, that a **backend** lowers to machine code.
_Avoid_: Bytecode, assembly

**Basic block**:
A straight-line sequence of **MLIR** instructions with one entry and one exit, ending in a terminator that says where control goes next.
_Avoid_: Block (alone, it is ambiguous)

**Lowering**:
Translating a representation into the next one down the pipeline, from **HLIR** to **MLIR** to **LLIR** to machine code, preserving meaning at each step.

**Silent miscompile**:
A compilation that succeeds but produces a program that behaves differently from the source, with no diagnostic. The project's highest-severity defect class: a construct must compile correctly or fail loudly.

**Checked conversion**:
An explicit **HLIR**/**MLIR**/**LLIR** conversion carrying a value and its destination interval: the value passes whole when it lies in the interval and the program fails loudly when it does not.
_Avoid_: Range check (the mechanism, not the conversion), truncation (the silent defect it prevents)

**Capability profile**:
The set of hardware abilities a target console offers, against which a game is compiled. A game written for a profile recompiles for any console meeting that profile, with identical function on same or stronger hardware; targeting a weaker profile requires redesign, not recompilation.
_Avoid_: Capability tier (older name for the same idea)

**Capability level**:
One named rung of hardware capability that a game targets. A capability profile is described by its base level; the level is the rung, the profile is the set of abilities at that rung.

### Shared structures

**InstList**:
The instruction container that holds an **MLIR** or **LLIR** program.

**StringPool**:
The shared store of interned identifiers.

**String handle**:
A reference to an identifier in the **StringPool**.

**Slot**:
A storage location for a value within a function.

**Named type**:
A type declared under a name in a program — an alias, an enumerated type, or a subrange — which variables then refer to by that name. A named type means whatever it resolves to through its alias chain.
_Avoid_: Type alias (an alias is one kind of named type, not the whole of it)

**Symbol table**:
The record of every declared name in a program — what it is, its type, and where it is visible.

**Declaration context**:
The container a declaration belongs to, such as a function, a block, or the module. It records structural ownership, not language-specific visibility rules.
_Avoid_: Scope (scope is the visibility rule; a declaration context is the container)

### Work

**Slice**:
One behavior — or, for a nonfunctional slice, one rule or document outcome — specified before implementation and delivered as a single pull request; a behavior slice is implemented end-to-end through the whole pipeline.
_Avoid_: Ticket, task (a slice is defined by the behavior it delivers, not the tracking item)

**Spec**:
What states a **slice**'s intended outcome before it is implemented: failing tests for a behavior slice, acceptance criteria and how the result will be observed for a nonfunctional slice. Prose describing behavior is not a spec.
_Avoid_: Specification document
