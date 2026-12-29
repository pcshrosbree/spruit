using System.Runtime.CompilerServices;
using Shouldly;
using Xunit;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>The clock that other tests let fail. If it failed for the wrong call, or for none, they could pass without showing anything.</summary>
public sealed class SetClockTests
{
    private readonly SetClock _clock = new();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private DateTimeOffset Meant() => _clock.GetUtcNow();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private DateTimeOffset Another() => _clock.GetUtcNow();

    [Fact]
    public void LookFailsIn_AnotherMethodLooksFirst_FailsOnceInTheOneThatIsMeant()
    {
        _clock.LookFailsIn = nameof(Meant);

        Another().ShouldBe(DateTimeOffset.UnixEpoch);

        _clock.LookFailsIn.ShouldBe(nameof(Meant));
        Should.Throw<InvalidOperationException>(() => Meant()).Message.ShouldBe(SetClock.NoTimer);
        _clock.LookFailsIn.ShouldBeNull();
        Meant().ShouldBe(DateTimeOffset.UnixEpoch);
    }
}
