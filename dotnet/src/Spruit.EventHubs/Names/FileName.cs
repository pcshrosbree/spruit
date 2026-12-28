using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Names;

/// <summary>
/// The name of a file of a partition, with what tells it from the names of the partition's other files, and gives its place in their order
/// (ITEM-23). With the format, the time and the number are the whole name: <see cref="PartitionNames.NameOf"/>.
/// </summary>
/// <param name="Time">The date and time in it as one number, from the year down to the second, with two digits for each field behind the year.</param>
/// <param name="Name">The whole name.</param>
/// <param name="NumberStart">Where the number of a further file of that second begins, behind the <c>_</c>.</param>
/// <param name="NumberDigits">How many digits it has. Zero if there is none.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct FileName(long Time, string Name, int NumberStart, int NumberDigits)
{
    /// <summary>The digits of the number. It has no upper limit and no leading zero. Empty if there is none.</summary>
    public ReadOnlySpan<char> Number => Name.AsSpan(NumberStart, NumberDigits);
}
