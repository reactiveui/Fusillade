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

/// <summary>Property tests for <see cref="ConcatenateMixins"/>.</summary>
public class ConcatenateMixinsTests
{
    /// <summary>The default separator used by <c>ConcatenateAll</c>.</summary>
    private const char DefaultSeparator = '|';

    /// <summary>Verifies that every projected value is followed by the separator, in order.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ConcatenateAllShouldAppendSeparatorAfterEveryValueAsync() =>
        await Assert.That(static () => Gen.Select(Gen.String.Array[0, 8], Gen.Char).SampleAsync(static async (values, separator) =>
        {
            var expected = new StringBuilder();
            foreach (var value in values)
            {
                _ = expected.Append(value).Append(separator);
            }

            await Assert.That(values.ConcatenateAll(static x => x, separator)).IsEqualTo(expected.ToString());
        })).ThrowsNothing();

    /// <summary>Verifies that the default separator is a pipe and that an empty sequence gives an empty string.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ConcatenateAllShouldUsePipeSeparatorByDefaultAsync() =>
        await Assert.That(static () => Gen.Int[0, 50].Array[0, 8].SampleAsync(static async numbers =>
        {
            var expected = new StringBuilder();
            foreach (var number in numbers)
            {
                _ = expected.Append(number.ToString(CultureInfo.InvariantCulture)).Append(DefaultSeparator);
            }

            using (Assert.Multiple())
            {
                await Assert.That(numbers.ConcatenateAll(static x => x.ToString(CultureInfo.InvariantCulture))).IsEqualTo(expected.ToString());
                await Assert.That(Array.Empty<int>().ConcatenateAll(static x => x.ToString(CultureInfo.InvariantCulture))).IsEmpty();
            }
        })).ThrowsNothing();
}
