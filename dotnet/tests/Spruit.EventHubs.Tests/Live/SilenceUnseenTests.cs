using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Tests.Reading;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Live.AmqpBytes;
using static Spruit.EventHubs.Tests.Live.SignInStage;

#pragma warning disable VSTHRD003 // The test starts something, does something else meanwhile, and waits for it only then.

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What a live read leaves behind if memory is lacking for the question to a silent hub. .NET tells the whole process of it, so this runs alone.</summary>
[Collection(WholeProcessTests.Name)]
public sealed class SilenceUnseenTests
{
    // No other test leaves a failure with this text.
    private const string Late = "the call for messages failed when nobody waited for it any more";

    private static readonly TimeSpan s_answerTime = TimeSpan.FromSeconds(10);

    private readonly SetClock _clock = new();
    private readonly ScriptedConnector _hub = new();
    private readonly ScriptedQuestion _question = new();

    /// <summary>
    /// The receiver is still asked for messages as memory is lacking for the question. That call fails a moment later, and nobody waits for it any more. .NET must not tell the
    /// program of a failure that nobody has looked at.
    /// </summary>
    [Fact]
    public async Task Read_NoMemoryForTheQuestion_NobodyIsToldOfTheCallLeftBehind() =>
        (await UnseenFailures.IsToldAsync(Late, LeaveACallBehindAsync)).ShouldBeFalse();

    /// <summary>In a method of its own, so that nothing holds its tasks afterwards.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private async Task LeaveACallBehindAsync()
    {
        HubReader reader = new(
            new HubAccess(_hub, new CountedTries(1), null, new StorageMemory(), _clock, _question)
            {
                Silence = new SilenceTime(TimeSpan.FromMinutes(1), static () => 0),
            },
            new ReceiverRequest(
                "example.servicebus.windows.net",
                "hub",
                "$Default",
                "0",
                HubPlace.Beginning,
                new WaitingLimits(100, long.MaxValue)
            ),
            new Start.Earliest(),
            LiveMessages.MostEntries,
            s_answerTime
        );
        _hub.Give((byte[])[.. Section(0x72, LongMap(LiveMessages.HubsOwn(4))), .. Section(0x75, Binary(1, 2, 3))]);
        (await reader.ReadAsync(TestContext.Current.CancellationToken)).ShouldBe(PartitionItem.Events);
        Task<PartitionItem> reading = reader.ReadAsync(TestContext.Current.CancellationToken).AsTask();
        // The link breaks, and the new receiver brings nothing for the answer time. So the reader is about to ask the hub.
        _hub.End(new HubEnding(HubEndingKind.ConnectionFailed, HubStep.Receiving, Connection: 3));
        await UntilAsync(() => _hub.Openings == 2);
        await UntilAsync(() => _clock.WaitsFor(TimeSpan.FromTicks(_clock.GetTimestamp()) + s_answerTime));
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        OutOfMemoryException lack = new("made up");
        _clock.FailsAt = _clock.Made + 1; // The question's own.
        _clock.OnFails = () =>
        {
            _hub.EndOfWaitFails = new IOException(Late);
            throw lack;
        };
#pragma warning restore CA2201, MA0012
        _clock.Advance(s_answerTime);

        (await Should.ThrowAsync<OutOfMemoryException>(() => SoonAsync(reading))).ShouldBeSameAs(lack);

        // The control comes only once that call is gone. So .NET would have told of its failure before.
        await UnseenFailures.IsGoneAsync(_hub.LastWait.ShouldNotBeNull());
        _hub.EndOfWaitFails.ShouldBeNull("the call has not failed");
        (_hub.Open, _clock.Waiting, _question.Asked).ShouldBe((0, 0, 0));
        UnseenFailures.FailAfter(Task.CompletedTask);
    }
}
