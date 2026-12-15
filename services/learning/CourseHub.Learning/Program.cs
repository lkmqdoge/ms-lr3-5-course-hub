using System.Text.Json;
using CourseHub.Shared;

// ============================================================================
// learning-service — прохождение курса, прогресс, сертификаты.
// Хранилище: in-memory (документ «студент + курс» с массивом завершённых уроков).
// Подписан на enrollment.*, course.published, assessment.passed.
// Синхронно: media (GET /internal/v1/media/{id}/playback-url) при открытии
// видео-урока; catalog — копия структуры курса при активации зачисления.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8084");
builder.Services.AddCourseHubJson();
builder.Services.AddHttpClient();
builder.Services.AddCourseHubEvents(builder.Configuration);
builder.Services.AddHttpClient("media", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Media:Url"] ?? "http://localhost:8085");
    c.Timeout = TimeSpan.FromSeconds(2);
});
builder.Services.AddHttpClient("catalog", c =>
{
    c.BaseAddress = new Uri(builder.Configuration["Catalog:Url"] ?? "http://localhost:8081");
    c.Timeout = TimeSpan.FromSeconds(2);
});

var app = builder.Build();

var store = new LearningStore();

// ---------------------------------------------------------------------------
// Публичный API
// ---------------------------------------------------------------------------

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/v1/my/courses/{id:guid}/progress", (Guid id, HttpContext ctx) =>
{
    if (ctx.GetUserId() is not { } studentId) return ctx.Unauthorized("Требуется заголовок X-User-Id");
    var access = store.Get(studentId, id);
    if (access is null || access.Revoked)
        return ctx.Forbidden("Нет активного зачисления на курс (доступ ещё не оформлен или отозван)");
    return Results.Ok(access.ToProgress());
});

app.MapGet("/api/v1/my/courses/{id:guid}/lessons/{lessonId:guid}", async (Guid id, Guid lessonId, HttpContext ctx, IHttpClientFactory http, ILogger<Program> logger, CancellationToken ct) =>
{
    if (ctx.GetUserId() is not { } studentId) return ctx.Unauthorized("Требуется заголовок X-User-Id");
    var access = store.Get(studentId, id);
    if (access is null || access.Revoked)
        return ctx.Forbidden("Нет активного зачисления на курс (доступ ещё не оформлен или отозван)");

    var lesson = access.FindLesson(lessonId);
    if (lesson is null) return ctx.NotFound("Урок не найден в структуре курса");

    string? playbackUrl = null;
    DateTimeOffset? playbackExpiresAt = null;
    if (lesson.Type == "VIDEO" && lesson.MediaId is { } mediaId)
    {
        // Синхронное взаимодействие №3: learning → media, подписанная ссылка на видео.
        try
        {
            var response = await http.CreateClient("media").GetAsync($"/internal/v1/media/{mediaId}/playback-url", ct);
            if (response.IsSuccessStatusCode)
            {
                var playback = await response.Content.ReadFromJsonAsync<PlaybackDto>(ct);
                playbackUrl = playback?.PlaybackUrl;
                playbackExpiresAt = playback?.ExpiresAt;
            }
            else
            {
                logger.LogWarning("media вернул {Code} для {MediaId}: видео ещё не готово", (int)response.StatusCode, mediaId);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "media недоступен для {MediaId}: отдаём урок без ссылки", mediaId);
        }
    }

    var nextLesson = access.NextLessonAfter(lessonId);
    return Results.Ok(new LessonDto(
        lesson.Id, lesson.Title, lesson.Type,
        new LessonContent(playbackUrl, playbackExpiresAt),
        Completed: access.CompletedLessonIds.Contains(lessonId),
        NextLessonId: nextLesson?.Id,
        Progress: access.ToProgress()));
});

app.MapPost("/api/v1/my/courses/{id:guid}/lessons/{lessonId:guid}/complete", async (Guid id, Guid lessonId, HttpContext ctx, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    if (ctx.GetUserId() is not { } studentId) return ctx.Unauthorized("Требуется заголовок X-User-Id");
    var access = store.Get(studentId, id);
    if (access is null || access.Revoked)
        return ctx.Forbidden("Нет активного зачисления на курс");
    if (access.FindLesson(lessonId) is null)
        return ctx.NotFound("Урок не найден в структуре курса");

    var firstCompletion = store.MarkLessonCompleted(studentId, id, lessonId);
    access = store.Get(studentId, id)!;

    if (firstCompletion)
    {
        await events.PublishAsync("learning", studentId, "lesson.completed", new
        {
            studentId,
            courseId = id,
            lessonId,
            completedAt = DateTimeOffset.UtcNow,
        }, ct: ct);
        logger.LogInformation("Урок {LessonId} завершён студентом {StudentId} ({Progress}/{Total})",
            lessonId, studentId, access.CompletedLessonIds.Count, access.TotalLessons);
    }
    else
    {
        logger.LogInformation("Повторное завершение урока {LessonId} — идемпотентно", lessonId);
    }

    if (access.CompletedLessonIds.Count == access.TotalLessons && access.CertificateId is null)
    {
        access = store.IssueCertificate(studentId, id);
        await events.PublishAsync("learning", studentId, "course.completed", new
        {
            studentId,
            courseId = id,
            certificateId = access.CertificateId,
            completedAt = DateTimeOffset.UtcNow,
        }, ct: ct);
        logger.LogInformation("Курс {CourseId} пройден, сертификат {CertificateId} выдан", id, access.CertificateId);
    }

    return Results.Ok(access.ToProgress());
});

// ---------------------------------------------------------------------------
// Подписка на события
// ---------------------------------------------------------------------------

app.MapPost("/consume", async (BusMessage message, ConsumedEventRegistry seen, IHttpClientFactory http, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!seen.TryBegin(message.Envelope.EventId))
        return Results.Ok(new { handled = false, reason = "duplicate eventId" });

    var payload = message.Envelope.Payload;
    switch (message.Envelope.EventType)
    {
        case "course.published":
            {
                var courseId = payload.GetProperty("courseId").GetString();
                if (courseId is not null)
                {
                    var modules = payload.TryGetProperty("modules", out var m) && m.ValueKind == JsonValueKind.Array
                        ? JsonSerializer.Deserialize<List<ModuleNode>>(m.GetRawText())
                        : null;
                    if (modules is not null)
                        store.CacheStructure(courseId, modules);
                    logger.LogInformation("course.published {CourseId}: структура кэширована", courseId);
                }
                break;
            }

        case "enrollment.activated":
            {
                var enrollmentId = payload.GetProperty("enrollmentId").GetString();
                var studentId = payload.GetProperty("studentId").GetString()!;
                var courseId = payload.GetProperty("courseId").GetString()!;
                if (store.Get(studentId, Guid.Parse(courseId)) is not null) break;

                var modules = store.GetCachedStructure(courseId);
                if (modules is null)
                {
                    // Структура не пришла с course.published — синхронно берём из catalog.
                    try
                    {
                        var response = await http.CreateClient("catalog").GetAsync($"/internal/v1/courses/{courseId}", ct);
                        if (response.IsSuccessStatusCode)
                        {
                            var snapshot = await response.Content.ReadFromJsonAsync<SnapshotDto>(ct);
                            modules = snapshot?.Modules;
                        }
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "catalog недоступен при выдаче доступа {EnrollmentId}", enrollmentId);
                    }
                }
                modules ??= new List<ModuleNode>();

                store.CreateAccess(enrollmentId!, studentId, courseId, modules);
                logger.LogInformation("Доступ выдан: студент {StudentId}, курс {CourseId} (согласованность в конечном счёте; до записи прогресса — «доступ оформляется»)",
                    studentId, courseId);
                break;
            }

        case "enrollment.revoked":
            {
                var studentId = payload.GetProperty("studentId").GetString()!;
                var courseId = payload.GetProperty("courseId").GetString()!;
                if (store.Revoke(studentId, Guid.Parse(courseId)))
                    logger.LogInformation("Доступ отозван: студент {StudentId}, курс {CourseId}", studentId, courseId);
                break;
            }

        case "assessment.passed":
            {
                var studentId = payload.GetProperty("studentId").GetString()!;
                var courseId = payload.GetProperty("courseId").GetString()!;
                if (store.MarkTestPassed(studentId, Guid.Parse(courseId)))
                    logger.LogInformation("Тест засчитан: студент {StudentId}, курс {CourseId}", studentId, courseId);
                break;
            }

        default:
            logger.LogInformation("learning: событие {Type} проигнорировано", message.Envelope.EventType);
            break;
    }

    return Results.Ok(new { handled = true });
});

app.Run();

// ---------------------------------------------------------------------------
// Модель и хранилище (in-memory)
// ---------------------------------------------------------------------------

public sealed record ModuleNode(string Id, string Title, List<LessonNode> Lessons);
public sealed record LessonNode(string Id, string Title, string Type, int DurationMinutes, string? MediaId = null);
public sealed record LessonContent(string? PlaybackUrl, DateTimeOffset? PlaybackExpiresAt);
public sealed record LessonDto(string Id, string Title, string Type, LessonContent Content, bool Completed, string? NextLessonId, ProgressDto Progress);
public sealed record CertificateDto(Guid CertificateId, string? DownloadUrl, DateTimeOffset IssuedAt);
public sealed record ProgressDto(
    Guid CourseId, List<Guid> CompletedLessonIds, int CompletedLessons, int TotalLessons,
    double ProgressPercent, bool TestsPassed, bool Completed, CertificateDto? Certificate);
public sealed record PlaybackDto(string MediaId, string PlaybackUrl, DateTimeOffset ExpiresAt);
public sealed record SnapshotDto(Guid Id, string Title, bool Published, decimal Price, string Currency, List<ModuleNode> Modules);

public sealed class CourseAccess
{
    public required string StudentId { get; init; }
    public required Guid CourseId { get; init; }
    public required List<ModuleNode> Modules { get; init; }
    public required HashSet<Guid> CompletedLessonIds { get; set; }
    public bool TestsPassed { get; set; }
    public bool Revoked { get; set; }
    public Guid? CertificateId { get; set; }
    public DateTimeOffset CertificateIssuedAt { get; set; }

    public List<LessonNode> AllLessons => Modules.SelectMany(m => m.Lessons).ToList();
    public int TotalLessons => AllLessons.Count;

    public LessonNode? FindLesson(Guid lessonId) => AllLessons.FirstOrDefault(l => l.Id == lessonId.ToString());

    public LessonNode? NextLessonAfter(Guid lessonId)
    {
        var lessons = AllLessons;
        var index = lessons.FindIndex(l => l.Id == lessonId.ToString());
        return index >= 0 && index + 1 < lessons.Count ? lessons[index + 1] : null;
    }

    public ProgressDto ToProgress()
    {
        var percent = TotalLessons == 0 ? 0 : Math.Round(100.0 * CompletedLessonIds.Count / TotalLessons, 1);
        return new ProgressDto(
            CourseId, CompletedLessonIds.OrderBy(x => x).ToList(), CompletedLessonIds.Count, TotalLessons,
            percent, TestsPassed, CompletedLessonIds.Count == TotalLessons,
            CertificateId is null ? null : new CertificateDto(CertificateId.Value, $"http://localhost:9000/certificates/{CertificateId}.pdf", CertificateIssuedAt));
    }
}

public sealed class LearningStore
{
    private readonly object _lock = new();
    private readonly Dictionary<(string StudentId, Guid CourseId), CourseAccess> _access = new();
    private readonly Dictionary<string, List<ModuleNode>> _structureCache = new();

    public CourseAccess? Get(string studentId, Guid courseId) { lock (_lock) return _access.GetValueOrDefault((studentId, courseId)); }

    public void CacheStructure(string courseId, List<ModuleNode> modules)
    {
        lock (_lock) _structureCache[courseId] = modules;
    }

    public List<ModuleNode>? GetCachedStructure(string courseId)
    {
        lock (_lock) return _structureCache.GetValueOrDefault(courseId);
    }

    public void CreateAccess(string enrollmentId, string studentId, string courseId, List<ModuleNode> modules)
    {
        lock (_lock)
        {
            _access[(studentId, Guid.Parse(courseId))] = new CourseAccess
            {
                StudentId = studentId,
                CourseId = Guid.Parse(courseId),
                Modules = modules,
                CompletedLessonIds = new HashSet<Guid>(),
            };
        }
    }

    /// <summary>true — урок завершён впервые; false — повтор (идемпотентно).</summary>
    public bool MarkLessonCompleted(string studentId, Guid courseId, Guid lessonId)
    {
        lock (_lock)
        {
            var access = _access[(studentId, courseId)];
            return access.CompletedLessonIds.Add(lessonId);
        }
    }

    public CourseAccess IssueCertificate(string studentId, Guid courseId)
    {
        lock (_lock)
        {
            var access = _access[(studentId, courseId)];
            access.CertificateId ??= Guid.NewGuid();
            access.CertificateIssuedAt = DateTimeOffset.UtcNow;
            return access;
        }
    }

    public bool Revoke(string studentId, Guid courseId)
    {
        lock (_lock)
        {
            if (!_access.TryGetValue((studentId, courseId), out var access)) return false;
            access.Revoked = true;
            return true;
        }
    }

    public bool MarkTestPassed(string studentId, Guid courseId)
    {
        lock (_lock)
        {
            if (!_access.TryGetValue((studentId, courseId), out var access)) return false;
            access.TestsPassed = true;
            return true;
        }
    }
}


namespace CourseHub.Learning
{
    public partial class Program { }
}
