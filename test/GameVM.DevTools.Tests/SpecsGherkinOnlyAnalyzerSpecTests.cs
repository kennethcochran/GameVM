using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using GameVM.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;

namespace GameVM.DevTools.Tests;

/// <summary>
/// Executable spec for issue #112, "Specs project is Gherkin-only: analyzer
/// drives conversion and relocation".
///
/// Definitions the implementation must satisfy:
/// - The analyzer type is GameVM.Analyzers.SpecsGherkinOnlyAnalyzer,
///   reporting one diagnostic, GVM008 (the next GVM number), at Error
///   severity, enabled by default. It is loaded by name here so this spec
///   compiles before the analyzer exists and fails at assertions.
/// - Scope is the Specs project, identified by compilation assembly name
///   "GameVM.Compiler.Specs". Other assemblies are never flagged: granular
///   NUnit tests belong in component unit-test projects.
/// - A violation is a hand-written NUnit test method ([Test], [TestCase],
///   or [TestCaseSource]) in that assembly. One diagnostic per violating
///   method, naming the method. Step definitions ([Binding] classes and
///   their hooks/steps), support/harness code with no test attributes, and
///   Reqnroll-generated code (a .feature.cs tree, or a tree carrying an
///   auto-generated header) do not fire.
/// - The message carries both halves, generalized: what to do (a Reqnroll
///   .feature scenario for end-to-end behavior, or relocate byte/register
///   pins and granular tests to the related component's unit-test project)
///   and what not to do (hand-write NUnit in Specs, suppress the diagnostic
///   or add a baseline entry, move the test to another Specs file). It
///   mentions no violation count, baseline size, or issue number.
/// - Baseline: an AdditionalFile named SpecsGherkinOnlyBaseline.txt in the
///   Specs project, one entry per line as
///   "Fully.Qualified.Type.Method | correction". An entry suppresses
///   exactly that method. An entry naming no current violation is stale
///   and itself reports GVM008 (the ratchet: entries are removed as
///   violations are corrected, never left to mask a new one). Duplicate
///   entries and entries without a correction also report GVM008 and
///   suppress nothing. Blank lines and lines starting with # are ignored.
/// - Ordering and end state: the analyzer and its named baseline land
///   before any Specs test is converted or relocated; the baseline then
///   burns to zero, its entries are removed, and Specs contains no
///   hand-written NUnit test methods. Relocated tests exist by name in
///   their destination component projects (accounted below); converted
///   behaviors exist as Reqnroll scenarios asserting observable behavior.
/// </summary>
[TestFixture]
public class SpecsGherkinOnlyAnalyzerSpecTests
{
    private const string AttributeStubs = """
        namespace NUnit.Framework
        {
            using System;
            [AttributeUsage(AttributeTargets.Class)] public sealed class TestFixtureAttribute : Attribute { }
            [AttributeUsage(AttributeTargets.Method)] public sealed class TestAttribute : Attribute { }
            [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
            public sealed class TestCaseAttribute : Attribute { public TestCaseAttribute(params object[] args) { } }
            [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
            public sealed class TestCaseSourceAttribute : Attribute { public TestCaseSourceAttribute(string name) { } }
        }
        namespace Reqnroll
        {
            using System;
            [AttributeUsage(AttributeTargets.Class)] public sealed class BindingAttribute : Attribute { }
            [AttributeUsage(AttributeTargets.Method)] public sealed class BeforeScenarioAttribute : Attribute { }
            [AttributeUsage(AttributeTargets.Method)] public sealed class GivenAttribute : Attribute
            { public GivenAttribute(string pattern) { } }
        }
        """;

    private const string HandWrittenTest = AttributeStubs + """
        namespace GameVM.Compiler.Specs
        {
            using NUnit.Framework;
            [TestFixture]
            public class HandWrittenTests
            {
                [Test]
                public void BareNUnitTest() { }
            }
        }
        """;

    [Test]
    public void AnalyzerReportsGvm008AsErrorEnabledByDefaultWithGeneralizedDoAndDoNotMessage()
    {
        DiagnosticAnalyzer analyzer = LoadAnalyzer();

        Assert.That(analyzer.SupportedDiagnostics, Has.Length.EqualTo(1),
            "the Specs Gherkin-only analyzer reports exactly one diagnostic");
        DiagnosticDescriptor descriptor = analyzer.SupportedDiagnostics[0];
        string message = descriptor.MessageFormat.ToString();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(descriptor.Id, Is.EqualTo("GVM008"));
            Assert.That(descriptor.DefaultSeverity, Is.EqualTo(DiagnosticSeverity.Error),
                "a hand-written NUnit test in Specs is a build error, not a warning");
            Assert.That(descriptor.IsEnabledByDefault, Is.True);
            Assert.That(message, Does.Contain("Do:"),
                "the message itself states what to do");
            Assert.That(message, Does.Contain(".feature"),
                "the do half names the Reqnroll .feature scenario route");
            Assert.That(message, Does.Contain("unit-test project"),
                "the do half names relocating pins/granular tests to a component unit-test project");
            Assert.That(message, Does.Contain("Do not:"),
                "the message itself states what not to do");
            Assert.That(message, Does.Contain("suppress"),
                "the do-not half forbids suppressing the diagnostic");
            Assert.That(message, Does.Contain("baseline entry"),
                "the do-not half forbids adding a baseline entry");
            Assert.That(message, Does.Not.Contain("61").And.Not.Contain("64")
                .And.Not.Contain("112"),
                "the message is generalized: no violation count and no issue number");
        }
    }

    [Test]
    public async Task HandWrittenNUnitTestInSpecsIsFlaggedNamingTheMethod()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(HandWrittenTest);

        Assert.That(Gvm008(diagnostics), Has.Length.EqualTo(1),
            "one diagnostic per hand-written NUnit test method in Specs");
        Assert.That(Gvm008(diagnostics)[0].GetMessage(),
            Does.Contain("BareNUnitTest"),
            "the diagnostic names the violating test");
    }

    [Test]
    public async Task TestCaseAndTestCaseSourceMethodsInSpecsAreFlagged()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(AttributeStubs + """
            namespace GameVM.Compiler.Specs
            {
                using NUnit.Framework;
                [TestFixture]
                public class ParameterizedTests
                {
                    [TestCase(1)]
                    [TestCase(2)]
                    public void ByCase(int value) { }
                    [TestCaseSource("Cases")]
                    public void BySource(int value) { }
                }
            }
            """);

        Assert.That(Gvm008(diagnostics), Has.Length.EqualTo(2),
            "parameterized hand-written tests are violations once per method, not once per case");
    }

    [Test]
    public async Task StepDefinitionsInSpecsDoNotFire()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(AttributeStubs + """
            namespace GameVM.Compiler.Specs.Steps
            {
                using Reqnroll;
                [Binding]
                public class CompilationSteps
                {
                    [BeforeScenario]
                    public void Before() { }
                    [Given("a minimal Pascal program")]
                    public void GivenAMinimalProgram() { }
                }
            }
            """);

        Assert.That(Gvm008(diagnostics), Is.Empty,
            "step definitions are the Gherkin machinery, not bare tests");
    }

    [Test]
    public async Task SupportCodeInSpecsDoesNotFire()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(AttributeStubs + """
            namespace GameVM.Compiler.Specs.Support
            {
                public sealed class CompilerTestContext
                {
                    public string SourceCode { get; set; } = "";
                    public void Cleanup() { }
                }
            }
            """);

        Assert.That(Gvm008(diagnostics), Is.Empty,
            "support/harness code with no test attributes is not a test");
    }

    [Test]
    public async Task ReqnrollGeneratedFixtureInSpecsDoesNotFire()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            "// <auto-generated>\n" + AttributeStubs + """
            namespace GameVM.Compiler.Specs.Features
            {
                using NUnit.Framework;
                [TestFixture]
                public class CompilationFeature
                {
                    [Test]
                    public void ScenarioFromFeatureFile() { }
                }
            }
            """,
            path: "Features/Compilation.feature.cs");

        Assert.That(Gvm008(diagnostics), Is.Empty,
            "a fixture generated from a .feature file is exactly what Specs is for");
    }

    [Test]
    public async Task HandWrittenNUnitTestOutsideSpecsDoesNotFire()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            HandWrittenTest, assemblyName: "GameVM.Compiler.Pascal.Tests");

        Assert.That(Gvm008(diagnostics), Is.Empty,
            "granular NUnit tests in component unit-test projects are the destination, not a violation");
    }

    [Test]
    public async Task NamedBaselineEntrySuppressesExactlyThatMethod()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            HandWrittenTest,
            baseline: "GameVM.Compiler.Specs.HandWrittenTests.BareNUnitTest | convert to a Reqnroll scenario\n");

        Assert.That(Gvm008(diagnostics), Is.Empty,
            "a named baseline entry with its correction suppresses that one violation while it is being corrected");
    }

    [Test]
    public async Task BaselineEntryForAnotherMethodDoesNotSuppressANewViolation()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            HandWrittenTest,
            baseline: "GameVM.Compiler.Specs.HandWrittenTests.SomeOtherTest | relocate to the component unit-test project\n");

        Assert.That(Gvm008(diagnostics).Select(d => d.GetMessage()),
            Has.Some.Contains("BareNUnitTest"),
            "a violation not in the baseline fails: the baseline cannot grow by masking");
    }

    [Test]
    public async Task StaleBaselineEntryIsItselfFlagged()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            AttributeStubs + """
            namespace GameVM.Compiler.Specs.Support
            {
                public sealed class CompilerTestContext { }
            }
            """,
            baseline: "GameVM.Compiler.Specs.HandWrittenTests.BareNUnitTest | convert to a Reqnroll scenario\n");

        Assert.That(Gvm008(diagnostics), Is.Not.Empty,
            "an entry whose violation is gone must be removed, never left to mask a new one");
        Assert.That(Gvm008(diagnostics)[0].GetMessage(),
            Does.Contain("BareNUnitTest"),
            "the stale-entry diagnostic names the entry to remove");
    }

    [Test]
    public async Task DuplicateBaselineEntryIsFlaggedAndSuppressesNothing()
    {
        const string entry =
            "GameVM.Compiler.Specs.HandWrittenTests.BareNUnitTest | convert to a Reqnroll scenario\n";
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            HandWrittenTest, baseline: entry + entry);

        Assert.That(Gvm008(diagnostics), Is.Not.Empty,
            "a duplicated baseline entry is a baseline defect, not a suppression");
    }

    [Test]
    public async Task BaselineEntryWithoutACorrectionIsFlaggedAndSuppressesNothing()
    {
        ImmutableArray<Diagnostic> diagnostics = await AnalyzeAsync(
            HandWrittenTest,
            baseline: "GameVM.Compiler.Specs.HandWrittenTests.BareNUnitTest\n");

        Assert.That(Gvm008(diagnostics), Is.Not.Empty,
            "every baseline suppression is named with its correction; an unnamed reason suppresses nothing");
    }

    [Test]
    public void AnalyzerAndBaselineAreWiredIntoTheSpecsProject()
    {
        string repoRoot = FindRepoRoot();
        string project = File.ReadAllText(Path.Combine(
            repoRoot, "test/GameVM.Compiler.Specs/GameVM.Compiler.Specs.csproj"));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(project, Does.Contain("GameVM.Analyzers"),
                "the Specs project must reference the analyzers project");
            Assert.That(project, Does.Contain("OutputItemType=\"Analyzer\""),
                "the Specs project must load GameVM.Analyzers as a build-time analyzer");
            Assert.That(project, Does.Contain("SpecsGherkinOnlyBaseline.txt"),
                "the named baseline must reach the analyzer as an AdditionalFile");
        }
    }

    [Test]
    public void SpecsProjectContainsNoHandWrittenNUnitTestMethods()
    {
        string repoRoot = FindRepoRoot();
        string specsDir = Path.Combine(repoRoot, "test/GameVM.Compiler.Specs");
        string[] offenders = Directory
            .EnumerateFiles(specsDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                && !path.EndsWith(".feature.cs", StringComparison.Ordinal))
            .Where(path =>
            {
                string text = File.ReadAllText(path);
                return text.Contains("[Test]") || text.Contains("[TestCase")
                    || text.Contains("[TestCaseSource");
            })
            .Select(path => Path.GetRelativePath(repoRoot, path))
            .ToArray();

        Assert.That(offenders, Is.Empty,
            "end state: every Specs test is generated from a .feature file; " +
            "hand-written NUnit test methods remain in: " + string.Join(", ", offenders));
    }

    [Test]
    public void RelocatedTestsExistInTheirDestinationComponentProjects()
    {
        string repoRoot = FindRepoRoot();
        (string Project, string[] Methods)[] destinations =
        {
            ("test/GameVM.Compiler.Backend.Atari2600.Tests", new[]
            {
                "Compile_HelloWorld_StoresConstantToColubk",
                "Compile_NamedConstant_StoresItsValueToColubk",
                "Compile_TwoVariables_FirstStoresToFirstSlot",
                "Compile_TwoVariables_SecondStoresToSecondSlot",
                "Compile_ConstantAddition_EmitsFoldedConstant",
                "Compile_Addition_FirstOperandIsLoaded",
                "Compile_TiaRegisters_ColubkStore",
                "Compile_TiaRegisters_ColupfStore",
                "Compile_TiaRegisters_Colup0Store",
                "Compile_TiaRegisters_Colup1Store",
                "Compile_EmptyProgram_Emits4096ByteRom",
                "Compile_UnaryMinus_EmitsTwosComplementConstant",
                "Compile_BitwiseAnd_UsesAndInstruction",
                "Compile_BitwiseOr_UsesOraInstruction",
                "Compile_BitwiseNot_UsesEorInstruction",
                "Compile_AndAsCondition_UsesAndInstruction",
                "Compile_ValueAbove255_StoresLowThenHighByte",
                "Compile_ValueAbove255_ReadBackCopiesBothBytes",
                "Compile_AddAbove255_CarriesIntoHighByte",
                "Compile_CompareAbove255AgainstZero_ChecksBothBytes",
                "Compile_LessThanAbove255_ComparesHighByteFirst",
                "Compile_ArithmeticProgram_LoadsFirstConstant",
                "Compile_ComplexExpression_LoadsFirstConstant",
                "Compile_RepeatUntil_IncrementsWithImmediateAdd",
                "Compile_ZeroValue_LoadsZeroConstant",
                "Compile_CaseOf_ComparesSelectorAgainstFirstLabel",
                "Compile_FunctionCallInExpression_LoadsArgument",
                "Compile_EmptyProgramBug009_Emits4096ByteRom",
                "Compile_ProcedureProgram_EmitsBodyReachedByJsrEndingInRts",
                "Compile_FunctionProgram_EmitsBodyReachedByJsrEndingInRts",
                "SignedComparisonWithLongThenArmStaysWithinBranchRange",
            }),
            ("test/GameVM.Compiler.Pascal.Tests", new[]
            {
                "Compile_MixedCaseVariableProgram_StoresToOneSlot",
                "Compile_ProcedureLocalNamedAsHardwareRegister_WritesTheRegister",
                "Compile_ParameterNamedAsHardwareRegister_KeepsItsValueInRam",
                "Compile_FunctionNamedAsHardwareRegister_KeepsItsResultInRam",
            }),
            ("test/GameVM.Compiler.Core.Tests", new[]
            {
                "Compile_ProcedureProgram_MlirBranchesOverBodyAndFlagsCalleeReturn",
                "Compile_CallWithComputedArguments_CopiesEachArgumentBeforeNextRuns",
            }),
            ("test/GameVM.TestRunner.Tests", new[]
            {
                "UniqueRomPath_TwoCalls_ReturnDifferentPaths",
            }),
        };

        foreach ((string project, string[] methods) in destinations)
        {
            string allSource = string.Join("\n", Directory
                .EnumerateFiles(Path.Combine(repoRoot, project), "*.cs",
                    SearchOption.AllDirectories)
                .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
                .Select(File.ReadAllText));
            string[] missing = methods
                .Where(method => !allSource.Contains(method))
                .ToArray();
            Assert.That(missing, Is.Empty,
                $"{project} must hold the relocated tests; missing: " +
                string.Join(", ", missing));
        }
    }

    private static DiagnosticAnalyzer LoadAnalyzer()
    {
        Assembly analyzers = typeof(BlockIdUsageAnalyzer).Assembly;
        Type? analyzerType = analyzers.GetType("GameVM.Analyzers.SpecsGherkinOnlyAnalyzer");
        Assert.That(analyzerType, Is.Not.Null,
            "GameVM.Analyzers.SpecsGherkinOnlyAnalyzer must exist to drive Specs to Gherkin-only");
        return (DiagnosticAnalyzer)Activator.CreateInstance(analyzerType!)!;
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(
        string source,
        string assemblyName = "GameVM.Compiler.Specs",
        string path = "HandWrittenTests.cs",
        string? baseline = null)
    {
        DiagnosticAnalyzer analyzer = LoadAnalyzer();

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, path: path);
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToImmutableArray();
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            new[] { tree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        ImmutableArray<Diagnostic> compileErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        Assert.That(compileErrors, Is.Empty,
            "spec snippet must compile so analyzer diagnostics are meaningful: " +
            string.Join("; ", compileErrors.Select(d => d.GetMessage())));

        ImmutableArray<AdditionalText> additionalFiles = baseline is null
            ? ImmutableArray<AdditionalText>.Empty
            : ImmutableArray.Create<AdditionalText>(
                new BaselineText("SpecsGherkinOnlyBaseline.txt", baseline));
        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create(analyzer),
            new AnalyzerOptions(additionalFiles));
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    private static Diagnostic[] Gvm008(ImmutableArray<Diagnostic> diagnostics) =>
        diagnostics.Where(d => d.Id == "GVM008").ToArray();

    private static string FindRepoRoot()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GameVM.sln")))
        {
            dir = dir.Parent;
        }

        Assert.That(dir, Is.Not.Null, "repo root (GameVM.sln) must be findable from the test output");
        return dir!.FullName;
    }

    private sealed class BaselineText : AdditionalText
    {
        private readonly SourceText _text;

        public BaselineText(string path, string text)
        {
            Path = path;
            _text = SourceText.From(text, Encoding.UTF8);
        }

        public override string Path { get; }

        public override SourceText GetText(CancellationToken cancellationToken = default) => _text;
    }
}
