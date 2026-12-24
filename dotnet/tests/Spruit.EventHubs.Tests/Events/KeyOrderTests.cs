using CsCheck;
using Shouldly;
using Spruit.EventHubs.Capture;
using Spruit.EventHubs.Events;
using Xunit;

namespace Spruit.EventHubs.Tests.Events;

/// <summary>That any map is put in the order of its keys, and that growing maps don't need an array each.</summary>
public sealed class KeyOrderTests
{
    private static StoredProperty[] Map(IEnumerable<string> keys) =>
        [.. keys.Select(key => new StoredProperty(key, BorrowedValue.Null))];

    [Fact]
    public void Of_AnyKeys_GivesEachEntryOnceInTheirOrder()
    {
        // Short keys of few letters, so that many are there more than once.
        Gen.String[Gen.Char["abÀ"], 0, 3]
            .Array[0, 40]
            .Sample(keys =>
            {
                int[] order = new KeyOrder().Of(Map(keys)).ToArray();

                order.Order().ShouldBe(Enumerable.Range(0, keys.Length));
                order.Select(index => keys[index]).ShouldBe(keys.Order(StringComparer.Ordinal));
            });
    }

    [Fact]
    public void Of_ASmallMapAfterALargeOne_GivesTheSmallOneAlone()
    {
        KeyOrder order = new();
        order.Of(Map(["c", "a", "b"])).ToArray().ShouldBe([1, 2, 0]);

        order.Of(Map(["b", "a"])).ToArray().ShouldBe([1, 0]);
    }

    [Fact]
    public void Of_MapsThatGrowOneByOne_AllocatesLittle()
    {
        const int Most = 2048;
        const int AnArrayEach = Most * Most / 2 * sizeof(int);
        StoredProperty[][] maps =
        [
            .. Enumerable.Range(1, Most).Select(count => Map(Enumerable.Range(0, count).Select(i => $"{i}"))),
        ];
        KeyOrder order = new();
        long before = GC.GetAllocatedBytesForCurrentThread();

        foreach (StoredProperty[] map in maps)
        {
            order.Of(map);
        }

        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.ShouldBeLessThan(AnArrayEach / 20);
    }
}
