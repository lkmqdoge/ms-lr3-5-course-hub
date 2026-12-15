using System.Text.Json;
using CourseHub.Shared;

// ============================================================================
// catalog-service — витрина курсов: структура, цены, публикация, поиск.
// Хранилище: in-memory (допускается заданием). События course.published /
// course.unpublished публикуются через outbox → event-bus; подписан на media.ready.
// Внутренние эндпоинты (/internal/**, /consume) доступны только сервисам.
// ============================================================================

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls(builder.Configuration["urls"] ?? "http://localhost:8081");
builder.Services.AddCourseHubJson();
builder.Services.AddHttpClient();
builder.Services.AddCourseHubEvents(builder.Configuration);

var app = builder.Build();

var store = new CatalogStore();
const string EventsTopic = "courses";

// ---------------------------------------------------------------------------
// Публичный API
// ---------------------------------------------------------------------------

app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/v1/courses", (string? q, string? category, string? level, int page = 0, int size = 20, HttpContext ctx = null!) =>
{
    if (page < 0) return ctx.BadRequest("page должен быть >= 0");
    size = size is 0 ? 20 : size;
    if (size is < 1 or > 100) return ctx.BadRequest("size должен быть от 1 до 100");

    var items = store.Search(q, category, level);
    var total = items.Count;
    var result = items.Skip(page * size).Take(size).Select(CourseMappers.ToCard).ToList();
    return Results.Ok(new CourseMappers.CoursePage(result, page, size, total));
});

app.MapGet("/api/v1/courses/{id:guid}", (Guid id, HttpContext ctx) =>
{
    var course = store.Get(id);
    if (course is null || !course.Published)
        return ctx.NotFound("Курс не найден или не опубликован");
    return Results.Ok(CourseMappers.ToCard(course));
});

// ---------------------------------------------------------------------------
// Внутренний API (enrollment-service; копия структуры для learning)
// ---------------------------------------------------------------------------

app.MapGet("/internal/v1/courses/{id:guid}", (Guid id, HttpContext ctx) =>
{
    var course = store.Get(id);
    if (course is null || !course.Published)
        return ctx.NotFound("Курс не найден или не опубликован");
    return Results.Ok(CourseMappers.ToSnapshot(course));
});

app.MapPost("/internal/v1/courses/{id:guid}/publish", async (Guid id, IEventPublisher events, CancellationToken ct) =>
{
    var course = store.Get(id);
    if (course is null) return Results.NotFound();
    if (!course.Published)
    {
        course = store.SetPublished(id, true, DateTimeOffset.UtcNow)!;
        await events.PublishAsync(EventsTopic, course.Id.ToString(), "course.published", new
        {
            courseId = course.Id,
            title = course.Title,
            modules = course.Modules,
            publishedAt = course.PublishedAt,
        }, ct: ct);
    }
    return Results.Ok(CourseMappers.ToCard(course));
});

app.MapPost("/internal/v1/courses/{id:guid}/unpublish", async (Guid id, IEventPublisher events, CancellationToken ct) =>
{
    var course = store.Get(id);
    if (course is null) return Results.NotFound();
    if (course.Published)
    {
        course = store.SetPublished(id, false, null)!;
        await events.PublishAsync(EventsTopic, course.Id.ToString(), "course.unpublished", new
        {
            courseId = course.Id,
            unpublishedAt = DateTimeOffset.UtcNow,
        }, ct: ct);
    }
    return Results.Ok(CourseMappers.ToCard(course));
});

// ---------------------------------------------------------------------------
// Подписка на события: media.ready — урок можно публиковать
// ---------------------------------------------------------------------------

app.MapPost("/consume", async (BusMessage message, ConsumedEventRegistry seen, IEventPublisher events, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!seen.TryBegin(message.Envelope.EventId))
        return Results.Ok(new { handled = false, reason = "duplicate eventId" });

    var payload = message.Envelope.Payload;
    switch (message.Envelope.EventType)
    {
        case "media.ready":
            {
                var mediaId = payload.GetProperty("mediaId").GetString();
                var lessonId = payload.GetProperty("lessonId").GetString();
                if (store.AttachMedia(lessonId!, mediaId!))
                    logger.LogInformation("media.ready: урок {LessonId} получил медиа {MediaId}", lessonId, mediaId);
                break;
            }
        default:
            logger.LogInformation("catalog: событие {Type} проигнорировано", message.Envelope.EventType);
            break;
    }
    return Results.Ok(new { handled = true });
});

app.Run();

// ---------------------------------------------------------------------------
// Модель и хранилище
// ---------------------------------------------------------------------------

public sealed record Lesson(Guid Id, string Title, string Type, int DurationMinutes, string? MediaId = null);

public sealed record Module(Guid Id, string Title, List<Lesson> Lessons);

public sealed record Course(
    Guid Id,
    string Title,
    string Description,
    Guid AuthorId,
    string AuthorName,
    string Category,
    List<string> Tags,
    string Level,
    decimal Price,
    string Currency,
    bool Published,
    DateTimeOffset? PublishedAt,
    List<Module> Modules);

public static class CourseMappers
{
    public sealed record CourseCard(
        Guid Id, string Title, string Description, Guid AuthorId, string AuthorName, string Category,
        List<string> Tags, string Level, decimal Price, string Currency, bool Published,
        DateTimeOffset? PublishedAt, int LessonsCount, int DurationMinutes);

    public sealed record CoursePage(List<CourseCard> Items, int Page, int Size, int Total);

    public sealed record CourseSnapshot(Guid Id, string Title, bool Published, decimal Price, string Currency, List<Module> Modules);

    public static CourseCard ToCard(Course c) => new(
        c.Id, c.Title, c.Description, c.AuthorId, c.AuthorName, c.Category, c.Tags, c.Level,
        c.Price, c.Currency, c.Published, c.PublishedAt,
        c.Modules.Sum(m => m.Lessons.Count),
        c.Modules.Sum(m => m.Lessons.Sum(l => l.DurationMinutes)));

    public static CourseSnapshot ToSnapshot(Course c) => new(c.Id, c.Title, c.Published, c.Price, c.Currency, c.Modules);
}

public sealed class CatalogStore
{
    private readonly object _lock = new();
    private readonly Dictionary<Guid, Course> _courses = new();

    public CatalogStore()
    {
        var m1v1 = new Lesson(Guid.NewGuid(), "Введение в C# и .NET", "VIDEO", 18);
        var m1q1 = new Lesson(Guid.NewGuid(), "Проверка базовых знаний", "QUIZ", 10);
        var m2v1 = new Lesson(Guid.NewGuid(), "Классы и объекты", "VIDEO", 25);
        var m2a1 = new Lesson(Guid.NewGuid(), "Практика: модель домена", "ASSIGNMENT", 45);

        var c1 = new Course(
            Guid.Parse("c1a7e5f2-3b64-4d0e-9a11-6f2d8b0c7e31"),
            "C# для начинающих", "Базовый курс по языку C# и платформе .NET.",
            Guid.NewGuid(), "Анна Автор", "programming", new() { "csharp", "dotnet", "backend" }, "BEGINNER",
            4990m, "RUB", Published: true, DateTimeOffset.UtcNow.AddDays(-30),
            new() { new(Guid.NewGuid(), "Модуль 1. Основы", [m1v1, m1q1]), new(Guid.NewGuid(), "Модуль 2. ООП", [m2v1, m2a1]) });

        var c2 = new Course(
            Guid.Parse("d2b8f6a3-4c75-4e1f-8b22-7a3e9c1d8f42"),
            "Микросервисы на практике", "Проектирование и реализация микросервисной системы.",
            Guid.NewGuid(), "Борис Бэкендер", "architecture", new() { "microservices", "kafka", "architecture" }, "ADVANCED",
            7990m, "RUB", Published: true, DateTimeOffset.UtcNow.AddDays(-10),
            new()
            {
                new(Guid.NewGuid(), "Модуль 1. Границы сервисов", [new(Guid.NewGuid(), "Декомпозиция домена", "VIDEO", 22)]),
                new(Guid.NewGuid(), "Модуль 2. Саги", [new(Guid.NewGuid(), "Покупка как сага", "VIDEO", 30)]),
            });

        // Неопубликованный курс — для проверки 404.
        var c3 = new Course(
            Guid.Parse("e3c9a7b4-5d86-4f20-9c33-8b4f0d2e9a53"),
            "Архитектура: глубокое погружение", "Черновик курса, ещё не опубликован.",
            Guid.NewGuid(), "Анна Автор", "architecture", new() { "architecture" }, "INTERMEDIATE",
            9990m, "RUB", Published: false, null,
            new() { new(Guid.NewGuid(), "Модуль 1. Черновик", [new(Guid.NewGuid(), "Введение (черновик)", "VIDEO", 15)]) });

        foreach (var c in new[] { c1, c2, c3 })
            _courses[c.Id] = c;
    }

    public Course? Get(Guid id) { lock (_lock) return _courses.GetValueOrDefault(id); }

    public List<Course> Search(string? q, string? category, string? level)
    {
        lock (_lock)
        {
            IEnumerable<Course> query = _courses.Values.Where(c => c.Published);
            if (!string.IsNullOrWhiteSpace(q))
                query = query.Where(c => c.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                                      || c.Description.Contains(q, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(category))
                query = query.Where(c => c.Category.Equals(category, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(level))
                query = query.Where(c => c.Level.Equals(level, StringComparison.OrdinalIgnoreCase));
            return query.OrderBy(c => c.Title).ToList();
        }
    }

    public Course? SetPublished(Guid id, bool published, DateTimeOffset? publishedAt)
    {
        lock (_lock)
        {
            if (!_courses.TryGetValue(id, out var course)) return null;
            var updated = course with { Published = published, PublishedAt = published ? publishedAt ?? DateTimeOffset.UtcNow : null };
            _courses[id] = updated;
            return updated;
        }
    }

    /// <summary>Обработчик media.ready: привязать медиа к уроку. Возвращает false, если урок не найден.</summary>
    public bool AttachMedia(string lessonId, string mediaId)
    {
        lock (_lock)
        {
            foreach (var course in _courses.Values)
            {
                for (var mi = 0; mi < course.Modules.Count; mi++)
                {
                    var module = course.Modules[mi];
                    for (var li = 0; li < module.Lessons.Count; li++)
                    {
                        if (module.Lessons[li].Id.ToString() != lessonId) continue;
                        module.Lessons[li] = module.Lessons[li] with { MediaId = mediaId };
                        course.Modules[mi] = module;
                        return true;
                    }
                }
            }
            return false;
        }
    }
}


namespace CourseHub.Catalog
{
    public partial class Program { }
}
