namespace Spruit.Envelopes.Reading;

/// <summary>The fields of ENV-1, in its order.</summary>
internal enum Field
{
    SpecVersion,
    Type,
    Source,
    Id,
    PartitionKey,
    Number,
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

    /// <summary>The place of the prefix that a writer uses.</summary>
    internal const int Written = 0;

    /// <summary>The prefix that a writer uses.</summary>
    internal const string WrittenPrefix = "cloudEvents:";

    private static readonly string[] s_prefixes = [WrittenPrefix, "cloudEvents_", "ce_"];

    private static readonly string[] s_fields =
    [
        "specversion",
        "type",
        "source",
        "id",
        "partitionkey",
        "spruitnumber",
        "spruitrun",
        "spruitconfirmed",
        "spruitcheck",
        "spruitended",
        "spruitclosing",
    ];

    // The names under the first prefix, then those under the second and the third, made once: a reader looks for them in every event.
    private static readonly string[] s_names =
    [
        .. s_prefixes.SelectMany(prefix => s_fields.Select(name => prefix + name)),
    ];

    /// <summary>The name of the property that holds the field under one of the prefixes.</summary>
    internal static string Of(Field field, int prefix) => s_names[(prefix * Count) + (int)field];

    /// <summary>Whether a name without a prefix is that of a field.</summary>
    internal static bool IsField(string name) => s_fields.Contains(name, StringComparer.Ordinal);

    /// <summary>Whether a property's name begins with one of the prefixes.</summary>
    internal static bool HasPrefix(string name)
    {
        foreach (string prefix in s_prefixes)
        {
            if (name.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }
}
