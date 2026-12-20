# GameVM Agent Instructions — src/

This file provides guidance for AI assistants and coding agents working on the GameVM
compiler source under `src/`. It supplements the [root AGENTS.md](../AGENTS.md).

## Architecture & Core Concepts

### Intermediate Representations (IRs)
1. **HLIR (High-Level IR)**: Language-agnostic AST preserving high-level semantics
2. **MLIR (Mid-Level IR)**: Focuses on optimizations and resource management (graph-based structure)
3. **LLIR (Low-Level IR)**: Accumulator-based VM ISA, close to machine code

### Key Components
- **Frontends**: Language-specific parsers (Pascal, C)
- **Compiler Core**: IR transformations and optimizations
- **Backends**: Platform-specific code generation
- **Module System**: Dependency management across the codebase
- **Type System**: Type safety across language boundaries

### Dispatch Techniques
The LLIR can be executed via multiple strategies:
- **Token Threaded Code (TTC)**: Compact bytecode (1-byte tokens)
- **Indirect Threaded Code (ITC)**: Jump table dispatch
- **Direct Threaded Code (DTC)**: Direct implementation pointers
- **Subroutine Threaded Code (STC)**: Native CALL/RET patterns
- **Native Code**: Direct machine code generation

### Superinstructions
- Developer-marked methods using `[Super]` attribute become superinstructions
- Compiler analyzes candidate methods against structural requirements (size, complexity, parameters)
- Can combine with inline LLIR assembly for hand-optimized versions

## Project Structure

```
GameVM/
├── src/                              # Source code
│   ├── GameVM.Compiler.Core/        # Core compiler infrastructure
│   ├── GameVM.Compiler.Pascal/      # Pascal frontend
│   ├── GameVM.Compiler.Application/ # CLI application
│   ├── GameVM.Compiler.Interaction/ # Language interaction layer
│   ├── GameVM.Compiler.Backend.Atari2600/
│   ├── GameVM.Compiler.Optimizers.MidLevel/
│   ├── GameVM.Compiler.Optimizers.LowLevel/
│   └── GameVM.DevTools/             # Development utilities
├── test/                             # Test suites
│   ├── GameVM.Compiler.*.Tests/     # Unit tests (NUnit)
│   └── GameVM.Compiler.Specs/       # BDD/Scenario tests (Reqnroll)
├── docs/                             # Documentation
│   ├── compiler/                    # Compiler design docs
│   │   ├── HLIR.md, MLIR.md, LLIR.md
│   │   ├── InlineAssembly.md
│   │   └── [others]
│   ├── platforms/specs/             # Hardware specifications
│   ├── architecture/                # High-level design
│   └── api/                         # API documentation
└── GameVM.sln                        # Visual Studio solution
```

## Development Guidelines

### Technology Stack
- **.NET 10 SDK** required (project uses modern C#)
- **JDK 21+** required only for ANTLR (parser generation during build)
- **NUnit** for unit tests
- **Reqnroll** for BDD scenario tests
- **ANTLR** for language parsing (Java-based, run at build time)

### Build & Testing
```bash
# Restore dependencies
dotnet restore

# Build solution (via nudge — see below; never bare `dotnet build`)
DOTNET_ROOT=$HOME/dotnet PATH=$HOME/.dotnet/tools:$HOME/dotnet:$PATH \
  nudge --sln GameVM.sln --baseline .nudge/baseline.txt

# Run all tests
dotnet run --project test/GameVM.TestRunner
```

**Build via nudge, never bare `dotnet build`.** The shim replaces raw analyzer
diagnostics with coaching guides (Why / Do this / AVOID) so metric-gaming
fixes get caught at the moment of violation:
```bash
DOTNET_ROOT=$HOME/dotnet PATH=$HOME/.dotnet/tools:$HOME/dotnet:$PATH \
  nudge --sln GameVM.sln --baseline .nudge/baseline.txt
```
(`DOTNET_ROOT` is required for the nudge apphost to find the runtime in this
environment.)

**Never suppress a diagnostic to appease the compiler.** No `#pragma warning
disable`, no `[SuppressMessage]`, no `.editorconfig` severity overrides — with
two exceptions: ANTLR-generated code under `src/*/ANTLR/`, and a tightly
scoped `#pragma warning disable S1135` / `#pragma warning restore S1135` pair
wrapped around a single TODO comment that names the slice that owns removing
it, permitted only until that slice lands (the MLIR-transition TODOs, for
example, until that transition completes). An unscoped or unnamed S1135
suppression is not permitted. If the build fails, fix the code; the nudge
report names the exact dodges to avoid.

### Code Organization
- **Core compiler logic**: `GameVM.Compiler.Core` namespace
- **Language frontends**: `GameVM.Compiler.Pascal`, `GameVM.Compiler.C` (planned)
- **IR implementations**: Separate files for HLIR, MLIR, LLIR
- **Backend implementations**: Per-platform backend projects
- **Optimization passes**: Separate projects for mid-level and low-level optimizers

### IR-Specific Considerations

#### When Working on HLIR
- Focus on language semantics and high-level constructs
- Preserve source location information for debugging
- Ensure type information is complete and accurate
- Consider interaction with the module system

#### When Working on MLIR
- Leverage graph structure for control flow analysis
- Implement resource analysis (memory usage, stack tracking)
- Focus on architecture-independent optimizations
- Coordinate with optimization passes

#### When Working on LLIR
- Remember it's the virtual machine ISA specification
- Instruction definitions live in the LLIR code (`GameVM.Compiler.Core/IR/`); there is no separate ISA document
- Consider register allocation constraints
- Account for width types (INT8, INT16, INT32, INT64, PTR, FLOAT32, FLOAT64, BOOL)
- LLIR instructions: LOAD, STORE, MOV, ADD, SUB, MUL, DIV, MOD, AND, OR, XOR, NOT, SHL, SHR, ROL, ROR, CMP, TEST, JUMP/conditional jumps, CALL, RET, CAST, MEMCPY, MEMSET, MEMCMP, etc.

### Platform Specifications

Key target platforms and their constraints:
- **Atari 2600**: 2KB RAM, 6502 @ 1.19 MHz (8-bit)
- **NES**: 2KB RAM, 6502 @ 1.79 MHz (8-bit)
- **SNES**: 128KB RAM, 65816 @ 3.58 MHz (16-bit)
- **Genesis/Mega Drive**: 64KB RAM, 68000 @ 7.67 MHz (16-bit)
- **Nintendo 64**: 4-8MB RAM, R4300i @ 93.75 MHz (32-bit, with JIT support)
- **PlayStation 1**: 2MB RAM, R3000 @ 33.8688 MHz (32-bit, with basic JIT)
- **Sega Saturn**: 2MB RAM, dual SH-2 @ 28.6 MHz (32-bit, dual-CPU aware)

Documentation for platforms is in `/docs/platforms/specs/`.

## Common Tasks

### Adding a New Instruction to LLIR
1. Add a `LlirInstructionKind` value (`GameVM.Compiler.Core/IR/Enums/LlirInstructionKind.cs`) — the slab-based LLIR the backends dispatch on; `LowLevelIR.cs` is the obsolete legacy hierarchy and defines nothing for that pipeline
2. Emit it from the lowering transformer and handle it in optimizer passes
3. Implement in target backends (Atari2600, etc.)
4. Add corresponding test cases

### Implementing a Backend Optimization
1. Create file in appropriate optimizer project (MidLevel/LowLevel)
2. Implement the optimization pass
3. Add unit tests in corresponding `.Tests` project
4. Consider performance impact and benchmarks

## Code Standards

### Naming Conventions
- **Classes**: PascalCase (e.g., `HighLevelIR`, `AtariBackend`)
- **Methods**: PascalCase (e.g., `CompileModule`, `OptimizeInstructions`)
- **Variables**: camelCase (e.g., `instructionList`, `optimizationPass`)
- **Constants**: UPPER_SNAKE_CASE (e.g., `MAX_REGISTER_COUNT`)
- **Namespaces**: PascalCase following project hierarchy

### Code Quality
- Follow C# style guidelines
- Use XML documentation comments for public APIs
- Maintain clear separation of concerns
- Avoid deep nesting
- Write testable code with dependency injection
- **All warnings are treated as errors** - including SonarQube warnings and Roslyn analyzer warnings. Do not ignore or suppress warnings; fix the root cause instead. (The ANTLR and scoped-S1135 exceptions above are the only ones.)

## Contributing
See [CONTRIBUTING.md](CONTRIBUTING.md) for detailed contribution guidelines including:
- Fork and clone workflow
- Branch naming conventions
- Commit message standards
- Pull request process
- Code review expectations

