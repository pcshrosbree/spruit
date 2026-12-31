using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Live;

/// <summary>What kind of place a receiver begins at.</summary>
internal enum HubPlaceKind
{
    /// <summary>The oldest event that the hub still holds, or the next one that comes if it holds none.</summary>
    Beginning,

    /// <summary>The event with a sequence number.</summary>
    AtNumber,

    /// <summary>Behind the event with a sequence number.</summary>
    AfterNumber,

    /// <summary>The event with an offset, or what the hub gives in its place.</summary>
    AtOffset,

    /// <summary>Behind the event with an offset.</summary>
    AfterOffset,

    /// <summary>Behind a time. The hub can leave out an event that was enqueued at exactly that time.</summary>
    AfterTime,
}

/// <summary>Where in a partition a receiver begins.</summary>
/// <remarks>
/// "Behind the newest event" is no such place. A second opening there would begin later than the first one, and the events between the two
/// would be passed over without a word. Whoever wants to begin there asks the hub first which event is its newest, and names that one.
/// </remarks>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct HubPlace
{
    private HubPlace(HubPlaceKind kind, long number = 0, string? offset = null, DateTimeOffset time = default)
    {
        Kind = kind;
        Number = number;
        Offset = offset;
        Time = time;
    }

    /// <summary>The oldest event that the hub still holds, or the next one that comes if it holds none.</summary>
    public static HubPlace Beginning => new(HubPlaceKind.Beginning);

    /// <summary>What kind of place it is, which says which of the values below counts.</summary>
    public HubPlaceKind Kind { get; }

    /// <summary>The sequence number. Before the first event of all it is -1.</summary>
    public long Number { get; }

    /// <summary>The offset, as the hub gave it.</summary>
    public string? Offset { get; }

    /// <summary>The time.</summary>
    public DateTimeOffset Time { get; }

    /// <summary>The event with this number. If it has gone, the hub begins with the next one it holds, and does not say so.</summary>
    public static HubPlace At(long number) => new(HubPlaceKind.AtNumber, number);

    /// <summary>Behind the event with this number, or with -1 before the first event of all.</summary>
    public static HubPlace After(long number) => new(HubPlaceKind.AfterNumber, number);

    /// <summary>
    /// The event with this offset. If the hub has none, it either refuses the place or begins with a later event and does not say so. So the
    /// reader compares the first event's offset with this one.
    /// </summary>
    public static HubPlace At(string offset) => new(HubPlaceKind.AtOffset, offset: offset);

    /// <summary>Behind the event with this offset.</summary>
    public static HubPlace After(string offset) => new(HubPlaceKind.AfterOffset, offset: offset);

    /// <summary>Whether it is the same place as <see cref="At(long)"/> with this number, whatever the hub still holds.</summary>
    public bool IsAt(long number) =>
        Kind switch
        {
            HubPlaceKind.AtNumber => Number == number,
            HubPlaceKind.AfterNumber => Number == number - 1,
            HubPlaceKind.Beginning => number == 0,
            _ => false,
        };

    /// <summary>Behind this time. The hub knows whole milliseconds, so a finer time counts as the millisecond that it lies in.</summary>
    public static HubPlace After(DateTimeOffset time) => new(HubPlaceKind.AfterTime, time: time);
}
