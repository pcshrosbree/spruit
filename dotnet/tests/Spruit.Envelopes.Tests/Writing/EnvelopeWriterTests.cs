using CsCheck;
using Shouldly;
using Spruit.Envelopes.Writing;
using Xunit;

namespace Spruit.Envelopes.Tests.Writing;

/// <summary>What the shared cases don't have: earlier runs, a closing event, and that a reader gets what the writer made.</summary>
public sealed class EnvelopeWriterTests
{
    private const string Ended = $"all;{Properties.OtherRun},41,44,42-42,44-44";

    private static RunPlace Place(long number = 1, string? ended = null, bool isClosing = false) =>
        new()
        {
            Run = Properties.Run,
            Number = number,
            Confirmed = EnvelopeWriter.Padded(number - 1),
            Ended = ended,
            IsClosing = isClosing,
        };

    /// <summary>The example on the page of the format, in the order of ENV-1.</summary>
    [Fact]
    public void Write_FirstEventAfterAnotherRun_IsTheExampleOfTheFormat()
    {
        EnvelopeDetails details = new()
        {
            Type = "com.example.reading",
            Source = "/plant-7/line-2",
            PartitionKey = "pump-\u00e9",
        };

        Written(EnvelopeWriter.Write(details, Place(ended: Ended)))
            .ShouldBe([
                KeyValuePair.Create("cloudEvents:specversion", "1.0"),
                KeyValuePair.Create("cloudEvents:type", "com.example.reading"),
                KeyValuePair.Create("cloudEvents:source", "/plant-7/line-2"),
                KeyValuePair.Create("cloudEvents:id", $"{Properties.Run}-00000000000000000001"),
                KeyValuePair.Create("cloudEvents:partitionkey", "pump-\u00e9"),
                KeyValuePair.Create("cloudEvents:spruitnumber", "00000000000000000001"),
                KeyValuePair.Create("cloudEvents:spruitrun", Properties.Run),
                KeyValuePair.Create("cloudEvents:spruitconfirmed", "00000000000000000000"),
                KeyValuePair.Create("cloudEvents:spruitcheck", "1-ad17421c"),
                KeyValuePair.Create("cloudEvents:spruitended", Ended),
            ]);
    }

    /// <summary>The check value is worked out here in another way than in the library.</summary>
    [Fact]
    public void Write_ClosingEvent_SaysThatItClosesItsRun()
    {
        EnvelopeDetails details = new() { Type = EnvelopeWriter.ClosingType, Source = "/plant-7/line-2" };
        SortedDictionary<string, string> fields = Properties.Fields(8);
        fields["type"] = "spruit.run.closed";
        fields["spruitclosing"] = "true";
        fields["spruitcheck"] = Properties.CheckValue(fields);

        Written(EnvelopeWriter.Write(details, Place(8, isClosing: true)))
            .ShouldBe(
                fields.Select(each => KeyValuePair.Create("cloudEvents:" + each.Key, each.Value)),
                ignoreOrder: true
            );
    }

    /// <summary>Whatever the writer doesn't refuse, a reader takes for a numbered event with just these values.</summary>
    [Fact]
    public void Write_AnyEventThatIsNotRefused_IsReadAsItWasWritten()
    {
        Gen<string> text = Gen.OneOf(
            Gen.String,
            Gen.String.AlphaNumeric,
            One.Of("a", "pump-\u00e9", "\u20ac", new string('x', 300))
        );
        Gen<string?> maybe = Gen.OneOf(Gen.Const((string?)null), text.Select(one => (string?)one));
        int written = 0;

        Gen.Select(text, One.Of("/plant-7", "urn:a", "%C3%A9"), maybe, maybe, Gen.Long[1, long.MaxValue], Gen.Bool)
            .Sample(
                (type, source, id, key, number, isClosing) =>
                {
                    EnvelopeDetails details = new()
                    {
                        Type = isClosing ? EnvelopeWriter.ClosingType : type,
                        Source = source,
                        Id = id,
                        PartitionKey = key,
                    };
                    if (EventRules.Refuse(details, null) is not null)
                    {
                        return;
                    }
                    Interlocked.Increment(ref written);
                    Properties properties = new();
                    foreach (
                        (string name, string value) in EnvelopeWriter.Write(
                            details,
                            Place(number, number == 1 ? Ended : null, isClosing)
                        )
                    )
                    {
                        properties[name] = EnvelopeProperty.FromText(value);
                    }

                    properties.Read().TryGetNumbered(out NumberedEvent read).ShouldBeTrue();
                    read.Fields.Type.ShouldBe(details.Type);
                    read.Fields.Source.ShouldBe(source);
                    read.Fields.Id.ShouldBe(id ?? $"{Properties.Run}-{Properties.Padded(number)}");
                    read.PartitionKey.ShouldBe(key);
                    read.Run.ToString().ShouldBe(Properties.Run);
                    read.Number.ShouldBe(number);
                    read.IsClosing.ShouldBe(isClosing);
                },
                iter: 20_000
            );

        written.ShouldBeGreaterThan(1_000);
    }

    /// <summary>A program's own attributes are its own collection, so the writer lets go of it also after a part.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetEnumerator_WithAttributes_LetsGoOfThem(bool isLeftEarly)
    {
        Attributes attributes = new();
        EnvelopeDetails details = new()
        {
            Type = "a",
            Source = "a",
            Attributes = attributes,
        };

        foreach ((string name, _) in EnvelopeWriter.Write(details, Place()))
        {
            if (isLeftEarly && name is "cloudEvents:subject")
            {
                break;
            }
        }

        (attributes.Begun, attributes.LetGo).ShouldBe((1, 1));
    }

    [Fact]
    public void GetEnumerator_WithAttributes_GivesEachWithThePrefix()
    {
        EnvelopeDetails details = new()
        {
            Type = "a",
            Source = "a",
            Attributes = new Attributes(),
        };

        Written(EnvelopeWriter.Write(details, Place()))
            .Skip(8)
            .ShouldBe(
                [KeyValuePair.Create("cloudEvents:subject", "a"), KeyValuePair.Create("cloudEvents:b", "b")],
                ignoreOrder: true
            );
    }

    private static List<KeyValuePair<string, string>> Written(WrittenEnvelope envelope)
    {
        List<KeyValuePair<string, string>> all = [];
        foreach (KeyValuePair<string, string> one in envelope)
        {
            all.Add(one);
        }
        return all;
    }

    /// <summary>Counts how often somebody begins to go through it, and lets go of it.</summary>
    private sealed class Attributes : IReadOnlyDictionary<string, string>
    {
        private readonly Dictionary<string, string> _all = new(StringComparer.Ordinal)
        {
            ["subject"] = "a",
            ["b"] = "b",
        };

        public int Begun { get; private set; }

        public int LetGo { get; private set; }

        public string this[string key] => _all[key];

        public IEnumerable<string> Keys => _all.Keys;

        public IEnumerable<string> Values => _all.Values;

        public int Count => _all.Count;

        public bool ContainsKey(string key) => _all.ContainsKey(key);

        public bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out string value) =>
            _all.TryGetValue(key, out value);

        public IEnumerator<KeyValuePair<string, string>> GetEnumerator()
        {
            Begun++;
            try
            {
                foreach (KeyValuePair<string, string> one in _all)
                {
                    yield return one;
                }
            }
            finally
            {
                LetGo++;
            }
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
