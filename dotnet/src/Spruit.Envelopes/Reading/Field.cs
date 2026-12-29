namespace Spruit.Envelopes.Reading;

/// <summary>The fields of ENV-1, in its order.</summary>
internal enum Field
{
    SpecVersion,
    Type,
    Source,
    Id,
    Sequence,
    PartitionKey,
    Run,
    Confirmed,
    Check,
    Ended,
    Closing,
}

/// <summary>The names of the fields.</summary>
internal static class FieldNames
{
    internal const int Count = 11;

    /// <summary>How many prefixes there are. A field can stand under each of them.</summary>
    internal const int Prefixes = 3;

    // The names under the first prefix, then those under the second and the third, made once: a reader looks for them in every event.
    private static readonly string[] s_names =
    [
        .. new[] { "cloudEvents:", "cloudEvents_", "ce_" }.SelectMany(prefix =>
            new[]
            {
                "specversion",
                "type",
                "source",
                "id",
                "sequence",
                "partitionkey",
                "spruitrun",
                "spruitconfirmed",
                "spruitcheck",
                "spruitended",
                "spruitclosing",
            }.Select(name => prefix + name)
        ),
    ];

    /// <summary>The name of the property that holds the field under one of the prefixes.</summary>
    internal static string Of(Field field, int prefix) => s_names[(prefix * Count) + (int)field];
}
