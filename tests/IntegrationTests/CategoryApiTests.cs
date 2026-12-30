using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.SDK.Models;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.Kanban.Tests.IntegrationTests;

[TestClass]
public sealed class CategoryApiTests : TestBase
{
    private static StringContent Json(object value) =>
        new(JsonConvert.SerializeObject(value), Encoding.UTF8, "application/json");

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return JsonConvert.DeserializeObject<T>(await response.Content.ReadAsStringAsync())!;
    }

    private async Task AuthenticateAsAdminAsync()
    {
        using var login = await Http.PostAsync("/api/v1/auth/local/login", Json(new LocalLoginRequest
        {
            EmailOrUserName = "admin@default.com",
            Password = "Admin@123456!"
        }));
        var auth = await ReadAsync<LocalAuthenticationResponse>(login);
        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
    }

    private async Task<BoardDto> CreateBoardAsync(string name = "Category API board")
    {
        using var response = await Http.PostAsync("/api/v1/boards", Json(new CreateBoardRequest { Name = name }));
        return (await ReadAsync<BoardResponse>(response)).Board;
    }

    [TestMethod]
    public async Task CategoryCrudAndReorderingEndpointsManageBoardCategories()
    {
        await AuthenticateAsAdminAsync();
        var board = await CreateBoardAsync();
        var otherBoard = await CreateBoardAsync("Other board");
        var defaultCategory = board.Categories.Single();
        Assert.IsTrue(defaultCategory.IsDefault);

        // Create two categories and verify Order increments from max + 1.
        var legal = (await ReadAsync<CategoryResponse>(await Http.PostAsync(
            $"/api/v1/boards/{board.Id}/categories",
            Json(new CreateCategoryRequest { Name = "  Legal  " })))).Category;
        Assert.AreEqual("Legal", legal.Name);
        Assert.AreEqual(1, legal.Order);
        Assert.IsFalse(legal.IsDefault);

        var finance = (await ReadAsync<CategoryResponse>(await Http.PostAsync(
            $"/api/v1/boards/{board.Id}/categories",
            Json(new CreateCategoryRequest { Name = "Finance" })))).Category;
        Assert.AreEqual("Finance", finance.Name);
        Assert.AreEqual(2, finance.Order);

        // Same name allowed on a different board, rejected on same board.
        var otherLegal = (await ReadAsync<CategoryResponse>(await Http.PostAsync(
            $"/api/v1/boards/{otherBoard.Id}/categories",
            Json(new CreateCategoryRequest { Name = "Legal" })))).Category;
        Assert.AreEqual("Legal", otherLegal.Name);

        using var duplicateCreate = await Http.PostAsync(
            $"/api/v1/boards/{board.Id}/categories",
            Json(new CreateCategoryRequest { Name = "Legal" }));
        Assert.AreEqual(HttpStatusCode.BadRequest, duplicateCreate.StatusCode);

        using var whitespaceCreate = await Http.PostAsync(
            $"/api/v1/boards/{board.Id}/categories",
            Json(new CreateCategoryRequest { Name = "   " }));
        Assert.AreEqual(HttpStatusCode.BadRequest, whitespaceCreate.StatusCode);

        // Rename category and reject duplicate name on rename.
        var renamed = (await ReadAsync<CategoryResponse>(await Http.PutAsync(
            $"/api/v1/categories/{legal.Id}",
            Json(new UpdateCategoryRequest { Name = "Corporate Legal" })))).Category;
        Assert.AreEqual("Corporate Legal", renamed.Name);

        using var duplicateRename = await Http.PutAsync(
            $"/api/v1/categories/{finance.Id}",
            Json(new UpdateCategoryRequest { Name = "Corporate Legal" }));
        Assert.AreEqual(HttpStatusCode.BadRequest, duplicateRename.StatusCode);

        // Reorder categories: move Finance to index 0.
        var moved = (await ReadAsync<CategoryResponse>(await Http.PutAsync(
            $"/api/v1/categories/{finance.Id}/position",
            Json(new MoveCategoryRequest { Order = 0 })))).Category;
        Assert.AreEqual(0, moved.Order);

        var reloaded = (await ReadAsync<BoardResponse>(await Http.GetAsync($"/api/v1/boards/{board.Id}"))).Board;
        CollectionAssert.AreEqual(
            new[] { finance.Id, defaultCategory.Id, legal.Id },
            reloaded.Categories.Select(c => c.Id).ToArray());
        CollectionAssert.AreEqual(
            new[] { 0, 1, 2 },
            reloaded.Categories.Select(c => c.Order).ToArray());

        // Reject deleting default category.
        using var deleteDefault = await Http.DeleteAsync($"/api/v1/categories/{defaultCategory.Id}");
        Assert.AreEqual(HttpStatusCode.BadRequest, deleteDefault.StatusCode);

        // Put a card in Corporate Legal and verify non-empty category cannot be deleted.
        var card = (await ReadAsync<CardResponse>(await Http.PostAsync(
            $"/api/v1/columns/{board.Columns[0].Id}/cards",
            Json(new CreateCardRequest { Title = "Review NDA", CategoryId = legal.Id })))).Card;
        using var deletePopulated = await Http.DeleteAsync($"/api/v1/categories/{legal.Id}");
        Assert.AreEqual(HttpStatusCode.BadRequest, deletePopulated.StatusCode);

        // Delete empty non-default category Finance succeeds.
        var deleted = await ReadAsync<AiurResponse>(await Http.DeleteAsync($"/api/v1/categories/{finance.Id}"));
        Assert.AreEqual(Code.JobDone, deleted.Code);

        var afterDelete = (await ReadAsync<BoardResponse>(await Http.GetAsync($"/api/v1/boards/{board.Id}"))).Board;
        Assert.IsFalse(afterDelete.Categories.Any(c => c.Id == finance.Id));
        Assert.IsTrue(afterDelete.Categories.Any(c => c.Id == defaultCategory.Id));
        var preservedCard = (await ReadAsync<CardDetailsResponse>(await Http.GetAsync($"/api/v1/cards/{card.Id}"))).Card;
        Assert.AreEqual(legal.Id, preservedCard.CategoryId);
    }

    [TestMethod]
    public async Task SetCardCategoryUpdatesCategoryAndOrderWithoutOverwritingCardFields()
    {
        await AuthenticateAsAdminAsync();
        var board = await CreateBoardAsync("Card category board");
        var otherBoard = await CreateBoardAsync("Foreign board");
        var targetCategory = (await ReadAsync<CategoryResponse>(await Http.PostAsync(
            $"/api/v1/boards/{board.Id}/categories",
            Json(new CreateCategoryRequest { Name = "Engineering" })))).Category;

        var firstCard = (await ReadAsync<CardResponse>(await Http.PostAsync(
            $"/api/v1/columns/{board.Columns[0].Id}/cards",
            Json(new CreateCardRequest { Title = "Existing card", CategoryId = targetCategory.Id })))).Card;
        var card = (await ReadAsync<CardResponse>(await Http.PostAsync(
            $"/api/v1/columns/{board.Columns[1].Id}/cards",
            Json(new CreateCardRequest { Title = "Preserve all fields", Description = "Detailed body" })))).Card;

        var plannedStart = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
        var dueDate = new DateTime(2026, 11, 5, 18, 0, 0, DateTimeKind.Utc);
        var recordedStart = new DateTime(2026, 11, 1, 10, 0, 0, DateTimeKind.Utc);
        await using (var scope = Server!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var entity = (await db.KanbanCards.FindAsync(card.Id))!;
            entity.Priority = Priority.Urgent;
            entity.PlannedStartTime = plannedStart;
            entity.DueDate = dueDate;
            entity.ActualStartTime = recordedStart;
            entity.RecurrenceInterval = 3;
            entity.RecurrenceUnit = RecurrenceUnit.Day;
            await db.SaveChangesAsync();
        }

        // Cross-board category must be rejected without modifying the card.
        using var crossBoard = await Http.PutAsync(
            $"/api/v1/cards/{card.Id}/category",
            Json(new SetCardCategoryRequest { CategoryId = otherBoard.Categories[0].Id }));
        Assert.AreEqual(HttpStatusCode.BadRequest, crossBoard.StatusCode);

        // Move card into Engineering at order 0 (before firstCard).
        var moved = await ReadAsync<CardResponse>(await Http.PutAsync(
            $"/api/v1/cards/{card.Id}/category",
            Json(new SetCardCategoryRequest { CategoryId = targetCategory.Id, Order = 0 })));
        Assert.AreEqual(Code.JobDone, moved.Code);
        Assert.AreEqual(targetCategory.Id, moved.Card.CategoryId);
        Assert.AreEqual(0, moved.Card.CategoryOrder);
        Assert.AreEqual("Preserve all fields", moved.Card.Title);
        Assert.AreEqual("Detailed body", moved.Card.Description);
        Assert.AreEqual("Urgent", moved.Card.Priority);
        Assert.AreEqual(card.ColumnId, moved.Card.ColumnId);
        Assert.AreEqual(card.Order, moved.Card.Order);
        Assert.AreEqual(plannedStart, moved.Card.PlannedStartTime);
        Assert.AreEqual(dueDate, moved.Card.DueDate);
        Assert.AreEqual(recordedStart, moved.Card.ActualStartTime);
        Assert.AreEqual(3, moved.Card.RecurrenceInterval);
        Assert.AreEqual("Day", moved.Card.RecurrenceUnit);

        // Verify sibling card order shifted to 1.
        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var sibling = (await db.KanbanCards.FindAsync(firstCard.Id))!;
            Assert.AreEqual(1, sibling.CategoryOrder);
        }

        // Re-sending same category with no explicit order is a no-op and preserves order 0.
        var noOp = await ReadAsync<CardResponse>(await Http.PutAsync(
            $"/api/v1/cards/{card.Id}/category",
            Json(new SetCardCategoryRequest { CategoryId = targetCategory.Id })));
        Assert.AreEqual(Code.NoActionTaken, noOp.Code);
        Assert.AreEqual(0, noOp.Card.CategoryOrder);
    }

    [TestMethod]
    public async Task CategoryEndpointsEnforceReadOnlyEditableArchivedAndNotFoundRules()
    {
        // Unauthenticated requests are rejected.
        Http.DefaultRequestHeaders.Authorization = null;
        using var unauth = await Http.PostAsync("/api/v1/boards/1/categories", Json(new CreateCategoryRequest { Name = "NoAuth" }));
        Assert.AreEqual(HttpStatusCode.Unauthorized, unauth.StatusCode);

        // Admin creates board, category, and card.
        await AuthenticateAsAdminAsync();
        var board = await CreateBoardAsync("Permission board");
        var category = (await ReadAsync<CategoryResponse>(await Http.PostAsync(
            $"/api/v1/boards/{board.Id}/categories",
            Json(new CreateCategoryRequest { Name = "Ops" })))).Category;
        var card = (await ReadAsync<CardResponse>(await Http.PostAsync(
            $"/api/v1/columns/{board.Columns[0].Id}/cards",
            Json(new CreateCardRequest { Title = "Task" })))).Card;

        // Non-existent resources return 404.
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Http.PostAsync("/api/v1/boards/999999/categories", Json(new CreateCategoryRequest { Name = "Ghost" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Http.PutAsync("/api/v1/categories/999999", Json(new UpdateCategoryRequest { Name = "Ghost" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Http.PutAsync("/api/v1/categories/999999/position", Json(new MoveCategoryRequest { Order = 0 }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Http.DeleteAsync("/api/v1/categories/999999")).StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound,
            (await Http.PutAsync("/api/v1/cards/999999/category", Json(new SetCardCategoryRequest { CategoryId = category.Id }))).StatusCode);

        // Register a second user and grant ReadOnly access.
        var otherEmail = $"cat-ro-{Guid.NewGuid():N}@example.com";
        Http.DefaultRequestHeaders.Authorization = null;
        var reg = await ReadAsync<LocalAuthenticationResponse>(await Http.PostAsync(
            "/api/v1/auth/local/register",
            Json(new LocalRegistrationRequest { Email = otherEmail, Password = "CatPassword123!" })));
        await using (var scope = Server!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == otherEmail);
            db.BoardShares.Add(new BoardShare
            {
                BoardId = board.Id,
                SharedWithUserId = user.Id,
                Permission = SharePermission.ReadOnly
            });
            await db.SaveChangesAsync();
        }

        Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", reg.AccessToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await Http.PostAsync($"/api/v1/boards/{board.Id}/categories", Json(new CreateCategoryRequest { Name = "Denied" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await Http.PutAsync($"/api/v1/categories/{category.Id}", Json(new UpdateCategoryRequest { Name = "Denied" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await Http.PutAsync($"/api/v1/categories/{category.Id}/position", Json(new MoveCategoryRequest { Order = 0 }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await Http.DeleteAsync($"/api/v1/categories/{category.Id}")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await Http.PutAsync($"/api/v1/cards/{card.Id}/category", Json(new SetCardCategoryRequest { CategoryId = category.Id }))).StatusCode);

        // Upgrade share to Editable -> all category mutations succeed.
        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            var share = await db.BoardShares.SingleAsync(s => s.BoardId == board.Id);
            share.Permission = SharePermission.Editable;
            await db.SaveChangesAsync();
        }

        var createdByCollaborator = (await ReadAsync<CategoryResponse>(await Http.PostAsync(
            $"/api/v1/boards/{board.Id}/categories",
            Json(new CreateCategoryRequest { Name = "Collab" })))).Category;
        await ReadAsync<CardResponse>(await Http.PutAsync(
            $"/api/v1/cards/{card.Id}/category",
            Json(new SetCardCategoryRequest { CategoryId = category.Id })));
        await ReadAsync<AiurResponse>(await Http.DeleteAsync($"/api/v1/categories/{createdByCollaborator.Id}"));

        // Archive the board -> edits rejected even for editable collaborator.
        await using (var scope = Server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TemplateDbContext>();
            (await db.KanbanBoards.FindAsync(board.Id))!.IsArchived = true;
            await db.SaveChangesAsync();
        }

        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await Http.PostAsync($"/api/v1/boards/{board.Id}/categories", Json(new CreateCategoryRequest { Name = "Archived" }))).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await Http.PutAsync($"/api/v1/cards/{card.Id}/category", Json(new SetCardCategoryRequest { CategoryId = board.Categories[0].Id }))).StatusCode);
    }
}
