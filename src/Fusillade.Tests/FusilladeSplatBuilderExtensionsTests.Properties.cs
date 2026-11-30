// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using CsCheck;
using Splat;
using Splat.Builder;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests;
#else
namespace Fusillade.Tests;
#endif

/// <summary>Checks which Splat services the builder makes available through NetCache.</summary>
public partial class FusilladeSplatBuilderExtensionsTests
{
    /// <summary>Checks that a builder's registered services take precedence over process defaults.</summary>
    /// <returns>A task that completes when every sampled registration set resolves correctly.</returns>
    [Test]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Task CreateFusilladeNetCacheResolvesBuilderRegistrationsAsync() =>
        Gen.Bool.Array[5].SampleAsync(VerifyBuilderRegistrationsAsync, iter: 64, threads: 1);

    /// <summary>Compares the chosen builder registrations and fallback values with the public getters.</summary>
    /// <param name="registered">Which of the five named services to register.</param>
    /// <returns>A task that completes when all getters match.</returns>
    private static async Task VerifyBuilderRegistrationsAsync(bool[] registered)
    {
        using var builderResolver = new ModernDependencyResolver();
        using var fallbackResolver = new ModernDependencyResolver();
        using var speculative = new RateLimitedHttpMessageHandler(new HttpClientHandler(), Priority.Speculative);
        using var userInitiated = new HttpClientHandler();
        using var background = new HttpClientHandler();
        using var offline = new HttpClientHandler();
        using var operationQueue = new OperationQueue();
        var app = new AppBuilder(builderResolver, builderResolver).Build();

        (LimitingHttpMessageHandler Speculative, HttpMessageHandler UserInitiated, HttpMessageHandler Background, HttpMessageHandler Offline, OperationQueue Queue) actual;
        (LimitingHttpMessageHandler Speculative, HttpMessageHandler UserInitiated, HttpMessageHandler Background, HttpMessageHandler Offline, OperationQueue Queue) expected;
        IAppInstance returned;
        using (var scope = new NetCacheTestScope())
        {
            NetCache.CreateDefaultInstances(fallbackResolver);
            expected = (
                RegisterOrUseDefault(app.CurrentMutable, registered[0], nameof(NetCache.Speculative), speculative, NetCache.Speculative),
                RegisterOrUseDefault(app.CurrentMutable, registered[1], nameof(NetCache.UserInitiated), userInitiated, NetCache.UserInitiated),
                RegisterOrUseDefault(app.CurrentMutable, registered[2], nameof(NetCache.Background), background, NetCache.Background),
                RegisterOrUseDefault(app.CurrentMutable, registered[3], nameof(NetCache.Offline), offline, NetCache.Offline),
                RegisterOrUseDefault(app.CurrentMutable, registered[4], nameof(NetCache.OperationQueue), operationQueue, NetCache.OperationQueue));

            returned = app.CreateFusilladeNetCache();
            actual = (NetCache.Speculative, NetCache.UserInitiated, NetCache.Background, NetCache.Offline, NetCache.OperationQueue);
        }

        await Assert.That(returned).IsSameReferenceAs(app);
        await Assert.That(actual.Speculative).IsSameReferenceAs(expected.Speculative);
        await Assert.That(actual.UserInitiated).IsSameReferenceAs(expected.UserInitiated);
        await Assert.That(actual.Background).IsSameReferenceAs(expected.Background);
        await Assert.That(actual.Offline).IsSameReferenceAs(expected.Offline);
        await Assert.That(actual.Queue).IsSameReferenceAs(expected.Queue);
    }

    /// <summary>Registers a generated service or keeps the process default in the model.</summary>
    /// <typeparam name="T">The type registered in the resolver.</typeparam>
    /// <param name="resolver">The builder's resolver.</param>
    /// <param name="register">Whether to register the service in this sample.</param>
    /// <param name="contract">The service's NetCache contract.</param>
    /// <param name="service">The sample service.</param>
    /// <param name="fallback">The process default.</param>
    /// <returns>The expected service from NetCache.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T RegisterOrUseDefault<T>(IMutableDependencyResolver resolver, bool register, string contract, T service, T fallback)
        where T : class
    {
        if (!register)
        {
            return fallback;
        }

        resolver.RegisterConstant(service, contract);
        return service;
    }
}
