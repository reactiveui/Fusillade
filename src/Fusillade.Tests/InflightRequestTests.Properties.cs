// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using CsCheck;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests;
#else
namespace Fusillade.Tests;
#endif

/// <summary>Property tests for <see cref="InflightRequest"/>.</summary>
public partial class InflightRequestTests
{
    /// <summary>The number of operations in <see cref="InflightOperation"/>.</summary>
    private const int OperationCount = 9;

    /// <summary>The largest number of operations in one generated sequence.</summary>
    private const int MaxOperations = 24;

    /// <summary>The largest number of callers that share one response.</summary>
    private const int MaxCallers = 8;

    /// <summary>The largest response body, in bytes.</summary>
    private const int MaxBodyBytes = 64 * 1024;

    /// <summary>The lowest status code that is generated.</summary>
    private const int MinStatusCode = 100;

    /// <summary>The highest status code that is generated.</summary>
    private const int MaxStatusCode = 599;

    /// <summary>The largest number of extra references or waiters that a test adds.</summary>
    private const int MaxExtra = 5;

    /// <summary>The number of completion kinds.</summary>
    private const int CompletionKindCount = 3;

    /// <summary>The name of the header that carries the computed body length.</summary>
    private const string ContentLengthHeader = "Content-Length";

    /// <summary>The name of the content header that the clone tests fill.</summary>
    private const string ContentLanguageHeader = "Content-Language";

    /// <summary>Generates a short string of letters and digits.</summary>
    private static readonly Gen<string> Text = Gen.Char.AlphaNumeric.Array[1, 8].Select(static characters => new string(characters));

    /// <summary>Generates a sequence of operations.</summary>
    private static readonly Gen<InflightOperation[]> Operations = Gen.Int[0, OperationCount - 1]
        .Select(static value => (InflightOperation)value)
        .Array[0, MaxOperations];

    /// <summary>Generates a way of completing a request.</summary>
    private static readonly Gen<Completion> AnyCompletion = Gen.Int[0, CompletionKindCount - 1].Select(static value => (Completion)value);

    /// <summary>Generates an HTTP version.</summary>
    private static readonly Gen<Version> AnyVersion = Gen.OneOf(new Version(1, 0), new Version(1, 1), new Version(2, 0));

    /// <summary>Generates the header names and values added to a response.</summary>
    private static readonly Gen<(string Name, string Value)[]> AnyHeaders = Gen.Select(Text, Text, static (name, value) => ($"X-{name}", value)).Array[0, 5];

    /// <summary>The operations a generated sequence is made of.</summary>
    private enum InflightOperation
    {
        /// <summary>Adds a caller reference.</summary>
        AddReference = 0,

        /// <summary>Removes a caller reference.</summary>
        Cancel = 1,

        /// <summary>Waits without a cancellable token.</summary>
        WaitUncancellable = 2,

        /// <summary>Waits with a token that is already cancelled.</summary>
        WaitCancelledToken = 3,

        /// <summary>Waits with a live token and cancels it straight away.</summary>
        WaitThenCancel = 4,

        /// <summary>Waits with a live token that stays live.</summary>
        WaitKeepToken = 5,

        /// <summary>Completes with a response.</summary>
        CompleteWithResult = 6,

        /// <summary>Completes with an exception.</summary>
        CompleteWithException = 7,

        /// <summary>Completes as cancelled.</summary>
        CompleteAsCancelled = 8,
    }

    /// <summary>The ways a request can complete, and what a waiter sees.</summary>
    private enum Completion
    {
        /// <summary>A response.</summary>
        Response = 0,

        /// <summary>An exception.</summary>
        Exception = 1,

        /// <summary>A cancellation.</summary>
        Cancelled = 2,
    }

    /// <summary>Verifies that reference counts, the fully cancelled callback and every waiter outcome match a simple model for any sequence of operations.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task OperationSequencesShouldMatchReferenceCountModelAsync() =>
        await Assert.That(static () => Operations.SampleAsync(static async operations =>
        {
            using var harness = new InflightHarness();
            foreach (var operation in operations)
            {
                await harness.ApplyAsync(operation);

                using (Assert.Multiple())
                {
                    await Assert.That(harness.Request.ReferenceCount).IsEqualTo(harness.ExpectedReferences);
                    await Assert.That(harness.CancelCalls).IsEqualTo(harness.ExpectedCancelCalls);
                }
            }

            await harness.FinishAndVerifyAsync();
        })).ThrowsNothing();

    /// <summary>Verifies that only one of the completion methods wins when they race, and that every waiter sees the winner's outcome.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ConcurrentCompletionsShouldHaveExactlyOneWinnerAsync() =>
        await Assert.That(static () => Gen.Select(AnyCompletion.Array[2, MaxCallers], Gen.Int[1, MaxExtra]).SampleAsync(static async (completions, waiterCount) =>
        {
            using var request = new InflightRequest(static () => { });
            var waiters = Enumerable.Range(0, waiterCount).Select(_ => request.WaitAsync(CancellationToken.None)).ToArray();
            var sources = new List<HttpResponseMessage>();

            var attempts = completions.Select(completion => Task.Run(() => Complete(request, completion, sources))).ToArray();
            var results = await Task.WhenAll(attempts);

            var winners = results.Select(static (won, index) => (won, index)).Where(static pair => pair.won).ToArray();
            var winnerKind = completions[winners[0].index];
            var observed = new List<HttpResponseMessage>();
            foreach (var waiter in waiters)
            {
                await Assert.That(await ObserveAsync(waiter, observed)).IsEqualTo(winnerKind);
            }

            await Assert.That(winners.Length).IsEqualTo(1);

            DisposeAll(observed);
            DisposeAll(sources);
        })).ThrowsNothing();

    /// <summary>Verifies that every waiter, whether it started before or after completion, sees the same failure that completed the request.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task FailedCompletionShouldReachEveryWaiterAsync() =>
        await Assert.That(static () => Gen.Select(Text, Gen.Int[0, MaxExtra], Gen.Int[0, MaxExtra]).SampleAsync(static async (message, before, after) =>
        {
            using var request = new InflightRequest(static () => { });
            using var source = new CancellationTokenSource();
            InvalidOperationException failure = new(message);
            var earlier = Enumerable.Range(0, before).Select(_ => request.WaitAsync(CancellationToken.None)).ToList();

            var completed = request.TrySetException(failure);
            var later = Enumerable.Range(0, after).Select(_ => request.WaitAsync(CancellationToken.None)).ToList();
            later.Add(request.WaitAsync(source.Token));

            await Assert.That(completed).IsTrue();
            foreach (var waiter in earlier.Concat(later))
            {
                await Assert.That(await CaptureAsync(waiter)).IsSameReferenceAs(failure);
            }
        })).ThrowsNothing();

    /// <summary>Verifies that every waiter sees a cancellation when the request is completed as cancelled.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task CancelledCompletionShouldReachEveryWaiterAsync() =>
        await Assert.That(static () => Gen.Select(Gen.Int[0, MaxExtra], Gen.Int[0, MaxExtra]).SampleAsync(static async (before, after) =>
        {
            using var request = new InflightRequest(static () => { });
            var earlier = Enumerable.Range(0, before).Select(_ => request.WaitAsync(CancellationToken.None)).ToList();

            var completed = request.TrySetCanceled(CancellationToken.None);
            var later = Enumerable.Range(0, after).Select(_ => request.WaitAsync(CancellationToken.None)).ToList();

            await Assert.That(completed).IsTrue();
            foreach (var waiter in earlier.Concat(later))
            {
                await Assert.That(await CaptureAsync(waiter)).IsAssignableTo<OperationCanceledException>();
            }
        })).ThrowsNothing();

    /// <summary>Verifies that an uncancellable wait never changes the count, a pre-cancelled wait removes exactly one reference, and a token cancelled after completion changes nothing.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task WaitAsyncShouldAdjustReferencesOnlyForCancelledWaitersAsync() =>
        await Assert.That(static () => Gen.Int[0, MaxExtra].SampleAsync(static async extraReferences =>
        {
            using var request = new InflightRequest(static () => { });
            using var response = new HttpResponseMessage(HttpStatusCode.OK);
            for (var index = 0; index < extraReferences; index++)
            {
                request.AddRef();
            }

            var start = request.ReferenceCount;
            var uncancellable = request.WaitAsync(CancellationToken.None);
            var afterUncancellable = request.ReferenceCount;

            using var cancelled = new CancellationTokenSource();
            await cancelled.CancelAsync();
            var cancelledWait = request.WaitAsync(cancelled.Token);
            var afterCancelled = request.ReferenceCount;

            using var live = new CancellationTokenSource();
            var liveWait = request.WaitAsync(live.Token);
            _ = request.TrySetResult(response);
            await live.CancelAsync();

            using (Assert.Multiple())
            {
                await Assert.That(afterUncancellable).IsEqualTo(start);
                await Assert.That(afterCancelled).IsEqualTo(start - 1);
                await Assert.That(request.ReferenceCount).IsEqualTo(start - 1);
                await Assert.That(await CaptureAsync(cancelledWait)).IsAssignableTo<OperationCanceledException>();
            }

            using var uncancellableResponse = await uncancellable;
            await Assert.That(await CaptureAsync(liveWait)).IsNull();
        })).ThrowsNothing();

    /// <summary>Verifies that every caller gets its own copy of the response with the same status, headers and body, and that the body is read from the source once.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task CallersShouldGetIndependentFaithfulCopiesOfTheResponseAsync() =>
        await Assert.That(static () => Gen.Select(
            Gen.Int[MinStatusCode, MaxStatusCode],
            OptionalText(),
            AnyVersion,
            AnyHeaders,
            Gen.Byte.Array[0, MaxBodyBytes],
            Gen.Int[1, MaxCallers],
            static (status, reason, version, headers, body, callers) => new CloneCase(status, reason, version, headers, body, callers)).SampleAsync(static async scenario =>
        {
            using var content = new CountingContent(scenario.Body);
            using var originalRequest = new HttpRequestMessage(HttpMethod.Get, "https://lol/clone");
            using var source = new HttpResponseMessage((HttpStatusCode)scenario.Status)
            {
                Content = content,
                Version = scenario.Version,
                ReasonPhrase = scenario.Reason,
                RequestMessage = originalRequest,
            };
            foreach (var (name, value) in scenario.Headers)
            {
                _ = source.Headers.TryAddWithoutValidation(name, value);
                _ = content.Headers.TryAddWithoutValidation(ContentLanguageHeader, value);
            }

            using var inflight = new InflightRequest(static () => { });
            var callers = Enumerable.Range(0, scenario.Callers).Select(_ => inflight.WaitAsync(CancellationToken.None)).ToList();
            _ = inflight.TrySetResult(source);
            var clones = await Task.WhenAll(callers);

            await AssertCopiesAsync(scenario, source, content, clones);

            foreach (var clone in clones)
            {
                clone.Dispose();
            }
        })).ThrowsNothing();

    /// <summary>Generates an optional reason phrase.</summary>
    /// <returns>A generator that yields <see langword="null"/> or a phrase.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Gen<string?> OptionalText() => Gen.Select(Gen.Bool, Text, static (isPresent, value) => isPresent ? value : null);

    /// <summary>Completes a request in the given way.</summary>
    /// <param name="request">The request to complete.</param>
    /// <param name="completion">How to complete it.</param>
    /// <param name="sources">The list that receives any response that was created.</param>
    /// <returns><see langword="true"/> when this call completed the request.</returns>
    private static bool Complete(InflightRequest request, Completion completion, List<HttpResponseMessage> sources)
    {
        if (completion == Completion.Exception)
        {
            return request.TrySetException(new InvalidOperationException("failed"));
        }

        if (completion == Completion.Cancelled)
        {
            return request.TrySetCanceled(CancellationToken.None);
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK);
        lock (sources)
        {
            sources.Add(response);
        }

        return request.TrySetResult(response);
    }

    /// <summary>Waits for a task and reports how it ended.</summary>
    /// <param name="task">The task to observe.</param>
    /// <param name="responses">The list that receives a response when the task produced one.</param>
    /// <returns>The outcome of the task.</returns>
    private static async Task<Completion> ObserveAsync(Task<HttpResponseMessage> task, List<HttpResponseMessage> responses)
    {
        try
        {
            responses.Add(await task);
            return Completion.Response;
        }
        catch (OperationCanceledException)
        {
            return Completion.Cancelled;
        }
        catch (InvalidOperationException)
        {
            return Completion.Exception;
        }
    }

    /// <summary>Waits for a task that is expected to fail and returns the failure.</summary>
    /// <param name="task">The task to wait for.</param>
    /// <returns>The exception, or <see langword="null"/> when the task succeeded.</returns>
    private static async Task<Exception?> CaptureAsync(Task<HttpResponseMessage> task)
    {
        try
        {
            (await task).Dispose();
            return null;
        }
        catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
        {
            return exception;
        }
    }

    /// <summary>Disposes every response in a list.</summary>
    /// <param name="responses">The responses.</param>
    private static void DisposeAll(List<HttpResponseMessage> responses)
    {
        foreach (var response in responses)
        {
            response.Dispose();
        }
    }

    /// <summary>Flattens headers into sorted name and value lines without the computed body length.</summary>
    /// <param name="headers">The headers.</param>
    /// <returns>The lines joined with a line feed.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string Flatten(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers) =>
        string.Join('\n', headers
            .Where(static header => !string.Equals(header.Key, ContentLengthHeader, StringComparison.OrdinalIgnoreCase))
            .SelectMany(static header => header.Value.Select(value => $"{header.Key}:{value}"))
            .Order(StringComparer.Ordinal));

    /// <summary>Checks every copy against the source response and shows that disposing one copy leaves the others readable.</summary>
    /// <param name="scenario">The generated case.</param>
    /// <param name="source">The shared response.</param>
    /// <param name="content">The source content.</param>
    /// <param name="clones">The copies handed to the callers.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous check.</returns>
    private static async Task AssertCopiesAsync(CloneCase scenario, HttpResponseMessage source, CountingContent content, HttpResponseMessage[] clones)
    {
        var distinct = clones.Distinct().Count();
        await Assert.That(distinct).IsEqualTo(clones.Length);
        await Assert.That(clones.Contains(source)).IsFalse();
        await Assert.That(content.ReadCount).IsEqualTo(1);

        var expectedHeaders = Flatten(source.Headers);
        var expectedContentHeaders = Flatten(source.Content.Headers);
        foreach (var clone in clones)
        {
            var bytes = await clone.Content.ReadAsByteArrayAsync();

            using (Assert.Multiple())
            {
                await Assert.That(clone.StatusCode).IsEqualTo(source.StatusCode);
                await Assert.That(clone.ReasonPhrase).IsEqualTo(source.ReasonPhrase);
                await Assert.That(clone.Version).IsEqualTo(source.Version);
                await Assert.That(clone.RequestMessage).IsSameReferenceAs(source.RequestMessage);
                await Assert.That(Flatten(clone.Headers)).IsEqualTo(expectedHeaders);
                await Assert.That(Flatten(clone.Content.Headers)).IsEqualTo(expectedContentHeaders);
                await Assert.That(clone.Content.Headers.ContentLength).IsEqualTo(scenario.Body.Length);
                await Assert.That(scenario.Body.AsSpan().SequenceEqual(bytes)).IsTrue();
            }
        }

        clones[0].Dispose();
        foreach (var clone in clones.Skip(1))
        {
            await Assert.That((await clone.Content.ReadAsByteArrayAsync()).Length).IsEqualTo(scenario.Body.Length);
        }
    }

    /// <summary>A response body that counts how many times it is read from the source.</summary>
    /// <param name="body">The bytes the content serves.</param>
    private sealed class CountingContent(byte[] body) : HttpContent
    {
        /// <summary>The number of times the content was written to a stream.</summary>
        private int _readCount;

        /// <summary>Gets the number of times the content was written to a stream.</summary>
        public int ReadCount => Volatile.Read(ref _readCount);

        /// <inheritdoc />
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        /// <inheritdoc />
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            _ = Interlocked.Increment(ref _readCount);
            await stream.WriteAsync(body, cancellationToken);
        }

        /// <inheritdoc />
        protected override bool TryComputeLength(out long length)
        {
            length = body.Length;
            return true;
        }
    }

    /// <summary>Drives an <see cref="InflightRequest"/> and a simple model of it side by side.</summary>
    private sealed class InflightHarness : IDisposable
    {
        /// <summary>The waiters started so far.</summary>
        private readonly List<PendingWait> _waits = [];

        /// <summary>The cancellation sources that were created.</summary>
        private readonly List<CancellationTokenSource> _sources = [];

        /// <summary>The responses that were created.</summary>
        private readonly List<HttpResponseMessage> _responses = [];

        /// <summary>The number of times the request reported that every caller cancelled.</summary>
        private int _cancelCalls;

        /// <summary>Whether the model has already reported full cancellation.</summary>
        private bool _fullyCancelled;

        /// <summary>How the request was completed, once it is.</summary>
        private Completion? _completion;

        /// <summary>Initializes a new instance of the <see cref="InflightHarness"/> class.</summary>
        public InflightHarness() => Request = new(() => _ = Interlocked.Increment(ref _cancelCalls));

        /// <summary>Gets the request under test.</summary>
        public InflightRequest Request { get; }

        /// <summary>Gets the reference count the model expects.</summary>
        public int ExpectedReferences { get; private set; } = 1;

        /// <summary>Gets the number of full cancellations the model expects.</summary>
        public int ExpectedCancelCalls { get; private set; }

        /// <summary>Gets the number of full cancellations that were reported.</summary>
        public int CancelCalls => Volatile.Read(ref _cancelCalls);

        /// <inheritdoc />
        public void Dispose()
        {
            Request.Dispose();
            foreach (var source in _sources)
            {
                source.Dispose();
            }

            DisposeAll(_responses);
        }

        /// <summary>Applies one operation to the request and to the model.</summary>
        /// <param name="operation">The operation.</param>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        public async Task ApplyAsync(InflightOperation operation)
        {
            switch (operation)
            {
                case InflightOperation.AddReference:
                {
                    Request.AddRef();
                    ExpectedReferences++;
                    break;
                }

                case InflightOperation.Cancel:
                {
                    Request.Cancel();
                    ModelCancel();
                    break;
                }

                case InflightOperation.WaitUncancellable:
                {
                    _waits.Add(new(Request.WaitAsync(CancellationToken.None), _completion));
                    break;
                }

                case InflightOperation.WaitCancelledToken:
                {
                    await WaitWithCancelledTokenAsync(cancelFirst: true);
                    break;
                }

                case InflightOperation.WaitThenCancel:
                {
                    await WaitWithCancelledTokenAsync(cancelFirst: false);
                    break;
                }

                case InflightOperation.WaitKeepToken:
                {
                    var keep = new CancellationTokenSource();
                    _sources.Add(keep);
                    _waits.Add(new(Request.WaitAsync(keep.Token), _completion));
                    break;
                }

                default:
                {
                    Complete(operation);
                    break;
                }
            }
        }

        /// <summary>Completes the request if needed and checks every waiter outcome.</summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous check.</returns>
        public async Task FinishAndVerifyAsync()
        {
            if (_completion is null)
            {
                Complete(InflightOperation.CompleteWithResult);
            }

            var completion = _completion!.Value;
            var observed = new List<HttpResponseMessage>();
            foreach (var wait in _waits)
            {
                await Assert.That(await ObserveAsync(wait.Task, observed)).IsEqualTo(wait.Fixed ?? completion);
            }

            DisposeAll(observed);
        }

        /// <summary>Starts a wait with a cancelled token and records what the model expects.</summary>
        /// <param name="cancelFirst">Whether the token is cancelled before the wait starts.</param>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        private async Task WaitWithCancelledTokenAsync(bool cancelFirst)
        {
            var source = new CancellationTokenSource();
            _sources.Add(source);
            if (cancelFirst)
            {
                await source.CancelAsync();
            }

            var task = Request.WaitAsync(source.Token);
            if (!cancelFirst)
            {
                await source.CancelAsync();
            }

            if (_completion is { } known)
            {
                _waits.Add(new(task, known));
                return;
            }

            ModelCancel();
            _waits.Add(new(task, Completion.Cancelled));
        }

        /// <summary>Completes the request and checks that only the first completion wins.</summary>
        /// <param name="operation">The completion operation.</param>
        /// <exception cref="InvalidOperationException">A completion won when the request was already completed, or lost when it was not.</exception>
        private void Complete(InflightOperation operation)
        {
            var completion = operation switch
            {
                InflightOperation.CompleteWithResult => Completion.Response,
                InflightOperation.CompleteWithException => Completion.Exception,
                _ => Completion.Cancelled,
            };

            var won = InflightRequestTests.Complete(Request, completion, _responses);
            if (won != (_completion is null))
            {
                throw new InvalidOperationException("Only the first completion may win.");
            }

            _completion ??= completion;
        }

        /// <summary>Applies one caller cancellation to the model.</summary>
        private void ModelCancel()
        {
            if (_completion is not null)
            {
                return;
            }

            ExpectedReferences--;
            if (ExpectedReferences < 0)
            {
                ExpectedReferences = 0;
                return;
            }

            if (ExpectedReferences != 0 || _fullyCancelled)
            {
                return;
            }

            _fullyCancelled = true;
            ExpectedCancelCalls++;
        }
    }

    /// <summary>A generated response and the number of callers that share it.</summary>
    /// <param name="Status">The status code.</param>
    /// <param name="Reason">The reason phrase, if any.</param>
    /// <param name="Version">The HTTP version.</param>
    /// <param name="Headers">The extra headers.</param>
    /// <param name="Body">The body bytes.</param>
    /// <param name="Callers">The number of callers.</param>
    private sealed record CloneCase(int Status, string? Reason, Version Version, (string Name, string Value)[] Headers, byte[] Body, int Callers);

    /// <summary>One expected waiter result that may depend on how the request later completes.</summary>
    /// <param name="Task">The waiter task.</param>
    /// <param name="Fixed">The outcome that is already known, or <see langword="null"/> when it follows the completion.</param>
    private sealed record PendingWait(Task<HttpResponseMessage> Task, Completion? Fixed);
}
