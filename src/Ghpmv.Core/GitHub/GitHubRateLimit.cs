using System.Globalization;
using System.Net;
using System.Text.Json;

namespace Ghpmv.Core.GitHub;

internal readonly record struct RateLimitHeaders(bool Exhausted, TimeSpan Reset, TimeSpan RetryAfter)
{
    public static RateLimitHeaders Read(HttpResponseMessage response, DateTimeOffset now)
    {
        var headers = response.Headers;
        var reference = headers.Date ?? now;
        var exhausted = headers.TryGetValues("X-RateLimit-Remaining", out var remaining)
            && remaining.FirstOrDefault() == "0";
        var reset = TimeSpan.Zero;
        if (exhausted && headers.TryGetValues("X-RateLimit-Reset", out var values)
            && values.FirstOrDefault() is { Length: > 0 } value && value.All(char.IsAsciiDigit))
        {
            reset = !long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch)
                || epoch > DateTimeOffset.MaxValue.ToUnixTimeSeconds()
                ? TimeSpan.MaxValue
                : DateTimeOffset.FromUnixTimeSeconds(epoch) - reference;
        }

        var retry = headers.RetryAfter;
        var after = retry?.Delta ?? (retry?.Date - reference) ?? TimeSpan.Zero;
        // HttpHeaders rejects delta-seconds outside Int32, even when syntactically valid.
        if (retry is null && headers.TryGetValues("Retry-After", out var raw)
            && raw.FirstOrDefault() is { Length: > 0 } seconds && seconds.All(char.IsAsciiDigit))
        {
            after = TimeSpan.MaxValue;
        }

        return new(exhausted, reset, after);
    }

    public bool IsRejection(HttpStatusCode status, string body, bool graphQlCreate = false)
    {
        if (status == HttpStatusCode.TooManyRequests)
        {
            return true;
        }
        if (status != HttpStatusCode.Forbidden)
        {
            return false;
        }
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (IsLimitMessage(root) || (graphQlCreate ? HasAnyLimitError(root) : HasLimitErrors(root)))
            {
                return true;
            }
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out _))
            {
                return false;
            }
            if (GraphQLDiagnosticSanitizer.GetString(root, "message") is { } message
                && (message.Contains("Resource not accessible", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("permission", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("SAML", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }
        catch (JsonException)
        {
            // A proxy may return a non-JSON 403. Only use explicit header evidence.
        }
        return Exhausted || RetryAfter > TimeSpan.Zero;
    }

    public static bool HasLimitErrors(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors)
        && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
        && errors.EnumerateArray().All(IsLimitError);

    public static bool HasAnyLimitError(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty("errors", out var errors)
        && errors.ValueKind == JsonValueKind.Array && errors.EnumerateArray().Any(IsLimitError);

    private static bool IsLimitError(JsonElement error) =>
        GraphQLDiagnosticSanitizer.GetString(error, "type") == "RATE_LIMITED" || IsLimitMessage(error);

    private static bool IsLimitMessage(JsonElement error) =>
        GraphQLDiagnosticSanitizer.GetString(error, "message") is { } message
        && (message.Contains("secondary rate limit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("rate limit exceeded", StringComparison.OrdinalIgnoreCase));

    public TimeSpan Delay(int waits)
    {
        var delay = Reset > RetryAfter ? Reset : RetryAfter;
        return delay > TimeSpan.Zero ? delay : TimeSpan.FromMinutes(1 << waits);
    }

    public string Reason => (Exhausted ? "Primary rate limit" : "Secondary rate limit")
        + (RetryAfter > TimeSpan.Zero ? " (Retry-After)" : string.Empty);
}

/// <summary>One budget per logical operation, including retries across GraphQL response layers.</summary>
internal sealed class RateLimitBudget(RateLimitGate gate, TimeProvider clock, Action<string>? notify,
    Func<TimeSpan, CancellationToken, Task> wait, CancellationToken token)
{
    private const int MaxWaits = 5;
    private static readonly TimeSpan MaxTotal = TimeSpan.FromMinutes(65);
    internal static readonly string StopSummary = FormattableString.Invariant(
        $"Rate limit wait budget exceeded (maximum {MaxWaits} waits or {MaxTotal.TotalMinutes:0} minutes per operation). No further request sent.");
    private TimeSpan _total;
    private TimeSpan _secondaryDelay;
    public int Waits { get; private set; }

    public Task<string?> BeforeSendAsync() => gate.BeforeSendAsync(this, clock);

    public Task<string?> RetryAsync(RateLimitHeaders headers)
    {
        var delay = headers.Delay(Waits);
        if (!headers.Exhausted)
        {
            var backoff = _secondaryDelay * 2;
            delay = delay > backoff ? delay : backoff;
            _secondaryDelay = delay;
        }
        return WaitAsync(headers.Reason, delay);
    }

    public async Task<string?> WaitAsync(string reason, TimeSpan delay)
    {
        var start = clock.GetUtcNow();
        if (Waits >= MaxWaits || delay > MaxTotal - _total)
        {
            gate.Defer(reason, start, delay);
            token.ThrowIfCancellationRequested();
            return FormattableString.Invariant($"{reason}: stopped after {Waits} waits ({_total.TotalSeconds:0}s). {StopSummary}");
        }

        Waits++;
        _total += delay;
        try
        {
            token.ThrowIfCancellationRequested();
            notify?.Invoke(FormattableString.Invariant(
                $"{reason}; waiting {delay.TotalSeconds:0.#}s (wait {Waits}/{MaxWaits}, total {_total.TotalSeconds:0.#}/{MaxTotal.TotalSeconds:0}s)."));
            await wait(delay, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch
        {
            gate.Defer(reason, start, delay);
            throw;
        }
        return null;
    }
}

/// <summary>Defer exhaustion on success until the next send, never delaying a checkpoint.</summary>
internal sealed class RateLimitGate
{
    private sealed record Pending(string Reason, DateTimeOffset Start, TimeSpan Duration)
    {
        public TimeSpan Remaining(DateTimeOffset now) => now > Start ? Duration - (now - Start) : Duration;
    }
    private Pending? _pending;

    public void Observe(RateLimitHeaders headers, DateTimeOffset now, bool rateLimited = false, bool uncertainCreate = false)
    {
        if (headers.Exhausted || rateLimited || (uncertainCreate && headers.RetryAfter > TimeSpan.Zero))
        {
            Defer(headers.Reason, now, headers.Delay(0));
        }
    }

    public void Defer(string reason, DateTimeOffset now, TimeSpan duration)
    {
        var pending = Volatile.Read(ref _pending);
        while (pending is null || pending.Remaining(now) < duration)
        {
            var previous = Interlocked.CompareExchange(ref _pending, new(reason, now, duration), pending);
            if (ReferenceEquals(previous, pending))
            {
                break;
            }
            pending = previous;
        }
    }

    public async Task<string?> BeforeSendAsync(RateLimitBudget budget, TimeProvider clock)
    {
        while (Volatile.Read(ref _pending) is { } pending)
        {
            var remaining = pending.Remaining(clock.GetUtcNow());
            if (remaining > TimeSpan.Zero
                && await budget.WaitAsync(pending.Reason, remaining).ConfigureAwait(false) is { } stop)
            {
                return stop;
            }
            Interlocked.CompareExchange(ref _pending, null, pending);
        }
        return null;
    }
}
