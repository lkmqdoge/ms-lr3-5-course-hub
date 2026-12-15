using CourseHub.Shared;

// ============================================================================
// notification-service — письма и push-уведомления.
// Хранилище: in-memory история отправок (документы «сообщение»).
// Внешнего API для клиентов нет: сервис только читает события из брокера,
// «отправляет» письма (в реальности — почтовый провайдер) и ведёт историю.
// Его сбой не влияет на покупку и обучение: необработанные сообщения — в DLQ.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8086");
builder.Services.AddCourseHubEvents(builder.Configuration);

builder.Services.AddCourseHubJson();
var app = builder.Build();

var store = new MessageStore();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

// Внутренний эндпоинт для демо: история отправок.
app.MapGet("/internal/v1/messages", () => Results.Ok(store.List()));

app.MapPost("/consume", (BusMessage message, ConsumedEventRegistry seen, ILogger<Program> logger) =>
{
    if (!seen.TryBegin(message.Envelope.EventId))
        return Results.Ok(new { handled = false, reason = "duplicate eventId" });

    var eventType = message.Envelope.EventType;
    var template = eventType switch
    {
        "enrollment.activated" => "WELCOME_TO_COURSE",
        "payment.failed" => "PAYMENT_FAILED",
        "payment.refunded" => "PAYMENT_REFUNDED",
        "course.completed" => "CERTIFICATE_ISSUED",
        "submission.graded" => "SUBMISSION_GRADED",
        _ => null,
    };

    if (template is null)
    {
        logger.LogInformation("notification: событие {Type} не адресовано сервису", eventType);
        return Results.Ok(new { handled = false, reason = "unsupported event" });
    }

    var payload = message.Envelope.Payload;
    var recipientId =
        payload.TryGetProperty("studentId", out var sid) ? sid.GetString() :
        payload.TryGetProperty("enrollmentId", out var eid) ? eid.GetString() : "unknown";

    // «Отправка» через почтового провайдера: в моке — сразу SENT.
    var messageRow = new MessageRow(
        Guid.NewGuid(), message.Envelope.EventId, message.Envelope.CorrelationId,
        Channel: "EMAIL", Template: template, RecipientId: recipientId ?? "unknown",
        Status: "SENT",
        Subject: template switch
        {
            "WELCOME_TO_COURSE" => "Добро пожаловать на курс!",
            "PAYMENT_FAILED" => "Оплата не прошла",
            "PAYMENT_REFUNDED" => "Возврат выполнен",
            "CERTIFICATE_ISSUED" => "Ваш сертификат готов",
            "SUBMISSION_GRADED" => "Работа проверена",
            _ => "CourseHub",
        },
        ProviderMessageId: $"mail-{Guid.NewGuid():N}",
        Attempts: 1, LastError: null,
        CreatedAt: DateTimeOffset.UtcNow, SentAt: DateTimeOffset.UtcNow);

    store.Add(messageRow);
    logger.LogInformation("Письмо {Template} → {RecipientId} отправлено (событие {EventType})",
        template, recipientId, eventType);

    return Results.Ok(new { handled = true });
});

app.Run();

public sealed record MessageRow(
    Guid Id, Guid EventId, Guid CorrelationId, string Channel, string Template, string RecipientId,
    string Status, string Subject, string ProviderMessageId, int Attempts, string? LastError,
    DateTimeOffset CreatedAt, DateTimeOffset? SentAt);

public sealed class MessageStore
{
    private readonly object _lock = new();
    private readonly List<MessageRow> _messages = new();

    public void Add(MessageRow message)
    {
        lock (_lock) _messages.Add(message);
    }

    public List<MessageRow> List()
    {
        lock (_lock) return _messages.ToList();
    }
}


namespace CourseHub.Notification
{
    public partial class Program { }
}
