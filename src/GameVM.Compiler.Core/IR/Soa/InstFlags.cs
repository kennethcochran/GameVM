using System;

namespace GameVM.Compiler.Core.IR.Soa;

/// <summary>
/// Bitwise flags for instructions in an <see cref="InstList"/>.
/// Uses ushort (16 bits) for compact storage.
/// </summary>
[Flags]
public enum InstructionFlag : ushort
{
    /// <summary>No flags set.</summary>
    None = 0,

    /// <summary>Instruction terminates a basic block (branch, return, etc.).</summary>
    Terminator = 1 << 0,

    /// <summary>Diagnostic information is available for this instruction (cold path).</summary>
    Diagnostic = 1 << 1,

    /// <summary>
    /// On an Add/Sub instruction: consume the carry flag left by the
    /// preceding arithmetic instead of setting it first. The high byte
    /// of a 16-bit Add/Sub carries this flag, so the code generator
    /// emits a bare ADC/SBC (no CLC/SEC) and the low byte's carry or
    /// borrow flows into the high byte.
    /// </summary>
    CarryIn = 1 << 3,

    /// <summary>
    /// On a Return instruction: the return belongs to a callable body (a
    /// function/procedure reached via Call), not to the program entry.
    /// Backends emit a true subroutine return (e.g. 6502 RTS) for flagged
    /// returns; the unflagged entry return has no caller and typically
    /// ends in a halt loop instead.
    /// </summary>
    CalleeReturn = 1 << 2,

    /// <summary>
    /// The result is a 16-bit value even when both operands are
    /// narrow. On an MLIR Subtract it is set only by the unary-minus
    /// lowering, whose contract is that negation produces a 16-bit
    /// result regardless of the operand's width (matching the
    /// constant fold, where -5 is 65531); width inference and the
    /// wide lowering honor it, and a source-written binary Add/Sub
    /// never carries it, so general Add/Sub width inference is
    /// unchanged. On an LLIR Multiply it selects the 16-bit
    /// shift-and-add form (see LlirInstructionKind.Multiply), set by
    /// the backend lowering when the product cannot provably fit in
    /// one byte.
    /// </summary>
    WideResult = 1 << 4,

    /// <summary>
    /// On a Branch instruction: the branch is conditional (it can fall
    /// through to the next instruction). Set by HlirTreeToMlirTransformer
    /// at emit time, when it knows whether the branch is conditional;
    /// read by the backend instead of re-deriving conditionality from the
    /// preceding marker instructions. Unconditional branches do not carry it.
    /// </summary>
    Conditional = 1 << 5,

    /// <summary>
    /// On a Label instruction: the label opens a callable body (a
    /// function/procedure entered only via Call), as opposed to a
    /// branch target inside a body. Set by HlirTreeToMlirTransformer
    /// at emit time, where the declaration is known; a backend cannot
    /// re-derive it from the slab, because an else-arm label is also
    /// preceded by an unconditional branch and its interval can also
    /// contain a callee return. Consumers that attribute instructions
    /// to the callable containing them (e.g. call-graph depth) read
    /// this flag so bodies no Call names are still tracked.
    /// </summary>
    CallableEntry = 1 << 6,

    // Bits 7-15 reserved for future use
}
