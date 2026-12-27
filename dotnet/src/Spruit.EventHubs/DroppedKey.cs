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
/// A key whose value the event does not have: Capture could not store it, its contents are wrong, the key was there more than once, or the
/// value does not fit the field that it is for. It also stands for keys that cannot be used themselves.
/// </summary>
public readonly record struct DroppedKey
{
    internal DroppedKey(DroppedPlace place, string? key)
    {
        Place = place;
        Key = key;
    }

    /// <summary>Where it was.</summary>
    public DroppedPlace Place { get; }

    /// <summary>
    /// The key. Null if it cannot be used, because it is no text or its contents are wrong. An event has one such entry for each place,
    /// however many keys it stands for.
    /// </summary>
    public string? Key { get; }

    /// <summary>Whether both have the same place and the same key.</summary>
    /// <param name="other">The other one.</param>
    /// <returns>Whether they do.</returns>
    public bool Equals(DroppedKey other) =>
        Place == other.Place && string.Equals(Key, other.Key, StringComparison.Ordinal);

    /// <inheritdoc/>
    public override int GetHashCode() =>
        HashCode.Combine(Place, Key is null ? 0 : StringComparer.Ordinal.GetHashCode(Key));
}
