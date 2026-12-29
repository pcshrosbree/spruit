using System.Globalization;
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

        public string OffsetAt(int place) => all[place].Offset;
    }

    /// <summary>
    /// Plays a list of files, and writes down each thing that the steps ask for and give, and how they end. A file is in the words of
    /// <see cref="FileSketch"/>, and <c>/</c> stands between two.
    /// </summary>
    private static string Play(string list, Start? start = null)
    {
        FileSketch[] files = list.Length == 0 ? [] : [.. list.Split('/').Select(FileSketch.Of)];
        FilesSteps<string> steps = new(files.Length, start ?? new Start.Earliest());
        List<string> seen = [];
        int block = 0;
        while (true)
        {
            seen.Count.ShouldBeLessThan(1000, "the steps go round in a circle");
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
                    seen.Add(Written(steps.Gap));
                    steps.GoOn();
                    break;
                case FilesStep.GiveEvents:
                    IEnumerable<long> numbers = file.ShouldNotBeNull()
                        .Blocks[block - 1]
                        .Skip(steps.First)
                        .Take(steps.Count)
                        .Select(one => one.Number);
                    seen.Add($"give {string.Join(' ', numbers)}");
                    steps.GoOn();
                    break;
                default:
                    steps.IsSearching.ShouldBeFalse();
                    seen.Add(
                        steps.Step is FilesStep.End ? "end"
                        : steps.NotFound is OffsetSearch search
                            ? $"not found, {search.UnreadCount} unread: {string.Join(' ', search.Unread.ToArray())}, other {search.OtherNumber}"
                        : Written(steps.Failure.ShouldNotBeNull())
                    );
                    return string.Join(", ", seen);
            }
        }
    }

    private static string Written(Gap gap)
    {
        string name = gap.Reason is GapReason.FilesContinuityUnproven ? "gap" : $"{gap.Reason}";
        string start = gap.Requested is long number ? $" for {number}" : "";
        return $"{name} {gap.LastKnown?.SequenceNumber}..{gap.NextFound?.SequenceNumber}{start}";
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

    /// <summary>
    /// The last file that begins with the number or a lower one rules out every file before it. From there the search goes forward. What it has passed over is
    /// never compared with what comes, so there is no gap item for that.
    /// </summary>
    [Theory]
    [InlineData("", "end")]
    [InlineData("1 2 | 5 6", "open 0, next, next, give 5 6, next, end")]
    [InlineData("1/5/9", "open 2, next, open 1, next, give 5, next, open 2, next, gap 5..9, give 9, next, end")]
    // The event can be in a later file than the one at which the search begins.
    [InlineData("1/4/9", "open 2, next, open 1, next, next, open 2, next, give 9, next, end")]
    // A file without events says nothing, and neither does a block without any.
    [InlineData(
        "1//| 9",
        "open 2, next, next, open 1, next, open 0, next, next, open 1, next, open 2, next, next, give 9, next, end"
    )]
    // The files only end before it.
    [InlineData("1/2 4", "open 1, next, next, end")]
    // An earlier file is of no interest, whatever is wrong with it.
    [InlineData("!Damaged/4 5", "open 1, next, give 5, next, end")]
    // Before the event, times and offsets don't count.
    [InlineData("1-t 2-o 5", "open 0, next, give 5, next, end")]
    public void Play_AtANumber_BeginsWithTheFirstEventFromThereOn(string list, string expected) =>
        Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>Events that the start asks for can be missing before the first one. The program hears that first, also if the event itself is at fault.</summary>
    [Theory]
    [InlineData(
        "7/8",
        "open 1, next, open 0, next, StartUnavailable ..7 for 5, give 7, next, open 1, next, give 8, next, end"
    )]
    [InlineData("6", "open 0, next, StartUnavailable ..6 for 5, give 6, next, end")]
    // The upper bound needs a time.
    [InlineData("7-t", "open 0, next, StartUnavailable .. for 5, failed in 0: EnqueuedTimeUnusable at 0:0 with 7")]
    [InlineData("7-o", "open 0, next, StartUnavailable ..7 for 5, failed in 0: OffsetUnusable at 0:0 with 7")]
    // A file that is there with no event says nothing about what was before.
    [InlineData("/7", "open 1, next, open 0, next, open 1, next, StartUnavailable ..7 for 5, give 7, next, end")]
    public void Play_AtANumberBeforeAllFiles_SaysThatTheStartIsUnavailable(string list, string expected) =>
        Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>A file that the search needs is asked for again on the way forward, and what it gives then counts. There is no gap item before such an error.</summary>
    [Theory]
    [InlineData(
        "1/!Damaged/9",
        "open 2, next, open 1, open 0, next, next, open 1, open 2, next, failed in 1: Damaged of file 1, new start at 9"
    )]
    [InlineData("!InArchiveTier/9", "open 1, next, open 0, open 0, failed in 0: InArchiveTier of file 0")]
    [InlineData("5/!RequestFailed", "open 1, open 0, next, give 5, next, open 1, failed in 1: RequestFailed of file 1")]
    [InlineData(
        "4/!RequestFailed/7",
        "open 2, next, open 1, open 0, next, next, open 1, failed in 1: RequestFailed of file 1"
    )]
    [InlineData("3 3 5", "open 0, next, failed in 0: SequenceNumberNotRising at 0:1 with 3")]
    // Without memory, nothing goes on.
    [InlineData("5/!NoMemory", "open 1, failed in 1: NoMemory of file 1")]
    [InlineData("5/|!NoMemory", "open 1, next, next, next, failed in 1: NoMemory of file 1")]
    public void Play_AtANumber_AFaultBeforeIt_EndsTheReadIfTheFileIsNeeded(string list, string expected) =>
        Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>The first look can fail, and the second one not. So a file rules out that events are missing also if only the way forward gets it.</summary>
    [Fact]
    public void Block_AFileFailsOnTheWayBackAndNotForward_CountsForTheStart()
    {
        FilesSteps<string> steps = new(files: 1, new Start.AtNumber(5));
        steps.Fails(FailureKind.RequestFailed, "");
        (steps.Step, steps.File).ShouldBe((FilesStep.OpenFile, 0));
        steps.Opened();

        steps.Block(new Events(FileSketch.Of("4 7").Blocks[0]), block: 0);

        (steps.Step, steps.First, steps.Count).ShouldBe((FilesStep.GiveEvents, 1, 1));
    }

    /// <summary>
    /// Numbers have to rise inside a file, and not from one to the next, as long as nothing has been given. Only a file that fails on the way back can
    /// bring a lower one there: each that can be read then begins the search, or begins behind the number.
    /// </summary>
    [Fact]
    public void Block_ALowerNumberInALaterFileBeforeTheStart_IsNoFault()
    {
        FilesSteps<string> steps = new(files: 2, new Start.AtNumber(5));
        steps.Fails(FailureKind.RequestFailed, "");
        steps.Opened();
        steps.Block(new Events(FileSketch.Of("4").Blocks[0]), block: 0);
        steps.EndOfFile();
        (steps.Step, steps.File).ShouldBe((FilesStep.OpenFile, 1));
        steps.Opened();

        steps.Block(new Events(FileSketch.Of("3 7").Blocks[0]), block: 0);

        (steps.Step, steps.First, steps.Count, steps.Failure).ShouldBe((FilesStep.GiveEvents, 1, 1, null));
    }

    /// <summary>Each file is read to its end, from the last one back, up to the first with an event. No event is due, so none is judged.</summary>
    [Theory]
    [InlineData("", "end")]
    [InlineData("1/2 | 3", "open 1, next, next, next, end")]
    [InlineData("1//", "open 2, next, open 1, next, open 0, next, next, end")]
    [InlineData("/", "open 1, next, open 0, next, end")]
    [InlineData("2-t 1-o", "open 0, next, next, end")]
    // No file before the one with the last event is needed.
    [InlineData("!ChangedOrGone/1", "open 1, next, next, end")]
    public void Play_AtTheNewestEvent_EndsWithoutAnItem(string list, string expected) =>
        Play(list, new Start.Newest()).ShouldBe(expected);

    /// <summary>
    /// If several files cannot be read, the group decides, and then the place in the list. Behind one that has changed or gone, or has another schema or
    /// codec, a new start is looked for.
    /// </summary>
    [Theory]
    [InlineData("1/!Damaged", "open 1, open 0, next, next, FileUnreadable .., end")]
    [InlineData("1/2!Damaged", "open 1, next, next, FileUnreadable .., end")]
    [InlineData("!Damaged/!InArchiveTier", "open 1, open 0, FileUnreadable .., end")]
    [InlineData("!Damaged/!CannotBeUsed", "open 1, open 0, failed in 1: CannotBeUsed of file 1")]
    [InlineData("!SomebodyHasToAct/!Damaged", "open 1, open 0, failed in 0: SomebodyHasToAct of file 0")]
    [InlineData("!RequestFailed/!Damaged", "open 1, open 0, failed in 0: RequestFailed of file 0")]
    [InlineData("!SomebodyHasToAct/!ChangedOrGone", "open 1, open 0, failed in 1: ChangedOrGone of file 1")]
    [InlineData("!ChangedOrGone/!SomebodyHasToAct", "open 1, open 0, open 1, failed in 0: ChangedOrGone of file 0")]
    // The first in the list decides, so the new start is looked for right behind that one.
    [InlineData("!ChangedOrGone/!ChangedOrGone", "open 1, open 0, open 1, failed in 0: ChangedOrGone of file 0")]
    [InlineData("!SomebodyHasToAct/!RequestFailed", "open 1, open 0, failed in 0: SomebodyHasToAct of file 0")]
    [InlineData("!RequestFailed/!SomebodyHasToAct", "open 1, open 0, failed in 0: RequestFailed of file 0")]
    [InlineData("1/2!RequestFailed", "open 1, next, next, failed in 1: RequestFailed of file 1")]
    [InlineData(
        "5!CannotBeUsed/",
        "open 1, next, open 0, next, next, open 1, next, failed in 0: CannotBeUsed of file 0"
    )]
    // Without memory, nothing goes on, whatever was met before.
    [InlineData("1/!NoMemory", "open 1, failed in 1: NoMemory of file 1")]
    [InlineData("1!NoMemory/!ChangedOrGone", "open 1, open 0, next, next, failed in 0: NoMemory of file 0")]
    public void Play_AtTheNewestEvent_AFileBehindItFails(string list, string expected) =>
        Play(list, new Start.Newest()).ShouldBe(expected);

    /// <summary>
    /// However files fail, no start asks for one of them without end: twice at most if the search goes back first, and otherwise once.
    /// </summary>
    [Theory]
    [InlineData("earliest", 1)]
    [InlineData("time", 1)]
    [InlineData("offset", 1)]
    [InlineData("number", 2)]
    [InlineData("newest", 2)]
    public void Play_AnyThreeFiles_AsksForEachNoMoreOftenThanThis(string from, int most)
    {
        Start start = from switch
        {
            "time" => AtTime(5000),
            "offset" => AtOffset("at 5"),
            "number" => new Start.AtNumber(5),
            "newest" => new Start.Newest(),
            _ => new Start.Earliest(),
        };
        string[] failures = [.. Enum.GetNames<FailureKind>().Select(kind => $"!{kind}")];
        string[] files = ["", "4", "5", "9", .. failures, .. failures.Select(failure => $"4{failure}")];
        int seen = 0;

        foreach (string first in files)
        {
            foreach (string second in files)
            {
                foreach (string third in files)
                {
                    string[] asked =
                    [
                        .. Play($"{first}/{second}/{third}", start)
                            .Split(", ")
                            .Where(step => step.StartsWith("open ", StringComparison.Ordinal)),
                    ];
                    int often = asked.CountBy(step => step).Max(file => file.Value);
                    often.ShouldBeLessThanOrEqualTo(most, $"{first}/{second}/{third}");
                    seen = Math.Max(seen, often);
                }
            }
        }

        // So the bound is no higher than it has to be.
        seen.ShouldBe(most);
    }

    private static Start.AtTime AtTime(long milliseconds) =>
        new Start.AtTime(FileSketch.Moment.AddMilliseconds(milliseconds));

    /// <summary>
    /// The first event at that time or later is due, and every one behind it, also if its own time goes back. Every file before it is read.
    /// </summary>
    [Theory]
    [InlineData("", "end")]
    [InlineData("4 5 6", "open 0, next, give 5 6, next, end")]
    [InlineData("4 | | 6 7@1000", "open 0, next, next, next, give 6 7, next, end")]
    [InlineData("1 2 4/5", "open 0, next, next, open 1, next, give 5, next, end")]
    [InlineData("4 7@5000", "open 0, next, give 7, next, end")]
    [InlineData("4", "open 0, next, next, end")]
    // A file may begin with a lower number while nothing is due yet, and no gap comes before the first event that is.
    [InlineData("4/2/9", "open 0, next, next, open 1, next, next, open 2, next, give 9, next, end")]
    // From there on, all is as in any other read.
    [InlineData("1 5/7", "open 0, next, give 5, next, open 1, next, gap 5..7, give 7, next, end")]
    public void Play_AtATime_BeginsWithTheFirstEventFromThenOn(string list, string expected) =>
        Play(list, AtTime(5000)).ShouldBe(expected);

    /// <summary>A program can name a time between two milliseconds. An event at the one before is not due (ITEM-19).</summary>
    [Fact]
    public void Play_AtATimeBetweenTwoMilliseconds_LeavesTheOneBeforeOut() =>
        Play("5@5000 6@5001", new Start.AtTime(FileSketch.Moment.AddMilliseconds(5000.5)))
            .ShouldBe("open 0, next, give 6, next, end");

    /// <summary>Up to the event that is due, each number has to rise in its file and each time has to be good. The offset doesn't count yet.</summary>
    [Theory]
    [InlineData("4 4 5/9", "next, open 1, next, failed in 0: SequenceNumberNotRising at 0:1 with 4, new start at 9")]
    [InlineData(
        "4 | 3 5/9",
        "next, next, open 1, next, failed in 0: SequenceNumberNotRising at 1:0 with 3, new start at 9"
    )]
    [InlineData("2 4 3/9", "next, open 1, next, failed in 0: SequenceNumberNotRising at 0:2 with 3, new start at 9")]
    [InlineData("4 3@5000/9", "next, open 1, next, failed in 0: SequenceNumberNotRising at 0:1 with 3, new start at 9")]
    [InlineData("4-t 5/9", "next, open 1, next, failed in 0: EnqueuedTimeUnusable at 0:0 with 4, new start at 9")]
    [InlineData("4-o 5", "next, give 5, next, end")]
    [InlineData("4 5-o/9", "next, open 1, next, failed in 0: OffsetUnusable at 0:1 with 5, new start at 9")]
    [InlineData(
        "4 5 5/9",
        "next, give 5, open 1, next, failed in 0: SequenceNumberNotRising at 0:2 with 5, new start at 9"
    )]
    [InlineData("4!Damaged/9", "next, next, open 1, next, failed in 0: Damaged of file 0, new start at 9")]
    [InlineData("4!RequestFailed/9", "next, next, failed in 0: RequestFailed of file 0")]
    public void Play_AtATime_AFaultBeforeIt_EndsTheRead(string list, string expected) =>
        Play(list, AtTime(5000)).ShouldBe($"open 0, {expected}");

    private static Start AtOffset(string start)
    {
        string[] words = start.Split(' ');
        long? number = words.Length > 2 ? long.Parse(words[2], CultureInfo.InvariantCulture) : null;
        string offset = FileSketch.OffsetOf(words[1]);
        return words[0] is "at" ? new Start.AtOffset(offset, number) : new Start.AfterOffset(offset, number);
    }

    /// <summary>The start is in the words "at" or "after", the number whose offset it is, and the number that it asks for, if any.</summary>
    [Theory]
    [InlineData("at 5", "4 5 6", "next, give 5 6, next, end")]
    [InlineData("at 5", "4 | 5/6", "next, next, give 5, next, open 1, next, give 6, next, end")]
    // Nothing else is looked at before it: no number, no time, no offset.
    [InlineData("at 5", "9 8-t 7-o 5 6", "next, give 5 6, next, end")]
    // An offset can come again. The first one counts, or the first one with that number.
    [InlineData("at 5", "3#5 5", "next, give 3 5, next, end")]
    [InlineData("at 5 5", "3#5 5 6", "next, give 5 6, next, end")]
    [InlineData("after 5", "4 5 6", "next, give 6, next, end")]
    [InlineData("after 5", "4 5 | 6", "next, next, give 6, next, end")]
    [InlineData("after 5", "4 5", "next, next, end")]
    // What follows is compared with the event after which the read starts.
    [InlineData("after 5", "4 5/7", "next, next, open 1, next, gap 5..7, give 7, next, end")]
    [InlineData(
        "after 5",
        "4 5/3@6000",
        "next, next, open 1, next, failed in 1: SequenceNumberNotRising at 0:0 with 3, begins again at 3"
    )]
    // Not with one that the search has only passed over.
    [InlineData("at 5", "1/5", "next, next, open 1, next, give 5, next, end")]
    public void Play_AtAnOffset_BeginsThere(string start, string list, string expected) =>
        Play(list, AtOffset(start)).ShouldBe($"open 0, {expected}");

    /// <summary>The event that is found has to be good, also for a start after it. Then a new start is looked for, as behind every such file.</summary>
    [Theory]
    [InlineData("at 5", "5-t/9", "0: EnqueuedTimeUnusable at 0:0 with 5")]
    [InlineData("after 5", "4 5-t/9", "0: EnqueuedTimeUnusable at 0:1 with 5")]
    public void Play_AtAnOffset_TheEventItselfIsAtFault_EndsTheRead(string start, string list, string expected) =>
        Play(list, AtOffset(start)).ShouldBe($"open 0, next, open 1, next, failed in {expected}, new start at 9");

    /// <summary>
    /// The event can be in a later file. Of the failures that prevent a file from being read, only a request that has failed for good or a lack of memory
    /// ends the search. Otherwise the search passes over the file.
    /// </summary>
    [Fact]
    public void Play_AtAnOffset_AFileThatFails_IsPassedOverUnlessARequestOrMemoryFailed()
    {
        List<FailureKind> ends = [];
        foreach (FailureKind kind in Enum.GetValues<FailureKind>())
        {
            string atOnce = Play($"!{kind}/5", AtOffset("at 5"));
            string later = Play($"4!{kind}/5", AtOffset("at 5"));
            string never = Play($"!{kind}/4", AtOffset("at 5"));

            if (never.Contains("not found", StringComparison.Ordinal))
            {
                atOnce.ShouldBe("open 0, open 1, next, give 5, next, end");
                later.ShouldBe("open 0, next, next, open 1, next, give 5, next, end");
                never.ShouldBe("open 0, open 1, next, next, not found, 1 unread: 0, other ");
                continue;
            }
            ends.Add(kind);
            string failed = $"failed in 0: {kind} of file 0";
            (atOnce, later, never).ShouldBe(
                ($"open 0, {failed}", $"open 0, next, next, {failed}", $"open 0, {failed}")
            );
        }
        ends.ShouldBe([FailureKind.RequestFailed, FailureKind.NoMemory], ignoreOrder: true);
    }

    /// <summary>It says which files it could not read, and the first other event with this offset, also if that was in one of those files.</summary>
    [Theory]
    [InlineData("at 5", "", "not found, 0 unread: , other ")]
    [InlineData("at 5", "4/6", "open 0, next, next, open 1, next, next, not found, 0 unread: , other ")]
    [InlineData("after 5", "4", "open 0, next, next, not found, 0 unread: , other ")]
    [InlineData("at 5 9", "5/6#5", "open 0, next, next, open 1, next, next, not found, 0 unread: , other 5")]
    [InlineData(
        "at 5 9",
        "3!Damaged/5!Damaged",
        "open 0, next, next, open 1, next, next, not found, 2 unread: 0 1, other 5"
    )]
    // The last file fails before it is open.
    [InlineData("at 5", "4/!ChangedOrGone", "open 0, next, next, open 1, not found, 1 unread: 1, other ")]
    public void Play_AtAnOffsetThatIsNowhere_SaysWhatItHasMet(string start, string list, string expected) =>
        Play(list, AtOffset(start)).ShouldBe(expected);

    /// <summary>An offset is the hub's own word. Nobody says that small and capital letters are the same in it.</summary>
    [Fact]
    public void Play_AtAnOffset_OtherLettersAreAnotherOffset() =>
        Play("5", new Start.AtOffset("OFFSET OF 5")).ShouldContain("not found");

    /// <summary>All are counted, and the first hundred are named.</summary>
    [Fact]
    public void NotFound_MoreFilesThanAreNamed_CountsThemAll()
    {
        FilesSteps<string> steps = new(files: 102, AtOffset("at 5"));
        for (int file = 0; file < 102; file++)
        {
            steps.IsSearching.ShouldBeTrue();
            steps.Fails(FailureKind.Damaged, "");
        }

        OffsetSearch search = steps.NotFound.ShouldNotBeNull();
        search.UnreadCount.ShouldBe(102);
        search.Unread.ToArray().ShouldBe(Enumerable.Range(0, 100));
    }

    /// <summary>It is so until the event is found. While a new start is looked for, it is not.</summary>
    [Fact]
    public void IsSearching_UntilTheEventIsFound_IsSo()
    {
        new FilesSteps<string>(files: 1, new Start.Earliest()).IsSearching.ShouldBeFalse();
        foreach (Start start in new[] { AtTime(5000), AtOffset("at 5") })
        {
            FilesSteps<string> steps = new(files: 2, start);
            steps.IsSearching.ShouldBeTrue();
            steps.Opened();
            steps.Block(new Events(FileSketch.Of("4").Blocks[0]), block: 0);
            steps.IsSearching.ShouldBeTrue();
            steps.Block(new Events(FileSketch.Of("5").Blocks[0]), block: 1);
            steps.IsSearching.ShouldBeFalse();

            FilesSteps<string> atFault = new(files: 2, start);
            atFault.Opened();
            // The first has the time and no offset, the second has the offset and no time.
            atFault.Block(new Events(FileSketch.Of("5-o 5-t").Blocks[0]), block: 0);
            (atFault.Step, atFault.IsSearching).ShouldBe((FilesStep.OpenFile, false));
        }
    }

    /// <summary>On the way back it is so too. The search for a number is over at its event, and that for the newest one at the end of its file.</summary>
    [Fact]
    public void IsSearching_FromTheLastFileBack_IsSoUntilTheEnd()
    {
        Events later = new(FileSketch.Of("9").Blocks[0]);
        FilesSteps<string> number = new(files: 2, new Start.AtNumber(5));
        number.IsSearching.ShouldBeTrue();
        number.Opened();
        number.Block(later, block: 0);
        (number.Step, number.IsSearching).ShouldBe((FilesStep.OpenFile, true));
        number.Opened();
        number.Block(later, block: 0);
        (number.Step, number.IsSearching).ShouldBe((FilesStep.GiveGap, false));

        FilesSteps<string> newest = new(files: 1, new Start.Newest());
        newest.IsSearching.ShouldBeTrue();
        newest.Opened();
        newest.Block(later, block: 0);
        (newest.Step, newest.IsSearching).ShouldBe((FilesStep.NextBlock, true));
        newest.EndOfFile();
        (newest.Step, newest.IsSearching).ShouldBe((FilesStep.End, false));

        // From one file to the one before, it goes on. Behind the fault that decides, a new start is looked for, and that is another search.
        FilesSteps<string> failing = new(files: 2, new Start.Newest());
        failing.Opened();
        failing.EndOfFile();
        (failing.Step, failing.File, failing.IsSearching).ShouldBe((FilesStep.OpenFile, 0, true));
        failing.Fails(FailureKind.Damaged, "");
        (failing.Step, failing.IsSearching).ShouldBe((FilesStep.GiveGap, false));

        FilesSteps<string> gone = new(files: 2, new Start.Newest());
        gone.Opened();
        gone.EndOfFile();
        gone.Fails(FailureKind.ChangedOrGone, "");
        (gone.Step, gone.File, gone.IsSearching).ShouldBe((FilesStep.OpenFile, 1, false));

        foreach (Start start in new Start[] { new Start.AtNumber(5), new Start.Newest() })
        {
            FilesSteps<string> lacks = new(files: 2, start);
            lacks.Fails(FailureKind.NoMemory, "");
            (lacks.Step, lacks.File, lacks.IsSearching).ShouldBe((FilesStep.Failed, 1, false));
        }
    }

    /// <summary>The event after which a read starts is not given, so its time doesn't count for the merge time of those that are (MERGE-2).</summary>
    [Fact]
    public void GreatestBefore_AfterAnOffset_IsNotThatOfItsEvent()
    {
        FilesSteps<string> steps = new(files: 1, AtOffset("after 5"));
        steps.Opened();

        steps.Block(new Events(FileSketch.Of("4@8000 5@9000 6@7000").Blocks[0]), block: 0);

        (steps.Step, steps.First, steps.Count, steps.GreatestBefore).ShouldBe((FilesStep.GiveEvents, 2, 1, null));
    }

    [Fact]
    public void FilesSteps_AStartThatTheyDoNotKnow_IsAnError() =>
        Should
            .Throw<ArgumentException>(() =>
                new FilesSteps<string>(
                    files: 1,
                    new Start.Resume(
                        new Reference(new EventPosition(5, FileSketch.Moment), "a"),
                        IsDue: false,
                        MergeTime: null,
                        PastUnreadable: false
                    )
                )
            )
            .ParamName.ShouldBe("start");

    /// <summary>The greatest time so far goes on from block to block and from file to file.</summary>
    [Fact]
    public void GreatestBefore_TimesThatGoBack_StaysTheGreatest()
    {
        FilesSteps<string> steps = new(files: 2, new Start.Earliest());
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
        FilesSteps<string> steps = new(files: 1, new Start.Earliest());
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
            FilesSteps<string> steps = new(files: 2, new Start.Earliest());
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
        FilesSteps<string> steps = new(files: 2, new Start.Earliest());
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

    /// <summary>A search can go through all events that a partition has.</summary>
    [Theory]
    [InlineData("time")]
    [InlineData("offset")]
    [InlineData("number")]
    [InlineData("newest")]
    public void Block_WhileItSearches_AllocatesNothing(string searched)
    {
        EventFields[] events = FileSketch.Of("1 2 3 4 5 6 7 8").Blocks[0];
        FilesSteps<string> steps = new(
            files: 1,
            searched switch
            {
                "time" => AtTime(1_000_000),
                "offset" => AtOffset("at 9"),
                "number" => new Start.AtNumber(long.MaxValue),
                _ => new Start.Newest(),
            }
        );
        steps.Opened();
        long first = 1;

        long allocated = Allocations.InRounds(100, () =>
        {
            for (int place = 0; place < events.Length; place++)
            {
                events[place] = events[place] with { Number = first++ };
            }
            steps.Block(new Events(events), block: 0);
        });

        allocated.ShouldBe(0);
        (steps.Step, steps.IsSearching).ShouldBe((FilesStep.NextBlock, true));
    }

    /// <summary>Every event of a partition passes here.</summary>
    [Fact]
    public void Block_OnceWarm_AllocatesNothing()
    {
        const int Rounds = 100;
        EventFields[] events = FileSketch.Of("1 2 3 4 5 6 7 8").Blocks[0];
        FilesSteps<string> steps = new(files: 1, new Start.Earliest());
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
