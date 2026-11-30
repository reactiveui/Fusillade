// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using CsCheck;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests;
#else
namespace Fusillade.Tests;
#endif

/// <summary>Property tests for <see cref="RequestKeyHash"/>.</summary>
public class RequestKeyHashTests
{
    /// <summary>The number of hex characters in a SHA-256 hash.</summary>
    private const int HashHexLength = 64;

    /// <summary>Verifies that the hash equals a lowercase hex SHA-256 of the little-endian UTF-16 bytes.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ToLowerHexShouldMatchSha256OfUtf16LittleEndianAsync() =>
        await Assert.That(static () => Gen.Char['\0', '\uD7FF'].Array[0, 16].SampleAsync(static async characters =>
        {
            var text = new string(characters);
            var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.Unicode.GetBytes(text)));

            await Assert.That(RequestKeyHash.ToLowerHex(text)).IsEqualTo(expected);
        })).ThrowsNothing();

    /// <summary>Verifies that the hash is always 64 lowercase hex characters.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ToLowerHexShouldAlwaysBeSixtyFourLowercaseHexCharactersAsync() =>
        await Assert.That(static () => Gen.String.SampleAsync(static async text =>
        {
            var hash = RequestKeyHash.ToLowerHex(text);

            using (Assert.Multiple())
            {
                await Assert.That(hash.Length).IsEqualTo(HashHexLength);
                await Assert.That(IsLowerHex(hash)).IsTrue();
            }
        })).ThrowsNothing();

    /// <summary>Verifies that the same text always gives the same hash and different text gives a different hash.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task ToLowerHexShouldBeDeterministicAndSeparateDifferentTextAsync() =>
        await Assert.That(static () => Gen.Select(Gen.String.AlphaNumeric, Gen.String.AlphaNumeric).SampleAsync(static async (first, second) =>
        {
            using (Assert.Multiple())
            {
                await Assert.That(RequestKeyHash.ToLowerHex(first)).IsEqualTo(RequestKeyHash.ToLowerHex(first));
                await Assert.That(RequestKeyHash.ToLowerHex(first) == RequestKeyHash.ToLowerHex(second)).IsEqualTo(first == second);
            }
        })).ThrowsNothing();

    /// <summary>Checks that every character is a lowercase hex digit.</summary>
    /// <param name="value">The text to check.</param>
    /// <returns><see langword="true"/> when every character is 0-9 or a-f.</returns>
    private static bool IsLowerHex(string value)
    {
        foreach (var character in value)
        {
            if (character is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }
}
