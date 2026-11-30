// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Globalization;

#if REACTIVE_SHIM
namespace Fusillade.Reactive;
#else
namespace Fusillade;
#endif

/// <summary>A http handler which will limit the rate at which we can read.</summary>
/// <param name="handler">The handler we are wrapping.</param>
/// <param name="basePriority">The base priority of the request.</param>
/// <param name="priority">The priority of the request.</param>
/// <param name="maxBytesToRead">The maximum number of bytes we can read.</param>
/// <param name="operationQueue">The operation queue on which to run the operation.</param>
/// <param name="cacheResultFunc">A method that is called if we need to get cached results.</param>
[DebuggerDisplay("RateLimitedHttpMessageHandler: Priority = {_priority}")]
public class RateLimitedHttpMessageHandler(
    HttpMessageHandler? handler,
    Priority basePriority,
    int priority = 0,
    long? maxBytesToRead = null,
    OperationQueue? operationQueue = null,
    Func<HttpRequestMessage, HttpResponseMessage, string, CancellationToken, Task>? cacheResultFunc = null) : LimitingHttpMessageHandler(handler)
{
    /// <summary>Buffer size (32 KB) used when copying a response body so it can be cached.</summary>
    private const int CopyBufferSize = 32 * 1024;

    /// <summary>The request headers that affect the response, in key order.</summary>
    private static readonly string[] KeyHeaders =
    [
        "Accept", "Accept-Encoding", "Referer", "User-Agent", "If-None-Match", "If-Match", "If-Modified-Since",
        "If-Unmodified-Since", "If-Range", "Authorization", "Range", "Accept-Language", "Cookie",
    ];

    /// <summary>The effective priority, saturated so overflow cannot reverse queue order.</summary>
    private readonly int _priority = (int)Math.Min(int.MaxValue, Math.Max(int.MinValue, (long)basePriority + priority));

    /// <summary>Guards the byte budget, which concurrent responses update together.</summary>
    private readonly Lock _budgetLock = new();

    /// <summary>The set of in-flight requests, keyed by their unique request key.</summary>
    private readonly Dictionary<string, InflightRequest> _inflightResponses = [];

    /// <summary>The remaining byte budget, or <see langword="null"/> for unlimited.</summary>
    private long? _maxBytesToRead = maxBytesToRead;

    /// <summary>
    /// Gets the number of distinct requests currently in flight (one entry per
    /// unique request key). Exposed so tests can deterministically observe
    /// debouncing rather than relying on timing.
    /// </summary>
    internal int InflightRequestCount
    {
        get
        {
            lock (_inflightResponses)
            {
                return _inflightResponses.Count;
            }
        }
    }

    /// <summary>
    /// Gets the total number of callers attached across all in-flight requests.
    /// Two requests that debounce onto the same key contribute a count of two
    /// while only producing a single <see cref="InflightRequestCount"/> entry.
    /// </summary>
    internal int TotalInflightReferenceCount
    {
        get
        {
            lock (_inflightResponses)
            {
                var count = 0;
                foreach (var request in _inflightResponses.Values)
                {
                    count += request.ReferenceCount;
                }

                return count;
            }
        }
    }

    /// <summary>Generates a unique key for a <see cref="HttpRequestMessage"/>.</summary>
    /// <param name="request">The request to generate a unique key for.</param>
    /// <returns>The unique key. The same request gives the same key in every process.</returns>
    public static string UniqueKeyForRequest(HttpRequestMessage request)
    {
        ArgumentExceptionHelper.ThrowIfNull(request);

        var text = new StringBuilder();
        var uri = request.RequestUri;
        AppendKeyPart(text, uri is { IsAbsoluteUri: true } ? uri.AbsoluteUri : uri?.OriginalString);
        AppendKeyPart(text, request.Method.Method);

        foreach (var header in KeyHeaders)
        {
            // Use complete, individually formatted header values, including parameters and values added without validation.
            if (request.Headers.TryGetValues(header, out var values))
            {
                foreach (var value in values)
                {
                    AppendKeyPart(text, value);
                }
            }

            // End the list even when the header is absent, so values cannot shift between headers.
            AppendKeyPart(text, null);
        }

        return $"HttpSchedulerCache_{RequestKeyHash.ToLowerHex(text.ToString())}";
    }

    /// <inheritdoc />
    public override void ResetLimit(long? maxBytesToRead)
    {
        lock (_budgetLock)
        {
            _maxBytesToRead = maxBytesToRead;
        }
    }

    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentExceptionHelper.ThrowIfNull(request);

        var method = request.Method;
        if (method != HttpMethod.Get && method != HttpMethod.Head && method != HttpMethod.Options)
        {
            return base.SendAsync(request, cancellationToken);
        }

        if (IsBudgetExhausted())
        {
            return CreateCancelledTaskAsync(cancellationToken);
        }

        var cacheResult = cacheResultFunc;
        if (cacheResult is null && NetCache.RequestCache is not null)
        {
            cacheResult = NetCache.RequestCache.SaveAsync;
        }

        var key = UniqueKeyForRequest(request);
        CancellationTokenSource? realToken = null;
        InflightRequest ret;

        lock (_inflightResponses)
        {
            if (_inflightResponses.TryGetValue(key, out var existingRequest))
            {
                existingRequest.AddRef();
                ret = existingRequest;
            }
            else
            {
                realToken = new();
                var token = realToken;
                ret = new(() =>
                {
                    lock (_inflightResponses)
                    {
                        _ = _inflightResponses.Remove(key);
                    }

                    try
                    {
                        token.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // The underlying request already completed and disposed the
                        // token, so there is nothing left to cancel.
                    }
                });

                _inflightResponses[key] = ret;
            }
        }

        if (realToken is not null)
        {
            var queue = operationQueue ?? NetCache.OperationQueue;

            _ = CompleteInflightRequestAsync(queue, ret, request, key, realToken, cacheResult);
        }

        return ret.WaitAsync(cancellationToken);
    }

    /// <summary>Appends a length-prefixed value or a marker that cannot be mistaken for a length.</summary>
    /// <param name="text">The text to hash.</param>
    /// <param name="value">The value, or null to write the marker.</param>
    private static void AppendKeyPart(StringBuilder text, string? value)
    {
        if (value is null)
        {
            _ = text.Append("-:");
            return;
        }

        _ = text.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }

    /// <summary>Creates a task that is already in the cancelled state.</summary>
    /// <param name="cancellationToken">The token to associate with the cancellation.</param>
    /// <returns>A cancelled task.</returns>
    private static Task<HttpResponseMessage> CreateCancelledTaskAsync(CancellationToken cancellationToken)
    {
        var tcs = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
#if NET5_0_OR_GREATER
        tcs.SetCanceled(cancellationToken);
#else
        _ = cancellationToken;
        tcs.SetCanceled();
#endif
        return tcs.Task;
    }

    /// <summary>Buffers the response body so it can be cached, returning a fresh response with the buffered content.</summary>
    /// <param name="request">The originating request.</param>
    /// <param name="response">The response whose body is buffered.</param>
    /// <param name="key">The cache key for the request.</param>
    /// <param name="cacheResult">The callback that persists the buffered response.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    /// <returns>A response backed by the buffered content.</returns>
    private static async Task<HttpResponseMessage> CopyAndCacheResponseAsync(
        HttpRequestMessage request,
        HttpResponseMessage response,
        string key,
        Func<HttpRequestMessage, HttpResponseMessage, string, CancellationToken, Task> cacheResult,
        CancellationToken cancellationToken)
    {
        var ms = new MemoryStream();
#if NET5_0_OR_GREATER
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
#else
        var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
#endif
        await stream.CopyToAsync(ms, CopyBufferSize, cancellationToken).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();

        // The copy must keep the status line; a bare new HttpResponseMessage() would turn every response into a 200 OK.
        var newResp = new HttpResponseMessage(response.StatusCode) { ReasonPhrase = response.ReasonPhrase, Version = response.Version, RequestMessage = response.RequestMessage };
        foreach (var kvp in response.Headers)
        {
            _ = newResp.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
        }

        var newContent = new ByteArrayContent(ms.ToArray());
        foreach (var kvp in response.Content.Headers)
        {
            _ = newContent.Headers.TryAddWithoutValidation(kvp.Key, kvp.Value);
        }

        newResp.Content = newContent;

        await cacheResult(request, newResp, key, cancellationToken).ConfigureAwait(false);

        return newResp;
    }

    /// <summary>Gets a value indicating whether the byte budget has been used up.</summary>
    /// <returns><see langword="true"/> when the remaining budget is below zero.</returns>
    private bool IsBudgetExhausted()
    {
        lock (_budgetLock)
        {
            return _maxBytesToRead < 0;
        }
    }

    /// <summary>Takes bytes off the byte budget, if there is one.</summary>
    /// <param name="length">The number of bytes read.</param>
    private void DeductFromBudget(long length)
    {
        // Responses finish on several threads, so the read and the write have to happen together or deductions are lost.
        lock (_budgetLock)
        {
            if (_maxBytesToRead is { } remaining)
            {
                _maxBytesToRead = remaining - length;
            }
        }
    }

    /// <summary>Completes a shared in-flight response from the queued operation.</summary>
    /// <param name="queue">The queue that schedules the request.</param>
    /// <param name="inflightRequest">The shared in-flight request state.</param>
    /// <param name="request">The originating request.</param>
    /// <param name="key">The cache key for the request.</param>
    /// <param name="realToken">The cancellation source that owns the underlying request.</param>
    /// <param name="cacheResult">The optional callback that persists the response.</param>
    /// <returns>A task representing the completion publication.</returns>
    private async Task CompleteInflightRequestAsync(
        OperationQueue queue,
        InflightRequest inflightRequest,
        HttpRequestMessage request,
        string key,
        CancellationTokenSource realToken,
        Func<HttpRequestMessage, HttpResponseMessage, string, CancellationToken, Task>? cacheResult)
    {
        try
        {
            var response = await queue.Enqueue(
                    _priority,
                    null!,
                    () => FetchAndCacheAsync(request, key, cacheResult, realToken.Token),
                    realToken.Token)
                .ConfigureAwait(false);

            _ = inflightRequest.TrySetResult(response);
        }
        catch (OperationCanceledException) when (realToken.IsCancellationRequested)
        {
            _ = inflightRequest.TrySetCanceled(realToken.Token);
        }
        catch (Exception ex)
        {
            _ = inflightRequest.TrySetException(ex);
        }
        finally
        {
            lock (_inflightResponses)
            {
                if (_inflightResponses.TryGetValue(key, out var currentRequest)
                    && ReferenceEquals(currentRequest, inflightRequest))
                {
                    _ = _inflightResponses.Remove(key);
                }
            }

            realToken.Dispose();
        }
    }

    /// <summary>Sends the request through the inner handler and optionally caches the result.</summary>
    /// <param name="request">The request to send.</param>
    /// <param name="key">The cache key for the request.</param>
    /// <param name="cacheResult">The optional callback that persists the response.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    /// <returns>The response from the inner handler.</returns>
    private async Task<HttpResponseMessage> FetchAndCacheAsync(
        HttpRequestMessage request,
        string key,
        Func<HttpRequestMessage, HttpResponseMessage, string, CancellationToken, Task>? cacheResult,
        CancellationToken cancellationToken)
    {
        var resp = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (resp.Content is { } content && content.Headers.ContentLength is { } length)
        {
            DeductFromBudget(length);
        }

        if (cacheResult is not null && resp.Content is not null)
        {
            resp = await CopyAndCacheResponseAsync(request, resp, key, cacheResult, cancellationToken).ConfigureAwait(false);
        }

        return resp;
    }
}
