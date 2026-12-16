using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using CourseHub.Shared;

// ============================================================================
// event-bus — in-memory брокер сообщений (мок Kafka).
//
// Сервисы публикуют события через POST /publish { topic, key, envelope }.
// Брокер хранит историю, доставляет события подписчикам по HTTP (webhook-style)
// с повторными попытками и, после исчерпания, кладёт их в DLQ (<топик>.dlq).
// Команды и события различаются только топиком (payment_commands vs payments).
// ============================================================================

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8090");

var subscriptions = new ConcurrentDictionary<string, List<string>>(
    builder.Configuration.GetSection("Subscriptions").Get<Dictionary<string, List<string>>>() ?? new(),
    StringComparer.OrdinalIgnoreCase);

var history = new ConcurrentDictionary<string, List<BusMessage>>(StringComparer.OrdinalIgnoreCase);
var dlq = new ConcurrentQueue<(string DlqTopic, BusMessage Message, string Error)>();
var httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };

builder.Services.AddCourseHubJson();
var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapPost("/publish", async (PublishRequest request) =>
{
    var topic = request.Topic;
    var subscribers = subscriptions.TryGetValue(topic, out var list) ? list.ToList() : new List<string>();

    history.AddOrUpdate(topic, _ => [request.Message], (_, existing) => { existing.Add(request.Message); return existing; });

    if (subscribers.Count == 0)
        return Results.Accepted(value: new { request.Message.Envelope.EventId, topic, delivered = 0, note = "нет подписчиков" });

    foreach (var subscriber in subscribers)
        _ = Task.Run(() => DeliverAsync(topic, subscriber, request.Message));

    return Results.Accepted(value: new { request.Message.Envelope.EventId, topic, delivered = subscribers.Count });
});

app.MapGet("/events", (string? topic) =>
{
    if (topic is not null)
        return history.TryGetValue(topic, out var list) ? Results.Ok(list) : Results.Ok(Array.Empty<BusMessage>());
    return Results.Ok(history.ToDictionary(kv => kv.Key, kv => kv.Value));
});

app.MapGet("/dlq", () => Results.Ok(dlq.Select(x => new
{
    dlqTopic = x.DlqTopic,
    topic = x.Message.Topic,
    key = x.Message.Key,
    eventId = x.Message.Envelope.EventId,
    eventType = x.Message.Envelope.EventType,
    error = x.Error,
}).ToList()));

app.MapPost("/subscriptions", (SubscribeRequest request) =>
{
    var list = subscriptions.GetOrAdd(request.Topic, _ => new List<string>());
    lock (list)
        if (!list.Contains(request.SubscriberUrl, StringComparer.OrdinalIgnoreCase))
            list.Add(request.SubscriberUrl);
    return Results.Ok(new { request.Topic, subscribers = list });
});

app.MapGet("/subscriptions", () => Results.Ok(subscriptions.ToDictionary(kv => kv.Key, kv => kv.Value)));

app.Run();

async Task DeliverAsync(string topic, string subscriberUrl, BusMessage message)
{
    const int maxAttempts = 5;
    for (var attempt = 1; attempt <= maxAttempts; attempt++)
    {
        try
        {
            using var response = await httpClient.PostAsJsonAsync(subscriberUrl, message);
            if (response.IsSuccessStatusCode)
                return;
            Console.WriteLine($"[event-bus] {subscriberUrl} → {(int)response.StatusCode} (попытка {attempt}/{maxAttempts})");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[event-bus] {subscriberUrl} недоступен: {ex.Message} (попытка {attempt}/{maxAttempts})");
        }
        await Task.Delay(TimeSpan.FromMilliseconds(1000 * attempt));
    }

    dlq.Enqueue(($"{topic}.dlq", message, $"подписчик {subscriberUrl} не ответил после {maxAttempts} попыток"));
    Console.WriteLine($"[event-bus] {message.Envelope.EventType} → {topic}.dlq");
}

public sealed record PublishRequest(
    [property: JsonPropertyName("topic")] string Topic,
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("envelope")] EventEnvelope Envelope)
{
    public BusMessage Message => new(Topic, Key, Envelope);
}

public sealed record SubscribeRequest(string Topic, string SubscriberUrl);


namespace CourseHub.EventBus
{
    public partial class Program { }
}
