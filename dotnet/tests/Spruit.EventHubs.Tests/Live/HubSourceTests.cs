using System.Text.RegularExpressions;
using Microsoft.Azure.Amqp.Encoding;
using Microsoft.Azure.Amqp.Framing;
using Shouldly;
using Spruit.EventHubs.Live;
using Xunit;

namespace Spruit.EventHubs.Tests.Live;

/// <summary>What a receiver asks a hub for, and what never goes out.</summary>
public sealed class HubSourceTests
{
    private const string FilterName = "apache.org:selector-filter:string";
    private const ulong FilterCode = 0x0000_468C_0000_0004;

    private static ReceiverRequest Request(
        HubPlace? place = null,
        string host = "example.servicebus.windows.net",
        string hub = "orders",
        string group = "$Default",
        string partition = "3"
    ) => new(host, hub, group, partition, place ?? HubPlace.Beginning, new WaitingLimits(10, long.MaxValue));

    private static HubSource Of(HubPlace place)
    {
        HubSource source = HubSource.Of(Request(place), out HubEnding? refusal);
        refusal.ShouldBeNull();
        return source;
    }

    [Fact]
    public void Of_AUsualRequest_IsThePartitionBelowTheNamespace() =>
        Of(HubPlace.Beginning).Address.ShouldBe("orders/ConsumerGroups/$Default/Partitions/3");

    [Fact]
    public void Of_EachKindOfPlace_HasItsCondition()
    {
        Of(HubPlace.Beginning).Filter.ShouldBe("amqp.annotation.x-opt-offset > '-1'");
        Of(HubPlace.At(5)).Filter.ShouldBe("amqp.annotation.x-opt-sequence-number >= '5'");
        Of(HubPlace.After(5)).Filter.ShouldBe("amqp.annotation.x-opt-sequence-number > '5'");
        Of(HubPlace.After(-1)).Filter.ShouldBe("amqp.annotation.x-opt-sequence-number > '-1'");
        Of(HubPlace.At("0:12:7")).Filter.ShouldBe("amqp.annotation.x-opt-offset >= '0:12:7'");
        Of(HubPlace.After("4294967296")).Filter.ShouldBe("amqp.annotation.x-opt-offset > '4294967296'");
        // Any other form is the hub's own affair.
        Of(HubPlace.At("a@b-\ud83d\ude00")).Filter.ShouldBe("amqp.annotation.x-opt-offset >= 'a@b-\ud83d\ude00'");
    }

    /// <summary>The hub knows whole milliseconds. A finer time counts as the one that it lies in, also before 1970.</summary>
    [Theory]
    [InlineData(1_500 * TimeSpan.TicksPerMillisecond, "1500")]
    [InlineData((1_500 * TimeSpan.TicksPerMillisecond) + 9_999, "1500")]
    [InlineData(-1, "-1")]
    public void Of_ATime_IsItsMillisecond(long ticks, string milliseconds) =>
        Of(HubPlace.After(DateTimeOffset.UnixEpoch.AddTicks(ticks)))
            .Filter.ShouldBe($"amqp.annotation.x-opt-enqueued-time > '{milliseconds}'");

    [Theory]
    [InlineData("")]
    [InlineData("1' OR '1' = '1")]
    [InlineData("1\n2")]
    [InlineData("@latest")]
    // Half of a pair of surrogates, at the end, at the beginning, and the two the wrong way round. A row can't hold one itself, so it has the escape.
    [InlineData(@"1\ud83d")]
    [InlineData(@"\ude001")]
    [InlineData(@"\ude00\ud83d")]
    public void Of_AnOffsetThatNoHubGives_IsRefused(string escaped)
    {
        string offset = Regex.Unescape(escaped);
        foreach (HubPlace place in new[] { HubPlace.At(offset), HubPlace.After(offset) })
        {
            HubSource.Of(Request(place), out HubEnding? refusal).ShouldBe(default);
            refusal.ShouldBe(new HubEnding(HubEndingKind.PlaceRefused, HubStep.OpeningLink));
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/b")]
    [InlineData("..")]
    [InlineData("a b")]
    [InlineData("a?b")]
    [InlineData("a\n")]
    [InlineData("ä")]
    public void Of_ANameThatNoHubHas_IsRefused(string name)
    {
        HubEnding notThere = new(HubEndingKind.NotFound, HubStep.OpeningLink);

        HubSource.Of(Request(hub: name), out HubEnding? hub);
        HubSource.Of(Request(group: name), out HubEnding? group);
        HubSource.Of(Request(partition: name), out HubEnding? partition);
        HubSource.Of(Request(host: name), out HubEnding? host);

        hub.ShouldBe(notThere);
        group.ShouldBe(notThere);
        partition.ShouldBe(notThere);
        host.ShouldBe(new HubEnding(HubEndingKind.NotFound, HubStep.Name));
    }

    private static Source Confirmed(string name, object filter)
    {
        FilterSet filters = new();
        filters.Add(name, filter);
        return new Source { FilterSet = filters };
    }

    [Fact]
    public void IsConfirmedBy_OnlyTheSameFilter()
    {
        HubSource source = Of(HubPlace.At(5));

        source.IsConfirmedBy(source.ToSource()).ShouldBeTrue();
        source.IsConfirmedBy(null).ShouldBeFalse();
        source.IsConfirmedBy(new Source()).ShouldBeFalse();
        source.IsConfirmedBy(Of(HubPlace.At(6)).ToSource()).ShouldBeFalse();
        source.IsConfirmedBy(Confirmed("another", new DescribedType(FilterCode, source.Filter))).ShouldBeFalse();
        source.IsConfirmedBy(Confirmed(FilterName, source.Filter)).ShouldBeFalse();
        source.IsConfirmedBy(Confirmed(FilterName, new DescribedType(FilterCode, 5L))).ShouldBeFalse();
    }

    /// <summary>The kind of filter can be named by its number or by its symbol, and by nothing else.</summary>
    [Fact]
    public void IsConfirmedBy_OnlyAFilterOfTheSameKind()
    {
        HubSource source = Of(HubPlace.At(5));

        bool IsConfirmed(object kind) =>
            source.IsConfirmedBy(Confirmed(FilterName, new DescribedType(kind, source.Filter)));

        IsConfirmed(FilterCode).ShouldBeTrue();
        IsConfirmed((AmqpSymbol)FilterName).ShouldBeTrue();
        IsConfirmed(FilterCode + 1).ShouldBeFalse();
        IsConfirmed((AmqpSymbol)"another").ShouldBeFalse();
        IsConfirmed(FilterName).ShouldBeFalse();
    }

    /// <summary>A filter that nobody has asked for could hold events back. An entry whose value is null is as good as none.</summary>
    [Fact]
    public void IsConfirmedBy_NoOtherFilterBesideIt()
    {
        HubSource source = Of(HubPlace.At(5));

        bool IsConfirmedWith(object? other)
        {
            Source confirmed = source.ToSource();
            confirmed.FilterSet.Add("another", other);
            return source.IsConfirmedBy(confirmed);
        }

        IsConfirmedWith(null).ShouldBeTrue();
        IsConfirmedWith(new DescribedType((AmqpSymbol)"another", "x")).ShouldBeFalse();
        // Of the same kind as ours, but from another number on.
        IsConfirmedWith(new DescribedType(FilterCode, Of(HubPlace.At(6)).Filter)).ShouldBeFalse();
        // By the protocol a filter has a kind. This one has none, but the hub names it all the same.
        IsConfirmedWith("x").ShouldBeFalse();
    }

    /// <summary>If the hub names an address, it is the one that was asked for. Names of hubs don't tell capital letters from small ones.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("orders/ConsumerGroups/$Default/Partitions/3", true)]
    [InlineData("Orders/consumergroups/$default/partitions/3", true)]
    [InlineData("orders/ConsumerGroups/$Default/Partitions/4", false)]
    public void IsConfirmedBy_OnlyTheSamePartition(string? address, bool isConfirmed)
    {
        HubSource source = Of(HubPlace.At(5));
        Source confirmed = source.ToSource();
        confirmed.Address = address is null ? null : (Address)address;

        source.IsConfirmedBy(confirmed).ShouldBe(isConfirmed);
    }
}
