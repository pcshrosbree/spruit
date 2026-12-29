using System.Globalization;
using Spruit.EventHubs.Events;
using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Tests.Reading;

/// <summary>
/// A file as a short text, for tests of the rules that go from file to file. <c>1 2 | 4</c> has two blocks, with the events 1 and 2, and with
/// the event 4. Event n comes n seconds after a fixed moment and has an offset of its own.
/// </summary>
/// <remarks>
/// <c>4@4500</c> gives the event another time, in milliseconds after that moment. <c>4-t</c> has no time that can be used, and <c>4-o</c> no
/// offset. <c>4#5</c> has the offset of event 5. Behind the last block, <c>!</c> and a <see cref="FailureKind"/> say what is wrong with the file.
/// </remarks>
/// <param name="Blocks">The events of each block.</param>
/// <param name="Failure">What is wrong behind the last block, or null.</param>
internal sealed record FileSketch(EventFields[][] Blocks, FailureKind? Failure)
{
    /// <summary>The moment from which the times count.</summary>
    public static readonly DateTimeOffset Moment = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static FileSketch Of(string text)
    {
        string[] parts = text.Split('!', StringSplitOptions.TrimEntries);
        FailureKind? failure = parts.Length > 1 ? Enum.Parse<FailureKind>(parts[1]) : null;
        // Without a block, there is an end or a failure at once.
        EventFields[][] blocks =
            parts[0].Length == 0
                ? []
                :
                [
                    .. parts[0]
                        .Split('|')
                        .Select(block =>
                            (EventFields[])[.. block.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(EventOf)]
                        ),
                ];
        return new FileSketch(blocks, failure);
    }

    /// <summary>The offset that the event with this number has, if nothing else is said.</summary>
    public static string OffsetOf(string number) => $"offset of {number}";

    private static EventFields EventOf(string given)
    {
        string[] offset = given.Split('#');
        string text = offset[0];
        string[] parts = text.Split('-', 2);
        string[] place = (text[0] == '-' ? text : parts[0]).Split('@');
        string lacks = text[0] == '-' || parts.Length == 1 ? "" : parts[1];
        long number = long.Parse(place[0], CultureInfo.InvariantCulture);
        // The least and the greatest number have no time of their own in a year that counts.
        long milliseconds =
            place.Length > 1 ? long.Parse(place[1], CultureInfo.InvariantCulture) : number % 1_000_000 * 1000;
        return new EventFields(
            number,
            lacks is "t" ? null : Moment.AddMilliseconds(milliseconds),
            lacks is "o" ? "" : OffsetOf(offset.Length > 1 ? offset[1] : place[0])
        );
    }

    /// <summary>The same as a file in a list, with the bytes that <see cref="SmallFile"/> makes.</summary>
    /// <param name="index">Its place in the list, which its name has.</param>
    public ListedFile InAList(int index)
    {
        SmallFault? fault = Failure switch
        {
            null => null,
            FailureKind.Damaged => SmallFault.BadSyncMarker,
            FailureKind.SomebodyHasToAct => SmallFault.LimitExceeded,
            FailureKind.CannotBeUsed => SmallFault.UnsupportedCodec,
            FailureKind.ChangedOrGone => SmallFault.FileGone,
            FailureKind.InArchiveTier => SmallFault.FileInArchiveTier,
            _ => throw new InvalidOperationException($"No file in memory has the failure {Failure}."),
        };
        SmallEvent[][] blocks = [.. Blocks.Select(block => (SmallEvent[])[.. block.Select(EventIn)])];
        return new SmallFile(blocks, fault).At(index);
    }

    private static SmallEvent EventIn(EventFields one) =>
        new(one.Number, one.Time?.ToUnixTimeMilliseconds(), one.Offset.Length == 0 ? null : one.Offset);
}
