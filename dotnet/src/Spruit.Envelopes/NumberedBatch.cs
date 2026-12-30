using System.Security.Cryptography;
using Spruit.Envelopes.Counting;
using Spruit.Envelopes.Writing;

namespace Spruit.Envelopes;

/// <summary>
/// The numbers of the events that go out together. The events themselves are in your own batch, one of your client's. Throw both away after the send, and
/// if you don't send them.
/// </summary>
public sealed class NumberedBatch : IDisposable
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
    /// Gives an event the next number, and lets you add it to your own batch. If there is no room, or the event is refused, the next event gets that
    /// number. An exception from your own collections comes out unchanged, and the batch goes on.
    /// </summary>
    /// <typeparam name="TState">The type of what the function needs.</typeparam>
    /// <param name="details">What you say of the event. Its attributes are copied before Spruit looks at them.</param>
    /// <param name="ownProperties">The properties that you set on the event yourself, or null. They can't have the name of one that Spruit sets.</param>
    /// <param name="state">What the function needs, so that it can be static.</param>
    /// <param name="add">
    /// Sets the properties on the event, adds it to your batch, and says whether there was room. If it throws, its exception comes out unchanged. Nobody
    /// knows then whether the event is in your batch, so this batch is over, and nothing of it went out.
    /// </param>
    /// <returns>
    /// Whether the event is in the batch. If not, discard any event your add function prepared. It may carry a number that another event gets. Make a
    /// fresh one for the next batch. If your batch was empty, the event is too large for any.
    /// </returns>
    /// <exception cref="EnvelopeRefusedException">The event can't get a number. The batch goes on without it.</exception>
    /// <exception cref="InvalidOperationException">The batch is over, or another call runs.</exception>
    /// <exception cref="ArgumentException">There is no function, an attribute has no value, or a name is null or there twice.</exception>
    /// <exception cref="CryptographicException">The system gives no random bits for a run's name.</exception>
    public bool TryAdd<TState>(
        EnvelopeDetails details,
        IEnumerable<KeyValuePair<string, object?>>? ownProperties,
        TState state,
        EnvelopeTaker<TState> add
    )
    {
        ArgumentNullException.ThrowIfNull(add);
        if (!_turn.TryChange(this, _adding))
        {
            throw NotFree();
        }
        bool isAnswerOwed = false;
        try
        {
            if (details.Attributes is not null)
            {
                // What is looked at now has to be what is written later, and the program can change its own dictionary in between.
                details = details with { Attributes = CopyOf(details.Attributes) };
            }
            if (EventRules.Refuse(details, ownProperties) is { } refusal)
            {
                throw new EnvelopeRefusedException(refusal.Reason, refusal.Name);
            }
            if (!_numbers.HasNext)
            {
                return false;
            }
            WrittenEnvelope envelope = EnvelopeWriter.Write(details, _numbers.Next());
            isAnswerOwed = true;
            bool hasRoom = add(state, envelope);
            isAnswerOwed = false;
            // From the answer to the end of the call, nothing here can fail.
            if (hasRoom)
            {
                _numbers.Note(details.Source);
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

    /// <summary>Sends the batch, once. After that it is over, whatever comes out.</summary>
    /// <typeparam name="TState">The type of what the function needs.</typeparam>
    /// <param name="state">What the function needs, so that it can be static.</param>
    /// <param name="send">
    /// Sends your batch to the partition. It isn't called if there is no event in the batch. Its task may end well only when the hub has confirmed all of
    /// it. It can try again with the same batch as often as you like.
    /// </param>
    /// <param name="cancellationToken">
    /// Before your function is called, it ends the batch without a send. After that, only your function looks at it.
    /// </param>
    /// <returns>What has become of the events. Wait for it before you dispose of the batch.</returns>
    /// <exception cref="ArgumentNullException">There is no function.</exception>
    /// <exception cref="InvalidOperationException">The batch is over, or another call runs.</exception>
    /// <exception cref="OperationCanceledException">It was cancelled before your function was called. Nothing went out.</exception>
    /// <exception cref="SendOutcomeUnknownException">
    /// Your function was called, and didn't end well, or the batch was disposed of before that. Take every other exception for this one too.
    /// </exception>
    public Task<SendOutcome> SendAsync<TState>(
        TState state,
        Func<TState, CancellationToken, Task> send,
        CancellationToken cancellationToken = default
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
        bool isCancelled = cancellationToken.IsCancellationRequested;
        if (isCancelled || _numbers.Count == 0)
        {
            Finish(SendEnd.NothingSent);
            return EventNumbering.NothingSentAsync(isCancelled, cancellationToken);
        }
        _sending = sending;
        // From here on, the function counts as called. If another thread ends the batch before its first step, the end is not known either.
        _turn.Change(_numbers);
        return SendOnceAsync(sending, state, send, cancellationToken);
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
#pragma warning disable CA1065 // It would come from within the function that adds the event. To end the batch there would lose that event (COUNT-12).
                throw new InvalidOperationException(
                    "An event is being added to the batch. Dispose of the batch after that."
                );
#pragma warning restore CA1065
            }
            else
            {
                // The batch's own send begins or ends just now. That takes a few steps, and none of the program's code.
                Turn.Pause();
            }
        }
    }

    /// <exception cref="ArgumentException">Two attributes have one name, or a name is null. The message doesn't show it.</exception>
    private static Dictionary<string, string> CopyOf(IReadOnlyDictionary<string, string> attributes)
    {
        Dictionary<string, string> copy = new(attributes.Count, StringComparer.Ordinal);
        foreach ((string name, string value) in attributes)
        {
            // The program's own dictionary can tell names apart that have the same text.
            if (!copy.TryAdd(name, value))
            {
                throw new ArgumentException("Two attributes have the same name.", nameof(attributes));
            }
        }
        return copy;
    }

    /// <exception cref="SendOutcomeUnknownException">Nobody knows whether the hub has the events.</exception>
    private async Task<SendOutcome> SendOnceAsync<TState>(
        Sending sending,
        TState state,
        Func<TState, CancellationToken, Task> send,
        CancellationToken cancellationToken
    )
    {
        Exception? thrown = await sending.EndAsync(state, send, cancellationToken).ConfigureAwait(false);
        return _end is SendEnd.Confirmed ? SendOutcome.Confirmed : throw new SendOutcomeUnknownException(thrown);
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
