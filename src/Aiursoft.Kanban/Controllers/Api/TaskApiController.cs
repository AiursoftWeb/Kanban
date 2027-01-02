using Aiursoft.AiurProtocol.Models;
using Aiursoft.AiurProtocol.Server;
using Aiursoft.AiurProtocol.Server.Attributes;
using Aiursoft.Kanban.Authorization;
using Aiursoft.Kanban.Entities;
using Aiursoft.Kanban.SDK.Models;
using Aiursoft.Kanban.Services.Access;
using Aiursoft.Kanban.Services.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Controllers.Api;

[Route("api/v1/tasks")]
[Authorize(AuthenticationSchemes = LocalApiAuthenticationDefaults.ApiSchemes)]
[ApiExceptionHandler(PassthroughRemoteErrors = true, PassthroughAiurServerException = true)]
[ApiModelStateChecker]
public sealed class TaskApiController(
    TemplateDbContext db,
    UserManager<User> userManager,
    IAuthorizationService authorizationService) : ControllerBase
{
    [HttpGet("mine")]
    public async Task<IActionResult> Mine(
        [FromQuery] string? targetUserId = null,
        [FromQuery] string status = "incomplete",
        [FromQuery] string? labelIds = null,
        [FromQuery] string labelMode = "any",
        [FromQuery] string sort = "planned-end-desc")
    {
        var currentUserId = CurrentUserId();
        var queryUserId = string.IsNullOrWhiteSpace(targetUserId) ? currentUserId : targetUserId.Trim();
        var canViewAnyUserTasks = (await authorizationService.AuthorizeAsync(
            User,
            AppPermissionNames.CanViewAnyUserTasks)).Succeeded;
        if (queryUserId != currentUserId && !canViewAnyUserTasks)
        {
            return this.Protocol(Code.Unauthorized, "You cannot view another user's tasks.");
        }

        var targetUser = await userManager.FindByIdAsync(queryUserId);
        if (targetUser == null)
        {
            return this.Protocol(Code.NotFound, "Target user not found.");
        }

        var normalizedStatus = NormalizeStatus(status);
        var normalizedLabelMode = NormalizeLabelMode(labelMode);
        var normalizedSort = NormalizeSort(sort);
        var selectedLabelIds = ParseLabelIds(labelIds);
        var readableBoardIds = await KanbanAccessService.GetReadableBoardIdsAsync(db, queryUserId);
        var cardsQuery = db.KanbanCards
            .Include(card => card.CardLabels)
                .ThenInclude(link => link.Label)
            .Include(card => card.Column)
                .ThenInclude(column => column.Board)
            .Include(card => card.AssignedUser)
            .Where(card => card.AssignedUserId == queryUserId && readableBoardIds.Contains(card.Column.BoardId));

        cardsQuery = normalizedStatus switch
        {
            "not-started" => cardsQuery.Where(card => card.Column.ColumnStatus == ColumnStatus.NotStarted),
            "in-progress" => cardsQuery.Where(card => card.Column.ColumnStatus == ColumnStatus.InProgress),
            "completed" => cardsQuery.Where(card => card.Column.ColumnStatus == ColumnStatus.Completed),
            "all" => cardsQuery,
            _ => cardsQuery.Where(card =>
                card.Column.ColumnStatus == ColumnStatus.NotStarted ||
                card.Column.ColumnStatus == ColumnStatus.InProgress)
        };

        var statusFilteredCards = await cardsQuery.ToListAsync();
        var availableLabels = statusFilteredCards
            .SelectMany(card => card.CardLabels)
            .GroupBy(link => link.LabelId)
            .Select(group => new TaskLabelFilterDto
            {
                Id = group.Key,
                Name = group.First().Label.Name,
                Color = group.First().Label.Color,
                UsageCount = group.Count()
            })
            .OrderByDescending(label => label.UsageCount)
            .ThenBy(label => label.Name, StringComparer.CurrentCulture)
            .ToList();

        IEnumerable<KanbanCard> filteredCards = statusFilteredCards;
        if (selectedLabelIds.Count > 0)
        {
            filteredCards = normalizedLabelMode == "all"
                ? filteredCards.Where(card => selectedLabelIds.All(
                    labelId => card.CardLabels.Any(link => link.LabelId == labelId)))
                : filteredCards.Where(card => card.CardLabels.Any(
                    link => selectedLabelIds.Contains(link.LabelId)));
        }

        var availableUsers = canViewAnyUserTasks
            ? (await db.Users
                .OrderBy(user => user.DisplayName)
                .ThenBy(user => user.UserName)
                .ToListAsync())
                .Select(MobileApiMapper.ToUserDto)
                .ToList()
            : [MobileApiMapper.ToUserDto(targetUser)];

        return this.Protocol(new MyTasksResponse
        {
            Code = Code.ResultShown,
            Message = "Assigned tasks.",
            Cards = ApplySort(filteredCards, normalizedSort).Select(MobileApiMapper.ToTaskDto).ToList(),
            TargetUser = MobileApiMapper.ToUserDto(targetUser),
            IsViewingOtherUser = queryUserId != currentUserId,
            CanViewAnyUserTasks = canViewAnyUserTasks,
            AvailableUsers = availableUsers,
            AvailableLabels = availableLabels,
            SelectedLabelIds = selectedLabelIds.Order().ToList(),
            SelectedStatus = normalizedStatus,
            SelectedLabelMode = normalizedLabelMode,
            SelectedSort = normalizedSort
        });
    }

    private string CurrentUserId() => userManager.GetUserId(User)
        ?? throw new InvalidOperationException("The authenticated token is not linked to a local user.");

    private static string NormalizeStatus(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "all" => "all",
        "completed" => "completed",
        "in-progress" => "in-progress",
        "not-started" => "not-started",
        _ => "incomplete"
    };

    private static string NormalizeLabelMode(string? labelMode) =>
        labelMode?.Trim().ToLowerInvariant() == "all" ? "all" : "any";

    private static string NormalizeSort(string? sort) => sort?.Trim().ToLowerInvariant() switch
    {
        "planned-start-asc" => "planned-start-asc",
        "planned-start-desc" => "planned-start-desc",
        "planned-end-asc" => "planned-end-asc",
        "planned-end-desc" => "planned-end-desc",
        "due-date-asc" => "planned-end-asc",
        "due-date-desc" => "planned-end-desc",
        "actual-start-asc" => "actual-start-asc",
        "actual-start-desc" => "actual-start-desc",
        "actual-end-asc" => "actual-end-asc",
        "actual-end-desc" => "actual-end-desc",
        "priority-asc" => "priority-asc",
        "priority-desc" => "priority-desc",
        "creation-desc" => "creation-desc",
        "creation-asc" => "creation-asc",
        "title-asc" => "title-asc",
        "title-desc" => "title-desc",
        _ => "planned-end-desc"
    };

    private static HashSet<int> ParseLabelIds(string? labelIds)
    {
        if (string.IsNullOrWhiteSpace(labelIds))
        {
            return [];
        }

        return labelIds
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => int.TryParse(id, out var parsedId) ? parsedId : (int?)null)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .ToHashSet();
    }

    private static List<KanbanCard> ApplySort(IEnumerable<KanbanCard> cards, string sort)
    {
        var now = DateTime.UtcNow;
        return sort switch
        {
            "planned-start-asc" => cards
                .OrderBy(card => card.PlannedStartTime == null ? 1 : 0)
                .ThenBy(card => card.PlannedStartTime)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "planned-start-desc" => cards
                .OrderBy(card => card.PlannedStartTime == null ? 1 : 0)
                .ThenByDescending(card => card.PlannedStartTime)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "planned-end-asc" => cards
                .OrderBy(card => card.DueDate == null ? 1 : 0)
                .ThenBy(card => card.DueDate)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "priority-asc" => cards
                .OrderByDescending(card => card.Priority)
                .ThenBy(card => card.DueDate == null ? 1 : 0)
                .ThenBy(card => card.DueDate)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "priority-desc" => cards
                .OrderBy(card => card.Priority)
                .ThenBy(card => card.DueDate == null ? 1 : 0)
                .ThenBy(card => card.DueDate)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "actual-start-desc" => cards
                .OrderBy(card => card.ActualStartTime == null ? 1 : 0)
                .ThenByDescending(card => card.ActualStartTime)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "actual-start-asc" => cards
                .OrderBy(card => card.ActualStartTime == null ? 1 : 0)
                .ThenBy(card => card.ActualStartTime)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "actual-end-asc" => cards
                .OrderBy(card => card.ActualEndTime == null ? 1 : 0)
                .ThenBy(card => card.ActualEndTime)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "actual-end-desc" => cards
                .OrderBy(card => card.ActualEndTime == null ? 1 : 0)
                .ThenByDescending(card => card.ActualEndTime)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "creation-desc" => cards
                .OrderByDescending(card => card.CreationTime)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "creation-asc" => cards
                .OrderBy(card => card.CreationTime)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList(),
            "title-asc" => cards
                .OrderBy(card => card.Title, StringComparer.CurrentCulture)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.DueDate == null ? 1 : 0)
                .ThenBy(card => card.DueDate)
                .ToList(),
            "title-desc" => cards
                .OrderByDescending(card => card.Title, StringComparer.CurrentCulture)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.DueDate == null ? 1 : 0)
                .ThenBy(card => card.DueDate)
                .ToList(),
            _ => cards
                .OrderBy(card => card.DueDate == null ? 1 : 0)
                .ThenBy(card => card.DueDate.HasValue && card.DueDate.Value < now ? 0 : 1)
                .ThenBy(card => card.DueDate)
                .ThenBy(card => card.Priority)
                .ThenBy(card => card.Title, StringComparer.CurrentCulture)
                .ToList()
        };
    }
}
