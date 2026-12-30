using System.Globalization;
using Spruit.Envelopes.Reading;

namespace Spruit.Envelopes.Writing;

/// <summary>Makes the fields of an event (ENV-7). It does no I/O.</summary>
internal static class EnvelopeWriter
{
    /// <summary>The type of an event that closes its run. Whoever makes that event gives it this type.</summary>
    internal const string ClosingType = "spruit.run.closed";

    /// <summary>
    /// Writes the envelope of an event that <see cref="EventRules"/> doesn't refuse. It makes three new texts, or two if the program gives
    /// an identifier of its own: that identifier, the number and the check value.
    /// </summary>
    internal static WrittenEnvelope Write(in EnvelopeDetails details, in RunPlace place)
    {
        string sequence = Padded(place.Number);
        string id = details.Id ?? $"{place.Run}-{sequence}";
        FoundFields covered = default;
        covered[(int)Field.Source] = Covered(details.Source);
        covered[(int)Field.Id] = Covered(id);
        covered[(int)Field.Sequence] = Covered(sequence);
        covered[(int)Field.PartitionKey] = Covered(details.PartitionKey);
        covered[(int)Field.Run] = Covered(place.Run);
        covered[(int)Field.Confirmed] = Covered(place.Confirmed);
        covered[(int)Field.Ended] = Covered(place.Ended);
        covered[(int)Field.Closing] = Covered(place.IsClosing ? Forms.Closing : null);
        return new WrittenEnvelope(details, place, id, sequence, Check(CheckValue.Of(ref covered)));
    }

    /// <summary>A number in the form of <c>sequence</c> and <c>spruitconfirmed</c>: 20 digits.</summary>
    internal static string Padded(long number)
    {
        Span<char> digits = stackalloc char[Forms.NumberBytes];
        _ = number.TryFormat(digits, out _, "D20", CultureInfo.InvariantCulture);
        return new string(digits);
    }

    /// <summary>A checksum in the form of <c>spruitcheck</c>: the version, a hyphen and eight hexadecimal digits.</summary>
    private static string Check(uint checksum)
    {
        Span<char> text = stackalloc char[Forms.CheckBytes];
        Forms.CheckVersion.CopyTo(text);
        _ = checksum.TryFormat(text[Forms.CheckVersion.Length..], out _, "x8", CultureInfo.InvariantCulture);
        return new string(text);
    }

    private static FoundField Covered(string? value)
    {
        if (value is null)
        {
            return default;
        }
        FieldText text = new(value);
        // Every text here is one: the rules refuse half of a surrogate pair.
        _ = text.TryCountBytes(out long bytes);
        return new FoundField(FieldState.Text, text, bytes, isTwice: false);
    }
}
