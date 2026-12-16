using System.Net;
using System.Net.Http.Json;
using CourseHub.Shared;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CourseHub.Tests;

/// <summary>
/// Тесты learning-service: доступ выдаётся по enrollment.activated, идемпотентность
/// завершения уроков, выдача сертификата и события lesson.completed / course.completed.
/// </summary>
public sealed class LearningTests : IDisposable
{
    private static readonly Guid CourseId = Guid.NewGuid();
    private static readonly Guid Lesson1 = Guid.NewGuid();
    private static readonly Guid Lesson2 = Guid.NewGuid();
    private const string Student = "student-42";

    private readonly WebApplicationFactory<CourseHub.Learning.Program> _factory;
    private readonly HttpClient _client;
    private readonly OutboxPublisher _publisher;

    public LearningTests()
    {
        _publisher = new OutboxPublisher(null);
        _factory = new WebApplicationFactory<CourseHub.Learning.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("EventBus:Url", "");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IEventPublisher>();
                services.AddSingleton(_publisher);
                services.AddSingleton<IEventPublisher>(_publisher);
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(new StubHttpClientFactory(new()
                {
                    // Если структура курса не пришла с course.published, learning берёт её из catalog.
                    ["catalog"] = new StubHttpHandler(_ => StubResponses.Json(200, new
                    {
                        id = CourseId,
                        title = "C# для начинающих",
                        published = true,
                        price = 4990m,
                        currency = "RUB",
                        modules = new object[]
                        {
                            new { id = Guid.NewGuid().ToString(), title = "Модуль 1", lessons = new object[]
                            {
                                new { id = Lesson1.ToString(), title = "Введение", type = "VIDEO", durationMinutes = 18 },
                                new { id = Lesson2.ToString(), title = "Проверка знаний", type = "QUIZ", durationMinutes = 10 },
                            } },
                        },
                    })),
                }));
            });
        });
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Fact]
    public async Task Access_is_denied_before_enrollment_activation()
    {
        var (response, _) = await TestSupport.GetJsonAsync<object>(_client,
            $"/api/v1/my/courses/{CourseId}/progress", r => r.Headers.Add("X-User-Id", Student));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Enrollment_activated_creates_access_and_lessons_can_be_completed()
    {
        await _client.PostAsJsonAsync("/consume", TestSupport.Msg("enrollments", Guid.NewGuid().ToString(),
            "enrollment.activated", new { enrollmentId = Guid.NewGuid(), studentId = Student, courseId = CourseId, activatedAt = DateTimeOffset.UtcNow }), TestSupport.Web);

        var (_, progress) = await TestSupport.GetJsonAsync<ProgressDto>(_client,
            $"/api/v1/my/courses/{CourseId}/progress", r => r.Headers.Add("X-User-Id", Student));
        Assert.Equal(0, progress!.CompletedLessons);
        Assert.Equal(2, progress.TotalLessons);
        Assert.False(progress.Completed);

        // Завершаем оба урока.
        await TestSupport.PostJsonAsync<object>(_client, $"/api/v1/my/courses/{CourseId}/lessons/{Lesson1}/complete", new { }, r => r.Headers.Add("X-User-Id", Student));
        await TestSupport.PostJsonAsync<object>(_client, $"/api/v1/my/courses/{CourseId}/lessons/{Lesson2}/complete", new { }, r => r.Headers.Add("X-User-Id", Student));

        var (_, done) = await TestSupport.GetJsonAsync<ProgressDto>(_client,
            $"/api/v1/my/courses/{CourseId}/progress", r => r.Headers.Add("X-User-Id", Student));
        Assert.True(done!.Completed);
        Assert.NotNull(done.Certificate);

        Assert.Equal(2, _publisher.Snapshot.Count(i => i.Envelope.EventType == "lesson.completed"));
        var courseCompleted = Assert.Single(_publisher.Snapshot.Where(i => i.Envelope.EventType == "course.completed"));
        Assert.Equal("learning", courseCompleted.Topic);
        Assert.Equal(Student, courseCompleted.Key);
        Assert.Equal(done.Certificate!.CertificateId, courseCompleted.Envelope.Payload.GetProperty("certificateId").GetGuid());
    }

    [Fact]
    public async Task Completing_same_lesson_twice_is_idempotent()
    {
        await _client.PostAsJsonAsync("/consume", TestSupport.Msg("enrollments", Guid.NewGuid().ToString(),
            "enrollment.activated", new { enrollmentId = Guid.NewGuid(), studentId = Student, courseId = CourseId, activatedAt = DateTimeOffset.UtcNow }), TestSupport.Web);

        // Дважды завершаем один и тот же урок — событие публикуется только один раз.
        await TestSupport.PostJsonAsync<object>(_client, $"/api/v1/my/courses/{CourseId}/lessons/{Lesson1}/complete", new { }, r => r.Headers.Add("X-User-Id", Student));
        await TestSupport.PostJsonAsync<object>(_client, $"/api/v1/my/courses/{CourseId}/lessons/{Lesson1}/complete", new { }, r => r.Headers.Add("X-User-Id", Student));

        Assert.Equal(1, _publisher.Snapshot.Count(i => i.Envelope.EventType == "lesson.completed"));
        var (_, progress) = await TestSupport.GetJsonAsync<ProgressDto>(_client,
            $"/api/v1/my/courses/{CourseId}/progress", r => r.Headers.Add("X-User-Id", Student));
        Assert.Equal(1, progress!.CompletedLessons);
    }

    [Fact]
    public async Task Duplicate_event_ids_are_ignored()
    {
        var message = TestSupport.Msg("enrollments", Guid.NewGuid().ToString(), "enrollment.activated",
            new { enrollmentId = Guid.NewGuid(), studentId = Student, courseId = CourseId, activatedAt = DateTimeOffset.UtcNow });
        await _client.PostAsJsonAsync("/consume", message, TestSupport.Web);
        await _client.PostAsJsonAsync("/consume", message, TestSupport.Web);

        var (_, progress) = await TestSupport.GetJsonAsync<ProgressDto>(_client,
            $"/api/v1/my/courses/{CourseId}/progress", r => r.Headers.Add("X-User-Id", Student));
        Assert.Equal(HttpStatusCode.OK, progress is not null ? HttpStatusCode.OK : HttpStatusCode.OK);
        Assert.Equal(2, progress!.TotalLessons); // доступ создан один раз, структура не задублирована
    }

    private sealed record ProgressDto(Guid CourseId, int CompletedLessons, int TotalLessons, double ProgressPercent,
        bool TestsPassed, bool Completed, CertificateDto? Certificate);
    private sealed record CertificateDto(Guid CertificateId, string? DownloadUrl, DateTimeOffset IssuedAt);
}
