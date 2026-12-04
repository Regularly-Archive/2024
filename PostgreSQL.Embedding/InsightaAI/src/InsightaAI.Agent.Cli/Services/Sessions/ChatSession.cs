using InsightaAI.Agent.Context.Summary;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Cli.Services.Sessions;

/// <summary>
/// 聊天会话管理 - 封装消息存储和上下文构建
/// </summary>
public class ChatSession
{
    private readonly ISessionManager _sessionManager;
    private readonly SessionRecord _session;
    private readonly List<MessageRecord> _messages = [];
    private bool _titleGenerationAttempted;

    public string SessionId { get; }
    public string Model => _session.Model;
    public string Provider => _session.Provider;
    /// <summary>会话级模型选择集；null = 旧记录未创建（解析时 primary 从 Model 映射，辅助槽位落全局）</summary>
    public InsightaAI.Agent.Models.ModelSelectionSet? ModelOverrides => _session.ModelOverrides;
    public string? Title => _session.Title;
    public string? WorkDir => _session.WorkDir;
    public string? ProjectId => _session.ProjectId;
    public DateTime CreatedAt => _session.CreatedAt;
    public IReadOnlyList<MessageRecord> Messages => _messages;

    public ChatSession(ISessionManager sessionManager, SessionRecord session)
    {
        _sessionManager = sessionManager;
        _session = session;
        SessionId = session.Id;
    }

    public async Task UpdateTitleAsync(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || !string.IsNullOrWhiteSpace(_session.Title))
            return;

        _session.Title = title;
        _session.UpdatedAt = DateTime.UtcNow;
        await _sessionManager.UpdateSessionTitleAsync(SessionId, title);
    }

    /// <summary>
    /// 更新会话级模型选择集（sessions update / /model 通道，设计 §7）。
    /// 除 model_overrides 外同步兼容字段：Model/Provider 始终反映最近生效的主模型——
    /// overrides 主模型显式切换 → 新值；clear（Primary.Model = null）→ 跟随全局 primary_model。
    /// </summary>
    public async Task UpdateModelOverridesAsync(InsightaAI.Agent.Models.ModelSelectionSet? modelOverrides)
    {
        _session.ModelOverrides = modelOverrides;
        // ?? 右侧惰性求值：非 clear 分支不触发 CliConfig.Load()
        var primaryKey = modelOverrides?.Primary.Model ?? InsightaAI.Agent.Cli.Models.CliConfig.Load().PrimaryModel;
        if (primaryKey is { } && primaryKey.Contains('/'))
        {
            (_session.Provider, _session.Model) = InsightaAI.Agent.Cli.Models.CliConfig.ParseModelReference(primaryKey);
        }
        _session.UpdatedAt = DateTime.UtcNow;
        await _sessionManager.UpdateSessionAsync(_session);
    }

    public bool TryBeginTitleGeneration()
    {
        if (_titleGenerationAttempted || !string.IsNullOrWhiteSpace(_session.Title) || _session.MessageCount != 0)
            return false;

        _titleGenerationAttempted = true;
        return true;
    }

    /// <summary>
    /// Generates and persists the session title for the first user input (best-effort).
    /// Shared by the chat loop (fire-and-forget) and the run protocol (awaited before exit).
    /// </summary>
    public async Task GenerateTitleIfNeededAsync(ISummaryService summaryService, string initialUserMessage)
    {
        if (!TryBeginTitleGeneration())
            return;

        try
        {
            var title = await summaryService.GenerateTitleAsync(initialUserMessage).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(title))
                await UpdateTitleAsync(title).ConfigureAwait(false);
        }
        catch
        {
            // Title generation is best-effort and must not affect the main loop.
        }
    }

    /// <summary>
    /// 加载历史消息
    /// </summary>
    public async Task LoadHistoryAsync()
    {
        var messages = await _sessionManager.GetMessagesAsync(SessionId);
        _messages.Clear();
        _messages.AddRange(messages);
    }

    /// <summary>
    /// 获取 LLM 兼容的历史消息
    /// </summary>
    public async Task<List<Message>> GetLlmHistoryAsync()
    {
        await LoadHistoryAsync();
        return _messages.Select(r => r.ToLlmMessage()).ToList();
    }

    /// <summary>
    /// 清空上下文
    /// </summary>
    public async Task ClearAsync()
    {
        _messages.Clear();
        await _sessionManager.ClearMessagesAsync(SessionId);
    }

    /// <summary>
    /// 替换消息历史（用于压缩后的同步）
    /// </summary>
    public async Task ReplaceMessagesAsync(List<Message> messages)
    {
        // 转换并批量替换新消息（跳过系统消息，不需要持久化）
        var records = messages
            .Where(m => m.Role != MessageRole.System)
            .Select(m => m.ToMessageRecord(SessionId))
            .ToList();
        await _sessionManager.ReplaceMessagesAsync(SessionId, records);
        _messages.Clear();
        _messages.AddRange(records);
    }

    /// <summary>
    /// 创建新的会话
    /// </summary>
    public static async Task<ChatSession> CreateAsync(
        ISessionManager sessionManager,
        string model,
        string provider,
        string? workDir = null,
        string? projectId = null,
        InsightaAI.Agent.Models.ModelSelectionSet? modelOverrides = null)
    {
        var session = await sessionManager.CreateSessionAsync(model, provider, workDir: workDir, projectId: projectId, modelOverrides: modelOverrides);
        return new ChatSession(sessionManager, session);
    }

    /// <summary>
    /// 加载已有会话
    /// </summary>
    public static async Task<ChatSession?> LoadAsync(ISessionManager sessionManager, string sessionId)
    {
        var session = await sessionManager.GetMainSessionAsync(sessionId);
        if (session == null) return null;

        var chatSession = new ChatSession(sessionManager, session);
        await chatSession.LoadHistoryAsync();
        return chatSession;
    }
}
