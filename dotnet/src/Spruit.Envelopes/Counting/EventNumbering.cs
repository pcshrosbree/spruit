using System.Security.Cryptography;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Counting;

/// <summary>Numbers the events that a program sends to one partition (COUNT-1 to COUNT-12). A program keeps one for each partition, for as long as it runs.</summary>
/// <remarks>It does no I/O: the program's own functions add the events and send them.</remarks>
internal sealed class EventNumbering
{
    private readonly RunMemory _memory;
    private readonly Turn _turn = new();

    /// <summary>Begins without knowing of any run.</summary>
    /// <param name="partitionId">The partition to which all batches go.</param>
    /// <exception cref="ArgumentException">There is no partition, or its id is empty.</exception>
    internal EventNumbering(string partitionId)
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

    /// <summary>The partition to which the program has to send each batch.</summary>
    internal string PartitionId { get; }

    /// <summary>Begins a batch. There can be one at a time.</summary>
    /// <exception cref="InvalidOperationException">A batch is open, or another call runs.</exception>
    internal NumberedBatch BeginBatch()
    {
        NumberedBatch batch = new(_memory, _turn);
        return _turn.TryChange(null, batch) ? batch : throw NotFree();
    }

    /// <summary>
    /// Ends the run with a closing event. It sends nothing if no batch was sent since the last one. An exception from the send function comes
    /// out unchanged. The end is then not known.
    /// </summary>
    /// <param name="state">What the function needs, so that it can be static.</param>
    /// <param name="send">Sends the event to <see cref="PartitionId"/>. Its task may end well only when the hub has confirmed the event.</param>
    /// <param name="cancellation">Before the function is called, it stops the call, and nothing has changed. After that, only the function looks at it.</param>
    /// <exception cref="ArgumentNullException">There is no function.</exception>
    /// <exception cref="InvalidOperationException">A batch is open, or another call runs.</exception>
    /// <exception cref="CryptographicException">The system gives no random bits for a run's name.</exception>
    internal Task<SendEnd> EndRunAsync<TState>(
        TState state,
        Func<TState, ClosingEvent, CancellationToken, Task> send,
        CancellationToken cancellation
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
            numbers.NoteClosingSent(sent.HasEndedWell);
            _turn.Change(null);
        });
#pragma warning restore CA2000
        bool goesOut = false;
        if (!_turn.TryChange(null, Turn.Short))
        {
            throw NotFree();
        }
        bool isCancelled = cancellation.IsCancellationRequested;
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
            ? SendClosingAsync(sending, closing, state, send, cancellation)
            : NothingSentAsync(isCancelled, cancellation);
    }

    /// <summary>What a call gives that hasn't called the send function.</summary>
    internal static Task<SendEnd> NothingSentAsync(bool isCancelled, CancellationToken cancellation) =>
        isCancelled ? Task.FromCanceled<SendEnd>(cancellation) : Task.FromResult(SendEnd.NothingSent);

    private static async Task<SendEnd> SendClosingAsync<TState>(
        Sending sending,
        ClosingEvent closing,
        TState state,
        Func<TState, ClosingEvent, CancellationToken, Task> send,
        CancellationToken cancellation
    )
    {
        await using (sending.ConfigureAwait(false))
        {
            Task sent = send(state, closing, cancellation);
            sending.Task = sent;
            await sent.ConfigureAwait(false);
        }
        return SendEnd.Confirmed;
    }

    private static InvalidOperationException NotFree() =>
        new(
            "A batch for this partition is still open, or another call is running. Send the batch or dispose of it first, and make one call at a time."
        );
}
