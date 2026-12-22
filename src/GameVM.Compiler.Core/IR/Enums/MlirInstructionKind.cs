using System;

namespace GameVM.Compiler.Core.IR
{
    /// <summary>
    /// MLIR instruction kind enumeration for type discrimination.
    /// Values correspond to InstructionMetadataFlags.KindMask.
    /// MLIR has its own semantic kinds that are language-agnostic and do
    /// not borrow LLIR kind values. MlirAndLlirInstructionValuesDoNotOverlap
    /// tests this separation; MlirBoundaryAnalyzer guards references, casts,
    /// and member names at the MLIR-to-LLIR boundary.
    /// </summary>
    public enum MlirInstructionKind : byte
    {
        /// <summary>Unknown or invalid instruction</summary>
        Unknown = 0,

        /// <summary>NOP / empty instruction</summary>
        Nop = 1,

        /// <summary>Label instruction for control flow</summary>
        Label = 2,

        /// <summary>Branch instruction (conditional/unconditional)</summary>
        Branch = 3,

        /// <summary>Assignment instruction (MLIR style)</summary>
        Assign = 4,

        /// <summary>Call instruction (MLIR style)</summary>
        Call = 5,

        /// <summary>Built-in output (write/writeln); operand[0] = 0 (write) or 1 (writeln).
        /// Backends for targets without a console must reject this loudly.</summary>
        Output = 6,

        /// <summary>Add: language-agnostic arithmetic addition of two values.</summary>
        Add = 7,

        /// <summary>Subtract: language-agnostic arithmetic subtraction of two values.</summary>
        Subtract = 8,

        /// <summary>Multiply: language-agnostic arithmetic multiplication.</summary>
        Multiply = 9,

        /// <summary>BitwiseAnd: language-agnostic bitwise AND operation.</summary>
        BitwiseAnd = 10,

        /// <summary>BitwiseOr: language-agnostic bitwise OR operation.</summary>
        BitwiseOr = 11,

        /// <summary>BitwiseNot: language-agnostic bitwise complement (NOT) operation.</summary>
        BitwiseNot = 12,

        /// <summary>Compare: language-agnostic comparison of two values.
        /// Sets flags without naming processor-specific conditions.</summary>
        Compare = 13,

        /// <summary>Constant: materializes a literal value as an MLIR instruction.</summary>
        Constant = 14,

        /// <summary>BranchOnEqual: the following Branch is taken when the
        /// preceding Compare determined the values were equal.</summary>
        BranchOnEqual = 15,

        /// <summary>BranchOnGreaterOrEqual: the following Branch is taken when
        /// the preceding Compare determined the left value was greater
        /// than or equal to the right.</summary>
        BranchOnGreaterOrEqual = 16,

        /// <summary>Return instruction</summary>
        Return = 17,

        /// <summary>Variable declaration</summary>
        Variable = 18,

        /// <summary>Block statement</summary>
        Block = 19,

        /// <summary>Expression statement</summary>
        ExpressionStatement = 20,

        /// <summary>Function declaration</summary>
        FunctionDeclaration = 21,

        /// <summary>Function call</summary>
        FunctionCall = 22,

        /// <summary>Function parameter</summary>
        FunctionParameter = 23,

        /// <summary>Function body</summary>
        FunctionBody = 24,

        /// <summary>Function signature</summary>
        FunctionSignature = 25,

        /// <summary>Class declaration</summary>
        ClassDeclaration = 26,

        /// <summary>Namespace declaration</summary>
        NamespaceDeclaration = 27
    }
}
