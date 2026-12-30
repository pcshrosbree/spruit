using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Shouldly;
using Spruit.Envelopes;
using Spruit.Envelopes.Tests;

namespace Spruit.EventHubs.Fuzz;

/// <summary>Takes an input as the properties of an event, and reads the number that a sender gave it.</summary>
/// <remarks>
/// <para>
/// The input is the message's content type and then the properties, each as its name, "=" and its value. A byte that no UTF-8 text holds
/// stands between them. In a value, two of that byte stand for one. A name that comes twice has a value that is no text. A name can't
/// hold "=".
/// </para>
/// <para>
/// <b>What has to hold:</b> no input ends the read with an exception. It looks up no more than 34 names, and leaves the event's bytes as they are. Values given as texts have
/// the same answer as the same values given as bytes. An event with a number, and another CloudEvent, are right by the rules, worked out here a second time in a plainer way.
/// Hardly any input has the right check value by itself, so each input is also read with the right one put in. Then the check value
/// is never the reason of a failure.
/// </para>
/// </remarks>
internal static class EnvelopeTarget
{
    private const byte Separator = 0xFF;
    private const int MostLookups = 34;
    private const string Check = "spruitcheck";
    private const string StructuredMode = "application/cloudevents";

    private static readonly string[] s_prefixes = ["cloudEvents:", "cloudEvents_", "ce_"];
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
        "spruitended",
        "spruitclosing",
        Check,
    ];

    /// <summary>The names of the fields, and the words that a value can have.</summary>
    /// <remarks>The target owns these arrays for the lifetime of the process. Callers must leave them unchanged.</remarks>
    public static byte[][] Words { get; } =
    [
        [Separator],
        .. from prefix in s_prefixes from field in s_fields select Encoding.UTF8.GetBytes($"{prefix}{field}="),
        [.. "content-type="u8],
        Encoding.UTF8.GetBytes(StructuredMode),
        [.. "1.0"u8],
        [.. "1-"u8],
        [.. "true"u8],
        [.. "all;"u8],
        [.. "more;"u8],
    ];

    /// <summary>The shared cases for reading as inputs. Each is taken apart again, and has to be the same case.</summary>
    public static byte[][] SeedsOf(string testData)
    {
        using JsonDocument cases = JsonDocument.Parse(
            File.ReadAllBytes(Path.Combine(testData, "envelopes", "read.json"))
        );
        List<byte[]> seeds = [];
        using JsonElement.ArrayEnumerator all = cases.RootElement.EnumerateArray();
        foreach (JsonElement one in all)
        {
            byte[] seed = Seed(one);
            ShouldBeTheCase(seed, one);
            seeds.Add(seed);
        }
        return [.. seeds];
    }

    private static void ShouldBeTheCase(byte[] seed, JsonElement one)
    {
        string? name = one.GetProperty("name").GetString();
        string? contentType = Split(seed, out Dictionary<string, byte[]?> properties);

        contentType.ShouldBe(one.TryGetProperty("contentType", out JsonElement type) ? type.GetString() : null, name);
        using JsonElement.ArrayEnumerator all = one.GetProperty("properties").EnumerateArray();
        JsonElement[] given = [.. all.Where(property => !property.TryGetProperty("null", out _))];
        properties.Count.ShouldBe(given.Length, name);
        foreach (JsonElement property in given)
        {
            byte[]? value =
                property.TryGetProperty("text", out JsonElement text)
                    ? Encoding.UTF8.GetBytes(text.GetString().ShouldNotBeNull())
                : property.TryGetProperty("bytes", out JsonElement bytes)
                    ? Convert.FromHexString(bytes.GetString().ShouldNotBeNull())
                : null;
            properties[property.GetProperty("name").GetString().ShouldNotBeNull()].ShouldBe(value, name);
        }
    }

    public static void Run(byte[] input)
    {
        string? contentType = Split(input, out Dictionary<string, byte[]?> properties);
        Dictionary<string, string> fields = Texts(properties);
        string right = Properties.CheckValue(fields);

        Answer answer = ReadInBothForms(contentType, properties);
        ShouldBeRight(answer, contentType, properties, fields);
        if (answer.Run is not null)
        {
            fields[Check].ShouldBe(right);
        }

        foreach (string prefix in s_prefixes)
        {
            properties.Remove(prefix + Check);
        }
        properties[s_prefixes[0] + Check] = Encoding.UTF8.GetBytes(right);
        fields[Check] = right;
        Answer mended = ReadInBothForms(contentType, properties);
        mended.Failure.ShouldNotBe(EnvelopeFailure.WrongCheckValue);
        mended.Failure.ShouldNotBe(EnvelopeFailure.UnknownVersion);
        mended.IsOther.ShouldBeFalse();
        ShouldBeRight(mended, contentType, properties, fields);
    }

    private static byte[] Seed(JsonElement one)
    {
        List<byte> seed = [];
        if (one.TryGetProperty("contentType", out JsonElement type))
        {
            seed.AddRange(Encoding.UTF8.GetBytes(type.GetString().ShouldNotBeNull()));
        }
        using JsonElement.ArrayEnumerator all = one.GetProperty("properties").EnumerateArray();
        foreach (JsonElement property in all)
        {
            if (property.TryGetProperty("null", out _))
            {
                continue;
            }
            byte[] name = Encoding.UTF8.GetBytes($"{property.GetProperty("name").GetString()}=");
            seed.AddRange([Separator, .. name]);
            if (property.TryGetProperty("text", out JsonElement text))
            {
                seed.AddRange(Encoding.UTF8.GetBytes(text.GetString().ShouldNotBeNull()));
            }
            else if (property.TryGetProperty("bytes", out JsonElement bytes))
            {
                foreach (byte value in Convert.FromHexString(bytes.GetString().ShouldNotBeNull()))
                {
                    seed.AddRange(value == Separator ? [value, value] : [value]);
                }
            }
            else
            {
                seed.AddRange([Separator, .. name]);
            }
        }
        return [.. seed];
    }

    /// <summary>Gives the content type and the properties. A null here stands for a value that was dropped.</summary>
    private static string? Split(byte[] input, out Dictionary<string, byte[]?> properties)
    {
        properties = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        string? contentType = null;
        bool isFirst = true;
        foreach (byte[] whole in Parts(input))
        {
            ReadOnlySpan<byte> part = whole;
            int equals = part.IndexOf((byte)'=');
            if (isFirst)
            {
                contentType = !part.IsEmpty && TryText(part, out string? text) ? text : null;
                isFirst = false;
            }
            else if (equals >= 0 && TryText(part[..equals], out string? name))
            {
                properties[name] = properties.ContainsKey(name) ? null : part[(equals + 1)..].ToArray();
            }
        }
        return contentType;
    }

    /// <summary>What stands between the separators. Two of them in a row are one byte of a part.</summary>
    private static List<byte[]> Parts(byte[] input)
    {
        List<byte[]> parts = [];
        List<byte> part = [];
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] != Separator)
            {
                part.Add(input[i]);
            }
            else if (i + 1 < input.Length && input[i + 1] == Separator)
            {
                part.Add(Separator);
                i++;
            }
            else
            {
                parts.Add([.. part]);
                part.Clear();
            }
        }
        parts.Add([.. part]);
        return parts;
    }

    /// <summary>The fields whose values are texts, by their names without a prefix.</summary>
    private static Dictionary<string, string> Texts(Dictionary<string, byte[]?> properties)
    {
        Dictionary<string, string> fields = new(StringComparer.Ordinal);
        foreach (string prefix in s_prefixes)
        {
            foreach (string field in s_fields)
            {
                if (
                    properties.TryGetValue(prefix + field, out byte[]? value)
                    && value is not null
                    && TryText(value, out string? text)
                )
                {
                    fields.TryAdd(field, text);
                }
            }
        }
        return fields;
    }

    private static Answer ReadInBothForms(string? contentType, Dictionary<string, byte[]?> properties)
    {
        Answer ofBytes = Read(contentType, properties, asTexts: false);
        Read(contentType, properties, asTexts: true).ShouldBe(ofBytes);
        return ofBytes;
    }

    private static Answer Read(string? contentType, Dictionary<string, byte[]?> given, bool asTexts)
    {
        Properties properties = new();
        List<(byte[] Wider, byte[] Value)> bytes = [];
        foreach ((string name, byte[]? value) in given)
        {
            if (value is null)
            {
                properties[name] = EnvelopeProperty.NotText;
            }
            else if (asTexts && TryText(value, out string? text))
            {
                properties[name] = EnvelopeProperty.FromText(text);
            }
            else
            {
                // A read beyond either end finds other bytes.
                byte[] wider = [(byte)'1', .. value, (byte)'1'];
                properties[name] = EnvelopeProperty.FromBytes(wider.AsMemory(1, value.Length));
                bytes.Add((wider, value));
            }
        }
        Envelope envelope = properties.Read(contentType);
        properties.Asked.ShouldBeLessThanOrEqualTo(MostLookups);
        bool isNumbered = envelope.TryGetNumbered(out NumberedEvent numbered);
        bool isOther = envelope.TryGetOtherCloudEvent(out CloudEventFields other);
        bool hasFailed = envelope.TryGetFailure(out EnvelopeFailure failure);
        ((isNumbered ? 1 : 0) + (isOther ? 1 : 0) + (hasFailed ? 1 : 0)).ShouldBeLessThanOrEqualTo(1);
        CloudEventFields? common =
            isNumbered ? numbered.Fields
            : isOther ? other
            : null;
        Answer answer = new(
            isOther,
            hasFailed ? failure : null,
            isNumbered ? numbered.Run.ToString() : null,
            isNumbered ? numbered.Number : 0,
            isNumbered && numbered.IsClosing,
            isNumbered ? numbered.PartitionKey : null,
            common?.Type,
            common?.Source,
            common?.Id
        );
        // Check the bytes last because extracting the answer reads them again.
        bytes.All(one => one.Wider.AsSpan(1, one.Value.Length).SequenceEqual(one.Value)).ShouldBeTrue();
        return answer;
    }

    /// <summary>An event with a number is right by ENV-1, ENV-3 and ENV-4, and another CloudEvent by ENV-3.</summary>
    private static void ShouldBeRight(
        Answer answer,
        string? contentType,
        Dictionary<string, byte[]?> properties,
        Dictionary<string, string> fields
    )
    {
        if (answer.Run is null && !answer.IsOther)
        {
            return;
        }
        IsStructuredMode(contentType).ShouldBeFalse();
        byte[]? property = properties.GetValueOrDefault("content-type");
        (property is not null && TryText(property, out string? type) && IsStructuredMode(type)).ShouldBeFalse();
        foreach (string field in s_fields)
        {
            int prefixes = s_prefixes.Count(prefix => properties.ContainsKey(prefix + field));
            prefixes.ShouldBeLessThanOrEqualTo(
                answer.IsOther && field.StartsWith("spruit", StringComparison.Ordinal) ? 0 : 1
            );
            // Of another CloudEvent, two fields can be there without a text.
            (prefixes == 0 || answer.IsOther || fields.ContainsKey(field)).ShouldBeTrue();
        }
        fields["specversion"].ShouldBe("1.0");
        answer.Type.ShouldBe(fields["type"]);
        answer.Source.ShouldBe(fields["source"]);
        answer.Id.ShouldBe(fields["id"]);
        new[] { answer.Type, answer.Source, answer.Id, answer.Key }.ShouldAllBe(text => text != "");
        if (answer.IsOther)
        {
            return;
        }
        answer.Key.ShouldBe(fields.GetValueOrDefault("partitionkey"));
        answer.Run.ShouldBe(fields["spruitrun"]);
        ShouldBeRunName(fields["spruitrun"]);
        Properties.Padded(answer.Number).ShouldBe(fields["spruitnumber"]);
        long confirmed = long.Parse(fields["spruitconfirmed"], NumberStyles.None, CultureInfo.InvariantCulture);
        Properties.Padded(confirmed).ShouldBe(fields["spruitconfirmed"]);
        confirmed.ShouldBeLessThan(answer.Number);
        fields.GetValueOrDefault("spruitclosing").ShouldBe(answer.IsClosing ? "true" : null);
        if (fields.TryGetValue("spruitended", out string? ended))
        {
            answer.Number.ShouldBe(1);
            ShouldSayHowRunsEnded(ended, answer.Run.ShouldNotBeNull());
        }
    }

    private static void ShouldSayHowRunsEnded(string ended, string ownRun)
    {
        string[] parts = ended.Split(';');
        parts[0].ShouldBeOneOf("all", "more");
        parts.Length.ShouldBeInRange(2, 9);
        string[][] runs = [.. parts.Skip(1).Select(part => part.Split(','))];
        runs.Select(run => run[0]).Append(ownRun).ShouldBeUnique(StringComparer.Ordinal);
        foreach (string[] run in runs)
        {
            run.Length.ShouldBeInRange(3, 19);
            ShouldBeRunName(run[0]);
            long end = Number(run[1]);
            long last = Number(run[2]);
            last.ShouldBeGreaterThan(0);
            // Without a range, all numbers were confirmed.
            (run.Length == 3).ShouldBe(end == last);
            bool isFirst = true;
            foreach (string range in run.Skip(3))
            {
                string[] ends = range.Split('-');
                ends.Length.ShouldBe(2);
                (long from, long to) = (Number(ends[0]), Number(ends[1]));
                // The numbers before the first range are confirmed, and one at least lies before each other range.
                (isFirst ? from - end == 1 : from - end > 1).ShouldBeTrue();
                to.ShouldBeInRange(from, last);
                end = to;
                isFirst = false;
            }
        }
    }

    private static void ShouldBeRunName(string name)
    {
        name.Length.ShouldBe(32);
        name.ShouldAllBe(digit => char.IsAsciiHexDigitLower(digit));
    }

    /// <summary>A number that has no leading zero, and so is written in the one way.</summary>
    private static long Number(string text)
    {
        long number = long.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        number.ToString(CultureInfo.InvariantCulture).ShouldBe(text);
        return number;
    }

    private static bool TryText(ReadOnlySpan<byte> bytes, [NotNullWhen(true)] out string? text)
    {
        text = Utf8.IsValid(bytes) ? Encoding.UTF8.GetString(bytes) : null;
        return text is not null;
    }

    /// <summary>Whether a content type names the structured mode, by ENV-3, step 1.</summary>
    private static bool IsStructuredMode(string? contentType)
    {
        string text = (contentType ?? "").TrimStart(' ', '\t');
        return text.Length >= StructuredMode.Length
            && Ascii.EqualsIgnoreCase(text.AsSpan(0, StructuredMode.Length), StructuredMode);
    }

    /// <summary>All that a program can learn of an event. Without a failure, a run and the mark of another CloudEvent, the event is an ordinary one.</summary>
    private sealed record Answer(
        bool IsOther,
        EnvelopeFailure? Failure,
        string? Run,
        long Number,
        bool IsClosing,
        string? Key,
        string? Type,
        string? Source,
        string? Id
    );
}
