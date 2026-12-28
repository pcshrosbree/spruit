using System.Diagnostics.CodeAnalysis;

namespace Spruit.EventHubs;

/// <summary>
/// A Capture file cannot be read, or not to its end. <see cref="Error"/> says why: the file is damaged, or it is sound but goes
/// over a limit, has a schema or a codec that Spruit does not read, or has an event that cannot be used.
/// </summary>
/// <remarks>
/// It never holds an event's contents, or a secret such as a signed URL.
/// </remarks>
public sealed class CaptureFormatException : Exception
{
    private NameInError _name;

    // Private, so that every one of these comes from Spruit and has a kind.
    private CaptureFormatException(CaptureError error, long? offset, FormattableString message)
        : base(FormattableString.Invariant(message))
    {
        Error = error;
        Offset = offset;
    }

    /// <summary>What is wrong.</summary>
    public CaptureError Error { get; }

    /// <summary>
    /// The file: a blob's name, a path, or a URL without the user part, the query and the fragment. Null if it is not known,
    /// for example for bytes in memory. The name is cut at the first <c>?</c> or <c>#</c>. One <c>\\?\</c> that it begins with,
    /// as some Windows paths do, stays and is not looked at. The result is null if nothing else is left, or if what is left contains
    /// a sign of a password or a control character. It is null too if the name has more than 100,000 bytes in UTF-8, and never a shortened
    /// name: <see cref="Message"/> then shows how the name begins.
    /// </summary>
    public string? FileName => _name.Field;

    /// <summary>
    /// Where the fault is, as a position in the file, counted from 0: where the faulty value starts or, for a fault in a record,
    /// where its block starts. For a map block of the header that ends before its size, it is where its entries ended. Null for a
    /// fault that has no place, such as a missing schema. This is not an event's offset in Event Hubs.
    /// </summary>
    public long? Offset { get; private set; }

    /// <summary>For a fault in a record, which one of its block it is, counted from 0. Otherwise null.</summary>
    public long? Record { get; private set; }

    /// <summary>
    /// For a fault in a record, where the faulty value starts in the block's decompressed data, counted from 0. For a map block
    /// of the record that ends before its size, it is where its entries ended. Otherwise null, also for an event that cannot be
    /// used.
    /// </summary>
    public long? DataOffset { get; private set; }

    /// <summary>For <see cref="CaptureError.LimitExceeded"/>, which limit. Otherwise null.</summary>
    public CaptureLimitName? Limit { get; private init; }

    /// <summary>For <see cref="CaptureError.LimitExceeded"/>, the limit's value. Otherwise null.</summary>
    public long? LimitValue { get; private init; }

    /// <summary>For an event that cannot be used, its sequence number. Otherwise null.</summary>
    public long? SequenceNumber { get; private init; }

    /// <summary>
    /// The sequence number of the last event that came out before the fault, or null if none did. The program has had that event
    /// and the ones before it, and no other.
    /// </summary>
    public long? LastSequenceNumber { get; private set; }

    /// <summary>
    /// The sequence number at which a new read can start, or null if the reader found none (ITEM-22). It is behind the file that
    /// cannot be used, or that of the file's own first event, if the numbers begin again there.
    /// </summary>
    internal long? NewStart { get; set; }

    /// <summary>
    /// What is wrong and where, in English, for a person to read. The numbers have the same form in every culture. Of a long name, it shows
    /// at most the first 1,024 bytes, and <c>...</c> behind them.
    /// </summary>
    public override string Message
    {
        get
        {
            string message = Record is null
                ? base.Message
                : FormattableString.Invariant($"Record {Record} of the block at byte {Offset}: {base.Message}");
            if (LastSequenceNumber is not null)
            {
                message += FormattableString.Invariant(
                    $" The last event before it has the sequence number {LastSequenceNumber}."
                );
            }
            return _name.Text is null ? message : $"{_name.Text}: {message}";
        }
    }

    /// <summary>
    /// Says that the fault is in this record of the block that starts at <paramref name="blockOffset"/>. Until then,
    /// <see cref="Offset"/> is a position in the block's data.
    /// </summary>
    internal void SetRecord(long blockOffset, long record)
    {
        DataOffset = Offset;
        Offset = blockOffset;
        Record = record;
    }

    /// <summary>Says which event came out last, if one did.</summary>
    internal void SetLast(long? sequenceNumber) => LastSequenceNumber = sequenceNumber;

    /// <summary>
    /// Says which file it is. <paramref name="name"/> is a blob's name, a path or a URL that the caller has cleared of secrets.
    /// As a second safeguard, what could hold one is left out here too, or the whole name is.
    /// </summary>
    internal void SetFile(string name) => _name = NameInError.Of(name);

    /// <summary>
    /// How Windows begins a path that it takes as it stands. Its <c>?</c> is not the one that begins a URL's query.
    /// </summary>
    private const string WindowsPrefix = @"\\?\";

    /// <summary>
    /// Sets aside one <see cref="WindowsPrefix"/> at the beginning, if there is one, and cuts the rest at its first <c>?</c> or
    /// <c>#</c>. Null if nothing is left of the rest, or if what is left has a sign of a password, or a control character.
    /// Otherwise it is kept, with the prefix. A secret that has no such sign is not found.
    /// </summary>
    internal static string? WithoutSecrets(string name) =>
        LengthWithoutSecrets(name) is int length ? name[..length] : null;

    /// <summary>
    /// The same, as the length of what is kept from the name's beginning. A name from outside can be very long, and this copies nothing.
    /// </summary>
    internal static int? LengthWithoutSecrets(ReadOnlySpan<char> name)
    {
        int start = name.StartsWith(WindowsPrefix, StringComparison.Ordinal) ? WindowsPrefix.Length : 0;
        ReadOnlySpan<char> rest = name[start..];
        int end = rest.IndexOfAny('?', '#');
        if (end >= 0)
        {
            rest = rest[..end];
        }
        return rest.IsEmpty || rest.Contains('@') || HasTextAfterColon(rest) || HasControl(rest)
            ? null
            : start + rest.Length;
    }

    /// <summary>
    /// Whether a colon is followed by anything but the digits 0 to 9 before the next slash, the next backslash or the end. So
    /// a scheme, a port and a drive's letter pass, and a password does not, unless it is a number.
    /// </summary>
    private static bool HasTextAfterColon(ReadOnlySpan<char> text)
    {
        for (int colon; (colon = text.IndexOf(':')) >= 0; )
        {
            text = text[(colon + 1)..].TrimStart("0123456789");
            if (!text.IsEmpty && text[0] is not ('/' or '\\'))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether the text could break a line of a log, or hide part of it.</summary>
    private static bool HasControl(ReadOnlySpan<char> text)
    {
        foreach (char character in text)
        {
            if (char.IsControl(character))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Throws the exception. It is made here and not by the callers, which keeps their own code small and fast.
    /// The values in <paramref name="message"/> are written in the invariant culture.
    /// </summary>
    /// <exception cref="CaptureFormatException">Always.</exception>
    [DoesNotReturn]
    internal static void Throw(CaptureError error, long? offset, FormattableString message) =>
        throw new CaptureFormatException(error, offset, message);

    /// <summary>
    /// Throws the exception for a limit. <paramref name="what"/> is what goes over it, and <paramref name="offset"/> is where
    /// that starts, not where the count goes over.
    /// </summary>
    /// <exception cref="CaptureFormatException">Always.</exception>
    [DoesNotReturn]
    internal static void ThrowLimit(CaptureLimitName limit, long value, long offset, string what) =>
        throw new CaptureFormatException(
            CaptureError.LimitExceeded,
            offset,
            $"{what} at byte {offset} goes over the limit {limit} of {value}."
        )
        {
            Limit = limit,
            LimitValue = value,
        };

    /// <summary>The exception for an event that cannot be used, in a block that was decoded.</summary>
    /// <param name="error">What is wrong with it.</param>
    /// <param name="block">Where the block starts in the file.</param>
    /// <param name="place">The event's place in the block, from 0.</param>
    /// <param name="sequenceNumber">Its sequence number.</param>
    /// <param name="last">The sequence number of the last event that came out.</param>
    internal static CaptureFormatException OfEvent(
        CaptureError error,
        long block,
        long place,
        long sequenceNumber,
        long? last
    )
    {
        string what = error switch
        {
            CaptureError.SequenceNumberNotRising => "does not come after the one before it",
            CaptureError.EnqueuedTimeUnusable => "has no usable enqueued time",
            _ => "has no usable offset",
        };
        return new CaptureFormatException(error, block, $"The event with the sequence number {sequenceNumber} {what}.")
        {
            Record = place,
            SequenceNumber = sequenceNumber,
            LastSequenceNumber = last,
        };
    }
}
