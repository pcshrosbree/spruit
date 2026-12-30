using System.Globalization;
using CsCheck;
using Shouldly;
using Spruit.Envelopes.Counting;
using Xunit;

namespace Spruit.Envelopes.Tests.Counting;

/// <summary>Whatever a program does in whatever order: what went out has each number of a run once, and a reader can use each event.</summary>
public sealed class NumberingPropertyTests
{
    private const int Limit = 6;
    private const int MostSteps = 60;
    private const int Lists = 2_000;

    private enum Does
    {
        Begin,
        Add,
        AddWithoutRoom,
        AddThatThrows,
        SendWell,
        SendAndFail,
        SendTooLate,
        SendCancelled,
        End,
        Close,
        CloseAndFail,
    }

    [Fact]
    public Task Numbers_ThatWentOut_AreEachThereOnceAndInOrder() =>
        Gen.Enum<Does>()
            .Array[0, MostSteps]
            .SampleAsync(
                async steps =>
                {
                    EventNumbering numbering = new("3", Limit);
                    List<Sent> sent = [];
                    List<Sent> inBatch = [];
                    List<Does> called = [];
                    NumberedBatch? batch = null;
                    bool isOpen = false;
                    foreach (Does step in steps)
                    {
                        bool isRefused = false;
                        called.Clear();
                        // An open batch stands in the way of the next one and of the closing event. Only an open one can be used.
                        bool hasToBeRefused = step switch
                        {
                            Does.Begin or Does.Close or Does.CloseAndFail => isOpen,
                            Does.End => false,
                            _ => batch is not null && !isOpen,
                        };
                        try
                        {
                            if (step is Does.Begin)
                            {
#pragma warning disable IDISP003 // If the last one were still open, this call would throw.
                                batch = numbering.BeginBatch();
#pragma warning restore IDISP003
                                inBatch.Clear();
                            }
                            else if (step is Does.Close or Does.CloseAndFail)
                            {
                                await CloseAsync(numbering, step, sent, called);
                            }
                            else if (batch is not null)
                            {
                                await UseAsync(batch, step, inBatch, sent, called);
                            }
                        }
                        catch (InvalidOperationException)
                        {
                            isRefused = true;
                        }
                        catch (ProgramException) when (step is Does.AddThatThrows)
                        {
                            isOpen = false;
                        }
                        catch (OperationCanceledException) when (step is Does.SendCancelled)
                        {
                            // Nothing went out, and the batch is over.
                        }
                        catch (SendOutcomeUnknownException)
                            when (step is Does.SendAndFail or Does.SendTooLate or Does.CloseAndFail)
                        {
                            // The function failed, or came too late, as it was told to.
                        }
                        isRefused.ShouldBe(hasToBeRefused, step.ToString());
                        (isRefused && called.Count > 0).ShouldBeFalse(
                            $"{step} ran the program's function before refusing the call"
                        );
                        isOpen = step switch
                        {
                            Does.Begin => true,
                            Does.Add or Does.AddWithoutRoom or Does.AddThatThrows or Does.Close or Does.CloseAndFail =>
                                isOpen,
                            _ => false,
                        };
                    }
                    batch?.Dispose();
                    Check(sent);
                },
                iter: Lists
            );

    private static async Task UseAsync(
        NumberedBatch batch,
        Does step,
        List<Sent> inBatch,
        List<Sent> sent,
        List<Does> called
    )
    {
        switch (step)
        {
            case Does.Add or Does.AddWithoutRoom or Does.AddThatThrows:
                batch.TryAdd(Program.Details, ownProperties: null, 0, (_, envelope) =>
                {
                    called.Add(step);
                    if (step is Does.Add)
                    {
                        inBatch.Add(new Sent(envelope));
                    }
                    return step is Does.AddThatThrows ? throw new ProgramException() : step is Does.Add;
                });
                break;
            case Does.End:
#pragma warning disable IDISP007 // To end the batch is this step.
                batch.Dispose();
#pragma warning restore IDISP007
                break;
            default:
                await batch.SendAsync(
                    0,
                    (_, _) =>
                    {
                        called.Add(step);
                        sent.AddRange(inBatch);
                        if (step is Does.SendTooLate)
                        {
                            batch.Dispose();
                        }
                        return step is Does.SendAndFail ? throw new ProgramException() : Task.CompletedTask;
                    },
                    new CancellationToken(step is Does.SendCancelled)
                );
                break;
        }
    }

    private static Task<SendOutcome> CloseAsync(
        EventNumbering numbering,
        Does step,
        List<Sent> sent,
        List<Does> called
    ) =>
        numbering.EndRunAsync(
            0,
            (_, closing, _) =>
            {
                called.Add(step);
                sent.Add(new Sent(closing.Envelope));
                return step is Does.Close ? Task.CompletedTask : throw new ProgramException();
            },
            CancellationToken.None
        );

    private static void Check(List<Sent> sent)
    {
        HashSet<string> runs = new(StringComparer.Ordinal);
        string? run = null;
        long last = 0;
        foreach (Sent one in sent)
        {
            one.Read().TryGetNumbered(out NumberedEvent read).ShouldBeTrue();
            string name = read.Run.ToString();
            if (!string.Equals(name, run, StringComparison.Ordinal))
            {
                runs.Add(name).ShouldBeTrue("a run goes on after another one has begun");
                if (run is not null)
                {
                    // The run just before is always named, and it is the last one.
                    one["spruitended"]
                        .ShouldNotBeNull()
                        .Split(';')[^1]
                        .Split(',')[..3]
                        .ShouldBe([run, Text(one, last), last.ToString(CultureInfo.InvariantCulture)]);
                }
                (run, last) = (name, 0);
            }
            read.Number.ShouldBe(++last);
            read.Number.ShouldBeLessThanOrEqualTo(Limit);
        }
    }

    /// <summary>How far the last run was confirmed, as the event says it: at most its last number.</summary>
    private static string Text(Sent one, long last)
    {
        string confirmed = one["spruitended"].ShouldNotBeNull().Split(';')[^1].Split(',')[1];
        long.Parse(confirmed, CultureInfo.InvariantCulture).ShouldBeLessThanOrEqualTo(last);
        return confirmed;
    }
}
