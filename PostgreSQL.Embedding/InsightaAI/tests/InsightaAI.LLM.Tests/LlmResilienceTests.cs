using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using InsightaAI.LLM.Abstractions;
using InsightaAI.LLM.Extensions;
using InsightaAI.LLM.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http.Resilience;
using Polly;
using Polly.Retry;

namespace InsightaAI.LLM.Tests;

/// <summary>
/// Verifies that the named "LlmClient" HTTP client retries transient failures
/// (429 / 5xx gateway / connection errors) via the standard resilience handler,
/// while 4xx request errors fail fast. Retry happens strictly before any stream
/// content is consumed, so streaming consumers never see duplicated events.
/// </summary>
public class LlmResilienceTests
{
    private const string DoneStream = "data: [DONE]\n\n";

    [Fact]
    public async Task Complete_Retries_On_429_Then_Succeeds()
    {
        // Retry-After: 1 keeps the single retry fast; header compliance is asserted in
        // Retry_After_Header_Is_Obeyed_Without_Cap and the DelayGenerator unit tests below.
        var (services, handler) = Build(
            [HttpStatusCode.TooManyRequests, HttpStatusCode.OK],
            okBody: "{}",
            withRetryAfterSeconds: 1);
        using var _ = services;

        var client = CreateClient(services);
        var response = await client.CompleteAsync(NewRequest());

        Assert.Equal(DoneReason.Complete, response.FinishReason);
        Assert.Equal(2, handler.Attempts);
    }

    [Fact]
    public async Task Complete_Does_Not_Retry_On_401()
    {
        var (services, handler) = Build([HttpStatusCode.Unauthorized]);
        using var _ = services;

        var client = CreateClient(services);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.CompleteAsync(NewRequest()));
        Assert.Equal(1, handler.Attempts);
    }

    [Fact]
    public async Task Complete_Exhausts_Retries_On_Persistent_429()
    {
        // #58: MaxRetryAttempts=5 → 1 initial + 5 retries. Delay collapsed via generator
        // override; the real wide-backoff values are asserted in the unit tests below.
        var (services, handler) = Build(
            [HttpStatusCode.TooManyRequests],
            resilience => resilience.Retry.DelayGenerator = args =>
                ValueTask.FromResult<TimeSpan?>(TimeSpan.FromMilliseconds(1)));
        using var _ = services;

        var client = CreateClient(services);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => client.CompleteAsync(NewRequest()));
        Assert.Equal(6, handler.Attempts);
    }

    [Fact]
    public async Task Stream_Retries_Before_First_Event()
    {
        // The 429 in the script has no header → wide backoff (30s+); collapse the delay so the
        // attempt-count assertion stays fast. Delay semantics are covered by dedicated tests.
        var (services, handler) = Build(
            [HttpStatusCode.ServiceUnavailable, HttpStatusCode.TooManyRequests, HttpStatusCode.OK],
            resilience => resilience.Retry.DelayGenerator = args =>
                ValueTask.FromResult<TimeSpan?>(TimeSpan.FromMilliseconds(1)));
        using var _ = services;

        var client = CreateClient(services);
        var events = await CollectAsync(client.Streaming(NewRequest()));

        Assert.Equal(3, handler.Attempts);
        // Exactly one StreamStartEvent proves no attempt re-entered the stream body.
        Assert.Single(events.OfType<StreamStartEvent>());
        var done = Assert.Single(events.OfType<DoneEvent>());
        Assert.Equal(DoneReason.Complete, done.Reason);
    }

    [Fact]
    public async Task Stream_Exhaustion_Emits_Error_Then_Done()
    {
        var (services, handler) = Build(
            [HttpStatusCode.TooManyRequests],
            resilience => resilience.Retry.DelayGenerator = args =>
                ValueTask.FromResult<TimeSpan?>(TimeSpan.FromMilliseconds(1)));
        using var _ = services;

        var client = CreateClient(services);
        var events = await CollectAsync(client.Streaming(NewRequest()));

        Assert.Equal(6, handler.Attempts);
        Assert.Contains(events, e => e is ErrorEvent);
        var done = Assert.Single(events.OfType<DoneEvent>());
        Assert.Equal(DoneReason.Error, done.Reason);
    }

    [Fact]
    public async Task Retry_After_Header_Is_Obeyed_Without_Cap()
    {
        // #58 decision: pure server compliance - Retry-After is obeyed exactly and is NOT
        // capped at MaxDelay (50ms here). If the header were still capped, the retry would
        // fire almost immediately and the 2s floor would fail. Polly applies no jitter to
        // DelayGenerator values, so 2s is precise.
        var (services, handler) = Build(
            [HttpStatusCode.TooManyRequests, HttpStatusCode.OK],
            resilience =>
            {
                resilience.Retry.Delay = TimeSpan.FromMilliseconds(1);
                resilience.Retry.MaxDelay = TimeSpan.FromMilliseconds(50);
                resilience.Retry.UseJitter = false;
            },
            withRetryAfterSeconds: 2,
            okBody: "{}");
        using var _ = services;

        var client = CreateClient(services);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await client.CompleteAsync(NewRequest(), cts.Token);

        Assert.Equal(2, handler.Attempts);
        // Gap between consecutive attempts ≈ retry delay + tiny local-handler overhead; immune
        // to slow first-attempt start (JIT/cold connect) that a total-wall-clock assertion misreads.
        AssertRetryGap(handler, attemptIndex: 0, expected: TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task Retry_After_Ms_Header_Takes_Precedence()
    {
        // retry-after-ms: 2000 wins over Retry-After: 300 - if the standard header were used
        // the retry would wait 300s and trip the 30s CTS.
        var (services, handler) = Build(
            [HttpStatusCode.TooManyRequests, HttpStatusCode.OK],
            withRetryAfterSeconds: 300,
            withRetryAfterMs: 2000,
            okBody: "{}");
        using var _ = services;

        var client = CreateClient(services);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await client.CompleteAsync(NewRequest(), cts.Token);

        Assert.Equal(2, handler.Attempts);
        AssertRetryGap(handler, attemptIndex: 0, expected: TimeSpan.FromSeconds(2));
    }

    /// <summary>
    /// Retry gap = next attempt start − this attempt start ≈ configured delay (local handler
    /// overhead is sub-millisecond). Lower bound at 95% of expected absorbs timer granularity;
    /// no upper bound, so slow CI cannot produce a false failure.
    /// </summary>
    private static void AssertRetryGap(ScriptedHandler handler, int attemptIndex, TimeSpan expected)
    {
        Assert.True(handler.AttemptStartSeconds.Count >= attemptIndex + 2,
            $"Expected {attemptIndex + 2} attempts, got {handler.AttemptStartSeconds.Count}.");
        var gap = handler.AttemptStartSeconds[attemptIndex + 1] - handler.AttemptStartSeconds[attemptIndex];
        Assert.True(gap >= expected.TotalSeconds * 0.95,
            $"Retry gap was {gap:F3}s, expected ≥ {expected.TotalSeconds * 0.95:F3}s (delay {expected.TotalSeconds}s).");
    }

    [Fact]
    public void Llm_Resilience_Defaults_Are_Tuned()
    {
        var options = new HttpStandardResilienceOptions();
        ServiceCollectionExtensions.ApplyLlmResilienceDefaults(options);

        Assert.Equal(5, options.Retry.MaxRetryAttempts); // 6 attempts total (#58)
        Assert.Equal(DelayBackoffType.Exponential, options.Retry.BackoffType);
        Assert.True(options.Retry.UseJitter);
        Assert.Equal(TimeSpan.FromSeconds(10), options.Retry.Delay);
        Assert.Equal(TimeSpan.FromSeconds(60), options.Retry.MaxDelay);
        Assert.True(options.Retry.ShouldRetryAfterHeader == false);
        Assert.NotNull(options.Retry.DelayGenerator);

        // LLM completions legitimately run for minutes: timeouts set to the maximum set
        // allowed by option interlocking (sampling ≤ 1 day, sampling ≥ 2 × attempt timeout).
        Assert.Equal(TimeSpan.FromHours(12), options.TotalRequestTimeout.Timeout);
        Assert.Equal(TimeSpan.FromHours(12), options.AttemptTimeout.Timeout);
        Assert.Equal(TimeSpan.FromDays(1), options.CircuitBreaker.SamplingDuration);

        // Circuit breaker tuned for "endpoint is genuinely down"; 429 belongs to the retry policy.
        Assert.Equal(0.5, options.CircuitBreaker.FailureRatio);
        Assert.Equal(20, options.CircuitBreaker.MinimumThroughput);
        Assert.Equal(TimeSpan.FromSeconds(15), options.CircuitBreaker.BreakDuration);

        // Transient statuses are retryable; request errors are not.
        Assert.True(IsRetryable(options, HttpStatusCode.TooManyRequests));
        Assert.True(IsRetryable(options, HttpStatusCode.RequestTimeout));
        Assert.True(IsRetryable(options, HttpStatusCode.InternalServerError));
        Assert.True(IsRetryable(options, HttpStatusCode.BadGateway));
        Assert.True(IsRetryable(options, HttpStatusCode.ServiceUnavailable));
        Assert.True(IsRetryable(options, HttpStatusCode.GatewayTimeout));
        Assert.False(IsRetryable(options, HttpStatusCode.BadRequest));
        Assert.False(IsRetryable(options, HttpStatusCode.Unauthorized));
        Assert.False(IsRetryable(options, HttpStatusCode.Forbidden));
        Assert.False(IsRetryable(options, HttpStatusCode.NotFound));
        Assert.False(IsRetryable(options, HttpStatusCode.UnprocessableEntity));
    }

    // ---- DelayGenerator unit tests (#58): resolution order and exact delay values ----

    [Fact]
    public void DelayGenerator_RetryAfterMs_Takes_Precedence_Over_Standard_Header()
    {
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("retry-after-ms", "1500");
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(300));

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        Assert.Equal(TimeSpan.FromMilliseconds(1500), delay);
    }

    [Fact]
    public void DelayGenerator_RetryAfterMs_Invalid_Falls_Back_To_Standard_Delta()
    {
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("retry-after-ms", "-5"); // negative = invalid guidance
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        // Standard Delta wins once the ms header is unusable - and is obeyed verbatim (>60s, no cap).
        Assert.Equal(TimeSpan.FromSeconds(90), delay);
    }

    [Fact]
    public void DelayGenerator_Standard_Delta_Past_60s_Is_Not_Capped()
    {
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(95));

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        Assert.Equal(TimeSpan.FromSeconds(95), delay); // old behavior: capped to MaxDelay (60s)
    }

    [Fact]
    public void DelayGenerator_Standard_Date_In_Future_Is_Obeyed()
    {
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(2));

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        Assert.NotNull(delay);
        Assert.InRange(delay!.Value.TotalSeconds, 117, 121); // clock tolerance
    }

    [Fact]
    public void DelayGenerator_Standard_Date_In_Past_On_429_Falls_To_Wide_Backoff()
    {
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(DateTimeOffset.UtcNow.AddMinutes(-1));

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        Assert.Equal(TimeSpan.FromSeconds(30), delay); // stale guidance → wide backoff branch
    }

    [Theory]
    [InlineData("0")]   // zero guidance is invalid (ms > 0): a 0ms retry loop would hammer the server
    [InlineData("-5")]  // negative = invalid
    public void DelayGenerator_Invalid_RetryAfterMs_No_Standard_Header_429_Falls_To_Wide_Backoff(string msValue)
    {
        // Chain-tail combination: unusable ms header AND no standard header → wide backoff.
        // Guards the ms > 0 boundary: flipping it to ms >= 0 would yield a 0ms retry loop.
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("retry-after-ms", msValue);

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        Assert.Equal(TimeSpan.FromSeconds(30), delay);
    }

    [Fact]
    public void DelayGenerator_Non429_With_RetryAfter_Header_Is_Obeyed()
    {
        // Retry-After is a legal header on any 5xx (HTTP standard); the header branch runs
        // before any status-code branch - guard against a 429-only gate regression.
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(45));

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        Assert.Equal(TimeSpan.FromSeconds(45), delay);
    }

    [Theory]
    [InlineData(0, 30)]
    [InlineData(1, 60)]
    [InlineData(2, 120)]
    [InlineData(3, 240)]
    [InlineData(4, 300)]
    [InlineData(5, 300)] // cap holds beyond the curve
    public void DelayGenerator_429_Without_Header_Uses_Wide_Backoff_Curve(int attempt, int expectedSeconds)
    {
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);

        var delay = InvokeDelayGenerator(options, response, attempt);

        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), delay);
    }

    [Fact]
    public void DelayGenerator_Non429_Without_Header_Falls_Back_To_Built_In()
    {
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        Assert.Null(delay);
    }

    [Fact]
    public void DelayGenerator_Transport_Failure_Falls_Back_To_Built_In()
    {
        var options = NewDefaults();

        var delay = InvokeDelayGenerator(options, response: null, attempt: 0);

        Assert.Null(delay);
    }

    [Theory]
    [InlineData("1e15")]     // overflows TimeSpan.FromMilliseconds
    [InlineData("Infinity")] // double.TryParse accepts it under NumberStyles.Float
    public void DelayGenerator_Pathological_RetryAfterMs_Does_Not_Overflow(string msValue)
    {
        // A hostile/buggy provider header must not throw out of the resilience pipeline
        // (TimeSpan.FromMilliseconds overflow); it falls back to the built-in backoff.
        var options = NewDefaults();
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.TryAddWithoutValidation("retry-after-ms", msValue);

        var delay = InvokeDelayGenerator(options, response, attempt: 0);

        Assert.Equal(TimeSpan.FromSeconds(30), delay);
    }

    private static HttpStandardResilienceOptions NewDefaults()
    {
        var options = new HttpStandardResilienceOptions();
        ServiceCollectionExtensions.ApplyLlmResilienceDefaults(options);
        return options;
    }

    private static TimeSpan? InvokeDelayGenerator(
        HttpStandardResilienceOptions options, HttpResponseMessage? response, int attempt)
    {
        var context = ResilienceContextPool.Shared.Get();
        try
        {
            // response may be null here (transport failure path); Outcome wraps it as-is.
            var outcome = Outcome.FromResult(response!);
            var args = new RetryDelayGeneratorArguments<HttpResponseMessage>(context, outcome, attempt);
            return options.Retry.DelayGenerator!(args).GetAwaiter().GetResult();
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    private static bool IsRetryable(HttpStandardResilienceOptions options, HttpStatusCode status)
    {
        var context = ResilienceContextPool.Shared.Get();
        try
        {
            var outcome = Outcome.FromResult(new HttpResponseMessage(status));
            var args = new RetryPredicateArguments<HttpResponseMessage>(context, outcome, 0);
            return options.Retry.ShouldHandle(args).GetAwaiter().GetResult();
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    private static (ServiceProvider Services, ScriptedHandler Handler) Build(
        HttpStatusCode[] statuses,
        Action<HttpStandardResilienceOptions>? configureResilience = null,
        int? withRetryAfterSeconds = null,
        string okBody = DoneStream,
        int? withRetryAfterMs = null)
    {
        var handler = new ScriptedHandler(statuses, withRetryAfterSeconds, okBody, withRetryAfterMs);
        var services = new ServiceCollection();
        services.AddLlmClientFactory(
            factory => factory.RegisterAdapter(new EchoAdapter()),
            configureResilience,
            builder => builder.ConfigurePrimaryHttpMessageHandler(() => handler));
        return (services.BuildServiceProvider(), handler);
    }

    private static ILlmClient CreateClient(ServiceProvider services) =>
        services.GetRequiredService<LlmClientFactory>()
            .Create("echo", new ProviderConfig { ApiKey = "test" });

    private static LlmRequest NewRequest() => new()
    {
        Model = "model",
        Messages = [Message.FromUser("hi")]
    };

    private static async Task<List<StreamEvent>> CollectAsync(
        IAsyncEnumerable<StreamEvent> events,
        CancellationToken cancellationToken = default)
    {
        var collected = new List<StreamEvent>();
        await foreach (var streamEvent in events.WithCancellation(cancellationToken))
            collected.Add(streamEvent);
        return collected;
    }

    /// <summary>Returns scripted responses in order; the last status repeats when the script runs out.</summary>
    private sealed class ScriptedHandler(
        HttpStatusCode[] statuses,
        int? retryAfterSeconds,
        string okBody,
        int? retryAfterMs = null) : HttpMessageHandler
    {
        public int Attempts { get; private set; }

        /// <summary>Start wall-clock (Stopwatch seconds) of each attempt — enables retry-gap assertions.</summary>
        public List<double> AttemptStartSeconds { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AttemptStartSeconds.Add(Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);
            var status = statuses[Math.Min(Attempts, statuses.Length - 1)];
            Attempts++;

            var response = new HttpResponseMessage(status);
            response.Content = status == HttpStatusCode.OK
                ? new StringContent(okBody)
                : new StringContent("""{"error":{"code":"1302","message":"rate limited"}}""");
            if (status == HttpStatusCode.TooManyRequests && retryAfterSeconds is { } seconds)
                response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(seconds));
            if (status == HttpStatusCode.TooManyRequests && retryAfterMs is { } ms)
                response.Headers.TryAddWithoutValidation("retry-after-ms", ms.ToString());
            return Task.FromResult(response);
        }
    }

    private sealed class EchoAdapter : IProviderAdapter
    {
        public string Name => "echo";
        public bool SupportsReasoning => true;
        public ReasoningMode SupportedReasoningModes => ReasoningMode.All;

        public HttpRequestMessage CreateRequest(LlmRequest request, ProviderConfig config, bool stream) =>
            new(HttpMethod.Post, "https://example.test/v1/chat")
            {
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };

        public StreamEvent? ParseStreamEvent(string eventType, System.Text.Json.JsonElement data) => null;

        public LlmResponse ParseResponse(System.Text.Json.JsonElement response) => new()
        {
            Model = "model",
            Content = [],
            FinishReason = DoneReason.Complete
        };
    }
}
