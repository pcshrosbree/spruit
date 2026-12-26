namespace Spruit.EventHubs.Names;

/// <summary>What a name in a listing is for a partition.</summary>
internal enum NameKind
{
    /// <summary>That of a file of the partition.</summary>
    File,

    /// <summary>It almost fits, so the reader passes it over and warns.</summary>
    AlmostFits,

    /// <summary>Any other name, which is passed over without a word.</summary>
    Other,
}

/// <summary>Tells the names of one partition's files from all others (ITEM-23). It opens no file.</summary>
/// <remarks>A name comes from storage, so it can be anything.</remarks>
internal sealed class PartitionNames
{
    private const string Extension = ".avro";

    private readonly NameFormat _format;
    private readonly string _partition;

    /// <summary>The names of all partitions of this hub.</summary>
    private readonly NameMachine _hubs;

    /// <summary>The names of this partition if a number stood behind the second.</summary>
    private readonly NameMachine _behindSecond;

    /// <summary>The names of all sources of the namespace.</summary>
    private readonly NameMachine _any;

    /// <summary>For the names of one partition.</summary>
    /// <param name="format">The format of the hub's names.</param>
    /// <param name="partition">The partition's number, without a leading zero.</param>
    public PartitionNames(NameFormat format, string partition)
    {
        _format = format;
        _partition = partition;
        _hubs = new NameMachine(format, format.Hub, partition: null, BehindSecond.Nothing, endsWithNumber: true);
        _behindSecond = new NameMachine(format, format.Hub, partition, BehindSecond.Digits, endsWithNumber: true);
        _any = new NameMachine(format, hub: null, partition: null, BehindSecond.Nothing, endsWithNumber: true);
    }

    /// <summary>Says what this name is, and where the file comes in the order if it is one of the partition's.</summary>
    public NameKind Judge(string name, out FileName? file)
    {
        file = null;
        bool begins = BeginsWithFormat(name, out int end, out long time);
        bool hasExtension = name.EndsWith(Extension, StringComparison.Ordinal);
        if (hasExtension)
        {
            ReadOnlySpan<char> rest = name.AsSpan(0, name.Length - Extension.Length);
            if (begins && end <= rest.Length && IsNumberOrNothing(rest[end..]))
            {
                file = new FileName(name, time, end, rest.Length - end);
                return NameKind.File;
            }
            if (_hubs.Fits(rest))
            {
                return NameKind.Other;
            }
            if (_behindSecond.Fits(rest))
            {
                return NameKind.AlmostFits;
            }
            if (_any.Fits(rest))
            {
                return NameKind.Other;
            }
        }
        return begins && !CanGoOn(name.AsSpan(end)) ? NameKind.AlmostFits : NameKind.Other;
    }

    /// <summary>
    /// Whether the name begins with the format, filled in for this partition. All such beginnings are equally long:
    /// <paramref name="end"/>. <paramref name="time"/> is the date and time as one number, from the year down to the second.
    /// </summary>
    private bool BeginsWithFormat(string name, out int end, out long time)
    {
        end = 0;
        time = 0;
        Span<int> times = stackalloc int[(int)NameField.Second + 1];
        foreach (NamePart part in _format.Parts)
        {
            string? text = part.Field switch
            {
                null => part.Text,
                NameField.Namespace => _format.Namespace,
                NameField.EventHub => _format.Hub,
                NameField.PartitionId => _partition,
                _ => null,
            };
            ReadOnlySpan<char> rest = name.AsSpan(end);
            if (text is not null)
            {
                if (!rest.StartsWith(text, StringComparison.Ordinal))
                {
                    return false;
                }
                end += text.Length;
            }
            else if (part.Field is NameField field)
            {
                int digits = NameFormat.DigitsOf(field);
                if (rest.Length < digits || rest[..digits].ContainsAnyExceptInRange('0', '9'))
                {
                    return false;
                }
                int value = 0;
                foreach (char digit in rest[..digits])
                {
                    value = (value * 10) + (digit - '0');
                }
                times[(int)field] = value;
                end += digits;
            }
        }
        for (NameField field = NameField.Year; field <= NameField.Second; field++)
        {
            // Two digits for each field behind the year.
            time = (time * 100) + times[(int)field];
        }
        return true;
    }

    /// <summary>Whether a further file of one second ends so: with <c>_</c> and a number from 1 on, without a leading zero.</summary>
    private static bool IsNumberOrNothing(ReadOnlySpan<char> ending) =>
        ending.IsEmpty
        || (
            ending.Length >= 2
            && ending[0] == '_'
            && ending[1] != '0'
            && !ending[1..].ContainsAnyExceptInRange('0', '9')
        );

    /// <summary>
    /// Whether a name that goes on like this behind the format can be another source's, because the last field goes on. A format
    /// that ends with the hub is refused.
    /// </summary>
    private bool CanGoOn(ReadOnlySpan<char> rest) =>
        !rest.IsEmpty
        && _format.Last switch
        {
            NameField.Namespace => char.IsAsciiLetterOrDigit(rest[0]) || rest[0] == '-',
            // No number begins with 0 and goes on.
            NameField.PartitionId => _partition is not "0" && char.IsAsciiDigit(rest[0]),
            _ => false,
        };
}
