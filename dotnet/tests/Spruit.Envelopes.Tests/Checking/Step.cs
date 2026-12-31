using System.Globalization;

namespace Spruit.Envelopes.Tests.Checking;

/// <summary>What a statement says of one run. The uncertain numbers are ranges of a first and a last one.</summary>
internal sealed record Earlier(int Run, long Confirmed, long Last, params (long From, long To)[] Unknown);

/// <summary>An event for the check. It is made with all its fields and a right check value, and the package's own reader reads it.</summary>
internal sealed record Step
{
    /// <summary>So many reasons there are why an event can fail.</summary>
    internal const int Reasons = 6;

    /// <summary>"ours", "ordinary", "cloud-event" or "failed".</summary>
    internal string Result { get; private init; } = "ours";

    /// <summary>For a failed event, which of the reasons it has, in the order of ENV-3.</summary>
    internal EnvelopeFailure Reason { get; private init; }

    internal int Run { get; private init; }

    internal long Number { get; private init; }

    internal long Confirmed { get; private init; }

    internal IReadOnlyList<Earlier> Named { get; init; } = [];

    internal bool More { get; init; }

    internal bool Closing { get; init; }

    internal static Step Ordinary { get; } = new() { Result = "ordinary" };

    internal static Step CloudEvent { get; } = new() { Result = "cloud-event" };

    internal static Step Failed(int reason) =>
        new() { Result = "failed", Reason = (EnvelopeFailure)(reason % Reasons) };

    internal static Step Ours(int run, long number, long confirmed = 0) =>
        new()
        {
            Run = run,
            Number = number,
            Confirmed = confirmed,
        };

    /// <summary>The name of a run, by its small number.</summary>
    internal static string Name(int run) => run.ToString("x32", CultureInfo.InvariantCulture);

    /// <summary>The small number of a run, by its name.</summary>
    internal static int RunOf(string name) => int.Parse(name, NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    internal Envelope Read(bool asBytes = false)
    {
        Envelope read = Result switch
        {
            "ordinary" => new Properties().Read(),
            "cloud-event" => WithoutANumber().Read(),
            "failed" => ReadFailed(asBytes),
            _ => Properties.Of(Fields(), asBytes).Read(),
        };
        string result =
            read.TryGetNumbered(out _) ? "ours"
            : read.TryGetFailure(out _) ? "failed"
            : read.TryGetOtherCloudEvent(out _) ? "cloud-event"
            : "ordinary";
        return string.Equals(result, Result, StringComparison.Ordinal)
            ? read
            : throw new InvalidOperationException($"The event is to be {Result}, and the reader calls it {result}.");
    }

    public override string ToString() => Result + Statement() + $" {Run}:{Number} after {Confirmed} {Closing}";

    private static Properties WithoutANumber()
    {
        Properties properties = new();
        foreach (string field in (string[])["specversion", "type", "source", "id"])
        {
            properties["ce_" + field] = EnvelopeProperty.FromText("1.0");
        }
        return properties;
    }

    private Envelope ReadFailed(bool asBytes)
    {
        SortedDictionary<string, string> fields = Fields();
        if (Reason is EnvelopeFailure.WrongForm)
        {
            // The check value is right, and the confirmed number isn't lower than the event's own (ENV-1).
            fields["spruitconfirmed"] = fields["spruitnumber"];
        }
        Properties properties = Properties.Of(fields, asBytes);
        switch (Reason)
        {
            case EnvelopeFailure.TwoPrefixes:
                properties["ce_id"] = EnvelopeProperty.FromText("twice");
                break;
            case EnvelopeFailure.MissingField:
                properties["cloudEvents:id"] = EnvelopeProperty.Absent;
                break;
            case EnvelopeFailure.NotText:
                properties["cloudEvents:id"] = EnvelopeProperty.NotText;
                break;
            case EnvelopeFailure.UnknownVersion:
                properties["cloudEvents:spruitcheck"] = EnvelopeProperty.FromText("2-00000000");
                break;
            case EnvelopeFailure.WrongCheckValue:
                properties["cloudEvents:id"] = EnvelopeProperty.FromText("damaged");
                break;
            default:
                break;
        }
        return properties.Read();
    }

    private SortedDictionary<string, string> Fields()
    {
        SortedDictionary<string, string> fields = Properties.Fields(Math.Max(Number, 1));
        fields["spruitrun"] = Name(Run);
        fields["spruitconfirmed"] = Properties.Padded(Confirmed);
        if (Named.Count > 0)
        {
            fields["spruitended"] = Statement();
        }
        if (Closing)
        {
            fields["spruitclosing"] = "true";
        }
        return fields;
    }

    private string Statement() =>
        string.Join(
            ';',
            Named
                .Select(one =>
                    string.Join(
                        ',',
                        one.Unknown.Select(range => $"{range.From}-{range.To}")
                            .Prepend($"{Name(one.Run)},{one.Confirmed},{one.Last}")
                    )
                )
                .Prepend(More ? "more" : "all")
        );
}
