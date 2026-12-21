using NUnit.Framework;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GameVM.DevTools.Tests;

// Spec for issue #108: Greptile is a permanent reviewer, configured in the repo.
// These tests assert the configuration outcomes; they fail until .greptile/ lands.
public class GreptileConfigTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "GameVM.sln")))
            dir = dir.Parent;
        Assert.That(dir, Is.Not.Null, "repo root (GameVM.sln) not found above test output");
        return dir!.FullName;
    }

    private static JsonElement ReadJson(string relativePath)
    {
        var path = Path.Combine(RepoRoot(), relativePath);
        Assert.That(File.Exists(path), Is.True, $"{relativePath} must exist");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        return doc.RootElement.Clone();
    }

    private static bool GlobMatches(string pattern, string path)
    {
        var regex = "^" + Regex.Escape(pattern)
            .Replace(@"\*\*", ".*")
            .Replace(@"\*", "[^/]*") + "$";
        return Regex.IsMatch(path, regex);
    }

    [Test]
    public void Config_ExistsWithStrictness2AndReviewOnOpenAndPush()
    {
        var config = ReadJson(".greptile/config.json");
        Assert.That(config.GetProperty("strictness").GetInt32(), Is.EqualTo(2));
        var autoReview = config.GetProperty("autoReview");
        Assert.That(autoReview.ValueKind, Is.Not.EqualTo(JsonValueKind.False),
            "autoReview must be enabled so new PRs and pushes are reviewed");
    }

    [Test]
    public void Config_AutoApproveCleanOnlyWithHighRiskCeilingAndPathFilters()
    {
        var config = ReadJson(".greptile/config.json");
        var autoApprove = config.GetProperty("autoApprove");
        Assert.That(autoApprove.GetProperty("enabled").GetBoolean(), Is.True);
        var ceiling = autoApprove.EnumerateObject()
            .FirstOrDefault(p => p.Name.Contains("risk", StringComparison.OrdinalIgnoreCase));
        Assert.That(ceiling.Value.ValueKind, Is.Not.EqualTo(JsonValueKind.Undefined),
            "autoApprove must carry an explicit risk ceiling, never uncapped");
        Assert.That(ceiling.Value.ToString(), Does.Contain("HIGH").IgnoreCase);
        var excludePaths = autoApprove.GetProperty("excludePaths")
            .EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.That(excludePaths, Does.Contain(".github/**"));
        Assert.That(excludePaths, Does.Contain(".greptile/**"));
        Assert.That(excludePaths, Does.Contain(".coderabbit.yaml"));
    }

    [Test]
    public void Config_IgnorePatternsExcludeGeneratedCodeButNotHandWrittenSrc()
    {
        var config = ReadJson(".greptile/config.json");
        var patterns = config.GetProperty("ignorePatterns")
            .EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.That(patterns, Is.Not.Empty, "generated code must be excluded from review");
        foreach (var pattern in patterns)
        {
            Assert.That(GlobMatches(pattern, "src/GameVM.Compiler.Core/Program.cs"), Is.False,
                $"ignore pattern '{pattern}' must not exempt hand-written src/ code");
        }
    }

    [Test]
    public void Rules_CarryHouseRulesAndAdrExemption()
    {
        var path = Path.Combine(RepoRoot(), ".greptile/rules.md");
        Assert.That(File.Exists(path), Is.True, ".greptile/rules.md must exist");
        var rules = File.ReadAllText(path);
        Assert.That(rules, Does.Contain("silent miscompilation").IgnoreCase);
        Assert.That(rules, Does.Contain("docs/adr").IgnoreCase,
            "ADR exemption must mirror .coderabbit.yaml");
    }

    [Test]
    public void Files_PointReviewerAtAgentsGlossaryAndAdrs()
    {
        var files = ReadJson(".greptile/files.json");
        var text = files.ToString();
        Assert.That(text, Does.Contain("AGENTS.md"));
        Assert.That(text, Does.Contain("docs/adr"));
    }
}
