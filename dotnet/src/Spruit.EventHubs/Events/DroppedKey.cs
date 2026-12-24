namespace Spruit.EventHubs.Events;

/// <summary>Where a dropped key was (EVENT-14).</summary>
internal enum DroppedPlace
{
    /// <summary>Among the annotations.</summary>
    Annotation,

    /// <summary>A field of the properties section, or the partition key.</summary>
    Field,

    /// <summary>Among the application properties.</summary>
    Property,
}

/// <summary>A key whose value was dropped, and where it was.</summary>
internal readonly record struct DroppedKey(DroppedPlace Place, string Key);
