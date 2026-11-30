// Copyright (c) 2016-2026 ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

#if REACTIVE_SHIM
namespace Fusillade.Reactive;
#else
namespace Fusillade;
#endif

/// <summary>
/// Limiting HTTP schedulers only allow a certain number of bytes to be
/// read before cancelling all future requests. This is designed for
/// reading data that may or may not be used by the user later, in order
/// to improve response times should the user later request the data.
/// </summary>
public abstract class LimitingHttpMessageHandler : DelegatingHandler
{
    /// <summary>Initializes a new instance of the <see cref="LimitingHttpMessageHandler"/> class.</summary>
    /// <param name="innerHandler">A inner handler we will call to get the data.</param>
    protected LimitingHttpMessageHandler(HttpMessageHandler? innerHandler)
        : base(innerHandler ?? new HttpClientHandler())
    {
    }

    /// <summary>Initializes a new instance of the <see cref="LimitingHttpMessageHandler"/> class.</summary>
    protected LimitingHttpMessageHandler()
    {
    }

    /// <summary>
    /// Resets the total limit of bytes to read, clearing any previously set
    /// limit. This is usually called when the app resumes from suspend, to
    /// indicate that we should fetch another set of data.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResetLimit() => ResetLimit(null);

    /// <summary>
    /// Resets the total limit of bytes to read. This is usually called
    /// when the app resumes from suspend, to indicate that we should
    /// fetch another set of data.
    /// </summary>
    /// <param name="maxBytesToRead">The maximum number of bytes to read.</param>
    public abstract void ResetLimit(long? maxBytesToRead);
}
