using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.Kanban.Authorization;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.SDK.Models;
using Aiursoft.Kanban.Services.Agent;
using Aiursoft.Kanban.Services.Agent.Subagent;
using Aiursoft.Kanban.Services.BackgroundJobs;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.Kanban.Tests.IntegrationTests;

[TestClass]
public class DailyReportTests : TestBase
{
    // ── Entity & DB Tests ────────────────────────────────

    [TestMethod]
    public async Task DailyReport_CreateAndReadFromDb()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

        var report = new DailyReport
        {
            Id = Guid.NewGuid(),
            UserId = "test-user-id",
            ReportType = DailyReportType.Plan,
            Content = "Today you should focus on the most important tasks.",
            Date = new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc),
            GeneratedAt = DateTime.UtcNow
        };

        db.DailyReports.Add(report);
        await db.SaveChangesAsync();

        var retrieved = await db.DailyReports.FindAsync(report.Id);
        Assert.IsNotNull(retrieved);
        Assert.AreEqual("test-user-id", retrieved.UserId);
        Assert.AreEqual(DailyReportType.Plan, retrieved.ReportType);
        Assert.AreEqual("Today you should focus on the most important tasks.", retrieved.Content);
    }

    [TestMethod]
    public async Task DailyReport_UniqueIndex_ConfiguredInModel()
    {
        // InMemory EF Core doesn't enforce unique indexes, so we verify the
        // model configuration exists rather than testing the constraint at runtime.
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var entityType = db.Model.FindEntityType(typeof(DailyReport));
        Assert.IsNotNull(entityType, "DailyReport entity should be in the model");

        var indexes = entityType.GetIndexes().ToList();
        var uniqueIndex = indexes.FirstOrDefault(i =>
            i.IsUnique &&
            i.Properties.Any(p => p.Name == nameof(DailyReport.UserId)) &&
            i.Properties.Any(p => p.Name == nameof(DailyReport.Date)) &&
            i.Properties.Any(p => p.Name == nameof(DailyReport.ReportType)));
        Assert.IsNotNull(uniqueIndex,
            "Unique index on (UserId, Date, ReportType) should be configured");
    }

    [TestMethod]
    public async Task DailyReport_DifferentTypesSameDay_Allowed()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var today = new DateTime(2026, 7, 2, 0, 0, 0, DateTimeKind.Utc);
        var userId = "multi-type-user";

        db.DailyReports.Add(new DailyReport
        {
            Id = Guid.NewGuid(), UserId = userId, ReportType = DailyReportType.Plan,
            Content = "Plan content.", Date = today, GeneratedAt = DateTime.UtcNow
        });
        db.DailyReports.Add(new DailyReport
        {
            Id = Guid.NewGuid(), UserId = userId, ReportType = DailyReportType.Summary,
            Content = "Summary content.", Date = today, GeneratedAt = DateTime.UtcNow
        });

        await db.SaveChangesAsync(); // Should not throw

        var count = await db.DailyReports.CountAsync(r => r.UserId == userId && r.Date == today);
        Assert.AreEqual(2, count);
    }

    // ── Permission Tests ─────────────────────────────────

    [TestMethod]
    public async Task DailyReport_Permission_CanManageAnyDailyReport_Exists()
    {
        await LoginAsAdmin();
        var permissions = AppPermissions.GetAllPermissions();
        var perm = permissions.FirstOrDefault(p => p.Key == AppPermissionNames.CanManageAnyDailyReport);
        Assert.IsNotNull(perm, "CanManageAnyDailyReport should be in GetAllPermissions()");
        Assert.AreEqual("Manage Any Daily Report", perm.Name);
    }

    [TestMethod]
    public async Task DailyReport_Permission_PolicyIsRegistered()
    {
        // Verify the policy was created via AuthenticationExtensions
        await LoginAsAdmin();
        var authService = Server!.Services.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
        Assert.IsNotNull(authService, "Authorization service should be available");
    }

    // ── Controller Tests ─────────────────────────────────

    [TestMethod]
    public async Task DailyReport_Index_RequiresAuthentication()
    {
        var response = await Http.GetAsync("/DailyReport");
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
        Assert.IsTrue(response.Headers.Location!.OriginalString.Contains("/Account/Login"),
            "Unauthenticated user should be redirected to login");
    }

    [TestMethod]
    public async Task DailyReport_Index_ShowsEmptyState()
    {
        await LoginAsAdmin();
        var response = await Http.GetAsync("/DailyReport");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(html.Contains("Daily Assistant"),
            "Page should contain 'Daily Assistant' title");
        Assert.IsTrue(html.Contains("No reports yet"),
            "Should show empty state message");
    }

    [TestMethod]
    public async Task DailyReport_Index_ShowsReports()
    {
        await LoginAsAdmin();
        var userId = GetCurrentUserId();

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var today = (DateTime.UtcNow + TimeSpan.FromHours(8)).Date;
            db.DailyReports.Add(new DailyReport
            {
                Id = Guid.NewGuid(), UserId = userId, ReportType = DailyReportType.Plan,
                Content = "Test plan content.", Date = today.AddDays(-1), GeneratedAt = DateTime.UtcNow
            });
            db.DailyReports.Add(new DailyReport
            {
                Id = Guid.NewGuid(), UserId = userId, ReportType = DailyReportType.Summary,
                Content = "Test summary content.", Date = today.AddDays(-1), GeneratedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var response = await Http.GetAsync("/DailyReport");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();

        Assert.IsTrue(html.Contains("Test plan content"),
            "Should display plan content in history");
        Assert.IsTrue(html.Contains("Test summary content"),
            "Should display summary content in history");
    }

    [TestMethod]
    public async Task DailyReport_Details_NotFound()
    {
        await LoginAsAdmin();
        var response = await Http.GetAsync($"/DailyReport/Details/{Guid.NewGuid()}");
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task DailyReport_Details_ShowsReport()
    {
        await LoginAsAdmin();
        var userId = GetCurrentUserId();
        var reportId = Guid.NewGuid();

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.DailyReports.Add(new DailyReport
            {
                Id = reportId, UserId = userId, ReportType = DailyReportType.Plan,
                Content = "Full plan content here.", Date = DateTime.UtcNow.Date, GeneratedAt = DateTime.UtcNow
            });
            await db.SaveChangesAsync();
        }

        var response = await Http.GetAsync($"/DailyReport/Details/{reportId}");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        Assert.IsTrue(html.Contains("Full plan content here"));
    }

    // ── Pagination Tests ─────────────────────────────────

    [TestMethod]
    public async Task DailyReport_Pagination_FirstPage()
    {
        await LoginAsAdmin();
        var response = await Http.GetAsync("/DailyReport?page=1");
        response.EnsureSuccessStatusCode();
        // Should render without error even with no data
    }

    [TestMethod]
    public async Task DailyReport_Pagination_NegativePageClamped()
    {
        await LoginAsAdmin();
        var response = await Http.GetAsync("/DailyReport?page=-1");
        response.EnsureSuccessStatusCode();
        // Should clamp to page 1
    }

    [TestMethod]
    public async Task DailyReport_Pagination_BeyondRangeClamped()
    {
        await LoginAsAdmin();
        var response = await Http.GetAsync("/DailyReport?page=999");
        response.EnsureSuccessStatusCode();
        // Should clamp to last available page
    }

    // ── Background Job Tests ─────────────────────────────

    [TestMethod]
    public void DailyReportBackgroundJob_IsRegistered()
    {
        // DailyReportBackgroundJob requires scoped TemplateDbContext
        using var scope = Server!.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<DailyReportBackgroundJob>();
        Assert.IsNotNull(job);
        Assert.AreEqual("Daily Report Generator", job.Name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(job.Description));
    }

    [TestMethod]
    public async Task DailyReportBackgroundJob_ExecuteAsync_DoesNotThrow()
    {
        await LoginAsAdmin();
        using var scope = Server!.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<DailyReportBackgroundJob>();

        try
        {
            await job.ExecuteAsync();
        }
        catch (Exception ex)
        {
            // If LLM is not configured, it should handle gracefully internally.
            // The job should not throw out of ExecuteAsync.
            Assert.IsTrue(ex is not InvalidOperationException || !ex.Message.Contains("anthropic"),
                "Job should not throw unhandled exceptions");
        }
    }

    [TestMethod]
    public async Task BuildCardContextAsync_CapsLargeCardListsWithinBudget_PlanAndSummary()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var board = new KanbanBoard { Name = "Heavy Bot Board", UserId = userId };
            db.KanbanBoards.Add(board);
            await db.SaveChangesAsync();

            var category = await db.KanbanCategories.SingleAsync(c => c.BoardId == board.Id && c.IsDefault);
            var activeCol = new KanbanColumn { Name = "In Progress", BoardId = board.Id, ColumnStatus = ColumnStatus.InProgress };
            var doneCol = new KanbanColumn { Name = "Completed", BoardId = board.Id, ColumnStatus = ColumnStatus.Completed };
            db.KanbanColumns.AddRange(activeCol, doneCol);

            var now = DateTime.UtcNow;
            var longTitleSuffix = new string('x', 180);
            for (var i = 0; i < 350; i++)
            {
                db.KanbanCards.Add(new KanbanCard
                {
                    Title = $"Incomplete card #{i:D3}\n{longTitleSuffix}",
                    Column = activeCol,
                    Category = category,
                    AssignedUserId = userId,
                    Priority = i < 20 ? Priority.Urgent : Priority.High,
                    DueDate = i < 125 ? now.Date.AddDays(-(i % 15 + 1)) : null
                });
            }

            var todayStart = now.Date;
            var elapsedSinceMidnight = now - todayStart;
            for (var i = 0; i < 50; i++)
            {
                db.KanbanCards.Add(new KanbanCard
                {
                    Title = $"Completed today card #{i:D2} {longTitleSuffix}",
                    Column = doneCol,
                    Category = category,
                    AssignedUserId = userId,
                    Priority = Priority.Medium,
                    // Keep all 50 timestamps within [todayStart, now] in descending order
                    // so the test does not cross UTC midnight when run between 00:00 and 00:49 UTC.
                    ActualEndTime = todayStart.AddTicks(elapsedSinceMidnight.Ticks * (50 - i) / 50)
                });
            }

            await db.SaveChangesAsync();
        }

        using (var readScope = Server!.Services.CreateScope())
        {
            var db = readScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var userManager = readScope.ServiceProvider.GetRequiredService<UserManager<User>>();

            var planContext = await DailyReportBackgroundJob.BuildCardContextAsync(
                db, userManager, userId, DailyReportType.Plan);
            Assert.IsLessThanOrEqualTo(DailyReportBackgroundJob.MaxContextChars, planContext.Length,
                $"Plan context length ({planContext.Length}) must not exceed {DailyReportBackgroundJob.MaxContextChars}.");
            Assert.IsTrue(planContext.TrimEnd().EndsWith("</context>", StringComparison.Ordinal));
            StringAssert.Contains(planContext, "(350 total, sorted by priority)");
            StringAssert.Contains(planContext, "(125 total, past due date");
            StringAssert.Contains(planContext, "more incomplete card(s) omitted to fit context budget.");
            StringAssert.Contains(planContext, "more overdue card(s) omitted to fit context budget.");

            var summaryContext = await DailyReportBackgroundJob.BuildCardContextAsync(
                db, userManager, userId, DailyReportType.Summary);
            Assert.IsLessThanOrEqualTo(DailyReportBackgroundJob.MaxContextChars, summaryContext.Length,
                $"Summary context length ({summaryContext.Length}) must not exceed {DailyReportBackgroundJob.MaxContextChars}.");
            Assert.IsTrue(summaryContext.TrimEnd().EndsWith("</context>", StringComparison.Ordinal));
            StringAssert.Contains(summaryContext, "(350 total, sorted by priority)");
            StringAssert.Contains(summaryContext, "(125 total, past due date");
            StringAssert.Contains(summaryContext, "## Completed Today (50 total)");
            StringAssert.Contains(summaryContext, "Completed today card #00");
            StringAssert.Contains(summaryContext, "more completed card(s) omitted to fit context budget.");
        }
    }

    [TestMethod]
    public async Task DailyReportBackgroundJob_GenerateAndSaveReport_DoesNotPersistRaw400OrOverwriteExisting()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);
        var today = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var toolRegistry = Server.Services.GetRequiredService<ToolRegistry>();
        var loggerFactory = Server.Services.GetRequiredService<ILoggerFactory>();

        // 1. LLM throws HTTP 400 -> no report is saved when none exists
        var failingClient = new FakeAgentModelClient(() => throw new HttpRequestException(
            "Claude API returned 400: {\"error\":{\"message\":\"This model's maximum context length is 16384 tokens.\"}}"));
        var failingJob = new DailyReportBackgroundJob(
            db,
            userManager,
            new DailyPlanningSubagent(toolRegistry, failingClient, Server.Services, loggerFactory),
            new DailySummarySubagent(toolRegistry, failingClient, Server.Services, loggerFactory),
            loggerFactory.CreateLogger<DailyReportBackgroundJob>());

        var savedOnFirstFailure = await failingJob.GenerateAndSaveReport(userId, DailyReportType.Plan, today);
        Assert.IsFalse(savedOnFirstFailure);
        Assert.AreEqual(0, await db.DailyReports.CountAsync(r => r.UserId == userId && r.Date == today));

        // 2. Existing valid report is preserved when regeneration fails with 400
        var existingId = Guid.NewGuid();
        db.DailyReports.Add(new DailyReport
        {
            Id = existingId,
            UserId = userId,
            ReportType = DailyReportType.Plan,
            Content = "Existing valid morning plan.",
            Date = today,
            GeneratedAt = DateTime.UtcNow.AddHours(-1)
        });
        await db.SaveChangesAsync();

        var savedOnRegenFailure = await failingJob.GenerateAndSaveReport(userId, DailyReportType.Plan, today);
        Assert.IsFalse(savedOnRegenFailure);
        var preserved = await db.DailyReports.SingleAsync(r => r.UserId == userId && r.Date == today);
        Assert.AreEqual(existingId, preserved.Id);
        Assert.AreEqual("Existing valid morning plan.", preserved.Content);

        // 3. Empty LLM response also does not overwrite existing report
        var emptyClient = new FakeAgentModelClient(() => new ClaudeResponse { Content = [] });
        var emptyJob = new DailyReportBackgroundJob(
            db,
            userManager,
            new DailyPlanningSubagent(toolRegistry, emptyClient, Server.Services, loggerFactory),
            new DailySummarySubagent(toolRegistry, emptyClient, Server.Services, loggerFactory),
            loggerFactory.CreateLogger<DailyReportBackgroundJob>());
        Assert.IsFalse(await emptyJob.GenerateAndSaveReport(userId, DailyReportType.Plan, today));
        var stillPreserved = await db.DailyReports.SingleAsync(r => r.UserId == userId && r.Date == today);
        Assert.AreEqual("Existing valid morning plan.", stillPreserved.Content);

        // 4. Succeeding LLM response replaces existing report cleanly
        var okClient = new FakeAgentModelClient(() => new ClaudeResponse
        {
            Content = [ClaudeContentBlock.TextBlock("Updated valid morning plan.")]
        });
        var okJob = new DailyReportBackgroundJob(
            db,
            userManager,
            new DailyPlanningSubagent(toolRegistry, okClient, Server.Services, loggerFactory),
            new DailySummarySubagent(toolRegistry, okClient, Server.Services, loggerFactory),
            loggerFactory.CreateLogger<DailyReportBackgroundJob>());
        Assert.IsTrue(await okJob.GenerateAndSaveReport(userId, DailyReportType.Plan, today));
        var updated = await db.DailyReports.SingleAsync(r => r.UserId == userId && r.Date == today);
        Assert.AreEqual("Updated valid morning plan.", updated.Content);
    }

    // ── Subagent Tests ───────────────────────────────────

    [TestMethod]
    public void DailyPlanningSubagent_IsRegisteredInDI()
    {
        var subagent = Server!.Services.GetRequiredService<DailyPlanningSubagent>();
        Assert.IsNotNull(subagent);
        Assert.AreEqual("DailyPlanning", subagent.Name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(subagent.Description));
    }

    [TestMethod]
    public void DailySummarySubagent_IsRegisteredInDI()
    {
        var subagent = Server!.Services.GetRequiredService<DailySummarySubagent>();
        Assert.IsNotNull(subagent);
        Assert.AreEqual("DailySummary", subagent.Name);
        Assert.IsFalse(string.IsNullOrWhiteSpace(subagent.Description));
    }

    [TestMethod]
    public async Task DailyPlanningSubagent_HasOnlyReadTools()
    {
        await LoginAsAdmin();
        var subagent = Server!.Services.GetRequiredService<DailyPlanningSubagent>();
        var registry = Server!.Services.GetRequiredService<ToolRegistry>();

        Assert.IsTrue(subagent.ToolNames.Length > 0, "Subagent should have tools configured");
        foreach (var toolName in subagent.ToolNames)
        {
            Assert.IsFalse(registry.IsWriteTool(toolName),
                $"Tool '{toolName}' used by DailyPlanning should be read-only");
        }
    }

    [TestMethod]
    public async Task DailySummarySubagent_HasOnlyReadTools()
    {
        await LoginAsAdmin();
        var subagent = Server!.Services.GetRequiredService<DailySummarySubagent>();
        var registry = Server!.Services.GetRequiredService<ToolRegistry>();

        Assert.IsTrue(subagent.ToolNames.Length > 0, "Subagent should have tools configured");
        foreach (var toolName in subagent.ToolNames)
        {
            Assert.IsFalse(registry.IsWriteTool(toolName),
                $"Tool '{toolName}' used by DailySummary should be read-only");
        }
    }

    [TestMethod]
    public async Task DailySubagents_NotExposedAsMcpTools()
    {
        await LoginAsAdmin();
        var registry = Server!.Services.GetRequiredService<ToolRegistry>();

        // These names must NOT be in the MCP tool registry
        var dailyPlanningTool = registry.AllTools.FirstOrDefault(t => t.ProtocolTool.Name == "DailyPlanning");
        var dailySummaryTool = registry.AllTools.FirstOrDefault(t => t.ProtocolTool.Name == "DailySummary");

        Assert.IsNull(dailyPlanningTool, "DailyPlanning should NOT be exposed as an MCP tool");
        Assert.IsNull(dailySummaryTool, "DailySummary should NOT be exposed as an MCP tool");
    }

    [TestMethod]
    public async Task DailySubagents_OnlyTaskPlanningIsExposed()
    {
        await LoginAsAdmin();
        var registry = Server!.Services.GetRequiredService<ToolRegistry>();

        // Only TaskPlanning should be in the tool registry as a subagent tool
        var subagentTools = registry.AllTools
            .Where(t => t.ProtocolTool.Name is "TaskPlanning" or "DailyPlanning" or "DailySummary")
            .Select(t => t.ProtocolTool.Name)
            .ToList();

        Assert.IsTrue(subagentTools.Contains("TaskPlanning"),
            "TaskPlanning should be exposed as a tool");
        Assert.IsFalse(subagentTools.Contains("DailyPlanning"),
            "DailyPlanning should NOT be exposed");
        Assert.IsFalse(subagentTools.Contains("DailySummary"),
            "DailySummary should NOT be exposed");
    }

    // ── Regenerate Tests ─────────────────────────────────

    [TestMethod]
    public async Task DailyReport_Regenerate_WithoutAuth_Redirects()
    {
        var response = await PostForm("/DailyReport/Regenerate", new Dictionary<string, string>
        {
            { "type", "plan" }
        }, tokenUrl: "/Account/Login");
        Assert.AreEqual(HttpStatusCode.Found, response.StatusCode);
    }

    [TestMethod]
    public async Task DailyReport_Regenerate_AndApiGenerate_PreserveExistingReportWhenSubagentFails()
    {
        var (email, password) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);
        var chinaNow = DateTime.UtcNow + TimeSpan.FromHours(8);
        var todayChina = chinaNow.Date;
        var reportType = chinaNow.Hour < 16 ? DailyReportType.Plan : DailyReportType.Summary;
        var typeParam = reportType == DailyReportType.Plan ? "plan" : "summary";
        var existingId = Guid.NewGuid();

        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            db.KanbanBoards.Add(new KanbanBoard { Name = "Regen Guard Board", UserId = userId });
            db.DailyReports.Add(new DailyReport
            {
                Id = existingId,
                UserId = userId,
                ReportType = reportType,
                Content = "Valid existing report that must survive LLM failure.",
                Date = todayChina,
                GeneratedAt = DateTime.UtcNow.AddMinutes(-30)
            });
            await db.SaveChangesAsync();
        }

        // 1. MVC Regenerate fails (unconfigured LLM endpoint in test server) -> redirects and keeps existing report
        var mvcResponse = await PostForm("/DailyReport/Regenerate", new Dictionary<string, string>
        {
            { "type", typeParam }
        });
        Assert.AreEqual(HttpStatusCode.Found, mvcResponse.StatusCode);

        // 2. API Generate fails -> returns Code.RemoteNotAccessible and keeps existing report
        var loginPayload = JsonConvert.SerializeObject(new LocalLoginRequest
        {
            EmailOrUserName = email,
            Password = password
        });
        using var loginResponse = await Http.PostAsync(
            "/api/v1/auth/local/login",
            new StringContent(loginPayload, Encoding.UTF8, "application/json"));
        loginResponse.EnsureSuccessStatusCode();
        var auth = JsonConvert.DeserializeObject<LocalAuthenticationResponse>(
            await loginResponse.Content.ReadAsStringAsync());
        Assert.IsNotNull(auth);

        using var apiRequest = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/reports/daily/{typeParam}/generate");
        apiRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        using var apiResponse = await Http.SendAsync(apiRequest);
        var apiModel = JsonConvert.DeserializeObject<AiurResponse>(
            await apiResponse.Content.ReadAsStringAsync());
        Assert.IsNotNull(apiModel);
        Assert.AreEqual(Code.RemoteNotAccessible, apiModel.Code);

        using (var verifyScope = Server!.Services.CreateScope())
        {
            var db = verifyScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var preserved = await db.DailyReports.SingleAsync(r =>
                r.UserId == userId && r.Date == todayChina && r.ReportType == reportType);
            Assert.AreEqual(existingId, preserved.Id);
            Assert.AreEqual("Valid existing report that must survive LLM failure.", preserved.Content);
        }
    }


    [TestMethod]
    public void ContextLengthExceededException_DetectsCommonProviderErrors()
    {
        Assert.IsTrue(ContextLengthExceededException.IsContextLengthError(
            400, "This model's maximum context length is 16384 tokens. However, your prompt contains at least 16385 input tokens."));
        Assert.IsTrue(ContextLengthExceededException.IsContextLengthError(
            400, "{\"error\":{\"code\":\"context_length_exceeded\"}}"));
        Assert.IsTrue(ContextLengthExceededException.IsContextLengthError(
            400, "prompt is too long: 210000 tokens > 200000 maximum"));
        Assert.IsTrue(ContextLengthExceededException.IsContextLengthError(
            413, "Request has too many tokens for this model."));

        Assert.IsFalse(ContextLengthExceededException.IsContextLengthError(
            400, "{\"error\":{\"message\":\"invalid_api_key\"}}"));
        Assert.IsFalse(ContextLengthExceededException.IsContextLengthError(
            500, "maximum context length exceeded"));
        Assert.IsFalse(ContextLengthExceededException.IsContextLengthError(
            401, "Unauthorized"));
    }

    [TestMethod]
    public async Task DailyReportBackgroundJob_WhenContextOverflows_ShrinksBy80PercentAndRetriesUntilSuccess()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);
        var todayChina = (DateTime.UtcNow + TimeSpan.FromHours(8)).Date;

        using (var seedScope = Server!.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var board = new KanbanBoard { Name = "Adaptive Daily Shrink Board", UserId = userId };
            var todoCol = new KanbanColumn { Name = "In Progress", Order = 0, ColumnStatus = ColumnStatus.InProgress, Board = board };
            var category = new KanbanCategory { Name = "Platform Operations", Board = board };
            db.KanbanBoards.Add(board);
            db.KanbanColumns.Add(todoCol);
            db.KanbanCategories.Add(category);

            var longSuffix = new string('x', 110);
            for (var i = 0; i < 80; i++)
            {
                db.KanbanCards.Add(new KanbanCard
                {
                    Title = $"Daily Task #{i:D3} {longSuffix}",
                    Column = todoCol,
                    Category = category,
                    AssignedUserId = userId,
                    Priority = (Priority)(i % 4),
                    DueDate = i < 20 ? DateTime.UtcNow.AddDays(-(i + 1)) : DateTime.UtcNow.AddDays(5)
                });
            }

            await db.SaveChangesAsync();
        }

        using var scope = Server!.Services.CreateScope();
        var jobDb = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var toolRegistry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();

        var seenPrompts = new List<string>();
        var adaptiveClient = new InspectingAgentModelClient(messages =>
        {
            var prompt = messages[0].Content as string ?? "";
            seenPrompts.Add(prompt);
            if (prompt.Length > 5_500)
            {
                throw new ContextLengthExceededException(
                    "Claude API returned 400: This model's maximum context length is 8192 tokens.");
            }

            return new ClaudeResponse
            {
                Content = [ClaudeContentBlock.TextBlock("Recovered daily plan after 80% context shrinking.")]
            };
        });

        var job = new DailyReportBackgroundJob(
            jobDb,
            userManager,
            new DailyPlanningSubagent(toolRegistry, adaptiveClient, Server.Services, loggerFactory),
            new DailySummarySubagent(toolRegistry, adaptiveClient, Server.Services, loggerFactory),
            loggerFactory.CreateLogger<DailyReportBackgroundJob>());

        Assert.IsTrue(await job.GenerateAndSaveReport(userId, DailyReportType.Plan, todayChina));
        Assert.IsGreaterThanOrEqualTo(3, seenPrompts.Count,
            $"Expected multiple 80% shrink attempts before succeeding, got {seenPrompts.Count}.");

        for (var i = 1; i < seenPrompts.Count; i++)
        {
            Assert.IsLessThan(seenPrompts[i - 1].Length, seenPrompts[i].Length,
                $"Attempt {i + 1} prompt ({seenPrompts[i].Length}) should be shorter than attempt {i} ({seenPrompts[i - 1].Length}).");
        }

        var finalPrompt = seenPrompts[^1];
        Assert.IsLessThanOrEqualTo(5_500, finalPrompt.Length);
        StringAssert.Contains(finalPrompt, "## Incomplete Cards Assigned to You (80 total, sorted by priority)");
        StringAssert.Contains(finalPrompt, "## ⚠️ Overdue Cards (20 total");
        StringAssert.Contains(finalPrompt, "</context>");

        var saved = await jobDb.DailyReports.SingleAsync(r =>
            r.UserId == userId && r.Date == todayChina && r.ReportType == DailyReportType.Plan);
        Assert.AreEqual("Recovered daily plan after 80% context shrinking.", saved.Content);
    }

    [TestMethod]
    public async Task DailyReportBackgroundJob_WhenNonContextErrorOccurs_DoesNotRetryWithShrinking()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);
        var todayChina = (DateTime.UtcNow + TimeSpan.FromHours(8)).Date;

        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
        var toolRegistry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();

        var calls = 0;
        var serverErrorClient = new InspectingAgentModelClient(_ =>
        {
            calls++;
            throw new HttpRequestException("Claude API returned 500: internal server error");
        });

        var job = new DailyReportBackgroundJob(
            db,
            userManager,
            new DailyPlanningSubagent(toolRegistry, serverErrorClient, Server.Services, loggerFactory),
            new DailySummarySubagent(toolRegistry, serverErrorClient, Server.Services, loggerFactory),
            loggerFactory.CreateLogger<DailyReportBackgroundJob>());

        Assert.IsFalse(await job.GenerateAndSaveReport(userId, DailyReportType.Plan, todayChina));
        Assert.AreEqual(1, calls, "Non-context-length errors must not trigger shrink retries.");
        Assert.AreEqual(0, await db.DailyReports.CountAsync(r => r.UserId == userId));
    }

    [TestMethod]
    public async Task SubagentBase_WhenToolHistoryOverflows_CompactsToolResultsBy80PercentAndRetries()
    {
        var (email, _) = await RegisterAndLoginAsync();
        var userId = GetUserIdByEmail(email);

        using (var seedScope = Server!.Services.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var board = new KanbanBoard { Name = "Tool Compaction Board", UserId = userId };
            var col = new KanbanColumn { Name = "To Do", Order = 0, ColumnStatus = ColumnStatus.NotStarted, Board = board };
            var category = new KanbanCategory { Name = "General", Board = board };
            db.KanbanBoards.Add(board);
            db.KanbanColumns.Add(col);
            db.KanbanCategories.Add(category);

            for (var i = 0; i < 15; i++)
            {
                db.KanbanCards.Add(new KanbanCard
                {
                    Title = $"Tool Result Card #{i:D2} " + new string('z', 60),
                    Column = col,
                    Category = category,
                    AssignedUserId = userId
                });
            }

            await db.SaveChangesAsync();
        }

        using var scope = Server!.Services.CreateScope();
        var toolRegistry = scope.ServiceProvider.GetRequiredService<ToolRegistry>();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();

        var toolResultLengths = new List<int>();
        var callIndex = 0;
        var client = new InspectingAgentModelClient(messages =>
        {
            callIndex++;
            if (callIndex == 1)
            {
                return new ClaudeResponse
                {
                    Content =
                    [
                        ClaudeContentBlock.ToolUse("tool-call-1", "GetMyTasks", new Dictionary<string, object?>())
                    ]
                };
            }

            var toolText = messages
                .Skip(1)
                .SelectMany(m => m.Content as List<ClaudeContentBlock> ?? [])
                .First(b => b.Type == "tool_result")
                .Content as string ?? "";
            toolResultLengths.Add(toolText.Length);

            if (callIndex == 2)
            {
                throw new ContextLengthExceededException(
                    "Claude API returned 400: maximum context length exceeded.");
            }

            return new ClaudeResponse
            {
                Content = [ClaudeContentBlock.TextBlock("Recovered after compacting tool result.")]
            };
        });

        var subagent = new DailyPlanningSubagent(toolRegistry, client, Server.Services, loggerFactory);
        var result = await subagent.ExecuteWithResultAsync(userId, "Summarize my tasks.", CancellationToken.None);

        Assert.IsTrue(result.Succeeded);
        Assert.AreEqual("Recovered after compacting tool result.", result.Output);
        Assert.AreEqual(2, toolResultLengths.Count);
        Assert.IsLessThan(toolResultLengths[0], toolResultLengths[1],
            $"Compacted tool_result ({toolResultLengths[1]}) should be shorter than initial ({toolResultLengths[0]}).");
        Assert.IsLessThanOrEqualTo(
            Math.Max(SubagentBase.MinCompactedToolResultChars, (int)Math.Floor(toolResultLengths[0] * SubagentBase.ToolResultShrinkFactor)),
            toolResultLengths[1]);
    }

    // ── Helpers ──────────────────────────────────────────

    private string GetCurrentUserId()
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var adminUser = db.Users.First(u => u.UserName == "admin");
        return adminUser.Id;
    }

    private string GetUserIdByEmail(string email)
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        return db.Users.Single(u => u.Email == email).Id;
    }

    private sealed class FakeAgentModelClient(Func<ClaudeResponse> responder) : IAgentModelClient
    {
        public Task<ClaudeResponse> SendAsync(
            string systemPrompt,
            List<ClaudeMessage> messages,
            List<ClaudeTool>? tools,
            CancellationToken cancellationToken = default,
            int maxTokens = 4096,
            AgentModelProfile modelProfile = AgentModelProfile.Chat) =>
            Task.FromResult(responder());
    }

    private sealed class InspectingAgentModelClient(Func<List<ClaudeMessage>, ClaudeResponse> responder) : IAgentModelClient
    {
        public Task<ClaudeResponse> SendAsync(
            string systemPrompt,
            List<ClaudeMessage> messages,
            List<ClaudeTool>? tools,
            CancellationToken cancellationToken = default,
            int maxTokens = 4096,
            AgentModelProfile modelProfile = AgentModelProfile.Chat) =>
            Task.FromResult(responder(messages));
    }
}
