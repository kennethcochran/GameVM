using System.Collections.Immutable;
using GameVM.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;

namespace GameVM.DevTools.Tests;

/// <summary>
/// Unit tests for the MLIR boundary analyzer's kind-name word
/// splitting: forbidden low-level vocabulary is matched per
/// PascalCase word, so Subtract stays legal while Sub, CarryBranch,
/// and RegisterMove expose their forbidden words.
/// </summary>
[TestFixture]
public class MlirBoundaryAnalyzerTests
{
    [TestCase("Subtract", new[] { "Subtract" })]
    [TestCase("Sub", new[] { "Sub" })]
    [TestCase("Bcs", new[] { "Bcs" })]
    [TestCase("BranchOnGreaterOrEqual",
        new[] { "Branch", "On", "Greater", "Or", "Equal" })]
    [TestCase("CarryBranch", new[] { "Carry", "Branch" })]
    [TestCase("RegisterMove", new[] { "Register", "Move" })]
    [TestCase("BitwiseAnd", new[] { "Bitwise", "And" })]
    public void PascalCaseWords_SplitsOnWordBoundaries(
        string memberName, string[] expected)
    {
        Assert.That(
            MlirBoundaryAnalyzer.PascalCaseWords(memberName),
            Is.EqualTo(expected));
    }

    private const string KindStubs = """
        namespace GameVM.Compiler.Core.IR
        {
            public enum MlirInstructionKind : byte { Unknown = 0, Add = 1 }
            public enum LlirInstructionKind : byte { Unknown = 0, Add = 1 }
        }
        """;

    [Test]
    public async Task ParenthesizedByteCastFromLlirFactoryCallInMlirCodeIsFlagged()
    {
        // (MlirInstructionKind)((byte)Factory.GetKind()) converts an LLIR
        // kind to an MLIR kind through byte exactly as the unparenthesized
        // cast does. The qualified factory call names no LLIR type, so only
        // the cast check can catch it — and it must see through the
        // parentheses around the byte cast.
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Core.IR.Transformers
            {
                using GameVM.Compiler.Core.IR;
                public static class Factory
                {
                    public static LlirInstructionKind GetKind() => LlirInstructionKind.Add;
                }
                public sealed class HlirTreeToMlirTransformer
                {
                    public MlirInstructionKind Convert() =>
                        (MlirInstructionKind)((byte)Factory.GetKind());
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "parentheses around the intermediate byte cast must not launder an LLIR-to-MLIR kind conversion");
    }

    [TestCase("checked((byte)Factory.GetKind())")]
    [TestCase("unchecked((byte)Factory.GetKind())")]
    [TestCase("(byte)checked(Factory.GetKind())")]
    [TestCase("(byte)unchecked(Factory.GetKind())")]
    public async Task CheckedByteCastFromLlirFactoryCallInMlirCodeIsFlagged(string conversion)
    {
        // A checked/unchecked wrapper around (or inside) the byte cast
        // converts between the vocabularies exactly as the bare cast
        // does; it must not launder the conversion past the cast check.
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + $$"""
            namespace GameVM.Compiler.Core.IR.Transformers
            {
                using GameVM.Compiler.Core.IR;
                public static class Factory
                {
                    public static LlirInstructionKind GetKind() => LlirInstructionKind.Add;
                }
                public sealed class HlirTreeToMlirTransformer
                {
                    public MlirInstructionKind Convert() =>
                        (MlirInstructionKind){{conversion}};
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "checked/unchecked around the intermediate byte cast must not launder an LLIR-to-MLIR kind conversion");
    }

    [Test]
    public async Task CheckedByteCastOfMlirsOwnKindIsAllowed()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Core.IR.Transformers
            {
                using GameVM.Compiler.Core.IR;
                public sealed class HlirTreeToMlirTransformer
                {
                    public MlirInstructionKind RoundTrip() =>
                        (MlirInstructionKind)checked((byte)MlirInstructionKind.Add);
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "MLIR's own kind-byte encoding stays allowed, checked or not");
    }

    [Test]
    public async Task ParenthesizedByteCastOfMlirsOwnKindIsAllowed()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Core.IR.Transformers
            {
                using GameVM.Compiler.Core.IR;
                public sealed class HlirTreeToMlirTransformer
                {
                    public MlirInstructionKind RoundTrip() =>
                        (MlirInstructionKind)((byte)MlirInstructionKind.Add);
                    public MlirInstructionKind Decode(byte kindByte) =>
                        (MlirInstructionKind)(kindByte);
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "MLIR's own kind-byte encoding stays allowed, parenthesized or not");
    }

    [TestCase("enum @MlirInstructionKind { Load }")]
    [TestCase("""enum MlirInstructionKind { L\u006fad }""")]
    public async Task ForbiddenKindNameBehindVerbatimOrEscapedIdentifierIsFlagged(string declaration)
    {
        // A verbatim (@) enum name and a unicode-escaped member name
        // denote the same identifiers as their plain spellings, so the
        // low-level vocabulary check must read identifier values, not
        // raw token text, or either spelling launders a forbidden
        // kind name past it.
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync($$"""
            namespace GameVM.Compiler.Core.IR
            {
                public {{declaration}}
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "verbatim and escaped spellings of the MLIR kind enum and its members must not bypass the vocabulary check");
    }

    [Test]
    public async Task SameNamedEnumOutsideIrNamespaceIsNotFlagged()
    {
        // Identification is by fully qualified name: an enum that merely
        // shares the MlirInstructionKind name outside
        // GameVM.Compiler.Core.IR is not the MLIR kind enum, so its
        // members are not subject to the low-level vocabulary check.
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync("""
            namespace Somewhere.Else
            {
                public enum MlirInstructionKind { Load }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "a same-named enum outside the IR namespace must not be flagged");
    }

    [Test]
    public async Task NestedMlirHelperInsideLoweringBoundaryIsNotFlagged()
    {
        // The lowering-boundary exemption covers every enclosing
        // type: a nested helper whose own name contains Mlir, inside
        // a backend MidToLowLevelTransformer, is at the boundary
        // where both vocabularies may meet.
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Backend.Atari2600
            {
                using GameVM.Compiler.Core.IR;
                public sealed class MidToLowLevelTransformer
                {
                    private sealed class MlirHelper
                    {
                        public LlirInstructionKind Convert() => LlirInstructionKind.Add;
                    }
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "a nested helper inside the lowering boundary must not be flagged");
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
        CSharpCompilation compilation = CSharpCompilation.Create(
            "MlirBoundaryAnalyzerSnippet",
            new[] { tree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        ImmutableArray<Diagnostic> compileErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        Assert.That(compileErrors, Is.Empty,
            "snippet must compile so analyzer diagnostics are meaningful: " +
            string.Join("; ", compileErrors.Select(d => d.GetMessage())));

        CompilationWithAnalyzers withAnalyzers =
            compilation.WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new MlirBoundaryAnalyzer()));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    private static ImmutableArray<Diagnostic> Gvm007(ImmutableArray<Diagnostic> diagnostics) =>
        diagnostics.Where(d => d.Id == "GVM007").ToImmutableArray();
}
