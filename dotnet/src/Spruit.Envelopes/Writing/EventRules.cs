using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Writing;

/// <summary>Whether an event can get a number (ENV-8).</summary>
internal static class EventRules
{
    private const string ContentTypeName = "contentType";
    private const string ContentTypeProperty = "content-type";

    /// <summary>
    /// Finds the first reason to refuse an event. An exception from the attributes or the properties, which are the program's own
    /// collections, comes out unchanged. Going through such a collection can allocate, and nothing else here does.
    /// </summary>
    /// <param name="details">What the program says of the event.</param>
    /// <param name="ownProperties">The properties that the program sets on the event itself.</param>
    /// <returns>The reason and the name that ENV-8 asks for, or null if the event is good.</returns>
    /// <exception cref="ArgumentException">An attribute has no value, or a property name is null.</exception>
    internal static Refusal? Refuse(
        in EnvelopeDetails details,
        IEnumerable<KeyValuePair<string, object?>>? ownProperties
    )
    {
        Refusal? first = null;
        // A program can leave out what is required, whatever the compiler says. That counts as empty.
        Consider(ref first, RefuseField(details.Type ?? ""), "type");
        Consider(ref first, RefuseSource(details.Source ?? ""), "source");
        Consider(ref first, RefuseField(details.Id), "id");
        Consider(ref first, RefuseField(details.PartitionKey), "partitionkey");
        Consider(ref first, RefuseAttributes(details.Attributes));
        Consider(ref first, RefuseContentType(details.ContentType), ContentTypeName);
        Consider(ref first, RefuseProperties(ownProperties));
        return first;
    }

    /// <summary>Takes a refusal if its reason counts before the one so far. With the same reason, the one so far stays.</summary>
    private static void Consider(ref Refusal? first, Refusal? next)
    {
        if (next is { } refusal)
        {
            Consider(ref first, refusal.Reason, refusal.Name);
        }
    }

    private static void Consider(ref Refusal? first, RefusalReason? reason, string name)
    {
        if (reason is { } next && (first is not { } sofar || next < sofar.Reason))
        {
            first = new Refusal(next, name);
        }
    }

    private static RefusalReason? RefuseField(string? value) =>
        value switch
        {
            null => null,
            "" => RefusalReason.Empty,
            _ => TextRules.Refuse(value),
        };

    private static RefusalReason? RefuseSource(string source) =>
        RefuseField(source) ?? (UriForm.IsReference(source) ? null : RefusalReason.WrongFormat);

    private static RefusalReason? RefuseContentType(string? contentType) =>
        contentType is null
            ? null
            : TextRules.Refuse(contentType)
                ?? (
                    !MediaTypeForm.IsRight(contentType) ? RefusalReason.WrongFormat
                    : Forms.IsStructuredMode(contentType.AsSpan()) ? RefusalReason.OtherMode
                    : null
                );

    /// <summary>An exception from the program's collection comes out unchanged.</summary>
    /// <exception cref="ArgumentException">An attribute has no value.</exception>
    private static Refusal? RefuseAttributes(IReadOnlyDictionary<string, string>? attributes)
    {
        FirstByName first = default;
        if (attributes is null)
        {
            return null;
        }
        foreach ((string name, string? value) in attributes)
        {
            if (value is null)
            {
                throw new ArgumentException("An attribute has no value. Leave it out instead.", nameof(attributes));
            }
            RefusalReason? reason = TextRules.Refuse(value)
                ?? (
                    !HasFormat(name, value) ? RefusalReason.WrongFormat
                    : !IsAttributeName(name) ? RefusalReason.NameNotAllowed
                    : null
                );
            first.Consider(reason, name);
        }
        return first.Refusal;
    }

    /// <summary>An exception from the program's collection comes out unchanged.</summary>
    /// <exception cref="ArgumentException">A property name is null.</exception>
    private static Refusal? RefuseProperties(IEnumerable<KeyValuePair<string, object?>>? properties)
    {
        FirstByName first = default;
        if (properties is null)
        {
            return null;
        }
        foreach ((string? name, object? value) in properties)
        {
            // A dictionary has no such name, but the pairs can come from anywhere.
            if (name is null)
            {
                throw new ArgumentException("A property name is null.", nameof(properties));
            }
            RefusalReason? reason =
                name is ContentTypeProperty && IsStructuredMode(value) ? RefusalReason.OtherMode
                : FieldNames.HasPrefix(name) ? RefusalReason.NameNotAllowed
                : null;
            first.Consider(reason, name);
        }
        return first.Refusal;
    }

    /// <summary>The attributes of CloudEvents whose form it says itself. All others can have any text.</summary>
    private static bool HasFormat(string name, string value) =>
        name switch
        {
            "dataschema" => UriForm.IsAbsolute(value),
            "time" => TimeForm.IsRight(value),
            "subject" => value.Length > 0,
            _ => true,
        };

    /// <summary>Whether a program may give an attribute of this name (ENV-7).</summary>
    private static bool IsAttributeName(string name)
    {
        foreach (char one in name)
        {
            if (!char.IsAsciiLetterLower(one) && !char.IsAsciiDigit(one))
            {
                return false;
            }
        }
        return name is not ("" or "data" or "sequencetype" or "datacontenttype")
            && !name.StartsWith("spruit", StringComparison.Ordinal)
            && !FieldNames.IsField(name);
    }

    /// <summary>A sender can give this property as a text or as bytes, and a reader takes both (ENV-3, step 1).</summary>
    private static bool IsStructuredMode(object? contentType)
    {
        FieldText? text = contentType switch
        {
            string given => new FieldText(given),
            byte[] given => new FieldText(given),
            ArraySegment<byte> given => new FieldText(given),
            Memory<byte> given => new FieldText(given),
            ReadOnlyMemory<byte> given => new FieldText(given),
            _ => null,
        };
        return text is { } value && value.IsStructuredMode() && value.TryCountBytes(out _);
    }
}
