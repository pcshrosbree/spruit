using Spruit.EventHubs.Reading;

namespace Spruit.EventHubs.Live;

/// <summary>
/// Why a live read ended. It has one of the reasons, in Spruit's own values. The only text of the hub's is the offset in <see cref="Mismatch"/>: whoever puts
/// that into a message cuts and escapes it.
/// </summary>
internal sealed record LiveFailure
{
    private LiveFailure() { }

    /// <summary>The receiver did not open, or has ended. Null for the other reasons.</summary>
    public HubEnding? Ending { get; private init; }

    /// <summary>A message says no usable number, time or offset, or its number does not rise. Null for the other reasons.</summary>
    public LiveError? Error { get; private init; }

    /// <summary>The hub has another event under the number of the one after which, or at which, the read was to go on. Null for the other reasons.</summary>
    public Mismatch? Mismatch { get; private init; }

    /// <summary>The hub's first event is not the one with the offset at which the read was to start.</summary>
    public bool IsOffsetNotFound { get; private init; }

    /// <summary>If the offset was not found: the number of the hub's first event, if that has the offset and another number than the start's.</summary>
    public long? OtherNumber { get; private init; }

    /// <summary>The number of the last event that the read has given, or null if there is none.</summary>
    public long? LastSequenceNumber { get; init; }

    public static LiveFailure Of(HubEnding ending) => new() { Ending = ending };

    public static LiveFailure Of(LiveError error) => new() { Error = error };

    public static LiveFailure Of(Mismatch mismatch) => new() { Mismatch = mismatch };

    public static LiveFailure OffsetNotFound(long? otherNumber) =>
        new() { IsOffsetNotFound = true, OtherNumber = otherNumber };
}
