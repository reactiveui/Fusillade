// Copyright (c) ReactiveUI and Contributors. All rights reserved.
// ReactiveUI and Contributors licenses this file to you under the MIT license.
// See the LICENSE file in the project root for full license information.

using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using CsCheck;

#if REACTIVE_SHIM
namespace Fusillade.Reactive.Tests.Http;
#else
namespace Fusillade.Tests.Http;
#endif

/// <summary>Property tests for <see cref="RateLimitedHttpMessageHandler.UniqueKeyForRequest(HttpRequestMessage)"/> with hostile and rich input.</summary>
public partial class RateLimitedHttpMessageHandlerTests
{
    /// <summary>The characters that are legal in an HTTP token, including the pipe that the key encoder also uses as a separator.</summary>
    private const string TokenCharacters = "!#$%&'*+-.^_`|~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>The largest time zone offset, in minutes, that a generated date can carry.</summary>
    private const int MaxOffsetMinutes = 14 * 60;

    /// <summary>The number of distinct keys expected from the selector header test.</summary>
    private const int SelectorKeyCount = 5;

    /// <summary>The largest range start and length used by the selector header test.</summary>
    private const int MaxRangeBytes = 1000;

    /// <summary>The largest number of whole seconds a date is moved by.</summary>
    private const int MaxShiftSeconds = 100_000;

    /// <summary>The address used by the referrer tests.</summary>
    private const string ReferrerUrl = "https://lol/referrer";

    /// <summary>The address used by the representation selector tests.</summary>
    private const string SelectorsUrl = "https://lol/selectors";

    /// <summary>The address used by the collision tests.</summary>
    private const string CollideUrl = "https://lol/collide";

    /// <summary>The address used by the header order and encoding tests.</summary>
    private const string EncodingUrl = "https://lol/encoding";

    /// <summary>The address used by the method tests.</summary>
    private const string MethodUrl = "https://lol/method";

    /// <summary>The name of the Referer header, which is spelled differently from the property that exposes it.</summary>
    private const string RefererHeaderName = "Referer";

    /// <summary>The name of the Accept-Language header.</summary>
    private const string LanguageHeaderName = "Accept-Language";

    /// <summary>The name of the Cookie header.</summary>
    private const string CookieHeaderName = "Cookie";

    /// <summary>The pieces that are joined into hostile request addresses.</summary>
    private static readonly string[] UriPieces =
    [
        "http://", "https://", "user:pass@", "[::1]", "[2001:db8::1]", "example.com", "EXAMPLE.com",
        "bücher.example", ":8080", ":80", "/a", "/", "%2F", "%2f", "%41", "%zz", "%C3%A9", "é",
        "?q=1", "?", "&x=%20", "#frag", "#", "/..", "/./", " ",
    ];

    /// <summary>The header values, some of them valid and some of them malformed, that hostile requests add without validation.</summary>
    private static readonly string[] HostileValues =
    [
        string.Empty, " ", "x", "/x", "|", "a|b", "\"", "*", "W/\"x\"", "\"a|b\"", "text/html;charset=\"x\"",
        "text/html;q=0.5;charset=utf-8", "gzip;q=0.1, br, *", "Mozilla/5.0 (X11; Linux) Gecko", "(comment)",
        "Bearer", "Bearer abc", "Basic", "http://a/b", "bytes=0-5", "Wed, 01 Jan 2020 00:00:00 GMT",
        "é", "%zz", "a\nb", "\0",
    ];

    /// <summary>The names of the headers that feed the key and that hostile requests add without validation.</summary>
    private static readonly string[] HostileHeaderNames =
    [
        "Accept", "Accept-Encoding", "User-Agent", "If-Match", "If-None-Match", "If-Range", "If-Modified-Since",
        "If-Unmodified-Since", "Authorization", "Referer", "Range", "Accept-Language", CookieHeaderName,
    ];

    /// <summary>The relative values that a Referer header can carry.</summary>
    private static readonly string[] RelativeReferrers = ["x", "/x", "a/b", "?q=1", "../y", "#frag", "//host/path"];

    /// <summary>Generates a short string of letters and digits.</summary>
    private static readonly Gen<string> AlphaText = Gen.Char.AlphaNumeric.Array[1, 8].Select(static characters => new string(characters));

    /// <summary>Generates a non-empty string made only of legal HTTP token characters.</summary>
    private static readonly Gen<string> TokenText = Gen.Int[0, TokenCharacters.Length - 1]
        .Select(static index => TokenCharacters[index])
        .Array[1, 6]
        .Select(static characters => new string(characters));

    /// <summary>Generates the text of an entity tag, which may hold any printable character except the quote and the backslash.</summary>
    private static readonly Gen<string> EntityTagText = Gen.Char[(char)0x23, (char)0x7E]
        .Where(static character => character != '\\')
        .Array[1, 6]
        .Select(static characters => new string(characters));

    /// <summary>Generates a request method, including custom method tokens.</summary>
    private static readonly Gen<HttpMethod> AnyMethod = Gen.OneOf(
        Gen.OneOf(HttpMethod.Get, HttpMethod.Head, HttpMethod.Options, HttpMethod.Post, HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch),
        TokenText.Select(static token => new HttpMethod(token)));

    /// <summary>Generates a date anywhere between the year 100 and the year 9000 in any whole-minute time zone.</summary>
    private static readonly Gen<DateTimeOffset> AnyDate = Gen.Select(
        Gen.Long[new DateTime(100, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks, new DateTime(9000, 1, 1, 0, 0, 0, DateTimeKind.Utc).Ticks],
        Gen.Int[-MaxOffsetMinutes, MaxOffsetMinutes],
        static (ticks, offsetMinutes) => new DateTimeOffset(ticks, TimeSpan.Zero).ToOffset(TimeSpan.FromMinutes(offsetMinutes)));

    /// <summary>Generates an entity tag.</summary>
    private static readonly Gen<EntityTagSpec> AnyEntityTag = Gen.Select(Gen.Bool, EntityTagText, static (isWeak, text) => new EntityTagSpec(isWeak, text));

    /// <summary>Generates a media type with an optional charset.</summary>
    private static readonly Gen<AcceptSpec> AnyAccept = Gen.Select(
        OptionalText(TokenText),
        TokenText,
        TokenText,
        static (charSet, type, subType) => new AcceptSpec(charSet, $"{type}/{subType}"));

    /// <summary>Generates a User-Agent entry, which is a product with an optional version or a comment.</summary>
    private static readonly Gen<AgentSpec> AnyAgent = Gen.Select(
        Gen.Bool,
        TokenText,
        OptionalText(TokenText),
        static (isComment, name, version) => isComment ? new AgentSpec(name, null, $"({name})") : new AgentSpec(name, version, null));

    /// <summary>Generates a range condition, which is either an entity tag or a date.</summary>
    private static readonly Gen<RangeConditionSpec> AnyRangeCondition = Gen.Select(
        Gen.Bool,
        AnyEntityTag,
        AnyDate,
        static (isTag, tag, date) => isTag ? new RangeConditionSpec(tag, null) : new RangeConditionSpec(null, date));

    /// <summary>Generates credentials with a token scheme and an optional token parameter.</summary>
    private static readonly Gen<AuthSpec> AnyAuthorization = Gen.Select(
        TokenText,
        OptionalText(TokenText),
        static (scheme, parameter) => new AuthSpec(scheme, parameter));

    /// <summary>Generates the first third of a request specification.</summary>
    private static readonly Gen<(string Path, string? Query, HttpMethod Method, AcceptSpec[] Accept, string[] Encodings)> FirstThird = Gen.Select(
        AlphaText,
        OptionalText(AlphaText),
        AnyMethod,
        AnyAccept.Array[0, 3],
        TokenText.Array[0, 3]);

    /// <summary>Generates the second third of a request specification.</summary>
    private static readonly Gen<(string? Referrer, AgentSpec[] Agents, EntityTagSpec[] IfNoneMatch, EntityTagSpec[] IfMatch)> SecondThird = Gen.Select(
        OptionalText(AlphaText),
        AnyAgent.Array[0, 3],
        AnyEntityTag.Array[0, 3],
        AnyEntityTag.Array[0, 3]);

    /// <summary>Generates the last third of a request specification.</summary>
    private static readonly Gen<(DateTimeOffset? Modified, DateTimeOffset? Unmodified, RangeConditionSpec? Range, AuthSpec? Authorization)> LastThird =
        Gen.Select(
            OptionalValue(AnyDate),
            OptionalValue(AnyDate),
            OptionalReference(AnyRangeCondition),
            OptionalReference(AnyAuthorization));

    /// <summary>Generates a whole request specification.</summary>
    private static readonly Gen<KeySpec> AnyKeySpec = Gen.Select(
        FirstThird,
        SecondThird,
        LastThird,
        static (first, second, last) => new KeySpec(
            first.Path,
            first.Query,
            first.Method,
            first.Accept,
            first.Encodings,
            second.Referrer,
            second.Agents,
            second.IfNoneMatch,
            second.IfMatch,
            last.Modified,
            last.Unmodified,
            last.Range,
            last.Authorization));

    /// <summary>Generates a hostile address, which may be relative, malformed or missing.</summary>
    private static readonly Gen<Uri?> HostileUri = Gen.OneOf(UriPieces).Array[0, 8].Select(static pieces =>
        Uri.TryCreate(string.Concat(pieces), UriKind.RelativeOrAbsolute, out var uri) ? uri : null);

    /// <summary>Generates arbitrary text, including control characters and non-ASCII characters.</summary>
    private static readonly Gen<string> RandomText = Gen.Char[(char)0, (char)0x2FFF].Array[0, 12].Select(static characters => new string(characters));

    /// <summary>Generates a header name and value pair that is added to a request without validation.</summary>
    private static readonly Gen<(string Name, string Value)> HostileHeader = Gen.Select(
        Gen.OneOf(HostileHeaderNames),
        Gen.OneOf(Gen.OneOf(HostileValues), RandomText),
        static (name, value) => (name, value));

    /// <summary>Verifies that the key equals the hex SHA-256 of a reference model of the key text for rich, valid requests.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldMatchReferenceModelAsync() =>
        await Assert.That(static () => AnyKeySpec.SampleAsync(static async spec =>
        {
            using var request = BuildSpecRequest(spec);

            await Assert.That(KeyOf(request)).IsEqualTo(ModelKey(spec));
        })).ThrowsNothing();

    /// <summary>Verifies that two requests built from the same specification give the same key.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldBeDeterministicAsync() =>
        await Assert.That(static () => AnyKeySpec.SampleAsync(static async spec =>
        {
            using var first = BuildSpecRequest(spec);
            using var second = BuildSpecRequest(spec);

            await Assert.That(KeyOf(first)).IsEqualTo(KeyOf(second));
        })).ThrowsNothing();

    /// <summary>Verifies that the key never throws and always has the expected shape for hostile addresses and header values.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldNotThrowForHostileRequestsAsync() =>
        await Assert.That(static () => Gen.Select(AnyMethod, HostileUri, HostileHeader.Array[0, 8]).SampleAsync(static async (method, uri, headers) =>
        {
            using var request = new HttpRequestMessage(method, uri);
            foreach (var (name, value) in headers)
            {
                _ = request.Headers.TryAddWithoutValidation(name, value);
            }

            var key = KeyOf(request);

            using (Assert.Multiple())
            {
                await Assert.That(key).StartsWith(KeyPrefix);
                await Assert.That(key.Length).IsEqualTo(KeyPrefix.Length + KeyHashLength);
                await Assert.That(key).IsEqualTo(KeyOf(request));
            }
        })).ThrowsNothing();

    /// <summary>Verifies that a request without an address still gets a key.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldAcceptRequestWithoutAddressAsync() =>
        await Assert.That(static () => AnyMethod.SampleAsync(static async method =>
        {
            using var request = new HttpRequestMessage(method, (Uri?)null);

            await Assert.That(KeyOf(request)).StartsWith(KeyPrefix);
        })).ThrowsNothing();

    /// <summary>Verifies that a null request is refused.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldRejectNullRequestAsync() =>
        await Assert.That(static () => KeyOf(null!)).Throws<ArgumentNullException>();

    /// <summary>Verifies that a relative Referer header gives a key that depends on the referrer.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldSeparateRelativeReferrersAsync() =>
        await Assert.That(static () => Gen.Select(Gen.OneOf(RelativeReferrers), Gen.OneOf(RelativeReferrers)).SampleAsync(static async (left, right) =>
        {
            using var none = GetRequest(ReferrerUrl);
            using var leftRequest = GetRequest(ReferrerUrl);
            using var rightRequest = GetRequest(ReferrerUrl);
            _ = leftRequest.Headers.TryAddWithoutValidation(RefererHeaderName, left);
            _ = rightRequest.Headers.TryAddWithoutValidation(RefererHeaderName, right);

            var leftKey = KeyOf(leftRequest);

            using (Assert.Multiple())
            {
                await Assert.That(leftKey).IsNotEqualTo(KeyOf(none));
                await Assert.That(leftKey == KeyOf(rightRequest)).IsEqualTo(string.Equals(left, right, StringComparison.Ordinal));
            }
        })).ThrowsNothing();

    /// <summary>Verifies that reordering distinct multi-value headers changes the key.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldDependOnMultiValueHeaderOrderAsync() =>
        await Assert.That(static () => Gen.Select(AlphaText, AlphaText).Where(static (left, right) => left != right).SampleAsync(static async (left, right) =>
        {
            using var forward = CreateOrderedRequest(left, right);
            using var backward = CreateOrderedRequest(right, left);

            await Assert.That(KeyOf(forward)).IsNotEqualTo(KeyOf(backward));
        })).ThrowsNothing();

    /// <summary>Verifies that addresses with a different absolute form never share a key.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldSeparateDifferentAbsoluteAddressesAsync() =>
        await Assert.That(static () => Gen.Select(HostileUri, HostileUri).SampleAsync(static async (left, right) =>
        {
            if (left is not { IsAbsoluteUri: true } || right is not { IsAbsoluteUri: true })
            {
                return;
            }

            using var leftRequest = new HttpRequestMessage(HttpMethod.Get, left);
            using var rightRequest = new HttpRequestMessage(HttpMethod.Get, right);

            var sameKey = KeyOf(leftRequest) == KeyOf(rightRequest);

            await Assert.That(sameKey).IsEqualTo(string.Equals(left.AbsoluteUri, right.AbsoluteUri, StringComparison.Ordinal));
        })).ThrowsNothing();

    /// <summary>Verifies that two addresses that differ only in the case of the scheme and host share a key.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldIgnoreHostCaseAsync() =>
        await Assert.That(static () => Gen.Select(AlphaText, AlphaText).SampleAsync(static async (host, path) =>
        {
            using var lower = GetRequest($"http://{host.ToLowerInvariant()}.example/{path}");
            using var upper = GetRequest($"HTTP://{host.ToUpperInvariant()}.EXAMPLE/{path}");

            await Assert.That(KeyOf(lower)).IsEqualTo(KeyOf(upper));
        })).ThrowsNothing();

    /// <summary>Verifies that method names that differ only in case are told apart, because the key uses the method name as written.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldSeparateMethodNamesByCaseAsync() =>
        await Assert.That(static () => TokenText.SampleAsync(static async name =>
        {
            using var original = new HttpRequestMessage(new(name), MethodUrl);
            using var lowered = new HttpRequestMessage(new(name.ToLowerInvariant()), MethodUrl);

            var sameKey = KeyOf(original) == KeyOf(lowered);

            await Assert.That(sameKey).IsEqualTo(!name.Any(char.IsAsciiLetterUpper));
        })).ThrowsNothing();

    /// <summary>Verifies that requests which differ only in the headers that select a representation or a byte range get different keys.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldSeparateRangeLanguageAndCookieAsync() =>
        await Assert.That(static () => Gen.Select(Gen.Int[0, MaxRangeBytes], Gen.Int[1, MaxRangeBytes], TokenText, TokenText).SampleAsync(static async (start, length, language, cookie) =>
        {
            using var plain = GetRequest(SelectorsUrl);
            using var ranged = GetRequest(SelectorsUrl);
            using var otherRange = GetRequest(SelectorsUrl);
            using var translated = GetRequest(SelectorsUrl);
            using var withCookie = GetRequest(SelectorsUrl);
            ranged.Headers.Range = new(start, start + length);
            otherRange.Headers.Range = new(start, start + length + 1);
            _ = translated.Headers.TryAddWithoutValidation(LanguageHeaderName, language);
            _ = withCookie.Headers.TryAddWithoutValidation(CookieHeaderName, cookie);

            HashSet<string> keys = [with(StringComparer.Ordinal), KeyOf(plain), KeyOf(ranged), KeyOf(otherRange), KeyOf(translated), KeyOf(withCookie)];

            await Assert.That(keys.Count).IsEqualTo(SelectorKeyCount);
        })).ThrowsNothing();

    /// <summary>Verifies that the conditional dates give the same key within one second and different keys a second or more apart, in any time zone.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldCompareConditionalDatesAtOneSecondResolutionAsync() =>
        await Assert.That(static () => Gen.Select(AnyDate, Gen.Long[0, TimeSpan.TicksPerSecond - 1], Gen.Int[1, MaxShiftSeconds], Gen.Int[-MaxOffsetMinutes, MaxOffsetMinutes]).SampleAsync(
            static async (date, subSecondTicks, extraSeconds, offsetMinutes) =>
            {
                var wholeSecond = new DateTimeOffset(date.UtcTicks - (date.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
                var sameSecond = wholeSecond.AddTicks(subSecondTicks).ToOffset(TimeSpan.FromMinutes(offsetMinutes));
                var shiftedSecond = wholeSecond.AddSeconds(extraSeconds);

                using var baseline = CreateDatesRequest();
                using var within = CreateDatesRequest();
                using var shifted = CreateDatesRequest();
                using var unmodifiedBaseline = CreateDatesRequest();
                using var unmodifiedWithin = CreateDatesRequest();
                using var unmodifiedShifted = CreateDatesRequest();
                baseline.Headers.IfModifiedSince = wholeSecond;
                within.Headers.IfModifiedSince = sameSecond;
                shifted.Headers.IfModifiedSince = shiftedSecond;
                unmodifiedBaseline.Headers.IfUnmodifiedSince = wholeSecond;
                unmodifiedWithin.Headers.IfUnmodifiedSince = sameSecond;
                unmodifiedShifted.Headers.IfUnmodifiedSince = shiftedSecond;

                using (Assert.Multiple())
                {
                    await Assert.That(KeyOf(within)).IsEqualTo(KeyOf(baseline));
                    await Assert.That(KeyOf(shifted)).IsNotEqualTo(KeyOf(baseline));
                    await Assert.That(KeyOf(unmodifiedWithin)).IsEqualTo(KeyOf(unmodifiedBaseline));
                    await Assert.That(KeyOf(unmodifiedShifted)).IsNotEqualTo(KeyOf(unmodifiedBaseline));
                }
            })).ThrowsNothing();

    /// <summary>Documents that a charset and media type written apart collide with them written together, because the key has no separator between them.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldCurrentlyCollideWhenCharSetAndMediaTypeSplitDiffersAsync() =>
        await Assert.That(static () => Gen.Select(TokenText, TokenText, TokenText).SampleAsync(static async (charSet, type, subType) =>
        {
            using var split = GetRequest(EncodingUrl);
            using var joined = GetRequest(EncodingUrl);
            split.Headers.Accept.Add(new($"{type}/{subType}") { CharSet = charSet });
            joined.Headers.Accept.Add(new($"{charSet}{type}/{subType}"));

            await Assert.That(KeyOf(split)).IsEqualTo(KeyOf(joined));
        })).ThrowsNothing();

    /// <summary>Documents that one token holding a pipe collides with the same token split in two, because the pipe is both a legal token character and the value separator.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldCurrentlyCollideWhenValueContainsSeparatorAsync() =>
        await Assert.That(static () => Gen.Select(TokenText, TokenText).SampleAsync(static async (left, right) =>
        {
            using var split = GetRequest(EncodingUrl);
            using var joined = GetRequest(EncodingUrl);
            split.Headers.AcceptEncoding.Add(new(left));
            split.Headers.AcceptEncoding.Add(new(right));
            joined.Headers.AcceptEncoding.Add(new($"{left}|{right}"));

            await Assert.That(KeyOf(split)).IsEqualTo(KeyOf(joined));
        })).ThrowsNothing();

    /// <summary>Documents that a missing Referer shares a key with the default Referer, and that the credentials scheme and parameter have no separator.</summary>
    /// <returns>A <see cref="Task"/> representing the asynchronous unit test.</returns>
    [Test]
    public async Task UniqueKeyForRequestShouldCurrentlyShareKeyForDefaultReferrerAndGluedCredentialsAsync() =>
        await Assert.That(static () => Gen.Select(TokenText, TokenText).SampleAsync(static async (scheme, parameter) =>
        {
            using var none = GetRequest(CollideUrl);
            using var defaulted = GetRequest(CollideUrl);
            using var glued = GetRequest(CollideUrl);
            using var shifted = GetRequest(CollideUrl);
            defaulted.Headers.Referrer = new("http://example/");
            glued.Headers.Authorization = new(scheme, parameter);
            shifted.Headers.Authorization = new($"{parameter}{scheme}");

            using (Assert.Multiple())
            {
                await Assert.That(KeyOf(none)).IsEqualTo(KeyOf(defaulted));
                await Assert.That(KeyOf(glued)).IsNotEqualTo(KeyOf(none));
                await Assert.That(KeyOf(shifted)).IsEqualTo(KeyOf(glued));
            }
        })).ThrowsNothing();

    /// <summary>Generates an optional text value.</summary>
    /// <param name="source">The generator of the present value.</param>
    /// <returns>A generator that yields <see langword="null"/> or a value from the source.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Gen<string?> OptionalText(Gen<string> source) => Gen.Select(Gen.Bool, source, static (isPresent, value) => isPresent ? value : null);

    /// <summary>Generates an optional value of a type that can be null.</summary>
    /// <typeparam name="T">The value type.</typeparam>
    /// <param name="source">The generator of the present value.</param>
    /// <returns>A generator that yields <see langword="null"/> or a value from the source.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Gen<T?> OptionalValue<T>(Gen<T> source)
        where T : struct => Gen.Select(Gen.Bool, source, static (isPresent, value) => isPresent ? (T?)value : null);

    /// <summary>Generates an optional value of a reference type.</summary>
    /// <typeparam name="T">The reference type.</typeparam>
    /// <param name="source">The generator of the present value.</param>
    /// <returns>A generator that yields <see langword="null"/> or a value from the source.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Gen<T?> OptionalReference<T>(Gen<T> source)
        where T : class => Gen.Select(Gen.Bool, source, static (isPresent, value) => isPresent ? value : null);

    /// <summary>Gets the key for a request.</summary>
    /// <param name="request">The request.</param>
    /// <returns>The key.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string KeyOf(HttpRequestMessage request) => RateLimitedHttpMessageHandler.UniqueKeyForRequest(request);

    /// <summary>Creates a GET request.</summary>
    /// <param name="address">The address.</param>
    /// <returns>The request.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static HttpRequestMessage GetRequest(string address) => new(HttpMethod.Get, address);

    /// <summary>Builds a request that has two Accept and Accept-Encoding values in the order given.</summary>
    /// <param name="primary">The first value.</param>
    /// <param name="secondary">The second value.</param>
    /// <returns>The request.</returns>
    private static HttpRequestMessage CreateOrderedRequest(string primary, string secondary)
    {
        var request = GetRequest("https://lol/order");
        request.Headers.Accept.Add(new($"text/{primary}"));
        request.Headers.Accept.Add(new($"text/{secondary}"));
        request.Headers.AcceptEncoding.Add(new(primary));
        request.Headers.AcceptEncoding.Add(new(secondary));
        return request;
    }

    /// <summary>Builds a real request from a specification.</summary>
    /// <param name="spec">The specification.</param>
    /// <returns>The request.</returns>
    private static HttpRequestMessage BuildSpecRequest(KeySpec spec)
    {
        var request = new HttpRequestMessage(spec.Method, spec.Address);
        AddNegotiationHeaders(request.Headers, spec);
        AddConditionalHeaders(request.Headers, spec);

        if (spec.Authorization is { } authorization)
        {
            request.Headers.Authorization = new(authorization.Scheme, authorization.Parameter);
        }

        return request;
    }

    /// <summary>Adds the content negotiation, referrer and agent headers of a specification.</summary>
    /// <param name="headers">The headers to fill.</param>
    /// <param name="spec">The specification.</param>
    private static void AddNegotiationHeaders(HttpRequestHeaders headers, KeySpec spec)
    {
        foreach (var accept in spec.Accept)
        {
            MediaTypeWithQualityHeaderValue value = new(accept.MediaType);
            if (accept.CharSet is not null)
            {
                value.CharSet = accept.CharSet;
            }

            headers.Accept.Add(value);
        }

        foreach (var encoding in spec.Encodings)
        {
            headers.AcceptEncoding.Add(new(encoding));
        }

        if (spec.Referrer is not null)
        {
            headers.Referrer = new($"https://ref.example/{spec.Referrer}");
        }

        foreach (var agent in spec.Agents)
        {
            headers.UserAgent.Add(agent.Comment is null ? new(agent.Name, agent.Version) : new(agent.Comment));
        }
    }

    /// <summary>Adds the conditional request headers of a specification.</summary>
    /// <param name="headers">The headers to fill.</param>
    /// <param name="spec">The specification.</param>
    private static void AddConditionalHeaders(HttpRequestHeaders headers, KeySpec spec)
    {
        foreach (var tag in spec.IfNoneMatch)
        {
            headers.IfNoneMatch.Add(tag.ToHeader());
        }

        foreach (var tag in spec.IfMatch)
        {
            headers.IfMatch.Add(tag.ToHeader());
        }

        headers.IfModifiedSince = spec.Modified;
        headers.IfUnmodifiedSince = spec.Unmodified;

        if (spec.Range is { } range)
        {
            headers.IfRange = range.Tag is { } rangeTag ? new(rangeTag.ToHeader()) : new(range.Date!.Value);
        }
    }

    /// <summary>Builds the expected key for a specification from the documented key layout.</summary>
    /// <param name="spec">The specification.</param>
    /// <returns>The expected key.</returns>
    private static string ModelKey(KeySpec spec)
    {
        var text = new StringBuilder();
        _ = text.Append(new Uri(spec.Address).ToString()).Append('\n')
            .Append(spec.Method.Method).Append('\n')
            .Append(string.Concat(spec.Accept.Select(static accept => $"{accept.CharSet}{accept.MediaType}|"))).Append('\n')
            .Append(string.Concat(spec.Encodings.Select(static encoding => $"{encoding}|"))).Append('\n')
            .Append(spec.Referrer is null ? "http://example/" : $"https://ref.example/{spec.Referrer}").Append('\n')
            .Append(string.Concat(spec.Agents.Select(static agent => $"{agent.ToText()}|"))).Append('\n')
            .Append(string.Concat(spec.IfNoneMatch.Select(static tag => $"{tag.ToText()}|"))).Append('\n')
            .Append(string.Concat(spec.IfMatch.Select(static tag => $"{tag.ToText()}|"))).Append('\n')
            .Append(FormatDate(spec.Modified)).Append('\n')
            .Append(FormatDate(spec.Unmodified)).Append('\n')
            .Append(spec.Range is { } range ? range.Tag?.ToText() ?? FormatDate(range.Date) : null).Append('\n');

        if (spec.Authorization is { } authorization)
        {
            _ = text.Append(authorization.Parameter).Append(authorization.Scheme).Append('\n');
        }

        return KeyPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()))).ToLowerInvariant();
    }

    /// <summary>Formats a date the way the key does, as an RFC 1123 date in UTC.</summary>
    /// <param name="date">The date, if any.</param>
    /// <returns>The text, or <see langword="null"/> when there is no date.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string? FormatDate(DateTimeOffset? date) => date?.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>The text of an entity tag in a request specification.</summary>
    /// <param name="IsWeak">Whether the tag is weak.</param>
    /// <param name="Text">The text between the quotes.</param>
    private sealed record EntityTagSpec(bool IsWeak, string Text)
    {
        /// <summary>Creates the header value for this tag.</summary>
        /// <returns>The header value.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public EntityTagHeaderValue ToHeader() => new($"\"{Text}\"", IsWeak);

        /// <summary>Gets the text that the header value writes for this tag.</summary>
        /// <returns>The text.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public string ToText() => IsWeak ? $"W/\"{Text}\"" : $"\"{Text}\"";
    }

    /// <summary>A media type in a request specification.</summary>
    /// <param name="CharSet">The charset, if any.</param>
    /// <param name="MediaType">The media type.</param>
    private sealed record AcceptSpec(string? CharSet, string MediaType);

    /// <summary>A User-Agent entry in a request specification.</summary>
    /// <param name="Name">The product name.</param>
    /// <param name="Version">The product version, if any.</param>
    /// <param name="Comment">The comment, which replaces the product when present.</param>
    private sealed record AgentSpec(string Name, string? Version, string? Comment)
    {
        /// <summary>Gets the text that the header value writes for this entry.</summary>
        /// <returns>The text.</returns>
        public string ToText() => Comment ?? (Version is null ? Name : $"{Name}/{Version}");
    }

    /// <summary>An If-Range condition in a request specification.</summary>
    /// <param name="Tag">The entity tag, if the condition uses one.</param>
    /// <param name="Date">The date, if the condition uses one.</param>
    private sealed record RangeConditionSpec(EntityTagSpec? Tag, DateTimeOffset? Date);

    /// <summary>Credentials in a request specification.</summary>
    /// <param name="Scheme">The scheme.</param>
    /// <param name="Parameter">The parameter, if any.</param>
    private sealed record AuthSpec(string Scheme, string? Parameter);

    /// <summary>A full description of a request whose key is checked against a reference model.</summary>
    /// <param name="Path">The path of the address.</param>
    /// <param name="Query">The query of the address, if any.</param>
    /// <param name="Method">The method.</param>
    /// <param name="Accept">The Accept values.</param>
    /// <param name="Encodings">The Accept-Encoding values.</param>
    /// <param name="Referrer">The path of the referrer, if any.</param>
    /// <param name="Agents">The User-Agent entries.</param>
    /// <param name="IfNoneMatch">The If-None-Match tags.</param>
    /// <param name="IfMatch">The If-Match tags.</param>
    /// <param name="Modified">The If-Modified-Since date, if any.</param>
    /// <param name="Unmodified">The If-Unmodified-Since date, if any.</param>
    /// <param name="Range">The If-Range condition, if any.</param>
    /// <param name="Authorization">The credentials, if any.</param>
    private sealed record KeySpec(
        string Path,
        string? Query,
        HttpMethod Method,
        AcceptSpec[] Accept,
        string[] Encodings,
        string? Referrer,
        AgentSpec[] Agents,
        EntityTagSpec[] IfNoneMatch,
        EntityTagSpec[] IfMatch,
        DateTimeOffset? Modified,
        DateTimeOffset? Unmodified,
        RangeConditionSpec? Range,
        AuthSpec? Authorization)
    {
        /// <summary>Gets the address of the request.</summary>
        public string Address => Query is null ? $"https://host.example/{Path}" : $"https://host.example/{Path}?{Query}";
    }
}
