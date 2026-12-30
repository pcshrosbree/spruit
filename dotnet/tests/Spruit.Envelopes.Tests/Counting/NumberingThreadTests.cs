using Shouldly;
using Spruit.Envelopes.Counting;
using Xunit;

namespace Spruit.Envelopes.Tests.Counting;

/// <summary>Two threads at the same moment (COUNT-6 and COUNT-12). Each test has many tries, since one alone seldom meets the moment.</summary>
public sealed class NumberingThreadTests
{
    private const int Tries = 20_000;

    [Fact]
    public async Task SendAndBatch_ThatEndAtTheSameMoment_HaveOneEnd()
    {
        EventNumbering numbering = new("3");
        using Barrier both = new(2);
        int confirmed = 0;
        for (int i = 0; i < Tries; i++)
        {
            using NumberedBatch batch = numbering.BeginBatch();
            Sent sent = batch.Add();
            TaskCompletionSource end = new();
            Task<SendOutcome> send = batch.SendAsync(end.Task);

            await TogetherAsync(both, end.SetResult, batch.Dispose);

            SendEnd known = await send.ToldAsync();
            known.ShouldBe(batch.End);
            confirmed += known is SendEnd.Confirmed ? 1 : 0;
            CheckNext(numbering, sent, known);
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{confirmed} of {Tries} were confirmed first.");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NextBatch_AfterASendAndABatchThatEndAtTheSameMoment_CanBeginAtOnce(bool afterTheBatch)
    {
        EventNumbering numbering = new("3");
        using Barrier both = new(2);
        for (int i = 0; i < Tries; i++)
        {
            using NumberedBatch batch = numbering.BeginBatch();
            batch.Add();
            TaskCompletionSource end = new();
            Task<SendOutcome> send = batch.SendAsync(end.Task);

            void BeginNext() => numbering.BeginBatch().Dispose();
            await TogetherAsync(
                both,
                () =>
                {
                    end.SetResult();
                    if (!afterTheBatch)
                    {
                        // The rest of the send has run within SetResult, so its call is over here.
                        send.IsCompleted.ShouldBeTrue();
                        BeginNext();
                    }
                },
                () =>
                {
                    batch.Dispose();
                    if (afterTheBatch)
                    {
                        BeginNext();
                    }
                }
            );

            (await send.ToldAsync()).ShouldBe(batch.End);
        }
    }

    [Fact]
    public async Task SendAndBatch_ThatBeginAndEndAtTheSameMoment_AgreeOnWhatWentOut()
    {
        EventNumbering numbering = new("3");
        using Barrier both = new(2);
        int refused = 0;
        for (int i = 0; i < Tries; i++)
        {
            using NumberedBatch batch = numbering.BeginBatch();
            Sent sent = batch.Add();
            int calls = 0;
            Task<SendOutcome>? send = null;

            await TogetherAsync(
                both,
                () =>
                {
                    try
                    {
                        send = batch.SendAsync(
                            0,
                            (_, _) =>
                            {
                                calls++;
                                return Task.CompletedTask;
                            },
                            CancellationToken.None
                        );
                    }
                    catch (InvalidOperationException)
                    {
                        refused++;
                    }
                },
                batch.Dispose
            );

            SendEnd known = send is null ? SendEnd.NothingSent : await send.ToldAsync();
            known.ShouldBe(batch.End);
            calls.ShouldBe(known is SendEnd.NothingSent ? 0 : 1);
            CheckNext(numbering, sent, known);
        }
        TestContext.Current.TestOutputHelper?.WriteLine($"{refused} of {Tries} were ended first.");
    }

    [Fact]
    public async Task TwoBatches_BegunAtTheSameMoment_AreNeverBothOpen()
    {
        EventNumbering numbering = new("3");
        using Barrier both = new(2);
        for (int i = 0; i < Tries; i++)
        {
            NumberedBatch?[] begun = new NumberedBatch?[2];

            await TogetherAsync(both, () => begun[0] = TryBegin(numbering), () => begun[1] = TryBegin(numbering));

            begun.Count(one => one is not null).ShouldBe(1);
            foreach (NumberedBatch? one in begun)
            {
                one?.Dispose();
            }
        }
    }

    private static NumberedBatch? TryBegin(EventNumbering numbering)
    {
        try
        {
            return numbering.BeginBatch();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The next event has to fit the end that the program was told.</summary>
    private static void CheckNext(EventNumbering numbering, Sent sent, SendEnd known)
    {
        using NumberedBatch next = numbering.BeginBatch();
        Sent first = next.Add();
        long number = long.Parse(
            sent["spruitnumber"].ShouldNotBeNull(),
            System.Globalization.CultureInfo.InvariantCulture
        );
        switch (known)
        {
            case SendEnd.NothingSent:
                first["spruitnumber"].ShouldBe(sent["spruitnumber"]);
                first["spruitended"].ShouldBe(sent["spruitended"]);
                break;
            case SendEnd.Confirmed:
                (first["spruitrun"], first["spruitnumber"]).ShouldBe(
                    (sent["spruitrun"], Properties.Padded(number + 1))
                );
                break;
            default:
                known.ShouldBe(SendEnd.NotKnown);
                first["spruitnumber"].ShouldBe(Properties.Padded(1));
                first["spruitended"]
                    .ShouldNotBeNull()
                    .ShouldEndWith($";{sent["spruitrun"]},{number - 1},{number},{number}-{number}");
                break;
        }
    }

    private static async Task TogetherAsync(Barrier both, Action one, Action other)
    {
        Task first = Task.Run(() =>
        {
            both.SignalAndWait(TestContext.Current.CancellationToken);
            one();
        });
        both.SignalAndWait(TestContext.Current.CancellationToken);
        try
        {
            other();
        }
        finally
        {
            await first;
        }
    }
}
