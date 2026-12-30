using System.Globalization;
using System.Runtime.CompilerServices;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The search for a checkpoint's event (ITEM-19) in <see cref="FilesSteps{TError}"/>: which files are asked for, and what comes of it. The event is number 5,
/// five seconds after the moment of the sketches, if nothing else is said.
/// </summary>
public sealed class CheckpointStepsTests
{
    /// <summary>"at" or "after", and "past" if the read goes past files that cannot be read.</summary>
    private static Start.Resume From(string words, long number = 5, string? offset = null) =>
        new(
            new Reference(
                new EventPosition(number, FileSketch.Moment.AddSeconds(number)),
                FileSketch.OffsetOf(offset ?? number.ToString(CultureInfo.InvariantCulture))
            ),
            IsDue: words.StartsWith("at", StringComparison.Ordinal),
            MergeTime: null,
            PastUnreadable: words.EndsWith("past", StringComparison.Ordinal)
        );

    private static string Play(string list, Start.Resume from) => FilesStepsTests.Play(list, from);

    /// <summary>The last file that begins with the number or a lower one comes first. If it holds the event, no file before it is asked for.</summary>
    [Theory]
    [InlineData("after", "", "end")]
    [InlineData("after", "1/4 5 6", "open 1, next, give 6, next, end")]
    [InlineData("at", "1/4 5 6", "open 1, next, give 5 6, next, end")]
    [InlineData("after", "1/4 | 5 6", "open 1, next, next, give 6, next, end")]
    // The block of a file that begins too late isn't kept.
    [InlineData("after", "1/5/7", "open 2, next, open 1, next, next, open 2, next, gap 5..7, give 7, next, end")]
    [InlineData("at", "1/5/6", "open 2, next, open 1, next, give 5, next, open 2, next, give 6, next, end")]
    // A file without an event says nothing.
    [InlineData("after", "4 5//", "open 2, next, open 1, next, open 0, next, next, open 1, next, open 2, next, end")]
    public void Play_TheNumbersLeadToTheEvent_GoesOnThere(string words, string list, string expected) =>
        Play(list, From(words)).ShouldBe(expected);

    /// <summary>
    /// If that file begins later than the event and doesn't hold it, the last one that begins early enough counts. What is known of a file isn't asked for again.
    /// </summary>
    [Theory]
    // Although it begins later, it holds the event.
    [InlineData("after", "1/4@9000 5 6", "open 1, next, give 6, next, end")]
    // It doesn't, and the one before it does.
    [InlineData("at", "1/4@9000", "open 1, next, next, open 0, next, next, end")]
    [InlineData(
        "at",
        "4 5/3@9000",
        "open 1, next, next, open 0, next, give 5, next, open 1, next, failed in 1: SequenceNumberNotRising at 0:0 with 3, begins again at 3"
    )]
    // It has only one that is probably the event. That counts only on the way forward, and its block is read once more.
    [InlineData(
        "at",
        "1/4@9000 5#9",
        "open 1, next, open 0, next, next, open 1, next, PositionUnproven ..5, give 5, next, end"
    )]
    // Of the one in the middle, only the beginning is needed at first.
    [InlineData(
        "at",
        "1/3@9000/4@9000",
        "open 2, next, next, open 1, next, open 0, next, next, open 1, next, next, end"
    )]
    // A time that can't be used counts as early enough.
    [InlineData("at", "4 5/3-t 7", "open 1, next, FilesPositionMissing ..7, give 7, next, end")]
    public void Play_TheTimesLeadElsewhere_GoesOnThere(string words, string list, string expected) =>
        Play(list, From(words)).ShouldBe(expected);

    /// <summary>Each line of the table of what comes of the search, and what goes before what.</summary>
    [Theory]
    // Only the offset is another one.
    [InlineData("after", "4 5#9 6", "open 0, next, PositionUnproven 5..6, give 6, next, end")]
    // The item names the first event that comes out, and goes before an ordinary gap.
    [InlineData(
        "after",
        "5#9//8",
        "open 2, next, open 1, next, open 0, next, next, open 1, next, open 2, next, PositionUnproven 5..8, gap 5..8, give 8, next, end"
    )]
    [InlineData("after", "5#9", "open 0, next, next, PositionUnproven 5.., end")]
    [InlineData("after", "5#9!Damaged", "open 0, next, next, PositionUnproven 5.., failed in 0: Damaged of file 0")]
    [InlineData(
        "after",
        "5#9 6-t",
        "open 0, next, PositionUnproven 5.., failed in 0: EnqueuedTimeUnusable at 0:1 with 6"
    )]
    // Another event with the number.
    [InlineData("after", "4 5@6000", "open 0, next, PositionMismatch 5.., mismatch 5@6000")]
    [InlineData("at", "4 5@6000", "open 0, next, PositionMismatch .., mismatch 5@6000")]
    // One that can't be used says nothing of its own.
    [InlineData(
        "after",
        "4 5-t/9",
        "open 1, next, open 0, next, open 1, next, failed in 0: EnqueuedTimeUnusable at 0:1 with 5, new start at 9"
    )]
    [InlineData("after", "4 5-o", "open 0, next, failed in 0: OffsetUnusable at 0:1 with 5")]
    // Another history: more than ten seconds later, with a lower number.
    [InlineData("after", "4@15001", "open 0, next, next, PositionMismatch 5.., mismatch 4@15001")]
    [InlineData("after", "4@15000", "open 0, next, next, end")]
    [InlineData("after", "4@15001-o", "open 0, next, next, end")]
    [InlineData(
        "after",
        "3@15001 4@16000/2@17000 6",
        "open 1, next, open 0, next, next, PositionMismatch 5.., mismatch 3@15001"
    )]
    // The next number, first in its file.
    [InlineData("after", "6 7", "open 0, next, give 6 7, next, end")]
    [InlineData("at", "6 7", "open 0, next, FilesPositionMissing ..6, give 6 7, next, end")]
    [InlineData("after", "4 6", "open 0, next, FilesPositionMissing 5..6, give 6, next, end")]
    [InlineData("after", "7", "open 0, next, FilesPositionMissing 5..7, give 7, next, end")]
    [InlineData(
        "after",
        "7-t",
        "open 0, next, FilesPositionMissing 5.., failed in 0: EnqueuedTimeUnusable at 0:0 with 7"
    )]
    // The files only trail.
    [InlineData("after", "3 4", "open 0, next, next, end")]
    public void Play_WhatIsThereInItsPlace_DecidesHowItEnds(string words, string list, string expected) =>
        Play(list, From(words)).ShouldBe(expected);

    /// <summary>A file that can hold the event and can't be read: by its group, then by the order of the list.</summary>
    [Theory]
    [InlineData("after", "!Damaged/7", "failed in 0: Damaged of file 0, new start at 7")]
    [InlineData("after past", "!Damaged/7", "FileUnreadable 5..7, give 7, next, end")]
    [InlineData("after", "!Damaged/6", "give 6, next, end")]
    [InlineData("at", "!Damaged/6", "failed in 0: Damaged of file 0, new start at 6")]
    [InlineData("after past", "4!Damaged", "FileUnreadable 5.., end")]
    [InlineData("after", "!InArchiveTier/7", "failed in 0: InArchiveTier of file 0")]
    [InlineData("after past", "!InArchiveTier/7", "FileUnreadable 5..7, give 7, next, end")]
    // These end each resume, also before the next number.
    [InlineData("after past", "!ChangedOrGone/6", "failed in 0: ChangedOrGone of file 0, new start at 6")]
    [InlineData("after past", "!SomebodyHasToAct/6", "failed in 0: SomebodyHasToAct of file 0")]
    [InlineData("after past", "!CannotBeUsed/6", "failed in 0: CannotBeUsed of file 0, new start at 6")]
    [InlineData(
        "after past",
        "!Damaged/!CannotBeUsed/!ChangedOrGone/6",
        "failed in 2: ChangedOrGone of file 2, new start at 6"
    )]
    [InlineData("after past", "!Damaged/!CannotBeUsed/!SomebodyHasToAct/6", "failed in 1: CannotBeUsed of file 1")]
    [InlineData("after", "!Damaged/!InArchiveTier/7", "failed in 0: Damaged of file 0")]
    // The event is there, so none of them counts.
    [InlineData("at", "4!ChangedOrGone/5#9", "PositionUnproven ..5, give 5, next, end")]
    // A number that doesn't rise rules the event out. Behind it, only a file that has changed or gone goes first.
    [InlineData("at", "4 3 5", "failed in 0: SequenceNumberNotRising at 0:1 with 3")]
    [InlineData("at", "4 3 | 2/!ChangedOrGone/7", "failed in 1: ChangedOrGone of file 1, new start at 7")]
    [InlineData("at", "4 3/!CannotBeUsed/7", "failed in 0: SequenceNumberNotRising at 0:1 with 3")]
    [InlineData("at", "4 3/4@9000 5#9", "failed in 0: SequenceNumberNotRising at 0:1 with 3, new start at 4")]
    [InlineData("at", "4 3!ChangedOrGone/7", "failed in 0: ChangedOrGone of file 0, new start at 7")]
    // Not one behind an event with a greater number.
    [InlineData("at", "4 3 6/!ChangedOrGone", "failed in 0: SequenceNumberNotRising at 0:1 with 3")]
    [InlineData("at", "4 3 | 6/!ChangedOrGone", "failed in 0: SequenceNumberNotRising at 0:1 with 3")]
    [InlineData(
        "at",
        "4 3/2@9000 6/!ChangedOrGone",
        "failed in 0: SequenceNumberNotRising at 0:1 with 3, new start at 2"
    )]
    [InlineData(
        "at",
        "4 3/2@9000 | 6/!ChangedOrGone",
        "failed in 0: SequenceNumberNotRising at 0:1 with 3, new start at 2"
    )]
    // Another history behind a file that can only be passed over.
    [InlineData("after past", "3@16000!Damaged/7", "PositionMismatch 5.., mismatch 3@16000")]
    public void Play_AFileThatCannotBeRead_DecidesByItsGroup(string words, string list, string expected)
    {
        string all = Play(list, From(words));

        string[] given =
        [
            .. all.Split(", ").SkipWhile(step => step is "next" || step.StartsWith("open ", StringComparison.Ordinal)),
        ];
        // Behind a file that has failed, the search for a new start asks for others before the end comes out.
        string.Join(", ", given).ShouldBe(expected, all);
    }

    /// <summary>The place of the event decides, and not its number: behind it, the same file can have the checkpoint's number after all.</summary>
    [Theory]
    // The gap item is certain before the file is opened anew.
    [InlineData(
        "1/4@9000 7 5",
        "FilesPositionMissing ..7, open 1, next, give 7, failed in 1: SequenceNumberNotRising at 0:2 with 5"
    )]
    // The one behind a probable match names the event that follows, so it waits for that.
    [InlineData("1/4@9000 | 5#9 6", "open 1, next, next, PositionUnproven ..5, give 5 6, next, end")]
    public void Play_TheFileWithTheEventIsOpenedAnew_GoesOnAtItsPlace(string list, string expected) =>
        Play(list, From("at")).ShouldEndWith($"open 0, next, next, {expected}");

    private static void Tell(FilesSteps<string> steps, string block, long at = 0) =>
        steps.Block(new FilesStepsTests.Events(FileSketch.Of(block).Blocks[0]), at);

    /// <summary>The last file begins later than the event and holds one that is probably it, and the first one doesn't. So the last one is opened anew.</summary>
    private static FilesSteps<string> StepsThatGoBack()
    {
        FilesSteps<string> steps = new(files: 2, From("after"));
        steps.Opened();
        Tell(steps, "4@9000");
        Tell(steps, "5#9 6", at: 70);
        steps.IsSearching.ShouldBeTrue();
        steps.Opened();
        Tell(steps, "1");
        steps.IsSearching.ShouldBeTrue();
        steps.EndOfFile();
        // It is known where the read begins, so the search is over (decision 0130, point 8).
        (steps.Step, steps.File, steps.IsSearching).ShouldBe((FilesStep.OpenFile, 1, false));
        return steps;
    }

    /// <summary>No event follows, so the item doesn't name one.</summary>
    private static void HearsOfTheProbableMatch(FilesSteps<string> steps)
    {
        (steps.Step, steps.Gap).ShouldBe(
            (
                FilesStep.GiveGap,
                new Gap(
                    GapReason.PositionUnproven,
                    new EventPosition(5, FileSketch.Moment.AddSeconds(5)),
                    NextFound: null
                )
            )
        );
        steps.GoOn();
    }

    /// <summary>If the file can't be read any more, the read ends with that. Before, the program hears of the probable match, which was certain already.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fails_TheFileWithTheEventIsOpenedAnew_EndsTheRead(bool hasChanged)
    {
        FailureKind kind = hasChanged ? FailureKind.ChangedOrGone : FailureKind.RequestFailed;
        FilesSteps<string> steps = StepsThatGoBack();

        steps.Fails(kind, "anew");

        HearsOfTheProbableMatch(steps);
        (steps.Step, steps.Failure).ShouldBe((FilesStep.Failed, new FilesFault<string>(1, kind, "anew", Event: null)));
    }

    /// <summary>The file ends before the event, its block has fewer events, or another event stands in that place. So it is another file by now.</summary>
    [Theory]
    [InlineData("4@9000", 0)]
    [InlineData("4@9000", 70)]
    // Another event stands in its place: one with another number, and one with another time.
    [InlineData("4@9001 6 7", 70)]
    [InlineData("4@9001 5@6000 6", 70)]
    public void EndOfFile_TheEventIsNotThereAnyMore_TheFileHasChanged(string block, long at)
    {
        FilesSteps<string> steps = new(files: 2, From("after"));
        steps.Opened();
        Tell(steps, "3@9000");
        Tell(steps, "4@9001 5#9 6", at: 70);
        steps.Opened();
        steps.EndOfFile();
        steps.Opened();

        Tell(steps, block, at);
        steps.Step.ShouldBe(FilesStep.NextBlock);
        steps.EndOfFile();

        HearsOfTheProbableMatch(steps);
        (steps.Step, steps.Failure).ShouldBe(
            (FilesStep.Failed, new FilesFault<string>(1, FailureKind.ChangedOrGone, Error: null, Event: null))
        );
    }

    /// <summary>
    /// A checkpoint can hold a finer time than an event, which has whole milliseconds. It is the same event all the same, and one that is a whole millisecond off isn't.
    /// </summary>
    [Theory]
    [InlineData(0.9, "open 0, next, give 6, next, end")]
    [InlineData(1, "open 0, next, PositionMismatch 5.., mismatch 5@5000")]
    public void Play_TheCheckpointsTimeIsFiner_FindsItsEvent(double later, string expected)
    {
        Start.Resume exact = From("after");
        EventPosition wanted = exact.Event.Position;
        EventPosition finer = wanted with { EnqueuedTime = wanted.EnqueuedTime.AddMilliseconds(later) };

        FilesStepsTests.Play("4 5 6", exact with { Event = exact.Event with { Position = finer } }).ShouldBe(expected);
    }

    /// <summary>The events of a block.</summary>
    private readonly struct Block(params EventFields[] events) : IBlockEvents
    {
        public int Count => events.Length;

        public EventFields this[int place] => events[place];

        public string OffsetAt(int place) => events[place].Offset;
    }

    /// <summary>
    /// File 0 holds another event under the checkpoint's number, with a long offset. File 1 answers only in its turn, and rules file 0 out. So nothing of that event is kept.
    /// </summary>
    [Fact]
    public void Look_ALateAnswerRulesAFileOut_LetsGoOfItsEvent()
    {
        CheckpointSearch<string> search = new(files: 2, From("after"));

        WeakReference<string> offset = AnswerLate(search);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        offset.TryGetTarget(out _).ShouldBeFalse();
        GC.KeepAlive(search);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference<string> AnswerLate(CheckpointSearch<string> search)
    {
        string offset = new('7', 1000);
        int asked = 0;
        CheckpointDecision<string> next;
        while ((next = search.Decide()).Step is CheckpointStep.AskForFile)
        {
            search.Asks(next.File, next.Ask);
            search.BeginFile();
            if (next.File == 0)
            {
                search
                    .Look(0, new Block(new EventFields(5, FileSketch.Moment.AddSeconds(6), offset)), block: 0)
                    .ShouldBeFalse();
            }
            else if (++asked < 3)
            {
                search.Fails(new FilesFault<string>(1, FailureKind.RequestFailed, Error: null, Event: null));
            }
            else if (search.Look(1, new Block(new EventFields(4, FileSketch.Moment.AddSeconds(4), "4")), block: 0))
            {
                search.EndOfFile(1);
            }
        }
        (next.Step, asked).ShouldBe((CheckpointStep.AtEnd, 3));
        return new WeakReference<string>(offset);
    }

    /// <summary>
    /// Once to see how it begins, and once more for what is in it or for an event that is no longer at hand. All three never come together if no request fails.
    /// </summary>
    [Fact]
    public void Play_AnyThreeFiles_AsksForEachAtMostTwiceBeforeTheReadBegins()
    {
        string[] files =
        [
            "",
            "1",
            "4@9000",
            "4 5",
            "4@9000 5#9",
            "4@9000 7",
            "4@16000",
            "4 3",
            "5",
            "6",
            "7",
            "!Damaged",
            "!ChangedOrGone",
            "!InArchiveTier",
            "4!Damaged",
        ];
        int most = 0;
        foreach (string first in files)
        {
            foreach (string second in files)
            {
                foreach (string third in files)
                {
                    foreach (string words in new[] { "at", "after", "after past" })
                    {
                        List<int> searched = [];
                        _ = FilesStepsTests.Play($"{first}/{second}/{third}", From(words), searched);

                        int often = searched.CountBy(file => file).Select(file => file.Value).DefaultIfEmpty().Max();
                        often.ShouldBeLessThanOrEqualTo(2, $"{words} in {first}/{second}/{third}");
                        most = Math.Max(most, often);
                    }
                }
            }
        }
        // So the bound isn't higher than it has to be.
        most.ShouldBe(2);
    }

    /// <summary>It is the one in the checkpoint, whatever the search has passed over, and also before a later event (MERGE-3).</summary>
    [Theory]
    [InlineData("4@20000/5 6")]
    [InlineData("1/7")]
    public void GreatestBefore_FromACheckpoint_IsItsMergeTime(string list)
    {
        DateTimeOffset merged = FileSketch.Moment.AddSeconds(8);
        string[] files = list.Split('/');
        FilesSteps<string> steps = new(files.Length, From("after") with { MergeTime = merged });
        for (int step = 0; steps.Step is not FilesStep.GiveEvents; step++)
        {
            step.ShouldBeLessThan(100, "the steps go round in a circle");
            switch (steps.Step)
            {
                case FilesStep.OpenFile:
                    steps.Opened();
                    Tell(steps, files[steps.File]);
                    break;
                case FilesStep.NextBlock:
                    steps.EndOfFile();
                    break;
                default:
                    steps.Step.ShouldBe(FilesStep.GiveGap);
                    steps.GoOn();
                    break;
            }
        }

        steps.GreatestBefore.ShouldBe(merged);
    }

    /// <summary>A long list can have very many files in the archive tier, and files that have gone. For each of them, the byte in the list is enough.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fails_AFileOfWhichOnlyTheKindIsKnown_TakesNoMemory(bool hasGone)
    {
        FailureKind kind = hasGone ? FailureKind.ChangedOrGone : FailureKind.InArchiveTier;
        const int Files = 1000;
        long allocated = 0;
        // The first round is only there so that all of it has been compiled.
        for (int round = 0; round < 2; round++)
        {
            FilesSteps<string> steps = new(Files, From("after past"));
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int file = 1; file < Files; file++)
            {
                steps.Fails(kind, error: null);
            }
            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            (steps.Step, steps.File).ShouldBe((FilesStep.OpenFile, 0));
        }

        allocated.ShouldBe(0);
    }
}
