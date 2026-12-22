using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TimeMeet.Application.Meetings;
using TimeMeet.Domain.Entities;

namespace TimeMeet.IntegrationTests;

public sealed class RateLimitingTests : IClassFixture<RateLimitingTests.TestFactory>
{
    private readonly HttpClient client;

    public RateLimitingTests(TestFactory factory)
    {
        client = factory.CreateClient();
    }

    [Fact]
    public async Task JsonPostEndpoints_WithoutAntiforgeryToken_ReturnBadRequest()
    {
        var shortCode = UniqueCode();
        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(2));
        var loginResponse = await client.PostAsJsonAsync(
            $"/api/manage/{shortCode}/login", new { password = "invalid" });
        var restoreResponse = await client.PostAsJsonAsync(
            $"/api/m/{shortCode}/restore", new { displayName = "Participant", password = "invalid" });
        var createResponse = await client.PostAsJsonAsync("/api/meetings", new CreateMeetingRequest
        {
            Title = "Test meeting",
            OrganizerName = "Organizer",
            TimeZone = "Europe/Moscow",
            GridStartDate = tomorrow,
            GridEndDate = tomorrow,
            GridStepMinutes = 60
        });

        Assert.Equal(HttpStatusCode.BadRequest, loginResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, restoreResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, createResponse.StatusCode);
    }

    [Fact]
    public async Task OwnerLogin_AfterFiveFailedAttempts_Returns429()
    {
        var antiforgery = await GetAntiforgeryAsync();
        var code = UniqueCode();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var response = await PostWithAntiforgeryAsync(
                $"/api/manage/{code}/login", new { password = "invalid" }, antiforgery);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var limited = await PostWithAntiforgeryAsync(
            $"/api/manage/{code}/login", new { password = "invalid" }, antiforgery);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task OwnerLogin_DifferentShortCodes_HaveSeparateLimits()
    {
        var antiforgery = await GetAntiforgeryAsync();
        var codeA = UniqueCode();
        var codeB = UniqueCode();

        for (var attempt = 0; attempt < 5; attempt++)
        {
            var response = await PostWithAntiforgeryAsync(
                $"/api/manage/{codeA}/login", new { password = "invalid" }, antiforgery);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var limited = await PostWithAntiforgeryAsync(
            $"/api/manage/{codeA}/login", new { password = "invalid" }, antiforgery);
        var separate = await PostWithAntiforgeryAsync(
            $"/api/manage/{codeB}/login", new { password = "invalid" }, antiforgery);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, separate.StatusCode);
    }

    [Fact]
    public async Task ParticipantRestore_AfterTenFailedAttempts_Returns429()
    {
        var antiforgery = await GetAntiforgeryAsync();
        var code = UniqueCode();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var response = await PostWithAntiforgeryAsync(
                $"/api/m/{code}/restore",
                new { displayName = "Participant", password = "invalid" },
                antiforgery);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }

        var limited = await PostWithAntiforgeryAsync(
            $"/api/m/{code}/restore",
            new { displayName = "Participant", password = "invalid" },
            antiforgery);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }

    private async Task<AntiforgeryTokens> GetAntiforgeryAsync()
    {
        using var response = await client.GetAsync("/create");
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        var tokenMatch = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(tokenMatch.Success, "The create page should render an antiforgery request token.");

        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie")
            .Where(value => value.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal)));
        return new AntiforgeryTokens(
            WebUtility.HtmlDecode(tokenMatch.Groups[1].Value),
            cookie.Split(';', 2)[0]);
    }

    private async Task<HttpResponseMessage> PostWithAntiforgeryAsync<T>(
        string requestUri,
        T body,
        AntiforgeryTokens antiforgery)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("RequestVerificationToken", antiforgery.RequestToken);
        request.Headers.Add("Cookie", antiforgery.Cookie);
        return await client.SendAsync(request);
    }

    private sealed record AntiforgeryTokens(string RequestToken, string Cookie);

    private static string UniqueCode() => Guid.NewGuid().ToString("N")[..8];

    public sealed class TestFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMeetingService>();
                services.AddScoped<IMeetingService, RejectingMeetingService>();
            });
        }
    }

    private sealed class RejectingMeetingService : IMeetingService
    {
        public Task<CreatedMeeting> CreateAsync(CreateMeetingRequest request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Meeting?> GetByShortCodeAsync(string shortCode, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<Meeting?> GetForOwnerAsync(string shortCode, string ownerToken, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<ParticipantMeeting?> GetForParticipantAsync(string shortCode, string? participantToken, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<CreatedParticipant> CreateParticipantAsync(string shortCode, string displayName, string timeZone, string? password = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<AuthenticatedParticipant> AuthenticateParticipantAsync(string shortCode, string displayName, string password, CancellationToken cancellationToken = default) => throw new UnauthorizedAccessException();
        public Task<AuthenticatedOwner> AuthenticateOwnerAsync(string shortCode, string password, CancellationToken cancellationToken = default) => throw new UnauthorizedAccessException();
        public Task CloseAsync(string shortCode, string ownerToken, DateTimeOffset? selectedStartTime, DateTimeOffset? selectedEndTime, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task ArchiveAsync(string shortCode, string ownerToken, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task DeleteAsync(string shortCode, string ownerToken, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}