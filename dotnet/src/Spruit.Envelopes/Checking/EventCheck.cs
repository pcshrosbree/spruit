using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Checking;

/// <summary>What becomes of an event.</summary>
/// <param name="Answer">What its number says.</param>
/// <param name="IsDelivered">Whether the event reaches the program. False only for a repeat: the check has delivered the very same event before.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct Verdict(Answer Answer, bool IsDelivered);

/// <summary>
/// The whole check of one partition, as <c>spec/check.md</c> says: it finds missing and repeated events by their numbers, and leaves an event out only if it
/// has delivered the very same one.
/// </summary>
/// <remarks>
/// <para>
/// A check is for one read. An old one would leave out events that a new read brings again, and the program would never deal with them. Its user sees to it
/// that one call runs at a time.
/// </para>
/// <para>Whenever the check isn't sure, the event is delivered.</para>
/// </remarks>
internal sealed class EventCheck : IDisposable
{
    private readonly DeliveredEvents _delivered;
    private readonly EventHasher _hasher;

    /// <summary>Makes a check with a secret key of its own.</summary>
    /// <exception cref="CryptographicException">The system gives no random bits. Without them, there is no check.</exception>
    internal EventCheck()
        : this(PartitionCheck.MostHoles, PartitionCheck.MostRuns, DeliveredEvents.Most, RandomNumberGenerator.Fill) { }

    /// <summary>For tests: with smaller limits, a few events reach them, and with a known key, the hashes are known.</summary>
    /// <param name="mostHoles">So many holes a run has at most after each event, 1 or more.</param>
    /// <param name="mostRuns">So many runs are held at most after each event, 1 or more.</param>
    /// <param name="mostEvents">So many delivered events are remembered, 1 or more.</param>
    /// <param name="fillWithRandomBits">Gives the secret key, or throws. What it throws comes out unchanged.</param>
    /// <exception cref="CryptographicException">The system's library can't make the hash.</exception>
    internal EventCheck(int mostHoles, int mostRuns, int mostEvents, Action<Span<byte>> fillWithRandomBits)
    {
        Numbers = new PartitionCheck(mostHoles, mostRuns);
        _delivered = new DeliveredEvents(mostEvents);
        _hasher = new EventHasher(fillWithRandomBits);
    }

    /// <summary>What the check knows by the numbers alone, with the counts of that. Only the check gives it events.</summary>
    internal PartitionCheck Numbers { get; }

    /// <summary>How many events were left out.</summary>
    internal long Repeats { get; private set; }

    /// <summary>How many events may have been repeats, and were delivered since the check had nothing to compare.</summary>
    internal long NotCompared { get; private set; }

    /// <summary>How many places of the list were looked at so far, for a test of what an event may cost.</summary>
    internal long Steps => _delivered.Steps;

    /// <summary>
    /// Takes the next event of the partition. No event makes it fail. After an exception from the hash, such as for a lack of memory, the check takes no event
    /// of ours any more. After any other one, it isn't to be used either, since its counts and its numbers may have gone on without the event.
    /// </summary>
    /// <param name="envelope">What the reader of the fields has made of the event.</param>
    /// <param name="content">The same event's parts. They count only if the event is ours.</param>
    /// <param name="sequenceNumber">The event's place in the partition. It goes into the finding of a failed event, and nothing else rests on it.</param>
    /// <param name="findings">
    /// Gets what is to be said before the event, in its order, also if the event itself is left out. What was in it goes. Hand in the same list each time: it
    /// then has the room that it needs.
    /// </param>
    /// <returns>What becomes of the event.</returns>
    /// <exception cref="ObjectDisposedException">The check has been disposed of, or an earlier call has ended with an exception from the hash.</exception>
    internal Verdict Take(in Envelope envelope, in EventContent content, long sequenceNumber, List<Finding> findings)
    {
        Answer answer = Numbers.Take(envelope, sequenceNumber, findings, out int ownFindings);
        bool isDelivered =
            !envelope.TryGetNumbered(out NumberedEvent numbered)
            || Deliver(numbered.Run, numbered.Number, content, answer, findings, ownFindings);
        return new Verdict(answer, isDelivered);
    }

    public void Dispose() => _hasher.Dispose();

    /// <summary>Decides on an event of ours (CHECK-13).</summary>
    /// <returns>Whether it is delivered.</returns>
    /// <exception cref="ObjectDisposedException">The check has been disposed of.</exception>
    private bool Deliver(
        RunName run,
        long number,
        in EventContent content,
        Answer answer,
        List<Finding> findings,
        int ownFindings
    )
    {
        bool hasOther = false;
        if (_hasher.TryHash(run, number, content, out UInt128 hash))
        {
            DeliveredEvent one = new(run, number, hash);
            if (_delivered.Has(one))
            {
                Repeats++;
                return false;
            }
            uint numberHash = _hasher.HashNumber(run, number);
            hasOther = _delivered.HasNumber(one, numberHash);
            if (hasOther)
            {
                Finding twice = new()
                {
                    Kind = FindingKind.NumberUsedTwice,
                    Run = run,
                    Numbers = new NumberRange(number, number),
                };
                findings.Insert(ownFindings, twice);
            }
            // This comes last, so that a lack of memory never leaves an event in the list that the program hasn't got.
            _delivered.Add(one, numberHash);
        }
        if (!hasOther && answer is not Answer.New)
        {
            NotCompared++;
        }
        return true;
    }
}
