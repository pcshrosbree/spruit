namespace Spruit.EventHubs;

/// <summary>Where a key was whose value an event has lost.</summary>
public enum DroppedPlace
{
    /// <summary>Among the annotations.</summary>
    Annotation,

    /// <summary>A field of the properties section, or the partition key.</summary>
    Field,

    /// <summary>Among the application properties.</summary>
    Property,
}

/// <summary>
/// A key whose value the event does not have: Capture could not store it, the key was there more than once, or the value does
/// not fit the field that it is for.
/// </summary>
public readonly record struct DroppedKey
{
    private readonly string? _key;

    internal DroppedKey(DroppedPlace place, string key)
    {
        Place = place;
        _key = key;
    }

    /// <summary>Where it was.</summary>
    public DroppedPlace Place { get; }

    /// <summary>The key.</summary>
    public string Key => _key ?? "";

    /// <summary>Whether both have the same place and the same key.</summary>
    /// <param name="other">The other one.</param>
    /// <returns>Whether they do.</returns>
    public bool Equals(DroppedKey other) =>
        Place == other.Place && string.Equals(Key, other.Key, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(Place, StringComparer.Ordinal.GetHashCode(Key));
}
