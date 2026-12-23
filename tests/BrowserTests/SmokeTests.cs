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
    public async Task BoardDropdownFiltersSupportSymmetricStatusAndCategoryRoundtrip()
    {
        await SignInThroughBrowserAsync();

        int boardId;
        int frontendCategoryId;
        int backendCategoryId;
        int todoCardId;
        int progressCardId;
        int doneCardId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var admin = await db.Users.SingleAsync(u => u.Email == "admin@default.com");
            var board = new KanbanBoard { Name = "Symmetric Filter Browser Board", UserId = admin.Id };
            var frontendCategory = new KanbanCategory { Name = "Frontend", Order = 0, IsDefault = true, Board = board };
            var backendCategory = new KanbanCategory { Name = "Backend", Order = 1, IsDefault = false, Board = board };
            var todoCol = new KanbanColumn { Name = "To Do", Order = 0, ColumnStatus = ColumnStatus.NotStarted, Board = board };
            var progressCol = new KanbanColumn { Name = "Doing", Order = 1, ColumnStatus = ColumnStatus.InProgress, Board = board };
            var doneCol = new KanbanColumn { Name = "Done", Order = 2, ColumnStatus = ColumnStatus.Completed, Board = board };
            var todoCard = new KanbanCard { Title = "Todo Task", Order = 0, Column = todoCol, Category = frontendCategory, CreatorUserId = admin.Id };
            var progressCard = new KanbanCard { Title = "Progress Task", Order = 0, Column = progressCol, Category = backendCategory, CreatorUserId = admin.Id };
            var doneCard = new KanbanCard { Title = "Done Task", Order = 0, Column = doneCol, Category = frontendCategory, CreatorUserId = admin.Id };
            db.KanbanBoards.Add(board);
            db.KanbanCategories.AddRange(frontendCategory, backendCategory);
            db.KanbanColumns.AddRange(todoCol, progressCol, doneCol);
            db.KanbanCards.AddRange(todoCard, progressCard, doneCard);
            await db.SaveChangesAsync();
            boardId = board.Id;
            frontendCategoryId = frontendCategory.Id;
            backendCategoryId = backendCategory.Id;
            todoCardId = todoCard.Id;
            progressCardId = progressCard.Id;
            doneCardId = doneCard.Id;
        }

        // 1. Status view: Category dropdown is shown, Status dropdown is hidden
        await NavigateAsync($"/Kanban?boardId={boardId}&groupBy=status");
        await Expect(Page.Locator("#statusFilterGroup")).ToHaveCountAsync(0);
        await Expect(Page.Locator("#categoryFilterGroup")).ToBeVisibleAsync();

        var todoCardEl = Page.Locator($".kanban-card[data-card-id='{todoCardId}']");
        var progressCardEl = Page.Locator($".kanban-card[data-card-id='{progressCardId}']");
        var doneCardEl = Page.Locator($".kanban-card[data-card-id='{doneCardId}']");

        await Page.Locator("#categoryFilterToggle").ClickAsync();
        var frontendOption = Page.Locator($"#categoryFilterGroup button[data-filter-value='{frontendCategoryId}']");
        var backendOption = Page.Locator($"#categoryFilterGroup button[data-filter-value='{backendCategoryId}']");
        await Expect(frontendOption).ToBeVisibleAsync();
        await frontendOption.ClickAsync();

        await Expect(Page.Locator("#categoryFilterToggle")).ToContainTextAsync("Frontend");
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeHiddenAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"categories={frontendCategoryId}"));

        // Card detail roundtrip preserves category filter in status view
        await todoCardEl.ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Cards/{todoCardId}\\?.*returnGroupBy=status.*returnCategories={frontendCategoryId}"));
        await Page.Locator($"a[href*='/Kanban?boardId={boardId}']").First.ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Kanban\\?.*groupBy=status.*categories={frontendCategoryId}"));
        await Expect(Page.Locator("#categoryFilterToggle")).ToContainTextAsync("Frontend");
        await Expect(progressCardEl).ToBeHiddenAsync();

        // 2. Switching to Category view strips categories and shows Status dropdown
        await Page.Locator("a[data-group-by='category']").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Kanban\\?boardId={boardId}&groupBy=category$"));
        await Expect(Page.Locator("#categoryFilterGroup")).ToHaveCountAsync(0);
        await Expect(Page.Locator("#statusFilterGroup")).ToBeVisibleAsync();
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeVisibleAsync();

        // Open Status dropdown and multi-select Not Started + In Progress (dropdown stays open)
        await Page.Locator("#statusFilterToggle").ClickAsync();
        var notStartedOption = Page.Locator("#statusFilterGroup button[data-filter-value='NotStarted']");
        var inProgressOption = Page.Locator("#statusFilterGroup button[data-filter-value='InProgress']");
        await Expect(notStartedOption).ToBeVisibleAsync();
        await notStartedOption.ClickAsync();
        await Expect(inProgressOption).ToBeVisibleAsync();
        await inProgressOption.ClickAsync();

        await Expect(Page.Locator("#statusFilterGroup .filter-count-badge")).ToHaveTextAsync("2");
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeHiddenAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("statuses=NotStarted(?:%2C|,)InProgress"));

        // Card detail roundtrip preserves status filter in category view
        await todoCardEl.ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Cards/{todoCardId}\\?.*returnGroupBy=category.*returnStatuses=NotStarted(?:%2C|,)InProgress"));
        await Page.Locator($"a[href*='/Kanban?boardId={boardId}']").First.ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex($"/Kanban\\?.*groupBy=category.*statuses=NotStarted(?:%2C|,)InProgress"));
        await Expect(Page.Locator("#statusFilterGroup .filter-count-badge")).ToHaveTextAsync("2");
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeHiddenAsync();

        // 3. Clear button resets all filters and URL query
        await Page.Locator("#filterClearAll").ClickAsync();
        await Expect(todoCardEl).ToBeVisibleAsync();
        await Expect(progressCardEl).ToBeVisibleAsync();
        await Expect(doneCardEl).ToBeVisibleAsync();
        Assert.DoesNotContain("statuses=", Page.Url);

        // 4. Right-aligned Time display mode dropdown updates label
        await Page.Locator("#dateModeToggle").ClickAsync();
        await Page.Locator("#dateModeDropdown button[data-date-display-mode='planned']").ClickAsync();
        await Expect(Page.Locator("#dateModeCurrentLabel")).ToHaveTextAsync("Planned");
        Assert.IsTrue(await backendOption.CountAsync() == 0);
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
