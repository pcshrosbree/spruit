using Spruit.EventHubs.Live;

namespace Spruit.EventHubs.Questions;

/// <summary>
/// A question to the hub that belongs to a read, and not to one wait of its caller. If the caller gives the wait up, the question goes on, and the next call waits for the
/// same one. For one caller at a time.
/// </summary>
/// <param name="hub">Asks the hub.</param>
/// <param name="question">What to ask.</param>
/// <param name="limit">So long the hub has for each answer (decision 0067). It counts from the beginning of the question.</param>
/// <param name="clock">The clock.</param>
#pragma warning disable CA1001 // Close lets go of what it holds.
internal sealed class LastingQuestion(IHubQuestion hub, RangeQuestion question, TimeSpan limit, TimeProvider clock)
#pragma warning restore CA1001
{
    private Task<RangeReply>? _asking;
#pragma warning disable IDISP006 // As above.
    private LimitedTime? _time;
#pragma warning restore IDISP006

    /// <summary>A question has begun, and nobody has taken its reply yet. The reply can be there.</summary>
    public bool IsUnderWay => _asking is not null;

    /// <summary>Asks, or goes on to wait for the question that is under way. After its answer, the next call asks anew.</summary>
    /// <param name="stop">Fires when the caller waits no longer.</param>
    /// <returns>
    /// What came of it. <see cref="QuestionFailure.GivenUp"/> says that the time for the answer is over. Null if the caller gave the wait up.
    /// </returns>
    /// <exception cref="OutOfMemoryException">There was not enough memory. The caller has to close this then.</exception>
    public async ValueTask<RangeReply?> AskAsync(CancellationToken stop)
    {
        Task<RangeReply> asking = _asking ??= BeginAsync();
        if (!await LastingReceiver.HasComeAsync(asking, stop).ConfigureAwait(false))
        {
            return null;
        }
        RangeReply reply = await asking.ConfigureAwait(false);
        _asking = null;
        _time?.Dispose();
        _time = null;
        return reply;
    }

    private Task<RangeReply> BeginAsync()
    {
#pragma warning disable IDISP003 // The one before was let go of with its question.
        _time = new LimitedTime(limit, clock, CancellationToken.None);
#pragma warning restore IDISP003
        return hub.AskAsync(question, _time.Token);
    }

    /// <summary>Ends the question that is under way, if there is one. Whoever let it go hears what came of it all the same.</summary>
    /// <param name="hears">
    /// Is told so on any thread. It may throw nothing and make no object: nobody would catch a lack of memory there, and that would end the program.
    /// </param>
    /// <exception cref="OutOfMemoryException">There was not enough memory to have it told.</exception>
    public void LetGo(Action<RangeReply> hears)
    {
        if (_asking is { } left)
        {
            TellOnceThere(left, hears);
        }
        Close();
    }

    /// <summary>Ends the question that is under way, if there is one. Nobody hears of it any more. To do it twice does no harm.</summary>
    public void Close()
    {
        _asking = null; // The task does not fail, so nobody has to look at it.
        _time?.GiveUp();
#pragma warning disable IDISP003 // It has just been let go of.
        _time = null;
#pragma warning restore IDISP003
    }

    private static void TellOnceThere(Task<RangeReply> left, Action<RangeReply> hears) =>
        left.ConfigureAwait(false)
            .GetAwaiter()
            .UnsafeOnCompleted(() =>
            {
                if (left.IsCompletedSuccessfully)
                {
#pragma warning disable VSTHRD002, Ex0100 // It is there already, so nobody waits, and this throws nothing.
                    hears(left.Result);
#pragma warning restore VSTHRD002, Ex0100
                }
            });
}
