// Exact-codegen pins migrated from Gherkin (issue #82).
// Gherkin asserts observable behavior; exact emitted bytes belong here,
// where exact codegen is the point. Each test compiles a Pascal program
// with the real compiler and asserts the emitted ROM contains the
// expected byte sequence, or is 4096 bytes long. Every pin below held
// on the day it migrated (verified by compiling each program first).
using GameVM.Compiler.Application;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Specs.Support;
using NUnit.Framework;

namespace GameVM.Compiler.Specs;

[TestFixture]
public class CodegenPinsTests
{
    private static byte[] Compile(string source)
    {
        using var context = new CompilerTestContext();
        var options = new CompilationOptions
        {
            Target = Architecture.Atari2600,
            DispatchStrategy = DispatchStrategy.DirectThreadedCode,
            GenerateDebugInfo = false,
            Optimize = false
        };
        var result = context.CompileUseCase.Execute(source, ".pas", options);
        Assert.That(result.Success, Is.True, $"Compilation was expected to succeed: {result.ErrorMessage}");
        Assert.That(result.Code, Is.Not.Null);
        return result.Code!;
    }

    private static void AssertContainsSequence(byte[] rom, string hexSequence)
    {
        var expected = hexSequence.Split(' ').Select(s => Convert.ToByte(s, 16)).ToArray();
        bool found = false;
        for (int i = 0; i <= rom.Length - expected.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < expected.Length; j++)
            {
                if (rom[i + j] != expected[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
            {
                found = true;
                break;
            }
        }
        Assert.That(found, Is.True, $"Could not find hex sequence {hexSequence} in output binary");
    }

    [Test]
    public void Compile_HelloWorld_StoresConstantToColubk()
    {
        var rom = Compile("program HelloWorld;\nvar COLUBK: integer;\nbegin\n  COLUBK := 10;\nend.");
        AssertContainsSequence(rom, "a9 0a 85 09");
    }

    [Test]
    public void Compile_NamedConstant_StoresItsValueToColubk()
    {
        var rom = Compile("program Constants;\nconst BLUE = 128;\nvar COLUBK: integer;\nbegin\n  COLUBK := BLUE;\nend.");
        AssertContainsSequence(rom, "a9 80 85 09");
    }

    [Test]
    public void Compile_TwoVariables_FirstStoresToFirstSlot()
    {
        var rom = Compile("program MemoryLayout;\nvar x, y: integer;\nbegin\n  x := 1;\n  y := 2;\nend.");
        AssertContainsSequence(rom, "a9 01 85 80");
    }

    [Test]
    public void Compile_TwoVariables_SecondStoresToSecondSlot()
    {
        var rom = Compile("program MemoryLayout;\nvar x, y: integer;\nbegin\n  x := 1;\n  y := 2;\nend.");
        AssertContainsSequence(rom, "a9 02 85 81");
    }

    [Test]
    public void Compile_ConstantAddition_EmitsFoldedConstant()
    {
        var rom = Compile("program Arithmetic;\nvar x: integer;\nbegin\n  x := 1 + 2;\nend.");
        AssertContainsSequence(rom, "a9 03 85 80");
    }

    [Test]
    public void Compile_Addition_FirstOperandIsLoaded()
    {
        var rom = Compile("program RegisterAllocation;\nvar x, y, z: Integer;\nbegin\n  x := 1;\n  y := 2;\n  z := x + y;\nend.");
        AssertContainsSequence(rom, "a9 01 85 80");
    }

    [Test]
    public void Compile_TiaRegisters_ColubkStore()
    {
        var rom = Compile("program HardwareRegisters;\nvar COLUBK, COLUPF, COLUP0, COLUP1: integer;\nbegin\n  COLUBK := 1;\n  COLUPF := 2;\n  COLUP0 := 3;\n  COLUP1 := 4;\nend.");
        AssertContainsSequence(rom, "a9 01 85 09");
    }

    [Test]
    public void Compile_TiaRegisters_ColupfStore()
    {
        var rom = Compile("program HardwareRegisters;\nvar COLUBK, COLUPF, COLUP0, COLUP1: integer;\nbegin\n  COLUBK := 1;\n  COLUPF := 2;\n  COLUP0 := 3;\n  COLUP1 := 4;\nend.");
        AssertContainsSequence(rom, "a9 02 85 08");
    }

    [Test]
    public void Compile_TiaRegisters_Colup0Store()
    {
        var rom = Compile("program HardwareRegisters;\nvar COLUBK, COLUPF, COLUP0, COLUP1: integer;\nbegin\n  COLUBK := 1;\n  COLUPF := 2;\n  COLUP0 := 3;\n  COLUP1 := 4;\nend.");
        AssertContainsSequence(rom, "a9 03 85 06");
    }

    [Test]
    public void Compile_TiaRegisters_Colup1Store()
    {
        var rom = Compile("program HardwareRegisters;\nvar COLUBK, COLUPF, COLUP0, COLUP1: integer;\nbegin\n  COLUBK := 1;\n  COLUPF := 2;\n  COLUP0 := 3;\n  COLUP1 := 4;\nend.");
        AssertContainsSequence(rom, "a9 04 85 07");
    }

    [Test]
    public void Compile_EmptyProgram_Emits4096ByteRom()
    {
        var rom = Compile("program ROMGeneration;\nbegin\nend.");
        Assert.That(rom.Length, Is.EqualTo(4096));
    }

    [Test]
    public void Compile_UnaryMinus_EmitsTwosComplementConstant()
    {
        var rom = Compile("program UnaryMinus;\nvar x: integer;\nbegin\n  x := -5;\nend.");
        AssertContainsSequence(rom, "a9 fb 85 80");
    }

    [Test]
    public void Compile_BitwiseAnd_UsesAndInstruction()
    {
        var rom = Compile("program BitwiseOps;\nvar x, y, z: Integer;\nbegin\n  y := 12;\n  z := 10;\n  x := y and z;\n  x := y or z;\n  x := not y;\nend.");
        AssertContainsSequence(rom, "a5 82 25 83 85 80"); // x takes two slots: not y is a 16-bit complement
    }

    [Test]
    public void Compile_BitwiseOr_UsesOraInstruction()
    {
        var rom = Compile("program BitwiseOps;\nvar x, y, z: Integer;\nbegin\n  y := 12;\n  z := 10;\n  x := y and z;\n  x := y or z;\n  x := not y;\nend.");
        AssertContainsSequence(rom, "a5 82 05 83 85 80"); // x takes two slots: not y is a 16-bit complement
    }

    [Test]
    public void Compile_BitwiseNot_UsesEorInstruction()
    {
        var rom = Compile("program BitwiseOps;\nvar x, y, z: Integer;\nbegin\n  y := 12;\n  z := 10;\n  x := y and z;\n  x := y or z;\n  x := not y;\nend.");
        AssertContainsSequence(rom, "a5 82 49 ff 85 80"); // x takes two slots: not y is a 16-bit complement
    }

    [Test]
    public void Compile_AndAsCondition_UsesAndInstruction()
    {
        var rom = Compile("program CondOps;\nvar a, b, x: Integer;\nbegin\n  a := 1;\n  b := 0;\n  x := 0;\n  if (a or b) then x := 1;\n  if (a and b) then x := 2;\n  if not a then x := 3;\nend.");
        AssertContainsSequence(rom, "a5 80 25 81");
    }

    [Test]
    public void Compile_ValueAbove255_StoresLowThenHighByte()
    {
        var rom = Compile("program Probe;\nvar x, y: Integer;\nbegin\n  x := 300;\n  y := x;\nend.");
        AssertContainsSequence(rom, "A9 2C 85 80 A9 01 85 81");
    }

    [Test]
    public void Compile_ValueAbove255_ReadBackCopiesBothBytes()
    {
        var rom = Compile("program Probe;\nvar x, y: Integer;\nbegin\n  x := 300;\n  y := x;\nend.");
        AssertContainsSequence(rom, "A5 80 85 82 A5 81 85 83");
    }

    [Test]
    public void Compile_AddAbove255_CarriesIntoHighByte()
    {
        var rom = Compile("program Probe;\nvar x, y, z: Integer;\nbegin\n  x := 300;\n  y := 500;\n  z := x + y;\nend.");
        AssertContainsSequence(rom, "A5 80 18 65 82 85 84 A5 81 65 83 85 85");
    }

    [Test]
    public void Compile_CompareAbove255AgainstZero_ChecksBothBytes()
    {
        var rom = Compile("program Probe;\nvar x, y: Integer;\nbegin\n  x := 256;\n  if x = 0 then\n    y := 1;\nend.");
        AssertContainsSequence(rom, "A9 00 85 80 A9 01 85 81 A5 80 C9 00 D0 0A A5 81 C9 00 D0 04 A9 01 85 82");
    }

    [Test]
    public void Compile_LessThanAbove255_ComparesHighByteFirst()
    {
        var rom = Compile("program Probe;\nvar x, y: Integer;\nbegin\n  x := 256;\n  if x < 1 then\n    y := 1;\nend.");
        // After storing 256 in both bytes, the signed less-than bias
        // adds 32768 to each operand into its own temp pair (adding
        // $8000 flips the sign bit), then the wide compare decides
        // high byte first and guards the then-arm assignment.
        AssertContainsSequence(rom, "A9 00 85 80 A9 01 85 81 A5 80 18 69 00 85 83 A5 81 69 80 85 84 A9 01 18 69 00 85 85 A9 00 69 80 85 86 A5 84 C5 86 D0 06 A5 83 C5 85 B0 06 B0 04 A9 01 85 82");
    }

    [Test]
    public void Compile_ArithmeticProgram_LoadsFirstConstant()
    {
        var rom = Compile("program Arithmetic;\nvar x, y, z: Integer;\nbegin\n  x := 5;\n  y := 3;\n  z := x + y;\n  z := x - y;\nend.");
        AssertContainsSequence(rom, "a9 05 85 80");
    }

    [Test]
    public void Compile_ComplexExpression_LoadsFirstConstant()
    {
        var rom = Compile("program Expressions;\nvar x, y, z: Integer;\nbegin\n  x := 5;\n  y := 3;\n  z := (x + y) * 2 - 1;\nend.");
        AssertContainsSequence(rom, "a9 05 85 80");
    }

    [Test]
    public void Compile_RepeatUntil_IncrementsWithImmediateAdd()
    {
        var rom = Compile("program RepeatUntil;\nvar x: Integer;\nbegin\n  x := 0;\n  repeat\n    x := x + 1;\n  until x = 3;\nend.");
        AssertContainsSequence(rom, "a5 80 18 69 01 85 80");
    }

    [Test]
    public void Compile_ZeroValue_LoadsZeroConstant()
    {
        var rom = Compile("program EdgeCases;\nvar x: Integer;\nbegin\n  x := 0;\n  if x = 0 then\n    x := 1;\nend.");
        AssertContainsSequence(rom, "a9 00 85 80");
    }

    [Test]
    public void Compile_CaseOf_ComparesSelectorAgainstFirstLabel()
    {
        var rom = Compile("program CaseOf;\nvar x: Integer;\nbegin\n  x := 2;\n  case x of\n    1: x := 10;\n    2: x := 20;\n    3: x := 30;\n  else\n    x := 40\n  end;\nend.");
        AssertContainsSequence(rom, "a5 80 c9 01 d0 07");
    }

    [Test]
    public void Compile_FunctionCallInExpression_LoadsArgument()
    {
        var rom = Compile("program Test;\nvar result: Integer;\nfunction Double(x: Integer): Integer;\nbegin\n  Double := x * 2;\nend;\nbegin\n  result := Double(5);\nend.");
        AssertContainsSequence(rom, "a9 05");
    }

    [Test]
    public void Compile_EmptyProgramBug009_Emits4096ByteRom()
    {
        var rom = Compile("program Bug009;\nbegin\nend.");
        Assert.That(rom.Length, Is.EqualTo(4096));
    }
}
