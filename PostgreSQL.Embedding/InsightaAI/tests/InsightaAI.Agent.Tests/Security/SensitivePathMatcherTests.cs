using InsightaAI.Agent.Security;

namespace InsightaAI.Agent.Tests;

public sealed class SensitivePathMatcherTests
{
    [Theory]
    [InlineData("**/.env", "D:\\proj\\api\\.env")]
    [InlineData("**/.env", "D:/proj/api/.env")]
    [InlineData("**/.env", "D:\\PROJ\\.Env")]
    [InlineData("**/.env", ".env")]
    [InlineData("**/.env", "C:\\safe\\..\\proj\\.env")]
    [InlineData("**/.ssh/**", "C:\\Users\\x\\.ssh\\id_rsa")]
    [InlineData("**/.ssh/**", "C:\\Users\\x\\.ssh")]
    [InlineData("**/.ssh/**", "C:\\Users\\x\\.SSH\\keys")]
    [InlineData("~/.insighta/config.json", "~/.insighta/config.json")]
    [InlineData("C:\\secret\\*", "C:\\secret\\keys")]
    [InlineData(".env", "D:\\proj\\api\\.env")]
    [InlineData("sub/creds.json", "D:\\proj\\sub\\creds.json")]
    public void Matches_Declared_Sensitive_Locations(string pattern, string target)
    {
        Assert.True(SensitivePathMatcher.Matches(pattern, target));
    }

    [Theory]
    [InlineData("**/.env", "D:\\proj\\.env.example")]
    [InlineData("**/.env", "D:\\proj\\env")]
    [InlineData("C:\\secret\\*", "C:\\secret\\keys\\sub\\deep")]
    [InlineData("**/.ssh/**", "C:\\Users\\x\\.sshx\\id_rsa")]
    [InlineData("~/.insighta/config.json", "~/.insighta/other.json")]
    [InlineData("~/.insighta/config.json", "~\\.insighta\\config.json.bak")]
    public void Does_Not_Match_Lookalike_Non_Sensitive_Locations(string pattern, string target)
    {
        Assert.False(SensitivePathMatcher.Matches(pattern, target));
    }

    [Fact]
    public void Handles_Empty_Or_Whitespace_Inputs()
    {
        Assert.False(SensitivePathMatcher.Matches("", "D:\\proj\\.env"));
        Assert.False(SensitivePathMatcher.Matches("**/.env", "  "));
        Assert.False(SensitivePathMatcher.Matches("**/.env", ""));
    }

    [Fact]
    public void Matches_Home_Shortcut_Pattern_Against_Absolute_Target()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var target = Path.Combine(home, ".insighta", "config.json");

        Assert.True(SensitivePathMatcher.Matches("~/.insighta/config.json", target));
    }
}
