using Microsoft.Azure.Amqp.Framing;

namespace Spruit.EventHubs.Live;

/// <summary>The hub's conditions in Spruit's own values.</summary>
internal static class HubConditions
{
    /// <summary>The condition of an error that the hub has sent.</summary>
    /// <param name="error">The error, or null if the hub sent none. Its text is not looked at.</param>
    public static HubCondition Of(Error? error) =>
        error?.Condition.Value switch
        {
            null => HubCondition.None,
            "amqp:link:stolen" => HubCondition.LinkStolen,
            "amqp:unauthorized-access" => HubCondition.UnauthorizedAccess,
            "amqp:not-found" => HubCondition.NotFound,
            "amqp:resource-limit-exceeded" => HubCondition.ResourceLimitExceeded,
            "amqp:connection:forced" => HubCondition.ConnectionForced,
            "amqp:link:detach-forced" => HubCondition.DetachForced,
            "amqp:internal-error" => HubCondition.InternalError,
            "com.microsoft:server-busy" => HubCondition.ServerBusy,
            "com.microsoft:timeout" => HubCondition.Timeout,
            "com.microsoft:argument-error" => HubCondition.ArgumentError,
            "com.microsoft:georeplication:invalid-offset" => HubCondition.InvalidOffset,
            "com.microsoft:entity-updated" => HubCondition.EntityUpdated,
            _ => HubCondition.Unknown,
        };
}
