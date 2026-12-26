namespace Spruit.EventHubs.Names;

/// <summary>The name of a file of a partition, with its place in the order of the partition's files (ITEM-23).</summary>
/// <param name="name">The whole name.</param>
/// <param name="time">The date and time in it as one number, from the year down to the second.</param>
/// <param name="endingStart">Where the <c>_</c> of a further file of that second stands.</param>
/// <param name="endingLength">How long that ending is, with the <c>_</c>. Zero if there is none.</param>
internal sealed class FileName(string name, long time, int endingStart, int endingLength)
{
    private readonly long _time = time;
    private readonly int _endingStart = endingStart;
    private readonly int _endingLength = endingLength;

    /// <summary>The whole name.</summary>
    public string Name { get; } = name;

    /// <summary>
    /// Which file comes first: by the date and time, and within a second by the number, where a file without one is the first. The
    /// number has no upper limit. It has no leading zero, so a longer one is greater.
    /// </summary>
    public static int Compare(FileName one, FileName other)
    {
        int order = one._time.CompareTo(other._time);
        order = order != 0 ? order : one._endingLength.CompareTo(other._endingLength);
        return order != 0
            ? order
            : string.CompareOrdinal(one.Name, one._endingStart, other.Name, other._endingStart, one._endingLength);
    }
}
