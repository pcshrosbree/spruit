using Shouldly;
using Spruit.Envelopes.Counting;
using Spruit.Envelopes.Writing;
using Spruit.EventHubs.Tests;
using Xunit;

namespace Spruit.Envelopes.Tests.Counting;

/// <summary>To count costs an event nothing but the three texts that its fields need.</summary>
[Collection(MeasuringTests.Name)]
public sealed class NumberingAllocationTests
{
    private const int Rounds = 1_000;

    [Fact]
    public void TryAdd_OneEvent_AllocatesNoMoreThanItsEnvelope()
    {
        using NumberedBatch batch = new EventNumbering("3").BeginBatch();
        batch.Add();
        RunPlace place = new()
        {
            Run = Properties.Run,
            Number = 7,
            Confirmed = EnvelopeWriter.Padded(0),
        };
        int added = 0;

        long counted = Allocations.InRounds(Rounds, () =>
            added += batch.TryAdd(Program.Details, ownProperties: null, 0, static (_, _) => true, out _) ? 1 : 0
        );
        long written = Allocations.InRounds(Rounds, () => _ = EnvelopeWriter.Write(Program.Details, place));

        added.ShouldBeGreaterThanOrEqualTo(Rounds);
        written.ShouldBeGreaterThan(0);
        counted.ShouldBe(written);
    }
}
