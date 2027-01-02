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
    internal readonly struct Events(EventFields[] all) : IBlockEvents
    {
        public int Count => all.Length;

        public EventFields this[int place] => all[place];

        public string OffsetAt(int place) => all[place].Offset;
    }

    /// <summary>
    /// Plays a list of files, and writes down each thing that the steps ask for and give, and how they end. A file is in the words of
    /// <see cref="FileSketch"/>, and <c>/</c> stands between two. Before it can stand what comes of the requests for it, one after the other: with a <c>?</c>,
    /// that one fails for good, with a <c>+</c>, it does so behind the first block, and with a <c>*</c>, it brings the file. All behind these bring it, with what is
    /// wrong with it.
    /// </summary>
    /// <param name="list">The files.</param>
    /// <param name="start">Where the read starts. At the earliest event if it is left out.</param>
    /// <param name="searched">
    /// Gets the place of each file that is asked for before the first event or gap item, and before the read has a fault.
    /// The search for a new start behind a fault isn't in it.
    /// </param>
    /// <param name="failed">Gets the place of each file whose request fails before then.</param>
    /// <param name="given">The rules, if they aren't those for a start.</param>
    internal static string Play(
        string list,
        Start? start = null,
        List<int>? searched = null,
        List<int>? failed = null,
        FilesSteps<string>? given = null
    )
    {
        string[] words = list.Length == 0 ? [] : list.Split('/');
        FileSketch[] files = [.. words.Select(word => FileSketch.Of(word.TrimStart('?', '*', '+')))];
        int[] requests = new int[words.Length];
        FilesSteps<string> steps = given ?? new(files.Length, start ?? new Start.Earliest());
        List<string> seen = [];
        int block = 0;
        bool breaksOff = false;
        // From the earliest event, nothing is looked for.
        bool hasSearch = steps.IsSearching;
        bool hasGiven = !hasSearch;
        while (true)
        {
            seen.Count.ShouldBeLessThan(1000, "the steps go round in a circle");
            CheckStart(steps, hasSearch);
            FileSketch? file = steps.File < files.Length ? files[steps.File] : null;
            switch (steps.Step)
            {
                case FilesStep.OpenFile:
                    seen.Add($"open {steps.File}");
                    block = 0;
                    if (!hasGiven && steps.Failure is null)
                    {
                        searched?.Add(steps.File);
                    }
                    int request = requests[steps.File]++;
                    char sign = words[steps.File]
                        .TakeWhile(one => one is '?' or '*' or '+')
                        .ElementAtOrDefault(request);
                    breaksOff = sign is '+';
                    if (sign is '?')
                    {
                        Fails(FailureKind.RequestFailed, $"request {request + 1} for file {steps.File}");
                    }
                    else if (file is { Blocks.Length: 0, Failure: FailureKind closed })
                    {
                        Fails(closed, $"file {steps.File}");
                    }
                    else
                    {
                        steps.Opened();
                    }
                    break;
                case FilesStep.NextBlock:
                    seen.Add("next");
                    if (breaksOff && block == 1)
                    {
                        Fails(FailureKind.RequestFailed, $"request {requests[steps.File]} for file {steps.File}");
                    }
                    else if (block < file?.Blocks.Length)
                    {
                        steps.Block(new Events(file.Blocks[block]), block);
                        block++;
                    }
                    else if (file?.Failure is FailureKind broken)
                    {
                        Fails(broken, $"file {steps.File}");
                    }
                    else
                    {
                        steps.EndOfFile();
                    }
                    break;
                case FilesStep.GiveGap:
                    seen.Add(Written(steps.Gap));
                    hasGiven = true;
                    steps.GoOn();
                    break;
                case FilesStep.GiveEvents:
                    IEnumerable<long> numbers = file.ShouldNotBeNull()
                        .Blocks[block - 1]
                        .Skip(steps.First)
                        .Take(steps.Count)
                        .Select(one => one.Number);
                    seen.Add($"give {string.Join(' ', numbers)}");
                    hasGiven = true;
                    steps.GoOn();
                    break;
                default:
                    steps.IsSearching.ShouldBeFalse();
                    seen.Add(
                        steps.Step is FilesStep.End ? "end"
                        : steps.NotFound is OffsetSearch search
                            ? $"not found, {search.UnreadCount} unread: {string.Join(' ', search.Unread.ToArray())}, other {search.OtherNumber}"
                        : steps.Mismatch is Mismatch mismatch ? Written(mismatch)
                        : Written(steps.Failure.ShouldNotBeNull())
                    );
                    return string.Join(", ", seen);
            }
        }

        void Fails(FailureKind kind, string error)
        {
            if (kind is FailureKind.RequestFailed && !hasGiven && steps.Failure is null)
            {
                failed?.Add(steps.File);
            }
            steps.Fails(kind, error);
        }
    }

    /// <summary>A search is over, and the read goes on. Then the start is found, unless the search has only gone back to an event of another history.</summary>
    private static void CheckStart(FilesSteps<string> steps, bool hasSearch)
    {
        bool goesOn =
            steps.Step is FilesStep.OpenFile or FilesStep.NextBlock or FilesStep.GiveEvents
            && steps is { IsSearching: false, Failure: null, Mismatch: null, NotFound: null };
        if (hasSearch && goesOn)
        {
            steps.HasFoundStart.ShouldBe(steps.CheckpointEnd?.Step is not CheckpointStep.OtherHistory);
        }
    }

    private static string Written(Gap gap)
    {
        string name = gap.Reason is GapReason.FilesContinuityUnproven ? "gap" : $"{gap.Reason}";
        string start = gap.Requested is long number ? $" for {number}" : "";
        return $"{name} {gap.LastKnown?.SequenceNumber}..{gap.NextFound?.SequenceNumber}{start}";
    }

    private static string Written(Mismatch mismatch)
    {
        EventPosition found = mismatch.Found.Position;
        return $"mismatch {found.SequenceNumber}@{(found.EnqueuedTime - FileSketch.Moment).TotalMilliseconds}";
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

    /// <summary>The first event of later files is compared with the last one of the read, as from one file to the next. Here that is event 2.</summary>
    [Theory]
    [InlineData("", "end")]
    [InlineData("3/4", "open 0, next, give 3, next, open 1, next, give 4, next, end")]
    [InlineData("5", "open 0, next, gap 2..5, give 5, next, end")]
    [InlineData("/5", "open 0, next, open 1, next, gap 2..5, give 5, next, end")]
    [InlineData("2", "open 0, next, failed in 0: SequenceNumberNotRising at 0:0 with 2")]
    [InlineData("3 | 3", "open 0, next, give 3, next, failed in 0: SequenceNumberNotRising at 1:0 with 3")]
    public void Play_BehindAnEvent_GoesOnAsFromFileToFile(string list, string expected) =>
        Play(list, given: new FilesSteps<string>(list.Length == 0 ? 0 : list.Split('/').Length, BehindEvent(2)))
            .ShouldBe(expected);

    private static ReadPlace BehindEvent(long number) =>
        new(FileSketch.Of($"{number}").Blocks[0][0].Position.ShouldNotBeNull(), FileSketch.Moment.AddSeconds(number));

    /// <summary>A later event with a lower number names no new start of its own then. An event behind the file still can.</summary>
    [Theory]
    [InlineData("5/2@5001", "")]
    [InlineData("5/2@5001/9", ", new start at 9")]
    public void Play_TheNumbersBeginAgainInAReadThatAlsoUsesTheHub_ThatIsNoNewStart(string list, string expected)
    {
        int files = list.Split('/').Length;

        string seen = Play(list, given: new FilesSteps<string>(files, new Start.Earliest()) { AlsoUsesHub = true });

        seen.ShouldEndWith($"failed in 1: SequenceNumberNotRising at 0:0 with 2{expected}");
    }

    /// <summary>The merge time goes on from that of the last event, also if that was not its own time.</summary>
    [Fact]
    public void GreatestBefore_BehindAnEvent_IsItsMergeTime()
    {
        DateTimeOffset greatest = FileSketch.Moment.AddSeconds(9);
        FilesSteps<string> steps = new(files: 1, BehindEvent(2) with { MergeTime = greatest });
        steps.Opened();

        steps.Block(new Events(FileSketch.Of("3").Blocks[0]), block: 0);

        (steps.Step, steps.GreatestBefore).ShouldBe((FilesStep.GiveEvents, greatest));
    }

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
    // No file has an event, so nothing shows that the start is missing.
    [InlineData("/", "open 1, next, open 0, next, open 1, next, end")]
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
    // What is wrong with a later file comes when the read gets there.
    [InlineData(
        "6/!Damaged",
        "open 1, open 0, next, StartUnavailable ..6 for 5, give 6, next, open 1, failed in 1: Damaged of file 1"
    )]
    [InlineData(
        "6/!ChangedOrGone",
        "open 1, open 0, next, StartUnavailable ..6 for 5, give 6, next, open 1, failed in 1: ChangedOrGone of file 1"
    )]
    [InlineData(
        "6/!InArchiveTier",
        "open 1, open 0, next, StartUnavailable ..6 for 5, give 6, next, open 1, failed in 1: InArchiveTier of file 1"
    )]
    [InlineData(
        "6/!SomebodyHasToAct",
        "open 1, open 0, next, StartUnavailable ..6 for 5, give 6, next, open 1, failed in 1: SomebodyHasToAct of file 1"
    )]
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
    // The event with the number is good, and comes before the fault behind it.
    [InlineData("5 6-o", "open 0, next, give 5, failed in 0: OffsetUnusable at 0:1 with 6")]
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

    /// <summary>
    /// A fault on the way forward doesn't end the search while a later file, whose request failed on the way back, can still rule out the file that has it. These
    /// are asked for from the front, each once more (decision 0130, point 8).
    /// </summary>
    [Theory]
    // It begins low enough, so the file with the fault isn't needed.
    [InlineData("!ChangedOrGone/?4 5", "open 1, open 0, open 0, open 1, next, give 5, next, end")]
    [InlineData("!Damaged/?5", "open 1, open 0, open 0, open 1, next, give 5, next, end")]
    // A request that fails again is such a fault too.
    [InlineData("!RequestFailed/?4 5", "open 1, open 0, open 0, open 1, next, give 5, next, end")]
    // So is a number that doesn't rise.
    [InlineData("4 3/?4 5", "open 1, open 0, next, open 1, next, give 5, next, end")]
    // Behind it, the search can still go on to a later file.
    [InlineData(
        "!Damaged/?4/7",
        "open 2, next, open 1, open 0, open 0, open 1, next, next, open 2, next, give 7, next, end"
    )]
    // Two faults, one after the other.
    [InlineData(
        "!ChangedOrGone/?4 3/?5",
        "open 2, open 1, open 0, open 0, open 1, next, open 2, next, give 5, next, end"
    )]
    // It begins too high or has no event, so it rules nothing out. The next one can.
    [InlineData("!Damaged/?9/?4 5", "open 2, open 1, open 0, open 0, open 1, next, open 2, next, give 5, next, end")]
    [InlineData("!Damaged/?/?4 5", "open 2, open 1, open 0, open 0, open 1, next, open 2, next, give 5, next, end")]
    [InlineData(
        "!Damaged/!RequestFailed/?4 5",
        "open 2, open 1, open 0, open 0, open 1, open 2, next, give 5, next, end"
    )]
    // The search ends at the first event that is due, and never goes back, although the numbers overlap here.
    [InlineData(
        "!ChangedOrGone/?4 5/?3@9000 6",
        "open 2, open 1, open 0, open 0, open 1, next, give 5, next, open 2, next, failed in 2: SequenceNumberNotRising at 0:0 with 3, begins again at 3"
    )]
    public void Play_AtANumber_AFaultBeforeAFileThatFailedOnce_CountsOnlyIfThatRulesNothingOut(
        string list,
        string expected
    ) => Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>If no later file rules it out, the first fault ends the read, whatever the later ones bring. A new start is looked for behind its file.</summary>
    [Theory]
    [InlineData("!InArchiveTier/?9", "open 1, open 0, open 0, open 1, next, failed in 0: InArchiveTier of file 0")]
    [InlineData("!InArchiveTier/?", "open 1, open 0, open 0, open 1, next, failed in 0: InArchiveTier of file 0")]
    [InlineData(
        "!InArchiveTier/!RequestFailed",
        "open 1, open 0, open 0, open 1, failed in 0: InArchiveTier of file 0"
    )]
    [InlineData(
        "4 3/?9",
        "open 1, open 0, next, open 1, next, open 1, next, failed in 0: SequenceNumberNotRising at 0:1 with 3, new start at 9"
    )]
    [InlineData(
        "!Damaged/?/?9",
        "open 2, open 1, open 0, open 0, open 1, next, open 2, next, open 1, next, open 2, next, failed in 0: Damaged of file 0, new start at 9"
    )]
    // A file that failed in another way isn't asked for again.
    [InlineData("!InArchiveTier/!Damaged", "open 1, open 0, open 0, failed in 0: InArchiveTier of file 0")]
    // Without memory, nothing goes on.
    [InlineData("!NoMemory/?4", "open 1, open 0, failed in 0: NoMemory of file 0")]
    [InlineData("!Damaged/?!NoMemory", "open 1, open 0, open 0, open 1, failed in 1: NoMemory of file 1")]
    public void Play_AtANumber_NoLaterFileRulesTheFaultOut_TheFirstOneStands(string list, string expected) =>
        Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>
    /// Before the read says that its start is missing, each later file whose request failed on the way back is asked for again, from the front. If one of them
    /// has failed again and none rules the others out, the first of those errors ends the read (decision 0134, point 1).
    /// </summary>
    [Theory]
    // It holds the start.
    [InlineData("6/?5", "open 1, open 0, next, open 1, next, give 5, next, end")]
    // It begins low enough, so nothing is missing, although no event is due.
    [InlineData("6/?4", "open 1, open 0, next, open 1, next, next, end")]
    // However many there are, each is asked for.
    [InlineData(
        "6/?7/?8/?5",
        "open 3, open 2, open 1, open 0, next, open 1, next, open 2, next, open 3, next, give 5, next, end"
    )]
    // All have answered, and none rules anything out.
    [InlineData(
        "6/?7",
        "open 1, open 0, next, open 1, next, StartUnavailable ..6 for 5, open 0, next, give 6, next, open 1, next, give 7, next, end"
    )]
    [InlineData(
        "6/?",
        "open 1, open 0, next, open 1, next, StartUnavailable ..6 for 5, open 0, next, give 6, next, open 1, next, end"
    )]
    // What is wrong with such a file comes when the read gets there.
    [InlineData(
        "6/?!Damaged",
        "open 1, open 0, next, open 1, StartUnavailable ..6 for 5, open 0, next, give 6, next, open 1, failed in 1: Damaged of file 1"
    )]
    [InlineData(
        "6/?!ChangedOrGone",
        "open 1, open 0, next, open 1, StartUnavailable ..6 for 5, open 0, next, give 6, next, open 1, failed in 1: ChangedOrGone of file 1"
    )]
    // One fails again, so nobody knows. Its last request gives the error, and not the one that began the time for the rest of the search.
    [InlineData("6/??7", "open 1, open 0, next, open 1, failed in 1: RequestFailed of request 2 for file 1")]
    [InlineData("6/!RequestFailed", "open 1, open 0, next, open 1, failed in 1: RequestFailed of file 1")]
    // This was its turn, also if the request fails only behind the first block.
    [InlineData(
        "6/?+4 | 5",
        "open 1, open 0, next, open 1, next, next, failed in 1: RequestFailed of request 2 for file 1"
    )]
    [InlineData(
        "6/!RequestFailed/?7",
        "open 2, open 1, open 0, next, open 1, open 2, next, failed in 1: RequestFailed of file 1"
    )]
    [InlineData(
        "6/?7/!RequestFailed",
        "open 2, open 1, open 0, next, open 1, next, open 2, failed in 2: RequestFailed of file 2"
    )]
    [InlineData(
        "6/!RequestFailed/!RequestFailed",
        "open 2, open 1, open 0, next, open 1, open 2, failed in 1: RequestFailed of file 1"
    )]
    // Another one behind it rules them all out.
    [InlineData("6/!RequestFailed/?5", "open 2, open 1, open 0, next, open 1, open 2, next, give 5, next, end")]
    // It begins low enough, so its own fault counts.
    [InlineData("6/?4!Damaged", "open 1, open 0, next, open 1, next, next, failed in 1: Damaged of file 1")]
    // Without memory, nothing goes on.
    [InlineData("6/?!NoMemory", "open 1, open 0, next, open 1, failed in 1: NoMemory of file 1")]
    public void Play_AtANumberThatSeemsMissing_AsksAgainForFilesWhoseRequestFailed(string list, string expected) =>
        Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>
    /// Once all later files have answered, it is certain that the start is missing, and the search is over. So the gap item comes out first, and only then the file with
    /// the event behind it is opened anew. That request can fail too, or the file can have changed since. The read has said what is missing then (ITEM-22).
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Fails_TheFileBehindAMissingStartIsAskedForAnew_EndsTheRead(bool hasChanged)
    {
        FailureKind kind = hasChanged ? FailureKind.ChangedOrGone : FailureKind.RequestFailed;
        FilesSteps<string> steps = new(files: 2, new Start.AtNumber(5));
        steps.Fails(FailureKind.RequestFailed, "the first");
        steps.Opened();
        // The time doesn't follow from the number.
        steps.Block(new Events(FileSketch.Of("6@7250").Blocks[0]), block: 0);
        steps.Opened();
        steps.EndOfFile();
        (steps.Step, steps.IsSearching, steps.Gap).ShouldBe(
            (
                FilesStep.GiveGap,
                false,
                new Gap(
                    GapReason.StartUnavailable,
                    LastKnown: null,
                    new EventPosition(6, FileSketch.Moment.AddMilliseconds(7250)),
                    Requested: 5
                )
            )
        );
        steps.GoOn();
        (steps.Step, steps.File, steps.IsSearching).ShouldBe((FilesStep.OpenFile, 0, false));

        steps.Fails(kind, "anew");

        // Behind a file that has changed, a new start is looked for.
        (steps.Step, steps.IsSearching, steps.Failure).ShouldBe(
            (
                hasChanged ? FilesStep.OpenFile : FilesStep.Failed,
                false,
                new FilesFault<string>(0, kind, "anew", Event: null)
            )
        );
    }

    /// <summary>The read never says that its start is missing if a file begins low enough and answers by the second request, or if one doesn't answer at all.</summary>
    [Fact]
    public void Play_AnyThreeFiles_TheStartIsMissingOnlyIfAllHaveShownIt()
    {
        string[] files =
        [
            "",
            "4",
            "5",
            "6",
            "9",
            "?",
            "?4",
            "?5",
            "?6",
            "?9",
            "!RequestFailed",
            "!Damaged",
            "6!RequestFailed",
        ];
        int missing = 0;
        foreach (string first in files)
        {
            foreach (string second in files)
            {
                foreach (string third in files)
                {
                    string list = $"{first}/{second}/{third}";
                    if (Play(list, new Start.AtNumber(5)).Contains("StartUnavailable", StringComparison.Ordinal))
                    {
                        string[] all = [first, second, third];
                        all.Any(file => file.TrimStart('?') is "4" or "5" or "!RequestFailed").ShouldBeFalse(list);
                        missing++;
                    }
                }
            }
        }
        missing.ShouldBeGreaterThan(100);
    }

    /// <summary>
    /// The event with which the read would begin can't be used. That is a fault of the search, so a later file whose request failed is asked for again first, and can
    /// rule this one out. If a gap item is due before the event, that is settled first, and the fault comes only behind it.
    /// </summary>
    [Theory]
    [InlineData("4 5-o/?4 6", "open 1, open 0, next, open 1, next, give 6, next, end")]
    [InlineData("4 5-t/?4 6", "open 1, open 0, next, open 1, next, give 6, next, end")]
    // It rules nothing out, or fails again. Behind the file with the fault, a new start is looked for.
    [InlineData(
        "5-o/?9",
        "open 1, open 0, next, open 1, next, open 1, next, failed in 0: OffsetUnusable at 0:0 with 5, new start at 9"
    )]
    [InlineData(
        "5-o/!RequestFailed",
        "open 1, open 0, next, open 1, open 1, failed in 0: OffsetUnusable at 0:0 with 5"
    )]
    // No request has failed, so there is nothing to ask again.
    [InlineData(
        "4 5-o/9",
        "open 1, next, open 0, next, open 1, next, failed in 0: OffsetUnusable at 0:1 with 5, new start at 9"
    )]
    // No file begins low enough.
    [InlineData("6-t/?4 8", "open 1, open 0, next, open 1, next, give 8, next, end")]
    [InlineData("6-t/!RequestFailed", "open 1, open 0, next, open 1, failed in 1: RequestFailed of file 1")]
    [InlineData(
        "6-t/?7",
        "open 1, open 0, next, open 1, next, StartUnavailable .. for 5, open 0, next, open 1, next, failed in 0: EnqueuedTimeUnusable at 0:0 with 6, new start at 7"
    )]
    // An event before the start counts by its number alone, also as the first one of its file.
    [InlineData("!Damaged/4-t 5", "open 1, next, give 5, next, end")]
    public void Play_AtANumber_TheEventItselfIsAtFault_AsksAgainFirst(string list, string expected) =>
        Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>
    /// Files whose numbers rise from one to the next: if some requests fail for a moment, the program gets the same as without that (decision 0130, point 9).
    /// Tried with three files, blocks of one good event, and requests that fail before the first block. Only files are made to fail that the search comes to on
    /// its way back, and what the program gets is compared, and not what is asked for.
    /// </summary>
    [Fact]
    public void Play_AtANumber_RequestsThatFailOnce_ChangeNothing()
    {
        string[] endings = ["", "!Damaged", "!ChangedOrGone", "!InArchiveTier", "!CannotBeUsed"];
        int tried = 0;
        // Three places in each file: none of its events, one or two of them, and what is wrong behind them.
        string[][] files =
        [
            .. Enumerable
                .Range(0, 3)
                .Select(place =>
                    (string[])
                        [
                            .. endings.SelectMany(end =>
                                new[] { end, $"{(place * 3) + 1}{end}", $"{(place * 3) + 1} | {(place * 3) + 2}{end}" }
                            ),
                        ]
                ),
        ];
        foreach (string first in files[0])
        {
            foreach (string second in files[1])
            {
                foreach (string third in files[2])
                {
                    for (long number = 1; number <= 9; number += 2)
                    {
                        string expected = Given($"{first}/{second}/{third}", number);
                        for (int fails = 1; fails < 8; fails++)
                        {
                            string list = string.Join(
                                '/',
                                new[] { first, second, third }.Select(
                                    (file, place) => (fails >> place & 1) == 1 ? $"?{file}" : file
                                )
                            );
                            if (!AreAllReached([first, second, third], fails, number))
                            {
                                continue;
                            }
                            Given(list, number).ShouldBe(expected, $"{list} from {number}");
                            tried++;
                        }
                    }
                }
            }
        }
        tried.ShouldBeGreaterThan(10_000);

        // From the last file back, up to the first one that begins low enough and answers. It is worked out here, and not taken from the steps. A file that the
        // search doesn't come to fails only later, and that is another matter.
        static bool AreAllReached(string[] files, int fails, long number)
        {
            for (int place = files.Length - 1; place >= 0 && fails != 0; place--)
            {
                if ((fails >> place & 1) == 1)
                {
                    fails &= ~(1 << place);
                }
                else if (files[place].Length > 0 && files[place][0] - '0' is >= 0 and var begins && begins <= number)
                {
                    break;
                }
            }
            return fails == 0;
        }

        static string Given(string list, long number) =>
            string.Join(
                ", ",
                Play(list, new Start.AtNumber(number))
                    .Split(", ")
                    .Where(step => step is not "next" && !step.StartsWith("open ", StringComparison.Ordinal))
            );
    }

    /// <summary>The request for a file can also fail behind its header, before the first event. The file is asked for again from its beginning then.</summary>
    [Fact]
    public void Fails_BehindABlockWithoutAnEvent_AsksForTheFileAgain()
    {
        FilesSteps<string> steps = new(files: 2, new Start.AtNumber(5));
        steps.Opened();
        steps.Block(new Events([]), block: 0);
        steps.Fails(FailureKind.RequestFailed, "");
        (steps.Step, steps.File).ShouldBe((FilesStep.OpenFile, 0));
        steps.Opened();
        steps.Block(new Events(FileSketch.Of("4").Blocks[0]), block: 0);
        steps.EndOfFile();
        (steps.Step, steps.File).ShouldBe((FilesStep.OpenFile, 1));
        steps.Opened();

        steps.Block(new Events(FileSketch.Of("7").Blocks[0]), block: 0);

        (steps.Step, steps.First, steps.Count).ShouldBe((FilesStep.GiveEvents, 0, 1));
    }

    /// <summary>The time that the rest of a search has after a failed request is over. The error is that of the first one, whatever has been met since.</summary>
    [Theory]
    [InlineData("number")]
    [InlineData("newest")]
    public void SearchTimeIsOver_AfterAFailedRequest_EndsTheReadWithTheFirstOne(string from)
    {
        Start start = from is "number" ? new Start.AtNumber(5) : new Start.Newest();
        for (int more = 0; more < 4; more++)
        {
            FilesSteps<string> steps = new(files: 5, start);
            steps.Fails(FailureKind.RequestFailed, "the first");
            if (more > 0)
            {
                steps.Fails(FailureKind.RequestFailed, "the second");
            }
            if (more > 1)
            {
                steps.Fails(FailureKind.ChangedOrGone, "gone");
            }
            if (more > 2)
            {
                steps.Opened();
            }

            steps.SearchTimeIsOver();

            (steps.Step, steps.IsSearching, steps.Failure).ShouldBe(
                (
                    FilesStep.Failed,
                    false,
                    new FilesFault<string>(4, FailureKind.RequestFailed, "the first", Event: null)
                )
            );
        }
    }

    /// <summary>The first failure can also come on the way forward. The time is over while the file is asked for once more, or while it is read again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SearchTimeIsOver_AfterAFailureOnTheWayForward_EndsTheReadWithIt(bool isOpen)
    {
        FilesSteps<string> steps = new(files: 1, new Start.AtNumber(5));
        steps.Opened();
        steps.Block(new Events(FileSketch.Of("4").Blocks[0]), block: 0);
        steps.Fails(FailureKind.RequestFailed, "the first");
        if (isOpen)
        {
            steps.Opened();
        }
        steps.Step.ShouldBe(isOpen ? FilesStep.NextBlock : FilesStep.OpenFile);

        steps.SearchTimeIsOver();

        (steps.Step, steps.Failure).ShouldBe(
            (FilesStep.Failed, new FilesFault<string>(0, FailureKind.RequestFailed, "the first", Event: null))
        );
    }

    /// <summary>The time ends with the search. From the event at which the read starts, each request has its own again.</summary>
    [Fact]
    public void SearchTimeIsOver_OnceTheStartIsFound_ChangesNothing()
    {
        FilesSteps<string> steps = new(files: 2, new Start.AtNumber(5));
        steps.Fails(FailureKind.RequestFailed, "");
        steps.Opened();
        steps.Block(new Events(FileSketch.Of("5").Blocks[0]), block: 0);
        steps.GoOn();

        // In a build for debugging, that is an error at once.
        _ = Record.Exception(steps.SearchTimeIsOver);

        (steps.Step, steps.Failure).ShouldBe((FilesStep.NextBlock, null));
    }

    /// <summary>Only a request that has failed gives the rest of the search a time of its own, and not a file that can't be read.</summary>
    [Theory]
    [InlineData("number")]
    [InlineData("newest")]
    public void SearchTimeIsOver_AfterOtherFailures_ChangesNothing(string from)
    {
        FilesSteps<string> steps = new(files: 3, from is "number" ? new Start.AtNumber(5) : new Start.Newest());
        steps.Fails(FailureKind.ChangedOrGone, "gone");

        // In a build for debugging, that is an error at once.
        _ = Record.Exception(steps.SearchTimeIsOver);

        (steps.Step, steps.File, steps.IsSearching, steps.Failure).ShouldBe((FilesStep.OpenFile, 1, true, null));
        steps.Fails(FailureKind.RequestFailed, "the first");
        steps.SearchTimeIsOver();
        (steps.Step, steps.Failure?.Error).ShouldBe((FilesStep.Failed, "the first"));
    }

    /// <summary>A fault has been ruled out by a file that was asked for again, and the search goes on for its first event. Its time is still the same one.</summary>
    [Fact]
    public void SearchTimeIsOver_BehindAFaultThatIsRuledOut_EndsTheReadWithTheFailedRequest()
    {
        FilesSteps<string> steps = new(files: 3, new Start.AtNumber(5));
        steps.Opened();
        steps.Block(new Events(FileSketch.Of("7").Blocks[0]), block: 0);
        steps.Fails(FailureKind.RequestFailed, "the first");
        steps.Fails(FailureKind.Damaged, "damaged");
        steps.Fails(FailureKind.Damaged, "damaged");
        steps.Opened();
        steps.Block(new Events(FileSketch.Of("4").Blocks[0]), block: 0);
        (steps.Step, steps.File, steps.IsSearching).ShouldBe((FilesStep.NextBlock, 1, true));

        steps.SearchTimeIsOver();

        (steps.Step, steps.Failure).ShouldBe(
            (FilesStep.Failed, new FilesFault<string>(1, FailureKind.RequestFailed, "the first", Event: null))
        );
    }

    /// <summary>Also while a fault is undecided: nobody knows then whether it would have counted.</summary>
    [Fact]
    public void SearchTimeIsOver_WhileAFaultIsUndecided_EndsTheReadWithTheFailedRequest()
    {
        FilesSteps<string> steps = new(files: 2, new Start.AtNumber(5));
        steps.Fails(FailureKind.RequestFailed, "the first");
        steps.Fails(FailureKind.ChangedOrGone, "gone");
        steps.Fails(FailureKind.ChangedOrGone, "gone");
        (steps.Step, steps.File).ShouldBe((FilesStep.OpenFile, 1));

        steps.SearchTimeIsOver();

        (steps.Step, steps.Failure?.Error).ShouldBe((FilesStep.Failed, "the first"));
    }

    /// <summary>Also while a later file can still show that the start isn't missing.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SearchTimeIsOver_WhileTheStartSeemsMissing_EndsTheReadWithTheFailedRequest(bool isOpen)
    {
        FilesSteps<string> steps = new(files: 2, new Start.AtNumber(5));
        steps.Fails(FailureKind.RequestFailed, "the first");
        steps.Opened();
        steps.Block(new Events(FileSketch.Of("6").Blocks[0]), block: 0);
        if (isOpen)
        {
            steps.Opened();
        }
        (steps.Step, steps.File).ShouldBe((isOpen ? FilesStep.NextBlock : FilesStep.OpenFile, 1));

        steps.SearchTimeIsOver();

        (steps.Step, steps.Failure).ShouldBe(
            (FilesStep.Failed, new FilesFault<string>(1, FailureKind.RequestFailed, "the first", Event: null))
        );
    }

    /// <summary>
    /// All later files have answered, so it is known where the read starts. Its file has to be opened anew, but the time for the search is over with the
    /// search, and a start that was found isn't lost to it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SearchTimeIsOver_WhileTheFoundFileIsOpenedAnew_ChangesNothing(bool isOpen)
    {
        FilesSteps<string> steps = new(files: 2, new Start.AtNumber(5));
        steps.Fails(FailureKind.RequestFailed, "the first");
        steps.Opened();
        steps.Block(new Events(FileSketch.Of("6").Blocks[0]), block: 0);
        steps.Opened();
        steps.IsSearching.ShouldBeTrue();
        steps.EndOfFile();
        (steps.Step, steps.Gap.Reason).ShouldBe((FilesStep.GiveGap, GapReason.StartUnavailable));
        steps.GoOn();
        if (isOpen)
        {
            steps.Opened();
        }
        (FilesStep, int, bool, FilesFault<string>?) before = (
            isOpen ? FilesStep.NextBlock : FilesStep.OpenFile,
            0,
            false,
            null
        );
        (steps.Step, steps.File, steps.IsSearching, steps.Failure).ShouldBe(before);

        // In a build for debugging, that is an error at once.
        _ = Record.Exception(steps.SearchTimeIsOver);

        (steps.Step, steps.File, steps.IsSearching, steps.Failure).ShouldBe(before);
        if (!isOpen)
        {
            steps.Opened();
        }
        steps.Block(new Events(FileSketch.Of("6").Blocks[0]), block: 0);
        // The gap item has come out before, and doesn't come again.
        (steps.Step, steps.First, steps.Count).ShouldBe((FilesStep.GiveEvents, 0, 1));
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
    /// At a number, a file has brought its beginning, and the request for the rest fails on the way forward. It is asked for once more, as a file that has brought
    /// nothing is. A file whose request had failed on the way back has had its turn.
    /// </summary>
    [Theory]
    [InlineData("+4 | 5", "open 0, next, next, open 0, next, next, give 5, next, end")]
    [InlineData(
        "++4 | 5",
        "open 0, next, next, open 0, next, next, failed in 0: RequestFailed of request 2 for file 0"
    )]
    [InlineData("?+4 | 5", "open 0, open 0, next, next, failed in 0: RequestFailed of request 2 for file 0")]
    // The start itself is in the rest.
    [InlineData("1/4/+3 | 5", "open 2, next, next, open 2, next, next, give 5, next, end")]
    // Each file has a turn of its own.
    [InlineData(
        "+3 | 4/*?9",
        "open 1, next, open 0, next, next, open 0, next, next, next, open 1, open 1, next, give 9, next, end"
    )]
    [InlineData(
        "+3 | 4/*+| 9",
        "open 1, next, next, open 0, next, next, open 0, next, next, next, open 1, next, next, open 1, next, next, give 9, next, end"
    )]
    // The second one has only one turn too, whether its requests bring a block before they fail or not.
    [InlineData(
        "+3 | 4/*??9",
        "open 1, next, open 0, next, next, open 0, next, next, next, open 1, open 1, failed in 1: RequestFailed of request 3 for file 1"
    )]
    [InlineData(
        "+3 | 4/*+| 9!RequestFailed",
        "open 1, next, next, open 0, next, next, open 0, next, next, next, open 1, next, next, open 1, next, next, give 9, next, failed in 1: RequestFailed of file 1"
    )]
    [InlineData(
        "+3 | 4/*++| 9",
        "open 1, next, next, open 0, next, next, open 0, next, next, next, open 1, next, next, open 1, next, next, failed in 1: RequestFailed of request 3 for file 1"
    )]
    // Nothing before the file with the start is asked for.
    [InlineData(
        "+4 | 4-t/+4 | 5/9",
        "open 2, next, open 1, next, next, open 1, next, next, give 5, next, open 2, next, gap 5..9, give 9, next, end"
    )]
    public void Play_TheRestOfAFileFailsAtANumber_AsksForItOnceMore(string list, string expected) =>
        Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>
    /// However files fail, no start asks for one of them without end. A search asks for a file twice at most if it goes back and then forward, and otherwise
    /// once. At a number, a file whose request fails on the way forward is asked for once more, so two requests for it can fail in the search. Once the read has
    /// said that its start is missing, it opens the file behind that once more. Behind it, the read or the search for a new start can ask for a file that isn't this one once more.
    /// </summary>
    [Theory]
    [InlineData("earliest", 0, 1, 0)]
    [InlineData("time", 1, 1, 1)]
    [InlineData("offset", 1, 1, 1)]
    [InlineData("number", 3, 4, 2)]
    [InlineData("newest", 1, 2, 1)]
    public void Play_AnyThreeFiles_AsksForEachNoMoreOftenThanThis(
        string from,
        int mostSearched,
        int most,
        int mostFailed
    )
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
        // Requests can also fail and work in turn.
        string[] turns = ["?", "??", "???", "*?", "*??", "?*?", "**?"];
        string[] parts = ["+", "++", "+++", "?+", "*+", "*++", "+?", "+*+"];
        string[] files =
        [
            "",
            "4",
            "5",
            "9",
            .. turns.Select(turn => $"{turn}4"),
            .. turns.Select(turn => $"{turn}9"),
            .. parts.Select(part => $"{part}4 | 5"),
            .. failures,
            .. failures.Select(failure => $"4{failure}"),
        ];
        (int Searched, int All, int Failed) seen = (0, 0, 0);

        foreach (string first in files)
        {
            foreach (string second in files)
            {
                foreach (string third in files)
                {
                    List<int> searched = [];
                    List<int> failed = [];
                    string[] asked =
                    [
                        .. Play($"{first}/{second}/{third}", start, searched, failed)
                            .Split(", ")
                            .Where(step => step.StartsWith("open ", StringComparison.Ordinal)),
                    ];
                    (int Searched, int All, int Failed) often = (
                        searched.CountBy(file => file).Select(file => file.Value).DefaultIfEmpty().Max(),
                        asked.CountBy(step => step).Max(file => file.Value),
                        failed.CountBy(file => file).Select(file => file.Value).DefaultIfEmpty().Max()
                    );
                    often.Searched.ShouldBeLessThanOrEqualTo(mostSearched, $"{first}/{second}/{third}");
                    often.All.ShouldBeLessThanOrEqualTo(most, $"{first}/{second}/{third}");
                    often.Failed.ShouldBeLessThanOrEqualTo(mostFailed, $"{first}/{second}/{third}");
                    seen = (
                        Math.Max(seen.Searched, often.Searched),
                        Math.Max(seen.All, often.All),
                        Math.Max(seen.Failed, often.Failed)
                    );
                }
            }
        }

        // So no bound is higher than it has to be.
        seen.ShouldBe((mostSearched, most, mostFailed));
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
            .Throw<ArgumentException>(() => new FilesSteps<string>(files: 1, null!)) // There is no other kind to try.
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
        const int Rounds = 10;
        // In a single round, the runtime can take memory for itself on this thread. What the steps themselves take, they take in each.
        long least = long.MaxValue;
        for (int round = 0; round < Rounds; round++)
        {
            FilesSteps<string> steps = new(files: 2, new Start.Earliest());
            long before = GC.GetAllocatedBytesForCurrentThread();

            steps.Fails(FailureKind.Damaged, "");
            steps.Opened();
            steps.Block(found, block: 0);

            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            (steps.Step, steps.Failure?.NewStart).ShouldBe((FilesStep.Failed, 9));
            least = Math.Min(least, allocated);
        }
        least.ShouldBe(0);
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
            // No request has failed in a search here.
            ("time is over", steps => steps.SearchTimeIsOver(), []),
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
        // Six steps and six things to tell, less the seven that fit.
        tried.ShouldBe(29);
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
    [InlineData("checkpoint")]
    [InlineData("checkpoint in another history")]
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
                "checkpoint" or "checkpoint in another history" => new Start.Resume(
                    new Reference(
                        new EventPosition(
                            long.MaxValue,
                            FileSketch.Moment.AddSeconds(searched is "checkpoint" ? 8 : -60)
                        ),
                        "none"
                    ),
                    IsDue: true,
                    MergeTime: null,
                    PastUnreadable: false
                ),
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
