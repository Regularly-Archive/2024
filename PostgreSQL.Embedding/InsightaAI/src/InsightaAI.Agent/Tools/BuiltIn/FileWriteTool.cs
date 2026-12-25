using System.Text;
using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Security;
using InsightaAI.LLM.Models;

namespace InsightaAI.Agent.Tools.BuiltIn;

/// <summary>
/// 文件写入工具
/// 支持创建/覆盖写入和追加写入
/// </summary>
public class FileWriteTool : ITool
{
    private readonly IFileSystem _fileSystem;
    private readonly IPathValidator _pathValidator;
    private readonly FileReadState? _readState;
    private readonly FileMutationGate? _mutationGate;

    public string Name => "write_file";

    public ToolDefinition Definition { get; }

    public FileWriteTool(IFileSystem fileSystem, IPathValidator pathValidator,
        FileReadState? readState = null, FileMutationGate? mutationGate = null)
    {
        _fileSystem = fileSystem;
        _pathValidator = pathValidator;
        _readState = readState;
        _mutationGate = mutationGate;

        Definition = new ToolDefinition
        {
            Name = Name,
            Description = "Create or write to a file. Supports overwrite and append modes. " +
                "Never pass very large content in a single call: your response output budget can " +
                "truncate it mid-arguments and the call will fail. For large files, the first " +
                "write_file creates the file, subsequent write_file calls set append=true to append " +
                "segments; plan segment sizes against your output token budget.",
            Schema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new
                {
                    file_path = new
                    {
                        type = "string",
                        description = "The file path to write to"
                    },
                    content = new
                    {
                        type = "string",
                        description = "The content to write"
                    },
                    append = new
                    {
                        type = "boolean",
                        description = "Whether to append. true appends to the end of the file, false overwrites. Default is false."
                    }
                },
                required = new[] { "file_path", "content" }
            })
        };
    }

    public async Task<ToolResult> ExecuteAsync(
        IDictionary<string, object> args,
        ToolExecutionContext context)
    {
        try
        {
            // 获取参数
            var arguments = new ToolArgumentReader(Definition.Schema, args);
            var filePath = arguments.GetString("file_path");
            var content = arguments.GetString("content");
            var append = arguments.GetBoolean("append");

            if (SecretRedactionRules.ContainsRedactionPlaceholder(content))
            {
                return ToolResult.FromError(
                    "Write blocked: content contains a secret-redaction placeholder. " +
                    "Do not write redacted tool output back to a file.");
            }

            // 路径安全验证
            var validation = _pathValidator.Validate(filePath);
            if (!validation.IsSafe)
            {
                return ToolResult.FromError(validation.ErrorMessage!);
            }
            filePath = validation.ResolvedPath!;

            // 同文件锁域（tool-args-and-file-serialization-design.md §2 层 2）：write 与
            // 同文件的 edit/read 串行。acquire 取消时未持有锁、finally 安全。
            IDisposable? gateLease = null;
            try
            {
                if (_mutationGate is not null)
                {
                    gateLease = await _mutationGate.EnterAsync(
                        FileReadState.NormalizeKey(filePath), context.CancellationToken);
                }

                // 写入文件
                if (append)
                {
                    await _fileSystem.AppendFileAsync(filePath, content, context.CancellationToken);

                    // append 后把磁盘全文记入读取状态（append 不能只记 content 增量——
                    // edit 的 freshness/替换需要完整内容；读回保证与磁盘一致）。
                    // mtime 采样必须在 readback 之前（pi review P1-1，fail-safe 方向）：
                    // 若外部写在 readback 期间落地，记录 = {content 含外部改动, mtime 旧}，
                    // 下次 edit 的 freshness 比对 current != recorded → 触发重读；反之
                    // （先读内容后采样）会记成 {content 旧, mtime 新} → freshness 误判通过、
                    // 基于旧快照替换，静默丢外部改动。
                    if (_readState is not null)
                    {
                        var appendedInfo = new FileInfo(Path.GetFullPath(filePath));
                        var appendedLastWrite = appendedInfo.LastWriteTimeUtc;
                        var fullContent = await _fileSystem.ReadFileAsync(filePath, context.CancellationToken);
                        _readState.RecordRead(filePath, fullContent, appendedLastWrite);
                    }

                    return ToolResult.FromText($"Content appended to file: {filePath}");
                }
                else
                {
                    await _fileSystem.WriteFileAsync(filePath, content, Encoding.UTF8, context.CancellationToken);

                    // 覆盖写后内容已知，直接记入读取状态——后续 edit_file 无需 re-read。
                    // mtime 采样在写之后（紧邻 await，保留 write→edit 直通语义）：
                    // 若采样在写之前，写操作本身会更新 mtime → 下次 edit 的 freshness
                    // 必然判"modified since read"，每次 write→edit 都被迫 re-read。
                    // fail-safe 方向仅对 append 的 readback 窗口有意义（见上分支）。
                    if (_readState is not null)
                    {
                        var writtenInfo = new FileInfo(Path.GetFullPath(filePath));
                        _readState.RecordRead(filePath, content, writtenInfo.LastWriteTimeUtc);
                    }

                    return ToolResult.FromText($"File written successfully: {filePath}");
                }
            }
            finally
            {
                gateLease?.Dispose();
            }
        }
        catch (Exception ex)
        {
            return ToolResult.FromError($"Failed to write file: {ex.Message}");
        }
    }

}
