// Copyright (c) 2016-2026 ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests.Http;
#else
namespace Fusillade.Tests.Http;
#endif

/// <summary>Checks that responses without a usable content length leave the byte budget alone.</summary>
public class RateLimitedByteBudgetTests
{
    /// <summary>The request address used by every test.</summary>
    private const string TestUrl = "https://lol/budget";

    /// <summary>The byte budget given to the handler.</summary>
    private const long Budget = 10;

    /// <summary>Verifies that a response with no content is returned unchanged under a byte budget.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ResponseWithoutContentShouldPassThroughAsync()
    {
        var inner = new TestHttpMessageHandler(static _ => Signal.Emit(new HttpResponseMessage(HttpStatusCode.NoContent)));

        var status = await SendAsync(inner);

        await Assert.That(status).IsEqualTo(HttpStatusCode.NoContent);
    }

    /// <summary>Verifies that a response whose content length is unknown is returned under a byte budget.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ResponseWithUnknownContentLengthShouldPassThroughAsync()
    {
        var inner = new TestHttpMessageHandler(static _ =>
            Signal.Emit(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new UnknownLengthStream()) }));

        var status = await SendAsync(inner);

        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
    }

    /// <summary>Verifies that a response with a known content length is returned under a byte budget.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ResponseWithKnownContentLengthShouldPassThroughAsync()
    {
        var inner = new TestHttpMessageHandler(static _ =>
            Signal.Emit(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("foo", Encoding.UTF8) }));

        var status = await SendAsync(inner);

        await Assert.That(status).IsEqualTo(HttpStatusCode.OK);
    }

    /// <summary>Sends one request through a handler that has a byte budget.</summary>
    /// <param name="inner">The inner handler that produces the response.</param>
    /// <returns>The status code of the response.</returns>
    private static async Task<HttpStatusCode> SendAsync(HttpMessageHandler inner)
    {
        using var queue = new OperationQueue();
        using var handler = new RateLimitedHttpMessageHandler(inner, Priority.UserInitiated, maxBytesToRead: Budget, operationQueue: queue);
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(TestUrl));
        using var response = await invoker.SendAsync(request, CancellationToken.None);
        return response.StatusCode;
    }

    /// <summary>A stream that cannot report its length, so the content length header stays unset.</summary>
    private sealed class UnknownLengthStream : Stream
    {
        /// <inheritdoc />
        public override bool CanRead => true;

        /// <inheritdoc />
        public override bool CanSeek => false;

        /// <inheritdoc />
        public override bool CanWrite => false;

        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();

        /// <inheritdoc />
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <inheritdoc />
        public override void Flush()
        {
        }

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count) => 0;

        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
