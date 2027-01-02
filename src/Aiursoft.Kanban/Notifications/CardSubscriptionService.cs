using Aiursoft.Kanban.Entities;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.Kanban.Notifications;

public static class CardSubscriptionService
{
    public static async Task SubscribeAsync(
        TemplateDbContext db, int cardId, IEnumerable<string?> userIds, CancellationToken ct = default)
    {
        var requestedIds = userIds
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .Distinct()
            .ToList();
        if (requestedIds.Count == 0) return;

        var existingIds = await db.KanbanCardSubscriptions
            .Where(s => s.CardId == cardId && requestedIds.Contains(s.UserId))
            .Select(s => s.UserId)
            .ToListAsync(ct);

        db.KanbanCardSubscriptions.AddRange(requestedIds
            .Except(existingIds)
            .Select(userId => new KanbanCardSubscription { CardId = cardId, UserId = userId }));
    }

    public static async Task<HashSet<string>> GetNotificationRecipientsAsync(
        TemplateDbContext db, int cardId, int boardId, string actorUserId, CancellationToken ct)
    {
        var subscriberIds = await db.KanbanCardSubscriptions
            .Where(s => s.CardId == cardId && s.UserId != actorUserId)
            .Select(s => s.UserId)
            .ToListAsync(ct);
        return await NotificationRecipientFilter.KeepUsersWithBoardReadAccess(db, boardId, subscriberIds, ct);
    }

    public static async Task RemoveSubscriptionsWithoutBoardAccessAsync(
        TemplateDbContext db, int boardId, CancellationToken ct = default)
    {
        var subscriptions = await db.KanbanCardSubscriptions
            .Where(subscription => subscription.Card.Column.BoardId == boardId)
            .ToListAsync(ct);
        if (subscriptions.Count > 0)
        {
            var allowedSubscriberIds = await NotificationRecipientFilter.KeepUsersWithBoardReadAccess(
                db, boardId, subscriptions.Select(subscription => subscription.UserId), ct);
            db.KanbanCardSubscriptions.RemoveRange(
                subscriptions.Where(subscription => !allowedSubscriberIds.Contains(subscription.UserId)));
        }

        await UnassignCardsWithoutBoardAccessAsync(db, boardId, ct);
    }

    public static async Task UnassignCardsWithoutBoardAccessAsync(
        TemplateDbContext db, int boardId, CancellationToken ct = default)
    {
        var assignedCards = await db.KanbanCards
            .Where(card => card.Column.BoardId == boardId && card.AssignedUserId != null)
            .ToListAsync(ct);
        if (assignedCards.Count == 0) return;

        var allowedAssigneeIds = await NotificationRecipientFilter.KeepUsersWithBoardReadAccess(
            db, boardId, assignedCards.Select(card => card.AssignedUserId!), ct);
        foreach (var card in assignedCards.Where(card => !allowedAssigneeIds.Contains(card.AssignedUserId!)))
        {
            card.AssignedUserId = null;
        }
    }

    public static async Task RemoveUserSubscriptionsWithoutBoardAccessAsync(
        TemplateDbContext db, string userId, CancellationToken ct = default)
    {
        var subscriptionBoardIds = await db.KanbanCardSubscriptions
            .Where(subscription => subscription.UserId == userId)
            .Select(subscription => subscription.Card.Column.BoardId)
            .Distinct()
            .ToListAsync(ct);

        var assignedBoardIds = await db.KanbanCards
            .Where(card => card.AssignedUserId == userId)
            .Select(card => card.Column.BoardId)
            .Distinct()
            .ToListAsync(ct);

        foreach (var boardId in subscriptionBoardIds.Union(assignedBoardIds))
        {
            var allowedUserIds = await NotificationRecipientFilter.KeepUsersWithBoardReadAccess(
                db, boardId, new[] { userId }, ct);
            if (allowedUserIds.Contains(userId)) continue;

            var subscriptions = await db.KanbanCardSubscriptions
                .Where(subscription => subscription.UserId == userId &&
                                       subscription.Card.Column.BoardId == boardId)
                .ToListAsync(ct);
            db.KanbanCardSubscriptions.RemoveRange(subscriptions);

            var assignedCards = await db.KanbanCards
                .Where(card => card.AssignedUserId == userId &&
                               card.Column.BoardId == boardId)
                .ToListAsync(ct);
            foreach (var card in assignedCards)
            {
                card.AssignedUserId = null;
            }
        }
    }
}
