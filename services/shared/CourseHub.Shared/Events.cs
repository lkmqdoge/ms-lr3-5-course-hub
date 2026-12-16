using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CourseHub.Shared;

// ---------------------------------------------------------------------------
// Контракт сообщений (README, раздел 6):
// { eventId, eventType, schemaVersion, correlationId, occurredAt, payload }
// ---------------------------------------------------------------------------

public sealed record EventEnvelope(
    Guid EventId,
    string EventType,
    int SchemaVersion,
    Guid CorrelationId,
    DateTimeOffset OccurredAt,
    [property: JsonPropertyOrder(6)] JsonElement Payload);

/// <summary>Сообщение брокера: конверт + топик + ключ партиционирования.</summary>
public sealed record BusMessage(string Topic, string Key, EventEnvelope Envelope);

public sealed record OutboxItem(
    string Topic,
    string Key,
    EventEnvelope Envelope,
    DateTimeOffset CreatedAt,
    int Attempts,
    DateTimeOffset? DeliveredAt);

/// <summary>Публикация событий через transactional-outbox-подобный буфер.</summary>
public interface IEventPublisher
{
    Task PublishAsync(string topic, string key, string eventType, object payload,
        Guid? correlationId = null, CancellationToken ct = default);

    /// <summary>Снимок outbox — для тестов и отладки.</summary>
    IReadOnlyList<OutboxItem> Snapshot { get; }
}

/// <summary>
/// In-memory outbox: события сначала попадают сюда, затем фоновый диспетчер
/// отправляет их в брокер (event-bus). Если URL брокера не задан (тесты),
/// событие считается доставленным сразу и остаётся доступным в Snapshot.
/// </summary>
public sealed class OutboxPublisher : IEventPublisher
{
    private readonly ConcurrentDictionary<Guid, OutboxItem> _items = new();
    private readonly string? _busUrl;

    public OutboxPublisher(string? busUrl) => _busUrl = string.IsNullOrWhiteSpace(busUrl) ? null : busUrl.TrimEnd('/');

    public string? BusUrl => _busUrl;

    public async Task PublishAsync(string topic, string key, string eventType, object payload,
        Guid? correlationId = null, CancellationToken ct = default)
    {
        var envelope = new EventEnvelope(
            EventId: Guid.NewGuid(),
            EventType: eventType,
            SchemaVersion: 1,
            CorrelationId: correlationId ?? Guid.NewGuid(),
            OccurredAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToElement(payload));

        var item = new OutboxItem(topic, key, envelope, DateTimeOffset.UtcNow, 0, null);
        _items[item.Envelope.EventId] = item;

        if (_busUrl is null)
        {
            // Режим тестов: без брокера событие сразу "доставлено".
            _items[item.Envelope.EventId] = item with { DeliveredAt = DateTimeOffset.UtcNow };
            return;
        }

        await Task.CompletedTask;
    }

    public IReadOnlyList<OutboxItem> Snapshot => _items.Values.OrderBy(i => i.CreatedAt).ToList();

    /// <summary>Забирает недоставленные события для отправки (вызывает OutboxDispatcher).</summary>
    public List<OutboxItem> TakePending() =>
        _items.Values.Where(i => i.DeliveredAt is null).OrderBy(i => i.CreatedAt).ToList();

    public void MarkDelivered(Guid eventId) =>
        _items.TryGetValue(eventId, out var item);

    public bool TryMarkDelivered(Guid eventId) =>
        _items.TryGetValue(eventId, out var item) &&
        (_items[eventId] = item with { DeliveredAt = DateTimeOffset.UtcNow }) is not null;

    public bool TryMarkFailed(Guid eventId, out OutboxItem? item)
    {
        if (_items.TryGetValue(eventId, out var found))
        {
            _items[eventId] = found with { Attempts = found.Attempts + 1 };
            item = _items[eventId];
            return true;
        }
        item = null;
        return false;
    }
}

/// <summary>Фоновая доставка outbox → брокер с повторными попытками.</summary>
public sealed class OutboxDispatcher(OutboxPublisher publisher, IHttpClientFactory httpFactory, ILogger<OutboxDispatcher> logger)
    : BackgroundService
{
    private const int MaxAttempts = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var http = httpFactory.CreateClient("event-bus");
        http.Timeout = TimeSpan.FromSeconds(5);

        while (!stoppingToken.IsCancellationRequested)
        {
            var pending = publisher.TakePending();
            foreach (var item in pending)
            {
                try
                {
                    var response = await http.PostAsJsonAsync($"{publisher.BusUrl}/publish",
                        new BusMessage(item.Topic, item.Key, item.Envelope), stoppingToken);
                    if (response.IsSuccessStatusCode)
                    {
                        publisher.TryMarkDelivered(item.Envelope.EventId);
                        logger.LogInformation("Outbox: {EventType} → {Topic}/{Key} delivered",
                            item.Envelope.EventType, item.Topic, item.Key);
                    }
                    else
                    {
                        logger.LogWarning("Outbox: брокер вернул {Code} для {EventType}", (int)response.StatusCode, item.Envelope.EventType);
                        publisher.TryMarkFailed(item.Envelope.EventId, out _);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Outbox: не удалось доставить {EventType}", item.Envelope.EventType);
                    publisher.TryMarkFailed(item.Envelope.EventId, out var updated);
                    if (updated is { Attempts: >= MaxAttempts })
                        logger.LogError("Outbox: {EventType} исчерпал {N} попыток, остаётся в outbox (аналог DLQ)",
                            item.Envelope.EventType, MaxAttempts);
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(300), stoppingToken);
        }
    }
}

/// <summary>Идемпотентность подписчиков: каждое событие обрабатывается один раз по eventId.</summary>
public sealed class ConsumedEventRegistry
{
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _seen = new();

    /// <summary>true — событие новое и обработка начата; false — дубль, обработка не нужна.</summary>
    public bool TryBegin(Guid eventId) => _seen.TryAdd(eventId, DateTimeOffset.UtcNow);

    public int Count => _seen.Count;
}

public static class EventsServiceCollectionExtensions
{
    /// <summary>Регистрирует публикацию событий. При заданном EventBus:Url добавляет фоновую доставку в брокер.</summary>
    public static IServiceCollection AddCourseHubEvents(this IServiceCollection services, IConfiguration configuration)
    {
        var busUrl = configuration["EventBus:Url"];
        services.AddHttpClient(); // нужен OutboxDispatcher
        services.AddSingleton(new OutboxPublisher(busUrl));
        services.AddSingleton<IEventPublisher>(sp => sp.GetRequiredService<OutboxPublisher>());
        services.AddSingleton<ConsumedEventRegistry>();
        if (!string.IsNullOrWhiteSpace(busUrl))
            services.AddHostedService<OutboxDispatcher>();
        return services;
    }
}
