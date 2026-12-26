namespace Spruit.EventHubs.Names;

/// <summary>One character, or a kind of character that a name can have at a place. All are ASCII but a single one from a format.</summary>
internal readonly record struct Characters
{
    private readonly Kind _kind;

    /// <summary>For <see cref="Kind.One"/>.</summary>
    private readonly char _one;

    private Characters(Kind kind, char one = default)
    {
        _kind = kind;
        _one = one;
    }

    private enum Kind
    {
        One,
        Digit,
        DigitFrom1,
        HubEnd,
        Hub,
    }

    /// <summary>0 to 9.</summary>
    public static Characters Digit { get; } = new(Kind.Digit);

    /// <summary>1 to 9.</summary>
    public static Characters DigitFrom1 { get; } = new(Kind.DigitFrom1);

    /// <summary>What a hub's name can begin and end with: a letter or a digit.</summary>
    public static Characters HubEnd { get; } = new(Kind.HubEnd);

    /// <summary>What a hub's name can have in the middle: also a period, a hyphen or an underscore.</summary>
    public static Characters Hub { get; } = new(Kind.Hub);

    /// <summary>This character alone.</summary>
    public static Characters Of(char one) => new(Kind.One, one);

    /// <summary>Whether this one is among them.</summary>
    public bool Contains(char character) =>
        _kind switch
        {
            Kind.One => character == _one,
            Kind.Digit => char.IsAsciiDigit(character),
            Kind.DigitFrom1 => character is >= '1' and <= '9',
            Kind.HubEnd => char.IsAsciiLetterOrDigit(character),
            _ => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-',
        };

    /// <summary>Whether a character is among both.</summary>
    public bool Meets(Characters other) =>
        (_kind, other._kind) switch
        {
            (Kind.One, _) => other.Contains(_one),
            (_, Kind.One) => Contains(other._one),
            // Each kind has the digits from 1 on.
            _ => true,
        };
}
