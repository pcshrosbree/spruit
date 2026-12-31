using System.Globalization;
using CsCheck;
using Shouldly;
using Spruit.Envelopes.Checking;
using Spruit.Envelopes.Tests.Counting;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>The check behind the package's own counting.</summary>
public sealed class HonestSenderTests
{
    private const int Lists = 1_500;
    private const int MostBatches = 25;

    /// <summary>What becomes of the send of a batch.</summary>
    private enum Send
    {
        Confirmed,
        NotKnownAndStored,
        NotKnownAndNotStored,
        ClosesTheRun,
    }

    /// <summary>What becomes of a stored event before a reader gets it.</summary>
    private enum Way
    {
        Arrives,
        IsLost,
        ComesTwice,
        ComesLate,
    }

    /// <summary>An event that the hub had, with what the sender learned of it.</summary>
    private sealed record Stored(Sent Event, bool IsConfirmed)
    {
        internal string Run { get; } = Event["spruitrun"].ShouldNotBeNull();

        internal long Number { get; } = Parse(Event["spruitnumber"].ShouldNotBeNull());
    }

    /// <summary>Losses are reported once, and nothing that arrived is called missing.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this proves:</b> if an event arrives that covers a number, by its confirmed number or by its statement, and that number hasn't arrived, it is in
    /// exactly one finding. Only a number that the hub had confirmed is called missing, and only one of a send without an answer is given up.
    /// </para>
    /// <para>
    /// <b>Why random inputs matter:</b> the events come from the counting itself, so its statements and confirmed numbers are tested against the check in any
    /// order of sends that end well, end as not known and close a run.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> up to 25 batches of 1 to 3 events, how each send ends, and for each event whether it arrives, is lost, comes twice, or comes behind up
    /// to 8 later ones.
    /// </para>
    /// </remarks>
    [Fact]
    public Task Take_EventsOfAnHonestSender_ReportsEachLossOnce() =>
        Gen.Select(
                Gen.Select(
                    Gen.Int[1, 3],
                    Gen.Frequency(
                        (6, Gen.Const(Send.Confirmed)),
                        (1, Gen.Const(Send.NotKnownAndStored)),
                        (1, Gen.Const(Send.NotKnownAndNotStored)),
                        (1, Gen.Const(Send.ClosesTheRun))
                    )
                ).Array[1, MostBatches],
                Gen.Select(
                    Gen.Frequency(
                        (6, Gen.Const(Way.Arrives)),
                        (1, Gen.Const(Way.IsLost)),
                        (1, Gen.Const(Way.ComesTwice)),
                        (1, Gen.Const(Way.ComesLate))
                    ),
                    Gen.Int[1, 8]
                ).Array[3 * MostBatches]
            )
            .SampleAsync(
                async (batches, ways) =>
                {
                    List<Stored> all = [];
                    List<Stored> stored = await SendAsync(batches, all);
                    Check(all, Deliver(stored, ways));
                },
                iter: Lists
            );

    private static long Parse(string number) => long.Parse(number, CultureInfo.InvariantCulture);

    /// <summary>Sends the batches through the package's counting, and gives the events that the hub then has.</summary>
    private static async Task<List<Stored>> SendAsync((int Events, Send Send)[] batches, List<Stored> all)
    {
        EventNumbering numbering = new("3");
        List<Stored> stored = [];
        foreach ((int events, Send send) in batches)
        {
            if (send is Send.ClosesTheRun)
            {
                if (await numbering.CloseAsync() is { } closing)
                {
                    all.Add(new Stored(closing, true));
                    stored.Add(all[^1]);
                }
                continue;
            }
            using NumberedBatch batch = numbering.BeginBatch();
            Sent[] sent = [.. Enumerable.Range(0, events).Select(_ => batch.Add())];
            bool isConfirmed = send is Send.Confirmed;
            await batch
                .SendAsync(isConfirmed ? Task.CompletedTask : Task.FromException(new ProgramException()))
                .ToldAsync();
            Stored[] made = [.. sent.Select(one => new Stored(one, isConfirmed))];
            all.AddRange(made);
            if (send is not Send.NotKnownAndNotStored)
            {
                stored.AddRange(made);
            }
        }
        return stored;
    }

    private static List<Stored> Deliver(List<Stored> stored, (Way Way, int Later)[] ways)
    {
        List<(int Place, Stored Event)> delivered = [];
        for (int i = 0; i < stored.Count; i++)
        {
            (Way way, int later) = ways[i % ways.Length];
            if (way is Way.Arrives or Way.ComesTwice)
            {
                delivered.Add((i, stored[i]));
            }
            if (way is Way.ComesTwice or Way.ComesLate)
            {
                delivered.Add((i + later, stored[i]));
            }
        }
        return [.. delivered.OrderBy(one => one.Place).Select(one => one.Event)];
    }

    private static void Check(List<Stored> all, List<Stored> delivered)
    {
        Dictionary<(string Run, long Number), Stored> known = all.ToDictionary(one => (one.Run, one.Number));
        HashSet<(string, long)> arrived = [];
        HashSet<(string, long)> reported = [];
        Dictionary<string, long> coveredUpTo = new(StringComparer.Ordinal);
        PartitionCheck check = new();
        List<Finding> findings = [];
        foreach (Stored one in delivered)
        {
            Answer answer = check.Take(one.Event.Read(), 0, findings);

            foreach (Finding finding in findings)
            {
                Note(finding, known, arrived, reported);
            }
            bool isNew = arrived.Add((one.Run, one.Number));
            answer.ShouldBeOneOf(isNew ? Answer.New : Answer.CameBefore, Answer.CannotTell);
            foreach ((string run, long upTo) in Covers(one))
            {
                coveredUpTo[run] = Math.Max(upTo, coveredUpTo.GetValueOrDefault(run));
            }
            foreach ((string run, long upTo) in coveredUpTo)
            {
                for (long number = 1; number <= upTo; number++)
                {
                    (arrived.Contains((run, number)) || reported.Contains((run, number))).ShouldBeTrue(
                        $"{run}:{number} neither arrived nor was reported"
                    );
                }
            }
        }
        check.Failed.ShouldBe(0);
        check.Forgotten.ShouldBe(0);
    }

    private static void Note(
        Finding finding,
        Dictionary<(string, long), Stored> known,
        HashSet<(string, long)> arrived,
        HashSet<(string, long)> reported
    )
    {
        if (finding is not { Run: { } name, Numbers: { } numbers })
        {
            finding.Kind.ShouldBe(FindingKind.MoreRuns);
            return;
        }
        for (long number = numbers.From; number <= numbers.To; number++)
        {
            (string, long) one = (name.ToString(), number);
            arrived.ShouldNotContain(one);
            reported.Add(one).ShouldBeTrue("it is reported twice");
            if (finding.Kind is not FindingKind.NotChecked)
            {
                known[one].IsConfirmed.ShouldBe(finding.Kind is FindingKind.Missing);
            }
        }
    }

    /// <summary>Up to where the event says something of its own run and of others.</summary>
    private static IEnumerable<(string Run, long UpTo)> Covers(Stored one)
    {
        yield return (one.Run, Parse(one.Event["spruitconfirmed"].ShouldNotBeNull()));
        foreach (string part in (one.Event["spruitended"] ?? "").Split(';').Skip(1))
        {
            string[] entries = part.Split(',');
            yield return (entries[0], Parse(entries[2]));
        }
    }
}
