using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace Spruit.EventHubs.Capture;

/// <summary>
/// Finds which of the two expected schemas a file has, from the schema's text (CAP-10 to CAP-14). It looks only at what
/// decides how a file's bytes are read and what they mean. It does not check that the text is a valid Avro schema
/// (decision 0042): any other JSON is a schema that Spruit does not expect.
/// </summary>
internal static class CaptureSchemaText
{
    private const string Namespace = "Microsoft.ServiceBus.Messaging";
    private const string RecordName = "EventData";

    /// <summary>
    /// The rules of CAP-14, which are stricter than JSON's. The depth bounds the recursion below, and is the same in every
    /// implementation, so it is not one of the limits that a user can raise.
    /// </summary>
    private static readonly JsonDocumentOptions s_strict = new() { MaxDepth = 64, AllowDuplicateProperties = false };

    /// <summary>The members of the <c>SystemProperties</c> union, and of the documented <c>Properties</c> union.</summary>
    private static readonly string[] s_documentedUnion = ["long", "double", "string", "bytes"];

    /// <summary>The members of the <c>Properties</c> union in real files.</summary>
    private static readonly string[] s_observedUnion = [.. s_documentedUnion, "null"];
    private static readonly string[] s_bodyUnion = ["null", "bytes"];

    /// <summary>Finds which expected schema the file with this header has.</summary>
    /// <exception cref="CaptureFormatException">The schema cannot be read, or is not an expected one.</exception>
    public static CaptureSchema Identify(CaptureHeader header)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(header.Schema, s_strict);
            CheckTexts(document.RootElement);
            if (Compare(document.RootElement) is CaptureSchema schema)
            {
                return schema;
            }
        }
        catch (JsonException)
        {
            ThrowNotReadable(header.SchemaStart);
        }
        catch (InvalidOperationException)
        {
            // Half of a surrogate pair.
            ThrowNotReadable(header.SchemaStart);
        }
        CaptureFormatException.Throw(
            CaptureError.UnexpectedSchema,
            header.SchemaStart,
            $"The schema at byte {header.SchemaStart} is not one that Spruit expects."
        );
        return default;
    }

    /// <summary>
    /// The exception that said so is not kept as the cause: its message can quote the text, which an error may not (CAP-33).
    /// </summary>
    /// <exception cref="CaptureFormatException">Always.</exception>
    [DoesNotReturn]
    private static void ThrowNotReadable(long start) =>
        CaptureFormatException.Throw(CaptureError.InvalidSchema, start, $"The schema at byte {start} cannot be read.");

    /// <summary>
    /// Reads every text once to check its escapes, attributes that do not count included. Parsing does not look into the
    /// escapes of a text, and only reading it shows that one is half of a surrogate pair. Members' names need no second look:
    /// parsing reads them to find one that is there twice.
    /// </summary>
    /// <exception cref="InvalidOperationException">A text has half of a surrogate pair.</exception>
    private static void CheckTexts(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            _ = value.GetString();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            using JsonElement.ArrayEnumerator items = value.EnumerateArray();
            foreach (JsonElement item in items)
            {
                CheckTexts(item);
            }
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            using JsonElement.ObjectEnumerator members = value.EnumerateObject();
            foreach (JsonProperty member in members)
            {
                CheckTexts(member.Value);
            }
        }
    }

    private static CaptureSchema? Compare(JsonElement schema)
    {
        if (
            !HasText(schema, "type", "record")
            || !HasFullName(schema)
            || !TryGetMember(schema, "fields", out JsonElement fields)
            || fields.ValueKind != JsonValueKind.Array
            || fields.GetArrayLength() != 6
            || !IsField(fields[0], "SequenceNumber", out JsonElement type)
            || !IsKind(type, "long")
            || !IsField(fields[1], "Offset", out type)
            || !IsKind(type, "string")
            || !IsField(fields[2], "EnqueuedTimeUtc", out type)
            || !IsKind(type, "string")
            || !IsField(fields[3], "SystemProperties", out type)
            || !IsMap(type, s_documentedUnion)
            || !IsField(fields[4], "Properties", out JsonElement properties)
            || !IsField(fields[5], "Body", out type)
            || !IsUnion(type, s_bodyUnion)
        )
        {
            return null;
        }
        return IsMap(properties, s_observedUnion) ? CaptureSchema.Observed
            : IsMap(properties, s_documentedUnion) ? CaptureSchema.Documented
            : null;
    }

    /// <summary>A name with a dot in it is a full name, and the namespace beside it does not count.</summary>
    private static bool HasFullName(JsonElement schema)
    {
        if (!TryGetText(schema, "name", out string name))
        {
            return false;
        }
        return name.Contains('.', StringComparison.Ordinal)
            ? string.Equals(name, $"{Namespace}.{RecordName}", StringComparison.Ordinal)
            : string.Equals(name, RecordName, StringComparison.Ordinal) && HasText(schema, "namespace", Namespace);
    }

    private static bool IsField(JsonElement field, string name, out JsonElement type)
    {
        type = default;
        return HasText(field, "name", name) && TryGetMember(field, "type", out type);
    }

    private static bool IsMap(JsonElement type, string[] union) =>
        HasText(type, "type", "map") && TryGetMember(type, "values", out JsonElement values) && IsUnion(values, union);

    private static bool IsUnion(JsonElement type, string[] union)
    {
        if (type.ValueKind != JsonValueKind.Array || type.GetArrayLength() != union.Length)
        {
            return false;
        }
        for (int i = 0; i < union.Length; i++)
        {
            if (!IsKind(type[i], union[i]))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="type"/> is this type, as its name or as an object that has the name, and with no logical type
    /// that changes what a value means.
    /// </summary>
    private static bool IsKind(JsonElement type, string name) =>
        type.ValueKind == JsonValueKind.String
            ? type.ValueEquals(name)
            : HasText(type, "type", name)
                && !(TryGetText(type, "logicalType", out string logical) && ChangesMeaning(name, logical));

    /// <summary>
    /// Whether a logical type counts on a type (CAP-13). The list is the specification's, and grows only with it: any other
    /// logical type is ignored.
    /// </summary>
    private static bool ChangesMeaning(string name, string logical) =>
        name switch
        {
            "long" => logical
                is "time-micros"
                    or "timestamp-millis"
                    or "timestamp-micros"
                    or "timestamp-nanos"
                    or "local-timestamp-millis"
                    or "local-timestamp-micros"
                    or "local-timestamp-nanos",
            "string" => logical is "uuid",
            "bytes" => logical is "decimal" or "big-decimal",
            _ => false,
        };

    private static bool HasText(JsonElement value, string member, string text) =>
        TryGetMember(value, member, out JsonElement found)
        && found.ValueKind == JsonValueKind.String
        && found.ValueEquals(text);

    private static bool TryGetText(JsonElement value, string member, out string text)
    {
        text = "";
        if (!TryGetMember(value, member, out JsonElement found) || found.ValueKind != JsonValueKind.String)
        {
            return false;
        }
        text = found.GetString() ?? "";
        return true;
    }

    private static bool TryGetMember(JsonElement value, string member, out JsonElement found)
    {
        found = default;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(member, out found);
    }
}
