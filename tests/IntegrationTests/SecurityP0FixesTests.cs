using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.SDK.Models;
using Aiursoft.Kanban.Services.Agent;
using Aiursoft.Kanban.Services.BackgroundJobs;
using Aiursoft.Kanban.Services.Tools.Read;
using Aiursoft.Kanban.Services.Tools.Write;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.Kanban.Tests.IntegrationTests;

[TestClass]
public class SecurityP0FixesTests : TestBase
{
    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Aiursoft.Kanban.sln")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate Aiursoft.Kanban.sln.");
    }

    private async Task<string> AuthenticateLocalApiAsync(string email, string password)
    {
        var payload = new StringContent(
            JsonConvert.SerializeObject(new LocalLoginRequest
            {
                EmailOrUserName = email,
                Password = password
            }),
            Encoding.UTF8,
            "application/json");
        using var response = await Http.PostAsync("/api/v1/auth/local/login", payload);
        response.EnsureSuccessStatusCode();
        var body = JsonConvert.DeserializeObject<LocalAuthenticationResponse>(await response.Content.ReadAsStringAsync());
        Assert.IsNotNull(body);
        Assert.IsFalse(string.IsNullOrWhiteSpace(body.AccessToken));
        return body.AccessToken;
    }

    [TestMethod]
    public void P0_046_AndroidReleaseNetworkSecurityConfig_DoesNotTrustPrivateDevCaOrBypassTls()
    {
        var root = GetRepoRoot();
        var androidDir = Path.Combine(root, "src", "Aiursoft.Kanban.Android");
        var configPath = Path.Combine(androidDir, "Resources", "xml", "network_security_config.xml");
        Assert.IsTrue(File.Exists(configPath), "Android network_security_config.xml must exist.");

        var doc = XDocument.Load(configPath);
        var baseConfig = doc.Root?.Element("base-config");
        Assert.IsNotNull(baseConfig);
        Assert.AreEqual("false", baseConfig.Attribute("cleartextTrafficPermitted")?.Value);

        var baseCertSources = baseConfig
            .Element("trust-anchors")?
            .Elements("certificates")
            .Select(e => e.Attribute("src")?.Value)
            .ToList() ?? [];
        CollectionAssert.AreEqual(new[] { "system" }, baseCertSources);

        var debugCertSources = doc.Root?
            .Element("debug-overrides")?
            .Element("trust-anchors")?
            .Elements("certificates")
            .Select(e => e.Attribute("src")?.Value)
            .ToList() ?? [];
        CollectionAssert.Contains(debugCertSources, "user");

        var rawDir = Path.Combine(androidDir, "Resources", "raw");
        Assert.IsFalse(File.Exists(Path.Combine(rawDir, "kanban_server.crt")));
        Assert.IsFalse(File.Exists(Path.Combine(rawDir, "kanban_server_leaf.crt")));

        var appSessionSource = File.ReadAllText(Path.Combine(androidDir, "AppSession.cs"));
        Assert.DoesNotContain("RemoteCertificateValidationCallback", appSessionSource);
        Assert.DoesNotContain("ValidateServerCertificate", appSessionSource);
        Assert.DoesNotContain("kanban_server_leaf", appSessionSource);
    }

    [TestMethod]
    public async Task P0_047_AgentAdviceResolveDisplayName_BlocksCrossTenantPrivateEntityIdor()
    {
        Assert.IsNotNull(Server);
        string aliceId;
        string bobId;
        string charlieId;
        int boardId;
        int colId;
        int targetColId;
        int categoryId;
        int cardId;
        int labelId;

        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

            var alice = new User { UserName = $"alice-{Guid.NewGuid():N}", Email = $"alice-{Guid.NewGuid():N}@example.com", DisplayName = "Alice Owner" };
            var bob = new User { UserName = $"bob-{Guid.NewGuid():N}", Email = $"bob-{Guid.NewGuid():N}@example.com", DisplayName = "Bob Outsider" };
            var charlie = new User { UserName = $"charlie-{Guid.NewGuid():N}", Email = $"charlie-{Guid.NewGuid():N}@example.com", DisplayName = "Charlie Bystander" };
            Assert.IsTrue((await userManager.CreateAsync(alice, "Pass123!@#")).Succeeded);
            Assert.IsTrue((await userManager.CreateAsync(bob, "Pass123!@#")).Succeeded);
            Assert.IsTrue((await userManager.CreateAsync(charlie, "Pass123!@#")).Succeeded);

            aliceId = alice.Id;
            bobId = bob.Id;
            charlieId = charlie.Id;

            var board = new KanbanBoard { Name = "Top Secret M&A Board", UserId = alice.Id, IsPublic = false };
            db.KanbanBoards.Add(board);
            await db.SaveChangesAsync();

            var col = new KanbanColumn { Name = "Secret Backlog", BoardId = board.Id, Order = 0 };
            var targetCol = new KanbanColumn { Name = "Secret Signed", BoardId = board.Id, Order = 1 };
            var category = new KanbanCategory { Name = "Secret Finance", BoardId = board.Id };
            var label = new KanbanLabel { Name = "ConfidentialTag", Color = "#FF0000" };
            db.KanbanColumns.AddRange(col, targetCol);
            db.KanbanCategories.Add(category);
            db.KanbanLabels.Add(label);
            await db.SaveChangesAsync();

            var card = new KanbanCard
            {
                Title = "Acquire Competitor X",
                ColumnId = col.Id,
                CategoryId = category.Id,
                Order = 0
            };
            db.KanbanCards.Add(card);
            await db.SaveChangesAsync();

            boardId = board.Id;
            colId = col.Id;
            targetColId = targetCol.Id;
            categoryId = category.Id;
            cardId = card.Id;
            labelId = label.Id;
        }

        // Bob (zero board access) must not resolve ANY private entity names or unrelated user identities
        using var batchJson = JsonDocument.Parse($"[{cardId}]");
        var bobBatch = await ProductionAgentExecutor.ResolveDisplayName(
            Server.Services,
            bobId,
            "BatchMoveCards",
            new Dictionary<string, object?>
            {
                ["cardIds"] = batchJson.RootElement,
                ["targetColumnId"] = targetColId
            });
        Assert.IsNull(bobBatch);

        var bobUpdateCard = await ProductionAgentExecutor.ResolveDisplayName(
            Server.Services,
            bobId,
            "UpdateCardDetails",
            new Dictionary<string, object?> { ["cardId"] = cardId });
        Assert.IsNull(bobUpdateCard);

        var bobBoard = await ProductionAgentExecutor.ResolveDisplayName(
            Server.Services,
            bobId,
            "RenameBoard",
            new Dictionary<string, object?> { ["boardId"] = boardId });
        Assert.IsNull(bobBoard);

        var bobCol = await ProductionAgentExecutor.ResolveDisplayName(
            Server.Services,
            bobId,
            "RenameColumn",
            new Dictionary<string, object?> { ["columnId"] = colId });
        Assert.IsNull(bobCol);

        var bobCategory = await ProductionAgentExecutor.ResolveDisplayName(
            Server.Services,
            bobId,
            "RenameCategory",
            new Dictionary<string, object?> { ["categoryId"] = categoryId });
        Assert.IsNull(bobCategory);

        var bobLabel = await ProductionAgentExecutor.ResolveDisplayName(
            Server.Services,
            bobId,
            "AddLabel",
            new Dictionary<string, object?> { ["cardId"] = cardId, ["labelId"] = labelId });
        Assert.IsNull(bobLabel);

        var bobAssign = await ProductionAgentExecutor.ResolveDisplayName(
            Server.Services,
            bobId,
            "AssignCard",
            new Dictionary<string, object?> { ["cardId"] = cardId, ["assignedUserId"] = charlieId });
        Assert.IsNull(bobAssign);

        // Alice (board owner) still receives rich resolved names
        var aliceResolved = await ProductionAgentExecutor.ResolveDisplayName(
            Server.Services,
            aliceId,
            "MoveCard",
            new Dictionary<string, object?>
            {
                ["cardId"] = cardId,
                ["targetColumnId"] = targetColId,
                ["boardId"] = boardId,
                ["categoryId"] = categoryId,
                ["labelId"] = labelId,
                ["assignedUserId"] = aliceId
            });
        Assert.IsNotNull(aliceResolved);
        Assert.Contains("Acquire Competitor X", aliceResolved);
        Assert.Contains("Secret Signed", aliceResolved);
        Assert.Contains("Top Secret M&A Board", aliceResolved);
        Assert.Contains("Secret Finance", aliceResolved);
        Assert.Contains("ConfidentialTag", aliceResolved);
        Assert.Contains("Alice Owner", aliceResolved);
    }

    [TestMethod]
    public async Task P0_048_ManageSharesWebAndApi_DoNotDumpGlobalUserEmailsToOrdinaryBoardOwners()
    {
        Assert.IsNotNull(Server);
        var ownerEmail = $"owner-p048-{Guid.NewGuid():N}@example.com";
        var victimEmail = $"victim-private-{Guid.NewGuid():N}@example.com";
        const string password = "OwnerPassword123!";
        string victimId;
        int boardId;

        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

            var owner = new User { UserName = ownerEmail, Email = ownerEmail, DisplayName = "Regular Owner" };
            var victim = new User { UserName = victimEmail, Email = victimEmail, DisplayName = "Victim Confidential Person" };
            Assert.IsTrue((await userManager.CreateAsync(owner, password)).Succeeded);
            Assert.IsTrue((await userManager.CreateAsync(victim, password)).Succeeded);
            victimId = victim.Id;

            var board = new KanbanBoard { Name = "Owner Private Board", UserId = owner.Id, IsPublic = false };
            db.KanbanBoards.Add(board);
            await db.SaveChangesAsync();
            boardId = board.Id;
        }

        // Login as ordinary board owner (no CanReadUsers / no CanManageAnyBoardShare)
        var loginResp = await PostForm("/Account/Login", new Dictionary<string, string>
        {
            { "EmailOrUserName", ownerEmail },
            { "Password", password }
        });
        Assert.AreEqual(HttpStatusCode.Found, loginResp.StatusCode);

        // 1. Web ManageShares must NOT dump other users' emails, display names, or IDs
        var manageSharesResp = await Http.GetAsync($"/Kanban/ManageShares/{boardId}");
        manageSharesResp.EnsureSuccessStatusCode();
        var html = await manageSharesResp.Content.ReadAsStringAsync();
        Assert.DoesNotContain(victimEmail, html);
        Assert.DoesNotContain("Victim Confidential Person", html);
        Assert.DoesNotContain(victimId, html);
        Assert.Contains("name=\"TargetUserIdentifier\"", html);

        // 2. Ordinary owner can still share by entering exact colleague email/username
        var addShareResp = await PostForm($"/Kanban/AddShare/{boardId}", new Dictionary<string, string>
        {
            { "TargetUserIdentifier", victimEmail },
            { "Permission", ((int)SharePermission.ReadOnly).ToString() }
        });
        Assert.AreEqual(HttpStatusCode.Found, addShareResp.StatusCode);

        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            Assert.IsTrue(await db.BoardShares.AnyAsync(s => s.BoardId == boardId && s.SharedWithUserId == victimId));
        }

        // 3. API GET /api/v1/boards/{boardId}/sharing must NOT dump AvailableUsers or AvailableRoles
        var token = await AuthenticateLocalApiAsync(ownerEmail, password);
        using var apiReq = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/boards/{boardId}/sharing");
        apiReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var apiResp = await Http.SendAsync(apiReq);
        apiResp.EnsureSuccessStatusCode();
        var sharing = JsonConvert.DeserializeObject<BoardSharingResponse>(await apiResp.Content.ReadAsStringAsync());
        Assert.IsNotNull(sharing);
        Assert.IsEmpty(sharing.AvailableUsers);
        Assert.IsEmpty(sharing.AvailableRoles);
    }

    [TestMethod]
    public async Task P0_049_RevokedCollaborator_IsUnassignedAndBlockedAcrossAllEightReadSurfaces()
    {
        Assert.IsNotNull(Server);
        var ownerEmail = $"owner-p049-{Guid.NewGuid():N}@example.com";
        var bobEmail = $"bob-p049-{Guid.NewGuid():N}@example.com";
        const string password = "SecurePassword123!";
        string bobId;
        int boardId;
        int activeCardId;
        int completedCardId;
        Guid shareId;

        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();

            var owner = new User { UserName = ownerEmail, Email = ownerEmail, DisplayName = "Board Owner" };
            var bob = new User { UserName = bobEmail, Email = bobEmail, DisplayName = "Ex Collaborator" };
            Assert.IsTrue((await userManager.CreateAsync(owner, password)).Succeeded);
            Assert.IsTrue((await userManager.CreateAsync(bob, password)).Succeeded);
            bobId = bob.Id;

            var board = new KanbanBoard { Name = "Private Executive Board", UserId = owner.Id, IsPublic = false };
            db.KanbanBoards.Add(board);
            await db.SaveChangesAsync();

            var inProgressCol = new KanbanColumn { Name = "In Progress", BoardId = board.Id, Order = 0, ColumnStatus = ColumnStatus.InProgress };
            var doneCol = new KanbanColumn { Name = "Done", BoardId = board.Id, Order = 1, ColumnStatus = ColumnStatus.Completed };
            var category = new KanbanCategory { Name = "Confidential", BoardId = board.Id };
            db.KanbanColumns.AddRange(inProgressCol, doneCol);
            db.KanbanCategories.Add(category);
            await db.SaveChangesAsync();

            var share = new BoardShare
            {
                Id = Guid.NewGuid(),
                BoardId = board.Id,
                SharedWithUserId = bob.Id,
                Permission = SharePermission.Editable
            };
            db.BoardShares.Add(share);

            var activeCard = new KanbanCard
            {
                Title = "Secret Q4 Layoff List",
                Description = "Confidential HR details",
                ColumnId = inProgressCol.Id,
                CategoryId = category.Id,
                AssignedUserId = bob.Id,
                Order = 0
            };
            var completedCard = new KanbanCard
            {
                Title = "Secret Board Acquisition",
                Description = "Confidential $500M deal terms",
                ColumnId = doneCol.Id,
                CategoryId = category.Id,
                AssignedUserId = bob.Id,
                ActualEndTime = DateTime.UtcNow,
                Order = 0
            };
            db.KanbanCards.AddRange(activeCard, completedCard);
            await db.SaveChangesAsync();

            boardId = board.Id;
            activeCardId = activeCard.Id;
            completedCardId = completedCard.Id;
            shareId = share.Id;
        }

        // Part A: Removing share via web controller clears AssignedUserId
        var ownerLogin = await PostForm("/Account/Login", new Dictionary<string, string>
        {
            { "EmailOrUserName", ownerEmail },
            { "Password", password }
        });
        Assert.AreEqual(HttpStatusCode.Found, ownerLogin.StatusCode);

        var removeShareResp = await PostForm($"/Kanban/RemoveShare?id={shareId}", new Dictionary<string, string>());
        Assert.AreEqual(HttpStatusCode.Found, removeShareResp.StatusCode);

        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var active = await db.KanbanCards.FindAsync(activeCardId);
            var completed = await db.KanbanCards.FindAsync(completedCardId);
            Assert.IsNull(active!.AssignedUserId);
            Assert.IsNull(completed!.AssignedUserId);

            // Also test ShareWriteTools.RemoveBoardShare clears AssignedUserId
            var toolShare = new BoardShare { Id = Guid.NewGuid(), BoardId = boardId, SharedWithUserId = bobId, Permission = SharePermission.Editable };
            db.BoardShares.Add(toolShare);
            active.AssignedUserId = bobId;
            await db.SaveChangesAsync();

            var ownerUser = await db.Users.FirstAsync(u => u.Email == ownerEmail);
            var currentUser = scope.ServiceProvider.GetRequiredService<CurrentUserService>();
            currentUser.UserId = ownerUser.Id;
            var shareTools = scope.ServiceProvider.GetRequiredService<ShareWriteTools>();
            var toolResult = await shareTools.RemoveBoardShare(toolShare.Id);
            Assert.Contains("Share removed", toolResult);

            db.ChangeTracker.Clear();
            Assert.IsNull((await db.KanbanCards.FindAsync(activeCardId))!.AssignedUserId);

            // Part B: Simulate legacy stale DB rows where revoked Bob is still AssignedUserId on private cards
            var staleActive = await db.KanbanCards.FindAsync(activeCardId);
            var staleCompleted = await db.KanbanCards.FindAsync(completedCardId);
            staleActive!.AssignedUserId = bobId;
            staleCompleted!.AssignedUserId = bobId;
            await db.SaveChangesAsync();
        }

        // Sign in as revoked Bob and verify ALL 8 read surfaces block the stale private cards
        await PostForm("/Account/Logoff", new Dictionary<string, string>());
        var bobLogin = await PostForm("/Account/Login", new Dictionary<string, string>
        {
            { "EmailOrUserName", bobEmail },
            { "Password", password }
        });
        Assert.AreEqual(HttpStatusCode.Found, bobLogin.StatusCode);

        // 1. MyTasksController
        var myTasksHtml = await (await Http.GetAsync("/MyTasks?status=all")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Secret Q4 Layoff List", myTasksHtml);
        Assert.DoesNotContain("Secret Board Acquisition", myTasksHtml);

        // 2. DashboardController
        var dashboardHtml = await (await Http.GetAsync("/Dashboard")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Secret Q4 Layoff List", dashboardHtml);
        Assert.DoesNotContain("Private Executive Board", dashboardHtml);

        // 3 & 4. TaskApiController & DashboardApiController
        var bobToken = await AuthenticateLocalApiAsync(bobEmail, password);
        using (var tasksApiReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/tasks/mine?status=all"))
        {
            tasksApiReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bobToken);
            using var tasksApiResp = await Http.SendAsync(tasksApiReq);
            tasksApiResp.EnsureSuccessStatusCode();
            var tasksBody = await tasksApiResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Secret Q4 Layoff List", tasksBody);
            Assert.DoesNotContain("Secret Board Acquisition", tasksBody);
        }

        using (var dashApiReq = new HttpRequestMessage(HttpMethod.Get, "/api/v1/dashboard"))
        {
            dashApiReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bobToken);
            using var dashApiResp = await Http.SendAsync(dashApiReq);
            dashApiResp.EnsureSuccessStatusCode();
            var dashBody = await dashApiResp.Content.ReadAsStringAsync();
            Assert.DoesNotContain("Secret Q4 Layoff List", dashBody);
            Assert.DoesNotContain("Private Executive Board", dashBody);
        }

        // 5. AgentService (BuildRecentCardsBlock & BuildAssignedCardsBlock)
        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var agentService = (AgentService)scope.ServiceProvider.GetRequiredService<IAgentService>();
            var recentBlock = agentService.BuildRecentCardsBlock(bobId);
            var assignedBlock = agentService.BuildAssignedCardsBlock(bobId);
            Assert.DoesNotContain("Secret Q4 Layoff List", recentBlock);
            Assert.DoesNotContain("Secret Board Acquisition", recentBlock);
            Assert.DoesNotContain("Secret Q4 Layoff List", assignedBlock);
            Assert.DoesNotContain("Secret Board Acquisition", assignedBlock);

            // 6. CardReadTools.GetMyTasks
            var currentUser = scope.ServiceProvider.GetRequiredService<CurrentUserService>();
            currentUser.UserId = bobId;
            var cardTools = scope.ServiceProvider.GetRequiredService<CardReadTools>();
            var myTasksTool = await cardTools.GetMyTasks(status: "all");
            Assert.DoesNotContain("Secret Q4 Layoff List", myTasksTool);
            Assert.DoesNotContain("Secret Board Acquisition", myTasksTool);

            // 7. DailyReportBackgroundJob (Plan + Summary)
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<User>>();
            var planContext = await DailyReportBackgroundJob.BuildCardContextAsync(db, userManager, bobId, DailyReportType.Plan);
            var summaryContext = await DailyReportBackgroundJob.BuildCardContextAsync(db, userManager, bobId, DailyReportType.Summary);
            Assert.DoesNotContain("Secret Q4 Layoff List", planContext);
            Assert.DoesNotContain("Secret Board Acquisition", planContext);
            Assert.DoesNotContain("Secret Q4 Layoff List", summaryContext);
            Assert.DoesNotContain("Secret Board Acquisition", summaryContext);

            // 8. WeeklyReportBackgroundJob
            var weekStart = DateTime.UtcNow.Date.AddDays(-(((int)DateTime.UtcNow.DayOfWeek + 6) % 7));
            var weeklyContext = await WeeklyReportBackgroundJob.BuildWeeklyCardContextAsync(db, bobId, weekStart);
            Assert.DoesNotContain("Secret Board Acquisition", weeklyContext);
            Assert.DoesNotContain("Confidential $500M deal terms", weeklyContext);
        }
    }
}
