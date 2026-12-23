using InsightaAI.Agent.Storage.Usage;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Tests.Usage;

public class UsageBucketBoundaryTests
{
    [Theory]
    [InlineData("15min")]
    [InlineData("1h")]
    [InlineData("1d")]
    [InlineData("1w")]
    [InlineData("1mo")]
    public async Task Closed_End_Includes_Boundary_Without_Rounding_Previous_Tick(string bucket)
    {
        // 2024-04-01 是周一，也是月初。所有粒度在同一瞬间跨桶。
        var end = new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc);
        var start = end.AddTicks(-1);
        using var db = new TempUsageDatabase();
        for (var i = -1; i <= 1; i++)
        {
            await db.Store.AppendAsync(TokenUsageRecord.FromTurn("s", null, "p/m",
                new TokenUsage { InputTokens = i + 2 }, 1, 20, true, end.AddTicks(i)));
        }

        var plain = await db.Store.SummaryAsync(start, end);
        var grouped = await db.Store.SummaryAsync(start, end, bucket);
        Assert.Equal(3, plain.Totals.InputTokens);
        Assert.Equal(plain.Totals, grouped.Totals);
        Assert.Collection(grouped.Series!,
            first => Assert.Equal(new TokenUsageBucket(start, end, 1, 0, 0, 1, 1), first),
            last => Assert.Equal(new TokenUsageBucket(end, end, 2, 0, 0, 1, 1), last));

        var instant = await db.Store.SummaryAsync(end, end, bucket);
        Assert.Equal(2, Assert.Single(instant.Series!).InputTokens);
    }

    [Theory]
    [InlineData("15min", 96)]
    [InlineData("1h", 24)]
    [InlineData("1d", 1)]
    [InlineData("1w", 1)]
    [InlineData("1mo", 1)]
    public async Task Full_Day_Ends_At_Last_Tick_Without_Extra_Empty_Bucket(string bucket, int count)
    {
        using var db = new TempUsageDatabase();
        var start = new DateTime(2024, 3, 31, 0, 0, 0, DateTimeKind.Utc);
        var end = start.AddDays(1).AddTicks(-1);
        var result = await db.Store.SummaryAsync(start, end, bucket);
        Assert.Equal(count, result.Series!.Count);
        Assert.Equal(start, result.Series[0].From);
        Assert.Equal(end, result.Series[^1].To);
    }
}
