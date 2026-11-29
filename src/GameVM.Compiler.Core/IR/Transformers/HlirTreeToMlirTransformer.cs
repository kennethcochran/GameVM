using System;
using System.Collections.Generic;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Hlir;
using GameVM.Compiler.Core.IR.SlabProcessing;
using GameVM.Compiler.Core.IR.Soa;

namespace GameVM.Compiler.Core.IR.Transformers;

/// <summary>
/// Lowers an AoS HLIR semantic tree (<see cref="HlirTree"/>) into a flat MLIR
/// instruction stream (<see cref="InstList"/>). This is the boundary where the
/// semantic tree becomes an imperative, target-agnostic instruction list.
///
/// Expressions are lowered to temporaries: every non-trivial expression is evaluated
/// into a fresh temp slot, so a BinaryOp operand is always a name (temp) or a literal
/// immediate. Names are StringPool offsets; literal integer immediates pass through
/// as the numeric value.
///
/// Branch polarity: branches are branch-to-target-when-true. The MLIR stream carries
/// branch polarity explicitly; the backend resolves the exact 6502 conditional from
/// the comparison op and an optional <see cref="LlirInstructionKind.Transition"/> marker.
/// </summary>
public sealed class HlirTreeToMlirTransformer
{
    private readonly StringPool _pool = null!;
    private int _labelCounter;
    private int _tempCounter;
    private int _functionDepth;

    // Diagnostic-context keys shared by every GameVmException this
    // transformer throws: one declaration so the literals are not
    // duplicated at each throw site.
    private const string TreeIndexKey = "TreeIndex";
    private const string HlirKindKey = "HlirKind";



    public HlirTreeToMlirTransformer(StringPool stringPool)
    {
        _pool = stringPool ?? throw new ArgumentNullException(nameof(stringPool));
    }

    /// <summary>Lower the semantic HLIR tree to a flat MLIR instruction list.</summary>
    public InstList Transform(HlirTree tree)
    {
        if (tree.Count == 0)
            return new InstList(Array.Empty<byte>(), Array.Empty<ushort>(), Array.Empty<ushort>(), Array.Empty<uint>(), Array.Empty<uint>(), Array.Empty<uint>(), Array.Empty<int>(), 0, 0);

        var builder = new InstListBuilder();
        _labelCounter = 0;
        _tempCounter = 0;
        int rootIdx = tree.Count - 1;

        ProcessNode(tree, rootIdx, builder);

        InstList list = builder.Build();
        AssignBlocks(list);
        return list;
    }

    // Turns the flat stream into a real CFG: every branch terminates its
    // block, every instruction is assigned a Block ID by CfgConstructionPass,
    // and every branch target is rewritten from the target label's StringPool
    // offset to the stable Block ID of the block that label opens. The pass
    // assigns the Block IDs in place; the CfgTable it returns is rebuilt
    // (and kept, as the per-compilation CFG) by CompileUseCase.
    private static void AssignBlocks(InstList list)
    {
        if (list.Count == 0)
            return;

        Dictionary<uint, int> labelIndexByOffset = BuildLabelIndex(list);
        FlagBranchTerminators(list);
        new CfgConstructionPass(list).Build(terminatorIdx => Successors(list, labelIndexByOffset, terminatorIdx));
        RewriteBranchTargets(list, labelIndexByOffset);
    }

    // Maps each label's pool offset to the index of its Label instruction.
    // The first Label wins when a pool offset is interned twice.
    private static Dictionary<uint, int> BuildLabelIndex(InstList list)
    {
        var labelIndexByOffset = new Dictionary<uint, int>();
        for (int i = 0; i < list.Count; i++)
        {
            if (list.GetKind(i) == (byte)MlirInstructionKind.Label && list.GetArgCount(i) >= 1)
            {
                uint offset = list.GetOperand(i, 0);
                if (!labelIndexByOffset.ContainsKey(offset))
                    labelIndexByOffset[offset] = i;
            }
        }
        return labelIndexByOffset;
    }

    // A branch terminates its block.
    private static void FlagBranchTerminators(InstList list)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list.GetKind(i) == (byte)MlirInstructionKind.Branch)
                list.SetFlags(i, (ushort)(list.GetFlags(i) | (ushort)InstructionFlag.Terminator));
        }
    }

    // Successors of a terminator: the branch target, plus the fall-through
    // instruction when the branch is conditional
    // (CfgConstructionPass.BranchIsConditional — the same rule the backend
    // uses to decide between a conditional Branch and an unconditional
    // Jump). A branch naming a label with no Label instruction, or
    // carrying no target operand, is malformed MLIR and fails loudly
    // here, never silently.
    private static int[] Successors(InstList list, Dictionary<uint, int> labelIndexByOffset, int terminatorIdx)
    {
        if (list.GetKind(terminatorIdx) != (byte)MlirInstructionKind.Branch)
            return Array.Empty<int>();
        if (list.GetArgCount(terminatorIdx) < 1)
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                "HlirTreeToMlirTransformer found a Branch with no target operand at MLIR index " +
                $"{terminatorIdx}.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    ["SlabIndex"] = terminatorIdx,
                });
        uint labelOffset = list.GetOperand(terminatorIdx, 0);
        if (!labelIndexByOffset.TryGetValue(labelOffset, out int targetIdx))
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                "HlirTreeToMlirTransformer found a Branch at MLIR index " +
                $"{terminatorIdx} targeting label pool offset {labelOffset}, which has no " +
                "Label instruction in this stream.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    ["SlabIndex"] = terminatorIdx,
                    ["LabelPoolOffset"] = labelOffset,
                });
        bool conditional = CfgConstructionPass.BranchIsConditional(list, terminatorIdx);
        if (conditional && terminatorIdx + 1 < list.Count)
            return new[] { targetIdx, terminatorIdx + 1 };
        return new[] { targetIdx };
    }

    // Rewrites each branch target from the label's pool offset to the
    // Block ID of the block the label opens.
    private static void RewriteBranchTargets(InstList list, Dictionary<uint, int> labelIndexByOffset)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (list.GetKind(i) != (byte)MlirInstructionKind.Branch)
                continue;
            uint labelOffset = list.GetOperand(i, 0);
            int targetIdx = labelIndexByOffset[labelOffset];
            list.SetOperand(i, 0, (uint)list.GetBlockId(targetIdx));
        }
    }

    private void ProcessNode(HlirTree tree, int idx, InstListBuilder builder)
    {
        var node = tree[idx];

        // A bare expression in statement position (e.g. a single-statement
        // branch not wrapped in a Block): evaluate it and discard the
        // result — the semantics of an expression statement.
        if (IsExpressionKind((HlirNodeKind)node.Kind))
        {
            EvaluateExpression(tree, idx, builder, out _);
            return;
        }

        switch ((HlirNodeKind)node.Kind)
        {
            case HlirNodeKind.FunctionDeclaration:
                // A nested callable (declared inside the program or an
                // enclosing function) sits in the enclosing body's
                // instruction stream, but its body may only be entered via
                // a Call. Emit an unconditional branch over it so
                // sequential execution — above all the program entry path,
                // which a Pascal program reaches before its own statements
                // when declarations come first — can never fall through
                // into the body and hit its CalleeReturn (an RTS) with no
                // return address on the stack. The outermost declaration
                // is the entry itself and is never skipped.
                string? afterFnLabel = null;
                if (_functionDepth > 0)
                {
                    afterFnLabel = $"L_after_fn_{_labelCounter++}";
                    builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, _pool.Intern(afterFnLabel));
                }
                builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, node.Payload);
                var bodyChildren = tree.Children(idx);
                if (bodyChildren.Length > 0)
                {
                    _functionDepth++;
                    try
                    {
                        ProcessNode(tree, ChildIndex(tree, idx, 0), builder);
                    }
                    finally
                    {
                        _functionDepth--;
                    }
                }
                if (afterFnLabel != null)
                    builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(afterFnLabel));
                break;

            case HlirNodeKind.Assign:
                ProcessAssign(tree, idx, builder);
                break;

            case HlirNodeKind.If:
                ProcessIf(tree, idx, builder);
                break;

            case HlirNodeKind.While:
                ProcessWhile(tree, idx, builder);
                break;

            case HlirNodeKind.Repeat:
                ProcessRepeat(tree, idx, builder);
                break;

            case HlirNodeKind.Case:
                ProcessCase(tree, idx, builder);
                break;

            case HlirNodeKind.For:
                ProcessFor(tree, idx, builder);
                break;

            case HlirNodeKind.Return:
                ProcessReturn(tree, idx, builder);
                break;
            case HlirNodeKind.Label:
                builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, node.Payload);
                break;

            case HlirNodeKind.Jump:
                builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, node.Payload);
                break;

            case HlirNodeKind.Call:
                ProcessCallStatement(tree, idx, builder);
                break;

            case HlirNodeKind.ExpressionStatement:
                var ch = tree.Children(idx);
                if (ch.Length > 0)
                    EvaluateExpression(tree, ChildIndex(tree, idx, 0), builder, out _);
                break;

            case HlirNodeKind.Output:
                // Dedicated MLIR kind (not Nop): benign no-ops and unlowered
                // output must stay distinguishable downstream, because a
                // target without a console has to reject output loudly while
                // a Nop is simply skipped.
                builder.Add((byte)MlirInstructionKind.Output, InstructionFlag.None, 0, node.Payload);
                break;

            case HlirNodeKind.Nop:
                builder.Add((byte)MlirInstructionKind.Nop, InstructionFlag.None, 0);
                break;

            case HlirNodeKind.VariableDeclaration:
                ProcessVariableDeclaration(tree, idx, builder);
                break;

            case HlirNodeKind.Block:
                var blockChildren = tree.Children(idx);
                for (int i = 0; i < blockChildren.Length; i++)
                    ProcessNode(tree, ChildIndex(tree, idx, i), builder);
                break;

            default:
                // Fail loud at the point of ignorance: an HLIR construct with
                // no lowering must never vanish silently into the MLIR stream.
                throw UnhandledNode(idx, node);
        }
    }

    private static bool IsExpressionKind(HlirNodeKind kind) => kind switch
    {
        HlirNodeKind.BinaryOp or HlirNodeKind.UnaryOp or HlirNodeKind.Identifier
            or HlirNodeKind.LiteralInt or HlirNodeKind.LiteralBool or HlirNodeKind.LiteralString => true,
        _ => false,
    };

    private static GameVmException UnhandledNode(int idx, HlirNode node) =>
        new(
            ErrorCode.UnhandledInstruction,
            $"HlirTreeToMlirTransformer has no MLIR lowering for HLIR node " +
            $"kind '{(HlirNodeKind)node.Kind}' (kind 0x{node.Kind:X2}) at tree index {idx}.",
            ErrorSeverity.Error,
            new Dictionary<string, object?>
            {
                [TreeIndexKey] = idx,
                [HlirKindKey] = ((HlirNodeKind)node.Kind).ToString(),
                ["HlirKindByte"] = node.Kind,
            });

    private static int ChildIndex(HlirTree tree, int parentIdx, int offset)
    {
        var children = tree.Children(parentIdx);
        return offset < children.Length ? children[offset] : -1;
    }

    private void ProcessAssign(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 1) return;

        int targetIdx = ChildIndex(tree, idx, 0);
        int valueIdx = children.Length > 1 ? ChildIndex(tree, idx, 1) : -1;

        var targetNode = tree[targetIdx];
        uint targetOffset = targetNode.Payload;

        if (valueIdx < 0)
        {
            builder.Add((byte)MlirInstructionKind.Assign, InstructionFlag.None, 0, targetOffset, 0);
            return;
        }

        uint valueSlot = EvaluateExpression(tree, valueIdx, builder, out _);
        builder.Add((byte)MlirInstructionKind.Assign, InstructionFlag.None, 0, targetOffset, valueSlot);
    }
    private uint EvaluateExpression(HlirTree tree, int idx, InstListBuilder builder, out bool isImmediate)
    {
        var node = tree[idx];
        switch ((HlirNodeKind)node.Kind)
        {
            case HlirNodeKind.LiteralInt:
                // Pass the StringPool offset of the literal text; the backend
                // resolver classifies it (numeric -> immediate, name -> zp).
                isImmediate = true;
                return node.Payload;


            case HlirNodeKind.LiteralBool:
                isImmediate = true;
                return node.Payload;

            case HlirNodeKind.LiteralString:
            case HlirNodeKind.Identifier:
                isImmediate = false;
                return node.Payload;

            case HlirNodeKind.Call:
                {
                    string temp = NewTemp();
                    uint tempOffset = _pool.Intern(temp);
                    ProcessCallStatement(tree, idx, builder);
                    builder.Add((byte)MlirInstructionKind.Assign, InstructionFlag.None, 0, tempOffset, 0);
                    isImmediate = false;
                    return tempOffset;
                }

            case HlirNodeKind.BinaryOp:
                {
                    var children = tree.Children(idx);
                    if (children.Length < 2)
                    {
                        isImmediate = true;
                        return 0;
                    }

                    int leftIdx = ChildIndex(tree, idx, 0);
                    int rightIdx = ChildIndex(tree, idx, 1);
                    uint leftSlot = EvaluateExpression(tree, leftIdx, builder, out _);
                    uint rightSlot = EvaluateExpression(tree, rightIdx, builder, out _);
                    char op = (char)node.Payload;

                    string temp = NewTemp();
                    uint tempOffset = _pool.Intern(temp);
                    byte kind = ArithToMlirKind(op);
                    if (kind != (byte)MlirInstructionKind.Nop)
                    {
                        builder.Add(kind, InstructionFlag.None, 0, leftSlot, rightSlot);
                        builder.Add((byte)MlirInstructionKind.Assign, InstructionFlag.None, 0, tempOffset, 0);
                    }
                    else
                    {
                        builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, leftSlot, rightSlot);
                        builder.Add((byte)MlirInstructionKind.Assign, InstructionFlag.None, 0, tempOffset, 1);
                    }

                    isImmediate = false;
                    return tempOffset;
                }

            case HlirNodeKind.UnaryOp:
                {
                    // Unary minus: -x == 0 - x. Reuses the existing Sub lowering so
                    // the operand flows through the normal Load/Sub path.
                    // `not` x complements the operand: BitwiseNot over the
                    // operand slot, the same temp sequence as the other
                    // compute ops. Any other unary op is unsupported: fail
                    // loudly rather than silently evaluating to 0.
                    var children = tree.Children(idx);
                    if (children.Length < 1 || ((char)node.Payload != '-' && (char)node.Payload != '!'))
                    {
                        throw new GameVmException(
                            ErrorCode.UnhandledInstruction,
                            $"HlirTreeToMlirTransformer has no MLIR lowering for unary operator " +
                            $"'{(char)node.Payload}' at tree index {idx}; only unary minus and `not` are supported.",
                            ErrorSeverity.Error,
                            new Dictionary<string, object?>
                            {
                                [TreeIndexKey] = idx,
                                [HlirKindKey] = nameof(HlirNodeKind.UnaryOp),
                                ["Operator"] = ((char)node.Payload).ToString(),
                            });
                    }

                    uint operandSlot = EvaluateExpression(tree, children[0], builder, out _);

                    string temp = NewTemp();
                    uint tempOffset = _pool.Intern(temp);
                    if ((char)node.Payload == '!')
                    {
                        builder.Add((byte)LlirInstructionKind.BitwiseNot, InstructionFlag.None, 0, operandSlot);
                    }
                    else
                    {
                        // The Sub carries WideResult: negation is a 16-bit
                        // operation, so its result temp is two slots wide
                        // regardless of the operand's width (matching the
                        // constant fold, where -5 is 65531). Without the
                        // flag the width inference would see Sub(0, y)
                        // with two narrow operands and lower a single-byte
                        // Sub, producing 251 for y = 5. A source-written
                        // binary Sub never carries the flag.
                        uint zeroSlot = _pool.Intern("0");
                        builder.Add((byte)LlirInstructionKind.Sub, InstructionFlag.WideResult, 0, zeroSlot, operandSlot);
                    }
                    builder.Add((byte)MlirInstructionKind.Assign, InstructionFlag.None, 0, tempOffset, 0);

                    isImmediate = false;
                    return tempOffset;
                }

            default:
                isImmediate = true;
                return 0;
        }
    }

    private static byte ArithToMlirKind(char op)
    {
        return op switch
        {
            '+' => (byte)LlirInstructionKind.Add,
            '-' => (byte)LlirInstructionKind.Sub,
            '*' => (byte)LlirInstructionKind.Multiply,
            '/' => (byte)LlirInstructionKind.Sub,
            '&' => (byte)LlirInstructionKind.BitwiseAnd,
            '|' => (byte)LlirInstructionKind.BitwiseOr,
            _ => (byte)MlirInstructionKind.Nop
        };
    }

    private string NewTemp()
    {
        return $"__tmp_{_tempCounter++}";
    }

    private void ProcessCallStatement(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        uint funcOffset = tree[idx].Payload;
        var argSlots = new List<uint>();
        for (int i = 0; i < children.Length; i++)
        {
            int argIdx = ChildIndex(tree, idx, i);
            argSlots.Add(EvaluateExpression(tree, argIdx, builder, out _));
        }

        var ops = new uint[1 + argSlots.Count];
        ops[0] = funcOffset;
        for (int i = 0; i < argSlots.Count; i++)
            ops[i + 1] = argSlots[i];

        builder.Add((byte)MlirInstructionKind.Call, InstructionFlag.None, 0, ops);
    }

    private static void ProcessVariableDeclaration(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 1) return;

        int nameIdx = ChildIndex(tree, idx, 0);
        var nameNode = tree[nameIdx];
        uint nameOffset = nameNode.Payload;

        builder.Add((byte)MlirInstructionKind.Assign, InstructionFlag.None, 0, nameOffset, 0);
    }

    private void ProcessReturn(HlirTree tree, int idx, InstListBuilder builder)
    {
        // The outermost function declaration is the program entry, so a
        // return at that level stays unflagged. A return inside any nested
        // function body is a callee return and gets the flag, so backends
        // emit a subroutine return instead of the entry halt.
        var flags = _functionDepth > 1 ? InstructionFlag.CalleeReturn : InstructionFlag.None;
        var children = tree.Children(idx);
        if (children.Length == 0)
        {
            builder.Add((byte)MlirInstructionKind.Return, flags, 0);
            return;
        }

        int valueIdx = ChildIndex(tree, idx, 0);
        uint valueSlot = EvaluateExpression(tree, valueIdx, builder, out _);
        builder.Add((byte)MlirInstructionKind.Return, flags, 0, valueSlot);
    }

    private void ProcessIf(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 2) return;

        int condIdx = ChildIndex(tree, idx, 0);
        int thenIdx = ChildIndex(tree, idx, 1);
        int elseIdx = children.Length > 2 ? ChildIndex(tree, idx, 2) : -1;

        string endLabel = $"L_if_end_{_labelCounter++}";

        if (elseIdx < 0)
        {
            EmitConditionalBranch(tree, condIdx, builder, endLabel, invert: true);
            ProcessNode(tree, thenIdx, builder);
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(endLabel));
        }
        else
        {
            string elseLabel = $"L_else_{_labelCounter++}";
            EmitConditionalBranch(tree, condIdx, builder, elseLabel, invert: false);
            ProcessNode(tree, thenIdx, builder);
            builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, _pool.Intern(endLabel));
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(elseLabel));
            ProcessNode(tree, elseIdx, builder);
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(endLabel));
        }
    }

    private void ProcessWhile(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 2) return;

        int condIdx = ChildIndex(tree, idx, 0);
        int bodyIdx = ChildIndex(tree, idx, 1);

        string loopLabel = $"L_while_{_labelCounter++}";
        string endLabel = $"L_while_end_{_labelCounter++}";

        builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(loopLabel));
        EmitConditionalBranch(tree, condIdx, builder, endLabel, invert: true);
        ProcessNode(tree, bodyIdx, builder);
        builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, _pool.Intern(loopLabel));
        builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(endLabel));
    }

    private void ProcessCase(HlirTree tree, int idx, InstListBuilder builder)
    {
        // Case children are flat: [selector, label, arm, label, arm, ...,
        // (else)]. Each label is tested in source order with Cmp(selector,
        // label) + a Branch skipping the arm when the selector differs — the
        // '=' relation's skip branch is BNE, so no Transition marker, the
        // same machinery `if x = n` uses with invert=true. Each arm ends in
        // an unconditional Branch to the shared end label. The else arm sits
        // in the fall-through position after the last test; with no else the
        // last skip branch lands on the end label itself.
        //
        // Consecutive pairs sharing one arm index are a multi-label branch
        // (`1, 2: ...`): the HLIR repeats the arm index once per label.
        // Such a group is lowered so the arm body is emitted ONCE — after
        // the group's first test, with the group's remaining tests placed
        // after the arm and jumping back to it. Emitting the body per
        // label multiplies the output, and an arm holding another
        // multi-label case multiplies again at every nesting level.
        var children = tree.Children(idx);
        if (children.Length < 3)
        {
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"HlirTreeToMlirTransformer has no MLIR lowering for a Case node with " +
                $"{children.Length} children at tree index {idx}; a case needs a selector " +
                "and at least one label/arm pair.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    [TreeIndexKey] = idx,
                    [HlirKindKey] = nameof(HlirNodeKind.Case),
                });
        }

        int selectorIdx = ChildIndex(tree, idx, 0);
        ValidateCaseSelector(tree, selectorIdx);
        uint selectorSlot = EvaluateExpression(tree, selectorIdx, builder, out _);

        int pairCount = (children.Length - 1) / 2;
        bool hasElse = (children.Length - 1) % 2 == 1;
        string endLabel = $"L_case_end_{_labelCounter++}";
        string elseLabel = hasElse ? $"L_case_else_{_labelCounter++}" : endLabel;

        int pairIdx = 0;
        while (pairIdx < pairCount)
        {
            int armIdx = ChildIndex(tree, idx, 2 + 2 * pairIdx);
            int groupEnd = pairIdx;
            while (groupEnd + 1 < pairCount &&
                   ChildIndex(tree, idx, 2 + 2 * (groupEnd + 1)) == armIdx)
            {
                groupEnd++;
            }

            // Where control lands when no label of this group matches:
            // the next group's first test, or the else/end fall-through
            // for the last group.
            string afterGroupLabel = groupEnd == pairCount - 1
                ? elseLabel
                : $"L_case_next_{_labelCounter++}";

            if (groupEnd == pairIdx)
            {
                EmitCasePair(tree, idx, pairIdx, selectorSlot, afterGroupLabel, endLabel, builder);
            }
            else
            {
                EmitCaseGroup(tree, idx,
                    new CaseGroupEmission(pairIdx, groupEnd, selectorSlot, afterGroupLabel, endLabel),
                    builder);
            }

            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(afterGroupLabel));
            pairIdx = groupEnd + 1;
        }

        if (hasElse)
        {
            int elseIdx = ChildIndex(tree, idx, children.Length - 1);
            ProcessNode(tree, elseIdx, builder);
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(endLabel));
        }
    }

    /// <summary>Emits one label test: Cmp(selector, label) + a Branch to
    /// <paramref name="skipLabel"/> taken when the selector differs.</summary>
    private void EmitCaseLabelTest(HlirTree tree, int idx, int pairIdx, uint selectorSlot,
        string skipLabel, InstListBuilder builder)
    {
        int labelIdx = ChildIndex(tree, idx, 1 + 2 * pairIdx);
        var labelNode = tree[labelIdx];
        if ((HlirNodeKind)labelNode.Kind != HlirNodeKind.LiteralInt)
        {
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"HlirTreeToMlirTransformer has no MLIR lowering for a Case label of kind " +
                $"'{(HlirNodeKind)labelNode.Kind}' at tree index {labelIdx}; case labels must be integer literals.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    [TreeIndexKey] = labelIdx,
                    [HlirKindKey] = nameof(HlirNodeKind.Case),
                });
        }

        uint labelSlot = EvaluateExpression(tree, labelIdx, builder, out _);
        builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, selectorSlot, labelSlot);
        builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, _pool.Intern(skipLabel));
    }

    /// <summary>Emits a single-pair group: the label test, the arm, and
    /// the arm's jump to the shared end label. The caller emits the
    /// <paramref name="nextLabel"/> Label the test skips to.</summary>
    private void EmitCasePair(HlirTree tree, int idx, int pairIdx, uint selectorSlot,
        string nextLabel, string endLabel, InstListBuilder builder)
    {
        int armIdx = ChildIndex(tree, idx, 2 + 2 * pairIdx);
        EmitCaseLabelTest(tree, idx, pairIdx, selectorSlot, nextLabel, builder);
        ProcessNode(tree, armIdx, builder);
        builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, _pool.Intern(endLabel));
    }

    /// <summary>The per-group inputs to <see cref="EmitCaseGroup"/>,
    /// carried as one value: the pair range sharing one arm, the
    /// selector's slot, and the labels the group's tests skip to and
    /// its arm jumps to.</summary>
    private readonly struct CaseGroupEmission
    {
        public CaseGroupEmission(int firstPair, int lastPair, uint selectorSlot,
            string afterGroupLabel, string endLabel)
        {
            FirstPair = firstPair;
            LastPair = lastPair;
            SelectorSlot = selectorSlot;
            AfterGroupLabel = afterGroupLabel;
            EndLabel = endLabel;
        }

        public int FirstPair { get; }
        public int LastPair { get; }
        public uint SelectorSlot { get; }
        public string AfterGroupLabel { get; }
        public string EndLabel { get; }
    }

    /// <summary>Emits a multi-label group (pairs
    /// <see cref="CaseGroupEmission.FirstPair"/>..<see cref="CaseGroupEmission.LastPair"/>
    /// sharing one arm): the first label's test falls through into the
    /// arm, the arm is emitted once, and each remaining label's test
    /// sits after the arm and jumps back to its entry on a match. The
    /// caller emits the <see cref="CaseGroupEmission.AfterGroupLabel"/>
    /// Label that the last test skips to when no label in the group
    /// matched.</summary>
    private void EmitCaseGroup(HlirTree tree, int idx, CaseGroupEmission group, InstListBuilder builder)
    {
        int armIdx = ChildIndex(tree, idx, 2 + 2 * group.FirstPair);
        string armLabel = $"L_case_arm_{_labelCounter++}";

        string nextTestLabel = $"L_case_test_{_labelCounter++}";
        EmitCaseLabelTest(tree, idx, group.FirstPair, group.SelectorSlot, nextTestLabel, builder);
        builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(armLabel));
        ProcessNode(tree, armIdx, builder);
        builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, _pool.Intern(group.EndLabel));

        for (int pairIdx = group.FirstPair + 1; pairIdx <= group.LastPair; pairIdx++)
        {
            builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(nextTestLabel));
            string skipLabel = pairIdx == group.LastPair
                ? group.AfterGroupLabel
                : $"L_case_test_{_labelCounter++}";
            EmitCaseLabelTest(tree, idx, pairIdx, group.SelectorSlot, skipLabel, builder);
            builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, _pool.Intern(armLabel));
            nextTestLabel = skipLabel;
        }
    }

    private void ProcessRepeat(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 2) return;

        int bodyIdx = ChildIndex(tree, idx, 0);
        int condIdx = ChildIndex(tree, idx, 1);

        string loopLabel = $"L_repeat_{_labelCounter++}";
        string endLabel = $"L_repeat_end_{_labelCounter++}";

        // The body runs before the first condition test — that ordering is
        // what distinguishes repeat from while. The back-edge fires while
        // the exit condition is false (invert: true selects that polarity
        // in EmitConditionalBranch), so the loop exits when it holds.
        builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(loopLabel));
        ProcessNode(tree, bodyIdx, builder);
        EmitConditionalBranch(tree, condIdx, builder, loopLabel, invert: true);
        builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(endLabel));
    }

    private void ProcessFor(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 3) return;

        int initIdx = ChildIndex(tree, idx, 0);
        int condIdx = ChildIndex(tree, idx, 1);
        int bodyIdx = ChildIndex(tree, idx, 2);

        string loopLabel = $"L_for_{_labelCounter++}";
        string endLabel = $"L_for_end_{_labelCounter++}";

        ProcessNode(tree, initIdx, builder);
        builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(loopLabel));
        EmitConditionalBranch(tree, condIdx, builder, endLabel, invert: true);
        ProcessNode(tree, bodyIdx, builder);
        builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, _pool.Intern(loopLabel));
        builder.Add((byte)MlirInstructionKind.Label, InstructionFlag.None, 0, _pool.Intern(endLabel));
    }

    // The relational operators, by the payload char the frontend assigns
    // them ('!' is `<>`, 'L' is `<=`, 'G' is `>=`). A relational condition
    // keeps its comparison encoding; every other expression condition is
    // a value condition and is evaluated, then tested against zero.
    private static bool IsComparisonOp(char op) =>
        op is '=' or '!' or '<' or '>' or 'L' or 'G';

    private void EmitConditionalBranch(HlirTree tree, int condIdx, InstListBuilder builder, string targetLabel, bool invert)
    {
        ValidateBranchCondition(tree, condIdx);

        uint labelOffset = _pool.Intern(targetLabel);

        var condNode = tree[condIdx];
        switch ((HlirNodeKind)condNode.Kind)
        {
            case HlirNodeKind.BinaryOp when IsComparisonOp((char)condNode.Payload):
                {
                    var children = tree.Children(condIdx);
                    if (children.Length >= 2)
                    {
                        int leftIdx = ChildIndex(tree, condIdx, 0);
                        int rightIdx = ChildIndex(tree, condIdx, 1);
                        uint leftSlot = EvaluateExpression(tree, leftIdx, builder, out _);
                        uint rightSlot = EvaluateExpression(tree, rightIdx, builder, out _);

                        // Emit Cmp(left, right) — sets Z flag for zero-test
                        builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, leftSlot, rightSlot);

                        // Polarity: emit Transition (→ BEQ) when the exit branch should
                        // fire on Z=1 (x==0). `<>` → emit Transition (BEQ); `=` → no
                        // Transition (BNE). invert merely selects skip/exit semantics.
                        // `<` takes its own marker instead: after CMP, carry is set
                        // exactly when left >= right, i.e. when `<` is false, so a
                        // Bcs marker makes the following Branch skip exactly when
                        // the condition fails. A Transition must not accompany it.
                        bool isLessThan = condNode.Payload == (uint)'<';
                        bool opIsNotEqual = condNode.Payload == (uint)'!';
                        bool emitTransition = !isLessThan && opIsNotEqual == invert;

                        if (emitTransition)
                            builder.Add((byte)LlirInstructionKind.Transition, InstructionFlag.None, 0);
                        if (isLessThan)
                            builder.Add((byte)LlirInstructionKind.Bcs, InstructionFlag.None, 0);
                        builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, labelOffset);
                    }
                }
                break;

            case HlirNodeKind.BinaryOp:
            case HlirNodeKind.UnaryOp:
                {
                    // A value condition (and/or/not, arithmetic, or a nested
                    // expression): evaluate it through the expression
                    // lowering and branch on the result's truth. Treating
                    // it as a comparison instead would compare the operands
                    // against each other (for and/or) or drop the condition
                    // to an unconditional branch (for not).
                    uint resultSlot = EvaluateExpression(tree, condIdx, builder, out _);
                    EmitBranchOnZero(builder, resultSlot, labelOffset);
                }
                break;

            case HlirNodeKind.Identifier:
                // A bare identifier is a value condition over a single
                // slot, so it takes the same fire-on-zero branch as an
                // evaluated expression. Without the Transition marker the
                // backend renders BNE and the branch fires exactly when
                // the variable is nonzero — the inverse of the intended
                // skip.
                EmitBranchOnZero(builder, condNode.Payload, labelOffset);
                break;

            case HlirNodeKind.LiteralBool:
                {
                    // The branch target always skips the then-arm (or jumps to
                    // the else-arm), so it fires exactly when the literal is
                    // false. The value is known at compile time and the branch
                    // lowers to an unconditional jump, so no polarity (invert)
                    // applies — unlike a comparison, there is no Cmp/BEQ/BNE
                    // to flip.
                    if (condNode.Payload == 0)
                        builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, labelOffset);
                }
                break;
            default:
                builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, labelOffset);
                break;
        }
    }

    // Two condition shapes have no correct lowering yet and must fail
    // loudly rather than miscompile. Div/mod anywhere in a condition:
    // division has no lowering (ArithToMlirKind maps '/' to Sub), so the
    // branch would silently test a subtraction result. A comparison
    // nested inside a compound condition: its result is not materialized
    // as a 0/1 value, so the enclosing operator would consume the wrong
    // operand. A comparison is supported as the condition's root, where
    // EmitConditionalBranch gives it its comparison encoding.
    // A case selector has no correct lowering for div/mod either:
    // division has no lowering (ArithToMlirKind maps '/' to Sub), so
    // the dispatch would silently test a subtraction result. The check
    // mirrors ValidateBranchCondition but names the case selector, so
    // the diagnostic points at the construct that must change.
    // A comparison in a selector is likewise not materialized as a
    // 0/1 value: EvaluateExpression emits Cmp and assigns the constant
    // 1 to the result temp, so the dispatch would test 1 whatever the
    // operands are. Unlike a branch condition, a selector has no root
    // position where a comparison keeps its comparison encoding, so
    // comparisons are rejected at any depth.
    private static void ValidateCaseSelector(HlirTree tree, int idx)
    {
        var node = tree[idx];
        if ((HlirNodeKind)node.Kind == HlirNodeKind.BinaryOp)
        {
            char op = (char)node.Payload;
            if (op is '/' or '%')
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"HlirTreeToMlirTransformer has no MLIR lowering for div/mod in a case selector " +
                    $"at tree index {idx}: operator '{op}' would silently evaluate as a different operation " +
                    $"and the dispatch would test the wrong value.",
                    ErrorSeverity.Error,
                    ConditionOperatorContext(idx, op));
            }

            if (IsComparisonOp(op))
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"HlirTreeToMlirTransformer has no MLIR lowering for a comparison in a case selector " +
                    $"at tree index {idx}: operator '{op}' would silently evaluate as the constant 1 " +
                    $"and the dispatch would test the wrong value.",
                    ErrorSeverity.Error,
                    ConditionOperatorContext(idx, op));
            }
        }

        var children = tree.Children(idx);
        for (int i = 0; i < children.Length; i++)
            ValidateCaseSelector(tree, children[i]);
    }

    private static void ValidateBranchCondition(HlirTree tree, int condIdx) =>
        ValidateConditionNode(tree, condIdx, isConditionRoot: true);

    private static void ValidateConditionNode(HlirTree tree, int idx, bool isConditionRoot)
    {
        var node = tree[idx];
        if ((HlirNodeKind)node.Kind == HlirNodeKind.BinaryOp)
        {
            char op = (char)node.Payload;
            if (op is '/' or '%')
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"HlirTreeToMlirTransformer has no MLIR lowering for div/mod inside a branch condition " +
                    $"at tree index {idx}: operator '{op}' would silently evaluate as a different operation " +
                    $"and the branch would test the wrong value.",
                    ErrorSeverity.Error,
                    ConditionOperatorContext(idx, op));
            }

            if (!isConditionRoot && IsComparisonOp(op))
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"HlirTreeToMlirTransformer cannot use comparison '{op}' as an operand inside a branch " +
                    $"condition at tree index {idx}: a nested comparison's result is not materialized as a " +
                    $"0/1 value, so the enclosing operator would consume the wrong operand. A comparison is " +
                    $"supported as the whole condition only.",
                    ErrorSeverity.Error,
                    ConditionOperatorContext(idx, op));
            }
        }

        var children = tree.Children(idx);
        for (int i = 0; i < children.Length; i++)
            ValidateConditionNode(tree, children[i], isConditionRoot: false);
    }

    private static Dictionary<string, object?> ConditionOperatorContext(int idx, char op) =>
        new()
        {
            ["TreeIndex"] = idx,
            ["HlirKind"] = nameof(HlirNodeKind.BinaryOp),
            ["Operator"] = op.ToString(),
        };

    // Branch to the target exactly when the slot holds zero, i.e. when a
    // value condition is false: Cmp against zero, then a Transition marker
    // so the backend renders the branch as BEQ (fire on Z set). The target
    // is the skip/exit/else label in every caller, so this polarity does
    // not depend on the caller's invert flag the way a comparison's does.
    private static void EmitBranchOnZero(InstListBuilder builder, uint slot, uint labelOffset)
    {
        builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, slot, 0);
        builder.Add((byte)LlirInstructionKind.Transition, InstructionFlag.None, 0);
        builder.Add((byte)MlirInstructionKind.Branch, InstructionFlag.None, 0, labelOffset);
    }

}
