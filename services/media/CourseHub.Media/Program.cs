using CourseHub.Shared;

// ============================================================================
// media-service — загрузка, транскодирование и выдача видео.
// Хранилище: in-memory (ресурсы и рендиции; файлы — в мок MinIO по presigned URL).
// После «транскодирования» (задержка, настраивается) публикуется media.ready.
// Синхронно отдаёт playback-url по запросу learning.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8085");
builder.Services.AddCourseHubEvents(builder.Configuration);

builder.Services.AddCourseHubJson();
var app = builder.Build();

var store = new MediaStore();
var processingDelay = TimeSpan.FromSeconds(builder.Configuration.GetValue("Media:ProcessingSeconds", 10));
const long MaxSizeBytes = 2L * 1024 * 1024 * 1024;

// ---------------------------------------------------------------------------
// Публичный API
// ---------------------------------------------------------------------------

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapPost("/api/v1/media", async (CreateMediaRequest? request, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    if (request?.CourseId is null || request.LessonId is null || string.IsNullOrWhiteSpace(request.FileName))
        return Results.BadRequest(new { error = "Обязательны courseId, lessonId, fileName" });
    if (request.ContentType is null || !request.ContentType.StartsWith("video/", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Недопустимый тип файла (не видео)" });
    if (request.SizeBytes is not { } size || size is < 1 or > MaxSizeBytes)
        return Results.BadRequest(new { error = "Размер файла недопустим (1 байт … 2 ГБ)" });

    var media = store.Create(request.CourseId.Value, request.LessonId.Value, request.FileName, request.ContentType, size);
    logger.LogInformation("Ресурс {MediaId} создан, транскодирование запущено ({Delay})", media.Id, processingDelay);

    // Тяжёлая фоновая задача — «транскодирование» имитируется задержкой.
    _ = Task.Run(async () =>
    {
        await Task.Delay(processingDelay);
        store.MarkReady(media.Id, DateTimeOffset.UtcNow);
        await events.PublishAsync("media", media.Id.ToString(), "media.ready", new
        {
            mediaId = media.Id,
            courseId = media.CourseId,
            lessonId = media.LessonId,
            renditions = new[] { new { resolution = "360p", objectKey = $"media/{media.Id}/360p.m3u8" },
                                 new { resolution = "720p", objectKey = $"media/{media.Id}/720p.m3u8" },
                                 new { resolution = "1080p", objectKey = $"media/{media.Id}/1080p.m3u8" } },
            readyAt = DateTimeOffset.UtcNow,
        });
        logger.LogInformation("Ресурс {MediaId} готов, media.ready опубликовано", media.Id);
    });

    return Results.Accepted(value: new MediaDto(
        media.Id, media.CourseId, media.LessonId, media.FileName, media.ContentType, media.SizeBytes,
        media.Status, UploadUrl: $"http://localhost:9000/media/{media.Id}/upload?sig=presigned", media.CreatedAt));
});

app.MapPost("/internal/v1/media/{id:guid}/simulate-ready", (Guid id, IEventPublisher events, ILogger<Program> logger) =>
{
    var media = store.Get(id);
    if (media is null) return Results.NotFound();
    store.MarkReady(id, DateTimeOffset.UtcNow);
    _ = events.PublishAsync("media", id.ToString(), "media.ready", new
    {
        mediaId = id,
        courseId = media.CourseId,
        lessonId = media.LessonId,
        renditions = Array.Empty<object>(),
        readyAt = DateTimeOffset.UtcNow,
    });
    logger.LogInformation("Ресурс {MediaId} готов (simulated), media.ready опубликовано", id);
    return Results.Ok(new { mediaId = id, status = "READY" });
});

// ---------------------------------------------------------------------------
// Внутренний API (learning): подписанная ссылка на видео
// ---------------------------------------------------------------------------

app.MapGet("/internal/v1/media/{id:guid}/playback-url", (Guid id, HttpContext ctx) =>
{
    var media = store.Get(id);
    if (media is null) return ctx.NotFound("Ресурс не найден");
    if (media.Status != MediaStatus.READY)
        return ctx.Conflict($"Видео ещё обрабатывается (статус {media.Status})");

    return Results.Ok(new PlaybackUrlDto(
        media.Id,
        $"http://localhost:9000/media/{media.Id}/720p.m3u8?sig=presigned",
        "720p",
        DateTimeOffset.UtcNow.AddMinutes(15)));
});

app.Run();

public enum MediaStatus { PROCESSING, READY, FAILED }

public sealed record MediaItem(
    Guid Id, Guid CourseId, Guid LessonId, string FileName, string ContentType, long SizeBytes,
    MediaStatus Status, DateTimeOffset CreatedAt);

public sealed record CreateMediaRequest(Guid? CourseId, Guid? LessonId, string? FileName, string? ContentType, long? SizeBytes);

public sealed record MediaDto(
    Guid Id, Guid CourseId, Guid LessonId, string FileName, string ContentType, long SizeBytes,
    MediaStatus Status, string UploadUrl, DateTimeOffset CreatedAt);

public sealed record PlaybackUrlDto(Guid MediaId, string PlaybackUrl, string Resolution, DateTimeOffset ExpiresAt);

public sealed class MediaStore
{
    private readonly object _lock = new();
    private readonly Dictionary<Guid, MediaItem> _items = new();

    public MediaItem Create(Guid courseId, Guid lessonId, string fileName, string contentType, long sizeBytes)
    {
        lock (_lock)
        {
            var media = new MediaItem(Guid.NewGuid(), courseId, lessonId, fileName, contentType, sizeBytes,
                MediaStatus.PROCESSING, DateTimeOffset.UtcNow);
            _items[media.Id] = media;
            return media;
        }
    }

    public MediaItem? Get(Guid id) { lock (_lock) return _items.GetValueOrDefault(id); }

    public void MarkReady(Guid id, DateTimeOffset at)
    {
        lock (_lock)
            if (_items.TryGetValue(id, out var media))
                _items[id] = media with { Status = MediaStatus.READY };
    }
}


namespace CourseHub.Media
{
    public partial class Program { }
}
