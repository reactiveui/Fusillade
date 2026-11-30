// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using CsCheck;
using Splat;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests;
#else
namespace Fusillade.Tests;
#endif

/// <summary>Checks the precedence and isolation of NetCache settings.</summary>
public partial class NetCacheTests
{
    /// <summary>Generates writes, resolver changes and reads for a NetCache setting.</summary>
    private static readonly Gen<(CacheOperation Operation, bool UseSecondValue)[]> CacheOperations =
        Gen.Select(Gen.Enum<CacheOperation>(), Gen.Bool).Array[1, 24];

    /// <summary>Changes one source of a NetCache setting or reads the result.</summary>
    private enum CacheOperation
    {
        /// <summary>Read the resolved value.</summary>
        Read = 0,

        /// <summary>Write the process default.</summary>
        SetProcess = 1,

        /// <summary>Write the current thread's override.</summary>
        SetThread = 2,

        /// <summary>Register a value under the property's contract.</summary>
        Register = 3,

        /// <summary>Remove the registration under the property's contract.</summary>
        Unregister = 4,

        /// <summary>Try to clear the process default.</summary>
        ClearProcess = 5,

        /// <summary>Try to clear the current thread's override.</summary>
        ClearThread = 6,
    }

    /// <summary>Checks every setting against a model and reads it again on a fresh thread.</summary>
    /// <param name="property">The NetCache setting to exercise.</param>
    /// <param name="cancellationToken">The test cancellation token.</param>
    /// <returns>A task that completes when the sampled sequences match the model.</returns>
    [Test]
    [Arguments(nameof(NetCache.Speculative))]
    [Arguments(nameof(NetCache.UserInitiated))]
    [Arguments(nameof(NetCache.Background))]
    [Arguments(nameof(NetCache.Offline))]
    [Arguments(nameof(NetCache.OperationQueue))]
    [Arguments(nameof(NetCache.RequestCache))]
    public Task ResolutionAndIsolationMatchModelAsync(string property, CancellationToken cancellationToken) => property switch
    {
        nameof(NetCache.Speculative) => SampleResolutionAsync(
            property,
            static () => new TestLimitingHttpMessageHandler(null),
            static () => NetCache.Speculative,
            static value => NetCache.Speculative = value,
            cancellationToken),
        nameof(NetCache.UserInitiated) => SampleResolutionAsync(
            property,
            static () => new HttpClientHandler(),
            static () => NetCache.UserInitiated,
            static value => NetCache.UserInitiated = value,
            cancellationToken),
        nameof(NetCache.Background) => SampleResolutionAsync(
            property,
            static () => new HttpClientHandler(),
            static () => NetCache.Background,
            static value => NetCache.Background = value,
            cancellationToken),
        nameof(NetCache.Offline) => SampleResolutionAsync(
            property,
            static () => new HttpClientHandler(),
            static () => NetCache.Offline,
            static value => NetCache.Offline = value,
            cancellationToken),
        nameof(NetCache.OperationQueue) => SampleResolutionAsync(
            property,
            static () => new OperationQueue(),
            static () => NetCache.OperationQueue,
            static value => NetCache.OperationQueue = value,
            cancellationToken),
        _ => SampleResolutionAsync(
            property,
            static () => new RecordingRequestCache(),
            static () => NetCache.RequestCache,
            static value => NetCache.RequestCache = value,
            cancellationToken),
    };

    /// <summary>Samples writes to one setting and checks which values cross a thread boundary.</summary>
    /// <typeparam name="T">The setting's service type.</typeparam>
    /// <param name="property">The setting's name and resolver contract.</param>
    /// <param name="create">Creates a distinct service for each sample value.</param>
    /// <param name="read">Reads the setting through its public getter.</param>
    /// <param name="write">Writes the setting through its public setter.</param>
    /// <param name="cancellationToken">The test cancellation token.</param>
    /// <returns>A task that completes when the sampled sequences pass.</returns>
    private static async Task SampleResolutionAsync<T>(string property, Func<T> create, Func<T?> read, Action<T> write, CancellationToken cancellationToken)
        where T : class
    {
        var first = create();
        using var firstLifetime = first as IDisposable;
        var second = create();
        using var secondLifetime = second as IDisposable;
        var contract = property == nameof(NetCache.RequestCache) ? null : property;

        async Task VerifyAsync((CacheOperation Operation, bool UseSecondValue)[] operations)
        {
            using var resolver = new ModernDependencyResolver();
            using var scope = new NetCacheTestScope(false, isolateThreadOverrides: false);
            NetCache.CreateDefaultInstances(resolver);

            // Exercise both null guards, seed an empty request cache and finish with different values on the two threads.
            (CacheOperation Operation, bool UseSecondValue)[] replaySteps =
            [
                (CacheOperation.ClearProcess, false),
                (CacheOperation.Register, false),
                (CacheOperation.SetThread, false),
                (CacheOperation.SetThread, true),
                (CacheOperation.ClearThread, false),
                .. operations,
                (CacheOperation.Unregister, false),
                (CacheOperation.SetProcess, false),
                (CacheOperation.SetThread, true),
            ];

            // Long-running tasks give both reads a fresh thread. No thread-static state crosses an await.
            var local = await Task.Factory.StartNew(
                static state =>
                {
                    var (sampleResolver, sampleContract, sampleRead, sampleWrite, firstValue, secondValue, steps) =
                        ((ModernDependencyResolver, string?, Func<T?>, Action<T>, T, T, (CacheOperation, bool)[]))state!;
                    return ReplayCacheOperations(sampleResolver, sampleContract, sampleRead, sampleWrite, firstValue, secondValue, steps);
                },
                (resolver, contract, read, write, first, second, replaySteps),
                cancellationToken,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
            var other = await Task.Factory.StartNew(read, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            await Assert.That(ReferenceEquals(local, second)).IsTrue();
            await Assert.That(ReferenceEquals(other, first)).IsTrue();
        }

        await CacheOperations.SampleAsync(VerifyAsync, iter: 40, threads: 1);
    }

    /// <summary>Checks each step on the writer thread and finishes with distinct process and thread values.</summary>
    /// <typeparam name="T">The setting's service type.</typeparam>
    /// <param name="resolver">The resolver used by NetCache for the sample.</param>
    /// <param name="contract">The resolver contract, or null for RequestCache.</param>
    /// <param name="read">Reads the public setting.</param>
    /// <param name="write">Writes the public setting.</param>
    /// <param name="first">The first sample value.</param>
    /// <param name="second">The second sample value.</param>
    /// <param name="operations">The operations to replay.</param>
    /// <returns>The final value read by the writer.</returns>
    /// <exception cref="InvalidOperationException">A getter disagrees with the model.</exception>
    private static T? ReplayCacheOperations<T>(
        ModernDependencyResolver resolver,
        string? contract,
        Func<T?> read,
        Action<T> write,
        T first,
        T second,
        (CacheOperation Operation, bool UseSecondValue)[] operations)
        where T : class
    {
        var isRequestCache = contract is null;
        (T? Process, T? Local) model = (read(), null);
        T? registered = null;

        foreach (var (operation, useSecondValue) in operations)
        {
            var value = useSecondValue ? second : first;
            switch (operation)
            {
                case CacheOperation.Register:
                    {
                        resolver.UnregisterAll<T>(contract);
                        resolver.RegisterConstant(value, contract);
                        registered = value;
                        break;
                    }

                case CacheOperation.Unregister:
                    {
                        resolver.UnregisterAll<T>(contract);
                        registered = null;
                        break;
                    }

                case CacheOperation.SetProcess or CacheOperation.SetThread or CacheOperation.ClearProcess or CacheOperation.ClearThread:
                    {
                        model = ApplyCacheWrite(operation, value, write, model, isRequestCache);
                        break;
                    }

                default:
                    break;
            }

            var expected = model.Local ?? (isRequestCache ? model.Process : registered ?? model.Process);
            if (!ReferenceEquals(read(), expected))
            {
                throw new InvalidOperationException($"The getter resolved the wrong service after {operation}.");
            }
        }

        return read();
    }

    /// <summary>Writes through the public setter and computes the corresponding model state.</summary>
    /// <typeparam name="T">The setting's service type.</typeparam>
    /// <param name="operation">Which location to write or clear.</param>
    /// <param name="value">The sample value for a non-null write.</param>
    /// <param name="write">Writes the public setting.</param>
    /// <param name="model">The process value and thread override before the write.</param>
    /// <param name="isRequestCache">Whether the property accepts null and seeds the process value.</param>
    /// <returns>The expected process value and thread override after the write.</returns>
    /// <exception cref="InvalidOperationException">A non-nullable setter accepts null.</exception>
    private static (T? Process, T? Local) ApplyCacheWrite<T>(CacheOperation operation, T value, Action<T> write, (T? Process, T? Local) model, bool isRequestCache)
        where T : class
    {
        var unitTestMode = operation is CacheOperation.SetThread or CacheOperation.ClearThread;
        var next = operation is CacheOperation.ClearThread or CacheOperation.ClearProcess ? null : value;
        ModeDetector.OverrideModeDetector(new CountingModeDetector(unitTestMode));
        try
        {
            write(next!);
        }
        catch (ArgumentNullException) when (next is null && !isRequestCache)
        {
            return model;
        }

        if (next is null && !isRequestCache)
        {
            throw new InvalidOperationException($"A non-nullable setter accepted {operation}.");
        }

        return unitTestMode ? (isRequestCache ? model.Process ?? next : model.Process, next) : (next, model.Local);
    }
}
