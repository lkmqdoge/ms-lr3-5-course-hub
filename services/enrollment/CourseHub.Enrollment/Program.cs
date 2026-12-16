using System.Text.Json;
using System.Text.Json.Serialization;
using CourseHub.Shared;
using Microsoft.Data.Sqlite;

// ============================================================================
// enrollment-service — покупка курса, оркестратор саги покупки и возврата.
// Хранилище: SQLite (собственная БД сервиса). Идемпотентность создания —
// Idempotency-Key; таймаут неоплаченного зачисления — 30 минут (настраивается
// для демо); окно возврата — 14 дней. Синхронные вызовы: catalog (проверка
// публикации и цены), payment (создание платежа). Асинхронные: подписка на
// payments, публикация enrollment.activated / enrollment.revoked и команд
// payment.refund.requested / payment.cancel.requested.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8082");
builder.Services.AddCourseHubJson();
builder.Services.AddHttpClient();
builder.Services.AddCourseHubEvents(builder.Configuration);

// Таймаут 2 с на синхронные вызовы (README 5.5).
builder.Services.AddHttpClient("catalog", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Catalog:Url"] ?? "http://localhost:8081");
    c.Timeout = TimeSpan.FromSeconds(2);
});
builder.Services.AddHttpClient("payment", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Payment:Url"] ?? "http://localhost:8083");
    c.Timeout = TimeSpan.FromSeconds(2);
});

var pendingTtl = TimeSpan.FromSeconds(builder.Configuration.GetValue("Enrollment:PendingTtlSeconds", 30 * 60));
var refundWindow = TimeSpan.FromDays(builder.Configuration.GetValue("Enrollment:RefundWindowDays", 14));

var store = new EnrollmentStore(builder.Configuration["Enrollment:DbPath"] ?? "enrollment.db");
store.EnsureCreated();

var app = builder.Build();

// ---------------------------------------------------------------------------
// Публичный API
// ---------------------------------------------------------------------------

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/v1/enrollments", (HttpContext ctx) =>
{
    if (ctx.GetUserId() is not { } studentId) return ctx.Unauthorized("Требуется заголовок X-User-Id (мок JWT из Keycloak)");
    var items = store.ListByStudent(studentId).Select(e => e.ToDto()).ToList();
    return Results.Ok(new EnrollmentDtos.EnrollmentPage(items, 0, items.Count, items.Count));
});

app.MapGet("/api/v1/enrollments/{id:guid}", (Guid id, HttpContext ctx) =>
{
    if (ctx.GetUserId() is not { } studentId) return ctx.Unauthorized("Требуется заголовок X-User-Id");
    var enrollment = store.Get(id);
    if (enrollment is null || enrollment.StudentId != studentId)
        return ctx.NotFound("Зачисление не найдено");
    return Results.Ok(enrollment.ToDto());
});

app.MapPost("/api/v1/enrollments", async (HttpContext ctx, IHttpClientFactory http, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    if (ctx.GetUserId() is not { } studentId) return ctx.Unauthorized("Требуется заголовок X-User-Id");
    // Контракт payment требует studentId в формате uuid (sub из JWT) — проверяем сразу,
    // чтобы не валить сагу на шаге создания платежа из-за некорректной идентичности.
    if (!Guid.TryParse(studentId, out _))
        return ctx.BadRequest("X-User-Id должен быть UUID пользователя (sub из JWT)");

    if (!ctx.Request.Headers.TryGetValue("Idempotency-Key", out var keyHeader) ||
        !Guid.TryParse(keyHeader, out var idempotencyKey))
        return ctx.BadRequest("Обязателен заголовок Idempotency-Key (uuid)");

    CreateEnrollmentRequest? request;
    try { request = await ctx.Request.ReadFromJsonAsync<CreateEnrollmentRequest>(ct); }
    catch (JsonException) { return ctx.BadRequest("Некорректный JSON"); }
    if (request?.CourseId is null) return ctx.BadRequest("Обязателен courseId");

    // Идемпотентность: повтор с тем же ключом возвращает сохранённый ответ.
    if (store.GetIdempotentResponse(idempotencyKey) is { } stored)
        return Results.Json(JsonDocument.Parse(stored.Body).RootElement.Clone(), statusCode: stored.StatusCode);

    // Повторная покупка уже купленного курса.
    var existing = store.FindByStudentAndCourse(studentId, request.CourseId.ToString());
    if (existing is { Status: not (EnrollmentStatus.PENDING_PAYMENT or EnrollmentStatus.CANCELLED
                      or EnrollmentStatus.EXPIRED or EnrollmentStatus.REFUNDED) })
        return ctx.Conflict("Курс уже куплен");

    // Синхронный шаг 1: catalog — проверить публикацию и цену (таймаут 2 с, 1 retry, затем 503).
    CourseSnapshotDto? snapshot;
    var catalogClient = http.CreateClient("catalog");
    try
    {
        snapshot = await FetchCatalogAsync(catalogClient, request.CourseId.Value, ct)
                   ?? await FetchCatalogAsync(catalogClient, request.CourseId.Value, ct);
        if (snapshot is null)
            return ctx.NotFound("Курс не найден или не опубликован");
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "catalog недоступен при создании зачисления");
        return ctx.ServiceUnavailable("Catalog недоступен: таймаут 2 с, повторная попытка не удалась. Зачисление не создано.");
    }

    // Если неоплаченное зачисление уже есть — возвращаем его (не плодим дубли).
    if (existing is { Status: EnrollmentStatus.PENDING_PAYMENT } pending)
        return Results.Json(pending.ToDto(), statusCode: 201);

    var correlationId = Guid.NewGuid();
    var enrollment = new EnrollmentRow(
        Id: Guid.NewGuid(),
        CourseId: request.CourseId.Value,
        StudentId: studentId,
        Status: EnrollmentStatus.PENDING_PAYMENT,
        Price: snapshot.Price,
        Currency: snapshot.Currency,
        PaymentId: null,
        PaymentUrl: null,
        CorrelationId: correlationId,
        CreatedAt: DateTimeOffset.UtcNow,
        ExpiresAt: DateTimeOffset.UtcNow + pendingTtl,
        ActivatedAt: null);

    // Синхронный шаг 2: payment — создать платёж, получить ссылку.
    // При сбое зачисление остаётся PENDING_PAYMENT: повтор с Idempotency-Key =
    // enrollmentId не создаст второй платёж, а фоновая задача истечения его закроет.
    string? paymentUrl = null;
    Guid? paymentId = null;
    try
    {
        var paymentClient = http.CreateClient("payment");
        // Идемпотентность создания платежа: ключ = enrollmentId (контракт payment-service).
        using var paymentRequest = new HttpRequestMessage(HttpMethod.Post, "/internal/v1/payments")
        {
            Content = JsonContent.Create(new
            {
                enrollmentId = enrollment.Id,
                studentId,
                courseId = enrollment.CourseId,
                amount = enrollment.Price,
                currency = enrollment.Currency,
            }),
        };
        paymentRequest.Headers.Add("Idempotency-Key", enrollment.Id.ToString());
        var response = await paymentClient.SendAsync(paymentRequest, ctx.RequestAborted);

        if (response.IsSuccessStatusCode)
        {
            var payment = await response.Content.ReadFromJsonAsync<PaymentCreatedDto>(ctx.RequestAborted);
            paymentUrl = payment?.PaymentUrl;
            paymentId = payment?.Id;
        }
        else
        {
            logger.LogWarning("payment вернул {Code} для зачисления {EnrollmentId}", (int)response.StatusCode, enrollment.Id);
        }
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "payment недоступен при создании зачисления {EnrollmentId}", enrollment.Id);
    }

    enrollment = enrollment with { PaymentId = paymentId, PaymentUrl = paymentUrl };
    store.Insert(enrollment);
    logger.LogInformation("Зачисление {EnrollmentId} создано в статусе PENDING_PAYMENT (истекает {ExpiresAt})",
        enrollment.Id, enrollment.ExpiresAt);

    var body = JsonSerializer.Serialize(enrollment.ToDto(), JsonDefaults.Web);
    store.SaveIdempotentResponse(idempotencyKey, 201, body);
    return Results.Content(body, "application/json", statusCode: 201);
});

app.MapPost("/api/v1/enrollments/{id:guid}/refund", async (Guid id, HttpContext ctx, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    if (ctx.GetUserId() is not { } studentId) return ctx.Unauthorized("Требуется заголовок X-User-Id");
    if (!ctx.Request.Headers.TryGetValue("Idempotency-Key", out var keyHeader) || !Guid.TryParse(keyHeader, out var idempotencyKey))
        return ctx.BadRequest("Обязателен заголовок Idempotency-Key (uuid)");

    if (store.GetIdempotentResponse(idempotencyKey) is { } stored)
        return Results.Json(JsonDocument.Parse(stored.Body).RootElement.Clone(), statusCode: stored.StatusCode);

    var enrollment = store.Get(id);
    if (enrollment is null) return ctx.NotFound("Зачисление не найдено");
    if (enrollment.StudentId != studentId) return ctx.Forbidden("Возврат доступен только владельцу зачисления");

    if (enrollment.Status != EnrollmentStatus.ACTIVE)
        return ctx.Conflict($"Возврат невозможен: статус зачисления {enrollment.Status}, а не ACTIVE");

    if (enrollment.ActivatedAt is not { } activatedAt || DateTimeOffset.UtcNow - activatedAt > refundWindow)
        return ctx.Conflict("Возврат невозможен: окно возврата 14 дней истекло");

    store.UpdateStatus(id, EnrollmentStatus.REFUND_PENDING);

    await events.PublishAsync("payment_commands", enrollment.Id.ToString(), "payment.refund.requested", new
    {
        enrollmentId = enrollment.Id,
        paymentId = enrollment.PaymentId,
        amount = enrollment.Price,
        currency = enrollment.Currency,
        reason = "REFUND_REQUESTED",
        requestedAt = DateTimeOffset.UtcNow,
    }, enrollment.CorrelationId, ct);

    logger.LogInformation("Запрос возврата по {EnrollmentId}: REFUND_PENDING, команда payment.refund.requested отправлена", id);

    var updated = store.Get(id)!.ToDto();
    var body = JsonSerializer.Serialize(updated, JsonDefaults.Web);
    store.SaveIdempotentResponse(idempotencyKey, 202, body);
    return Results.Content(body, "application/json", statusCode: 202);
});

// ---------------------------------------------------------------------------
// Подписка на события (топики payments / payment_commands приходят сюда)
// ---------------------------------------------------------------------------

app.MapPost("/consume", async (BusMessage message, ConsumedEventRegistry seen, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!seen.TryBegin(message.Envelope.EventId))
        return Results.Ok(new { handled = false, reason = "duplicate eventId" });

    var payload = message.Envelope.Payload;
    var enrollmentId = payload.TryGetProperty("enrollmentId", out var eid) ? eid.GetString() : null;

    switch (message.Envelope.EventType)
    {
        case "payment.completed" when enrollmentId is not null && Guid.TryParse(enrollmentId, out var eid1):
            {
                var enrollment = store.Get(eid1);
                if (enrollment is null || enrollment.Status != EnrollmentStatus.PENDING_PAYMENT)
                {
                    logger.LogInformation("payment.completed для {EnrollmentId} в статусе {Status} — игнорируется",
                        eid1, enrollment?.Status);
                    break;
                }

                if (enrollment.ExpiresAt < DateTimeOffset.UtcNow)
                {
                    // Сбой 3 саги: оплата пришла после истечения — доступ не выдаём, делаем возврат.
                    store.UpdateStatus(eid1, EnrollmentStatus.EXPIRED);
                    await events.PublishAsync("payment_commands", enrollmentId, "payment.refund.requested", new
                    {
                        enrollmentId = eid1,
                        paymentId = enrollment.PaymentId,
                        amount = enrollment.Price,
                        currency = enrollment.Currency,
                        reason = "EXPIRED_WITH_PAYMENT",
                        requestedAt = DateTimeOffset.UtcNow,
                    }, enrollment.CorrelationId, ct);
                    logger.LogInformation("Оплата по истёкшему {EnrollmentId}: EXPIRED + команда возврата", eid1);
                    break;
                }

                store.UpdateStatus(eid1, EnrollmentStatus.ACTIVE, activatedAt: DateTimeOffset.UtcNow);
                await events.PublishAsync("enrollments", enrollmentId, "enrollment.activated", new
                {
                    enrollmentId = eid1,
                    studentId = enrollment.StudentId,
                    courseId = enrollment.CourseId,
                    activatedAt = DateTimeOffset.UtcNow,
                }, enrollment.CorrelationId, ct);
                logger.LogInformation("{EnrollmentId}: PENDING_PAYMENT → ACTIVE, enrollment.activated опубликовано", eid1);
                break;
            }

        case "payment.failed" when enrollmentId is not null && Guid.TryParse(enrollmentId, out var eid2):
            {
                var enrollment = store.Get(eid2);
                if (enrollment is null || enrollment.Status != EnrollmentStatus.PENDING_PAYMENT) break;
                store.UpdateStatus(eid2, EnrollmentStatus.CANCELLED);
                logger.LogInformation("{EnrollmentId}: PENDING_PAYMENT → CANCELLED (payment.failed)", eid2);
                break;
            }

        case "payment.refunded" when enrollmentId is not null && Guid.TryParse(enrollmentId, out var eid3):
            {
                var enrollment = store.Get(eid3);
                if (enrollment is null || enrollment.Status != EnrollmentStatus.REFUND_PENDING) break;
                store.UpdateStatus(eid3, EnrollmentStatus.REFUNDED);
                await events.PublishAsync("enrollments", enrollmentId, "enrollment.revoked", new
                {
                    enrollmentId = eid3,
                    studentId = enrollment.StudentId,
                    courseId = enrollment.CourseId,
                    reason = "REFUNDED",
                    revokedAt = DateTimeOffset.UtcNow,
                }, enrollment.CorrelationId, ct);
                logger.LogInformation("{EnrollmentId}: REFUND_PENDING → REFUNDED, доступ отзывается", eid3);
                break;
            }

        default:
            logger.LogInformation("enrollment: событие {Type} проигнорировано", message.Envelope.EventType);
            break;
    }

    return Results.Ok(new { handled = true });
});

// ---------------------------------------------------------------------------
// Фоновая задача: неоплаченные зачисления истекают через 30 минут (сбой 2).
// Для демо интервал проверки и TTL настраиваются.
// ---------------------------------------------------------------------------

app.Services.GetRequiredService<IHostApplicationLifetime>();
_ = Task.Run(async () =>
{
    var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
    while (await timer.WaitForNextTickAsync())
    {
        foreach (var enrollment in store.ExpirePending(pendingTtl))
        {
            app.Logger.LogInformation("{EnrollmentId}: PENDING_PAYMENT → EXPIRED (таймаут), команда payment.cancel.requested",
                enrollment.Id);
            await app.Services.GetRequiredService<IEventPublisher>().PublishAsync(
                "payment_commands", enrollment.Id.ToString(), "payment.cancel.requested", new
                {
                    enrollmentId = enrollment.Id,
                    paymentId = enrollment.PaymentId,
                    requestedAt = DateTimeOffset.UtcNow,
                }, enrollment.CorrelationId);
        }
    }
});

app.Run();

async Task<CourseSnapshotDto?> FetchCatalogAsync(HttpClient client, Guid courseId, CancellationToken ct)
{
    using var response = await client.GetAsync($"/internal/v1/courses/{courseId}", ct);
    if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
    response.EnsureSuccessStatusCode();
    return await response.Content.ReadFromJsonAsync<CourseSnapshotDto>(ct);
}

// ---------------------------------------------------------------------------
// Модель, DTO, хранилище (SQLite)
// ---------------------------------------------------------------------------

public enum EnrollmentStatus
{
    PENDING_PAYMENT,
    ACTIVE,
    CANCELLED,
    EXPIRED,
    REFUND_PENDING,
    REFUNDED,
}

public sealed record EnrollmentRow(
    Guid Id,
    Guid CourseId,
    string StudentId,
    EnrollmentStatus Status,
    decimal Price,
    string Currency,
    Guid? PaymentId,
    string? PaymentUrl,
    Guid CorrelationId,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    DateTimeOffset? ActivatedAt);

public sealed record CreateEnrollmentRequest(Guid? CourseId);

public sealed record CourseSnapshotDto(Guid Id, string Title, bool Published, decimal Price, string Currency);

public sealed record PaymentCreatedDto(Guid Id, Guid EnrollmentId, string Status, string PaymentUrl);

public static class EnrollmentDtos
{
    public sealed record EnrollmentDto(
        Guid Id, Guid CourseId, EnrollmentStatus Status, decimal Price, string Currency,
        string? PaymentUrl, DateTimeOffset ExpiresAt, DateTimeOffset? ActivatedAt);

    public sealed record EnrollmentPage(List<EnrollmentDto> Items, int Page, int Size, int Total);

    public static EnrollmentDto ToDto(this EnrollmentRow e) =>
        new(e.Id, e.CourseId, e.Status, e.Price, e.Currency, e.PaymentUrl, e.ExpiresAt, e.ActivatedAt);
}

public sealed class EnrollmentStore
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public EnrollmentStore(string dbPath)
    {
        _connectionString = new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString();
    }

    public void EnsureCreated()
    {
        using var connection = Open();
        connection.ExecuteNonQuery("""
            CREATE TABLE IF NOT EXISTS enrollments (
                id TEXT PRIMARY KEY,
                course_id TEXT NOT NULL,
                student_id TEXT NOT NULL,
                status TEXT NOT NULL,
                price REAL NOT NULL,
                currency TEXT NOT NULL,
                payment_id TEXT,
                payment_url TEXT,
                correlation_id TEXT NOT NULL,
                created_at TEXT NOT NULL,
                expires_at TEXT NOT NULL,
                activated_at TEXT
            );
            CREATE TABLE IF NOT EXISTS idempotency (
                key TEXT PRIMARY KEY,
                status_code INTEGER NOT NULL,
                body TEXT NOT NULL
            );
            """);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    public void Insert(EnrollmentRow e)
    {
        using var connection = Open();
        connection.ExecuteNonQuery("""
            INSERT INTO enrollments VALUES (
                @id, @courseId, @studentId, @status, @price, @currency, @paymentId, @paymentUrl,
                @correlationId, @createdAt, @expiresAt, @activatedAt)
            """,
            new()
            {
                ["@id"] = e.Id.ToString(),
                ["@courseId"] = e.CourseId.ToString(),
                ["@studentId"] = e.StudentId,
                ["@status"] = e.Status.ToString(),
                ["@price"] = e.Price,
                ["@currency"] = e.Currency,
                ["@paymentId"] = e.PaymentId?.ToString(),
                ["@paymentUrl"] = e.PaymentUrl,
                ["@correlationId"] = e.CorrelationId.ToString(),
                ["@createdAt"] = e.CreatedAt.ToString("O"),
                ["@expiresAt"] = e.ExpiresAt.ToString("O"),
                ["@activatedAt"] = e.ActivatedAt?.ToString("O"),
            });
    }

    public EnrollmentRow? Get(Guid id)
    {
        using var connection = Open();
        using var reader = connection.ExecuteReader("SELECT * FROM enrollments WHERE id = @id", new() { ["@id"] = id.ToString() });
        return reader.Read() ? MapRow(reader) : null;
    }

    public EnrollmentRow? FindByStudentAndCourse(string studentId, string courseId)
    {
        using var connection = Open();
        using var reader = connection.ExecuteReader(
            "SELECT * FROM enrollments WHERE student_id = @s AND course_id = @c ORDER BY created_at DESC LIMIT 1",
            new() { ["@s"] = studentId, ["@c"] = courseId });
        return reader.Read() ? MapRow(reader) : null;
    }

    public List<EnrollmentRow> ListByStudent(string studentId)
    {
        using var connection = Open();
        using var reader = connection.ExecuteReader(
            "SELECT * FROM enrollments WHERE student_id = @s ORDER BY created_at DESC", new() { ["@s"] = studentId });
        var rows = new List<EnrollmentRow>();
        while (reader.Read()) rows.Add(MapRow(reader));
        return rows;
    }

    public void UpdateStatus(Guid id, EnrollmentStatus status, DateTimeOffset? activatedAt = null)
    {
        using var connection = Open();
        connection.ExecuteNonQuery(
            "UPDATE enrollments SET status = @status, activated_at = COALESCE(@activatedAt, activated_at) WHERE id = @id",
            new()
            {
                ["@status"] = status.ToString(),
                ["@activatedAt"] = activatedAt?.ToString("O"),
                ["@id"] = id.ToString(),
            });
    }

    /// <summary>Истёкшие PENDING_PAYMENT → EXPIRED. Возвращает переведённые зачисления.</summary>
    public List<EnrollmentRow> ExpirePending(TimeSpan ttl)
    {
        var deadline = DateTimeOffset.UtcNow - ttl;
        var expired = new List<EnrollmentRow>();
        using (var connection = Open())
        using (var reader = connection.ExecuteReader(
                   "SELECT * FROM enrollments WHERE status = 'PENDING_PAYMENT' AND expires_at < @deadline",
                   new() { ["@deadline"] = deadline.ToString("O") }))
        {
            while (reader.Read()) expired.Add(MapRow(reader));
        }
        foreach (var row in expired)
            UpdateStatus(row.Id, EnrollmentStatus.EXPIRED);
        return expired;
    }

    public (int StatusCode, string Body)? GetIdempotentResponse(Guid key)
    {
        using var connection = Open();
        using var reader = connection.ExecuteReader(
            "SELECT status_code, body FROM idempotency WHERE key = @k", new() { ["@k"] = key.ToString() });
        if (!reader.Read()) return null;
        return (reader.GetInt32(0), reader.GetString(1));
    }

    public void SaveIdempotentResponse(Guid key, int statusCode, string body)
    {
        using var connection = Open();
        connection.ExecuteNonQuery(
            "INSERT OR IGNORE INTO idempotency (key, status_code, body) VALUES (@k, @s, @b)",
            new() { ["@k"] = key.ToString(), ["@s"] = statusCode, ["@b"] = body });
    }

    private static EnrollmentRow MapRow(SqliteDataReader r) => new(
        Guid.Parse(r.GetString(r.GetOrdinal("id"))),
        Guid.Parse(r.GetString(r.GetOrdinal("course_id"))),
        r.GetString(r.GetOrdinal("student_id")),
        Enum.Parse<EnrollmentStatus>(r.GetString(r.GetOrdinal("status"))),
        r.GetDecimal(r.GetOrdinal("price")),
        r.GetString(r.GetOrdinal("currency")),
        r.IsDBNull(r.GetOrdinal("payment_id")) ? null : Guid.Parse(r.GetString(r.GetOrdinal("payment_id"))),
        r.IsDBNull(r.GetOrdinal("payment_url")) ? null : r.GetString(r.GetOrdinal("payment_url")),
        Guid.Parse(r.GetString(r.GetOrdinal("correlation_id"))),
        DateTimeOffset.Parse(r.GetString(r.GetOrdinal("created_at"))),
        DateTimeOffset.Parse(r.GetString(r.GetOrdinal("expires_at"))),
        r.IsDBNull(r.GetOrdinal("activated_at")) ? null : DateTimeOffset.Parse(r.GetString(r.GetOrdinal("activated_at"))));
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
}


namespace CourseHub.Enrollment
{
    public partial class Program { }
}
