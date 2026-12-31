using System.Collections.Concurrent;
using System.Reflection;

namespace Aiursoft.Kanban.Events;

public interface IEvent;

public interface IEventHandler<in TEvent> where TEvent : IEvent
{
    Task Handle(TEvent notification, CancellationToken cancellationToken);
}

public interface IEventPublisher
{
    Task Publish<TEvent>(TEvent notification, CancellationToken cancellationToken = default)
        where TEvent : IEvent;
}

public sealed class InProcessEventPublisher(IServiceProvider serviceProvider) : IEventPublisher
{
    private static readonly ConcurrentDictionary<Type, Func<IServiceProvider, IEvent, CancellationToken, Task>> Dispatchers = new();

    public Task Publish<TEvent>(TEvent notification, CancellationToken cancellationToken = default)
        where TEvent : IEvent
    {
        ArgumentNullException.ThrowIfNull(notification);

        var runtimeType = notification.GetType();
        if (runtimeType == typeof(TEvent))
        {
            return PublishCore(serviceProvider, notification, cancellationToken);
        }

        var dispatcher = Dispatchers.GetOrAdd(runtimeType, CreateDispatcher);
        return dispatcher(serviceProvider, notification, cancellationToken);
    }

    private static Func<IServiceProvider, IEvent, CancellationToken, Task> CreateDispatcher(Type eventType)
    {
        return (Func<IServiceProvider, IEvent, CancellationToken, Task>)
            typeof(InProcessEventPublisher)
                .GetMethod(nameof(CreateTypedInvoker), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(eventType)
                .Invoke(null, null)!;
    }

    private static Func<IServiceProvider, IEvent, CancellationToken, Task> CreateTypedInvoker<TEvent>()
        where TEvent : IEvent
    {
        return (sp, evt, ct) => PublishCore(sp, (TEvent)evt, ct);
    }

    private static async Task PublishCore<TEvent>(
        IServiceProvider serviceProvider,
        TEvent notification,
        CancellationToken cancellationToken)
        where TEvent : IEvent
    {
        foreach (var handler in serviceProvider.GetServices<IEventHandler<TEvent>>())
        {
            await handler.Handle(notification, cancellationToken);
        }
    }
}

public static class EventBusServiceCollectionExtensions
{
    public static IServiceCollection AddInProcessEvents(this IServiceCollection services, Assembly assembly)
    {
        services.AddScoped<IEventPublisher, InProcessEventPublisher>();

        foreach (var type in assembly.GetTypes())
        {
            if (type is not { IsClass: true, IsAbstract: false, IsGenericTypeDefinition: false })
            {
                continue;
            }

            foreach (var iface in type.GetInterfaces())
            {
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEventHandler<>))
                {
                    services.AddTransient(iface, type);
                }
            }
        }

        return services;
    }
}
