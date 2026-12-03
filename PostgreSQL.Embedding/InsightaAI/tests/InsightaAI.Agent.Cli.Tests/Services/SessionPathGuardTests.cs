using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Sessions;

namespace InsightaAI.Agent.Cli.Tests.Services;

public sealed class SessionPathGuardTests
{
    [Theory]
    [InlineData("4e2b94ad80214b6491a7c0f3d2e81a05")]
    [InlineData("session-42")]
    [InlineData("ABCDEF0123")]
    public void IsSafeSegment_AcceptsControlledIds(string sessionId) =>
        Assert.True(SessionPathGuard.IsSafeSegment(sessionId));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("../..")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("with_underscore")]
    [InlineData("with space")]
    [InlineData("with.dot")]
    [InlineData("CON")]
    [InlineData("con")]
    [InlineData("Nul")]
    [InlineData("COM1")]
    [InlineData("lpt9")]
    public void IsSafeSegment_RejectsTraversalAndReservedNames(string? sessionId) =>
        Assert.False(SessionPathGuard.IsSafeSegment(sessionId));
}
