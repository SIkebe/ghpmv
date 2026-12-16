using System.Net;
using System.Text;
using Ghpmv.Core.GitHub;

namespace Ghpmv.Core.Tests;

public sealed class GitHubRestClientTests
{
    [Theory]
    [InlineData("https://api.github.com/graphql", "https://api.github.com/")]
    [InlineData("https://api.tenant.ghe.com/graphql", "https://api.tenant.ghe.com/")]
    [InlineData("https://api.tenant.ghe.com/api/graphql", "https://api.tenant.ghe.com/api/")]
    public void ToRestBaseUri_returns_graphql_endpoint_parent(string graphQlEndpoint, string expected)
    {
        Assert.Equal(new Uri(expected), GitHubRestClient.ToRestBaseUri(new Uri(graphQlEndpoint)));
    }

    [Fact]
    public async Task GetAsync_uses_configured_rest_base_uri()
    {
        using var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
        using var client = new GitHubRestClient(
            "dummy-token",
            GitHubRestClient.ToRestBaseUri(new Uri("https://api.tenant.ghe.com/graphql")),
            handler);

        await client.GetAsync("repos/octo/repo", TestContext.Current.CancellationToken);

        Assert.Equal(new Uri("https://api.tenant.ghe.com/repos/octo/repo"), handler.RequestUri);
    }

    [Fact]
    public async Task DeleteAsync_uses_delete_method()
    {
        using var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.NoContent));
        using var client = new GitHubRestClient("dummy-token", baseUri: null, handler);

        await client.DeleteAsync("orgs/octo/teams/fixture", TestContext.Current.CancellationToken);

        Assert.Equal(HttpMethod.Delete, handler.Method);
    }

    [Fact]
    public async Task GetAsync_normalizes_configured_rest_base_uri_trailing_slash()
    {
        using var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        });
        using var client = new GitHubRestClient("dummy-token", new Uri("https://api.tenant.ghe.com/api"), handler);

        await client.GetAsync("repos/octo/repo", TestContext.Current.CancellationToken);

        Assert.Equal(new Uri("https://api.tenant.ghe.com/api/repos/octo/repo"), handler.RequestUri);
    }

    [Fact]
    public async Task Rest_failures_throw_HttpRequestException_with_status_code()
    {
        using var handler = new StubHandler(new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("{\"message\":\"forbidden\"}", Encoding.UTF8, "application/json"),
        });
        using var client = new GitHubRestClient("dummy-token", baseUri: null, handler);

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.PostAsync("repos/octo/repo/issues", new { title = "Fixture issue" }, TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.Forbidden, exception.StatusCode);
        Assert.Contains("REST error 403", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("forbidden", exception.Message, StringComparison.Ordinal);
        Assert.Contains("operation RestPost", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Validation_probe_preserves_error_response_without_creating_a_resource()
    {
        var response = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
        {
            Content = new StringContent(
                """{"message":"Invalid request. Invalid input: data cannot be null."}""",
                Encoding.UTF8,
                "application/json"),
        };
        response.Headers.TryAddWithoutValidation(
            "X-Accepted-GitHub-Permissions",
            "issue_fields=write");
        using var handler = new StubHandler(response);
        using var client = new GitHubRestClient("dummy-token", baseUri: null, handler);

        var result = await client.PostValidationProbeAsync(
            "orgs/example/issue-fields",
            TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.StatusCode);
        Assert.True(result.AcceptsIssueFieldsWrite);
        Assert.True(result.ReportsMissingInput);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal(2, handler.ContentLength);
        Assert.Equal("2026-03-10", handler.ApiVersion);
    }

    [Fact]
    public async Task Rest_post_replays_only_explicit_rejections_and_defers_success_reset()
    {
        var rejected = Response(HttpStatusCode.Forbidden, """{"message":"secondary rate limit"}""");
        rejected.Headers.Add("Retry-After", "9");
        var created = Response(HttpStatusCode.Created, """{"id":42}""");
        created.Headers.Date = DateTimeOffset.UnixEpoch;
        created.Headers.Add("X-RateLimit-Remaining", "0");
        created.Headers.Add("X-RateLimit-Reset", "120");
        using var handler = new SequenceHandler(rejected, created, Response(HttpStatusCode.OK, "{}"));
        var waits = new List<TimeSpan>();
        var messages = new List<string>();
        using var client = new GitHubRestClient("token", null, handler, (delay, _) =>
        {
            waits.Add(delay);
            return Task.CompletedTask;
        }) { OnRetry = messages.Add, Clock = new FixedClock() };
        var result = await client.PostAsync("issues", new { title = "secret" }, TestContext.Current.CancellationToken);
        Assert.Equal(42, result.GetProperty("id").GetInt32());
        Assert.Equal(TimeSpan.FromSeconds(9), Assert.Single(waits));
        Assert.Equal(2, handler.Bodies.Count);
        Assert.Equal(handler.Bodies[0], handler.Bodies[1]);
        await client.GetAsync("issues", TestContext.Current.CancellationToken);
        Assert.Equal([9d, 120], waits.Select(wait => wait.TotalSeconds));
        Assert.Equal(2, messages.Count);
        Assert.All(messages, message => Assert.DoesNotContain("secret", message, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("3901")]
    [InlineData("999999999999999999999999")]
    public async Task Oversized_retry_after_stops_without_shortening_wait(string seconds)
    {
        var response = Response(HttpStatusCode.TooManyRequests, "{}");
        response.Headers.TryAddWithoutValidation("Retry-After", seconds);
        using var handler = new SequenceHandler(response);
        using var client = new GitHubRestClient("token", null, handler, (_, _) => throw new InvalidOperationException());
        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.GetAsync("issues", TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.TooManyRequests, error.StatusCode);
        Assert.Contains("65 minutes", error.Message, StringComparison.Ordinal);
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task Rest_total_budget_stops_at_last_response_and_preserves_correlation()
    {
        var first = Response(HttpStatusCode.Forbidden, """{"message":"API rate limit exceeded"}""");
        first.Headers.Date = DateTimeOffset.UnixEpoch;
        first.Headers.Add("X-RateLimit-Remaining", "0");
        first.Headers.Add("X-RateLimit-Reset", "3600");
        var second = Response(HttpStatusCode.TooManyRequests, "{}");
        second.Headers.Add("Retry-After", "301");
        using var handler = new SequenceHandler(first, second);
        var waits = new List<TimeSpan>();
        using var client = new GitHubRestClient("token", null, handler, (delay, _) =>
        {
            waits.Add(delay);
            return Task.CompletedTask;
        });
        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.PostValidationProbeAsync("orgs/example/issue-fields", TestContext.Current.CancellationToken));
        var diagnostic = Assert.IsType<GitHubRestFailureDiagnostic>(GitHubRestClient.GetFailureDiagnostic(error));
        Assert.Equal(TimeSpan.FromHours(1), Assert.Single(waits));
        Assert.Equal(1, diagnostic.RetryCount);
        Assert.Equal(HttpStatusCode.TooManyRequests, diagnostic.StatusCode);
        Assert.Equal("rate-limit-exhausted", diagnostic.FailureReason);
        Assert.Same(ApiDiagnosticSession.GetAttempt(error), diagnostic.RequestAttempt);
        Assert.Equal(["{}", "{}"], handler.Bodies);
        Assert.Equal(["2026-03-10", "2026-03-10"], handler.Versions);
    }

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"message":"secondary rate limit"}""")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"id":42,"message":"secondary rate limit"}""")]
    [InlineData(HttpStatusCode.Forbidden, """{"message":"Resource not accessible by integration"}""")]
    public async Task Rest_does_not_replay_ambiguous_post_or_permission_error(HttpStatusCode status, string body)
    {
        var response = Response(status, body);
        response.Headers.Add("Retry-After", "10");
        using var handler = new SequenceHandler(response, Response(HttpStatusCode.OK, "{}"));
        var delays = new List<TimeSpan>();
        using var client = new GitHubRestClient("token", null, handler, (delay, _) =>
        {
            Assert.Single(handler.Bodies);
            delays.Add(delay);
            return Task.CompletedTask;
        }) { Clock = new FixedClock() };
        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => client.PostAsync("issues", new { title = "test" }, TestContext.Current.CancellationToken));
        Assert.Equal(status, error.StatusCode);
        Assert.Single(handler.Bodies);
        Assert.Empty(delays);
        await client.GetAsync("issues", TestContext.Current.CancellationToken);
        if (status == HttpStatusCode.Forbidden)
        {
            Assert.Empty(delays);
        }
        else
        {
            Assert.Equal(TimeSpan.FromSeconds(10), Assert.Single(delays));
        }
    }

    private static HttpResponseMessage Response(HttpStatusCode status, string text) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    private sealed class SequenceHandler(params HttpResponseMessage[] responses) : HttpMessageHandler
    {
        public List<string?> Bodies { get; } = [];
        public List<string> Versions { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Versions.Add(request.Headers.GetValues("X-GitHub-Api-Version").Single());
            Bodies.Add(request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            return responses[Bodies.Count - 1];
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                foreach (var response in responses)
                {
                    response.Dispose();
                }
            }
            base.Dispose(disposing);
        }
    }

    private sealed class StubHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }

        public HttpMethod? Method { get; private set; }

        public long? ContentLength { get; private set; }

        public string? ApiVersion { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUri = request.RequestUri;
            Method = request.Method;
            ContentLength = request.Content?.Headers.ContentLength ?? 0;
            ApiVersion = request.Headers.GetValues("X-GitHub-Api-Version").Single();
            return Task.FromResult(response);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                response.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
