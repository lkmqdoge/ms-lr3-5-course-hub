using System.Text.Json;
using System.Text.Json.Serialization;
using CourseHub.Shared;
using Microsoft.Data.Sqlite;

// ============================================================================
// payment-service — платежи и возвраты через (мокируемый) внешний шлюз.
// Хранилище: SQLite (платежи, возвраты, аудит, идемпотентность вебхуков).
// Синхронно: только создание платежа по вызову enrollment (POST /internal/v1/payments).
// Асинхронно: публикует payment.completed / payment.failed / payment.refunded,
// принимает команды payment.cancel.requested / payment.refund.requested.
// Внешний шлюз не поднимаем: его поведение имитирует вебхук и dev-эндпоинт
// /internal/v1/payments/{id}/simulate.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8083");
builder.Services.AddCourseHubEvents(builder.Configuration);

builder.Services.AddCourseHubJson();
var app = builder.Build();

var store = new PaymentStore(builder.Configuration["Payment:DbPath"] ?? "payment.db");
store.EnsureCreated();
var gatewayPublicUrl = builder.Configuration["Payment:GatewayPublicUrl"] ?? "http://localhost:8083/pay";

// ---------------------------------------------------------------------------
// Внутренний API
// ---------------------------------------------------------------------------

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapPost("/internal/v1/payments", async (HttpContext ctx, CancellationToken ct) =>
{
    if (!ctx.Request.Headers.TryGetValue("Idempotency-Key", out var keyHeader) || !Guid.TryParse(keyHeader, out _))
        return ctx.BadRequest("Обязателен заголовок Idempotency-Key (у саги это enrollmentId)");

    CreatePaymentRequest? request;
    try { request = await ctx.Request.ReadFromJsonAsync<CreatePaymentRequest>(ct); }
    catch (JsonException) { return ctx.BadRequest("Некорректный JSON"); }
    if (request is null || request.EnrollmentId is null || request.StudentId is null || request.CourseId is null)
        return ctx.BadRequest("Обязательны enrollmentId, studentId, courseId");
    if (request.Amount is not { } amount || amount <= 0)
        return ctx.BadRequest("Сумма должна быть положительной");
    if (string.IsNullOrWhiteSpace(request.Currency))
        return ctx.BadRequest("Обязательна валюта");

    // Идемпотентность по enrollmentId: повтор при таймауте не создаёт второй платёж.
    var existing = store.GetByEnrollment(request.EnrollmentId.Value);
    if (existing is not null)
        return Results.Json(existing.ToDto(gatewayPublicUrl), statusCode: 201);

    var payment = new PaymentRow(
        Id: Guid.NewGuid(),
        EnrollmentId: request.EnrollmentId.Value,
        StudentId: request.StudentId.Value,
        CourseId: request.CourseId.Value,
        Amount: amount,
        Currency: request.Currency,
        Status: PaymentStatus.PENDING,
        GatewayTransactionId: $"gw-tx-{Guid.NewGuid():N}",
        CreatedAt: DateTimeOffset.UtcNow,
        CompletedAt: null);

    store.Insert(payment);
    store.Audit(payment.Id, "PAYMENT_CREATED", $"amount={amount} {request.Currency}");
    app.Logger.LogInformation("Платёж {PaymentId} создан для зачисления {EnrollmentId}", payment.Id, payment.EnrollmentId);

    return Results.Json(payment.ToDto(gatewayPublicUrl), statusCode: 201);
});

app.MapGet("/internal/v1/payments/{id:guid}", (Guid id, HttpContext ctx) =>
{
    var payment = store.Get(id);
    return payment is null ? ctx.NotFound("Платёж не найден") : Results.Ok(payment.ToDto(gatewayPublicUrl));
});

// ---------------------------------------------------------------------------
// Вебхук шлюза (в реальной системе — callback внешней платёжной системы).
// Дубли идемпотентны по (gatewayTransactionId, operation).
// ---------------------------------------------------------------------------

app.MapPost("/webhooks/payment-gateway", async (HttpContext ctx, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    GatewayWebhook? webhook;
    try { webhook = await ctx.Request.ReadFromJsonAsync<GatewayWebhook>(ct); }
    catch (JsonException) { return ctx.BadRequest("Некорректный JSON"); }
    if (webhook?.GatewayTransactionId is null || webhook.PaymentId is null || webhook.Operation is null || webhook.Status is null)
        return ctx.BadRequest("Обязательны gatewayTransactionId, paymentId, operation, status");

    var payment = store.Get(webhook.PaymentId.Value);
    if (payment is null) return ctx.NotFound("Платёж не найден");

    if (store.TryRegisterWebhook(webhook.GatewayTransactionId, webhook.Operation.Value))
        logger.LogInformation("Дубль вебхука {Tx}/{Op} — игнорируется", webhook.GatewayTransactionId, webhook.Operation);
    else
        await ProcessGatewayResultAsync(payment, webhook.Operation.Value, webhook.Status.Value, logger, events, ct);

    return Results.Ok(new { received = true });
});

// Dev-эндпоинт: имитирует результат оплаты шлюза (вместо реального шлюза).
app.MapPost("/internal/v1/payments/{id:guid}/simulate", async (Guid id, SimulateRequest request, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    var payment = store.Get(id);
    if (payment is null) return Results.NotFound();

    GatewayOperation operation;
    GatewayStatus status;
    switch (request.Result?.ToLowerInvariant())
    {
        case "success":
            operation = GatewayOperation.CHARGE;
            status = GatewayStatus.SUCCEEDED;
            break;
        case "failure":
            operation = GatewayOperation.CHARGE;
            status = GatewayStatus.FAILED;
            break;
        default:
            return Results.BadRequest(new { error = "result должен быть success или failure" });
    }

    await ProcessGatewayResultAsync(payment, operation, status, logger, events, ct);
    return Results.Ok(store.Get(id)!.ToDto(gatewayPublicUrl));
});

// ---------------------------------------------------------------------------
// Команды из enrollment (топик payment_commands)
// ---------------------------------------------------------------------------

app.MapPost("/consume", async (BusMessage message, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    var payload = message.Envelope.Payload;
    switch (message.Envelope.EventType)
    {
        case "payment.cancel.requested":
            {
                var enrollmentId = payload.GetProperty("enrollmentId").GetString();
                var payment = enrollmentId is not null && Guid.TryParse(enrollmentId, out var eid) ? store.GetByEnrollment(eid) : null;
                if (payment is { Status: PaymentStatus.PENDING })
                {
                    store.UpdateStatus(payment.Id, PaymentStatus.CANCELLED);
                    store.Audit(payment.Id, "PAYMENT_CANCELLED", "команда payment.cancel.requested: платёжная сессия закрыта");
                    logger.LogInformation("Платёжная сессия {PaymentId} закрыта (зачисление истекло)", payment.Id);
                }
                break;
            }

        case "payment.refund.requested":
            {
                var enrollmentId = payload.GetProperty("enrollmentId").GetString();
                var payment = enrollmentId is not null && Guid.TryParse(enrollmentId, out var eid) ? store.GetByEnrollment(eid) : null;
                if (payment is null || payment.Status is PaymentStatus.REFUNDED) break;

                var refund = new RefundRow(
                    Id: Guid.NewGuid(),
                    PaymentId: payment.Id,
                    EnrollmentId: payment.EnrollmentId,
                    Amount: payment.Amount,
                    Currency: payment.Currency,
                    Status: RefundStatus.COMPLETED,
                    GatewayTransactionId: $"gw-ref-{Guid.NewGuid():N}",
                    Reason: payload.TryGetProperty("reason", out var reason) ? reason.GetString() : null,
                    CreatedAt: DateTimeOffset.UtcNow,
                    CompletedAt: DateTimeOffset.UtcNow);
                store.InsertRefund(refund);
                store.UpdateStatus(payment.Id, PaymentStatus.REFUNDED);
                store.Audit(payment.Id, "REFUND_COMPLETED", $"refund={refund.Id} reason={refund.Reason}");

                await events.PublishAsync("payments", payment.EnrollmentId.ToString(), "payment.refunded", new
                {
                    refundId = refund.Id,
                    paymentId = payment.Id,
                    enrollmentId = payment.EnrollmentId,
                    amount = refund.Amount,
                    currency = refund.Currency,
                    gatewayTransactionId = refund.GatewayTransactionId,
                    refundedAt = refund.CompletedAt,
                }, payment.EnrollmentId, ct);
                logger.LogInformation("Возврат по {EnrollmentId} выполнен, payment.refunded опубликовано", payment.EnrollmentId);
                break;
            }

        default:
            logger.LogInformation("payment: событие {Type} проигнорировано", message.Envelope.EventType);
            break;
    }

    return Results.Ok(new { handled = true });
});

async Task ProcessGatewayResultAsync(PaymentRow payment, GatewayOperation operation, GatewayStatus status,
    ILogger<Program> logger, IEventPublisher events, CancellationToken ct)
{
    switch (operation)
    {
        case GatewayOperation.CHARGE when status == GatewayStatus.SUCCEEDED:
            if (payment.Status is not (PaymentStatus.PENDING or PaymentStatus.CANCELLED)) break;
            store.UpdateStatus(payment.Id, PaymentStatus.COMPLETED, DateTimeOffset.UtcNow);
            store.Audit(payment.Id, "PAYMENT_COMPLETED", $"tx={payment.GatewayTransactionId}");
            await events.PublishAsync("payments", payment.EnrollmentId.ToString(), "payment.completed", new
            {
                paymentId = payment.Id,
                enrollmentId = payment.EnrollmentId,
                studentId = payment.StudentId,
                courseId = payment.CourseId,
                amount = payment.Amount,
                currency = payment.Currency,
                gatewayTransactionId = payment.GatewayTransactionId,
                completedAt = DateTimeOffset.UtcNow,
            }, payment.EnrollmentId, ct);
            logger.LogInformation("Платёж {PaymentId} завершён, payment.completed опубликовано", payment.Id);
            break;

        case GatewayOperation.CHARGE when status == GatewayStatus.FAILED:
            if (payment.Status != PaymentStatus.PENDING) break;
            store.UpdateStatus(payment.Id, PaymentStatus.FAILED, DateTimeOffset.UtcNow);
            store.Audit(payment.Id, "PAYMENT_FAILED", $"tx={payment.GatewayTransactionId}");
            await events.PublishAsync("payments", payment.EnrollmentId.ToString(), "payment.failed", new
            {
                paymentId = payment.Id,
                enrollmentId = payment.EnrollmentId,
                studentId = payment.StudentId,
                amount = payment.Amount,
                currency = payment.Currency,
                reason = "gateway rejected",
                failedAt = DateTimeOffset.UtcNow,
            }, payment.EnrollmentId, ct);
            logger.LogInformation("Платёж {PaymentId} отклонён, payment.failed опубликовано", payment.Id);
            break;
    }
}

app.Run();

// ---------------------------------------------------------------------------
// Модель, DTO, хранилище (SQLite)
// ---------------------------------------------------------------------------

public enum PaymentStatus { PENDING, COMPLETED, FAILED, CANCELLED, REFUND_PENDING, REFUNDED }
public enum RefundStatus { PENDING, COMPLETED, FAILED }
public enum GatewayOperation { CHARGE, REFUND, CANCEL }
public enum GatewayStatus { SUCCEEDED, FAILED }

public sealed record PaymentRow(
    Guid Id, Guid EnrollmentId, Guid StudentId, Guid CourseId,
    decimal Amount, string Currency, PaymentStatus Status,
    string GatewayTransactionId, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

public sealed record RefundRow(
    Guid Id, Guid PaymentId, Guid EnrollmentId,
    decimal Amount, string Currency, RefundStatus Status,
    string GatewayTransactionId, string? Reason, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

public sealed record CreatePaymentRequest(Guid? EnrollmentId, Guid? StudentId, Guid? CourseId, decimal? Amount, string? Currency);

public sealed record GatewayWebhook(
    [property: JsonPropertyName("gatewayTransactionId")] string? GatewayTransactionId,
    [property: JsonPropertyName("operation")] GatewayOperation? Operation,
    [property: JsonPropertyName("status")] GatewayStatus? Status,
    [property: JsonPropertyName("paymentId")] Guid? PaymentId,
    [property: JsonPropertyName("amount")] decimal? Amount,
    [property: JsonPropertyName("currency")] string? Currency);

public sealed record SimulateRequest(string? Result);

public static class PaymentDtos
{
    public sealed record PaymentDto(
        Guid Id, Guid EnrollmentId, Guid StudentId, Guid CourseId, PaymentStatus Status,
        decimal Amount, string Currency, string PaymentUrl, string GatewayTransactionId,
        DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

    public static PaymentDto ToDto(this PaymentRow p, string gatewayPublicUrl) =>
        new(p.Id, p.EnrollmentId, p.StudentId, p.CourseId, p.Status, p.Amount, p.Currency,
            $"{gatewayPublicUrl}/{p.Id}", p.GatewayTransactionId, p.CreatedAt, p.CompletedAt);
}

public sealed class PaymentStore
{
    private readonly string _connectionString;

    public PaymentStore(string dbPath) =>
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();

    public void EnsureCreated()
    {
        using var connection = Open();
        connection.ExecuteNonQuery("""
            CREATE TABLE IF NOT EXISTS payments (
                id TEXT PRIMARY KEY,
                enrollment_id TEXT NOT NULL UNIQUE,
                student_id TEXT NOT NULL,
                course_id TEXT NOT NULL,
                amount REAL NOT NULL,
                currency TEXT NOT NULL,
                status TEXT NOT NULL,
                gateway_tx TEXT NOT NULL,
                created_at TEXT NOT NULL,
                completed_at TEXT
            );
            CREATE TABLE IF NOT EXISTS refunds (
                id TEXT PRIMARY KEY,
                payment_id TEXT NOT NULL,
                enrollment_id TEXT NOT NULL,
                amount REAL NOT NULL,
                currency TEXT NOT NULL,
                status TEXT NOT NULL,
                gateway_tx TEXT NOT NULL,
                reason TEXT,
                created_at TEXT NOT NULL,
                completed_at TEXT
            );
            CREATE TABLE IF NOT EXISTS audit (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                payment_id TEXT,
                at TEXT NOT NULL,
                event TEXT NOT NULL,
                details TEXT
            );
            CREATE TABLE IF NOT EXISTS processed_webhooks (
                gateway_tx TEXT NOT NULL,
                operation TEXT NOT NULL,
                PRIMARY KEY (gateway_tx, operation)
            );
            """);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public void Insert(PaymentRow p)
    {
        using var connection = Open();
        connection.ExecuteNonQuery("INSERT INTO payments VALUES (@id, @enrollmentId, @studentId, @courseId, @amount, @currency, @status, @tx, @createdAt, @completedAt)",
            new()
            {
                ["@id"] = p.Id.ToString(), ["@enrollmentId"] = p.EnrollmentId.ToString(),
                ["@studentId"] = p.StudentId.ToString(), ["@courseId"] = p.CourseId.ToString(),
                ["@amount"] = p.Amount, ["@currency"] = p.Currency, ["@status"] = p.Status.ToString(),
                ["@tx"] = p.GatewayTransactionId, ["@createdAt"] = p.CreatedAt.ToString("O"),
                ["@completedAt"] = p.CompletedAt?.ToString("O"),
            });
    }

    public PaymentRow? Get(Guid id)
    {
        using var connection = Open();
        using var reader = connection.ExecuteReader("SELECT * FROM payments WHERE id = @id", new() { ["@id"] = id.ToString() });
        return reader.Read() ? MapRow(reader) : null;
    }

    public PaymentRow? GetByEnrollment(Guid enrollmentId)
    {
        using var connection = Open();
        using var reader = connection.ExecuteReader("SELECT * FROM payments WHERE enrollment_id = @e", new() { ["@e"] = enrollmentId.ToString() });
        return reader.Read() ? MapRow(reader) : null;
    }

    public void UpdateStatus(Guid id, PaymentStatus status, DateTimeOffset? completedAt = null)
    {
        using var connection = Open();
        connection.ExecuteNonQuery("UPDATE payments SET status = @s, completed_at = COALESCE(@c, completed_at) WHERE id = @id",
            new() { ["@s"] = status.ToString(), ["@c"] = completedAt?.ToString("O"), ["@id"] = id.ToString() });
    }

    public void InsertRefund(RefundRow r)
    {
        using var connection = Open();
        connection.ExecuteNonQuery("INSERT INTO refunds VALUES (@id, @paymentId, @enrollmentId, @amount, @currency, @status, @tx, @reason, @createdAt, @completedAt)",
            new()
            {
                ["@id"] = r.Id.ToString(), ["@paymentId"] = r.PaymentId.ToString(), ["@enrollmentId"] = r.EnrollmentId.ToString(),
                ["@amount"] = r.Amount, ["@currency"] = r.Currency, ["@status"] = r.Status.ToString(),
                ["@tx"] = r.GatewayTransactionId, ["@reason"] = r.Reason, ["@createdAt"] = r.CreatedAt.ToString("O"),
                ["@completedAt"] = r.CompletedAt?.ToString("O"),
            });
    }

    public void Audit(Guid paymentId, string @event, string details)
    {
        using var connection = Open();
        connection.ExecuteNonQuery("INSERT INTO audit (payment_id, at, event, details) VALUES (@p, @at, @e, @d)",
            new() { ["@p"] = paymentId.ToString(), ["@at"] = DateTimeOffset.UtcNow.ToString("O"), ["@e"] = @event, ["@d"] = details });
    }

    /// <summary>true — вебхук уже был обработан (дубль); false — регистрируем впервые.</summary>
    public bool TryRegisterWebhook(string gatewayTx, GatewayOperation operation)
    {
        using var connection = Open();
        var existing = connection.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM processed_webhooks WHERE gateway_tx = @t AND operation = @o",
            new() { ["@t"] = gatewayTx, ["@o"] = operation.ToString() }) > 0;
        if (existing) return true;
        connection.ExecuteNonQuery("INSERT INTO processed_webhooks (gateway_tx, operation) VALUES (@t, @o)",
            new() { ["@t"] = gatewayTx, ["@o"] = operation.ToString() });
        return false;
    }

    private static PaymentRow MapRow(SqliteDataReader r) => new(
        Guid.Parse(r.GetString(r.GetOrdinal("id"))),
        Guid.Parse(r.GetString(r.GetOrdinal("enrollment_id"))),
        Guid.Parse(r.GetString(r.GetOrdinal("student_id"))),
        Guid.Parse(r.GetString(r.GetOrdinal("course_id"))),
        r.GetDecimal(r.GetOrdinal("amount")),
        r.GetString(r.GetOrdinal("currency")),
        Enum.Parse<PaymentStatus>(r.GetString(r.GetOrdinal("status"))),
        r.GetString(r.GetOrdinal("gateway_tx")),
        DateTimeOffset.Parse(r.GetString(r.GetOrdinal("created_at"))),
        r.IsDBNull(r.GetOrdinal("completed_at")) ? null : DateTimeOffset.Parse(r.GetString(r.GetOrdinal("completed_at"))));
}

public static class SqliteExtensions
{
    public static void ExecuteNonQuery(this SqliteConnection connection, string sql, Dictionary<string, object?>? parameters = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (parameters is not null)
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    public static SqliteDataReader ExecuteReader(this SqliteConnection connection, string sql, Dictionary<string, object?>? parameters = null)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        if (parameters is not null)
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command.ExecuteReader();
    }

    public static long ExecuteScalar<T>(this SqliteConnection connection, string sql, Dictionary<string, object?>? parameters = null)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        if (parameters is not null)
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        var result = command.ExecuteScalar();
        return result is IConvertible convertible ? convertible.ToInt64(null) : 0;
    }
}


namespace CourseHub.Payment
{
    public partial class Program { }
}
