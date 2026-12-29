using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>What one wait of a request does with .NET's timers, which take whole milliseconds and no time beyond 49 days.</summary>
public sealed class RequestWaitTests
{
    private static RequestWait Begin(RequestClock clock, TimeSpan? longest, bool countsSilence = false) =>
        new(clock, clock.GetTimestamp(), longest, countsSilence, CancellationToken.None);

    [Fact]
    public async Task SettledAsync_APartOfAMillisecond_IsRoundedUp()
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, TimeSpan.FromTicks(10_001));

        Task<WaitEnd> settled = wait.SettledAsync();

        clock.Set.ShouldBe([TimeSpan.FromMilliseconds(2)]);
        clock.Now = clock.Due.ShouldNotBeNull();
        clock.Fire().ShouldBeTrue();
        (await settled).ShouldBe(WaitEnd.TimeIsOver);
    }

    [Fact]
    public async Task SettledAsync_ATimerThatFiresEarly_WaitsForTheRest()
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, TimeSpan.FromSeconds(1));
        Task<WaitEnd> settled = wait.SettledAsync();

        clock.Now = TimeSpan.FromMilliseconds(990);
        clock.Fire().ShouldBeFalse();

        settled.IsCompleted.ShouldBeFalse();
        clock.Set[^1].ShouldBe(TimeSpan.FromMilliseconds(10));
        clock.Now = TimeSpan.FromSeconds(1);
        clock.Fire().ShouldBeTrue();
        (await settled).ShouldBe(WaitEnd.TimeIsOver);
    }

    [Fact]
    public async Task SettledAsync_LongerThanATimerTakes_GoesInPieces()
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, TimeSpan.FromDays(60));
        Task<WaitEnd> settled = wait.SettledAsync();
        clock.Set.ShouldBe([RequestWait.LongestTimer]);

        clock.Now = RequestWait.LongestTimer;
        clock.Fire().ShouldBeFalse();

        clock.Set[^1].ShouldBe(TimeSpan.FromDays(60) - RequestWait.LongestTimer);
        clock.Now = TimeSpan.FromDays(60);
        clock.Fire().ShouldBeTrue();
        (await settled).ShouldBe(WaitEnd.TimeIsOver);
    }

    /// <summary>Both the timer and whoever looks can be late. What counts is when it came.</summary>
    [Theory]
    [InlineData(29, false)]
    [InlineData(30, false)]
    [InlineData(31, true)]
    public void CameAfter_LookedAtMuchLater_GoesByWhenItCame(int cameAt, bool isLate)
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, null);
        clock.Now = TimeSpan.FromSeconds(cameAt);
        wait.Came();

        clock.Now = TimeSpan.FromSeconds(99);

        wait.CameAfter(TimeSpan.FromSeconds(30)).ShouldBe(isLate);
        wait.CameAfter(null).ShouldBeFalse();
    }

    /// <summary>The work is over, and nobody has told the wait yet. So it has come just now.</summary>
    [Theory]
    [InlineData(30, false)]
    [InlineData(31, true)]
    public void CameAfter_NotToldYet_GoesByTheTimeNow(int now, bool isLate)
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, null);

        clock.Now = TimeSpan.FromSeconds(now);

        wait.CameAfter(TimeSpan.FromSeconds(30)).ShouldBe(isLate);
    }

    /// <summary>It came in time, and is told just while somebody looks who is late.</summary>
    [Fact]
    public void CameAfter_ToldDuringTheLook_GoesByWhenItCame()
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, null);
        clock.Now = TimeSpan.FromSeconds(31);
        clock.AfterNextLook = () =>
        {
            clock.Now = TimeSpan.FromSeconds(29);
            wait.Came();
            clock.Now = TimeSpan.FromSeconds(31);
        };

        wait.CameAfter(TimeSpan.FromSeconds(30)).ShouldBeFalse();
    }

    /// <summary>.NET's own timers take the longest piece. One millisecond more, and they throw.</summary>
    [Fact]
    public async Task LongestTimer_WithTheSystemsClock_IsTaken()
    {
        using RequestWait wait = new(
            TimeProvider.System,
            TimeProvider.System.GetTimestamp(),
            TimeSpan.MaxValue,
            countsSilence: false,
            CancellationToken.None
        );

        Task<WaitEnd> settled = wait.SettledAsync();
        wait.Came();

        (await settled).ShouldBe(WaitEnd.Came);
        Should.Throw<ArgumentOutOfRangeException>(() =>
            TimeProvider
                .System.CreateTimer(
                    _ => { },
                    null,
                    RequestWait.LongestTimer + TimeSpan.FromMilliseconds(1),
                    Timeout.InfiniteTimeSpan
                )
                .Dispose()
        );
    }

    [Fact]
    public async Task SettledAsync_CameBefore_MakesNoTimer()
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, TimeSpan.FromSeconds(1));
        wait.Came();

        (await wait.SettledAsync()).ShouldBe(WaitEnd.Came);

        clock.Set.ShouldBeEmpty();
    }

    /// <summary>Bytes of a try that was given up can still come. The timer is another wait's by then.</summary>
    [Fact]
    public async Task BeginAnew_AfterTheWait_SetsNoTimer()
    {
        using RequestClock clock = new();
        RequestWait wait = Begin(clock, null, countsSilence: true);
        Task<WaitEnd> settled = wait.SettledAsync();
        wait.Came();
        (await settled).ShouldBe(WaitEnd.Came);
        int before = clock.Set.Count;
#pragma warning disable IDISP016 // That it is over is what the test is about.
        await wait.DisposeAsync();

        wait.BeginAnew();
        wait.StandStill();
#pragma warning restore IDISP016

        clock.Set.Count.ShouldBe(before);
    }

    /// <summary>A program can keep one token for all its reads. No wait that is over stays with it, and no timer.</summary>
    [Fact]
    public async Task Dispose_OfAWaitThatNothingHasSettled_LetsGoOfTheTimerAndTheToken()
    {
        using RequestClock clock = new();
        using CancellationTokenSource program = new();
        Task<WaitEnd> settled;
        using (RequestWait wait = new(clock, 0, TimeSpan.FromSeconds(1), countsSilence: false, program.Token))
        {
            settled = wait.SettledAsync();
            clock.Due.ShouldNotBeNull();
        }

        await program.CancelAsync();

        clock.Due.ShouldBeNull();
        settled.IsCompleted.ShouldBeFalse();
    }

    /// <summary>The time of a credential does not count, whatever is told of it.</summary>
    [Fact]
    public async Task BeginAnew_WhereSilenceDoesNotCount_ChangesNothing()
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, TimeSpan.FromSeconds(100));
        Task<WaitEnd> settled = wait.SettledAsync();

        wait.BeginAnew();

        clock.Due.ShouldBe(TimeSpan.FromSeconds(100));
        wait.Came();
        (await settled).ShouldBe(WaitEnd.Came);
    }

    /// <summary>The timer is late. The byte, or a sign-in, does not bring back a try that has been silent for too long.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BeginAnew_AfterTheLongestSilence_IsTooLate(bool isByte)
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, null, countsSilence: true);
        Task<WaitEnd> settled = wait.SettledAsync();
        clock.Now = RequestWait.LongestSilence;

        if (isByte)
        {
            wait.BeginAnew();
        }
        else
        {
            wait.StandStill();
        }

        settled.IsCompleted.ShouldBeTrue();
        (await settled).ShouldBe(WaitEnd.Silence);
    }

    /// <summary>The timer is late, and both times are up. What was up first counts.</summary>
    [Theory]
    [InlineData(31, true)]
    [InlineData(29, false)]
    public async Task SettledAsync_SilenceAndTheLimitBeforeALateTimer_IsTheEarlierOne(int limit, bool isSilence)
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, TimeSpan.FromSeconds(limit), countsSilence: true);
        Task<WaitEnd> settled = wait.SettledAsync();

        clock.Now = TimeSpan.FromSeconds(40);
        clock.Fire().ShouldBeTrue();

        (await settled).ShouldBe(isSilence ? WaitEnd.Silence : WaitEnd.TimeIsOver);
    }

    /// <summary>The request began ten seconds ago. Its limit is still the same moment, and a silence begins now.</summary>
    [Theory]
    [InlineData(true, 30)]
    [InlineData(false, 90)]
    public async Task SettledAsync_InTheMiddleOfARequest_CountsFromItsBeginning(bool countsSilence, int seconds)
    {
        using RequestClock clock = new();
        clock.Now = TimeSpan.FromSeconds(10);
        using RequestWait wait = new(clock, 0, TimeSpan.FromSeconds(100), countsSilence, CancellationToken.None);

        Task<WaitEnd> settled = wait.SettledAsync();

        clock.Set.ShouldBe([TimeSpan.FromSeconds(seconds)]);
        wait.Came();
        (await settled).ShouldBe(WaitEnd.Came);
    }

    /// <summary>Silence that has ended at the same moment as the limit is the limit's.</summary>
    [Fact]
    public async Task SettledAsync_SilenceAndTheLimitAtOnce_IsTheLimit()
    {
        using RequestClock clock = new();
        using RequestWait wait = Begin(clock, RequestWait.LongestSilence, countsSilence: true);
        Task<WaitEnd> settled = wait.SettledAsync();

        clock.Now = RequestWait.LongestSilence;
        clock.Fire().ShouldBeTrue();

        (await settled).ShouldBe(WaitEnd.TimeIsOver);
    }
}
