using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Interfaces;
using GameVM.Compiler.Core.IR.Slab;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;

using NUnit.Framework;

namespace GameVM.Compiler.Backend.Atari2600.Tests;

[TestFixture]
public class Atari2600CodeGeneratorTests
{
    private Atari2600CodeGenerator _codeGenerator;

    // Length of the reset prologue emitted at the start of every ROM.
    // Pinned by GenerateFromSlab_EmitsResetPrologue below; if the prologue
    // changes, update this constant and the shifted assertions with it.
    private const int PrologueSize = 13;

    [SetUp]
    public void Setup()
    {
        _codeGenerator = new Atari2600CodeGenerator();
    }

    private static InstList CreateEmptyInstList()
    {
        return new InstList(
            Array.Empty<byte>(),
            Array.Empty<ushort>(),
            Array.Empty<ushort>(),
            Array.Empty<uint>(),
            Array.Empty<uint>(),
            Array.Empty<uint>(),
            Array.Empty<int>(),
            0,
            0);
    }

    [Test]
    public void GenerateFromSlab_WithNullSlab_ReturnsEmptyArray()
    {
        // Arrange
        var options = new CodeGenOptions();

        // Act
        var result = _codeGenerator.GenerateFromSlab(CreateEmptyInstList(), new StringPool(), options);

        // Assert
        Assert.That(result, Is.Not.Null);
        Assert.That(result, Is.Empty);
    }

    [Test]
    public void GenerateFromSlab_WithEmptySlab_ReturnsEmptyArray()
    {
        var slab = CreateEmptyInstList();
        var stringPool = new StringPool();
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        Assert.That(rom, Is.Empty);
    }

    [Test]
    public void GenerateFromSlab_WithValidSlab_ReturnsRomSize()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42); // LDA #$42
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom.Length, Is.EqualTo(4096)); // 4K ROM
    }

    [Test]
    public void GenerateFromSlab_WithLoadStoreInstructions_GeneratesCorrectOpcodes()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x05); // LDA #$05
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x10); // STA $10 (1-operand [addr], the transformer's shape)
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xA9)); // LDA #immediate
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x05)); // immediate value 5
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0x85)); // STA zero-page
        Assert.That(rom[PrologueSize + 3], Is.EqualTo(0x10)); // address $10
    }

    [Test]
    public void GenerateFromSlab_WithIndexedAccess_EmitsBasePlusOffsetAddressing()
    {
        // Byte pin guarding the silent miscompile this slice fixes:
        // an element access must address base+offset through X
        // (LDA/STA base,X), never the base slot alone, and a two-byte
        // element must move both bytes. StoreIndexed then LoadIndexed
        // at base $83, offset immediate 10, value 300, dest $90.
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.StoreIndexed, InstructionFlag.None, 0,
            new uint[] { 0x83, 10, 0, 44, 0, 1, 0, 2 });
        builder.Add((byte)LlirInstructionKind.LoadIndexed, InstructionFlag.None, 0,
            new uint[] { 0x90, 0x83, 10, 0, 2 });
        var slab = builder.Build();

        var rom = _codeGenerator.GenerateFromSlab(slab, new StringPool(), new CodeGenOptions());

        var expected = new byte[]
        {
            0xA2, 10,       // LDX #10 (byte offset)
            0xA9, 44,       // LDA #44 (300 low byte)
            0x95, 0x83,     // STA $83,X
            0xE8,           // INX
            0xA9, 1,        // LDA #1 (300 high byte)
            0x95, 0x83,     // STA $83,X
            0xA2, 10,       // LDX #10
            0xB5, 0x83,     // LDA $83,X
            0x85, 0x90,     // STA $90 (dest low)
            0xE8,           // INX
            0xB5, 0x83,     // LDA $83,X (high byte)
            0x85, 0x91,     // STA $91 (dest high)
            0xA5, 0x90,     // LDA $90 (low byte back in A)
        };
        for (int i = 0; i < expected.Length; i++)
            Assert.That(rom[PrologueSize + i], Is.EqualTo(expected[i]), $"Indexed byte {i}");
    }

    [Test]
    public void GenerateFromSlab_WithCheckedConvert_BranchesToHaltOnHighByte()
    {
        // Byte pin guarding the silent miscompile the checked
        // conversion exists to catch: a value above 255 (or below
        // zero) has a nonzero high byte, and the check must branch
        // to the halt loop before any store, never fall through to
        // storing the truncated low byte (300 storing 44).
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.CheckedConvert, InstructionFlag.None, 0,
            new uint[] { 0x80, 0x80, 1, 0x81, 1, 0, 255 });
        var slab = builder.Build();

        var rom = _codeGenerator.GenerateFromSlab(slab, new StringPool(), new CodeGenOptions());

        int doneAddr = 0xF000 + PrologueSize + 14;
        var expected = new byte[]
        {
            0xA5, 0x81,     // LDA $81 (high byte)
            0xD0, 7,        // BNE fail
            0xA5, 0x80,     // LDA $80 (low byte)
            0x85, 0x80,     // STA $80 (destination)
            0x4C, (byte)(doneAddr & 0xFF), (byte)(doneAddr >> 8), // JMP done
            0x4C, (byte)(doneAddr & 0xFF), (byte)(doneAddr >> 8), // fail: JMP halt-loop
        };
        for (int i = 0; i < expected.Length; i++)
            Assert.That(rom[PrologueSize + i], Is.EqualTo(expected[i]), $"CheckedConvert byte {i}");
        // The halt loop itself sits at the done address.
        Assert.That(rom[PrologueSize + 14], Is.EqualTo(0x4C), "halt loop JMP follows");
    }

    [Test]
    public void GenerateFromSlab_EmitsResetPrologue()
    {
        // Every ROM starts with the reset prologue at $F000:
        // SEI; CLD; LDX #$FF; TXS; LDX #$00; TXA; STA $80,X; INX; BNE -5
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42); // LDA #$42
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        var expected = new byte[]
        {
            0x78,        // SEI
            0xD8,        // CLD
            0xA2, 0xFF,  // LDX #$FF
            0x9A,        // TXS
            0xA2, 0x00,  // LDX #$00
            0x8A,        // TXA
            0x95, 0x80,  // STA $80,X
            0xE8,        // INX
            0xD0, 0xFB   // BNE -5 (back to STA $80,X)
        };
        Assert.That(expected.Length, Is.EqualTo(PrologueSize));
        for (int i = 0; i < expected.Length; i++)
            Assert.That(rom[i], Is.EqualTo(expected[i]), $"Prologue byte {i}");
    }

    [Test]
    public void GenerateFromSlab_WithReturnInstruction_JumpsToHaltLoop()
    {
        // B4: the program entry never returns — a top-level Return must jump
        // to the halt (self-loop), never emit RTS into an empty stack.
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Return, InstructionFlag.None, 0);
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        // Prologue (13) + JMP <halt> (3); halt loop sits right after at 16.
        Assert.That(rom[PrologueSize], Is.EqualTo(0x4C)); // JMP, not RTS
        int target = rom[PrologueSize + 1] | (rom[PrologueSize + 2] << 8);
        int haltAddr = 0xF000 + PrologueSize + 3;
        Assert.That(target, Is.EqualTo(haltAddr));
        // The halt loop itself follows immediately.
        Assert.That(rom[PrologueSize + 3], Is.EqualTo(0x4C)); // self-loop JMP
        int loopTarget = rom[PrologueSize + 4] | (rom[PrologueSize + 5] << 8);
        Assert.That(loopTarget, Is.EqualTo(haltAddr), "halt loop points to itself");
        // No RTS anywhere in the ROM.
        Assert.That(rom, Has.None.EqualTo((byte)0x60), "no RTS on the main path");
    }

    [Test]
    public void GenerateFromSlab_WithCalleeReturn_EmitsRTS()
    {
        // A Return flagged CalleeReturn (lowering inside a function body)
        // emits RTS so a JSR caller resumes at the next instruction.
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Return, InstructionFlag.CalleeReturn, 0);
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        Assert.That(rom[PrologueSize], Is.EqualTo(0x60)); // RTS (1 byte)
        // The halt self-loop follows immediately after the 1-byte RTS.
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x4C)); // self-loop JMP
    }

    [Test]
    public void GenerateFromSlab_CalleeReturnLayout_JumpTargetAccountsForRtsSize()
    {
        // Layout: [Label fn][Return (callee, 1 byte)][Jump after][Label after][LDA #$42]
        // If EmitSize still sized a callee Return as 3 (the entry JMP), the
        // 'after' label would be computed 2 bytes late and the Jump would
        // land past the LDA.
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Label, InstructionFlag.None, 0, 1000); // fn:
        builder.Add((byte)LlirInstructionKind.Return, InstructionFlag.CalleeReturn, 0); // RTS
        builder.Add((byte)LlirInstructionKind.Jump, InstructionFlag.None, 0, 2000); // JMP after
        builder.Add((byte)LlirInstructionKind.Label, InstructionFlag.None, 0, 2000); // after:
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42); // LDA #$42
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x60)); // RTS at 13
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x4C)); // JMP at 14
        int jumpTarget = rom[PrologueSize + 2] | (rom[PrologueSize + 3] << 8);
        Assert.That(jumpTarget, Is.EqualTo(0xF000 + PrologueSize + 4), "jump lands on the LDA after the 1-byte RTS + 3-byte JMP");
        Assert.That(rom[PrologueSize + 4], Is.EqualTo(0xA9)); // LDA #$42
        Assert.That(rom[PrologueSize + 5], Is.EqualTo(0x42));
    }

    [Test]
    public void GenerateFromSlab_TwoOperandStoreAbsolute_JumpTargetAccountsForSize()
    {
        // Regression: EmitSize sized a two-operand Store by its high byte
        // alone (op[1] < 0x100 -> 2 bytes), while EmitStore emits a 3-byte
        // absolute STA for [addrLow, addrHigh] = $1234. A label after such
        // a Store was computed 1 byte early, corrupting jump targets.
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Jump, InstructionFlag.None, 0, 3000); // JMP target
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x34, 0x12); // STA $1234 (3 bytes)
        builder.Add((byte)LlirInstructionKind.Label, InstructionFlag.None, 0, 3000); // target:
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x07); // LDA #$07
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x4C)); // JMP at 13
        int jumpTarget = rom[PrologueSize + 1] | (rom[PrologueSize + 2] << 8);
        Assert.That(jumpTarget, Is.EqualTo(0xF000 + PrologueSize + 6), "label sits after JMP (3) + STA abs (3)");
        Assert.That(rom[PrologueSize + 3], Is.EqualTo(0x8D)); // STA abs
        Assert.That(rom[PrologueSize + 4], Is.EqualTo(0x34));
        Assert.That(rom[PrologueSize + 5], Is.EqualTo(0x12));
        Assert.That(rom[PrologueSize + 6], Is.EqualTo(0xA9)); // LDA #$07
        Assert.That(rom[PrologueSize + 7], Is.EqualTo(0x07));
    }

    [Test]
    public void GenerateFromSlab_WithCodeExceedingRom_ThrowsRomSizeExceeded()
    {
        // A program whose code plus the halt loop would run past the
        // interrupt vectors must fail loudly instead of returning a
        // truncated ROM with its tail silently omitted.
        var builder = new InstListBuilder();
        // Fill almost entire ROM with NOPs
        for (int i = 0; i < 4090; i++)
        {
            builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0xEA); // LDA #$EA
        }
        var slab = builder.Build();

        var ex = Assert.Throws<GameVmException>(() =>
            _codeGenerator.GenerateFromSlab(slab, new StringPool(), new CodeGenOptions()));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.RomSizeExceeded));
            Assert.That(ex.Message, Does.Contain("4092"));
        }
    }

    [Test]
    public void GenerateFromSlab_MultiplyWithFewerThanThreeOperands_ThrowsGameVmException()
    {
        // A direct LLIR producer can hand the code generator a Multiply
        // with one or two operands (a well-formed LLIR Multiply carries
        // three for a literal right operand, four for a variable one).
        // The old code returned 0 bytes for it and the emit loop broke,
        // returning a ROM that omitted that instruction and every
        // following one. Fail loudly instead.
        foreach (uint[] operands in new[] { new uint[] { 0x81 }, new uint[] { 0x81, 0x00 } })
        {
            var builder = new InstListBuilder();
            builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x06); // LDA #6
            builder.Add((byte)LlirInstructionKind.Multiply, InstructionFlag.None, 0, operands);
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x80); // STA $80
            var slab = builder.Build();

            var ex = Assert.Throws<GameVmException>(() =>
                _codeGenerator.GenerateFromSlab(slab, new StringPool(), new CodeGenOptions()));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledLlirInstruction));
                Assert.That(ex.Message, Does.Contain("Multiply"));
            }
        }
    }

    [Test]
    public void GenerateFromSlab_MultiplyEmitsShiftAndAddRoutine()
    {
        // Literal right (3 operands) and variable right (4 operands)
        // both emit the same 22-byte shift-and-add routine; only the
        // multiplier load differs (LDA #imm vs LDA zp).
        var literalBuilder = new InstListBuilder();
        literalBuilder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x03); // LDA #3
        literalBuilder.Add((byte)LlirInstructionKind.Multiply, InstructionFlag.None, 0, 0x07, 0x85, 0x86);
        literalBuilder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x80); // STA $80
        var literalRom = _codeGenerator.GenerateFromSlab(literalBuilder.Build(), new StringPool(), new CodeGenOptions());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(literalRom[PrologueSize + 0], Is.EqualTo(0xA9), "LDA #3");
            Assert.That(literalRom[PrologueSize + 2], Is.EqualTo(0x85), "STA scratchM");
            Assert.That(literalRom[PrologueSize + 3], Is.EqualTo(0x85), "scratchM $85");
            Assert.That(literalRom[PrologueSize + 4], Is.EqualTo(0xA9), "LDA #rightVal");
            Assert.That(literalRom[PrologueSize + 5], Is.EqualTo(0x07), "rightVal 7");
            Assert.That(literalRom[PrologueSize + 24], Is.EqualTo(0x85), "STA $80 follows the 22-byte routine");
            Assert.That(literalRom[PrologueSize + 25], Is.EqualTo(0x80));
        }

        var variableBuilder = new InstListBuilder();
        variableBuilder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x03); // LDA #3
        variableBuilder.Add((byte)LlirInstructionKind.Multiply, InstructionFlag.None, 0, 0x81, 0x00, 0x85, 0x86);
        variableBuilder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x80); // STA $80
        var variableRom = _codeGenerator.GenerateFromSlab(variableBuilder.Build(), new StringPool(), new CodeGenOptions());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(variableRom[PrologueSize + 2], Is.EqualTo(0x85), "STA scratchM");
            Assert.That(variableRom[PrologueSize + 3], Is.EqualTo(0x85), "scratchM $85");
            Assert.That(variableRom[PrologueSize + 4], Is.EqualTo(0xA5), "LDA rightAddr");
            Assert.That(variableRom[PrologueSize + 5], Is.EqualTo(0x81), "rightAddr $81");
            Assert.That(variableRom[PrologueSize + 24], Is.EqualTo(0x85), "STA $80 follows the 22-byte routine");
            Assert.That(variableRom[PrologueSize + 25], Is.EqualTo(0x80));
        }
    }

    [Test]
    public void GenerateFromSlab_WideMultiplyEmitsSixteenBitShiftAndAddRoutine()
    {
        // A WideResult Multiply carries four source bytes as
        // (value, isAddress) pairs, the destination low/high, and six
        // scratch bytes. Here: left = $80/$81, right = $82 with
        // immediate-0 high byte, destination $83/$84, scratch
        // $85-$8A (result $89/$8A). The routine copies both operands
        // to scratch, zeroes the result scratch, then runs 16
        // shift-and-add iterations: shift the 16-bit multiplier
        // right, add the 16-bit multiplicand to the result when the
        // bit is set, shift the multiplicand left. The product is
        // stored to the destination once, after the loop.
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Multiply, InstructionFlag.WideResult, 0,
            new uint[] { 0x80, 1, 0x81, 1, 0x82, 1, 0x00, 0, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A });
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x90); // STA $90
        var rom = _codeGenerator.GenerateFromSlab(builder.Build(), new StringPool(), new CodeGenOptions());

        byte[] expected =
        {
            0xA5, 0x80, 0x85, 0x85, // LDA $80; STA scratchM low
            0xA5, 0x81, 0x85, 0x86, // LDA $81; STA scratchM high
            0xA5, 0x82, 0x85, 0x87, // LDA $82; STA scratchN low
            0xA9, 0x00, 0x85, 0x88, // LDA #0; STA scratchN high
            0xA9, 0x00, 0x85, 0x89, 0x85, 0x8A, // LDA #0; STA result low; STA result high
            0xA2, 0x10, // LDX #16
            0x46, 0x88, // loop: LSR scratchN high
            0x66, 0x87, // ROR scratchN low (bit 0 -> carry)
            0x90, 0x0D, // BCC +13 (skip the add when the bit is clear)
            0x18, // CLC
            0xA5, 0x89, 0x65, 0x85, 0x85, 0x89, // LDA result low; ADC scratchM low; STA result low
            0xA5, 0x8A, 0x65, 0x86, 0x85, 0x8A, // LDA result high; ADC scratchM high; STA result high
            0x06, 0x85, // ASL scratchM low
            0x26, 0x86, // ROL scratchM high
            0xCA, // DEX
            0xD0, 0xE6, // BNE -26 (back to loop)
            0xA5, 0x89, 0x85, 0x83, // LDA result low; STA dest low
            0xA5, 0x8A, 0x85, 0x84, // LDA result high; STA dest high
        };
        using (Assert.EnterMultipleScope())
        {
            for (int i = 0; i < expected.Length; i++)
                Assert.That(rom[PrologueSize + i], Is.EqualTo(expected[i]),
                    $"wide multiply routine byte {i}");
            Assert.That(rom[PrologueSize + expected.Length], Is.EqualTo(0x85),
                "STA $90 follows the wide multiply routine");
            Assert.That(rom[PrologueSize + expected.Length + 1], Is.EqualTo(0x90));
        }
    }

    [Test]
    public void GenerateFromSlab_WideMultiplyToOneSlotDestination_StoresLowByteOnly()
    {
        // Destination high operand 256 is the one-slot sentinel (a TIA
        // register, here COLUBK at $09): the routine computes the
        // full product in RAM result scratch ($89/$8A) — a TIA
        // register is write-only and cannot be read back as the
        // running sum — and stores only the low byte to $09, once,
        // after the loop, in 54 bytes.
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Multiply, InstructionFlag.WideResult, 0,
            new uint[] { 0x80, 1, 0x81, 1, 0x02, 0, 0x00, 0, 0x09, 256, 0x85, 0x86, 0x87, 0x88, 0x89, 0x8A });
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x90); // STA $90
        var rom = _codeGenerator.GenerateFromSlab(builder.Build(), new StringPool(), new CodeGenOptions());

        using (Assert.EnterMultipleScope())
        {
            // Zeroing stores to the result scratch, never to $09.
            Assert.That(rom[PrologueSize + 16], Is.EqualTo(0xA9), "LDA #0");
            Assert.That(rom[PrologueSize + 18], Is.EqualTo(0x85), "STA result low");
            Assert.That(rom[PrologueSize + 19], Is.EqualTo(0x89), "result low $89");
            Assert.That(rom[PrologueSize + 20], Is.EqualTo(0x85), "STA result high");
            Assert.That(rom[PrologueSize + 21], Is.EqualTo(0x8A), "result high $8A");
            Assert.That(rom[PrologueSize + 22], Is.EqualTo(0xA2), "LDX #16 follows the zeroing stores");
            Assert.That(rom[PrologueSize + 23], Is.EqualTo(0x10));
            // The loop is the full 16-bit add into result scratch:
            // BCC skips 13 bytes, and BNE -26 returns to the loop head
            // at routine byte 24 (the branch ends at byte 50).
            Assert.That(rom[PrologueSize + 28], Is.EqualTo(0x90), "BCC");
            Assert.That(rom[PrologueSize + 29], Is.EqualTo(0x0D), "BCC +13 over the 16-bit add");
            Assert.That(rom[PrologueSize + 48], Is.EqualTo(0xD0), "BNE loop");
            Assert.That(rom[PrologueSize + 49], Is.EqualTo(0xE6), "BNE -26 back to the loop head");
            // The single store to the TIA register comes after the loop.
            Assert.That(rom[PrologueSize + 50], Is.EqualTo(0xA5), "LDA result low");
            Assert.That(rom[PrologueSize + 51], Is.EqualTo(0x89));
            Assert.That(rom[PrologueSize + 52], Is.EqualTo(0x85), "STA dest low");
            Assert.That(rom[PrologueSize + 53], Is.EqualTo(0x09), "dest low $09 (COLUBK)");
            Assert.That(rom[PrologueSize + 54], Is.EqualTo(0x85), "STA $90 follows the 54-byte routine");
            Assert.That(rom[PrologueSize + 55], Is.EqualTo(0x90));
            // No instruction in the routine loads from $09: the
            // write-only register is never read.
            for (int i = 0; i + 1 < 54; i++)
                Assert.That(rom[PrologueSize + i] == 0xA5 && rom[PrologueSize + i + 1] == 0x09,
                    Is.False, $"routine byte {i} must not be LDA $09");
        }
    }

    [Test]
    public void GenerateFromSlab_WideMultiplyWithTooFewOperands_ThrowsGameVmException()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Multiply, InstructionFlag.WideResult, 0,
            new uint[] { 0x80, 1, 0x81 });
        var slab = builder.Build();

        var ex = Assert.Throws<GameVmException>(() =>
            _codeGenerator.GenerateFromSlab(slab, new StringPool(), new CodeGenOptions()));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledLlirInstruction));
            Assert.That(ex.Message, Does.Contain("wide Multiply"));
        }
    }

    [Test]
    public void GenerateFromSlab_WithCallInstruction_GeneratesJSR()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Call, InstructionFlag.None, 0, 0x00, 0xF0); // JSR $F000
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x20)); // JSR
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x00)); // low byte
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0xF0)); // high byte
    }

    [Test]
    public void GenerateFromSlab_WithLabelInstruction_SkipsCodeGeneration()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Label, InstructionFlag.None, 0); // label at address 0
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        // Label should not generate any code, so first byte should be 0 (self-loop JMP will overwrite)
    }

    [Test]
    public void GenerateFromSlab_WithJumpInstruction_GeneratesJMP()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Jump, InstructionFlag.None, 0, 0x00, 0xF0); // JMP $F000
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x4C)); // JMP
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x00)); // low byte
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0xF0)); // high byte
    }

    [Test]
    public void GenerateFromSlab_WithBranchInstruction_EmitsBneWithOffset()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, 5); // BNE offset 5
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xD0)); // BNE (branch when not equal)
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(5)); // offset
    }

    [Test]
    public void GenerateFromSlab_WithSyscallInstruction_GeneratesJSR()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Syscall, InstructionFlag.None, 0, 0x34, 0x12); // Syscall $1234
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x20)); // JSR
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x34)); // low byte
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0x12)); // high byte
    }

    [Test]
    public void GenerateFromSlab_WithAssignInstruction_EmitsLdaImmediateThenStaZeroPage()
    {
        // LLIR -> ROM seam: Assign(targetAddr=$80, value=5) is the folded form the
        // constant store lowers to. It must emit LDA #5; STA $80.
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Assign, InstructionFlag.None, 0, 0x80, 5);
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xA9), "First byte should be LDA #immediate");
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x05), "Immediate should be the value 5");
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0x85), "Third byte should be STA zero-page");
        Assert.That(rom[PrologueSize + 3], Is.EqualTo(0x80), "Target address should be $80");
    }

    [Test]
    public void GenerateFromSlab_WithUnknownInstruction_ThrowsGameVmException()
    {
        var builder = new InstListBuilder();
        builder.Add(255, InstructionFlag.None, 0); // Unknown kind
        var slab = builder.Build();
        var stringPool = new StringPool();
        var ex = Assert.Throws<GameVmException>(() =>
            _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions()));

        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledLlirInstruction));
        Assert.That(ex.Message, Does.Contain("0xFF"));
    }



    [Test]
    public void GenerateFromSlab_WithUnemittedBranchKinds_ThrowsNamingTheKind()
    {
        foreach (byte kind in new[]
                 {
                     (byte)LlirInstructionKind.Bne,
                     (byte)LlirInstructionKind.Beq,
                     (byte)LlirInstructionKind.Bpl,
                     (byte)LlirInstructionKind.Bmi,
                 })
        {
            var builder = new InstListBuilder();
            builder.Add(kind, InstructionFlag.None, 0, 0x10);
            var slab = builder.Build();

            var ex = Assert.Throws<GameVmException>(() =>
                _codeGenerator.GenerateFromSlab(slab, stringPool: new StringPool(), new CodeGenOptions()));

            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledLlirInstruction));
            Assert.That(ex.Message, Does.Contain(((LlirInstructionKind)kind).ToString()));
        }
    }

    [Test]
    public void GenerateFromSlab_EmitsSelfLoopJMPAtEnd()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42); // LDA #$42
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        // The self-loop JMP should be at the end of generated code
        // prologue (13) + LDA #$42 = 2 bytes, then JMP * = 3 bytes
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0x4C)); // JMP opcode
    }

    [Test]
    public void GenerateFromSlab_SetsInterruptVectors()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42);
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom.Length, Is.EqualTo(4096));
        // Vectors at offset 0x0FFC (4092)
        Assert.That(rom[4092], Is.EqualTo(0x00)); // IRQ low
        Assert.That(rom[4093], Is.EqualTo(0xF0)); // IRQ high ($F000)
        Assert.That(rom[4094], Is.EqualTo(0x00)); // Reset low
        Assert.That(rom[4095], Is.EqualTo(0xF0)); // Reset high ($F000)
    }

    [Test]
    public void GenerateFromSlab_WithMultipleInstructions_GeneratesSequentialCode()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42); // LDA #$42
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x24); // LDA #$24
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x09); // STA $09 (zero page, 1-operand [addr])
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        // prologue (13) + LDA #$42 (2 bytes) + LDA #$24 (2 bytes) + STA $09 (2 bytes) + self-loop JMP (3 bytes)
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xA9)); Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x42)); // LDA #$42
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0xA9)); Assert.That(rom[PrologueSize + 3], Is.EqualTo(0x24)); // LDA #$24
        Assert.That(rom[PrologueSize + 4], Is.EqualTo(0x85)); Assert.That(rom[PrologueSize + 5], Is.EqualTo(0x09)); // STA $09
        Assert.That(rom[PrologueSize + 6], Is.EqualTo(0x4C)); // JMP self-loop
    }

    [Test]
    public void GenerateFromSlab_WithAbsoluteStore_Generates3ByteInstruction()
    {
        var builder = new InstListBuilder();
        // STA with 3 operands: target_reg, addr_low, addr_high
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0, 0x34, 0x12); // STA $1234
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x8D)); // STA absolute
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x34)); // low byte
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0x12)); // high byte
    }
    [Test]
    public void GenerateFromSlab_WithStoreInstruction_ZeroPageAndAbsolute()
    {
        // Test zero-page store (address < 0x100)
        // Address 0x000F: addr_low=0x0F, addr_high=0x00 => address = 0x0F
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0, 0x0F, 0x00); // target=0, addr_low=0x0F, addr_high=0x00
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x85)); // STA zero-page
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x0F)); // address $0F
        
        // Test absolute store (address >= 0x100)
        // Address 0x1234: addr_low=0x34, addr_high=0x12
        var builder2 = new InstListBuilder();
        builder2.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0, 0x34, 0x12); // target=0, addr_low=0x34, addr_high=0x12
        var slab2 = builder2.Build();
        var stringPool2 = new StringPool();
        
        var rom2 = _codeGenerator.GenerateFromSlab(slab2, stringPool2, new CodeGenOptions());
        
        Assert.That(rom2, Is.Not.Null);
        Assert.That(rom2[PrologueSize + 0], Is.EqualTo(0x8D)); // STA absolute
        Assert.That(rom2[PrologueSize + 1], Is.EqualTo(0x34)); // low byte
        Assert.That(rom2[PrologueSize + 2], Is.EqualTo(0x12)); // high byte
    }

    [Test]
    public void GenerateFromSlab_WithStoreInstruction_OneOperandFallback()
    {
        // Operands length == 1: treats operands[0] as address
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x20); // operands: [0x20]
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x85)); // STA zero-page
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x20)); // address $20
    }

    [Test]
    public void GenerateFromSlab_WithStoreInstruction_ZeroOperands_GeneratesSelfLoop()
    {
        // Zero operands: the Store case doesn't fire (no address available),
        // so bytesWritten stays 0, loop breaks, and only self-loop JMP is emitted
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0x60); // blockId = 0x60, no operands
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom.Length, Is.EqualTo(4096));
        // With zero operands, nothing is written before the self-loop JMP
        // The self-loop JMP appears right after the prologue
        Assert.That(rom[PrologueSize], Is.EqualTo(0x4C)); // JMP opcode (self-loop)
    }

    [Test]
    public void GenerateFromSlab_WithStoreInstruction_ThreeOperandAbsolute()
    {
        var builder = new InstListBuilder();
        // Address 0xABCD: addr_low=0xCD, addr_high=0xAB
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0, 0xCD, 0xAB); // target=0, addr_low=0xCD, addr_high=0xAB
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0x8D)); // STA absolute
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0xCD)); // low byte
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0xAB)); // high byte
    }



    [Test]
    public void GenerateFromSlab_WithCodeExactlyFillingRom_GeneratesRomWithVectorsIntact()
    {
        // 2038 two-byte Loads end the code at offset 4089, and the 3-byte
        // halt loop fills exactly to 4092, the vectors' base. This is the
        // largest program that fits and must still generate.
        var builder = new InstListBuilder();
        for (int i = 0; i < 2038; i++)
        {
            builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0xEA);
        }
        var slab = builder.Build();

        var rom = _codeGenerator.GenerateFromSlab(slab, new StringPool(), new CodeGenOptions());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(rom.Length, Is.EqualTo(4096));
            Assert.That(rom[4089], Is.EqualTo(0x4C), "halt loop JMP must sit at 4089");
            int loopTarget = rom[4090] | (rom[4091] << 8);
            Assert.That(loopTarget, Is.EqualTo(0xF000 + 4089), "halt loop points to itself");
            Assert.That(rom[4092], Is.Zero); // IRQ low
            Assert.That(rom[4093], Is.EqualTo(0xF0)); // IRQ high
            Assert.That(rom[4094], Is.Zero); // Reset low
            Assert.That(rom[4095], Is.EqualTo(0xF0)); // Reset high
        }
    }

    [Test]
    public void GenerateFromSlab_SelfLoopJump_PointsToItself()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42); // LDA #$42
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom, Is.Not.Null);
        int codeEndIndex = PrologueSize + 2; // prologue + LDA #$42 = 2 bytes
        Assert.That(rom[codeEndIndex], Is.EqualTo(0x4C)); // JMP opcode
        int loopAddr = rom[codeEndIndex + 1] | (rom[codeEndIndex + 2] << 8);
        int expectedAddr = 0xF000 + codeEndIndex;
        Assert.That(loopAddr, Is.EqualTo(expectedAddr));
    }

    [Test]
    public void GenerateFromSlab_InterruptVectors_RemainAtEndWithMoreCode()
    {
        var builder = new InstListBuilder();
        for (int i = 0; i < 100; i++)
        {
            builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, (byte)i);
        }
        var slab = builder.Build();
        var stringPool = new StringPool();
        
        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());
        
        Assert.That(rom.Length, Is.EqualTo(4096));
        Assert.That(rom[4092], Is.EqualTo(0x00)); // IRQ low
        Assert.That(rom[4093], Is.EqualTo(0xF0)); // IRQ high
        Assert.That(rom[4094], Is.EqualTo(0x00)); // Reset low
        Assert.That(rom[4095], Is.EqualTo(0xF0)); // Reset high
    }

    [Test]
    public void GenerateFromSlab_SequentialMixedInstructions_LayoutIsCorrect()
    {
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x01);     // LDA #$01  (2 bytes)
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0, 0xFF, 0x00); // STA $00FF zp (2 bytes)
        builder.Add((byte)LlirInstructionKind.Call, InstructionFlag.None, 0, 0x34, 0x12); // JSR $1234 (3 bytes)
        builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, 0x7F);  // BCC +127 (2 bytes)
        builder.Add((byte)LlirInstructionKind.Return, InstructionFlag.None, 0);           // JMP <halt-loop> (3 bytes, B4)
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xA9)); // LDA #$01
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x01));
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0x85)); // STA zp $00FF
        Assert.That(rom[PrologueSize + 3], Is.EqualTo(0xFF));
        Assert.That(rom[PrologueSize + 4], Is.EqualTo(0x20)); // JSR $1234
        Assert.That(rom[PrologueSize + 5], Is.EqualTo(0x34));
        Assert.That(rom[PrologueSize + 6], Is.EqualTo(0x12));
        Assert.That(rom[PrologueSize + 7], Is.EqualTo(0xD0)); // BNE +127
        Assert.That(rom[PrologueSize + 8], Is.EqualTo(0x7F));
        // B4: Return on the main path jumps to the halt loop, never RTS.
        Assert.That(rom[PrologueSize + 9], Is.EqualTo(0x4C)); // JMP
        int haltAddr = 0xF000 + PrologueSize + 12;
        int returnTarget = rom[PrologueSize + 10] | (rom[PrologueSize + 11] << 8);
        Assert.That(returnTarget, Is.EqualTo(haltAddr));
        Assert.That(rom[PrologueSize + 12], Is.EqualTo(0x4C)); // self-loop JMP
    }

    [Test]
    public void GenerateFromSlab_WithLoadSubStore_EmitsLdaZpSecSbcStaZp()
    {
        // LLIR -> ROM seam: Load(xAddr); Sub(1); Store(xAddr)
        // Load(xAddr) = LDA $80 (0xA5 0x80)
        // Sub(1) = SEC; SBC #1 (0x38 0xE9 0x01)
        // Store($80) = STA $80 (0x85 0x80)
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x80, 0); // Load(xAddr, 0) -> LDA zp
        builder.Add((byte)LlirInstructionKind.Sub, InstructionFlag.None, 0, 1);       // Sub(1) -> SEC; SBC #1
        builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, 0x80); // Store($80) -> STA zp
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        Assert.That(rom, Is.Not.Null);
        // Load(xAddr,0) -> LDA zp $80 = A5 80
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xA5), "Load zp should emit LDA zp (0xA5)");
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x80), "Load zp address should be $80");
        // Sub(1) -> SEC; SBC #1 = 38 E9 01
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0x38), "Sub should emit SEC (0x38)");
        Assert.That(rom[PrologueSize + 3], Is.EqualTo(0xE9), "Sub should emit SBC #imm (0xE9)");
        Assert.That(rom[PrologueSize + 4], Is.EqualTo(0x01), "Sub immediate should be 1");
        // Store($80) -> STA zp $80 = 85 80
        Assert.That(rom[PrologueSize + 5], Is.EqualTo(0x85), "Store should emit STA zp (0x85)");
        Assert.That(rom[PrologueSize + 6], Is.EqualTo(0x80), "Store target should be $80");
        // self-loop JMP * follows
        Assert.That(rom[PrologueSize + 7], Is.EqualTo(0x4C), "Self-loop JMP should follow");
    }

    [Test]
    public void GenerateFromSlab_WithLoadZpSingleOperand_EmitsLdaImmediate()
    {
        // Single-operand Load = immediate (0xA9)
        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42); // LDA #$42
        var slab = builder.Build();
        var stringPool = new StringPool();

        var rom = _codeGenerator.GenerateFromSlab(slab, stringPool, new CodeGenOptions());

        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xA9), "Single-operand Load = LDA #imm");
        Assert.That(rom[PrologueSize + 1], Is.EqualTo(0x42), "Immediate value $42");
    }

    [Test]
    public void GenerateFromSlab_WithBranchBeyondRange_RelaxesToInverseBranchOverAbsoluteJump()
    {
        // An if-body of 130 bytes puts the skip branch's target at
        // displacement +130, outside the 6502's -128..+127 relative
        // range. The generator relaxes the branch instead of rejecting
        // the program: the inverse condition (BEQ becomes BNE) skips a
        // 3-byte absolute jump to the end label, so the long arm
        // compiles and control still reaches the label exactly when the
        // original condition held.
        var pool = new StringPool();
        uint endOff = pool.Intern("L_end");

        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, 0x80, 0); // CMP $80 (2 bytes)
        builder.Add((byte)LlirInstructionKind.Transition, InstructionFlag.None, 0); // polarity marker (0 bytes)
        builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, endOff); // skip branch (relaxed to 5 bytes)
        for (int i = 0; i < 65; i++)
            builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0xEA); // 130 bytes of body
        builder.Add((byte)LlirInstructionKind.Label, InstructionFlag.None, 0, endOff);
        builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0x42);
        var slab = builder.Build();

        var rom = _codeGenerator.GenerateFromSlab(slab, pool, new CodeGenOptions());

        int branchAt = PrologueSize + 2;
        int endAt = branchAt + 5 + 130;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(rom[branchAt], Is.EqualTo(0xD0), "BEQ relaxes to its inverse, BNE");
            Assert.That(rom[branchAt + 1], Is.EqualTo(3), "the inverse branch skips the absolute jump");
            Assert.That(rom[branchAt + 2], Is.EqualTo(0x4C), "JMP abs to the end label");
            Assert.That(rom[branchAt + 3], Is.EqualTo((byte)((0xF000 + endAt) & 0xFF)));
            Assert.That(rom[branchAt + 4], Is.EqualTo((byte)(((0xF000 + endAt) >> 8) & 0xFF)));
            Assert.That(rom[endAt], Is.EqualTo(0xA9), "the end label lands on the following load");
            Assert.That(rom[endAt + 1], Is.EqualTo(0x42));
        }
    }

    [Test]
    public void GenerateFromSlab_WithCmpTransitionBranch_EmitsBne()
    {
        // Cmp + Branch (no Transition) → BNE (0xD0)
        // Simulates: if x <> 0 then y := 1;  arm execution
        var pool = new StringPool();
        uint xOff = pool.Intern("x");
        uint endOff = pool.Intern("L_end");

        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, xOff, 0);
        builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, endOff);
        var slab = builder.Build();

        var rom = _codeGenerator.GenerateFromSlab(slab, pool, new CodeGenOptions());

        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xC5), "CMP zp opcode (2-operand Cmp uses zero-page)");
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0xD0), "BNE opcode");
    }

    [Test]
    public void GenerateFromSlab_WithCmpTransitionBranch_EmitsBeq()
    {
        var pool = new StringPool();
        uint xOff = pool.Intern("x");
        uint endOff = pool.Intern("L_end");

        var builder = new InstListBuilder();
        builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, xOff, 0);
        builder.Add((byte)LlirInstructionKind.Transition, InstructionFlag.None, 0);
        builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, endOff);
        var slab = builder.Build();

        var rom = _codeGenerator.GenerateFromSlab(slab, pool, new CodeGenOptions());

        Assert.That(rom, Is.Not.Null);
        Assert.That(rom[PrologueSize + 0], Is.EqualTo(0xC5), "CMP zp opcode (2-operand Cmp uses zero-page)");
        Assert.That(rom[PrologueSize + 2], Is.EqualTo(0xF0), "BEQ opcode");
    }
}