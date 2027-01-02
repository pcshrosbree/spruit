using System.Text.Json;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Live;
using Spruit.EventHubs.Questions;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Spruit.EventHubs.Tests.Live;
using Spruit.EventHubs.Tests.Storage;
using Xunit;
using static Spruit.EventHubs.Tests.Reading.JoinedStartTests;
using static Spruit.EventHubs.Tests.Reading.PartitionReaderTests;

#pragma warning disable VSTHRD003 // The tests start a call, do something else meanwhile, and wait for it only then.

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// The checkpoint in front of the first event, and the step that finds it (decision 0197), where the shared cases don't show it. They compare it in every case that a reader plays.
/// </summary>
public sealed class FirstCheckpointTests
{
    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    /// <summary>At an event that the program has not had.</summary>
    private static Start.Resume After(long number) => JoinedCheckpointTests.Resume(number);

    private static Start.Resume At(long number) => JoinedCheckpointTests.Resume(number, isDue: true);

    private static RangeReply Newest(long number)
    {
        HeldEvent last = Held(5);
        return new RangeReply(
            QuestionWay.Https,
            new RangeAnswer(new PartitionRange(number, number, last.Offset, last.Time))
        );
    }

    private static ListedFile[] ListedOf(string[] sketches) =>
        [.. sketches.Select((sketch, index) => FileSketch.Of(sketch).InAList(index))];

    private static HubReader ReaderOf(Start start, IHubConnector hub, IHubQuestion question, SetClock? clock = null) =>
        new(
            new HubAccess(
                hub,
                LiveCaseTests.OneMoreTry(),
                Limit: null,
                new StorageMemory(),
                clock ?? new SetClock(),
                question
            ),
            new ReceiverRequest(
                "example.servicebus.windows.net",
                "hub",
                "$Default",
                "0",
                HubPlace.Beginning,
                new WaitingLimits(100, long.MaxValue)
            ),
            start,
            LiveCaseTests.MostEntries,
            StoredPartition.AnswerTime
        );

    /// <summary>The same cases as those of the files in memory, over storage, and those that only storage can play.</summary>
    [Theory]
    [MemberData(nameof(PartitionCaseTests.AllCases), MemberType = typeof(PartitionCaseTests))]
    public async Task Find_StoredFilesOfAPartitionCase_GivesItsCheckpointAndChangesNothing(string name)
    {
        string folder = Path.Combine(PartitionCaseTests.s_root, name);
        JsonElement question = PartitionCaseTests.JsonOf(folder, "case.json");
        StoredEntry[] entries = StorageFilesReaderTests.EntriesOf(question, folder);
        Start start = PartitionCaseTests.StartOf(question);
        Start? first = FirstCheckpoints.Of(question, PartitionCaseTests.StartOf);

        string[] without = await PlayAsync(hasStep: false);
        string[] with = await PlayAsync(hasStep: true);

        with.ShouldBe(without);

        async Task<string[]> PlayAsync(bool hasStep)
        {
            List<string> told = [];
            bool hasSaidYes = false;
            await StoredPartition.ReadAsync(entries, new PartitionRead { Start = start }, async reader =>
            {
                try
                {
                    if (hasStep)
                    {
                        ValueTask<bool> step = reader.FindFirstCheckpointAsync();
                        // Before the wait: an error of the step would look like one of the first item.
                        (step.IsCompletedSuccessfully || start is Start.Newest).ShouldBeTrue(
                            "only the newest event is looked for"
                        );
                        hasSaidYes = await SignInStage.SoonAsync(step.AsTask());
                        (hasSaidYes || start is Start.Newest).ShouldBeTrue("the place is the start");
                        hasSaidYes.ShouldBe(reader.Failure is null, "only the end of the read is a no");
                        if (hasSaidYes)
                        {
                            FirstCheckpoints.ShouldBeKnown(reader.FirstCheckpoint, start, first);
                        }
                    }
                    PartitionItem item;
                    while ((item = await reader.ReadAsync()) is PartitionItem.Events or PartitionItem.Gap)
                    {
                        told.AddRange(
                            item is PartitionItem.Gap
                                ? [$"{reader.Gap}"]
                                : reader.Events.Select(StorageFilesReaderTests.LineOf)
                        );
                    }
                    // How long a request took differs from one read to the next.
                    told.Add(
                        $"{item} {reader.Failure?.Request?.Kind} {(reader.Failure is { } why ? why with { Request = null } : null)}"
                    );
                }
                catch (CaptureFormatException error)
                {
                    told.Add(StorageFilesReaderTests.LineOf(error));
                }
                FirstCheckpoints.ShouldBe(reader.FirstCheckpoint, start, first);
                if (hasSaidYes && reader.FirstCheckpoint is null)
                {
                    told[^1]
                        .ShouldStartWith(
                            "End",
                            Case.Sensitive,
                            "an error that keeps the step from the place belongs to the step"
                        );
                }
            });
            return [.. told];
        }
    }

    /// <summary>The last event has no usable offset, so it can't be named. An earlier one mustn't stand in for it: a read from there would give the last one.</summary>
    [Fact]
    public async Task Find_TheLastEventOfTheFilesHasNoOffset_TellsNone()
    {
        string[] files = ["1", "2-o"];
        FilesReader inMemory = new(ListedOf(files), new Start.Newest(), CaptureLimits.Default);

        inMemory.FindFirstCheckpoint().ShouldBeTrue();

        inMemory.FirstCheckpoint.ShouldBeNull();
        await StoredPartition.ReadAsync(
            EntriesOf(files),
            new PartitionRead { Start = new Start.Newest() },
            static async reader =>
            {
                (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync().AsTask())).ShouldBeTrue();
                reader.FirstCheckpoint.ShouldBeNull();
            }
        );
    }

    /// <summary>Without any file, there has never been an event as far as the files know.</summary>
    [Fact]
    public async Task Find_ThereIsNoFile_TellsTheEarliestEvent()
    {
        FilesReader inMemory = new([], new Start.Newest(), CaptureLimits.Default);

        inMemory.FindFirstCheckpoint().ShouldBeTrue();

        inMemory.FirstCheckpoint.ShouldBe(new Start.Earliest());
        await StoredPartition.ReadAsync([], new PartitionRead { Start = new Start.Newest() }, static async reader =>
        {
            (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync().AsTask())).ShouldBeTrue();
            reader.FirstCheckpoint.ShouldBe(new Start.Earliest());
        });
    }

    /// <summary>
    /// The first event is out, behind a gap item, so the start stays. Nothing that a reader below finds later changes that.
    /// </summary>
    [Fact]
    public void Place_TheFirstEventIsOut_StaysAsItIs()
    {
        Start start = new Start.AfterOffset(FileSketch.OffsetOf("5"));
        FirstCheckpoint checkpoint = new(start);
        checkpoint.Comes(PartitionItem.Gap, []);
        checkpoint.Comes(PartitionItem.Events, [new EventHubsEvent { SequenceNumber = 7, Offset = "700" }]);

        new FirstCheckpoint(start) { Above = checkpoint }.BeginsBehind(new EventFields(9, FileSketch.Moment, "900"));

        checkpoint.Place.ShouldBe(start);
    }

    /// <summary>
    /// The hub names the event with the highest number. Nothing can come behind it, so the read has to end (decision 0161, point 1). The place is known all the same. The first request for an item gets the error, and no
    /// receiver is opened for it.
    /// </summary>
    [Fact]
    public async Task Find_TheNewestEventHasTheHighestNumber_TellsItBeforeTheError()
    {
        HubStandIn hub = new();
        ScriptedQuestion question = new();
        question.Answer(Newest(long.MaxValue));
        HubReader reader = ReaderOf(new Start.Newest(), hub, question);

        (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync(Cancel).AsTask())).ShouldBeTrue();

        reader.Failure.ShouldBeNull();
        Start.Resume place = reader.FirstCheckpoint.ShouldBeOfType<Start.Resume>();
        (place.Event.Position.SequenceNumber, place.IsDue, place.MergeTime).ShouldBe((long.MaxValue, false, null));
        (await SignInStage.SoonAsync(reader.ReadAsync(Cancel).AsTask())).ShouldBe(PartitionItem.Failed);
        reader.Failure.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.InvalidAnswer);
        reader.FirstCheckpoint.ShouldBe(place);
        (hub.Openings.Count, question.Asked).ShouldBe((0, 1));
    }

    [Fact]
    public async Task Find_TheNewestEventHasTheHighestNumberInAReadWithFiles_TellsItBeforeTheError()
    {
        ScriptedQuestion question = new();
        question.Answer(Newest(long.MaxValue));
        Stage stage = new(["1 2"], HubWith(Held(5)), question);

        await stage.PlayAsync(new Start.Newest(), async reader =>
        {
            (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync().AsTask())).ShouldBeTrue();

            reader.Failure.ShouldBeNull();
            reader.FirstCheckpoint.ShouldBeOfType<Start.Resume>().Event.Position.SequenceNumber.ShouldBe(long.MaxValue);
            (await SignInStage.SoonAsync(reader.ReadAsync().AsTask())).ShouldBe(PartitionItem.Failed);
            reader.Failure.ShouldNotBeNull().Hub.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.InvalidAnswer);
        });

        (stage.Hub.Openings.Count, question.Asked).ShouldBe((0, 1));
    }

    /// <summary>Memory runs out as the hub is to be asked, in the step or for a caller with files of its own. That comes out as it is, and the read is over.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Find_ThereIsNoMemoryForTheQuestion_EndsTheRead(bool isTheStep)
    {
#pragma warning disable CA2201, MA0012 // It stands for the runtime's own one.
        OutOfMemoryException lack = new("made up");
#pragma warning disable Ex0100 // As above.
        SetClock clock = new() { FailsAt = 1, OnFails = () => throw lack };
#pragma warning restore Ex0100, CA2201, MA0012
        HubStandIn hub = new();
        ScriptedQuestion question = new();
        HubReader reader = ReaderOf(isTheStep ? new Start.Newest() : new Start.AtNumber(3), hub, question, clock);

        Task asked = isTheStep
            ? reader.FindFirstCheckpointAsync(Cancel).AsTask()
            : reader.AskAsync(own: 3, reach: 3, Cancel).AsTask();

        (await Should.ThrowAsync<OutOfMemoryException>(() => SignInStage.SoonAsync(asked))).ShouldBeSameAs(lack);
        (await SignInStage.SoonAsync(reader.ReadAsync(Cancel).AsTask())).ShouldBe(PartitionItem.End);
        (reader.Failure, hub.Openings.Count, question.Asked, clock.Waiting).ShouldBe((null, 0, 0, 0));
    }

    /// <summary>The hub doesn't say which event is the newest. So there is no checkpoint, and the read is over, as it is after an error at an item.</summary>
    [Fact]
    public async Task Find_TheHubNamesNothing_EndsTheRead()
    {
        ScriptedQuestion question = new();
        question.Answer(new RangeReply(QuestionWay.Https, QuestionFailure.RightRefused));
        HubStandIn hub = new();
        HubReader reader = ReaderOf(new Start.Newest(), hub, question);

        (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync(Cancel).AsTask())).ShouldBeFalse();

        reader.Failure.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.RightRefused);
        reader.FirstCheckpoint.ShouldBeNull();
        (await SignInStage.SoonAsync(reader.ReadAsync(Cancel).AsTask())).ShouldBe(PartitionItem.End);
        hub.Openings.Count.ShouldBe(0);
    }

    [Fact]
    public async Task Find_TheHubNamesNothingInAReadWithFiles_EndsTheRead()
    {
        ScriptedQuestion question = new();
        question.Answer(new RangeReply(QuestionWay.Https, QuestionFailure.RightRefused));
        Stage stage = new(["1 2"], HubWith(Held(5)), question);

        await stage.PlayAsync(new Start.Newest(), async reader =>
        {
            (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync().AsTask())).ShouldBeFalse();

            PartitionFailure why = reader.Failure.ShouldNotBeNull();
            why.Hub.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.RightRefused);
            reader.FirstCheckpoint.ShouldBeNull();
            (await SignInStage.SoonAsync(reader.ReadAsync().AsTask())).ShouldBe(
                PartitionItem.Failed,
                "each further call gives the same again"
            );
            reader.Failure.ShouldBeSameAs(why);
        });
    }

    /// <summary>No answer comes. The step waits no longer than the answer time.</summary>
    [Fact]
    public async Task Find_TheHubDoesNotAnswer_EndsAfterTheAnswerTime()
    {
        SetClock clock = new();
        ScriptedQuestion question = new();
        HubReader reader = ReaderOf(new Start.Newest(), new HubStandIn(), question, clock);
        Task<bool> step = reader.FindFirstCheckpointAsync(Cancel).AsTask();
        await SignInStage.UntilAsync(() => question.Asked == 1);

        clock.Advance(StoredPartition.AnswerTime - TimeSpan.FromTicks(1));
        step.IsCompleted.ShouldBeFalse();
        clock.Advance(TimeSpan.FromTicks(1));

        (await SignInStage.SoonAsync(step)).ShouldBeFalse();
        reader.Failure.ShouldNotBeNull().Question.ShouldBe(QuestionFailure.GivenUp);
    }

    /// <summary>Whoever gives up the wait for the step loses nothing: what is asked for next goes on with the same question.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Find_GivenUp_GoesOnWithTheSameQuestion(bool stepsAgain)
    {
        ScriptedQuestion question = new();
        HubStandIn hub = HubWith(Held(5));
        HubReader reader = ReaderOf(new Start.Newest(), hub, question);
        using CancellationTokenSource impatient = new();
        Task<bool> step = reader.FindFirstCheckpointAsync(impatient.Token).AsTask();
        await SignInStage.UntilAsync(() => question.Asked == 1);
        await impatient.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(step));
        reader.FirstCheckpoint.ShouldBeNull();

        question.Answer(Newest(5));
        if (stepsAgain)
        {
            (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync(Cancel).AsTask())).ShouldBeTrue();
            reader.FirstCheckpoint.ShouldBe(After(5));
        }
        hub.Partition().Arrive(Held(6));
        (await SignInStage.SoonAsync(reader.ReadAsync(Cancel).AsTask())).ShouldBe(PartitionItem.Events);

        reader.FirstCheckpoint.ShouldBe(After(5));
        question.Asked.ShouldBe(1);
        reader.Close();
    }

    /// <summary>In a read with files, the program's token is for the whole read. So giving up ends it here too, and each further call says so.</summary>
    [Fact]
    public async Task Find_CancelledInAReadWithFiles_EndsTheRead()
    {
        ScriptedQuestion question = new();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        PartitionRead how = new()
        {
            Start = new Start.Newest(),
            Stop = stop.Token,
            HubQuestion = question,
        };

        await StoredPartition.JoinAsync(
            EntriesOf("1 2"),
            how,
            HubWith(Held(5)),
            100,
            new SetClock(),
            async (found, _) =>
            {
                PartitionReader reader = found.ShouldNotBeNull();
                Task<bool> step = reader.FindFirstCheckpointAsync().AsTask();
                await SignInStage.UntilAsync(() => question.Asked == 1);
                await stop.CancelAsync();

                await Should.ThrowAsync<OperationCanceledException>(() => SignInStage.SoonAsync(step));
                await Should.ThrowAsync<OperationCanceledException>(() =>
                    SignInStage.SoonAsync(reader.FindFirstCheckpointAsync().AsTask())
                );
                await Should.ThrowAsync<OperationCanceledException>(() =>
                    SignInStage.SoonAsync(reader.ReadAsync().AsTask())
                );
                reader.FirstCheckpoint.ShouldBeNull();
            }
        );
    }

    /// <summary>
    /// A read starts after an offset, the hub has shown that event, and nothing follows. The call for the first item waits, and whoever asks meanwhile gets the place behind that event. Before, it was the start itself.
    /// </summary>
    [Fact]
    public async Task Tell_WhileTheFirstItemIsWaitedFor_NamesTheEventOfTheOffset()
    {
        Start start = new Start.AfterOffset(FileSketch.OffsetOf("5"));
        Stage stage = new(["1 2"], HubWith(Held(5)));

        await stage.PlayAsync(start, async reader =>
        {
            (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync().AsTask())).ShouldBeTrue();
            reader.FirstCheckpoint.ShouldBe(start);
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => stage.Hub.OpenCalls == 1);

            waiting.IsCompleted.ShouldBeFalse();
            reader.FirstCheckpoint.ShouldBe(After(5));

            stage.Hub.Partition().Arrive(Held(6));
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events);
            reader.FirstCheckpoint.ShouldBe(After(5));
            reader.Close();
        });
    }

    /// <summary>Without the step, the call for the first item asks the hub, and the place is there as soon as the answer is.</summary>
    [Fact]
    public async Task Tell_WhileAReadAtTheNewestEventWaits_NamesThatEvent()
    {
        Stage stage = new(["1 2"], HubWith(Held(5)));

        await stage.PlayAsync(new Start.Newest(), async reader =>
        {
            reader.FirstCheckpoint.ShouldBeNull();
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.UntilAsync(() => stage.Hub.OpenCalls == 1);

            waiting.IsCompleted.ShouldBeFalse();
            reader.FirstCheckpoint.ShouldBe(After(5));

            stage.Hub.Partition().Arrive(Held(6));
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Events);
            reader.FirstCheckpoint.ShouldBe(After(5));
            reader.Close();
        });
    }

    /// <summary>
    /// Only the files have the event of the offset. It is the last one of its file, and storage holds the next one back. Whoever asks meanwhile gets the place behind that event: a read from the offset itself could find
    /// another event that has it too. Then storage says that the file has gone, and the place stays.
    /// </summary>
    [Fact]
    public async Task Tell_WhileStorageHoldsTheNextFileBack_NamesTheEventOfTheOffset()
    {
        HubStandIn hub = new();
        hub.Partition().ArriveAndAgeOut(gone: 2, Held(2), Held(9));
        StoredEntry[] entries = EntriesOf("1 2", "4");
        TaskCompletionSource isHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource goesOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PartitionRead how = new()
        {
            Start = new Start.AfterOffset(FileSketch.OffsetOf("2")),
            HubQuestion = hub,
            Answer = (name, _) =>
            {
                if (!entries[1].IsNamed(name))
                {
                    return null;
                }
                isHeld.TrySetResult();
                return StoredPartition.Refusal(404, "BlobNotFound") with
                {
                    // With the whole status, the request would be over at once.
                    SplitsHeaders = true,
                    Before = () => goesOn.Task,
                };
            },
        };

        await StoredPartition.JoinAsync(entries, how, hub, 100, new SetClock(), async (found, _) =>
        {
            PartitionReader reader = found.ShouldNotBeNull();
            Task<PartitionItem> waiting = reader.ReadAsync().AsTask();
            await SignInStage.SoonAsync(isHeld.Task);

            waiting.IsCompleted.ShouldBeFalse();
            reader.FirstCheckpoint.ShouldBe(After(2));

            goesOn.SetResult();
            (await SignInStage.SoonAsync(waiting)).ShouldBe(PartitionItem.Failed);
            reader.FirstCheckpoint.ShouldBe(After(2));
        });
    }

    /// <summary>The program has given up before the step. So nothing goes out, as at an item.</summary>
    [Fact]
    public async Task Find_CancelledBefore_AsksNothing()
    {
        ScriptedQuestion question = new();
        using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(Cancel);
        PartitionRead how = new()
        {
            Start = new Start.Newest(),
            Stop = stop.Token,
            HubQuestion = question,
        };

        await StoredPartition.JoinAsync(
            EntriesOf("1 2"),
            how,
            HubWith(Held(5)),
            100,
            new SetClock(),
            async (found, _) =>
            {
                await stop.CancelAsync();

                await Should.ThrowAsync<OperationCanceledException>(() =>
                    SignInStage.SoonAsync(found.ShouldNotBeNull().FindFirstCheckpointAsync().AsTask())
                );
            }
        );

        question.Asked.ShouldBe(0);
    }

    /// <summary>The files have found the event with the offset, and what comes behind it can't be used. The read ends before its first event, and the place behind the one that was found stays.</summary>
    [Fact]
    public async Task Tell_TheEventBehindTheOffsetCannotBeUsed_NamesTheEventOfTheOffset()
    {
        // If the hub still had that event, the read would go on behind it there, and no file would be opened.
        HubStandIn hub = new();
        hub.Partition().ArriveAndAgeOut(gone: 2, Held(2), Held(9));
        Stage stage = new(["1 2 3-o"], hub);

        await stage.PlayAsync(new Start.AfterOffset(FileSketch.OffsetOf("2")), static async reader =>
        {
            await Should.ThrowAsync<CaptureFormatException>(() => SignInStage.SoonAsync(reader.ReadAsync().AsTask()));

            reader.FirstCheckpoint.ShouldBe(After(2));
        });
    }

    /// <summary>A partition that never had an event: its first one is the one that the read begins at, once it has come. What comes later changes nothing any more.</summary>
    [Fact]
    public async Task Tell_TheFirstEventOfAPartitionComes_NamesThatOne()
    {
        HubStandIn hub = new();
        hub.Partition();
        HubReader reader = ReaderOf(new Start.Newest(), hub, hub);
        (await SignInStage.SoonAsync(reader.FindFirstCheckpointAsync(Cancel).AsTask())).ShouldBeTrue();
        reader.FirstCheckpoint.ShouldBe(new Start.Earliest());

        foreach (long number in new long[] { 0, 1 })
        {
            hub.Partition().Arrive(Held(number));
            (await SignInStage.SoonAsync(reader.ReadAsync(Cancel).AsTask())).ShouldBe(PartitionItem.Events);
            reader.FirstCheckpoint.ShouldBe(At(0));
        }
        reader.Close();
    }
}
