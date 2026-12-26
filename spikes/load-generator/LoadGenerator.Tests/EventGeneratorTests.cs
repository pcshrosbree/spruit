using Shouldly;
using Xunit;

namespace Spruit.Spikes.LoadGenerator.Tests;

public sealed class EventGeneratorTests
{
    /// <summary>
    /// Twenty events from each start. These hashes and the event below pin the rule that made the published
    /// loads: a change to what the generator makes needs a new RuleVersion, not a new value here.
    /// </summary>
    [Theory]
    [InlineData(1, 0, 1_024, "71e3bce52ff476c1d7df2781d22cfc9adf05d607ac0b46a8f53d7b778b726512")]
    [InlineData(2, 0, 1_024, "b567945840215936611b08f5dbebf128fa4182f1a5c785d4b02421d24fdc8533")]
    [InlineData(1, 1_999_980, 1_024, "80b171ff1fd463818bcdbe931a94f1e903db6c9b9b7df4f9abb35a4ff38caa43")]
    [InlineData(1, 0, 8, "ccde058a30af8e11acdc74a8edd9f2d9317f5570ed09a785cae82d3621c7b393")]
    [InlineData(1, 0, 900_000, "78906272786a1e7101d7be3c93042f10a82cda646cb2fbbd79987cc67baf14e7")]
    [InlineData(-5, long.MaxValue - 19, 1_024, "79bb41d3bbdbe66a1e37063c3408df0659d927bd840743c3cc79db195a8220f8")]
    public void Generate_RuleVersion2_MatchesPinnedHashes(long seed, long start, int bodyBytes, string pinned)
    {
        using var hash = new EventHash();
        for (long i = 0; i < 20; i++)
        {
            GeneratedEvent e = EventGenerator.Generate(seed, start + i, bodyBytes);
            e.Body.Length.ShouldBe(bodyBytes);
            hash.Add(e.Body, e.Properties);
        }

        EventGenerator.RuleVersion.ShouldBe(2);
        hash.Finish().ShouldBe(pinned);
    }

    [Fact]
    public void Generate_RuleVersion2_MatchesAPinnedEvent()
    {
        GeneratedEvent e = EventGenerator.Generate(1, 0, 8);

        Convert.ToHexString(e.Body).ShouldBe("30D811570BBC6D34");
        e.Properties.Select(p => p.Key)
            .ShouldBe([
                "spruit-index",
                "spruit-seed",
                "p-string",
                "p-int",
                "p-long",
                "p-double",
                "p-bool",
                "p-guid",
                "p-time",
                "p-bytes",
            ]);
        object[] values = [.. e.Properties.Select(p => p.Value)];
        values[..9]
            .ShouldBe([
                0L,
                1L,
                "xTc2bZZwHYdmGNCjhVsr0OKzqKCIb2wZ",
                942729288,
                -694970744677929607L,
                -298036.0072374034,
                true,
                new Guid("9d911921-dca8-2279-3744-9d242940acd3"),
                new DateTime(2016, 4, 18, 8, 51, 3, 622, DateTimeKind.Utc),
            ]);
        Convert.ToHexString(values[9].ShouldBeOfType<byte[]>()).ShouldBe("6F954D88A47A19325B7E5C329A94A3B6");
    }

    [Fact]
    public void Generate_NoSizeGiven_HasABodyOf1024Bytes() =>
        EventGenerator.Generate(3, 123).Body.Length.ShouldBe(1024);

    [Fact]
    public void Generate_Timestamp_IsAWholeUtcMillisecond()
    {
        var time = (DateTime)
            EventGenerator
                .Generate(5, 9)
                .Properties.Single(p => string.Equals(p.Key, "p-time", StringComparison.Ordinal))
                .Value;

        time.Kind.ShouldBe(DateTimeKind.Utc);
        (time.Ticks % TimeSpan.TicksPerMillisecond).ShouldBe(0);
    }

    [Fact]
    public void Generate_NegativeIndex_Throws() =>
        Should.Throw<ArgumentOutOfRangeException>(() => EventGenerator.Generate(1, -1));

    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(1_000_008)]
    public void Generate_BodySizeOutsideTheRule_Throws(int bodyBytes) =>
        Should.Throw<ArgumentOutOfRangeException>(() => EventGenerator.Generate(1, 0, bodyBytes));
}
