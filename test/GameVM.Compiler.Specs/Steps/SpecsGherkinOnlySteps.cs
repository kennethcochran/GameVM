using System.Collections.Immutable;
using System.Reflection;
using GameVM.Analyzers;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using Reqnroll;

namespace GameVM.Compiler.Specs.Steps;

[Binding]
public class SpecsGherkinOnlySteps
{
    private string _source = string.Empty;
    private ImmutableArray<Diagnostic> _diagnostics = ImmutableArray<Diagnostic>.Empty;

    [Given(@"a hand-written NUnit test method in the Specs project")]
    public void GivenAHandWrittenNUnitTestMethodInTheSpecsProject()
    {
        // The attribute name is assembled so this step file does not itself
        // read as a hand-written test in Specs.
        string testAttribute = "[" + "Test]";
        _source = $$"""
            namespace NUnit.Framework
            {
                using System;
                [AttributeUsage(AttributeTargets.Class)] public sealed class TestFixtureAttribute : Attribute { }
                [AttributeUsage(AttributeTargets.Method)] public sealed class TestAttribute : Attribute { }
            }
            namespace GameVM.Compiler.Specs
            {
                using NUnit.Framework;
                [TestFixture]
                public class HandWrittenTests
                {
                    {{testAttribute}}
                    public void BareNUnitTest() { }
                }
            }
            """;
    }

    [When(@"the Specs project is analyzed")]
    public async Task WhenTheSpecsProjectIsAnalyzed()
    {
        Assembly analyzers = typeof(BlockIdUsageAnalyzer).Assembly;
        Type? analyzerType = analyzers.GetType("GameVM.Analyzers.SpecsGherkinOnlyAnalyzer");
        Assert.That(analyzerType, Is.Not.Null,
            "GameVM.Analyzers.SpecsGherkinOnlyAnalyzer must exist to drive Specs to Gherkin-only");
        var analyzer = (DiagnosticAnalyzer)Activator.CreateInstance(analyzerType!)!;

        SyntaxTree tree = CSharpSyntaxTree.ParseText(_source, path: "HandWrittenTests.cs");
        ImmutableArray<MetadataReference> references =
            ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToImmutableArray();
        CSharpCompilation compilation = CSharpCompilation.Create(
            "GameVM.Compiler.Specs",
            new[] { tree },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        ImmutableArray<Diagnostic> compileErrors = compilation.GetDiagnostics()
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .ToImmutableArray();
        Assert.That(compileErrors, Is.Empty,
            "the hand-written test snippet must compile so analyzer diagnostics are meaningful: " +
            string.Join("; ", compileErrors.Select(d => d.GetMessage())));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers(
            ImmutableArray.Create(analyzer));
        _diagnostics = await withAnalyzers.GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    [Then(@"the analysis fails with error GVM008 naming the method")]
    public void ThenTheAnalysisFailsWithErrorGvm008NamingTheMethod()
    {
        Diagnostic[] violations = Violations();
        Assert.That(violations, Has.Length.EqualTo(1),
            "one hand-written test method produces exactly one GVM008");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(violations[0].Severity, Is.EqualTo(DiagnosticSeverity.Error),
                "a hand-written NUnit test in Specs is a build error, not a warning");
            Assert.That(violations[0].GetMessage(), Does.Contain("BareNUnitTest"),
                "the error names the violating method");
        }
    }

    [Then(@"the error tells me to write a scenario or relocate the test to a component unit-test project")]
    public void ThenTheErrorTellsMeToWriteAScenarioOrRelocateTheTest()
    {
        string message = Violations()[0].GetMessage();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(message, Does.Contain("Do:"),
                "the message itself states what to do");
            Assert.That(message, Does.Contain(".feature"),
                "the do half names the Reqnroll .feature scenario route");
            Assert.That(message, Does.Contain("unit-test project"),
                "the do half names relocating to a component unit-test project");
        }
    }

    [Then(@"the error tells me not to suppress it or add a baseline entry")]
    public void ThenTheErrorTellsMeNotToSuppressItOrAddABaselineEntry()
    {
        string message = Violations()[0].GetMessage();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(message, Does.Contain("Do not:"),
                "the message itself states what not to do");
            Assert.That(message, Does.Contain("suppress"),
                "the do-not half forbids suppressing the diagnostic");
            Assert.That(message, Does.Contain("baseline entry"),
                "the do-not half forbids adding a baseline entry");
        }
    }

    private Diagnostic[] Violations() =>
        _diagnostics.Where(d => d.Id == "GVM008").ToArray();
}
