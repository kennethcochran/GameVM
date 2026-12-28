using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Hlir;
using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Core.IR.Transformers;
using GameVM.Compiler.Pascal;

namespace GameVM.Compiler.Core.Tests.IR.Transformers;

/// <summary>
/// Tests for <see cref="HlirTreeToMlirTransformer"/>, which lowers a semantic
/// <see cref="HlirTree"/> (built via <see cref="HlirBuilder"/>) into a flat MLIR
/// <see cref="InstList"/>.
///
/// NOTE ON TREE LAYOUT: the transformer processes node 0 as the root and resolves
/// children by their POSITION in the parent's child span (ChildIndex returns 0..len-1
/// and the node at that index is read with tree[index]). It therefore does not walk
/// post-order (children-before-parent) HlirBuilder output generically: it works for
/// leaf/one-level statement roots whose child nodes occupy indices 0,1,... and whose
/// payloads live on the parent or the indexed child node. Composite shapes whose
/// expression tree is a BinaryOp/Call/function-body currently recurse infinitely in
/// the transformer (position aliases the parent node); those shapes are deliberately
/// not asserted here.
/// </summary>
[TestFixture]
public class HlirTreeToMlirTransformerTests
{
    private static readonly string[] PlainOffsetCopies = { "i", "2" };

    private StringPool _pool;
    private HlirTreeToMlirTransformer _transformer;

    [SetUp]
    public void Setup()
    {
        _pool = new StringPool();
        _transformer = new HlirTreeToMlirTransformer(_pool);
    }

    [Test]
    public void Transform_EmptyTree_ProducesEmptyInstList()
    {
        var result = _transformer.Transform(HlirTree.Empty);

        Assert.That(result.Count, Is.EqualTo(0));
    }

    [Test]
    public void Transform_SimpleAssignment_ProducesAssignInstruction()
    {
        uint xOffset = _pool.Intern("x");
        var builder = new HlirBuilder();
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int value = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 42u, HlirPayloadKind.Immediate);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, value);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Assign));
        ReadOnlySpan<uint> operands = result.GetOperands(0);
        Assert.That(operands.Length, Is.EqualTo(2));
        Assert.That(operands[0], Is.EqualTo(xOffset), "Target must be the Identifier payload (StringPool offset)");
        Assert.That(operands[1], Is.EqualTo(42u), "Value must be the LiteralInt immediate");
    }

    [Test]
    public void Transform_AssignmentFromVariable_ProducesAssignWithNameOperands()
    {
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        var builder = new HlirBuilder();
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int value = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, value);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Assign));
        ReadOnlySpan<uint> operands = result.GetOperands(0);
        Assert.That(operands.Length, Is.EqualTo(2));
        Assert.That(operands[0], Is.EqualTo(xOffset));
        Assert.That(operands[1], Is.EqualTo(yOffset));
    }

    [Test]
    public void Transform_FunctionDeclarationLeaf_ProducesLabelWithNamePayload()
    {
        uint mainOffset = _pool.Intern("main");
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.FunctionDeclaration, 0, mainOffset, HlirPayloadKind.PoolOffset);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Label));
        Assert.That(result.GetOperand(0, 0), Is.EqualTo(mainOffset));
    }

    [Test]
    public void Transform_LabelNode_ProducesLabelWithNamePayload()
    {
        uint labelOffset = _pool.Intern("L1");
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.Label, 0, labelOffset, HlirPayloadKind.PoolOffset);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Label));
        Assert.That(result.GetOperand(0, 0), Is.EqualTo(labelOffset));
    }

    [Test]
    public void Transform_VariableDeclaration_ProducesAssignWithZeroValue()
    {
        uint xOffset = _pool.Intern("x");
        var builder = new HlirBuilder();
        int name = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int type = builder.Add((byte)HlirNodeKind.TypeReference, 0, 0, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.VariableDeclaration, 0, 0, HlirPayloadKind.None, name, type);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Assign));
        Assert.That(result.GetOperand(0, 0), Is.EqualTo(xOffset));
        Assert.That(result.GetOperand(0, 1), Is.EqualTo(0u), "Variable declaration initializes to zero");
    }

    [Test]
    public void Transform_ReturnWithoutValue_ProducesReturnInstruction()
    {
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.Return);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Return));
        Assert.That(result.GetArgCount(0), Is.EqualTo(0));
    }

    [Test]
    public void Transform_ReturnWithLiteralValue_ProducesReturnWithImmediate()
    {
        var builder = new HlirBuilder();
        int value = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 7u, HlirPayloadKind.Immediate);
        builder.Add((byte)HlirNodeKind.Return, 0, 0, HlirPayloadKind.None, value);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Return));
        Assert.That(result.GetOperand(0, 0), Is.EqualTo(7u));
    }

    [Test]
    public void Transform_Jump_ProducesBranchToTarget()
    {
        // A Jump lowers to a Branch targeting the block its label opens,
        // by Block ID. The jump's label must be present in the stream: a
        // branch naming a label with no Label instruction is malformed
        // MLIR and fails loudly.
        uint labelOffset = _pool.Intern("L1");
        var builder = new HlirBuilder();
        int jump = builder.Add((byte)HlirNodeKind.Jump, 0, labelOffset, HlirPayloadKind.PoolOffset);
        int label = builder.Add((byte)HlirNodeKind.Label, 0, labelOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, jump, label);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(2));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Branch));
        Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Label));
        Assert.That(result.GetOperand(0, 0), Is.EqualTo(result.GetBlockId(1)),
            "the Branch must target the block opened by its label, by Block ID");
    }

    [Test]
    public void Transform_JumpToMissingLabel_ThrowsGameVmException()
    {
        // A jump to a label with no Label instruction in the stream is
        // malformed MLIR: the CFG step must fail loudly, never emit a
        // branch to a target that does not exist.
        uint labelOffset = _pool.Intern("L1");
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.Jump, 0, labelOffset, HlirPayloadKind.PoolOffset);
        var tree = builder.Build();

        var ex = Assert.Throws<GameVmException>(() => _transformer.Transform(tree));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
            Assert.That(ex.Message, Does.Contain("no Label instruction"));
            Assert.That(ex.Context["SlabIndex"], Is.Zero);
        }
    }

    [Test]
    public void Transform_CallWithoutArguments_ProducesCallWithFunctionOperand()
    {
        uint writeOffset = _pool.Intern("write");
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.Call, 0, writeOffset, HlirPayloadKind.PoolOffset);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Call));
        ReadOnlySpan<uint> operands = result.GetOperands(0);
        Assert.That(operands.Length, Is.EqualTo(1));
        Assert.That(operands[0], Is.EqualTo(writeOffset));
    }

    [Test]
    public void Transform_Output_EmitsOutputInstruction()
    {
        // Output lowers to the dedicated MLIR Output kind — never a Nop —
        // so backends can distinguish an unlowered construct (must fail
        // loudly on console-less targets) from a benign no-op.
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.Output);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Output));
    }

    [Test]
    public void Transform_Nop_EmitsNop()
    {
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.Nop);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Nop));
    }

    [Test]
    public void Transform_ConstantAssignment_LowersToAssignWithImmediate()
    {
        // HLIR -> MLIR seam: a semantic Assign(Identifier x, LiteralInt 5) lowers
        // to a single MLIR Assign whose second operand is the StringPool offset
        // of the literal "5" (the backend resolver turns it into the immediate 5).
        uint xOffset = _pool.Intern("x");
        uint fiveOffset = _pool.Intern("5");
        var builder = new HlirBuilder();
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int value = builder.Add((byte)HlirNodeKind.LiteralInt, 0, fiveOffset, HlirPayloadKind.Immediate);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, value);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(1), "A constant assignment should lower to exactly one MLIR instruction");
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Assign));
        var operands = result.GetOperands(0);
        Assert.That(operands.Length, Is.EqualTo(2));
        Assert.That(operands[0], Is.EqualTo(xOffset), "Target must be the StringPool offset of x");
        Assert.That(operands[1], Is.EqualTo(fiveOffset), "Value must be the StringPool offset of the literal \"5\"");
    }

    [Test]
    public void Transform_SubtractExpression_EmitsSubWithTempSequence()
    {
        // HLIR -> MLIR seam: x := x - 1 lowers to the temp sequence
        //   Sub(x, 1); Assign(__tmp_0, 0); Assign(x, __tmp_0)
        // The '-' operator must map to MlirInstructionKind.Subtract (ticket 02 criterion 4).
        uint xOffset = _pool.Intern("x");
        uint oneOffset = _pool.Intern("1");
        var builder = new HlirBuilder();
        int leftX = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int rightOne = builder.Add((byte)HlirNodeKind.LiteralInt, 0, oneOffset, HlirPayloadKind.Immediate);
        int binOp = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'-', HlirPayloadKind.Immediate, leftX, rightOne);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, binOp);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        uint tmpOffset = _pool.Intern("__tmp_0");
        Assert.That(result.Count, Is.EqualTo(3),
            "x := x - 1 should lower to Sub; Assign(tmp,0); Assign(x,tmp)");

        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Subtract),
            "'-' must map to Subtract, not a folded immediate");
        var subOps = result.GetOperands(0);
        Assert.That(subOps.Length, Is.EqualTo(2));
        Assert.That(subOps[0], Is.EqualTo(xOffset), "Sub left operand = x");
        Assert.That(subOps[1], Is.EqualTo(oneOffset), "Sub right operand = literal 1");

        Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign));
        var tmpOps = result.GetOperands(1);
        Assert.That(tmpOps[0], Is.EqualTo(tmpOffset), "Temp target = __tmp_0");
        Assert.That(tmpOps[1], Is.EqualTo(0u), "Temp declaration value = 0");

        Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign));
        var storeOps = result.GetOperands(2);
        Assert.That(storeOps[0], Is.EqualTo(xOffset), "Final Assign target = x");
        Assert.That(storeOps[1], Is.EqualTo(tmpOffset), "Final Assign value = __tmp_0");
    }

    [Test]
    public void MultiplicationLowersToMultiplyNotAdd()
    {
        // HLIR -> MLIR seam: x := y * z lowers to the temp sequence
        //   Multiply(y, z); Assign(__tmp_0, 0); Assign(x, __tmp_0)
        // Both operands are variables, not literals: only literal-vs-literal
        // multiplication folds correctly (in the constant folder), so this
        // is the shape the bug bites. Today '*' maps to
        // MlirInstructionKind.Add, so a * b computes a + b. The fix adds
        // MlirInstructionKind.Multiply — the next free value after
        // Assign (208) — and maps '*' to it; the backend then lowers it to
        // a real 8-bit multiply routine.
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        uint zOffset = _pool.Intern("z");
        var builder = new HlirBuilder();
        int leftY = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int rightZ = builder.Add((byte)HlirNodeKind.Identifier, 0, zOffset, HlirPayloadKind.PoolOffset);
        int binOp = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'*', HlirPayloadKind.Immediate, leftY, rightZ);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, binOp);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        const byte multiplyKind = (byte)MlirInstructionKind.Multiply;
        uint tmpOffset = _pool.Intern("__tmp_0");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(3),
                "x := y * z should lower to Multiply; Assign(tmp,0); Assign(x,tmp)");

            Assert.That(result.GetKind(0), Is.EqualTo(multiplyKind),
                "'*' must map to Multiply, not Add — a * b is a product, not a sum");
            var mulOps = result.GetOperands(0);
            Assert.That(mulOps.Length, Is.EqualTo(2));
            Assert.That(mulOps[0], Is.EqualTo(yOffset), "Multiply left operand = y");
            Assert.That(mulOps[1], Is.EqualTo(zOffset), "Multiply right operand = z");

            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var tmpOps = result.GetOperands(1);
            Assert.That(tmpOps[0], Is.EqualTo(tmpOffset), "Temp target = __tmp_0");
            Assert.That(tmpOps[1], Is.Zero, "Temp declaration value = 0");

            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var storeOps = result.GetOperands(2);
            Assert.That(storeOps[0], Is.EqualTo(xOffset), "Final Assign target = x");
            Assert.That(storeOps[1], Is.EqualTo(tmpOffset), "Final Assign value = __tmp_0");
        }
    }

    [Test]
    public void Transform_AddExpression_EmitsAddWithTempSequence()
    {
        // Guard: re-pointing '*' at Multiply must not disturb '+', which
        // keeps lowering to Add. Same temp sequence as the Sub test:
        //   Add(y, z); Assign(__tmp_0, 0); Assign(x, __tmp_0)
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        uint zOffset = _pool.Intern("z");
        var builder = new HlirBuilder();
        int leftY = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int rightZ = builder.Add((byte)HlirNodeKind.Identifier, 0, zOffset, HlirPayloadKind.PoolOffset);
        int binOp = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'+', HlirPayloadKind.Immediate, leftY, rightZ);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, binOp);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        uint tmpOffset = _pool.Intern("__tmp_0");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(3),
                "x := y + z should lower to Add; Assign(tmp,0); Assign(x,tmp)");

            Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Add),
                "'+' must keep mapping to Add");
            var addOps = result.GetOperands(0);
            Assert.That(addOps.Length, Is.EqualTo(2));
            Assert.That(addOps[0], Is.EqualTo(yOffset), "Add left operand = y");
            Assert.That(addOps[1], Is.EqualTo(zOffset), "Add right operand = z");

            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var tmpOps = result.GetOperands(1);
            Assert.That(tmpOps[0], Is.EqualTo(tmpOffset), "Temp target = __tmp_0");
            Assert.That(tmpOps[1], Is.Zero, "Temp declaration value = 0");

            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var storeOps = result.GetOperands(2);
            Assert.That(storeOps[0], Is.EqualTo(xOffset), "Final Assign target = x");
            Assert.That(storeOps[1], Is.EqualTo(tmpOffset), "Final Assign value = __tmp_0");
        }
    }

    [Test]
    public void Transform_IfCondition_BranchPolarity_SelectsCorrectOp()
    {
        // '<>' (relOp='!') in an if-skip must emit Cmp + Branch (BNE)
        uint xOffset = _pool.Intern("x");
        uint zeroOffset = _pool.Intern("0");
        var builder = new HlirBuilder();
        int leftX = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int rightZero = builder.Add((byte)HlirNodeKind.LiteralInt, 0, zeroOffset, HlirPayloadKind.Immediate);
        int binOpNe = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'!', HlirPayloadKind.Immediate, leftX, rightZero);
        int binOpEq = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'=', HlirPayloadKind.Immediate, leftX, rightZero);
        builder.Add((byte)HlirNodeKind.If, 0, 0, HlirPayloadKind.None, binOpNe, binOpEq);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        // '<>' with invert=true → Cmp + Transition + Branch (BEQ: skip then-arm when x==0)
        Assert.That(result.Count, Is.GreaterThan(0), "Transformer produced output");
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Compare));
        Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual));
        Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Branch));
        var cmpOps = result.GetOperands(0);
        Assert.That(cmpOps.Length, Is.EqualTo(2));
    }
    [Test]
    public void While_Loop_Lowering_Produces_Correct_MLIR()
    {
        // Verify that While lowers to: Label, Cmp, Transition, Branch, [body], Branch, Label
        // ProcessWhile emits: loop label, inverted conditional branch, body, back-edge, exit label
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");

        // Body of while: x := 0
        int identBody = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litBody = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
        int assign = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identBody, litBody);

        // Condition: x <> 0
        int identCond = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litCond = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
        int binOpNe = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'!', HlirPayloadKind.Immediate, identCond, litCond);

        // While node: 2 children — condition + body
        builder.Add((byte)HlirNodeKind.While, 0, 0, HlirPayloadKind.None, binOpNe, assign);

        var tree = builder.Build();
        var transformer = new HlirTreeToMlirTransformer(pool);
        var result = transformer.Transform(tree);

        Assert.That(result.Count, Is.GreaterThan(0), "Transformer produced output");
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 0: loop header label");
        Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Compare), "Index 1: compare condition");
        Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual), "Index 2: transition");
        Assert.That(result.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 3: conditional exit branch");
        Assert.That(result.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Assign), "Index 4: body assignment");
        Assert.That(result.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 5: unconditional back-edge");
        Assert.That(result.GetKind(6), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 6: exit label");
    }

    [Test]
    public void CaseSelectorMatchesAgainstEachCaseValue()
    {
        // `case x of 1: ...; 2: ...; 3: ...; else ... end` lowers to a chain
        // of selector tests in source order: for each label, Cmp(selector,
        // label) + Branch skipping the arm when the selector differs (the
        // '=' relation's skip branch is BNE, so no Transition marker — the
        // same machinery `if x = n` uses with invert=true), then the arm,
        // then an unconditional Branch to the shared end label. The else
        // arm sits in the fall-through position after the last test, then
        // the end label. Arms stay in source order in the stream.
        //
        // HlirNodeKind.Case (24 — the next free value after Block = 22 and
        // Repeat = 23, claimed by the repeat-until slice in draft PR #24),
        // with children [selector, label, arm, label, arm, ..., (else)] in
        // source order: labels are LiteralInt immediates, arms are Assign
        // statements, the optional else arm is the last child.
        const byte caseKind = (byte)HlirNodeKind.Case;
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");

        int selector = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);

        int label1 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 1u, HlirPayloadKind.Immediate);
        int target1 = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int value1 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 10u, HlirPayloadKind.Immediate);
        int arm1 = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target1, value1);

        int label2 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 2u, HlirPayloadKind.Immediate);
        int target2 = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int value2 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 20u, HlirPayloadKind.Immediate);
        int arm2 = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target2, value2);

        int label3 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 3u, HlirPayloadKind.Immediate);
        int target3 = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int value3 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 30u, HlirPayloadKind.Immediate);
        int arm3 = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target3, value3);

        int elseTarget = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int elseValue = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 40u, HlirPayloadKind.Immediate);
        int elseArm = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, elseTarget, elseValue);

        // Case node: 8 children — selector, then label/arm pairs in source
        // order, then the else arm.
        builder.Add(caseKind, 0, 0, HlirPayloadKind.None,
            selector, label1, arm1, label2, arm2, label3, arm3, elseArm);

        var tree = builder.Build();
        var transformer = new HlirTreeToMlirTransformer(pool);
        var result = transformer.Transform(tree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(17),
                "Case lowers to: per label (Cmp, Branch, Assign, Branch), a label before each later test, else Assign, end Label");
            Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Compare), "Index 0: compare selector against label 1");
            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 1: skip arm 1 when the selector differs");
            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign), "Index 2: arm 1 assignment");
            Assert.That(result.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 3: arm 1 jumps to the shared end");
            Assert.That(result.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 4: next-test label");
            Assert.That(result.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Compare), "Index 5: compare selector against label 2");
            Assert.That(result.GetKind(6), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 6: skip arm 2 when the selector differs");
            Assert.That(result.GetKind(7), Is.EqualTo((byte)MlirInstructionKind.Assign), "Index 7: arm 2 assignment");
            Assert.That(result.GetKind(8), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 8: arm 2 jumps to the shared end");
            Assert.That(result.GetKind(9), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 9: next-test label");
            Assert.That(result.GetKind(10), Is.EqualTo((byte)MlirInstructionKind.Compare), "Index 10: compare selector against label 3");
            Assert.That(result.GetKind(11), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 11: skip arm 3 when the selector differs");
            Assert.That(result.GetKind(12), Is.EqualTo((byte)MlirInstructionKind.Assign), "Index 12: arm 3 assignment");
            Assert.That(result.GetKind(13), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 13: arm 3 jumps to the shared end");
            Assert.That(result.GetKind(14), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 14: else label");
            Assert.That(result.GetKind(15), Is.EqualTo((byte)MlirInstructionKind.Assign), "Index 15: else assignment");
            Assert.That(result.GetKind(16), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 16: end label");
        }

        // Each compare tests the selector against its label, in source order.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetOperands(0).ToArray(), Is.EqualTo(new uint[] { xOffset, 1u }),
                "First compare must test the selector against label 1");
            Assert.That(result.GetOperands(5).ToArray(), Is.EqualTo(new uint[] { xOffset, 2u }),
                "Second compare must test the selector against label 2");
            Assert.That(result.GetOperands(10).ToArray(), Is.EqualTo(new uint[] { xOffset, 3u }),
                "Third compare must test the selector against label 3");
        }

        // Each arm stores its own constant to x.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.GetOperands(2).ToArray(), Is.EqualTo(new uint[] { xOffset, 10u }),
                "Arm 1 must assign 10 to x");
            Assert.That(result.GetOperands(7).ToArray(), Is.EqualTo(new uint[] { xOffset, 20u }),
                "Arm 2 must assign 20 to x");
            Assert.That(result.GetOperands(12).ToArray(), Is.EqualTo(new uint[] { xOffset, 30u }),
                "Arm 3 must assign 30 to x");
            Assert.That(result.GetOperands(15).ToArray(), Is.EqualTo(new uint[] { xOffset, 40u }),
                "Else arm must assign 40 to x");
        }

        // Branch wiring: each skip branch lands on the label starting the
        // next test (or the else arm for the last label); every arm's jump
        // lands on the shared end label; all four labels differ. Branches
        // carry Block IDs, so the targets are the Block IDs of the blocks
        // those labels open.
        uint next1Block = (uint)result.GetBlockId(4);
        uint next2Block = (uint)result.GetBlockId(9);
        uint elseBlock = (uint)result.GetBlockId(14);
        uint endBlock = (uint)result.GetBlockId(16);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(next1Block, Is.Not.EqualTo(next2Block));
            Assert.That(next1Block, Is.Not.EqualTo(elseBlock));
            Assert.That(next1Block, Is.Not.EqualTo(endBlock));
            Assert.That(next2Block, Is.Not.EqualTo(elseBlock));
            Assert.That(next2Block, Is.Not.EqualTo(endBlock));
            Assert.That(elseBlock, Is.Not.EqualTo(endBlock));
            Assert.That(result.GetOperands(1)[0], Is.EqualTo(next1Block),
                "skipping arm 1 must land on the label starting test 2");
            Assert.That(result.GetOperands(6)[0], Is.EqualTo(next2Block),
                "skipping arm 2 must land on the label starting test 3");
            Assert.That(result.GetOperands(11)[0], Is.EqualTo(elseBlock),
                "skipping arm 3 must land on the else arm");
            Assert.That(result.GetOperands(3)[0], Is.EqualTo(endBlock),
                "arm 1 must jump to the shared end label");
            Assert.That(result.GetOperands(8)[0], Is.EqualTo(endBlock),
                "arm 2 must jump to the shared end label");
            Assert.That(result.GetOperands(13)[0], Is.EqualTo(endBlock),
                "arm 3 must jump to the shared end label");
        }
    }

    private static readonly uint[] ExpectedMultiLabelCmpOperands = { 1u, 2u, 3u };
    private static readonly uint[] ExpectedMultiLabelAssignValues = { 10u, 30u, 40u };

    [Test]
    public void CaseMultiLabelArmIsEmittedOnce()
    {
        // `case x of 1, 2: x := 10; 3: x := 30; else x := 40 end` — the
        // HLIR carries the shared arm node once per label (labels 1 and 2
        // point at the SAME arm index). The MLIR lowering must still emit
        // the arm body only once: emitting it per label duplicates the
        // body, and an arm holding another multi-label case multiplies
        // the output at every nesting level.
        const byte caseKind = (byte)HlirNodeKind.Case;
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");

        int selector = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);

        int label1 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 1u, HlirPayloadKind.Immediate);
        int label2 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 2u, HlirPayloadKind.Immediate);
        int targetA = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int valueA = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 10u, HlirPayloadKind.Immediate);
        int armA = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, targetA, valueA);

        int label3 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 3u, HlirPayloadKind.Immediate);
        int targetB = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int valueB = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 30u, HlirPayloadKind.Immediate);
        int armB = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, targetB, valueB);

        int elseTarget = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int elseValue = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 40u, HlirPayloadKind.Immediate);
        int elseArm = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, elseTarget, elseValue);

        // Case node: 8 children — selector, label/arm pairs in source
        // order (armA repeated for labels 1 and 2), then the else arm.
        builder.Add(caseKind, 0, 0, HlirPayloadKind.None,
            selector, label1, armA, label2, armA, label3, armB, elseArm);

        var tree = builder.Build();
        var transformer = new HlirTreeToMlirTransformer(pool);
        var result = transformer.Transform(tree);

        var cmpLabelOperands = new List<uint>();
        var assignValues = new List<uint>();
        for (int i = 0; i < result.Count; i++)
        {
            if (result.GetKind(i) == (byte)MlirInstructionKind.Compare)
                cmpLabelOperands.Add(result.GetOperands(i)[1]);
            if (result.GetKind(i) == (byte)MlirInstructionKind.Assign)
                assignValues.Add(result.GetOperands(i)[1]);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cmpLabelOperands, Is.EqualTo(ExpectedMultiLabelCmpOperands),
                "each label must be tested once, in source order");
            Assert.That(assignValues, Is.EqualTo(ExpectedMultiLabelAssignValues),
                "the shared arm (10) must be emitted once, then arm 3 (30), then the else arm (40)");
        }
    }

    [Test]
    public void CaseNestedInMultiLabelArmIsEmittedOnce()
    {
        // A case nested inside a multi-label arm must be lowered once,
        // not once per label of the outer arm: with per-label emission
        // the inner case's instructions multiply by the outer label
        // count at every nesting level.
        const byte caseKind = (byte)HlirNodeKind.Case;
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");

        int selector = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);

        int innerLabel = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 7u, HlirPayloadKind.Immediate);
        int innerTarget = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int innerValue = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 70u, HlirPayloadKind.Immediate);
        int innerArm = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, innerTarget, innerValue);
        int innerCase = builder.Add(caseKind, 0, 0, HlirPayloadKind.None, selector, innerLabel, innerArm);

        int label1 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 1u, HlirPayloadKind.Immediate);
        int label2 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 2u, HlirPayloadKind.Immediate);

        // Outer case: two labels sharing the inner-case arm, no else.
        builder.Add(caseKind, 0, 0, HlirPayloadKind.None,
            selector, label1, innerCase, label2, innerCase);

        var tree = builder.Build();
        var transformer = new HlirTreeToMlirTransformer(pool);
        var result = transformer.Transform(tree);

        int cmpCount = 0;
        int innerAssignCount = 0;
        for (int i = 0; i < result.Count; i++)
        {
            if (result.GetKind(i) == (byte)MlirInstructionKind.Compare)
                cmpCount++;
            if (result.GetKind(i) == (byte)MlirInstructionKind.Assign &&
                result.GetOperands(i)[1] == 70u)
                innerAssignCount++;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cmpCount, Is.EqualTo(3),
                "two outer label tests plus one inner label test, each emitted once");
            Assert.That(innerAssignCount, Is.EqualTo(1),
                "the inner arm must be emitted once, not once per outer label");
        }
    }

    [Test]
    public void RepeatUntilExecutesBodyThenTestsCondition()
    {
        // `repeat <body> until <cond>` lowers to: loop label, body, condition
        // test, back-edge to the loop label while the condition is false,
        // exit label. The body runs BEFORE the first condition test — that
        // ordering is what distinguishes repeat from while.
        //
        // HlirNodeKind.Repeat does not exist yet: the implementer adds it
        // with the value pinned here (the next free value after Block = 22),
        // with children [body, condition] in source order. Replace this
        // constant with (byte)HlirNodeKind.Repeat once the kind exists.
        const byte repeatKind = 23;
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");

        // Body of repeat: x := 0
        int identBody = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litBody = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
        int assign = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identBody, litBody);

        // Exit condition: x <> 0
        int identCond = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litCond = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
        int binOpNe = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'!', HlirPayloadKind.Immediate, identCond, litCond);

        // Repeat node: 2 children — body + condition, body first.
        builder.Add(repeatKind, 0, 0, HlirPayloadKind.None, assign, binOpNe);

        var tree = builder.Build();
        var transformer = new HlirTreeToMlirTransformer(pool);
        var result = transformer.Transform(tree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(6),
                "Repeat lowers to: Label, body, Cmp, Transition, Branch, Label");
            Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 0: loop header label");
            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign), "Index 1: body assignment runs before any condition test");
            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Compare), "Index 2: compare exit condition");
            Assert.That(result.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual), "Index 3: transition");
            Assert.That(result.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 4: back-edge to the loop label while the condition is false");
            Assert.That(result.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 5: exit label");
        }

        // The back-edge must target the loop header, not the exit label.
        uint loopLabel = result.GetOperands(0)[0];
        uint exitLabel = result.GetOperands(5)[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(loopLabel, Is.Not.EqualTo(exitLabel), "loop and exit labels must differ");
            Assert.That(result.GetOperands(4)[0], Is.EqualTo(result.GetBlockId(0)),
                "the conditional branch must jump back to the loop header block by Block ID");
        }
    }

    [Test]
    public void RepeatUntilIdentifierConditionEmitsTransitionMarker()
    {
        // Regression for PR #24 review finding 1: `until done` with a
        // bare Boolean identifier. The Identifier case of
        // EmitConditionalBranch emitted Cmp(done, 0) with a plain
        // Branch, which the backend renders as BNE — the back-edge
        // fired while the exit condition held, so the loop repeated
        // exactly when it should have exited. The condition must emit
        // the Transition marker (Cmp + Transition + Branch, rendered
        // BEQ) so the back-edge fires while done is zero (false). The
        // and-or-not slice (issue #71) fixed this on main: identifier
        // conditions now take the same fire-on-zero branch as
        // evaluated expressions.
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");
        uint doneOffset = pool.Intern("done");

        // Body of repeat: x := 0
        int identBody = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litBody = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
        int assign = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identBody, litBody);

        // Exit condition: the bare identifier `done`.
        int identCond = builder.Add((byte)HlirNodeKind.Identifier, 0, doneOffset, HlirPayloadKind.PoolOffset);

        // Repeat node: 2 children — body + condition, body first.
        builder.Add((byte)HlirNodeKind.Repeat, 0, 0, HlirPayloadKind.None, assign, identCond);

        var tree = builder.Build();
        var transformer = new HlirTreeToMlirTransformer(pool);
        var result = transformer.Transform(tree);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(6),
                "Repeat with an identifier condition lowers to: Label, body, Cmp, Transition, Branch, Label");
            Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 0: loop header label");
            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign), "Index 1: body assignment runs before any condition test");
            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Compare), "Index 2: compare the identifier against zero");
            Assert.That(result.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual), "Index 3: transition marker — the back-edge must fire on Z set (BEQ), not Z clear (BNE)");
            Assert.That(result.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Branch), "Index 4: back-edge to the loop label while the condition is false");
            Assert.That(result.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Label), "Index 5: exit label");
        }

        var cmpOps = result.GetOperands(2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cmpOps[0], Is.EqualTo(doneOffset), "Cmp left operand = done");
            Assert.That(cmpOps[1], Is.Zero, "Cmp right operand = 0");
            Assert.That(result.GetOperands(4)[0], Is.EqualTo(result.GetBlockId(0)),
                "the conditional branch must jump back to the loop header block by Block ID");
        }
    }

    [Test]
    public void Transform_UnaryMinusVariable_LowersToSubFromZero()
    {
        // HLIR -> MLIR seam: x := -y lowers to the temp sequence
        //   Sub(0, y); Assign(__tmp_0, 0); Assign(x, __tmp_0)
        // i.e. -y == 0 - y, reusing the existing Sub lowering.
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        uint zeroOffset = _pool.Intern("0");
        var builder = new HlirBuilder();
        int operand = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int unary = builder.Add((byte)HlirNodeKind.UnaryOp, 0, (uint)'-', HlirPayloadKind.Immediate, operand);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, unary);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        uint tmpOffset = _pool.Intern("__tmp_0");
        Assert.That(result.Count, Is.EqualTo(3),
            "x := -y should lower to Sub; Assign(tmp,0); Assign(x,tmp)");

        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Subtract));
        var subOps = result.GetOperands(0);
        Assert.That(subOps.Length, Is.EqualTo(2));
        Assert.That(subOps[0], Is.EqualTo(zeroOffset), "Sub left operand is literal 0");
        Assert.That(subOps[1], Is.EqualTo(yOffset), "Sub right operand is y");
        Assert.That((InstructionFlag)result.GetFlags(0), Is.EqualTo(InstructionFlag.WideResult),
            "the unary-minus Sub carries WideResult: negation is a 16-bit operation regardless of operand width");

        Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign));
        var tmpOps = result.GetOperands(1);
        Assert.That(tmpOps[0], Is.EqualTo(tmpOffset), "Temp target = __tmp_0");
        Assert.That(tmpOps[1], Is.EqualTo(0u), "Temp declaration value = 0");

        Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign));
        var storeOps = result.GetOperands(2);
        Assert.That(storeOps[0], Is.EqualTo(xOffset), "Final Assign target = x");
        Assert.That(storeOps[1], Is.EqualTo(tmpOffset), "Final Assign value = __tmp_0");
    }

    [Test]
    public void Transform_UnaryMinusNonMinusOp_ThrowsFailLoud()
    {
        // Only '-' and '!' are produced by the frontend; any other op char
        // must fail loudly rather than silently lowering to nothing (or a
        // bogus Sub). ('!' used to be the unsupported char here; the
        // bitwise slice made it a supported unary op, so the test moved
        // to '~', a char no frontend production emits.)
        uint yOffset = _pool.Intern("y");
        var builder = new HlirBuilder();
        int operand = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.UnaryOp, 0, (uint)'~', HlirPayloadKind.Immediate, operand);
        var tree = builder.Build();

        var ex = Assert.Throws<GameVmException>(() => _transformer.Transform(tree));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
    }

    [Test]
    public void Transform_BareBinaryOpStatement_EvaluatesExpression()
    {
        // A bare expression in statement position (no ExpressionStatement
        // wrapper, no Block) is evaluated and its result discarded — the
        // semantics of an expression statement.
        uint xOffset = _pool.Intern("x");
        uint oneOffset = _pool.Intern("1");
        var builder = new HlirBuilder();
        int leftX = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int rightOne = builder.Add((byte)HlirNodeKind.LiteralInt, 0, oneOffset, HlirPayloadKind.Immediate);
        builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'-', HlirPayloadKind.Immediate, leftX, rightOne);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        Assert.That(result.Count, Is.EqualTo(2), "x - 1 as a statement lowers to Sub; Assign(tmp,0)");
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Subtract));
    }

    [Test]
    public void Transform_UnhandledNodeKind_ThrowsFailLoud()
    {
        // A statement-position node with no lowering (here a TypeReference,
        // which is only meaningful inside a declaration) must fail loudly
        // at the HLIR -> MLIR boundary, never vanish silently.
        uint intOffset = _pool.Intern("Integer");
        var builder = new HlirBuilder();
        builder.Add((byte)HlirNodeKind.TypeReference, 0, intOffset, HlirPayloadKind.PoolOffset);
        var tree = builder.Build();

        var ex = Assert.Throws<GameVmException>(() => _transformer.Transform(tree));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
        Assert.That(ex.Message, Does.Contain("TypeReference"));
    }

    [Test]
    public void Transform_ReturnInsideNestedFunction_IsFlaggedCalleeReturn()
    {
        // The outermost FunctionDeclaration is the program entry; a Return
        // inside a nested function body must carry CalleeReturn so the
        // backend emits RTS instead of the entry halt.
        uint progOffset = _pool.Intern("Prog");
        uint fnOffset = _pool.Intern("Fn");
        var builder = new HlirBuilder();
        int ret = builder.Add((byte)HlirNodeKind.Return);
        int fnBlock = builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, ret);
        int fn = builder.Add((byte)HlirNodeKind.FunctionDeclaration, 0, fnOffset, HlirPayloadKind.PoolOffset, fnBlock);
        int progBlock = builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, fn);
        builder.Add((byte)HlirNodeKind.FunctionDeclaration, 0, progOffset, HlirPayloadKind.PoolOffset, progBlock);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        int returnIdx = -1;
        for (int i = 0; i < result.Count; i++)
            if (result.GetKind(i) == (byte)MlirInstructionKind.Return) { returnIdx = i; break; }
        Assert.That(returnIdx, Is.GreaterThanOrEqualTo(0));
        Assert.That((InstructionFlag)result.GetFlags(returnIdx), Is.EqualTo(InstructionFlag.CalleeReturn));
    }

    [Test]
    public void Transform_NestedFunctionDeclaration_IsBranchedOverOnEntryPath()
    {
        // A nested callable declared before the program's own statements
        // must not execute on the entry path: labels emit no code, so
        // without a skip the entry would fall through into the function
        // body and hit its CalleeReturn (RTS) with an empty stack. The
        // lowering must emit an unconditional Branch over the body,
        // targeting a label placed immediately after it.
        uint progOffset = _pool.Intern("Prog");
        uint fnOffset = _pool.Intern("Fn");
        var builder = new HlirBuilder();
        int fnRet = builder.Add((byte)HlirNodeKind.Return);
        int fnBlock = builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, fnRet);
        int fn = builder.Add((byte)HlirNodeKind.FunctionDeclaration, 0, fnOffset, HlirPayloadKind.PoolOffset, fnBlock);
        int progRet = builder.Add((byte)HlirNodeKind.Return);
        int progBlock = builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, fn, progRet);
        builder.Add((byte)HlirNodeKind.FunctionDeclaration, 0, progOffset, HlirPayloadKind.PoolOffset, progBlock);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        // Expected stream: Label(Prog), Branch(after), Label(Fn),
        // Return(CalleeReturn), Label(after), Return(entry).
        Assert.That(result.Count, Is.EqualTo(6));
        Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Label));
        Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Branch));
        Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Label));
        Assert.That(result.GetOperands(2)[0], Is.EqualTo(fnOffset));
        Assert.That(result.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.Return));
        Assert.That((InstructionFlag)result.GetFlags(3), Is.EqualTo(InstructionFlag.CalleeReturn));
        Assert.That(result.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Label));
        Assert.That(result.GetOperands(1)[0], Is.EqualTo(result.GetBlockId(4)),
            "The skip Branch must target the block opened by the label placed after the function body");
        Assert.That(result.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Return));
        Assert.That((InstructionFlag)result.GetFlags(5), Is.EqualTo(InstructionFlag.None));
    }

    [Test]
    public void LiteralBoolConditionBranchesOnlyWhenTrue()
    {
        // A boolean-literal condition must branch (skip the then-arm) only
        // when it is false. The HLIR is built by the real frontend, so the
        // condition is whatever the frontend produces. Today the literal is
        // dropped to a Nop by the visitor, and the AST-to-HLIR transformer
        // has no lowering for a Nop condition (BuildExpression returns -1),
        // so the whole if statement is silently dropped and the then-arm
        // never reaches the MLIR at all. After the fix the payload is 1
        // for true and 0 for false, and the LiteralBool case branches only
        // when false.
        const string falseProgram =
            "program Test;\nvar x: Integer;\nbegin\n  if false then x := 1;\nend.";
        const string trueProgram =
            "program Test;\nvar x: Integer;\nbegin\n  if true then x := 1;\nend.";

        var falseMlir = ToMlir(falseProgram, out uint falseX, out uint falseOne);
        int falseAssign = FindAssign(falseMlir, falseX, falseOne);
        int falseBranch = FindBranchBefore(falseMlir, falseAssign);
        int falseEndLabel = FindLabelAfter(falseMlir, falseAssign);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(falseAssign, Is.GreaterThanOrEqualTo(0), "the then-arm assignment must be emitted");
            Assert.That(falseBranch, Is.GreaterThanOrEqualTo(0),
                "if false must emit a branch skipping the then-arm");
            Assert.That(falseEndLabel, Is.GreaterThanOrEqualTo(0), "the if must end in a label");
            Assert.That(falseMlir.GetOperands(falseBranch)[0], Is.EqualTo(falseMlir.GetBlockId(falseEndLabel)),
                "the skip branch must target the block opened by the label placed after the then-arm");
        }

        var trueMlir = ToMlir(trueProgram, out uint trueX, out uint trueOne);
        int trueAssign = FindAssign(trueMlir, trueX, trueOne);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trueAssign, Is.GreaterThanOrEqualTo(0), "the then-arm assignment must be emitted");
            Assert.That(FindBranchBefore(trueMlir, trueAssign), Is.EqualTo(-1),
                "if true must fall straight through into the then-arm (no skip branch)");
        }
    }

    [Test]
    public void LiteralBoolConditionInIfElseBranchesToElseArmOnlyWhenFalse()
    {
        // if/else with a literal condition: the branch must fire exactly
        // when the literal is false, sending control to the else-arm. The
        // branch lowers to an unconditional jump (no Cmp precedes it), so
        // no polarity applies — unlike a comparison, there is no BEQ/BNE
        // to flip.
        const string falseProgram =
            "program Test;\nvar x: Integer;\nbegin\n  if false then x := 1 else x := 2;\nend.";
        const string trueProgram =
            "program Test;\nvar x: Integer;\nbegin\n  if true then x := 1 else x := 2;\nend.";

        var falseMlir = ToMlir(falseProgram, out uint falseX, out uint falseOne);
        int falseThen = FindAssign(falseMlir, falseX, falseOne);
        int falseBranch = FindBranchBefore(falseMlir, falseThen);
        int falseElseLabel = FindLabelAfter(falseMlir, falseThen);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(falseThen, Is.GreaterThanOrEqualTo(0), "the then-arm assignment must be emitted");
            Assert.That(falseBranch, Is.GreaterThanOrEqualTo(0),
                "if false must emit a branch to the else-arm before the then-arm");
            Assert.That(falseElseLabel, Is.GreaterThanOrEqualTo(0), "the else-arm must be labelled");
            Assert.That(falseMlir.GetOperands(falseBranch)[0], Is.EqualTo(falseMlir.GetBlockId(falseElseLabel)),
                "the branch must target the block opened by the label placed after the then-arm");
        }

        var trueMlir = ToMlir(trueProgram, out uint trueX, out uint trueOne);
        int trueThen = FindAssign(trueMlir, trueX, trueOne);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trueThen, Is.GreaterThanOrEqualTo(0), "the then-arm assignment must be emitted");
            Assert.That(FindBranchBefore(trueMlir, trueThen), Is.EqualTo(-1),
                "if true must fall straight through into the then-arm (no branch to the else-arm)");
        }
    }

    [Test]
    public void LiteralBoolValueLowersToInternedNumericLiteral()
    {
        // A Boolean literal in value position must lower to the interned
        // numeric literal "1"/"0", like LiteralInt, not its raw 0/1
        // payload. The backend resolver classifies operands by resolving
        // them in the pool: a raw payload of 1 resolves to whatever string
        // sits at pool offset 1, takes the one-byte assignment fallback,
        // and leaves a stale high byte when the destination is a reused
        // wide call capture (Wide(300) then Check(true) received 257).
        foreach (var (literal, numeric) in new[] { ("true", "1"), ("false", "0") })
        {
            var frontend = new PascalFrontend();
            var parsed = frontend.ParseToHlir(
                $"program Test;\nvar flag: Boolean;\nbegin\n  flag := {literal};\nend.");
            var mlir = new HlirTreeToMlirTransformer(frontend.StringPool!).Transform(parsed.Hlir);
            uint flagOffset = frontend.StringPool!.Intern("flag");
            uint numericOffset = frontend.StringPool.Intern(numeric);
            Assert.That(FindAssign(mlir, flagOffset, numericOffset), Is.GreaterThanOrEqualTo(0),
                $"flag := {literal} must assign the interned numeric literal \"{numeric}\"");
        }
    }

    private static InstList ToMlir(string source, out uint xOffset, out uint oneOffset)
    {
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        Assert.That(parsed.Hlir.Count, Is.GreaterThan(0), "frontend must produce HLIR");

        xOffset = frontend.StringPool!.Intern("x");
        oneOffset = frontend.StringPool.Intern("1");
        return new HlirTreeToMlirTransformer(frontend.StringPool).Transform(parsed.Hlir);
    }

    private static int FindAssign(InstList mlir, uint target, uint value)
    {
        for (int i = 0; i < mlir.Count; i++)
        {
            if ((MlirInstructionKind)mlir.GetKind(i) != MlirInstructionKind.Assign) continue;
            var ops = mlir.GetOperands(i);
            if (ops.Length == 2 && ops[0] == target && ops[1] == value) return i;
        }
        return -1;
    }

    private static int FindBranchBefore(InstList mlir, int beforeIdx)
    {
        for (int i = 0; i < beforeIdx; i++)
            if ((MlirInstructionKind)mlir.GetKind(i) == MlirInstructionKind.Branch) return i;
        return -1;
    }

    private static int FindLabelAfter(InstList mlir, int afterIdx)
    {
        for (int i = afterIdx + 1; i < mlir.Count; i++)
            if ((MlirInstructionKind)mlir.GetKind(i) == MlirInstructionKind.Label) return i;
        return -1;
    }

    [Test]
    public void Transform_ReturnAtProgramEntry_IsNotFlaggedCalleeReturn()
    {
        uint progOffset = _pool.Intern("Prog");
        var builder = new HlirBuilder();
        int ret = builder.Add((byte)HlirNodeKind.Return);
        int progBlock = builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, ret);
        builder.Add((byte)HlirNodeKind.FunctionDeclaration, 0, progOffset, HlirPayloadKind.PoolOffset, progBlock);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);

        int returnIdx = -1;
        for (int i = 0; i < result.Count; i++)
            if (result.GetKind(i) == (byte)MlirInstructionKind.Return) { returnIdx = i; break; }
        Assert.That(returnIdx, Is.GreaterThanOrEqualTo(0));
        Assert.That((InstructionFlag)result.GetFlags(returnIdx), Is.EqualTo(InstructionFlag.None));
    }

    [Test]
    public void LessThanEmitsCorrectBranch()
    {
        // An if-skip on '<' must lower to a conditional branch distinct
        // from the '=' and '<>' encodings. Today '<' emits exactly the '='
        // stream (Cmp + Branch), so `if x < 5` behaves as `if x = 5`. The
        // exact new encoding (a carry-based branch kind, a flag, or an
        // operand) is the implementer's; the ROM test pins the 6502 opcode
        // it must become. This slice covers '<' only; '>', '<=', '>=' are
        // separate slices.
        byte[] equalStream = IfKindStream('=');
        byte[] notEqualStream = IfKindStream('!');

        Assert.That(equalStream, Is.EqualTo(new byte[]
        {
            (byte)MlirInstructionKind.Compare,
            (byte)MlirInstructionKind.Branch,
            (byte)MlirInstructionKind.Assign,
            (byte)MlirInstructionKind.Label,
        }), "the '=' baseline this test compares against must be Cmp + Branch + Assign + Label");

        byte[] stream = IfKindStream('<');
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stream.Length, Is.GreaterThanOrEqualTo(4),
                "'<' must lower to at least Cmp + Branch + Assign + Label");
            // Relational operands are biased by 32768 first (signed order:
            // the carry test alone decides unsigned order, so -5 read as
            // 65531); the compare reads the biased temps.
            Assert.That(stream[0], Is.EqualTo((byte)MlirInstructionKind.Add),
                "'<' must bias its operands before comparing");
            Assert.That(stream, Does.Contain((byte)MlirInstructionKind.Compare),
                "'<' must compare the biased operands");
            Assert.That(stream, Does.Contain((byte)MlirInstructionKind.Branch),
                "'<' must emit a conditional Branch");
            Assert.That(stream, Does.Contain((byte)MlirInstructionKind.Assign),
                "'<' must keep the then-arm assignment after the branch");
            Assert.That(stream, Is.Not.EqualTo(equalStream),
                "'<' must not lower like '='");
            Assert.That(stream, Is.Not.EqualTo(notEqualStream),
                "'<' must not lower like '<>'");
        }
    }

    [Test]
    public void IfCondition_EqualityComparison_KeepsExistingBranchEncoding()
    {
        // Guard: '=' in an if-skip keeps its established encoding, Cmp +
        // Branch with no Transition; adding ordering comparisons must not
        // disturb it.
        byte[] stream = IfKindStream('=');
        Assert.That(stream, Is.EqualTo(new byte[]
        {
            (byte)MlirInstructionKind.Compare,
            (byte)MlirInstructionKind.Branch,
            (byte)MlirInstructionKind.Assign,
            (byte)MlirInstructionKind.Label,
        }));
    }

    [Test]
    public void AndOrNotLowerToBitwiseOperations()
    {
        // `and`/`or` in value position must lower to a two-operand bitwise
        // operation, and `not` to a complement — never to the comparison
        // path. Today ArithToMlirKind knows only +,-,*,/ so '&'/'|' fall
        // through to Cmp + Assign(tmp, 1): the value 1, whatever the bits
        // are. And UnaryOp '!' throws UnhandledInstruction.
        //
        // The new bitwise kind values are the implementer's:
        // compiler-assigned, never pinned as numbers here (the kind enum
        // has no And/Or/Not members on main yet, so naming them would not
        // compile). The test pins the stream shape — a two-operand compute
        // instruction that is none of the existing kinds, feeding the usual
        // temp sequence — and the ROM test pins the 6502 opcodes the new
        // kinds must become (AND $25, ORA $05, EOR #$FF $49).
        //
        // Note: this slice retires the premise of
        // Transform_UnaryMinusNonMinusOp_ThrowsFailLoud, which pins that
        // UnaryOp '!' throws. After the fix '!' is a supported unary op,
        // so that test must move to a genuinely unsupported op char (e.g.
        // '~') when this slice is implemented.
        using (Assert.EnterMultipleScope())
        {
            AssertBitwiseBinaryOp('&', "and");
            AssertBitwiseBinaryOp('|', "or");
            AssertNotLowers();
        }
    }

    [Test]
    public void EqualityInValuePosition_KeepsComparisonPath()
    {
        // Guard: wiring `and`/`or` to bitwise ops must not disturb the
        // comparison path — `x := y = z` still lowers through a Cmp, but
        // the result is materialized as 0/1 now (CodeRabbit fix round 2,
        // PR #85): Cmp + Transition + Branch to the true arm, each arm
        // loading its literal and declaring the result temp, then the
        // store into x. The old shape (Cmp + Assign(tmp, 1)) stored the
        // left operand, not the outcome.
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        uint zOffset = _pool.Intern("z");
        uint tmpOffset = _pool.Intern("__tmp_0");
        uint trueLabelOffset = _pool.Intern("L_cmp_true_0");
        uint endLabelOffset = _pool.Intern("L_cmp_end_1");
        uint zeroOffset = _pool.Intern("0");
        uint oneOffset = _pool.Intern("1");
        var result = LowerAssignWithBinaryOp('=');

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(11),
                "x := y = z should lower to Cmp; Transition; Branch; Load 0; Assign(tmp,0); Branch; Label; Load 1; Assign(tmp,0); Label; Assign(x,tmp)");

            Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Compare));
            var cmpOps = result.GetOperands(0);
            Assert.That(cmpOps.Length, Is.EqualTo(2));
            Assert.That(cmpOps[0], Is.EqualTo(yOffset), "Cmp left operand = y");
            Assert.That(cmpOps[1], Is.EqualTo(zOffset), "Cmp right operand = z");

            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual),
                "'=' branches on equality (BEQ)");

            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Branch));
            var branchOps = result.GetOperands(2);
            Assert.That(branchOps.Length, Is.EqualTo(1));
            Assert.That(branchOps[0], Is.EqualTo(result.GetBlockId(6)), "Branch target = true arm block");

            Assert.That(result.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.Constant));
            var fallthroughOps = result.GetOperands(3);
            Assert.That(fallthroughOps.Length, Is.EqualTo(1));
            Assert.That(fallthroughOps[0], Is.EqualTo(zeroOffset), "Fall-through arm loads 0");

            Assert.That(result.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var fallthroughTmpOps = result.GetOperands(4);
            Assert.That(fallthroughTmpOps[0], Is.EqualTo(tmpOffset), "Fall-through arm declares the temp");
            Assert.That(fallthroughTmpOps[1], Is.Zero, "Temp declaration value = 0");

            Assert.That(result.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Branch));
            Assert.That(result.GetOperands(5)[0], Is.EqualTo(result.GetBlockId(9)), "Fall-through jumps over the true arm block");

            Assert.That(result.GetKind(6), Is.EqualTo((byte)MlirInstructionKind.Label));
            Assert.That(result.GetOperands(6)[0], Is.EqualTo(trueLabelOffset), "True arm label");

            Assert.That(result.GetKind(7), Is.EqualTo((byte)MlirInstructionKind.Constant));
            var trueOps = result.GetOperands(7);
            Assert.That(trueOps.Length, Is.EqualTo(1));
            Assert.That(trueOps[0], Is.EqualTo(oneOffset), "True arm loads 1");

            Assert.That(result.GetKind(8), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var tmpOps = result.GetOperands(8);
            Assert.That(tmpOps[0], Is.EqualTo(tmpOffset), "Temp target = __tmp_0");
            Assert.That(tmpOps[1], Is.Zero, "Temp declaration value = 0");

            Assert.That(result.GetKind(9), Is.EqualTo((byte)MlirInstructionKind.Label));
            Assert.That(result.GetOperands(9)[0], Is.EqualTo(endLabelOffset), "End label");

            Assert.That(result.GetKind(10), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var storeOps = result.GetOperands(10);
            Assert.That(storeOps[0], Is.EqualTo(xOffset), "Final Assign target = x");
            Assert.That(storeOps[1], Is.EqualTo(tmpOffset), "Final Assign value = __tmp_0");
        }
    }

    // (op, marker kind or 0, branch fires when true, Cmp operands swapped)
    // '=' branches on equality (BEQ); '<>' on inequality (BNE); '<', '>',
    // '<=', '>=' on carry set (BCS). '>' and '<=' compare swapped operands
    // so the single BCS expresses them: `left > right` is false exactly
    // when `right >= left`, `left <= right` is true exactly when
    // `right >= left`.
    [TestCase('=', (byte)MlirInstructionKind.BranchOnEqual, true, false)]
    [TestCase('!', (byte)0, true, false)]
    [TestCase('<', (byte)MlirInstructionKind.BranchOnGreaterOrEqual, false, false)]
    [TestCase('>', (byte)MlirInstructionKind.BranchOnGreaterOrEqual, false, true)]
    [TestCase('L', (byte)MlirInstructionKind.BranchOnGreaterOrEqual, true, true)]
    [TestCase('G', (byte)MlirInstructionKind.BranchOnGreaterOrEqual, true, false)]
    public void ComparisonInValuePositionMaterializesZeroOrOne(
        char op, byte markerKind, bool branchOnTrue, bool swapOperands)
    {
        // Every comparison in value position lowers to the same shape:
        // for a relational op, both operands biased by 32768 first
        // (signed order — the carry encoding alone decides unsigned
        // order, so -5 read as 65531); then Cmp, an optional polarity
        // marker, a conditional Branch to one arm, each arm loading its
        // literal and declaring the result temp, an unconditional
        // Branch over the target arm, the end label, and the store
        // into x. Equality is sign-agnostic and skips the bias. The
        // branch must sit immediately after the Cmp (and marker), or
        // the MLIR-to-LLIR lowering reads it as an unconditional jump.
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        uint zOffset = _pool.Intern("z");
        uint tmpOffset = _pool.Intern("__tmp_0");
        bool relational = op is '<' or '>' or 'L' or 'G';
        uint biasedY = _pool.Intern("__tmp_1");
        uint biasedZ = _pool.Intern("__tmp_2");
        uint biasOffset = _pool.Intern("32768");
        uint armLabelOffset = _pool.Intern(branchOnTrue ? "L_cmp_true_0" : "L_cmp_false_0");
        uint endLabelOffset = _pool.Intern("L_cmp_end_1");
        uint zeroOffset = _pool.Intern("0");
        uint oneOffset = _pool.Intern("1");
        var result = LowerAssignWithBinaryOp(op);

        int i = 0;
        using (Assert.EnterMultipleScope())
        {
            if (relational)
            {
                // Each operand is biased into its own temp first; those
                // biased temps are what the compare below reads.
                Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Add),
                    $"'{op}' must bias the left operand first");
                Assert.That(result.GetOperands(i)[0], Is.EqualTo(yOffset));
                Assert.That(result.GetOperands(i)[1], Is.EqualTo(biasOffset));
                i++;
                Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Assign));
                Assert.That(result.GetOperands(i)[0], Is.EqualTo(biasedY));
                i++;
                Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Add),
                    $"'{op}' must bias the right operand");
                Assert.That(result.GetOperands(i)[0], Is.EqualTo(zOffset));
                Assert.That(result.GetOperands(i)[1], Is.EqualTo(biasOffset));
                i++;
                Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Assign));
                Assert.That(result.GetOperands(i)[0], Is.EqualTo(biasedZ));
                i++;
            }

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Compare),
                $"'{op}' must compare after any bias");
            var cmpOps = result.GetOperands(i);
            Assert.That(cmpOps.Length, Is.EqualTo(2));
            uint leftOperand = relational ? biasedY : yOffset;
            uint rightOperand = relational ? biasedZ : zOffset;
            Assert.That(cmpOps[0], Is.EqualTo(swapOperands ? rightOperand : leftOperand),
                $"'{op}' Cmp left operand");
            Assert.That(cmpOps[1], Is.EqualTo(swapOperands ? leftOperand : rightOperand),
                $"'{op}' Cmp right operand");
            i++;

            if (markerKind != 0)
            {
                Assert.That(result.GetKind(i), Is.EqualTo(markerKind),
                    $"'{op}' must carry its polarity marker immediately after the Cmp");
                i++;
            }

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Branch),
                $"'{op}' must branch immediately after the Cmp (and marker)");
            Assert.That(result.GetOperands(i)[0], Is.EqualTo(result.GetBlockId(i + 4)),
                $"'{op}' branch target = {(branchOnTrue ? "true" : "false")} arm");
            i++;

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Constant),
                $"'{op}' fall-through arm must load a literal");
            Assert.That(result.GetOperands(i)[0],
                Is.EqualTo(branchOnTrue ? zeroOffset : oneOffset),
                $"'{op}' fall-through arm loads {(branchOnTrue ? "0" : "1")}");
            i++;

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Assign),
                $"'{op}' fall-through arm must declare the temp");
            Assert.That(result.GetOperands(i)[0], Is.EqualTo(tmpOffset));
            Assert.That(result.GetOperands(i)[1], Is.Zero);
            i++;

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Branch),
                $"'{op}' fall-through arm must jump over the target arm");
            Assert.That(result.GetOperands(i)[0], Is.EqualTo(result.GetBlockId(i + 4)),
                $"'{op}' fall-through jump target = end label");
            i++;

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Label),
                $"'{op}' target arm label");
            Assert.That(result.GetOperands(i)[0], Is.EqualTo(armLabelOffset));
            i++;

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Constant),
                $"'{op}' target arm must load a literal");
            Assert.That(result.GetOperands(i)[0],
                Is.EqualTo(branchOnTrue ? oneOffset : zeroOffset),
                $"'{op}' target arm loads {(branchOnTrue ? "1" : "0")}");
            i++;

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Assign),
                $"'{op}' target arm must declare the temp");
            Assert.That(result.GetOperands(i)[0], Is.EqualTo(tmpOffset));
            Assert.That(result.GetOperands(i)[1], Is.Zero);
            i++;

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Label),
                $"'{op}' end label");
            Assert.That(result.GetOperands(i)[0], Is.EqualTo(endLabelOffset));
            i++;

            Assert.That(result.GetKind(i), Is.EqualTo((byte)MlirInstructionKind.Assign),
                $"'{op}' final store");
            Assert.That(result.GetOperands(i)[0], Is.EqualTo(xOffset));
            Assert.That(result.GetOperands(i)[1], Is.EqualTo(tmpOffset));
            i++;

            Assert.That(result.Count, Is.EqualTo(i),
                $"'{op}' must lower to exactly the materialization shape ({i} instructions)");
        }
    }

    /// <summary>Instruction kinds a bitwise operation must not be: the
    /// comparison path (Cmp), the arithmetic ops (Add/Sub), and the
    /// control/structural kinds. This list names only what the op must
    /// not be, so no new kind value is pinned here — the implementer
    /// assigns the new bitwise kind values.</summary>
    private static readonly byte[] NonBitwiseKinds =
    {
        (byte)MlirInstructionKind.Compare,
        (byte)MlirInstructionKind.Add,
        (byte)MlirInstructionKind.Subtract,
        (byte)MlirInstructionKind.Assign,
        (byte)MlirInstructionKind.Branch,
        (byte)MlirInstructionKind.Label,
        (byte)MlirInstructionKind.Return,
        (byte)MlirInstructionKind.Call,
        (byte)MlirInstructionKind.Nop,
        (byte)MlirInstructionKind.BranchOnEqual,
        (byte)MlirInstructionKind.BranchOnGreaterOrEqual,
    };

    /// <summary>Lowers `x := y op z` with a fresh transformer (so the temp
    /// is always __tmp_0) and returns the MLIR stream.</summary>
    private InstList LowerAssignWithBinaryOp(char op)
    {
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        uint zOffset = _pool.Intern("z");
        var builder = new HlirBuilder();
        int leftY = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int rightZ = builder.Add((byte)HlirNodeKind.Identifier, 0, zOffset, HlirPayloadKind.PoolOffset);
        int binOp = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)op, HlirPayloadKind.Immediate, leftY, rightZ);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, binOp);
        var tree = builder.Build();

        return new HlirTreeToMlirTransformer(_pool).Transform(tree);
    }

    private void AssertBitwiseBinaryOp(char op, string name)
    {
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        uint zOffset = _pool.Intern("z");
        uint tmpOffset = _pool.Intern("__tmp_0");
        var result = LowerAssignWithBinaryOp(op);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(3),
                $"x := y {name} z should lower to <bitwise-op>; Assign(tmp,0); Assign(x,tmp)");

            byte opKind = result.GetKind(0);
            Assert.That(NonBitwiseKinds, Does.Not.Contain(opKind),
                $"'{op}' must lower to a bitwise operation, not the comparison path (Cmp), an arithmetic op (Add/Sub), or a control op");
            var opOperands = result.GetOperands(0);
            Assert.That(opOperands.Length, Is.EqualTo(2), "a bitwise op takes exactly two operands");
            Assert.That(opOperands[0], Is.EqualTo(yOffset), $"{name} left operand = y");
            Assert.That(opOperands[1], Is.EqualTo(zOffset), $"{name} right operand = z");

            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var tmpOps = result.GetOperands(1);
            Assert.That(tmpOps[0], Is.EqualTo(tmpOffset), "Temp target = __tmp_0");
            Assert.That(tmpOps[1], Is.Zero, "Temp declaration value = 0");

            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var storeOps = result.GetOperands(2);
            Assert.That(storeOps[0], Is.EqualTo(xOffset), "Final Assign target = x");
            Assert.That(storeOps[1], Is.EqualTo(tmpOffset), "Final Assign value = __tmp_0");
        }
    }

    private void AssertNotLowers()
    {
        uint xOffset = _pool.Intern("x");
        uint yOffset = _pool.Intern("y");
        uint tmpOffset = _pool.Intern("__tmp_0");
        var builder = new HlirBuilder();
        int operand = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int unary = builder.Add((byte)HlirNodeKind.UnaryOp, 0, (uint)'!', HlirPayloadKind.Immediate, operand);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, unary);
        var tree = builder.Build();

        InstList result = default;
        GameVmException? error = null;
        try
        {
            result = new HlirTreeToMlirTransformer(_pool).Transform(tree);
        }
        catch (GameVmException ex)
        {
            error = ex;
        }
        Assert.That(error, Is.Null,
            "x := not y must lower without throwing; today UnaryOp '!' throws UnhandledInstruction");
        if (error != null) return;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(3),
                "x := not y should lower to <complement>; Assign(tmp,0); Assign(x,tmp)");

            byte opKind = result.GetKind(0);
            Assert.That(NonBitwiseKinds, Does.Not.Contain(opKind),
                "'!' must lower to a complement operation, not the comparison path (Cmp) or an arithmetic op");
            var opOperands = result.GetOperands(0);
            Assert.That(opOperands.ToArray(), Does.Contain(yOffset), "the complement must operate on y");

            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var tmpOps = result.GetOperands(1);
            Assert.That(tmpOps[0], Is.EqualTo(tmpOffset), "Temp target = __tmp_0");
            Assert.That(tmpOps[1], Is.Zero, "Temp declaration value = 0");

            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign));
            var storeOps = result.GetOperands(2);
            Assert.That(storeOps[0], Is.EqualTo(xOffset), "Final Assign target = x");
            Assert.That(storeOps[1], Is.EqualTo(tmpOffset), "Final Assign value = __tmp_0");
        }
    }

    /// <summary>Lowers `if x op 0 then x := 0` (no else) and returns the
    /// emitted instruction kinds in order.</summary>
    private byte[] IfKindStream(char op)
    {
        uint xOffset = _pool.Intern("x");
        uint zeroOffset = _pool.Intern("0");
        var builder = new HlirBuilder();
        int leftX = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int rightZero = builder.Add((byte)HlirNodeKind.LiteralInt, 0, zeroOffset, HlirPayloadKind.Immediate);
        int cond = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)op, HlirPayloadKind.Immediate, leftX, rightZero);
        int target = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int value = builder.Add((byte)HlirNodeKind.LiteralInt, 0, zeroOffset, HlirPayloadKind.Immediate);
        int assign = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, target, value);
        builder.Add((byte)HlirNodeKind.If, 0, 0, HlirPayloadKind.None, cond, assign);
        var tree = builder.Build();

        var result = _transformer.Transform(tree);
        var kinds = new byte[result.Count];
        for (int i = 0; i < result.Count; i++)
            kinds[i] = result.GetKind(i);
        return kinds;
    }

    [Test]
    public void BranchTargetsBlockIdNotStringPoolOffset()
    {
        // A branch in the MLIR must target the block it jumps to by
        // stable Block ID, not by the StringPool offset of its label.
        // Today the transformer emits the label's pool offset as the
        // branch operand and assigns no Block IDs at all, so both the
        // BlockId assertions and the operand assertions fail.
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");

        // Body of while: x := 0
        int identBody = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litBody = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
        int assign = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identBody, litBody);

        // Condition: x <> 0
        int identCond = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litCond = builder.Add((byte)HlirNodeKind.LiteralInt, 0, (uint)0, HlirPayloadKind.Immediate);
        int binOpNe = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'!', HlirPayloadKind.Immediate, identCond, litCond);

        // While node: 2 children — condition + body
        builder.Add((byte)HlirNodeKind.While, 0, 0, HlirPayloadKind.None, binOpNe, assign);

        var tree = builder.Build();
        var result = new HlirTreeToMlirTransformer(pool).Transform(tree);

        // Baseline shape: Label, Cmp, Transition, Branch, Assign, Branch, Label.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Count, Is.EqualTo(7));
            Assert.That(result.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Label));
            Assert.That(result.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Compare));
            Assert.That(result.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual));
            Assert.That(result.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.Branch));
            Assert.That(result.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Assign));
            Assert.That(result.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Branch));
            Assert.That(result.GetKind(6), Is.EqualTo((byte)MlirInstructionKind.Label));
        }

        // Every instruction is assigned to a block (0 = Unassigned).
        for (int i = 0; i < result.Count; i++)
            Assert.That(result.GetBlockId(i), Is.Not.Zero,
                $"instruction {i} must be assigned to a block");

        // The branch operands must be Block IDs, not label pool offsets:
        // the back-edge targets the loop-header block (first instruction),
        // the exit branch targets the exit block (last instruction).
        uint loopLabelOffset = result.GetOperand(0, 0);
        uint endLabelOffset = result.GetOperand(6, 0);
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)result.GetOperand(5, 0), Is.Not.EqualTo((int)loopLabelOffset),
                "the back-edge branch must not carry the loop label's StringPool offset");
            Assert.That((int)result.GetOperand(5, 0), Is.EqualTo(result.GetBlockId(0)),
                "the back-edge branch must target the loop-header block by Block ID");
            Assert.That((int)result.GetOperand(3, 0), Is.Not.EqualTo((int)endLabelOffset),
                "the exit branch must not carry the end label's StringPool offset");
            Assert.That((int)result.GetOperand(3, 0), Is.EqualTo(result.GetBlockId(6)),
                "the exit branch must target the exit block by Block ID");
        }
    }
    [Test]
    public void OrUsedAsConditionIsEvaluatedNotCompared()
    {
        // `if (a or b) then` must evaluate the `or` and branch on the
        // result's truth. Today EmitConditionalBranch treats every
        // two-child BinaryOp condition as a comparison and emits
        // Cmp(a, b): with a=1, b=0 the compare leaves Z clear and the
        // skip branch fires, so the then-arm is skipped although the
        // condition is true; with a=0, b=0 it runs although the
        // condition is false.
        AssertBitwiseConditionIsEvaluated("a or b", (byte)MlirInstructionKind.BitwiseOr, "or");
    }

    [Test]
    public void AndUsedAsConditionIsEvaluatedNotCompared()
    {
        // Same defect as the `or` condition: `if (a and b) then`
        // currently compares a against b instead of evaluating the
        // `and` and testing the result against zero.
        AssertBitwiseConditionIsEvaluated("a and b", (byte)MlirInstructionKind.BitwiseAnd, "and");
    }

    [Test]
    public void NotUsedAsConditionIsLogicalNegationNotBitwiseComplement()
    {
        // `if not a then` is logical negation: the skip branch fires
        // exactly when a is nonzero. Complementing a bitwise first
        // (the old lowering) turns a = 1 into $FE, still nonzero, so
        // the zero test never fired and the then-arm ran although the
        // condition was false — CondOps ended with x = 3, not 1. The
        // operand itself is compared against zero and the branch
        // carries no Transition marker, so the backend renders BNE.
        var mlir = CompilePascal(ConditionProgram("if not a then x := 1;"), out var pool);
        uint aOffset = pool.Intern("a");
        uint xOffset = pool.Intern("x");
        uint oneOffset = pool.Intern("1");

        int notIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseNot);
        int cmpIdx = FindCmpIndex(mlir, aOffset, 0);
        int branchIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Branch);
        int assignIdx = FindAssign(mlir, xOffset, oneOffset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(notIdx, Is.EqualTo(-1),
                "a not condition must not complement its operand bitwise (not 1 = $FE is still truthy)");
            Assert.That(cmpIdx, Is.GreaterThanOrEqualTo(0),
                "the operand itself must be compared against zero");
            Assert.That(branchIdx, Is.EqualTo(cmpIdx + 1),
                "the skip branch follows the zero test directly, with no Transition (BEQ) marker — it fires on nonzero (BNE)");
            Assert.That(assignIdx, Is.GreaterThan(branchIdx),
                "the then-arm assignment follows the skip branch");
        }
    }

    [Test]
    public void DoubleNotConditionIsLogicalNegationTwice()
    {
        // `if not not a then x := 1` with a = 1 must run the then-arm:
        // double logical negation is the operand's own truth, so the
        // skip branch fires exactly when a is zero (BEQ). Handling only
        // the outermost not and evaluating the inner one bitwise turns
        // a = 1 into $FE — nonzero — so the skip branch fires and the
        // assignment is skipped although the condition is true. Each
        // not flips the branch polarity instead of complementing a
        // value, so no BitwiseNot appears at any nesting depth; a
        // triple not is a single negation again (skip on nonzero, BNE).
        var mlir = CompilePascal(ConditionProgram("if not not a then x := 1;"), out var pool);
        uint aOffset = pool.Intern("a");
        int cmpIdx = FindCmpIndex(mlir, aOffset, 0);

        var tripleMlir = CompilePascal(ConditionProgram("if not not not a then x := 1;"), out var triplePool);
        int tripleCmpIdx = FindCmpIndex(tripleMlir, triplePool.Intern("a"), 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseNot), Is.EqualTo(-1),
                "nested not in a condition must not complement bitwise at any depth");
            Assert.That(cmpIdx, Is.GreaterThanOrEqualTo(0),
                "the operand itself must be compared against zero");
            if (cmpIdx >= 0 && cmpIdx + 2 < mlir.Count)
                Assert.That(KindSlice(mlir, cmpIdx, 3), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnEqual,
                    (byte)MlirInstructionKind.Branch,
                }), "double negation skips exactly when a is zero, so the branch is BEQ (Transition marker)");
            Assert.That(FindKindIndex(tripleMlir, (byte)MlirInstructionKind.BitwiseNot), Is.EqualTo(-1),
                "triple not must not complement bitwise either");
            Assert.That(tripleCmpIdx, Is.GreaterThanOrEqualTo(0),
                "the triple-not operand itself must be compared against zero");
            if (tripleCmpIdx >= 0 && tripleCmpIdx + 1 < tripleMlir.Count)
                Assert.That(tripleMlir.GetKind(tripleCmpIdx + 1),
                    Is.EqualTo((byte)MlirInstructionKind.Branch),
                    "triple negation skips exactly when a is nonzero, so the branch is BNE (no marker)");
        }
    }

    [Test]
    public void CallUsedAsConditionIsEvaluatedAndTested()
    {
        // `if not F(a) then x := 1` must call F and branch on its
        // result: the skip branch fires exactly when the result is
        // nonzero. A call condition used to fall into the default
        // case, which emitted an unconditional branch — F never ran
        // (losing its side effects) and the then-arm was always
        // skipped under `not`, always taken bare.
        string program =
            "program Test;\n" +
            "var a, x: Integer;\n" +
            "function F(v: Integer): Integer;\n" +
            "begin\n  F := v\nend;\n" +
            "begin\n  if not F(a) then x := 1;\nend.";
        var mlir = CompilePascal(program, out var pool);
        int callIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Call);
        int cmpIdx = FindCmpIndex(mlir, pool.Intern("__call_result_$main_0"), 0);
        int assignIdx = FindAssign(mlir, pool.Intern("x"), pool.Intern("1"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(callIdx, Is.GreaterThanOrEqualTo(0),
                "the call in condition position must be evaluated");
            Assert.That(cmpIdx, Is.GreaterThan(callIdx),
                "the call result must be compared against zero");
            if (cmpIdx >= 0 && cmpIdx + 1 < mlir.Count)
                Assert.That(mlir.GetKind(cmpIdx + 1),
                    Is.EqualTo((byte)MlirInstructionKind.Branch),
                    "negated call condition skips on nonzero (BNE, no Transition marker)");
            Assert.That(assignIdx, Is.GreaterThan(cmpIdx),
                "the then-arm assignment follows the condition test");
        }
    }

    [TestCase("if flags[i] then x := 1;", true)]
    [TestCase("if not flags[i] then x := 1;", false)]
    [TestCase("while flags[i] do x := 1;", true)]
    [TestCase("while not flags[i] do x := 1;", false)]
    [TestCase("repeat x := 1 until flags[i];", true)]
    [TestCase("repeat x := 1 until not flags[i];", false)]
    public void IndexedAccessUsedAsConditionIsReadAndTested(string statement, bool branchOnZero)
    {
        // A bare Boolean element is a value condition: the element
        // must be read and its value tested against zero. Falling
        // into the unconditional-branch default instead skips the
        // then-arm and the while body, repeats until forever, and
        // does the same under `not` after the polarity flip — the
        // element is never even read. Direct conditions branch
        // (skip/exit/repeat) exactly when the element is zero, so
        // the branch carries the BranchOnEqual marker; negated
        // conditions branch exactly when it is nonzero, with no
        // marker and no bitwise complement of the element.
        string program =
            "program Test;\n" +
            "var flags: array[0..3] of Boolean;\n" +
            "var i, x: Integer;\n" +
            $"begin\n  {statement}\nend.";
        var mlir = CompilePascal(program, out _);
        int readIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.IndexedRead);
        int cmpIdx = -1;
        if (readIdx >= 0)
            cmpIdx = FindCmpIndex(mlir, mlir.GetOperands(readIdx)[0], 0, readIdx);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(readIdx, Is.GreaterThanOrEqualTo(0),
                "the indexed condition must read the element");
            Assert.That(cmpIdx, Is.GreaterThan(readIdx),
                "the element value must be compared against zero");
            Assert.That(FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseNot), Is.EqualTo(-1),
                "a negated indexed condition flips branch polarity, never complements the element");
            // The branch-shape assertions must run unconditionally: a
            // stream truncated at the Compare has no branch at all,
            // and bounds guards around the assertions would let that
            // pass unchecked. Require the instructions to exist, then
            // compare the slice (empty when truncated, so it fails
            // against the expected kinds instead of being skipped).
            int branchKindCount = branchOnZero ? 3 : 2;
            Assert.That(cmpIdx + branchKindCount, Is.LessThanOrEqualTo(mlir.Count),
                "the branch instructions must follow the Compare, not be missing");
            byte[] branchKinds = cmpIdx >= 0 && cmpIdx + branchKindCount <= mlir.Count
                ? KindSlice(mlir, cmpIdx, branchKindCount)
                : Array.Empty<byte>();
            if (branchOnZero)
                Assert.That(branchKinds, Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnEqual,
                    (byte)MlirInstructionKind.Branch,
                }), "direct indexed condition branches exactly when the element is zero (BEQ)");
            else
                Assert.That(branchKinds, Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.Branch,
                }), "negated indexed condition branches exactly when the element is nonzero (BNE, no marker)");
        }
    }

    [Test]
    public void EarlierArgumentValueIsCapturedBeforeLaterArgumentEvaluates()
    {
        // `F(a, Bump(0))` must pass the value `a` held when the first
        // argument was evaluated, even though evaluating `Bump`
        // writes `a`. An identifier argument used to yield a slot
        // reference read only at parameter-assignment time, so the
        // callee received Bump's later value instead of the earlier
        // one — a silent miscompile. The first argument is captured
        // into its own slot before the Bump call is emitted.
        string program =
            "program Test;\n" +
            "var a, x: Integer;\n" +
            "function Bump(d: Integer): Integer;\n" +
            "begin\n  a := 9;\n  Bump := 2\nend;\n" +
            "function F(v, w: Integer): Integer;\n" +
            "begin\n  F := v\nend;\n" +
            "begin\n  a := 1;\n  x := F(a, Bump(0));\nend.";
        var mlir = CompilePascal(program, out var pool);
        int captureIdx = -1;
        int paramIdx = -1;
        string? captureSlot = null;
        string? paramSource = null;
        for (int i = 0; i < mlir.Count; i++)
        {
            if (mlir.GetKind(i) != (byte)MlirInstructionKind.Assign)
                continue;
            var ops = mlir.GetOperands(i);
            string dest = pool.Resolve(ops[0]);
            string source = pool.Resolve(ops[1]);
            if (dest.StartsWith("__call_arg_", System.StringComparison.Ordinal) && source == "a")
            {
                captureIdx = i;
                captureSlot = dest;
            }
            if (dest == "__param$f$v" &&
                source.StartsWith("__call_arg_", System.StringComparison.Ordinal))
            {
                paramIdx = i;
                paramSource = source;
            }
        }
        int bumpCallIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Call);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(captureIdx, Is.GreaterThanOrEqualTo(0),
                "the identifier argument must be captured into its own slot");
            Assert.That(bumpCallIdx, Is.GreaterThan(captureIdx),
                "the capture must precede the later argument's call, which writes a");
            Assert.That(paramIdx, Is.GreaterThan(bumpCallIdx),
                "the parameter receives the captured value, not the slot Bump overwrote");
            Assert.That(paramSource, Is.EqualTo(captureSlot),
                "the parameter reads the slot the first argument was captured into");
        }
    }

    [Test]
    public void EarlierSubscriptValueIsCapturedBeforeLaterSubscriptCall()
    {
        // `a[i, Bump(0)]` must address the element `i` named when
        // the first subscript was evaluated, even though evaluating
        // the later subscript writes `i`. The first dimension is
        // zero-based and the trailing dimension has one element, so
        // the first subscript needs neither normalization nor
        // scaling and used to reach the offset addition as `i`'s
        // slot, read only after Bump ran — selecting the element
        // Bump left `i` naming, for both the write and the read.
        // The first subscript's value is captured into its own slot
        // before the Bump call, and the offset addition reads the
        // capture.
        string program =
            "program Test;\n" +
            "var a: array[0..3, 0..0] of Byte;\n" +
            "var i, x: Integer;\n" +
            "function Bump(d: Integer): Integer;\n" +
            "begin\n  i := 3;\n  Bump := 0\nend;\n" +
            "begin\n  i := 1;\n  a[i, Bump(0)] := 7;\n" +
            "  i := 1;\n  x := a[i, Bump(0)];\nend.";
        var mlir = CompilePascal(program, out var pool);
        var captures = new System.Collections.Generic.List<(int Index, string Slot)>();
        var calls = new System.Collections.Generic.List<int>();
        var adds = new System.Collections.Generic.List<(int Index, string Left)>();
        for (int i = 0; i < mlir.Count; i++)
        {
            byte kind = mlir.GetKind(i);
            var ops = mlir.GetOperands(i);
            if (kind == (byte)MlirInstructionKind.Assign &&
                pool.Resolve(ops[1]) == "i" && pool.Resolve(ops[0]) != "i")
                captures.Add((i, pool.Resolve(ops[0])));
            else if (kind == (byte)MlirInstructionKind.Call)
                calls.Add(i);
            else if (kind == (byte)MlirInstructionKind.Add)
                adds.Add((i, pool.Resolve(ops[0])));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(captures, Has.Count.EqualTo(2),
                "the write and the read each capture the first subscript's value");
            Assert.That(calls, Has.Count.EqualTo(2),
                "each access evaluates the later subscript's call");
            Assert.That(adds, Has.Count.EqualTo(2),
                "each access adds the two subscript terms into the offset");
            if (captures.Count == 2 && calls.Count == 2 && adds.Count == 2)
            {
                for (int access = 0; access < 2; access++)
                {
                    Assert.That(calls[access], Is.GreaterThan(captures[access].Index),
                        "the capture precedes the later subscript's call, which writes i");
                    Assert.That(adds[access].Index, Is.GreaterThan(calls[access]),
                        "the offset addition follows the later subscript's call");
                    Assert.That(adds[access].Left, Is.EqualTo(captures[access].Slot),
                        "the offset addition reads the captured first subscript, not i");
                }
            }
        }
    }

    [Test]
    public void ComparisonConditionCapturesLeftIdentifierBeforeRightCall()
    {
        // A root comparison in a condition must compare the value
        // its left identifier held when it was evaluated, even when
        // evaluating the right operand calls a function that writes
        // that identifier — directly (`i = Bump(0)`) or through an
        // indexed read (`i = a[Bump(0)]`). The identifier used to
        // reach the compare as its slot, read only after Bump ran,
        // so the branch tested Bump's later value: a silent
        // miscompile. The left value is captured into its own slot
        // before the right operand evaluates, and the compare reads
        // the capture.
        string program =
            "program Test;\n" +
            "var a: array[0..3] of Byte;\n" +
            "var i, x: Integer;\n" +
            "function Bump(d: Integer): Integer;\n" +
            "begin\n  i := 3;\n  Bump := 0\nend;\n" +
            "begin\n  i := 1;\n  a[0] := 1;\n" +
            "  if i = a[Bump(0)] then x := 1;\n" +
            "  i := 1;\n  if i = Bump(0) then x := 2;\nend.";
        var mlir = CompilePascal(program, out var pool);
        var captures = new System.Collections.Generic.List<(int Index, string Slot)>();
        var calls = new System.Collections.Generic.List<int>();
        var compares = new System.Collections.Generic.List<(int Index, string Left)>();
        for (int i = 0; i < mlir.Count; i++)
        {
            byte kind = mlir.GetKind(i);
            var ops = mlir.GetOperands(i);
            if (kind == (byte)MlirInstructionKind.Assign &&
                pool.Resolve(ops[0]).StartsWith("__operand_capture_", System.StringComparison.Ordinal) &&
                pool.Resolve(ops[1]) == "i")
                captures.Add((i, pool.Resolve(ops[0])));
            else if (kind == (byte)MlirInstructionKind.Call)
                calls.Add(i);
            else if (kind == (byte)MlirInstructionKind.Compare)
                compares.Add((i, pool.Resolve(ops[0])));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(captures, Has.Count.EqualTo(2),
                "each condition captures its left identifier's value");
            Assert.That(calls, Has.Count.EqualTo(2),
                "each condition evaluates the right operand's call");
            Assert.That(compares, Has.Count.EqualTo(2),
                "each condition compares once");
            if (captures.Count == 2 && calls.Count == 2 && compares.Count == 2)
            {
                for (int condition = 0; condition < 2; condition++)
                {
                    Assert.That(calls[condition], Is.GreaterThan(captures[condition].Index),
                        "the capture precedes the right operand's call, which writes i");
                    Assert.That(compares[condition].Index, Is.GreaterThan(calls[condition]),
                        "the compare follows the right operand's call");
                    Assert.That(compares[condition].Left, Is.EqualTo(captures[condition].Slot),
                        "the compare reads the captured left value, not i");
                }
            }
        }
    }

    [Test]
    public void SequentialCallsReuseArgumentCaptureSlots()
    {
        // A capture slot is consumed by the parameter assignment
        // before the Call, so sequential calls never hold captures
        // live at once. Minting a fresh retained slot per argument
        // exhausted zero page on programs with many simple calls.
        // A nested call's captures are live alongside the outer
        // call's earlier captures, so those must stay distinct.
        string program =
            "program Test;\n" +
            "var a, x: Integer;\n" +
            "function F(v: Integer): Integer;\n" +
            "begin\n  F := v\nend;\n" +
            "function G(v, w: Integer): Integer;\n" +
            "begin\n  G := v + w\nend;\n" +
            "begin\n  x := F(a); x := F(a); x := G(a, F(a));\nend.";
        var mlir = CompilePascal(program, out var pool);
        var captureSlots = new System.Collections.Generic.HashSet<string>();
        for (int i = 0; i < mlir.Count; i++)
        {
            var ops = mlir.GetOperands(i);
            for (int j = 0; j < ops.Length; j++)
            {
                string name = pool.Resolve(ops[j]);
                if (name.StartsWith("__call_arg_", System.StringComparison.Ordinal))
                    captureSlots.Add(name);
            }
        }

        Assert.That(captureSlots, Has.Count.EqualTo(3),
            "two sequential F calls and G's first argument share one slot; " +
            "G's second argument and the nested F argument each need their own");
    }

    [Test]
    public void SequentialCallResultsReuseCaptureSlotButLiveResultsStayDistinct()
    {
        // A call-result capture is dead once its consumer has read it,
        // so sequential `x := F(a)` assignments reuse one slot instead
        // of retaining a fresh zero-page slot per call site. Results
        // that are live at once (`F(a) + F(a)`) must stay distinct,
        // a callee body's own capture must not reuse a slot a caller
        // holds live across the call, and a plain variable read is
        // never a capture slot to hand out: reusing `a` itself would
        // let the next call overwrite the variable.
        string program =
            "program Test;\n" +
            "var a, x: Integer;\n" +
            "function H(v: Integer): Integer;\n" +
            "begin\n  H := v\nend;\n" +
            "function Bump(d: Integer): Integer;\n" +
            "begin\n  Bump := H(9)\nend;\n" +
            "function F(v: Integer): Integer;\n" +
            "begin\n  F := v\nend;\n" +
            "begin\n  a := 1; x := a; x := F(a); x := F(a);\n" +
            "  x := F(a) + F(a); x := F(a) + Bump(0);\nend.";
        var mlir = CompilePascal(program, out var pool);
        var captures = new System.Collections.Generic.List<string>();
        for (int i = 0; i < mlir.Count; i++)
        {
            if (mlir.GetKind(i) != (byte)MlirInstructionKind.Assign)
                continue;
            var ops = mlir.GetOperands(i);
            string source = pool.Resolve(ops[1]);
            if (source.StartsWith("__result$", System.StringComparison.Ordinal))
                captures.Add(pool.Resolve(ops[0]));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(captures, Has.Count.EqualTo(7),
                "Bump's inner call plus six main-body calls each capture a result");
            Assert.That(captures, Does.Not.Contain("a"),
                "a variable read must never be handed out as a capture slot");
            if (captures.Count == 7)
            {
                Assert.That(captures[2], Is.EqualTo(captures[1]),
                    "sequential assignments reuse the dead capture slot");
                Assert.That(captures[4], Is.Not.EqualTo(captures[3]),
                    "both results of F(a) + F(a) are live across the addition");
                Assert.That(captures[0], Is.Not.EqualTo(captures[5]),
                    "Bump's inner capture must not overwrite the caller's live result");
            }
        }
    }

    [Test]
    public void CalleeBodyCallDoesNotReuseCallersLiveCaptureSlot()
    {
        // `F(a, Bump(0))` saves `a` in a capture slot that stays live
        // across the Bump call. Bump's body is lowered separately, so
        // its own call `H(9)` starts again at argument depth zero; if
        // capture slots are named by depth and position alone, H's
        // argument lands in the same slot and F receives 9 instead of
        // the saved `a` — a silent miscompile with no recursion.
        // Capture slots must also be separated by enclosing body.
        string program =
            "program Test;\n" +
            "var a, x: Integer;\n" +
            "function H(v: Integer): Integer;\n" +
            "begin\n  H := v\nend;\n" +
            "function Bump(d: Integer): Integer;\n" +
            "begin\n  Bump := H(9)\nend;\n" +
            "function F(v, w: Integer): Integer;\n" +
            "begin\n  F := v\nend;\n" +
            "begin\n  a := 1;\n  x := F(a, Bump(0));\nend.";
        var mlir = CompilePascal(program, out var pool);
        string? savedA = null;
        string? savedNine = null;
        for (int i = 0; i < mlir.Count; i++)
        {
            if (mlir.GetKind(i) != (byte)MlirInstructionKind.Assign)
                continue;
            var ops = mlir.GetOperands(i);
            string dest = pool.Resolve(ops[0]);
            if (!dest.StartsWith("__call_arg_", System.StringComparison.Ordinal))
                continue;
            string source = pool.Resolve(ops[1]);
            if (source == "a")
                savedA = dest;
            if (source == "9")
                savedNine = dest;
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(savedA, Is.Not.Null,
                "the first argument must be captured before Bump evaluates");
            Assert.That(savedNine, Is.Not.Null,
                "Bump's call to H must capture its argument");
            Assert.That(savedNine, Is.Not.EqualTo(savedA),
                "H's argument capture must not overwrite the caller's live saved argument");
        }
    }

    [Test]
    public void NotLessThanConditionBranchesOnOppositePolarity()
    {
        // `if not (a < b) then x := 1` runs the then-arm exactly when
        // a >= b, so the skip branch fires when a < b. There is no
        // branch-on-carry-clear marker: BCS (fire when a >= b) branches
        // over an unconditional branch to the skip target. A comparison
        // directly under a `not` chain keeps its comparison encoding
        // with flipped polarity; it is not a nested comparison operand
        // of a compound condition.
        var mlir = CompilePascal(ConditionProgram("if not (a < b) then x := 1;"), out var pool);
        uint xOffset = pool.Intern("x");
        // Relational operands are biased by 32768 first, for signed
        // order; the compare reads the biased temps, not the raw pair.
        int cmpIdx = FindCmpIndex(mlir, pool.Intern("__tmp_0"), pool.Intern("__tmp_1"));
        int assignIdx = FindAssign(mlir, xOffset, pool.Intern("1"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cmpIdx, Is.GreaterThanOrEqualTo(0),
                "the comparison under not must keep its comparison encoding");
            if (cmpIdx >= 0 && cmpIdx + 4 < mlir.Count)
                Assert.That(KindSlice(mlir, cmpIdx, 5), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnGreaterOrEqual,
                    (byte)MlirInstructionKind.Branch,
                    (byte)MlirInstructionKind.Branch,
                    (byte)MlirInstructionKind.Label,
                }), "BCS branches over the unconditional skip branch when a >= b");
            Assert.That(assignIdx, Is.GreaterThan(cmpIdx),
                "the then-arm assignment follows the condition");
        }
    }

    [Test]
    public void EmitConditionalBranch_AllRelationsBareAndNegated_UseCorrectBranchEncoding()
    {
        // Every relation in condition position, bare and under `not`,
        // must branch to the skip target exactly when the (possibly
        // negated) condition is false. `>`, `<=`, and `>=` used to keep
        // the `=` decision: `if not (a > b) then x := 1` with a = 5,
        // b = 3 ran the then-arm although the condition is false, and
        // the bare relations miscompiled the same way. The relational
        // ops now take the carry encoding the value position already
        // uses: `>` and `<=` compare swapped operands, `<` and `>=`
        // compare in order, and BCS fires on one truth value of the
        // comparison per op (false for `<`/`>`, true for `<=`/`>=`).
        // Where that is the truth value the skip branch needs, BCS
        // branches straight to the target; where it is the opposite,
        // BCS branches over an unconditional branch to the target —
        // there is no branch-on-carry-clear marker. Equality keeps its
        // two markers: Transition renders BEQ, no marker renders BNE.
        byte[] directBeq = {
            (byte)MlirInstructionKind.Compare,
            (byte)MlirInstructionKind.BranchOnEqual,
            (byte)MlirInstructionKind.Branch,
        };
        byte[] directBne = {
            (byte)MlirInstructionKind.Compare,
            (byte)MlirInstructionKind.Branch,
        };
        byte[] directBcs = {
            (byte)MlirInstructionKind.Compare,
            (byte)MlirInstructionKind.BranchOnGreaterOrEqual,
            (byte)MlirInstructionKind.Branch,
        };
        byte[] skipOver = {
            (byte)MlirInstructionKind.Compare,
            (byte)MlirInstructionKind.BranchOnGreaterOrEqual,
            (byte)MlirInstructionKind.Branch,
            (byte)MlirInstructionKind.Branch,
            (byte)MlirInstructionKind.Label,
        };

        // (statement, compare operands swapped, relational, expected
        // kind slice from the Cmp). The skip branch fires when the
        // statement's condition is false in every row. Relational rows
        // compare the operands biased by 32768 (__tmp_0 for a, __tmp_1
        // for b) so the carry test decides signed order; equality is
        // sign-agnostic and compares a and b raw.
        (string Statement, bool Swapped, bool Relational, byte[] Slice)[] cases =
        {
            ("if a = b then x := 1;", false, false, directBne),
            ("if not (a = b) then x := 1;", false, false, directBeq),
            ("if a <> b then x := 1;", false, false, directBeq),
            ("if not (a <> b) then x := 1;", false, false, directBne),
            ("if a < b then x := 1;", false, true, directBcs),
            ("if not (a < b) then x := 1;", false, true, skipOver),
            ("if a > b then x := 1;", true, true, directBcs),
            ("if not (a > b) then x := 1;", true, true, skipOver),
            ("if a <= b then x := 1;", true, true, skipOver),
            ("if not (a <= b) then x := 1;", true, true, directBcs),
            ("if a >= b then x := 1;", false, true, skipOver),
            ("if not (a >= b) then x := 1;", false, true, directBcs),
        };

        using (Assert.EnterMultipleScope())
        {
            foreach (var (statement, swapped, relational, slice) in cases)
            {
                var mlir = CompilePascal(ConditionProgram(statement), out var pool);
                uint leftOffset = relational ? pool.Intern("__tmp_0") : pool.Intern("a");
                uint rightOffset = relational ? pool.Intern("__tmp_1") : pool.Intern("b");
                int cmpIdx = swapped
                    ? FindCmpIndex(mlir, rightOffset, leftOffset)
                    : FindCmpIndex(mlir, leftOffset, rightOffset);
                Assert.That(cmpIdx, Is.GreaterThanOrEqualTo(0),
                    $"{statement} must emit the {(relational ? "biased" : "raw")} compare");
                if (cmpIdx >= 0)
                    Assert.That(KindSlice(mlir, cmpIdx, slice.Length), Is.EqualTo(slice),
                        $"{statement} skip branch must fire exactly when its condition is false");
            }
        }
    }

    [Test]
    public void RelationalComparisonsBiasBothOperandsForSignedOrder()
    {
        // `Integer` is signed, but the carry encoding decides unsigned
        // order: with a = -5 (stored 65531) and b = 3, `if a > b`
        // ran its then-arm and `x := a < b` materialized 0. Biasing
        // both operands by 32768 (adding $8000 flips the sign bit, as
        // the `for` head test does) makes unsigned order on the
        // biased values signed order on the originals, in condition
        // position and in value position alike. The raw operands must
        // never be compared against each other for a relational op.
        foreach (string statement in new[] { "if a > b then x := 1;", "x := a < b;" })
        {
            var mlir = CompilePascal(ConditionProgram(statement), out var pool);
            uint aOffset = pool.Intern("a");
            uint bOffset = pool.Intern("b");
            uint biasOffset = pool.Intern("32768");
            int leftBiasIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, aOffset, biasOffset);
            int rightBiasIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, bOffset, biasOffset);
            int cmpIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Compare);

            using (Assert.EnterMultipleScope())
            {
                Assert.That(leftBiasIdx, Is.GreaterThanOrEqualTo(0),
                    $"{statement} must bias the left operand by 32768");
                Assert.That(rightBiasIdx, Is.GreaterThan(leftBiasIdx),
                    $"{statement} must bias the right operand by 32768");
                Assert.That(cmpIdx, Is.GreaterThan(rightBiasIdx),
                    $"{statement} must compare only after both operands are biased");
                Assert.That(FindCmpIndex(mlir, aOffset, bOffset), Is.EqualTo(-1),
                    $"{statement} must never compare the raw operands unsigned");
                Assert.That(FindCmpIndex(mlir, bOffset, aOffset), Is.EqualTo(-1),
                    $"{statement} must never compare the raw operands unsigned, swapped either");
            }
        }
    }

    [Test]
    public void SequentialRelationalComparisonsReuseBiasScratchSlots()
    {
        // Each relational comparison biases both operands into scratch
        // temps the compare consumes immediately, so the same two slots
        // serve every comparison. Minting a fresh pair per condition
        // retained two two-byte slots per statement in the backend slab:
        // 32 sequential `if a < b` statements requested 128 bytes of bias
        // temporaries alone and failed with ZeroPageExhausted.
        string statements = string.Join("\n  ",
            Enumerable.Repeat("if a < b then x := 1;", 32));
        var mlir = CompilePascal(ConditionProgram(statements), out _);

        var scratchSlots = new HashSet<uint>();
        int comparisons = 0;
        for (int i = 0; i < mlir.Count; i++)
        {
            if (mlir.GetKind(i) != (byte)MlirInstructionKind.Compare) continue;
            var ops = mlir.GetOperands(i);
            comparisons++;
            Assert.That(ops[0], Is.Not.EqualTo(ops[1]),
                "the two biased operands must stay in distinct slots while the compare is live");
            scratchSlots.Add(ops[0]);
            scratchSlots.Add(ops[1]);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(comparisons, Is.EqualTo(32));
            Assert.That(scratchSlots, Has.Count.EqualTo(2),
                "every sequential comparison must reuse the same two bias scratch slots");
        }
    }

    [Test]
    public void SequentialRelationalCallConditionsReuseCaptureSlots()
    {
        // Biasing a relational condition's operands replaces their
        // slots with bias scratch slots for the compare; the original
        // call-result captures are dead once biased, so they must be
        // released for reuse. Releasing the scratch slots instead
        // retained a fresh capture per condition, and a run of
        // `if F(a) < 2` statements exhausted zero page. Both operands
        // of one condition stay live until biased, so their captures
        // must remain distinct within the condition.
        string program =
            "program Test;\n" +
            "var a, x: Integer;\n" +
            "function F(v: Integer): Integer;\n" +
            "begin\n  F := v\nend;\n" +
            "begin\n" +
            "  if F(a) < 2 then x := 1;\n" +
            "  if F(a) < 2 then x := 1;\n" +
            "  if F(a) < F(a) then x := 1;\n" +
            "  if F(a) < F(a) then x := 1;\n" +
            "end.";
        var mlir = CompilePascal(program, out var pool);
        var captures = new System.Collections.Generic.List<string>();
        for (int i = 0; i < mlir.Count; i++)
        {
            if (mlir.GetKind(i) != (byte)MlirInstructionKind.Assign)
                continue;
            var ops = mlir.GetOperands(i);
            string source = pool.Resolve(ops[1]);
            if (source.StartsWith("__result$", System.StringComparison.Ordinal))
                captures.Add(pool.Resolve(ops[0]));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(captures, Has.Count.EqualTo(6),
                "two single-call and two two-call conditions capture six results");
            if (captures.Count == 6)
            {
                Assert.That(captures[1], Is.EqualTo(captures[0]),
                    "sequential relational conditions reuse the dead capture slot");
                Assert.That(captures[3], Is.Not.EqualTo(captures[2]),
                    "both operands of one condition are live until biased");
                Assert.That(
                    new System.Collections.Generic.HashSet<string>(captures),
                    Has.Count.EqualTo(2),
                    "every condition reuses the same two capture slots");
            }
        }
    }

    [Test]
    public void NotCompoundValueConditionBranchesOnNonZero()
    {
        // `if not (a or b) then x := 1` skips the then-arm exactly
        // when the or-result is nonzero (BNE, no Transition marker):
        // the not flips the value condition's branch polarity instead
        // of complementing the evaluated result.
        var mlir = CompilePascal(ConditionProgram("if not (a or b) then x := 1;"), out var pool);
        uint tmpOffset = pool.Intern("__tmp_0");
        int orIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseOr);
        int cmpIdx = FindCmpIndex(mlir, tmpOffset, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(orIdx, Is.GreaterThanOrEqualTo(0),
                "the or operand must be evaluated to a value");
            Assert.That(cmpIdx, Is.GreaterThan(orIdx),
                "the evaluated result must be compared against zero");
            if (cmpIdx >= 0 && cmpIdx + 1 < mlir.Count)
                Assert.That(mlir.GetKind(cmpIdx + 1),
                    Is.EqualTo((byte)MlirInstructionKind.Branch),
                    "the skip branch fires on nonzero (BNE), so no Transition marker precedes it");
        }
    }

    [Test]
    public void IfElseNotEqualConditionBranchesToElseWhenEqual()
    {
        // `if a <> b then x := 1 else x := 2` must reach the else-arm
        // exactly when a = b: the branch to the else label is BEQ
        // (Transition marker). The if/else form used to invert the
        // comparison polarity, branching to the else-arm when a <> b —
        // the then-arm's own condition — and falling into the then-arm
        // when the values were equal.
        var mlir = CompilePascal(ConditionProgram("if a <> b then x := 1 else x := 2;"), out var pool);
        uint aOffset = pool.Intern("a");
        uint bOffset = pool.Intern("b");
        uint xOffset = pool.Intern("x");
        int cmpIdx = FindCmpIndex(mlir, aOffset, bOffset);
        int thenIdx = FindAssign(mlir, xOffset, pool.Intern("1"));
        int elseIdx = FindAssign(mlir, xOffset, pool.Intern("2"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(cmpIdx, Is.GreaterThanOrEqualTo(0), "the condition must emit a compare");
            if (cmpIdx >= 0 && cmpIdx + 2 < mlir.Count)
            {
                Assert.That(KindSlice(mlir, cmpIdx, 3), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnEqual,
                    (byte)MlirInstructionKind.Branch,
                }), "the else branch fires when a = b, so it is BEQ (Transition marker)");
                int elseLabel = FindLabelAfter(mlir, thenIdx);
                Assert.That(elseLabel, Is.GreaterThan(thenIdx),
                    "the else-arm is labelled after the then-arm");
                if (elseLabel >= 0)
                    Assert.That(mlir.GetOperands(cmpIdx + 2)[0], Is.EqualTo(mlir.GetBlockId(elseLabel)),
                        "the conditional branch must target the else-arm's block");
            }
            Assert.That(elseIdx, Is.GreaterThan(thenIdx),
                "the else-arm assignment follows the then-arm");
        }
    }

    [Test]
    public void WhileOrConditionIsEvaluatedNotCompared()
    {
        // The while loop head shares EmitConditionalBranch with the
        // if statement, so `while (a or b) do` miscompiles the same
        // way: Cmp(a, b) decides whether the body runs and whether
        // the loop exits.
        var mlir = CompilePascal(ConditionProgram("while (a or b) do x := 0;"), out var pool);
        uint aOffset = pool.Intern("a");
        uint bOffset = pool.Intern("b");
        uint tmpOffset = pool.Intern("__tmp_0");

        int orIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseOr);
        int cmpIdx = FindCmpIndex(mlir, tmpOffset, 0);
        int branchIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Branch);

        using (Assert.EnterMultipleScope())
        {
            int loopLabelIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Label, 1);
            Assert.That(loopLabelIdx, Is.GreaterThanOrEqualTo(0),
                "the loop head starts with the loop label");
            Assert.That(loopLabelIdx, Is.LessThan(cmpIdx),
                "the loop label precedes the condition evaluation");
            Assert.That(orIdx, Is.GreaterThanOrEqualTo(0),
                "the or condition must be evaluated to a value (BitwiseOr), not compared");
            Assert.That(FindCmpIndex(mlir, aOffset, bOffset), Is.EqualTo(-1),
                "the condition's operands must never be compared against each other");
            Assert.That(cmpIdx, Is.GreaterThan(orIdx),
                "the evaluated result must be compared against zero");
            Assert.That(branchIdx, Is.GreaterThan(cmpIdx),
                "the exit branch follows the zero test");
            if (branchIdx > 0)
                Assert.That(mlir.GetKind(branchIdx - 1), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual),
                    "the exit branch must fire when the result is zero (condition false), so a Transition (BEQ) marker must precede it");
        }
    }

    [Test]
    public void IfElseOrConditionIsEvaluatedNotCompared()
    {
        // The if/else form must also evaluate the condition and test
        // the result against zero, branching to the else-arm exactly
        // when the result is zero (BEQ, Transition marker) — the same
        // polarity the no-else form uses to skip the then-arm.
        var mlir = CompilePascal(ConditionProgram("if (a or b) then x := 1 else x := 2;"), out var pool);
        uint aOffset = pool.Intern("a");
        uint bOffset = pool.Intern("b");
        uint xOffset = pool.Intern("x");
        uint oneOffset = pool.Intern("1");
        uint tmpOffset = pool.Intern("__tmp_0");

        int orIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseOr);
        int cmpIdx = FindCmpIndex(mlir, tmpOffset, 0);
        int thenIdx = FindAssign(mlir, xOffset, oneOffset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(orIdx, Is.GreaterThanOrEqualTo(0),
                "the or condition must be evaluated to a value (BitwiseOr), not compared");
            Assert.That(FindCmpIndex(mlir, aOffset, bOffset), Is.EqualTo(-1),
                "the condition's operands must never be compared against each other");
            Assert.That(cmpIdx, Is.GreaterThan(orIdx),
                "the evaluated result must be compared against zero");
            if (cmpIdx >= 0 && cmpIdx + 2 < mlir.Count)
                Assert.That(KindSlice(mlir, cmpIdx, 3), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnEqual,
                    (byte)MlirInstructionKind.Branch,
                }), "the else branch fires when the result is zero, so it is BEQ (Transition marker)");
            Assert.That(thenIdx, Is.GreaterThan(cmpIdx),
                "the then-arm assignment follows the condition evaluation");
        }
    }

    [Test]
    public void NestedOrAndConditionIsEvaluatedNotCompared()
    {
        // A nested condition must be evaluated as a whole: the outer
        // `and` combines the evaluated `or` result with c, and the
        // branch tests that final result against zero. Today the
        // outer BinaryOp takes the comparison path, so the branch
        // compares the `or` result temp against c.
        var mlir = CompilePascal(ConditionProgram("if ((a or b) and c) then x := 1;"), out var pool);
        uint cOffset = pool.Intern("c");
        uint orTmpOffset = pool.Intern("__tmp_0");
        uint andTmpOffset = pool.Intern("__tmp_1");

        int orIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseOr);
        int andIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseAnd);
        int cmpIdx = FindCmpIndex(mlir, andTmpOffset, 0);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(orIdx, Is.GreaterThanOrEqualTo(0),
                "the inner or must be evaluated to a value (BitwiseOr)");
            Assert.That(andIdx, Is.GreaterThan(orIdx),
                "the outer and must be evaluated to a value (BitwiseAnd) after the or");
            if (andIdx >= 0)
            {
                var andOps = mlir.GetOperands(andIdx);
                Assert.That(andOps[0], Is.EqualTo(orTmpOffset), "and left operand = the evaluated or result");
                Assert.That(andOps[1], Is.EqualTo(cOffset), "and right operand = c");
            }
            Assert.That(FindCmpIndex(mlir, orTmpOffset, cOffset), Is.EqualTo(-1),
                "the or result must never be compared against c");
            Assert.That(cmpIdx, Is.GreaterThan(andIdx),
                "the evaluated and result must be compared against zero");
        }
    }

    [Test]
    public void DivUsedAsConditionFailsLoudly()
    {
        // `if (a div b) then` has no correct lowering: ArithToMlirKind
        // maps '/' to Sub, so the condition would silently test a - b
        // (with a=2, b=2 that is 0, and the then-arm is skipped although
        // a div b is 1). Until the division-and-modulo slice lands, the
        // condition must fail loudly instead of branching on the wrong
        // value.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("if (a div b) then x := 1;"), out _));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
    }

    [Test]
    public void ModUsedAsConditionFailsLoudly()
    {
        // Same defect as div: '%' has no lowering either, so a mod
        // condition must fail loudly rather than evaluate as something
        // else.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("if (a mod b) then x := 1;"), out _));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
    }

    [Test]
    public void ModUsedAsValueFailsLoudly()
    {
        // Same defect as a mod condition, in value position: '%' has no
        // lowering, so `x := a mod b` must fail loudly rather than
        // evaluate as the comparison path's constant (or the left
        // operand, which is what the old Cmp + Assign(tmp, 1) actually
        // stored).
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("x := a mod b;"), out _));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
            Assert.That(ex!.Message, Does.Contain("value position"));
        }
    }

    [Test]
    public void DivUsedAsValueFailsLoudly()
    {
        // Same defect as div in a condition, in value position:
        // ArithToMlirKind mapped '/' to Sub, so `x := a div b`
        // silently stored a - b (with a=6, b=2 that is 4, not 3).
        // Until division has a lowering, the assignment must fail
        // loudly, the way mod in value position already does.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("x := a div b;"), out _));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
            Assert.That(ex!.Message, Does.Contain("value position"));
        }
    }

    [Test]
    public void DivInCallArgumentFailsLoudly()
    {
        // A call argument is a value position too: `Take(a div b)`
        // reached the same '/' => Sub mapping, so the parameter
        // silently received a - b.
        const string program =
            "program Test;\n" +
            "var a, b, x: Integer;\n" +
            "procedure Take(v: Integer);\n" +
            "begin\n" +
            "  x := v;\n" +
            "end;\n" +
            "begin\n" +
            "  Take(a div b);\n" +
            "end.";
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(program, out _));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
    }

    [TestCase("for a := b div c to 10 do x := x + 1;")]
    [TestCase("for a := 1 to b div c do x := x + 1;")]
    public void DivInLoopBoundFailsLoudly(string statement)
    {
        // Both loop bounds are value positions: a div in either
        // bound silently lowered to a subtraction, so the loop ran
        // over the wrong range.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram(statement), out _));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
    }

    [Test]
    public void DivUsedAsCaseSelectorFailsLoudly()
    {
        // `case a div b of 1: ...` has no correct lowering either:
        // ProcessCase evaluated the selector without the validation
        // branch conditions receive, so ArithToMlirKind mapped '/'
        // to Sub and the dispatch compared a - b against the labels
        // (with a=2, b=2 that is 0, and the else arm ran although
        // a div b is 1). The selector must fail loudly, naming the
        // case selector rather than a branch condition.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("case a div b of 1: x := 10; else x := 20 end;"), out _));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
            Assert.That(ex!.Message, Does.Contain("case selector"));
        }
    }

    [Test]
    public void ModUsedAsCaseSelectorFailsLoudly()
    {
        // Same defect as div: '%' has no lowering either, so a mod
        // selector must fail loudly rather than evaluate as something
        // else.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("case a mod b of 1: x := 10; else x := 20 end;"), out _));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
            Assert.That(ex!.Message, Does.Contain("case selector"));
        }
    }

    [Test]
    public void ComparisonUsedAsCaseSelectorFailsLoudly()
    {
        // A comparison in a case selector is still rejected even though
        // EvaluateExpression now materializes comparisons as 0/1 values:
        // the dispatch path has not been verified end to end with a
        // comparison selector, so the rejection stays until the
        // comparisons-as-values slice lifts it deliberately — the way
        // div/mod in a selector already fail loudly.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("case (a = b) of 1: x := 10; else x := 20 end;"), out _));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
            Assert.That(ex!.Message, Does.Contain("case selector"));
        }
    }

    [Test]
    public void ComparisonNestedInCaseSelectorFailsLoudly()
    {
        // The rejection covers a comparison anywhere inside a
        // selector, not only at its root: here the root is an
        // addition whose left operand is a comparison, which the
        // rejection must still catch even though the operand would
        // now materialize as a 0/1 value on its own.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("case ((a = b) + 1) of 1: x := 10; else x := 20 end;"), out _));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
            Assert.That(ex!.Message, Does.Contain("case selector"));
        }
    }

    [Test]
    public void DivNestedInsideConditionFailsLoudly()
    {
        // The rejection covers div anywhere inside a condition, not
        // only at its root: here the root is a supported comparison
        // whose left operand is a div, which would otherwise be
        // evaluated as a subtraction before being compared.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("if ((a div b) = 1) then x := 1;"), out _));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
    }

    [Test]
    public void NestedComparisonUsedAsConditionOperandFailsLoudly()
    {
        // `(a = b) and c` with a=0, b=0, c=1 must be true, but a nested
        // comparison is still rejected as a condition operand even though
        // comparisons now materialize as 0/1 values: the
        // compound-condition path has not been verified end to end with
        // a materialized operand, so the rejection stays until the
        // comparisons-as-values slice lifts it deliberately.
        var ex = Assert.Throws<GameVmException>(() =>
            CompilePascal(ConditionProgram("if ((a = b) and c) then x := 1;"), out _));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
    }

    [Test]
    public void NotTrueConditionSkipsThenArm()
    {
        // `if not true then x := 1;` must skip the then-arm: `not true`
        // folds to LiteralBool false, whose branch rule emits an
        // unconditional skip. Today the literal reaches the value path,
        // where BitwiseNot turns 1 into 0xFE — nonzero, so the skip
        // branch never fires and the then-arm runs although the
        // condition is false.
        var mlir = CompilePascal(ConditionProgram("if not true then x := 1;"), out var pool);
        uint xOffset = pool.Intern("x");
        uint oneOffset = pool.Intern("1");

        int branchIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Branch);
        int assignIdx = FindAssign(mlir, xOffset, oneOffset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseNot), Is.EqualTo(-1),
                "not true must fold to a literal, not evaluate through BitwiseNot");
            Assert.That(branchIdx, Is.GreaterThanOrEqualTo(0),
                "the false literal condition must emit a skip branch");
            Assert.That(assignIdx, Is.GreaterThan(branchIdx),
                "the skip branch must precede the then-arm assignment");
        }
    }

    [Test]
    public void NotFalseConditionRunsThenArm()
    {
        // Mirror case: `not false` is true, so the folded LiteralBool
        // true emits no skip branch and the then-arm follows directly.
        var mlir = CompilePascal(ConditionProgram("if not false then x := 1;"), out var pool);
        uint xOffset = pool.Intern("x");
        uint oneOffset = pool.Intern("1");

        int assignIdx = FindAssign(mlir, xOffset, oneOffset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseNot), Is.EqualTo(-1),
                "not false must fold to a literal, not evaluate through BitwiseNot");
            Assert.That(FindKindIndex(mlir, (byte)MlirInstructionKind.Branch), Is.EqualTo(-1),
                "the true literal condition must emit no skip branch");
            Assert.That(assignIdx, Is.GreaterThanOrEqualTo(0),
                "the then-arm assignment must be present");
        }
    }

    [Test]
    public void CompoundConditionWithoutDivOrNestedComparisonStillCompiles()
    {
        // Positive control for the condition validation: a compound
        // condition built only from supported operators still lowers —
        // this is the nested shape the spec pins.
        var mlir = CompilePascal(ConditionProgram("if ((a or b) and c) then x := 1;"), out _);
        Assert.That(FindKindIndex(mlir, (byte)MlirInstructionKind.BitwiseAnd), Is.GreaterThanOrEqualTo(0),
            "the supported compound condition must still be evaluated");
    }

    [Test]
    public void IdentifierConditionSkipsThenArmOnlyWhenFalse()
    {
        // A bare identifier condition must skip the then-arm exactly
        // when the variable is zero. Today the Identifier case emits
        // Cmp(a, 0) with no marker, which the backend renders as BNE:
        // the branch fires when Z is clear, i.e. when a is nonzero
        // (condition true) — the then-arm is skipped exactly when it
        // should run, and run when it should be skipped. The stream
        // needs the Transition marker so the branch fires on Z set
        // (BEQ), the same encoding the '<>' condition already uses.
        var mlir = CompilePascal(ConditionProgram("if a then x := 1;"), out var pool);
        uint aOffset = pool.Intern("a");

        int cmpIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Compare);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cmpIdx, Is.GreaterThanOrEqualTo(0), "the condition must emit a compare");
            if (cmpIdx >= 0)
            {
                Assert.That(KindSlice(mlir, cmpIdx, 5), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnEqual,
                    (byte)MlirInstructionKind.Branch,
                    (byte)MlirInstructionKind.Assign,
                    (byte)MlirInstructionKind.Label,
                }), "an identifier condition must lower to Cmp + Transition + Branch + then-arm + end label");
                var cmpOps = mlir.GetOperands(cmpIdx);
                Assert.That(cmpOps[0], Is.EqualTo(aOffset), "Cmp left operand = a");
                Assert.That(cmpOps[1], Is.Zero, "Cmp right operand = 0");
            }
        }
    }

    [Test]
    public void RelationalConditionWithVariableOperandsKeepsComparisonEncoding()
    {
        // Guard: routing value conditions through evaluation must not
        // disturb genuine comparisons. `a = b` and `a < b` keep the
        // established encodings — Cmp(a, b) + Branch for '=', and for
        // '<' the Bcs marker over the operands biased by 32768 (signed
        // order) — even though both operands are variables, the exact
        // shape the and/or defect mimics.
        var eqMlir = CompilePascal(ConditionProgram("if (a = b) then x := 1;"), out var eqPool);
        var ltMlir = CompilePascal(ConditionProgram("if (a < b) then x := 1;"), out var ltPool);

        int eqCmp = FindKindIndex(eqMlir, (byte)MlirInstructionKind.Compare);
        int ltCmp = FindKindIndex(ltMlir, (byte)MlirInstructionKind.Compare);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(eqCmp, Is.GreaterThanOrEqualTo(0), "'=' must emit a compare");
            if (eqCmp >= 0)
            {
                Assert.That(KindSlice(eqMlir, eqCmp, 4), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.Branch,
                    (byte)MlirInstructionKind.Assign,
                    (byte)MlirInstructionKind.Label,
                }), "'=' with variable operands keeps Cmp + Branch + then-arm + end label");
                var eqOps = eqMlir.GetOperands(eqCmp);
                Assert.That(eqOps[0], Is.EqualTo(eqPool.Intern("a")), "'=' Cmp left operand = a");
                Assert.That(eqOps[1], Is.EqualTo(eqPool.Intern("b")), "'=' Cmp right operand = b");
            }

            Assert.That(ltCmp, Is.GreaterThanOrEqualTo(0), "'<' must emit a compare");
            if (ltCmp >= 0)
            {
                Assert.That(KindSlice(ltMlir, ltCmp, 5), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnGreaterOrEqual,
                    (byte)MlirInstructionKind.Branch,
                    (byte)MlirInstructionKind.Assign,
                    (byte)MlirInstructionKind.Label,
                }), "'<' with variable operands keeps Cmp + Bcs + Branch + then-arm + end label");
                var ltOps = ltMlir.GetOperands(ltCmp);
                Assert.That(ltOps[0], Is.EqualTo(ltPool.Intern("__tmp_0")), "'<' Cmp left operand = a biased by 32768");
                Assert.That(ltOps[1], Is.EqualTo(ltPool.Intern("__tmp_1")), "'<' Cmp right operand = b biased by 32768");
            }
        }
    }

    [Test]
    public void ForToLoopLowersInitBoundBodyAndStep()
    {
        // `for i := 1 to 10 do x := x + i` must lower the whole loop:
        // assign the initial value, materialize the final value once,
        // test at the loop head, emit the body, and step i. The old
        // lowering read the HLIR children as [init, condition, body],
        // so it branched unconditionally past the final-value literal
        // and the body never reached the MLIR stream at all.
        //
        // The head test is a signed comparison: both sides are biased
        // by 32768 (adding $8000 flips the sign bit, so unsigned order
        // on the biased values is signed order on the originals), and
        // the continue branch fires on carry-set (biased bound >=
        // biased i). After the body, an equality test exits before
        // the step when i has reached the final value, so the step
        // never wraps past it.
        var mlir = CompilePascal(
            "program Test;\nvar i, x: Integer;\nbegin\n  x := 0;\n  for i := 1 to 10 do x := x + i;\nend.",
            out var pool);
        uint iOffset = pool.Intern("i");
        uint xOffset = pool.Intern("x");
        uint oneOffset = pool.Intern("1");
        uint tenOffset = pool.Intern("10");
        uint biasOffset = pool.Intern("32768");
        uint endOffset = pool.Intern("__for_end_0");
        uint biasedEndOffset = pool.Intern("__for_end_biased_0");
        uint initialOffset = pool.Intern("__for_initial_0");

        int initialCaptureIdx = FindAssign(mlir, initialOffset, oneOffset);
        int initIdx = FindAssign(mlir, iOffset, initialOffset);
        int boundIdx = FindAssign(mlir, endOffset, tenOffset);
        int boundBiasIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, endOffset, biasOffset);
        int headBiasIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, iOffset, biasOffset);
        int cmpIdx = headBiasIdx >= 0
            ? FindKindIndex(mlir, (byte)MlirInstructionKind.Compare, headBiasIdx)
            : -1;
        int bodyAddIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, xOffset, iOffset);
        int equalityIdx = bodyAddIdx >= 0
            ? FindCmpIndex(mlir, iOffset, endOffset, bodyAddIdx)
            : -1;
        int stepIdx = equalityIdx >= 0
            ? FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, iOffset, oneOffset, equalityIdx)
            : -1;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(initialCaptureIdx, Is.GreaterThanOrEqualTo(0),
                "the initial value must be captured before the control variable is written");
            Assert.That(boundIdx, Is.GreaterThan(initialCaptureIdx),
                "the final value must be materialized once, before the loop");
            Assert.That(initIdx, Is.GreaterThan(boundIdx),
                "the control variable is assigned only after both bounds are captured, so a bound reading it keeps its pre-loop value");
            Assert.That(boundBiasIdx, Is.GreaterThan(boundIdx),
                "the bound must be biased by 32768 once, before the loop, for the signed head test");
            Assert.That(headBiasIdx, Is.GreaterThan(boundBiasIdx),
                "the control variable must be biased by 32768 at the loop head");
            Assert.That(cmpIdx, Is.GreaterThan(headBiasIdx),
                "the loop head must compare the biased bound against the biased control variable");
            if (cmpIdx >= 0 && cmpIdx + 1 < mlir.Count)
            {
                Assert.That(mlir.GetOperands(cmpIdx)[0], Is.EqualTo(biasedEndOffset),
                    "the head compare's left operand is the biased bound (continue while bound >= i, signed)");
                Assert.That(mlir.GetKind(cmpIdx + 1), Is.EqualTo((byte)MlirInstructionKind.BranchOnGreaterOrEqual),
                    "the continue branch fires on carry-set (biased bound >= biased i), so a Bcs marker follows the compare");
            }
            Assert.That(bodyAddIdx, Is.GreaterThan(cmpIdx),
                "the loop body (x + i) must be emitted after the loop-head test");
            Assert.That(equalityIdx, Is.GreaterThan(bodyAddIdx),
                "after the body, the control variable must be tested against the final value");
            if (equalityIdx >= 0 && equalityIdx + 2 < mlir.Count)
                Assert.That(KindSlice(mlir, equalityIdx, 3), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnEqual,
                    (byte)MlirInstructionKind.Branch,
                }), "reaching the final value exits the loop (BEQ) before the step can wrap past it");
            Assert.That(stepIdx, Is.GreaterThan(equalityIdx),
                "the control variable must be stepped after the body and the equality exit");
        }
    }

    [Test]
    public void ForLoopCapturesVariableBoundBeforeAssigningControlVariable()
    {
        // `i := 3; for i := 1 to i do ...` runs three times: the final
        // expression reads the control variable's pre-loop value, so the
        // bound must be captured before the initial value overwrites i.
        var mlir = CompilePascal(
            "program Test;\nvar i, x: Integer;\nbegin\n  i := 3;\n  for i := 1 to i do x := x + 1;\nend.",
            out var pool);
        uint iOffset = pool.Intern("i");
        uint oneOffset = pool.Intern("1");
        uint initialOffset = pool.Intern("__for_initial_0");
        uint endOffset = pool.Intern("__for_end_0");

        int initialCaptureIdx = FindAssign(mlir, initialOffset, oneOffset);
        int boundIdx = FindAssign(mlir, endOffset, iOffset);
        int initIdx = FindAssign(mlir, iOffset, initialOffset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(initialCaptureIdx, Is.GreaterThanOrEqualTo(0),
                "the initial value must be captured in its own slot");
            Assert.That(boundIdx, Is.GreaterThan(initialCaptureIdx),
                "the final value is captured after the initial value, in evaluation order");
            Assert.That(initIdx, Is.GreaterThan(boundIdx),
                "the control variable is written only after the bound reading it is captured");
        }
    }

    [Test]
    public void ForDowntoLoopStepsDownAndComparesVariableAgainstBound()
    {
        // `for i := 5 downto 1 do x := x + i` continues while i >= 1
        // (signed), so the loop head compares the biased control
        // variable against the biased bound and the step is a
        // subtraction. The direction rides in the HLIR For payload; a
        // lowering that ignored it would count up forever.
        var mlir = CompilePascal(
            "program Test;\nvar i, x: Integer;\nbegin\n  x := 0;\n  for i := 5 downto 1 do x := x + i;\nend.",
            out var pool);
        uint iOffset = pool.Intern("i");
        uint oneOffset = pool.Intern("1");
        uint biasOffset = pool.Intern("32768");
        uint endOffset = pool.Intern("__for_end_0");
        uint biasedEndOffset = pool.Intern("__for_end_biased_0");

        int headBiasIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, iOffset, biasOffset);
        int cmpIdx = headBiasIdx >= 0
            ? FindKindIndex(mlir, (byte)MlirInstructionKind.Compare, headBiasIdx)
            : -1;
        int stepIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Subtract, iOffset, oneOffset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(headBiasIdx, Is.GreaterThanOrEqualTo(0),
                "the control variable must be biased by 32768 at the loop head");
            Assert.That(cmpIdx, Is.GreaterThan(headBiasIdx),
                "the downto loop head must compare the biased control variable against the biased bound");
            if (cmpIdx >= 0 && cmpIdx + 1 < mlir.Count)
            {
                Assert.That(mlir.GetOperands(cmpIdx)[1], Is.EqualTo(biasedEndOffset),
                    "the head compare's right operand is the biased bound (continue while i >= bound, signed)");
                Assert.That(mlir.GetKind(cmpIdx + 1), Is.EqualTo((byte)MlirInstructionKind.BranchOnGreaterOrEqual),
                    "the continue branch fires on carry-set (biased i >= biased bound)");
            }
            Assert.That(stepIdx, Is.GreaterThan(cmpIdx),
                "the downto step must subtract after the body");
            Assert.That(FindCmpIndex(mlir, iOffset, endOffset), Is.GreaterThan(cmpIdx),
                "the equality exit compares the control variable against the final value after the body");
        }
    }

    [Test]
    public void ForDowntoZeroExitsBeforeSteppingPastZero()
    {
        // `for i := 1 downto 0 do x := x + 1` runs twice and finishes.
        // Stepping after the zero iteration wraps i to 65535, which
        // the unsigned head test still reads as >= 0, so the loop
        // never exits. The equality exit after the body fires when i
        // reaches the final value, before that step.
        var mlir = CompilePascal(
            "program Test;\nvar i, x: Integer;\nbegin\n  x := 0;\n  for i := 1 downto 0 do x := x + 1;\nend.",
            out var pool);
        uint iOffset = pool.Intern("i");
        uint xOffset = pool.Intern("x");
        uint oneOffset = pool.Intern("1");
        uint endOffset = pool.Intern("__for_end_0");

        int bodyAddIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, xOffset, oneOffset);
        int equalityIdx = bodyAddIdx >= 0
            ? FindCmpIndex(mlir, iOffset, endOffset, bodyAddIdx)
            : -1;
        int stepIdx = equalityIdx >= 0
            ? FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Subtract, iOffset, oneOffset, equalityIdx)
            : -1;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(bodyAddIdx, Is.GreaterThanOrEqualTo(0),
                "the loop body must be emitted");
            Assert.That(equalityIdx, Is.GreaterThan(bodyAddIdx),
                "after the body, i must be tested against the final value 0");
            if (equalityIdx >= 0 && equalityIdx + 2 < mlir.Count)
                Assert.That(KindSlice(mlir, equalityIdx, 3), Is.EqualTo(new byte[]
                {
                    (byte)MlirInstructionKind.Compare,
                    (byte)MlirInstructionKind.BranchOnEqual,
                    (byte)MlirInstructionKind.Branch,
                }), "i reaching 0 exits the loop (BEQ) instead of stepping to 65535");
            Assert.That(stepIdx, Is.GreaterThan(equalityIdx),
                "the downward step comes only after the equality exit");
        }
    }

    [Test]
    public void ForNegativeBoundsCompareSigned()
    {
        // `for i := -2 to 2 do x := x + 1` runs five times. The stored
        // -2 is 65534, so an unsigned head test (bound 2 >= i 65534)
        // is false at once and the body never runs. Biasing both
        // sides by 32768 makes the unsigned carry test decide signed
        // order: biased -2 is 32766, biased 2 is 32770.
        var mlir = CompilePascal(
            "program Test;\nvar i, x: Integer;\nbegin\n  x := 0;\n  for i := -2 to 2 do x := x + 1;\nend.",
            out var pool);
        uint iOffset = pool.Intern("i");
        uint xOffset = pool.Intern("x");
        uint oneOffset = pool.Intern("1");
        uint biasOffset = pool.Intern("32768");
        uint endOffset = pool.Intern("__for_end_0");
        uint biasedEndOffset = pool.Intern("__for_end_biased_0");

        int boundBiasIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, endOffset, biasOffset);
        int headBiasIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, iOffset, biasOffset);
        int cmpIdx = headBiasIdx >= 0
            ? FindKindIndex(mlir, (byte)MlirInstructionKind.Compare, headBiasIdx)
            : -1;
        int bodyAddIdx = FindBinaryOpIndex(mlir, (byte)MlirInstructionKind.Add, xOffset, oneOffset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(boundBiasIdx, Is.GreaterThanOrEqualTo(0),
                "the final value must be biased by 32768 before the loop");
            Assert.That(headBiasIdx, Is.GreaterThan(boundBiasIdx),
                "the control variable must be biased by 32768 at the loop head");
            Assert.That(cmpIdx, Is.GreaterThan(headBiasIdx),
                "the loop head must compare the biased values");
            if (cmpIdx >= 0)
                Assert.That(mlir.GetOperands(cmpIdx)[0], Is.EqualTo(biasedEndOffset),
                    "the head compare reads the biased bound, not the raw final value");
            Assert.That(bodyAddIdx, Is.GreaterThan(cmpIdx),
                "the loop body must be emitted after the signed head test");
            Assert.That(FindCmpIndex(mlir, endOffset, iOffset), Is.EqualTo(-1),
                "the raw bound must never be compared unsigned against the raw control variable");
        }
    }

    /// <summary>Builds a program whose only statement is the given one,
    /// over the variables a, b, c, x.</summary>
    private static string ConditionProgram(string statement) =>
        $"program Test;\nvar a, b, c, x: Integer;\nbegin\n  {statement}\nend.";

    /// <summary>Compiles Pascal source through the real frontend and the
    /// HLIR-to-MLIR transformer, returning the MLIR stream and the
    /// frontend's string pool (for interning the names the stream's
    /// operands reference).</summary>
    private static InstList CompilePascal(string source, out StringPool pool)
    {
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        Assert.That(parsed.Hlir.Count, Is.GreaterThan(0), "frontend must produce HLIR");
        pool = frontend.StringPool!;
        return new HlirTreeToMlirTransformer(pool).Transform(parsed.Hlir);
    }

    private static void AssertBitwiseConditionIsEvaluated(string condition, byte opKind, string opName)
    {
        var mlir = CompilePascal(ConditionProgram($"if ({condition}) then x := 1;"), out var pool);
        uint aOffset = pool.Intern("a");
        uint bOffset = pool.Intern("b");
        uint xOffset = pool.Intern("x");
        uint oneOffset = pool.Intern("1");
        uint tmpOffset = pool.Intern("__tmp_0");

        int opIdx = FindKindIndex(mlir, opKind);
        int cmpIdx = FindCmpIndex(mlir, tmpOffset, 0);
        int branchIdx = FindKindIndex(mlir, (byte)MlirInstructionKind.Branch);
        int assignIdx = FindAssign(mlir, xOffset, oneOffset);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(opIdx, Is.GreaterThanOrEqualTo(0),
                $"the {opName} condition must be evaluated to a value, not compared");
            if (opIdx >= 0)
            {
                var opOps = mlir.GetOperands(opIdx);
                Assert.That(opOps[0], Is.EqualTo(aOffset), $"{opName} left operand = a");
                Assert.That(opOps[1], Is.EqualTo(bOffset), $"{opName} right operand = b");
            }
            Assert.That(FindCmpIndex(mlir, aOffset, bOffset), Is.EqualTo(-1),
                "the condition's operands must never be compared against each other");
            Assert.That(cmpIdx, Is.GreaterThan(opIdx),
                "the evaluated result must be compared against zero");
            Assert.That(branchIdx, Is.GreaterThan(cmpIdx),
                "the skip branch follows the zero test");
            if (branchIdx > 0)
                Assert.That(mlir.GetKind(branchIdx - 1), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual),
                    "the skip branch must fire when the result is zero (condition false), so a Transition (BEQ) marker must precede it");
            Assert.That(assignIdx, Is.GreaterThan(branchIdx),
                "the then-arm assignment follows the skip branch");
            if (branchIdx >= 0 && assignIdx >= 0)
            {
                int endLabel = FindLabelAfter(mlir, assignIdx);
                Assert.That(endLabel, Is.GreaterThanOrEqualTo(0), "the if must end in a label");
                if (endLabel >= 0)
                    Assert.That(mlir.GetOperands(branchIdx)[0], Is.EqualTo(mlir.GetBlockId(endLabel)),
                        "the skip branch must target the block opened by the label placed after the then-arm");
            }
        }
    }

    [Test]
    public void IndexedAccessComputesBasePlusIndexTimesElementSize()
    {
        // Drive the real seam: Pascal source with an indexed access
        // (a[i]) goes through the frontend to HLIR and then to MLIR.
        // The indexed access must compute the element address from the
        // base and the index (base + (index - lower bound) * element
        // size) and load through it. Today the frontend emits a
        // BinaryOp with '[' as operator, which the MLIR transformer
        // rejects loudly in a value position — so the program does not
        // compile at all, and no address is ever computed.
        //
        // The assertions name no MLIR kind values: MLIR is getting its
        // own kinds (PR #87, "Spec: MLIR has its own types (#86)"), and
        // pinning borrowed LLIR kinds (Cmp/Add) or a literal kind byte
        // here would break the moment that lands. What is pinned is
        // the shape: an arithmetic instruction computes from the index
        // i, and x is assigned the loaded element — not a comparison
        // result, and not the array base itself.
        string source = "program Test;\n" +
            "var a: array[1..10] of Integer;\n" +
            "var i: Integer;\n" +
            "var x: Integer;\n" +
            "begin\n" +
            "  i := 2;\n" +
            "  x := a[i];\n" +
            "end.";
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        Assert.That(parsed.Hlir.Count, Is.GreaterThan(0), "frontend must produce HLIR");

        // a[i] must not emit a BinaryOp with '[' as operator.
        bool foundBracket = false;
        for (int i = 0; i < parsed.Hlir.Count; i++)
        {
            HlirNode node = parsed.Hlir[i];
            if ((HlirNodeKind)node.Kind == HlirNodeKind.BinaryOp && (char)node.Payload == '[')
            {
                foundBracket = true;
                break;
            }
        }
        Assert.That(foundBracket, Is.False,
            "a[i] must not produce a BinaryOp with '[' as operator; it must compute base + (index - lower bound) * element size");

        var pool = frontend.StringPool!;
        var result = new HlirTreeToMlirTransformer(pool).Transform(parsed.Hlir);

        // The address computation is arithmetic on the index: some
        // instruction that is not a move/control kind takes i as an
        // operand. (Which arithmetic kind is MLIR's own business once
        // PR #87 lands; a comparison kind would not be computing an
        // address, and the end-to-end scenarios pin the values.)
        byte[] nonArithmeticKinds =
        {
            (byte)MlirInstructionKind.Nop,
            (byte)MlirInstructionKind.Label,
            (byte)MlirInstructionKind.Branch,
            (byte)MlirInstructionKind.Assign,
            (byte)MlirInstructionKind.Call,
            (byte)MlirInstructionKind.Output,
            (byte)MlirInstructionKind.Return,
        };
        bool computesFromIndex = false;
        int readIdx = -1;
        uint readResult = 0;
        bool readOffsetFromIndex = false;
        // Slots holding a value computed arithmetically from i: an
        // arithmetic instruction taking i (or an already-derived
        // slot) as an operand, whose result the following
        // Assign(slot, 0) declaration names. The read's offset
        // operand must be one of these slots — computing an offset
        // from i and then reading at a literal offset would
        // otherwise pass every assertion while loading the wrong
        // element.
        var offsetSlots = new HashSet<uint>();
        for (int i = 0; i < result.Count; i++)
        {
            var ops = result.GetOperands(i);
            if (!nonArithmeticKinds.Contains(result.GetKind(i)) &&
                ops.ToArray().Any(op => pool.Resolve(op) == "i"))
                computesFromIndex = true;
            if (!nonArithmeticKinds.Contains(result.GetKind(i)) &&
                ops.ToArray().Any(op => pool.Resolve(op) == "i" || offsetSlots.Contains(op)) &&
                i + 1 < result.Count &&
                result.GetKind(i + 1) == (byte)MlirInstructionKind.Assign)
            {
                var declaration = result.GetOperands(i + 1);
                if (declaration.Length > 1 && declaration[1] == 0)
                    offsetSlots.Add(declaration[0]);
            }
            // IndexedRead operands are [result, base, offset, size]:
            // the read must load from a itself, not merely compute
            // an offset and hand that offset on as the element.
            if (result.GetKind(i) == (byte)MlirInstructionKind.IndexedRead &&
                ops.Length == 4 && pool.Resolve(ops[1]) == "a")
            {
                readIdx = i;
                readResult = ops[0];
                readOffsetFromIndex = offsetSlots.Contains(ops[2]);
            }
        }
        // The loaded element must reach x: an Assign after the read
        // copying the read's result slot into x. The clearing
        // declaration Assign(x, 0) before the read does not count.
        bool assignsLoadedElement = false;
        if (readIdx >= 0)
        {
            for (int i = readIdx + 1; i < result.Count; i++)
            {
                var ops = result.GetOperands(i);
                if (result.GetKind(i) == (byte)MlirInstructionKind.Assign &&
                    ops.Length > 1 && pool.Resolve(ops[0]) == "x" &&
                    ops[1] == readResult)
                    assignsLoadedElement = true;
            }
        }
        using (Assert.EnterMultipleScope())
        {
            Assert.That(computesFromIndex, Is.True,
                "the element address must be computed arithmetically from the index i (base + (index - lower bound) * element size)");
            Assert.That(readIdx, Is.GreaterThanOrEqualTo(0),
                "a[i] must emit an IndexedRead from base a");
            Assert.That(readOffsetFromIndex, Is.True,
                "the IndexedRead offset operand must be the slot the offset computation from i produced, not a literal or unrelated slot");
            Assert.That(assignsLoadedElement, Is.True,
                "x must be assigned the IndexedRead result, not the offset or the array base a");
        }
    }

    [Test]
    public void IndexedWriteCapturesPlainOffsetInItsOwnNamedSlot()
    {
        // A plain identifier or literal index emits no code, so the
        // accumulator still holds whatever the previous statement
        // computed. Capturing that offset in a __tmp_ slot makes the
        // backend treat the capture Assign as an accumulator
        // declaration, and the write then addresses the element the
        // accumulator names instead of the element the index named
        // (a[i] := 7 after x := 2 writes a[2]). Each write must
        // capture its offset in a named slot outside both the
        // __tmp_ accumulator-declaration namespace and the user's
        // namespace; sequential writes reuse that slot once the
        // previous write has consumed its capture, while a nested
        // write in a value expression takes a different one.
        string source = "program Test;\n" +
            "var a: array[0..2] of Integer;\n" +
            "var i: Integer;\n" +
            "var x: Integer;\n" +
            "begin\n" +
            "  i := 1;\n" +
            "  x := 2;\n" +
            "  a[i] := 7;\n" +
            "  a[2] := 9;\n" +
            "end.";
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        var pool = frontend.StringPool!;
        var result = new HlirTreeToMlirTransformer(pool).Transform(parsed.Hlir);

        var captures = new List<string>();
        for (int i = 0; i < result.Count; i++)
        {
            if (result.GetKind(i) != (byte)MlirInstructionKind.IndexedWrite)
                continue;
            var ops = result.GetOperands(i);
            Assert.That(ops.Length, Is.EqualTo(4),
                "IndexedWrite carries base, offset, value, and element size");
            string capture = pool.Resolve(ops[1]);
            captures.Add(capture);

            bool copiesOffset = false;
            for (int j = 0; j < i; j++)
            {
                if (result.GetKind(j) != (byte)MlirInstructionKind.Assign)
                    continue;
                var assignOps = result.GetOperands(j);
                if (assignOps.Length > 1 && assignOps[0] == ops[1])
                    copiesOffset = true;
            }
            Assert.That(copiesOffset, Is.True,
                $"the write offset must be copied into {capture} before the write");
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(captures, Has.Count.EqualTo(2),
                "both indexed writes reach MLIR");
            Assert.That(captures, Has.None.StartsWith("__tmp_"),
                "a __tmp_ capture declares the accumulator instead of copying the offset");
            Assert.That(captures.Distinct().Count(), Is.EqualTo(1),
                "sequential writes reuse the capture slot the previous write released");
            Assert.That(captures, Has.None.EqualTo("i").And.None.EqualTo("x"),
                "the capture slot never shares the user's namespace");
        }
    }

    [Test]
    public void CheckedConversionReachesMlirBeforeIndexedWrite()
    {
        // A wide source stored into a one-byte element must carry
        // its interval through MLIR as explicit data: a
        // CheckedConvert over the value slot, bounds 0 and 255,
        // emitted before the IndexedWrite that consumes the slot.
        // Without it the backend would store the low byte of 300
        // (44) with nothing recording that a check was owed.
        string source = "program Test;\n" +
            "var a: array[0..0] of Byte;\n" +
            "var x: Integer;\n" +
            "begin\n" +
            "  x := 300;\n" +
            "  a[0] := x;\n" +
            "end.";
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        var pool = frontend.StringPool!;
        var result = new HlirTreeToMlirTransformer(pool).Transform(parsed.Hlir);

        int convertIdx = FindKindIndex(result, (byte)MlirInstructionKind.CheckedConvert);
        int writeIdx = FindKindIndex(result, (byte)MlirInstructionKind.IndexedWrite);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(convertIdx, Is.GreaterThanOrEqualTo(0),
                "the checked conversion reaches MLIR");
            Assert.That(writeIdx, Is.GreaterThan(convertIdx),
                "the check runs before the element write");
        }
        var convertOps = result.GetOperands(convertIdx);
        var writeOps = result.GetOperands(writeIdx);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(convertOps.Length, Is.EqualTo(4),
                "CheckedConvert carries result, value, and both bounds");
            Assert.That(pool.Resolve(convertOps[1]), Is.EqualTo("x"),
                "the conversion checks the wide source slot");
            Assert.That(convertOps[2], Is.EqualTo(0u), "lower bound is 0");
            Assert.That(convertOps[3], Is.EqualTo(255u), "upper bound is 255");
            Assert.That(writeOps[2], Is.EqualTo(convertOps[0]),
                "the write stores the checked slot, not the unchecked source");
        }
    }

    [Test]
    public void IndexedWriteCopiesPlainIdentifierAndLiteralOffsetsIntoNamedSlots()
    {
        // The Integer-element test above never exercises a plain
        // offset: its offset is index * element size, a computed temp
        // already in the accumulator. A one-byte element at lower
        // bound 0 makes the offset the index itself, so a[i] and a[2]
        // emit no offset code at all and the accumulator still holds
        // x := 2. The capture Assign must therefore copy the offset
        // slot itself — i for the first write, the literal 2 for the
        // second — into a named slot the backend copies into, never
        // a __tmp_ slot it treats as an accumulator declaration:
        // otherwise a[i] := 7 writes a[2] and a[2] := 9 writes
        // wherever the accumulator points.
        string source = "program Test;\n" +
            "var a: array[0..2] of Byte;\n" +
            "var i: Integer;\n" +
            "var x: Integer;\n" +
            "begin\n" +
            "  i := 1;\n" +
            "  x := 2;\n" +
            "  a[i] := 7;\n" +
            "  a[2] := 9;\n" +
            "end.";
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        var pool = frontend.StringPool!;
        var result = new HlirTreeToMlirTransformer(pool).Transform(parsed.Hlir);

        var captures = new List<string>();
        var copiedOffsets = new List<string>();
        for (int idx = 0; idx < result.Count; idx++)
        {
            if (result.GetKind(idx) != (byte)MlirInstructionKind.IndexedWrite)
                continue;
            var ops = result.GetOperands(idx);
            captures.Add(pool.Resolve(ops[1]));
            // The copy that feeds this write is the latest Assign
            // into the (reused) capture slot before it; earlier
            // writes' copies into the same slot are already consumed.
            string? copiedOffset = null;
            for (int j = 0; j < idx; j++)
            {
                if (result.GetKind(j) != (byte)MlirInstructionKind.Assign)
                    continue;
                var assignOps = result.GetOperands(j);
                if (assignOps.Length > 1 && assignOps[0] == ops[1])
                    copiedOffset = pool.Resolve(assignOps[1]);
            }
            if (copiedOffset != null)
                copiedOffsets.Add(copiedOffset);
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(copiedOffsets, Is.EqualTo(PlainOffsetCopies),
                "each capture copies the plain offset itself, not the accumulator");
            Assert.That(captures, Has.Count.EqualTo(2),
                "both indexed writes reach MLIR");
            Assert.That(captures, Has.None.StartsWith("__tmp_"),
                "a __tmp_ capture declares the accumulator instead of copying the offset");
            Assert.That(captures.Distinct().Count(), Is.EqualTo(1),
                "sequential writes reuse the capture slot the previous write released");
        }
    }

    [Test]
    public void SequentialIndexedWritesReuseOneCaptureSlot()
    {
        // The backend permanently allocates storage per distinct
        // capture name, so a fresh capture per write makes
        // initializing a 65-element Byte array cost 65 array bytes
        // plus 65 capture bytes and exhaust 128-byte RAM, although
        // only one capture is live at a time: each write consumes
        // its captured offset before the next statement begins.
        // Sequential writes in one body must therefore reuse a
        // single capture slot.
        string writes = string.Join("\n",
            Enumerable.Range(0, 65).Select(i => $"  a[{i}] := {i};"));
        string source = "program Test;\n" +
            "var a: array[0..64] of Byte;\n" +
            "begin\n" + writes + "\nend.";
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        var pool = frontend.StringPool!;
        var result = new HlirTreeToMlirTransformer(pool).Transform(parsed.Hlir);

        var captures = IndexedWriteCaptures(result, pool);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(captures, Has.Count.EqualTo(65),
                "every indexed write reaches MLIR");
            Assert.That(captures.Distinct().Count(), Is.EqualTo(1),
                "sequential writes reuse one capture slot instead of allocating one per write");
            Assert.That(captures, Has.None.StartsWith("__tmp_"),
                "a __tmp_ capture declares the accumulator instead of copying the offset");
        }
    }

    [Test]
    public void NestedIndexedWritesAcrossCallablesKeepSeparateCaptureSlots()
    {
        // Reuse must respect live ranges: the main body's write
        // captures its offset, then evaluates F(0), whose write
        // captures its offset, then evaluates G(0), whose write
        // captures its own. All three captures are live at once, so
        // no two may share a slot — a callee writing the caller's
        // capture would silently redirect the caller's write. Once
        // the outer write completes, a later sequential write in
        // the main body reuses the main body's slot again.
        string source = "program Test;\n" +
            "var a: array[0..9] of Integer;\n" +
            "function G(v: Integer): Byte;\n" +
            "begin\n  a[3] := 30;\n  G := v + 7\nend;\n" +
            "function F(v: Integer): Byte;\n" +
            "begin\n  a[2] := G(v);\n  F := v + 8\nend;\n" +
            "begin\n  a[1] := F(0);\n  a[4] := 9;\nend.";
        var frontend = new PascalFrontend();
        var parsed = frontend.ParseToHlir(source);
        var pool = frontend.StringPool!;
        var result = new HlirTreeToMlirTransformer(pool).Transform(parsed.Hlir);

        // Bodies lower in declaration order (G, F), then the main
        // body's two writes.
        var captures = IndexedWriteCaptures(result, pool);
        Assert.That(captures, Has.Count.EqualTo(4),
            "all four indexed writes reach MLIR");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(captures.Take(3).Distinct().Count(), Is.EqualTo(3),
                "captures live across a nested call never share a slot");
            Assert.That(captures[3], Is.EqualTo(captures[2]),
                "a sequential write after the outer write completes reuses its body's slot");
            Assert.That(captures, Has.None.StartsWith("__tmp_"),
                "a __tmp_ capture declares the accumulator instead of copying the offset");
        }
    }

    private static List<string> IndexedWriteCaptures(InstList result, StringPool pool)
    {
        var captures = new List<string>();
        for (int i = 0; i < result.Count; i++)
        {
            if (result.GetKind(i) != (byte)MlirInstructionKind.IndexedWrite)
                continue;
            var ops = result.GetOperands(i);
            Assert.That(ops.Length, Is.EqualTo(4),
                "IndexedWrite carries base, offset, value, and element size");
            captures.Add(pool.Resolve(ops[1]));
        }
        return captures;
    }

    private static int FindKindIndex(InstList mlir, byte kind) => FindKindIndex(mlir, kind, 0);

    private static int FindKindIndex(InstList mlir, byte kind, int startAt)
    {
        for (int i = startAt; i < mlir.Count; i++)
            if (mlir.GetKind(i) == kind) return i;
        return -1;
    }

    private static byte[] KindSlice(InstList mlir, int start, int count)
    {
        var kinds = new byte[count];
        for (int i = 0; i < count; i++)
            kinds[i] = mlir.GetKind(start + i);
        return kinds;
    }

    private static int FindCmpIndex(InstList mlir, uint left, uint right) =>
        FindCmpIndex(mlir, left, right, 0);

    private static int FindCmpIndex(InstList mlir, uint left, uint right, int startAt)
    {
        for (int i = startAt; i < mlir.Count; i++)
        {
            if (mlir.GetKind(i) != (byte)MlirInstructionKind.Compare) continue;
            var ops = mlir.GetOperands(i);
            if (ops.Length == 2 && ops[0] == left && ops[1] == right) return i;
        }
        return -1;
    }

    private static int FindBinaryOpIndex(InstList mlir, byte kind, uint left, uint right) =>
        FindBinaryOpIndex(mlir, kind, left, right, 0);

    private static int FindBinaryOpIndex(InstList mlir, byte kind, uint left, uint right, int startAt)
    {
        for (int i = startAt; i < mlir.Count; i++)
        {
            if (mlir.GetKind(i) != kind) continue;
            var ops = mlir.GetOperands(i);
            if (ops.Length == 2 && ops[0] == left && ops[1] == right) return i;
        }
        return -1;
    }

}