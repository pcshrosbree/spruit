using System.Buffers;

namespace Spruit.EventHubs.Names;

/// <summary>A field of a name format.</summary>
internal enum NameField
{
    /// <summary>The namespace's name.</summary>
    Namespace,

    /// <summary>The hub's name.</summary>
    EventHub,

    /// <summary>The partition's number.</summary>
    PartitionId,

    /// <summary>Four digits.</summary>
    Year,

    /// <summary>Two digits, as for each field that follows.</summary>
    Month,

    /// <summary>The day of the month.</summary>
    Day,

    /// <summary>The hour.</summary>
    Hour,

    /// <summary>The minute.</summary>
    Minute,

    /// <summary>The second.</summary>
    Second,
}

/// <summary>Why a name format is refused.</summary>
internal enum NameFormatFault
{
    /// <summary>It has one of the characters that shared access signatures and connection strings need.</summary>
    ForbiddenCharacter,

    /// <summary>It has a control character, such as a line break.</summary>
    ControlCharacter,

    /// <summary>It has a brace outside its fields.</summary>
    StrayBrace,

    /// <summary>One of the nine fields is missing.</summary>
    MissingField,

    /// <summary>A field stands in it more than once.</summary>
    RepeatedField,

    /// <summary>A part before a slash is only <c>.</c> or <c>..</c>. An address with such a name means another file.</summary>
    DotsAlone,

    /// <summary>A file of this hub could have the name of a file of another partition, or of another hub in the namespace.</summary>
    SharedName,
}

/// <summary>A part of a format.</summary>
/// <param name="Field">The field, or null for text that stands in every name.</param>
/// <param name="Text">That text. Empty for a field.</param>
internal readonly record struct NamePart(NameField? Field, string Text);

/// <summary>
/// The format of the names that Capture gives the files of a hub, for one hub (ITEM-23). It is one by which no other source of the
/// namespace can have a file with the name of one of this hub's.
/// </summary>
internal sealed class NameFormat
{
    /// <summary>Capture's own.</summary>
    public const string Default = "{Namespace}/{EventHub}/{PartitionId}/{Year}/{Month}/{Day}/{Hour}/{Minute}/{Second}";

    /// <summary>Decision 0059.</summary>
    private static readonly SearchValues<char> s_forbidden = SearchValues.Create("?&;%");

    private static readonly NameField[] s_fields = Enum.GetValues<NameField>();

    private NameFormat(List<NamePart> parts, string namespaceName, string hub)
    {
        Parts = parts;
        Namespace = namespaceName;
        Hub = hub;
    }

    /// <summary>The parts, in their order.</summary>
    public List<NamePart> Parts { get; }

    /// <summary>The namespace's name.</summary>
    public string Namespace { get; }

    /// <summary>The hub's name.</summary>
    public string Hub { get; }

    /// <summary>The last field, or null if text comes last.</summary>
    public NameField? Last => Parts[^1].Field;

    /// <summary>The format for this hub, or null if it is refused, with the reason in <paramref name="fault"/>.</summary>
    /// <param name="format">Azure's own text for it.</param>
    /// <param name="namespaceName">The namespace's name, which is not checked here.</param>
    /// <param name="hub">The hub's name, which is one that Event Hubs allows.</param>
    /// <param name="fault">Why it is refused.</param>
    public static NameFormat? Create(string format, string namespaceName, string hub, out NameFormatFault? fault)
    {
        List<NamePart> parts = PartsOf(format);
        fault = format.Any(char.IsControl)
            ? NameFormatFault.ControlCharacter
            : FaultOf(parts) ?? (HasDotsAlone(format) ? NameFormatFault.DotsAlone : null);
        if (fault is not null)
        {
            return null;
        }
        NameFormat made = new(parts, namespaceName, hub);
        if (made.CanShareNames())
        {
            fault = NameFormatFault.SharedName;
            return null;
        }
        return made;
    }

    /// <summary>How many digits a field of the date and time has.</summary>
    public static int DigitsOf(NameField time) => time is NameField.Year ? 4 : 2;

    private static List<NamePart> PartsOf(string format)
    {
        List<NamePart> parts = [];
        int textStart = 0;
        int place = 0;
        while (place < format.Length)
        {
            if (FieldAt(format, place) is not NameField field)
            {
                place++;
                continue;
            }
            if (place > textStart)
            {
                parts.Add(new NamePart(null, format[textStart..place]));
            }
            parts.Add(new NamePart(field, string.Empty));
            place += $"{field}".Length + 2;
            textStart = place;
        }
        if (textStart < format.Length)
        {
            parts.Add(new NamePart(null, format[textStart..]));
        }
        return parts;
    }

    private static NameField? FieldAt(string format, int place)
    {
        foreach (NameField field in s_fields)
        {
            if (string.CompareOrdinal(format, place, $"{{{field}}}", 0, $"{field}".Length + 2) == 0)
            {
                return field;
            }
        }
        return null;
    }

    private static NameFormatFault? FaultOf(List<NamePart> parts)
    {
        if (parts.Exists(part => part.Text.AsSpan().ContainsAny(s_forbidden)))
        {
            return NameFormatFault.ForbiddenCharacter;
        }
        if (parts.Exists(part => part.Text.AsSpan().ContainsAny('{', '}')))
        {
            return NameFormatFault.StrayBrace;
        }
        if (Array.Exists(s_fields, field => !parts.Exists(part => part.Field == field)))
        {
            return NameFormatFault.MissingField;
        }
        return Array.Exists(s_fields, field => parts.FindAll(part => part.Field == field).Count > 1)
            ? NameFormatFault.RepeatedField
            : null;
    }

    /// <summary>Whether a part before a slash is only one or two dots. Behind the last slash they do no harm, since <c>.avro</c> follows.</summary>
    private static bool HasDotsAlone(ReadOnlySpan<char> format)
    {
        while (format.IndexOf('/') is >= 0 and int slash)
        {
            if (format[..slash] is "." or "..")
            {
                return true;
            }
            format = format[(slash + 1)..];
        }
        return false;
    }

    /// <summary>
    /// Whether a file of this hub can have the name of one of another source. The number of a further file of one second stands before
    /// <c>.avro</c>. In case it stands behind the second in a format in which nobody has seen one, two more kinds of name count. If the
    /// format ends with the second, both places are the same, and these find nothing new.
    /// </summary>
    private bool CanShareNames()
    {
        NameMachine mine = new(this, Hub, partition: null, BehindSecond.Nothing, endsWithNumber: true);
        NameMachine any = new(this, hub: null, partition: null, BehindSecond.Nothing, endsWithNumber: true);
        if (NameMachine.CanShare(mine, any, areApart: false, hubsOnly: false))
        {
            return true;
        }
        NameMachine mineAlone = new(this, Hub, partition: null, BehindSecond.Nothing, endsWithNumber: false);
        NameMachine anyBehind = new(this, hub: null, partition: null, BehindSecond.Number, endsWithNumber: false);
        // A name without a number is never one of the same source with a number, which is longer.
        return NameMachine.CanShare(mineAlone, anyBehind, areApart: true, hubsOnly: false)
            || NameMachine.CanShare(mine, anyBehind, areApart: false, hubsOnly: true);
    }
}
