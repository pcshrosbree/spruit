using CsCheck;
using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>How long Spruit waits before the next try. The numbers in the tables are those of decisions 0093 and 0094.</summary>
public sealed class BackoffTests
{
    private const uint Most = uint.MaxValue;
    private static readonly TimeSpan s_day = TimeSpan.FromDays(1);

    private static RetryContext After(long failedTries, TimeSpan? left = null, TimeSpan? requested = null) =>
        new()
        {
            Kind = RequestKind.ReadFile,
            FailedTries = failedTries,
            TimeLeft = left,
            RequestedWait = requested,
        };

    /// <summary>With a draw of 0, the wait is the ceiling.</summary>
    private static double CeilingAfter(Backoff backoff, long failedTries) =>
        backoff.WaitBefore(After(failedTries), less: 0, more: 0).TotalSeconds;

    private static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds);

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(4, 8)]
    [InlineData(5, 16)]
    [InlineData(6, 30)]
    [InlineData(7, 30)]
    [InlineData(63, 30)]
    [InlineData(64, 30)]
    [InlineData(65, 30)]
    [InlineData(int.MaxValue, 30)]
    [InlineData(int.MaxValue + 1L, 30)]
    [InlineData(long.MaxValue, 30)]
    public void WaitBefore_TheDefault_DoublesUpToThirtySeconds(long failedTries, double expected) =>
        CeilingAfter(Backoff.Default, failedTries).ShouldBe(expected);

    [Theory]
    [InlineData(1, 0.2)]
    [InlineData(2, 0.2)]
    [InlineData(3, 0.4)]
    [InlineData(4, 0.6)]
    [InlineData(5, 1)]
    [InlineData(6, 1.6)]
    [InlineData(7, 2.6)]
    [InlineData(8, 4.2)]
    [InlineData(9, 6.8)]
    [InlineData(10, 11)]
    [InlineData(11, 17.8)]
    [InlineData(12, 20)]
    [InlineData(13, 20)]
    [InlineData(int.MaxValue, 20)]
    [InlineData(int.MaxValue + 1L, 20)]
    [InlineData(long.MaxValue, 20)]
    public void WaitBefore_Fibonacci_AddsTheTwoBefore(long failedTries, double expected) =>
        CeilingAfter(Backoff.Fibonacci(Seconds(0.2), Seconds(20)), failedTries).ShouldBe(expected);

    /// <summary>The longest time of the type is allowed too, and no ceiling goes beyond it or below the one before.</summary>
    [Fact]
    public void WaitBefore_UpToTheLongestTimeOfAll_NeverOverflows()
    {
        TimeSpan tick = TimeSpan.FromTicks(1);
        foreach (
            Backoff backoff in (Backoff[])
                [Backoff.Exponential(tick, TimeSpan.MaxValue), Backoff.Fibonacci(tick, TimeSpan.MaxValue)]
        )
        {
            TimeSpan before = TimeSpan.Zero;
            for (int failedTries = 1; failedTries <= 200; failedTries++)
            {
                TimeSpan ceiling = backoff.WaitBefore(After(failedTries), less: 0, more: 0);

                ceiling.ShouldBeGreaterThanOrEqualTo(before);
                before = ceiling;
            }
            before.ShouldBe(TimeSpan.MaxValue);
        }
    }

    /// <summary>The last ceiling before the longest is the greatest power of two that a time can hold.</summary>
    [Fact]
    public void WaitBefore_TheLastDoubling_IsStillCounted()
    {
        Backoff backoff = Backoff.Exponential(TimeSpan.FromTicks(1), TimeSpan.MaxValue);

        backoff.WaitBefore(After(63), less: 0, more: 0).Ticks.ShouldBe(1L << 62);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(40)]
    public void WaitBefore_AFirstTimeOverTheLongest_IsCutToThat(int failedTries)
    {
        CeilingAfter(Backoff.Exponential(Seconds(5), Seconds(3)), failedTries).ShouldBe(3);
        CeilingAfter(Backoff.Fibonacci(Seconds(5), Seconds(3)), failedTries).ShouldBe(3);
        CeilingAfter(Backoff.From(_ => Seconds(5), Seconds(3)), failedTries).ShouldBe(3);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(int.MaxValue)]
    public void WaitBefore_WithAZero_IsZeroAndStillKeepsToStorage(int failedTries)
    {
        foreach (
            Backoff backoff in (Backoff[])
                [
                    Backoff.Exponential(TimeSpan.Zero, s_day),
                    Backoff.Exponential(s_day, TimeSpan.Zero),
                    Backoff.Fibonacci(TimeSpan.Zero, s_day),
                    Backoff.Fibonacci(s_day, TimeSpan.Zero),
                    Backoff.From(_ => TimeSpan.Zero, s_day),
                    Backoff.From(_ => TimeSpan.MinValue, s_day),
                ]
        )
        {
            backoff.WaitBefore(After(failedTries), Most, Most).ShouldBe(TimeSpan.Zero);
            backoff.WaitBefore(After(failedTries, requested: Seconds(3)), Most, 0).ShouldBe(Seconds(3));
        }
    }

    [Theory]
    [InlineData(0u, 8)]
    [InlineData(1u << 31, 6)]
    [InlineData(Most, 4)]
    public void WaitBefore_TheDraw_GivesHalfOfTheCeilingToTheWhole(uint less, double expected) =>
        Backoff.Default.WaitBefore(After(4), less, more: 0).TotalSeconds.ShouldBe(expected, tolerance: 1e-6);

    /// <summary>The table of decision 0093, point 6. Where the request fails there, the wait does not end before the limit.</summary>
    [Theory]
    [InlineData(32, null, 22)]
    [InlineData(25, null, 15)]
    [InlineData(25, 12.0, 15)]
    [InlineData(25, 18.0, 18)]
    [InlineData(25, 25.0, 25)]
    [InlineData(10.5, null, 0.5)]
    [InlineData(10.4, null, 28)]
    [InlineData(10, null, 28)]
    [InlineData(100, 28.0, 28)]
    [InlineData(8, 5.0, 28)]
    [InlineData(38, null, 28)]
    [InlineData(37.9, null, 27.9)]
    public void WaitBefore_NearTheLimit_LeavesTenSecondsIfItCan(double left, double? requested, double expected)
    {
        Backoff backoff = Backoff.From(_ => Seconds(28), Seconds(30));
        RetryContext next = After(1, Seconds(left), requested is { } asked ? Seconds(asked) : null);

        backoff.WaitBefore(next, less: 0, more: 0).ShouldBe(Seconds(expected));
    }

    /// <summary>To storage's wait, up to a fifth is added, and no more than what still leaves ten seconds.</summary>
    [Theory]
    [InlineData(null, 60, 0u, 60)]
    [InlineData(null, 60, 1u << 31, 66)]
    [InlineData(null, 60, Most, 72)]
    [InlineData(82.0, 60, Most, 72)]
    [InlineData(75.0, 60, Most, 65)]
    [InlineData(75.0, 60, 1u << 31, 62.5)]
    [InlineData(70.0, 60, Most, 60)]
    [InlineData(65.0, 60, Most, 60)]
    [InlineData(5.0, 60, Most, 60)]
    public void WaitBefore_ALongerWaitOfStorage_GoesFirstWithALittleMore(
        double? left,
        double requested,
        uint more,
        double expected
    ) =>
        Backoff
            .Default.WaitBefore(After(9, left is { } time ? Seconds(time) : null, Seconds(requested)), less: 0, more)
            .TotalSeconds.ShouldBe(expected, tolerance: 1e-6);

    /// <summary>A wait of storage that is as long as the one drawn is not longer, so nothing is added.</summary>
    [Fact]
    public void WaitBefore_AWaitOfStorageLikeTheOneDrawn_AddsNothing() =>
        Backoff.Default.WaitBefore(After(4, requested: Seconds(8)), less: 0, Most).ShouldBe(Seconds(8));

    [Fact]
    public void WaitBefore_TheLongestWaitOfStorage_DoesNotOverflow()
    {
        TimeSpan almost = TimeSpan.MaxValue - Seconds(1);

        // The addition is drawn from the whole fifth, and what goes over is cut then.
        Backoff.Default.WaitBefore(After(1, requested: almost), 0, 1u << 31).ShouldBe(TimeSpan.MaxValue);
        Backoff.Default.WaitBefore(After(1, TimeSpan.MaxValue, TimeSpan.MaxValue), 0, Most).ShouldBe(TimeSpan.MaxValue);
        // Less than no time left is none, and leaves no room for an addition.
        Backoff.Default.WaitBefore(After(1, TimeSpan.MinValue, Seconds(60)), 0, Most).ShouldBe(Seconds(60));
    }

    /// <summary>What an observer can say of a wait without the rule's own steps, for any times.</summary>
    [Fact]
    public void WaitBefore_AnyTimes_KeepsWhatTheRulePromises()
    {
        Gen<TimeSpan> time = Gen.Int[0, 900].Select(tenths => TimeSpan.FromMilliseconds(100 * tenths));
        Gen.Select(Gen.Int[1, 9], time.Nullable(), time.Nullable(), Gen.UInt, Gen.UInt)
            .Sample(
                (failedTries, left, requested, less, more) =>
                {
                    double ceiling = Math.Min(30, Math.Pow(2, failedTries - 1));
                    double asked = requested?.TotalSeconds ?? 0;

                    double wait = Backoff
                        .Default.WaitBefore(After(failedTries, left, requested), less, more)
                        .TotalSeconds;

                    wait.ShouldBeGreaterThanOrEqualTo(asked, "never less than storage asks for");
                    wait.ShouldBeGreaterThanOrEqualTo(0.5);
                    wait.ShouldBeLessThanOrEqualTo(Math.Max(ceiling, asked * 1.2) + 1e-6);
                    if (left is { } limit && limit.TotalSeconds >= 10.5 && wait > asked)
                    {
                        (limit.TotalSeconds - wait).ShouldBeGreaterThanOrEqualTo(10 - 1e-6);
                    }
                    if (left is null || left.Value.TotalSeconds - 10 >= ceiling)
                    {
                        wait.ShouldBeGreaterThanOrEqualTo(ceiling / 2, "shortened for nothing");
                    }
                },
                iter: 10_000
            );
    }

    /// <summary>By chance, one of these fails less than once in 10 to the power of 50 runs.</summary>
    [Fact]
    public void WaitBefore_WithoutGivenDraws_DrawsAnew()
    {
        double[] waits = [.. Enumerable.Range(0, 1_000).Select(_ => Backoff.Default.WaitBefore(After(9)).TotalSeconds)];
        double[] ofStorage =
        [
            .. Enumerable
                .Range(0, 1_000)
                .Select(_ => Backoff.Default.WaitBefore(After(1, requested: Seconds(60))).TotalSeconds),
        ];

        waits.ShouldAllBe(wait => wait >= 15 && wait <= 30);
        waits.Min().ShouldBeLessThan(18);
        waits.Max().ShouldBeGreaterThan(27);
        ofStorage.ShouldAllBe(wait => wait >= 60 && wait <= 72);
        ofStorage.Min().ShouldBeLessThan(62.4);
        ofStorage.Max().ShouldBeGreaterThan(69.6);
    }

    /// <summary>
    /// The two draws have nothing to do with each other. Storage asks for 0.9 seconds here, and four in five of the first draws, all
    /// between 0.5 and 0.9, give way to that. The addition is then under a tenth of its greatest just as often as over nine tenths. If
    /// one draw served for both, no small addition would come. By chance, this fails less than once in 10 to the power of 25 runs.
    /// </summary>
    [Fact]
    public void WaitBefore_WithoutGivenDraws_DrawsTheAdditionByItself()
    {
        RetryContext next = After(1, requested: Seconds(0.9));

        int low = Enumerable.Range(0, 10_000).Count(_ => Backoff.Default.WaitBefore(next) < Seconds(0.918));

        // About 1,160 are expected, and 360 with one draw for both.
        low.ShouldBeGreaterThan(760);
    }

    [Fact]
    public void WaitBefore_AFunction_IsAskedOnceAndNotBeforeTheFirstTry()
    {
        List<RetryContext> asked = [];
        Backoff backoff = Backoff.From(
            next =>
            {
                asked.Add(next);
                return Seconds(next.Kind == RequestKind.ListFiles ? 2 : 10);
            },
            Seconds(30)
        );
        RetryContext list = After(2, Seconds(100), Seconds(1)) with { Kind = RequestKind.ListFiles };

        backoff.WaitBefore(After(0), 0, 0).ShouldBe(TimeSpan.Zero);
        backoff.WaitBefore(list, 0, 0).ShouldBe(Seconds(2));
        backoff.WaitBefore(After(1), 0, 0).ShouldBe(Seconds(10));

        asked.ShouldBe([list, After(1)]);
    }

    [Fact]
    public void Make_ATimeBelowZero_IsRefused()
    {
        TimeSpan below = Timeout.InfiniteTimeSpan;

        Should.Throw<ArgumentOutOfRangeException>(() => Backoff.Exponential(below, s_day)).ParamName.ShouldBe("first");
        Should
            .Throw<ArgumentOutOfRangeException>(() => Backoff.Exponential(s_day, below))
            .ParamName.ShouldBe("longest");
        Should.Throw<ArgumentOutOfRangeException>(() => Backoff.Fibonacci(below, s_day)).ParamName.ShouldBe("unit");
        Should.Throw<ArgumentOutOfRangeException>(() => Backoff.Fibonacci(s_day, below)).ParamName.ShouldBe("longest");
        Should.Throw<ArgumentOutOfRangeException>(() => Backoff.From(_ => s_day, below)).ParamName.ShouldBe("longest");
        Should.Throw<ArgumentNullException>(() => Backoff.From(null!, s_day)).ParamName.ShouldBe("ceiling");
    }
}
