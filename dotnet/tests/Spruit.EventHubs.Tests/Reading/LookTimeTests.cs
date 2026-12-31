using Shouldly;
using Spruit.EventHubs.Reading;
using Spruit.EventHubs.Retries;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>The time of a look into the files: what counts as progress, and what comes first if two things happen at once.</summary>
public sealed class LookTimeTests
{
    private static readonly TimeSpan s_limit = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan s_nearly = s_limit - TimeSpan.FromMilliseconds(1);

    private readonly SetClock _clock = new();

    [Fact]
    public void Token_NoProgressForTheLimit_Fires()
    {
        using LookTime time = new(s_limit, _clock, TestContext.Current.CancellationToken);

        _clock.Advance(s_nearly);
        time.Token.IsCancellationRequested.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromMilliseconds(1));

        time.Token.IsCancellationRequested.ShouldBeTrue();
        time.TryFinish().ShouldBeFalse();
    }

    [Fact]
    public void Progressed_BeforeTheTimeIsUp_BeginsAnew()
    {
        using LookTime time = new(s_limit, _clock, TestContext.Current.CancellationToken);

        _clock.Advance(s_nearly);
        time.Progressed();
        _clock.Advance(s_nearly);

        time.Token.IsCancellationRequested.ShouldBeFalse();
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        time.Token.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>The files' reader still has the token, for as long as the read is in the files.</summary>
    [Fact]
    public void TryFinish_InTime_LeavesOnlyTheProgramsCancellation()
    {
        using CancellationTokenSource program = new();
        using LookTime time = new(s_limit, _clock, program.Token);

        time.TryFinish().ShouldBeTrue();
        _clock.Advance(s_limit * 2);
        time.Progressed();
        _clock.Advance(s_limit * 2);
        time.Token.IsCancellationRequested.ShouldBeFalse();
        program.Cancel();

        time.Token.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>A request can report a byte after the look is over, on a thread of its own.</summary>
    [Fact]
    public void Progressed_AfterDispose_DoesNothing()
    {
        LookTime time = new(s_limit, _clock, TestContext.Current.CancellationToken);
#pragma warning disable IDISP016, IDISP017 // That it is used once more is what the test is about.
        time.Dispose();

        time.Progressed();
#pragma warning restore IDISP016, IDISP017

        _clock.Waiting.ShouldBe(0);
    }

    /// <summary>Its one timer fires when a test says so, also too early.</summary>
    private sealed class HeldClock : TimeProvider, ITimer
    {
        public TimeSpan Now { get; set; }

        public Action Fires { get; private set; } = static () => { };

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Now.Ticks;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Fires = () => callback(state);
            return this;
        }

        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>The timer fires, but the look has made progress since it was set. The time has begun anew then.</summary>
    [Fact]
    public void Progressed_JustAsTheTimerFires_BeginsAnew()
    {
        using HeldClock clock = new();
        using LookTime time = new(s_limit, clock, TestContext.Current.CancellationToken);

        clock.Now = s_limit - TimeSpan.FromTicks(1);
        time.Progressed();
        clock.Now = s_limit;
        clock.Fires();
        time.Token.IsCancellationRequested.ShouldBeFalse();
        clock.Now = s_limit * 2;
        clock.Fires();

        time.Token.IsCancellationRequested.ShouldBeTrue();
    }

    /// <summary>The limit is over by the clock, and the timer is late. Progress comes too late then.</summary>
    [Fact]
    public void Progressed_BehindTheLimitWithALateTimer_IsTooLate()
    {
        using HeldClock clock = new();
        using LookTime time = new(s_limit, clock, TestContext.Current.CancellationToken);

        clock.Now = s_limit;
        time.Progressed();
        clock.Fires();

        time.Token.IsCancellationRequested.ShouldBeTrue();
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    public void TryFinish_AboutTheLimitWithALateTimer_GoesByTheClock(long ticksBehind, bool isInTime)
    {
        using HeldClock clock = new();
        using LookTime time = new(s_limit, clock, TestContext.Current.CancellationToken);

        clock.Now = s_limit + TimeSpan.FromTicks(ticksBehind);

        time.TryFinish().ShouldBe(isInTime);
    }

    /// <summary>What a test's work says and does.</summary>
    private sealed class Work(StorageAnswer<int> answer, Action<ITryReport> does) : IRequestWork<StorageAnswer<int>>
    {
        public bool HasToken => true;

        public RequestEnd? NotPrepared => null;

        public Task<bool> PrepareAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<bool> PrepareAfterWaitAsync(TimeSpan? left, CancellationToken stop) => Task.FromResult(true);

        public Task<TryAnswer<StorageAnswer<int>>> SendAsync(ITryReport report, CancellationToken stop)
        {
            does(report);
            return Task.FromResult(new TryAnswer<StorageAnswer<int>>(new TryOutcome(Failure: null), answer));
        }

        public void TryIsOver(bool counts) { }
    }

    /// <summary>What a try tells is passed on. Kept bytes and a good answer are progress. The credential's steps, a byte that is not kept, and a refusal are none.</summary>
    [Theory]
    [InlineData("a good answer", 1)]
    [InlineData("a refusal", 0)]
    [InlineData("a refusal behind kept bytes", 1)]
    // The last byte of a part is told of as none, and a number that is told twice brings nothing new.
    [InlineData("a refusal behind a last byte", 0)]
    [InlineData("a refusal behind twice the same", 1)]
    [InlineData("a refusal behind more and more", 2)]
    [InlineData("a refusal behind steps that keep nothing", 0)]
    public async Task SendAsync_ATryTellsWhatItDoes_CountsOnlyProgress(string what, int expected)
    {
        int progress = 0;
        Told told = new();
        StorageAnswer<int> answer = what is "a good answer"
            ? new StorageAnswer<int>(value: 1, head: null)
            : new StorageAnswer<int>(AnswerFault.Gone, head: null);
        WatchedWork<int> watched = new(new Work(answer, report =>
            {
                if (what.EndsWith("kept bytes", StringComparison.Ordinal))
                {
                    report.Holds(5);
                }
                foreach (int bytes in ToldIn(what))
                {
                    report.Holds(bytes);
                }
                if (what.EndsWith("nothing", StringComparison.Ordinal))
                {
                    report.StandStill();
                    report.BeginAnew();
                }
            }), () => progress++);

        _ = await watched.SendAsync(told, TestContext.Current.CancellationToken);

        progress.ShouldBe(expected);
        told.Text.ShouldBe(
            what.EndsWith("kept bytes", StringComparison.Ordinal) ? "holds 5 "
            : what.EndsWith("nothing", StringComparison.Ordinal) ? "stands still begins anew "
            : string.Concat(ToldIn(what).Select(static bytes => $"holds {bytes} "))
        );
    }

    private static int[] ToldIn(string what) =>
        what switch
        {
            "a refusal behind a last byte" => [0],
            "a refusal behind twice the same" => [5, 5],
            "a refusal behind more and more" => [5, 6],
            _ => [],
        };

    private sealed class Told : ITryReport
    {
        public string Text { get; private set; } = "";

        public void BeginAnew() => Text += "begins anew ";

        public void StandStill() => Text += "stands still ";

        public void Holds(int bytes) => Text += $"holds {bytes} ";
    }
}
