using System.Net;
using System.Net.Http.Json;
using CourseHub.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CourseHub.Tests;

public sealed class PaymentApiTests : IClassFixture<PaymentApiTests.Factory>
{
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

    private readonly HttpClient _client;
    private readonly OutboxPublisher _publisher;
    private static readonly Guid EnrollmentId = Guid.NewGuid();

    public PaymentApiTests(Factory factory)
    {
        _client = factory.CreateClient();
        _publisher = factory.Publisher;
    }

    private Task<HttpResponseMessage> CreatePaymentAsync() =>
        TestSupport.PostJsonAsync<object>(_client, "/internal/v1/payments", new
        {
            enrollmentId = EnrollmentId,
            studentId = Guid.NewGuid(),
            courseId = Guid.NewGuid(),
            amount = 4990m,
            currency = "RUB",
        }, r => r.Headers.Add("Idempotency-Key", EnrollmentId.ToString())).ContinueWith(t => t.Result.Response);

    [Fact]
    public async Task Duplicate_idempotency_key_returns_same_payment()
    {
        var first = await CreatePaymentAsync();
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await CreatePaymentAsync();
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        var firstBody = await first.Content.ReadFromJsonAsync<PaymentDto>(TestSupport.Web);
        var secondBody = await second.Content.ReadFromJsonAsync<PaymentDto>(TestSupport.Web);
        Assert.Equal(firstBody!.Id, secondBody!.Id);
    }

    [Fact]
    public async Task Simulated_success_publishes_payment_completed_once()
    {
        var created = await CreatePaymentAsync();
        var payment = await created.Content.ReadFromJsonAsync<PaymentDto>(TestSupport.Web);

        var success = await _client.PostAsJsonAsync($"/internal/v1/payments/{payment!.Id}/simulate", new { result = "success" });
        Assert.Equal(HttpStatusCode.OK, success.StatusCode);

        var completed = _publisher.Snapshot.Where(i => i.Envelope.EventType == "payment.completed").ToList();
        var message = Assert.Single(completed);
        Assert.Equal("payments", message.Topic);
        Assert.Equal(EnrollmentId.ToString(), message.Key); // ключ партиционирования = enrollmentId
        Assert.Equal(EnrollmentId.ToString(), message.Envelope.Payload.GetProperty("enrollmentId").GetString());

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
        var created = await CreatePaymentAsync();
        var payment = await created.Content.ReadFromJsonAsync<PaymentDto>(TestSupport.Web);
        await _client.PostAsJsonAsync($"/internal/v1/payments/{payment!.Id}/simulate", new { result = "failure" });

        var failed = Assert.Single(_publisher.Snapshot.Where(i => i.Envelope.EventType == "payment.failed"));
        Assert.Equal("payments", failed.Topic);
    }

    public sealed record PaymentDto(Guid Id, Guid EnrollmentId, string Status, string PaymentUrl);
}
