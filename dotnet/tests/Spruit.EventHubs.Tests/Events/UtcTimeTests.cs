using Shouldly;
using Spruit.EventHubs.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>Dates and times, given to the parser directly. The Rust tests have the same.</summary>
public sealed class UtcTimeTests
{
    [Theory]
    [InlineData("1970-01-01T00:00:00.0000000Z", 0)]
    [InlineData("1970-01-01T23:59:59.9990000Z", 86_399_999)]
    [InlineData("2000-02-29T00:00:00.0000000Z", 951_782_400_000)]
    [InlineData("1900-03-01T00:00:00.0000000Z", -2_203_891_200_000)]
    public void Parse_TimeThatExists_GivesIt(string text, long milliseconds)
    {
        UtcTime.Parse(text).ShouldNotBeNull().ToUnixTimeMilliseconds().ShouldBe(milliseconds);
    }

    /// <summary>
    /// The letter is among the milliseconds, where no check of a range would refuse it. The last four digits have to be zeros,
    /// each of them.
    /// </summary>
    [Theory]
    [InlineData("2026-00-20T10:00:00.0000000Z")]
    [InlineData("2026-13-20T10:00:00.0000000Z")]
    [InlineData("2026-12-00T10:00:00.0000000Z")]
    [InlineData("2026-12-20T10:60:00.0000000Z")]
    [InlineData("2026-12-20T10:00:60.0000000Z")]
    [InlineData("1900-02-29T00:00:00.0000000Z")]
    [InlineData("2026-12-20T10:00:00.12a0000Z")]
    [InlineData("2026-12-20T10:00:00.1231000Z")]
    [InlineData("2026-12-20T10:00:00.1230100Z")]
    [InlineData("2026-12-20T10:00:00.1230010Z")]
    [InlineData("2026-12-20T10:00:00.1230001Z")]
    public void Parse_TimeThatDoesNotExist_GivesNull(string text)
    {
        UtcTime.Parse(text).ShouldBeNull();
    }

    [Fact]
    public void Parse_AnotherSignInAnyPlace_GivesNull()
    {
        const string Text = "2026-12-20T10:00:00.1230000Z";
        UtcTime.Parse(Text).ShouldNotBeNull();
        foreach (int place in Enumerable.Range(0, Text.Length).Where(place => !char.IsAsciiDigit(Text[place])))
        {
            string other = Text.Remove(place, 1).Insert(place, "/");
            UtcTime.Parse(other).ShouldBeNull(other);
        }
    }
}
