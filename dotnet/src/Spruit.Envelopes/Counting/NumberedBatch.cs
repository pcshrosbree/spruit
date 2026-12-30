using System.Security.Cryptography;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes.Counting;

/// <summary>The numbers of the events that go out together. The events themselves are in the program's own batch.</summary>
internal sealed class NumberedBatch : IDisposable
{
    /// <summary>The turn has this mark while an event is being added.</summary>
    private readonly object _adding = new();

    /// <summary>The turn has them as its mark while the batch is being sent, and the batch itself while it is open and no call runs.</summary>
    private readonly NextNumbers _numbers;

    private readonly Turn _turn;

    /// <summary>The call of the send function. It is there before the turn says that the batch is being sent.</summary>
#pragma warning disable CA2213 // The call that sends lets go of it.
    private Sending? _sending;
#pragma warning restore CA2213

    /// <summary>It is written last, when the next batch can begin. Whether this one is still open, the turn alone says.</summary>
    private volatile SendEnd _end;

    internal NumberedBatch(RunMemory memory, Turn turn)
    {
        _numbers = new NextNumbers(memory);
        _turn = turn;
    }

    /// <summary>What has become of the batch. It says so also if the send came out with an exception.</summary>
    internal SendEnd End => _end;

    /// <summary>
    /// Gives an event the next number, and lets the program add it to its own batch. If there is no room, or the event is refused, the next
    /// event gets that number. An exception from the program's function or collections comes out unchanged.
    /// </summary>
    /// <param name="details">What the program says of the event.</param>
    /// <param name="ownProperties">The properties that the program sets on the event itself.</param>
    /// <param name="state">What the function needs, so that it can be static.</param>
    /// <param name="add">
    /// Sets the properties on the event, adds it to the program's batch, and says whether there was room. If it throws, nobody knows whether
    /// the event is in that batch, and this one is over without a send.
    /// </param>
    /// <param name="refusal">Why the event can't get a number, or null if it can.</param>
    /// <returns>Whether the event is in the batch.</returns>
    /// <exception cref="InvalidOperationException">The batch is over, or another call runs.</exception>
    /// <exception cref="ArgumentException">There is no function, an attribute has no value, or a property name is null.</exception>
    /// <exception cref="CryptographicException">The system gives no random bits for a run's name.</exception>
    internal bool TryAdd<TState>(
        in EnvelopeDetails details,
        IEnumerable<KeyValuePair<string, object?>>? ownProperties,
        TState state,
        Func<TState, WrittenEnvelope, bool> add,
        out Refusal? refusal
    )
    {
        ArgumentNullException.ThrowIfNull(add);
        // The program's code runs below, and could put other details in the same place.
        EnvelopeDetails given = details;
        if (!_turn.TryChange(this, _adding))
        {
            throw NotFree();
        }
        bool isAnswerOwed = false;
        try
        {
            refusal = EventRules.Refuse(given, ownProperties);
            if (refusal is not null || !_numbers.HasNext)
            {
                return false;
            }
            WrittenEnvelope envelope = EnvelopeWriter.Write(given, _numbers.Next());
            isAnswerOwed = true;
            bool hasRoom = add(state, envelope);
            isAnswerOwed = false;
            // From the answer to the end of the call, nothing here can fail.
            if (hasRoom)
            {
                _numbers.Note(given.Source);
            }
            return hasRoom;
        }
        finally
        {
            if (isAnswerOwed)
            {
                Finish(SendEnd.NothingSent);
            }
            else
            {
                _turn.Change(this);
            }
        }
    }

    /// <summary>
    /// Sends the batch, once. It sends nothing if there is no event in it. An exception from the send function comes out unchanged. The end is
    /// then not known.
    /// </summary>
    /// <param name="state">What the function needs, so that it can be static.</param>
    /// <param name="send">Sends the program's batch. Its task may end well only when the hub has confirmed all of it. It can try again as often as it likes.</param>
    /// <param name="cancellation">Before the function is called, it ends the batch without a send. After that, only the function looks at it.</param>
    /// <exception cref="ArgumentNullException">There is no function.</exception>
    /// <exception cref="InvalidOperationException">The batch is over, or another call runs.</exception>
    internal Task<SendEnd> SendAsync<TState>(
        TState state,
        Func<TState, CancellationToken, Task> send,
        CancellationToken cancellation
    )
    {
        ArgumentNullException.ThrowIfNull(send);
        // Made here, since nothing may fail between the change of the mark and the call of the function.
#pragma warning disable CA2000 // The call that sends lets go of it. If nothing is sent, there is no end to note.
        Sending sending = new(_ => NoteSent());
#pragma warning restore CA2000
        if (!_turn.TryChange(this, Turn.Short))
        {
            throw NotFree();
        }
        bool isCancelled = cancellation.IsCancellationRequested;
        if (isCancelled || _numbers.Count == 0)
        {
            Finish(SendEnd.NothingSent);
            return EventNumbering.NothingSentAsync(isCancelled, cancellation);
        }
        _sending = sending;
        // From here on, the function counts as called. If another thread ends the batch before its first step, the end is not known either.
        _turn.Change(_numbers);
        return SendOnceAsync(sending, state, send, cancellation);
    }

    /// <summary>
    /// Ends the batch. If it is being sent, and the send function's task hasn't ended well yet, nobody knows from then on whether the hub has its
    /// events. If the batch is over already, nothing happens.
    /// </summary>
    /// <exception cref="InvalidOperationException">An event is being added to the batch.</exception>
    public void Dispose()
    {
        while (_end is SendEnd.None && !TryNoteSent())
        {
            if (_turn.TryChange(this, Turn.Short, out object? found))
            {
                Finish(SendEnd.NothingSent);
            }
            else if (ReferenceEquals(found, _adding))
            {
                throw new InvalidOperationException(
                    "An event is being added to the batch. Dispose of the batch after that."
                );
            }
            else
            {
                // The batch's own send begins or ends just now. That takes a few steps, and none of the program's code.
                Turn.Pause();
            }
        }
    }

    private async Task<SendEnd> SendOnceAsync<TState>(
        Sending sending,
        TState state,
        Func<TState, CancellationToken, Task> send,
        CancellationToken cancellation
    )
    {
        await using (sending.ConfigureAwait(false))
        {
            Task sent = send(state, cancellation);
            // Before this step, nobody else can know that the function has returned. A batch that is ended until then is not known.
            sending.Task = sent;
            await sent.ConfigureAwait(false);
        }
        return _end;
    }

    /// <summary>Notes how the send ended, or waits until the call that ended the batch first has written that down.</summary>
    private void NoteSent()
    {
        if (TryNoteSent())
        {
            return;
        }
        // The batch was ended first, and that counts. The object may be at the next one, or the other thread is just about to say it.
        while (_end is SendEnd.None)
        {
            Turn.Pause();
        }
    }

    /// <summary>Notes how the send ended. Only the first who asks can do that, and nobody if the batch isn't being sent.</summary>
    private bool TryNoteSent()
    {
        if (!_turn.TryChange(_numbers, Turn.Short))
        {
            return false;
        }
        // It is there as long as the batch is being sent.
        bool isConfirmed = _sending!.HasEndedWell;
        _numbers.NoteBatchSent(isConfirmed);
        Finish(isConfirmed ? SendEnd.Confirmed : SendEnd.NotKnown);
        return true;
    }

    /// <summary>The batch is over. Only the call whose mark the turn has may say so.</summary>
    private void Finish(SendEnd end)
    {
        _turn.Change(null);
        _end = end;
    }

    private InvalidOperationException NotFree() =>
        new(
            _end is SendEnd.None
                ? "Another call on the batch is running, or it is being sent. Make one call at a time."
                : "The batch is over. Begin another one."
        );
}
