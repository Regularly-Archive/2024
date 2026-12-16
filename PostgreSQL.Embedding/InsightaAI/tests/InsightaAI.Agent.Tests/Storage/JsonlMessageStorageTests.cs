using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;

namespace InsightaAI.Agent.Tests.Storage;

/// <summary>
/// JsonlMessageStore 序列化格式特有测试（正文族）。
/// 门面语义契约测试（计数同步/分页/parent 过滤/WorkDir 匹配/删除顺序）已参数化迁至
/// SessionManagerContractTests（索引族双实现 spec，P2）。
/// </summary>
public sealed class JsonlMessageStorageTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ISessionManager _storage;

    public JsonlMessageStorageTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"insighta-storage-test-{Guid.NewGuid():N}");
        _storage = TestSessionStorage.CreateManager(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); }
            catch { /* Test cleanup must not hide assertion failures. */ }
        }
    }

    [Fact]
    public async Task AddMessageAtomicallyAsync_Should_Separate_Existing_Record_Without_Final_Newline()
    {
        var session = await _storage.CreateSessionAsync("model", "provider");
        var path = Path.Combine(_tempDir, session.Id, "messages.jsonl");
        const string original = """{"id":"old","role":"user","content":[]}""";
        await File.WriteAllTextAsync(path, original);

        await _storage.AddMessageAtomicallyAsync(session.Id, new MessageRecord { Id = "new", Role = "user" });

        var records = await _storage.GetMessagesAsync(session.Id);
        Assert.Equal(new[] { "old", "new" }, records.Select(record => record.Id));
        Assert.StartsWith(original + "\n", await File.ReadAllTextAsync(path));
    }

    [Fact]
    public async Task GetMessagesAsync_Should_Read_Legacy_PascalCase_ToolResultState()
    {
        var session = await _storage.CreateSessionAsync("model", "provider");
        var legacyMessage = """
            {"id":"legacy-state","role":"tool","content":[],"tool_result_state":{"RetentionLevel":1,"Artifact":{"Id":"artifact-1","Path":"tool_results/artifact.txt","ContentType":"text/plain","ByteSize":42,"CreatedAt":"2026-09-10T00:00:00+00:00"},"OriginalLength":100,"CanReplay":true,"HasSideEffects":false,"MinimumLevel":2},"created_at":"2026-09-10T00:00:00Z"}
            """;
        await File.WriteAllTextAsync(Path.Combine(_tempDir, session.Id, "messages.jsonl"), legacyMessage);

        var message = Assert.Single(await _storage.GetMessagesAsync(session.Id));
        var state = Assert.IsType<ToolResultState>(message.ToolResultState);

        Assert.Equal(ToolResultRetentionLevel.Preview, state.RetentionLevel);
        Assert.Equal(100, state.OriginalLength);
        Assert.True(state.CanReplay);
        Assert.NotNull(state.Artifact);
        Assert.Equal("artifact-1", state.Artifact!.Id);
        Assert.Equal(42, state.Artifact.ByteSize);
    }

    [Fact]
    public async Task AddMessageAsync_Should_Write_CamelCase_ToolResultState()
    {
        var session = await _storage.CreateSessionAsync("model", "provider");
        await _storage.AddMessageAsync(session.Id, new MessageRecord
        {
            Role = "tool",
            ToolResultState = new ToolResultState
            {
                RetentionLevel = ToolResultRetentionLevel.Preview,
                Artifact = new ToolResultArtifactInfo
                {
                    Id = "artifact-1",
                    Path = "tool_results/artifact.txt",
                    ByteSize = 42
                },
                OriginalLength = 100,
                CanReplay = true,
                MinimumLevel = ToolResultRetentionLevel.Placeholder
            }
        });

        var json = await File.ReadAllTextAsync(Path.Combine(_tempDir, session.Id, "messages.jsonl"));
        using var document = System.Text.Json.JsonDocument.Parse(json);
        var state = document.RootElement.GetProperty("tool_result_state");
        var artifact = state.GetProperty("artifact");

        Assert.True(state.TryGetProperty("retentionLevel", out _));
        Assert.True(state.TryGetProperty("originalLength", out _));
        Assert.True(state.TryGetProperty("canReplay", out _));
        Assert.True(state.TryGetProperty("hasSideEffects", out _));
        Assert.True(state.TryGetProperty("minimumLevel", out _));
        Assert.True(artifact.TryGetProperty("contentType", out _));
        Assert.True(artifact.TryGetProperty("byteSize", out _));
        Assert.False(state.TryGetProperty("RetentionLevel", out _));
        Assert.False(artifact.TryGetProperty("ByteSize", out _));
    }
}
