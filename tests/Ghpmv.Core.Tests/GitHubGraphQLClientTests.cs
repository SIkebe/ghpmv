using System.Net;
using System.Text;
using System.Text.Json;
using Ghpmv.Core.GitHub;

namespace Ghpmv.Core.Tests;

public class GitHubGraphQLClientTests
{
    private const string ViewerData = """{"data":{"viewer":{"login":"octocat"}}}""";
    private const string PageQuery = "query($first: Int!, $after: String) { items(first: $first, after: $after) { nodes { id } pageInfo { hasNextPage endCursor } } }";

    private static HttpResponseMessage Page(int id, string? endCursor) =>
        JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
        {
            data = new { items = new { nodes = new[] { new { id } }, pageInfo = new { hasNextPage = endCursor is not null, endCursor } } },
        }));

    private static (int First, string? After) PageVariables(string body)
    {
        using var document = JsonDocument.Parse(body);
        var variables = document.RootElement.GetProperty("variables");
        return (variables.GetProperty("first").GetInt32(), variables.GetProperty("after").GetString());
    }

    [Fact]
    public async Task Pagination_retries_only_the_failed_page_and_recovers_to_the_original_cap()
    {
        using var handler = new StubHandler(
            Page(1, "a"),
            JsonResponse(HttpStatusCode.GatewayTimeout, ""),
            JsonResponse(HttpStatusCode.OK, """{"errors":[{"type":"TIMEOUT"}],"data":{"items":{"nodes":[{"id":99}]}}}"""),
            Page(2, "b"), Page(3, "c"), Page(4, "d"), Page(5, "e"), Page(6, "f"), Page(7, "g"), Page(8, null));
        using var client = CreateClient(handler, []);
        var variables = new Dictionary<string, object?> { ["first"] = 9, ["after"] = "start" };
        var ids = new List<int>();
        await foreach (var node in client.QueryPaginatedAsync(PageQuery, variables, "items", cancellationToken: TestContext.Current.CancellationToken))
        {
            ids.Add(node.GetProperty("id").GetInt32());
        }

        Assert.Equal(Enumerable.Range(1, 8), ids);
        Assert.Equal([(9, "start"), (9, "a"), (4, "a"), (2, "a"), (2, "b"), (4, "c"), (4, "d"), (8, "e"), (8, "f"), (9, "g")],
            handler.RequestBodies.Select(PageVariables));
        Assert.Equal(9, variables["first"]);
        Assert.Equal("start", variables["after"]);
    }

    [Theory]
    [InlineData(3, 2)]
    [InlineData(100, 4)]
    public async Task Pagination_stops_on_transport_timeout_at_minimum_within_retry_cap(int first, int attempts)
    {
        using var handler = new TimeoutHandler();
        using var client = new GitHubGraphQLClient("dummy-token", null, handler, (_, _) => Task.CompletedTask);
        var token = TestContext.Current.CancellationToken;
        var error = await Assert.ThrowsAsync<GitHubGraphQLException>(() =>
            client.QueryPaginatedAsync(PageQuery, new { first }, "items", cancellationToken: token).ToListAsync(token).AsTask());
        Assert.Contains("minimum", error.Message, StringComparison.Ordinal);
        Assert.Equal("request-timeout", error.FailureReason);
        Assert.Equal(attempts - 1, error.RetryCount);
        Assert.Equal(attempts, handler.Attempts);
    }

    [Fact]
    public async Task Pagination_uses_the_last_timeout_retry_to_try_one_node_at_the_same_cursor()
    {
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.GatewayTimeout, ""),
            JsonResponse(HttpStatusCode.GatewayTimeout, ""),
            JsonResponse(HttpStatusCode.GatewayTimeout, ""),
            Page(1, null));
        using var client = CreateClient(handler, []);
        var token = TestContext.Current.CancellationToken;
        var nodes = await client.QueryPaginatedAsync(PageQuery, new { first = 50, after = "a" }, "items", cancellationToken: token)
            .ToListAsync(token);
        Assert.Equal(1, Assert.Single(nodes).GetProperty("id").GetInt32());
        Assert.Equal([(50, "a"), (25, "a"), (12, "a"), (1, "a")], handler.RequestBodies.Select(PageVariables));
    }

    [Fact]
    public async Task Pagination_keeps_one_transient_budget_across_rate_limits_and_timeouts()
    {
        var gateway = JsonResponse(HttpStatusCode.GatewayTimeout, "");
        gateway.Headers.Add("Retry-After", "10");
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.BadGateway, ""), gateway,
            JsonResponse(HttpStatusCode.OK, """{"errors":[{"type":"RATE_LIMITED"}]}"""),
            JsonResponse(HttpStatusCode.OK, """{"errors":[{"type":"TIMEOUT"}]}"""),
            JsonResponse(HttpStatusCode.RequestTimeout, ""));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);
        var token = TestContext.Current.CancellationToken;
        var error = await Assert.ThrowsAsync<GitHubGraphQLException>(() =>
            client.QueryPaginatedAsync(PageQuery, new { first = 100 }, "items", cancellationToken: token).ToListAsync(token).AsTask());
        Assert.Equal("request-timeout", error.FailureReason);
        Assert.Equal(4, error.RetryCount);
        Assert.Equal([100, 100, 50, 50, 1], handler.RequestBodies.Select(body => PageVariables(body).First));
        Assert.Equal([1d, 10d, 120d, 4d], delays.Select(delay => delay.TotalSeconds));
    }

    [Theory]
    [InlineData("start")]
    [InlineData("a")]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Pagination_rejects_invalid_cursor_before_yielding_page_nodes(string endCursor)
    {
        using var handler = new StubHandler(Page(1, "a"), Page(2, endCursor));
        using var client = CreateClient(handler, []);
        var ids = new List<int>();
        var error = await Assert.ThrowsAsync<GitHubGraphQLException>(async () =>
        {
            await foreach (var node in client.QueryPaginatedAsync(
                PageQuery.Replace("$after", "$cursor", StringComparison.Ordinal), new { first = 10, cursor = "start" },
                "items", "cursor", TestContext.Current.CancellationToken))
            {
                ids.Add(node.GetProperty("id").GetInt32());
            }
        });
        Assert.Contains("endCursor", error.Message, StringComparison.Ordinal);
        Assert.Equal([1], ids);
        Assert.Equal(2, handler.RequestBodies.Count);
    }

    [Fact]
    public async Task Pagination_cancellation_during_timeout_backoff_prevents_another_send()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.GatewayTimeout, ""));
        using var client = new GitHubGraphQLClient("dummy-token", null, handler, (_, token) =>
        {
            cancellation.Cancel();
            return Task.FromCanceled(token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.QueryPaginatedAsync(PageQuery, new { first = 10 }, "items", cancellationToken: cancellation.Token)
                .ToListAsync(cancellation.Token).AsTask());
        Assert.Single(handler.RequestBodies);
    }

    [Fact]
    public async Task Pagination_does_not_restart_the_rate_limit_budget_after_shrinking()
    {
        static HttpResponseMessage Limited() => JsonResponse(HttpStatusCode.TooManyRequests, "");
        using var handler = new StubHandler(Limited(), Limited(), Limited(),
            JsonResponse(HttpStatusCode.GatewayTimeout, ""), Limited(), Limited(), Limited());
        using var client = CreateClient(handler, []);
        var token = TestContext.Current.CancellationToken;
        var error = await Assert.ThrowsAsync<GitHubGraphQLException>(() =>
            client.QueryPaginatedAsync(PageQuery, new { first = 10 }, "items", cancellationToken: token).ToListAsync(token).AsTask());
        Assert.Equal("rate-limit-exhausted", error.FailureReason);
        Assert.Equal([10, 10, 10, 10, 5, 5, 5], handler.RequestBodies.Select(body => PageVariables(body).First));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void Constructor_rejects_empty_token(string token)
    {
        Assert.Throws<ArgumentException>(() => new GitHubGraphQLClient(token));
    }

    [Fact]
    public void Constructor_rejects_null_token()
    {
        Assert.Throws<ArgumentNullException>(() => new GitHubGraphQLClient(null!));
    }

    [Fact]
    public async Task QueryAsync_rejects_empty_query()
    {
        using var client = new GitHubGraphQLClient("dummy-token");

        await Assert.ThrowsAsync<ArgumentException>(
            () => client.QueryAsync("", cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Requests_enable_the_issue_fields_preview()
    {
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK, ViewerData));
        using var client = CreateClient(handler, []);

        await client.QueryAsync(
            "query { viewer { login } }",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(["issue_fields"], Assert.Single(handler.GraphQlFeatures));
    }

    [Theory]
    [InlineData("https://api.tenant.ghe.com", "https://api.tenant.ghe.com/graphql")]
    [InlineData("https://api.tenant.ghe.com/", "https://api.tenant.ghe.com/graphql")]
    [InlineData("https://api.tenant.ghe.com/graphql", "https://api.tenant.ghe.com/graphql")]
    [InlineData("https://api.tenant.ghe.com/graphql/", "https://api.tenant.ghe.com/graphql")]
    [InlineData(" https://api.github.com/graphql ", "https://api.github.com/graphql")]
    [InlineData("http://localhost:8080", "http://localhost:8080/graphql")]
    public void NormalizeBaseUrl_appends_graphql_when_missing(string input, string expected)
    {
        Assert.Equal(new Uri(expected), GitHubGraphQLClient.NormalizeBaseUrl(input));
    }

    [Theory]
    [InlineData("api.tenant.ghe.com")]
    [InlineData("ftp://api.tenant.ghe.com")]
    [InlineData("http://api.tenant.ghe.com")]
    [InlineData("not a url")]
    public void NormalizeBaseUrl_rejects_invalid_or_insecure_non_loopback_urls(string input)
    {
        Assert.Throws<FormatException>(() => GitHubGraphQLClient.NormalizeBaseUrl(input));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void NormalizeBaseUrl_rejects_empty_input(string input)
    {
        Assert.Throws<ArgumentException>(() => GitHubGraphQLClient.NormalizeBaseUrl(input));
    }

    [Fact]
    public async Task Forbidden_with_RetryAfter_waits_and_retries()
    {
        var forbidden = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Content = new StringContent("""{"message":"rate limited"}""", Encoding.UTF8, "application/json"),
        };
        forbidden.Headers.Add("Retry-After", "7");

        using var handler = new StubHandler(forbidden, JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var login = await client.GetViewerLoginAsync(TestContext.Current.CancellationToken);

        Assert.Equal("octocat", login);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Equal([TimeSpan.FromSeconds(7)], delays);
    }

    [Fact]
    public async Task Secondary_rate_limit_uses_exponential_backoff()
    {
        var secondary = """{"message":"You have exceeded a secondary rate limit. Please wait a few minutes before you try again."}""";
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.Forbidden, secondary),
            JsonResponse(HttpStatusCode.Forbidden, secondary),
            JsonResponse(HttpStatusCode.Forbidden, secondary),
            JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        var retryMessages = new List<string>();
        using var client = CreateClient(handler, delays);
        client.OnRetry = retryMessages.Add;

        var login = await client.GetViewerLoginAsync(TestContext.Current.CancellationToken);

        Assert.Equal("octocat", login);
        Assert.Equal(4, handler.RequestBodies.Count);
        Assert.Equal([TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4)], delays);
        Assert.Equal(3, retryMessages.Count);
        Assert.All(retryMessages, m => Assert.Contains("Secondary rate limit", m, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Server_errors_retry_three_times_then_throw_with_status()
    {
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.BadGateway, "bad gateway"),
            JsonResponse(HttpStatusCode.BadGateway, "bad gateway"),
            JsonResponse(HttpStatusCode.BadGateway, "bad gateway"),
            JsonResponse(HttpStatusCode.BadGateway, "bad gateway"));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(
            () => client.GetViewerLoginAsync(TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
        Assert.Equal(4, handler.RequestBodies.Count);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)], delays);
    }

    [Fact]
    public async Task GraphQL_errors_are_surfaced_with_errors_json_and_type()
    {
        var body = """{"data":null,"errors":[{"type":"NOT_FOUND","message":"Could not resolve to an Organization."}]}""";
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK, body));
        using var client = CreateClient(handler, []);

        var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(
            () => client.QueryAsync("query { nothing }", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal("NOT_FOUND", exception.ErrorType);
        Assert.NotNull(exception.ErrorsJson);
        Assert.Contains("Could not resolve to an Organization.", exception.ErrorsJson, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.OK, exception.StatusCode);
    }

    [Fact]
    public async Task Create_graphql_error_with_possible_side_effect_is_ambiguous()
    {
        const string body = """{"data":{"createThing":{"thing":null}},"errors":[{"type":"INTERNAL","message":"Child field failed"}]}""";
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK, body));
        using var client = CreateClient(handler, []);

        await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { thing { id } } }",
                requiredResultPath: "thing.id",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_known_pre_side_effect_validation_error_is_definitive()
    {
        const string body = """{"data":null,"errors":[{"type":"BAD_USER_INPUT","message":"Invalid input"}]}""";
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK, body));
        using var client = CreateClient(handler, []);

        var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { thing { id } } }",
                requiredResultPath: "thing.id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.IsNotType<AmbiguousMutationResultException>(exception);
        Assert.Equal("BAD_USER_INPUT", exception.ErrorType);
    }

    [Fact]
    public async Task Create_partial_payload_with_known_error_type_is_ambiguous()
    {
        const string body = """{"data":{"createThing":{"thing":null}},"errors":[{"type":"FORBIDDEN","message":"Child field forbidden"}]}""";
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK, body));
        using var client = CreateClient(handler, []);

        await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { thing { id } } }",
                requiredResultPath: "thing.id",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Create_null_operation_payload_with_known_error_type_is_ambiguous()
    {
        const string body = """{"data":{"createThing":null},"errors":[{"type":"FORBIDDEN","message":"Child field forbidden"}]}""";
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK, body));
        using var client = CreateClient(handler, []);

        await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { thing { id } } }",
                requiredResultPath: "thing.id",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task QueryPaginatedAsync_enumerates_all_nodes_across_pages()
    {
        var page1 = """
            {"data":{"organization":{"projectsV2":{
              "nodes":[{"title":"P1"},{"title":"P2"}],
              "pageInfo":{"hasNextPage":true,"endCursor":"CURSOR-1"}}}}}
            """;
        var page2 = """
            {"data":{"organization":{"projectsV2":{
              "nodes":[{"title":"P3"}],
              "pageInfo":{"hasNextPage":false,"endCursor":null}}}}}
            """;
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, page1),
            JsonResponse(HttpStatusCode.OK, page2));
        using var client = CreateClient(handler, []);

        var titles = new List<string?>();
        await foreach (var node in client.QueryPaginatedAsync(
            "query($login: String!, $after: String) { organization(login: $login) { projectsV2(first: 2, after: $after) { nodes { title } pageInfo { hasNextPage endCursor } } } }",
            new { login = "gpm-source" },
            "organization.projectsV2",
            cancellationToken: TestContext.Current.CancellationToken))
        {
            titles.Add(node.GetProperty("title").GetString());
        }

        Assert.Equal(["P1", "P2", "P3"], titles);
        Assert.Equal(2, handler.RequestBodies.Count);

        // First request sends a null cursor; second one carries the endCursor of page 1.
        using var first = JsonDocument.Parse(handler.RequestBodies[0]);
        Assert.Equal(JsonValueKind.Null, first.RootElement.GetProperty("variables").GetProperty("after").ValueKind);
        Assert.Equal("gpm-source", first.RootElement.GetProperty("variables").GetProperty("login").GetString());

        using var second = JsonDocument.Parse(handler.RequestBodies[1]);
        Assert.Equal("CURSOR-1", second.RootElement.GetProperty("variables").GetProperty("after").GetString());
    }

    [Fact]
    public async Task QueryPaginatedAsync_accepts_empty_nodes_and_continues_when_more_pages_exist()
    {
        const string page1 = """{"data":{"items":{"nodes":[],"pageInfo":{"hasNextPage":true,"endCursor":"CURSOR-1"}}}}""";
        const string page2 = """{"data":{"items":{"nodes":[{"id":"item-1"}],"pageInfo":{"hasNextPage":true,"endCursor":"CURSOR-2"}}}}""";
        const string page3 = """{"data":{"items":{"nodes":[],"pageInfo":{"hasNextPage":false,"endCursor":null}}}}""";
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, page1),
            JsonResponse(HttpStatusCode.OK, page2),
            JsonResponse(HttpStatusCode.OK, page3));
        using var client = CreateClient(handler, []);

        var ids = new List<string?>();
        await foreach (var node in client.QueryPaginatedAsync(
            "query($after: String) { items(after: $after) { nodes { id } pageInfo { hasNextPage endCursor } } }",
            variables: null,
            "items",
            cancellationToken: TestContext.Current.CancellationToken))
        {
            ids.Add(node.GetProperty("id").GetString());
        }

        Assert.Equal(["item-1"], ids);
        Assert.Equal(3, handler.RequestBodies.Count);
        using var last = JsonDocument.Parse(handler.RequestBodies[2]);
        Assert.Equal("CURSOR-2", last.RootElement.GetProperty("variables").GetProperty("after").GetString());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("null", false)]
    [InlineData("null", true)]
    [InlineData("{}", false)]
    [InlineData("{}", true)]
    [InlineData("\"invalid\"", false)]
    [InlineData("\"invalid\"", true)]
    [InlineData("1", false)]
    [InlineData("1", true)]
    [InlineData("true", false)]
    [InlineData("true", true)]
    public async Task QueryPaginatedAsync_rejects_invalid_nodes_without_returning_partial_success(
        string? nodesJson, bool afterValidPage)
    {
        var nodesProperty = nodesJson is null ? "" : $"\"nodes\":{nodesJson},";
        var invalidPage = $$"""
            {
              "data": {
                "items": {
                  {{nodesProperty}}
                  "pageInfo": {"hasNextPage":false,"endCursor":null}
                }
              }
            }
            """;
        using var handler = afterValidPage
            ? new StubHandler(
                JsonResponse(HttpStatusCode.OK, """{"data":{"items":{"nodes":[{"id":"item-1"}],"pageInfo":{"hasNextPage":true,"endCursor":"CURSOR-1"}}}}"""),
                JsonResponse(HttpStatusCode.OK, invalidPage))
            : new StubHandler(JsonResponse(HttpStatusCode.OK, invalidPage));
        using var client = CreateClient(handler, []);
        var ids = new List<string?>();

        var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(async () =>
        {
            await foreach (var node in client.QueryPaginatedAsync(
                "query($after: String) { items(after: $after) { nodes { id } pageInfo { hasNextPage endCursor } } }",
                variables: null,
                "items",
                cancellationToken: TestContext.Current.CancellationToken))
            {
                ids.Add(node.GetProperty("id").GetString());
            }
        });

        Assert.Contains("Connection 'items'", exception.Message, StringComparison.Ordinal);
        Assert.Contains("'nodes' array", exception.Message, StringComparison.Ordinal);
        Assert.Equal(afterValidPage ? 1 : 0, ids.Count);
        Assert.Equal(afterValidPage ? 2 : 1, handler.RequestBodies.Count);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("\"invalid\"")]
    public async Task QueryPaginatedAsync_rejects_non_object_connections(string connectionJson)
    {
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, $$"""{"data":{"items": {{connectionJson}} } }"""));
        using var client = CreateClient(handler, []);

        var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(async () =>
        {
            await foreach (var _ in client.QueryPaginatedAsync(
                "query($after: String) { items(after: $after) { nodes { id } pageInfo { hasNextPage endCursor } } }",
                variables: null,
                "items",
                cancellationToken: TestContext.Current.CancellationToken))
            {
                Assert.Fail("An invalid connection must not yield nodes.");
            }
        });

        Assert.Contains("Connection 'items'", exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.RequestBodies);
    }

    [Fact]
    public async Task Primary_rate_limit_exhaustion_waits_before_next_send()
    {
        var reset = DateTimeOffset.UnixEpoch.AddSeconds(30).ToUnixTimeSeconds();
        var response = JsonResponse(HttpStatusCode.OK, ViewerData);
        response.Headers.Add("X-RateLimit-Remaining", "0");
        response.Headers.Add("X-RateLimit-Reset", reset.ToString(System.Globalization.CultureInfo.InvariantCulture));

        using var handler = new StubHandler(response, JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = new GitHubGraphQLClient("token", null, handler, (delay, _) =>
        {
            Assert.Single(handler.RequestBodies);
            delays.Add(delay);
            return Task.CompletedTask;
        }) { Clock = new FixedClock() };

        var login = await client.GetViewerLoginAsync(TestContext.Current.CancellationToken);

        Assert.Equal("octocat", login);
        Assert.Empty(delays);
        await client.GetViewerLoginAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromSeconds(30), Assert.Single(delays));
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch;
    }

    [Fact]
    public async Task Repeated_retry_after_is_bounded_and_increases_even_when_header_is_constant()
    {
        using var handler = new StubHandler([.. Enumerable.Range(0, 6).Select(_ =>
        {
            var response = JsonResponse(HttpStatusCode.Forbidden, """{"message":"rate limited"}""");
            response.Headers.Add("Retry-After", "7");
            return response;
        })]);
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);
        var error = await Assert.ThrowsAsync<GitHubGraphQLException>(
            () => client.GetViewerLoginAsync(TestContext.Current.CancellationToken));
        Assert.Equal(5, error.RetryCount);
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
        Assert.Equal([7d, 14, 28, 56, 112], delays.Select(delay => delay.TotalSeconds));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("invalid")]
    [InlineData("Thu, 01 Jan 1970 00:00:00 GMT")]
    public async Task Unusable_retry_after_on_429_never_causes_immediate_replay(string header)
    {
        var response = JsonResponse(HttpStatusCode.TooManyRequests, "{}");
        response.Headers.Date = DateTimeOffset.UnixEpoch;
        response.Headers.TryAddWithoutValidation("Retry-After", header);
        using var handler = new StubHandler(response, JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);
        await client.GetViewerLoginAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TimeSpan.FromMinutes(1), Assert.Single(delays));
    }

    [Fact]
    public async Task Successful_create_is_not_lost_when_next_send_exceeds_wait_budget()
    {
        var response = JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"id":"created"}}}""");
        response.Headers.Add("X-RateLimit-Remaining", "0");
        response.Headers.Add("X-RateLimit-Reset", "99999999999999999999999");
        using var handler = new StubHandler(response);
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);
        var result = await client.MutationAsync("createThing", "mutation { createThing { id } }",
            requiredResultPath: "id", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("created", result.GetProperty("createThing").GetProperty("id").GetString());
        var error = await Assert.ThrowsAsync<GitHubGraphQLException>(
            () => client.GetViewerLoginAsync(TestContext.Current.CancellationToken));
        Assert.Null(error.RequestAttempt);
        Assert.Equal("rate-limit-exhausted", error.FailureReason);
        Assert.Single(handler.RequestBodies);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task Graphql_rate_error_honors_later_of_reset_and_http_date_using_server_clock()
    {
        var response = JsonResponse(HttpStatusCode.OK, """{"data":null,"errors":[{"type":"RATE_LIMITED"}]}""");
        response.Headers.Date = DateTimeOffset.UnixEpoch;
        response.Headers.Add("Retry-After", "Thu, 01 Jan 1970 00:00:20 GMT");
        response.Headers.Add("X-RateLimit-Remaining", "0");
        response.Headers.Add("X-RateLimit-Reset", "35");
        using var handler = new StubHandler(response, JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);
        Assert.Equal("octocat", await client.GetViewerLoginAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(35), Assert.Single(delays));
    }

    [Fact]
    public async Task Rate_wait_budget_spans_http_and_graphql_errors()
    {
        const string error = """{"errors":[{"type":"RATE_LIMITED","message":"secret"}]}""";
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.TooManyRequests, error), JsonResponse(HttpStatusCode.OK, error),
            JsonResponse(HttpStatusCode.TooManyRequests, error), JsonResponse(HttpStatusCode.OK, error),
            JsonResponse(HttpStatusCode.TooManyRequests, error), JsonResponse(HttpStatusCode.OK, error));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);
        var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(
            () => client.GetViewerLoginAsync(TestContext.Current.CancellationToken));
        Assert.Equal([1d, 2, 4, 8, 16], delays.Select(delay => delay.TotalMinutes));
        Assert.Equal(6, handler.RequestBodies.Count);
        Assert.Equal(5, exception.RetryCount);
        Assert.Equal("RATE_LIMITED", exception.ErrorType);
        Assert.Equal("rate-limit-exhausted", exception.FailureReason);
        Assert.NotNull(exception.RequestAttempt);
        Assert.DoesNotContain("secret", exception.Message, StringComparison.Ordinal);
        var summary = Ghpmv.Cli.ImportFailureDiagnostics.FormatExceptionForReport(exception);
        Assert.Contains("5 waits or 65 minutes", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"data":{"createThing":{"id":"created"}},"errors":[{"type":"RATE_LIMITED"}]}""")]
    [InlineData(HttpStatusCode.OK, """{"errors":[{"type":"RATE_LIMITED"},{"type":"INTERNAL"}]}""")]
    [InlineData(HttpStatusCode.OK, """{"errors":[{"type":"RATE_LIMITED"},{"type":"INTERNAL"}]}""", false)]
    [InlineData(HttpStatusCode.Forbidden, """{"errors":[{"type":"RATE_LIMITED"},{"type":"INTERNAL"}]}""", false)]
    [InlineData(HttpStatusCode.OK, """{"data":{}}""")]
    [InlineData(HttpStatusCode.OK, """{"data":{"createThing":{"id":null}}}""")]
    [InlineData(HttpStatusCode.OK, "{")]
    [InlineData(HttpStatusCode.TooManyRequests, """{"data":{"createThing":{"id":"created"}}}""")]
    [InlineData(HttpStatusCode.ServiceUnavailable, """{"message":"secondary rate limit"}""")]
    public async Task Rate_headers_never_replay_uncertain_creates(HttpStatusCode status, string body, bool retryAfter = true)
    {
        var response = JsonResponse(status, body);
        if (retryAfter)
        {
            response.Headers.Add("Retry-After", "30");
        }
        using var handler = new StubHandler(response, JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = new GitHubGraphQLClient("token", null, handler, (delay, _) =>
        {
            Assert.Single(handler.RequestBodies);
            delays.Add(delay);
            return Task.CompletedTask;
        }) { Clock = new FixedClock() };
        await Assert.ThrowsAsync<AmbiguousMutationResultException>(() => client.MutationAsync(
            "createThing", "mutation { createThing { id } }", requiredResultPath: "id",
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Single(handler.RequestBodies);
        Assert.Empty(delays);
        Assert.Equal("octocat", await client.GetViewerLoginAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(retryAfter ? 30 : 60), Assert.Single(delays));
    }

    [Fact]
    public async Task Forbidden_secondary_limit_without_create_data_defers_wait_without_replaying()
    {
        var response = JsonResponse(HttpStatusCode.OK,
            """{"data":null,"errors":[{"type":"FORBIDDEN","message":"You have exceeded a secondary rate limit."}]}""");
        response.Headers.Add("Retry-After", "30");
        using var handler = new StubHandler(response, JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = new GitHubGraphQLClient("token", null, handler, (delay, _) =>
        {
            Assert.Single(handler.RequestBodies);
            delays.Add(delay);
            return Task.CompletedTask;
        }) { Clock = new FixedClock() };

        var error = await Assert.ThrowsAsync<GitHubGraphQLException>(() => client.MutationAsync(
            "createThing", "mutation { createThing { id } }", requiredResultPath: "id",
            cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal("FORBIDDEN", error.ErrorType);
        Assert.Empty(delays);
        Assert.Equal("octocat", await client.GetViewerLoginAsync(TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(30), Assert.Single(delays));
    }

    [Fact]
    public async Task Cancellation_during_rate_wait_does_not_send_again()
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK,
            """{"errors":[{"message":"You have exceeded a secondary rate limit."}]}"""));
        using var client = new GitHubGraphQLClient("token", null, handler, (_, token) =>
        {
            cts.Cancel();
            return Task.FromCanceled(token);
        });
        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetViewerLoginAsync(cts.Token));
        Assert.Equal(cts.Token, exception.CancellationToken);
        Assert.Single(handler.RequestBodies);
    }

    [Fact]
    public async Task Successful_create_returns_before_primary_rate_limit_wait()
    {
        var response = JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"thing":{"id":"created"}}}}""");
        response.Headers.Add("X-RateLimit-Remaining", "0");
        response.Headers.Add(
            "X-RateLimit-Reset",
            DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var handler = new StubHandler(response);
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var data = await client.MutationAsync(
            "createThing",
            "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { thing { id } } }",
            requiredResultPath: "thing.id",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("created", data.GetProperty("createThing").GetProperty("thing").GetProperty("id").GetString());
        Assert.Empty(delays);
    }

    private static GitHubGraphQLClient CreateClient(StubHandler handler, List<TimeSpan> delays)
        => new("dummy-token", baseUrl: null, handler, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

    [Fact]
    public async Task Mutation_without_required_result_path_is_rejected_before_sending()
    {
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK, """{"data":{"updateThing":{"id":"updated"}}}"""));
        using var client = CreateClient(handler, []);

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => client.MutationAsync(
                "updateThing",
                "mutation($clientMutationId: String!) { updateThing(input: { clientMutationId: $clientMutationId }) { id } }",
                retryPolicy: MutationRetryPolicy.Idempotent,
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Empty(handler.RequestBodies);
    }

    [Fact]
    public async Task Temporary_conflict_errors_are_retried()
    {
        const string conflict = """{"data":null,"errors":[{"type":"UNPROCESSABLE","message":"Your attempt to move this item created a temporary conflict. Please try again."}]}""";
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, conflict),
            JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var login = await client.GetViewerLoginAsync(TestContext.Current.CancellationToken);

        Assert.Equal("octocat", login);
        Assert.Equal([TimeSpan.FromSeconds(1)], delays);
    }

    [Fact]
    public async Task Internal_graphql_errors_are_retried_for_queries()
    {
        const string internalError = """{"data":null,"errors":[{"message":"Something went wrong while executing your query. Please include a request ID when reporting this issue."}]}""";
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, internalError),
            JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var login = await client.GetViewerLoginAsync(TestContext.Current.CancellationToken);

        Assert.Equal("octocat", login);
        Assert.Equal([TimeSpan.FromSeconds(1)], delays);
    }

    [Fact]
    public async Task Internal_graphql_error_is_not_retried_for_create_mutation()
    {
        const string internalError = """{"data":null,"errors":[{"message":"Something went wrong while executing your query. Please include a request ID when reporting this issue."}]}""";
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, internalError),
            JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"id":"duplicate"}}}"""));
        using var client = CreateClient(handler, []);

        await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { id } }",
                requiredResultPath: "id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Single(handler.RequestBodies);
    }

    [Fact]
    public async Task Create_temporary_conflict_with_mutation_payload_is_ambiguous()
    {
        const string conflict = """{"data":{"createThing":{"thing":null}},"errors":[{"type":"UNPROCESSABLE","message":"A child field created a temporary conflict. Please try again."}]}""";
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, conflict),
            JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"thing":{"id":"duplicate"}}}}"""));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { thing { id } } }",
                requiredResultPath: "thing.id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Single(handler.RequestBodies);
        Assert.Empty(delays);
    }

    [Fact]
    public async Task Create_mutation_transport_failure_is_not_retried()
    {
        using var handler = new FlakyHandler(
            failuresBeforeSuccess: int.MaxValue,
            () => JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"id":"created"}}}"""));
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, (_, _) => Task.CompletedTask);

        var exception = await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($name: String!, $clientMutationId: String!) { createThing(input: { name: $name, clientMutationId: $clientMutationId }) { id } }",
                new { name = "secret-name" },
                target: "target-project",
                requiredResultPath: "id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(1, handler.Attempts);
        Assert.Equal("mutation", exception.OperationName);
        Assert.Equal("target-project", exception.Target);
        Assert.NotEmpty(exception.ClientMutationId);
        Assert.Null(exception.StatusCode);
        Assert.DoesNotContain("secret-name", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_mutation_server_error_is_not_retried()
    {
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.BadGateway, "bad gateway"),
            JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"id":"duplicate"}}}"""));
        using var client = CreateClient(handler, []);

        var exception = await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { id } }",
                requiredResultPath: "id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(HttpStatusCode.BadGateway, exception.StatusCode);
        Assert.Single(handler.RequestBodies);
    }

    [Fact]
    public async Task Create_mutation_timeout_is_ambiguous_and_not_retried()
    {
        using var handler = new TimeoutHandler();
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, (_, _) => Task.CompletedTask);

        await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { id } }",
                requiredResultPath: "id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task Create_mutation_malformed_success_response_is_ambiguous_and_not_retried()
    {
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, """{"data":"""),
            JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"id":"duplicate"}}}"""));
        using var client = CreateClient(handler, []);

        await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { id } }",
                requiredResultPath: "id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Single(handler.RequestBodies);
    }

    [Theory]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":{}}""")]
    [InlineData("""{"data":{"createThing":null}}""")]
    [InlineData("""{"data":{"createThing":{}}}""")]
    public async Task Create_mutation_incomplete_success_response_is_ambiguous(string responseBody)
    {
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK, responseBody));
        using var client = CreateClient(handler, []);

        var exception = await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { id } }",
                requiredResultPath: "id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Contains(exception.AttemptedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture), exception.Message, StringComparison.Ordinal);
        Assert.Single(handler.RequestBodies);
    }

    [Fact]
    public async Task Create_mutation_missing_required_nested_result_is_ambiguous()
    {
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"thing":null}}}"""));
        using var client = CreateClient(handler, []);

        await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { thing { id } } }",
                requiredResultPath: "thing.id",
                cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Idempotent_mutation_retries_malformed_success_response()
    {
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, """{"data":"""),
            JsonResponse(HttpStatusCode.OK, """{"data":{"updateThing":{"id":"updated"}}}"""));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var data = await client.MutationAsync(
            "updateThing",
            "mutation($clientMutationId: String!) { updateThing(input: { clientMutationId: $clientMutationId }) { id } }",
            retryPolicy: MutationRetryPolicy.Idempotent,
            requiredResultPath: "id",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("updated", data.GetProperty("updateThing").GetProperty("id").GetString());
        Assert.Equal([TimeSpan.FromSeconds(1)], delays);
        Assert.Equal(2, handler.RequestBodies.Count);
    }

    [Fact]
    public async Task Idempotent_mutation_retries_structurally_incomplete_success_response()
    {
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, """{"data":{"updateThing":{"thing":null}}}"""),
            JsonResponse(HttpStatusCode.OK, """{"data":{"updateThing":{"thing":{"id":"updated"}}}}"""));
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var data = await client.MutationAsync(
            "updateThing",
            "mutation($clientMutationId: String!) { updateThing(input: { clientMutationId: $clientMutationId }) { thing { id } } }",
            retryPolicy: MutationRetryPolicy.Idempotent,
            requiredResultPath: "thing.id",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("updated", data.GetProperty("updateThing").GetProperty("thing").GetProperty("id").GetString());
        Assert.Equal([TimeSpan.FromSeconds(1)], delays);
        Assert.Equal(2, handler.RequestBodies.Count);
    }

    [Fact]
    public async Task Idempotent_mutation_retries_transport_failures()
    {
        using var handler = new FlakyHandler(
            failuresBeforeSuccess: 2,
            () => JsonResponse(HttpStatusCode.OK, """{"data":{"updateThing":{"id":"updated"}}}"""));
        var delays = new List<TimeSpan>();
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var data = await client.MutationAsync(
            "updateThing",
            "mutation($clientMutationId: String!) { updateThing(input: { clientMutationId: $clientMutationId }) { id } }",
            retryPolicy: MutationRetryPolicy.Idempotent,
            requiredResultPath: "id",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("updated", data.GetProperty("updateThing").GetProperty("id").GetString());
        Assert.Equal(3, handler.Attempts);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], delays);
    }

    [Fact]
    public async Task Create_mutation_retries_explicit_temporary_conflict_with_same_client_mutation_id()
    {
        const string conflict = """{"data":null,"errors":[{"type":"UNPROCESSABLE","message":"Temporary conflict. Please try again."}]}""";
        using var handler = new StubHandler(
            JsonResponse(HttpStatusCode.OK, conflict),
            JsonResponse(HttpStatusCode.OK, """{"data":{"createThing":{"id":"created"}}}"""));
        using var client = CreateClient(handler, []);

        var data = await client.MutationAsync(
            "createThing",
            "mutation($clientMutationId: String!) { createThing(input: { clientMutationId: $clientMutationId }) { id } }",
            requiredResultPath: "id",
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("created", data.GetProperty("createThing").GetProperty("id").GetString());
        Assert.Equal(2, handler.RequestBodies.Count);
        using var first = JsonDocument.Parse(handler.RequestBodies[0]);
        using var second = JsonDocument.Parse(handler.RequestBodies[1]);
        Assert.Equal(
            first.RootElement.GetProperty("variables").GetProperty("clientMutationId").GetString(),
            second.RootElement.GetProperty("variables").GetProperty("clientMutationId").GetString());
    }

    [Fact]
    public async Task Transient_network_errors_are_retried_with_backoff()
    {
        using var handler = new FlakyHandler(
            failuresBeforeSuccess: 2,
            () => JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        var login = await client.GetViewerLoginAsync(TestContext.Current.CancellationToken);

        Assert.Equal("octocat", login);
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], delays);
    }

    [Fact]
    public async Task Persistent_network_errors_throw_after_retry_budget()
    {
        using var handler = new FlakyHandler(
            failuresBeforeSuccess: int.MaxValue,
            () => JsonResponse(HttpStatusCode.OK, ViewerData));
        var delays = new List<TimeSpan>();
        using var client = new GitHubGraphQLClient("dummy-token", baseUrl: null, handler, (delay, _) =>
        {
            delays.Add(delay);
            return Task.CompletedTask;
        });

        await Assert.ThrowsAsync<GitHubGraphQLException>(
            () => client.GetViewerLoginAsync(TestContext.Current.CancellationToken));
        Assert.Equal(3, delays.Count);
    }

    private sealed class FlakyHandler(int failuresBeforeSuccess, Func<HttpResponseMessage> onSuccess) : HttpMessageHandler
    {
        private int _attempts;

        public int Attempts => _attempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _attempts++;
            return _attempts <= failuresBeforeSuccess
                ? Task.FromException<HttpResponseMessage>(new HttpRequestException("The response ended prematurely."))
                : Task.FromResult(onSuccess());
        }
    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Attempts++;
            return Task.FromException<HttpResponseMessage>(new TaskCanceledException("The request timed out."));
        }
    }

    [Theory]
    [InlineData("""{"createProjectV2Field":null}""", "graphql-error-with-mutation-payload")]
    [InlineData("""{"createProjectV2Field":{"projectV2Field":null}}""", "graphql-error-with-mutation-payload")]
    [InlineData("null", "graphql-error-with-uncertain-side-effect")]
    public async Task Ambiguous_graphql_errors_reach_saved_diagnostics_without_sensitive_values(
        string data,
        string expectedReason)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-graphql-diagnostics-").FullName;
        var body = $$"""
            {
              "data":{{data}},
              "errors":[
                {
                  "type":"INTERNAL",
                  "message":"Something went wrong while executing your query: secret-server-value",
                  "path":["createProjectV2Field","projectV2Field","configuration","iterations",0,"title"],
                  "extensions":{"token":"secret-extension-value"}
                },
                {
                  "type":"secret-type-value",
                  "message":"Invalid iteration secret-input-value",
                  "path":["secret-path-value"]
                }
              ]
            }
            """;
        using var response = JsonResponse(HttpStatusCode.OK, body);
        response.Headers.Add("X-GitHub-Request-Id", "ABCD:1234:5678:9ABC:01234567");
        using var handler = new StubHandler(response);
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        try
        {
            var exception = await Assert.ThrowsAsync<AmbiguousMutationResultException>(
                () => client.MutationAsync(
                    "createProjectV2Field",
                    """
                    mutation($name: String!, $clientMutationId: String!) {
                      createProjectV2Field(input: {name: $name, clientMutationId: $clientMutationId}) {
                        projectV2Field { configuration { iterations { title } } }
                      }
                    }
                    """,
                    new { name = "secret-input-value" },
                    requiredResultPath: "projectV2Field.id",
                    cancellationToken: cancellationToken));
            Assert.Equal("INTERNAL", exception.ErrorType);
            Assert.NotNull(exception.ErrorsJson);
            Assert.Contains("GitHub reported an internal error while executing the query.", exception.Message, StringComparison.Ordinal);
            Assert.Contains("Server message redacted (unrecognized format).", exception.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret-", exception.ToString(), StringComparison.Ordinal);
            Assert.Single(handler.RequestBodies);
            Assert.Empty(delays);

            var diagnostics = new Ghpmv.Cli.ImportFailureDiagnostics("target", "organization", null, false);
            await diagnostics.SaveFailureAsync(directory, exception, cancellationToken);
            var json = await File.ReadAllTextAsync(
                Path.Combine(directory, Ghpmv.Cli.ImportFailureDiagnostics.FileName), cancellationToken);
            Assert.DoesNotContain("secret-", json, StringComparison.Ordinal);
            using var report = JsonDocument.Parse(json);
            var detail = Assert.Single(report.RootElement.GetProperty("exceptions").EnumerateArray());
            Assert.Equal("200 OK", detail.GetProperty("statusCode").GetString());
            Assert.Equal("ABCD:1234:5678:9ABC:01234567", detail.GetProperty("requestId").GetString());
            Assert.Equal(expectedReason, detail.GetProperty("failureReason").GetString());
            var errors = detail.GetProperty("graphQlErrors").EnumerateArray().ToArray();
            Assert.Equal(2, errors.Length);
            Assert.Equal("INTERNAL", errors[0].GetProperty("type").GetString());
            Assert.Equal("GitHub reported an internal error while executing the query.",
                errors[0].GetProperty("message").GetString());
            Assert.Equal(
                ["createProjectV2Field", "projectV2Field", "configuration", "iterations", "0", "title"],
                errors[0].GetProperty("path").EnumerateArray().Select(segment => segment.GetString()));
            Assert.Equal("[redacted]", errors[1].GetProperty("type").GetString());
            Assert.Equal("Server message redacted (unrecognized format).", errors[1].GetProperty("message").GetString());
            Assert.Equal("[redacted]", errors[1].GetProperty("path")[0].GetString());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "not json", "http-server-error")]
    [InlineData(HttpStatusCode.OK, "{", "malformed-response")]
    [InlineData(HttpStatusCode.OK, """{"data":{}}""", "missing-mutation-result")]
    [InlineData(HttpStatusCode.OK, "null", "missing-mutation-result")]
    public async Task Ambiguous_response_metadata_is_preserved_without_retry(
        HttpStatusCode status,
        string body,
        string reason)
    {
        using var response = JsonResponse(status, body);
        response.Headers.Add("X-GitHub-Request-Id", "ABCD:1234:5678:9ABC:01234567");
        using var handler = new StubHandler(response);
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var exception = await Assert.ThrowsAsync<AmbiguousMutationResultException>(
            () => client.MutationAsync(
                "createThing",
                "mutation($clientMutationId: String!) { createThing { id } }",
                requiredResultPath: "id",
                cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(status, exception.StatusCode);
        Assert.Equal("ABCD:1234:5678:9ABC:01234567", exception.RequestId);
        Assert.Equal(reason, exception.FailureReason);
        Assert.Empty(exception.GraphQlErrors);
        Assert.Single(handler.RequestBodies);
        Assert.Empty(delays);
    }

    [Theory]
    [InlineData(true, "2222:BBBB:CCCC:DDDD:01234567")]
    [InlineData(false, "2222:BBBB:CCCC:DDDD:01234567")]
    [InlineData(true, null)]
    [InlineData(false, null)]
    public async Task Definitive_failures_use_the_final_response_metadata(bool graphQlFailure, string? requestId)
    {
        using var first = JsonResponse(HttpStatusCode.BadGateway, "gateway error");
        first.Headers.Add("X-GitHub-Request-Id", "1111:AAAA:BBBB:CCCC:01234567");
        using var last = graphQlFailure
            ? JsonResponse(HttpStatusCode.OK, """{"data":null,"errors":[{"type":"FORBIDDEN","message":"Resource not accessible by secret-value","path":["viewer"]}]}""")
            : JsonResponse(HttpStatusCode.Unauthorized, "secret-value");
        if (requestId is not null)
        {
            last.Headers.Add("X-GitHub-Request-Id", requestId);
        }
        using var handler = new StubHandler(first, last);
        var delays = new List<TimeSpan>();
        using var client = CreateClient(handler, delays);

        var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(
            () => client.QueryAsync("query { viewer { login } }", cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(graphQlFailure ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, exception.StatusCode);
        Assert.Equal(requestId, exception.RequestId);
        Assert.Equal(graphQlFailure ? "graphql-error" : "http-error", exception.FailureReason);
        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Single(delays);
        if (graphQlFailure)
        {
            Assert.Equal("FORBIDDEN", exception.ErrorType);
            Assert.Equal("GitHub reported that the resource is not accessible.", Assert.Single(exception.GraphQlErrors).Message);
        }
    }

    [Fact]
    public async Task Escaped_block_literal_values_do_not_reach_persisted_error_paths()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("ghpmv-block-literal-diagnostics-").FullName;
        using var handler = new StubHandler(JsonResponse(HttpStatusCode.OK,
            """{"data":{"user":null},"errors":[{"type":"FORBIDDEN","message":"Resource not accessible","path":["user","privateBlockValue","id"]}]}"""));
        using var client = CreateClient(handler, []);
        try
        {
            var exception = await Assert.ThrowsAsync<GitHubGraphQLException>(() =>
                client.QueryAsync(
                    """"query { user(login: """prefix \""" privateBlockValue""") { id } }"""",
                    cancellationToken: cancellationToken));
            var diagnostics = new Ghpmv.Cli.ImportFailureDiagnostics("target", "organization", null, false);

            await diagnostics.SaveFailureAsync(directory, exception, cancellationToken);

            var json = await File.ReadAllTextAsync(
                Path.Combine(directory, Ghpmv.Cli.ImportFailureDiagnostics.FileName), cancellationToken);
            Assert.DoesNotContain("privateBlockValue", json, StringComparison.Ordinal);
            using var report = JsonDocument.Parse(json);
            var detail = Assert.Single(report.RootElement.GetProperty("exceptions").EnumerateArray());
            var error = Assert.Single(detail.GetProperty("graphQlErrors").EnumerateArray());
            Assert.Equal(["user", "[redacted]", "id"],
                error.GetProperty("path").EnumerateArray().Select(segment => segment.GetString()));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string body)
        => new(statusCode) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;

        public StubHandler(params HttpResponseMessage[] responses)
        {
            _responses = new Queue<HttpResponseMessage>(responses);
        }

        public List<string> RequestBodies { get; } = [];

        public List<string[]> GraphQlFeatures { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestBodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
            GraphQlFeatures.Add(
                request.Headers.TryGetValues("GraphQL-Features", out var values)
                    ? [.. values]
                    : []);
            return _responses.Dequeue();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                while (_responses.Count > 0)
                {
                    _responses.Dequeue().Dispose();
                }
            }

            base.Dispose(disposing);
        }
    }
}
