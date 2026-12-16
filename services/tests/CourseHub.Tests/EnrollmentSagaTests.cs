using System.Net;
using System.Net.Http.Json;
using CourseHub.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CourseHub.Tests;

/// <summary>
/// Интеграционные тесты саги покупки: enrollment ↔ catalog / payment (через заглушки)
/// и обработка событий payment.* (через /consume). Также проверяется идемпотентность.
/// </summary>
public sealed class EnrollmentSagaTests : IDisposable
{
    private static readonly Guid CourseId = Guid.Parse("c1a7e5f2-3b64-4d0e-9a11-6f2d8b0c7e31");

    private readonly WebApplicationFactory<CourseHub.Enrollment.Program> _factory;
    private readonly HttpClient _client;
    private readonly OutboxPublisher _publisher;
    private readonly StubHttpHandler _paymentHandler;
    private readonly StubHttpHandler _catalogHandler;
    private readonly string _dbPath;

    public EnrollmentSagaTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"enrollment-{Guid.NewGuid():N}.db");
        _publisher = new OutboxPublisher(null);

        var paymentId = Guid.NewGuid();
        _paymentHandler = new StubHttpHandler(_ =>
            StubResponses.Json(201, new { id = paymentId, enrollmentId = Guid.NewGuid(), status = "PENDING", paymentUrl = "http://pay/1" }));
        _catalogHandler = new StubHttpHandler(_ =>
            StubResponses.Json(200, new { id = CourseId, title = "C# для начинающих", published = true, price = 4990m, currency = "RUB" }));

        _factory = new WebApplicationFactory<CourseHub.Enrollment.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("EventBus:Url", "");
            builder.UseSetting("Enrollment:DbPath", _dbPath);
            builder.UseSetting("Enrollment:PendingTtlSeconds", "1800");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IEventPublisher>();
                services.AddSingleton(_publisher);
                services.AddSingleton<IEventPublisher>(_publisher);
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(new()
                {
                    ["catalog"] = _catalogHandler,
                    ["payment"] = _paymentHandler,
                }));
            });
        });
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
        if (File.Exists(_dbPath)) File.Delete(_dbPath);
    }

    private static Action<HttpRequestMessage> Headers(Guid idempotencyKey, string student = "11111111-1111-4111-8111-111111111111") => r =>
    {
        r.Headers.Add("Idempotency-Key", idempotencyKey.ToString());
        r.Headers.Add("X-User-Id", student);
    };

    [Fact]
    public async Task Happy_path_enrollment_is_created_with_payment_url()
    {
        var (response, body) = await TestSupport.PostJsonAsync<EnrollmentDto>(
            _client, "/api/v1/enrollments", new { courseId = CourseId }, Headers(Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("PENDING_PAYMENT", body!.Status);
        Assert.NotNull(body.PaymentUrl);

        // Синхронные взаимодействия зафиксированы: вызовы catalog и payment.
        Assert.Contains(_catalogHandler.Requests, r => r.RequestUri!.PathAndQuery.EndsWith($"/internal/v1/courses/{CourseId}"));
        var paymentRequest = Assert.Single(_paymentHandler.Requests, r => r.RequestUri!.PathAndQuery.EndsWith("/internal/v1/payments"));
        // Идемпотентность создания платежа: ключ = enrollmentId.
        Assert.Equal(body.Id.ToString(), Assert.Single(paymentRequest.Headers.GetValues("Idempotency-Key")));
    }

    [Fact]
    public async Task Same_idempotency_key_returns_same_enrollment()
    {
        var key = Guid.NewGuid();
        var (first, body1) = await TestSupport.PostJsonAsync<EnrollmentDto>(_client, "/api/v1/enrollments", new { courseId = CourseId }, Headers(key));
        var (second, body2) = await TestSupport.PostJsonAsync<EnrollmentDto>(_client, "/api/v1/enrollments", new { courseId = CourseId }, Headers(key));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(body1!.Id, body2!.Id);
        Assert.Equal(1, _catalogHandler.Requests.Count); // catalog вызван один раз
    }

    [Fact]
    public async Task Payment_failed_moves_enrollment_to_cancelled()
    {
        var (_, body) = await TestSupport.PostJsonAsync<EnrollmentDto>(_client, "/api/v1/enrollments", new { courseId = CourseId }, Headers(Guid.NewGuid()));

        await _client.PostAsJsonAsync("/consume", TestSupport.Msg("payments", body!.Id.ToString(), "payment.failed",
            new { enrollmentId = body.Id, reason = "gateway rejected" }), TestSupport.Web);

        var (_, dto) = await TestSupport.GetJsonAsync<EnrollmentDto>(_client, $"/api/v1/enrollments/{body.Id}", Headers(Guid.NewGuid()));
        Assert.Equal("CANCELLED", dto!.Status);
    }

    [Fact]
    public async Task Payment_completed_activates_enrollment_and_publishes_event()
    {
        var (_, body) = await TestSupport.PostJsonAsync<EnrollmentDto>(_client, "/api/v1/enrollments", new { courseId = CourseId }, Headers(Guid.NewGuid()));

        var completed = TestSupport.Msg("payments", body!.Id.ToString(), "payment.completed",
            new { paymentId = Guid.NewGuid(), enrollmentId = body.Id, amount = 4990m, currency = "RUB" });
        await _client.PostAsJsonAsync("/consume", completed, TestSupport.Web);
        await _client.PostAsJsonAsync("/consume", completed, TestSupport.Web); // дубль события игнорируется

        var (_, dto) = await TestSupport.GetJsonAsync<EnrollmentDto>(_client, $"/api/v1/enrollments/{body.Id}", Headers(Guid.NewGuid()));
        Assert.Equal("ACTIVE", dto!.Status);
        Assert.NotNull(dto.ActivatedAt);

        var activated = Assert.Single(_publisher.Snapshot.Where(i => i.Envelope.EventType == "enrollment.activated"));
        Assert.Equal("enrollments", activated.Topic);
        Assert.Equal(body.Id.ToString(), activated.Key);
    }

    [Fact]
    public async Task Refund_flow_publishes_command_and_completes()
    {
        var (_, body) = await TestSupport.PostJsonAsync<EnrollmentDto>(_client, "/api/v1/enrollments", new { courseId = CourseId }, Headers(Guid.NewGuid()));

        // Возврат до активации невозможен.
        var (early, _) = await TestSupport.PostJsonAsync<EnrollmentDto>(_client, $"/api/v1/enrollments/{body!.Id}/refund",
            new { reason = "не подошёл" }, Headers(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);

        await _client.PostAsJsonAsync("/consume", TestSupport.Msg("payments", body.Id.ToString(), "payment.completed",
            new { enrollmentId = body.Id }), TestSupport.Web);

        // Возврат после активации: REFUND_PENDING + команда payment.refund.requested.
        var (refund, refundBody) = await TestSupport.PostJsonAsync<EnrollmentDto>(_client, $"/api/v1/enrollments/{body.Id}/refund",
            new { reason = "не подошёл" }, Headers(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.Accepted, refund.StatusCode);
        Assert.Equal("REFUND_PENDING", refundBody!.Status);
        Assert.Contains(_publisher.Snapshot, i => i.Envelope.EventType == "payment.refund.requested");

        await _client.PostAsJsonAsync("/consume", TestSupport.Msg("payments", body.Id.ToString(), "payment.refunded",
            new { refundId = Guid.NewGuid(), enrollmentId = body.Id }), TestSupport.Web);

        var (_, dto) = await TestSupport.GetJsonAsync<EnrollmentDto>(_client, $"/api/v1/enrollments/{body.Id}", Headers(Guid.NewGuid()));
        Assert.Equal("REFUNDED", dto!.Status);

        var (again, _) = await TestSupport.PostJsonAsync<EnrollmentDto>(_client, $"/api/v1/enrollments/{body.Id}/refund", new { }, Headers(Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    private sealed record EnrollmentDto(Guid Id, Guid CourseId, string Status, decimal Price, string Currency,
        string? PaymentUrl, DateTimeOffset ExpiresAt, DateTimeOffset? ActivatedAt);
}
