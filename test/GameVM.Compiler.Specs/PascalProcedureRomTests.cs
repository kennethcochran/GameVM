using NUnit.Framework;
using GameVM.Compiler.Application;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Core.IR.Transformers;
using GameVM.Compiler.Pascal;
using GameVM.Compiler.Optimizers.MidLevel;
using GameVM.Compiler.Optimizers.LowLevel;
using GameVM.Compiler.Backend.Atari2600;
using GameVM.Compiler.Capabilities;

namespace GameVM.Compiler.Specs;

/// <summary>
/// End-to-end acceptance tests for zero-argument Pascal procedure
/// declarations: Pascal source through HLIR -> MLIR -> LLIR to Atari 2600
/// ROM bytes. The declared body must be emitted once, reached only via a
/// JSR to its own label (never the $F000 reset fallback for unresolved
/// labels), and terminated by an RTS.
/// </summary>
[TestFixture]
public class PascalProcedureRomTests
{
    private const string ProcedureProgram =
        "program Probe;\n" +
        "var x: Integer;\n" +
        "procedure Bump;\n" +
        "begin\n" +
        "  x := 42;\n" +
        "end;\n" +
        "begin\n" +
        "  x := 0;\n" +
        "  Bump;\n" +
        "end.";

    private const string FunctionProgram =
        "program Probe;\n" +
        "var x: Integer;\n" +
        "function Seven: Integer;\n" +
        "begin\n" +
        "  x := 42;\n" +
        "  Seven := 42;\n" +
        "end;\n" +
        "begin\n" +
        "  x := 0;\n" +
        "  Seven;\n" +
        "end.";

    private static CompilationResult Compile(string source)
    {
        var codeGen = new Atari2600CodeGenerator();
        var useCase = new CompileUseCase(
            new PascalFrontend(), new DefaultMidLevelOptimizer(), new DefaultLowLevelOptimizer(),
            new MidToLowLevelTransformer(), codeGen, codeGen, new CapabilityValidatorService());
        return useCase.Execute(source, ".pas", new CompilationOptions
        {
            Target = Architecture.Atari2600,
            DispatchStrategy = DispatchStrategy.DirectThreadedCode,
            GenerateDebugInfo = false,
            Optimize = false
        });
    }

    private static bool ContainsSequence(byte[] rom, params byte[] sequence)
    {
        for (int i = 0; i + sequence.Length <= rom.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < sequence.Length; j++)
            {
                if (rom[i + j] != sequence[j]) { match = false; break; }
            }
            if (match) return true;
        }
        return false;
    }

    /// <summary>Finds the target of a JSR (0x20) whose absolute target lands
    /// exactly on the given byte sequence inside the ROM image, or -1 when no
    /// such JSR exists.</summary>
    private static int FindJsrTarget(byte[] rom, params byte[] sequence)
    {
        for (int i = 0; i + 2 < rom.Length; i++)
        {
            if (rom[i] != 0x20) continue;
            int target = (rom[i + 1] | (rom[i + 2] << 8)) - 0xF000;
            if (target < 0 || target + sequence.Length > rom.Length) continue;
            bool match = true;
            for (int j = 0; j < sequence.Length; j++)
            {
                if (rom[target + j] != sequence[j]) { match = false; break; }
            }
            if (match) return target;
        }
        return -1;
    }

    /// <summary>Whether a JSR in the ROM targets the given byte sequence.</summary>
    private static bool HasJsrToSequence(byte[] rom, params byte[] sequence) =>
        FindJsrTarget(rom, sequence) >= 0;

    /// <summary>Finds the offset of a JSR (0x20) whose absolute target is
    /// the given ROM offset, or -1 when no such JSR exists.</summary>
    private static int FindJsrTo(byte[] rom, int targetOffset)
    {
        for (int i = 0; i + 2 < rom.Length; i++)
        {
            if (rom[i] != 0x20) continue;
            int target = (rom[i + 1] | (rom[i + 2] << 8)) - 0xF000;
            if (target == targetOffset) return i;
        }
        return -1;
    }

    private const string IfTrueAndIfFalseProgram =
        "program Test;\n" +
        "var x: Integer;\n" +
        "begin\n" +
        "  x := 0;\n" +
        "  if true then x := 1;\n" +
        "  if false then x := 2;\n" +
        "end.";

    private const string ProductProgram =
        "program Test;\n" +
        "var x: Integer;\n" +
        "var y: Integer;\n" +
        "begin\n" +
        "  x := 6;\n" +
        "  y := 7;\n" +
        "  x := x * y;\n" +
        "end.";

    private const string ConsecutiveProductsProgram =
        "program Test;\n" +
        "var x: Integer;\n" +
        "var y: Integer;\n" +
        "var z: Integer;\n" +
        "var a: Integer;\n" +
        "var b: Integer;\n" +
        "begin\n" +
        "  x := 6;\n" +
        "  y := 7;\n" +
        "  z := 8;\n" +
        "  a := x * y;\n" +
        "  b := x * z;\n" +
        "end.";

    /// <summary>Scans for multiply machinery at or after
    /// <paramref name="from"/>: a JSR to an in-ROM target (0x20), a
    /// backward relative branch (a branch opcode with offset &gt;= 0x80),
    /// or an ASL (0x0A/0x06/0x16/0x0E/0x1E). The 6502 has no multiply
    /// instruction, so any real 8-bit multiply is a subroutine call, a
    /// loop, or shift-and-add steps. The reset prologue's own BNE clear
    /// loop sits before <paramref name="from"/> and is never counted.</summary>
    private static bool HasMultiplyMachinery(byte[] rom, int from)
    {
        for (int i = from; i < rom.Length; i++)
        {
            byte op = rom[i];
            if (op == 0x20 && i + 2 < rom.Length)
            {
                int target = rom[i + 1] | (rom[i + 2] << 8);
                if (target > 0xF000 && target < 0xF000 + rom.Length) return true;
                continue;
            }
            if (op == 0x0A || op == 0x06 || op == 0x16 || op == 0x0E || op == 0x1E) return true;
            if ((op == 0x10 || op == 0x30 || op == 0x50 || op == 0x70 ||
                 op == 0x90 || op == 0xB0 || op == 0xD0 || op == 0xF0) &&
                i + 1 < rom.Length && rom[i + 1] >= 0x80)
                return true;
        }
        return false;
    }

    /// <summary>Finds the first occurrence of a byte sequence at or after
    /// <paramref name="from"/>, or -1.</summary>
    private static int IndexOfSequence(byte[] rom, int from, params byte[] sequence)
    {
        for (int i = from; i + sequence.Length <= rom.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < sequence.Length; j++)
            {
                if (rom[i + j] != sequence[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }

    [Test]
    public void ProgramUsingIfTrueAndIfFalse()
    {
        // End to end: the true arm runs and the false arm is skipped.
        // The false arm's code is still emitted in the ROM — only its
        // execution is skipped — so both assertions are on control flow.
        // The true arm must be reached by falling through from the
        // preceding store, and the false arm must be jumped over.
        var result = Compile(IfTrueAndIfFalseProgram);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        // True arm: load immediate 1 and store it to zero-page $80. It must
        // sit immediately after the `x := 0` store (load immediate 0, store
        // to $80) — no branch between them, so execution falls through into
        // it. Today the visitor drops the `true` literal to a Nop and the
        // AST-to-HLIR transformer drops the whole if statement (it has no
        // lowering for a Nop condition), so the arm's code is never emitted.
        int trueArm = IndexOfSequence(rom, 0, 0xA9, 0x01, 0x85, 0x80);
        Assert.That(trueArm, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the true arm (LDA #1; STA $80)");
        Assert.That(trueArm - 4, Is.GreaterThanOrEqualTo(0));
        Assert.That(rom.AsSpan(trueArm - 4, 4).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, 0x00, 0x85, 0x80 }),
            "the true arm must directly follow the x := 0 store (fall-through, no branch)");

        // False arm is emitted but must be jumped over: load immediate 2
        // and store it to $80, immediately preceded by a JMP to the byte
        // just past the store.
        int falseArm = IndexOfSequence(rom, trueArm + 4, 0xA9, 0x02, 0x85, 0x80);
        Assert.That(falseArm, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the false arm (LDA #2; STA $80)");
        Assert.That(falseArm - 3, Is.GreaterThanOrEqualTo(0));
        Assert.That(rom[falseArm - 3], Is.EqualTo(0x4C),
            "a JMP must sit immediately before the false arm so it never executes");
        int jmpTarget = rom[falseArm - 2] | (rom[falseArm - 1] << 8);
        Assert.That(jmpTarget - 0xF000, Is.EqualTo(falseArm + 4),
            "the JMP over the false arm must land just past its STA $80");
    }

    [Test]
    public void ProgramComputingAProduct()
    {
        // End to end: 6 * 7 must be computed as a product, not a sum. Both
        // operands are variables: only literal-vs-literal multiplication
        // folds correctly today, in the constant folder. The 6502 has no
        // multiply instruction, so a real multiply lowers to a routine —
        // a subroutine call, a loop, or unrolled shift-and-add — never to
        // the single ADC the buggy lowering emits.
        var result = Compile(ProductProgram);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)

        // Setup stays intact: x := 6 and y := 7 store their literals.
        // The product x * y cannot provably fit in one byte, so x takes
        // two slots ($80/$81) and y allocates after it at $82; x := 6
        // writes both of x's bytes.
        int xStore = IndexOfSequence(rom, bodyStart, 0xA9, 0x06, 0x85, 0x80, 0xA9, 0x00, 0x85, 0x81);
        Assert.That(xStore, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain x := 6 (LDA #6; STA $80; LDA #0; STA $81)");
        int yStore = IndexOfSequence(rom, xStore + 8, 0xA9, 0x07, 0x85, 0x82);
        Assert.That(yStore, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain y := 7 (LDA #7; STA $82)");

        // The miscompilation must be gone: the product statement must not
        // lower to LDA $80; CLC; ADC $82; STA $80 (x + y, stored to x).
        // No correct multiply emits that exact sequence — a shift-and-add
        // or repeated-addition multiply adds the multiplicand to a
        // partial-product temp, never x + y back into x with nothing
        // between.
        Assert.That(IndexOfSequence(rom, bodyStart, 0xA5, 0x80, 0x18, 0x65, 0x82, 0x85, 0x80),
            Is.EqualTo(-1),
            "x := x * y must not lower to LDA $80; CLC; ADC $82; STA $80 — that computes x + y");

        // A real multiply routine must be present past the prologue.
        // The buggy lowering emits no JSR, no branch, and no ASL here.
        Assert.That(HasMultiplyMachinery(rom, bodyStart), Is.True,
            "the ROM must contain multiply machinery (a JSR, a backward branch, or ASL) for x * y");
    }

    [Test]
    public void ProgramComputingConsecutiveProducts()
    {
        // End to end: a := x * y; b := x * z must each load x before its
        // multiply. The low-level optimizer used to drop the first Load(x)
        // as overwritten by the second, so the first product multiplied the
        // stale accumulator value instead of x.
        var result = Compile(ConsecutiveProductsProgram);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)

        // The var declarations allocate from $80 in order (x = $80, y =
        // $81, z = $82); neither product provably fits in one byte, so
        // a and b each take two slots (a = $83/$84, b = $85/$86), and
        // the four multiply scratch bytes follow at $87-$8A. Each wide
        // multiply starts by copying its left operand to the
        // multiplicand scratch (loading x, storing it to $87, and
        // storing immediate 0 to $88 for x's absent high byte), then
        // its right operand.
        int first = IndexOfSequence(rom, bodyStart, 0xA5, 0x80, 0x85, 0x87, 0xA9, 0x00, 0x85, 0x88, 0xA5, 0x81);
        Assert.That(first, Is.GreaterThanOrEqualTo(0),
            "the first product must load x (LDA $80) before multiplying by y");
        int second = IndexOfSequence(rom, first + 10, 0xA5, 0x80, 0x85, 0x87, 0xA9, 0x00, 0x85, 0x88, 0xA5, 0x82);
        Assert.That(second, Is.GreaterThanOrEqualTo(0),
            "the second product must load x (LDA $80) before multiplying by z");
    }

    [Test]
    public void Compile_ProcedureProgram_EmitsBodyReachedByJsrEndingInRts()
    {
        var result = Compile(ProcedureProgram);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        // Body: LDA #42 (A9 2A); STA zero-page $80 (85 80); RTS (60).
        Assert.That(HasJsrToSequence(rom, 0xA9, 0x2A, 0x85, 0x80, 0x60), Is.True,
            "the ROM must contain the procedure body (LDA #42; STA $80; RTS) and a JSR targeting it");
        // The unresolved-label fallback JSR $F000 must not appear.
        Assert.That(ContainsSequence(rom, 0x20, 0x00, 0xF0), Is.False,
            "a call to a declared procedure must never fall back to JSR $F000 (reset entry)");
    }

    [Test]
    public void Compile_FunctionProgram_EmitsBodyReachedByJsrEndingInRts()
    {
        // Body emission for a declared function is this slice's own
        // territory (function-declarations-are-lowered): lowering the
        // declaration is what puts the body into the ROM. The
        // expression-function-calls spec deliberately pins nothing that
        // depends on body bytes, and parameterized functions stay with
        // the parameters slice — this program's function takes no
        // parameters, so nothing but the declaration stands between the
        // source and the emitted body.
        var result = Compile(FunctionProgram);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        // The body's first statement is x := 42 (LDA #42; STA $80): a JSR
        // from the main body must land exactly on it, i.e. the body is
        // emitted once as a callable slab, not inlined or dropped.
        int bodyStart = FindJsrTarget(rom, 0xA9, 0x2A, 0x85, 0x80);
        Assert.That(bodyStart, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the function body (LDA #42; STA $80; ...) and a JSR targeting it");
        // Two 4-byte stores (x := 42, then Seven := 42 into the
        // result slot $81) and the body terminates in RTS — all
        // checked at the JSR target itself, so a first-match search
        // elsewhere in the ROM cannot check a different body, and a body
        // that never stores the function result cannot pass.
        Assert.That(rom.AsSpan(bodyStart, 9).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, 0x2A, 0x85, 0x80, 0xA9, 0x2A, 0x85, 0x81, 0x60 }),
            "the function body at the JSR target must be the two stores (x := 42; Seven := 42 into slot $81) terminated by RTS");
        // The unresolved-label fallback JSR $F000 must not appear.
        Assert.That(ContainsSequence(rom, 0x20, 0x00, 0xF0), Is.False,
            "a call to a declared function must never fall back to JSR $F000 (reset entry)");
    }

    [Test]
    public void FunctionReturningAValueAssignedToAVariable()
    {
        // `x := Seven(0)` must store 42 — the value Seven assigned to its
        // function name — not 7, the value of the callee's last statement
        // (`y := 7`). Seven takes a parameter because that is the call
        // shape the frontend accepts (parameter passing and arity
        // checking landed with PR #83; a dummy argument on a
        // zero-parameter function is rejected, and a bare zero-argument
        // call is still rejected as an undefined variable). The result
        // sits in the function-name slot ($82: x = $80, y = $81,
        // Seven = $82); capturing it means loading that slot either in
        // the callee just before its RTS or in the caller after the JSR,
        // before the store to x (directly or through a temp). This pin
        // accepts either side — what it forbids is the silent miscompile
        // where neither load exists and the stale accumulator is stored.
        var result = Compile(
            "program Probe;\n" +
            "var x: Integer;\n" +
            "var y: Integer;\n" +
            "function Seven(n: Integer): Integer;\n" +
            "begin\n" +
            "  Seven := 42;\n" +
            "  y := 7;\n" +
            "end;\n" +
            "begin\n" +
            "  x := Seven(0);\n" +
            "end.");

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        // Body: Seven := 42 (LDA #42; STA $82), then y := 7
        // (LDA #7; STA $81). A JSR from the main body must land on it.
        int bodyStart = FindJsrTarget(rom, 0xA9, 0x2A, 0x85, 0x82, 0xA9, 0x07, 0x85, 0x81);
        Assert.That(bodyStart, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the function body (LDA #42; STA $82; LDA #7; STA $81; ...) and a JSR targeting it");
        Assert.That(ContainsSequence(rom, 0x20, 0x00, 0xF0), Is.False,
            "a call to a declared function must never fall back to JSR $F000 (reset entry)");

        int jsrAt = FindJsrTo(rom, bodyStart);
        Assert.That(jsrAt, Is.GreaterThanOrEqualTo(0),
            "the call site must JSR to the function body");

        // Callee-side capture: LDA $82; RTS right after the y := 7 store,
        // so the accumulator holds 42 again when control returns.
        bool calleeReloads = rom.AsSpan(bodyStart + 8, 3).ToArray()
            .SequenceEqual(new byte[] { 0xA5, 0x82, 0x60 });
        // Caller-side capture: LDA $82 after the JSR and before the store
        // to x (STA $80), directly or through a temp, so x is stored from
        // the function-name slot, not the accumulator.
        int loadAt = IndexOfSequence(rom, jsrAt + 3, 0xA5, 0x82);
        int storeAt = IndexOfSequence(rom, jsrAt + 3, 0x85, 0x80);
        bool callerLoads = loadAt >= 0 && storeAt > loadAt;

        Assert.That(calleeReloads || callerLoads, Is.True,
            "the return value must be captured from the function-name slot $82 (LDA $82 before the callee's RTS, or LDA $82 after the caller's JSR and before STA $80) — storing the accumulator straight after the JSR stores 7, the callee's last assignment, not the 42 it returned");
    }

    [Test]
    public void FunctionResultAssignedLastStillReachesTheVariable()
    {
        // Guard: when assigning the function name is the callee's last
        // statement, x already receives 42 today (the accumulator still
        // holds it at the RTS). Capturing the return value from the
        // function-name slot must not break this case: either the store
        // to x still follows the JSR directly, the caller loads the slot
        // ($81: x = $80, Seven = $81) before storing, or the callee
        // reloads the slot before its RTS.
        var result = Compile(
            "program Probe;\n" +
            "var x: Integer;\n" +
            "function Seven(n: Integer): Integer;\n" +
            "begin\n" +
            "  Seven := 42;\n" +
            "end;\n" +
            "begin\n" +
            "  x := Seven(0);\n" +
            "end.");

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        int bodyStart = FindJsrTarget(rom, 0xA9, 0x2A, 0x85, 0x81);
        Assert.That(bodyStart, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the function body (LDA #42; STA $81; ...) and a JSR targeting it");
        Assert.That(ContainsSequence(rom, 0x20, 0x00, 0xF0), Is.False,
            "a call to a declared function must never fall back to JSR $F000 (reset entry)");

        int jsrAt = FindJsrTo(rom, bodyStart);
        Assert.That(jsrAt, Is.GreaterThanOrEqualTo(0),
            "the call site must JSR to the function body");

        bool storesAccumulator = rom.AsSpan(jsrAt + 3, 2).ToArray()
            .SequenceEqual(new byte[] { 0x85, 0x80 });
        int loadAt = IndexOfSequence(rom, jsrAt + 3, 0xA5, 0x81);
        int storeAt = IndexOfSequence(rom, jsrAt + 3, 0x85, 0x80);
        bool callerLoads = loadAt >= 0 && storeAt > loadAt;
        bool calleeReloads = rom.AsSpan(bodyStart + 4, 3).ToArray()
            .SequenceEqual(new byte[] { 0xA5, 0x81, 0x60 });

        Assert.That(storesAccumulator || callerLoads || calleeReloads, Is.True,
            "x must receive Seven's result: STA $80 after the JSR, LDA $81 after the JSR and before STA $80, or LDA $81 before the callee's RTS");
    }

    [Test]
    public void Compile_MixedCaseVariableProgram_StoresToOneSlot()
    {
        // A store through a differently-cased reference must land in the
        // same zero-page slot as the declaration: the backend allocates
        // addresses per variable name, case-insensitively, so `count` and
        // `COUNT` share $80. (CodeRabbit review on PR #78 alleged the two
        // spellings would use different slots and the read would miss the
        // assignment; the emitted bytes show they do not.)
        var result = Compile(
            "program Probe;\n" +
            "var count: Integer;\n" +
            "var x: Integer;\n" +
            "begin\n" +
            "  count := 42;\n" +
            "  COUNT := 7;\n" +
            "  x := count;\n" +
            "end.");

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        int bodyStart = IndexOfSequence(rom, 0, 0xA9, 0x2A, 0x85, 0x80);
        Assert.That(bodyStart, Is.GreaterThanOrEqualTo(0));
        Assert.That(rom.AsSpan(bodyStart, 12).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, 0x2A, 0x85, 0x80, 0xA9, 0x07, 0x85, 0x80, 0xA5, 0x80, 0x85, 0x81 }),
            "count := 42 and COUNT := 7 must both store to $80, and x := count must load $80");
    }

    [Test]
    public void Compile_ProcedureProgram_MlirBranchesOverBodyAndFlagsCalleeReturn()
    {
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(ProcedureProgram);
        Assert.That(parsed.Hlir.Count, Is.GreaterThan(0), "frontend must produce HLIR");

        var mlir = new HlirTreeToMlirTransformer(frontend.StringPool!)
            .Transform(parsed.Hlir);

        // "bump" is the canonical lowercase spelling the visitor interns
        // procedure identifiers under (Pascal is case-insensitive).
        uint bumpOffset = frontend.StringPool!.Intern("bump");
        int labelIdx = -1;
        int callIdx = -1;
        int returnIdx = -1;
        for (int i = 0; i < mlir.Count; i++)
        {
            var kind = (MlirInstructionKind)mlir.GetKind(i);
            var ops = mlir.GetOperands(i);
            if (kind == MlirInstructionKind.Label && ops.Length > 0 && ops[0] == bumpOffset)
                labelIdx = i;
            if (kind == MlirInstructionKind.Call && ops.Length > 0 && ops[0] == bumpOffset)
                callIdx = i;
            if (kind == MlirInstructionKind.Return &&
                ((InstructionFlag)mlir.GetFlags(i)).HasFlag(InstructionFlag.CalleeReturn))
                returnIdx = i;
        }

        Assert.That(labelIdx, Is.GreaterThanOrEqualTo(0), "MLIR must carry a label for Bump");
        Assert.That(callIdx, Is.GreaterThan(labelIdx),
            "the call site sits in the main body, after the branched-over declaration");
        Assert.That(returnIdx, Is.GreaterThan(labelIdx),
            "the procedure body must end in a CalleeReturn-flagged MLIR Return");
        // The instruction immediately before the Bump label must be the
        // unconditional branch over the body (entry path never falls in).
        Assert.That((MlirInstructionKind)mlir.GetKind(labelIdx - 1),
            Is.EqualTo(MlirInstructionKind.Branch),
            "sequential entry flow must branch over the procedure body");
    }

    [Test]
    public void CaseSelectingAmongThreeBranches()
    {
        // `case x of 1: x := 10; 2: x := 20; 3: x := 30; else x := 40 end`
        // with x = 2 must dispatch on the selector: each label is tested in
        // source order with CMP against the label constant, skipping its arm
        // with BNE when the selector differs (the '=' relation's skip branch,
        // the same machinery `if x = n` uses), and each arm jumps to the
        // shared end — the halt loop just past the else arm. The else arm
        // sits in the fall-through position after the last test. Today the
        // visitor drops the whole case to a Nop, so the ROM contains no
        // comparison against any label and no arm at all.
        var result = Compile(CaseOfProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        // Selector assignment: x := 2 (LDA #2; STA $80).
        int selectorAt = IndexOfSequence(rom, 0, 0xA9, 0x02, 0x85, 0x80);
        Assert.That(selectorAt, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the selector assignment (LDA #2; STA $80)");

        // Test 1 compares the selector against label 1 and skips arm 1
        // when they differ; the arm immediately follows its test.
        int test1At = IndexOfSequence(rom, selectorAt + 4, 0xA5, 0x80, 0xC9, 0x01, 0xD0, 0x07);
        Assert.That(test1At, Is.GreaterThanOrEqualTo(0),
            "the ROM must test the selector against label 1 (LDA $80; CMP #1; BNE +7)");
        int arm1At = IndexOfSequence(rom, test1At + 6, 0xA9, 0x0A, 0x85, 0x80);
        Assert.That(arm1At, Is.EqualTo(test1At + 6),
            "arm 1 (LDA #10; STA $80) must immediately follow its test");
        Assert.That(rom[arm1At + 4], Is.EqualTo(0x4C),
            "arm 1 must end in a JMP to the shared end label");

        // Test 2 follows arm 1's JMP; its BNE lands on test 3.
        int test2At = IndexOfSequence(rom, arm1At + 4, 0xA5, 0x80, 0xC9, 0x02, 0xD0, 0x07);
        Assert.That(test2At, Is.EqualTo(arm1At + 7),
            "test 2 must follow arm 1's JMP");
        int arm2At = IndexOfSequence(rom, test2At + 6, 0xA9, 0x14, 0x85, 0x80);
        Assert.That(arm2At, Is.EqualTo(test2At + 6),
            "arm 2 (LDA #20; STA $80) must immediately follow its test");
        Assert.That(rom[arm2At + 4], Is.EqualTo(0x4C),
            "arm 2 must end in a JMP to the shared end label");

        // Test 3 follows arm 2's JMP; its BNE lands on the else arm.
        int test3At = IndexOfSequence(rom, arm2At + 4, 0xA5, 0x80, 0xC9, 0x03, 0xD0, 0x07);
        Assert.That(test3At, Is.EqualTo(arm2At + 7),
            "test 3 must follow arm 2's JMP");
        int arm3At = IndexOfSequence(rom, test3At + 6, 0xA9, 0x1E, 0x85, 0x80);
        Assert.That(arm3At, Is.EqualTo(test3At + 6),
            "arm 3 (LDA #30; STA $80) must immediately follow its test");
        Assert.That(rom[arm3At + 4], Is.EqualTo(0x4C),
            "arm 3 must end in a JMP to the shared end label");

        // Else arm sits in the fall-through position after the last test.
        int elseAt = IndexOfSequence(rom, arm3At + 4, 0xA9, 0x28, 0x85, 0x80);
        Assert.That(elseAt, Is.EqualTo(arm3At + 7),
            "the else arm (LDA #40; STA $80) must sit in the fall-through position after the last test");

        // Halt loop right after the else arm; every arm's JMP lands on it.
        int haltAt = elseAt + 4;
        Assert.That(rom[haltAt], Is.EqualTo(0x4C),
            "a JMP must follow the else arm (halt loop)");
        int haltTarget = rom[haltAt + 1] | (rom[haltAt + 2] << 8);
        Assert.That(haltTarget - 0xF000, Is.EqualTo(haltAt),
            "the JMP after the else arm must target itself (halt loop)");
        foreach (int armAt in new[] { arm1At, arm2At, arm3At })
        {
            int jmpTarget = rom[armAt + 5] | (rom[armAt + 6] << 8);
            Assert.That(jmpTarget - 0xF000, Is.EqualTo(haltAt),
                "each arm's JMP must land on the halt loop (the shared end)");
        }
    }

    [Test]
    public void CaseSelectingByNamedConstantLabel()
    {
        // `case x of k: ...` with `const k = 2` and x = 2 must dispatch
        // to the k arm: the ROM must test the selector against the
        // constant's VALUE (CMP #2), exactly as a literal `2:` label
        // does. The named-constant fold emitted the raw value 2 as the
        // label's pool offset, so the backend resolved unrelated pool
        // bytes, classified them as a zero-page name, and compared the
        // selector against uninitialized memory instead.
        var result = Compile(CaseOfNamedConstantProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        // Selector assignment: x := 2 (LDA #2; STA $80).
        int selectorAt = IndexOfSequence(rom, 0, 0xA9, 0x02, 0x85, 0x80);
        Assert.That(selectorAt, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the selector assignment (LDA #2; STA $80)");

        // The label test compares the selector against the constant's
        // value and skips the arm when they differ; the arm follows.
        int testAt = IndexOfSequence(rom, selectorAt + 4, 0xA5, 0x80, 0xC9, 0x02, 0xD0, 0x07);
        Assert.That(testAt, Is.GreaterThanOrEqualTo(0),
            "the ROM must test the selector against the named constant's value (LDA $80; CMP #2; BNE +7)");
        int armAt = IndexOfSequence(rom, testAt + 6, 0xA9, 0x14, 0x85, 0x80);
        Assert.That(armAt, Is.EqualTo(testAt + 6),
            "the k arm (LDA #20; STA $80) must immediately follow its test");
        Assert.That(rom[armAt + 4], Is.EqualTo(0x4C),
            "the k arm must end in a JMP to the shared end label");
    }

    private const string CaseOfNamedConstantProgram =
        "program Probe;\n" +
        "const k = 2;\n" +
        "var x: Integer;\n" +
        "begin\n" +
        "  x := 2;\n" +
        "  case x of\n" +
        "    k: x := 20;\n" +
        "  else\n" +
        "    x := 40\n" +
        "  end;\n" +
        "end.";

    [Test]
    public void ProgramBranchingOnLessThan()
    {
        // `x < 5` must skip its then-arm with BCS (0xB0, carry set after
        // CMP): after CMP, carry is set exactly when x >= 5, i.e. when
        // the `<` condition is false — so BCS skips the then-arm exactly
        // when the condition fails. Today it emits BNE (0xD0),
        // the '=' branch, so `if x < 5` behaves as `if x = 5`. This slice
        // covers '<' only; '>' is a separate slice.
        var lessThan = Compile(LessThanProgram);
        Assert.That(lessThan.Success, Is.True, lessThan.ErrorMessage);
        Assert.That(lessThan.Code, Is.Not.Null);
        Assert.That(lessThan.Code!.Length, Is.EqualTo(4096));
        // Signed order: both operands are biased by 32768 into temp
        // pairs first (adding $8000 flips the sign bit so the unsigned
        // carry decides signed order), then the wide compare decides
        // high byte first and guards the then-arm assignment.
        Assert.That(ContainsSequence(lessThan.Code,
            0xA5, 0x80, 0x18, 0x69, 0x00, 0x85, 0x81, 0xA9, 0x00, 0x69, 0x80, 0x85, 0x82,
            0xA9, 0x05, 0x18, 0x69, 0x00, 0x85, 0x83, 0xA9, 0x00, 0x69, 0x80, 0x85, 0x84,
            0xA5, 0x82, 0xC5, 0x84, 0xD0, 0x06, 0xA5, 0x81, 0xC5, 0x83, 0xB0, 0x06, 0xB0, 0x04,
            0xA9, 0x01, 0x85, 0x80), Is.True,
            "`if x < 5` must guard its then-arm with BCS, not the '=' branch");
    }

    [Test]
    public void ProgramBranchingOnEquality_StillSkipsWithNotEqual()
    {
        // Guard: `if x = 5` keeps its established lowering, a BNE skip over
        // the then-arm; adding ordering comparisons must not disturb it.
        var result = Compile(EqualityProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));
        // LDA $80; CMP #5; BNE +4; LDA #1; STA $80.
        Assert.That(ContainsSequence(result.Code,
            0xA5, 0x80, 0xC9, 0x05, 0xD0, 0x04, 0xA9, 0x01, 0x85, 0x80), Is.True,
            "`if x = 5` must still guard its then-arm with BNE");
    }

    [Test]
    public void ProgramAssigningFalseComparisonStoresZero()
    {
        // `flag := 2 > 3` must store 0: the comparison is false, so the
        // materialization must take its false arm. The compare is emitted
        // with swapped, 32768-biased operands (signed order), so after CMP the
        // carry is set (3 >= 2) and the BCS is taken to the false arm,
        // which loads 0 and stores it to flag. The old lowering stored
        // the left operand's value instead (the Cmp left the accumulator
        // holding it and the Assign(tmp, 1) was a no-op declaration).
        var result = Compile(FalseGreaterThanProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA5, 0x84, 0xC5, 0x82, 0xD0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare biased 3 against biased 2, high byte first (LDA $84; CMP $82; BNE) for `flag := 2 > 3`");
        AssertRelationalMaterialization(rom, mat, 0x01, 0x00);
    }

    [Test]
    public void ProgramAssigningTrueComparisonStoresOne()
    {
        // `flag := 3 > 2` must store 1: the comparison is true, so the
        // materialization must fall through to its true arm. The compare
        // is emitted with swapped, 32768-biased operands (signed order), so after
        // CMP the carry is clear (2 < 3) and the BCS is not taken: the
        // true arm loads 1, the JMP skips the false arm, and the shared
        // store writes 1 to flag. Same byte shape as the false case — the
        // Cmp operands are what select the arm.
        var result = Compile(TrueGreaterThanProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA5, 0x84, 0xC5, 0x82, 0xD0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare biased 2 against biased 3, high byte first (LDA $84; CMP $82; BNE) for `flag := 3 > 2`");
        AssertRelationalMaterialization(rom, mat, 0x01, 0x00);
    }

    [Test]
    public void ProgramAssigningVariableComparisonStoresOne()
    {
        // `flag := x > y` with x = 5, y = 3 must store 1: the non-literal
        // case takes the same materialization path as literals. The compare
        // is emitted with swapped, 32768-biased operands (signed order), so after CMP the
        // carry is clear (3 < 5) and the BCS is not taken: the true arm
        // loads 1 and the shared store writes it to flag.
        var result = Compile(VariableGreaterThanProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA5, 0x86, 0xC5, 0x84, 0xD0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare biased y against biased x, high byte first (LDA $86; CMP $84; BNE) for `flag := x > y`");
        AssertRelationalMaterialization(rom, mat, 0x01, 0x00);
    }

    [Test]
    public void ProgramAssigningVariableComparisonStoresZero()
    {
        // `flag := x < y` with x = 5, y = 3 must store 0: the non-literal
        // false case. `<` keeps straight, 32768-biased operands (signed order), so after
        // CMP the carry is set (5 >= 3) and the BCS is taken to the false
        // arm, which loads 0 and stores it to flag.
        var result = Compile(VariableLessThanProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA5, 0x84, 0xC5, 0x86, 0xD0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare biased x against biased y, high byte first (LDA $84; CMP $86; BNE) for `flag := x < y`");
        AssertRelationalMaterialization(rom, mat, 0x01, 0x00);
    }

    [Test]
    public void ProgramAssigningFalseEqualityStoresZero()
    {
        // `flag := 2 = 3` must store 0: the branch-on-true family. After
        // CMP the zero flag is clear (2 <> 3), so the BEQ is not taken:
        // the fall-through arm loads 0, the JMP skips the true arm, and
        // the shared store writes 0 to flag.
        var result = Compile(FalseEqualityProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA9, 0x02, 0xC9, 0x03, 0xF0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare 2 against 3 (LDA #2; CMP #3; BEQ) for `flag := 2 = 3`");
        AssertComparisonMaterialization(rom, mat, 0xF0, 0x00, 0x01);
    }

    [Test]
    public void ProgramAssigningTrueEqualityStoresOne()
    {
        // `flag := 3 = 3` must store 1: after CMP the zero flag is set,
        // so the BEQ is taken to the true arm, which loads 1 and stores
        // it to flag.
        var result = Compile(TrueEqualityProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA9, 0x03, 0xC9, 0x03, 0xF0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare 3 against 3 (LDA #3; CMP #3; BEQ) for `flag := 3 = 3`");
        AssertComparisonMaterialization(rom, mat, 0xF0, 0x00, 0x01);
    }

    [Test]
    public void ProgramAssigningTrueNotEqualStoresOne()
    {
        // `flag := 2 <> 3` must store 1: the no-marker branch family.
        // After CMP the zero flag is clear (2 <> 3), so the BNE is taken
        // to the true arm, which loads 1 and stores it to flag.
        var result = Compile(TrueNotEqualProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA9, 0x02, 0xC9, 0x03, 0xD0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare 2 against 3 (LDA #2; CMP #3; BNE) for `flag := 2 <> 3`");
        AssertComparisonMaterialization(rom, mat, 0xD0, 0x00, 0x01);
    }

    [Test]
    public void ProgramAssigningTrueLessOrEqualStoresOne()
    {
        // `flag := 2 <= 3` must store 1: `<=` compares swapped operands
        // (32768-biased, signed order), so after CMP the carry is set (3 >= 2)
        // and the BCS is taken to the true arm, which loads 1.
        var result = Compile(TrueLessOrEqualProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA5, 0x84, 0xC5, 0x82, 0xD0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare biased 3 against biased 2, high byte first (LDA $84; CMP $82; BNE) for `flag := 2 <= 3`");
        AssertRelationalMaterialization(rom, mat, 0x00, 0x01);
    }

    [Test]
    public void ProgramAssigningFalseGreaterOrEqualStoresZero()
    {
        // `flag := 2 >= 3` must store 0: `>=` keeps straight operands
        // (32768-biased, signed order), so after CMP the carry is clear (2 < 3)
        // and the BCS is not taken: the fall-through arm loads 0, the
        // JMP skips the true arm, and the shared store writes 0.
        var result = Compile(FalseGreaterOrEqualProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)
        int mat = IndexOfSequence(rom, bodyStart, 0xA5, 0x82, 0xC5, 0x84, 0xD0);
        Assert.That(mat, Is.GreaterThanOrEqualTo(0),
            "the ROM must compare biased 2 against biased 3, high byte first (LDA $82; CMP $84; BNE) for `flag := 2 >= 3`");
        AssertRelationalMaterialization(rom, mat, 0x00, 0x01);
    }

    /// <summary>Verifies one relational comparison materialization at
    /// <paramref name="at"/>: the operands were biased by 32768 (signed
    /// order) into two-slot temps, so the compare is the wide form —
    /// high bytes first (LDA high; CMP high; BNE +6 to the deciding
    /// BCS), then low bytes (LDA low; CMP low; BCS +7 to the target
    /// arm), then BCS +5 to the same target arm when the high bytes
    /// differed — followed by the fall-through arm (LDA
    /// #<paramref name="fallthroughValue"/>), the JMP over the target
    /// arm (LDA #<paramref name="targetValue"/>), and the shared store
    /// to flag at $80. Which arm runs is decided by the biased compare
    /// the caller already matched: after CMP, carry is set exactly when
    /// the loaded biased operand is greater than or equal to the
    /// compared one, which is signed greater-than-or-equal on the
    /// originals.</summary>
    private static void AssertRelationalMaterialization(
        byte[] rom, int at, byte fallthroughValue, byte targetValue)
    {
        // High-byte compare, BNE +6 over the low-byte compare to the
        // deciding BCS.
        Assert.That(rom[at + 4], Is.EqualTo(0xD0),
            "the wide compare must branch on differing high bytes (BNE)");
        Assert.That(rom[at + 5], Is.EqualTo(0x06),
            "the BNE must skip exactly the low-byte compare + BCS (6 bytes)");
        // Low-byte compare and its BCS +7 to the target arm.
        Assert.That(rom[at + 6], Is.EqualTo(0xA5),
            "the low-byte compare must load the low byte (LDA zp)");
        Assert.That(rom[at + 8], Is.EqualTo(0xC5),
            "the low-byte compare must compare against the other low byte (CMP zp)");
        Assert.That(rom[at + 10], Is.EqualTo(0xB0),
            "the low-byte decision must be BCS");
        Assert.That(rom[at + 11], Is.EqualTo(0x07),
            "the low-byte BCS must skip the deciding BCS, fall-through load, and JMP (7 bytes)");
        // Deciding BCS +5, reached when the high bytes differed.
        Assert.That(rom[at + 12], Is.EqualTo(0xB0),
            "the high-byte decision must be BCS");
        Assert.That(rom[at + 13], Is.EqualTo(0x05),
            "the deciding BCS must skip exactly the fall-through load + JMP (5 bytes)");
        // Fall-through arm, JMP, target arm, shared store — same tail
        // shape as AssertComparisonMaterialization, shifted by the wide
        // compare.
        Assert.That(rom.AsSpan(at + 14, 2).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, fallthroughValue }),
            "the fall-through arm must load its literal");
        int jmpAt = at + 16;
        Assert.That(rom[jmpAt], Is.EqualTo(0x4C),
            "a JMP must skip the target arm");
        int jmpTarget = rom[jmpAt + 1] | (rom[jmpAt + 2] << 8);
        int targetArmAt = jmpAt + 3;
        Assert.That(jmpTarget - 0xF000, Is.EqualTo(targetArmAt + 2),
            "the JMP must land just past the target arm, on the shared store");
        Assert.That(rom.AsSpan(targetArmAt, 4).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, targetValue, 0x85, 0x80 }),
            "the target arm must load its literal and store it to flag");
    }

    /// <summary>Verifies one comparison materialization at
    /// <paramref name="at"/>: Cmp, then the conditional branch
    /// (<paramref name="branchOpcode"/>) +5 over the fall-through arm
    /// (LDA #<paramref name="fallthroughValue"/>), the JMP over the
    /// target arm (LDA #<paramref name="targetValue"/>), and the shared
    /// store to flag at $80. The branch displacement is 5 in every case
    /// — it skips exactly the 2-byte fall-through load and the 3-byte
    /// JMP — and the JMP must land just past the target arm, on the
    /// shared store, so the fall-through value is stored only when the
    /// branch is not taken and the target value only when it is. Which
    /// arm runs is decided by the Cmp bytes the caller already matched:
    /// after CMP, carry is set exactly when the loaded operand is
    /// greater than or equal to the compared one, and zero exactly when
    /// they are equal.</summary>
    private static void AssertComparisonMaterialization(
        byte[] rom, int at, byte branchOpcode, byte fallthroughValue, byte targetValue)
    {
        // Conditional branch +5 sits immediately after the 4-byte Cmp.
        Assert.That(rom[at + 4], Is.EqualTo(branchOpcode),
            "the materialization branch must be the op's conditional branch");
        Assert.That(rom[at + 5], Is.EqualTo(0x05),
            "the branch must skip exactly the fall-through load + JMP (5 bytes)");
        // Fall-through arm: LDA #fallthroughValue, immediately after the branch.
        Assert.That(rom.AsSpan(at + 6, 2).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, fallthroughValue }),
            "the fall-through arm must load its literal");
        // JMP over the target arm, landing on the shared store just past it.
        int jmpAt = at + 8;
        Assert.That(rom[jmpAt], Is.EqualTo(0x4C),
            "a JMP must skip the target arm");
        int jmpTarget = rom[jmpAt + 1] | (rom[jmpAt + 2] << 8);
        int targetArmAt = jmpAt + 3;
        Assert.That(jmpTarget - 0xF000, Is.EqualTo(targetArmAt + 2),
            "the JMP must land just past the target arm, on the shared store");
        // Target arm: LDA #targetValue; STA $80 (flag).
        Assert.That(rom.AsSpan(targetArmAt, 4).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, targetValue, 0x85, 0x80 }),
            "the target arm must load its literal and store it to flag");
    }

    private const string FalseGreaterThanProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "begin\n" +
        "  flag := 2 > 3;\n" +
        "end.";

    private const string TrueGreaterThanProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "begin\n" +
        "  flag := 3 > 2;\n" +
        "end.";

    private const string VariableGreaterThanProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "var x, y: Integer;\n" +
        "begin\n" +
        "  x := 5;\n" +
        "  y := 3;\n" +
        "  flag := x > y;\n" +
        "end.";

    private const string VariableLessThanProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "var x, y: Integer;\n" +
        "begin\n" +
        "  x := 5;\n" +
        "  y := 3;\n" +
        "  flag := x < y;\n" +
        "end.";

    private const string FalseEqualityProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "begin\n" +
        "  flag := 2 = 3;\n" +
        "end.";

    private const string TrueEqualityProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "begin\n" +
        "  flag := 3 = 3;\n" +
        "end.";

    private const string TrueNotEqualProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "begin\n" +
        "  flag := 2 <> 3;\n" +
        "end.";

    private const string TrueLessOrEqualProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "begin\n" +
        "  flag := 2 <= 3;\n" +
        "end.";

    private const string FalseGreaterOrEqualProgram =
        "program Probe;\n" +
        "var flag: Boolean;\n" +
        "begin\n" +
        "  flag := 2 >= 3;\n" +
        "end.";

    private const string CaseOfProgram =
        "program Probe;\n" +
        "var x: Integer;\n" +
        "begin\n" +
        "  x := 2;\n" +
        "  case x of\n" +
        "    1: x := 10;\n" +
        "    2: x := 20;\n" +
        "    3: x := 30;\n" +
        "  else\n" +
        "    x := 40\n" +
        "  end;\n" +
        "end.";


    [Test]
    public void ProgramStoringAndReadingBackAValueGreaterThan255()
    {
        // End to end: 300 must survive a store and a read-back whole. Today
        // every layer truncates to 8 bits, so x := 300 stores 44 (300 & 0xFF)
        // and y := x copies only that one byte.
        var result = Compile(ValueGreaterThan255Program);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        // x := 300: LDA #$2C; STA $80 (low byte 44); LDA #$01; STA $81 (high byte 1).
        Assert.That(ContainsSequence(rom, 0xA9, 0x2C, 0x85, 0x80, 0xA9, 0x01, 0x85, 0x81), Is.True,
            "storing 300 must write both bytes: low 44 to $80, high 1 to $81");
        // y := x: LDA $80; STA $82; LDA $81; STA $83 — both bytes copied, low first.
        Assert.That(ContainsSequence(rom, 0xA5, 0x80, 0x85, 0x82, 0xA5, 0x81, 0x85, 0x83), Is.True,
            "reading 300 back into y must copy both bytes");
    }

    [Test]
    public void ProgramAddingTwoValuesAbove255CarriesIntoHighByte()
    {
        // 300 + 500 = 800. The low bytes (44 + 244 = 288) carry, so the high
        // add must run with the carry set — no CLC between the low ADC and
        // the high ADC. Today the addition is a single 8-bit add (and the
        // values are already truncated to 44 and 244), so the carry is lost.
        var result = Compile(AddAbove255Program);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        // LDA $80; CLC; ADC $82; STA $84; LDA $81; ADC $83; STA $85.
        Assert.That(ContainsSequence(result.Code,
            0xA5, 0x80, 0x18, 0x65, 0x82, 0x85, 0x84, 0xA5, 0x81, 0x65, 0x83, 0x85, 0x85), Is.True,
            "16-bit addition must carry from the low byte into the high byte: CLC only before the low ADC");
    }

    [Test]
    public void ProgramMultiplyingAValueAbove255KeepsBothProductBytes()
    {
        // a := 300; b := 2; x := a * b is 600 ($0258). An 8-bit
        // multiply of the low bytes (44 * 2) yields 88 and drops a's
        // high byte. The wide routine copies both operand bytes to
        // scratch ($85-$88), zeroes the RAM result scratch
        // ($89/$8A), and runs 16 shift-and-add iterations (LDX #16)
        // before storing the product into x ($83/$84).
        const string program =
            "program Probe;\n" +
            "var a, b, x: Integer;\n" +
            "begin\n" +
            "  a := 300;\n" +
            "  b := 2;\n" +
            "  x := a * b;\n" +
            "end.";
        var result = Compile(program);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        // The routine prologue: copy a low/high and b low (with an
        // immediate-0 high byte) to scratch, zero both result-scratch
        // bytes, and load the 16-iteration counter.
        Assert.That(ContainsSequence(result.Code,
            0xA5, 0x80, 0x85, 0x85, 0xA5, 0x81, 0x85, 0x86,
            0xA5, 0x82, 0x85, 0x87, 0xA9, 0x00, 0x85, 0x88,
            0xA9, 0x00, 0x85, 0x89, 0x85, 0x8A, 0xA2, 0x10), Is.True,
            "300 * 2 must run the 16-bit multiply into both of x's slots, not an 8-bit multiply of the low bytes");
    }

    [Test]
    public void ProgramSubtractingTwoValuesAbove255BorrowsFromHighByte()
    {
        // 300 - 500 = -200. The low bytes (44 - 244) borrow, so the high
        // subtract must run with the borrow outstanding — no SEC between
        // the low SBC and the high SBC.
        var result = Compile(SubtractAbove255Program);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        // LDA $80; SEC; SBC $82; STA $84; LDA $81; SBC $83; STA $85.
        Assert.That(ContainsSequence(result.Code,
            0xA5, 0x80, 0x38, 0xE5, 0x82, 0x85, 0x84, 0xA5, 0x81, 0xE5, 0x83, 0x85, 0x85), Is.True,
            "16-bit subtraction must borrow from the low byte into the high byte: SEC only before the low SBC");
    }

    [Test]
    public void ProgramNegatingANarrowVariableYields65531()
    {
        // Unary minus is a 16-bit operation: -5 is 65531, not 251. The
        // literal fold already does this (x := -5 stores 65531), but
        // negating a narrow variable took the 8-bit Sub path: y := 5
        // records width 1, the zero literal is width 1, so the Sub
        // result temp and x stayed width 1 and only the low byte was
        // produced (x = 251). The negation must take the 16-bit path
        // regardless of the operand's width, matching the constant fold.
        var result = Compile(UnaryMinusNarrowVariableProgram);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        // y := 5 stores to $82; x := -y is a 16-bit Sub(0, y) storing
        // into x at $80/$81 (the declarations allocate x first, two
        // slots once the negation is known 16-bit). The low pair
        // subtracts y's low byte from 0 with the borrow set and stores
        // 0xFB; the high pair subtracts immediate 0 with the borrow
        // outstanding and stores 0xFF — x = 65531.
        Assert.That(ContainsSequence(result.Code,
            0xA9, 0x00, 0x38, 0xE5, 0x82, 0x85, 0x80, 0xA9, 0x00, 0xE9, 0x00, 0x85, 0x81), Is.True,
            "negating a narrow variable must produce the full 16-bit two's complement (65531), not just the low byte (251)");
    }

    [Test]
    public void RepeatUntilLoopRunningUntilConditionMet()
    {
        // `repeat x := x + 1 until x = 3` must run its body (x reaches 3 by
        // repeated increments) and stop when the condition holds. At the ROM
        // level: the body increment is emitted, the `x = 3` test follows the
        // body (the body runs before the first test), and a BNE branches back
        // to the body start while x is not yet 3. Today the visitor drops the
        // whole repeat to a Nop, so the ROM contains no increment at all.
        // The increment is the wide two-pair form (fix round 15): x + 1 can
        // carry out of the low byte, so x takes two slots and the `x = 3`
        // test compares both bytes, each BNE branching back to the body.
        var result = Compile(RepeatUntilProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        // Body: the two-pair x := x + 1 — load, add 1 and store for the low
        // byte, then load, add 0 and store for the high byte, which the low
        // pair's carry feeds.
        int bodyAt = IndexOfSequence(rom, 0, 0xA5, 0x80, 0x18, 0x69, 0x01, 0x85, 0x80, 0xA5, 0x81, 0x69, 0x00, 0x85, 0x81);
        Assert.That(bodyAt, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the repeat body (the two-pair x := x + 1)");

        // Entry path: the `x := 0` stores sit immediately before the body,
        // so execution falls through from initialization into the body. A
        // pre-tested lowering would emit a branch to the condition between
        // them instead, and locating the condition bytes after the body
        // would not catch it. x is two slots, so the initialization is two
        // stores, one per byte.
        Assert.That(bodyAt, Is.GreaterThanOrEqualTo(8));
        Assert.That(rom.AsSpan(bodyAt - 8, 8).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, 0x00, 0x85, 0x80, 0xA9, 0x00, 0x85, 0x81 }),
            "the x := 0 stores must directly precede the body (fall-through entry, no branch to a pre-test)");

        // Exit condition, tested after the body: the low byte is compared
        // against 3 and the high byte against 0, each with a BNE back to
        // the body — the loop repeats while either byte differs.
        int condAt = IndexOfSequence(rom, bodyAt + 12, 0xA5, 0x80, 0xC9, 0x03, 0xD0);
        Assert.That(condAt, Is.GreaterThanOrEqualTo(0),
            "the ROM must test `x = 3` after the body — the body runs before the first test");
        int bneOffset = (sbyte)rom[condAt + 5];
        int bneTarget = condAt + 6 + bneOffset;
        Assert.That(bneTarget, Is.EqualTo(bodyAt),
            "the low-byte BNE back-edge must land on the body start, so the loop repeats while x <> 3");

        Assert.That(rom.AsSpan(condAt + 6, 5).ToArray(),
            Is.EqualTo(new byte[] { 0xA5, 0x81, 0xC9, 0x00, 0xD0 }),
            "the high byte must be tested too — the equality must not be decided on the low byte alone");
        int highBneOffset = (sbyte)rom[condAt + 11];
        int highBneTarget = condAt + 12 + highBneOffset;
        Assert.That(highBneTarget, Is.EqualTo(bodyAt),
            "the high-byte BNE back-edge must land on the body start as well");

        // Falling through past the BNEs (x = 3) must reach the halt loop, not
        // run off into padding: a JMP to itself sits right after the branches.
        Assert.That(rom[condAt + 12], Is.EqualTo(0x4C),
            "a JMP must follow the back-edge branches so the program halts once the condition holds");
        int jmpTarget = rom[condAt + 13] | (rom[condAt + 14] << 8);
        Assert.That(jmpTarget - 0xF000, Is.EqualTo(condAt + 12),
            "the JMP after the loop must target itself (halt loop)");
    }

    [Test]
    public void RepeatUntilLoopWithInitiallyTrueConditionRunsBodyBeforeFirstTest()
    {
        // The condition `x = 5` already holds on entry (x starts at 5), so
        // a pre-tested (while-style) lowering would skip the body entirely.
        // A repeat loop is post-tested: the body is still entered first —
        // execution falls through from the `x := 5` stores into the body,
        // and the test sits after the body with its back-edges landing on
        // the body start. The body and test are the wide forms (fix round
        // 15): x takes two slots, so the increment is two byte pairs and
        // the `x = 5` test compares both bytes.
        var result = Compile(RepeatUntilInitiallyTrueProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        int bodyAt = IndexOfSequence(rom, 0, 0xA5, 0x80, 0x18, 0x69, 0x01, 0x85, 0x80, 0xA5, 0x81, 0x69, 0x00, 0x85, 0x81);
        Assert.That(bodyAt, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain the repeat body (the two-pair x := x + 1)");

        Assert.That(bodyAt, Is.GreaterThanOrEqualTo(8));
        Assert.That(rom.AsSpan(bodyAt - 8, 8).ToArray(),
            Is.EqualTo(new byte[] { 0xA9, 0x05, 0x85, 0x80, 0xA9, 0x00, 0x85, 0x81 }),
            "the x := 5 stores must directly precede the body (fall-through entry — the body runs before the first test even when the condition is already true)");

        int condAt = IndexOfSequence(rom, bodyAt + 12, 0xA5, 0x80, 0xC9, 0x05, 0xD0);
        Assert.That(condAt, Is.GreaterThanOrEqualTo(0),
            "the ROM must test `x = 5` after the body");
        int bneOffset = (sbyte)rom[condAt + 5];
        int bneTarget = condAt + 6 + bneOffset;
        Assert.That(bneTarget, Is.EqualTo(bodyAt),
            "the low-byte BNE back-edge must land on the body start, so the loop repeats while x <> 5");

        Assert.That(rom.AsSpan(condAt + 6, 5).ToArray(),
            Is.EqualTo(new byte[] { 0xA5, 0x81, 0xC9, 0x00, 0xD0 }),
            "the high byte must be tested too — the equality must not be decided on the low byte alone");
        int highBneOffset = (sbyte)rom[condAt + 11];
        int highBneTarget = condAt + 12 + highBneOffset;
        Assert.That(highBneTarget, Is.EqualTo(bodyAt),
            "the high-byte BNE back-edge must land on the body start as well");
    }

    [Test]
    public void WhileLoopStillRunsBodyAndExits()
    {
        // Guard: `while` already works and this slice must not disturb it.
        // The condition is tested before the body, the body increments x,
        // and a JMP returns to the test. Since fix round 15 the increment
        // is the wide two-pair form (x + 1 can carry out of the low byte),
        // so x takes two slots: the initialization stores both bytes, and
        // the `x < 3` test compares the high byte (against 0) first, then
        // the low byte against 3, each BCS leaving the loop. Since fix
        // round 17 the declaration's raw-zero clear writes both bytes
        // too (it previously wrote only the low byte), which moves the
        // loop test four bytes later and the JMP target with it. The
        // loop structure — test before body, JMP back to the test — is
        // what this guard pins, and it is unchanged.
        var result = Compile(WhileLoopProgram);
        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));
        // The test biases both operands by 32768 for signed order (x
        // into $82/$83, 3 into $84/$85) and wide-compares the biased
        // temps high byte first; the JMP back-edge lands on the bias,
        // so each iteration re-tests the current x.
        Assert.That(ContainsSequence(result.Code,
            0xA9, 0x00, 0x85, 0x80, 0xA9, 0x00, 0x85, 0x81,
            0xA5, 0x80, 0x18, 0x69, 0x00, 0x85, 0x82, 0xA5, 0x81, 0x69, 0x80, 0x85, 0x83,
            0xA9, 0x03, 0x18, 0x69, 0x00, 0x85, 0x84, 0xA9, 0x00, 0x69, 0x80, 0x85, 0x85,
            0xA5, 0x83, 0xC5, 0x85, 0xD0, 0x06,
            0xA5, 0x82, 0xC5, 0x84, 0xB0, 0x12,
            0xB0, 0x10,
            0xA5, 0x80, 0x18, 0x69, 0x01, 0x85, 0x80,
            0xA5, 0x81, 0x69, 0x00, 0x85, 0x81,
            0x4C, 0x1D, 0xF0), Is.True,
            "`while x < 3` must keep its established lowering (test before body, JMP back to the test)");
    }
    [Test]
    public void ProgramUsingAndOrAndNot()
    {
        // End to end: `and`/`or` must compute bitwise values with the
        // 6502's AND/ORA, and `not` must complement with EOR #$FF.
        // Today `and`/`or` fall through to the comparison path (the ROM
        // holds CMP $82; STA $80 — the value 1, whatever the bits are),
        // literal `and`/`or` fold to 0, and both `not` statements vanish
        // entirely — the middle end rejects the single-child node, so the
        // enclosing statement is silently dropped. This slice covers
        // bitwise `and`/`or`/`not` on values only; comparisons are separate
        // slices, and there is no short-circuit evaluation (Pascal's
        // `and`/`or` here are bitwise, evaluated eagerly).
        //
        // Implementer note: the new LLIR kinds must also join the
        // low-level optimizer's accumulator-consumer list
        // (DefaultLowLevelOptimizer.IsOverwrittenLoad — the same fix shape
        // PR #19 applied for Multiply), or the Load before a repeated
        // bitwise op is dropped as overwritten and the statement computes
        // with a stale accumulator.
        var result = Compile(BitwiseProgram);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Null);
        Assert.That(result.Code!.Length, Is.EqualTo(4096));

        byte[] rom = result.Code;
        const int bodyStart = 15; // past the reset prologue (SEI..BNE clear loop)

        // Setup stays intact, and pins the addresses the op sequences
        // below rely on: variables allocate from $80 in declaration order
        // (x = $80/$81 — not y is a 16-bit complement, so x takes
        // two slots — y = $82, z = $83).
        int yStore = IndexOfSequence(rom, bodyStart, 0xA9, 0x0C, 0x85, 0x82);
        Assert.That(yStore, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain y := 12 (LDA #12; STA $82)");
        int zStore = IndexOfSequence(rom, yStore + 4, 0xA9, 0x0A, 0x85, 0x83);
        Assert.That(zStore, Is.GreaterThanOrEqualTo(0),
            "the ROM must contain z := 10 (LDA #10; STA $83)");

        // y and z (12 and 10 = 8): LDA $82; AND $83; STA $80.
        Assert.That(IndexOfSequence(rom, zStore + 4, 0xA5, 0x82, 0x25, 0x83, 0x85, 0x80),
            Is.GreaterThanOrEqualTo(0),
            "x := y and z must use the 6502 AND (LDA $82; AND $83; STA $80), not the comparison path");

        // y or z (12 or 10 = 14): LDA $82; ORA $83; STA $80.
        Assert.That(IndexOfSequence(rom, zStore + 4, 0xA5, 0x82, 0x05, 0x83, 0x85, 0x80),
            Is.GreaterThanOrEqualTo(0),
            "x := y or z must use the 6502 ORA (LDA $82; ORA $83; STA $80), not the comparison path");

        // not y (not 12 = $FFF3): LDA $82; EOR #$FF; STA $80, then the
        // high byte LDA #0; EOR #$FF; STA $81.
        Assert.That(IndexOfSequence(rom, zStore + 4, 0xA5, 0x82, 0x49, 0xFF, 0x85, 0x80, 0xA9, 0x00, 0x49, 0xFF, 0x85, 0x81),
            Is.GreaterThanOrEqualTo(0),
            "x := not y must complement both bytes with EOR #$FF — the statement must not be dropped");

        // Literal operands must fold to their bitwise values, not to 0.
        Assert.That(IndexOfSequence(rom, zStore + 4, 0xA9, 0x08, 0x85, 0x80),
            Is.GreaterThanOrEqualTo(0),
            "x := 12 and 10 must fold to 8 (LDA #8; STA $80), not to 0");
        Assert.That(IndexOfSequence(rom, zStore + 4, 0xA9, 0x0E, 0x85, 0x80),
            Is.GreaterThanOrEqualTo(0),
            "x := 12 or 10 must fold to 14 (LDA #14; STA $80), not to 0");
        Assert.That(IndexOfSequence(rom, zStore + 4, 0xA9, 0xF3, 0x85, 0x80, 0xA9, 0xFF, 0x85, 0x81),
            Is.GreaterThanOrEqualTo(0),
            "x := not 12 must fold to $FFF3 (LDA #$F3; STA $80; LDA #$FF; STA $81) — the statement must not be dropped");

        // The comparison path must be gone: no CMP $83 anywhere in the
        // program body (the program contains no comparison).
        Assert.That(ContainsSequence(rom, 0xC5, 0x83), Is.False,
            "`and`/`or` must not lower through a CMP — there is no comparison in this program");
    }

    private const string ValueGreaterThan255Program =
        "program Probe;\n" +
        "var x, y: Integer;\n" +
        "begin\n" +
        "  x := 300;\n" +
        "  y := x;\n" +
        "end.";

    private const string AddAbove255Program =
        "program Probe;\n" +
        "var x, y, z: Integer;\n" +
        "begin\n" +
        "  x := 300;\n" +
        "  y := 500;\n" +
        "  z := x + y;\n" +
        "end.";

    private const string SubtractAbove255Program =
        "program Probe;\n" +
        "var x, y, w: Integer;\n" +
        "begin\n" +
        "  x := 300;\n" +
        "  y := 500;\n" +
        "  w := x - y;\n" +
        "end.";

    private const string UnaryMinusNarrowVariableProgram =
        "program Probe;\n" +
        "var x, y: Integer;\n" +
        "begin\n" +
        "  y := 5;\n" +
        "  x := -y;\n" +
        "end.";

    private const string RepeatUntilInitiallyTrueProgram =
        "program Probe;\n" +
        "var x: Integer;\n" +
        "begin\n" +
        "  x := 5;\n" +
        "  repeat\n" +
        "    x := x + 1;\n" +
        "  until x = 5;\n" +
        "end.";

    private const string RepeatUntilProgram =
        "program Probe;\n" +
        "var x: Integer;\n" +
        "begin\n" +
        "  x := 0;\n" +
        "  repeat\n" +
        "    x := x + 1;\n" +
        "  until x = 3;\n" +
        "end.";

    [Test]
    public void Compile_CallWithComputedArguments_CopiesEachArgumentBeforeNextRuns()
    {
        // Both arguments are computed one-byte temps backed by the
        // accumulator. If the parameter assigns read the temps directly,
        // the first parameter receives the second argument's value (the
        // accumulator holds only `not b` by then): a silent miscompile.
        // Each computed argument must be copied to its own slot as soon
        // as it is evaluated, and the parameter assigns read those slots.
        const string program =
            "program Probe;\n" +
            "var a, b, x: Integer;\n" +
            "procedure P(p, q: Integer);\n" +
            "begin\n" +
            "  x := p;\n" +
            "end;\n" +
            "begin\n" +
            "  a := 12;\n" +
            "  b := 10;\n" +
            "  P(not a, not b);\n" +
            "end.";
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(program);
        var mlir = new HlirTreeToMlirTransformer(frontend.StringPool!)
            .Transform(parsed.Hlir);

        uint pOffset = frontend.StringPool!.Intern("__param$p$p");
        uint qOffset = frontend.StringPool!.Intern("__param$p$q");
        var parameterSources = new List<string>();
        for (int i = 0; i < mlir.Count; i++)
        {
            if ((MlirInstructionKind)mlir.GetKind(i) != MlirInstructionKind.Assign)
                continue;
            var ops = mlir.GetOperands(i);
            if (ops.Length >= 2 && (ops[0] == pOffset || ops[0] == qOffset))
                parameterSources.Add(frontend.StringPool!.Resolve(ops[1]));
        }

        Assert.That(parameterSources, Has.Count.EqualTo(2),
            "both parameters are assigned at the call site");
        Assert.That(parameterSources,
            Has.All.StartsWith("__call_arg_"),
            "parameter assigns must read per-argument slots copied at evaluation time, not accumulator temps");
    }

    private const string WhileLoopProgram =
        "program Probe;\n" +
        "var x: Integer;\n" +
        "begin\n" +
        "  x := 0;\n" +
        "  while x < 3 do\n" +
        "    x := x + 1;\n" +
        "end.";
    private const string BitwiseProgram =
        "program Probe;\n" +
        "var x, y, z: Integer;\n" +
        "begin\n" +
        "  y := 12;\n" +
        "  z := 10;\n" +
        "  x := y and z;\n" +
        "  x := y or z;\n" +
        "  x := not y;\n" +
        "  x := 12 and 10;\n" +
        "  x := 12 or 10;\n" +
        "  x := not 12;\n" +
        "end.";


    private const string LessThanProgram =
        "program Probe;\n" +
        "var x: Integer;\n" +
        "begin\n" +
        "  x := 3;\n" +
        "  if x < 5 then x := 1;\n" +
        "end.";

    [Test]
    public void SignedComparisonWithLongThenArmStaysWithinBranchRange()
    {
        // The wide signed compare emits two BCS instructions to the else
        // label; the first must also skip the second, so a then arm at
        // the old 127-byte relative-branch boundary pushed its
        // displacement to 129 and the encoder rejected the program with
        // BranchOutOfRange. The compare must reach the else block
        // through a nearby target and an absolute jump instead.
        string thenArm = string.Join("\n      ",
            Enumerable.Repeat("x := 1;", 31));
        string source =
            "program Probe;\n" +
            "var a, b, x: Integer;\n" +
            "begin\n" +
            "  a := 0;\n" +
            "  b := 1;\n" +
            "  if a < b then\n" +
            "    begin\n" +
            "      " + thenArm + "\n" +
            "    end\n" +
            "  else\n" +
            "    x := 2;\n" +
            "end.";

        var result = Compile(source);

        Assert.That(result.Success, Is.True,
            "a signed comparison whose then arm sits at the relative-branch " +
            "boundary must compile, not fail with BranchOutOfRange: " +
            result.ErrorMessage);
        Assert.That(result.Code, Is.Not.Empty);
    }


    [Test]
    public void Compile_ProcedureLocalNamedAsHardwareRegister_WritesTheRegister()
    {
        // Declaring COLUBK inside a procedure names the TIA register,
        // exactly as declaring it at program level does. Separating
        // ordinary locals by callable must not turn that declaration
        // into a RAM slot: the background colour would never change.
        const string program =
            "program Probe;\n" +
            "procedure Paint;\n" +
            "var COLUBK: Integer;\n" +
            "begin\n" +
            "  COLUBK := 10;\n" +
            "end;\n" +
            "begin\n" +
            "  Paint;\n" +
            "end.";
        var result = Compile(program);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(ContainsSequence(result.Code!, 0xA9, 0x0A, 0x85, 0x09),
            Is.True,
            "the ROM must store 10 to COLUBK at $09 (LDA #10; STA $09), not to a RAM slot");
    }

    [Test]
    public void Compile_ParameterNamedAsHardwareRegister_KeepsItsValueInRam()
    {
        // A value parameter is a RAM variable initialized from the
        // argument, whatever it is named. Mapping a parameter named
        // COLUBK onto the write-only TIA register would drop the
        // argument's high byte, change the background colour as a
        // side effect of the call, and read back garbage.
        const string program =
            "program Probe;\n" +
            "function F(COLUBK: Integer): Integer;\n" +
            "begin\n" +
            "  F := COLUBK;\n" +
            "end;\n" +
            "var result: Integer;\n" +
            "begin\n" +
            "  result := F(300);\n" +
            "end.";
        var result = Compile(program);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(ContainsSequence(result.Code!, 0x85, 0x09),
            Is.False,
            "passing the argument must not store to COLUBK at $09 (STA $09); the parameter lives in RAM");
    }

    [Test]
    public void Compile_FunctionNamedAsHardwareRegister_KeepsItsResultInRam()
    {
        // A function result is a private RAM slot, whatever the
        // function is named. A top-level function named COLUBK used
        // to reuse the bare callable name as its result slot, so
        // assigning the result wrote the write-only TIA register
        // and the caller read that address back instead of the
        // value. Intentional register access through a variable
        // declaration is unaffected (see the procedure-local test
        // above); the result needs its own storage identity.
        const string program =
            "program Probe;\n" +
            "function COLUBK(x: Integer): Integer;\n" +
            "begin\n" +
            "  COLUBK := x;\n" +
            "end;\n" +
            "var result: Integer;\n" +
            "begin\n" +
            "  result := COLUBK(300);\n" +
            "end.";
        var result = Compile(program);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        Assert.That(ContainsSequence(result.Code!, 0x85, 0x09),
            Is.False,
            "assigning the function result must not store to COLUBK at $09 (STA $09); the result lives in RAM");
    }

    private const string EqualityProgram =
        "program Probe;\n" +
        "var x: Integer;\n" +
        "begin\n" +
        "  x := 5;\n" +
        "  if x = 5 then x := 1;\n" +
        "end.";
}
