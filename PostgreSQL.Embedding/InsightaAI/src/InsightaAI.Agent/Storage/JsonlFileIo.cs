using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace InsightaAI.Agent.Storage;

/// <summary>
/// JSONL 文件读写共享原语（JsonlSessionStore / JsonlMessageStore 共用）。
/// 读取以 FileShare.ReadWrite | FileShare.Delete 打开，不阻塞其他实例的追加/原子替换；
/// 追加使用 FileMode.Append + FileIoRetry，兜住外部进程的短暂文件占用。
/// </summary>
internal static class JsonlFileIo
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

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
