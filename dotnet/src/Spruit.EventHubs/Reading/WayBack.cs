using Spruit.EventHubs.Events;

namespace Spruit.EventHubs.Reading;

/// <summary>Where a live read goes on once the hub no longer has its last event.</summary>
internal enum WayBackStep
{
    /// <summary>In the hub, behind the gap item that its reader has given.</summary>
    StayLive,

    /// <summary>The same, and the files hold an event that the hub still has to come to.</summary>
    StayLiveAndRemember,

    /// <summary>In the files.</summary>
    ToFiles,

    /// <summary>Nowhere: the files have another event under the number of the last one, or one with a lower number that is much later. Then the numbers have begun again (decision 0186).</summary>
    AnotherEvent,

    /// <summary>Nowhere: files and hub have two events under one number, and the offset of the files' one can't be used. So no mismatch can name it, and the files' error for it ends the read (decision 0186).</summary>
    ErrorOfFiles,

    /// <summary>Nowhere: files and hub have two events under one number, or the hub's one has the lower number and is much later. So the two may be of two hubs (decision 0186).</summary>
    HistoriesDiffer,
}

/// <summary>
/// The rules for a live read that has lost its place (ITEM-18, "A lost place"). They compare what the files and the hub hold behind the last event. They ask nobody and have no clock.
/// </summary>
internal static class WayBack
{
    /// <summary>Says where the read goes on.</summary>
    /// <param name="last">The last event that the program has had.</param>
    /// <param name="number">The number of the first event that the hub gives in its place. Null if it is not known.</param>
    /// <param name="inHub">That event. Null also if its time can't be used.</param>
    /// <param name="end">How the search for the last event in the files has ended.</param>
    /// <param name="behind">If the files hold the last event: the one behind it. Null if there is none yet, or if it can't be read.</param>
    /// <param name="canFollow">The hub's event can be used, its offset too. So the hub can carry the read on.</param>
    public static WayBackStep Choose(
        EventPosition last,
        long? number,
        EventPosition? inHub,
        in CheckpointEnd end,
        EventPosition? behind,
        bool canFollow
    )
    {
        switch (end.Step)
        {
            case CheckpointStep.AtCheckpoint:
                // If the files went on, they would go past the hub's event, and the hub has that one in hand. But one that is much later can be of a hub that was made again, and one that can't be used ends the read. Then
                // the files go on, and say so if they go past it.
                return
                    canFollow
                    && inHub is { } live
                    && behind is { } following
                    && following.SequenceNumber > live.SequenceNumber
                    && !IsOlder(following, live)
                    ? WayBackStep.StayLiveAndRemember
                    : WayBackStep.ToFiles;
            case CheckpointStep.Mismatch or CheckpointStep.OtherHistory:
                return WayBackStep.AnotherEvent;
            case CheckpointStep.AtLaterEvent when end.SoundNext is { } next:
                return ChooseEarlier(last, number, inHub, next.Position);
            case CheckpointStep.AtLaterEvent
            or CheckpointStep.Failed when end.Next?.Position is { } next && !(next.SequenceNumber < number):
                // Its offset can't be used, or a file in front of it can't be read. So the files can't go on with it, but the hub mustn't go past it without a sign.
                WayBackStep step =
                    number is null && !IsOlder(next, last)
                        ? WayBackStep.StayLiveAndRemember
                        : ChooseEarlier(last, number, inHub, next);
                // A mismatch needs all three fields.
                return step is not WayBackStep.HistoriesDiffer || end.SoundNext is not null ? step
                    : next.SequenceNumber == number ? WayBackStep.ErrorOfFiles
                    : WayBackStep.StayLiveAndRemember;
            default:
                return WayBackStep.StayLive;
        }
    }

    /// <summary>
    /// Whether an event with a higher number than another one is so much earlier that it is of another history (decision 0177). The same ten seconds count the other way round (decision 0097).
    /// </summary>
    public static bool IsOlder(EventPosition higher, EventPosition lower) =>
        lower.EnqueuedTime.UtcTicks - higher.EnqueuedTime.UtcTicks > Mismatch.AnotherHistory;

    /// <summary>
    /// Whether the hub's event shows another history than the files' one: it has a lower number, and is more than ten seconds later (decision 0162). Then the hub was probably made again under the same name.
    /// </summary>
    public static bool IsOfAnotherHistory(EventPosition inHub, EventPosition inFiles) =>
        inHub.SequenceNumber < inFiles.SequenceNumber && IsOlder(inFiles, inHub);

    /// <summary>Neither the files nor the hub hold the last event, and the files have a later one.</summary>
    private static WayBackStep ChooseEarlier(
        EventPosition last,
        long? number,
        EventPosition? inHub,
        EventPosition inFiles
    )
    {
        // This comes first. Such an event is never held against the hub's one.
        if (IsOlder(inFiles, last))
        {
            return WayBackStep.StayLive;
        }
        if (number is null || inFiles.SequenceNumber < number)
        {
            return WayBackStep.ToFiles;
        }
        if (inHub is not { } live)
        {
            // The hub's event ends the read, so there is nothing to remember.
            return WayBackStep.StayLive;
        }
        if (inFiles.SequenceNumber == live.SequenceNumber)
        {
            return PartitionReader.IsSame(inFiles, live) ? WayBackStep.StayLive : WayBackStep.HistoriesDiffer;
        }
        return IsOlder(inFiles, live) ? WayBackStep.HistoriesDiffer : WayBackStep.StayLiveAndRemember;
    }
}
