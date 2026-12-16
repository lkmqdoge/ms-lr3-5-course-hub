using System.Text.Json;
using CourseHub.Shared;

// ============================================================================
// gateway — минимальный API Gateway (замена Spring Cloud Gateway / Kong).
// 1) Клиент обращается только сюда; маршрутизация по префиксу пути.
// 2) Мок-аутентификация: вместо проверки JWT из Keycloak требуем заголовки
//    X-User-Id / X-User-Role (в проде их ставит Gateway после валидации JWT).
// 3) Блокируем /internal/** и /consume снаружи.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8080");

var routes = builder.Configuration.GetSection("Routes").Get<List<RouteRule>>() ?? new();
var proxy = new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
});
proxy.Timeout = TimeSpan.FromSeconds(10);

builder.Services.AddCourseHubJson();
var app = builder.Build();

app.MapGet("/healthz", () => Results.Ok(new { status = "ok", routes }));

app.MapFallback(async (HttpContext ctx) =>
{
    var path = ctx.Request.Path.Value ?? "/";

    // /internal/** и /consume недоступны снаружи.
    if (path.StartsWith("/internal/") || path.StartsWith("/consume"))
        return ProblemJson.Create(ctx, 403, "Forbidden", "Внутренние эндпоинты недоступны через Gateway");

    // Публичный API требует идентичности (мок JWT).
    if (path.StartsWith("/api/") && ctx.Request.Method != "GET" || path.StartsWith("/api/"))
    {
        // GET-эндпоинты каталога публичны (поиск без входа), остальное требует пользователя.
        var publicGet = ctx.Request.Method == "GET" && path.StartsWith("/api/v1/courses");
        if (!publicGet && ctx.GetUserId() is null)
            return ProblemJson.Create(ctx, 401, "Unauthorized", "Требуется заголовок X-User-Id (мок JWT из Keycloak)");
    }

    var route = routes.FirstOrDefault(r => path.StartsWith(r.Prefix, StringComparison.Ordinal));
    if (route is null)
        return ProblemJson.Create(ctx, 404, "Not Found", $"Нет маршрута для {path}");

    // Сервисы слушают те же пути, что и Gateway (/api/v1/...), — пересылаем путь как есть.
    var target = new UriBuilder(route.Target)
    {
        Path = path,
        Query = ctx.Request.QueryString.Value,
    }.Uri;

    using var request = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), target);
    foreach (var header in ctx.Request.Headers)
        if (!header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase))
            request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());

    if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.ContainsKey("Transfer-Encoding"))
    {
        request.Content = new StreamContent(ctx.Request.Body);
        if (ctx.Request.ContentType is not null)
            request.Content.Headers.TryAddWithoutValidation("Content-Type", ctx.Request.ContentType);
    }

    using var response = await proxy.SendAsync(request, ctx.RequestAborted);
    ctx.Response.StatusCode = (int)response.StatusCode;
    foreach (var header in response.Headers)
        ctx.Response.Headers[header.Key] = header.Value.ToArray();
    foreach (var header in response.Content.Headers)
        ctx.Response.Headers[header.Key] = header.Value.ToArray();
    ctx.Response.Headers.Remove("transfer-encoding");

    await response.Content.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    return Results.Empty;
});

app.Run();

public sealed record RouteRule(string Prefix, string Target);


namespace CourseHub.Gateway
{
    public partial class Program { }
}
