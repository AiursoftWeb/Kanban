using Aiursoft.Kanban.Entities;
namespace Aiursoft.Kanban.Events;

public record CardPriorityUpdatedEvent(
    int CardId,
    string ActorUserId,
    Priority OldPriority,
    Priority NewPriority
) : IEvent;
