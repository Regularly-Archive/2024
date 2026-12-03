using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using InsightaAI.Agent.Cli.Models;
using InsightaAI.Agent.Storage;

namespace InsightaAI.Agent.Cli.Services.Sessions;

/// <summary>
/// 项目注册表契约（薄接口，对齐 <c>IToolPermissionStore</c> 原则——不做万能袋子）。
/// Agent 运行时不感知项目概念、只知 workdir；CLI 宿主在会话创建前经此解析 ProjectId。
/// </summary>
public interface IProjectStore
{
    Task<IReadOnlyList<ProjectRecord>> ListAsync(CancellationToken ct = default);

    /// <summary>12-hex id 精确匹配优先，未命中则归一化 path 匹配。</summary>
    Task<ProjectRecord?> ResolveAsync(string idOrPath, CancellationToken ct = default);

    /// <summary>命中复用（刷新 updatedAt），未命中注册新项目并生成 id。</summary>
    Task<ProjectRecord> UpsertAsync(string path, CancellationToken ct = default);

    /// <summary>刷新 updatedAt（resume / open 时的"引用"信号）。</summary>
    Task TouchAsync(string id, CancellationToken ct = default);

    Task<ProjectRecord?> RenameAsync(string id, string? name, CancellationToken ct = default);

    /// <summary>仅更新 path；id 不变，历史会话经 ProjectId 归属无损。</summary>
    /// <exception cref="InvalidOperationException">新 path 已被其他项目注册。</exception>
    Task<ProjectRecord?> MoveAsync(string id, string newPath, CancellationToken ct = default);

    Task<bool> RemoveAsync(string id, CancellationToken ct = default);
}

/// <summary>
/// JSON 文件实现：<c>~/.insighta/projects.json</c>，原子写（临时文件 + File.Move）；
/// 文件缺失或损坏视作空注册表（宁可重问，不放大状态）。
/// </summary>
public sealed class JsonProjectStore : IProjectStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly Regex ProjectIdPattern = new("^[0-9a-f]{12}$", RegexOptions.Compiled);

    private readonly string _filePath;

    public JsonProjectStore(string? filePath = null)
    {
        _filePath = filePath ?? DefaultFilePath();
    }

    public static string DefaultFilePath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".insighta",
        "projects.json");

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProjectRecord>> ListAsync(CancellationToken ct = default)
    {
        var doc = await LoadAsync(ct).ConfigureAwait(false);
        return doc.Projects
            .OrderByDescending(p => p.UpdatedAt)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<ProjectRecord?> ResolveAsync(string idOrPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(idOrPath))
        {
            return null;
        }

        var doc = await LoadAsync(ct).ConfigureAwait(false);
        var key = idOrPath.Trim().ToLowerInvariant();
        if (ProjectIdPattern.IsMatch(key))
        {
            var byId = doc.Projects.FirstOrDefault(p => string.Equals(p.Id, key, StringComparison.Ordinal));
            if (byId != null)
            {
                return byId;
            }
        }

        return doc.Projects.FirstOrDefault(p => PathNormalizer.Matches(p.Path, idOrPath));
    }

    /// <inheritdoc />
    public async Task<ProjectRecord> UpsertAsync(string path, CancellationToken ct = default)
    {
        var normalized = PathNormalizer.Normalize(path);
        var doc = await LoadAsync(ct).ConfigureAwait(false);
        var existing = doc.Projects.FirstOrDefault(p => PathNormalizer.Matches(p.Path, normalized));
        if (existing != null)
        {
            var touched = existing with { UpdatedAt = DateTime.UtcNow };
            Replace(doc, existing.Id, touched);
            await SaveAsync(doc, ct).ConfigureAwait(false);
            return touched;
        }

        var now = DateTime.UtcNow;
        var created = new ProjectRecord
        {
            Id = NewId(doc),
            Path = normalized,
            Name = Path.GetFileName(normalized) is { Length: > 0 } leaf ? leaf : normalized,
            CreatedAt = now,
            UpdatedAt = now,
        };
        doc.Projects.Add(created);
        await SaveAsync(doc, ct).ConfigureAwait(false);
        return created;
    }

    /// <inheritdoc />
    public async Task TouchAsync(string id, CancellationToken ct = default)
    {
        var doc = await LoadAsync(ct).ConfigureAwait(false);
        var existing = FindById(doc, id);
        if (existing == null)
        {
            return;
        }

        Replace(doc, id, existing with { UpdatedAt = DateTime.UtcNow });
        await SaveAsync(doc, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ProjectRecord?> RenameAsync(string id, string? name, CancellationToken ct = default)
    {
        var doc = await LoadAsync(ct).ConfigureAwait(false);
        var existing = FindById(doc, id);
        if (existing == null)
        {
            return null;
        }

        var updated = existing with { Name = string.IsNullOrWhiteSpace(name) ? null : name.Trim() };
        Replace(doc, id, updated);
        await SaveAsync(doc, ct).ConfigureAwait(false);
        return updated;
    }

    /// <inheritdoc />
    public async Task<ProjectRecord?> MoveAsync(string id, string newPath, CancellationToken ct = default)
    {
        var normalized = PathNormalizer.Normalize(newPath);
        var doc = await LoadAsync(ct).ConfigureAwait(false);
        var existing = FindById(doc, id);
        if (existing == null)
        {
            return null;
        }

        var occupant = doc.Projects.FirstOrDefault(p =>
            !string.Equals(p.Id, id, StringComparison.Ordinal) && PathNormalizer.Matches(p.Path, normalized));
        if (occupant != null)
        {
            throw new InvalidOperationException(
                string.Format(CultureInfo.InvariantCulture, "Path already registered by project {0}: {1}", occupant.Id, normalized));
        }

        var moved = existing with { Path = normalized, UpdatedAt = DateTime.UtcNow };
        Replace(doc, id, moved);
        await SaveAsync(doc, ct).ConfigureAwait(false);
        return moved;
    }

    /// <inheritdoc />
    public async Task<bool> RemoveAsync(string id, CancellationToken ct = default)
    {
        var doc = await LoadAsync(ct).ConfigureAwait(false);
        var existing = FindById(doc, id);
        if (existing == null)
        {
            return false;
        }

        doc.Projects.Remove(existing);
        await SaveAsync(doc, ct).ConfigureAwait(false);
        return true;
    }

    private static ProjectRecord? FindById(ProjectsFile doc, string id) =>
        doc.Projects.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.Ordinal));

    private static void Replace(ProjectsFile doc, string id, ProjectRecord updated)
    {
        var index = doc.Projects.FindIndex(p => string.Equals(p.Id, id, StringComparison.Ordinal));
        doc.Projects[index] = updated;
    }

    private static string NewId(ProjectsFile doc)
    {
        string id;
        do
        {
            id = Guid.NewGuid().ToString("N")[..12];
        }
        while (doc.Projects.Any(p => string.Equals(p.Id, id, StringComparison.Ordinal)));
        return id;
    }

    private async Task<ProjectsFile> LoadAsync(CancellationToken ct)
    {
        if (!File.Exists(_filePath))
        {
            return new ProjectsFile();
        }

        try
        {
            await using var stream = File.OpenRead(_filePath);
            var doc = await JsonSerializer.DeserializeAsync<ProjectsFile>(stream, JsonOptions, ct).ConfigureAwait(false);
            return doc ?? new ProjectsFile();
        }
        catch (JsonException)
        {
            return new ProjectsFile();
        }
    }

    private async Task SaveAsync(ProjectsFile doc, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = _filePath + ".tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, doc, JsonOptions, ct).ConfigureAwait(false);
        }

        File.Move(tempPath, _filePath, overwrite: true);
    }
}
