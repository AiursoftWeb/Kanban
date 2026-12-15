using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.Kanban.Configuration;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.Kanban.Tests.BrowserTests;

[TestClass]
public class FloatingAssistantBrowserTests : BrowserTestBase
{
    private readonly List<string> _pageErrors = [];
    private string? _originalEndpoint;
    private string? _originalModel;
    private bool _settingsModified;

    private async Task<(int BoardId, int CardId)> SetupSignedInBoardAndCardAsync()
    {
        _pageErrors.Clear();
        Page.PageError += (_, error) => _pageErrors.Add(error);

        int boardId;
        int cardId;
        using (var scope = Server!.Services.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            if (!_settingsModified)
            {
                _originalEndpoint = await settings.GetSettingValueAsync(SettingsMap.AnthropicChatEndpoint);
                _originalModel = await settings.GetSettingValueAsync(SettingsMap.AnthropicModel);
                _settingsModified = true;
            }
            await settings.UpdateSettingAsync(SettingsMap.AnthropicChatEndpoint, "https://llm.example.test/v1/messages");
            await settings.UpdateSettingAsync(SettingsMap.AnthropicModel, "test-model");

            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == "admin@default.com");

            var board = new KanbanBoard
            {
                Name = "Playwright Board",
                UserId = user.Id
            };
            db.KanbanBoards.Add(board);
            await db.SaveChangesAsync();
            boardId = board.Id;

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
                Title = "Playwright Card",
                Description = "Initial **markdown** description.",
                ColumnId = column.Id,
                CreatorUserId = user.Id,
                Order = 0
            };
            db.KanbanCards.Add(card);
            await db.SaveChangesAsync();
            cardId = card.Id;
        }

        // Sign in through browser
        var loginResp = await Page.GotoAsync("/Manage/Index");
        Assert.IsNotNull(loginResp);
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));
        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage(?:/Index)?(?:\\?.*)?$", RegexOptions.IgnoreCase));
        return (boardId, cardId);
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

    private void AssertNoPageErrors()
    {
        Assert.IsEmpty(_pageErrors, $"Unexpected browser page errors:\n{string.Join('\n', _pageErrors)}");
    }

    [TestMethod]
    public async Task BoardPage_FloatingWidget_OpensSanitizesMarkdownAndRespectsModalLayering()
    {
        var (boardId, _) = await SetupSignedInBoardAndCardAsync();
        var conversationId = Guid.NewGuid().ToString();
        int? capturedBoardId = null;

        await Page.RouteAsync("**/Agent/Sessions**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = "[]"
        }));

        await Page.RouteAsync("**/Agent/SendMessage**", async route =>
        {
            var body = route.Request.PostData ?? "{}";
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("BoardId", out var bid))
            {
                capturedBoardId = bid.GetInt32();
            }
            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(new { ConversationId = conversationId })
            });
        });

        await Page.RouteAsync("**/Agent/Status**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(new
            {
                ConversationId = conversationId,
                State = "Completed",
                Messages = new object[]
                {
                    new { Role = "user", Content = "Check links" },
                    new
                    {
                        Role = "assistant",
                        Content = "Here is **bold** text, ![tracker](https://evil.example/pixel.png), [External](https://example.com/guide), and [Bad](javascript:alert(1))."
                    }
                },
                PendingAdvice = Array.Empty<object>(),
                ErrorMessage = (string?)null
            })
        }));

        var cssResp = Page.WaitForResponseAsync(r => new Uri(r.Url).AbsolutePath == "/styles/agent-widget.css");
        var jsResp = Page.WaitForResponseAsync(r => new Uri(r.Url).AbsolutePath == "/scripts/agent-widget.js");
        var pageResp = await Page.GotoAsync($"/Kanban/Index?boardId={boardId}");
        Assert.IsNotNull(pageResp);
        Assert.IsTrue(pageResp.Ok);
        foreach (var asset in await Task.WhenAll(cssResp, jsResp))
        {
            Assert.IsTrue(asset.Ok, $"{asset.Url} returned HTTP {asset.Status}");
        }

        // FAB must be visible and inside the viewport despite overflow:hidden on board page
        var fab = Page.Locator("#kanban-assistant-toggle");
        await Expect(fab).ToBeVisibleAsync();
        var fabBox = await fab.BoundingBoxAsync();
        Assert.IsNotNull(fabBox);
        Assert.IsGreaterThan(0, fabBox.Width);
        Assert.IsGreaterThan(0, fabBox.Height);

        // Open panel, test expand toggle and Escape close
        await fab.ClickAsync();
        var panel = Page.Locator("#kanban-assistant-panel");
        await Expect(panel).ToBeVisibleAsync();
        var normalBox = await panel.BoundingBoxAsync();
        Assert.IsNotNull(normalBox);

        await Page.Locator("#kanban-assistant-expand").ClickAsync();
        await Expect(Page.Locator("#kanban-assistant-widget")).ToHaveClassAsync(new Regex("is-expanded"));
        await Page.WaitForTimeoutAsync(260);
        var expandedBox = await panel.BoundingBoxAsync();
        Assert.IsNotNull(expandedBox);
        Assert.IsGreaterThan(normalBox.Width, expandedBox.Width, "Expanded panel should be wider than default panel.");
        Assert.IsGreaterThanOrEqualTo(60, expandedBox.Y, "Floating panel must stay clear of the top navbar.");

        // Collapse expanded width back to normal
        await Page.Locator("#kanban-assistant-expand").ClickAsync();
        await Expect(Page.Locator("#kanban-assistant-widget")).Not.ToHaveClassAsync(new Regex("is-expanded"));

        await Page.Keyboard.PressAsync("Escape");
        await Expect(Page.Locator("#kanban-assistant-widget")).Not.ToHaveClassAsync(new Regex("is-open"));

        // Reopen and send a message to verify Markdown rendering & HTML sanitization
        await fab.ClickAsync();
        await Expect(panel).ToBeVisibleAsync();
        await Page.Locator("#kanban-assistant-input").FillAsync("Check links");
        await Page.Locator("#kanban-assistant-send").ClickAsync();

        var assistantMarkdown = Page.Locator("#kanban-assistant-chat .kanban-assistant-markdown");
        await Expect(assistantMarkdown).ToBeVisibleAsync();
        Assert.AreEqual(boardId, capturedBoardId, "Floating widget must send current BoardId.");

        // Bold markdown rendered, external image stripped, external link hardened, javascript: link neutralized
        await Expect(assistantMarkdown.Locator("strong")).ToHaveTextAsync("bold");
        Assert.AreEqual(0, await assistantMarkdown.Locator("img").CountAsync(),
            "External images in AI output must be stripped.");
        var externalLink = assistantMarkdown.Locator("a", new() { HasTextString = "External" });
        await Expect(externalLink).ToHaveAttributeAsync("target", "_blank");
        await Expect(externalLink).ToHaveAttributeAsync("rel", "noopener noreferrer nofollow");
        var badLinksWithHref = await assistantMarkdown.Locator("a[href^='javascript:']").CountAsync();
        Assert.AreEqual(0, badLinksWithHref, "javascript: links must be stripped.");

        // Opening a Bootstrap Modal while widget is open must place the modal above the widget
        await Page.Locator("#btnAddColumn").ClickAsync();
        var modal = Page.Locator("#addColumnModal");
        await Expect(modal).ToBeVisibleAsync();
        var zIndices = await Page.EvaluateAsync<int[]>("""
            () => {
                const modalZ = parseInt(getComputedStyle(document.getElementById('addColumnModal')).zIndex, 10) || 0;
                const panelZ = parseInt(getComputedStyle(document.getElementById('kanban-assistant-panel')).zIndex, 10) || 0;
                return [modalZ, panelZ];
            }
            """);
        Assert.IsGreaterThan(zIndices[1], zIndices[0], $"Bootstrap modal z-index ({zIndices[0]}) must exceed widget panel z-index ({zIndices[1]}).");
        await Page.Locator("#columnNameInput").FillAsync("Review");
        await Expect(Page.Locator("#columnNameInput")).ToHaveValueAsync("Review");

        AssertNoPageErrors();
    }

    [TestMethod]
    public async Task BoardPage_ApproveAll_LocksButtonsAndAutoReloadsPreservingWidget()
    {
        var (boardId, _) = await SetupSignedInBoardAndCardAsync();
        var conversationId = Guid.NewGuid().ToString();
        var advice1 = Guid.NewGuid().ToString();
        var advice2 = Guid.NewGuid().ToString();
        var approved = false;
        var postApprovePolls = 0;
        var approveAllGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var approveAllEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await Page.RouteAsync("**/Agent/Sessions**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = "[]"
        }));

        await Page.RouteAsync("**/Agent/SendMessage**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(new { ConversationId = conversationId })
        }));

        await Page.RouteAsync("**/Agent/ApproveAll**", async route =>
        {
            approveAllEntered.TrySetResult();
            await approveAllGate.Task;
            approved = true;
            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = "{\"success\":true}"
            });
        });

        await Page.RouteAsync("**/Agent/Status**", route =>
        {
            object payload;
            if (!approved)
            {
                payload = new
                {
                    ConversationId = conversationId,
                    State = "AwaitingApproval",
                    Messages = new object[]
                    {
                        new { Role = "user", Content = "Create two cards" }
                    },
                    PendingAdvice = new object[]
                    {
                        new
                        {
                            AdviceId = advice1,
                            ToolDisplayName = "CreateCard",
                            ParameterDisplay = "Create Card: Title: Task A",
                            Status = "Pending",
                            Parameters = new[] { new { Key = "title", DisplayKey = "Title", Value = "Task A" } },
                            ResolvedName = "Board \"Playwright Board\""
                        },
                        new
                        {
                            AdviceId = advice2,
                            ToolDisplayName = "CreateCard",
                            ParameterDisplay = "Create Card: Title: Task B",
                            Status = "Pending",
                            Parameters = new[] { new { Key = "title", DisplayKey = "Title", Value = "Task B" } },
                            ResolvedName = "Board \"Playwright Board\""
                        }
                    },
                    ErrorMessage = (string?)null
                };
            }
            else
            {
                // Exercise the real post-approval transition: transient empty AwaitingApproval -> Thinking -> Completed
                postApprovePolls++;
                var state = postApprovePolls switch
                {
                    1 => "AwaitingApproval",
                    2 => "Thinking",
                    _ => "Completed"
                };
                payload = new
                {
                    ConversationId = conversationId,
                    State = state,
                    Messages = state == "Completed"
                        ? new object[]
                        {
                            new { Role = "user", Content = "Create two cards" },
                            new { Role = "assistant", Content = "Both cards created." }
                        }
                        : new object[]
                        {
                            new { Role = "user", Content = "Create two cards" }
                        },
                    PendingAdvice = Array.Empty<object>(),
                    ErrorMessage = (string?)null
                };
            }

            return route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(payload)
            });
        });

        await Page.GotoAsync($"/Kanban/Index?boardId={boardId}");
        await Page.EvaluateAsync("() => { window.__beforeReloadMarker = 'alive'; }");

        await Page.Locator("#kanban-assistant-toggle").ClickAsync();
        await Page.Locator("#kanban-assistant-input").FillAsync("Create two cards");
        await Page.Locator("#kanban-assistant-send").ClickAsync();

        // Both advice cards and bulk Approve All bar should be rendered
        await Expect(Page.Locator(".kanban-advice-card")).ToHaveCountAsync(2);
        var approveAllBtn = Page.Locator(".kanban-advice-bulk-bar .kanban-advice-btn-approve");
        await Expect(approveAllBtn).ToBeVisibleAsync();

        // Click Approve All and verify serial lock disables all advice buttons while request is in flight
        var reloadedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnPageLoad(object? _, IPage __) => reloadedTcs.TrySetResult();
        Page.Load += OnPageLoad;
        try
        {
            await approveAllBtn.ClickAsync();
            await approveAllEntered.Task;
            var allDisabledWhileInFlight = await Page.EvaluateAsync<bool>(
                "() => Array.from(document.querySelectorAll('.kanban-advice-btn')).every(b => b.disabled)");
            Assert.IsTrue(allDisabledWhileInFlight, "All advice buttons must be disabled while ApproveAll is in flight.");

            // Release ApproveAll -> status becomes Completed -> board page auto-reloads
            approveAllGate.TrySetResult();
            await reloadedTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            Page.Load -= OnPageLoad;
        }

        // After auto-reload, pre-reload JS marker is gone, widget stayed open, and refresh banner is visible
        var markerAfterReload = await Page.EvaluateAsync<string?>("() => window.__beforeReloadMarker || null");
        Assert.IsNull(markerAfterReload, "Board page must have auto-reloaded after approved write completed.");
        await Expect(Page.Locator("#kanban-assistant-widget")).ToHaveClassAsync(new Regex("is-open"));
        await Expect(Page.Locator("#kanban-assistant-status")).ToBeVisibleAsync();
        await Expect(Page.Locator("#kanban-assistant-status")).ToHaveClassAsync(new Regex("is-success"));
        await Expect(Page.Locator("#kanban-assistant-chat")).ToContainTextAsync("Both cards created.");

        AssertNoPageErrors();
    }

    [TestMethod]
    public async Task CardDetailPage_MonacoCoexistsWithMarkdownUiAndUnsavedEditPreventsAutoReload()
    {
        var (boardId, cardId) = await SetupSignedInBoardAndCardAsync();
        var conversationId = Guid.NewGuid().ToString();
        var adviceId = Guid.NewGuid().ToString();
        var approved = false;

        await Page.RouteAsync("**/Agent/Sessions**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = "[]"
        }));

        await Page.RouteAsync("**/Agent/SendMessage**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(new { ConversationId = conversationId })
        }));

        await Page.RouteAsync("**/Agent/ApproveAdvice**", route =>
        {
            approved = true;
            return route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = "{\"success\":true}"
            });
        });

        await Page.RouteAsync("**/Agent/Status**", route =>
        {
            object payload = approved
                ? new
                {
                    ConversationId = conversationId,
                    State = "Completed",
                    Messages = new object[]
                    {
                        new { Role = "user", Content = "Set priority high" },
                        new { Role = "assistant", Content = "Updated **priority** to High." }
                    },
                    PendingAdvice = Array.Empty<object>(),
                    ErrorMessage = (string?)null
                }
                : new
                {
                    ConversationId = conversationId,
                    State = "AwaitingApproval",
                    Messages = new object[]
                    {
                        new { Role = "user", Content = "Set priority high" }
                    },
                    PendingAdvice = new object[]
                    {
                        new
                        {
                            AdviceId = adviceId,
                            ToolDisplayName = "UpdateCardPriority",
                            ParameterDisplay = "Update Card Priority: priority: 1",
                            Status = "Pending",
                            Parameters = new[] { new { Key = "priority", DisplayKey = "priority", Value = "1" } },
                            ResolvedName = "Card \"Playwright Card\""
                        }
                    },
                    ErrorMessage = (string?)null
                };

            return route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(payload)
            });
        });

        var resp = await Page.GotoAsync($"/Cards/{cardId}");
        Assert.IsNotNull(resp);
        Assert.IsTrue(resp.Ok);

        // Verify Markdown UI was NOT hijacked by Monaco's AMD loader
        var hasMarkdownUi = await Page.EvaluateAsync<bool>(
            "() => typeof window.AiursoftMarkdownUi?.renderMarkdown === 'function'");
        Assert.IsTrue(hasMarkdownUi, "window.AiursoftMarkdownUi.renderMarkdown must remain available alongside Monaco.");

        // Verify card context attributes
        var root = Page.Locator("#kanban-assistant-widget");
        await Expect(root).ToHaveAttributeAsync("data-page-kind", "card");
        await Expect(root).ToHaveAttributeAsync("data-board-id", boardId.ToString());
        await Expect(root).ToHaveAttributeAsync("data-card-id", cardId.ToString());

        // Enter unsaved edit state by typing an unsent comment + setting sentinel
        await Page.EvaluateAsync("() => { window.__cardDetailUnsavedSentinel = 'preserved'; }");
        await Page.Locator("#commentInput").FillAsync("Draft comment not yet submitted");

        // Trigger a write action and approve it
        await Page.Locator("#kanban-assistant-toggle").ClickAsync();
        await Page.Locator("#kanban-assistant-input").FillAsync("Set priority high");
        await Page.Locator("#kanban-assistant-send").ClickAsync();
        await Expect(Page.Locator(".kanban-advice-card")).ToHaveCountAsync(1);
        await Page.Locator(".kanban-advice-card .kanban-advice-btn-approve").ClickAsync();

        // Wait for assistant response and verify NO reload occurred; refresh button banner shown instead
        await Expect(Page.Locator("#kanban-assistant-chat .kanban-assistant-markdown strong")).ToHaveTextAsync("priority");
        var refreshBtn = Page.Locator("#kanban-assistant-status .kanban-assistant-refresh-btn");
        await Expect(refreshBtn).ToBeVisibleAsync();

        var sentinel = await Page.EvaluateAsync<string?>("() => window.__cardDetailUnsavedSentinel || null");
        Assert.AreEqual("preserved", sentinel, "Card detail page with unsaved edits must not auto-reload.");
        await Expect(Page.Locator("#commentInput")).ToHaveValueAsync("Draft comment not yet submitted");

        AssertNoPageErrors();
    }

    [TestMethod]
    public async Task BoardPage_ExcelAttachmentAndHistoryPopover_WorkEndToEnd()
    {
        var (boardId, _) = await SetupSignedInBoardAndCardAsync();
        var existingSessionId = Guid.NewGuid().ToString();
        var newConversationId = Guid.NewGuid().ToString();
        var convertExcelCalled = 0;
        string? sentExcelMarkdown = null;

        await Page.RouteAsync("**/Agent/Sessions**", route => route.FulfillAsync(new RouteFulfillOptions
        {
            Status = 200,
            ContentType = "application/json",
            Body = JsonSerializer.Serialize(new[]
            {
                new
                {
                    Id = existingSessionId,
                    Title = "Previous Sprint Review",
                    State = "Completed",
                    LastActivity = DateTime.UtcNow.AddMinutes(-5),
                    BoardId = boardId
                }
            })
        }));

        await Page.RouteAsync("**/Agent/ConvertExcel**", async route =>
        {
            convertExcelCalled++;
            Assert.IsTrue(route.Request.Headers.ContainsKey("requestverificationtoken"),
                "ConvertExcel must send anti-forgery header.");
            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(new
                {
                    markdown = "| Task |\n|---|\n| Row 1 |",
                    fileName = "tasks.xlsx"
                })
            });
        });

        await Page.RouteAsync("**/Agent/SendMessage**", async route =>
        {
            var body = route.Request.PostData ?? "{}";
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("ExcelMarkdown", out var md))
            {
                sentExcelMarkdown = md.GetString();
            }
            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(new { ConversationId = newConversationId })
            });
        });

        await Page.RouteAsync("**/Agent/Status**", route =>
        {
            var isExisting = route.Request.Url.Contains(existingSessionId, StringComparison.OrdinalIgnoreCase);
            return route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json",
                Body = JsonSerializer.Serialize(new
                {
                    ConversationId = isExisting ? existingSessionId : newConversationId,
                    State = "Completed",
                    Messages = new object[]
                    {
                        new { Role = "user", Content = isExisting ? "Review sprint" : "Import tasks" },
                        new { Role = "assistant", Content = isExisting ? "Loaded previous sprint review." : "Excel received." }
                    },
                    PendingAdvice = Array.Empty<object>(),
                    ErrorMessage = (string?)null
                })
            });
        });

        await Page.GotoAsync($"/Kanban/Index?boardId={boardId}");
        await Page.Locator("#kanban-assistant-toggle").ClickAsync();

        // Full-page link points to /Agent?boardId=...
        await Expect(Page.Locator("#kanban-assistant-fullscreen")).ToHaveAttributeAsync("href", $"/Agent?boardId={boardId}");

        // Reject .xls client-side without calling server
        await Page.Locator("#kanban-assistant-excel-input").SetInputFilesAsync(new FilePayload
        {
            Name = "legacy.xls",
            MimeType = "application/vnd.ms-excel",
            Buffer = [1, 2, 3]
        });
        await Expect(Page.Locator("#kanban-assistant-status")).ToBeVisibleAsync();
        Assert.AreEqual(0, convertExcelCalled, "Non-.xlsx file must be rejected before calling ConvertExcel.");

        // Upload valid .xlsx -> chip displays -> remove clears it -> re-upload and send
        await Page.Locator("#kanban-assistant-excel-input").SetInputFilesAsync(new FilePayload
        {
            Name = "tasks.xlsx",
            MimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            Buffer = [80, 75, 3, 4]
        });
        await Expect(Page.Locator("#kanban-assistant-file-chip")).ToBeVisibleAsync();
        await Expect(Page.Locator("#kanban-assistant-file-name")).ToHaveTextAsync("tasks.xlsx");
        Assert.AreEqual(1, convertExcelCalled);

        await Page.Locator("#kanban-assistant-file-remove").ClickAsync();
        await Expect(Page.Locator("#kanban-assistant-file-chip")).ToBeHiddenAsync();

        await Page.Locator("#kanban-assistant-excel-input").SetInputFilesAsync(new FilePayload
        {
            Name = "tasks.xlsx",
            MimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            Buffer = [80, 75, 3, 4]
        });
        await Expect(Page.Locator("#kanban-assistant-file-chip")).ToBeVisibleAsync();

        await Page.Locator("#kanban-assistant-input").FillAsync("Import tasks");
        await Page.Locator("#kanban-assistant-send").ClickAsync();
        await Expect(Page.Locator("#kanban-assistant-chat")).ToContainTextAsync("Excel received.");
        await Expect(Page.Locator("#kanban-assistant-file-chip")).ToBeHiddenAsync();
        Assert.AreEqual("| Task |\n|---|\n| Row 1 |", sentExcelMarkdown);

        // Open history popover and switch to previous session
        await Page.Locator("#kanban-assistant-history-btn").ClickAsync();
        await Expect(Page.Locator("#kanban-assistant-history-popover")).ToBeVisibleAsync();
        var historyItem = Page.Locator(".kanban-assistant-history-select", new() { HasTextString = "Previous Sprint Review" });
        await Expect(historyItem).ToBeVisibleAsync();
        await historyItem.ClickAsync();
        await Expect(Page.Locator("#kanban-assistant-history-popover")).ToBeHiddenAsync();
        await Expect(Page.Locator("#kanban-assistant-chat")).ToContainTextAsync("Loaded previous sprint review.");

        AssertNoPageErrors();
    }
}
