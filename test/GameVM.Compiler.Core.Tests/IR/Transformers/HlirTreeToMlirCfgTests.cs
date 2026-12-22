using System.Collections.Generic;
using NUnit.Framework;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;
using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Hlir;
using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Core.IR.Transformers;

namespace GameVM.Compiler.Core.Tests.IR.Transformers;

/// <summary>
/// Corrected spec for issue #35 (MLIR basic blocks): the MLIR is a CFG,
/// created directly by HlirTreeToMlirTransformer from the HLIR, with zero
/// unnecessary steps between HLIR and MLIR. There is no CfgConstructionPass,
/// no CfgTable, and no second derivation in CompileUseCase.
///
/// The transformer assigns Block IDs at emit time (pre-allocated when a
/// label is created, so Block IDs are in first-mention order, not stream
/// order) and writes branch targets as Block IDs. Block boundaries follow
/// the textbook leader rule: a new block starts at every Label and after
/// every Branch and every Return. Conditional branches carry the
/// Conditional flag, set by the transformer at emit time.
/// </summary>
public class HlirTreeToMlirCfgTests
{
    [Test]
    public void LabelNode_OpensNewBlock()
    {
        // Textbook leader rule: a new block starts at every Label, even
        // one no branch targets. Today an untargeted Label is not a
        // leader, so the Label and the code after it stay in the entry block.
        var pool = new StringPool();
        uint xOffset = pool.Intern("x");
        uint yOffset = pool.Intern("y");
        uint labelOffset = pool.Intern("L9");
        var builder = new HlirBuilder();
        int identX = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int lit1 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 1u, HlirPayloadKind.Immediate);
        int assignX = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identX, lit1);
        int label = builder.Add((byte)HlirNodeKind.Label, 0, labelOffset, HlirPayloadKind.PoolOffset);
        int identY = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int lit2 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 2u, HlirPayloadKind.Immediate);
        int assignY = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identY, lit2);
        builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, assignX, label, assignY);
        var tree = builder.Build();

        InstList mlir = new HlirTreeToMlirTransformer(pool).Transform(tree);

        // Stream: Assign, Label, Assign.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlir.Count, Is.EqualTo(3));
            Assert.That(mlir.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Assign));
            Assert.That(mlir.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Label));
            Assert.That(mlir.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign));
        }
        AssertAllAssigned(mlir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlir.GetBlockId(1), Is.Not.EqualTo(mlir.GetBlockId(0)),
                "the Label must open a new block even though no branch targets it");
            Assert.That(mlir.GetBlockId(2), Is.EqualTo(mlir.GetBlockId(1)),
                "the code after the Label stays in the Label's block");
            Assert.That(DistinctBlockCount(mlir), Is.EqualTo(2));
        }
    }

    [Test]
    public void InstructionAfterUnconditionalBranch_StartsNewBlock()
    {
        // Textbook leader rule: a new block starts after every Branch, so
        // the instruction after an unconditional branch is in a new block.
        // Today it stays in the branch's block unless some branch targets it.
        var pool = new StringPool();
        uint xOffset = pool.Intern("x");
        uint yOffset = pool.Intern("y");
        uint labelOffset = pool.Intern("L1");
        var builder = new HlirBuilder();
        int jump = builder.Add((byte)HlirNodeKind.Jump, 0, labelOffset, HlirPayloadKind.PoolOffset);
        int identX = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int lit1 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 1u, HlirPayloadKind.Immediate);
        int assignX = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identX, lit1);
        int label = builder.Add((byte)HlirNodeKind.Label, 0, labelOffset, HlirPayloadKind.PoolOffset);
        int identY = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int lit2 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 2u, HlirPayloadKind.Immediate);
        int assignY = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identY, lit2);
        builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, jump, assignX, label, assignY);
        var tree = builder.Build();

        InstList mlir = new HlirTreeToMlirTransformer(pool).Transform(tree);

        // Stream: Branch, Assign, Label, Assign.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlir.Count, Is.EqualTo(4));
            Assert.That(mlir.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Branch));
            Assert.That(mlir.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Assign));
            Assert.That(mlir.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Label));
            Assert.That(mlir.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.Assign));
        }
        AssertAllAssigned(mlir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlir.GetBlockId(1), Is.Not.EqualTo(mlir.GetBlockId(0)),
                "the instruction after the unconditional branch must start a new block");
            Assert.That(mlir.GetBlockId(2), Is.Not.EqualTo(mlir.GetBlockId(1)),
                "the Label must open its own block");
            Assert.That(mlir.GetBlockId(3), Is.EqualTo(mlir.GetBlockId(2)),
                "the code after the Label stays in the Label's block");
            Assert.That(DistinctBlockCount(mlir), Is.EqualTo(3));
            Assert.That((int)mlir.GetOperand(0, 0), Is.EqualTo(mlir.GetBlockId(2)),
                "the branch must target the Label's block by Block ID");
            Assert.That(((InstructionFlag)mlir.GetFlags(0)).HasFlag(InstructionFlag.Terminator), Is.True,
                "the branch must terminate its block");
            Assert.That(((InstructionFlag)mlir.GetFlags(0)).HasFlag(InstructionFlag.Conditional), Is.False,
                "an unconditional branch must not carry the Conditional flag");
        }
    }

    [Test]
    public void CodeAfterReturn_StartsNewBlock()
    {
        // Textbook leader rule: a new block starts after every Return, so
        // code after a Return is in a new block. Today a Return is not a
        // terminator and the code after it stays in the same block.
        var pool = new StringPool();
        uint xOffset = pool.Intern("x");
        uint yOffset = pool.Intern("y");
        var builder = new HlirBuilder();
        int identX = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int lit1 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 1u, HlirPayloadKind.Immediate);
        int assignX = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identX, lit1);
        int ret = builder.Add((byte)HlirNodeKind.Return, 0, 0, HlirPayloadKind.None);
        int identY = builder.Add((byte)HlirNodeKind.Identifier, 0, yOffset, HlirPayloadKind.PoolOffset);
        int lit2 = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 2u, HlirPayloadKind.Immediate);
        int assignY = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identY, lit2);
        builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, assignX, ret, assignY);
        var tree = builder.Build();

        InstList mlir = new HlirTreeToMlirTransformer(pool).Transform(tree);

        // Stream: Assign, Return, Assign.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlir.Count, Is.EqualTo(3));
            Assert.That(mlir.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Assign));
            Assert.That(mlir.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Return));
            Assert.That(mlir.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Assign));
        }
        AssertAllAssigned(mlir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlir.GetBlockId(2), Is.Not.EqualTo(mlir.GetBlockId(1)),
                "the code after the Return must start a new block");
            Assert.That(mlir.GetBlockId(1), Is.EqualTo(mlir.GetBlockId(0)),
                "the Return itself stays in its block");
            Assert.That(DistinctBlockCount(mlir), Is.EqualTo(2));
        }
    }

    [Test]
    public void EveryBranchOperand_NamesTargetBlockById()
    {
        // Every branch operand is the Block ID of the block its target
        // Label opens, never the label's StringPool offset. The operand
        // must name a block whose first instruction is that Label.
        InstList mlir = TransformWhileLoop();

        AssertAllAssigned(mlir);
        for (int i = 0; i < mlir.Count; i++)
        {
            if ((MlirInstructionKind)mlir.GetKind(i) != MlirInstructionKind.Branch) continue;
            int targetBlock = (int)mlir.GetOperand(i, 0);
            int targetIdx = FirstIndexOfBlock(mlir, targetBlock);
            using (Assert.EnterMultipleScope())
            {
                Assert.That(targetIdx, Is.GreaterThanOrEqualTo(0),
                    $"branch at {i} must target a block that exists in the stream");
                Assert.That(mlir.GetKind(targetIdx), Is.EqualTo((byte)MlirInstructionKind.Label),
                    $"branch at {i} must target the Label that opens block {targetBlock}");
            }
        }
    }

    [Test]
    public void EveryInstruction_CarriesAssignedBlockId()
    {
        // Every instruction in the MLIR stream carries an assigned
        // (nonzero) Block ID: no instruction is left Unassigned.
        foreach (InstList mlir in new[] { TransformWhileLoop(), TransformIfElse() })
            AssertAllAssigned(mlir);
    }

    [Test]
    public void BlocksAreAssignedForBranchingProgram()
    {
        // A branching program (a while loop) lowered to MLIR comes out
        // with real basic blocks: every instruction assigned to a block,
        // the loop split into header/body/exit, and each branch naming
        // its target block by Block ID. Block IDs are in first-mention
        // order: the exit label is created before the body block opens,
        // so the exit block's ID is lower than the body block's ID.
        InstList mlir = TransformWhileLoop();

        // Baseline shape (same as the transformer's own While test):
        // Label, Cmp, Transition, Branch, Assign, Branch, Label.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlir.Count, Is.EqualTo(7));
            Assert.That(mlir.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Label));
            Assert.That(mlir.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.Compare));
            Assert.That(mlir.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual));
            Assert.That(mlir.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.Branch));
            Assert.That(mlir.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Assign));
            Assert.That(mlir.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Branch));
            Assert.That(mlir.GetKind(6), Is.EqualTo((byte)MlirInstructionKind.Label));
        }
        AssertAllAssigned(mlir);

        // The two branches terminate their blocks.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((InstructionFlag)mlir.GetFlags(3)).HasFlag(InstructionFlag.Terminator), Is.True,
                "the conditional exit branch must terminate the header block");
            Assert.That(((InstructionFlag)mlir.GetFlags(5)).HasFlag(InstructionFlag.Terminator), Is.True,
                "the back-edge branch must terminate the body block");
        }

        // Each branch targets its block by Block ID: the exit branch
        // targets the exit block (last instruction), the back-edge
        // targets the header block (first instruction).
        using (Assert.EnterMultipleScope())
        {
            Assert.That((int)mlir.GetOperand(3, 0), Is.EqualTo(mlir.GetBlockId(6)),
                "the exit branch must target the exit block by Block ID");
            Assert.That((int)mlir.GetOperand(5, 0), Is.EqualTo(mlir.GetBlockId(0)),
                "the back-edge branch must target the header block by Block ID");
        }

        // Three blocks: header [0..3], body [4..5], exit [6].
        using (Assert.EnterMultipleScope())
        {
            Assert.That(DistinctBlockCount(mlir), Is.EqualTo(3), "the loop has three blocks: header, body, exit");
            Assert.That(mlir.GetBlockId(6), Is.LessThan(mlir.GetBlockId(4)),
                "the exit block's ID must be lower than the body block's ID (first-mention order)");
        }
    }

    [Test]
    public void ConditionalBranch_CarriesConditionalFlag()
    {
        // The transformer sets the Conditional flag on conditional
        // branches at emit time, when it knows the branch can fall
        // through. The back-edge is unconditional and must not carry it.
        InstList mlir = TransformWhileLoop();

        // Shape is pinned by BlocksAreAssignedForBranchingProgram: the
        // conditional exit branch is at 3 (preceded by the Transition
        // at 2), the unconditional back-edge at 5.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((InstructionFlag)mlir.GetFlags(3)).HasFlag(InstructionFlag.Conditional), Is.True,
                "the conditional exit branch must carry the Conditional flag");
            Assert.That(((InstructionFlag)mlir.GetFlags(5)).HasFlag(InstructionFlag.Conditional), Is.False,
                "the unconditional back-edge must not carry the Conditional flag");
        }
    }

    [Test]
    public void IfElse_ConditionalBranchCarriesFlag_EndJumpDoesNot()
    {
        // An if/else lowers to a conditional branch to the else arm and
        // an unconditional jump to the end label. Only the conditional
        // branch carries the Conditional flag. The condition is x <> 0,
        // so the else branch fires when x = 0: BEQ, selected by the
        // Transition marker after the compare.
        InstList mlir = TransformIfElse();

        // Stream: Cmp, Transition, Branch, Assign, Branch, Label, Assign, Label.
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mlir.Count, Is.EqualTo(8));
            Assert.That(mlir.GetKind(0), Is.EqualTo((byte)MlirInstructionKind.Compare));
            Assert.That(mlir.GetKind(1), Is.EqualTo((byte)MlirInstructionKind.BranchOnEqual));
            Assert.That(mlir.GetKind(2), Is.EqualTo((byte)MlirInstructionKind.Branch));
            Assert.That(mlir.GetKind(3), Is.EqualTo((byte)MlirInstructionKind.Assign));
            Assert.That(mlir.GetKind(4), Is.EqualTo((byte)MlirInstructionKind.Branch));
            Assert.That(mlir.GetKind(5), Is.EqualTo((byte)MlirInstructionKind.Label));
            Assert.That(mlir.GetKind(6), Is.EqualTo((byte)MlirInstructionKind.Assign));
            Assert.That(mlir.GetKind(7), Is.EqualTo((byte)MlirInstructionKind.Label));
        }
        AssertAllAssigned(mlir);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(((InstructionFlag)mlir.GetFlags(2)).HasFlag(InstructionFlag.Conditional), Is.True,
                "the branch to the else arm must carry the Conditional flag");
            Assert.That(((InstructionFlag)mlir.GetFlags(4)).HasFlag(InstructionFlag.Conditional), Is.False,
                "the jump to the end label must not carry the Conditional flag");
            Assert.That((int)mlir.GetOperand(2, 0), Is.EqualTo(mlir.GetBlockId(5)),
                "the conditional branch must target the else block by Block ID");
            Assert.That((int)mlir.GetOperand(4, 0), Is.EqualTo(mlir.GetBlockId(7)),
                "the end jump must target the end block by Block ID");
        }
    }

    [Test]
    public void Transform_JumpToMissingLabel_Throws()
    {
        // A Jump naming a label with no Label instruction in the stream
        // is malformed: the transformer must fail loudly rather than
        // emit a branch to nowhere.
        var pool = new StringPool();
        uint labelOffset = pool.Intern("L_missing");
        var builder = new HlirBuilder();
        int jump = builder.Add((byte)HlirNodeKind.Jump, 0, labelOffset, HlirPayloadKind.PoolOffset);
        builder.Add((byte)HlirNodeKind.Block, 0, 0, HlirPayloadKind.None, jump);
        var tree = builder.Build();

        var ex = Assert.Throws<GameVmException>(() => new HlirTreeToMlirTransformer(pool).Transform(tree));
        Assert.That(ex!.ErrorCode, Is.EqualTo(ErrorCode.UnhandledInstruction));
    }

    /// <summary>Builds the while-loop program of BlocksAreAssignedForBranchingProgram:
    /// while x &lt;&gt; 0 do x := 0. Returns the lowered MLIR.</summary>
    private static InstList TransformWhileLoop()
    {
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");

        // Body of while: x := 0
        int identBody = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litBody = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 0u, HlirPayloadKind.Immediate);
        int assign = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identBody, litBody);

        // Condition: x <> 0
        int identCond = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litCond = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 0u, HlirPayloadKind.Immediate);
        int binOpNe = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'!', HlirPayloadKind.Immediate, identCond, litCond);

        // While node: 2 children — condition + body
        builder.Add((byte)HlirNodeKind.While, 0, 0, HlirPayloadKind.None, binOpNe, assign);

        return new HlirTreeToMlirTransformer(pool).Transform(builder.Build());
    }

    /// <summary>Builds an if/else program: if x &lt;&gt; 0 then x := 1 else x := 2.
    /// Returns the lowered MLIR.</summary>
    private static InstList TransformIfElse()
    {
        var pool = new StringPool();
        var builder = new HlirBuilder();
        uint xOffset = pool.Intern("x");

        // Condition: x <> 0
        int identCond = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litCond = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 0u, HlirPayloadKind.Immediate);
        int cond = builder.Add((byte)HlirNodeKind.BinaryOp, 0, (uint)'!', HlirPayloadKind.Immediate, identCond, litCond);

        // Then arm: x := 1
        int identThen = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litThen = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 1u, HlirPayloadKind.Immediate);
        int then = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identThen, litThen);

        // Else arm: x := 2
        int identElse = builder.Add((byte)HlirNodeKind.Identifier, 0, xOffset, HlirPayloadKind.PoolOffset);
        int litElse = builder.Add((byte)HlirNodeKind.LiteralInt, 0, 2u, HlirPayloadKind.Immediate);
        int els = builder.Add((byte)HlirNodeKind.Assign, 0, 0, HlirPayloadKind.None, identElse, litElse);

        // If node: 3 children — condition + then + else
        builder.Add((byte)HlirNodeKind.If, 0, 0, HlirPayloadKind.None, cond, then, els);

        return new HlirTreeToMlirTransformer(pool).Transform(builder.Build());
    }

    private static int FirstIndexOfBlock(InstList mlir, int blockId)
    {
        for (int i = 0; i < mlir.Count; i++)
            if (mlir.GetBlockId(i) == blockId) return i;
        return -1;
    }

    private static int DistinctBlockCount(InstList mlir)
    {
        var seen = new HashSet<int>();
        for (int i = 0; i < mlir.Count; i++)
            seen.Add(mlir.GetBlockId(i));
        return seen.Count;
    }

    private static void AssertAllAssigned(InstList mlir)
    {
        for (int i = 0; i < mlir.Count; i++)
            Assert.That(mlir.GetBlockId(i), Is.Not.Zero, $"instruction {i} must be assigned to a block");
    }
}
