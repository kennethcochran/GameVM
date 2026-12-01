// Regression test for the shared-ROM-path race (issue #82 spec, first CI run):
// MameRunner used to write every ROM to the same fixed path, so a long MAME
// run (a program that never halts holds its ROM open for the 60-second
// timeout) made every parallel scenario starting in that window fail with
// a file-sharing violation. Each run now gets its own path.
using GameVM.Compiler.Specs.Support;
using NUnit.Framework;

namespace GameVM.Compiler.Specs;

[TestFixture]
public class MameRunnerTests
{
    [Test]
    public void UniqueRomPath_TwoCalls_ReturnDifferentPaths()
    {
        var dir = Path.Combine(Path.GetTempPath(), "gamevm-mame-runner-test");
        var first = MameRunner.UniqueRomPath(dir);
        var second = MameRunner.UniqueRomPath(dir);

        Assert.That(first, Is.Not.EqualTo(second));
        Assert.That(Path.GetDirectoryName(first), Is.EqualTo(dir));
        Assert.That(Path.GetExtension(first), Is.EqualTo(".bin"));
    }
}
