using Microsoft.Azure.Amqp;

namespace Spruit.Spikes.Amqp;

// What failure text may reach the output: an AMQP condition only if it is one this program knows,
// and an exception only by its type's name. Descriptions and messages from a peer, a library or a
// credential are never written: they can echo a token or other text the run must not print.
internal static class Sanitize
{
    private static readonly HashSet<string> s_conditions = new(StringComparer.Ordinal)
    {
        "amqp:internal-error",
        "amqp:not-found",
        "amqp:unauthorized-access",
        "amqp:decode-error",
        "amqp:resource-limit-exceeded",
        "amqp:not-allowed",
        "amqp:invalid-field",
        "amqp:not-implemented",
        "amqp:resource-locked",
        "amqp:precondition-failed",
        "amqp:resource-deleted",
        "amqp:illegal-state",
        "amqp:frame-size-too-small",
        "amqp:connection:forced",
        "amqp:connection:framing-error",
        "amqp:connection:redirect",
        "amqp:session:window-violation",
        "amqp:session:errant-link",
        "amqp:session:handle-in-use",
        "amqp:session:unattached-handle",
        "amqp:link:detach-forced",
        "amqp:link:transfer-limit-exceeded",
        "amqp:link:message-size-exceeded",
        "amqp:link:redirect",
        "amqp:link:stolen",
        "com.microsoft:server-busy",
        "com.microsoft:argument-error",
        "com.microsoft:argument-out-of-range",
        "com.microsoft:entity-disabled",
        "com.microsoft:timeout",
        "com.microsoft:operation-cancelled",
    };

    // The condition if known, "other" if not, null if there was none.
    public static string? Condition(string? condition) =>
        condition is null ? null
        : s_conditions.Contains(condition) ? condition
        : "other";

    public static string Exception(Exception e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.GetType().Name;
    }
}
