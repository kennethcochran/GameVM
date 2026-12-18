using GameVM.Analyzers;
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
}
