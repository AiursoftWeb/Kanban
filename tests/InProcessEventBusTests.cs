using Aiursoft.Kanban.Events;
using Aiursoft.Kanban.Notifications.Handlers;
using Aiursoft.Kanban.Services.Auditing;

namespace Aiursoft.Kanban.Tests;

[TestClass]
public class InProcessEventBusTests
{
    private sealed record SampleEvent(string Value) : IEvent;
    private sealed record UnhandledEvent : IEvent;

    private sealed class ScopedTracker
    {
        public Guid ScopeId { get; } = Guid.NewGuid();
        public List<string> Steps { get; } = [];
    }

    private sealed class FirstSampleHandler(ScopedTracker tracker) : IEventHandler<SampleEvent>
    {
        public async Task Handle(SampleEvent notification, CancellationToken cancellationToken)
        {
            tracker.Steps.Add($"first:start:{notification.Value}:{cancellationToken.IsCancellationRequested}");
            await Task.Delay(15, cancellationToken);
            tracker.Steps.Add($"first:end:{tracker.ScopeId}");
        }
    }

    private sealed class SecondSampleHandler(ScopedTracker tracker) : IEventHandler<SampleEvent>
    {
        public Task Handle(SampleEvent notification, CancellationToken cancellationToken)
        {
            tracker.Steps.Add($"second:{notification.Value}:{tracker.ScopeId}");
            return Task.CompletedTask;
        }
    }

    private sealed class ThrowingHandler : IEventHandler<SampleEvent>
    {
        public Task Handle(SampleEvent notification, CancellationToken cancellationToken)
        {
            throw new InvalidOperationException($"boom:{notification.Value}");
        }
    }

    [TestMethod]
    public async Task Publish_InvokesHandlersSequentiallyWithinCurrentScope()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopedTracker>();
        services.AddScoped<IEventPublisher, InProcessEventPublisher>();
        services.AddTransient<IEventHandler<SampleEvent>, FirstSampleHandler>();
        services.AddTransient<IEventHandler<SampleEvent>, SecondSampleHandler>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        Guid firstScopeId;
        await using (var scope1 = provider.CreateAsyncScope())
        {
            var tracker = scope1.ServiceProvider.GetRequiredService<ScopedTracker>();
            firstScopeId = tracker.ScopeId;
            var publisher = scope1.ServiceProvider.GetRequiredService<IEventPublisher>();

            await publisher.Publish(new SampleEvent("hello"));

            CollectionAssert.AreEqual(
                new[]
                {
                    "first:start:hello:False",
                    $"first:end:{firstScopeId}",
                    $"second:hello:{firstScopeId}"
                },
                tracker.Steps);
        }

        await using (var scope2 = provider.CreateAsyncScope())
        {
            var tracker = scope2.ServiceProvider.GetRequiredService<ScopedTracker>();
            Assert.AreNotEqual(firstScopeId, tracker.ScopeId);
            var publisher = scope2.ServiceProvider.GetRequiredService<IEventPublisher>();

            await publisher.Publish(new SampleEvent("world"));

            CollectionAssert.AreEqual(
                new[]
                {
                    "first:start:world:False",
                    $"first:end:{tracker.ScopeId}",
                    $"second:world:{tracker.ScopeId}"
                },
                tracker.Steps);
        }
    }

    [TestMethod]
    public async Task Publish_PolymorphicInterfaceCall_DispatchesToConcreteHandlers()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopedTracker>();
        services.AddScoped<IEventPublisher, InProcessEventPublisher>();
        services.AddTransient<IEventHandler<SampleEvent>, SecondSampleHandler>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var tracker = scope.ServiceProvider.GetRequiredService<ScopedTracker>();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        IEvent boxedEvent = new SampleEvent("poly");
        await publisher.Publish(boxedEvent);

        CollectionAssert.AreEqual(new[] { $"second:poly:{tracker.ScopeId}" }, tracker.Steps);
    }

    [TestMethod]
    public async Task Publish_PropagatesExceptionsDirectlyWithoutTargetInvocationWrapper()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopedTracker>();
        services.AddScoped<IEventPublisher, InProcessEventPublisher>();
        services.AddTransient<IEventHandler<SampleEvent>, ThrowingHandler>();
        services.AddTransient<IEventHandler<SampleEvent>, SecondSampleHandler>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var tracker = scope.ServiceProvider.GetRequiredService<ScopedTracker>();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        var concreteEx = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => publisher.Publish(new SampleEvent("direct")));
        Assert.AreEqual("boom:direct", concreteEx.Message);
        Assert.IsEmpty(tracker.Steps);

        IEvent boxedEvent = new SampleEvent("boxed");
        var polyEx = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
            () => publisher.Publish(boxedEvent));
        Assert.AreEqual("boom:boxed", polyEx.Message);
        Assert.IsEmpty(tracker.Steps);
    }

    [TestMethod]
    public async Task Publish_ForwardsCancellationToken()
    {
        var services = new ServiceCollection();
        services.AddScoped<ScopedTracker>();
        services.AddScoped<IEventPublisher, InProcessEventPublisher>();
        services.AddTransient<IEventHandler<SampleEvent>, FirstSampleHandler>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsExactlyAsync<TaskCanceledException>(
            () => publisher.Publish(new SampleEvent("cancel"), cts.Token));
    }

    [TestMethod]
    public async Task Publish_NullNotification_ThrowsArgumentNullException()
    {
        var services = new ServiceCollection();
        services.AddScoped<IEventPublisher, InProcessEventPublisher>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        await Assert.ThrowsExactlyAsync<ArgumentNullException>(
            () => publisher.Publish<SampleEvent>(null!));
    }

    [TestMethod]
    public async Task Publish_UnhandledEvent_CompletesWithoutError()
    {
        var services = new ServiceCollection();
        services.AddScoped<IEventPublisher, InProcessEventPublisher>();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using var scope = provider.CreateAsyncScope();
        var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

        await publisher.Publish(new UnhandledEvent());
    }

    [TestMethod]
    public void AddInProcessEvents_RegistersAllKanbanHandlers()
    {
        var services = new ServiceCollection();
        services.AddInProcessEvents(typeof(Startup).Assembly);

        var publisherDescriptor = services.Single(d => d.ServiceType == typeof(IEventPublisher));
        Assert.AreEqual(ServiceLifetime.Scoped, publisherDescriptor.Lifetime);
        Assert.AreEqual(typeof(InProcessEventPublisher), publisherDescriptor.ImplementationType);

        var cardUpdatedHandlers = services
            .Where(d => d.ServiceType == typeof(IEventHandler<CardUpdatedEvent>))
            .Select(d => d.ImplementationType)
            .ToArray();
        CollectionAssert.Contains(cardUpdatedHandlers, typeof(AuditEventHandlers));
        CollectionAssert.Contains(cardUpdatedHandlers, typeof(CardUpdatedHandler));

        var cardMentionHandlers = services
            .Where(d => d.ServiceType == typeof(IEventHandler<CardMentionEvent>))
            .Select(d => d.ImplementationType)
            .ToArray();
        CollectionAssert.Contains(cardMentionHandlers, typeof(MentionedHandler));

        var auditRegistrations = services
            .Count(d => d.ImplementationType == typeof(AuditEventHandlers));
        Assert.AreEqual(25, auditRegistrations);
    }
}
