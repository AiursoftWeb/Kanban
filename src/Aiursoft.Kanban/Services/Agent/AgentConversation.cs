using System.Text;
using System.Threading.Channels;

namespace Aiursoft.Kanban.Services.Agent;

// ReSharper disable NotAccessedPositionalProperty.Global
public sealed record AgentStreamEvent(string Kind, string? Text = null, bool Reset = false);

public sealed record AgentConversationSubscription(
    ChannelReader<AgentStreamEvent> Reader,
    IDisposable Lease);
// ReSharper restore NotAccessedPositionalProperty.Global

public class AgentConversation
{
    private readonly CancellationTokenSource _cancellation = new();
    private int _cancelled;
    private readonly object _streamSync = new();
    private readonly HashSet<Channel<AgentStreamEvent>> _subscribers = [];
    internal CancellationToken CancellationToken { get; }

    public AgentConversation() => CancellationToken = _cancellation.Token;

    internal void Cancel()
    {
        if (Interlocked.Exchange(ref _cancelled, 1) != 0) return;
        CompleteSubscribers();
        try
        {
            _cancellation.Cancel();
        }
        finally
        {
            _cancellation.Dispose();
        }
    }

    public Guid Id { get; init; } = Guid.NewGuid();
    public string UserId { get; init; } = string.Empty;
    public int BoardId { get; init; }
    public AgentState State { get; set; } = AgentState.Thinking;
    public List<ToolMessagesItem> Messages { get; set; } = [];
    public List<Guid> PendingAdviceIds { get; set; } = [];
    public DateTime LastActivity { get; set; } = DateTime.UtcNow;
    public string? ErrorMessage { get; set; }
    public int LoopCount { get; set; }
    public int StreamVersion { get; private set; }
    public StringBuilder StreamingText { get; } = new();

    public string? GetStreamingTextSnapshot()
    {
        lock (_streamSync)
        {
            return StreamingText.Length > 0 ? StreamingText.ToString() : null;
        }
    }

    public AgentConversationSubscription Subscribe()
    {
        lock (_streamSync)
        {
            var channel = Channel.CreateBounded<AgentStreamEvent>(new BoundedChannelOptions(256)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            _subscribers.Add(channel);
            if (State != AgentState.Thinking)
            {
                channel.Writer.TryComplete();
            }

            return new AgentConversationSubscription(
                channel.Reader,
                new SubscriptionLease(_streamSync, _subscribers, channel));
        }
    }

    public void PublishTextDelta(string delta, bool reset)
    {
        if (string.IsNullOrEmpty(delta) && !reset) return;
        lock (_streamSync)
        {
            if (State != AgentState.Thinking) return;
            if (reset)
            {
                StreamingText.Clear();
            }

            if (!string.IsNullOrEmpty(delta) && StreamingText.Length < 24_000)
            {
                var remaining = 24_000 - StreamingText.Length;
                StreamingText.Append(delta.Length <= remaining ? delta : delta[..remaining]);
            }

            BroadcastLocked(new AgentStreamEvent("delta", string.IsNullOrEmpty(delta) ? null : delta, reset));
        }
    }

    public void NotifySnapshot(bool clearStreamingText = false, bool completeSubscribers = false)
    {
        lock (_streamSync)
        {
            if (clearStreamingText)
            {
                StreamingText.Clear();
            }

            StreamVersion++;
            BroadcastLocked(new AgentStreamEvent("snapshot"));
            if (completeSubscribers)
            {
                foreach (var sub in _subscribers)
                {
                    sub.Writer.TryComplete();
                }
            }
        }
    }

    public void CompleteSubscribers()
    {
        lock (_streamSync)
        {
            StreamingText.Clear();
            foreach (var sub in _subscribers)
            {
                sub.Writer.TryComplete();
            }
        }
    }

    private void BroadcastLocked(AgentStreamEvent ev)
    {
        foreach (var sub in _subscribers)
        {
            sub.Writer.TryWrite(ev);
        }
    }

    private sealed class SubscriptionLease(
        object sync,
        HashSet<Channel<AgentStreamEvent>> subscribers,
        Channel<AgentStreamEvent> channel) : IDisposable
    {
        public void Dispose()
        {
            lock (sync)
            {
                subscribers.Remove(channel);
            }

            channel.Writer.TryComplete();
        }
    }
}

public enum AgentState
{
    Thinking,
    AwaitingApproval,
    Completed,
    Error
}
