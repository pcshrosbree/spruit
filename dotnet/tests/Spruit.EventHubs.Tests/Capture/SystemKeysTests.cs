using System.Text;
using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Xunit;

namespace Spruit.EventHubs.Tests.Capture;

/// <summary>That a key's text is always the right one, and that the hub's own keys cost nothing.</summary>
[Collection(MeasuringTests.Name)]
public sealed class SystemKeysTests
{
    /// <summary>The hub's names and those of the message's fields, as the specification lists them (EVENT-10, EVENT-12).</summary>
    public static TheoryData<string> Known() =>
        [
            "x-opt-enqueued-time",
            "x-opt-sequence-number",
            "x-opt-offset",
            "x-opt-partition-key",
            "x-opt-sequence-number-epoch",
            "x-opt-kafka-key",
            "message-id",
            "user-id",
            "to",
            "subject",
            "reply-to",
            "correlation-id",
            "content-type",
            "content-encoding",
            "absolute-expiry-time",
            "creation-time",
            "group-id",
            "group-sequence",
            "reply-to-group-id",
        ];

    [Theory]
    [MemberData(nameof(Known))]
    public void ToText_KnownKey_AllocatesNothing(string key)
    {
        byte[] stored = Encoding.UTF8.GetBytes(key);
        string? text = null;

        Allocations.InRounds(10, () => text = SystemKeys.ToText(stored)).ShouldBe(0);

        text.ShouldBe(key);
    }

    /// <summary>A key that differs from a known one in one byte, or is a part of one, is still itself.</summary>
    [Theory]
    [MemberData(nameof(Known))]
    public void ToText_KeyThatIsNearlyKnown_IsThatKey(string known)
    {
        for (int at = 0; at < known.Length; at++)
        {
            string other = $"{known[..at]}{char.ToUpperInvariant(known[at])}{known[(at + 1)..]}";
            SystemKeys.ToText(Encoding.UTF8.GetBytes(other)).ShouldBe(other);
            SystemKeys.ToText(Encoding.UTF8.GetBytes(known[..at])).ShouldBe(known[..at]);
        }
        SystemKeys.ToText(Encoding.UTF8.GetBytes(known + "x")).ShouldBe(known + "x");
    }

    [Fact]
    public void ToText_AnyKey_IsThatKey()
    {
        Gen.String[Gen.Char["to\u00E9\u20AC\0"], 0, 4]
            .Sample(key =>
                string.Equals(SystemKeys.ToText(Encoding.UTF8.GetBytes(key)), key, StringComparison.Ordinal)
            );
    }
}
