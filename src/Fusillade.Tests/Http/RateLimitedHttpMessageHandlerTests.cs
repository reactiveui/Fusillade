// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Globalization;
using System.Net.Http.Headers;
using CsCheck;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests.Http;
#else
namespace Fusillade.Tests.Http;
#endif

/// <summary>Property tests for <see cref="RateLimitedHttpMessageHandler"/>.</summary>
public partial class RateLimitedHttpMessageHandlerTests
{
    /// <summary>The prefix every request key starts with.</summary>
    private const string KeyPrefix = "HttpSchedulerCache_";

    /// <summary>The number of hex characters after the key prefix.</summary>
    private const int KeyHashLength = 64;

    /// <summary>The address used by the date header tests.</summary>
    private const string DatesUrl = "https://lol/dates";

    /// <summary>The base address of requests built by <see cref="BuildRequest"/>.</summary>
    private const string BaseUrl = "https://lol/";

    /// <summary>The header that tells the inner handler how long a response body to return.</summary>
    private const string LengthHeader = "X-Length";

    /// <summary>The largest number of days a date test moves away from the epoch.</summary>
    private const int MaxDays = 5000;

    /// <summary>The largest response body length in the budget tests.</summary>
    private const int MaxLength = 20;

    /// <summary>The largest byte budget in the budget tests.</summary>
    private const int MaxBudget = 40;

    /// <summary>The largest number of requests sent in one budget test.</summary>
    private const int MaxRequests = 8;

    /// <summary>Generates a non-empty alphanumeric token that is valid inside a header value.</summary>
    private static readonly Gen<string> Word = Gen.Char.AlphaNumeric.Array[1, 10].Select(static characters => new string(characters));

    /// <summary>Generates a request method.</summary>
    private static readonly Gen<HttpMethod> Method = Gen.OneOf(
        HttpMethod.Get,
        HttpMethod.Head,
        HttpMethod.Post,
        HttpMethod.Put,
        HttpMethod.Delete,
        HttpMethod.Options);

    /// <summary>Generates a bit set that picks which optional headers a request carries.</summary>
    private static readonly Gen<HeaderSwitch> Switches = Gen.Int[0, (int)HeaderSwitch.All].Select(static value => (HeaderSwitch)value);

    /// <summary>The date that date offsets are counted from.</summary>
    private static readonly DateTimeOffset Epoch = DateTimeOffset.UnixEpoch;

    /// <summary>The optional headers that <see cref="BuildRequest"/> can add.</summary>
    [Flags]
    private enum HeaderSwitch
    {
        /// <summary>No optional headers.</summary>
        None = 0,

        /// <summary>The Accept header.</summary>
        Accept = 1 << 0,

        /// <summary>The Accept-Encoding header.</summary>
        AcceptEncoding = 1 << 1,

        /// <summary>The Referer header.</summary>
        Referrer = 1 << 2,

        /// <summary>A User-Agent product.</summary>
        UserAgentProduct = 1 << 3,

        /// <summary>A User-Agent comment.</summary>
        UserAgentComment = 1 << 4,

        /// <summary>The If-None-Match header.</summary>
        IfNoneMatch = 1 << 5,

        /// <summary>The If-Match header.</summary>
        IfMatch = 1 << 6,

        /// <summary>The If-Range header.</summary>
        IfRange = 1 << 7,

        /// <summary>The Authorization header.</summary>
        Authorization = 1 << 8,

        /// <summary>Every optional header.</summary>
        All = (1 << 9) - 1,
    }

    /// <summary>Verifies that a key has the expected shape and is the same for two identical requests.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldBeStableAndWellFormedAsync() =>
        await Assert.That(static () => Gen.Select(Method, Word, Word, Switches).SampleAsync(static async (method, path, value, switches) =>
        {
            using var first = BuildRequest(method, path, value, switches);
            using var second = BuildRequest(method, path, value, switches);

            var key = RateLimitedHttpMessageHandler.UniqueKeyForRequest(first);

            using (Assert.Multiple())
            {
                await Assert.That(key).IsEqualTo(RateLimitedHttpMessageHandler.UniqueKeyForRequest(second));
                await Assert.That(key).StartsWith(KeyPrefix);
                await Assert.That(key.Length).IsEqualTo(KeyPrefix.Length + KeyHashLength);
            }
        })).ThrowsNothing();

    /// <summary>Verifies that requests which differ in address or method never share a key.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldSeparateAddressAndMethodAsync() =>
        await Assert.That(static () => Gen.Select(Method, Method, Word, Word, Switches).SampleAsync(static async (methodA, methodB, pathA, pathB, switches) =>
        {
            using var first = BuildRequest(methodA, pathA, "shared", switches);
            using var second = BuildRequest(methodB, pathB, "shared", switches);

            var sameKey = RateLimitedHttpMessageHandler.UniqueKeyForRequest(first) == RateLimitedHttpMessageHandler.UniqueKeyForRequest(second);

            await Assert.That(sameKey).IsEqualTo(methodA == methodB && pathA == pathB);
        })).ThrowsNothing();

    /// <summary>Verifies that a header value only changes the key when a header that carries it is switched on.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldSeparateHeaderValuesAsync() =>
        await Assert.That(static () => Gen.Select(Word, Word, Word, Switches).SampleAsync(static async (path, valueA, valueB, switches) =>
        {
            using var first = BuildRequest(HttpMethod.Get, path, valueA, switches);
            using var second = BuildRequest(HttpMethod.Get, path, valueB, switches);

            var sameKey = RateLimitedHttpMessageHandler.UniqueKeyForRequest(first) == RateLimitedHttpMessageHandler.UniqueKeyForRequest(second);

            await Assert.That(sameKey).IsEqualTo(switches == HeaderSwitch.None || string.Equals(valueA, valueB, StringComparison.Ordinal));
        })).ThrowsNothing();

    /// <summary>Verifies that the conditional date headers change the key and are told apart from each other.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldSeparateConditionalDatesAsync() =>
        await Assert.That(static () => Gen.Select(Gen.Int[0, MaxDays], Gen.Int[0, MaxDays]).SampleAsync(static async (daysA, daysB) =>
        {
            using var plain = CreateDatesRequest();
            using var modifiedA = CreateDatesRequest();
            using var modifiedB = CreateDatesRequest();
            using var unmodifiedA = CreateDatesRequest();
            modifiedA.Headers.IfModifiedSince = Epoch.AddDays(daysA);
            modifiedB.Headers.IfModifiedSince = Epoch.AddDays(daysB);
            unmodifiedA.Headers.IfUnmodifiedSince = Epoch.AddDays(daysA);

            var plainKey = RateLimitedHttpMessageHandler.UniqueKeyForRequest(plain);
            var modifiedKeyA = RateLimitedHttpMessageHandler.UniqueKeyForRequest(modifiedA);
            var unmodifiedKeyA = RateLimitedHttpMessageHandler.UniqueKeyForRequest(unmodifiedA);

            using (Assert.Multiple())
            {
                await Assert.That(modifiedKeyA).IsNotEqualTo(plainKey);
                await Assert.That(unmodifiedKeyA).IsNotEqualTo(plainKey);
                await Assert.That(unmodifiedKeyA).IsNotEqualTo(modifiedKeyA);
                await Assert.That(modifiedKeyA == RateLimitedHttpMessageHandler.UniqueKeyForRequest(modifiedB)).IsEqualTo(daysA == daysB);
            }
        })).ThrowsNothing();

    /// <summary>Verifies that sequential GET requests are refused exactly when earlier responses used up the byte budget.</summary>
    /// <param name="cancellationToken">A token used to cancel the test.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ByteBudgetShouldRefuseRequestsOnlyAfterItIsExhaustedAsync(CancellationToken cancellationToken) =>
        await Assert.That(() => Gen.Select(Gen.Int[0, MaxBudget], Gen.Int[0, MaxLength].Array[1, MaxRequests]).SampleAsync(async (budget, lengths) =>
        {
            using var queue = new OperationQueue();
            using var handler = CreateHandler(budget, queue);
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);

            long remaining = budget;
            for (var index = 0; index < lengths.Length; index++)
            {
                var refused = await SendWasRefusedAsync(invoker, HttpMethod.Get, index.ToString(CultureInfo.InvariantCulture), lengths[index], cancellationToken);

                await Assert.That(refused).IsEqualTo(remaining < 0);
                if (remaining >= 0)
                {
                    remaining -= lengths[index];
                }
            }
        })).ThrowsNothing();

    /// <summary>Verifies that only GET, HEAD and OPTIONS requests are subject to an exhausted budget.</summary>
    /// <param name="cancellationToken">A token used to cancel the test.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ExhaustedByteBudgetShouldOnlyRefuseReadMethodsAsync(CancellationToken cancellationToken) =>
        await Assert.That(() => Method.SampleAsync(async method =>
        {
            using var queue = new OperationQueue();
            using var handler = CreateHandler(-1, queue);
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);

            var refused = await SendWasRefusedAsync(invoker, method, "only", 1, cancellationToken);

            var isReadMethod = method == HttpMethod.Get || method == HttpMethod.Head || method == HttpMethod.Options;
            await Assert.That(refused).IsEqualTo(isReadMethod);
        })).ThrowsNothing();

    /// <summary>Verifies that resetting the limit lets requests through again after the budget was exhausted.</summary>
    /// <param name="cancellationToken">A token used to cancel the test.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ResetLimitShouldRestoreBudgetAsync(CancellationToken cancellationToken) =>
        await Assert.That(() => Gen.Select(Gen.Int[0, MaxLength], Gen.Int[1, MaxBudget]).SampleAsync(async (budget, newBudget) =>
        {
            using var queue = new OperationQueue();
            using var handler = CreateHandler(budget, queue);
            using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);

            // The first response is larger than the budget, which pushes the remaining budget below zero.
            _ = await SendWasRefusedAsync(invoker, HttpMethod.Get, "first", budget + 1, cancellationToken);
            var refusedBeforeReset = await SendWasRefusedAsync(invoker, HttpMethod.Get, "second", 1, cancellationToken);

            handler.ResetLimit(newBudget);
            var refusedAfterReset = await SendWasRefusedAsync(invoker, HttpMethod.Get, "third", 1, cancellationToken);

            handler.ResetLimit();
            var refusedAfterUnlimited = await SendWasRefusedAsync(invoker, HttpMethod.Get, "fourth", 1, cancellationToken);

            using (Assert.Multiple())
            {
                await Assert.That(refusedBeforeReset).IsTrue();
                await Assert.That(refusedAfterReset).IsFalse();
                await Assert.That(refusedAfterUnlimited).IsFalse();
            }
        })).ThrowsNothing();

    /// <summary>Builds a request whose optional headers are chosen by a bit set.</summary>
    /// <param name="method">The request method.</param>
    /// <param name="path">The path segment of the address.</param>
    /// <param name="value">The value placed in every switched-on header.</param>
    /// <param name="switches">Bit set that picks which optional headers are present.</param>
    /// <returns>The request.</returns>
    private static HttpRequestMessage BuildRequest(HttpMethod method, string path, string value, HeaderSwitch switches)
    {
        var request = new HttpRequestMessage(method, new Uri($"{BaseUrl}{path}"));
        var headers = request.Headers;

        if ((switches & HeaderSwitch.Accept) != 0)
        {
            headers.Accept.Add(new($"text/{value}"));
        }

        if ((switches & HeaderSwitch.AcceptEncoding) != 0)
        {
            headers.AcceptEncoding.Add(new(value));
        }

        if ((switches & HeaderSwitch.Referrer) != 0)
        {
            headers.Referrer = new($"https://ref.example/{value}");
        }

        if ((switches & HeaderSwitch.UserAgentProduct) != 0)
        {
            headers.UserAgent.Add(new(value, "1.0"));
        }

        if ((switches & HeaderSwitch.UserAgentComment) != 0)
        {
            headers.UserAgent.Add(new($"({value})"));
        }

        if ((switches & HeaderSwitch.IfNoneMatch) != 0)
        {
            headers.IfNoneMatch.Add(CreateEntityTag(value));
        }

        if ((switches & HeaderSwitch.IfMatch) != 0)
        {
            headers.IfMatch.Add(CreateEntityTag(value));
        }

        if ((switches & HeaderSwitch.IfRange) != 0)
        {
            headers.IfRange = new(CreateEntityTag(value));
        }

        if ((switches & HeaderSwitch.Authorization) != 0)
        {
            headers.Authorization = new("Bearer", value);
        }

        return request;
    }

    /// <summary>Creates a quoted entity tag.</summary>
    /// <param name="value">The text inside the quotes.</param>
    /// <returns>The entity tag.</returns>
    private static EntityTagHeaderValue CreateEntityTag(string value) => new($"\"{value}\"");

    /// <summary>Creates a GET request to the date test address.</summary>
    /// <returns>The request.</returns>
    private static HttpRequestMessage CreateDatesRequest() => new(HttpMethod.Get, new Uri(DatesUrl));

    /// <summary>Creates a handler with a byte budget whose inner handler returns a body of the requested length.</summary>
    /// <param name="budget">The byte budget.</param>
    /// <param name="queue">The operation queue the handler runs on.</param>
    /// <returns>The handler.</returns>
    private static RateLimitedHttpMessageHandler CreateHandler(long budget, OperationQueue queue)
    {
        var inner = new TestHttpMessageHandler(static request =>
        {
            var bodyLength = int.Parse(request.Headers.GetValues(LengthHeader).Single(), CultureInfo.InvariantCulture);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[bodyLength]) };
            return Signal.Emit(response);
        });

        return new(inner, Priority.UserInitiated, maxBytesToRead: budget, operationQueue: queue);
    }

    /// <summary>Sends one request and reports whether the handler refused it by cancelling.</summary>
    /// <param name="invoker">The invoker wrapping the handler.</param>
    /// <param name="method">The request method.</param>
    /// <param name="name">A name that makes the request address unique.</param>
    /// <param name="length">The length of the body the inner handler returns.</param>
    /// <param name="cancellationToken">A token used to cancel the request.</param>
    /// <returns><see langword="true"/> when the request was cancelled.</returns>
    private static async Task<bool> SendWasRefusedAsync(HttpMessageInvoker invoker, HttpMethod method, string name, int length, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(method, new Uri($"{BaseUrl}budget/{name}"));
        request.Headers.Add(LengthHeader, length.ToString(CultureInfo.InvariantCulture));

        try
        {
            using var response = await invoker.SendAsync(request, cancellationToken);
            return false;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
    }
}
