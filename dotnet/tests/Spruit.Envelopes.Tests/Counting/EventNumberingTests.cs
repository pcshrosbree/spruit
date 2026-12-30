using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Shouldly;
using Spruit.Envelopes.Counting;
using Spruit.Envelopes.Writing;
using Xunit;

namespace Spruit.Envelopes.Tests.Counting;

#pragma warning disable IDISP003, IDISP013, IDISP017 // When a batch is disposed of is what many of these tests are about.

/// <summary>What the shared lists can't show: calls from within a call, what the program's own code does, and what the object says of itself.</summary>
public sealed class EventNumberingTests
{
    private readonly EventNumbering _numbering = new("3");

    [Fact]
    public void PartitionId_OfTheObject_IsTheProgramsOwn() => _numbering.PartitionId.ShouldBe("3");

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void New_WithoutAPartition_Throws(string? partitionId) =>
        Should.Throw<ArgumentException>(() => new EventNumbering(partitionId!)); // It is what the test is about.

    [Fact]
    public void Next_OfTwoObjects_AreTwoRuns() =>
        new EventNumbering("3").Next().Run.ShouldNotBe(_numbering.Next().Run, StringComparer.Ordinal);

    [Fact]
    public void ToString_OfAnything_SaysNothingOfTheEvents()
    {
        using NumberedBatch batch = _numbering.BeginBatch();
        batch.Add();

#pragma warning disable MA0150 // That it is the default one is what the test wants to see.
        $"{_numbering} {batch}".ShouldBe($"{typeof(EventNumbering)} {typeof(NumberedBatch)}");
#pragma warning restore MA0150
    }

    [Theory]
    [InlineData("begin")]
    [InlineData("add")]
    [InlineData("send")]
    [InlineData("end")]
    [InlineData("close")]
    public void AnyCall_FromWithinTheAddFunction_ThrowsAndChangesNothing(string call)
    {
        using NumberedBatch batch = _numbering.BeginBatch();
        Sent? first = null;

        batch
            .TryAdd(
                Program.Details,
                ownProperties: null,
                0,
                (_, envelope) =>
                {
                    first = new Sent(envelope);
                    ShouldBeRefused(call, batch);
                    return true;
                },
                out _
            )
            .ShouldBeTrue();

        Sent second = batch.Add();
        first.ShouldNotBeNull()["spruitnumber"].ShouldBe(Properties.Padded(1));
        (second["spruitrun"], second["spruitnumber"]).ShouldBe((first["spruitrun"], Properties.Padded(2)));
    }

    [Theory]
    [InlineData("begin")]
    [InlineData("add")]
    [InlineData("send")]
    [InlineData("close")]
    public async Task AnyCallButTheEnd_FromWithinTheSendFunction_ThrowsAndChangesNothing(string call)
    {
        using NumberedBatch batch = _numbering.BeginBatch();
        batch.Add();

        SendEnd end = await batch.SendAsync(
            0,
            (_, _) =>
            {
                ShouldBeRefused(call, batch);
                return Task.CompletedTask;
            },
            CancellationToken.None
        );

        end.ShouldBe(SendEnd.Confirmed);
        _numbering.Next().Number.ShouldBe(Properties.Padded(2));
    }

    [Theory]
    [InlineData("begin")]
    [InlineData("close")]
    public async Task AnyCall_FromWithinTheClosingEventsSendFunction_ThrowsAndChangesNothing(string call)
    {
        Sent last = await _numbering.SendOneAsync();

        SendEnd end = await _numbering.EndRunAsync(
            0,
            (_, _, _) =>
            {
                ShouldBeRefused(call, batch: null);
                return Task.CompletedTask;
            },
            CancellationToken.None
        );

        end.ShouldBe(SendEnd.Confirmed);
        using NumberedBatch next = _numbering.BeginBatch();
        next.Add()["spruitended"].ShouldBe($"all;{last["spruitrun"]},2,2");
    }

    [Fact]
    public async Task ClosingEvent_WhoseSendIsPending_RefusesEveryCallAndIsWhatTheFunctionSays()
    {
        using CancellationTokenSource stop = new();
        TaskCompletionSource end = new();
        Sent last = await _numbering.SendOneAsync();
        Task<SendEnd> close = _numbering.EndRunAsync(end, static (end, _, _) => end.Task, stop.Token);

        await stop.CancelAsync();
        close.IsCompleted.ShouldBeFalse();
        ShouldBeRefused("begin", batch: null);
        ShouldBeRefused("close", batch: null);
        end.SetResult();

        (await close).ShouldBe(SendEnd.Confirmed);
        using NumberedBatch next = _numbering.BeginBatch();
        next.Add()["spruitended"].ShouldBe($"all;{last["spruitrun"]},2,2");
    }

    [Fact]
    public async Task Dispose_FromWithinTheSendFunction_IsNotKnownAndTheNextBatchCanBegin()
    {
        NumberedBatch? next = null;
        using NumberedBatch batch = _numbering.BeginBatch();
        Sent sent = batch.Add();

        SendEnd end = await batch.SendAsync(
            0,
            (_, _) =>
            {
                batch.Dispose();
                next = _numbering.BeginBatch();
                return Task.CompletedTask;
            },
            CancellationToken.None
        );

        end.ShouldBe(SendEnd.NotKnown);
        using (next)
        {
            next.ShouldNotBeNull().Add()["spruitended"].ShouldBe($"all;{sent["spruitrun"]},0,1,1-1");
        }
    }

    /// <summary>The test's own step comes first behind the end of the task, and so before the object's.</summary>
    [Fact]
    public async Task Dispose_AfterTheTaskEndedWellAndBeforeAnybodyLooked_IsConfirmed()
    {
        TaskCompletionSource end = new();
        using NumberedBatch batch = _numbering.BeginBatch();
        batch.Add();
        SendEnd atOnce = SendEnd.None;
        Task first = end.Task.ContinueWith(
            _ =>
            {
                batch.Dispose();
                atOnce = batch.End;
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
        Task<SendEnd> send = batch.SendAsync(end.Task);

        end.SetResult();

        await first;
        (atOnce, await send).ShouldBe((SendEnd.Confirmed, SendEnd.Confirmed));
        _numbering.Next().Number.ShouldBe(Properties.Padded(2));
    }

    [Fact]
    public async Task Pause_OfAThreadThatWasInterrupted_GoesOn()
    {
        const int MoreThanASpinWaitTakes = 1_000;
        Exception? thrown = null;
        // The rest of the test must not run on this thread: its interruption is still to come, and would hit whoever sleeps next.
        TaskCompletionSource over = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Thread thread = new(() =>
        {
            Thread.CurrentThread.Interrupt();
            thrown = Record.Exception(() =>
            {
                for (int i = 0; i < MoreThanASpinWaitTakes; i++)
                {
                    Turn.Pause();
                }
            });
            over.SetResult();
        });

        thread.Start();
        await over.Task;

        thrown.ShouldBeNull();
    }

    [Fact]
    public async Task OldSend_ThatEndsWhileTheNextBatchIsSent_LeavesThatSendsTurnAlone()
    {
        TaskCompletionSource oldEnd = new();
        TaskCompletionSource nextEnd = new();
        using NumberedBatch old = _numbering.BeginBatch();
        old.Add();
        Task<SendEnd> oldSend = old.SendAsync(oldEnd.Task);
        old.Dispose();
        using NumberedBatch next = _numbering.BeginBatch();
        next.Add();
        Task<SendEnd> nextSend = next.SendAsync(nextEnd.Task);

        oldEnd.SetResult();

        (await oldSend).ShouldBe(SendEnd.NotKnown);
        Should.Throw<InvalidOperationException>(_numbering.BeginBatch);
        nextEnd.SetResult();
        (await nextSend).ShouldBe(SendEnd.Confirmed);
        _numbering.Next().Number.ShouldBe(Properties.Padded(2));
    }

    [Fact]
    public async Task Send_WithACancellationAfterTheCall_IsWhatTheFunctionSays()
    {
        using CancellationTokenSource stop = new();
        TaskCompletionSource end = new();
        using NumberedBatch batch = _numbering.BeginBatch();
        batch.Add();
        CancellationToken given = default;
        Task<SendEnd> send = batch.SendAsync(
            end,
            (end, cancellation) =>
            {
                given = cancellation;
                return end.Task;
            },
            stop.Token
        );

        await stop.CancelAsync();
        send.IsCompleted.ShouldBeFalse();
        end.SetResult();

        (await send).ShouldBe(SendEnd.Confirmed);
        given.ShouldBe(stop.Token);
    }

    [Fact]
    public async Task Send_OfAnEmptyBatchWithACancellation_IsCancelledAndTheBatchIsOver()
    {
        using NumberedBatch batch = _numbering.BeginBatch();

        await Should.ThrowAsync<OperationCanceledException>(
            batch.SendAsync(0, static (_, _) => Task.CompletedTask, new CancellationToken(canceled: true))
        );

        batch.End.ShouldBe(SendEnd.NothingSent);
        _numbering.Next().Number.ShouldBe(Properties.Padded(1));
    }

    [Fact]
    public async Task Send_ThatFails_GivesTheProgramsOwnException()
    {
        ProgramException own = new();
        using NumberedBatch batch = _numbering.BeginBatch();
        batch.Add();

        (await Should.ThrowAsync<ProgramException>(batch.SendAsync(Task.FromException(own)))).ShouldBeSameAs(own);

        batch.End.ShouldBe(SendEnd.NotKnown);
    }

    /// <summary>
    /// If memory runs out while an async method sets up a wait, it skips a plain <c>finally</c>, and the object would stay blocked. No test can
    /// bring that about, so this one looks at the form of what the compiler made: a <c>catch</c> isn't skipped.
    /// </summary>
    [Fact]
    public void AsyncMethods_OfTheCounting_HaveNoPlainFinally()
    {
        MethodInfo[] steps =
        [
            .. typeof(EventNumbering)
                .Assembly.GetTypes()
                .Where(type =>
                    string.Equals(type.Namespace, typeof(EventNumbering).Namespace, StringComparison.Ordinal)
                    && type.IsAssignableTo(typeof(IAsyncStateMachine))
                )
                .Select(type =>
                    type.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic).ShouldNotBeNull()
                ),
        ];

        steps.Length.ShouldBe(2);
        foreach (MethodInfo step in steps)
        {
            IList<ExceptionHandlingClause> clauses = step.GetMethodBody().ShouldNotBeNull().ExceptionHandlingClauses;
            clauses.ShouldNotBeEmpty();
            clauses.ShouldAllBe(clause => clause.Flags == ExceptionHandlingClauseOptions.Clause);
        }
    }

    [Fact]
    public void TryAdd_WhoseFunctionThrows_GivesTheProgramsOwnException()
    {
        ProgramException own = new();
        using NumberedBatch batch = _numbering.BeginBatch();

        Should
            .Throw<ProgramException>(() =>
                batch.TryAdd(Program.Details, ownProperties: null, own, static (own, _) => throw own, out _)
            )
            .ShouldBeSameAs(own);

        batch.End.ShouldBe(SendEnd.NothingSent);
    }

    [Fact]
    public void TryAdd_WithANullPropertyName_LetsTheBatchGoOn()
    {
        using NumberedBatch batch = _numbering.BeginBatch();
        Sent first = batch.Add();
        KeyValuePair<string, object?>[] nameless = [new(null!, "text")]; // It is what the test is about.

        Should.Throw<ArgumentException>(() => batch.TryAdd(Program.Details, nameless, 0, static (_, _) => true, out _));

        Sent second = batch.Add();
        (second["spruitrun"], second["spruitnumber"]).ShouldBe((first["spruitrun"], Properties.Padded(2)));
    }

    [Fact]
    public void TryAdd_WithoutRoom_AsksTheProgramOnceAndUsesNoNumber()
    {
        int asked = 0;
        using NumberedBatch batch = _numbering.BeginBatch();

        Sent? without = null;

        batch
            .TryAdd(
                Program.Details,
                ownProperties: null,
                0,
                (_, envelope) =>
                {
                    asked++;
                    without = new Sent(envelope);
                    return false;
                },
                out _
            )
            .ShouldBeFalse();

        asked.ShouldBe(1);
        Sent next = batch.Add();
        next["spruitnumber"].ShouldBe(Properties.Padded(1));
        foreach (string field in (string[])["spruitrun", "spruitnumber", "spruitconfirmed", "spruitended", "id"])
        {
            without.ShouldNotBeNull()[field].ShouldBe(next[field], field);
        }
    }

    [Fact]
    public void TryAdd_WithAPropertyOfOurs_IsRefused()
    {
        using NumberedBatch batch = _numbering.BeginBatch();
        Dictionary<string, object?> own = new(StringComparer.Ordinal) { ["cloudEvents:id"] = "5" };

        batch.TryAdd(Program.Details, own, 0, static (_, _) => true, out Refusal? refusal).ShouldBeFalse();

        refusal.ShouldBe(new Refusal(RefusalReason.NameNotAllowed, "cloudEvents:id"));
    }

    [Fact]
    public async Task ClosingEvent_AfterDetailsThatTheAddFunctionReplaced_HasTheSourceOfTheEvent()
    {
        EnvelopeDetails details = Program.Details;
        using NumberedBatch batch = _numbering.BeginBatch();
        batch.TryAdd(
            details,
            ownProperties: null,
            0,
            (_, _) =>
            {
                details = new() { Type = "other", Source = "/other" };
                return true;
            },
            out _
        );
        (await batch.SendAsync(Task.CompletedTask)).ShouldBe(SendEnd.Confirmed);

        (await _numbering.CloseAsync()).ShouldNotBeNull()["source"].ShouldBe(Program.Details.Source);
    }

    [Fact]
    public void ClosingEvent_BodyAndContentType_AreAnEmptyObjectInJson() =>
        (Encoding.UTF8.GetString(ClosingEvent.Body.Span), ClosingEvent.JsonContentType).ShouldBe(
            ("{}", "application/json")
        );

    [Fact]
    public void AnyCall_WithoutAFunction_ThrowsAndChangesNothing()
    {
        using NumberedBatch batch = _numbering.BeginBatch();

        Should.Throw<ArgumentNullException>(() => batch.TryAdd(Program.Details, ownProperties: null, 0, null!, out _)); // It is what the test is about.
        ShouldThrowAtOnce<ArgumentNullException>(() => batch.SendAsync(0, null!, CancellationToken.None)); // As above.
        batch.Add()["spruitnumber"].ShouldBe(Properties.Padded(1));
        batch.Dispose();
        ShouldThrowAtOnce<ArgumentNullException>(() => _numbering.EndRunAsync(0, null!, CancellationToken.None)); // As above.
        _numbering.Next().Number.ShouldBe(Properties.Padded(1));
    }

    private void ShouldBeRefused(string call, NumberedBatch? batch)
    {
        switch (call)
        {
            case "begin":
                Should.Throw<InvalidOperationException>(_numbering.BeginBatch);
                break;
            case "add":
                Should.Throw<InvalidOperationException>(() => batch.ShouldNotBeNull().Add());
                break;
            case "send":
                ShouldThrowAtOnce<InvalidOperationException>(() =>
                    batch.ShouldNotBeNull().SendAsync(Task.CompletedTask)
                );
                break;
            case "end":
                Should.Throw<InvalidOperationException>(batch.ShouldNotBeNull().Dispose);
                break;
            default:
                call.ShouldBe("close");
                ShouldThrowAtOnce<InvalidOperationException>(() =>
                    _numbering.EndRunAsync(0, static (_, _, _) => Task.CompletedTask, CancellationToken.None)
                );
                break;
        }
    }

    private static void ShouldThrowAtOnce<TException>(Func<Task<SendEnd>> call)
        where TException : Exception
    {
        Task<SendEnd>? started = null;
        Should.Throw<TException>(void () => started = call());
        started.ShouldBeNull();
    }
}
