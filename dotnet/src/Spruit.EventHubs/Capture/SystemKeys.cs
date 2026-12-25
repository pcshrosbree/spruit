using System.Text;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// The keys that Event Hubs itself writes into <c>SystemProperties</c>. Nearly every event has some of them, so their text is
/// made once and not for each event.
/// </summary>
internal static class SystemKeys
{
    // The one that every event has comes first, since they are looked at one after the other.
    private static readonly string[] s_known =
    [
        "x-opt-enqueued-time",
        "x-opt-sequence-number",
        "x-opt-offset",
        "x-opt-partition-key",
        "x-opt-sequence-number-epoch",
        "x-opt-kafka-key",
        "message-id",
        "user-id",
        "to",
        "subject",
        "reply-to",
        "correlation-id",
        "content-type",
        "content-encoding",
        "absolute-expiry-time",
        "creation-time",
        "group-id",
        "group-sequence",
        "reply-to-group-id",
    ];

    /// <summary>The text of a key, which is UTF-8 and already checked. Only a key that is not known costs an allocation.</summary>
    public static string ToText(ReadOnlySpan<byte> key)
    {
        foreach (string known in s_known)
        {
            if (known.Length == key.Length && Ascii.Equals(key, known))
            {
                return known;
            }
        }
        return Encoding.UTF8.GetString(key);
    }
}
