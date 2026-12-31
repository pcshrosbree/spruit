using System.Runtime.InteropServices;

namespace Spruit.EventHubs.Reading;

/// <summary>Where events come from.</summary>
internal enum ReadOrigin
{
    /// <summary>Capture's files.</summary>
    Files,

    /// <summary>The hub.</summary>
    Live,
}

/// <summary>What has triggered a switch (ITEM-12).</summary>
internal enum ModeChangeReason
{
    /// <summary><c>caught-up</c>: the files have run out, and the program doesn't want to wait for the next one.</summary>
    CaughtUp,

    /// <summary><c>files-stalled</c>: the hub is ahead, and for the silence time no file has brought an event.</summary>
    FilesStalled,

    /// <summary><c>live-position-expired</c>: the hub no longer has the read's last event, and the files go on behind it.</summary>
    LivePositionExpired,
}

/// <summary>A read goes on from another origin. A program may pass it over (ITEM-9).</summary>
/// <param name="From">Where the events have come from.</param>
/// <param name="To">Where they come from now.</param>
/// <param name="Reason">What has triggered the switch.</param>
/// <param name="Reference">The number of the last event before it.</param>
[StructLayout(LayoutKind.Auto)]
internal readonly record struct ModeChange(ReadOrigin From, ReadOrigin To, ModeChangeReason Reason, long Reference);
