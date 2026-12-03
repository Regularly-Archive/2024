using System.Text.Json;
using System.Text.Json.Serialization;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Security;

namespace InsightaAI.Agent.Cli.Services.Sessions;

/// <summary>
/// 会话目录文件实现（~/.insighta/sessions/{sessionId}/permissions.json）。
/// 全量快照 + 原子替换写入；并发写入时最后写者获胜。
/// </summary>
public sealed class SessionToolPermissionStore : IToolPermissionStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true
    };

    private readonly string _sessionsRoot;

    /// <param name="sessionsRoot">会话根目录；测试可注入临时目录，默认 ~/.insighta/sessions。</param>
    public SessionToolPermissionStore(string? sessionsRoot = null)
    {
        _sessionsRoot = sessionsRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta", "sessions");
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> LoadAlwaysAllowedToolsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);

        var path = GetStorePath(sessionId);

        try
        {
            var state = await JsonStateFile.TryReadAsync<PermissionFileState>(
                path, SerializerOptions, cancellationToken).ConfigureAwait(false);

            return state?.AlwaysAllowed is { Count: > 0 } tools
                ? tools
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.Ordinal)
                    .ToList()
                : [];
        }
        catch (JsonException)
        {
            // 损坏的权限文件视作未授权：宁可重新询问，不可静默放大授权
            return [];
        }
    }

    /// <inheritdoc />
    public async Task PersistAlwaysAllowedToolsAsync(
        string sessionId,
        IReadOnlyList<string> toolNames,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentNullException.ThrowIfNull(toolNames);

        var sessionDir = Path.Combine(_sessionsRoot, sessionId);
        Directory.CreateDirectory(sessionDir);
        var path = GetStorePath(sessionId);

        var state = new PermissionFileState
        {
            AlwaysAllowed = toolNames
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(t => t, StringComparer.Ordinal)
                .ToList(),
            UpdatedAt = DateTimeOffset.UtcNow
        };

        // 原子替换 + 瞬时冲突重试：desktop 直读 permissions.json 的窗口现在由 FileIoRetry
        // （5 次指数退避）兜底——此前这里没有重试，直读窗口会直接写失败
        await JsonStateFile.WriteAsync(path, state, SerializerOptions, cancellationToken)
            .ConfigureAwait(false);
    }

    private string GetStorePath(string sessionId) =>
        Path.Combine(_sessionsRoot, sessionId, "permissions.json");

    private sealed class PermissionFileState
    {
        [JsonPropertyName("version")]
        public int Version { get; init; } = 1;

        [JsonPropertyName("alwaysAllowed")]
        public List<string>? AlwaysAllowed { get; init; }

        [JsonPropertyName("updatedAt")]
        public DateTimeOffset UpdatedAt { get; init; }
    }
}
