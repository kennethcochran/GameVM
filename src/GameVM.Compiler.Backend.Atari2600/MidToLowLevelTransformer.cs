using System;
using System.Collections.Generic;
using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.IR.Interfaces;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;

namespace GameVM.Compiler.Backend.Atari2600
{
    /// <summary>
    /// Transforms MLIR (Mid-Level IR) to LLIR (Low-Level IR) for the Atari 2600 target.
    /// Resolves StringPool offsets to zero-page addresses (deterministic allocation from $80 up to a ceiling below the
    /// deepest live JSR frame, TIA register mapping), and lowers semantic
    /// arithmetic/compare/branch/call into LLIR Load/Store/Add/Sub/Cmp/Branch/Jump instructions.
    /// </summary>
    public class MidToLowLevelTransformer : IIRSlabTransformer
    {
        // Error-context key naming the MLIR slab index in GameVmException
        // data dictionaries; shared by every throw site in this class so
        // the key is spelled one way everywhere.
        private const string SlabIndexKey = "SlabIndex";
        private const string MlirKindKey = "MlirKind";
        private const string TempPrefix = "__tmp_";
        private const string InvalidPoolOffsetPrefix = "<invalid_pool_offset";

        private readonly Dictionary<string, string> _addressMap = new(StringComparer.OrdinalIgnoreCase);

        // Deterministic allocation of user variables to zero-page
        // addresses from $80 upward; the top of RAM is reserved for
        // the 6502 stack — the 2600's 128 bytes of RAM are shared
        // between zero page and stack (see _maxCallDepth).
        private readonly Dictionary<string, ushort> _userAddresses = new(StringComparer.OrdinalIgnoreCase);

        // Compiler-internal scratch (multiply routine) lives in its own
        // name map, so a user variable named "__mul_m" gets a different
        // address than the scratch. Both maps share the address cursor
        // below, so no two names ever share an address.
        private readonly Dictionary<string, ushort> _scratchAddresses = new(StringComparer.OrdinalIgnoreCase);
        private ushort _nextUserAddress = 0x80;

        // Deepest chain of simultaneously live JSR frames in the slab
        // being transformed, at least one: the reset prologue sets SP
        // to $FF, so the first call pushes its return address at
        // $FE-$FF and every nested call pushes two bytes lower.
        // Static storage must stop below the deepest frame, so
        // allocation consults this depth for its ceiling. Computed
        // once per TransformSlab call by ComputeMaxCallDepth.
        private int _maxCallDepth = 1;

        // Sentinel naming the implicit program entry in the call graph.
        private const uint PROGRAM_ENTRY = uint.MaxValue;

        // Width in zero-page slots of each variable in the slab being
        // transformed (1 or 2), inferred up front by InferWidths.
        // Integer values are 16-bit: a variable takes two consecutive
        // slots, low byte first, when it holds a value above 255, is the
        // result of 16-bit arithmetic, or is copied from such a value.
        // A variable with no such evidence keeps one slot, so small
        // values keep the established single-slot lowering. Recomputed
        // for every TransformSlab call; allocation consults it through
        // WidthOf, which defaults an unrecorded name to one slot.
        private readonly Dictionary<string, int> _variableWidths = new(StringComparer.OrdinalIgnoreCase);

        // Array storage reserved by ReserveStorage in the slab being
        // transformed: name -> byte extent. The base address lives in
        // _userAddresses like any variable, but the extent is what
        // allocation handed out, and a scalar use of the name (an
        // Assign or arithmetic operand naming the whole array) must
        // fail loudly instead of touching only its first element.
        private readonly Dictionary<string, int> _reservedStorage = new(StringComparer.OrdinalIgnoreCase);

        // Counter for result slots invented by a wide op that no
        // following Assign names (defensive only: real MLIR always
        // names the result temp in the next instruction).
        private int _wideTempCounter;

        // Counter for the fall-through labels a wide comparison invents
        // (one per wide Cmp that needs to skip its second decision — the
        // `<>`/`<` shapes). The counter is never reset and only ever
        // increases, which keeps generated names unique among
        // themselves. FreshWideCmpLabel also skips any name the input
        // slab already carries, which the counter alone cannot rule out.
        private int _wideCmpCounter;

        // Branch targets arrive as Block IDs (the MLIR CFG encoding):
        // the Block ID of each target block mapped to the pool offset of
        // the Label that opens it, so the LLIR keeps the label-offset
        // encoding the code generator resolves. Rebuilt on every
        // TransformSlab call, like the width table — it describes one
        // slab, never the transformer's history.
        private Dictionary<int, uint> _labelByBlock = new();

        public MidToLowLevelTransformer()
        {
            InitializeAddressMap();
        }

        /// <summary>
        /// Transforms an MLIR slab to LLIR slab for Atari 2600 target.
        /// </summary>
        public InstList TransformSlab(InstList inputSlab, StringPool stringPool)
        {
            if (inputSlab.Count == 0)
            {
                return Empty();
            }

            // Each compilation is independent: allocation starts from a
            // clean slate, so an address handed out for an earlier slab
            // cannot survive into this one and collide with a variable
            // whose width changed between compilations.
            _userAddresses.Clear();
            _scratchAddresses.Clear();
            _reservedStorage.Clear();
            _nextUserAddress = 0x80;
            _maxCallDepth = ComputeMaxCallDepth(inputSlab);

            // Widths are a property of the whole slab, not of the first
            // use: a declaration Assign(x, 0) precedes x := 300 in real
            // MLIR, so a single pass would fix x at one slot before ever
            // seeing the wide value. Infer every variable's width up
            // front, then allocate with the final widths.
            InferWidths(inputSlab, stringPool);

            // Indices consumed by a wide Add/Sub's lookahead: the
            // Assign(tmp, 0) that names its result temp, and the
            // Assign(target, tmp) when the result stores straight into
            // its target. Both are no-ops once the Add/Sub has stored
            // both bytes itself.
            var consumed = new HashSet<int>();

            var builder = new InstListBuilder();

            _labelByBlock = BuildLabelByBlock(inputSlab);

            for (int i = 0; i < inputSlab.Count; i++)
            {
                if (consumed.Contains(i))
                    continue;

                byte kind = inputSlab.GetKind(i);
                ReadOnlySpan<uint> operands = inputSlab.GetOperands(i);

                switch ((MlirInstructionKind)kind)
                {
                    case MlirInstructionKind.Label:
                        uint labelName = operands.Length > 0 ? operands[0] : 0;
                        builder.Add((byte)LlirInstructionKind.Label, InstructionFlag.None, 0, labelName);
                        break;

                    case MlirInstructionKind.Assign:
                        ProcessAssign(inputSlab, i, builder, stringPool);
                        break;

                    case MlirInstructionKind.Branch:
                        ProcessBranch(inputSlab, i, builder);
                        break;

                    case MlirInstructionKind.BranchOnEqual:
                        // Branch-on-equal marker: consumed, not copied.
                        // ProcessBranch (for the Branch that follows) reads
                        // this marker from the input slab to decide polarity
                        // and re-emits it ahead of the LLIR Branch, so
                        // emitting it here as well would duplicate it.
                        break;

                    case MlirInstructionKind.BranchOnGreaterOrEqual:
                        // Branch-on-greater-or-equal marker: consumed, not copied.
                        // ProcessBranch (for the Branch that follows) reads
                        // this marker from the input slab to decide polarity
                        // and re-emits it ahead of the LLIR Branch, so
                        // emitting it here as well would duplicate it.
                        break;

                    case MlirInstructionKind.Call:
                        ProcessCall(inputSlab, i, builder);
                        break;

                    case MlirInstructionKind.Return:
                        uint retVal = operands.Length > 0 ? operands[0] : 0;
                        // Preserve instruction flags (notably CalleeReturn)
                        // so the code generator can tell a callee return
                        // (RTS) from the program-entry return (halt loop).
                        builder.Add((byte)LlirInstructionKind.Return, (InstructionFlag)inputSlab.GetFlags(i), 0, retVal);
                        break;

                    case MlirInstructionKind.Nop:
                        // Benign no-op (empty statement, empty block): skip
                        // it. Emits zero bytes — on a 4K 2600 ROM, padding
                        // NOPs for scaffolding would be pure waste.
                        break;

                    case MlirInstructionKind.ReserveStorage:
                        ProcessReserveStorage(i, operands, stringPool);
                        break;

                    case MlirInstructionKind.IndexedRead:
                        ProcessIndexedRead(i, operands, builder, stringPool);
                        break;

                    case MlirInstructionKind.IndexedWrite:
                        ProcessIndexedWrite(i, operands, builder, stringPool);
                        break;

                    case MlirInstructionKind.CheckedConvert:
                        ProcessCheckedConvert(i, operands, builder, stringPool);
                        break;

                    case MlirInstructionKind.Output:
                        // write/writeln have no lowering on this target: the
                        // 2600 has no console. Fail loudly instead of silently
                        // dropping the construct.
                        throw new GameVmException(
                            ErrorCode.UnhandledInstruction,
                            $"MidToLowLevelTransformer has no LLIR lowering for MLIR instruction " +
                            $"'Output' (kind 0x{kind:X2}) at slab index {i}. The construct is not " +
                            "supported on the Atari 2600 target (write/writeln require a console).",
                            ErrorSeverity.Error,
                            new Dictionary<string, object?>
                            {
                                [SlabIndexKey] = i,
                                [MlirKindKey] = nameof(MlirInstructionKind.Output),
                                ["MlirKindByte"] = kind,
                            });

                    default:
                        MapArithmetic(inputSlab, i, kind, builder, stringPool, consumed);
                        break;
                }
            }

            return builder.Build();
        }

        /// <summary>
        /// Maps each target block to the pool offset of the Label that
        /// opens it. Keyed by the Block ID of the Label instruction
        /// itself; the first Label wins when a block carries more than
        /// one — a block is entered at its first instruction, so the
        /// branch target is the block's opening label.
        /// </summary>
        private static Dictionary<int, uint> BuildLabelByBlock(InstList inputSlab)
        {
            var labelByBlock = new Dictionary<int, uint>();
            for (int i = 0; i < inputSlab.Count; i++)
            {
                if (inputSlab.GetKind(i) == (byte)MlirInstructionKind.Label
                    && inputSlab.GetArgCount(i) >= 1)
                {
                    int blockId = inputSlab.GetBlockId(i);
                    if (blockId != 0 && !labelByBlock.ContainsKey(blockId))
                        labelByBlock[blockId] = inputSlab.GetOperand(i, 0);
                }
            }
            return labelByBlock;
        }

        private static InstList Empty()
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

        /// <summary>Reserves an array's whole extent at its declaration
        /// point in the stream, so every element has its own zero-page
        /// address and no later variable is allocated inside the array.
        /// Emits no LLIR: RAM starts zeroed by the reset prologue, like
        /// every other variable. The name allocates RAM even when it
        /// matches a hardware register — an array is storage, never a
        /// register — and reserving one name twice is malformed MLIR:
        /// the second extent would alias or strand the first.</summary>
        private void ProcessReserveStorage(int instIdx, ReadOnlySpan<uint> operands, StringPool stringPool)
        {
            if (operands.Length < 2 || operands[1] == 0)
                throw MalformedIndexed(instIdx, "ReserveStorage", operands.Length,
                    "a name and a positive byte count");
            string name = stringPool.Resolve(operands[0]);
            if (name.Length == 0 || _reservedStorage.ContainsKey(name) || _userAddresses.ContainsKey(name))
                throw MalformedIndexed(instIdx, "ReserveStorage", operands.Length,
                    $"a single reservation for '{name}', which is not already allocated");
            ushort baseAddr = AllocateZeroPageAddress(name);
            for (uint extra = 1; extra < operands[1]; extra++)
                AllocateZeroPageAddress(name);
            _userAddresses[name] = baseAddr;
            _reservedStorage[name] = (int)operands[1];
        }

        /// <summary>Lowers an element read to LLIR LoadIndexed: the
        /// result temp takes the element's width, so a two-byte element
        /// lands in two temp slots and a following copy moves both
        /// bytes instead of truncating the element to its low byte.</summary>
        private void ProcessIndexedRead(
            int instIdx, ReadOnlySpan<uint> operands, InstListBuilder builder, StringPool stringPool)
        {
            if (operands.Length < 4 || (operands[3] != 1 && operands[3] != 2))
                throw MalformedIndexed(instIdx, "IndexedRead", operands.Length,
                    "a result temp, a base, an offset, and an element size of 1 or 2");
            string destName = stringPool.Resolve(operands[0]);
            RecordWidth(destName, (int)operands[3]);
            ushort destAddr = GetAddressForVariable(destName);
            ushort baseAddr = ReservedBaseAddress(instIdx, "IndexedRead", operands[1], stringPool);
            (uint offset, uint offsetIsAddress) = SourceByte(stringPool, operands[2], high: false);
            builder.Add((byte)LlirInstructionKind.LoadIndexed, InstructionFlag.None, 0,
                new uint[] { destAddr, baseAddr, offset, offsetIsAddress, operands[3] });
        }

        /// <summary>Lowers an element write to LLIR StoreIndexed. The
        /// value's bytes come from its slot or literal exactly as a
        /// wide op reads them: a one-slot value stored into a two-byte
        /// element writes immediate 0 as the high byte, so no stale
        /// byte survives from a previous wider element value.</summary>
        private void ProcessIndexedWrite(
            int instIdx, ReadOnlySpan<uint> operands, InstListBuilder builder, StringPool stringPool)
        {
            if (operands.Length < 4 || (operands[3] != 1 && operands[3] != 2))
                throw MalformedIndexed(instIdx, "IndexedWrite", operands.Length,
                    "a base, an offset, a value, and an element size of 1 or 2");
            ushort baseAddr = ReservedBaseAddress(instIdx, "IndexedWrite", operands[0], stringPool);
            (uint offset, uint offsetIsAddress) = SourceByte(stringPool, operands[1], high: false);
            (uint low, uint lowIsAddress) = SourceByte(stringPool, operands[2], high: false);
            (uint high, uint highIsAddress) = SourceByte(stringPool, operands[2], high: true);
            builder.Add((byte)LlirInstructionKind.StoreIndexed, InstructionFlag.None, 0,
                new uint[]
                {
                    baseAddr, offset, offsetIsAddress, low, lowIsAddress,
                    high, highIsAddress, operands[3],
                });
        }

        /// <summary>Lowers a checked conversion to LLIR
        /// CheckedConvert: the value's two bytes and the interval
        /// travel as operands, and the code generator emits the
        /// runtime check that stops the program instead of storing
        /// a truncated low byte. This backend's conversion result
        /// is one byte, so an interval reaching outside 0..255 has
        /// no lowering here and fails loudly at compile time rather
        /// than checking against a narrower interval than the IR
        /// states.</summary>
        private void ProcessCheckedConvert(
            int instIdx, ReadOnlySpan<uint> operands, InstListBuilder builder, StringPool stringPool)
        {
            int lower = operands.Length >= 4 ? unchecked((int)operands[2]) : 0;
            int upper = operands.Length >= 4 ? unchecked((int)operands[3]) : -1;
            if (operands.Length < 4 || lower < 0 || upper > 255 || lower > upper)
                throw MalformedIndexed(instIdx, "CheckedConvert", operands.Length,
                    "a result slot, a value slot, and an interval inside 0..255");
            string destName = stringPool.Resolve(operands[0]);
            if (!IsName(destName))
                throw MalformedIndexed(instIdx, "CheckedConvert", operands.Length,
                    "a result slot naming storage for the converted byte");
            ushort destAddr = GetAddressForVariable(destName);
            (uint low, uint lowIsAddress) = SourceByte(stringPool, operands[1], high: false);
            (uint high, uint highIsAddress) = SourceByte(stringPool, operands[1], high: true);
            builder.Add((byte)LlirInstructionKind.CheckedConvert, InstructionFlag.None, 0,
                new uint[]
                {
                    destAddr, low, lowIsAddress, high, highIsAddress,
                    operands[2], operands[3],
                });
            // A two-byte destination keeps a stale high byte from
            // a previous wider value — MLIR permits distinct
            // result and source slots, so dst = 300 converted
            // from src = 7 would read back 263. Zero-extend:
            // load immediate zero (the accumulator otherwise
            // holds the converted low byte) and store it at
            // destination + 1, the single-operand Store shape
            // every other high-byte clear here uses, then reload
            // the converted low byte: a following temp consumer
            // may read the result from the accumulator, which
            // the zero load would otherwise leave holding zero.
            // WidthOf keeps a one-slot hardware register from
            // spilling into its neighbour.
            if (WidthOf(destName) == 2)
            {
                builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0);
                builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0,
                    (ushort)(destAddr + 1));
                builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0,
                    destAddr, 0);
            }
        }

        /// <summary>The base address of reserved array storage. An
        /// indexed access naming storage no ReserveStorage reserved is
        /// malformed MLIR: allocating a scalar slot for the base here
        /// would silently overlap the elements with later variables.</summary>
        private ushort ReservedBaseAddress(int instIdx, string kindName, uint baseSlot, StringPool stringPool)
        {
            string name = stringPool.Resolve(baseSlot);
            if (!_reservedStorage.ContainsKey(name) || !_userAddresses.TryGetValue(name, out ushort baseAddr))
                throw MalformedIndexed(instIdx, kindName, 0,
                    $"reserved array storage for '{name}'");
            return baseAddr;
        }

        private static GameVmException MalformedIndexed(
            int instIdx, string kindName, int operandCount, string expectation)
        {
            return new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"MidToLowLevelTransformer cannot lower MLIR {kindName} at slab index " +
                $"{instIdx}: expected {expectation}, got {operandCount} operand(s). " +
                "Lowering it anyway would silently address the wrong storage.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    [SlabIndexKey] = instIdx,
                    [MlirKindKey] = kindName,
                    ["OperandCount"] = operandCount,
                });
        }

        /// <summary>Maps an arithmetic/compare MLIR op to its LLIR op with resolved operands.</summary>
        private void MapArithmetic(InstList inputSlab, int instIdx, byte kind, InstListBuilder builder, StringPool stringPool, HashSet<int> consumed)
        {
            ReadOnlySpan<uint> operands = inputSlab.GetOperands(instIdx);
            byte llirKind = MapToLlirKind(kind, instIdx);

            if (TryEmitMultiply(inputSlab, instIdx, builder, stringPool, llirKind, operands, consumed))
                return;
            if (TryEmitLoadThenOp(inputSlab, instIdx, builder, stringPool, llirKind, operands, consumed))
                return;
            if (TryEmitBitwiseNot(inputSlab, instIdx, builder, stringPool, llirKind, operands, consumed))
                return;

            EmitResolvedOp(builder, stringPool, llirKind, operands);
        }

        /// <summary>Maps an MLIR arithmetic/compare kind to its LLIR kind.
        /// A kind with no LLIR mapping fails loudly: emitting a Nop for it
        /// would silently drop the computation from the ROM.</summary>
        private static byte MapToLlirKind(byte kind, int instIdx)
        {
            byte llirKind = (MlirInstructionKind)kind switch
            {
                MlirInstructionKind.Add => (byte)LlirInstructionKind.Add,
                MlirInstructionKind.Subtract => (byte)LlirInstructionKind.Sub,
                MlirInstructionKind.Multiply => (byte)LlirInstructionKind.Multiply,
                MlirInstructionKind.BitwiseAnd => (byte)LlirInstructionKind.BitwiseAnd,
                MlirInstructionKind.BitwiseOr => (byte)LlirInstructionKind.BitwiseOr,
                MlirInstructionKind.BitwiseNot => (byte)LlirInstructionKind.BitwiseNot,
                MlirInstructionKind.Compare => (byte)LlirInstructionKind.Cmp,
                MlirInstructionKind.Constant => (byte)LlirInstructionKind.Load,
                _ => (byte)LlirInstructionKind.Nop
            };

            if (llirKind == (byte)LlirInstructionKind.Nop)
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"MidToLowLevelTransformer has no LLIR mapping for MLIR instruction " +
                    $"kind 0x{kind:X2} at slab index {instIdx}.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        [SlabIndexKey] = instIdx,
                        ["MlirKindByte"] = kind,
                    });

            return llirKind;
        }

        /// <summary>Lowers a Multiply. A product that provably fits in
        /// one byte keeps the narrow form: Load the left operand, then
        /// Multiply with the right operand plus the shift-and-add
        /// scratch. Any other product — a wide operand, or two narrow
        /// operands whose product can exceed 255 — takes the wide form
        /// (see EmitWideMultiply): the narrow routine multiplies only
        /// the low bytes, so 300 * 2 would yield 88 instead of 600, a
        /// silent miscompile. A Multiply with fewer than two operands
        /// is malformed: the fallback would emit an underspecified
        /// LLIR Multiply that code generation cannot emit, silently
        /// truncating the ROM at that instruction. Returns false when
        /// the op is not a Multiply.</summary>
        private bool TryEmitMultiply(InstList inputSlab, int instIdx, InstListBuilder builder, StringPool stringPool, byte llirKind, ReadOnlySpan<uint> operands, HashSet<int> consumed)
        {
            if (llirKind != (byte)LlirInstructionKind.Multiply)
                return false;

            if (operands.Length < 2)
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"MidToLowLevelTransformer cannot lower MLIR Multiply at slab index {instIdx}: " +
                    $"expected at least two operands (left, right), got {operands.Length}.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        [SlabIndexKey] = instIdx,
                        [MlirKindKey] = nameof(MlirInstructionKind.Multiply),
                        ["OperandCount"] = operands.Length,
                    });

            if (ResultWidth(llirKind, operands, stringPool) == 2
                || ResultTempWidth(inputSlab, instIdx, stringPool) == 2)
                EmitWideMultiply(inputSlab, instIdx, builder, stringPool, operands, consumed);
            else
                EmitMultiplyOp(builder, stringPool, operands);
            return true;
        }

        /// <summary>Whether a kind lowers as Load(left) then op(right), with
        /// the result in the accumulator: the binary arithmetic and bitwise
        /// ops (Add/Sub/BitwiseAnd/BitwiseOr) and Cmp, which needs A holding
        /// the left value before the compare.</summary>
        private static bool IsLoadThenOpKind(byte llirKind)
        {
            return llirKind == (byte)LlirInstructionKind.Add
                || llirKind == (byte)LlirInstructionKind.Sub
                || llirKind == (byte)LlirInstructionKind.BitwiseAnd
                || llirKind == (byte)LlirInstructionKind.BitwiseOr
                || llirKind == (byte)LlirInstructionKind.Cmp;
        }

        /// <summary>Lowers a two-operand op as Load(left) then op(right).
        /// Returns false when the kind is not a load-then-op kind or the op
        /// carries fewer than two operands; such short forms fall through to
        /// the resolved-operand fallback below. Add/Sub of 16-bit values
        /// take the wide path instead: a low byte pair that stores its
        /// result, then a high byte pair that consumes the low pair's
        /// carry (Add) or borrow (Sub). A Sub carrying WideResult takes
        /// the wide path too: it is a unary minus, whose contract is a
        /// 16-bit result regardless of operand width. An Add/Sub whose
        /// result temp recorded width 2 takes the wide path too, even
        /// with one-byte operands: its result cannot provably fit in
        /// one byte (see InferWidths), so the narrow path would drop
        /// its carry or borrow. BitwiseAnd/Or take the wide path when
        /// their result cannot provably fit in one byte (see
        /// ResultWidth): AND/OR of only the low bytes would drop a
        /// wide operand's high byte. A Cmp of 16-bit
        /// values takes the wide compare path instead (see EmitWideCmp):
        /// a single-byte Cmp would decide the following branch on the
        /// low bytes alone, so `x := 256; if x = 0` would take the
        /// then-arm and a case selector of 251 would match a -5 label.</summary>
        private bool TryEmitLoadThenOp(InstList inputSlab, int instIdx, InstListBuilder builder, StringPool stringPool, byte llirKind, ReadOnlySpan<uint> operands, HashSet<int> consumed)
        {
            if (!IsLoadThenOpKind(llirKind) || operands.Length < 2)
                return false;

            if ((llirKind == (byte)LlirInstructionKind.Add || llirKind == (byte)LlirInstructionKind.Sub)
                && (ArithmeticWidth(operands, stringPool) == 2
                    || ResultTempWidth(inputSlab, instIdx, stringPool) == 2
                    || IsWideResult(inputSlab, instIdx)))
            {
                EmitWideLoadThenOp(inputSlab, instIdx, builder, stringPool, llirKind, operands, consumed);
                return true;
            }

            if ((llirKind == (byte)LlirInstructionKind.BitwiseAnd
                    || llirKind == (byte)LlirInstructionKind.BitwiseOr)
                && (ResultWidth(llirKind, operands, stringPool) == 2
                    || ResultTempWidth(inputSlab, instIdx, stringPool) == 2))
            {
                EmitWideLoadThenOp(inputSlab, instIdx, builder, stringPool, llirKind, operands, consumed);
                return true;
            }

            if (llirKind == (byte)LlirInstructionKind.Cmp
                && ArithmeticWidth(operands, stringPool) == 2
                && TryEmitWideCmp(inputSlab, instIdx, builder, stringPool, operands, consumed))
            {
                return true;
            }

            EmitLoadThenOp(builder, stringPool, llirKind, operands);
            return true;
        }

        /// <summary>Lowers a 16-bit Cmp as two byte compares feeding the
        /// following conditional branch. The Cmp is wide only when the
        /// branch group follows it directly — Cmp, then an optional
        /// Transition/Bcs marker, then a Conditional Branch — because
        /// only the branch reads the flags: a Cmp in expression
        /// position (followed by Assign(tmp, 1)) has no flag consumer,
        /// so it stays narrow.
        /// Returns false when the group does not follow, and the caller
        /// falls back to the narrow lowering. The marker selects the
        /// shape, and the branch fires exactly when the condition is
        /// false, as the narrow encoding does:
        ///  - No marker (BNE, `=` and case-label skip): compare the low
        ///    bytes and branch when they differ, then the high bytes and
        ///    branch when they differ — both branches to the same target.
        ///  - Transition (BEQ, `<>` and value conditions): compare the
        ///    low bytes and branch past the equal-branch when they differ,
        ///    then the high bytes and branch when both bytes are equal.
        ///  - Bcs (BCS, `&lt;`): compare the HIGH bytes first — when they
        ///    differ their carry decides, and the low bytes compare only
        ///    when the high bytes are equal. The first carry branch covers
        ///    the high-equal path, the second (after the fresh label) the
        ///    high-differ path; the flags survive the label untouched, so
        ///    a fall-through from the first can never re-fire the second.
        /// Every relation reaches this path through the same Bcs shape:
        /// the HLIR-to-MLIR lowering swaps operands for `&gt;` and
        /// `&lt;=` and biases both operands for signed order, so the
        /// wide compare only has to decide carry on both bytes.
        /// A one-slot operand has no high byte: its high contribution is
        /// immediate 0, which is exact — the missing byte is zero.</summary>
        private bool TryEmitWideCmp(InstList inputSlab, int instIdx, InstListBuilder builder, StringPool stringPool, ReadOnlySpan<uint> operands, HashSet<int> consumed)
        {
            int nextIdx = instIdx + 1;
            bool hasTransition = false;
            bool hasBcs = false;
            if (nextIdx < inputSlab.Count)
            {
                byte nextKind = inputSlab.GetKind(nextIdx);
                if (nextKind == (byte)MlirInstructionKind.BranchOnEqual)
                {
                    hasTransition = true;
                    nextIdx++;
                }
                else if (nextKind == (byte)MlirInstructionKind.BranchOnGreaterOrEqual)
                {
                    hasBcs = true;
                    nextIdx++;
                }
            }

            if (nextIdx >= inputSlab.Count
                || (MlirInstructionKind)inputSlab.GetKind(nextIdx) != MlirInstructionKind.Branch)
                return false;

            // An unflagged Branch is an unconditional jump, not this
            // compare's branch group: its target is reached regardless
            // of the compared bytes, so the compare result has no
            // consumer, and a polarity marker does not make it
            // conditional. Claiming it here would reach the target
            // only when a compared byte differs and fall through when
            // both are equal. Returning false leaves the marker to be
            // elided and the Branch to ProcessBranch, which emits the
            // Jump; the narrow compare's flags go unread.
            if (!((InstructionFlag)inputSlab.GetFlags(nextIdx))
                    .HasFlag(InstructionFlag.Conditional))
                return false;

            ReadOnlySpan<uint> branchOperands = inputSlab.GetOperands(nextIdx);
            if (branchOperands.Length < 1)
                return false;

            // The following Branch carries its target as a Block ID (the
            // MLIR CFG encoding): resolve it to the label's pool offset,
            // as ProcessBranch does. Passing the Block ID through would
            // let the code generator resolve it as a pool offset and
            // jump to the wrong address silently.
            uint target = ResolveBranchTarget(nextIdx, branchOperands[0], _labelByBlock);
            if (hasTransition || hasBcs)
                consumed.Add(instIdx + 1);
            consumed.Add(nextIdx);

            if (hasBcs)
            {
                uint freshOffset = FreshWideCmpLabel(inputSlab, stringPool);
                EmitLoadOperand(builder, stringPool, operands[0], high: true);
                builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, AddOperands(stringPool, operands[1], high: true));
                builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, freshOffset);
                EmitLoadOperand(builder, stringPool, operands[0], high: false);
                builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, AddOperands(stringPool, operands[1], high: false));
                builder.Add((byte)LlirInstructionKind.Bcs, InstructionFlag.None, 0);
                builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, target);
                builder.Add((byte)LlirInstructionKind.Label, InstructionFlag.None, 0, freshOffset);
                builder.Add((byte)LlirInstructionKind.Bcs, InstructionFlag.None, 0);
                builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, target);
                return true;
            }

            if (hasTransition)
            {
                uint freshOffset = FreshWideCmpLabel(inputSlab, stringPool);
                EmitLoadOperand(builder, stringPool, operands[0], high: false);
                builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, AddOperands(stringPool, operands[1], high: false));
                builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, freshOffset);
                EmitLoadOperand(builder, stringPool, operands[0], high: true);
                builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, AddOperands(stringPool, operands[1], high: true));
                builder.Add((byte)LlirInstructionKind.Transition, InstructionFlag.None, 0);
                builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, target);
                builder.Add((byte)LlirInstructionKind.Label, InstructionFlag.None, 0, freshOffset);
                return true;
            }

            EmitLoadOperand(builder, stringPool, operands[0], high: false);
            builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, AddOperands(stringPool, operands[1], high: false));
            builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, target);
            EmitLoadOperand(builder, stringPool, operands[0], high: true);
            builder.Add((byte)LlirInstructionKind.Cmp, InstructionFlag.None, 0, AddOperands(stringPool, operands[1], high: true));
            builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, target);
            return true;
        }

        /// <summary>Interns a fall-through label name for a wide
        /// comparison that cannot collide with a label the input slab
        /// already carries. Candidates are L_widecmp_N with N from the
        /// monotonic counter, which keeps generated names unique among
        /// themselves; a candidate the input slab already uses (as a
        /// Label or as a Branch target) is skipped, because interning it
        /// would return the input label's pool offset and merge the two
        /// targets in the code generator's address table.</summary>
        private uint FreshWideCmpLabel(InstList inputSlab, StringPool stringPool)
        {
            var inputLabelNames = new HashSet<string>(StringComparer.Ordinal);
            // Only Label instructions carry pool offsets: Branch
            // operands are Block IDs in the MLIR CFG encoding, so
            // resolving one as a string would read the wrong pool entry.
            for (int i = 0; i < inputSlab.Count; i++)
            {
                if (inputSlab.GetKind(i) != (byte)MlirInstructionKind.Label)
                    continue;
                ReadOnlySpan<uint> labelOperands = inputSlab.GetOperands(i);
                if (labelOperands.Length > 0)
                    inputLabelNames.Add(stringPool.Resolve(labelOperands[0]));
            }

            string candidate;
            do
            {
                candidate = $"L_widecmp_{_wideCmpCounter++}";
            }
            while (inputLabelNames.Contains(candidate));
            return stringPool.Intern(candidate);
        }

        /// <summary>Whether the Add/Sub at <paramref name="instIdx"/>
        /// carries the 16-bit-result marker: set only by the unary-minus
        /// lowering, whose contract is a 16-bit result regardless of
        /// operand width. A source-written binary Add/Sub never carries
        /// it, so this never widens general Add/Sub inference.</summary>
        private static bool IsWideResult(InstList inputSlab, int instIdx) =>
            ((InstructionFlag)inputSlab.GetFlags(instIdx)).HasFlag(InstructionFlag.WideResult);

        /// <summary>
        /// Width recorded for the op result temp at
        /// <paramref name="instIdx"/> (the temp named by the following
        /// marker Assign, or by the direct Assign shape inference also
        /// records; 1 when there is none). The emit path must
        /// agree with inference on the RESULT's width, not only the
        /// operands': a result that cannot provably fit in one byte
        /// records width 2 with one-byte operands, and lowering it
        /// narrow would write only the low byte into the two-slot
        /// temp, leaving its high byte stale.
        /// </summary>
        private int ResultTempWidth(InstList inputSlab, int instIdx, StringPool stringPool)
        {
            int nextIdx = instIdx + 1;
            if (nextIdx >= inputSlab.Count
                || (MlirInstructionKind)inputSlab.GetKind(nextIdx) != MlirInstructionKind.Assign)
                return 1;

            ReadOnlySpan<uint> nextOps = inputSlab.GetOperands(nextIdx);
            if (nextOps.Length < 2)
                return 1;

            // Marker shape: temp is the target. Direct shape: temp
            // is the source. Inference records both; emission must
            // read both or a direct wide result lowers narrow.
            uint tempSlot = nextOps[1] == 0 ? nextOps[0] : nextOps[1];
            string tempName = stringPool.Resolve(tempSlot);
            if (tempName.StartsWith(TempPrefix, StringComparison.Ordinal)
                && _variableWidths.TryGetValue(tempName, out int width))
                return width;
            return 1;
        }

        /// <summary>
        /// Width of an Add/Sub result: the wider of its two operands. A
        /// literal contributes 2 only above 255; a name or temp
        /// contributes its inferred width (1 when nothing recorded one —
        /// widths are earned from evidence in the slab, never assumed).
        /// </summary>
        private int ArithmeticWidth(ReadOnlySpan<uint> operands, StringPool stringPool)
        {
            return Math.Max(OperandWidth(operands[0], stringPool), OperandWidth(operands[1], stringPool));
        }

        private int OperandWidth(uint slot, StringPool stringPool)
        {
            string text = stringPool.Resolve(slot);
            if (IsName(text))
            {
                if (text.StartsWith(TempPrefix, StringComparison.Ordinal))
                    return _variableWidths.TryGetValue(text, out int tempWidth) ? tempWidth : 1;
                return WidthOf(text);
            }
            if (TryParseNumeric(text, out uint numeric))
                return numeric > 255 ? 2 : 1;
            return 1;
        }

        /// <summary>
        /// Lowers a 16-bit Add/Sub/BitwiseAnd/BitwiseOr as two byte
        /// pairs. The low pair loads the left low byte, applies the op
        /// to the right low byte (setting the carry, for Add/Sub), and
        /// stores the low result; the high pair loads the left high
        /// byte, applies the op to the right high byte — with the
        /// CarryIn flag for Add/Sub (no CLC/SEC — the low pair's
        /// carry/borrow must survive), plain for the bitwise ops,
        /// whose bytes are independent — and stores the high result.
        /// A one-slot operand has
        /// no high byte: its high contribution is immediate 0, which is
        /// exact — the missing byte is zero. The result stores straight
        /// into its ultimate target when the MLIR shape allows it (see
        /// ResolveWideResult), so no temp copy is needed.
        /// </summary>
        private void EmitWideLoadThenOp(InstList inputSlab, int instIdx, InstListBuilder builder, StringPool stringPool, byte llirKind, ReadOnlySpan<uint> operands, HashSet<int> consumed)
        {
            string destName = ResolveWideResult(inputSlab, instIdx, stringPool, consumed);
            ushort destAddr = GetAddressForVariable(destName);

            EmitLoadOperand(builder, stringPool, operands[0], high: false);
            builder.Add(llirKind, InstructionFlag.None, 0, AddOperands(stringPool, operands[1], high: false));
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, destAddr);

            // A one-slot destination (a TIA register) takes only the
            // low pair: the high pair's store would land on the
            // neighbouring register.
            if (WidthOf(destName) != 2)
                return;

            EmitLoadOperand(builder, stringPool, operands[0], high: true);
            InstructionFlag highFlags = llirKind == (byte)LlirInstructionKind.Add
                || llirKind == (byte)LlirInstructionKind.Sub
                ? InstructionFlag.CarryIn
                : InstructionFlag.None;
            builder.Add(llirKind, highFlags, 0, AddOperands(stringPool, operands[1], high: true));
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, (ushort)(destAddr + 1));
        }

        /// <summary>
        /// Finds where a wide op result goes, consuming the MLIR
        /// Assigns that name it. The MLIR shape for `z := x + y` is
        /// Add(x, y); Assign(__tmp_0, 0); Assign(z, __tmp_0): the temp
        /// is only a name for the accumulator result, so when nothing
        /// else reads it, the result stores straight into z and both
        /// Assigns are consumed (they would otherwise store the high
        /// byte to the temp and copy it on — extra instructions that
        /// also leave the low byte stranded in the temp). When the temp
        /// IS read by a later arithmetic op, the result must live in
        /// the temp's own slots for that op to load, so only the
        /// Assign(tmp, 0) is consumed and the result goes to the temp.
        /// The direct shape Assign(z, __tmp_0) with no marker assign
        /// names the same result: it stores straight into z (or into
        /// the temp, when a later op reads the temp and the Assign
        /// must copy both bytes on). With no following Assign naming
        /// a temp (hand-built MLIR), the result goes to a fresh wide
        /// temp.
        /// </summary>
        private string ResolveWideResult(InstList inputSlab, int instIdx, StringPool stringPool, HashSet<int> consumed)
        {
            int nextIdx = instIdx + 1;
            if (nextIdx >= inputSlab.Count
                || (MlirInstructionKind)inputSlab.GetKind(nextIdx) != MlirInstructionKind.Assign)
                return NewWideTemp();

            ReadOnlySpan<uint> nextOps = inputSlab.GetOperands(nextIdx);
            if (nextOps.Length < 2)
                return NewWideTemp();

            if (nextOps[1] != 0)
            {
                string directTempName = stringPool.Resolve(nextOps[1]);
                if (!directTempName.StartsWith(TempPrefix, StringComparison.Ordinal))
                    return NewWideTemp();
                if (TempIsReadByLaterOperation(inputSlab, nextIdx, nextOps[1], skipForwardingAssign: false))
                    return directTempName;
                consumed.Add(nextIdx);
                return stringPool.Resolve(nextOps[0]);
            }

            string tempName = stringPool.Resolve(nextOps[0]);
            if (!tempName.StartsWith(TempPrefix, StringComparison.Ordinal))
                return NewWideTemp();

            consumed.Add(nextIdx);

            int targetIdx = instIdx + 2;
            if (targetIdx < inputSlab.Count
                && (MlirInstructionKind)inputSlab.GetKind(targetIdx) == MlirInstructionKind.Assign)
            {
                ReadOnlySpan<uint> targetOps = inputSlab.GetOperands(targetIdx);
                if (targetOps.Length >= 2 && targetOps[1] == nextOps[0]
                    && !TempIsReadByLaterOperation(inputSlab, instIdx, nextOps[0]))
                {
                    consumed.Add(targetIdx);
                    return stringPool.Resolve(targetOps[0]);
                }
            }

            return tempName;
        }

        private string NewWideTemp()
        {
            string name = $"__tmp_wide_{_wideTempCounter++}";
            _variableWidths[name] = 2;
            return name;
        }

        /// <summary>Loads one byte of a wide operand into A: a variable
        /// loads the requested byte from its slot (the high byte lives in
        /// the slot after the low byte); a one-slot variable has no high
        /// byte, so its high load is an immediate 0; a literal loads the
        /// matching byte as an immediate.</summary>
        private void EmitLoadOperand(InstListBuilder builder, StringPool stringPool, uint slot, bool high)
        {
            string text = stringPool.Resolve(slot);
            if (IsName(text))
            {
                ushort addr = GetAddressForVariable(text);
                if (high && WidthOf(text) == 1)
                {
                    builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0);
                }
                else
                {
                    builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, (ushort)(high ? addr + 1 : addr), 0);
                }
            }
            else if (TryParseNumeric(text, out uint numeric))
            {
                uint byteValue = high ? (numeric >> 8) & 0xFF : numeric & 0xFF;
                builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, byteValue);
            }
            else
            {
                builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0);
            }
        }

        // Loads one operand into A: a variable loads its VALUE from memory
        // ([addr, 0] -> zp form); a literal loads immediate. Shared by
        // binary-op lowering and call-argument materialization.
        private void EmitLoadOperand(InstListBuilder builder, StringPool stringPool, ReadOnlySpan<uint> operands)
        {
            string operandText = stringPool.Resolve(operands[0]);
            if (IsName(operandText))
            {
                ushort operandAddr = GetAddressForVariable(operandText);
                builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, operandAddr, 0);
            }
            else
            {
                uint operandVal = ResolveSlot(operands[0], stringPool);
                builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, operandVal);
            }
        }

        /// <summary>One byte of a wide Add/Sub's right operand, in LLIR
        /// operand form: a variable contributes the address of the slot
        /// holding that byte; a one-slot variable's high contribution is
        /// immediate 0; a literal contributes the matching byte as an
        /// immediate.</summary>
        private uint[] AddOperands(StringPool stringPool, uint slot, bool high)
        {
            string text = stringPool.Resolve(slot);
            if (IsName(text))
            {
                ushort addr = GetAddressForVariable(text);
                if (high && WidthOf(text) == 1)
                    return new uint[] { 0 };
                return new uint[] { (ushort)(high ? addr + 1 : addr), 0 };
            }
            if (TryParseNumeric(text, out uint numeric))
                return new uint[] { high ? (numeric >> 8) & 0xFF : numeric & 0xFF };
            return new uint[] { 0 };
        }

        /// <summary>Lowers a BitwiseNot: Load the operand into A, then
        /// complement it with EOR #$FF. The LLIR op carries no operands
        /// of its own — the value to complement is the accumulator. A
        /// wide operand complements both bytes and stores both (see
        /// EmitWideBitwiseNot): complementing only the low byte would
        /// drop the high byte. A BitwiseNot with no MLIR operand is
        /// malformed: the fallback would emit a bare complement over a
        /// stale accumulator. Returns false when the op is not a
        /// BitwiseNot.</summary>
        private bool TryEmitBitwiseNot(InstList inputSlab, int instIdx, InstListBuilder builder, StringPool stringPool, byte llirKind, ReadOnlySpan<uint> operands, HashSet<int> consumed)
        {
            if (llirKind != (byte)LlirInstructionKind.BitwiseNot)
                return false;

            if (operands.Length < 1)
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"MidToLowLevelTransformer cannot lower MLIR BitwiseNot at slab index {instIdx}: " +
                    $"expected one operand (the value to complement), got {operands.Length}.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        [SlabIndexKey] = instIdx,
                        [MlirKindKey] = nameof(LlirInstructionKind.BitwiseNot),
                        ["OperandCount"] = operands.Length,
                    });

            if (ResultWidth(llirKind, operands, stringPool) == 2
                || ResultTempWidth(inputSlab, instIdx, stringPool) == 2)
            {
                EmitWideBitwiseNot(inputSlab, instIdx, builder, stringPool, operands, consumed);
                return true;
            }

            EmitLoadOperand(builder, stringPool, operands);
            builder.Add((byte)LlirInstructionKind.BitwiseNot, InstructionFlag.None, 0);
            return true;
        }

        /// <summary>Lowers a 16-bit BitwiseNot as two byte complements,
        /// low first, storing each into the destination's slots (see
        /// ResolveWideResult). A one-slot destination (a TIA register)
        /// takes only the low complement: the high store would land on
        /// the neighbouring register.</summary>
        private void EmitWideBitwiseNot(InstList inputSlab, int instIdx, InstListBuilder builder, StringPool stringPool, ReadOnlySpan<uint> operands, HashSet<int> consumed)
        {
            string destName = ResolveWideResult(inputSlab, instIdx, stringPool, consumed);
            ushort destAddr = GetAddressForVariable(destName);

            EmitLoadOperand(builder, stringPool, operands[0], high: false);
            builder.Add((byte)LlirInstructionKind.BitwiseNot, InstructionFlag.None, 0);
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, destAddr);

            if (WidthOf(destName) != 2)
                return;

            EmitLoadOperand(builder, stringPool, operands[0], high: true);
            builder.Add((byte)LlirInstructionKind.BitwiseNot, InstructionFlag.None, 0);
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, (ushort)(destAddr + 1));
        }

        /// <summary>Fallback for single-operand forms (and Load): resolve
        /// each operand to a machine operand and emit the op as-is.</summary>
        private void EmitResolvedOp(InstListBuilder builder, StringPool stringPool, byte llirKind, ReadOnlySpan<uint> operands)
        {
            var resolved = new uint[operands.Length];
            for (int i = 0; i < operands.Length; i++)
                resolved[i] = ResolveSlot(operands[i], stringPool);
            builder.Add(llirKind, InstructionFlag.None, 0, resolved);
        }

        // Binary op sequence shared by Add/Sub/Cmp: Load the left operand
        // into A, then apply the op with the right operand.
        private void EmitLoadThenOp(InstListBuilder builder, StringPool stringPool, byte llirKind, ReadOnlySpan<uint> operands)
        {
            EmitLoadOperand(builder, stringPool, operands);
            builder.Add(llirKind, InstructionFlag.None, 0, RightOperands(stringPool, operands));
        }

        // The right operand of a binary op as the leading operands of the op
        // instruction: a variable contributes its VALUE from memory
        // ([addr, 0] -> zp form) — never its address as an immediate; a
        // literal contributes its value. extraOperands are appended after
        // the right operand (Multiply's two scratch addresses).
        private uint[] RightOperands(StringPool stringPool, ReadOnlySpan<uint> operands, params uint[] extraOperands)
        {
            string rightText = stringPool.Resolve(operands[1]);
            uint[] right;
            if (IsName(rightText))
            {
                ushort rightAddr = GetAddressForVariable(rightText);
                right = new uint[] { rightAddr, 0 };
            }
            else
            {
                right = new uint[] { ResolveSlot(operands[1], stringPool) };
            }
            if (extraOperands.Length == 0)
                return right;
            uint[] combined = new uint[right.Length + extraOperands.Length];
            Array.Copy(right, combined, right.Length);
            Array.Copy(extraOperands, 0, combined, right.Length, extraOperands.Length);
            return combined;
        }

        /// <summary>
        /// Multiply sequence: Load the left operand into A, then Multiply with
        /// the right operand. The 6502 has no multiply, so the backend lowers
        /// Multiply to an inline shift-and-add routine that needs two scratch
        /// zero-page bytes — a copy of the multiplicand, shifted left each
        /// iteration, and a copy of the multiplier, shifted right. Scratch is
        /// allocated through a separate internal-name map (never the user
        /// variable map), so a user variable named "__mul_m" gets its own
        /// address and is never overwritten by the routine; the scratch is
        /// shared across multiplies in one program. LLIR Multiply operands:
        /// variable right is (rightAddr, 0, scratchM, scratchN); literal right
        /// is (rightVal, scratchM, scratchN). The code generator tells them
        /// apart by operand count (4 vs 3).
        /// </summary>
        private void EmitMultiplyOp(InstListBuilder builder, StringPool stringPool, ReadOnlySpan<uint> operands)
        {
            EmitLoadOperand(builder, stringPool, operands);

            ushort scratchM = GetAddressForScratch("__mul_m");
            ushort scratchN = GetAddressForScratch("__mul_n");

            builder.Add((byte)LlirInstructionKind.Multiply, InstructionFlag.None, 0,
                RightOperands(stringPool, operands, scratchM, scratchN));
        }

        /// <summary>
        /// Wide Multiply sequence: one LLIR Multiply carrying the
        /// WideResult flag. Its operands are the four source bytes as
        /// (value, isAddress) pairs — left low, left high, right low,
        /// right high, where a one-slot operand's high byte is
        /// immediate 0, which is exact — then the destination low and
        /// high addresses (256, no zero-page address, when the
        /// destination is a one-slot TIA register and only the low
        /// byte of the product is stored), then the six scratch
        /// bytes the 16-bit shift-and-add routine uses (multiplicand
        /// low/high, multiplier low/high, result low/high; the
        /// narrow routine's scratch names plus their high bytes and
        /// the result pair, in the internal-name map). The routine
        /// copies both operands to scratch first, so a destination
        /// aliasing an operand (`x := x * 2`) still reads the
        /// original value, and accumulates the product in the result
        /// scratch — a TIA destination is write-only and cannot be
        /// read back — storing it to the destination (see
        /// ResolveWideResult) once, after the loop.
        /// </summary>
        private void EmitWideMultiply(InstList inputSlab, int instIdx, InstListBuilder builder, StringPool stringPool, ReadOnlySpan<uint> operands, HashSet<int> consumed)
        {
            string destName = ResolveWideResult(inputSlab, instIdx, stringPool, consumed);
            ushort destAddr = GetAddressForVariable(destName);
            uint destHigh = WidthOf(destName) == 2 ? (uint)(destAddr + 1) : 256u;

            ushort scratchM = GetAddressForScratch("__mul_m");
            ushort scratchMHigh = GetAddressForScratch("__mul_m_hi");
            ushort scratchN = GetAddressForScratch("__mul_n");
            ushort scratchNHigh = GetAddressForScratch("__mul_n_hi");
            ushort resultLow = GetAddressForScratch("__mul_result");
            ushort resultHigh = GetAddressForScratch("__mul_result_hi");

            (uint leftLow, uint leftLowIsAddress) = SourceByte(stringPool, operands[0], high: false);
            (uint leftHigh, uint leftHighIsAddress) = SourceByte(stringPool, operands[0], high: true);
            (uint rightLow, uint rightLowIsAddress) = SourceByte(stringPool, operands[1], high: false);
            (uint rightHigh, uint rightHighIsAddress) = SourceByte(stringPool, operands[1], high: true);

            builder.Add((byte)LlirInstructionKind.Multiply, InstructionFlag.WideResult, 0,
                new uint[]
                {
                    leftLow, leftLowIsAddress, leftHigh, leftHighIsAddress,
                    rightLow, rightLowIsAddress, rightHigh, rightHighIsAddress,
                    destAddr, destHigh,
                    scratchM, scratchMHigh, scratchN, scratchNHigh, resultLow, resultHigh,
                });
        }

        /// <summary>One byte of a wide Multiply source operand, as a
        /// (value, isAddress) pair: a variable contributes the address
        /// of the slot holding that byte; a one-slot variable's high
        /// contribution is immediate 0; a literal contributes the
        /// matching byte as an immediate.</summary>
        private (uint Value, uint IsAddress) SourceByte(StringPool stringPool, uint slot, bool high)
        {
            string text = stringPool.Resolve(slot);
            if (IsName(text))
            {
                ushort addr = GetAddressForVariable(text);
                if (high && WidthOf(text) == 1)
                    return (0, 0);
                return ((uint)(high ? addr + 1 : addr), 1);
            }
            if (TryParseNumeric(text, out uint numeric))
                return (high ? (numeric >> 8) & 0xFF : numeric & 0xFF, 0);
            return (0, 0);
        }

        /// <summary>
        /// Resolves a slot to a machine operand: if it is a valid pool string that
        /// names a variable/register, returns the zero-page address; a numeric string
        /// (or any other non-name) is a literal immediate.
        /// </summary>
        private ushort ResolveSlot(uint slot, StringPool stringPool)
        {
            string name = stringPool.Resolve(slot);
            if (name.Length > 0 &&
                !name.StartsWith(InvalidPoolOffsetPrefix, StringComparison.Ordinal) &&
                !IsNumeric(name))
            {
                return GetAddressForVariable(name);
            }

            // Literal: the slot is either the numeric-ish text (parse it) or the value itself.
            if (name.Length > 0 && TryParseNumeric(name, out uint numeric))
                return (ushort)(numeric & 0xFF);

            return (ushort)(slot & 0xFF);
        }

        private static bool TryParseNumeric(string text, out uint value)
        {
            value = 0;
            if (text.Length > 1 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
            {
                if (ushort.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out ushort hex))
                {
                    value = hex;
                    return true;
                }
                return false;
            }
            return uint.TryParse(text, out value);
        }
        private static bool IsNumeric(string text)
        {
            if (text.Length > 1 && text[0] == '0' && (text[1] == 'x' || text[1] == 'X'))
                return ushort.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out _);
            return uint.TryParse(text, out _) ||
                   int.TryParse(text, out _) ||
                   (text.Length > 0 && text[0] == '-' && int.TryParse(text, out _));
        }

        private static bool IsName(string text)
        {
            return text.Length > 0 &&
                   !text.StartsWith(InvalidPoolOffsetPrefix, StringComparison.Ordinal) &&
                   !IsNumeric(text);
        }

        private void ProcessAssign(InstList inputSlab, int instIdx, InstListBuilder builder, StringPool stringPool)
        {
            ReadOnlySpan<uint> operands = inputSlab.GetOperands(instIdx);
            if (operands.Length < 2) return;

            uint targetSlot = operands[0];
            uint valueSlot = operands[1];

            string targetName = stringPool.Resolve(targetSlot);
            if (string.IsNullOrEmpty(targetName)) return;

            // "__tmp_*" names are virtual registers backed by the accumulator:
            // Assign(tmp, ...) is a declaration/no-op (value was computed in A).
            // Except when a later operation reads the temp as an operand (a
            // nested expression like (a * b) * c): that operation loads the
            // temp from memory, so the value must be stored here first, or
            // the load reads an unwritten zero-page address.
            if (targetName.StartsWith(TempPrefix, StringComparison.Ordinal))
            {
                if (TempIsReadByLaterOperation(inputSlab, instIdx, targetSlot))
                    builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, GetAddressForVariable(targetName));
                return;
            }

            ushort targetAddr = GetAddressForVariable(targetName);

            string valueStr = stringPool.Resolve(valueSlot);
            if (valueStr.StartsWith(TempPrefix, StringComparison.Ordinal))
                StoreAccumulatorValue(builder, valueStr, targetName, targetAddr);
            else if (IsName(valueStr))
                CopyVariable(builder, valueStr, targetName, targetAddr);
            else if (TryParseNumeric(valueStr, out uint numeric))
                AssignConstant(builder, targetName, targetAddr, numeric);
            else if (valueSlot == 0)
                // Raw slot 0 is the clearing zero the declaration
                // lowering emits. It resolves to the empty string, so
                // it arrives here as neither a name nor a parseable
                // constant, but its value is the constant 0, and
                // AssignConstant clears both bytes of a two-slot
                // target where the raw fallback below would write
                // only the low byte and leave a stale high byte.
                AssignConstant(builder, targetName, targetAddr, 0);
            else
                builder.Add((byte)LlirInstructionKind.Assign, InstructionFlag.None, 0, targetAddr, valueSlot & 0xFF);
        }

        /// <summary>
        /// Stores a value computed into the accumulator by the preceding
        /// narrow op: STA zp. A two-slot temp's bytes are already in memory
        /// — a wide Add/Sub stored both — so copy both bytes from the
        /// temp's slots instead. Either way the stores follow the
        /// TARGET's width: a narrow result stored into a two-slot target
        /// also writes 0 to the high byte, which the narrow computation
        /// never touched and which would otherwise keep a stale value;
        /// a wide temp stored into a one-slot target (a TIA register)
        /// writes only the low byte, because target + 1 is a different
        /// register.
        /// </summary>
        private void StoreAccumulatorValue(InstListBuilder builder, string tempName, string targetName, ushort targetAddr)
        {
            if (WidthOf(tempName) != 2)
            {
                builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, targetAddr);
                if (WidthOf(targetName) == 2)
                {
                    builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0);
                    builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, (ushort)(targetAddr + 1));
                }
                return;
            }

            ushort tempAddr = GetAddressForVariable(tempName);
            builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, tempAddr, 0);
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, targetAddr);
            if (WidthOf(targetName) != 2)
                return;
            builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, (ushort)(tempAddr + 1), 0);
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, (ushort)(targetAddr + 1));
        }

        /// <summary>
        /// Copies a variable into the target: LDA zp; STA zp, low byte
        /// then high byte when the TARGET is two slots. A one-slot
        /// source copied into a two-slot target leaves a stale high
        /// byte, so the high copy loads immediate 0 instead of the
        /// source's (nonexistent) high byte. A one-slot target (a TIA
        /// register) never takes a high store at all: target + 1 is a
        /// different register, whatever the source's width.
        /// </summary>
        private void CopyVariable(InstListBuilder builder, string valueName, string targetName, ushort targetAddr)
        {
            ushort valueAddr = GetAddressForVariable(valueName);
            builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, valueAddr, 0);
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, targetAddr);
            if (WidthOf(targetName) != 2)
                return;

            if (WidthOf(valueName) == 2)
                builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, (ushort)(valueAddr + 1), 0);
            else
                builder.Add((byte)LlirInstructionKind.Load, InstructionFlag.None, 0, 0);
            builder.Add((byte)LlirInstructionKind.Store, InstructionFlag.None, 0, (ushort)(targetAddr + 1));
        }

        /// <summary>
        /// Assigns a compile-time constant: LDA #imm; STA zp (folded).
        /// A two-slot target takes both bytes even when the value fits
        /// in one — the high byte must be written, not left holding
        /// whatever the slot held before (zero at reset, stale after a
        /// previous wide assignment to the same variable).
        /// </summary>
        private void AssignConstant(InstListBuilder builder, string targetName, ushort targetAddr, uint numeric)
        {
            builder.Add((byte)LlirInstructionKind.Assign, InstructionFlag.None, 0, targetAddr, numeric & 0xFF);
            if (WidthOf(targetName) == 2)
                builder.Add((byte)LlirInstructionKind.Assign, InstructionFlag.None, 0, (ushort)(targetAddr + 1), (numeric >> 8) & 0xFF);
        }

        /// <summary>
        /// Whether a later MLIR instruction reads <paramref name="tempSlot"/>
        /// as an operand of an arithmetic/compare op (Add/Sub/Multiply/Cmp),
        /// a bitwise op (BitwiseAnd/BitwiseOr/BitwiseNot), a Call argument,
        /// or an Assign source. Such a read loads the temp from its
        /// zero-page address, so the temp must be stored to memory when it
        /// is assigned. The first Assign reading the temp is the forwarding
        /// assignment into its real target, which reads the accumulator
        /// directly and needs no store; it is skipped unless the caller
        /// already stands on it (<paramref name="skipForwardingAssign"/>
        /// false), in which case every later Assign read counts.
        /// </summary>
        private static bool TempIsReadByLaterOperation(InstList inputSlab, int instIdx, uint tempSlot, bool skipForwardingAssign = true)
        {
            bool forwardingSkipped = !skipForwardingAssign;
            for (int j = instIdx + 1; j < inputSlab.Count; j++)
            {
                if (AssignReadsTemp(inputSlab, j, tempSlot))
                {
                    if (forwardingSkipped)
                        return true;
                    forwardingSkipped = true;
                    continue;
                }
                if (OperationReadsTemp(inputSlab, j, tempSlot))
                    return true;
            }
            return false;
        }

        private static bool AssignReadsTemp(InstList inputSlab, int instIdx, uint tempSlot)
        {
            if (inputSlab.GetKind(instIdx) != (byte)MlirInstructionKind.Assign)
                return false;
            ReadOnlySpan<uint> assignOps = inputSlab.GetOperands(instIdx);
            return assignOps.Length >= 2 && assignOps[1] == tempSlot;
        }

        private static bool OperationReadsTemp(InstList inputSlab, int instIdx, uint tempSlot)
        {
            if (!ReadsOperandsFromMemory(inputSlab.GetKind(instIdx)))
                return false;
            ReadOnlySpan<uint> operands = inputSlab.GetOperands(instIdx);
            for (int k = 0; k < operands.Length; k++)
            {
                if (operands[k] == tempSlot)
                    return true;
            }
            return false;
        }

        private static bool ReadsOperandsFromMemory(byte kind) =>
            kind == (byte)MlirInstructionKind.Add
            || kind == (byte)MlirInstructionKind.Subtract
            || kind == (byte)MlirInstructionKind.Multiply
            || kind == (byte)MlirInstructionKind.BitwiseAnd
            || kind == (byte)MlirInstructionKind.BitwiseOr
            || kind == (byte)MlirInstructionKind.BitwiseNot
            || kind == (byte)MlirInstructionKind.Compare
            || kind == (byte)MlirInstructionKind.IndexedRead
            || kind == (byte)MlirInstructionKind.IndexedWrite
            || kind == (byte)MlirInstructionKind.CheckedConvert
            || kind == (byte)MlirInstructionKind.Call;

        private void ProcessBranch(InstList inputSlab, int instIdx, InstListBuilder builder)
        {
            ReadOnlySpan<uint> operands = inputSlab.GetOperands(instIdx);
            if (operands.Length < 1)
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"MidToLowLevelTransformer found a Branch with no target operand at MLIR index {instIdx}.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        [SlabIndexKey] = instIdx,
                    });

            uint targetLabel = ResolveBranchTarget(instIdx, operands[0], _labelByBlock);
            (bool isConditional, bool invert, bool carrySet) = BranchPolarity(inputSlab, instIdx);

            if (isConditional)
            {
                // Emit Transition BEFORE the Branch so the codegen sees
                // lastWasTransition=true and selects BEQ (not BNE).
                if (invert)
                    builder.Add((byte)LlirInstructionKind.Transition, InstructionFlag.None, 0);
                // Emit Bcs BEFORE the Branch so the codegen sees the
                // pending carry-set marker and selects BCS (not BNE).
                if (carrySet)
                    builder.Add((byte)LlirInstructionKind.Bcs, InstructionFlag.None, 0);
                builder.Add((byte)LlirInstructionKind.Branch, InstructionFlag.None, 0, targetLabel);
            }
            else
            {
                builder.Add((byte)LlirInstructionKind.Jump, InstructionFlag.None, 0, targetLabel);
            }
        }

        /// <summary>
        /// The polarity of the branch at <paramref name="instIdx"/>: whether
        /// it can fall through, and which marker precedes it. Conditionality
        /// is the Conditional flag the transformer sets at emit time; the
        /// marker only selects the 6502 conditional: BranchOnEqual
        /// inverts the branch (BEQ), BranchOnGreaterOrEqual branches
        /// on carry set (BCS).
        /// </summary>
        private static (bool IsConditional, bool Invert, bool CarrySet) BranchPolarity(InstList inputSlab, int instIdx)
        {
            bool invert = instIdx > 0 && inputSlab.GetKind(instIdx - 1) == (byte)MlirInstructionKind.BranchOnEqual;
            bool carrySet = instIdx > 0 && inputSlab.GetKind(instIdx - 1) == (byte)MlirInstructionKind.BranchOnGreaterOrEqual;
            bool isConditional = ((InstructionFlag)inputSlab.GetFlags(instIdx)).HasFlag(InstructionFlag.Conditional);
            return (isConditional, invert, carrySet);
        }

        /// <summary>
        /// Resolves a branch target Block ID to the pool offset of the Label
        /// that opens the target block. A target with no label is malformed
        /// MLIR: failing here is loud, where passing the Block ID through
        /// would let the code generator resolve it as a pool offset and
        /// jump to the wrong address silently.
        /// </summary>
        private static uint ResolveBranchTarget(int instIdx, uint blockId,
            Dictionary<int, uint> labelByBlock)
        {
            if (labelByBlock.TryGetValue((int)blockId, out uint labelOffset))
                return labelOffset;
            throw new GameVmException(
                ErrorCode.UnhandledInstruction,
                $"MidToLowLevelTransformer found a Branch at MLIR index {instIdx} targeting block " +
                $"{blockId}, which has no Label instruction in this stream.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    [SlabIndexKey] = instIdx,
                    ["BlockId"] = blockId,
                });
        }

        private static void ProcessCall(InstList inputSlab, int instIdx, InstListBuilder builder)
        {
            ReadOnlySpan<uint> operands = inputSlab.GetOperands(instIdx);
            if (operands.Length != 1)
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"MidToLowLevelTransformer found a Call with {operands.Length} operands at MLIR index {instIdx}; " +
                    "a Call carries only the callee, argument values belong in the callee's parameter slots.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        [SlabIndexKey] = instIdx,
                    });

            // Argument values are already in the callee's parameter slots:
            // HlirTreeToMlirTransformer.ProcessCallStatement assigns them
            // before the Call, which carries only the callee. The LLIR
            // Call is a bare JSR to the function's label pool-offset; the
            // codegen resolves it to a ROM address via labelOffsets,
            // exactly like Jump.
            builder.Add((byte)LlirInstructionKind.Call, InstructionFlag.None, 0, operands[0]);
        }

        /// <summary>
        /// Width in zero-page slots (1 or 2) of a variable: its inferred
        /// width, or 1 when nothing recorded it. TIA registers are fixed
        /// single-byte hardware addresses, never variables, so they are
        /// always width 1 even if a wide literal is assigned to one.
        /// </summary>
        private int WidthOf(string name)
        {
            if (HardwareRegisterName(name) != null)
                return 1;
            return _variableWidths.TryGetValue(name, out int width) ? width : 1;
        }

        /// <summary>
        /// Infers each variable's width for the slab (see the
        /// _variableWidths field). Width is the maximum over all the
        /// evidence in the slab, so a declaration Assign(x, 0) does not
        /// pin x to one slot when a later x := 300 needs two. A name
        /// with no evidence keeps one slot: widths are earned from what
        /// the slab shows, never assumed, so bare variable arithmetic
        /// keeps the established single-slot lowering. Evidence:
        ///  - Assign(target, literal): 2 when the literal exceeds 255.
        ///  - Assign(target, name): the source's width (1 when the
        ///    source has no recorded width).
        ///  - Assign(target, __tmp_N): the temp's width (1 when the
        ///    temp has no recorded width).
        ///  - Add/Sub: the wider operand's width (an operand with no
        ///    recorded width counts as 1), raised to 2 unless the
        ///    result provably fits in one byte from operand bounds —
        ///    a literal's bound is its exact value and a one-slot name
        ///    ranges over 0..255, so an Add fits only when the operand
        ///    maxima sum to at most 255 and a Sub only when its whole
        ///    difference range lies inside 0..255. The result temp
        ///    (named by the following Assign(tmp, 0)) takes the result
        ///    width. A Sub carrying WideResult is a unary minus and
        ///    takes width 2 regardless of operand width.
        ///  - Multiply: width 2 unless the product provably fits in
        ///    one byte from operand bounds — a wide operand's high
        ///    byte contributes to the product, and two narrow operands
        ///    can still multiply past 255 (200 * 2), so a one-slot
        ///    result would silently drop the product's high byte.
        ///  - BitwiseAnd: width 2 only when both operands can exceed
        ///    255 (the result is bounded by either operand, so a mask
        ///    to one byte keeps the narrow lowering exact).
        ///    BitwiseOr: width 2 when either operand can exceed 255.
        ///    BitwiseNot: the operand's width — a wide operand
        ///    complements both bytes, a narrow one keeps the 8-bit
        ///    complement. See ResultWidth, which the emit paths share
        ///    so inference and lowering cannot disagree.
        /// Cmp, Load, Call, Return, Branch and friends carry no width
        /// evidence: a Cmp records nothing — the wide compare path reads
        /// a one-slot operand's high byte as immediate 0, so a variable
        /// compared against a wide literal needs no widening of its own
        /// allocation. A variable that only ever appears in comparisons
        /// keeps one slot, and the comparison still decides on both bytes.
        /// Assigns to a __tmp_ target are the op-result marker, not a
        /// value assignment, and record nothing.
        /// The scan repeats until a full pass changes nothing:
        /// evidence flows along copies and result temps, and a copy
        /// can precede the assignment that widens its source, so one
        /// pass would record the copy's target at the width the source
        /// had when the copy was visited — short of the maximum the
        /// evidence supports. Widths only ever grow and cap at 2, so
        /// the fixed point arrives within a few passes.
        /// </summary>
        private void InferWidths(InstList inputSlab, StringPool stringPool)
        {
            _variableWidths.Clear();
            bool changed = true;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < inputSlab.Count; i++)
                    changed |= InferInstructionWidth(inputSlab, i, stringPool);
            }
        }

        // The width evidence one instruction carries, by kind; kinds
        // not named here carry none (see InferWidths).
        private bool InferInstructionWidth(InstList inputSlab, int instIdx, StringPool stringPool)
        {
            byte kind = inputSlab.GetKind(instIdx);
            ReadOnlySpan<uint> operands = inputSlab.GetOperands(instIdx);

            switch (kind)
            {
                case (byte)MlirInstructionKind.Assign:
                    return InferAssignWidth(operands, stringPool);
                case (byte)MlirInstructionKind.Add:
                case (byte)MlirInstructionKind.Subtract:
                    return InferArithmeticWidth(inputSlab, instIdx, operands, stringPool);
                case (byte)MlirInstructionKind.IndexedRead:
                    return InferIndexedReadWidth(operands, stringPool);
                case (byte)MlirInstructionKind.CheckedConvert:
                    return InferCheckedConvertWidth(operands, stringPool);
                case (byte)MlirInstructionKind.Multiply:
                case (byte)MlirInstructionKind.BitwiseAnd:
                case (byte)MlirInstructionKind.BitwiseOr:
                case (byte)MlirInstructionKind.BitwiseNot:
                    return InferResultTempWidth(inputSlab, instIdx,
                        ResultWidth(MapToLlirKind(kind, instIdx), operands, stringPool), stringPool);
                default:
                    return false;
            }
        }

        // An indexed read's destination takes the element width the
        // instruction carries (operand 3, one or two slots).
        private bool InferIndexedReadWidth(ReadOnlySpan<uint> operands, StringPool stringPool)
        {
            if (operands.Length < 4 || (operands[3] != 1 && operands[3] != 2))
                return false;
            string destName = stringPool.Resolve(operands[0]);
            return destName.Length > 0 && RecordWidth(destName, (int)operands[3]);
        }

        // A checked conversion reads the value's whole width: its
        // source takes two slots so the producing operation
        // materializes the high byte the check decides on —
        // checking a one-slot source would read a high byte that
        // was never stored and pass a value that should fail. The
        // result is the converted byte, one slot unless it is the
        // source slot itself, whose width the source rule sets.
        private bool InferCheckedConvertWidth(ReadOnlySpan<uint> operands, StringPool stringPool)
        {
            if (operands.Length < 2)
                return false;
            bool changed = false;
            string valueName = stringPool.Resolve(operands[1]);
            if (IsName(valueName))
                changed |= RecordWidth(valueName, 2);
            string destName = stringPool.Resolve(operands[0]);
            if (IsName(destName) && destName != valueName)
                changed |= RecordWidth(destName, 1);
            return changed;
        }

        private bool InferAssignWidth(ReadOnlySpan<uint> operands, StringPool stringPool)
        {
            if (operands.Length < 2)
                return false;

            string targetName = stringPool.Resolve(operands[0]);
            if (string.IsNullOrEmpty(targetName) || targetName.StartsWith(TempPrefix, StringComparison.Ordinal))
                return false;

            string valueStr = stringPool.Resolve(operands[1]);
            if (valueStr.StartsWith(TempPrefix, StringComparison.Ordinal))
            {
                // The target takes the temp's width, but a two-slot
                // target never widens the temp: widening the temp's
                // allocation does not materialize a high byte — a
                // narrow result (a materialized comparison) lives in
                // the accumulator, and StoreAccumulatorValue
                // zero-extends it into the target's high byte.
                // Recording the temp as two slots made that store
                // load a never-stored memory slot instead.
                return RecordWidth(targetName, _variableWidths.TryGetValue(valueStr, out int tempWidth) ? tempWidth : 1);
            }
            else if (valueStr.Length > 0
                && !valueStr.StartsWith(InvalidPoolOffsetPrefix, StringComparison.Ordinal)
                && !IsNumeric(valueStr))
            {
                // Copy source: the target takes the source's width (1
                // when nothing recorded one for the source). The
                // source is not widened to a two-slot target for the
                // same reason as the temp path: CopyVariable
                // zero-extends a one-slot source, where a widened
                // allocation would copy a high byte never stored.
                int sourceWidth = _variableWidths.TryGetValue(valueStr, out int recorded) ? recorded : 1;
                return RecordWidth(targetName, sourceWidth);
            }
            else if (TryParseNumeric(valueStr, out uint numeric))
            {
                return RecordWidth(targetName, numeric > 255 ? 2 : 1);
            }
            return false;
        }

        private bool InferArithmeticWidth(InstList inputSlab, int instIdx, ReadOnlySpan<uint> operands, StringPool stringPool)
        {
            if (operands.Length < 2)
                return false;

            int leftWidth = InferOperandWidth(operands[0], stringPool);
            int rightWidth = InferOperandWidth(operands[1], stringPool);
            int resultWidth = Math.Max(leftWidth, rightWidth);
            // A unary minus carries WideResult: its result is 16-bit
            // regardless of operand width, so the result temp — and
            // anything copied from it — takes two slots.
            if (IsWideResult(inputSlab, instIdx))
                resultWidth = 2;
            // A result that cannot provably fit in one byte takes two
            // slots even when both operands fit in one: the wide
            // lowering preserves the carry (Add) or borrow (Sub) out
            // of the low byte, where the narrow lowering drops it.
            else if (!AddSubResultProvablyFitsInByte(inputSlab.GetKind(instIdx), operands, stringPool))
                resultWidth = 2;
            return InferResultTempWidth(inputSlab, instIdx, resultWidth, stringPool);
        }

        /// <summary>
        /// Width of an arithmetic operand for inference: a literal by
        /// value; a name or temp by its recorded width (1 when
        /// unrecorded).
        /// </summary>
        private int InferOperandWidth(uint slot, StringPool stringPool)
        {
            string text = stringPool.Resolve(slot);
            if (IsName(text))
            {
                if (text.StartsWith(TempPrefix, StringComparison.Ordinal))
                    return _variableWidths.TryGetValue(text, out int tempWidth) ? tempWidth : 1;
                return _variableWidths.TryGetValue(text, out int varWidth) ? varWidth : 1;
            }
            if (TryParseNumeric(text, out uint numeric))
                return numeric > 255 ? 2 : 1;
            return 1;
        }

        /// <summary>
        /// Whether an Add/Sub result provably fits in one byte, judged
        /// from operand bounds (see OperandRange). An Add fits iff the
        /// two maxima sum to at most 255; a Sub fits iff its whole
        /// difference range lies inside 0..255. Anything else can carry
        /// (Add) or borrow (Sub) out of the low byte, and a one-slot
        /// result would silently drop it.
        /// </summary>
        private bool AddSubResultProvablyFitsInByte(byte kind, ReadOnlySpan<uint> operands, StringPool stringPool)
        {
            (long leftMin, long leftMax) = OperandRange(operands[0], stringPool);
            (long rightMin, long rightMax) = OperandRange(operands[1], stringPool);
            if (kind == (byte)MlirInstructionKind.Add)
                return leftMax + rightMax <= 255;
            return leftMin - rightMax >= 0 && leftMax - rightMin <= 255;
        }

        /// <summary>
        /// The range of values an arithmetic operand can hold: a
        /// literal's range is its exact value; a name or temp ranges
        /// over everything its slots can hold (0..255 for one slot,
        /// 0..65535 for two). The one-slot range is the same magnitude
        /// reading the wide compare path gives a one-slot operand,
        /// whose missing high byte is immediate 0.
        /// </summary>
        private (long Min, long Max) OperandRange(uint slot, StringPool stringPool)
        {
            string text = stringPool.Resolve(slot);
            if (!IsName(text) && TryParseNumeric(text, out uint numeric))
                return (numeric, numeric);
            return InferOperandWidth(slot, stringPool) == 2 ? (0L, 65535L) : (0L, 255L);
        }

        /// <summary>
        /// Width of a Multiply/BitwiseAnd/BitwiseOr/BitwiseNot result:
        /// 2 unless the result provably fits in one byte from operand
        /// bounds (see OperandRange), mirroring the Add/Sub rule — a
        /// result that cannot provably fit takes two slots, because
        /// the narrow lowering would silently drop its high byte.
        /// BitwiseNot is always a 16-bit complement: integer values
        /// are 16-bit, so complementing a one-slot operand still
        /// produces a high byte (not 12 is $FFF3, not $00F3), and
        /// narrowing to slot width would make the result depend on
        /// whether a later assignment widens the operand. Shared by
        /// width inference and the emit paths so they cannot disagree.
        /// </summary>
        private int ResultWidth(byte llirKind, ReadOnlySpan<uint> operands, StringPool stringPool)
        {
            if (llirKind == (byte)LlirInstructionKind.BitwiseNot)
                return 2;
            if (operands.Length < 2)
                return 1;

            long leftMax = OperandRange(operands[0], stringPool).Max;
            long rightMax = OperandRange(operands[1], stringPool).Max;
            if (llirKind == (byte)LlirInstructionKind.Multiply)
                return leftMax == 0 || rightMax == 0 || leftMax <= 255 / rightMax ? 1 : 2;
            if (llirKind == (byte)LlirInstructionKind.BitwiseAnd)
                return leftMax <= 255 || rightMax <= 255 ? 1 : 2;
            return leftMax <= 255 && rightMax <= 255 ? 1 : 2;
        }

        /// <summary>
        /// Records the result temp of the op at <paramref name="instIdx"/>
        /// (named by the following Assign(tmp, 0), or by the direct
        /// Assign(target, tmp) shape, which also records the target)
        /// at <paramref name="width"/>. Returns whether a width
        /// changed.
        /// </summary>
        private bool InferResultTempWidth(InstList inputSlab, int instIdx, int width, StringPool stringPool)
        {
            int nextIdx = instIdx + 1;
            if (nextIdx >= inputSlab.Count
                || (MlirInstructionKind)inputSlab.GetKind(nextIdx) != MlirInstructionKind.Assign)
                return false;

            ReadOnlySpan<uint> nextOps = inputSlab.GetOperands(nextIdx);
            if (nextOps.Length < 2)
                return false;

            if (nextOps[1] != 0)
            {
                string directTempName = stringPool.Resolve(nextOps[1]);
                if (!directTempName.StartsWith(TempPrefix, StringComparison.Ordinal))
                    return false;
                bool changed = RecordWidth(directTempName, width);
                string targetName = stringPool.Resolve(nextOps[0]);
                if (!string.IsNullOrEmpty(targetName)
                    && !targetName.StartsWith(TempPrefix, StringComparison.Ordinal))
                    changed |= RecordWidth(targetName, width);
                return changed;
            }

            string tempName = stringPool.Resolve(nextOps[0]);
            if (tempName.StartsWith(TempPrefix, StringComparison.Ordinal))
                return RecordWidth(tempName, width);
            return false;
        }

        /// <summary>Raises a variable's recorded width to at least
        /// <paramref name="width"/>; widths only ever grow within a
        /// slab (see InferWidths). Returns whether the recorded width
        /// changed, which drives the inference fixed point.</summary>
        private bool RecordWidth(string name, int width)
        {
            if (_variableWidths.TryGetValue(name, out int existing))
            {
                if (width <= existing)
                    return false;
                _variableWidths[name] = width;
                return true;
            }

            _variableWidths[name] = width;
            return true;
        }

        /// <summary>
        /// The TIA register a variable name denotes, or null for an
        /// ordinary RAM variable. A bare register name denotes the
        /// register, and so does a callable-separated local slot
        /// whose declared name is a register (`__local$paint$colubk`):
        /// declaring COLUBK inside a procedure names the hardware
        /// exactly as declaring it at program level does, so
        /// separating locals by callable must not hide the register
        /// behind a RAM slot. A value parameter is different: it is a
        /// RAM variable initialized from the argument whatever it is
        /// named, so `__param$` slots never denote hardware — passing
        /// an argument must not write a write-only register or drop
        /// the value's high byte. A function result is likewise a
        /// private RAM slot (`__result$colubk` for a function named
        /// COLUBK), never the register its name matches. The backend
        /// owns the register names; the frontend's mangling stays
        /// target-agnostic.
        /// </summary>
        private string? HardwareRegisterName(string name)
        {
            if (_addressMap.ContainsKey(name))
                return name;
            const string LOCAL_PREFIX = "__local$";
            if (!name.StartsWith(LOCAL_PREFIX, StringComparison.OrdinalIgnoreCase))
                return null;
            int separator = name.LastIndexOf('$');
            if (separator < LOCAL_PREFIX.Length)
                return null;
            string declared = name.Substring(separator + 1);
            return _addressMap.ContainsKey(declared) ? declared : null;
        }

        private ushort GetAddressForVariable(string name)
        {
            if (_reservedStorage.ContainsKey(name))
            {
                throw new GameVmException(
                    ErrorCode.UnhandledInstruction,
                    $"MidToLowLevelTransformer found a scalar use of array '{name}': " +
                    "the whole array has no single-slot value, and touching its base " +
                    "slot would silently read or write only the first element. " +
                    "Indexed element access is the supported form.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        ["VariableName"] = name,
                    });
            }
            string? registerName = HardwareRegisterName(name);
            string? addrStr = null;
            bool isTia = registerName != null &&
                _addressMap.TryGetValue(registerName, out addrStr);
            if (isTia && addrStr != null)
            {
                if (addrStr.Length > 0 && addrStr[0] == '$')
                    addrStr = addrStr.Substring(1);
                if (ushort.TryParse(addrStr, System.Globalization.NumberStyles.HexNumber, null, out ushort parsedAddr))
                    return parsedAddr;
            }

            if (!_userAddresses.TryGetValue(name, out ushort addr))
            {
                // A two-slot variable takes two consecutive addresses,
                // low byte first, so the high byte is always low + 1.
                // The second allocation throws exactly like the first
                // when the extent runs into the reserved stack frames: a
                // variable that cannot hold both bytes fails loudly
                // instead of silently sharing its high byte with the
                // stack or a neighbour.
                addr = AllocateZeroPageAddress(name);
                if (WidthOf(name) == 2)
                    AllocateZeroPageAddress(name);
                _userAddresses[name] = addr;
            }
            return addr;
        }

        /// <summary>
        /// Allocates a zero-page address for a compiler-internal name
        /// (multiply scratch). Internal names live in their own map, never
        /// in the user-variable map, so a user variable with the same name
        /// gets a different address. The address cursor is shared with
        /// user variables.
        /// </summary>
        private ushort GetAddressForScratch(string name)
        {
            if (!_scratchAddresses.TryGetValue(name, out ushort addr))
            {
                addr = AllocateZeroPageAddress(name);
                _scratchAddresses[name] = addr;
            }
            return addr;
        }

        /// <summary>
        /// The deepest chain of simultaneously live calls in the slab:
        /// the longest path from the program entry through the call
        /// graph, at least one frame. A callable body is the interval
        /// from its Label to the label the branch over it targets
        /// (the lowering emits that branch immediately before the
        /// body); when no branch-over precedes it, the interval ends
        /// after the body's last CalleeReturn before the next callable
        /// Label, so entry code following the bodies is not mistaken
        /// for part of the last body. Nested declarations nest their
        /// intervals, so a Call belongs to the innermost interval
        /// containing it and to the entry when none does. Early returns
        /// inside a body do not end its interval. A cycle is recursion, which the
        /// frontend diagnoses; here it counts as deeper than RAM can
        /// hold, so allocation fails loudly rather than admitting
        /// storage the unbounded stack would overwrite.
        /// </summary>
        private static int ComputeMaxCallDepth(InstList inputSlab)
        {
            var callees = new HashSet<uint>();
            for (int i = 0; i < inputSlab.Count; i++)
            {
                if (inputSlab.GetKind(i) == (byte)MlirInstructionKind.Call
                    && inputSlab.GetArgCount(i) >= 1)
                    callees.Add(inputSlab.GetOperand(i, 0));
            }
            if (callees.Count == 0)
                return 1;

            var bodies = CallableBodies(inputSlab, callees);
            var edges = new Dictionary<uint, HashSet<uint>>();
            for (int i = 0; i < inputSlab.Count; i++)
            {
                if (inputSlab.GetKind(i) != (byte)MlirInstructionKind.Call
                    || inputSlab.GetArgCount(i) < 1)
                    continue;
                uint caller = PROGRAM_ENTRY;
                int innermostStart = -1;
                foreach ((int start, int end, uint callee) in bodies)
                {
                    if (i >= start && i < end && start > innermostStart)
                    {
                        innermostStart = start;
                        caller = callee;
                    }
                }
                if (!edges.TryGetValue(caller, out HashSet<uint>? targets))
                {
                    targets = new HashSet<uint>();
                    edges[caller] = targets;
                }
                targets.Add(inputSlab.GetOperand(i, 0));
            }

            int depth = LongestCallChain(edges, PROGRAM_ENTRY,
                new Dictionary<uint, int>(), new HashSet<uint>());
            return Math.Max(1, depth);
        }

        /// <summary>The body interval of every callable in the slab,
        /// as (start, end, callee label) triples; see
        /// ComputeMaxCallDepth for how the interval ends. A callable
        /// body is tracked whether or not any Call names it — the
        /// CallableEntry flag the lowering stamps on its entry label
        /// says so — because calls inside an uncalled body must
        /// attribute to that body, not to the enclosing body or the
        /// entry: they never execute, so they reserve no stack. A
        /// called label without the flag (a hand-built slab) is
        /// tracked on the Call's evidence alone.</summary>
        private static List<(int Start, int End, uint Callee)> CallableBodies(
            InstList inputSlab, HashSet<uint> callees)
        {
            var labelIndices = new List<int>();
            for (int i = 0; i < inputSlab.Count; i++)
            {
                if (inputSlab.GetKind(i) == (byte)MlirInstructionKind.Label
                    && inputSlab.GetArgCount(i) >= 1
                    && (callees.Contains(inputSlab.GetOperand(i, 0))
                        || ((InstructionFlag)inputSlab.GetFlags(i))
                            .HasFlag(InstructionFlag.CallableEntry)))
                    labelIndices.Add(i);
            }

            var bodies = new List<(int Start, int End, uint Callee)>();
            for (int b = 0; b < labelIndices.Count; b++)
            {
                int start = labelIndices[b];
                int limit = b + 1 < labelIndices.Count
                    ? labelIndices[b + 1]
                    : inputSlab.Count;
                bodies.Add((start, BodyEnd(inputSlab, start, limit),
                    inputSlab.GetOperand(start, 0)));
            }
            return bodies;
        }

        /// <summary>Where the callable body starting at
        /// <paramref name="start"/> ends: the label its branch-over
        /// targets when the lowering emitted one, otherwise just after
        /// its last CalleeReturn before <paramref name="limit"/> (the
        /// next callable Label or the slab end), so code following the
        /// body is not attributed to it. A body with neither keeps the
        /// limit as its end.</summary>
        private static int BodyEnd(InstList inputSlab, int start, int limit)
        {
            if (start > 0
                && inputSlab.GetKind(start - 1) == (byte)MlirInstructionKind.Branch
                && !((InstructionFlag)inputSlab.GetFlags(start - 1))
                    .HasFlag(InstructionFlag.Conditional)
                && inputSlab.GetArgCount(start - 1) >= 1)
            {
                int afterBlock = (int)inputSlab.GetOperand(start - 1, 0);
                for (int j = start + 1; j < inputSlab.Count; j++)
                {
                    if (inputSlab.GetKind(j) == (byte)MlirInstructionKind.Label
                        && inputSlab.GetBlockId(j) == afterBlock)
                        return j;
                }
            }
            int end = limit;
            for (int j = start + 1; j < limit; j++)
            {
                if (inputSlab.GetKind(j) == (byte)MlirInstructionKind.Return
                    && ((InstructionFlag)inputSlab.GetFlags(j))
                        .HasFlag(InstructionFlag.CalleeReturn))
                    end = j + 1;
            }
            return end;
        }

        /// <summary>Longest call chain starting at
        /// <paramref name="caller"/>; a cycle returns a depth no RAM
        /// layout can satisfy (see ComputeMaxCallDepth).</summary>
        private static int LongestCallChain(
            Dictionary<uint, HashSet<uint>> edges, uint caller,
            Dictionary<uint, int> memo, HashSet<uint> visiting)
        {
            if (memo.TryGetValue(caller, out int cached))
                return cached;
            if (!visiting.Add(caller))
                return 64;
            int longest = 0;
            if (edges.TryGetValue(caller, out HashSet<uint>? targets))
            {
                foreach (uint target in targets)
                {
                    int chain = 1 + LongestCallChain(edges, target, memo, visiting);
                    if (chain > longest)
                        longest = chain;
                }
            }
            visiting.Remove(caller);
            memo[caller] = longest;
            return longest;
        }

        /// <summary>
        /// Hands out the next zero-page address. The top of RAM is
        /// reserved for the 6502 stack: the reset prologue sets SP to
        /// $FF, so the outermost JSR pushes its return address at
        /// $01FF/$01FE — the same physical RAM as $FF/$FE, since zero
        /// page and stack share the 2600's 128 bytes — and each nested
        /// call pushes two bytes lower. The ceiling therefore sits
        /// below the deepest live frame (_maxCallDepth frames), not
        /// merely below the first: allocating into a deeper frame
        /// would let a variable (or the multiply scratch) be
        /// overwritten by that return address, or overwrite it and
        /// corrupt where RTS returns.
        /// </summary>
        private ushort AllocateZeroPageAddress(string name)
        {
            int ceiling = 0xFF - 2 * _maxCallDepth;
            if (_nextUserAddress > ceiling)
                throw new GameVmException(
                    ErrorCode.ZeroPageExhausted,
                    $"MidToLowLevelTransformer: zero-page exhausted while allocating '{name}'. " +
                    "The Atari 2600 has 128 bytes of RAM ($80-$FF) shared between variables and the " +
                    $"6502 stack; the deepest call chain keeps {_maxCallDepth} JSR frame(s) live, " +
                    $"reserving ${ceiling + 1:X2}-$FF for the stack, so $80-${ceiling:X2} are " +
                    "available for variables. Reduce the number of live variables or the call depth.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        ["VariableName"] = name,
                        ["AllocatedCount"] = _userAddresses.Count + _scratchAddresses.Count,
                        ["MaxCallDepth"] = _maxCallDepth,
                    });
            ushort addr = _nextUserAddress;
            _nextUserAddress++;
            return addr;
        }

        private void InitializeAddressMap()
        {
            // TIA write-register map, verified against the Stella Programmer's
            // Guide "TIA WRITE ADDRESS SUMMARY"
            // (https://alienbill.com/2600/101/docs/stella.html).
            // NOTE: TIA read registers (CXM0P..INPT5 at $00-$0D) share addresses
            // with this write map; the table below covers STA targets only.
            // Loads from TIA read registers are not yet supported.
            _addressMap.Clear();
            _addressMap["VSYNC"] = "$00";
            _addressMap["VBLANK"] = "$01";
            _addressMap["WSYNC"] = "$02";
            _addressMap["RSYNC"] = "$03";
            _addressMap["NUSIZ0"] = "$04";
            _addressMap["NUSIZ1"] = "$05";
            _addressMap["COLUP0"] = "$06";
            _addressMap["COLUP1"] = "$07";
            _addressMap["COLUPF"] = "$08";
            _addressMap["COLUBK"] = "$09";
            _addressMap["CTRLPF"] = "$0A";
            _addressMap["REFP0"] = "$0B";
            _addressMap["REFP1"] = "$0C";
            _addressMap["PF0"] = "$0D";
            _addressMap["PF1"] = "$0E";
            _addressMap["PF2"] = "$0F";
            _addressMap["RESP0"] = "$10";
            _addressMap["RESP1"] = "$11";
            _addressMap["RESM0"] = "$12";
            _addressMap["RESM1"] = "$13";
            _addressMap["RESBL"] = "$14";
            _addressMap["AUDC0"] = "$15";
            _addressMap["AUDC1"] = "$16";
            _addressMap["AUDF0"] = "$17";
            _addressMap["AUDF1"] = "$18";
            _addressMap["AUDV0"] = "$19";
            _addressMap["AUDV1"] = "$1A";
            _addressMap["GRP0"] = "$1B";
            _addressMap["GRP1"] = "$1C";
            _addressMap["ENAM0"] = "$1D";
            _addressMap["ENAM1"] = "$1E";
            _addressMap["ENABL"] = "$1F";
            _addressMap["HMP0"] = "$20";
            _addressMap["HMP1"] = "$21";
            _addressMap["HMM0"] = "$22";
            _addressMap["HMM1"] = "$23";
            _addressMap["HMBL"] = "$24";
            _addressMap["VDELP0"] = "$25";
            _addressMap["VDELP1"] = "$26";
            _addressMap["VDELBL"] = "$27";
            _addressMap["RESMP0"] = "$28";
            _addressMap["RESMP1"] = "$29";
            _addressMap["HMOVE"] = "$2A";
            _addressMap["HMCLR"] = "$2B";
            _addressMap["CXCLR"] = "$2C";
        }
    }
}