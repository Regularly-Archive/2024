using InsightaAI.Agent.Common;
using InsightaAI.Agent.Storage;

namespace InsightaAI.Agent.Tests.Storage;

public class PathNormalizerTests
{
    [Fact]
    public void Normalize_ShouldRemoveTrailingSeparators()
    {
        var root = Path.GetPathRoot(Path.GetFullPath(".")) ?? "/";
        var expected = Path.Combine(root, "work", "proj");

        Assert.Equal(expected, PathNormalizer.Normalize(expected + Path.DirectorySeparatorChar));
        Assert.Equal(expected, PathNormalizer.Normalize(expected + Path.AltDirectorySeparatorChar));
    }

    [Fact]
    public void Normalize_ShouldStripWindowsExtendedPrefix()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.Equal(@"D:\work\proj", PathNormalizer.Normalize(@"\\?\D:\work\proj\"));
    }

    [Fact]
    public void Matches_ShouldIgnoreCase_OnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(PathNormalizer.Matches(@"D:\Work\Foo", @"d:\work\foo"));
    }

    [Fact]
    public void Matches_ShouldTreatMixedSeparatorsAsEqual_OnWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        Assert.True(PathNormalizer.Matches(@"D:\work\foo", @"D:/work/foo"));
    }

    [Fact]
    public void Matches_ShouldReturnFalse_WhenEitherSideIsMissing()
    {
        Assert.False(PathNormalizer.Matches(null, @"D:\work"));
        Assert.False(PathNormalizer.Matches(@"D:\work", ""));
        Assert.False(PathNormalizer.Matches(" ", @"D:\work"));
    }
}
