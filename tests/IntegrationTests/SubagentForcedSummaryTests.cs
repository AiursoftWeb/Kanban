using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Services.Agent;
using Aiursoft.Kanban.Services.Agent.Subagent;
using Aiursoft.Kanban.Services.BackgroundJobs;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Tests.IntegrationTests;

[TestClass]
public class SubagentForcedSummaryTests : TestBase
{
    [TestMethod]
    public async Task ReportCardContexts_IncludeExplicitCardIdsDistinctFromCategoryId()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);

        int overdueCardId;
        int completedCardId;
        int categoryId;
        var now = DateTime.UtcNow;

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var board = new KanbanBoard { Name = "CardId Disambiguation Board", UserId = userId };
            db.KanbanBoards.Add(board);
            await db.SaveChangesAsync();

            var category = await db.KanbanCategories.SingleAsync(c => c.BoardId == board.Id && c.IsDefault);
            category.Name = "Ops";
            categoryId = category.Id;

            var activeCol = new KanbanColumn { Name = "In Progress", BoardId = board.Id, ColumnStatus = ColumnStatus.InProgress };
            var doneCol = new KanbanColumn { Name = "Completed", BoardId = board.Id, ColumnStatus = ColumnStatus.Completed };
            db.KanbanColumns.AddRange(activeCol, doneCol);

            var overdueCard = new KanbanCard
            {
                Title = "Backup servers",
                Column = activeCol,
                Category = category,
                AssignedUserId = userId,
                Priority = Priority.Urgent,
                DueDate = now.Date.AddDays(-2)
            };
            var completedCard = new KanbanCard
            {
                Title = "Rotate certificates",
                Column = doneCol,
                Category = category,
                AssignedUserId = userId,
                Priority = Priority.High,
                ActualEndTime = now
            };
            db.KanbanCards.AddRange(overdueCard, completedCard);
            await db.SaveChangesAsync();

            overdueCardId = overdueCard.Id;
            completedCardId = completedCard.Id;
        }

        using var readScope = Server!.Services.CreateScope();
        var readDb = readScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var userManager = readScope.ServiceProvider.GetRequiredService<UserManager<User>>();

        var summaryContext = await DailyReportBackgroundJob.BuildCardContextAsync(
            readDb, userManager, userId, DailyReportType.Summary);

        var incompleteAndOverdueLines = summaryContext
            .Split('\n')
            .Where(line => line.Contains("Backup servers", StringComparison.Ordinal))
            .ToArray();
        Assert.AreEqual(2, incompleteAndOverdueLines.Length);
        foreach (var line in incompleteAndOverdueLines)
        {
            StringAssert.Contains(line, $"[Card #{overdueCardId}]");
            StringAssert.Contains(line, $"Category: Ops, ID: {categoryId}");
        }

        var completedTodayLine = summaryContext
            .Split('\n')
            .Single(line => line.Contains("Rotate certificates", StringComparison.Ordinal));
        StringAssert.Contains(completedTodayLine, $"[Card #{completedCardId}]");
        StringAssert.Contains(completedTodayLine, $"Category: Ops, ID: {categoryId}");

        var weeklyContext = await WeeklyReportBackgroundJob.BuildWeeklyCardContextAsync(
            readDb, userId, now.Date);
        var weeklyLine = weeklyContext
            .Split('\n')
            .Single(line => line.Contains("Rotate certificates", StringComparison.Ordinal));
        StringAssert.Contains(weeklyLine, $"[Card #{completedCardId}]");
        StringAssert.Contains(weeklyLine, $"Category: Ops, ID: {categoryId}");
    }

    [TestMethod]
    public async Task SubagentBase_MultiToolTurn_GroupsToolResultsAndAppendsForcedSummaryUserInstruction()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);

        using var scope = Server!.Services.CreateScope();
        var toolRegistry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();

        var callSnapshots = new List<(List<ClaudeTool>? Tools, List<(string Role, List<string> BlockTypes)> Messages)>();
        var callCount = 0;

        var client = new FullInspectingModelClient((_, messages, tools) =>
        {
            callCount++;
            var snapshot = messages
                .Select(m => (
                    m.Role,
                    m.Content is List<ClaudeContentBlock> blocks
                        ? blocks.Select(b => b.Type).ToList()
                        : ["string"]))
                .ToList();
            callSnapshots.Add((tools, snapshot));

            if (callCount <= 2)
            {
                return new ClaudeResponse
                {
                    StopReason = "tool_use",
                    Content =
                    [
                        ClaudeContentBlock.ToolUse($"call-{callCount}-a", "GetBoards", new Dictionary<string, object?>()),
                        ClaudeContentBlock.ToolUse($"call-{callCount}-b", "GetMyTasks", new Dictionary<string, object?>())
                    ]
                };
            }

            return new ClaudeResponse
            {
                StopReason = "end_turn",
                Content = [ClaudeContentBlock.TextBlock("Final plain-text summary after max iterations.")]
            };
        });

        var subagent = new TwoStepTestSubagent(toolRegistry, client, Server.Services, loggerFactory);
        var result = await subagent.ExecuteWithResultAsync(userId, "Analyze tasks.", CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual("Final plain-text summary after max iterations.", result.Output);
        Assert.AreEqual(3, callSnapshots.Count);

        // Call 2 (after 2 parallel tool_use blocks in iteration 1): must alternate [user, assistant, user]
        // with both tool_result blocks grouped inside a single user message.
        var secondCall = callSnapshots[1];
        Assert.IsNotNull(secondCall.Tools);
        CollectionAssert.AreEqual(
            new[] { "user", "assistant", "user" },
            secondCall.Messages.Select(m => m.Role).ToArray());
        CollectionAssert.AreEqual(
            new[] { "tool_result", "tool_result" },
            secondCall.Messages[2].BlockTypes);

        // Call 3 (forced summary, tools == null): trailing user message must end with an explicit text instruction
        // so OpenAI/vLLM chat templates do not terminate on role=tool and trigger another <tool_call>.
        var forcedSummaryCall = callSnapshots[2];
        Assert.IsNull(forcedSummaryCall.Tools);
        CollectionAssert.AreEqual(
            new[] { "user", "assistant", "user", "assistant", "user" },
            forcedSummaryCall.Messages.Select(m => m.Role).ToArray());
        CollectionAssert.AreEqual(
            new[] { "tool_result", "tool_result", "text" },
            forcedSummaryCall.Messages[^1].BlockTypes);
    }

    [TestMethod]
    public async Task SubagentBase_WhenForcedSummaryStillEmitsToolUse_RecoversWithPlainTextSummary()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);

        using var scope = Server!.Services.CreateScope();
        var toolRegistry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();

        var callCount = 0;
        var client = new FullInspectingModelClient((_, messages, tools) =>
        {
            callCount++;
            if (callCount <= 2)
            {
                return new ClaudeResponse
                {
                    StopReason = "tool_use",
                    Content =
                    [
                        ClaudeContentBlock.ToolUse($"iter-{callCount}", "GetMyTasks", new Dictionary<string, object?>())
                    ]
                };
            }

            if (callCount == 3)
            {
                // Simulate local model stubbornly emitting <tool_call> with empty text on forced summary
                Assert.IsNull(tools);
                return new ClaudeResponse
                {
                    StopReason = "tool_use",
                    Content =
                    [
                        ClaudeContentBlock.ToolUse("stray-call-1", "GetCardById", new Dictionary<string, object?> { ["cardId"] = 1 })
                    ]
                };
            }

            // Recovery call: must have synthetic disabled tool_result + trailing text instruction and tools == null
            Assert.IsNull(tools);
            var trailingBlocks = messages[^1].Content as List<ClaudeContentBlock>;
            Assert.IsNotNull(trailingBlocks);
            Assert.AreEqual("tool_result", trailingBlocks[0].Type);
            StringAssert.Contains(trailingBlocks[0].Content as string ?? "", "disabled");
            Assert.AreEqual("text", trailingBlocks[1].Type);

            return new ClaudeResponse
            {
                StopReason = "end_turn",
                Content = [ClaudeContentBlock.TextBlock("Recovered plain-text daily plan.")]
            };
        });

        var subagent = new TwoStepTestSubagent(toolRegistry, client, Server.Services, loggerFactory);
        var result = await subagent.ExecuteWithResultAsync(userId, "Analyze tasks.", CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual("Recovered plain-text daily plan.", result.Output);
        Assert.AreEqual(4, callCount);
    }

    private string GetUserIdByEmail(string email)
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        return db.Users.Single(u => u.Email == email).Id;
    }

    private sealed class TwoStepTestSubagent(
        ToolRegistry toolRegistry,
        IAgentModelClient modelClient,
        IServiceProvider rootServices,
        ILoggerFactory loggerFactory)
        : SubagentBase(toolRegistry, modelClient, rootServices, loggerFactory)
    {
        public override string Name => "TwoStepTest";
        public override string Description => "Test subagent with MaxIterations = 2.";
        protected override string SystemPrompt => "You are a test subagent.";
        public override string[] ToolNames => ["GetBoards", "GetMyTasks", "GetCardById"];
        protected override int MaxIterations => 2;
    }

    [TestMethod]
    public async Task Subagents_SelectChatProfileForInteractiveAndBackgroundProfileForReports()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);

        using var scope = Server!.Services.CreateScope();
        var toolRegistry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();

        var client = new FullInspectingModelClient((_, _, _) => new ClaudeResponse
        {
            StopReason = "end_turn",
            Content = [ClaudeContentBlock.TextBlock("Done.")]
        });

        var taskPlanning = new TaskPlanningSubagent(toolRegistry, client, Server.Services, loggerFactory);
        var dailyPlanning = new DailyPlanningSubagent(toolRegistry, client, Server.Services, loggerFactory);
        var dailySummary = new DailySummarySubagent(toolRegistry, client, Server.Services, loggerFactory);
        var weeklyReport = new WeeklyReportSubagent(toolRegistry, client, Server.Services, loggerFactory);

        Assert.IsTrue((await taskPlanning.ExecuteWithResultAsync(userId, "Plan task.", CancellationToken.None)).Succeeded);
        Assert.IsTrue((await dailyPlanning.ExecuteWithResultAsync(userId, "Plan day.", CancellationToken.None)).Succeeded);
        Assert.IsTrue((await dailySummary.ExecuteWithResultAsync(userId, "Summarize day.", CancellationToken.None)).Succeeded);
        Assert.IsTrue((await weeklyReport.ExecuteWithResultAsync(userId, "Summarize week.", CancellationToken.None)).Succeeded);

        CollectionAssert.AreEqual(
            new[]
            {
                AgentModelProfile.Chat,
                AgentModelProfile.Background,
                AgentModelProfile.Background,
                AgentModelProfile.Background
            },
            client.ObservedProfiles);
    }

    private sealed class FullInspectingModelClient(
        Func<string, List<ClaudeMessage>, List<ClaudeTool>?, ClaudeResponse> responder) : IAgentModelClient
    {
        public List<AgentModelProfile> ObservedProfiles { get; } = [];

        public Task<ClaudeResponse> SendAsync(
            string systemPrompt,
            List<ClaudeMessage> messages,
            List<ClaudeTool>? tools,
            CancellationToken cancellationToken = default,
            int maxTokens = 4096,
            AgentModelProfile modelProfile = AgentModelProfile.Chat)
        {
            ObservedProfiles.Add(modelProfile);
            return Task.FromResult(responder(systemPrompt, messages, tools));
        }
    }
}
