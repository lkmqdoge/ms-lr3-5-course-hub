using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CourseHub.Shared;

namespace CourseHub.Tests;

/// <summary>Хелперы для интеграционных тестов: заглушки HTTP-зависимостей и построение событий.</summary>
public static class TestSupport
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    public static BusMessage Msg(string topic, string key, string eventType, object payload, Guid? eventId = null) =>
        new(topic, key, new EventEnvelope(
            EventId: eventId ?? Guid.NewGuid(),
            EventType: eventType,
            SchemaVersion: 1,
            CorrelationId: Guid.NewGuid(),
            OccurredAt: DateTimeOffset.UtcNow,
            Payload: JsonSerializer.SerializeToElement(payload, Web)));

    public static async Task<(HttpResponseMessage Response, T? Body)> PostJsonAsync<T>(HttpClient client, string url, object body, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body, options: Web) };
        configure?.Invoke(request);
        var response = await client.SendAsync(request);
        return (response, await ParseAsync<T>(response));
    }

    public static async Task<(HttpResponseMessage Response, T? Body)> GetJsonAsync<T>(HttpClient client, string url, Action<HttpRequestMessage>? configure = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        configure?.Invoke(request);
        var response = await client.SendAsync(request);
        return (response, await ParseAsync<T>(response));
    }

    private static async Task<T?> ParseAsync<T>(HttpResponseMessage response)
    {
        var mediaType = response.Content.Headers.ContentType?.MediaType;
        if (mediaType is null || !mediaType.Contains("json") || mediaType == "application/problem+json")
            return default;
        var raw = await response.Content.ReadAsStringAsync();
        return string.IsNullOrEmpty(raw) ? default : JsonSerializer.Deserialize<T>(raw, Web);
    }
}

/// <summary>HTTP-обработчик-маршрутизатор: подменяет catalog и payment в тестах enrollment.</summary>
public sealed class StubHttpHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _handler;
    public List<HttpRequestMessage> Requests { get; } = new();

    public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) => _handler = handler;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(_handler(request));
    }
}

public sealed class StubHttpClientFactory : IHttpClientFactory
{
    private readonly Dictionary<string, StubHttpHandler> _handlers;
    public StubHttpClientFactory(Dictionary<string, StubHttpHandler> handlers) => _handlers = handlers;

    public HttpClient CreateClient(string name)
    {
        var handler = _handlers.GetValueOrDefault(name) ?? new StubHttpHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2), BaseAddress = new Uri("http://stub/") };
        return client;
    }
}

public static class StubResponses
{
    public static HttpResponseMessage Json(int statusCode, object body) =>
        new((HttpStatusCode)statusCode) { Content = JsonContent.Create(body, options: TestSupport.Web) };
}
