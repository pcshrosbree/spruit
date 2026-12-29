using Shouldly;
using Spruit.EventHubs.Retries;
using Xunit;

namespace Spruit.EventHubs.Tests.Retries;

/// <summary>The look for a lack of memory in an exception. Which one it finds has its tests at the answers of storage.</summary>
[Collection(MeasuringTests.Name)]
public sealed class LackOfMemoryTests
{
    /// <summary>Far more than a look takes. It is there so that a look without an end fails the test, and doesn't stop the run.</summary>
    private static readonly TimeSpan s_longest = TimeSpan.FromMinutes(1);

    /// <summary>.NET makes the list of several exceptions when somebody first asks for it, and keeps it. All else makes no object.</summary>
    [Fact]
    public void IsIn_SeveralExceptionsInOne_AllocatesNothing()
    {
        InvalidOperationException other = new("made up");
        AggregateException several = new(other, new AggregateException(other, other));

        Allocations.InRounds(100, () => LackOfMemory.IsIn(several)).ShouldBe(0);
    }

    /// <summary>A lack of memory behind so many exceptions that each hold two others.</summary>
    /// <param name="lists">How many of them.</param>
    private static Exception Behind(int lists)
    {
#pragma warning disable CA2201 // It stands in for the runtime's.
        Exception one = new OutOfMemoryException();
#pragma warning restore CA2201
        InvalidOperationException other = new("made up");
        for (int i = 0; i < lists; i++)
        {
            one = new AggregateException(other, one);
        }
        return one;
    }

    /// <summary>The look has a bound, and holds also where a look without one would end the process.</summary>
    [Theory]
    [InlineData(LackOfMemory.MostLists, true)]
    [InlineData(LackOfMemory.MostLists + 1, false)]
    [InlineData(200_000, false)]
    public void IsIn_ManyExceptionsInsideEachOther_LooksIntoSoManyAlone(int lists, bool isSeen) =>
        LackOfMemory.IsIn(Behind(lists)).ShouldBe(isSeen);

    /// <summary>Of the exceptions in a list, each is looked at. And one that holds just another one costs no more of the stack, however many follow each other.</summary>
    [Fact]
    public void IsIn_LastInAListAndBehindMany_IsSeen()
    {
#pragma warning disable CA2201 // It stands in for the runtime's.
        Exception one = new OutOfMemoryException();
#pragma warning restore CA2201
        for (int i = 0; i < 200_000; i++)
        {
            one = new InvalidOperationException("made up", one);
        }
        InvalidOperationException other = new("made up");

        LackOfMemory.IsIn(new AggregateException(other, other, one)).ShouldBeTrue();
    }

    /// <summary>The same exception stands in both places of each list. Without the bound, the number of looks would double with each.</summary>
    [Fact]
    public void IsIn_EachListHoldsTheSameTwice_ComesToAnEnd()
    {
        Exception one = new InvalidOperationException("made up");
        for (int i = 0; i < 90; i++)
        {
            one = new AggregateException(one, one);
        }

        bool isSeen = true;
        Thread look = new(() => isSeen = LackOfMemory.IsIn(one)) { IsBackground = true };
        look.Start();
        look.Join(s_longest).ShouldBeTrue("the look has come to an end");
        isSeen.ShouldBeFalse();
    }
}
