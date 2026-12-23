using System.Globalization;
// ============================================================
// CardsController — Card detail page (GET /Cards/{id})
// Field updates are handled via fetch to existing KanbanController endpoints
// ============================================================

using Aiursoft.Kanban.Authorization;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Models.CardViewModels;
using Aiursoft.Kanban.Notifications;
using Aiursoft.Kanban.Services;
using Aiursoft.Kanban.Services.FileStorage;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Controllers;

[Authorize]
public class CardsController(
    TemplateDbContext db,
    UserManager<User> userManager,
    IAuthorizationService authorizationService,
    StorageService storage) : Controller
{
    /// <summary>
    /// GET /Cards/{id}?returnBoardId=X&amp;returnGroupBy=status&amp;returnAssignees=id1,id2&amp;returnStatuses=NotStarted,InProgress&amp;returnCategories=1,2
    /// Shows the full card detail page.
    /// </summary>
    [HttpGet("/Cards/{id:int}")]
    public async Task<IActionResult> Detail(
        int id,
        [FromQuery] int? returnBoardId,
        [FromQuery] string? returnGroupBy,
        [FromQuery] string? returnAssignees,
        [FromQuery] string? returnStatuses,
        [FromQuery] string? returnCategories)
    {
        var userId = userManager.GetUserId(User)!;

        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .Include(c => c.CardLabels)
                .ThenInclude(link => link.Label)
            .Include(c => c.AssignedUser)
            .Include(c => c.CreatorUser)
            .FirstOrDefaultAsync(c => c.Id == id);

        if (card == null)
            return NotFound();

        var board = card.Column.Board;

        // Check access
        if (!await HasReadAccess(board, userId))
        {
            return NotFound();
        }

        var canEdit = await HasEditAccess(board, userId);

        // Build comments
        var comments = await db.KanbanCardComments
            .Where(c => c.CardId == id)
            .OrderBy(c => c.CreationTime)
            .Include(c => c.Author)
            .ToListAsync();

        var commentVms = comments.Select(c => new CommentViewModel
        {
            Id = c.Id,
            Content = c.Content,
            Images = c.Images,
            AuthorName = !string.IsNullOrEmpty(c.Author.DisplayName) ? c.Author.DisplayName : c.Author.UserName ?? "Unknown",
            AuthorInitial = (!string.IsNullOrEmpty(c.Author.DisplayName) ? c.Author.DisplayName : c.Author.UserName ?? "?")[0].ToString().ToUpperInvariant(),
            AuthorAvatarUrl = c.Author.AvatarRelativePath != Entities.User.DefaultAvatarPath
                ? $"{storage.RelativePathToInternetUrl(c.Author.AvatarRelativePath)}?w=56&square=true"
                : null,
            CreatedAt = DateTime.SpecifyKind(c.CreationTime, DateTimeKind.Utc).ToString("O", CultureInfo.InvariantCulture),
            CanDelete = c.AuthorId == userId || canEdit
        }).ToList();

        var subscriberIds = await db.KanbanCardSubscriptions
            .Where(s => s.CardId == id)
            .Select(s => s.UserId)
            .ToListAsync();
        var visibleSubscriberIds = await NotificationRecipientFilter.KeepUsersWithBoardReadAccess(
            db, board.Id, subscriberIds, CancellationToken.None);
        var subscriberUsers = await db.KanbanCardSubscriptions
            .Where(s => s.CardId == id && visibleSubscriberIds.Contains(s.UserId))
            .OrderBy(s => s.User.DisplayName)
            .Select(s => s.User)
            .ToListAsync();

        var model = new CardDetailViewModel
        {
            PageTitle = card.Title,
            CardId = card.Id,
            Title = card.Title,
            Description = card.Description ?? string.Empty,
            Priority = (int)card.Priority,
            CategoryId = card.CategoryId,
            Categories = await db.KanbanCategories.Where(c => c.BoardId == board.Id).OrderBy(c => c.Order)
                .Select(c => new ColumnOptionViewModel { Id = c.Id, Name = c.Name }).ToListAsync(),
            ColumnId = card.ColumnId,
            ColumnName = card.Column.Name,
            BoardId = board.Id,
            BoardName = board.Name,
            ReturnBoardId = returnBoardId ?? board.Id,
            ReturnGroupBy = returnGroupBy == "category" ? "category" : "status",
            ReturnAssignees = NormalizeReturnAssignees(returnAssignees),
            ReturnStatuses = returnGroupBy == "category" ? NormalizeReturnStatuses(returnStatuses) : null,
            ReturnCategories = returnGroupBy == "category" ? null : NormalizeReturnCategories(returnCategories),
            CanEdit = canEdit,
            CanEditActualTime = canEdit && (await authorizationService.AuthorizeAsync(User, AppPermissionNames.EditActualTime)).Succeeded,
            IsSubscribed = await db.KanbanCardSubscriptions.AnyAsync(s => s.CardId == id && s.UserId == userId),
            Subscribers = subscriberUsers.Select(subscriber => new CardSubscriberViewModel
                {
                    Name = subscriber.DisplayName,
                    Initial = subscriber.DisplayName[0].ToString().ToUpperInvariant(),
                    AvatarUrl = subscriber.AvatarRelativePath != Entities.User.DefaultAvatarPath
                        ? $"{storage.RelativePathToInternetUrl(subscriber.AvatarRelativePath)}?w=56&square=true"
                        : null
                }).ToList(),
            AssigneeId = card.AssignedUserId,
            AssigneeName = card.AssignedUser?.DisplayName ?? card.AssignedUser?.UserName ?? string.Empty,
            AssigneeInitial = (card.AssignedUser?.DisplayName ?? card.AssignedUser?.UserName) is { Length: > 0 } name
                ? name[0].ToString().ToUpperInvariant()
                : string.Empty,
            AssigneeAvatarUrl = card.AssignedUser != null && card.AssignedUser.AvatarRelativePath != Entities.User.DefaultAvatarPath
                ? $"{storage.RelativePathToInternetUrl(card.AssignedUser.AvatarRelativePath)}?w=56&square=true"
                : null,
            CreatorName = card.CreatorUser?.DisplayName ?? card.CreatorUser?.UserName ?? string.Empty,
            CreatorInitial = (card.CreatorUser?.DisplayName ?? card.CreatorUser?.UserName) is { Length: > 0 } name2
                ? name2[0].ToString().ToUpperInvariant()
                : string.Empty,
            CreatorAvatarUrl = card.CreatorUser != null && card.CreatorUser.AvatarRelativePath != Entities.User.DefaultAvatarPath
                ? $"{storage.RelativePathToInternetUrl(card.CreatorUser.AvatarRelativePath)}?w=56&square=true"
                : null,
            CreationTime = card.CreationTime,
            DueDate = card.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
            PlannedStartDate = card.PlannedStartTime?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty,
            ActualStartDate = card.ActualStartTime,
            ActualEndDate = card.ActualEndTime,
            IsRecurring = card.RecurrenceInterval.HasValue && card.RecurrenceUnit != RecurrenceUnit.None,
            RecurrenceInterval = card.RecurrenceInterval?.ToString() ?? string.Empty,
            RecurrenceUnit = (int)card.RecurrenceUnit,
            Labels = card.CardLabels
                .OrderBy(link => link.Label.Name, StringComparer.CurrentCulture)
                .Select(link => new LabelViewModel
                {
                    Id = link.LabelId,
                    Name = link.Label.Name,
                    Color = link.Label.Color
                }).ToList(),
            Comments = commentVms,
            Columns = await db.KanbanColumns
                .Where(c => c.BoardId == board.Id)
                .OrderBy(c => c.Order)
                .Select(c => new ColumnOptionViewModel
                {
                    Id = c.Id,
                    Name = c.Name
                })
                .ToListAsync()
        };

        // Add available boards for transfer (owned or shared with Edit permission)
        var userRoleIds = await db.UserRoles
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.RoleId)
            .ToListAsync();

        model.AvailableBoards = await db.KanbanBoards
            .Where(b => b.Id != board.Id &&
                (b.UserId == userId ||
                 b.BoardShares.Any(s =>
                     s.Permission == SharePermission.Editable &&
                     (s.SharedWithUserId == userId ||
                      (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId))))))
            .OrderBy(b => b.Name)
            .Select(b => new BoardOptionViewModel
            {
                Id = b.Id,
                Name = b.Name
            })
            .ToListAsync();

        return this.StackView(model);
    }

    [HttpPost("/Cards/{id:int}/subscription")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SetSubscription(int id, [FromForm] bool subscribe)
    {
        var userId = userManager.GetUserId(User)!;
        var card = await db.KanbanCards
            .Include(c => c.Column).ThenInclude(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == id);
        if (card == null || !await HasReadAccess(card.Column.Board, userId)) return NotFound();

        var existing = await db.KanbanCardSubscriptions
            .FirstOrDefaultAsync(s => s.CardId == id && s.UserId == userId);
        if (subscribe && existing == null)
        {
            db.KanbanCardSubscriptions.Add(new KanbanCardSubscription { CardId = id, UserId = userId });
        }
        else if (!subscribe && existing != null)
        {
            db.KanbanCardSubscriptions.Remove(existing);
        }

        await db.SaveChangesAsync();
        return Ok(new { subscribed = subscribe });
    }

    private async Task<bool> HasReadAccess(KanbanBoard board, string userId)
    {
        if ((await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAnyBoard)).Succeeded) return true;
        if (board.IsPublic) return true;
        if (board.UserId == userId) return true;

        var userRoleIds = await db.UserRoles
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.RoleId)
            .ToListAsync();

        return await db.BoardShares.AnyAsync(s =>
            s.BoardId == board.Id &&
            (s.SharedWithUserId == userId ||
             (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId))));
    }

    private async Task<bool> HasEditAccess(KanbanBoard board, string userId)
    {
        if (board.IsArchived) return false;
        if (board.UserId == userId) return true;

        var userRoleIds = await db.UserRoles
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.RoleId)
            .ToListAsync();

        return await db.BoardShares.AnyAsync(s =>
            s.BoardId == board.Id &&
            s.Permission == SharePermission.Editable &&
            (s.SharedWithUserId == userId ||
             (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId))));
    }

    internal static string? NormalizeReturnAssignees(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<string>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 128 || part.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            {
                continue;
            }

            if (seen.Add(part))
            {
                normalized.Add(part);
            }
        }

        return normalized.Count == 0 ? null : string.Join(',', normalized);
    }

    internal static string? NormalizeReturnStatuses(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var seen = new HashSet<ColumnStatus>();
        var normalized = new List<string>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, CultureInfo.InvariantCulture, out _))
            {
                continue;
            }

            if (Enum.TryParse<ColumnStatus>(part, ignoreCase: true, out var status) &&
                Enum.IsDefined(status) &&
                seen.Add(status))
            {
                normalized.Add(status.ToString());
            }
        }

        return normalized.Count == 0 ? null : string.Join(',', normalized);
    }

    internal static string? NormalizeReturnCategories(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var seen = new HashSet<int>();
        var normalized = new List<string>();
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var categoryId) &&
                categoryId > 0 &&
                seen.Add(categoryId))
            {
                normalized.Add(categoryId.ToString(CultureInfo.InvariantCulture));
            }
        }

        return normalized.Count == 0 ? null : string.Join(',', normalized);
    }
}
