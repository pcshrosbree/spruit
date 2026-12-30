using System.Globalization;
using Shouldly;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The search for a checkpoint's event if requests for files fail, and which files are asked for again (decision 0134). The event is number 5, five seconds after
/// the moment of the sketches. A <c>?</c> before a file is a request that fails, and a <c>*</c> one that works; behind the last sign, each one works.
/// </summary>
public sealed class LateAnswerTests
{
    /// <summary>"at" or "after", and "past" if the read goes past files that cannot be read.</summary>
    private static Start.Resume From(string words) =>
        new(
            new Reference(new EventPosition(5, FileSketch.Moment.AddSeconds(5)), FileSketch.OffsetOf("5")),
            IsDue: words.StartsWith("at", StringComparison.Ordinal),
            MergeTime: null,
            PastUnreadable: words.EndsWith("past", StringComparison.Ordinal)
        );

    private static string Play(string words, string list) => FilesStepsTests.Play(list, From(words));

    /// <summary>
    /// The first look has not found the event, so the files whose request failed in it are asked for again, from the last one back. That ends at the first one that
    /// begins with the event's number or a lower one.
    /// </summary>
    [Theory]
    [InlineData("4 5/?7", "open 1, open 0, next, give 5, next, open 1, next, gap 5..7, give 7, next, end")]
    [InlineData("4/?4 5", "open 1, open 0, next, next, open 1, next, give 5, next, end")]
    // The last one answers and settles it. The one before it isn't asked for again.
    [InlineData("4/?9/?4 5", "open 2, open 1, open 0, next, next, open 2, next, give 5, next, end")]
    // It begins too high, so the next one follows.
    [InlineData(
        "4/?4 5/?9",
        "open 2, open 1, open 0, next, next, open 2, next, open 1, next, give 5, next, open 2, next, gap 5..9, give 9, next, end"
    )]
    // File 1 begins early enough, so nothing before it is needed any more, though its request had failed too.
    [InlineData("?1/?4 7", "open 1, open 0, open 1, next, FilesPositionMissing ..7, give 7, next, end")]
    // A file has begun, too late for the event, and then failed. It is asked for before any file in front of it.
    [InlineData("1/+4@9000 | 5", "open 1, next, next, open 1, next, next, give 5, next, end")]
    // Both files fail in the first look, the first one behind its beginning. The last one is asked for first, and rules the other one out, although that holds the event.
    [InlineData(
        "+4 | 5 6/?4 7",
        "open 1, open 0, next, next, open 1, next, FilesPositionMissing ..7, give 7, next, end"
    )]
    public void Play_TheFirstLookFindsNothing_AsksAgainFromTheLastOneBack(string list, string expected) =>
        Play("at", list).ShouldBe(expected);

    /// <summary>
    /// The second look comes to a file whose request failed in the first one, and that hasn't been asked for since: a later one had ended the step before.
    /// </summary>
    [Theory]
    // File 2 answers, begins too late for the event and doesn't hold it. File 1 is asked for on the second look.
    [InlineData(
        "1/?4 5/?3@9000",
        "open 2, open 1, open 0, next, next, open 2, next, next, open 1, next, give 5, next, open 2, next, failed in 2: SequenceNumberNotRising at 0:0 with 3, begins again at 3"
    )]
    // It fails again, so the look goes on with the file before it. On the way forward, it has its turn.
    [InlineData(
        "1/??4 5/?3@9000",
        "open 2, open 1, open 0, next, next, open 2, next, next, open 1, open 1, next, give 5, next, open 2, next, failed in 2: SequenceNumberNotRising at 0:0 with 3, begins again at 3"
    )]
    public void Play_TheSecondLookComesToAFileThatHadFailed_AsksAgain(string list, string expected) =>
        Play("at", list).ShouldBe(expected);

    /// <summary>Before a gap item or a fault comes out, each later file that hasn't answered gets its turn, in their order.</summary>
    [Theory]
    [InlineData("after", "7/??4 5 6", "open 1, open 0, next, open 1, open 0, next, open 1, next, give 6, next, end")]
    [InlineData(
        "after",
        "7/??9",
        "open 1, open 0, next, open 1, open 0, next, open 1, next, FilesPositionMissing 5..7, open 0, next, give 7, next, open 1, next, gap 7..9, give 9, next, end"
    )]
    [InlineData("after", "4 5@6000/??4 5 6", "open 1, open 0, next, open 1, open 1, next, give 6, next, end")]
    [InlineData(
        "after past",
        "!Damaged/7/??4 5 6",
        "open 2, open 1, next, open 0, open 2, open 1, next, open 2, next, give 6, next, end"
    )]
    [InlineData(
        "after",
        "!Damaged/7/??4 5 6",
        "open 2, open 1, next, open 0, open 2, open 1, next, open 2, next, give 6, next, end"
    )]
    // Also behind one that fails again.
    [InlineData(
        "after",
        "7/???/??4 5 6",
        "open 2, open 1, open 0, next, open 2, open 1, open 0, next, open 1, open 2, next, give 6, next, end"
    )]
    public void Play_SomethingSeemsMissing_AsksTheLaterFilesFirst(string words, string list, string expected) =>
        Play(words, list).ShouldBe(expected);

    /// <summary>If one has failed again and none rules it out, the read ends with its error, without an item and without an event.</summary>
    [Theory]
    [InlineData("after", "7/???", "failed in 1: RequestFailed of request 3 for file 1")]
    // Of several, the first one in the list counts, and its last request.
    [InlineData("after", "7/???/???", "failed in 1: RequestFailed of request 3 for file 1")]
    [InlineData("after", "4 5@6000/???", "failed in 1: RequestFailed of request 3 for file 1")]
    // An event with the checkpoint's number that can't be used is no fault of the groups. It comes behind them.
    [InlineData("after", "4 5-t/???", "failed in 1: RequestFailed of request 3 for file 1")]
    [InlineData("after past", "!Damaged/7/???", "failed in 2: RequestFailed of request 3 for file 2")]
    // A fault goes by the three groups, and a failed request is in the second one.
    [InlineData("after", "!Damaged/7/???", "failed in 2: RequestFailed of request 3 for file 2")]
    [InlineData("after", "!SomebodyHasToAct/7/???", "failed in 0: SomebodyHasToAct of file 0")]
    [InlineData("after", "4 3/???", "failed in 0: SequenceNumberNotRising at 0:1 with 3")]
    [InlineData("after", "???/!ChangedOrGone", "failed in 1: ChangedOrGone of file 1")]
    // The same if a number has fallen and what lies behind it never comes.
    [InlineData("at", "+++4 3 | 4/!ChangedOrGone", "failed in 1: ChangedOrGone of file 1")]
    [InlineData("at", "+++4 3 | 4/2@9000/!ChangedOrGone", "failed in 2: ChangedOrGone of file 2")]
    // The files don't only trail if one of them hasn't answered.
    [InlineData("after", "4/???", "failed in 1: RequestFailed of request 3 for file 1")]
    // The first file never answers. The second one brings its beginning in its turn, so the first one no longer matters. Then it breaks off, and that is the error.
    [InlineData("after", "????7/??+3 | 4", "failed in 1: RequestFailed of request 3 for file 1")]
    [InlineData("after past", "????7/??+3 | 4", "failed in 1: RequestFailed of request 3 for file 1")]
    public void Play_AFileFailsAgain_EndsTheReadWithItsError(string words, string list, string expected)
    {
        string all = Play(words, list);

        // Behind a file that can't be used, the search for a new start asks for others, but has no word of its own.
        all.Split(", ")
            .SkipWhile(step => step is "next" || step.StartsWith("open ", StringComparison.Ordinal))
            .ShouldBe([expected], all);
    }

    /// <summary>
    /// The event right behind the checkpoint's comes first in its file, so nothing is missing before it. But it can't be used. That is a fault of the search, like one of
    /// the checkpoint's own event: a later file is asked for again first, and a request that has failed again goes before it.
    /// </summary>
    [Theory]
    [InlineData("6-t/4 7", "FilesPositionMissing 5..7, give 7, next, end")]
    [InlineData("6-t/??4 7", "FilesPositionMissing 5..7, give 7, next, end")]
    [InlineData("6-o/??4 5 6", "give 6, next, end")]
    [InlineData("6-t/???", "failed in 1: RequestFailed of request 3 for file 1")]
    [InlineData("6-t/??9", "failed in 0: EnqueuedTimeUnusable at 0:0 with 6, new start at 9")]
    [InlineData("!Damaged/6-t", "failed in 1: EnqueuedTimeUnusable at 0:0 with 6")]
    // The files show another history, and that goes before it.
    [InlineData("4@16000/6-t", "PositionMismatch 5.., mismatch 4@16000")]
    // Once the checkpoint's event is found, the search is over, whatever the next one is like.
    [InlineData("4 5 6-t/??4 7", "failed in 0: EnqueuedTimeUnusable at 0:2 with 6")]
    public void Play_TheNextEventIsAtFault_AsksTheLaterFilesFirst(string list, string expected)
    {
        string all = Play("after", list);

        string.Join(
                ", ",
                all.Split(", ").SkipWhile(step => step is "next" || step.StartsWith("open ", StringComparison.Ordinal))
            )
            .ShouldBe(expected, all);
    }

    /// <summary>
    /// The numbers fall in the file that the first look has chosen, so no event behind that is the checkpoint's. The look needs nothing more of the file, and a rest that
    /// never comes doesn't matter, unless the way forward goes through it.
    /// </summary>
    [Theory]
    [InlineData("5@6000/4@9000 3@9500 | 8", "mismatch 5@6000")]
    [InlineData("5@6000/++++++4@9000 3@9500 | 8", "mismatch 5@6000")]
    [InlineData(
        "1 7/++++++4@9000 3@9500 | 8",
        "FilesPositionMissing 5..7, give 7, next, open 1, next, failed in 1: SequenceNumberNotRising at 0:0 with 4, begins again at 4"
    )]
    // The number falls in the block that comes in the file's turn. The file has answered then, and is read on to the checkpoint's number.
    [InlineData("?+4 | 4 | 5@6000 6/?!ChangedOrGone", "failed in 0: SequenceNumberNotRising at 1:0 with 4")]
    // The way forward begins in the file. Its rest is asked for twice, and then what is gone behind it goes before that failure.
    [InlineData("++4 3 | 4 5/!ChangedOrGone", "failed in 1: ChangedOrGone of file 1")]
    public void Play_TheNumbersFallInTheChosenFile_ItsRestIsNotNeeded(string list, string expected)
    {
        string all = Play("after", list);

        all.ShouldEndWith(expected, Case.Sensitive);
    }

    /// <summary>
    /// The first look had chosen a file whose rest never comes. Then a later file answers and ends that look, so nobody needs the rest any more: the read ends as if
    /// no request had failed. The error of another file that is still needed counts, also if it came later.
    /// </summary>
    [Theory]
    [InlineData("5@6000/+++++4@9000 | 6/??3@9000 7", "mismatch 5@6000")]
    [InlineData("5@6000/+++++4@9000 | 6/?3@9000 7", "mismatch 5@6000")]
    [InlineData("5@6000/4@9000 | 6/3@9000 7", "mismatch 5@6000")]
    [InlineData("5@6000/+++++4@9000 | 6/?????4/??3@9000 7", "failed in 2: RequestFailed of request 3 for file 2")]
    // The later file begins early enough, so the first one is ruled out, and its error with it.
    [InlineData("+++++3 | 4@9000/??4 6", "FilesPositionMissing 5..6, give 6, next, end")]
    // The way forward goes through the file, so its rest is needed all the same.
    [InlineData("4/+++++4@9000 | 6/??3@9000 7", "failed in 1: RequestFailed of request 3 for file 1")]
    // Nobody has ruled out the first one, and it is the first in the list.
    [InlineData("5@6000/+++++4@9000 | 6/?????7", "failed in 1: RequestFailed of request 3 for file 1")]
    // Both had been chosen by the first look, one after the other, and both lack their rest. Only the second one is still needed.
    [InlineData("5@6000/+++++4@9000 | 6/??+++3@9000 | 7", "failed in 2: RequestFailed of request 3 for file 2")]
    public void Play_ALaterAnswerMakesARestNeedless_ItsFailureDoesNotCount(string list, string expected)
    {
        string all = Play("after", list);

        all.ShouldEndWith(expected, Case.Sensitive);
    }

    /// <summary>
    /// The last file answers only in its turn, and the end is worked out anew from what is known of all others. None of them is opened again for that.
    /// </summary>
    [Fact]
    public void Play_ALateAnswerBehindFilesThatWereLookedThrough_OpensNoneOfThemAgain() =>
        Play("after", "1/2@9000/3@9000/??9")
            .ShouldBe(
                "open 3, open 2, next, next, open 3, open 1, next, open 0, next, next, open 1, next, next, open 3, next, FilesPositionMissing 5..9, give 9, next, end"
            );

    /// <summary>A file that has answered is not asked for again before the read comes to it, however its answer ends.</summary>
    [Theory]
    // It has no event.
    [InlineData(
        "7/?",
        "open 1, open 0, next, open 1, next, open 0, next, FilesPositionMissing 5..7, give 7, next, open 1, next, end"
    )]
    // Its beginning had come before, and now an event behind the checkpoint's.
    [InlineData(
        "7/+4@9000 | 6",
        "open 1, next, next, open 1, next, next, open 0, next, FilesPositionMissing 5..7, give 7, next, open 1, next, failed in 1: SequenceNumberNotRising at 0:0 with 4, begins again at 4"
    )]
    public void Play_AFileHasAnswered_IsNotAskedForAgain(string list, string expected) =>
        Play("after", list).ShouldBe(expected);

    /// <summary>
    /// The same, if any further request for that file would fail. Nothing is read behind a mismatch, so the end alone shows whether the file was asked for once
    /// more.
    /// </summary>
    [Theory]
    [InlineData("5@6000/+*?4@9000 | 6", "open 0, next, PositionMismatch 5.., mismatch 5@6000")]
    [InlineData("4@16000 7/+*?4@9000 | 6", "open 0, next, PositionMismatch 5.., mismatch 4@16000")]
    public void Play_AFileHasAnsweredAndWouldFailNow_ItsFailureIsNotMet(string list, string expected) =>
        Play("after", list).ShouldBe($"open 1, next, next, open 1, next, next, {expected}");

    /// <summary>A late answer moves the beginning. What was met in the files before it counts no longer.</summary>
    [Theory]
    // A number that did not rise. Behind it, no event would be the checkpoint's.
    [InlineData(
        "3 2/??4 5#9",
        "open 1, open 0, next, open 1, open 0, next, next, open 1, next, PositionUnproven ..5, give 5, next, end"
    )]
    // A file that had failed in its turn.
    [InlineData(
        "7/???/??4 9",
        "open 2, open 1, open 0, next, open 2, open 1, open 0, next, open 1, open 2, next, FilesPositionMissing ..9, give 9, next, end"
    )]
    // The file that moves it shows another history too. Its own event is kept in the place of the one before it, so it isn't opened anew.
    [InlineData(
        "1 3@20000/??3 4@16000 7",
        "open 1, open 0, next, next, open 1, open 1, next, PositionMismatch .., mismatch 4@16000"
    )]
    // An event of another history. The first one from the new beginning on is kept in its place, so its file isn't opened anew.
    [InlineData(
        "1 3@20000/??4/??4@16000 7",
        "open 2, open 1, open 0, next, next, open 2, open 1, open 1, next, next, open 2, next, PositionMismatch .., mismatch 4@16000"
    )]
    public void Play_ALateAnswerMovesTheBeginning_ForgetsWhatWasBeforeIt(string list, string expected) =>
        Play("at", list).ShouldBe(expected);

    /// <summary>If the read begins, a later file that hasn't answered doesn't matter yet. It is asked for when the read comes to it.</summary>
    [Theory]
    [InlineData(
        "after",
        "5 6/??7",
        "open 1, open 0, next, give 6, next, open 1, failed in 1: RequestFailed of request 2 for file 1"
    )]
    [InlineData(
        "after",
        "6/??9",
        "open 1, open 0, next, open 1, open 0, next, give 6, next, open 1, next, gap 6..9, give 9, next, end"
    )]
    public void Play_TheReadBegins_LeavesTheLaterFilesForLater(string words, string list, string expected) =>
        Play(words, list).ShouldBe(expected);

    /// <summary>
    /// File 1 answers late, and the way forward begins there. The first event of another history is now in file 2, whose own was not kept: that in file 0 had been the
    /// first. So file 2 is opened anew. That there is another history is certain before, and the program hears it also if opening the file fails.
    /// </summary>
    [Theory]
    [InlineData("", "next, mismatch 4@16000")]
    [InlineData("*?", "failed in 2: RequestFailed of request 2 for file 2")]
    public void Play_ALateAnswerRulesTheFirstOtherHistoryOut_FindsTheNextOne(string requests, string expected) =>
        Play("at", $"1 3@20000/?4/{requests}3@9000 4@16000 7")
            .ShouldBe(
                $"open 2, next, open 1, open 0, next, next, open 1, next, next, PositionMismatch .., open 2, {expected}"
            );

    /// <summary>The same, with the event of another history in the second block of the file that is opened anew.</summary>
    [Fact]
    public void Play_TheNextOtherHistoryIsInALaterBlock_ReadsUpToThere() =>
        Play("at", "1 3@20000/?4/3@9000 | 4@16000 7")
            .ShouldBe(
                "open 2, next, next, open 1, open 0, next, next, open 1, next, next, PositionMismatch .., open 2, next, next, mismatch 4@16000"
            );

    /// <summary>
    /// The files show another history, and a later one hasn't answered. The event can be in that one, so it has its turn before anything is said of a mismatch.
    /// </summary>
    [Theory]
    [InlineData("4@16000 7/??4 5 6", "open 1, next, give 6, next, end")]
    [InlineData("4@16000 7/??9", "open 1, next, PositionMismatch 5.., mismatch 4@16000")]
    [InlineData("4@16000 7/???", "open 1, failed in 1: RequestFailed of request 3 for file 1")]
    public void Play_TheFilesShowAnotherHistory_AsksTheLaterFilesFirst(string list, string expected) =>
        Play("after", list).ShouldBe($"open 1, open 0, next, open 1, {expected}");

    /// <summary>
    /// A file has brought its beginning, and the request for the rest fails on the way forward. It is asked for once more, as a file that has brought nothing is.
    /// </summary>
    [Theory]
    [InlineData(
        "+4 | 5/3@9000",
        "give 5, next, open 1, next, failed in 1: SequenceNumberNotRising at 0:0 with 3, begins again at 3"
    )]
    [InlineData("++4 | 5/3@9000", "failed in 0: RequestFailed of request 2 for file 0")]
    public void Play_TheRestOfAFileFails_AsksForItOnceMore(string list, string expected) =>
        Play("at", list).ShouldBe($"open 1, next, next, open 0, next, next, open 0, next, next, {expected}");

    /// <summary>
    /// The numbers fall in the first file, and its rest never comes. The last file then answers in its turn, and the search is worked out anew. The first file has had its turn, and that was on the
    /// way forward and not in the first look. So nobody asks for it again.
    /// </summary>
    [Fact]
    public void Play_ARestFailedOnTheWayForward_IsNotAskedForOnAWayBack() =>
        Play("at", "+++++4 3 | 4/*?7 8")
            .ShouldBe(
                "open 1, next, open 0, next, next, open 0, next, next, open 1, open 1, next, open 1, next, failed in 0: SequenceNumberNotRising at 0:1 with 3, new start at 7"
            );

    /// <summary>The same at a number. A file whose request had failed on the way back has had its turn.</summary>
    [Theory]
    [InlineData("+4 | 5", "open 0, next, next, open 0, next, next, give 5, next, end")]
    [InlineData(
        "++4 | 5",
        "open 0, next, next, open 0, next, next, failed in 0: RequestFailed of request 2 for file 0"
    )]
    [InlineData("?+4 | 5", "open 0, open 0, next, next, failed in 0: RequestFailed of request 2 for file 0")]
    // Each file has a turn of its own.
    [InlineData(
        "+3 | 4/*?7",
        "open 1, next, open 0, next, next, open 0, next, next, next, open 1, open 1, next, give 7, next, end"
    )]
    // Also if others whose request had failed on the way back lie before it.
    [InlineData(
        "4/?4/??7",
        "open 2, open 1, open 0, next, next, open 1, next, next, open 2, failed in 2: RequestFailed of request 2 for file 2"
    )]
    public void Play_TheRestOfAFileFailsAtANumber_AsksForItOnceMore(string list, string expected) =>
        FilesStepsTests.Play(list, new Start.AtNumber(5)).ShouldBe(expected);

    /// <summary>
    /// The start is in a file whose request then fails. The events that are due from the bytes that came come out first, and then the read ends with that failure. It
    /// isn't asked for once more: the search is over (decision 0130, point 11).
    /// </summary>
    [Theory]
    [InlineData(
        "+5 | 6/7",
        "open 1, next, open 0, next, give 5, next, failed in 0: RequestFailed of request 1 for file 0"
    )]
    // Also if the file had been asked for once more in the search.
    [InlineData("?+5 | 6", "open 0, open 0, next, give 5, next, failed in 0: RequestFailed of request 2 for file 0")]
    public void Play_TheFileWithTheStartFails_EndsTheReadBehindItsEvents(string list, string expected)
    {
        Play("at", list).ShouldBe(expected);
        FilesStepsTests.Play(list, new Start.AtNumber(5)).ShouldBe(expected);
    }

    /// <summary>
    /// No block is kept while other files are asked for, so the file with the event is opened anew. If that fails, the read ends with it, behind the gap item that was
    /// certain before (ITEM-22). A reader that keeps the block can go on there (decision 0134, point 5).
    /// </summary>
    [Fact]
    public void Play_TheFileWithTheLaterEventFailsWhenItIsOpenedAnew_EndsTheReadWithThat() =>
        Play("after", "**?7/??9")
            .ShouldBe(
                "open 1, open 0, next, open 1, open 0, next, open 1, next, FilesPositionMissing 5..7, open 0, failed in 0: RequestFailed of request 3 for file 0"
            );

    /// <summary>A few files that begin early enough, too late or too high, with the event, something like it, or none. And how their requests go.</summary>
    private static readonly string[] s_contents =
    [
        "",
        "1",
        "4 5 6",
        "4@9000 5#9",
        "4@9000 7",
        "4@16000",
        "5@6000",
        "6",
        "7",
        "!Damaged",
        "!ChangedOrGone",
        // The second block ends the look, or shows another history, and one more stands behind it.
        "4@9000 | 5 | 8",
        "4@9000 | 7 | 8",
        "4 | 7 | 8",
        "1 | 4@16000 | 7",
    ];
    private static readonly string[] s_requests =
    [
        "",
        "?",
        "??",
        "????????",
        "+",
        "*+",
        "?+",
        "?*?",
        "+?",
        "++",
        "+*?",
        "+++",
        "?++",
        "??+",
    ];

    private static IEnumerable<(string Requests, string Content)> AllFiles() =>
        from content in s_contents
        from requests in s_requests
        select (requests, content);

    /// <summary>
    /// For each file, before anything comes out: three requests that fail, and four in all. No time limit is set here, so nothing else holds the search up. Two files
    /// are tried with all that can happen to them, before and behind one that always works.
    /// </summary>
    [Fact]
    public void Play_AnyFilesThatFail_AsksForEachNoMoreOftenThanThis()
    {
        (int Failed, int Opened) most = (0, 0);
        string[] all = [.. AllFiles().Select(file => file.Requests + file.Content)];
        foreach (string one in all)
        {
            foreach (string other in all)
            {
                foreach (
                    string files in new[]
                    {
                        $"{one}/{other}",
                        $"1/{one}/{other}",
                        $"?1/{one}/{other}",
                        $"{one}/7/{other}",
                    }
                )
                {
                    List<int> searched = [];
                    List<int> failed = [];

                    _ = FilesStepsTests.Play(files, From("after"), searched, failed);

                    most.Failed = Math.Max(
                        most.Failed,
                        failed.CountBy(file => file).Select(file => file.Value).DefaultIfEmpty().Max()
                    );
                    most.Opened = Math.Max(
                        most.Opened,
                        searched.CountBy(file => file).Select(file => file.Value).DefaultIfEmpty().Max()
                    );
                    most.Failed.ShouldBeLessThanOrEqualTo(MostFailed, files);
                    most.Opened.ShouldBeLessThanOrEqualTo(MostOpened, files);
                }
            }
        }
        // So neither bound is higher than it has to be.
        most.ShouldBe((MostFailed, MostOpened));
    }

    private const int MostFailed = 3;
    private const int MostOpened = 4;

    /// <summary>
    /// A read that ends without an error, and doesn't say that its start is only probable, has given the same as if no request had failed. So no failure is lost. For three starts: at the event, after it, and
    /// after it and past files that cannot be read.
    /// </summary>
    [Fact]
    public void Play_AnyFilesThatFail_AReadThatEndsWellHasGivenAll()
    {
        int compared = 0;
        foreach ((string Requests, string Content) first in AllFiles())
        {
            foreach ((string Requests, string Content) second in AllFiles())
            {
                foreach (string before in new[] { "", "1/", "?1/" })
                {
                    foreach (string words in new[] { "at", "after", "after past" })
                    {
                        string[] given = GivenBy(
                            Play(words, $"{before}{first.Requests}{first.Content}/{second.Requests}{second.Content}")
                        );
                        // It can go on at an event that is only probably the checkpoint's, and says so. A file that never answers can hold the exact one.
                        if (given[^1] is not "end" || given[0].StartsWith("PositionUnproven", StringComparison.Ordinal))
                        {
                            continue;
                        }
                        given.ShouldBe(
                            GivenBy(Play(words, $"{before.TrimStart('?')}{first.Content}/{second.Content}")),
                            $"{words}: {before}{first}/{second}"
                        );
                        compared++;
                    }
                }
            }
        }
        compared.ShouldBeGreaterThan(10_000);

        // All that comes out, in its order.
        static string[] GivenBy(string played) =>
            [
                .. played
                    .Split(", ")
                    .Where(step => step is not "next" && !step.StartsWith("open ", StringComparison.Ordinal)),
            ];
    }

    /// <summary>
    /// An item that says that the event is missing, or may be, is true: the same read says the same if no request fails. This is what a program can rely on.
    /// </summary>
    [Fact]
    public void Play_AnyFilesThatFail_NothingIsCalledMissingOnlyForThat()
    {
        int compared = 0;
        foreach ((string Requests, string Content) first in AllFiles())
        {
            foreach ((string Requests, string Content) second in AllFiles())
            {
                foreach (string before in new[] { "", "1/", "7/" })
                {
                    foreach (string words in new[] { "at", "after past" })
                    {
                        string given = ItemOf(
                            Play(words, $"{before}{first.Requests}{first.Content}/{second.Requests}{second.Content}")
                        );
                        if (given.Length == 0)
                        {
                            continue;
                        }
                        string expected = ItemOf(Play(words, $"{before}{first.Content}/{second.Content}"));
                        if (
                            given.Contains(", failed in ", StringComparison.Ordinal)
                            && given.Contains("RequestFailed", StringComparison.Ordinal)
                        )
                        {
                            // The file was opened anew behind the item, and that has failed. The item was right all the same.
                            expected
                                .Split(", ")[0]
                                .ShouldBe(given.Split(", ")[0], $"{words}: {before}{first}/{second}");
                        }
                        else
                        {
                            given.ShouldBe(expected, $"{words}: {before}{first}/{second}");
                        }
                        compared++;
                    }
                }
            }
        }
        compared.ShouldBeGreaterThan(10_000);

        // The first thing that comes out, if it is such an item, with what comes out behind it.
        static string ItemOf(string played)
        {
            string[] given =
            [
                .. played
                    .Split(", ")
                    .Where(step => step is not "next" && !step.StartsWith("open ", StringComparison.Ordinal)),
            ];
            return
                given[0].StartsWith("FilesPositionMissing", StringComparison.Ordinal)
                || given[0].StartsWith("FileUnreadable", StringComparison.Ordinal)
                || given[0].StartsWith("PositionMismatch", StringComparison.Ordinal)
                ? $"{given[0]}, {given[1]}"
                : "";
        }
    }
}
