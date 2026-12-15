using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Aiursoft.DbTools;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Services.Access;
using Aiursoft.Kanban.Services.Agent;
using Aiursoft.Kanban.Services.Agent.Subagent;
using Aiursoft.Kanban.Services.Tools.Read;
using Aiursoft.Kanban.Services.Tools.Write;
using Aiursoft.WebTools.Abstractions;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Server;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.Kanban.Tests.IntegrationTests;

[TestClass]
public class AgentTests : TestBase
{
    [TestMethod]
    public async Task ToolRegistry_DiscoversAllTools()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();
        var allTools = registry.AllTools;

        Assert.IsTrue(allTools.Count >= 22, $"Expected at least 22 tools, found {allTools.Count}");

        var readTools = allTools.Where(t => !registry.IsWriteTool(t.ProtocolTool.Name)).ToList();
        var writeTools = allTools.Where(t => registry.IsWriteTool(t.ProtocolTool.Name)).ToList();

        Assert.IsTrue(readTools.Count >= 13, $"Expected at least 13 read tools, found {readTools.Count}");
        Assert.IsTrue(writeTools.Count >= 9, $"Expected at least 9 write tools, found {writeTools.Count}");

        foreach (var tool in allTools)
        {
            Assert.IsNotNull(tool.ProtocolTool.Name, $"Tool has no name");
            Assert.IsNotNull(tool.ProtocolTool.Description, $"Tool '{tool.ProtocolTool.Name}' has no description");
        }
    }

    [TestMethod]
    public async Task ToolRegistry_ReadToolsNotMarkedAsWrite()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();

        var readToolNames = new[] { "GetUserBoards", "GetBoardById", "GetColumns", "GetCardsInColumn",
            "GetCardById", "SearchCards", "GetOverdueCards", "GetBoardMembers", "SearchUsers", "SearchLabels",
            "GetBoardShares", "GetCardsByPriority", "GetUnassignedCards", "GetCardsByLabel",
            "GetMyTasks", "GetPublicBoards", "GetSharedBoards" };

        foreach (var name in readToolNames)
        {
            Assert.IsFalse(registry.IsWriteTool(name), $"'{name}' should not be a write tool");
        }
    }

    [TestMethod]
    public async Task ToolRegistry_WriteToolsMarkedAsWrite()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();

        var writeToolNames = new[] { "CreateBoard", "CreateCard", "MoveCard", "DeleteBoard",
            "CreateColumn", "AddLabel", "AssignCard", "ShareBoard", "RemoveBoardShare", "UpdateBoardVisibility" };

        foreach (var name in writeToolNames)
        {
            Assert.IsTrue(registry.IsWriteTool(name), $"'{name}' should be a write tool");
        }
    }

    [TestMethod]
    public async Task ToolRegistry_EachToolHasValidSchema()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();

        foreach (var tool in registry.AllTools)
        {
            var schema = tool.ProtocolTool.InputSchema;
            var raw = schema.GetRawText();
            Assert.IsTrue(raw.Contains("\"type\""), $"Tool '{tool.ProtocolTool.Name}' schema missing 'type'");
            Assert.IsTrue(raw.Contains("\"properties\""),
                $"Tool '{tool.ProtocolTool.Name}' schema missing 'properties'");
        }
    }

    [TestMethod]
    public async Task ToolRegistry_RegisteredToolNamesMatchProductionContract()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();
        var actualNames = registry.AllTools
            .Select(tool => tool.ProtocolTool.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();
        var expectedNames = typeof(ToolRegistry).Assembly.GetTypes()
            .Where(type => type.GetCustomAttributes(typeof(McpServerToolTypeAttribute), false).Length > 0)
            .SelectMany(type => type.GetMethods(
                BindingFlags.Public |
                BindingFlags.Instance |
                BindingFlags.DeclaredOnly))
            .Select(method => new
            {
                Method = method,
                Attribute = method.GetCustomAttributes(
                    typeof(McpServerToolAttribute), false)
                    .Cast<McpServerToolAttribute>()
                    .SingleOrDefault()
            })
            .Where(tool => tool.Attribute != null)
            .Select(tool => tool.Attribute!.Name ?? tool.Method.Name)
            .Order(StringComparer.Ordinal)
            .ToArray();

        CollectionAssert.AreEqual(expectedNames, actualNames,
            "ToolRegistry must expose every method decorated as a production MCP tool.");
        CollectionAssert.AreEqual(expectedNames, ToolRegistry.GetRegisteredToolNames().ToArray(),
            "Static tool discovery must match the production registry.");
        CollectionAssert.AreEqual(actualNames, registry.AllTools.Select(tool => tool.ProtocolTool.Name).ToArray(),
            "Production tools must be registered in stable ordinal order.");
        Assert.AreEqual(actualNames.Length, actualNames.Distinct(StringComparer.Ordinal).Count(),
            "Production tool names must be unique.");
    }

    [TestMethod]
    public async Task ToolRegistry_WhitelistIncludesOnlyEnabledTools()
    {
        await LoginAsAdmin();
        var enabledToolNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "CreateCard",
            "SearchCards"
        };

        var registry = new ToolRegistry(Server!.Services, enabledToolNames);

        CollectionAssert.AreEqual(
            new[] { "CreateCard", "SearchCards" },
            registry.AllTools.Select(tool => tool.ProtocolTool.Name).ToArray());
        Assert.IsTrue(registry.IsWriteTool("CreateCard"));
        Assert.IsFalse(registry.IsWriteTool("SearchCards"));
        Assert.IsNull(registry.GetTool("MoveCard"));
    }

    [TestMethod]
    public async Task ToolRegistry_EmptyWhitelistDisablesAllTools()
    {
        await LoginAsAdmin();

        var registry = new ToolRegistry(
            Server!.Services,
            new HashSet<string>(StringComparer.Ordinal));

        Assert.AreEqual(0, registry.AllTools.Count);
    }

    [TestMethod]
    public async Task ToolRegistry_UnknownWhitelistToolThrows()
    {
        await LoginAsAdmin();
        var enabledToolNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "UnknownTool"
        };

        var exception = Assert.ThrowsExactly<ArgumentException>(() =>
            new ToolRegistry(Server!.Services, enabledToolNames));

        StringAssert.Contains(exception.Message, "Unknown MCP tool name(s): UnknownTool.");
        Assert.AreEqual("enabledToolNames", exception.ParamName);
    }

    private static ClaudeResponse TextResponse(string text, string? reasoningContent = null) => new()
    {
        Content = [ClaudeContentBlock.TextBlock(text)],
        StopReason = "end_turn",
        ReasoningContent = reasoningContent
    };

    private static ClaudeResponse ToolUseResponse(
        string id,
        string name,
        Dictionary<string, object?> input) => new()
    {
        Content = [ClaudeContentBlock.ToolUse(id, name, input)],
        StopReason = "tool_use"
    };

    private static ClaudeResponse TruncatedToolUseResponse(
        string id,
        string name,
        Dictionary<string, object?> input) => new()
    {
        Content = [ClaudeContentBlock.ToolUse(id, name, input)],
        StopReason = "max_tokens"
    };

    [TestMethod]
    public async Task AgentService_TruncatedToolCallIsNotExecutedAndFeedsBackToModel()
    {
        var modelClient = new ScriptedAgentModelClient(
            TruncatedToolUseResponse("truncated-1", "BatchCreateCards", new()
            {
                ["columnId"] = 1
            }),
            TextResponse("Split into smaller batches."));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var adviceService = GetService<AdviceService>();

        var result = await service.RunDirectAsync(
            "admin",
            boardId,
            "Batch create cards",
            new AgentExecutionOptions { AutoApproveWrites = true });

        Assert.AreEqual(AgentState.Completed, result.Conversation.State);
        Assert.IsEmpty(result.ToolTraces, "A max_tokens truncated tool call must not be executed.");

        var assistant = result.Conversation.Messages.Single(message =>
            message.Role == "assistant" && message.ToolCalls is { Count: > 0 });
        Assert.AreEqual("truncated-1", assistant.ToolCalls!.Single().Id);
        var feedback = result.Conversation.Messages.Single(message =>
            message.Role == "tool" && message.ToolCallId == "truncated-1");
        StringAssert.Contains(feedback.Content!, "max_tokens");
        StringAssert.Contains(feedback.Content!, "5-8 cards");
        Assert.AreEqual(0, adviceService.GetPendingForConversation(result.Conversation.Id).Count);
        Assert.AreEqual("Split into smaller batches.", result.Conversation.Messages.Last().Content);
    }

    [TestMethod]
    public async Task AgentService_TruncatedToolCallDoesNotCreateAdviceWhenApprovalRequired()
    {
        // A truncated write tool call must not create pending advice; only the
        // complete follow-up call from the model should enter AwaitingApproval.
        var modelClient = new ScriptedAgentModelClient(
            TruncatedToolUseResponse("truncated-2", "BatchCreateCards", new()
            {
                ["columnId"] = 1
            }),
            ToolUseResponse("complete-2", "CreateBoard", new()
            {
                ["name"] = "Recovered board"
            }));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var adviceService = GetService<AdviceService>();

        var result = await service.RunDirectAsync(
            "admin",
            boardId,
            "Batch create cards",
            new AgentExecutionOptions());

        Assert.AreEqual(AgentState.AwaitingApproval, result.Conversation.State);
        Assert.IsEmpty(result.ToolTraces);
        var feedback = result.Conversation.Messages.Single(message =>
            message.Role == "tool" && message.ToolCallId == "truncated-2");
        StringAssert.Contains(feedback.Content!, "max_tokens");
        var pending = adviceService.GetPendingForConversation(result.Conversation.Id);
        Assert.HasCount(1, pending);
        Assert.AreEqual("CreateBoard", pending[0].ToolName);
        Assert.AreEqual("complete-2", pending[0].ToolCallId);
    }

    private async Task RestartServerWithModelClient(
        IAgentModelClient modelClient,
        TimeProvider? timeProvider = null)
    {
        if (Server != null)
        {
            await Server.StopAsync();
            Server.Dispose();
        }

        using var reservation = new TestPortReservation();
        Http.BaseAddress = new Uri($"http://localhost:{reservation.Port}");
        Server = await AppAsync<Startup>(
            [],
            port: reservation.Port,
            plugins: [new ServiceOverridePlugin(modelClient, timeProvider)]);
        try
        {
            reservation.ConfigureServer(Server);
            await Server.UpdateDbAsync<TemplateDbContext>();
            await Server.SeedAsync();
            await Server.StartAsync();
        }
        catch
        {
            Server.Dispose();
            Server = null;
            throw;
        }
    }

    private static async Task<AgentConversation> WaitForConversation(
        IAgentService service,
        Guid conversationId,
        Func<AgentState, bool> isTerminal)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            var conversation = service.GetConversation(conversationId);
            if (conversation != null && isTerminal(conversation.State))
            {
                return conversation;
            }

            await Task.Delay(20);
        }

        Assert.Fail($"Conversation {conversationId} did not reach the expected state within 10 seconds.");
        throw new InvalidOperationException("Unreachable");
    }

    private sealed class ServiceOverridePlugin(
        IAgentModelClient modelClient,
        TimeProvider? timeProvider) : IWebAppPlugin
    {
        public bool ShouldAddThisPlugin() => true;

        public Task PreServiceConfigure(WebApplicationBuilder builder) => Task.CompletedTask;

        public Task PostServiceConfigure(WebApplicationBuilder builder)
        {
            builder.Services.AddSingleton(modelClient);
            if (timeProvider != null)
            {
                builder.Services.AddSingleton(timeProvider);
            }
            return Task.CompletedTask;
        }

        public Task AppConfiguration(WebApplication builder) => Task.CompletedTask;
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed record AgentModelRequest(
        List<ClaudeMessage> Messages,
        List<ClaudeTool> Tools,
        AgentModelProfile ModelProfile);

    private sealed class ScriptedAgentModelClient(params object[] scriptedResults) : IAgentModelClient
    {
        private readonly Queue<object> _scriptedResults = new(scriptedResults);

        public List<AgentModelRequest> Requests { get; } = [];
        public List<CancellationToken> CancellationTokens { get; } = [];

        public Task<ClaudeResponse> SendAsync(
            string systemPrompt,
            List<ClaudeMessage> messages,
            List<ClaudeTool>? tools,
            CancellationToken cancellationToken = default,
            int maxTokens = 4096,
            AgentModelProfile modelProfile = AgentModelProfile.Chat)
        {
            Requests.Add(new AgentModelRequest(
                messages,
                tools ?? [],
                modelProfile));
            CancellationTokens.Add(cancellationToken);

            if (_scriptedResults.Count == 0)
            {
                throw new InvalidOperationException("No scripted model response remains.");
            }

            var result = _scriptedResults.Dequeue();
            return result switch
            {
                Exception exception => Task.FromException<ClaudeResponse>(exception),
                Func<CancellationToken, Task<ClaudeResponse>> response => response(cancellationToken),
                _ => Task.FromResult((ClaudeResponse)result)
            };
        }
    }

    // ── AdviceService ───────────────────────────────────────

    [TestMethod]
    public async Task AdviceService_CreateAndRetrieve()
    {
        await LoginAsAdmin();
        var service = GetService<AdviceService>();
        var conversationId = Guid.NewGuid();

        var advice = service.Create(
            conversationId: conversationId,
            toolName: "CreateCard",
            toolDisplayName: "Create Card",
            toolDescription: "Create a new card",
            parameters: new Dictionary<string, object?> { ["title"] = "Test" },
            parameterDisplay: "title: Test",
            toolCallId: "call_1");

        Assert.IsNotNull(advice);
        Assert.AreEqual(AdviceStatus.Pending, advice.Status);

        var retrieved = service.Get(advice.Id);
        Assert.IsNotNull(retrieved);
        Assert.AreEqual("CreateCard", retrieved.ToolName);

        var pending = service.GetPendingForConversation(conversationId);
        Assert.AreEqual(1, pending.Count);
    }

    [TestMethod]
    public async Task AdviceService_UpdateStatus()
    {
        await LoginAsAdmin();
        var service = GetService<AdviceService>();

        var advice = service.Create(Guid.NewGuid(), "TestTool", "Test", "Desc",
            new(), "", "call_1");

        service.UpdateStatus(advice.Id, AdviceStatus.Approved);
        Assert.AreEqual(AdviceStatus.Approved, service.Get(advice.Id)!.Status);

        service.SetResult(advice.Id, "Success", null);
        Assert.AreEqual(AdviceStatus.Executed, service.Get(advice.Id)!.Status);
    }

    [TestMethod]
    public async Task AdviceService_RemoveConversationAdvice()
    {
        await LoginAsAdmin();
        var service = GetService<AdviceService>();
        var cid = Guid.NewGuid();

        service.Create(cid, "T1", "T1", "", new(), "", "c1");
        service.Create(cid, "T2", "T2", "", new(), "", "c2");
        service.Create(Guid.NewGuid(), "T3", "T3", "", new(), "", "c3");

        service.RemoveConversationAdvice(cid);
        Assert.AreEqual(0, service.GetPendingForConversation(cid).Count);
    }

    // ── AgentService ────────────────────────────────────────

    [TestMethod]
    public async Task AgentModelClient_ResolvesToClaudeClient()
    {
        await LoginAsAdmin();

        var modelClient = GetService<IAgentModelClient>();
        var claudeClient = GetService<ClaudeClient>();

        Assert.IsInstanceOfType<ClaudeClient>(modelClient);
        Assert.AreSame(claudeClient, modelClient);
    }

    [TestMethod]
    public async Task AgentService_DirectExecutionReturnsConversationAndFixedTime()
    {
        var modelClient = new ScriptedAgentModelClient(TextResponse("Direct completed"));
        var fixedTime = new DateTimeOffset(2026, 8, 18, 9, 30, 0, TimeSpan.Zero);
        await RestartServerWithModelClient(modelClient, new FixedTimeProvider(fixedTime));
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var result = await service.RunDirectAsync(
            "admin",
            boardId,
            "Run directly",
            new AgentExecutionOptions());

        Assert.AreEqual(AgentState.Completed, result.Conversation.State);
        Assert.AreEqual("Direct completed", result.Conversation.Messages.Last().Content);
        Assert.AreEqual(fixedTime.UtcDateTime, result.Conversation.LastActivity);
        Assert.AreEqual(0, result.ToolTraces.Count);
        Assert.AreEqual(AgentModelProfile.Chat, modelClient.Requests.Single().ModelProfile);
        Assert.IsNull(service.GetConversation(result.Conversation.Id),
            "Direct execution must not add conversations to the Web conversation store.");
    }

    [TestMethod]
    public async Task AgentService_DirectExecutionExplicitlyAutoApprovesWritesAndReturnsTrace()
    {
        var modelClient = new ScriptedAgentModelClient(
            ToolUseResponse("direct-write-1", "CreateBoard", new()
            {
                ["name"] = "Direct Execution Board"
            }),
            TextResponse("Direct write completed"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var adviceService = GetService<AdviceService>();

        var result = await service.RunDirectAsync(
            "admin",
            boardId,
            "Create a board directly",
            new AgentExecutionOptions { AutoApproveWrites = true });

        Assert.AreEqual(AgentState.Completed, result.Conversation.State);
        Assert.AreEqual(1, result.ToolTraces.Count);
        Assert.AreEqual("direct-write-1", result.ToolTraces[0].ToolCallId);
        Assert.AreEqual("CreateBoard", result.ToolTraces[0].Name);
        Assert.AreEqual(1, result.ToolTraces[0].Loop);
        StringAssert.Contains(result.ToolTraces[0].Result, "Direct Execution Board");
        Assert.IsFalse(result.Conversation.Messages.Any(message => message.Role == "tool" &&
            message.ToolCallId == "direct-write-1" && string.IsNullOrWhiteSpace(message.Content)));
        var pendingAdvice = adviceService.GetPendingForConversation(result.Conversation.Id);
        Assert.AreEqual(0, pendingAdvice.Count);
        Assert.AreEqual(1, result.Conversation.Messages.Count(message =>
            message.Role == "tool" && message.ToolCallId == "direct-write-1"));
    }

    [TestMethod]
    public async Task AgentService_DirectExecutionDefaultDoesNotAutoApproveWrites()
    {
        var modelClient = new ScriptedAgentModelClient(
            ToolUseResponse("direct-pending-1", "CreateBoard", new()
            {
                ["name"] = "Pending Direct Board"
            }));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var result = await service.RunDirectAsync(
            "admin",
            boardId,
            "Propose creating a board",
            new AgentExecutionOptions());

        Assert.AreEqual(AgentState.AwaitingApproval, result.Conversation.State);
        Assert.AreEqual(0, result.ToolTraces.Count);
        Assert.AreEqual(1, result.Conversation.PendingAdviceIds.Count);
    }

    [TestMethod]
    public async Task AgentService_DirectExecutionCancellationReachesModelAndSetsErrorState()
    {
        var modelClient = new ScriptedAgentModelClient(
            new OperationCanceledException("Cancelled by test"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        using var cancellation = new CancellationTokenSource();

        var result = await service.RunDirectAsync(
            "admin",
            boardId,
            "Cancel this run",
            new AgentExecutionOptions(),
            cancellation.Token);

        Assert.AreEqual(AgentState.Error, result.Conversation.State);
        Assert.AreEqual("Cancelled by test", result.Conversation.ErrorMessage);
        Assert.AreEqual(1, result.Conversation.LoopCount);
        Assert.AreEqual(1, modelClient.CancellationTokens.Count);
        Assert.AreEqual(cancellation.Token, modelClient.CancellationTokens[0]);
    }

    [TestMethod]
    public async Task AgentService_TextResponseCompletesConversation()
    {
        var modelClient = new ScriptedAgentModelClient(
            TextResponse("Completed response", "reasoning"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "Hello");
        var conversation = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.Completed);

        Assert.AreEqual(1, modelClient.Requests.Count);
        Assert.AreEqual(AgentState.Completed, conversation.State);
        Assert.AreEqual(1, conversation.LoopCount);
        Assert.AreEqual("Completed response", conversation.Messages.Last().Content);
        Assert.AreEqual("reasoning", conversation.Messages.Last().ReasoningContent);
        Assert.IsTrue(modelClient.Requests[0].Tools.Count > 0);
    }

    [TestMethod]
    public async Task AgentService_ReadToolExecutesAndReturnsResultToModel()
    {
        var modelClient = new ScriptedAgentModelClient(
            ToolUseResponse("read-1", "GetUserBoards", new()),
            TextResponse("Read completed"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "List my boards");
        var conversation = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.Completed);

        Assert.AreEqual(2, modelClient.Requests.Count);
        Assert.AreEqual(2, conversation.LoopCount);
        var toolMessage = conversation.Messages.Single(message => message.Role == "tool");
        Assert.AreEqual("read-1", toolMessage.ToolCallId);
        Assert.IsFalse(string.IsNullOrWhiteSpace(toolMessage.Content));

        var secondRequestMessages = modelClient.Requests[1].Messages;
        var toolResult = secondRequestMessages
            .SelectMany(message => message.Content as List<ClaudeContentBlock> ?? [])
            .Single(block => block.Type == "tool_result");
        Assert.AreEqual("read-1", toolResult.ToolUseId);
        Assert.AreEqual(toolMessage.Content, toolResult.Content);
    }

    [TestMethod]
    public async Task AgentService_WriteToolWaitsForApprovalWithoutExecuting()
    {
        var modelClient = new ScriptedAgentModelClient(
            ToolUseResponse("write-1", "CreateBoard", new()
            {
                ["name"] = "Approval Contract Board"
            }));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var adviceService = GetService<AdviceService>();

        var conversationId = await service.StartRun("admin", boardId, "Create a board");
        var conversation = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.AwaitingApproval);

        Assert.AreEqual(1, modelClient.Requests.Count);
        Assert.AreEqual(1, conversation.LoopCount);
        Assert.AreEqual(AgentState.AwaitingApproval, conversation.State);
        Assert.AreEqual(1, conversation.PendingAdviceIds.Count);
        Assert.IsFalse(conversation.Messages.Any(message => message.Role == "tool"));

        var advice = adviceService.Get(conversation.PendingAdviceIds.Single());
        Assert.IsNotNull(advice);
        Assert.AreEqual(AdviceStatus.Pending, advice.Status);
        Assert.AreEqual("CreateBoard", advice.ToolName);
        Assert.AreEqual("write-1", advice.ToolCallId);
    }

    [TestMethod]
    public async Task AgentService_RejectedWriteReturnsToolResultAndResumes()
    {
        var modelClient = new ScriptedAgentModelClient(
            ToolUseResponse("write-reject-1", "CreateBoard", new()
            {
                ["name"] = "Rejected Board"
            }),
            TextResponse("Rejection acknowledged"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var adviceService = GetService<AdviceService>();

        var conversationId = await service.StartRun("admin", boardId, "Create a board");
        var awaitingApproval = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.AwaitingApproval);
        var adviceId = awaitingApproval.PendingAdviceIds.Single();

        service.RejectAdvice(conversationId, adviceId);
        var conversation = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.Completed);

        Assert.AreEqual(2, modelClient.Requests.Count);
        Assert.AreEqual(AdviceStatus.Rejected, adviceService.Get(adviceId)!.Status);
        Assert.AreEqual(0, conversation.PendingAdviceIds.Count);
        var rejectionResult = conversation.Messages.Single(message =>
            message.Role == "tool" && message.ToolCallId == "write-reject-1");
        Assert.AreEqual("REJECTED: User rejected this operation. Do not retry.", rejectionResult.Content);
        Assert.AreEqual("Rejection acknowledged", conversation.Messages.Last().Content);
    }

    [TestMethod]
    public async Task AgentService_ApproveAdviceTransitionsImmediatelyToThinkingAndCompletes()
    {
        var modelClient = new ScriptedAgentModelClient(
            ToolUseResponse("write-approve-1", "CreateBoard", new()
            {
                ["name"] = "Approved Board"
            }),
            TextResponse("Board Approved Board has been created."));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "Create Approved Board");
        var awaitingApproval = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.AwaitingApproval);
        var adviceId = awaitingApproval.PendingAdviceIds.Single();

        service.ApproveAdvice(conversationId, adviceId);
        // Must transition out of AwaitingApproval immediately before the background worker finishes,
        // otherwise an immediate GET /Agent/Status sees stale AwaitingApproval with empty PendingAdvice.
        Assert.AreNotEqual(AgentState.AwaitingApproval, awaitingApproval.State);

        var completed = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.Completed);
        Assert.AreEqual("Board Approved Board has been created.", completed.Messages.Last().Content);
    }

    [TestMethod]
    public async Task AgentService_MaximumLoopsCompletesWithGuidance()
    {
        var scriptedResponses = Enumerable.Range(1, 15)
            .Select(index => (object)ToolUseResponse($"read-{index}", "GetUserBoards", new()))
            .ToArray();
        var modelClient = new ScriptedAgentModelClient(scriptedResponses);
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "Keep reading");
        var conversation = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.Completed);

        Assert.AreEqual(15, modelClient.Requests.Count);
        Assert.AreEqual(15, conversation.LoopCount);
        Assert.AreEqual(0, modelClient.Requests[14].Tools.Count);
        Assert.AreEqual(
            "I've reached the maximum number of steps. Please refine your request or approve pending actions.",
            conversation.Messages.Last().Content);
    }

    [TestMethod]
    public async Task AgentService_FourteenToolRoundsSynthesizeFinalAnswerWithoutTools()
    {
        var scriptedResponses = Enumerable.Range(1, 14)
            .Select(index => (object)ToolUseResponse($"read-{index}", "GetUserBoards", new()))
            .Append(TextResponse("Here is the final synthesized board summary."))
            .ToArray();
        var modelClient = new ScriptedAgentModelClient(scriptedResponses);
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "Summarize my boards");
        var conversation = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.Completed);

        Assert.AreEqual(15, modelClient.Requests.Count);
        Assert.AreEqual(15, conversation.LoopCount);
        Assert.IsTrue(modelClient.Requests[13].Tools.Count > 0);
        Assert.AreEqual(0, modelClient.Requests[14].Tools.Count);
        var lastSynthesisMessage = modelClient.Requests[14].Messages[^1];
        Assert.AreEqual("user", lastSynthesisMessage.Role);
        var synthesisBlocks = (List<ClaudeContentBlock>)lastSynthesisMessage.Content;
        Assert.IsTrue(synthesisBlocks.Any(b => b.Type == "text" && b.Text != null && b.Text.Contains("<system-reminder>", StringComparison.Ordinal)));

        Assert.AreEqual("Here is the final synthesized board summary.", conversation.Messages.Last().Content);
        Assert.IsFalse(conversation.Messages.Any(m => m.Content != null && m.Content.Contains("tool step limit", StringComparison.OrdinalIgnoreCase)));
    }

    [TestMethod]
    public async Task AgentService_ModelFailureSetsErrorState()
    {
        const string errorMessage = "Scripted model failure";
        var modelClient = new ScriptedAgentModelClient(new InvalidOperationException(errorMessage));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "Hello");
        var conversation = await WaitForConversation(
            service,
            conversationId,
            state => state == AgentState.Error);

        Assert.AreEqual(1, modelClient.Requests.Count);
        Assert.AreEqual(AgentState.Error, conversation.State);
        Assert.AreEqual(errorMessage, conversation.ErrorMessage);
        Assert.AreEqual(1, conversation.LoopCount);
    }

    [TestMethod]
    public async Task AgentService_StartRun_CreatesConversation()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        const string userId = "admin";

        var conversationId = await service.StartRun(userId, boardId, "Hello");

        var conversation = service.GetConversation(conversationId)!;
        Assert.AreEqual(userId, conversation.UserId);
        Assert.AreEqual(boardId, conversation.BoardId);
        Assert.IsTrue(conversation.Messages.Count >= 3); // system + meta reminder + user
        Assert.AreEqual("system", conversation.Messages[0].Role);
        Assert.AreEqual("user", conversation.Messages[1].Role);
        Assert.IsTrue(conversation.Messages[1].IsMeta);
        StringAssert.Contains(conversation.Messages[1].Content, "This conversation is about a Kanban board application");
        Assert.AreEqual("user", conversation.Messages.Last().Role);
        Assert.AreEqual("Hello", conversation.Messages.Last().Content);
        Assert.IsFalse(conversation.Messages.Last().IsMeta);
    }

    [TestMethod]
    public async Task AgentService_GetConversation_NotFoundReturnsNull()
    {
        await LoginAsAdmin();
        var service = GetService<IAgentService>();
        Assert.IsNull(service.GetConversation(Guid.NewGuid()));
    }

    [TestMethod]
    public async Task AgentService_CancelRun_RemovesConversation()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "Hello");
        Assert.IsNotNull(service.GetConversation(conversationId));

        service.CancelRun(conversationId);
        Assert.IsNull(service.GetConversation(conversationId));
    }

    [TestMethod]
    public async Task AgentService_CancelRunningModelPreservesOtherSessionsAndHistory()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelClient = new ScriptedAgentModelClient(
            (Func<CancellationToken, Task<ClaudeResponse>>)(async token =>
            {
                started.SetResult(token);
                await Task.Delay(TimeSpan.FromSeconds(15), token);
                return TextResponse("Must not complete");
            }), TextResponse("Other session completed"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var cancelledId = await service.StartRun("admin", boardId, "Cancel my running request");
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var otherId = await service.StartRun("admin", boardId, "Independent request");

        service.CancelRun(cancelledId);
        var other = await WaitForConversation(service, otherId, state => state == AgentState.Completed);

        Assert.IsTrue(token.IsCancellationRequested);
        Assert.IsNull(service.GetConversation(cancelledId));
        var history = await service.GetConversationAsync(cancelledId, "admin");
        Assert.IsNotNull(history);
        Assert.AreEqual(AgentState.Error, history.State);
        Assert.AreEqual("Conversation cancelled.", history.ErrorMessage);
        Assert.AreEqual("Other session completed", other.Messages.Last().Content);
        Assert.AreEqual(2, modelClient.Requests.Count);
        Assert.IsFalse(modelClient.CancellationTokens[1].IsCancellationRequested);
    }

    [TestMethod]
    public async Task AgentService_CancelDiscardsLateModelToolCalls()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ClaudeResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelClient = new ScriptedAgentModelClient(
            (Func<CancellationToken, Task<ClaudeResponse>>)(_ =>
            {
                started.SetResult();
                return response.Task; // Deliberately simulate an upstream that ignores cancellation.
            }), TextResponse("Independent request completed"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var cancelledId = await service.StartRun("admin", boardId, "Cancel before the model responds");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        service.CancelRun(cancelledId);
        response.SetResult(ToolUseResponse("late-write", "CreateBoard", new() { ["name"] = "Late board" }));
        var otherId = await service.StartRun("admin", boardId, "Keep working");
        await WaitForConversation(service, otherId, state => state == AgentState.Completed);

        Assert.AreEqual(0, GetService<AdviceService>().GetPendingForConversation(cancelledId).Count);
        var history = await service.GetConversationAsync(cancelledId, "admin");
        Assert.IsNotNull(history);
        Assert.AreEqual(AgentState.Error, history.State);
        Assert.AreEqual("Conversation cancelled.", history.ErrorMessage);
        Assert.IsFalse(history.Messages.Any(message => message.ToolCalls?.Count > 0));
        Assert.AreEqual(2, modelClient.Requests.Count);
    }

    [TestMethod]
    public async Task AgentService_CancelQueuedConversationDoesNotCallModel()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ClaudeResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelClient = new ScriptedAgentModelClient(
            (Func<CancellationToken, Task<ClaudeResponse>>)(_ =>
            {
                started.SetResult();
                return response.Task;
            }), TextResponse("Last request completed"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var firstId = await service.StartRun("admin", boardId, "First request");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var cancelledId = await service.StartRun("admin", boardId, "Queued request");
        service.CancelRun(cancelledId);
        response.SetResult(TextResponse("First request completed"));
        var lastId = await service.StartRun("admin", boardId, "Last request");
        await WaitForConversation(service, lastId, state => state == AgentState.Completed);

        Assert.AreEqual(2, modelClient.Requests.Count);
        Assert.AreEqual(AgentState.Completed, service.GetConversation(firstId)!.State);
        Assert.IsNull(service.GetConversation(cancelledId));
        var history = await service.GetConversationAsync(cancelledId, "admin");
        Assert.IsNotNull(history);
        Assert.AreEqual("Conversation cancelled.", history.ErrorMessage);
    }

    [TestMethod]
    public async Task AgentService_CancelApprovalResumptionReachesModel()
    {
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelClient = new ScriptedAgentModelClient(
            ToolUseResponse("approved-write", "CreateBoard", new() { ["name"] = "Approved board" }),
            (Func<CancellationToken, Task<ClaudeResponse>>)(async token =>
            {
                started.SetResult(token);
                await Task.Delay(TimeSpan.FromSeconds(15), token);
                return TextResponse("Must not complete");
            }), TextResponse("Other request completed"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var cancelledId = await service.StartRun("admin", boardId, "Create a board");
        var conversation = await WaitForConversation(service, cancelledId, state => state == AgentState.AwaitingApproval);
        var advice = GetService<AdviceService>().GetPendingForConversation(conversation.Id).Single();
        service.ApproveAdvice(cancelledId, advice.Id);
        var token = await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        service.CancelRun(cancelledId);
        var otherId = await service.StartRun("admin", boardId, "Independent request");
        await WaitForConversation(service, otherId, state => state == AgentState.Completed);

        Assert.IsTrue(token.IsCancellationRequested);
        var history = await service.GetConversationAsync(cancelledId, "admin");
        Assert.IsNotNull(history);
        Assert.AreEqual("Conversation cancelled.", history.ErrorMessage);
        Assert.AreEqual(AgentState.Error, history.State);
        Assert.AreEqual(0, GetService<AdviceService>().GetPendingForConversation(cancelledId).Count);
        Assert.AreEqual(3, modelClient.Requests.Count);
    }

    [TestMethod]
    public async Task AgentService_CancelledHistoryCanResumeWithoutOldRunOverwritingIt()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ClaudeResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelClient = new ScriptedAgentModelClient(
            (Func<CancellationToken, Task<ClaudeResponse>>)(_ =>
            {
                started.SetResult();
                return response.Task;
            }), TextResponse("Resumed request completed"), TextResponse("Barrier completed"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var id = await service.StartRun("admin", boardId, "First request");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        service.CancelRun(id);
        // ListAsync uses a fresh context; wait until cancellation is durably recorded.
        for (var attempt = 0; attempt < 500; attempt++)
        {
            var session = (await service.ListSessionsAsync("admin")).Single(item => item.Id == id);
            if (session.State == nameof(AgentState.Error)) break;
            await Task.Delay(20);
        }
        var resumedId = await service.ContinueRunAsync(id, "admin", "Continue deliberately");
        response.SetResult(TextResponse("Late old response"));
        Assert.AreEqual(id, resumedId);
        var barrier = await service.StartRun("admin", boardId, "Barrier");
        await WaitForConversation(service, barrier, state => state == AgentState.Completed);
        var history = await service.GetConversationAsync(id, "admin");
        Assert.IsNotNull(history);
        Assert.AreEqual(AgentState.Completed, history.State);
        Assert.AreEqual("Resumed request completed", history.Messages.Last().Content);
        Assert.IsFalse(history.Messages.Any(message => message.Content == "Late old response"));
        Assert.IsFalse(modelClient.CancellationTokens[1].IsCancellationRequested);
    }

    [TestMethod]
    public async Task AgentService_ResumingCancelledQueueDoesNotExecuteTheOldQueuedCallback()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var response = new TaskCompletionSource<ClaudeResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var modelClient = new ScriptedAgentModelClient(
            (Func<CancellationToken, Task<ClaudeResponse>>)(_ =>
            {
                started.SetResult();
                return response.Task;
            }), TextResponse("Resumed once"), TextResponse("Barrier completed"));
        await RestartServerWithModelClient(modelClient);
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        await service.StartRun("admin", boardId, "Keep queue occupied");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var id = await service.StartRun("admin", boardId, "Queued then cancelled");
        service.CancelRun(id);
        for (var attempt = 0; attempt < 500; attempt++)
        {
            var session = (await service.ListSessionsAsync("admin")).Single(item => item.Id == id);
            if (session.State == nameof(AgentState.Error)) break;
            await Task.Delay(20);
        }
        var resumed = await service.ContinueRunAsync(id, "admin", "Resume this queued conversation");
        response.SetResult(TextResponse("Queue released"));
        Assert.AreEqual(id, resumed);
        var barrier = await service.StartRun("admin", boardId, "Barrier");
        await WaitForConversation(service, barrier, state => state == AgentState.Completed);

        Assert.AreEqual(3, modelClient.Requests.Count);
        Assert.AreEqual("Resumed once", service.GetConversation(id)!.Messages.Last().Content);
    }

    // ── AgentController ─────────────────────────────────────

    [TestMethod]
    public async Task AgentController_Unauthenticated_ReturnsRedirect()
    {
        var response = await Http.GetAsync($"/Agent/Status?conversationId={Guid.NewGuid()}");
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
        StringAssert.Contains(response.Headers.Location!.OriginalString, "Login");
    }

    [TestMethod]
    public async Task AgentController_SendMessage_RequiresAuth()
    {
        var response = await Http.PostAsync("/Agent/SendMessage",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_Status_RequiresAuth()
    {
        var response = await Http.GetAsync($"/Agent/Status?conversationId={Guid.NewGuid()}");
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_ApproveAdvice_RequiresAuth()
    {
        var response = await Http.PostAsync(
            $"/Agent/ApproveAdvice?conversationId={Guid.NewGuid()}&adviceId={Guid.NewGuid()}",
            new StringContent("", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_RejectAdvice_RequiresAuth()
    {
        var response = await Http.PostAsync(
            $"/Agent/RejectAdvice?conversationId={Guid.NewGuid()}&adviceId={Guid.NewGuid()}",
            new StringContent("", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_ApproveAll_RequiresAuth()
    {
        var response = await Http.PostAsync(
            $"/Agent/ApproveAll?conversationId={Guid.NewGuid()}",
            new StringContent("", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_Cancel_RequiresAuth()
    {
        var response = await Http.PostAsync(
            $"/Agent/Cancel?conversationId={Guid.NewGuid()}",
            new StringContent("", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_Status_NonExistentConversation()
    {
        await LoginAsAdmin();
        var response = await Http.GetAsync($"/Agent/Status?conversationId={Guid.NewGuid()}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_SendMessage_InvalidBoard()
    {
        await LoginAsAdmin();
        var token = await GetAntiCsrfToken("/");
        var json = JsonSerializer.Serialize(new { boardId = 99999, message = "Hello" });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        content.Headers.Add("RequestVerificationToken", token);

        var response = await Http.PostAsync("/Agent/SendMessage", content);
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_SendMessage_WithValidBoard()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var token = await GetAntiCsrfToken("/");
        var json = JsonSerializer.Serialize(new { boardId, message = "What cards do I have?" });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        content.Headers.Add("RequestVerificationToken", token);

        var response = await Http.PostAsync("/Agent/SendMessage", content);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.IsTrue(result.TryGetProperty("ConversationId", out _));
    }

    [TestMethod]
    public async Task AgentController_OtherUserCannotAccessConversation()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var token = await GetAntiCsrfToken("/");

        var json = JsonSerializer.Serialize(new { boardId, message = "Hello" });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        content.Headers.Add("RequestVerificationToken", token);
        var sendResponse = await Http.PostAsync("/Agent/SendMessage", content);
        Assert.AreEqual(HttpStatusCode.OK, sendResponse.StatusCode);
        var sendResult = JsonSerializer.Deserialize<JsonElement>(
            await sendResponse.Content.ReadAsStringAsync());
        var conversationId = sendResult.GetProperty("ConversationId").GetString()!;

        var statusResponse = await Http.GetAsync($"/Agent/Status?conversationId={conversationId}");
        Assert.AreEqual(HttpStatusCode.OK, statusResponse.StatusCode);

        var agentService = GetService<IAgentService>();
        var conversation = agentService.GetConversation(Guid.Parse(conversationId))!;

        var adminEmail = "admin@default.com";
        using var scope = Server!.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<User>>();
        var adminUser = await userManager.FindByEmailAsync(adminEmail);
        Assert.AreEqual(adminUser!.Id, conversation.UserId,
            "Conversation should belong to the admin user");
    }

    // ── Durable session history ─────────────────────────────

    [TestMethod]
    public async Task AgentSessionHistoryService_PersistsTitleTranscriptAndUpdates()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var adminId = await GetUserIdAsync("admin@default.com");
        var conversation = new AgentConversation
        {
            UserId = adminId,
            BoardId = boardId,
            State = AgentState.Completed,
            LastActivity = new DateTime(2026, 9, 10, 8, 0, 0, DateTimeKind.Utc),
            Messages =
            [
                new ToolMessagesItem { Role = "system", Content = "hidden" },
                new ToolMessagesItem { Role = "user", Content = "  Show   my\n current cards  " },
                new ToolMessagesItem { Role = "assistant", Content = "Here they are." }
            ]
        };

        await SaveSessionAsync(conversation);
        var loaded = await LoadSessionAsync(conversation.Id, adminId);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(boardId, loaded.BoardId);
        Assert.AreEqual(AgentState.Completed, loaded.State);
        Assert.AreEqual(3, loaded.Messages.Count);

        using var verifyScope = Server!.Services.CreateScope();
        var stored = await verifyScope.ServiceProvider.GetRequiredService<TemplateDbContext>()
            .AgentSessions.SingleAsync(session => session.Id == conversation.Id);
        Assert.AreEqual("Show my current cards", stored.Title);
        var creationTime = stored.CreationTime;

        conversation.State = AgentState.Error;
        conversation.ErrorMessage = "Model unavailable";
        conversation.LastActivity = conversation.LastActivity.AddMinutes(1);
        conversation.Messages.Add(new ToolMessagesItem { Role = "assistant", Content = "Please retry." });
        await SaveSessionAsync(conversation);

        using var updatedScope = Server.Services.CreateScope();
        var updated = await updatedScope.ServiceProvider.GetRequiredService<TemplateDbContext>()
            .AgentSessions.SingleAsync(session => session.Id == conversation.Id);
        Assert.AreEqual("Show my current cards", updated.Title);
        Assert.AreEqual(creationTime, updated.CreationTime);
        Assert.AreEqual("Error", updated.State);
        Assert.AreEqual("Model unavailable", updated.ErrorMessage);
    }

    [TestMethod]
    public async Task AgentSessionHistoryService_ListsOwnersSessionsAndHidesOthers()
    {
        await LoginAsAdmin();
        var adminId = await GetUserIdAsync("admin@default.com");
        var (otherEmail, _) = await RegisterAndLoginAsync();
        var otherId = await GetUserIdAsync(otherEmail);
        await LogoutAsync();
        await LoginAsAdmin();

        var older = CreateCompletedConversation(adminId, "Older", DateTime.UtcNow.AddMinutes(-2));
        var newer = CreateCompletedConversation(adminId, "Newer", DateTime.UtcNow.AddMinutes(-1));
        var privateSession = CreateCompletedConversation(otherId, "Private", DateTime.UtcNow);
        await SaveSessionAsync(older);
        await SaveSessionAsync(newer);
        await SaveSessionAsync(privateSession);

        using var scope = Server!.Services.CreateScope();
        var history = scope.ServiceProvider.GetRequiredService<AgentSessionHistoryService>();
        var sessions = await history.ListAsync(adminId);
        var seededSessions = sessions.Where(item => item.Id == newer.Id || item.Id == older.Id).ToList();
        CollectionAssert.AreEqual(new[] { newer.Id, older.Id }, seededSessions.Select(item => item.Id).ToArray());
        Assert.IsNull(await history.LoadAsync(privateSession.Id, adminId));
    }

    [TestMethod]
    public async Task AgentSessionHistoryService_InterruptedSessionLoadsAsError()
    {
        await LoginAsAdmin();
        var adminId = await GetUserIdAsync("admin@default.com");
        var conversation = new AgentConversation
        {
            UserId = adminId,
            State = AgentState.AwaitingApproval,
            Messages = [new ToolMessagesItem { Role = "user", Content = "Create a card" }]
        };
        await SaveSessionAsync(conversation);

        var loaded = await LoadSessionAsync(conversation.Id, adminId);
        Assert.IsNotNull(loaded);
        Assert.AreEqual(AgentState.Error, loaded.State);
        Assert.AreEqual("Conversation was interrupted by a server restart.", loaded.ErrorMessage);
        Assert.AreEqual("Create a card", loaded.Messages.Single().Content);
    }

    [TestMethod]
    public async Task AgentController_SessionsAndStatusLoadPersistedConversation()
    {
        await LoginAsAdmin();
        var adminId = await GetUserIdAsync("admin@default.com");
        var conversation = CreateCompletedConversation(adminId, "Persisted browser session", DateTime.UtcNow);
        conversation.Messages.Add(new ToolMessagesItem { Role = "assistant", Content = "Persisted answer" });
        await SaveSessionAsync(conversation);

        var sessions = await Http.GetAsync("/Agent/Sessions");
        var sessionBody = await sessions.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, sessions.StatusCode);
        StringAssert.Contains(sessionBody, "Persisted browser session");

        var status = await Http.GetAsync($"/Agent/Status?conversationId={conversation.Id}");
        var statusBody = await status.Content.ReadAsStringAsync();
        Assert.AreEqual(HttpStatusCode.OK, status.StatusCode);
        StringAssert.Contains(statusBody, "Persisted answer");
    }

    [TestMethod]
    public async Task AgentController_Sessions_RequiresAuth()
    {
        var response = await Http.GetAsync("/Agent/Sessions");
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    // ── KanbanAccessService ─────────────────────────────────

    [TestMethod]
    public async Task KanbanAccessService_OwnerHasFullAccess()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        using var scope = Server!.Services.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<KanbanAccessService>();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var board = await db.KanbanBoards.FindAsync(boardId);
        var adminUserId = db.Users.First(u => u.Email == "admin@default.com").Id;

        Assert.IsTrue(await access.HasReadAccess(board!, adminUserId));
        Assert.IsTrue(await access.HasEditAccess(board!, adminUserId));
    }

    [TestMethod]
    public async Task KanbanAccessService_NonOwnerCannotEdit()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        using var scope = Server!.Services.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<KanbanAccessService>();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var board = await db.KanbanBoards.FindAsync(boardId);

        var otherUserId = Guid.NewGuid().ToString();
        Assert.IsFalse(await access.HasReadAccess(board!, otherUserId));
        Assert.IsFalse(await access.HasEditAccess(board!, otherUserId));
    }

    [TestMethod]
    public async Task KanbanAccessService_PublicBoardReadableByAnyone()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        using var scope = Server!.Services.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<KanbanAccessService>();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var board = await db.KanbanBoards.FindAsync(boardId);
        board!.IsPublic = true;
        await db.SaveChangesAsync();

        var strangerId = Guid.NewGuid().ToString();
        Assert.IsTrue(await access.HasReadAccess(board, strangerId));
        Assert.IsFalse(await access.HasEditAccess(board, strangerId));
    }

    // ── Privilege escalation prevention ───────────────────

    [TestMethod]
    public async Task ToolSchemas_DoNotExposeUserId()
    {
        // Verify that tool schemas do NOT expose userId — CurrentUserService
        // is registered in DI so MCP SDK excludes it from the generated schema.
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();

        foreach (var tool in registry.AllTools)
        {
            var raw = tool.ProtocolTool.InputSchema.GetRawText();
            // Neither "userId" string parameter nor CurrentUserService should appear
            Assert.IsFalse(raw.Contains("\"userId\""),
                $"Tool '{tool.ProtocolTool.Name}' should not expose userId in its schema.");
        }
    }

    [TestMethod]
    public async Task SearchUsers_GlobalSearch_ReturnsAllUsers()
    {
        // SearchUsers is global — it returns all users in the system.
        // This is safe because userId is injected via CurrentUserService and
        // board access is enforced by KanbanAccessService at the tool level.
        // Knowing another user's ID does not enable impersonation.
        await LoginAsAdmin();

        // Register two users who have no board relationship with admin
        var (user2Email, _) = await RegisterAndLoginAsync();
        var (user3Email, _) = await RegisterAndLoginAsync();

        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);
        var user3 = db.Users.First(u => u.Email == user3Email);

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var userLookupTools = scope.ServiceProvider.GetRequiredService<UserLookupTools>();

        // Search with empty query — should return all users (global search)
        var result = await userLookupTools.SearchUsers(query: "");

        // Should include admin, user2, and user3 (all global users)
        StringAssert.Contains(result, adminUser.Id, "Should include admin");
        StringAssert.Contains(result, user2.Id, "Should include user2 (global search)");
        StringAssert.Contains(result, user3.Id, "Should include user3 (global search)");
    }

    [TestMethod]
    public async Task AgentService_ConversationUserIdMatchesAuthenticatedUser()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("fake-attacker-id", boardId,
            "Create a board for user X");

        // Even though the caller passed "fake-attacker-id", the conversation
        // should have recorded the actual authenticated user — the controller
        // is responsible for passing the real userId. This test verifies
        // the conversation stores whatever userId is passed to StartRun.
        var conversation = service.GetConversation(conversationId)!;
        // StartRun accepts whatever userId is given — it's the controller's job to pass the real one.
        // In production, AgentController passes userManager.GetUserId(User).
        Assert.AreEqual("fake-attacker-id", conversation.UserId,
            "StartRun stores the userId it receives; controller must pass authenticated userId");
    }

    [TestMethod]
    public async Task AgentController_SendMessage_UsesAuthenticatedUserId()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var token = await GetAntiCsrfToken("/");

        var json = JsonSerializer.Serialize(new { boardId, message = "Show my boards" });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        content.Headers.Add("RequestVerificationToken", token);

        var response = await Http.PostAsync("/Agent/SendMessage", content);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<JsonElement>(body);
        var conversationId = result.GetProperty("ConversationId").GetString()!;

        var agentService = GetService<IAgentService>();
        var conversation = agentService.GetConversation(Guid.Parse(conversationId))!;

        // The conversation's UserId must match the authenticated admin user, not any LLM-supplied value
        var adminEmail = "admin@default.com";
        using var scope = Server!.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<User>>();
        var adminUser = await userManager.FindByEmailAsync(adminEmail);
        Assert.AreEqual(adminUser!.Id, conversation.UserId,
            "Conversation UserId must match the authenticated user, not the LLM's input");
    }

    [TestMethod]
    public async Task KanbanAgent_CannotAccessOtherUserPrivateBoard()
    {
        // User1 (admin) creates a private board
        await LoginAsAdmin();
        await CreateBoardAndFirstColumnAsync();

        // User2 registers and creates their own private board
        await RegisterAndLoginAsync();
        var token = await GetAntiCsrfToken("/");
        var createResponse = await Http.PostAsync("/Kanban/CreateBoard",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "name", $"User2 Private Board {Guid.NewGuid():N}" },
                { "__RequestVerificationToken", token }
            }));
        Assert.AreEqual(HttpStatusCode.Found, createResponse.StatusCode);
        var location = createResponse.Headers.Location!.OriginalString;
        var user2BoardId = int.Parse(
            location[(location.IndexOf("boardId=", StringComparison.Ordinal) + 8)..].Split('&', '/').First());

        // User1 (admin) tries to access user2's private board via agent
        await LoginAsAdmin();
        var agentToken = await GetAntiCsrfToken("/");
        var json = JsonSerializer.Serialize(new { boardId = user2BoardId, message = "Show me this board" });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        content.Headers.Add("RequestVerificationToken", agentToken);

        var agentResponse = await Http.PostAsync("/Agent/SendMessage", content);
        // Forbid() returns a redirect (302) to the access-denied path.
        // The agent should not be able to access another user's private board.
        Assert.AreEqual(HttpStatusCode.Redirect, agentResponse.StatusCode,
            $"Agent should not allow accessing another user's private board. Got: {agentResponse.StatusCode}");
    }

    [TestMethod]
    public async Task AgentService_StartRun_UserIdPreserved()
    {
        // Verify that StartRun preserves the userId and boardId correctly
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var agentService = GetService<IAgentService>();

        using var scope = Server!.Services.CreateScope();
        var userManager = scope.ServiceProvider.GetRequiredService<Microsoft.AspNetCore.Identity.UserManager<User>>();
        var adminUser = await userManager.FindByEmailAsync("admin@default.com");
        var realUserId = adminUser!.Id;

        var conversationId = await agentService.StartRun(realUserId, boardId, "Hello");
        var conversation = agentService.GetConversation(conversationId)!;
        Assert.AreEqual(realUserId, conversation.UserId);
        Assert.AreEqual(boardId, conversation.BoardId);

        // Verify system prompt no longer exposes userId for tool use
        var systemMsg = conversation.Messages.FirstOrDefault(m => m.Role == "system");
        Assert.IsNotNull(systemMsg);
        Assert.IsFalse(systemMsg.Content!.Contains($"The current user ID is \"{realUserId}\""),
            "System prompt should NOT expose raw userId since it's server-injected");
        StringAssert.Contains(systemMsg.Content, "The server handles identity automatically",
            "System prompt should explain that identity is handled server-side");
    }

    // ── Continuous conversation ─────────────────────────

    [TestMethod]
    public async Task AgentService_ContinueRun_ExtendsConversation()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "First message");
        var conversation = service.GetConversation(conversationId)!;
        var originalCount = conversation.Messages.Count;
        Assert.IsTrue(originalCount >= 2); // system + user (plus possibly assistant from background task)

        // Simulate completion
        conversation.State = AgentState.Completed;

        // Continue with a follow-up
        var result = service.ContinueRun(conversationId, "admin", "Follow-up question");
        Assert.IsNotNull(result);
        Assert.AreEqual(conversationId, result.Value);

        var continued = service.GetConversation(conversationId)!;
        Assert.AreEqual(AgentState.Thinking, continued.State);
        Assert.AreEqual(originalCount + 1, continued.Messages.Count); // +1: follow-up user message (system-reminder no longer re-injected)
        Assert.AreEqual("Follow-up question", continued.Messages.Last().Content);
    }

    [TestMethod]
    public async Task AgentService_ContinueRun_WrongUserReturnsNull()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "Hello");
        var conversation = service.GetConversation(conversationId)!;
        conversation.State = AgentState.Completed;

        // Different user tries to continue
        var result = service.ContinueRun(conversationId, "different-user", "Hijack");
        Assert.IsNull(result, "Different user should not be able to continue another's conversation");
    }

    [TestMethod]
    public async Task AgentService_ContinueRun_StillThinkingReturnsNull()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        var conversationId = await service.StartRun("admin", boardId, "Hello");
        // State is Thinking (not yet completed)

        var result = service.ContinueRun(conversationId, "admin", "Are you done yet?");
        Assert.IsNull(result, "Should not continue while conversation is still thinking");
    }

    [TestMethod]
    public async Task AgentController_ContinueRun_ViaSendMessageEndpoint()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var token = await GetAntiCsrfToken("/");

        // Start first message
        var json1 = JsonSerializer.Serialize(
            new { boardId, message = "Hello" });
        var content1 = new StringContent(json1, Encoding.UTF8, "application/json");
        content1.Headers.Add("RequestVerificationToken", token);
        var resp1 = await Http.PostAsync("/Agent/SendMessage", content1);
        Assert.AreEqual(HttpStatusCode.OK, resp1.StatusCode);
        var body1 = await resp1.Content.ReadAsStringAsync();
        var convId = JsonSerializer.Deserialize<JsonElement>(body1)
            .GetProperty("ConversationId").GetString()!;

        // Complete the conversation manually
        var agentService = GetService<IAgentService>();
        var conversation = agentService.GetConversation(Guid.Parse(convId))!;
        conversation.State = AgentState.Completed;

        // Continue with same conversationId
        var json2 = $"{{ \"boardId\": {boardId}, \"message\": \"Follow-up\", \"conversationId\": \"{convId}\" }}";
        var content2 = new StringContent(json2, Encoding.UTF8, "application/json");
        content2.Headers.Add("RequestVerificationToken", token);
        var resp2 = await Http.PostAsync("/Agent/SendMessage", content2);
        Assert.AreEqual(HttpStatusCode.OK, resp2.StatusCode);
        var body2 = await resp2.Content.ReadAsStringAsync();
        var convId2 = JsonSerializer.Deserialize<JsonElement>(body2)
            .GetProperty("ConversationId").GetString()!;

        // Same conversation should be reused
        Assert.AreEqual(convId, convId2, "Continue should return the same conversation ID");
    }

    // ── Share tools ──────────────────────────────────────

    [TestMethod]
    public async Task ShareWriteTools_ShareBoardAndGetShares()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        // Register target user
        var (userEmail, _) = await RegisterAndLoginAsync();
        await LoginAsAdmin();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var targetUser = db.Users.First(u => u.Email == userEmail);

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        // Share board
        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
        var shareResult = await shareTools.ShareBoard(boardId, targetUser.Id, null, "ReadOnly");
        StringAssert.Contains(shareResult, "shared with user");

        // Get shares
        var userLookupTools = scope.ServiceProvider.GetRequiredService<UserLookupTools>();
        var sharesResult = await userLookupTools.GetBoardShares(boardId);
        StringAssert.Contains(sharesResult, targetUser.Id);
        StringAssert.Contains(sharesResult, "ReadOnly");

        // Share ID should be in the result for removal (format: "Share #<guid>: User:...")
        var shareIdStr = sharesResult.Split("Share #")[1].Split(":")[0];
        var shareId = Guid.Parse(shareIdStr);

        // Remove share
        var removeResult = await shareTools.RemoveBoardShare(shareId);
        StringAssert.Contains(removeResult, "Share removed");
    }

    [TestMethod]
    public async Task ShareWriteTools_OnlyOwnerCanShare()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        // Register a non-owner user
        var (otherEmail, _) = await RegisterAndLoginAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var otherUser = db.Users.First(u => u.Email == otherEmail);
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = otherUser.Id;

        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
        var result = await shareTools.ShareBoard(boardId, adminUser.Id, null, "ReadOnly");

        // Non-owner should not be able to share
        StringAssert.Contains(result, "Only the board owner");
    }

    [TestMethod]
    public async Task ShareWriteTools_UpdateBoardVisibility()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();

        var result = await shareTools.UpdateBoardVisibility(boardId, true);
        StringAssert.Contains(result, "public");

        var board = await db.KanbanBoards.FindAsync(boardId);
        Assert.IsTrue(board!.IsPublic);

        result = await shareTools.UpdateBoardVisibility(boardId, false);
        StringAssert.Contains(result, "private");

        await db.Entry(board).ReloadAsync();
        Assert.IsFalse(board.IsPublic);
    }

    [TestMethod]
    public async Task ShareWriteTools_NormalizesSentinelValues()
    {
        // Verifies that LLM placeholder values like "None", "null", "string" are treated as null
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        // Register a second user
        var (user2Email, _) = await RegisterAndLoginAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();

        // Case 1: targetRoleId = "None" → should be normalized to null and succeed
        var result = await shareTools.ShareBoard(boardId, user2.Id, "None", "ReadOnly");
        StringAssert.Contains(result, "shared with user", "Should treat 'None' as null for targetRoleId");

        // Case 2: targetUserId = "null" → should be normalized to null and fail (both null)
        result = await shareTools.ShareBoard(boardId, "null", "None", "ReadOnly");
        StringAssert.Contains(result, "Error: You must specify exactly one");

        // Case 3: targetRoleId = "string" → should be normalized to null
        result = await shareTools.ShareBoard(boardId, user2.Id, "string", "Editable");
        StringAssert.Contains(result, "This user or role already has access");
    }

    [TestMethod]
    public async Task ShareWriteTools_BothIdsProvidedReturnsError()
    {
        // Verifies that providing both targetUserId and targetRoleId returns a clear error
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        // Register a second user and add them
        var (user2Email, _) = await RegisterAndLoginAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
        var result = await shareTools.ShareBoard(boardId, user2.Id, "some-role-id", "ReadOnly");

        StringAssert.Contains(result, "Error: You must specify exactly one");
        StringAssert.Contains(result, "not both");
    }

    [TestMethod]
    public async Task ShareWriteTools_WhitespaceIdsTreatedAsNull()
    {
        // Verifies that whitespace-only strings are treated as null
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        var (user2Email, _) = await RegisterAndLoginAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();

        // targetRoleId = whitespace → treated as null, share with user works
        var result = await shareTools.ShareBoard(boardId, user2.Id, "   ", "ReadOnly");
        StringAssert.Contains(result, "shared with user");

        // Both whitespace → error
        result = await shareTools.ShareBoard(boardId, "  ", "  ", "ReadOnly");
        StringAssert.Contains(result, "Error: You must specify exactly one");
    }

    [TestMethod]
    public async Task ShareWriteTools_UndefinedAndNullLiteralsNormalized()
    {
        // Verifies that "undefined" and "null" are treated as null
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        var (user2Email, _) = await RegisterAndLoginAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();

        // "undefined" as targetRoleId → share succeeds
        var result = await shareTools.ShareBoard(boardId, user2.Id, "undefined", "ReadOnly");
        StringAssert.Contains(result, "shared with user");

        // "NULL" (mixed case) as targetUserId, valid targetRoleId ignored since both→null→error
        // Actually targetUserId="NULL"→null, targetRoleId="null"→null, both null → error
        result = await shareTools.ShareBoard(boardId, "NULL", "null", "ReadOnly");
        StringAssert.Contains(result, "Error: You must specify exactly one");
    }

    [TestMethod]
    public async Task ShareWriteTools_SentinelUserIdWithValidRoleId()
    {
        // Verifies that when targetUserId is a sentinel and targetRoleId is valid,
        // the share succeeds as a role share
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        // Get the Administrators role
        var adminRole = db.Roles.First(r => r.Name == "Administrators");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();

        // targetUserId = "None" (sentinel), targetRoleId = valid role → should share with role
        var result = await shareTools.ShareBoard(boardId, "None", adminRole.Id, "ReadOnly");
        StringAssert.Contains(result, "shared with role");
    }

    // ── Batch write tools ─────────────────────────────────

    [TestMethod]
    public async Task BatchCreateCards_CreatesCardsSuccessfully()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = """[{"title":"Card A","description":"Desc A"},{"title":"Card B","description":"Desc B"},{"title":"Card C"}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 3 card(s)");

        var cards = db.KanbanCards.Where(c => c.ColumnId == columnId).ToList();
        Assert.AreEqual(3, cards.Count, "Should create exactly 3 cards in the database");
        Assert.IsTrue(cards.Any(c => c.Title == "Card A"), "Card A should exist");
        Assert.IsTrue(cards.Any(c => c.Title == "Card B"), "Card B should exist");
        Assert.IsTrue(cards.Any(c => c.Title == "Card C"), "Card C should exist");
        Assert.IsTrue(cards.All(c => c.DueDate != null), "Every card should receive the default due date");
        Assert.IsTrue(cards.All(c => c.PlannedStartTime != null),
            "Every card should receive the default planned start");
        CollectionAssert.AreEqual(
            new[] { 0, 1, 2 },
            cards.OrderBy(c => c.Order).Select(c => c.Order).ToArray(),
            "Cards should have sequential order starting from 0");
    }

    [TestMethod]
    public async Task BatchCreateCards_CaseInsensitivePropertyNames()
    {
        // Verifies the fix: System.Text.Json deserializes with PropertyNameCaseInsensitive = true
        // The LLM sends lowercase "title" and "description" in the JSON.
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        // Exact format the LLM sends: lowercase property names
        var cardsJson = """[{"title":"Lowercase Title Works","description":"Lowercase description works"}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 1 card(s)");

        var card = db.KanbanCards.First(c => c.ColumnId == columnId);
        Assert.AreEqual("Lowercase Title Works", card.Title,
            "Title should be populated from lowercase 'title' JSON key");
        Assert.AreEqual("Lowercase description works", card.Description,
            "Description should be populated from lowercase 'description' JSON key");
    }

    [TestMethod]
    public async Task BatchCreateCards_MixedCasePropertyNames()
    {
        // Also verify PascalCase and mixed case still work
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = """[{"Title":"PascalCase Title","Description":"PascalCase desc"}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 1 card(s)");

        var card = db.KanbanCards.First(c => c.ColumnId == columnId);
        Assert.AreEqual("PascalCase Title", card.Title);
        Assert.AreEqual("PascalCase desc", card.Description);
    }

    [TestMethod]
    public async Task BatchCreateCards_EmptyArrayReturnsError()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var result = await batchTools.BatchCreateCards(columnId, "[]");

        StringAssert.Contains(result, "Error: No cards specified.");
    }

    [TestMethod]
    public async Task BatchCreateCards_InvalidJsonReturnsError()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var result = await batchTools.BatchCreateCards(columnId, "not-json-at-all");

        StringAssert.Contains(result, "Error: Invalid JSON format.");
    }

    [TestMethod]
    public async Task BatchCreateCards_EmptyTitleReturnsError()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = """[{"title":"Valid Card"},{"title":"  "},{"title":""},{"title":"Another Valid"}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Error: Card at index 1 has an empty title.");

        // Verify no cards were created (atomic — all or nothing)
        var cards = db.KanbanCards.Where(c => c.ColumnId == columnId).ToList();
        Assert.AreEqual(0, cards.Count, "No cards should be created when any input is invalid");
    }

    [TestMethod]
    public async Task BatchCreateCards_NoPermissionReturnsError()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        // Register a non-owner user
        var (otherEmail, _) = await RegisterAndLoginAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var otherUser = db.Users.First(u => u.Email == otherEmail);
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = otherUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var result = await batchTools.BatchCreateCards(columnId, """[{"title":"Should Not Create"}]""");

        StringAssert.Contains(result, "Error: You do not have permission");
    }

    [TestMethod]
    public async Task BatchCreateCards_ColumnNotFoundReturnsError()
    {
        await LoginAsAdmin();
        await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var result = await batchTools.BatchCreateCards(999999, """[{"title":"Card"}]""");

        StringAssert.Contains(result, "Error: Column not found.");
    }

    [TestMethod]
    public async Task BatchCreateCards_TrimsTitleAndDescription()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = """[{"title":"  Padded Title  ","description":"  Padded Desc  "}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 1 card(s)");

        var card = db.KanbanCards.First(c => c.ColumnId == columnId);
        Assert.AreEqual("Padded Title", card.Title, "Title should be trimmed");
        Assert.AreEqual("Padded Desc", card.Description, "Description should be trimmed");
    }

    [TestMethod]
    public async Task BatchCreateCards_DefaultsAssigneeToCurrentUser()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        // No assignedUserId specified — should default to current user
        var cardsJson = """[{"title":"Card 1"},{"title":"Card 2","description":"desc"}]""";
        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 2 card(s)");

        var cards = db.KanbanCards.Where(c => c.ColumnId == columnId).ToList();
        Assert.AreEqual(2, cards.Count);
        foreach (var card in cards)
        {
            Assert.AreEqual(adminUser.Id, card.CreatorUserId);
            Assert.AreEqual(adminUser.Id, card.AssignedUserId,
                "Assignee should default to current user when not specified");
        }
    }

    [TestMethod]
    public async Task BatchCreateCards_ExplicitAssignUserId()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        // Register a second user and add them to the board
        var (user2Email, _) = await RegisterAndLoginAsync();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);

        // Add user2 to the board so they can be assigned
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
        var board = db.KanbanBoards.First(b => b.Columns.Any(c => c.Id == columnId));
        await shareTools.ShareBoard(board.Id, user2.Id, null, "ReadOnly");

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = $$"""
            [{"title":"Card A","assignedUserId":"{{user2.Id}}"},
             {"title":"Card B","assignedUserId":""},
             {"title":"Card C"}]
            """;

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 3 card(s)");

        var cards = db.KanbanCards.Where(c => c.ColumnId == columnId).OrderBy(c => c.Order).ToList();
        Assert.AreEqual(3, cards.Count);
        Assert.AreEqual(user2.Id, cards[0].AssignedUserId, "Explicit assignee should be respected");
        Assert.IsNull(cards[1].AssignedUserId, "Empty string should leave unassigned");
        Assert.AreEqual(adminUser.Id, cards[2].AssignedUserId, "Missing should default to current user");
    }

    [TestMethod]
    public async Task BatchCreateCards_InvalidAssigneeReturnsError()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        // Register a user who is NOT added to the board
        var (user2Email, _) = await RegisterAndLoginAsync();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = $$"""[{"title":"Card A"},{"title":"Card B","assignedUserId":"{{user2.Id}}"}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Error: Assigned user for card at index 1 does not have access to this board.");

        // Atomic: no cards should be created
        var cards = db.KanbanCards.Where(c => c.ColumnId == columnId).ToList();
        Assert.AreEqual(0, cards.Count, "No cards should be created when any assignee is invalid");
    }

    // ── GetCardsByDateRange ──────────────────────────────

    [TestMethod]
    public async Task GetCardsByDateRange_CompletedThisWeek_ReturnsOnlyCompletedCards()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        // Create a "Done" column with Completed status
        var maxColOrder = db.KanbanColumns.Where(c => c.BoardId == boardId).Max(c => (int?)c.Order) ?? 0;
        var doneColumn = new KanbanColumn { Name = "Done", Order = maxColOrder + 1, BoardId = boardId, ColumnStatus = ColumnStatus.Completed };
        db.KanbanColumns.Add(doneColumn);
        await db.SaveChangesAsync();
        var doneColumnId = doneColumn.Id;

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        // Create cards completed this week
        var thisWeekMonday = GetThisWeekMonday();
        db.KanbanCards.Add(new KanbanCard { Title = "This Week Task A", ColumnId = doneColumnId, Order = 0, ActualEndTime = thisWeekMonday, AssignedUserId = adminUser.Id });
        db.KanbanCards.Add(new KanbanCard { Title = "This Week Task B", ColumnId = doneColumnId, Order = 1, ActualEndTime = thisWeekMonday.AddDays(3), AssignedUserId = adminUser.Id });
        db.KanbanCards.Add(new KanbanCard { Title = "Old Task", ColumnId = doneColumnId, Order = 2, ActualEndTime = thisWeekMonday.AddDays(-30), AssignedUserId = adminUser.Id });
        await db.SaveChangesAsync();

        var start = thisWeekMonday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = thisWeekMonday.AddDays(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var result = await cardTools.GetCardsByDateRange(start, end, boardId, "completed");

        StringAssert.Contains(result, "This Week Task A");
        StringAssert.Contains(result, "This Week Task B");
        Assert.IsFalse(result.Contains("Old Task"), "Old task should not appear in this week's range");
    }

    [TestMethod]
    public async Task GetCardsByDateRange_InvalidDateFormat_ReturnsError()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var adminUser = scope.ServiceProvider.GetRequiredService<TemplateDbContext>().Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        var result = await cardTools.GetCardsByDateRange("not-a-date", "2026-01-01", boardId);
        StringAssert.Contains(result, "Invalid start date");
    }

    [TestMethod]
    public async Task GetCardsByDateRange_StartAfterEnd_ReturnsError()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var adminUser = scope.ServiceProvider.GetRequiredService<TemplateDbContext>().Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        var result = await cardTools.GetCardsByDateRange("2026-06-15", "2026-06-01", boardId);
        StringAssert.Contains(result, "is after end date");
    }

    [TestMethod]
    public async Task GetCardsByDateRange_NoBoardId_ReturnsCardsFromAllAccessibleBoards()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        // Create a "Done" column with Completed status
        var maxColOrder = db.KanbanColumns.Where(c => c.BoardId == boardId).Max(c => (int?)c.Order) ?? 0;
        var doneColumn = new KanbanColumn { Name = "Done", Order = maxColOrder + 1, BoardId = boardId, ColumnStatus = ColumnStatus.Completed };
        db.KanbanColumns.Add(doneColumn);
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        var thisWeekMonday = GetThisWeekMonday();
        db.KanbanCards.Add(new KanbanCard { Title = "Completed Card", ColumnId = doneColumn.Id, Order = 0, ActualEndTime = thisWeekMonday, AssignedUserId = adminUser.Id });
        await db.SaveChangesAsync();

        var start = thisWeekMonday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = thisWeekMonday.AddDays(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var result = await cardTools.GetCardsByDateRange(start, end, dateType: "completed");

        StringAssert.Contains(result, "Completed Card");
    }

    [TestMethod]
    public async Task GetCardsByDateRange_NoCardsInRange_ReturnsEmptyMessage()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        // Create a "Done" column with Completed status
        var maxColOrder = db.KanbanColumns.Where(c => c.BoardId == boardId).Max(c => (int?)c.Order) ?? 0;
        var doneColumn = new KanbanColumn { Name = "Done", Order = maxColOrder + 1, BoardId = boardId, ColumnStatus = ColumnStatus.Completed };
        db.KanbanColumns.Add(doneColumn);
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        // Card completed way in the past
        db.KanbanCards.Add(new KanbanCard { Title = "Ancient Task", ColumnId = doneColumn.Id, Order = 0, ActualEndTime = new DateTime(2020, 1, 1), AssignedUserId = adminUser.Id });
        await db.SaveChangesAsync();

        var result = await cardTools.GetCardsByDateRange("2026-06-01", "2026-06-07", boardId, "completed");
        StringAssert.Contains(result, "No cards assigned to");
    }

    [TestMethod]
    public async Task GetCardsByDateRange_FilterByCreatedDate()
    {
        await LoginAsAdmin();
        var (boardId, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        // Card created now should match today's range
        db.KanbanCards.Add(new KanbanCard { Title = "Fresh Card", ColumnId = columnId, Order = 0, AssignedUserId = adminUser.Id });
        await db.SaveChangesAsync();

        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var result = await cardTools.GetCardsByDateRange(today, today, boardId, "created");

        StringAssert.Contains(result, "Fresh Card");
    }

    [TestMethod]
    public async Task GetCardsByDateRange_AssignedToAny_ReturnsAllUsersCards()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        var maxColOrder = db.KanbanColumns.Where(c => c.BoardId == boardId).Max(c => (int?)c.Order) ?? 0;
        var doneColumn = new KanbanColumn { Name = "Done", Order = maxColOrder + 1, BoardId = boardId, ColumnStatus = ColumnStatus.Completed };
        db.KanbanColumns.Add(doneColumn);
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        var thisWeekMonday = GetThisWeekMonday();
        // Card assigned to admin
        db.KanbanCards.Add(new KanbanCard { Title = "Admin Task", ColumnId = doneColumn.Id, Order = 0, ActualEndTime = thisWeekMonday, AssignedUserId = adminUser.Id });
        // Unassigned card
        db.KanbanCards.Add(new KanbanCard { Title = "Unassigned Task", ColumnId = doneColumn.Id, Order = 1, ActualEndTime = thisWeekMonday });
        await db.SaveChangesAsync();

        var start = thisWeekMonday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = thisWeekMonday.AddDays(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var result = await cardTools.GetCardsByDateRange(start, end, dateType: "completed", assignedTo: "any");

        StringAssert.Contains(result, "Admin Task");
        StringAssert.Contains(result, "Unassigned Task");
    }

    private static DateTime GetThisWeekMonday()
    {
        var now = DateTime.UtcNow;
        var daysSinceMonday = ((int)now.DayOfWeek + 6) % 7;
        return now.Date.AddDays(-daysSinceMonday);
    }

    // ── FilterCards (advanced query) ────────────────────

    [TestMethod]
    public async Task FilterCards_CombinedFilters_ReturnsMatchingCards()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        var doneCol = new KanbanColumn { Name = "Done", Order = 1, BoardId = boardId, ColumnStatus = ColumnStatus.Completed };
        db.KanbanColumns.Add(doneCol);
        await db.SaveChangesAsync();

        var monday = GetThisWeekMonday();
        db.KanbanCards.Add(new KanbanCard { Title = "Urgent API Fix", ColumnId = doneCol.Id, Order = 0, Priority = Priority.Urgent, ActualEndTime = monday, AssignedUserId = adminUser.Id });
        db.KanbanCards.Add(new KanbanCard { Title = "Low Priority Doc", ColumnId = doneCol.Id, Order = 1, Priority = Priority.Low, ActualEndTime = monday, AssignedUserId = adminUser.Id });
        await db.SaveChangesAsync();

        var start = monday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var end = monday.AddDays(6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var result = await cardTools.FilterCards(
            keyword: "API", assignedTo: "me", priority: "Urgent",
            columnStatus: "Completed", dateType: "completed",
            dateFrom: start, dateTo: end);

        StringAssert.Contains(result, "Urgent API Fix");
        Assert.IsFalse(result.Contains("Low Priority Doc"));
    }

    [TestMethod]
    public async Task FilterCards_AssignedToMe_OnlyReturnsMyCards()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        db.KanbanCards.Add(new KanbanCard { Title = "My Card", ColumnId = columnId, Order = 0, AssignedUserId = adminUser.Id });
        db.KanbanCards.Add(new KanbanCard { Title = "Unassigned", ColumnId = columnId, Order = 1, AssignedUserId = null });
        await db.SaveChangesAsync();

        var result = await cardTools.FilterCards(assignedTo: "me");

        StringAssert.Contains(result, "My Card");
        Assert.IsFalse(result.Contains("Unassigned"));
    }

    [TestMethod]
    public async Task FilterCards_InvalidPriority_ReturnsError()
    {
        await LoginAsAdmin();
        await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var adminUser = scope.ServiceProvider.GetRequiredService<TemplateDbContext>().Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        var result = await cardTools.FilterCards(priority: "SuperUrgent");
        StringAssert.Contains(result, "Invalid priority");
    }

    // ── Multi-tool batch approval ────────────────────────

    [TestMethod]
    public async Task AdviceService_MultiplePendingAdvice_ResumeOnlyAfterAllResolved()
    {
        // When an LLM response produces multiple write tool calls (e.g. CreateCard + AssignCard),
        // multiple advice items are created. The ReAct loop should NOT resume until ALL are resolved.
        // Otherwise Claude sees an incomplete tool_calls → tool_result chain and returns 400.
        await LoginAsAdmin();
        var service = GetService<AdviceService>();
        var cid = Guid.NewGuid();

        // Create 3 pending advice items (simulating 3 write tool calls in one LLM response)
        var a1 = service.Create(cid, "CreateCard", "Create Card", "desc",
            new Dictionary<string, object?> { ["title"] = "A" }, "title: A", "call_1");
        var a2 = service.Create(cid, "AssignCard", "Assign Card", "desc",
            new Dictionary<string, object?> { ["cardId"] = 1 }, "card: 1", "call_2");
        var a3 = service.Create(cid, "AddLabel", "Add Label", "desc",
            new Dictionary<string, object?> { ["name"] = "bug" }, "label: bug", "call_3");

        // Approve one — should still have 2 pending
        service.UpdateStatus(a1.Id, AdviceStatus.Approved);
        var pending = service.GetPendingForConversation(cid);
        Assert.AreEqual(2, pending.Count,
            "After approving 1 of 3 advice items, 2 should remain pending");

        // Reject one — should still have 1 pending
        service.UpdateStatus(a2.Id, AdviceStatus.Rejected);
        pending = service.GetPendingForConversation(cid);
        Assert.AreEqual(1, pending.Count,
            "After rejecting 1 of 2 remaining, 1 should remain pending");

        // Approve the last — should have 0 pending
        service.UpdateStatus(a3.Id, AdviceStatus.Approved);
        pending = service.GetPendingForConversation(cid);
        Assert.AreEqual(0, pending.Count,
            "After resolving all advice items, none should remain pending");
    }

    [TestMethod]
    public async Task AdviceService_GetPendingForConversation_OnlyReturnsMatching()
    {
        await LoginAsAdmin();
        var service = GetService<AdviceService>();
        var cidA = Guid.NewGuid();
        var cidB = Guid.NewGuid();

        service.Create(cidA, "T1", "T1", "", new(), "", "c1");
        service.Create(cidA, "T2", "T2", "", new(), "", "c2");
        service.Create(cidB, "T3", "T3", "", new(), "", "c3");

        Assert.AreEqual(2, service.GetPendingForConversation(cidA).Count);
        Assert.AreEqual(1, service.GetPendingForConversation(cidB).Count);
    }

    // ── Conversation cleanup ─────────────────────────────

    [TestMethod]
    public async Task AgentService_Cleanup_ExpiredConversationRemoved()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        // Create a conversation and set it as expired (30+ min ago)
        var expiredId = await service.StartRun("admin", boardId, "Old message");
        var expiredConv = service.GetConversation(expiredId);
        Assert.IsNotNull(expiredConv);
        expiredConv.LastActivity = DateTime.UtcNow - TimeSpan.FromMinutes(31);

        // Create a new conversation — this triggers cleanup
        await service.StartRun("admin", boardId, "New message");

        // Expired conversation should be removed
        Assert.IsNull(service.GetConversation(expiredId),
            "Expired conversation should be removed during cleanup sweep");
    }

    [TestMethod]
    public async Task AgentService_Cleanup_ActiveConversationPreserved()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();

        // Create an active conversation (just now)
        var activeId = await service.StartRun("admin", boardId, "Recent message");
        Assert.IsNotNull(service.GetConversation(activeId));

        // Trigger cleanup via another StartRun
        await service.StartRun("admin", boardId, "Another message");

        // Active conversation should still exist
        Assert.IsNotNull(service.GetConversation(activeId),
            "Active conversation should not be removed");
    }

    [TestMethod]
    public async Task AgentService_Cleanup_AdviceRemovedWithConversation()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var adviceService = GetService<AdviceService>();

        // Create a conversation with expired advice
        var convId = await service.StartRun("admin", boardId, "Message");
        var advice = adviceService.Create(convId, "CreateCard", "Create Card", "",
            new Dictionary<string, object?>(), "test", "call_1");

        var conv = service.GetConversation(convId);
        conv!.LastActivity = DateTime.UtcNow - TimeSpan.FromMinutes(31);

        // Trigger cleanup
        await service.StartRun("admin", boardId, "New message");

        // Both conversation and advice should be gone
        Assert.IsNull(service.GetConversation(convId));
        Assert.IsNull(adviceService.Get(advice.Id),
            "Advice from expired conversation should also be removed");
    }

    [TestMethod]
    public async Task AgentService_CancelRun_RemovesConversationAndAdvice()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var service = GetService<IAgentService>();
        var adviceService = GetService<AdviceService>();

        var convId = await service.StartRun("admin", boardId, "Message");
        adviceService.Create(convId, "T1", "T1", "", new(), "", "c1");
        adviceService.Create(convId, "T2", "T2", "", new(), "", "c2");

        service.CancelRun(convId);

        Assert.IsNull(service.GetConversation(convId));
        Assert.AreEqual(0, adviceService.GetPendingForConversation(convId).Count,
            "All advice from cancelled conversation should be removed");
    }

    // ── CreateCard assignee ──────────────────────────────

    [TestMethod]
    public async Task CreateCard_DefaultsAssigneeToCurrentUser()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var writeTools = scope.ServiceProvider.GetRequiredService<CardWriteTools>();
        // No assignedUserId argument — should default to current user
        var result = await writeTools.CreateCard(columnId, "Test Card", "Description");
        StringAssert.Contains(result, "Card created:");

        var card = db.KanbanCards.First(c => c.ColumnId == columnId);
        Assert.AreEqual(adminUser.Id, card.CreatorUserId);
        Assert.AreEqual(adminUser.Id, card.AssignedUserId,
            "Assignee should default to current user when not specified");
        Assert.IsNotNull(card.DueDate, "AI-created cards should receive the default due date");
        Assert.IsNotNull(card.PlannedStartTime, "AI-created cards should receive the default planned start");
        Assert.AreEqual(14, (card.DueDate.Value.Date - DateTime.UtcNow.Date).Days);
        Assert.AreEqual(4, (card.DueDate.Value - card.PlannedStartTime.Value).Days);
    }

    [TestMethod]
    public async Task CreateCard_ExplicitAssignUserId()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        // Register a second user and add them to the board
        var (user2Email, _) = await RegisterAndLoginAsync();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);

        // Add user2 to the board so they can be assigned
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
        var board = db.KanbanBoards.First(b => b.Columns.Any(c => c.Id == columnId));
        await shareTools.ShareBoard(board.Id, user2.Id, null, "ReadOnly");

        var writeTools = scope.ServiceProvider.GetRequiredService<CardWriteTools>();
        var result = await writeTools.CreateCard(columnId, "Assigned Task", "desc", assignedUserId: user2.Id);
        StringAssert.Contains(result, "Card created:");

        var card = db.KanbanCards.First(c => c.ColumnId == columnId);
        Assert.AreEqual(adminUser.Id, card.CreatorUserId, "Creator should always be current user");
        Assert.AreEqual(user2.Id, card.AssignedUserId, "Explicit assignee should be respected");
    }

    [TestMethod]
    public async Task CreateCard_EmptyAssigneeLeavesUnassigned()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var writeTools = scope.ServiceProvider.GetRequiredService<CardWriteTools>();
        var result = await writeTools.CreateCard(columnId, "Unassigned Task", "desc", assignedUserId: "");
        StringAssert.Contains(result, "Card created:");

        var card = db.KanbanCards.First(c => c.ColumnId == columnId);
        Assert.AreEqual(adminUser.Id, card.CreatorUserId);
        Assert.IsNull(card.AssignedUserId, "Empty string should leave card unassigned");
    }

    [TestMethod]
    public async Task CreateCard_InvalidAssigneeReturnsError()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        // Register a user who is NOT added to the board
        var (user2Email, _) = await RegisterAndLoginAsync();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var writeTools = scope.ServiceProvider.GetRequiredService<CardWriteTools>();
        var result = await writeTools.CreateCard(columnId, "Bad Assign", "desc", assignedUserId: user2.Id);
        StringAssert.Contains(result, "Error: Assigned user does not have access to this board.");

        // Verify no card was created
        var cards = db.KanbanCards.Where(c => c.ColumnId == columnId).ToList();
        Assert.AreEqual(0, cards.Count, "No card should be created when assignee is invalid");
    }

    // ── GetMyTasks ──────────────────────────────────────

    [TestMethod]
    public async Task GetMyTasks_ReturnsCardsAssignedToCurrentUser()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        // Create a card — auto-assigned to current user
        var writeTools = scope.ServiceProvider.GetRequiredService<CardWriteTools>();
        var createResult = await writeTools.CreateCard(columnId, "My Assigned Task", "Test description");
        StringAssert.Contains(createResult, "Card created:");

        // Get my tasks
        var readTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();
        var result = await readTools.GetMyTasks(status: null, boardId: null);

        StringAssert.Contains(result, "My Assigned Task", "Should include the assigned card");
        StringAssert.Contains(result, "Found", "Should show count header");
    }

    [TestMethod]
    public async Task GetMyTasks_NoAssignedCards_ReturnsEmptyMessage()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var readTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();
        // Scope to the board we just created — it has no cards yet
        var result = await readTools.GetMyTasks(status: null, boardId: boardId);

        Assert.IsTrue(result.Contains("no") && result.Contains("cards"),
            $"Should indicate no assigned cards, got: {result}");
    }

    [TestMethod]
    public async Task GetMyTasks_StatusFilter_RespectsFilter()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        // Boards created via Kanban/CreateBoard have 3 columns: To Do, In Progress, Done
        // Find In Progress and Done columns
        var inProgressColumn = db.KanbanColumns.First(c => c.BoardId == boardId && c.ColumnStatus == ColumnStatus.InProgress);
        var doneColumn = db.KanbanColumns.First(c => c.BoardId == boardId && c.ColumnStatus == ColumnStatus.Completed);

        var writeTools = scope.ServiceProvider.GetRequiredService<CardWriteTools>();
        await writeTools.CreateCard(inProgressColumn.Id, "In Progress Task", null);
        await writeTools.CreateCard(doneColumn.Id, "Completed Task", null);

        var readTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        // Default (incomplete) — should include in-progress but not completed
        var incompleteResult = await readTools.GetMyTasks(status: null, boardId: null);
        StringAssert.Contains(incompleteResult, "In Progress Task", "Incomplete should include in-progress");
        Assert.IsFalse(incompleteResult.Contains("Completed Task"), "Incomplete should exclude completed");

        // Completed only
        var completedResult = await readTools.GetMyTasks(status: "completed", boardId: null);
        StringAssert.Contains(completedResult, "Completed Task", "Completed should include done card");
        Assert.IsFalse(completedResult.Contains("In Progress Task"), "Completed should exclude in-progress");

        // All
        var allResult = await readTools.GetMyTasks(status: "all", boardId: null);
        StringAssert.Contains(allResult, "In Progress Task");
        StringAssert.Contains(allResult, "Completed Task");
    }

    [TestMethod]
    public async Task GetMyTasks_BoardFilter_ScopesToBoard()
    {
        await LoginAsAdmin();

        // Create two boards
        var (board1Id, column1Id) = await CreateBoardAndFirstColumnAsync();
        var (board2Id, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        // Create cards on both boards
        var writeTools = scope.ServiceProvider.GetRequiredService<CardWriteTools>();
        await writeTools.CreateCard(column1Id, "Task on Board 1", null);

        // Find column for board 2
        var board2Column = db.KanbanColumns.First(c => c.BoardId == board2Id);
        await writeTools.CreateCard(board2Column.Id, "Task on Board 2", null);

        var readTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();

        // Scope to board 1
        var result = await readTools.GetMyTasks(status: "all", boardId: board1Id);
        StringAssert.Contains(result, "Task on Board 1", "Should include board 1 task");
        Assert.IsFalse(result.Contains("Task on Board 2"), "Should not include board 2 task");

        // Scope to board 2
        var result2 = await readTools.GetMyTasks(status: "all", boardId: board2Id);
        StringAssert.Contains(result2, "Task on Board 2", "Should include board 2 task");
        Assert.IsFalse(result2.Contains("Task on Board 1"), "Should not include board 1 task");
    }

    // ── GetPublicBoards ─────────────────────────────────

    [TestMethod]
    public async Task GetPublicBoards_ReturnsPublicBoardsOnly()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var (privateBoardId, _) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        // Make one board public
        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
        await shareTools.UpdateBoardVisibility(boardId, isPublic: true);

        var readTools = scope.ServiceProvider.GetRequiredService<BoardReadTools>();
        var result = await readTools.GetPublicBoards();

        // Should include public board but not private one
        var publicBoard = db.KanbanBoards.First(b => b.Id == boardId);
        var privateBoard = db.KanbanBoards.First(b => b.Id == privateBoardId);
        StringAssert.Contains(result, $"\"{publicBoard.Name}\"", "Should list public board by name");
        Assert.IsFalse(result.Contains($"# {privateBoard.Id}"),
            $"Should not leak private board ID, result: {result}");
    }

    // ── GetSharedBoards ─────────────────────────────────

    [TestMethod]
    public async Task GetSharedBoards_ReturnsBoardsSharedWithUser()
    {
        // Admin creates a board
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();

        // Register target user and get their ID
        var (user2Email, _) = await RegisterAndLoginAsync();

        // Admin shares board with user2
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
        await shareTools.ShareBoard(boardId, user2.Id, null, "ReadOnly");

        // Now check from user2's perspective
        var scope2 = Server!.Services.CreateScope();
        scope2.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = user2.Id;

        var readTools = scope2.ServiceProvider.GetRequiredService<BoardReadTools>();
        var result = await readTools.GetSharedBoards();

        var board = db.KanbanBoards.First(b => b.Id == boardId);
        StringAssert.Contains(result, board.Name, "Should include shared board");
        StringAssert.Contains(result, "Read-only", "Should show permission level");
    }

    [TestMethod]
    public async Task GetSharedBoards_NoSharedBoards_ReturnsEmptyMessage()
    {
        // Register a new user who has no boards shared with them
        await RegisterAndLoginAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var users = db.Users.ToList();

        // Find the last registered user (current login)
        var currentUser = users.Last();
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = currentUser.Id;

        var readTools = scope.ServiceProvider.GetRequiredService<BoardReadTools>();
        var result = await readTools.GetSharedBoards();

        Assert.IsTrue(result.Contains("No boards") || result.Contains("not been shared"),
            $"Should indicate no shared boards, got: {result}");
    }

    // ── NotificationReadTools ─────────────────────────────────

    [TestMethod]
    public async Task NotificationReadTools_AreRegisteredAsTools()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();

        var countTool = registry.GetTool("GetUnreadNotificationCount");
        Assert.IsNotNull(countTool, "GetUnreadNotificationCount should be registered");
        Assert.IsNotNull(countTool.ProtocolTool.Description, "Should have a description");

        var listTool = registry.GetTool("GetUnreadNotifications");
        Assert.IsNotNull(listTool, "GetUnreadNotifications should be registered");
        Assert.IsNotNull(listTool.ProtocolTool.Description, "Should have a description");
    }

    [TestMethod]
    public async Task NotificationReadTools_AreNotWriteTools()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();

        Assert.IsFalse(registry.IsWriteTool("GetUnreadNotificationCount"),
            "GetUnreadNotificationCount should not be a write tool");
        Assert.IsFalse(registry.IsWriteTool("GetUnreadNotifications"),
            "GetUnreadNotifications should not be a write tool");
    }

    [TestMethod]
    public async Task NotificationReadTools_ResolvesFromDI()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var tools = scope.ServiceProvider.GetRequiredService<NotificationReadTools>();
        Assert.IsNotNull(tools, "NotificationReadTools should resolve from DI");
    }

    [TestMethod]
    public async Task GetUnreadNotificationCount_NoNotifications_ReturnsZero()
    {
        await LoginAsAdmin();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var tools = scope.ServiceProvider.GetRequiredService<NotificationReadTools>();
        var result = await tools.GetUnreadNotificationCount();

        StringAssert.Contains(result, "no unread notifications", "Should indicate no notifications");
    }

    [TestMethod]
    public async Task GetUnreadNotifications_NoNotifications_ReturnsEmpty()
    {
        await LoginAsAdmin();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var tools = scope.ServiceProvider.GetRequiredService<NotificationReadTools>();
        var result = await tools.GetUnreadNotifications();

        StringAssert.Contains(result, "no unread notifications", "Should indicate no notifications");
    }

    [TestMethod]
    public async Task GetUnreadNotificationCount_HasNotifications_ReturnsCount()
    {
        await LoginAsAdmin();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        // Remove any pre-existing notifications to ensure a clean baseline
        var existing = db.Notifications.Where(n => n.UserId == adminUser.Id);
        db.Notifications.RemoveRange(existing);
        await db.SaveChangesAsync();

        // Create test notifications directly
        db.Notifications.Add(new Notification
        {
            UserId = adminUser.Id,
            Type = NotificationType.CardAssigned,
            Message = "Test notification 1",
            IsRead = false,
            CreationTime = DateTime.UtcNow
        });
        db.Notifications.Add(new Notification
        {
            UserId = adminUser.Id,
            Type = NotificationType.CommentAdded,
            Message = "Test notification 2",
            IsRead = false,
            CreationTime = DateTime.UtcNow.AddMinutes(-5)
        });
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var tools = scope.ServiceProvider.GetRequiredService<NotificationReadTools>();
        var result = await tools.GetUnreadNotificationCount();

        StringAssert.Contains(result, "2 unread notification", "Should show 2 notifications");
    }

    [TestMethod]
    public async Task GetUnreadNotifications_HasNotifications_ReturnsDetails()
    {
        await LoginAsAdmin();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        // Create a board and card to associate notification with
        var board = new KanbanBoard
        {
            Name = "Test Board",
            UserId = adminUser.Id,
            Order = 1
        };
        db.KanbanBoards.Add(board);
        await db.SaveChangesAsync();

        var column = new KanbanColumn
        {
            Name = "To Do",
            BoardId = board.Id,
            Order = 1,
            ColumnStatus = ColumnStatus.NotStarted
        };
        db.KanbanColumns.Add(column);
        await db.SaveChangesAsync();

        var card = new KanbanCard
        {
            Title = "Test Card",
            ColumnId = column.Id,
            Order = 1,
            Priority = Priority.Medium
        };
        db.KanbanCards.Add(card);
        await db.SaveChangesAsync();

        db.Notifications.Add(new Notification
        {
            UserId = adminUser.Id,
            Type = NotificationType.CardAssigned,
            Message = "",
            CardId = card.Id,
            BoardId = board.Id,
            ActorUserId = adminUser.Id,
            IsRead = false,
            CreationTime = DateTime.UtcNow
        });
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var tools = scope.ServiceProvider.GetRequiredService<NotificationReadTools>();
        var result = await tools.GetUnreadNotifications();

        StringAssert.Contains(result, "CardAssigned", "Should show notification type");
        StringAssert.Contains(result, card.Title, "Should include card title");
        StringAssert.Contains(result, board.Name, "Should include board name");
    }

    [TestMethod]
    public async Task GetUnreadNotifications_RespectsLimit()
    {
        await LoginAsAdmin();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        // Remove any pre-existing notifications to ensure a clean baseline
        var existing = db.Notifications.Where(n => n.UserId == adminUser.Id);
        db.Notifications.RemoveRange(existing);
        await db.SaveChangesAsync();

        // Create 5 notifications
        for (int i = 0; i < 5; i++)
        {
            db.Notifications.Add(new Notification
            {
                UserId = adminUser.Id,
                Type = NotificationType.CommentAdded,
                Message = $"Test notification {i}",
                IsRead = false,
                CreationTime = DateTime.UtcNow.AddMinutes(-i)
            });
        }
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var tools = scope.ServiceProvider.GetRequiredService<NotificationReadTools>();
        var result = await tools.GetUnreadNotifications(limit: 3);

        StringAssert.Contains(result, "Showing the 3 most recent", "Should indicate limited results");
        Assert.IsFalse(result.Contains("Test notification 3"), "Should not include items beyond limit");
        Assert.IsFalse(result.Contains("Test notification 4"), "Should not include items beyond limit");
    }

    [TestMethod]
    public async Task GetUnreadNotifications_ReadNotificationsExcluded()
    {
        await LoginAsAdmin();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");

        // Remove any pre-existing notifications to ensure a clean baseline
        var existing = db.Notifications.Where(n => n.UserId == adminUser.Id);
        db.Notifications.RemoveRange(existing);
        await db.SaveChangesAsync();

        db.Notifications.Add(new Notification
        {
            UserId = adminUser.Id,
            Type = NotificationType.CommentAdded,
            Message = "This one is read",
            IsRead = true,
            CreationTime = DateTime.UtcNow
        });
        db.Notifications.Add(new Notification
        {
            UserId = adminUser.Id,
            Type = NotificationType.CardAssigned,
            Message = "This one is unread",
            IsRead = false,
            CreationTime = DateTime.UtcNow.AddMinutes(-1)
        });
        await db.SaveChangesAsync();

        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var tools = scope.ServiceProvider.GetRequiredService<NotificationReadTools>();

        var countResult = await tools.GetUnreadNotificationCount();
        StringAssert.Contains(countResult, "1 unread notification", "Should only count unread");

        var listResult = await tools.GetUnreadNotifications();
        StringAssert.Contains(listResult, "This one is unread", "Should include the unread notification");
        Assert.IsFalse(listResult.Contains("This one is read"), "Should not include the read notification");
    }

    // ── Subagent tests ────────────────────────────────────

    [TestMethod]
    public async Task Subagent_TaskPlanning_IsRegisteredAsTool()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();

        var tool = registry.GetTool("TaskPlanning");
        Assert.IsNotNull(tool, "TaskPlanning tool should be registered");
        Assert.AreEqual("TaskPlanning", tool.ProtocolTool.Name);
        Assert.IsNotNull(tool.ProtocolTool.Description, "TaskPlanning should have a description");
        StringAssert.Contains(tool.ProtocolTool.Description!, "Break down",
            "Description should describe the planning capability");
    }

    [TestMethod]
    public async Task Subagent_TaskPlanning_IsReadTool()
    {
        await LoginAsAdmin();
        var registry = GetService<ToolRegistry>();

        Assert.IsFalse(registry.IsWriteTool("TaskPlanning"),
            "TaskPlanning should be a read tool (no write side effects)");
    }

    [TestMethod]
    public async Task Subagent_TaskPlanning_ResolvesFromDI()
    {
        await LoginAsAdmin();
        var subagent = GetService<ISubagent>();
        Assert.IsNotNull(subagent, "ISubagent should resolve from DI");

        var taskPlanner = GetService<TaskPlanningSubagent>();
        Assert.IsNotNull(taskPlanner, "TaskPlanningSubagent should resolve from DI");
        Assert.AreEqual("TaskPlanning", taskPlanner.Name);
        Assert.AreEqual("FilterCards", taskPlanner.ToolNames.Single(),
            "TaskPlanning should only have FilterCards tool");
        StringAssert.Contains(taskPlanner.Description, "Break down",
            "TaskPlanning description should describe task breakdown");
    }

    [TestMethod]
    public async Task Subagent_TaskPlanning_ExecuteAsync_ReturnsNonEmptyResult()
    {
        // The subagent runs its own ReAct loop with FilterCards tool access.
        // It should return a plan or at minimum a non-empty response.
        await LoginAsAdmin();
        var taskPlanner = GetService<TaskPlanningSubagent>();

        var result = await taskPlanner.ExecuteAsync("test-user", "Plan a project setup",
            CancellationToken.None);

        Assert.IsNotNull(result, "Subagent should return a non-null result");
        Assert.IsTrue(result.Length > 0, "Subagent should return a non-empty result");
    }

    // ── ConvertExcel ───────────────────────────────────────

    [TestMethod]
    public async Task AgentController_ConvertExcel_RequiresAuth()
    {
        var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent("test"u8.ToArray()), "file", "test.xlsx");
        var response = await Http.PostAsync("/Agent/ConvertExcel", content);
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_ConvertExcel_RequiresAntiForgeryToken()
    {
        await LoginAsAdmin();
        var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent("test"u8.ToArray()), "file", "test.xlsx");
        var response = await Http.PostAsync("/Agent/ConvertExcel", content);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_ConvertExcel_NoFile_ReturnsBadRequest()
    {
        await LoginAsAdmin();
        var token = await GetAntiCsrfToken("/");
        var content = new MultipartFormDataContent();
        content.Headers.Add("RequestVerificationToken", token);
        var response = await Http.PostAsync("/Agent/ConvertExcel", content);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task AgentController_ConvertExcel_WrongExtension_ReturnsBadRequest()
    {
        await LoginAsAdmin();
        var token = await GetAntiCsrfToken("/");
        var content = new MultipartFormDataContent();
        content.Headers.Add("RequestVerificationToken", token);
        content.Add(new ByteArrayContent("test"u8.ToArray()), "file", "test.xls");
        var response = await Http.PostAsync("/Agent/ConvertExcel", content);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.IsTrue(result.TryGetProperty("Error", out var error));
        StringAssert.Contains(error.GetString()!, "xlsx");
    }

    [TestMethod]
    public async Task AgentController_SendMessage_WithExcelMarkdown()
    {
        await LoginAsAdmin();
        var (boardId, _) = await CreateBoardAndFirstColumnAsync();
        var token = await GetAntiCsrfToken("/");

        var json = JsonSerializer.Serialize(new
        {
            boardId,
            message = "Analyze this spreadsheet",
            ExcelMarkdown = "| Col A | Col B |\n|---|---|\n| 1 | 2 |"
        });
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        content.Headers.Add("RequestVerificationToken", token);

        var response = await Http.PostAsync("/Agent/SendMessage", content);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        var result = JsonSerializer.Deserialize<JsonElement>(body);
        var conversationId = result.GetProperty("ConversationId").GetString()!;

        var agentService = GetService<IAgentService>();
        var conversation = agentService.GetConversation(Guid.Parse(conversationId))!;
        Assert.IsNotNull(conversation);

        // Verify Excel system reminder and markdown are present as meta messages
        var excelReminder = conversation.Messages.FirstOrDefault(m => m.IsMeta && m.Content != null &&
            m.Content.Contains("The user has attached an Excel spreadsheet"));
        Assert.IsNotNull(excelReminder, "Excel system reminder should be present as meta message");

        var excelMarkdownMsg = conversation.Messages.FirstOrDefault(m => m.IsMeta && m.Content != null &&
            m.Content.Contains("| Col A | Col B |"));
        Assert.IsNotNull(excelMarkdownMsg, "Excel markdown should be present as meta message");

        // The original user message should still be present (non-meta)
        var userMsg = conversation.Messages.FirstOrDefault(m => !m.IsMeta &&
            m.Role == "user" && m.Content == "Analyze this spreadsheet");
        Assert.IsNotNull(userMsg, "User message should be present as non-meta");
    }

    // ── BatchCreateCards with dates ────────────────────────

    [TestMethod]
    public async Task BatchCreateCards_WithOptionalDates()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = """[{"title":"Task with dates","plannedStartTime":"2026-07-01","dueDate":"2026-07-15"}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 1 card(s)");

        var card = db.KanbanCards.First(c => c.ColumnId == columnId);
        Assert.AreEqual("Task with dates", card.Title);
        Assert.IsNotNull(card.PlannedStartTime, "PlannedStartTime should be set");
        // Date-only tool input follows the web form contract, independent of the server time zone.
        Assert.AreEqual(new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            card.PlannedStartTime!.Value);
        Assert.IsNotNull(card.DueDate, "DueDate should be set");
        Assert.AreEqual(new DateTime(2026, 7, 15, 0, 0, 0, DateTimeKind.Utc),
            card.DueDate!.Value);

        var cardTools = scope.ServiceProvider.GetRequiredService<CardWriteTools>();
        var updated = await cardTools.UpdateCardDetails(card.Id, card.Title, null,
            "2026-07-02", "2026-07-16T08:00:00+08:00", (int)card.Priority, card.AssignedUserId);
        StringAssert.Contains(updated, "updated successfully");
        await db.Entry(card).ReloadAsync();
        Assert.AreEqual(new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc), card.PlannedStartTime);
        Assert.AreEqual(new DateTime(2026, 7, 16, 0, 0, 0, DateTimeKind.Utc), card.DueDate);
    }

    [TestMethod]
    public async Task BatchCreateCards_MixedWithAndWithoutDates()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = """[{"title":"With date","dueDate":"2026-12-31"},{"title":"No date"}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 2 card(s)");

        var cards = db.KanbanCards.Where(c => c.ColumnId == columnId).OrderBy(c => c.Order).ToList();
        Assert.AreEqual(2, cards.Count);
        Assert.AreEqual(new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc),
            cards[0].DueDate, "An explicit due date should be preserved");
        Assert.IsNotNull(cards[1].DueDate, "Card without a date should receive the default DueDate");
    }

    [TestMethod]
    public async Task BatchCreateCards_InvalidDateFormatFallsBackToDefault()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var cardsJson = """[{"title":"Bad date","dueDate":"not-a-date"}]""";

        var result = await batchTools.BatchCreateCards(columnId, cardsJson);
        StringAssert.Contains(result, "Created 1 card(s)");

        var card = db.KanbanCards.First(c => c.ColumnId == columnId);
        Assert.AreEqual("Bad date", card.Title);
        Assert.IsNotNull(card.DueDate, "An invalid date string should fall back to the default DueDate");
    }

    // ── BatchAssignCards ──────────────────────────────────

    [TestMethod]
    public async Task BatchAssignCards_AssignToUser()
    {
        await LoginAsAdmin();
        var (boardId, columnId) = await CreateBoardAndFirstColumnAsync();

        // Register target user and add them to board
        var (user2Email, _) = await RegisterAndLoginAsync();
        await LoginAsAdmin();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        var user2 = db.Users.First(u => u.Email == user2Email);

        // Add user2 to board
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
        var board = db.KanbanBoards.First(b => b.Id == boardId);
        await shareTools.ShareBoard(board.Id, user2.Id, null, "ReadOnly");

        // Create cards
        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        await batchTools.BatchCreateCards(columnId, """[{"title":"Card A"},{"title":"Card B"},{"title":"Card C"}]""");

        var cardIds = db.KanbanCards.Where(c => c.ColumnId == columnId).Select(c => c.Id).ToList();
        Assert.AreEqual(3, cardIds.Count);

        // Batch assign to user2
        var result = await batchTools.BatchAssignCards(
            JsonSerializer.Serialize(cardIds), user2.Id);
        StringAssert.Contains(result, "assigned 3 card(s)");

        // Verify all cards are assigned
        await db.Entry(board).ReloadAsync();
        foreach (var card in db.KanbanCards.Where(c => c.ColumnId == columnId))
        {
            Assert.AreEqual(user2.Id, card.AssignedUserId, $"Card {card.Id} should be assigned to user2");
        }
    }

    [TestMethod]
    public async Task BatchAssignCards_Unassign()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        // Create cards (auto-assigned to current user)
        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        await batchTools.BatchCreateCards(columnId, """[{"title":"Card A"},{"title":"Card B"}]""");

        var cardIds = db.KanbanCards.Where(c => c.ColumnId == columnId).Select(c => c.Id).ToList();

        // Verify they are assigned to admin
        foreach (var card in db.KanbanCards.Where(c => c.ColumnId == columnId))
        {
            Assert.AreEqual(adminUser.Id, card.AssignedUserId);
        }

        // Unassign all
        var result = await batchTools.BatchAssignCards(
            JsonSerializer.Serialize(cardIds), "");
        StringAssert.Contains(result, "unassigned 2 card(s)");

        // Verify all are unassigned
        foreach (var card in db.KanbanCards.Where(c => c.ColumnId == columnId))
        {
            Assert.IsNull(card.AssignedUserId, $"Card {card.Id} should be unassigned");
        }
    }

    [TestMethod]
    public async Task BatchAssignCards_InvalidJson_ReturnsError()
    {
        await LoginAsAdmin();
        await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var result = await batchTools.BatchAssignCards("not-json", "user-id");
        StringAssert.Contains(result, "Invalid JSON format");
    }

    [TestMethod]
    public async Task BatchAssignCards_EmptyArray_ReturnsError()
    {
        await LoginAsAdmin();
        await CreateBoardAndFirstColumnAsync();

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;

        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        var result = await batchTools.BatchAssignCards("[]", "user-id");
        StringAssert.Contains(result, "No card IDs specified");
    }

    [TestMethod]
    public async Task BatchAssignCards_NoPermission_ReturnsError()
    {
        await LoginAsAdmin();
        var (_, columnId) = await CreateBoardAndFirstColumnAsync();

        // Create a card
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.Email == "admin@default.com");
        scope.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = adminUser.Id;
        var batchTools = scope.ServiceProvider.GetRequiredService<BatchWriteTools>();
        await batchTools.BatchCreateCards(columnId, """[{"title":"Card A"}]""");
        var cardId = db.KanbanCards.First(c => c.ColumnId == columnId).Id;

        // Register a second user who does NOT own the board
        var (otherEmail, _) = await RegisterAndLoginAsync();

        var scope2 = Server!.Services.CreateScope();
        var otherUser = scope2.ServiceProvider.GetRequiredService<TemplateDbContext>().Users.First(u => u.Email == otherEmail);
        scope2.ServiceProvider.GetRequiredService<CurrentUserService>().UserId = otherUser.Id;
        var batchTools2 = scope2.ServiceProvider.GetRequiredService<BatchWriteTools>();

        var result = await batchTools2.BatchAssignCards(
            JsonSerializer.Serialize(new[] { cardId }), otherUser.Id);
        StringAssert.Contains(result, "Error: You do not have permission");
    }

    // ── Helpers ─────────────────────────────────────────────

    private async Task SaveSessionAsync(AgentConversation conversation)
    {
        using var scope = Server!.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AgentSessionHistoryService>().SaveAsync(conversation);
    }

    private async Task<AgentConversation?> LoadSessionAsync(Guid conversationId, string userId)
    {
        using var scope = Server!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<AgentSessionHistoryService>()
            .LoadAsync(conversationId, userId);
    }

    private async Task<string> GetUserIdAsync(string email)
    {
        using var scope = Server!.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<TemplateDbContext>().Users
            .Where(user => user.Email == email)
            .Select(user => user.Id)
            .SingleAsync();
    }

    private static AgentConversation CreateCompletedConversation(string userId, string question, DateTime lastActivity) => new()
    {
        UserId = userId,
        State = AgentState.Completed,
        LastActivity = lastActivity,
        Messages = [new ToolMessagesItem { Role = "user", Content = question }]
    };

    private async Task<(int boardId, int firstColumnId)> CreateBoardAndFirstColumnAsync()
    {
        var token = await GetAntiCsrfToken("/");
        var response = await Http.PostAsync("/Kanban/CreateBoard",
            new FormUrlEncodedContent(new Dictionary<string, string>
            {
                { "name", $"Agent Test Board {Guid.NewGuid():N}" },
                { "__RequestVerificationToken", token }
            }));

        var location = response.Headers.Location!.OriginalString;
        var boardId = int.Parse(
            location[(location.IndexOf("boardId=", StringComparison.Ordinal) + 8)..].Split('&', '/').First());

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var firstColumn = db.KanbanColumns.First(c => c.BoardId == boardId);
        return (boardId, firstColumn.Id);
    }
}
