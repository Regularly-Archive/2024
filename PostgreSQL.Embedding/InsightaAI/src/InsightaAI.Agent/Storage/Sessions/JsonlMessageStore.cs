using InsightaAI.Agent.Common;
using System.Text.Json;
using System.Text;
using InsightaAI.Agent.Models;

namespace InsightaAI.Agent.Storage.Sessions;

/// <summary>
/// messages.jsonl 消息正文存储（session-storage-sqlite-design §3.1/§3.2）。
/// 只管正文追加/读取/清空，不回写会话索引（计数同步归 SessionManager）。
/// 落盘格式与 MessageConverters 冻结（desktop 直读协议）。
/// 并发假设：一会话一进程（run IPC 子进程独占会话、chat 单进程），不设轻量锁。
/// </summary>
public class JsonlMessageStore : IMessageStore
{
    private readonly string _basePath;

    public JsonlMessageStore(string? basePath = null)
    {
        _basePath = basePath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".insighta",
            "sessions"
        );
    }

    /// <inheritdoc />
    public Task AddMessageAsync(string sessionId, MessageRecord message)
    {
        var messagesFile = GetMessagesFilePath(sessionId);
        return Task.Run(() => JsonlFileIo.AppendLine(messagesFile, JsonSerializer.Serialize(message, JsonlFileIo.JsonOptions)));
    }

    public Task AddMessageAtomicallyAsync(string sessionId, MessageRecord message)
    {
        // This copies the whole history per delivery. Keep it on the bounded Inbox
        // resume path, where large histories can still make the cost noticeable.
        var path = GetMessagesFilePath(sessionId);
        return Task.Run(() => AtomicFile.Replace(path, destination =>
        {
            if (File.Exists(path))
            {
                using var previous = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (previous.Length > 0)
                {
                    previous.Seek(-1, SeekOrigin.End);
                    var endsWithNewline = previous.ReadByte() == '\n';
                    previous.Position = 0;
                    previous.CopyTo(destination);
                    if (!endsWithNewline)
                        destination.WriteByte((byte)'\n');
                }
            }

            using var writer = new StreamWriter(destination, new UTF8Encoding(false), leaveOpen: true);
            writer.WriteLine(JsonSerializer.Serialize(message, JsonlFileIo.JsonOptions));
            writer.Flush();
            ((FileStream)destination).Flush(flushToDisk: true);
        }));
    }

    /// <inheritdoc />
    public Task<List<MessageRecord>> GetMessagesAsync(string sessionId, int? limit = null)
    {
        return Task.Run(() =>
        {
            var messagesFile = GetMessagesFilePath(sessionId);
            if (!File.Exists(messagesFile))
                return new List<MessageRecord>();

            var messages = JsonlFileIo.ReadJsonl<MessageRecord>(messagesFile);

            if (limit.HasValue)
            {
                messages = messages.TakeLast(limit.Value).ToList();
            }

            return messages;
        });
    }

    /// <inheritdoc />
    public Task ClearMessagesAsync(string sessionId)
    {
        var messagesFile = GetMessagesFilePath(sessionId);
        return Task.Run(() => FileIoRetry.Run(() => File.WriteAllText(messagesFile, "")));
    }

    private string GetMessagesFilePath(string sessionId) =>
        Path.Combine(_basePath, sessionId, "messages.jsonl");
}
