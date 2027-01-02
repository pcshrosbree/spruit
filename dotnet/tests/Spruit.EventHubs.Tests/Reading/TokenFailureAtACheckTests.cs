using Shouldly;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// A read of files and hub looks at the hub before the first event, and it checks by its own choice at the end of the files. After most failures of such a check it goes on in the files. But if an exception of
/// the program's strategy ends the fetch of the token (decision 0187, point 11), or memory runs out there, the read ends.
/// </summary>
public sealed class TokenFailureAtACheckTests
{
    private static readonly HubEnding s_noToken = new(HubEndingKind.NoToken, HubStep.SignIn);

    /// <summary>Stands before the hub. One opening gets no token.</summary>
    private sealed class Gate(HubStandIn hub, int shutAt, HubOpening instead) : IHubConnector
    {
        public int Openings { get; private set; }

        public Task<HubOpening> OpenAsync(ReceiverRequest request, CancellationToken stop) =>
            ++Openings == shutAt ? Task.FromResult(instead) : hub.OpenAsync(request, stop);
    }

    /// <summary>Reads the files' events if the opening that fails comes behind them, and then does this.</summary>
    private static async Task JoinAsync(bool isBehindTheFiles, HubOpening instead, Func<PartitionReader, Task> then)
    {
        HubStandIn hub = HubWith(Held(6), Held(7), Held(8));
        Gate gate = new(hub, shutAt: isBehindTheFiles ? 2 : 1, instead);

        await StoredPartition.JoinAsync(
            EntriesOf("6 7"),
            new PartitionRead(),
            gate,
            most: 100,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                if (isBehindTheFiles)
                {
                    await ShouldGiveAsync(reader, ReadOrigin.Files, 6, 7);
                }
                await then(reader);
            }
        );

        gate.Openings.ShouldBe(isBehindTheFiles ? 2 : 1);
        hub.OpenReceivers.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_TheStrategyThrowsAtTheToken_EndsWithThat(bool isBehindTheFiles)
    {
        InvalidOperationException mistake = new("the program's mistake");
        RequestEnd end = new(RequestEndReason.StrategyThrew, TimeSpan.Zero, Tries: 0, LastFailure: null, mistake);

        await JoinAsync(isBehindTheFiles, new HubOpening(s_noToken, end), async reader =>
            (await ShouldFailAsync(reader)).Hub.ShouldNotBeNull().Tries.ShouldBe(end)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadAsync_MemoryRunsOutAtTheToken_EndsWithThat(bool isBehindTheFiles)
    {
        HubEnding lack = new(HubEndingKind.TokenLacksMemory, HubStep.SignIn);

        await JoinAsync(isBehindTheFiles, new HubOpening(lack), async reader =>
            await ShouldThrowAsync<OutOfMemoryException>(reader)
        );
    }
}
