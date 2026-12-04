using System.Text.Json;
using InsightaAI.Agent.Abstractions;
using InsightaAI.Agent.Cli.Services;
using InsightaAI.Agent.Cli.Services.Sessions;
using InsightaAI.Agent.Harness.Local;
using InsightaAI.Agent.Models;
using InsightaAI.Agent.Storage;
using InsightaAI.Agent.Storage.Sessions;
using InsightaAI.Agent.Storage.Todos;
using InsightaAI.Agent.Tools;
using InsightaAI.Agent.Tools.BuiltIn;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Models;
using InsightaAI.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace InsightaAI.Agent.Tests;

/// <summary>
/// 集成测试（TODO #35 验收）：真实 Agent → write_todo → todos.json 持久化 → resume 注入恢复。
/// 锁定四条链路：落盘内容与事件载荷一致、AgentTodosChangedEvent 随事件流透出、
/// 工具结果回显新清单、resume 后 Layer 4E 注入的快照与落盘清单一致。
/// </summary>
public sealed class AgentTodoRoundTripTests
{
    [Fact]
    public async Task TodoWrite_Should_Persist_To_Store_And_Inject_On_Resume()
    {
        var sessionsRoot = Path.Combine(Path.GetTempPath(), $"insighta-todos-{Guid.NewGuid():N}");
        var storageDir = Path.Combine(Path.GetTempPath(), $"insighta-storage-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(storageDir);

            var toolRegistry = new ToolRegistry();
            toolRegistry.Register(new TodoTool());

            var services = new ServiceCollection();
            services.AddSingleton<ILlmClient>(new MockLlmClient(
                firstResponseToolCalls:
                [
                    new ToolCallBlock
                    {
                        Id = "call-todo-1",
                        Name = "write_todo",
                        Arguments = JsonSerializer.Deserialize<JsonElement>(
                            JsonSerializer.Serialize(new
                            {
                                todos = new object[]
                                {
                                    new { content = "Read design doc", status = "completed" },
                                    new { content = "Write integration test", status = "in_progress" },
                                    new { content = "Run acceptance", status = "pending" }
                                }
                            }))
                    }
                ],
                secondResponse: "List written."));
            services.AddSingleton(toolRegistry);
            services.AddSingleton(TestSessionStorage.CreateManager(storageDir));
            services.AddSingleton<ITodoStore>(new SessionTodoStore(sessionsRoot));
            using var serviceProvider = services.BuildServiceProvider();

            var config = new AgentConfig
            {
                Id = "todo-agent",
                Name = "Todo Agent",
                CustomInstructions = "You maintain the session todo list.",
                Model = "test-model",
                MaxToolRounds = 5,
                // 生产路径由 AgentFactory 显式设置（parallel→Always）；AgentConfig 默认 null = 注入关闭
                TodoInjection = new InsightaAI.Agent.Context.SystemPrompt.TodoContextInjectionOptions()
            };
            var agent = new Agent(config, serviceProvider);
            var storage = serviceProvider.GetRequiredService<ISessionManager>();
            var session = await storage.CreateSessionAsync("test-model", "mock", workDir: storageDir);

            // Act：Turn 1——模型发起 write_todo，真实 Agent 执行并落盘
            var events = new List<AgentEvent>();
            await foreach (var evt in agent.RunStreamAsync(
                "Write the task list.",
                new AgentContext { SessionId = session.Id }))
            {
                events.Add(evt);
            }

            // Assert 1：todos.json 落盘——内容、状态与 ToolCallId 锚点全部一致
            var todosPath = Path.Combine(sessionsRoot, session.Id, "todos.json");
            Assert.True(File.Exists(todosPath), "todos.json 应已落盘到会话目录");
            var store = serviceProvider.GetRequiredService<ITodoStore>();
            var state = await store.LoadAsync(session.Id);
            Assert.NotNull(state);
            Assert.Equal(3, state!.Todos.Count);
            Assert.Equal("Read design doc", state.Todos[0].Content);
            Assert.Equal(TodoStatus.Completed, state.Todos[0].Status);
            Assert.Equal(TodoStatus.InProgress, state.Todos[1].Status);
            Assert.Equal(TodoStatus.Pending, state.Todos[2].Status);
            Assert.Equal("call-todo-1", state.ToolCallId);

            // Assert 2：AgentTodosChangedEvent 透出全量清单（desktop 整表赋值的消费契约）
            var todosChanged = Assert.Single(events.OfType<AgentTodosChangedEvent>());
            Assert.Equal(3, todosChanged.Todos.Count);
            Assert.Equal("call-todo-1", todosChanged.ToolCallId);

            // Assert 3：工具结果回显新清单（Turn 内视图更新通道），并随消息持久化
            var toolEnd = Assert.Single(events.OfType<AgentToolEndEvent>());
            Assert.Equal("write_todo", toolEnd.ToolName);
            Assert.False(toolEnd.IsError);
            var records = await storage.GetMessagesAsync(session.Id);
            var toolRecord = Assert.Single(records, r => r.Role == "tool");
            var toolText = string.Join(
                "\n",
                toolRecord.ToLlmMessage().Content.OfType<TextBlock>().Select(b => b.Text));
            Assert.Contains("Todo list updated: 1 pending, 1 in progress, 1 completed (3 total).", toolText);
            Assert.Contains("- [in_progress] Write integration test", toolText);

            // Assert 4：resume——同一 sessionId 重开 Agent，注入快照与落盘清单一致
            var resumeMock = new MockLlmClient(response: "Resumed with the list.");
            var resumeServices = new ServiceCollection();
            resumeServices.AddSingleton<ILlmClient>(resumeMock);
            resumeServices.AddSingleton<ToolRegistry>(_ =>
            {
                var registry = new ToolRegistry();
                registry.Register(new TodoTool());
                return registry;
            });
            resumeServices.AddSingleton(TestSessionStorage.CreateManager(storageDir));
            resumeServices.AddSingleton<ITodoStore>(new SessionTodoStore(sessionsRoot));
            using var resumeProvider = resumeServices.BuildServiceProvider();
            var resumedAgent = new Agent(config, resumeProvider);

            var resumeEvents = new List<AgentEvent>();
            await foreach (var evt in resumedAgent.RunStreamAsync(
                "Continue the work.",
                new AgentContext { SessionId = session.Id }))
            {
                resumeEvents.Add(evt);
            }

            var resumeRequest = Assert.Single(resumeMock.Requests);
            var systemPrompt = resumeRequest.Messages
                .Where(m => m.Role == MessageRole.System)
                .SelectMany(m => m.Content.OfType<TextBlock>())
                .Select(b => b.Text)
                .FirstOrDefault();
            Assert.NotNull(systemPrompt);
            Assert.Contains("## Current Todo List", systemPrompt);
            Assert.Contains("- [completed] Read design doc", systemPrompt);
            Assert.Contains("- [in_progress] Write integration test", systemPrompt);
            Assert.Contains("- [pending] Run acceptance", systemPrompt);
            Assert.Contains("3 item(s)", systemPrompt);
        }
        finally
        {
            if (Directory.Exists(sessionsRoot))
                Directory.Delete(sessionsRoot, recursive: true);
            if (Directory.Exists(storageDir))
                Directory.Delete(storageDir, recursive: true);
        }
    }

    [Fact]
    public async Task FirstTurn_Before_Any_Write_Should_Not_Inject_Snapshot()
    {
        var sessionsRoot = Path.Combine(Path.GetTempPath(), $"insighta-todos-{Guid.NewGuid():N}");
        var storageDir = Path.Combine(Path.GetTempPath(), $"insighta-storage-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(storageDir);

            var toolRegistry = new ToolRegistry();
            toolRegistry.Register(new TodoTool());

            var services = new ServiceCollection();
            var mockClient = new MockLlmClient(response: "Nothing to track yet.");
            services.AddSingleton<ILlmClient>(mockClient);
            services.AddSingleton(toolRegistry);
            services.AddSingleton(TestSessionStorage.CreateManager(storageDir));
            services.AddSingleton<ITodoStore>(new SessionTodoStore(sessionsRoot));
            using var serviceProvider = services.BuildServiceProvider();

            var config = new AgentConfig
            {
                Id = "todo-agent",
                Name = "Todo Agent",
                Model = "test-model",
                MaxToolRounds = 3,
                // 注入已启用，锁定的门控是「空清单不注入」而非「配置未开」
                TodoInjection = new InsightaAI.Agent.Context.SystemPrompt.TodoContextInjectionOptions()
            };
            var agent = new Agent(config, serviceProvider);
            var storage = serviceProvider.GetRequiredService<ISessionManager>();
            var session = await storage.CreateSessionAsync("test-model", "mock", workDir: storageDir);

            await foreach (var _ in agent.RunStreamAsync(
                "Just say hi.",
                new AgentContext { SessionId = session.Id }))
            {
                // drain
            }

            // 从未写过清单（todos.json 不存在）→ 空快照不注入（SystemPromptBuilder 空清单门控）
            var request = Assert.Single(mockClient.Requests);
            var systemPrompt = request.Messages
                .Where(m => m.Role == MessageRole.System)
                .SelectMany(m => m.Content.OfType<TextBlock>())
                .Select(b => b.Text)
                .FirstOrDefault();
            Assert.NotNull(systemPrompt);
            Assert.DoesNotContain("## Current Todo List", systemPrompt);
        }
        finally
        {
            if (Directory.Exists(sessionsRoot))
                Directory.Delete(sessionsRoot, recursive: true);
            if (Directory.Exists(storageDir))
                Directory.Delete(storageDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExternallyWrittenTodos_Should_Be_Visible_On_First_Turn()
    {
        // 实弹回归（2026-11-12）：desktop/宿主直接写 todos.json 后，首个 Turn 的注入视图
        // 必须反映外部状态——标记条目不存在于任何消息历史，唯一来源是注入快照。
        var sessionsRoot = Path.Combine(Path.GetTempPath(), $"insighta-todos-{Guid.NewGuid():N}");
        var storageDir = Path.Combine(Path.GetTempPath(), $"insighta-storage-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(sessionsRoot);
            Directory.CreateDirectory(storageDir);

            var toolRegistry = new ToolRegistry();
            toolRegistry.Register(new TodoTool());

            var store = new SessionTodoStore(sessionsRoot);
            var config = new AgentConfig
            {
                Id = "todo-agent",
                Name = "Todo Agent",
                Model = "test-model",
                MaxToolRounds = 3,
                TodoInjection = new InsightaAI.Agent.Context.SystemPrompt.TodoContextInjectionOptions()
            };

            var services = new ServiceCollection();
            var mockClient = new MockLlmClient(response: "Acknowledged.");
            services.AddSingleton<ILlmClient>(mockClient);
            services.AddSingleton(toolRegistry);
            services.AddSingleton(TestSessionStorage.CreateManager(storageDir));
            services.AddSingleton<ITodoStore>(store);
            using var serviceProvider = services.BuildServiceProvider();

            var agent = new Agent(config, serviceProvider);
            var storage = serviceProvider.GetRequiredService<ISessionManager>();
            var session = await storage.CreateSessionAsync("test-model", "mock", workDir: storageDir);

            // 外部写入（等价 desktop 直写 todos.json）：无任何工具调用、无消息历史痕迹
            await store.SaveAsync(session.Id, new TodoListState
            {
                Todos =
                [
                    new TodoItem { Content = "QUARK-fz9-alpha external", Status = TodoStatus.Pending },
                    new TodoItem { Content = "ZEPHYR-k3-beta external", Status = TodoStatus.InProgress }
                ]
            });

            await foreach (var _ in agent.RunStreamAsync(
                "What is on the list?",
                new AgentContext { SessionId = session.Id }))
            {
                // drain
            }

            var request = Assert.Single(mockClient.Requests);
            var systemPrompt = request.Messages
                .Where(m => m.Role == MessageRole.System)
                .SelectMany(m => m.Content.OfType<TextBlock>())
                .Select(b => b.Text)
                .FirstOrDefault();
            Assert.NotNull(systemPrompt);
            Assert.Contains("## Current Todo List", systemPrompt);
            Assert.Contains("- [pending] QUARK-fz9-alpha external", systemPrompt);
            Assert.Contains("- [in_progress] ZEPHYR-k3-beta external", systemPrompt);
        }
        finally
        {
            if (Directory.Exists(sessionsRoot))
                Directory.Delete(sessionsRoot, recursive: true);
            if (Directory.Exists(storageDir))
                Directory.Delete(storageDir, recursive: true);
        }
    }
}
