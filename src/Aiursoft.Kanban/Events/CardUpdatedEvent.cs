namespace Aiursoft.Kanban.Events;

public record CardUpdatedEvent(
    int CardId,
    string ActorUserId,
    IReadOnlyList<string> ChangedFields,
    CardActualTimeChange? ActualTimeChange = null
) : IEvent;

public record CardActualTimeChange(
    DateTime? OldStartTime,
    DateTime? OldEndTime,
    DateTime? NewStartTime,
    DateTime? NewEndTime);
