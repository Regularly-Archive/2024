using System.Globalization;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Polly;

namespace InsightaAI.LLM.Extensions;

/// <summary>
/// IServiceCollection extension methods for LlmClientFactory registration.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="LlmClientFactory"/> as a singleton with <see cref="IHttpClientFactory"/> support.
    /// The named <c>LlmClient</c> HTTP client is equipped with the standard resilience handler
    /// (retry with exponential backoff + jitter, honoring <c>Retry-After</c>) tuned for LLM workloads:
    /// per-attempt and total-request timeouts are disabled because LLM completions can legitimately run for minutes.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional callback to register <see cref="IProviderAdapter"/> instances on the factory.</param>
    /// <param name="configureResilience">Optional callback to override the resilience options after LLM defaults are applied (e.g. for tests).</param>
    /// <param name="configureHttpClientBuilder">Optional callback invoked on the named <see cref="IHttpClientBuilder"/> (e.g. to inject a primary handler in tests).</param>
    /// <param name="retryLogger">
    /// Optional logger for retry events. Retries stay invisible to the end user (no terminal output);
    /// hosts that want a file-side audit trail pass their file logger here. Null disables retry logging.
    /// </param>
    /// <param name="clientLogger">
    /// Optional logger for request-level LLM client events (e.g. circuit-breaker rejections).
    /// Null disables client-side logging.
    /// </param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddLlmClientFactory(
        this IServiceCollection services,
        Action<LlmClientFactory>? configure = null,
        Action<HttpStandardResilienceOptions>? configureResilience = null,
        Action<IHttpClientBuilder>? configureHttpClientBuilder = null,
        ILogger? retryLogger = null,
        ILogger? clientLogger = null)
    {
        var builder = services.AddHttpClient("LlmClient");
        builder.AddStandardResilienceHandler(options =>
        {
            ApplyLlmResilienceDefaults(options, retryLogger);
            configureResilience?.Invoke(options);
        });
        configureHttpClientBuilder?.Invoke(builder);

        services.TryAddSingleton<LlmClientFactory>(sp =>
        {
            var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
            var httpClient = httpClientFactory.CreateClient("LlmClient");

            var factory = new LlmClientFactory(httpClient, clientLogger);
            configure?.Invoke(factory);
            return factory;
        });

        return services;
    }

    /// <summary>
    /// Applies LLM-tuned defaults to the standard resilience options.
    /// Retry targets transient transport failures (429/408/5xx gateway, connection errors);
    /// 4xx request errors are the caller's problem and fail fast.
    /// When <paramref name="retryLogger"/> is provided, each retry is logged at Warning level
    /// (attempt number, reason, backoff delay) — a file-side audit trail invisible to the terminal UI.
    /// </summary>
    internal static void ApplyLlmResilienceDefaults(HttpStandardResilienceOptions options, ILogger? retryLogger = null)
    {
        var retry = options.Retry;
        retry.MaxRetryAttempts = 5; // 6 attempts total (#58): wide 429 backoff needs to cross
                                    // minute-level rate-limit windows; applies to all retryable
                                    // errors - non-429 paths use the built-in backoff below.
        retry.BackoffType = DelayBackoffType.Exponential;
        retry.UseJitter = true;
        // Generous base delay: aggressive retrying against a 429-limited provider adds
        // request pressure and fed the circuit breaker enough failures to trip (2026-10-03).
        retry.Delay = TimeSpan.FromSeconds(10);
        retry.MaxDelay = TimeSpan.FromSeconds(60);
        retry.ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
            .Handle<HttpRequestException>()
            .HandleResult(response => response.StatusCode is
                HttpStatusCode.RequestTimeout or
                HttpStatusCode.TooManyRequests or
                HttpStatusCode.InternalServerError or
                HttpStatusCode.BadGateway or
                HttpStatusCode.ServiceUnavailable or
                HttpStatusCode.GatewayTimeout);

        if (retryLogger is not null)
        {
            retry.OnRetry = args =>
            {
                var reason = args.Outcome.Result is { } response
                    ? $"HTTP {(int)response.StatusCode}"
                    : args.Outcome.Exception?.GetType().Name ?? "unknown";
                // TotalSeconds instead of "ss\.fff": the TimeSpan custom "ss" specifier renders
                // only the seconds component (0-59), so a 120s delay would log as "00.000".
                retryLogger.LogWarning(
                    "LLM request retry: attempt {AttemptNumber} failed ({Reason}), next attempt in {DelaySeconds:0.###}s",
                    args.AttemptNumber, reason, args.RetryDelay.TotalSeconds);
                return ValueTask.CompletedTask;
            };
        }

        // Retry delay resolution order (#58, HTTP-standard semantics only — no vendor payload
        // parsing; on exhaustion the client surfaces the error body verbatim):
        //   1. retry-after-ms (millisecond header, the de-facto Anthropic/OpenAI convention)
        //   2. Retry-After (standard: Delta seconds or HTTP-date) — obeyed exactly, no cap:
        //      Polly applies neither jitter nor MaxDelay to DelayGenerator values.
        //   3. 429 without any header: wide backoff 30·2ⁿ capped at 300s — crosses minute-level
        //      account-level rate-limit windows (30/60/120/240/300, ~12.5 min total).
        //   4. null: built-in exponential backoff (10s base) for 1305-style model overload,
        //      5xx and transport errors.
        retry.ShouldRetryAfterHeader = false;
        retry.DelayGenerator = args =>
        {
            var response = args.Outcome.Result;
            if (response is null)
                return ValueTask.FromResult<TimeSpan?>(null); // transport failure → built-in backoff

            // 1. retry-after-ms takes precedence (millisecond precision, non-standard header).
            // InvariantCulture: the header is an unambiguous number; current-culture parsing
            // would misread "1.5" under decimal-comma locales. Upper bound guards against
            // pathological values ("1e15", "Infinity") overflowing TimeSpan.FromMilliseconds,
            // which would throw out of the resilience pipeline as a non-retryable exception.
            if (response.Headers.TryGetValues("retry-after-ms", out var msValues)
                && double.TryParse(msValues.FirstOrDefault(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ms)
                && ms > 0
                && ms < TimeSpan.MaxValue.TotalMilliseconds)
            {
                return ValueTask.FromResult<TimeSpan?>(TimeSpan.FromMilliseconds(ms));
            }

            // 2. Standard Retry-After: Delta or HTTP-date. A date in the past yields a negative
            //    wait — stale guidance, so it falls through to the wide/built-in backoff below
            //    rather than "retry now" (a fresh positive Delta/Date is obeyed exactly).
            var retryAfter = response.Headers.RetryAfter;
            var delay = retryAfter?.Delta
                ?? (retryAfter?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
            if (delay is { } wait && wait > TimeSpan.Zero)
                return ValueTask.FromResult<TimeSpan?>(wait);

            // 3. 429 with no header guidance: wide backoff to cross rate-limit windows.
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                var wide = TimeSpan.FromSeconds(
                    Math.Min(30 * Math.Pow(2, args.AttemptNumber), 300));
                return ValueTask.FromResult<TimeSpan?>(wide);
            }

            // 4. Everything else: built-in exponential backoff.
            return ValueTask.FromResult<TimeSpan?>(null);
        };

        // LLM completions legitimately run for minutes; the defaults (10s attempt, 30s total)
        // would kill healthy streams. The vendored options interlock: Timeout ∈ [10ms, 1 day],
        // SamplingDuration ≤ 1 day and SamplingDuration ≥ 2 × AttemptTimeout — so the maximum
        // consistent set is 12h timeouts with 1 day sampling.
        options.TotalRequestTimeout.Timeout = TimeSpan.FromHours(12);
        options.AttemptTimeout.Timeout = TimeSpan.FromHours(12);
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromDays(1);

        // Explicit circuit breaker tuning. Package defaults (FailureRatio 0.1, MinimumThroughput 100)
        // are NOT inert at CLI scale once SamplingDuration is widened to 1 day: a couple of 429 bursts
        // within the day accumulate enough failures to trip the breaker for EVERY provider sharing
        // this named client (2026-10-03 incident). Tune for "endpoint is genuinely down":
        // - only transport failures and 5xx count; 429 rate limiting is the retry policy's job
        // - trip at 50% failure over at least 20 calls, reopen after 15s (half-open probe follows)
        var circuitBreaker = options.CircuitBreaker;
        circuitBreaker.FailureRatio = 0.5;
        circuitBreaker.MinimumThroughput = 20;
        circuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
        circuitBreaker.ShouldHandle = new PredicateBuilder<HttpResponseMessage>()
            .Handle<HttpRequestException>()
            .HandleResult(response => response.StatusCode >= HttpStatusCode.InternalServerError);

        // RateLimiter (concurrency ceiling) keeps package defaults; effectively inert at CLI scale.
    }
}
