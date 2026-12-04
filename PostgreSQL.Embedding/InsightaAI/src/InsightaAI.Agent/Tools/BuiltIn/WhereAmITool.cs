using System.Runtime.InteropServices;
using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Models;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agent.Tools.BuiltIn;

/// <summary>
/// whereami 工具 - 告知 Agent 当前环境上下文信息
/// </summary>
public class WhereAmITool : ITool
{
    public string Name => "whereami";

    public ToolDefinition Definition { get; }

    public WhereAmITool()
    {
        Definition = new ToolDefinition
        {
            Name = Name,
            Description = "Get current environment information, including time, OS, working directory, session ID, project identity, model info, etc. Use when you need to understand the current context.",
            Schema = JsonSerializer.SerializeToElement(new
            {
                type = "object",
                properties = new { },
                required = Array.Empty<string>()
            })
        };
    }

    public Task<ToolResult> ExecuteAsync(IDictionary<string, object> args, ToolExecutionContext context)
    {
        var now = DateTime.Now;
        var tz = TimeZoneInfo.Local;

        var agentConfig = context.Services!.GetRequiredService<AgentConfig>();

        var info = new Dictionary<string, object>
        {
            ["time"] = new
            {
                local = now.ToString("yyyy-MM-dd HH:mm:ss dddd"),
                utc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss dddd"),
                timezone = tz.Id,
                timezone_display = tz.DisplayName
            },
            ["os"] = new
            {
                description = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.OSArchitecture.ToString(),
                platform = Environment.OSVersion.Platform.ToString()
            },
            ["workspace"] = Directory.GetCurrentDirectory(),
            ["session"] = context.SessionId ?? string.Empty,
            ["agent"] = context.AgentId,
            ["runtime"] = RuntimeInformation.FrameworkDescription,
            ["modelId"] = agentConfig!.Model,
            ["project"] = new
            {
                id = context.ProjectId ?? string.Empty,
                name = context.ProjectName ?? string.Empty
            }
        };

        return Task.FromResult(ToolResult.From(info));
    }
}
