namespace Spruit.Spikes.Amqp;

// The Event Hubs link settings both libraries' clients send. They follow the Azure.Messaging.EventHubs
// receiver: the selector filter under its descriptor code, the epoch as a link property.
internal static class EventHubsLink
{
    public const ulong SelectorFilterCode = 0x0000468C00000004;
    public const string SelectorFilterName = "apache.org:selector-filter:string";
    public const string EpochProperty = "com.microsoft:epoch";

    // The filter for every event that the partition holds.
    public const string Earliest = "amqp.annotation.x-opt-offset > '-1'";
}
