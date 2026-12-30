using CsCheck;
using Shouldly;
using Spruit.EventHubs.Storage;
using Xunit;

namespace Spruit.EventHubs.Tests.Storage;

/// <summary>The store for the ETags of a long list.</summary>
public sealed class TextStoreTests
{
    /// <summary>Texts of every length, also those that need a longer length of their own and those that go over the end of a piece.</summary>
    [Fact]
    public void Read_AnyTexts_GivesEachBackAndThenTheNext() =>
        Gen.Frequency(
                (8, Gen.Int[0, 40]),
                (2, Gen.Int[120, 140]),
                (1, Gen.Int[16_380, 16_390]),
                (1, Gen.Int[60_000, 140_000])
            )
            .Array[1, 12]
            .Sample(lengths =>
            {
                TextStore store = new();
                string[] texts =
                [
                    .. lengths.Select((length, number) => string.Create(length, number, static (characters, from) =>
                            {
                                for (int i = 0; i < characters.Length; i++)
                                {
                                    characters[i] = (char)('!' + ((from + i) % 94));
                                }
                            })),
                ];

                long[] places = [.. texts.Select(text => store.Add(text))];

                places.ShouldBeInOrder(SortDirection.Ascending);
                places.Distinct().Count().ShouldBe(places.Length);
                long next = places[0];
                long skipped = places[0];
                foreach (string text in texts)
                {
                    next.ShouldBe(skipped);
                    store.Skip(ref skipped);
                    store.Read(ref next).ShouldBe(text);
                }
                foreach ((long place, string text) in places.Zip(texts))
                {
                    long from = place;
                    store.Read(ref from).ShouldBe(text);
                }
            });

    /// <summary>A length in front takes one, two or three bytes. The second text begins with the last byte of a piece, and its length ends in the next one.</summary>
    [Fact]
    public void Add_TextsAtTheEdgeOfAPiece_StandWhereTheBytesEnd()
    {
        TextStore store = new();
        string[] texts = [new('a', 65_532), new('b', 128), "c", "", "d"];

        long[] places = [.. texts.Select(text => store.Add(text))];

        places.ShouldBe([0, 65_535, 65_665, 65_667, 65_668]);
        places.Select(place => store.Read(ref place)).ShouldBe(texts);
    }

    /// <summary>On both sides of where the length needs one more byte, and where a text fills a piece.</summary>
    [Theory]
    [InlineData(127, 1)]
    [InlineData(128, 2)]
    [InlineData(16_383, 2)]
    [InlineData(16_384, 3)]
    [InlineData(65_535, 3)]
    [InlineData(65_536, 3)]
    [InlineData(2_097_151, 3)]
    [InlineData(2_097_152, 4)]
    public void Add_ALongText_TakesAsManyBytesForItsLengthAsThatNeeds(int length, int inFront)
    {
        TextStore store = new();
        string text = new('a', length);
        long place = store.Add(text);
        long next = store.Add("b");

        next.ShouldBe(inFront + length);
        long skipped = place;
        store.Skip(ref skipped);
        skipped.ShouldBe(next);
        // Not by Shouldly's own comparison: it would write out both.
        string.Equals(store.Read(ref place), text, StringComparison.Ordinal).ShouldBeTrue();
        place.ShouldBe(next);
        store.Read(ref next).ShouldBe("b");
    }

    /// <summary>However long they are, the last digit counts.</summary>
    [Fact]
    public void CompareNumbers_TwoLongOnes_LooksAtEachDigit()
    {
        TextStore store = new();
        string digits = new('1', 70_000);
        long first = store.Add(digits + "1");
        long second = store.Add(digits + "2");

        Math.Sign(store.CompareNumbers(first, store, second)).ShouldBe(-1);
    }

    [Theory]
    [InlineData("9", "9", 0)]
    [InlineData("9", "10", -1)]
    [InlineData("100", "99", 1)]
    [InlineData("12345678901", "12345678902", -1)]
    public void CompareNumbers_TwoTexts_GoesByTheirValue(string one, string other, int expected)
    {
        TextStore store = new();
        long first = store.Add(one);
        long second = store.Add(other);

        Math.Sign(store.CompareNumbers(first, store, second)).ShouldBe(expected);
        Math.Sign(store.CompareNumbers(second, store, first)).ShouldBe(-expected);
    }

    /// <summary>One byte cannot hold it, and an ETag that came back otherwise would name another version.</summary>
    [Fact]
    public void Add_ACharacterOutsideAscii_IsRefused() =>
        Should.Throw<ArgumentException>(() => new TextStore().Add("0x\u00e9"));
}
