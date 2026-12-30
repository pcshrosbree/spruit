using Shouldly;
using Spruit.Envelopes.Counting;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Tests.Counting;

/// <summary>The calls of a program that sends numbered events, as short as a test needs them.</summary>
internal static class Program
{
    internal static EnvelopeDetails Details { get; } =
        new() { Type = "com.example.reading", Source = "/plant-7/line-2" };

    /// <summary>Adds an event for which there is room.</summary>
    internal static Sent Add(this NumberedBatch batch) => batch.Add(Details);

    internal static Sent Add(this NumberedBatch batch, in EnvelopeDetails details)
    {
        Sent? sent = null;
        batch
            .TryAdd(details, ownProperties: null, 0, (_, envelope) =>
            {
                sent = new Sent(envelope);
                return true;
            })
            .ShouldBeTrue();
        return sent.ShouldNotBeNull();
    }

    /// <summary>Sends the batch with a function that gives this task.</summary>
#pragma warning disable VSTHRD003 // The test ends the task. No thread has to come back for it.
    internal static Task<SendOutcome> SendAsync(this NumberedBatch batch, Task end) =>
        batch.SendAsync(end, static (end, _) => end, CancellationToken.None);
#pragma warning restore VSTHRD003

    /// <summary>Which of the ends the program is told.</summary>
#pragma warning disable VSTHRD003 // The test ends the task. No thread has to come back for it.
    internal static async Task<SendEnd> ToldAsync(this Task<SendOutcome> call)
    {
        try
        {
            return await call is SendOutcome.Confirmed ? SendEnd.Confirmed : SendEnd.NothingSent;
        }
        catch (SendOutcomeUnknownException)
        {
            return SendEnd.NotKnown;
        }
    }
#pragma warning restore VSTHRD003

    /// <summary>Sends a batch with one event, and the hub confirms it.</summary>
    internal static async Task<Sent> SendOneAsync(this EventNumbering numbering)
    {
        using NumberedBatch batch = numbering.BeginBatch();
        Sent sent = batch.Add();
        (await batch.SendAsync(Task.CompletedTask)).ShouldBe(SendOutcome.Confirmed);
        return sent;
    }

    /// <summary>Ends the run, and gives the closing event, or null if there was none.</summary>
    internal static async Task<Sent?> CloseAsync(this EventNumbering numbering)
    {
        Sent? sent = null;
        await numbering.EndRunAsync(
            0,
            (_, closing, _) =>
            {
                sent = new Sent(closing.Envelope);
                return Task.CompletedTask;
            },
            CancellationToken.None
        );
        return sent;
    }

    /// <summary>The number that the next event gets. It uses none.</summary>
    internal static (string? Run, string? Number) Next(this EventNumbering numbering)
    {
        using NumberedBatch batch = numbering.BeginBatch();
        Sent sent = batch.Add();
        return (sent["spruitrun"], sent["spruitnumber"]);
    }
}
