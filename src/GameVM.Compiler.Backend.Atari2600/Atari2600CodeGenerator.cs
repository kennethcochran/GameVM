using GameVM.Compiler.Core.IR.Soa;
using GameVM.Compiler.Core.IR;
using GameVM.Compiler.Core.IR.Interfaces;
using GameVM.Compiler.Core.IR.Buffers;
using GameVM.Compiler.Core.Enums;
using GameVM.Compiler.Core.Exceptions;
using System;
using System.Collections.Generic;

namespace GameVM.Compiler.Backend.Atari2600
{
    public class Atari2600CodeGenerator : ICodeGenerator, ICapabilityProvider
    {
        private const int RomSize = 4096; // 4K ROM
        private const string LlirKindKey = "LlirKind";
        private const int VectorBaseOffset = 0x0FFC; // Offset from RomStartAddress for vectors ($FFFC - $F000)

        // Reset prologue emitted at the start of every ROM (13 bytes):
        //   SEI                  ; disable interrupts (the 6507 has none wired, but be explicit)
        //   CLD                  ; clear decimal mode
        //   LDX #$FF / TXS       ; init stack pointer to $01FF
        //   LDX #$00 / TXA       ; A = 0
        // clear: STA $80,X / INX / BNE clear   ; zero all 256 zero-page bytes
        //                        ($80-$FF RIOT RAM, then $00-$2C TIA: VSYNC=0, VBLANK=0,
        //                        silence, black, motion cleared — all safe at reset)
        private static readonly byte[] ResetPrologue = new byte[]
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

        // DOD pipeline method - Generate from LLIR slab
        public byte[] GenerateFromSlab(InstList llirSlab, StringPool stringPool, CodeGenOptions options)
        {
            return GenerateFromInstList(llirSlab);
        }

        /// <summary>
        /// Names an LLIR kind byte for diagnostics: the enum name when the byte is
        /// a defined <see cref="LlirInstructionKind"/>, otherwise the raw hex value.
        /// </summary>
        private static string LlirKindName(byte kindByte)
        {
            return Enum.IsDefined(typeof(LlirInstructionKind), kindByte)
                ? ((LlirInstructionKind)kindByte).ToString()
                : $"0x{kindByte:X2}";
        }

        private static byte[] GenerateFromInstList(InstList llirSlab)
        {
            if (llirSlab.Count == 0)
                return Array.Empty<byte>();

            var rom = new byte[RomSize]; // 4K ROM
            Array.Clear(rom, 0, rom.Length);
            // Reset entry: the vectors point at $F000, so execution starts here.
            Array.Copy(ResetPrologue, rom, ResetPrologue.Length);
            int currentAddress = ResetPrologue.Length; // Offset within ROM (0 = $F000)
            var branchMarkers = new BranchMarkers(); // pending polarity/carry markers for the next branch
            // Positions of Return placeholders to patch to JMP <halt-loop> once
            // the self-loop address is known.
            var returnPatchPositions = new List<int>();

            // Collect exit labels (targets of conditional branches). Pass 1 will assign them the self-loop address.
            var exitLabels = CollectExitLabels(llirSlab);

            var (insnAddr, labelOffsets, expandedBranches) = ComputeInstructionAddresses(llirSlab, exitLabels);

            // The program must fit the usable ROM space: code plus the 3-byte
            // halt loop must end at or before the interrupt vectors. Anything
            // larger used to be silently truncated (the loop below breaks on
            // the first instruction that no longer fits) or overwrite the
            // vectors — fail loudly instead of returning a partial ROM.
            int lastInsn = llirSlab.Count - 1;
            int codeEnd = insnAddr[lastInsn] + EmitSize(
                llirSlab.GetKind(lastInsn),
                llirSlab.GetOperands(lastInsn),
                (InstructionFlag)llirSlab.GetFlags(lastInsn),
                expandedBranches.Contains(lastInsn));
            if (codeEnd + 3 > VectorBaseOffset)
                throw new GameVmException(
                    ErrorCode.RomSizeExceeded,
                    $"Atari2600CodeGenerator: program needs {codeEnd + 3} bytes (code plus " +
                    $"halt loop) but only {VectorBaseOffset} bytes fit before the interrupt " +
                    "vectors at $FFFC. Remove code or split the program.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        ["EmittedBytes"] = codeEnd + 3,
                        ["UsableRomBytes"] = VectorBaseOffset,
                    });

            for (int i = 0; i < llirSlab.Count; i++)
            {
                byte kindByte = llirSlab.GetKind(i);
                LlirInstructionKind kind = (LlirInstructionKind)kindByte;
                ReadOnlySpan<uint> operands = llirSlab.GetOperands(i);
                int bytesWritten = kind switch
                {
                    LlirInstructionKind.Load => EmitLoad(rom, ref currentAddress, operands),
                    LlirInstructionKind.Store => EmitStore(rom, ref currentAddress, operands),
                    LlirInstructionKind.Add => EmitAdd(rom, ref currentAddress, operands, (InstructionFlag)llirSlab.GetFlags(i)),
                    LlirInstructionKind.Sub => EmitSub(rom, ref currentAddress, operands, (InstructionFlag)llirSlab.GetFlags(i)),
                    LlirInstructionKind.Multiply => EmitMultiply(rom, ref currentAddress, operands, (InstructionFlag)llirSlab.GetFlags(i)),
                    LlirInstructionKind.BitwiseAnd => EmitBitwiseAnd(rom, ref currentAddress, operands),
                    LlirInstructionKind.BitwiseOr => EmitBitwiseOr(rom, ref currentAddress, operands),
                    LlirInstructionKind.BitwiseNot => EmitBitwiseNot(rom, ref currentAddress),
                    LlirInstructionKind.LoadIndexed => EmitLoadIndexed(rom, ref currentAddress, operands),
                    LlirInstructionKind.StoreIndexed => EmitStoreIndexed(rom, ref currentAddress, operands),
                    LlirInstructionKind.CheckedConvert => EmitCheckedConvert(rom, ref currentAddress, operands, returnPatchPositions),
                    LlirInstructionKind.Cmp => EmitCmp(rom, ref currentAddress, operands, branchMarkers),
                    LlirInstructionKind.Assign => EmitAssign(rom, ref currentAddress, operands),
                    LlirInstructionKind.Label => EmitLabel(),
                    LlirInstructionKind.Jump => EmitJump(rom, ref currentAddress, operands, labelOffsets),
                    LlirInstructionKind.Branch => EmitBranch(rom, ref currentAddress, operands, labelOffsets, insnAddr[i], expandedBranches.Contains(i), branchMarkers),
                    LlirInstructionKind.Transition => EmitTransition(branchMarkers),
                    LlirInstructionKind.Bcs => EmitBcs(branchMarkers),
                    LlirInstructionKind.Return => EmitReturn(rom, ref currentAddress, returnPatchPositions, (InstructionFlag)llirSlab.GetFlags(i)),
                    LlirInstructionKind.Call => EmitCall(rom, ref currentAddress, operands, labelOffsets),
                    LlirInstructionKind.Syscall => EmitCall(rom, ref currentAddress, operands, labelOffsets),
                    _ => EmitNop(rom, ref currentAddress),
                };

                if (bytesWritten == 0)
                {
                    // Failed to write instruction due to space constraints
                    break;
                }
            }
            // Patch every Return to jump to the halt loop, then emit the
            // self-loop (JMP *) so the program stays at its final state.
            int haltAddr = 0xF000 + currentAddress;
            foreach (int pos in returnPatchPositions)
            {
                rom[pos + 1] = (byte)(haltAddr & 0xFF);
                rom[pos + 2] = (byte)((haltAddr >> 8) & 0xFF);
            }
            if (currentAddress + 3 <= RomSize)
            {
                int loopAddr = 0xF000 + currentAddress;
                rom[currentAddress] = 0x4C;
                rom[currentAddress + 1] = (byte)(loopAddr & 0xFF);
                rom[currentAddress + 2] = (byte)((loopAddr >> 8) & 0xFF);
            }

            // Set up interrupt vectors at the end of ROM.
            // The 4-byte vector table (offsets 0x0FFC..0x0FFF) always fits:
            // VectorBaseOffset + 4 == RomSize by definition.
            Array.Clear(rom, VectorBaseOffset, 4);
            rom[VectorBaseOffset]     = 0x00;         // IRQ vector low
            rom[VectorBaseOffset + 1] = 0xF0;         // IRQ vector high
            rom[VectorBaseOffset + 2] = 0x00;         // Reset vector low
            rom[VectorBaseOffset + 3] = 0xF0;         // Reset vector high

            return rom;
        }

        // Lays out instruction addresses, relaxing conditional branches
        // whose target lies outside the 6502 relative-branch range
        // (-128..+127): a relaxed branch expands from 2 bytes to the
        // 5-byte inverse-branch-over-absolute-jump form EmitBranch
        // writes, so a long skipped arm compiles instead of failing
        // with BranchOutOfRange. The wide signed compare made this
        // reachable at the old boundary — it emits two BCS branches to
        // the else label, and the first must also skip the second, so a
        // then arm the single-branch encoding reached at displacement
        // 127 needed 129. Expansion only ever grows addresses, so
        // iterating layout until no new branch falls out of range
        // reaches a fixpoint; branches already in range keep their
        // established 2-byte encoding.
        private static (int[] insnAddr, Dictionary<uint, int> labelOffsets, HashSet<int> expandedBranches) ComputeInstructionAddresses(
            InstList llirSlab, HashSet<uint> exitLabels)
        {
            var expandedBranches = new HashSet<int>();
            while (true)
            {
                var (insnAddr, labelOffsets) = ComputeAddressing(llirSlab, exitLabels, expandedBranches);
                if (!TryExpandBranches(llirSlab, expandedBranches, insnAddr, labelOffsets))
                    return (insnAddr, labelOffsets, expandedBranches);
            }
        }

        private static (int[] insnAddr, Dictionary<uint, int> labelOffsets) ComputeAddressing(
            InstList llirSlab, HashSet<uint> exitLabels, HashSet<int> expandedBranches)
        {
            var insnAddr = new int[llirSlab.Count];
            var labelOffsets = new Dictionary<uint, int>();
            // Addresses are ROM offsets; the reset prologue occupies the first
            // ResetPrologue.Length bytes, so LLIR instruction addresses start there.
            int addr = ResetPrologue.Length;
            for (int i = 0; i < llirSlab.Count; i++)
            {
                insnAddr[i] = addr;
                byte k = llirSlab.GetKind(i);
                ReadOnlySpan<uint> op = llirSlab.GetOperands(i);
                var flags = (InstructionFlag)llirSlab.GetFlags(i);
                if ((LlirInstructionKind)k == LlirInstructionKind.Label && op.Length >= 1)
                {
                    uint lbl = op[0];
                    labelOffsets[lbl] = exitLabels.Contains(lbl) ? addr + EmitSize(k, op, flags) : addr;
                }
                addr += EmitSize(k, op, flags, expandedBranches.Contains(i));
            }
            return (insnAddr, labelOffsets);
        }

        private static bool TryExpandBranches(InstList llirSlab, HashSet<int> expandedBranches,
            int[] insnAddr, Dictionary<uint, int> labelOffsets)
        {
            bool grew = false;
            for (int i = 0; i < llirSlab.Count; i++)
            {
                if (expandedBranches.Contains(i)
                    || (LlirInstructionKind)llirSlab.GetKind(i) != LlirInstructionKind.Branch)
                    continue;
                ReadOnlySpan<uint> op = llirSlab.GetOperands(i);
                if (op.Length < 1 || !labelOffsets.TryGetValue(op[0], out int targetAddr))
                    continue;
                int displacement = targetAddr - (insnAddr[i] + 2);
                if (displacement is < -128 or > 127)
                    grew |= expandedBranches.Add(i);
            }
            return grew;
        }

        private static int EmitLoad(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands)
        {
            // Two operands: [addrLow, addrHigh] -> LDA zp (0xA5) / LDA abs (0xAD).
            // Single operand: LDA #immediate (0xA9).
            if (operands.Length >= 2 && currentAddress + 3 <= RomSize)
            {
                int address = (int)operands[0] | ((int)operands[1] << 8);
                if (address < 0x100)
                {
                    rom[currentAddress++] = 0xA5; // LDA zp
                    rom[currentAddress++] = (byte)address;
                    return 2;
                }
                rom[currentAddress++] = 0xAD; // LDA abs
                rom[currentAddress++] = (byte)(address & 0xFF);
                rom[currentAddress++] = (byte)((address >> 8) & 0xFF);
                return 3;
            }
            if (operands.Length >= 1 && currentAddress + 2 <= RomSize)
            {
                rom[currentAddress++] = 0xA9; // LDA #immediate
                rom[currentAddress++] = (byte)operands[0];
                return 2;
            }
            return 0;
        }

        private static int EmitSta(byte[] rom, ref int currentAddress, int address)
        {
            if (address < 0x100)
            {
                rom[currentAddress++] = 0x85; // STA zp
                rom[currentAddress++] = (byte)address;
                return 2;
            }
            rom[currentAddress++] = 0x8D; // STA abs
            rom[currentAddress++] = (byte)(address & 0xFF);
            rom[currentAddress++] = (byte)((address >> 8) & 0xFF);
            return 3;
        }

        private static int EmitStore(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands)
        {
            // STA address (operands[1]=addrLow, operands[2]=addrHigh)
            if (operands.Length >= 3 && currentAddress + 3 <= RomSize)
                return EmitSta(rom, ref currentAddress, (int)operands[1] | ((int)operands[2] << 8));
            if (operands.Length >= 2 && currentAddress + 3 <= RomSize)
                // Two operands: [addrLow, addrHigh] — the same convention as Load.
                return EmitSta(rom, ref currentAddress, (int)operands[0] | ((int)operands[1] << 8));
            if (operands.Length >= 1 && currentAddress + 3 <= RomSize)
                return EmitSta(rom, ref currentAddress, (int)operands[0]);
            return 0;
        }

        private static int EmitAdd(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands, InstructionFlag flags)
        {
            // Two operands [addr, 0]: variable — ADC zp (add VALUE at address)
            // One operand [val]: immediate — ADC #imm (add literal value)
            // CarryIn (the high byte of a 16-bit add) skips the CLC: the
            // low byte's carry must flow into this add untouched.
            return EmitArithmetic(rom, ref currentAddress, operands, carryOpcode: 0x18, zeroPageOpcode: 0x65, immediateOpcode: 0x69, withCarrySetup: !flags.HasFlag(InstructionFlag.CarryIn)); // CLC; ADC zp; ADC #imm
        }

        private static int EmitSub(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands, InstructionFlag flags)
        {
            // Two operands [addr, 0]: variable — SBC zp (subtract VALUE at address)
            // One operand [val]: immediate — SBC #imm (subtract literal value)
            // CarryIn (the high byte of a 16-bit subtract) skips the SEC:
            // the low byte's borrow must flow into this subtract untouched.
            return EmitArithmetic(rom, ref currentAddress, operands, carryOpcode: 0x38, zeroPageOpcode: 0xE5, immediateOpcode: 0xE9, withCarrySetup: !flags.HasFlag(InstructionFlag.CarryIn)); // SEC; SBC zp; SBC #imm
        }

        private static int EmitBitwiseAnd(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands)
        {
            // Two operands [addr, 0]: variable — AND zp (AND with VALUE at address)
            // One operand [val]: immediate — AND #imm (AND with literal value)
            // AND needs no carry setup, unlike ADC/SBC.
            return EmitBitwiseBinary(rom, ref currentAddress, operands, zeroPageOpcode: 0x25, immediateOpcode: 0x29);
        }

        private static int EmitBitwiseOr(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands)
        {
            // Two operands [addr, 0]: variable — ORA zp (OR with VALUE at address)
            // One operand [val]: immediate — ORA #imm (OR with literal value)
            return EmitBitwiseBinary(rom, ref currentAddress, operands, zeroPageOpcode: 0x05, immediateOpcode: 0x09);
        }

        private static int EmitBitwiseNot(byte[] rom, ref int currentAddress)
        {
            // No operands: the value to complement is already in A (loaded by
            // the preceding Load). Complement is EOR #$FF.
            if (currentAddress + 2 > RomSize)
                return 0;
            rom[currentAddress++] = 0x49; // EOR #imm
            rom[currentAddress++] = 0xFF;
            return 2;
        }

        // Shared shape for AND/ORA: the zero-page form for a variable operand
        // or the immediate form for a literal. No carry setup: unlike ADC/SBC,
        // AND/ORA leave the carry flag alone.
        private static int EmitBitwiseBinary(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands,
            byte zeroPageOpcode, byte immediateOpcode)
        {
            if (operands.Length >= 2 && currentAddress + 2 <= RomSize)
            {
                rom[currentAddress++] = zeroPageOpcode;
                rom[currentAddress++] = (byte)operands[0];
                return 2;
            }
            if (operands.Length >= 1 && currentAddress + 2 <= RomSize)
            {
                rom[currentAddress++] = immediateOpcode;
                rom[currentAddress++] = (byte)operands[0];
                return 2;
            }
            return 0;
        }

        // Shared shape for ADC/SBC: set the carry flag, then the zero-page
        // form for a variable operand or the immediate form for a literal.
        // With withCarrySetup false (CarryIn: the high byte of a 16-bit
        // op), the carry-setup byte is omitted so the low byte's carry
        // or borrow flows into this instruction.
        private static int EmitArithmetic(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands,
            byte carryOpcode, byte zeroPageOpcode, byte immediateOpcode, bool withCarrySetup)
        {
            int setupBytes = withCarrySetup ? 1 : 0;
            if (operands.Length >= 2 && currentAddress + 2 + setupBytes <= RomSize)
            {
                if (withCarrySetup)
                    rom[currentAddress++] = carryOpcode;
                rom[currentAddress++] = zeroPageOpcode;
                rom[currentAddress++] = (byte)operands[0];
                return 2 + setupBytes;
            }
            if (operands.Length >= 1 && currentAddress + 2 + setupBytes <= RomSize)
            {
                if (withCarrySetup)
                    rom[currentAddress++] = carryOpcode;
                rom[currentAddress++] = immediateOpcode;
                rom[currentAddress++] = (byte)operands[0];
                return 2 + setupBytes;
            }
            return 0;
        }

        /// <summary>
        /// 8-bit unsigned multiply as an inline shift-and-add routine
        /// (22 bytes). Entry: A = multiplicand (loaded by the preceding
        /// Load); operands carry the multiplier and two scratch zero-page
        /// addresses (see MidToLowLevelTransformer.EmitMultiplyOp).
        /// Variable right (4 operands: rightAddr, 0, scratchM, scratchN):
        /// STA scratchM; LDA rightAddr; STA scratchN. Literal right
        /// (3 operands: rightVal, scratchM, scratchN): STA scratchM;
        /// LDA #rightVal; STA scratchN. Then A = 0 (result), X = 8 (bit
        /// counter); loop 8 times: shift the multiplier right (bit 0 goes
        /// to carry), add the multiplicand to the result when the bit is
        /// set, shift the multiplicand left. The product is left in A.
        /// Neither operand in memory is modified — only the scratch copies.
        /// </summary>
        private static int EmitMultiply(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands, InstructionFlag flags)
        {
            if (flags.HasFlag(InstructionFlag.WideResult))
                return EmitWideMultiply(rom, ref currentAddress, operands);

            // Operand layout: 4 operands = variable right (rightAddr, 0,
            // scratchM, scratchN); 3 operands = literal right (rightVal,
            // scratchM, scratchN). Both forms emit the same 22 bytes.
            // A Multiply with fewer than three operands is malformed: the
            // old code returned 0 here and the emit loop broke, returning
            // a ROM that omitted this instruction and every following
            // one. Fail loudly instead.
            if (operands.Length < 3)
                throw new GameVmException(
                    ErrorCode.UnhandledLlirInstruction,
                    $"Atari2600CodeGenerator cannot emit LLIR Multiply with {operands.Length} operand(s): " +
                    "a well-formed Multiply carries three operands (literal right) or four (variable right).",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        [LlirKindKey] = nameof(LlirInstructionKind.Multiply),
                        ["OperandCount"] = operands.Length,
                    });

            bool variableRight = operands.Length >= 4;
            if (currentAddress + 22 > RomSize)
                return 0;

            byte scratchM;
            byte scratchN;
            if (variableRight)
            {
                scratchM = (byte)operands[2];
                scratchN = (byte)operands[3];
            }
            else
            {
                scratchM = (byte)operands[1];
                scratchN = (byte)operands[2];
            }

            rom[currentAddress++] = 0x85; // STA scratchM (save multiplicand from A)
            rom[currentAddress++] = scratchM;
            if (variableRight)
            {
                rom[currentAddress++] = 0xA5; // LDA rightAddr (multiplier)
                rom[currentAddress++] = (byte)operands[0];
            }
            else
            {
                rom[currentAddress++] = 0xA9; // LDA #rightVal (multiplier)
                rom[currentAddress++] = (byte)operands[0];
            }
            rom[currentAddress++] = 0x85; // STA scratchN (save multiplier)
            rom[currentAddress++] = scratchN;
            rom[currentAddress++] = 0xA9; // LDA #0 (result)
            rom[currentAddress++] = 0x00;
            rom[currentAddress++] = 0xA2; // LDX #8 (bit counter)
            rom[currentAddress++] = 0x08;
            rom[currentAddress++] = 0x46; // LSR scratchN (multiplier >>= 1, bit 0 -> carry)
            rom[currentAddress++] = scratchN;
            rom[currentAddress++] = 0x90; // BCC +3 (skip the add when the bit is clear)
            rom[currentAddress++] = 0x03;
            rom[currentAddress++] = 0x18; // CLC
            rom[currentAddress++] = 0x65; // ADC scratchM (result += multiplicand)
            rom[currentAddress++] = scratchM;
            rom[currentAddress++] = 0x06; // ASL scratchM (multiplicand <<= 1)
            rom[currentAddress++] = scratchM;
            rom[currentAddress++] = 0xCA; // DEX
            rom[currentAddress++] = 0xD0; // BNE -12 (loop, back to LSR)
            rom[currentAddress++] = 0xF4;
            return 22;
        }

        /// <summary>
        /// 16-bit unsigned multiply as an inline shift-and-add routine
        /// (58 bytes, 54 when only the product's low byte is stored).
        /// Operands (see MidToLowLevelTransformer.EmitWideMultiply):
        /// four source bytes as (value, isAddress) pairs — left low,
        /// left high, right low, right high — then the destination
        /// low/high addresses (high is 256, no zero-page address, for
        /// a one-slot destination), then six scratch zero-page
        /// addresses (multiplicand low/high, multiplier low/high,
        /// result low/high). Both operands are copied to scratch
        /// first, so a destination aliasing an operand still reads
        /// the original value. Then X = 16 (bit counter); loop 16
        /// times: shift the 16-bit multiplier right (bit 0 goes to
        /// carry), add the 16-bit multiplicand to the result scratch
        /// when the bit is set, shift the multiplicand left. The
        /// product accumulates in RAM scratch, never in the
        /// destination: a one-slot destination is a write-only TIA
        /// register, which cannot be read back. The finished product
        /// is stored to the destination once, after the loop.
        /// Neither operand in memory is modified — only the scratch
        /// copies and the destination.
        /// </summary>
        private static int EmitWideMultiply(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands)
        {
            if (operands.Length < 16)
                throw new GameVmException(
                    ErrorCode.UnhandledLlirInstruction,
                    $"Atari2600CodeGenerator cannot emit LLIR wide Multiply with {operands.Length} operand(s): " +
                    "a well-formed wide Multiply carries sixteen operands (four source bytes as " +
                    "(value, isAddress) pairs, destination low/high, six scratch addresses).",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        [LlirKindKey] = nameof(LlirInstructionKind.Multiply),
                        ["OperandCount"] = operands.Length,
                    });

            byte destLow = (byte)operands[8];
            bool wideDest = operands[9] <= 0xFF;
            byte destHigh = (byte)operands[9];
            byte scratchM = (byte)operands[10];
            byte scratchMHigh = (byte)operands[11];
            byte scratchN = (byte)operands[12];
            byte scratchNHigh = (byte)operands[13];
            byte resultLow = (byte)operands[14];
            byte resultHigh = (byte)operands[15];

            int size = wideDest ? 58 : 54;
            if (currentAddress + size > RomSize)
                return 0;

            // Copy both operands to scratch: LDA zp/#imm; STA scratch.
            for (int sourceByte = 0; sourceByte < 4; sourceByte++)
            {
                rom[currentAddress++] = operands[sourceByte * 2 + 1] != 0 ? (byte)0xA5 : (byte)0xA9;
                rom[currentAddress++] = (byte)operands[sourceByte * 2];
                rom[currentAddress++] = 0x85; // STA scratch
                rom[currentAddress++] = (byte)operands[10 + sourceByte];
            }

            rom[currentAddress++] = 0xA9; // LDA #0 (result)
            rom[currentAddress++] = 0x00;
            rom[currentAddress++] = 0x85; // STA result low
            rom[currentAddress++] = resultLow;
            rom[currentAddress++] = 0x85; // STA result high
            rom[currentAddress++] = resultHigh;
            rom[currentAddress++] = 0xA2; // LDX #16 (bit counter)
            rom[currentAddress++] = 0x10;
            int loopHead = currentAddress;
            rom[currentAddress++] = 0x46; // loop: LSR scratchN high
            rom[currentAddress++] = scratchNHigh;
            rom[currentAddress++] = 0x66; // ROR scratchN low (bit 0 -> carry)
            rom[currentAddress++] = scratchN;
            rom[currentAddress++] = 0x90; // BCC (skip the add when the bit is clear)
            int skipAddOperand = currentAddress;
            rom[currentAddress++] = 0x00; // patched below, once the add block's size is known
            rom[currentAddress++] = 0x18; // CLC
            rom[currentAddress++] = 0xA5; // LDA result low
            rom[currentAddress++] = resultLow;
            rom[currentAddress++] = 0x65; // ADC scratchM low
            rom[currentAddress++] = scratchM;
            rom[currentAddress++] = 0x85; // STA result low
            rom[currentAddress++] = resultLow;
            rom[currentAddress++] = 0xA5; // LDA result high
            rom[currentAddress++] = resultHigh;
            rom[currentAddress++] = 0x65; // ADC scratchM high (carry from the low add)
            rom[currentAddress++] = scratchMHigh;
            rom[currentAddress++] = 0x85; // STA result high
            rom[currentAddress++] = resultHigh;
            rom[skipAddOperand] = (byte)(currentAddress - (skipAddOperand + 1));
            rom[currentAddress++] = 0x06; // ASL scratchM low
            rom[currentAddress++] = scratchM;
            rom[currentAddress++] = 0x26; // ROL scratchM high
            rom[currentAddress++] = scratchMHigh;
            rom[currentAddress++] = 0xCA; // DEX
            rom[currentAddress++] = 0xD0; // BNE loop
            rom[currentAddress] = (byte)(loopHead - (currentAddress + 1));
            currentAddress++;
            rom[currentAddress++] = 0xA5; // LDA result low
            rom[currentAddress++] = resultLow;
            rom[currentAddress++] = 0x85; // STA dest low
            rom[currentAddress++] = destLow;
            if (wideDest)
            {
                rom[currentAddress++] = 0xA5; // LDA result high
                rom[currentAddress++] = resultHigh;
                rom[currentAddress++] = 0x85; // STA dest high
                rom[currentAddress++] = destHigh;
            }
            return size;
        }

        // LDX offset (zero-page or immediate), the shared entry of the
        // indexed forms: the offset is a byte count from the array
        // base, already accounting for lower bounds, strides, and
        // element size, so base,X is the element.
        private static void EmitLoadIndexRegister(byte[] rom, ref int currentAddress, uint offset, uint offsetIsAddress)
        {
            rom[currentAddress++] = offsetIsAddress != 0 ? (byte)0xA6 : (byte)0xA2; // LDX zp / LDX #imm
            rom[currentAddress++] = (byte)offset;
        }

        private static void EmitLoadByteSource(byte[] rom, ref int currentAddress, uint value, uint isAddress)
        {
            rom[currentAddress++] = isAddress != 0 ? (byte)0xA5 : (byte)0xA9; // LDA zp / LDA #imm
            rom[currentAddress++] = (byte)value;
        }

        /// <summary>
        /// Reads one array element (see LlirInstructionKind.LoadIndexed):
        /// LDX offset; LDA base,X leaves a one-byte element in A. A
        /// two-byte element also stores both bytes to the destination
        /// slots — STA dest; INX; LDA base,X; STA dest+1 — then reloads
        /// the low byte, so A and the destination agree on the value a
        /// following consumer reads either way.
        /// </summary>
        private static int EmitLoadIndexed(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands)
        {
            if (operands.Length < 5 || (operands[4] != 1 && operands[4] != 2))
                throw MalformedIndexed(nameof(LlirInstructionKind.LoadIndexed), operands.Length,
                    "five operands (destination, base, offset, offset-is-address, element size 1 or 2)");
            int size = operands[4] == 2 ? 13 : 4;
            if (currentAddress + size > RomSize)
                return 0;
            byte dest = (byte)operands[0];
            byte baseAddr = (byte)operands[1];
            EmitLoadIndexRegister(rom, ref currentAddress, operands[2], operands[3]);
            rom[currentAddress++] = 0xB5; // LDA base,X
            rom[currentAddress++] = baseAddr;
            if (operands[4] == 2)
            {
                rom[currentAddress++] = 0x85; // STA dest
                rom[currentAddress++] = dest;
                rom[currentAddress++] = 0xE8; // INX
                rom[currentAddress++] = 0xB5; // LDA base,X (high byte)
                rom[currentAddress++] = baseAddr;
                rom[currentAddress++] = 0x85; // STA dest+1
                rom[currentAddress++] = (byte)(dest + 1);
                rom[currentAddress++] = 0xA5; // LDA dest (low byte back in A)
                rom[currentAddress++] = dest;
            }
            return size;
        }

        /// <summary>
        /// Writes one array element (see LlirInstructionKind.StoreIndexed):
        /// LDX offset; LDA low; STA base,X, and for a two-byte element
        /// INX; LDA high; STA base,X. The value bytes are read from
        /// their slots or immediates after X is loaded, so a value
        /// slot the offset computation wrote is read at its final value.
        /// </summary>
        private static int EmitStoreIndexed(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands)
        {
            if (operands.Length < 8 || (operands[7] != 1 && operands[7] != 2))
                throw MalformedIndexed(nameof(LlirInstructionKind.StoreIndexed), operands.Length,
                    "eight operands (base, offset, offset-is-address, low value, " +
                    "low-is-address, high value, high-is-address, element size 1 or 2)");
            int size = operands[7] == 2 ? 11 : 6;
            if (currentAddress + size > RomSize)
                return 0;
            byte baseAddr = (byte)operands[0];
            EmitLoadIndexRegister(rom, ref currentAddress, operands[1], operands[2]);
            EmitLoadByteSource(rom, ref currentAddress, operands[3], operands[4]);
            rom[currentAddress++] = 0x95; // STA base,X
            rom[currentAddress++] = baseAddr;
            if (operands[7] == 2)
            {
                rom[currentAddress++] = 0xE8; // INX
                EmitLoadByteSource(rom, ref currentAddress, operands[5], operands[6]);
                rom[currentAddress++] = 0x95; // STA base,X (high byte)
                rom[currentAddress++] = baseAddr;
            }
            return size;
        }

        /// <summary>
        /// Emits a checked conversion. The high byte decides
        /// values above 255 and every negative value, whose signed
        /// high byte is nonzero. A value outside the interval
        /// stops the program at the halt loop, the loudest runtime
        /// failure this target has, instead of storing its
        /// truncated low byte. The fail jump is patched to the
        /// halt loop exactly as an entry Return is.
        /// </summary>
        private static int EmitCheckedConvert(
            byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands,
            List<int> returnPatchPositions)
        {
            int lower = operands.Length >= 7 ? unchecked((int)operands[5]) : 0;
            int upper = operands.Length >= 7 ? unchecked((int)operands[6]) : -1;
            if (operands.Length < 7 || lower < 0 || upper > 255 || lower > upper)
                throw MalformedIndexed(nameof(LlirInstructionKind.CheckedConvert), operands.Length,
                    "seven operands (destination, low value, low-is-address, " +
                    "high value, high-is-address, lower bound, upper bound) " +
                    "with an interval inside 0..255");
            int size = CheckedConvertSize(operands);
            if (currentAddress + size > RomSize)
                return 0;
            int start = currentAddress;
            int failOffset = size - 3;
            EmitLoadByteSource(rom, ref currentAddress, operands[3], operands[4]);
            EmitBranchToFail(rom, ref currentAddress, 0xD0, start, failOffset); // BNE fail
            EmitLoadByteSource(rom, ref currentAddress, operands[1], operands[2]);
            if (lower > 0)
            {
                rom[currentAddress++] = 0xC9; // CMP #lower
                rom[currentAddress++] = (byte)lower;
                EmitBranchToFail(rom, ref currentAddress, 0x90, start, failOffset); // BCC fail
            }
            if (upper < 255)
            {
                rom[currentAddress++] = 0xC9; // CMP #(upper + 1)
                rom[currentAddress++] = (byte)(upper + 1);
                EmitBranchToFail(rom, ref currentAddress, 0xB0, start, failOffset); // BCS fail
            }
            rom[currentAddress++] = 0x85; // STA dest
            rom[currentAddress++] = (byte)operands[0];
            int doneAddr = 0xF000 + start + size;
            rom[currentAddress++] = 0x4C; // JMP done
            rom[currentAddress++] = (byte)(doneAddr & 0xFF);
            rom[currentAddress++] = (byte)((doneAddr >> 8) & 0xFF);
            returnPatchPositions.Add(currentAddress);
            rom[currentAddress++] = 0x4C; // JMP halt-loop (patched)
            rom[currentAddress++] = 0;
            rom[currentAddress++] = 0;
            return size;
        }

        private static void EmitBranchToFail(
            byte[] rom, ref int currentAddress, byte opcode, int start, int failOffset)
        {
            int displacement = start + failOffset - currentAddress - 2;
            rom[currentAddress++] = opcode;
            rom[currentAddress++] = (byte)displacement;
        }

        private static int CheckedConvertSize(ReadOnlySpan<uint> op)
        {
            // The fixed sequence plus a compare and branch for
            // each bound that narrows the full byte interval.
            int lower = op.Length >= 7 ? unchecked((int)op[5]) : 0;
            int upper = op.Length >= 7 ? unchecked((int)op[6]) : 255;
            return 14 + (lower > 0 ? 4 : 0) + (upper < 255 ? 4 : 0);
        }

        private static GameVmException MalformedIndexed(string kindName, int operandCount, string expectation)
        {
            return new GameVmException(
                ErrorCode.UnhandledLlirInstruction,
                $"Atari2600CodeGenerator cannot emit LLIR {kindName} with {operandCount} " +
                $"operand(s): a well-formed {kindName} carries {expectation}. Emitting " +
                "nothing would silently drop the element access from the ROM.",
                ErrorSeverity.Error,
                new Dictionary<string, object?>
                {
                    [LlirKindKey] = kindName,
                    ["OperandCount"] = operandCount,
                });
        }

        private static int EmitCmp(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands, BranchMarkers branchMarkers)
        {
            // Two operands [addr, 0]: variable — CMP zp (compare VALUE at address)
            // One operand [val]: immediate — CMP #imm (compare literal value)
            int written;
            if (operands.Length >= 2 && currentAddress + 2 <= RomSize)
            {
                rom[currentAddress++] = 0xC5; // CMP zp
                rom[currentAddress++] = (byte)operands[0];
                written = 2;
            }
            else if (operands.Length >= 1 && currentAddress + 2 <= RomSize)
            {
                rom[currentAddress++] = 0xC9; // CMP #imm
                rom[currentAddress++] = (byte)operands[0];
                written = 2;
            }
            else if (currentAddress + 1 <= RomSize)
            {
                // Handle unexpected cases
                rom[currentAddress++] = 0xEA; // NOP
                written = 1;
            }
            else
            {
                written = 0;
            }
            branchMarkers.Transition = false;
            branchMarkers.Bcs = false;
            return written;
        }

        private static int EmitAssign(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands)
        {
            // Assign: operands[0]=targetAddr (zero-page), operands[1]=value.
            if (operands.Length >= 2 && currentAddress + 4 <= RomSize)
            {
                int target = (int)operands[0];
                uint value = operands[1];
                rom[currentAddress++] = 0xA9; // LDA #imm
                rom[currentAddress++] = (byte)value;
                rom[currentAddress++] = 0x85; // STA zp
                rom[currentAddress++] = (byte)target;
                return 4;
            }
            if (operands.Length >= 1 && currentAddress + 4 <= RomSize)
            {
                int target = (int)operands[0];
                rom[currentAddress++] = 0xA9; // LDA #0
                rom[currentAddress++] = 0x00;
                rom[currentAddress++] = 0x85; // STA zp
                rom[currentAddress++] = (byte)target;
                return 4;
            }
            return 0;
        }

        private static int EmitLabel()
        {
            // Skip labels - no code generated.
            return -1;
        }

        private static int EmitJump(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands, Dictionary<uint, int> labelOffsets)
        {
            // JMP absolute (see EmitTransfer for the operand shapes).
            return EmitTransfer(rom, ref currentAddress, operands, labelOffsets, opcode: 0x4C); // JMP
        }

        // Shared shape for JMP/JSR: two operands are an explicit
        // [addrLow, addrHigh]; a single operand is a label pool-offset,
        // resolved to its ROM byte address ($F000-relative → absolute)
        // via labelOffsets, falling back to ROM start when unresolved.
        private static int EmitTransfer(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands, Dictionary<uint, int> labelOffsets, byte opcode)
        {
            if (operands.Length >= 2 && currentAddress + 3 <= RomSize)
            {
                rom[currentAddress++] = opcode;
                rom[currentAddress++] = (byte)operands[0];
                rom[currentAddress++] = (byte)operands[1];
                return 3;
            }
            if (operands.Length >= 1 && currentAddress + 3 <= RomSize)
            {
                rom[currentAddress++] = opcode;
                if (labelOffsets.TryGetValue(operands[0], out int targetAddr))
                {
                    int abs = 0xF000 + targetAddr;
                    rom[currentAddress++] = (byte)(abs & 0xFF);
                    rom[currentAddress++] = (byte)((abs >> 8) & 0xFF);
                }
                else
                {
                    rom[currentAddress++] = 0x00;
                    rom[currentAddress++] = 0xF0;
                }
                return 3;
            }
            return 0;
        }

        /// <summary>The pending branch-marker state: whether a
        /// Transition (polarity inversion) or Bcs (carry-set) marker
        /// immediately precedes the next conditional branch, which
        /// selects its opcode. Grouped so EmitBranch stays within the
        /// parameter limit (S107).</summary>
        private sealed class BranchMarkers
        {
            public bool Transition { get; set; }
            public bool Bcs { get; set; }
        }

        private static int EmitBranch(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands,
            Dictionary<uint, int> labelOffsets, int insnAddress, bool expanded, BranchMarkers branchMarkers)
        {
            // Conditional branch. The opcode is selected from the preceding
            // Cmp + Transition/Bcs marker. Branch-to-target-when-true.
            // A relaxed (expanded) branch inverts the condition to skip
            // an absolute jump to the target: 5 bytes, in range however
            // far the target is (see ComputeInstructionAddresses).
            int written = 0;
            if (currentAddress + (expanded ? 5 : 2) <= RomSize)
            {
                byte opcode = BranchOpcode(branchMarkers);
                var (displacement, resolvedTarget) =
                    ResolveBranchTarget(operands, labelOffsets, insnAddress);
                written = expanded && resolvedTarget >= 0
                    ? EmitExpandedBranch(rom, ref currentAddress, opcode, resolvedTarget)
                    : EmitRelativeBranch(rom, ref currentAddress, opcode, displacement, insnAddress);
            }
            branchMarkers.Transition = false;
            branchMarkers.Bcs = false;
            return written;
        }

        // Default: BNE (branch when not equal, flags from last Cmp).
        // BCS when lastWasBcs, BEQ when lastWasTransition, otherwise BNE.
        // Bcs takes precedence: the two markers are alternatives and
        // never accompany each other from the HLIR lowering.
        private static byte BranchOpcode(BranchMarkers branchMarkers)
        {
            if (branchMarkers.Bcs)
                return 0xB0; // BCS
            if (branchMarkers.Transition)
                return 0xF0; // BEQ
            return 0xD0; // BNE
        }

        // Relative offset: resolved label byte-address, else operand[0]
        // as a raw signed displacement with no label to jump to
        // (resolvedTarget stays -1, so it can never expand).
        private static (int displacement, int resolvedTarget) ResolveBranchTarget(
            ReadOnlySpan<uint> operands, Dictionary<uint, int> labelOffsets, int insnAddress)
        {
            if (operands.Length >= 1 && labelOffsets.TryGetValue(operands[0], out int targetAddr))
                return (targetAddr - (insnAddress + 2), targetAddr);
            if (operands.Length >= 1)
                return ((sbyte)(byte)operands[0], -1);
            return (0, -1);
        }

        private static int EmitExpandedBranch(byte[] rom, ref int currentAddress,
            byte opcode, int resolvedTarget)
        {
            // Inverse condition skips the 3-byte absolute jump.
            rom[currentAddress++] = opcode switch
            {
                0xB0 => (byte)0x90, // BCS -> BCC
                0xF0 => (byte)0xD0, // BEQ -> BNE
                _ => (byte)0xF0,    // BNE -> BEQ
            };
            rom[currentAddress++] = 3;
            int abs = 0xF000 + resolvedTarget;
            rom[currentAddress++] = 0x4C; // JMP abs
            rom[currentAddress++] = (byte)(abs & 0xFF);
            rom[currentAddress++] = (byte)((abs >> 8) & 0xFF);
            return 5;
        }

        private static int EmitRelativeBranch(byte[] rom, ref int currentAddress,
            byte opcode, int displacement, int insnAddress)
        {
            // The 6502 encodes a branch displacement in one signed byte.
            // Layout relaxation expands every labelled branch outside
            // -128..+127, so an out-of-range displacement here is a
            // raw operand with no label to jump to: reject it loudly
            // instead of wrapping it into a branch to the wrong address.
            if (displacement < -128 || displacement > 127)
                throw new GameVmException(
                    ErrorCode.BranchOutOfRange,
                    $"Atari2600CodeGenerator: conditional branch at ROM offset {insnAddress} " +
                    $"needs displacement {displacement}, outside the 6502 relative-branch " +
                    "range (-128..+127). Shorten the skipped code or split the branch.",
                    ErrorSeverity.Error,
                    new Dictionary<string, object?>
                    {
                        ["BranchAddress"] = insnAddress,
                        ["Displacement"] = displacement,
                    });
            rom[currentAddress++] = opcode;
            rom[currentAddress++] = (byte)(displacement & 0xFF);
            return 2;
        }

        private static int EmitTransition(BranchMarkers branchMarkers)
        {
            // Marks polarity inversion for the next branch. No bytes.
            branchMarkers.Transition = true;
            return -1;
        }

        private static int EmitBcs(BranchMarkers branchMarkers)
        {
            // Marks the next branch as carry-set (BCS). No bytes.
            branchMarkers.Bcs = true;
            return -1;
        }

        private static int EmitReturn(byte[] rom, ref int currentAddress, List<int> patchPositions, InstructionFlag flags)
        {
            // Callee return (flagged at the HLIR -> MLIR lowering, where
            // function nesting is known): the caller pushed a return address
            // via JSR, so a real RTS resumes it.
            if (flags.HasFlag(InstructionFlag.CalleeReturn))
            {
                if (currentAddress < RomSize)
                {
                    rom[currentAddress++] = 0x60; // RTS
                    return 1;
                }
                return 0;
            }

            // The program entry never returns. There is no caller, and the
            // stack was just initialized by the prologue, so an RTS would pop
            // garbage and jump to a random address. The entry path therefore
            // ends in a JMP to the halt loop, patched below once the
            // self-loop address is known.
            if (currentAddress + 3 <= RomSize)
            {
                patchPositions.Add(currentAddress);
                rom[currentAddress++] = 0x4C; // JMP
                rom[currentAddress++] = 0x00; // patched below
                rom[currentAddress++] = 0x00; // patched below
                return 3;
            }
            return 0;
        }

        private static int EmitCall(byte[] rom, ref int currentAddress, ReadOnlySpan<uint> operands, Dictionary<uint, int> labelOffsets)
        {
            // JSR absolute. Operand shapes mirror Jump (see EmitTransfer):
            // two operands are an explicit [addrLow, addrHigh]; a single
            // operand is the function label's pool offset, resolved via
            // labelOffsets exactly like Jump.
            return EmitTransfer(rom, ref currentAddress, operands, labelOffsets, opcode: 0x20); // JSR
        }

        private static int EmitNop(byte[] rom, ref int currentAddress)
        {
            // Unknown instruction - generate NOP (or skip)
            if (currentAddress < RomSize)
            {
                rom[currentAddress++] = 0xEA; // NOP
                return 1;
            }
            return 0;
        }

        private static HashSet<uint> CollectExitLabels(InstList llirSlab)
        {
            var exitLabels = new HashSet<uint>();
            for (int i = 0; i < llirSlab.Count; i++)
            {
                byte k = llirSlab.GetKind(i);
                if ((LlirInstructionKind)k == LlirInstructionKind.Branch && llirSlab.GetOperands(i).Length >= 1
                    && i > 0 && (LlirInstructionKind)llirSlab.GetKind(i - 1) == LlirInstructionKind.Transition
                    && i > 1 && (LlirInstructionKind)llirSlab.GetKind(i - 2) == LlirInstructionKind.Cmp)
                {
                    exitLabels.Add(llirSlab.GetOperands(i)[0]);
                }
            }
            return exitLabels;
        }

        private static int EmitSize(byte k, ReadOnlySpan<uint> op, InstructionFlag flags, bool expandedBranch = false)
        {
            LlirInstructionKind kind = (LlirInstructionKind)k;
            return kind switch
            {
                LlirInstructionKind.Label or LlirInstructionKind.Transition
                    or LlirInstructionKind.Bcs => 0,
                LlirInstructionKind.Load => LoadSize(op),
                LlirInstructionKind.Store => StoreSize(op),
                LlirInstructionKind.Add or LlirInstructionKind.Sub
                    or LlirInstructionKind.Multiply or LlirInstructionKind.BitwiseAnd
                    or LlirInstructionKind.BitwiseOr or LlirInstructionKind.BitwiseNot
                    => ArithmeticSize(kind, op, flags),
                LlirInstructionKind.LoadIndexed or LlirInstructionKind.StoreIndexed
                    => IndexedAccessSize(kind, op),
                LlirInstructionKind.CheckedConvert => CheckedConvertSize(op),
                LlirInstructionKind.Cmp => op.Length >= 1 ? 2 : 1,
                LlirInstructionKind.Assign => op.Length >= 1 ? 4 : 0,
                LlirInstructionKind.Branch or LlirInstructionKind.Jump
                    or LlirInstructionKind.Return or LlirInstructionKind.Call
                    or LlirInstructionKind.Syscall
                    => ControlTransferSize(kind, flags, expandedBranch),
                _ => throw new GameVmException(
                        ErrorCode.UnhandledLlirInstruction,
                        $"Atari2600CodeGenerator cannot size LLIR instruction '{LlirKindName(k)}' " +
                        $"(kind 0x{k:X2}): no 6502 emission is defined for it.",
                        ErrorSeverity.Error,
                        new Dictionary<string, object?>
                        {
                            [LlirKindKey] = LlirKindName(k),
                            ["LlirKindByte"] = k,
                        }),
            };
        }

        private static int ArithmeticSize(LlirInstructionKind kind, ReadOnlySpan<uint> op, InstructionFlag flags)
        {
            return kind switch
            {
                // ADC/SBC are 3 bytes with their CLC/SEC setup, 2 when
                // CarryIn omits it (the high byte of a 16-bit op).
                LlirInstructionKind.Add or LlirInstructionKind.Sub
                    => flags.HasFlag(InstructionFlag.CarryIn) ? 2 : 3,
                // The narrow shift-and-add routine is 22 bytes; the
                // wide (WideResult) routine is 58, or 54 when the
                // destination high operand is the 256 sentinel and
                // only the product's low byte is stored.
                LlirInstructionKind.Multiply => MultiplySize(op, flags),
                // AND/ORA occupy 2 bytes in both the zero-page and
                // immediate forms, and the complement is 2 bytes too —
                // none of the three needs the carry-setup byte ADC/SBC use.
                _ => 2,
            };
        }

        private static int IndexedAccessSize(LlirInstructionKind kind, ReadOnlySpan<uint> op)
        {
            if (kind == LlirInstructionKind.LoadIndexed)
            {
                // LDX offset; LDA base,X — plus, for a two-byte element,
                // STA dest; INX; LDA base,X; STA dest+1; LDA dest.
                return op.Length >= 5 && op[4] == 2 ? 13 : 4;
            }
            // LDX offset; LDA low; STA base,X — plus, for a two-byte
            // element, INX; LDA high; STA base,X.
            return op.Length >= 8 && op[7] == 2 ? 11 : 6;
        }

        private static int ControlTransferSize(LlirInstructionKind kind, InstructionFlag flags, bool expandedBranch)
        {
            return kind switch
            {
                LlirInstructionKind.Branch => expandedBranch ? 5 : 2,
                // Callee returns are a 1-byte RTS; the entry return is a
                // 3-byte JMP <halt-loop>, patched after emission.
                LlirInstructionKind.Return => flags.HasFlag(InstructionFlag.CalleeReturn) ? 1 : 3,
                _ => 3,
            };
        }

        private static int MultiplySize(ReadOnlySpan<uint> op, InstructionFlag flags)
        {
            if (!flags.HasFlag(InstructionFlag.WideResult))
                return 22;
            return op.Length >= 10 && op[9] > 0xFF ? 54 : 58;
        }

        private static int LoadSize(ReadOnlySpan<uint> op)
        {
            return op.Length >= 2 ? AddressSize(op[0], op[1]) : 2;
        }

        private static int StoreSize(ReadOnlySpan<uint> op)
        {
            if (op.Length >= 3)
            {
                return AddressSize(op[1], op[2]);
            }
            if (op.Length >= 2)
            {
                // Two-operand Store is [addrLow, addrHigh] (see EmitStore):
                // size by the full 16-bit address, not the high byte alone.
                return AddressSize(op[0], op[1]);
            }
            if (op.Length == 0)
            {
                return 0;
            }
            return (int)op[0] < 0x100 ? 2 : 3;
        }

        private static int AddressSize(uint addrLow, uint addrHigh)
        {
            return (int)(addrLow | (addrHigh << 8)) < 0x100 ? 2 : 3;
        }

        // ICapabilityProvider implementation
        public IEnumerable<string> GetSupportedExtensions()
        {
            return new[] { "atari2600" };
        }

        public CapabilityProfile GetCapabilityProfile()
        {
            return new CapabilityProfile
            {
                BaseLevel = CapabilityLevel.L1
            };
        }
    }
}