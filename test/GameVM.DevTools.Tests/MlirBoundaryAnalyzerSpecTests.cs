using System.Collections.Immutable;
using System.Reflection;
using GameVM.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;

namespace GameVM.DevTools.Tests;

/// <summary>
/// Executable spec amendment for issue #86, "MLIR has its own types": the
/// Roslyn analyzer that guards MLIR intent while the type split is
/// implemented and after it lands.
///
/// MLIR must represent only source-level operations and data. It must not
/// delve into low-level concerns, and the LLIR kinds it borrows today must
/// not simply be copied into a second enum. The analyzer is the secondary
/// guard for that intent, delivered in the same slice as the type split.
/// It is loaded by name here so this spec compiles before the analyzer
/// exists and fails at assertions, like MlirOwnTypesSpecTests.
///
/// Definitions the analyzer implements:
/// - The analyzer type is GameVM.Analyzers.MlirBoundaryAnalyzer, reporting
///   one diagnostic, GVM007, at Error severity, enabled by default.
///   Identification is by fully qualified name because GameVM.Analyzers
///   cannot reference GameVM.Compiler.Core (Core loads the analyzers).
/// - "MLIR code" is a type in GameVM.Compiler.Optimizers.MidLevel (or a
///   sub-namespace), or a type whose name contains "Mlir" or "MidLevel"
///   (HlirTreeToMlirTransformer, DefaultMidLevelOptimizer, and
///   MlirInstructionKind itself are the current instances).
/// - The lowering boundary is a type named *MidToLowLevelTransformer in a
///   GameVM.Compiler.Backend.* namespace (today
///   GameVM.Compiler.Backend.Atari2600.MidToLowLevelTransformer). It is
///   the one place that may see both vocabularies. LLIR-side code such as
///   GameVM.Compiler.Optimizers.LowLevel is not MLIR code and is not
///   restricted by this analyzer.
/// - "LLIR types" are types named Llir* in GameVM.Compiler.Core.IR (today
///   LlirInstructionKind, declared in IR/Enums under namespace
///   GameVM.Compiler.Core.IR).
///
/// Rules, all reported as GVM007 with a message naming the rule broken:
/// 1. MLIR code may not reference LLIR types. The lowering boundary may.
/// 2. MLIR code may not cast between the MLIR and LLIR kind enums, directly
///    or through byte. Encoding MLIR's own kind to its storage byte, and
///    decoding a stored byte back to MlirInstructionKind, remain allowed:
///    the InstList kind byte is MLIR's own encoding, not a conversion
///    between vocabularies.
/// 3. MlirInstructionKind member names may not use low-level vocabulary.
///    A member name is split into PascalCase words; a word equal to
///    Register, Flag, Carry, Opcode, Accumulator, Transition, Bcs, Cmp,
///    Sub, or Load is forbidden. Word matching keeps Subtract legal while
///    Sub is not.
///
/// The analyzer must be wired as a build-time analyzer into the projects
/// that contain MLIR code: GameVM.Compiler.Core (already wired) and
/// GameVM.Compiler.Optimizers.MidLevel.
/// </summary>
[TestFixture]
public class MlirBoundaryAnalyzerSpecTests
{
    private const string KindStubs = """
        namespace GameVM.Compiler.Core.IR
        {
            public enum MlirInstructionKind : byte { Unknown = 0, Add = 1 }
            public enum LlirInstructionKind : byte { Unknown = 0, Add = 1 }
        }
        """;

    private const string LlirStubOnly = """
        namespace GameVM.Compiler.Core.IR
        {
            public enum LlirInstructionKind : byte { Unknown = 0, Add = 1 }
        }
        """;

    [Test]
    public void AnalyzerReportsGvm007AsErrorEnabledByDefault()
    {
        DiagnosticAnalyzer analyzer = LoadAnalyzer();

        Assert.That(analyzer.SupportedDiagnostics, Has.Length.EqualTo(1),
            "the MLIR boundary analyzer reports exactly one diagnostic");
        DiagnosticDescriptor descriptor = analyzer.SupportedDiagnostics[0];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(descriptor.Id, Is.EqualTo("GVM007"));
            Assert.That(descriptor.DefaultSeverity, Is.EqualTo(DiagnosticSeverity.Error),
                "borrowing LLIR vocabulary in MLIR code is a build error, not a warning");
            Assert.That(descriptor.IsEnabledByDefault, Is.True);
        }
    }

    [Test]
    public async Task MlirTransformerReferencingLlirKindIsFlagged()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Core.IR.Transformers
            {
                using GameVM.Compiler.Core.IR;
                public sealed class HlirTreeToMlirTransformer
                {
                    public LlirInstructionKind Borrowed() => LlirInstructionKind.Add;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "MLIR code referencing an LLIR type must be flagged");
        Assert.That(Gvm007(diagnostics)[0].GetMessage(), Does.Contain("LLIR"),
            "the message must name the LLIR reference rule");
    }

    [Test]
    public async Task MidLevelOptimizerReferencingLlirKindIsFlagged()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Optimizers.MidLevel
            {
                using GameVM.Compiler.Core.IR;
                public sealed class DefaultMidLevelOptimizer
                {
                    public LlirInstructionKind Borrowed() => LlirInstructionKind.Add;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "mid-level optimizer code referencing an LLIR type must be flagged");
    }

    [Test]
    public async Task AliasToLlirKindInMlirCodeIsFlagged()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Core.IR.Transformers
            {
                using Kind = GameVM.Compiler.Core.IR.LlirInstructionKind;
                public sealed class HlirTreeToMlirTransformer
                {
                    public byte Borrowed() => (byte)Kind.Add;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "an alias does not launder an LLIR type into MLIR code; the guard resolves the alias");
    }

    [Test]
    public async Task StaticImportOfLlirKindMembersInMlirCodeIsFlagged()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Optimizers.MidLevel
            {
                using static GameVM.Compiler.Core.IR.LlirInstructionKind;
                public sealed class DefaultMidLevelOptimizer
                {
                    public byte Borrowed() => (byte)Add;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "a bare LLIR kind member brought in by a static import is still LLIR vocabulary in MLIR code");
    }

    [Test]
    public async Task AliasToLlirKindAtLoweringBoundaryIsAllowed()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Backend.Atari2600
            {
                using Kind = GameVM.Compiler.Core.IR.LlirInstructionKind;
                using GameVM.Compiler.Core.IR;
                public sealed class MidToLowLevelTransformer
                {
                    public Kind Lower(MlirInstructionKind kind) =>
                        (Kind)(byte)kind;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "the lowering boundary may alias the LLIR kind enum; it is where both vocabularies meet");
    }

    [Test]
    public async Task CastFromMlirKindToLlirKindThroughByteIsFlagged()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Core.IR.Transformers
            {
                using GameVM.Compiler.Core.IR;
                public sealed class HlirTreeToMlirTransformer
                {
                    public LlirInstructionKind Convert() =>
                        (LlirInstructionKind)(byte)MlirInstructionKind.Add;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "casting between the kind enums through byte must be flagged");
        Assert.That(
            Gvm007(diagnostics).Select(d => d.GetMessage()),
            Has.Some.Contains("cast").IgnoreCase.Or.Contains("convert").IgnoreCase,
            "the message must name the cast rule");
    }

    [Test]
    public async Task CastFromLlirKindToMlirKindThroughByteIsFlagged()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Optimizers.MidLevel
            {
                using GameVM.Compiler.Core.IR;
                public sealed class DefaultMidLevelOptimizer
                {
                    public MlirInstructionKind Convert() =>
                        (MlirInstructionKind)(byte)LlirInstructionKind.Add;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Not.Empty,
            "casting between the kind enums through byte must be flagged in either direction");
        Assert.That(
            Gvm007(diagnostics).Select(d => d.GetMessage()),
            Has.Some.Contains("cast").IgnoreCase.Or.Contains("convert").IgnoreCase,
            "the message must name the cast rule");
    }

    [Test]
    public async Task LowLevelVocabularyInMlirKindNamesIsFlaggedPerMember()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(LlirStubOnly + """
            namespace GameVM.Compiler.Core.IR
            {
                public enum MlirInstructionKind : byte
                {
                    Unknown = 0,
                    Load = 1,
                    Transition = 2,
                    Bcs = 3,
                    CarryBranch = 4,
                    RegisterMove = 5,
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Has.Length.GreaterThanOrEqualTo(5),
            "each low-level MLIR kind name (Load, Transition, Bcs, CarryBranch, RegisterMove) must be flagged");
    }

    [Test]
    public async Task LoweringBoundaryMayReferenceAndCastBetweenBothVocabularies()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Backend.Atari2600
            {
                using GameVM.Compiler.Core.IR;
                public sealed class MidToLowLevelTransformer
                {
                    public LlirInstructionKind Lower(MlirInstructionKind kind) =>
                        (LlirInstructionKind)(byte)kind;
                    public MlirInstructionKind Raise(LlirInstructionKind kind) =>
                        (MlirInstructionKind)(byte)kind;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "the MLIR-to-LLIR lowering boundary is the one place both vocabularies may meet");
    }

    [Test]
    public async Task SemanticMlirKindNamesAreAllowed()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(LlirStubOnly + """
            namespace GameVM.Compiler.Core.IR
            {
                public enum MlirInstructionKind : byte
                {
                    Unknown = 0,
                    Nop = 1,
                    Add = 2,
                    Subtract = 3,
                    Multiply = 4,
                    BitwiseAnd = 5,
                    Compare = 6,
                    Constant = 7,
                    BranchOnEqual = 8,
                    BranchOnGreaterOrEqual = 9,
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "semantic kind names are allowed; Subtract must not trip the forbidden word Sub");
    }

    [Test]
    public async Task EncodingAndDecodingMlirsOwnKindByteIsAllowed()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Core.IR.Transformers
            {
                using GameVM.Compiler.Core.IR;
                public sealed class HlirTreeToMlirTransformer
                {
                    public byte Encode() => (byte)MlirInstructionKind.Add;
                    public MlirInstructionKind Decode(byte kindByte) =>
                        (MlirInstructionKind)kindByte;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "MLIR's own kind-byte storage encoding is not a conversion between vocabularies");
    }

    [Test]
    public async Task LowLevelCodeReferencingLlirKindIsAllowed()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(KindStubs + """
            namespace GameVM.Compiler.Optimizers.LowLevel
            {
                using GameVM.Compiler.Core.IR;
                public sealed class DefaultLowLevelOptimizer
                {
                    public LlirInstructionKind Own() => LlirInstructionKind.Add;
                }
            }
            """);

        Assert.That(Gvm007(diagnostics), Is.Empty,
            "LLIR-side code using LLIR types is outside this analyzer's scope");
    }

    [Test]
    public void AnalyzerIsWiredIntoProjectsContainingMlirCode()
    {
        string repoRoot = FindRepoRoot();
        string[] projects =
        {
            "src/GameVM.Compiler.Core/GameVM.Compiler.Core.csproj",
            "src/GameVM.Compiler.Optimizers.MidLevel/GameVM.Compiler.Optimizers.MidLevel.csproj",
        };

        foreach (string project in projects)
        {
            string text = File.ReadAllText(Path.Combine(repoRoot, project));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(text, Does.Contain("GameVM.Analyzers"),
                    $"{project} must reference the analyzers project");
                Assert.That(text, Does.Contain("OutputItemType=\"Analyzer\""),
                    $"{project} must load GameVM.Analyzers as a build-time analyzer");
            }
        }
    }

    private static DiagnosticAnalyzer LoadAnalyzer()
    {
        Assembly analyzers = typeof(BlockIdUsageAnalyzer).Assembly;
        Type? analyzerType = analyzers.GetType("GameVM.Analyzers.MlirBoundaryAnalyzer");
        Assert.That(analyzerType, Is.Not.Null,
            "GameVM.Analyzers.MlirBoundaryAnalyzer must exist as the secondary guard for MLIR intent");
        return (DiagnosticAnalyzer)Activator.CreateInstance(analyzerType!)!;
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        DiagnosticAnalyzer analyzer = LoadAnalyzer();

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToImmutableArray();
        CSharpCompilation compilation = CSharpCompilation.Create(
            "MlirBoundaryAnalyzerSpecSnippet",
            new[] { tree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        ImmutableArray<Diagnostic> compileErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        Assert.That(compileErrors, Is.Empty,
            "spec snippet must compile so analyzer diagnostics are meaningful: " +
            string.Join("; ", compileErrors.Select(d => d.GetMessage())));

        CompilationWithAnalyzers withAnalyzers =
            compilation.WithAnalyzers(ImmutableArray.Create(analyzer));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    private static ImmutableArray<Diagnostic> Gvm007(ImmutableArray<Diagnostic> diagnostics) =>
        diagnostics.Where(d => d.Id == "GVM007").ToImmutableArray();

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "GameVM.sln")))
        {
            directory = directory.Parent;
        }

        Assert.That(directory, Is.Not.Null, "test must run inside the GameVM repository");
        return directory!.FullName;
    }
}
