using System.Diagnostics.CodeAnalysis;
using Azure;
using Azure.Core;
using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>What is looked at in an answer before its body is read (ITEM-24).</summary>
public sealed class PartBodyTests
{
    /// <summary>An answer whose only header is Content-Length, once for each value.</summary>
    private sealed class WithLengths(string[] lengths) : Response
    {
        public override int Status => 206;

        public override string ReasonPhrase => "";

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = "";

        // It has nothing to dispose of.
#pragma warning disable IDISP010 // The base class has nothing to dispose of either.
        public override void Dispose() { }
#pragma warning restore IDISP010

        private static bool IsLength(string name) => name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase);

        protected override bool ContainsHeader(string name) => IsLength(name);

        protected override IEnumerable<HttpHeader> EnumerateHeaders() =>
            lengths.Select(static length => new HttpHeader("Content-Length", length));

        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value)
        {
            value = IsLength(name) ? string.Join(',', lengths) : null;
            return value is not null;
        }

        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = IsLength(name) ? lengths : null;
            return values is not null;
        }
    }

    /// <summary>One value that no length can have is enough, wherever it stands.</summary>
    [Theory]
    [InlineData("10", "ten")]
    [InlineData("ten", "10")]
    public void HasPossibleLength_OneOfTwoIsNoNumber_IsFalse(string first, string second)
    {
        using WithLengths answer = new([first, second]);

        PartBody.HasPossibleLength(answer.Headers).ShouldBeFalse();
    }
}
