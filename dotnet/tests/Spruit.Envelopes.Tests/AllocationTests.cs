using System.Text;
using Shouldly;
using Spruit.EventHubs.Tests;
using Xunit;

namespace Spruit.Envelopes.Tests;

/// <summary>A read of an event whose fields are texts allocates nothing, and nor does asking for all of them.</summary>
[Collection(MeasuringTests.Name)]
public sealed class AllocationTests
{
    [Fact]
    public void Read_OrdinaryEvent_AllocatesNothing()
    {
        Properties properties = new();

        Allocations.InRounds(1_000, () => properties.Read().TryGetNumbered(out _)).ShouldBe(0);
    }

    [Fact]
    public void Read_NumberedEventAndAllItsTexts_AllocatesNothing()
    {
        SortedDictionary<string, string> fields = Properties.Fields(1);
        fields["partitionkey"] = "pump-\u00e9";
        fields["spruitended"] = $"all;{Properties.OtherRun},41,44,42-42,44-44";
        Properties properties = Properties.Of(fields);
        int length = 0;

        long allocated = Allocations.InRounds(1_000, () =>
        {
            properties.Read().TryGetNumbered(out NumberedEvent numbered);
            length =
                numbered.Fields.Type.Length
                + numbered.Fields.Source.Length
                + numbered.Fields.Id.Length
                + (numbered.PartitionKey?.Length ?? 0);
        });

        length.ShouldBeGreaterThan(0);
        allocated.ShouldBe(0);
    }

    [Theory]
    [InlineData("specversion", "2.0")]
    [InlineData("source", "/other")]
    [InlineData("spruitconfirmed", "")]
    public void Read_EnvelopeThatFails_AllocatesNothing(string name, string value)
    {
        Properties properties = Properties.Of(Properties.Fields());
        properties["cloudEvents:" + name] = EnvelopeProperty.FromText(value);
        properties.Read().TryGetFailure(out _).ShouldBeTrue();

        Allocations.InRounds(1_000, () => properties.Read().TryGetFailure(out _)).ShouldBe(0);
    }

    /// <summary>A text of more than one piece of 256 bytes, and bytes that are no text.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Read_LongSourceOrNoText_AllocatesNothing(bool isNoText)
    {
        SortedDictionary<string, string> fields = Properties.Fields();
        fields["source"] = new string('s', 1_000);
        Properties properties = Properties.Of(fields);
        if (isNoText)
        {
            properties["cloudEvents:source"] = EnvelopeProperty.FromBytes(new byte[] { 0xFF });
        }
        properties.Read().TryGetNumbered(out _).ShouldBe(!isNoText);
        properties.Read().TryGetFailure(out EnvelopeFailure failure).ShouldBe(isNoText);
        if (isNoText)
        {
            failure.ShouldBe(EnvelopeFailure.NotText);
        }

        Allocations.InRounds(1_000, () => properties.Read().TryGetNumbered(out _)).ShouldBe(0);
    }

    /// <summary>The content type is compared without regard to case, and that needs no copy of it in small letters.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void Read_ContentTypeInMixedCase_AllocatesNothing(bool isOfTheMessage, bool asBytes)
    {
        const string ContentType = " Application/CloudEvents+json";
        Properties properties = Properties.Of(Properties.Fields());
        if (!isOfTheMessage)
        {
            properties["content-type"] = asBytes
                ? EnvelopeProperty.FromBytes(Encoding.UTF8.GetBytes(ContentType))
                : EnvelopeProperty.FromText(ContentType);
        }
        string? given = isOfTheMessage ? ContentType : null;
        properties.Read(given).TryGetNumbered(out _).ShouldBeFalse();
        if (isOfTheMessage)
        {
            properties.Asked.ShouldBe(0);
        }

        Allocations.InRounds(1_000, () => properties.Read(given).TryGetNumbered(out _)).ShouldBe(0);
    }

    [Fact]
    public void Read_OtherCloudEvent_AllocatesNothing()
    {
        Properties properties = new();
        foreach (string name in (string[])["specversion", "type", "source", "id"])
        {
            properties["ce_" + name] = EnvelopeProperty.FromText("1.0");
        }
        properties.Read().TryGetOtherCloudEvent(out _).ShouldBeTrue();

        Allocations.InRounds(1_000, () => properties.Read().TryGetOtherCloudEvent(out _)).ShouldBe(0);
    }

    [Fact]
    public void Read_FieldsInBytes_AllocatesOnlyWhenAsked()
    {
        SortedDictionary<string, string> fields = Properties.Fields(1);
        fields["spruitended"] = $"all;{Properties.OtherRun},41,44,42-42,44-44";
        Properties properties = Properties.Of(fields, asBytes: true);
        properties.Read().TryGetNumbered(out _).ShouldBeTrue();

        Allocations.InRounds(1_000, () => properties.Read().TryGetNumbered(out _)).ShouldBe(0);
    }
}
