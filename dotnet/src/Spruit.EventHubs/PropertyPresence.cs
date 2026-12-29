namespace Spruit.EventHubs;

/// <summary>What an event, as Spruit read it, says of one of its application properties.</summary>
public enum PropertyPresence
{
    /// <summary>It has no property of this name, and none of this name was dropped.</summary>
    Absent,

    /// <summary>It has the property. The value can be a null that the sender gave.</summary>
    Present,

    /// <summary>
    /// It had the property, and Spruit dropped the value. For example, Capture could not store it, or Spruit found the name more than once.
    /// </summary>
    Dropped,
}
