using System;
using System.Collections.Generic;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Hlir;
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
/// a branch-condition kind that selects the comparison relation: <see cref="MlirInstructionKind.BranchOnEqual"/>
/// for equality comparisons or <see cref="MlirInstructionKind.BranchOnGreaterOrEqual"/> for
/// relational comparisons. The backend maps these to the appropriate 6502 conditional.
/// </summary>
public sealed class HlirTreeToMlirTransformer
{
    private readonly StringPool _pool = null!;
    private int _labelCounter;
    private int _tempCounter;
    private int _forCounter;
    private int _callArgDepth;
    private int _nextCallResultSlot;
    private int _functionDepth;

    // Indexed-write offset captures currently live in the body being
    // lowered: a capture is consumed by its write, so sequential
    // writes reuse the slot at their depth instead of minting a
    // fresh name per write — the backend allocates storage per
    // distinct name, and one capture per write exhausts RAM on a
    // long run of literal indexed assignments. The depth keeps a
    // capture live across its value evaluation distinct from any
    // capture nested inside that evaluation, and the body segment
    // in the name (see AcquireIndexCaptureSlot) keeps a callee's
    // capture from overwriting a caller's live one.
    private int _indexCaptureDepth;

    // Binary-operand captures currently live in the body being
    // lowered, named and reused like the index captures above: a
    // capture is consumed by its operator, so sequential operators
    // reuse the slot at their depth, while a capture nested inside
    // the right operand's evaluation takes the next depth and a
    // callee's capture takes its own body's name.
    private int _operandCaptureDepth;

    // Call-result capture slots are reused once the value they hold
    // is no longer live: a sequential run of `x := F(1)` assigns
    // reuses a single slot instead of minting one per call and
    // exhausting zero page, while `F(2) + F(3)` keeps two because
    // both results are live across the addition. Slots are
    // namespaced by the enclosing body, like argument captures: a
    // result held live across a call must not be overwritten by a
    // capture inside the callee's separately lowered body. Only a
    // slot this transformer minted as a capture can be released —
    // a variable, literal, or temp slot handed back by a consumer
    // is ignored, never handed out as a capture — and a slot
    // already free is not freed twice, which would hand the same
    // slot to two live results.
    private readonly Dictionary<string, Stack<uint>> _freeCallResultSlotsByBody = new();
    private readonly Dictionary<uint, string> _callResultSlotBodies = new();
    private readonly HashSet<uint> _freeCallResultSlots = new();

    // The callable bodies currently being lowered, outermost first.
    // Argument capture slots are namespaced by the innermost body:
    // a capture stays live across the calls its later arguments make,
    // and a callee body lowered separately starts its own argument
    // evaluation at depth zero, so depth and position alone would
    // let the callee's captures overwrite the caller's saved values.
    private readonly List<uint> _enclosingCallables = new();

    // The two scratch slots signed-comparison biasing writes into,
    // allocated once per Transform and reused by every comparison:
    // a biased pair is consumed by the compare immediately after it
    // is written, so no comparison's pair is live across another's.
    // A fresh pair per comparison retained two two-byte slots per
    // statement in the backend slab until zero page exhausted.
    private readonly uint[] _biasScratchOffsets = new uint[2];

    // Callable signatures by name pool offset: the formal parameter
    // slots of every FunctionDeclaration in the tree, collected before
    // lowering so a call site can assign argument values to the
    // callee's parameter slots. Parameters and the function result
    // live in static zero-page slots (the backend allocates one slot
    // per name), which is why recursion is rejected in the frontend:
    // a recursive call would overwrite its caller's parameters.
    private readonly Dictionary<uint, uint[]> _signatures = new();

    // Diagnostic-context keys shared by every GameVmException this
    // transformer throws: one declaration so the literals are not
    // duplicated at each throw site.
    private const string TreeIndexKey = "TreeIndex";
    private const string HlirKindKey = "HlirKind";

    // CFG state, assigned at emit time. Block IDs are pre-allocated when
    // a label is created (first-mention order) and every instruction is
    // stamped with its block as it is emitted, so the MLIR stream is a
    // CFG the moment the transformer finishes it. There is no post-pass:
    // no CfgConstructionPass, no CfgTable, no second derivation.
    private readonly Dictionary<uint, int> _blockIdByLabelOffset = new();
    private int _nextBlockId;
    private int _currentBlockId;
    private bool _pendingNewBlock;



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
        _forCounter = 0;
        _callArgDepth = 0;
        _nextCallResultSlot = 0;
        _freeCallResultSlotsByBody.Clear();
        _callResultSlotBodies.Clear();
        _freeCallResultSlots.Clear();
        _functionDepth = 0;
        _indexCaptureDepth = 0;
        _operandCaptureDepth = 0;
        _enclosingCallables.Clear();
        Array.Clear(_biasScratchOffsets);
        CollectSignatures(tree);
        _nextBlockId = 1;
        _blockIdByLabelOffset.Clear();
        _currentBlockId = 0;
        _pendingNewBlock = true;
        int rootIdx = tree.Count - 1;

        ProcessNode(tree, rootIdx, builder);

        InstList list = builder.Build();
        ValidateBranchTargets(list);
        return list;
    }

    // Collects every callable's formal parameter slots from its
    // FunctionDeclaration node (children: parameter Identifiers, then
    // the body last). Two declarations of one name would share a label
    // and parameter slots downstream, so a duplicate is malformed for
    // this lowering and fails loudly instead of silently aliasing.
    private void CollectSignatures(HlirTree tree)
    {
        _signatures.Clear();
        for (int i = 0; i < tree.Count; i++)
        {
            var node = tree[i];
            if ((HlirNodeKind)node.Kind != HlirNodeKind.FunctionDeclaration)
                continue;
            var children = tree.Children(i);
            var parameters = new uint[Math.Max(0, children.Length - 1)];
            for (int j = 0; j < parameters.Length; j++)
                parameters[j] = tree[children[j]].Payload;
            if (!_signatures.TryAdd(node.Payload, parameters))
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"HlirTreeToMlirTransformer found two declarations of callable " +
                    $"'{_pool.Resolve(node.Payload)}' at tree index {i}; duplicate " +
                    "callable names would share one label and one set of parameter slots.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        [TreeIndexKey] = i,
                        [HlirKindKey] = nameof(HlirNodeKind.FunctionDeclaration),
                    });
            }
        }
    }

    // Allocates the Block ID for a label the first time it is mentioned
    // (created, branched to, or emitted), so a forward reference
    // resolves to a stable ID before the Label instruction exists.
    // IDs are handed out in first-mention order.
    private int BlockIdForLabel(uint labelOffset)
    {
        if (_blockIdByLabelOffset.TryGetValue(labelOffset, out int blockId))
            return blockId;
        blockId = _nextBlockId++;
        _blockIdByLabelOffset[labelOffset] = blockId;
        return blockId;
    }

    // Creates a generated label: interns the name and pre-allocates its
    // Block ID now, so the ID exists before any branch to it is emitted.
    private uint CreateLabel(string prefix)
    {
        string name = $"{prefix}_{_labelCounter++}";
        uint offset = _pool.Intern(name);
        BlockIdForLabel(offset);
        return offset;
    }

    // Emits one instruction, stamping it with its block. A Label opens
    // its pre-allocated block; any other instruction goes into the block
    // currently open, opening a fresh one first when the previous
    // instruction was a Branch or Return (textbook leader rule). A Branch
    // is a terminator, so it carries the Terminator flag and closes its
    // block; a Return closes its block without the flag, as before.
    private void Emit(InstListBuilder builder, byte kind, InstructionFlag flags, ReadOnlySpan<uint> operands)
    {
        int blockId;
        if (kind == (byte)MlirInstructionKind.Label)
        {
            blockId = BlockIdForLabel(operands[0]);
            _currentBlockId = blockId;
            _pendingNewBlock = false;
        }
        else
        {
            if (_pendingNewBlock)
            {
                _currentBlockId = _nextBlockId++;
                _pendingNewBlock = false;
            }
            blockId = _currentBlockId;
        }
        if (kind == (byte)MlirInstructionKind.Branch)
            flags |= InstructionFlag.Terminator;
        builder.Add(kind, flags, blockId, operands);
        if (kind == (byte)MlirInstructionKind.Branch || kind == (byte)MlirInstructionKind.Return)
            _pendingNewBlock = true;
    }

    private void Emit(InstListBuilder builder, byte kind, InstructionFlag flags)
        => Emit(builder, kind, flags, ReadOnlySpan<uint>.Empty);

    private void Emit(InstListBuilder builder, byte kind, InstructionFlag flags, uint operand0)
    {
        Span<uint> ops = stackalloc uint[1];
        ops[0] = operand0;
        Emit(builder, kind, flags, ops);
    }

    private void Emit(InstListBuilder builder, byte kind, InstructionFlag flags, uint operand0, uint operand1)
    {
        Span<uint> ops = stackalloc uint[2];
        ops[0] = operand0;
        ops[1] = operand1;
        Emit(builder, kind, flags, ops);
    }

    // A branch naming a block no Label opens is malformed MLIR: fail
    // loudly rather than emit a branch to nowhere. Every branch operand
    // is a Block ID, so the target block must contain a Label.
    private static void ValidateBranchTargets(InstList list)
    {
        var labelBlockIds = new HashSet<int>();
        for (int i = 0; i < list.Count; i++)
        {
            if (list.GetKind(i) == (byte)MlirInstructionKind.Label)
                labelBlockIds.Add(list.GetBlockId(i));
        }
        for (int i = 0; i < list.Count; i++)
        {
            if (list.GetKind(i) != (byte)MlirInstructionKind.Branch)
                continue;
            if (list.GetArgCount(i) < 1)
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    "HlirTreeToMlirTransformer found a Branch with no target operand at MLIR index " +
                    $"{i}.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        ["SlabIndex"] = i,
                    });
            int targetBlockId = (int)list.GetOperand(i, 0);
            if (!labelBlockIds.Contains(targetBlockId))
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    "HlirTreeToMlirTransformer found a Branch at MLIR index " +
                    $"{i} targeting block {targetBlockId}, which has no " +
                    "Label instruction in this stream.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        ["SlabIndex"] = i,
                        ["BlockId"] = targetBlockId,
                    });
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
            uint slot = EvaluateExpression(tree, idx, builder, out _);
            ReleaseCallResultSlot(slot);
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
                uint? afterFnLabel = null;
                if (_functionDepth > 0)
                {
                    afterFnLabel = CreateLabel("L_after_fn");
                    Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(afterFnLabel.Value));
                }
                // A nested callable's entry label carries CallableEntry
                // so backends can attribute the body's instructions to
                // it even when no Call names it; the outermost
                // declaration is the program entry, not a callable.
                Emit(builder, (byte)MlirInstructionKind.Label,
                    _functionDepth > 0 ? InstructionFlag.CallableEntry : InstructionFlag.None,
                    node.Payload);
                var bodyChildren = tree.Children(idx);
                if (bodyChildren.Length > 0)
                {
                    _functionDepth++;
                    _enclosingCallables.Add(node.Payload);
                    try
                    {
                        ProcessNode(tree, ChildIndex(tree, idx, bodyChildren.Length - 1), builder);
                    }
                    finally
                    {
                        _enclosingCallables.RemoveAt(_enclosingCallables.Count - 1);
                        _functionDepth--;
                    }
                }
                if (afterFnLabel != null)
                    Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, afterFnLabel.Value);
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
                Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, node.Payload);
                break;

            case HlirNodeKind.Jump:
                Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(node.Payload));
                break;

            case HlirNodeKind.Call:
                ProcessCallStatement(tree, idx, builder);
                break;

            case HlirNodeKind.ExpressionStatement:
                var ch = tree.Children(idx);
                if (ch.Length > 0)
                {
                    uint slot = EvaluateExpression(tree, ChildIndex(tree, idx, 0), builder, out _);
                    ReleaseCallResultSlot(slot);
                }
                break;

            case HlirNodeKind.Output:
                // Dedicated MLIR kind (not Nop): benign no-ops and unlowered
                // output must stay distinguishable downstream, because a
                // target without a console has to reject output loudly while
                // a Nop is simply skipped.
                Emit(builder, (byte)MlirInstructionKind.Output, InstructionFlag.None, node.Payload);
                break;

            case HlirNodeKind.Nop:
                Emit(builder, (byte)MlirInstructionKind.Nop, InstructionFlag.None);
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
            or HlirNodeKind.IndexedAccess or HlirNodeKind.CheckedConvert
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

        if ((HlirNodeKind)targetNode.Kind == HlirNodeKind.IndexedAccess)
        {
            ProcessIndexedAssign(tree, targetIdx, valueIdx, builder);
            return;
        }
        if ((HlirNodeKind)targetNode.Kind != HlirNodeKind.Identifier)
        {
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"HlirTreeToMlirTransformer cannot assign to an HLIR node of kind " +
                $"'{(HlirNodeKind)targetNode.Kind}' at tree index {targetIdx}; an " +
                "assignment target is an identifier or an indexed element, and " +
                "treating its payload as a variable slot would silently write " +
                "the wrong storage.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    [TreeIndexKey] = targetIdx,
                    [HlirKindKey] = ((HlirNodeKind)targetNode.Kind).ToString(),
                });
        }

        if (valueIdx < 0)
        {
            Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, targetOffset, 0);
            return;
        }

        uint valueSlot = EvaluateExpression(tree, valueIdx, builder, out _);
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, targetOffset, valueSlot);
        ReleaseCallResultSlot(valueSlot);
    }

    // An indexed assignment: the element offset is evaluated first
    // and captured in its own temp, then the value, then the write.
    // Capturing the offset before the value matters when the value
    // expression assigns the index variable (a[i] := F() where F sets
    // i): the element addressed is the one the index named when the
    // statement began, not whichever element the call left i naming.
    private void ProcessIndexedAssign(HlirTree tree, int targetIdx, int valueIdx, InstListBuilder builder)
    {
        var targetNode = tree[targetIdx];
        var targetChildren = tree.Children(targetIdx);
        if (targetChildren.Length < 2 || valueIdx < 0)
            throw MalformedIndexedAccess(targetIdx, targetNode);
        uint baseOffset = tree[ChildIndex(tree, targetIdx, 0)].Payload;
        uint offsetSlot = EvaluateExpression(tree, ChildIndex(tree, targetIdx, 1), builder, out _);
        // The capture slot is named, never a __tmp_ temp: a plain
        // identifier or literal offset emits no code, so the
        // accumulator still holds an earlier value, and an Assign to
        // a __tmp_ target only declares that accumulator value
        // instead of copying the offset — the write would address
        // the element the accumulator names. The slot is released
        // once the write completes, so the next sequential write
        // reuses it; while the value evaluates it stays live, so a
        // nested write in the value expression takes a different
        // slot and cannot clobber this one.
        uint capturedOffset = AcquireIndexCaptureSlot();
        try
        {
            Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, capturedOffset, offsetSlot);
            ReleaseCallResultSlot(offsetSlot);
            uint valueSlot = EvaluateExpression(tree, valueIdx, builder, out _);
            EmitIndexedWrite(builder, baseOffset, capturedOffset, valueSlot, targetNode.Payload);
            ReleaseCallResultSlot(valueSlot);
        }
        finally
        {
            _indexCaptureDepth--;
        }
    }

    private uint AcquireIndexCaptureSlot()
    {
        uint slot = _pool.Intern($"__index_capture_{CurrentBodyName()}_{_indexCaptureDepth}");
        _indexCaptureDepth++;
        return slot;
    }

    // The namespace segment capture slots take from the body being
    // lowered. The outermost declaration is the program entry, not a
    // callable, so its captures take the '$main' namespace: the '$'
    // no source identifier can contain keeps it apart from every
    // callable body, including one sharing the program's name.
    private string CurrentBodyName() =>
        _functionDepth > 1 && _enclosingCallables.Count > 0
            ? _pool.Resolve(_enclosingCallables[^1])
            : "$main";

    private void EmitIndexedWrite(
        InstListBuilder builder, uint baseOffset, uint offsetSlot, uint valueSlot, uint elementSize)
    {
        Span<uint> ops = stackalloc uint[4];
        ops[0] = baseOffset;
        ops[1] = offsetSlot;
        ops[2] = valueSlot;
        ops[3] = elementSize;
        Emit(builder, (byte)MlirInstructionKind.IndexedWrite, InstructionFlag.None, ops);
    }

    // A checked conversion's bound is a literal child whose payload
    // names its text in the pool, signed so an interval may start
    // below zero.
    private bool TryParseBound(HlirNode boundNode, out int bound) =>
        int.TryParse(_pool.Resolve(boundNode.Payload), out bound);

    private static GameVmException MalformedCheckedConvert(int idx, HlirNode node) =>
        new(
            ErrorCode.UnhandledInstruction,
            $"HlirTreeToMlirTransformer found a malformed CheckedConvert at tree " +
            $"index {idx}: it needs a value child and lower/upper bound literal " +
            "children, and without the interval the check cannot be known.",
            ErrorSeverity.Error,
            new Dictionary<string, object?>
            {
                [TreeIndexKey] = idx,
                [HlirKindKey] = ((HlirNodeKind)node.Kind).ToString(),
            });

    private static GameVmException MalformedIndexedAccess(int idx, HlirNode node) =>
        new(
            ErrorCode.UnhandledInstruction,
            $"HlirTreeToMlirTransformer found a malformed IndexedAccess at tree " +
            $"index {idx}: it needs a base identifier child, a byte-offset child, " +
            "and a positive element size, and without them the element addressed " +
            "cannot be known.",
            ErrorSeverity.Error,
            new Dictionary<string, object?>
            {
                [TreeIndexKey] = idx,
                [HlirKindKey] = ((HlirNodeKind)node.Kind).ToString(),
            });

    private uint AcquireCallResultSlot()
    {
        string body = CurrentBodyName();
        if (_freeCallResultSlotsByBody.TryGetValue(body, out var free) && free.Count > 0)
        {
            uint reused = free.Pop();
            _freeCallResultSlots.Remove(reused);
            return reused;
        }
        uint slot = _pool.Intern($"__call_result_{body}_{_nextCallResultSlot++}");
        _callResultSlotBodies[slot] = body;
        return slot;
    }

    private void ReleaseCallResultSlot(uint slot)
    {
        if (!_callResultSlotBodies.TryGetValue(slot, out string? body))
            return;
        if (!_freeCallResultSlots.Add(slot))
            return;
        if (!_freeCallResultSlotsByBody.TryGetValue(body, out var free))
        {
            free = new Stack<uint>();
            _freeCallResultSlotsByBody[body] = free;
        }
        free.Push(slot);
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
                return _pool.Intern(node.Payload != 0 ? "1" : "0");

            case HlirNodeKind.LiteralString:
            case HlirNodeKind.Identifier:
                isImmediate = false;
                return node.Payload;

            case HlirNodeKind.Call:
                {
                    // The function result lives in the result slot the
                    // body assigned, named for the callable identity
                    // (`__result$helper`) — separate from the callable
                    // name itself, so a function named like a variable
                    // or a hardware register never aliases either.
                    // Capture it into its own named
                    // slot after the call: a __tmp_ declaration would
                    // name only the accumulator's low byte, silently
                    // truncating a result above 255, while this Assign
                    // copies both bytes when the result slot is wide.
                    // Capturing also keeps the value stable if a later
                    // operand evaluation calls the same function again.
                    ProcessCallStatement(tree, idx, builder);
                    uint resultOffset = AcquireCallResultSlot();
                    uint resultSlotOffset = _pool.Intern($"__result${_pool.Resolve(node.Payload)}");
                    Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, resultOffset, resultSlotOffset);
                    isImmediate = false;
                    return resultOffset;
                }

            case HlirNodeKind.IndexedAccess:
                {
                    // Read the element into a fresh temp, then declare
                    // the temp the way the arithmetic path does: the
                    // Assign(temp, 0) names the accumulator's value
                    // for a following consumer, and the read itself
                    // has already stored both bytes when the element
                    // is two bytes wide.
                    var children = tree.Children(idx);
                    if (children.Length < 2 || node.Payload == 0)
                        throw MalformedIndexedAccess(idx, node);
                    uint baseOffset = tree[children[0]].Payload;
                    uint offsetSlot = EvaluateExpression(tree, children[1], builder, out _);
                    uint tempOffset = _pool.Intern(NewTemp());
                    Span<uint> ops = stackalloc uint[4];
                    ops[0] = tempOffset;
                    ops[1] = baseOffset;
                    ops[2] = offsetSlot;
                    ops[3] = node.Payload;
                    Emit(builder, (byte)MlirInstructionKind.IndexedRead, InstructionFlag.None, ops);
                    Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, tempOffset, 0);
                    ReleaseCallResultSlot(offsetSlot);
                    isImmediate = false;
                    return tempOffset;
                }

            case HlirNodeKind.CheckedConvert:
                {
                    // Checking in place needs no extra slot, so a
                    // loop of checked writes allocates nothing per
                    // write. The result is the value slot itself,
                    // whose low byte the check leaves whole when the
                    // value lies in the interval. No consumer reads
                    // it when the value lies outside, because the
                    // program stops there.
                    var children = tree.Children(idx);
                    if (children.Length < 3 ||
                        !TryParseBound(tree[children[1]], out int lower) ||
                        !TryParseBound(tree[children[2]], out int upper))
                        throw MalformedCheckedConvert(idx, node);
                    uint valueSlot = EvaluateExpression(tree, children[0], builder, out _);
                    Span<uint> ops = stackalloc uint[4];
                    ops[0] = valueSlot;
                    ops[1] = valueSlot;
                    ops[2] = unchecked((uint)lower);
                    ops[3] = unchecked((uint)upper);
                    Emit(builder, (byte)MlirInstructionKind.CheckedConvert, InstructionFlag.None, ops);
                    isImmediate = false;
                    return valueSlot;
                }

            case HlirNodeKind.BinaryOp:
                return EvaluateBinaryOp(tree, idx, (char)node.Payload, builder, out isImmediate);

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
                        Emit(builder, (byte)MlirInstructionKind.BitwiseNot, InstructionFlag.None, operandSlot);
                    }
                    else
                    {
                        // The Subtract carries WideResult: negation is a 16-bit
                        // operation, so its result temp is two slots wide
                        // regardless of the operand's width (matching the
                        // constant fold, where -5 is 65531). Without the
                        // flag the width inference would see Subtract(0, y)
                        // with two narrow operands and lower a single-byte
                        // Subtract, producing 251 for y = 5. A source-written
                        // binary Subtract never carries the flag.
                        uint zeroSlot = _pool.Intern("0");
                        Emit(builder, (byte)MlirInstructionKind.Subtract, InstructionFlag.WideResult, zeroSlot, operandSlot);
                    }
                    Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, tempOffset, 0);
                    ReleaseCallResultSlot(operandSlot);

                    isImmediate = false;
                    return tempOffset;
                }

            default:
                isImmediate = true;
                return 0;
        }
    }
    // A binary operator in value position: arithmetic lowers through
    // its MLIR kind into a fresh temp, a comparison materializes its
    // 0/1 result, and div/mod or any other operator fails loudly
    // rather than silently evaluating as a different operation.
    private uint EvaluateBinaryOp(HlirTree tree, int idx, char op, InstListBuilder builder, out bool isImmediate)
    {
        var children = tree.Children(idx);
        if (children.Length < 2)
        {
            isImmediate = true;
            return 0;
        }

        
        if (op is '/' or '%')
        {
            // Div/mod have no lowering in value position
            // either: '/' used to map to Sub, so `x := a
            // div b` silently stored a - b, and '%' fell
            // through to the comparison path's constant.
            // Reject before evaluating the operands, the
            // way div/mod in conditions and selectors
            // already fail loudly. Literal division never
            // reaches here: the frontend folds it.
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"HlirTreeToMlirTransformer has no MLIR lowering for div/mod in a value position " +
                $"at tree index {idx}: operator '{op}' would silently evaluate as a different operation " +
                $"and the consumer would store the wrong value.",
                ErrorSeverity.Error,
                ConditionOperatorContext(idx, op));
        }

        int leftIdx = ChildIndex(tree, idx, 0);
        int rightIdx = ChildIndex(tree, idx, 1);
        uint leftSlot = EvaluateExpression(tree, leftIdx, builder, out _);
        // A bare identifier left operand is only a slot reference:
        // nothing has read its value yet. If the right operand
        // calls a function, that call may write the variable, and
        // the operator would then read the later value instead of
        // the one source order evaluated first — in an array
        // offset, `a[i, Bump(0)]` would address the element Bump
        // left `i` naming. Capture the value into its own named
        // slot before the right operand evaluates, the way call
        // arguments are captured. Every other left shape already
        // materializes into a temp or capture of its own.
        bool captured = TryCaptureLeftIdentifier(
            tree, leftIdx, rightIdx, leftSlot, builder, out leftSlot);
        try
        {
            uint rightSlot = EvaluateExpression(tree, rightIdx, builder, out _);

            string temp = NewTemp();
            uint tempOffset = _pool.Intern(temp);
            byte kind = ArithToMlirKind(op);
            if (kind != (byte)MlirInstructionKind.Nop)
            {
                Emit(builder, kind, InstructionFlag.None, leftSlot, rightSlot);
                Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, tempOffset, 0);
            }
            else if (IsComparisonOp(op))
            {
                // A comparison in value position materializes
                // its 0/1 result (see EmitComparisonValue). The
                // old path emitted Cmp and then Assign(temp, 1):
                // the constant 1 whatever the outcome — and the
                // temp Assign was a no-op declaration, so the
                // consumer stored the accumulator, which still
                // held the left operand.
                EmitComparisonValue(leftSlot, rightSlot, op, tempOffset, builder);
            }
            else
            {
                // No other operator has a value lowering:
                // fail loudly rather than silently evaluating
                // as a different operation.
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"HlirTreeToMlirTransformer has no MLIR lowering for operator '{op}' in a value position " +
                    $"at tree index {idx}: it would silently evaluate as a different operation " +
                    $"and the consumer would store the wrong value.",
                    ErrorSeverity.Error,
                    ConditionOperatorContext(idx, op));
            }
            ReleaseCallResultSlot(leftSlot);
            ReleaseCallResultSlot(rightSlot);

            isImmediate = false;
            return tempOffset;
        }
        finally
        {
            if (captured)
                _operandCaptureDepth--;
        }
    }

    // Captures a bare-identifier left operand's value into its own
    // body-scoped slot when evaluating the right operand can call a
    // function that writes that identifier; the caller releases the
    // capture by decrementing _operandCaptureDepth once the
    // consuming operation has been emitted, so a nested capture
    // cannot overwrite a live one. Every other left shape already
    // materializes into a temp or capture of its own.
    private bool TryCaptureLeftIdentifier(
        HlirTree tree, int leftIdx, int rightIdx, uint leftSlot,
        InstListBuilder builder, out uint capturedSlot)
    {
        capturedSlot = leftSlot;
        if ((HlirNodeKind)tree[leftIdx].Kind != HlirNodeKind.Identifier
            || !ContainsCall(tree, rightIdx))
            return false;
        capturedSlot = _pool.Intern(
            $"__operand_capture_{CurrentBodyName()}_{_operandCaptureDepth}");
        _operandCaptureDepth++;
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, capturedSlot, leftSlot);
        return true;
    }

    // Whether evaluating the subtree can call a function, and so
    // can write a variable an earlier operand named.
    private static bool ContainsCall(HlirTree tree, int idx)
    {
        if ((HlirNodeKind)tree[idx].Kind == HlirNodeKind.Call)
            return true;
        var children = tree.Children(idx);
        for (int i = 0; i < children.Length; i++)
        {
            if (ContainsCall(tree, children[i]))
                return true;
        }
        return false;
    }


    /// <summary>Materializes a comparison as a 0/1 value in
    /// <paramref name="tempOffset"/>: Cmp, then a conditional branch —
    /// immediately after the Cmp, so the MLIR-to-LLIR lowering still
    /// reads it as conditional — to the arm holding the literal the
    /// comparison selects, with the other literal loaded on the
    /// fall-through path and an unconditional branch over it. Each arm
    /// loads its literal into the accumulator and then declares the
    /// result temp (Assign(temp, 0)): the declaration is what makes the
    /// branch over the target arm unconditional — the lowering reads a
    /// Branch after a Load as a conditional BNE, which would not fire
    /// after loading 0 — and it is also what stores the accumulator to
    /// the temp's slot when a later operation reads the temp, exactly as
    /// the arithmetic path does. A temp Assign on its own cannot load
    /// the literal: it is a no-op declaration naming the accumulator's
    /// current value. The branch fires on exactly one flag condition per
    /// op (6502 CMP: Z set iff equal, C set iff left &gt;= right), which
    /// is why `&gt;` and `&lt;=` compare swapped operands — `left &gt;
    /// right` is false exactly when `right &gt;= left`, and `left &lt;=
    /// right` is true exactly when `right &gt;= left` — so every op
    /// needs only the one branch the marker set provides (BEQ, BNE, or
    /// BCS; there is no BCC). The relational ops bias both operands by
    /// 32768 before the compare (see EmitBiasedValue): the carry test
    /// decides unsigned order, and `Integer` is signed, so an unbiased
    /// compare reads -5 (stored 65531) as greater than 3. Equality is
    /// sign-agnostic and compares the operands raw. The Cmp, marker,
    /// and Branch stay adjacent so the backend's wide-compare path
    /// still recognizes the group and decides on both bytes for 16-bit
    /// operands.</summary>
    private void EmitComparisonValue(uint leftSlot, uint rightSlot, char op, uint tempOffset, InstListBuilder builder)
    {
        if (op is '<' or '>' or 'L' or 'G')
        {
            leftSlot = EmitBiasedValue(leftSlot, builder, scratch: 0);
            rightSlot = EmitBiasedValue(rightSlot, builder, scratch: 1);
        }

        // `&gt;` and `&lt;=` compare swapped operands (see above).
        bool swapOperands = op is '>' or 'L';
        uint cmpLeft = swapOperands ? rightSlot : leftSlot;
        uint cmpRight = swapOperands ? leftSlot : rightSlot;

        // Whether the conditional branch fires when the comparison is
        // true (target arm loads 1) or false (target arm loads 0).
        bool branchOnTrue = op is '=' or '!' or 'L' or 'G';

        // The branch-condition kind naming when the following Branch
        // is taken: equality (BranchOnEqual) or greater-or-equal
        // (BranchOnGreaterOrEqual); no kind means the branch fires
        // on the comparison's negation (BNE).
        byte marker = op switch
        {
            '=' => (byte)MlirInstructionKind.BranchOnEqual,
            '<' or '>' or 'L' or 'G' => (byte)MlirInstructionKind.BranchOnGreaterOrEqual,
            _ => 0,
        };

        // Labels are created through CreateLabel so their Block IDs are
        // pre-allocated, and branches target those IDs (see
        // BlockIdForLabel): a raw string-pool offset is not a block.
        uint armLabel = CreateLabel(branchOnTrue ? "L_cmp_true" : "L_cmp_false");
        uint endLabel = CreateLabel("L_cmp_end");

        // One arm: load the literal, then declare the result temp.
        void EmitArm(string literal)
        {
            Emit(builder, (byte)MlirInstructionKind.Constant, InstructionFlag.None, _pool.Intern(literal));
            Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, tempOffset, 0);
        }

        Emit(builder, (byte)MlirInstructionKind.Compare, InstructionFlag.None, cmpLeft, cmpRight);
        if (marker != 0)
            Emit(builder, marker, InstructionFlag.None);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(armLabel));
        EmitArm(branchOnTrue ? "0" : "1");
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(endLabel));
        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, armLabel);
        EmitArm(branchOnTrue ? "1" : "0");
        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, endLabel);
    }

    // Maps an arithmetic operator to the MLIR kind emitted for it.
    // Div/mod have no lowering and no mapping: EvaluateExpression,
    // ValidateBranchCondition and ValidateCaseSelector reject them
    // rather than letting a substitution silently evaluate a
    // different operation.
    private static byte ArithToMlirKind(char op)
    {
        return op switch
        {
            '+' => (byte)MlirInstructionKind.Add,
            '-' => (byte)MlirInstructionKind.Subtract,
            '*' => (byte)MlirInstructionKind.Multiply,
            '&' => (byte)MlirInstructionKind.BitwiseAnd,
            '|' => (byte)MlirInstructionKind.BitwiseOr,
            _ => (byte)MlirInstructionKind.Nop
        };
    }

    private string NewTemp()
    {
        return $"__tmp_{_tempCounter++}";
    }

    // A call: evaluate every argument first, then assign the values to
    // the callee's parameter slots, then Call. Each argument is copied
    // to its own slot immediately after evaluation, capturing its value
    // at that point: a computed argument lives in the accumulator,
    // which later arguments overwrite, and an identifier argument is a
    // slot reference a later argument (or a parameter assignment, the
    // swap shape G(b, a) into parameters (a, b)) can write before the
    // parameter stores read it. Evaluating all arguments before any
    // parameter assignment likewise keeps an argument that calls the
    // same function (Add(Add(1, 2), 3)) from clobbering parameters the
    // outer call has already stored. The MLIR Call then carries only
    // the callee: argument values are already in the parameter slots
    // the body reads.
    private void ProcessCallStatement(HlirTree tree, int idx, InstListBuilder builder)
    {
        uint funcOffset = tree[idx].Payload;
        var argSlots = EvaluateCallArguments(tree, idx, builder);
        uint[] parameters = ResolveCallParameters(funcOffset, idx, argSlots.Count);

        for (int i = 0; i < argSlots.Count; i++)
            Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, parameters[i], argSlots[i]);

        Emit(builder, (byte)MlirInstructionKind.Call, InstructionFlag.None, funcOffset);
    }

    private List<uint> EvaluateCallArguments(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        var argSlots = new List<uint>();
        int depth = _callArgDepth++;
        try
        {
            for (int i = 0; i < children.Length; i++)
            {
                int argIdx = ChildIndex(tree, idx, i);
                uint argSlot = EvaluateExpression(tree, argIdx, builder, out _);
                argSlots.Add(CopyToCallArgumentSlot(argSlot, depth, i, builder));
                ReleaseCallResultSlot(argSlot);
            }
        }
        finally
        {
            _callArgDepth--;
        }
        return argSlots;
    }

    private uint[] ResolveCallParameters(uint funcOffset, int idx, int argumentCount)
    {
        if (!_signatures.TryGetValue(funcOffset, out uint[]? parameters))
        {
            if (argumentCount > 0)
                throw CallShapeError(idx,
                    $"HlirTreeToMlirTransformer cannot pass {argumentCount} argument(s) to " +
                    $"'{_pool.Resolve(funcOffset)}' at tree index {idx}: no declaration of " +
                    "that callable is in the tree, so its parameter slots are unknown and " +
                    "the arguments would be silently dropped.");
            return Array.Empty<uint>();
        }

        if (parameters.Length != argumentCount)
            throw CallShapeError(idx,
                $"HlirTreeToMlirTransformer cannot call '{_pool.Resolve(funcOffset)}' with " +
                $"{argumentCount} argument(s) at tree index {idx}: the declaration takes " +
                $"{parameters.Length} parameter(s).");
        return parameters;
    }

    private static GameVmException CallShapeError(int idx, string message)
    {
        return new GameVmException(
            ErrorCode.UnhandledInstruction,
            message,
            ErrorSeverity.Error,
            new Dictionary<string, object?>
            {
                [TreeIndexKey] = idx,
                [HlirKindKey] = nameof(HlirNodeKind.Call),
            });
    }

    // Capture slots are named by enclosing body, argument-evaluation
    // nesting depth, and position, not minted fresh per argument: a
    // capture is consumed by its parameter assignment before the
    // Call, so sequential calls in one body reuse the same slots,
    // while a nested call's captures (live alongside the outer
    // call's earlier ones) get the next depth. The body segment
    // keeps a callee's captures — lowered separately, again from
    // depth zero — from overwriting a caller's capture that is
    // still live across the call. A fresh slot per argument
    // retained one two-byte zero-page slot per call site until RAM
    // exhausted.
    private uint CopyToCallArgumentSlot(uint argSlot, int depth, int position, InstListBuilder builder)
    {
        // The fallback carries a '$', which no source identifier can
        // contain, so it can never collide with a callable named Main.
        string body = _enclosingCallables.Count > 0
            ? _pool.Resolve(_enclosingCallables[^1])
            : "$main";
        uint copyOffset = _pool.Intern($"__call_arg_{body}_{depth}_{position}");
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, copyOffset, argSlot);
        return copyOffset;
    }

    private void ProcessVariableDeclaration(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 1) return;

        int nameIdx = ChildIndex(tree, idx, 0);
        var nameNode = tree[nameIdx];
        uint nameOffset = nameNode.Payload;

        // An array declaration carries its byte extent in the node
        // payload: reserve the whole storage at the declaration
        // point, so allocation hands out every element and no later
        // variable lands inside the array. A scalar declaration
        // carries 0 and keeps the clearing assign.
        if (tree[idx].Payload > 0)
        {
            Emit(builder, (byte)MlirInstructionKind.ReserveStorage,
                InstructionFlag.None, nameOffset, tree[idx].Payload);
            return;
        }

        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, nameOffset, 0);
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
            Emit(builder, (byte)MlirInstructionKind.Return, flags);
            return;
        }

        int valueIdx = ChildIndex(tree, idx, 0);
        uint valueSlot = EvaluateExpression(tree, valueIdx, builder, out _);
        Emit(builder, (byte)MlirInstructionKind.Return, flags, valueSlot);
        ReleaseCallResultSlot(valueSlot);
    }

    private void ProcessIf(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 2) return;

        int condIdx = ChildIndex(tree, idx, 0);
        int thenIdx = ChildIndex(tree, idx, 1);
        int elseIdx = children.Length > 2 ? ChildIndex(tree, idx, 2) : -1;

        uint endLabel = CreateLabel("L_if_end");

        if (elseIdx < 0)
        {
            EmitConditionalBranch(tree, condIdx, builder, endLabel, branchWhenTrue: false);
            ProcessNode(tree, thenIdx, builder);
            Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, endLabel);
        }
        else
        {
            uint elseLabel = CreateLabel("L_else");
            EmitConditionalBranch(tree, condIdx, builder, elseLabel, branchWhenTrue: false);
            ProcessNode(tree, thenIdx, builder);
            Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(endLabel));
            Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, elseLabel);
            ProcessNode(tree, elseIdx, builder);
            Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, endLabel);
        }
    }

    private void ProcessWhile(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 2) return;

        int condIdx = ChildIndex(tree, idx, 0);
        int bodyIdx = ChildIndex(tree, idx, 1);

        uint loopLabelOffset = CreateLabel("L_while");
        uint endLabelOffset = CreateLabel("L_while_end");

        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, loopLabelOffset);
        EmitConditionalBranch(tree, condIdx, builder, endLabelOffset, branchWhenTrue: false);
        ProcessNode(tree, bodyIdx, builder);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(loopLabelOffset));
        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, endLabelOffset);
    }

    private void ProcessCase(HlirTree tree, int idx, InstListBuilder builder)
    {
        // Case children are flat: [selector, label, arm, label, arm, ...,
        // (else)]. Each label is tested in source order with Cmp(selector,
        // label) + a Branch skipping the arm when the selector differs — the
        // '=' relation's skip branch is BNE, so no Transition marker, the
        // same machinery `if x = n` uses to skip its then-arm. Each arm ends in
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
        uint endLabel = CreateLabel("L_case_end");
        uint elseLabel = hasElse ? CreateLabel("L_case_else") : endLabel;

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
            uint afterGroupLabel = groupEnd == pairCount - 1
                ? elseLabel
                : CreateLabel("L_case_next");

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

            Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, afterGroupLabel);
            pairIdx = groupEnd + 1;
        }

        if (hasElse)
        {
            int elseIdx = ChildIndex(tree, idx, children.Length - 1);
            ProcessNode(tree, elseIdx, builder);
            Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, endLabel);
        }
        ReleaseCallResultSlot(selectorSlot);
    }

    /// <summary>Emits one label test: Cmp(selector, label) + a Branch to
    /// <paramref name="skipLabelOffset"/> taken when the selector differs.</summary>
    private void EmitCaseLabelTest(HlirTree tree, int idx, int pairIdx, uint selectorSlot,
        uint skipLabelOffset, InstListBuilder builder)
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
        Emit(builder, (byte)MlirInstructionKind.Compare, InstructionFlag.None, selectorSlot, labelSlot);
        ReleaseCallResultSlot(labelSlot);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(skipLabelOffset));
    }

    /// <summary>Emits a single-pair group: the label test, the arm, and
    /// the arm's jump to the shared end label. The caller emits the
    /// <paramref name="nextLabelOffset"/> Label the test skips to.</summary>
    private void EmitCasePair(HlirTree tree, int idx, int pairIdx, uint selectorSlot,
        uint nextLabelOffset, uint endLabelOffset, InstListBuilder builder)
    {
        int armIdx = ChildIndex(tree, idx, 2 + 2 * pairIdx);
        EmitCaseLabelTest(tree, idx, pairIdx, selectorSlot, nextLabelOffset, builder);
        ProcessNode(tree, armIdx, builder);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(endLabelOffset));
    }

    /// <summary>The per-group inputs to <see cref="EmitCaseGroup"/>,
    /// carried as one value: the pair range sharing one arm, the
    /// selector's slot, and the labels the group's tests skip to and
    /// its arm jumps to.</summary>
    private readonly struct CaseGroupEmission
    {
        public CaseGroupEmission(int firstPair, int lastPair, uint selectorSlot,
            uint afterGroupLabel, uint endLabel)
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
        public uint AfterGroupLabel { get; }
        public uint EndLabel { get; }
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
        uint armLabel = CreateLabel("L_case_arm");

        uint nextTestLabel = CreateLabel("L_case_test");
        EmitCaseLabelTest(tree, idx, group.FirstPair, group.SelectorSlot, nextTestLabel, builder);
        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, armLabel);
        ProcessNode(tree, armIdx, builder);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(group.EndLabel));

        for (int pairIdx = group.FirstPair + 1; pairIdx <= group.LastPair; pairIdx++)
        {
            Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, nextTestLabel);
            uint skipLabel = pairIdx == group.LastPair
                ? group.AfterGroupLabel
                : CreateLabel("L_case_test");
            EmitCaseLabelTest(tree, idx, pairIdx, group.SelectorSlot, skipLabel, builder);
            Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(armLabel));
            nextTestLabel = skipLabel;
        }
    }

    private void ProcessRepeat(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 2) return;

        int bodyIdx = ChildIndex(tree, idx, 0);
        int condIdx = ChildIndex(tree, idx, 1);

        uint loopLabelOffset = CreateLabel("L_repeat");
        uint endLabelOffset = CreateLabel("L_repeat_end");

        // The body runs before the first condition test — that ordering is
        // what distinguishes repeat from while. The back-edge fires while
        // the exit condition is false, so the loop exits when it holds.
        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, loopLabelOffset);
        ProcessNode(tree, bodyIdx, builder);
        EmitConditionalBranch(tree, condIdx, builder, loopLabelOffset, branchWhenTrue: false);
        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, endLabelOffset);
    }

    // A `for` loop: children [var, initial, final, body], payload =
    // direction (0 = to, 1 = downto). Pascal evaluates the initial and
    // final expressions once, assigns the initial value to the control
    // variable, then repeats the body while the variable has not passed
    // the final value, stepping it by one after each iteration. The
    // final value is materialized into its own slot before the loop so
    // a body that modifies a variable the final expression read cannot
    // move the bound. The slot is a named internal (`__for_end_N`), not
    // a `__tmp_` temp: a temp Assign only declares the accumulator's
    // current value, while this Assign must copy the final value (both
    // bytes when it is wide) into storage the loop tests read.
    //
    // The head test is a signed comparison built from the one carry
    // branch the encoding provides: after a 6502 CMP, carry is set
    // exactly when left >= right unsigned, so the Bcs marker makes the
    // following Branch fire exactly on the continue condition: `to`
    // continues while the variable has not passed the bound, and
    // `downto` while it has not dropped below it, with the compare
    // operands arranged so carry-set means continue. Signed order
    // comes from biasing both sides by 32768
    // first: adding $8000 flips the sign bit, so unsigned order on
    // the biased values is signed order on the originals (-2 biases
    // to 32766, 2 to 32770). Without the bias a negative bound reads
    // as a large unsigned value and `for i := -2 to 2` skips its body
    // entirely. The bound is biased once before the loop
    // (`__for_end_biased_N`); the control variable is biased at each
    // head test, since the body and step change it.
    //
    // After the body, an equality test exits the loop when the
    // control variable has reached the final value, before the step:
    // stepping past the final value wraps at the extremes (`downto
    // 0` would step to 65535, which the head test still accepts, and
    // the loop would never finish; `to` the maximum wraps the same
    // way). Equality is sign-agnostic, so it needs no bias. Pascal
    // leaves the control variable undefined after the loop; leaving
    // it at the final value is within that contract.
    private void ProcessFor(HlirTree tree, int idx, InstListBuilder builder)
    {
        var children = tree.Children(idx);
        if (children.Length < 4)
        {
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"HlirTreeToMlirTransformer has no MLIR lowering for a For node with " +
                $"{children.Length} children at tree index {idx}; a for loop needs a " +
                "control variable, an initial value, a final value, and a body.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    [TreeIndexKey] = idx,
                    [HlirKindKey] = nameof(HlirNodeKind.For),
                });
        }

        int varIdx = ChildIndex(tree, idx, 0);
        int initialIdx = ChildIndex(tree, idx, 1);
        int finalIdx = ChildIndex(tree, idx, 2);
        int bodyIdx = ChildIndex(tree, idx, 3);
        bool downto = tree[idx].Payload != 0;

        var varNode = tree[varIdx];
        if ((HlirNodeKind)varNode.Kind != HlirNodeKind.Identifier)
        {
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"HlirTreeToMlirTransformer has no MLIR lowering for a For control " +
                $"variable of kind '{(HlirNodeKind)varNode.Kind}' at tree index {varIdx}; " +
                "the control variable must be an identifier.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    [TreeIndexKey] = varIdx,
                    [HlirKindKey] = nameof(HlirNodeKind.For),
                });
        }
        uint varOffset = varNode.Payload;

        // Capture both bounds into their own slots, in evaluation
        // order, before writing the control variable: a bound that
        // reads the control variable (`for i := 1 to i`) must see its
        // pre-loop value, and an initial expression returning a live
        // variable slot must keep its value even if evaluating the
        // final expression changes that slot.
        int forIndex = _forCounter++;
        uint initialSlot = EvaluateExpression(tree, initialIdx, builder, out _);
        uint initialOffset = _pool.Intern($"__for_initial_{forIndex}");
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, initialOffset, initialSlot);
        ReleaseCallResultSlot(initialSlot);

        uint finalSlot = EvaluateExpression(tree, finalIdx, builder, out _);
        uint endOffset = _pool.Intern($"__for_end_{forIndex}");
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, endOffset, finalSlot);
        ReleaseCallResultSlot(finalSlot);
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, varOffset, initialOffset);
        uint biasedEndOffset = _pool.Intern($"__for_end_biased_{forIndex}");
        uint biasedEndTemp = EmitBiasedValue(endOffset, builder, scratch: 0);
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, biasedEndOffset, biasedEndTemp);

        uint loopLabelOffset = CreateLabel("L_for");
        uint bodyLabelOffset = CreateLabel("L_for_body");
        uint endLabelOffset = CreateLabel("L_for_end");

        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, loopLabelOffset);
        uint biasedVarTemp = EmitBiasedValue(varOffset, builder, scratch: 0);
        if (downto)
            Emit(builder, (byte)MlirInstructionKind.Compare, InstructionFlag.None, biasedVarTemp, biasedEndOffset);
        else
            Emit(builder, (byte)MlirInstructionKind.Compare, InstructionFlag.None, biasedEndOffset, biasedVarTemp);
        Emit(builder, (byte)MlirInstructionKind.BranchOnGreaterOrEqual, InstructionFlag.None);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(bodyLabelOffset));
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(endLabelOffset));
        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, bodyLabelOffset);
        ProcessNode(tree, bodyIdx, builder);

        // Exit on reaching the final value, before stepping past it
        // (see the equality note above): Compare(var, bound) with a
        // BranchOnEqual marker branches on equal to the end.
        Emit(builder, (byte)MlirInstructionKind.Compare, InstructionFlag.None, varOffset, endOffset);
        Emit(builder, (byte)MlirInstructionKind.BranchOnEqual, InstructionFlag.None);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(endLabelOffset));

        // Step the control variable by one through the ordinary
        // arithmetic shape (op, temp declaration, assign back), so the
        // backend's width inference sees the possible carry/borrow and
        // widens the variable instead of wrapping it at a byte boundary.
        string temp = NewTemp();
        uint tempOffset = _pool.Intern(temp);
        uint oneOffset = _pool.Intern("1");
        Emit(builder, downto ? (byte)MlirInstructionKind.Subtract : (byte)MlirInstructionKind.Add,
            InstructionFlag.None, varOffset, oneOffset);
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, tempOffset, 0);
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, varOffset, tempOffset);

        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(loopLabelOffset));
        Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, endLabelOffset);
    }

    // Biases a 16-bit value by 32768 into one of the two reusable
    // scratch temps: adding $8000 flips the sign bit, so unsigned
    // comparison of biased values decides signed order of the
    // originals. The wide literal makes the backend lower the Add as
    // two byte pairs and record the temp at two slots, so a following
    // compare reads both bytes. Callers pass scratch 0 and 1 for a
    // pair that must stay distinct while its compare is live; a lone
    // bias (the for-loop head test, whose biased bound is copied to
    // its own slot first) uses scratch 0.
    private uint EmitBiasedValue(uint slot, InstListBuilder builder, int scratch)
    {
        uint tempOffset = _biasScratchOffsets[scratch];
        if (tempOffset == 0)
            tempOffset = _biasScratchOffsets[scratch] = _pool.Intern(NewTemp());
        uint biasOffset = _pool.Intern("32768");
        Emit(builder, (byte)MlirInstructionKind.Add, InstructionFlag.None, slot, biasOffset);
        Emit(builder, (byte)MlirInstructionKind.Assign, InstructionFlag.None, tempOffset, 0);
        return tempOffset;
    }

    // The relational operators, by the payload char the frontend assigns
    // them ('!' is `<>`, 'L' is `<=`, 'G' is `>=`). A relational condition
    // keeps its comparison encoding; every other expression condition is
    // a value condition and is evaluated, then tested against zero.
    private static bool IsComparisonOp(char op) =>
        op is '=' or '!' or '<' or '>' or 'L' or 'G';

    // Emits a branch to the target taken exactly when the condition
    // has the requested truth value. Every caller today branches on
    // false: skip the then-arm, exit the while, repeat until true.
    // the true polarity exists for `not`, which recurses into its
    // operand with the polarity flipped instead of evaluating a
    // complement. Validation runs once here, on the whole condition:
    // the recursive core must not re-validate an operand as a fresh
    // root, or a comparison under a `not` inside a compound condition
    // would slip past the nested-comparison rejection
    // ValidateBranchCondition enforces there.
    private void EmitConditionalBranch(HlirTree tree, int condIdx, InstListBuilder builder, uint targetLabelOffset, bool branchWhenTrue)
    {
        ValidateBranchCondition(tree, condIdx);
        EmitConditionalBranchCore(tree, condIdx, builder, targetLabelOffset, branchWhenTrue);
    }

    private void EmitConditionalBranchCore(HlirTree tree, int condIdx, InstListBuilder builder, uint labelOffset, bool branchWhenTrue)
    {
        var condNode = tree[condIdx];
        switch ((HlirNodeKind)condNode.Kind)
        {
            case HlirNodeKind.BinaryOp when IsComparisonOp((char)condNode.Payload):
                EmitComparisonBranch(tree, condIdx, builder, labelOffset, branchWhenTrue);
                break;

            case HlirNodeKind.UnaryOp when (char)condNode.Payload == '!':
                {
                    // `not` as a condition is logical negation:
                    // branching on `not operand` with one polarity is
                    // branching on the operand with the opposite, at
                    // any nesting depth. Evaluating the operand
                    // through the expression lowering instead would
                    // complement it bitwise — `not 1` is $FE, still
                    // nonzero — so a zero test on the complement
                    // never fires and the then-arm runs although the
                    // condition is false; handling only the outermost
                    // `not` leaves `not not a` with exactly that
                    // defect. Bitwise complement remains the value
                    // semantics (`x := not y`); a condition's operand
                    // is a Boolean, and Booleans here are 0/1, not
                    // 0/$FF.
                    var children = tree.Children(condIdx);
                    if (children.Length < 1)
                    {
                        throw new GameVmException(
                            ErrorCode.UnhandledInstruction,
                            $"HlirTreeToMlirTransformer has no MLIR lowering for a `not` " +
                            $"condition with no operand at tree index {condIdx}.",
                            ErrorSeverity.Error,
                            new Dictionary<string, object?>
                            {
                                [TreeIndexKey] = condIdx,
                                [HlirKindKey] = nameof(HlirNodeKind.UnaryOp),
                            });
                    }
                    EmitConditionalBranchCore(tree, ChildIndex(tree, condIdx, 0), builder, labelOffset, !branchWhenTrue);
                }
                break;

            case HlirNodeKind.BinaryOp:
            case HlirNodeKind.UnaryOp:
            case HlirNodeKind.Call:
            case HlirNodeKind.IndexedAccess:
            case HlirNodeKind.CheckedConvert:
                {
                    // A value condition (and/or, arithmetic, a call, an
                    // indexed element, or a nested expression): evaluate
                    // it through the expression lowering and branch on
                    // the result's truth. Treating
                    // it as a comparison instead would compare the operands
                    // against each other (for and/or).
                    uint resultSlot = EvaluateExpression(tree, condIdx, builder, out _);
                    EmitBranchOnTruth(builder, resultSlot, labelOffset, branchWhenTrue);
                    ReleaseCallResultSlot(resultSlot);
                }
                break;

            case HlirNodeKind.Identifier:
                // A bare identifier is a value condition over a single
                // slot, so it takes the same zero test as an evaluated
                // expression.
                EmitBranchOnTruth(builder, condNode.Payload, labelOffset, branchWhenTrue);
                break;

            case HlirNodeKind.LiteralBool:
                {
                    // The value is known at compile time: branch
                    // unconditionally exactly when the literal has the
                    // requested truth value, and emit nothing otherwise.
                    if ((condNode.Payload != 0) == branchWhenTrue)
                        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(labelOffset));
                }
                break;
            default:
                Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(labelOffset));
                break;
        }
    }

    // A comparison condition: branch to the target exactly when the
    // comparison has the requested truth value. Equality has both
    // markers (Transition renders BEQ, no marker renders BNE), so it
    // always branches directly. The relational ops take the carry
    // encoding the value position uses (EmitComparisonValue): after
    // CMP, carry is set exactly when the compared left is >= the
    // compared right, so `>` and `<=` compare swapped operands and
    // `<` and `>=` compare in order. BCS then fires on one truth
    // value of the comparison per op — false for `<`/`>`, true for
    // `<=`/`>=`. Where that is the truth value the branch needs, BCS
    // branches straight to the target; where it is the opposite,
    // there is no branch-on-carry-clear marker, so BCS branches over
    // an unconditional branch to the target. Treating `>`, `<=`, or
    // `>=` as equality instead chose the wrong arm (`if not (a > b)`
    // with a = 5, b = 3 ran its then-arm). The relational ops bias
    // both operands by 32768 before the compare (see EmitBiasedValue):
    // the carry test decides unsigned order, and `Integer` is signed,
    // so an unbiased compare reads -5 (stored 65531) as greater than 3
    // and runs the wrong arm. Equality is sign-agnostic and compares
    // the operands raw. The Cmp, marker, and Branch stay adjacent so
    // the backend's wide-compare path still recognizes the group.
    private void EmitComparisonBranch(HlirTree tree, int condIdx, InstListBuilder builder, uint labelOffset, bool branchWhenTrue)
    {
        var children = tree.Children(condIdx);
        if (children.Length < 2)
            return;

        char op = (char)tree[condIdx].Payload;
        int leftIdx = ChildIndex(tree, condIdx, 0);
        int rightIdx = ChildIndex(tree, condIdx, 1);
        uint leftOperand = EvaluateExpression(tree, leftIdx, builder, out _);
        // A bare identifier on the left is only a slot reference:
        // capture its value before the right operand evaluates, or
        // a call there that writes the identifier would change
        // what the compare reads (see EvaluateBinaryOp).
        bool captured = TryCaptureLeftIdentifier(
            tree, leftIdx, rightIdx, leftOperand, builder, out leftOperand);
        try
        {
            EmitComparisonBranchAfterLeft(
                tree, rightIdx, builder, labelOffset, branchWhenTrue, op, leftOperand);
        }
        finally
        {
            if (captured)
                _operandCaptureDepth--;
        }
    }

    private void EmitComparisonBranchAfterLeft(
        HlirTree tree, int rightIdx, InstListBuilder builder,
        uint labelOffset, bool branchWhenTrue, char op, uint leftOperand)
    {
        uint rightOperand = EvaluateExpression(tree, rightIdx, builder, out _);
        uint leftSlot = leftOperand;
        uint rightSlot = rightOperand;
        if (op is '<' or '>' or 'L' or 'G')
        {
            leftSlot = EmitBiasedValue(leftOperand, builder, scratch: 0);
            rightSlot = EmitBiasedValue(rightOperand, builder, scratch: 1);
        }
        bool swapOperands = op is '>' or 'L';

Emit(builder, (byte)MlirInstructionKind.Compare, InstructionFlag.None,
            swapOperands ? rightSlot : leftSlot, swapOperands ? leftSlot : rightSlot);
        // Release the operand captures, not the bias scratch slots
        // that replaced them in leftSlot/rightSlot: the captures are
        // dead once biased (or compared raw, for equality), and
        // releasing scratch retained a fresh capture per condition.
        ReleaseCallResultSlot(leftOperand);
        ReleaseCallResultSlot(rightOperand);

        if (op is '=' or '!')
        {
            // `=` is true exactly when equal and `<>` exactly when
            // not, so the marker follows from the op and the polarity.
            if ((op == '!') != branchWhenTrue)
                Emit(builder, (byte)MlirInstructionKind.BranchOnEqual, InstructionFlag.None);
            Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(labelOffset));
            return;
        }

        Emit(builder, (byte)MlirInstructionKind.BranchOnGreaterOrEqual, InstructionFlag.None);
        bool carryWhenTrue = op is 'L' or 'G';
        if (carryWhenTrue == branchWhenTrue)
        {
            Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(labelOffset));
        }
        else
        {
            uint skipLabelOffset = CreateLabel("L_cond_skip");
            Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(skipLabelOffset));
            Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.None, (uint)BlockIdForLabel(labelOffset));
            Emit(builder, (byte)MlirInstructionKind.Label, InstructionFlag.None, skipLabelOffset);
        }
    }

    private void EmitBranchOnTruth(InstListBuilder builder, uint slot, uint labelOffset, bool branchWhenTrue)
    {
        if (branchWhenTrue)
            EmitBranchOnNonZero(builder, slot, labelOffset);
        else
            EmitBranchOnZero(builder, slot, labelOffset);
    }

    // Two condition shapes have no correct lowering yet and must fail
    // loudly rather than miscompile. Div/mod anywhere in a condition:
    // division has no lowering, so the
    // branch would silently test a wrong value. A comparison
    // nested inside a compound condition is still rejected even though
    // EvaluateExpression now materializes comparisons as 0/1 values:
    // the compound-condition path has not been verified end to end with
    // a materialized operand, so the rejection stays until the
    // comparisons-as-values slice lifts it deliberately. A comparison is
    // supported as the condition's root, or under a chain of `not`
    // operators at the root, where EmitConditionalBranch gives it its
    // comparison encoding with the polarity flipped per `not`.
    // A case selector has no correct lowering for div/mod either:
    // division has no lowering, so
    // the dispatch would silently test a wrong value. The check
    // mirrors ValidateBranchCondition but names the case selector, so
    // the diagnostic points at the construct that must change.
    // A comparison in a selector is likewise still rejected even though
    // EvaluateExpression now materializes comparisons as 0/1 values:
    // the dispatch path has not been verified end to end with a
    // comparison selector, so the rejection stays until the
    // comparisons-as-values slice lifts it deliberately. Unlike a branch
    // condition, a selector has no root position where a comparison
    // keeps its comparison encoding, so comparisons are rejected at any
    // depth.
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
                    $"at tree index {idx}: operator '{op}' is not supported as a selector yet, even though " +
                    $"comparisons now materialize as 0/1 values — the dispatch path has not been verified " +
                    $"end to end with a comparison selector.",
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
                    $"condition at tree index {idx}: a nested comparison is not supported as a condition " +
                    $"operand yet, even though comparisons now materialize as 0/1 values — the compound-" +
                    $"condition path has not been verified end to end with a materialized operand. A " +
                    $"comparison is supported as the whole condition, or under a chain of `not` operators only.",
                    ErrorSeverity.Error,
                    ConditionOperatorContext(idx, op));
            }
        }

        // A `not` at the root passes root status to its operand: the
        // operand keeps the root encoding with flipped polarity, so a
        // comparison under a `not` chain is supported. Every other
        // operand position is nested and keeps the rejection.
        bool childIsRoot = isConditionRoot
            && (HlirNodeKind)node.Kind == HlirNodeKind.UnaryOp
            && (char)node.Payload == '!';
        var children = tree.Children(idx);
        for (int i = 0; i < children.Length; i++)
            ValidateConditionNode(tree, children[i], childIsRoot);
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
    // is the skip/exit/else label in every caller.
    private void EmitBranchOnZero(InstListBuilder builder, uint slot, uint labelOffset)
    {
        Emit(builder, (byte)MlirInstructionKind.Compare, InstructionFlag.None, slot, 0);
        Emit(builder, (byte)MlirInstructionKind.BranchOnEqual, InstructionFlag.None);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(labelOffset));
    }

    // Branch to the target exactly when the slot holds a nonzero value:
    // Cmp against zero with no marker, so the backend renders BNE (fire
    // on Z clear).
    private void EmitBranchOnNonZero(InstListBuilder builder, uint slot, uint labelOffset)
    {
        Emit(builder, (byte)MlirInstructionKind.Compare, InstructionFlag.None, slot, 0);
        Emit(builder, (byte)MlirInstructionKind.Branch, InstructionFlag.Conditional, (uint)BlockIdForLabel(labelOffset));
    }

}
