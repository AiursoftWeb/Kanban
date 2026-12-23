using System.Text.RegularExpressions;
using Aiursoft.Kanban.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;
using SkiaSharp;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.Kanban.Tests.BrowserTests;

[TestClass]
public class SmokeTests : BrowserTestBase
{
    [TestMethod]
    public async Task LoginPageRendersWithLocalAssets()
    {
        const string assetRoot = "/node_modules/@aiursoft/uistack/dist/";
        var css = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == assetRoot + "css/app.css");
        var js = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == assetRoot + "js/app.js");
        await NavigateAsync("/Account/Login");
        await Expect(Page.Locator("#EmailOrUserName")).ToBeVisibleAsync();
        await Expect(Page.Locator("#Password")).ToBeVisibleAsync();
        foreach (var response in await Task.WhenAll(css, js))
        {
            Assert.IsTrue(response.Ok, $"{response.Url}: HTTP {response.Status}");
        }
    }

    [TestMethod]
    public async Task LocalLoginGrantsAccessToProtectedPage()
    {
        await SignInThroughBrowserAsync();
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator("h1.h3")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task AvatarCanBeUploadedAndReplacedThroughTheBrowser()
    {
        await SignInThroughBrowserAsync();
        var changeAvatar = Page.Locator("a[href='/Manage/ChangeAvatar']");
        await changeAvatar.ClickAsync();
        await UploadAndSaveAvatarAsync("first-avatar.png", SKColors.Blue);
        await changeAvatar.ClickAsync();
        await ExpectCurrentAvatarAsync("first-avatar.png");

        await UploadAndSaveAvatarAsync("replacement-avatar.png", SKColors.Red);
        await changeAvatar.ClickAsync();
        await ExpectCurrentAvatarAsync("replacement-avatar.png");
    }

    [TestMethod]
    public async Task CategoryViewStatusFilterSupportsMultiSelectAndCardDetailRoundtrip()
    {
        await SignInThroughBrowserAsync();

        int boardId;
        int todoCardId;
        int progressCardId;
        int doneCardId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var admin = await db.Users.SingleAsync(u => u.Email == "admin@default.com");
            var board = new KanbanBoard { Name = "Category Status Filter Browser Board", UserId = admin.Id };
            var defaultCategory = new KanbanCategory { Name = "Default", Order = 0, IsDefault = true, Board = board };
            var todoCol = new KanbanColumn { Name = "To Do", Order = 0, ColumnStatus = ColumnStatus.NotStarted, Board = board };
            var progressCol = new KanbanColumn { Name = "Doing", Order = 1, ColumnStatus = ColumnStatus.InProgress, Board = board };
            var doneCol = new KanbanColumn { Name = "Done", Order = 2, ColumnStatus = ColumnStatus.Completed, Board = board };
            var todoCard = new KanbanCard { Title = "Todo Task", Order = 0, Column = todoCol, Category = defaultCategory, CreatorUserId = admin.Id };
            var progressCard = new KanbanCard { Title = "Progress Task", Order = 0, Column = progressCol, Category = defaultCategory, CreatorUserId = admin.Id };
            var doneCard = new KanbanCard { Title = "Done Task", Order = 0, Column = doneCol, Category = defaultCategory, CreatorUserId = admin.Id };
            db.KanbanBoards.Add(board);
            db.KanbanCategories.Add(defaultCategory);
            db.KanbanColumns.AddRange(todoCol, progressCol, doneCol);
            db.KanbanCards.AddRange(todoCard, progressCard, doneCard);
            await db.SaveChangesAsync();
            boardId = board.Id;
            todoCardId = todoCard.Id;
            progressCardId = progressCard.Id;
            doneCardId = doneCard.Id;
        }

        await NavigateAsync($"/Kanban?boardId={boardId}&groupBy=status");
        await Expect(Page.Locator("#statusFilterGroup")).ToHaveCountAsync(0);

        await Page.Locator("a[data-group-by='category']").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Kanban\\?boardId={boardId}&groupBy=category$"));
        await Expect(Page.Locator("#statusFilterGroup")).ToBeVisibleAsync();

        var notStartedChip = Page.Locator("#statusFilterGroup button[data-filter-value='NotStarted']");
        var inProgressChip = Page.Locator("#statusFilterGroup button[data-filter-value='InProgress']");
        var completedChip = Page.Locator("#statusFilterGroup button[data-filter-value='Completed']");
        var todoCardEl = Page.Locator($".kanban-card[data-card-id='{todoCardId}']");
        var progressCardEl = Page.Locator($".kanban-card[data-card-id='{progressCardId}']");
        var doneCardEl = Page.Locator($".kanban-card[data-card-id='{doneCardId}']");

        await Expect(notStartedChip).ToHaveAttributeAsync("aria-pressed", "false");
        await Expect(inProgressChip).ToHaveAttributeAsync("aria-pressed", "false");
        await Expect(completedChip).ToHaveAttributeAsync("aria-pressed", "false");
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeVisibleAsync();

        await notStartedChip.ClickAsync();
        await Expect(notStartedChip).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeHiddenAsync();
        await Expect(doneCardEl).ToBeHiddenAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("statuses=NotStarted"));

        await inProgressChip.ClickAsync();
        await Expect(inProgressChip).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeHiddenAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("statuses=NotStarted(?:%2C|,)InProgress"));

        await todoCardEl.ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Cards/{todoCardId}\\?.*returnGroupBy=category.*returnStatuses=NotStarted(?:%2C|,)InProgress"));

        await Page.Locator($"a[href*='/Kanban?boardId={boardId}']").First.ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Kanban\\?.*groupBy=category.*statuses=NotStarted(?:%2C|,)InProgress"));
        await Expect(notStartedChip).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(inProgressChip).ToHaveAttributeAsync("aria-pressed", "true");
        await Expect(completedChip).ToHaveAttributeAsync("aria-pressed", "false");
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeHiddenAsync();

        await Page.Locator("#filterClearAll").ClickAsync();
        await Expect(notStartedChip).ToHaveAttributeAsync("aria-pressed", "false");
        await Expect(inProgressChip).ToHaveAttributeAsync("aria-pressed", "false");
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeVisibleAsync();
        Assert.DoesNotContain("statuses=", Page.Url);

        await inProgressChip.ClickAsync();
        await Page.Locator("a[data-group-by='status']").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Kanban\\?boardId={boardId}&groupBy=status$"));
        await Expect(Page.Locator("#statusFilterGroup")).ToHaveCountAsync(0);
    }

    private async Task SignInThroughBrowserAsync()
    {
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));

        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));
    }

    private async Task UploadAndSaveAvatarAsync(string name, SKColor color)
    {
        using var bitmap = new SKBitmap(32, 32);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var avatarPath = $"avatar/{name}";
        var form = Page.Locator("form[action='/Manage/ChangeAvatar']");
        var uploader = form.Locator(".dropify-wrapper");
        await Expect(uploader).ToBeVisibleAsync();

        var upload = await Page.RunAndWaitForResponseAsync(
            () => uploader.Locator("input[type=file]").SetInputFilesAsync(new FilePayload
            {
                Name = name,
                MimeType = "image/png",
                Buffer = png.ToArray()
            }),
            response => response.Request.Method == "POST" && new Uri(response.Url).AbsolutePath == "/upload/avatar");
        Assert.IsTrue(upload.Ok, $"Avatar upload returned HTTP {upload.Status}.");
        await Expect(uploader.Locator(".dropify-render img[src^='data:image/png']")).ToBeVisibleAsync();
        await Expect(form.Locator("input[name=AvatarUrl]")).ToHaveValueAsync(avatarPath);

        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage(?:/Index)?\\?Message=ChangeAvatarSuccess$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator(".alert-success[role=alert]")).ToBeVisibleAsync();
    }

    private async Task ExpectCurrentAvatarAsync(string name)
    {
        var avatar = Page.Locator($"img.rounded-circle[src$='/download/avatar/{name}?w=256&square=true']");
        await Expect(avatar).ToBeVisibleAsync();
        await Expect(avatar).ToHaveJSPropertyAsync("complete", true);
        Assert.IsTrue(await avatar.EvaluateAsync<int>("img => img.naturalWidth") > 0,
            $"The saved avatar {name} did not load as an image.");
    }

    private async Task NavigateAsync(string path)
    {
        var response = await Page.GotoAsync(path);
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{path}: HTTP {response.Status}");
    }
}
