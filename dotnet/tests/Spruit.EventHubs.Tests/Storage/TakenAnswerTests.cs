using System.Diagnostics.CodeAnalysis;
using Azure;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>The answer that the library gets in place of the one from the network.</summary>
public sealed class TakenAnswerTests
{
    /// <summary>The one from the network.</summary>
    private sealed class FromTheNetwork : Response
    {
        private static readonly Dictionary<string, string> s_headers = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ETag"] = "\"0x8D\"",
            ["Content-Range"] = "bytes 0-3/10",
            ["x-ms-request-id"] = "1",
            ["Last-Modified"] = "lately",
        };

        public bool IsDisposed { get; private set; }

        public override int Status => 206;

        public override string ReasonPhrase => "";

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = "";

#pragma warning disable IDISP010 // The base class has nothing to dispose of.
        public override void Dispose() => IsDisposed = true;
#pragma warning restore IDISP010

        protected override bool ContainsHeader(string name) => s_headers.ContainsKey(name);

        protected override IEnumerable<HttpHeader> EnumerateHeaders() =>
            s_headers.Select(header => new HttpHeader(header.Key, header.Value));

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) =>
            s_headers.TryGetValue(name, out value);

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = s_headers.TryGetValue(name, out string? value) ? [value] : null;
            return values is not null;
        }
    }

    [Fact]
    public void Dispose_LibraryLetsGoOfIt_LetsGoOfTheAnswerFromTheNetwork()
    {
        using FromTheNetwork under = new();
        using (TakenAnswer answer = new(under))
        {
            answer.Status.ShouldBe(206);
        }

        under.IsDisposed.ShouldBeTrue();
    }

    /// <summary>The library can look for a header in four ways. In each, the same ones are there.</summary>
    [Theory]
    [InlineData("ETag", true)]
    [InlineData("etag", true)]
    [InlineData("CONTENT-RANGE", true)]
    [InlineData("X-Ms-Request-Id", true)]
    [InlineData("Last-Modified", false)]
    [InlineData("last-modified", false)]
    public void Headers_LookedForInEachWay_AreTheSame(string name, bool isKept)
    {
        using FromTheNetwork under = new();
        using TakenAnswer answer = new(under);
        ResponseHeaders headers = answer.Headers;

        headers.Contains(name).ShouldBe(isKept);
        headers.TryGetValue(name, out _).ShouldBe(isKept);
        headers.TryGetValues(name, out _).ShouldBe(isKept);
        headers.Any(header => name.Equals(header.Name, StringComparison.OrdinalIgnoreCase)).ShouldBe(isKept);
    }
}
