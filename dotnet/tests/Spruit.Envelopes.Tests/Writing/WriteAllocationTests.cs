using Shouldly;
using Spruit.Envelopes.Writing;
using Spruit.EventHubs.Tests;
using Xunit;

namespace Spruit.Envelopes.Tests.Writing;

/// <summary>An event without further attributes, and without properties of the program's own to look at, costs its new texts alone.</summary>
[Collection(MeasuringTests.Name)]
public sealed class WriteAllocationTests
{
    private const int Rounds = 1_000;

    [Theory]
    [InlineData(null)]
    [InlineData("reading-5")]
    public void Write_OneEvent_AllocatesItsNewTextsAlone(string? id)
    {
        EnvelopeDetails details = new()
        {
            Type = "com.example.reading",
            Source = "/plant-7/line-2",
            Id = id,
            PartitionKey = "pump-\u00e9",
            ContentType = "application/json; charset=utf-8",
        };
        RunPlace place = new()
        {
            Run = Properties.Run,
            Number = 7,
            Confirmed = EnvelopeWriter.Padded(6),
        };
        int length = 0;
        int refused = 0;

        void WriteOne()
        {
            refused += EventRules.Refuse(details, null) is null ? 0 : 1;
            foreach ((string name, string text) in EnvelopeWriter.Write(details, place))
            {
                length += name.Length + text.Length;
            }
        }

        long allocated = Allocations.InRounds(Rounds, WriteOne);

        refused.ShouldBe(0);
        length.ShouldBeGreaterThan(0);
        long texts =
            SizeOf(new string('0', 20)) + SizeOf("1-00000000") + (id is null ? SizeOf(new string('0', 53)) : 0);
        allocated.ShouldBe(texts * Rounds);
    }

    /// <summary>What a text of this length costs.</summary>
    private static long SizeOf(string text) =>
        Allocations.InRounds(Rounds, () => _ = new string('0', text.Length)) / Rounds;
}
