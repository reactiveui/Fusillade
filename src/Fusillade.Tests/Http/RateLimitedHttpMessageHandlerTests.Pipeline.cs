// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Globalization;
using CsCheck;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests.Http;
#else
namespace Fusillade.Tests.Http;
#endif

/// <summary>Property tests for the request pipeline of <see cref="RateLimitedHttpMessageHandler"/>.</summary>
public partial class RateLimitedHttpMessageHandlerTests
{
    /// <summary>The address prefix of requests built by the pipeline tests.</summary>
    private const string PipelineUrl = "https://lol/pipeline/";

    /// <summary>The number of distinct addresses the pipeline tests draw from.</summary>
    private const int PipelineKeys = 4;

    /// <summary>The largest number of requests sent in one pipeline test.</summary>
    private const int MaxPipelineRequests = 12;

    /// <summary>The number of operations the pipeline queue can run at once.</summary>
    private const int PipelineConcurrency = 16;

    /// <summary>The largest response body, in bytes, in the copy test.</summary>
    private const int MaxCopyBodyBytes = 2000;

    /// <summary>The lowest status code that is generated.</summary>
    private const int LowestStatusCode = 100;

    /// <summary>The highest status code that is generated.</summary>
    private const int HighestStatusCode = 599;

    /// <summary>The largest response body length, in bytes, in the concurrent budget test.</summary>
    private const int MaxBudgetBody = 50;

    /// <summary>The number of concurrent responses in the budget test.</summary>
    private const int MaxBudgetRequests = 8;

    /// <summary>The largest number of handlers in the priority test.</summary>
    private const int MaxPriorityHandlers = 8;

    /// <summary>The largest number of steps in the reset model test.</summary>
    private const int MaxBudgetSteps = 12;

    /// <summary>The largest value used in a reset model step.</summary>
    private const int MaxStepValue = 40;

    /// <summary>The outcome text of a request that was cancelled.</summary>
    private const string CancelledOutcome = "cancelled";

    /// <summary>The name of the content header that the copy test fills.</summary>
    private const string PipelineLanguageHeader = "Content-Language";

    /// <summary>The name of the header that carries the computed body length.</summary>
    private const string PipelineLengthHeader = "Content-Length";

    /// <summary>The longest time a pipeline test waits for a condition.</summary>
    private static readonly TimeSpan PipelineTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Generates a method that is mostly a read method.</summary>
    private static readonly Gen<HttpMethod> PipelineMethod = Gen.OneOf(
        HttpMethod.Get,
        HttpMethod.Get,
        HttpMethod.Head,
        HttpMethod.Options,
        HttpMethod.Post,
        HttpMethod.Delete);

    /// <summary>Generates a list of requests that share a few addresses.</summary>
    private static readonly Gen<PipelinePlan[]> PipelinePlans = Gen.Select(
        Gen.Int[0, PipelineKeys - 1],
        PipelineMethod,
        static (key, method) => new PipelinePlan(key, method)).Array[1, MaxPipelineRequests];

    /// <summary>Generates a list of GET requests, each of which may be cancelled.</summary>
    private static readonly Gen<(int Key, bool Cancel)[]> CancellablePlans = Gen.Select(
        Gen.Int[0, PipelineKeys - 1],
        Gen.Bool,
        static (key, cancel) => (key, cancel)).Array[1, MaxPipelineRequests];

    /// <summary>Generates the base priorities and offsets of the handlers in the priority test.</summary>
    private static readonly Gen<(Priority Base, int Offset)[]> PrioritySpecs = Gen.Select(
        Gen.OneOf(Priority.Explicit, Priority.Speculative, Priority.Background, Priority.UserInitiated),
        Gen.Int,
        static (basePriority, offset) => (basePriority, offset)).Array[2, MaxPriorityHandlers];

    /// <summary>Generates the steps of the reset model test.</summary>
    private static readonly Gen<BudgetStep[]> BudgetSteps = Gen.Select(
        Gen.Int[0, (int)BudgetStepKind.ResetWithDefault],
        Gen.Int[0, MaxStepValue],
        static (kind, value) => new BudgetStep((BudgetStepKind)kind, value)).Array[1, MaxBudgetSteps];

    /// <summary>The kinds of step in the reset model test.</summary>
    private enum BudgetStepKind
    {
        /// <summary>Sends a request whose body has the step value as its length.</summary>
        Send = 0,

        /// <summary>Resets the limit to the step value.</summary>
        ResetTo = 1,

        /// <summary>Resets the limit to null.</summary>
        ResetToNull = 2,

        /// <summary>Resets the limit with the overload that has no argument.</summary>
        ResetWithDefault = 3,
    }

    /// <summary>Verifies that concurrent requests share one fetch per read key, and that the counters and the inner handler calls match a model.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ConcurrentRequestsShouldShareOneFetchPerReadKeyAsync() =>
        await Assert.That(static () => PipelinePlans.SampleAsync(static async plans =>
        {
            using var harness = new PipelineHarness(CreateBodyResponse);
            var calls = plans.Select(plan => harness.SendAsync(plan.Method, plan.Address, CancellationToken.None)).ToArray();
            var reads = plans.Where(static plan => plan.IsRead).ToArray();
            var distinctReads = reads.Select(static plan => plan.Identity).Distinct().Count();

            using (Assert.Multiple())
            {
                await Assert.That(harness.Handler.InflightRequestCount).IsEqualTo(distinctReads);
                await Assert.That(harness.Handler.TotalInflightReferenceCount).IsEqualTo(reads.Length);
            }

            harness.Release();
            var responses = await Task.WhenAll(calls);
            for (var index = 0; index < responses.Length; index++)
            {
                await Assert.That(await responses[index].Content.ReadAsStringAsync()).IsEqualTo(plans[index].Path);
                responses[index].Dispose();
            }

            await WaitUntilAsync(() => harness.Handler.InflightRequestCount == 0 && harness.Handler.TotalInflightReferenceCount == 0);
            await Assert.That(harness.Inner.Calls).IsEqualTo(distinctReads + plans.Length - reads.Length);
        })).ThrowsNothing();

    /// <summary>Verifies that the shared fetch of a key is cancelled only when every caller of that key cancelled, and that the remaining callers still get a response.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task SharedFetchShouldBeCancelledOnlyWhenEveryCallerCancelledAsync() =>
        await Assert.That(static () => CancellablePlans.SampleAsync(static async plans =>
        {
            using var harness = new PipelineHarness(CreateBodyResponse);
            var sources = plans.Select(static _ => new CancellationTokenSource()).ToArray();
            var calls = plans.Select((plan, index) => harness.SendAsync(HttpMethod.Get, $"{PipelineUrl}{plan.Key}", sources[index].Token)).ToArray();
            var keys = plans.Select(static plan => plan.Key).Distinct().ToArray();
            await WaitUntilAsync(() => harness.Inner.Calls == keys.Length);

            for (var index = 0; index < plans.Length; index++)
            {
                if (plans[index].Cancel)
                {
                    await sources[index].CancelAsync();
                }
            }

            var survivingKeys = new List<int>();
            foreach (var key in keys)
            {
                var fullyCancelled = plans.Where(plan => plan.Key == key).All(static plan => plan.Cancel);
                await Assert.That(harness.Inner.Snapshot().Single(call => call.Path == $"/pipeline/{key}").Token.IsCancellationRequested).IsEqualTo(fullyCancelled);
                if (!fullyCancelled)
                {
                    survivingKeys.Add(key);
                }
            }

            harness.Release();
            for (var index = 0; index < plans.Length; index++)
            {
                var expected = plans[index].Cancel ? CancelledOutcome : $"ok:/pipeline/{plans[index].Key}";
                await Assert.That(await OutcomeAsync(calls[index])).IsEqualTo(expected);
            }

            await WaitUntilAsync(() => harness.Handler.InflightRequestCount == 0 && harness.Cached.Length == survivingKeys.Count);
            var expectedKeys = survivingKeys.Select(KeyOfPath).Order(StringComparer.Ordinal);
            await Assert.That(harness.Cached.Select(static entry => entry.Key).Order(StringComparer.Ordinal)).IsEquivalentTo(expectedKeys);

            foreach (var source in sources)
            {
                source.Dispose();
            }
        })).ThrowsNothing();

    /// <summary>Verifies that the response handed to the callers and to the cache callback keeps the status, reason, version, headers and body of the fetched response.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task CachedCopyShouldKeepTheResponseStatusLineHeadersAndBodyAsync() =>
        await Assert.That(static () => Gen.Select(
            Gen.Int[LowestStatusCode, HighestStatusCode],
            OptionalText(AlphaText),
            Gen.OneOf(new Version(1, 0), new Version(1, 1), new Version(2, 0)),
            Gen.Select(AlphaText, AlphaText, static (name, value) => ($"X-{name}", value)).Array[0, 4],
            Gen.Byte.Array[0, MaxCopyBodyBytes],
            static (status, reason, version, headers, body) => new CopyCase(status, reason, version, headers, body)).SampleAsync(static async scenario =>
        {
            using var source = scenario.CreateResponse();
            using var harness = new PipelineHarness(_ => source);
            harness.Release();

            using var response = await harness.SendAsync(HttpMethod.Get, $"{PipelineUrl}0", CancellationToken.None);
            await WaitUntilAsync(() => harness.Cached.Length == 1);
            var cached = harness.Cached.Single();
            var body = await response.Content.ReadAsByteArrayAsync();

            using (Assert.Multiple())
            {
                await Assert.That(response.StatusCode).IsEqualTo(source.StatusCode);
                await Assert.That(response.ReasonPhrase).IsEqualTo(source.ReasonPhrase);
                await Assert.That(response.Version).IsEqualTo(source.Version);
                await Assert.That(FlattenWithoutLength(response.Headers)).IsEqualTo(FlattenWithoutLength(source.Headers));
                await Assert.That(FlattenWithoutLength(response.Content.Headers)).IsEqualTo(FlattenWithoutLength(source.Content.Headers));
                await Assert.That(response.Content.Headers.ContentLength).IsEqualTo(scenario.Body.Length);
                await Assert.That(scenario.Body.AsSpan().SequenceEqual(body)).IsTrue();
                await Assert.That(cached.Status).IsEqualTo(source.StatusCode);
                await Assert.That(cached.Reason).IsEqualTo(source.ReasonPhrase);
                await Assert.That(cached.Version).IsEqualTo(source.Version);
                await Assert.That(cached.Headers).IsEqualTo(FlattenWithoutLength(source.Headers));
                await Assert.That(cached.ContentHeaders).IsEqualTo(FlattenWithoutLength(source.Content.Headers));
                await Assert.That(scenario.Body.AsSpan().SequenceEqual(cached.Body)).IsTrue();
            }
        })).ThrowsNothing();

    /// <summary>Verifies that the cache callback runs once per successful read key, that failures reach every caller and leave no stale entry, and that other methods are never cached.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task CacheCallbackShouldRunOncePerSuccessfulReadKeyAsync() =>
        await Assert.That(static () => Gen.Select(PipelinePlans, Gen.Bool.Array[PipelineKeys, PipelineKeys]).SampleAsync(static async (plans, faulty) =>
        {
            HttpResponseMessage Respond(HttpRequestMessage request)
            {
                var key = KeyFromPath(request);
                return faulty[key] ? throw new InvalidOperationException(key.ToString(CultureInfo.InvariantCulture)) : CreateBodyResponse(request);
            }

            using var harness = new PipelineHarness(Respond);
            var calls = plans.Select(plan => harness.SendAsync(plan.Method, plan.Address, CancellationToken.None)).ToArray();
            harness.Release();

            for (var index = 0; index < plans.Length; index++)
            {
                var key = plans[index].Key;
                var expected = faulty[key] ? $"fault:{key}" : $"ok:{plans[index].Path}";
                await Assert.That(await OutcomeAsync(calls[index])).IsEqualTo(expected);
            }

            var healthyReads = plans.Where(plan => plan.IsRead && !faulty[plan.Key]).Select(static plan => plan.Identity).Distinct().ToArray();
            await WaitUntilAsync(() => harness.Handler.InflightRequestCount == 0 && harness.Cached.Length >= healthyReads.Length);

            var expectedKeys = plans.Where(plan => plan.IsRead && !faulty[plan.Key]).DistinctBy(static plan => plan.Identity).Select(static plan => plan.CacheKey).Order(StringComparer.Ordinal);
            await Assert.That(harness.Cached.Select(static entry => entry.Key).Order(StringComparer.Ordinal)).IsEquivalentTo(expectedKeys);
            await Assert.That(Array.TrueForAll(harness.Cached, static entry => entry.Key == entry.RequestKey)).IsTrue();

            var failedReads = plans.Where(plan => plan.IsRead && faulty[plan.Key]).DistinctBy(static plan => plan.Identity).ToArray();
            Array.Clear(faulty);
            var callsBefore = harness.Inner.Calls;
            foreach (var failed in failedReads)
            {
                await Assert.That(await OutcomeAsync(harness.SendAsync(failed.Method, failed.Address, CancellationToken.None))).IsEqualTo($"ok:{failed.Path}");
            }

            await Assert.That(harness.Inner.Calls).IsEqualTo(callsBefore + failedReads.Length);
        })).ThrowsNothing();

    /// <summary>Verifies that no deduction from the byte budget is lost when responses finish at the same time.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ByteBudgetShouldNotLoseDeductionsUnderConcurrencyAsync() =>
        await Assert.That(static () => Gen.Select(Gen.Int[1, MaxBudgetBody].Array[2, MaxBudgetRequests], Gen.Bool).SampleAsync(static async (lengths, exactBudget) =>
        {
            var total = lengths.Sum();

            // The probe request that follows the sized ones has the next index and a one byte body.
            HttpResponseMessage Respond(HttpRequestMessage request)
            {
                var key = KeyFromPath(request);
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[key < lengths.Length ? lengths[key] : 1]) };
            }

            using var harness = new PipelineHarness(Respond, budget: exactBudget ? total : total - 1, concurrency: MaxBudgetRequests);
            harness.Release();

            var calls = Enumerable.Range(0, lengths.Length).Select(index => harness.SendAsync(HttpMethod.Get, $"{PipelineUrl}{index}", CancellationToken.None)).ToArray();
            foreach (var call in calls)
            {
                await Assert.That(await OutcomeAsync(call)).IsNotEqualTo(CancelledOutcome);
            }

            var probe = await OutcomeAsync(harness.SendAsync(HttpMethod.Get, $"{PipelineUrl}{lengths.Length}", CancellationToken.None));

            await Assert.That(probe == CancelledOutcome).IsEqualTo(!exactBudget);
        })).ThrowsNothing();

    /// <summary>Verifies that any interleaving of limit resets and requests matches a simple budget model.</summary>
    /// <param name="cancellationToken">A token used to cancel the test.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ResetLimitInterleavingsShouldMatchBudgetModelAsync(CancellationToken cancellationToken) =>
        await Assert.That(() => Gen.Select(Gen.Int[0, MaxStepValue], BudgetSteps).SampleAsync(async (initial, steps) =>
        {
            using var queue = new OperationQueue();
            using var handler = CreateHandler(initial, queue);
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);

            long? budget = initial;
            for (var index = 0; index < steps.Length; index++)
            {
                var step = steps[index];
                switch (step.Kind)
                {
                    case BudgetStepKind.ResetTo:
                    {
                        handler.ResetLimit(step.Value);
                        budget = step.Value;
                        break;
                    }

                    case BudgetStepKind.ResetToNull:
                    {
                        handler.ResetLimit(null);
                        budget = null;
                        break;
                    }

                    case BudgetStepKind.ResetWithDefault:
                    {
                        handler.ResetLimit();
                        budget = null;
                        break;
                    }

                    default:
                    {
                        var refused = await SendWasRefusedAsync(invoker, HttpMethod.Get, $"step{index}", step.Value, cancellationToken);
                        await Assert.That(refused).IsEqualTo(budget < 0);
                        budget = refused ? budget : budget - step.Value;
                        break;
                    }
                }
            }
        })).ThrowsNothing();

    /// <summary>Verifies that queued requests are released in order of effective priority, and that an offset too large for an int saturates instead of wrapping to the lowest priority.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task QueuedRequestsShouldBeReleasedByDescendingEffectivePriorityAsync() =>
        await Assert.That(static () => PrioritySpecs.SampleAsync(static async specs =>
        {
            using var queue = new OperationQueue(1);
            var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var blockerStarted = false;
            var blocker = queue.Enqueue(
                int.MaxValue,
                null!,
                async () =>
                {
                    Volatile.Write(ref blockerStarted, true);
                    return await gate.Task;
                },
                CancellationToken.None);
            await WaitUntilAsync(() => Volatile.Read(ref blockerStarted));

            using var inner = new ProbeHandler(Task.CompletedTask, CreateBodyResponse);
            var handlers = specs.Select(spec => new RateLimitedHttpMessageHandler(inner, spec.Base, spec.Offset, operationQueue: queue)).ToArray();
            var invokers = handlers.Select(static handler => new HttpMessageInvoker(handler, disposeHandler: false)).ToArray();
            var requests = invokers.Select(static (_, index) => new HttpRequestMessage(HttpMethod.Get, $"{PipelineUrl}{index}")).ToArray();
            var calls = invokers.Select((invoker, index) => invoker.SendAsync(requests[index], CancellationToken.None)).ToArray();

            gate.SetResult(0);
            _ = await blocker;
            foreach (var response in await Task.WhenAll(calls))
            {
                response.Dispose();
            }

            foreach (var request in requests)
            {
                request.Dispose();
            }

            foreach (var invoker in invokers)
            {
                invoker.Dispose();
            }

            var released = inner.Snapshot().Select(call => EffectivePriority(specs[IndexFromPath(call.Path)])).ToArray();
            await Assert.That(released.Length).IsEqualTo(specs.Length);
            await Assert.That(released.Zip(released.Skip(1)).All(static pair => pair.First >= pair.Second)).IsTrue();

            foreach (var handler in handlers)
            {
                handler.Dispose();
            }
        })).ThrowsNothing();

    /// <summary>Waits until a condition holds, failing when it does not within the time limit.</summary>
    /// <param name="condition">The condition to wait for.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous wait.</returns>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(PipelineTimeout);
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(1));
        while (!condition())
        {
            _ = await timer.WaitForNextTickAsync(timeout.Token);
        }
    }

    /// <summary>Creates a successful response whose body is the path of the request.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The response.</returns>
    private static HttpResponseMessage CreateBodyResponse(HttpRequestMessage request) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(request.RequestUri!.AbsolutePath)) };

    /// <summary>Reads the key index from a pipeline request path.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The key index.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int KeyFromPath(HttpRequestMessage request) => IndexFromPath(request.RequestUri!.AbsolutePath);

    /// <summary>Reads the trailing index from a pipeline path.</summary>
    /// <param name="path">The path.</param>
    /// <returns>The index.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int IndexFromPath(string path) => int.Parse(path[(path.LastIndexOf('/') + 1)..], CultureInfo.InvariantCulture);

    /// <summary>Gets the cache key of a GET request for a key index.</summary>
    /// <param name="key">The key index.</param>
    /// <returns>The cache key.</returns>
    private static string KeyOfPath(int key)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, $"{PipelineUrl}{key}");
        return RateLimitedHttpMessageHandler.UniqueKeyForRequest(request);
    }

    /// <summary>Gets the queue priority a handler uses, which saturates at the ends of the int range.</summary>
    /// <param name="spec">The base priority and offset.</param>
    /// <returns>The effective priority.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long EffectivePriority((Priority Base, int Offset) spec) => Math.Clamp((long)spec.Base + spec.Offset, int.MinValue, int.MaxValue);

    /// <summary>Flattens headers into sorted lines without the computed body length.</summary>
    /// <param name="headers">The headers.</param>
    /// <returns>The lines joined with a line feed.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string FlattenWithoutLength(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers) =>
        string.Join('\n', headers
            .Where(static header => !string.Equals(header.Key, PipelineLengthHeader, StringComparison.OrdinalIgnoreCase))
            .SelectMany(static header => header.Value.Select(value => $"{header.Key}:{value}"))
            .Order(StringComparer.Ordinal));

    /// <summary>Waits for a response and describes how it ended.</summary>
    /// <param name="call">The pending response.</param>
    /// <returns>The outcome as text.</returns>
    private static async Task<string> OutcomeAsync(Task<HttpResponseMessage> call)
    {
        try
        {
            using var response = await call;
            return $"ok:{await response.Content.ReadAsStringAsync()}";
        }
        catch (OperationCanceledException)
        {
            return CancelledOutcome;
        }
        catch (InvalidOperationException exception)
        {
            return $"fault:{exception.Message}";
        }
    }

    /// <summary>An inner handler that records its calls and waits for a gate before it answers.</summary>
    /// <param name="gate">The task that holds every call until it completes.</param>
    /// <param name="respond">Creates the response for a request.</param>
    private sealed class ProbeHandler(Task gate, Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        /// <summary>The calls received so far.</summary>
        private readonly List<ProbeCall> _calls = [];

        /// <summary>Gets the number of calls received so far.</summary>
        public int Calls
        {
            get
            {
                lock (_calls)
                {
                    return _calls.Count;
                }
            }
        }

        /// <summary>Gets a copy of the calls received so far, in order.</summary>
        /// <returns>The calls.</returns>
        public ProbeCall[] Snapshot()
        {
            lock (_calls)
            {
                return [.. _calls];
            }
        }

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (_calls)
            {
                _calls.Add(new(request.RequestUri!.AbsolutePath, cancellationToken));
            }

            await gate.WaitAsync(cancellationToken);
            return respond(request);
        }
    }

    /// <summary>A handler under test with its gated inner handler, queue and recorded cache calls.</summary>
    private sealed class PipelineHarness : IDisposable
    {
        /// <summary>The gate that holds every inner call.</summary>
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The requests that were sent.</summary>
        private readonly List<HttpRequestMessage> _requests = [];

        /// <summary>What the cache callback received.</summary>
        private readonly List<CachedEntry> _cached = [];

        /// <summary>The queue the handler runs on.</summary>
        private readonly OperationQueue _queue;

        /// <summary>The invoker that sends requests through the handler.</summary>
        private readonly HttpMessageInvoker _invoker;

        /// <summary>Initializes a new instance of the <see cref="PipelineHarness"/> class.</summary>
        /// <param name="respond">Creates the response for a request that reaches the inner handler.</param>
        /// <param name="budget">The byte budget, if any.</param>
        /// <param name="concurrency">The number of operations the queue runs at once.</param>
        public PipelineHarness(Func<HttpRequestMessage, HttpResponseMessage> respond, long? budget = null, int concurrency = PipelineConcurrency)
        {
            _queue = new(concurrency);
            Inner = new(_gate.Task, respond);
            Handler = new(Inner, Priority.UserInitiated, maxBytesToRead: budget, operationQueue: _queue, cacheResultFunc: CacheAsync);
            _invoker = new(Handler, disposeHandler: false);
        }

        /// <summary>Gets the inner handler.</summary>
        public ProbeHandler Inner { get; }

        /// <summary>Gets the handler under test.</summary>
        public RateLimitedHttpMessageHandler Handler { get; }

        /// <summary>Gets what the cache callback received so far.</summary>
        public CachedEntry[] Cached
        {
            get
            {
                lock (_cached)
                {
                    return [.. _cached];
                }
            }
        }

        /// <summary>Sends a request through the handler.</summary>
        /// <param name="method">The method.</param>
        /// <param name="address">The address.</param>
        /// <param name="cancellationToken">The caller cancellation token.</param>
        /// <returns>The pending response.</returns>
        public Task<HttpResponseMessage> SendAsync(HttpMethod method, string address, CancellationToken cancellationToken)
        {
            var request = new HttpRequestMessage(method, address);
            lock (_requests)
            {
                _requests.Add(request);
            }

            return _invoker.SendAsync(request, cancellationToken);
        }

        /// <summary>Lets every held inner call answer.</summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Release() => _ = _gate.TrySetResult();

        /// <inheritdoc />
        public void Dispose()
        {
            _ = _gate.TrySetResult();
            _invoker.Dispose();
            Handler.Dispose();
            _queue.Dispose();
            foreach (var request in _requests)
            {
                request.Dispose();
            }
        }

        /// <summary>Records what the handler passes to the cache callback.</summary>
        /// <param name="request">The request.</param>
        /// <param name="response">The response to cache.</param>
        /// <param name="key">The key the handler computed.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        private async Task CacheAsync(HttpRequestMessage request, HttpResponseMessage response, string key, CancellationToken cancellationToken)
        {
            var body = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            CachedEntry entry = new(
                key,
                RateLimitedHttpMessageHandler.UniqueKeyForRequest(request),
                response.StatusCode,
                response.ReasonPhrase,
                response.Version,
                FlattenWithoutLength(response.Headers),
                FlattenWithoutLength(response.Content.Headers),
                body);

            lock (_cached)
            {
                _cached.Add(entry);
            }
        }
    }

    /// <summary>A request in a generated plan.</summary>
    /// <param name="Key">The index of the address.</param>
    /// <param name="Method">The method.</param>
    private sealed record PipelinePlan(int Key, HttpMethod Method)
    {
        /// <summary>Gets a value indicating whether the method is a read method that is debounced.</summary>
        public bool IsRead => Method == HttpMethod.Get || Method == HttpMethod.Head || Method == HttpMethod.Options;

        /// <summary>Gets the path of the address.</summary>
        public string Path => $"/pipeline/{Key}";

        /// <summary>Gets the address.</summary>
        public string Address => $"{PipelineUrl}{Key}";

        /// <summary>Gets the text that tells apart requests that share one key.</summary>
        public string Identity => $"{Key}:{Method.Method}";

        /// <summary>Gets the cache key of the request.</summary>
        public string CacheKey
        {
            get
            {
                using HttpRequestMessage request = new(Method, Address);
                return RateLimitedHttpMessageHandler.UniqueKeyForRequest(request);
            }
        }
    }

    /// <summary>A generated response for the copy test.</summary>
    /// <param name="Status">The status code.</param>
    /// <param name="Reason">The reason phrase, if any.</param>
    /// <param name="Version">The HTTP version.</param>
    /// <param name="Headers">The response headers.</param>
    /// <param name="Body">The body bytes.</param>
    private sealed record CopyCase(int Status, string? Reason, Version Version, (string Name, string Value)[] Headers, byte[] Body)
    {
        /// <summary>Creates the response that the inner handler returns.</summary>
        /// <returns>The response.</returns>
        public HttpResponseMessage CreateResponse()
        {
            var response = new HttpResponseMessage((HttpStatusCode)Status) { Content = new ByteArrayContent(Body), Version = Version, ReasonPhrase = Reason };

            foreach (var (name, value) in Headers)
            {
                _ = response.Headers.TryAddWithoutValidation(name, value);
                _ = response.Content.Headers.TryAddWithoutValidation(PipelineLanguageHeader, value);
            }

            return response;
        }
    }

    /// <summary>A step in the reset model test.</summary>
    /// <param name="Kind">What the step does.</param>
    /// <param name="Value">The length or limit the step uses.</param>
    private sealed record BudgetStep(BudgetStepKind Kind, int Value);

    /// <summary>A call that reached the inner handler.</summary>
    /// <param name="Path">The path of the request.</param>
    /// <param name="Token">The cancellation token the inner handler received.</param>
    private sealed record ProbeCall(string Path, CancellationToken Token);

    /// <summary>What the cache callback received for one response.</summary>
    /// <param name="Key">The key the handler passed.</param>
    /// <param name="RequestKey">The key computed from the request the handler passed.</param>
    /// <param name="Status">The status code of the response.</param>
    /// <param name="Reason">The reason phrase of the response.</param>
    /// <param name="Version">The version of the response.</param>
    /// <param name="Headers">The flattened response headers.</param>
    /// <param name="ContentHeaders">The flattened content headers.</param>
    /// <param name="Body">The body bytes.</param>
    private sealed record CachedEntry(string Key, string RequestKey, HttpStatusCode Status, string? Reason, Version Version, string Headers, string ContentHeaders, byte[] Body);
}
