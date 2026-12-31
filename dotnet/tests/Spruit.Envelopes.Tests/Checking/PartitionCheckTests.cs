using Shouldly;
using Spruit.Envelopes.Checking;
using Spruit.Envelopes.Reading;
using Xunit;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>What the shared lists don't show: the bounds, the reasons, an event that breaks the format, and what an event keeps for the check.</summary>
public sealed class PartitionCheckTests
{
    private const long Max = long.MaxValue;

    private readonly PartitionCheck _check = new();

    [Theory]
    [InlineData(EnvelopeFailure.TwoPrefixes)]
    [InlineData(EnvelopeFailure.MissingField)]
    [InlineData(EnvelopeFailure.NotText)]
    [InlineData(EnvelopeFailure.UnknownVersion)]
    [InlineData(EnvelopeFailure.WrongCheckValue)]
    [InlineData(EnvelopeFailure.WrongForm)]
    public void Take_FailedEvent_GivesItsPlaceAndItsReason(EnvelopeFailure reason)
    {
        List<Finding> findings = [];

        Answer answer = _check.Take(Step.Failed((int)reason).Read(), 42, findings);

        answer.ShouldBe(Answer.None);
        findings.ShouldBe([
            new Finding
            {
                Kind = FindingKind.Failed,
                SequenceNumber = 42,
                Reason = reason,
            },
        ]);
    }

    /// <summary>What an earlier event brought is not said again.</summary>
    [Fact]
    public void Take_ListWithEarlierFindings_EmptiesIt()
    {
        List<Finding> findings = [];
        _check.Take(Step.Failed(0).Read(), 42, findings);

        _check.Take(Step.Ordinary.Read(), 43, findings);

        findings.ShouldBeEmpty();
    }

    /// <summary>ENV-1: the confirmed number is lower than the event's own. The check value fits here, so that rule alone is broken.</summary>
    [Fact]
    public void Take_ConfirmedNumberNotLowerThanTheOwn_FailsAndMovesNothing()
    {
        _check.Play(Step.Ours(1, 1));
        _check.Play(Step.Ours(1, 3));

        _check.Play(Step.Ours(1, 7, 6) with { Named = [] });
        SortedDictionary<string, string> fields = Properties.Fields(9);
        fields["spruitrun"] = Step.Name(1);
        fields["spruitconfirmed"] = Properties.Padded(9);
        List<Finding> findings = [];
        _check.Take(Properties.Of(fields).Read(), 0, findings);

        findings.ShouldHaveSingleItem().Reason.ShouldBe(EnvelopeFailure.WrongForm);
        HeldRun run = _check.Held.ShouldHaveSingleItem();
        (run.First, run.Highest, run.ReportedUpTo).ShouldBe((1, 7, 6));
        _check.Play(Step.Ours(1, 9, 6)).ShouldBe(["new"]);
    }

    [Fact]
    public void Take_UpToTheGreatestNumber_StaysRight()
    {
        _check.Play(Step.Ours(1, 1));

        _check
            .Play(Step.Ours(2, 1) with { Named = [new Earlier(1, 3, Max, (4, 4), (6, Max))] })
            .ShouldBe(["missing 1:2-3", "given-up 1:4-4", "missing 1:5-5", $"given-up 1:6-{Max}", "new"]);
        _check.Play(Step.Ours(1, Max, Max - 1)).ShouldBe(["new"]);
        _check.Play(Step.Ours(1, Max - 1, Max - 2)).ShouldBe(["new"]);
        _check.Play(Step.Ours(1, Max, Max - 1)).ShouldBe(["came-before"]);
        _check.Play(Step.Ours(3, Max, Max - 1)).ShouldBe([$"not-checked 3:1-{Max - 1}", "new"]);
        _check.Held.First().Holes.ToArray().ShouldBe([new NumberRange(2, Max - 2)]);
    }

    /// <summary>The last number of a statement can be the greatest one, and a hole then ends there.</summary>
    [Fact]
    public void Take_MissingUpToTheGreatestNumber_EndsThere()
    {
        _check.Play(Step.Ours(1, 1));

        _check
            .Play(Step.Ours(2, 1) with { Named = [new Earlier(1, Max, Max)] })
            .ShouldBe([$"missing 1:2-{Max}", "new"]);
    }

    /// <summary>The most that one event can bring: 8 held runs with 16 holes each, and 16 uncertain ranges, each within a hole.</summary>
    [Fact]
    public void Take_StatementThatTouchesTheMost_StaysBelow500Findings()
    {
        const int Pieces = (3 * 16) + 1;
        CheckByMarks marks = new(PartitionCheck.MostHoles, PartitionCheck.MostRuns);
        for (int run = 1; run <= PartitionCheck.MostRuns; run++)
        {
            for (int number = 1; number <= 65; number += 4)
            {
                Both(marks, Step.Ours(run, number));
            }
        }
        (long, long)[] uncertain = [.. Enumerable.Range(0, 16).Select(i => (3L + (4 * i), 3L + (4 * i)))];
        Step most = Step.Ours(200, 1) with
        {
            More = true,
            Named = [.. Enumerable.Range(1, 8).Select(run => new Earlier(run, 2, 67, uncertain))],
        };

        List<string> said = Both(marks, most);

        // The answer is one, and that there were more runs is another.
        said.Count.ShouldBe((8 * Pieces) + 2);
        said.Count.ShouldBeLessThan(500);
        _check.Held.Count().ShouldBe(PartitionCheck.MostRuns);
    }

    /// <summary>Each event brings 9 runs that nobody has seen, so honest runs are forgotten, and come back as not checked.</summary>
    [Fact]
    public void Take_FloodOfMadeUpRuns_KeepsTheLimits()
    {
        CheckByMarks marks = new(PartitionCheck.MostHoles, PartitionCheck.MostRuns);
        int next = 10;
        for (int round = 1; round <= 60; round++)
        {
            Both(marks, Step.Ours(1, 3 * round, (3 * round) - 1));
            Both(marks, Step.Ours(2, round) with { Closing = round % 7 == 0 });
            for (int i = 0; i < round % 15; i++)
            {
                Earlier[] named = [.. Enumerable.Range(next, 8).Select(run => new Earlier(run, 0, 5, (1, 5)))];
                Both(marks, Step.Ours(next + 8, 1) with { Named = named });
                next += 9;
            }
        }
        _check.Forgotten.ShouldBeGreaterThan(3_000);
        _check.Held.Count().ShouldBe(PartitionCheck.MostRuns);
    }

    /// <summary>The event's own run stays even if it is the only closed one. The one whose event lies furthest back goes instead.</summary>
    [Fact]
    public void Take_ClosingEventOfOneRunTooMany_ForgetsAnother()
    {
        PartitionCheck check = new(mostHoles: 1, mostRuns: 2);
        check.Play(Step.Ours(1, 1));
        check.Play(Step.Ours(2, 1));

        check.Play(Step.Ours(3, 1) with { Closing = true });

        check.Held.Select(run => Step.RunOf(run.Name.ToString())).ShouldBe([2, 3], ignoreOrder: true);
    }

    /// <summary>An event that comes after the closing one doesn't open the run again. So it goes before a run that had no event for longer.</summary>
    [Fact]
    public void Take_EventBehindTheClosingOne_LeavesTheRunClosed()
    {
        PartitionCheck check = new(mostHoles: 1, mostRuns: 2);
        check.Play(Step.Ours(2, 1));
        check.Play(Step.Ours(1, 2) with { Closing = true });
        check.Play(Step.Ours(1, 1));

        check.Play(Step.Ours(3, 1));

        check.Held.Select(run => Step.RunOf(run.Name.ToString())).ShouldBe([2, 3], ignoreOrder: true);
    }

    /// <summary>What was given up of a run is forgotten with it.</summary>
    [Fact]
    public void Take_RunThatComesBack_IsJudgedFromOneAgain()
    {
        PartitionCheck check = new(mostHoles: 1, mostRuns: 1);
        foreach (int number in (int[])[1, 3, 5])
        {
            check.Play(Step.Ours(1, number));
        }
        check.Held.Single().First.ShouldBe(3);
        check.Play(Step.Ours(2, 1));

        check.Play(Step.Ours(1, 2)).ShouldBe(["not-checked 1:1-1", "new"]);

        check.Play(Step.Ours(1, 2)).ShouldBe(["came-before"]);
    }

    /// <summary>Number 1 has arrived also if nobody can tell whether it came before. A second statement is then passed over.</summary>
    [Fact]
    public void Take_NumberOneBelowTheFirst_CountsAsArrived()
    {
        PartitionCheck check = new(mostHoles: 1, mostRuns: 9);
        check.Play(Step.Ours(1, 3));
        check.Play(Step.Ours(1, 5));

        check
            .Play(Step.Ours(1, 1) with { Named = [new Earlier(2, 2, 2)] })
            .ShouldBe(["not-checked 2:1-2", "cannot-tell"]);
        check.Play(Step.Ours(1, 1) with { Named = [new Earlier(3, 2, 2)] }).ShouldBe(["cannot-tell"]);
    }

    /// <summary>A statement can know less of a run than the check does.</summary>
    [Fact]
    public void Take_StatementWithALowerLastNumber_LeavesTheHighest()
    {
        _check.Play(Step.Ours(1, 1));
        _check.Play(Step.Ours(1, 5));

        _check.Play(Step.Ours(2, 1) with { Named = [new Earlier(1, 3, 3)] }).ShouldBe(["missing 1:2-3", "new"]);

        _check.Play(Step.Ours(1, 5)).ShouldBe(["came-before"]);
        _check.Play(Step.Ours(1, 6, 5)).ShouldBe(["missing 1:4-4", "new"]);
    }

    [Fact]
    public void Take_LastNumberOfAHole_LeavesNoHole()
    {
        _check.Play(Step.Ours(1, 1));
        _check.Play(Step.Ours(1, 3));

        _check.Play(Step.Ours(1, 2)).ShouldBe(["new"]);

        _check.Held.Single().Holes.Length.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Report_OfAStatement_GivesItsRuns(bool asBytes)
    {
        Step step = Step.Ours(1, 1) with
        {
            More = true,
            Named = [new Earlier(2, 41, 44, (42, 42), (44, 44)), new Earlier(3, 7, 7)],
        };
        step.Read(asBytes).TryGetNumbered(out NumberedEvent numbered).ShouldBeTrue();
        FieldText statement = numbered.Report.Statement;
        var uncertain = new NumberRange[EndedRuns.MaxRanges];

        statement.TryReadStatement(out bool wereMore, out int position).ShouldBeTrue();

        wereMore.ShouldBeTrue();
        statement.TryReadEndedRun(ref position, uncertain, out NamedRun first).ShouldBeTrue();
        (first.Run.ToString(), first.Confirmed, first.Last).ShouldBe((Step.Name(2), 41, 44));
        uncertain[..first.UncertainCount].ShouldBe([new NumberRange(42, 42), new NumberRange(44, 44)]);
        statement.TryReadEndedRun(ref position, uncertain, out NamedRun second).ShouldBeTrue();
        (second.Run.ToString(), second.Confirmed, second.Last, second.UncertainCount).ShouldBe((Step.Name(3), 7, 7, 0));
        statement.TryReadEndedRun(ref position, uncertain, out _).ShouldBeFalse();
    }

    [Fact]
    public void Report_OfAnEventWithTexts_HasTheConfirmedNumberAndNoCopy()
    {
        SortedDictionary<string, string> fields = Properties.Fields(1);
        fields["spruitended"] = $"all;{Properties.OtherRun},41,44,42-42,44-44";
        Properties.Of(fields).Read().TryGetNumbered(out NumberedEvent first).ShouldBeTrue();
        Properties.Of(Properties.Fields(7)).Read().TryGetNumbered(out NumberedEvent later).ShouldBeTrue();

        first.Report.Statement.ToString().ShouldBeSameAs(fields["spruitended"]);
        (first.Report.Confirmed, later.Report.Confirmed).ShouldBe((0, 6));
        later.Report.Statement.TryReadStatement(out _, out _).ShouldBeFalse();
    }

    /// <summary>No public member shows what an event keeps for the check. So events that differ in nothing else are equal.</summary>
    [Fact]
    public void Equals_EventsThatDifferOnlyInTheirReports_AreEqual()
    {
        SortedDictionary<string, string> fields = Properties.Fields(1);
        Properties.Of(fields).Read().TryGetNumbered(out NumberedEvent one).ShouldBeTrue();
        fields["spruitended"] = $"all;{Properties.OtherRun},44,44";
        Properties.Of(fields).Read().TryGetNumbered(out NumberedEvent other).ShouldBeTrue();
        fields["type"] = "another";
        Properties.Of(fields).Read().TryGetNumbered(out NumberedEvent different).ShouldBeTrue();

        // As objects, since that is how somebody would compare values whose type has no equality of its own.
        object asObject = one;
        object asOther = other;
        asObject.Equals(asOther).ShouldBeTrue();
        asObject.GetHashCode().ShouldBe(asOther.GetHashCode());
        asObject.Equals(different).ShouldBeFalse();
    }

    /// <summary>The confirmed number is no part of what a program sees either.</summary>
    [Fact]
    public void Equals_EventsThatDifferOnlyInTheirConfirmedNumbers_AreEqual()
    {
        Envelope one = Step.Ours(1, 3).Read();
        Envelope other = Step.Ours(1, 3, 2).Read();
        one.TryGetNumbered(out NumberedEvent numbered).ShouldBeTrue();
        other.TryGetNumbered(out NumberedEvent otherNumbered).ShouldBeTrue();
        (numbered.Report.Confirmed, otherNumbered.Report.Confirmed).ShouldBe((0, 2));

        object asObject = numbered;
        asObject.Equals(otherNumbered).ShouldBeTrue();
        object envelope = one;
        envelope.Equals(other).ShouldBeTrue();
    }

    /// <summary>No text of an event: not the statement, and not what else stands in its fields.</summary>
    [Fact]
    public void ToString_OfWhatTheCheckGives_HasNoTextOfTheEvent()
    {
        const string Secret = "secret";
        SortedDictionary<string, string> fields = Properties.Fields(3);
        fields["source"] = fields["id"] = fields["type"] = fields["partitionkey"] = Secret;
        Properties good = Properties.Of(fields);
        good.Read().TryGetNumbered(out NumberedEvent numbered).ShouldBeTrue();
        Properties failed = Properties.Of(fields);
        failed["cloudEvents:id"] = EnvelopeProperty.FromText(Secret + Secret);
        List<object> all = [];
        List<Finding> findings = [];
        foreach (Properties one in (Properties[])[good, failed])
        {
            _check.Take(one.Read(), 0, findings);
            all.AddRange(findings.Cast<object>());
        }

        all.Count.ShouldBe(2);
        all.AddRange([_check, _check.Held.Single(), numbered.Report]);
        string.Join('\n', all).ShouldNotContain(Secret);
    }

    /// <summary>Findings may carry parsed values. Printed output must contain no statement text.</summary>
    [Fact]
    public void ToString_OfAnEventWithAStatement_HasNoPieceOfIt()
    {
        string[] pieces = ["more;", ",4100,4400,", "4101-4200", "4300-4400"];
        SortedDictionary<string, string> fields = Properties.Fields(1);
        fields["spruitended"] = $"more;{Properties.OtherRun},4100,4400,4101-4200,4300-4400";
        Envelope envelope = Properties.Of(fields).Read();
        envelope.TryGetNumbered(out NumberedEvent numbered).ShouldBeTrue();
        string statement = numbered.Report.Statement.ToString();
        pieces.ShouldAllBe(piece => statement.Contains(piece, StringComparison.Ordinal));
        List<Finding> findings = [];

        _check.Take(envelope, 0, findings);

        findings.Count.ShouldBe(2);
        List<object> all = [.. findings.Cast<object>(), _check, .. _check.Held, numbered, numbered.Report, envelope];
        string text = string.Join('\n', all);
        pieces.ShouldAllBe(piece => !text.Contains(piece, StringComparison.Ordinal));
    }

    /// <summary>Gives the event to the check and to the one with marks. They have to say and to remember the same.</summary>
    private List<string> Both(CheckByMarks marks, Step step)
    {
        List<string> said = _check.Play(step);
        said.ShouldBe(marks.Play(step), step.ToString());
        marks.ShouldBeLike(_check);
        return said;
    }
}
