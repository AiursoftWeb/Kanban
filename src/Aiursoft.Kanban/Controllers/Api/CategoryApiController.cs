using System.Data;
using Aiursoft.AiurProtocol.Models;
using Aiursoft.AiurProtocol.Server;
using Aiursoft.AiurProtocol.Server.Attributes;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Events;
using Aiursoft.Kanban.SDK.Models;
using Aiursoft.Kanban.Services;
using Aiursoft.Kanban.Services.Authentication;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Controllers.Api;

[Route("api/v1")]
[Authorize(AuthenticationSchemes = LocalApiAuthenticationDefaults.ApiSchemes)]
[ApiExceptionHandler(PassthroughRemoteErrors = true, PassthroughAiurServerException = true)]
[ApiModelStateChecker]
public sealed class CategoryApiController(
    TemplateDbContext db,
    UserManager<User> userManager,
    KanbanApiAccessService access,
    IMediator mediator,
    ILogger<CategoryApiController> logger) : ControllerBase
{
    [HttpPost("boards/{boardId:int}/categories")]
    public async Task<IActionResult> CreateCategory(int boardId, [FromBody] CreateCategoryRequest request)
    {
        var board = await db.KanbanBoards.FindAsync(boardId);
        if (board == null)
        {
            return this.Protocol(Code.NotFound, "Board not found.");
        }
        var userId = CurrentUserId();
        if (!await access.CanEditAsync(board, userId))
        {
            return this.Protocol(Code.Unauthorized, "The board is read-only.");
        }

        var name = request.Name.Trim();
        if (name.Length is < 1 or > 100)
        {
            return InvalidInput("Category name must contain 1 to 100 characters.");
        }
        if (await db.KanbanCategories.AnyAsync(c => c.BoardId == boardId && c.Name == name))
        {
            return InvalidInput("A category with this name already exists.");
        }

        var maxOrder = await db.KanbanCategories
            .Where(c => c.BoardId == boardId)
            .MaxAsync(c => (int?)c.Order) ?? 0;
        var category = new KanbanCategory
        {
            BoardId = boardId,
            Name = name,
            Order = maxOrder + 1
        };
        db.KanbanCategories.Add(category);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            if (await db.KanbanCategories.AnyAsync(c => c.BoardId == boardId && c.Name == name))
            {
                return InvalidInput("A category with this name already exists.");
            }
            throw;
        }

        return this.Protocol(new CategoryResponse
        {
            Code = Code.JobDone,
            Message = "Category created.",
            Category = ToDto(category)
        });
    }

    [HttpPut("categories/{categoryId:int}")]
    public async Task<IActionResult> UpdateCategory(int categoryId, [FromBody] UpdateCategoryRequest request)
    {
        var category = await db.KanbanCategories
            .Include(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == categoryId);
        if (category == null)
        {
            return this.Protocol(Code.NotFound, "Category not found.");
        }
        var userId = CurrentUserId();
        if (!await access.CanEditAsync(category.Board, userId))
        {
            return this.Protocol(Code.Unauthorized, "The board is read-only.");
        }

        var name = request.Name.Trim();
        if (name.Length is < 1 or > 100)
        {
            return InvalidInput("Category name must contain 1 to 100 characters.");
        }
        if (await db.KanbanCategories.AnyAsync(c => c.BoardId == category.BoardId && c.Name == name && c.Id != categoryId))
        {
            return InvalidInput("A category with this name already exists.");
        }

        var changed = !string.Equals(category.Name, name, StringComparison.Ordinal);
        if (changed)
        {
            category.Name = name;
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException)
            {
                if (await db.KanbanCategories.AnyAsync(c => c.BoardId == category.BoardId && c.Name == name && c.Id != categoryId))
                {
                    return InvalidInput("A category with this name already exists.");
                }
                throw;
            }
        }

        return this.Protocol(new CategoryResponse
        {
            Code = changed ? Code.JobDone : Code.NoActionTaken,
            Message = "Category updated.",
            Category = ToDto(category)
        });
    }

    [HttpPut("categories/{categoryId:int}/position")]
    public async Task<IActionResult> MoveCategory(int categoryId, [FromBody] MoveCategoryRequest request)
    {
        var category = await db.KanbanCategories
            .Include(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == categoryId);
        if (category == null)
        {
            return this.Protocol(Code.NotFound, "Category not found.");
        }
        var userId = CurrentUserId();
        if (!await access.CanEditAsync(category.Board, userId))
        {
            return this.Protocol(Code.Unauthorized, "The board is read-only.");
        }

        var otherCategories = await db.KanbanCategories
            .Where(item => item.BoardId == category.BoardId && item.Id != category.Id)
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Id)
            .ToListAsync();
        var oldOrder = category.Order;
        var newOrder = Math.Clamp(request.Order, 0, otherCategories.Count);
        otherCategories.Insert(newOrder, category);
        for (var index = 0; index < otherCategories.Count; index++)
        {
            otherCategories[index].Order = index;
        }
        await db.SaveChangesAsync();

        return this.Protocol(new CategoryResponse
        {
            Code = oldOrder != category.Order ? Code.JobDone : Code.NoActionTaken,
            Message = "Category moved.",
            Category = ToDto(category)
        });
    }

    [HttpDelete("categories/{categoryId:int}")]
    public async Task<IActionResult> DeleteCategory(int categoryId)
    {
        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable)
                : null;
            var category = await db.KanbanCategories
                .Include(c => c.Board)
                .FirstOrDefaultAsync(c => c.Id == categoryId);
            if (category == null)
            {
                return this.Protocol(Code.NotFound, "Category not found.");
            }
            var userId = CurrentUserId();
            if (!await access.CanEditAsync(category.Board, userId))
            {
                return this.Protocol(Code.Unauthorized, "The board is read-only.");
            }
            if (category.IsDefault)
            {
                return InvalidInput("The default category cannot be deleted.");
            }
            if (await db.KanbanCards.AnyAsync(c => c.CategoryId == categoryId))
            {
                return InvalidInput("Move all cards to another category before deleting this category.");
            }

            db.KanbanCategories.Remove(category);
            await db.SaveChangesAsync();
            if (transaction != null)
            {
                await transaction.CommitAsync();
            }

            return this.Protocol(new AiurResponse
            {
                Code = Code.JobDone,
                Message = "Category deleted."
            });
        });
    }

    [HttpPut("cards/{cardId:int}/category")]
    public async Task<IActionResult> SetCardCategory(int cardId, [FromBody] SetCardCategoryRequest request)
    {
        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(c => c.Board)
            .Include(c => c.AssignedUser)
            .Include(c => c.CardLabels)
                .ThenInclude(link => link.Label)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null)
        {
            return this.Protocol(Code.NotFound, "Card not found.");
        }
        var userId = CurrentUserId();
        if (!await access.CanEditAsync(card.Column.Board, userId))
        {
            return this.Protocol(Code.Unauthorized, "The board is read-only.");
        }
        if (!await db.KanbanCategories.AnyAsync(c => c.Id == request.CategoryId && c.BoardId == card.Column.BoardId))
        {
            return InvalidInput("Category does not belong to this board.");
        }

        var categoryChanged = card.CategoryId != request.CategoryId;
        var oldOrder = card.CategoryOrder;
        var cards = await db.KanbanCards
            .Where(c => c.CategoryId == request.CategoryId && c.Id != cardId)
            .OrderBy(c => c.CategoryOrder)
            .ThenBy(c => c.Id)
            .ToListAsync();
        var targetIndex = request.Order.HasValue
            ? Math.Clamp(request.Order.Value, 0, cards.Count)
            : categoryChanged
                ? cards.Count
                : Math.Clamp(card.CategoryOrder, 0, cards.Count);
        cards.Insert(targetIndex, card);
        card.CategoryId = request.CategoryId;
        for (var i = 0; i < cards.Count; i++)
        {
            cards[i].CategoryOrder = i;
        }
        await db.SaveChangesAsync();

        if (categoryChanged)
        {
            try
            {
                await mediator.Publish(new CardUpdatedEvent(cardId, userId, ["category"]), HttpContext.RequestAborted);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to publish category change for card {CardId}.", cardId);
            }
        }

        var commentCount = await db.KanbanCardComments.CountAsync(comment => comment.CardId == card.Id);
        return this.Protocol(new CardResponse
        {
            Code = categoryChanged || oldOrder != card.CategoryOrder ? Code.JobDone : Code.NoActionTaken,
            Message = "Card category updated.",
            Card = ToCardDto(card, commentCount)
        });
    }

    private IActionResult InvalidInput(string message) => this.Protocol(new AiurCollection<string>([message])
    {
        Code = Code.InvalidInput,
        Message = message
    });

    private string CurrentUserId() => userManager.GetUserId(User)
        ?? throw new InvalidOperationException("The authenticated token is not linked to a local user.");

    private static CategoryDto ToDto(KanbanCategory category) => new()
    {
        Id = category.Id,
        Name = category.Name,
        Order = category.Order,
        IsDefault = category.IsDefault
    };

    private static CardDto ToCardDto(KanbanCard card, int commentCount) => new()
    {
        Id = card.Id,
        ColumnId = card.ColumnId,
        CategoryId = card.CategoryId,
        CategoryOrder = card.CategoryOrder,
        Title = card.Title,
        Description = card.Description,
        Order = card.Order,
        Priority = card.Priority.ToString(),
        PlannedStartTime = card.PlannedStartTime,
        DueDate = card.DueDate,
        ActualStartTime = card.ActualStartTime,
        ActualEndTime = card.ActualEndTime,
        RecurrenceInterval = card.RecurrenceInterval,
        RecurrenceUnit = card.RecurrenceUnit.ToString(),
        CreationTime = card.CreationTime,
        AssignedUser = card.AssignedUser == null ? null : MobileApiMapper.ToUserDto(card.AssignedUser),
        Labels = card.CardLabels
            .OrderBy(link => link.Label.Name, StringComparer.CurrentCulture)
            .Select(link => new CardLabelDto
            {
                Id = link.LabelId,
                Name = link.Label.Name,
                Color = link.Label.Color
            })
            .ToList(),
        CommentCount = commentCount
    };
}
