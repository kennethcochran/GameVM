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
