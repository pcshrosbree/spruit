namespace Spruit.EventHubs.Reading;

/// <summary>
/// Why a read of a partition's files ended, if no file is at fault for what its bytes hold: a file cannot be had, the offset
/// at which the read is to start was not found, or the files disagree with a checkpoint.
/// </summary>
internal sealed record FilesFailure
{
    /// <summary>Of so many files that could not be read, the error has the names (decision 0112). It counts all of them.</summary>
    public const int MostUnreadFiles = 100;

    private FilesFailure() { }

    /// <summary>Why a file's bytes cannot be had. Null for the other two reasons.</summary>
    public Unavailable? Why { get; private init; }

    /// <summary>The file, if it cannot be had. Null too if the name could hold a secret, or is too long.</summary>
    public string? FileName { get; private init; }

    /// <summary>
    /// The name for the error's text: of the file that cannot be had, or of the first one that could not be read to its end. It is cut if it
    /// is long, and null if it could hold a secret.
    /// </summary>
    public string? ShownName { get; private init; }

    /// <summary>The sequence number of the last event that the read has given, or null if there is none.</summary>
    public long? LastSequenceNumber { get; private init; }

    /// <summary>
    /// The sequence number at which a new read can start behind the file, or null if the reader found none (ITEM-22).
    /// </summary>
    public long? NewStart { get; init; }

    /// <summary>
    /// If the offset was not found, the first files that could not be read to their end, in their order. The event can be in any of them. A
    /// place is null if that name could hold a secret, or is too long.
    /// </summary>
    public IReadOnlyList<string?> UnreadFiles { get; private init; } = [];

    /// <summary>How many files could not be read to their end. There can be more than <see cref="UnreadFiles"/> names.</summary>
    public int UnreadCount { get; private init; }

    /// <summary>
    /// If the offset was not found together with the number of the start, the number of the first event that has this offset and another
    /// number. Null if the read has met none (decision 0119).
    /// </summary>
    public long? OtherNumber { get; private init; }

    /// <summary>
    /// If the files disagree with a checkpoint, its event and theirs (ITEM-18, "A mismatch" and "Another history").
    /// </summary>
    public Mismatch? Mismatch { get; private init; }

    /// <summary>For a checkpoint with which the files disagree.</summary>
    public static FilesFailure Of(Mismatch mismatch) => new() { Mismatch = mismatch };

    /// <summary>For a file that cannot be had. As a second safeguard, its name is made safe.</summary>
    public static FilesFailure OfFile(string name, Unavailable why, long? last)
    {
        NameInError kept = NameInError.Of(name);
        return new()
        {
            Why = why,
            FileName = kept.Field,
            ShownName = kept.Text,
            LastSequenceNumber = last,
        };
    }

    /// <summary>For an offset that was not found.</summary>
    /// <param name="search">What it has met.</param>
    /// <param name="nameOf">The name of the file at a place of the list.</param>
    public static FilesFailure OffsetNotFound(OffsetSearch search, Func<int, string> nameOf)
    {
        List<string> names = new(search.Unread.Length);
        foreach (int place in search.Unread)
        {
            names.Add(nameOf(place));
        }
        return OffsetNotFound(names, search.UnreadCount, search.OtherNumber);
    }

    /// <summary>For an offset that was not found. The names are made safe too.</summary>
    /// <param name="first">The first files that could not be read to their end, no more than <see cref="MostUnreadFiles"/>.</param>
    /// <param name="count">How many there were in all.</param>
    /// <param name="otherNumber">The number of the first event that has the offset and not the number of the start.</param>
    public static FilesFailure OffsetNotFound(IReadOnlyList<string> first, int count, long? otherNumber)
    {
        List<NameInError> kept = [.. first.Select(NameInError.Of)];
        return new()
        {
            UnreadFiles = [.. kept.Select(name => name.Field)],
            UnreadCount = count,
            OtherNumber = otherNumber,
            ShownName = kept.FirstOrDefault().Text,
        };
    }
}
