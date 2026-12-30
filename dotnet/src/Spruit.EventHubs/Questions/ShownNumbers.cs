using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Questions;

/// <summary>
/// What a hub's answers have shown so far, whichever of them counted for its own question (decision 0163). An answer can lag behind, but what it has named was there. Within one
/// history, neither number goes back.
/// </summary>
/// <param name="Newest">The greatest number that one has named as the newest. Null if none has named an event.</param>
/// <param name="Oldest">The greatest number that one has named as the oldest.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ShownNumbers(long? Newest, long Oldest)
{
    /// <summary>The same with one more answer. One without an event changes nothing.</summary>
    public ShownNumbers With(PartitionRange? range) =>
        range is null
            ? this
            : new ShownNumbers(
                Math.Max(Newest ?? range.NewestNumber, range.NewestNumber),
                Math.Max(Oldest, range.OldestNumber)
            );
}
