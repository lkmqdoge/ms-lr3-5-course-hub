namespace CourseHub.Shared;

/// <summary>
/// Единая модель ошибок всех сервисов (RFC 9457, application/problem+json).
/// Ровно та же структура, что в components/schemas/Problem всех OpenAPI-файлов.
/// </summary>
public static class ProblemJson
{
    public static IResult Create(HttpContext ctx, int status, string title, string? detail = null) =>
        Results.Problem(
            statusCode: status,
            title: title,
            detail: detail,
            extensions: new Dictionary<string, object?> { ["traceId"] = ctx.TraceIdentifier });

    public static IResult BadRequest(this HttpContext ctx, string detail) => Create(ctx, 400, "Bad Request", detail);
    public static IResult Unauthorized(this HttpContext ctx, string? detail = null) => Create(ctx, 401, "Unauthorized", detail);
    public static IResult Forbidden(this HttpContext ctx, string? detail = null) => Create(ctx, 403, "Forbidden", detail);
    public static IResult NotFound(this HttpContext ctx, string detail) => Create(ctx, 404, "Not Found", detail);
    public static IResult Conflict(this HttpContext ctx, string detail) => Create(ctx, 409, "Conflict", detail);
    public static IResult BadGateway(this HttpContext ctx, string? detail = null) => Create(ctx, 502, "Bad Gateway", detail);
    public static IResult ServiceUnavailable(this HttpContext ctx, string? detail = null) => Create(ctx, 503, "Service Unavailable", detail);
}

/// <summary>Мок-аутентификация: Gateway пробрасывает идентичность из JWT как заголовки.</summary>
public static class AuthHeaders
{
    public const string UserId = "X-User-Id";
    public const string UserRole = "X-User-Role";

    /// <summary>Идентичность пользователя; null, если заголовка нет (вызывающий должен вернуть 401).</summary>
    public static string? GetUserId(this HttpContext ctx) =>
        ctx.Request.Headers.TryGetValue(UserId, out var v) && !string.IsNullOrWhiteSpace(v) ? v.ToString() : null;

    public static string? GetUserRole(this HttpContext ctx) =>
        ctx.Request.Headers.TryGetValue(UserRole, out var v) && !string.IsNullOrWhiteSpace(v) ? v.ToString() : null;
}
