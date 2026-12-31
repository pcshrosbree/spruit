using Shouldly;
using Spruit.Envelopes.Checking;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>
/// The rules of the check worked out in another way than in the library: with marks for each single number, and with a list of the runs in the order of
/// their last events. It is only for small numbers.
/// </summary>
internal sealed class CheckByMarks(int mostHoles, int mostRuns)
{
    /// <summary>One more than the greatest number that a test may use here.</summary>
    private const int Numbers = 200;

    /// <summary>The run whose last event lies furthest back stands first.</summary>
    private readonly List<Marks> _runs = [];

    private readonly Dictionary<string, long> _counts = new(StringComparer.Ordinal);

    private bool _hasFailed;

    internal long Count(string what) => _counts.GetValueOrDefault(what);

    /// <summary>Takes an event, and gives the findings and then the answer.</summary>
    internal List<string> Play(Step step)
    {
        if (!string.Equals(step.Result, "ours", StringComparison.Ordinal))
        {
            Add(step.Result);
            _hasFailed |= step.Result is "failed";
            return step.Result is "failed" ? ["failed", "none"] : ["none"];
        }
        List<string> said = [];
        if (Find(step.Run) is not { HasNumberOne: true })
        {
            if (step.More)
            {
                said.Add($"more-runs {step.Run}");
            }
            foreach (Earlier one in step.Named)
            {
                TakeNamed(one, said);
            }
        }
        string answer = TakeOwn(step, said);
        Add(answer);
        said.Add(answer);
        while (_runs.Count > mostRuns)
        {
            Marks[] others = [.. _runs.Where(run => run.Run != step.Run)];
            _runs.Remove(others.FirstOrDefault(run => run.IsClosed) ?? others[0]);
            Add("forgotten");
        }
        return said;
    }

    /// <summary>Compares everything that the two remember and have counted.</summary>
    internal void ShouldBeLike(PartitionCheck check)
    {
        check.Held.Count().ShouldBe(_runs.Count);
        check.Held.Count().ShouldBeLessThanOrEqualTo(mostRuns);
        HeldRun[] held = [.. check.Held.OrderBy(run => run.LastEvent)];
        foreach ((HeldRun run, Marks marks) in held.Zip(_runs))
        {
            Step.RunOf(run.Name.ToString()).ShouldBe(marks.Run);
            (run.First, run.Highest).ShouldBe((marks.First, marks.Highest));
            (run.HasNumberOne, run.IsClosed).ShouldBe((marks.HasNumberOne, marks.IsClosed));
            run.ReportedUpTo.ShouldBeLessThanOrEqualTo(run.Highest);
            run.Holes.Length.ShouldBeLessThanOrEqualTo(mostHoles);
            run.Holes.ToArray().ShouldBe(marks.Holes());
            foreach (int number in marks.NotArrived())
            {
                marks.IsReported[number].ShouldBe(number <= run.ReportedUpTo);
            }
        }
        (check.Ordinary, check.OtherCloudEvents, check.Failed).ShouldBe(
            (Count("ordinary"), Count("cloud-event"), Count("failed"))
        );
        (check.New, check.CameBefore, check.CannotTell, check.Forgotten).ShouldBe(
            (Count("new"), Count("came-before"), Count("cannot-tell"), Count("forgotten"))
        );
    }

    private void Add(string what) => _counts[what] = Count(what) + 1;

    private Marks? Find(int run) => _runs.Find(one => one.Run == run);

    private void TakeNamed(Earlier one, List<string> said)
    {
        SortedDictionary<int, string> found = [];
        if (Find(one.Run) is not { } run)
        {
            run = TakeIn(one.Run, (int)one.Last, found);
        }
        else
        {
            run.Highest = Math.Max(run.Highest, (int)one.Last);
            foreach (int number in run.NotArrived().Where(number => number <= one.Last && !run.IsReported[number]))
            {
                bool isUncertain = one.Unknown.Any(range => number >= range.From && number <= range.To);
                found.Add(number, isUncertain ? "given-up" : "missing");
                run.IsReported[number] = true;
            }
            GiveUp(run, found);
        }
        IsLast(run);
        Say(run.Run, found, said);
    }

    private string TakeOwn(Step step, List<string> said)
    {
        SortedDictionary<int, string> found = [];
        int number = (int)step.Number;
        Marks run = Find(step.Run) ?? TakeIn(step.Run, number - 1, found);
        IsLast(run);
        string answer =
            number < run.First ? "cannot-tell"
            : run.HasArrived[number] ? "came-before"
            : "new";
        run.Highest = Math.Max(run.Highest, number);
        run.HasArrived[number] = true;
        run.HasNumberOne |= number == 1;
        run.IsClosed |= step.Closing;
        foreach (int one in run.NotArrived().Where(one => one <= step.Confirmed && !run.IsReported[one]))
        {
            found.Add(one, "missing");
            run.IsReported[one] = true;
        }
        GiveUp(run, found);
        Say(run.Run, found, said);
        return answer;
    }

    private Marks TakeIn(int run, int highest, SortedDictionary<int, string> found)
    {
        Marks marks = new(run) { Highest = highest };
        for (int number = 1; number <= highest; number++)
        {
            found.Add(number, "not-checked");
            marks.IsReported[number] = true;
        }
        _runs.Add(marks);
        return marks;
    }

    private void IsLast(Marks run)
    {
        _runs.Remove(run);
        _runs.Add(run);
    }

    private void GiveUp(Marks run, SortedDictionary<int, string> found)
    {
        while (run.Holes() is { } holes && holes.Count > mostHoles)
        {
            for (int number = (int)holes[0].From; number <= holes[0].To; number++)
            {
                if (!run.IsReported[number])
                {
                    found.Add(number, "not-checked");
                }
            }
            run.First = (int)holes[0].To + 1;
        }
    }

    private void Say(int run, SortedDictionary<int, string> found, List<string> said)
    {
        foreach (string kind in (string[])["missing", "given-up", "not-checked"])
        {
            // Within a run, the lowest number comes first, whatever its kind. So the kinds are put in order below.
            foreach (
                NumberRange range in InRows(
                    found.Where(one => string.Equals(one.Value, kind, StringComparison.Ordinal)).Select(one => one.Key)
                )
            )
            {
                found[(int)range.From] =
                    Said.Text(kind, run, range.From, range.To) + (_hasFailed && kind is "missing" ? " or-failed" : "");
                for (int number = (int)range.From + 1; number <= range.To; number++)
                {
                    found.Remove(number);
                }
            }
        }
        said.AddRange(found.Values);
    }

    /// <summary>Puts numbers that follow each other into one range.</summary>
    private static List<NumberRange> InRows(IEnumerable<int> numbers)
    {
        List<NumberRange> rows = [];
        foreach (int number in numbers)
        {
            if (rows.Count > 0 && rows[^1].To == number - 1)
            {
                rows[^1] = rows[^1] with { To = number };
            }
            else
            {
                rows.Add(new NumberRange(number, number));
            }
        }
        return rows;
    }

    private sealed class Marks(int run)
    {
        internal int Run => run;

        internal bool[] HasArrived { get; } = new bool[Numbers];

        internal bool[] IsReported { get; } = new bool[Numbers];

        internal int First { get; set; } = 1;

        internal int Highest { get; set; }

        internal bool HasNumberOne { get; set; }

        internal bool IsClosed { get; set; }

        internal List<int> NotArrived() =>
            [.. Enumerable.Range(First, Highest - First + 1).Where(number => !HasArrived[number])];

        internal List<NumberRange> Holes() => InRows(NotArrived());
    }
}
