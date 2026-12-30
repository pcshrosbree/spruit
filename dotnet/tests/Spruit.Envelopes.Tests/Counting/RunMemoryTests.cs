using Shouldly;
using Spruit.Envelopes.Counting;
using Xunit;

namespace Spruit.Envelopes.Tests.Counting;

/// <summary>The memory at the real greatest number, which the shared lists never reach.</summary>
public sealed class RunMemoryTests
{
    private const long Greatest = long.MaxValue;
    private readonly RunMemory _memory = new(Greatest);

    [Fact]
    public void HasNumberAfter_InANewRun_EndsAtTheGreatestNumber()
    {
        _memory.HasNumberAfter(Greatest - 1).ShouldBeTrue();
        _memory.HasNumberAfter(Greatest).ShouldBeFalse();
    }

    [Fact]
    public void NoteBatch_UpToTheGreatestNumber_EndsTheRun()
    {
        _memory.NoteBatch("a", Greatest - 1, "/source", isConfirmed: true);
        (_memory.OpenRun, _memory.HasNumberAfter(0), _memory.HasNumberAfter(1)).ShouldBe(("a", true, false));

        _memory.NoteBatch("a", 1, "/source", isConfirmed: true);

        (_memory.OpenRun, _memory.Confirmed).ShouldBe((null, 0));
        _memory.DescribeEarlier().ShouldBe($"all;a,{Greatest},{Greatest}");
    }

    [Fact]
    public void NoteClosing_WithTheGreatestNumber_NamesItAsNotKnown()
    {
        _memory.NoteBatch("a", Greatest - 1, "/source", isConfirmed: true);

        _memory.NoteClosing("a", isConfirmed: false);

        _memory.DescribeEarlier().ShouldBe($"all;a,{Greatest - 1},{Greatest},{Greatest}-{Greatest}");
    }
}
