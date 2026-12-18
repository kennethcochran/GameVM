using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Hlir;
using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Core.IR.Transformers;
using GameVM.Compiler.Pascal;

namespace GameVM.Compiler.Core.Tests.IR;

/// <summary>
/// Executable spec for issue #86, "MLIR has its own types."
///
/// MLIR is the language-agnostic mid-level IR: a control-flow graph whose
/// instructions state what an operation means for the source program. LLIR is
/// the low-level virtual instruction set below it. The two stages therefore
/// need separate instruction vocabularies and separate kind encodings. In
/// particular, an MLIR stream must never carry an LLIR kind byte for the
/// backend to pass through by coincidence.
///
/// The required MLIR names below are semantic, not machine operations:
/// Add and Subtract state arithmetic on values; Compare relates two values
/// without naming processor flags; Constant materializes a literal value;
/// BranchOnEqual and BranchOnGreaterOrEqual state when the following Branch
/// is taken without naming a carry flag or a polarity-transition marker.
/// The numeric values remain the implementer's choice, provided no MLIR
/// instruction value equals an LLIR instruction value. Unknown is excluded
/// from that comparison in both enums because it is a sentinel, not an
/// instruction either stage may emit.
///
/// The secondary guard for this intent is specified in
/// MlirBoundaryAnalyzerSpecTests (GameVM.DevTools.Tests): a Roslyn analyzer
/// delivered in the same slice that flags MLIR code referencing LLIR types,
/// casts between the kind enums, and low-level vocabulary in MLIR kind
/// names, with the MLIR-to-LLIR lowering boundary exempt.
/// </summary>
[TestFixture]
public class MlirOwnTypesSpecTests
{
    private static readonly string[] RequiredSemanticKinds =
    {
        "Add",
        "Subtract",
        "Multiply",
        "BitwiseAnd",
        "BitwiseOr",
        "BitwiseNot",
        "Compare",
        "Constant",
        "BranchOnEqual",
        "BranchOnGreaterOrEqual",
    };

    private static readonly string[] ForbiddenMachineKinds =
    {
        "Transition",
        "Bcs",
        "Cmp",
        "Sub",
        "Load",
    };

    [Test]
    public void MlirVocabularyNamesSourceProgramOperations()
    {
        string[] mlirNames = Enum.GetNames<MlirInstructionKind>();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlirNames, Is.SupersetOf(RequiredSemanticKinds),
                "MLIR must name its arithmetic, comparison, constant, and branch-condition operations semantically");
            Assert.That(mlirNames.Intersect(ForbiddenMachineKinds), Is.Empty,
                "MLIR must not retain LLIR machine-operation names such as Transition, Bcs, Cmp, Sub, or Load");
        }
    }

    [Test]
    public void MlirAndLlirInstructionValuesDoNotOverlap()
    {
        HashSet<byte> mlirValues = InstructionValues<MlirInstructionKind>();
        HashSet<byte> llirValues = InstructionValues<LlirInstructionKind>();

        Assert.That(mlirValues.Intersect(llirValues), Is.Empty,
            "no MLIR instruction kind may alias an LLIR instruction kind value");
    }

    [TestCase('+', "Add")]
    [TestCase('-', "Subtract")]
    [TestCase('*', "Multiply")]
    [TestCase('&', "BitwiseAnd")]
    [TestCase('|', "BitwiseOr")]
    public void BinaryOperationUsesItsMlirKind(char op, string requiredKind)
    {
        InstList mlir = LowerBinaryAssignment(op);

        AssertMlirStream(mlir, requiredKind);
    }

    [TestCase('!', "BitwiseNot")]
    [TestCase('-', "Subtract")]
    public void UnaryOperationUsesItsMlirKind(char op, string requiredKind)
    {
        InstList mlir = LowerUnaryAssignment(op);

        AssertMlirStream(mlir, requiredKind);
    }

    [Test]
    public void ComparisonInValuePositionUsesCompareBranchOnEqualAndConstant()
    {
        InstList mlir = LowerBinaryAssignment('=');

        AssertMlirStream(mlir, "Compare", "BranchOnEqual", "Constant");
    }

    [Test]
    public void LessThanConditionUsesCompareAndBranchOnGreaterOrEqual()
    {
        InstList mlir = CompilePascal(
            "program Test;\n" +
            "var a, b, x: Integer;\n" +
            "begin\n" +
            "  if a < b then x := 1;\n" +
            "end.");

        AssertMlirStream(mlir, "Compare", "BranchOnGreaterOrEqual");
    }

    [Test]
    public void IdentifierConditionUsesCompareAndBranchOnEqual()
    {
        InstList mlir = CompilePascal(
            "program Test;\n" +
            "var a, x: Integer;\n" +
            "begin\n" +
            "  if a then x := 1;\n" +
            "end.");

        AssertMlirStream(mlir, "Compare", "BranchOnEqual");
    }

    [Test]
    public void CaseLabelTestUsesCompare()
    {
        InstList mlir = CompilePascal(
            "program Test;\n" +
            "var a, x: Integer;\n" +
            "begin\n" +
            "  case a of\n" +
            "    1: x := 10;\n" +
            "    2: x := 20;\n" +
            "  else\n" +
            "    x := 30\n" +
            "  end;\n" +
            "end.");

        AssertMlirStream(mlir, "Compare");
    }

    [Test]
    public void NopUsesAnMlirKindValue()
    {
        var pool = new StringPool();
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.Nop);

        InstList mlir = new HlirTreeToMlirTransformer(pool).Transform(builder.Build());

        AssertMlirStream(mlir, nameof(MlirInstructionKind.Nop));
    }

    private static HashSet<byte> InstructionValues<TKind>()
        where TKind : struct, Enum =>
        Enum.GetValues<TKind>()
            .Where(kind => !string.Equals(kind.ToString(), "Unknown", StringComparison.Ordinal))
            .Select(kind => Convert.ToByte(kind))
            .ToHashSet();

    private static void AssertMlirStream(InstList mlir, params string[] requiredKinds)
    {
        HashSet<byte> mlirValues = InstructionValues<MlirInstructionKind>();
        HashSet<byte> llirValues = InstructionValues<LlirInstructionKind>();
        byte[] streamKinds = Enumerable.Range(0, mlir.Count)
            .Select(mlir.GetKind)
            .ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(streamKinds.Distinct(), Is.SubsetOf(mlirValues),
                "every instruction in an MLIR stream must be a defined MLIR kind");
            Assert.That(streamKinds.Intersect(llirValues), Is.Empty,
                "an MLIR stream must not carry LLIR kind values");
            foreach (string requiredKind in requiredKinds)
            {
                Assert.That(Enum.TryParse(requiredKind, out MlirInstructionKind parsed), Is.True,
                    $"MLIR must define the semantic kind {requiredKind}");
                if (Enum.TryParse(requiredKind, out parsed))
                {
                    Assert.That(streamKinds, Does.Contain((byte)parsed),
                        $"the MLIR stream must contain {requiredKind}");
                }
            }
        }
    }

    private static InstList LowerBinaryAssignment(char op)
    {
        var pool = new StringPool();
        uint xOffset = pool.Intern("x");
        uint yOffset = pool.Intern("y");
        uint zOffset = pool.Intern("z");
        var builder = new HlirBuilder();
        int left = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int right = builder.Add((byte)HlirNodeKind.Identifier, 0, zOffset, HlirPayloadKind.PoolOffset);
        int binary = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)op, HlirPayloadKind.Immediate, left, right);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, binary);

        return new HlirTreeToMlirTransformer(pool).Transform(builder.Build());
    }

    private static InstList LowerUnaryAssignment(char op)
    {
        var pool = new StringPool();
        uint xOffset = pool.Intern("x");
        uint yOffset = pool.Intern("y");
        var builder = new HlirBuilder();
        int operand = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int unary = builder.Add((byte)HlirNodeKind.UnaryOp, 0, (uint)op, HlirPayloadKind.Immediate, operand);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, unary);

        return new HlirTreeToMlirTransformer(pool).Transform(builder.Build());
    }

    private static InstList CompilePascal(string source)
    {
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        Assert.That(parsed.Hlir.Count, Is.GreaterThan(0), "frontend must produce HLIR");

        return new HlirTreeToMlirTransformer(frontend.StringPool!).Transform(parsed.Hlir);
    }
}
