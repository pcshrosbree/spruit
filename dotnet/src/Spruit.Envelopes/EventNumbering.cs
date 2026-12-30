using System.Security.Cryptography;
using Spruit.Envelopes.Counting;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes;

/// <summary>
/// Numbers the events that your program sends to one partition, so that a reader can find missing and repeated ones. Keep one for each partition, for as
/// long as the program runs: a new one doesn't know how the last sends ended.
/// </summary>
/// <remarks>
/// <para>
/// It sends nothing itself. You add each event to your own batch and send that batch, with the client that you have. So Spruit can't see where a batch goes:
/// send each one to <see cref="PartitionId"/>, and never by a key.
/// </para>
/// <para>One batch at a time, and one call at a time. A call out of turn throws and changes nothing.</para>
/// </remarks>
public sealed class EventNumbering
{
    private readonly RunMemory _memory;
    private readonly Turn _turn = new();

    /// <summary>Begins to number the events of a partition. The first one gets the number 1, in a new run.</summary>
    /// <param name="partitionId">The partition to which all batches go.</param>
    /// <exception cref="ArgumentException">There is no partition, or its id is empty.</exception>
    public EventNumbering(string partitionId)
        : this(partitionId, long.MaxValue) { }

    /// <summary>For tests: with a smaller greatest number, a run is full after a few events.</summary>
    /// <param name="partitionId">The partition to which all batches go.</param>
    /// <param name="greatest">The greatest number, at least 1.</param>
    /// <exception cref="ArgumentException">There is no partition, or its id is empty.</exception>
    internal EventNumbering(string partitionId, long greatest)
    {
        ArgumentException.ThrowIfNullOrEmpty(partitionId);
        PartitionId = partitionId;
        _memory = new RunMemory(greatest);
    }

    /// <summary>The partition to which you have to send each batch.</summary>
    public string PartitionId { get; }

    /// <summary>Begins a batch. Send it or dispose of it before you begin the next one.</summary>
    /// <returns>The batch.</returns>
    /// <exception cref="InvalidOperationException">A batch is open, or another call runs.</exception>
    public NumberedBatch BeginBatch()
    {
        NumberedBatch batch = new(_memory, _turn);
        return _turn.TryChange(null, batch) ? batch : throw NotFree();
    }

    /// <summary>
    /// Ends the run with a closing event, for example when your program stops. A reader that gets the closing event can check for gaps in its run. It sends
    /// nothing if no batch was sent since the last closing event. The object can be used on: its next batch begins a new run.
    /// </summary>
    /// <typeparam name="TState">The type of what the function needs.</typeparam>
    /// <param name="state">What the function needs, so that it can be static.</param>
    /// <param name="send">
    /// Sends the event to <see cref="PartitionId"/>. Its task may end well only when the hub has confirmed the event. It can try again as often as you like.
    /// </param>
    /// <param name="cancellationToken">
    /// Before your function is called, it stops the call, and nothing has changed. After that, only your function looks at it.
    /// </param>
    /// <returns>What has become of the event.</returns>
    /// <exception cref="ArgumentNullException">There is no function.</exception>
    /// <exception cref="InvalidOperationException">A batch is open, or another call runs.</exception>
    /// <exception cref="CryptographicException">The system gives no random bits for a run's name. Nothing went out.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled before your function was called. Nothing went out.</exception>
    /// <exception cref="SendOutcomeUnknownException">Your function was called, and didn't end well. Take every other exception for this one too.</exception>
    public Task<SendOutcome> EndRunAsync<TState>(
        TState state,
        Func<TState, ClosingEvent, CancellationToken, Task> send,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(send);
        NextNumbers numbers = new(_memory);
        ClosingEvent closing = default;
        // Made here, since nothing may fail between the change of the mark and the call of the function.
#pragma warning disable CA2000 // The call that sends lets go of it. If nothing is sent, there is no end to note.
        Sending sending = new(sent =>
        {
            // Nobody else can end this send, and no other call can begin before the mark changes.
            sent.WasConfirmed = sent.HasEndedWell;
            numbers.NoteClosingSent(sent.WasConfirmed);
            _turn.Change(null);
        });
#pragma warning restore CA2000
        bool goesOut = false;
        if (!_turn.TryChange(null, Turn.Short))
        {
            throw NotFree();
        }
        bool isCancelled = cancellationToken.IsCancellationRequested;
        try
        {
            if (!isCancelled && _memory.SourceToClose is { } source)
            {
                EnvelopeDetails details = new()
                {
                    Type = EnvelopeWriter.ClosingType,
                    Source = source,
                    ContentType = ClosingEvent.JsonContentType,
                };
                closing = new ClosingEvent(EnvelopeWriter.Write(details, numbers.Next(isClosing: true)));
                _turn.Change(numbers);
                goesOut = true;
            }
        }
        finally
        {
            if (!goesOut)
            {
                _turn.Change(null);
            }
        }
        return goesOut
            ? SendClosingAsync(sending, closing, state, send, cancellationToken)
            : NothingSentAsync(isCancelled, cancellationToken);
    }

    /// <summary>What a call gives that hasn't called the send function.</summary>
    internal static Task<SendOutcome> NothingSentAsync(bool isCancelled, CancellationToken cancellationToken) =>
        isCancelled ? Task.FromCanceled<SendOutcome>(cancellationToken) : Task.FromResult(SendOutcome.NothingSent);

    /// <exception cref="SendOutcomeUnknownException">The function didn't end well.</exception>
    private static async Task<SendOutcome> SendClosingAsync<TState>(
        Sending sending,
        ClosingEvent closing,
        TState state,
        Func<TState, ClosingEvent, CancellationToken, Task> send,
        CancellationToken cancellationToken
    )
    {
        Exception? thrown = await sending
            .EndAsync(
                (state, closing, send),
                static (all, stop) => all.send(all.state, all.closing, stop),
                cancellationToken
            )
            .ConfigureAwait(false);
        return sending.WasConfirmed ? SendOutcome.Confirmed : throw new SendOutcomeUnknownException(thrown);
    }

    private static InvalidOperationException NotFree() =>
        new(
            "A batch for this partition is still open, or another call is running. Send the batch or dispose of it first, and make one call at a time."
        );
}
