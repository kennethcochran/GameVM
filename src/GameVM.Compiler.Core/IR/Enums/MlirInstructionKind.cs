using System;

namespace GameVM.Compiler.Core.IR
{
    /// <summary>
    /// MLIR instruction kind enumeration for type discrimination.
    /// Values correspond to InstructionMetadataFlags.KindMask.
    /// </summary>
    public enum MlirInstructionKind : byte
    {
        /// <summary>Unknown or invalid instruction</summary>
        Unknown = 0,
        
        /// <summary>NOP / empty instruction</summary>
        Nop = 0,
        
        /// <summary>Label instruction for control flow</summary>
        Label = 128,
        
        /// <summary>Branch instruction (conditional/unconditional)</summary>
        Branch = 129,
        
        /// <summary>Assignment instruction (MLIR style)</summary>
        Assign = 130,
        
        /// <summary>Call instruction (MLIR style)</summary>
        Call = 131,

        /// <summary>Built-in output (write/writeln); operand[0] = 0 (write) or 1 (writeln).
        /// Backends for targets without a console must reject this loudly.</summary>
        Output = 132,

        /// <summary>Branch polarity transition marker, immediately before a Branch.
        /// Shares its value with LlirInstructionKind.Transition: the marker passes
        /// through the MLIR stream unchanged in meaning.</summary>
#pragma warning disable S1135
        // TODO (MLIR-own-types): Transition, Bcs, Multiply, BitwiseAnd, BitwiseOr and BitwiseNot alias LLIR kind values; give MLIR its own kinds with language-level semantics instead of borrowing LLIR values.
#pragma warning restore S1135
        Transition = 207,

        /// <summary>Branch-if-carry-set marker, immediately before a Branch.
        /// Shares its value with LlirInstructionKind.Bcs: the marker passes
        /// through the MLIR stream unchanged in meaning.</summary>
        Bcs = 209,

        /// <summary>Multiply: 8-bit unsigned product, lowered to a shift-and-add
        /// routine by the backend. Shares its value with LlirInstructionKind.Multiply:
        /// the MLIR stream carries Llir kind bytes for arithmetic ops.</summary>
        Multiply = 210,

        /// <summary>BitwiseAnd: 8-bit bitwise AND. Shares its value with
        /// LlirInstructionKind.BitwiseAnd: the MLIR stream carries Llir kind
        /// bytes for arithmetic ops.</summary>
        BitwiseAnd = 211,

        /// <summary>BitwiseOr: 8-bit bitwise OR. Shares its value with
        /// LlirInstructionKind.BitwiseOr: the MLIR stream carries Llir kind
        /// bytes for arithmetic ops.</summary>
        BitwiseOr = 212,

        /// <summary>BitwiseNot: 8-bit bitwise complement. Shares its value with
        /// LlirInstructionKind.BitwiseNot: the MLIR stream carries Llir kind
        /// bytes for arithmetic ops.</summary>
        BitwiseNot = 213,
        
        /// <summary>Return instruction</summary>
        Return = 16,
        
        /// <summary>Variable declaration</summary>
        Variable = 8,
        
        /// <summary>Block statement</summary>
        Block = 15,
        
        /// <summary>Expression statement</summary>
        ExpressionStatement = 17,
        
        /// <summary>Function declaration</summary>
        FunctionDeclaration = 10,
        
        /// <summary>Function call</summary>
        FunctionCall = 11,
        
        /// <summary>Function parameter</summary>
        FunctionParameter = 18,
        
        /// <summary>Function body</summary>
        FunctionBody = 19,
        
        /// <summary>Function signature</summary>
        FunctionSignature = 20,
        
        /// <summary>Class declaration</summary>
        ClassDeclaration = 21,
        
        /// <summary>Namespace declaration</summary>
        NamespaceDeclaration = 22
    }
}