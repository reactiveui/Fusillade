// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using Splat;
using Splat.Builder;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests;
#else
namespace Fusillade.Tests;
#endif

/// <summary>Checks Fusillade's Splat builder integration.</summary>
[NotInParallel]
public partial class FusilladeSplatBuilderExtensionsTests
{
    /// <summary>Verifies that CreateFusilladeNetCache wires NetCache to the builder's resolver.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task CreateFusilladeNetCacheShouldUseBuilderResolverAsync()
    {
        using var scope = new NetCacheTestScope();
        using var resolver = new ModernDependencyResolver();
        var app = new AppBuilder(resolver, resolver).Build();

        var result = app.CreateFusilladeNetCache();

        await Assert.That(ReferenceEquals(result, app)).IsTrue();
        await Assert.That(NetCache.CurrentState).IsSameReferenceAs(resolver);
    }

    /// <summary>Verifies that the builder extension rejects a null builder.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task CreateFusilladeNetCacheShouldRejectNullBuilderAsync() =>
        await Assert.ThrowsAsync<ArgumentNullException>(static () =>
        {
            _ = ((IAppInstance)null!).CreateFusilladeNetCache();
            return Task.CompletedTask;
        });
}
