using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using CsCheck;
using Shouldly;
using Xunit;

namespace Spruit.Envelopes.Tests;

/// <summary>What the shared cases cannot show: the values that a program gets, what a read costs, and values that JSON cannot carry.</summary>
public sealed class EnvelopeTests
{
    private static readonly string[] s_prefixes = ["cloudEvents:", "cloudEvents_", "ce_"];

    /// <summary>Right values of some field, so that a random event gets past the first questions now and then.</summary>
    private static readonly string[] s_right =
    [
        "1.0",
        "true",
        "1-00000000",
        Properties.Run,
        Properties.Padded(1),
        $"all;{Properties.OtherRun},41,44,42-42,44-44",
    ];

    private static NumberedEvent Numbered(Envelope envelope)
    {
        envelope.TryGetNumbered(out NumberedEvent numbered).ShouldBeTrue();
        return numbered;
    }

    private static EnvelopeFailure Failure(Envelope envelope)
    {
        envelope.TryGetFailure(out EnvelopeFailure failure).ShouldBeTrue();
        return failure;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_NumberedEvent_GivesItsValues(bool asBytes)
    {
        SortedDictionary<string, string> fields = Properties.Fields(7);
        fields["partitionkey"] = "pump-\u00e9";

        NumberedEvent numbered = Numbered(Properties.Of(fields, asBytes).Read());

        numbered.Number.ShouldBe(7);
        numbered.Run.ToString().ShouldBe(Properties.Run);
        numbered.PartitionKey.ShouldBe("pump-\u00e9");
        numbered.IsClosing.ShouldBeFalse();
        numbered.Fields.Type.ShouldBe("com.example.reading");
        numbered.Fields.Source.ShouldBe("/plant-7/line-2");
        numbered.Fields.Id.ShouldBe($"{Properties.Run}-{Properties.Padded(7)}");
    }

    [Fact]
    public void Read_WithoutAKey_GivesNull() =>
        Numbered(Properties.Of(Properties.Fields()).Read()).PartitionKey.ShouldBeNull();

    [Fact]
    public void Read_ClosingEvent_SaysSo()
    {
        SortedDictionary<string, string> fields = Properties.Fields();
        fields["spruitclosing"] = "true";

        Numbered(Properties.Of(fields).Read()).IsClosing.ShouldBeTrue();
    }

    [Fact]
    public void Read_GreatestNumber_GivesIt() =>
        Numbered(Properties.Of(Properties.Fields(long.MaxValue)).Read()).Number.ShouldBe(long.MaxValue);

    [Fact]
    public void Read_OtherCloudEvent_GivesItsFields()
    {
        Properties properties = new()
        {
            ["ce_specversion"] = EnvelopeProperty.FromText("1.0"),
            ["ce_type"] = EnvelopeProperty.FromText("t"),
            ["ce_source"] = EnvelopeProperty.FromText("s"),
            ["ce_id"] = EnvelopeProperty.FromText("i"),
        };

        properties.Read().TryGetOtherCloudEvent(out CloudEventFields other).ShouldBeTrue();

        (other.Type, other.Source, other.Id).ShouldBe(("t", "s", "i"));
    }

    [Theory]
    [InlineData("specversion")]
    [InlineData("type")]
    [InlineData("source")]
    [InlineData("id")]
    [InlineData("sequence")]
    [InlineData("partitionkey")]
    public void Read_OtherCloudEventWithAFieldUnderTwoPrefixes_IsOrdinary(string name)
    {
        Properties properties = new();
        foreach (string field in (string[])["specversion", "type", "source", "id", name])
        {
            properties["ce_" + field] = EnvelopeProperty.FromText("1.0");
        }
        properties.Read().TryGetOtherCloudEvent(out _).ShouldBeTrue();
        properties["cloudEvents_" + name] = EnvelopeProperty.FromText("1.0");

        properties.Read().TryGetOtherCloudEvent(out _).ShouldBeFalse();
    }

    /// <summary>
    /// JSON cannot carry half of a surrogate pair to every library, so it is no shared case. Nor can the text of an attribute, so it comes as
    /// a number. The last two stand where a piece of 256 bytes ends.
    /// </summary>
    [Theory]
    [InlineData(0, 0xD83D, "")]
    [InlineData(0, 0xDE00, "")]
    [InlineData(1, 0xD83D, "b")]
    [InlineData(1, 0xDE00, "b")]
    [InlineData(255, 0xD83D, "")]
    [InlineData(256, 0xDE00, "b")]
    public void Read_HalfOfASurrogatePair_IsNoText(int before, int half, string behind)
    {
        Properties properties = Properties.Of(Properties.Fields());
        string value = new string('a', before) + (char)half + behind;
        properties["cloudEvents:source"] = EnvelopeProperty.FromText(value);

        Failure(properties.Read()).ShouldBe(EnvelopeFailure.NotText);
    }

    /// <summary>The library takes a text in pieces of 256 bytes. A character must not be torn at the end of a piece.</summary>
    [Fact]
    public void Read_TextOfAnyLengthAndAnyCharacters_HasTheRightCheckValue() =>
        Gen.OneOf(Gen.Const("a"), Gen.Const("\u00e9"), Gen.Const("\u20ac"), Gen.Const("\ud83d\ude00"))
            .Array[1, 700]
            .Select(string.Concat)
            .Sample(value =>
            {
                foreach (bool asBytes in (bool[])[false, true])
                {
                    SortedDictionary<string, string> fields = Properties.Fields();
                    fields["source"] = value;
                    Numbered(Properties.Of(fields, asBytes).Read()).Fields.Source.ShouldBe(value);
                }
            });

    [Fact]
    public void Read_AnyValuesAtAll_NeverThrowsAndAsksAtMost34Times()
    {
        Gen<EnvelopeProperty> anything = Gen.OneOf(
            Gen.Const(EnvelopeProperty.Absent),
            Gen.Const(EnvelopeProperty.NotText),
            Gen.OneOf(Gen.String, Gen.Int[0, s_right.Length - 1].Select(i => s_right[i]))
                .Select(EnvelopeProperty.FromText),
            Gen.Byte.Array[0, 40].Select(bytes => EnvelopeProperty.FromBytes(bytes))
        );
        Gen.Select(anything.Array[11], Gen.Int[0, 2].Array[11], Gen.String.Null())
            .Sample(
                (values, prefixes, contentType) =>
                {
                    string[] names =
                    [
                        .. Properties.Fields().Keys,
                        "partitionkey",
                        "spruitended",
                        "spruitclosing",
                        "spruitcheck",
                    ];
                    Properties properties = new();
                    for (int i = 0; i < names.Length; i++)
                    {
                        properties[s_prefixes[prefixes[i]] + names[i]] = values[i];
                    }

                    Envelope envelope = properties.Read(contentType);

                    if (envelope.TryGetNumbered(out NumberedEvent numbered))
                    {
                        numbered.Number.ShouldBeGreaterThan(0);
                    }
                    properties.Asked.ShouldBeLessThanOrEqualTo(34);
                }
            );
    }

    [Fact]
    public void Read_OrdinaryEvent_Asks18Times()
    {
        Properties properties = new() { ["battery"] = EnvelopeProperty.NotText };

        Envelope envelope = properties.Read();

        envelope.TryGetFailure(out _).ShouldBeFalse();
        properties.Asked.ShouldBe(18);
    }

    [Fact]
    public void Read_NumberedEvent_Asks34Times()
    {
        Properties properties = Properties.Of(Properties.Fields());

        Numbered(properties.Read());

        properties.Asked.ShouldBe(34);
    }

    /// <summary>ENV-6: it passes over a value a fixed number of times, and does not take apart one that is too long.</summary>
    [Theory]
    [InlineData(5708, 3)]
    [InlineData(5709, 2)]
    [InlineData(1_000_000, 2)]
    public void Read_HowRunsEnded_IsTakenApartOnlyUpToTheLongestLength(int length, int passes)
    {
        SortedDictionary<string, string> fields = Properties.Fields(1);
        fields["spruitended"] = "all;".PadRight(length, ';');
        Properties properties = Properties.Of(fields);
        using CountedBytes value = new(Encoding.UTF8.GetBytes(fields["spruitended"]));
        properties["cloudEvents:spruitended"] = EnvelopeProperty.FromBytes(value.Memory);

        Failure(properties.Read()).ShouldBe(EnvelopeFailure.WrongForm);

        value.Passes.ShouldBe(passes);
    }

    /// <summary>ENV-6: these have one possible length in bytes. With any other, nobody looks at more than whether it is text, and the CRC.</summary>
    [Theory]
    [InlineData("sequence", "7", EnvelopeFailure.WrongForm)]
    [InlineData("spruitrun", "0f", EnvelopeFailure.WrongForm)]
    [InlineData("spruitconfirmed", "6", EnvelopeFailure.WrongForm)]
    [InlineData("spruitclosing", "true ", EnvelopeFailure.WrongForm)]
    [InlineData("spruitcheck", "1-0", EnvelopeFailure.WrongCheckValue)]
    public void Read_FieldOfAnotherLength_IsNotTakenApart(string name, string wrong, EnvelopeFailure expected)
    {
        SortedDictionary<string, string> fields = Properties.Fields();
        if (!string.Equals(name, "spruitcheck", StringComparison.Ordinal))
        {
            fields[name] = wrong;
        }
        Properties properties = Properties.Of(fields);
        using CountedBytes value = new(Encoding.UTF8.GetBytes(wrong));
        properties["cloudEvents:" + name] = EnvelopeProperty.FromBytes(value.Memory);

        Failure(properties.Read()).ShouldBe(expected);

        // For the check value, the second look is the one at its version.
        value.Passes.ShouldBe(2);
    }

    [Fact]
    public void Read_ContentTypeWithHalfOfASurrogatePair_DoesNotCount()
    {
        Properties properties = Properties.Of(Properties.Fields());
        properties["content-type"] = EnvelopeProperty.FromText("application/cloudevents\ud83d");

        Numbered(properties.Read()).Number.ShouldBe(7);
    }

    [Fact]
    public void Read_WhatTheFunctionThrows_ComesOut() =>
        Should.Throw<FormatException>(() => Envelope.Read(1, null, static (_, _) => throw new FormatException()));

    [Fact]
    public void Read_WithoutAFunction_Throws() =>
        Should.Throw<ArgumentNullException>(() => Envelope.Read<int>(1, null, null!)).ParamName.ShouldBe("find");

    [Fact]
    public void FromText_Null_Throws() =>
        Should.Throw<ArgumentNullException>(() => EnvelopeProperty.FromText(null!)).ParamName.ShouldBe("text");

    /// <summary>A value of a struct that nobody has filled in must not throw.</summary>
    [Fact]
    public void Default_OfEachType_SaysNothing()
    {
        default(CloudEventFields).Source.ShouldBeEmpty();
        default(NumberedEvent).PartitionKey.ShouldBeNull();
        default(Envelope).TryGetNumbered(out _).ShouldBeFalse();
        default(Envelope).TryGetOtherCloudEvent(out _).ShouldBeFalse();
        default(Envelope).TryGetFailure(out _).ShouldBeFalse();
    }

    [Fact]
    public void RunName_TwoOfThem_AreEqualByTheirBits()
    {
        SortedDictionary<string, string> other = Properties.Fields();
        other["spruitrun"] = Properties.OtherRun;
        RunName one = Numbered(Properties.Of(Properties.Fields(7)).Read()).Run;
        RunName same = Numbered(Properties.Of(Properties.Fields(8)).Read()).Run;
        RunName different = Numbered(Properties.Of(other).Read()).Run;

        (one == same).ShouldBeTrue();
        (one != different).ShouldBeTrue();
        (one != same).ShouldBeFalse();
        (one == different).ShouldBeFalse();
        one.Equals((object)same).ShouldBeTrue();
        one.Equals((object)different).ShouldBeFalse();
        one.Equals("x").ShouldBeFalse();
        one.GetHashCode().ShouldBe(same.GetHashCode());
        different.ToString().ShouldBe(Properties.OtherRun);
    }

    /// <summary>One digit differs, in the first half of the name or in the second.</summary>
    [Theory]
    [InlineData("1f8c1b6e5d2a47939e10c4b7a6f3d852")]
    [InlineData("0f8c1b6e5d2a47939e10c4b7a6f3d853")]
    public void RunName_OneDigitDiffers_IsAnotherName(string name)
    {
        SortedDictionary<string, string> other = Properties.Fields();
        other["spruitrun"] = name;

        Numbered(Properties.Of(other).Read()).Run.ShouldNotBe(Numbered(Properties.Of(Properties.Fields()).Read()).Run);
    }

    /// <summary>A sender chooses the names, and a program may keep a table by them. So names of one pattern need hashes that differ.</summary>
    [Fact]
    public void GetHashCode_NamesOfOnePattern_HaveManyHashes()
    {
        const int Names = 300;
        HashSet<int> hashes = [];
        for (int i = 0; i < Names; i++)
        {
            SortedDictionary<string, string> fields = Properties.Fields();
            // Only one of the name's eight 16-bit parts isn't 0, and each part has its turn.
            string part = string.Create(CultureInfo.InvariantCulture, $"{(i / 8) + 1:x4}");
            fields["spruitrun"] = part.PadLeft(4 * ((i % 8) + 1), '0').PadRight(32, '0');
            hashes.Add(Numbered(Properties.Of(fields).Read()).Run.GetHashCode());
        }

        // Two of them may meet by chance.
        hashes.Count.ShouldBeGreaterThan(Names - 10);
    }

    /// <summary>Bytes that count how often somebody has asked for all of them.</summary>
    private sealed class CountedBytes(byte[] bytes) : MemoryManager<byte>
    {
        internal int Passes { get; private set; }

        public override Memory<byte> Memory => CreateMemory(bytes.Length);

        public override Span<byte> GetSpan()
        {
            Passes++;
            return bytes;
        }

        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();

        public override void Unpin() => throw new NotSupportedException();

        [SuppressMessage(
            "IDisposableAnalyzers.Correctness",
            "IDISP010:Call base.Dispose(disposing)",
            Justification = "The base method is abstract."
        )]
        protected override void Dispose(bool disposing) { }
    }
}
