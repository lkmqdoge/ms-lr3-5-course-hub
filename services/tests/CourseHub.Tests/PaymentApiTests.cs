using System.Net;
using System.Net.Http.Json;
using CourseHub.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CourseHub.Tests;

/// <summary>
/// Тесты payment-service: идемпотентность создания платежа по Idempotency-Key,
/// публикация payment.completed / payment.failed, защита от дублей вебхуков.
/// Каждый тест использует собственный фабрику/БД — состояние между тестами не разделяется.
/// </summary>
public sealed class PaymentApiTests : IDisposable
{
    private readonly Factory _factory = new();
    private readonly HttpClient _client;
    private readonly OutboxPublisher _publisher;
    private readonly Guid _enrollmentId = Guid.NewGuid();

    public PaymentApiTests()
    {
        _client = _factory.CreateClient();
        _publisher = _factory.Publisher;
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    public sealed class Factory : WebApplicationFactory<CourseHub.Payment.Program>
    {
        public readonly OutboxPublisher Publisher = new(null);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("EventBus:Url", "");
            builder.UseSetting("Payment:DbPath", Path.Combine(Path.GetTempPath(), $"payment-{Guid.NewGuid():N}.db"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<CourseHub.Shared.IEventPublisher>();
                services.AddSingleton<IEventPublisher>(Publisher);
                services.AddSingleton(Publisher);
            });
        }
    }

    private Task<(HttpResponseMessage Response, PaymentDto? Body)> CreatePaymentAsync() =>
        TestSupport.PostJsonAsync<PaymentDto>(_client, "/internal/v1/payments", new
        {
            enrollmentId = _enrollmentId,
            studentId = Guid.NewGuid(),
            courseId = Guid.NewGuid(),
            amount = 4990m,
            currency = "RUB",
        }, r => r.Headers.Add("Idempotency-Key", _enrollmentId.ToString()));

    [Fact]
    public async Task Duplicate_idempotency_key_returns_same_payment()
    {
        var (first, firstBody) = await CreatePaymentAsync();
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var (second, secondBody) = await CreatePaymentAsync();
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        Assert.Equal(firstBody!.Id, secondBody!.Id);
    }

    [Fact]
    public async Task Simulated_success_publishes_payment_completed_once()
    {
        var (_, paymentBody) = await CreatePaymentAsync();
        var payment = paymentBody!;

        var success = await _client.PostAsJsonAsync($"/internal/v1/payments/{payment!.Id}/simulate", new { result = "success" });
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);

        var completed = _publisher.Snapshot.Where(i => i.Envelope.EventType == "payment.completed").ToList();
        var message = Assert.Single(completed);
        Assert.Equal("payments", message.Topic);
        Assert.Equal(_enrollmentId.ToString(), message.Key); // ключ партиционирования = enrollmentId
        Assert.Equal(_enrollmentId.ToString(), message.Envelope.Payload.GetProperty("enrollmentId").GetString());

        // Повтор (дубль вебхука по gatewayTransactionId) не публикует второе событие.
        await _client.PostAsJsonAsync($"/internal/v1/payments/{payment.Id}/simulate", new { result = "success" });
        Assert.Single(_publisher.Snapshot.Where(i => i.Envelope.EventType == "payment.completed"));

        await _client.PostAsJsonAsync("/webhooks/payment-gateway", new
        {
            gatewayTransactionId = "gw-tx-other",
            operation = "CHARGE",
            status = "SUCCEEDED",
            paymentId = payment.Id,
            amount = 4990m,
            currency = "RUB",
        });
        // Вебхук с другим tx — но платёж уже COMPLETED, повторной публикации быть не должно.
        Assert.Single(_publisher.Snapshot.Where(i => i.Envelope.EventType == "payment.completed"));
    }

    [Fact]
    public async Task Simulated_failure_publishes_payment_failed()
    {
        var (_, paymentBody) = await CreatePaymentAsync();
        var payment = paymentBody!;
        await _client.PostAsJsonAsync($"/internal/v1/payments/{payment!.Id}/simulate", new { result = "failure" });

        var failed = Assert.Single(_publisher.Snapshot.Where(i => i.Envelope.EventType == "payment.failed"));
        Assert.Equal("payments", failed.Topic);
    }

    public sealed record PaymentDto(Guid Id, Guid EnrollmentId, string Status, string PaymentUrl);
}
