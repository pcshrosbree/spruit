using System.Globalization;

namespace Spruit.Envelopes.Reading;

/// <summary>What a reader makes of an event (ENV-3). It does no I/O, and allocates nothing for an event.</summary>
internal static class EnvelopeReader
{
    private const string ContentType = "content-type";
    private const string Closing = "true";

    /// <summary>Enough for every number of 64 bits.</summary>
    private const int MaxNumberBytes = 20;

    /// <summary>Reads the envelope of an event. An exception from <paramref name="find"/> comes out unchanged.</summary>
    internal static Envelope Read<TEvent>(TEvent source, string? contentType, PropertyFinder<TEvent> find)
    {
        if (contentType is not null && Forms.IsStructuredMode(contentType.AsSpan()))
        {
            return default;
        }
        FoundFields fields = default;
        bool isOurs = false;
        for (Field field = Field.Run; field <= Field.Closing; field++)
        {
            fields[(int)field] = Find(source, find, field);
            isOurs |= fields[(int)field].IsThere;
        }
        // Most events have none of the fields. This one more is then enough to know that nothing else matters.
        fields[(int)Field.SpecVersion] = Find(source, find, Field.SpecVersion);
        if (!isOurs && !IsVersion1(fields[(int)Field.SpecVersion]))
        {
            return default;
        }
        if (IsStructuredMode(find(source, ContentType)))
        {
            return default;
        }
        for (Field field = Field.Type; field <= Field.PartitionKey; field++)
        {
            fields[(int)field] = Find(source, find, field);
        }
        return isOurs ? Judge(ref fields) : OtherCloudEvent(ref fields);
    }

    private static bool IsVersion1(in FoundField version) => version.IsUsable && version.Value.Is("1.0");

    /// <summary>The property counts only if it is a text.</summary>
    private static bool IsStructuredMode(EnvelopeProperty contentType) =>
        contentType.State is FieldState.Text
        && contentType.Value.IsStructuredMode()
        && contentType.Value.TryCountBytes(out _);

    /// <summary>Looks for a field under each prefix. An exception from <paramref name="find"/> comes out unchanged.</summary>
    private static FoundField Find<TEvent>(TEvent source, PropertyFinder<TEvent> find, Field field)
    {
        FieldState state = FieldState.Absent;
        FieldText value = default;
        long bytes = 0;
        bool isTwice = false;
        for (int prefix = 0; prefix < FieldNames.Prefixes; prefix++)
        {
            EnvelopeProperty property = find(source, FieldNames.Of(field, prefix));
            if (property.State is FieldState.Absent)
            {
                continue;
            }
            if (state is not FieldState.Absent)
            {
                isTwice = true;
                continue;
            }
            value = property.Value;
            state =
                property.State is FieldState.Text && value.TryCountBytes(out bytes)
                    ? FieldState.Text
                    : FieldState.NotText;
        }
        return new FoundField(state, value, bytes, isTwice);
    }

    private static CloudEventFields Common(ref FoundFields fields) =>
        new(fields[(int)Field.Type].Value, fields[(int)Field.Source].Value, fields[(int)Field.Id].Value);

    /// <summary>An event without a field of ours (ENV-3, step 2).</summary>
    private static Envelope OtherCloudEvent(ref FoundFields fields) =>
        fields[(int)Field.Type].IsUsable
        && fields[(int)Field.Source].IsUsable
        && fields[(int)Field.Id].IsUsable
        && !fields[(int)Field.Sequence].IsTwice
        && !fields[(int)Field.PartitionKey].IsTwice
            ? new Envelope(Common(ref fields))
            : default;

    /// <summary>An event with a field of ours (ENV-3, step 3). The reasons stand in the order in which they count.</summary>
    private static Envelope Judge(ref FoundFields fields)
    {
        bool isTwice = false;
        bool isMissing = false;
        bool isNotText = false;
        for (Field field = Field.SpecVersion; field <= Field.Closing; field++)
        {
            ref readonly FoundField found = ref fields[(int)field];
            isTwice |= found.IsTwice;
            isMissing |= !found.IsThere && field is not (Field.PartitionKey or Field.Ended or Field.Closing);
            isNotText |= found.State is FieldState.NotText;
        }
        if (isTwice)
        {
            return new Envelope(EnvelopeFailure.TwoPrefixes);
        }
        if (isMissing)
        {
            return new Envelope(EnvelopeFailure.MissingField);
        }
        if (isNotText)
        {
            return new Envelope(EnvelopeFailure.NotText);
        }
        if (!fields[(int)Field.Check].Value.StartsWith("1-"))
        {
            return new Envelope(EnvelopeFailure.UnknownVersion);
        }
        if (!HasRightCheckValue(ref fields))
        {
            return new Envelope(EnvelopeFailure.WrongCheckValue);
        }
        return HasRightForms(ref fields, out UInt128 run, out long number)
            ? new Envelope(Numbered(ref fields, new RunName(run), number))
            : new Envelope(EnvelopeFailure.WrongForm);
    }

    private static NumberedEvent Numbered(ref FoundFields fields, RunName run, long number)
    {
        ref readonly FoundField key = ref fields[(int)Field.PartitionKey];
        bool isClosing = fields[(int)Field.Closing].IsThere;
        return key.IsThere
            ? new NumberedEvent(Common(ref fields), run, number, isClosing, key.Value)
            : new NumberedEvent(Common(ref fields), run, number, isClosing);
    }

    /// <summary>The check value of ENV-5, taken over a line for each field that is there.</summary>
    private static bool HasRightCheckValue(ref FoundFields fields)
    {
        ref readonly FoundField check = ref fields[(int)Field.Check];
        if (check.Bytes != Forms.CheckBytes || !check.Value.TryReadCheckValue(out UInt128 given))
        {
            return false;
        }
        Crc32C crc = new();
        crc.Append("1\n"u8);
        AppendLine(ref crc, "source:"u8, fields[(int)Field.Source]);
        AppendLine(ref crc, "id:"u8, fields[(int)Field.Id]);
        AppendLine(ref crc, "sequence:"u8, fields[(int)Field.Sequence]);
        AppendLine(ref crc, "partitionkey:"u8, fields[(int)Field.PartitionKey]);
        AppendLine(ref crc, "spruitrun:"u8, fields[(int)Field.Run]);
        AppendLine(ref crc, "spruitconfirmed:"u8, fields[(int)Field.Confirmed]);
        AppendLine(ref crc, "spruitended:"u8, fields[(int)Field.Ended]);
        AppendLine(ref crc, "spruitclosing:"u8, fields[(int)Field.Closing]);
        return given == crc.Value;
    }

    private static void AppendLine(ref Crc32C crc, ReadOnlySpan<byte> nameAndColon, in FoundField field)
    {
        if (!field.IsThere)
        {
            return;
        }
        crc.Append(nameAndColon);
        Span<byte> length = stackalloc byte[MaxNumberBytes];
        _ = field.Bytes.TryFormat(length, out int written, provider: CultureInfo.InvariantCulture);
        crc.Append(length[..written]);
        crc.Append(":"u8);
        field.Value.AppendTo(ref crc);
        crc.Append("\n"u8);
    }

    /// <summary>The forms of ENV-1 and ENV-4. Each length is looked at before the value is taken apart (ENV-6).</summary>
    private static bool HasRightForms(ref FoundFields fields, out UInt128 run, out long number)
    {
        run = default;
        number = 0;
        ref readonly FoundField sequence = ref fields[(int)Field.Sequence];
        ref readonly FoundField key = ref fields[(int)Field.PartitionKey];
        ref readonly FoundField name = ref fields[(int)Field.Run];
        ref readonly FoundField confirmedField = ref fields[(int)Field.Confirmed];
        ref readonly FoundField ended = ref fields[(int)Field.Ended];
        ref readonly FoundField closing = ref fields[(int)Field.Closing];
        return fields[(int)Field.SpecVersion].Value.Is("1.0")
            && fields[(int)Field.Type].Bytes > 0
            && fields[(int)Field.Source].Bytes > 0
            && fields[(int)Field.Id].Bytes > 0
            && (!key.IsThere || key.Bytes > 0)
            && sequence.Bytes == Forms.NumberBytes
            && sequence.Value.TryReadNumber(out number)
            && name.Bytes == Forms.RunBytes
            && name.Value.TryReadRun(out run)
            && confirmedField.Bytes == Forms.NumberBytes
            && confirmedField.Value.TryReadNumber(out long confirmed)
            // So the number is not 0 either.
            && confirmed < number
            && (!closing.IsThere || (closing.Bytes == Closing.Length && closing.Value.Is(Closing)))
            && (
                !ended.IsThere
                || (number == 1 && ended.Bytes <= EndedRuns.MaxBytes && ended.Value.SaysHowRunsEnded(run))
            );
    }
}
