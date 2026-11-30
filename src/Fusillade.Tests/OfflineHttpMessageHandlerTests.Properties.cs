// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Globalization;
using CsCheck;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests;
#else
namespace Fusillade.Tests;
#endif

/// <summary>Property tests for <see cref="OfflineHttpMessageHandler"/> and its round trip with the saving side.</summary>
public partial class OfflineHttpMessageHandlerTests
{
    /// <summary>The largest body, in bytes, served by the offline answer test.</summary>
    private const int MaxBodyBytes = 64 * 1024;

    /// <summary>The largest body, in bytes, saved by the round trip test.</summary>
    private const int MaxRoundTripBytes = 64;

    /// <summary>The number of addresses the round trip test draws from.</summary>
    private const int RoundTripUrls = 3;

    /// <summary>The number of Accept variants, which feed the request key, in the round trip test.</summary>
    private const int RoundTripAccepts = 3;

    /// <summary>The number of trace values, which do not feed the request key, in the round trip test.</summary>
    private const int RoundTripTraces = 4;

    /// <summary>The largest number of steps in the round trip test.</summary>
    private const int MaxRoundTripSteps = 16;

    /// <summary>The largest number of callers that share one failing save.</summary>
    private const int MaxCallers = 4;

    /// <summary>The address prefix used by the property tests.</summary>
    private const string OfflineUrl = "https://lol/offline/";

    /// <summary>The name of a header that does not feed the request key.</summary>
    private const string TraceHeader = "X-Trace";

    /// <summary>The longest time a test waits for a condition.</summary>
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(30);

    /// <summary>Generates a short string of letters and digits.</summary>
    private static readonly Gen<string> Text = Gen.Char.AlphaNumeric.Array[1, 8].Select(static characters => new string(characters));

    /// <summary>Generates any request method.</summary>
    private static readonly Gen<HttpMethod> AnyMethod = Gen.OneOf(
        HttpMethod.Get,
        HttpMethod.Head,
        HttpMethod.Options,
        HttpMethod.Post,
        HttpMethod.Put,
        HttpMethod.Delete,
        HttpMethod.Patch);

    /// <summary>Generates the steps of the round trip test.</summary>
    private static readonly Gen<RoundTripStep[]> RoundTripSteps = Gen.Select(
        Gen.Int[0, (int)StepKind.OfflineGet],
        Gen.Int[0, RoundTripUrls - 1],
        Gen.Int[0, RoundTripAccepts - 1],
        Gen.Int[0, RoundTripTraces - 1],
        Gen.Byte.Array[0, MaxRoundTripBytes],
        Gen.Bool,
        static (kind, url, accept, trace, body, useSecondMethod) => new RoundTripStep((StepKind)kind, url, accept, trace, body, useSecondMethod)).Array[1, MaxRoundTripSteps];

    /// <summary>Generates a request and two different bodies.</summary>
    private static readonly Gen<(HttpMethod Method, string Path, byte[] ExplicitBody, byte[] CacheBody)> DistinctBodies = Gen.Select(
        AnyMethod,
        Text,
        Gen.Byte.Array[0, MaxRoundTripBytes],
        Gen.Byte.Array[0, MaxRoundTripBytes]).Where(static (_, _, explicitBody, cacheBody) => !explicitBody.AsSpan().SequenceEqual(cacheBody));

    /// <summary>The body the inner handler returns in the failing save test.</summary>
    private static readonly byte[] SavedBody = "saved"u8.ToArray();

    /// <summary>The kinds of step in the round trip test.</summary>
    private enum StepKind
    {
        /// <summary>A GET sent through the rate limited handler, which saves its response.</summary>
        OnlineGet = 0,

        /// <summary>A write method sent through the rate limited handler.</summary>
        OnlineWrite = 1,

        /// <summary>A GET sent through the offline handler.</summary>
        OfflineGet = 2,
    }

    /// <summary>Verifies that the handler answers with exactly the bytes it is given, or with 503 for none, and passes the request key and token through.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task OfflineAnswerShouldMatchTheRetrievedBytesAsync() =>
        await Assert.That(static () => Gen.Select(AnyMethod, Text, Gen.Byte.Array[0, MaxBodyBytes], Gen.Bool).SampleAsync(static async (method, path, body, hasBody) =>
        {
            using var source = new CancellationTokenSource();
            string? seenKey = null;
            var seenToken = CancellationToken.None;
            using var handler = new OfflineHttpMessageHandler((_, key, token) =>
            {
                seenKey = key;
                seenToken = token;
                return Task.FromResult(hasBody ? body : null);
            });
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
            using var request = new HttpRequestMessage(method, $"{OfflineUrl}{path}");

            using var response = await invoker.SendAsync(request, source.Token);

            using (Assert.Multiple())
            {
                await Assert.That(response.StatusCode).IsEqualTo(hasBody ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
                await Assert.That(seenKey).IsEqualTo(RateLimitedHttpMessageHandler.UniqueKeyForRequest(request));
                await Assert.That(seenToken).IsEqualTo(source.Token);
                if (hasBody)
                {
                    var actualBody = await response.Content.ReadAsByteArrayAsync();
                    await Assert.That(body.AsSpan().SequenceEqual(actualBody)).IsTrue();
                }
            }
        })).ThrowsNothing();

    /// <summary>Verifies that an explicit retrieve function beats the request cache, that the request cache is used without one, and that having neither always fails.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task RetrieveFunctionShouldTakePrecedenceOverRequestCacheAsync() =>
        await Assert.That(static () => DistinctBodies.SampleAsync(VerifyPrecedenceAsync, threads: 1)).ThrowsNothing();

    /// <summary>Verifies that offline answers equal the last GET body saved for the same key, that other keys give 503, and that writes never create entries.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task OfflineAnswersShouldMatchSavedResponsesAsync() =>
        await Assert.That(static () => RoundTripSteps.SampleAsync(static async steps =>
        {
            var cache = new ModelCache();
            var currentBody = Array.Empty<byte>();
            using var inner = new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(currentBody) }, Task.CompletedTask);
            using var queue = new OperationQueue();
            using var online = new RateLimitedHttpMessageHandler(inner, Priority.UserInitiated, operationQueue: queue, cacheResultFunc: cache.SaveAsync);
            using var offline = new OfflineHttpMessageHandler(cache.FetchAsync);
            using var onlineInvoker = new HttpMessageInvoker(online, disposeHandler: false);
            using var offlineInvoker = new HttpMessageInvoker(offline, disposeHandler: false);
            var saved = new Dictionary<(int Url, int Accept), byte[]>();

            foreach (var step in steps)
            {
                using var request = step.CreateRequest();
                if (step.Kind == StepKind.OfflineGet)
                {
                    using var response = await offlineInvoker.SendAsync(request, CancellationToken.None);
                    await AssertOfflineResponseAsync(response, saved.GetValueOrDefault((step.Url, step.Accept)));
                    continue;
                }

                currentBody = step.Body;
                using var onlineResponse = await onlineInvoker.SendAsync(request, CancellationToken.None);
                await WaitUntilAsync(() => online.InflightRequestCount == 0);
                if (step.Kind == StepKind.OnlineGet)
                {
                    saved[(step.Url, step.Accept)] = step.Body;
                }
            }
        })).ThrowsNothing();

    /// <summary>Verifies that a failing retrieve function faults the send, and that a failing save faults every debounced caller with the same exception.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task CacheFailuresShouldReachTheCallersAsync() =>
        await Assert.That(static () => Gen.Select(Text, Gen.Int[1, MaxCallers]).SampleAsync(static async (message, callers) =>
        {
            InvalidOperationException failure = new(message);
            using var retrieveHandler = new OfflineHttpMessageHandler((_, _, _) => Task.FromException<byte[]?>(failure));
            using var retrieveInvoker = new HttpMessageInvoker(retrieveHandler, disposeHandler: false);
            using var retrieveRequest = new HttpRequestMessage(HttpMethod.Get, OfflineUrl);

            var retrieveFailure = await Capture(() => retrieveInvoker.SendAsync(retrieveRequest, CancellationToken.None));
            await Assert.That(retrieveFailure).IsSameReferenceAs(failure);

            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var inner = new DelegateHandler(static _ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(SavedBody) }, gate.Task);
            using var queue = new OperationQueue();
            using var online = new RateLimitedHttpMessageHandler(inner, Priority.UserInitiated, operationQueue: queue, cacheResultFunc: (_, _, _, _) => Task.FromException(failure));
            using var invoker = new HttpMessageInvoker(online, disposeHandler: false);
            var requests = Enumerable.Range(0, callers).Select(static _ => new HttpRequestMessage(HttpMethod.Get, OfflineUrl)).ToArray();
            var sends = requests.Select(request => Capture(() => invoker.SendAsync(request, CancellationToken.None))).ToArray();

            await Assert.That(online.InflightRequestCount).IsEqualTo(1);
            gate.SetResult();
            foreach (var send in sends)
            {
                await Assert.That(await send).IsSameReferenceAs(failure);
            }

            foreach (var request in requests)
            {
                request.Dispose();
            }
        })).ThrowsNothing();

    /// <summary>Checks the retrieve precedence for one request; it must not run beside other iterations because it changes the shared request cache.</summary>
    /// <param name="method">The request method.</param>
    /// <param name="path">The request path.</param>
    /// <param name="explicitBody">The body the explicit retrieve function returns.</param>
    /// <param name="cacheBody">The body the request cache returns.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous check.</returns>
    private static async Task VerifyPrecedenceAsync(HttpMethod method, string path, byte[] explicitBody, byte[] cacheBody)
    {
        using var scope = new NetCacheTestScope();
        var cache = new RecordingRequestCache();
        cache.SetFetchedBytes(cacheBody);
        var explicitHandler = new OfflineHttpMessageHandler((_, _, _) => Task.FromResult<byte[]?>(explicitBody));
        var fallbackHandler = new OfflineHttpMessageHandler(null);
        var explicitInvoker = new HttpMessageInvoker(explicitHandler, disposeHandler: false);
        var fallbackInvoker = new HttpMessageInvoker(fallbackHandler, disposeHandler: false);
        var request = new HttpRequestMessage(method, $"{OfflineUrl}{path}");

        // Each send reads the shared request cache before its first await, so the cache can be swapped between the sends.
        NetCache.RequestCacheState = null;
        NetCache.UnitTestRequestCacheState = null;
        var neither = Capture(() => fallbackInvoker.SendAsync(request, CancellationToken.None));

        NetCache.RequestCacheState = cache;
        var explicitSend = explicitInvoker.SendAsync(request, CancellationToken.None);
        var fallbackSend = fallbackInvoker.SendAsync(request, CancellationToken.None);

        var neitherFailure = await neither;
        using var explicitResponse = await explicitSend;
        using var fallbackResponse = await fallbackSend;
        using (Assert.Multiple())
        {
            await Assert.That(neitherFailure).IsTypeOf<InvalidOperationException>();
            var actualExplicitBody = await explicitResponse.Content.ReadAsByteArrayAsync();
            var actualCacheBody = await fallbackResponse.Content.ReadAsByteArrayAsync();
            await Assert.That(explicitBody.AsSpan().SequenceEqual(actualExplicitBody)).IsTrue();
            await Assert.That(cacheBody.AsSpan().SequenceEqual(actualCacheBody)).IsTrue();
        }

        request.Dispose();
        explicitInvoker.Dispose();
        fallbackInvoker.Dispose();
        explicitHandler.Dispose();
        fallbackHandler.Dispose();
    }

    /// <summary>Waits until a condition holds, failing when it does not within the time limit.</summary>
    /// <param name="condition">The condition to wait for.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous wait.</returns>
    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource timeout = new(WaitLimit);
        using PeriodicTimer timer = new(TimeSpan.FromMilliseconds(1));
        while (!condition())
        {
            _ = await timer.WaitForNextTickAsync(timeout.Token);
        }
    }

    /// <summary>Runs a send and returns the exception it fails with.</summary>
    /// <param name="send">Starts the send.</param>
    /// <returns>The exception, or <see langword="null"/> when the send succeeded.</returns>
    private static async Task<Exception?> Capture(Func<Task<HttpResponseMessage>> send)
    {
        try
        {
            using var response = await send();
            return null;
        }
        catch (InvalidOperationException exception)
        {
            return exception;
        }
    }

    /// <summary>Checks an offline response against the body that was last saved, if any.</summary>
    /// <param name="response">The offline response.</param>
    /// <param name="expected">The saved body, or <see langword="null"/> when nothing was saved.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous check.</returns>
    private static async Task AssertOfflineResponseAsync(HttpResponseMessage response, byte[]? expected)
    {
        if (expected is null)
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
            return;
        }

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var actualBody = await response.Content.ReadAsByteArrayAsync();
        await Assert.That(expected.AsSpan().SequenceEqual(actualBody)).IsTrue();
    }

    /// <summary>A request cache backed by a dictionary.</summary>
    private sealed class ModelCache : IRequestCache
    {
        /// <summary>The saved bodies by key.</summary>
        private readonly Dictionary<string, byte[]> _entries = [];

        /// <inheritdoc />
        public async Task SaveAsync(HttpRequestMessage request, HttpResponseMessage response, string key, CancellationToken ct)
        {
            var body = await response.Content.ReadAsByteArrayAsync(ct);
            lock (_entries)
            {
                _entries[key] = body;
            }
        }

        /// <inheritdoc />
        public Task<byte[]?> FetchAsync(HttpRequestMessage request, string key, CancellationToken ct)
        {
            lock (_entries)
            {
                return Task.FromResult(_entries.GetValueOrDefault(key));
            }
        }
    }

    /// <summary>An inner handler that waits for a gate and then answers with a created response.</summary>
    /// <param name="respond">Creates the response.</param>
    /// <param name="gate">The task that holds every call until it completes.</param>
    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> respond, Task gate) : HttpMessageHandler
    {
        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await gate.WaitAsync(cancellationToken);
            return respond(request);
        }
    }

    /// <summary>A step of the round trip test.</summary>
    /// <param name="Kind">What the step does.</param>
    /// <param name="Url">The index of the address.</param>
    /// <param name="Accept">The index of the Accept value, which feeds the request key.</param>
    /// <param name="Trace">The index of the trace value, which does not feed the request key.</param>
    /// <param name="Body">The body the online fetch returns.</param>
    /// <param name="UseSecondMethod">Picks PUT instead of POST for write steps.</param>
    private sealed record RoundTripStep(StepKind Kind, int Url, int Accept, int Trace, byte[] Body, bool UseSecondMethod)
    {
        /// <summary>Creates the request for this step.</summary>
        /// <returns>The request.</returns>
        public HttpRequestMessage CreateRequest()
        {
            var method = HttpMethod.Get;
            if (Kind == StepKind.OnlineWrite)
            {
                method = UseSecondMethod ? HttpMethod.Put : HttpMethod.Post;
            }

            var request = new HttpRequestMessage(method, $"{OfflineUrl}{Url}");
            request.Headers.Accept.Add(new($"text/a{Accept.ToString(CultureInfo.InvariantCulture)}"));
            _ = request.Headers.TryAddWithoutValidation(TraceHeader, Trace.ToString(CultureInfo.InvariantCulture));
            return request;
        }
    }
}
