using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Sessions;

namespace InsightaAI.Agent.Cli.Tests;

public class SessionWorkDirTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _originalCwd;

    public SessionWorkDirTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "insighta-test-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_tempDir);
        _originalCwd = Directory.GetCurrentDirectory();
    }

    public void Dispose()
    {
        Directory.SetCurrentDirectory(_originalCwd);
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void TryRestore_ShouldSetCurrentDirectory_WhenWorkDirExists()
    {
        var restored = SessionWorkDir.TryRestore(_tempDir);

        Assert.True(restored);
        Assert.Equal(Path.GetFullPath(_tempDir), Directory.GetCurrentDirectory());
    }

    [Fact]
    public void TryRestore_ShouldAcceptTrailingSeparator()
    {
        var restored = SessionWorkDir.TryRestore(_tempDir + Path.DirectorySeparatorChar);

        Assert.True(restored);
        Assert.Equal(Path.GetFullPath(_tempDir), Directory.GetCurrentDirectory());
    }

    [Fact]
    public void TryRestore_ShouldKeepCwd_WhenWorkDirMissing()
    {
        var missing = Path.Combine(_tempDir, "nope");

        var restored = SessionWorkDir.TryRestore(missing);

        Assert.False(restored);
        Assert.Equal(_originalCwd, Directory.GetCurrentDirectory());
    }

    [Fact]
    public void TryRestore_ShouldKeepCwd_WhenWorkDirIsNullOrBlank()
    {
        Assert.False(SessionWorkDir.TryRestore(null));
        Assert.False(SessionWorkDir.TryRestore("  "));
        Assert.Equal(_originalCwd, Directory.GetCurrentDirectory());
    }
}
