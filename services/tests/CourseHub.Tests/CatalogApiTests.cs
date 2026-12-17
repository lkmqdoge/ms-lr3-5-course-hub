using System.Net;
using System.Net.Http.Json;
using CourseHub.Shared;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace CourseHub.Tests;

public sealed class CatalogApiTests : IClassFixture<CatalogApiTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<CourseHub.Catalog.Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("EventBus:Url", "");
        }
    }

    private readonly HttpClient _client;
    public CatalogApiTests(Factory factory) => _client = factory.CreateClient();

    [Fact]
    public async Task Courses_list_returns_published_courses()
    {
        var response = await _client.GetAsync("/api/v1/courses");
        // DEMO LR5: намеренно падающий тест — показать красный прогон CI.
        // Вернуть: Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<CoursePage>(TestSupport.Web);
        Assert.NotNull(page);
        Assert.All(page!.Items, c => Assert.True(c.Published));
        Assert.True(page.Total >= 2);
    }

    [Fact]
    public async Task Unpublished_course_is_404_publicly_and_internally()
    {
        var unpublished = Guid.Parse("e3c9a7b4-5d86-4f20-9c33-8b4f0d2e9a53");

        var publicResponse = await _client.GetAsync($"/api/v1/courses/{unpublished}");
        Assert.Equal(HttpStatusCode.NotFound, publicResponse.StatusCode);
        Assert.Equal("application/problem+json", publicResponse.Content.Headers.ContentType!.MediaType);

        var internalResponse = await _client.GetAsync($"/internal/v1/courses/{unpublished}");
        Assert.Equal(HttpStatusCode.NotFound, internalResponse.StatusCode);
    }

    [Fact]
    public async Task Internal_snapshot_returns_price_of_published_course()
    {
        var courseId = Guid.Parse("c1a7e5f2-3b64-4d0e-9a11-6f2d8b0c7e31");
        var response = await _client.GetAsync($"/internal/v1/courses/{courseId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var snapshot = await response.Content.ReadFromJsonAsync<CourseSnapshot>(TestSupport.Web);
        Assert.Equal(4990m, snapshot!.Price);
        Assert.True(snapshot.Published);
    }

    [Fact]
    public async Task Pagination_validates_size()
    {
        var response = await _client.GetAsync("/api/v1/courses?size=1000");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
    }

    public sealed record CoursePage(List<CourseCard> Items, int Page, int Size, int Total);
    public sealed record CourseCard(Guid Id, string Title, bool Published);
    public sealed record CourseSnapshot(Guid Id, string Title, bool Published, decimal Price, string Currency);
}
