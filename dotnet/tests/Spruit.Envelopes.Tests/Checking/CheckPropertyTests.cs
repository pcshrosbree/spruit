using CsCheck;
using Shouldly;
using Spruit.Envelopes.Checking;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>The check beside a second one that keeps a mark for each number.</summary>
public sealed class CheckPropertyTests
{
    private const int Lists = 4_000;
    private const int MostSteps = 40;
    private const int Greatest = 14;

    private static readonly Gen<(long, long)[]> s_noRanges = Gen.Const(Array.Empty<(long, long)>());

    /// <summary>What a statement says of a run: any numbers that ENV-4 allows.</summary>
    private static readonly Gen<Earlier> s_earlier = Gen.Select(
            Gen.Int[1, 5],
            Gen.Int[1, Greatest],
            Gen.Int[0, Greatest]
        )
        .SelectMany(
            (run, last, confirmed) =>
                (confirmed >= last ? s_noRanges : Ranges(confirmed, last)).Select(ranges => new Earlier(
                    run,
                    Math.Min(confirmed, last),
                    last,
                    ranges
                ))
        );

    private static readonly Gen<Step> s_first = Gen.Select(
        Gen.Int[1, 5],
        s_earlier.Array[0, 3],
        Gen.Bool,
        Gen.Int[0, 7],
        (run, named, more, closing) =>
            Step.Ours(run, 1) with
            {
                Named = [.. named.Where(one => one.Run != run).DistinctBy(one => one.Run)],
                More = more && named.Any(one => one.Run != run),
                Closing = closing == 0,
            }
    );

    private static readonly Gen<Step> s_later = Gen.Select(
        Gen.Int[1, 5],
        Gen.Int[2, Greatest],
        Gen.Int[0, Greatest],
        Gen.Int[0, 7],
        (run, number, confirmed, closing) =>
            Step.Ours(run, number, Math.Min(confirmed, number - 1)) with
            {
                Closing = closing == 0,
            }
    );

    private static readonly Gen<Step> s_step = Gen.Frequency(
        (12, s_later),
        (5, s_first),
        (1, Gen.Int[0, Step.Reasons - 1].Select(Step.Failed)),
        (1, Gen.Const(Step.Ordinary)),
        (1, Gen.Const(Step.CloudEvent))
    );

    /// <summary>Uncertain ranges: the number after the confirmed one is in the first, and each other number is or isn't.</summary>
    private static Gen<(long, long)[]> Ranges(int confirmed, int last) =>
        Gen
            .Bool.Array[last - confirmed]
            .Select(isUncertain =>
            {
                isUncertain[0] = true;
                List<(long From, long To)> ranges = [];
                for (int i = 0; i < isUncertain.Length; i++)
                {
                    long number = confirmed + 1 + i;
                    if (isUncertain[i] && i > 0 && isUncertain[i - 1])
                    {
                        ranges[^1] = (ranges[^1].From, number);
                    }
                    else if (isUncertain[i])
                    {
                        ranges.Add((number, number));
                    }
                }
                return ranges.ToArray();
            });

    /// <summary>The check says and remembers what follows from a mark for each single number.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this proves:</b> after each event, the answer, the findings, the counts, the runs that are held and their holes are those of the rules
    /// worked out number by number. The holes are exactly the numbers that haven't arrived, <em>reported up to</em> is never above the highest number,
    /// and the limits hold. No number is in two findings while its run is held, and none that has arrived is in one.
    /// </para>
    /// <para>
    /// <b>Why random inputs matter:</b> the rules meet in ways that nobody lists by hand, such as a statement about a run whose lowest hole was given up
    /// and whose highest number isn't there either.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> up to 40 events, honest or not, of 5 runs with numbers up to 14, any confirmed number and any statement about up to 3 runs. The
    /// check has 1 to 3 holes and 4 or 5 runs.
    /// </para>
    /// </remarks>
    [Fact]
    public void Take_AnyEvents_GivesWhatTheMarksGive() =>
        Gen.Select(s_step.Array[0, MostSteps], Gen.Int[1, 3], Gen.Int[4, 5])
            .Sample(
                (steps, holes, runs) =>
                {
                    PartitionCheck check = new(holes, runs);
                    CheckByMarks marks = new(holes, runs);
                    List<Finding> findings = [];
                    Dictionary<int, HashSet<long>> reported = [];
                    Dictionary<int, HashSet<long>> arrived = [];
                    foreach (Step step in steps)
                    {
                        long forgotten = check.Forgotten;

                        List<string> said = check.Play(step, findings);

                        said.ShouldBe(marks.Play(step), step.ToString());
                        marks.ShouldBeLike(check);
                        NoteOnce(findings, reported, arrived);
                        if (step.Result is "ours")
                        {
                            Of(arrived, step.Run).Add(step.Number);
                        }
                        if (check.Forgotten > forgotten)
                        {
                            HashSet<int> held = [.. check.Held.Select(run => Step.RunOf(run.Name.ToString()))];
                            foreach (int run in Enumerable.Range(1, 5).Where(run => !held.Contains(run)))
                            {
                                Of(reported, run).Clear();
                                Of(arrived, run).Clear();
                            }
                        }
                    }
                },
                iter: Lists
            );

    private static HashSet<long> Of(Dictionary<int, HashSet<long>> numbers, int run) =>
        numbers.TryGetValue(run, out HashSet<long>? found) ? found : numbers[run] = [];

    private static void NoteOnce(
        List<Finding> findings,
        Dictionary<int, HashSet<long>> reported,
        Dictionary<int, HashSet<long>> arrived
    )
    {
        foreach (Finding finding in findings)
        {
            if (finding is not { Run: { } name, Numbers: { } numbers })
            {
                continue;
            }
            int run = Step.RunOf(name.ToString());
            for (long number = numbers.From; number <= numbers.To; number++)
            {
                Of(reported, run).Add(number).ShouldBeTrue($"{run}:{number} is reported twice");
                Of(arrived, run).ShouldNotContain(number);
            }
        }
    }
}
