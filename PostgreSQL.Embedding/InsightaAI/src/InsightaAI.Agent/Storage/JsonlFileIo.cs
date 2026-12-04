using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Storage;

/// <summary>
/// 会话存储序列化的唯一口径（camelCase + 宽松转义 + 枚举 camelCase 字符串）。
/// 公共网关：Storage.Migrator 等独立工具与 core 内部共用同一 options 实例，
/// 防止口径复制漂移（同一 jsonl 的读写必须逐字节兼容）。
/// </summary>
public static class StorageJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
}

/// <summary>
/// JSONL 文件读写共享原语（JsonlSessionStore / JsonlMessageStore 共用）。
/// 读取以 FileShare.ReadWrite | FileShare.Delete 打开，不阻塞其他实例的追加/原子替换；
/// 追加使用 FileMode.Append + FileIoRetry，兜住外部进程的短暂文件占用。
/// </summary>
internal static class JsonlFileIo
{
    internal static readonly JsonSerializerOptions JsonOptions = StorageJson.Options;

    internal static List<T> ReadJsonl<T>(string path)
    {
        return FileIoRetry.Run(() =>
        {
            if (!File.Exists(path))
                return new List<T>();

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);

            var records = new List<T>();
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                records.Add(JsonSerializer.Deserialize<T>(line, JsonOptions)!);
            }
            return records;
        });
    }

    internal static void AppendLine(string path, string line)
    {
        FileIoRetry.Run(() =>
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(stream);
            writer.WriteLine(line);
        });
    }
}
