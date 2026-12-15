using Aiursoft.Kanban.Configuration;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Services;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Tests.IntegrationTests;

[TestClass]
public class FloatingAssistantWidgetTests : TestBase
{
    private static readonly HttpClient AnonymousClient = new();

    private string? _originalEndpoint;
    private string? _originalModel;
    private bool _settingsModified;

    private async Task ConfigureAgentAsync(string endpoint, string model)
    {
        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        if (!_settingsModified)
        {
            _originalEndpoint = await settings.GetSettingValueAsync(SettingsMap.AnthropicChatEndpoint);
            _originalModel = await settings.GetSettingValueAsync(SettingsMap.AnthropicModel);
            _settingsModified = true;
        }
        await settings.UpdateSettingAsync(SettingsMap.AnthropicChatEndpoint, endpoint);
        await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, model);
    }

    [TestCleanup]
    public override async Task CleanServer()
    {
        if (_settingsModified && Server != null)
        {
            using var scope = Server.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.AnthropicChatEndpoint, _originalEndpoint ?? string.Empty);
            await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, _originalModel ?? "aiursoft-instruct:latest");
            _settingsModified = false;
        }
        await base.CleanServer();
    }

    private async Task<(int BoardId, int CardId)> CreateBoardAndCardAsync(bool isPublic = false)
    {
        using var scope = Server!.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
        var user = await db.Users.SingleAsync(u => u.Email == "admin@default.com");
        var board = new KanbanBoard
        {
            Name = "Widget Context Board",
            UserId = user.Id,
            IsPublic = isPublic
        };
        db.KanbanBoards.Add(board);
        await db.SaveChangesAsync();

        var column = new KanbanColumn
        {
            Name = "To Do",
            BoardId = board.Id,
            ColumnStatus = ColumnStatus.NotStarted,
            Order = 0
        };
        db.KanbanColumns.Add(column);
        await db.SaveChangesAsync();

        var card = new KanbanCard
        {
            Title = "Widget Context Card",
            ColumnId = column.Id,
            CreatorUserId = user.Id,
            Order = 0
        };
        db.KanbanCards.Add(card);
        await db.SaveChangesAsync();

        return (board.Id, card.Id);
    }

    [TestMethod]
    public async Task FloatingWidget_HiddenWhenAgentNotConfigured()
    {
        await LoginAsAdmin();
        await ConfigureAgentAsync(string.Empty, string.Empty);
        var (boardId, _) = await CreateBoardAndCardAsync();

        var response = await Http.GetAsync($"/Kanban/Index?boardId={boardId}");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("id=\"kanban-assistant-widget\"", html);
    }

    [TestMethod]
    public async Task FloatingWidget_RendersContextAcrossPagesAndLoadsMarkdownUiBeforeMonaco()
    {
        await LoginAsAdmin();
        await ConfigureAgentAsync("https://llm.example.test/v1/messages", "test-model");
        var (boardId, cardId) = await CreateBoardAndCardAsync();

        // 1. Board page
        var boardResponse = await Http.GetAsync($"/Kanban/Index?boardId={boardId}");
        boardResponse.EnsureSuccessStatusCode();
        var boardHtml = await boardResponse.Content.ReadAsStringAsync();
        Assert.Contains("id=\"kanban-assistant-widget\"", boardHtml);
        Assert.Contains($"data-board-id=\"{boardId}\"", boardHtml);
        Assert.Contains("data-board-name=\"Widget Context Board\"", boardHtml);
        Assert.Contains("data-page-kind=\"board\"", boardHtml);
        Assert.Contains("data-can-edit=\"true\"", boardHtml);
        Assert.Contains("agent-widget.css", boardHtml);
        Assert.Contains("agent-widget.js", boardHtml);
        Assert.Contains($"/Agent?boardId={boardId}", boardHtml);
        Assert.Contains("d-print-none", boardHtml);

        // 2. Card detail page: Markdown UI must load strictly before Monaco AMD loader and only once
        var cardResponse = await Http.GetAsync($"/Cards/{cardId}");
        cardResponse.EnsureSuccessStatusCode();
        var cardHtml = await cardResponse.Content.ReadAsStringAsync();
        Assert.Contains("id=\"kanban-assistant-widget\"", cardHtml);
        Assert.Contains($"data-board-id=\"{boardId}\"", cardHtml);
        Assert.Contains($"data-card-id=\"{cardId}\"", cardHtml);
        Assert.Contains("data-page-kind=\"card\"", cardHtml);

        var markdownUiToken = "uistack-markdown-ui/dist/index.global.js";
        var monacoLoaderToken = "monaco-editor/min/vs/loader.js";
        var firstMarkdownUiIndex = cardHtml.IndexOf(markdownUiToken, StringComparison.Ordinal);
        var lastMarkdownUiIndex = cardHtml.LastIndexOf(markdownUiToken, StringComparison.Ordinal);
        var monacoIndex = cardHtml.IndexOf(monacoLoaderToken, StringComparison.Ordinal);
        Assert.IsGreaterThan(0, firstMarkdownUiIndex);
        Assert.AreEqual(firstMarkdownUiIndex, lastMarkdownUiIndex, "Markdown UI script must only be included once.");
        Assert.IsGreaterThan(firstMarkdownUiIndex, monacoIndex, "Markdown UI must load before Monaco loader.");

        // 3. Gantt chart page
        var ganttResponse = await Http.GetAsync($"/Kanban/GanttChart?boardId={boardId}");
        ganttResponse.EnsureSuccessStatusCode();
        var ganttHtml = await ganttResponse.Content.ReadAsStringAsync();
        Assert.Contains("id=\"kanban-assistant-widget\"", ganttHtml);
        Assert.Contains($"data-board-id=\"{boardId}\"", ganttHtml);
        Assert.Contains("data-page-kind=\"gantt\"", ganttHtml);

        // 4. My Tasks (cross-board workspace mode)
        var myTasksResponse = await Http.GetAsync("/MyTasks");
        myTasksResponse.EnsureSuccessStatusCode();
        var myTasksHtml = await myTasksResponse.Content.ReadAsStringAsync();
        Assert.Contains("id=\"kanban-assistant-widget\"", myTasksHtml);
        Assert.Contains("data-board-id=\"0\"", myTasksHtml);
        Assert.Contains("data-page-kind=\"workspace\"", myTasksHtml);
    }

    [TestMethod]
    public async Task FloatingWidget_ExcludedOnStandaloneAgentAndPublicBoardPages()
    {
        await LoginAsAdmin();
        await ConfigureAgentAsync("https://llm.example.test/v1/messages", "test-model");
        var (publicBoardId, _) = await CreateBoardAndCardAsync(isPublic: true);

        // Standalone /Agent page should not duplicate the floating widget
        var agentResponse = await Http.GetAsync("/Agent");
        agentResponse.EnsureSuccessStatusCode();
        var agentHtml = await agentResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("id=\"kanban-assistant-widget\"", agentHtml);
        Assert.Contains("id=\"agent-chat-widget\"", agentHtml);

        // Public board page (logged in) must not render the floating widget
        var authPublicResponse = await Http.GetAsync($"/PublicKanban/View/{publicBoardId}");
        authPublicResponse.EnsureSuccessStatusCode();
        var authPublicHtml = await authPublicResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("id=\"kanban-assistant-widget\"", authPublicHtml);

        // Public board page (anonymous) must not render the floating widget
        var anonPublicResponse = await AnonymousClient.GetAsync(new Uri(Http.BaseAddress!, $"/PublicKanban/View/{publicBoardId}"));
        anonPublicResponse.EnsureSuccessStatusCode();
        var anonPublicHtml = await anonPublicResponse.Content.ReadAsStringAsync();
        Assert.DoesNotContain("id=\"kanban-assistant-widget\"", anonPublicHtml);
    }

    [TestMethod]
    public async Task FloatingWidget_StaticAssetsAreServed()
    {
        var cssResponse = await Http.GetAsync("/styles/agent-widget.css");
        cssResponse.EnsureSuccessStatusCode();
        Assert.AreEqual("text/css", cssResponse.Content.Headers.ContentType?.MediaType);
        Assert.IsGreaterThan(0, (await cssResponse.Content.ReadAsStringAsync()).Length);

        var jsResponse = await Http.GetAsync("/scripts/agent-widget.js");
        jsResponse.EnsureSuccessStatusCode();
        Assert.AreEqual("text/javascript", jsResponse.Content.Headers.ContentType?.MediaType);
        Assert.IsGreaterThan(0, (await jsResponse.Content.ReadAsStringAsync()).Length);
    }
}
