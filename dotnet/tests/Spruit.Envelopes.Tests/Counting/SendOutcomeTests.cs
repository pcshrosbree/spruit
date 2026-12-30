using Shouldly;
using Spruit.Envelopes.Counting;
using Xunit;

namespace Spruit.Envelopes.Tests.Counting;

/// <summary>What a program is told of a send (decision 0158). A batch and a closing event have the same rules, so each case runs for both.</summary>
public sealed class SendOutcomeTests
{
    /// <summary>A function can break its promise, as code without the checks for null does.</summary>
    private static readonly Task s_noTask = null!; // As above.

    private readonly EventNumbering _numbering = new("3");

    [Fact]
    public void Default_OfTheOutcome_NeverSaysConfirmed() => default(SendOutcome).ShouldBe(SendOutcome.NothingSent);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_WhoseFunctionThrows_HasThatVeryExceptionInside(bool isClosing)
    {
        ProgramException own = new("planted text");

        SendOutcomeUnknownException thrown = await UnknownAsync(isClosing, _ => throw own, CancellationToken.None);

        thrown.InnerException.ShouldBeSameAs(own);
        thrown.Message.ShouldNotContain("planted");
        thrown.Data.Count.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_WhoseTaskFails_HasThatVeryExceptionInside(bool isClosing)
    {
        ProgramException own = new();

        SendOutcomeUnknownException thrown = await UnknownAsync(
            isClosing,
            _ => Task.FromException(own),
            CancellationToken.None
        );

        thrown.InnerException.ShouldBeSameAs(own);
    }

    /// <summary>So a cancellation that leaves the call always comes from before the function.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_WhoseFunctionReportsTheProgramsCancellation_IsNotKnown(bool isClosing)
    {
        using CancellationTokenSource stop = new();

        SendOutcomeUnknownException thrown = await UnknownAsync(
            isClosing,
            async cancellation =>
            {
                await stop.CancelAsync();
                cancellation.ThrowIfCancellationRequested();
            },
            stop.Token
        );

        thrown.InnerException.ShouldBeAssignableTo<OperationCanceledException>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_CancelledBeforeTheFunction_IsCancelledAndSendsNothing(bool isClosing)
    {
        int calls = 0;

        await Should.ThrowAsync<OperationCanceledException>(
            await BeginAsync(
                isClosing,
                _ =>
                {
                    calls++;
                    return Task.CompletedTask;
                },
                new CancellationToken(canceled: true)
            )
        );

        calls.ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_WhoseFunctionGivesNoTask_IsNotKnownWithoutAnInnerException(bool isClosing)
    {
#pragma warning disable VSTHRD003 // There is no task, so nobody waits for one.
        SendOutcomeUnknownException thrown = await UnknownAsync(isClosing, _ => s_noTask, CancellationToken.None);
#pragma warning restore VSTHRD003

        thrown.InnerException.ShouldBeNull();
    }

    [Fact]
    public async Task Send_ThatEndsWellAfterItsBatch_ThrowsWithoutAnInnerException()
    {
        TaskCompletionSource end = new();
        using NumberedBatch batch = _numbering.BeginBatch();
        batch.Add();
        Task<SendOutcome> send = batch.SendAsync(end.Task);

#pragma warning disable IDISP017 // That it comes before the end of the send is what the test is about.
        batch.Dispose();
#pragma warning restore IDISP017
        end.SetResult();

        (await Should.ThrowAsync<SendOutcomeUnknownException>(send)).InnerException.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Send_WithNothingToSend_SaysSo(bool isClosing)
    {
        using NumberedBatch? batch = isClosing ? null : _numbering.BeginBatch();

        Task<SendOutcome> send = isClosing
            ? _numbering.EndRunAsync(0, static (_, _, _) => throw new ProgramException(), CancellationToken.None)
            : batch
                .ShouldNotBeNull()
                .SendAsync(0, static (_, _) => throw new ProgramException(), CancellationToken.None);

        (await send).ShouldBe(SendOutcome.NothingSent);
    }

    [Theory]
    [InlineData(RefusalReason.Empty, "is empty or missing.")]
    [InlineData(RefusalReason.ForbiddenCharacter, "has a character that isn't allowed in it.")]
    [InlineData(RefusalReason.AboveTheBasicPlane, "Event Hubs Capture can't store it.")]
    [InlineData(RefusalReason.ReadsAsAnError, "ends as the trace of a value that Event Hubs Capture couldn't store.")]
    [InlineData(RefusalReason.WrongFormat, "doesn't have the form that CloudEvents asks for.")]
    [InlineData(RefusalReason.OtherMode, "says that the event is in the structured mode of CloudEvents.")]
    [InlineData(RefusalReason.NameNotAllowed, "is a name that a program can't use here.")]
    public void Refusal_OfEachReason_SaysItInItsOwnWords(RefusalReason reason, string words)
    {
        EnvelopeRefusedException refused = new(reason, "subject");

        refused.Reason.ShouldBe(reason);
        refused.Message.ShouldStartWith("The event can't get a number. \"subject\" ");
        refused.Message.ShouldEndWith(words);
    }

    [Theory]
    [InlineData("a\nb", "a\\u000ab")]
    [InlineData("a\"b\\", "a\\u0022b\\u005c")]
    [InlineData("\u00e9t\u00e9", "\\u00e9t\\u00e9")]
    [InlineData("a\u202eb", "a\\u202eb")]
    public void Refusal_OfANameWithOddCharacters_ShowsThemAsEscapes(string name, string shown)
    {
        EnvelopeRefusedException refused = Refuse(name);

        refused.Name.ShouldBe(name);
        refused.Message.ShouldContain($"\"{shown}\"");
    }

    /// <summary>It isn't one of the cases above: an attribute is stored in UTF-8, which has no half of a pair.</summary>
    [Fact]
    public void Refusal_OfANameWithHalfAPair_ShowsItAsAnEscape()
    {
        string name = ((char)0xd83d).ToString();

        EnvelopeRefusedException refused = Refuse(name);

        refused.Name.ShouldBe(name);
        refused.Message.ShouldContain("\"\\ud83d\"");
    }

    [Theory]
    [InlineData(1024, false)]
    [InlineData(1025, true)]
    public void Refusal_OfALongName_ShowsHowItBegins(int length, bool isCut)
    {
        string name = new('A', length);

        EnvelopeRefusedException refused = Refuse(name);

        refused.Name.ShouldBe(name);
        refused.Message.ShouldContain($"\"{new string('A', 1024)}{(isCut ? "..." : "")}\"");
    }

    /// <summary>An escape is shown whole or not at all.</summary>
    [Fact]
    public void Refusal_OfANameWithAnEscapeAtTheCut_EndsBeforeIt()
    {
        string begin = new('A', 1021);

        Refuse(begin + "\u0001").Message.ShouldContain($"\"{begin}...\"");
    }

    /// <summary>A dictionary that compares names by reference can hold two with the same text.</summary>
    [Fact]
    public void TryAdd_WithTwoAttributesOfOneName_ThrowsWithoutTheName()
    {
        Dictionary<string, string> attributes = new(ReferenceEqualityComparer.Instance)
        {
            [new string("planted".AsSpan())] = "a",
            [new string("planted".AsSpan())] = "b",
        };
        using NumberedBatch batch = _numbering.BeginBatch();

        ArgumentException thrown = Should.Throw<ArgumentException>(() =>
            batch.Add(Program.Details with { Attributes = attributes })
        );

        thrown.ToString().ShouldNotContain("planted");
        batch.Add()["spruitnumber"].ShouldBe(Properties.Padded(1));
    }

    [Fact]
    public void Envelope_ThatNobodyMade_GivesNothingOut() =>
        Should.Throw<InvalidOperationException>(() => new Sent(default(ClosingEvent).Envelope));

    /// <summary>In C#, anybody can make a struct without its values, in two ways that can differ.</summary>
    [Fact]
    public void Enumerator_ThatNobodyMade_HasNoProperty()
    {
        WrittenEnvelope.Enumerator[] empty = [default, new()];
        foreach (WrittenEnvelope.Enumerator one in empty)
        {
            using WrittenEnvelope.Enumerator properties = one;

            properties.MoveNext().ShouldBeFalse();
        }
    }

    [Fact]
    public void Refusal_OfAValue_NeverShowsIt()
    {
        using NumberedBatch batch = _numbering.BeginBatch();
        EnvelopeDetails details = Program.Details with { PartitionKey = "planted\u0001" };

        EnvelopeRefusedException refused = Should.Throw<EnvelopeRefusedException>(() => batch.Add(details));

        (refused.Reason, refused.Name).ShouldBe((RefusalReason.ForbiddenCharacter, "partitionkey"));
        refused.ToString().ShouldNotContain("planted");
    }

    /// <summary>What was looked at is what is written, whatever the program does with its dictionary in between.</summary>
    [Fact]
    public void TryAdd_WhoseAttributesChangeInTheFunction_WritesWhatWasLookedAt()
    {
        Dictionary<string, string> attributes = new(StringComparer.Ordinal) { ["subject"] = "first" };
        Sent? sent = null;
        using NumberedBatch batch = _numbering.BeginBatch();

        batch.TryAdd(Program.Details with { Attributes = attributes }, ownProperties: null, 0, (_, envelope) =>
        {
            attributes["subject"] = "second";
            attributes["spruitrun"] = "not allowed";
            sent = new Sent(envelope);
            return true;
        });

        sent.ShouldNotBeNull()["subject"].ShouldBe("first");
    }

    private EnvelopeRefusedException Refuse(string attribute)
    {
        using NumberedBatch batch = _numbering.BeginBatch();
        Dictionary<string, string> attributes = new(StringComparer.Ordinal) { [attribute] = "x" };
        return Should.Throw<EnvelopeRefusedException>(() =>
            batch.Add(Program.Details with { Attributes = attributes })
        );
    }

    private async Task<SendOutcomeUnknownException> UnknownAsync(
        bool isClosing,
        Func<CancellationToken, Task> send,
        CancellationToken cancellation
    ) => await Should.ThrowAsync<SendOutcomeUnknownException>(await BeginAsync(isClosing, send, cancellation));

    /// <summary>Begins to send a batch with one event, or the closing event behind one.</summary>
    private async Task<Task<SendOutcome>> BeginAsync(
        bool isClosing,
        Func<CancellationToken, Task> send,
        CancellationToken cancellation
    )
    {
        if (isClosing)
        {
            await _numbering.SendOneAsync();
            return _numbering.EndRunAsync(send, static (send, _, stop) => send(stop), cancellation);
        }
#pragma warning disable IDISP001 // The send goes on after this, and to dispose of the batch would end it.
        NumberedBatch batch = _numbering.BeginBatch();
#pragma warning restore IDISP001
        batch.Add();
        return batch.SendAsync(send, static (send, stop) => send(stop), cancellation);
    }
}
