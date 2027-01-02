using System.Globalization;
using Aiursoft.Kanban.Authorization;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.Events;
using Aiursoft.Kanban.Models.KanbanViewModels;
using Aiursoft.Kanban.Notifications;
using Aiursoft.Kanban.Services;
using Aiursoft.Kanban.Services.FileStorage;
using Aiursoft.UiStack.Navigation;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Controllers;

[LimitPerMin]
[Authorize]
public class KanbanController(
    TemplateDbContext db,
    UserManager<User> userManager,
    StorageService storage,
    IAuthorizationService authorizationService,
    CardCopyService cardCopyService,
    CardCreationDefaultsService cardCreationDefaults,
    IEventPublisher mediator,
    ILogger<KanbanController> logger) : Controller
{
    private static readonly string[] LabelColors =
    [
        "#EF4444",
        "#F97316",
        "#EAB308",
        "#22C55E",
        "#3B82F6",
        "#8B5CF6",
        "#EC4899",
        "#14B8A6"
    ];

    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 2,
        CascadedLinksGroupName = "Overview Kanban",
        CascadedLinksIcon = "columns-3",
        CascadedLinksOrder = 2,
        LinkText = "My Created",
        LinkOrder = 1)]
    public async Task<IActionResult> Index(int? boardId)
    {
        var userId = userManager.GetUserId(User)!;

        var boards = await db.KanbanBoards
            .Where(b => b.UserId == userId && !b.IsArchived)
            .Include(b => b.Columns)
                .ThenInclude(c => c.Cards)
            .OrderBy(b => b.Order)
            .ToListAsync();

        var now = DateTime.UtcNow;
        var summaries = new Dictionary<int, BoardSummary>();
        foreach (var board in boards)
        {
            var cards = board.Columns.SelectMany(c => c.Cards).ToList();
            summaries[board.Id] = new BoardSummary
            {
                BoardId = board.Id,
                TotalIncomplete = cards.Count(c => c.Column.ColumnStatus != ColumnStatus.Completed),
                TotalInProgress = cards.Count(c => c.Column.ColumnStatus == ColumnStatus.InProgress),
                TotalCompleted = cards.Count(c => c.Column.ColumnStatus == ColumnStatus.Completed),
                TotalOverdue = cards.Count(c => c.DueDate.HasValue && c.DueDate.Value < now && c.Column.ColumnStatus != ColumnStatus.Completed),
                TotalUnassigned = cards.Count(c => string.IsNullOrEmpty(c.AssignedUserId))
            };
        }

        KanbanBoard? currentBoard = null;
        var canEditCurrentBoard = false;
        if (boardId.HasValue)
        {
            currentBoard = await LoadBoardAsync(boardId.Value);
            if (currentBoard != null)
            {
                if (!await HasReadAccess(currentBoard, userId))
                {
                    currentBoard = null;
                }
                else
                {
                    canEditCurrentBoard = await HasEditAccess(currentBoard, userId);
                }
            }
        }

        BoardData? boardData = null;
        string? boardCreatorDisplayName = null;
        string? boardCreatorAvatarUrl = null;
        string? boardCreatorInitial = null;

        if (currentBoard != null)
        {
            boardData = BuildBoardData(currentBoard, canEditCurrentBoard);

            if (currentBoard.UserId != userId && currentBoard.User != null)
            {
                boardCreatorDisplayName = GetUserDisplayName(currentBoard.User);
                boardCreatorAvatarUrl = GetUserAvatarUrl(currentBoard.User);
                boardCreatorInitial = GetUserInitial(currentBoard.User);
            }
        }

        return this.StackView(new IndexViewModel
        {
            Boards = boards,
            BoardSummaries = summaries,
            CurrentBoard = currentBoard,
            IsOwner = currentBoard == null || currentBoard.UserId == userId,
            CanEditCurrentBoard = currentBoard == null || canEditCurrentBoard,
            BoardData = boardData,
            BoardCreatorDisplayName = boardCreatorDisplayName,
            BoardCreatorAvatarUrl = boardCreatorAvatarUrl,
            BoardCreatorInitial = boardCreatorInitial
        });
    }

    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 2,
        CascadedLinksGroupName = "Overview Kanban",
        CascadedLinksIcon = "columns-3",
        CascadedLinksOrder = 2,
        LinkText = "Shared with Me",
        LinkOrder = 2)]
    public async Task<IActionResult> SharedWithMe()
    {
        var userId = userManager.GetUserId(User)!;
        var user = await userManager.FindByIdAsync(userId);
        if (user == null) return NotFound();

        var userRoles = await userManager.GetRolesAsync(user);
        var userRoleIds = await db.Roles
            .Where(r => userRoles.Contains(r.Name!))
            .Select(r => r.Id)
            .ToListAsync();

        var shares = await db.BoardShares
            .Include(s => s.Board)
                .ThenInclude(b => b.Columns)
                    .ThenInclude(c => c.Cards)
            .Where(s => !s.Board.IsArchived &&
                        (s.SharedWithUserId == userId ||
                         (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId))))
            .OrderByDescending(s => s.CreationTime)
            .ToListAsync();

        var roleIds = shares
            .Where(s => s.SharedWithRoleId != null)
            .Select(s => s.SharedWithRoleId!)
            .Distinct()
            .ToList();

        var roleNames = await db.Roles
            .Where(r => roleIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.Name ?? r.Id);

        var now = DateTime.UtcNow;
        var summaries = new Dictionary<int, BoardSummary>();
        foreach (var share in shares)
        {
            var board = share.Board;
            var cards = board.Columns.SelectMany(c => c.Cards).ToList();
            summaries[board.Id] = new BoardSummary
            {
                BoardId = board.Id,
                TotalIncomplete = cards.Count(c => c.Column.ColumnStatus != ColumnStatus.Completed),
                TotalInProgress = cards.Count(c => c.Column.ColumnStatus == ColumnStatus.InProgress),
                TotalCompleted = cards.Count(c => c.Column.ColumnStatus == ColumnStatus.Completed),
                TotalOverdue = cards.Count(c => c.DueDate.HasValue && c.DueDate.Value < now && c.Column.ColumnStatus != ColumnStatus.Completed),
                TotalUnassigned = cards.Count(c => string.IsNullOrEmpty(c.AssignedUserId))
            };
        }

        return this.StackView(new SharedWithMeViewModel
        {
            Shares = shares,
            RoleNames = roleNames,
            BoardSummaries = summaries
        });
    }

    [Authorize(Policy = AppPermissionNames.CanManageAnyBoard)]
    [RenderInNavBar(
        NavGroupName = "Administration",
        NavGroupOrder = 9999,
        CascadedLinksGroupName = "Kanban",
        CascadedLinksIcon = "columns-3",
        CascadedLinksOrder = 2,
        LinkText = "All Boards",
        LinkOrder = 1)]
    public async Task<IActionResult> AllBoards(string? search, int page = 1)
    {
        const int pageSize = 50;
        search = search?.Trim();
        var query = db.KanbanBoards.AsNoTracking();
        if (!string.IsNullOrEmpty(search))
        {
            query = query.Where(board => board.Name.Contains(search) ||
                (board.User != null && (board.User.DisplayName.Contains(search) ||
                    (board.User.UserName != null && board.User.UserName.Contains(search)))));
        }

        var total = await query.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        page = Math.Clamp(page, 1, totalPages);
        return this.StackView(new AllBoardsViewModel
        {
            Boards = await query.Include(board => board.User)
                .OrderBy(board => board.Id)
                .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(),
            Search = search,
            Page = page,
            TotalPages = totalPages,
            Total = total
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CreateBoard(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest();

        var userId = userManager.GetUserId(User)!;
        var maxOrder = await db.KanbanBoards
            .Where(b => b.UserId == userId)
            .MaxAsync(b => (int?)b.Order) ?? 0;
        var board = new KanbanBoard { Name = name.Trim(), UserId = userId, Order = maxOrder + 100 };
        db.KanbanBoards.Add(board);

        var defaultColumns = new[]
        {
            new KanbanColumn { Name = "Todo", Order = 0, Board = board, ColumnStatus = ColumnStatus.NotStarted },
            new KanbanColumn { Name = "Working", Order = 1, Board = board, ColumnStatus = ColumnStatus.InProgress },
            new KanbanColumn { Name = "Done", Order = 2, Board = board, ColumnStatus = ColumnStatus.Completed }
        };
        db.KanbanColumns.AddRange(defaultColumns);

        await db.SaveChangesAsync();
        return RedirectToAction(nameof(Index), new { boardId = board.Id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ArchiveBoard(int boardId)
    {
        var userId = userManager.GetUserId(User)!;
        var board = await db.KanbanBoards.FindAsync(boardId);
        if (board == null) return NotFound();
        if (board.UserId != userId) return Forbid();
        bool wasArchived = board.IsArchived;
        if (board.IsArchived)
        {
            board.IsArchived = false;
            board.ArchivedTime = null;
        }
        else
        {
            board.IsArchived = true;
            board.ArchivedTime = DateTime.UtcNow;
        }
        await db.SaveChangesAsync();
        return wasArchived ? RedirectToAction(nameof(Archived)) : RedirectToAction(nameof(Index));
    }

    [HttpGet]
    [RenderInNavBar(
        NavGroupName = "Features",
        NavGroupOrder = 2,
        CascadedLinksGroupName = "Overview Kanban",
        CascadedLinksIcon = "archive",
        CascadedLinksOrder = 3,
        LinkText = "Archived",
        LinkOrder = 3)]
    public async Task<IActionResult> Archived()
    {
        var userId = userManager.GetUserId(User)!;
        var user = await userManager.FindByIdAsync(userId);
        if (user == null) return NotFound();

        var userRoles = await userManager.GetRolesAsync(user);
        var userRoleIds = await db.Roles
            .Where(r => userRoles.Contains(r.Name!))
            .Select(r => r.Id)
            .ToListAsync();

        var myArchivedBoards = await db.KanbanBoards
            .Where(b => b.UserId == userId && b.IsArchived)
            .Include(b => b.Columns)
                .ThenInclude(c => c.Cards)
            .OrderByDescending(b => b.ArchivedTime)
            .ToListAsync();

        var sharedArchivedShares = await db.BoardShares
            .Include(s => s.Board)
                .ThenInclude(b => b.Columns)
                    .ThenInclude(c => c.Cards)
            .Where(s => s.Board.IsArchived &&
                        (s.SharedWithUserId == userId ||
                         (s.SharedWithRoleId != null && userRoleIds.Contains(s.SharedWithRoleId))))
            .OrderByDescending(s => s.CreationTime)
            .ToListAsync();

        var roleIds = sharedArchivedShares
            .Where(s => s.SharedWithRoleId != null)
            .Select(s => s.SharedWithRoleId!)
            .Distinct()
            .ToList();

        var roleNames = await db.Roles
            .Where(r => roleIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.Name ?? r.Id);

        var now = DateTime.UtcNow;
        var summaries = new Dictionary<int, BoardSummary>();

        foreach (var board in myArchivedBoards)
        {
            var cards = board.Columns.SelectMany(c => c.Cards).ToList();
            summaries[board.Id] = new BoardSummary
            {
                BoardId = board.Id,
                TotalIncomplete = cards.Count(c => c.Column.ColumnStatus != ColumnStatus.Completed),
                TotalInProgress = cards.Count(c => c.Column.ColumnStatus == ColumnStatus.InProgress),
                TotalCompleted = cards.Count(c => c.Column.ColumnStatus == ColumnStatus.Completed),
                TotalOverdue = cards.Count(c => c.DueDate.HasValue && c.DueDate.Value < now && c.Column.ColumnStatus != ColumnStatus.Completed),
                TotalUnassigned = cards.Count(c => string.IsNullOrEmpty(c.AssignedUserId))
            };
        }

        foreach (var share in sharedArchivedShares)
        {
            var board = share.Board;
            var cards = board.Columns.SelectMany(c => c.Cards).ToList();
            summaries[board.Id] = new BoardSummary
            {
                BoardId = board.Id,
                TotalIncomplete = cards.Count(c => c.Column.ColumnStatus != ColumnStatus.Completed),
                TotalInProgress = cards.Count(c => c.Column.ColumnStatus == ColumnStatus.InProgress),
                TotalCompleted = cards.Count(c => c.Column.ColumnStatus == ColumnStatus.Completed),
                TotalOverdue = cards.Count(c => c.DueDate.HasValue && c.DueDate.Value < now && c.Column.ColumnStatus != ColumnStatus.Completed),
                TotalUnassigned = cards.Count(c => string.IsNullOrEmpty(c.AssignedUserId))
            };
        }

        return this.StackView(new ArchivedBoardsViewModel(
            myArchivedBoards,
            sharedArchivedShares,
            roleNames,
            summaries
        ));
    }

    [HttpPost]
    public async Task<IActionResult> CreateColumn(int boardId, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest("Column name is required.");

        var board = await db.KanbanBoards.FindAsync(boardId);
        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(board, userId)) return Forbid();

        var maxOrder = await db.KanbanColumns
            .Where(c => c.BoardId == boardId)
            .MaxAsync(c => (int?)c.Order) ?? -1;

        var column = new KanbanColumn
        {
            Name = name.Trim(),
            Order = maxOrder + 1,
            BoardId = boardId
        };
        db.KanbanColumns.Add(column);
        await db.SaveChangesAsync();

        return Ok(new { column.Id, column.Name, column.Order, ColumnStatus = (int)column.ColumnStatus });
    }

    [HttpPost]
    public async Task<IActionResult> CreateCard(int columnId, string title, string? description, int? categoryId = null)
    {
        if (string.IsNullOrWhiteSpace(title))
            return BadRequest("Title is required.");

        var column = await db.KanbanColumns
            .Include(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == columnId);
        if (column == null) return NotFound("Column not found.");

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(column.Board, userId)) return Forbid();

        var maxOrder = await db.KanbanCards
            .Where(c => c.ColumnId == columnId)
            .MaxAsync(c => (int?)c.Order) ?? -1;

        if (categoryId.HasValue && !await db.KanbanCategories.AnyAsync(c => c.Id == categoryId && c.BoardId == column.BoardId))
            return BadRequest("Category does not belong to this board.");

        var card = new KanbanCard
        {
            Title = title.Trim(),
            CategoryId = categoryId ?? 0,
            Description = description?.Trim(),
            Order = maxOrder + 1,
            ColumnId = columnId,
            CreatorUserId = userId,
            AssignedUserId = userId
        };
        await cardCreationDefaults.ApplyAsync(card);
        db.KanbanCards.Add(card);
        card.Subscriptions.Add(new KanbanCardSubscription { Card = card, UserId = userId });
        await db.SaveChangesAsync();

        var creator = await userManager.FindByIdAsync(userId);

        return Ok(new
        {
            card.Id,
            card.Title,
            card.Description,
            card.Order,
            card.ColumnId,
            card.PlannedStartTime,
            card.DueDate,
            CreationTime = card.CreationTime.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
            CreatorUserId = creator?.Id,
            CreatorUserName = GetUserDisplayName(creator),
            CreatorUserInitial = GetUserInitial(creator),
            CreatorUserAvatarUrl = GetUserAvatarUrl(creator),
            AssignedUserId = creator?.Id,
            AssignedUserName = GetUserDisplayName(creator),
            AssignedUserInitial = GetUserInitial(creator),
            AssignedUserAvatarUrl = GetUserAvatarUrl(creator)
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> CopyCard(int cardId)
    {
        var userId = userManager.GetUserId(User)!;
        var result = await cardCopyService.CopyAsync(cardId, userId);
        if (result.Status == CardCopyStatus.NotFound) return NotFound();
        if (result.Status == CardCopyStatus.Forbidden) return Forbid();

        return Ok(new
        {
            Id = result.CardId,
            result.ColumnId,
            result.BoardId
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteCard(int cardId)
    {
        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(column => column.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var cardLabels = await db.KanbanCardLabels
            .Where(link => link.CardId == cardId)
            .ToListAsync();
        var comments = await db.KanbanCardComments
            .Where(comment => comment.CardId == cardId)
            .ToListAsync();
        db.KanbanCardLabels.RemoveRange(cardLabels);
        db.KanbanCardComments.RemoveRange(comments);
        db.KanbanCards.Remove(card);
        await db.SaveChangesAsync();
        return Ok();
    }

    [HttpGet]
    public async Task<IActionResult> GetTransferTargets(int cardId)
    {
        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(column => column.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var userRoleIds = await db.UserRoles
            .Where(userRole => userRole.UserId == userId)
            .Select(userRole => userRole.RoleId)
            .ToListAsync();
        var boards = await db.KanbanBoards
            .Where(board => !board.IsArchived && board.Id != card.Column.BoardId &&
                (board.UserId == userId ||
                 board.BoardShares.Any(share =>
                     share.Permission == SharePermission.Editable &&
                     (share.SharedWithUserId == userId ||
                      (share.SharedWithRoleId != null && userRoleIds.Contains(share.SharedWithRoleId))))))
            .Include(board => board.Columns)
            .OrderBy(board => board.Name)
            .ToListAsync();

        return Ok(boards.Select(board => new
        {
            board.Id,
            board.Name,
            Columns = board.Columns
                .OrderBy(column => column.Order)
                .Select(column => new { column.Id, column.Name })
        }));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> TransferCard(int cardId, int targetBoardId, int targetColumnId)
    {
        var card = await db.KanbanCards
            .Include(c => c.CardLabels)
            .Include(c => c.Column)
                .ThenInclude(column => column.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var targetColumn = await db.KanbanColumns
            .Include(column => column.Board)
            .FirstOrDefaultAsync(column => column.Id == targetColumnId && column.BoardId == targetBoardId);
        if (targetColumn == null) return NotFound();
        if (targetBoardId == card.Column.BoardId)
            return BadRequest("Target board must be different from the source board.");

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();
        if (!await HasEditAccess(targetColumn.Board, userId)) return Forbid();

        var maxOrder = await db.KanbanCards
            .Where(c => c.ColumnId == targetColumnId)
            .MaxAsync(c => (int?)c.Order) ?? -1;
        var comments = await db.KanbanCardComments
            .Where(comment => comment.CardId == cardId)
            .ToListAsync();
        var sourceSubscriptions = await db.KanbanCardSubscriptions
            .Where(subscription => subscription.CardId == cardId)
            .ToListAsync();
        var transferredCard = new KanbanCard
        {
            Title = card.Title,
            Description = card.Description,
            Order = maxOrder + 1,
            ColumnId = targetColumnId,
            Priority = card.Priority,
            CreatorUserId = card.CreatorUserId ?? userId,
            AssignedUserId = null,
            PlannedStartTime = card.PlannedStartTime,
            DueDate = card.DueDate,
            RecurrenceInterval = card.RecurrenceInterval,
            RecurrenceUnit = card.RecurrenceUnit
        };

        db.KanbanCards.Add(transferredCard);
        transferredCard.Subscriptions.Add(new KanbanCardSubscription
        {
            Card = transferredCard,
            UserId = userId
        });
        db.KanbanCardLabels.AddRange(card.CardLabels.Select(link => new KanbanCardLabel
        {
            Card = transferredCard,
            LabelId = link.LabelId
        }));
        db.KanbanCardComments.RemoveRange(comments);
        db.KanbanCardSubscriptions.RemoveRange(sourceSubscriptions);
        db.KanbanCards.Remove(card);
        await db.SaveChangesAsync();

        await PublishNotificationEventAsync(new CardTransferredEvent(
            CardId: transferredCard.Id,
            ActorUserId: userId,
            TargetBoardId: targetBoardId,
            OriginalCardId: card.Id,
            SourceBoardName: card.Column.Board.Name,
            SourceColumnName: card.Column.Name));

        return Ok(new
        {
            transferredCard.Id,
            transferredCard.ColumnId,
            BoardId = targetBoardId
        });
    }

    [HttpPost]
    public async Task<IActionResult> MoveCard(int cardId, int targetColumnId, int newOrder)
    {
        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var column = await db.KanbanColumns
            .Include(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == targetColumnId);
        if (column == null) return NotFound();
        if (column.BoardId != card.Column.BoardId)
            return BadRequest("Target column must belong to the same board.");

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var fromColumnId = card.ColumnId;
        var fromColumnName = card.Column.Name;

        var now = DateTime.UtcNow;
        var wasCompleted = card.Column.ColumnStatus == ColumnStatus.Completed;
        CardTimeTracking.ApplyStatusChange(card, card.Column.ColumnStatus, column.ColumnStatus, now);

        var shouldRecur =
            column.ColumnStatus == ColumnStatus.Completed
            && !wasCompleted
            && card.RecurrenceInterval is > 0
            && card.RecurrenceUnit != RecurrenceUnit.None;

        KanbanColumn? recurrenceTargetColumn = null;
        if (shouldRecur)
        {
            var baseline = card.DueDate ?? now;
            card.DueDate = AdvanceByRecurrence(baseline, card.RecurrenceInterval!.Value, card.RecurrenceUnit);

            // 同步推进计划开始时间，保持任务的时间范围一致
            if (card.PlannedStartTime.HasValue)
            {
                card.PlannedStartTime = AdvanceByRecurrence(
                    card.PlannedStartTime.Value,
                    card.RecurrenceInterval!.Value,
                    card.RecurrenceUnit);
            }

            recurrenceTargetColumn = await db.KanbanColumns
                .Where(c => c.BoardId == column.BoardId && c.ColumnStatus == ColumnStatus.NotStarted)
                .OrderBy(c => c.Order)
                .FirstOrDefaultAsync();

            if (recurrenceTargetColumn == null)
            {
                // No NotStarted column on the board; fall back to staying in Completed.
                shouldRecur = false;
            }
            else
            {
                // Reset time tracking so the next cycle starts fresh.
                card.ActualStartTime = null;
                card.ActualEndTime = null;
            }
        }

        var cardsInColumn = await db.KanbanCards
            .Where(c => c.ColumnId == targetColumnId && c.Id != cardId)
            .OrderBy(c => c.Order)
            .ToListAsync();

        card.ColumnId = targetColumnId;

        var allCards = new List<KanbanCard>();
        var idx = 0;
        foreach (var existingCard in cardsInColumn)
        {
            if (idx == newOrder) allCards.Add(card);
            allCards.Add(existingCard);
            idx++;
        }

        if (idx <= newOrder) allCards.Add(card);

        for (var i = 0; i < allCards.Count; i++)
            allCards[i].Order = i;

        if (shouldRecur && recurrenceTargetColumn != null)
        {
            // Re-target the recurring card to the first NotStarted column and
            // append it to the end of that column's order.
            card.ColumnId = recurrenceTargetColumn.Id;
            var destCards = await db.KanbanCards
                .Where(c => c.ColumnId == recurrenceTargetColumn.Id && c.Id != cardId)
                .OrderBy(c => c.Order)
                .ToListAsync();
            for (var i = 0; i < destCards.Count; i++)
                destCards[i].Order = i;
            card.Order = destCards.Count;

            // Resequence the (now ex-)target column to close the gap left by
            // the card that was momentarily placed there.
            var sourceCards = await db.KanbanCards
                .Where(c => c.ColumnId == targetColumnId && c.Id != cardId)
                .OrderBy(c => c.Order)
                .ToListAsync();
            for (var i = 0; i < sourceCards.Count; i++)
                sourceCards[i].Order = i;
        }

        await db.SaveChangesAsync();

        var movedToColumnId = card.ColumnId;
        if (fromColumnId != movedToColumnId)
        {
            await PublishNotificationEventAsync(new CardMovedEvent(
                CardId: cardId,
                ActorUserId: userId,
                FromColumnId: fromColumnId,
                FromColumnName: fromColumnName,
                ToColumnId: movedToColumnId,
                ToColumnName: column.Name,
                NewOrder: newOrder,
                NotifyUsers: !shouldRecur));
        }

        return Ok(new
        {
            card.Id,
            card.ColumnId,
            DueDate = card.DueDate?.ToString("yyyy-MM-ddTHH:mm:ssK", CultureInfo.InvariantCulture),
            ActualStartTime = card.ActualStartTime?.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
            ActualEndTime = card.ActualEndTime?.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
            RecurrenceApplied = shouldRecur,
            RecurrenceTargetColumnName = shouldRecur ? recurrenceTargetColumn?.Name : null
        });
    }

    [HttpPost]
    public async Task<IActionResult> MoveColumn(int columnId, int newOrder)
    {
        var column = await db.KanbanColumns
            .Include(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == columnId);
        if (column == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(column.Board, userId)) return Forbid();

        var columns = await db.KanbanColumns
            .Where(c => c.BoardId == column.BoardId && c.Id != columnId)
            .OrderBy(c => c.Order)
            .ToListAsync();

        var allColumns = new List<KanbanColumn>();
        var idx = 0;
        foreach (var existingColumn in columns)
        {
            if (idx == newOrder) allColumns.Add(column);
            allColumns.Add(existingColumn);
            idx++;
        }

        if (idx <= newOrder) allColumns.Add(column);

        for (var i = 0; i < allColumns.Count; i++)
            allColumns[i].Order = i;

        await db.SaveChangesAsync();
        return Ok();
    }

    [HttpPost]
    public async Task<IActionResult> MoveBoard(int boardId, int newOrder)
    {
        var board = await db.KanbanBoards.FindAsync(boardId);
        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (board.UserId != userId) return Forbid();

        var boards = await db.KanbanBoards
            .Where(b => b.UserId == userId && b.Id != boardId)
            .OrderBy(b => b.Order)
            .ToListAsync();

        var allBoards = new List<KanbanBoard>();
        var idx = 0;
        foreach (var existing in boards)
        {
            if (idx == newOrder) allBoards.Add(board);
            allBoards.Add(existing);
            idx++;
        }

        if (idx <= newOrder) allBoards.Add(board);

        var orderValue = 0;
        foreach (var b in allBoards)
        {
            orderValue += 100;
            b.Order = orderValue;
        }

        await db.SaveChangesAsync();
        return Ok();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteColumn(int columnId)
    {
        var column = await db.KanbanColumns
            .Include(c => c.Cards)
            .Include(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == columnId);

        if (column == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(column.Board, userId)) return Forbid();

        db.KanbanCards.RemoveRange(column.Cards);
        db.KanbanColumns.Remove(column);
        await db.SaveChangesAsync();
        return Ok();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RenameColumn(int columnId, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest("Column name is required.");

        var column = await db.KanbanColumns
            .Include(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == columnId);
        if (column == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(column.Board, userId)) return Forbid();

        column.Name = name.Trim();
        await db.SaveChangesAsync();
        return Ok(new { column.Id, column.Name });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RenameBoard(int boardId, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > 100)
            return BadRequest("Board name is required.");

        var board = await db.KanbanBoards.FindAsync(boardId);
        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (board.UserId != userId &&
            !(await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAnyBoard)).Succeeded)
            return Forbid();

        board.Name = name.Trim();
        await db.SaveChangesAsync();
        return Ok(new { board.Id, board.Name });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateBoardOrder(int boardId, int order)
    {
        var board = await db.KanbanBoards.FindAsync(boardId);
        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (board.UserId != userId) return Forbid();

        board.Order = order;
        await db.SaveChangesAsync();
        return Ok(new { board.Id, board.Order });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> DeleteBoard(int boardId)
    {
        var board = await db.KanbanBoards
            .Include(b => b.Columns)
                .ThenInclude(c => c.Cards)
                    .ThenInclude(c => c.CardLabels)
            .Include(b => b.BoardShares)
            .FirstOrDefaultAsync(b => b.Id == boardId);

        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (board.UserId != userId &&
            !(await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAnyBoard)).Succeeded)
            return Forbid();

        foreach (var column in board.Columns.ToList())
        {
            db.KanbanCards.RemoveRange(column.Cards);
            db.KanbanColumns.Remove(column);
        }

        db.BoardShares.RemoveRange(board.BoardShares);
        db.KanbanBoards.Remove(board);
        await db.SaveChangesAsync();
        return Ok();
    }

    [HttpPost]
    public async Task<IActionResult> UpdateColumnStatus(int columnId, int status)
    {
        var column = await db.KanbanColumns
            .Include(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == columnId);
        if (column == null) return NotFound();

        if (!Enum.IsDefined(typeof(ColumnStatus), status))
            return BadRequest("Invalid column status.");

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(column.Board, userId)) return Forbid();

        column.ColumnStatus = (ColumnStatus)status;
        await db.SaveChangesAsync();
        return Ok();
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateCardActualTimes(
        int cardId, DateTimeOffset? actualStartTime, DateTimeOffset? actualEndTime)
    {
        if (!(await authorizationService.AuthorizeAsync(User, AppPermissionNames.EditActualTime)).Succeeded)
            return StatusCode(StatusCodes.Status403Forbidden, "Permission denied: EditActualTime is required.");
        if (!ModelState.IsValid) return BadRequest("Invalid actual date or time.");
        var card = await db.KanbanCards
            .Include(c => c.Column).ThenInclude(c => c.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();
        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var start = actualStartTime?.UtcDateTime;
        var end = actualEndTime?.UtcDateTime;
        if (start.HasValue && end.HasValue && end.Value < start.Value)
            return BadRequest("Actual end time cannot be earlier than actual start time.");

        var change = new CardActualTimeChange(card.ActualStartTime, card.ActualEndTime, start, end);
        var changedFields = new List<string>();
        if (card.ActualStartTime != start) changedFields.Add("actual start time");
        if (card.ActualEndTime != end) changedFields.Add("actual end time");
        if (changedFields.Count > 0)
        {
            card.ActualStartTime = start;
            card.ActualEndTime = end;
            await db.SaveChangesAsync();
            await PublishNotificationEventAsync(new CardUpdatedEvent(cardId, userId, changedFields, change));
        }
        return Ok(new
        {
            card.Id,
            ActualStartTime = start?.ToString("O", CultureInfo.InvariantCulture),
            ActualEndTime = end?.ToString("O", CultureInfo.InvariantCulture)
        });
    }

    [HttpPost]
    public async Task<IActionResult> UpdateCardDetails(
        int cardId,
        string? title,
        string? description,
        DateTime? plannedStartTime,
        DateTime? dueDate,
        int priority = (int)Priority.None,
        string? assignedUserId = null,
        int? recurrenceInterval = null,
        int recurrenceUnit = (int)RecurrenceUnit.None,
        int? categoryId = null)
    {
        if (string.IsNullOrWhiteSpace(title))
            return BadRequest("Title is required.");

        if (!Enum.IsDefined(typeof(Priority), priority))
            return BadRequest("Invalid priority.");

        if (!Enum.IsDefined(typeof(RecurrenceUnit), recurrenceUnit))
            return BadRequest("Invalid recurrence unit.");

        if (recurrenceInterval is < 0)
            return BadRequest("Recurrence interval cannot be negative.");

        if (recurrenceInterval is > 365)
            return BadRequest("Recurrence interval cannot exceed 365.");

        if (recurrenceInterval is > 0 && recurrenceUnit == (int)RecurrenceUnit.None)
            return BadRequest("Recurrence unit is required when recurrence interval is set.");

        if (recurrenceInterval is > 0 && dueDate == null)
            return BadRequest("Due date is required when recurrence is set.");

        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .Include(c => c.CreatorUser)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var normalizedAssignedUserId = NormalizeAssignedUserId(assignedUserId);
        if (!await CanAssignUserToBoardAsync(card.Column.Board, normalizedAssignedUserId))
            return BadRequest("Assigned user does not have access to this board.");

        if (categoryId.HasValue && !await db.KanbanCategories.AnyAsync(c => c.Id == categoryId && c.BoardId == card.Column.BoardId))
            return BadRequest("Category does not belong to this board.");
        var changedFields = new List<string>();
        if (categoryId.HasValue && categoryId.Value != card.CategoryId)
        {
            card.CategoryId = categoryId.Value;
            changedFields.Add("category");
        }
        if (!string.Equals(card.Title, title.Trim(), StringComparison.Ordinal))
            changedFields.Add("title");
        var newDescription = string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        if (newDescription?.Length > 160_000)
            return BadRequest("Description cannot exceed 160,000 characters.");
        if (!string.Equals(card.Description, newDescription, StringComparison.Ordinal))
            changedFields.Add("description");
        var newPlanned = NormalizeDateTime(plannedStartTime);
        if (card.PlannedStartTime != newPlanned)
            changedFields.Add("planned start time");
        var newDue = NormalizeDateTime(dueDate);
        if (card.DueDate != newDue)
            changedFields.Add("due date");
        if (card.Priority != (Priority)priority)
            changedFields.Add("priority");

        var newRecurrenceInterval = recurrenceInterval is > 0 ? recurrenceInterval : null;
        var newRecurrenceUnit = newRecurrenceInterval.HasValue ? (RecurrenceUnit)recurrenceUnit : RecurrenceUnit.None;
        if (card.RecurrenceInterval != newRecurrenceInterval || card.RecurrenceUnit != newRecurrenceUnit)
            changedFields.Add("recurrence");

        var oldAssigneeId = card.AssignedUserId;

        card.Title = title.Trim();
        card.Description = newDescription;
        card.PlannedStartTime = newPlanned;
        card.DueDate = newDue;
        card.Priority = (Priority)priority;
        card.AssignedUserId = normalizedAssignedUserId;
        card.RecurrenceInterval = newRecurrenceInterval;
        card.RecurrenceUnit = newRecurrenceUnit;

        await CardSubscriptionService.SubscribeAsync(db, cardId, new[] { normalizedAssignedUserId });

        await db.SaveChangesAsync();

        if (changedFields.Count > 0)
        {
            await PublishNotificationEventAsync(new CardUpdatedEvent(
                CardId: cardId,
                ActorUserId: userId,
                ChangedFields: changedFields));
        }

        if (oldAssigneeId != normalizedAssignedUserId)
        {
            await PublishNotificationEventAsync(new CardAssignedEvent(
                CardId: cardId,
                ActorUserId: userId,
                OldAssigneeId: oldAssigneeId,
                NewAssigneeId: normalizedAssignedUserId));
        }

        // Parse @mentions from card description and notify mentioned users
        if (!string.IsNullOrWhiteSpace(newDescription))
        {
            var mentionedUserIds = await MentionParser.ExtractMentionedUserIds(
                db, newDescription, card.Column.BoardId, CancellationToken.None);
            if (mentionedUserIds.Count > 0)
            {
                await PublishNotificationEventAsync(new CardMentionEvent(
                    CardId: cardId,
                    BoardId: card.Column.BoardId,
                    ActorUserId: userId,
                    MentionedUserIds: mentionedUserIds));
            }
        }

        var assignedUser = normalizedAssignedUserId == null
            ? null
            : await userManager.FindByIdAsync(normalizedAssignedUserId);

        return Ok(new
        {
            card.Id,
            card.Title,
            card.Description,
            PlannedStartTime = card.PlannedStartTime?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            DueDate = card.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ActualStartTime = card.ActualStartTime?.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
            ActualEndTime = card.ActualEndTime?.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
            CreationTime = card.CreationTime.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
            Priority = (int)card.Priority,
            PriorityText = card.Priority.ToString(),
            card.RecurrenceInterval,
            RecurrenceUnit = (int)card.RecurrenceUnit,
            AssignedUserId = assignedUser?.Id,
            AssignedUserName = GetUserDisplayName(assignedUser),
            AssignedUserInitial = GetUserInitial(assignedUser),
            AssignedUserAvatarUrl = GetUserAvatarUrl(assignedUser),
            CreatorUserId = card.CreatorUser?.Id,
            CreatorUserName = GetUserDisplayName(card.CreatorUser),
            CreatorUserInitial = GetUserInitial(card.CreatorUser),
            CreatorUserAvatarUrl = GetUserAvatarUrl(card.CreatorUser)
        });
    }

    [HttpPost]
    public async Task<IActionResult> UpdateCardPriority(int cardId, int priority)
    {
        if (!Enum.IsDefined(typeof(Priority), priority))
            return BadRequest("Invalid priority.");

        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        card.Priority = (Priority)priority;
        await db.SaveChangesAsync();

        return Ok(new
        {
            card.Id,
            Priority = (int)card.Priority,
            PriorityText = card.Priority.ToString()
        });
    }

    [HttpPost]
    public async Task<IActionResult> AssignCard(int cardId, string? assignedUserId)
    {
        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var normalizedAssignedUserId = NormalizeAssignedUserId(assignedUserId);
        if (!await CanAssignUserToBoardAsync(card.Column.Board, normalizedAssignedUserId))
            return BadRequest("Assigned user does not have access to this board.");

        var oldAssigneeId = card.AssignedUserId;
        card.AssignedUserId = normalizedAssignedUserId;
        await CardSubscriptionService.SubscribeAsync(db, cardId, new[] { normalizedAssignedUserId });
        await db.SaveChangesAsync();

        if (oldAssigneeId != normalizedAssignedUserId)
        {
            await PublishNotificationEventAsync(new CardAssignedEvent(
                CardId: cardId,
                ActorUserId: userId,
                OldAssigneeId: oldAssigneeId,
                NewAssigneeId: normalizedAssignedUserId));
        }

        var assignedUser = normalizedAssignedUserId == null
            ? null
            : await userManager.FindByIdAsync(normalizedAssignedUserId);

        return Ok(new
        {
            card.Id,
            AssignedUserId = assignedUser?.Id,
            AssignedUserName = GetUserDisplayName(assignedUser),
            AssignedUserInitial = GetUserInitial(assignedUser),
            AssignedUserAvatarUrl = GetUserAvatarUrl(assignedUser)
        });
    }

    [HttpGet]
    public async Task<IActionResult> GetBoardMembers(int boardId)
    {
        var board = await db.KanbanBoards.FirstOrDefaultAsync(b => b.Id == boardId);
        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(board, userId)) return Forbid();

        var accessibleUserIds = await GetAccessibleBoardUserIdsAsync(board);
        var users = await db.Users
            .Where(u => accessibleUserIds.Contains(u.Id))
            .OrderBy(u => u.DisplayName)
            .ThenBy(u => u.UserName)
            .ToListAsync();

        var members = users.Select(u => new
        {
            u.Id,
            DisplayName = GetUserDisplayName(u),
            UserName = u.UserName ?? u.Email ?? u.Id,
            Initial = GetUserInitial(u)
        });

        return Ok(members);
    }

    [HttpPost]
    public async Task<IActionResult> AddLabel(int cardId, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return BadRequest("Label name is required.");

        var normalizedName = name.Trim();
        if (normalizedName.Length > 100)
            return BadRequest("Label name is too long.");

        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var normalizedUpperName = normalizedName.ToUpperInvariant();
        var label = await db.KanbanLabels
            .FirstOrDefaultAsync(l => l.Name.ToUpper() == normalizedUpperName);

        if (label == null)
        {
            label = new KanbanLabel
            {
                Name = normalizedName,
                Color = LabelColors[Random.Shared.Next(LabelColors.Length)]
            };
            db.KanbanLabels.Add(label);
        }

        var alreadyLinked = await db.KanbanCardLabels
            .AnyAsync(link => link.CardId == cardId && link.LabelId == label.Id);
        if (!alreadyLinked)
        {
            db.KanbanCardLabels.Add(new KanbanCardLabel
            {
                CardId = cardId,
                Label = label
            });
        }

        await db.SaveChangesAsync();

        return Ok(new { label.Id, label.Name, label.Color });
    }

    [HttpPost]
    public async Task<IActionResult> RemoveLabel(int cardId, int labelId)
    {
        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var cardLabel = await db.KanbanCardLabels
            .FirstOrDefaultAsync(link => link.CardId == cardId && link.LabelId == labelId);
        if (cardLabel == null) return NotFound();

        db.KanbanCardLabels.Remove(cardLabel);
        await db.SaveChangesAsync();
        return Ok();
    }

    [HttpGet]
    public async Task<IActionResult> SearchLabels(string? q)
    {
        var labels = db.KanbanLabels.AsQueryable();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var normalizedQuery = q.Trim().ToUpperInvariant();
            labels = labels.Where(label => label.Name.ToUpper().Contains(normalizedQuery));
        }

        var results = await labels
            .OrderByDescending(label => label.CardLabels.Count)
            .ThenBy(label => label.Name)
            .Take(10)
            .Select(label => new { label.Id, label.Name, label.Color })
            .ToListAsync();

        return Ok(results);
    }

    [HttpGet]
    public async Task<IActionResult> ManageBoard(int id)
    {
        var board = await db.KanbanBoards
            .Include(b => b.Columns.OrderBy(c => c.Order))
                .ThenInclude(c => c.Cards)
            .FirstOrDefaultAsync(b => b.Id == id);

        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (board.UserId != userId) return Forbid();

        return this.StackView(new ManageBoardViewModel
        {
            BoardId = board.Id,
            BoardName = board.Name,
            BoardOrder = board.Order,
            Columns = board.Columns.OrderBy(c => c.Order).ToList()
        });
    }

    [HttpGet]
    public async Task<IActionResult> ManageShares(int id)
    {
        var board = await db.KanbanBoards
            .Include(b => b.BoardShares)
                .ThenInclude(s => s.SharedWithUser)
            .FirstOrDefaultAsync(b => b.Id == id);

        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        var isOwner = board.UserId == userId;
        var canManageAnyBoardShare =
            (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAnyBoardShare)).Succeeded;
        var canManage = isOwner || canManageAnyBoardShare;

        if (!canManage) return NotFound();

        var canBrowseRoles = canManageAnyBoardShare ||
            (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReadRoles)).Succeeded;
        var canBrowseUsers = canManageAnyBoardShare ||
            (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanReadUsers)).Succeeded;

        var existingRoleIds = board.BoardShares
            .Where(s => s.SharedWithRoleId != null)
            .Select(s => s.SharedWithRoleId!)
            .Distinct()
            .ToList();
        var existingShareRoleNames = existingRoleIds.Count == 0
            ? new Dictionary<string, string>()
            : await db.Roles
                .Where(r => existingRoleIds.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Name ?? r.Id);

        var allRoles = canBrowseRoles
            ? await db.Roles.OrderBy(r => r.Name).ToListAsync()
            : [];
        var allUsers = canBrowseUsers
            ? await db.Users.Where(u => u.Id != userId).OrderBy(u => u.DisplayName).ToListAsync()
            : [];
        var publicLink = Url.Action("View", "PublicKanban", new { boardId = board.Id }, Request.Scheme);

        return this.StackView(new ManageSharesViewModel(board.Name)
        {
            BoardId = board.Id,
            BoardName = board.Name,
            IsPublic = board.IsPublic,
            IsArchived = board.IsArchived,
            PublicLink = publicLink,
            ExistingShares = board.BoardShares.OrderByDescending(s => s.CreationTime).ToList(),
            ExistingShareRoleNames = existingShareRoleNames,
            CanBrowseRoles = canBrowseRoles,
            CanBrowseUsers = canBrowseUsers,
            AvailableRoles = allRoles,
            AvailableUsers = allUsers
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> UpdateVisibility(int id, bool publicAccess)
    {
        var board = await db.KanbanBoards.FindAsync(id);
        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        var isOwner = board.UserId == userId;
        var canManage = isOwner ||
            (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAnyBoardShare)).Succeeded;

        if (!canManage) return NotFound();

        board.IsPublic = publicAccess;
        await db.SaveChangesAsync();
        if (!publicAccess)
        {
            await CardSubscriptionService.RemoveSubscriptionsWithoutBoardAccessAsync(db, board.Id);
            await db.SaveChangesAsync();
        }
        return RedirectToAction(nameof(ManageShares), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> AddShare(int id, AddShareViewModel model)
    {
        var board = await db.KanbanBoards.FindAsync(id);
        if (board == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        var isOwner = board.UserId == userId;
        var canManage = isOwner ||
            (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAnyBoardShare)).Succeeded;

        if (!canManage) return NotFound();

        if (!ModelState.IsValid)
            return RedirectToAction(nameof(ManageShares), new { id, error = "invalid" });

        var targetUserId = string.IsNullOrWhiteSpace(model.TargetUserId) ? null : model.TargetUserId.Trim();
        var targetRoleId = string.IsNullOrWhiteSpace(model.TargetRoleId) ? null : model.TargetRoleId.Trim();

        if (targetUserId == null && !string.IsNullOrWhiteSpace(model.TargetUserIdentifier))
        {
            var normalizedIdentifier = model.TargetUserIdentifier.Trim().ToUpperInvariant();
            targetUserId = await db.Users
                .Where(u => u.Id != userId &&
                            (u.NormalizedEmail == normalizedIdentifier ||
                             u.NormalizedUserName == normalizedIdentifier))
                .Select(u => u.Id)
                .FirstOrDefaultAsync();
        }

        if (targetUserId == null && targetRoleId == null)
            return RedirectToAction(nameof(ManageShares), new { id, error = "invalid" });

        if (targetUserId != null && (targetUserId == userId || !await db.Users.AnyAsync(u => u.Id == targetUserId)))
            return RedirectToAction(nameof(ManageShares), new { id, error = "invalid" });

        if (targetRoleId != null && !await db.Roles.AnyAsync(r => r.Id == targetRoleId))
            return RedirectToAction(nameof(ManageShares), new { id, error = "invalid" });

        var exists = await db.BoardShares.AnyAsync(s =>
            s.BoardId == id &&
            ((targetUserId != null && s.SharedWithUserId == targetUserId) ||
             (targetRoleId != null && s.SharedWithRoleId == targetRoleId)));

        if (exists)
            return RedirectToAction(nameof(ManageShares), new { id, error = "duplicate" });

        db.BoardShares.Add(new BoardShare
        {
            Id = Guid.NewGuid(),
            BoardId = id,
            SharedWithUserId = targetUserId,
            SharedWithRoleId = targetRoleId,
            Permission = model.Permission
        });
        await db.SaveChangesAsync();

        if (targetUserId != null)
        {
            await PublishNotificationEventAsync(new BoardSharedEvent(
                BoardId: id,
                ActorUserId: userId,
                SharedWithUserId: targetUserId));
        }

        return RedirectToAction(nameof(ManageShares), new { id });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RemoveShare(Guid id)
    {
        var share = await db.BoardShares
            .Include(s => s.Board)
            .FirstOrDefaultAsync(s => s.Id == id);

        if (share == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        var isOwner = share.Board.UserId == userId;
        var canManage = isOwner ||
            (await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAnyBoardShare)).Succeeded;

        if (!canManage) return Forbid();

        db.BoardShares.Remove(share);
        await db.SaveChangesAsync();
        await CardSubscriptionService.RemoveSubscriptionsWithoutBoardAccessAsync(db, share.BoardId);
        await db.SaveChangesAsync();

        return RedirectToAction(nameof(ManageShares), new { id = share.BoardId });
    }

    [HttpPost]
    public async Task<IActionResult> AddComment(int cardId, string content, string? images)
    {
        if (string.IsNullOrWhiteSpace(content))
            return BadRequest("Content is required.");

        if (content.Trim().Length > 2000)
            return BadRequest("Content is too long.");

        images = images ?? string.Empty;

        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasEditAccess(card.Column.Board, userId)) return Forbid();

        var comment = new KanbanCardComment
        {
            CardId = cardId,
            Content = content.Trim(),
            AuthorId = userId,
            Images = images
        };
        db.KanbanCardComments.Add(comment);
        await CardSubscriptionService.SubscribeAsync(db, cardId, new[] { userId });
        await db.SaveChangesAsync();

        await PublishNotificationEventAsync(new CardCommentAddedEvent(
            CardId: cardId,
            CommentId: comment.Id,
            ActorUserId: userId));

        // Parse @mentions from comment content and notify mentioned users
        // (runs after comment event so duplicates are harmless — different notification types)
        var mentionedUserIds = await MentionParser.ExtractMentionedUserIds(
            db, content.Trim(), card.Column.BoardId, CancellationToken.None);
        if (mentionedUserIds.Count > 0)
        {
            await PublishNotificationEventAsync(new CardMentionEvent(
                CardId: cardId,
                BoardId: card.Column.BoardId,
                ActorUserId: userId,
                MentionedUserIds: mentionedUserIds));
        }

        var author = await userManager.FindByIdAsync(userId);
        return Ok(new
        {
            comment.Id,
            comment.Content,
            comment.CreationTime,
            AuthorName = GetUserDisplayName(author),
            AuthorInitial = GetUserInitial(author),
            comment.Images
        });
    }

    [HttpGet]
    public async Task<IActionResult> GetComments(int cardId)
    {
        var card = await db.KanbanCards
            .Include(c => c.Column)
                .ThenInclude(col => col.Board)
            .FirstOrDefaultAsync(c => c.Id == cardId);
        if (card == null) return NotFound();

        var userId = userManager.GetUserId(User)!;
        if (!await HasReadAccess(card.Column.Board, userId)) return Forbid();
        var canManageComments = await HasEditAccess(card.Column.Board, userId);

        var commentsList = await db.KanbanCardComments
            .Where(c => c.CardId == cardId)
            .Include(c => c.Author)
            .OrderBy(c => c.CreationTime)
            .ToListAsync();

        var comments = commentsList.Select(c => new
        {
            c.Id,
            c.Content,
            c.CreationTime,
            c.Images,
            AuthorName = GetUserDisplayName(c.Author),
            AuthorInitial = GetUserInitial(c.Author),
            Avatar = GetUserAvatarUrl(c.Author),
            CanDelete = canManageComments || c.AuthorId == userId
        });

        return Ok(comments);
    }

    [HttpPost]
    public async Task<IActionResult> DeleteComment(int commentId)
    {
        var userId = userManager.GetUserId(User)!;
        var comment = await db.KanbanCardComments.Include(c => c.Card).ThenInclude(c => c.Column).ThenInclude(col => col.Board).FirstOrDefaultAsync(c => c.Id == commentId);
        if (comment == null) return NotFound();

        if (!await HasEditAccess(comment.Card.Column.Board, userId)) return Forbid();

        // Only the author or board admin can delete
        if (comment.AuthorId != userId)
        {
            var boardAdminId = comment.Card.Column.Board.UserId;
            if (userId != boardAdminId) return Forbid();
        }

        db.Remove(comment);
        await db.SaveChangesAsync();
        return Ok();
    }

    private static readonly string[] DotColors =
    [
        "dot-blue", "dot-orange", "dot-green", "dot-purple",
        "dot-pink", "dot-teal", "dot-amber", "dot-indigo"
    ];

    public async Task<IActionResult> GanttChart(int boardId)
    {
        var userId = userManager.GetUserId(User)!;
        var board = await LoadBoardAsync(boardId);
        if (board == null)
            return NotFound();

        if (!await HasReadAccess(board, userId))
            return Forbid();

        var boardData = BuildBoardData(board, false);

        return this.StackView(new GanttChartViewModel
        {
            Board = board,
            BoardData = boardData
        });
    }

    private BoardData BuildBoardData(KanbanBoard board, bool canEdit)

    {
        var now = DateTime.UtcNow;
        var dotIndex = 0;

        return new BoardData
        {
            Id = board.Id,
            Name = board.Name,
            CanEdit = canEdit,
            Categories = board.Categories.OrderBy(c => c.Order).Select(c => new CategoryData { Id = c.Id, Name = c.Name, Order = c.Order, IsDefault = c.IsDefault }).ToList(),
            Columns = board.Columns
                .OrderBy(c => c.Order)
                .Select(col =>
                {
                    var dotClass = DotColors[dotIndex % DotColors.Length];
                    dotIndex++;

                    return new ColumnData
                    {
                        Id = col.Id,
                        Name = col.Name,
                        Color = dotClass,
                        DotClass = dotClass,
                        Status = col.ColumnStatus.ToString(),
                        Order = col.Order,
                        Cards = col.Cards
                            .OrderBy(c => c.Order)
                            .Select(card => new CardSummary
                            {
                                Id = card.Id,
                                CategoryId = card.CategoryId,
                                CategoryOrder = card.CategoryOrder,
                                Title = card.Title,
                                Priority = card.Priority.ToString(),
                                DueDate = card.DueDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                IsOverdue = card.DueDate.HasValue && card.DueDate.Value < now
                                    && col.ColumnStatus != ColumnStatus.Completed,
                                PlannedStartDate = card.PlannedStartTime?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                                ActualStartDate = card.ActualStartTime?.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
                                ActualEndDate = card.ActualEndTime?.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
                                Assignee = card.AssignedUser != null
                                    ? new UserSummary
                                    {
                                        UserId = card.AssignedUser.Id,
                                        DisplayName = card.AssignedUser.DisplayName,
                                        AvatarUrl = card.AssignedUser.AvatarRelativePath != Entities.User.DefaultAvatarPath
                                            ? $"{storage.RelativePathToInternetUrl(card.AssignedUser.AvatarRelativePath)}?w=56&square=true"
                                            : null
                                    }
                                    : null,
                                Creator = card.CreatorUser != null
                                    ? new UserSummary
                                    {
                                        UserId = card.CreatorUser.Id,
                                        DisplayName = card.CreatorUser.DisplayName,
                                        AvatarUrl = card.CreatorUser.AvatarRelativePath != Entities.User.DefaultAvatarPath
                                            ? $"{storage.RelativePathToInternetUrl(card.CreatorUser.AvatarRelativePath)}?w=56&square=true"
                                            : null
                                    }
                                    : null,
                                CreationTime = card.CreationTime.ToString("yyyy-MM-ddTHH:mmK", CultureInfo.InvariantCulture),
                                Labels = card.CardLabels
                                    .OrderBy(link => link.Label.Name, StringComparer.CurrentCulture)
                                    .Select(link => new LabelSummary
                                    {
                                        Id = link.LabelId,
                                        Name = link.Label.Name,
                                        Color = link.Label.Color
                                    })
                                    .ToList(),
                                CommentCount = 0, // Comments are loaded separately in the detail page
                                IsRecurring = card.RecurrenceInterval.HasValue
                                    && card.RecurrenceUnit != RecurrenceUnit.None,
                                RecurrenceInterval = card.RecurrenceInterval,
                                RecurrenceUnit = (int)card.RecurrenceUnit,
                                Description = card.Description
                            })
                            .ToList()
                    };
                })
                .ToList()
        };
    }

    private Task<KanbanBoard?> LoadBoardAsync(int boardId)
    {
        return db.KanbanBoards
            .Include(b => b.User)
            .Include(b => b.Categories)
            .Include(b => b.Columns.OrderBy(c => c.Order))
                .ThenInclude(c => c.Cards.OrderBy(card => card.Order))
                    .ThenInclude(card => card.CardLabels)
                        .ThenInclude(link => link.Label)
            .Include(b => b.Columns.OrderBy(c => c.Order))
                .ThenInclude(c => c.Cards.OrderBy(card => card.Order))
                    .ThenInclude(card => card.AssignedUser)
            .Include(b => b.Columns.OrderBy(c => c.Order))
                .ThenInclude(c => c.Cards.OrderBy(card => card.Order))
                    .ThenInclude(card => card.CreatorUser)
            .FirstOrDefaultAsync(b => b.Id == boardId);
    }

    private async Task<HashSet<string>> GetAccessibleBoardUserIdsAsync(KanbanBoard board)
    {
        var accessibleUserIds = await db.BoardShares
            .Where(share => share.BoardId == board.Id && share.SharedWithUserId != null)
            .Select(share => share.SharedWithUserId!)
            .ToHashSetAsync();

        var roleIds = await db.BoardShares
            .Where(share => share.BoardId == board.Id && share.SharedWithRoleId != null)
            .Select(share => share.SharedWithRoleId!)
            .ToListAsync();

        var roleUserIds = await db.UserRoles
            .Where(userRole => roleIds.Contains(userRole.RoleId))
            .Select(userRole => userRole.UserId)
            .ToListAsync();
        accessibleUserIds.UnionWith(roleUserIds);

        if (!string.IsNullOrWhiteSpace(board.UserId))
            accessibleUserIds.Add(board.UserId);

        return accessibleUserIds;
    }

    private async Task<bool> CanAssignUserToBoardAsync(KanbanBoard board, string? assignedUserId)
    {
        if (assignedUserId == null) return true;
        if (!await db.Users.AnyAsync(user => user.Id == assignedUserId)) return false;
        return (await GetAccessibleBoardUserIdsAsync(board)).Contains(assignedUserId);
    }

    private async Task<bool> HasReadAccess(KanbanBoard board, string userId)
    {
        if ((await authorizationService.AuthorizeAsync(User, AppPermissionNames.CanManageAnyBoard)).Succeeded) return true;
        if (board.IsPublic) return true;
        if (board.UserId == userId) return true;
        var userRoles = await db.UserRoles
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.RoleId)
            .ToListAsync();
        return await db.BoardShares.AnyAsync(s =>
            s.BoardId == board.Id &&
            (s.SharedWithUserId == userId ||
             (s.SharedWithRoleId != null && userRoles.Contains(s.SharedWithRoleId))));
    }

    private async Task<bool> HasEditAccess(KanbanBoard board, string userId)
    {
        if (board.IsArchived) return false;
        if (board.UserId == userId) return true;
        var userRoles = await db.UserRoles
            .Where(ur => ur.UserId == userId)
            .Select(ur => ur.RoleId)
            .ToListAsync();
        return await db.BoardShares.AnyAsync(s =>
            s.BoardId == board.Id &&
            s.Permission == SharePermission.Editable &&
            (s.SharedWithUserId == userId ||
             (s.SharedWithRoleId != null && userRoles.Contains(s.SharedWithRoleId))));
    }

    private static string? NormalizeAssignedUserId(string? assignedUserId)
    {
        return string.IsNullOrWhiteSpace(assignedUserId) ? null : assignedUserId.Trim();
    }

    private async Task PublishNotificationEventAsync<TNotification>(TNotification notification)
        where TNotification : IEvent
    {
        try
        {
            await mediator.Publish(notification);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to publish notification event {NotificationEvent}", typeof(TNotification).Name);
        }
    }

    private static string? GetUserDisplayName(User? user)
    {
        return user == null ? null : string.IsNullOrWhiteSpace(user.DisplayName)
            ? user.UserName ?? user.Email ?? user.Id
            : user.DisplayName;
    }

    private string? GetUserAvatarUrl(User? user)
    {
        if (user == null || user.AvatarRelativePath == Aiursoft.Kanban.Entities.User.DefaultAvatarPath)
            return null;

        return $"{storage.RelativePathToInternetUrl(user.AvatarRelativePath)}?w=56&square=true";
    }

    private static string GetUserInitial(User? user)
    {
        var displayName = GetUserDisplayName(user);
        return string.IsNullOrWhiteSpace(displayName)
            ? string.Empty
            : displayName.Trim()[0].ToString().ToUpperInvariant();
    }

    /// <summary>
    /// Normalize a DateTime from form POST: if Unspecified, treat as UTC (it's a date-only field).
    /// If already UTC or Local, convert to UTC.
    /// </summary>
    private static DateTime? NormalizeDateTime(DateTime? dt)
    {
        if (dt == null) return null;
        if (dt.Value.Kind == DateTimeKind.Utc) return dt;
        if (dt.Value.Kind == DateTimeKind.Unspecified)
            return DateTime.SpecifyKind(dt.Value, DateTimeKind.Utc);
        return dt.Value.ToUniversalTime();
    }

    private static DateTime AdvanceByRecurrence(DateTime baseline, int interval, RecurrenceUnit unit)
    {
        return unit switch
        {
            RecurrenceUnit.Day => baseline.AddDays(interval),
            RecurrenceUnit.Week => baseline.AddDays(7 * interval),
            RecurrenceUnit.Month => baseline.AddMonths(interval),
            RecurrenceUnit.Year => baseline.AddYears(interval),
            _ => baseline
        };
    }
}
