using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Questions;

/// <summary>
/// What a hub's answers have shown so far, whichever of them counted for its own question (decision 0163). An answer can lag behind, but what it has named was there. Within one
/// history, neither number goes back.
/// </summary>
/// <param name="Newest">The greatest number that one has named as the newest. Null if none has named an event.</param>
/// <param name="Oldest">The greatest number that one has named as the oldest.</param>
/// <param name="Start">The number at which the read starts. Null if it starts at none.</param>
/// <param name="FromStart">
/// The least number of an event of the read that was there, by an answer or by <see cref="WithReturned"/>. At a start at a number, an answer shows one from there on, as the oldest or as the newest
/// (decision 0164). At a start at a time, it shows its newest event, if that is from this time or later: it doesn't say when its oldest one came (decision 0165). Null if there is none.
/// </param>
/// <param name="Since">The time at which the read starts. Null if it starts at none.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ShownNumbers(
    long? Newest,
    long Oldest,
    long? Start = null,
    long? FromStart = null,
    DateTimeOffset? Since = null
)
{
    /// <summary>The same with one more answer. One without an event changes nothing.</summary>
    public ShownNumbers With(PartitionRange? range) =>
        range is null
            ? this
            : new ShownNumbers(
                Math.Max(Newest ?? range.NewestNumber, range.NewestNumber),
                Math.Max(Oldest, range.OldestNumber),
                Start,
                Lower(
                    FromStart,
                    range.OldestNumber >= Start ? range.OldestNumber
                        : range.NewestNumber >= Start || range.NewestTime >= Since ? range.NewestNumber
                        : null
                ),
                Since
            );

    /// <summary>The same with an event of the read that the hub has returned, and that the program didn't get. It was there, as if an answer had named it (decision 0188).</summary>
    public ShownNumbers WithReturned(long number) => this with { FromStart = Lower(FromStart, number) };

    /// <summary>What these answers and those have shown together. Both are of the same read.</summary>
    public ShownNumbers With(ShownNumbers others) =>
        new(
            others.Newest is { } newest ? Math.Max(Newest ?? newest, newest) : Newest,
            Math.Max(Oldest, others.Oldest),
            Start,
            Lower(FromStart, others.FromStart),
            Since
        );

    private static long? Lower(long? one, long? other) => one is { } known ? Math.Min(known, other ?? known) : other;
}
