using System.Runtime.InteropServices;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// What a read of files asks for and gives, step by step. No file is read here: each is a <see cref="FileSketch"/>, and the steps are told of it.
/// </summary>
[Collection(MeasuringTests.Name)]
public sealed class FilesStepsTests
{
    [StructLayout(LayoutKind.Auto)]
    private readonly struct Events(EventFields[] all) : IBlockEvents
    {
        public int Count => all.Length;

        public EventFields this[int place] => all[place];
    }

    /// <summary>
    /// Plays a list of files, and writes down each thing that the steps ask for and give, and how they end. A file is in the words of
    /// <see cref="FileSketch"/>, and <c>/</c> stands between two.
    /// </summary>
    private static string Play(string list)
    {
        FileSketch[] files = list.Length == 0 ? [] : [.. list.Split('/').Select(FileSketch.Of)];
        FilesSteps<string> steps = new(files.Length);
        List<string> seen = [];
        int block = 0;
        while (true)
        {
            FileSketch? file = steps.File < files.Length ? files[steps.File] : null;
            switch (steps.Step)
            {
                case FilesStep.OpenFile:
                    seen.Add($"open {steps.File}");
                    block = 0;
                    if (file is { Blocks.Length: 0, Failure: FailureKind closed })
                    {
                        steps.Fails(closed, $"file {steps.File}");
                    }
                    else
                    {
                        steps.Opened();
                    }
                    break;
                case FilesStep.NextBlock:
                    seen.Add("next");
                    if (block < file?.Blocks.Length)
                    {
                        steps.Block(new Events(file.Blocks[block]), block);
                        block++;
                    }
                    else if (file?.Failure is FailureKind broken)
                    {
                        steps.Fails(broken, $"file {steps.File}");
                    }
                    else
                    {
                        steps.EndOfFile();
                    }
                    break;
                case FilesStep.GiveGap:
                    steps.Gap.Reason.ShouldBe(GapReason.FilesContinuityUnproven);
                    steps.Gap.Requested.ShouldBeNull();
                    seen.Add($"gap {steps.Gap.LastKnown?.SequenceNumber}..{steps.Gap.NextFound?.SequenceNumber}");
                    steps.GoOn();
                    break;
                case FilesStep.GiveEvents:
                    IEnumerable<long> numbers = file.ShouldNotBeNull()
                        .Blocks[block - 1]
                        .Take(steps.Count)
                        .Select(one => one.Number);
                    seen.Add($"give {string.Join(' ', numbers)}");
                    steps.GoOn();
                    break;
                default:
                    seen.Add(steps.Step is FilesStep.End ? "end" : Written(steps.Failure.ShouldNotBeNull()));
                    return string.Join(", ", seen);
            }
        }
    }

    private static string Written(FilesFault<string> fault)
    {
        string what = fault.Event is EventAtFault found
            ? $"{found.Fault} at {found.Block}:{found.Place} with {found.Number}"
            : $"{fault.Kind} of {fault.Error}";
        string start = fault.NewStart is long number
            ? $", {(fault.BeginsAgain ? "begins again" : "new start")} at {number}"
            : "";
        return $"failed in {fault.File}: {what}{start}";
    }

    [Theory]
    [InlineData("", "end")]
    [InlineData("1", "open 0, next, give 1, next, end")]
    // An event may be missing within a file, and that is no gap.
    [InlineData("1 2 | | 4 9", "open 0, next, give 1 2, next, next, give 4 9, next, end")]
    [InlineData("1/2", "open 0, next, give 1, next, open 1, next, give 2, next, end")]
    [InlineData("-3/-2", "open 0, next, give -3, next, open 1, next, give -2, next, end")]
    public void Play_SoundFiles_GivesTheirEventsInOrder(string list, string expected) => Play(list).ShouldBe(expected);

    [Theory]
    [InlineData("1/3", "open 0, next, give 1, next, open 1, next, gap 1..3, give 3, next, end")]
    // The last event before counts, and not the last file.
    [InlineData(
        "1 2//| 4 5",
        "open 0, next, give 1 2, next, open 1, next, open 2, next, next, gap 2..4, give 4 5, next, end"
    )]
    // Only the first event of a file is compared with the file before.
    [InlineData("1/2 4", "open 0, next, give 1, next, open 1, next, give 2 4, next, end")]
    // No item comes before the first event of all.
    [InlineData("/7", "open 0, next, open 1, next, give 7, next, end")]
    public void Play_AStepBetweenTwoFiles_IsAGapIfItIsGreaterThanOne(string list, string expected) =>
        Play(list).ShouldBe(expected);

    /// <summary>It looks at the number alone. The upper bound needs a time.</summary>
    [Theory]
    [InlineData("1/3-o", "gap 1..3, failed in 1: OffsetUnusable at 0:0 with 3")]
    [InlineData("1/3-t", "gap 1.., failed in 1: EnqueuedTimeUnusable at 0:0 with 3")]
    [InlineData("1/2-t", "next, failed in 1: EnqueuedTimeUnusable at 0:0 with 2")]
    public void Play_AGapBeforeAnEventAtFault_ComesBeforeTheFailure(string list, string expected) =>
        Play(list).ShouldBe($"open 0, next, give 1, next, open 1, {(expected[0] == 'g' ? "next, " : "")}{expected}");

    /// <summary>There is no number behind the greatest, so none can be missing.</summary>
    [Fact]
    public void Play_TheGreatestNumber_HasNoGapBehindIt() =>
        Play("9223372036854775807/-5")
            .ShouldBe(
                "open 0, next, give 9223372036854775807, next, open 1, next, "
                    + "failed in 1: SequenceNumberNotRising at 0:0 with -5"
            );

    /// <summary>The good events come first. Then the first one at fault ends the read, with the first thing that is wrong with it.</summary>
    [Theory]
    [InlineData("1 2 | 3 3", "give 1 2, next, give 3, failed in 0: SequenceNumberNotRising at 1:1 with 3")]
    [InlineData("1 2 | 1", "give 1 2, next, failed in 0: SequenceNumberNotRising at 1:0 with 1")]
    [InlineData("1 2-t 3", "give 1, failed in 0: EnqueuedTimeUnusable at 0:1 with 2")]
    [InlineData("1 2-o 3-t", "give 1, failed in 0: OffsetUnusable at 0:1 with 2")]
    [InlineData("1 1-t", "give 1, failed in 0: SequenceNumberNotRising at 0:1 with 1")]
    public void Play_AnEventAtFault_EndsTheReadBehindTheGoodOnes(string list, string expected) =>
        Play(list).ShouldBe($"open 0, next, {expected}");

    /// <summary>
    /// A later file begins with a number that is not greater. If that event is later, by any time, its own number is where a new read can start.
    /// </summary>
    [Theory]
    [InlineData("5/5@5001/9", ", begins again at 5")]
    [InlineData("5/2@5001/9", ", begins again at 2")]
    // Not later, or without an offset or a time: then an event behind the file counts.
    [InlineData("5/5@5000/9", ", open 2, next|, new start at 9")]
    [InlineData("5/2@5001-o/9", ", open 2, next|, new start at 9")]
    [InlineData("5/2-t/9", ", open 2, next|, new start at 9")]
    public void Play_ALowerNumberInALaterFile_CanBeginTheNumbersAgain(string list, string expected)
    {
        string[] parts = expected.Split('|');
        string looks = parts.Length > 1 ? parts[0] : "";
        long number = FileSketch.Of(list.Split('/')[1]).Blocks[0][0].Number;

        Play(list)
            .ShouldBe(
                $"open 0, next, give 5, next, open 1, next{looks}, "
                    + $"failed in 1: SequenceNumberNotRising at 0:0 with {number}{parts[^1]}"
            );
    }

    /// <summary>Two histories are told apart only where one file ends and another begins.</summary>
    [Theory]
    [InlineData("5 | 4@6000/9", "give 5, next, open 1, next, failed in 0", "1:0 with 4")]
    [InlineData("5 4@6000/9", "give 5, open 1, next, failed in 0", "0:1 with 4")]
    [InlineData(
        "3/5 2@6000/9",
        "give 3, next, open 1, next, gap 3..5, give 5, open 2, next, failed in 1",
        "0:1 with 2"
    )]
    public void Play_ALowerNumberInTheSameFile_NeverBeginsThemAgain(string list, string expected, string place) =>
        Play(list).ShouldBe($"open 0, next, {expected}: SequenceNumberNotRising at {place}, new start at 9");

    /// <summary>Only behind a file that cannot be used is there a place to start again. In every other case the file can be sound.</summary>
    [Fact]
    public void Play_AFileThatFails_IsFollowedByASearchOnlyIfItCannotBeUsed()
    {
        Dictionary<string, bool> searched = new(StringComparer.Ordinal);
        foreach (FailureKind kind in Enum.GetValues<FailureKind>())
        {
            string found = $"failed in 0: {kind} of file 0";
            string atOnce = Play($"!{kind}/9");
            string later = Play($"1!{kind}/9");

            bool isSearched = atOnce.Contains("open 1", StringComparison.Ordinal);
            searched.Add($"{kind}", isSearched);
            string end = isSearched ? $"open 1, next, {found}, new start at 9" : found;
            atOnce.ShouldBe($"open 0, {end}");
            later.ShouldBe($"open 0, next, give 1, next, {end}");
        }

        searched
            .Where(one => one.Value)
            .Select(one => one.Key)
            .ShouldBe(
                [$"{FailureKind.ChangedOrGone}", $"{FailureKind.CannotBeUsed}", $"{FailureKind.Damaged}"],
                ignoreOrder: true
            );
        searched.Count.ShouldBe(7);
    }

    /// <summary>
    /// It passes over files and blocks without events, and takes the first event there is. At the first thing that goes wrong it gives up.
    /// </summary>
    [Theory]
    [InlineData("", "")]
    [InlineData("/9", "open 1, next, new start at 9")]
    [InlineData("//|9", "open 1, next, open 2, next, next, new start at 9")]
    [InlineData("/", "open 1, next, ")]
    [InlineData("/9 9-t", "open 1, next, new start at 9")]
    [InlineData("/9-t 10", "open 1, next, ")]
    [InlineData("/9-o 10", "open 1, next, ")]
    [InlineData("/!Damaged/9", "open 1, ")]
    [InlineData("/|!Damaged/9", "open 1, next, next, next, ")]
    [InlineData("/9!Damaged", "open 1, next, new start at 9")]
    [InlineData("/!RequestFailed/9", "open 1, ")]
    [InlineData("/!NoMemory/9", "open 1, ")]
    public void Play_TheSearchBehindAFile_TakesTheFirstEventOrNothing(string behind, string expected)
    {
        int cut = expected.IndexOf("new start", StringComparison.Ordinal);
        (string asked, string start) = cut < 0 ? (expected, "") : (expected[..cut], $", {expected[cut..]}");

        Play($"!Damaged{behind}").ShouldBe($"open 0, {asked}failed in 0: Damaged of file 0{start}");
    }

    /// <summary>
    /// Whether that number is behind the last event that the program has had, the steps do not say. They do not know what it has had.
    /// </summary>
    [Fact]
    public void Play_ALowerNumberBehindAFile_IsStillNamed() =>
        Play("5!Damaged/3").ShouldEndWith("failed in 0: Damaged of file 0, new start at 3");

    /// <summary>The greatest time so far goes on from block to block and from file to file.</summary>
    [Fact]
    public void GreatestBefore_TimesThatGoBack_StaysTheGreatest()
    {
        FilesSteps<string> steps = new(files: 2);
        List<double?> seen = [];
        void Tell(string block)
        {
            steps.Block(new Events(FileSketch.Of(block).Blocks[0]), block: 0);
            steps.Step.ShouldBe(FilesStep.GiveEvents);
            seen.Add((steps.GreatestBefore - FileSketch.Moment)?.TotalMilliseconds);
            steps.GoOn();
        }

        steps.Opened();
        Tell("1@5000 2@7000 3@6000");
        Tell("4@1000");
        steps.EndOfFile();
        steps.Opened();
        Tell("5@8000");
        Tell("6@2000");

        seen.ShouldBe([null, 7000, 7000, 8000]);
    }

    /// <summary>The failure is known before the events that come first have been given.</summary>
    [Fact]
    public void Failure_EventsBeforeIt_IsKnownWhileTheyWait()
    {
        FilesSteps<string> steps = new(files: 1);
        steps.Opened();

        steps.Block(new Events(FileSketch.Of("1 1").Blocks[0]), block: 0);

        (steps.Step, steps.Count).ShouldBe((FilesStep.GiveEvents, 1));
        steps.Failure.ShouldNotBeNull().Event.ShouldNotBeNull().Fault.ShouldBe(EventFault.SequenceNumberNotRising);
    }

    /// <summary>A file can fail for lack of memory, or just before memory is lacking. Then what was wrong with it must not get lost.</summary>
    [Fact]
    public void Failure_ItsNewStart_NeedsNoMemory()
    {
        Events found = new(FileSketch.Of("9").Blocks[0]);
        // The first round is only there so that all of it has been compiled.
        for (int round = 0; round < 2; round++)
        {
            FilesSteps<string> steps = new(files: 2);
            long before = GC.GetAllocatedBytesForCurrentThread();

            steps.Fails(FailureKind.Damaged, "");
            steps.Opened();
            steps.Block(found, block: 0);

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            (steps.Step, steps.Failure?.NewStart).ShouldBe((FilesStep.Failed, 9));
            if (round == 1)
            {
                allocated.ShouldBe(0);
            }
        }
    }

    /// <summary>In a build for debugging, that is an error at once. In any other, it does no harm.</summary>
    [Fact]
    public void Told_WhatWasNotAskedFor_ChangesNothing()
    {
        (string Name, Action<FilesSteps<string>> Tell, FilesStep[] Fits)[] all =
        [
            ("opened", steps => steps.Opened(), [FilesStep.OpenFile]),
            ("block", steps => steps.Block(new Events(FileSketch.Of("8").Blocks[0]), 0), [FilesStep.NextBlock]),
            ("end of file", steps => steps.EndOfFile(), [FilesStep.NextBlock]),
            ("fails", steps => steps.Fails(FailureKind.Damaged, ""), [FilesStep.OpenFile, FilesStep.NextBlock]),
            ("go on", steps => steps.GoOn(), [FilesStep.GiveGap, FilesStep.GiveEvents]),
        ];
        int tried = 0;
        foreach (FilesStep step in Enum.GetValues<FilesStep>())
        {
            foreach ((string name, Action<FilesSteps<string>> tell, FilesStep[] fits) in all)
            {
                if (fits.Contains(step))
                {
                    continue;
                }
                FilesSteps<string> steps = At(step);
                (int, Gap, int, FilesFault<string>?) before = (steps.File, steps.Gap, steps.Count, steps.Failure);

                _ = Record.Exception(() => tell(steps));

                steps.Step.ShouldBe(step, name);
                (steps.File, steps.Gap, steps.Count, steps.Failure).ShouldBe(before, name);
                tried++;
            }
        }
        // Six steps and five things to tell, less the seven that fit.
        tried.ShouldBe(23);
    }

    private static FilesSteps<string> At(FilesStep step)
    {
        FilesSteps<string> steps = new(files: 2);
        void Tell(string block) => steps.Block(new Events(FileSketch.Of(block).Blocks[0]), block: 0);
        if (step is FilesStep.OpenFile)
        {
            return steps;
        }
        steps.Opened();
        switch (step)
        {
            case FilesStep.GiveEvents:
                Tell("1");
                break;
            case FilesStep.GiveGap or FilesStep.End:
                Tell("1");
                steps.GoOn();
                steps.EndOfFile();
                steps.Opened();
                if (step is FilesStep.End)
                {
                    steps.EndOfFile();
                }
                else
                {
                    Tell("3");
                }
                break;
            case FilesStep.Failed:
                steps.Fails(FailureKind.RequestFailed, "");
                break;
            default:
                break;
        }
        steps.Step.ShouldBe(step);
        return steps;
    }

    /// <summary>Every event of a partition passes here.</summary>
    [Fact]
    public void Block_OnceWarm_AllocatesNothing()
    {
        const int Rounds = 100;
        EventFields[] events = FileSketch.Of("1 2 3 4 5 6 7 8").Blocks[0];
        FilesSteps<string> steps = new(files: 1);
        steps.Opened();
        long first = 1;
        int given = 0;

        long allocated = Allocations.InRounds(Rounds, () =>
        {
            for (int place = 0; place < events.Length; place++)
            {
                events[place] = events[place] with { Number = first++ };
            }
            steps.Block(new Events(events), block: 0);
            given += steps.Count;
            steps.GoOn();
        });

        allocated.ShouldBe(0);
        given.ShouldBe(events.Length * Rounds * Allocations.Groups);
    }
}
