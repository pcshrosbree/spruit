using CsCheck;
using Shouldly;
using Spruit.Envelopes.Checking;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>The check beside a plain history of what it let through, compared part by part and without a hash.</summary>
public sealed class EventCheckPropertyTests
{
    /// <summary>A few contents, so that the same one often comes again, and others that are drawn anew.</summary>
    private static readonly Gen<EventParts> s_parts = Gen.Frequency(
        (4, Gen.Int[0, 2].Select(EventParts.WithBody)),
        (1, EventParts.Any)
    );

    private static readonly Gen<DroppedValues> s_dropped = Gen.Frequency(
        (10, Gen.Const(DroppedValues.None)),
        (1, Gen.Const(DroppedValues.Some)),
        (1, Gen.Const(DroppedValues.NotKnown))
    );

    private static readonly Gen<Step> s_step = Gen.Select(
        Gen.Int[1, 3],
        Gen.Int[1, 4],
        Gen.Int[0, 3],
        Gen.Int[0, 9],
        (run, number, confirmed, other) =>
            other switch
            {
                0 => Step.Failed(confirmed),
                1 => Step.Ordinary,
                _ => Step.Ours(run, number, Math.Min(confirmed, number - 1)) with
                {
                    Named = other < 5 && number == 1 ? [new Earlier(4 + (other % 2), 0, 3, (1, 3))] : [],
                    More = other < 4 && number == 1,
                },
            }
    );

    /// <summary>An event is left out exactly if the same one is among the latest that were let through.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this proves:</b> each event that is left out equals, part by part, one that was let through before and is still among the latest ones. Each
    /// event that can be compared and is delivered has no such one. The finding on two events with one number comes exactly if the history has another
    /// event with that number, and stands between the findings on earlier runs and those on the event's own. The counts fit. All else that the check says is
    /// what the numbers alone say, also of an event that is left out.
    /// </para>
    /// <para>
    /// <b>Why random inputs matter:</b> the oldest event goes out of two tables, whose places are used again, in every order in which events can share a
    /// number or a place.
    /// </para>
    /// <para>
    /// <b>Parameters:</b> up to 60 events of 3 runs with numbers up to 4, room for 1 to 20 events, 1 to 3 holes and 1 to 5 runs, and a new key each time.
    /// </para>
    /// </remarks>
    [Fact]
    public void Take_AnyEvents_LeavesOutWhatTheHistoryHas() =>
        Gen.Select(
                Gen.Select(s_step, s_parts, s_dropped).Array[0, 60],
                Gen.Int[1, 20],
                Gen.Int[1, 3],
                Gen.Int[1, 5],
                Gen.Byte
            )
            .Sample(
                (events, room, holes, runs, key) =>
                {
                    using EventCheck check = new(holes, runs, room, bytes => bytes.Fill(key));
                    PartitionCheck numbers = new(holes, runs);
                    List<(int Run, long Number, EventParts Parts)> history = [];
                    List<Finding> findings = [];
                    List<Finding> byNumbers = [];
                    long repeats = 0;
                    long notCompared = 0;
                    foreach ((Step step, EventParts drawn, DroppedValues dropped) in events)
                    {
                        EventParts parts = drawn with { Dropped = dropped };
                        bool isOurs = step.Result is "ours";
                        bool isComparable = isOurs && dropped is DroppedValues.None;
                        List<(int Run, long Number, EventParts Parts)> withNumber = history.FindAll(one =>
                            one.Run == step.Run && one.Number == step.Number
                        );
                        bool isRepeat = isComparable && withNumber.Exists(one => one.Parts.IsSameAs(parts));
                        bool isUsedTwice = isComparable && !isRepeat && withNumber.Count > 0;
                        Envelope envelope = step.Read();
                        Answer answer = numbers.Take(envelope, 0, byNumbers);

                        Verdict verdict = check.Take(envelope, parts.Content, 0, findings);

                        verdict.IsDelivered.ShouldBe(!isRepeat, step.ToString());
                        int place = findings.FindIndex(one => one.Kind is FindingKind.NumberUsedTwice);
                        (place >= 0).ShouldBe(isUsedTwice, step.ToString());
                        if (isUsedTwice)
                        {
                            Said.Text(findings[place])
                                .ShouldBe(Said.Text("number-used-twice", step.Run, step.Number, step.Number));
                            findings.RemoveAt(place);
                            findings.Count(one => !IsOnOwnRun(one, step)).ShouldBe(place);
                            findings.FindLastIndex(one => !IsOnOwnRun(one, step)).ShouldBe(place - 1);
                        }
                        verdict.Answer.ShouldBe(answer);
                        findings.ShouldBe(byNumbers);

                        repeats += isRepeat ? 1 : 0;
                        notCompared += isOurs && !isRepeat && !isUsedTwice && verdict.Answer is not Answer.New ? 1 : 0;
                        if (isComparable && !isRepeat)
                        {
                            history.Add((step.Run, step.Number, parts));
                            history.RemoveRange(0, Math.Max(0, history.Count - room));
                        }
                    }
                    check.Repeats.ShouldBe(repeats);
                    check.NotCompared.ShouldBe(notCompared);
                },
                iter: 5_000
            );

    /// <summary>A statement never names the event's own run, but "there were more runs" does.</summary>
    private static bool IsOnOwnRun(Finding finding, Step step) =>
        finding.Kind is not FindingKind.MoreRuns && Step.RunOf(finding.Run.ToString() ?? "") == step.Run;
}
